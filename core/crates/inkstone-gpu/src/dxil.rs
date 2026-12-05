pub const FILL_TEX: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/fillTex.dxil"));
pub const FILL_RG32F: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/fillRg32f.dxil"));
pub const FILL_R: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/fillR.dxil"));
pub const PAINT: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/paint.dxil"));
pub const PAINT_PINGPONG: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/paint_pingpong.dxil"));
pub const PAINT_WILLOW: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/paintWillow.dxil"));

pub const REDUCE_SMUDGE_COLOR: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/reduceSmudgeColor.dxil"));
pub const FILTER_SMUDGE_COLOR: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/filterSmudgeColor.dxil"));
pub const SMUDGE: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/smudge.dxil"));
pub const SMUDGE_PINGPONG: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/smudge_pingpong.dxil"));
pub const LOAD_SMUDGE_TILE: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/loadSmudgeTile.dxil"));
pub const RESOLVE_SMUDGE_TILE: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/resolveSmudgeTile.dxil"));

pub const COMPOSITE: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/composite.dxil"));
pub const COMPOSITE_PINGPONG: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/composite_pingpong.dxil"));
pub const BAKE_MERGE_BACKDROP: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/bakeMergeBackdrop.dxil"));
pub const BAKE_MERGE_BACKDROP_PINGPONG: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/bakeMergeBackdrop_pingpong.dxil"));
pub const APPLY_LAYER_MASK: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/applyLayerMask.dxil"));
pub const INVERT_LAYER_MASK: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/invertLayerMask.dxil"));
pub const PASTE_LAYER_MASK: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/pasteLayerMask.dxil"));
pub const PASS_THROUGH_MIX: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/passThroughMix.dxil"));

pub const THUMBNAIL_GROUND: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/thumbnailGround.dxil"));
pub const THUMBNAIL_TILE: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/thumbnailTile.dxil"));
pub const THUMBNAIL_TILE_PINGPONG: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/thumbnailTile_pingpong.dxil"));
pub const THUMBNAIL_RESOLVE: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/thumbnailResolve.dxil"));

pub const BOUNDS_K: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/boundsK.dxil"));
pub const LIFT: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/lift.dxil"));
pub const WARP: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/warp.dxil"));
pub const LIQUIFY: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/liquify.dxil"));
pub const COMPARE_LIQUIFY_TILE: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/compareLiquifyTile.dxil"));
pub const EDIT_SELECTION: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/editSelection.dxil"));
pub const APPLY_GRADIENT: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/applyGradient.dxil"));

pub const CANVAS_QUAD: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/canvasQuad.dxil"));
pub const DISPLAY_TILE: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/displayTile.dxil"));
pub const SELECTION_EDGE: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/selectionEdge.dxil"));
