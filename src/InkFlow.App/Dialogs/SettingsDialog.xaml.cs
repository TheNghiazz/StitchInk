using InkFlow.Storage.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace InkFlow.App.Dialogs;

public enum SettingsQuickAction
{
    None,
    OpenPaperSetup,
    OpenExport,
    SaveNow
}

public sealed partial class SettingsDialog : ContentDialog
{
    public SettingsQuickAction RequestedAction { get; private set; } = SettingsQuickAction.None;

    public bool AutoSaveEnabled => AutoSaveToggle.IsOn;
    public bool IsDarkMode => DarkModeToggle.IsOn;
    public bool TouchInkingEnabled => TouchInkingToggle.IsOn;

    public SettingsDialog(AppSettings currentSettings, bool touchInkingEnabled, string workspacePath)
    {
        InitializeComponent();
        AutoSaveToggle.IsOn = currentSettings.AutoSaveEnabled;
        DarkModeToggle.IsOn = currentSettings.IsDarkMode;
        TouchInkingToggle.IsOn = touchInkingEnabled;
        WorkspacePathText.Text = $"Workspace: {workspacePath}";
    }

    private void OnOpenPaperSetupClick(object sender, RoutedEventArgs e)
    {
        RequestedAction = SettingsQuickAction.OpenPaperSetup;
        Hide();
    }

    private void OnOpenExportClick(object sender, RoutedEventArgs e)
    {
        RequestedAction = SettingsQuickAction.OpenExport;
        Hide();
    }

    private void OnSaveNowClick(object sender, RoutedEventArgs e)
    {
        RequestedAction = SettingsQuickAction.SaveNow;
        Hide();
    }
}
