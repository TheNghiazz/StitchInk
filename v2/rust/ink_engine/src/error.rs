use std::cell::RefCell;
use std::ffi::CString;
use std::os::raw::c_char;
use std::panic::{catch_unwind, AssertUnwindSafe};

pub const ERR_OK: i32 = 0;
pub const ERR_NULL_PTR: i32 = -1;
pub const ERR_INVALID_ARG: i32 = -2;
pub const ERR_WIN32: i32 = -3;
pub const ERR_GPU: i32 = -4;
pub const ERR_JSON: i32 = -5;
pub const ERR_PANIC: i32 = -99;

#[derive(Debug)]
pub struct EngineError {
    pub code: i32,
    pub message: String,
}

impl EngineError {
    pub fn new(code: i32, message: impl Into<String>) -> Self {
        Self {
            code,
            message: message.into(),
        }
    }

    pub fn win32(context: &str, err: windows::core::Error) -> Self {
        Self::new(ERR_WIN32, format!("{context}: {err}"))
    }

    pub fn gpu(context: &str, err: windows::core::Error) -> Self {
        Self::new(ERR_GPU, format!("{context}: {err}"))
    }
}

pub type EngineResult<T> = Result<T, EngineError>;

thread_local! {
    static LAST_ERROR: RefCell<CString> = RefCell::new(CString::default());
}

pub fn set_last_error(msg: &str) {
    let sanitized = msg.replace('\0', " ");
    let cstr = CString::new(sanitized).unwrap_or_default();
    LAST_ERROR.with(|slot| {
        *slot.borrow_mut() = cstr;
    });
}

pub fn clear_last_error() {
    LAST_ERROR.with(|slot| {
        *slot.borrow_mut() = CString::default();
    });
}

pub fn last_error_ptr() -> *const c_char {
    LAST_ERROR.with(|slot| slot.borrow().as_ptr())
}

/// Executes an FFI closure safely without ever unwinding across `extern "C"`.
pub fn ffi_guard<F>(f: F) -> i32
where
    F: FnOnce() -> EngineResult<()>,
{
    match catch_unwind(AssertUnwindSafe(f)) {
        Ok(Ok(())) => {
            clear_last_error();
            ERR_OK
        }
        Ok(Err(e)) => {
            set_last_error(&e.message);
            e.code
        }
        Err(payload) => {
            let msg = if let Some(s) = payload.downcast_ref::<&str>() {
                format!("Rust panic: {s}")
            } else if let Some(s) = payload.downcast_ref::<String>() {
                format!("Rust panic: {s}")
            } else {
                "Rust panic (unknown payload)".to_string()
            };
            set_last_error(&msg);
            ERR_PANIC
        }
    }
}
