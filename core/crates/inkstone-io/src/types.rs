//! Pure-CPU document, tile, layer, color space, and brush configuration types
//! shared by `inkstone-io` and `inkstone-engine`.

use std::collections::HashMap;
use std::sync::Arc;

use serde::{Deserialize, Deserializer, Serialize, Serializer};
use uuid::Uuid;

use crate::error::{IoError, IoResult};

/// Tile edge length in pixels (256x256).
pub const TILE_SIDE: u32 = 256;
/// Byte size of a single uncompressed RGBA8 tile (`256 * 256 * 4 = 262,144` bytes).
pub const TILE_BYTES: usize = (TILE_SIDE as usize) * (TILE_SIDE as usize) * 4;
/// Maximum supported canvas width or height in pixels.
pub const MAX_CANVAS_SIDE: u32 = 8192;
/// Maximum number of layers per document.
pub const MAX_LAYERS: usize = 4096;
/// Maximum unique non-reference tile payloads in a `.inkstone` archive.
pub const MAX_UNIQUE_TILES: usize = 32_768;
/// Default canvas DPI.
pub const DEFAULT_DPI: u32 = 300;

/// Helper serde module for serializing `Uuid` in uppercase hyphenated form
/// matching Apple Foundation `UUID.uuidString` (while accepting both cases on read).
pub(crate) mod uuid_upper {
    use super::*;

    pub fn serialize<S: Serializer>(uuid: &Uuid, serializer: S) -> Result<S::Ok, S::Error> {
        serializer.serialize_str(&uuid.as_hyphenated().encode_upper(&mut Uuid::encode_buffer()))
    }

    pub fn deserialize<'de, D: Deserializer<'de>>(deserializer: D) -> Result<Uuid, D::Error> {
        Uuid::deserialize(deserializer)
    }
}

pub(crate) mod uuid_vec_upper {
    use super::*;
    use serde::ser::SerializeSeq;

    pub fn serialize<S: Serializer>(uuids: &[Uuid], serializer: S) -> Result<S::Ok, S::Error> {
        let mut seq = serializer.serialize_seq(Some(uuids.len()))?;
        for u in uuids {
            seq.serialize_element(&u.as_hyphenated().encode_upper(&mut Uuid::encode_buffer()))?;
        }
        seq.end()
    }

    pub fn deserialize<'de, D: Deserializer<'de>>(deserializer: D) -> Result<Vec<Uuid>, D::Error> {
        Vec::<Uuid>::deserialize(deserializer)
    }
}

/// Grid coordinates of a 256x256 tile in document space.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord, Serialize, Deserialize)]
pub struct TileKey {
    pub x: u32,
    pub y: u32,
}

impl TileKey {
    #[inline]
    pub const fn new(x: u32, y: u32) -> Self {
        Self { x, y }
    }
}

/// Pure-CPU representation of a 256x256 premultiplied RGBA8 tile payload.
///
/// Untouched or uniform-color tiles store a single little-endian `u32` RGBA word
/// (`r | (g << 8) | (b << 16) | (a << 24)`), while non-uniform tiles share an
/// immutable `Arc<[u8; TILE_BYTES]>` for copy-on-write across layers and snapshots.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum TilePayload {
    /// Uniform color across all 256x256 pixels in little-endian RGBA8 (`[r, g, b, a]`).
    Solid(u32),
    /// Non-uniform 256x256 premultiplied RGBA8 pixel buffer.
    Pixels(Arc<[u8; TILE_BYTES]>),
}

impl TilePayload {
    /// Returns `Some(rgba_le)` if all 65,536 pixels in `bytes` are identical.
    #[inline]
    pub fn constant_pixel(bytes: &[u8]) -> Option<u32> {
        if bytes.len() != TILE_BYTES {
            return None;
        }
        let first = u32::from_le_bytes([bytes[0], bytes[1], bytes[2], bytes[3]]);
        // Fast path comparing 4-byte chunks; compiler vectorizes this cleanly.
        let (prefix, words, suffix) = unsafe { bytes.align_to::<u32>() };
        if prefix.is_empty() && suffix.is_empty() && words.len() == (TILE_SIDE as usize * TILE_SIDE as usize) {
            let target = u32::from_le(first);
            if words.iter().all(|&w| w == target) {
                return Some(first);
            }
            return None;
        }
        if bytes.chunks_exact(4).all(|c| c == &bytes[..4]) {
            Some(first)
        } else {
            None
        }
    }

    /// Creates a `TilePayload` from a `TILE_BYTES` buffer, returning `None` if all bytes are zero
    /// (transparent) and `Solid` if all pixels are identical.
    pub fn from_tile_bytes(bytes: &[u8]) -> IoResult<Option<Self>> {
        if bytes.len() != TILE_BYTES {
            return Err(IoError::InvalidArg(format!(
                "expected {TILE_BYTES} tile bytes, got {}",
                bytes.len()
            )));
        }
        if let Some(rgba) = Self::constant_pixel(bytes) {
            if rgba == 0 {
                return Ok(None);
            }
            return Ok(Some(Self::Solid(rgba)));
        }
        let mut boxed: Box<[u8; TILE_BYTES]> = vec![0u8; TILE_BYTES]
            .into_boxed_slice()
            .try_into()
            .map_err(|_| IoError::InvalidArg("tile allocation size mismatch".to_string()))?;
        boxed.copy_from_slice(bytes);
        Ok(Some(Self::Pixels(Arc::from(boxed))))
    }

    /// Creates a `TilePayload` from an owned `Vec<u8>` of length `TILE_BYTES` without an extra copy.
    pub fn from_tile_vec(bytes: Vec<u8>) -> IoResult<Option<Self>> {
        if bytes.len() != TILE_BYTES {
            return Err(IoError::InvalidArg(format!(
                "expected {TILE_BYTES} tile bytes, got {}",
                bytes.len()
            )));
        }
        if let Some(rgba) = Self::constant_pixel(&bytes) {
            if rgba == 0 {
                return Ok(None);
            }
            return Ok(Some(Self::Solid(rgba)));
        }
        let boxed: Box<[u8; TILE_BYTES]> = bytes
            .into_boxed_slice()
            .try_into()
            .map_err(|_| IoError::InvalidArg("tile allocation size mismatch".to_string()))?;
        Ok(Some(Self::Pixels(Arc::from(boxed))))
    }

    /// Writes this tile's 256x256 RGBA8 pixels into `dst` (must be `TILE_BYTES` long).
    pub fn write_into(&self, dst: &mut [u8]) -> IoResult<()> {
        if dst.len() != TILE_BYTES {
            return Err(IoError::InvalidArg(format!(
                "expected {TILE_BYTES} output bytes, got {}",
                dst.len()
            )));
        }
        match self {
            Self::Solid(rgba) => {
                let px = rgba.to_le_bytes();
                for chunk in dst.chunks_exact_mut(4) {
                    chunk.copy_from_slice(&px);
                }
            }
            Self::Pixels(arc) => {
                dst.copy_from_slice(arc.as_ref());
            }
        }
        Ok(())
    }

    /// Materializes a `TILE_BYTES` byte vector.
    pub fn to_vec(&self) -> Vec<u8> {
        let mut out = vec![0u8; TILE_BYTES];
        let _ = self.write_into(&mut out);
        out
    }

    /// Returns true when the payload represents a solid color of 0x00000000.
    #[inline]
    pub fn is_transparent(&self) -> bool {
        matches!(self, Self::Solid(0))
    }
}

/// Supported working color spaces (matches macOS `CanvasColorSpace` raw strings & C ABI values).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default, Serialize, Deserialize)]
pub enum CanvasColorSpace {
    #[default]
    #[serde(rename = "sRGB")]
    SRgb = 0,
    #[serde(rename = "displayP3")]
    DisplayP3 = 1,
    #[serde(rename = "adobeRGB")]
    AdobeRgb = 2,
}

impl CanvasColorSpace {
    pub fn from_i32(value: i32) -> Option<Self> {
        match value {
            0 => Some(Self::SRgb),
            1 => Some(Self::DisplayP3),
            2 => Some(Self::AdobeRgb),
            _ => None,
        }
    }

    pub const fn as_i32(self) -> i32 {
        self as i32
    }

    pub const fn title(self) -> &'static str {
        match self {
            Self::SRgb => "sRGB",
            Self::DisplayP3 => "Display P3",
            Self::AdobeRgb => "Adobe RGB (1998)",
        }
    }

    /// Luminance weights for this color space matching macOS `CanvasColorSpace`.
    pub const fn luma_weights(self) -> [f32; 3] {
        match self {
            Self::SRgb => [0.2126, 0.7152, 0.0722],
            Self::DisplayP3 => [0.22897, 0.69174, 0.07929],
            Self::AdobeRgb => [0.29736, 0.62735, 0.07529],
        }
    }

    /// Detects `CanvasColorSpace` from raw ICC profile bytes.
    pub fn detect_icc(icc_data: &[u8]) -> Self {
        // Strip NULs and non-printable bytes so UTF-16BE ICC 'desc'/'mluc' tags match alongside ASCII.
        let ascii: String = icc_data
            .iter()
            .copied()
            .filter(|&b| (32..=126).contains(&b))
            .map(char::from)
            .collect();
        let lower = ascii.to_ascii_lowercase();
        if lower.contains("display p3") || lower.contains("dci-p3") || lower.contains("p3") {
            return Self::DisplayP3;
        }
        if lower.contains("adobe rgb") || lower.contains("adobergb") {
            return Self::AdobeRgb;
        }
        Self::SRgb
    }
}

/// Layer blend modes (matches macOS `Blend` `Int` raw values 0..=12 and `InkBlendMode`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(i32)]
pub enum BlendMode {
    #[default]
    Normal = 0,
    Multiply = 1,
    Screen = 2,
    Overlay = 3,
    SoftLight = 4,
    HardLight = 5,
    Darken = 6,
    Lighten = 7,
    Dodge = 8,
    Burn = 9,
    Difference = 10,
    Exclusion = 11,
    Add = 12,
}

impl BlendMode {
    pub fn from_i32(value: i32) -> Option<Self> {
        match value {
            0 => Some(Self::Normal),
            1 => Some(Self::Multiply),
            2 => Some(Self::Screen),
            3 => Some(Self::Overlay),
            4 => Some(Self::SoftLight),
            5 => Some(Self::HardLight),
            6 => Some(Self::Darken),
            7 => Some(Self::Lighten),
            8 => Some(Self::Dodge),
            9 => Some(Self::Burn),
            10 => Some(Self::Difference),
            11 => Some(Self::Exclusion),
            12 => Some(Self::Add),
            _ => None,
        }
    }

    pub const fn as_i32(self) -> i32 {
        self as i32
    }

    pub const fn title_zh(self) -> &'static str {
        match self {
            Self::Normal => "正常",
            Self::Multiply => "正片叠底",
            Self::Screen => "滤色",
            Self::Overlay => "叠加",
            Self::SoftLight => "柔光",
            Self::HardLight => "强光",
            Self::Darken => "变暗",
            Self::Lighten => "变亮",
            Self::Dodge => "颜色减淡",
            Self::Burn => "颜色加深",
            Self::Difference => "差值",
            Self::Exclusion => "排除",
            Self::Add => "线性减淡",
        }
    }
}

impl Serialize for BlendMode {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        serializer.serialize_i32(*self as i32)
    }
}

impl<'de> Deserialize<'de> for BlendMode {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct BlendVisitor;
        impl<'de> serde::de::Visitor<'de> for BlendVisitor {
            type Value = BlendMode;

            fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
                f.write_str("an integer 0..=12 or blend mode name")
            }

            fn visit_i64<E: serde::de::Error>(self, v: i64) -> Result<BlendMode, E> {
                i32::try_from(v)
                    .ok()
                    .and_then(BlendMode::from_i32)
                    .ok_or_else(|| E::custom(format!("invalid blend mode {v}")))
            }

            fn visit_u64<E: serde::de::Error>(self, v: u64) -> Result<BlendMode, E> {
                i32::try_from(v)
                    .ok()
                    .and_then(BlendMode::from_i32)
                    .ok_or_else(|| E::custom(format!("invalid blend mode {v}")))
            }

            fn visit_str<E: serde::de::Error>(self, v: &str) -> Result<BlendMode, E> {
                match v.to_ascii_lowercase().as_str() {
                    "normal" => Ok(BlendMode::Normal),
                    "multiply" => Ok(BlendMode::Multiply),
                    "screen" => Ok(BlendMode::Screen),
                    "overlay" => Ok(BlendMode::Overlay),
                    "softlight" | "soft_light" => Ok(BlendMode::SoftLight),
                    "hardlight" | "hard_light" => Ok(BlendMode::HardLight),
                    "darken" => Ok(BlendMode::Darken),
                    "lighten" => Ok(BlendMode::Lighten),
                    "dodge" | "colordodge" | "color_dodge" => Ok(BlendMode::Dodge),
                    "burn" | "colorburn" | "color_burn" => Ok(BlendMode::Burn),
                    "difference" => Ok(BlendMode::Difference),
                    "exclusion" => Ok(BlendMode::Exclusion),
                    "add" | "lineardodge" => Ok(BlendMode::Add),
                    _ => Err(E::custom(format!("unknown blend mode {v}"))),
                }
            }
        }
        deserializer.deserialize_any(BlendVisitor)
    }
}

/// Layer kind matching macOS `LayerKind` strings (`"paint"`, `"group"`, `"paper"`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum LayerKind {
    #[default]
    Paint = 0,
    Group = 1,
    Paper = 2,
}

impl LayerKind {
    pub fn from_i32(value: i32) -> Option<Self> {
        match value {
            0 => Some(Self::Paint),
            1 => Some(Self::Group),
            2 => Some(Self::Paper),
            _ => None,
        }
    }

    pub const fn as_i32(self) -> i32 {
        self as i32
    }
}

/// Serialized metadata for a layer (matches macOS `LayerInfo`).
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LayerInfo {
    #[serde(with = "uuid_upper")]
    pub id: Uuid,
    pub name: String,
    pub kind: LayerKind,
    #[serde(default = "default_true")]
    pub visible: bool,
    #[serde(default)]
    pub alpha_lock: bool,
    #[serde(default)]
    pub clipped: bool,
    #[serde(default = "default_opacity")]
    pub opacity: f32,
    #[serde(default)]
    pub blend: BlendMode,
    /// Group pass-through compositing (`pass` in PSD). Omitted when false so `.inkstone`
    /// manifests stay byte-compatible with InkStone macOS.
    #[serde(default, skip_serializing_if = "is_false")]
    pub pass_through: bool,
    #[serde(default, with = "uuid_vec_upper")]
    pub children: Vec<Uuid>,
}

const fn is_false(value: &bool) -> bool {
    !*value
}

const fn default_true() -> bool {
    true
}

const fn default_opacity() -> f32 {
    1.0
}

impl LayerInfo {
    pub fn new(name: impl Into<String>, kind: LayerKind) -> Self {
        Self {
            id: Uuid::new_v4(),
            name: name.into(),
            kind,
            visible: true,
            alpha_lock: false,
            clipped: false,
            opacity: 1.0,
            blend: BlendMode::Normal,
            pass_through: false,
            children: Vec::new(),
        }
    }
}

/// CPU representation of a layer mask plane.
///
/// Each mask tile encodes gray coverage `v` in RGBA8 as `0xFF_00_00_00 | (v * 0x01_01_01)`,
/// matching macOS `LayerMask.swift` and `.inkstone` v3 storage.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct LayerMaskData {
    pub background: u8,
    pub enabled: bool,
    pub tiles: HashMap<TileKey, TilePayload>,
}

impl LayerMaskData {
    pub fn new(background: u8) -> Self {
        Self {
            background,
            enabled: true,
            tiles: HashMap::new(),
        }
    }

    /// Stores a `TILE_SIDE * TILE_SIDE` 8-bit grayscale mask tile, omitting it if all
    /// samples match `self.background`.
    pub fn store_gray_tile(&mut self, key: TileKey, samples: &[u8]) -> IoResult<()> {
        let expected = (TILE_SIDE as usize) * (TILE_SIDE as usize);
        if samples.len() != expected {
            return Err(IoError::InvalidArg(format!(
                "expected {expected} mask samples, got {}",
                samples.len()
            )));
        }
        if samples.iter().all(|&v| v == self.background) {
            return Ok(());
        }
        let first = samples[0];
        if samples.iter().all(|&v| v == first) {
            let rgba = 0xFF00_0000u32 | (u32::from(first) * 0x0001_0101u32);
            self.tiles.insert(key, TilePayload::Solid(rgba));
            return Ok(());
        }
        let mut rgba_bytes = vec![0u8; TILE_BYTES];
        for (dst, &v) in rgba_bytes.chunks_exact_mut(4).zip(samples.iter()) {
            dst[0] = v;
            dst[1] = v;
            dst[2] = v;
            dst[3] = 255;
        }
        if let Some(payload) = TilePayload::from_tile_vec(rgba_bytes)? {
            self.tiles.insert(key, payload);
        }
        Ok(())
    }
}

/// CPU representation of a single layer and its optional mask.
#[derive(Debug, Clone, PartialEq)]
pub struct LayerData {
    pub info: LayerInfo,
    pub tiles: HashMap<TileKey, TilePayload>,
    pub layer_mask: Option<LayerMaskData>,
}

impl LayerData {
    pub fn new(info: LayerInfo) -> Self {
        Self {
            info,
            tiles: HashMap::new(),
            layer_mask: None,
        }
    }
}

/// Non-fatal downgrade or lossiness encountered while importing an external file (e.g. PSD).
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum ImportWarning {
    /// Layered PSD fell back to its baked compatibility composite image.
    PsdFlattenedFallback { reason: String },
    /// One or more PSD semantic features (text, smart objects, styles, fills, etc.) were
    /// rasterized or ignored during import.
    PsdSemanticDowngrade {
        text_layers: usize,
        smart_objects: usize,
        fill_layers: usize,
        adjustment_layers: usize,
        layer_styles: usize,
        vector_masks: usize,
    },
    /// One or more unsupported PSD blend modes were mapped to Normal.
    PsdUnknownBlendModes { count: usize, keys: Vec<String> },
}

/// Structured summary accompanying an imported `PaintingDocument`.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct ImportReport {
    pub warnings: Vec<ImportWarning>,
    /// True when document DPI was parsed from explicit file metadata; false when defaulted to 300 DPI.
    pub dpi_explicit: bool,
}

impl ImportReport {
    /// Formats a concise user-facing Chinese warning summary for UI notifications,
    /// returning `None` when import was lossless with respect to supported features.
    pub fn user_summary_zh(&self) -> Option<String> {
        if self.warnings.is_empty() {
            return None;
        }
        let mut parts = Vec::new();
        for warning in &self.warnings {
            match warning {
                ImportWarning::PsdFlattenedFallback { reason } => {
                    parts.push(format!("已按内嵌合成图导入（未保留图层：{reason}）"));
                }
                ImportWarning::PsdSemanticDowngrade {
                    text_layers,
                    smart_objects,
                    fill_layers,
                    adjustment_layers,
                    layer_styles,
                    vector_masks,
                } => {
                    if *text_layers > 0 {
                        parts.push(format!("{text_layers} 个文字图层已栅格化"));
                    }
                    if *smart_objects > 0 {
                        parts.push(format!("{smart_objects} 个智能对象已栅格化"));
                    }
                    if *fill_layers > 0 {
                        parts.push(format!("{fill_layers} 个填充图层已栅格化"));
                    }
                    if *adjustment_layers > 0 {
                        parts.push(format!("{adjustment_layers} 个调整图层已忽略"));
                    }
                    if *layer_styles > 0 {
                        parts.push(format!("{layer_styles} 个图层样式已忽略"));
                    }
                    if *vector_masks > 0 {
                        parts.push(format!("{vector_masks} 个矢量蒙版已忽略"));
                    }
                }
                ImportWarning::PsdUnknownBlendModes { count, .. } => {
                    if *count > 0 {
                        parts.push(format!("{count} 个不支持的混合模式已转为正常"));
                    }
                }
            }
        }
        if parts.is_empty() {
            None
        } else {
            Some(format!("PSD 导入提示：{}", parts.join("；")))
        }
    }
}

/// Combined result of importing an external document along with its structured `ImportReport`.
#[derive(Debug, Clone, PartialEq)]
pub struct ImportOutcome {
    pub document: PaintingDocument,
    pub report: ImportReport,
}

/// Pure-CPU document snapshot used for `.inkstone` serialization, PSD import, and image I/O.
#[derive(Debug, Clone, PartialEq)]
pub struct PaintingDocument {
    pub width: u32,
    pub height: u32,
    pub roots: Vec<Uuid>,
    pub layers: HashMap<Uuid, LayerData>,
    pub active: Uuid,
    pub color_space: CanvasColorSpace,
    pub dpi: u32,
}

impl PaintingDocument {
    /// Creates an empty document with an optional paper base layer and one paint layer.
    pub fn blank(
        width: u32,
        height: u32,
        with_paper: bool,
        color_space: CanvasColorSpace,
        dpi: u32,
    ) -> IoResult<Self> {
        if !(1..=MAX_CANVAS_SIDE).contains(&width) || !(1..=MAX_CANVAS_SIDE).contains(&height) {
            return Err(IoError::InvalidArg(format!(
                "canvas size {width}x{height} out of range (1..={MAX_CANVAS_SIDE})"
            )));
        }
        let paint = LayerData::new(LayerInfo::new("图层 1", LayerKind::Paint));
        let active = paint.info.id;
        let mut layers = HashMap::new();
        let mut roots = Vec::new();
        if with_paper {
            let paper = LayerData::new(LayerInfo::new("纸张", LayerKind::Paper));
            let paper_id = paper.info.id;
            layers.insert(paper_id, paper);
            roots.push(paper_id);
        }
        layers.insert(active, paint);
        roots.push(active);
        Ok(Self {
            width,
            height,
            roots,
            layers,
            active,
            color_space,
            dpi: dpi.max(1),
        })
    }

    #[inline]
    pub const fn tile_cols(&self) -> u32 {
        self.width.div_ceil(TILE_SIDE)
    }

    #[inline]
    pub const fn tile_rows(&self) -> u32 {
        self.height.div_ceil(TILE_SIDE)
    }

    pub fn has_masks(&self) -> bool {
        self.layers.values().any(|l| l.layer_mask.is_some())
    }

    /// Validates dimensions, layer count, opacity finiteness, group tree acyclicity, and tile bounds.
    pub fn validate(&self) -> IoResult<()> {
        if !(1..=MAX_CANVAS_SIDE).contains(&self.width)
            || !(1..=MAX_CANVAS_SIDE).contains(&self.height)
            || self.layers.is_empty()
            || self.layers.len() > MAX_LAYERS
        {
            return Err(IoError::Format("画布或图层数量超出范围。".into()));
        }
        for (id, layer) in &self.layers {
            if *id != layer.info.id
                || !layer.info.opacity.is_finite()
                || !(0.0..=1.0).contains(&layer.info.opacity)
                || (layer.info.kind != LayerKind::Group && !layer.info.children.is_empty())
                || (layer.info.kind != LayerKind::Group && layer.info.pass_through)
            {
                return Err(IoError::Format("图层数据无效。".into()));
            }
            if layer.layer_mask.is_some() && layer.info.kind == LayerKind::Paper {
                return Err(IoError::Format("蒙版所属图层无效。".into()));
            }
            if layer.info.kind != LayerKind::Paint && !layer.tiles.is_empty() {
                return Err(IoError::Format("画稿像素块无效。".into()));
            }
            let cols = self.tile_cols();
            let rows = self.tile_rows();
            for key in layer.tiles.keys() {
                if key.x >= cols || key.y >= rows {
                    return Err(IoError::Format("画稿像素块坐标超出画布范围。".into()));
                }
            }
            if let Some(mask) = &layer.layer_mask {
                for key in mask.tiles.keys() {
                    if key.x >= cols || key.y >= rows {
                        return Err(IoError::Format("画稿蒙版像素块坐标超出画布范围。".into()));
                    }
                }
            }
        }
        let mut seen = std::collections::HashSet::with_capacity(self.layers.len());
        fn visit(
            id: Uuid,
            depth: usize,
            layers: &HashMap<Uuid, LayerData>,
            seen: &mut std::collections::HashSet<Uuid>,
        ) -> IoResult<()> {
            if depth >= 128 {
                return Err(IoError::Format("图层组嵌套深度超出限制。".into()));
            }
            let layer = layers
                .get(&id)
                .ok_or_else(|| IoError::Format("缺少图层。".into()))?;
            if !seen.insert(id) {
                return Err(IoError::Format("图层组结构无效。".into()));
            }
            for &child in &layer.info.children {
                visit(child, depth + 1, layers, seen)?;
            }
            Ok(())
        }
        for &root in &self.roots {
            visit(root, 0, &self.layers, &mut seen)?;
        }
        if seen.len() != self.layers.len() || !seen.contains(&self.active) {
            return Err(IoError::Format("缺少图层。".into()));
        }
        Ok(())
    }
}

/// Brush family enum matching macOS `Brush` `Int` raw values (`0..=4`) and `InkBrushFamily`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(i32)]
pub enum BrushFamily {
    Hard = 0,
    Air = 1,
    #[default]
    Nineteen = 2,
    Bristle = 3,
    Pencil = 4,
}

impl BrushFamily {
    pub fn from_i32(v: i32) -> Option<Self> {
        match v {
            0 => Some(Self::Hard),
            1 => Some(Self::Air),
            2 => Some(Self::Nineteen),
            3 => Some(Self::Bristle),
            4 => Some(Self::Pencil),
            _ => None,
        }
    }

    pub const fn title(self) -> &'static str {
        match self {
            Self::Hard => "硬边圆",
            Self::Air => "喷枪",
            Self::Nineteen => "19 号笔刷",
            Self::Bristle => "实感鬃毛",
            Self::Pencil => "石墨铅笔",
        }
    }

    pub const fn default_size(self) -> f32 {
        match self {
            Self::Hard => 36.0,
            Self::Air => 128.0,
            Self::Nineteen => 19.0,
            Self::Bristle => 64.0,
            Self::Pencil => 8.0,
        }
    }
}

impl Serialize for BrushFamily {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        serializer.serialize_i32(*self as i32)
    }
}

impl<'de> Deserialize<'de> for BrushFamily {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        let v = i32::deserialize(deserializer)?;
        Self::from_i32(v).ok_or_else(|| serde::de::Error::custom(format!("invalid brush family {v}")))
    }
}

/// Brush tip shape matching macOS `BrushTipShape` `Int` raw values (`0..=4`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(i32)]
pub enum BrushTipShape {
    #[default]
    Round = 0,
    Flat = 1,
    Bristle = 2,
    Grain = 3,
    ObtuseTriangle = 4,
}

impl BrushTipShape {
    pub fn from_i32(v: i32) -> Option<Self> {
        match v {
            0 => Some(Self::Round),
            1 => Some(Self::Flat),
            2 => Some(Self::Bristle),
            3 => Some(Self::Grain),
            4 => Some(Self::ObtuseTriangle),
            _ => None,
        }
    }
}

impl Serialize for BrushTipShape {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        serializer.serialize_i32(*self as i32)
    }
}

impl<'de> Deserialize<'de> for BrushTipShape {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        let v = i32::deserialize(deserializer)?;
        Self::from_i32(v).ok_or_else(|| serde::de::Error::custom(format!("invalid tip shape {v}")))
    }
}

/// Charcoal grain parameters matching macOS `CharcoalGrain`.
#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize)]
pub struct CharcoalGrain {
    pub intensity: f32,
    pub size: f32,
}

impl Default for CharcoalGrain {
    fn default() -> Self {
        Self {
            intensity: 0.94,
            size: 1.0,
        }
    }
}

/// Brush profile matching macOS `BrushProfile` JSON layout.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BrushProfile {
    pub tip_shape: BrushTipShape,
    pub hardness: f32,
    pub roundness: f32,
    pub angle: f32,
    pub follow_direction: bool,
    pub spacing: f32,
    pub flow: f32,
    pub pressure_size_enabled: bool,
    pub size_pressure_min: f32,
    pub size_pressure_curve: f32,
    pub pressure_flow_enabled: bool,
    pub flow_pressure_min: f32,
    pub flow_pressure_curve: f32,
    pub tilt_enabled: bool,
    pub smoothing: f32,
    #[serde(default)]
    pub prediction_ms: u8,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub charcoal_grain: Option<CharcoalGrain>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub opacity_uses_pressure: Option<bool>,
}

impl BrushProfile {
    pub fn default_for(brush: BrushFamily) -> Self {
        match brush {
            BrushFamily::Hard => Self {
                tip_shape: BrushTipShape::Round,
                hardness: 1.0,
                roundness: 1.0,
                angle: 0.0,
                follow_direction: false,
                spacing: 0.10,
                flow: 0.94,
                pressure_size_enabled: true,
                size_pressure_min: 0.16,
                size_pressure_curve: 0.68,
                pressure_flow_enabled: false,
                flow_pressure_min: 1.0,
                flow_pressure_curve: 1.0,
                tilt_enabled: false,
                smoothing: 0.0,
                prediction_ms: 0,
                charcoal_grain: None,
                opacity_uses_pressure: None,
            },
            BrushFamily::Air => Self {
                tip_shape: BrushTipShape::Round,
                hardness: 0.0,
                roundness: 1.0,
                angle: 0.0,
                follow_direction: false,
                spacing: 0.08,
                flow: 0.50,
                pressure_size_enabled: true,
                size_pressure_min: 0.80,
                size_pressure_curve: 1.0,
                pressure_flow_enabled: true,
                flow_pressure_min: 0.02,
                flow_pressure_curve: 1.25,
                tilt_enabled: false,
                smoothing: 0.0,
                prediction_ms: 0,
                charcoal_grain: None,
                opacity_uses_pressure: None,
            },
            BrushFamily::Nineteen => Self {
                tip_shape: BrushTipShape::ObtuseTriangle,
                hardness: 0.92,
                roundness: 0.48,
                angle: -18.0,
                follow_direction: false,
                spacing: 0.10,
                flow: 0.94,
                pressure_size_enabled: true,
                size_pressure_min: 0.38,
                size_pressure_curve: 0.73,
                pressure_flow_enabled: true,
                flow_pressure_min: 0.10,
                flow_pressure_curve: 0.95,
                tilt_enabled: false,
                smoothing: 0.0,
                prediction_ms: 0,
                charcoal_grain: None,
                opacity_uses_pressure: None,
            },
            BrushFamily::Bristle => Self {
                tip_shape: BrushTipShape::Bristle,
                hardness: 0.88,
                roundness: 0.60,
                angle: 0.0,
                follow_direction: true,
                spacing: 0.10,
                flow: 0.52,
                pressure_size_enabled: true,
                size_pressure_min: 0.48,
                size_pressure_curve: 1.0,
                pressure_flow_enabled: true,
                flow_pressure_min: 0.33,
                flow_pressure_curve: 1.0,
                tilt_enabled: true,
                smoothing: 0.0,
                prediction_ms: 0,
                charcoal_grain: None,
                opacity_uses_pressure: None,
            },
            BrushFamily::Pencil => Self {
                tip_shape: BrushTipShape::Grain,
                hardness: 0.78,
                roundness: 0.85,
                angle: 0.0,
                follow_direction: true,
                spacing: 0.105,
                flow: 0.45,
                pressure_size_enabled: true,
                size_pressure_min: 0.32,
                size_pressure_curve: 0.74,
                pressure_flow_enabled: true,
                flow_pressure_min: 0.24,
                flow_pressure_curve: 1.0,
                tilt_enabled: true,
                smoothing: 0.0,
                prediction_ms: 0,
                charcoal_grain: None,
                opacity_uses_pressure: None,
            },
        }
    }
}

/// Eraser settings matching macOS `EraserSettings`.
#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct EraserSettings {
    pub size: f32,
    pub opacity: f32,
    pub hardness: f32,
    pub pressure_size_enabled: bool,
    pub pressure_opacity_enabled: bool,
}

impl Default for EraserSettings {
    fn default() -> Self {
        Self {
            size: 52.0,
            opacity: 1.0,
            hardness: 1.0,
            pressure_size_enabled: true,
            pressure_opacity_enabled: false,
        }
    }
}

/// RGB color matching macOS `InkColor` JSON (`{ r, g, b }`).
#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize)]
pub struct RgbColor {
    pub r: f32,
    pub g: f32,
    pub b: f32,
}

impl RgbColor {
    pub const fn new(r: f32, g: f32, b: f32) -> Self {
        Self { r, g, b }
    }

    pub fn from_hex(hex: u32) -> Self {
        Self {
            r: ((hex >> 16) & 0xFF) as f32 / 255.0,
            g: ((hex >> 8) & 0xFF) as f32 / 255.0,
            b: (hex & 0xFF) as f32 / 255.0,
        }
    }
}

/// Brush preset group matching macOS `BrushPresetGroup` (`"painting"`, `"sketching"`, `"texture"`, `"custom"`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum BrushPresetGroup {
    #[default]
    Painting = 0,
    Sketching = 1,
    Texture = 2,
    Custom = 3,
}

impl BrushPresetGroup {
    pub const fn title_zh(self) -> &'static str {
        match self {
            Self::Painting => "厚涂",
            Self::Sketching => "素描",
            Self::Texture => "质感",
            Self::Custom => "自定义",
        }
    }
}

/// Brush preset recipe matching macOS `BrushRecipe`.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct BrushRecipe {
    pub brush: BrushFamily,
    pub profile: BrushProfile,
    pub size: f32,
    pub opacity: f32,
    pub pigment: bool,
}

/// Brush preset entry matching macOS `BrushPreset`.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct BrushPreset {
    pub id: String,
    pub title: String,
    pub group: BrushPresetGroup,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub folder: String,
    pub recipe: BrushRecipe,
}
