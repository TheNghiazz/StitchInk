use crate::types::PointerKind;
use std::collections::HashMap;

/// 3-Layer Hardware/Temporal/Geometric Palm Rejection Guard.
#[derive(Debug)]
pub struct PalmRejectionGuard {
    pub touch_inking_enabled: bool,
    pub pen_in_hover_range: bool,
    pub temporal_cooldown_ms: u64,
    pub max_finger_contact_dip: f32,
    last_pen_activity_ms: Option<u64>,
}

impl Default for PalmRejectionGuard {
    fn default() -> Self {
        Self {
            touch_inking_enabled: false,
            pen_in_hover_range: false,
            temporal_cooldown_ms: 350,
            max_finger_contact_dip: 24.0,
            last_pen_activity_ms: None,
        }
    }
}

impl PalmRejectionGuard {
    pub fn record_pen_hover(&mut self, in_range: bool, now_ms: u64) {
        self.pen_in_hover_range = in_range;
        if in_range {
            self.last_pen_activity_ms = Some(now_ms);
        }
    }

    pub fn record_pen_activity(&mut self, now_ms: u64) {
        self.last_pen_activity_ms = Some(now_ms);
    }

    pub fn is_in_pen_cooldown(&self, now_ms: u64) -> bool {
        if self.pen_in_hover_range {
            return true;
        }
        if let Some(last) = self.last_pen_activity_ms {
            return now_ms.saturating_sub(last) < self.temporal_cooldown_ms;
        }
        false
    }

    pub fn should_accept_for_inking(
        &mut self,
        kind: PointerKind,
        contact_w_dip: f32,
        contact_h_dip: f32,
        now_ms: u64,
    ) -> bool {
        match kind {
            PointerKind::Pen => {
                self.last_pen_activity_ms = Some(now_ms);
                true
            }
            PointerKind::Mouse => true,
            PointerKind::Touch => {
                if !self.touch_inking_enabled {
                    return false;
                }
                if self.is_in_pen_cooldown(now_ms) {
                    return false;
                }
                if contact_w_dip > self.max_finger_contact_dip
                    || contact_h_dip > self.max_finger_contact_dip
                {
                    return false;
                }
                true
            }
            PointerKind::None => false,
        }
    }

    pub fn should_accept_touch_navigation(&self, contact_w_dip: f32, contact_h_dip: f32, now_ms: u64) -> bool {
        if self.is_in_pen_cooldown(now_ms) {
            return false;
        }
        contact_w_dip <= self.max_finger_contact_dip * 1.6
            && contact_h_dip <= self.max_finger_contact_dip * 1.6
    }
}

#[derive(Clone, Copy, Debug)]
pub struct Camera2D {
    pub zoom: f32,
    pub pan_x: f32,
    pub pan_y: f32,
}

impl Default for Camera2D {
    fn default() -> Self {
        Self {
            zoom: 1.0,
            pan_x: 32.0,
            pan_y: 24.0,
        }
    }
}

impl Camera2D {
    pub const MIN_ZOOM: f32 = 0.35;
    pub const MAX_ZOOM: f32 = 5.0;

    pub fn center_page(&mut self, viewport_w: f32, viewport_h: f32, page_w: f32, page_h: f32) {
        self.zoom = 1.0;
        self.pan_x = ((viewport_w - page_w * self.zoom) * 0.5).max(20.0);
        self.pan_y = if viewport_h > page_h + 40.0 {
            (viewport_h - page_h) * 0.5
        } else {
            24.0
        };
    }

    pub fn screen_to_page(&self, sx: f32, sy: f32) -> (f32, f32) {
        let inv = 1.0 / self.zoom.max(Self::MIN_ZOOM);
        ((sx - self.pan_x) * inv, (sy - self.pan_y) * inv)
    }

    pub fn zoom_at(&mut self, new_zoom: f32, anchor_sx: f32, anchor_sy: f32) {
        let clamped = new_zoom.clamp(Self::MIN_ZOOM, Self::MAX_ZOOM);
        let (page_x, page_y) = self.screen_to_page(anchor_sx, anchor_sy);
        self.zoom = clamped;
        self.pan_x = anchor_sx - page_x * self.zoom;
        self.pan_y = anchor_sy - page_y * self.zoom;
    }

    pub fn pan_by(&mut self, dx: f32, dy: f32) {
        self.pan_x += dx;
        self.pan_y += dy;
    }

    /// Keeps pages horizontally centered when narrower than viewport, and prevents
    /// off-center drift into empty desk margins when zoomed in closer.
    pub fn clamp_bounds(
        &mut self,
        viewport_w: f32,
        viewport_h: f32,
        max_page_width: f32,
        total_height: f32,
    ) {
        if viewport_w <= 1.0 || viewport_h <= 1.0 {
            return;
        }
        let scaled_w = max_page_width.max(100.0) * self.zoom;
        if scaled_w <= viewport_w {
            self.pan_x = (viewport_w - scaled_w) * 0.5;
        } else {
            let min_x = viewport_w - scaled_w - 24.0;
            let max_x = 24.0;
            self.pan_x = self.pan_x.clamp(min_x, max_x);
        }

        let scaled_h = total_height.max(100.0) * self.zoom;
        if scaled_h + 48.0 <= viewport_h {
            self.pan_y = (viewport_h - scaled_h) * 0.5;
        } else {
            let max_y = 32.0;
            let min_y = (viewport_h - scaled_h - 140.0).min(max_y);
            self.pan_y = self.pan_y.clamp(min_y, max_y);
        }
    }

    /// Zooms toward an anchor clamped inside the page & viewport bounds so the sheet
    /// never drifts off-center when zooming in with an off-page cursor or touchpad pinch.
    #[allow(clippy::too_many_arguments)]
    pub fn zoom_into_content(
        &mut self,
        new_zoom: f32,
        anchor_sx: f32,
        anchor_sy: f32,
        viewport_w: f32,
        viewport_h: f32,
        max_page_width: f32,
        total_height: f32,
    ) {
        let valid_anchor = viewport_w > 1.0
            && viewport_h > 1.0
            && anchor_sx >= 0.0
            && anchor_sx <= viewport_w
            && anchor_sy >= 0.0
            && anchor_sy <= viewport_h;

        let mut sx = if valid_anchor { anchor_sx } else { viewport_w * 0.5 };
        let sy = if valid_anchor { anchor_sy } else { viewport_h * 0.5 };

        let page_left = self.pan_x;
        let page_right = self.pan_x + max_page_width.max(100.0) * self.zoom;
        if page_right > page_left + 1.0 {
            sx = sx.clamp(page_left, page_right);
        }

        self.zoom_at(new_zoom, sx, sy);
        self.clamp_bounds(viewport_w, viewport_h, max_page_width, total_height);
    }
}

#[derive(Clone, Copy, Debug)]
struct TouchSlot {
    x: f32,
    y: f32,
}

/// Tracks 1-finger pan and 2-finger pinch-zoom in screen DIPs.
#[derive(Default, Debug)]
pub struct TouchGestureState {
    contacts: HashMap<u32, TouchSlot>,
}

impl TouchGestureState {
    pub fn on_down(&mut self, id: u32, x: f32, y: f32) {
        if self.contacts.len() < 2 {
            self.contacts.insert(id, TouchSlot { x, y });
        }
    }

    pub fn on_up(&mut self, id: u32) {
        self.contacts.remove(&id);
    }

    pub fn clear(&mut self) {
        self.contacts.clear();
    }

    pub fn is_active(&self, id: u32) -> bool {
        self.contacts.contains_key(&id)
    }

    /// Updates touch slot and applies pan / pinch-zoom to camera. Returns true if camera moved.
    pub fn on_move(&mut self, id: u32, nx: f32, ny: f32, camera: &mut Camera2D) -> bool {
        let Some(&prev) = self.contacts.get(&id) else {
            return false;
        };

        if self.contacts.len() == 1 {
            let dx = nx - prev.x;
            let dy = ny - prev.y;
            self.contacts.insert(id, TouchSlot { x: nx, y: ny });
            if dx.abs() > 0.01 || dy.abs() > 0.01 {
                camera.pan_by(dx, dy);
                return true;
            }
            return false;
        }

        // 2-finger pinch + pan
        let other = self
            .contacts
            .iter()
            .find(|(&oid, _)| oid != id)
            .map(|(_, &slot)| slot);

        self.contacts.insert(id, TouchSlot { x: nx, y: ny });

        let Some(other) = other else {
            return false;
        };

        let old_cx = (prev.x + other.x) * 0.5;
        let old_cy = (prev.y + other.y) * 0.5;
        let new_cx = (nx + other.x) * 0.5;
        let new_cy = (ny + other.y) * 0.5;

        let old_dist = ((prev.x - other.x).hypot(prev.y - other.y)).max(10.0);
        let new_dist = ((nx - other.x).hypot(ny - other.y)).max(10.0);
        let scale = (new_dist / old_dist).clamp(0.5, 2.0);

        camera.pan_by(new_cx - old_cx, new_cy - old_cy);
        camera.zoom_at(camera.zoom * scale, new_cx, new_cy);
        true
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn palm_guard_blocks_touch_during_pen_cooldown() {
        let mut g = PalmRejectionGuard {
            touch_inking_enabled: true,
            ..Default::default()
        };
        assert!(g.should_accept_for_inking(PointerKind::Pen, 0.0, 0.0, 1000));
        assert!(!g.should_accept_for_inking(PointerKind::Touch, 10.0, 10.0, 1200));
        assert!(g.should_accept_for_inking(PointerKind::Touch, 10.0, 10.0, 1400));
        // Large palm contact rejected even after cooldown
        assert!(!g.should_accept_for_inking(PointerKind::Touch, 45.0, 30.0, 2000));
    }

    #[test]
    fn camera_zoom_at_preserves_anchor_point() {
        let mut cam = Camera2D {
            zoom: 1.0,
            pan_x: 50.0,
            pan_y: 40.0,
        };
        let before = cam.screen_to_page(250.0, 190.0);
        cam.zoom_at(2.5, 250.0, 190.0);
        let after = cam.screen_to_page(250.0, 190.0);
        assert!((before.0 - after.0).abs() < 1e-3);
        assert!((before.1 - after.1).abs() < 1e-3);
    }

    #[test]
    fn two_finger_pinch_zooms_camera() {
        let mut cam = Camera2D::default();
        let mut touch = TouchGestureState::default();
        touch.on_down(1, 100.0, 100.0);
        touch.on_down(2, 200.0, 100.0);
        assert!(touch.on_move(2, 300.0, 100.0, &mut cam));
        assert!((cam.zoom - 2.0).abs() < 0.01);
    }

    #[test]
    fn zoom_into_content_centers_when_narrower_and_anchors_inside_page_when_zoomed() {
        let mut cam = Camera2D::default();
        let vw = 1200.0;
        let vh = 800.0;
        let page_w = 794.0;
        let total_h = 1123.0;
        cam.center_page(vw, vh, page_w, total_h);

        // Even if cursor rests outside canvas (e.g. on toolbar y = -20), page stays centered at zoom 1.2
        cam.zoom_into_content(1.2, 50.0, -20.0, vw, vh, page_w, total_h);
        let expected_centered_x = (vw - page_w * cam.zoom) * 0.5;
        assert!((cam.pan_x - expected_centered_x).abs() < 0.01);

        // Zooming closer (3.0x > viewport width) keeps the page within viewport bounds and preserves anchor
        let anchor_x = vw * 0.5;
        let anchor_y = vh * 0.5;
        let before = cam.screen_to_page(anchor_x, anchor_y);
        cam.zoom_into_content(3.0, anchor_x, anchor_y, vw, vh, page_w, total_h);
        let after = cam.screen_to_page(anchor_x, anchor_y);
        assert!((before.0 - after.0).abs() < 1e-3);
        assert!((before.1 - after.1).abs() < 1e-3);
        assert!(cam.pan_x <= 24.0 && cam.pan_x >= vw - page_w * 3.0 - 24.0);
    }
}
