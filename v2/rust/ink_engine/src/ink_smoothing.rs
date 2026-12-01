use std::f32::consts::TAU;

const MIN_CUTOFF_HZ: f32 = 1.8;
const SPEED_BETA: f32 = 0.035;
const PRESSURE_ALPHA: f32 = 0.45;
const VELOCITY_EMA_ALPHA: f32 = 0.55;
const MIN_PREDICT_SPEED_PX_MS: f32 = 0.15;

/// Velocity-adaptive 1-Euro-style exponential stroke smoother with a bounded
/// visual-only wet-tip predictor.
///
/// Dry ink points returned by [`StrokeSmoother::filter`] should be committed to
/// stroke storage; any point returned by [`StrokeSmoother::predict_tip`] is
/// strictly visual-only and must never be persisted to `InkStroke.points`.
pub struct StrokeSmoother {
    x: f32,
    y: f32,
    raw_x: f32,
    raw_y: f32,
    pressure: f32,
    vx: f32,
    vy: f32,
    last_timestamp_ms: i64,
}

impl StrokeSmoother {
    pub fn new(x: f32, y: f32, pressure: f32, timestamp_ms: i64) -> Self {
        let safe_x = if x.is_finite() { x } else { 0.0 };
        let safe_y = if y.is_finite() { y } else { 0.0 };
        let safe_p = if pressure.is_finite() { pressure } else { 0.5 };
        Self {
            x: safe_x,
            y: safe_y,
            raw_x: safe_x,
            raw_y: safe_y,
            pressure: safe_p,
            vx: 0.0,
            vy: 0.0,
            last_timestamp_ms: timestamp_ms,
        }
    }

    pub fn filter(&mut self, x: f32, y: f32, pressure: f32, timestamp_ms: i64) -> (f32, f32, f32) {
        if !x.is_finite() || !y.is_finite() {
            return (self.x, self.y, self.pressure);
        }

        let dt_ms = (timestamp_ms - self.last_timestamp_ms).max(1) as f32;
        let dt_sec = dt_ms / 1000.0;
        self.last_timestamp_ms = timestamp_ms.max(self.last_timestamp_ms);

        let dx_raw = x - self.raw_x;
        let dy_raw = y - self.raw_y;
        self.raw_x = x;
        self.raw_y = y;

        let inst_vx = dx_raw / dt_ms;
        let inst_vy = dy_raw / dt_ms;
        self.vx += VELOCITY_EMA_ALPHA * (inst_vx - self.vx);
        self.vy += VELOCITY_EMA_ALPHA * (inst_vy - self.vy);

        let inst_speed_px_s = ((dx_raw * dx_raw + dy_raw * dy_raw).sqrt()) / dt_sec;
        let cutoff_hz = MIN_CUTOFF_HZ + SPEED_BETA * inst_speed_px_s;
        let tau = 1.0 / (TAU * cutoff_hz);
        let alpha = dt_sec / (dt_sec + tau);

        self.x += alpha * (x - self.x);
        self.y += alpha * (y - self.y);
        if pressure.is_finite() {
            self.pressure += PRESSURE_ALPHA * (pressure - self.pressure);
        }

        (self.x, self.y, self.pressure)
    }

    pub fn predict_tip(&self, horizon_ms: f32, max_offset_px: f32) -> Option<(f32, f32, f32)> {
        if !horizon_ms.is_finite()
            || horizon_ms <= 0.0
            || !max_offset_px.is_finite()
            || max_offset_px <= 0.0
        {
            return None;
        }

        let speed_px_ms = (self.vx * self.vx + self.vy * self.vy).sqrt();
        if !speed_px_ms.is_finite() || speed_px_ms < MIN_PREDICT_SPEED_PX_MS {
            return None;
        }

        let mut dx = self.vx * horizon_ms;
        let mut dy = self.vy * horizon_ms;
        let offset_len = (dx * dx + dy * dy).sqrt();
        if offset_len > max_offset_px && offset_len > 1e-6 {
            let scale = max_offset_px / offset_len;
            dx *= scale;
            dy *= scale;
        }

        Some((self.x + dx, self.y + dy, self.pressure))
    }
}

#[cfg(test)]
mod tests {
    use super::StrokeSmoother;

    #[test]
    fn first_point_passes_through_without_lag() {
        let smoother = StrokeSmoother::new(100.0, 200.0, 0.5, 1000);
        assert_eq!(smoother.predict_tip(8.0, 14.0), None);
    }

    #[test]
    fn fast_motion_tracks_closely_while_slow_jitter_is_damped() {
        let mut smoother = StrokeSmoother::new(0.0, 0.0, 0.5, 0);
        let (jx, _jy, _jp) = smoother.filter(0.5, 0.0, 0.5, 16);
        assert!(jx < 0.35, "expected slow jitter to be damped, got jx={jx}");

        let (fx, _fy, _fp) = smoother.filter(40.5, 0.0, 0.8, 24);
        assert!(fx > 34.0, "expected fast motion to track closely, got fx={fx}");
    }

    #[test]
    fn predicted_tip_extends_along_velocity_and_clamps_to_max_offset() {
        let mut smoother = StrokeSmoother::new(10.0, 20.0, 0.6, 0);
        let _ = smoother.filter(30.0, 20.0, 0.6, 4);
        let tip = smoother.predict_tip(8.0, 14.0);
        let (px, py, pp) = tip.expect("expected Some(tip) for fast motion");
        assert!(
            px > 30.0 && px <= 44.0 + 1e-3,
            "expected px in (30.0, 44.0], got px={px}"
        );
        assert!((py - 20.0).abs() < 1e-2, "expected py ~ 20.0, got py={py}");
        assert!((pp - 0.6).abs() < 0.1, "expected pp ~ 0.6, got pp={pp}");
    }

    #[test]
    fn predicted_tip_returns_none_when_pen_is_nearly_stationary() {
        let mut smoother = StrokeSmoother::new(50.0, 50.0, 0.5, 0);
        let _ = smoother.filter(50.1, 50.0, 0.5, 20);
        assert_eq!(smoother.predict_tip(8.0, 14.0), None);
    }

    #[test]
    fn predict_tip_guards_invalid_horizon_and_max_offset() {
        let mut smoother = StrokeSmoother::new(0.0, 0.0, 0.5, 0);
        let _ = smoother.filter(20.0, 0.0, 0.5, 4);
        assert_eq!(smoother.predict_tip(f32::NAN, 14.0), None);
        assert_eq!(smoother.predict_tip(f32::INFINITY, 14.0), None);
        assert_eq!(smoother.predict_tip(0.0, 14.0), None);
        assert_eq!(smoother.predict_tip(-5.0, 14.0), None);
        assert_eq!(smoother.predict_tip(8.0, 0.0), None);
        assert_eq!(smoother.predict_tip(8.0, -2.0), None);
        assert_eq!(smoother.predict_tip(8.0, f32::NAN), None);
    }

    #[test]
    fn duplicate_or_out_of_order_timestamps_stay_finite() {
        let mut smoother = StrokeSmoother::new(10.0, 10.0, 0.5, 100);
        let (x1, y1, p1) = smoother.filter(12.0, 14.0, 0.6, 100);
        let (x2, y2, p2) = smoother.filter(14.0, 18.0, 0.7, 90);
        assert!(x1.is_finite() && y1.is_finite() && p1.is_finite());
        assert!(x2.is_finite() && y2.is_finite() && p2.is_finite());
    }
}
