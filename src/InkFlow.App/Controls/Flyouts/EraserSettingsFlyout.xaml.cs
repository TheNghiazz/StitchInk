using InkFlow.Core.Models;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace InkFlow.App.Controls.Flyouts;

public sealed record EraserSettings(
    EraserKind Kind = EraserKind.PrecisionSegment,
    float RadiusPx = 18f,
    bool HighlighterOnly = false,
    bool AutoReturnToPen = false);

public sealed partial class EraserSettingsFlyout : UserControl
{
    private EraserSettings _settings = new();
    private bool _isInitialized;
    private bool _suppressEvents;

    public event Action<EraserSettings>? SettingsChanged;
    public event Action? ClearPageRequested;
    public event Action? CloseRequested;

    public EraserSettingsFlyout()
    {
        InitializeComponent();
        _isInitialized = true;
        SyncUi();
    }

    public void LoadSettings(EraserSettings settings)
    {
        _suppressEvents = true;
        _settings = settings;
        SyncUi();
        _suppressEvents = false;
    }

    private void SyncUi()
    {
        bool prev = _suppressEvents;
        _suppressEvents = true;
        try
        {
            var activeFill = (Brush)Application.Current.Resources["AccentSoftFillBrush"];
            var activeBorder = (Brush)Application.Current.Resources["AccentPrimaryBrush"];
            var subtleFill = (Brush)Application.Current.Resources["SurfaceSubtleBrush"];
            var subtleBorder = (Brush)Application.Current.Resources["HairlineBorderBrush"];

            bool isPrecision = _settings.Kind == EraserKind.PrecisionSegment;
            PrecisionModeBtn.Background = isPrecision ? activeFill : new SolidColorBrush(Colors.Transparent);
            PrecisionModeBtn.BorderBrush = isPrecision ? activeBorder : subtleBorder;
            WholeStrokeModeBtn.Background = !isPrecision ? activeFill : new SolidColorBrush(Colors.Transparent);
            WholeStrokeModeBtn.BorderBrush = !isPrecision ? activeBorder : subtleBorder;

            var radiusButtons = new[] { (RadiusFineBtn, 6f), (RadiusBalancedBtn, 18f), (RadiusBroadBtn, 32f) };
            foreach (var (btn, r) in radiusButtons)
            {
                bool match = Math.Abs(_settings.RadiusPx - r) < 0.5f;
                btn.Background = match ? activeFill : subtleFill;
                btn.BorderBrush = match ? activeBorder : new SolidColorBrush(Colors.Transparent);
                btn.BorderThickness = new Thickness(match ? 1.5 : 0);
            }

            HighlighterOnlyToggle.IsOn = _settings.HighlighterOnly;
            AutoReturnToggle.IsOn = _settings.AutoReturnToPen;
        }
        finally
        {
            _suppressEvents = prev;
        }
    }

    private void Emit()
    {
        SyncUi();
        if (!_suppressEvents) SettingsChanged?.Invoke(_settings);
    }

    private void OnModeClick(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _suppressEvents) return;
        if (sender is Button b && b.Tag is string tag && Enum.TryParse<EraserKind>(tag, out var kind))
        {
            _settings = _settings with { Kind = kind };
            Emit();
        }
    }

    private void OnRadiusClick(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _suppressEvents) return;
        if (sender is Button b && b.Tag is string tag && float.TryParse(tag, out float r))
        {
            _settings = _settings with { RadiusPx = r };
            Emit();
        }
    }

    private void OnOptionToggled(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _suppressEvents) return;
        _settings = _settings with
        {
            HighlighterOnly = HighlighterOnlyToggle.IsOn,
            AutoReturnToPen = AutoReturnToggle.IsOn
        };
        Emit();
    }

    private void OnClearPageClick(object sender, RoutedEventArgs e) => ClearPageRequested?.Invoke();
    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
