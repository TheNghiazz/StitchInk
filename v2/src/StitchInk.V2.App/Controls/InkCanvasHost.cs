using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using InkFlow.Core.Models;
using StitchInk.V2.App.Native;

namespace StitchInk.V2.App.Controls;

public enum V2ToolMode : uint
{
    Pen = 0,
    EraserPrecision = 1,
    EraserWhole = 2,
    PanZoom = 3,
    Shape = 4,
    Text = 5,
    SelectLasso = 6,
    SelectRect = 7,
    Laserpoint = 8
}

public readonly record struct TextInsertRequest(
    int PageIndex,
    float LocalX,
    float LocalY,
    float ScreenX,
    float ScreenY);

public sealed class InkCanvasHost : HwndHost
{
    private IntPtr _engine;
    private SceneChangedCallback? _pinnedSceneChanged;
    private ActivePageChangedCallback? _pinnedActivePageChanged;
    private AutoAppendPageCallback? _pinnedAutoAppendPage;
    private TextInsertRequestedCallback? _pinnedTextInsert;
    private ZoomChangedCallback? _pinnedZoomChanged;
    private SelectionChangedCallback? _pinnedSelectionChanged;
    private EraseCompletedCallback? _pinnedEraseCompleted;

    private PenConfigC _pendingPen = new()
    {
        Kind = 0,
        ColorArgb = 0xFF101828,
        BaseWidthPx = 3.0f,
        Opacity = 1.0f,
        PressureEnabled = 1
    };

    private V2ToolMode _pendingTool = V2ToolMode.Pen;
    private float _pendingEraserRadius = 14f;
    private bool _pendingEraserWholeStroke = true;
    private bool _pendingRulerVisible;
    private bool _pendingBackToPenAfterErase = true;
    private bool _pendingDoubleTapZoomEnabled = true;
    private uint _pendingWritingAreaMode;
    private bool _pendingAutoScrollLtr;
    private uint _pendingInputMode;

    public event Action<int>? SceneChanged;
    public event Action<int>? ActivePageChanged;
    public event Action? AutoAppendPageRequested;
    public event Action<TextInsertRequest>? TextInsertRequested;
    public event Action<float>? ZoomChanged;
    public event Action<bool, int>? SelectionChanged;
    public event Action? EraseCompleted;
    public event Func<Key, ModifierKeys, bool>? AcceleratorKeyDown;

    public bool IsEngineReady => _engine != IntPtr.Zero;
    public bool IsInteracting => _engine != IntPtr.Zero && InkEngineNative.ink_engine_is_interacting(_engine) != 0;

    public InkCanvasHost()
    {
        Focusable = true;
        // Prevent WPF RealTimeStylus / Flicks from intercepting Win32 WM_POINTER on the hosted child HWND
        Stylus.SetIsFlicksEnabled(this, false);
        Stylus.SetIsPressAndHoldEnabled(this, false);
        Stylus.SetIsTapFeedbackEnabled(this, false);
        Stylus.SetIsTouchFeedbackEnabled(this, false);
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        var dpiScale = VisualTreeHelper.GetDpi(this);
        float dpi = (float)Math.Max(96.0, dpiScale.PixelsPerInchX);
        int widthPx = Math.Max(1, (int)Math.Round(ActualWidth * dpiScale.DpiScaleX));
        int heightPx = Math.Max(1, (int)Math.Round(ActualHeight * dpiScale.DpiScaleY));

        int rc = InkEngineNative.ink_engine_create(hwndParent.Handle, widthPx, heightPx, dpi, out _engine);
        InkEngineNative.ThrowIfError(rc, "ink_engine_create");

        _pinnedSceneChanged = OnNativeSceneChanged;
        _pinnedActivePageChanged = OnNativeActivePageChanged;
        _pinnedAutoAppendPage = OnNativeAutoAppendPage;
        _pinnedTextInsert = OnNativeTextInsertRequested;
        _pinnedZoomChanged = OnNativeZoomChanged;
        _pinnedSelectionChanged = OnNativeSelectionChanged;
        _pinnedEraseCompleted = OnNativeEraseCompleted;

        InkEngineNative.ThrowIfError(
            InkEngineNative.ink_engine_set_callbacks(
                _engine,
                _pinnedSceneChanged,
                _pinnedActivePageChanged,
                _pinnedAutoAppendPage,
                _pinnedTextInsert,
                _pinnedZoomChanged,
                IntPtr.Zero),
            "ink_engine_set_callbacks");

        InkEngineNative.ThrowIfError(
            InkEngineNative.ink_engine_set_selection_callback(_engine, _pinnedSelectionChanged),
            "ink_engine_set_selection_callback");

        InkEngineNative.ThrowIfError(
            InkEngineNative.ink_engine_set_erase_completed_callback(_engine, _pinnedEraseCompleted),
            "ink_engine_set_erase_completed_callback");

        ApplyPendingState();

        IntPtr childHwnd = InkEngineNative.ink_engine_get_hwnd(_engine);
        return new HandleRef(this, childHwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        if (_engine != IntPtr.Zero)
        {
            InkEngineNative.ink_engine_set_erase_completed_callback(_engine, null);
            InkEngineNative.ink_engine_set_selection_callback(_engine, null);
            InkEngineNative.ink_engine_set_callbacks(_engine, null, null, null, null, null, IntPtr.Zero);
            InkEngineNative.ink_engine_destroy(_engine);
            _engine = IntPtr.Zero;
        }
        _pinnedSceneChanged = null;
        _pinnedActivePageChanged = null;
        _pinnedAutoAppendPage = null;
        _pinnedTextInsert = null;
        _pinnedZoomChanged = null;
        _pinnedSelectionChanged = null;
        _pinnedEraseCompleted = null;
    }

    protected override void OnWindowPositionChanged(Rect rcBoundingBox)
    {
        base.OnWindowPositionChanged(rcBoundingBox);
        if (_engine == IntPtr.Zero) return;

        var dpiScale = VisualTreeHelper.GetDpi(this);
        int w = Math.Max(0, (int)Math.Round(rcBoundingBox.Width));
        int h = Math.Max(0, (int)Math.Round(rcBoundingBox.Height));
        float dpi = (float)Math.Max(96.0, dpiScale.PixelsPerInchX);
        InkEngineNative.ink_engine_resize(_engine, w, h, dpi);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (_engine == IntPtr.Zero) return;

        int w = Math.Max(0, (int)Math.Round(ActualWidth * newDpi.DpiScaleX));
        int h = Math.Max(0, (int)Math.Round(ActualHeight * newDpi.DpiScaleY));
        InkEngineNative.ink_engine_resize(_engine, w, h, (float)newDpi.PixelsPerInchX);
    }

    private void OnNativeSceneChanged(uint pageIdx, IntPtr _)
    {
        int idx = (int)pageIdx;
        Dispatcher.BeginInvoke(() => SceneChanged?.Invoke(idx));
    }

    private void OnNativeActivePageChanged(uint pageIdx, IntPtr _)
    {
        int idx = (int)pageIdx;
        Dispatcher.BeginInvoke(() => ActivePageChanged?.Invoke(idx));
    }

    private void OnNativeAutoAppendPage(IntPtr _)
    {
        Dispatcher.BeginInvoke(() => AutoAppendPageRequested?.Invoke());
    }

    private void OnNativeTextInsertRequested(
        uint pageIdx,
        float localX,
        float localY,
        float screenX,
        float screenY,
        IntPtr _)
    {
        var req = new TextInsertRequest((int)pageIdx, localX, localY, screenX, screenY);
        Dispatcher.BeginInvoke(() => TextInsertRequested?.Invoke(req));
    }

    private void OnNativeZoomChanged(float zoom, IntPtr _)
    {
        Dispatcher.BeginInvoke(() => ZoomChanged?.Invoke(zoom));
    }

    private void OnNativeSelectionChanged(byte hasSelection, uint count, IntPtr _)
    {
        bool active = hasSelection != 0;
        int selectedCount = (int)count;
        Dispatcher.BeginInvoke(() => SelectionChanged?.Invoke(active, selectedCount));
    }

    private void OnNativeEraseCompleted(IntPtr _)
    {
        Dispatcher.BeginInvoke(() => EraseCompleted?.Invoke());
    }

    private void ApplyPendingState()
    {
        if (_engine == IntPtr.Zero) return;
        InkEngineNative.ink_engine_set_pen(_engine, ref _pendingPen);
        InkEngineNative.ink_engine_set_tool(
            _engine,
            (uint)_pendingTool,
            _pendingEraserRadius,
            (byte)(_pendingEraserWholeStroke ? 1 : 0));
        InkEngineNative.ink_engine_set_ruler_visible(_engine, (byte)(_pendingRulerVisible ? 1 : 0));
        InkEngineNative.ink_engine_set_interaction_settings(
            _engine,
            (byte)(_pendingBackToPenAfterErase ? 1 : 0),
            (byte)(_pendingDoubleTapZoomEnabled ? 1 : 0),
            _pendingWritingAreaMode,
            (byte)(_pendingAutoScrollLtr ? 1 : 0),
            _pendingInputMode);
    }

    public void SetInteractionSettings(
        bool backToPenAfterErase,
        bool doubleTapZoomEnabled,
        uint writingAreaMode,
        bool autoScrollLeftToRight,
        uint inputMode)
    {
        _pendingBackToPenAfterErase = backToPenAfterErase;
        _pendingDoubleTapZoomEnabled = doubleTapZoomEnabled;
        _pendingWritingAreaMode = writingAreaMode;
        _pendingAutoScrollLtr = autoScrollLeftToRight;
        _pendingInputMode = inputMode;

        if (_engine != IntPtr.Zero)
        {
            InkEngineNative.ThrowIfError(
                InkEngineNative.ink_engine_set_interaction_settings(
                    _engine,
                    (byte)(backToPenAfterErase ? 1 : 0),
                    (byte)(doubleTapZoomEnabled ? 1 : 0),
                    writingAreaMode,
                    (byte)(autoScrollLeftToRight ? 1 : 0),
                    inputMode),
                "ink_engine_set_interaction_settings");
        }
    }

    public void SetPen(PenProfile profile)
    {
        _pendingPen = new PenConfigC
        {
            Kind = InkEngineDtos.ToRustPenKind(profile.Kind),
            ColorArgb = InkEngineDtos.HexToArgb(profile.ColorHex),
            BaseWidthPx = Math.Max(0.8f, profile.WidthMm * 3.2f),
            Opacity = Math.Clamp(profile.Opacity, 0.05f, 1.0f),
            PressureEnabled = 1 // Pressure is always enabled by default
        };
        if (_engine != IntPtr.Zero)
        {
            InkEngineNative.ThrowIfError(InkEngineNative.ink_engine_set_pen(_engine, ref _pendingPen), "ink_engine_set_pen");
        }
    }

    public void SetTool(V2ToolMode tool, float eraserRadiusPx, bool eraserWholeStroke)
    {
        _pendingTool = tool;
        _pendingEraserRadius = eraserRadiusPx;
        _pendingEraserWholeStroke = eraserWholeStroke;
        if (_engine != IntPtr.Zero)
        {
            InkEngineNative.ThrowIfError(
                InkEngineNative.ink_engine_set_tool(_engine, (uint)tool, eraserRadiusPx, (byte)(eraserWholeStroke ? 1 : 0)),
                "ink_engine_set_tool");
        }
    }

    public void SetShapeMode(ShapeKind shapeKind, bool filled)
    {
        _pendingTool = V2ToolMode.Shape;
        if (_engine != IntPtr.Zero)
        {
            InkEngineNative.ThrowIfError(
                InkEngineNative.ink_engine_set_shape_mode(_engine, InkEngineDtos.ToRustShapeKind(shapeKind), (byte)(filled ? 1 : 0)),
                "ink_engine_set_shape_mode");
        }
    }

    public void SetRulerVisible(bool visible)
    {
        _pendingRulerVisible = visible;
        if (_engine != IntPtr.Zero)
        {
            InkEngineNative.ink_engine_set_ruler_visible(_engine, (byte)(visible ? 1 : 0));
        }
    }

    public void SetPages(IReadOnlyList<PaperConfig> papers)
    {
        if (_engine == IntPtr.Zero) return;
        var native = new PaperConfigC[Math.Max(1, papers.Count)];
        if (papers.Count == 0)
        {
            native[0] = InkEngineDtos.ToNativePaper(new PaperConfig());
        }
        else
        {
            for (int i = 0; i < papers.Count; i++)
                native[i] = InkEngineDtos.ToNativePaper(papers[i]);
        }
        InkEngineNative.ThrowIfError(
            InkEngineNative.ink_engine_set_pages(_engine, native, (uint)native.Length),
            "ink_engine_set_pages");
    }

    public void AppendPage(PaperConfig paper)
    {
        if (_engine == IntPtr.Zero) return;
        var native = InkEngineDtos.ToNativePaper(paper);
        InkEngineNative.ThrowIfError(
            InkEngineNative.ink_engine_append_page(_engine, ref native),
            "ink_engine_append_page");
    }

    public void SetPagePaper(int pageIdx, PaperConfig paper)
    {
        if (_engine == IntPtr.Zero || pageIdx < 0) return;
        var native = InkEngineDtos.ToNativePaper(paper);
        InkEngineNative.ThrowIfError(
            InkEngineNative.ink_engine_set_page_paper(_engine, (uint)pageIdx, ref native),
            "ink_engine_set_page_paper");
    }

    public void SetPageBackgroundBgra(int pageIdx, byte[] bgraPixels, int widthPx, int heightPx)
    {
        if (_engine == IntPtr.Zero || pageIdx < 0 || bgraPixels.Length == 0) return;
        InkEngineNative.ThrowIfError(
            InkEngineNative.ink_engine_set_page_background_bgra(
                _engine,
                (uint)pageIdx,
                bgraPixels,
                (uint)widthPx,
                (uint)heightPx),
            "ink_engine_set_page_background_bgra");
    }

    public void ClearPageBackground(int pageIdx)
    {
        if (_engine == IntPtr.Zero || pageIdx < 0) return;
        InkEngineNative.ink_engine_clear_page_background(_engine, (uint)pageIdx);
    }

    public void AddText(int pageIdx, float x, float y, float fontSizePx, string text)
    {
        if (_engine == IntPtr.Zero || pageIdx < 0 || string.IsNullOrWhiteSpace(text)) return;
        InkEngineNative.ThrowIfError(
            InkEngineNative.ink_engine_add_text(_engine, (uint)pageIdx, x, y, fontSizePx, text),
            "ink_engine_add_text");
    }

    public void ScrollToPage(int pageIdx)
    {
        if (_engine == IntPtr.Zero || pageIdx < 0) return;
        InkEngineNative.ink_engine_scroll_to_page(_engine, (uint)pageIdx);
    }

    public void ResetCamera()
    {
        if (_engine != IntPtr.Zero)
            InkEngineNative.ink_engine_reset_camera(_engine);
    }

    public void Undo()
    {
        if (_engine != IntPtr.Zero)
            InkEngineNative.ink_engine_undo(_engine);
    }

    public void Redo()
    {
        if (_engine != IntPtr.Zero)
            InkEngineNative.ink_engine_redo(_engine);
    }

    public void ClearPage(int pageIdx)
    {
        if (_engine != IntPtr.Zero && pageIdx >= 0)
            InkEngineNative.ink_engine_clear_page(_engine, (uint)pageIdx);
    }

    protected override bool TabIntoCore(TraversalRequest request)
    {
        FocusCanvas();
        return true;
    }

    protected override bool TranslateAcceleratorCore(ref MSG msg, ModifierKeys modifiers)
    {
        const int WmKeyDown = 0x0100;
        const int WmSysKeyDown = 0x0104;
        if ((msg.message == WmKeyDown || msg.message == WmSysKeyDown) && AcceleratorKeyDown is not null)
        {
            var key = KeyInterop.KeyFromVirtualKey((int)msg.wParam);
            if (AcceleratorKeyDown.Invoke(key, modifiers))
            {
                return true;
            }
        }
        return base.TranslateAcceleratorCore(ref msg, modifiers);
    }

    public void FocusCanvas()
    {
        if (_engine == IntPtr.Zero) return;
        Keyboard.ClearFocus();
        Keyboard.Focus(this);
        InkEngineNative.ink_engine_focus_canvas(_engine);
    }

    public void ClearLaserStrokes()
    {
        if (_engine != IntPtr.Zero)
            InkEngineNative.ink_engine_clear_laser_strokes(_engine);
    }

    public void DeleteSelection()
    {
        if (_engine != IntPtr.Zero)
            InkEngineNative.ink_engine_delete_selection(_engine);
    }

    public void ClearSelection()
    {
        if (_engine != IntPtr.Zero)
            InkEngineNative.ink_engine_clear_selection(_engine);
    }

    public string ExportSelectionJson()
    {
        if (_engine == IntPtr.Zero) return "{}";
        int rc = InkEngineNative.ink_engine_export_selection_json(_engine, out IntPtr ptr);
        InkEngineNative.ThrowIfError(rc, "ink_engine_export_selection_json");
        try
        {
            return Marshal.PtrToStringUTF8(ptr) ?? "{}";
        }
        finally
        {
            InkEngineNative.ink_engine_free_string(ptr);
        }
    }

    public void PasteToPageJson(int pageIdx, string json, float offsetX = 24f, float offsetY = 24f)
    {
        if (_engine == IntPtr.Zero || pageIdx < 0 || string.IsNullOrWhiteSpace(json)) return;
        InkEngineNative.ThrowIfError(
            InkEngineNative.ink_engine_paste_to_page_json(_engine, (uint)pageIdx, json, offsetX, offsetY),
            "ink_engine_paste_to_page_json");
    }

    public void CloneSelection(float offsetX = 24f, float offsetY = 24f)
    {
        if (_engine == IntPtr.Zero) return;
        InkEngineNative.ThrowIfError(
            InkEngineNative.ink_engine_clone_selection(_engine, offsetX, offsetY),
            "ink_engine_clone_selection");
    }

    public void AlignSelection(uint alignMode)
    {
        if (_engine == IntPtr.Zero) return;
        InkEngineNative.ThrowIfError(
            InkEngineNative.ink_engine_align_selection(_engine, alignMode),
            "ink_engine_align_selection");
    }

    public void ReplaceSelectionJson(string json, bool selectInserted)
    {
        if (_engine == IntPtr.Zero || string.IsNullOrWhiteSpace(json)) return;
        InkEngineNative.ThrowIfError(
            InkEngineNative.ink_engine_replace_selection_json(_engine, json, (byte)(selectInserted ? 1 : 0)),
            "ink_engine_replace_selection_json");
    }

    public void AddImageBgra(int pageIdx, float x, float y, float width, float height, byte[] bgraPixels, int pxWidth, int pxHeight)
    {
        if (_engine == IntPtr.Zero || pageIdx < 0 || bgraPixels.Length == 0) return;
        InkEngineNative.ThrowIfError(
            InkEngineNative.ink_engine_add_image_bgra(
                _engine,
                (uint)pageIdx,
                x,
                y,
                width,
                height,
                bgraPixels,
                (uint)pxWidth,
                (uint)pxHeight),
            "ink_engine_add_image_bgra");
    }

    internal TelemetrySnapshotC GetTelemetry()
    {
        if (_engine == IntPtr.Zero) return default;
        int rc = InkEngineNative.ink_engine_get_telemetry(_engine, out var stats);
        return rc == 0 ? stats : default;
    }

    public string ExportPageJson(int pageIdx)
    {
        if (_engine == IntPtr.Zero || pageIdx < 0) return "{}";
        int rc = InkEngineNative.ink_engine_export_page_json(_engine, (uint)pageIdx, out IntPtr ptr);
        InkEngineNative.ThrowIfError(rc, "ink_engine_export_page_json");
        try
        {
            return Marshal.PtrToStringUTF8(ptr) ?? "{}";
        }
        finally
        {
            InkEngineNative.ink_engine_free_string(ptr);
        }
    }

    public void LoadPageJson(int pageIdx, string json)
    {
        if (_engine == IntPtr.Zero || pageIdx < 0) return;
        int rc = InkEngineNative.ink_engine_load_page_json(_engine, (uint)pageIdx, json);
        InkEngineNative.ThrowIfError(rc, "ink_engine_load_page_json");
    }
}
