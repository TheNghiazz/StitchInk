use crate::d2d_renderer::D2DRenderer;
use crate::error::{EngineError, EngineResult};
use crate::ink_brushes::ActiveWetInk;
use crate::ink_smoothing::StrokeSmoother;
use crate::palm_camera::{Camera2D, PalmRejectionGuard, TouchGestureState};
use crate::ruler::{RulerHit, RulerState};
use crate::scene::{DocumentScene, InkPoint, InkStroke, PagePayloadDto};
use crate::shapes::{EngineShape, EngineText, ShapeKind};
use crate::types::{PenConfig, PointerKind, TelemetrySnapshotC, ToolMode};
use std::collections::VecDeque;
use std::ffi::c_void;
use std::sync::Once;
use windows::core::{w, PCWSTR};
use windows::Win32::Foundation::{HWND, LPARAM, LRESULT, POINT, RECT, WPARAM};
use windows::Win32::Graphics::Gdi::{InvalidateRect, ScreenToClient, ValidateRect};
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::System::Performance::{QueryPerformanceCounter, QueryPerformanceFrequency};
use windows::Win32::UI::HiDpi::GetDpiForWindow;
use windows::Win32::UI::Input::KeyboardAndMouse::{ReleaseCapture, SetCapture, SetFocus};
use windows::Win32::UI::Input::Pointer::{
    GetPointerDeviceRects, GetPointerInfo, GetPointerPenInfo, GetPointerPenInfoHistory,
    GetPointerTouchInfo, GetPointerType, POINTER_INFO, POINTER_PEN_INFO, POINTER_TOUCH_INFO,
};
use windows::Win32::UI::WindowsAndMessaging::{
    CreateWindowExW, DefWindowProcW, DestroyWindow, GetClientRect, GetMessageExtraInfo,
    GetWindowLongPtrW, LoadCursorW, RegisterClassExW, SetWindowLongPtrW, SetWindowPos, CS_OWNDC,
    GWLP_USERDATA, IDC_ARROW, PT_PEN, PT_TOUCH, SWP_NOACTIVATE, SWP_NOMOVE, SWP_NOZORDER,
    WM_CANCELMODE, WM_CAPTURECHANGED, WM_DISPLAYCHANGE, WM_ERASEBKGND, WM_LBUTTONDOWN,
    WM_LBUTTONUP, WM_MBUTTONDOWN, WM_MBUTTONUP, WM_MOUSEMOVE, WM_MOUSEWHEEL, WM_PAINT,
    WM_POINTERCAPTURECHANGED, WM_POINTERDOWN, WM_POINTERENTER, WM_POINTERLEAVE, WM_POINTERUP,
    WM_POINTERUPDATE, WM_SIZE, WNDCLASSEXW, WS_CHILD, WS_CLIPSIBLINGS, WS_VISIBLE,
};

const WINDOW_CLASS_NAME: PCWSTR = w!("StitchInkV2NativeCanvas");
const MI_WP_SIGNATURE_MASK: u64 = 0xFF51_5700;
const MI_WP_SIGNATURE: u64 = 0xFF51_5700;
const MK_CONTROL_FLAG: u32 = 0x0008;
const MK_SHIFT_FLAG: u32 = 0x0004;

// WinUser.h PEN_FLAG_* & PEN_MASK_* bits
const PEN_FLAG_BARREL: u32 = 0x0000_0001;
const PEN_FLAG_INVERTED: u32 = 0x0000_0002;
const PEN_FLAG_ERASER: u32 = 0x0000_0004;
const PEN_FLAG_ANY_ERASER: u32 = PEN_FLAG_ERASER | PEN_FLAG_INVERTED | PEN_FLAG_BARREL;

const PEN_MASK_PRESSURE: u32 = 0x0000_0001;
const PEN_MASK_TILT_X: u32 = 0x0000_0004;
const PEN_MASK_TILT_Y: u32 = 0x0000_0008;

static REGISTER_CLASS: Once = Once::new();

pub type SceneChangedFn = extern "C" fn(u32, *mut c_void);
pub type ActivePageChangedFn = extern "C" fn(u32, *mut c_void);
pub type AutoAppendPageFn = extern "C" fn(*mut c_void);
pub type TextInsertRequestedFn = extern "C" fn(u32, f32, f32, f32, f32, *mut c_void);
pub type ZoomChangedFn = extern "C" fn(f32, *mut c_void);
pub type SelectionChangedFn = extern "C" fn(u8, u32, *mut c_void);
pub type EraseCompletedFn = extern "C" fn(*mut c_void);

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum RulerDragMode {
    None,
    Move,
    Rotate,
}

#[derive(Clone, Copy)]
struct DeviceRectEntry {
    device_raw: isize,
    dpi_bucket: u32,
    dev: RECT,
    disp: RECT,
}

/// Fixed-capacity stack cache mapping `(sourceDevice, dpi_bucket)` to pointer device/display rects.
#[derive(Default)]
struct DeviceRectCache {
    entries: [Option<DeviceRectEntry>; 8],
    next_slot: usize,
}

impl DeviceRectCache {
    fn lookup(&self, device_raw: isize, dpi_bucket: u32) -> Option<(RECT, RECT)> {
        self.entries.iter().flatten().find_map(|e| {
            if e.device_raw == device_raw && e.dpi_bucket == dpi_bucket {
                Some((e.dev, e.disp))
            } else {
                None
            }
        })
    }

    fn insert(&mut self, device_raw: isize, dpi_bucket: u32, dev: RECT, disp: RECT) {
        for slot in self.entries.iter_mut() {
            if let Some(entry) = slot {
                if entry.device_raw == device_raw {
                    *entry = DeviceRectEntry {
                        device_raw,
                        dpi_bucket,
                        dev,
                        disp,
                    };
                    return;
                }
            }
        }
        for slot in self.entries.iter_mut() {
            if slot.is_none() {
                *slot = Some(DeviceRectEntry {
                    device_raw,
                    dpi_bucket,
                    dev,
                    disp,
                });
                return;
            }
        }
        let idx = self.next_slot % self.entries.len();
        self.next_slot = (idx + 1) % self.entries.len();
        self.entries[idx] = Some(DeviceRectEntry {
            device_raw,
            dpi_bucket,
            dev,
            disp,
        });
    }

    fn clear(&mut self) {
        self.entries = [None; 8];
        self.next_slot = 0;
    }
}

/// Returns true when a frame should render immediately rather than deferring to `WM_PAINT`.
#[inline]
fn should_render_now(slot_ready: bool, force_immediate: bool) -> bool {
    force_immediate || slot_ready
}

pub struct InkEngineInstance {
    pub hwnd: HWND,
    pub renderer: D2DRenderer,
    pub doc: DocumentScene,
    pub pen: PenConfig,
    pub tool: ToolMode,
    /// Default eraser mode is Stroke Eraser (whole stroke = true); Segment Eraser = false.
    pub eraser_whole_stroke: bool,
    pub eraser_radius_px: f32,
    pub active_shape_kind: ShapeKind,
    pub active_shape_filled: bool,
    pub ruler: RulerState,
    pub palm_guard: PalmRejectionGuard,
    pub camera: Camera2D,
    pub touch_gestures: TouchGestureState,

    active_page_index: usize,
    active_pointer_id: Option<u32>,
    active_is_mouse: bool,
    active_is_erasing: bool,
    active_erasing_from_hw: bool,
    active_page_for_stroke: usize,
    active_wet: Option<ActiveWetInk>,
    active_smoother: Option<StrokeSmoother>,
    active_shape_drag: Option<(usize, EngineShape)>,
    active_lasso: Option<(usize, Vec<(f32, f32)>)>,
    active_rect_select: Option<(usize, (f32, f32, f32, f32))>,
    dragging_selection: Option<(usize, (f32, f32))>,
    drag_before_snapshot: Option<(usize, PagePayloadDto)>,
    last_erase_local_pt: Option<(f32, f32)>,
    eraser_cursor_world: Option<(f32, f32, f32)>,

    ruler_drag: RulerDragMode,
    ruler_drag_last_world: (f32, f32),

    middle_panning: bool,
    middle_pan_last: (f32, f32),

    device_rect_cache: DeviceRectCache,
    render_dirty: bool,

    qpc_freq: i64,
    last_auto_append_ms: u64,
    last_device_kind: PointerKind,
    last_pressure: f32,
    last_tilt_x: f32,
    last_tilt_y: f32,
    packet_timestamps_ms: VecDeque<u64>,

    on_scene_changed: Option<SceneChangedFn>,
    on_active_page_changed: Option<ActivePageChangedFn>,
    on_auto_append_page: Option<AutoAppendPageFn>,
    on_text_insert: Option<TextInsertRequestedFn>,
    on_zoom_changed: Option<ZoomChangedFn>,
    on_selection_changed: Option<SelectionChangedFn>,
    on_erase_completed: Option<EraseCompletedFn>,
    last_notified_zoom: f32,
    last_notified_selection: (bool, usize),
    callback_user_data: *mut c_void,

    // User interaction settings (from Settings panel)
    pub back_to_pen_after_erase: bool,
    pub double_tap_zoom_enabled: bool,
    pub writing_area_mode: u32,
    pub auto_scroll_ltr: bool,
    pub input_mode: u32,
    touch_tap_start: Option<(u32, f32, f32, u64)>,
    last_touch_tap: Option<(f32, f32, u64)>,
}

impl InkEngineInstance {
    pub fn create(parent: HWND, width: i32, height: i32, dpi: f32) -> EngineResult<Box<Self>> {
        let hinstance = unsafe {
            GetModuleHandleW(None).map_err(|e| EngineError::win32("GetModuleHandleW", e))?
        };

        REGISTER_CLASS.call_once(|| {
            let wc = WNDCLASSEXW {
                cbSize: std::mem::size_of::<WNDCLASSEXW>() as u32,
                style: CS_OWNDC,
                lpfnWndProc: Some(canvas_wnd_proc),
                hInstance: hinstance.into(),
                hCursor: unsafe { LoadCursorW(None, IDC_ARROW).unwrap_or_default() },
                lpszClassName: WINDOW_CLASS_NAME,
                ..Default::default()
            };
            unsafe {
                let _ = RegisterClassExW(&wc);
            }
        });

        let w = width.max(1);
        let h = height.max(1);

        let hwnd = unsafe {
            CreateWindowExW(
                Default::default(),
                WINDOW_CLASS_NAME,
                w!(""),
                WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS,
                0,
                0,
                w,
                h,
                parent,
                None,
                hinstance,
                None,
            )
            .map_err(|e| EngineError::win32("CreateWindowExW", e))?
        };

        let effective_dpi = {
            let win_dpi = unsafe { GetDpiForWindow(hwnd) } as f32;
            if win_dpi >= 72.0 {
                win_dpi
            } else if dpi >= 72.0 {
                dpi
            } else {
                96.0
            }
        };

        let renderer = match D2DRenderer::new(hwnd, w as u32, h as u32, effective_dpi) {
            Ok(r) => r,
            Err(e) => {
                unsafe {
                    let _ = DestroyWindow(hwnd);
                }
                return Err(e);
            }
        };

        let mut freq = 1_000_000i64;
        unsafe {
            let _ = QueryPerformanceFrequency(&mut freq);
        }

        let doc = DocumentScene::default();
        let mut camera = Camera2D::default();
        let (vw, vh) = renderer.viewport_dip();
        camera.center_page(vw, vh, doc.max_page_width, doc.pages[0].paper.page_height_px);

        let mut engine = Box::new(Self {
            hwnd,
            renderer,
            doc,
            pen: PenConfig::default(),
            tool: ToolMode::Pen,
            eraser_whole_stroke: true,
            eraser_radius_px: 16.0,
            active_shape_kind: ShapeKind::LineSolid,
            active_shape_filled: false,
            ruler: RulerState::default(),
            palm_guard: PalmRejectionGuard::default(),
            camera,
            touch_gestures: TouchGestureState::default(),
            active_page_index: 0,
            active_pointer_id: None,
            active_is_mouse: false,
            active_is_erasing: false,
            active_erasing_from_hw: false,
            active_page_for_stroke: 0,
            active_wet: None,
            active_smoother: None,
            active_shape_drag: None,
            active_lasso: None,
            active_rect_select: None,
            dragging_selection: None,
            drag_before_snapshot: None,
            last_erase_local_pt: None,
            eraser_cursor_world: None,
            ruler_drag: RulerDragMode::None,
            ruler_drag_last_world: (0.0, 0.0),
            middle_panning: false,
            middle_pan_last: (0.0, 0.0),
            device_rect_cache: DeviceRectCache::default(),
            render_dirty: false,
            qpc_freq: freq.max(1),
            last_auto_append_ms: 0,
            last_device_kind: PointerKind::None,
            last_pressure: 0.5,
            last_tilt_x: 0.0,
            last_tilt_y: 0.0,
            packet_timestamps_ms: VecDeque::with_capacity(256),
            on_scene_changed: None,
            on_active_page_changed: None,
            on_auto_append_page: None,
            on_text_insert: None,
            on_zoom_changed: None,
            on_selection_changed: None,
            on_erase_completed: None,
            last_notified_zoom: 1.0,
            last_notified_selection: (false, 0),
            callback_user_data: std::ptr::null_mut(),
            back_to_pen_after_erase: true,
            double_tap_zoom_enabled: true,
            writing_area_mode: 0,
            auto_scroll_ltr: false,
            input_mode: 0,
            touch_tap_start: None,
            last_touch_tap: None,
        });

        let raw_ptr = (&mut *engine as *mut InkEngineInstance) as isize;
        unsafe {
            SetWindowLongPtrW(hwnd, GWLP_USERDATA, raw_ptr);
        }

        let _ = engine.render();
        Ok(engine)
    }

    pub fn set_callbacks(
        &mut self,
        on_scene_changed: Option<SceneChangedFn>,
        on_active_page_changed: Option<ActivePageChangedFn>,
        on_auto_append_page: Option<AutoAppendPageFn>,
        on_text_insert: Option<TextInsertRequestedFn>,
        on_zoom_changed: Option<ZoomChangedFn>,
        user_data: *mut c_void,
    ) {
        self.on_scene_changed = on_scene_changed;
        self.on_active_page_changed = on_active_page_changed;
        self.on_auto_append_page = on_auto_append_page;
        self.on_text_insert = on_text_insert;
        self.on_zoom_changed = on_zoom_changed;
        self.callback_user_data = user_data;
    }

    pub fn set_selection_callback(&mut self, on_selection_changed: Option<SelectionChangedFn>) {
        self.on_selection_changed = on_selection_changed;
    }

    pub fn set_erase_completed_callback(&mut self, on_erase_completed: Option<EraseCompletedFn>) {
        self.on_erase_completed = on_erase_completed;
    }

    pub fn set_interaction_settings(
        &mut self,
        back_to_pen_after_erase: bool,
        double_tap_zoom_enabled: bool,
        writing_area_mode: u32,
        auto_scroll_ltr: bool,
        input_mode: u32,
    ) -> EngineResult<()> {
        self.back_to_pen_after_erase = back_to_pen_after_erase;
        self.double_tap_zoom_enabled = double_tap_zoom_enabled;
        self.writing_area_mode = writing_area_mode.min(3);
        self.auto_scroll_ltr = auto_scroll_ltr;
        self.input_mode = input_mode.min(3);

        // Apply input mode to palm rejection guard
        match self.input_mode {
            1 => {
                // Pen & Touch
                self.palm_guard.touch_inking_enabled = true;
                self.palm_guard.max_finger_contact_dip = 24.0;
            }
            3 => {
                // Touch / Passive stylus
                self.palm_guard.touch_inking_enabled = true;
                self.palm_guard.max_finger_contact_dip = 42.0;
            }
            _ => {
                // 0: Digitizer pen, 2: Pen only (no mouse)
                self.palm_guard.touch_inking_enabled = false;
                self.palm_guard.max_finger_contact_dip = 24.0;
            }
        }

        self.render()
    }

    fn palm_guard_top_y(&self) -> Option<f32> {
        let (_, vh) = self.renderer.viewport_dip();
        match self.writing_area_mode {
            2 => Some(vh * 0.78),
            3 => Some(vh * 0.56),
            _ => None,
        }
    }

    pub fn maybe_notify_selection_changed(&mut self) {
        let has_sel = !self.doc.selection.is_empty();
        let count = self.doc.selection.count();
        let state = (has_sel, count);
        if state != self.last_notified_selection {
            self.last_notified_selection = state;
            if let Some(cb) = self.on_selection_changed {
                cb(u8::from(has_sel), count as u32, self.callback_user_data);
            }
        }
    }

    pub fn notify_scene_changed_public(&self, page_idx: usize) {
        self.notify_scene_changed(page_idx);
    }

    fn maybe_notify_zoom_changed(&mut self) {
        if (self.camera.zoom - self.last_notified_zoom).abs() > 0.005 {
            self.last_notified_zoom = self.camera.zoom;
            if let Some(cb) = self.on_zoom_changed {
                cb(self.camera.zoom, self.callback_user_data);
            }
        }
    }

    fn notify_scene_changed(&self, page_idx: usize) {
        if let Some(cb) = self.on_scene_changed {
            cb(page_idx as u32, self.callback_user_data);
        }
    }

    fn maybe_notify_active_page(&mut self) {
        let (_, vh) = self.renderer.viewport_dip();
        let (_, center_world_y) = self.camera.screen_to_page(0.0, vh * 0.45);
        let idx = self.doc.page_at_viewport_center(center_world_y);
        if idx != self.active_page_index {
            self.active_page_index = idx;
            if let Some(cb) = self.on_active_page_changed {
                cb(idx as u32, self.callback_user_data);
            }
        }
    }

    fn maybe_trigger_auto_append_page(&mut self, force_from_scroll: bool) {
        let now = self.now_ms();
        if now.saturating_sub(self.last_auto_append_ms) < 650 {
            return;
        }
        if force_from_scroll {
            let (_, vh) = self.renderer.viewport_dip();
            let (_, bottom_world_y) = self.camera.screen_to_page(0.0, vh);
            if bottom_world_y < self.doc.total_height + 60.0 {
                return;
            }
        }
        self.last_auto_append_ms = now;
        if let Some(cb) = self.on_auto_append_page {
            cb(self.callback_user_data);
        }
    }

    pub fn now_ms(&self) -> u64 {
        let mut counter = 0i64;
        unsafe {
            let _ = QueryPerformanceCounter(&mut counter);
        }
        ((counter as u128 * 1000) / self.qpc_freq as u128) as u64
    }

    fn record_packet_rate(&mut self, now_ms: u64, count: usize) {
        for _ in 0..count.min(32) {
            self.packet_timestamps_ms.push_back(now_ms);
        }
        while let Some(&front) = self.packet_timestamps_ms.front() {
            if now_ms.saturating_sub(front) > 500 {
                self.packet_timestamps_ms.pop_front();
            } else {
                break;
            }
        }
    }

    pub fn telemetry(&mut self) -> TelemetrySnapshotC {
        let now = self.now_ms();
        while let Some(&front) = self.packet_timestamps_ms.front() {
            if now.saturating_sub(front) > 500 {
                self.packet_timestamps_ms.pop_front();
            } else {
                break;
            }
        }
        TelemetrySnapshotC {
            last_device_kind: self.last_device_kind as u32,
            pointer_hz: (self.packet_timestamps_ms.len() as f32) * 2.0,
            last_pressure: self.last_pressure,
            last_tilt_x: self.last_tilt_x,
            last_tilt_y: self.last_tilt_y,
            stroke_count: self.doc.total_stroke_count() as u32,
            zoom: self.camera.zoom,
            can_undo: u8::from(self.doc.can_undo()),
            can_redo: u8::from(self.doc.can_redo()),
            active_page_index: self.active_page_index as u16,
        }
    }

    pub fn resize(&mut self, width: i32, height: i32, dpi: f32) -> EngineResult<()> {
        let w = width.max(0);
        let h = height.max(0);
        if w > 0 && h > 0 {
            unsafe {
                let _ = SetWindowPos(
                    self.hwnd,
                    HWND::default(),
                    0,
                    0,
                    w,
                    h,
                    SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE,
                );
            }
        }
        let win_dpi = unsafe { GetDpiForWindow(self.hwnd) } as f32;
        let effective_dpi = if dpi >= 72.0 {
            dpi
        } else if win_dpi >= 72.0 {
            win_dpi
        } else {
            self.renderer.dpi()
        };
        self.device_rect_cache.clear();
        self.renderer.resize(w as u32, h as u32, effective_dpi)?;
        self.clamp_camera_bounds();
        self.render()
    }

    pub fn reset_camera(&mut self) -> EngineResult<()> {
        let (vw, vh) = self.renderer.viewport_dip();
        let page_h = self
            .doc
            .pages
            .first()
            .map(|p| p.paper.page_height_px)
            .unwrap_or(1123.0);
        self.camera.center_page(vw, vh, self.doc.max_page_width, page_h);
        self.maybe_notify_active_page();
        self.maybe_notify_zoom_changed();
        self.render()
    }

    pub fn scroll_to_page(&mut self, page_idx: usize) -> EngineResult<()> {
        if let Some(page) = self.doc.pages.get(page_idx) {
            let (vw, _) = self.renderer.viewport_dip();
            self.camera.pan_x = ((vw - self.doc.max_page_width * self.camera.zoom) * 0.5).max(16.0);
            self.camera.pan_y = 20.0 - page.world_y * self.camera.zoom;
            self.active_page_index = page_idx;
            self.render()?;
        }
        Ok(())
    }

    pub fn sync_ruler_to_page_width(&mut self) {
        let page = self
            .doc
            .pages
            .get(self.active_page_index)
            .or_else(|| self.doc.pages.first());
        if let Some(p) = page {
            self.ruler.set_full_page_span(p.world_x, p.paper.page_width_px);
        }
    }

    pub fn set_ruler_visible(&mut self, visible: bool) -> EngineResult<()> {
        self.ruler.visible = visible;
        if visible {
            let (_, vh) = self.renderer.viewport_dip();
            let (_, wy) = self.camera.screen_to_page(0.0, vh * 0.45);
            self.ruler.angle_rad = 0.0;
            self.ruler.cy = wy;
            self.sync_ruler_to_page_width();
        }
        self.render()
    }

    pub fn add_text_at(&mut self, page_idx: usize, x: f32, y: f32, font_size: f32, text: String) -> EngineResult<()> {
        if page_idx >= self.doc.pages.len() || text.trim().is_empty() {
            return Ok(());
        }
        let id = self.doc.next_entity_id();
        self.doc.commit_text(
            page_idx,
            EngineText {
                id,
                x,
                y,
                font_size_px: font_size.clamp(11.0, 72.0),
                color_argb: self.pen.color_argb,
                text,
            },
        );
        self.renderer.invalidate_page(page_idx);
        self.notify_scene_changed(page_idx);
        self.render()
    }

    pub fn is_interacting(&self) -> bool {
        self.active_wet.is_some()
            || self.active_is_erasing
            || self.active_shape_drag.is_some()
            || self.active_lasso.is_some()
            || self.active_rect_select.is_some()
            || self.dragging_selection.is_some()
            || self.middle_panning
            || self.ruler_drag != RulerDragMode::None
    }

    fn render_with_mode(&mut self, is_interactive_frame: bool) -> EngineResult<()> {
        self.render_dirty = false;
        let wet_pair = self
            .active_wet
            .as_mut()
            .map(|w| (self.active_page_for_stroke, w));
        let shape_pair = self
            .active_shape_drag
            .as_ref()
            .map(|(idx, sh)| (*idx, sh));
        let lasso_pair = self
            .active_lasso
            .as_ref()
            .map(|(idx, pts)| (*idx, pts.as_slice()));
        let rect_pair = self.active_rect_select;
        self.renderer.render_frame(
            &self.doc,
            wet_pair,
            shape_pair,
            lasso_pair,
            rect_pair,
            &self.ruler,
            &self.camera,
            self.eraser_cursor_world,
            self.writing_area_mode,
            is_interactive_frame,
        )
    }

    pub fn render(&mut self) -> EngineResult<()> {
        self.render_with_mode(false)
    }

    pub fn render_interactive(&mut self) -> EngineResult<()> {
        self.render_with_mode(true)
    }

    fn request_interactive_render(&mut self) {
        if should_render_now(self.renderer.is_frame_slot_ready(), false) {
            self.render_dirty = false;
            let _ = self.render_interactive();
        } else if !self.render_dirty {
            self.render_dirty = true;
            unsafe {
                let _ = InvalidateRect(self.hwnd, None, false);
            }
        }
    }

    fn client_px_to_dip(&self, x_px: f32, y_px: f32) -> (f32, f32) {
        let scale = 96.0 / self.renderer.dpi();
        (x_px * scale, y_px * scale)
    }

    fn pointer_info_to_dip(&mut self, info: &POINTER_INFO) -> (f32, f32) {
        let mut pt = info.ptPixelLocationRaw;
        if pt.x == 0 && pt.y == 0 {
            pt = info.ptPixelLocation;
        }
        let mut client_pt = pt;
        unsafe {
            let _ = ScreenToClient(self.hwnd, &mut client_pt);
        }

        let mut sub_x = client_pt.x as f32;
        let mut sub_y = client_pt.y as f32;

        let device_raw = info.sourceDevice.0 as isize;
        let dpi_bucket = self.renderer.dpi().round() as u32;
        let rects = if let Some(cached) = self.device_rect_cache.lookup(device_raw, dpi_bucket) {
            Some(cached)
        } else {
            let mut dev_rect = RECT::default();
            let mut disp_rect = RECT::default();
            if unsafe { GetPointerDeviceRects(info.sourceDevice, &mut dev_rect, &mut disp_rect).is_ok() } {
                self.device_rect_cache.insert(device_raw, dpi_bucket, dev_rect, disp_rect);
                Some((dev_rect, disp_rect))
            } else {
                None
            }
        };

        if let Some((dev_rect, disp_rect)) = rects {
            let dev_w = (dev_rect.right - dev_rect.left) as f64;
            let dev_h = (dev_rect.bottom - dev_rect.top) as f64;
            let disp_w = (disp_rect.right - disp_rect.left) as f64;
            let disp_h = (disp_rect.bottom - disp_rect.top) as f64;
            if dev_w > 10.0 && dev_h > 10.0 && disp_w > 10.0 && disp_h > 10.0 {
                let him = info.ptHimetricLocationRaw;
                let exact_screen_x =
                    disp_rect.left as f64 + ((him.x - dev_rect.left) as f64 / dev_w) * disp_w;
                let exact_screen_y =
                    disp_rect.top as f64 + ((him.y - dev_rect.top) as f64 / dev_h) * disp_h;
                let frac_x = exact_screen_x - pt.x as f64;
                let frac_y = exact_screen_y - pt.y as f64;
                if frac_x.abs() <= 1.5 && frac_y.abs() <= 1.5 {
                    sub_x = client_pt.x as f32 + frac_x as f32;
                    sub_y = client_pt.y as f32 + frac_y as f32;
                }
            }
        }

        self.client_px_to_dip(sub_x, sub_y)
    }

    fn start_erasing_at(&mut self, world_pt: (f32, f32), from_hw: bool) {
        let (page_idx, lx, ly) = self.doc.world_to_page(world_pt.0, world_pt.1);
        self.active_page_for_stroke = page_idx;
        self.active_is_erasing = true;
        self.active_erasing_from_hw = from_hw;
        self.last_erase_local_pt = Some((lx, ly));
        self.eraser_cursor_world = Some((world_pt.0, world_pt.1, self.eraser_radius_px));
        self.doc.begin_erase_transaction(page_idx);
        if self.doc.apply_erase_segment(
            page_idx,
            (lx, ly),
            (lx, ly),
            self.eraser_radius_px,
            self.eraser_whole_stroke,
        ) {
            self.renderer.invalidate_page(page_idx);
        }
    }

    fn start_inking_at(
        &mut self,
        world_pt: (f32, f32),
        pressure: f32,
        tilt_x: f32,
        tilt_y: f32,
        now_ms: u64,
    ) {
        let ((snapped_wx, snapped_wy), _) = self.ruler.snap_world_point(world_pt.0, world_pt.1, 18.0);
        let (page_idx, lx, ly) = self.doc.world_to_page(snapped_wx, snapped_wy);
        self.active_page_for_stroke = page_idx;
        let clamped_pressure = pressure.clamp(0.05, 1.0);
        self.active_smoother = Some(StrokeSmoother::new(lx, ly, clamped_pressure, now_ms as i64));
        let id = self.doc.next_entity_id();
        let mut stroke = InkStroke::from_config(id, self.pen);
        stroke.points.push(InkPoint {
            x: lx,
            y: ly,
            pressure: clamped_pressure,
            tilt_x: tilt_x.clamp(-90.0, 90.0),
            tilt_y: tilt_y.clamp(-90.0, 90.0),
            timestamp_ms: now_ms as i64,
        });
        self.active_wet = Some(ActiveWetInk::new(stroke));
    }

    #[allow(clippy::too_many_arguments)]
    fn begin_interaction(
        &mut self,
        pointer_id: Option<u32>,
        is_mouse: bool,
        screen_dip: (f32, f32),
        world_pt: (f32, f32),
        pressure: f32,
        tilt_x: f32,
        tilt_y: f32,
        hw_eraser: bool,
        now_ms: u64,
    ) {
        if self.active_wet.is_some() || self.active_is_erasing || self.active_shape_drag.is_some() {
            self.finish_active_interaction();
        }

        // Check if dragging/rotating the visible ruler first (unless hardware eraser is active)
        if !hw_eraser {
            match self.ruler.hit_test(world_pt.0, world_pt.1) {
                RulerHit::Body => {
                    self.active_pointer_id = pointer_id;
                    self.active_is_mouse = is_mouse;
                    self.ruler_drag = RulerDragMode::Move;
                    self.ruler_drag_last_world = world_pt;
                    return;
                }
                RulerHit::RotateHandle => {
                    self.active_pointer_id = pointer_id;
                    self.active_is_mouse = is_mouse;
                    self.ruler_drag = RulerDragMode::Rotate;
                    self.ruler_drag_last_world = world_pt;
                    return;
                }
                RulerHit::None => {}
            }
        }

        if self.tool == ToolMode::PanZoom && !hw_eraser {
            self.middle_panning = true;
            self.middle_pan_last = screen_dip;
            return;
        }

        if self.tool == ToolMode::Text && !hw_eraser {
            let (page_idx, lx, ly) = self.doc.world_to_page(world_pt.0, world_pt.1);
            if let Some(cb) = self.on_text_insert {
                cb(
                    page_idx as u32,
                    lx,
                    ly,
                    screen_dip.0,
                    screen_dip.1,
                    self.callback_user_data,
                );
            }
            return;
        }

        self.active_pointer_id = pointer_id;
        self.active_is_mouse = is_mouse;

        if hw_eraser || self.tool.is_eraser() {
            self.start_erasing_at(world_pt, hw_eraser);
            let _ = self.render_interactive();
            return;
        }

        if self.tool.is_select() && !hw_eraser {
            let (page_idx, lx, ly) = self.doc.world_to_page(world_pt.0, world_pt.1);
            if !self.doc.selection.is_empty() && self.doc.selection.page_idx == page_idx {
                if let Some((l, t, r, b)) = self.doc.selection.bounds {
                    if lx >= l && lx <= r && ly >= t && ly <= b {
                        if let Some(page) = self.doc.pages.get(page_idx) {
                            self.drag_before_snapshot = Some((page_idx, page.payload()));
                        }
                        self.dragging_selection = Some((page_idx, (lx, ly)));
                        let _ = self.render_interactive();
                        return;
                    }
                }
            }
            if self.doc.clear_selection() {
                self.maybe_notify_selection_changed();
            }
            if self.tool == ToolMode::SelectLasso {
                self.active_lasso = Some((page_idx, vec![(lx, ly)]));
            } else {
                self.active_rect_select = Some((page_idx, (lx, ly, lx, ly)));
            }
            let _ = self.render_interactive();
            return;
        }

        if self.tool == ToolMode::Shape {
            let (page_idx, lx, ly) = self.doc.world_to_page(world_pt.0, world_pt.1);
            let id = self.doc.next_entity_id();
            let shape = EngineShape {
                id,
                kind: self.active_shape_kind as u32,
                filled: self.active_shape_filled && !self.active_shape_kind.is_line_like(),
                x0: lx,
                y0: ly,
                x1: lx + 1.0,
                y1: ly + 1.0,
                color_argb: self.pen.color_argb,
                stroke_width_px: self.pen.base_width_px.clamp(1.5, 24.0),
                opacity: self.pen.opacity,
            };
            self.active_shape_drag = Some((page_idx, shape));
            let _ = self.render_interactive();
            return;
        }

        self.start_inking_at(world_pt, pressure, tilt_x, tilt_y, now_ms);
        let _ = self.render_interactive();
    }

    fn append_ink_point_world(
        &mut self,
        world_pt: (f32, f32),
        pressure: f32,
        tilt_x: f32,
        tilt_y: f32,
        now_ms: u64,
        is_pen: bool,
    ) -> bool {
        let Some(ref mut wet) = self.active_wet else {
            return false;
        };
        let ((snapped_wx, snapped_wy), snapped) = self.ruler.snap_world_point(world_pt.0, world_pt.1, 18.0);
        let page = &self.doc.pages[self.active_page_for_stroke];
        let lx = snapped_wx - page.world_x;
        let ly = snapped_wy - page.world_y;
        let clamped_pressure = pressure.clamp(0.05, 1.0);

        let (fx, fy, fp, predicted_tip) = if let Some(ref mut smoother) = self.active_smoother {
            let (sx, sy, sp) = smoother.filter(lx, ly, clamped_pressure, now_ms as i64);
            if self.ruler.visible && snapped {
                (lx, ly, sp.clamp(0.05, 1.0), None)
            } else {
                (sx, sy, sp.clamp(0.05, 1.0), smoother.predict_tip(7.0, 14.0))
            }
        } else {
            (lx, ly, clamped_pressure, None)
        };

        let min_step_sq = if is_pen { 0.04 } else { 0.36 };
        if let Some(last) = wet.stroke.points.last() {
            let dx = fx - last.x;
            let dy = fy - last.y;
            if dx * dx + dy * dy < min_step_sq && (fp - last.pressure).abs() < 0.04 {
                return false;
            }
        }
        wet.push_point(InkPoint {
            x: fx,
            y: fy,
            pressure: fp,
            tilt_x: tilt_x.clamp(-90.0, 90.0),
            tilt_y: tilt_y.clamp(-90.0, 90.0),
            timestamp_ms: now_ms as i64,
        });
        wet.set_predicted_tip(predicted_tip);
        true
    }

    fn commit_active_wet_only(&mut self) {
        self.active_smoother = None;
        if let Some(wet) = self.active_wet.take() {
            let page_idx = self.active_page_for_stroke;
            let (stroke, gpu_ink, gpu_style) = wet.take_for_dry_bake();
            if !stroke.points.is_empty() && page_idx < self.doc.pages.len() {
                if self.tool == ToolMode::Laserpoint {
                    self.doc.commit_laser_stroke(page_idx, stroke);
                    return;
                }
                let max_y = stroke.max_y();
                let max_x = stroke.points.iter().map(|p| p.x).fold(0.0_f32, f32::max);
                let page_h = self.doc.pages[page_idx].paper.page_height_px;
                let page_world_x = self.doc.pages[page_idx].world_x;
                let paper = self.doc.pages[page_idx].paper;
                self.doc.commit_stroke(page_idx, stroke.clone());
                let prebuilt = gpu_ink.as_ref().zip(gpu_style.as_ref());
                let _ = self
                    .renderer
                    .append_dry_stroke_prebuilt(page_idx, &stroke, prebuilt, &paper);
                self.notify_scene_changed(page_idx);

                if self.auto_scroll_ltr && self.camera.zoom > 1.05 {
                    let (vw, _) = self.renderer.viewport_dip();
                    let stroke_right_sx = self.camera.pan_x + (page_world_x + max_x) * self.camera.zoom;
                    if stroke_right_sx >= vw * 0.76 {
                        let prev_pan_x = self.camera.pan_x;
                        self.camera.pan_by(-(vw * 0.36), 0.0);
                        self.clamp_camera_bounds();
                        if (self.camera.pan_x - prev_pan_x).abs() < 8.0 {
                            // Reached right margin of page: wrap back to left edge and advance down one line
                            self.camera.pan_x = 24.0 - page_world_x * self.camera.zoom;
                            self.camera.pan_by(0.0, -(44.0 * self.camera.zoom));
                            self.clamp_camera_bounds();
                            self.maybe_notify_active_page();
                        }
                    }
                }

                // Automatically append a fresh page when writing near the bottom of the last page
                if page_idx + 1 == self.doc.pages.len() && max_y >= page_h * 0.85 {
                    self.maybe_trigger_auto_append_page(false);
                }
            }
        }
    }

    fn commit_active_erase_only(&mut self) {
        if self.active_is_erasing {
            self.active_is_erasing = false;
            self.active_erasing_from_hw = false;
            self.last_erase_local_pt = None;
            if let Some(page_idx) = self.doc.commit_erase_transaction() {
                self.notify_scene_changed(page_idx);
            }
        }
    }

    pub fn finish_active_interaction(&mut self) {
        let was_pan_or_ruler = self.middle_panning || self.ruler_drag != RulerDragMode::None;
        self.active_pointer_id = None;
        self.active_is_mouse = false;
        self.middle_panning = false;
        self.ruler_drag = RulerDragMode::None;
        self.active_smoother = None;

        if self.active_is_erasing {
            let was_from_hw = self.active_erasing_from_hw;
            self.commit_active_erase_only();
            if !self.tool.is_eraser() {
                self.eraser_cursor_world = None;
            }
            if !was_from_hw && self.tool.is_eraser() && self.back_to_pen_after_erase {
                self.tool = ToolMode::Pen;
                self.eraser_cursor_world = None;
                if let Some(cb) = self.on_erase_completed {
                    cb(self.callback_user_data);
                }
            }
            let _ = self.render();
            return;
        }

        if let Some((page_idx, sh)) = self.active_shape_drag.take() {
            let max_y = sh.y0.max(sh.y1);
            if page_idx < self.doc.pages.len() {
                let page_h = self.doc.pages[page_idx].paper.page_height_px;
                self.doc.commit_shape(page_idx, sh);
                self.renderer.invalidate_page(page_idx);
                self.notify_scene_changed(page_idx);
                if page_idx + 1 == self.doc.pages.len() && max_y >= page_h * 0.85 {
                    self.maybe_trigger_auto_append_page(false);
                }
            }
            let _ = self.render();
            return;
        }

        if let Some((page_idx, _)) = self.dragging_selection.take() {
            if let Some((snap_page, before)) = self.drag_before_snapshot.take() {
                self.doc.record_page_replace_undo(snap_page, before);
            }
            self.notify_scene_changed(page_idx);
            let _ = self.render();
            return;
        }

        if let Some((page_idx, pts)) = self.active_lasso.take() {
            self.doc.select_in_lasso(page_idx, &pts);
            self.maybe_notify_selection_changed();
            let _ = self.render();
            return;
        }

        if let Some((page_idx, (x0, y0, x1, y1))) = self.active_rect_select.take() {
            self.doc.select_in_rect(page_idx, x0, y0, x1, y1);
            self.maybe_notify_selection_changed();
            let _ = self.render();
            return;
        }

        if self.active_wet.is_some() {
            self.commit_active_wet_only();
            let _ = self.render();
        } else if was_pan_or_ruler {
            let _ = self.render();
        }
    }

    fn apply_ruler_drag(&mut self, world_pt: (f32, f32)) -> bool {
        match self.ruler_drag {
            RulerDragMode::None => false,
            RulerDragMode::Move => {
                let dx = world_pt.0 - self.ruler_drag_last_world.0;
                let dy = world_pt.1 - self.ruler_drag_last_world.1;
                self.ruler_drag_last_world = world_pt;
                // When horizontal (spanning edge-to-edge), keep flush with left/right page edges while sliding vertically;
                // allow horizontal translation when rotated.
                if self.ruler.angle_rad.sin().abs() > 0.05 {
                    self.ruler.cx += dx;
                }
                self.ruler.cy += dy;
                true
            }
            RulerDragMode::Rotate => {
                let a0 = (self.ruler_drag_last_world.1 - self.ruler.cy)
                    .atan2(self.ruler_drag_last_world.0 - self.ruler.cx);
                let a1 = (world_pt.1 - self.ruler.cy).atan2(world_pt.0 - self.ruler.cx);
                self.ruler_drag_last_world = world_pt;
                self.ruler.set_angle_snapped(self.ruler.angle_rad + (a1 - a0));
                true
            }
        }
    }

    fn update_selection_drag_world(&mut self, world_pt: (f32, f32)) -> bool {
        if let Some((page_idx, last)) = self.dragging_selection {
            if let Some(page) = self.doc.pages.get(page_idx) {
                let lx = world_pt.0 - page.world_x;
                let ly = world_pt.1 - page.world_y;
                let dx = lx - last.0;
                let dy = ly - last.1;
                if dx.abs() > 0.05 || dy.abs() > 0.05 {
                    self.doc.translate_selection(dx, dy);
                    self.renderer.invalidate_page(page_idx);
                    self.dragging_selection = Some((page_idx, (lx, ly)));
                    return true;
                }
            }
            return false;
        }
        if let Some((page_idx, ref mut pts)) = self.active_lasso {
            if let Some(page) = self.doc.pages.get(page_idx) {
                let lx = world_pt.0 - page.world_x;
                let ly = world_pt.1 - page.world_y;
                let should_push = pts
                    .last()
                    .map(|p| (lx - p.0) * (lx - p.0) + (ly - p.1) * (ly - p.1) >= 4.0)
                    .unwrap_or(true);
                if should_push {
                    pts.push((lx, ly));
                    return true;
                }
            }
            return false;
        }
        if let Some((page_idx, ref mut rect)) = self.active_rect_select {
            if let Some(page) = self.doc.pages.get(page_idx) {
                rect.2 = world_pt.0 - page.world_x;
                rect.3 = world_pt.1 - page.world_y;
                return true;
            }
        }
        false
    }

    fn handle_pointer_down(&mut self, pointer_id: u32) -> bool {
        unsafe {
            let _ = SetFocus(self.hwnd);
        }
        let mut ptype = windows::Win32::UI::WindowsAndMessaging::POINTER_INPUT_TYPE::default();
        if unsafe { GetPointerType(pointer_id, &mut ptype).is_err() } {
            return false;
        }

        let now_ms = self.now_ms();

        if ptype == PT_PEN {
            let mut pen_info = POINTER_PEN_INFO::default();
            if unsafe { GetPointerPenInfo(pointer_id, &mut pen_info).is_err() } {
                return false;
            }
            self.palm_guard.record_pen_activity(now_ms);
            self.touch_gestures.clear();
            let screen_dip = self.pointer_info_to_dip(&pen_info.pointerInfo);
            let world_pt = self.camera.screen_to_page(screen_dip.0, screen_dip.1);
            let pressure = if (pen_info.penMask & PEN_MASK_PRESSURE) != 0 {
                (pen_info.pressure as f32 / 1024.0).clamp(0.05, 1.0)
            } else {
                0.55
            };
            let tilt_x = if (pen_info.penMask & PEN_MASK_TILT_X) != 0 {
                pen_info.tiltX as f32
            } else {
                0.0
            };
            let tilt_y = if (pen_info.penMask & PEN_MASK_TILT_Y) != 0 {
                pen_info.tiltY as f32
            } else {
                0.0
            };
            let hw_eraser = (pen_info.penFlags & PEN_FLAG_ANY_ERASER) != 0;

            self.last_device_kind = PointerKind::Pen;
            self.last_pressure = pressure;
            self.last_tilt_x = tilt_x;
            self.last_tilt_y = tilt_y;
            self.record_packet_rate(now_ms, 1);

            self.begin_interaction(
                Some(pointer_id),
                false,
                screen_dip,
                world_pt,
                pressure,
                tilt_x,
                tilt_y,
                hw_eraser,
                now_ms,
            );
            return true;
        }

        if ptype == PT_TOUCH {
            let mut touch_info = POINTER_TOUCH_INFO::default();
            if unsafe { GetPointerTouchInfo(pointer_id, &mut touch_info).is_err() } {
                return false;
            }
            let (sx, sy) = self.pointer_info_to_dip(&touch_info.pointerInfo);
            // Ignore touches landing inside the active Palm Guard band
            if let Some(guard_top) = self.palm_guard_top_y() {
                if sy >= guard_top {
                    return true;
                }
            }

            let dpi_scale = 96.0 / self.renderer.dpi();
            let cw = (touch_info.rcContactRaw.right - touch_info.rcContactRaw.left).abs() as f32
                * dpi_scale;
            let ch = (touch_info.rcContactRaw.bottom - touch_info.rcContactRaw.top).abs() as f32
                * dpi_scale;

            self.last_device_kind = PointerKind::Touch;

            // Touch Inking (InputMode::PenAndTouch / TouchPassiveStylus):
            // 1st finger draws when touch inking is enabled; a 2nd finger switches to pinch-zoom.
            if self.palm_guard.touch_inking_enabled {
                if self.active_pointer_id.is_none()
                    && self.palm_guard.should_accept_for_inking(PointerKind::Touch, cw, ch, now_ms)
                {
                    let world_pt = self.camera.screen_to_page(sx, sy);
                    self.touch_tap_start = None;
                    self.begin_interaction(
                        Some(pointer_id),
                        false,
                        (sx, sy),
                        world_pt,
                        0.55,
                        0.0,
                        0.0,
                        false,
                        now_ms,
                    );
                    return true;
                } else if self.active_pointer_id.is_some() {
                    // 2nd finger arrived -> finish active 1-finger stroke and fall through to navigation
                    self.finish_active_interaction();
                }
            }

            if self.palm_guard.should_accept_touch_navigation(cw, ch, now_ms) {
                self.touch_gestures.on_down(pointer_id, sx, sy);
                if self.double_tap_zoom_enabled {
                    self.touch_tap_start = Some((pointer_id, sx, sy, now_ms));
                } else {
                    self.touch_tap_start = None;
                }
            }
            return true;
        }

        false
    }

    fn handle_pointer_update(&mut self, pointer_id: u32) -> bool {
        let mut ptype = windows::Win32::UI::WindowsAndMessaging::POINTER_INPUT_TYPE::default();
        if unsafe { GetPointerType(pointer_id, &mut ptype).is_err() } {
            return false;
        }

        let now_ms = self.now_ms();

        if ptype == PT_PEN {
            self.palm_guard.record_pen_hover(true, now_ms);
            let mut pen_info = POINTER_PEN_INFO::default();
            if unsafe { GetPointerPenInfo(pointer_id, &mut pen_info).is_err() } {
                return false;
            }

            let hw_eraser_now = (pen_info.penFlags & PEN_FLAG_ANY_ERASER) != 0;

            // Hovering (not in active stroke): INSTANTLY show/hide eraser cursor ring on hardware signal!
            if self.active_pointer_id != Some(pointer_id) {
                let show_eraser = self.tool.is_eraser() || hw_eraser_now;
                if show_eraser {
                    let (sx, sy) = self.pointer_info_to_dip(&pen_info.pointerInfo);
                    let world_pt = self.camera.screen_to_page(sx, sy);
                    self.eraser_cursor_world = Some((world_pt.0, world_pt.1, self.eraser_radius_px));
                    self.request_interactive_render();
                } else if self.eraser_cursor_world.is_some() {
                    self.eraser_cursor_world = None;
                    self.request_interactive_render();
                }
                return true;
            }

            let mut count = pen_info.pointerInfo.historyCount.clamp(1, 64);
            let mut history = [POINTER_PEN_INFO::default(); 64];
            let ok = unsafe {
                GetPointerPenInfoHistory(pointer_id, &mut count, Some(history.as_mut_ptr())).is_ok()
            };
            let packets: &[POINTER_PEN_INFO] = if ok && count > 0 {
                &history[..(count as usize).min(history.len())]
            } else {
                std::slice::from_ref(&pen_info)
            };

            self.last_device_kind = PointerKind::Pen;
            self.record_packet_rate(now_ms, packets.len());

            let mut needs_render = false;
            for pkt in packets.iter().rev() {
                let (sx, sy) = self.pointer_info_to_dip(&pkt.pointerInfo);
                let world_pt = self.camera.screen_to_page(sx, sy);

                if self.ruler_drag != RulerDragMode::None {
                    if self.apply_ruler_drag(world_pt) {
                        needs_render = true;
                    }
                    continue;
                }

                let pressure = if (pkt.penMask & PEN_MASK_PRESSURE) != 0 {
                    (pkt.pressure as f32 / 1024.0).clamp(0.05, 1.0)
                } else {
                    0.55
                };
                let tilt_x = if (pkt.penMask & PEN_MASK_TILT_X) != 0 {
                    pkt.tiltX as f32
                } else {
                    0.0
                };
                let tilt_y = if (pkt.penMask & PEN_MASK_TILT_Y) != 0 {
                    pkt.tiltY as f32
                } else {
                    0.0
                };
                let pkt_hw_eraser = (pkt.penFlags & PEN_FLAG_ANY_ERASER) != 0;

                self.last_pressure = pressure;
                self.last_tilt_x = tilt_x;
                self.last_tilt_y = tilt_y;

                // ZERO-LIFT INSTANT TRANSITION: switching between Ink <-> Hardware Eraser mid-contact!
                if pkt_hw_eraser && !self.active_is_erasing {
                    self.commit_active_wet_only();
                    self.active_shape_drag = None;
                    self.start_erasing_at(world_pt, true);
                    needs_render = true;
                    continue;
                } else if !pkt_hw_eraser && self.active_is_erasing && self.active_erasing_from_hw && !self.tool.is_eraser() {
                    self.commit_active_erase_only();
                    self.eraser_cursor_world = None;
                    if self.tool == ToolMode::Pen {
                        self.start_inking_at(world_pt, pressure, tilt_x, tilt_y, now_ms);
                    }
                    needs_render = true;
                    continue;
                }

                if self.active_is_erasing {
                    let (p_idx, lx, ly) = self.doc.world_to_page(world_pt.0, world_pt.1);
                    if p_idx != self.active_page_for_stroke {
                        self.commit_active_erase_only();
                        self.start_erasing_at(world_pt, pkt_hw_eraser);
                    } else {
                        let prev = self.last_erase_local_pt.unwrap_or((lx, ly));
                        self.last_erase_local_pt = Some((lx, ly));
                        self.eraser_cursor_world =
                            Some((world_pt.0, world_pt.1, self.eraser_radius_px));
                        if self.doc.apply_erase_segment(
                            p_idx,
                            prev,
                            (lx, ly),
                            self.eraser_radius_px,
                            self.eraser_whole_stroke,
                        ) {
                            self.renderer.invalidate_page(p_idx);
                        }
                    }
                    needs_render = true;
                } else if let Some((s_idx, ref mut sh)) = self.active_shape_drag {
                    let page = &self.doc.pages[s_idx];
                    sh.x1 = world_pt.0 - page.world_x;
                    sh.y1 = world_pt.1 - page.world_y;
                    needs_render = true;
                } else if self.dragging_selection.is_some()
                    || self.active_lasso.is_some()
                    || self.active_rect_select.is_some()
                {
                    if self.update_selection_drag_world(world_pt) {
                        needs_render = true;
                    }
                } else if self.append_ink_point_world(world_pt, pressure, tilt_x, tilt_y, now_ms, true) {
                    needs_render = true;
                }
            }

            if needs_render {
                self.request_interactive_render();
            }
            return true;
        }

        if ptype == PT_TOUCH {
            let mut touch_info = POINTER_TOUCH_INFO::default();
            if unsafe { GetPointerTouchInfo(pointer_id, &mut touch_info).is_err() } {
                return false;
            }
            let (sx, sy) = self.pointer_info_to_dip(&touch_info.pointerInfo);

            // Active single-finger touch inking / erasing / shaping
            if self.active_pointer_id == Some(pointer_id) {
                let world_pt = self.camera.screen_to_page(sx, sy);
                if self.ruler_drag != RulerDragMode::None {
                    if self.apply_ruler_drag(world_pt) {
                        self.request_interactive_render();
                    }
                    return true;
                }
                if self.active_is_erasing {
                    let (p_idx, lx, ly) = self.doc.world_to_page(world_pt.0, world_pt.1);
                    if p_idx != self.active_page_for_stroke {
                        self.commit_active_erase_only();
                        self.start_erasing_at(world_pt, false);
                    } else {
                        let prev = self.last_erase_local_pt.unwrap_or((lx, ly));
                        self.last_erase_local_pt = Some((lx, ly));
                        self.eraser_cursor_world =
                            Some((world_pt.0, world_pt.1, self.eraser_radius_px));
                        if self.doc.apply_erase_segment(
                            p_idx,
                            prev,
                            (lx, ly),
                            self.eraser_radius_px,
                            self.eraser_whole_stroke,
                        ) {
                            self.renderer.invalidate_page(p_idx);
                        }
                    }
                    self.request_interactive_render();
                } else if let Some((s_idx, ref mut sh)) = self.active_shape_drag {
                    let page = &self.doc.pages[s_idx];
                    sh.x1 = world_pt.0 - page.world_x;
                    sh.y1 = world_pt.1 - page.world_y;
                    self.request_interactive_render();
                } else if self.dragging_selection.is_some()
                    || self.active_lasso.is_some()
                    || self.active_rect_select.is_some()
                {
                    if self.update_selection_drag_world(world_pt) {
                        self.request_interactive_render();
                    }
                } else if self.append_ink_point_world(world_pt, 0.55, 0.0, 0.0, now_ms, false) {
                    self.request_interactive_render();
                }
                return true;
            }

            if let Some((tid, tx0, ty0, _)) = self.touch_tap_start {
                if tid == pointer_id && (sx - tx0).hypot(sy - ty0) > 14.0 {
                    self.touch_tap_start = None;
                }
            }

            if self.touch_gestures.is_active(pointer_id) {
                let prev_pan_y = self.camera.pan_y;
                if self.touch_gestures.on_move(pointer_id, sx, sy, &mut self.camera) {
                    self.clamp_camera_bounds();
                    self.maybe_notify_active_page();
                    self.maybe_notify_zoom_changed();
                    if self.camera.pan_y < prev_pan_y {
                        self.maybe_trigger_auto_append_page(true);
                    }
                    self.request_interactive_render();
                }
                return true;
            }
            return true;
        }

        false
    }

    fn handle_pointer_up(&mut self, pointer_id: u32) -> bool {
        let mut ptype = windows::Win32::UI::WindowsAndMessaging::POINTER_INPUT_TYPE::default();
        let got_type = unsafe { GetPointerType(pointer_id, &mut ptype).is_ok() };

        if self.touch_gestures.is_active(pointer_id) {
            self.touch_gestures.on_up(pointer_id);
            if let Some((tid, tx0, ty0, t0)) = self.touch_tap_start.take() {
                let now_ms = self.now_ms();
                if tid == pointer_id && self.double_tap_zoom_enabled && now_ms.saturating_sub(t0) <= 260 {
                    if let Some((lx, ly, lt)) = self.last_touch_tap {
                        if now_ms.saturating_sub(lt) <= 380 && (tx0 - lx).hypot(ty0 - ly) <= 36.0 {
                            self.last_touch_tap = None;
                            let (vw, vh) = self.renderer.viewport_dip();
                            let target_zoom = if self.camera.zoom < 1.35 { 1.85 } else { 1.0 };
                            self.camera.zoom_into_content(
                                target_zoom,
                                tx0,
                                ty0,
                                vw,
                                vh,
                                self.doc.max_page_width,
                                self.doc.total_height,
                            );
                            self.maybe_notify_active_page();
                            self.maybe_notify_zoom_changed();
                            let _ = self.render();
                            return true;
                        }
                    }
                    self.last_touch_tap = Some((tx0, ty0, now_ms));
                }
            }
            return true;
        }

        if self.active_pointer_id == Some(pointer_id) {
            if got_type && ptype == PT_PEN {
                let now_ms = self.now_ms();
                self.palm_guard.record_pen_activity(now_ms);
                let mut pen_info = POINTER_PEN_INFO::default();
                if unsafe { GetPointerPenInfo(pointer_id, &mut pen_info).is_ok() } {
                    let (sx, sy) = self.pointer_info_to_dip(&pen_info.pointerInfo);
                    let world_pt = self.camera.screen_to_page(sx, sy);
                    if self.active_wet.is_some() {
                        let _ = self.append_ink_point_world(
                            world_pt,
                            self.last_pressure,
                            self.last_tilt_x,
                            self.last_tilt_y,
                            now_ms,
                            true,
                        );
                    }
                }
            }
            self.finish_active_interaction();
            return true;
        }

        got_type && (ptype == PT_PEN || ptype == PT_TOUCH)
    }

    fn clamp_camera_bounds(&mut self) {
        let (vw, vh) = self.renderer.viewport_dip();
        self.camera
            .clamp_bounds(vw, vh, self.doc.max_page_width, self.doc.total_height);
    }

    fn is_synthesized_mouse_message() -> bool {
        let extra = unsafe { GetMessageExtraInfo().0 as u64 };
        (extra & MI_WP_SIGNATURE_MASK) == MI_WP_SIGNATURE
    }

    fn unpack_lparam_dip(&self, lparam: LPARAM) -> (f32, f32) {
        let x = (lparam.0 & 0xFFFF) as i16 as f32;
        let y = ((lparam.0 >> 16) & 0xFFFF) as i16 as f32;
        self.client_px_to_dip(x, y)
    }

    fn handle_message(&mut self, msg: u32, wparam: WPARAM, lparam: LPARAM) -> Option<LRESULT> {
        match msg {
            WM_ERASEBKGND => Some(LRESULT(1)),
            WM_PAINT => {
                unsafe {
                    let _ = ValidateRect(self.hwnd, None);
                }
                self.render_dirty = false;
                if self.is_interacting() {
                    let _ = self.render_interactive();
                } else {
                    let _ = self.render();
                }
                Some(LRESULT(0))
            }
            WM_DISPLAYCHANGE => {
                self.device_rect_cache.clear();
                None
            }
            WM_SIZE => {
                let mut rc = RECT::default();
                unsafe {
                    let _ = GetClientRect(self.hwnd, &mut rc);
                }
                let w = (rc.right - rc.left).max(0) as u32;
                let h = (rc.bottom - rc.top).max(0) as u32;
                let dpi = unsafe { GetDpiForWindow(self.hwnd) } as f32;
                let _ = self
                    .renderer
                    .resize(w, h, if dpi >= 72.0 { dpi } else { self.renderer.dpi() });
                self.clamp_camera_bounds();
                let _ = self.render();
                Some(LRESULT(0))
            }
            WM_POINTERENTER => {
                let pid = (wparam.0 & 0xFFFF) as u32;
                let mut ptype = windows::Win32::UI::WindowsAndMessaging::POINTER_INPUT_TYPE::default();
                if unsafe { GetPointerType(pid, &mut ptype).is_ok() } && ptype == PT_PEN {
                    self.palm_guard.record_pen_hover(true, self.now_ms());
                    let mut pen_info = POINTER_PEN_INFO::default();
                    if unsafe { GetPointerPenInfo(pid, &mut pen_info).is_ok() } {
                        if (pen_info.penFlags & PEN_FLAG_ANY_ERASER) != 0 || self.tool.is_eraser() {
                            let (sx, sy) = self.pointer_info_to_dip(&pen_info.pointerInfo);
                            let world_pt = self.camera.screen_to_page(sx, sy);
                            self.eraser_cursor_world =
                                Some((world_pt.0, world_pt.1, self.eraser_radius_px));
                            let _ = self.render();
                        }
                    }
                }
                Some(LRESULT(0))
            }
            WM_POINTERLEAVE => {
                let pid = (wparam.0 & 0xFFFF) as u32;
                let mut info = POINTER_INFO::default();
                if unsafe { GetPointerInfo(pid, &mut info).is_ok() } && info.pointerType == PT_PEN {
                    self.palm_guard.record_pen_hover(false, self.now_ms());
                }
                if self.eraser_cursor_world.is_some() && !self.active_is_erasing {
                    self.eraser_cursor_world = None;
                    let _ = self.render();
                }
                Some(LRESULT(0))
            }
            WM_POINTERDOWN => {
                let pid = (wparam.0 & 0xFFFF) as u32;
                if self.handle_pointer_down(pid) {
                    return Some(LRESULT(0));
                }
                None
            }
            WM_POINTERUPDATE => {
                let pid = (wparam.0 & 0xFFFF) as u32;
                if self.handle_pointer_update(pid) {
                    return Some(LRESULT(0));
                }
                None
            }
            WM_POINTERUP => {
                let pid = (wparam.0 & 0xFFFF) as u32;
                if self.handle_pointer_up(pid) {
                    return Some(LRESULT(0));
                }
                None
            }
            WM_POINTERCAPTURECHANGED | WM_CAPTURECHANGED | WM_CANCELMODE => {
                self.touch_gestures.clear();
                self.finish_active_interaction();
                Some(LRESULT(0))
            }
            WM_LBUTTONDOWN => {
                if Self::is_synthesized_mouse_message() {
                    return Some(LRESULT(0));
                }
                unsafe {
                    let _ = SetFocus(self.hwnd);
                    SetCapture(self.hwnd);
                }
                let screen_dip = self.unpack_lparam_dip(lparam);
                // InputMode::PenOnly (2): mouse pans instead of drawing accidental ink
                if self.input_mode == 2 {
                    self.middle_panning = true;
                    self.middle_pan_last = screen_dip;
                    return Some(LRESULT(0));
                }
                let world_pt = self.camera.screen_to_page(screen_dip.0, screen_dip.1);
                let now_ms = self.now_ms();
                self.last_device_kind = PointerKind::Mouse;
                self.last_pressure = 0.6;
                self.record_packet_rate(now_ms, 1);
                self.begin_interaction(
                    None,
                    true,
                    screen_dip,
                    world_pt,
                    0.6,
                    0.0,
                    0.0,
                    false,
                    now_ms,
                );
                Some(LRESULT(0))
            }
            WM_MOUSEMOVE => {
                if Self::is_synthesized_mouse_message() {
                    return Some(LRESULT(0));
                }
                let (sx, sy) = self.unpack_lparam_dip(lparam);
                if self.middle_panning {
                    let dx = sx - self.middle_pan_last.0;
                    let dy = sy - self.middle_pan_last.1;
                    self.middle_pan_last = (sx, sy);
                    self.camera.pan_by(dx, dy);
                    self.clamp_camera_bounds();
                    self.maybe_notify_active_page();
                    if dy < 0.0 {
                        self.maybe_trigger_auto_append_page(true);
                    }
                    self.request_interactive_render();
                    return Some(LRESULT(0));
                }

                let world_pt = self.camera.screen_to_page(sx, sy);
                if self.ruler_drag != RulerDragMode::None {
                    if self.apply_ruler_drag(world_pt) {
                        self.request_interactive_render();
                    }
                    return Some(LRESULT(0));
                }

                if !self.active_is_mouse {
                    if self.tool.is_eraser() {
                        self.eraser_cursor_world =
                            Some((world_pt.0, world_pt.1, self.eraser_radius_px));
                        self.request_interactive_render();
                    }
                    return Some(LRESULT(0));
                }

                let now_ms = self.now_ms();
                self.last_device_kind = PointerKind::Mouse;
                self.record_packet_rate(now_ms, 1);

                if self.active_is_erasing {
                    let (p_idx, lx, ly) = self.doc.world_to_page(world_pt.0, world_pt.1);
                    if p_idx != self.active_page_for_stroke {
                        self.commit_active_erase_only();
                        self.start_erasing_at(world_pt, false);
                    } else {
                        let prev = self.last_erase_local_pt.unwrap_or((lx, ly));
                        self.last_erase_local_pt = Some((lx, ly));
                        self.eraser_cursor_world =
                            Some((world_pt.0, world_pt.1, self.eraser_radius_px));
                        if self.doc.apply_erase_segment(
                            p_idx,
                            prev,
                            (lx, ly),
                            self.eraser_radius_px,
                            self.eraser_whole_stroke,
                        ) {
                            self.renderer.invalidate_page(p_idx);
                        }
                    }
                    self.request_interactive_render();
                } else if let Some((s_idx, ref mut sh)) = self.active_shape_drag {
                    let page = &self.doc.pages[s_idx];
                    sh.x1 = world_pt.0 - page.world_x;
                    sh.y1 = world_pt.1 - page.world_y;
                    self.request_interactive_render();
                } else if self.dragging_selection.is_some()
                    || self.active_lasso.is_some()
                    || self.active_rect_select.is_some()
                {
                    if self.update_selection_drag_world(world_pt) {
                        self.request_interactive_render();
                    }
                } else if self.append_ink_point_world(world_pt, 0.6, 0.0, 0.0, now_ms, false) {
                    self.request_interactive_render();
                }
                Some(LRESULT(0))
            }
            WM_LBUTTONUP => {
                if Self::is_synthesized_mouse_message() {
                    return Some(LRESULT(0));
                }
                if self.middle_panning || self.active_is_mouse || self.ruler_drag != RulerDragMode::None {
                    unsafe {
                        let _ = ReleaseCapture();
                    }
                    self.finish_active_interaction();
                }
                Some(LRESULT(0))
            }
            WM_MBUTTONDOWN => {
                let (sx, sy) = self.unpack_lparam_dip(lparam);
                self.middle_panning = true;
                self.middle_pan_last = (sx, sy);
                unsafe {
                    SetCapture(self.hwnd);
                }
                Some(LRESULT(0))
            }
            WM_MBUTTONUP => {
                if self.middle_panning {
                    self.middle_panning = false;
                    unsafe {
                        let _ = ReleaseCapture();
                    }
                    let _ = self.render();
                }
                Some(LRESULT(0))
            }
            WM_MOUSEWHEEL => {
                let delta = ((wparam.0 >> 16) & 0xFFFF) as i16 as f32 / 120.0;
                let keys = (wparam.0 & 0xFFFF) as u32;
                let mut pt = POINT {
                    x: (lparam.0 & 0xFFFF) as i16 as i32,
                    y: ((lparam.0 >> 16) & 0xFFFF) as i16 as i32,
                };
                unsafe {
                    let _ = ScreenToClient(self.hwnd, &mut pt);
                }
                let (sx, sy) = self.client_px_to_dip(pt.x as f32, pt.y as f32);
                if (keys & MK_SHIFT_FLAG) != 0 && self.ruler.visible {
                    self.ruler.rotate_by(delta * (5.0_f32.to_radians()));
                } else if (keys & MK_CONTROL_FLAG) != 0 {
                    let factor = if delta > 0.0 {
                        1.12_f32.powf(delta)
                    } else {
                        0.89_f32.powf(-delta)
                    };
                    let (vw, vh) = self.renderer.viewport_dip();
                    self.camera.zoom_into_content(
                        self.camera.zoom * factor,
                        sx,
                        sy,
                        vw,
                        vh,
                        self.doc.max_page_width,
                        self.doc.total_height,
                    );
                    self.maybe_notify_active_page();
                    self.maybe_notify_zoom_changed();
                } else {
                    self.camera.pan_by(0.0, delta * 72.0);
                    self.clamp_camera_bounds();
                    self.maybe_notify_active_page();
                    if delta < 0.0 {
                        self.maybe_trigger_auto_append_page(true);
                    }
                }
                self.request_interactive_render();
                Some(LRESULT(0))
            }
            _ => None,
        }
    }
}

unsafe extern "system" fn canvas_wnd_proc(
    hwnd: HWND,
    msg: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    let ptr = GetWindowLongPtrW(hwnd, GWLP_USERDATA) as *mut InkEngineInstance;
    if !ptr.is_null() {
        let engine = &mut *ptr;
        if let Some(res) = engine.handle_message(msg, wparam, lparam) {
            return res;
        }
    }
    DefWindowProcW(hwnd, msg, wparam, lparam)
}

#[cfg(test)]
mod tests {
    use super::{should_render_now, DeviceRectCache};
    use windows::Win32::Foundation::RECT;

    #[test]
    fn device_rect_cache_hits_same_device_and_invalidates_on_dpi_or_clear() {
        let mut cache = DeviceRectCache::default();
        let dev = RECT {
            left: 0,
            top: 0,
            right: 29600,
            bottom: 18500,
        };
        let disp = RECT {
            left: 0,
            top: 0,
            right: 2560,
            bottom: 1600,
        };

        assert_eq!(cache.lookup(42, 96), None);
        cache.insert(42, 96, dev, disp);

        assert_eq!(cache.lookup(42, 96), Some((dev, disp)));
        assert_eq!(cache.lookup(42, 144), None);
        assert_eq!(cache.lookup(99, 96), None);

        cache.clear();
        assert_eq!(cache.lookup(42, 96), None);
    }

    #[test]
    fn frame_pacing_renders_immediately_when_forced_or_slot_ready_and_defers_when_busy() {
        assert!(should_render_now(false, true));
        assert!(should_render_now(true, false));
        assert!(!should_render_now(false, false));
        assert!(should_render_now(true, true));
    }
}
