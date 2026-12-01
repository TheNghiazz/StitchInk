using InkFlow.Core.Models;
using InkFlow.Storage.Export;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace InkFlow.App.Dialogs;

public sealed partial class ExportDocumentDialog : ContentDialog
{
    private readonly IReadOnlyList<PageModel> _pages;
    private readonly int _currentPageIndex;
    private ExportFormat _selectedFormat = ExportFormat.VectorPdf;

    public ExportOptions SelectedOptions { get; private set; } = new();

    public ExportDocumentDialog(IReadOnlyList<PageModel> pages, int currentPageIndex)
    {
        InitializeComponent();
        _pages = pages;
        _currentPageIndex = currentPageIndex;
        RangeAllRadio.Content = $"All ({pages.Count})";
        RangeCurrentRadio.Content = $"Page {currentPageIndex + 1}";
        SyncFormatTabs();
        UpdateEstimate();
    }

    private void SyncFormatTabs()
    {
        var accentBg = (Brush)Application.Current.Resources["AccentPrimaryBrush"];
        var accentFg = (Brush)Application.Current.Resources["OnAccentPrimaryBrush"];
        var mutedFg = (Brush)Application.Current.Resources["TextSecondaryBrush"];

        var tabs = new[] { (TabPdfBtn, ExportFormat.VectorPdf, "Export PDF"), (TabPngBtn, ExportFormat.HighResPng, "Export PNG"), (TabBackupBtn, ExportFormat.InkNoteBackup, "Export Backup") };
        foreach (var (btn, fmt, cta) in tabs)
        {
            bool active = _selectedFormat == fmt;
            btn.Background = active ? accentBg : new SolidColorBrush(Colors.Transparent);
            btn.Foreground = active ? accentFg : mutedFg;
            if (active) PrimaryButtonText = cta;
        }
    }

    private void UpdateEstimate()
    {
        var opts = BuildOptions();
        long bytes = VectorPdfExporter.EstimateExportBytes(_pages, opts);
        string sizeStr = bytes >= 1_000_000 ? $"{bytes / 1_048_576.0:0.0} MB" : $"{Math.Max(1, bytes / 1024)} KB";
        int count = VectorPdfExporter.ResolvePageIndices(_pages.Count, opts).Count;
        EstimateSizeText.Text = $"Est. size: ~{sizeStr} ({_selectedFormat}) • {count} page(s)";
    }

    private ExportOptions BuildOptions() => new(
        Format: _selectedFormat,
        IncludePaperBackground: IncludeBgSwitch.IsOn,
        PreserveVectorText: PreserveVectorSwitch.IsOn,
        IncludeBookmarks: true,
        AdaptBlackPaperToLight: AdaptLightSwitch.IsOn,
        CustomPageRange: RangeCustomRadio.IsChecked == true ? CustomRangeBox.Text : null,
        SinglePageIndex: RangeCurrentRadio.IsChecked == true ? _currentPageIndex : null);

    private void OnFormatTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string tag && Enum.TryParse<ExportFormat>(tag, out var fmt))
        {
            _selectedFormat = fmt;
            SyncFormatTabs();
            UpdateEstimate();
        }
    }

    private void OnRangeChanged(object sender, RoutedEventArgs e)
    {
        if (CustomRangeBox is null) return;
        CustomRangeBox.Visibility = RangeCustomRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        UpdateEstimate();
    }

    private void OnCustomRangeChanged(object sender, TextChangedEventArgs e) => UpdateEstimate();

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        SelectedOptions = BuildOptions();
    }
}
