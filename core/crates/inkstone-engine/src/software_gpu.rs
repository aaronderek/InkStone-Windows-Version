//! Lightweight CPU software implementation of `GpuBackend` for fast headless unit tests
//! (independent of D3D12 hardware / SwapChain).

use std::ffi::c_void;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::Arc;
use parking_lot::Mutex;

use crate::error::InkResult;
use crate::gpu_backend::{GpuBackend, GpuFormat, PresentFrameDesc};
use crate::types::{clamp_f32, Dab, PaintGpu, RectF, RegionGpu, TileKey, WarpGpu, TILE_SIDE};

static NEXT_TEX_ID: AtomicU64 = AtomicU64::new(1);

#[derive(Clone)]
pub struct SoftTex {
    id: u64,
    width: u32,
    height: u32,
    format: GpuFormat,
    data: Arc<Mutex<Vec<f32>>>,
}

impl SoftTex {
    fn new(width: u32, height: u32, format: GpuFormat) -> Self {
        let channels = match format {
            GpuFormat::R8Unorm | GpuFormat::R16Float | GpuFormat::R32Float => 1,
            GpuFormat::Rg32Float => 2,
            _ => 4,
        };
        Self {
            id: NEXT_TEX_ID.fetch_add(1, Ordering::Relaxed),
            width,
            height,
            format,
            data: Arc::new(Mutex::new(vec![0.0; (width as usize) * (height as usize) * channels])),
        }
    }

    fn read_rgba(&self, x: u32, y: u32) -> [f32; 4] {
        let d = self.data.lock();
        let idx = ((y as usize) * (self.width as usize) + (x as usize)) * 4;
        [d[idx], d[idx + 1], d[idx + 2], d[idx + 3]]
    }

    fn write_rgba(&self, x: u32, y: u32, v: [f32; 4]) {
        let mut d = self.data.lock();
        let idx = ((y as usize) * (self.width as usize) + (x as usize)) * 4;
        d[idx] = v[0];
        d[idx + 1] = v[1];
        d[idx + 2] = v[2];
        d[idx + 3] = v[3];
    }

    fn read_r(&self, x: u32, y: u32) -> f32 {
        let d = self.data.lock();
        let stride = match self.format {
            GpuFormat::R8Unorm | GpuFormat::R16Float | GpuFormat::R32Float => 1,
            GpuFormat::Rg32Float => 2,
            _ => 4,
        };
        let idx = ((y as usize) * (self.width as usize) + (x as usize)) * stride;
        d[idx]
    }

    fn write_r(&self, x: u32, y: u32, v: f32) {
        let mut d = self.data.lock();
        let idx = (y as usize) * (self.width as usize) + (x as usize);
        d[idx] = v;
    }
}

fn sel_cov(mask: &SoftTex, mapping: [i32; 4], px: i32, py: i32) -> f32 {
    if mapping[3] == 0 {
        return (mapping[2] as f32) / 255.0;
    }
    let lx = px - mapping[0];
    let ly = py - mapping[1];
    if lx < 0 || ly < 0 || lx >= mask.width as i32 || ly >= mask.height as i32 {
        return (mapping[2] as f32) / 255.0;
    }
    mask.read_r(lx as u32, ly as u32)
}

fn liquify_cubic(q: [f32; 2], read: impl Fn(i32, i32) -> [f32; 4]) -> [f32; 4] {
    let base = q.map(|v| v.floor() as i32);
    let weights = |t: f32| {
        let t2 = t * t;
        let t3 = t2 * t;
        [-0.5 * t + t2 - 0.5 * t3, 1.0 - 2.5 * t2 + 1.5 * t3,
         0.5 * t + 2.0 * t2 - 1.5 * t3, -0.5 * t2 + 0.5 * t3]
    };
    let wx = weights(q[0] - base[0] as f32);
    let wy = weights(q[1] - base[1] as f32);
    let mut result = [0.0; 4];
    let mut low = [1.0_f32; 4];
    let mut high = [0.0_f32; 4];
    for (y, wy) in wy.into_iter().enumerate() {
        let mut row = [0.0; 4];
        for (x, wx) in wx.into_iter().enumerate() {
            let color = read(base[0] + x as i32 - 1, base[1] + y as i32 - 1);
            for i in 0..4 {
                row[i] += wx * color[i];
                if (1..=2).contains(&x) && (1..=2).contains(&y) {
                    low[i] = low[i].min(color[i]);
                    high[i] = high[i].max(color[i]);
                }
            }
        }
        for i in 0..4 {
            result[i] += wy * row[i];
        }
    }
    let alpha = result[3].clamp(low[3], high[3]);
    [
        result[0].clamp(low[0], high[0]).clamp(0.0, alpha),
        result[1].clamp(low[1], high[1]).clamp(0.0, alpha),
        result[2].clamp(low[2], high[2]).clamp(0.0, alpha),
        alpha,
    ]
}

#[inline]
fn lerp_f32(a: f32, b: f32, t: f32) -> f32 {
    a + (b - a) * t
}

#[inline]
fn smoothstep_cpu(e0: f32, e1: f32, x: f32) -> f32 {
    let denom = e1 - e0;
    let t = if denom.abs() < 1e-12 {
        if x >= e1 { 1.0 } else { 0.0 }
    } else {
        clamp_f32((x - e0) / denom, 0.0, 1.0)
    };
    t * t * (3.0 - 2.0 * t)
}

#[inline]
fn hash2_cpu(px: u32, py: u32) -> u32 {
    let mut h = px.wrapping_mul(1597334677u32) ^ py.wrapping_mul(3812015801u32);
    h ^= h >> 16;
    h = h.wrapping_mul(0x7feb352du32);
    h ^= h >> 15;
    h
}

#[inline]
fn noise_cpu(px: u32, py: u32) -> f32 {
    ((hash2_cpu(px, py) & 65535u32) as f32) / 65535.0
}

fn paper_tooth_cpu(px: f32, py: f32, grain_scale: f32) -> f32 {
    let paper_x = (px * 0.94 + py * 0.34) * (0.55 * grain_scale);
    let paper_y = (px * -0.34 + py * 0.94) * (0.55 * grain_scale);
    let fx = paper_x.floor();
    let fy = paper_y.floor();
    let cx = (fx as i32) as u32;
    let cy = (fy as i32) as u32;
    let uvx = smoothstep_cpu(0.0, 1.0, paper_x - fx);
    let uvy = smoothstep_cpu(0.0, 1.0, paper_y - fy);
    let top = lerp_f32(noise_cpu(cx, cy), noise_cpu(cx.wrapping_add(1), cy), uvx);
    let bottom = lerp_f32(
        noise_cpu(cx, cy.wrapping_add(1)),
        noise_cpu(cx.wrapping_add(1), cy.wrapping_add(1)),
        uvx,
    );
    lerp_f32(top, bottom, uvy)
}

fn grain_deposit_cpu(dab: &Dab, pixel_x: u32, pixel_y: u32, tooth: f32) -> f32 {
    let phase_x = dab.grain_phase & 65535u32;
    let phase_y = dab.grain_phase >> 16;
    let pressure = clamp_f32(dab.shape[3], 0.0, 1.0);
    let cutoff = lerp_f32(0.68, 0.12, pressure) + (0.5 - tooth) * 0.43;
    let particles = smoothstep_cpu(
        cutoff,
        cutoff + 0.34,
        noise_cpu(pixel_x.wrapping_add(phase_x), pixel_y.wrapping_add(phase_y)),
    );
    let contact = lerp_f32(
        0.24 + 0.42 * pressure,
        1.0,
        smoothstep_cpu(0.25, 0.75, tooth),
    );
    let packing = 0.66 * smoothstep_cpu(0.78, 1.0, pressure);
    lerp_f32(particles * contact, 1.0, packing)
}

fn bristle_noise_cpu(position: f32, seed: u32) -> f32 {
    let base = position.floor();
    let f = position - base;
    let cell = (base as i32) as u32;
    lerp_f32(
        noise_cpu(cell, seed),
        noise_cpu(cell.wrapping_add(1), seed),
        f * f * (3.0 - 2.0 * f),
    )
}

#[allow(clippy::too_many_arguments)]
fn bristle_tip_cpu(
    dab: &Dab,
    delta: [f32; 2],
    tip_axis: [f32; 2],
    uv: [f32; 2],
    n: f32,
    minor_radius: f32,
    hardness: f32,
) -> f32 {
    let r = dab.shape[2];
    let mut hull = lerp_f32(uv[0].abs().max(uv[1].abs()), n, 0.43);
    if hull > 1.11 + 0.6 / r {
        return 0.0;
    }
    let pressure = clamp_f32(dab.shape[3], 0.0, 1.0);
    let travel_axis = [dab.bristle_direction.cos(), dab.bristle_direction.sin()];
    let travel_normal = [-travel_axis[1], travel_axis[0]];
    let proj_x = (travel_normal[0] * tip_axis[0] + travel_normal[1] * tip_axis[1]) * r;
    let proj_y = (travel_axis[0] * tip_axis[0] + travel_axis[1] * tip_axis[1]) * minor_radius;
    let contact_width = proj_x.hypot(proj_y);
    let detail = smoothstep_cpu(2.0, 8.0, contact_width);
    let mut contact = 0.32 + 0.56 * pressure;
    if detail > 0.0 {
        let seed = dab.grain_phase;
        let along = dab.bristle_travel + (delta[0] * travel_axis[0] + delta[1] * travel_axis[1]) / r;
        let transverse = (delta[0] * travel_normal[0] + delta[1] * travel_normal[1]) / contact_width;
        let flex = (bristle_noise_cpu(along * 0.64, seed) - 0.5) * (0.27 - 0.10 * pressure);
        let slip = (bristle_noise_cpu(along * 0.48 + transverse * 2.7, seed ^ 0xa1113ba7u32) - 0.5)
            * (0.26 - 0.08 * pressure);
        let across = transverse + flex * (0.85 + 0.56 * transverse) + slip;
        let bundle = bristle_noise_cpu(across * 4.6, seed ^ 0x647071d5u32);
        let fibers = bristle_noise_cpu(across * 13.0, seed ^ 0x1edc6f41u32);
        let breaks = bristle_noise_cpu(along * 1.25 + across * 4.8, seed ^ 0xa511e9b3u32);
        let contact_height = 0.45 * bundle + 0.30 * fibers + 0.25 * breaks;
        let touching = smoothstep_cpu(0.50 - 0.24 * pressure, 0.75 - 0.18 * pressure, contact_height);
        let loaded = 0.035 + 0.19 * pressure * pressure;
        contact = lerp_f32(contact, lerp_f32(loaded, 1.0, touching), detail);
        hull += detail * (0.17 * (0.52 - bundle) + 0.09 * (0.55 - breaks));
    }
    let edge = 1.0 - smoothstep_cpu(hardness * (1.0 - 0.72 / r).max(0.0), 1.0 + 0.48 / r, hull);
    dab.dynamics[2] * edge * contact
}

fn rounded_triangle_distance_cpu(p: [f32; 2]) -> (f32, [f32; 2]) {
    const VERTICES: [[f32; 2]; 3] = [[-0.83, 0.55], [0.84, 0.39], [0.25, -0.71]];
    let mut dist_sq = 4.0f32;
    let mut inside = true;
    let mut nearest_delta = [0.0f32; 2];
    let mut nearest_edge_normal = [0.0f32, 1.0f32];
    for i in 0..3 {
        let offset = [p[0] - VERTICES[i][0], p[1] - VERTICES[i][1]];
        let next = VERTICES[(i + 1) % 3];
        let edge = [next[0] - VERTICES[i][0], next[1] - VERTICES[i][1]];
        let t = clamp_f32(
            (offset[0] * edge[0] + offset[1] * edge[1]) / (edge[0] * edge[0] + edge[1] * edge[1]),
            0.0,
            1.0,
        );
        let delta = [offset[0] - edge[0] * t, offset[1] - edge[1] * t];
        let sq = delta[0] * delta[0] + delta[1] * delta[1];
        if sq < dist_sq {
            dist_sq = sq;
            nearest_delta = delta;
            nearest_edge_normal = [-edge[1], edge[0]];
        }
        inside = inside && (edge[0] * offset[1] - edge[1] * offset[0] <= 0.0);
    }
    let dist = dist_sq.sqrt();
    let normal = if dist > 1e-5 {
        [nearest_delta[0] / dist, nearest_delta[1] / dist]
    } else {
        let len = nearest_edge_normal[0].hypot(nearest_edge_normal[1]).max(1e-6);
        [nearest_edge_normal[0] / len, nearest_edge_normal[1] / len]
    };
    ((if inside { -1.0 } else { 1.0 }) * dist - 0.11, normal)
}

fn tip_cpu(
    dab: &Dab,
    px: f32,
    py: f32,
    brush: u32,
    fallback_hardness: f32,
    grain_intensity: f32,
    tooth: f32,
) -> f32 {
    let r = dab.shape[2];
    let delta = [px - dab.shape[0], py - dab.shape[1]];
    let bound = r * 1.35 + 1.0;
    if delta[0].abs() > bound || delta[1].abs() > bound {
        return 0.0;
    }
    let a = dab.dynamics[0];
    let axis = [a.cos(), a.sin()];
    let local = [
        delta[0] * axis[0] + delta[1] * axis[1],
        delta[0] * -axis[1] + delta[1] * axis[0],
    ];
    let minor_radius = (r * dab.dynamics[1]).max(0.10 * r).max(0.46);
    let uv = [local[0] / r, local[1] / minor_radius];
    let n = uv[0].hypot(uv[1]);
    let edge = 1.0 - smoothstep_cpu((1.0 - 0.72 / r).max(0.0), 1.0 + 0.48 / r, n);
    let h = clamp_f32(if dab.dynamics[3] > 0.0 { dab.dynamics[3] } else { fallback_hardness }, 0.0, 1.0);
    let f = dab.dynamics[2];
    match brush {
        1 => {
            let qx = uv[0].abs() - 0.76;
            let qy = uv[1].abs() - 0.76;
            let dist = qx.max(0.0).hypot(qy.max(0.0)) + qx.max(qy).min(0.0) + 0.76;
            let flat_edge =
                1.0 - smoothstep_cpu(h * (1.0 - 0.72 / r).max(0.0), 1.0 + 0.48 / r, dist);
            flat_edge * f
        }
        2 => bristle_tip_cpu(dab, delta, axis, uv, n, minor_radius, h),
        3 => {
            let edge_limit = 1.0 + 0.48 / r;
            if n >= edge_limit {
                return 0.0;
            }
            let h_edge = 1.0 - smoothstep_cpu(h * (1.0 - 0.72 / r).max(0.0), edge_limit, n);
            let deposit = f * h_edge * (1.0 - 0.30 * clamp_f32(n * n, 0.0, 1.0));
            if grain_intensity <= 0.0 {
                return deposit;
            }
            let pix_x = px.max(0.0) as u32;
            let pix_y = py.max(0.0) as u32;
            deposit * lerp_f32(1.0, grain_deposit_cpu(dab, pix_x, pix_y, tooth), grain_intensity)
        }
        4 => {
            if uv[0].abs() > 0.95 + 0.62 / r || uv[1].abs() > 0.82 + 0.62 / minor_radius {
                return 0.0;
            }
            let (dist, normal) = rounded_triangle_distance_cpu(uv);
            let pixel = 0.62 * (normal[0] / r).hypot(normal[1] / minor_radius);
            f * (1.0 - smoothstep_cpu(-pixel - (1.0 - h) * 0.40, pixel, dist))
        }
        _ => {
            if h >= 0.99 {
                return edge * f;
            }
            let gauss = ((-4.3 * n * n).exp() - 0.01357).max(0.0) / 0.98643 * edge;
            let soft_edge =
                1.0 - smoothstep_cpu(h * (1.0 - 0.72 / r).max(0.0), 1.0 + 0.48 / r, n);
            lerp_f32(gauss, soft_edge, h) * f
        }
    }
}

fn dither_paint_cpu(color: [f32; 4], doc_x: i32, doc_y: i32, flags: u32) -> [f32; 4] {
    let bits = hash2_cpu(doc_x as u32, doc_y as u32);
    let locked = (flags & 1) != 0;
    let mut alpha = color[3];
    let mut rgb = [color[0], color[1], color[2]];
    if !locked && alpha > 0.0 && alpha < 1.0 {
        let offset = (((bits & 4095) as f32 + 0.5) / 4096.0 - 0.5) / 255.0;
        let quantized = (clamp_f32(alpha + offset, 0.0, 1.0) * 255.0 + 0.5).floor() / 255.0;
        let scale = quantized / alpha;
        rgb[0] *= scale;
        rgb[1] *= scale;
        rgb[2] *= scale;
        alpha = quantized;
    }
    if alpha > 0.0 {
        let color_offset = ((((bits >> 12) & 4095) as f32 + 0.5) / 4096.0 - 0.5) / 255.0;
        let lo = 1e-5;
        let hi = alpha - 1e-5;
        for c in &mut rgb {
            if *c > lo && *c < hi {
                *c = clamp_f32(*c + color_offset, 0.0, alpha);
            }
        }
    }
    [rgb[0], rgb[1], rgb[2], alpha]
}

fn apply_paint_cpu(old: [f32; 4], ink: [f32; 3], cov: f32, flags: u32) -> [f32; 4] {
    let locked = (flags & 1) != 0;
    if cov <= 0.0 || (locked && old[3] == 0.0) {
        return old;
    }
    if (flags & 2) != 0 {
        if locked {
            return old;
        }
        let k = 1.0 - cov;
        return [old[0] * k, old[1] * k, old[2] * k, old[3] * k];
    }
    if old[3] == 0.0 {
        return [ink[0] * cov, ink[1] * cov, ink[2] * cov, cov];
    }
    let alpha = if locked {
        old[3]
    } else {
        cov + old[3] * (1.0 - cov)
    };
    let frac = if locked { cov } else { cov / alpha };
    let under = [old[0] / old[3], old[1] / old[3], old[2] / old[3]];
    let c = [
        under[0] + (ink[0] - under[0]) * frac,
        under[1] + (ink[1] - under[1]) * frac,
        under[2] + (ink[2] - under[2]) * frac,
    ];
    [c[0] * alpha, c[1] * alpha, c[2] * alpha, alpha]
}

fn blend_channel(d: f32, s: f32, mode: u32) -> f32 {
    match mode {
        1 => d * s,
        2 => d + s - d * s,
        3 => {
            if d > 0.5 {
                1.0 - 2.0 * (1.0 - d) * (1.0 - s)
            } else {
                2.0 * d * s
            }
        }
        4 => {
            let g = if d > 0.25 {
                d.sqrt()
            } else {
                ((16.0 * d - 12.0) * d + 4.0) * d
            };
            if s > 0.5 {
                d + (2.0 * s - 1.0) * (g - d)
            } else {
                d - (1.0 - 2.0 * s) * d * (1.0 - d)
            }
        }
        5 => {
            if s > 0.5 {
                1.0 - 2.0 * (1.0 - d) * (1.0 - s)
            } else {
                2.0 * d * s
            }
        }
        6 => d.min(s),
        7 => d.max(s),
        8 => {
            if d == 0.0 {
                0.0
            } else {
                (d / (1.0 - s).max(0.00001)).min(1.0)
            }
        }
        9 => {
            if d == 1.0 {
                1.0
            } else {
                1.0 - ((1.0 - d) / s.max(0.00001)).min(1.0)
            }
        }
        10 => (d - s).abs(),
        11 => d + s - 2.0 * d * s,
        12 => (d + s).min(1.0),
        _ => s,
    }
}

pub struct SoftwareGpu {
    empty: SoftTex,
    empty_smudge: SoftTex,
    black: SoftTex,
    paper: SoftTex,
    full_mask: SoftTex,
}

impl SoftwareGpu {
    pub fn new() -> Arc<Self> {
        let empty = SoftTex::new(256, 256, GpuFormat::Rgba8Unorm);
        let empty_smudge = SoftTex::new(256, 256, GpuFormat::Rgba16Float);
        let black = SoftTex::new(256, 256, GpuFormat::Rgba8Unorm);
        let paper = SoftTex::new(256, 256, GpuFormat::Rgba8Unorm);
        let full_mask = SoftTex::new(1, 1, GpuFormat::R8Unorm);

        {
            let mut d = black.data.lock();
            for chunk in d.chunks_exact_mut(4) {
                chunk.copy_from_slice(&[0.0, 0.0, 0.0, 1.0]);
            }
        }
        {
            let mut d = paper.data.lock();
            for chunk in d.chunks_exact_mut(4) {
                chunk.copy_from_slice(&[1.0, 1.0, 1.0, 1.0]);
            }
        }
        full_mask.write_r(0, 0, 1.0);

        Arc::new(Self {
            empty,
            empty_smudge,
            black,
            paper,
            full_mask,
        })
    }
}

impl GpuBackend for SoftwareGpu {
    type Texture = SoftTex;
    type Batch = ();

    fn empty_tile(&self) -> Self::Texture {
        self.empty.clone()
    }
    fn empty_smudge_tile(&self) -> Self::Texture {
        self.empty_smudge.clone()
    }
    fn black_tile(&self) -> Self::Texture {
        self.black.clone()
    }
    fn paper_tile(&self) -> Self::Texture {
        self.paper.clone()
    }
    fn full_mask_tex(&self) -> Self::Texture {
        self.full_mask.clone()
    }

    fn alloc_texture(
        &self,
        width: u32,
        height: u32,
        format: GpuFormat,
        _render_target: bool,
    ) -> InkResult<Self::Texture> {
        Ok(SoftTex::new(width.max(1), height.max(1), format))
    }

    fn texture_id(&self, tex: &Self::Texture) -> u64 {
        tex.id
    }

    fn texture_dims(&self, tex: &Self::Texture) -> (u32, u32) {
        (tex.width, tex.height)
    }

    fn texture_allocated_bytes(&self, tex: &Self::Texture) -> usize {
        (tex.width as usize) * (tex.height as usize) * tex.format.bytes_per_pixel()
    }

    fn gpu_info_json(&self) -> String {
        r#"{"adapter":"SoftwareGpu (CPU Test Reference)","vram_bytes":0,"typed_uav_load":true}"#
            .to_string()
    }

    fn begin_batch(&self) -> InkResult<Self::Batch> {
        Ok(())
    }
    fn submit_batch(&self, _batch: Self::Batch) -> InkResult<()> {
        Ok(())
    }
    fn submit_and_wait(&self, _batch: Self::Batch) -> InkResult<()> {
        Ok(())
    }
    fn sync(&self) -> InkResult<()> {
        Ok(())
    }

    fn upload_rgba8(
        &self,
        tex: &Self::Texture,
        x: u32,
        y: u32,
        w: u32,
        h: u32,
        data: &[u8],
        row_bytes: usize,
    ) -> InkResult<()> {
        let mut dst = tex.data.lock();
        let tw = tex.width as usize;
        for row in 0..(h as usize) {
            for col in 0..(w as usize) {
                let s = row * row_bytes + col * 4;
                let d = ((y as usize + row) * tw + (x as usize + col)) * 4;
                dst[d] = data[s] as f32 / 255.0;
                dst[d + 1] = data[s + 1] as f32 / 255.0;
                dst[d + 2] = data[s + 2] as f32 / 255.0;
                dst[d + 3] = data[s + 3] as f32 / 255.0;
            }
        }
        Ok(())
    }

    fn upload_r8(
        &self,
        tex: &Self::Texture,
        x: u32,
        y: u32,
        w: u32,
        h: u32,
        data: &[u8],
        row_bytes: usize,
    ) -> InkResult<()> {
        let mut dst = tex.data.lock();
        let tw = tex.width as usize;
        for row in 0..(h as usize) {
            for col in 0..(w as usize) {
                dst[(y as usize + row) * tw + (x as usize + col)] =
                    data[row * row_bytes + col] as f32 / 255.0;
            }
        }
        Ok(())
    }

    fn upload_rgba32f(
        &self,
        tex: &Self::Texture,
        w: u32,
        h: u32,
        data: &[[f32; 4]],
    ) -> InkResult<()> {
        let mut dst = tex.data.lock();
        for (i, px) in data.iter().take((w * h) as usize).enumerate() {
            dst[i * 4..i * 4 + 4].copy_from_slice(px);
        }
        Ok(())
    }

    fn readback_rgba8(
        &self,
        tex: &Self::Texture,
        x: u32,
        y: u32,
        w: u32,
        h: u32,
        out: &mut [u8],
        out_row_bytes: usize,
    ) -> InkResult<()> {
        let src = tex.data.lock();
        let tw = tex.width as usize;
        for row in 0..(h as usize) {
            for col in 0..(w as usize) {
                let s = ((y as usize + row) * tw + (x as usize + col)) * 4;
                let d = row * out_row_bytes + col * 4;
                out[d] = (clamp_f32(src[s], 0.0, 1.0) * 255.0).round() as u8;
                out[d + 1] = (clamp_f32(src[s + 1], 0.0, 1.0) * 255.0).round() as u8;
                out[d + 2] = (clamp_f32(src[s + 2], 0.0, 1.0) * 255.0).round() as u8;
                out[d + 3] = (clamp_f32(src[s + 3], 0.0, 1.0) * 255.0).round() as u8;
            }
        }
        Ok(())
    }

    fn copy_texture(
        &self,
        _batch: &mut Self::Batch,
        src: &Self::Texture,
        dst: &Self::Texture,
        src_xy: (u32, u32),
        dst_xy: (u32, u32),
        size: (u32, u32),
    ) {
        if src.id == dst.id {
            return;
        }
        let s = src.data.lock().clone();
        let mut d = dst.data.lock();
        let ch = match dst.format {
            GpuFormat::R8Unorm | GpuFormat::R16Float | GpuFormat::R32Float => 1,
            GpuFormat::Rg32Float => 2,
            _ => 4,
        };
        let sw = src.width as usize;
        let dw = dst.width as usize;
        for row in 0..(size.1 as usize) {
            let so = ((src_xy.1 as usize + row) * sw + src_xy.0 as usize) * ch;
            let do_ = ((dst_xy.1 as usize + row) * dw + dst_xy.0 as usize) * ch;
            let len = (size.0 as usize) * ch;
            d[do_..do_ + len].copy_from_slice(&s[so..so + len]);
        }
    }

    fn fill_tex(&self, _batch: &mut Self::Batch, dst: &Self::Texture, color: [f32; 4]) {
        let mut d = dst.data.lock();
        match dst.format {
            GpuFormat::R8Unorm | GpuFormat::R16Float | GpuFormat::R32Float => {
                d.fill(color[0]);
            }
            GpuFormat::Rg32Float => {
                for chunk in d.chunks_exact_mut(2) {
                    chunk.copy_from_slice(&color[..2]);
                }
            }
            _ => {
                for chunk in d.chunks_exact_mut(4) {
                    chunk.copy_from_slice(&color);
                }
            }
        }
    }

    fn dispatch_paint(
        &self,
        _batch: &mut Self::Batch,
        dst: &Self::Texture,
        original: &Self::Texture,
        coverage: &Self::Texture,
        selection: &Self::Texture,
        mask_mapping: [i32; 4],
        region: &RegionGpu,
        params: &PaintGpu,
        dabs: &[Dab],
    ) {
        let brush = params.flags[0];
        let fallback_hardness = params.controls[2];
        let grain_intensity = clamp_f32(params.grain[0], 0.0, 1.0);
        let grain_scale = params.grain[1];
        for ty in 0..region.area[3] {
            for tx in 0..region.area[2] {
                let px = region.area[0] + tx;
                let py = region.area[1] + ty;
                let doc_x = region.origin[0] + px as i32;
                let doc_y = region.origin[1] + py as i32;
                let mask = if params.flags[2] != 0 {
                    sel_cov(selection, mask_mapping, doc_x, doc_y)
                } else {
                    1.0
                };
                if mask <= 0.0 {
                    continue;
                }
                let pxf = doc_x as f32 + 0.5;
                let pyf = doc_y as f32 + 0.5;
                let tooth = if brush == 3 && grain_intensity > 0.0 {
                    paper_tooth_cpu(pxf, pyf, grain_scale)
                } else {
                    0.0
                };
                let prev = coverage.read_r(px, py);
                let mut acc = prev;
                if (params.flags[3] & 8) != 0 {
                    for dab in dabs {
                        let dep = tip_cpu(dab, pxf, pyf, brush, fallback_hardness, grain_intensity, tooth);
                        acc += (clamp_f32(dab.shape[3], 0.0, 1.0) - acc).max(0.0) * dep;
                    }
                    if acc == prev {
                        continue;
                    }
                } else {
                    let mut left = 1.0f32;
                    for dab in dabs {
                        left *= 1.0 - tip_cpu(dab, pxf, pyf, brush, fallback_hardness, grain_intensity, tooth);
                    }
                    if left >= 1.0 {
                        continue;
                    }
                    acc = 1.0 - (1.0 - acc) * left;
                }
                coverage.write_r(px, py, acc);
                let a = clamp_f32(acc * params.controls[0] * mask, 0.0, 1.0);
                let old = original.read_rgba(px, py);
                let mut out = apply_paint_cpu(
                    old,
                    [params.color[0], params.color[1], params.color[2]],
                    a,
                    params.flags[3],
                );
                if fallback_hardness < 0.99 && a > 0.0 && (params.flags[3] & 3) != 3 {
                    out = dither_paint_cpu(out, doc_x, doc_y, params.flags[3]);
                }
                dst.write_rgba(px, py, out);
            }
        }
    }

    fn dispatch_paint_willow(
        &self,
        _batch: &mut Self::Batch,
        dst: &Self::Texture,
        original: &Self::Texture,
        mask: &Self::Texture,
        ink: [f32; 4],
        flags: u32,
    ) {
        for y in 0..dst.height {
            for x in 0..dst.width {
                let cov = mask.read_r(x, y) * ink[3];
                let old = original.read_rgba(x, y);
                let out = apply_paint_cpu(old, [ink[0], ink[1], ink[2]], cov, flags);
                dst.write_rgba(x, y, out);
            }
        }
    }

    fn dispatch_load_smudge_tile(
        &self,
        batch: &mut Self::Batch,
        original: &Self::Texture,
        working: &Self::Texture,
    ) {
        self.copy_texture(batch, original, working, (0, 0), (0, 0), (256, 256));
    }

    fn dispatch_reduce_smudge_color(
        &self,
        _batch: &mut Self::Batch,
        source: &Self::Texture,
        reduced: &Self::Texture,
        area: [u32; 4],
        w: u32,
        h: u32,
    ) {
        let scale = area[2].max(1);
        for y in 0..h {
            for x in 0..w {
                let sx = (x * scale).min(source.width - 1);
                let sy = (y * scale).min(source.height - 1);
                reduced.write_rgba(x, y, source.read_rgba(sx, sy));
            }
        }
    }

    fn dispatch_filter_smudge_color(
        &self,
        batch: &mut Self::Batch,
        source: &Self::Texture,
        filtered: &Self::Texture,
        _area: [u32; 4],
        _weights: &[[f32; 2]],
        w: u32,
        h: u32,
    ) {
        self.copy_texture(batch, source, filtered, (0, 0), (0, 0), (w, h));
    }

    fn dispatch_smudge(
        &self,
        _batch: &mut Self::Batch,
        dst: &Self::Texture,
        snapshot: &Self::Texture,
        selection: &Self::Texture,
        _filtered: &Self::Texture,
        mask_mapping: [i32; 4],
        region: &RegionGpu,
        params: &PaintGpu,
        dab: &Dab,
    ) {
        let rad = dab.shape[2].max(1.0);
        for ty in 0..region.area[3] {
            for tx in 0..region.area[2] {
                let px = region.area[0] + tx;
                let py = region.area[1] + ty;
                let doc_x = region.origin[0] + px as i32;
                let doc_y = region.origin[1] + py as i32;
                let dist = (doc_x as f32 + 0.5 - dab.shape[0]).hypot(doc_y as f32 + 0.5 - dab.shape[1]);
                if dist >= rad {
                    continue;
                }
                let mask = if params.flags[2] != 0 {
                    sel_cov(selection, mask_mapping, doc_x, doc_y)
                } else {
                    1.0
                };
                let k = (1.0 - dist / rad) * dab.dynamics[2] * mask * params.controls[0];
                if k < 0.0005 {
                    continue;
                }
                let old = dst.read_rgba(px, py);
                let sx = (doc_x - region.origin[2]).clamp(0, snapshot.width as i32 - 1) as u32;
                let sy = (doc_y - region.origin[3]).clamp(0, snapshot.height as i32 - 1) as u32;
                let pick = snapshot.read_rgba(sx, sy);
                let out = [
                    old[0] + (pick[0] - old[0]) * k,
                    old[1] + (pick[1] - old[1]) * k,
                    old[2] + (pick[2] - old[2]) * k,
                    old[3] + (pick[3] - old[3]) * k,
                ];
                dst.write_rgba(px, py, out);
            }
        }
    }

    fn dispatch_resolve_smudge_tile(
        &self,
        _batch: &mut Self::Batch,
        working: &Self::Texture,
        original: &Self::Texture,
        dst: &Self::Texture,
        _selection: &Self::Texture,
        _mask_mapping: [i32; 4],
        region: &RegionGpu,
        params: [u32; 4],
    ) {
        let lock_alpha = params[3] == 2;
        let keep_cov = params[3] == 1;
        for ty in 0..region.area[3] {
            for tx in 0..region.area[2] {
                let px = region.area[0] + tx;
                let py = region.area[1] + ty;
                let wet = working.read_rgba(px, py);
                let before = original.read_rgba(px, py);
                let a = if lock_alpha {
                    before[3]
                } else if keep_cov {
                    before[3].max(wet[3])
                } else {
                    wet[3]
                };
                dst.write_rgba(
                    px,
                    py,
                    [
                        clamp_f32(wet[0], 0.0, a),
                        clamp_f32(wet[1], 0.0, a),
                        clamp_f32(wet[2], 0.0, a),
                        a,
                    ],
                );
            }
        }
    }

    fn dispatch_apply_layer_mask(
        &self,
        _batch: &mut Self::Batch,
        out: &Self::Texture,
        color: &Self::Texture,
        mask: &Self::Texture,
    ) {
        for y in 0..out.height {
            for x in 0..out.width {
                let c = color.read_rgba(x, y);
                let m = mask.read_r(x, y);
                out.write_rgba(x, y, [c[0] * m, c[1] * m, c[2] * m, c[3] * m]);
            }
        }
    }

    fn dispatch_pass_through_mix(
        &self,
        _batch: &mut Self::Batch,
        out: &Self::Texture,
        backdrop: &Self::Texture,
        group: &Self::Texture,
        mask: Option<&Self::Texture>,
        opacity: f32,
    ) {
        for y in 0..out.height {
            for x in 0..out.width {
                let mut w = opacity;
                if let Some(m) = mask {
                    w *= m.read_r(x, y);
                }
                let w = clamp_f32(w, 0.0, 1.0);
                let b = backdrop.read_rgba(x, y);
                let g = group.read_rgba(x, y);
                out.write_rgba(
                    x,
                    y,
                    [
                        b[0] + (g[0] - b[0]) * w,
                        b[1] + (g[1] - b[1]) * w,
                        b[2] + (g[2] - b[2]) * w,
                        b[3] + (g[3] - b[3]) * w,
                    ],
                );
            }
        }
    }

    fn dispatch_invert_layer_mask(
        &self,
        _batch: &mut Self::Batch,
        out: &Self::Texture,
        mask: &Self::Texture,
    ) {
        for y in 0..out.height {
            for x in 0..out.width {
                let v = 1.0 - mask.read_r(x, y);
                out.write_rgba(x, y, [v, v, v, 1.0]);
            }
        }
    }

    fn dispatch_paste_layer_mask(
        &self,
        _batch: &mut Self::Batch,
        out: &Self::Texture,
        old: &Self::Texture,
        paste: &Self::Texture,
        selection: &Self::Texture,
        origin: [i32; 2],
        mask_mapping: [i32; 4],
    ) {
        for y in 0..out.height {
            for x in 0..out.width {
                let cov = sel_cov(selection, mask_mapping, origin[0] + x as i32, origin[1] + y as i32);
                let ink = paste.read_rgba(x, y);
                let o = old.read_r(x, y);
                let gray = (ink[0] * 0.2126 + ink[1] * 0.7152 + ink[2] * 0.0722) * cov
                    + o * (1.0 - ink[3] * cov);
                out.write_rgba(x, y, [gray, gray, gray, 1.0]);
            }
        }
    }

    fn dispatch_composite(
        &self,
        _batch: &mut Self::Batch,
        dst: &Self::Texture,
        src: &Self::Texture,
        params: [f32; 4],
    ) {
        let opacity = params[0];
        let mode = params[1] as u32;
        let atop = params[2] > 0.0;
        for y in 0..dst.height {
            for x in 0..dst.width {
                let s_raw = src.read_rgba(x, y);
                let s = [
                    s_raw[0] * opacity,
                    s_raw[1] * opacity,
                    s_raw[2] * opacity,
                    s_raw[3] * opacity,
                ];
                if s[3] <= 0.0 {
                    continue;
                }
                let d = dst.read_rgba(x, y);
                let da = d[3].max(0.00001);
                let sa = s[3].max(0.00001);
                let b = [
                    blend_channel(d[0] / da, s[0] / sa, mode),
                    blend_channel(d[1] / da, s[1] / sa, mode),
                    blend_channel(d[2] / da, s[2] / sa, mode),
                ];
                if atop {
                    let out = [
                        d[0] * (1.0 - s[3]) + b[0] * d[3] * s[3],
                        d[1] * (1.0 - s[3]) + b[1] * d[3] * s[3],
                        d[2] * (1.0 - s[3]) + b[2] * d[3] * s[3],
                        d[3],
                    ];
                    dst.write_rgba(x, y, out);
                } else {
                    let out = [
                        (1.0 - s[3]) * d[0] + (1.0 - d[3]) * s[0] + b[0] * s[3] * d[3],
                        (1.0 - s[3]) * d[1] + (1.0 - d[3]) * s[1] + b[1] * s[3] * d[3],
                        (1.0 - s[3]) * d[2] + (1.0 - d[3]) * s[2] + b[2] * s[3] * d[3],
                        s[3] + d[3] * (1.0 - s[3]),
                    ];
                    dst.write_rgba(x, y, out);
                }
            }
        }
    }

    fn dispatch_bake_merge_backdrop(
        &self,
        _batch: &mut Self::Batch,
        layer: &Self::Texture,
        backdrop: &Self::Texture,
        appearance: &Self::Texture,
    ) {
        for y in 0..layer.height {
            for x in 0..layer.width {
                let alpha = layer.read_rgba(x, y)[3];
                if alpha <= 0.0 {
                    continue;
                }
                let app = appearance.read_rgba(x, y);
                let bg = backdrop.read_rgba(x, y);
                let out = [
                    clamp_f32(app[0] - bg[0] * (1.0 - alpha), 0.0, alpha),
                    clamp_f32(app[1] - bg[1] * (1.0 - alpha), 0.0, alpha),
                    clamp_f32(app[2] - bg[2] * (1.0 - alpha), 0.0, alpha),
                    alpha,
                ];
                layer.write_rgba(x, y, out);
            }
        }
    }

    fn dispatch_thumbnail_ground(
        &self,
        _batch: &mut Self::Batch,
        out: &Self::Texture,
        ground: &Self::Texture,
        w: u32,
        h: u32,
    ) {
        let g = ground.read_rgba(0, 0);
        for y in 0..h {
            for x in 0..w {
                out.write_rgba(x, y, g);
            }
        }
    }

    fn dispatch_thumbnail_tile(
        &self,
        _batch: &mut Self::Batch,
        out: &Self::Texture,
        tile: &Self::Texture,
        ground: &Self::Texture,
        region: [u32; 4],
        scale: [f32; 2],
        w: u32,
        h: u32,
    ) {
        let g = ground.read_rgba(0, 0);
        for ly in 0..h {
            for lx in 0..w {
                let px = region[2] + lx;
                let py = region[3] + ly;
                if px >= out.width || py >= out.height {
                    continue;
                }
                let lo_x = ((px as f32) * scale[0] - region[0] as f32).max(0.0);
                let lo_y = ((py as f32) * scale[1] - region[1] as f32).max(0.0);
                let hi_x = (((px + 1) as f32) * scale[0] - region[0] as f32).min(tile.width as f32);
                let hi_y = (((py + 1) as f32) * scale[1] - region[1] as f32).min(tile.height as f32);
                if hi_x <= lo_x || hi_y <= lo_y {
                    continue;
                }
                let mut sum = [0.0f32; 4];
                for y in (lo_y as u32)..(hi_y.ceil() as u32) {
                    let dy = hi_y.min((y + 1) as f32) - lo_y.max(y as f32);
                    for x in (lo_x as u32)..(hi_x.ceil() as u32) {
                        let dx = hi_x.min((x + 1) as f32) - lo_x.max(x as f32);
                        let c = tile.read_rgba(x, y);
                        let area = dx * dy;
                        for k in 0..4 {
                            sum[k] += c[k] * area;
                        }
                    }
                }
                let ext = (hi_x - lo_x) * (hi_y - lo_y);
                let denom = scale[0] * scale[1];
                let prev = out.read_rgba(px, py);
                let mut next = [0.0f32; 4];
                for k in 0..4 {
                    next[k] = prev[k] + (sum[k] - g[k] * ext) / denom;
                }
                out.write_rgba(px, py, next);
            }
        }
    }

    fn dispatch_thumbnail_resolve(
        &self,
        batch: &mut Self::Batch,
        out: &Self::Texture,
        sums: &Self::Texture,
        w: u32,
        h: u32,
    ) {
        self.copy_texture(batch, sums, out, (0, 0), (0, 0), (w, h));
    }

    fn compute_bounds(
        &self,
        entries: &[(TileKey, Self::Texture)],
        doc_w: i32,
        doc_h: i32,
        selection: &Self::Texture,
        mask_mapping: [i32; 4],
        mask_background: f32,
    ) -> InkResult<Vec<([u32; 4], [u32; 4])>> {
        let mut results = Vec::with_capacity(entries.len());
        for (key, tex) in entries {
            let mut a_box = [u32::MAX, u32::MAX, 0u32, 0u32];
            let mut r_box = [u32::MAX, u32::MAX, 0u32, 0u32];
            let ox = key.x * TILE_SIDE;
            let oy = key.y * TILE_SIDE;
            for py in 0..tex.height {
                let doc_y = oy + py as i32;
                if doc_y < 0 || doc_y >= doc_h {
                    continue;
                }
                for px in 0..tex.width {
                    let doc_x = ox + px as i32;
                    if doc_x < 0 || doc_x >= doc_w {
                        continue;
                    }
                    let mut val = tex.read_rgba(px, py);
                    if mask_background >= 0.0 {
                        let d = (val[0] - mask_background).abs();
                        val = [d, d, d, d];
                    }
                    let m = sel_cov(selection, mask_mapping, doc_x, doc_y);
                    let pixel = [val[0] * m, val[1] * m, val[2] * m, val[3] * m];
                    let dx = doc_x as u32;
                    let dy = doc_y as u32;
                    if pixel[3] >= 0.001 {
                        a_box[0] = a_box[0].min(dx);
                        a_box[1] = a_box[1].min(dy);
                        a_box[2] = a_box[2].max(dx + 1);
                        a_box[3] = a_box[3].max(dy + 1);
                    }
                    if pixel.iter().any(|&c| c >= 0.001) {
                        r_box[0] = r_box[0].min(dx);
                        r_box[1] = r_box[1].min(dy);
                        r_box[2] = r_box[2].max(dx + 1);
                        r_box[3] = r_box[3].max(dy + 1);
                    }
                }
            }
            results.push((a_box, r_box));
        }
        Ok(results)
    }

    fn dispatch_lift(
        &self,
        _batch: &mut Self::Batch,
        dst: &Self::Texture,
        src: &Self::Texture,
        selection: &Self::Texture,
        mask_mapping: [i32; 4],
        region: &RegionGpu,
    ) {
        for ty in 0..region.area[3] {
            for tx in 0..region.area[2] {
                let doc_x = (region.area[0] + tx) as i32;
                let doc_y = (region.area[1] + ty) as i32;
                let m = sel_cov(selection, mask_mapping, doc_x, doc_y);
                let sx = (doc_x - region.origin[0]) as u32;
                let sy = (doc_y - region.origin[1]) as u32;
                let dx = (doc_x - region.origin[2]) as u32;
                let dy = (doc_y - region.origin[3]) as u32;
                let c = src.read_rgba(sx, sy);
                dst.write_rgba(dx, dy, [c[0] * m, c[1] * m, c[2] * m, c[3] * m]);
            }
        }
    }

    fn dispatch_liquify(
        &self,
        _batch: &mut Self::Batch,
        dst: &Self::Texture,
        field: &Self::Texture,
        previous: &Self::Texture,
        selection: &Self::Texture,
        source: &Self::Texture,
        pages: &Self::Texture,
        params: inkstone_gpu::LiquifyParams,
    ) {
        use inkstone_gpu::LiquifyParams;
        let [width, height] = params.canvas.map(|v| v as i32);
        let [dx, dy, w, h] = params.region.area;
        let [ox, oy, sx, sy] = params.region.origin;
        let [cx, cy, a, b] = params.dab;
        let flags = params.flags;
        let read = |data: &[f32], width: u32, x: i32, y: i32| -> [f32; 4] {
            let off = ((y as u32 * width + x as u32) as usize) * 4;
            data[off..off + 4].try_into().unwrap()
        };
        let atlas = source.data.lock();
        let map = pages.data.lock();
        let prev = previous.data.lock();
        let mut field_data = field.data.lock();
        let mut dst_data = dst.data.lock();
        let original = |x: i32, y: i32| {
            let x = x.clamp(0, width - 1);
            let y = y.clamp(0, height - 1);
            let page = read(&map, pages.width, x / TILE_SIDE, y / TILE_SIDE);
            read(&atlas, source.width, page[0] as i32 + x % TILE_SIDE, page[1] as i32 + y % TILE_SIDE)
        };
        let lerp = |a: f32, b: f32, t: f32| a + (b - a) * t;
        for y in dy..dy + h {
            for x in dx..dx + w {
                let px = ox + x as i32;
                let py = oy + y as i32;
                let center = [px as f32 + 0.5, py as f32 + 0.5];
                let v = [center[0] - cx, center[1] - cy];
                let u = (v[0] * v[0] + v[1] * v[1]) * params.inverse_radius_sq;
                let mut q = center;
                if u < 1.0 {
                    let weight = (1.0 - u) * (1.0 - u) * (1.0 + 2.0 * u);
                    q = match params.mode {
                        0 => [q[0] - a * weight, q[1] - b * weight],
                        1 | 2 => {
                            let scale = ((if params.mode == 1 { -1.0 } else { 1.0 }) * a * weight).exp();
                            [cx + v[0] * scale, cy + v[1] * scale]
                        }
                        _ => {
                            let angle = (if params.mode == 3 { -1.5 } else { 1.5 }) * a * weight;
                            let (s, c) = angle.sin_cos();
                            [cx + (c * v[0] - s * v[1]), cy + (s * v[0] + c * v[1])]
                        }
                    };
                }
                let displaced = q != center;
                if !displaced && flags & LiquifyParams::REPLACING_PREVIEW == 0 {
                    continue;
                }
                q = [(q[0] - 0.5).clamp(0.0, (width - 1) as f32), (q[1] - 0.5).clamp(0.0, (height - 1) as f32)];
                if flags & LiquifyParams::HAS_FIELD != 0 {
                    let xy = [q[0] - sx as f32, q[1] - sy as f32];
                    let base = xy.map(|v| v.floor());
                    let tx = xy[0] - base[0];
                    let ty = xy[1] - base[1];
                    let left = (base[0] as i32).clamp(0, previous.width as i32 - 1);
                    let top = (base[1] as i32).clamp(0, previous.height as i32 - 1);
                    let right = (base[0] as i32 + 1).clamp(0, previous.width as i32 - 1);
                    let bottom = (base[1] as i32 + 1).clamp(0, previous.height as i32 - 1);
                    let read_field = |x: i32, y: i32| {
                        let off = (y as u32 * previous.width + x as u32) as usize * 2;
                        [prev[off], prev[off + 1]]
                    };
                    let tl = read_field(left, top);
                    let tr = read_field(right, top);
                    let bl = read_field(left, bottom);
                    let br = read_field(right, bottom);
                    for i in 0..2 {
                        q[i] += lerp(lerp(tl[i], tr[i], tx), lerp(bl[i], br[i], tx), ty);
                    }
                }
                if displaced && flags & LiquifyParams::CHECKPOINT != 0 {
                    let off = (y * field.width + x) as usize * 2;
                    field_data[off] = q[0] - px as f32;
                    field_data[off + 1] = q[1] - py as f32;
                }
                if flags & LiquifyParams::WRITE_COLOR == 0 {
                    continue;
                }
                let coverage = sel_cov(selection, params.mask_mapping, px, py);
                if coverage == 0.0 {
                    continue;
                }
                let base = original(px, py);
                let mut color = liquify_cubic(q, original);
                if flags & LiquifyParams::ALPHA_LOCK != 0 {
                    if color[3] > 0.0 {
                        let scale = base[3] / color[3];
                        color = [color[0] * scale, color[1] * scale, color[2] * scale, base[3]];
                    } else {
                        color = base;
                    }
                }
                let off = (y * dst.width + x) as usize * 4;
                for i in 0..4 {
                    let value = lerp(base[i], color[i], coverage).clamp(0.0, 1.0);
                    dst_data[off + i] = (value * 255.0).round_ties_even() / 255.0;
                }
            }
        }
    }

    fn dispatch_warp(
        &self,
        _batch: &mut Self::Batch,
        dst: &Self::Texture,
        src: &Self::Texture,
        floating: &Self::Texture,
        selection: &Self::Texture,
        mask_mapping: [i32; 4],
        origin: [i32; 4],
        w: &WarpGpu,
    ) {
        let gray = w.sample_origin_and_pass[3];
        let exterior = if gray > 0 {
            let v = (gray - 1) as f32 / 255.0;
            [v, v, v, 1.0]
        } else {
            [0.0; 4]
        };
        let pass = w.sample_origin_and_pass[2];
        for py in 0..dst.height {
            for px in 0..dst.width {
                let doc_x = px as i32 + origin[0];
                let doc_y = py as i32 + origin[1];
                if doc_x >= origin[2] || doc_y >= origin[3] {
                    dst.write_rgba(px, py, exterior);
                    continue;
                }
                let mut base = src.read_rgba(px, py);
                if doc_x >= w.source[0]
                    && doc_y >= w.source[1]
                    && doc_x < w.source[2]
                    && doc_y < w.source[3]
                {
                    let m = sel_cov(selection, mask_mapping, doc_x, doc_y);
                    for k in 0..4 {
                        base[k] = base[k] + (exterior[k] - base[k]) * m;
                    }
                }
                if pass == 0 {
                    dst.write_rgba(px, py, base);
                    continue;
                }
                let fx = doc_x as f32 + 0.5;
                let fy = doc_y as f32 + 0.5;
                let qx = fx * w.inv_x[0] + fy * w.inv_x[1] + w.inv_x[2] - w.source[0] as f32;
                let qy = fx * w.inv_y[0] + fy * w.inv_y[1] + w.inv_y[2] - w.source[1] as f32;
                if pass == 2 {
                    let cx0 = (w.core[0] - w.source[0]) as f32 - 0.5;
                    let cy0 = (w.core[1] - w.source[1]) as f32 - 0.5;
                    let cx1 = (w.core[2] - w.source[0]) as f32 + 0.5;
                    let cy1 = (w.core[3] - w.source[1]) as f32 + 0.5;
                    if qx < cx0 || qy < cy0 || qx > cx1 || qy > cy1 {
                        continue;
                    }
                }
                let sx = qx - (w.sample_origin_and_pass[0] - w.source[0]) as f32;
                let sy = qy - (w.sample_origin_and_pass[1] - w.source[1]) as f32;
                let f = if sx >= 0.0 && sy >= 0.0 && sx < floating.width as f32 && sy < floating.height as f32 {
                    floating.read_rgba(sx as u32, sy as u32)
                } else {
                    [0.0; 4]
                };
                let out = [
                    base[0] * (1.0 - f[3]) + f[0],
                    base[1] * (1.0 - f[3]) + f[1],
                    base[2] * (1.0 - f[3]) + f[2],
                    base[3] * (1.0 - f[3]) + f[3],
                ];
                dst.write_rgba(px, py, out);
            }
        }
    }

    fn dispatch_edit_selection(
        &self,
        _batch: &mut Self::Batch,
        dst: &Self::Texture,
        src: &Self::Texture,
        mask: &Self::Texture,
        mask_mapping: [i32; 4],
        region: &RegionGpu,
        color: [f32; 4],
        mode: u32,
    ) {
        for ty in 0..region.area[3] {
            for tx in 0..region.area[2] {
                let px = region.area[0] + tx;
                let py = region.area[1] + ty;
                let doc_x = region.origin[0] + px as i32;
                let doc_y = region.origin[1] + py as i32;
                let m = sel_cov(mask, mask_mapping, doc_x, doc_y);
                let old = src.read_rgba(px, py);
                let out = match mode {
                    0 => [old[0] * (1.0 - m), old[1] * (1.0 - m), old[2] * (1.0 - m), old[3] * (1.0 - m)],
                    1 => [
                        old[0] + (color[0] - old[0]) * m,
                        old[1] + (color[1] - old[1]) * m,
                        old[2] + (color[2] - old[2]) * m,
                        old[3] + (color[3] - old[3]) * m,
                    ],
                    _ => [
                        old[0] + (color[0] * old[3] - old[0]) * m,
                        old[1] + (color[1] * old[3] - old[1]) * m,
                        old[2] + (color[2] * old[3] - old[2]) * m,
                        old[3],
                    ],
                };
                dst.write_rgba(px, py, out);
            }
        }
    }

    fn dispatch_apply_gradient(
        &self,
        _batch: &mut Self::Batch,
        dst: &Self::Texture,
        src: &Self::Texture,
        mask: &Self::Texture,
        ramp: &Self::Texture,
        mask_mapping: [i32; 4],
        region: &RegionGpu,
        geometry: [f32; 4],
        settings: [f32; 4],
    ) {
        let preserve_alpha = settings[2] > 0.5;
        let ramp_len = ramp.width;
        for ty in 0..region.area[3] {
            for tx in 0..region.area[2] {
                let px = region.area[0] + tx;
                let py = region.area[1] + ty;
                let doc_x = region.origin[0] + px as i32;
                let doc_y = region.origin[1] + py as i32;
                let old = src.read_rgba(px, py);
                let cov = sel_cov(mask, mask_mapping, doc_x, doc_y);
                if cov == 0.0 || (preserve_alpha && old[3] == 0.0) {
                    dst.write_rgba(px, py, old);
                    continue;
                }
                let t = if settings[0] == 2.0 {
                    let r = (old[0] / old[3]).clamp(0.0, 1.0);
                    let g = (old[1] / old[3]).clamp(0.0, 1.0);
                    let b = (old[2] / old[3]).clamp(0.0, 1.0);
                    0.2126 * r + 0.7152 * g + 0.0722 * b
                } else {
                    let dx = doc_x as f32 + 0.5 - geometry[0];
                    let dy = doc_y as f32 + 0.5 - geometry[1];
                    let len_sq = geometry[2] * geometry[2] + geometry[3] * geometry[3];
                    if settings[0] == 1.0 {
                        ((dx * dx + dy * dy) / len_sq).sqrt()
                    } else {
                        (dx * geometry[2] + dy * geometry[3]) / len_sq
                    }
                };
                let idx = (clamp_f32(t, 0.0, 1.0) * (ramp_len - 1) as f32).round() as u32;
                let color = ramp.read_rgba(idx.min(ramp_len - 1), 0);
                let amount = color[3] * cov * settings[1];
                let target = if preserve_alpha {
                    [color[0] * old[3], color[1] * old[3], color[2] * old[3], old[3]]
                } else {
                    [color[0], color[1], color[2], 1.0]
                };
                let out = [
                    old[0] + (target[0] - old[0]) * amount,
                    old[1] + (target[1] - old[1]) * amount,
                    old[2] + (target[2] - old[2]) * amount,
                    old[3] + (target[3] - old[3]) * amount,
                ];
                dst.write_rgba(px, py, out);
            }
        }
    }

    fn render_layer_thumbnail(
        &self,
        _batch: Self::Batch,
        base: Option<(RectF, &Self::Texture)>,
        tiles: &[(RectF, [f32; 4], &Self::Texture)],
        size: u32,
    ) -> InkResult<Vec<u8>> {
        let target = SoftTex::new(size.max(1), size.max(1), GpuFormat::Rgba8Unorm);
        let blit = |rect: RectF, uv: [f32; 4], tex: &Self::Texture| {
            let x0 = (rect.min_x().floor() as i32).clamp(0, size as i32) as u32;
            let y0 = (rect.min_y().floor() as i32).clamp(0, size as i32) as u32;
            let x1 = (rect.max_x().ceil() as i32).clamp(0, size as i32) as u32;
            let y1 = (rect.max_y().ceil() as i32).clamp(0, size as i32) as u32;
            for y in y0..y1 {
                for x in x0..x1 {
                    let u = ((x as f32 + 0.5 - rect.min_x()) / rect.width.max(1e-4)).clamp(0.0, 1.0);
                    let v = ((y as f32 + 0.5 - rect.min_y()) / rect.height.max(1e-4)).clamp(0.0, 1.0);
                    let sx = ((uv[0] + u * uv[2]) * (tex.width as f32 - 1.0)).clamp(0.0, tex.width as f32 - 1.0) as u32;
                    let sy = ((uv[1] + v * uv[3]) * (tex.height as f32 - 1.0)).clamp(0.0, tex.height as f32 - 1.0) as u32;
                    target.write_rgba(x, y, tex.read_rgba(sx, sy));
                }
            }
        };
        if let Some((area, b)) = base {
            blit(area, [0.0, 0.0, 1.0, 1.0], b);
        }
        for &(rect, uv, tex) in tiles {
            blit(rect, uv, tex);
        }
        let mut out = vec![0u8; (size as usize) * (size as usize) * 4];
        self.readback_rgba8(&target, 0, 0, size, size, &mut out, (size as usize) * 4)?;
        Ok(out)
    }

    unsafe fn attach_swap_chain_panel(
        &self,
        _panel_unknown: *mut c_void,
        _width_px: u32,
        _height_px: u32,
        _dpi_scale_x: f32,
        _dpi_scale_y: f32,
    ) -> InkResult<()> {
        Ok(())
    }
    fn detach_swap_chain_panel(&self) -> InkResult<()> {
        Ok(())
    }
    fn resize_swap_chain(
        &self,
        _width_px: u32,
        _height_px: u32,
        _dpi_scale_x: f32,
        _dpi_scale_y: f32,
    ) -> InkResult<()> {
        Ok(())
    }
    fn swap_chain_size(&self) -> Option<(u32, u32)> {
        None
    }
    fn present_frame(
        &self,
        _batch: Self::Batch,
        _frame: &PresentFrameDesc<'_, Self::Texture>,
    ) -> InkResult<bool> {
        Ok(false)
    }
    fn render_offscreen_rgba(
        &self,
        _batch: Self::Batch,
        width_px: u32,
        height_px: u32,
        frame: &PresentFrameDesc<'_, Self::Texture>,
    ) -> InkResult<Vec<u8>> {
        let mut out = vec![0u8; (width_px as usize) * (height_px as usize) * 4];
        let bg = frame.viewport.matte_color;
        let bg_px = [
            (clamp_f32(bg[0], 0.0, 1.0) * 255.0).round() as u8,
            (clamp_f32(bg[1], 0.0, 1.0) * 255.0).round() as u8,
            (clamp_f32(bg[2], 0.0, 1.0) * 255.0).round() as u8,
            255u8,
        ];
        for px in out.chunks_exact_mut(4) {
            px.copy_from_slice(&bg_px);
        }
        Ok(out)
    }
}
