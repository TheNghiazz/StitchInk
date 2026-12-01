use crate::error::{
    ffi_guard, last_error_ptr, EngineError, EngineResult, ERR_INVALID_ARG, ERR_JSON, ERR_NULL_PTR,
};
use crate::scene::{EngineImage, PagePayloadDto};
use crate::shapes::ShapeKind;
use crate::types::{PaperConfig, PaperConfigC, PenConfig, PenConfigC, TelemetrySnapshotC, ToolMode};
use crate::window::{
    ActivePageChangedFn, AutoAppendPageFn, EraseCompletedFn, InkEngineInstance, SceneChangedFn,
    SelectionChangedFn, TextInsertRequestedFn, ZoomChangedFn,
};
use std::ffi::{c_char, c_void, CStr, CString};
use windows::Win32::Foundation::HWND;
use windows::Win32::UI::WindowsAndMessaging::{DestroyWindow, SetWindowLongPtrW, GWLP_USERDATA};

unsafe fn engine_mut<'a>(ptr: *mut c_void) -> EngineResult<&'a mut InkEngineInstance> {
    if ptr.is_null() {
        return Err(EngineError::new(ERR_NULL_PTR, "Engine handle is null"));
    }
    Ok(&mut *(ptr as *mut InkEngineInstance))
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_create(
    parent_hwnd: isize,
    width: i32,
    height: i32,
    dpi: f32,
    out_engine: *mut *mut c_void,
) -> i32 {
    ffi_guard(|| {
        if out_engine.is_null() {
            return Err(EngineError::new(ERR_NULL_PTR, "out_engine is null"));
        }
        *out_engine = std::ptr::null_mut();
        if parent_hwnd == 0 {
            return Err(EngineError::new(ERR_INVALID_ARG, "parent_hwnd is 0"));
        }
        let parent = HWND(parent_hwnd as *mut c_void);
        let boxed = InkEngineInstance::create(parent, width, height, dpi)?;
        *out_engine = Box::into_raw(boxed) as *mut c_void;
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_destroy(engine: *mut c_void) -> i32 {
    ffi_guard(|| {
        if engine.is_null() {
            return Ok(());
        }
        let raw = engine as *mut InkEngineInstance;
        let hwnd = (*raw).hwnd;
        (*raw).set_callbacks(None, None, None, None, None, std::ptr::null_mut());
        (*raw).set_selection_callback(None);
        (*raw).set_erase_completed_callback(None);
        SetWindowLongPtrW(hwnd, GWLP_USERDATA, 0);
        let _ = DestroyWindow(hwnd);
        let _ = Box::from_raw(raw);
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_get_hwnd(engine: *mut c_void) -> isize {
    if engine.is_null() {
        return 0;
    }
    let raw = engine as *const InkEngineInstance;
    (*raw).hwnd.0 as isize
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_is_interacting(engine: *mut c_void) -> u8 {
    if engine.is_null() {
        return 0;
    }
    let raw = engine as *const InkEngineInstance;
    u8::from((*raw).is_interacting())
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_resize(
    engine: *mut c_void,
    width: i32,
    height: i32,
    dpi: f32,
) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        eng.resize(width, height, dpi)
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_set_pen(engine: *mut c_void, cfg: *const PenConfigC) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        if cfg.is_null() {
            return Err(EngineError::new(ERR_NULL_PTR, "cfg is null"));
        }
        eng.pen = PenConfig::from(*cfg);
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_set_tool(
    engine: *mut c_void,
    tool_mode: u32,
    eraser_radius_px: f32,
    eraser_whole_stroke: u8,
) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        let prev_tool = eng.tool;
        let next_tool = ToolMode::from_u32(tool_mode);
        eng.tool = next_tool;
        if eraser_radius_px.is_finite() {
            eng.eraser_radius_px = eraser_radius_px.clamp(4.0, 96.0);
        }
        eng.eraser_whole_stroke = eraser_whole_stroke != 0;

        let mut needs_render = false;
        if prev_tool == ToolMode::Laserpoint && next_tool != ToolMode::Laserpoint {
            if eng.doc.clear_laser_strokes() {
                needs_render = true;
            }
        }
        if !next_tool.is_select() && eng.doc.clear_selection() {
            eng.maybe_notify_selection_changed();
            needs_render = true;
        }
        if needs_render {
            eng.render()?;
        }
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_set_shape_mode(
    engine: *mut c_void,
    shape_kind: u32,
    filled: u8,
) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        let prev_tool = eng.tool;
        eng.active_shape_kind = ShapeKind::from_u32(shape_kind);
        eng.active_shape_filled = filled != 0;
        eng.tool = ToolMode::Shape;
        let mut needs_render = false;
        if prev_tool == ToolMode::Laserpoint && eng.doc.clear_laser_strokes() {
            needs_render = true;
        }
        if eng.doc.clear_selection() {
            eng.maybe_notify_selection_changed();
            needs_render = true;
        }
        if needs_render {
            eng.render()?;
        }
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_focus_canvas(engine: *mut c_void) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        let _ = windows::Win32::UI::Input::KeyboardAndMouse::SetFocus(eng.hwnd);
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_clear_laser_strokes(engine: *mut c_void) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        if eng.doc.clear_laser_strokes() {
            eng.render()?;
        }
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_delete_selection(engine: *mut c_void) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        if let Some(page_idx) = eng.doc.delete_selection() {
            eng.renderer.invalidate_page(page_idx);
            eng.maybe_notify_selection_changed();
            eng.notify_scene_changed_public(page_idx);
            eng.render()?;
        }
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_clear_selection(engine: *mut c_void) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        if eng.doc.clear_selection() {
            eng.maybe_notify_selection_changed();
            eng.render()?;
        }
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_export_selection_json(
    engine: *mut c_void,
    out_json: *mut *mut c_char,
) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        if out_json.is_null() {
            return Err(EngineError::new(ERR_NULL_PTR, "out_json is null"));
        }
        *out_json = std::ptr::null_mut();
        let payload = eng.doc.export_selection_payload().unwrap_or_default();
        let json = serde_json::to_string(&payload)
            .map_err(|e| EngineError::new(ERR_JSON, format!("JSON serialize failed: {e}")))?;
        let cstr = CString::new(json)
            .map_err(|e| EngineError::new(ERR_JSON, format!("CString failed: {e}")))?;
        *out_json = cstr.into_raw();
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_paste_to_page_json(
    engine: *mut c_void,
    page_idx: u32,
    json_utf8: *const c_char,
    offset_x: f32,
    offset_y: f32,
) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        if json_utf8.is_null() {
            return Err(EngineError::new(ERR_NULL_PTR, "json_utf8 is null"));
        }
        let s = CStr::from_ptr(json_utf8)
            .to_str()
            .map_err(|e| EngineError::new(ERR_JSON, format!("Invalid UTF-8: {e}")))?;
        let payload: PagePayloadDto = serde_json::from_str(s)
            .map_err(|e| EngineError::new(ERR_JSON, format!("JSON parse failed: {e}")))?;
        let idx = page_idx as usize;
        if eng.doc.paste_payload(idx, payload, offset_x, offset_y) {
            eng.renderer.invalidate_page(idx);
            eng.maybe_notify_selection_changed();
            eng.notify_scene_changed_public(idx);
            eng.render()?;
        }
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_clone_selection(
    engine: *mut c_void,
    offset_x: f32,
    offset_y: f32,
) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        if let Some(page_idx) = eng.doc.clone_selection(offset_x, offset_y) {
            eng.renderer.invalidate_page(page_idx);
            eng.maybe_notify_selection_changed();
            eng.notify_scene_changed_public(page_idx);
            eng.render()?;
        }
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_align_selection(
    engine: *mut c_void,
    align_mode: u32,
) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        if let Some(page_idx) = eng.doc.align_selection(align_mode) {
            eng.renderer.invalidate_page(page_idx);
            eng.notify_scene_changed_public(page_idx);
            eng.render()?;
        }
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_replace_selection_json(
    engine: *mut c_void,
    json_utf8: *const c_char,
    select_inserted: u8,
) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        if json_utf8.is_null() {
            return Err(EngineError::new(ERR_NULL_PTR, "json_utf8 is null"));
        }
        let s = CStr::from_ptr(json_utf8)
            .to_str()
            .map_err(|e| EngineError::new(ERR_JSON, format!("Invalid UTF-8: {e}")))?;
        let payload: PagePayloadDto = serde_json::from_str(s)
            .map_err(|e| EngineError::new(ERR_JSON, format!("JSON parse failed: {e}")))?;
        if let Some(page_idx) = eng
            .doc
            .replace_selection_payload(payload, select_inserted != 0)
        {
            eng.renderer.invalidate_page(page_idx);
            eng.maybe_notify_selection_changed();
            eng.notify_scene_changed_public(page_idx);
            eng.render()?;
        }
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_add_image_bgra(
    engine: *mut c_void,
    page_idx: u32,
    x: f32,
    y: f32,
    width: f32,
    height: f32,
    bgra_ptr: *const u8,
    px_width: u32,
    px_height: u32,
) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        if bgra_ptr.is_null() || px_width == 0 || px_height == 0 {
            return Err(EngineError::new(ERR_INVALID_ARG, "Invalid image buffer"));
        }
        let len = (px_width as usize)
            .checked_mul(px_height as usize)
            .and_then(|v| v.checked_mul(4))
            .ok_or_else(|| EngineError::new(ERR_INVALID_ARG, "Image size overflow"))?;
        let data = std::slice::from_raw_parts(bgra_ptr, len).to_vec();
        let idx = page_idx as usize;
        let id = eng.doc.next_entity_id();
        let img = EngineImage {
            id,
            x,
            y,
            width: width.max(24.0),
            height: height.max(24.0),
            px_width,
            px_height,
            bgra_premultiplied: data,
        };
        if !eng.doc.add_image(idx, img) {
            return Err(EngineError::new(ERR_INVALID_ARG, "page_idx out of bounds"));
        }
        eng.renderer.invalidate_page(idx);
        eng.render()
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_set_ruler_visible(engine: *mut c_void, visible: u8) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        eng.set_ruler_visible(visible != 0)
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_set_pages(
    engine: *mut c_void,
    papers_ptr: *const PaperConfigC,
    count: u32,
) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        let papers = if papers_ptr.is_null() || count == 0 {
            vec![PaperConfig::default()]
        } else {
            let slice = std::slice::from_raw_parts(papers_ptr, count as usize);
            slice.iter().copied().map(PaperConfig::from).collect()
        };
        eng.doc.set_pages(papers);
        eng.sync_ruler_to_page_width();
        eng.renderer.invalidate_all_pages();
        eng.reset_camera()
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_append_page(
    engine: *mut c_void,
    paper_ptr: *const PaperConfigC,
) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        if paper_ptr.is_null() {
            return Err(EngineError::new(ERR_NULL_PTR, "paper_ptr is null"));
        }
        let paper = PaperConfig::from(*paper_ptr);
        eng.doc.append_page(paper);
        eng.render()
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_set_page_paper(
    engine: *mut c_void,
    page_idx: u32,
    paper_ptr: *const PaperConfigC,
) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        if paper_ptr.is_null() {
            return Err(EngineError::new(ERR_NULL_PTR, "paper_ptr is null"));
        }
        let idx = page_idx as usize;
        if idx >= eng.doc.pages.len() {
            return Err(EngineError::new(ERR_INVALID_ARG, "page_idx out of bounds"));
        }
        eng.doc.pages[idx].paper = PaperConfig::from(*paper_ptr);
        eng.doc.recompute_layout();
        eng.sync_ruler_to_page_width();
        eng.renderer.invalidate_page(idx);
        eng.render()
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_set_page_background_bgra(
    engine: *mut c_void,
    page_idx: u32,
    bgra_ptr: *const u8,
    width_px: u32,
    height_px: u32,
) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        if bgra_ptr.is_null() || width_px == 0 || height_px == 0 {
            return Err(EngineError::new(ERR_INVALID_ARG, "Invalid background buffer"));
        }
        let len = (width_px as usize)
            .checked_mul(height_px as usize)
            .and_then(|v| v.checked_mul(4))
            .ok_or_else(|| EngineError::new(ERR_INVALID_ARG, "Background size overflow"))?;
        let data = std::slice::from_raw_parts(bgra_ptr, len).to_vec();
        let idx = page_idx as usize;
        if !eng.doc.set_page_background(idx, width_px, height_px, data) {
            return Err(EngineError::new(ERR_INVALID_ARG, "page_idx out of bounds"));
        }
        eng.renderer.invalidate_page(idx);
        eng.render()
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_clear_page_background(
    engine: *mut c_void,
    page_idx: u32,
) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        let idx = page_idx as usize;
        eng.doc.clear_page_background(idx);
        eng.renderer.invalidate_page(idx);
        eng.render()
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_add_text(
    engine: *mut c_void,
    page_idx: u32,
    x: f32,
    y: f32,
    font_size_px: f32,
    text_utf8: *const c_char,
) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        if text_utf8.is_null() {
            return Err(EngineError::new(ERR_NULL_PTR, "text_utf8 is null"));
        }
        let s = CStr::from_ptr(text_utf8)
            .to_str()
            .map_err(|e| EngineError::new(ERR_INVALID_ARG, format!("Invalid UTF-8: {e}")))?
            .to_string();
        eng.add_text_at(page_idx as usize, x, y, font_size_px, s)
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_scroll_to_page(engine: *mut c_void, page_idx: u32) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        eng.scroll_to_page(page_idx as usize)
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_reset_camera(engine: *mut c_void) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        eng.reset_camera()
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_undo(engine: *mut c_void) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        if let Some(page_idx) = eng.doc.undo() {
            eng.renderer.invalidate_page(page_idx);
            eng.maybe_notify_selection_changed();
            eng.notify_scene_changed_public(page_idx);
            eng.render()?;
        }
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_redo(engine: *mut c_void) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        if let Some(page_idx) = eng.doc.redo() {
            eng.renderer.invalidate_page(page_idx);
            eng.maybe_notify_selection_changed();
            eng.notify_scene_changed_public(page_idx);
            eng.render()?;
        }
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_clear_page(engine: *mut c_void, page_idx: u32) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        let idx = page_idx as usize;
        if eng.doc.clear_page(idx) {
            if eng.doc.selection.page_idx == idx {
                eng.doc.clear_selection();
                eng.maybe_notify_selection_changed();
            }
            eng.renderer.invalidate_page(idx);
            eng.notify_scene_changed_public(idx);
            eng.render()?;
        }
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_get_telemetry(
    engine: *mut c_void,
    out_stats: *mut TelemetrySnapshotC,
) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        if out_stats.is_null() {
            return Err(EngineError::new(ERR_NULL_PTR, "out_stats is null"));
        }
        *out_stats = eng.telemetry();
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_export_page_json(
    engine: *mut c_void,
    page_idx: u32,
    out_json: *mut *mut c_char,
) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        if out_json.is_null() {
            return Err(EngineError::new(ERR_NULL_PTR, "out_json is null"));
        }
        *out_json = std::ptr::null_mut();
        let idx = page_idx as usize;
        let payload = eng
            .doc
            .pages
            .get(idx)
            .ok_or_else(|| EngineError::new(ERR_INVALID_ARG, "page_idx out of bounds"))?
            .payload();
        let json = serde_json::to_string(&payload)
            .map_err(|e| EngineError::new(ERR_JSON, format!("JSON serialize failed: {e}")))?;
        let cstr = CString::new(json)
            .map_err(|e| EngineError::new(ERR_JSON, format!("CString failed: {e}")))?;
        *out_json = cstr.into_raw();
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_load_page_json(
    engine: *mut c_void,
    page_idx: u32,
    json_utf8: *const c_char,
) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        if json_utf8.is_null() {
            return Err(EngineError::new(ERR_NULL_PTR, "json_utf8 is null"));
        }
        let s = CStr::from_ptr(json_utf8)
            .to_str()
            .map_err(|e| EngineError::new(ERR_JSON, format!("Invalid UTF-8: {e}")))?;
        let payload: PagePayloadDto = serde_json::from_str(s)
            .map_err(|e| EngineError::new(ERR_JSON, format!("JSON parse failed: {e}")))?;
        let idx = page_idx as usize;
        if !eng.doc.load_page_payload(idx, payload) {
            return Err(EngineError::new(ERR_INVALID_ARG, "page_idx out of bounds"));
        }
        eng.renderer.invalidate_page(idx);
        eng.render()
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_set_callbacks(
    engine: *mut c_void,
    on_scene_changed: Option<SceneChangedFn>,
    on_active_page_changed: Option<ActivePageChangedFn>,
    on_auto_append_page: Option<AutoAppendPageFn>,
    on_text_insert: Option<TextInsertRequestedFn>,
    on_zoom_changed: Option<ZoomChangedFn>,
    user_data: *mut c_void,
) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        eng.set_callbacks(
            on_scene_changed,
            on_active_page_changed,
            on_auto_append_page,
            on_text_insert,
            on_zoom_changed,
            user_data,
        );
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_set_selection_callback(
    engine: *mut c_void,
    on_selection_changed: Option<SelectionChangedFn>,
) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        eng.set_selection_callback(on_selection_changed);
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_set_erase_completed_callback(
    engine: *mut c_void,
    on_erase_completed: Option<EraseCompletedFn>,
) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        eng.set_erase_completed_callback(on_erase_completed);
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_set_interaction_settings(
    engine: *mut c_void,
    back_to_pen_after_erase: u8,
    double_tap_zoom_enabled: u8,
    writing_area_mode: u32,
    auto_scroll_ltr: u8,
    input_mode: u32,
) -> i32 {
    ffi_guard(|| {
        let eng = engine_mut(engine)?;
        eng.set_interaction_settings(
            back_to_pen_after_erase != 0,
            double_tap_zoom_enabled != 0,
            writing_area_mode,
            auto_scroll_ltr != 0,
            input_mode,
        )
    })
}

#[no_mangle]
pub unsafe extern "C" fn ink_engine_free_string(ptr: *mut c_char) {
    if !ptr.is_null() {
        let _ = CString::from_raw(ptr);
    }
}

#[no_mangle]
pub extern "C" fn ink_engine_last_error() -> *const c_char {
    last_error_ptr()
}
