using StitchInk.V2.App.Controls;
using Xunit;

namespace StitchInk.V2.Tests;

public sealed class PopupDismissHelperTests
{
    [Fact]
    public void UnpackLParamPoint_HandlesPositiveAndNegativeMultiMonitorCoords()
    {
        IntPtr pos = new((420 << 16) | (1280 & 0xFFFF));
        Assert.Equal((1280, 420), PopupDismissHelper.UnpackLParamPoint(pos));

        int negX = -320;
        int negY = -48;
        IntPtr neg = new(((negY & 0xFFFF) << 16) | (negX & 0xFFFF));
        Assert.Equal((-320, -48), PopupDismissHelper.UnpackLParamPoint(neg));
    }

    [Theory]
    [InlineData(PopupDismissHelper.WmPointerDown, true, true)]
    [InlineData(PopupDismissHelper.WmNcPointerDown, true, true)]
    [InlineData(PopupDismissHelper.WmMouseWheel, true, true)]
    [InlineData(PopupDismissHelper.WmNcLButtonDown, true, true)]
    [InlineData(PopupDismissHelper.WmLButtonDown, true, false)]
    [InlineData(PopupDismissHelper.WmRButtonDown, true, false)]
    [InlineData(PopupDismissHelper.WmMButtonDown, true, false)]
    [InlineData(0x0200, false, false)] // WM_MOUSEMOVE should not dismiss
    [InlineData(0x0245, false, false)] // WM_POINTERUPDATE should not dismiss
    public void IsDismissMessage_ClassifiesWin32MessagesAccurately(
        int msg,
        bool expectedDismiss,
        bool expectedScreenCoords)
    {
        bool isDismiss = PopupDismissHelper.IsDismissMessage(msg, out bool isScreenCoords);
        Assert.Equal(expectedDismiss, isDismiss);
        Assert.Equal(expectedScreenCoords, isScreenCoords);
    }

    [Fact]
    public void ShouldDismissPopup_DismissesOnOutsideCanvasOrPageClick_PreservesInsideAndToggleTarget()
    {
        // Pen down / click on canvas or pages (outside popup & outside toggle target) -> MUST dismiss
        Assert.True(PopupDismissHelper.ShouldDismissPopup(
            isOpen: true,
            isInsidePopup: false,
            isMouseWheel: false,
            isToggleTargetPopup: true,
            isInsideToggleTarget: false));

        // Click/drag inside PenPopup (selecting nib, color, slider) -> MUST stay open
        Assert.False(PopupDismissHelper.ShouldDismissPopup(
            isOpen: true,
            isInsidePopup: true,
            isMouseWheel: false,
            isToggleTargetPopup: true,
            isInsideToggleTarget: false));

        // Click directly on the popup's own toolbar toggle button -> let toggle handler close without re-opening
        Assert.False(PopupDismissHelper.ShouldDismissPopup(
            isOpen: true,
            isInsidePopup: false,
            isMouseWheel: false,
            isToggleTargetPopup: true,
            isInsideToggleTarget: true));

        // Mouse wheel over toggle button or canvas -> MUST dismiss
        Assert.True(PopupDismissHelper.ShouldDismissPopup(
            isOpen: true,
            isInsidePopup: false,
            isMouseWheel: true,
            isToggleTargetPopup: true,
            isInsideToggleTarget: true));

        // Non-toggle popup (e.g. TextInputPopup whose PlacementTarget is InkHost) clicked on canvas -> MUST dismiss
        Assert.True(PopupDismissHelper.ShouldDismissPopup(
            isOpen: true,
            isInsidePopup: false,
            isMouseWheel: false,
            isToggleTargetPopup: false,
            isInsideToggleTarget: true));
    }

    [Theory]
    [InlineData(PopupDismissHelper.WmLButtonDown, true)]
    [InlineData(PopupDismissHelper.WmRButtonDown, true)]
    [InlineData(PopupDismissHelper.WmMButtonDown, true)]
    [InlineData(PopupDismissHelper.WmPointerDown, true)]
    [InlineData(0x0001, false)] // WM_CREATE
    public void IsParentNotifyPointerOrMouseDown_DetectsChildCanvasInteractions(int childEvent, bool expected)
    {
        IntPtr wParam = new((0x1234 << 16) | (childEvent & 0xFFFF));
        Assert.Equal(expected, PopupDismissHelper.IsParentNotifyPointerOrMouseDown(wParam));
    }
}
