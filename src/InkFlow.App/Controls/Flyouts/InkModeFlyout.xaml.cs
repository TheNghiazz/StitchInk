using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace InkFlow.App.Controls.Flyouts;

public enum InkRecognitionMode
{
    Ink,
    InkToShape,
    InkToShapeAndLine
}

public sealed partial class InkModeFlyout : UserControl
{
    private InkRecognitionMode _mode = InkRecognitionMode.Ink;
    private bool _isInitialized;

    public event Action<InkRecognitionMode>? ModeSelected;

    public InkModeFlyout()
    {
        InitializeComponent();
        _isInitialized = true;
        SyncUi();
    }

    public void SetMode(InkRecognitionMode mode)
    {
        _mode = mode;
        SyncUi();
    }

    private void SyncUi()
    {
        var activeBg = new SolidColorBrush(Color.FromArgb(255, 11, 92, 173));
        var activeFg = new SolidColorBrush(Colors.White);
        bool dark = ActualTheme == ElementTheme.Dark;
        var normalFg = new SolidColorBrush(dark
            ? Color.FromArgb(255, 241, 245, 249)
            : Color.FromArgb(255, 24, 34, 48));

        var items = new (Button Btn, Microsoft.UI.Xaml.Shapes.Path Icon, InkRecognitionMode Mode)[]
        {
            (ModeInkBtn, ModeInkIcon, InkRecognitionMode.Ink),
            (ModeShapeBtn, ModeShapeIcon, InkRecognitionMode.InkToShape),
            (ModeShapeAndLineBtn, ModeShapeAndLineIcon, InkRecognitionMode.InkToShapeAndLine)
        };

        foreach (var (btn, icon, mode) in items)
        {
            bool selected = mode == _mode;
            btn.Background = selected ? activeBg : new SolidColorBrush(Colors.Transparent);
            btn.Foreground = selected ? activeFg : normalFg;
            icon.Stroke = selected ? activeFg : normalFg;
        }
    }

    private void OnModeClick(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        if (sender is Button b && b.Tag is string tag && Enum.TryParse<InkRecognitionMode>(tag, out var mode))
        {
            _mode = mode;
            SyncUi();
            ModeSelected?.Invoke(mode);
        }
    }
}
