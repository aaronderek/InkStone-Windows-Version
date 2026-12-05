//! Binary-compatible `.inkstone` v1 / v2 / v3 reader, writer, and snapshot-based background saver.
//!
//! Format layout:
//! - Magic header (11 bytes):
//!   - `INKSTONE01\n` (v1 legacy)
//!   - `INKSTONE02\n` (v2 deduplicated, no layer masks)
//!   - `INKSTONE03\n` (v3 deduplicated with layer masks)
//! - `manifest_len`: little-endian `u32` (`1..8 MiB`)
//! - `manifest_json`: UTF-8 JSON (`NativeManifest`)
//! - `record_count`: little-endian `u32`
//! - `record_count` tile records:
//!   - v1: `(layer: u32, x: u32, y: u32, code: u32, payload: [u8; code])`
//!   - v2/v3: `(layer: u32, x: u32, y: u32, code: u32)` followed by:
//!     - if `code >= (1 << 31)`: back-reference to definition `code & !(1 << 31)` (no trailing bytes)
//!     - if `code == 0`: `solid_rgba: u32` (little-endian RGBA8)
//!     - if `1 <= code <= TILE_BYTES`: `sha256: [u8; 32]` + `payload: [u8; code]` (LZFSE if `code < TILE_BYTES`, raw if `code == TILE_BYTES`)

use std::collections::{BTreeMap, HashMap};
use std::fs::{self, File};
use std::io::{BufWriter, Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::Arc;
use parking_lot::{Condvar, Mutex};
use std::thread::JoinHandle;

use lzfse_rust::{LzfseEncoder, LzfseRingDecoder};
use serde::de::{self, MapAccess, SeqAccess, Visitor};
use serde::ser::SerializeSeq;
use serde::{Deserialize, Deserializer, Serialize, Serializer};
use sha2::{Digest, Sha256};
use uuid::Uuid;

use crate::error::{IoError, IoResult};
use crate::types::{
    uuid_upper, uuid_vec_upper, CanvasColorSpace, LayerData, LayerInfo, LayerKind, LayerMaskData,
    PaintingDocument, TileKey, TilePayload, DEFAULT_DPI, MAX_CANVAS_SIDE, MAX_UNIQUE_TILES,
    TILE_BYTES, TILE_SIDE,
};

pub const MAGIC_V1: &[u8; 11] = b"INKSTONE01\n";
pub const MAGIC_V2: &[u8; 11] = b"INKSTONE02\n";
pub const MAGIC_V3: &[u8; 11] = b"INKSTONE03\n";
pub const MAX_MANIFEST_BYTES: usize = 8 * 1024 * 1024;
/// Upper bound on a single `.inkstone` file read into memory (2 GiB; keeps `MAX_UNIQUE_TILES = 32_768`
/// for macOS 8K multi-layer parity while rejecting pathological/oversized files cleanly).
pub const MAX_INKSTONE_FILE_BYTES: u64 = 2 * 1024 * 1024 * 1024;
pub const REFERENCE_BIT: u32 = 1 << 31;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum InkstoneVersion {
    V1,
    V2,
    V3,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
struct MaskDescriptor {
    background: u8,
    enabled: bool,
}

/// Swift Codable stores `[UUID: MaskDescriptor]` as alternating keys and values.
/// Earlier Windows builds stored a JSON object, which remains readable.
#[derive(Debug)]
struct MaskDescriptors(BTreeMap<Uuid, MaskDescriptor>);

impl Serialize for MaskDescriptors {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        let mut sequence = serializer.serialize_seq(Some(self.0.len() * 2))?;
        for (id, descriptor) in &self.0 {
            let mut buffer = Uuid::encode_buffer();
            sequence.serialize_element(id.as_hyphenated().encode_upper(&mut buffer))?;
            sequence.serialize_element(descriptor)?;
        }
        sequence.end()
    }
}

impl<'de> Deserialize<'de> for MaskDescriptors {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct MaskVisitor;

        impl<'de> Visitor<'de> for MaskVisitor {
            type Value = MaskDescriptors;

            fn expecting(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
                f.write_str("alternating mask UUIDs and descriptors or a UUID-keyed object")
            }

            fn visit_seq<A: SeqAccess<'de>>(self, mut seq: A) -> Result<Self::Value, A::Error> {
                let mut masks = BTreeMap::new();
                while let Some(id) = seq.next_element()? {
                    let descriptor = seq.next_element()?.ok_or_else(|| {
                        de::Error::custom("missing descriptor after mask layer UUID")
                    })?;
                    if masks.insert(id, descriptor).is_some() {
                        return Err(de::Error::custom("duplicate mask layer UUID"));
                    }
                }
                Ok(MaskDescriptors(masks))
            }

            fn visit_map<A: MapAccess<'de>>(self, mut map: A) -> Result<Self::Value, A::Error> {
                let mut masks = BTreeMap::new();
                while let Some((id, descriptor)) = map.next_entry()? {
                    if masks.insert(id, descriptor).is_some() {
                        return Err(de::Error::custom("duplicate mask layer UUID"));
                    }
                }
                Ok(MaskDescriptors(masks))
            }
        }

        deserializer.deserialize_any(MaskVisitor)
    }
}

#[derive(Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct NativeManifest {
    width: u32,
    height: u32,
    #[serde(with = "uuid_vec_upper")]
    roots: Vec<Uuid>,
    #[serde(with = "uuid_upper")]
    active: Uuid,
    layers: Vec<LayerInfo>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    color_space: Option<CanvasColorSpace>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    dpi: Option<i64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    masks: Option<MaskDescriptors>,
}

impl NativeManifest {
    fn into_document(self, version: InkstoneVersion) -> IoResult<(PaintingDocument, Vec<Uuid>)> {
        let mut layers = HashMap::with_capacity(self.layers.len());
        let mut ordered_ids = Vec::with_capacity(self.layers.len());
        for info in self.layers {
            if layers.contains_key(&info.id) {
                return Err(IoError::Format("图层 ID 重复。".into()));
            }
            ordered_ids.push(info.id);
            layers.insert(info.id, LayerData::new(info));
        }

        let has_masks = version == InkstoneVersion::V3;
        let masks_non_empty = self.masks.as_ref().is_some_and(|m| !m.0.is_empty());
        if has_masks != masks_non_empty {
            return Err(IoError::Format("画稿蒙版目录无效。".into()));
        }

        if let Some(MaskDescriptors(masks)) = self.masks {
            for (id, desc) in masks {
                let layer = layers
                    .get_mut(&id)
                    .ok_or_else(|| IoError::Format("蒙版所属图层不存在。".into()))?;
                if layer.info.kind == LayerKind::Paper {
                    return Err(IoError::Format("蒙版所属图层无效。".into()));
                }
                let mut mask = LayerMaskData::new(desc.background);
                mask.enabled = desc.enabled;
                layer.layer_mask = Some(mask);
            }
        }

        let dpi = match self.dpi.filter(|&dpi| dpi > 0) {
            Some(dpi) => u32::try_from(dpi)
                .map_err(|_| IoError::Format("画稿分辨率超出范围。".into()))?,
            None => DEFAULT_DPI,
        };
        let doc = PaintingDocument {
            width: self.width,
            height: self.height,
            roots: self.roots,
            layers,
            active: self.active,
            color_space: self.color_space.unwrap_or(CanvasColorSpace::SRgb),
            dpi,
        };
        doc.validate()?;
        Ok((doc, ordered_ids))
    }
}

struct ByteCursor<'a> {
    data: &'a [u8],
    offset: usize,
}

impl<'a> ByteCursor<'a> {
    fn new(data: &'a [u8]) -> Self {
        Self { data, offset: 0 }
    }

    #[inline]
    fn remaining(&self) -> usize {
        self.data.len() - self.offset
    }

    fn take(&mut self, count: usize) -> IoResult<&'a [u8]> {
        if count > self.remaining() {
            return Err(IoError::Format("画稿数据不完整。".into()));
        }
        let slice = &self.data[self.offset..self.offset + count];
        self.offset += count;
        Ok(slice)
    }

    fn read_u32_le(&mut self) -> IoResult<u32> {
        let bytes = self.take(4)?;
        Ok(u32::from_le_bytes([bytes[0], bytes[1], bytes[2], bytes[3]]))
    }
}

fn read_bounded_file(path: &Path, max_bytes: u64) -> IoResult<Vec<u8>> {
    let file = File::open(path)?;
    let meta = file.metadata()?;
    if meta.len() > max_bytes {
        return Err(IoError::Format(format!(
            "画稿文件大小（{} 字节）超出支持上限。",
            meta.len()
        )));
    }
    let expected = usize::try_from(meta.len())
        .map_err(|_| IoError::Format("画稿文件大小超出内存地址范围。".into()))?;
    let mut data = Vec::new();
    data.try_reserve_exact(expected)
        .map_err(|_| IoError::Format("内存不足，无法读取画稿文件。".into()))?;
    let mut limited = file.take(max_bytes.saturating_add(1));
    limited.read_to_end(&mut data)?;
    if (data.len() as u64) > max_bytes {
        return Err(IoError::Format("画稿文件大小超出支持上限。".into()));
    }
    Ok(data)
}

fn unpack_lzfse_tile(
    encoded: &[u8],
    pixels: &mut Vec<u8>,
    decoder: &mut LzfseRingDecoder,
) -> IoResult<()> {
    pixels.clear();
    if encoded.len() == TILE_BYTES {
        if pixels.capacity() < TILE_BYTES {
            pixels
                .try_reserve_exact(TILE_BYTES)
                .map_err(|_| IoError::Format("像素块内存分配失败。".into()))?;
        }
        pixels.extend_from_slice(encoded);
        return Ok(());
    }
    let max_out = TILE_BYTES + 1;
    if pixels.capacity() < max_out {
        pixels
            .try_reserve_exact(max_out)
            .map_err(|_| IoError::Format("像素块内存分配失败。".into()))?;
    }
    let mut bounded = decoder.reader_bytes(encoded).take(max_out as u64);
    bounded
        .read_to_end(pixels)
        .map_err(|_| IoError::Format("像素块解压失败。".into()))?;
    if pixels.len() != TILE_BYTES {
        return Err(IoError::Format("像素块解压长度无效。".into()));
    }
    Ok(())
}

/// Scans an existing `.inkstone` v2/v3 file to reuse already-compressed tile payloads
/// whose SHA-256 checksum and decoded contents match. Any error returns an empty cache.
fn read_reusable_payloads(path: &Path) -> HashMap<[u8; 32], Arc<[u8]>> {
    let Ok(data) = read_bounded_file(path, MAX_INKSTONE_FILE_BYTES) else {
        return HashMap::new();
    };
    let mut input = ByteCursor::new(&data);
    let Ok(header) = input.take(MAGIC_V2.len()) else {
        return HashMap::new();
    };
    if header != MAGIC_V2 && header != MAGIC_V3 {
        return HashMap::new();
    }
    let Ok(manifest_size) = input.read_u32_le() else {
        return HashMap::new();
    };
    if (manifest_size as usize) >= MAX_MANIFEST_BYTES {
        return HashMap::new();
    }
    if input.take(manifest_size as usize).is_err() {
        return HashMap::new();
    }
    let Ok(count) = input.read_u32_le() else {
        return HashMap::new();
    };
    let max_tiles_per_side = MAX_CANVAS_SIDE.div_ceil(TILE_SIDE) as usize;
    let max_records = 8192usize * max_tiles_per_side * max_tiles_per_side;
    if (count as usize) > max_records || (count as usize) > input.remaining() / 16 {
        return HashMap::new();
    }
    let mut payloads = HashMap::new();
    for _ in 0..count {
        if input.take(12).is_err() {
            return HashMap::new();
        }
        let Ok(code) = input.read_u32_le() else {
            return HashMap::new();
        };
        if code >= REFERENCE_BIT {
            continue;
        }
        if code == 0 {
            if input.take(4).is_err() {
                return HashMap::new();
            }
            continue;
        }
        if (code as usize) > TILE_BYTES || payloads.len() >= MAX_UNIQUE_TILES {
            return HashMap::new();
        }
        let Ok(digest_slice) = input.take(32) else {
            return HashMap::new();
        };
        let Ok(payload) = input.take(code as usize) else {
            return HashMap::new();
        };
        let mut digest = [0u8; 32];
        digest.copy_from_slice(digest_slice);
        let mut owned = Vec::new();
        if owned.try_reserve_exact(payload.len()).is_err() {
            return HashMap::new();
        }
        owned.extend_from_slice(payload);
        payloads.insert(digest, Arc::from(owned.into_boxed_slice()));
    }
    payloads
}

/// Number of worker threads used per `.inkstone` save. Capped at 16 to bound per-worker
/// `LzfseEncoder` scratch memory (~600 KiB each) while saturating parallel tile compression.
fn encode_workers() -> usize {
    std::thread::available_parallelism()
        .map(|n| n.get())
        .unwrap_or(1)
        .clamp(1, 16)
}

/// Number of tile entries processed per streaming batch (caps peak RAM to O(batch)).
const ENCODE_BATCH_TILES: usize = 128;

struct TileEntry<'a> {
    plane: u32,
    key: TileKey,
    payload: &'a TilePayload,
}

#[derive(Clone, Copy)]
enum PrecomputedTile {
    Uniform(u32),
    Hashed([u8; 32]),
}

struct CompressTask {
    pixels: Arc<[u8; TILE_BYTES]>,
    reusable: Option<Arc<[u8]>>,
}

enum EncodedPayload {
    Reused(Arc<[u8]>),
    Compressed(Vec<u8>),
    Raw(Arc<[u8; TILE_BYTES]>),
}

impl EncodedPayload {
    fn as_bytes(&self) -> &[u8] {
        match self {
            Self::Reused(arc) => arc.as_ref(),
            Self::Compressed(vec) => vec.as_slice(),
            Self::Raw(arc) => arc.as_ref(),
        }
    }
}

enum BatchRecord {
    /// Header-only record (back-reference or solid color) stored in `inline_arena`.
    Inline { offset: usize, len: usize },
    /// Full tile definition (either verified-reused or freshly compressed), written in order.
    Payload {
        plane: u32,
        key: TileKey,
        digest: [u8; 32],
        task_idx: usize,
    },
}

struct WorkerScratch {
    lzfse: LzfseEncoder,
    lzfse_dec: LzfseRingDecoder,
    packed: Vec<u8>,
    decoded: Vec<u8>,
}

impl WorkerScratch {
    fn new() -> Self {
        Self {
            lzfse: LzfseEncoder::default(),
            lzfse_dec: LzfseRingDecoder::default(),
            packed: Vec::with_capacity(TILE_BYTES),
            decoded: Vec::with_capacity(TILE_BYTES + 1),
        }
    }

    fn execute_compress(&mut self, task: &CompressTask) -> EncodedPayload {
        let raw: &[u8] = task.pixels.as_ref();
        if let Some(existing) = &task.reusable {
            if unpack_lzfse_tile(existing, &mut self.decoded, &mut self.lzfse_dec).is_ok()
                && self.decoded.as_slice() == raw
            {
                return EncodedPayload::Reused(Arc::clone(existing));
            }
        }
        self.packed.clear();
        let encode_ok = self.lzfse.encode_bytes(raw, &mut self.packed).is_ok();
        if encode_ok && !self.packed.is_empty() && self.packed.len() < TILE_BYTES {
            // Clone exact compressed bytes so `self.packed` retains its TILE_BYTES capacity.
            EncodedPayload::Compressed(self.packed.clone())
        } else {
            EncodedPayload::Raw(Arc::clone(&task.pixels))
        }
    }
}

fn precompute_tile(raw: &[u8]) -> PrecomputedTile {
    if let Some(uniform) = TilePayload::constant_pixel(raw) {
        PrecomputedTile::Uniform(uniform)
    } else {
        PrecomputedTile::Hashed(Sha256::digest(raw).into())
    }
}

enum BatchJob {
    Precompute {
        arcs: Vec<Arc<[u8; TILE_BYTES]>>,
        next: AtomicUsize,
        out: Mutex<Vec<(usize, PrecomputedTile)>>,
    },
    Compress {
        tasks: Vec<CompressTask>,
        next: AtomicUsize,
        out: Mutex<Vec<(usize, EncodedPayload)>>,
    },
}

struct PoolShared {
    state: Mutex<PoolState>,
    work_cv: Condvar,
    done_cv: Condvar,
}

struct PoolState {
    generation: u64,
    active_workers: usize,
    shutdown: bool,
    job: Option<Arc<BatchJob>>,
}

struct PoolShutdownGuard<'a>(&'a PoolShared);

impl Drop for PoolShutdownGuard<'_> {
    fn drop(&mut self) {
        let mut st = self.0.state.lock();
        st.shutdown = true;
        st.job = None;
        self.0.work_cv.notify_all();
    }
}

struct WorkerCompletionGuard<'a>(&'a PoolShared);

impl Drop for WorkerCompletionGuard<'_> {
    fn drop(&mut self) {
        let mut st = self.0.state.lock();
        st.active_workers = st.active_workers.saturating_sub(1);
        if st.active_workers == 0 {
            self.0.done_cv.notify_one();
        }
    }
}

impl PoolShared {
    fn new() -> Self {
        Self {
            state: Mutex::new(PoolState {
                generation: 0,
                active_workers: 0,
                shutdown: false,
                job: None,
            }),
            work_cv: Condvar::new(),
            done_cv: Condvar::new(),
        }
    }

    fn worker_loop(&self) {
        let mut scratch = WorkerScratch::new();
        let mut seen_gen = 0u64;
        loop {
            let next_job = {
                let mut st = self.state.lock();
                while st.generation == seen_gen && !st.shutdown {
                    self.work_cv.wait(&mut st);
                }
                if st.shutdown {
                    return;
                }
                seen_gen = st.generation;
                st.job.clone()
            };
            let _done_guard = WorkerCompletionGuard(self);
            if let Some(job) = next_job {
                let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| match job.as_ref() {
                    BatchJob::Precompute { arcs, next, out } => {
                        let mut local = Vec::new();
                        loop {
                            let idx = next.fetch_add(1, Ordering::Relaxed);
                            if idx >= arcs.len() {
                                break;
                            }
                            local.push((idx, precompute_tile(arcs[idx].as_ref())));
                        }
                        if !local.is_empty() {
                            out.lock().extend(local);
                        }
                    }
                    BatchJob::Compress { tasks, next, out } => {
                        let mut local = Vec::new();
                        loop {
                            let idx = next.fetch_add(1, Ordering::Relaxed);
                            if idx >= tasks.len() {
                                break;
                            }
                            local.push((idx, scratch.execute_compress(&tasks[idx])));
                        }
                        if !local.is_empty() {
                            out.lock().extend(local);
                        }
                    }
                }));
                drop(job);
            }
            drop(_done_guard);
        }
    }

    fn run_job(&self, worker_count: usize, job: Arc<BatchJob>) {
        {
            let mut st = self.state.lock();
            st.generation += 1;
            st.active_workers = worker_count;
            st.job = Some(job);
            self.work_cv.notify_all();
        }
        let mut st = self.state.lock();
        while st.active_workers > 0 {
            self.done_cv.wait(&mut st);
        }
        st.job = None;
    }
}

struct TileEncoder {
    reusable: HashMap<[u8; 32], Arc<[u8]>>,
    /// Pointer identity cache for shared `Arc<[u8; TILE_BYTES]>` tiles. `None` = transparent (omitted).
    objects: HashMap<usize, Option<u32>>,
    colors: HashMap<u32, u32>,
    hashes: HashMap<[u8; 32], Vec<(u32, Arc<[u8; TILE_BYTES]>)>>,
    definitions: u32,
    inline_arena: Vec<u8>,
    batch_records: Vec<BatchRecord>,
    batch_tasks: Vec<CompressTask>,
    serial_scratch: Option<WorkerScratch>,
}

impl TileEncoder {
    fn new(reusable: HashMap<[u8; 32], Arc<[u8]>>, need_serial_scratch: bool) -> Self {
        Self {
            reusable,
            objects: HashMap::new(),
            colors: HashMap::new(),
            hashes: HashMap::new(),
            definitions: 0,
            inline_arena: Vec::with_capacity(ENCODE_BATCH_TILES * 20),
            batch_records: Vec::with_capacity(ENCODE_BATCH_TILES),
            batch_tasks: Vec::with_capacity(ENCODE_BATCH_TILES),
            serial_scratch: need_serial_scratch.then(WorkerScratch::new),
        }
    }

    fn alloc_id(&mut self) -> IoResult<u32> {
        if (self.definitions as usize) >= MAX_UNIQUE_TILES {
            return Err(IoError::Format("画稿独立像素块数量超出范围。".into()));
        }
        let id = self.definitions;
        self.definitions += 1;
        Ok(id)
    }

    #[inline]
    fn push_ref(&mut self, plane: u32, key: TileKey, code: u32) {
        let offset = self.inline_arena.len();
        self.inline_arena.extend_from_slice(&plane.to_le_bytes());
        self.inline_arena.extend_from_slice(&key.x.to_le_bytes());
        self.inline_arena.extend_from_slice(&key.y.to_le_bytes());
        self.inline_arena.extend_from_slice(&code.to_le_bytes());
        self.batch_records.push(BatchRecord::Inline { offset, len: 16 });
    }

    #[inline]
    fn push_solid_def(&mut self, plane: u32, key: TileKey, rgba: u32) {
        let offset = self.inline_arena.len();
        self.inline_arena.extend_from_slice(&plane.to_le_bytes());
        self.inline_arena.extend_from_slice(&key.x.to_le_bytes());
        self.inline_arena.extend_from_slice(&key.y.to_le_bytes());
        self.inline_arena.extend_from_slice(&0u32.to_le_bytes());
        self.inline_arena.extend_from_slice(&rgba.to_le_bytes());
        self.batch_records.push(BatchRecord::Inline { offset, len: 20 });
    }

    /// Processes one batch of tile entries in exact submission order and streams the
    /// finished binary records straight into `out` (O(batch) peak memory).
    fn encode_batch<W: Write>(
        &mut self,
        batch: &[TileEntry<'_>],
        pool: Option<(&PoolShared, usize)>,
        out: &mut W,
    ) -> IoResult<u32> {
        self.inline_arena.clear();
        self.batch_records.clear();
        self.batch_tasks.clear();

        // Stage A: precompute `constant_pixel` + `Sha256` for unseen unique `Pixels` Arcs.
        let mut unique_arcs: Vec<Arc<[u8; TILE_BYTES]>> = Vec::new();
        let mut ptr_to_idx: HashMap<usize, usize> = HashMap::new();
        for entry in batch {
            if let TilePayload::Pixels(arc) = entry.payload {
                let ptr = Arc::as_ptr(arc) as usize;
                if !self.objects.contains_key(&ptr) && !ptr_to_idx.contains_key(&ptr) {
                    let idx = unique_arcs.len();
                    ptr_to_idx.insert(ptr, idx);
                    unique_arcs.push(Arc::clone(arc));
                }
            }
        }

        let precomputed: Vec<PrecomputedTile> = if unique_arcs.is_empty() {
            Vec::new()
        } else if let Some((shared, workers)) = pool.filter(|&(_, w)| w > 1 && unique_arcs.len() >= 2) {
            let count = unique_arcs.len();
            let job = Arc::new(BatchJob::Precompute {
                arcs: unique_arcs,
                next: AtomicUsize::new(0),
                out: Mutex::new(Vec::with_capacity(count)),
            });
            shared.run_job(workers, Arc::clone(&job));
            let mut results = match Arc::try_unwrap(job) {
                Ok(BatchJob::Precompute { out, .. }) => out.into_inner(),
                _ => unreachable!("all workers finished before run_job returned"),
            };
            results.sort_unstable_by_key(|(idx, _)| *idx);
            if results.len() != count {
                return Err(IoError::Io(std::io::Error::other(
                    "parallel tile precompute failed",
                )));
            }
            results.into_iter().map(|(_, v)| v).collect()
        } else {
            unique_arcs
                .iter()
                .map(|arc| precompute_tile(arc.as_ref()))
                .collect()
        };

        // Stage B: sequential deterministic deduplication & ID assignment in submission order.
        let mut written_count: u32 = 0;
        for entry in batch {
            let plane = entry.plane;
            let key = entry.key;
            match entry.payload {
                TilePayload::Solid(rgba) => {
                    if *rgba == 0 {
                        continue;
                    }
                    if let Some(&existing) = self.colors.get(rgba) {
                        self.push_ref(plane, key, REFERENCE_BIT | existing);
                    } else {
                        let id = self.alloc_id()?;
                        self.colors.insert(*rgba, id);
                        self.push_solid_def(plane, key, *rgba);
                    }
                    written_count += 1;
                }
                TilePayload::Pixels(arc) => {
                    let ptr = Arc::as_ptr(arc) as usize;
                    if let Some(cached) = self.objects.get(&ptr) {
                        if let Some(existing) = cached {
                            self.push_ref(plane, key, REFERENCE_BIT | *existing);
                            written_count += 1;
                        }
                        continue;
                    }

                    let pre = precomputed[ptr_to_idx[&ptr]];
                    match pre {
                        PrecomputedTile::Uniform(0) => {
                            self.objects.insert(ptr, None);
                            continue;
                        }
                        PrecomputedTile::Uniform(uniform) => {
                            if let Some(&existing) = self.colors.get(&uniform) {
                                self.objects.insert(ptr, Some(existing));
                                self.push_ref(plane, key, REFERENCE_BIT | existing);
                            } else {
                                let id = self.alloc_id()?;
                                self.colors.insert(uniform, id);
                                self.objects.insert(ptr, Some(id));
                                self.push_solid_def(plane, key, uniform);
                            }
                            written_count += 1;
                            continue;
                        }
                        PrecomputedTile::Hashed(digest) => {
                            let raw: &[u8] = arc.as_ref();
                            let mut dup_id = None;
                            if let Some(candidates) = self.hashes.get(&digest) {
                                for (existing_id, other_arc) in candidates {
                                    if other_arc.as_ref() == raw {
                                        dup_id = Some(*existing_id);
                                        break;
                                    }
                                }
                            }
                            if let Some(existing_id) = dup_id {
                                self.objects.insert(ptr, Some(existing_id));
                                self.push_ref(plane, key, REFERENCE_BIT | existing_id);
                                written_count += 1;
                                continue;
                            }

                            let id = self.alloc_id()?;
                            self.objects.insert(ptr, Some(id));
                            self.hashes
                                .entry(digest)
                                .or_default()
                                .push((id, Arc::clone(arc)));

                            let task_idx = self.batch_tasks.len();
                            self.batch_tasks.push(CompressTask {
                                pixels: Arc::clone(arc),
                                reusable: self.reusable.get(&digest).map(Arc::clone),
                            });
                            self.batch_records.push(BatchRecord::Payload {
                                plane,
                                key,
                                digest,
                                task_idx,
                            });
                            written_count += 1;
                        }
                    }
                }
            }
        }

        // Stage C: compress (and/or verify reusable) tile payloads in parallel.
        let tasks = std::mem::take(&mut self.batch_tasks);
        let payloads: Vec<EncodedPayload> = if tasks.is_empty() {
            Vec::new()
        } else if let Some((shared, workers)) = pool.filter(|&(_, w)| w > 1 && tasks.len() >= 2) {
            let count = tasks.len();
            let job = Arc::new(BatchJob::Compress {
                tasks,
                next: AtomicUsize::new(0),
                out: Mutex::new(Vec::with_capacity(count)),
            });
            shared.run_job(workers, Arc::clone(&job));
            let mut results = match Arc::try_unwrap(job) {
                Ok(BatchJob::Compress { out, .. }) => out.into_inner(),
                _ => unreachable!("all workers finished before run_job returned"),
            };
            results.sort_unstable_by_key(|(idx, _)| *idx);
            if results.len() != count {
                return Err(IoError::Io(std::io::Error::other(
                    "parallel tile compression failed",
                )));
            }
            results.into_iter().map(|(_, p)| p).collect()
        } else {
            let scratch = self.serial_scratch.get_or_insert_with(WorkerScratch::new);
            tasks.iter().map(|t| scratch.execute_compress(t)).collect()
        };

        // Stage D: stream finished records in exact submission order straight to `out`.
        for record in &self.batch_records {
            match *record {
                BatchRecord::Inline { offset, len } => {
                    out.write_all(&self.inline_arena[offset..offset + len])?;
                }
                BatchRecord::Payload {
                    plane,
                    key,
                    digest,
                    task_idx,
                } => {
                    let bytes = payloads[task_idx].as_bytes();
                    out.write_all(&plane.to_le_bytes())?;
                    out.write_all(&key.x.to_le_bytes())?;
                    out.write_all(&key.y.to_le_bytes())?;
                    out.write_all(&(bytes.len() as u32).to_le_bytes())?;
                    out.write_all(&digest)?;
                    out.write_all(bytes)?;
                }
            }
        }

        Ok(written_count)
    }
}

struct TileDecoder {
    definitions: Vec<Option<TilePayload>>,
    legacy_payloads: HashMap<[u8; 32], Vec<(Vec<u8>, Option<TilePayload>)>>,
    colors: HashMap<u32, TilePayload>,
    unique_count: usize,
    pixels: Vec<u8>,
    lzfse: LzfseRingDecoder,
}

impl TileDecoder {
    fn new() -> Self {
        Self {
            definitions: Vec::new(),
            legacy_payloads: HashMap::new(),
            colors: HashMap::new(),
            unique_count: 0,
            pixels: Vec::with_capacity(TILE_BYTES + 1),
            lzfse: LzfseRingDecoder::default(),
        }
    }

    fn alloc_pixels_from_scratch(&mut self) -> IoResult<TilePayload> {
        if self.unique_count >= MAX_UNIQUE_TILES {
            return Err(IoError::Format("画稿独立像素块数量超出范围。".into()));
        }
        if self.pixels.len() != TILE_BYTES {
            return Err(IoError::Format("像素块解压长度无效。".into()));
        }
        let mut buf = Vec::<u8>::new();
        buf.try_reserve_exact(TILE_BYTES)
            .map_err(|_| IoError::Format("内存不足，无法加载画稿像素块。".into()))?;
        buf.extend_from_slice(&self.pixels);
        let boxed: Box<[u8; TILE_BYTES]> = buf
            .into_boxed_slice()
            .try_into()
            .map_err(|_| IoError::Format("像素块分配失败。".into()))?;
        self.unique_count += 1;
        Ok(TilePayload::Pixels(Arc::from(boxed)))
    }

    fn solid(&mut self, color: u32) -> IoResult<Option<TilePayload>> {
        if color == 0 {
            return Ok(None);
        }
        if let Some(found) = self.colors.get(&color) {
            return Ok(Some(found.clone()));
        }
        if self.unique_count >= MAX_UNIQUE_TILES {
            return Err(IoError::Format("画稿独立像素块数量超出范围。".into()));
        }
        self.unique_count += 1;
        let payload = TilePayload::Solid(color);
        self.colors.insert(color, payload.clone());
        Ok(Some(payload))
    }

    fn decode_payload(
        &mut self,
        encoded: &[u8],
        checksum: Option<&[u8]>,
    ) -> IoResult<Option<TilePayload>> {
        unpack_lzfse_tile(encoded, &mut self.pixels, &mut self.lzfse)?;
        if let Some(expected) = checksum {
            let actual: [u8; 32] = Sha256::digest(&self.pixels).into();
            if actual.as_slice() != expected {
                return Err(IoError::Format("画稿像素块校验失败。".into()));
            }
        }
        if let Some(color) = TilePayload::constant_pixel(&self.pixels) {
            return self.solid(color);
        }
        let payload = self.alloc_pixels_from_scratch()?;
        Ok(Some(payload))
    }

    fn read_record(
        &mut self,
        code: u32,
        input: &mut ByteCursor<'_>,
        legacy: bool,
    ) -> IoResult<Option<TilePayload>> {
        if !legacy && code >= REFERENCE_BIT {
            let index = (code - REFERENCE_BIT) as usize;
            return self
                .definitions
                .get(index)
                .cloned()
                .ok_or_else(|| IoError::Format("像素块引用无效。".into()));
        }
        if !legacy && self.definitions.len() >= MAX_UNIQUE_TILES {
            return Err(IoError::Format("画稿独立像素块数量超出范围。".into()));
        }
        let tile = if !legacy && code == 0 {
            let color = input.read_u32_le()?;
            self.solid(color)?
        } else {
            if code == 0 || (code as usize) > TILE_BYTES {
                return Err(IoError::Format("画稿像素块无效。".into()));
            }
            let checksum = if legacy { None } else { Some(input.take(32)?) };
            let encoded = input.take(code as usize)?;
            if legacy {
                let digest: [u8; 32] = Sha256::digest(encoded).into();
                if let Some(list) = self.legacy_payloads.get(&digest) {
                    if let Some((_, cached)) = list.iter().find(|(bytes, _)| bytes.as_slice() == encoded) {
                        return Ok(cached.clone());
                    }
                }
                let decoded = self.decode_payload(encoded, None)?;
                if self.legacy_payloads.len() < MAX_UNIQUE_TILES {
                    self.legacy_payloads
                        .entry(digest)
                        .or_default()
                        .push((encoded.to_vec(), decoded.clone()));
                }
                decoded
            } else {
                self.decode_payload(encoded, checksum)?
            }
        };
        if !legacy {
            self.definitions.push(tile.clone());
        }
        Ok(tile)
    }
}

struct TempFileGuard {
    path: PathBuf,
    armed: bool,
}

impl TempFileGuard {
    fn new(path: PathBuf) -> Self {
        Self { path, armed: true }
    }

    fn disarm(&mut self) {
        self.armed = false;
    }
}

impl Drop for TempFileGuard {
    fn drop(&mut self) {
        if self.armed {
            let _ = fs::remove_file(&self.path);
        }
    }
}

/// Atomically writes `doc` to `path` in `.inkstone` v2 (no masks) or v3 (with masks) format.
///
/// Reuses matching compressed payloads when overwriting an existing `.inkstone` file,
/// writes to a hidden temporary file in the same directory, fsyncs, and atomically replaces `path`.
pub fn write_inkstone(doc: &PaintingDocument, path: &Path) -> IoResult<()> {
    write_inkstone_with_workers(doc, path, encode_workers())
}

fn write_inkstone_with_workers(
    doc: &PaintingDocument,
    path: &Path,
    max_workers: usize,
) -> IoResult<()> {
    doc.validate()?;

    let mut layers: Vec<&LayerData> = doc.layers.values().collect();
    layers.sort_by(|a, b| {
        let sa = a.info.id.as_hyphenated().encode_upper(&mut Uuid::encode_buffer()).to_string();
        let sb = b.info.id.as_hyphenated().encode_upper(&mut Uuid::encode_buffer()).to_string();
        sa.cmp(&sb)
    });

    let mut masks = BTreeMap::new();
    for layer in &layers {
        if let Some(mask) = &layer.layer_mask {
            masks.insert(
                layer.info.id,
                MaskDescriptor {
                    background: mask.background,
                    enabled: mask.enabled,
                },
            );
        }
    }

    let has_masks = !masks.is_empty();
    let header = if has_masks { MAGIC_V3 } else { MAGIC_V2 };
    let manifest = NativeManifest {
        width: doc.width,
        height: doc.height,
        roots: doc.roots.clone(),
        active: doc.active,
        layers: layers.iter().map(|l| l.info.clone()).collect(),
        color_space: Some(doc.color_space),
        dpi: Some(i64::from(doc.dpi)),
        masks: has_masks.then_some(MaskDescriptors(masks)),
    };

    let json = serde_json::to_vec(&manifest)?;
    if json.len() >= MAX_MANIFEST_BYTES {
        return Err(IoError::Format("画稿目录超出范围。".into()));
    }

    let parent = path
        .parent()
        .filter(|p| !p.as_os_str().is_empty())
        .unwrap_or_else(|| Path::new("."));
    fs::create_dir_all(parent)?;

    let reusable = read_reusable_payloads(path);

    let temp_path = parent.join(format!(".inkstone-{}", Uuid::new_v4()));
    let mut temp_guard = TempFileGuard::new(temp_path.clone());
    let file = File::create(&temp_path)?;
    let mut out = BufWriter::with_capacity(TILE_BYTES, file);

    out.write_all(header)?;
    out.write_all(&(json.len() as u32).to_le_bytes())?;
    out.write_all(&json)?;
    let count_offset = (header.len() + 4 + json.len()) as u64;
    out.write_all(&0u32.to_le_bytes())?;

    let layer_count = layers.len() as u32;
    let mut entries: Vec<TileEntry<'_>> = Vec::new();
    let mut pixel_tile_count: usize = 0;

    for (i, layer) in layers.iter().enumerate() {
        let mut keys: Vec<TileKey> = layer.tiles.keys().copied().collect();
        keys.sort();
        for key in keys {
            if let Some(tile) = layer.tiles.get(&key) {
                if matches!(tile, TilePayload::Pixels(_)) {
                    pixel_tile_count += 1;
                }
                entries.push(TileEntry {
                    plane: i as u32,
                    key,
                    payload: tile,
                });
            }
        }
        if let Some(mask) = &layer.layer_mask {
            let mut mkeys: Vec<TileKey> = mask.tiles.keys().copied().collect();
            mkeys.sort();
            for key in mkeys {
                if let Some(tile) = mask.tiles.get(&key) {
                    if matches!(tile, TilePayload::Pixels(_)) {
                        pixel_tile_count += 1;
                    }
                    entries.push(TileEntry {
                        plane: i as u32 + layer_count,
                        key,
                        payload: tile,
                    });
                }
            }
        }
    }

    let worker_count = if max_workers <= 1 || pixel_tile_count < 2 {
        1
    } else {
        max_workers.clamp(1, 16).min(pixel_tile_count)
    };
    let mut encoder = TileEncoder::new(reusable, worker_count == 1);
    let mut count: u32 = 0;

    if worker_count == 1 {
        for batch in entries.chunks(ENCODE_BATCH_TILES) {
            count += encoder.encode_batch(batch, None, &mut out)?;
        }
    } else {
        let shared = PoolShared::new();
        std::thread::scope(|scope| -> IoResult<()> {
            let _shutdown = PoolShutdownGuard(&shared);
            for _ in 0..worker_count {
                scope.spawn(|| shared.worker_loop());
            }
            for batch in entries.chunks(ENCODE_BATCH_TILES) {
                count += encoder.encode_batch(batch, Some((&shared, worker_count)), &mut out)?;
            }
            Ok(())
        })?;
    }

    out.flush()?;
    let mut file = out.into_inner().map_err(|e| e.into_error())?;
    file.seek(SeekFrom::Start(count_offset))?;
    file.write_all(&count.to_le_bytes())?;
    file.flush()?;
    file.sync_all()?;
    drop(file);

    fs::rename(&temp_path, path)?;
    temp_guard.disarm();
    Ok(())
}

/// Reads `.inkstone` v1, v2, or v3 bytes into a `PaintingDocument`.
pub fn read_inkstone_bytes(data: &[u8]) -> IoResult<PaintingDocument> {
    if (data.len() as u64) > MAX_INKSTONE_FILE_BYTES {
        return Err(IoError::Format("画稿文件大小超出安全上限。".into()));
    }
    let mut input = ByteCursor::new(data);
    let header = input.take(MAGIC_V2.len())?;
    let version = if header == MAGIC_V1 {
        InkstoneVersion::V1
    } else if header == MAGIC_V2 {
        InkstoneVersion::V2
    } else if header == MAGIC_V3 {
        InkstoneVersion::V3
    } else {
        return Err(IoError::Format("无法识别这个画稿格式。".into()));
    };
    let legacy = version == InkstoneVersion::V1;

    let length = input.read_u32_le()? as usize;
    if length == 0 || length >= MAX_MANIFEST_BYTES {
        return Err(IoError::Format("画稿目录无效。".into()));
    }
    let manifest_bytes = input.take(length)?;
    let meta: NativeManifest = serde_json::from_slice(manifest_bytes)
        .map_err(|e| IoError::Format(format!("画稿目录解析失败: {e}")))?;

    let (mut doc, ordered_ids) = meta.into_document(version)?;
    let layer_count = ordered_ids.len();
    let cols = doc.tile_cols();
    let rows = doc.tile_rows();
    let layer_area = (cols as usize) * (rows as usize);
    let paint_count = ordered_ids
        .iter()
        .filter(|id| doc.layers[id].info.kind == LayerKind::Paint)
        .count();
    let mask_count = doc
        .layers
        .values()
        .filter(|l| l.layer_mask.is_some())
        .count();

    let count = input.read_u32_le()? as usize;
    let max_count = layer_area * (paint_count + mask_count);
    if count > max_count || count > input.remaining() / 16 {
        return Err(IoError::Format("画稿像素块数量无效。".into()));
    }

    let has_masks = version == InkstoneVersion::V3;
    let total_slots = layer_area * layer_count * if has_masks { 2 } else { 1 };
    let mut occupied = if count == 0 {
        Vec::new()
    } else {
        vec![0u64; total_slots.div_ceil(64)]
    };

    let mut decoder = TileDecoder::new();
    for _ in 0..count {
        let plane = input.read_u32_le()? as usize;
        let x = input.read_u32_le()?;
        let y = input.read_u32_le()?;
        let code = input.read_u32_le()?;

        let is_mask = plane >= layer_count;
        let index = if is_mask { plane - layer_count } else { plane };
        if index >= layer_count || x >= cols || y >= rows {
            return Err(IoError::Format("画稿像素块无效。".into()));
        }
        let layer_id = ordered_ids[index];
        let layer = doc
            .layers
            .get_mut(&layer_id)
            .ok_or_else(|| IoError::Format("画稿像素块所属图层不存在。".into()))?;
        let valid_plane = if is_mask {
            layer.layer_mask.is_some()
        } else {
            layer.info.kind == LayerKind::Paint
        };
        if !valid_plane {
            return Err(IoError::Format("画稿像素块无效。".into()));
        }

        let pos = plane * layer_area + (y as usize) * (cols as usize) + (x as usize);
        let word_idx = pos / 64;
        let bit = 1u64 << (pos % 64);
        if occupied[word_idx] & bit != 0 {
            return Err(IoError::Format("像素块重复。".into()));
        }
        occupied[word_idx] |= bit;

        if let Some(tile) = decoder.read_record(code, &mut input, legacy)? {
            let key = TileKey::new(x, y);
            if is_mask {
                if let Some(mask) = layer.layer_mask.as_mut() {
                    mask.tiles.insert(key, tile);
                }
            } else {
                layer.tiles.insert(key, tile);
            }
        }
    }

    if !legacy && input.remaining() != 0 {
        return Err(IoError::Format("画稿含有未识别的数据。".into()));
    }

    Ok(doc)
}

/// Reads `.inkstone` v1, v2, or v3 from a file path (with file-size guard and fallible allocation).
pub fn read_inkstone(path: &Path) -> IoResult<PaintingDocument> {
    let data = read_bounded_file(path, MAX_INKSTONE_FILE_BYTES)?;
    read_inkstone_bytes(&data)
}

type SaveCallback = Box<dyn FnOnce(IoResult<()>) + Send>;

struct PendingSave {
    doc: PaintingDocument,
    path: PathBuf,
    generation: u64,
    callback: Option<SaveCallback>,
}

struct SaverState {
    pending: Option<PendingSave>,
    active: bool,
    shutdown: bool,
    latest_generation: u64,
    last_error: Option<String>,
}

/// Snapshot-based asynchronous background saver for `.inkstone` documents.
///
/// Rapid save requests coalesce to the latest immutable `PaintingDocument` snapshot so
/// older stale snapshots never overwrite newer edits, and `flush()` blocks until the
/// latest queued snapshot is persisted to disk.
pub struct SnapshotSaver {
    shared: Arc<(Mutex<SaverState>, Condvar)>,
    worker: Option<JoinHandle<()>>,
}

impl SnapshotSaver {
    pub fn new() -> Self {
        let shared = Arc::new((
            Mutex::new(SaverState {
                pending: None,
                active: false,
                shutdown: false,
                latest_generation: 0,
                last_error: None,
            }),
            Condvar::new(),
        ));
        let worker_shared = Arc::clone(&shared);
        let worker = std::thread::Builder::new()
            .name("inkstone-snapshot-saver".into())
            .spawn(move || Self::worker_loop(worker_shared))
            .expect("failed to spawn snapshot saver thread");
        Self {
            shared,
            worker: Some(worker),
        }
    }

    fn worker_loop(shared: Arc<(Mutex<SaverState>, Condvar)>) {
        let (lock, cv) = &*shared;
        loop {
            let job = {
                let mut state = lock.lock();
                while state.pending.is_none() && !state.shutdown {
                    cv.wait(&mut state);
                }
                if state.shutdown && state.pending.is_none() {
                    return;
                }
                state.active = true;
                state.pending.take().unwrap()
            };

            let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                write_inkstone(&job.doc, &job.path)
            })).unwrap_or_else(|_| Err(IoError::Io(std::io::Error::other("Snapshot writer panicked"))));

            {
                let mut state = lock.lock();
                match &result {
                    Ok(()) => {
                        if state.latest_generation == job.generation {
                            state.last_error = None;
                        }
                    }
                    Err(e) => {
                        state.last_error = Some(e.to_string());
                    }
                }
                state.active = false;
                cv.notify_all();
            }

            if let Some(cb) = job.callback {
                // A client callback must not strand subsequent flushes on a dead worker.
                let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| cb(result)));
            }
        }
    }

    /// Enqueues an immutable document snapshot to be saved on the background thread.
    /// Any previously queued but unstarted snapshot is superseded.
    pub fn enqueue(
        &self,
        doc: PaintingDocument,
        path: PathBuf,
        callback: Option<SaveCallback>,
    ) -> u64 {
        let (lock, cv) = &*self.shared;
        let mut state = lock.lock();
        state.latest_generation += 1;
        let gen = state.latest_generation;
        let replaced = state.pending.replace(PendingSave {
            doc,
            path,
            generation: gen,
            callback,
        });
        cv.notify_all();
        drop(state);
        drop(replaced);
        gen
    }

    /// Blocks until all active and pending snapshot saves have completed.
    pub fn flush(&self) -> IoResult<()> {
        let (lock, cv) = &*self.shared;
        let mut state = lock.lock();
        while state.active || state.pending.is_some() {
            cv.wait(&mut state);
        }
        if let Some(err) = state.last_error.take() {
            return Err(IoError::Io(std::io::Error::other(err)));
        }
        Ok(())
    }
}

impl Default for SnapshotSaver {
    fn default() -> Self {
        Self::new()
    }
}

impl Drop for SnapshotSaver {
    fn drop(&mut self) {
        {
            let (lock, cv) = &*self.shared;
            let mut state = lock.lock();
            state.shutdown = true;
            cv.notify_all();
        }
        if let Some(handle) = self.worker.take() {
            let _ = handle.join();
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use tempfile::TempDir;

    #[test]
    fn read_bounded_file_rejects_oversized_input_without_full_read() {
        let dir = TempDir::new().unwrap();
        let path = dir.path().join("oversized.bin");
        fs::write(&path, vec![0x5Au8; 1024]).unwrap();

        let exact = read_bounded_file(&path, 1024).unwrap();
        assert_eq!(exact.len(), 1024);

        let err = read_bounded_file(&path, 512).unwrap_err();
        assert!(matches!(err, IoError::Format(_)), "expected Format error, got {err:?}");
    }

    #[test]
    fn parallel_writer_matches_serial_byte_for_byte_on_fresh_and_mixed_reused_overwrite() {
        let make_pattern_tile = |seed: u8| -> TilePayload {
            let mut bytes = vec![0u8; TILE_BYTES];
            for (i, b) in bytes.iter_mut().enumerate() {
                *b = seed.wrapping_add(((i * 7 + (i >> 8)) & 0xFF) as u8);
            }
            TilePayload::from_tile_vec(bytes).unwrap().unwrap()
        };
        let make_incompressible_tile = |mut state: u32| -> TilePayload {
            let mut bytes = vec![0u8; TILE_BYTES];
            for b in &mut bytes {
                state = state.wrapping_mul(1_664_525).wrapping_add(1_013_904_223);
                *b = (state >> 24) as u8;
            }
            TilePayload::from_tile_vec(bytes).unwrap().unwrap()
        };

        let dir = TempDir::new().unwrap();
        let serial_path = dir.path().join("serial.inkstone");
        let parallel_path = dir.path().join("parallel.inkstone");

        // Initial document with compressible, incompressible, solid, and duplicated tiles.
        let mut doc = PaintingDocument::blank(2048, 2048, true, CanvasColorSpace::DisplayP3, 300).unwrap();
        let active = doc.active;
        let kept_a = make_pattern_tile(11);
        let kept_b = make_pattern_tile(42);
        let kept_raw = make_incompressible_tile(0xDEADBEEF);
        let old_c = make_pattern_tile(99);
        {
            let layer = doc.layers.get_mut(&active).unwrap();
            layer.tiles.insert(TileKey::new(0, 0), old_c);
            layer.tiles.insert(TileKey::new(1, 0), kept_a.clone());
            layer.tiles.insert(TileKey::new(2, 0), kept_b.clone());
            layer.tiles.insert(TileKey::new(3, 0), kept_raw.clone());
            layer.tiles.insert(TileKey::new(4, 0), TilePayload::Solid(0xFF11_2233));
        }

        write_inkstone_with_workers(&doc, &serial_path, 1).unwrap();
        write_inkstone_with_workers(&doc, &parallel_path, 4).unwrap();
        assert_eq!(
            fs::read(&serial_path).unwrap(),
            fs::read(&parallel_path).unwrap(),
            "fresh parallel save must be byte-identical to serial save"
        );

        // Overwrite-save: dirty tile BEFORE reused tiles, interleaved solids, and back-references
        // to both dirty and reused tiles (the exact case that corrupted PR #24!).
        let dirty_0 = make_pattern_tile(173);
        let dirty_0_dup = make_pattern_tile(173); // separate allocation, same content
        let dirty_raw = make_incompressible_tile(0x12345678);
        {
            let layer = doc.layers.get_mut(&active).unwrap();
            layer.tiles.insert(TileKey::new(0, 0), dirty_0.clone()); // new dirty BEFORE reused!
            layer.tiles.insert(TileKey::new(1, 0), kept_a.clone()); // reused from disk
            layer.tiles.insert(TileKey::new(2, 0), dirty_0_dup); // back-ref to dirty_0
            layer.tiles.insert(TileKey::new(3, 0), kept_a.clone()); // back-ref to reused kept_a
            layer.tiles.insert(TileKey::new(4, 0), TilePayload::Solid(0xFFAA_BBCC));
            layer.tiles.insert(TileKey::new(5, 0), kept_b.clone()); // reused from disk
            layer.tiles.insert(TileKey::new(6, 0), dirty_raw.clone()); // new incompressible
            layer.tiles.insert(TileKey::new(7, 0), kept_raw.clone()); // reused incompressible
            layer.tiles.insert(TileKey::new(0, 1), kept_b.clone()); // back-ref to reused kept_b
            layer.tiles.insert(TileKey::new(1, 1), dirty_raw.clone()); // back-ref to new raw
            layer.tiles.insert(TileKey::new(2, 1), TilePayload::Solid(0xFFAA_BBCC)); // solid ref
        }

        write_inkstone_with_workers(&doc, &serial_path, 1).unwrap();
        write_inkstone_with_workers(&doc, &parallel_path, 4).unwrap();
        assert_eq!(
            fs::read(&serial_path).unwrap(),
            fs::read(&parallel_path).unwrap(),
            "overwrite parallel save mixing dirty + reused + back-refs must be byte-identical to serial"
        );

        let loaded = read_inkstone(&parallel_path).unwrap();
        let tiles = &loaded.layers[&active].tiles;
        assert_eq!(tiles[&TileKey::new(0, 0)].to_vec(), dirty_0.to_vec());
        assert_eq!(tiles[&TileKey::new(1, 0)].to_vec(), kept_a.to_vec());
        assert_eq!(tiles[&TileKey::new(2, 0)].to_vec(), dirty_0.to_vec());
        assert_eq!(tiles[&TileKey::new(3, 0)].to_vec(), kept_a.to_vec());
        assert_eq!(tiles[&TileKey::new(5, 0)].to_vec(), kept_b.to_vec());
        assert_eq!(tiles[&TileKey::new(6, 0)].to_vec(), dirty_raw.to_vec());
        assert_eq!(tiles[&TileKey::new(7, 0)].to_vec(), kept_raw.to_vec());
        assert_eq!(tiles[&TileKey::new(0, 1)].to_vec(), kept_b.to_vec());
        assert_eq!(tiles[&TileKey::new(1, 1)].to_vec(), dirty_raw.to_vec());
    }
}
