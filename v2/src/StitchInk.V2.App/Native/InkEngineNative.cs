using System.Runtime.InteropServices;

namespace StitchInk.V2.App.Native;

[StructLayout(LayoutKind.Sequential)]
internal struct PenConfigC
{
    public uint Kind;
    public uint ColorArgb;
    public float BaseWidthPx;
    public float Opacity;
    public byte PressureEnabled;
    public byte Pad0;
    public byte Pad1;
    public byte Pad2;
}

[StructLayout(LayoutKind.Sequential)]
internal struct PaperConfigC
{
    public uint Pattern;
    public uint BgArgb;
    public float LineSpacingPx;
    public float LineOpacity;
    public float PageWidthPx;
    public float PageHeightPx;
    public byte IsDarkPaper;
    public byte Pad0;
    public byte Pad1;
    public byte Pad2;
}

[StructLayout(LayoutKind.Sequential)]
internal struct TelemetrySnapshotC
{
    public uint LastDeviceKind;
    public float PointerHz;
    public float LastPressure;
    public float LastTiltX;
    public float LastTiltY;
    public uint StrokeCount;
    public float Zoom;
    public byte CanUndo;
    public byte CanRedo;
    public ushort ActivePageIndex;
}

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void SceneChangedCallback(uint pageIdx, IntPtr userData);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void ActivePageChangedCallback(uint pageIdx, IntPtr userData);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void AutoAppendPageCallback(IntPtr userData);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void TextInsertRequestedCallback(
    uint pageIdx,
    float localX,
    float localY,
    float screenX,
    float screenY,
    IntPtr userData);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void ZoomChangedCallback(float zoom, IntPtr userData);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void SelectionChangedCallback(byte hasSelection, uint count, IntPtr userData);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void EraseCompletedCallback(IntPtr userData);

internal static class InkEngineNative
{
    private const string DllName = "ink_engine.dll";

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_create(IntPtr parentHwnd, int width, int height, float dpi, out IntPtr outEngine);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_destroy(IntPtr engine);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr ink_engine_get_hwnd(IntPtr engine);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern byte ink_engine_is_interacting(IntPtr engine);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_resize(IntPtr engine, int width, int height, float dpi);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_set_pen(IntPtr engine, ref PenConfigC cfg);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_set_tool(IntPtr engine, uint toolMode, float eraserRadiusPx, byte eraserWholeStroke);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_set_shape_mode(IntPtr engine, uint shapeKind, byte filled);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_focus_canvas(IntPtr engine);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_clear_laser_strokes(IntPtr engine);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_delete_selection(IntPtr engine);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_clear_selection(IntPtr engine);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_export_selection_json(IntPtr engine, out IntPtr outJson);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_paste_to_page_json(
        IntPtr engine,
        uint pageIdx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string jsonUtf8,
        float offsetX,
        float offsetY);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_clone_selection(IntPtr engine, float offsetX, float offsetY);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_align_selection(IntPtr engine, uint alignMode);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_replace_selection_json(
        IntPtr engine,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string jsonUtf8,
        byte selectInserted);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_set_selection_callback(
        IntPtr engine,
        SelectionChangedCallback? onSelectionChanged);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_set_erase_completed_callback(
        IntPtr engine,
        EraseCompletedCallback? onEraseCompleted);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_set_interaction_settings(
        IntPtr engine,
        byte backToPenAfterErase,
        byte doubleTapZoomEnabled,
        uint writingAreaMode,
        byte autoScrollLtr,
        uint inputMode);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_add_image_bgra(
        IntPtr engine,
        uint pageIdx,
        float x,
        float y,
        float width,
        float height,
        [In] byte[] bgraPixels,
        uint pxWidth,
        uint pxHeight);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_set_ruler_visible(IntPtr engine, byte visible);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_set_pages(IntPtr engine, [In] PaperConfigC[] papers, uint count);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_append_page(IntPtr engine, ref PaperConfigC paper);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_set_page_paper(IntPtr engine, uint pageIdx, ref PaperConfigC paper);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_set_page_background_bgra(
        IntPtr engine,
        uint pageIdx,
        [In] byte[] bgraPixels,
        uint widthPx,
        uint heightPx);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_clear_page_background(IntPtr engine, uint pageIdx);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_add_text(
        IntPtr engine,
        uint pageIdx,
        float x,
        float y,
        float fontSizePx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string textUtf8);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_scroll_to_page(IntPtr engine, uint pageIdx);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_reset_camera(IntPtr engine);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_undo(IntPtr engine);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_redo(IntPtr engine);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_clear_page(IntPtr engine, uint pageIdx);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_get_telemetry(IntPtr engine, out TelemetrySnapshotC outStats);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_export_page_json(IntPtr engine, uint pageIdx, out IntPtr outJson);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_load_page_json(
        IntPtr engine,
        uint pageIdx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string jsonUtf8);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int ink_engine_set_callbacks(
        IntPtr engine,
        SceneChangedCallback? onSceneChanged,
        ActivePageChangedCallback? onActivePageChanged,
        AutoAppendPageCallback? onAutoAppendPage,
        TextInsertRequestedCallback? onTextInsertRequested,
        ZoomChangedCallback? onZoomChanged,
        IntPtr userData);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void ink_engine_free_string(IntPtr ptr);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr ink_engine_last_error();

    public static string GetLastErrorMessage()
    {
        var ptr = ink_engine_last_error();
        return ptr == IntPtr.Zero ? string.Empty : (Marshal.PtrToStringUTF8(ptr) ?? string.Empty);
    }

    public static void ThrowIfError(int code, string operation)
    {
        if (code == 0) return;
        string detail = GetLastErrorMessage();
        throw new InvalidOperationException($"{operation} failed (code={code}): {detail}");
    }
}
