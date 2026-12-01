use serde::{Deserialize, Serialize};

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct PenConfigC {
    /// 0=Fountain, 1=Ballpoint, 2=Pencil, 3=Calligraphy, 4=HighlighterChisel, 5=HighlighterRound
    pub kind: u32,
    /// 0xAARRGGBB
    pub color_argb: u32,
    /// Logical pixel width clamped to [0.8 .. 180.0]
    pub base_width_px: f32,
    /// Opacity clamped to [0.05 .. 1.0]
    pub opacity: f32,
    /// 0 or 1 (always enabled by default in v2 UI)
    pub pressure_enabled: u8,
    pub _pad: [u8; 3],
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct PaperConfigC {
    /// 0=Blank, 1=Ruled, 2=NarrowRuled, 3=MathGrid, 4=DotMatrix
    pub pattern: u32,
    /// 0xAARRGGBB
    pub bg_argb: u32,
    pub line_spacing_px: f32,
    pub line_opacity: f32,
    pub page_width_px: f32,
    pub page_height_px: f32,
    /// 0 or 1
    pub is_dark_paper: u8,
    pub _pad: [u8; 3],
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct TelemetrySnapshotC {
    /// 0=None, 1=Mouse, 2=Pen, 3=Touch
    pub last_device_kind: u32,
    pub pointer_hz: f32,
    pub last_pressure: f32,
    pub last_tilt_x: f32,
    pub last_tilt_y: f32,
    pub stroke_count: u32,
    pub zoom: f32,
    pub can_undo: u8,
    pub can_redo: u8,
    pub active_page_index: u16,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[repr(u32)]
pub enum PenKind {
    Fountain = 0,
    Ballpoint = 1,
    Pencil = 2,
    Calligraphy = 3,
    HighlighterChisel = 4,
    HighlighterRound = 5,
}

impl PenKind {
    pub fn from_u32(v: u32) -> Self {
        match v {
            0 => Self::Fountain,
            1 => Self::Ballpoint,
            2 => Self::Pencil,
            3 => Self::Calligraphy,
            4 => Self::HighlighterChisel,
            5 => Self::HighlighterRound,
            _ => Self::Fountain,
        }
    }

    pub fn is_highlighter(self) -> bool {
        matches!(self, Self::HighlighterChisel | Self::HighlighterRound)
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(u32)]
pub enum ToolMode {
    Pen = 0,
    EraserPrecision = 1,
    EraserWhole = 2,
    PanZoom = 3,
    Shape = 4,
    Text = 5,
    SelectLasso = 6,
    SelectRect = 7,
    Laserpoint = 8,
}

impl ToolMode {
    pub fn from_u32(v: u32) -> Self {
        match v {
            0 => Self::Pen,
            1 => Self::EraserPrecision,
            2 => Self::EraserWhole,
            3 => Self::PanZoom,
            4 => Self::Shape,
            5 => Self::Text,
            6 => Self::SelectLasso,
            7 => Self::SelectRect,
            8 => Self::Laserpoint,
            _ => Self::Pen,
        }
    }

    pub fn is_eraser(self) -> bool {
        matches!(self, Self::EraserPrecision | Self::EraserWhole)
    }

    pub fn is_select(self) -> bool {
        matches!(self, Self::SelectLasso | Self::SelectRect)
    }

    pub fn is_laserpoint(self) -> bool {
        self == Self::Laserpoint
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(u32)]
pub enum PaperPattern {
    Blank = 0,
    Ruled = 1,
    NarrowRuled = 2,
    MathGrid = 3,
    DotMatrix = 4,
}

impl PaperPattern {
    pub fn from_u32(v: u32) -> Self {
        match v {
            0 => Self::Blank,
            1 => Self::Ruled,
            2 => Self::NarrowRuled,
            3 => Self::MathGrid,
            4 => Self::DotMatrix,
            _ => Self::MathGrid,
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(u32)]
pub enum PointerKind {
    None = 0,
    Mouse = 1,
    Pen = 2,
    Touch = 3,
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct PenConfig {
    pub kind: PenKind,
    pub color_argb: u32,
    pub base_width_px: f32,
    pub opacity: f32,
    pub pressure_enabled: bool,
}

impl Default for PenConfig {
    fn default() -> Self {
        Self {
            kind: PenKind::Fountain,
            color_argb: 0xFF101828,
            base_width_px: 3.0,
            opacity: 1.0,
            pressure_enabled: true,
        }
    }
}

impl From<PenConfigC> for PenConfig {
    fn from(c: PenConfigC) -> Self {
        let w = if c.base_width_px.is_finite() {
            c.base_width_px.clamp(0.8, 180.0)
        } else {
            3.0
        };
        let op = if c.opacity.is_finite() {
            c.opacity.clamp(0.05, 1.0)
        } else {
            1.0
        };
        Self {
            kind: PenKind::from_u32(c.kind),
            color_argb: c.color_argb,
            base_width_px: w,
            opacity: op,
            pressure_enabled: c.pressure_enabled != 0,
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct PaperConfig {
    pub pattern: PaperPattern,
    pub bg_argb: u32,
    pub line_spacing_px: f32,
    pub line_opacity: f32,
    pub page_width_px: f32,
    pub page_height_px: f32,
    pub is_dark_paper: bool,
}

impl Default for PaperConfig {
    fn default() -> Self {
        Self {
            pattern: PaperPattern::MathGrid,
            bg_argb: 0xFFFDFCFA,
            line_spacing_px: 26.45,
            line_opacity: 0.35,
            page_width_px: 794.0,
            page_height_px: 1123.0,
            is_dark_paper: false,
        }
    }
}

impl From<PaperConfigC> for PaperConfig {
    fn from(c: PaperConfigC) -> Self {
        let spacing = if c.line_spacing_px.is_finite() {
            c.line_spacing_px.clamp(8.0, 120.0)
        } else {
            26.45
        };
        let opacity = if c.line_opacity.is_finite() {
            c.line_opacity.clamp(0.05, 1.0)
        } else {
            0.35
        };
        let pw = if c.page_width_px.is_finite() {
            c.page_width_px.clamp(200.0, 4096.0)
        } else {
            794.0
        };
        let ph = if c.page_height_px.is_finite() {
            c.page_height_px.clamp(200.0, 4096.0)
        } else {
            1123.0
        };
        Self {
            pattern: PaperPattern::from_u32(c.pattern),
            bg_argb: c.bg_argb,
            line_spacing_px: spacing,
            line_opacity: opacity,
            page_width_px: pw,
            page_height_px: ph,
            is_dark_paper: c.is_dark_paper != 0,
        }
    }
}

/// Converts 0xAARRGGBB to normalized RGBA floats and adapts dark/light ink for dark paper.
pub fn adapt_argb_for_paper(
    argb: u32,
    is_dark_paper: bool,
    opacity_override: Option<f32>,
) -> (f32, f32, f32, f32) {
    let a = ((argb >> 24) & 0xFF) as f32 / 255.0;
    let mut r = ((argb >> 16) & 0xFF) as f32 / 255.0;
    let mut g = ((argb >> 8) & 0xFF) as f32 / 255.0;
    let mut b = (argb & 0xFF) as f32 / 255.0;

    let luma = 0.2126 * r + 0.7152 * g + 0.0722 * b;
    if is_dark_paper && luma < 0.22 {
        r = 1.0 - r * 0.85;
        g = 1.0 - g * 0.85;
        b = 1.0 - b * 0.85;
    } else if !is_dark_paper && luma > 0.94 {
        r *= 0.22;
        g *= 0.22;
        b *= 0.22;
    }

    let final_a = opacity_override.unwrap_or(a).clamp(0.05, 1.0);
    (r, g, b, final_a)
}
