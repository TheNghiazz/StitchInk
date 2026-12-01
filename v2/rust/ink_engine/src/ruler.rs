use std::f32::consts::PI;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum RulerHit {
    None,
    Body,
    RotateHandle,
}

/// Interactive straight-edge ruler in world space with magnetic stylus snapping.
#[derive(Clone, Copy, Debug)]
pub struct RulerState {
    pub visible: bool,
    pub cx: f32,
    pub cy: f32,
    pub angle_rad: f32,
    pub half_length: f32,
    pub half_width: f32,
}

impl Default for RulerState {
    fn default() -> Self {
        Self {
            visible: false,
            cx: 397.0,
            cy: 340.0,
            angle_rad: 0.0,
            half_length: 397.0,
            half_width: 24.0,
        }
    }
}

impl RulerState {
    pub fn set_full_page_span(&mut self, page_world_x: f32, page_width_px: f32) {
        let safe_w = page_width_px.max(200.0);
        self.half_length = safe_w * 0.5;
        self.cx = page_world_x + self.half_length;
    }
    pub fn dir(&self) -> (f32, f32) {
        (self.angle_rad.cos(), self.angle_rad.sin())
    }

    pub fn normal(&self) -> (f32, f32) {
        let (dx, dy) = self.dir();
        (-dy, dx)
    }

    pub fn world_to_local(&self, wx: f32, wy: f32) -> (f32, f32) {
        let rx = wx - self.cx;
        let ry = wy - self.cy;
        let (dx, dy) = self.dir();
        let (nx, ny) = self.normal();
        (rx * dx + ry * dy, rx * nx + ry * ny)
    }

    pub fn local_to_world(&self, lx: f32, ly: f32) -> (f32, f32) {
        let (dx, dy) = self.dir();
        let (nx, ny) = self.normal();
        (self.cx + lx * dx + ly * nx, self.cy + lx * dy + ly * ny)
    }

    pub fn hit_test(&self, wx: f32, wy: f32) -> RulerHit {
        if !self.visible {
            return RulerHit::None;
        }
        let (lx, ly) = self.world_to_local(wx, wy);
        if lx.abs() <= self.half_length && ly.abs() <= self.half_width {
            if lx.abs() >= self.half_length - 44.0 {
                RulerHit::RotateHandle
            } else {
                RulerHit::Body
            }
        } else {
            RulerHit::None
        }
    }

    /// Snaps a world point onto the nearest straight edge of the ruler if within `snap_dist`.
    pub fn snap_world_point(&self, wx: f32, wy: f32, snap_dist: f32) -> ((f32, f32), bool) {
        if !self.visible {
            return ((wx, wy), false);
        }
        let (lx, ly) = self.world_to_local(wx, wy);
        if lx.abs() > self.half_length + 14.0 {
            return ((wx, wy), false);
        }
        let dist_top = (ly + self.half_width).abs();
        let dist_bot = (ly - self.half_width).abs();
        if dist_top <= snap_dist && dist_top <= dist_bot {
            (self.local_to_world(lx, -self.half_width - 0.5), true)
        } else if dist_bot <= snap_dist {
            (self.local_to_world(lx, self.half_width + 0.5), true)
        } else {
            ((wx, wy), false)
        }
    }

    pub fn rotate_by(&mut self, delta_rad: f32) {
        self.angle_rad = (self.angle_rad + delta_rad).rem_euclid(PI * 2.0);
    }

    pub fn set_angle_snapped(&mut self, raw_angle: f32) {
        let deg = raw_angle.to_degrees().rem_euclid(360.0);
        let nearest_15 = (deg / 15.0).round() * 15.0;
        let final_deg = if (deg - nearest_15).abs() <= 2.2 {
            nearest_15
        } else {
            deg
        };
        self.angle_rad = final_deg.to_radians();
    }

    pub fn angle_degrees(&self) -> f32 {
        let mut d = self.angle_rad.to_degrees() % 180.0;
        if d < 0.0 {
            d += 180.0;
        }
        if d > 90.0 {
            d -= 180.0;
        }
        d
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn ruler_snaps_nearby_stylus_to_edge() {
        let r = RulerState {
            visible: true,
            cx: 200.0,
            cy: 200.0,
            angle_rad: 0.0,
            half_length: 200.0,
            half_width: 24.0,
        };
        let ((sx, sy), snapped) = r.snap_world_point(250.0, 228.0, 18.0);
        assert!(snapped);
        assert!((sx - 250.0).abs() < 1e-3);
        assert!((sy - 224.5).abs() < 1e-3);
    }

    #[test]
    fn ruler_angle_snaps_near_45_deg() {
        let mut r = RulerState::default();
        r.set_angle_snapped(44.1_f32.to_radians());
        assert!((r.angle_rad.to_degrees() - 45.0).abs() < 1e-2);
    }

    #[test]
    fn ruler_full_page_span_covers_left_to_right_edge() {
        let mut r = RulerState::default();
        r.set_full_page_span(40.0, 1123.0);
        assert!((r.cx - r.half_length - 40.0).abs() < 1e-3);
        assert!((r.cx + r.half_length - (40.0 + 1123.0)).abs() < 1e-3);
    }
}
