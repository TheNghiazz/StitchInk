use crate::error::{EngineError, EngineResult};
use crate::types::adapt_argb_for_paper;
use serde::{Deserialize, Serialize};
use std::f32::consts::PI;
use windows::Win32::Graphics::Direct2D::Common::{
    D2D1_COLOR_F, D2D1_FIGURE_BEGIN_FILLED, D2D1_FIGURE_BEGIN_HOLLOW, D2D1_FIGURE_END_CLOSED,
    D2D1_FIGURE_END_OPEN, D2D_POINT_2F, D2D_RECT_F,
};
use windows::Win32::Graphics::Direct2D::{
    ID2D1DeviceContext2, ID2D1Factory3, ID2D1StrokeStyle, D2D1_CAP_STYLE_ROUND,
    D2D1_DASH_STYLE_CUSTOM, D2D1_DRAW_TEXT_OPTIONS_NONE, D2D1_ELLIPSE, D2D1_LINE_JOIN_ROUND,
    D2D1_ROUNDED_RECT, D2D1_STROKE_STYLE_PROPERTIES1,
};
use windows::Win32::Graphics::DirectWrite::{
    IDWriteFactory, DWRITE_FONT_STRETCH_NORMAL, DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_WEIGHT_NORMAL,
};

/// 20 geometric shape kinds (6 lines/connectors + 14 closed shapes, each outline or filled = 34 shape items + Text).
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[repr(u32)]
pub enum ShapeKind {
    // Row 1 (Lines & Connectors)
    LineSolid = 0,
    LineDashed = 1,
    LineDashDot = 2,
    ArrowSingle = 3,
    ArrowDouble = 4,
    LineCircleEnd = 5,
    // Row 2 / Row 4 (Basic shapes: outline or filled)
    Circle = 6,
    Ellipse = 7,
    Capsule = 8,
    Square = 9,
    TriangleRightPointing = 10,
    TriangleUp = 11,
    TriangleRightAngle = 12,
    // Row 3 / Row 5 (Polygons & Star: outline or filled)
    Diamond = 13,
    Pentagon = 14,
    Hexagon = 15,
    Heptagon = 16,
    Octagon = 17,
    Nonagon = 18,
    Star5 = 19,
}

impl ShapeKind {
    pub fn from_u32(v: u32) -> Self {
        match v {
            0 => Self::LineSolid,
            1 => Self::LineDashed,
            2 => Self::LineDashDot,
            3 => Self::ArrowSingle,
            4 => Self::ArrowDouble,
            5 => Self::LineCircleEnd,
            6 => Self::Circle,
            7 => Self::Ellipse,
            8 => Self::Capsule,
            9 => Self::Square,
            10 => Self::TriangleRightPointing,
            11 => Self::TriangleUp,
            12 => Self::TriangleRightAngle,
            13 => Self::Diamond,
            14 => Self::Pentagon,
            15 => Self::Hexagon,
            16 => Self::Heptagon,
            17 => Self::Octagon,
            18 => Self::Nonagon,
            19 => Self::Star5,
            _ => Self::LineSolid,
        }
    }

    pub fn is_line_like(self) -> bool {
        matches!(
            self,
            Self::LineSolid
                | Self::LineDashed
                | Self::LineDashDot
                | Self::ArrowSingle
                | Self::ArrowDouble
                | Self::LineCircleEnd
        )
    }
}

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct EngineShape {
    pub id: String,
    pub kind: u32,
    pub filled: bool,
    pub x0: f32,
    pub y0: f32,
    pub x1: f32,
    pub y1: f32,
    pub color_argb: u32,
    pub stroke_width_px: f32,
    pub opacity: f32,
}

impl EngineShape {
    pub fn shape_kind(&self) -> ShapeKind {
        ShapeKind::from_u32(self.kind)
    }

    pub fn bounds(&self) -> (f32, f32, f32, f32) {
        let pad = self.stroke_width_px.max(4.0) * 1.5;
        (
            self.x0.min(self.x1) - pad,
            self.y0.min(self.y1) - pad,
            self.x0.max(self.x1) + pad,
            self.y0.max(self.y1) + pad,
        )
    }

    pub fn normalized_rect(&self) -> (f32, f32, f32, f32) {
        let left = self.x0.min(self.x1);
        let top = self.y0.min(self.y1);
        let right = self.x0.max(self.x1);
        let bottom = self.y0.max(self.y1);
        match self.shape_kind() {
            ShapeKind::Circle | ShapeKind::Square => {
                let side = (right - left).max(bottom - top).max(4.0);
                let l = if self.x1 >= self.x0 { self.x0 } else { self.x0 - side };
                let t = if self.y1 >= self.y0 { self.y0 } else { self.y0 - side };
                (l, t, l + side, t + side)
            }
            _ => (left, top, right.max(left + 4.0), bottom.max(top + 4.0)),
        }
    }
}

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct EngineText {
    pub id: String,
    pub x: f32,
    pub y: f32,
    pub font_size_px: f32,
    pub color_argb: u32,
    pub text: String,
}

impl EngineText {
    pub fn bounds(&self) -> (f32, f32, f32, f32) {
        let lines = self.text.lines().count().max(1) as f32;
        let max_chars = self
            .text
            .lines()
            .map(|l| l.chars().count())
            .max()
            .unwrap_or(4)
            .max(2) as f32;
        let w = (max_chars * self.font_size_px * 0.62).max(48.0);
        let h = (lines * self.font_size_px * 1.35).max(24.0);
        (self.x - 4.0, self.y - 4.0, self.x + w + 4.0, self.y + h + 4.0)
    }
}

pub fn draw_shape_d2d(
    factory: &ID2D1Factory3,
    dc: &ID2D1DeviceContext2,
    shape: &EngineShape,
    is_dark_paper: bool,
) -> EngineResult<()> {
    let (r, g, b, a) = adapt_argb_for_paper(shape.color_argb, is_dark_paper, Some(shape.opacity));
    let color = D2D1_COLOR_F { r, g, b, a };
    let brush = unsafe {
        dc.CreateSolidColorBrush(&color, None)
            .map_err(|e| EngineError::gpu("CreateSolidColorBrush(shape)", e))?
    };

    let sw = shape.stroke_width_px.clamp(1.0, 48.0);
    let kind = shape.shape_kind();

    match kind {
        ShapeKind::LineSolid | ShapeKind::LineDashed | ShapeKind::LineDashDot => {
            let style = create_line_style(factory, kind)?;
            unsafe {
                dc.DrawLine(
                    D2D_POINT_2F { x: shape.x0, y: shape.y0 },
                    D2D_POINT_2F { x: shape.x1, y: shape.y1 },
                    &brush,
                    sw,
                    style.as_ref(),
                );
            }
        }
        ShapeKind::ArrowSingle | ShapeKind::ArrowDouble => {
            let style = create_line_style(factory, ShapeKind::LineSolid)?;
            unsafe {
                dc.DrawLine(
                    D2D_POINT_2F { x: shape.x0, y: shape.y0 },
                    D2D_POINT_2F { x: shape.x1, y: shape.y1 },
                    &brush,
                    sw,
                    style.as_ref(),
                );
            }
            draw_arrow_head(factory, dc, &brush, (shape.x0, shape.y0), (shape.x1, shape.y1), sw)?;
            if kind == ShapeKind::ArrowDouble {
                draw_arrow_head(factory, dc, &brush, (shape.x1, shape.y1), (shape.x0, shape.y0), sw)?;
            }
        }
        ShapeKind::LineCircleEnd => {
            let dx = shape.x1 - shape.x0;
            let dy = shape.y1 - shape.y0;
            let len = dx.hypot(dy).max(1.0);
            let cr = (sw * 2.2).clamp(6.0, 18.0);
            let start_x = shape.x0 + (dx / len) * cr;
            let start_y = shape.y0 + (dy / len) * cr;
            let style = create_line_style(factory, ShapeKind::LineSolid)?;
            if len > cr {
                unsafe {
                    dc.DrawLine(
                        D2D_POINT_2F { x: start_x, y: start_y },
                        D2D_POINT_2F { x: shape.x1, y: shape.y1 },
                        &brush,
                        sw,
                        style.as_ref(),
                    );
                }
            }
            let ell = D2D1_ELLIPSE {
                point: D2D_POINT_2F { x: shape.x0, y: shape.y0 },
                radiusX: cr,
                radiusY: cr,
            };
            unsafe {
                dc.DrawEllipse(&ell, &brush, sw, style.as_ref());
            }
        }
        ShapeKind::Circle | ShapeKind::Ellipse => {
            let (l, t, ri, bo) = shape.normalized_rect();
            let ell = D2D1_ELLIPSE {
                point: D2D_POINT_2F {
                    x: (l + ri) * 0.5,
                    y: (t + bo) * 0.5,
                },
                radiusX: ((ri - l) * 0.5).max(1.0),
                radiusY: ((bo - t) * 0.5).max(1.0),
            };
            if shape.filled {
                unsafe { dc.FillEllipse(&ell, &brush) };
            } else {
                unsafe { dc.DrawEllipse(&ell, &brush, sw, None) };
            }
        }
        ShapeKind::Capsule => {
            let (l, t, ri, bo) = shape.normalized_rect();
            let rad = ((ri - l).min(bo - t) * 0.5).max(2.0);
            let rr = D2D1_ROUNDED_RECT {
                rect: D2D_RECT_F {
                    left: l,
                    top: t,
                    right: ri,
                    bottom: bo,
                },
                radiusX: rad,
                radiusY: rad,
            };
            if shape.filled {
                unsafe { dc.FillRoundedRectangle(&rr, &brush) };
            } else {
                unsafe { dc.DrawRoundedRectangle(&rr, &brush, sw, None) };
            }
        }
        ShapeKind::Square => {
            let (l, t, ri, bo) = shape.normalized_rect();
            let rect = D2D_RECT_F {
                left: l,
                top: t,
                right: ri,
                bottom: bo,
            };
            if shape.filled {
                unsafe { dc.FillRectangle(&rect, &brush) };
            } else {
                unsafe { dc.DrawRectangle(&rect, &brush, sw, None) };
            }
        }
        _ => {
            let (l, t, ri, bo) = shape.normalized_rect();
            let verts = build_polygon_vertices(kind, l, t, ri, bo);
            if verts.len() >= 3 {
                draw_polygon_path(factory, dc, &brush, &verts, shape.filled, sw)?;
            }
        }
    }

    Ok(())
}

pub fn draw_text_d2d(
    dwrite: &IDWriteFactory,
    dc: &ID2D1DeviceContext2,
    item: &EngineText,
    is_dark_paper: bool,
) -> EngineResult<()> {
    if item.text.is_empty() {
        return Ok(());
    }
    let (r, g, b, a) = adapt_argb_for_paper(item.color_argb, is_dark_paper, Some(1.0));
    let color = D2D1_COLOR_F { r, g, b, a };
    let brush = unsafe {
        dc.CreateSolidColorBrush(&color, None)
            .map_err(|e| EngineError::gpu("CreateSolidColorBrush(text)", e))?
    };

    let format = unsafe {
        dwrite
            .CreateTextFormat(
                windows::core::w!("Segoe UI"),
                None,
                DWRITE_FONT_WEIGHT_NORMAL,
                DWRITE_FONT_STYLE_NORMAL,
                DWRITE_FONT_STRETCH_NORMAL,
                item.font_size_px.clamp(10.0, 96.0),
                windows::core::w!("en-us"),
            )
            .map_err(|e| EngineError::gpu("CreateTextFormat", e))?
    };

    let wide: Vec<u16> = item.text.encode_utf16().collect();
    let layout_rect = D2D_RECT_F {
        left: item.x,
        top: item.y,
        right: item.x + 1200.0,
        bottom: item.y + 800.0,
    };

    unsafe {
        dc.DrawText(
            &wide,
            &format,
            &layout_rect,
            &brush,
            D2D1_DRAW_TEXT_OPTIONS_NONE,
            windows::Win32::Graphics::DirectWrite::DWRITE_MEASURING_MODE_NATURAL,
        );
    }
    Ok(())
}

fn create_line_style(
    factory: &ID2D1Factory3,
    kind: ShapeKind,
) -> EngineResult<Option<ID2D1StrokeStyle>> {
    let props = match kind {
        ShapeKind::LineDashed => D2D1_STROKE_STYLE_PROPERTIES1 {
            startCap: D2D1_CAP_STYLE_ROUND,
            endCap: D2D1_CAP_STYLE_ROUND,
            dashCap: D2D1_CAP_STYLE_ROUND,
            lineJoin: D2D1_LINE_JOIN_ROUND,
            dashStyle: D2D1_DASH_STYLE_CUSTOM,
            ..Default::default()
        },
        ShapeKind::LineDashDot => D2D1_STROKE_STYLE_PROPERTIES1 {
            startCap: D2D1_CAP_STYLE_ROUND,
            endCap: D2D1_CAP_STYLE_ROUND,
            dashCap: D2D1_CAP_STYLE_ROUND,
            lineJoin: D2D1_LINE_JOIN_ROUND,
            dashStyle: D2D1_DASH_STYLE_CUSTOM,
            ..Default::default()
        },
        _ => D2D1_STROKE_STYLE_PROPERTIES1 {
            startCap: D2D1_CAP_STYLE_ROUND,
            endCap: D2D1_CAP_STYLE_ROUND,
            lineJoin: D2D1_LINE_JOIN_ROUND,
            ..Default::default()
        },
    };

    let dashes: Option<&[f32]> = match kind {
        ShapeKind::LineDashed => Some(&[4.0, 3.0]),
        ShapeKind::LineDashDot => Some(&[4.0, 2.5, 0.8, 2.5]),
        _ => None,
    };

    let style = unsafe {
        factory
            .CreateStrokeStyle(&props, dashes)
            .map_err(|e| EngineError::gpu("CreateStrokeStyle", e))?
    };
    Ok(Some(style.into()))
}

fn draw_arrow_head(
    factory: &ID2D1Factory3,
    dc: &ID2D1DeviceContext2,
    brush: &windows::Win32::Graphics::Direct2D::ID2D1SolidColorBrush,
    from: (f32, f32),
    tip: (f32, f32),
    sw: f32,
) -> EngineResult<()> {
    let dx = tip.0 - from.0;
    let dy = tip.1 - from.1;
    let len = dx.hypot(dy);
    if len < 2.0 {
        return Ok(());
    }
    let ux = dx / len;
    let uy = dy / len;
    let head_len = (sw * 4.2).clamp(11.0, 30.0);
    let head_w = head_len * 0.58;
    let bx = tip.0 - ux * head_len;
    let by = tip.1 - uy * head_len;
    let p1 = D2D_POINT_2F {
        x: bx - uy * head_w,
        y: by + ux * head_w,
    };
    let p2 = D2D_POINT_2F {
        x: bx + uy * head_w,
        y: by - ux * head_w,
    };
    let verts = [D2D_POINT_2F { x: tip.0, y: tip.1 }, p1, p2];
    draw_polygon_path(factory, dc, brush, &verts, true, sw)
}

fn build_polygon_vertices(kind: ShapeKind, l: f32, t: f32, r: f32, b: f32) -> Vec<D2D_POINT_2F> {
    let cx = (l + r) * 0.5;
    let cy = (t + b) * 0.5;
    let rx = ((r - l) * 0.5).max(2.0);
    let ry = ((b - t) * 0.5).max(2.0);

    match kind {
        ShapeKind::TriangleRightPointing => vec![
            D2D_POINT_2F { x: l, y: t },
            D2D_POINT_2F { x: r, y: cy },
            D2D_POINT_2F { x: l, y: b },
        ],
        ShapeKind::TriangleUp => vec![
            D2D_POINT_2F { x: cx, y: t },
            D2D_POINT_2F { x: r, y: b },
            D2D_POINT_2F { x: l, y: b },
        ],
        ShapeKind::TriangleRightAngle => vec![
            D2D_POINT_2F { x: l, y: t },
            D2D_POINT_2F { x: r, y: b },
            D2D_POINT_2F { x: l, y: b },
        ],
        ShapeKind::Diamond => vec![
            D2D_POINT_2F { x: cx, y: t },
            D2D_POINT_2F { x: r, y: cy },
            D2D_POINT_2F { x: cx, y: b },
            D2D_POINT_2F { x: l, y: cy },
        ],
        ShapeKind::Pentagon => regular_polygon(cx, cy, rx, ry, 5, -PI * 0.5),
        ShapeKind::Hexagon => regular_polygon(cx, cy, rx, ry, 6, 0.0),
        ShapeKind::Heptagon => regular_polygon(cx, cy, rx, ry, 7, -PI * 0.5),
        ShapeKind::Octagon => regular_polygon(cx, cy, rx, ry, 8, PI / 8.0),
        ShapeKind::Nonagon => regular_polygon(cx, cy, rx, ry, 9, -PI * 0.5),
        ShapeKind::Star5 => {
            let mut pts = Vec::with_capacity(10);
            for i in 0..10 {
                let ang = -PI * 0.5 + (i as f32) * (PI / 5.0);
                let scale = if i % 2 == 0 { 1.0 } else { 0.42 };
                pts.push(D2D_POINT_2F {
                    x: cx + rx * scale * ang.cos(),
                    y: cy + ry * scale * ang.sin(),
                });
            }
            pts
        }
        _ => Vec::new(),
    }
}

fn regular_polygon(cx: f32, cy: f32, rx: f32, ry: f32, sides: usize, start_ang: f32) -> Vec<D2D_POINT_2F> {
    (0..sides)
        .map(|i| {
            let a = start_ang + (i as f32) * (2.0 * PI / sides as f32);
            D2D_POINT_2F {
                x: cx + rx * a.cos(),
                y: cy + ry * a.sin(),
            }
        })
        .collect()
}

fn draw_polygon_path(
    factory: &ID2D1Factory3,
    dc: &ID2D1DeviceContext2,
    brush: &windows::Win32::Graphics::Direct2D::ID2D1SolidColorBrush,
    verts: &[D2D_POINT_2F],
    filled: bool,
    sw: f32,
) -> EngineResult<()> {
    let geom = unsafe {
        factory
            .CreatePathGeometry()
            .map_err(|e| EngineError::gpu("CreatePathGeometry", e))?
    };
    let sink = unsafe {
        geom.Open()
            .map_err(|e| EngineError::gpu("ID2D1PathGeometry::Open", e))?
    };
    unsafe {
        sink.BeginFigure(
            verts[0],
            if filled {
                D2D1_FIGURE_BEGIN_FILLED
            } else {
                D2D1_FIGURE_BEGIN_HOLLOW
            },
        );
        sink.AddLines(&verts[1..]);
        sink.EndFigure(if filled {
            D2D1_FIGURE_END_CLOSED
        } else {
            D2D1_FIGURE_END_CLOSED
        });
        sink.Close()
            .map_err(|e| EngineError::gpu("GeometrySink::Close", e))?;
    }
    if filled {
        unsafe { dc.FillGeometry(&geom, brush, None) };
    } else {
        let style = create_line_style(factory, ShapeKind::LineSolid)?;
        unsafe { dc.DrawGeometry(&geom, brush, sw, style.as_ref()) };
    }
    let _ = D2D1_FIGURE_END_OPEN;
    Ok(())
}
