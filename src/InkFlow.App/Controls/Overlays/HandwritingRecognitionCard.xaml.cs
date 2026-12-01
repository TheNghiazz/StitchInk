using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace InkFlow.App.Controls.Overlays;

public sealed partial class HandwritingRecognitionCard : UserControl
{
    public event Action<string>? ReplaceWithTextRequested;
    public event Action? CloseRequested;

    public HandwritingRecognitionCard() => InitializeComponent();

    public void ShowResult(string text, int strokeCount, double confidencePercent = 96.4)
    {
        RecognizedTextBox.Text = text;
        int words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        ConfidenceMetaText.Text = $"{confidencePercent:0.0}% confidence • {words} words ({strokeCount} strokes)";
    }

    private void OnIgnoreCasingClick(object sender, RoutedEventArgs e)
    {
        if (IgnoreCasingBtn.IsChecked == true && !string.IsNullOrEmpty(RecognizedTextBox.Text))
            RecognizedTextBox.Text = RecognizedTextBox.Text.ToLowerInvariant();
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        var pkg = new DataPackage();
        pkg.SetText(RecognizedTextBox.Text ?? string.Empty);
        Clipboard.SetContent(pkg);
    }

    private void OnReplaceClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(RecognizedTextBox.Text))
            ReplaceWithTextRequested?.Invoke(RecognizedTextBox.Text.Trim());
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
