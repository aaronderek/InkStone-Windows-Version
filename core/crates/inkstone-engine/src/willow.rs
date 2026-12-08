//! Willow (柳叶笔) live even-odd polygon fill/erase stroke & antialiased tile rasterizer.
//! Ported from `Willow.swift` and optimized with incremental tile-row edge bucketing,
//! per-tile Active Edge Table (AET), solid/empty tile classification, and batched GPU uploads.

use std::collections::{HashMap, HashSet};
use uuid::Uuid;

use crate::color::InkColor;
use crate::error::InkResult;
use crate::gpu_backend::{GpuBackend, GpuFormat};
use crate::selection::PixelMask;
use crate::types::{
    clamp_f32, tile_keys_in_rect, PaintGpu, PointF, RectF, TileKey, WillowMode, TILE_SIDE,
};

const SUBS: [f32; 4] = [0.125, 0.375, 0.625, 0.875];
const NONE_EDGE: u32 = u32::MAX;

#[derive(Debug, Clone, Copy)]
pub enum PathOp {
    MoveTo(PointF),
    LineTo(PointF),
    QuadTo { control: PointF, end: PointF },
}

/// Pre-oriented non-horizontal polygon edge in document coordinates (`y_min < y_max`).
#[derive(Debug, Clone, Copy)]
struct FlatEdge {
    y_min: f32,
    y_max: f32,
    x_at_ymin: f32,
    dx_dy: f32,
    x_min: f32,
    x_max: f32,
}

impl FlatEdge {
    #[inline]
    fn from_points(a: PointF, b: PointF) -> Option<Self> {
        if a.y == b.y {
            return None;
        }
        let (lo, hi) = if a.y < b.y { (a, b) } else { (b, a) };
        let dy = hi.y - lo.y;
        if dy <= 0.0 || !dy.is_finite() {
            return None;
        }
        let dx_dy = (hi.x - lo.x) / dy;
        if !dx_dy.is_finite() {
            return None;
        }
        Some(Self {
            y_min: lo.y,
            y_max: hi.y,
            x_at_ymin: lo.x,
            dx_dy,
            x_min: lo.x.min(hi.x),
            x_max: lo.x.max(hi.x),
        })
    }
}

/// Tile-local edge stored in the per-tile Active Edge Table linked list.
#[derive(Debug, Clone, Copy)]
struct LocalEdge {
    y_min: f32,
    y_max: f32,
    x_at_ymin: f32,
    dx_dy: f32,
    next: u32,
}

pub(crate) enum TileCoverage {
    Empty,
    Solid,
    Partial,
}

pub(crate) enum WillowTileUpdate<T> {
    Empty,
    Unchanged(T),
    Updated(T),
}

/// Smallest subscanline index `s` in `0..=1024` such that `ty0 + s * 0.25 + 0.125 >= y`.
/// Exact in IEEE-754 f32 because 0.125 and 0.25 are exact binary fractions.
#[inline]
fn subscan_ge(y: f32, ty0: f32) -> usize {
    if y <= ty0 + 0.125 {
        return 0;
    }
    if y > ty0 + 255.875 {
        return 1024;
    }
    let mut s = ((y - ty0 - 0.125) * 4.0).ceil() as i32;
    s = s.clamp(0, 1024);
    while s > 0 && (ty0 + ((s - 1) as f32) * 0.25 + 0.125) >= y {
        s -= 1;
    }
    while s < 1024 && (ty0 + (s as f32) * 0.25 + 0.125) < y {
        s += 1;
    }
    s as usize
}

#[inline]
fn add_span(row_cov: &mut [f32; TILE_SIDE as usize], lo: f32, hi: f32, weight: f32) {
    if hi <= lo {
        return;
    }
    let ix0 = (lo.floor() as i32).clamp(0, TILE_SIDE - 1) as usize;
    let ix1 = (hi.floor() as i32).clamp(0, TILE_SIDE) as usize;
    if ix0 == ix1 {
        row_cov[ix0] += (hi - lo) * weight;
        return;
    }
    row_cov[ix0] += ((ix0 + 1) as f32 - lo) * weight;
    let full_end = ix1.min(TILE_SIDE as usize);
    for slot in &mut row_cov[(ix0 + 1)..full_end] {
        *slot += weight;
    }
    if ix1 < TILE_SIDE as usize {
        let rem = hi - (ix1 as f32);
        if rem > 0.0 {
            row_cov[ix1] += rem * weight;
        }
    }
}

#[inline]
fn sort_crossings(xs: &mut [f32]) {
    let n = xs.len();
    if n <= 16 {
        for i in 1..n {
            let v = xs[i];
            let mut j = i;
            while j > 0 && xs[j - 1] > v {
                xs[j] = xs[j - 1];
                j -= 1;
            }
            xs[j] = v;
        }
    } else {
        xs.sort_unstable_by(f32::total_cmp);
    }
}

/// Pure-Rust antialiased even-odd path rasterizer for 256×256 Willow tiles.
/// Uses adaptive quadratic flattening, O(1) left-of-tile parity accumulation,
/// constant solid/empty tile classification, and a per-tile Active Edge Table (AET)
/// with 4-subscanline analytical horizontal coverage.
pub struct WillowRasterizer {
    scratch: Vec<u8>,
    tile_edges: Vec<LocalEdge>,
    active: Vec<usize>,
    xs: Vec<f32>,
    temp_edges: Vec<FlatEdge>,
}

impl WillowRasterizer {
    pub fn new() -> Self {
        Self {
            scratch: vec![0u8; (TILE_SIDE * TILE_SIDE) as usize],
            tile_edges: Vec::with_capacity(64),
            active: Vec::with_capacity(32),
            xs: Vec::with_capacity(32),
            temp_edges: Vec::new(),
        }
    }

    /// Rasterizes closed `ops` (appending line to `tip` and closing to `anchor`) in
    /// document space into a 256×256 tile at `key`, clipped to `limits`.
    /// Returns `Some(&[u8])` if at least one pixel has non-zero coverage.
    pub fn rasterize_tile<T: Clone>(
        &mut self,
        ops: &[PathOp],
        anchor: PointF,
        tip: PointF,
        key: TileKey,
        limits: RectF,
        selection: Option<&PixelMask<T>>,
    ) -> Option<&[u8]> {
        let tile_rect = key.rect();
        if tile_rect.intersection(limits).is_empty() {
            return None;
        }

        // Flatten ops into `temp_edges` (reused buffer).
        let mut edges = std::mem::take(&mut self.temp_edges);
        edges.clear();
        let mut cur = anchor;
        let mut vertex_count = 0usize;
        let mut first_pt = anchor;
        for &op in ops {
            match op {
                PathOp::MoveTo(p) => {
                    cur = p;
                    first_pt = p;
                    vertex_count = 1;
                }
                PathOp::LineTo(p) => {
                    if p != cur {
                        if let Some(e) = FlatEdge::from_points(cur, p) {
                            edges.push(e);
                        }
                        cur = p;
                        vertex_count += 1;
                    }
                }
                PathOp::QuadTo { control, end } => {
                    const STEPS: usize = 4;
                    let start = cur;
                    for step in 1..=STEPS {
                        let t = (step as f32) / (STEPS as f32);
                        let inv = 1.0 - t;
                        let pt = PointF::new(
                            inv * inv * start.x + 2.0 * inv * t * control.x + t * t * end.x,
                            inv * inv * start.y + 2.0 * inv * t * control.y + t * t * end.y,
                        );
                        if pt != cur {
                            if let Some(e) = FlatEdge::from_points(cur, pt) {
                                edges.push(e);
                            }
                            cur = pt;
                            vertex_count += 1;
                        }
                    }
                }
            }
        }
        if tip != cur {
            if let Some(e) = FlatEdge::from_points(cur, tip) {
                edges.push(e);
            }
            cur = tip;
            vertex_count += 1;
        }
        if vertex_count < 3 {
            self.temp_edges = edges;
            return None;
        }
        if let Some(e) = FlatEdge::from_points(cur, first_pt) {
            edges.push(e);
        }

        let cov = self.rasterize_edges_classified(
            edges.iter().copied(),
            key,
            limits,
            selection,
        );
        self.temp_edges = edges;

        match cov {
            TileCoverage::Empty => None,
            TileCoverage::Solid => {
                self.scratch.fill(255);
                Some(&self.scratch)
            }
            TileCoverage::Partial => Some(&self.scratch),
        }
    }

    fn rasterize_edges_classified<T: Clone, I: Iterator<Item = FlatEdge>>(
        &mut self,
        edges: I,
        key: TileKey,
        limits: RectF,
        selection: Option<&PixelMask<T>>,
    ) -> TileCoverage {
        let tile_rect = key.rect();
        let clipped = tile_rect.intersection(limits);
        if clipped.is_empty() {
            return TileCoverage::Empty;
        }

        let sel_uniform = selection.and_then(|sel| sel.tile_uniform(tile_rect));
        if sel_uniform == Some(0) {
            return TileCoverage::Empty;
        }

        let tx0 = tile_rect.x;
        let ty0 = tile_rect.y;
        let clip_x0 = (clipped.min_x() - tx0).clamp(0.0, TILE_SIDE as f32);
        let clip_x1 = (clipped.max_x() - tx0).clamp(0.0, TILE_SIDE as f32);
        let clip_y0 = ((clipped.min_y() - ty0).floor() as i32).clamp(0, TILE_SIDE);
        let clip_y1 = ((clipped.max_y() - ty0).ceil() as i32).clamp(0, TILE_SIDE);
        if clip_y1 <= clip_y0 || clip_x1 <= clip_x0 {
            return TileCoverage::Empty;
        }

        let clip_min_x_doc = tx0 + clip_x0;
        let clip_max_x_doc = tx0 + clip_x1;
        let clip_min_y_doc = ty0 + clip_y0 as f32;
        let clip_max_y_doc = ty0 + clip_y1 as f32;
        let sub_start = (clip_y0 as usize) * 4;
        let sub_end = (clip_y1 as usize) * 4;
        let unclipped_full_tile =
            clip_x0 == 0.0 && clip_x1 == TILE_SIDE as f32 && clip_y0 == 0 && clip_y1 == TILE_SIDE;

        self.tile_edges.clear();
        let mut row_head = [NONE_EDGE; TILE_SIDE as usize];
        let mut left_diff = [0u8; (TILE_SIDE * 4) as usize];
        let mut full_left_parity = 0u8;
        let mut any_partial_left = false;

        for e in edges {
            if e.y_max <= clip_min_y_doc || e.y_min >= clip_max_y_doc {
                continue;
            }
            if e.x_min >= clip_max_x_doc {
                continue;
            }
            if e.x_max <= clip_min_x_doc {
                let s0 = subscan_ge(e.y_min, ty0).max(sub_start);
                let s1 = subscan_ge(e.y_max, ty0).min(sub_end);
                if s0 < s1 {
                    if s0 == sub_start && s1 == sub_end {
                        full_left_parity ^= 1;
                    } else {
                        left_diff[s0] ^= 1;
                        if s1 < (TILE_SIDE * 4) as usize {
                            left_diff[s1] ^= 1;
                        }
                        any_partial_left = true;
                    }
                }
                continue;
            }
            let s0 = subscan_ge(e.y_min, ty0).max(sub_start);
            let s1 = subscan_ge(e.y_max, ty0).min(sub_end);
            if s0 >= s1 {
                continue;
            }
            let start_ly = (s0 / 4).clamp(clip_y0 as usize, (clip_y1 as usize) - 1);
            let edge_idx = self.tile_edges.len() as u32;
            self.tile_edges.push(LocalEdge {
                y_min: e.y_min,
                y_max: e.y_max,
                x_at_ymin: e.x_at_ymin - tx0,
                dx_dy: e.dx_dy,
                next: row_head[start_ly],
            });
            row_head[start_ly] = edge_idx;
        }

        let side = TILE_SIDE as usize;

        // Fast Path 1: No edges cross the tile and left parity is constant across the whole tile.
        if self.tile_edges.is_empty() && !any_partial_left {
            if full_left_parity == 0 {
                return TileCoverage::Empty;
            }
            if unclipped_full_tile {
                if selection.is_none() || sel_uniform == Some(255) {
                    return TileCoverage::Solid;
                }
                self.scratch.fill(255);
                let sel = selection.unwrap();
                return if sel.apply_to_tile(tile_rect, &mut self.scratch) {
                    TileCoverage::Partial
                } else {
                    TileCoverage::Empty
                };
            }
            self.scratch.fill(0);
            fill_clipped_rows(
                &mut self.scratch,
                clip_y0 as usize,
                clip_y1 as usize,
                clip_x0,
                clip_x1,
                1.0,
            );
            if let Some(sel) = selection {
                if !sel.apply_to_tile(tile_rect, &mut self.scratch) {
                    return TileCoverage::Empty;
                }
            }
            return TileCoverage::Partial;
        }

        // Fast Path 2: No edges cross the tile horizontally; only left-side parity bands change.
        if self.tile_edges.is_empty() {
            self.scratch.fill(0);
            let mut parity = full_left_parity;
            let mut any_nonzero = false;
            let mut all_solid = unclipped_full_tile;
            let exact_int_x = clip_x0.fract() == 0.0 && clip_x1.fract() == 0.0;
            let ix0 = clip_x0 as usize;
            let ix1 = clip_x1 as usize;
            const BAND_BYTE: [u8; 5] = [0, 64, 128, 191, 255];

            for ly in (clip_y0 as usize)..(clip_y1 as usize) {
                let s_base = ly * 4;
                let mut count = 0usize;
                for sub_idx in 0..4 {
                    parity ^= left_diff[s_base + sub_idx];
                    count += parity as usize;
                }
                if count == 0 {
                    all_solid = false;
                    continue;
                }
                if count < 4 {
                    all_solid = false;
                }
                any_nonzero = true;
                if exact_int_x {
                    let base = ly * side;
                    self.scratch[base + ix0..base + ix1].fill(BAND_BYTE[count]);
                } else {
                    fill_clipped_rows(
                        &mut self.scratch,
                        ly,
                        ly + 1,
                        clip_x0,
                        clip_x1,
                        (count as f32) * 0.25,
                    );
                }
            }

            if !any_nonzero {
                return TileCoverage::Empty;
            }
            if all_solid && (selection.is_none() || sel_uniform == Some(255)) {
                return TileCoverage::Solid;
            }
            if let Some(sel) = selection {
                if !sel.apply_to_tile(tile_rect, &mut self.scratch) {
                    return TileCoverage::Empty;
                }
            }
            return TileCoverage::Partial;
        }

        // General Path: Per-tile Active Edge Table across rows clip_y0..clip_y1.
        self.scratch.fill(0);
        self.active.clear();
        let mut left_parity = full_left_parity;
        let mut any_nonzero = false;
        let mut all_solid = unclipped_full_tile;

        for ly in (clip_y0 as usize)..(clip_y1 as usize) {
            let mut cur_idx = row_head[ly];
            while cur_idx != NONE_EDGE {
                let i = cur_idx as usize;
                self.active.push(i);
                cur_idx = self.tile_edges[i].next;
            }

            let row_first_sub_y = ty0 + (ly as f32) + SUBS[0];
            if !self.active.is_empty() {
                let tile_edges = &self.tile_edges;
                self.active.retain(|&idx| tile_edges[idx].y_max > row_first_sub_y);
            }

            let s_base = ly * 4;
            if self.active.is_empty() && !any_partial_left {
                if left_parity == 0 {
                    all_solid = false;
                    continue;
                }
                any_nonzero = true;
                if unclipped_full_tile {
                    let base = ly * side;
                    self.scratch[base..base + side].fill(255);
                } else {
                    fill_clipped_rows(&mut self.scratch, ly, ly + 1, clip_x0, clip_x1, 1.0);
                }
                continue;
            }

            let mut row_cov = [0.0f32; TILE_SIDE as usize];
            let mut row_touched = false;

            for sub_idx in 0..4 {
                if any_partial_left {
                    left_parity ^= left_diff[s_base + sub_idx];
                }
                let scan_y = ty0 + (ly as f32) + SUBS[sub_idx];
                let mut scan_inside = left_parity != 0;
                self.xs.clear();

                for &idx in &self.active {
                    let e = &self.tile_edges[idx];
                    if e.y_min <= scan_y && scan_y < e.y_max {
                        let ix = e.x_at_ymin + (scan_y - e.y_min) * e.dx_dy;
                        if ix <= clip_x0 {
                            scan_inside = !scan_inside;
                        } else if ix < clip_x1 {
                            self.xs.push(ix);
                        }
                    }
                }

                if self.xs.is_empty() {
                    if scan_inside {
                        row_touched = true;
                        add_span(&mut row_cov, clip_x0, clip_x1, 0.25);
                    }
                } else {
                    sort_crossings(&mut self.xs);
                    let mut cur_inside = scan_inside;
                    let mut span_start = clip_x0;
                    for &x in &self.xs {
                        if cur_inside {
                            if x > span_start {
                                row_touched = true;
                                add_span(&mut row_cov, span_start, x, 0.25);
                            }
                        } else {
                            span_start = x;
                        }
                        cur_inside = !cur_inside;
                    }
                    if cur_inside && clip_x1 > span_start {
                        row_touched = true;
                        add_span(&mut row_cov, span_start, clip_x1, 0.25);
                    }
                }
            }

            if row_touched {
                let base = ly * side;
                let dst_row = &mut self.scratch[base..base + side];
                for lx in 0..side {
                    let v = (row_cov[lx] * 255.0).round().clamp(0.0, 255.0) as u8;
                    if v != 0 {
                        dst_row[lx] = v;
                        any_nonzero = true;
                    }
                    if v != 255 {
                        all_solid = false;
                    }
                }
            } else {
                all_solid = false;
            }
        }

        if !any_nonzero {
            return TileCoverage::Empty;
        }
        if all_solid && (selection.is_none() || sel_uniform == Some(255)) {
            return TileCoverage::Solid;
        }
        if let Some(sel) = selection {
            if !sel.apply_to_tile(tile_rect, &mut self.scratch) {
                return TileCoverage::Empty;
            }
        }
        TileCoverage::Partial
    }
}

fn fill_clipped_rows(
    scratch: &mut [u8],
    y0: usize,
    y1: usize,
    clip_x0: f32,
    clip_x1: f32,
    coverage: f32,
) {
    let side = TILE_SIDE as usize;
    let mut row_cov = [0.0f32; TILE_SIDE as usize];
    add_span(&mut row_cov, clip_x0, clip_x1, coverage);
    let mut row_bytes = [0u8; TILE_SIDE as usize];
    for lx in 0..side {
        row_bytes[lx] = (row_cov[lx] * 255.0).round().clamp(0.0, 255.0) as u8;
    }
    for ly in y0..y1 {
        let base = ly * side;
        scratch[base..base + side].copy_from_slice(&row_bytes);
    }
}

impl Default for WillowRasterizer {
    fn default() -> Self {
        Self::new()
    }
}

/// Active Willow polygon fill/erase stroke.
pub struct WillowStroke<T: Clone> {
    pub layer: Uuid,
    pub revision: u64,
    pub selection_id: Option<u64>,
    pub mode: WillowMode,
    pub on_mask: bool,
    color: InkColor,
    opacity: f32,
    alpha_locked: bool,
    paint_flags: u32,
    limits: RectF,
    anchor: PointF,
    corner_radius: f32,
    min_step: f32,
    outline: Vec<PathOp>,
    flat_edges: Vec<FlatEdge>,
    row_buckets: Vec<Vec<u32>>,
    bucket_min_row: i32,
    bucket_max_row: i32,
    last_flat: PointF,
    flat_vertex_count: usize,
    previous: Option<PointF>,
    tip: PointF,
    pending: HashSet<TileKey>,
    solid_tiles: HashSet<TileKey>,
    solid_mask: Option<T>,
    pub tiles: HashMap<TileKey, T>,
    pub display_tiles: HashMap<TileKey, T>,
    rasterizer: WillowRasterizer,
}

impl<T: Clone> WillowStroke<T> {
    #[allow(clippy::too_many_arguments)]
    pub fn new(
        layer: Uuid,
        revision: u64,
        selection_id: Option<u64>,
        on_mask: bool,
        layer_alpha_lock: bool,
        doc_bounds: RectF,
        selection_bounds: Option<RectF>,
        start: PointF,
        zoom: f32,
        color: InkColor,
        opacity: f32,
        mode: WillowMode,
        pigment: bool,
    ) -> Self {
        let alpha_locked = on_mask || layer_alpha_lock;
        let paint_flags = PaintGpu::flags(
            alpha_locked,
            mode == WillowMode::Erase && !on_mask,
            pigment && !on_mask && mode != WillowMode::Erase,
        );
        let limits = match selection_bounds {
            Some(sb) => doc_bounds.intersection(sb),
            None => doc_bounds,
        };
        let resolved_color = if on_mask {
            if mode == WillowMode::Erase {
                InkColor::BLACK
            } else {
                color.grayscale()
            }
        } else {
            color
        };
        let (bucket_min_row, bucket_max_row, row_buckets) = if limits.is_empty() {
            (0, -1, Vec::new())
        } else {
            let min_r = (limits.min_y().floor() as i32).div_euclid(TILE_SIDE);
            let max_r = ((limits.max_y().ceil() as i32) - 1).div_euclid(TILE_SIDE);
            let count = (max_r - min_r + 1).max(0) as usize;
            (min_r, max_r, vec![Vec::new(); count])
        };
        Self {
            layer,
            revision,
            selection_id,
            mode,
            on_mask,
            color: resolved_color,
            opacity: clamp_f32(opacity, 0.0, 1.0),
            alpha_locked,
            paint_flags,
            limits,
            anchor: start,
            corner_radius: (0.45 / zoom.max(0.01)).min(0.7),
            min_step: (0.12 / zoom.max(1.0)).clamp(0.01, 0.12),
            outline: vec![PathOp::MoveTo(start)],
            flat_edges: Vec::with_capacity(256),
            row_buckets,
            bucket_min_row,
            bucket_max_row,
            last_flat: start,
            flat_vertex_count: 1,
            previous: None,
            tip: start,
            pending: HashSet::new(),
            solid_tiles: HashSet::new(),
            solid_mask: None,
            tiles: HashMap::new(),
            display_tiles: HashMap::new(),
            rasterizer: WillowRasterizer::new(),
        }
    }

    pub fn is_current(
        &self,
        editing_mask: bool,
        active: Uuid,
        revision: u64,
        selection_id: Option<u64>,
    ) -> bool {
        editing_mask == self.on_mask
            && active == self.layer
            && revision == self.revision
            && selection_id == self.selection_id
    }

    fn insert_flat_edge(&mut self, edge: FlatEdge) {
        let idx = self.flat_edges.len() as u32;
        self.flat_edges.push(edge);
        if self.row_buckets.is_empty() {
            return;
        }
        if edge.y_max <= self.limits.min_y() || edge.y_min >= self.limits.max_y() {
            return;
        }
        let r0 = (edge.y_min.floor() as i32)
            .div_euclid(TILE_SIDE)
            .clamp(self.bucket_min_row, self.bucket_max_row);
        let r1 = ((edge.y_max.ceil() as i32) - 1)
            .div_euclid(TILE_SIDE)
            .clamp(self.bucket_min_row, self.bucket_max_row);
        for r in r0..=r1 {
            self.row_buckets[(r - self.bucket_min_row) as usize].push(idx);
        }
    }

    #[inline]
    fn push_flat_point(&mut self, pt: PointF) {
        if pt != self.last_flat {
            if let Some(edge) = FlatEdge::from_points(self.last_flat, pt) {
                self.insert_flat_edge(edge);
            }
            self.last_flat = pt;
            self.flat_vertex_count += 1;
        }
    }

    fn push_quad_flat(&mut self, control: PointF, end: PointF, steps: usize) {
        let start = self.last_flat;
        for step in 1..=steps {
            let t = (step as f32) / (steps as f32);
            let inv = 1.0 - t;
            let pt = PointF::new(
                inv * inv * start.x + 2.0 * inv * t * control.x + t * t * end.x,
                inv * inv * start.y + 2.0 * inv * t * control.y + t * t * end.y,
            );
            self.push_flat_point(pt);
        }
    }

    pub fn append(&mut self, point: PointF) {
        let length = self.tip.distance(point);
        if length <= self.min_step {
            return;
        }
        if let Some(previous) = self.previous {
            let incoming = previous.distance(self.tip);
            if incoming > 0.00001 {
                let dx = (point.x - self.tip.x) / length;
                let dy = (point.y - self.tip.y) / length;
                let ix = (self.tip.x - previous.x) / incoming;
                let iy = (self.tip.y - previous.y) / incoming;
                if ix * dx + iy * dy > 0.65 {
                    let r = self.corner_radius.min(length.min(incoming) * 0.3);
                    if r > 0.15 {
                        let p_in = PointF::new(self.tip.x - ix * r, self.tip.y - iy * r);
                        let p_out = PointF::new(self.tip.x + dx * r, self.tip.y + dy * r);
                        self.outline.push(PathOp::LineTo(p_in));
                        self.outline.push(PathOp::QuadTo {
                            control: self.tip,
                            end: p_out,
                        });
                        self.push_flat_point(p_in);
                        let steps = if r <= 0.35 { 2 } else { 4 };
                        self.push_quad_flat(self.tip, p_out, steps);
                    } else {
                        self.outline.push(PathOp::LineTo(self.tip));
                        self.push_flat_point(self.tip);
                    }
                } else {
                    self.outline.push(PathOp::LineTo(self.tip));
                    self.push_flat_point(self.tip);
                }
            } else {
                self.outline.push(PathOp::LineTo(self.tip));
                self.push_flat_point(self.tip);
            }
            self.mark_changed_triangle(self.tip, point);
        }
        self.previous = Some(self.tip);
        self.tip = point;
    }

    fn mark_changed_triangle(&mut self, a: PointF, b: PointF) {
        let halo = 2.0f32;
        let vertices = [self.anchor, a, b];
        let min_x = self.anchor.x.min(a.x).min(b.x);
        let max_x = self.anchor.x.max(a.x).max(b.x);
        let min_y = self.anchor.y.min(a.y).min(b.y);
        let max_y = self.anchor.y.max(a.y).max(b.y);
        let span = RectF::from_edges(min_x, min_y, max_x, max_y)
            .inset(-halo, -halo)
            .integral()
            .intersection(self.limits);
        if span.is_empty() {
            return;
        }
        let r0 = (span.min_y() as i32).div_euclid(TILE_SIDE);
        let r1 = ((span.max_y().ceil() as i32) - 1).div_euclid(TILE_SIDE);
        for row in r0..=r1 {
            let y = (row * TILE_SIDE) as f32;
            let low = y - halo;
            let high = y + (TILE_SIDE as f32) + halo;
            let mut left = f32::INFINITY;
            let mut right = f32::NEG_INFINITY;
            for i in 0..3 {
                let p = vertices[i];
                let q = vertices[(i + 1) % 3];
                if p.y >= low && p.y <= high {
                    left = left.min(p.x);
                    right = right.max(p.x);
                }
                for edge in [low, high] {
                    if p.y.min(q.y) < edge && edge < p.y.max(q.y) {
                        let x = p.x + (q.x - p.x) * ((edge - p.y) / (q.y - p.y));
                        left = left.min(x);
                        right = right.max(x);
                    }
                }
            }
            if left > right {
                continue;
            }
            let strip = RectF::new(
                left - halo,
                y,
                right - left + 2.0 * halo,
                TILE_SIDE as f32,
            );
            for k in tile_keys_in_rect(strip, self.limits) {
                self.pending.insert(k);
            }
        }
    }

    pub fn take_pending(&mut self, viewport: Option<RectF>) -> Vec<TileKey> {
        let updating: Vec<TileKey> = match viewport {
            Some(view) => self
                .pending
                .iter()
                .copied()
                .filter(|k| view.intersects(k.rect()))
                .collect(),
            None => self.pending.iter().copied().collect(),
        };
        for k in &updating {
            self.pending.remove(k);
        }
        updating
    }

    fn ensure_solid_mask<G: GpuBackend<Texture = T>>(
        &mut self,
        gpu: &G,
        batch: &mut G::Batch,
    ) -> InkResult<T> {
        if let Some(ref tex) = self.solid_mask {
            return Ok(tex.clone());
        }
        let tex = gpu.alloc_texture(
            TILE_SIDE as u32,
            TILE_SIDE as u32,
            GpuFormat::R8Unorm,
            false,
        )?;
        gpu.fill_tex(batch, &tex, [1.0, 0.0, 0.0, 0.0]);
        self.solid_mask = Some(tex.clone());
        Ok(tex)
    }

    pub(crate) fn render_tile_status<G: GpuBackend<Texture = T>>(
        &mut self,
        key: TileKey,
        original: Option<&T>,
        selection: Option<&PixelMask<T>>,
        gpu: &G,
        batch: &mut G::Batch,
    ) -> InkResult<WillowTileUpdate<T>> {
        if original.is_none() && (self.mode != WillowMode::Fill || self.alpha_locked) {
            self.tiles.remove(&key);
            self.display_tiles.remove(&key);
            self.solid_tiles.remove(&key);
            return Ok(WillowTileUpdate::Empty);
        }

        let total_verts = self.flat_vertex_count + usize::from(self.tip != self.last_flat);
        if total_verts < 3 {
            self.tiles.remove(&key);
            self.display_tiles.remove(&key);
            self.solid_tiles.remove(&key);
            return Ok(WillowTileUpdate::Empty);
        }

        let closing_a = if self.tip != self.last_flat {
            FlatEdge::from_points(self.last_flat, self.tip)
        } else {
            None
        };
        let closing_b = FlatEdge::from_points(self.tip, self.anchor);

        let bucket_slice: &[u32] =
            if !self.row_buckets.is_empty() && key.y >= self.bucket_min_row && key.y <= self.bucket_max_row {
                &self.row_buckets[(key.y - self.bucket_min_row) as usize]
            } else {
                &[]
            };
        let flat_edges = &self.flat_edges;
        let edge_iter = bucket_slice
            .iter()
            .map(|&idx| flat_edges[idx as usize])
            .chain(closing_a)
            .chain(closing_b);

        let coverage = self
            .rasterizer
            .rasterize_edges_classified(edge_iter, key, self.limits, selection);

        match coverage {
            TileCoverage::Empty => {
                self.tiles.remove(&key);
                self.display_tiles.remove(&key);
                self.solid_tiles.remove(&key);
                Ok(WillowTileUpdate::Empty)
            }
            TileCoverage::Solid => {
                if self.solid_tiles.contains(&key) {
                    if let Some(existing) = self.tiles.get(&key) {
                        return Ok(WillowTileUpdate::Unchanged(existing.clone()));
                    }
                }
                let mask_tex = self.ensure_solid_mask(gpu, batch)?;
                let result = match self.tiles.get(&key) {
                    Some(existing) => existing.clone(),
                    None => gpu.alloc_tile()?,
                };
                let empty = gpu.empty_tile();
                let orig = original.unwrap_or(&empty);
                let ink = [self.color.r, self.color.g, self.color.b, self.opacity];
                gpu.dispatch_paint_willow(batch, &result, orig, &mask_tex, ink, self.paint_flags);
                self.tiles.insert(key, result.clone());
                self.solid_tiles.insert(key);
                Ok(WillowTileUpdate::Updated(result))
            }
            TileCoverage::Partial => {
                self.solid_tiles.remove(&key);
                let mask_tex = gpu.alloc_texture(
                    TILE_SIDE as u32,
                    TILE_SIDE as u32,
                    GpuFormat::R8Unorm,
                    false,
                )?;
                gpu.upload_r8_in_batch(
                    batch,
                    &mask_tex,
                    TILE_SIDE as u32,
                    TILE_SIDE as u32,
                    &self.rasterizer.scratch,
                    TILE_SIDE as usize,
                )?;
                let result = match self.tiles.get(&key) {
                    Some(existing) => existing.clone(),
                    None => gpu.alloc_tile()?,
                };
                let empty = gpu.empty_tile();
                let orig = original.unwrap_or(&empty);
                let ink = [self.color.r, self.color.g, self.color.b, self.opacity];
                gpu.dispatch_paint_willow(batch, &result, orig, &mask_tex, ink, self.paint_flags);
                self.tiles.insert(key, result.clone());
                Ok(WillowTileUpdate::Updated(result))
            }
        }
    }

    pub fn render_tile<G: GpuBackend<Texture = T>>(
        &mut self,
        key: TileKey,
        original: Option<&T>,
        selection: Option<&PixelMask<T>>,
        gpu: &G,
        batch: &mut G::Batch,
    ) -> InkResult<Option<T>> {
        match self.render_tile_status(key, original, selection, gpu, batch)? {
            WillowTileUpdate::Empty => Ok(None),
            WillowTileUpdate::Unchanged(t) | WillowTileUpdate::Updated(t) => Ok(Some(t)),
        }
    }

    pub fn outline_points(&self) -> Vec<PointF> {
        let mut pts = Vec::with_capacity(self.outline.len() + 2);
        for &op in &self.outline {
            match op {
                PathOp::MoveTo(p) | PathOp::LineTo(p) => pts.push(p),
                PathOp::QuadTo { end, .. } => pts.push(end),
            }
        }
        pts.push(self.tip);
        pts
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::software_gpu::SoftwareGpu;

    fn reference_rasterize_tile<T: Clone>(
        ops: &[PathOp],
        anchor: PointF,
        tip: PointF,
        key: TileKey,
        limits: RectF,
        selection: Option<&PixelMask<T>>,
    ) -> Option<Vec<u8>> {
        let tile_rect = key.rect();
        let clipped = tile_rect.intersection(limits);
        if clipped.is_empty() {
            return None;
        }
        let mut poly = Vec::<PointF>::with_capacity(ops.len() + 8);
        let mut cur = anchor;
        for &op in ops {
            match op {
                PathOp::MoveTo(p) => {
                    cur = p;
                    poly.push(p);
                }
                PathOp::LineTo(p) => {
                    if p != cur {
                        poly.push(p);
                        cur = p;
                    }
                }
                PathOp::QuadTo { control, end } => {
                    const STEPS: usize = 4;
                    for step in 1..=STEPS {
                        let t = (step as f32) / (STEPS as f32);
                        let inv = 1.0 - t;
                        poly.push(PointF::new(
                            inv * inv * cur.x + 2.0 * inv * t * control.x + t * t * end.x,
                            inv * inv * cur.y + 2.0 * inv * t * control.y + t * t * end.y,
                        ));
                    }
                    cur = end;
                }
            }
        }
        if tip != cur {
            poly.push(tip);
        }
        if poly.len() < 3 {
            return None;
        }
        let mut out = vec![0u8; (TILE_SIDE * TILE_SIDE) as usize];
        let tx0 = tile_rect.x;
        let ty0 = tile_rect.y;
        let clip_x0 = (clipped.min_x() - tx0).clamp(0.0, TILE_SIDE as f32);
        let clip_x1 = (clipped.max_x() - tx0).clamp(0.0, TILE_SIDE as f32);
        let clip_y0 = ((clipped.min_y() - ty0).floor() as i32).clamp(0, TILE_SIDE);
        let clip_y1 = ((clipped.max_y() - ty0).ceil() as i32).clamp(0, TILE_SIDE);
        if clip_y1 <= clip_y0 || clip_x1 <= clip_x0 {
            return None;
        }
        let mut xs = Vec::<f32>::new();
        let side = TILE_SIDE as usize;
        let mut any_nonzero = false;
        for ly in clip_y0..clip_y1 {
            let mut row_cov = [0.0f32; TILE_SIDE as usize];
            let mut row_touched = false;
            for &sub in &SUBS {
                let scan_y = ty0 + (ly as f32) + sub;
                xs.clear();
                let mut a = *poly.last().unwrap();
                for &b in &poly {
                    if (a.y > scan_y) != (b.y > scan_y) {
                        let ix = a.x + (scan_y - a.y) * (b.x - a.x) / (b.y - a.y);
                        xs.push(ix - tx0);
                    }
                    a = b;
                }
                if xs.len() < 2 {
                    continue;
                }
                xs.sort_by(|u, v| u.total_cmp(v));
                let mut k = 0;
                while k + 1 < xs.len() {
                    let lo = xs[k].clamp(clip_x0, clip_x1);
                    let hi = xs[k + 1].clamp(clip_x0, clip_x1);
                    if hi > lo {
                        row_touched = true;
                        let ix0 = (lo.floor() as i32).clamp(0, TILE_SIDE - 1);
                        let ix1 = (hi.ceil() as i32).clamp(0, TILE_SIDE);
                        for lx in ix0..ix1 {
                            let cov = (hi.min((lx + 1) as f32) - lo.max(lx as f32)).max(0.0);
                            row_cov[lx as usize] += cov * 0.25;
                        }
                    }
                    k += 2;
                }
            }
            if row_touched {
                let base = (ly as usize) * side;
                for lx in 0..side {
                    let v = (row_cov[lx] * 255.0).round().clamp(0.0, 255.0) as u8;
                    if v != 0 {
                        out[base + lx] = v;
                        any_nonzero = true;
                    }
                }
            }
        }
        if !any_nonzero {
            return None;
        }
        if let Some(sel) = selection {
            let sel_bytes = sel.bytes_in(tile_rect);
            let mut still_nonzero = false;
            for i in 0..out.len() {
                let v = ((out[i] as u32 * sel_bytes[i] as u32 + 127) / 255) as u8;
                out[i] = v;
                if v != 0 {
                    still_nonzero = true;
                }
            }
            if !still_nonzero {
                return None;
            }
        }
        Some(out)
    }

    fn assert_rasterizer_matches<T: Clone>(
        label: &str,
        ops: &[PathOp],
        anchor: PointF,
        tip: PointF,
        limits: RectF,
        selection: Option<&PixelMask<T>>,
        tiles_x: i32,
        tiles_y: i32,
    ) {
        let mut fast = WillowRasterizer::new();
        for ty in 0..tiles_y {
            for tx in 0..tiles_x {
                let key = TileKey::new(tx, ty);
                let ref_res = reference_rasterize_tile(ops, anchor, tip, key, limits, selection);
                let fast_res = fast.rasterize_tile(ops, anchor, tip, key, limits, selection);
                match (ref_res, fast_res) {
                    (None, None) => {}
                    (Some(r), Some(f)) => {
                        let max_diff = r
                            .iter()
                            .zip(f.iter())
                            .map(|(&a, &b)| (a as i32 - b as i32).abs())
                            .max()
                            .unwrap_or(0);
                        assert!(
                            max_diff <= 1,
                            "{label}: tile ({tx},{ty}) mismatch max_diff={max_diff}"
                        );
                    }
                    (r, f) => panic!(
                        "{label}: tile ({tx},{ty}) presence mismatch ref={} fast={}",
                        r.is_some(),
                        f.is_some()
                    ),
                }
            }
        }
    }

    #[test]
    fn fast_rasterizer_matches_reference_across_tricky_geometries_and_selections() {
        let gpu = SoftwareGpu::new();

        // 1. Out-of-bounds polygon producing full-height left parity, partial left parity,
        //    right-of-tile culling, solid interior tiles, and clipped partial-doc edge (700x500).
        let limits = RectF::new(0.0, 0.0, 700.0, 500.0);
        let anchor = PointF::new(-120.0, -40.0);
        let tip = PointF::new(-80.0, 460.0);
        let ops = vec![
            PathOp::MoveTo(anchor),
            PathOp::LineTo(PointF::new(820.0, -40.0)),
            PathOp::LineTo(PointF::new(820.0, 560.0)),
            PathOp::LineTo(PointF::new(400.0, 560.0)),
            PathOp::LineTo(PointF::new(400.0, 140.0)),
            PathOp::LineTo(PointF::new(120.0, 140.0)),
            PathOp::LineTo(PointF::new(120.0, 380.0)),
            PathOp::LineTo(PointF::new(-20.0, 380.0)),
        ];
        assert_rasterizer_matches::<crate::software_gpu::SoftTex>(
            "oob_clipped",
            &ops,
            anchor,
            tip,
            limits,
            None,
            3,
            2,
        );

        // 2. Partial cropped selection, uniform 128 selection, and inverted selection
        let mut sel_crop = vec![0u8; 700 * 500];
        for y in 100..420 {
            for x in 180..620 {
                sel_crop[y * 700 + x] = ((x + y) % 256) as u8;
            }
        }
        let mask_crop = PixelMask::new(&sel_crop, 700, 500, gpu.as_ref(), None, 0).unwrap();
        assert_rasterizer_matches(
            "cropped_sel",
            &ops,
            anchor,
            tip,
            limits.intersection(mask_crop.bounds),
            Some(&mask_crop),
            3,
            2,
        );

        let mask_inv = mask_crop.inverted(gpu.as_ref()).unwrap();
        assert_rasterizer_matches(
            "inverted_sel",
            &ops,
            anchor,
            tip,
            limits.intersection(mask_inv.bounds),
            Some(&mask_inv),
            3,
            2,
        );

        let sel_half = vec![128u8; 700 * 500];
        let mask_half = PixelMask::new(&sel_half, 700, 500, gpu.as_ref(), None, 0).unwrap();
        assert_rasterizer_matches(
            "uniform_128_sel",
            &ops,
            anchor,
            tip,
            limits,
            Some(&mask_half),
            3,
            2,
        );

        // 3. Self-intersecting star + quadratic corners + subpixel 0.4px seam strip
        let star_anchor = PointF::new(512.0, 40.0);
        let mut star_ops = vec![PathOp::MoveTo(star_anchor)];
        let n = 11usize;
        for i in 1..n {
            let angle = (i as f32) * std::f32::consts::TAU * 4.0 / (n as f32) - std::f32::consts::FRAC_PI_2;
            let r = if i % 2 == 0 { 440.0 } else { 310.0 };
            let p = PointF::new(512.0 + r * angle.cos(), 512.0 + r * angle.sin());
            star_ops.push(PathOp::LineTo(p));
        }
        let star_tip = PointF::new(400.0, 620.0);
        assert_rasterizer_matches::<crate::software_gpu::SoftTex>(
            "self_intersecting_star",
            &star_ops,
            star_anchor,
            star_tip,
            RectF::new(0.0, 0.0, 1024.0, 1024.0),
            None,
            4,
            4,
        );
    }

    #[test]
    fn willow_stroke_solid_partial_empty_transitions_stay_exact() {
        let gpu = SoftwareGpu::new();
        let doc_bounds = RectF::new(0.0, 0.0, 1024.0, 1024.0);
        let mut stroke = WillowStroke::new(
            Uuid::new_v4(),
            1,
            None,
            false,
            false,
            doc_bounds,
            None,
            PointF::new(10.0, 10.0),
            1.0,
            InkColor::new(0.2, 0.7, 0.4),
            1.0,
            WillowMode::Fill,
            false,
        );

        // Build a large rectangle covering interior tile (1, 1) completely (256..512 x 256..512).
        stroke.append(PointF::new(900.0, 10.0));
        stroke.append(PointF::new(900.0, 900.0));
        stroke.append(PointF::new(10.0, 900.0));

        let mut batch = gpu.begin_batch().unwrap();
        let interior = TileKey::new(1, 1);
        let first = stroke
            .render_tile_status(interior, None, None, gpu.as_ref(), &mut batch)
            .unwrap();
        assert!(matches!(first, WillowTileUpdate::Updated(_)));
        assert!(stroke.solid_tiles.contains(&interior));

        // Re-rendering an unchanged interior solid tile skips redundant GPU work.
        let second = stroke
            .render_tile_status(interior, None, None, gpu.as_ref(), &mut batch)
            .unwrap();
        assert!(matches!(second, WillowTileUpdate::Unchanged(_)));

        // Cut a hole across tile (1, 1) via even-odd self-overlap -> transitions Solid -> Partial.
        stroke.append(PointF::new(300.0, 300.0));
        stroke.append(PointF::new(450.0, 300.0));
        stroke.append(PointF::new(450.0, 450.0));
        stroke.append(PointF::new(300.0, 450.0));
        let partial = stroke
            .render_tile_status(interior, None, None, gpu.as_ref(), &mut batch)
            .unwrap();
        assert!(matches!(partial, WillowTileUpdate::Updated(_)));
        assert!(!stroke.solid_tiles.contains(&interior));
    }
}
