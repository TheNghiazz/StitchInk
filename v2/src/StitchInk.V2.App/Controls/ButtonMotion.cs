using System.Windows;

namespace StitchInk.V2.App.Controls;

/// <summary>
/// Attached motion state for smooth active/selected transitions on toolbar buttons and swatches.
/// </summary>
public static class ButtonMotion
{
    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.RegisterAttached(
        "IsActive",
        typeof(bool),
        typeof(ButtonMotion),
        new FrameworkPropertyMetadata(false));

    public static bool GetIsActive(DependencyObject obj) => (bool)obj.GetValue(IsActiveProperty);

    public static void SetIsActive(DependencyObject obj, bool value) => obj.SetValue(IsActiveProperty, value);
}
