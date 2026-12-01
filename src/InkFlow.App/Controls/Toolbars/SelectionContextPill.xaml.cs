using InkFlow.Core.Tools;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace InkFlow.App.Controls.Toolbars;

public sealed partial class SelectionContextPill : UserControl
{
    public event Action<string>? RecolorRequested;
    public event Action? ConvertToTextRequested;
    public event Action<AlignMode>? AlignRequested;
    public event Action? DuplicateRequested;
    public event Action? BringForwardRequested;
    public event Action? DeleteRequested;

    public SelectionContextPill() => InitializeComponent();

    private void OnRecolorBlue(object sender, RoutedEventArgs e) => RecolorRequested?.Invoke("#1E5AA8");
    private void OnRecolorRed(object sender, RoutedEventArgs e) => RecolorRequested?.Invoke("#DC2626");
    private void OnConvertToTextClick(object sender, RoutedEventArgs e) => ConvertToTextRequested?.Invoke();
    private void OnDuplicateClick(object sender, RoutedEventArgs e) => DuplicateRequested?.Invoke();
    private void OnBringForwardClick(object sender, RoutedEventArgs e) => BringForwardRequested?.Invoke();
    private void OnDeleteClick(object sender, RoutedEventArgs e) => DeleteRequested?.Invoke();

    private void OnAlignClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem item && item.Tag is string tag && Enum.TryParse<AlignMode>(tag, out var mode))
            AlignRequested?.Invoke(mode);
    }
}
