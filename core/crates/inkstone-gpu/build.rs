use std::env;
use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;

struct ShaderJob {
    out_name: &'static str,
    file: &'static str,
    entry: &'static str,
    profile: &'static str,
    defines: &'static [&'static str],
}

const SHADERS: &[ShaderJob] = &[
    ShaderJob { out_name: "fillTex", file: "paint.hlsl", entry: "fillTex", profile: "cs_6_0", defines: &["ENTRY_FILLTEX"] },
    ShaderJob { out_name: "fillRg32f", file: "paint.hlsl", entry: "fillTex", profile: "cs_6_0", defines: &["ENTRY_FILL_RG32F"] },
    ShaderJob { out_name: "fillR", file: "paint.hlsl", entry: "fillTex", profile: "cs_6_0", defines: &["ENTRY_FILL_R"] },
    ShaderJob { out_name: "paint", file: "paint.hlsl", entry: "paint", profile: "cs_6_0", defines: &["ENTRY_PAINT"] },
    ShaderJob { out_name: "paint_pingpong", file: "paint.hlsl", entry: "paint", profile: "cs_6_0", defines: &["ENTRY_PAINT", "INKSTONE_PINGPONG"] },
    ShaderJob { out_name: "paintWillow", file: "paint.hlsl", entry: "paintWillow", profile: "cs_6_0", defines: &["ENTRY_PAINTWILLOW"] },

    ShaderJob { out_name: "reduceSmudgeColor", file: "smudge.hlsl", entry: "reduceSmudgeColor", profile: "cs_6_0", defines: &["ENTRY_REDUCE_SMUDGE"] },
    ShaderJob { out_name: "filterSmudgeColor", file: "smudge.hlsl", entry: "filterSmudgeColor", profile: "cs_6_0", defines: &["ENTRY_FILTER_SMUDGE"] },
    ShaderJob { out_name: "smudge", file: "smudge.hlsl", entry: "smudge", profile: "cs_6_0", defines: &["ENTRY_SMUDGE"] },
    ShaderJob { out_name: "smudge_pingpong", file: "smudge.hlsl", entry: "smudge", profile: "cs_6_0", defines: &["ENTRY_SMUDGE", "INKSTONE_PINGPONG"] },
    ShaderJob { out_name: "loadSmudgeTile", file: "smudge.hlsl", entry: "loadSmudgeTile", profile: "cs_6_0", defines: &["ENTRY_LOAD_SMUDGE"] },
    ShaderJob { out_name: "resolveSmudgeTile", file: "smudge.hlsl", entry: "resolveSmudgeTile", profile: "cs_6_0", defines: &["ENTRY_RESOLVE_SMUDGE"] },

    ShaderJob { out_name: "composite", file: "compositing.hlsl", entry: "composite", profile: "cs_6_0", defines: &["ENTRY_COMPOSITE"] },
    ShaderJob { out_name: "composite_pingpong", file: "compositing.hlsl", entry: "composite", profile: "cs_6_0", defines: &["ENTRY_COMPOSITE", "INKSTONE_PINGPONG"] },
    ShaderJob { out_name: "bakeMergeBackdrop", file: "compositing.hlsl", entry: "bakeMergeBackdrop", profile: "cs_6_0", defines: &["ENTRY_BAKE_MERGE_BACKDROP"] },
    ShaderJob { out_name: "bakeMergeBackdrop_pingpong", file: "compositing.hlsl", entry: "bakeMergeBackdrop", profile: "cs_6_0", defines: &["ENTRY_BAKE_MERGE_BACKDROP", "INKSTONE_PINGPONG"] },
    ShaderJob { out_name: "applyLayerMask", file: "compositing.hlsl", entry: "applyLayerMask", profile: "cs_6_0", defines: &["ENTRY_APPLY_LAYER_MASK"] },
    ShaderJob { out_name: "invertLayerMask", file: "compositing.hlsl", entry: "invertLayerMask", profile: "cs_6_0", defines: &["ENTRY_INVERT_LAYER_MASK"] },
    ShaderJob { out_name: "pasteLayerMask", file: "compositing.hlsl", entry: "pasteLayerMask", profile: "cs_6_0", defines: &["ENTRY_PASTE_LAYER_MASK"] },
    ShaderJob { out_name: "passThroughMix", file: "compositing.hlsl", entry: "passThroughMix", profile: "cs_6_0", defines: &["ENTRY_PASS_THROUGH_MIX"] },

    ShaderJob { out_name: "thumbnailGround", file: "thumbnail.hlsl", entry: "thumbnailGround", profile: "cs_6_0", defines: &["ENTRY_THUMB_GROUND"] },
    ShaderJob { out_name: "thumbnailTile", file: "thumbnail.hlsl", entry: "thumbnailTile", profile: "cs_6_0", defines: &["ENTRY_THUMB_TILE"] },
    ShaderJob { out_name: "thumbnailTile_pingpong", file: "thumbnail.hlsl", entry: "thumbnailTile", profile: "cs_6_0", defines: &["ENTRY_THUMB_TILE", "INKSTONE_PINGPONG"] },
    ShaderJob { out_name: "thumbnailResolve", file: "thumbnail.hlsl", entry: "thumbnailResolve", profile: "cs_6_0", defines: &["ENTRY_THUMB_RESOLVE"] },

    ShaderJob { out_name: "boundsK", file: "transform.hlsl", entry: "boundsK", profile: "cs_6_0", defines: &["ENTRY_BOUNDS_K"] },
    ShaderJob { out_name: "lift", file: "transform.hlsl", entry: "lift", profile: "cs_6_0", defines: &["ENTRY_LIFT"] },
    ShaderJob { out_name: "warp", file: "transform.hlsl", entry: "warp", profile: "cs_6_0", defines: &["ENTRY_WARP"] },
    ShaderJob { out_name: "liquify", file: "liquify.hlsl", entry: "liquify", profile: "cs_6_0", defines: &["ENTRY_LIQUIFY"] },
    ShaderJob { out_name: "compareLiquifyTile", file: "liquify.hlsl", entry: "compareLiquifyTile", profile: "cs_6_0", defines: &["ENTRY_COMPARE_LIQUIFY_TILE"] },
    ShaderJob { out_name: "editSelection", file: "transform.hlsl", entry: "editSelection", profile: "cs_6_0", defines: &["ENTRY_EDIT_SELECTION"] },
    ShaderJob { out_name: "applyGradient", file: "transform.hlsl", entry: "applyGradient", profile: "cs_6_0", defines: &["ENTRY_APPLY_GRADIENT"] },

    ShaderJob { out_name: "canvasQuad", file: "canvas_render.hlsl", entry: "canvasQuad", profile: "vs_6_0", defines: &["ENTRY_CANVAS_QUAD"] },
    ShaderJob { out_name: "displayTile", file: "canvas_render.hlsl", entry: "displayTile", profile: "ps_6_0", defines: &["ENTRY_DISPLAY_TILE"] },
    ShaderJob { out_name: "selectionEdge", file: "canvas_render.hlsl", entry: "selectionEdge", profile: "ps_6_0", defines: &["ENTRY_SELECTION_EDGE"] },
];

fn find_dxc() -> PathBuf {
    if let Some(val) = env::var_os("INKSTONE_DXC") {
        let p = PathBuf::from(val);
        if p.is_file() {
            return p;
        }
    }
    let preferred = Path::new(r"C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x64\dxc.exe");
    if preferred.is_file() {
        return preferred.to_path_buf();
    }
    let kits_bin = Path::new(r"C:\Program Files (x86)\Windows Kits\10\bin");
    if let Ok(entries) = fs::read_dir(kits_bin) {
        let mut versions: Vec<PathBuf> = entries
            .flatten()
            .map(|e| e.path().join("x64").join("dxc.exe"))
            .filter(|p| p.is_file())
            .collect();
        versions.sort();
        if let Some(latest) = versions.pop() {
            return latest;
        }
    }
    if let Some(path_var) = env::var_os("PATH") {
        for dir in env::split_paths(&path_var) {
            let candidate = dir.join("dxc.exe");
            if candidate.is_file() {
                return candidate;
            }
        }
    }
    panic!("Could not find dxc.exe. Install Windows 11 SDK 10.0.26100.0 or set INKSTONE_DXC.");
}

fn compile_shader(dxc: &Path, shader_dir: &Path, out_dir: &Path, job: &ShaderJob) {
    let input = shader_dir.join(job.file);
    let output = out_dir.join(format!("{}.dxil", job.out_name));
    let mut cmd = Command::new(dxc);
    cmd.arg("-HV")
        .arg("2021")
        .arg("-T")
        .arg(job.profile)
        .arg("-E")
        .arg(job.entry)
        .arg("-O3")
        .arg("-WX")
        .arg("-I")
        .arg(shader_dir)
        .arg("-Fo")
        .arg(&output);
    for def in job.defines {
        cmd.arg(format!("-D{def}"));
    }
    cmd.arg(&input);

    let result = cmd.output().unwrap_or_else(|e| {
        panic!("Failed to execute dxc.exe for {}: {e}", job.out_name);
    });
    if !result.status.success() {
        let stderr = String::from_utf8_lossy(&result.stderr);
        let stdout = String::from_utf8_lossy(&result.stdout);
        panic!(
            "DXC failed for {} ({}):\n{}\n{}",
            job.out_name, job.entry, stdout, stderr
        );
    }
}

fn main() {
    println!("cargo:rerun-if-env-changed=INKSTONE_DXC");
    let manifest_dir = PathBuf::from(env::var("CARGO_MANIFEST_DIR").unwrap());
    let shader_dir = manifest_dir
        .join("..")
        .join("..")
        .join("shaders")
        .canonicalize()
        .expect("core/shaders directory missing");

    for file in [
        "common.hlsli",
        "liquify.hlsl",
        "spectral.hlsli",
        "paint.hlsl",
        "smudge.hlsl",
        "compositing.hlsl",
        "thumbnail.hlsl",
        "transform.hlsl",
        "canvas_render.hlsl",
    ] {
        println!("cargo:rerun-if-changed={}", shader_dir.join(file).display());
    }

    let dxc = find_dxc();
    let out_dir = PathBuf::from(env::var("OUT_DIR").unwrap());

    let dxc_ref = &dxc;
    let shader_ref = &shader_dir;
    let out_ref = &out_dir;

    std::thread::scope(|s| {
        let workers = 8usize;
        let chunk_size = SHADERS.len().div_ceil(workers);
        for chunk in SHADERS.chunks(chunk_size) {
            s.spawn(move || {
                for job in chunk {
                    compile_shader(dxc_ref, shader_ref, out_ref, job);
                }
            });
        }
    });
}
