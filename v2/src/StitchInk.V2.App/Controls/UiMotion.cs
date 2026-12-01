using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace StitchInk.V2.App.Controls;

/// <summary>
/// Centralized fluid motion helpers (60-120fps Fluent easing curves, cancellation-safe transitions,
/// Win32 HwndHost airspace-compatible layout animations).
/// </summary>
public static class UiMotion
{
    private static readonly QuinticEase FluentOut = CreateFrozen(new QuinticEase { EasingMode = EasingMode.EaseOut });
    private static readonly CubicEase SnappyOut = CreateFrozen(new CubicEase { EasingMode = EasingMode.EaseOut });
    private static readonly BackEase SubtlePop = CreateFrozen(new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.22 });

    private static T CreateFrozen<T>(T freezable) where T : Freezable
    {
        if (freezable.CanFreeze) freezable.Freeze();
        return freezable;
    }

    private static readonly DependencyProperty MotionGenerationProperty = DependencyProperty.RegisterAttached(
        "MotionGeneration",
        typeof(int),
        typeof(UiMotion),
        new PropertyMetadata(0));

    private static int NextGeneration(DependencyObject obj)
    {
        int next = (int)obj.GetValue(MotionGenerationProperty) + 1;
        obj.SetValue(MotionGenerationProperty, next);
        return next;
    }

    private static int CurrentGeneration(DependencyObject obj) => (int)obj.GetValue(MotionGenerationProperty);

    // =========================================================================
    //  1. POPUP FLUID ENTRANCE (Opacity + TranslateY + Subtle Scale)
    // =========================================================================

    public static readonly DependencyProperty EnablePopupEntranceProperty = DependencyProperty.RegisterAttached(
        "EnablePopupEntrance",
        typeof(bool),
        typeof(UiMotion),
        new PropertyMetadata(false, OnEnablePopupEntranceChanged));

    public static bool GetEnablePopupEntrance(DependencyObject obj) => (bool)obj.GetValue(EnablePopupEntranceProperty);
    public static void SetEnablePopupEntrance(DependencyObject obj, bool value) => obj.SetValue(EnablePopupEntranceProperty, value);

    private static void OnEnablePopupEntranceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Popup popup) return;
        popup.Opened -= OnPopupOpened;
        if (e.NewValue is true)
        {
            popup.PopupAnimation = PopupAnimation.None;
            popup.Opened += OnPopupOpened;
        }
    }

    private static void OnPopupOpened(object? sender, EventArgs e)
    {
        if (sender is not Popup popup || popup.Child is not FrameworkElement child) return;

        var (scale, translate) = EnsureTransformGroup(child, new Point(0.5, 0.0));
        var dur = TimeSpan.FromMilliseconds(170);

        child.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.0, 1.0, dur) { EasingFunction = FluentOut });
        translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-7.0, 0.0, dur) { EasingFunction = FluentOut });
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.97, 1.0, dur) { EasingFunction = FluentOut });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.97, 1.0, dur) { EasingFunction = FluentOut });
    }

    // =========================================================================
    //  2. SIDEBAR SMOOTH SLIDE & WIDTH COLLAPSE (HwndHost Airspace Safe)
    // =========================================================================

    public static void AnimateSidebarVisibility(FrameworkElement sidebar, bool show, double expandedWidth = 206.0)
    {
        int gen = NextGeneration(sidebar);
        var dur = TimeSpan.FromMilliseconds(show ? 215 : 185);

        if (show)
        {
            double startW = sidebar.Visibility == Visibility.Visible
                ? (double.IsNaN(sidebar.Width) ? sidebar.ActualWidth : sidebar.Width)
                : 0.0;
            sidebar.Visibility = Visibility.Visible;
            sidebar.BeginAnimation(FrameworkElement.WidthProperty,
                new DoubleAnimation(startW, expandedWidth, dur) { EasingFunction = FluentOut });
            sidebar.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(sidebar.Opacity < 0.05 ? 0.0 : sidebar.Opacity, 1.0, dur) { EasingFunction = FluentOut });
        }
        else
        {
            if (sidebar.Visibility != Visibility.Visible) return;
            double startW = double.IsNaN(sidebar.Width) ? sidebar.ActualWidth : sidebar.Width;
            var widthAnim = new DoubleAnimation(startW, 0.0, dur) { EasingFunction = FluentOut };
            widthAnim.Completed += (_, _) =>
            {
                if (CurrentGeneration(sidebar) == gen)
                {
                    sidebar.Visibility = Visibility.Collapsed;
                }
            };
            sidebar.BeginAnimation(FrameworkElement.WidthProperty, widthAnim);
            sidebar.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(sidebar.Opacity, 0.0, TimeSpan.FromMilliseconds(150)) { EasingFunction = SnappyOut });
        }
    }

    // =========================================================================
    //  3. TOP TOOLBAR <-> SELECTION BAR CROSS-FADE & SLIDE
    // =========================================================================

    public static void CrossFadeToolbar(FrameworkElement incoming, FrameworkElement outgoing, bool slideFromTop)
    {
        int inGen = NextGeneration(incoming);
        int outGen = NextGeneration(outgoing);

        var (_, inTranslate) = EnsureTransformGroup(incoming, new Point(0.5, 0.5));
        incoming.Visibility = Visibility.Visible;

        var inDur = TimeSpan.FromMilliseconds(170);
        incoming.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0.0, 1.0, inDur) { EasingFunction = FluentOut });
        inTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(slideFromTop ? -6.0 : 6.0, 0.0, inDur) { EasingFunction = FluentOut });

        if (outgoing.Visibility == Visibility.Visible)
        {
            var outAnim = new DoubleAnimation(outgoing.Opacity, 0.0, TimeSpan.FromMilliseconds(115))
            {
                EasingFunction = SnappyOut
            };
            outAnim.Completed += (_, _) =>
            {
                if (CurrentGeneration(outgoing) == outGen && CurrentGeneration(incoming) == inGen)
                {
                    outgoing.Visibility = Visibility.Collapsed;
                }
            };
            outgoing.BeginAnimation(UIElement.OpacityProperty, outAnim);
        }
    }

    // =========================================================================
    //  4. COLLAPSIBLE INLINE BAR (e.g. Paper Background Color Strip)
    // =========================================================================

    public static void AnimateCollapsiblePanel(FrameworkElement panel, bool show)
    {
        int gen = NextGeneration(panel);
        var (scale, translate) = EnsureTransformGroup(panel, new Point(0.5, 0.0));

        if (show)
        {
            panel.Visibility = Visibility.Visible;
            var dur = TimeSpan.FromMilliseconds(160);
            panel.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.0, 1.0, dur) { EasingFunction = FluentOut });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.88, 1.0, dur) { EasingFunction = FluentOut });
            translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-4.0, 0.0, dur) { EasingFunction = FluentOut });
        }
        else
        {
            if (panel.Visibility != Visibility.Visible) return;
            var dur = TimeSpan.FromMilliseconds(125);
            var fadeOut = new DoubleAnimation(panel.Opacity, 0.0, dur) { EasingFunction = SnappyOut };
            fadeOut.Completed += (_, _) =>
            {
                if (CurrentGeneration(panel) == gen)
                {
                    panel.Visibility = Visibility.Collapsed;
                }
            };
            panel.BeginAnimation(UIElement.OpacityProperty, fadeOut);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 0.90, dur) { EasingFunction = SnappyOut });
        }
    }

    // =========================================================================
    //  5. SCREEN / ELEMENT ENTRANCE, POP CONFIRM & CARD HOVER
    // =========================================================================

    public static void AnimateScreenEntrance(FrameworkElement screen)
    {
        var (scale, _) = EnsureTransformGroup(screen, new Point(0.5, 0.5));
        var dur = TimeSpan.FromMilliseconds(185);
        screen.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.0, 1.0, dur) { EasingFunction = FluentOut });
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.986, 1.0, dur) { EasingFunction = FluentOut });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.986, 1.0, dur) { EasingFunction = FluentOut });
    }

    public static void FadeInElement(UIElement target, int durationMs = 180)
    {
        target.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = FluentOut });
    }

    public static void AnimatePopConfirm(FrameworkElement target, double fromScale = 0.80, int durationMs = 190)
    {
        var (scale, _) = EnsureTransformGroup(target, new Point(0.5, 0.5));
        var anim = new DoubleAnimation(fromScale, 1.0, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = SubtlePop
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    public static void AttachCardHoverMotion(FrameworkElement card, DropShadowEffect shadow)
    {
        var (scale, translate) = EnsureTransformGroup(card, new Point(0.5, 0.5));

        card.MouseEnter += (_, _) =>
        {
            var dur = TimeSpan.FromMilliseconds(160);
            translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-3.0, dur) { EasingFunction = FluentOut });
            shadow.BeginAnimation(DropShadowEffect.BlurRadiusProperty, new DoubleAnimation(18.0, dur) { EasingFunction = FluentOut });
            shadow.BeginAnimation(DropShadowEffect.ShadowDepthProperty, new DoubleAnimation(4.0, dur) { EasingFunction = FluentOut });
            shadow.BeginAnimation(DropShadowEffect.OpacityProperty, new DoubleAnimation(0.14, dur) { EasingFunction = FluentOut });
        };

        card.MouseLeave += (_, _) =>
        {
            var dur = TimeSpan.FromMilliseconds(180);
            translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0.0, dur) { EasingFunction = FluentOut });
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, dur) { EasingFunction = SnappyOut });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, dur) { EasingFunction = SnappyOut });
            shadow.BeginAnimation(DropShadowEffect.BlurRadiusProperty, new DoubleAnimation(8.0, dur) { EasingFunction = FluentOut });
            shadow.BeginAnimation(DropShadowEffect.ShadowDepthProperty, new DoubleAnimation(1.5, dur) { EasingFunction = FluentOut });
            shadow.BeginAnimation(DropShadowEffect.OpacityProperty, new DoubleAnimation(0.06, dur) { EasingFunction = FluentOut });
        };

        card.PreviewMouseLeftButtonDown += (_, _) =>
        {
            var dur = TimeSpan.FromMilliseconds(65);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.982, dur) { EasingFunction = SnappyOut });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.982, dur) { EasingFunction = SnappyOut });
        };

        card.PreviewMouseLeftButtonUp += (_, _) =>
        {
            var dur = TimeSpan.FromMilliseconds(140);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, dur) { EasingFunction = SnappyOut });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, dur) { EasingFunction = SnappyOut });
        };
    }

    public static void AnimateBorderBackground(Border border, Color toColor, int durationMs = 140)
    {
        if (border.Background is not SolidColorBrush brush || brush.IsFrozen)
        {
            Color start = border.Background is SolidColorBrush prev ? prev.Color : Colors.Transparent;
            brush = new SolidColorBrush(start);
            border.Background = brush;
        }
        brush.BeginAnimation(SolidColorBrush.ColorProperty,
            new ColorAnimation(toColor, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = SnappyOut });
    }

    public static (ScaleTransform Scale, TranslateTransform Translate) EnsureTransformGroup(
        FrameworkElement element,
        Point origin)
    {
        element.RenderTransformOrigin = origin;
        if (element.RenderTransform is TransformGroup tg &&
            tg.Children.Count >= 2 &&
            tg.Children[0] is ScaleTransform existingScale &&
            tg.Children[1] is TranslateTransform existingTranslate &&
            !tg.IsFrozen)
        {
            return (existingScale, existingTranslate);
        }

        var scale = new ScaleTransform(1.0, 1.0);
        var translate = new TranslateTransform(0.0, 0.0);
        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(translate);
        element.RenderTransform = group;
        return (scale, translate);
    }
}
