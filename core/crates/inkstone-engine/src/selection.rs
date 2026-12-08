//! Sparse 8-bit `PixelMask` selection, Lasso AA rasterizer, and Magic Wand flood fill.
//! Exact port of `Selection.swift`.

use std::sync::Arc;

use crate::error::{InkError, InkResult};
use crate::gpu_backend::{GpuBackend, GpuFormat};
use crate::types::{clamp_f32, clamp_i32, MaskOp, PointF, RectF, WandOptions};

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct MaskArchiveInfo {
    pub width: i32,
    pub height: i32,
    pub bounds: RectF,
    pub storage: RectF,
    pub default_coverage: u8,
}

/// Sparse 8-bit coverage selection mask.
/// Coordinates outside `storage` evaluate to `default_coverage`, so select-all and
/// inverted small selections consume near-zero RAM/VRAM.
#[derive(Clone)]
pub struct PixelMask<T: Clone> {
    pub width: i32,
    pub height: i32,
    pub bounds: RectF,
    pub texture: T,
    default_coverage: u8,
    storage: RectF,
    pixels: Arc<[u8]>,
    allocated_tex_bytes: usize,
}

impl<T: Clone> PixelMask<T> {
    #[inline]
    pub fn texture_mapping(&self) -> [i32; 4] {
        [
            self.storage.x as i32,
            self.storage.y as i32,
            self.default_coverage as i32,
            if self.pixels.is_empty() { 0 } else { 1 },
        ]
    }

    #[inline]
    pub fn resident_bytes(&self) -> usize {
        self.pixels.len()
            + if self.pixels.is_empty() {
                0
            } else {
                self.allocated_tex_bytes
            }
    }

    #[inline]
    pub fn covers_entire_canvas(&self) -> bool {
        self.pixels.is_empty() && self.default_coverage == 255
    }

    #[inline]
    pub fn archive_info(&self) -> MaskArchiveInfo {
        MaskArchiveInfo {
            width: self.width,
            height: self.height,
            bounds: self.bounds,
            storage: self.storage,
            default_coverage: self.default_coverage,
        }
    }

    #[inline]
    pub fn archive_pixels(&self) -> &[u8] {
        &self.pixels
    }

    pub fn new<G: GpuBackend<Texture = T>>(
        samples: &[u8],
        w: i32,
        h: i32,
        gpu: &G,
        source_rect: Option<RectF>,
        outside: u8,
    ) -> InkResult<Self> {
        let canvas = RectF::new(0.0, 0.0, w as f32, h as f32);
        let frame = source_rect.unwrap_or(canvas);
        let sw = frame.width as i32;
        let sh = frame.height as i32;
        if samples.len() != (sw.max(0) as usize) * (sh.max(0) as usize) {
            return Err(InkError::InvalidArg("选区像素缓冲区尺寸不匹配".into()));
        }

        let extent_excluding = |value: u8| -> RectF {
            match non_zero_bounds(samples, sw, sh, value) {
                Some((min_x, min_y, max_x, max_y)) => RectF::new(
                    min_x as f32,
                    min_y as f32,
                    (max_x - min_x + 1) as f32,
                    (max_y - min_y + 1) as f32,
                ),
                None => RectF::NULL,
            }
        };

        let selected = extent_excluding(0);
        let mut selected_bounds = if selected.is_empty() {
            RectF::NULL
        } else {
            selected.offset(frame.min_x(), frame.min_y())
        };

        if outside != 0 && frame != canvas {
            let margins = [
                RectF::new(0.0, 0.0, frame.min_x(), h as f32),
                RectF::new(frame.max_x(), 0.0, canvas.max_x() - frame.max_x(), h as f32),
                RectF::new(0.0, 0.0, w as f32, frame.min_y()),
                RectF::new(0.0, frame.max_y(), w as f32, canvas.max_y() - frame.max_y()),
            ];
            for margin in margins {
                if !margin.is_empty() {
                    selected_bounds = selected_bounds.union(margin);
                }
            }
        }

        let mut background = outside;
        let mut crop = if outside == 0 {
            selected
        } else {
            extent_excluding(outside)
        };
        if outside == 0
            && frame == canvas
            && !crop.is_empty()
            && crop.width * crop.height > canvas.width * canvas.height * 0.5
        {
            let holes = extent_excluding(255);
            if holes.is_empty() || holes.width * holes.height < crop.width * crop.height {
                crop = holes;
                background = 255;
            }
        }

        if crop.is_empty() {
            return Ok(Self {
                width: w,
                height: h,
                bounds: selected_bounds,
                texture: gpu.full_mask_tex(),
                default_coverage: background,
                storage: RectF::NULL,
                pixels: Arc::from([] as [u8; 0]),
                allocated_tex_bytes: 0,
            });
        }

        let storage = crop.offset(frame.min_x(), frame.min_y());
        let cw = crop.width as i32;
        let ch = crop.height as i32;
        let cropped: Vec<u8> = if cw == sw && ch == sh {
            samples.to_vec()
        } else {
            let mut buf = vec![0u8; (cw as usize) * (ch as usize)];
            let cx0 = crop.x as usize;
            let cy0 = crop.y as usize;
            let swu = sw as usize;
            let cwu = cw as usize;
            for y in 0..(ch as usize) {
                let src_start = (y + cy0) * swu + cx0;
                let dst_start = y * cwu;
                buf[dst_start..dst_start + cwu]
                    .copy_from_slice(&samples[src_start..src_start + cwu]);
            }
            buf
        };

        let tex = gpu.alloc_texture(cw as u32, ch as u32, GpuFormat::R8Unorm, false)?;
        gpu.upload_r8(&tex, 0, 0, cw as u32, ch as u32, &cropped, cw as usize)?;
        let allocated_tex_bytes = gpu.texture_allocated_bytes(&tex);

        Ok(Self {
            width: w,
            height: h,
            bounds: selected_bounds,
            texture: tex,
            default_coverage: background,
            storage,
            pixels: Arc::from(cropped),
            allocated_tex_bytes,
        })
    }

    pub fn select_all<G: GpuBackend<Texture = T>>(w: i32, h: i32, gpu: &G) -> Self {
        Self {
            width: w,
            height: h,
            bounds: RectF::new(0.0, 0.0, w as f32, h as f32),
            texture: gpu.full_mask_tex(),
            default_coverage: 255,
            storage: RectF::NULL,
            pixels: Arc::from([] as [u8; 0]),
            allocated_tex_bytes: 0,
        }
    }

    pub fn from_archive<G: GpuBackend<Texture = T>>(
        info: MaskArchiveInfo,
        pixels: Vec<u8>,
        gpu: &G,
    ) -> InkResult<Self> {
        let w = info.storage.width as i32;
        let h = info.storage.height as i32;
        if pixels.len() != (w.max(0) as usize) * (h.max(0) as usize) {
            return Err(InkError::Format("撤销选区尺寸不一致。".into()));
        }
        if pixels.is_empty() {
            return Ok(Self {
                width: info.width,
                height: info.height,
                bounds: info.bounds,
                texture: gpu.full_mask_tex(),
                default_coverage: info.default_coverage,
                storage: info.storage,
                pixels: Arc::from([] as [u8; 0]),
                allocated_tex_bytes: 0,
            });
        }
        let tex = gpu.alloc_texture(w as u32, h as u32, GpuFormat::R8Unorm, false)?;
        gpu.upload_r8(&tex, 0, 0, w as u32, h as u32, &pixels, w as usize)?;
        let allocated_tex_bytes = gpu.texture_allocated_bytes(&tex);
        Ok(Self {
            width: info.width,
            height: info.height,
            bounds: info.bounds,
            texture: tex,
            default_coverage: info.default_coverage,
            storage: info.storage,
            pixels: Arc::from(pixels),
            allocated_tex_bytes,
        })
    }

    #[inline]
    pub fn coverage(&self, x: i32, y: i32) -> u8 {
        if x < 0 || y < 0 || x >= self.width || y >= self.height {
            return 0;
        }
        if self.pixels.is_empty() {
            return self.default_coverage;
        }
        let dx = x - self.storage.x as i32;
        let dy = y - self.storage.y as i32;
        let w = self.storage.width as i32;
        let h = self.storage.height as i32;
        if dx < 0 || dy < 0 || dx >= w || dy >= h {
            return self.default_coverage;
        }
        self.pixels[(dy as usize) * (w as usize) + (dx as usize)]
    }

    pub fn inverted<G: GpuBackend<Texture = T>>(&self, gpu: &G) -> InkResult<Self> {
        let inv_pixels: Vec<u8> = self.pixels.iter().map(|&v| 255 - v).collect();
        Self::new(
            &inv_pixels,
            self.width,
            self.height,
            gpu,
            Some(self.storage),
            255 - self.default_coverage,
        )
    }

    pub fn bytes_in(&self, rect: RectF) -> Vec<u8> {
        let w = rect.width.max(0.0) as usize;
        let h = rect.height.max(0.0) as usize;
        if rect == self.storage && !self.pixels.is_empty() {
            return self.pixels.to_vec();
        }
        let mut result = vec![self.default_coverage; w * h];
        if self.pixels.is_empty() {
            return result;
        }
        let source = self.storage.intersection(rect);
        if source.is_empty() {
            return result;
        }
        let count = source.width as usize;
        let sw = self.storage.width as usize;
        let rx0 = rect.x as i32;
        let ry0 = rect.y as i32;
        let sx0 = self.storage.x as i32;
        let sy0 = self.storage.y as i32;
        for y in (source.min_y() as i32)..(source.max_y() as i32) {
            let at = ((y - ry0) as usize) * w + ((source.min_x() as i32 - rx0) as usize);
            let from = ((y - sy0) as usize) * sw + ((source.min_x() as i32 - sx0) as usize);
            result[at..at + count].copy_from_slice(&self.pixels[from..from + count]);
        }
        result
    }

    /// Returns `Some(v)` if every pixel inside `rect` has constant coverage `v`.
    #[inline]
    pub fn tile_uniform(&self, rect: RectF) -> Option<u8> {
        if self.pixels.is_empty() || self.storage.intersection(rect).is_empty() {
            Some(self.default_coverage)
        } else {
            None
        }
    }

    /// Multiplies `buf` (dimensions `rect.width × rect.height`) in-place by this mask's
    /// coverage in `rect`, returning `true` if any pixel remains non-zero.
    pub fn apply_to_tile(&self, rect: RectF, buf: &mut [u8]) -> bool {
        let w = rect.width.max(0.0) as usize;
        let h = rect.height.max(0.0) as usize;
        debug_assert_eq!(buf.len(), w * h);
        if let Some(uniform) = self.tile_uniform(rect) {
            return match uniform {
                0 => {
                    buf.fill(0);
                    false
                }
                255 => buf.iter().any(|&v| v != 0),
                u => {
                    let u32_u = u as u32;
                    let mut any = false;
                    for px in buf.iter_mut() {
                        let v = ((*px as u32 * u32_u + 127) / 255) as u8;
                        *px = v;
                        if v != 0 {
                            any = true;
                        }
                    }
                    any
                }
            };
        }
        let source = self.storage.intersection(rect);
        let rx0 = rect.x as i32;
        let ry0 = rect.y as i32;
        let sx0 = self.storage.x as i32;
        let sy0 = self.storage.y as i32;
        let sw = self.storage.width as usize;
        let y_src0 = (source.min_y() as i32 - ry0).max(0) as usize;
        let y_src1 = (source.max_y() as i32 - ry0).clamp(0, h as i32) as usize;
        let x_src0 = (source.min_x() as i32 - rx0).max(0) as usize;
        let x_src1 = (source.max_x() as i32 - rx0).clamp(0, w as i32) as usize;
        let def = self.default_coverage;
        let mut any = false;

        let apply_default_slice = |slice: &mut [u8], any: &mut bool| match def {
            0 => slice.fill(0),
            255 => {
                if !*any && slice.iter().any(|&v| v != 0) {
                    *any = true;
                }
            }
            u => {
                let u32_u = u as u32;
                for px in slice.iter_mut() {
                    let v = ((*px as u32 * u32_u + 127) / 255) as u8;
                    *px = v;
                    if v != 0 {
                        *any = true;
                    }
                }
            }
        };

        if y_src0 > 0 {
            apply_default_slice(&mut buf[..y_src0 * w], &mut any);
        }
        for ly in y_src0..y_src1 {
            let row = &mut buf[ly * w..(ly + 1) * w];
            if x_src0 > 0 {
                apply_default_slice(&mut row[..x_src0], &mut any);
            }
            let src_y = (ry0 + ly as i32 - sy0) as usize;
            let src_x = (rx0 + x_src0 as i32 - sx0) as usize;
            let src_slice =
                &self.pixels[src_y * sw + src_x..src_y * sw + src_x + (x_src1 - x_src0)];
            for (dst, &s) in row[x_src0..x_src1].iter_mut().zip(src_slice.iter()) {
                let v = ((*dst as u32 * s as u32 + 127) / 255) as u8;
                *dst = v;
                if v != 0 {
                    any = true;
                }
            }
            if x_src1 < w {
                apply_default_slice(&mut row[x_src1..], &mut any);
            }
        }
        if y_src1 < h {
            apply_default_slice(&mut buf[y_src1 * w..], &mut any);
        }
        any
    }

    pub fn bytes(&self) -> Vec<u8> {
        self.bytes_in(RectF::new(0.0, 0.0, self.width as f32, self.height as f32))
    }

    pub fn combine(
        old: Option<&Self>,
        new: &[u8],
        op: MaskOp,
        source_rect: Option<RectF>,
    ) -> Vec<u8> {
        let Some(old) = old else {
            return new.to_vec();
        };
        if op == MaskOp::Replace {
            return new.to_vec();
        }
        let rect =
            source_rect.unwrap_or_else(|| RectF::new(0.0, 0.0, old.width as f32, old.height as f32));
        let w = rect.width as usize;
        let h = rect.height as usize;
        let original = if op == MaskOp::Intersect {
            old.bytes_in(rect)
        } else {
            Vec::new()
        };
        let mut out = if op == MaskOp::Intersect {
            vec![0u8; (old.width as usize) * (old.height as usize)]
        } else {
            old.bytes()
        };
        let old_w = old.width as usize;
        let rx0 = rect.x as usize;
        let ry0 = rect.y as usize;
        for row in 0..h {
            let offset = (row + ry0) * old_w + rx0;
            for col in 0..w {
                let i = row * w + col;
                match op {
                    MaskOp::Replace => {}
                    MaskOp::Add => {
                        out[offset + col] = out[offset + col].max(new[i]);
                    }
                    MaskOp::Subtract => {
                        out[offset + col] =
                            ((out[offset + col] as u32 * (255 - new[i] as u32) + 127) / 255) as u8;
                    }
                    MaskOp::Intersect => {
                        out[offset + col] =
                            ((original[i] as u32 * new[i] as u32 + 127) / 255) as u8;
                    }
                }
            }
        }
        out
    }
}

/// Pure-CPU selection algorithms matching `Selection.swift` verbatim.
pub fn lasso_rasterize(points: &[PointF], w: i32, h: i32) -> Vec<u8> {
    let count = (w.max(0) as usize) * (h.max(0) as usize);
    let mut mask = vec![0u8; count];
    if points.len() < 3 || w <= 0 || h <= 0 {
        return mask;
    }
    let min_y_f = points
        .iter()
        .map(|p| p.y)
        .fold(f32::INFINITY, f32::min);
    let max_y_f = points
        .iter()
        .map(|p| p.y)
        .fold(f32::NEG_INFINITY, f32::max);
    let y0 = clamp_i32(min_y_f.floor() as i32, 0, h);
    let y1 = clamp_i32(max_y_f.ceil() as i32, 0, h);
    if y1 <= y0 {
        return mask;
    }
    let mut intersections = Vec::<f32>::with_capacity(16);
    let wf = w as f32;
    let wu = w as usize;
    for y in y0..y1 {
        for off in [0.25f32, 0.75f32] {
            let scan = (y as f32) + off;
            intersections.clear();
            let mut a = *points.last().unwrap();
            for &b in points {
                if (a.y > scan) != (b.y > scan) {
                    intersections.push(a.x + (scan - a.y) * (b.x - a.x) / (b.y - a.y));
                }
                a = b;
            }
            intersections.sort_by(|x, y| x.total_cmp(y));
            let mut k = 0;
            while k + 1 < intersections.len() {
                let lo = clamp_f32(intersections[k], 0.0, wf);
                let hi = clamp_f32(intersections[k + 1], 0.0, wf);
                let x0 = lo.floor() as i32;
                let x1 = hi.ceil() as i32;
                for x in x0..x1 {
                    if x >= 0 && x < w {
                        let cover = (hi.min((x + 1) as f32) - lo.max(x as f32)).max(0.0);
                        let i = (y as usize) * wu + (x as usize);
                        let add = (cover * 127.5).round() as u32;
                        mask[i] = (mask[i] as u32 + add).min(255) as u8;
                    }
                }
                k += 2;
            }
        }
    }
    mask
}

/// Magic Wand selection / flood-fill mask matching `PixelMask.wand` in `Selection.swift`.
pub fn wand_select(pixels: &[u8], w: i32, h: i32, x: i32, y: i32, options: WandOptions) -> Vec<u8> {
    let count = (w.max(0) as usize) * (h.max(0) as usize);
    let mut result = vec![0u8; count];
    if w <= 0 || h <= 0 || x < 0 || y < 0 || x >= w || y >= h || pixels.len() != count * 4 {
        return result;
    }

    let mut inv_alpha_lut = [0.0f32; 256];
    for i in 1..256 {
        inv_alpha_lut[i] = 255.0 / (i as f32);
    }

    let t = clamp_i32(options.tolerance, 0, 255);
    let tf = t as f32;
    let max_weighted_sq = 9.0 * tf * tf;

    let wu = w as usize;
    let hu = h as usize;
    let start = ((y as usize) * wu + (x as usize)) * 4;
    let sa = pixels[start + 3] as i32;
    let seed_transparent = sa == 0;
    let (sr, sg, sb) = if seed_transparent {
        (0.0f32, 0.0f32, 0.0f32)
    } else {
        let s_inv = inv_alpha_lut[sa as usize];
        (
            pixels[start] as f32 * s_inv,
            pixels[start + 1] as f32 * s_inv,
            pixels[start + 2] as f32 * s_inv,
        )
    };

    let matches = |idx: usize| -> bool {
        let k = idx * 4;
        let a = pixels[k + 3] as i32;
        if seed_transparent {
            return a <= t;
        }
        if (a - sa).abs() > t {
            return false;
        }
        if a == 0 {
            return (2.0 * sr * sr + 4.0 * sg * sg + 3.0 * sb * sb) <= max_weighted_sq;
        }
        let inv = inv_alpha_lut[a as usize];
        let dr = pixels[k] as f32 * inv - sr;
        let dg = pixels[k + 1] as f32 * inv - sg;
        let db = pixels[k + 2] as f32 * inv - sb;
        (2.0 * dr * dr + 4.0 * dg * dg + 3.0 * db * db) <= max_weighted_sq
    };

    let mut min_x = w;
    let mut min_y = h;
    let mut max_x = -1i32;
    let mut max_y = -1i32;

    if options.contiguous {
        let seed_row = (y as usize) * wu;
        let mut lx = x;
        while lx > 0 && matches(seed_row + (lx - 1) as usize) {
            lx -= 1;
        }
        let mut rx = x;
        while rx + 1 < w && matches(seed_row + (rx + 1) as usize) {
            rx += 1;
        }
        for cx in lx..=rx {
            result[seed_row + cx as usize] = 255;
        }
        min_x = lx;
        max_x = rx;
        min_y = y;
        max_y = y;

        let mut stack: Vec<(i32, i32, i32, i32)> = Vec::with_capacity(16384.max(wu * 4));
        if y + 1 < h {
            stack.push((y + 1, lx, rx, 1));
        }
        if y > 0 {
            stack.push((y - 1, lx, rx, -1));
        }

        while let Some((cy, x1, x2, dy)) = stack.pop() {
            let row_base = (cy as usize) * wu;
            let mut cx = x1;

            if result[row_base + cx as usize] == 0 && matches(row_base + cx as usize) {
                let mut span_start = cx;
                while span_start > 0
                    && result[row_base + (span_start - 1) as usize] == 0
                    && matches(row_base + (span_start - 1) as usize)
                {
                    span_start -= 1;
                }
                let mut span_end = cx;
                while span_end + 1 < w
                    && result[row_base + (span_end + 1) as usize] == 0
                    && matches(row_base + (span_end + 1) as usize)
                {
                    span_end += 1;
                }
                for fx in span_start..=span_end {
                    result[row_base + fx as usize] = 255;
                }
                min_x = min_x.min(span_start);
                max_x = max_x.max(span_end);
                min_y = min_y.min(cy);
                max_y = max_y.max(cy);

                let ny = cy + dy;
                if ny >= 0 && ny < h {
                    stack.push((ny, span_start, span_end, dy));
                }
                let py = cy - dy;
                if py >= 0 && py < h {
                    if span_start < x1 {
                        stack.push((py, span_start, x1 - 1, -dy));
                    }
                    if span_end > x2 {
                        stack.push((py, x2 + 1, span_end, -dy));
                    }
                }
                cx = span_end + 2;
            } else {
                cx += 1;
            }

            while cx <= x2 {
                if result[row_base + cx as usize] == 0 && matches(row_base + cx as usize) {
                    let span_start = cx;
                    let mut span_end = cx;
                    while span_end + 1 < w
                        && result[row_base + (span_end + 1) as usize] == 0
                        && matches(row_base + (span_end + 1) as usize)
                    {
                        span_end += 1;
                    }
                    for fx in span_start..=span_end {
                        result[row_base + fx as usize] = 255;
                    }
                    min_x = min_x.min(span_start);
                    max_x = max_x.max(span_end);
                    min_y = min_y.min(cy);
                    max_y = max_y.max(cy);

                    let ny = cy + dy;
                    if ny >= 0 && ny < h {
                        stack.push((ny, span_start, span_end, dy));
                    }
                    if span_end > x2 {
                        let py = cy - dy;
                        if py >= 0 && py < h {
                            stack.push((py, x2 + 1, span_end, -dy));
                        }
                    }
                    cx = span_end + 2;
                } else {
                    cx += 1;
                }
            }
        }
    } else {
        for py in 0..h {
            let row_base = (py as usize) * wu;
            let mut row_min_x = w;
            let mut row_max_x = -1i32;
            for px in 0..w {
                let idx = row_base + px as usize;
                if matches(idx) {
                    result[idx] = 255;
                    if row_min_x == w {
                        row_min_x = px;
                    }
                    row_max_x = px;
                }
            }
            if row_max_x >= 0 {
                min_x = min_x.min(row_min_x);
                max_x = max_x.max(row_max_x);
                min_y = min_y.min(py);
                max_y = max_y.max(py);
            }
        }
    }

    if options.anti_alias && max_x >= min_x && max_y >= min_y {
        if t < 255 {
            let fx0 = (min_x - 1).max(0);
            let fy0 = (min_y - 1).max(0);
            let fx1 = (max_x + 2).min(w);
            let fy1 = (max_y + 2).min(h);
            let fringe = (tf * 0.25).clamp(8.0, 24.0);
            let max_fringe_dist = tf + fringe;
            let inv_fringe = 1.0 / fringe;

            for py in fy0..fy1 {
                let row_base = (py as usize) * wu;
                for px in fx0..fx1 {
                    let idx = row_base + px as usize;
                    if result[idx] != 0 {
                        continue;
                    }
                    let adj = (px > 0 && result[idx - 1] == 255)
                        || (px + 1 < w && result[idx + 1] == 255)
                        || (py > 0 && result[idx - wu] == 255)
                        || (py + 1 < h && result[idx + wu] == 255);
                    if !adj {
                        continue;
                    }
                    let d = if seed_transparent {
                        pixels[idx * 4 + 3] as f32
                    } else {
                        let k = idx * 4;
                        let a = pixels[k + 3] as i32;
                        let a_diff = (a - sa).abs() as f32;
                        if a_diff >= max_fringe_dist {
                            continue;
                        }
                        let c_dist = if a == 0 {
                            ((2.0 * sr * sr + 4.0 * sg * sg + 3.0 * sb * sb) / 9.0).sqrt()
                        } else {
                            let inv = inv_alpha_lut[a as usize];
                            let dr = pixels[k] as f32 * inv - sr;
                            let dg = pixels[k + 1] as f32 * inv - sg;
                            let db = pixels[k + 2] as f32 * inv - sb;
                            ((2.0 * dr * dr + 4.0 * dg * dg + 3.0 * db * db) / 9.0).sqrt()
                        };
                        a_diff.max(c_dist)
                    };
                    if d < max_fringe_dist {
                        let u = clamp_f32((max_fringe_dist - d) * inv_fringe, 0.0, 1.0);
                        let cov = u * u * (3.0 - 2.0 * u);
                        result[idx] = clamp_i32((cov * 255.0).round() as i32, 1, 254) as u8;
                    }
                }
            }
        }

        // Gentle 3x3 edge smoothing restricted to tight bbox + 2px using a 3-row rolling buffer.
        let sx0 = (min_x - 2).max(0) as usize;
        let sy0 = (min_y - 2).max(0) as usize;
        let sx1 = (max_x + 3).min(w) as usize;
        let sy1 = (max_y + 3).min(h) as usize;
        let box_w = sx1 - sx0;
        let stride_w = box_w + 2;
        let mut ring = vec![0u8; stride_w * 3];

        let load_row = |ry: isize, offset: usize, dst_mask: &[u8], ring_buf: &mut [u8]| {
            let cy = ry.clamp(0, (hu - 1) as isize) as usize;
            let row_base = cy * wu;
            ring_buf[offset] = dst_mask[row_base + sx0.saturating_sub(1)];
            ring_buf[offset + 1..offset + 1 + box_w]
                .copy_from_slice(&dst_mask[row_base + sx0..row_base + sx0 + box_w]);
            ring_buf[offset + box_w + 1] = dst_mask[row_base + sx1.min(wu - 1)];
        };

        let mut o_prev = 0usize;
        let mut o_curr = stride_w;
        let mut o_next = stride_w * 2;
        load_row(sy0 as isize - 1, o_prev, &result, &mut ring);
        load_row(sy0 as isize, o_curr, &result, &mut ring);

        for py in sy0..sy1 {
            load_row(py as isize + 1, o_next, &result, &mut ring);
            let out_base = py * wu + sx0;
            for i in 1..=box_w {
                let c = ring[o_curr + i] as u32;
                let a0 = ring[o_prev + i - 1];
                let a1 = ring[o_prev + i];
                let a2 = ring[o_prev + i + 1];
                let b0 = ring[o_curr + i - 1];
                let b2 = ring[o_curr + i + 1];
                let c0 = ring[o_next + i - 1];
                let c1 = ring[o_next + i];
                let c2 = ring[o_next + i + 1];
                if c == 255 {
                    if (a0 & a1 & a2 & b0 & b2 & c0 & c1 & c2) == 255 {
                        continue;
                    }
                } else if c == 0 && (a0 | a1 | a2 | b0 | b2 | c0 | c1 | c2) == 0 {
                    continue;
                }
                let cardinals = a1 as u32 + b0 as u32 + b2 as u32 + c1 as u32;
                let diagonals = a0 as u32 + a2 as u32 + c0 as u32 + c2 as u32;
                result[out_base + i - 1] = ((c * 12 + cardinals * 2 + diagonals + 12) / 24) as u8;
            }
            let tmp = o_prev;
            o_prev = o_curr;
            o_curr = o_next;
            o_next = tmp;
        }
    }

    if options.expand != 0 {
        result = expand_mask(&result, w, h, options.expand);
    }
    if options.feather > 0.01 {
        result = feather_mask(&result, w, h, options.feather);
    }
    result
}

pub fn expand_mask(bytes: &[u8], w: i32, h: i32, radius: i32) -> Vec<u8> {
    if w <= 0 || h <= 0 || bytes.len() != (w as usize) * (h as usize) || radius == 0 {
        return bytes.to_vec();
    }
    let is_dilation = radius > 0;
    let r = radius.abs().min(w.max(h)) as usize;
    let Some((b_min_x, b_min_y, b_max_x, b_max_y)) = non_zero_bounds(bytes, w, h, 0) else {
        return bytes.to_vec();
    };

    let pad = radius.abs() + 1;
    let bx0 = (b_min_x - pad).max(0) as usize;
    let by0 = (b_min_y - pad).max(0) as usize;
    let bx1 = (b_max_x + pad + 1).min(w) as usize;
    let by1 = (b_max_y + pad + 1).min(h) as usize;
    let box_w = bx1 - bx0;
    let box_h = by1 - by0;
    let wu = w as usize;

    let mut out = vec![0u8; wu * (h as usize)];
    let mut tmp = vec![0u8; box_w * box_h];
    let mut dq = vec![0usize; box_w.max(box_h)];
    let mut col_in = vec![0u8; box_h];
    let mut col_out = vec![0u8; box_h];

    let slide_1d = |input: &[u8], output: &mut [u8], dq: &mut [usize]| {
        let len = input.len();
        let mut head = 0usize;
        let mut tail = 0usize;
        let total = len + r;
        if is_dilation {
            for i in 0..total {
                if i < len {
                    let v = input[i];
                    while tail > head && input[dq[tail - 1]] <= v {
                        tail -= 1;
                    }
                    dq[tail] = i;
                    tail += 1;
                }
                if i >= r {
                    let out_idx = i - r;
                    if dq[head] + r < out_idx {
                        head += 1;
                    }
                    output[out_idx] = input[dq[head]];
                }
            }
        } else {
            for i in 0..total {
                if i < len {
                    let v = input[i];
                    while tail > head && input[dq[tail - 1]] >= v {
                        tail -= 1;
                    }
                    dq[tail] = i;
                    tail += 1;
                }
                if i >= r {
                    let out_idx = i - r;
                    if dq[head] + r < out_idx {
                        head += 1;
                    }
                    output[out_idx] = input[dq[head]];
                }
            }
        }
    };

    for ry in 0..box_h {
        let src_row = &bytes[(by0 + ry) * wu + bx0..(by0 + ry) * wu + bx0 + box_w];
        let dst_row = &mut tmp[ry * box_w..(ry + 1) * box_w];
        slide_1d(src_row, dst_row, &mut dq);
    }

    for rx in 0..box_w {
        for ry in 0..box_h {
            col_in[ry] = tmp[ry * box_w + rx];
        }
        slide_1d(&col_in, &mut col_out, &mut dq);
        for ry in 0..box_h {
            out[(by0 + ry) * wu + bx0 + rx] = col_out[ry];
        }
    }
    out
}

pub fn feather_mask(bytes: &[u8], w: i32, h: i32, radius: f32) -> Vec<u8> {
    if w <= 0 || h <= 0 || bytes.len() != (w as usize) * (h as usize) || radius <= 0.01 {
        return bytes.to_vec();
    }
    let Some((b_min_x, b_min_y, b_max_x, b_max_y)) = non_zero_bounds(bytes, w, h, 0) else {
        return bytes.to_vec();
    };

    let pad = (radius * 2.0).ceil() as i32 + 2;
    let bx0 = (b_min_x - pad).max(0) as usize;
    let by0 = (b_min_y - pad).max(0) as usize;
    let bx1 = (b_max_x + pad + 1).min(w) as usize;
    let by1 = (b_max_y + pad + 1).min(h) as usize;
    let box_w = bx1 - bx0;
    let box_h = by1 - by0;
    let wu = w as usize;

    // Kovesi 3-pass box blur radii approximating Gaussian(sigma = radius).
    let sigma = radius.max(0.85);
    let w_ideal = ((12.0 * sigma * sigma / 3.0) + 1.0).sqrt();
    let mut wl = w_ideal.floor() as i32;
    if wl % 2 == 0 {
        wl -= 1;
    }
    wl = wl.max(1);
    let wu_k = wl + 2;
    let m_ideal = (12.0 * sigma * sigma - (3 * wl * wl) as f32 - (12 * wl) as f32 - 9.0)
        / (-4.0 * wl as f32 - 4.0);
    let m = clamp_i32(m_ideal.round() as i32, 0, 3);
    let r0 = (((if 0 < m { wl } else { wu_k }) - 1) / 2) as usize;
    let r1 = (((if 1 < m { wl } else { wu_k }) - 1) / 2) as usize;
    let r2 = (((if 2 < m { wl } else { wu_k }) - 1) / 2) as usize;

    let mut out = vec![0u8; wu * (h as usize)];
    let mut tmp = vec![0.0f32; box_w * box_h];
    let mut row_a = vec![0.0f32; box_w];
    let mut row_b = vec![0.0f32; box_w];
    let mut col_a = vec![0.0f32; box_h];
    let mut col_b = vec![0.0f32; box_h];

    let box_blur_1d = |src: &[f32], dst: &mut [f32], r: usize| {
        let len = src.len();
        let inv_win = 1.0 / ((2 * r + 1) as f64);
        let mut sum = (src[0] as f64) * ((r + 1) as f64);
        for k in 1..=r {
            sum += src[k.min(len - 1)] as f64;
        }
        dst[0] = (sum * inv_win) as f32;
        for i in 1..len {
            let add_idx = (i + r).min(len - 1);
            let sub_idx = i.saturating_sub(r + 1);
            sum += src[add_idx] as f64 - src[sub_idx] as f64;
            dst[i] = (sum * inv_win) as f32;
        }
    };

    for ry in 0..box_h {
        let src_row = &bytes[(by0 + ry) * wu + bx0..(by0 + ry) * wu + bx0 + box_w];
        for rx in 0..box_w {
            row_a[rx] = src_row[rx] as f32;
        }
        let mut src_is_a = true;
        for r in [r0, r1, r2] {
            if r > 0 {
                if src_is_a {
                    box_blur_1d(&row_a, &mut row_b, r);
                } else {
                    box_blur_1d(&row_b, &mut row_a, r);
                }
                src_is_a = !src_is_a;
            }
        }
        let final_row = if src_is_a { &row_a } else { &row_b };
        tmp[ry * box_w..(ry + 1) * box_w].copy_from_slice(final_row);
    }

    for rx in 0..box_w {
        for ry in 0..box_h {
            col_a[ry] = tmp[ry * box_w + rx];
        }
        let mut src_is_a = true;
        for r in [r0, r1, r2] {
            if r > 0 {
                if src_is_a {
                    box_blur_1d(&col_a, &mut col_b, r);
                } else {
                    box_blur_1d(&col_b, &mut col_a, r);
                }
                src_is_a = !src_is_a;
            }
        }
        let final_col = if src_is_a { &col_a } else { &col_b };
        for ry in 0..box_h {
            out[(by0 + ry) * wu + bx0 + rx] =
                clamp_i32(final_col[ry].round() as i32, 0, 255) as u8;
        }
    }

    out
}

pub fn non_zero_bounds(
    p: &[u8],
    w: i32,
    h: i32,
    background: u8,
) -> Option<(i32, i32, i32, i32)> {
    if w <= 0 || h <= 0 || p.len() != (w as usize) * (h as usize) {
        return None;
    }
    let wu = w as usize;
    let mut min_x = w;
    let mut min_y = h;
    let mut max_x = -1i32;
    let mut max_y = -1i32;
    for y in 0..h {
        let off = (y as usize) * wu;
        let mut x = 0i32;
        while x < w && p[off + x as usize] == background {
            x += 1;
        }
        if x == w {
            continue;
        }
        if x < min_x {
            min_x = x;
        }
        if y < min_y {
            min_y = y;
        }
        max_y = y;
        let mut rx = w - 1;
        while rx > x && p[off + rx as usize] == background {
            rx -= 1;
        }
        if rx > max_x {
            max_x = rx;
        }
    }
    if max_x >= min_x {
        Some((min_x, min_y, max_x, max_y))
    } else {
        None
    }
}
