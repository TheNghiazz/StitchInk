# Low-Latency Ink & Rendering Optimization Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Eliminate ink stutter, frame-queue lag, and stroke-start/pen-up delay in StitchInk v2 so stylus and mouse writing feels instant, smooth, and consistently responsive even on large pages with hundreds of strokes.

**Architecture:** Remove blocking GPU waits and redundant per-packet syscalls/allocations from the Rust Direct2D hot path (`window.rs`, `d2d_renderer.rs`, `ink_brushes.rs`), introduce non-blocking frame pacing with input coalescing + lightweight tip smoothing/prediction + O(1) wet-to-dry GPU ink reuse, and defer expensive UI-thread C# JSON exports/thumbnail rasterization while the user is actively writing (`MainWindow.xaml.cs`, `InkCanvasHost.cs`).

**Tech Stack:** Rust (`windows` crate Direct2D 1.2 `ID2D1Ink` / DXGI flip-model swapchain / Win32 `WM_POINTER`), C# .NET 8 WPF (`HwndHost`, `DispatcherTimer`), xUnit + Cargo test.

**Spec:** User report — *"tối ưu lại nét viết/vẽ vẫn còn tình trạng giật, lag, còn delay khi ra nét gây khó chịu"* — targeting StitchInk v2 (`v2/rust/ink_engine` + `v2/src/StitchInk.V2.App`).

## Global Constraints

- Active codebase is StitchInk v2 under `v2/` (`v2/rust/ink_engine` + `v2/StitchInkV2.sln`).
- Rust builds and tests MUST pass with `$env:PATH = "$env:USERPROFILE\.cargo\bin;$env:PATH"` and `$env:RUSTFLAGS = "-D warnings"` (zero warnings).
- C# builds MUST pass `Release` / `x64` with `-p:TreatWarningsAsErrors=true` (zero warnings).
- All unit test suites (`cargo test`, `StitchInk.V2.Tests`, `InkFlow.Core.Tests`, `InkFlow.Storage.Tests`) MUST pass before completion.
- Keep `ink_engine.dll` FFI ABI backward-compatible with all existing exports.
- Do not sacrifice stroke fidelity: dry committed ink MUST match the user's true smoothed points (any predicted wet tip is strictly visual-only and NEVER committed to `InkStroke.points`).

## Review Focus

- **Very short taps (1-point dots, punctuation like `.`, `i`, `,`):** Smoothing/prediction and non-blocking pacing must still render single-point dots immediately on pen-down and bake them cleanly on pen-up without dropping the dot or leaving a predicted tail behind.
- **Rapid consecutive strokes (fast cursive handwriting with <50ms lift between strokes):** Deferred thumbnail refresh and auto-save must reset/yield whenever a new stroke starts so UI-thread JSON serialization never freezes mid-word, yet still runs once the user pauses.
- **High-DPI / multi-monitor display changes & device lost (`D2DERR_RECREATE_TARGET`):** Cached pointer device rects and cached GPU brushes/styles must be invalidated on `WM_DISPLAYCHANGE`, `resize()`, and `recreate_all_resources()` so coordinates never drift and stale COM objects are never used.
- **Large A2 / zoomed-in pages (`zoom > 2.5x`):** Page GPU cache quantization and interpolation changes must keep text/strokes crisp while bounding VRAM and frame time below 4ms on integrated GPUs.
- **Hardware eraser / barrel button mid-stroke transitions & Highlighter `MIN` blend:** Reusing `ActiveWetInk` GPU objects and brush caches must preserve exact `D2D1_PRIMITIVE_BLEND_MIN` highlighter rendering, Pencil grain brush, and zero-lift hardware eraser switches.

---

## File Structure

- **Create:** `v2/rust/ink_engine/src/ink_smoothing.rs` — Pure, unit-tested lightweight 1-Euro / velocity-adaptive coordinate & pressure smoother + bounded 1-frame wet-tip predictor (zero Win32/GPU deps).
- **Modify:** `v2/rust/ink_engine/src/lib.rs` — Register `mod ink_smoothing;`.
- **Modify:** `v2/rust/ink_engine/src/ink_brushes.rs` — Add reusable solid brush + `ID2D1InkStyle` cache (`InkBrushCache`), support optional visual-only predicted tip segment in `ActiveWetInk`, and expose `ActiveWetInk::take_for_dry_bake()` so `append_dry_stroke` reuses the already-built `ID2D1Ink` + `ID2D1InkStyle` in O(1) without rebuilding geometry.
- **Modify:** `v2/rust/ink_engine/src/d2d_renderer.rs` — Replace blocking 50ms `WaitForSingleObjectEx` with non-blocking frame-ready probe (`try_begin_present` / `is_frame_ready`), cache static shadow/overlay brushes, use hardware bilinear `D2D1_INTERPOLATION_MODE_LINEAR` for supersampled dry page blits during active interaction, cap page texture dimension to `4096px` with `1.5x/2.0x/3.0x` quantization, and add `append_dry_ink_prebuilt(...)` for O(1) pen-up baking.
- **Modify:** `v2/rust/ink_engine/src/window.rs` — Stack-allocate `[POINTER_PEN_INFO; 64]` history buffer, cache `GetPointerDeviceRects` per `(HANDLE, dpi)`, coalesce queued `WM_POINTERUPDATE`/`WM_MOUSEMOVE` messages and schedule non-blocking `WM_PAINT` flush when GPU frame slot is busy (while rendering immediately on `WM_POINTERDOWN`/`WM_LBUTTONDOWN` for 0ms ink onset), integrate `InkSmoother` + predicted wet tip, and expose `is_interacting` telemetry/callback or state flag.
- **Modify:** `v2/rust/ink_engine/src/ffi.rs` & `v2/src/StitchInk.V2.App/Native/InkEngineNative.cs` & `v2/src/StitchInk.V2.App/Controls/InkCanvasHost.cs` — Expose lightweight `ink_engine_is_interacting(engine) -> u8` query so WPF never runs heavy JSON export/thumbnail rebuilds while a stroke is active.
- **Modify:** `v2/src/StitchInk.V2.App/MainWindow.xaml.cs` — Defer `_thumbRefreshTimer` (increase idle delay to `1400ms`, skip when `PagesSidebarBorder` is hidden or `InkHost.IsInteracting` is true, and reschedule if busy) and yield `_autoSaveTimer` if `InkHost.IsInteracting` is true.
- **Test:** `v2/rust/ink_engine/src/ink_smoothing.rs` (`#[cfg(test)]`), `v2/rust/ink_engine/src/d2d_renderer.rs` (`#[cfg(test)]`), `v2/tests/StitchInk.V2.Tests/EngineBridgeTests.cs`.

---

### Task 1: Lightweight Stroke Smoother & Visual-Only Wet Tip Predictor

**Files:**
- Create: `v2/rust/ink_engine/src/ink_smoothing.rs`
- Modify: `v2/rust/ink_engine/src/lib.rs:1-15`
- Test: `v2/rust/ink_engine/src/ink_smoothing.rs`

**Interfaces:**
- Produces:
  - `pub struct StrokeSmoother { ... }`
  - `impl StrokeSmoother { pub fn new(x: f32, y: f32, pressure: f32, timestamp_ms: i64) -> Self; pub fn filter(&mut self, x: f32, y: f32, pressure: f32, timestamp_ms: i64) -> (f32, f32, f32); pub fn predict_tip(&self, horizon_ms: f32, max_offset_px: f32) -> Option<(f32, f32, f32)>; }`

- [ ] **Step 1: Write failing unit tests in `v2/rust/ink_engine/src/ink_smoothing.rs` and declare `mod ink_smoothing;` in `lib.rs`**

```rust
#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn first_point_passes_through_without_lag() {
        let s = StrokeSmoother::new(100.0, 200.0, 0.5, 1000);
        assert_eq!(s.predict_tip(8.0, 14.0), None);
    }

    #[test]
    fn fast_motion_tracks_closely_while_slow_jitter_is_damped() {
        let mut s = StrokeSmoother::new(0.0, 0.0, 0.5, 0);
        // Slow micro-jitter (+/- 0.5px over 16ms) should be strongly attenuated
        let (jx, _, _) = s.filter(0.5, 0.0, 0.5, 16);
        assert!(jx < 0.35, "expected jitter damping, got {jx}");

        // Fast sweep (+40px over 8ms) should follow with minimal lag (alpha near 1.0)
        let (fx, _, _) = s.filter(40.5, 0.0, 0.8, 24);
        assert!(fx > 34.0, "expected low-lag fast tracking, got {fx}");
    }

    #[test]
    fn predicted_tip_extends_along_velocity_and_clamps_to_max_offset() {
        let mut s = StrokeSmoother::new(10.0, 20.0, 0.6, 0);
        let _ = s.filter(30.0, 20.0, 0.6, 4); // 5 px/ms rightward
        let (px, py, pp) = s.predict_tip(8.0, 14.0).expect("prediction for fast stroke");
        assert!(px > 30.0 && px <= 44.0 + 1e-3);
        assert!((py - 20.0).abs() < 1e-2);
        assert!((pp - 0.6).abs() < 0.1);
    }

    #[test]
    fn predicted_tip_returns_none_when_pen_is_nearly_stationary() {
        let mut s = StrokeSmoother::new(50.0, 50.0, 0.5, 0);
        let _ = s.filter(50.1, 50.0, 0.5, 20);
        assert_eq!(s.predict_tip(8.0, 14.0), None);
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `$env:PATH = "$env:USERPROFILE\.cargo\bin;$env:PATH"; cargo test --manifest-path v2\rust\ink_engine\Cargo.toml ink_smoothing`
Expected: FAIL (unimplemented struct/methods).

- [ ] **Step 3: Implement `StrokeSmoother` in `v2/rust/ink_engine/src/ink_smoothing.rs`**

Implement an adaptive exponential smoother (1-Euro-style velocity-scaled cutoff: low cutoff `min_cutoff = 1.8 Hz` at rest, slope `beta = 0.035` so fast strokes approach `alpha -> 0.95+` with near-zero lag; pressure smoothed with `alpha = 0.45`; exponential velocity EMA used for `predict_tip(horizon_ms, max_offset_px)` returning `None` if speed `< 0.15 px/ms` or non-finite, and clamping lookahead distance to `max_offset_px`).

- [ ] **Step 4: Run Rust tests with `-D warnings` to verify they pass**

Run: `$env:PATH = "$env:USERPROFILE\.cargo\bin;$env:PATH"; $env:RUSTFLAGS = "-D warnings"; cargo test --manifest-path v2\rust\ink_engine\Cargo.toml ink_smoothing`
Expected: PASS (4 passed, 0 failed, 0 warnings).

- [ ] **Step 5: Commit**

```powershell
git add v2/rust/ink_engine/src/ink_smoothing.rs v2/rust/ink_engine/src/lib.rs
git commit -m "perf(engine): add velocity-adaptive stroke smoother and bounded wet-tip predictor"
```

---

### Task 2: GPU Brush/Style Cache, Predicted Wet Tip Rendering & O(1) Wet-to-Dry Ink Reuse

**Files:**
- Modify: `v2/rust/ink_engine/src/ink_brushes.rs:1-495`
- Test: `v2/rust/ink_engine/src/ink_brushes.rs`

**Interfaces:**
- Consumes: `StrokeSmoother` (Task 1 — `window.rs` feeds smoothed points & optional predicted tip).
- Produces:
  - `pub struct InkBrushCache { ... }` with `pub fn clear(&mut self)`, `pub fn get_solid_brush(&mut self, dc: &ID2D1DeviceContext2, color: D2D1_COLOR_F) -> EngineResult<ID2D1SolidColorBrush>`, `pub fn get_ink_style(&mut self, dc: &ID2D1DeviceContext2, kind: PenKind) -> EngineResult<ID2D1InkStyle>`, and embedded `pub pencil: PencilGrainCache`.
  - `ActiveWetInk::set_predicted_tip(&mut self, tip: Option<(f32, f32, f32)>)`
  - `ActiveWetInk::draw(&mut self, dc: &ID2D1DeviceContext2, is_dark_paper: bool, cache: &mut InkBrushCache) -> EngineResult<()>`
  - `ActiveWetInk::take_for_dry_bake(self) -> (InkStroke, Option<ID2D1Ink>, Option<ID2D1InkStyle>)`
  - `pub fn draw_prebuilt_ink_d2d(dc: &ID2D1DeviceContext2, stroke: &InkStroke, ink: &ID2D1Ink, style: &ID2D1InkStyle, is_dark_paper: bool, cache: &mut InkBrushCache) -> EngineResult<()>`

- [ ] **Step 1: Write unit test in `v2/rust/ink_engine/src/ink_brushes.rs` pinning predicted-tip isolation and brush cache key quantization**

```rust
#[cfg(test)]
mod tests {
    use super::*;
    use crate::types::PenConfig;

    #[test]
    fn predicted_tip_never_mutates_committed_stroke_points() {
        let mut stroke = InkStroke::from_config("s1".into(), PenConfig::default());
        stroke.points.push(InkPoint { x: 10.0, y: 10.0, pressure: 0.5, tilt_x: 0.0, tilt_y: 0.0, timestamp_ms: 0 });
        stroke.points.push(InkPoint { x: 25.0, y: 10.0, pressure: 0.6, tilt_x: 0.0, tilt_y: 0.0, timestamp_ms: 8 });
        let mut wet = ActiveWetInk::new(stroke);
        wet.set_predicted_tip(Some((34.0, 10.0, 0.6)));
        assert_eq!(wet.stroke.points.len(), 2);
        let (committed, _, _) = wet.take_for_dry_bake();
        assert_eq!(committed.points.len(), 2);
        assert!((committed.points[1].x - 25.0).abs() < 1e-4);
    }

    #[test]
    fn color_cache_key_distinguishes_alpha_and_rgb() {
        let k1 = color_key(D2D1_COLOR_F { r: 1.0, g: 0.0, b: 0.0, a: 1.0 });
        let k2 = color_key(D2D1_COLOR_F { r: 1.0, g: 0.0, b: 0.0, a: 0.5 });
        let k3 = color_key(D2D1_COLOR_F { r: 0.0, g: 0.0, b: 1.0, a: 1.0 });
        assert_ne!(k1, k2);
        assert_ne!(k1, k3);
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `$env:PATH = "$env:USERPROFILE\.cargo\bin;$env:PATH"; cargo test --manifest-path v2\rust\ink_engine\Cargo.toml ink_brushes`
Expected: FAIL (`InkBrushCache` / `set_predicted_tip` / `take_for_dry_bake` / `color_key` not defined).

- [ ] **Step 3: Implement `InkBrushCache`, predicted-tip visual overlay, and `take_for_dry_bake` in `v2/rust/ink_engine/src/ink_brushes.rs`**

- Cache `ID2D1SolidColorBrush` keyed by quantized RGBA `u32` (`color_key`, bounded LRU/small `HashMap` capped at 32 entries) and cache `ID2D1InkStyle` by `PenKind` (only 3 distinct styles: Round, Square, Calligraphy 45°), clearing all caches in `InkBrushCache::clear()` on device recreation.
- In `ActiveWetInk`: store `predicted_tip: Option<(f32, f32, f32)>`. During `draw()`, render the true incremental `ID2D1Ink` first; if `predicted_tip` is `Some((px, py, _))` and `gpu_points.last()` exists and distance is `0.5..=18.0` px, draw a tiny single-segment line/capsule from `last_pt` to `(px, py)` with `last_pt.radius * 2.0` (only on the live backbuffer, never mutating `self.gpu_ink` or `self.stroke.points`!).
- Ensure `ActiveWetInk::take_for_dry_bake(self)` returns `(self.stroke, self.gpu_ink, self.gpu_style)` cleanly without dropping `gpu_ink`, and `draw_prebuilt_ink_d2d` draws that exact `ID2D1Ink` with `InkBrushCache` (preserving `D2D1_PRIMITIVE_BLEND_MIN` for highlighters and `PencilGrainCache` for pencil).

- [ ] **Step 4: Update `d2d_renderer.rs` callers for `InkBrushCache` and run tests**

Run: `$env:PATH = "$env:USERPROFILE\.cargo\bin;$env:PATH"; $env:RUSTFLAGS = "-D warnings"; cargo test --manifest-path v2\rust\ink_engine\Cargo.toml`
Expected: PASS (all Rust tests pass, 0 warnings).

- [ ] **Step 5: Commit**

```powershell
git add v2/rust/ink_engine/src/ink_brushes.rs v2/rust/ink_engine/src/d2d_renderer.rs
git commit -m "perf(engine): cache D2D brushes/styles and reuse live ID2D1Ink on pen-up"
```

---

### Task 3: Non-Blocking DXGI Frame Pacing, Fast Supersampled Page Blits & Bounded Page Cache

**Files:**
- Modify: `v2/rust/ink_engine/src/d2d_renderer.rs:50-935`
- Test: `v2/rust/ink_engine/src/d2d_renderer.rs`

**Interfaces:**
- Consumes: `InkBrushCache`, `draw_prebuilt_ink_d2d` (Task 2).
- Produces:
  - `pub fn is_frame_slot_ready(&self) -> bool` (non-blocking `WaitForSingleObjectEx(handle, 0, false) == WAIT_OBJECT_0`)
  - `pub fn compute_page_cache_scale(dpi: f32, zoom: f32, page_w: f32, page_h: f32) -> f32` (pure helper)
  - `pub fn append_dry_stroke_prebuilt(&mut self, page_idx: usize, stroke: &InkStroke, prebuilt: Option<(&ID2D1Ink, &ID2D1InkStyle)>, paper: &PaperConfig) -> EngineResult<()>`
  - `render_frame(..., is_interactive_frame: bool) -> EngineResult<()>` (uses `D2D1_INTERPOLATION_MODE_LINEAR` when `is_interactive_frame` is true or `zoom <= 1.05`, and skips blocking 50ms waits when `is_interactive_frame` is true; uses short 8ms max wait only for non-interactive static repaints)

- [ ] **Step 1: Write unit tests in `v2/rust/ink_engine/src/d2d_renderer.rs` for page cache scale quantization and VRAM cap**

```rust
#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn page_cache_scale_stays_sharp_and_respects_4096_cap_on_a2_pages() {
        let a4_1x = compute_page_cache_scale(96.0, 1.0, 794.0, 1123.0);
        assert!((a4_1x - 1.5).abs() < 1e-3 || (a4_1x - 2.0).abs() < 1e-3);

        let a2_zoomed = compute_page_cache_scale(144.0, 2.5, 1588.0, 2246.0);
        assert!(2246.0 * a2_zoomed <= 4096.5, "exceeded 4096px VRAM cap: {}", 2246.0 * a2_zoomed);
        assert!(a2_zoomed >= 1.0);
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `$env:PATH = "$env:USERPROFILE\.cargo\bin;$env:PATH"; cargo test --manifest-path v2\rust\ink_engine\Cargo.toml d2d_renderer`
Expected: FAIL (`compute_page_cache_scale` not defined).

- [ ] **Step 3: Implement non-blocking frame pacing, cached shadow/overlay brushes, fast interactive page blits, and `append_dry_stroke_prebuilt` in `v2/rust/ink_engine/src/d2d_renderer.rs`**

- Extract `compute_page_cache_scale(dpi, zoom, page_w, page_h)` using `MAX_PAGE_TEX_DIM = 4096.0` and quantization tiers `<= 1.5 -> 1.5`, `<= 2.25 -> 2.0`, `> 2.25 -> 3.0`, clamped by `max_fit_scale` and `>= 1.0`.
- Replace the unconditional 50ms `WaitForSingleObjectEx(self.frame_latency_waitable, 50, false)` in `render_frame`:
  - Add `pub fn is_frame_slot_ready(&self) -> bool` checking `WaitForSingleObjectEx(handle, 0, false) == WAIT_OBJECT_0` (returns `true` if handle is invalid).
  - Inside `render_frame(..., is_interactive_frame: bool)`: if `is_interactive_frame`, do a `0ms` poll only (never block the Win32 input pump!); if static frame (`!is_interactive_frame`), wait at most `8ms`.
- Use `self.brush_cache.get_solid_brush(...)` for page drop shadows and eraser ring instead of allocating fresh `ID2D1SolidColorBrush` objects every frame.
- Use `D2D1_INTERPOLATION_MODE_LINEAR` when `is_interactive_frame || (camera.zoom - 1.0).abs() < 0.02`, and `D2D1_INTERPOLATION_MODE_HIGH_QUALITY_CUBIC` otherwise.
- Implement `append_dry_stroke_prebuilt`: if `Some((ink, style))` is provided and `stroke.points.len() >= 2`, call `draw_prebuilt_ink_d2d` directly on the cached dry page bitmap (O(1) bake); otherwise fall back to `draw_stroke_d2d` (covers 1-point dot taps!).

- [ ] **Step 4: Run Rust tests with `-D warnings` to verify they pass**

Run: `$env:PATH = "$env:USERPROFILE\.cargo\bin;$env:PATH"; $env:RUSTFLAGS = "-D warnings"; cargo test --manifest-path v2\rust\ink_engine\Cargo.toml`
Expected: PASS (0 warnings).

- [ ] **Step 5: Commit**

```powershell
git add v2/rust/ink_engine/src/d2d_renderer.rs
git commit -m "perf(engine): remove blocking 50ms swapchain wait and optimize page cache blits"
```

---

### Task 4: Zero-Alloc Pointer Pipeline, Cached Device Rects, Input Coalescing & Non-Blocking Render Scheduling

**Files:**
- Modify: `v2/rust/ink_engine/src/window.rs:65-1600`
- Modify: `v2/rust/ink_engine/src/ffi.rs:650-710`
- Modify: `v2/src/StitchInk.V2.App/Native/InkEngineNative.cs:135-165`
- Modify: `v2/src/StitchInk.V2.App/Controls/InkCanvasHost.cs:60-115,455-485`

**Interfaces:**
- Consumes: `StrokeSmoother` (Task 1), `ActiveWetInk::set_predicted_tip` / `take_for_dry_bake` (Task 2), `D2DRenderer::is_frame_slot_ready` / `append_dry_stroke_prebuilt` / `render_frame(..., is_interactive_frame)` (Task 3).
- Produces:
  - Rust FFI: `#[no_mangle] pub unsafe extern "C" fn ink_engine_is_interacting(engine: *mut c_void) -> u8`
  - C# `InkCanvasHost`: `public bool IsInteracting { get; }`

- [ ] **Step 1: Write unit test in `v2/rust/ink_engine/src/window.rs` (or `scene.rs`) verifying `is_interacting` state transitions**

Add a focused check in `EngineBridgeTests.cs` confirming `InkEngineNative` / `InkCanvasHost` exposes `IsInteracting` (default `false` before engine init) and a Rust test checking `device_rect_cache` invalidation logic.

- [ ] **Step 2: Optimize `v2/rust/ink_engine/src/window.rs` hot input & render path**

Apply all 5 surgical optimizations in `window.rs`:
1. **Stack-allocated pen history buffer:** Replace `let mut history = vec![POINTER_PEN_INFO::default(); count as usize];` with `let mut history = [POINTER_PEN_INFO::default(); 64];` (zero heap allocation per `WM_POINTERUPDATE`).
2. **Cache `GetPointerDeviceRects`:** Add `cached_device_rects: Option<(HANDLE, RECT, RECT)>` on `InkEngineInstance`. Look up by `info.sourceDevice` before calling Win32 `GetPointerDeviceRects`; invalidate on `resize()` and `WM_DISPLAYCHANGE` (`0x007E`).
3. **Integrate `StrokeSmoother` & predicted wet tip:** Store `active_smoother: Option<StrokeSmoother>` initialized in `start_inking_at(...)`, filter incoming pen/mouse/touch coordinates in `append_ink_point_world(...)`, update `wet.set_predicted_tip(smoother.predict_tip(7.0, 14.0))` on live updates, and clear `active_smoother` on `commit_active_wet_only` / `finish_active_interaction`.
4. **O(1) pen-up baking:** In `commit_active_wet_only()`, use `let (stroke, gpu_ink, gpu_style) = wet.take_for_dry_bake();` and call `self.renderer.append_dry_stroke_prebuilt(page_idx, &stroke, prebuilt, &paper)` so lifting the pen never rebuilds the GPU `ID2D1Ink`.
5. **Non-blocking frame pacing & `WM_PAINT` coalescing:**
   - Add `render_dirty: bool` to `InkEngineInstance`.
   - Add `request_interactive_render(&mut self)`:
     - If `self.renderer.is_frame_slot_ready()` is `true`: clear `self.render_dirty = false` and immediately call `self.render_interactive()`.
     - Otherwise: set `self.render_dirty = true` and call `InvalidateRect(self.hwnd, None, false)` so Windows drains all queued `WM_POINTERUPDATE` / `WM_MOUSEMOVE` packets first and dispatches a single coalesced `WM_PAINT` as soon as the queue is empty!
   - On `WM_POINTERDOWN` / `WM_LBUTTONDOWN` (stroke start) and `WM_POINTERUP` / `WM_LBUTTONUP` (stroke commit): render immediately (0ms stroke-start visual onset!).
   - On `WM_POINTERUPDATE` / `WM_MOUSEMOVE` / `WM_MOUSEWHEEL`: call `request_interactive_render()`.
   - In `WM_PAINT`: always clear `render_dirty = false` and call `render_interactive()` when actively interacting or `render()` when idle.
6. **Expose `is_interacting(&self) -> bool`:** Returns `self.active_wet.is_some() || self.active_is_erasing || self.active_shape_drag.is_some() || self.active_lasso.is_some() || self.active_rect_select.is_some() || self.dragging_selection.is_some() || self.middle_panning || self.ruler_drag != RulerDragMode::None`.
7. Export `ink_engine_is_interacting` in `v2/rust/ink_engine/src/ffi.rs`, declare it in `InkEngineNative.cs`, and expose `public bool IsInteracting` on `InkCanvasHost.cs`.

- [ ] **Step 3: Run Rust tests + release build (`-D warnings`)**

Run: `$env:PATH = "$env:USERPROFILE\.cargo\bin;$env:PATH"; $env:RUSTFLAGS = "-D warnings"; cargo test --manifest-path v2\rust\ink_engine\Cargo.toml; cargo build --release --manifest-path v2\rust\ink_engine\Cargo.toml`
Expected: PASS (0 warnings, `ink_engine.dll` rebuilt cleanly).

- [ ] **Step 4: Commit**

```powershell
git add v2/rust/ink_engine/src/window.rs v2/rust/ink_engine/src/ffi.rs v2/src/StitchInk.V2.App/Native/InkEngineNative.cs v2/src/StitchInk.V2.App/Controls/InkCanvasHost.cs
git commit -m "perf(engine): coalesce pointer updates, cache device rects, and eliminate hot-path allocations"
```

---

### Task 5: Defer UI-Thread Thumbnail Rasterization & Auto-Save While Actively Writing

**Files:**
- Modify: `v2/src/StitchInk.V2.App/MainWindow.xaml.cs:170-200,1585-1620`
- Test: `v2/tests/StitchInk.V2.Tests/EngineBridgeTests.cs`

**Interfaces:**
- Consumes: `InkCanvasHost.IsInteracting` (Task 4).
- Produces: Smooth idle-gated thumbnail refresh & auto-save scheduling in `MainWindow.xaml.cs` so UI-thread JSON serialization never pauses mid-sentence handwriting.

- [ ] **Step 1: Add unit test in `v2/tests/StitchInk.V2.Tests/EngineBridgeTests.cs` for `InkCanvasHost.IsInteracting` default & deferred-idle behavior**

Verify `InkCanvasHost` reports `IsInteracting == false` when uninitialized and compiles cleanly against `ink_engine_is_interacting`.

- [ ] **Step 2: Update `_thumbRefreshTimer`, `_autoSaveTimer`, and `ScheduleThumbnailRefresh` in `v2/src/StitchInk.V2.App/MainWindow.xaml.cs`**

- Increase `_thumbRefreshTimer.Interval` from `420ms` to `1400ms` so writing consecutive words does NOT trigger full-page JSON serialization + WPF `RenderTargetBitmap` rebuild between every word.
- Inside `_thumbRefreshTimer.Tick`:
  - If `!_pagesPaneVisible` (Pages Sidebar is hidden), skip thumbnail rasterization completely (keep `_pendingThumbPageIdx` and refresh lazily when the user re-opens Pages Sidebar in `OnTogglePagesPaneClick` / `OnEngineZoomChanged`!).
  - If `InkHost.IsInteracting` is `true`, restart `_thumbRefreshTimer` and return immediately — NEVER stall an active stroke!
- Inside `_autoSaveTimer.Tick`:
  - If `InkHost.IsInteracting` is `true`, restart `_autoSaveTimer` (e.g. re-check after 2s) and return immediately so `FlushAllPagesFromEngine()` never interrupts an active stroke!
- In `OnEngineSceneChanged(int pageIdx)`:
  - Only call `ScheduleThumbnailRefresh(pageIdx)` when `_pagesPaneVisible` is `true` (otherwise record `_pendingThumbPageIdx = pageIdx` for lazy refresh when sidebar becomes visible).

- [ ] **Step 3: Full verification build, all unit tests, and publish refresh**

Run:
1. `$env:PATH = "$env:USERPROFILE\.cargo\bin;$env:PATH"; $env:RUSTFLAGS = "-D warnings"; cargo test --manifest-path v2\rust\ink_engine\Cargo.toml; cargo build --release --manifest-path v2\rust\ink_engine\Cargo.toml`
2. `dotnet build v2\StitchInkV2.sln -c Release -p:Platform=x64 -p:TreatWarningsAsErrors=true`
3. `dotnet test v2\tests\StitchInk.V2.Tests\StitchInk.V2.Tests.csproj -c Release -p:Platform=x64 --no-build`
4. `dotnet test tests\InkFlow.Core.Tests\InkFlow.Core.Tests.csproj -c Release`
5. `dotnet test tests\InkFlow.Storage.Tests\InkFlow.Storage.Tests.csproj -c Release`
6. Refresh `v2\artifacts\StitchInkV2\StitchInkV2.exe` via `dotnet publish` (when not running).

Expected: 0 warnings, 0 errors, 100% tests passing, refreshed `StitchInkV2.exe`.

- [ ] **Step 4: Commit & push to GitHub (`origin main`)**

```powershell
git add v2/src/StitchInk.V2.App/MainWindow.xaml.cs v2/tests/StitchInk.V2.Tests/EngineBridgeTests.cs
git commit -m "perf(v2): defer thumbnail rebuild and autosave while actively writing"
git push origin main
```
