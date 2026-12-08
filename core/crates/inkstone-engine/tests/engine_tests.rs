//! Comprehensive unit and hardware D3D12 integration tests for `inkstone-engine`.
//!
//! Covers:
//! - ColorMath (HSV, HSL, LAB + in-gamut, Hex, Palettes JSON)
//! - All 11 factory brush presets & exact parameter parity
//! - StrokeSampler 30 Hz == 120 Hz arc-length consistency, smoothing, tilt/roll, airbrush hold
//! - Sparse CoW tile model, solid-tile dedup, 72-step UndoArchive with lossless LZFSE disk spill & SHA-256
//! - Real RTX D3D12 GPU tests:
//!   - Pigment mixing (yellow + blue -> green), alpha lock, pressure opacity ceiling, eraser
//!   - 30 Hz vs 120 Hz rendered pixel parity
//!   - Cross-tile FP16 smudge (axis lock, drag, dither, multi-scale prefilter)
//!   - Willow (柳叶笔) fill & erase live preview and commit
//!   - Bucket flood fill & Linear / Radial / Gradient Map
//!   - Layer hierarchy (groups, 13 blend modes, clipping mask, opacity drag)
//!   - Layer Masks (create white/black/selection, solo preview, disable, invert, apply, remove, load-as-selection)
//!   - Merge Down (with `bakeMergeBackdrop`), Merge Group, Merge Visible
//!   - Sparse Selection (select-all 0-alloc, invert, Lasso AA, Magic Wand contiguous/non-contiguous/feather/expand)
//!   - Move & Free Transform (sparse lift/warp, translate/scale/rotate/flip/90°, apply & cancel)
//!   - Real GPU 512px cover preview, 64px layer/mask thumbnails, and all 11 GPU brush stroke previews
//!   - `.inkstone` save/open round-trip, PNG & JPEG export, and zero-readback `render_to_texture`

use std::collections::HashSet;
use std::sync::{Arc, OnceLock};

use inkstone_engine::{
    canvas_spec::CanvasPreset,
    color::{ColorPalettePreset, HslColor, HsvColor, InkColor, LabColor},
    d3d12_bridge::{D3D12Engine, D3D12GpuBackend},
    gradient::{ColorGradient, GradientOperation, GradientPreset, GradientShape, GradientStop},
    selection::{expand_mask, feather_mask, lasso_rasterize, wand_select, PixelMask},
    software_gpu::SoftwareGpu,
    types::{
        Affine2D, Blend, BrushFamily, BrushSettings, CanvasColorSpace, LayerKind, LayerMaskSource, MaskOp,
        PointF, RectF, Sample, TileKey, Tool, WandOptions, WillowMode, TILE_SIDE,
    },
    undo::{UndoArchiveStore, MAX_UNDO_STEPS},
    BrushCatalog, BrushPresetGroup, Engine, StrokeSampler,
};
use inkstone_gpu::TextureFormat;
use inkstone_io::ExportImageFormat;

fn shared_d3d12() -> Arc<D3D12GpuBackend> {
    static GPU: OnceLock<Arc<D3D12GpuBackend>> = OnceLock::new();
    GPU.get_or_init(|| D3D12GpuBackend::new().expect("D3D12 hardware adapter required"))
        .clone()
}

fn new_gpu_engine(w: u32, h: u32, with_paper: bool) -> D3D12Engine {
    Engine::new_with_spec(
        shared_d3d12(),
        w,
        h,
        300,
        CanvasColorSpace::DisplayP3,
        with_paper,
    )
    .expect("create D3D12Engine")
}

fn pixel_at(rgba: &[u8], w: u32, x: u32, y: u32) -> [u8; 4] {
    let idx = ((y * w + x) * 4) as usize;
    [rgba[idx], rgba[idx + 1], rgba[idx + 2], rgba[idx + 3]]
}

fn temp_dir(name: &str) -> std::path::PathBuf {
    let dir = std::env::temp_dir().join(format!(
        "inkstone_engine_test_{}_{}",
        name,
        uuid::Uuid::new_v4()
    ));
    std::fs::create_dir_all(&dir).unwrap();
    dir
}

// ============================================================================
// 1. ColorMath, Palettes & Canvas Templates
// ============================================================================

#[test]
fn canvas_sdr_uses_document_primaries_and_preserves_premultiplied_alpha() {
    let mut engine = new_gpu_engine(8, 8, false);
    let tile = engine.gpu.ctx.create_document_tile().unwrap();
    let pixels = [[96, 144, 72, 255], [48, 72, 36, 128]].concat().repeat(256 * 128);
    engine.gpu.ctx.upload_texture(&tile, &pixels, 256 * 4).unwrap();
    engine.doc.layers.get_mut(&engine.doc.active).unwrap().tiles.insert(TileKey::new(0, 0), tile);
    engine.invalidate();

    // D65 reference primaries and transfer curves, with 0.66 checker under half coverage.
    for (space, opaque, over_checker) in [
        (CanvasColorSpace::SRgb, [96u8, 144, 72], [132u8, 156, 120]),
        (CanvasColorSpace::DisplayP3, [80, 146, 61], [124, 157, 114]),
        (CanvasColorSpace::AdobeRgb, [63, 145, 65], [115, 156, 116]),
    ] {
        engine.doc.color_space = space;
        let displayed = engine.render_to_rgba(8, 8).unwrap();
        for (x, expected) in [(0, opaque), (1, over_checker)] {
            let actual = pixel_at(&displayed, 8, x, 0);
            assert_eq!(actual[3], 255);
            for i in 0..3 {
                assert!(actual[i].abs_diff(expected[i]) <= 1, "{space:?} x={x}: {actual:?}");
            }
        }
        assert_eq!(&engine.read_merged_pixels().unwrap()[..8], &pixels[..8]);
    }
}

#[test]
fn color_math_round_trips_and_palettes() {
    let samples = [
        InkColor::new(1.0, 0.0, 0.0),
        InkColor::new(0.0, 1.0, 0.0),
        InkColor::new(0.0, 0.0, 1.0),
        InkColor::new(0.85, 0.42, 0.17),
        InkColor::new(0.12, 0.54, 0.78),
        InkColor::new(0.5, 0.5, 0.5),
        InkColor::new(0.0, 0.0, 0.0),
        InkColor::new(1.0, 1.0, 1.0),
    ];

    for c in samples {
        let hsv: HsvColor = c.to_hsv();
        let back_hsv = InkColor::from_hsv(hsv);
        assert!((c.r - back_hsv.r).abs() < 1e-4, "HSV R mismatch for {c:?}");
        assert!((c.g - back_hsv.g).abs() < 1e-4, "HSV G mismatch for {c:?}");
        assert!((c.b - back_hsv.b).abs() < 1e-4, "HSV B mismatch for {c:?}");

        let hsl: HslColor = c.to_hsl();
        let back_hsl = InkColor::from_hsl(hsl);
        assert!((c.r - back_hsl.r).abs() < 1e-4, "HSL R mismatch for {c:?}");
        assert!((c.g - back_hsl.g).abs() < 1e-4, "HSL G mismatch for {c:?}");
        assert!((c.b - back_hsl.b).abs() < 1e-4, "HSL B mismatch for {c:?}");

        let lab: LabColor = c.to_lab();
        let (back_lab, in_gamut) = InkColor::from_lab(lab);
        assert!(in_gamut, "in-gamut sRGB color reported out of gamut: {c:?}");
        assert!((c.r - back_lab.r).abs() < 2e-3, "LAB R mismatch for {c:?}");
        assert!((c.g - back_lab.g).abs() < 2e-3, "LAB G mismatch for {c:?}");
        assert!((c.b - back_lab.b).abs() < 2e-3, "LAB B mismatch for {c:?}");
    }

    // Out-of-gamut LAB detection
    let (_clamped, in_gamut) = InkColor::from_lab(LabColor {
        l: 50.0,
        a: 120.0,
        b: 120.0,
    });
    assert!(!in_gamut);

    // Hex parsing (6-digit and 3-digit)
    assert_eq!(InkColor::from_hex_str("#ff8000").unwrap().to_hex_string(), "#FF8000");
    assert_eq!(InkColor::from_hex_str("0f8").unwrap().to_hex_string(), "#00FF88");
    assert!(InkColor::from_hex_str("not-hex").is_none());

    // Color palettes JSON
    let json = ColorPalettePreset::all_json();
    let parsed: serde_json::Value = serde_json::from_str(&json).unwrap();
    assert_eq!(parsed.as_array().unwrap().len(), 4);

    // Canvas templates JSON
    let tpl_json = CanvasPreset::templates_json(2560, 1440);
    let tpls: serde_json::Value = serde_json::from_str(&tpl_json).unwrap();
    assert!(!tpls.as_array().unwrap().is_empty());

    // Gradient presets JSON
    let gp_json = GradientPreset::all_json();
    let gps: serde_json::Value = serde_json::from_str(&gp_json).unwrap();
    assert!(!gps.as_array().unwrap().is_empty());
}

// ============================================================================
// 2. All 11 Factory Brush Presets & Exact StrokeSampler Consistency
// ============================================================================

#[test]
fn factory_brush_catalog_has_all_11_presets() {
    let presets = BrushCatalog::factory();
    assert_eq!(presets.len(), 11, "Must expose all 11 factory brush presets");

    let titles: HashSet<&str> = presets.iter().map(|p| p.title.as_str()).collect();
    for expected in [
        "19 号笔刷",
        "硬边圆",
        "扁平刷",
        "实感鬃毛",
        "喷枪",
        "2H 结构铅笔",
        "石墨铅笔",
        "6B 石墨侧锋",
        "软炭条",
        "干粉彩",
        "干扫鬃毛",
    ] {
        assert!(titles.contains(expected), "Missing factory brush: {expected}");
    }

    let paint_count = presets
        .iter()
        .filter(|p| p.group == BrushPresetGroup::Painting)
        .count();
    let sketch_count = presets
        .iter()
        .filter(|p| p.group == BrushPresetGroup::Sketching)
        .count();
    let texture_count = presets
        .iter()
        .filter(|p| p.group == BrushPresetGroup::Texture)
        .count();
    assert_eq!((paint_count, sketch_count, texture_count), (5, 3, 3));

    // Verify recipe apply round-trip
    for p in presets {
        let mut s = BrushSettings::default();
        p.recipe.apply_to(&mut s);
        assert_eq!(s.brush, p.recipe.brush);
        assert!((s.size - p.recipe.size).abs() < 1e-4);
        assert!((s.opacity - p.recipe.opacity).abs() < 1e-4);
    }
}

#[test]
fn stroke_sampler_30hz_vs_120hz_and_airbrush_hold() {
    let mut settings = BrushSettings::default();
    BrushCatalog::find_factory("hard-round")
        .unwrap()
        .recipe
        .apply_to(&mut settings);
    settings.size = 24.0;
    settings.profile_mut().smoothing = 0.25;

    let run_rate = |hz: usize| -> Vec<inkstone_engine::Dab> {
        let mut sampler = StrokeSampler::new(settings.clone(), Tool::Brush);
        let mut dabs = Vec::new();
        let total_time = 0.5_f64;
        let steps = (total_time * hz as f64) as usize;
        for i in 0..=steps {
            let t = i as f64 / steps as f64;
            let x = 40.0 + (t as f32) * 320.0;
            let y = 120.0 + ((t as f32) * std::f32::consts::TAU).sin() * 25.0;
            let p = 0.2 + 0.7 * ((t as f32) * std::f32::consts::PI).sin();
            dabs.extend(sampler.input(Sample {
                point: PointF::new(x, y),
                pressure: p,
                tilt: [0.1, 0.05],
                time: t * total_time,
                roll: 0.0,
                is_eraser: false,
            }));
        }
        dabs.extend(sampler.finish());
        dabs
    };

    let dabs_30 = run_rate(30);
    let dabs_120 = run_rate(120);
    assert!(dabs_30.len() > 20 && dabs_120.len() > 20);
    let ratio = (dabs_30.len() as f32) / (dabs_120.len() as f32);
    assert!(
        (0.85..=1.15).contains(&ratio),
        "30Hz ({}) vs 120Hz ({}) dab count diverged (ratio {ratio:.3})",
        dabs_30.len(),
        dabs_120.len()
    );

    // Airbrush hold timer emits steady dabs while stationary
    let mut air_settings = BrushSettings::default();
    BrushCatalog::find_factory("airbrush")
        .unwrap()
        .recipe
        .apply_to(&mut air_settings);
    let mut air_sampler = StrokeSampler::new(air_settings, Tool::Brush);
    let s0 = Sample {
        point: PointF::new(100.0, 100.0),
        pressure: 0.7,
        tilt: [0.0, 0.0],
        time: 0.0,
        roll: 0.0,
        is_eraser: false,
    };
    let initial = air_sampler.input(s0);
    assert!(!initial.is_empty());
    let mut held = Vec::new();
    for tick in 1..=5 {
        held.extend(air_sampler.air_hold(
            Sample {
                time: tick as f64 * 0.05,
                ..s0
            },
            0.05,
        ));
    }
    assert!(
        held.len() >= 5,
        "Airbrush hold over 5 ticks should emit 5 stationary dabs, got {}",
        held.len()
    );
}

#[test]
fn d3d12_airbrush_sweeps_stay_even_with_sparse_or_coalesced_input() {
    let mut settings = BrushSettings {
        brush: BrushFamily::Air,
        size: 181.0,
        opacity: 1.0,
        color: InkColor::BLACK,
        ..BrushSettings::default()
    };
    let profile = settings.profile_mut();
    profile.hardness = 0.25;
    profile.spacing = 0.08;
    profile.flow = 0.8;

    let sweep = |steps: usize, duration: f64, batch_size: usize| {
        let mut engine = new_gpu_engine(1152, 192, false);
        engine.begin_stroke(settings.clone(), Tool::Brush, None).unwrap();
        let samples: Vec<_> = (0..=steps).map(|i| {
            let t = i as f64 / steps as f64;
            Sample::new(96.5 + 960.0 * t as f32, 96.5, 0.7, 0.0, 0.0, t * duration)
        }).collect();
        for batch in samples.chunks(batch_size) {
            engine.push_samples(batch).unwrap();
        }
        engine.end_stroke().unwrap();
        engine.read_merged_pixels().unwrap()
    };

    let fast = sweep(6, 0.2, 1);            // 30 Hz, individual pointer messages
    let dense = sweep(24, 0.2, 8);          // 120 Hz, coalesced history
    let shared_time = sweep(24, 0.0, 8);    // multiple positions with one device timestamp
    let slow = sweep(120, 2.0, 4);
    let plateau = pixel_at(&fast, 1152, 192, 96)[3];
    for x in 192..960 {
        let center = pixel_at(&fast, 1152, x, 96)[3];
        assert!(center >= 24, "fast pass faded out at {x}: {center}");
        assert!(center.abs_diff(plateau) <= 2, "uneven centerline at {x}: {center} vs {plateau}");
        for image in [&dense, &shared_time] {
            let other = pixel_at(image, 1152, x, 96)[3];
            assert!(center.abs_diff(other) <= 2, "packet-dependent deposit at {x}: {center} vs {other}");
        }
        assert!(pixel_at(&slow, 1152, x, 96)[3] > center + 10);
        let shoulder = pixel_at(&fast, 1152, x, 136)[3];
        assert!(shoulder > 0 && shoulder < center);
        assert_eq!(pixel_at(&fast, 1152, x, 185)[3], 0);
    }
}

#[test]
fn d3d12_soft_airbrush_pressure_spacing_and_repeated_passes() {
    let mut settings = BrushSettings::default();
    BrushCatalog::factory_preset_for(BrushFamily::Air).recipe.apply_to(&mut settings);
    settings.size = 96.0;
    settings.color = InkColor::BLACK;
    let mut engine = new_gpu_engine(576, 400, false);
    for (y, pressure, spacing, passes) in [
        (50.5, 0.15, 0.08, 1),
        (150.5, 1.0, 0.04, 1),
        (250.5, 1.0, 0.12, 1),
        (350.5, 1.0, 0.08, 3),
    ] {
        settings.profile_mut().spacing = spacing;
        for _ in 0..passes {
            engine.begin_stroke(settings.clone(), Tool::Brush, None).unwrap();
            engine.push_samples(&[
                Sample::new(48.5, y, pressure, 0.0, 0.0, 0.0),
                Sample::new(528.5, y, pressure, 0.0, 0.0, 0.1),
            ]).unwrap();
            engine.end_stroke().unwrap();
        }
    }
    let pixels = engine.read_merged_pixels().unwrap();
    let alpha = |y| pixel_at(&pixels, 576, 280, y)[3];
    let light = alpha(50);
    let firm = alpha(150);
    assert!(light > 0 && light < firm / 4 && alpha(70) > 0);
    assert!(firm.abs_diff(alpha(250)) <= 2, "spacing changed the tone");
    for y in 150..197 {
        assert!(alpha(y + 1) <= alpha(y), "radial halo at {y}");
    }
    let triple = 255.0 * (1.0 - (1.0 - firm as f32 / 255.0).powi(3));
    assert!((alpha(350) as f32 - triple).abs() <= 3.0, "uneven glazing");
}

#[test]
fn airbrush_resuming_after_a_hold_only_charges_the_path_once() {
    let settings = BrushSettings {
        brush: BrushFamily::Air,
        ..BrushSettings::default()
    };
    let start = Sample::new(20.0, 20.0, 1.0, 0.0, 0.0, 0.0);
    let mut sampler = StrokeSampler::new(settings, Tool::Brush);
    sampler.input(start);
    let mut held = sampler.clone();
    for _ in 0..12 {
        assert_eq!(held.air_hold(start, 0.02).len(), 1);
    }
    // The first segment after dwelling only owes its distance-based deposit.
    let end = Sample::new(276.0, 20.0, 1.0, 0.0, 0.0, 0.0);
    let reference = sampler.input(end);
    let resumed = held.input(Sample { time: 0.30, ..end });
    assert!(reference.len() > 10);
    assert_eq!(reference.len(), resumed.len());
    for (a, b) in reference.iter().zip(&resumed) {
        assert_eq!(a.shape, b.shape);
        assert!((a.dynamics[2] - b.dynamics[2]).abs() < 1e-5);
    }
}

// ============================================================================
// 3. Hardware D3D12 Painting: Pigment Mixing, 30Hz==120Hz, Opacity Ceiling,
//    Eraser, Alpha Lock, and Cross-Tile FP16 Smudge
// ============================================================================

#[test]
fn d3d12_pigment_mixing_and_30hz_vs_120hz_parity() {
    // Yellow + Blue with Kubelka-Munk pigment mixing produces greenish midtone (G > R, G > B)
    let mut eng = new_gpu_engine(256, 256, false);
    let mut yellow_s = BrushSettings::default();
    BrushCatalog::find_factory("hard-round")
        .unwrap()
        .recipe
        .apply_to(&mut yellow_s);
    yellow_s.size = 64.0;
    yellow_s.opacity = 1.0;
    yellow_s.pigment = true;
    yellow_s.color = InkColor::new(1.0, 0.92, 0.05);
    yellow_s.profile_mut().pressure_size_enabled = false;
    yellow_s.profile_mut().pressure_flow_enabled = false;
    yellow_s.profile_mut().pressure_opacity_enabled = false;

    eng.begin_stroke(yellow_s.clone(), Tool::Brush, Some(1))
        .unwrap();
    eng.push_samples(&[
        Sample {
            point: PointF::new(128.0, 128.0),
            pressure: 1.0,
            tilt: [0.0, 0.0],
            time: 0.0,
            roll: 0.0,
            is_eraser: false,
        },
        Sample {
            point: PointF::new(132.0, 128.0),
            pressure: 1.0,
            tilt: [0.0, 0.0],
            time: 0.05,
            roll: 0.0,
            is_eraser: false,
        },
    ])
    .unwrap();
    eng.end_stroke().unwrap();

    let mut blue_s = yellow_s.clone();
    blue_s.color = InkColor::new(0.08, 0.28, 0.95);
    blue_s.opacity = 0.55;
    eng.begin_stroke(blue_s, Tool::Brush, Some(2)).unwrap();
    eng.push_samples(&[
        Sample {
            point: PointF::new(128.0, 128.0),
            pressure: 1.0,
            tilt: [0.0, 0.0],
            time: 0.10,
            roll: 0.0,
            is_eraser: false,
        },
        Sample {
            point: PointF::new(132.0, 128.0),
            pressure: 1.0,
            tilt: [0.0, 0.0],
            time: 0.15,
            roll: 0.0,
            is_eraser: false,
        },
    ])
    .unwrap();
    eng.end_stroke().unwrap();

    let merged = eng.read_merged_pixels().unwrap();
    let px = pixel_at(&merged, 256, 128, 128);
    assert!(px[3] > 240, "expected opaque mixed stroke, got {px:?}");
    assert!(
        px[1] > px[0] && px[1] > px[2],
        "Kubelka-Munk pigment mixing yellow+blue should yield green-dominant RGB, got {px:?}"
    );

    // 30 Hz vs 120 Hz rendered pixel parity on D3D12
    let render_at = |hz: usize| -> Vec<u8> {
        let mut e = new_gpu_engine(320, 160, false);
        let mut s = BrushSettings::default();
        BrushCatalog::find_factory("hard-round")
            .unwrap()
            .recipe
            .apply_to(&mut s);
        s.size = 28.0;
        s.opacity = 0.7;
        s.color = InkColor::new(0.85, 0.20, 0.35);
        s.profile_mut().smoothing = 0.0;
        e.begin_stroke(s, Tool::Brush, Some(42)).unwrap();
        let total = 0.4_f64;
        let steps = (total * hz as f64) as usize;
        let pts: Vec<Sample> = (0..=steps)
            .map(|i| {
                let t = i as f64 / steps as f64;
                Sample {
                    point: PointF::new(30.0 + (t as f32) * 260.0, 80.0),
                    pressure: 0.75,
                    tilt: [0.0, 0.0],
                    time: t * total,
                    roll: 0.0,
                    is_eraser: false,
                }
            })
            .collect();
        e.push_samples(&pts).unwrap();
        e.end_stroke().unwrap();
        e.read_merged_pixels().unwrap()
    };
    let img30 = render_at(30);
    let img120 = render_at(120);
    let max_diff = img30
        .iter()
        .zip(img120.iter())
        .map(|(&a, &b)| (a as i32 - b as i32).abs())
        .max()
        .unwrap();
    assert!(
        max_diff <= 14,
        "30Hz vs 120Hz rendered pixel max diff too large: {max_diff}"
    );
}

#[test]
fn d3d12_smudging_a_thin_line_has_a_continuous_feather() {
    const WIDTH: u32 = 384;
    const HEIGHT: u32 = 128;
    for (axis_lock, pigment) in [(true, true), (true, false), (false, true), (false, false)] {
        let mut eng = new_gpu_engine(WIDTH, HEIGHT, false);
        let mut line = vec![0u8; (WIDTH * HEIGHT) as usize];
        line[(63 * WIDTH) as usize..(65 * WIDTH) as usize].fill(255);
        eng.set_selection(Some(&line), MaskOp::Replace, None)
            .unwrap();
        eng.fill_pixels(InkColor::BLACK).unwrap();
        eng.set_selection(None, MaskOp::Replace, None).unwrap();

        let settings = BrushSettings {
            size: 94.0,
            strength: 0.62,
            opacity: 1.0,
            drag: 0.7,
            axis_lock,
            pigment,
            smudge_dither: false,
            ..BrushSettings::default()
        };
        eng.begin_stroke(settings, Tool::Smudge, Some(7)).unwrap();
        eng.push_samples(&[
            Sample::new(96.0, 64.0, 1.0, 0.0, 0.0, 0.0),
            Sample::new(320.0, 64.0, 1.0, 0.0, 0.0, 0.2),
        ])
        .unwrap();
        eng.end_stroke().unwrap();

        // Average across several dabs and the tile seam. A second dark line
        // appears as a rise in coverage away from the original two rows.
        let pixels = eng.read_merged_pixels().unwrap();
        let profile: Vec<f32> = (65..94)
            .map(|y| {
                (224..288)
                    .map(|x| pixel_at(&pixels, WIDTH, x, y)[3] as f32)
                    .sum::<f32>() / 64.0
            })
            .collect();
        let mut lowest = profile[0];
        let mut rebound = 0.0f32;
        for &alpha in &profile {
            lowest = lowest.min(alpha);
            rebound = rebound.max(alpha - lowest);
        }
        assert!(profile[4] > 2.0, "the brush must carry ink off the line");
        assert!(
            rebound <= 3.0,
            "alpha rose by {rebound} away from the line (axis_lock={axis_lock}, pigment={pigment})"
        );
    }
}

#[test]
fn d3d12_pressure_ceiling_eraser_alpha_lock_and_cross_tile_smudge() {
    // Canvas spans 2x1 tiles (512x256) so smudge crosses tile boundary at x=256
    let mut eng = new_gpu_engine(512, 256, false);

    // Paint bright red on left tile near the seam (x=220..255)
    let mut s = BrushSettings::default();
    BrushCatalog::find_factory("hard-round")
        .unwrap()
        .recipe
        .apply_to(&mut s);
    s.size = 60.0;
    s.opacity = 0.5;
    s.color = InkColor::new(1.0, 0.0, 0.0);
    s.profile_mut().pressure_size_enabled = false;
    s.profile_mut().pressure_flow_enabled = false;
    s.profile_mut().pressure_opacity_enabled = false;
    s.profile_mut().flow = 0.6;

    // Repeated passes inside a single stroke must respect stroke opacity ceiling (0.5 -> ~128)
    eng.begin_stroke(s.clone(), Tool::Brush, Some(7)).unwrap();
    let mut pass = Vec::new();
    for i in 0..16 {
        let x = if i % 2 == 0 { 224.0 } else { 244.0 };
        pass.push(Sample {
            point: PointF::new(x, 128.0),
            pressure: 1.0,
            tilt: [0.0, 0.0],
            time: i as f64 * 0.02,
            roll: 0.0,
            is_eraser: false,
        });
    }
    eng.push_samples(&pass).unwrap();
    eng.end_stroke().unwrap();

    let after_paint = eng.read_merged_pixels().unwrap();
    let mid = pixel_at(&after_paint, 512, 234, 128);
    assert!(
        mid[3] >= 110 && mid[3] <= 142,
        "Single stroke with opacity=0.5 should cap alpha near 128, got {mid:?}"
    );

    // Alpha lock prevents painting outside painted alpha
    eng.toggle_alpha_lock(None).unwrap();
    let mut green = s.clone();
    green.color = InkColor::new(0.0, 1.0, 0.0);
    green.opacity = 1.0;
    eng.begin_stroke(green, Tool::Brush, Some(8)).unwrap();
    eng.push_samples(&[
        Sample {
            point: PointF::new(50.0, 50.0),
            pressure: 1.0,
            tilt: [0.0, 0.0],
            time: 0.0,
            roll: 0.0,
            is_eraser: false,
        },
        Sample {
            point: PointF::new(60.0, 50.0),
            pressure: 1.0,
            tilt: [0.0, 0.0],
            time: 0.02,
            roll: 0.0,
            is_eraser: false,
        },
    ])
    .unwrap();
    eng.end_stroke().unwrap();
    let after_lock = eng.read_merged_pixels().unwrap();
    assert_eq!(
        pixel_at(&after_lock, 512, 55, 50)[3],
        0,
        "Alpha lock must keep transparent pixels transparent"
    );
    eng.toggle_alpha_lock(None).unwrap();

    // Cross-tile FP16 smudge from x=230 across tile seam x=256 into x=286
    let mut smudge = s.clone();
    smudge.size = 48.0;
    smudge.strength = 0.92;
    smudge.drag = 0.85;
    smudge.axis_lock = true;
    smudge.smudge_dither = true;
    eng.begin_stroke(smudge, Tool::Smudge, Some(9)).unwrap();
    let smudge_pts: Vec<Sample> = (0..=14)
        .map(|i| Sample {
            point: PointF::new(230.0 + i as f32 * 4.0, 128.0),
            pressure: 1.0,
            tilt: [0.0, 0.0],
            time: i as f64 * 0.016,
            roll: 0.0,
            is_eraser: false,
        })
        .collect();
    eng.push_samples(&smudge_pts).unwrap();
    eng.end_stroke().unwrap();

    let after_smudge = eng.read_merged_pixels().unwrap();
    let across_seam = pixel_at(&after_smudge, 512, 272, 128);
    assert!(
        across_seam[0] > 20 && across_seam[3] > 20,
        "FP16 smudge must carry red pigment across x=256 tile boundary, got {across_seam:?}"
    );

    // Eraser removes pigment at (234, 128) using unified hard-round brush profile
    let mut eraser = BrushSettings::default_eraser_settings();
    eraser.opacity = 1.0;
    eraser.size = 40.0;
    eng.begin_stroke(eraser, Tool::Eraser, Some(10)).unwrap();
    eng.push_samples(&[
        Sample {
            point: PointF::new(234.0, 128.0),
            pressure: 1.0,
            tilt: [0.0, 0.0],
            time: 0.0,
            roll: 0.0,
            is_eraser: true,
        },
        Sample {
            point: PointF::new(238.0, 128.0),
            pressure: 1.0,
            tilt: [0.0, 0.0],
            time: 0.02,
            roll: 0.0,
            is_eraser: true,
        },
    ])
    .unwrap();
    eng.end_stroke().unwrap();
    let after_erase = eng.read_merged_pixels().unwrap();
    assert!(
        pixel_at(&after_erase, 512, 234, 128)[3] < 20,
        "Eraser must clear painted pixels"
    );
}

// ============================================================================
// 4. Willow (柳叶笔), Bucket Flood Fill & Linear/Radial/Map Gradients
// ============================================================================

#[test]
fn d3d12_willow_bucket_and_gradients() {
    let mut eng = new_gpu_engine(256, 256, false);

    // Willow Fill a 120x120 square
    assert!(eng
        .begin_willow(
            PointF::new(40.0, 40.0),
            1.0,
            InkColor::new(0.1, 0.6, 0.9),
            1.0,
            WillowMode::Fill,
            false
        )
        .unwrap());
    eng.append_willow(&[
        PointF::new(160.0, 40.0),
        PointF::new(160.0, 160.0),
        PointF::new(40.0, 160.0),
    ]);
    eng.finish_willow().unwrap();

    let after_fill = eng.read_merged_pixels().unwrap();
    let inside = pixel_at(&after_fill, 256, 100, 100);
    let outside = pixel_at(&after_fill, 256, 10, 10);
    assert!(inside[3] > 250 && inside[2] > 200, "Willow fill inside: {inside:?}");
    assert_eq!(outside[3], 0, "Willow fill outside must stay empty");

    // Willow Erase a hole inside (70..130)
    assert!(eng
        .begin_willow(
            PointF::new(70.0, 70.0),
            1.0,
            InkColor::new(0.0, 0.0, 0.0),
            1.0,
            WillowMode::Erase,
            false
        )
        .unwrap());
    eng.append_willow(&[
        PointF::new(130.0, 70.0),
        PointF::new(130.0, 130.0),
        PointF::new(70.0, 130.0),
    ]);
    eng.finish_willow().unwrap();

    let after_erase = eng.read_merged_pixels().unwrap();
    assert_eq!(pixel_at(&after_erase, 256, 100, 100)[3], 0, "Willow erase hole");
    assert!(pixel_at(&after_erase, 256, 55, 55)[3] > 250, "Willow frame preserved");

    // Bucket flood fill the transparent center hole with solid green
    eng.bucket_fill(
        100.0,
        100.0,
        InkColor::new(0.0, 0.9, 0.2),
        WandOptions {
            tolerance: 16,
            contiguous: true,
            sample_all_layers: false,
            anti_alias: true,
            feather: 0.0,
            expand: 0,
        },
    )
    .unwrap();
    let after_bucket = eng.read_merged_pixels().unwrap();
    let hole_px = pixel_at(&after_bucket, 256, 100, 100);
    assert!(
        hole_px[1] > 200 && hole_px[3] > 240,
        "Bucket fill should fill enclosed hole green, got {hole_px:?}"
    );
    assert_eq!(
        pixel_at(&after_bucket, 256, 10, 10)[3],
        0,
        "Contiguous bucket must not leak outside frame"
    );

    // Linear gradient across a fresh layer
    let grad_layer = eng.add_layer(LayerKind::Paint).unwrap();
    eng.set_active(grad_layer, false).unwrap();
    let grad = ColorGradient::new(
        vec![
            GradientStop::new(0.0, InkColor::new(1.0, 0.0, 0.0), 1.0),
            GradientStop::new(1.0, InkColor::new(0.0, 0.0, 1.0), 1.0),
        ],
        false,
    );
    eng.apply_gradient(
        &grad,
        GradientOperation::Fill {
            shape: GradientShape::Linear,
            from: PointF::new(0.0, 128.0),
            to: PointF::new(255.0, 128.0),
        },
        1.0,
    )
    .unwrap();
    let after_lin = eng.read_merged_pixels().unwrap();
    let left_px = pixel_at(&after_lin, 256, 4, 128);
    let right_px = pixel_at(&after_lin, 256, 250, 128);
    assert!(left_px[0] > 230 && left_px[2] < 30, "linear left: {left_px:?}");
    assert!(right_px[2] > 230 && right_px[0] < 30, "linear right: {right_px:?}");

    // Gradient Map remaps luminance to custom palette
    let map_grad = ColorGradient::new(
        vec![
            GradientStop::new(0.0, InkColor::new(0.0, 1.0, 0.0), 1.0),
            GradientStop::new(1.0, InkColor::new(1.0, 1.0, 0.0), 1.0),
        ],
        false,
    );
    eng.apply_gradient(&map_grad, GradientOperation::Map, 1.0)
        .unwrap();
    let after_map = eng.read_merged_pixels().unwrap();
    let mapped = pixel_at(&after_map, 256, 128, 128);
    assert!(mapped[1] > 220, "Gradient map must boost green channel: {mapped:?}");
}

// ============================================================================
// 5. Layers, 13 Blend Modes, Clipping, Layer Masks & Merge Down / Group / Visible
// ============================================================================

#[test]
fn d3d12_layers_masks_and_merges() {
    let mut eng = new_gpu_engine(256, 256, true);
    let base_paint = eng.doc.active;

    // Fill base paint layer with mid-gray
    eng.fill_pixels(InkColor::new(0.5, 0.5, 0.5)).unwrap();

    // Add second layer, fill with red, set Multiply blend + Clipping Mask
    let top = eng.add_layer(LayerKind::Paint).unwrap();
    eng.fill_pixels(InkColor::new(1.0, 0.4, 0.4)).unwrap();
    eng.set_layer_blend(top, Blend::Multiply).unwrap();
    eng.toggle_clip(Some(top)).unwrap();

    // Verify all 13 blend modes composite cleanly without error
    for m in 0..=12 {
        let blend = Blend::from_i32(m).unwrap();
        eng.set_layer_blend(top, blend).unwrap();
        let px = eng.read_merged_pixels().unwrap();
        assert_eq!(px.len(), 256 * 256 * 4);
    }
    eng.set_layer_blend(top, Blend::Multiply).unwrap();

    // Layer mask workflow: create Black mask (hides layer), invert (reveals),
    // disable/enable, solo grayscale preview, load as selection, apply & remove
    eng.create_layer_mask(LayerMaskSource::Black).unwrap();
    let hidden_px = pixel_at(&eng.read_merged_pixels().unwrap(), 256, 128, 128);
    // With black mask hiding top layer, base mid-gray (128,128,128) shows through
    assert!((hidden_px[0] as i32 - hidden_px[1] as i32).abs() <= 2, "Black mask hides top red: {hidden_px:?}");

    eng.invert_layer_mask().unwrap();
    let revealed_px = pixel_at(&eng.read_merged_pixels().unwrap(), 256, 128, 128);
    // Multiply (1.0,0.4,0.4) * (0.5,0.5,0.5) = (0.5, 0.2, 0.2) => R > G
    assert!(revealed_px[0] > revealed_px[1] + 40, "Inverted white mask reveals Multiply red: {revealed_px:?}");

    eng.toggle_mask_preview().unwrap();
    assert!(eng.solo_mask);
    let solo_frame = eng.render_to_rgba(256, 256).unwrap();
    let solo_px = pixel_at(&solo_frame, 256, 128, 128);
    assert!(solo_px[0] > 245 && solo_px[1] > 245 && solo_px[2] > 245, "Solo mask preview white: {solo_px:?}");
    let solo_target = eng.gpu.ctx.create_texture(256, 256, TextureFormat::Rgba8Unorm, true).unwrap();
    eng.render_to_texture(&solo_target).unwrap();
    assert_eq!(eng.gpu.ctx.read_texture_bytes(&solo_target).unwrap(), solo_frame);
    eng.toggle_mask_preview().unwrap();
    assert!(!eng.solo_mask);

    eng.select_layer_mask(top, MaskOp::Replace).unwrap();
    assert!(eng.mask.is_some());
    eng.clear_selection().unwrap();

    eng.remove_layer_mask(true).unwrap();
    assert!(eng.doc.layers.get(&top).unwrap().layer_mask.is_none());

    // Merge Down with bakeMergeBackdrop must preserve exact visual output
    let before_merge = eng.read_merged_pixels().unwrap();
    eng.set_active(top, false).unwrap();
    eng.merge_down().unwrap();
    let after_merge = eng.read_merged_pixels().unwrap();
    let max_diff = before_merge
        .iter()
        .zip(after_merge.iter())
        .map(|(&a, &b)| (a as i32 - b as i32).abs())
        .max()
        .unwrap();
    assert!(
        max_diff <= 2,
        "Merge down with bakeMergeBackdrop should match pixels (max_diff={max_diff})"
    );
    assert!(!eng.doc.layers.contains_key(&top));
    let _ = base_paint;

    // Group + Merge Group + Merge Visible
    let g_id = eng.group_active().unwrap();
    assert_eq!(eng.doc.layers.get(&g_id).unwrap().info.kind, LayerKind::Group);
    eng.merge_group().unwrap();
    assert_eq!(
        eng.doc.layers.get(&eng.doc.active).unwrap().info.kind,
        LayerKind::Paint
    );

    let extra = eng.add_layer(LayerKind::Paint).unwrap();
    eng.set_active(extra, false).unwrap();
    eng.fill_pixels(InkColor::new(0.2, 0.8, 0.3)).unwrap();
    let before_mv = eng.read_merged_pixels().unwrap();
    eng.merge_visible().unwrap();
    let after_mv = eng.read_merged_pixels().unwrap();
    assert_eq!(before_mv, after_mv);
}

// ============================================================================
// 6. Sparse Selections (0-alloc Select All / Invert, Lasso AA, Magic Wand)
//    & Sparse Free Transform (Lift / Warp / Apply / Cancel)
// ============================================================================

#[test]
fn placing_an_image_fits_the_canvas_and_preserves_the_edited_mask() {
    let mut eng = Engine::new(SoftwareGpu::new(), 32, 32).unwrap();
    let original = eng.doc.active;
    eng.create_layer_mask(LayerMaskSource::White).unwrap();
    let before = eng.past.len();
    let dir = temp_dir("place_image");
    let file = dir.join("参考色.png");
    let pixels = [128, 0, 0, 128].repeat(64 * 16);
    std::fs::write(&file, inkstone_io::encode_png_bytes(&pixels, 64, 16, 72).unwrap()).unwrap();
    eng.place_image_file(&file).unwrap();
    let placed = eng.doc.active;
    assert_ne!(placed, original);
    assert_eq!(eng.doc.layers[&placed].info.name, "参考色");
    assert!(!eng.doc.editing_mask());
    assert_eq!(eng.past.len(), before + 1);
    let layer = eng.to_io_document().unwrap();
    let tile = layer.layers[&placed].tiles.values().next().unwrap().to_vec();
    assert_eq!(pixel_at(&tile, TILE_SIDE as u32, 16, 11)[3], 0);
    assert_eq!(pixel_at(&tile, TILE_SIDE as u32, 16, 12)[3], 128);
    assert_eq!(pixel_at(&tile, TILE_SIDE as u32, 31, 19)[3], 128);
    assert_eq!(pixel_at(&tile, TILE_SIDE as u32, 16, 20)[3], 0);
    eng.undo().unwrap();
    assert_eq!(eng.doc.active, original);
    assert!(eng.doc.editing_mask());
    assert!(eng.place_image_file(&dir.join("missing.png")).is_err());
    assert_eq!(eng.past.len(), before);
    std::fs::remove_dir_all(dir).unwrap();
}

#[test]
fn wand_drag_previews_use_the_original_selection_and_commit_once() {
    let mut eng = Engine::new(SoftwareGpu::new(), 8, 8).unwrap();
    let mut rgba = vec![255u8; 8 * 8 * 4];
    for pixel in rgba.chunks_exact_mut(4).take(32) {
        pixel[..3].fill(20);
    }
    eng.paste_pixels_rgba(&rgba, 8, 8, None).unwrap();
    let base = vec![180u8; 64];
    let opts = WandOptions { sample_all_layers: false, anti_alias: false, ..Default::default() };
    for op in [MaskOp::Replace, MaskOp::Add, MaskOp::Subtract, MaskOp::Intersect] {
        eng.set_selection(Some(&base), MaskOp::Replace, None).unwrap();
        let before = eng.past.len();
        let mut drag = eng.begin_wand_drag(PointF::new(2.0, 2.0), opts, op).unwrap();
        for tolerance in [255, 0] {
            drag.compute(tolerance).unwrap();
            eng.show_wand_result(&drag, false).unwrap();
            assert_eq!(eng.mask.as_ref().unwrap().bytes(), base);
            assert_eq!(eng.past.len(), before);
        }
        eng.show_wand_result(&drag, true).unwrap();
        assert_eq!(eng.past.len(), before + 1);
        let result = eng.mask.as_ref().unwrap().bytes();
        eng.undo().unwrap();
        assert_eq!(eng.mask.as_ref().unwrap().bytes(), base);
        eng.select_wand(2.0, 2.0, WandOptions { tolerance: 0, ..opts }, op).unwrap();
        assert_eq!(result, eng.mask.as_ref().unwrap().bytes());
        assert!(eng.show_wand_result(&drag, true).is_err());
    }
    let mut canceled = eng.begin_wand_drag(PointF::new(0.0, 0.0), opts, MaskOp::Replace).unwrap();
    canceled.compute(10).unwrap();
    eng.cancel_wand_preview();
    assert!(eng.show_wand_result(&canceled, true).is_err());
}

#[test]
fn sparse_selection_and_d3d12_free_transform() {
    let gpu = SoftwareGpu::new();

    // Select-All and Invert stay compact (default_coverage without allocating full canvas)
    let all = PixelMask::select_all(4096, 4096, &*gpu);
    assert!(all.covers_entire_canvas());
    assert!(all.resident_bytes() <= 4, "Select-all must be O(1) resident bytes");

    let empty = all.inverted(&*gpu).unwrap();
    assert!(empty.bounds.is_empty());

    // Lasso AA rasterizer
    let lasso_bytes = lasso_rasterize(
        &[
            PointF::new(20.0, 20.0),
            PointF::new(100.0, 20.0),
            PointF::new(100.0, 100.0),
            PointF::new(20.0, 100.0),
        ],
        128,
        128,
    );
    assert_eq!(lasso_bytes[60 * 128 + 60], 255);
    assert_eq!(lasso_bytes[5 * 128 + 5], 0);

    // Magic Wand + expand + feather
    let mut img = vec![0u8; 64 * 64 * 4];
    for y in 16..48 {
        for x in 16..48 {
            let i = (y * 64 + x) * 4;
            img[i..i + 4].copy_from_slice(&[200, 50, 50, 255]);
        }
    }
    let wand = wand_select(
        &img,
        64,
        64,
        32,
        32,
        WandOptions {
            tolerance: 10,
            contiguous: true,
            sample_all_layers: false,
            anti_alias: true,
            feather: 0.0,
            expand: 0,
        },
    );
    assert_eq!(wand[32 * 64 + 32], 255);
    assert_eq!(wand[4 * 64 + 4], 0);
    let expanded = expand_mask(&wand, 64, 64, 2);
    assert!(expanded[14 * 64 + 32] >= 200, "Expanded AA edge at y=14: {}", expanded[14 * 64 + 32]);
    assert_eq!(expanded[15 * 64 + 32], 255);
    let feathered = feather_mask(&wand, 64, 64, 2.0);
    assert!(feathered[16 * 64 + 32] > 0 && feathered[16 * 64 + 32] < 255);

    // Real D3D12 sparse Free Transform: draw square at (40..100, 40..100), translate by (+80, +60)
    let mut eng = new_gpu_engine(256, 256, false);
    eng.select_lasso(
        &[
            PointF::new(40.0, 40.0),
            PointF::new(100.0, 40.0),
            PointF::new(100.0, 100.0),
            PointF::new(40.0, 100.0),
        ],
        MaskOp::Replace,
    )
    .unwrap();
    eng.fill_pixels(InkColor::new(0.95, 0.2, 0.1)).unwrap();
    eng.clear_selection().unwrap();

    // Start transform -> translate (+80, +60) -> cancel restores original
    assert!(eng.start_transform().unwrap());
    eng.set_transform(Affine2D::translation(80.0, 60.0)).unwrap();
    eng.cancel_transform();
    let after_cancel = eng.read_merged_pixels().unwrap();
    assert!(pixel_at(&after_cancel, 256, 70, 70)[0] > 220);
    assert_eq!(pixel_at(&after_cancel, 256, 150, 130)[3], 0);

    // Start transform -> translate (+80, +60) -> apply moves pixels cleanly
    assert!(eng.start_transform().unwrap());
    eng.set_transform(Affine2D::translation(80.0, 60.0)).unwrap();
    eng.apply_transform().unwrap();
    let after_apply = eng.read_merged_pixels().unwrap();
    assert_eq!(pixel_at(&after_apply, 256, 70, 70)[3], 0, "Original area cleared");
    assert!(
        pixel_at(&after_apply, 256, 150, 130)[0] > 220,
        "Translated square landed at (150, 130)"
    );
}

// ============================================================================
// 7. 72-Step UndoArchive with Forced Lossless Temp-Disk Spill & SHA-256 Restore
// ============================================================================

#[test]
fn compatibility_background_archive_survives_undo_branch_and_mode_change() {
    let gpu = SoftwareGpu::new();
    let mut eng = Engine::new_with_spec(gpu, 64, 64, 300, CanvasColorSpace::SRgb, false).unwrap();
    let directory = temp_dir("undo_background");
    eng.undo_store = UndoArchiveStore::with_budget(16 * 1024 * 1024, directory.clone());
    eng.hot_undo_limit = 1024;
    eng.set_background_undo(true).unwrap();
    for red in [0.2, 0.4, 0.6] {
        eng.fill_pixels(InkColor::new(red, 0.0, 0.0)).unwrap();
    }
    eng.undo().unwrap();
    eng.undo().unwrap();
    eng.fill_pixels(InkColor::new(0.8, 0.0, 0.0)).unwrap();
    assert!(eng.future.is_empty());
    let deadline = std::time::Instant::now() + std::time::Duration::from_secs(5);
    while !eng.past[0].is_cold() {
        assert!(std::time::Instant::now() < deadline, "archive did not finish");
        eng.poll_background_undo().unwrap();
        std::thread::sleep(std::time::Duration::from_millis(5));
    }
    eng.set_background_undo(false).unwrap();
    eng.undo().unwrap();
    assert_eq!(pixel_at(&eng.read_merged_pixels().unwrap(), 64, 32, 32)[0], 51);
    eng.undo().unwrap();
    assert_eq!(pixel_at(&eng.read_merged_pixels().unwrap(), 64, 32, 32)[3], 0);
    eng.redo().unwrap();
    eng.redo().unwrap();
    assert_eq!(pixel_at(&eng.read_merged_pixels().unwrap(), 64, 32, 32)[0], 204);
    let budget = eng.undo_store.budget.clone();
    drop(eng);
    assert_eq!(budget.used_bytes(), 0);
    let _ = std::fs::remove_dir_all(directory);
}

#[test]
fn disabled_background_poll_leaves_normal_history_alone() {
    let gpu = SoftwareGpu::new();
    let mut eng = Engine::new_with_spec(gpu, 64, 64, 300, CanvasColorSpace::SRgb, false).unwrap();
    for enable_first in [false, true] {
        if enable_first {
            eng.set_background_undo(true).unwrap();
            eng.set_background_undo(false).unwrap();
        }
        eng.hot_undo_limit = usize::MAX;
        for red in [0.2, 0.4, 0.6] {
            eng.fill_pixels(InkColor::new(red, 0.0, 0.0)).unwrap();
        }
        let start = eng.past.len() - 3;
        eng.hot_undo_limit = 1024;
        eng.poll_background_undo().unwrap();
        assert!(eng.past[start..].iter().all(|entry| !entry.is_cold()));
        eng.trim_undo_memory(false).unwrap();
        assert!(eng.past[start].is_cold());
        assert!(!eng.past.last().unwrap().is_cold());
    }
}

#[test]
fn undo_archive_72_steps_with_lossless_disk_spill_and_cleanup() {
    let spill_dir = temp_dir("undo_spill");
    let gpu = SoftwareGpu::new();
    let mut eng = Engine::new_with_spec(
        gpu,
        256,
        256,
        300,
        CanvasColorSpace::SRgb,
        false,
    )
    .unwrap();
    // Force tiny hot RAM budget (64 KiB) so almost every tile snapshot spills to temp disk via LZFSE!
    eng.hot_undo_limit = 64 * 1024;
    eng.undo_store = UndoArchiveStore::with_budget(64 * 1024 * 1024, spill_dir.clone());

    // Push 76 distinct full-tile fills (> MAX_UNDO_STEPS = 72)
    let mut expected_r = Vec::new();
    for step in 1..=76u32 {
        let r = (step * 3) as f32 / 255.0;
        eng.fill_pixels(InkColor::new(r, 0.25, 0.5)).unwrap();
        expected_r.push((r * 255.0).round() as u8);
    }

    // History capped at MAX_UNDO_STEPS (72)
    assert_eq!(eng.past.len(), MAX_UNDO_STEPS);
    // Verify spills actually hit temp disk
    let cold_count = eng.past.iter().filter(|e| e.is_cold()).count();
    assert!(
        cold_count > 50,
        "Expected most entries spilled to cold LZFSE disk archive, got {cold_count}"
    );
    assert!(eng.undo_store.budget.used_bytes() > 0);

    // Undo all 72 steps and verify every single restored pixel matches exact lossless R value!
    for idx in (4..76).rev() {
        let before_undo = pixel_at(&eng.read_merged_pixels().unwrap(), 256, 128, 128);
        assert!(
            (before_undo[0] as i32 - expected_r[idx] as i32).abs() <= 1,
            "Mismatch at step {idx}: got {}, expected {}",
            before_undo[0],
            expected_r[idx]
        );
        eng.undo().unwrap();
    }
    assert!(eng.past.is_empty());
    assert_eq!(eng.future.len(), MAX_UNDO_STEPS);

    // Redo back to final step
    for _ in 0..MAX_UNDO_STEPS {
        eng.redo().unwrap();
    }
    let final_px = pixel_at(&eng.read_merged_pixels().unwrap(), 256, 128, 128);
    assert!(
        (final_px[0] as i32 - expected_r[75] as i32).abs() <= 1,
        "Final redo mismatch: got {}, expected {}",
        final_px[0],
        expected_r[75]
    );

    // Drop engine and verify temp spill archive files are cleaned up by RAII Drop
    let budget = eng.undo_store.budget.clone();
    drop(eng);
    assert_eq!(
        budget.used_bytes(),
        0,
        "All temp undo spill files must be released on drop"
    );
    let _ = std::fs::remove_dir_all(&spill_dir);
}

// ============================================================================
// 8. GPU Cover Thumbnails, Layer Thumbnails, All 11 Brush Previews,
//    Zero-Readback render_to_texture, and .inkstone / PNG / JPEG IO Round-Trip
// ============================================================================

#[test]
fn d3d12_thumbnails_all_11_brush_previews_and_io_roundtrip() {
    let mut eng = D3D12Engine::create_hardware(512, 384, 300, CanvasColorSpace::DisplayP3, true)
        .expect("create_hardware");

    // Paint a visible stroke
    let mut s = BrushSettings::default();
    BrushCatalog::find_factory("nineteen")
        .unwrap()
        .recipe
        .apply_to(&mut s);
    s.size = 36.0;
    s.color = InkColor::new(0.15, 0.32, 0.85);
    eng.begin_stroke(s, Tool::Brush, Some(19)).unwrap();
    eng.push_samples(&[
        Sample {
            point: PointF::new(80.0, 120.0),
            pressure: 0.8,
            tilt: [0.0, 0.0],
            time: 0.0,
            roll: 0.0,
            is_eraser: false,
        },
        Sample {
            point: PointF::new(420.0, 260.0),
            pressure: 0.9,
            tilt: [0.0, 0.0],
            time: 0.12,
            roll: 0.0,
            is_eraser: false,
        },
    ])
    .unwrap();
    eng.end_stroke().unwrap();

    // 512px GPU cover preview
    let (cover, cw, ch) = eng.document_preview(512).unwrap();
    assert_eq!((cw, ch), (512, 384));
    assert_eq!(cover.len(), (cw * ch * 4) as usize);

    // 64px GPU layer thumbnail
    let active = eng.doc.active;
    let (thumb, tw, th) = eng.render_layer_thumbnail(active, false, 64).unwrap();
    assert_eq!((tw, th), (64, 64));
    assert!(
        thumb.chunks_exact(4).any(|p| p[3] > 20),
        "Layer thumbnail must contain painted stroke alpha"
    );

    // Zero-readback render_to_texture into persistent BGRA8 render target
    let rt = eng
        .gpu
        .ctx
        .create_texture(512, 384, TextureFormat::Bgra8Unorm, true)
        .unwrap();
    eng.render_to_texture(&rt).unwrap();

    // Real GPU brush stroke preview for EVERY ONE of the 11 factory presets
    for preset in BrushCatalog::factory() {
        let mut bs = BrushSettings::default();
        preset.recipe.apply_to(&mut bs);
        let (preview, pw, ph) = D3D12Engine::render_brush_preview(
            eng.gpu.clone(),
            &bs,
            240,
            56,
            InkColor::new(0.1, 0.1, 0.1),
        )
        .expect(&format!("GPU preview for {}", preset.title));
        assert_eq!((pw, ph), (240, 56));
        assert_eq!(preview.len(), 240 * 56 * 4);
        assert!(
            preview.chunks_exact(4).any(|p| p[3] > 20),
            "GPU brush preview for '{}' rendered blank!",
            preset.title
        );
    }

    // Save & reopen `.inkstone`, plus PNG and JPEG export
    let dir = temp_dir("io_roundtrip");
    let ink_path = dir.join("test.inkstone");
    let png_path = dir.join("test.png");
    let jpg_path = dir.join("test.jpg");

    let original_merged = eng.read_merged_pixels().unwrap();
    eng.save_inkstone(&ink_path).unwrap();
    eng.export_file(&png_path, ExportImageFormat::Png, 0.92)
        .unwrap();
    eng.export_file(&jpg_path, ExportImageFormat::Jpeg, 0.92)
        .unwrap();
    assert!(std::fs::metadata(&ink_path).unwrap().len() > 100);
    assert!(std::fs::metadata(&png_path).unwrap().len() > 100);
    assert!(std::fs::metadata(&jpg_path).unwrap().len() > 100);

    let mut reloaded = new_gpu_engine(128, 128, false);
    reloaded.open_inkstone(&ink_path).unwrap();
    assert_eq!((reloaded.doc.width, reloaded.doc.height), (512, 384));
    assert_eq!(reloaded.doc.color_space, CanvasColorSpace::DisplayP3);
    let reloaded_merged = reloaded.read_merged_pixels().unwrap();
    assert_eq!(
        original_merged, reloaded_merged,
        ".inkstone save/open must be bit-exact"
    );

    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn tile_side_constant_matches_spec() {
    assert_eq!(TILE_SIDE, 256);
    assert_eq!(TileKey::new(1, 2).rect(), RectF::new(256.0, 512.0, 256.0, 256.0));
}

#[test]
fn issue_18_banded_export_non_aligned_dimensions_all_five_formats() {
    use inkstone_engine::GpuBackend;

    let dir = temp_dir("issue_18_banded_export");
    for (w, h) in [(300u32, 300u32), (515u32, 307u32)] {
        let mut eng = Engine::new_with_spec(
            shared_d3d12(),
            w,
            h,
            300,
            CanvasColorSpace::SRgb,
            false,
        )
        .unwrap();
        let active = eng.doc.active;

        // Paint distinct colors per 256x256 tile + top/bottom edge markers so any
        // BMP bottom-up inversion or strip misalignment fails loudly.
        let cols = (w as i32 + TILE_SIDE - 1) / TILE_SIDE;
        let rows = (h as i32 + TILE_SIDE - 1) / TILE_SIDE;
        for ty in 0..rows {
            for tx in 0..cols {
                let tex = eng.gpu.alloc_tile().unwrap();
                let mut buf = vec![0u8; (TILE_SIDE * TILE_SIDE * 4) as usize];
                let base_color: [u8; 4] = match (tx, ty) {
                    (0, 0) => [220, 40, 40, 255],   // Red top-left
                    (1, 0) => [40, 200, 50, 255],   // Green top-mid/right
                    (2, 0) => [220, 180, 30, 255],  // Yellow top-far-right
                    (0, 1) => [40, 70, 220, 255],   // Blue bottom-left
                    (1, 1) => [200, 50, 200, 255],  // Magenta bottom-mid/right
                    _ => [40, 200, 210, 255],       // Cyan bottom-far-right
                };
                for py in 0..TILE_SIDE {
                    let doc_y = ty * TILE_SIDE + py;
                    for px in 0..TILE_SIDE {
                        let off = ((py * TILE_SIDE + px) * 4) as usize;
                        let c = if doc_y == 0 {
                            [250, 250, 250, 255] // Bright white top border (y=0)
                        } else if doc_y == (h as i32) - 1 {
                            [20, 20, 20, 255] // Near-black bottom border (y=h-1)
                        } else {
                            base_color
                        };
                        buf[off..off + 4].copy_from_slice(&c);
                    }
                }
                eng.gpu
                    .upload_rgba8(&tex, 0, 0, TILE_SIDE as u32, TILE_SIDE as u32, &buf, (TILE_SIDE * 4) as usize)
                    .unwrap();
                eng.doc
                    .layers
                    .get_mut(&active)
                    .unwrap()
                    .tiles
                    .insert(TileKey::new(tx, ty), tex);
            }
        }
        eng.invalidate();

        let expected = eng.read_merged_pixels().unwrap();
        let formats = [
            (ExportImageFormat::Png, "png", 0i32),
            (ExportImageFormat::Bmp, "bmp", 0i32),
            (ExportImageFormat::Tiff, "tiff", 0i32),
            (ExportImageFormat::Webp, "webp", 0i32),
            (ExportImageFormat::Jpeg, "jpg", 12i32),
        ];
        for (fmt, ext, tol) in formats {
            let path = dir.join(format!("canvas_{w}x{h}.{ext}"));
            eng.export_file(&path, fmt, 0.96).unwrap();

            let mut reloaded = new_gpu_engine(64, 64, false);
            reloaded.import_file(&path).unwrap();
            assert_eq!(
                (reloaded.doc.width as u32, reloaded.doc.height as u32),
                (w, h),
                "Dimensions mismatch for {ext} ({w}x{h})"
            );
            let actual = reloaded.read_merged_pixels().unwrap();

            // Sample top-row marker, bottom-row marker, and interior of every tile quadrant.
            let sample_points = [
                (10u32, 0u32),
                (w - 10, 0u32),
                (10u32, h - 1),
                (w - 10, h - 1),
                (100, 100),
                (275, 100),
                (100, 275),
                (275, 275),
                (w - 5, 100),
                (w - 5, h - 10),
            ];
            for (sx, sy) in sample_points {
                let exp = pixel_at(&expected, w, sx, sy);
                let act = pixel_at(&actual, w, sx, sy);
                for ch in 0..4 {
                    let diff = (exp[ch] as i32 - act[ch] as i32).abs();
                    assert!(
                        diff <= tol,
                        "{ext} ({w}x{h}) mismatch at ({sx},{sy}) ch={ch}: exp={exp:?} act={act:?}"
                    );
                }
            }
        }
    }
    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn issue_16_17_d3d12_batched_readback_multi_chunk_40_tiles() {
    use inkstone_engine::GpuBackend;

    let eng = new_gpu_engine(256, 256, false);
    let mut tiles = Vec::with_capacity(40);
    let mut expected = Vec::with_capacity(40);

    for i in 0..40u32 {
        let tex = eng.gpu.alloc_tile().unwrap();
        let mut buf = vec![0u8; (TILE_SIDE * TILE_SIDE * 4) as usize];
        let r = ((i * 7 + 13) % 256) as u8;
        let g = ((i * 19 + 51) % 256) as u8;
        let b = ((i * 37 + 99) % 256) as u8;
        for (px_idx, px) in buf.chunks_exact_mut(4).enumerate() {
            px[0] = r.wrapping_add((px_idx & 0xF) as u8);
            px[1] = g;
            px[2] = b;
            px[3] = 255;
        }
        eng.gpu
            .upload_rgba8(
                &tex,
                0,
                0,
                TILE_SIDE as u32,
                TILE_SIDE as u32,
                &buf,
                (TILE_SIDE * 4) as usize,
            )
            .unwrap();
        tiles.push(tex);
        expected.push(buf);
    }

    // 40 tiles span 2 chunks (32 + 8) in GpuContext::read_tiles_rgba8.
    let actual = eng.gpu.readback_tiles_rgba8(&tiles).unwrap();
    assert_eq!(actual.len(), 40);
    for (i, (act, exp)) in actual.iter().zip(expected.iter()).enumerate() {
        assert_eq!(act, exp, "Batched readback mismatch on tile #{i}");
    }
}

#[test]
fn issue_28_pass_through_group_compositing_software_and_d3d12_parity() {
    use inkstone_engine::GpuBackend;

    fn run_check<G: GpuBackend>(mut eng: Engine<G>, label: &str) {
        let bg_id = eng.doc.active;
        // Fill background layer with opaque red (255, 0, 0, 255).
        eng.fill_pixels(InkColor::new(1.0, 0.0, 0.0)).unwrap();

        // Add group above background and mark it pass_through = true.
        let group_id = eng.add_layer(LayerKind::Group).unwrap();
        let child_id = eng.add_layer(LayerKind::Paint).unwrap();
        // Fill child with opaque 50% gray (128, 128, 128, 255) and Multiply blend.
        let gray = 128.0 / 255.0;
        eng.fill_pixels(InkColor::new(gray, gray, gray)).unwrap();
        eng.set_layer_blend(child_id, Blend::Multiply).unwrap();

        // 1. Control: isolated group (pass_through = false) multiplies against transparent -> stays gray (128,128,128).
        let iso = eng.read_merged_pixels().unwrap();
        assert_eq!(
            pixel_at(&iso, 16, 4, 4),
            [128, 128, 128, 255],
            "{label}: isolated group control"
        );

        // 2. Pass-through Fast Path (opacity=1.0, no mask): Multiply sees red backdrop -> (128, 0, 0, 255).
        eng.attribute(group_id, "穿透组", |info| info.pass_through = true)
            .unwrap();
        let pt_full = eng.read_merged_pixels().unwrap();
        let p_full = pixel_at(&pt_full, 16, 4, 4);
        assert!(
            p_full[0].abs_diff(128) <= 1 && p_full[1] == 0 && p_full[2] == 0 && p_full[3] == 255,
            "{label}: pass-through fast path expected ~(128,0,0,255), got {p_full:?}"
        );

        let clip = eng.add_layer(LayerKind::Paint).unwrap();
        eng.move_layer(clip, None, eng.doc.roots.len()).unwrap();
        eng.toggle_clip(Some(clip)).unwrap();
        assert_eq!(eng.read_merged_pixels().unwrap(), iso, "{label}: visible clip isolates");
        eng.set_layer_visible(clip, false).unwrap();
        assert_eq!(eng.read_merged_pixels().unwrap(), pt_full, "{label}: hidden clip");

        eng.set_active(group_id, false).unwrap();
        eng.create_layer_mask(LayerMaskSource::White).unwrap();
        eng.remove_layer_mask(true).unwrap();
        assert_eq!(eng.doc.layers[&group_id].info.kind, LayerKind::Paint);
        assert_eq!(eng.read_merged_pixels().unwrap(), pt_full, "{label}: apply white mask");
        eng.undo().unwrap();
        assert!(eng.doc.layers[&group_id].layer_mask.is_some());
        assert!(eng.doc.layers.contains_key(&child_id));
        eng.undo().unwrap();

        // 3. Pass-through General Path (opacity=0.5): lerp(red(255,0,0), mul(128,0,0), 0.5) ~= (192, 0, 0, 255).
        eng.set_layer_opacity(group_id, 0.5, true).unwrap();
        let pt_half = eng.read_merged_pixels().unwrap();
        let p_half = pixel_at(&pt_half, 16, 4, 4);
        assert!(
            p_half[0].abs_diff(192) <= 2 && p_half[1] == 0 && p_half[2] == 0 && p_half[3] == 255,
            "{label}: pass-through 50% opacity expected ~(192,0,0,255), got {p_half:?}"
        );

        // 4. Pass-through General Path with group layer mask: left half revealed (255), right half hidden (0).
        eng.set_layer_opacity(group_id, 1.0, true).unwrap();
        eng.set_active(group_id, false).unwrap();
        eng.create_layer_mask(LayerMaskSource::Black).unwrap();
        // Paint white on left half (x < 8) of mask via selection fill.
        let mut mask_sel = vec![0u8; 16 * 16];
        for y in 0..16 {
            for x in 0..8 {
                mask_sel[y * 16 + x] = 255;
            }
        }
        eng.set_selection(Some(&mask_sel), MaskOp::Replace, None).unwrap();
        eng.fill_pixels(InkColor::WHITE).unwrap();
        eng.clear_selection().unwrap();

        let pt_masked = eng.read_merged_pixels().unwrap();
        let p_left = pixel_at(&pt_masked, 16, 2, 4);
        let p_right = pixel_at(&pt_masked, 16, 12, 4);
        assert!(
            p_left[0].abs_diff(128) <= 1 && p_left[1] == 0 && p_left[2] == 0 && p_left[3] == 255,
            "{label}: masked pass-through revealed half expected ~(128,0,0,255), got {p_left:?}"
        );
        assert_eq!(
            p_right,
            [255, 0, 0, 255],
            "{label}: masked pass-through hidden half must preserve red backdrop"
        );

        eng.set_layer_opacity(group_id, 0.5, true).unwrap();
        let partial = eng.read_merged_pixels().unwrap();
        for apply_mask in [false, true] {
            if apply_mask {
                eng.remove_layer_mask(true).unwrap();
            } else {
                eng.merge_group().unwrap();
            }
            assert_eq!(eng.doc.layers[&group_id].info.kind, LayerKind::Paint);
            assert_eq!(eng.read_merged_pixels().unwrap(), partial, "{label}: masked group bake");
            eng.undo().unwrap();
            assert_eq!(eng.read_merged_pixels().unwrap(), partial, "{label}: undo");
            assert!(eng.doc.layers[&group_id].layer_mask.is_some());
        }

        eng.set_active(child_id, false).unwrap();
        let nested = eng.group_active().unwrap();
        eng.attribute(nested, "穿透组", |info| info.pass_through = true).unwrap();
        assert_eq!(eng.read_merged_pixels().unwrap(), partial);
        eng.set_active(nested, false).unwrap();
        eng.merge_group().unwrap();
        assert_eq!(eng.doc.layers[&nested].info.kind, LayerKind::Paint);
        assert_eq!(eng.read_merged_pixels().unwrap(), partial, "{label}: nested group bake");
        eng.undo().unwrap();
        eng.set_active(child_id, false).unwrap();
        let lower = eng.add_layer(LayerKind::Paint).unwrap();
        eng.move_layer(lower, Some(nested), 0).unwrap();
        eng.set_active(child_id, false).unwrap();
        assert_eq!(eng.read_merged_pixels().unwrap(), partial, "{label}: merge-down precondition");
        eng.merge_down().unwrap();
        assert!(!eng.doc.layers.contains_key(&child_id));
        assert_eq!(eng.read_merged_pixels().unwrap(), partial, "{label}: nested merge down");
        eng.undo().unwrap();
        assert_eq!(eng.read_merged_pixels().unwrap(), partial);

        // 5. Explicitly switching group blend mode away from Normal clears pass_through.
        eng.set_layer_blend(group_id, Blend::Screen).unwrap();
        assert!(!eng.doc.layers[&group_id].info.pass_through);
        // The nested alpha mix can land between the values representable by a
        // single RGBA8 paint layer over a translucent backdrop.
        eng.set_active(group_id, false).unwrap();
        eng.remove_layer_mask(false).unwrap();
        eng.attribute(group_id, "穿透组", |info| {
            info.pass_through = true;
            info.blend = Blend::Normal;
        }).unwrap();
        eng.set_layer_opacity(bg_id, 31.0 / 255.0, true).unwrap();
        eng.set_layer_opacity(child_id, 31.0 / 255.0, true).unwrap();
        eng.set_layer_opacity(group_id, 0.6, true).unwrap();
        let translucent = eng.read_merged_pixels().unwrap();
        let revision = eng.doc.revision;
        match eng.merge_group() {
            Ok(()) => assert_eq!(eng.doc.layers[&group_id].info.kind, LayerKind::Paint),
            Err(inkstone_engine::error::InkError::Unsupported(_)) => {
                assert_eq!(eng.doc.revision, revision);
                assert_eq!(eng.doc.layers[&group_id].info.kind, LayerKind::Group);
                assert!(eng.doc.layers.contains_key(&child_id));
            }
            Err(other) => panic!("{label}: unexpected merge error: {other}"),
        }
        assert_eq!(eng.read_merged_pixels().unwrap(), translucent, "{label}: translucent bake");
    }

    let sw = Engine::new_with_spec(SoftwareGpu::new(), 16, 16, 300, CanvasColorSpace::SRgb, false).unwrap();
    run_check(sw, "SoftwareGpu");
    run_check(new_gpu_engine(16, 16, false), "D3D12");
}

#[test]
fn d3d12_willow_large_canvas_stylus_perf_and_parity() {
    use inkstone_engine::GpuBackend;
    use std::time::Instant;

    let mut eng = new_gpu_engine(4096, 4096, true);
    // Populate several paint layers so compositing exercises realistic multi-layer tile lookups.
    for i in 0..4 {
        let lid = eng.add_layer(LayerKind::Paint).unwrap();
        eng.set_active(lid, false).unwrap();
        let c = InkColor::new(0.15 * (i as f32 + 1.0), 0.35, 0.65);
        eng.fill_pixels(c).unwrap();
        eng.set_layer_opacity(lid, 0.45, true).unwrap();
    }
    let draw_layer = eng.add_layer(LayerKind::Paint).unwrap();
    eng.set_active(draw_layer, false).unwrap();

    // Fit full 4096x4096 canvas inside a 1024x1024 viewport (all 256 tiles visible!).
    eng.viewport.zoom = 0.25;
    eng.viewport.offset_x = 0.0;
    eng.viewport.offset_y = 0.0;
    eng.viewport.dpi_scale_x = 1.0;
    eng.viewport.dpi_scale_y = 1.0;

    // Warm initial cache so we measure Willow live update cost cleanly.
    let _ = eng.render_to_rgba(1024, 1024).unwrap();

    // Simulate a 240 Hz stylus drawing a 6,000-sample complex wavy shape across 4096x4096.
    const TOTAL_SAMPLES: usize = 6000;
    const SAMPLES_PER_FRAME: usize = 100;
    let cx = 2048.0f32;
    let cy = 2048.0f32;
    let point_at = |i: usize| -> PointF {
        let t = (i as f32) / (TOTAL_SAMPLES as f32);
        let angle = t * std::f32::consts::TAU * 0.92;
        let radius = 1450.0 + 260.0 * (angle * 9.0).sin() + 90.0 * (angle * 23.0).cos();
        PointF::new(cx + radius * angle.cos(), cy + radius * angle.sin())
    };

    assert!(eng
        .begin_willow(
            point_at(0),
            0.25,
            InkColor::new(0.85, 0.2, 0.35),
            0.85,
            WillowMode::Fill,
            false
        )
        .unwrap());

    let mut frame_ms = Vec::new();
    let mut batch_pts = Vec::with_capacity(SAMPLES_PER_FRAME);
    for frame in 0..(TOTAL_SAMPLES / SAMPLES_PER_FRAME) {
        batch_pts.clear();
        let start_i = frame * SAMPLES_PER_FRAME + 1;
        let end_i = ((frame + 1) * SAMPLES_PER_FRAME).min(TOTAL_SAMPLES);
        for i in start_i..=end_i {
            batch_pts.push(point_at(i));
        }
        let t0 = Instant::now();
        eng.append_willow(&batch_pts);
        let _preview = eng.render_to_rgba(1024, 1024).unwrap();
        frame_ms.push(t0.elapsed().as_secs_f64() * 1000.0);
    }

    let final_preview = eng.render_to_rgba(1024, 1024).unwrap();
    let t_finish = Instant::now();
    eng.finish_willow().unwrap();
    let finish_ms = t_finish.elapsed().as_secs_f64() * 1000.0;
    let committed = eng.render_to_rgba(1024, 1024).unwrap();

    // Preview and committed frame must match.
    let max_diff = final_preview
        .iter()
        .zip(committed.iter())
        .map(|(&a, &b)| (a as i32 - b as i32).abs())
        .max()
        .unwrap_or(0);
    assert!(max_diff <= 2, "4K willow preview/commit max_diff={max_diff}");

    // Center pixel must be painted with the willow color on the draw layer.
    let center_tile = eng.doc.layers[&draw_layer]
        .tiles
        .get(&TileKey::new(8, 8))
        .expect("center tile (8,8) should be filled");
    let center_px = eng.gpu.readback_pixel_rgba8(center_tile, 0, 0).unwrap();
    assert!(
        center_px[3] > 200 && center_px[0] > 160,
        "center pixel should be filled with reddish willow ink, got {center_px:?}"
    );

    let early_avg: f64 = frame_ms[..10].iter().sum::<f64>() / 10.0;
    let late_avg: f64 = frame_ms[frame_ms.len() - 10..].iter().sum::<f64>() / 10.0;
    let max_frame = frame_ms.iter().copied().fold(0.0f64, f64::max);
    eprintln!(
        "[4K 6000-pt 6-layer Willow D3D12] early_avg={early_avg:.2}ms late_avg={late_avg:.2}ms max={max_frame:.2}ms finish={finish_ms:.2}ms"
    );
}
