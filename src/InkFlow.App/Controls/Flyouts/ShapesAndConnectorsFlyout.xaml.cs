using InkFlow.Core.Models;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace InkFlow.App.Controls.Flyouts;

public sealed record ShapeToolOptions(ShapeKind Kind = ShapeKind.Rectangle, bool IsDashed = false, bool IsFilled = false);

public sealed partial class ShapesAndConnectorsFlyout : UserControl
{
    private static readonly (ShapeKind Kind, string Label)[] ShapeDefs =
    [
        (ShapeKind.Line, "Line"),
        (ShapeKind.LineDashed, "Dashed"),
        (ShapeKind.Arrow, "Arrow →"),
        (ShapeKind.ArrowDouble, "Double ↔"),
        (ShapeKind.Rectangle, "Rect □"),
        (ShapeKind.Circle, "Circle ○"),
        (ShapeKind.Ellipse, "Ellipse"),
        (ShapeKind.Triangle, "Tri △"),
        (ShapeKind.TriangleRight, "Right ⊿"),
        (ShapeKind.Polygon5, "Pent ⬠"),
        (ShapeKind.Polygon6, "Hex ⬡"),
        (ShapeKind.Star, "Star ☆")
    ];

    private ShapeToolOptions _options = new();
    private bool _isInitialized;
    private readonly List<Button> _buttons = new();

    public event Action<ShapeToolOptions>? ShapeOptionsChanged;
    public event Action? CloseRequested;

    public ShapesAndConnectorsFlyout()
    {
        InitializeComponent();
        _isInitialized = true;
        BuildGrid();
        SyncUi();
    }

    private void BuildGrid()
    {
        for (int r = 0; r < 4; r++) ShapesGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int c = 0; c < 3; c++) ShapesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        for (int i = 0; i < ShapeDefs.Length; i++)
        {
            var def = ShapeDefs[i];
            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Height = 36,
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1.5),
                Tag = def.Kind,
                Content = new TextBlock { Text = def.Label, FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold }
            };
            btn.Click += OnShapeClick;
            Grid.SetRow(btn, i / 3);
            Grid.SetColumn(btn, i % 3);
            ShapesGrid.Children.Add(btn);
            _buttons.Add(btn);
        }
    }

    private void SyncUi()
    {
        var activeSoft = (Brush)Application.Current.Resources["AccentSoftFillBrush"];
        var activeBorder = (Brush)Application.Current.Resources["AccentPrimaryBrush"];
        var subtleBg = (Brush)Application.Current.Resources["SurfaceSubtleBrush"];

        foreach (var b in _buttons)
        {
            bool match = b.Tag is ShapeKind k && k == _options.Kind;
            b.Background = match ? activeSoft : subtleBg;
            b.BorderBrush = match ? activeBorder : new SolidColorBrush(Colors.Transparent);
        }
    }

    private void OnShapeClick(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        if (sender is Button b && b.Tag is ShapeKind k)
        {
            _options = _options with { Kind = k };
            SyncUi();
            ShapeOptionsChanged?.Invoke(_options);
        }
    }

    private void OnOptionChanged(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        _options = _options with { IsDashed = DashedToggle.IsOn, IsFilled = FilledToggle.IsOn };
        ShapeOptionsChanged?.Invoke(_options);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
