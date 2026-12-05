//! Memory-bounded streaming layered PSD importer matching `PSDImporter.swift`.
//!
//! Peak memory is bounded by parsing layer headers sequentially from a buffered `File`
//! and decoding/uploading each layer in 256-pixel-tall horizontal stripes clipped to the canvas.

use std::collections::HashMap;
use std::fs::File;
use std::io::{BufReader, Read, Seek, SeekFrom};
use std::path::Path;

use flate2::{Decompress, FlushDecompress, Status};

use crate::error::{IoError, IoResult};
use crate::types::{
    BlendMode, CanvasColorSpace, ImportOutcome, ImportReport, ImportWarning, LayerData, LayerInfo,
    LayerKind, LayerMaskData, PaintingDocument, TileKey, TilePayload, DEFAULT_DPI, MAX_CANVAS_SIDE,
    MAX_LAYERS, TILE_BYTES, TILE_SIDE,
};

struct StreamReader<R: Read + Seek> {
    inner: R,
    len: u64,
    pos: u64,
}

impl<R: Read + Seek> StreamReader<R> {
    fn new(mut inner: R) -> IoResult<Self> {
        let len = inner.seek(SeekFrom::End(0))?;
        inner.seek(SeekFrom::Start(0))?;
        Ok(Self { inner, len, pos: 0 })
    }

    #[inline]
    fn remaining(&self) -> u64 {
        self.len.saturating_sub(self.pos)
    }

    fn seek(&mut self, offset: u64) -> IoResult<()> {
        if offset > self.len {
            return Err(IoError::Format("PSD 数据偏移越界。".into()));
        }
        self.inner.seek(SeekFrom::Start(offset))?;
        self.pos = offset;
        Ok(())
    }

    fn skip(&mut self, count: u64) -> IoResult<()> {
        let target = self
            .pos
            .checked_add(count)
            .filter(|&t| t <= self.len)
            .ok_or_else(|| IoError::Format("PSD 数据长度不足。".into()))?;
        self.seek(target)
    }

    fn read_bytes(&mut self, count: usize) -> IoResult<Vec<u8>> {
        if (count as u64) > self.remaining() {
            return Err(IoError::Format("PSD 数据意外结束。".into()));
        }
        let mut buf = vec![0u8; count];
        self.inner.read_exact(&mut buf)?;
        self.pos += count as u64;
        Ok(buf)
    }

    fn read_exact_into(&mut self, dst: &mut [u8]) -> IoResult<()> {
        if (dst.len() as u64) > self.remaining() {
            return Err(IoError::Format("PSD 数据意外结束。".into()));
        }
        self.inner.read_exact(dst)?;
        self.pos += dst.len() as u64;
        Ok(())
    }

    fn read_ascii(&mut self, count: usize) -> IoResult<String> {
        let bytes = self.read_bytes(count)?;
        Ok(String::from_utf8_lossy(&bytes).into_owned())
    }

    fn read_u8(&mut self) -> IoResult<u8> {
        let mut b = [0u8; 1];
        self.read_exact_into(&mut b)?;
        Ok(b[0])
    }

    fn read_u16_be(&mut self) -> IoResult<u16> {
        let mut b = [0u8; 2];
        self.read_exact_into(&mut b)?;
        Ok(u16::from_be_bytes(b))
    }

    fn read_i16_be(&mut self) -> IoResult<i16> {
        Ok(self.read_u16_be()? as i16)
    }

    fn read_u32_be(&mut self) -> IoResult<u32> {
        let mut b = [0u8; 4];
        self.read_exact_into(&mut b)?;
        Ok(u32::from_be_bytes(b))
    }

    fn read_i32_be(&mut self) -> IoResult<i32> {
        Ok(self.read_u32_be()? as i32)
    }

    fn peek_ascii_at(&mut self, offset: u64, count: usize) -> Option<String> {
        if offset + (count as u64) > self.len {
            return None;
        }
        let saved = self.pos;
        if self.seek(offset).is_err() {
            let _ = self.seek(saved);
            return None;
        }
        let res = self.read_ascii(count).ok();
        let _ = self.seek(saved);
        res
    }
}

/// PSD v1 global tags follow the global mask and have four-byte payload alignment.
fn global_merged_transparency<R: Read + Seek>(
    reader: &mut StreamReader<R>,
    layer_info_end: u64,
    section_end: u64,
) -> IoResult<bool> {
    if layer_info_end + 4 > section_end {
        return Ok(false);
    }
    reader.seek(layer_info_end)?;
    let mask_len = u64::from(reader.read_u32_be()?);
    if mask_len > section_end - reader.pos {
        return Ok(false);
    }
    reader.skip(mask_len)?;
    while reader.pos + 12 <= section_end {
        let mut header = [0; 12];
        reader.read_exact_into(&mut header)?;
        if !matches!(&header[..4], b"8BIM" | b"8B64") {
            break;
        }
        let len = u64::from(u32::from_be_bytes(header[8..].try_into().unwrap()));
        let padded_len = (len + 3) & !3;
        if padded_len > section_end - reader.pos {
            break;
        }
        if &header[4..8] == b"Mtrn" {
            return Ok(true);
        }
        reader.skip(padded_len)?;
    }
    Ok(false)
}

#[derive(Debug, Clone)]
struct ChannelMeta {
    id: i16,
    length: u32,
    compression: u16,
    payload_start: u64,
}

#[derive(Debug, Clone, Copy)]
struct MaskRect {
    top: i32,
    left: i32,
    bottom: i32,
    right: i32,
    default_color: u8,
    flags: u8,
}

impl MaskRect {
    fn width(self) -> i64 {
        (i64::from(self.right) - i64::from(self.left)).max(0)
    }
    fn height(self) -> i64 {
        (i64::from(self.bottom) - i64::from(self.top)).max(0)
    }
    fn is_disabled(self) -> bool {
        (self.flags & 2) != 0
    }
    fn is_inverted(self) -> bool {
        (self.flags & 4) != 0
    }
}

#[derive(Debug)]
struct LayerRecord {
    top: i32,
    left: i32,
    bottom: i32,
    right: i32,
    channels: Vec<ChannelMeta>,
    blend: BlendMode,
    pass_through: bool,
    opacity: f32,
    clipped: bool,
    alpha_lock: bool,
    visible: bool,
    name: String,
    mask: Option<MaskRect>,
    section_divider: Option<u32>,
}

impl LayerRecord {
    fn width(&self) -> i64 {
        (i64::from(self.right) - i64::from(self.left)).max(0)
    }
    fn height(&self) -> i64 {
        (i64::from(self.bottom) - i64::from(self.top)).max(0)
    }
}

/// Streaming row-by-row zlib decoder for PSD channel compression 2 (ZIP) and 3 (ZIP + horizontal
/// prediction). Holds ~64 KiB of scratch state per channel regardless of canvas size and enforces
/// an exact `width * height` decompressed byte ceiling against ZIP bombs.
struct ZipStream {
    decompress: Decompress,
    file_pos: u64,
    file_end: u64,
    in_buf: Vec<u8>,
    in_pos: usize,
    in_len: usize,
    out_buf: Vec<u8>,
    out_pos: usize,
    row_width: usize,
    next_row: i64,
    expected_total: u64,
    predicted: bool,
    stream_end: bool,
}

impl ZipStream {
    fn new(start: u64, end: u64, width: i64, height: i64, predicted: bool) -> IoResult<Self> {
        // Clipping still inflates full source rows and skips all rows above the canvas.
        // Bound scratch space and work per layer or mask channel by the canvas side limit.
        let valid_side = 1..=i64::from(MAX_CANVAS_SIDE);
        if !valid_side.contains(&width) || !valid_side.contains(&height) {
            return Err(IoError::Format(format!(
                "PSD ZIP 图层或蒙版通道尺寸 {width}×{height} 超出上限 {MAX_CANVAS_SIDE}。"
            )));
        }
        let row_width = width as usize;
        let expected_total = width as u64 * height as u64;
        let out_cap = row_width.clamp(4096, 32 * 1024);
        Ok(Self {
            decompress: Decompress::new(true),
            file_pos: start,
            file_end: end,
            in_buf: Vec::new(),
            in_pos: 0,
            in_len: 0,
            out_buf: Vec::with_capacity(out_cap),
            out_pos: 0,
            row_width,
            next_row: 0,
            expected_total,
            predicted,
            stream_end: false,
        })
    }

    fn read_next_row<R: Read + Seek>(
        &mut self,
        reader: &mut StreamReader<R>,
        row_out: &mut [u8],
    ) -> IoResult<()> {
        debug_assert_eq!(row_out.len(), self.row_width);
        let mut filled = 0usize;
        while filled < self.row_width {
            if self.out_pos < self.out_buf.len() {
                let avail = (self.out_buf.len() - self.out_pos).min(self.row_width - filled);
                row_out[filled..filled + avail]
                    .copy_from_slice(&self.out_buf[self.out_pos..self.out_pos + avail]);
                self.out_pos += avail;
                filled += avail;
                continue;
            }
            self.out_buf.clear();
            self.out_pos = 0;

            if self.stream_end {
                return Err(IoError::Format("PSD ZIP 通道数据提前结束。".into()));
            }
            if self.in_pos == self.in_len && self.file_pos < self.file_end {
                let to_read = (self.file_end - self.file_pos).min(16 * 1024) as usize;
                self.in_buf.resize(to_read, 0);
                reader.seek(self.file_pos)?;
                reader.read_exact_into(&mut self.in_buf)?;
                self.file_pos += to_read as u64;
                self.in_pos = 0;
                self.in_len = to_read;
            }

            let before_in = self.decompress.total_in();
            let before_out = self.decompress.total_out();
            if before_out >= self.expected_total {
                return Err(IoError::Format("PSD ZIP 通道解压长度超出上限。".into()));
            }
            let status = self
                .decompress
                .decompress_vec(
                    &self.in_buf[self.in_pos..self.in_len],
                    &mut self.out_buf,
                    FlushDecompress::None,
                )
                .map_err(|_| IoError::Format("PSD ZIP 通道解压失败。".into()))?;
            let consumed = (self.decompress.total_in() - before_in) as usize;
            let produced = (self.decompress.total_out() - before_out) as usize;
            self.in_pos += consumed;

            if self.decompress.total_out() > self.expected_total {
                return Err(IoError::Format("PSD ZIP 通道解压长度超出上限。".into()));
            }
            if status == Status::StreamEnd {
                self.stream_end = true;
            }
            if consumed == 0 && produced == 0 {
                if self.in_pos == self.in_len && self.file_pos < self.file_end {
                    continue;
                }
                return Err(IoError::Format("PSD ZIP 通道数据不完整。".into()));
            }
        }

        self.next_row += 1;
        if self.predicted {
            // PSD compression 3: per-channel horizontal differencing (TIFF predictor 2, no PNG filter byte).
            for x in 1..self.row_width {
                row_out[x] = row_out[x].wrapping_add(row_out[x - 1]);
            }
        }
        Ok(())
    }
}

enum ChannelStorage {
    Raw {
        start: u64,
        row_bytes: u64,
    },
    PackBits {
        first_row: i64,
        /// `offsets[i]` is the start file offset of row `first_row + i`,
        /// and `offsets[i + 1]` is its end offset.
        offsets: Vec<u64>,
    },
    Zip(ZipStream),
}

struct ChannelPlane {
    left: i64,
    top: i64,
    width: i64,
    height: i64,
    storage: ChannelStorage,
}

impl ChannelPlane {
    #[allow(clippy::too_many_arguments)]
    fn stripe<R: Read + Seek>(
        &mut self,
        reader: &mut StreamReader<R>,
        x_start: i64,
        x_end: i64,
        y_start: i64,
        y_end: i64,
        background: u8,
        row_scratch: &mut Vec<u8>,
    ) -> IoResult<Vec<u8>> {
        let stripe_w = (x_end - x_start).max(0) as usize;
        let stripe_h = (y_end - y_start).max(0) as usize;
        let mut bytes = vec![background; stripe_w * stripe_h];

        let x0 = self.left.max(x_start);
        let x1 = (self.left + self.width).min(x_end);
        let y0 = self.top.max(y_start);
        let y1 = (self.top + self.height).min(y_end);
        if x0 >= x1 || y0 >= y1 {
            return Ok(bytes);
        }

        let col_start = (x0 - self.left) as usize;
        let col_end = (x1 - self.left) as usize;
        let col_len = col_end - col_start;

        if let ChannelStorage::Zip(zip) = &mut self.storage {
            let w = self.width as usize;
            row_scratch.resize(w, 0);
            let target_first = y0 - self.top;
            if target_first < zip.next_row {
                return Err(IoError::Format("PSD ZIP 条带读取顺序异常。".into()));
            }
            while zip.next_row < target_first {
                zip.read_next_row(reader, &mut row_scratch[..w])?;
            }
            for doc_y in y0..y1 {
                zip.read_next_row(reader, &mut row_scratch[..w])?;
                let dst_row_offset =
                    ((doc_y - y_start) as usize) * stripe_w + ((x0 - x_start) as usize);
                bytes[dst_row_offset..dst_row_offset + col_len]
                    .copy_from_slice(&row_scratch[col_start..col_end]);
            }
            return Ok(bytes);
        }

        for doc_y in y0..y1 {
            let dst_row_offset = ((doc_y - y_start) as usize) * stripe_w + ((x0 - x_start) as usize);
            let dst = &mut bytes[dst_row_offset..dst_row_offset + col_len];
            match &self.storage {
                ChannelStorage::Raw { start, row_bytes } => {
                    let row_offset = start + ((doc_y - self.top) as u64) * row_bytes + (col_start as u64);
                    reader.seek(row_offset)?;
                    reader.read_exact_into(dst)?;
                }
                ChannelStorage::PackBits { first_row, offsets } => {
                    let idx = (doc_y - *first_row) as usize;
                    let start_off = offsets[idx];
                    let end_off = offsets[idx + 1];
                    let encoded_len = (end_off - start_off) as usize;
                    row_scratch.resize(encoded_len, 0);
                    reader.seek(start_off)?;
                    reader.read_exact_into(&mut row_scratch[..encoded_len])?;
                    unpack_packbits_row(
                        &row_scratch[..encoded_len],
                        self.width as usize,
                        col_start,
                        col_end,
                        dst,
                    )?;
                }
                ChannelStorage::Zip(_) => unreachable!(),
            }
        }
        Ok(bytes)
    }
}

fn unpack_packbits_row(
    encoded: &[u8],
    width: usize,
    col_start: usize,
    col_end: usize,
    dst: &mut [u8],
) -> IoResult<()> {
    let mut src = 0usize;
    let mut x = 0usize;
    let max_x = width + (width & 1);
    while src < encoded.len() && x < width {
        let header = encoded[src] as i8;
        src += 1;
        if header == -128 {
            continue;
        }
        let literal = header >= 0;
        let count = if literal {
            (header as usize) + 1
        } else {
            (1 - i32::from(header)) as usize
        };
        let consumed = if literal { count } else { 1 };
        if consumed > encoded.len() - src || count > max_x.saturating_sub(x) {
            return Err(IoError::Format("PSD 图层的 RLE 行长度无效。".into()));
        }
        let lo = x.max(col_start);
        let hi = (x + count).min(col_end);
        if hi > lo {
            let out_slice = &mut dst[(lo - col_start)..(hi - col_start)];
            if literal {
                let src_start = src + (lo - x);
                out_slice.copy_from_slice(&encoded[src_start..src_start + (hi - lo)]);
            } else {
                out_slice.fill(encoded[src]);
            }
        }
        x += count;
        src += consumed;
    }
    if x < width {
        return Err(IoError::Format("PSD 图层的 RLE 行缺少像素。".into()));
    }
    Ok(())
}

/// Imports a layered PSD file using memory-bounded streaming stripe decoding.
pub fn import_psd(path: &Path) -> IoResult<PaintingDocument> {
    Ok(import_psd_with_report(path)?.document)
}

/// Imports a layered PSD file along with structured downgrade/fallback diagnostics.
pub fn import_psd_with_report(path: &Path) -> IoResult<ImportOutcome> {
    let file = File::open(path)?;
    let reader = BufReader::with_capacity(64 * 1024, file);
    let mut r = StreamReader::new(reader)?;
    let fallback_name = path
        .file_stem()
        .and_then(|s| s.to_str())
        .filter(|s| !s.is_empty())
        .unwrap_or("导入图层");
    parse_psd(&mut r, fallback_name)
}

/// Imports a PSD from an in-memory byte cursor (convenient for unit tests).
pub fn import_psd_bytes(bytes: &[u8], layer_name: &str) -> IoResult<PaintingDocument> {
    Ok(import_psd_bytes_with_report(bytes, layer_name)?.document)
}

/// Imports a PSD from an in-memory byte cursor along with structured downgrade/fallback diagnostics.
pub fn import_psd_bytes_with_report(bytes: &[u8], layer_name: &str) -> IoResult<ImportOutcome> {
    let mut r = StreamReader::new(std::io::Cursor::new(bytes))?;
    parse_psd(&mut r, layer_name)
}

#[derive(Default)]
struct PsdImportStats {
    text_layers: usize,
    smart_objects: usize,
    fill_layers: usize,
    adjustment_layers: usize,
    layer_styles: usize,
    vector_masks: usize,
    unknown_blend_count: usize,
    unknown_blend_keys: Vec<String>,
}

impl PsdImportStats {
    fn record_unknown_blend(&mut self, key: &str) {
        self.unknown_blend_count += 1;
        if !self.unknown_blend_keys.iter().any(|k| k == key) {
            self.unknown_blend_keys.push(key.to_string());
        }
    }

    fn into_warnings(self) -> Vec<ImportWarning> {
        let mut warnings = Vec::new();
        if self.text_layers > 0
            || self.smart_objects > 0
            || self.fill_layers > 0
            || self.adjustment_layers > 0
            || self.layer_styles > 0
            || self.vector_masks > 0
        {
            warnings.push(ImportWarning::PsdSemanticDowngrade {
                text_layers: self.text_layers,
                smart_objects: self.smart_objects,
                fill_layers: self.fill_layers,
                adjustment_layers: self.adjustment_layers,
                layer_styles: self.layer_styles,
                vector_masks: self.vector_masks,
            });
        }
        if self.unknown_blend_count > 0 {
            warnings.push(ImportWarning::PsdUnknownBlendModes {
                count: self.unknown_blend_count,
                keys: self.unknown_blend_keys,
            });
        }
        warnings
    }
}

fn is_psd_adjustment_key(key: &str) -> bool {
    matches!(
        key,
        "levl"
            | "curv"
            | "expA"
            | "vibA"
            | "hue "
            | "hue2"
            | "blnc"
            | "blwh"
            | "phfl"
            | "mixr"
            | "clrL"
            | "nvrt"
            | "post"
            | "thrs"
            | "grdm"
            | "selc"
            | "brit"
    )
}

fn parse_psd<R: Read + Seek>(r: &mut StreamReader<R>, fallback_name: &str) -> IoResult<ImportOutcome> {
    if r.remaining() < 26 {
        return Err(IoError::Format("PSD 文件头不完整。".into()));
    }
    let sig = r.read_ascii(4)?;
    let version = r.read_u16_be()?;
    if sig != "8BPS" || version != 1 {
        return Err(IoError::Format("仅支持标准 PSD v1 格式。".into()));
    }
    r.skip(6)?; // reserved
    let doc_channels = r.read_u16_be()?;
    let height = r.read_u32_be()?;
    let width = r.read_u32_be()?;
    let depth = r.read_u16_be()?;
    let color_mode = r.read_u16_be()?;
    if !(1..=MAX_CANVAS_SIDE).contains(&width) || !(1..=MAX_CANVAS_SIDE).contains(&height) {
        return Err(IoError::Format("PSD 画布尺寸超出支持范围（最大 8192 像素）。".into()));
    }
    // Fail fast on unsupported bit depths or color modes rather than routing through composite fallback.
    if depth != 8 || (color_mode != 1 && color_mode != 3) {
        return Err(IoError::Unsupported(format!(
            "仅支持 8 位 RGB 或灰度 PSD（当前 depth={depth}, colorMode={color_mode}）。"
        )));
    }

    // Color Mode Data section
    let color_mode_len = u64::from(r.read_u32_be()?);
    r.skip(color_mode_len)?;

    // Image Resources section
    let mut dpi = DEFAULT_DPI;
    let mut dpi_explicit = false;
    let mut color_space = CanvasColorSpace::SRgb;
    let resources_len = u64::from(r.read_u32_be()?);
    let resources_end = r.pos + resources_len;
    if resources_end > r.len {
        return Err(IoError::Format("PSD 图像资源区损坏。".into()));
    }
    while r.pos + 12 <= resources_end {
        let res_sig = r.read_ascii(4)?;
        if res_sig != "8BIM" {
            break;
        }
        let res_id = r.read_u16_be()?;
        let pascal_len = usize::from(r.read_u8()?);
        let name_pad = if (1 + pascal_len) % 2 == 0 { 0 } else { 1 };
        r.skip((pascal_len + name_pad) as u64)?;
        if r.pos + 4 > resources_end {
            break;
        }
        let res_size = u64::from(r.read_u32_be()?);
        if r.pos + res_size > resources_end {
            break;
        }
        let end = r.pos + res_size;
        if res_id == 1005 && res_size >= 6 {
            let h_res_fixed = r.read_u32_be()?;
            let h_res_unit = r.read_i16_be()?;
            let h_res = f64::from(h_res_fixed) / 65536.0;
            let raw_dpi = if h_res_unit == 2 { h_res * 2.54 } else { h_res };
            if raw_dpi.is_finite() && raw_dpi >= 1.0 {
                dpi = (raw_dpi.round() as i64).clamp(1, 2400) as u32;
                dpi_explicit = true;
            }
        } else if res_id == 1039 && res_size > 0 {
            let icc = r.read_bytes(res_size as usize)?;
            color_space = CanvasColorSpace::detect_icc(&icc);
        }
        r.seek(end)?;
        if res_size % 2 != 0 && r.pos < resources_end {
            r.skip(1)?;
        }
    }
    r.seek(resources_end)?;

    // Layer and Mask Information section
    if r.remaining() < 4 {
        return Err(IoError::Format("PSD 缺少图层与蒙版信息区。".into()));
    }
    let layer_mask_section_len = u64::from(r.read_u32_be()?);
    let image_data_offset = r.pos.saturating_add(layer_mask_section_len);
    if layer_mask_section_len == 0 || image_data_offset > r.len {
        let reason = if layer_mask_section_len == 0 {
            None
        } else {
            Some("图层区长度超出文件范围")
        };
        return decode_composite_fallback(
            r,
            image_data_offset.min(r.len),
            width,
            height,
            doc_channels,
            depth,
            color_mode,
            color_space,
            dpi,
            dpi_explicit,
            false,
            reason,
            fallback_name,
        );
    }
    let layer_mask_end = image_data_offset;

    if r.pos + 4 > layer_mask_end {
        return decode_composite_fallback(
            r,
            layer_mask_end,
            width,
            height,
            doc_channels,
            depth,
            color_mode,
            color_space,
            dpi,
            dpi_explicit,
            false,
            None,
            fallback_name,
        );
    }
    let layer_info_len = u64::from(r.read_u32_be()?);
    let layer_info_end = r.pos + layer_info_len;
    let layer_info_start = r.pos;
    let global_alpha = global_merged_transparency(r, layer_info_end, layer_mask_end)?;
    r.seek(layer_info_start)?;
    if layer_info_len == 0 || layer_info_end > layer_mask_end || r.pos + 2 > layer_info_end {
        let reason = if layer_info_len == 0 {
            None
        } else {
            Some("图层信息区不完整")
        };
        return decode_composite_fallback(
            r,
            layer_mask_end,
            width,
            height,
            doc_channels,
            depth,
            color_mode,
            color_space,
            dpi,
            dpi_explicit,
            global_alpha,
            reason,
            fallback_name,
        );
    }

    let raw_layer_count = r.read_i16_be()?;
    // Per Adobe PSD spec: a negative layer count indicates that the first alpha channel in the
    // merged Image Data section holds canvas transparency (and RGB is white-matted).
    let has_merged_alpha = raw_layer_count < 0 || global_alpha;
    let layer_count = usize::from(raw_layer_count.unsigned_abs());
    if layer_count == 0 || layer_count > MAX_LAYERS {
        let reason = if layer_count == 0 {
            None
        } else {
            Some("图层数量超出上限")
        };
        return decode_composite_fallback(
            r,
            layer_mask_end,
            width,
            height,
            doc_channels,
            depth,
            color_mode,
            color_space,
            dpi,
            dpi_explicit,
            has_merged_alpha,
            reason,
            fallback_name,
        );
    }

    let mut stats = PsdImportStats::default();
    let mut records = Vec::with_capacity(layer_count);
    for i in 0..layer_count {
        if r.pos + 18 > layer_info_end {
            return decode_composite_fallback(
                r,
                layer_mask_end,
                width,
                height,
                doc_channels,
                depth,
                color_mode,
                color_space,
                dpi,
                dpi_explicit,
                has_merged_alpha,
                Some("图层记录头不完整"),
                fallback_name,
            );
        }
        let top = r.read_i32_be()?;
        let left = r.read_i32_be()?;
        let bottom = r.read_i32_be()?;
        let right = r.read_i32_be()?;
        let num_channels = usize::from(r.read_u16_be()?);
        if num_channels > 64 || r.pos + (num_channels as u64) * 6 + 16 > layer_info_end {
            return decode_composite_fallback(
                r,
                layer_mask_end,
                width,
                height,
                doc_channels,
                depth,
                color_mode,
                color_space,
                dpi,
                dpi_explicit,
                has_merged_alpha,
                Some("图层通道表无效"),
                fallback_name,
            );
        }

        let mut channels = Vec::with_capacity(num_channels);
        for _ in 0..num_channels {
            let cid = r.read_i16_be()?;
            let clen = r.read_u32_be()?;
            channels.push(ChannelMeta {
                id: cid,
                length: clen,
                compression: 0,
                payload_start: 0,
            });
        }

        let blend_sig = r.read_ascii(4)?;
        if blend_sig != "8BIM" {
            return decode_composite_fallback(
                r,
                layer_mask_end,
                width,
                height,
                doc_channels,
                depth,
                color_mode,
                color_space,
                dpi,
                dpi_explicit,
                has_merged_alpha,
                Some("图层混合签名无效"),
                fallback_name,
            );
        }
        let blend_key = r.read_ascii(4)?;
        let op_byte = r.read_u8()?;
        let clip_byte = r.read_u8()?;
        let flags = r.read_u8()?;
        let _filler = r.read_u8()?;

        let extra_len = u64::from(r.read_u32_be()?);
        let extra_end = r.pos + extra_len;
        if extra_end > layer_info_end {
            return decode_composite_fallback(
                r,
                layer_mask_end,
                width,
                height,
                doc_channels,
                depth,
                color_mode,
                color_space,
                dpi,
                dpi_explicit,
                has_merged_alpha,
                Some("图层扩展信息区损坏"),
                fallback_name,
            );
        }

        // 1. Layer mask / adjustment layer data.
        // Note: Photoshop always stores `(m_top, m_left, m_bottom, m_right)` in document space;
        // `mask_flags & 1` (`positionRelativeToLayer`) only controls UI layer-mask linking.
        let mut mask_rect = None;
        if r.pos + 4 <= extra_end {
            let mask_len = u64::from(r.read_u32_be()?);
            let mask_end = extra_end.min(r.pos + mask_len);
            if mask_len >= 18 && r.pos + 18 <= mask_end {
                let m_top = r.read_i32_be()?;
                let m_left = r.read_i32_be()?;
                let m_bottom = r.read_i32_be()?;
                let m_right = r.read_i32_be()?;
                let default_color = r.read_u8()?;
                let mask_flags = r.read_u8()?;
                mask_rect = Some(MaskRect {
                    top: m_top,
                    left: m_left,
                    bottom: m_bottom,
                    right: m_right,
                    default_color,
                    flags: mask_flags,
                });
            }
            r.seek(mask_end)?;
        }

        // 2. Layer blending ranges
        if r.pos + 4 <= extra_end {
            let ranges_len = u64::from(r.read_u32_be()?);
            let ranges_end = extra_end.min(r.pos + ranges_len);
            r.seek(ranges_end)?;
        }

        // 3. Layer name (Pascal string padded to 4-byte boundary)
        let mut name = format!("图层 {}", i + 1);
        if r.pos < extra_end {
            let pascal_len = usize::from(r.read_u8()?);
            let readable = pascal_len.min((extra_end - r.pos) as usize);
            let name_bytes = r.read_bytes(readable)?;
            if !name_bytes.is_empty() {
                if let Ok(utf8) = std::str::from_utf8(&name_bytes) {
                    if !utf8.is_empty() {
                        name = utf8.to_string();
                    }
                } else {
                    name = name_bytes.iter().map(|&b| char::from(b)).collect();
                }
            }
            let pad = (4 - ((1 + pascal_len) % 4)) % 4;
            let padded_offset = extra_end.min(r.pos + pad as u64);
            r.seek(padded_offset)?;
        }

        // 4. Additional Layer Information blocks
        let mut section_divider = None;
        let mut lsct_blend_key: Option<String> = None;
        let mut has_text = false;
        let mut has_smart_object = false;
        let mut has_fill = false;
        let mut has_adjustment = false;
        let mut has_style = false;
        let mut has_vector_mask = false;

        while r.pos + 12 <= extra_end {
            let block_sig = r.read_ascii(4)?;
            if block_sig != "8BIM" && block_sig != "8B64" {
                break;
            }
            let key = r.read_ascii(4)?;
            let block_len = u64::from(r.read_u32_be()?);
            let block_start = r.pos;
            let block_end = block_start + block_len;
            if block_end > extra_end {
                break;
            }

            if key == "luni" && block_len >= 4 {
                let char_count = usize::from(
                    u16::try_from(r.read_u32_be()?).unwrap_or(u16::MAX),
                );
                if 4 + (char_count as u64) * 2 <= block_len {
                    let mut units = Vec::with_capacity(char_count);
                    for _ in 0..char_count {
                        units.push(r.read_u16_be()?);
                    }
                    while units.last() == Some(&0) {
                        units.pop();
                    }
                    if let Ok(unicode_name) = String::from_utf16(&units) {
                        if !unicode_name.is_empty() {
                            name = unicode_name;
                        }
                    }
                }
            } else if (key == "lsct" || key == "lsdk") && block_len >= 4 {
                section_divider = Some(r.read_u32_be()?);
                // Per Adobe PSD spec, when length >= 12, bytes [4..12] hold "8BIM" + group blend mode key
                // (e.g. "pass" for Pass Through, "norm", "mul ", etc.).
                if block_len >= 12 {
                    let sub_sig = r.read_ascii(4)?;
                    if sub_sig == "8BIM" {
                        lsct_blend_key = Some(r.read_ascii(4)?);
                    }
                }
            } else if key == "TySh" || key == "tySh" {
                has_text = true;
            } else if matches!(key.as_str(), "SoLd" | "SoLE" | "PlLd" | "plLd") {
                has_smart_object = true;
            } else if key == "SoCo" || key == "GdFl" || key == "PtFl" {
                has_fill = true;
            } else if key == "lfx2" || key == "lrFX" {
                has_style = true;
            } else if key == "vmsk" || key == "vsms" {
                has_vector_mask = true;
            } else if is_psd_adjustment_key(&key) {
                has_adjustment = true;
            }

            let even_end = block_start + ((block_len + 1) & !1);
            let quad_end = block_start + ((block_len + 3) & !3);
            if even_end <= extra_end
                && matches!(
                    r.peek_ascii_at(even_end, 4).as_deref(),
                    Some("8BIM" | "8B64")
                )
            {
                r.seek(even_end)?;
            } else if quad_end <= extra_end
                && matches!(
                    r.peek_ascii_at(quad_end, 4).as_deref(),
                    Some("8BIM" | "8B64")
                )
            {
                r.seek(quad_end)?;
            } else {
                r.seek(extra_end.min(even_end))?;
            }
        }
        r.seek(extra_end)?;

        let is_group_end = section_divider == Some(3);
        let is_group_start = matches!(section_divider, Some(1 | 2));
        if !is_group_end {
            if has_text {
                stats.text_layers += 1;
            }
            if has_smart_object {
                stats.smart_objects += 1;
            }
            if has_fill {
                stats.fill_layers += 1;
            }
            if has_adjustment {
                stats.adjustment_layers += 1;
            }
            if has_style {
                stats.layer_styles += 1;
            }
            if has_vector_mask {
                stats.vector_masks += 1;
            }
        }

        let (blend, pass_through) = if is_group_end {
            (BlendMode::Normal, false)
        } else if is_group_start {
            let effective_key = lsct_blend_key.as_deref().unwrap_or(blend_key.as_str());
            if effective_key == "pass" {
                (BlendMode::Normal, true)
            } else {
                let (mapped, known) = map_blend_checked(effective_key);
                if !known {
                    stats.record_unknown_blend(effective_key);
                }
                (mapped, false)
            }
        } else {
            let (mapped, known) = map_blend_checked(&blend_key);
            if !known {
                stats.record_unknown_blend(&blend_key);
            }
            (mapped, false)
        };

        records.push(LayerRecord {
            top,
            left,
            bottom,
            right,
            channels,
            blend,
            pass_through,
            opacity: f32::from(op_byte) / 255.0,
            clipped: clip_byte != 0,
            alpha_lock: (flags & 1) != 0,
            visible: (flags & 2) == 0,
            name,
            mask: mask_rect,
            section_divider,
        });
    }

    // Validate all channel compressions before decoding any pixels.
    // Supported: 0 = Raw, 1 = PackBits RLE, 2 = ZIP, 3 = ZIP with horizontal prediction.
    for rec in &mut records {
        let rec_w = rec.width();
        let rec_h = rec.height();
        for ch in &mut rec.channels {
            let end = r.pos + u64::from(ch.length);
            if end > layer_info_end {
                return Err(IoError::Format("PSD 图层通道数据不完整。".into()));
            }
            let (w, h) = if ch.id == -2 {
                rec.mask
                    .map_or((rec_w, rec_h), |m| (m.width(), m.height()))
            } else {
                (rec_w, rec_h)
            };
            if w > 0 && h > 0 {
                if ch.length < 2 {
                    return Err(IoError::Format("PSD 图层通道缺少压缩信息。".into()));
                }
                let compression = r.read_u16_be()?;
                if compression > 3 {
                    let msg = format!("图层使用了不支持的压缩格式 ({compression})");
                    return decode_composite_fallback(
                        r,
                        layer_mask_end,
                        width,
                        height,
                        doc_channels,
                        depth,
                        color_mode,
                        color_space,
                        dpi,
                        dpi_explicit,
                        has_merged_alpha,
                        Some(&msg),
                        fallback_name,
                    );
                }
                ch.compression = compression;
                ch.payload_start = r.pos;
            }
            r.seek(end)?;
        }
    }

    if let Some(doc) = build_painting(r, width, height, color_space, dpi, &records)? {
        return Ok(ImportOutcome {
            document: doc,
            report: ImportReport {
                warnings: stats.into_warnings(),
                dpi_explicit,
            },
        });
    }

    decode_composite_fallback(
        r,
        layer_mask_end,
        width,
        height,
        doc_channels,
        depth,
        color_mode,
        color_space,
        dpi,
        dpi_explicit,
        has_merged_alpha,
        Some("图层组层级结构无效"),
        fallback_name,
    )
}

fn channel_planes<R: Read + Seek>(
    record: &LayerRecord,
    reader: &mut StreamReader<R>,
    canvas_height: u32,
) -> IoResult<HashMap<i16, ChannelPlane>> {
    let mut planes = HashMap::new();
    let mut table_buf = Vec::new();
    let rec_w = record.width();
    let rec_h = record.height();

    for ch in &record.channels {
        let mask = if ch.id == -2 { record.mask } else { None };
        let left = i64::from(mask.map_or(record.left, |m| m.left));
        let top = i64::from(mask.map_or(record.top, |m| m.top));
        let width = mask.map_or(rec_w, |m| m.width());
        let height = mask.map_or(rec_h, |m| m.height());
        if width <= 0 || height <= 0 {
            continue;
        }
        let payload = i64::from(ch.length) - 2;
        if payload < 0 {
            return Err(IoError::Format("PSD 通道数据长度无效。".into()));
        }
        let start = ch.payload_start;
        let end = start + (payload as u64);
        let retain = (-2..=2).contains(&ch.id) && (ch.id != -2 || mask.is_some());

        let storage = match ch.compression {
            0 => {
                if width > payload / height {
                    return Err(IoError::Format("PSD 原始图层通道数据不足。".into()));
                }
                let padded = (width % 2 != 0)
                    && (payload / height == width + 1)
                    && (payload % height == 0);
                ChannelStorage::Raw {
                    start,
                    row_bytes: (if padded { width + 1 } else { width }) as u64,
                }
            }
            1 => {
                if height > payload / 2 {
                    return Err(IoError::Format("PSD 图层缺少 RLE 行索引。".into()));
                }
                let table_bytes = (height as usize) * 2;
                table_buf.resize(table_bytes, 0);
                reader.seek(start)?;
                reader.read_exact_into(&mut table_buf)?;

                let first = top.max(0);
                let last = i64::from(canvas_height).min(top + height);
                let mut offsets = Vec::new();
                if retain && first < last {
                    offsets.reserve((last - first + 1) as usize);
                }
                let mut position = start + (height as u64) * 2;
                for row in 0..(height as usize) {
                    let length = u64::from(u16::from_be_bytes([
                        table_buf[row * 2],
                        table_buf[row * 2 + 1],
                    ]));
                    if length > end - position {
                        return Err(IoError::Format("PSD 图层的 RLE 行越界。".into()));
                    }
                    let doc_y = top + (row as i64);
                    if retain && doc_y >= first && doc_y < last {
                        offsets.push(position);
                        if doc_y + 1 == last {
                            offsets.push(position + length);
                        }
                    }
                    position += length;
                }
                ChannelStorage::PackBits {
                    first_row: first,
                    offsets,
                }
            }
            2 | 3 => {
                if !retain {
                    continue;
                }
                ChannelStorage::Zip(ZipStream::new(start, end, width, height, ch.compression == 3)?)
            }
            other => {
                return Err(IoError::Unsupported(format!(
                    "不支持的 PSD 图层通道压缩格式: {other}。"
                )));
            }
        };

        if retain {
            planes.insert(
                ch.id,
                ChannelPlane {
                    left,
                    top,
                    width,
                    height,
                    storage,
                },
            );
        }
    }
    Ok(planes)
}

fn build_painting<R: Read + Seek>(
    reader: &mut StreamReader<R>,
    width: u32,
    height: u32,
    color_space: CanvasColorSpace,
    dpi: u32,
    records: &[LayerRecord],
) -> IoResult<Option<PaintingDocument>> {
    let mut layers: HashMap<uuid::Uuid, LayerData> = HashMap::new();
    let mut roots: Vec<uuid::Uuid> = Vec::new();
    let mut group_stack: Vec<Vec<uuid::Uuid>> = Vec::new();
    let mut row_scratch = Vec::new();

    for record in records {
        let mut planes = channel_planes(record, reader, height)?;
        let mut mask_plane = planes.remove(&-2);
        let mask = decode_mask_plane(
            record,
            mask_plane.as_mut(),
            reader,
            width,
            height,
            &mut row_scratch,
        )?;

        if let Some(div) = record.section_divider {
            if div == 3 {
                group_stack.push(Vec::new());
                continue;
            } else if div == 1 || div == 2 {
                let Some(children) = group_stack.pop() else {
                    return Ok(None);
                };
                let mut info = LayerInfo::new(record.name.clone(), LayerKind::Group);
                info.visible = record.visible;
                info.alpha_lock = record.alpha_lock;
                info.clipped = record.clipped;
                info.opacity = record.opacity.clamp(0.0, 1.0);
                info.blend = record.blend;
                info.pass_through = record.pass_through;
                info.children = children;
                let id = info.id;
                let mut layer = LayerData::new(info);
                layer.layer_mask = mask;
                layers.insert(id, layer);
                if let Some(top_group) = group_stack.last_mut() {
                    top_group.push(id);
                } else {
                    roots.push(id);
                }
                continue;
            }
        }

        let mut info = LayerInfo::new(record.name.clone(), LayerKind::Paint);
        info.visible = record.visible;
        info.alpha_lock = record.alpha_lock;
        info.clipped = record.clipped;
        info.opacity = record.opacity.clamp(0.0, 1.0);
        info.blend = record.blend;
        let id = info.id;

        let tiles = decode_layer_tiles(
            record,
            &mut planes,
            reader,
            width,
            height,
            &mut row_scratch,
        )?;
        let mut layer = LayerData::new(info);
        layer.tiles = tiles;
        layer.layer_mask = mask;
        layers.insert(id, layer);
        if let Some(top_group) = group_stack.last_mut() {
            top_group.push(id);
        } else {
            roots.push(id);
        }
    }

    if !group_stack.is_empty() || layers.is_empty() {
        return Ok(None);
    }

    let Some(active) = choose_active_layer(&roots, &layers) else {
        return Ok(None);
    };

    Ok(Some(PaintingDocument {
        width,
        height,
        roots,
        layers,
        active,
        color_space,
        dpi,
    }))
}

fn decode_mask_plane<R: Read + Seek>(
    record: &LayerRecord,
    channel: Option<&mut ChannelPlane>,
    reader: &mut StreamReader<R>,
    canvas_w: u32,
    canvas_h: u32,
    row_scratch: &mut Vec<u8>,
) -> IoResult<Option<LayerMaskData>> {
    let Some(mask) = record.mask else {
        return Ok(None);
    };
    if !record.channels.iter().any(|c| c.id == -2) {
        return Ok(None);
    }
    let background = if mask.is_inverted() {
        255 - mask.default_color
    } else {
        mask.default_color
    };
    let mut result = LayerMaskData::new(background);
    result.enabled = !mask.is_disabled();

    let ix0 = i64::from(mask.left).max(0);
    let ix1 = (i64::from(mask.left) + mask.width()).min(i64::from(canvas_w));
    let iy0 = i64::from(mask.top).max(0);
    let iy1 = (i64::from(mask.top) + mask.height()).min(i64::from(canvas_h));
    let Some(ch) = channel else {
        return Ok(Some(result));
    };
    if ix0 >= ix1 || iy0 >= iy1 {
        return Ok(Some(result));
    }

    let ts = i64::from(TILE_SIDE);
    let ty0 = iy0 / ts;
    let ty1 = (iy1 - 1) / ts;
    let tx0 = ix0 / ts;
    let tx1 = (ix1 - 1) / ts;
    let stripe_w = (ix1 - ix0) as usize;
    let mut mask_tile = vec![background; (TILE_SIDE as usize) * (TILE_SIDE as usize)];

    for ty in ty0..=ty1 {
        let y0 = iy0.max(ty * ts);
        let y1 = iy1.min((ty + 1) * ts);
        let stripe = ch.stripe(reader, ix0, ix1, y0, y1, mask.default_color, row_scratch)?;

        for tx in tx0..=tx1 {
            mask_tile.fill(background);
            let ox0 = ix0.max(tx * ts);
            let ox1 = ix1.min((tx + 1) * ts);
            let tile_origin_x = tx * ts;
            let tile_origin_y = ty * ts;
            for y in y0..y1 {
                let s_row = ((y - y0) as usize) * stripe_w;
                let t_row = ((y - tile_origin_y) as usize) * (TILE_SIDE as usize);
                for x in ox0..ox1 {
                    let v = stripe[s_row + ((x - ix0) as usize)];
                    let final_v = if mask.is_inverted() { 255 - v } else { v };
                    mask_tile[t_row + ((x - tile_origin_x) as usize)] = final_v;
                }
            }
            result.store_gray_tile(TileKey::new(tx as u32, ty as u32), &mask_tile)?;
        }
    }

    Ok(Some(result))
}

fn decode_layer_tiles<R: Read + Seek>(
    record: &LayerRecord,
    planes: &mut HashMap<i16, ChannelPlane>,
    reader: &mut StreamReader<R>,
    canvas_w: u32,
    canvas_h: u32,
    row_scratch: &mut Vec<u8>,
) -> IoResult<HashMap<TileKey, TilePayload>> {
    let ix0 = i64::from(record.left).max(0);
    let ix1 = i64::from(record.right).min(i64::from(canvas_w));
    let iy0 = i64::from(record.top).max(0);
    let iy1 = i64::from(record.bottom).min(i64::from(canvas_h));
    let Some(mut first) = planes.remove(&0) else {
        return Ok(HashMap::new());
    };
    if ix0 >= ix1 || iy0 >= iy1 {
        return Ok(HashMap::new());
    }
    let mut green_plane = planes.remove(&1);
    let mut blue_plane = planes.remove(&2);
    let mut alpha_plane = planes.remove(&-1);

    let ts = i64::from(TILE_SIDE);
    let tx0 = ix0 / ts;
    let tx1 = (ix1 - 1) / ts;
    let ty0 = iy0 / ts;
    let ty1 = (iy1 - 1) / ts;
    let stripe_w = (ix1 - ix0) as usize;

    let mut tiles = HashMap::new();
    let mut tile_buf = vec![0u8; TILE_BYTES];

    for ty in ty0..=ty1 {
        let y0 = iy0.max(ty * ts);
        let y1 = iy1.min((ty + 1) * ts);
        let red = first.stripe(reader, ix0, ix1, y0, y1, 0, row_scratch)?;
        let (green_opt, blue_opt) = match (&mut green_plane, &mut blue_plane) {
            (Some(g), Some(b)) => (
                Some(g.stripe(reader, ix0, ix1, y0, y1, 0, row_scratch)?),
                Some(b.stripe(reader, ix0, ix1, y0, y1, 0, row_scratch)?),
            ),
            _ => (None, None),
        };
        let green: &[u8] = green_opt.as_deref().unwrap_or(&red);
        let blue: &[u8] = blue_opt.as_deref().unwrap_or(&red);
        let alpha = match &mut alpha_plane {
            Some(a) => Some(a.stripe(reader, ix0, ix1, y0, y1, 0, row_scratch)?),
            None => None,
        };

        for tx in tx0..=tx1 {
            let tile_origin_x = tx * ts;
            let tile_origin_y = ty * ts;
            let ox0 = ix0.max(tile_origin_x);
            let ox1 = ix1.min(tile_origin_x + ts);

            tile_buf.fill(0);
            let mut has_visible = false;

            for y in y0..y1 {
                let stripe_row = ((y - y0) as usize) * stripe_w;
                let tile_row = ((y - tile_origin_y) as usize) * (TILE_SIDE as usize);
                for x in ox0..ox1 {
                    let src_idx = stripe_row + ((x - ix0) as usize);
                    let a = u32::from(alpha.as_ref().map_or(255, |buf| buf[src_idx]));
                    if a == 0 {
                        continue;
                    }
                    has_visible = true;
                    let r_val = u32::from(red[src_idx]);
                    let g_val = u32::from(green[src_idx]);
                    let b_val = u32::from(blue[src_idx]);
                    let dst_idx = (tile_row + ((x - tile_origin_x) as usize)) * 4;
                    tile_buf[dst_idx] = ((r_val * a + 127) / 255) as u8;
                    tile_buf[dst_idx + 1] = ((g_val * a + 127) / 255) as u8;
                    tile_buf[dst_idx + 2] = ((b_val * a + 127) / 255) as u8;
                    tile_buf[dst_idx + 3] = a as u8;
                }
            }

            if has_visible {
                if let Some(payload) = TilePayload::from_tile_bytes(&tile_buf)? {
                    tiles.insert(TileKey::new(tx as u32, ty as u32), payload);
                }
            }
        }
    }

    Ok(tiles)
}

#[allow(clippy::too_many_arguments)]
fn decode_composite_fallback<R: Read + Seek>(
    r: &mut StreamReader<R>,
    image_data_offset: u64,
    width: u32,
    height: u32,
    doc_channels: u16,
    depth: u16,
    color_mode: u16,
    color_space: CanvasColorSpace,
    dpi: u32,
    dpi_explicit: bool,
    has_merged_alpha: bool,
    fallback_reason: Option<&str>,
    layer_name: &str,
) -> IoResult<ImportOutcome> {
    if depth != 8 || (color_mode != 1 && color_mode != 3) {
        return Err(IoError::Unsupported(format!(
            "仅支持 8 位 RGB 或灰度 PSD（当前 depth={depth}, colorMode={color_mode}）。"
        )));
    }
    r.seek(image_data_offset)?;
    if r.remaining() < 2 {
        return Err(IoError::Format("PSD 缺少合成图像数据。".into()));
    }
    let compression = r.read_u16_be()?;
    if compression > 1 {
        return Err(IoError::Unsupported(format!(
            "不支持的 PSD 合成图像压缩格式: {compression}。"
        )));
    }

    let plane_count = usize::from(doc_channels).max(if color_mode == 1 { 1 } else { 3 });
    let w = i64::from(width);
    let h = i64::from(height);
    let mut planes = Vec::with_capacity(plane_count);

    if compression == 0 {
        let plane_bytes = (w as u64) * (h as u64);
        let start = r.pos;
        if start + (plane_count as u64) * plane_bytes > r.len {
            return Err(IoError::Format("PSD 合成图像数据不完整。".into()));
        }
        for c in 0..plane_count {
            planes.push(ChannelPlane {
                left: 0,
                top: 0,
                width: w,
                height: h,
                storage: ChannelStorage::Raw {
                    start: start + (c as u64) * plane_bytes,
                    row_bytes: w as u64,
                },
            });
        }
    } else {
        // PackBits: byte-count table for all channels (plane_count * height * 2 bytes), then scanline payloads.
        let total_rows = plane_count * (height as usize);
        let table_bytes = total_rows * 2;
        if (table_bytes as u64) > r.remaining() {
            return Err(IoError::Format("PSD 合成图像缺少 RLE 行索引。".into()));
        }
        let table = r.read_bytes(table_bytes)?;
        let mut pos = r.pos;
        for c in 0..plane_count {
            let mut offsets = Vec::with_capacity((height as usize) + 1);
            for row in 0..(height as usize) {
                let idx = (c * (height as usize) + row) * 2;
                let row_len = u64::from(u16::from_be_bytes([table[idx], table[idx + 1]]));
                if pos + row_len > r.len {
                    return Err(IoError::Format("PSD 合成图像 RLE 行越界。".into()));
                }
                offsets.push(pos);
                pos += row_len;
            }
            offsets.push(pos);
            planes.push(ChannelPlane {
                left: 0,
                top: 0,
                width: w,
                height: h,
                storage: ChannelStorage::PackBits {
                    first_row: 0,
                    offsets,
                },
            });
        }
    }

    let mut warnings = Vec::new();
    if let Some(reason) = fallback_reason {
        warnings.push(ImportWarning::PsdFlattenedFallback {
            reason: reason.to_string(),
        });
    }

    if color_mode == 1 {
        let mut iter = planes.into_iter();
        if let Some(mut gray) = iter.next() {
            let mut alpha = if has_merged_alpha { iter.next() } else { None };
            let mut row_scratch = Vec::new();
            let doc = build_composite_doc(
                r,
                width,
                height,
                color_space,
                dpi,
                layer_name,
                &mut gray,
                None,
                None,
                alpha.as_mut(),
                &mut row_scratch,
            )?;
            return Ok(ImportOutcome {
                document: doc,
                report: ImportReport {
                    warnings,
                    dpi_explicit,
                },
            });
        }
    } else if planes.len() >= 3 {
        let mut iter = planes.into_iter();
        let mut red = iter.next().unwrap();
        let mut green = iter.next().unwrap();
        let mut blue = iter.next().unwrap();
        // Per Adobe PSD spec, only treat channel 3 as transparency when `raw_layer_count < 0`;
        // otherwise extra channels are saved selections / spot channels.
        let mut alpha = if has_merged_alpha { iter.next() } else { None };
        let mut row_scratch = Vec::new();
        let doc = build_composite_doc(
            r,
            width,
            height,
            color_space,
            dpi,
            layer_name,
            &mut red,
            Some(&mut green),
            Some(&mut blue),
            alpha.as_mut(),
            &mut row_scratch,
        )?;
        return Ok(ImportOutcome {
            document: doc,
            report: ImportReport {
                warnings,
                dpi_explicit,
            },
        });
    }

    Err(IoError::Format("PSD 合成图像通道数量无效。".into()))
}

#[allow(clippy::too_many_arguments)]
fn build_composite_doc<R: Read + Seek>(
    reader: &mut StreamReader<R>,
    width: u32,
    height: u32,
    color_space: CanvasColorSpace,
    dpi: u32,
    layer_name: &str,
    red_p: &mut ChannelPlane,
    mut green_p: Option<&mut ChannelPlane>,
    mut blue_p: Option<&mut ChannelPlane>,
    mut alpha_p: Option<&mut ChannelPlane>,
    row_scratch: &mut Vec<u8>,
) -> IoResult<PaintingDocument> {
    let mut doc = PaintingDocument::blank(width, height, false, color_space, dpi)?;
    let active_id = doc.active;
    if let Some(layer) = doc.layers.get_mut(&active_id) {
        layer.info.name = layer_name.to_string();
    }

    let ts = i64::from(TILE_SIDE);
    let cols = width.div_ceil(TILE_SIDE);
    let rows = height.div_ceil(TILE_SIDE);
    let w = i64::from(width);
    let h = i64::from(height);
    let mut tile_buf = vec![0u8; TILE_BYTES];
    let has_alpha = alpha_p.is_some();

    for ty in 0..rows {
        let y0 = i64::from(ty) * ts;
        let y1 = h.min((i64::from(ty) + 1) * ts);
        let r_buf = red_p.stripe(reader, 0, w, y0, y1, 0, row_scratch)?;
        let g_buf = match green_p.as_deref_mut() {
            Some(gp) => Some(gp.stripe(reader, 0, w, y0, y1, 0, row_scratch)?),
            None => None,
        };
        let b_buf = match blue_p.as_deref_mut() {
            Some(bp) => Some(bp.stripe(reader, 0, w, y0, y1, 0, row_scratch)?),
            None => None,
        };
        let a_buf = match alpha_p.as_deref_mut() {
            Some(ap) => Some(ap.stripe(reader, 0, w, y0, y1, 255, row_scratch)?),
            None => None,
        };
        let g_slice: &[u8] = g_buf.as_deref().unwrap_or(&r_buf);
        let b_slice: &[u8] = b_buf.as_deref().unwrap_or(&r_buf);

        for tx in 0..cols {
            let x0 = i64::from(tx) * ts;
            let x1 = w.min(x0 + ts);
            tile_buf.fill(0);
            let mut has_visible = false;

            for y in y0..y1 {
                let s_row = ((y - y0) as usize) * (w as usize);
                let t_row = ((y - y0) as usize) * (TILE_SIDE as usize);
                for x in x0..x1 {
                    let s_idx = s_row + (x as usize);
                    let a = u32::from(a_buf.as_ref().map_or(255, |b| b[s_idx]));
                    if a == 0 {
                        continue;
                    }
                    has_visible = true;
                    let dst_idx = (t_row + ((x - x0) as usize)) * 4;
                    if has_alpha && a < 255 {
                        // Photoshop stores white-matted RGB in the merged composite when
                        // `raw_layer_count < 0`: `C_matted = C_premul + (255 - a)`.
                        // Un-matting directly yields halo-free premultiplied RGB.
                        let white = 255u32 - a;
                        tile_buf[dst_idx] =
                            u32::from(r_buf[s_idx]).saturating_sub(white).min(a) as u8;
                        tile_buf[dst_idx + 1] =
                            u32::from(g_slice[s_idx]).saturating_sub(white).min(a) as u8;
                        tile_buf[dst_idx + 2] =
                            u32::from(b_slice[s_idx]).saturating_sub(white).min(a) as u8;
                        tile_buf[dst_idx + 3] = a as u8;
                    } else {
                        tile_buf[dst_idx] = r_buf[s_idx];
                        tile_buf[dst_idx + 1] = g_slice[s_idx];
                        tile_buf[dst_idx + 2] = b_slice[s_idx];
                        tile_buf[dst_idx + 3] = a as u8;
                    }
                }
            }

            if has_visible {
                if let Some(payload) = TilePayload::from_tile_bytes(&tile_buf)? {
                    doc.layers
                        .get_mut(&active_id)
                        .unwrap()
                        .tiles
                        .insert(TileKey::new(tx, ty), payload);
                }
            }
        }
    }

    Ok(doc)
}

fn choose_active_layer(
    roots: &[uuid::Uuid],
    layers: &HashMap<uuid::Uuid, LayerData>,
) -> Option<uuid::Uuid> {
    fn find_paint(
        ids: &[uuid::Uuid],
        layers: &HashMap<uuid::Uuid, LayerData>,
        require_visible: bool,
        ancestors_visible: bool,
    ) -> Option<uuid::Uuid> {
        for id in ids.iter().rev() {
            let Some(layer) = layers.get(id) else {
                continue;
            };
            let vis = ancestors_visible && layer.info.visible;
            match layer.info.kind {
                LayerKind::Paint => {
                    if !require_visible || vis {
                        return Some(*id);
                    }
                }
                LayerKind::Group => {
                    if let Some(hit) =
                        find_paint(&layer.info.children, layers, require_visible, vis)
                    {
                        return Some(hit);
                    }
                }
                LayerKind::Paper => continue,
            }
        }
        None
    }

    find_paint(roots, layers, true, true)
        .or_else(|| find_paint(roots, layers, false, true))
        .or_else(|| roots.last().copied())
        .or_else(|| layers.keys().next().copied())
}

fn map_blend_checked(key: &str) -> (BlendMode, bool) {
    match key {
        "norm" => (BlendMode::Normal, true),
        "mul " => (BlendMode::Multiply, true),
        "scrn" => (BlendMode::Screen, true),
        "over" => (BlendMode::Overlay, true),
        "sLit" => (BlendMode::SoftLight, true),
        "hLit" => (BlendMode::HardLight, true),
        "dark" => (BlendMode::Darken, true),
        "lite" => (BlendMode::Lighten, true),
        "div " => (BlendMode::Dodge, true),
        "idiv" => (BlendMode::Burn, true),
        "diff" => (BlendMode::Difference, true),
        "smud" => (BlendMode::Exclusion, true),
        "lddg" => (BlendMode::Add, true),
        _ => (BlendMode::Normal, false),
    }
}

#[cfg(test)]
mod zip_geometry_tests {
    use super::*;

    #[test]
    fn source_plane_sides_use_canvas_budget() {
        let limit = i64::from(MAX_CANVAS_SIDE);
        for predicted in [false, true] {
            assert!(ZipStream::new(0, 0, limit, limit, predicted).is_ok());
            assert!(ZipStream::new(0, 0, limit + 1, 1, predicted).is_err());
            assert!(ZipStream::new(0, 0, 1, limit + 1, predicted).is_err());
        }
    }
}
