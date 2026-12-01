use crate::error::{EngineError, EngineResult};
use crate::scene::{InkPoint, InkStroke};
use crate::types::{adapt_argb_for_paper, PenKind};
use std::collections::HashMap;
use windows::Foundation::Numerics::Matrix3x2;
use windows::Win32::Graphics::Direct2D::Common::{
    D2D1_ALPHA_MODE_PREMULTIPLIED, D2D1_COLOR_F, D2D1_PIXEL_FORMAT, D2D_POINT_2F, D2D_SIZE_U,
};
use windows::Win32::Graphics::Direct2D::{
    ID2D1Bitmap1, ID2D1BitmapBrush, ID2D1Brush, ID2D1DeviceContext2, ID2D1Factory, ID2D1Ink,
    ID2D1InkStyle, ID2D1SolidColorBrush, ID2D1StrokeStyle, D2D1_BITMAP_BRUSH_PROPERTIES1,
    D2D1_BITMAP_OPTIONS_NONE, D2D1_BITMAP_PROPERTIES1, D2D1_CAP_STYLE_ROUND, D2D1_ELLIPSE,
    D2D1_EXTEND_MODE_WRAP, D2D1_INK_BEZIER_SEGMENT, D2D1_INK_NIB_SHAPE_ROUND,
    D2D1_INK_NIB_SHAPE_SQUARE, D2D1_INK_POINT, D2D1_INK_STYLE_PROPERTIES,
    D2D1_INTERPOLATION_MODE_LINEAR, D2D1_LINE_JOIN_ROUND, D2D1_PRIMITIVE_BLEND_MIN,
    D2D1_STROKE_STYLE_PROPERTIES,
};
use windows::Win32::Graphics::Dxgi::Common::DXGI_FORMAT_B8G8R8A8_UNORM;

const MAX_SOLID_BRUSHES: usize = 32;

/// Quantizes clamped `0.0..=1.0` RGBA channels to `u8` packed into `u32` (ARGB order).
pub fn color_key(c: D2D1_COLOR_F) -> u32 {
    let r = (c.r.clamp(0.0, 1.0) * 255.0).round() as u32;
    let g = (c.g.clamp(0.0, 1.0) * 255.0).round() as u32;
    let b = (c.b.clamp(0.0, 1.0) * 255.0).round() as u32;
    let a = (c.a.clamp(0.0, 1.0) * 255.0).round() as u32;
    (a << 24) | (r << 16) | (g << 8) | b
}

fn ink_style_bucket(kind: PenKind) -> u8 {
    match kind {
        PenKind::Calligraphy => 2,
        PenKind::HighlighterChisel => 1,
        _ => 0,
    }
}

/// Device-scoped GPU cache of solid color brushes, ink nib styles, round stroke style, and pencil grain.
#[derive(Default)]
pub struct InkBrushCache {
    solid_brushes: HashMap<u32, ID2D1SolidColorBrush>,
    ink_styles: HashMap<u8, ID2D1InkStyle>,
    round_stroke_style: Option<ID2D1StrokeStyle>,
    pub pencil: PencilGrainCache,
}

impl InkBrushCache {
    pub fn clear(&mut self) {
        self.solid_brushes.clear();
        self.ink_styles.clear();
        self.round_stroke_style = None;
        self.pencil.clear();
    }

    pub fn get_solid_brush(
        &mut self,
        dc: &ID2D1DeviceContext2,
        color: D2D1_COLOR_F,
    ) -> EngineResult<ID2D1SolidColorBrush> {
        let key = color_key(color);
        if let Some(brush) = self.solid_brushes.get(&key) {
            return Ok(brush.clone());
        }
        if self.solid_brushes.len() >= MAX_SOLID_BRUSHES {
            self.solid_brushes.clear();
        }
        let brush = unsafe {
            dc.CreateSolidColorBrush(&color, None)
                .map_err(|e| EngineError::gpu("CreateSolidColorBrush", e))?
        };
        self.solid_brushes.insert(key, brush.clone());
        Ok(brush)
    }

    pub fn get_ink_style(
        &mut self,
        dc: &ID2D1DeviceContext2,
        kind: PenKind,
    ) -> EngineResult<ID2D1InkStyle> {
        let bucket = ink_style_bucket(kind);
        if let Some(style) = self.ink_styles.get(&bucket) {
            return Ok(style.clone());
        }
        let style = create_ink_style(dc, kind)?;
        self.ink_styles.insert(bucket, style.clone());
        Ok(style)
    }

    fn get_round_stroke_style(&mut self, dc: &ID2D1DeviceContext2) -> EngineResult<ID2D1StrokeStyle> {
        if let Some(ref style) = self.round_stroke_style {
            return Ok(style.clone());
        }
        let factory: ID2D1Factory = unsafe {
            dc.GetFactory()
                .map_err(|e| EngineError::gpu("ID2D1DeviceContext::GetFactory", e))?
        };
        let props = D2D1_STROKE_STYLE_PROPERTIES {
            startCap: D2D1_CAP_STYLE_ROUND,
            endCap: D2D1_CAP_STYLE_ROUND,
            dashCap: D2D1_CAP_STYLE_ROUND,
            lineJoin: D2D1_LINE_JOIN_ROUND,
            ..Default::default()
        };
        let style = unsafe {
            factory
                .CreateStrokeStyle(&props, None)
                .map_err(|e| EngineError::gpu("CreateStrokeStyle(round)", e))?
        };
        self.round_stroke_style = Some(style.clone());
        Ok(style)
    }
}

/// Cached GPU 128x128 tileable procedural graphite grain brush for Pencil strokes.
#[derive(Default)]
pub struct PencilGrainCache {
    key: Option<(u32, u8, bool)>,
    brush: Option<ID2D1BitmapBrush>,
}

impl PencilGrainCache {
    pub fn clear(&mut self) {
        self.key = None;
        self.brush = None;
    }

    pub fn get_or_create(
        &mut self,
        dc: &ID2D1DeviceContext2,
        color_argb: u32,
        opacity: f32,
        is_dark_paper: bool,
    ) -> EngineResult<ID2D1BitmapBrush> {
        let op_bucket = (opacity.clamp(0.05, 1.0) * 100.0).round() as u8;
        let next_key = (color_argb, op_bucket, is_dark_paper);
        if self.key == Some(next_key) {
            if let Some(ref b) = self.brush {
                return Ok(b.clone());
            }
        }

        let (r, g, b, base_a) = adapt_argb_for_paper(color_argb, is_dark_paper, Some(opacity));
        const SIZE: usize = 128;
        let mut pixels = vec![0u8; SIZE * SIZE * 4];

        for y in 0..SIZE {
            for x in 0..SIZE {
                // Deterministic dual-frequency graphite paper-tooth hash
                let h1 = hash_u32((x as u32).wrapping_mul(374_761_393) ^ (y as u32).wrapping_mul(668_265_263));
                let h2 = hash_u32(((x / 2) as u32).wrapping_mul(2_246_822_519) ^ ((y / 2) as u32).wrapping_mul(3_266_489_917));
                let n1 = (h1 & 0xFF) as f32 / 255.0;
                let n2 = (h2 & 0xFF) as f32 / 255.0;
                let grain = (n1 * 0.58 + n2 * 0.42).clamp(0.0, 1.0);
                // Paper tooth: some pores stay lighter, ridges catch dense graphite
                let tooth = if grain < 0.24 {
                    0.18 + grain * 1.1
                } else {
                    (0.42 + grain * 0.62).min(1.0)
                };
                let alpha = (base_a * tooth).clamp(0.0, 1.0);
                // Premultiplied BGRA8
                let idx = (y * SIZE + x) * 4;
                pixels[idx] = (b * alpha * 255.0).round() as u8;
                pixels[idx + 1] = (g * alpha * 255.0).round() as u8;
                pixels[idx + 2] = (r * alpha * 255.0).round() as u8;
                pixels[idx + 3] = (alpha * 255.0).round() as u8;
            }
        }

        let bmp_props = D2D1_BITMAP_PROPERTIES1 {
            pixelFormat: D2D1_PIXEL_FORMAT {
                format: DXGI_FORMAT_B8G8R8A8_UNORM,
                alphaMode: D2D1_ALPHA_MODE_PREMULTIPLIED,
            },
            dpiX: 96.0,
            dpiY: 96.0,
            bitmapOptions: D2D1_BITMAP_OPTIONS_NONE,
            ..Default::default()
        };

        let bitmap: ID2D1Bitmap1 = unsafe {
            dc.CreateBitmap(
                D2D_SIZE_U {
                    width: SIZE as u32,
                    height: SIZE as u32,
                },
                Some(pixels.as_ptr() as *const _),
                (SIZE * 4) as u32,
                &bmp_props,
            )
            .map_err(|e| EngineError::gpu("CreateBitmap(pencil grain)", e))?
        };

        let brush_props = D2D1_BITMAP_BRUSH_PROPERTIES1 {
            extendModeX: D2D1_EXTEND_MODE_WRAP,
            extendModeY: D2D1_EXTEND_MODE_WRAP,
            interpolationMode: D2D1_INTERPOLATION_MODE_LINEAR,
        };

        let brush: ID2D1BitmapBrush = unsafe {
            dc.CreateBitmapBrush(&bitmap, Some(&brush_props), None)
                .map_err(|e| EngineError::gpu("CreateBitmapBrush(pencil grain)", e))?
                .into()
        };

        self.key = Some(next_key);
        self.brush = Some(brush.clone());
        Ok(brush)
    }
}

fn hash_u32(mut x: u32) -> u32 {
    x ^= x >> 16;
    x = x.wrapping_mul(0x7feb_352d);
    x ^= x >> 15;
    x = x.wrapping_mul(0x846c_a68b);
    x ^ (x >> 16)
}

pub fn create_ink_style(dc: &ID2D1DeviceContext2, kind: PenKind) -> EngineResult<ID2D1InkStyle> {
    let props = match kind {
        PenKind::Calligraphy => {
            // Scrble Ink PenType == 2: Square/Rectangle nib, 1:2 aspect ratio, 45° rotation (pi/4)
            let c = std::f32::consts::FRAC_PI_4.cos();
            let s = std::f32::consts::FRAC_PI_4.sin();
            D2D1_INK_STYLE_PROPERTIES {
                nibShape: D2D1_INK_NIB_SHAPE_SQUARE,
                nibTransform: Matrix3x2 {
                    M11: c * 0.55,
                    M12: s * 0.55,
                    M21: -s * 1.15,
                    M22: c * 1.15,
                    M31: 0.0,
                    M32: 0.0,
                },
            }
        }
        PenKind::HighlighterChisel => D2D1_INK_STYLE_PROPERTIES {
            nibShape: D2D1_INK_NIB_SHAPE_SQUARE,
            nibTransform: Matrix3x2::identity(),
        },
        _ => D2D1_INK_STYLE_PROPERTIES {
            nibShape: D2D1_INK_NIB_SHAPE_ROUND,
            nibTransform: Matrix3x2::identity(),
        },
    };

    unsafe {
        dc.CreateInkStyle(Some(&props))
            .map_err(|e| EngineError::gpu("CreateInkStyle", e))
    }
}

pub fn compute_ink_point(stroke: &InkStroke, idx: usize, is_live_tip: bool) -> D2D1_INK_POINT {
    let pt = stroke.points[idx];
    let kind = stroke.kind();
    let half_w = (stroke.base_width_px * 0.5).clamp(0.4, 90.0);
    let p = pt.pressure.clamp(0.05, 1.0);

    let radius = match kind {
        PenKind::HighlighterRound | PenKind::HighlighterChisel => half_w.max(4.0),
        PenKind::Ballpoint => {
            let pf = if stroke.pressure_enabled {
                0.68 + p * 0.52
            } else {
                0.94
            };
            (half_w * pf).max(0.4)
        }
        PenKind::Fountain => {
            let pf = if stroke.pressure_enabled {
                0.38 + p * 1.12
            } else {
                1.0
            };
            let vel_factor = if idx > 0 {
                let prev = stroke.points[idx - 1];
                let dt = (pt.timestamp_ms - prev.timestamp_ms).max(1) as f32;
                let vel = (pt.x - prev.x).hypot(pt.y - prev.y) / dt;
                (1.12 - vel * 0.14).clamp(0.68, 1.15)
            } else {
                0.85
            };
            let end_taper = if idx == 0 || (!is_live_tip && idx + 1 == stroke.points.len()) {
                0.80
            } else {
                1.0
            };
            (half_w * pf * vel_factor * end_taper).max(0.4)
        }
        PenKind::Pencil => {
            let pf = if stroke.pressure_enabled {
                0.48 + p * 0.92
            } else {
                1.0
            };
            let tilt_mag = (pt.tilt_x.abs() + pt.tilt_y.abs()).clamp(0.0, 90.0) / 90.0;
            let tilt_boost = 1.0 + tilt_mag * 0.85;
            (half_w * pf * tilt_boost).max(0.55)
        }
        PenKind::Calligraphy => {
            let pf = if stroke.pressure_enabled {
                0.58 + p * 0.85
            } else {
                1.0
            };
            (half_w * 1.15 * pf).max(0.75)
        }
    };

    D2D1_INK_POINT {
        x: pt.x,
        y: pt.y,
        radius: if radius.is_finite() {
            radius.max(0.35)
        } else {
            1.5
        },
    }
}

/// Catmull-Rom to cubic Bezier conversion for smooth 3D (x, y, radius) ink curves.
pub fn build_ink_bezier_segment(
    p_prev: D2D1_INK_POINT,
    p0: D2D1_INK_POINT,
    p1: D2D1_INK_POINT,
    p_next: D2D1_INK_POINT,
) -> D2D1_INK_BEZIER_SEGMENT {
    const TENSION: f32 = 1.0 / 6.0;
    let c1 = D2D1_INK_POINT {
        x: p0.x + (p1.x - p_prev.x) * TENSION,
        y: p0.y + (p1.y - p_prev.y) * TENSION,
        radius: (p0.radius + (p1.radius - p_prev.radius) * TENSION).max(0.35),
    };
    let c2 = D2D1_INK_POINT {
        x: p1.x - (p_next.x - p0.x) * TENSION,
        y: p1.y - (p_next.y - p0.y) * TENSION,
        radius: (p1.radius - (p_next.radius - p0.radius) * TENSION).max(0.35),
    };
    D2D1_INK_BEZIER_SEGMENT {
        point1: c1,
        point2: c2,
        point3: p1,
    }
}

pub fn build_full_ink(
    dc: &ID2D1DeviceContext2,
    stroke: &InkStroke,
    is_live: bool,
) -> EngineResult<ID2D1Ink> {
    let start_pt = compute_ink_point(stroke, 0, is_live);
    let ink = unsafe {
        dc.CreateInk(&start_pt)
            .map_err(|e| EngineError::gpu("CreateInk", e))?
    };

    let n = stroke.points.len();
    if n == 1 {
        let tiny = D2D1_INK_POINT {
            x: start_pt.x + 0.05,
            y: start_pt.y + 0.05,
            radius: start_pt.radius,
        };
        let seg = D2D1_INK_BEZIER_SEGMENT {
            point1: start_pt,
            point2: tiny,
            point3: tiny,
        };
        unsafe {
            ink.AddSegments(&[seg])
                .map_err(|e| EngineError::gpu("ID2D1Ink::AddSegments(dot)", e))?;
        }
        return Ok(ink);
    }

    let pts: Vec<D2D1_INK_POINT> = (0..n).map(|i| compute_ink_point(stroke, i, is_live)).collect();
    let mut segs = Vec::with_capacity(n - 1);
    for i in 0..(n - 1) {
        let prev = if i == 0 { pts[0] } else { pts[i - 1] };
        let next = if i + 2 < n { pts[i + 2] } else { pts[n - 1] };
        segs.push(build_ink_bezier_segment(prev, pts[i], pts[i + 1], next));
    }

    unsafe {
        ink.AddSegments(&segs)
            .map_err(|e| EngineError::gpu("ID2D1Ink::AddSegments", e))?;
    }
    Ok(ink)
}

/// Incrementally maintains an active GPU `ID2D1Ink` object during live pen input (O(1) per packet).
pub struct ActiveWetInk {
    pub stroke: InkStroke,
    gpu_ink: Option<ID2D1Ink>,
    gpu_style: Option<ID2D1InkStyle>,
    gpu_points: Vec<D2D1_INK_POINT>,
    predicted_tip: Option<(f32, f32, f32)>,
}

impl ActiveWetInk {
    pub fn new(stroke: InkStroke) -> Self {
        Self {
            stroke,
            gpu_ink: None,
            gpu_style: None,
            gpu_points: Vec::with_capacity(128),
            predicted_tip: None,
        }
    }

    pub fn invalidate_gpu(&mut self) {
        self.gpu_ink = None;
        self.gpu_style = None;
        self.gpu_points.clear();
        self.predicted_tip = None;
    }

    pub fn push_point(&mut self, pt: InkPoint) {
        self.stroke.points.push(pt);
    }

    /// Sets a visual-only predicted wet tip `(x, y, pressure)` without mutating committed stroke points.
    pub fn set_predicted_tip(&mut self, tip: Option<(f32, f32, f32)>) {
        self.predicted_tip = tip;
    }

    /// Returns true when `gpu_ink` and `gpu_style` cover every point in `stroke.points` (>= 2).
    pub fn is_gpu_synced(&self) -> bool {
        self.gpu_ink.is_some()
            && self.gpu_style.is_some()
            && self.gpu_points.len() == self.stroke.points.len()
            && self.stroke.points.len() >= 2
    }

    /// Moves out the committed stroke and live GPU ink/style for O(1) wet-to-dry baking on pen-up,
    /// returning `(stroke, None, None)` if unrendered points remain or `< 2` points exist.
    pub fn take_for_dry_bake(self) -> (InkStroke, Option<ID2D1Ink>, Option<ID2D1InkStyle>) {
        if self.is_gpu_synced() {
            (self.stroke, self.gpu_ink, self.gpu_style)
        } else {
            (self.stroke, None, None)
        }
    }

    pub fn draw(
        &mut self,
        dc: &ID2D1DeviceContext2,
        is_dark_paper: bool,
        cache: &mut InkBrushCache,
    ) -> EngineResult<()> {
        let n = self.stroke.points.len();
        if n == 0 {
            return Ok(());
        }

        if self.gpu_style.is_none() {
            self.gpu_style = Some(cache.get_ink_style(dc, self.stroke.kind())?);
        }

        if self.gpu_ink.is_none() {
            let p0 = compute_ink_point(&self.stroke, 0, true);
            let ink = unsafe {
                dc.CreateInk(&p0)
                    .map_err(|e| EngineError::gpu("CreateInk(wet)", e))?
            };
            self.gpu_points.clear();
            self.gpu_points.push(p0);
            self.gpu_ink = Some(ink);
        }

        // Append only the newly arrived points since last frame — strictly O(new_points)
        let ink = self.gpu_ink.as_ref().expect("initialized above");
        let prev_count = self.gpu_points.len();
        if n > prev_count {
            for i in prev_count..n {
                self.gpu_points.push(compute_ink_point(&self.stroke, i, true));
            }

            // Refine the previous tail segment's second control point now that we have a lookahead point
            if prev_count >= 2 {
                let idx = prev_count - 2;
                let p_prev = if idx == 0 {
                    self.gpu_points[0]
                } else {
                    self.gpu_points[idx - 1]
                };
                let refined = build_ink_bezier_segment(
                    p_prev,
                    self.gpu_points[idx],
                    self.gpu_points[idx + 1],
                    self.gpu_points[idx + 2],
                );
                unsafe {
                    let _ = ink.SetSegmentAtEnd(&refined);
                }
            }

            let mut new_segs = Vec::with_capacity(n - prev_count);
            for i in (prev_count - 1)..(n - 1) {
                let p_prev = if i == 0 {
                    self.gpu_points[0]
                } else {
                    self.gpu_points[i - 1]
                };
                let p_next = if i + 2 < n {
                    self.gpu_points[i + 2]
                } else {
                    self.gpu_points[n - 1]
                };
                new_segs.push(build_ink_bezier_segment(
                    p_prev,
                    self.gpu_points[i],
                    self.gpu_points[i + 1],
                    p_next,
                ));
            }
            if !new_segs.is_empty() {
                unsafe {
                    ink.AddSegments(&new_segs)
                        .map_err(|e| EngineError::gpu("AddSegments(wet)", e))?;
                }
            }
        }

        if n == 1 {
            // Single-dot tap before movement
            let p0 = self.gpu_points[0];
            draw_dot(dc, &self.stroke, p0, is_dark_paper, cache)?;
        } else {
            let style = self.gpu_style.as_ref().expect("initialized above");
            draw_prebuilt_ink_d2d(dc, &self.stroke, ink, style, is_dark_paper, cache)?;
        }

        // Visual-only predicted wet tip (never mutated into gpu_ink or stroke.points)
        if let (Some((px, py, _)), Some(last)) = (self.predicted_tip, self.gpu_points.last().copied()) {
            if px.is_finite() && py.is_finite() {
                let dist = (px - last.x).hypot(py - last.y);
                if dist.is_finite() && (0.5..=18.0).contains(&dist) {
                    draw_predicted_tip_segment(
                        dc,
                        &self.stroke,
                        last,
                        (px, py),
                        is_dark_paper,
                        cache,
                    )?;
                }
            }
        }

        Ok(())
    }
}

pub fn draw_stroke_d2d(
    dc: &ID2D1DeviceContext2,
    stroke: &InkStroke,
    is_dark_paper: bool,
    cache: &mut InkBrushCache,
) -> EngineResult<()> {
    if stroke.points.is_empty() {
        return Ok(());
    }
    let ink = build_full_ink(dc, stroke, false)?;
    let style = cache.get_ink_style(dc, stroke.kind())?;
    draw_prebuilt_ink_d2d(dc, stroke, &ink, &style, is_dark_paper, cache)
}

pub fn draw_prebuilt_ink_d2d(
    dc: &ID2D1DeviceContext2,
    stroke: &InkStroke,
    ink: &ID2D1Ink,
    style: &ID2D1InkStyle,
    is_dark_paper: bool,
    cache: &mut InkBrushCache,
) -> EngineResult<()> {
    with_stroke_brush(dc, stroke, is_dark_paper, cache, |brush| unsafe {
        dc.DrawInk(ink, brush, style);
    })
}

fn draw_dot(
    dc: &ID2D1DeviceContext2,
    stroke: &InkStroke,
    p0: D2D1_INK_POINT,
    is_dark_paper: bool,
    cache: &mut InkBrushCache,
) -> EngineResult<()> {
    let ellipse = D2D1_ELLIPSE {
        point: D2D_POINT_2F { x: p0.x, y: p0.y },
        radiusX: p0.radius,
        radiusY: p0.radius,
    };
    with_stroke_brush(dc, stroke, is_dark_paper, cache, |brush| unsafe {
        dc.FillEllipse(&ellipse, brush);
    })
}

fn draw_predicted_tip_segment(
    dc: &ID2D1DeviceContext2,
    stroke: &InkStroke,
    last: D2D1_INK_POINT,
    tip_xy: (f32, f32),
    is_dark_paper: bool,
    cache: &mut InkBrushCache,
) -> EngineResult<()> {
    let round_style = cache.get_round_stroke_style(dc)?;
    let stroke_width = (last.radius * 2.0).max(0.7);
    let p0 = D2D_POINT_2F { x: last.x, y: last.y };
    let p1 = D2D_POINT_2F {
        x: tip_xy.0,
        y: tip_xy.1,
    };
    with_stroke_brush(dc, stroke, is_dark_paper, cache, |brush| unsafe {
        dc.DrawLine(p0, p1, brush, stroke_width, &round_style);
    })
}

fn with_stroke_brush<F>(
    dc: &ID2D1DeviceContext2,
    stroke: &InkStroke,
    is_dark_paper: bool,
    cache: &mut InkBrushCache,
    draw: F,
) -> EngineResult<()>
where
    F: FnOnce(&ID2D1Brush),
{
    let kind = stroke.kind();
    if kind == PenKind::Pencil {
        let brush =
            cache
                .pencil
                .get_or_create(dc, stroke.color_argb, stroke.opacity, is_dark_paper)?;
        let brush_base: ID2D1Brush = brush.into();
        draw(&brush_base);
        return Ok(());
    }

    let color = resolve_d2d_color(stroke, is_dark_paper);
    let brush = cache.get_solid_brush(dc, color)?;
    let brush_base: ID2D1Brush = brush.into();

    let use_min = kind.is_highlighter() && !is_dark_paper;
    let prev_blend = if use_min {
        let prev = unsafe { dc.GetPrimitiveBlend() };
        unsafe { dc.SetPrimitiveBlend(D2D1_PRIMITIVE_BLEND_MIN) };
        Some(prev)
    } else {
        None
    };

    draw(&brush_base);

    if let Some(prev) = prev_blend {
        unsafe { dc.SetPrimitiveBlend(prev) };
    }
    Ok(())
}

fn resolve_d2d_color(stroke: &InkStroke, is_dark_paper: bool) -> D2D1_COLOR_F {
    if stroke.kind().is_highlighter() {
        let r = ((stroke.color_argb >> 16) & 0xFF) as f32 / 255.0;
        let g = ((stroke.color_argb >> 8) & 0xFF) as f32 / 255.0;
        let b = (stroke.color_argb & 0xFF) as f32 / 255.0;
        let a = if is_dark_paper {
            (stroke.opacity * 0.68).clamp(0.12, 0.72)
        } else {
            // For PRIMITIVE_BLEND_MIN on light paper, blend RGB toward white by (1 - alpha)
            // so the highlighter tints softly without darkening black text.
            let t = (stroke.opacity * 0.78).clamp(0.15, 0.85);
            return D2D1_COLOR_F {
                r: 1.0 - (1.0 - r) * t,
                g: 1.0 - (1.0 - g) * t,
                b: 1.0 - (1.0 - b) * t,
                a: 1.0,
            };
        };
        return D2D1_COLOR_F { r, g, b, a };
    }

    let (r, g, b, a) = adapt_argb_for_paper(stroke.color_argb, is_dark_paper, Some(stroke.opacity));
    D2D1_COLOR_F { r, g, b, a }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::scene::InkPoint;

    #[test]
    fn predicted_tip_never_mutates_committed_stroke_points() {
        let stroke = InkStroke {
            id: "s1".to_string(),
            pen_kind: PenKind::Fountain as u32,
            color_argb: 0xFF000000,
            base_width_px: 3.0,
            opacity: 1.0,
            pressure_enabled: true,
            points: vec![
                InkPoint {
                    x: 10.0,
                    y: 10.0,
                    pressure: 0.5,
                    tilt_x: 0.0,
                    tilt_y: 0.0,
                    timestamp_ms: 100,
                },
                InkPoint {
                    x: 25.0,
                    y: 10.0,
                    pressure: 0.5,
                    tilt_x: 0.0,
                    tilt_y: 0.0,
                    timestamp_ms: 108,
                },
            ],
        };
        let mut wet = ActiveWetInk::new(stroke);
        wet.set_predicted_tip(Some((34.0, 10.0, 0.6)));
        assert_eq!(wet.stroke.points.len(), 2);
        let (committed, _, _) = wet.take_for_dry_bake();
        assert_eq!(committed.points.len(), 2);
        assert!((committed.points[1].x - 25.0).abs() < 1e-4);
    }

    #[test]
    fn color_cache_key_distinguishes_alpha_and_rgb() {
        let k1 = color_key(D2D1_COLOR_F {
            r: 1.0,
            g: 0.0,
            b: 0.0,
            a: 1.0,
        });
        let k2 = color_key(D2D1_COLOR_F {
            r: 1.0,
            g: 0.0,
            b: 0.0,
            a: 0.5,
        });
        let k3 = color_key(D2D1_COLOR_F {
            r: 0.0,
            g: 0.0,
            b: 1.0,
            a: 1.0,
        });
        assert_ne!(k1, k2);
        assert_ne!(k1, k3);
        assert_ne!(k2, k3);
    }

    #[test]
    fn color_key_clamps_out_of_range_channels() {
        let clamped_low = color_key(D2D1_COLOR_F {
            r: -0.5,
            g: 0.0,
            b: 0.0,
            a: 0.0,
        });
        assert_eq!(clamped_low, 0x0000_0000);

        let clamped_high = color_key(D2D1_COLOR_F {
            r: 1.5,
            g: 1.0,
            b: 2.0,
            a: 1.2,
        });
        assert_eq!(clamped_high, 0xFFFF_FFFF);
    }

    #[test]
    fn ink_style_bucket_groups_into_three_nib_styles() {
        assert_eq!(ink_style_bucket(PenKind::Fountain), 0);
        assert_eq!(ink_style_bucket(PenKind::Ballpoint), 0);
        assert_eq!(ink_style_bucket(PenKind::Pencil), 0);
        assert_eq!(ink_style_bucket(PenKind::HighlighterRound), 0);
        assert_eq!(ink_style_bucket(PenKind::HighlighterChisel), 1);
        assert_eq!(ink_style_bucket(PenKind::Calligraphy), 2);
    }

    #[test]
    fn invalidate_gpu_clears_predicted_tip() {
        let stroke = InkStroke {
            id: "s2".to_string(),
            pen_kind: PenKind::Ballpoint as u32,
            color_argb: 0xFF112233,
            base_width_px: 2.5,
            opacity: 1.0,
            pressure_enabled: false,
            points: vec![],
        };
        let mut wet = ActiveWetInk::new(stroke);
        wet.set_predicted_tip(Some((12.0, 14.0, 0.5)));
        assert!(wet.predicted_tip.is_some());
        wet.invalidate_gpu();
        assert!(wet.predicted_tip.is_none());
    }

    fn create_warp_d2d_context() -> ID2D1DeviceContext2 {
        use windows::core::Interface;
        use windows::Win32::Graphics::Direct2D::{
            D2D1CreateFactory, ID2D1Device2, ID2D1Factory3, D2D1_BITMAP_OPTIONS_TARGET,
            D2D1_DEVICE_CONTEXT_OPTIONS_NONE, D2D1_FACTORY_TYPE_SINGLE_THREADED,
        };
        use windows::Win32::Graphics::Direct3D::{
            D3D_DRIVER_TYPE_WARP, D3D_FEATURE_LEVEL_11_0, D3D_FEATURE_LEVEL_11_1,
        };
        use windows::Win32::Graphics::Direct3D11::{
            D3D11CreateDevice, D3D11_CREATE_DEVICE_BGRA_SUPPORT, D3D11_SDK_VERSION,
        };
        use windows::Win32::Graphics::Dxgi::IDXGIDevice;

        let levels = [D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0];
        let mut d3d_dev = None;
        unsafe {
            D3D11CreateDevice(
                None,
                D3D_DRIVER_TYPE_WARP,
                None,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                Some(&levels),
                D3D11_SDK_VERSION,
                Some(&mut d3d_dev),
                None,
                None,
            )
            .expect("D3D11CreateDevice(WARP)");
        }
        let d3d_dev = d3d_dev.expect("d3d device");
        let dxgi_dev: IDXGIDevice = d3d_dev.cast().expect("IDXGIDevice");
        let factory: ID2D1Factory3 = unsafe {
            D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, None).expect("D2D1CreateFactory")
        };
        let d2d_dev: ID2D1Device2 =
            unsafe { factory.CreateDevice(&dxgi_dev).expect("CreateDevice") };
        let dc = unsafe {
            d2d_dev
                .CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS_NONE)
                .expect("CreateDeviceContext")
        };
        let bmp_props = D2D1_BITMAP_PROPERTIES1 {
            pixelFormat: D2D1_PIXEL_FORMAT {
                format: DXGI_FORMAT_B8G8R8A8_UNORM,
                alphaMode: D2D1_ALPHA_MODE_PREMULTIPLIED,
            },
            dpiX: 96.0,
            dpiY: 96.0,
            bitmapOptions: D2D1_BITMAP_OPTIONS_TARGET,
            ..Default::default()
        };
        let target = unsafe {
            dc.CreateBitmap(D2D_SIZE_U { width: 64, height: 64 }, None, 0, &bmp_props)
                .expect("CreateBitmap")
        };
        unsafe {
            dc.SetTarget(&target);
        }
        dc
    }

    fn test_point(x: f32, y: f32, t: i64) -> InkPoint {
        InkPoint {
            x,
            y,
            pressure: 0.6,
            tilt_x: 0.0,
            tilt_y: 0.0,
            timestamp_ms: t,
        }
    }

    #[test]
    fn take_for_dry_bake_drops_stale_gpu_ink_when_points_pushed_after_draw() {
        let dc = create_warp_d2d_context();
        let mut cache = InkBrushCache::default();

        // 1) Quick 2-point flick: pen-down draws p0, then pen-up pushes p1 without draw()
        let stroke_flick = InkStroke {
            id: "flick".to_string(),
            pen_kind: PenKind::Ballpoint as u32,
            color_argb: 0xFF000000,
            base_width_px: 3.0,
            opacity: 1.0,
            pressure_enabled: true,
            points: vec![test_point(10.0, 10.0, 10)],
        };
        let mut wet_flick = ActiveWetInk::new(stroke_flick);
        unsafe { dc.BeginDraw() };
        wet_flick
            .draw(&dc, false, &mut cache)
            .expect("draw 1-pt wet");
        unsafe { dc.EndDraw(None, None).expect("EndDraw") };
        assert!(!wet_flick.is_gpu_synced());

        wet_flick.push_point(test_point(22.0, 14.0, 18));
        assert!(!wet_flick.is_gpu_synced());
        let (committed, gpu_ink, gpu_style) = wet_flick.take_for_dry_bake();
        assert_eq!(committed.points.len(), 2);
        assert!(gpu_ink.is_none());
        assert!(gpu_style.is_none());

        // 2) Multi-point stroke: draw() syncs 2 points, extra push_point() invalidates sync
        let stroke_unsynced = InkStroke {
            id: "unsynced".to_string(),
            pen_kind: PenKind::Ballpoint as u32,
            color_argb: 0xFF000000,
            base_width_px: 3.0,
            opacity: 1.0,
            pressure_enabled: true,
            points: vec![test_point(10.0, 10.0, 10), test_point(20.0, 12.0, 16)],
        };
        let mut wet_unsynced = ActiveWetInk::new(stroke_unsynced);
        unsafe { dc.BeginDraw() };
        wet_unsynced
            .draw(&dc, false, &mut cache)
            .expect("draw 2-pt wet");
        unsafe { dc.EndDraw(None, None).expect("EndDraw") };
        assert!(wet_unsynced.is_gpu_synced());

        wet_unsynced.push_point(test_point(35.0, 16.0, 24));
        assert!(!wet_unsynced.is_gpu_synced());
        let (committed, gpu_ink, gpu_style) = wet_unsynced.take_for_dry_bake();
        assert_eq!(committed.points.len(), 3);
        assert!(gpu_ink.is_none());
        assert!(gpu_style.is_none());

        // 3) Fully synced stroke (>= 2 points, drawn up to latest point) preserves O(1) gpu_ink/style
        let stroke_synced = InkStroke {
            id: "synced".to_string(),
            pen_kind: PenKind::Ballpoint as u32,
            color_argb: 0xFF000000,
            base_width_px: 3.0,
            opacity: 1.0,
            pressure_enabled: true,
            points: vec![test_point(10.0, 10.0, 10), test_point(24.0, 14.0, 16)],
        };
        let mut wet_synced = ActiveWetInk::new(stroke_synced);
        unsafe { dc.BeginDraw() };
        wet_synced
            .draw(&dc, false, &mut cache)
            .expect("draw synced wet");
        unsafe { dc.EndDraw(None, None).expect("EndDraw") };
        assert!(wet_synced.is_gpu_synced());
        let (committed, gpu_ink, gpu_style) = wet_synced.take_for_dry_bake();
        assert_eq!(committed.points.len(), 2);
        assert!(gpu_ink.is_some());
        assert!(gpu_style.is_some());
    }
}
