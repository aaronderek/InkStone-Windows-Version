//! Core geometry, document metadata, brush/tool enums, and GPU parameter layouts.
//! Ported from `Types.swift` and `GPU.swift` with exact numeric parity to `inkstone_core.h`.

use bytemuck::{Pod, Zeroable};
use serde::{Deserialize, Serialize};
use uuid::Uuid;

use crate::color::InkColor;

pub const TILE_SIDE: i32 = 256;
pub const TILE_SIDE_U32: u32 = 256;
pub const TILE_BYTES: usize = 256 * 256 * 4;
pub const MAX_CANVAS_SIDE: u32 = 8192;

#[inline]
pub fn clamp_f32(v: f32, lo: f32, hi: f32) -> f32 {
    v.max(lo).min(hi)
}

#[inline]
pub fn clamp_f64(v: f64, lo: f64, hi: f64) -> f64 {
    v.max(lo).min(hi)
}

#[inline]
pub fn clamp_i32(v: i32, lo: i32, hi: i32) -> i32 {
    v.max(lo).min(hi)
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord, Serialize, Deserialize)]
pub struct TileKey {
    pub x: i32,
    pub y: i32,
}

impl TileKey {
    #[inline]
    pub const fn new(x: i32, y: i32) -> Self {
        Self { x, y }
    }

    #[inline]
    pub fn rect(self) -> RectF {
        RectF::new(
            (self.x * TILE_SIDE) as f32,
            (self.y * TILE_SIDE) as f32,
            TILE_SIDE as f32,
            TILE_SIDE as f32,
        )
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Default, Serialize, Deserialize)]
pub struct PointF {
    pub x: f32,
    pub y: f32,
}

impl PointF {
    pub const ZERO: Self = Self { x: 0.0, y: 0.0 };

    #[inline]
    pub const fn new(x: f32, y: f32) -> Self {
        Self { x, y }
    }

    #[inline]
    pub fn distance(self, other: Self) -> f32 {
        (other.x - self.x).hypot(other.y - self.y)
    }

    #[inline]
    pub fn applying(self, t: &Affine2D) -> Self {
        Self {
            x: t.a * self.x + t.c * self.y + t.tx,
            y: t.b * self.x + t.d * self.y + t.ty,
        }
    }
}

/// Axis-aligned rectangle in document pixel space.
/// An empty/null rectangle has `width <= 0.0 || height <= 0.0`.
#[derive(Debug, Clone, Copy, PartialEq, Default, Serialize, Deserialize)]
pub struct RectF {
    pub x: f32,
    pub y: f32,
    pub width: f32,
    pub height: f32,
}

impl RectF {
    pub const NULL: Self = Self {
        x: 0.0,
        y: 0.0,
        width: 0.0,
        height: 0.0,
    };

    #[inline]
    pub const fn new(x: f32, y: f32, width: f32, height: f32) -> Self {
        Self {
            x,
            y,
            width,
            height,
        }
    }

    #[inline]
    pub fn from_edges(min_x: f32, min_y: f32, max_x: f32, max_y: f32) -> Self {
        if max_x <= min_x || max_y <= min_y {
            Self::NULL
        } else {
            Self {
                x: min_x,
                y: min_y,
                width: max_x - min_x,
                height: max_y - min_y,
            }
        }
    }

    #[inline]
    pub fn is_empty(self) -> bool {
        !self.x.is_finite()
            || !self.y.is_finite()
            || !self.width.is_finite()
            || !self.height.is_finite()
            || self.width <= 0.0
            || self.height <= 0.0
    }

    #[inline]
    pub fn min_x(self) -> f32 {
        self.x
    }

    #[inline]
    pub fn min_y(self) -> f32 {
        self.y
    }

    #[inline]
    pub fn max_x(self) -> f32 {
        self.x + self.width
    }

    #[inline]
    pub fn max_y(self) -> f32 {
        self.y + self.height
    }

    #[inline]
    pub fn center(self) -> PointF {
        PointF::new(self.x + self.width * 0.5, self.y + self.height * 0.5)
    }

    #[inline]
    pub fn contains_point(self, p: PointF) -> bool {
        !self.is_empty()
            && p.x >= self.x
            && p.y >= self.y
            && p.x < self.x + self.width
            && p.y < self.y + self.height
    }

    #[inline]
    pub fn contains_rect(self, other: Self) -> bool {
        if other.is_empty() {
            return true;
        }
        !self.is_empty()
            && other.min_x() >= self.min_x()
            && other.min_y() >= self.min_y()
            && other.max_x() <= self.max_x()
            && other.max_y() <= self.max_y()
    }

    #[inline]
    pub fn intersects(self, other: Self) -> bool {
        !self.intersection(other).is_empty()
    }

    #[inline]
    pub fn intersection(self, other: Self) -> Self {
        if self.is_empty() || other.is_empty() {
            return Self::NULL;
        }
        let x0 = self.min_x().max(other.min_x());
        let y0 = self.min_y().max(other.min_y());
        let x1 = self.max_x().min(other.max_x());
        let y1 = self.max_y().min(other.max_y());
        Self::from_edges(x0, y0, x1, y1)
    }

    #[inline]
    pub fn union(self, other: Self) -> Self {
        if self.is_empty() {
            return other;
        }
        if other.is_empty() {
            return self;
        }
        let x0 = self.min_x().min(other.min_x());
        let y0 = self.min_y().min(other.min_y());
        let x1 = self.max_x().max(other.max_x());
        let y1 = self.max_y().max(other.max_y());
        Self::from_edges(x0, y0, x1, y1)
    }

    #[inline]
    pub fn inset(self, dx: f32, dy: f32) -> Self {
        if self.is_empty() {
            return Self::NULL;
        }
        Self::from_edges(
            self.min_x() + dx,
            self.min_y() + dy,
            self.max_x() - dx,
            self.max_y() - dy,
        )
    }

    #[inline]
    pub fn offset(self, dx: f32, dy: f32) -> Self {
        if self.is_empty() {
            return Self::NULL;
        }
        Self::new(self.x + dx, self.y + dy, self.width, self.height)
    }

    #[inline]
    pub fn integral(self) -> Self {
        if self.is_empty() {
            return Self::NULL;
        }
        let x0 = self.min_x().floor();
        let y0 = self.min_y().floor();
        let x1 = self.max_x().ceil();
        let y1 = self.max_y().ceil();
        Self::from_edges(x0, y0, x1, y1)
    }

    pub fn applying(self, t: &Affine2D) -> Self {
        if self.is_empty() {
            return Self::NULL;
        }
        let corners = [
            PointF::new(self.min_x(), self.min_y()).applying(t),
            PointF::new(self.max_x(), self.min_y()).applying(t),
            PointF::new(self.max_x(), self.max_y()).applying(t),
            PointF::new(self.min_x(), self.max_y()).applying(t),
        ];
        let mut min_x = f32::INFINITY;
        let mut min_y = f32::INFINITY;
        let mut max_x = f32::NEG_INFINITY;
        let mut max_y = f32::NEG_INFINITY;
        for c in corners {
            min_x = min_x.min(c.x);
            min_y = min_y.min(c.y);
            max_x = max_x.max(c.x);
            max_y = max_y.max(c.y);
        }
        Self::from_edges(min_x, min_y, max_x, max_y)
    }
}

/// Exact port of `keys(in box: CGRect, canvas: CGRect) -> [TileKey]`.
pub fn tile_keys_in_rect(region: RectF, canvas: RectF) -> Vec<TileKey> {
    let r = region.integral().intersection(canvas);
    if r.is_empty() {
        return Vec::new();
    }
    let min_x = r.min_x() as i32;
    let max_x = r.max_x() as i32;
    let min_y = r.min_y() as i32;
    let max_y = r.max_y() as i32;
    if max_x <= min_x || max_y <= min_y {
        return Vec::new();
    }
    let xl = min_x.div_euclid(TILE_SIDE);
    let xr = (max_x - 1).div_euclid(TILE_SIDE);
    let yt = min_y.div_euclid(TILE_SIDE);
    let yb = (max_y - 1).div_euclid(TILE_SIDE);
    let mut out = Vec::with_capacity(((xr - xl + 1) * (yb - yt + 1)) as usize);
    for y in yt..=yb {
        for x in xl..=xr {
            out.push(TileKey::new(x, y));
        }
    }
    out
}

/// 2D affine transform matching `CGAffineTransform` and `InkAffineTransform`:
/// `x' = a * x + c * y + tx`
/// `y' = b * x + d * y + ty`
#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize)]
pub struct Affine2D {
    pub a: f32,
    pub b: f32,
    pub c: f32,
    pub d: f32,
    pub tx: f32,
    pub ty: f32,
}

impl Default for Affine2D {
    fn default() -> Self {
        Self::IDENTITY
    }
}

impl Affine2D {
    pub const IDENTITY: Self = Self {
        a: 1.0,
        b: 0.0,
        c: 0.0,
        d: 1.0,
        tx: 0.0,
        ty: 0.0,
    };

    #[inline]
    pub const fn new(a: f32, b: f32, c: f32, d: f32, tx: f32, ty: f32) -> Self {
        Self { a, b, c, d, tx, ty }
    }

    #[inline]
    pub const fn translation(tx: f32, ty: f32) -> Self {
        Self {
            a: 1.0,
            b: 0.0,
            c: 0.0,
            d: 1.0,
            tx,
            ty,
        }
    }

    #[inline]
    pub const fn scale(sx: f32, sy: f32) -> Self {
        Self {
            a: sx,
            b: 0.0,
            c: 0.0,
            d: sy,
            tx: 0.0,
            ty: 0.0,
        }
    }

    #[inline]
    pub fn rotation(angle_rad: f32) -> Self {
        let (s, c) = angle_rad.sin_cos();
        Self {
            a: c,
            b: s,
            c: -s,
            d: c,
            tx: 0.0,
            ty: 0.0,
        }
    }

    #[inline]
    pub fn is_identity(&self) -> bool {
        (self.a - 1.0).abs() < 1e-6
            && self.b.abs() < 1e-6
            && self.c.abs() < 1e-6
            && (self.d - 1.0).abs() < 1e-6
            && self.tx.abs() < 1e-6
            && self.ty.abs() < 1e-6
    }

    #[inline]
    pub fn is_finite(&self) -> bool {
        self.a.is_finite()
            && self.b.is_finite()
            && self.c.is_finite()
            && self.d.is_finite()
            && self.tx.is_finite()
            && self.ty.is_finite()
    }

    #[inline]
    pub fn determinant(&self) -> f32 {
        self.a * self.d - self.b * self.c
    }

    /// Concatenates `self` followed by `next`: applies `self` first, then `next`,
    /// matching CoreGraphics `self.concatenating(next)`.
    #[inline]
    pub fn concatenating(&self, next: &Self) -> Self {
        Self {
            a: self.a * next.a + self.b * next.c,
            b: self.a * next.b + self.b * next.d,
            c: self.c * next.a + self.d * next.c,
            d: self.c * next.b + self.d * next.d,
            tx: self.tx * next.a + self.ty * next.c + next.tx,
            ty: self.tx * next.b + self.ty * next.d + next.ty,
        }
    }

    #[inline]
    pub fn inverted(&self) -> Option<Self> {
        let det = (self.a as f64) * (self.d as f64) - (self.b as f64) * (self.c as f64);
        if det.abs() <= 1e-10 {
            return None;
        }
        let inv = 1.0 / det;
        let a = (self.d as f64) * inv;
        let b = -(self.b as f64) * inv;
        let c = -(self.c as f64) * inv;
        let d = (self.a as f64) * inv;
        let tx = -((self.tx as f64) * a + (self.ty as f64) * c);
        let ty = -((self.tx as f64) * b + (self.ty as f64) * d);
        Some(Self {
            a: a as f32,
            b: b as f32,
            c: c as f32,
            d: d as f32,
            tx: tx as f32,
            ty: ty as f32,
        })
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default, Serialize, Deserialize)]
#[repr(i32)]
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
    pub const ALL: [Self; 3] = [Self::SRgb, Self::DisplayP3, Self::AdobeRgb];

    pub fn from_i32(v: i32) -> Option<Self> {
        match v {
            0 => Some(Self::SRgb),
            1 => Some(Self::DisplayP3),
            2 => Some(Self::AdobeRgb),
            _ => None,
        }
    }

    pub fn title(self) -> &'static str {
        match self {
            Self::SRgb => "sRGB",
            Self::DisplayP3 => "Display P3",
            Self::AdobeRgb => "Adobe RGB (1998)",
        }
    }

    pub fn subtitle(self) -> &'static str {
        match self {
            Self::SRgb => "标准网页与通用显示",
            Self::DisplayP3 => "广色域显示器",
            Self::AdobeRgb => "印刷与专业摄影广色域",
        }
    }

    pub fn shader_code(self) -> f32 {
        match self {
            Self::SRgb => 0.0,
            Self::DisplayP3 => 1.0,
            Self::AdobeRgb => 2.0,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default, Serialize, Deserialize)]
#[repr(i32)]
pub enum Blend {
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

impl Blend {
    pub const ALL: [Self; 13] = [
        Self::Normal,
        Self::Multiply,
        Self::Screen,
        Self::Overlay,
        Self::SoftLight,
        Self::HardLight,
        Self::Darken,
        Self::Lighten,
        Self::Dodge,
        Self::Burn,
        Self::Difference,
        Self::Exclusion,
        Self::Add,
    ];

    pub fn from_i32(v: i32) -> Option<Self> {
        match v {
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

    pub fn title(self) -> &'static str {
        const TITLES: [&str; 13] = [
            "正常",
            "正片叠底",
            "滤色",
            "叠加",
            "柔光",
            "强光",
            "变暗",
            "变亮",
            "颜色减淡",
            "颜色加深",
            "差值",
            "排除",
            "线性减淡",
        ];
        TITLES[self as usize]
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
#[repr(i32)]
pub enum LayerKind {
    Paint = 0,
    Group = 1,
    Paper = 2,
}

impl LayerKind {
    pub fn from_i32(v: i32) -> Option<Self> {
        match v {
            0 => Some(Self::Paint),
            1 => Some(Self::Group),
            2 => Some(Self::Paper),
            _ => None,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct LayerInfo {
    pub id: Uuid,
    pub name: String,
    pub kind: LayerKind,
    pub visible: bool,
    pub alpha_lock: bool,
    pub clipped: bool,
    pub opacity: f32,
    pub blend: Blend,
    #[serde(default)]
    pub pass_through: bool,
    pub children: Vec<Uuid>,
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
            blend: Blend::Normal,
            pass_through: false,
            children: Vec::new(),
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default, Serialize, Deserialize)]
#[repr(i32)]
pub enum Tool {
    #[default]
    Brush = 0,
    Smudge = 1,
    Eraser = 2,
    Willow = 3,
    Bucket = 4,
    Gradient = 5,
    Picker = 6,
    Lasso = 7,
    Wand = 8,
    Move = 9,
    Transform = 10,
    Hand = 11,
    Zoom = 12,
    Liquify = 13,
}

impl Tool {
    pub const ALL: [Self; 14] = [
        Self::Brush,
        Self::Smudge,
        Self::Eraser,
        Self::Willow,
        Self::Bucket,
        Self::Gradient,
        Self::Picker,
        Self::Lasso,
        Self::Wand,
        Self::Move,
        Self::Transform,
        Self::Hand,
        Self::Zoom,
        Self::Liquify,
    ];

    pub fn from_i32(v: i32) -> Option<Self> {
        match v {
            0 => Some(Self::Brush),
            1 => Some(Self::Smudge),
            2 => Some(Self::Eraser),
            3 => Some(Self::Willow),
            4 => Some(Self::Bucket),
            5 => Some(Self::Gradient),
            6 => Some(Self::Picker),
            7 => Some(Self::Lasso),
            8 => Some(Self::Wand),
            9 => Some(Self::Move),
            10 => Some(Self::Transform),
            11 => Some(Self::Hand),
            12 => Some(Self::Zoom),
            13 => Some(Self::Liquify),
            _ => None,
        }
    }

    pub fn title(self) -> &'static str {
        match self {
            Self::Brush => "画笔",
            Self::Smudge => "涂抹",
            Self::Eraser => "橡皮擦",
            Self::Willow => "柳叶笔",
            Self::Bucket => "油漆桶",
            Self::Gradient => "渐变",
            Self::Picker => "吸管",
            Self::Lasso => "套索",
            Self::Wand => "魔棒",
            Self::Move => "移动",
            Self::Transform => "自由变换",
            Self::Hand => "抓手",
            Self::Zoom => "缩放",
            Self::Liquify => "液化",
        }
    }

    pub fn is_brush_stroke(self) -> bool {
        matches!(self, Self::Brush | Self::Eraser)
    }

    pub fn is_fill_tool(self) -> bool {
        matches!(self, Self::Bucket | Self::Gradient)
    }

    pub fn has_selection_commands(self) -> bool {
        matches!(self, Self::Lasso | Self::Wand)
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
#[repr(i32)]
pub enum TransparentSlot {
    #[default]
    None = 0,
    Foreground = 1,
    Background = 2,
}

impl TransparentSlot {
    pub fn from_i32(v: i32) -> Option<Self> {
        match v {
            0 => Some(Self::None),
            1 => Some(Self::Foreground),
            2 => Some(Self::Background),
            _ => None,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
#[repr(i32)]
pub enum EyedropperSampleSource {
    #[default]
    AllLayers = 0,
    CurrentLayer = 1,
}

impl EyedropperSampleSource {
    pub fn from_i32(v: i32) -> Option<Self> {
        match v {
            0 => Some(Self::AllLayers),
            1 => Some(Self::CurrentLayer),
            _ => None,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default, Serialize, Deserialize)]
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
    pub const ALL: [Self; 5] = [
        Self::Hard,
        Self::Air,
        Self::Nineteen,
        Self::Bristle,
        Self::Pencil,
    ];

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

    pub fn title(self) -> &'static str {
        match self {
            Self::Hard => "硬边圆",
            Self::Air => "喷枪",
            Self::Nineteen => "19 号笔刷",
            Self::Bristle => "实感鬃毛",
            Self::Pencil => "石墨铅笔",
        }
    }

    pub fn default_size(self) -> f32 {
        match self {
            Self::Hard => 36.0,
            Self::Air => 128.0,
            Self::Nineteen => 19.0,
            Self::Bristle => 64.0,
            Self::Pencil => 8.0,
        }
    }

    pub fn default_spacing(self) -> f32 {
        match self {
            Self::Hard => 0.10,
            Self::Air => 0.08,
            Self::Nineteen => 0.12,
            Self::Bristle => 0.10,
            Self::Pencil => 0.105,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default, Serialize, Deserialize)]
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
    pub const ALL: [Self; 5] = [
        Self::Round,
        Self::Flat,
        Self::Bristle,
        Self::Grain,
        Self::ObtuseTriangle,
    ];

    /// Same vertices and corner radius as Metal/HLSL `roundedTriangleDistance`.
    pub const OBTUSE_TRIANGLE_VERTICES: [(f32, f32); 3] =
        [(-0.83, 0.55), (0.84, 0.39), (0.25, -0.71)];
    pub const OBTUSE_TRIANGLE_CORNER_RADIUS: f32 = 0.11;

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

    pub fn title(self) -> &'static str {
        match self {
            Self::Round => "圆形",
            Self::Flat => "扁平",
            Self::Bristle => "鬃毛",
            Self::Grain => "炭笔颗粒",
            Self::ObtuseTriangle => "钝三角",
        }
    }
}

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

#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize)]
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
    pub pressure_opacity_enabled: bool,
    pub tilt_enabled: bool,
    pub smoothing: f32,
    #[serde(default)]
    pub prediction_ms: u8,
    pub grain: CharcoalGrain,
}

impl BrushProfile {
    #[inline]
    pub fn uses_pencil_tilt(&self, brush: BrushFamily) -> bool {
        brush == BrushFamily::Pencil || self.tip_shape == BrushTipShape::Grain
    }

    #[inline]
    pub fn tilt_direction(&self, tilt: [f32; 2], brush: BrushFamily) -> Option<f32> {
        if !(self.follow_direction || self.tilt_enabled) {
            return None;
        }
        let minimum = if self.uses_pencil_tilt(brush) {
            0.08
        } else {
            0.18
        };
        if tilt[0].hypot(tilt[1]) > minimum {
            Some(tilt[1].atan2(tilt[0]))
        } else {
            None
        }
    }

    #[inline]
    pub fn tip_scale(&self, brush: BrushFamily, pressure: f32, tilt: [f32; 2]) -> (f32, f32) {
        let mut width = if self.pressure_size_enabled {
            self.size_pressure_min
                + (1.0 - self.size_pressure_min) * pressure.powf(self.size_pressure_curve)
        } else {
            1.0
        };
        let mut aspect = self.roundness;
        if self.tip_shape == BrushTipShape::Bristle && self.pressure_size_enabled {
            aspect *= 0.76 + 0.24 * pressure.sqrt();
        }
        if self.tilt_enabled && self.uses_pencil_tilt(brush) {
            let amount = tilt[0].hypot(tilt[1]).min(1.0);
            width *= 1.0 + 1.45 * amount;
            aspect *= 1.0 - 0.65 * amount;
        }
        (width, clamp_f32(aspect, 0.10, 1.0))
    }

    pub fn default_profile(brush: BrushFamily) -> Self {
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
                pressure_opacity_enabled: false,
                tilt_enabled: false,
                smoothing: 0.0,
                prediction_ms: 0,
                grain: CharcoalGrain::default(),
            },
            BrushFamily::Air => Self {
                tip_shape: BrushTipShape::Round,
                hardness: 0.0,
                roundness: 1.0,
                angle: 0.0,
                follow_direction: false,
                spacing: brush.default_spacing(),
                flow: 0.50,
                pressure_size_enabled: true,
                size_pressure_min: 0.80,
                size_pressure_curve: 1.0,
                pressure_flow_enabled: true,
                flow_pressure_min: 0.02,
                flow_pressure_curve: 1.25,
                pressure_opacity_enabled: false,
                tilt_enabled: false,
                smoothing: 0.0,
                prediction_ms: 0,
                grain: CharcoalGrain::default(),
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
                pressure_opacity_enabled: false,
                tilt_enabled: false,
                smoothing: 0.0,
                prediction_ms: 0,
                grain: CharcoalGrain::default(),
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
                pressure_opacity_enabled: false,
                tilt_enabled: true,
                smoothing: 0.0,
                prediction_ms: 0,
                grain: CharcoalGrain::default(),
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
                pressure_opacity_enabled: false,
                tilt_enabled: true,
                smoothing: 0.0,
                prediction_ms: 0,
                grain: CharcoalGrain::default(),
            },
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize)]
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

impl EraserSettings {
    pub fn to_eraser_profile(&self) -> BrushProfile {
        let mut p = BrushProfile::default_profile(BrushFamily::Hard);
        p.hardness = clamp_f32(self.hardness, 0.0, 1.0);
        p.pressure_size_enabled = self.pressure_size_enabled;
        p.pressure_opacity_enabled = self.pressure_opacity_enabled;
        p
    }

    pub fn applying_to(&self, settings: &BrushSettings) -> BrushSettings {
        let mut out = settings.clone();
        let profile = self.to_eraser_profile();
        out.brush = BrushFamily::Hard;
        out.size = clamp_f32(self.size, 1.0, 512.0);
        out.opacity = clamp_f32(self.opacity, 0.0, 1.0);
        out.profiles[BrushFamily::Hard as usize] = profile;
        out.eraser_profile = profile;
        out
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize)]
pub struct WandOptions {
    pub tolerance: i32,
    pub contiguous: bool,
    pub sample_all_layers: bool,
    pub anti_alias: bool,
    pub feather: f32,
    pub expand: i32,
}

impl Default for WandOptions {
    fn default() -> Self {
        Self {
            tolerance: 32,
            contiguous: true,
            sample_all_layers: true,
            anti_alias: true,
            feather: 0.0,
            expand: 0,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct BrushSettings {
    pub brush: BrushFamily,
    pub size: f32,
    pub opacity: f32,
    pub pigment: bool,
    pub strength: f32,
    pub drag: f32,
    pub axis_lock: bool,
    pub smudge_dither: bool,
    pub tolerance: i32,
    pub color: InkColor,
    pub profiles: [BrushProfile; 5],
    pub eraser_profile: BrushProfile,
    pub wand: WandOptions,
    pub bucket: WandOptions,
}

impl Default for BrushSettings {
    fn default() -> Self {
        Self {
            brush: BrushFamily::Nineteen,
            size: BrushFamily::Nineteen.default_size(),
            opacity: 1.0,
            pigment: true,
            strength: 0.62,
            drag: 0.14,
            axis_lock: true,
            smudge_dither: false,
            tolerance: 32,
            color: InkColor::from_hex(0x364d56),
            profiles: [
                BrushProfile::default_profile(BrushFamily::Hard),
                BrushProfile::default_profile(BrushFamily::Air),
                BrushProfile::default_profile(BrushFamily::Nineteen),
                BrushProfile::default_profile(BrushFamily::Bristle),
                BrushProfile::default_profile(BrushFamily::Pencil),
            ],
            eraser_profile: BrushProfile::default_profile(BrushFamily::Hard),
            wand: WandOptions::default(),
            bucket: WandOptions {
                tolerance: 24,
                ..WandOptions::default()
            },
        }
    }
}

impl BrushSettings {
    #[inline]
    pub fn profile(&self) -> BrushProfile {
        self.profiles[self.brush as usize]
    }

    #[inline]
    pub fn profile_mut(&mut self) -> &mut BrushProfile {
        &mut self.profiles[self.brush as usize]
    }

    #[inline]
    pub fn set_profile(&mut self, profile: BrushProfile) {
        self.profiles[self.brush as usize] = profile;
    }

    #[inline]
    pub fn profile_for(&self, family: BrushFamily) -> BrushProfile {
        self.profiles[family as usize]
    }

    #[inline]
    pub fn set_profile_for(&mut self, family: BrushFamily, profile: BrushProfile) {
        self.profiles[family as usize] = profile;
    }

    #[inline]
    pub fn stroke_profile(&self, _tool: Tool) -> BrushProfile {
        self.profile()
    }

    /// Default brush-library eraser recipe (`hard-round`, size 52, flow 0.94, hardness 1.0).
    pub fn default_eraser_settings() -> Self {
        EraserSettings::default().applying_to(&Self::default())
    }
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct Sample {
    pub point: PointF,
    pub pressure: f32,
    pub tilt: [f32; 2],
    pub time: f64,
    pub roll: f32,
    pub is_eraser: bool,
}

impl Sample {
    pub fn new(x: f32, y: f32, pressure: f32, tilt_x: f32, tilt_y: f32, time: f64) -> Self {
        Self {
            point: PointF::new(x, y),
            pressure,
            tilt: [tilt_x, tilt_y],
            time,
            roll: 0.0,
            is_eraser: false,
        }
    }
}

/// GPU-ready dab structure matching Metal/HLSL `struct Dab` (48 bytes).
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Default, Pod, Zeroable)]
pub struct Dab {
    pub shape: [f32; 4],    // center.x, center.y, radius, pressure
    pub dynamics: [f32; 4], // angle, tip aspect, deposit/flow, hardness
    pub grain_phase: u32,
    pub bristle_travel: f32,
    pub bristle_direction: f32,
    pub _pad: u32,
}

impl Dab {
    #[inline]
    pub fn bounds(&self, tool: Tool) -> RectF {
        let r = if tool == Tool::Smudge {
            self.shape[2]
        } else {
            self.shape[2] * 1.35 + 2.0
        };
        RectF::new(self.shape[0] - r, self.shape[1] - r, r * 2.0, r * 2.0).integral()
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
#[repr(i32)]
pub enum WillowMode {
    Fill = 0,
    Erase = 1,
}

impl WillowMode {
    pub fn from_i32(v: i32) -> Option<Self> {
        match v {
            0 => Some(Self::Fill),
            1 => Some(Self::Erase),
            _ => None,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
#[repr(i32)]
pub enum MaskOp {
    Replace = 0,
    Add = 1,
    Subtract = 2,
    Intersect = 3,
}

impl MaskOp {
    pub fn from_i32(v: i32) -> Option<Self> {
        match v {
            0 => Some(Self::Replace),
            1 => Some(Self::Add),
            2 => Some(Self::Subtract),
            3 => Some(Self::Intersect),
            _ => None,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
#[repr(i32)]
pub enum LayerMaskSource {
    White = 0,
    Black = 1,
    RevealSelection = 2,
    HideSelection = 3,
}

impl LayerMaskSource {
    pub fn from_i32(v: i32) -> Option<Self> {
        match v {
            0 => Some(Self::White),
            1 => Some(Self::Black),
            2 => Some(Self::RevealSelection),
            3 => Some(Self::HideSelection),
            _ => None,
        }
    }
}

/// GPU `Region` constant buffer struct (32 bytes).
#[repr(C)]
#[derive(Debug, Clone, Copy, Default, Pod, Zeroable)]
pub struct RegionGpu {
    pub area: [u32; 4],
    pub origin: [i32; 4],
}

impl RegionGpu {
    pub fn new(rect: RectF, origin: TileKey, scratch: PointF) -> Self {
        Self {
            area: [
                rect.x.max(0.0) as u32,
                rect.y.max(0.0) as u32,
                rect.width.max(0.0) as u32,
                rect.height.max(0.0) as u32,
            ],
            origin: [
                origin.x * TILE_SIDE,
                origin.y * TILE_SIDE,
                scratch.x as i32,
                scratch.y as i32,
            ],
        }
    }
}

/// GPU `PaintParams` constant buffer struct (64 bytes).
#[repr(C)]
#[derive(Debug, Clone, Copy, Default, Pod, Zeroable)]
pub struct PaintGpu {
    pub color: [f32; 4],
    pub controls: [f32; 4],
    pub flags: [u32; 4],
    pub grain: [f32; 4],
}

impl PaintGpu {
    #[inline]
    pub const fn flags(alpha_locked: bool, erasing: bool, pigment: bool) -> u32 {
        (if alpha_locked { 1 } else { 0 })
            | (if erasing { 2 } else { 0 })
            | (if pigment { 4 } else { 0 })
    }
}

/// GPU `Warp` constant buffer struct (80 bytes).
#[repr(C)]
#[derive(Debug, Clone, Copy, Default, Pod, Zeroable)]
pub struct WarpGpu {
    pub inv_x: [f32; 4],
    pub inv_y: [f32; 4],
    pub source: [i32; 4],
    pub core: [i32; 4],
    pub sample_origin_and_pass: [i32; 4],
}

/// GPU `Viewport` vertex constant buffer struct (80 bytes).
#[repr(C)]
#[derive(Debug, Clone, Copy, Default, Pod, Zeroable)]
pub struct ViewGpu {
    pub box_rect: [f32; 4],
    pub view: [f32; 4],
    pub uv: [f32; 4],
    pub row_x: [f32; 4],
    pub row_y: [f32; 4],
}

/// Viewport transform and backdrop state matching `InkViewport`.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct Viewport {
    pub offset_x: f32,
    pub offset_y: f32,
    pub zoom: f32,
    pub rotation: f32,
    pub dpi_scale_x: f32,
    pub dpi_scale_y: f32,
    pub matte_color: [f32; 4],
    pub ants_phase: f32,
    pub flipped_h: bool,
    pub flipped_v: bool,
    pub dark_mode: bool,
}

impl Default for Viewport {
    fn default() -> Self {
        Self {
            offset_x: 0.0,
            offset_y: 0.0,
            zoom: 1.0,
            rotation: 0.0,
            dpi_scale_x: 1.0,
            dpi_scale_y: 1.0,
            matte_color: [0.12, 0.12, 0.13, 1.0],
            ants_phase: 0.0,
            flipped_h: false,
            flipped_v: false,
            dark_mode: true,
        }
    }
}

impl Viewport {
    /// Document-to-view affine matrix in DIP coordinates, matching `CanvasStage.docToView`.
    pub fn doc_to_view(&self) -> Affine2D {
        let sx = if self.flipped_h { -1.0 } else { 1.0 };
        let sy = if self.flipped_v { -1.0 } else { 1.0 };
        let c = self.rotation.cos() * self.zoom;
        let s = self.rotation.sin() * self.zoom;
        Affine2D::new(sx * c, sy * s, -sx * s, sy * c, self.offset_x, self.offset_y)
    }

    /// View-to-document inverse transform in DIP coordinates.
    pub fn view_to_doc(&self) -> Affine2D {
        self.doc_to_view().inverted().unwrap_or(Affine2D::IDENTITY)
    }
}
