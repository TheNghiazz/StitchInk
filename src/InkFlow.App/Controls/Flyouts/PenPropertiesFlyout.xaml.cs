using InkFlow.Core.Models;
using InkFlow.Rendering.Win2D.Brushes;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace InkFlow.App.Controls.Flyouts;

public sealed partial class PenPropertiesFlyout : UserControl
{
    // 29 curated studio colors matching the 5x6 reference palette (+ 30th rainbow custom picker button)
    private static readonly string[] PaletteSwatches =
    [
        "#000000", "#FFFFFF", "#D1D5DB", "#9CA3AF", "#737373", "#525252",
        "#A2195B", "#FF0000", "#FF4D00", "#FFA000", "#FFC800", "#FFF000",
        "#A3E600", "#1FE000", "#007A4D", "#00A3C4", "#0055E5", "#4300B0",
        "#6D00C8", "#5B008A", "#F7D9C4", "#B68F6B", "#8B5427", "#5A3825",
        "#FF80F6", "#FFC785", "#FFF500", "#2FFF5A", "#26F0FF"
    ];

    private PenProfile _profile = new("Bút mực", PenKind.Fountain, "#000000", 1.0f, true, false, 1.0f);
    private bool _isInitialized;
    private bool _suppressEvents;
    private readonly List<Button> _swatchButtons = new();

    public event Action<PenProfile>? ProfileChanged;

    public PenPropertiesFlyout()
    {
        InitializeComponent();
        _isInitialized = true;
        BuildSwatches();
        SyncUiFromProfile();
    }

    public void LoadProfile(PenProfile profile)
    {
        _suppressEvents = true;
        _profile = profile;
        CustomColorPanel.Visibility = Visibility.Collapsed;
        SyncUiFromProfile();
        _suppressEvents = false;
    }

    private void BuildSwatches()
    {
        for (int r = 0; r < 5; r++) SwatchGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int c = 0; c < 6; c++) SwatchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        for (int i = 0; i < PaletteSwatches.Length; i++)
        {
            var hex = PaletteSwatches[i];
            var rgba = RgbaColor.FromHex(hex);
            var btn = new Button
            {
                Width = 34,
                Height = 34,
                Padding = new Thickness(2),
                CornerRadius = new CornerRadius(999),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(2),
                BorderBrush = new SolidColorBrush(Colors.Transparent),
                Tag = hex,
                HorizontalAlignment = HorizontalAlignment.Center,
                Content = new Border
                {
                    Width = 26,
                    Height = 26,
                    CornerRadius = new CornerRadius(999),
                    BorderBrush = string.Equals(hex, "#FFFFFF", StringComparison.OrdinalIgnoreCase)
                        ? new SolidColorBrush(Color.FromArgb(90, 100, 116, 139))
                        : new SolidColorBrush(Colors.Transparent),
                    BorderThickness = new Thickness(1),
                    Background = new SolidColorBrush(Color.FromArgb(255, rgba.R, rgba.G, rgba.B))
                }
            };
            btn.Click += OnSwatchClick;
            Grid.SetRow(btn, i / 6);
            Grid.SetColumn(btn, i % 6);
            SwatchGrid.Children.Add(btn);
            _swatchButtons.Add(btn);
        }

        // 30th slot: Rainbow custom color button
        var rainbowBrush = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0, 0.5),
            EndPoint = new Windows.Foundation.Point(1, 0.5),
            GradientStops =
            {
                new GradientStop { Color = Color.FromArgb(255, 255, 210, 0), Offset = 0.0 },
                new GradientStop { Color = Color.FromArgb(255, 255, 45, 0), Offset = 0.35 },
                new GradientStop { Color = Color.FromArgb(255, 0, 175, 40), Offset = 0.68 },
                new GradientStop { Color = Color.FromArgb(255, 65, 20, 230), Offset = 1.0 }
            }
        };

        var customBtn = new Button
        {
            Width = 34,
            Height = 34,
            Padding = new Thickness(2),
            CornerRadius = new CornerRadius(999),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(1.5),
            BorderBrush = new SolidColorBrush(Colors.Transparent),
            HorizontalAlignment = HorizontalAlignment.Center,
            Content = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(999),
                Background = rainbowBrush
            }
        };
        ToolTipService.SetToolTip(customBtn, "Chọn màu tùy chỉnh");
        customBtn.Click += OnOpenCustomColorClick;
        Grid.SetRow(customBtn, 4);
        Grid.SetColumn(customBtn, 5);
        SwatchGrid.Children.Add(customBtn);
    }

    private void SyncUiFromProfile()
    {
        bool prev = _suppressEvents;
        _suppressEvents = true;
        try
        {
            WidthSlider.Value = Math.Clamp(_profile.WidthMm, WidthSlider.Minimum, WidthSlider.Maximum);
            WidthReadoutText.Text = $"{_profile.WidthMm:0.0} mm";

            int opacityPct = (int)Math.Round(Math.Clamp(_profile.Opacity, 0.15f, 1.0f) * 100);
            OpacitySlider.Value = Math.Clamp(opacityPct, OpacitySlider.Minimum, OpacitySlider.Maximum);
            OpacityReadoutText.Text = $"{opacityPct}%";

            ActivePenNameText.Text = GetVietnamesePenName(_profile.Kind);

            var activeBg = new SolidColorBrush(Color.FromArgb(255, 11, 92, 173));
            var activeFg = new SolidColorBrush(Colors.White);
            bool dark = ActualTheme == ElementTheme.Dark;
            var normalFg = new SolidColorBrush(dark
                ? Color.FromArgb(255, 241, 245, 249)
                : Color.FromArgb(255, 24, 34, 48));

            var nibItems = new (Button Btn, Microsoft.UI.Xaml.Shapes.Path Icon)[]
            {
                (NibBallpointBtn, NibBallpointIcon),
                (NibPencilBtn, NibPencilIcon),
                (NibFountainBtn, NibFountainIcon),
                (NibCalligraphyBtn, NibCalligraphyIcon),
                (NibHighlighterRoundBtn, NibHighlighterRoundIcon),
                (NibHighlighterBtn, NibHighlighterIcon)
            };
            foreach (var (b, icon) in nibItems)
            {
                bool match = b.Tag is string tag && tag == _profile.Kind.ToString();
                b.Background = match ? activeBg : new SolidColorBrush(Colors.Transparent);
                b.Foreground = match ? activeFg : normalFg;
                icon.Stroke = match ? activeFg : normalFg;
            }

            var ringBrush = normalFg;
            foreach (var sb in _swatchButtons)
            {
                bool selected = string.Equals(sb.Tag as string, _profile.ColorHex, StringComparison.OrdinalIgnoreCase);
                sb.BorderBrush = selected ? ringBrush : new SolidColorBrush(Colors.Transparent);
            }

            LivePreviewCanvas.Invalidate();
        }
        finally
        {
            _suppressEvents = prev;
        }
    }

    private void EmitProfileChange()
    {
        SyncUiFromProfile();
        if (!_suppressEvents) ProfileChanged?.Invoke(_profile);
    }

    private void OnNibClick(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _suppressEvents) return;
        if (sender is Button b && b.Tag is string tag && Enum.TryParse<PenKind>(tag, out var kind))
        {
            bool isTargetHighlighter = kind is PenKind.HighlighterChisel or PenKind.HighlighterRound;
            bool wasHighlighter = _profile.Kind is PenKind.HighlighterChisel or PenKind.HighlighterRound;
            float nextWidth = isTargetHighlighter
                ? Math.Max(4.5f, _profile.WidthMm)
                : (wasHighlighter ? Math.Min(2.0f, _profile.WidthMm) : _profile.WidthMm);
            float nextOpacity = isTargetHighlighter
                ? Math.Min(0.65f, _profile.Opacity)
                : (wasHighlighter ? 1.0f : _profile.Opacity);

            _profile = _profile with
            {
                Kind = kind,
                Name = GetVietnamesePenName(kind),
                WidthMm = nextWidth,
                Opacity = nextOpacity
            };
            EmitProfileChange();
        }
    }

    private void OnSwatchClick(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _suppressEvents) return;
        if (sender is Button b && b.Tag is string hex)
        {
            _profile = _profile with { ColorHex = hex };
            CustomColorPanel.Visibility = Visibility.Collapsed;
            EmitProfileChange();
        }
    }

    private void OnOpenCustomColorClick(object sender, RoutedEventArgs e)
    {
        bool show = CustomColorPanel.Visibility != Visibility.Visible;
        if (show)
        {
            _suppressEvents = true;
            var rgba = RgbaColor.FromHex(_profile.ColorHex);
            CustomColorPicker.Color = Color.FromArgb(255, rgba.R, rgba.G, rgba.B);
            _suppressEvents = false;
        }
        CustomColorPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnCustomColorChanged(ColorPicker sender, ColorChangedEventArgs args)
    {
        if (!_isInitialized || _suppressEvents) return;
        var c = args.NewColor;
        _profile = _profile with { ColorHex = $"#{c.R:X2}{c.G:X2}{c.B:X2}" };
        EmitProfileChange();
    }

    private void OnCloseCustomColorClick(object sender, RoutedEventArgs e)
    {
        CustomColorPanel.Visibility = Visibility.Collapsed;
    }

    private void OnWidthSliderChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_isInitialized || _suppressEvents) return;
        _profile = _profile with { WidthMm = (float)e.NewValue };
        EmitProfileChange();
    }

    private void OnOpacitySliderChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_isInitialized || _suppressEvents) return;
        _profile = _profile with { Opacity = (float)(e.NewValue / 100.0) };
        EmitProfileChange();
    }

    private void OnLivePreviewDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        bool dark = ActualTheme == ElementTheme.Dark;
        InkBrushRenderer.DrawLiveStrokePreview(args.DrawingSession, _profile, (float)sender.ActualWidth, (float)sender.ActualHeight, dark);
    }

    public static string GetVietnamesePenName(PenKind kind) => kind switch
    {
        PenKind.Ballpoint => "Bút bi",
        PenKind.Pencil => "Bút chì",
        PenKind.Fountain => "Bút mực",
        PenKind.Calligraphy => "Bút lông",
        PenKind.HighlighterRound => "Highlight tròn",
        PenKind.HighlighterChisel => "Highlight vát",
        _ => "Bút mực"
    };
}
