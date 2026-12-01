use crate::error::{EngineError, EngineResult};
use crate::ink_brushes::{draw_prebuilt_ink_d2d, draw_stroke_d2d, ActiveWetInk, InkBrushCache};
use crate::palm_camera::Camera2D;
use crate::ruler::RulerState;
use crate::scene::{DocumentScene, EnginePage, InkStroke};
use crate::shapes::{draw_shape_d2d, draw_text_d2d, EngineShape};
use crate::types::{PaperConfig, PaperPattern};
use std::collections::HashMap;
use windows::core::Interface;
use windows::Win32::Foundation::{CloseHandle, HANDLE, HWND, WAIT_OBJECT_0};
use windows::Win32::Graphics::Direct2D::Common::{
    D2D1_ALPHA_MODE_IGNORE, D2D1_ALPHA_MODE_PREMULTIPLIED, D2D1_COLOR_F, D2D1_FIGURE_BEGIN_FILLED,
    D2D1_FIGURE_BEGIN_HOLLOW, D2D1_FIGURE_END_CLOSED, D2D1_FIGURE_END_OPEN, D2D1_PIXEL_FORMAT,
    D2D_POINT_2F, D2D_RECT_F, D2D_SIZE_U,
};
use windows::Win32::Graphics::Direct2D::{
    D2D1CreateFactory, ID2D1Bitmap1, ID2D1Device2, ID2D1DeviceContext2, ID2D1Factory3, ID2D1Ink,
    ID2D1InkStyle, D2D1_ANTIALIAS_MODE_PER_PRIMITIVE, D2D1_BITMAP_OPTIONS_CANNOT_DRAW,
    D2D1_BITMAP_OPTIONS_NONE, D2D1_BITMAP_OPTIONS_TARGET, D2D1_BITMAP_PROPERTIES1,
    D2D1_CAP_STYLE_ROUND, D2D1_DASH_STYLE_DASH, D2D1_DEVICE_CONTEXT_OPTIONS_NONE,
    D2D1_DRAW_TEXT_OPTIONS_NONE, D2D1_ELLIPSE, D2D1_FACTORY_TYPE_SINGLE_THREADED,
    D2D1_INTERPOLATION_MODE_HIGH_QUALITY_CUBIC, D2D1_INTERPOLATION_MODE_LINEAR,
    D2D1_LINE_JOIN_ROUND, D2D1_ROUNDED_RECT, D2D1_STROKE_STYLE_PROPERTIES1, D2D1_UNIT_MODE_DIPS,
};
use windows::Win32::Graphics::Direct3D::{
    D3D_DRIVER_TYPE_HARDWARE, D3D_DRIVER_TYPE_WARP, D3D_FEATURE_LEVEL_11_0,
    D3D_FEATURE_LEVEL_11_1,
};
use windows::Win32::Graphics::Direct3D11::{
    D3D11CreateDevice, ID3D11Device, D3D11_CREATE_DEVICE_BGRA_SUPPORT, D3D11_SDK_VERSION,
};
use windows::Win32::Graphics::DirectWrite::{
    DWriteCreateFactory, IDWriteFactory, DWRITE_FACTORY_TYPE_SHARED, DWRITE_FONT_STRETCH_NORMAL,
    DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_WEIGHT_SEMI_BOLD, DWRITE_MEASURING_MODE_NATURAL,
};
use windows::Win32::Graphics::Dxgi::Common::{
    DXGI_ALPHA_MODE_IGNORE, DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_SAMPLE_DESC,
};
use windows::Win32::Graphics::Dxgi::{
    IDXGIDevice, IDXGIFactory2, IDXGISurface, IDXGISwapChain1, IDXGISwapChain2,
    DXGI_ERROR_DEVICE_REMOVED, DXGI_ERROR_DEVICE_RESET, DXGI_PRESENT, DXGI_SCALING_STRETCH,
    DXGI_SWAP_CHAIN_DESC1, DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT,
    DXGI_SWAP_EFFECT_FLIP_DISCARD, DXGI_USAGE_RENDER_TARGET_OUTPUT,
};
use windows::Win32::System::Threading::WaitForSingleObjectEx;
use windows_numerics_compat::Mat3x2;

mod windows_numerics_compat {
    pub type Mat3x2 = windows::Foundation::Numerics::Matrix3x2;
}

const D2DERR_RECREATE_TARGET: i32 = -2_003_238_899; // 0x8899000C
const MAX_CACHED_GPU_PAGES: usize = 6;

pub fn compute_page_cache_scale(dpi: f32, zoom: f32, page_w: f32, page_h: f32) -> f32 {
    const MAX_PAGE_TEX_DIM: f32 = 4096.0;
    let raw_scale = (dpi / 96.0) * zoom.max(1.0);
    let quantized_scale: f32 = if raw_scale <= 1.5 {
        1.5
    } else if raw_scale <= 2.25 {
        2.0
    } else {
        3.0
    };
    let max_fit_scale =
        (MAX_PAGE_TEX_DIM / page_w.max(1.0)).min(MAX_PAGE_TEX_DIM / page_h.max(1.0));
    quantized_scale.min(max_fit_scale).max(1.0)
}

struct CachedPageGpu {
    dry_bitmap: ID2D1Bitmap1,
    size_px: (u32, u32),
    scale: f32,
    bg_version: u64,
    dirty: bool,
    last_used_frame: u64,
}

pub struct D2DRenderer {
    hwnd: HWND,
    viewport_w_px: u32,
    viewport_h_px: u32,
    dpi: f32,

    d2d_factory: ID2D1Factory3,
    dwrite_factory: IDWriteFactory,
    _d3d_device: ID3D11Device,
    _d2d_device: ID2D1Device2,
    dc: ID2D1DeviceContext2,
    swap_chain: IDXGISwapChain1,
    frame_latency_waitable: HANDLE,
    backbuffer_bitmap: Option<ID2D1Bitmap1>,

    page_cache: HashMap<usize, CachedPageGpu>,
    frame_counter: u64,
    brush_cache: InkBrushCache,
}

impl Drop for D2DRenderer {
    fn drop(&mut self) {
        if !self.frame_latency_waitable.is_invalid() {
            unsafe {
                let _ = CloseHandle(self.frame_latency_waitable);
            }
            self.frame_latency_waitable = HANDLE::default();
        }
    }
}

impl D2DRenderer {
    pub fn new(hwnd: HWND, width_px: u32, height_px: u32, dpi: f32) -> EngineResult<Self> {
        let w = width_px.max(1);
        let h = height_px.max(1);
        let safe_dpi = dpi.clamp(72.0, 384.0);

        let d2d_factory: ID2D1Factory3 = unsafe {
            D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, None)
                .map_err(|e| EngineError::gpu("D2D1CreateFactory", e))?
        };
        let dwrite_factory: IDWriteFactory = unsafe {
            DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED)
                .map_err(|e| EngineError::gpu("DWriteCreateFactory", e))?
        };

        let (d3d_device, d2d_device, dc, swap_chain, waitable) =
            Self::create_device_and_swapchain(&d2d_factory, hwnd, w, h, safe_dpi)?;

        let mut renderer = Self {
            hwnd,
            viewport_w_px: w,
            viewport_h_px: h,
            dpi: safe_dpi,
            d2d_factory,
            dwrite_factory,
            _d3d_device: d3d_device,
            _d2d_device: d2d_device,
            dc,
            swap_chain,
            frame_latency_waitable: waitable,
            backbuffer_bitmap: None,
            page_cache: HashMap::new(),
            frame_counter: 0,
            brush_cache: InkBrushCache::default(),
        };

        renderer.bind_backbuffer()?;
        Ok(renderer)
    }

    fn create_device_and_swapchain(
        factory: &ID2D1Factory3,
        hwnd: HWND,
        width_px: u32,
        height_px: u32,
        dpi: f32,
    ) -> EngineResult<(
        ID3D11Device,
        ID2D1Device2,
        ID2D1DeviceContext2,
        IDXGISwapChain1,
        HANDLE,
    )> {
        let feature_levels = [D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0];
        let mut d3d_device: Option<ID3D11Device> = None;

        let hw_res = unsafe {
            D3D11CreateDevice(
                None,
                D3D_DRIVER_TYPE_HARDWARE,
                None,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                Some(&feature_levels),
                D3D11_SDK_VERSION,
                Some(&mut d3d_device),
                None,
                None,
            )
        };

        if hw_res.is_err() || d3d_device.is_none() {
            unsafe {
                D3D11CreateDevice(
                    None,
                    D3D_DRIVER_TYPE_WARP,
                    None,
                    D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                    Some(&feature_levels),
                    D3D11_SDK_VERSION,
                    Some(&mut d3d_device),
                    None,
                    None,
                )
                .map_err(|e| EngineError::gpu("D3D11CreateDevice(WARP)", e))?;
            }
        }

        let d3d_device = d3d_device.ok_or_else(|| {
            EngineError::new(crate::error::ERR_GPU, "D3D11CreateDevice returned null")
        })?;
        let dxgi_device: IDXGIDevice = d3d_device
            .cast()
            .map_err(|e| EngineError::gpu("Cast IDXGIDevice", e))?;

        let d2d_device: ID2D1Device2 = unsafe {
            factory
                .CreateDevice(&dxgi_device)
                .map_err(|e| EngineError::gpu("CreateDevice", e))?
        };
        let dc: ID2D1DeviceContext2 = unsafe {
            d2d_device
                .CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS_NONE)
                .map_err(|e| EngineError::gpu("CreateDeviceContext", e))?
        };
        unsafe {
            dc.SetDpi(dpi, dpi);
            dc.SetUnitMode(D2D1_UNIT_MODE_DIPS);
        }

        let dxgi_adapter = unsafe {
            dxgi_device
                .GetAdapter()
                .map_err(|e| EngineError::gpu("GetAdapter", e))?
        };
        let dxgi_factory: IDXGIFactory2 = unsafe {
            dxgi_adapter
                .GetParent()
                .map_err(|e| EngineError::gpu("GetParent(IDXGIFactory2)", e))?
        };

        let desc = DXGI_SWAP_CHAIN_DESC1 {
            Width: width_px,
            Height: height_px,
            Format: DXGI_FORMAT_B8G8R8A8_UNORM,
            Stereo: false.into(),
            SampleDesc: DXGI_SAMPLE_DESC {
                Count: 1,
                Quality: 0,
            },
            BufferUsage: DXGI_USAGE_RENDER_TARGET_OUTPUT,
            BufferCount: 2,
            Scaling: DXGI_SCALING_STRETCH,
            SwapEffect: DXGI_SWAP_EFFECT_FLIP_DISCARD,
            AlphaMode: DXGI_ALPHA_MODE_IGNORE,
            Flags: DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT.0 as u32,
        };

        let swap_chain = unsafe {
            dxgi_factory
                .CreateSwapChainForHwnd(&d3d_device, hwnd, &desc, None, None)
                .map_err(|e| EngineError::gpu("CreateSwapChainForHwnd", e))?
        };

        let mut waitable = HANDLE::default();
        if let Ok(sc2) = swap_chain.cast::<IDXGISwapChain2>() {
            unsafe {
                let _ = sc2.SetMaximumFrameLatency(1);
                waitable = sc2.GetFrameLatencyWaitableObject();
            }
        }

        Ok((d3d_device, d2d_device, dc, swap_chain, waitable))
    }

    fn bind_backbuffer(&mut self) -> EngineResult<()> {
        let surface: IDXGISurface = unsafe {
            self.swap_chain
                .GetBuffer(0)
                .map_err(|e| EngineError::gpu("GetBuffer(0)", e))?
        };

        let props = D2D1_BITMAP_PROPERTIES1 {
            pixelFormat: D2D1_PIXEL_FORMAT {
                format: DXGI_FORMAT_B8G8R8A8_UNORM,
                alphaMode: D2D1_ALPHA_MODE_IGNORE,
            },
            dpiX: self.dpi,
            dpiY: self.dpi,
            bitmapOptions: D2D1_BITMAP_OPTIONS_TARGET | D2D1_BITMAP_OPTIONS_CANNOT_DRAW,
            ..Default::default()
        };

        let bmp = unsafe {
            self.dc
                .CreateBitmapFromDxgiSurface(&surface, Some(&props))
                .map_err(|e| EngineError::gpu("CreateBitmapFromDxgiSurface", e))?
        };
        unsafe {
            self.dc.SetTarget(&bmp);
            self.dc.SetDpi(self.dpi, self.dpi);
        }
        self.backbuffer_bitmap = Some(bmp);
        Ok(())
    }

    pub fn invalidate_page(&mut self, page_idx: usize) {
        if let Some(entry) = self.page_cache.get_mut(&page_idx) {
            entry.dirty = true;
        }
    }

    pub fn invalidate_all_pages(&mut self) {
        self.page_cache.clear();
    }

    pub fn dpi(&self) -> f32 {
        self.dpi
    }

    pub fn is_frame_slot_ready(&self) -> bool {
        if self.frame_latency_waitable.is_invalid() {
            return true;
        }
        unsafe { WaitForSingleObjectEx(self.frame_latency_waitable, 0, false) == WAIT_OBJECT_0 }
    }

    pub fn viewport_dip(&self) -> (f32, f32) {
        let scale = 96.0 / self.dpi;
        (
            self.viewport_w_px as f32 * scale,
            self.viewport_h_px as f32 * scale,
        )
    }

    pub fn resize(&mut self, width_px: u32, height_px: u32, dpi: f32) -> EngineResult<()> {
        let safe_dpi = dpi.clamp(72.0, 384.0);
        self.dpi = safe_dpi;
        if width_px == 0 || height_px == 0 {
            return Ok(());
        }
        if self.viewport_w_px == width_px && self.viewport_h_px == height_px {
            unsafe {
                self.dc.SetDpi(safe_dpi, safe_dpi);
            }
            return Ok(());
        }

        unsafe {
            self.dc.SetTarget(None);
        }
        self.backbuffer_bitmap = None;

        unsafe {
            self.swap_chain
                .ResizeBuffers(
                    2,
                    width_px,
                    height_px,
                    DXGI_FORMAT_B8G8R8A8_UNORM,
                    DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT,
                )
                .map_err(|e| EngineError::gpu("ResizeBuffers", e))?;
        }

        self.viewport_w_px = width_px;
        self.viewport_h_px = height_px;
        self.bind_backbuffer()
    }

    fn recreate_all_resources(&mut self) -> EngineResult<()> {
        unsafe {
            self.dc.SetTarget(None);
        }
        self.backbuffer_bitmap = None;
        self.page_cache.clear();
        self.brush_cache.clear();
        if !self.frame_latency_waitable.is_invalid() {
            unsafe {
                let _ = CloseHandle(self.frame_latency_waitable);
            }
            self.frame_latency_waitable = HANDLE::default();
        }

        let (d3d_device, d2d_device, dc, swap_chain, waitable) =
            Self::create_device_and_swapchain(
                &self.d2d_factory,
                self.hwnd,
                self.viewport_w_px,
                self.viewport_h_px,
                self.dpi,
            )?;

        self._d3d_device = d3d_device;
        self._d2d_device = d2d_device;
        self.dc = dc;
        self.swap_chain = swap_chain;
        self.frame_latency_waitable = waitable;
        self.bind_backbuffer()
    }

    fn evict_lru_pages_if_needed(&mut self, keep_idx: usize) {
        while self.page_cache.len() > MAX_CACHED_GPU_PAGES {
            let oldest = self
                .page_cache
                .iter()
                .filter(|(&k, _)| k != keep_idx)
                .min_by_key(|(_, v)| v.last_used_frame)
                .map(|(&k, _)| k);
            if let Some(k) = oldest {
                self.page_cache.remove(&k);
            } else {
                break;
            }
        }
    }

    fn ensure_page_cached(
        &mut self,
        page_idx: usize,
        page: &EnginePage,
        zoom: f32,
    ) -> EngineResult<()> {
        let target_scale = compute_page_cache_scale(
            self.dpi,
            zoom,
            page.paper.page_width_px,
            page.paper.page_height_px,
        );
        let desired_w = (page.paper.page_width_px * target_scale).round().max(64.0) as u32;
        let desired_h = (page.paper.page_height_px * target_scale).round().max(64.0) as u32;
        let bg_ver = page.background.as_ref().map(|b| b.version).unwrap_or(0);

        let needs_rebuild = match self.page_cache.get_mut(&page_idx) {
            Some(entry) => {
                entry.last_used_frame = self.frame_counter;
                entry.dirty
                    || entry.size_px != (desired_w, desired_h)
                    || (entry.scale - target_scale).abs() > 0.01
                    || entry.bg_version != bg_ver
            }
            None => true,
        };

        if !needs_rebuild {
            return Ok(());
        }

        let need_new_bmp = match self.page_cache.get(&page_idx) {
            Some(e) => e.size_px != (desired_w, desired_h) || (e.scale - target_scale).abs() > 0.01,
            None => true,
        };

        if need_new_bmp {
            let props = D2D1_BITMAP_PROPERTIES1 {
                pixelFormat: D2D1_PIXEL_FORMAT {
                    format: DXGI_FORMAT_B8G8R8A8_UNORM,
                    alphaMode: D2D1_ALPHA_MODE_PREMULTIPLIED,
                },
                dpiX: 96.0 * target_scale,
                dpiY: 96.0 * target_scale,
                bitmapOptions: D2D1_BITMAP_OPTIONS_TARGET,
                ..Default::default()
            };
            let bmp = unsafe {
                self.dc
                    .CreateBitmap(
                        D2D_SIZE_U {
                            width: desired_w,
                            height: desired_h,
                        },
                        None,
                        0,
                        &props,
                    )
                    .map_err(|e| EngineError::gpu("CreateBitmap(page dry)", e))?
            };
            self.page_cache.insert(
                page_idx,
                CachedPageGpu {
                    dry_bitmap: bmp,
                    size_px: (desired_w, desired_h),
                    scale: target_scale,
                    bg_version: bg_ver,
                    dirty: true,
                    last_used_frame: self.frame_counter,
                },
            );
            self.evict_lru_pages_if_needed(page_idx);
        }

        let dry_bmp = self
            .page_cache
            .get(&page_idx)
            .expect("inserted above")
            .dry_bitmap
            .clone();
        let back_bmp = self.backbuffer_bitmap.clone();

        unsafe {
            self.dc.SetTarget(&dry_bmp);
            self.dc.SetDpi(96.0 * target_scale, 96.0 * target_scale);
            self.dc.BeginDraw();
            self.dc.SetTransform(&Mat3x2::identity());
        }

        let draw_res = (|| -> EngineResult<()> {
            if let Some(ref bg) = page.background {
                let bg_props = D2D1_BITMAP_PROPERTIES1 {
                    pixelFormat: D2D1_PIXEL_FORMAT {
                        format: DXGI_FORMAT_B8G8R8A8_UNORM,
                        alphaMode: D2D1_ALPHA_MODE_PREMULTIPLIED,
                    },
                    dpiX: 96.0,
                    dpiY: 96.0,
                    bitmapOptions: D2D1_BITMAP_OPTIONS_NONE,
                    ..Default::default()
                };
                let bg_bmp = unsafe {
                    self.dc
                        .CreateBitmap(
                            D2D_SIZE_U {
                                width: bg.width_px,
                                height: bg.height_px,
                            },
                            Some(bg.bgra_premultiplied.as_ptr() as *const _),
                            bg.width_px * 4,
                            &bg_props,
                        )
                        .map_err(|e| EngineError::gpu("CreateBitmap(PDF bg)", e))?
                };
                let white = D2D1_COLOR_F {
                    r: 1.0,
                    g: 1.0,
                    b: 1.0,
                    a: 1.0,
                };
                let dst = D2D_RECT_F {
                    left: 0.0,
                    top: 0.0,
                    right: page.paper.page_width_px,
                    bottom: page.paper.page_height_px,
                };
                unsafe {
                    self.dc.Clear(Some(&white));
                    self.dc.DrawBitmap(
                        &bg_bmp,
                        Some(&dst),
                        1.0,
                        D2D1_INTERPOLATION_MODE_HIGH_QUALITY_CUBIC,
                        None,
                        None,
                    );
                }
            } else {
                draw_paper_background(&self.dc, &page.paper)?;
            }

            for im in &page.images {
                let im_props = D2D1_BITMAP_PROPERTIES1 {
                    pixelFormat: D2D1_PIXEL_FORMAT {
                        format: DXGI_FORMAT_B8G8R8A8_UNORM,
                        alphaMode: D2D1_ALPHA_MODE_PREMULTIPLIED,
                    },
                    dpiX: 96.0,
                    dpiY: 96.0,
                    bitmapOptions: D2D1_BITMAP_OPTIONS_NONE,
                    ..Default::default()
                };
                if let Ok(im_bmp) = unsafe {
                    self.dc.CreateBitmap(
                        D2D_SIZE_U {
                            width: im.px_width,
                            height: im.px_height,
                        },
                        Some(im.bgra_premultiplied.as_ptr() as *const _),
                        im.px_width * 4,
                        &im_props,
                    )
                } {
                    let dst = D2D_RECT_F {
                        left: im.x,
                        top: im.y,
                        right: im.x + im.width,
                        bottom: im.y + im.height,
                    };
                    unsafe {
                        self.dc.DrawBitmap(
                            &im_bmp,
                            Some(&dst),
                            1.0,
                            D2D1_INTERPOLATION_MODE_HIGH_QUALITY_CUBIC,
                            None,
                            None,
                        );
                    }
                }
            }

            for sh in &page.shapes {
                draw_shape_d2d(&self.d2d_factory, &self.dc, sh, page.paper.is_dark_paper)?;
            }
            for tx in &page.texts {
                draw_text_d2d(&self.dwrite_factory, &self.dc, tx, page.paper.is_dark_paper)?;
            }
            for st in &page.strokes {
                draw_stroke_d2d(&self.dc, st, page.paper.is_dark_paper, &mut self.brush_cache)?;
            }
            Ok(())
        })();

        let end_res = unsafe { self.dc.EndDraw(None, None) };
        unsafe {
            self.dc.SetDpi(self.dpi, self.dpi);
        }
        if let Some(ref back) = back_bmp {
            unsafe {
                self.dc.SetTarget(back);
            }
        }

        if let Err(e) = end_res {
            if e.code().0 == D2DERR_RECREATE_TARGET {
                self.recreate_all_resources()?;
                return Ok(());
            }
            return Err(EngineError::gpu("EndDraw(ensure_page_cached)", e));
        }

        draw_res?;
        if let Some(entry) = self.page_cache.get_mut(&page_idx) {
            entry.bg_version = bg_ver;
            entry.dirty = false;
            entry.last_used_frame = self.frame_counter;
        }
        Ok(())
    }

    /// O(1) incremental bake of one newly-committed stroke into its page dry bitmap.
    pub fn append_dry_stroke(
        &mut self,
        page_idx: usize,
        stroke: &InkStroke,
        paper: &PaperConfig,
    ) -> EngineResult<()> {
        self.append_dry_stroke_prebuilt(page_idx, stroke, None, paper)
    }

    /// O(1) incremental bake of one newly-committed stroke into its page dry bitmap,
    /// reusing a prebuilt `ID2D1Ink` + `ID2D1InkStyle` pair when the stroke has >= 2 points.
    pub fn append_dry_stroke_prebuilt(
        &mut self,
        page_idx: usize,
        stroke: &InkStroke,
        prebuilt: Option<(&ID2D1Ink, &ID2D1InkStyle)>,
        paper: &PaperConfig,
    ) -> EngineResult<()> {
        let Some(entry) = self.page_cache.get(&page_idx) else {
            return Ok(());
        };
        if entry.dirty {
            return Ok(());
        }
        let dry_bmp = entry.dry_bitmap.clone();
        let entry_scale = entry.scale;
        let back_bmp = self.backbuffer_bitmap.clone();

        unsafe {
            self.dc.SetTarget(&dry_bmp);
            self.dc.SetDpi(96.0 * entry_scale, 96.0 * entry_scale);
            self.dc.BeginDraw();
            self.dc.SetTransform(&Mat3x2::identity());
        }
        let draw_res = match prebuilt {
            Some((ink, style)) if stroke.points.len() >= 2 => draw_prebuilt_ink_d2d(
                &self.dc,
                stroke,
                ink,
                style,
                paper.is_dark_paper,
                &mut self.brush_cache,
            ),
            _ => draw_stroke_d2d(&self.dc, stroke, paper.is_dark_paper, &mut self.brush_cache),
        };
        let end_res = unsafe { self.dc.EndDraw(None, None) };
        unsafe {
            self.dc.SetDpi(self.dpi, self.dpi);
        }
        if let Some(ref back) = back_bmp {
            unsafe {
                self.dc.SetTarget(back);
            }
        }

        if let Err(e) = end_res {
            if e.code().0 == D2DERR_RECREATE_TARGET {
                self.recreate_all_resources()?;
                return Ok(());
            }
            return Err(EngineError::gpu("EndDraw(append_dry_stroke_prebuilt)", e));
        }
        draw_res
    }

    #[allow(clippy::too_many_arguments)]
    pub fn render_frame(
        &mut self,
        doc: &DocumentScene,
        mut wet_ink: Option<(usize, &mut ActiveWetInk)>,
        active_shape: Option<(usize, &EngineShape)>,
        lasso_preview: Option<(usize, &[(f32, f32)])>,
        rect_select_preview: Option<(usize, (f32, f32, f32, f32))>,
        ruler: &RulerState,
        camera: &Camera2D,
        eraser_cursor_world: Option<(f32, f32, f32)>,
        writing_area_mode: u32,
        is_interactive_frame: bool,
    ) -> EngineResult<()> {
        if self.viewport_w_px == 0 || self.viewport_h_px == 0 {
            return Ok(());
        }
        self.frame_counter += 1;

        if !self.frame_latency_waitable.is_invalid() {
            let wait_ms = if is_interactive_frame { 0 } else { 8 };
            unsafe {
                let _ = WaitForSingleObjectEx(self.frame_latency_waitable, wait_ms, false);
            }
        }

        let (vw, vh) = self.viewport_dip();
        let (_, vis_top) = camera.screen_to_page(0.0, -160.0);
        let (_, vis_bot) = camera.screen_to_page(0.0, vh + 160.0);

        // Determine visible page indices and ensure only those pages have cached GPU bitmaps
        let mut visible_indices = Vec::with_capacity(4);
        for (idx, page) in doc.pages.iter().enumerate() {
            let p_top = page.world_y;
            let p_bot = page.world_y + page.paper.page_height_px;
            if p_bot >= vis_top && p_top <= vis_bot {
                visible_indices.push(idx);
            }
        }
        if visible_indices.is_empty() && !doc.pages.is_empty() {
            visible_indices.push(0);
        }

        for &idx in &visible_indices {
            self.ensure_page_cached(idx, &doc.pages[idx], camera.zoom)?;
        }

        let Some(ref back_bmp) = self.backbuffer_bitmap else {
            return Ok(());
        };
        let is_dark_desk = doc
            .pages
            .first()
            .map(|p| p.paper.is_dark_paper)
            .unwrap_or(false);

        unsafe {
            self.dc.SetTarget(back_bmp);
            self.dc.BeginDraw();
            self.dc.SetTransform(&Mat3x2::identity());

            let desk_bg = if is_dark_desk {
                D2D1_COLOR_F {
                    r: 0.08,
                    g: 0.09,
                    b: 0.11,
                    a: 1.0,
                }
            } else {
                // Clean Scrble Ink neutral light desk backdrop (#F0F0F0)
                D2D1_COLOR_F {
                    r: 0.941,
                    g: 0.941,
                    b: 0.941,
                    a: 1.0,
                }
            };
            self.dc.Clear(Some(&desk_bg));
        }

        let mut draw_err: EngineResult<()> = Ok(());

        for &idx in &visible_indices {
            let page = &doc.pages[idx];
            let page_mat = Mat3x2 {
                M11: camera.zoom,
                M12: 0.0,
                M21: 0.0,
                M22: camera.zoom,
                M31: camera.pan_x + page.world_x * camera.zoom,
                M32: camera.pan_y + page.world_y * camera.zoom,
            };
            let page_rect = D2D_RECT_F {
                left: 0.0,
                top: 0.0,
                right: page.paper.page_width_px,
                bottom: page.paper.page_height_px,
            };

            let shadow_col = D2D1_COLOR_F {
                r: 0.0,
                g: 0.0,
                b: 0.0,
                a: if is_dark_desk { 0.42 } else { 0.08 },
            };
            let shadow_brush = self.brush_cache.get_solid_brush(&self.dc, shadow_col);
            let interp = if is_interactive_frame || (camera.zoom - 1.0).abs() < 0.02 {
                D2D1_INTERPOLATION_MODE_LINEAR
            } else {
                D2D1_INTERPOLATION_MODE_HIGH_QUALITY_CUBIC
            };

            unsafe {
                self.dc.SetTransform(&page_mat);
                if let Ok(ref shadow) = shadow_brush {
                    let sr = D2D_RECT_F {
                        left: 0.0,
                        top: 2.0,
                        right: page.paper.page_width_px + 1.0,
                        bottom: page.paper.page_height_px + 3.0,
                    };
                    self.dc.FillRectangle(&sr, shadow);
                }

                if let Some(entry) = self.page_cache.get(&idx) {
                    self.dc.DrawBitmap(
                        &entry.dry_bitmap,
                        Some(&page_rect),
                        1.0,
                        interp,
                        None,
                        None,
                    );
                }

                self.dc
                    .PushAxisAlignedClip(&page_rect, D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
            }

            // Laserpoint draft strokes (cleared when switching away from Laserpoint)
            for (l_idx, l_stroke) in &doc.laser_strokes {
                if *l_idx == idx {
                    if let Err(e) = draw_stroke_d2d(&self.dc, l_stroke, page.paper.is_dark_paper, &mut self.brush_cache) {
                        draw_err = Err(e);
                    }
                }
            }

            if let Some((w_idx, ref mut wet)) = wet_ink {
                if w_idx == idx {
                    if let Err(e) = wet.draw(&self.dc, page.paper.is_dark_paper, &mut self.brush_cache) {
                        draw_err = Err(e);
                    }
                }
            }

            if let Some((s_idx, sh)) = active_shape {
                if s_idx == idx {
                    if let Err(e) = draw_shape_d2d(&self.d2d_factory, &self.dc, sh, page.paper.is_dark_paper) {
                        draw_err = Err(e);
                    }
                }
            }

            // Selection bounding box, per-item highlight & active Lasso / Rect marquee
            let sel_stroke_w = (1.5 / camera.zoom.max(0.45)).clamp(1.0, 3.0);
            if !doc.selection.is_empty() && doc.selection.page_idx == idx {
                self.draw_selection_highlights(page, &doc.selection, sel_stroke_w, page.paper.is_dark_paper);
                if let Some((l, t, r, b)) = doc.selection.bounds {
                    self.draw_selection_box(l, t, r, b, sel_stroke_w, page.paper.is_dark_paper);
                }
            }
            if let Some((r_idx, (x0, y0, x1, y1))) = rect_select_preview {
                if r_idx == idx {
                    self.draw_rect_marquee(
                        x0.min(x1),
                        y0.min(y1),
                        x0.max(x1),
                        y0.max(y1),
                        sel_stroke_w,
                        page.paper.is_dark_paper,
                    );
                }
            }
            if let Some((p_idx, pts)) = lasso_preview {
                if p_idx == idx && pts.len() >= 2 {
                    self.draw_lasso_marquee(pts, sel_stroke_w, page.paper.is_dark_paper);
                }
            }

            unsafe {
                self.dc.PopAxisAlignedClip();
            }
        }

        // World-space overlays (Frosted Ruler & Eraser Ring)
        let world_mat = Mat3x2 {
            M11: camera.zoom,
            M12: 0.0,
            M21: 0.0,
            M22: camera.zoom,
            M31: camera.pan_x,
            M32: camera.pan_y,
        };
        unsafe {
            self.dc.SetTransform(&world_mat);
        }

        if ruler.visible {
            let _ = self.draw_ruler(ruler, is_dark_desk);
        }

        if let Some((ex, ey, er)) = eraser_cursor_world {
            let fill_col = if is_dark_desk {
                D2D1_COLOR_F {
                    r: 0.98,
                    g: 0.44,
                    b: 0.52,
                    a: 0.18,
                }
            } else {
                D2D1_COLOR_F {
                    r: 0.04,
                    g: 0.36,
                    b: 0.68,
                    a: 0.14,
                }
            };
            let ring_col = if is_dark_desk {
                D2D1_COLOR_F {
                    r: 0.98,
                    g: 0.44,
                    b: 0.52,
                    a: 0.90,
                }
            } else {
                D2D1_COLOR_F {
                    r: 0.04,
                    g: 0.36,
                    b: 0.68,
                    a: 0.88,
                }
            };
            let ell = D2D1_ELLIPSE {
                point: D2D_POINT_2F { x: ex, y: ey },
                radiusX: er,
                radiusY: er,
            };
            let fill_brush = self.brush_cache.get_solid_brush(&self.dc, fill_col);
            let ring_brush = self.brush_cache.get_solid_brush(&self.dc, ring_col);
            unsafe {
                if let Ok(ref fb) = fill_brush {
                    self.dc.FillEllipse(&ell, fb);
                }
                if let Ok(ref rb) = ring_brush {
                    self.dc
                        .DrawEllipse(&ell, rb, 1.5 / camera.zoom.max(0.5), None);
                }
            }
        }

        if writing_area_mode != 0 {
            self.draw_writing_area_overlay(vw, vh, writing_area_mode, is_dark_desk);
        }

        let end_res = unsafe { self.dc.EndDraw(None, None) };
        if let Err(e) = end_res {
            if e.code().0 == D2DERR_RECREATE_TARGET {
                if let Some((_, wet)) = wet_ink {
                    wet.invalidate_gpu();
                }
                self.recreate_all_resources()?;
                return Ok(());
            }
            return Err(EngineError::gpu("EndDraw(frame)", e));
        }

        let present_hr = unsafe { self.swap_chain.Present(0, DXGI_PRESENT(0)) };
        if present_hr == DXGI_ERROR_DEVICE_REMOVED || present_hr == DXGI_ERROR_DEVICE_RESET {
            if let Some((_, wet)) = wet_ink {
                wet.invalidate_gpu();
            }
            self.recreate_all_resources()?;
            return Ok(());
        }
        present_hr
            .ok()
            .map_err(|e| EngineError::gpu("SwapChain::Present", e))?;

        draw_err
    }

    fn draw_writing_area_overlay(&self, vw: f32, vh: f32, mode: u32, is_dark: bool) {
        if vw < 60.0 || vh < 80.0 {
            return;
        }
        let mut prev_mat = Mat3x2::identity();
        unsafe {
            self.dc.GetTransform(&mut prev_mat);
            self.dc.SetTransform(&Mat3x2::identity());
        }

        let accent = D2D1_COLOR_F {
            r: 0.043,
            g: 0.361,
            b: 0.678,
            a: 0.72,
        };
        let guard_bg = if is_dark {
            D2D1_COLOR_F {
                r: 0.09,
                g: 0.11,
                b: 0.15,
                a: 0.78,
            }
        } else {
            D2D1_COLOR_F {
                r: 0.89,
                g: 0.91,
                b: 0.94,
                a: 0.76,
            }
        };
        let label_col = if is_dark {
            D2D1_COLOR_F {
                r: 0.78,
                g: 0.84,
                b: 0.92,
                a: 0.85,
            }
        } else {
            D2D1_COLOR_F {
                r: 0.28,
                g: 0.34,
                b: 0.42,
                a: 0.85,
            }
        };

        let (split_y, draw_guard, label_text) = match mode {
            1 => (vh * 0.56, false, "WRITING AREA"),
            2 => (vh * 0.78, true, "PALM GUARD"),
            3 => (vh * 0.56, true, "PALM GUARD"),
            _ => {
                unsafe { self.dc.SetTransform(&prev_mat) };
                return;
            }
        };

        unsafe {
            if draw_guard {
                if let Ok(bg_brush) = self.dc.CreateSolidColorBrush(&guard_bg, None) {
                    let guard_rect = D2D_RECT_F {
                        left: 0.0,
                        top: split_y,
                        right: vw,
                        bottom: vh,
                    };
                    self.dc.FillRectangle(&guard_rect, &bg_brush);
                }
            }

            if let Ok(line_brush) = self.dc.CreateSolidColorBrush(&accent, None) {
                self.dc.DrawLine(
                    D2D_POINT_2F { x: 0.0, y: split_y },
                    D2D_POINT_2F { x: vw, y: split_y },
                    &line_brush,
                    1.5,
                    None,
                );
            }

            if let (Ok(fmt), Ok(txt_brush)) = (
                self.dwrite_factory.CreateTextFormat(
                    windows::core::w!("Segoe UI"),
                    None,
                    DWRITE_FONT_WEIGHT_SEMI_BOLD,
                    DWRITE_FONT_STYLE_NORMAL,
                    DWRITE_FONT_STRETCH_NORMAL,
                    11.0,
                    windows::core::w!("en-us"),
                ),
                self.dc.CreateSolidColorBrush(&label_col, None),
            ) {
                let wide: Vec<u16> = label_text.encode_utf16().collect();
                let label_rect = if draw_guard {
                    D2D_RECT_F {
                        left: (vw * 0.5 - 64.0).max(12.0),
                        top: split_y + 10.0,
                        right: (vw * 0.5 + 64.0).min(vw - 12.0),
                        bottom: split_y + 30.0,
                    }
                } else {
                    D2D_RECT_F {
                        left: (vw - 118.0).max(12.0),
                        top: split_y + 6.0,
                        right: vw - 12.0,
                        bottom: split_y + 24.0,
                    }
                };
                self.dc.DrawText(
                    &wide,
                    &fmt,
                    &label_rect,
                    &txt_brush,
                    D2D1_DRAW_TEXT_OPTIONS_NONE,
                    DWRITE_MEASURING_MODE_NATURAL,
                );
            }

            self.dc.SetTransform(&prev_mat);
        }
    }

    fn draw_ruler(&self, ruler: &RulerState, is_dark: bool) -> EngineResult<()> {
        let mut prev_mat = Mat3x2::identity();
        unsafe {
            self.dc.GetTransform(&mut prev_mat);
        }

        let c = ruler.angle_rad.cos();
        let s = ruler.angle_rad.sin();
        let rot = Mat3x2 {
            M11: c,
            M12: s,
            M21: -s,
            M22: c,
            M31: ruler.cx,
            M32: ruler.cy,
        };
        let combined = mul_mat3x2(rot, prev_mat);

        unsafe {
            self.dc.SetTransform(&combined);
        }

        let body_col = if is_dark {
            D2D1_COLOR_F {
                r: 0.16,
                g: 0.21,
                b: 0.29,
                a: 0.86,
            }
        } else {
            D2D1_COLOR_F {
                r: 0.96,
                g: 0.98,
                b: 1.0,
                a: 0.88,
            }
        };
        let border_col = D2D1_COLOR_F {
            r: 0.04,
            g: 0.36,
            b: 0.68,
            a: 0.82,
        };
        let tick_col = if is_dark {
            D2D1_COLOR_F {
                r: 0.82,
                g: 0.88,
                b: 0.96,
                a: 0.72,
            }
        } else {
            D2D1_COLOR_F {
                r: 0.15,
                g: 0.22,
                b: 0.34,
                a: 0.68,
            }
        };

        let body_brush = unsafe {
            self.dc
                .CreateSolidColorBrush(&body_col, None)
                .map_err(|e| EngineError::gpu("ruler body brush", e))?
        };
        let border_brush = unsafe {
            self.dc
                .CreateSolidColorBrush(&border_col, None)
                .map_err(|e| EngineError::gpu("ruler border brush", e))?
        };
        let tick_brush = unsafe {
            self.dc
                .CreateSolidColorBrush(&tick_col, None)
                .map_err(|e| EngineError::gpu("ruler tick brush", e))?
        };

        let rr = D2D1_ROUNDED_RECT {
            rect: D2D_RECT_F {
                left: -ruler.half_length,
                top: -ruler.half_width,
                right: ruler.half_length,
                bottom: ruler.half_width,
            },
            radiusX: 1.5,
            radiusY: 1.5,
        };

        unsafe {
            self.dc.FillRoundedRectangle(&rr, &body_brush);
            self.dc.DrawRoundedRectangle(&rr, &border_brush, 1.3, None);

            // Tick marks every 10px along both edges
            let mut x = -ruler.half_length + 10.0;
            let mut i = 0i32;
            while x <= ruler.half_length - 10.0 {
                let len = if i % 5 == 0 { 9.0 } else { 4.5 };
                self.dc.DrawLine(
                    D2D_POINT_2F { x, y: -ruler.half_width },
                    D2D_POINT_2F {
                        x,
                        y: -ruler.half_width + len,
                    },
                    &tick_brush,
                    0.9,
                    None,
                );
                self.dc.DrawLine(
                    D2D_POINT_2F { x, y: ruler.half_width },
                    D2D_POINT_2F {
                        x,
                        y: ruler.half_width - len,
                    },
                    &tick_brush,
                    0.9,
                    None,
                );
                x += 10.0;
                i += 1;
            }
        }

        // Angle readout in center of ruler
        if let Ok(fmt) = unsafe {
            self.dwrite_factory.CreateTextFormat(
                windows::core::w!("Segoe UI"),
                None,
                DWRITE_FONT_WEIGHT_SEMI_BOLD,
                DWRITE_FONT_STYLE_NORMAL,
                DWRITE_FONT_STRETCH_NORMAL,
                11.0,
                windows::core::w!("en-us"),
            )
        } {
            let label = format!("{:.0}°", ruler.angle_degrees());
            let wide: Vec<u16> = label.encode_utf16().collect();
            let tr = D2D_RECT_F {
                left: -26.0,
                top: -8.0,
                right: 26.0,
                bottom: 10.0,
            };
            unsafe {
                self.dc.DrawText(
                    &wide,
                    &fmt,
                    &tr,
                    &border_brush,
                    D2D1_DRAW_TEXT_OPTIONS_NONE,
                    DWRITE_MEASURING_MODE_NATURAL,
                );
            }
        }

        unsafe {
            self.dc.SetTransform(&prev_mat);
        }
        Ok(())
    }

    fn draw_selection_highlights(
        &self,
        page: &EnginePage,
        selection: &crate::scene::SelectionState,
        stroke_w: f32,
        is_dark: bool,
    ) {
        let halo_color = if is_dark {
            D2D1_COLOR_F { r: 0.376, g: 0.647, b: 0.980, a: 0.36 }
        } else {
            D2D1_COLOR_F { r: 0.043, g: 0.431, b: 0.890, a: 0.28 }
        };
        let box_fill_color = if is_dark {
            D2D1_COLOR_F { r: 0.376, g: 0.647, b: 0.980, a: 0.18 }
        } else {
            D2D1_COLOR_F { r: 0.043, g: 0.431, b: 0.890, a: 0.15 }
        };
        let box_edge_color = if is_dark {
            D2D1_COLOR_F { r: 0.576, g: 0.773, b: 0.992, a: 0.75 }
        } else {
            D2D1_COLOR_F { r: 0.043, g: 0.388, b: 0.820, a: 0.65 }
        };

        let Ok(halo_brush) = (unsafe { self.dc.CreateSolidColorBrush(&halo_color, None) }) else {
            return;
        };
        let Ok(box_fill_brush) = (unsafe { self.dc.CreateSolidColorBrush(&box_fill_color, None) }) else {
            return;
        };
        let Ok(box_edge_brush) = (unsafe { self.dc.CreateSolidColorBrush(&box_edge_color, None) }) else {
            return;
        };

        let round_props = D2D1_STROKE_STYLE_PROPERTIES1 {
            startCap: D2D1_CAP_STYLE_ROUND,
            endCap: D2D1_CAP_STYLE_ROUND,
            lineJoin: D2D1_LINE_JOIN_ROUND,
            ..Default::default()
        };
        let round_style = unsafe { self.d2d_factory.CreateStrokeStyle(&round_props, None) }.ok();

        for st in &page.strokes {
            if !selection.stroke_ids.contains(&st.id) || st.points.is_empty() {
                continue;
            }
            let halo_w = (st.base_width_px + 7.5).max(8.0);
            if st.points.len() == 1 {
                let pt = st.points[0];
                let ell = D2D1_ELLIPSE {
                    point: D2D_POINT_2F { x: pt.x, y: pt.y },
                    radiusX: halo_w * 0.5,
                    radiusY: halo_w * 0.5,
                };
                unsafe { self.dc.FillEllipse(&ell, &halo_brush); }
                continue;
            }
            if let Ok(geo) = unsafe { self.d2d_factory.CreatePathGeometry() } {
                if let Ok(sink) = unsafe { geo.Open() } {
                    unsafe {
                        sink.BeginFigure(
                            D2D_POINT_2F { x: st.points[0].x, y: st.points[0].y },
                            D2D1_FIGURE_BEGIN_HOLLOW,
                        );
                        for p in &st.points[1..] {
                            sink.AddLine(D2D_POINT_2F { x: p.x, y: p.y });
                        }
                        sink.EndFigure(D2D1_FIGURE_END_OPEN);
                        let _ = sink.Close();
                        if let Some(ref s) = round_style {
                            self.dc.DrawGeometry(&geo, &halo_brush, halo_w, s);
                        } else {
                            self.dc.DrawGeometry(&geo, &halo_brush, halo_w, None);
                        }
                    }
                }
            }
        }

        let draw_item_highlight = |l: f32, t: f32, r: f32, b: f32| {
            let rr = D2D1_ROUNDED_RECT {
                rect: D2D_RECT_F {
                    left: l - 3.0,
                    top: t - 3.0,
                    right: r + 3.0,
                    bottom: b + 3.0,
                },
                radiusX: 4.0,
                radiusY: 4.0,
            };
            unsafe {
                self.dc.FillRoundedRectangle(&rr, &box_fill_brush);
                self.dc.DrawRoundedRectangle(&rr, &box_edge_brush, (stroke_w * 0.75).max(0.8), None);
            }
        };

        for sh in &page.shapes {
            if selection.shape_ids.contains(&sh.id) {
                let (l, t, r, b) = sh.bounds();
                draw_item_highlight(l, t, r, b);
            }
        }
        for tx in &page.texts {
            if selection.text_ids.contains(&tx.id) {
                let (l, t, r, b) = tx.bounds();
                draw_item_highlight(l, t, r, b);
            }
        }
        for im in &page.images {
            if selection.image_ids.contains(&im.id) {
                let (l, t, r, b) = im.bounds();
                draw_item_highlight(l, t, r, b);
            }
        }
    }

    fn draw_selection_box(&self, left: f32, top: f32, right: f32, bottom: f32, stroke_w: f32, is_dark: bool) {
        let tint_color = if is_dark {
            D2D1_COLOR_F { r: 0.376, g: 0.647, b: 0.980, a: 0.08 }
        } else {
            D2D1_COLOR_F { r: 0.043, g: 0.388, b: 0.820, a: 0.06 }
        };
        let border_color = if is_dark {
            D2D1_COLOR_F { r: 0.376, g: 0.647, b: 0.980, a: 0.95 }
        } else {
            D2D1_COLOR_F { r: 0.043, g: 0.388, b: 0.820, a: 0.95 }
        };

        let props = D2D1_STROKE_STYLE_PROPERTIES1 {
            startCap: D2D1_CAP_STYLE_ROUND,
            endCap: D2D1_CAP_STYLE_ROUND,
            dashCap: D2D1_CAP_STYLE_ROUND,
            dashStyle: D2D1_DASH_STYLE_DASH,
            ..Default::default()
        };
        let Ok(style) = (unsafe { self.d2d_factory.CreateStrokeStyle(&props, None) }) else {
            return;
        };
        let Ok(tint_brush) = (unsafe { self.dc.CreateSolidColorBrush(&tint_color, None) }) else {
            return;
        };
        let Ok(border_brush) = (unsafe { self.dc.CreateSolidColorBrush(&border_color, None) }) else {
            return;
        };
        let Ok(white_brush) = (unsafe {
            self.dc.CreateSolidColorBrush(&D2D1_COLOR_F { r: 1.0, g: 1.0, b: 1.0, a: 1.0 }, None)
        }) else {
            return;
        };

        let rect = D2D_RECT_F { left, top, right, bottom };
        unsafe {
            self.dc.FillRectangle(&rect, &tint_brush);
            self.dc.DrawRectangle(&rect, &border_brush, stroke_w.max(1.2), &style);
        }

        let hs = (stroke_w * 2.4).clamp(3.2, 6.0);
        let corners = [(left, top), (right, top), (right, bottom), (left, bottom)];
        for (cx, cy) in corners {
            let hr = D2D_RECT_F {
                left: cx - hs,
                top: cy - hs,
                right: cx + hs,
                bottom: cy + hs,
            };
            unsafe {
                self.dc.FillRectangle(&hr, &white_brush);
                self.dc.DrawRectangle(&hr, &border_brush, (stroke_w * 0.95).max(1.0), None);
            }
        }
    }

    fn draw_rect_marquee(&self, left: f32, top: f32, right: f32, bottom: f32, stroke_w: f32, is_dark: bool) {
        let fill_color = if is_dark {
            D2D1_COLOR_F { r: 0.376, g: 0.647, b: 0.980, a: 0.18 }
        } else {
            D2D1_COLOR_F { r: 0.043, g: 0.431, b: 0.890, a: 0.14 }
        };
        let edge_color = if is_dark {
            D2D1_COLOR_F { r: 0.376, g: 0.647, b: 0.980, a: 0.96 }
        } else {
            D2D1_COLOR_F { r: 0.043, g: 0.388, b: 0.820, a: 0.96 }
        };
        let props = D2D1_STROKE_STYLE_PROPERTIES1 {
            startCap: D2D1_CAP_STYLE_ROUND,
            endCap: D2D1_CAP_STYLE_ROUND,
            dashCap: D2D1_CAP_STYLE_ROUND,
            dashStyle: D2D1_DASH_STYLE_DASH,
            ..Default::default()
        };
        let Ok(style) = (unsafe { self.d2d_factory.CreateStrokeStyle(&props, None) }) else {
            return;
        };
        let Ok(fill_brush) = (unsafe { self.dc.CreateSolidColorBrush(&fill_color, None) }) else {
            return;
        };
        let Ok(edge_brush) = (unsafe { self.dc.CreateSolidColorBrush(&edge_color, None) }) else {
            return;
        };
        let rect = D2D_RECT_F { left, top, right, bottom };
        unsafe {
            self.dc.FillRectangle(&rect, &fill_brush);
            self.dc.DrawRectangle(&rect, &edge_brush, stroke_w.max(1.2), &style);
        }
    }

    fn draw_lasso_marquee(&self, pts: &[(f32, f32)], stroke_w: f32, is_dark: bool) {
        if pts.len() < 2 {
            return;
        }
        let fill_color = if is_dark {
            D2D1_COLOR_F { r: 0.376, g: 0.647, b: 0.980, a: 0.18 }
        } else {
            D2D1_COLOR_F { r: 0.043, g: 0.431, b: 0.890, a: 0.14 }
        };
        let halo_color = if is_dark {
            D2D1_COLOR_F { r: 0.05, g: 0.07, b: 0.10, a: 0.55 }
        } else {
            D2D1_COLOR_F { r: 1.0, g: 1.0, b: 1.0, a: 0.72 }
        };
        let edge_color = if is_dark {
            D2D1_COLOR_F { r: 0.376, g: 0.647, b: 0.980, a: 0.96 }
        } else {
            D2D1_COLOR_F { r: 0.043, g: 0.388, b: 0.820, a: 0.96 }
        };

        let props = D2D1_STROKE_STYLE_PROPERTIES1 {
            startCap: D2D1_CAP_STYLE_ROUND,
            endCap: D2D1_CAP_STYLE_ROUND,
            dashCap: D2D1_CAP_STYLE_ROUND,
            lineJoin: D2D1_LINE_JOIN_ROUND,
            dashStyle: D2D1_DASH_STYLE_DASH,
            ..Default::default()
        };
        let Ok(style) = (unsafe { self.d2d_factory.CreateStrokeStyle(&props, None) }) else {
            return;
        };
        let Ok(fill_brush) = (unsafe { self.dc.CreateSolidColorBrush(&fill_color, None) }) else {
            return;
        };
        let Ok(halo_brush) = (unsafe { self.dc.CreateSolidColorBrush(&halo_color, None) }) else {
            return;
        };
        let Ok(edge_brush) = (unsafe { self.dc.CreateSolidColorBrush(&edge_color, None) }) else {
            return;
        };

        let sw = stroke_w.max(1.4);
        if pts.len() >= 3 {
            if let Ok(fill_geo) = unsafe { self.d2d_factory.CreatePathGeometry() } {
                if let Ok(sink) = unsafe { fill_geo.Open() } {
                    unsafe {
                        sink.BeginFigure(
                            D2D_POINT_2F { x: pts[0].0, y: pts[0].1 },
                            D2D1_FIGURE_BEGIN_FILLED,
                        );
                        for pt in &pts[1..] {
                            sink.AddLine(D2D_POINT_2F { x: pt.0, y: pt.1 });
                        }
                        sink.EndFigure(D2D1_FIGURE_END_CLOSED);
                        let _ = sink.Close();
                        self.dc.FillGeometry(&fill_geo, &fill_brush, None);
                    }
                }
            }
        }

        if let Ok(stroke_geo) = unsafe { self.d2d_factory.CreatePathGeometry() } {
            if let Ok(sink) = unsafe { stroke_geo.Open() } {
                unsafe {
                    sink.BeginFigure(
                        D2D_POINT_2F { x: pts[0].0, y: pts[0].1 },
                        D2D1_FIGURE_BEGIN_HOLLOW,
                    );
                    for pt in &pts[1..] {
                        sink.AddLine(D2D_POINT_2F { x: pt.0, y: pt.1 });
                    }
                    sink.EndFigure(D2D1_FIGURE_END_OPEN);
                    let _ = sink.Close();
                    self.dc.DrawGeometry(&stroke_geo, &halo_brush, sw + 1.8, None);
                    self.dc.DrawGeometry(&stroke_geo, &edge_brush, sw, &style);
                }
            }
        }
    }
}

fn mul_mat3x2(a: Mat3x2, b: Mat3x2) -> Mat3x2 {
    Mat3x2 {
        M11: a.M11 * b.M11 + a.M12 * b.M21,
        M12: a.M11 * b.M12 + a.M12 * b.M22,
        M21: a.M21 * b.M11 + a.M22 * b.M21,
        M22: a.M21 * b.M12 + a.M22 * b.M22,
        M31: a.M31 * b.M11 + a.M32 * b.M21 + b.M31,
        M32: a.M31 * b.M12 + a.M32 * b.M22 + b.M32,
    }
}

fn draw_paper_background(dc: &ID2D1DeviceContext2, paper: &PaperConfig) -> EngineResult<()> {
    let bg_argb = if paper.is_dark_paper {
        0xFF16181D
    } else {
        paper.bg_argb
    };
    let bg_color = D2D1_COLOR_F {
        r: ((bg_argb >> 16) & 0xFF) as f32 / 255.0,
        g: ((bg_argb >> 8) & 0xFF) as f32 / 255.0,
        b: (bg_argb & 0xFF) as f32 / 255.0,
        a: 1.0,
    };
    unsafe {
        dc.Clear(Some(&bg_color));
    }

    if paper.pattern == PaperPattern::Blank {
        return Ok(());
    }

    let line_color = if paper.is_dark_paper {
        D2D1_COLOR_F {
            r: 0.45,
            g: 0.52,
            b: 0.65,
            a: (paper.line_opacity * 0.75).clamp(0.08, 0.55),
        }
    } else {
        D2D1_COLOR_F {
            r: 0.55,
            g: 0.65,
            b: 0.78,
            a: paper.line_opacity.clamp(0.10, 0.65),
        }
    };

    let brush = unsafe {
        dc.CreateSolidColorBrush(&line_color, None)
            .map_err(|e| EngineError::gpu("CreateSolidColorBrush(paper)", e))?
    };

    let step = match paper.pattern {
        PaperPattern::NarrowRuled => (paper.line_spacing_px * 0.76).max(12.0),
        _ => paper.line_spacing_px.max(12.0),
    };

    let w = paper.page_width_px;
    let h = paper.page_height_px;

    match paper.pattern {
        PaperPattern::Blank => {}
        PaperPattern::Ruled | PaperPattern::NarrowRuled => {
            let mut y = 64.0;
            while y < h - 20.0 {
                unsafe {
                    dc.DrawLine(
                        D2D_POINT_2F { x: 0.0, y },
                        D2D_POINT_2F { x: w, y },
                        &brush,
                        0.75,
                        None,
                    );
                }
                y += step;
            }
            if paper.line_opacity > 0.28 {
                let margin_color = D2D1_COLOR_F {
                    r: 0.88,
                    g: 0.36,
                    b: 0.42,
                    a: 0.30,
                };
                if let Ok(mb) = unsafe { dc.CreateSolidColorBrush(&margin_color, None) } {
                    unsafe {
                        dc.DrawLine(
                            D2D_POINT_2F { x: 76.0, y: 0.0 },
                            D2D_POINT_2F { x: 76.0, y: h },
                            &mb,
                            0.9,
                            None,
                        );
                    }
                }
            }
        }
        PaperPattern::MathGrid => {
            let mut y = step;
            while y < h {
                unsafe {
                    dc.DrawLine(
                        D2D_POINT_2F { x: 0.0, y },
                        D2D_POINT_2F { x: w, y },
                        &brush,
                        0.65,
                        None,
                    );
                }
                y += step;
            }
            let mut x = step;
            while x < w {
                unsafe {
                    dc.DrawLine(
                        D2D_POINT_2F { x, y: 0.0 },
                        D2D_POINT_2F { x, y: h },
                        &brush,
                        0.65,
                        None,
                    );
                }
                x += step;
            }
        }
        PaperPattern::DotMatrix => {
            let mut y = step;
            while y < h {
                let mut x = step;
                while x < w {
                    let dot = D2D1_ELLIPSE {
                        point: D2D_POINT_2F { x, y },
                        radiusX: 1.15,
                        radiusY: 1.15,
                    };
                    unsafe { dc.FillEllipse(&dot, &brush) };
                    x += step;
                }
                y += step;
            }
        }
    }

    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn page_cache_scale_stays_sharp_and_respects_4096_cap_on_a2_pages() {
        let a4_1x = compute_page_cache_scale(96.0, 1.0, 794.0, 1123.0);
        assert!(
            (a4_1x - 1.5).abs() < 1e-3 || (a4_1x - 2.0).abs() < 1e-3,
            "unexpected a4_1x scale: {a4_1x}"
        );

        let a2_zoomed = compute_page_cache_scale(144.0, 2.5, 1588.0, 2246.0);
        assert!(
            2246.0 * a2_zoomed <= 4096.5,
            "exceeded 4096px cap: {}",
            2246.0 * a2_zoomed
        );
        assert!(a2_zoomed >= 1.0, "scale fell below 1.0: {a2_zoomed}");
    }

    #[test]
    fn page_cache_scale_quantizes_tiers_without_thrashing() {
        let s1 = compute_page_cache_scale(96.0, 1.0, 794.0, 1123.0);
        let s14 = compute_page_cache_scale(96.0, 1.4, 794.0, 1123.0);
        assert_eq!(s1, s14);
        assert!((s1 - 1.5).abs() < 1e-6);

        let s20 = compute_page_cache_scale(96.0, 2.0, 794.0, 1123.0);
        assert!((s20 - 2.0).abs() < 1e-6);

        let s30 = compute_page_cache_scale(96.0, 3.0, 794.0, 1123.0);
        assert!((s30 - 3.0).abs() < 1e-6);
    }
}
