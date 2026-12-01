using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;

namespace StitchInk.V2.App.Controls;

/// <summary>
/// Reliable Win32 + WPF popup outside-input dismissal helpers.
/// Handles WM_POINTERDOWN (stylus/touch) and mouse/wheel input over hosted Win32 HwndHost
/// child windows and WPF regions even when WPF Popup mouse capture is bypassed or dropped.
/// </summary>
public static class PopupDismissHelper
{
    public const int WmNcLButtonDown = 0x00A1;
    public const int WmNcRButtonDown = 0x00A4;
    public const int WmNcMButtonDown = 0x00A7;
    public const int WmLButtonDown = 0x0201;
    public const int WmRButtonDown = 0x0204;
    public const int WmMButtonDown = 0x0207;
    public const int WmMouseWheel = 0x020A;
    public const int WmParentNotify = 0x0210;
    public const int WmNcPointerDown = 0x0242;
    public const int WmPointerDown = 0x0246;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr hWnd, ref NativePoint lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    public static (int X, int Y) UnpackLParamPoint(IntPtr lParam)
    {
        long raw = lParam.ToInt64();
        int x = unchecked((short)(raw & 0xFFFF));
        int y = unchecked((short)((raw >> 16) & 0xFFFF));
        return (x, y);
    }

    public static bool IsDismissMessage(int message, out bool lParamIsScreenCoords)
    {
        switch (message)
        {
            case WmPointerDown:
            case WmNcPointerDown:
            case WmNcLButtonDown:
            case WmNcRButtonDown:
            case WmNcMButtonDown:
            case WmMouseWheel:
                lParamIsScreenCoords = true;
                return true;

            case WmLButtonDown:
            case WmRButtonDown:
            case WmMButtonDown:
                lParamIsScreenCoords = false;
                return true;

            default:
                lParamIsScreenCoords = false;
                return false;
        }
    }

    public static bool IsParentNotifyPointerOrMouseDown(IntPtr wParam)
    {
        int childEvent = unchecked((int)(wParam.ToInt64() & 0xFFFF));
        return childEvent is WmLButtonDown or WmRButtonDown or WmMButtonDown or WmPointerDown;
    }

    public static bool IsPointInsideRect(double x, double y, double left, double top, double right, double bottom)
        => x >= left && x <= right && y >= top && y <= bottom;

    public static bool ShouldDismissPopup(
        bool isOpen,
        bool isInsidePopup,
        bool isMouseWheel,
        bool isToggleTargetPopup,
        bool isInsideToggleTarget)
    {
        if (!isOpen || isInsidePopup)
            return false;

        if (!isMouseWheel && isToggleTargetPopup && isInsideToggleTarget)
            return false;

        return true;
    }

    public static bool TryGetMessageScreenPoint(in MSG msg, bool lParamIsScreenCoords, out int screenX, out int screenY)
    {
        if (lParamIsScreenCoords)
        {
            (screenX, screenY) = UnpackLParamPoint(msg.lParam);
            return true;
        }

        var (cx, cy) = UnpackLParamPoint(msg.lParam);
        var pt = new NativePoint { X = cx, Y = cy };
        if (msg.hwnd != IntPtr.Zero && ClientToScreen(msg.hwnd, ref pt))
        {
            screenX = pt.X;
            screenY = pt.Y;
            return true;
        }

        screenX = msg.pt_x;
        screenY = msg.pt_y;
        return true;
    }

    public static bool TryGetCursorScreenPoint(out int screenX, out int screenY)
    {
        if (GetCursorPos(out var pt))
        {
            screenX = pt.X;
            screenY = pt.Y;
            return true;
        }
        screenX = 0;
        screenY = 0;
        return false;
    }

    public static bool IsHwndOfPopup(Popup popup, IntPtr hwnd)
    {
        if (!popup.IsOpen || hwnd == IntPtr.Zero || popup.Child is null)
            return false;

        return PresentationSource.FromVisual(popup.Child) is HwndSource src && src.Handle == hwnd;
    }

    public static bool IsScreenPointInsidePopup(Popup popup, int screenX, int screenY)
    {
        if (!popup.IsOpen || popup.Child is not FrameworkElement child)
            return false;

        try
        {
            var source = PresentationSource.FromVisual(child);
            if (source is null)
                return false;

            if (child.ActualWidth > 0 && child.ActualHeight > 0)
            {
                Point topLeft = child.PointToScreen(new Point(0, 0));
                Point bottomRight = child.PointToScreen(new Point(child.ActualWidth, child.ActualHeight));
                return IsPointInsideRect(screenX, screenY, topLeft.X, topLeft.Y, bottomRight.X, bottomRight.Y);
            }

            if (source is HwndSource hwndSource && GetWindowRect(hwndSource.Handle, out var rect))
            {
                return IsPointInsideRect(screenX, screenY, rect.Left, rect.Top, rect.Right, rect.Bottom);
            }
        }
        catch
        {
            // Visual disconnected during close transition
        }

        return false;
    }

    public static bool IsScreenPointInsideElement(FrameworkElement? element, int screenX, int screenY)
    {
        if (element is null || !element.IsVisible || element.ActualWidth <= 0 || element.ActualHeight <= 0)
            return false;

        try
        {
            if (PresentationSource.FromVisual(element) is null)
                return false;

            Point topLeft = element.PointToScreen(new Point(0, 0));
            Point bottomRight = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));
            return IsPointInsideRect(screenX, screenY, topLeft.X, topLeft.Y, bottomRight.X, bottomRight.Y);
        }
        catch
        {
            return false;
        }
    }
}
