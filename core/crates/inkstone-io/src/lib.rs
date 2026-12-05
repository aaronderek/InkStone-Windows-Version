//! Pure-CPU persistence and image/document I/O crate for InkStone Windows.
//!
//! Includes:
//! - Binary-compatible `.inkstone` v1 / v2 / v3 reader & writer using LZFSE + SHA-256 dedup
//! - Snapshot-based asynchronous background `.inkstone` saver
//! - Memory-bounded streaming layered PSD importer
//! - Banded/streaming PNG, JPEG, TIFF, BMP, and WebP import & export
//! - Gallery `ProjectLibrary`, custom `BrushPresetStore`, canvas templates, and `WorkspaceState`

pub mod brush_import;
pub mod error;
pub mod image_io;
pub mod library;
pub mod native_format;
pub mod psd;
pub mod types;

pub use error::{IoError, IoResult};
pub use image_io::{
    cpu_composite_band, decode_encoded_image_to_premul_rgba, encode_png_bytes, export_banded,
    flatten_on_white_rgb, import_image, import_image_with_report, premultiply_rgba_in_place,
    tiles_from_premul_rgba, unpremultiply_rgba_in_place, ExportImageFormat,
};
pub use library::{
    canvas_template_groups, default_data_root, factory_brush_presets, CanvasPreset,
    CanvasTemplateGroup, GalleryItem, GalleryListing, LibraryProject, LibrarySort, LibraryStack,
    ProjectLibrary, RectData, WorkspaceState,
};
pub use native_format::{
    read_inkstone, read_inkstone_bytes, write_inkstone, InkstoneVersion, SnapshotSaver, MAGIC_V1,
    MAGIC_V2, MAGIC_V3, MAX_MANIFEST_BYTES, REFERENCE_BIT,
};
pub use psd::{
    import_psd, import_psd_bytes, import_psd_bytes_with_report, import_psd_with_report,
};
pub use types::{
    BlendMode, BrushFamily, BrushPreset, BrushPresetGroup, BrushProfile, BrushRecipe,
    BrushTipShape, CanvasColorSpace, CharcoalGrain, EraserSettings, ImportOutcome, ImportReport,
    ImportWarning, LayerData, LayerInfo, LayerKind, LayerMaskData, PaintingDocument, RgbColor,
    TileKey, TilePayload, DEFAULT_DPI, MAX_CANVAS_SIDE, MAX_LAYERS, MAX_UNIQUE_TILES, TILE_BYTES,
    TILE_SIDE,
};
