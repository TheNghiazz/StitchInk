using InkFlow.Core.Models;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace InkFlow.App.Controls.Flyouts;

public sealed partial class PaperEngineFlyout : UserControl
{
    private static readonly (PaperPattern Pattern, string Code, string Title)[] PatternItems =
    [
        (PaperPattern.Blank, "01", "Blank"),
        (PaperPattern.Ruled, "02", "Ruled"),
        (PaperPattern.NarrowRuled, "03", "Narrow"),
        (PaperPattern.MathGrid, "04", "Math Grid"),
        (PaperPattern.DotMatrix, "05", "Dot Matrix"),
        (PaperPattern.Isometric, "06", "Isometric"),
        (PaperPattern.StaffMusic, "07", "Staff Music"),
        (PaperPattern.Cornell, "08", "Cornell"),
        (PaperPattern.Planner, "09", "Planner")
    ];

    private PaperConfig _config = new();
    private bool _isInitialized;
    private bool _suppressEvents;
    private readonly List<Button> _patternButtons = new();
    private readonly SolidColorBrush _transparentBrush = new(Colors.Transparent);

    public event Action<PaperConfig>? PaperConfigChanged;
    public event Action? ImportCustomRequested;

    public PaperEngineFlyout()
    {
        InitializeComponent();
        _isInitialized = true;
        BuildPatternGrid();
        SyncUi();
    }

    public void LoadConfig(PaperConfig config)
    {
        _suppressEvents = true;
        _config = config;
        SyncUi();
        _suppressEvents = false;
    }

    private void BuildPatternGrid()
    {
        for (int r = 0; r < 3; r++) PatternsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int c = 0; c < 3; c++) PatternsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        for (int i = 0; i < PatternItems.Length; i++)
        {
            var item = PatternItems[i];
            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Height = 46,
                Padding = new Thickness(6, 4, 6, 4),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1.5),
                Tag = item.Pattern,
                Content = new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock { Text = item.Code, FontSize = 9, Opacity = 0.65 },
                        new TextBlock { Text = item.Title, FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold }
                    }
                }
            };
            btn.Click += OnPatternClick;
            Grid.SetRow(btn, i / 3);
            Grid.SetColumn(btn, i % 3);
            PatternsGrid.Children.Add(btn);
            _patternButtons.Add(btn);
        }
    }

    private void SyncUi()
    {
        bool prev = _suppressEvents;
        _suppressEvents = true;
        try
        {
            var activeBg = (Brush)Application.Current.Resources["SurfaceElevated1Brush"];
            var activeBorder = (Brush)Application.Current.Resources["AccentPrimaryBrush"];
            var activeSoft = (Brush)Application.Current.Resources["AccentSoftFillBrush"];
            var subtleBg = (Brush)Application.Current.Resources["SurfaceSubtleBrush"];
            var subtleBorder = (Brush)Application.Current.Resources["HairlineBorderBrush"];

            PortraitBtn.Background = !_config.IsLandscape ? activeBg : _transparentBrush;
            LandscapeBtn.Background = _config.IsLandscape ? activeBg : _transparentBrush;

            for (int i = 0; i < StandardCombo.Items.Count; i++)
            {
                if (StandardCombo.Items[i] is ComboBoxItem cbi && cbi.Tag as string == _config.Standard.ToString())
                {
                    StandardCombo.SelectedIndex = i;
                    break;
                }
            }

            SpacingSlider.Value = Math.Clamp(_config.LineSpacingMm, SpacingSlider.Minimum, SpacingSlider.Maximum);
            SpacingValueText.Text = $"{_config.LineSpacingMm:0.0} mm";
            ContrastSlider.Value = Math.Clamp(Math.Round(_config.LineOpacity * 100), ContrastSlider.Minimum, ContrastSlider.Maximum);
            ContrastValueText.Text = $"{Math.Round(_config.LineOpacity * 100)}%";
            ShadeLabelText.Text = _config.IsBlackPaper ? "Black Paper OKLCH" : $"Archival {_config.BackgroundHex}";

            var shadeButtons = new[] { ShadeArchivalBtn, ShadeWhiteBtn, ShadeCreamBtn, ShadeGrayBtn, ShadeBlackBtn };
            foreach (var sb in shadeButtons)
            {
                var parts = (sb.Tag as string)?.Split('|');
                bool selected = parts is { Length: >= 2 } &&
                                string.Equals(parts[0], _config.BackgroundHex, StringComparison.OrdinalIgnoreCase);
                sb.BorderBrush = selected ? activeBorder : subtleBorder;
            }

            foreach (var pb in _patternButtons)
            {
                bool selected = pb.Tag is PaperPattern pat && pat == _config.Pattern;
                pb.Background = selected ? activeSoft : subtleBg;
                pb.BorderBrush = selected ? activeBorder : _transparentBrush;
            }
        }
        finally
        {
            _suppressEvents = prev;
        }
    }

    private void Emit()
    {
        SyncUi();
        if (!_suppressEvents) PaperConfigChanged?.Invoke(_config);
    }

    private void OnOrientationClick(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _suppressEvents) return;
        if (sender is Button b && b.Tag is string tag)
        {
            _config = _config with { IsLandscape = tag == "Landscape" };
            Emit();
        }
    }

    private void OnStandardChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _suppressEvents) return;
        if (StandardCombo.SelectedItem is ComboBoxItem item &&
            item.Tag is string tag &&
            Enum.TryParse<PaperStandard>(tag, out var std))
        {
            _config = _config with { Standard = std };
            Emit();
        }
    }

    private void OnShadeClick(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _suppressEvents) return;
        if (sender is Button b && b.Tag is string tag)
        {
            var parts = tag.Split('|');
            if (parts.Length >= 3)
            {
                bool isBlack = parts[1] == "true";
                _config = _config with { BackgroundHex = parts[0], IsBlackPaper = isBlack };
                ShadeLabelText.Text = parts[2];
                Emit();
            }
        }
    }

    private void OnProceduralSliderChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_isInitialized || _suppressEvents) return;
        _config = _config with
        {
            LineSpacingMm = (float)SpacingSlider.Value,
            LineOpacity = (float)(ContrastSlider.Value / 100.0)
        };
        Emit();
    }

    private void OnPatternClick(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _suppressEvents) return;
        if (sender is Button b && b.Tag is PaperPattern pat)
        {
            _config = _config with { Pattern = pat };
            Emit();
        }
    }

    private void OnResetClick(object sender, RoutedEventArgs e)
    {
        _config = new PaperConfig();
        Emit();
    }

    private void OnImportCustomClick(object sender, RoutedEventArgs e) => ImportCustomRequested?.Invoke();
}
