//! Bridge between GPU-backed `Engine<G>` and pure-CPU `inkstone-io` persistence,
//! PSD import, and banded PNG/JPEG/TIFF/BMP/WebP export.

use std::collections::HashMap;
use std::path::Path;
use uuid::Uuid;

use inkstone_io::{
    export_banded, import_image_with_report, read_inkstone, write_inkstone,
    BlendMode as IoBlendMode, CanvasColorSpace as IoColorSpace, ExportImageFormat, IoError,
    LayerData, LayerInfo as IoLayerInfo, LayerKind as IoLayerKind, LayerMaskData, PaintingDocument,
    TileKey as IoTileKey, TilePayload,
};

use crate::document::{Layer, LayerMask, Painting};
use crate::engine::Engine;
use crate::error::{InkError, InkResult};
use crate::gpu_backend::GpuBackend;
use crate::types::{Blend, CanvasColorSpace, LayerInfo, LayerKind, TileKey, TILE_SIDE};

impl From<IoError> for InkError {
    fn from(err: IoError) -> Self {
        match err {
            IoError::Io(e) => Self::Io(e.to_string()),
            IoError::Format(s) | IoError::Unsupported(s) => Self::Format(s),
            IoError::Json(e) => Self::Format(e.to_string()),
            IoError::InvalidArg(s) => Self::InvalidArg(s),
            IoError::NotFound(s) => Self::NotFound(s),
        }
    }
}

pub fn to_io_color_space(cs: CanvasColorSpace) -> IoColorSpace {
    match cs {
        CanvasColorSpace::SRgb => IoColorSpace::SRgb,
        CanvasColorSpace::DisplayP3 => IoColorSpace::DisplayP3,
        CanvasColorSpace::AdobeRgb => IoColorSpace::AdobeRgb,
    }
}

pub fn from_io_color_space(cs: IoColorSpace) -> CanvasColorSpace {
    match cs {
        IoColorSpace::SRgb => CanvasColorSpace::SRgb,
        IoColorSpace::DisplayP3 => CanvasColorSpace::DisplayP3,
        IoColorSpace::AdobeRgb => CanvasColorSpace::AdobeRgb,
    }
}

pub fn to_io_blend(b: Blend) -> IoBlendMode {
    IoBlendMode::from_i32(b as i32).unwrap_or(IoBlendMode::Normal)
}

pub fn from_io_blend(b: IoBlendMode) -> Blend {
    Blend::from_i32(b as i32).unwrap_or(Blend::Normal)
}

pub fn to_io_layer_kind(k: LayerKind) -> IoLayerKind {
    match k {
        LayerKind::Paint => IoLayerKind::Paint,
        LayerKind::Group => IoLayerKind::Group,
        LayerKind::Paper => IoLayerKind::Paper,
    }
}

pub fn from_io_layer_kind(k: IoLayerKind) -> LayerKind {
    match k {
        IoLayerKind::Paint => LayerKind::Paint,
        IoLayerKind::Group => LayerKind::Group,
        IoLayerKind::Paper => LayerKind::Paper,
    }
}

/// Captures a GPU-backed `Painting` snapshot into a pure-CPU `PaintingDocument`
/// with texture-identity deduplication and chunked batched GPU readback.
///
/// Safe to execute off the interactive engine lock on a cloned CoW `Painting`.
pub fn painting_to_io_document<G: GpuBackend>(
    gpu: &G,
    painting: &Painting<G::Texture>,
) -> InkResult<PaintingDocument> {
    // Pass 1: deduplicate every unique tile texture referenced across paint layers & masks.
    let mut unique_ids: HashMap<u64, usize> = HashMap::new();
    let mut unique_textures: Vec<G::Texture> = Vec::new();
    let mut register_tile = |tex: &G::Texture| {
        let tid = gpu.texture_id(tex);
        if let std::collections::hash_map::Entry::Vacant(e) = unique_ids.entry(tid) {
            e.insert(unique_textures.len());
            unique_textures.push(tex.clone());
        }
    };

    for layer in painting.layers.values() {
        for (&key, tex) in &layer.tiles {
            if key.x >= 0 && key.y >= 0 {
                register_tile(tex);
            }
        }
        if let Some(mask) = &layer.layer_mask {
            for (&key, tex) in &mask.tiles {
                if key.x >= 0 && key.y >= 0 {
                    register_tile(tex);
                }
            }
        }
    }

    // Pass 2: batched chunked GPU readback (32 tiles per fence on D3D12, releasing queue lock between chunks).
    let raw_tiles = gpu.readback_tiles_rgba8(&unique_textures)?;
    let mut payloads: Vec<Option<TilePayload>> = Vec::with_capacity(raw_tiles.len());
    for raw in raw_tiles {
        payloads.push(TilePayload::from_tile_vec(raw)?);
    }

    let lookup = |tex: &G::Texture| -> Option<TilePayload> {
        let tid = gpu.texture_id(tex);
        unique_ids
            .get(&tid)
            .and_then(|&idx| payloads[idx].clone())
    };

    // Pass 3: assemble pure-CPU `PaintingDocument`.
    let mut layers: HashMap<Uuid, LayerData> = HashMap::with_capacity(painting.layers.len());
    for (&id, layer) in &painting.layers {
        let io_info = IoLayerInfo {
            id: layer.info.id,
            name: layer.info.name.clone(),
            kind: to_io_layer_kind(layer.info.kind),
            visible: layer.info.visible,
            alpha_lock: layer.info.alpha_lock,
            clipped: layer.info.clipped,
            opacity: layer.info.opacity,
            blend: to_io_blend(layer.info.blend),
            pass_through: layer.info.pass_through,
            children: layer.info.children.clone(),
        };
        let mut tiles = HashMap::new();
        for (&key, tex) in &layer.tiles {
            if key.x < 0 || key.y < 0 {
                continue;
            }
            if let Some(payload) = lookup(tex) {
                tiles.insert(IoTileKey::new(key.x as u32, key.y as u32), payload);
            }
        }
        let layer_mask = match &layer.layer_mask {
            Some(mask) => {
                let mut mtiles = HashMap::new();
                for (&key, tex) in &mask.tiles {
                    if key.x < 0 || key.y < 0 {
                        continue;
                    }
                    if let Some(payload) = lookup(tex) {
                        mtiles.insert(IoTileKey::new(key.x as u32, key.y as u32), payload);
                    }
                }
                Some(LayerMaskData {
                    background: mask.background,
                    enabled: mask.enabled,
                    tiles: mtiles,
                })
            }
            None => None,
        };
        layers.insert(
            id,
            LayerData {
                info: io_info,
                tiles,
                layer_mask,
            },
        );
    }

    let doc = PaintingDocument {
        width: painting.width as u32,
        height: painting.height as u32,
        roots: painting.roots.clone(),
        layers,
        active: painting.active,
        color_space: to_io_color_space(painting.color_space),
        dpi: painting.dpi,
    };
    doc.validate()?;
    Ok(doc)
}

impl<G: GpuBackend> Engine<G> {
    /// Captures the current GPU-backed document into a pure-CPU `PaintingDocument`
    /// with texture-identity deduplication and batched GPU readback.
    pub fn to_io_document(&self) -> InkResult<PaintingDocument> {
        painting_to_io_document(self.gpu.as_ref(), &self.doc)
    }

    /// Uploads a pure-CPU `PaintingDocument` onto the GPU with solid-tile & Arc dedup.
    pub fn painting_from_io_document(
        gpu: &G,
        io_doc: &PaintingDocument,
    ) -> InkResult<Painting<G::Texture>> {
        io_doc.validate()?;
        let mut solid_cache: HashMap<u32, G::Texture> = HashMap::new();
        let mut arc_cache: HashMap<usize, G::Texture> = HashMap::new();

        let mut upload_payload = |payload: &TilePayload| -> InkResult<Option<G::Texture>> {
            match payload {
                TilePayload::Solid(0) => Ok(None),
                TilePayload::Solid(rgba) => {
                    if let Some(existing) = solid_cache.get(rgba) {
                        return Ok(Some(existing.clone()));
                    }
                    let tex = gpu.alloc_tile()?;
                    let raw = payload.to_vec();
                    gpu.upload_rgba8(
                        &tex,
                        0,
                        0,
                        TILE_SIDE as u32,
                        TILE_SIDE as u32,
                        &raw,
                        (TILE_SIDE * 4) as usize,
                    )?;
                    solid_cache.insert(*rgba, tex.clone());
                    Ok(Some(tex))
                }
                TilePayload::Pixels(arc) => {
                    let ptr_key = std::sync::Arc::as_ptr(arc) as usize;
                    if let Some(existing) = arc_cache.get(&ptr_key) {
                        return Ok(Some(existing.clone()));
                    }
                    let tex = gpu.alloc_tile()?;
                    gpu.upload_rgba8(
                        &tex,
                        0,
                        0,
                        TILE_SIDE as u32,
                        TILE_SIDE as u32,
                        arc.as_ref(),
                        (TILE_SIDE * 4) as usize,
                    )?;
                    arc_cache.insert(ptr_key, tex.clone());
                    Ok(Some(tex))
                }
            }
        };

        let mut layers: HashMap<Uuid, Layer<G::Texture>> = HashMap::with_capacity(io_doc.layers.len());
        for (&id, io_layer) in &io_doc.layers {
            let info = LayerInfo {
                id: io_layer.info.id,
                name: io_layer.info.name.clone(),
                kind: from_io_layer_kind(io_layer.info.kind),
                visible: io_layer.info.visible,
                alpha_lock: io_layer.info.alpha_lock,
                clipped: io_layer.info.clipped,
                opacity: io_layer.info.opacity,
                blend: from_io_blend(io_layer.info.blend),
                pass_through: io_layer.info.pass_through,
                children: io_layer.info.children.clone(),
            };
            let mut layer = Layer::new(info);
            for (&key, payload) in &io_layer.tiles {
                if let Some(tex) = upload_payload(payload)? {
                    layer.tiles.insert(TileKey::new(key.x as i32, key.y as i32), tex);
                }
            }
            if let Some(io_mask) = &io_layer.layer_mask {
                let mut mask = LayerMask::new(io_mask.background, gpu)?;
                mask.enabled = io_mask.enabled;
                for (&key, payload) in &io_mask.tiles {
                    if let Some(tex) = upload_payload(payload)? {
                        mask.tiles.insert(TileKey::new(key.x as i32, key.y as i32), tex);
                    }
                }
                layer.layer_mask = Some(mask);
            }
            layers.insert(id, layer);
        }

        Ok(Painting {
            width: io_doc.width as i32,
            height: io_doc.height as i32,
            roots: io_doc.roots.clone(),
            layers,
            active: io_doc.active,
            color_space: from_io_color_space(io_doc.color_space),
            dpi: io_doc.dpi.max(1),
            revision: 0,
            mask_target: None,
        })
    }

    pub fn open_inkstone(&mut self, path: &Path) -> InkResult<()> {
        self.end_stroke()?;
        if self.floating.is_some() {
            self.apply_transform()?;
        }
        let io_doc = read_inkstone(path)?;
        let painting = Self::painting_from_io_document(self.gpu.as_ref(), &io_doc)?;
        self.replace(painting, true);
        Ok(())
    }

    pub fn import_file(&mut self, path: &Path) -> InkResult<()> {
        self.end_stroke()?;
        if self.floating.is_some() {
            self.apply_transform()?;
        }
        let is_native = path
            .extension()
            .and_then(|e| e.to_str())
            .is_some_and(|e| e.eq_ignore_ascii_case("inkstone"));
        let (io_doc, warning_summary) = if is_native {
            (read_inkstone(path)?, None)
        } else {
            let outcome = import_image_with_report(path)?;
            (outcome.document, outcome.report.user_summary_zh())
        };
        let painting = Self::painting_from_io_document(self.gpu.as_ref(), &io_doc)?;
        self.replace(painting, is_native);
        if let Some(summary) = warning_summary {
            self.push_message(summary);
        }
        Ok(())
    }

    pub fn save_inkstone(&mut self, path: &Path) -> InkResult<()> {
        self.end_stroke()?;
        if self.floating.is_some() {
            self.apply_transform()?;
        }
        let io_doc = self.to_io_document()?;
        write_inkstone(&io_doc, path)?;
        self.mark_saved();
        Ok(())
    }

    pub fn export_file(
        &mut self,
        path: &Path,
        format: ExportImageFormat,
        jpeg_quality: f32,
    ) -> InkResult<()> {
        self.end_stroke()?;
        if self.floating.is_some() {
            self.apply_transform()?;
        }
        if format == ExportImageFormat::Inkstone {
            // An exported copy must not change the recovery baseline of the open project.
            write_inkstone(&self.to_io_document()?, path)?;
            return Ok(());
        }
        let w = self.doc.width as u32;
        let h = self.doc.height as u32;
        let dpi = self.doc.dpi;
        let cs = to_io_color_space(self.doc.color_space);

        // Stream tile-aligned 256-row bands straight from GPU into `export_banded`.
        // PNG, TIFF, BMP, and JPEG stay O(width * 256) RAM; lossless WebP (`image-webp`)
        // buffers the full canvas internally (~2× canvas RAM) with fallible allocation.
        let background = self.read_merged_background()?;
        let mut work_tiles = Vec::new();
        let tile_side = TILE_SIDE as u32;
        export_banded(path, w, h, dpi, cs, format, jpeg_quality, |y_start, bh, dst| {
            let expected_h = (h - y_start).min(tile_side);
            if y_start % tile_side != 0 || bh != expected_h {
                return Err(IoError::InvalidArg(format!(
                    "导出条带未按 256px 瓦片边界对齐 (y={y_start}, bh={bh}, expected={expected_h})"
                )));
            }
            self.read_merged_row((y_start / tile_side) as i32, dst, background, &mut work_tiles)
                .map_err(|e| IoError::Io(std::io::Error::other(e.to_string())))
        })?;
        Ok(())
    }
}
