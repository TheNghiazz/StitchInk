using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using InkFlow.Core.Models;
using InkFlow.Storage.Bundle;
using InkFlow.Storage.Database;
using InkFlow.Storage.Export;
using InkFlow.Storage.Settings;
using Microsoft.Win32;
using StitchInk.V2.App.Controls;
using StitchInk.V2.App.Native;
using StitchInk.V2.App.Services;
using StitchInk.V2.App.Views;
using IOPath = System.IO.Path;

namespace StitchInk.V2.App;

public enum ThumbnailRefreshAction
{
    ClearPending,
    DeferHidden,
    DeferInteracting,
    Execute
}

public enum AutoSaveTickAction
{
    DeferInteracting,
    SaveNow
}

/// <summary>
/// Pure idle-deferral decisions for UI-thread thumbnail rasterization and auto-save.
/// </summary>
public static class IdleDeferralPolicy
{
    public const int ThumbnailIdleMs = 1400;
    public const int AutoSaveDeferSeconds = 2;

    public static ThumbnailRefreshAction EvaluateThumbnailRefresh(
        bool pagesPaneVisible,
        bool isInteracting,
        int pendingPageIndex,
        int pageCount,
        bool isEngineReady)
    {
        if (!pagesPaneVisible)
            return ThumbnailRefreshAction.DeferHidden;
        if (isInteracting)
            return ThumbnailRefreshAction.DeferInteracting;
        if (pendingPageIndex >= 0 && pendingPageIndex < pageCount && isEngineReady)
            return ThumbnailRefreshAction.Execute;
        return ThumbnailRefreshAction.ClearPending;
    }

    public static bool ShouldStartThumbnailTimerOnSchedule(bool pagesPaneVisible) => pagesPaneVisible;

    public static AutoSaveTickAction EvaluateAutoSaveTick(bool isInteracting)
        => isInteracting ? AutoSaveTickAction.DeferInteracting : AutoSaveTickAction.SaveNow;

    public static TimeSpan GetNormalAutoSaveInterval(int configuredSeconds)
        => TimeSpan.FromSeconds(Math.Clamp(configuredSeconds, 5, 300));
}

public partial class MainWindow : Window
{
    private static readonly string[] SwatchHexes =
    [
        // Row 1: Black -> White -> Grayscale (matches Scrble Ink Pen Color palette)
        "#000000", "#FFFFFF", "#D4D4D8", "#A1A1AA", "#71717A", "#52525B",
        // Row 2: Crimson -> Red -> Oranges -> Yellows
        "#9D174D", "#EE0000", "#F94E00", "#FFA200", "#FFD500", "#FFF200",
        // Row 3: Greens -> Teal -> Cyan -> Blue -> Indigo
        "#9EE600", "#1AD400", "#008045", "#00A6CE", "#0052EB", "#4800B8",
        // Row 4: Violets -> Peach -> Browns
        "#6B00C2", "#58007A", "#FAD2B8", "#BA8E68", "#7E471E", "#542F1E",
        // Row 5: Pastels / Neon highlighters (slot #30 is the rainbow custom picker button)
        "#FA88FF", "#FFC98A", "#FFFF24", "#3DFF58", "#2CF5FF"
    ];

    private sealed record ShapeGridDescriptor(bool IsText, ShapeKind Kind, bool Filled, string Label);
    private sealed record PaperPresetDescriptor(string Key, string Label, PaperPattern Pattern, float SpacingMm, bool BlueAccent);
    private sealed record SecondaryNoteChoice(Guid NoteId, string Title);
    private sealed record ShutdownPaneSnapshot(DocumentBundleStore Store, DocumentManifest Manifest, List<PageModel> DirtyPages);

    private static readonly SolidColorBrush ActivePaneFocusBrush = CreateFrozenBrush(0x0B, 0x5C, 0xAD);
    private static readonly SolidColorBrush InactivePaneFocusBrush = CreateFrozenBrush(0xE2, 0xE8, 0xF0);

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private readonly string _appDataRoot;
    private readonly AppSettingsStore _settingsStore;
    private AppSettings _appSettings;
    private string _workspaceRoot;
    private readonly SqliteCatalogDb _catalogDb;
    private readonly PdfBackgroundService _pdfService = new();
    private readonly AutoUpdateService _autoUpdater = new();
    private readonly DispatcherTimer _autoSaveTimer;
    private readonly DispatcherTimer _thumbRefreshTimer;
    private UpdateReleaseInfo? _pendingUpdate;
    private CancellationTokenSource? _updateCts;
    private bool _isDownloadingUpdate;

    private DocumentBundleStore? _store;
    private DocumentManifest? _manifest;
    private readonly List<PageModel> _pages = [];
    private readonly HashSet<int> _uploadedPdfPages = [];
    private readonly Dictionary<int, BitmapSource> _pageThumbPdfBg = [];
    private readonly List<(Border RowBorder, TextBlock NumText, Image ThumbImage)> _pageThumbRows = [];
    private readonly List<(Border TileBorder, PaperPresetDescriptor Preset)> _paperTiles = [];
    private int _pendingThumbPageIdx = -1;
    private bool _pagesPaneVisible = true;
    private readonly List<PenProfile> _penPresets;
    private readonly List<Button> _penPresetButtons = [];
    private readonly List<Button> _shapeGridButtons = [];

    private readonly DirtyPageTracker _dirtyPages = new();
    private readonly NoteTabManager _tabManager = new();
    private DocumentBundleStore? _secondaryStore;
    private DocumentManifest? _secondaryManifest;
    private readonly List<PageModel> _secondaryPages = [];
    private readonly HashSet<int> _secondaryUploadedPdfPages = [];
    private readonly DirtyPageTracker _secondaryDirtyPages = new();
    private int _secondaryCurrentPageIndex;
    private bool _secondaryHasUnsavedChanges;
    private bool _secondaryIsSaving;
    private Task? _secondaryActiveSaveTask;
    private CancellationTokenSource? _secondaryPdfLoadCts;
    private bool _suppressSecondaryPickerEvents;
    private bool _secondaryEngineNeedsReload;
    private bool _secondaryIsAppendingPage;
    private DateTime _lastSecondaryAutoAppendUtc = DateTime.MinValue;
    private bool _pendingTextForSecondary;
    private bool _primaryHasActiveSelection;
    private bool _secondaryHasActiveSelection;
    private bool _isTogglingSplit;
    private readonly SemaphoreSlim _tabSplitGate = new(1, 1);
    private long _splitTransitionVersion;
    private Task _deleteQueueTask = Task.CompletedTask;

    private int _activePresetIndex;
    private int _lastAnimatedPresetIndex = -1;
    private int _currentPageIndex;
    private bool _hasUnsavedChanges;
    private bool _isSaving;
    private bool _isSwitchingTab;
    private bool _isClosing;
    private bool _closeSaveCompleted;
    private Task? _activeSaveTask;
    private bool _isAppendingPage;
    private DateTime _lastAutoAppendUtc = DateTime.MinValue;
    private bool _suppressUiEvents;

    private V2ToolMode _activeTool = V2ToolMode.Pen;
    private bool _eraserWholeStroke = true; // Default: Stroke Eraser
    private bool _selectLasso = true;       // Default: Lasso
    private float _eraserRadiusPx = 14f;
    private bool _rulerVisible;
    private bool _isFullScreen;
    private WindowStyle _savedWindowStyle = WindowStyle.SingleBorderWindow;
    private WindowState _savedWindowState = WindowState.Normal;
    private ShapeKind _activeShapeKind = ShapeKind.Line;
    private bool _activeShapeFilled;
    private bool _penSliderOpacityMode;
    private Button? _rainbowCustomColorBtn;
    private TextInsertRequest? _pendingTextRequest;
    private CancellationTokenSource? _pdfLoadCts;
    private string? _selectionClipboardJson;
    private int _pasteCountSinceCopy;
    private List<RustInkStrokeDto> _recognizeSourceStrokes = [];
    private HwndSource? _mainHwndSource;
    private Popup? _lastClosedOnTargetPopup;
    private long _lastClosedOnTargetTick;
    private bool _suppressSettingsDismissForDialog;

    private bool HasAnyActiveSelection =>
        _primaryHasActiveSelection || _secondaryHasActiveSelection;

    private bool IsSecondaryPaneActive =>
        _tabManager.IsSplitEnabled
        && _tabManager.ActivePane == SplitPaneTarget.Secondary
        && SecondaryInkHost.IsEngineReady;

    private InkCanvasHost ActiveInkHost => IsSecondaryPaneActive ? SecondaryInkHost : InkHost;

    private InkCanvasHost SelectionInkHost =>
        _tabManager.IsSplitEnabled && _secondaryHasActiveSelection && SecondaryInkHost.IsEngineReady
            ? SecondaryInkHost
            : InkHost;

    private PenProfile ActivePen
    {
        get => _penPresets[_activePresetIndex];
        set => _penPresets[_activePresetIndex] = value with { PressureEnabled = true };
    }

    public MainWindow()
    {
        InitializeComponent();

        _penPresets =
        [
            new("Bút mực đen", PenKind.Fountain, "#111827", 0.9f, true, false, 1.0f),
            new("Bút bi đỏ", PenKind.Ballpoint, "#DC2626", 0.8f, true, false, 1.0f),
            new("Bút bi xanh", PenKind.Ballpoint, "#2563EB", 0.9f, true, false, 1.0f),
            new("HL Xanh lá", PenKind.HighlighterRound, "#22C55E", 6.0f, true, false, 0.42f),
            new("HL Đỏ", PenKind.HighlighterRound, "#EF4444", 6.0f, true, false, 0.42f),
            new("HL Vàng chanh", PenKind.HighlighterRound, "#84CC16", 6.0f, true, false, 0.42f),
            new("HL Xanh ngọc", PenKind.HighlighterRound, "#22D3EE", 6.0f, true, false, 0.42f),
            new("Bút chì", PenKind.Pencil, "#374151", 1.1f, true, false, 0.86f),
            new("Calligraphy xanh", PenKind.Calligraphy, "#0B5CAD", 1.6f, true, false, 1.0f)
        ];

        _appDataRoot = IOPath.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "StitchInkV2");
        Directory.CreateDirectory(_appDataRoot);
        _settingsStore = new AppSettingsStore(IOPath.Combine(_appDataRoot, "settings.json"));
        _appSettings = _settingsStore.Load();
        _workspaceRoot = ResolveWorkspaceRoot(_appSettings);
        Directory.CreateDirectory(_workspaceRoot);
        _catalogDb = new SqliteCatalogDb(IOPath.Combine(_appDataRoot, "catalog.db"));

        BuildColorSwatches();
        BuildPenPresetStrip();
        BuildShapesGrid();
        BuildPaperPresetTiles();
        BuildPaperBgColorSwatches();

        InkHost.SceneChanged += OnEngineSceneChanged;
        InkHost.ActivePageChanged += OnEngineActivePageChanged;
        InkHost.AutoAppendPageRequested += OnAutoAppendPageRequested;
        InkHost.TextInsertRequested += req => OnTextInsertRequestedForPane(req, forSecondary: false);
        InkHost.ZoomChanged += OnEngineZoomChanged;
        InkHost.SelectionChanged += OnEngineSelectionChanged;
        InkHost.EraseCompleted += OnEngineEraseCompleted;
        InkHost.AcceleratorKeyDown += HandleCanvasShortcutKey;

        SecondaryInkHost.SceneChanged += OnSecondaryEngineSceneChanged;
        SecondaryInkHost.ActivePageChanged += OnSecondaryEngineActivePageChanged;
        SecondaryInkHost.AutoAppendPageRequested += OnSecondaryAutoAppendPageRequested;
        SecondaryInkHost.TextInsertRequested += req => OnTextInsertRequestedForPane(req, forSecondary: true);
        SecondaryInkHost.SelectionChanged += OnSecondaryEngineSelectionChanged;
        SecondaryInkHost.EraseCompleted += OnEngineEraseCompleted;
        SecondaryInkHost.AcceleratorKeyDown += HandleCanvasShortcutKey;
        SecondaryInkHost.Loaded += OnSecondaryInkHostLoaded;

        PrimaryPaneBorder.PreviewMouseDown += (_, _) => SetActivePaneTarget(SplitPaneTarget.Primary);
        SecondaryPaneBorder.PreviewMouseDown += (_, _) => SetActivePaneTarget(SplitPaneTarget.Secondary);
        InkHost.GotKeyboardFocus += (_, _) => SetActivePaneTarget(SplitPaneTarget.Primary);
        SecondaryInkHost.GotKeyboardFocus += (_, _) => SetActivePaneTarget(SplitPaneTarget.Secondary);

        Loaded += OnWindowLoaded;
        Deactivated += OnWindowDismissPopups;
        LocationChanged += OnWindowDismissPopups;
        SizeChanged += OnWindowSizeDismissPopups;
        ComponentDispatcher.ThreadFilterMessage += OnThreadFilterMessage;

        BrowseScreen.Initialize(_catalogDb, _workspaceRoot, _pdfService);
        BrowseScreen.BackRequested += CloseBrowseScreen;
        BrowseScreen.OpenNoteRequested += async noteId =>
        {
            CloseBrowseScreen();
            await OpenNoteByIdAsync(noteId);
            FocusCanvasDelayed();
        };
        BrowseScreen.CreateNewNoteRequested += async (folderPath, title) =>
        {
            CloseBrowseScreen();
            await CreateNewNoteAsync(title, folderPath);
            FocusCanvasDelayed();
        };
        BrowseScreen.RenameNoteRequested += async (noteId, newTitle) =>
        {
            await RenameNoteByIdAsync(noteId, newTitle);
        };
        BrowseScreen.DeleteNoteRequested += DeleteNoteById;

        _autoSaveTimer = new DispatcherTimer
        {
            Interval = IdleDeferralPolicy.GetNormalAutoSaveInterval(_appSettings.AutoSaveIntervalSeconds)
        };
        _autoSaveTimer.Tick += async (_, _) =>
        {
            _autoSaveTimer.Stop();
            if (_isClosing) return;
            bool isInteracting = InkHost.IsInteracting
                || (_tabManager.IsSplitEnabled && SecondaryInkHost.IsInteracting);
            if (IdleDeferralPolicy.EvaluateAutoSaveTick(isInteracting) == AutoSaveTickAction.DeferInteracting)
            {
                _autoSaveTimer.Interval = TimeSpan.FromSeconds(IdleDeferralPolicy.AutoSaveDeferSeconds);
                _autoSaveTimer.Start();
                return;
            }

            _autoSaveTimer.Interval = IdleDeferralPolicy.GetNormalAutoSaveInterval(_appSettings.AutoSaveIntervalSeconds);
            await SaveCurrentNoteAsync();
            if (!_isClosing && _tabManager.IsSplitEnabled && _secondaryHasUnsavedChanges)
            {
                await SaveSecondaryNoteAsync();
            }
        };

        _thumbRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(IdleDeferralPolicy.ThumbnailIdleMs) };
        _thumbRefreshTimer.Tick += (_, _) =>
        {
            _thumbRefreshTimer.Stop();
            if (_isClosing) return;
            switch (IdleDeferralPolicy.EvaluateThumbnailRefresh(
                        _pagesPaneVisible,
                        InkHost.IsInteracting,
                        _pendingThumbPageIdx,
                        _pages.Count,
                        InkHost.IsEngineReady))
            {
                case ThumbnailRefreshAction.DeferHidden:
                    // Keep _pendingThumbPageIdx intact so showing the sidebar refreshes it lazily.
                    return;
                case ThumbnailRefreshAction.DeferInteracting:
                    _thumbRefreshTimer.Start();
                    return;
                case ThumbnailRefreshAction.Execute:
                {
                    int idx = _pendingThumbPageIdx;
                    string json = InkHost.ExportPageJson(idx);
                    InkEngineDtos.ApplyRustPayloadJsonToPage(_pages[idx], json);
                    UpdateSinglePageThumbnailVisual(idx);
                    _pendingThumbPageIdx = -1;
                    return;
                }
                default:
                    _pendingThumbPageIdx = -1;
                    return;
            }
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            _mainHwndSource = HwndSource.FromHwnd(hwnd);
            _mainHwndSource?.AddHook(OnMainWindowWndProc);
        }
        TryApplyWin11LightTitleBar();
    }

    private void TryApplyWin11LightTitleBar()
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            const int DwmwaCaptionColor = 35;
            const int DwmwaTextColor = 36;
            const int DwmwaBorderColor = 34;
            int whiteBgr = 0x00FFFFFF;   // #FFFFFF matching Top Toolbar
            int textBgr = 0x002A170F;    // #0F172A in COLORREF (0x00BBGGRR)
            int borderBgr = 0x00E8E2DC;  // Subtle neutral border
            _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref whiteBgr, sizeof(int));
            _ = DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref textBgr, sizeof(int));
            _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderBgr, sizeof(int));
        }
        catch
        {
            // Older Windows 10 builds ignore DWMWA_CAPTION_COLOR gracefully
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await RunWithTabSplitGateAsync(async () =>
            {
                var notes = _catalogDb.ListNotes();
                if (notes.Count > 0)
                {
                    await OpenNoteByIdCoreAsync(notes[0].Id);
                    if (!_isClosing)
                    {
                        foreach (var extra in notes.Skip(1).Take(3))
                        {
                            _tabManager.EnsureBackgroundTab(extra.Id, extra.Title);
                        }
                        RebuildNoteTabStrip();
                    }
                }
                else
                {
                    await CreateNewNoteCoreAsync("Ghi chú mới");
                }
            });
        }
        catch
        {
            if (_isClosing) return;
            await CreateNewNoteAsync("Ghi chú mới");
        }

        if (_isClosing) return;

        SyncUiFromState();
        SyncSettingsPopupUi();
        ApplyToolsToEngine();
        ApplyAppSettings(reloadPdfPages: false);
        RefreshUndoRedoButtons();
        FocusCanvasDelayed();
        _ = DelayedStartupUpdateCheckAsync();
    }

    private async Task DelayedStartupUpdateCheckAsync()
    {
        try
        {
            await Task.Delay(2500);
            if (_isClosing || !IsLoaded) return;
            await CheckForUpdatesAsync(silent: true);
        }
        catch
        {
            // Startup update check is best-effort and never interrupts writing
        }
    }

    private async void OnCheckUpdatesClick(object sender, RoutedEventArgs e)
    {
        SidebarPopup.IsOpen = false;
        await CheckForUpdatesAsync(silent: false);
    }

    private async Task CheckForUpdatesAsync(bool silent)
    {
        if (_isClosing || _isDownloadingUpdate) return;
        _updateCts?.Cancel();
        var cts = new CancellationTokenSource();
        _updateCts = cts;

        var result = await _autoUpdater.CheckForUpdatesAsync(cts.Token);
        if (_isClosing || cts.IsCancellationRequested || !IsLoaded) return;

        if (!result.Succeeded)
        {
            if (!silent)
            {
                MessageBox.Show(
                    this,
                    $"Không thể kiểm tra cập nhật lúc này (cần kết nối Internet).\n\n{result.ErrorMessage}",
                    "Kiểm tra cập nhật — StitchInk v2",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            return;
        }

        if (result.UpdateAvailable && result.LatestRelease is { } release)
        {
            _pendingUpdate = release;
            UpdateVersionBadge.Text = release.TagName;
            UpdateNotesText.Text = string.IsNullOrWhiteSpace(release.ReleaseNotes)
                ? $"Phiên bản mới {release.TagName} đã sẵn sàng tải về (hiện tại: v{AutoUpdateService.GetCurrentVersionString()})."
                : release.ReleaseNotes;
            UpdateProgressPanel.Visibility = Visibility.Collapsed;
            UpdateProgressFill.Width = 0;
            UpdateProgressPct.Text = "0%";
            BtnUpdateNow.IsEnabled = true;
            BtnUpdateNow.Content = "Cập nhật ngay";
            BtnUpdateLater.Content = "Để sau";
            UpdatePopup.IsOpen = true;
            return;
        }

        if (!silent)
        {
            MessageBox.Show(
                this,
                $"Bạn đang sử dụng phiên bản mới nhất của StitchInk v2 (v{AutoUpdateService.GetCurrentVersionString()}).",
                "Kiểm tra cập nhật — StitchInk v2",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            FocusCanvasDelayed();
        }
    }

    private void OnDismissUpdateClick(object sender, RoutedEventArgs e)
    {
        if (_isDownloadingUpdate)
        {
            _updateCts?.Cancel();
            _isDownloadingUpdate = false;
        }
        UpdatePopup.IsOpen = false;
        FocusCanvasDelayed();
    }

    private async void OnInstallUpdateNowClick(object sender, RoutedEventArgs e)
    {
        if (_isClosing || _pendingUpdate is null || _isDownloadingUpdate) return;
        _isDownloadingUpdate = true;
        BtnUpdateNow.IsEnabled = false;
        BtnUpdateNow.Content = "Đang tải...";
        BtnUpdateLater.Content = "Hủy";
        UpdateProgressPanel.Visibility = Visibility.Visible;
        UpdateProgressStatus.Text = $"Đang tải {_pendingUpdate.AssetName}...";

        _updateCts?.Cancel();
        var cts = new CancellationTokenSource();
        _updateCts = cts;

        try
        {
            var progress = new Progress<double>(pct =>
            {
                UpdateProgressPct.Text = $"{pct:0}%";
                UpdateProgressFill.Width = Math.Clamp(pct / 100.0 * 330.0, 0.0, 330.0);
            });

            string payloadDir = await _autoUpdater.DownloadAndStageUpdateAsync(_pendingUpdate, progress, cts.Token);
            if (_isClosing || cts.IsCancellationRequested) return;

            UpdateProgressStatus.Text = "Đang lưu ghi chú & cài đặt bản mới...";
            if (_pages.Count > 0)
                _dirtyPages.MarkAllDirty(_pages.Count);
            _hasUnsavedChanges = true;
            await SaveCurrentNoteAsync();
            if (_tabManager.IsSplitEnabled && _secondaryHasUnsavedChanges)
            {
                await SaveSecondaryNoteAsync();
            }
            if (_isClosing) return;

            AutoUpdateService.LaunchUpdaterAndRestart(payloadDir);
            Application.Current.Shutdown();
        }
        catch (OperationCanceledException)
        {
            if (_isClosing) return;
            UpdateProgressPanel.Visibility = Visibility.Collapsed;
            BtnUpdateNow.IsEnabled = true;
            BtnUpdateNow.Content = "Cập nhật ngay";
            BtnUpdateLater.Content = "Để sau";
        }
        catch (Exception ex)
        {
            if (_isClosing) return;
            MessageBox.Show(
                this,
                $"Tải hoặc xác minh bản cập nhật thất bại:\n{ex.Message}",
                "Lỗi cập nhật — StitchInk v2",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            UpdateProgressPanel.Visibility = Visibility.Collapsed;
            BtnUpdateNow.IsEnabled = true;
            BtnUpdateNow.Content = "Thử lại";
            BtnUpdateLater.Content = "Để sau";
        }
        finally
        {
            _isDownloadingUpdate = false;
        }
    }

    private Popup[] GetDismissiblePopups() =>
    [
        SidebarPopup,
        ActionsPopup,
        PageJumpPopup,
        PaperPopup,
        PenPopup,
        ShapesPopup,
        EraserPopup,
        SelectPopup,
        TextInputPopup,
        RecognizePopup,
        SettingsPopup,
        TabQuickOpenPopup
    ];

    private bool IsToggleButtonPopup(Popup popup) =>
        ReferenceEquals(popup, SidebarPopup)
        || ReferenceEquals(popup, PaperPopup)
        || ReferenceEquals(popup, PenPopup)
        || ReferenceEquals(popup, ShapesPopup)
        || ReferenceEquals(popup, EraserPopup)
        || ReferenceEquals(popup, SelectPopup)
        || ReferenceEquals(popup, RecognizePopup)
        || ReferenceEquals(popup, TabQuickOpenPopup);

    private bool HasOpenDismissiblePopup()
    {
        foreach (var popup in GetDismissiblePopups())
        {
            if (popup.IsOpen) return true;
        }
        return false;
    }

    private bool CloseDismissiblePopups(Popup? except = null)
    {
        bool closedAny = false;
        foreach (var popup in GetDismissiblePopups())
        {
            if (ReferenceEquals(popup, except)) continue;
            if (popup.IsOpen)
            {
                popup.IsOpen = false;
                closedAny = true;
            }
        }
        return closedAny;
    }

    private bool WasJustClosedOnTarget(Popup popup, long windowMs = 220) =>
        ReferenceEquals(_lastClosedOnTargetPopup, popup)
        && (Environment.TickCount64 - _lastClosedOnTargetTick) <= windowMs;

    private bool IsAnySettingsComboDropDownOpen() =>
        SettingsPageSizeCombo.IsDropDownOpen
        || SettingsSaveLocationCombo.IsDropDownOpen
        || SettingsInputModeCombo.IsDropDownOpen;

    private void OnWindowDismissPopups(object? sender, EventArgs e)
    {
        if (_isClosing || _suppressSettingsDismissForDialog) return;
        CloseDismissiblePopups();
    }

    private void OnWindowSizeDismissPopups(object sender, SizeChangedEventArgs e)
    {
        if (!_isClosing && IsLoaded && !_suppressSettingsDismissForDialog) CloseDismissiblePopups();
    }

    private void OnThreadFilterMessage(ref MSG msg, ref bool handled)
    {
        if (_isClosing || handled || !IsLoaded || _suppressSettingsDismissForDialog) return;

        if (_tabManager.IsSplitEnabled && IsCanvasActivationMessage(msg.message))
        {
            if (InkHost.IsEngineReady && msg.hwnd == InkHost.Handle)
            {
                SetActivePaneTarget(SplitPaneTarget.Primary);
            }
            else if (SecondaryInkHost.IsEngineReady && msg.hwnd == SecondaryInkHost.Handle)
            {
                SetActivePaneTarget(SplitPaneTarget.Secondary);
            }
        }

        if (!PopupDismissHelper.IsDismissMessage(msg.message, out bool lParamIsScreenCoords)) return;
        if (!HasOpenDismissiblePopup()) return;
        if (!PopupDismissHelper.TryGetMessageScreenPoint(in msg, lParamIsScreenCoords, out int screenX, out int screenY))
            return;

        bool isWheel = msg.message == PopupDismissHelper.WmMouseWheel;
        bool targetWasClosedPopup = false;

        foreach (var popup in GetDismissiblePopups())
        {
            if (!popup.IsOpen) continue;

            // Keep SettingsPopup open while the user interacts with one of its ComboBox dropdown lists
            if (ReferenceEquals(popup, SettingsPopup) && IsAnySettingsComboDropDownOpen())
                continue;

            bool insidePopup = PopupDismissHelper.IsScreenPointInsidePopup(popup, screenX, screenY);
            bool isTogglePopup = IsToggleButtonPopup(popup);
            bool insideToggleTarget = isTogglePopup
                && popup.PlacementTarget is FrameworkElement toggleTarget
                && PopupDismissHelper.IsScreenPointInsideElement(toggleTarget, screenX, screenY);

            if (!PopupDismissHelper.ShouldDismissPopup(
                    popup.IsOpen,
                    insidePopup,
                    isWheel,
                    isTogglePopup,
                    insideToggleTarget))
            {
                continue;
            }

            if (PopupDismissHelper.IsHwndOfPopup(popup, msg.hwnd))
            {
                targetWasClosedPopup = true;
            }
            popup.IsOpen = false;
        }

        if (targetWasClosedPopup)
        {
            handled = true;
        }
    }

    private IntPtr OnMainWindowWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == PopupDismissHelper.WmParentNotify
            && PopupDismissHelper.IsParentNotifyPointerOrMouseDown(wParam)
            && HasOpenDismissiblePopup())
        {
            CloseDismissiblePopups();
        }
        return IntPtr.Zero;
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        if (_isClosing || BrowseScreen.Visibility == Visibility.Visible) return;
        if (!NoteTitleBox.IsKeyboardFocusWithin && !HasOpenDismissiblePopup())
        {
            FocusCanvasDelayed();
        }
    }

    private void OnPopupClosed(object? sender, EventArgs e)
    {
        if (_isClosing) return;
        if (sender is Popup popup
            && IsToggleButtonPopup(popup)
            && popup.PlacementTarget is FrameworkElement target
            && PopupDismissHelper.TryGetCursorScreenPoint(out int cx, out int cy)
            && PopupDismissHelper.IsScreenPointInsideElement(target, cx, cy))
        {
            _lastClosedOnTargetPopup = popup;
            _lastClosedOnTargetTick = Environment.TickCount64;
        }
        FocusCanvasDelayed();
    }

    private static bool IsCanvasActivationMessage(int message) =>
        message is PopupDismissHelper.WmPointerDown
            or PopupDismissHelper.WmLButtonDown
            or PopupDismissHelper.WmRButtonDown
            or PopupDismissHelper.WmMButtonDown
            or PopupDismissHelper.WmMouseWheel;

    private void SetActivePaneTarget(SplitPaneTarget pane)
    {
        if (!_tabManager.IsSplitEnabled)
        {
            if (_tabManager.ActivePane != SplitPaneTarget.Primary)
            {
                _tabManager.SetActivePane(SplitPaneTarget.Primary);
            }
            UpdateSplitFocusVisuals();
            return;
        }

        if (_tabManager.ActivePane == pane && PrimaryFocusBar.Visibility == Visibility.Visible)
            return;

        _tabManager.SetActivePane(pane);
        UpdateSplitFocusVisuals();
    }

    private void UpdateSplitFocusVisuals()
    {
        if (!_tabManager.IsSplitEnabled)
        {
            PrimaryFocusBar.Visibility = Visibility.Collapsed;
            SecondaryFocusBar.Visibility = Visibility.Collapsed;
            return;
        }

        PrimaryFocusBar.Visibility = Visibility.Visible;
        SecondaryFocusBar.Visibility = Visibility.Visible;
        bool primaryActive = _tabManager.ActivePane == SplitPaneTarget.Primary;
        PrimaryFocusBar.Background = primaryActive ? ActivePaneFocusBrush : InactivePaneFocusBrush;
        SecondaryFocusBar.Background = primaryActive ? InactivePaneFocusBrush : ActivePaneFocusBrush;
    }

    private void FocusCanvasDelayed()
    {
        if (_isClosing || !IsLoaded || BrowseScreen.Visibility == Visibility.Visible) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!_isClosing
                && BrowseScreen.Visibility != Visibility.Visible
                && !NoteTitleBox.IsKeyboardFocusWithin
                && !SecondaryNotePicker.IsDropDownOpen
                && !HasOpenDismissiblePopup())
            {
                ActiveInkHost.FocusCanvas();
            }
        });
    }

    // =========================================================================
    //  TOP BAR: 9 ANIMATED PEN PRESET DOTS (SCRBLE INK STYLE)
    // =========================================================================

    private void BuildPenPresetStrip()
    {
        PenPresetsPanel.Children.Clear();
        _penPresetButtons.Clear();

        for (int i = 0; i < _penPresets.Count; i++)
        {
            int idx = i;
            var btn = new Button
            {
                Width = 38,
                Height = 38,
                Margin = new Thickness(2, 0, 2, 0),
                Cursor = Cursors.Hand,
                Focusable = false,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Tag = idx,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new ScaleTransform(1.0, 1.0)
            };

            btn.Template = CreateCleanButtonTemplate();
            btn.MouseEnter += (_, _) => AnimateScale(btn, 1.14, 110);
            btn.MouseLeave += (_, _) => AnimateScale(btn, 1.0, 130);
            btn.Click += (_, _) => OnPenPresetClicked(idx);

            _penPresetButtons.Add(btn);
            PenPresetsPanel.Children.Add(btn);
        }

        RefreshPenPresetVisuals();
    }

    private static ControlTemplate CreateCleanButtonTemplate()
    {
        var template = new ControlTemplate(typeof(Button));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        template.VisualTree = presenter;
        return template;
    }

    private static void AnimateScale(UIElement target, double toScale, int durationMs)
    {
        if (target.RenderTransform is not ScaleTransform st) return;
        var anim = new DoubleAnimation(toScale, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        st.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        st.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    private void RefreshPenPresetVisuals()
    {
        for (int i = 0; i < _penPresetButtons.Count; i++)
        {
            var btn = _penPresetButtons[i];
            var preset = _penPresets[i];
            // Always show the selected pen preset & color so the user knows which pen/color is active
            // even while using Eraser, Shape, Select, or Laserpoint.
            bool isActive = i == _activePresetIndex;
            var color = ParseColorOrDefault(preset.ColorHex, Colors.Black);
            bool isVeryLight = (0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B) > 225;

            btn.ToolTip = $"{preset.Name} ({preset.WidthMm:0.0}mm) — Phím I • Nhấn lại khi đang chọn để tùy chỉnh";

            if (isActive)
            {
                var container = new Grid { Width = 37, Height = 37 };
                var circle = new Ellipse
                {
                    Width = 36,
                    Height = 36,
                    Fill = new SolidColorBrush(color),
                    Stroke = isVeryLight ? new SolidColorBrush(Color.FromRgb(148, 163, 184)) : null,
                    StrokeThickness = isVeryLight ? 1.5 : 0,
                    Effect = new DropShadowEffect
                    {
                        Color = color,
                        BlurRadius = 8,
                        ShadowDepth = 1,
                        Opacity = 0.35
                    }
                };
                var iconBrush = isVeryLight
                    ? new SolidColorBrush(Color.FromRgb(15, 23, 42))
                    : Brushes.White;

                var nibIcon = new System.Windows.Shapes.Path
                {
                    Width = 18,
                    Height = 18,
                    Stretch = Stretch.Uniform,
                    Stroke = iconBrush,
                    StrokeThickness = 1.9,
                    StrokeLineJoin = PenLineJoin.Round,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    Data = Geometry.Parse(GetNibIconData(preset.Kind))
                };

                container.Children.Add(circle);
                container.Children.Add(nibIcon);
                btn.Content = container;

                if (_lastAnimatedPresetIndex != _activePresetIndex)
                {
                    UiMotion.AnimatePopConfirm(container, 0.78, 195);
                }
            }
            else
            {
                bool isHl = preset.Kind is PenKind.HighlighterRound or PenKind.HighlighterChisel;
                double dotSize = isHl
                    ? Math.Clamp(18.0 + preset.WidthMm * 0.55, 18.0, 25.0)
                    : Math.Clamp(8.5 + preset.WidthMm * 4.0, 9.0, 17.5);

                var dot = new Ellipse
                {
                    Width = dotSize,
                    Height = dotSize,
                    Fill = new SolidColorBrush(color),
                    Stroke = isVeryLight ? new SolidColorBrush(Color.FromRgb(148, 163, 184)) : null,
                    StrokeThickness = isVeryLight ? 1.2 : 0
                };
                btn.Content = dot;
            }
        }
        _lastAnimatedPresetIndex = _activePresetIndex;
    }

    private static string GetNibIconData(PenKind kind) => kind switch
    {
        PenKind.Ballpoint => "M4,2 L4,7 L16,7 L16,2 M5,7 L8.2,14 L11.8,14 L15,7 M8.6,14 L8.6,16.6 A1.4,1.4 0 0 0 11.4,16.6 L11.4,14",
        PenKind.Pencil => "M4,2 L4,7 L10,18 L16,7 L16,2 M4,6.2 Q6,4.5 8,6.2 T12,6.2 T16,6.2 M7.5,13.2 L12.5,13.2",
        PenKind.Fountain or PenKind.Calligraphy => "M6,2 L6,5.5 L14,5.5 L14,2 M6.5,5.5 L5.2,10.5 L10,18 L14.8,10.5 L13.5,5.5 M10,18 L10,11.5 M10,9.2 A1,1 0 1 1 9.99,9.2 Z",
        PenKind.HighlighterRound => "M4,2 L4,7 L16,7 L16,2 M5,7 L7.2,13.5 L12.8,13.5 L15,7 M7.2,13.5 L7.2,15.0 A2.8,2.8 0 0 0 12.8,15.0 L12.8,13.5",
        PenKind.HighlighterChisel => "M4,2 L4,6.5 L16,6.5 L16,2 M4.5,6.5 Q6,8 6,10.5 L14,10.5 Q14,8 15.5,6.5 M7.5,10.5 L7.5,17.5 L12.5,14.8 L12.5,10.5",
        _ => "M6,2 L6,5.5 L14,5.5 L14,2 M6.5,5.5 L5.2,10.5 L10,18 L14.8,10.5 L13.5,5.5 M10,18 L10,11.5"
    };

    private void OnPenPresetClicked(int index)
    {
        bool alreadySelected = _activePresetIndex == index;
        _activePresetIndex = index;

        if (_activeTool is V2ToolMode.Shape or V2ToolMode.Laserpoint)
        {
            // Keep Shape/Laserpoint active and update its color/width/opacity from the selected preset
            SyncUiFromState();
            ApplyToolsToEngine();
        }
        else
        {
            SetActiveToolMode(V2ToolMode.Pen);
        }

        if (alreadySelected)
        {
            bool willOpen = !PenPopup.IsOpen && !WasJustClosedOnTarget(PenPopup);
            CloseDismissiblePopups(except: PenPopup);
            if (willOpen)
            {
                _penSliderOpacityMode = false;
                CustomColorBar.Visibility = Visibility.Collapsed;
                SyncUiFromState();
            }
            PenPopup.PlacementTarget = _penPresetButtons[index];
            PenPopup.IsOpen = willOpen;
        }
        else
        {
            _lastClosedOnTargetPopup = null;
            CloseDismissiblePopups();
            FocusCanvasDelayed();
        }
    }

    // =========================================================================
    //  5x7 TEXT & SHAPES GRID POPUP (35 EXACT ITEMS)
    // =========================================================================

    private void BuildShapesGrid()
    {
        ShapesGridPanel.Children.Clear();
        _shapeGridButtons.Clear();

        ShapeGridDescriptor[] items =
        [
            // Row 1: Text + 6 Lines / Connectors
            new(true, ShapeKind.Line, false, "Chèn chữ (Text)"),
            new(false, ShapeKind.Line, false, "Đường thẳng"),
            new(false, ShapeKind.LineDashed, false, "Đường nét đứt"),
            new(false, ShapeKind.LineDashDot, false, "Đường chấm gạch"),
            new(false, ShapeKind.Arrow, false, "Mũi tên một chiều"),
            new(false, ShapeKind.ArrowDouble, false, "Mũi tên hai chiều"),
            new(false, ShapeKind.LineCircleEnd, false, "Đường đầu tròn"),

            // Row 2: Outlined Basic Shapes
            new(false, ShapeKind.Circle, false, "Hình tròn (viền)"),
            new(false, ShapeKind.Ellipse, false, "Hình elip (viền)"),
            new(false, ShapeKind.Capsule, false, "Hình viên thuốc (viền)"),
            new(false, ShapeKind.Rectangle, false, "Hình vuông / chữ nhật (viền)"),
            new(false, ShapeKind.TriangleRightPointing, false, "Tam giác ngang (viền)"),
            new(false, ShapeKind.Triangle, false, "Tam giác đều (viền)"),
            new(false, ShapeKind.TriangleRight, false, "Tam giác vuông (viền)"),

            // Row 3: Outlined Polygons & Star
            new(false, ShapeKind.Diamond, false, "Hình thoi (viền)"),
            new(false, ShapeKind.Polygon5, false, "Ngũ giác (viền)"),
            new(false, ShapeKind.Polygon6, false, "Lục giác (viền)"),
            new(false, ShapeKind.Polygon7, false, "Thất giác (viền)"),
            new(false, ShapeKind.Polygon8, false, "Bát giác (viền)"),
            new(false, ShapeKind.Polygon9, false, "Cửu giác (viền)"),
            new(false, ShapeKind.Star, false, "Ngôi sao 5 cánh (viền)"),

            // Row 4: Filled Basic Shapes
            new(false, ShapeKind.Circle, true, "Hình tròn (đặc)"),
            new(false, ShapeKind.Ellipse, true, "Hình elip (đặc)"),
            new(false, ShapeKind.Capsule, true, "Hình viên thuốc (đặc)"),
            new(false, ShapeKind.Rectangle, true, "Hình vuông / chữ nhật (đặc)"),
            new(false, ShapeKind.TriangleRightPointing, true, "Tam giác ngang (đặc)"),
            new(false, ShapeKind.Triangle, true, "Tam giác đều (đặc)"),
            new(false, ShapeKind.TriangleRight, true, "Tam giác vuông (đặc)"),

            // Row 5: Filled Polygons & Star
            new(false, ShapeKind.Diamond, true, "Hình thoi (đặc)"),
            new(false, ShapeKind.Polygon5, true, "Ngũ giác (đặc)"),
            new(false, ShapeKind.Polygon6, true, "Lục giác (đặc)"),
            new(false, ShapeKind.Polygon7, true, "Thất giác (đặc)"),
            new(false, ShapeKind.Polygon8, true, "Bát giác (đặc)"),
            new(false, ShapeKind.Polygon9, true, "Cửu giác (đặc)"),
            new(false, ShapeKind.Star, true, "Ngôi sao 5 cánh (đặc)")
        ];

        var btnStyle = (Style)Application.Current.FindResource("ShapeGridBtn");
        foreach (var desc in items)
        {
            var btn = new Button
            {
                Style = btnStyle,
                Tag = desc,
                ToolTip = desc.Label,
                Content = CreateShapeIconVisual(desc)
            };
            btn.Click += OnShapeGridItemClicked;
            _shapeGridButtons.Add(btn);
            ShapesGridPanel.Children.Add(btn);
        }
    }

    private static UIElement CreateShapeIconVisual(ShapeGridDescriptor desc)
    {
        if (desc.IsText)
        {
            return new TextBlock
            {
                Text = "T",
                FontFamily = new FontFamily("Georgia"),
                FontSize = 20,
                FontWeight = FontWeights.Normal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        var fgBinding = new Binding("Foreground")
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Button), 1)
        };

        var canvas = new Canvas { Width = 20, Height = 20 };

        void AddShapeElement(Shape element, bool fill, double strokeWidth = 1.8)
        {
            if (fill)
            {
                element.SetBinding(Shape.FillProperty, fgBinding);
            }
            else
            {
                element.SetBinding(Shape.StrokeProperty, fgBinding);
                element.StrokeThickness = strokeWidth;
                element.StrokeLineJoin = PenLineJoin.Round;
                element.StrokeStartLineCap = PenLineCap.Round;
                element.StrokeEndLineCap = PenLineCap.Round;
            }
            canvas.Children.Add(element);
        }

        switch (desc.Kind)
        {
            case ShapeKind.Line:
                AddShapeElement(new Line { X1 = 3, Y1 = 17, X2 = 17, Y2 = 3 }, fill: false, strokeWidth: 2.0);
                break;

            case ShapeKind.LineDashed:
                AddShapeElement(new Line
                {
                    X1 = 3, Y1 = 17, X2 = 17, Y2 = 3,
                    StrokeDashArray = [2.2, 2.2]
                }, fill: false, strokeWidth: 2.0);
                break;

            case ShapeKind.LineDashDot:
                AddShapeElement(new Line
                {
                    X1 = 3, Y1 = 17, X2 = 17, Y2 = 3,
                    StrokeDashArray = [2.4, 1.8, 0.5, 1.8]
                }, fill: false, strokeWidth: 2.0);
                break;

            case ShapeKind.Arrow:
                AddShapeElement(new Line { X1 = 17, Y1 = 3, X2 = 5, Y2 = 15 }, fill: false, strokeWidth: 2.0);
                AddShapeElement(new Polygon
                {
                    Points = [new Point(3, 17), new Point(4, 10), new Point(10, 16)]
                }, fill: true);
                break;

            case ShapeKind.ArrowDouble:
                AddShapeElement(new Line { X1 = 6, Y1 = 14, X2 = 14, Y2 = 6 }, fill: false, strokeWidth: 2.0);
                AddShapeElement(new Polygon
                {
                    Points = [new Point(3, 17), new Point(4, 10), new Point(10, 16)]
                }, fill: true);
                AddShapeElement(new Polygon
                {
                    Points = [new Point(17, 3), new Point(16, 10), new Point(10, 4)]
                }, fill: true);
                break;

            case ShapeKind.LineCircleEnd:
            {
                AddShapeElement(new Line { X1 = 10.5, Y1 = 9.5, X2 = 17, Y2 = 3 }, fill: false, strokeWidth: 2.0);
                var endCircle = new Ellipse { Width = 10, Height = 10 };
                Canvas.SetLeft(endCircle, 2.5);
                Canvas.SetTop(endCircle, 7.5);
                AddShapeElement(endCircle, fill: false, strokeWidth: 1.9);
                break;
            }

            case ShapeKind.Circle:
            {
                var el = new Ellipse { Width = 16, Height = 16 };
                Canvas.SetLeft(el, 2);
                Canvas.SetTop(el, 2);
                AddShapeElement(el, desc.Filled);
                break;
            }

            case ShapeKind.Ellipse:
            {
                var el = new Ellipse { Width = 18, Height = 12 };
                Canvas.SetLeft(el, 1);
                Canvas.SetTop(el, 4);
                AddShapeElement(el, desc.Filled);
                break;
            }

            case ShapeKind.Capsule:
            {
                var rect = new Rectangle { Width = 18, Height = 10, RadiusX = 5, RadiusY = 5 };
                Canvas.SetLeft(rect, 1);
                Canvas.SetTop(rect, 5);
                AddShapeElement(rect, desc.Filled);
                break;
            }

            case ShapeKind.Rectangle:
            {
                var rect = new Rectangle { Width = 16, Height = 16 };
                Canvas.SetLeft(rect, 2);
                Canvas.SetTop(rect, 2);
                AddShapeElement(rect, desc.Filled);
                break;
            }

            case ShapeKind.TriangleRightPointing:
                AddShapeElement(new Polygon
                {
                    Points = [new Point(3, 2.5), new Point(17.5, 10), new Point(3, 17.5)]
                }, desc.Filled);
                break;

            case ShapeKind.Triangle:
                AddShapeElement(new Polygon
                {
                    Points = [new Point(10, 2.5), new Point(18, 17), new Point(2, 17)]
                }, desc.Filled);
                break;

            case ShapeKind.TriangleRight:
                AddShapeElement(new Polygon
                {
                    Points = [new Point(3, 2.5), new Point(17.5, 17.5), new Point(3, 17.5)]
                }, desc.Filled);
                break;

            case ShapeKind.Diamond:
                AddShapeElement(new Polygon
                {
                    Points = [new Point(10, 2), new Point(18, 10), new Point(10, 18), new Point(2, 10)]
                }, desc.Filled);
                break;

            case ShapeKind.Polygon5:
                AddShapeElement(BuildRegularPolygon(5, 8.2), desc.Filled);
                break;
            case ShapeKind.Polygon6:
                AddShapeElement(BuildRegularPolygon(6, 8.2), desc.Filled);
                break;
            case ShapeKind.Polygon7:
                AddShapeElement(BuildRegularPolygon(7, 8.2), desc.Filled);
                break;
            case ShapeKind.Polygon8:
                AddShapeElement(BuildRegularPolygon(8, 8.2), desc.Filled);
                break;
            case ShapeKind.Polygon9:
                AddShapeElement(BuildRegularPolygon(9, 8.2), desc.Filled);
                break;
            case ShapeKind.Star:
                AddShapeElement(BuildStarPolygon(8.5, 3.6), desc.Filled);
                break;
        }

        return canvas;
    }

    private static Polygon BuildRegularPolygon(int sides, double radius)
    {
        var pts = new PointCollection(sides);
        for (int i = 0; i < sides; i++)
        {
            double angle = -Math.PI * 0.5 + i * (2.0 * Math.PI / sides);
            pts.Add(new Point(10.0 + Math.Cos(angle) * radius, 10.0 + Math.Sin(angle) * radius));
        }
        return new Polygon { Points = pts };
    }

    private static Polygon BuildStarPolygon(double outerR, double innerR)
    {
        var pts = new PointCollection(10);
        for (int i = 0; i < 10; i++)
        {
            double angle = -Math.PI * 0.5 + i * (Math.PI / 5.0);
            double r = (i % 2 == 0) ? outerR : innerR;
            pts.Add(new Point(10.0 + Math.Cos(angle) * r, 10.0 + Math.Sin(angle) * r));
        }
        return new Polygon { Points = pts };
    }

    private void OnShapeGridItemClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not ShapeGridDescriptor desc) return;

        if (desc.IsText)
        {
            SetActiveToolMode(V2ToolMode.Text);
        }
        else
        {
            _activeShapeKind = desc.Kind;
            _activeShapeFilled = desc.Filled;
            // Shape uses current pen width, opacity & color, and temporarily turns Ink OFF
            SetActiveToolMode(V2ToolMode.Shape);
        }

        ShapesPopup.IsOpen = false;
        FocusCanvasDelayed();
    }

    // =========================================================================
    //  DOCUMENT LIFECYCLE, MULTI-PAGE ENGINE SYNC & LAZY PDF BACKGROUND LOADER
    // =========================================================================

    private void BuildColorSwatches()
    {
        ColorSwatchesPanel.Children.Clear();
        var swatchStyle = (Style)Application.Current.FindResource("LargePenColorSwatchBtn");
        foreach (var hex in SwatchHexes)
        {
            var c = ParseColorOrDefault(hex, Colors.Black);
            var btn = new Button
            {
                Style = swatchStyle,
                Tag = hex,
                ToolTip = hex,
                Background = new SolidColorBrush(c)
            };
            btn.Click += OnSwatchClick;
            ColorSwatchesPanel.Children.Add(btn);
        }

        var rainbowBrush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.5),
            EndPoint = new Point(1, 0.5),
            GradientStops =
            [
                new GradientStop(Color.FromRgb(255, 196, 0), 0.00),
                new GradientStop(Color.FromRgb(238, 0, 0), 0.30),
                new GradientStop(Color.FromRgb(30, 80, 235), 0.65),
                new GradientStop(Color.FromRgb(22, 163, 74), 1.00)
            ]
        };
        _rainbowCustomColorBtn = new Button
        {
            Style = swatchStyle,
            Tag = "__CUSTOM__",
            ToolTip = "Chọn màu tùy chỉnh...",
            Background = rainbowBrush
        };
        _rainbowCustomColorBtn.Click += OnToggleCustomColorBar;
        ColorSwatchesPanel.Children.Add(_rainbowCustomColorBtn);
    }

    private void BuildPaperPresetTiles()
    {
        PaperTilesPanel.Children.Clear();
        _paperTiles.Clear();

        PaperPresetDescriptor[] presets =
        [
            new("blank", "blank", PaperPattern.Blank, 7.0f, false),
            new("ruled", "ruled", PaperPattern.Ruled, 7.0f, true),
            new("math", "math", PaperPattern.MathGrid, 7.0f, true),
            new("ruled10", "ruled 10", PaperPattern.Ruled, 4.2f, false),
            new("ruled15", "ruled 15", PaperPattern.Ruled, 5.5f, false),
            new("ruled20", "ruled 20", PaperPattern.Ruled, 7.0f, false),
            new("ruled30", "ruled 30", PaperPattern.Ruled, 10.0f, false),
            new("ruled40", "ruled 40", PaperPattern.Ruled, 13.5f, false),
            new("math10", "math 10", PaperPattern.MathGrid, 4.2f, false),
            new("math15", "math 15", PaperPattern.MathGrid, 5.5f, false),
            new("math20", "math 20", PaperPattern.MathGrid, 7.0f, false),
            new("math30", "math 30", PaperPattern.MathGrid, 10.0f, false),
            new("math40", "math 40", PaperPattern.MathGrid, 13.5f, false),
            new("dotted10", "dotted 10", PaperPattern.DotMatrix, 4.2f, false),
            new("dotted20", "dotted 20", PaperPattern.DotMatrix, 7.0f, false),
            new("dotted30", "dotted 30", PaperPattern.DotMatrix, 10.0f, false),
            new("dotted40", "dotted 40", PaperPattern.DotMatrix, 13.5f, false)
        ];

        foreach (var preset in presets)
        {
            var previewCanvas = CreatePaperTilePreview(preset);
            var tileBorder = new Border
            {
                Width = 68,
                Height = 68,
                CornerRadius = new CornerRadius(5),
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(209, 213, 219)),
                BorderThickness = new Thickness(1),
                ClipToBounds = true,
                Child = previewCanvas,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new ScaleTransform(1.0, 1.0)
            };

            var label = new TextBlock
            {
                Text = preset.Label,
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromRgb(51, 65, 85)),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 6, 0, 0)
            };

            var stack = new StackPanel
            {
                Width = 72,
                Margin = new Thickness(0, 2, 10, 0),
                Cursor = Cursors.Hand
            };
            stack.Children.Add(tileBorder);
            stack.Children.Add(label);
            stack.MouseEnter += (_, _) => AnimateScale(tileBorder, 1.05, 120);
            stack.MouseLeave += (_, _) => AnimateScale(tileBorder, 1.0, 140);
            stack.MouseLeftButtonUp += (_, _) => OnSelectPaperPresetTile(preset);

            _paperTiles.Add((tileBorder, preset));
            PaperTilesPanel.Children.Add(stack);
        }
    }

    private static Canvas CreatePaperTilePreview(PaperPresetDescriptor preset)
    {
        const double size = 68.0;
        var canvas = new Canvas { Width = size, Height = size, Background = Brushes.White };
        if (preset.Pattern == PaperPattern.Blank) return canvas;

        var stroke = preset.BlueAccent
            ? new SolidColorBrush(Color.FromRgb(147, 197, 253))
            : new SolidColorBrush(Color.FromRgb(156, 163, 175));

        double step = Math.Clamp(preset.SpacingMm * 1.9, 6.5, 26.0);

        if (preset.Pattern == PaperPattern.Ruled)
        {
            for (double y = step; y < size; y += step)
            {
                canvas.Children.Add(new Line
                {
                    X1 = 0, Y1 = y, X2 = size, Y2 = y,
                    Stroke = stroke,
                    StrokeThickness = 1.0
                });
            }
        }
        else if (preset.Pattern == PaperPattern.MathGrid)
        {
            for (double y = step; y < size; y += step)
            {
                canvas.Children.Add(new Line
                {
                    X1 = 0, Y1 = y, X2 = size, Y2 = y,
                    Stroke = stroke,
                    StrokeThickness = 0.9
                });
            }
            for (double x = step; x < size; x += step)
            {
                canvas.Children.Add(new Line
                {
                    X1 = x, Y1 = 0, X2 = x, Y2 = size,
                    Stroke = stroke,
                    StrokeThickness = 0.9
                });
            }
        }
        else if (preset.Pattern == PaperPattern.DotMatrix)
        {
            for (double y = step; y < size; y += step)
            {
                for (double x = step; x < size; x += step)
                {
                    var dot = new Ellipse { Width = 2.0, Height = 2.0, Fill = stroke };
                    Canvas.SetLeft(dot, x - 1.0);
                    Canvas.SetTop(dot, y - 1.0);
                    canvas.Children.Add(dot);
                }
            }
        }

        return canvas;
    }

    private void BuildPaperBgColorSwatches()
    {
        PaperBgColorsPanel.Children.Clear();
        (string Hex, string Name, bool Dark)[] bgSwatches =
        [
            ("#FDFCFA", "Kem giấy", false),
            ("#FFFFFF", "Trắng tinh", false),
            ("#FEF9C3", "Vàng nhạt", false),
            ("#ECFDF5", "Xanh bạc hà", false),
            ("#EFF6FF", "Xanh dương nhạt", false),
            ("#16181D", "Giấy tối", true)
        ];

        var swatchStyle = (Style)Application.Current.FindResource("ColorSwatchBtn");
        foreach (var (hex, name, isDark) in bgSwatches)
        {
            var c = ParseColorOrDefault(hex, Colors.White);
            var btn = new Button
            {
                Style = swatchStyle,
                Tag = (hex, isDark),
                ToolTip = name,
                Margin = new Thickness(4, 0, 4, 0),
                Background = new SolidColorBrush(c)
            };
            btn.Click += OnSelectPaperBackgroundColor;
            PaperBgColorsPanel.Children.Add(btn);
        }
    }

    private async Task RunWithTabSplitGateAsync(Func<Task> action)
    {
        if (_isClosing) return;
        await _tabSplitGate.WaitAsync();
        try
        {
            if (_isClosing) return;
            await action();
        }
        finally
        {
            _tabSplitGate.Release();
        }
    }

    private Task CreateNewNoteAsync(string title, string folderPath = "Default/Chung") =>
        RunWithTabSplitGateAsync(() => CreateNewNoteCoreAsync(title, folderPath));

    private async Task CreateNewNoteCoreAsync(string title, string folderPath = "Default/Chung")
    {
        ClearPaneSelection(isSecondary: false);
        await SaveCurrentNoteAsync();
        if (_isClosing) return;

        var manifest = new DocumentManifest
        {
            Id = Guid.NewGuid(),
            Title = title,
            FolderPath = folderPath
        };
        var page = new PageModel
        {
            Paper = new PaperConfig(
                Pattern: PaperPattern.MathGrid,
                Standard: ParsePageStandard(_appSettings.PageSizeStandard))
        };
        page.Layers.Add(new LayerNode { Name = "Ink Layer", Order = 0 });
        manifest.PageOrder.Add(page.Id);

        string bundleDir = IOPath.Combine(_workspaceRoot, $"{manifest.Id:N}.inknote");
        _store = new DocumentBundleStore(bundleDir);
        _store.EnsureStructure();
        _manifest = manifest;
        _pages.Clear();
        _pages.Add(page);
        _currentPageIndex = 0;
        _hasUnsavedChanges = false;
        _dirtyPages.Clear();
        ClearPaneSelection(isSecondary: false);

        await _store.SaveManifestAsync(manifest);
        await _store.SavePageAsync(page);
        if (_isClosing) return;
        _catalogDb.UpsertNote(manifest, 4096);

        LoadAllPagesIntoEngine();
        _dirtyPages.Clear();
        UpdateHeaderUi();
        _tabManager.OpenOrActivate(manifest.Id, manifest.Title);
        _tabManager.SetDirty(manifest.Id, false);
        SetActivePaneTarget(SplitPaneTarget.Primary);
        RebuildNoteTabStrip();
        if (_tabManager.IsSplitEnabled)
        {
            RefreshSecondaryNotePicker();
        }
    }

    private async Task<(DocumentBundleStore Store, DocumentManifest Manifest, List<PageModel> Pages)?> LoadNoteBundleAsync(Guid noteId)
    {
        string bundleDir = IOPath.Combine(_workspaceRoot, $"{noteId:N}.inknote");
        var store = new DocumentBundleStore(bundleDir);
        var manifest = await store.LoadManifestAsync();
        if (_isClosing || manifest is null) return null;

        var loadedPages = new List<PageModel>();
        foreach (var pageId in manifest.PageOrder)
        {
            var loaded = await store.LoadPageAsync(pageId);
            if (_isClosing) return null;
            if (loaded is not null) loadedPages.Add(loaded);
        }

        if (loadedPages.Count == 0)
        {
            var fallback = new PageModel { Paper = new PaperConfig() };
            fallback.Layers.Add(new LayerNode { Name = "Ink Layer", Order = 0 });
            manifest.PageOrder.Add(fallback.Id);
            loadedPages.Add(fallback);
        }

        return (store, manifest, loadedPages);
    }

    private Task OpenNoteByIdAsync(Guid noteId) =>
        RunWithTabSplitGateAsync(() => OpenNoteByIdCoreAsync(noteId));

    private async Task OpenNoteByIdCoreAsync(Guid noteId)
    {
        ClearPaneSelection(isSecondary: false);
        await SaveCurrentNoteAsync();
        if (_isClosing) return;

        Guid? swapToSecondaryId = null;
        if (_tabManager.IsSplitEnabled && _secondaryManifest is not null && _secondaryManifest.Id == noteId)
        {
            ClearPaneSelection(isSecondary: true);
            await SaveSecondaryNoteAsync();
            if (_isClosing) return;
            if (_manifest is not null && _manifest.Id != noteId)
            {
                swapToSecondaryId = _manifest.Id;
            }
        }

        var bundle = await LoadNoteBundleAsync(noteId);
        if (_isClosing) return;
        if (bundle is null)
        {
            await CreateNewNoteCoreAsync("Ghi chú mới");
            return;
        }

        var (store, manifest, loadedPages) = bundle.Value;
        _pages.Clear();
        _pages.AddRange(loadedPages);

        _store = store;
        _manifest = manifest;
        _currentPageIndex = 0;
        _hasUnsavedChanges = false;
        _dirtyPages.Clear();
        ClearPaneSelection(isSecondary: false);

        LoadAllPagesIntoEngine();
        _dirtyPages.Clear();
        UpdateHeaderUi();
        _tabManager.OpenOrActivate(manifest.Id, manifest.Title);
        _tabManager.SetDirty(manifest.Id, false);
        SetActivePaneTarget(SplitPaneTarget.Primary);
        RebuildNoteTabStrip();
        await EnsureVisiblePdfBackgroundsAsync(0);

        if (_isClosing) return;

        if (swapToSecondaryId is { } prevPrimaryId)
        {
            await OpenSecondaryNoteByIdCoreAsync(prevPrimaryId);
        }
        else if (_tabManager.IsSplitEnabled)
        {
            RefreshSecondaryNotePicker();
        }
    }

    private async Task OpenSecondaryNoteByIdCoreAsync(Guid noteId)
    {
        ClearPaneSelection(isSecondary: true);
        await SaveSecondaryNoteAsync();
        if (_isClosing) return;

        CancelSecondaryPdfLoad();

        var bundle = await LoadNoteBundleAsync(noteId);
        if (_isClosing) return;
        if (bundle is null)
        {
            Guid fallbackId = await CreateSecondaryFallbackNoteAsync("Ghi chú 2");
            if (_isClosing) return;
            bundle = await LoadNoteBundleAsync(fallbackId);
            if (_isClosing || bundle is null) return;
        }

        var (store, manifest, loadedPages) = bundle.Value;
        _secondaryPages.Clear();
        _secondaryPages.AddRange(loadedPages);

        _secondaryStore = store;
        _secondaryManifest = manifest;
        _secondaryCurrentPageIndex = 0;
        _secondaryHasUnsavedChanges = false;
        _secondaryDirtyPages.Clear();
        ClearPaneSelection(isSecondary: true);

        LoadAllPagesIntoSecondaryEngine();
        _secondaryDirtyPages.Clear();
        UpdateSecondaryHeaderUi();
        _tabManager.EnsureBackgroundTab(manifest.Id, manifest.Title);
        _tabManager.SetDirty(manifest.Id, false);
        _tabManager.EnableSplit(manifest.Id);
        RefreshSecondaryNotePicker();
        RebuildNoteTabStrip();
        await EnsureSecondaryVisiblePdfBackgroundsAsync(0);
    }

    private void LoadAllPagesIntoEngine()
    {
        _thumbRefreshTimer.Stop();
        _pendingThumbPageIdx = -1;
        _uploadedPdfPages.Clear();
        _pageThumbPdfBg.Clear();
        if (_pages.Count == 0 || !InkHost.IsEngineReady) return;

        ClearPaneSelection(isSecondary: false);
        LoadPagesIntoHost(InkHost, _pages);
        RefreshUndoRedoButtons();
        RebuildPagesSidebar();
    }

    private void LoadAllPagesIntoSecondaryEngine()
    {
        _secondaryUploadedPdfPages.Clear();
        if (_secondaryPages.Count == 0)
        {
            SetSecondaryEngineNeedsReload(false);
            return;
        }
        if (!SecondaryInkHost.IsEngineReady)
        {
            SetSecondaryEngineNeedsReload(true);
            return;
        }

        SetSecondaryEngineNeedsReload(false);
        ClearPaneSelection(isSecondary: true);
        LoadPagesIntoHost(SecondaryInkHost, _secondaryPages);
        ApplyToolsToHost(SecondaryInkHost);
        ApplyInteractionSettingsToHost(SecondaryInkHost);
        RefreshSecondaryUndoRedoButtons();
    }

    private static void LoadPagesIntoHost(InkCanvasHost host, IReadOnlyList<PageModel> pages)
    {
        var papers = pages.Select(p => p.Paper).ToList();
        host.SetPages(papers);

        for (int i = 0; i < pages.Count; i++)
        {
            string json = InkEngineDtos.PageToRustPayloadJson(pages[i]);
            host.LoadPageJson(i, json);
        }

        host.ResetCamera();
    }

    private void SetSecondaryEngineNeedsReload(bool needed)
    {
        if (_secondaryEngineNeedsReload == needed) return;
        _secondaryEngineNeedsReload = needed;
        if (needed)
        {
            SecondaryInkHost.LayoutUpdated += OnSecondaryInkHostLayoutUpdated;
        }
        else
        {
            SecondaryInkHost.LayoutUpdated -= OnSecondaryInkHostLayoutUpdated;
        }
    }

    private void OnSecondaryInkHostLoaded(object sender, RoutedEventArgs e) => FlushPendingSecondaryEngineLoad();

    private void OnSecondaryInkHostLayoutUpdated(object? sender, EventArgs e) => FlushPendingSecondaryEngineLoad();

    private async void FlushPendingSecondaryEngineLoad()
    {
        if (_isClosing || !_tabManager.IsSplitEnabled || !_secondaryEngineNeedsReload || !SecondaryInkHost.IsEngineReady)
            return;

        LoadAllPagesIntoSecondaryEngine();
        await EnsureSecondaryVisiblePdfBackgroundsAsync(_secondaryCurrentPageIndex);
    }

    private void RebuildPagesSidebar()
    {
        PagesSidebarPanel.Children.Clear();
        _pageThumbRows.Clear();

        for (int i = 0; i < _pages.Count; i++)
        {
            AddPageSidebarRow(i);
            UpdateSinglePageThumbnailVisual(i);
        }
        RefreshPagesSidebarHighlight();
    }

    private void AddPageSidebarRow(int pageIdx)
    {
        var rowGrid = new Grid();
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var numText = new TextBlock
        {
            Text = (pageIdx + 1).ToString(),
            FontSize = 15,
            FontWeight = FontWeights.Medium,
            Foreground = new SolidColorBrush(Color.FromRgb(31, 41, 55)),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(2, 0, 0, 0)
        };
        Grid.SetColumn(numText, 0);
        rowGrid.Children.Add(numText);

        var img = new Image { Stretch = Stretch.UniformToFill };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

        var thumbFrame = new Border
        {
            Width = 142,
            Height = 186,
            CornerRadius = new CornerRadius(4),
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left,
            ClipToBounds = true,
            Child = img,
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 8,
                ShadowDepth = 1.5,
                Opacity = 0.09
            }
        };
        Grid.SetColumn(thumbFrame, 1);
        rowGrid.Children.Add(thumbFrame);

        var rowBorder = new Border
        {
            Padding = new Thickness(8, 10, 8, 10),
            Margin = new Thickness(6, 3, 6, 3),
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Colors.Transparent),
            Cursor = Cursors.Hand,
            Tag = pageIdx,
            Child = rowGrid
        };
        rowBorder.MouseEnter += (_, _) =>
        {
            if (rowBorder.Tag is int idx && idx != _currentPageIndex)
            {
                UiMotion.AnimateBorderBackground(rowBorder, Color.FromRgb(224, 231, 239), 110);
            }
        };
        rowBorder.MouseLeave += (_, _) =>
        {
            if (rowBorder.Tag is int idx && idx != _currentPageIndex)
            {
                UiMotion.AnimateBorderBackground(rowBorder, Colors.Transparent, 140);
            }
        };
        rowBorder.MouseLeftButtonUp += (_, _) =>
        {
            if (rowBorder.Tag is int idx && idx >= 0 && idx < _pages.Count)
            {
                _currentPageIndex = idx;
                UpdateHeaderUi();
                RefreshPagesSidebarHighlight();
                InkHost.ScrollToPage(idx);
                _ = EnsureVisiblePdfBackgroundsAsync(idx);
                FocusCanvasDelayed();
            }
        };

        _pageThumbRows.Add((rowBorder, numText, img));
        PagesSidebarPanel.Children.Add(rowBorder);
    }

    private void RefreshPagesSidebarHighlight()
    {
        for (int i = 0; i < _pageThumbRows.Count; i++)
        {
            var (rowBorder, numText, _) = _pageThumbRows[i];
            bool active = i == _currentPageIndex;
            UiMotion.AnimateBorderBackground(
                rowBorder,
                active ? Color.FromRgb(11, 92, 173) : Colors.Transparent,
                145);
            numText.Foreground = active
                ? Brushes.White
                : new SolidColorBrush(Color.FromRgb(31, 41, 55));
            numText.FontWeight = active ? FontWeights.SemiBold : FontWeights.Medium;
            if (active) rowBorder.BringIntoView();
        }
    }

    private void UpdateSinglePageThumbnailVisual(int pageIdx)
    {
        if (pageIdx < 0 || pageIdx >= _pages.Count || pageIdx >= _pageThumbRows.Count) return;
        var (lw, lh) = _pages[pageIdx].Paper.GetLogicalSize();
        bool isLandscape = lw > lh;
        double ratio = lw > 1f ? lh / lw : 1.0;

        if (_pageThumbRows[pageIdx].ThumbImage.Parent is Border thumbFrame)
        {
            thumbFrame.Width = 142;
            thumbFrame.Height = isLandscape
                ? Math.Clamp(Math.Round(142.0 * ratio), 86, 138)
                : 186;
        }

        int bmpW = isLandscape ? 262 : 200;
        int bmpH = isLandscape
            ? Math.Clamp((int)Math.Round(bmpW * ratio), 140, 240)
            : 262;

        _pageThumbPdfBg.TryGetValue(pageIdx, out var pdfBg);
        _pageThumbRows[pageIdx].ThumbImage.Source = PageThumbnailRenderer.Render(_pages[pageIdx], pdfBg, bmpW, bmpH);
    }

    private void ScheduleThumbnailRefresh(int pageIdx)
    {
        if (_isClosing) return;
        _pendingThumbPageIdx = pageIdx;
        _thumbRefreshTimer.Stop();
        if (IdleDeferralPolicy.ShouldStartThumbnailTimerOnSchedule(_pagesPaneVisible))
        {
            _thumbRefreshTimer.Start();
        }
    }

    private async Task EnsureVisiblePdfBackgroundsAsync(int centerPageIndex)
    {
        if (_store is null || !InkHost.IsEngineReady || _pages.Count == 0) return;

        _pdfLoadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _pdfLoadCts = cts;

        await LoadVisiblePdfBackgroundsForPaneAsync(
            _store,
            () => _store,
            InkHost,
            _pages,
            _uploadedPdfPages,
            cts.Token,
            centerPageIndex,
            (idx, rendered) =>
            {
                var bgBmp = BitmapSource.Create(
                    rendered.Width,
                    rendered.Height,
                    96,
                    96,
                    PixelFormats.Pbgra32,
                    null,
                    rendered.BgraPixels,
                    rendered.Width * 4);
                bgBmp.Freeze();
                _pageThumbPdfBg[idx] = bgBmp;
                UpdateSinglePageThumbnailVisual(idx);
            });
    }

    private async Task EnsureSecondaryVisiblePdfBackgroundsAsync(int centerPageIndex)
    {
        if (!_tabManager.IsSplitEnabled || _secondaryStore is null || !SecondaryInkHost.IsEngineReady || _secondaryPages.Count == 0)
            return;

        _secondaryPdfLoadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _secondaryPdfLoadCts = cts;

        await LoadVisiblePdfBackgroundsForPaneAsync(
            _secondaryStore,
            () => _secondaryStore,
            SecondaryInkHost,
            _secondaryPages,
            _secondaryUploadedPdfPages,
            cts.Token,
            centerPageIndex,
            onPageUploaded: null);
    }

    private void CancelSecondaryPdfLoad()
    {
        _secondaryPdfLoadCts?.Cancel();
        _secondaryPdfLoadCts?.Dispose();
        _secondaryPdfLoadCts = null;
    }

    private async Task LoadVisiblePdfBackgroundsForPaneAsync(
        DocumentBundleStore expectedStore,
        Func<DocumentBundleStore?> getCurrentStore,
        InkCanvasHost host,
        IReadOnlyList<PageModel> pages,
        HashSet<int> uploadedPages,
        CancellationToken ct,
        int centerPageIndex,
        Action<int, RenderedPdfBitmap>? onPageUploaded)
    {
        int start = Math.Max(0, centerPageIndex - 1);
        int end = Math.Min(pages.Count - 1, centerPageIndex + 2);

        for (int idx = start; idx <= end; idx++)
        {
            if (ct.IsCancellationRequested || idx >= pages.Count || !ReferenceEquals(getCurrentStore(), expectedStore))
                return;
            if (uploadedPages.Contains(idx)) continue;

            var page = pages[idx];
            var pdfEntity = page.Entities.OfType<PdfPageEntity>().FirstOrDefault();
            if (pdfEntity is null || string.IsNullOrWhiteSpace(pdfEntity.PdfAssetSha256))
                continue;

            string pdfPath = expectedStore.GetAssetPath(pdfEntity.PdfAssetSha256, ".pdf");
            if (!File.Exists(pdfPath)) continue;

            try
            {
                var (logicalW, logicalH) = page.Paper.GetLogicalSize();
                var rendered = await _pdfService.RenderPageBgraAsync(
                    pdfPath, pdfEntity.PdfPageIndex, logicalW, logicalH, ct);

                if (rendered is not null
                    && !ct.IsCancellationRequested
                    && ReferenceEquals(getCurrentStore(), expectedStore)
                    && idx < pages.Count
                    && host.IsEngineReady)
                {
                    host.SetPageBackgroundBgra(idx, rendered.BgraPixels, rendered.Width, rendered.Height);
                    uploadedPages.Add(idx);
                    onPageUploaded?.Invoke(idx, rendered);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                // Ignore transient render failure for single page
            }
        }
    }

    private void FlushAllPagesFromEngine()
    {
        if (_pages.Count == 0 || !InkHost.IsEngineReady) return;
        for (int i = 0; i < _pages.Count; i++)
        {
            string json = InkHost.ExportPageJson(i);
            InkEngineDtos.ApplyRustPayloadJsonToPage(_pages[i], json);
        }
    }

    private IReadOnlyList<int> FlushDirtyPagesFromEngine() =>
        FlushDirtyPagesFromHost(InkHost, _pages, _dirtyPages);

    private IReadOnlyList<int> FlushSecondaryDirtyPagesFromEngine() =>
        FlushDirtyPagesFromHost(SecondaryInkHost, _secondaryPages, _secondaryDirtyPages);

    private static IReadOnlyList<int> FlushDirtyPagesFromHost(
        InkCanvasHost host,
        IReadOnlyList<PageModel> pages,
        DirtyPageTracker tracker)
    {
        if (pages.Count == 0)
            return Array.Empty<int>();

        var dirtyIndices = tracker.SnapshotDirtyPages(pages.Count);
        if (!host.IsEngineReady)
            return dirtyIndices;

        foreach (int idx in dirtyIndices)
        {
            string json = host.ExportPageJson(idx);
            InkEngineDtos.ApplyRustPayloadJsonToPage(pages[idx], json);
        }
        return dirtyIndices;
    }

    private static DocumentManifest SnapshotManifest(DocumentManifest source) => new()
    {
        Id = source.Id,
        Title = source.Title,
        FolderPath = source.FolderPath,
        Tags = [.. source.Tags],
        IsFavorite = source.IsFavorite,
        IsPdfBacked = source.IsPdfBacked,
        PageOrder = [.. source.PageOrder],
        DefaultPaper = source.DefaultPaper,
        CreatedAtUtc = source.CreatedAtUtc,
        UpdatedAtUtc = source.UpdatedAtUtc
    };

    private static PageModel SnapshotPageForSave(PageModel source) => new()
    {
        Id = source.Id,
        Label = source.Label,
        Paper = source.Paper,
        Layers = [.. source.Layers],
        Entities = [.. source.Entities],
        UpdatedAtUtc = source.UpdatedAtUtc
    };

    private Task PersistNoteBundleToDiskAsync(
        DocumentBundleStore store,
        DocumentManifest manifest,
        IReadOnlyList<PageModel> pagesToSave,
        bool computeBundleSize,
        CancellationToken ct = default)
    {
        return Task.Run(async () =>
        {
            await store.SaveManifestAsync(manifest, ct).ConfigureAwait(false);
            foreach (var pg in pagesToSave)
                await store.SavePageAsync(pg, ct).ConfigureAwait(false);

            long sizeBytes = 4096;
            if (computeBundleSize && Directory.Exists(store.BundleRoot))
            {
                sizeBytes = Directory.GetFiles(store.BundleRoot, "*", SearchOption.AllDirectories)
                    .Sum(f => new FileInfo(f).Length);
            }
            _catalogDb.UpsertNote(manifest, sizeBytes);
        }, ct);
    }

    private async Task SaveCurrentNoteAsync()
    {
        if (_isClosing) return;

        while (_isSaving && _activeSaveTask is { } existing)
        {
            await existing;
            if (_isClosing) return;
        }

        if (_isClosing || _isSaving || !_hasUnsavedChanges || _store is null || _manifest is null)
            return;

        var saveTask = SaveCurrentNoteCoreAsync();
        if (!saveTask.IsCompleted)
        {
            _activeSaveTask = saveTask;
        }
        await saveTask;
    }

    private async Task SaveCurrentNoteCoreAsync()
    {
        if (_store is null || _manifest is null) return;

        _isSaving = true;
        try
        {
            await SavePaneNoteCoreAsync(
                InkHost,
                _store,
                _manifest,
                _pages,
                _dirtyPages,
                isSecondary: false,
                () => _hasUnsavedChanges = false,
                () => _hasUnsavedChanges = true);
        }
        finally
        {
            _isSaving = false;
            _activeSaveTask = null;
        }
    }

    private async Task SaveSecondaryNoteAsync()
    {
        if (_isClosing) return;

        while (_secondaryIsSaving && _secondaryActiveSaveTask is { } existing)
        {
            await existing;
            if (_isClosing) return;
        }

        if (_isClosing || _secondaryIsSaving || !_secondaryHasUnsavedChanges || _secondaryStore is null || _secondaryManifest is null)
            return;

        var saveTask = SaveSecondaryNoteCoreAsync();
        if (!saveTask.IsCompleted)
        {
            _secondaryActiveSaveTask = saveTask;
        }
        await saveTask;
    }

    private async Task SaveSecondaryNoteCoreAsync()
    {
        if (_secondaryStore is null || _secondaryManifest is null) return;

        _secondaryIsSaving = true;
        try
        {
            await SavePaneNoteCoreAsync(
                SecondaryInkHost,
                _secondaryStore,
                _secondaryManifest,
                _secondaryPages,
                _secondaryDirtyPages,
                isSecondary: true,
                () => _secondaryHasUnsavedChanges = false,
                () => _secondaryHasUnsavedChanges = true);
        }
        finally
        {
            _secondaryIsSaving = false;
            _secondaryActiveSaveTask = null;
        }
    }

    private async Task SavePaneNoteCoreAsync(
        InkCanvasHost host,
        DocumentBundleStore store,
        DocumentManifest manifest,
        List<PageModel> pages,
        DirtyPageTracker dirtyTracker,
        bool isSecondary,
        Action clearUnsavedFlag,
        Action restoreUnsavedFlag)
    {
        Guid savedNoteId = manifest.Id;
        IReadOnlyList<int> dirtyIndices = Array.Empty<int>();
        bool flushedAndCleared = false;
        try
        {
            dirtyIndices = FlushDirtyPagesFromHost(host, pages, dirtyTracker);
            dirtyTracker.Clear();
            clearUnsavedFlag();
            flushedAndCleared = true;

            var now = DateTimeOffset.UtcNow;
            manifest.UpdatedAtUtc = now;
            var manifestSnapshot = SnapshotManifest(manifest);
            List<PageModel> pagesToSave = dirtyIndices.Count > 0
                ? dirtyIndices.Select(i =>
                {
                    pages[i].UpdatedAtUtc = now;
                    return SnapshotPageForSave(pages[i]);
                }).ToList()
                : [];

            await PersistNoteBundleToDiskAsync(store, manifestSnapshot, pagesToSave, computeBundleSize: true);

            if (!_isClosing)
            {
                bool isStillDirty = isSecondary ? _secondaryHasUnsavedChanges : _hasUnsavedChanges;
                if (!isStillDirty)
                {
                    _tabManager.SetDirty(savedNoteId, false);
                    RebuildNoteTabStrip();
                }
            }
        }
        catch
        {
            if (flushedAndCleared)
            {
                foreach (int idx in dirtyIndices)
                    dirtyTracker.MarkDirty(idx);
                restoreUnsavedFlag();
            }
            throw;
        }
    }

    private void MarkDirty()
    {
        _hasUnsavedChanges = true;
        MarkTabDirtyAndScheduleAutoSave(_manifest?.Id);
    }

    private void MarkSecondaryDirty()
    {
        _secondaryHasUnsavedChanges = true;
        MarkTabDirtyAndScheduleAutoSave(_secondaryManifest?.Id);
    }

    private void MarkTabDirtyAndScheduleAutoSave(Guid? noteId)
    {
        if (noteId is { } id && id != Guid.Empty)
        {
            bool wasDirty = IsTabMarkedDirty(id);
            _tabManager.SetDirty(id, true);
            if (!wasDirty)
            {
                RebuildNoteTabStrip();
            }
        }
        _autoSaveTimer.Stop();
        if (!_isClosing && _appSettings.AutoSaveEnabled)
        {
            _autoSaveTimer.Interval = IdleDeferralPolicy.GetNormalAutoSaveInterval(_appSettings.AutoSaveIntervalSeconds);
            _autoSaveTimer.Start();
        }
    }

    private bool IsTabMarkedDirty(Guid noteId)
    {
        foreach (var tab in _tabManager.Tabs)
        {
            if (tab.NoteId == noteId) return tab.IsDirty;
        }
        return false;
    }

    // =========================================================================
    //  ENGINE CALLBACKS
    // =========================================================================

    private void OnEngineSceneChanged(int pageIdx)
    {
        if (_isClosing) return;
        SetActivePaneTarget(SplitPaneTarget.Primary);
        _dirtyPages.MarkDirty(pageIdx);
        MarkDirty();
        RefreshUndoRedoButtons();
        ScheduleThumbnailRefresh(pageIdx);
    }

    private void OnSecondaryEngineSceneChanged(int pageIdx)
    {
        if (_isClosing || !_tabManager.IsSplitEnabled) return;
        SetActivePaneTarget(SplitPaneTarget.Secondary);
        _secondaryDirtyPages.MarkDirty(pageIdx);
        MarkSecondaryDirty();
        RefreshSecondaryUndoRedoButtons();
    }

    private async void OnEngineActivePageChanged(int pageIdx)
    {
        if (_isClosing || pageIdx < 0 || pageIdx >= _pages.Count) return;
        _currentPageIndex = pageIdx;
        UpdateHeaderUi();
        RefreshPagesSidebarHighlight();
        SyncPaperPopupState();
        await EnsureVisiblePdfBackgroundsAsync(pageIdx);
    }

    private async void OnSecondaryEngineActivePageChanged(int pageIdx)
    {
        if (_isClosing || !_tabManager.IsSplitEnabled || pageIdx < 0 || pageIdx >= _secondaryPages.Count) return;
        _secondaryCurrentPageIndex = pageIdx;
        UpdateSecondaryHeaderUi();
        await EnsureSecondaryVisiblePdfBackgroundsAsync(pageIdx);
    }

    private void OnEngineZoomChanged(float zoom)
    {
        if (_isClosing) return;
        // Smoothly auto-hide Pages Sidebar when zooming in closer, and auto-show when zooming back out
        if (zoom > 1.12f && _pagesPaneVisible)
        {
            _pagesPaneVisible = false;
            UiMotion.AnimateSidebarVisibility(PagesSidebarBorder, show: false, expandedWidth: 206);
            ButtonMotion.SetIsActive(BtnPagesPane, false);
        }
        else if (zoom <= 1.02f && !_pagesPaneVisible)
        {
            _pagesPaneVisible = true;
            UiMotion.AnimateSidebarVisibility(PagesSidebarBorder, show: true, expandedWidth: 206);
            ButtonMotion.SetIsActive(BtnPagesPane, true);
            RefreshPagesSidebarHighlight();
            if (_pendingThumbPageIdx >= 0)
            {
                ScheduleThumbnailRefresh(_pendingThumbPageIdx);
            }
        }
    }

    private PageModel CreateNextAutoAppendPage(IReadOnlyList<PageModel> existingPages)
    {
        var lastPage = existingPages.Count > 0 ? existingPages[^1] : null;
        bool lastIsPdf = lastPage?.Entities.OfType<PdfPageEntity>().Any() == true;

        PaperConfig nextPaper = lastPage is null
            ? new PaperConfig(Pattern: PaperPattern.MathGrid, Standard: ParsePageStandard(_appSettings.PageSizeStandard))
            : lastIsPdf
                ? new PaperConfig(
                    Pattern: PaperPattern.MathGrid,
                    Standard: ParsePageStandard(_appSettings.PageSizeStandard),
                    IsLandscape: lastPage.Paper.IsLandscape,
                    BackgroundHex: "#FDFCFA",
                    CustomWidthPx: lastPage.Paper.CustomWidthPx,
                    CustomHeightPx: lastPage.Paper.CustomHeightPx)
                : lastPage.Paper;

        var nextPage = new PageModel { Paper = nextPaper };
        nextPage.Layers.Add(new LayerNode { Name = "Ink Layer", Order = 0 });
        return nextPage;
    }

    private async void OnAutoAppendPageRequested()
    {
        if (_isClosing || _isAppendingPage || _manifest is null) return;
        var now = DateTime.UtcNow;
        if ((now - _lastAutoAppendUtc).TotalMilliseconds < 650) return;

        _isAppendingPage = true;
        _lastAutoAppendUtc = now;
        try
        {
            var nextPage = CreateNextAutoAppendPage(_pages);
            _pages.Add(nextPage);
            _manifest.PageOrder.Add(nextPage.Id);

            InkHost.AppendPage(nextPage.Paper);
            AddPageSidebarRow(_pages.Count - 1);
            UpdateSinglePageThumbnailVisual(_pages.Count - 1);
            UpdateHeaderUi();
            RefreshPagesSidebarHighlight();
            _dirtyPages.MarkDirty(_pages.Count - 1);
            MarkDirty();
            await SaveCurrentNoteAsync();
        }
        finally
        {
            _isAppendingPage = false;
        }
    }

    private async void OnSecondaryAutoAppendPageRequested()
    {
        if (_isClosing || !_tabManager.IsSplitEnabled || _secondaryIsAppendingPage || _secondaryManifest is null) return;
        var now = DateTime.UtcNow;
        if ((now - _lastSecondaryAutoAppendUtc).TotalMilliseconds < 650) return;

        _secondaryIsAppendingPage = true;
        _lastSecondaryAutoAppendUtc = now;
        try
        {
            var nextPage = CreateNextAutoAppendPage(_secondaryPages);
            _secondaryPages.Add(nextPage);
            _secondaryManifest.PageOrder.Add(nextPage.Id);

            SecondaryInkHost.AppendPage(nextPage.Paper);
            UpdateSecondaryHeaderUi();
            _secondaryDirtyPages.MarkDirty(_secondaryPages.Count - 1);
            MarkSecondaryDirty();
            await SaveSecondaryNoteAsync();
        }
        finally
        {
            _secondaryIsAppendingPage = false;
        }
    }

    private void OnTextInsertRequestedForPane(TextInsertRequest req, bool forSecondary)
    {
        if (_isClosing) return;
        if (forSecondary)
        {
            if (!_tabManager.IsSplitEnabled) return;
            SetActivePaneTarget(SplitPaneTarget.Secondary);
        }
        else
        {
            SetActivePaneTarget(SplitPaneTarget.Primary);
        }

        _pendingTextForSecondary = forSecondary;
        _pendingTextRequest = req;
        TextInputPopup.PlacementTarget = forSecondary ? SecondaryInkHost : InkHost;
        var dpi = VisualTreeHelper.GetDpi(this);
        TextInputPopup.HorizontalOffset = Math.Max(8, req.ScreenX / dpi.DpiScaleX);
        TextInputPopup.VerticalOffset = Math.Max(8, req.ScreenY / dpi.DpiScaleY);
        InlineTextBox.Text = string.Empty;
        TextInputPopup.IsOpen = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (_isClosing) return;
            InlineTextBox.Focus();
            Keyboard.Focus(InlineTextBox);
        });
    }

    private void OnInlineTextKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitInlineText();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            TextInputPopup.IsOpen = false;
            _pendingTextRequest = null;
            _pendingTextForSecondary = false;
            e.Handled = true;
        }
    }

    private void OnCommitInlineTextClick(object sender, RoutedEventArgs e) => CommitInlineText();

    private void CommitInlineText()
    {
        if (_pendingTextRequest is { } req && !string.IsNullOrWhiteSpace(InlineTextBox.Text))
        {
            string text = InlineTextBox.Text.Trim();
            if (_pendingTextForSecondary && _tabManager.IsSplitEnabled && SecondaryInkHost.IsEngineReady)
            {
                SecondaryInkHost.AddText(req.PageIndex, req.LocalX, req.LocalY, 20f, text);
                _secondaryDirtyPages.MarkDirty(req.PageIndex);
                MarkSecondaryDirty();
                RefreshSecondaryUndoRedoButtons();
            }
            else
            {
                InkHost.AddText(req.PageIndex, req.LocalX, req.LocalY, 20f, text);
                _dirtyPages.MarkDirty(req.PageIndex);
                MarkDirty();
                RefreshUndoRedoButtons();
            }
        }
        TextInputPopup.IsOpen = false;
        _pendingTextRequest = null;
        _pendingTextForSecondary = false;
        FocusCanvasDelayed();
    }

    // =========================================================================
    //  SYNCHRONIZED TOOL STATE MACHINE (INK / ERASER / SHAPE / SELECT / LASERPOINT)
    // =========================================================================

    private void SetActiveToolMode(V2ToolMode nextTool)
    {
        if (_activeTool == V2ToolMode.Laserpoint && nextTool != V2ToolMode.Laserpoint)
        {
            InkHost.ClearLaserStrokes();
            if (SecondaryInkHost.IsEngineReady)
                SecondaryInkHost.ClearLaserStrokes();
        }
        if (!IsSelectMode(nextTool) && IsSelectMode(_activeTool))
        {
            InkHost.ClearSelection();
            if (SecondaryInkHost.IsEngineReady)
                SecondaryInkHost.ClearSelection();
        }

        _activeTool = nextTool;
        SyncUiFromState();
        ApplyToolsToEngine();
    }

    private static bool IsSelectMode(V2ToolMode mode) => mode is V2ToolMode.SelectLasso or V2ToolMode.SelectRect;

    private void ApplyToolsToEngine()
    {
        ApplyToolsToHost(InkHost);
        if (_tabManager.IsSplitEnabled)
        {
            ApplyToolsToHost(SecondaryInkHost);
        }
    }

    private void ApplyToolsToHost(InkCanvasHost host)
    {
        if (!host.IsEngineReady) return;
        host.SetPen(ActivePen);
        host.SetTool(_activeTool, _eraserRadiusPx, _eraserWholeStroke);
        if (_activeTool == V2ToolMode.Shape)
        {
            host.SetShapeMode(_activeShapeKind, _activeShapeFilled);
        }
        host.SetRulerVisible(_rulerVisible);
    }

    private void SyncUiFromState()
    {
        _suppressUiEvents = true;
        try
        {
            RefreshPenPresetVisuals();

            var pen = ActivePen;
            WidthBadgeText.Text = $"{pen.WidthMm:0.0}mm";
            OpacityBadgeText.Text = $"{pen.Opacity * 100.0:0}%";
            ButtonMotion.SetIsActive(BtnPenModeWidth, !_penSliderOpacityMode);
            ButtonMotion.SetIsActive(BtnPenModeOpacity, _penSliderOpacityMode);
            SyncUnifiedPenSliderRangeAndValue(animateThumb: PenPopup.IsOpen);
            UpdatePenStrokePreview(animate: PenPopup.IsOpen);

            Button[] nibBtns = [BtnNibBallpoint, BtnNibPencil, BtnNibCalligraphy, BtnNibHlRound, BtnNibHlChisel];
            foreach (var b in nibBtns)
            {
                string tag = b.Tag as string ?? string.Empty;
                bool match = string.Equals(tag, pen.Kind.ToString(), StringComparison.Ordinal)
                    || (tag == "Calligraphy" && pen.Kind == PenKind.Fountain);
                ButtonMotion.SetIsActive(b, match);
            }

            bool matchedPresetSwatch = false;
            foreach (Button sw in ColorSwatchesPanel.Children)
            {
                if (ReferenceEquals(sw, _rainbowCustomColorBtn)) continue;
                bool sel = string.Equals(sw.Tag as string, pen.ColorHex, StringComparison.OrdinalIgnoreCase);
                if (sel) matchedPresetSwatch = true;
                ButtonMotion.SetIsActive(sw, sel);
            }
            if (_rainbowCustomColorBtn is not null)
            {
                ButtonMotion.SetIsActive(_rainbowCustomColorBtn, !matchedPresetSwatch);
            }

            ButtonMotion.SetIsActive(BtnPagesPane, _pagesPaneVisible);
            ButtonMotion.SetIsActive(BtnRuler, _rulerVisible);
            ButtonMotion.SetIsActive(BtnInk, _activeTool == V2ToolMode.Pen);
            ButtonMotion.SetIsActive(BtnShapes, _activeTool is V2ToolMode.Shape or V2ToolMode.Text);
            ButtonMotion.SetIsActive(BtnEraser, _activeTool is V2ToolMode.EraserWhole or V2ToolMode.EraserPrecision);
            ButtonMotion.SetIsActive(BtnSelect, IsSelectMode(_activeTool));
            ButtonMotion.SetIsActive(BtnLaserpoint, _activeTool == V2ToolMode.Laserpoint);

            foreach (var sb in _shapeGridButtons)
            {
                if (sb.Tag is ShapeGridDescriptor d)
                {
                    bool active = d.IsText
                        ? _activeTool == V2ToolMode.Text
                        : (_activeTool == V2ToolMode.Shape && d.Kind == _activeShapeKind && d.Filled == _activeShapeFilled);
                    ButtonMotion.SetIsActive(sb, active);
                }
            }

            ButtonMotion.SetIsActive(BtnEraserStrokeMode, _eraserWholeStroke);
            ButtonMotion.SetIsActive(BtnEraserSegmentMode, !_eraserWholeStroke);
            EraserRadiusSlider.Value = Math.Clamp(_eraserRadiusPx, EraserRadiusSlider.Minimum, EraserRadiusSlider.Maximum);
            EraserRadiusText.Text = $"{_eraserRadiusPx:0}";

            ButtonMotion.SetIsActive(BtnSelectLassoMode, _selectLasso);
            ButtonMotion.SetIsActive(BtnSelectRectMode, !_selectLasso);

            SyncPaperPopupState();
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void SyncPaperPopupState()
    {
        if (_pages.Count == 0) return;
        int idx = Math.Clamp(_currentPageIndex, 0, _pages.Count - 1);
        var paper = _pages[idx].Paper;

        bool prevSuppress = _suppressUiEvents;
        _suppressUiEvents = true;
        try
        {
            HideBorderLinesCheck.IsChecked = paper.LineOpacity <= 0.28f;
            ButtonMotion.SetIsActive(BtnPortrait, !paper.IsLandscape);
            ButtonMotion.SetIsActive(BtnLandscape, paper.IsLandscape);
            ButtonMotion.SetIsActive(BtnPagesPaneOn, _pagesPaneVisible);
            ButtonMotion.SetIsActive(BtnPagesPaneOff, !_pagesPaneVisible);

            foreach (var (tileBorder, preset) in _paperTiles)
            {
                bool match = preset.Pattern == paper.Pattern
                    && (preset.Pattern == PaperPattern.Blank
                        || Math.Abs(preset.SpacingMm - paper.LineSpacingMm) < 0.6f);
                tileBorder.BorderBrush = match
                    ? new SolidColorBrush(Color.FromRgb(11, 92, 173))
                    : new SolidColorBrush(Color.FromRgb(209, 213, 219));
                tileBorder.BorderThickness = new Thickness(match ? 2 : 1);
            }

            foreach (Button sw in PaperBgColorsPanel.Children)
            {
                if (sw.Tag is ValueTuple<string, bool> info)
                {
                    bool sel = paper.IsBlackPaper == info.Item2
                        && (!paper.IsBlackPaper
                            ? string.Equals(info.Item1, paper.BackgroundHex, StringComparison.OrdinalIgnoreCase)
                            : info.Item2);
                    ButtonMotion.SetIsActive(sw, sel);
                }
            }
        }
        finally
        {
            _suppressUiEvents = prevSuppress;
        }
    }

    private void UpdateHeaderUi()
    {
        if (_manifest is not null)
        {
            NoteTitleBox.Text = _manifest.Title;
            Title = $"{_manifest.Title} ({_currentPageIndex + 1}/{Math.Max(1, _pages.Count)}) — StitchInk v2";
        }
        PageCounterText.Text = $"({_currentPageIndex + 1}/{Math.Max(1, _pages.Count)})";
    }

    private void UpdateSecondaryHeaderUi()
    {
        SecondaryPageCounterText.Text = $"({_secondaryCurrentPageIndex + 1}/{Math.Max(1, _secondaryPages.Count)})";
    }

    private void RefreshUndoRedoButtons()
    {
        if (!InkHost.IsEngineReady) return;
        var stats = InkHost.GetTelemetry();
        UndoBtn.IsEnabled = stats.CanUndo != 0;
        RedoBtn.IsEnabled = stats.CanRedo != 0;
    }

    private void RefreshSecondaryUndoRedoButtons()
    {
        if (!_tabManager.IsSplitEnabled || !SecondaryInkHost.IsEngineReady)
        {
            BtnSecondaryUndo.IsEnabled = false;
            BtnSecondaryRedo.IsEnabled = false;
            return;
        }
        var stats = SecondaryInkHost.GetTelemetry();
        BtnSecondaryUndo.IsEnabled = stats.CanUndo != 0;
        BtnSecondaryRedo.IsEnabled = stats.CanRedo != 0;
    }

    // =========================================================================
    //  SIDEBAR & TOOLBAR ACTIONS
    // =========================================================================

    private void OnToggleSidebarPopup(object sender, RoutedEventArgs e)
    {
        bool willOpen = !SidebarPopup.IsOpen && !WasJustClosedOnTarget(SidebarPopup);
        CloseDismissiblePopups(except: SidebarPopup);
        SidebarPopup.IsOpen = willOpen;
    }

    private void OnToggleActionsPopup(object sender, RoutedEventArgs e)
    {
        SidebarPopup.IsOpen = false;
        ActionsPopup.IsOpen = !ActionsPopup.IsOpen;
    }

    private void OnSidebarSettingsClick(object sender, RoutedEventArgs e)
    {
        SidebarPopup.IsOpen = false;
        CloseDismissiblePopups(except: SettingsPopup);
        SyncSettingsPopupUi();
        SettingsPopup.IsOpen = true;
    }

    private void OnCloseSettingsClick(object sender, RoutedEventArgs e)
    {
        SettingsPopup.IsOpen = false;
        FocusCanvasDelayed();
    }

    private static PaperStandard ParsePageStandard(string? value) => value?.Trim() switch
    {
        "A2" => PaperStandard.A2,
        "A3" => PaperStandard.A3,
        "A4" => PaperStandard.A4,
        "A5" => PaperStandard.A5,
        "Letter" => PaperStandard.Letter,
        "Infinite" => PaperStandard.Infinite,
        _ => PaperStandard.A4
    };

    private string ResolveWorkspaceRoot(AppSettings settings)
    {
        string fallback = IOPath.Combine(_appDataRoot, "Workspaces");
        return settings.SaveLocation switch
        {
            SaveLocationKind.DocumentsFolder => IOPath.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "StitchInk"),
            SaveLocationKind.CustomFolder when !string.IsNullOrWhiteSpace(settings.CustomSaveFolder) =>
                settings.CustomSaveFolder!,
            _ => fallback
        };
    }

    private void SyncSettingsPopupUi()
    {
        bool prevSuppress = _suppressUiEvents;
        _suppressUiEvents = true;
        try
        {
            SelectComboByTag(SettingsPageSizeCombo, _appSettings.PageSizeStandard);
            SelectComboByTag(SettingsSaveLocationCombo, _appSettings.SaveLocation.ToString());
            SelectComboByTag(SettingsInputModeCombo, _appSettings.InputMode.ToString());

            if (_appSettings.SaveLocation == SaveLocationKind.CustomFolder
                && !string.IsNullOrWhiteSpace(_appSettings.CustomSaveFolder))
            {
                SettingsSavePathHint.Text = _appSettings.CustomSaveFolder;
                SettingsSavePathHint.ToolTip = _appSettings.CustomSaveFolder;
                SettingsSavePathHint.Visibility = Visibility.Visible;
            }
            else if (_appSettings.SaveLocation == SaveLocationKind.DocumentsFolder)
            {
                string docsPath = ResolveWorkspaceRoot(_appSettings);
                SettingsSavePathHint.Text = docsPath;
                SettingsSavePathHint.ToolTip = docsPath;
                SettingsSavePathHint.Visibility = Visibility.Visible;
            }
            else
            {
                SettingsSavePathHint.Visibility = Visibility.Collapsed;
            }

            SettingsDefaultQualityToggle.IsChecked = _appSettings.DefaultQuality;
            SettingsAutoSaveToggle.IsChecked = _appSettings.AutoSaveEnabled;
            SettingsTitleBoxToggle.IsChecked = _appSettings.TitleBoxEnabled;
            SettingsPdfHighQualityToggle.IsChecked = _appSettings.PdfImportHighQuality;
            SettingsBackToPenToggle.IsChecked = _appSettings.BackToPenAfterErase;
            SettingsDoubleTapZoomToggle.IsChecked = _appSettings.DoubleTapZoomEnabled;
            SettingsAutoScrollToggle.IsChecked = _appSettings.AutoScrollLeftToRight;

            ButtonMotion.SetIsActive(BtnWritingFull, _appSettings.WritingArea == WritingAreaMode.Full);
            ButtonMotion.SetIsActive(BtnWritingBottom, _appSettings.WritingArea == WritingAreaMode.Bottom);
            ButtonMotion.SetIsActive(BtnWritingBottomGuard, _appSettings.WritingArea == WritingAreaMode.BottomWithPalmGuard);
            ButtonMotion.SetIsActive(BtnWritingTopGuard, _appSettings.WritingArea == WritingAreaMode.TopWithPalmGuard);
        }
        finally
        {
            _suppressUiEvents = prevSuppress;
        }
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item
                && string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private void PersistAndApplySettings(bool reloadPdfPages = false)
    {
        try
        {
            _settingsStore.Save(_appSettings);
        }
        catch
        {
            // Ignore transient settings write error
        }
        ApplyAppSettings(reloadPdfPages);
    }

    private void ApplyAppSettings(bool reloadPdfPages)
    {
        // 1. Auto-Save timer (10 sec idle)
        _autoSaveTimer.Interval = IdleDeferralPolicy.GetNormalAutoSaveInterval(_appSettings.AutoSaveIntervalSeconds);
        if (!_appSettings.AutoSaveEnabled)
        {
            _autoSaveTimer.Stop();
        }
        else if (_hasUnsavedChanges || (_tabManager.IsSplitEnabled && _secondaryHasUnsavedChanges))
        {
            _autoSaveTimer.Stop();
            _autoSaveTimer.Start();
        }

        // 2. Title box visibility
        NoteTitleBorder.Visibility = _appSettings.TitleBoxEnabled ? Visibility.Visible : Visibility.Collapsed;

        // 3. PDF Import & Save Quality
        bool pdfQualityChanged = _pdfService.HighQualityImport != _appSettings.PdfImportHighQuality;
        _pdfService.HighQualityImport = _appSettings.PdfImportHighQuality;
        _pdfService.DefaultSaveQuality = _appSettings.DefaultQuality;
        if (reloadPdfPages || pdfQualityChanged)
        {
            _pdfService.ClearRenderCache();
            _uploadedPdfPages.Clear();
            _ = EnsureVisiblePdfBackgroundsAsync(_currentPageIndex);
            if (_tabManager.IsSplitEnabled)
            {
                _secondaryUploadedPdfPages.Clear();
                _ = EnsureSecondaryVisiblePdfBackgroundsAsync(_secondaryCurrentPageIndex);
            }
        }

        // 4. Rust Canvas Interaction Settings
        ApplyInteractionSettingsToHost(InkHost);
        if (_tabManager.IsSplitEnabled)
        {
            ApplyInteractionSettingsToHost(SecondaryInkHost);
        }
    }

    private void ApplyInteractionSettingsToHost(InkCanvasHost host)
    {
        if (!host.IsEngineReady) return;
        host.SetInteractionSettings(
            _appSettings.BackToPenAfterErase,
            _appSettings.DoubleTapZoomEnabled,
            (uint)_appSettings.WritingArea,
            _appSettings.AutoScrollLeftToRight,
            (uint)_appSettings.InputMode);
    }

    private void OnSettingsPageSizeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || !IsLoaded) return;
        if (SettingsPageSizeCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string stdTag)
            return;

        var standard = ParsePageStandard(stdTag);
        _appSettings = _appSettings with { PageSizeStandard = standard.ToString() };
        PersistAndApplySettings();

        // Apply selected Page Size to all non-PDF pages of the active note
        bool anyChanged = false;
        for (int i = 0; i < _pages.Count; i++)
        {
            bool isPdf = _pages[i].Entities.OfType<PdfPageEntity>().Any();
            if (isPdf) continue;

            var cur = _pages[i].Paper;
            if (cur.Standard == standard && cur.CustomWidthPx is null && cur.CustomHeightPx is null)
                continue;

            _pages[i].Paper = cur with
            {
                Standard = standard,
                CustomWidthPx = null,
                CustomHeightPx = null
            };
            InkHost.SetPagePaper(i, _pages[i].Paper);
            UpdateSinglePageThumbnailVisual(i);
            _dirtyPages.MarkDirty(i);
            anyChanged = true;
        }

        if (anyChanged)
        {
            int activeIdx = Math.Clamp(_currentPageIndex, 0, _pages.Count - 1);
            InkHost.ScrollToPage(activeIdx);
            MarkDirty();
        }
    }

    private async void OnSettingsSaveLocationChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || !IsLoaded) return;
        if (SettingsSaveLocationCombo.SelectedItem is not ComboBoxItem item
            || item.Tag is not string tag
            || !Enum.TryParse<SaveLocationKind>(tag, out var nextLoc))
        {
            return;
        }

        string? nextCustomFolder = _appSettings.CustomSaveFolder;
        if (nextLoc == SaveLocationKind.CustomFolder)
        {
            _suppressSettingsDismissForDialog = true;
            try
            {
                var dlg = new OpenFolderDialog
                {
                    Title = "Chọn thư mục lưu ghi chú StitchInk",
                    InitialDirectory = Directory.Exists(nextCustomFolder) ? nextCustomFolder : _workspaceRoot
                };
                if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FolderName))
                {
                    SyncSettingsPopupUi();
                    return;
                }
                nextCustomFolder = dlg.FolderName;
            }
            finally
            {
                _suppressSettingsDismissForDialog = false;
            }
        }

        _appSettings = _appSettings with
        {
            SaveLocation = nextLoc,
            CustomSaveFolder = nextCustomFolder
        };
        string newRoot = ResolveWorkspaceRoot(_appSettings);
        try
        {
            Directory.CreateDirectory(newRoot);
            _workspaceRoot = newRoot;
            BrowseScreen.Initialize(_catalogDb, _workspaceRoot, _pdfService);
            if (_manifest is not null)
            {
                string targetBundle = IOPath.Combine(_workspaceRoot, $"{_manifest.Id:N}.inknote");
                _store = new DocumentBundleStore(targetBundle);
                _store.EnsureStructure();
                _dirtyPages.MarkAllDirty(_pages.Count);
                _hasUnsavedChanges = true;
                await SaveCurrentNoteAsync();
            }
            if (_tabManager.IsSplitEnabled && _secondaryManifest is not null)
            {
                string secBundle = IOPath.Combine(_workspaceRoot, $"{_secondaryManifest.Id:N}.inknote");
                _secondaryStore = new DocumentBundleStore(secBundle);
                _secondaryStore.EnsureStructure();
                _secondaryDirtyPages.MarkAllDirty(_secondaryPages.Count);
                _secondaryHasUnsavedChanges = true;
                await SaveSecondaryNoteAsync();
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Không thể chuyển thư mục lưu:\n{ex.Message}", "Settings — StitchInk v2",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        PersistAndApplySettings();
        SyncSettingsPopupUi();
    }

    private void OnSettingsToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || !IsLoaded) return;

        bool prevPdfHq = _appSettings.PdfImportHighQuality;
        _appSettings = _appSettings with
        {
            DefaultQuality = SettingsDefaultQualityToggle.IsChecked == true,
            AutoSaveEnabled = SettingsAutoSaveToggle.IsChecked == true,
            TitleBoxEnabled = SettingsTitleBoxToggle.IsChecked == true,
            PdfImportHighQuality = SettingsPdfHighQualityToggle.IsChecked == true,
            BackToPenAfterErase = SettingsBackToPenToggle.IsChecked == true,
            DoubleTapZoomEnabled = SettingsDoubleTapZoomToggle.IsChecked == true,
            AutoScrollLeftToRight = SettingsAutoScrollToggle.IsChecked == true
        };

        PersistAndApplySettings(reloadPdfPages: prevPdfHq != _appSettings.PdfImportHighQuality);
    }

    private void OnSelectWritingAreaClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string tag || !Enum.TryParse<WritingAreaMode>(tag, out var mode))
            return;

        _appSettings = _appSettings with { WritingArea = mode };
        PersistAndApplySettings();
        SyncSettingsPopupUi();
    }

    private void OnSettingsInputModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || !IsLoaded) return;
        if (SettingsInputModeCombo.SelectedItem is not ComboBoxItem item
            || item.Tag is not string tag
            || !Enum.TryParse<CanvasInputMode>(tag, out var mode))
        {
            return;
        }

        _appSettings = _appSettings with { InputMode = mode };
        PersistAndApplySettings();
    }

    private void OnEngineEraseCompleted()
    {
        if (_isClosing) return;
        if (_appSettings.BackToPenAfterErase
            && _activeTool is V2ToolMode.EraserWhole or V2ToolMode.EraserPrecision)
        {
            SetActiveToolMode(V2ToolMode.Pen);
        }
    }

    private void OnToggleFullScreenClick(object sender, RoutedEventArgs e)
    {
        SidebarPopup.IsOpen = false;
        ToggleFullScreen();
        FocusCanvasDelayed();
    }

    private void ToggleFullScreen()
    {
        if (!_isFullScreen)
        {
            _savedWindowStyle = WindowStyle;
            _savedWindowState = WindowState;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
            _isFullScreen = true;
        }
        else
        {
            WindowStyle = _savedWindowStyle;
            WindowState = _savedWindowState;
            _isFullScreen = false;
        }
    }

    private void OnHelpClick(object sender, RoutedEventArgs e)
    {
        SidebarPopup.IsOpen = false;
        MessageBox.Show(
            this,
            "Phím tắt & Tính năng StitchInk v2:\n\n" +
            "• I : Bút viết (Ink)\n" +
            "• E : Tẩy (mặc định Tẩy cả nét, nhấn lại mở cài đặt Tẩy đoạn)\n" +
            "• S : Chọn vùng (Lasso / Hình chữ nhật, kéo để di chuyển, Del để xóa)\n" +
            "• L : Laserpoint (viết nháp bằng màu/nét bút, đổi tool sẽ tự xóa)\n" +
            "• Ctrl+Z / Ctrl+Y : Hoàn tác / Làm lại\n" +
            "• Ctrl+S : Lưu ghi chú   • Ctrl+0 : Zoom 100%   • F11 : Toàn màn hình\n" +
            "• Đầu tẩy hoặc nút thân bút tự động chuyển Tẩy tức thì không cần nhấc bút.",
            "Hướng dẫn nhanh — StitchInk v2",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
        FocusCanvasDelayed();
    }

    private void OnTogglePageJumpPopup(object sender, RoutedEventArgs e)
    {
        ActionsPopup.IsOpen = false;
        PageJumpListPanel.Children.Clear();
        var itemStyle = (Style)Application.Current.FindResource("PopupMenuBtn");
        for (int i = 0; i < _pages.Count; i++)
        {
            int targetIdx = i;
            bool hasPdf = _pages[i].Entities.OfType<PdfPageEntity>().Any();
            var btn = new Button
            {
                Style = itemStyle,
                Content = hasPdf ? $"Trang {i + 1}  (PDF)" : $"Trang {i + 1}"
            };
            ButtonMotion.SetIsActive(btn, i == _currentPageIndex);
            btn.Click += (_, _) =>
            {
                PageJumpPopup.IsOpen = false;
                InkHost.ScrollToPage(targetIdx);
                FocusCanvasDelayed();
            };
            PageJumpListPanel.Children.Add(btn);
        }
        PageJumpPopup.IsOpen = true;
    }

    private void OnTogglePagesPaneClick(object sender, RoutedEventArgs e)
    {
        CloseDismissiblePopups(except: PaperPopup);
        _pagesPaneVisible = !_pagesPaneVisible;
        UiMotion.AnimateSidebarVisibility(PagesSidebarBorder, _pagesPaneVisible, expandedWidth: 206);
        ButtonMotion.SetIsActive(BtnPagesPane, _pagesPaneVisible);
        if (_pagesPaneVisible && _pendingThumbPageIdx >= 0)
        {
            ScheduleThumbnailRefresh(_pendingThumbPageIdx);
        }
        FocusCanvasDelayed();
    }

    private void OnTogglePaperPopup(object sender, RoutedEventArgs e)
    {
        bool willOpen = !PaperPopup.IsOpen && !WasJustClosedOnTarget(PaperPopup);
        CloseDismissiblePopups(except: PaperPopup);
        if (willOpen) SyncPaperPopupState();
        PaperPopup.IsOpen = willOpen;
    }

    private void OnToggleShapesPopup(object sender, RoutedEventArgs e)
    {
        bool willOpen = !ShapesPopup.IsOpen && !WasJustClosedOnTarget(ShapesPopup);
        CloseDismissiblePopups(except: ShapesPopup);
        ShapesPopup.IsOpen = willOpen;
    }

    private void OnToggleRulerClick(object sender, RoutedEventArgs e)
    {
        CloseDismissiblePopups();
        _rulerVisible = !_rulerVisible;
        InkHost.SetRulerVisible(_rulerVisible);
        if (_tabManager.IsSplitEnabled && SecondaryInkHost.IsEngineReady)
        {
            SecondaryInkHost.SetRulerVisible(_rulerVisible);
        }
        SyncUiFromState();
        FocusCanvasDelayed();
    }

    private void OnSelectInkClick(object sender, RoutedEventArgs e)
    {
        CloseDismissiblePopups();
        SetActiveToolMode(V2ToolMode.Pen);
        FocusCanvasDelayed();
    }

    private void OnEraserButtonClick(object sender, RoutedEventArgs e)
    {
        bool alreadyErasing = _activeTool is V2ToolMode.EraserWhole or V2ToolMode.EraserPrecision;
        var next = _eraserWholeStroke ? V2ToolMode.EraserWhole : V2ToolMode.EraserPrecision;
        SetActiveToolMode(next);

        if (alreadyErasing)
        {
            bool willOpen = !EraserPopup.IsOpen && !WasJustClosedOnTarget(EraserPopup);
            CloseDismissiblePopups(except: EraserPopup);
            EraserPopup.IsOpen = willOpen;
        }
        else
        {
            _lastClosedOnTargetPopup = null;
            CloseDismissiblePopups();
            FocusCanvasDelayed();
        }
    }

    private void OnSelectEraserStrokeMode(object sender, RoutedEventArgs e)
    {
        _eraserWholeStroke = true;
        SetActiveToolMode(V2ToolMode.EraserWhole);
        EraserPopup.IsOpen = false;
    }

    private void OnSelectEraserSegmentMode(object sender, RoutedEventArgs e)
    {
        _eraserWholeStroke = false;
        SetActiveToolMode(V2ToolMode.EraserPrecision);
        EraserPopup.IsOpen = false;
    }

    private void OnEraserRadiusChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents || !IsLoaded) return;
        _eraserRadiusPx = (float)e.NewValue;
        EraserRadiusText.Text = $"{_eraserRadiusPx:0}";
        InkHost.SetTool(_activeTool, _eraserRadiusPx, _eraserWholeStroke);
        if (_tabManager.IsSplitEnabled && SecondaryInkHost.IsEngineReady)
        {
            SecondaryInkHost.SetTool(_activeTool, _eraserRadiusPx, _eraserWholeStroke);
        }
    }

    private void OnSelectButtonClick(object sender, RoutedEventArgs e)
    {
        bool alreadySelecting = IsSelectMode(_activeTool);
        var next = _selectLasso ? V2ToolMode.SelectLasso : V2ToolMode.SelectRect;
        SetActiveToolMode(next);

        if (alreadySelecting)
        {
            bool willOpen = !SelectPopup.IsOpen && !WasJustClosedOnTarget(SelectPopup);
            CloseDismissiblePopups(except: SelectPopup);
            SelectPopup.IsOpen = willOpen;
        }
        else
        {
            _lastClosedOnTargetPopup = null;
            CloseDismissiblePopups();
            FocusCanvasDelayed();
        }
    }

    private void OnSelectLassoMode(object sender, RoutedEventArgs e)
    {
        _selectLasso = true;
        SetActiveToolMode(V2ToolMode.SelectLasso);
        SelectPopup.IsOpen = false;
    }

    private void OnSelectRectMode(object sender, RoutedEventArgs e)
    {
        _selectLasso = false;
        SetActiveToolMode(V2ToolMode.SelectRect);
        SelectPopup.IsOpen = false;
    }

    private bool IsSelectionInSecondary =>
        _tabManager.IsSplitEnabled && _secondaryHasActiveSelection && SecondaryInkHost.IsEngineReady;

    private void MarkPanePageDirty(bool secondary, int pageIdx, bool refreshThumbnail = true)
    {
        if (secondary)
        {
            _secondaryDirtyPages.MarkDirty(pageIdx);
            MarkSecondaryDirty();
            RefreshSecondaryUndoRedoButtons();
        }
        else
        {
            _dirtyPages.MarkDirty(pageIdx);
            MarkDirty();
            RefreshUndoRedoButtons();
            if (refreshThumbnail)
                ScheduleThumbnailRefresh(pageIdx);
        }
    }

    private void DeleteSelectionOnActiveSelectionPane()
    {
        bool secondary = IsSelectionInSecondary;
        var host = secondary ? SecondaryInkHost : InkHost;
        int pageIdx = secondary ? _secondaryCurrentPageIndex : _currentPageIndex;
        host.DeleteSelection();
        MarkPanePageDirty(secondary, pageIdx);
    }

    private void OnDeleteSelectionClick(object sender, RoutedEventArgs e)
    {
        SelectPopup.IsOpen = false;
        DeleteSelectionOnActiveSelectionPane();
    }

    private void OnClearSelectionClick(object sender, RoutedEventArgs e)
    {
        SelectPopup.IsOpen = false;
        InkHost.ClearSelection();
        if (SecondaryInkHost.IsEngineReady)
            SecondaryInkHost.ClearSelection();
    }

    private void OnEngineSelectionChanged(bool hasSelection, int count) =>
        UpdatePaneSelectionState(isSecondary: false, hasSelection);

    private void OnSecondaryEngineSelectionChanged(bool hasSelection, int count) =>
        UpdatePaneSelectionState(isSecondary: true, hasSelection);

    private void ClearPaneSelection(bool isSecondary)
    {
        UpdatePaneSelectionState(isSecondary, hasSelection: false);
        var host = isSecondary ? SecondaryInkHost : InkHost;
        if (host.IsEngineReady)
        {
            host.ClearSelection();
        }
    }

    private void UpdatePaneSelectionState(bool isSecondary, bool hasSelection)
    {
        if (_isClosing) return;
        bool prevAny = HasAnyActiveSelection;

        if (isSecondary)
        {
            _secondaryHasActiveSelection = _tabManager.IsSplitEnabled && hasSelection;
            if (_secondaryHasActiveSelection)
            {
                SetActivePaneTarget(SplitPaneTarget.Secondary);
                if (_primaryHasActiveSelection)
                {
                    _primaryHasActiveSelection = false;
                    if (InkHost.IsEngineReady)
                        InkHost.ClearSelection();
                }
            }
        }
        else
        {
            _primaryHasActiveSelection = hasSelection;
            if (hasSelection)
            {
                SetActivePaneTarget(SplitPaneTarget.Primary);
                if (_secondaryHasActiveSelection)
                {
                    _secondaryHasActiveSelection = false;
                    if (SecondaryInkHost.IsEngineReady)
                        SecondaryInkHost.ClearSelection();
                }
            }
        }

        bool nextAny = HasAnyActiveSelection;
        BtnSelPaste.IsEnabled = !string.IsNullOrWhiteSpace(_selectionClipboardJson);

        if (prevAny != nextAny)
        {
            if (nextAny)
                UiMotion.CrossFadeToolbar(SelectionTopToolbarBorder, NormalTopToolbarBorder, slideFromTop: true);
            else
                UiMotion.CrossFadeToolbar(NormalTopToolbarBorder, SelectionTopToolbarBorder, slideFromTop: false);
        }

        if (!nextAny)
        {
            RecognizePopup.IsOpen = false;
        }
    }

    private void OnSelectionDoneToInkClick(object sender, RoutedEventArgs e)
    {
        RecognizePopup.IsOpen = false;
        InkHost.ClearSelection();
        if (SecondaryInkHost.IsEngineReady)
            SecondaryInkHost.ClearSelection();
        SetActiveToolMode(V2ToolMode.Pen);
        FocusCanvasDelayed();
    }

    private void OnSelectionCutClick(object sender, RoutedEventArgs e)
    {
        if (!CopySelectionToClipboard()) return;
        DeleteSelectionOnActiveSelectionPane();
    }

    private void OnSelectionCopyClick(object sender, RoutedEventArgs e)
    {
        CopySelectionToClipboard();
    }

    private bool CopySelectionToClipboard()
    {
        string json = SelectionInkHost.ExportSelectionJson();
        var dto = InkEngineDtos.DeserializePayload(json);
        int total = (dto.Strokes?.Count ?? 0) + (dto.Shapes?.Count ?? 0) + (dto.Texts?.Count ?? 0);
        if (total == 0) return false;

        _selectionClipboardJson = json;
        _pasteCountSinceCopy = 0;
        BtnSelPaste.IsEnabled = true;

        var textPieces = dto.Texts?.Where(t => !string.IsNullOrWhiteSpace(t.Text)).Select(t => t.Text).ToList();
        if (textPieces is { Count: > 0 })
        {
            try { Clipboard.SetText(string.Join(Environment.NewLine, textPieces)); } catch { }
        }
        return true;
    }

    private void OnSelectionPasteClick(object sender, RoutedEventArgs e)
    {
        PasteSelectionFromClipboard();
    }

    private void PasteSelectionFromClipboard()
    {
        if (string.IsNullOrWhiteSpace(_selectionClipboardJson)) return;
        bool targetSecondary = IsSecondaryPaneActive;
        var pages = targetSecondary ? _secondaryPages : _pages;
        if (pages.Count == 0) return;

        _pasteCountSinceCopy++;
        float offset = 24f * _pasteCountSinceCopy;
        int idx = Math.Clamp(targetSecondary ? _secondaryCurrentPageIndex : _currentPageIndex, 0, pages.Count - 1);
        var host = targetSecondary ? SecondaryInkHost : InkHost;
        host.PasteToPageJson(idx, _selectionClipboardJson, offset, offset);
        MarkPanePageDirty(targetSecondary, idx);
    }

    private void OnSelectionCloneClick(object sender, RoutedEventArgs e)
    {
        bool secondary = IsSelectionInSecondary;
        var host = secondary ? SecondaryInkHost : InkHost;
        int pageIdx = secondary ? _secondaryCurrentPageIndex : _currentPageIndex;
        host.CloneSelection(24f, 24f);
        MarkPanePageDirty(secondary, pageIdx);
    }

    private async void OnSelectionRecognizeClick(object sender, RoutedEventArgs e)
    {
        if (RecognizePopup.IsOpen || WasJustClosedOnTarget(RecognizePopup))
        {
            RecognizePopup.IsOpen = false;
            return;
        }

        CloseDismissiblePopups(except: RecognizePopup);
        var dto = InkEngineDtos.DeserializePayload(SelectionInkHost.ExportSelectionJson());
        _recognizeSourceStrokes = dto.Strokes ?? [];

        if (_recognizeSourceStrokes.Count == 0)
        {
            MessageBox.Show(this, "Vùng chọn chưa có nét chữ viết tay nào để nhận dạng.", "Recognize",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        RecognizeStatusText.Text = "Đang nhận dạng...";
        RecognizedResultBox.Text = string.Empty;
        RecognizeCandidatesPanel.Children.Clear();
        RecognizePopup.IsOpen = true;

        var outcome = await HandwritingRecognitionService.RecognizeStrokesAsync(_recognizeSourceStrokes);
        if (outcome.Succeeded)
        {
            RecognizeStatusText.Text = $"{_recognizeSourceStrokes.Count} nét";
            RecognizedResultBox.Text = outcome.Text;
            RecognizedResultBox.Focus();
            RecognizedResultBox.SelectAll();

            if (outcome.Candidates.Count > 1)
            {
                foreach (var cand in outcome.Candidates)
                {
                    var chip = new Button
                    {
                        Style = (Style)FindResource("StudioToolBtn"),
                        Content = cand,
                        Padding = new Thickness(8, 3, 8, 3),
                        Margin = new Thickness(0, 2, 5, 2),
                        FontSize = 11.5
                    };
                    chip.Click += (_, _) => RecognizedResultBox.Text = cand;
                    RecognizeCandidatesPanel.Children.Add(chip);
                }
            }
        }
        else
        {
            RecognizeStatusText.Text = "Không nhận dạng được";
            RecognizedResultBox.Text = outcome.ErrorMessage ?? "Không có kết quả.";
        }
    }

    private void OnCopyRecognizedTextClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(RecognizedResultBox.Text)) return;
        try { Clipboard.SetText(RecognizedResultBox.Text.Trim()); } catch { }
        RecognizeStatusText.Text = "Đã sao chép";
    }

    private void OnReplaceInkWithRecognizedTextClick(object sender, RoutedEventArgs e)
    {
        string text = RecognizedResultBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            RecognizePopup.IsOpen = false;
            return;
        }

        bool secondary = IsSelectionInSecondary;
        var host = secondary ? SecondaryInkHost : InkHost;
        int pageIdx = secondary ? _secondaryCurrentPageIndex : _currentPageIndex;

        var dto = InkEngineDtos.DeserializePayload(host.ExportSelectionJson());
        var strokes = dto.Strokes ?? [];
        float minX = 80f, minY = 80f, maxY = 120f;
        uint colorArgb = InkEngineDtos.HexToArgb(ActivePen.ColorHex);

        if (strokes.Count > 0)
        {
            minX = strokes.SelectMany(s => s.Points).Min(p => p.X);
            minY = strokes.SelectMany(s => s.Points).Min(p => p.Y);
            maxY = strokes.SelectMany(s => s.Points).Max(p => p.Y);
            colorArgb = strokes[0].ColorArgb;
        }

        float estFontSize = Math.Clamp((maxY - minY) * 0.62f, 15f, 36f);
        var nextTexts = new List<RustEngineTextDto>(dto.Texts ?? [])
        {
            new(Id: string.Empty, X: minX, Y: minY, FontSizePx: estFontSize, ColorArgb: colorArgb, Text: text)
        };

        var updated = new RustPagePayloadDto([], dto.Shapes ?? [], nextTexts);
        host.ReplaceSelectionJson(InkEngineDtos.SerializePayload(updated), selectInserted: false);
        RecognizePopup.IsOpen = false;
        MarkPanePageDirty(secondary, pageIdx);
    }

    private void OnLaserpointClick(object sender, RoutedEventArgs e)
    {
        CloseDismissiblePopups();
        SetActiveToolMode(V2ToolMode.Laserpoint);
        FocusCanvasDelayed();
    }

    private void OnSelectPenNib(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string tag || !Enum.TryParse<PenKind>(tag, out var kind))
            return;

        bool targetHl = kind is PenKind.HighlighterChisel or PenKind.HighlighterRound;
        bool prevHl = ActivePen.Kind is PenKind.HighlighterChisel or PenKind.HighlighterRound;
        float nextW = targetHl ? Math.Max(5.0f, ActivePen.WidthMm) : (prevHl ? 0.9f : ActivePen.WidthMm);
        float nextOp = targetHl ? Math.Min(0.55f, ActivePen.Opacity) : (prevHl ? 1.0f : ActivePen.Opacity);

        ActivePen = ActivePen with { Kind = kind, WidthMm = nextW, Opacity = nextOp };
        SetActiveToolMode(V2ToolMode.Pen);
    }

    private void OnSwatchClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string hex) return;
        ActivePen = ActivePen with { ColorHex = hex };
        // Keep Shape/Text/Laserpoint active if currently selected (Shape follows active pen color/width/opacity);
        // otherwise return to Ink (Pen).
        if (_activeTool is not (V2ToolMode.Shape or V2ToolMode.Text or V2ToolMode.Laserpoint))
        {
            _activeTool = V2ToolMode.Pen;
        }
        SyncUiFromState();
        ApplyToolsToEngine();
    }

    private void OnUnifiedPenSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents || !IsLoaded) return;

        if (_penSliderOpacityMode)
        {
            ActivePen = ActivePen with { Opacity = (float)(e.NewValue / 100.0) };
            OpacityBadgeText.Text = $"{e.NewValue:0}%";
        }
        else
        {
            ActivePen = ActivePen with { WidthMm = (float)e.NewValue };
            WidthBadgeText.Text = $"{ActivePen.WidthMm:0.0}mm";
            RefreshPenPresetVisuals();
        }

        UpdatePenStrokePreview(animate: true);
        InkHost.SetPen(ActivePen);
        if (_tabManager.IsSplitEnabled && SecondaryInkHost.IsEngineReady)
        {
            SecondaryInkHost.SetPen(ActivePen);
        }
    }

    private void OnSelectWidthSliderMode(object sender, RoutedEventArgs e)
    {
        if (!_penSliderOpacityMode) return;
        _penSliderOpacityMode = false;
        ButtonMotion.SetIsActive(BtnPenModeWidth, true);
        ButtonMotion.SetIsActive(BtnPenModeOpacity, false);
        SyncUnifiedPenSliderRangeAndValue(animateThumb: true);
    }

    private void OnSelectOpacitySliderMode(object sender, RoutedEventArgs e)
    {
        if (_penSliderOpacityMode) return;
        _penSliderOpacityMode = true;
        ButtonMotion.SetIsActive(BtnPenModeWidth, false);
        ButtonMotion.SetIsActive(BtnPenModeOpacity, true);
        SyncUnifiedPenSliderRangeAndValue(animateThumb: true);
    }

    private void SyncUnifiedPenSliderRangeAndValue(bool animateThumb)
    {
        bool prevSuppress = _suppressUiEvents;
        _suppressUiEvents = true;
        try
        {
            double targetVal;
            if (_penSliderOpacityMode)
            {
                PenUnifiedSlider.Minimum = 15.0;
                PenUnifiedSlider.Maximum = 100.0;
                targetVal = Math.Clamp(ActivePen.Opacity * 100.0, 15.0, 100.0);
            }
            else
            {
                PenUnifiedSlider.Minimum = 0.3;
                PenUnifiedSlider.Maximum = 12.0;
                targetVal = Math.Clamp(ActivePen.WidthMm, 0.3, 12.0);
            }

            if (animateThumb)
            {
                var anim = new DoubleAnimation(targetVal, TimeSpan.FromMilliseconds(180))
                {
                    EasingFunction = new QuinticEase { EasingMode = EasingMode.EaseOut },
                    FillBehavior = FillBehavior.Stop
                };
                anim.Completed += (_, _) =>
                {
                    bool s = _suppressUiEvents;
                    _suppressUiEvents = true;
                    PenUnifiedSlider.Value = targetVal;
                    _suppressUiEvents = s;
                };
                PenUnifiedSlider.BeginAnimation(System.Windows.Controls.Primitives.RangeBase.ValueProperty, anim);
            }
            else
            {
                PenUnifiedSlider.BeginAnimation(System.Windows.Controls.Primitives.RangeBase.ValueProperty, null);
                PenUnifiedSlider.Value = targetVal;
            }
        }
        finally
        {
            _suppressUiEvents = prevSuppress;
        }
    }

    private void OnToggleCustomColorBar(object sender, RoutedEventArgs e)
    {
        bool show = CustomColorBar.Visibility != Visibility.Visible;
        UiMotion.AnimateCollapsiblePanel(CustomColorBar, show);
    }

    private void OnCustomHueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents || !IsLoaded) return;
        Color c = ColorFromHue(e.NewValue);
        string hex = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        CustomHexText.Text = hex;
        ActivePen = ActivePen with { ColorHex = hex };
        if (_activeTool is not (V2ToolMode.Shape or V2ToolMode.Text or V2ToolMode.Laserpoint))
        {
            _activeTool = V2ToolMode.Pen;
        }
        SyncUiFromState();
        ApplyToolsToEngine();
    }

    private static Color ColorFromHue(double hueDeg)
    {
        double h = ((hueDeg % 360.0) + 360.0) % 360.0 / 60.0;
        double x = 1.0 - Math.Abs((h % 2.0) - 1.0);
        var (r, g, b) = h switch
        {
            < 1 => (1.0, x, 0.0),
            < 2 => (x, 1.0, 0.0),
            < 3 => (0.0, 1.0, x),
            < 4 => (0.0, x, 1.0),
            < 5 => (x, 0.0, 1.0),
            _ => (1.0, 0.0, x)
        };
        return Color.FromRgb((byte)Math.Round(r * 255), (byte)Math.Round(g * 255), (byte)Math.Round(b * 255));
    }

    private void UpdatePenStrokePreview(bool animate)
    {
        var pen = ActivePen;
        Color c = ParseColorOrDefault(pen.ColorHex, Colors.Black);
        double lum = 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B;
        Color backdrop = lum > 232 ? Color.FromRgb(30, 41, 59) : Color.FromArgb(0, 255, 255, 255);

        double targetThick = Math.Clamp(1.6 + pen.WidthMm * 1.95, 1.6, 25.0);
        double targetOpacity = Math.Clamp(pen.Opacity, 0.15, 1.0);

        PenLineCap cap = pen.Kind == PenKind.HighlighterChisel ? PenLineCap.Flat : PenLineCap.Round;
        PenStrokePreviewPath.StrokeStartLineCap = cap;
        PenStrokePreviewPath.StrokeEndLineCap = cap;

        var strokeBrush = PenStrokePreviewPath.Stroke as SolidColorBrush;
        if (strokeBrush is null || strokeBrush.IsFrozen)
        {
            strokeBrush = new SolidColorBrush(c);
            PenStrokePreviewPath.Stroke = strokeBrush;
        }

        if (animate)
        {
            var dur = TimeSpan.FromMilliseconds(140);
            var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
            PenStrokePreviewPath.BeginAnimation(Shape.StrokeThicknessProperty,
                new DoubleAnimation(targetThick, dur) { EasingFunction = ease });
            PenStrokePreviewPath.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(targetOpacity, dur) { EasingFunction = ease });
            strokeBrush.BeginAnimation(SolidColorBrush.ColorProperty,
                new ColorAnimation(c, dur) { EasingFunction = ease });
            UiMotion.AnimateBorderBackground(StrokePreviewHost, backdrop, 150);
        }
        else
        {
            PenStrokePreviewPath.BeginAnimation(Shape.StrokeThicknessProperty, null);
            PenStrokePreviewPath.BeginAnimation(UIElement.OpacityProperty, null);
            strokeBrush.BeginAnimation(SolidColorBrush.ColorProperty, null);
            PenStrokePreviewPath.StrokeThickness = targetThick;
            PenStrokePreviewPath.Opacity = targetOpacity;
            strokeBrush.Color = c;
            UiMotion.AnimateBorderBackground(StrokePreviewHost, backdrop, 100);
        }
    }

    private void OnSelectPaperPresetTile(PaperPresetDescriptor preset)
    {
        if (_pages.Count == 0) return;
        int idx = Math.Clamp(_currentPageIndex, 0, _pages.Count - 1);
        _pages[idx].Paper = _pages[idx].Paper with
        {
            Pattern = preset.Pattern,
            LineSpacingMm = preset.SpacingMm
        };
        InkHost.SetPagePaper(idx, _pages[idx].Paper);
        SyncPaperPopupState();
        UpdateSinglePageThumbnailVisual(idx);
        _dirtyPages.MarkDirty(idx);
        MarkDirty();
    }

    private void OnPortraitClick(object sender, RoutedEventArgs e) => SetPageOrientation(isLandscape: false);
    private void OnLandscapeClick(object sender, RoutedEventArgs e) => SetPageOrientation(isLandscape: true);

    private void SetPageOrientation(bool isLandscape)
    {
        if (_pages.Count == 0) return;

        bool anyChanged = false;
        for (int i = 0; i < _pages.Count; i++)
        {
            var cur = _pages[i].Paper;
            var (curW, curH) = cur.GetLogicalSize();
            bool currentlyLandscape = cur.CustomWidthPx is > 100f && cur.CustomHeightPx is > 100f
                ? curW > curH
                : cur.IsLandscape;

            if (cur.IsLandscape == isLandscape && currentlyLandscape == isLandscape)
                continue;

            float? nextCustomW = cur.CustomWidthPx;
            float? nextCustomH = cur.CustomHeightPx;
            if (nextCustomW is float cw && nextCustomH is float ch && cw > 100f && ch > 100f && currentlyLandscape != isLandscape)
            {
                (nextCustomW, nextCustomH) = (ch, cw);
            }

            _pages[i].Paper = cur with
            {
                IsLandscape = isLandscape,
                CustomWidthPx = nextCustomW,
                CustomHeightPx = nextCustomH
            };
            InkHost.SetPagePaper(i, _pages[i].Paper);
            UpdateSinglePageThumbnailVisual(i);
            _dirtyPages.MarkDirty(i);
            anyChanged = true;
        }

        if (!anyChanged) return;

        SyncPaperPopupState();
        int activeIdx = Math.Clamp(_currentPageIndex, 0, _pages.Count - 1);
        InkHost.ScrollToPage(activeIdx);
        MarkDirty();
    }

    private void OnToggleBgColorStrip(object sender, RoutedEventArgs e)
    {
        bool show = PaperBgColorsBar.Visibility != Visibility.Visible;
        UiMotion.AnimateCollapsiblePanel(PaperBgColorsBar, show);
        ButtonMotion.SetIsActive(BtnPaperBgColor, show);
    }

    private void OnSelectPaperBackgroundColor(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not ValueTuple<string, bool> info || _pages.Count == 0)
            return;
        int idx = Math.Clamp(_currentPageIndex, 0, _pages.Count - 1);
        _pages[idx].Paper = _pages[idx].Paper with
        {
            BackgroundHex = info.Item1,
            IsBlackPaper = info.Item2
        };
        InkHost.SetPagePaper(idx, _pages[idx].Paper);
        SyncPaperPopupState();
        UpdateSinglePageThumbnailVisual(idx);
        _dirtyPages.MarkDirty(idx);
        MarkDirty();
    }

    private void OnHideBorderLinesChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || !IsLoaded || _pages.Count == 0) return;
        int idx = Math.Clamp(_currentPageIndex, 0, _pages.Count - 1);
        bool hideBorders = HideBorderLinesCheck.IsChecked == true;
        _pages[idx].Paper = _pages[idx].Paper with { LineOpacity = hideBorders ? 0.25f : 0.35f };
        InkHost.SetPagePaper(idx, _pages[idx].Paper);
        UpdateSinglePageThumbnailVisual(idx);
        _dirtyPages.MarkDirty(idx);
        MarkDirty();
    }

    private void OnPagesPaneOnClick(object sender, RoutedEventArgs e)
    {
        if (!_pagesPaneVisible) OnTogglePagesPaneClick(sender, e);
        SyncPaperPopupState();
    }

    private void OnPagesPaneOffClick(object sender, RoutedEventArgs e)
    {
        if (_pagesPaneVisible) OnTogglePagesPaneClick(sender, e);
        SyncPaperPopupState();
    }

    private void OnResetZoomClick(object sender, RoutedEventArgs e)
    {
        PaperPopup.IsOpen = false;
        InkHost.ResetCamera();
        FocusCanvasDelayed();
    }

    private void UndoOnPane(bool secondary)
    {
        if (secondary)
        {
            if (!_tabManager.IsSplitEnabled || !SecondaryInkHost.IsEngineReady) return;
            SecondaryInkHost.Undo();
            MarkPanePageDirty(secondary: true, _secondaryCurrentPageIndex);
        }
        else
        {
            InkHost.Undo();
            MarkPanePageDirty(secondary: false, _currentPageIndex);
        }
    }

    private void RedoOnPane(bool secondary)
    {
        if (secondary)
        {
            if (!_tabManager.IsSplitEnabled || !SecondaryInkHost.IsEngineReady) return;
            SecondaryInkHost.Redo();
            MarkPanePageDirty(secondary: true, _secondaryCurrentPageIndex);
        }
        else
        {
            InkHost.Redo();
            MarkPanePageDirty(secondary: false, _currentPageIndex);
        }
    }

    private void OnUndoClick(object sender, RoutedEventArgs e)
    {
        CloseDismissiblePopups();
        UndoOnPane(secondary: false);
        FocusCanvasDelayed();
    }

    private void OnRedoClick(object sender, RoutedEventArgs e)
    {
        CloseDismissiblePopups();
        RedoOnPane(secondary: false);
        FocusCanvasDelayed();
    }

    private void OnSecondaryUndoClick(object sender, RoutedEventArgs e)
    {
        CloseDismissiblePopups();
        SetActivePaneTarget(SplitPaneTarget.Secondary);
        UndoOnPane(secondary: true);
        FocusCanvasDelayed();
    }

    private void OnSecondaryRedoClick(object sender, RoutedEventArgs e)
    {
        CloseDismissiblePopups();
        SetActivePaneTarget(SplitPaneTarget.Secondary);
        RedoOnPane(secondary: true);
        FocusCanvasDelayed();
    }

    private void OnClearPageClick(object sender, RoutedEventArgs e)
    {
        PaperPopup.IsOpen = false;
        ActionsPopup.IsOpen = false;
        if (_pages.Count == 0) return;
        InkHost.ClearPage(_currentPageIndex);
        _dirtyPages.MarkDirty(_currentPageIndex);
        MarkDirty();
        RefreshUndoRedoButtons();
        ScheduleThumbnailRefresh(_currentPageIndex);
        FocusCanvasDelayed();
    }

    // =========================================================================
    //  FILE / IMAGE / CAPTURE / PDF OPERATIONS
    // =========================================================================

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        CloseDismissiblePopups();
        await SaveActiveAndDirtyPanesManualAsync();
        FocusCanvasDelayed();
    }

    private async Task SaveActiveAndDirtyPanesManualAsync()
    {
        if (_pages.Count > 0 && !_dirtyPages.HasDirtyPages && !IsSecondaryPaneActive)
            _dirtyPages.MarkAllDirty(_pages.Count);
        if (!IsSecondaryPaneActive || _hasUnsavedChanges)
            _hasUnsavedChanges = true;
        await SaveCurrentNoteAsync();

        if (_tabManager.IsSplitEnabled && _secondaryStore is not null && _secondaryManifest is not null)
        {
            if (_secondaryPages.Count > 0 && !_secondaryDirtyPages.HasDirtyPages && IsSecondaryPaneActive)
                _secondaryDirtyPages.MarkAllDirty(_secondaryPages.Count);
            if (_secondaryHasUnsavedChanges || _secondaryDirtyPages.HasDirtyPages)
            {
                _secondaryHasUnsavedChanges = true;
                await SaveSecondaryNoteAsync();
            }
        }
    }

    private async void OnNewNoteClick(object sender, RoutedEventArgs e)
    {
        ActionsPopup.IsOpen = false;
        await CreateNewNoteAsync($"Ghi chú {DateTime.Now:dd-MM HH:mm}");
        FocusCanvasDelayed();
    }

    private void OnInsertImageClick(object sender, RoutedEventArgs e)
    {
        SidebarPopup.IsOpen = false;
        var ofd = new OpenFileDialog
        {
            Title = "Chọn ảnh để chèn vào trang",
            Filter = "Image Files (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp"
        };
        if (ofd.ShowDialog(this) != true)
        {
            FocusCanvasDelayed();
            return;
        }

        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(ofd.FileName, UriKind.Absolute);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();
            InsertBitmapSourceIntoCurrentPage(bmp);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Không thể chèn ảnh: {ex.Message}", "StitchInk v2", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        FocusCanvasDelayed();
    }

    private void OnCapturePhotoClick(object sender, RoutedEventArgs e)
    {
        SidebarPopup.IsOpen = false;
        try
        {
            if (Clipboard.ContainsImage())
            {
                var clipImg = Clipboard.GetImage();
                if (clipImg is not null)
                {
                    InsertBitmapSourceIntoCurrentPage(clipImg);
                    FocusCanvasDelayed();
                    return;
                }
            }

            // Capture current primary screen area cleanly or let user pick image if clipboard is empty
            var result = MessageBox.Show(
                this,
                "Bạn chưa có ảnh trong Clipboard (Win+Shift+S).\nNhấn OK để chụp nhanh màn hình hiện tại và chèn vào trang, hoặc Cancel để chọn file ảnh.",
                "Capture Photo",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Question);

            if (result == MessageBoxResult.OK)
            {
                var captured = CapturePrimaryScreenBitmap();
                if (captured is not null)
                {
                    InsertBitmapSourceIntoCurrentPage(captured);
                }
            }
            else
            {
                OnInsertImageClick(sender, e);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Lỗi Capture Photo: {ex.Message}", "StitchInk v2", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        FocusCanvasDelayed();
    }

    private void InsertBitmapSourceIntoCurrentPage(BitmapSource source)
    {
        if (!InkHost.IsEngineReady || _pages.Count == 0) return;

        BitmapSource pbgra = source.Format == PixelFormats.Pbgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);

        int pxW = pbgra.PixelWidth;
        int pxH = pbgra.PixelHeight;
        if (pxW <= 0 || pxH <= 0) return;

        int stride = pxW * 4;
        byte[] pixels = new byte[stride * pxH];
        pbgra.CopyPixels(pixels, stride, 0);

        int idx = Math.Clamp(_currentPageIndex, 0, _pages.Count - 1);
        var (pageW, _) = _pages[idx].Paper.GetLogicalSize();
        float targetW = Math.Min(pageW * 0.72f, Math.Max(140f, pxW));
        float targetH = targetW * (pxH / (float)pxW);
        float x = (pageW - targetW) * 0.5f;
        float y = 80f;

        InkHost.AddImageBgra(idx, x, y, targetW, targetH, pixels, pxW, pxH);
        _dirtyPages.MarkDirty(idx);
        MarkDirty();
    }

    private static BitmapSource? CapturePrimaryScreenBitmap()
    {
        int w = (int)SystemParameters.PrimaryScreenWidth;
        int h = (int)SystemParameters.PrimaryScreenHeight;
        if (w <= 0 || h <= 0) return null;

        IntPtr screenDc = NativeCapture.GetDC(IntPtr.Zero);
        IntPtr memDc = NativeCapture.CreateCompatibleDC(screenDc);
        IntPtr hBitmap = NativeCapture.CreateCompatibleBitmap(screenDc, w, h);
        IntPtr old = NativeCapture.SelectObject(memDc, hBitmap);
        try
        {
            NativeCapture.BitBlt(memDc, 0, 0, w, h, screenDc, 0, 0, 0x00CC0020);
            var src = System.Windows.Interop.Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap,
                IntPtr.Zero,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        finally
        {
            NativeCapture.SelectObject(memDc, old);
            NativeCapture.DeleteObject(hBitmap);
            NativeCapture.DeleteDC(memDc);
            NativeCapture.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static class NativeCapture
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern IntPtr GetDC(IntPtr hWnd);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        public static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        public static extern bool DeleteDC(IntPtr hdc);

        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        public static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        public static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        public static extern bool DeleteObject(IntPtr hObject);

        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        public static extern bool BitBlt(IntPtr hdcDest, int nXDest, int nYDest, int nWidth, int nHeight,
            IntPtr hdcSrc, int nXSrc, int nYSrc, uint dwRop);
    }

    private async void OnImportPdfClick(object sender, RoutedEventArgs e)
    {
        SidebarPopup.IsOpen = false;
        if (_isClosing || _store is null || _manifest is null) return;

        var ofd = new OpenFileDialog
        {
            Title = "Chọn file PDF để thêm vào ghi chú",
            Filter = "PDF Document (*.pdf)|*.pdf"
        };
        if (ofd.ShowDialog(this) != true)
        {
            FocusCanvasDelayed();
            return;
        }
        if (_isClosing) return;

        try
        {
            FlushAllPagesFromEngine();

            byte[] pdfBytes = await File.ReadAllBytesAsync(ofd.FileName);
            if (_isClosing || _store is null || _manifest is null) return;
            string sha256 = await _store.StoreAssetAsync(pdfBytes, ".pdf");
            if (_isClosing || _store is null || _manifest is null) return;
            string bundledPdfPath = _store.GetAssetPath(sha256, ".pdf");

            var pageSizes = await _pdfService.LoadPdfPageSizesAsync(bundledPdfPath);
            if (_isClosing || _store is null || _manifest is null) return;
            if (pageSizes.Count == 0)
            {
                MessageBox.Show(this, "File PDF không có trang nào.", "StitchInk v2", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            bool replaceEmptyNote = _pages.Count == 1 && _pages[0].Entities.Count == 0;
            int firstInsertedIdx = replaceEmptyNote ? 0 : _pages.Count;

            if (replaceEmptyNote)
            {
                _pages.Clear();
                _manifest.PageOrder.Clear();
                string pdfName = IOPath.GetFileNameWithoutExtension(ofd.FileName);
                if (!string.IsNullOrWhiteSpace(pdfName))
                    _manifest.Title = pdfName;
            }

            for (int p = 0; p < pageSizes.Count; p++)
            {
                var (wPx, hPx) = pageSizes[p];
                var layerId = Guid.NewGuid();
                var page = new PageModel
                {
                    Paper = new PaperConfig(
                        Pattern: PaperPattern.Blank,
                        BackgroundHex: "#FFFFFF",
                        CustomWidthPx: wPx,
                        CustomHeightPx: hPx)
                };
                page.Layers.Add(new LayerNode { Id = layerId, Name = "PDF & Ink", Order = 0 });
                page.Entities.Add(new PdfPageEntity
                {
                    LayerId = layerId,
                    ZIndex = 0,
                    PdfAssetSha256 = sha256,
                    PdfPageIndex = p,
                    LocalRect = new RectF(0, 0, wPx, hPx)
                });
                _pages.Add(page);
                _manifest.PageOrder.Add(page.Id);
            }

            _manifest.IsPdfBacked = true;
            _currentPageIndex = firstInsertedIdx;

            LoadAllPagesIntoEngine();
            InkHost.ScrollToPage(firstInsertedIdx);
            UpdateHeaderUi();
            _dirtyPages.MarkAllDirty(_pages.Count);
            MarkDirty();
            await EnsureVisiblePdfBackgroundsAsync(firstInsertedIdx);
            if (_isClosing) return;
            await SaveCurrentNoteAsync();
        }
        catch (Exception ex)
        {
            if (_isClosing) return;
            MessageBox.Show(this, $"Không thể thêm PDF: {ex.Message}", "StitchInk v2", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        FocusCanvasDelayed();
    }

    private async void OnExportPdfClick(object sender, RoutedEventArgs e)
    {
        ActionsPopup.IsOpen = false;
        if (_manifest is null || _store is null || _pages.Count == 0) return;
        FlushAllPagesFromEngine();

        var sfd = new SaveFileDialog
        {
            Title = "Xuất file PDF",
            Filter = "PDF Document (*.pdf)|*.pdf",
            FileName = $"{_manifest.Title}.pdf"
        };
        if (sfd.ShowDialog(this) != true)
        {
            FocusCanvasDelayed();
            return;
        }

        try
        {
            var opts = new ExportOptions(ExportFormat.VectorPdf, IncludePaperBackground: true, AdaptBlackPaperToLight: false);
            var store = _store;
            await VectorPdfExporter.ExportVectorPdfAsync(
                _pages,
                sfd.FileName,
                _manifest.Title,
                opts,
                async (page, ct) =>
                {
                    var pdfEntity = page.Entities.OfType<PdfPageEntity>().FirstOrDefault();
                    if (pdfEntity is null || string.IsNullOrWhiteSpace(pdfEntity.PdfAssetSha256))
                        return null;
                    string pdfPath = store.GetAssetPath(pdfEntity.PdfAssetSha256, ".pdf");
                    if (!File.Exists(pdfPath)) return null;
                    var (lw, lh) = page.Paper.GetLogicalSize();
                    return await _pdfService.RenderPageJpegAsync(pdfPath, pdfEntity.PdfPageIndex, lw, lh, ct);
                });

            if (_isClosing) return;
            MessageBox.Show(this, $"Đã xuất PDF thành công:\n{sfd.FileName}", "StitchInk v2", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            if (_isClosing) return;
            MessageBox.Show(this, $"Lỗi xuất PDF: {ex.Message}", "StitchInk v2", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        FocusCanvasDelayed();
    }

    private void OnTitlePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Escape)
        {
            FocusCanvasDelayed();
            e.Handled = true;
        }
    }

    private async void OnTitleLostFocus(object sender, RoutedEventArgs e)
    {
        if (_isClosing || _manifest is null) return;
        if (CommitPendingTitleEdit())
        {
            await SaveCurrentNoteAsync();
        }
    }

    private bool CommitPendingTitleEdit()
    {
        if (_manifest is null) return false;
        string trimmed = NoteTitleBox.Text.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed == _manifest.Title) return false;
        _manifest.Title = trimmed;
        _tabManager.RenameTab(_manifest.Id, trimmed);
        UpdateHeaderUi();
        RebuildNoteTabStrip();
        MarkDirty();
        return true;
    }

    private async void OnGalleryClick(object sender, RoutedEventArgs e)
    {
        if (_isClosing) return;
        CloseDismissiblePopups();
        await SaveCurrentNoteAsync();
        if (_tabManager.IsSplitEnabled && _secondaryHasUnsavedChanges)
        {
            await SaveSecondaryNoteAsync();
        }
        if (_isClosing) return;

        string? preferredProject = _manifest is not null
            ? SqliteCatalogDb.ParseFolderPath(_manifest.FolderPath).Project
            : null;
        EditorViewGrid.Visibility = Visibility.Collapsed;
        BrowseScreen.Visibility = Visibility.Visible;
        UiMotion.AnimateScreenEntrance(BrowseScreen);
        BrowseScreen.RefreshWorkspace(preferredProject);
    }

    private void CloseBrowseScreen()
    {
        BrowseScreen.Visibility = Visibility.Collapsed;
        EditorViewGrid.Visibility = Visibility.Visible;
        FocusCanvasDelayed();
    }

    private async Task RenameNoteByIdAsync(Guid noteId, string newTitle)
    {
        if (_manifest is not null && _manifest.Id == noteId)
        {
            _manifest.Title = newTitle;
            _tabManager.RenameTab(noteId, newTitle);
            UpdateHeaderUi();
            RebuildNoteTabStrip();
            MarkDirty();
            await SaveCurrentNoteAsync();
            return;
        }

        if (_tabManager.IsSplitEnabled && _secondaryManifest is not null && _secondaryManifest.Id == noteId)
        {
            _secondaryManifest.Title = newTitle;
            _tabManager.RenameTab(noteId, newTitle);
            RebuildNoteTabStrip();
            RefreshSecondaryNotePicker();
            MarkSecondaryDirty();
            await SaveSecondaryNoteAsync();
            return;
        }

        string bundleDir = IOPath.Combine(_workspaceRoot, $"{noteId:N}.inknote");
        if (!Directory.Exists(bundleDir)) return;
        var store = new DocumentBundleStore(bundleDir);
        var manifest = await store.LoadManifestAsync();
        if (manifest is null) return;
        manifest.Title = newTitle;
        await store.SaveManifestAsync(manifest);
        _catalogDb.UpsertNote(manifest, 4096);
        _tabManager.RenameTab(noteId, newTitle);
        RebuildNoteTabStrip();
        if (_tabManager.IsSplitEnabled)
        {
            RefreshSecondaryNotePicker();
        }
    }

    private void DeleteNoteById(Guid noteId)
    {
        if (_isClosing || noteId == Guid.Empty) return;

        // Remove from catalog synchronously so BrowseView callers (DeleteNotes / DeleteProject)
        // see all deleted IDs immediately and earlier queued deletes do not reload notes in the same batch.
        _catalogDb.DeleteNote(noteId);
        _deleteQueueTask = QueueDeleteNoteAsync(_deleteQueueTask, noteId);
    }

    private async Task QueueDeleteNoteAsync(Task previousDeleteTask, Guid noteId)
    {
        try
        {
            try
            {
                await previousDeleteTask;
            }
            catch
            {
                // Keep subsequent deletions running even if an earlier task faulted.
            }

            // Yield once so a synchronous foreach of DeleteNoteRequested?.Invoke(id)
            // marks all deleted notes in _catalogDb before any fallback note reload begins.
            await Dispatcher.Yield(DispatcherPriority.Normal);
            if (_isClosing) return;

            await RunWithTabSplitGateAsync(() => DeleteNoteCoreAsync(noteId));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DeleteNote] Failed for {noteId}: {ex}");
        }
    }

    private async Task DeleteNoteCoreAsync(Guid noteId)
    {
        if (_isClosing) return;

        bool deletingPrimary = _manifest is not null && _manifest.Id == noteId;
        bool deletingSecondary = _tabManager.IsSplitEnabled && _secondaryManifest is not null && _secondaryManifest.Id == noteId;

        if (deletingPrimary)
        {
            ClearPaneSelection(isSecondary: false);
            _hasUnsavedChanges = false;
            _dirtyPages.Clear();
            _store = null;
            _manifest = null;
            _pages.Clear();
            if (_activeSaveTask is { } inFlightPrimary)
            {
                try { await inFlightPrimary; } catch { }
                if (_isClosing) return;
            }
        }
        if (deletingSecondary)
        {
            ClearSecondaryPaneState();
            if (_secondaryActiveSaveTask is { } inFlightSecondary)
            {
                try { await inFlightSecondary; } catch { }
                if (_isClosing) return;
            }
        }
        else if (deletingPrimary && _tabManager.IsSplitEnabled && _tabManager.Tabs.Count <= 2)
        {
            ClearPaneSelection(isSecondary: true);
        }

        _catalogDb.DeleteNote(noteId);
        string bundleDir = IOPath.Combine(_workspaceRoot, $"{noteId:N}.inknote");
        if (Directory.Exists(bundleDir))
            Directory.Delete(bundleDir, recursive: true);

        Guid? nextTabId = _tabManager.CloseTab(noteId);

        if (deletingPrimary)
        {
            var remaining = _catalogDb.ListNotes();
            if (remaining.Count > 0)
            {
                Guid targetId = nextTabId is { } id && remaining.Any(n => n.Id == id)
                    ? id
                    : remaining[0].Id;

                bool promotedSecondaryToPrimary = _secondaryManifest is not null && _secondaryManifest.Id == targetId;
                if (promotedSecondaryToPrimary)
                {
                    ClearPaneSelection(isSecondary: true);
                    await SaveSecondaryNoteAsync();
                    if (_isClosing) return;
                    ClearSecondaryPaneState();
                }

                await OpenNoteByIdCoreAsync(targetId);
                if (_isClosing) return;
                await SyncSecondaryPaneAfterTabUpdateCoreAsync();
            }
            else
            {
                if (SecondaryPaneBorder.Visibility == Visibility.Visible || _tabManager.IsSplitEnabled)
                {
                    await DisableSplitViewCoreAsync(skipSave: true);
                    if (_isClosing) return;
                }
                await CreateNewNoteCoreAsync("Ghi chú mới");
            }
            return;
        }

        await SyncSecondaryPaneAfterTabUpdateCoreAsync();
        if (!_isClosing)
        {
            RebuildNoteTabStrip();
        }
    }

    private async Task SyncSecondaryPaneAfterTabUpdateCoreAsync()
    {
        if (_isClosing) return;

        if (_tabManager.IsSplitEnabled && _tabManager.SecondaryNoteId is { } nextSecId)
        {
            if (nextSecId == _manifest?.Id)
            {
                var catalogIds = _catalogDb.ListNotes().Select(n => n.Id).ToHashSet();
                Guid? otherTabId = _tabManager.Tabs
                    .Where(t => t.NoteId != Guid.Empty && t.NoteId != _manifest.Id && catalogIds.Contains(t.NoteId))
                    .Select(t => (Guid?)t.NoteId)
                    .FirstOrDefault();
                if (otherTabId is { } validSecId && _tabManager.EnableSplit(validSecId) is { } enabledSecId)
                {
                    nextSecId = enabledSecId;
                }
                else
                {
                    await DisableSplitViewCoreAsync(skipSave: true);
                    return;
                }
            }

            if (_secondaryManifest?.Id != nextSecId)
            {
                await OpenSecondaryNoteByIdCoreAsync(nextSecId);
            }
            else
            {
                RefreshSecondaryNotePicker();
            }
        }
        else if (SecondaryPaneBorder.Visibility == Visibility.Visible || _secondaryManifest is not null)
        {
            await DisableSplitViewCoreAsync(skipSave: true);
        }
    }

    // =========================================================================
    //  TOP NOTE TAB STRIP
    // =========================================================================

    private void RebuildNoteTabStrip()
    {
        NoteTabsPanel.Children.Clear();
        bool showClose = _tabManager.Tabs.Count > 1;

        foreach (var tab in _tabManager.Tabs)
        {
            bool isActive = tab.NoteId == _tabManager.ActiveNoteId;
            NoteTabsPanel.Children.Add(CreateNoteTabElement(tab, isActive, showClose));
        }

        ButtonMotion.SetIsActive(BtnSplitTab, _tabManager.IsSplitEnabled);
    }

    private Border CreateNoteTabElement(NoteTabItem tab, bool isActive, bool showClose)
    {
        var activeBg = Brushes.White;
        var activeBorder = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1));
        var hoverBg = new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0));
        var accentBrush = new SolidColorBrush(Color.FromRgb(0x0B, 0x5C, 0xAD));

        var tabBorder = new Border
        {
            Height = 30,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 4, 0),
            CornerRadius = new CornerRadius(6, 6, 0, 0),
            BorderThickness = new Thickness(1, 1, 1, 0),
            Background = isActive ? activeBg : Brushes.Transparent,
            BorderBrush = isActive ? activeBorder : Brushes.Transparent
        };

        if (!isActive)
        {
            tabBorder.MouseEnter += (_, _) => tabBorder.Background = hoverBg;
            tabBorder.MouseLeave += (_, _) => tabBorder.Background = Brushes.Transparent;
        }

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2) });

        var contentRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, showClose ? 6 : 10, 0)
        };

        var selectBtn = new Button
        {
            Focusable = false,
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0, 4, 0, 4),
            Template = CreateCleanButtonTemplate(),
            ToolTip = tab.Title
        };

        var labelPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        if (tab.IsDirty)
        {
            labelPanel.Children.Add(new TextBlock
            {
                Text = "•",
                Foreground = accentBrush,
                FontSize = 14,
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, -1, 5, 0)
            });
        }

        labelPanel.Children.Add(new TextBlock
        {
            Text = tab.Title,
            MaxWidth = 170,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontSize = 12,
            FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = new SolidColorBrush(isActive
                ? Color.FromRgb(0x0F, 0x17, 0x2A)
                : Color.FromRgb(0x47, 0x55, 0x69)),
            VerticalAlignment = VerticalAlignment.Center
        });

        selectBtn.Content = labelPanel;
        Guid targetId = tab.NoteId;
        selectBtn.Click += async (_, _) => await SwitchToTabAsync(targetId);
        contentRow.Children.Add(selectBtn);

        if (showClose)
        {
            var closeBtn = new Button
            {
                Width = 18,
                Height = 18,
                Margin = new Thickness(6, 0, 0, 0),
                Focusable = false,
                Cursor = Cursors.Hand,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                ToolTip = "Đóng tab (Ctrl+W)"
            };

            var closeBd = new Border
            {
                CornerRadius = new CornerRadius(4),
                Background = Brushes.Transparent,
                Width = 18,
                Height = 18
            };
            var closeText = new TextBlock
            {
                Text = "×",
                FontSize = 13,
                FontWeight = FontWeights.Medium,
                Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, -1, 0, 0)
            };
            closeBd.Child = closeText;
            closeBtn.Template = CreateCleanButtonTemplate();
            closeBtn.Content = closeBd;
            closeBtn.MouseEnter += (_, _) =>
            {
                closeBd.Background = new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0));
                closeText.Foreground = new SolidColorBrush(Color.FromRgb(0x0F, 0x17, 0x2A));
            };
            closeBtn.MouseLeave += (_, _) =>
            {
                closeBd.Background = Brushes.Transparent;
                closeText.Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));
            };
            closeBtn.Click += async (_, _) => await CloseTabAsync(targetId);
            contentRow.Children.Add(closeBtn);
        }

        Grid.SetRow(contentRow, 0);
        rootGrid.Children.Add(contentRow);

        var indicator = new Border
        {
            Height = 2,
            Background = isActive ? accentBrush : Brushes.Transparent
        };
        Grid.SetRow(indicator, 1);
        rootGrid.Children.Add(indicator);

        tabBorder.Child = rootGrid;
        return tabBorder;
    }

    private Task SwitchToTabAsync(Guid noteId) =>
        RunWithTabSplitGateAsync(() => SwitchToTabCoreAsync(noteId));

    private async Task SwitchToTabCoreAsync(Guid noteId)
    {
        if (_isClosing) return;
        CloseDismissiblePopups();
        CommitPendingTitleEdit();

        if (_manifest is not null && _manifest.Id == noteId)
        {
            _tabManager.OpenOrActivate(noteId, _manifest.Title);
            SetActivePaneTarget(SplitPaneTarget.Primary);
            RebuildNoteTabStrip();
            FocusCanvasDelayed();
            return;
        }

        await OpenNoteByIdCoreAsync(noteId);
        FocusCanvasDelayed();
    }

    private async Task CycleNextTabAsync()
    {
        if (_isClosing || _isSwitchingTab) return;
        _isSwitchingTab = true;
        try
        {
            await RunWithTabSplitGateAsync(async () =>
            {
                if (_tabManager.Tabs.Count <= 1) return;
                CloseDismissiblePopups();
                CommitPendingTitleEdit();
                Guid? nextTabId = _tabManager.CycleNextTab();
                if (nextTabId is { } targetTabId)
                {
                    await SwitchToTabCoreAsync(targetTabId);
                }
            });
        }
        finally
        {
            _isSwitchingTab = false;
        }
    }

    private Task CloseActiveTabAsync() =>
        RunWithTabSplitGateAsync(async () =>
        {
            if (_tabManager.Tabs.Count <= 1) return;
            if ((_tabManager.ActiveNoteId ?? _manifest?.Id) is { } activeTabId)
            {
                await CloseTabCoreAsync(activeTabId);
            }
        });

    private Task CloseTabAsync(Guid noteId) =>
        RunWithTabSplitGateAsync(() => CloseTabCoreAsync(noteId));

    private async Task CloseTabCoreAsync(Guid noteId)
    {
        if (_isClosing || _tabManager.Tabs.Count <= 1 || !_tabManager.Tabs.Any(t => t.NoteId == noteId))
            return;

        CloseDismissiblePopups();
        bool closingActive = _manifest is not null && _manifest.Id == noteId;
        bool closingSecondary = _tabManager.IsSplitEnabled && _secondaryManifest is not null && _secondaryManifest.Id == noteId;

        if (closingActive)
        {
            ClearPaneSelection(isSecondary: false);
            CommitPendingTitleEdit();
            await SaveCurrentNoteAsync();
            if (_isClosing) return;
        }
        if (closingSecondary || (closingActive && _tabManager.IsSplitEnabled && _tabManager.Tabs.Count <= 2))
        {
            ClearPaneSelection(isSecondary: true);
        }
        if (closingSecondary)
        {
            await SaveSecondaryNoteAsync();
            if (_isClosing) return;
        }

        Guid? nextNoteId = _tabManager.CloseTab(noteId);

        if (closingActive && nextNoteId is { } targetId)
        {
            bool promotedSecondary = _secondaryManifest is not null && _secondaryManifest.Id == targetId;
            if (promotedSecondary)
            {
                ClearPaneSelection(isSecondary: true);
                await SaveSecondaryNoteAsync();
                if (_isClosing) return;
                ClearSecondaryPaneState();
            }

            await OpenNoteByIdCoreAsync(targetId);
            if (_isClosing) return;
            await SyncSecondaryPaneAfterTabUpdateCoreAsync();
        }
        else if (closingSecondary)
        {
            await SyncSecondaryPaneAfterTabUpdateCoreAsync();
        }
        else
        {
            RebuildNoteTabStrip();
            if (_tabManager.IsSplitEnabled)
            {
                RefreshSecondaryNotePicker();
            }
        }

        if (!_isClosing)
        {
            FocusCanvasDelayed();
        }
    }

    private void OnNewOrPickTabClick(object sender, RoutedEventArgs e)
    {
        bool willOpen = !TabQuickOpenPopup.IsOpen && !WasJustClosedOnTarget(TabQuickOpenPopup);
        CloseDismissiblePopups(except: TabQuickOpenPopup);
        if (willOpen)
        {
            PopulateTabQuickOpenPopup();
        }
        TabQuickOpenPopup.IsOpen = willOpen;
    }

    private void PopulateTabQuickOpenPopup()
    {
        TabQuickOpenListPanel.Children.Clear();
        var notes = _catalogDb.ListNotes();
        if (notes.Count == 0)
        {
            TabQuickOpenListPanel.Children.Add(new TextBlock
            {
                Text = "Chưa có ghi chú nào",
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)),
                Margin = new Thickness(10, 6, 10, 6)
            });
            return;
        }

        var btnStyle = TryFindResource("PopupMenuBtn") as Style;
        foreach (var note in notes.Take(12))
        {
            bool isCurrent = note.Id == _tabManager.ActiveNoteId;
            var btn = new Button
            {
                Style = btnStyle,
                Padding = new Thickness(10, 7, 10, 7)
            };

            var row = new DockPanel { LastChildFill = true };
            if (isCurrent)
            {
                var badge = new TextBlock
                {
                    Text = "Đang mở",
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x0B, 0x5C, 0xAD)),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 0, 0)
                };
                DockPanel.SetDock(badge, Dock.Right);
                row.Children.Add(badge);
            }

            var info = new StackPanel();
            info.Children.Add(new TextBlock
            {
                Text = note.Title,
                FontSize = 12.5,
                FontWeight = isCurrent ? FontWeights.SemiBold : FontWeights.Medium,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            info.Children.Add(new TextBlock
            {
                Text = $"{Math.Max(1, note.PageCount)} trang • {note.FolderPath}",
                FontSize = 10.5,
                Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            row.Children.Add(info);

            btn.Content = row;
            Guid noteId = note.Id;
            btn.Click += async (_, _) =>
            {
                TabQuickOpenPopup.IsOpen = false;
                await SwitchToTabAsync(noteId);
            };
            TabQuickOpenListPanel.Children.Add(btn);
        }
    }

    private async void OnTabQuickNewNoteClick(object sender, RoutedEventArgs e)
    {
        TabQuickOpenPopup.IsOpen = false;
        await CreateNewNoteAsync($"Ghi chú {DateTime.Now:dd-MM HH:mm}");
        FocusCanvasDelayed();
    }

    private async void OnToggleSplitTabClick(object sender, RoutedEventArgs e)
    {
        CloseDismissiblePopups();
        if (_isClosing || _isTogglingSplit) return;

        _isTogglingSplit = true;
        try
        {
            await RunWithTabSplitGateAsync(async () =>
            {
                if (_tabManager.IsSplitEnabled)
                    await DisableSplitViewCoreAsync();
                else
                    await EnableSplitViewCoreAsync();
            });
        }
        finally
        {
            _isTogglingSplit = false;
        }
    }

    private async void OnCloseSplitClick(object sender, RoutedEventArgs e)
    {
        CloseDismissiblePopups();
        if (_isClosing) return;

        await RunWithTabSplitGateAsync(async () =>
        {
            if (_tabManager.IsSplitEnabled || SecondaryPaneBorder.Visibility == Visibility.Visible)
            {
                await DisableSplitViewCoreAsync();
            }
        });
    }

    private async Task EnableSplitViewCoreAsync(Guid? preferredSecondaryId = null)
    {
        if (_isClosing) return;
        if (_tabManager.IsSplitEnabled && _secondaryManifest is not null && SecondaryPaneBorder.Visibility == Visibility.Visible)
            return;

        long transitionVersion = ++_splitTransitionVersion;
        Guid? primaryId = _manifest?.Id;
        Guid? targetId = null;

        if (preferredSecondaryId is { } pref && pref != Guid.Empty && pref != primaryId)
        {
            targetId = pref;
        }
        else
        {
            targetId = _tabManager.Tabs
                .Where(t => t.NoteId != Guid.Empty && t.NoteId != primaryId)
                .Select(t => (Guid?)t.NoteId)
                .FirstOrDefault();
        }

        targetId ??= _catalogDb.ListNotes()
            .Where(n => n.Id != Guid.Empty && n.Id != primaryId)
            .Select(n => (Guid?)n.Id)
            .FirstOrDefault();

        targetId ??= await CreateSecondaryFallbackNoteAsync("Ghi chú 2");
        if (_isClosing || transitionVersion != _splitTransitionVersion || targetId is not { } resolvedId)
            return;
        if (resolvedId == Guid.Empty || resolvedId == _manifest?.Id)
            return;

        if (_tabManager.EnableSplit(resolvedId) is null)
            return;

        PrimaryCanvasColumn.Width = new GridLength(1, GridUnitType.Star);
        SecondaryCanvasColumn.Width = new GridLength(1, GridUnitType.Star);
        SecondaryCanvasColumn.MinWidth = 260;
        SplitCanvasSplitter.Visibility = Visibility.Visible;
        SecondaryPaneBorder.Visibility = Visibility.Visible;
        UpdateSplitFocusVisuals();
        ButtonMotion.SetIsActive(BtnSplitTab, true);

        SecondaryPaneBorder.UpdateLayout();
        if (!SecondaryInkHost.IsEngineReady)
        {
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            if (_isClosing || transitionVersion != _splitTransitionVersion || !_tabManager.IsSplitEnabled)
                return;
        }

        await OpenSecondaryNoteByIdCoreAsync(resolvedId);
        if (_isClosing || transitionVersion != _splitTransitionVersion || !_tabManager.IsSplitEnabled)
            return;

        if (SecondaryInkHost.IsEngineReady)
        {
            ApplyToolsToHost(SecondaryInkHost);
            ApplyInteractionSettingsToHost(SecondaryInkHost);
        }

        FocusCanvasDelayed();
    }

    private async Task DisableSplitViewCoreAsync(bool skipSave = false)
    {
        if (_isClosing) return;
        ++_splitTransitionVersion;

        if (!skipSave && _secondaryHasUnsavedChanges)
        {
            await SaveSecondaryNoteAsync();
            if (_isClosing) return;
        }

        ClearPaneSelection(isSecondary: true);
        ClearSecondaryPaneState();
        if (SecondaryInkHost.IsEngineReady)
        {
            SecondaryInkHost.ClearLaserStrokes();
        }

        SecondaryCanvasColumn.MinWidth = 0;
        SecondaryCanvasColumn.Width = new GridLength(0);
        PrimaryCanvasColumn.Width = new GridLength(1, GridUnitType.Star);
        SplitCanvasSplitter.Visibility = Visibility.Collapsed;
        SecondaryPaneBorder.Visibility = Visibility.Collapsed;

        _tabManager.DisableSplit();
        UpdateSplitFocusVisuals();
        ButtonMotion.SetIsActive(BtnSplitTab, false);
        RebuildNoteTabStrip();
        FocusCanvasDelayed();
    }

    private void ClearSecondaryPaneState()
    {
        CancelSecondaryPdfLoad();
        SetSecondaryEngineNeedsReload(false);
        _secondaryStore = null;
        _secondaryManifest = null;
        _secondaryPages.Clear();
        _secondaryUploadedPdfPages.Clear();
        _secondaryDirtyPages.Clear();
        _secondaryCurrentPageIndex = 0;
        _secondaryHasUnsavedChanges = false;
        ClearPaneSelection(isSecondary: true);
        _suppressSecondaryPickerEvents = true;
        try
        {
            SecondaryNotePicker.Items.Clear();
            SecondaryNotePicker.SelectedItem = null;
        }
        finally
        {
            _suppressSecondaryPickerEvents = false;
        }
        SecondaryPageCounterText.Text = "(1/1)";
        BtnSecondaryUndo.IsEnabled = false;
        BtnSecondaryRedo.IsEnabled = false;
    }

    private async Task<Guid> CreateSecondaryFallbackNoteAsync(string title)
    {
        var manifest = new DocumentManifest
        {
            Id = Guid.NewGuid(),
            Title = title,
            FolderPath = _manifest?.FolderPath ?? "Default/Chung"
        };
        var page = new PageModel
        {
            Paper = new PaperConfig(
                Pattern: PaperPattern.MathGrid,
                Standard: ParsePageStandard(_appSettings.PageSizeStandard))
        };
        page.Layers.Add(new LayerNode { Name = "Ink Layer", Order = 0 });
        manifest.PageOrder.Add(page.Id);

        string bundleDir = IOPath.Combine(_workspaceRoot, $"{manifest.Id:N}.inknote");
        var store = new DocumentBundleStore(bundleDir);
        store.EnsureStructure();
        await store.SaveManifestAsync(manifest);
        await store.SavePageAsync(page);
        _catalogDb.UpsertNote(manifest, 4096);
        _tabManager.EnsureBackgroundTab(manifest.Id, manifest.Title);
        return manifest.Id;
    }

    private void RefreshSecondaryNotePicker()
    {
        bool prevSuppress = _suppressSecondaryPickerEvents;
        _suppressSecondaryPickerEvents = true;
        try
        {
            var options = new List<SecondaryNoteChoice>();
            var seen = new HashSet<Guid>();
            Guid? primaryId = _manifest?.Id;

            foreach (var tab in _tabManager.Tabs)
            {
                if (tab.NoteId == Guid.Empty || tab.NoteId == primaryId || !seen.Add(tab.NoteId))
                    continue;
                options.Add(new SecondaryNoteChoice(tab.NoteId, tab.Title));
            }

            foreach (var note in _catalogDb.ListNotes())
            {
                if (note.Id == Guid.Empty || note.Id == primaryId || !seen.Add(note.Id))
                    continue;
                options.Add(new SecondaryNoteChoice(note.Id, note.Title));
            }

            if (_secondaryManifest is { } sec && sec.Id != Guid.Empty && sec.Id != primaryId && seen.Add(sec.Id))
            {
                options.Add(new SecondaryNoteChoice(sec.Id, sec.Title));
            }

            SecondaryNotePicker.Items.Clear();
            SecondaryNoteChoice? selected = null;
            foreach (var opt in options)
            {
                SecondaryNotePicker.Items.Add(opt);
                if (_secondaryManifest is not null && opt.NoteId == _secondaryManifest.Id)
                {
                    selected = opt;
                }
            }

            SecondaryNotePicker.SelectedItem = selected;
        }
        finally
        {
            _suppressSecondaryPickerEvents = prevSuppress;
        }
    }

    private async void OnSecondaryNotePickerSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSecondaryPickerEvents || _isClosing || !IsLoaded || !_tabManager.IsSplitEnabled)
            return;
        if (SecondaryNotePicker.SelectedItem is not SecondaryNoteChoice choice)
            return;
        if (choice.NoteId == Guid.Empty || choice.NoteId == _manifest?.Id || choice.NoteId == _secondaryManifest?.Id)
            return;

        Guid selectedNoteId = choice.NoteId;
        await RunWithTabSplitGateAsync(async () =>
        {
            if (!_tabManager.IsSplitEnabled || selectedNoteId == _manifest?.Id || selectedNoteId == _secondaryManifest?.Id)
                return;

            await OpenSecondaryNoteByIdCoreAsync(selectedNoteId);
            if (_isClosing) return;
            SetActivePaneTarget(SplitPaneTarget.Secondary);
            RebuildNoteTabStrip();
            FocusCanvasDelayed();
        });
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_isClosing) return;
        if (BrowseScreen.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape)
            {
                CloseBrowseScreen();
                e.Handled = true;
            }
            return;
        }
        if (TextInputPopup.IsOpen
            || NoteTitleBox.IsKeyboardFocusWithin
            || SecondaryNotePicker.IsDropDownOpen
            || RecognizePopup.IsOpen
            || RecognizedResultBox.IsKeyboardFocusWithin)
        {
            if (e.Key == Key.Escape)
            {
                if (SecondaryNotePicker.IsDropDownOpen)
                {
                    SecondaryNotePicker.IsDropDownOpen = false;
                    e.Handled = true;
                    return;
                }
                if (CloseDismissiblePopups())
                {
                    e.Handled = true;
                }
            }
            return;
        }
        if (e.Key == Key.Escape && CloseDismissiblePopups())
        {
            e.Handled = true;
            return;
        }
        if (HandleCanvasShortcutKey(e.Key, Keyboard.Modifiers))
        {
            e.Handled = true;
        }
    }

    private bool HandleCanvasShortcutKey(Key key, ModifierKeys modifiers)
    {
        if (_isClosing || TextInputPopup.IsOpen || RecognizePopup.IsOpen) return false;

        if (modifiers == ModifierKeys.Control)
        {
            switch (key)
            {
                case Key.Z:
                    UndoOnPane(IsSecondaryPaneActive);
                    return true;
                case Key.Y:
                    RedoOnPane(IsSecondaryPaneActive);
                    return true;
                case Key.S:
                    _ = SaveActiveAndDirtyPanesManualAsync();
                    return true;
                case Key.D0:
                case Key.NumPad0:
                    ActiveInkHost.ResetCamera();
                    return true;
                case Key.C:
                    if (HasAnyActiveSelection)
                    {
                        CopySelectionToClipboard();
                        return true;
                    }
                    break;
                case Key.X:
                    if (HasAnyActiveSelection && CopySelectionToClipboard())
                    {
                        DeleteSelectionOnActiveSelectionPane();
                        return true;
                    }
                    break;
                case Key.V:
                    if (!string.IsNullOrWhiteSpace(_selectionClipboardJson))
                    {
                        PasteSelectionFromClipboard();
                        return true;
                    }
                    break;
                case Key.D:
                    if (HasAnyActiveSelection)
                    {
                        bool secondary = IsSelectionInSecondary;
                        var host = secondary ? SecondaryInkHost : InkHost;
                        int pageIdx = secondary ? _secondaryCurrentPageIndex : _currentPageIndex;
                        host.CloneSelection(24f, 24f);
                        MarkPanePageDirty(secondary, pageIdx);
                        return true;
                    }
                    break;
                case Key.Tab:
                    if (_tabManager.Tabs.Count > 1 && !_isSwitchingTab)
                    {
                        _ = CycleNextTabAsync();
                        return true;
                    }
                    break;
                case Key.W:
                    if (_tabManager.Tabs.Count > 1)
                    {
                        _ = CloseActiveTabAsync();
                        return true;
                    }
                    break;
            }
            return false;
        }

        if (modifiers != ModifierKeys.None) return false;

        switch (key)
        {
            case Key.I:
                SetActiveToolMode(V2ToolMode.Pen);
                return true;
            case Key.E:
                SetActiveToolMode(_eraserWholeStroke ? V2ToolMode.EraserWhole : V2ToolMode.EraserPrecision);
                return true;
            case Key.S:
                SetActiveToolMode(_selectLasso ? V2ToolMode.SelectLasso : V2ToolMode.SelectRect);
                return true;
            case Key.L:
                SetActiveToolMode(V2ToolMode.Laserpoint);
                return true;
            case Key.Delete:
            case Key.Back:
                if (HasAnyActiveSelection || IsSelectMode(_activeTool))
                {
                    bool secondary = HasAnyActiveSelection ? IsSelectionInSecondary : IsSecondaryPaneActive;
                    var host = secondary ? SecondaryInkHost : InkHost;
                    int pageIdx = secondary ? _secondaryCurrentPageIndex : _currentPageIndex;
                    host.DeleteSelection();
                    MarkPanePageDirty(secondary, pageIdx);
                    return true;
                }
                return false;
            case Key.Escape:
                if (CloseDismissiblePopups())
                {
                    return true;
                }
                if (HasAnyActiveSelection || IsSelectMode(_activeTool))
                {
                    InkHost.ClearSelection();
                    if (SecondaryInkHost.IsEngineReady)
                        SecondaryInkHost.ClearSelection();
                    return true;
                }
                if (_isFullScreen)
                {
                    ToggleFullScreen();
                    return true;
                }
                return false;
            case Key.F11:
                ToggleFullScreen();
                return true;
        }
        return false;
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_closeSaveCompleted) return;
        if (_isClosing)
        {
            e.Cancel = true;
            return;
        }

        _isClosing = true;
        ComponentDispatcher.ThreadFilterMessage -= OnThreadFilterMessage;
        _mainHwndSource?.RemoveHook(OnMainWindowWndProc);
        _mainHwndSource = null;
        CloseDismissiblePopups();
        SecondaryNotePicker.IsDropDownOpen = false;
        UpdatePopup.IsOpen = false;
        _autoSaveTimer.Stop();
        _thumbRefreshTimer.Stop();
        _pdfLoadCts?.Cancel();
        _pdfLoadCts?.Dispose();
        _pdfLoadCts = null;
        CancelSecondaryPdfLoad();
        SetSecondaryEngineNeedsReload(false);
        _updateCts?.Cancel();
        _updateCts?.Dispose();
        _updateCts = null;

        if (_manifest is not null)
        {
            string trimmedTitle = NoteTitleBox.Text.Trim();
            if (!string.IsNullOrEmpty(trimmedTitle) && trimmedTitle != _manifest.Title)
            {
                _manifest.Title = trimmedTitle;
                _hasUnsavedChanges = true;
            }
        }

        bool needsPrimaryFlush = _hasUnsavedChanges && _store is not null && _manifest is not null;
        Task? inFlightPrimarySave = _activeSaveTask;

        bool needsSecondaryFlush = _tabManager.IsSplitEnabled
            && _secondaryHasUnsavedChanges
            && _secondaryStore is not null
            && _secondaryManifest is not null;
        Task? inFlightSecondarySave = _secondaryActiveSaveTask;

        if (!needsPrimaryFlush
            && !needsSecondaryFlush
            && (inFlightPrimarySave is null || inFlightPrimarySave.IsCompleted)
            && (inFlightSecondarySave is null || inFlightSecondarySave.IsCompleted))
        {
            Hide();
            _autoUpdater.Dispose();
            _pdfService.Dispose();
            _catalogDb.Dispose();
            _closeSaveCompleted = true;
            return;
        }

        e.Cancel = true;
        Hide();

        ShutdownPaneSnapshot? primarySnapshot = needsPrimaryFlush
            ? CaptureShutdownSnapshot(_store, _manifest, _pages, _dirtyPages, InkHost, ref _hasUnsavedChanges)
            : null;

        ShutdownPaneSnapshot? secondarySnapshot = needsSecondaryFlush
            ? CaptureShutdownSnapshot(_secondaryStore, _secondaryManifest, _secondaryPages, _secondaryDirtyPages, SecondaryInkHost, ref _secondaryHasUnsavedChanges)
            : null;

        _ = FinishShutdownAsync(inFlightPrimarySave, inFlightSecondarySave, primarySnapshot, secondarySnapshot);
    }

    private static ShutdownPaneSnapshot? CaptureShutdownSnapshot(
        DocumentBundleStore? store,
        DocumentManifest? manifest,
        List<PageModel> pages,
        DirtyPageTracker tracker,
        InkCanvasHost host,
        ref bool hasUnsavedChanges)
    {
        if (store is null || manifest is null) return null;

        var dirtyIndices = FlushDirtyPagesFromHost(host, pages, tracker);
        tracker.Clear();
        hasUnsavedChanges = false;
        var now = DateTimeOffset.UtcNow;
        manifest.UpdatedAtUtc = now;
        var manifestSnapshot = SnapshotManifest(manifest);
        var dirtyPagesToSave = dirtyIndices.Select(i =>
        {
            pages[i].UpdatedAtUtc = now;
            return SnapshotPageForSave(pages[i]);
        }).ToList();

        return new ShutdownPaneSnapshot(store, manifestSnapshot, dirtyPagesToSave);
    }

    private static async Task WaitForInFlightSaveAsync(Task? inFlightSave, CancellationToken ct)
    {
        if (inFlightSave is null) return;
        try
        {
            await inFlightSave.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Do not let a failed prior save prevent flushing new dirty pages on shutdown.
        }
    }

    private async Task FinishShutdownAsync(
        Task? inFlightPrimarySave,
        Task? inFlightSecondarySave,
        ShutdownPaneSnapshot? primarySnapshot,
        ShutdownPaneSnapshot? secondarySnapshot)
    {
        try
        {
            await ShutdownSaveCoordinator.ExecuteWithTimeoutAsync(async ct =>
            {
                await WaitForInFlightSaveAsync(inFlightPrimarySave, ct).ConfigureAwait(false);
                await WaitForInFlightSaveAsync(inFlightSecondarySave, ct).ConfigureAwait(false);

                var persistTasks = new List<Task>(2);
                if (primarySnapshot is not null)
                {
                    persistTasks.Add(PersistNoteBundleToDiskAsync(
                        primarySnapshot.Store,
                        primarySnapshot.Manifest,
                        primarySnapshot.DirtyPages,
                        computeBundleSize: false,
                        ct));
                }
                if (secondarySnapshot is not null)
                {
                    persistTasks.Add(PersistNoteBundleToDiskAsync(
                        secondarySnapshot.Store,
                        secondarySnapshot.Manifest,
                        secondarySnapshot.DirtyPages,
                        computeBundleSize: false,
                        ct));
                }
                if (persistTasks.Count > 0)
                {
                    await Task.WhenAll(persistTasks).ConfigureAwait(false);
                }
            }, TimeSpan.FromMilliseconds(3500));
        }
        finally
        {
            _hasUnsavedChanges = false;
            _secondaryHasUnsavedChanges = false;
            _autoUpdater.Dispose();
            _pdfService.Dispose();
            _catalogDb.Dispose();
            _closeSaveCompleted = true;
            if (Dispatcher.CheckAccess())
            {
                Close();
            }
            else
            {
                _ = Dispatcher.InvokeAsync(Close);
            }
        }
    }

    private static Color ParseColorOrDefault(string hex, Color fallback)
    {
        try
        {
            return (Color)ColorConverter.ConvertFromString(hex);
        }
        catch
        {
            return fallback;
        }
    }
}
