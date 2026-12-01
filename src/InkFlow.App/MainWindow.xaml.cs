using System.Collections.ObjectModel;
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using InkFlow.App.Controls.Flyouts;
using InkFlow.App.Dialogs;
using InkFlow.Core.Geometry;
using InkFlow.Core.History;
using InkFlow.Core.Models;
using InkFlow.Core.Scene;
using InkFlow.Core.Tools;
using InkFlow.Rendering.Win2D.Surface;
using InkFlow.Storage.Bundle;
using InkFlow.Storage.Database;
using InkFlow.Storage.Export;
using InkFlow.Storage.Settings;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;
using Path = System.IO.Path;

namespace InkFlow.App;

public sealed class PageItemViewModel
{
    public required PageModel Model { get; init; }
    public string Label => Model.Label;
    public string Subtitle => $"{Model.Paper.Pattern} • {Model.Entities.Count} items";
}

public sealed class OpenNotebookSession
{
    public required DocumentManifest Manifest { get; init; }
    public required DocumentBundleStore Store { get; init; }
    public required List<PageModel> Pages { get; init; }
    public int ActivePageIndex { get; set; }
}

public enum ActiveToolMode
{
    Pen,
    Eraser,
    Lasso,
    Spacer,
    Shape,
    Text,
    Laser
}

public sealed partial class MainWindow : Window
{
    private readonly SceneGraph _scene = new();
    private readonly SceneWin2DCache _renderCache = new();
    private readonly UndoRedoStack _history = new();
    private readonly OneEuroFilter2D _strokeFilter = new(minCutoff: 6.0, beta: 0.05);
    private readonly PalmRejectionGuard _palmGuard = new();
    private readonly RulerState _ruler = new();
    private readonly ObservableCollection<PageItemViewModel> _pageVms = new();
    private readonly SolidColorBrush _transparentBrush = new(Colors.Transparent);
    private readonly Dictionary<string, CanvasBitmap> _bitmapCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _appDataRoot;
    private readonly string _workspaceRoot;
    private readonly AppSettingsStore _settingsStore;
    private readonly SqliteCatalogDb _catalogDb;
    private readonly List<OpenNotebookSession> _openTabs = new();
    private AppSettings _appSettings;

    private int _activeTabIndex = -1;
    private bool _suppressPageSelection;
    private bool _suppressSceneInvalidation;
    private bool _suppressDirtyTracking;
    private bool _hasUnsavedChanges;
    private bool _isSaving;
    private bool _layersDrawerDirty = true;

    private readonly DispatcherTimer _holdToShapeTimer;
    private readonly DispatcherTimer _autoSaveTimer;

    // 7 quick pen presets matching the compact top-bar dot strip (active dot expands into colored circle + nib icon)
    private readonly PenProfile[] _penPresets =
    [
        new("Bút mực", PenKind.Fountain, "#000000", 0.9f, true, false, 1.0f),
        new("Bút bi đỏ", PenKind.Ballpoint, "#FF0000", 0.7f, true, false, 1.0f),
        new("Bút bi xanh", PenKind.Ballpoint, "#0055E5", 0.7f, true, false, 1.0f),
        new("Highlight xanh lá", PenKind.HighlighterChisel, "#1FE000", 6.5f, false, false, 0.55f),
        new("Highlight đỏ", PenKind.HighlighterChisel, "#FF0000", 5.5f, false, false, 0.50f),
        new("Highlight xanh", PenKind.HighlighterChisel, "#26F0FF", 5.5f, false, false, 0.50f),
        new("Bút chì", PenKind.Pencil, "#334155", 1.2f, true, false, 0.88f)
    ];

    private int _activePenPresetIndex;
    private InkRecognitionMode _inkMode = InkRecognitionMode.Ink;
    private ActiveToolMode _activeTool = ActiveToolMode.Pen;
    private EraserSettings _eraserSettings = new();
    private ShapeToolOptions _shapeOptions = new(ShapeKind.Line, false, false);
    private bool _isDarkMode;

    // Live interactive state
    private InkStrokeEntity? _activeWetStroke;
    private ShapeEntity? _holdToShapePreview;
    private ShapeEntity? _activeShapeDrag;
    private PointF _shapeDragOrigin;
    private PointF? _lastErasePoint;
    private PointF? _eraserCursorPos;
    private PointF _lastHoldAnchor;
    private long _lastHoldMotionTickMs;
    private uint? _capturedPointerId;

    // Ephemeral Laserpoint strokes drawn with active pen style; cleared immediately on tool/pen/mode switch
    private readonly List<InkStrokeEntity> _ephemeralLaserStrokes = new();

    // Selection & Spacer state
    private readonly List<PointF> _activeLassoPoints = new();
    private readonly List<Guid> _selectedEntityIds = new();
    private RectF _selectionBounds = RectF.Empty;
    private bool _isDraggingSelection;
    private PointF _selectionDragLast;
    private float _selectionDragTotalDx;
    private float _selectionDragTotalDy;
    private List<SnapGuideLine> _activeSnapGuides = new();
    private float? _spacerSplitY;
    private float _spacerDeltaY;

    private PenProfile ActivePen => _penPresets[_activePenPresetIndex];
    private OpenNotebookSession? CurrentTab =>
        _activeTabIndex >= 0 && _activeTabIndex < _openTabs.Count ? _openTabs[_activeTabIndex] : null;
    private PageModel? CurrentPage =>
        CurrentTab is { } tab && tab.ActivePageIndex >= 0 && tab.ActivePageIndex < tab.Pages.Count
            ? tab.Pages[tab.ActivePageIndex]
            : null;

    public MainWindow()
    {
        InitializeComponent();

        var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "InkFlowLogo.ico");
        if (File.Exists(icoPath)) AppWindow.SetIcon(icoPath);

        _appDataRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "StitchInk");
        _workspaceRoot = Path.Combine(_appDataRoot, "Workspaces");
        Directory.CreateDirectory(_workspaceRoot);

        _settingsStore = new AppSettingsStore(Path.Combine(_appDataRoot, "settings.json"));
        _appSettings = _settingsStore.Load();
        _isDarkMode = _appSettings.IsDarkMode;
        RootGrid.RequestedTheme = _isDarkMode ? ElementTheme.Dark : ElementTheme.Light;

        _catalogDb = new SqliteCatalogDb(Path.Combine(_workspaceRoot, ".stitchink_index.db"));

        _holdToShapeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(380) };
        _holdToShapeTimer.Tick += OnHoldToShapeTimerTick;

        _autoSaveTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(Math.Clamp(_appSettings.AutoSaveIntervalSeconds, 5, 300))
        };
        _autoSaveTimer.Tick += OnAutoSaveTimerTick;
        if (_appSettings.AutoSaveEnabled) _autoSaveTimer.Start();

        PagesListView.ItemsSource = _pageVms;
        _scene.EntityAdded += OnSceneEntityAdded;
        _scene.PaperChanged += OnScenePaperChanged;
        _scene.SceneContentChanged += OnSceneContentChanged;
        _scene.StructureChanged += OnSceneStructureChanged;
        _history.StateChanged += UpdateUndoRedoButtons;

        WireAllModules();
        LoadExistingNotebooksFromDisk();

        GalleryWorkspace.AttachCatalog(_catalogDb, _workspaceRoot);

        if (_openTabs.Count > 0)
        {
            LoadTabIntoEditor(0);
            ShowEditorWorkspace();
        }
        else
        {
            ShowGalleryWorkspace();
        }

        UpdateFooterStatus();
        SyncToolbarUi();

        RootGrid.KeyDown += OnRootKeyDown;
        Closed += OnWindowClosed;
    }

    private void LoadExistingNotebooksFromDisk()
    {
        if (!Directory.Exists(_workspaceRoot)) return;

        var bundleDirs = Directory.GetDirectories(_workspaceRoot, "*.inknote")
            .OrderByDescending(Directory.GetLastWriteTimeUtc)
            .ToList();

        foreach (var dir in bundleDirs)
        {
            try
            {
                var store = new DocumentBundleStore(dir);
                var manifest = Task.Run(() => store.LoadManifestAsync()).GetAwaiter().GetResult();
                if (manifest is null) continue;

                var pages = new List<PageModel>();
                foreach (var pageId in manifest.PageOrder)
                {
                    var page = Task.Run(() => store.LoadPageAsync(pageId)).GetAwaiter().GetResult();
                    if (page is not null) pages.Add(page);
                }

                if (pages.Count == 0)
                {
                    var fallback = PageModel.CreateDefault($"Trang 01 • {manifest.Title}", manifest.DefaultPaper);
                    manifest.PageOrder.Add(fallback.Id);
                    pages.Add(fallback);
                }

                long sizeBytes = Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
                    .Sum(f => new FileInfo(f).Length);
                _catalogDb.UpsertNote(manifest, sizeBytes);

                _openTabs.Add(new OpenNotebookSession
                {
                    Manifest = manifest,
                    Store = store,
                    Pages = pages,
                    ActivePageIndex = 0
                });
            }
            catch
            {
                // Skip unreadable or partial folders without blocking startup
            }
        }
    }

    private OpenNotebookSession CreateNotebookSession(string title, string folder = "All Notes", PaperPattern pattern = PaperPattern.MathGrid)
    {
        var paper = new PaperConfig(
            Pattern: pattern,
            IsBlackPaper: _isDarkMode,
            BackgroundHex: _isDarkMode ? "#16181D" : "#FDFCFA");

        var manifest = new DocumentManifest
        {
            Title = title,
            FolderPath = string.IsNullOrWhiteSpace(folder) ? "All Notes" : folder,
            Tags = new List<string>(),
            IsPdfBacked = false,
            DefaultPaper = paper
        };
        var p1 = PageModel.CreateDefault($"Trang 01 • {title}", paper);
        manifest.PageOrder.Add(p1.Id);

        var safeName = string.Concat(title.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        if (string.IsNullOrWhiteSpace(safeName)) safeName = "Untitled";
        var store = new DocumentBundleStore(Path.Combine(_workspaceRoot, $"{safeName}_{manifest.Id.ToString("N")[..6]}.inknote"));

        var session = new OpenNotebookSession
        {
            Manifest = manifest,
            Store = store,
            Pages = new List<PageModel> { p1 },
            ActivePageIndex = 0
        };
        _openTabs.Insert(0, session);

        // Register in SQLite immediately and persist initial bundle asynchronously (no UI thread blocking)
        _catalogDb.UpsertNote(manifest, 4096);
        _ = Task.Run(async () =>
        {
            try
            {
                await store.SaveManifestAsync(manifest).ConfigureAwait(false);
                await store.SavePageAsync(p1).ConfigureAwait(false);
            }
            catch
            {
            }
        });
        return session;
    }

    private void WireAllModules()
    {
        PenFlyout.ProfileChanged += profile =>
        {
            _penPresets[_activePenPresetIndex] = profile;
            ClearEphemeralLaserStrokes();
            SyncToolbarUi();
        };

        InkModeFlyout.ModeSelected += mode =>
        {
            _inkMode = mode;
            _activeTool = ActiveToolMode.Pen;
            ClearEphemeralLaserStrokes();
            InkModeFlyout.Visibility = Visibility.Collapsed;
            SyncToolbarUi();
            ShowToast(mode switch
            {
                InkRecognitionMode.InkToShape => "Chế độ: Ink to shape",
                InkRecognitionMode.InkToShapeAndLine => "Chế độ: Ink to shape and line",
                _ => "Chế độ: Ink tự do"
            });
        };

        EraserFlyout.SettingsChanged += s => _eraserSettings = s;
        EraserFlyout.ClearPageRequested += () => { ClearActivePage(); EraserFlyout.Visibility = Visibility.Collapsed; };
        EraserFlyout.CloseRequested += () => EraserFlyout.Visibility = Visibility.Collapsed;

        PaperFlyout.PaperConfigChanged += config =>
        {
            if (CurrentTab is null) return;
            _history.Execute(new UpdatePaperCommand(_scene, config));
            if (config.IsBlackPaper != _isDarkMode)
            {
                _isDarkMode = config.IsBlackPaper;
                _appSettings = _appSettings with { IsDarkMode = _isDarkMode };
                _settingsStore.Save(_appSettings);
                RootGrid.RequestedTheme = _isDarkMode ? ElementTheme.Dark : ElementTheme.Light;
            }
            SyncPaperDimensions();
            MarkDirty();
        };

        ShapesFlyout.ShapeOptionsChanged += opt =>
        {
            _shapeOptions = opt;
            SwitchTool(ActiveToolMode.Shape);
        };
        ShapesFlyout.CloseRequested += () => ShapesFlyout.Visibility = Visibility.Collapsed;

        // Selection Context Pill
        SelectionPill.RecolorRequested += hex =>
        {
            ArrangeService.RecolorSelection(_scene, _history, _selectedEntityIds, hex);
            MarkDirty();
        };
        SelectionPill.AlignRequested += mode =>
        {
            ArrangeService.Align(_scene, _history, _selectedEntityIds, mode);
            RefreshSelectionBounds();
            MarkDirty();
        };
        SelectionPill.DuplicateRequested += DuplicateSelection;
        SelectionPill.BringForwardRequested += () =>
        {
            foreach (var id in _selectedEntityIds) _scene.BringForward(id);
            MarkDirty();
        };
        SelectionPill.DeleteRequested += DeleteSelection;
        SelectionPill.ConvertToTextRequested += OpenHandwritingRecognitionForSelection;

        RecognitionCard.ReplaceWithTextRequested += ReplaceSelectionWithText;
        RecognitionCard.CloseRequested += () => RecognitionCard.Visibility = Visibility.Collapsed;

        // Zoomed Writing Area
        WritingPane.Attach(_scene, () => ActivePen);
        WritingPane.StrokeCommitted += stroke =>
        {
            _history.Execute(new AddEntityCommand(_scene, stroke));
            MarkDirty();
        };
        WritingPane.TargetRectChanged += _ => PageCanvas.Invalidate();
        WritingPane.CloseRequested += () =>
        {
            WritingPane.Visibility = Visibility.Collapsed;
            PageCanvas.Invalidate();
        };

        // Gallery Events
        GalleryWorkspace.OpenNoteRequested += noteId =>
        {
            int idx = _openTabs.FindIndex(t => t.Manifest.Id == noteId);
            if (idx >= 0)
            {
                LoadTabIntoEditor(idx);
                ShowEditorWorkspace();
            }
        };
        GalleryWorkspace.CreateNewNoteRequested += folder =>
        {
            CreateNotebookSession("Untitled", folder);
            LoadTabIntoEditor(0);
            GalleryWorkspace.RefreshNotes();
            ShowEditorWorkspace();
        };
        GalleryWorkspace.MergeNotesRequested += async ids =>
        {
            var matching = _openTabs.Where(t => ids.Contains(t.Manifest.Id)).ToList();
            if (matching.Count < 2) return;
            foreach (var m in matching)
            {
                await m.Store.SaveManifestAsync(m.Manifest);
                foreach (var pg in m.Pages) await m.Store.SavePageAsync(pg);
            }
            var destStore = new DocumentBundleStore(Path.Combine(_workspaceRoot, $"Merged_{DateTime.Now:HHmmss}.inknote"));
            var mergedManifest = await NoteMergeService.MergeNotesAsync(
                matching.Select(m => m.Store).ToList(), destStore, "Merged Note", "All Notes");
            _catalogDb.UpsertNote(mergedManifest, 16_384);

            var mergedPages = new List<PageModel>();
            foreach (var pid in mergedManifest.PageOrder)
            {
                var pg = await destStore.LoadPageAsync(pid);
                if (pg is not null) mergedPages.Add(pg);
            }
            _openTabs.Insert(0, new OpenNotebookSession
            {
                Manifest = mergedManifest,
                Store = destStore,
                Pages = mergedPages,
                ActivePageIndex = 0
            });
            GalleryWorkspace.RefreshNotes();
            ShowToast($"Đã gộp {matching.Count} ghi chú ({mergedManifest.PageOrder.Count} trang)");
        };
        GalleryWorkspace.DeleteNotesRequested += DeleteNotesPermanently;
    }

    private void DeleteNotesPermanently(IReadOnlyList<Guid> ids)
    {
        if (ids.Count == 0) return;

        var idSet = ids.ToHashSet();
        bool deletedActive = CurrentTab is { } active && idSet.Contains(active.Manifest.Id);

        for (int i = _openTabs.Count - 1; i >= 0; i--)
        {
            var tab = _openTabs[i];
            if (!idSet.Contains(tab.Manifest.Id)) continue;

            _catalogDb.DeleteNote(tab.Manifest.Id);
            try
            {
                if (Directory.Exists(tab.Store.BundleRoot))
                    Directory.Delete(tab.Store.BundleRoot, recursive: true);
            }
            catch
            {
            }

            _openTabs.RemoveAt(i);
            if (_activeTabIndex == i) _activeTabIndex = -1;
            else if (_activeTabIndex > i) _activeTabIndex--;
        }

        // Also delete any orphaned catalog row if not currently in _openTabs
        foreach (var id in ids) _catalogDb.DeleteNote(id);

        GalleryWorkspace.RefreshNotes();

        if (_openTabs.Count == 0)
        {
            _activeTabIndex = -1;
            _pageVms.Clear();
            PageCountBadge.Text = "0";
            _hasUnsavedChanges = false;
            ShowGalleryWorkspace();
        }
        else if (deletedActive)
        {
            LoadTabIntoEditor(0);
        }

        UpdateDocumentTitle();
        UpdateFooterStatus();
        ShowToast($"Đã xoá {ids.Count} ghi chú");
    }

    private void LoadTabIntoEditor(int tabIndex)
    {
        if (tabIndex < 0 || tabIndex >= _openTabs.Count) return;

        ClearEphemeralLaserStrokes();

        if (CurrentTab is not null && CurrentPage is not null && _activeTabIndex != tabIndex)
        {
            SnapshotCurrentPage();
        }

        _activeTabIndex = tabIndex;
        var tab = CurrentTab!;

        _suppressPageSelection = true;
        _suppressDirtyTracking = true;
        _suppressSceneInvalidation = true;
        try
        {
            _pageVms.Clear();
            foreach (var pg in tab.Pages) _pageVms.Add(new PageItemViewModel { Model = pg });
            PageCountBadge.Text = _pageVms.Count.ToString();
            PagesListView.SelectedIndex = tab.ActivePageIndex;

            ClearSelection();
            _history.Clear();
            _scene.LoadFromPage(CurrentPage!);
            SyncPaperDimensions(invalidateCanvas: false);
        }
        finally
        {
            _suppressPageSelection = false;
            _suppressSceneInvalidation = false;
            _suppressDirtyTracking = false;
        }

        _renderCache.InvalidateAll();
        PageCanvas.Invalidate();
        if (WritingPane.Visibility == Visibility.Visible) WritingPane.UpdateTargetRect(WritingPane.TargetPageRect);

        _ = PreloadCurrentPageImagesAsync();

        _layersDrawerDirty = true;
        if (LayersDrawerPanel.Visibility == Visibility.Visible) RebuildLayersDrawer();

        UpdateDocumentTitle();
        SyncToolbarUi();
    }

    private void SnapshotCurrentPage()
    {
        if (CurrentPage is null) return;
        var exported = _scene.ExportToPage(CurrentPage.Id, CurrentPage.Label);
        CurrentPage.Entities = exported.Entities;
        CurrentPage.Paper = exported.Paper;
        CurrentPage.Layers = exported.Layers;
    }

    private void SyncPaperDimensions(bool invalidateCanvas = true)
    {
        var (w, h) = _scene.Paper.GetLogicalSize();
        if (Math.Abs(PageCanvas.Width - w) > 0.1) PageCanvas.Width = w;
        if (Math.Abs(PageCanvas.Height - h) > 0.1) PageCanvas.Height = h;
        PaperSummaryLabel.Text = $"{_scene.Paper.Pattern} • {_scene.Paper.LineSpacingMm:0.0}mm";
        if (invalidateCanvas) PageCanvas.Invalidate();
    }

    private void UpdateDocumentTitle()
    {
        if (GalleryWorkspace.Visibility == Visibility.Visible || CurrentTab is null)
        {
            DocumentTitleText.Text = "StitchInk";
            return;
        }

        DocumentTitleText.Text = $"{CurrentTab.Manifest.Title} ({CurrentTab.ActivePageIndex + 1}/{CurrentTab.Pages.Count})";
    }

    private void UpdateFooterStatus(string? customStatus = null)
    {
        string modeLabel = _appSettings.AutoSaveEnabled
            ? $"Auto-Save: ON ({_appSettings.AutoSaveIntervalSeconds}s)"
            : "Auto-Save: OFF";

        if (!string.IsNullOrWhiteSpace(customStatus))
        {
            SaveStatusText.Text = $"{modeLabel}  •  {customStatus}";
            SaveStatusDot.Fill = new SolidColorBrush(Color.FromArgb(255, 22, 163, 74));
            return;
        }

        if (_hasUnsavedChanges)
        {
            SaveStatusText.Text = _appSettings.AutoSaveEnabled
                ? $"{modeLabel}  •  Đang chờ lưu..."
                : $"{modeLabel}  •  Chưa lưu (Ctrl+S)";
            SaveStatusDot.Fill = new SolidColorBrush(Color.FromArgb(255, 217, 119, 6));
        }
        else
        {
            SaveStatusText.Text = $"{modeLabel}  •  Đã lưu";
            SaveStatusDot.Fill = new SolidColorBrush(Color.FromArgb(255, 22, 163, 74));
        }
    }

    private void MarkDirty()
    {
        if (_suppressDirtyTracking || CurrentTab is null) return;
        _hasUnsavedChanges = true;
        UpdateFooterStatus();
    }

    private async void OnAutoSaveTimerTick(object? sender, object e)
    {
        if (!_appSettings.AutoSaveEnabled || !_hasUnsavedChanges || _isSaving || CurrentTab is null) return;
        await SaveActiveNotebookAsync(isAutoSave: true);
    }

    private async Task SaveActiveNotebookAsync(bool isAutoSave)
    {
        if (CurrentTab is null || _isSaving) return;
        _isSaving = true;
        try
        {
            SaveStatusText.Text = isAutoSave ? "Auto-Save • Đang lưu..." : "Đang lưu...";
            SnapshotCurrentPage();
            await CurrentTab.Store.SaveManifestAsync(CurrentTab.Manifest);
            foreach (var pg in CurrentTab.Pages)
                await CurrentTab.Store.SavePageAsync(pg);

            long sizeBytes = Directory.Exists(CurrentTab.Store.BundleRoot)
                ? Directory.GetFiles(CurrentTab.Store.BundleRoot, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length)
                : 4096;
            _catalogDb.UpsertNote(CurrentTab.Manifest, sizeBytes);

            _hasUnsavedChanges = false;
            UpdateFooterStatus($"Đã lưu {DateTime.Now:HH:mm:ss}");
        }
        catch (Exception ex)
        {
            UpdateFooterStatus($"Lỗi lưu: {ex.Message}");
        }
        finally
        {
            _isSaving = false;
        }
    }

    private void OnSceneEntityAdded(EntityBase entity)
    {
        if (!_renderCache.TryAppendDryEntity(_scene, entity, ResolveImageBitmap))
            _renderCache.InvalidateDry();

        if (!_suppressSceneInvalidation) PageCanvas.Invalidate();
        MarkDirty();
    }

    private void OnScenePaperChanged()
    {
        _renderCache.InvalidatePaper();
        if (!_suppressSceneInvalidation) PageCanvas.Invalidate();
        MarkDirty();
    }

    private void OnSceneContentChanged()
    {
        _renderCache.InvalidateDry();
        if (!_suppressSceneInvalidation) PageCanvas.Invalidate();
        MarkDirty();
    }

    private void OnSceneStructureChanged()
    {
        UpdateUndoRedoButtons();
        MarkDirty();
    }

    private void UpdateUndoRedoButtons()
    {
        UndoButton.IsEnabled = _history.CanUndo;
        RedoButton.IsEnabled = _history.CanRedo;
    }

    private void OnCanvasCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args)
    {
        _renderCache.DisposeTargets();
        _renderCache.InvalidateAll();
        foreach (var bmp in _bitmapCache.Values) bmp.Dispose();
        _bitmapCache.Clear();
        _ = PreloadCurrentPageImagesAsync();
    }

    private CanvasBitmap? ResolveImageBitmap(ImageEntity img)
    {
        if (string.IsNullOrEmpty(img.AssetSha256)) return null;
        string key = $"{img.AssetSha256}{img.AssetExtension}";
        return _bitmapCache.TryGetValue(key, out var bmp) ? bmp : null;
    }

    private async Task PreloadCurrentPageImagesAsync()
    {
        if (CurrentTab is null || CurrentPage is null || PageCanvas.Device is null) return;
        bool loadedAny = false;
        foreach (var img in CurrentPage.Entities.OfType<ImageEntity>())
        {
            if (string.IsNullOrEmpty(img.AssetSha256)) continue;
            string key = $"{img.AssetSha256}{img.AssetExtension}";
            if (_bitmapCache.ContainsKey(key)) continue;

            var assetPath = CurrentTab.Store.GetAssetPath(img.AssetSha256, img.AssetExtension);
            if (!File.Exists(assetPath)) continue;

            try
            {
                var bmp = await CanvasBitmap.LoadAsync(PageCanvas, assetPath);
                _bitmapCache[key] = bmp;
                loadedAny = true;
            }
            catch
            {
            }
        }

        if (loadedAny)
        {
            _renderCache.InvalidateDry();
            PageCanvas.Invalidate();
        }
    }

    private void OnCanvasDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var (w, h) = _scene.Paper.GetLogicalSize();
        var overlays = new CanvasOverlayState(
            ActiveWetStroke: _activeWetStroke,
            HoldToShapePreview: _holdToShapePreview,
            ActiveShapeDrag: _activeShapeDrag,
            EphemeralLaserStrokes: _ephemeralLaserStrokes.Count > 0 ? _ephemeralLaserStrokes : null,
            EraserCursorPosition: _eraserCursorPos,
            EraserRadiusPx: _eraserSettings.RadiusPx,
            ActiveLassoPolygon: _activeLassoPoints.Count >= 2 ? _activeLassoPoints : null,
            SelectionBounds: _selectionBounds.IsEmpty ? null : _selectionBounds,
            SnapGuides: _activeSnapGuides.Count > 0 ? _activeSnapGuides : null,
            SpacerSplitY: _spacerSplitY,
            SpacerDeltaY: _spacerDeltaY,
            Ruler: _ruler.IsVisible ? _ruler : null,
            ZoomTargetArea: WritingPane.Visibility == Visibility.Visible ? WritingPane.TargetPageRect : null,
            ImageResolver: ResolveImageBitmap);

        _renderCache.Render(args.DrawingSession, sender, _scene, w, h, sender.Dpi, overlays);
    }

    private void SetDeskScrollForPen(bool penActive)
    {
        if (penActive)
        {
            DeskScrollViewer.HorizontalScrollMode = ScrollMode.Disabled;
            DeskScrollViewer.VerticalScrollMode = ScrollMode.Disabled;
            DeskScrollViewer.ZoomMode = ZoomMode.Disabled;
        }
        else
        {
            DeskScrollViewer.HorizontalScrollMode = ScrollMode.Auto;
            DeskScrollViewer.VerticalScrollMode = ScrollMode.Auto;
            DeskScrollViewer.ZoomMode = ZoomMode.Enabled;
        }
    }

    private void OnCanvasPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Pen)
        {
            _palmGuard.RecordPenHover(true, Environment.TickCount64);
            SetDeskScrollForPen(true);
        }
    }

    private void OnCanvasPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Pen)
        {
            _palmGuard.RecordPenHover(false, Environment.TickCount64);
            if (_capturedPointerId != e.Pointer.PointerId)
                SetDeskScrollForPen(false);
        }
        if (_eraserCursorPos.HasValue)
        {
            _eraserCursorPos = null;
            PageCanvas.Invalidate();
        }
    }

    private async void OnCanvasPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (CurrentTab is null || CurrentPage is null) return;

        var pt = e.GetCurrentPoint(PageCanvas);
        bool isPen = pt.PointerDeviceType == PointerDeviceType.Pen;
        if (isPen)
        {
            if (!pt.IsInContact && !pt.Properties.IsLeftButtonPressed && !pt.Properties.IsEraser) return;
            SetDeskScrollForPen(true);
        }
        else if (!pt.Properties.IsLeftButtonPressed)
        {
            return;
        }

        CloseAllFlyouts();
        if (ContextDrawerOverlay.Visibility == Visibility.Visible) ContextDrawerOverlay.Visibility = Visibility.Collapsed;
        if (StatusToast.Visibility == Visibility.Visible) StatusToast.Visibility = Visibility.Collapsed;

        var pos = new PointF((float)pt.Position.X, (float)pt.Position.Y);
        long nowMs = Environment.TickCount64;

        if (_activeTool == ActiveToolMode.Text)
        {
            e.Handled = true;
            await PromptInsertTextAtAsync(pos);
            return;
        }

        var srcKind = ToPointerSource(pt.PointerDeviceType);
        var contact = pt.Properties.ContactRect;
        if (!_palmGuard.ShouldAcceptForInking(srcKind, (float)contact.Width, (float)contact.Height, nowMs)) return;

        if (_capturedPointerId.HasValue && _capturedPointerId.Value != e.Pointer.PointerId)
        {
            CommitOrResetDanglingStroke();
        }

        e.Handled = true;
        _capturedPointerId = e.Pointer.PointerId;
        PageCanvas.CapturePointer(e.Pointer);

        if (_activeTool == ActiveToolMode.Lasso && !_selectionBounds.IsEmpty && _selectionBounds.Inflate(10).Contains(pos))
        {
            _isDraggingSelection = true;
            _selectionDragLast = pos;
            _selectionDragTotalDx = 0f;
            _selectionDragTotalDy = 0f;
            return;
        }

        if (_activeTool == ActiveToolMode.Lasso)
        {
            ClearSelection();
            _activeLassoPoints.Clear();
            _activeLassoPoints.Add(pos);
            PageCanvas.Invalidate();
            return;
        }

        if (_activeTool == ActiveToolMode.Spacer)
        {
            _spacerSplitY = pos.Y;
            _spacerDeltaY = 0f;
            PageCanvas.Invalidate();
            return;
        }

        if (_activeTool == ActiveToolMode.Shape)
        {
            _shapeDragOrigin = pos;
            _activeShapeDrag = new ShapeEntity
            {
                LayerId = _scene.GetDefaultInkLayerId(),
                ShapeKind = _shapeOptions.Kind,
                LocalRect = new RectF(pos.X, pos.Y, 1, 1),
                StrokeColorHex = ActivePen.ColorHex,
                FillColorHex = _shapeOptions.IsFilled ? "#221E5AA8" : null,
                StrokeWidthPx = Math.Max(1.5f, ActivePen.WidthMm * 2.8f),
                IsDashed = _shapeOptions.IsDashed
            };
            PageCanvas.Invalidate();
            return;
        }

        if (_activeTool == ActiveToolMode.Eraser || pt.Properties.IsEraser)
        {
            _lastErasePoint = pos;
            _eraserCursorPos = pos;
            _history.BeginTransaction("Erase Stroke");
            _suppressSceneInvalidation = true;
            try
            {
                ApplyEraseSegment(pos, pos);
            }
            finally
            {
                _suppressSceneInvalidation = false;
            }
            PageCanvas.Invalidate();
            return;
        }

        // Pen Inking OR Ephemeral Laserpoint (uses exact active pen kind/color/width/opacity)
        ClearSelection();
        var (snappedPos, _) = _ruler.SnapStylusPoint(pos);
        PointF filtered;
        if (isPen)
        {
            _strokeFilter.Reset();
            filtered = snappedPos;
        }
        else
        {
            _strokeFilter.Reset();
            filtered = _strokeFilter.Filter(snappedPos, pt.Timestamp / 1_000_000.0);
        }
        float pressure = isPen ? Math.Clamp(pt.Properties.Pressure, 0.05f, 1.0f) : 0.6f;

        _holdToShapePreview = null;
        _renderCache.ResetWet();
        _activeWetStroke = new InkStrokeEntity
        {
            LayerId = _scene.GetDefaultInkLayerId(),
            PenKind = ActivePen.Kind,
            ColorHex = ActivePen.ColorHex,
            BaseWidthPx = Math.Max(1.0f, ActivePen.WidthMm * 3.2f),
            Opacity = ActivePen.Opacity,
            PressureEnabled = ActivePen.PressureEnabled
        };
        _activeWetStroke.Points.Add(new InkPointData(filtered.X, filtered.Y, pressure, pt.Properties.XTilt, pt.Properties.YTilt, (long)(pt.Timestamp / 1000UL)));
        _lastHoldAnchor = filtered;
        _lastHoldMotionTickMs = nowMs;

        if (_activeTool == ActiveToolMode.Pen && _inkMode != InkRecognitionMode.Ink && !_ruler.IsVisible)
            _holdToShapeTimer.Start();

        PageCanvas.Invalidate();
    }

    private void OnCanvasPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(PageCanvas);
        bool isPen = pt.PointerDeviceType == PointerDeviceType.Pen;
        if (isPen)
        {
            _palmGuard.RecordPenHover(true, Environment.TickCount64);
        }

        var pos = new PointF((float)pt.Position.X, (float)pt.Position.Y);

        if (_activeTool == ActiveToolMode.Eraser && _capturedPointerId != e.Pointer.PointerId)
        {
            _eraserCursorPos = pos;
            PageCanvas.Invalidate();
            return;
        }

        if (_capturedPointerId != e.Pointer.PointerId) return;
        e.Handled = true;

        if (_isDraggingSelection)
        {
            float dx = pos.X - _selectionDragLast.X;
            float dy = pos.Y - _selectionDragLast.Y;
            _selectionDragLast = pos;
            _selectionDragTotalDx += dx;
            _selectionDragTotalDy += dy;

            var delta = Matrix3x2.CreateTranslation(dx, dy);
            _suppressSceneInvalidation = true;
            try
            {
                foreach (var id in _selectedEntityIds)
                {
                    _scene.ApplyTransform(id, delta);
                }
            }
            finally
            {
                _suppressSceneInvalidation = false;
            }
            RefreshSelectionBounds();
            PageCanvas.Invalidate();
            return;
        }

        if (_activeTool == ActiveToolMode.Lasso)
        {
            if (_activeLassoPoints.Count == 0 || Hypot(pos.X - _activeLassoPoints[^1].X, pos.Y - _activeLassoPoints[^1].Y) >= 4f)
            {
                _activeLassoPoints.Add(pos);
                PageCanvas.Invalidate();
            }
            return;
        }

        if (_activeTool == ActiveToolMode.Spacer && _spacerSplitY.HasValue)
        {
            _spacerDeltaY = pos.Y - _spacerSplitY.Value;
            PageCanvas.Invalidate();
            return;
        }

        if (_activeTool == ActiveToolMode.Shape && _activeShapeDrag is not null)
        {
            float x = Math.Min(_shapeDragOrigin.X, pos.X);
            float y = Math.Min(_shapeDragOrigin.Y, pos.Y);
            float w = Math.Max(4f, Math.Abs(pos.X - _shapeDragOrigin.X));
            float h = Math.Max(4f, Math.Abs(pos.Y - _shapeDragOrigin.Y));
            _activeShapeDrag.LocalRect = new RectF(x, y, w, h);
            PageCanvas.Invalidate();
            return;
        }

        if (_activeTool == ActiveToolMode.Eraser || pt.Properties.IsEraser)
        {
            _eraserCursorPos = pos;
            var prev = _lastErasePoint ?? pos;
            _lastErasePoint = pos;
            _suppressSceneInvalidation = true;
            try
            {
                ApplyEraseSegment(prev, pos);
            }
            finally
            {
                _suppressSceneInvalidation = false;
            }
            PageCanvas.Invalidate();
            return;
        }

        if (_activeWetStroke is null) return;

        var intermediates = e.GetIntermediatePoints(PageCanvas);
        float minStepSq = isPen ? 0.0625f : 0.45f; // 0.25px for hardware Pen vs 0.67px for Mouse
        bool added = false;

        for (int i = intermediates.Count - 1; i >= 0; i--)
        {
            var ipt = intermediates[i];
            if (isPen && !ipt.IsInContact && !ipt.Properties.IsLeftButtonPressed && !ipt.Properties.IsEraser)
                continue;

            var rawPos = new PointF((float)ipt.Position.X, (float)ipt.Position.Y);
            var (snapped, _) = _ruler.SnapStylusPoint(rawPos);
            var filtered = isPen ? snapped : _strokeFilter.Filter(snapped, ipt.Timestamp / 1_000_000.0);
            float pressure = isPen ? Math.Clamp(ipt.Properties.Pressure, 0.05f, 1.0f) : 0.6f;

            if (_activeWetStroke.Points.Count > 0)
            {
                var last = _activeWetStroke.Points[^1];
                float dx = filtered.X - last.X;
                float dy = filtered.Y - last.Y;
                if (dx * dx + dy * dy < minStepSq && MathF.Abs(pressure - last.Pressure) < 0.05f)
                    continue;
            }

            _activeWetStroke.Points.Add(new InkPointData(filtered.X, filtered.Y, pressure, ipt.Properties.XTilt, ipt.Properties.YTilt, (long)(ipt.Timestamp / 1000UL)));
            added = true;

            if (_activeTool == ActiveToolMode.Pen && _inkMode != InkRecognitionMode.Ink && !_ruler.IsVisible)
            {
                if (Hypot(filtered.X - _lastHoldAnchor.X, filtered.Y - _lastHoldAnchor.Y) > 6f)
                {
                    _lastHoldAnchor = filtered;
                    _lastHoldMotionTickMs = Environment.TickCount64;
                    _holdToShapePreview = null;
                    _holdToShapeTimer.Stop();
                    _holdToShapeTimer.Start();
                }
            }
        }

        if (added) PageCanvas.Invalidate();
    }

    private void CommitOrResetDanglingStroke()
    {
        _capturedPointerId = null;
        _holdToShapeTimer.Stop();
        _isDraggingSelection = false;
        _activeLassoPoints.Clear();
        _spacerSplitY = null;
        _spacerDeltaY = 0f;
        _activeShapeDrag = null;
        _lastErasePoint = null;
        if (_history.IsInTransaction) _history.CommitTransaction();

        if (_activeWetStroke is { Points.Count: > 0 } wet)
        {
            _activeWetStroke = null;
            _renderCache.ResetWet();
            _history.Execute(new AddEntityCommand(_scene, wet));
            MarkDirty();
        }
        else
        {
            _activeWetStroke = null;
            _renderCache.ResetWet();
        }
        _holdToShapePreview = null;
        PageCanvas.Invalidate();
    }

    private void OnCanvasPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Pen)
        {
            _palmGuard.RecordPenActivity(Environment.TickCount64);
            if (!e.Pointer.IsInRange)
                SetDeskScrollForPen(false);
        }

        if (_capturedPointerId != e.Pointer.PointerId) return;
        e.Handled = true;
        _capturedPointerId = null;
        PageCanvas.ReleasePointerCapture(e.Pointer);
        _holdToShapeTimer.Stop();

        if (_isDraggingSelection)
        {
            _isDraggingSelection = false;
            if (MathF.Abs(_selectionDragTotalDx) > 0.5f || MathF.Abs(_selectionDragTotalDy) > 0.5f)
            {
                MarkDirty();
            }
            _activeSnapGuides.Clear();
            PageCanvas.Invalidate();
            return;
        }

        if (_activeTool == ActiveToolMode.Lasso)
        {
            if (_activeLassoPoints.Count >= 3)
            {
                var hits = PolylineLasso.SelectWithPolygon(_scene, _activeLassoPoints);
                _selectedEntityIds.Clear();
                foreach (var ent in hits) _selectedEntityIds.Add(ent.Id);
                RefreshSelectionBounds();
            }
            _activeLassoPoints.Clear();
            PageCanvas.Invalidate();
            return;
        }

        if (_activeTool == ActiveToolMode.Spacer && _spacerSplitY.HasValue)
        {
            if (MathF.Abs(_spacerDeltaY) > 6f)
            {
                var outcome = SpacerReflowEngine.ApplySpacer(_scene, _history, _spacerSplitY.Value, _spacerDeltaY, SpacerScope.OnePage);
                if (outcome.MovedOnCurrentPage > 0) MarkDirty();
            }
            _spacerSplitY = null;
            _spacerDeltaY = 0f;
            PageCanvas.Invalidate();
            return;
        }

        if (_activeTool == ActiveToolMode.Shape && _activeShapeDrag is not null)
        {
            var shape = _activeShapeDrag;
            _activeShapeDrag = null;
            _history.Execute(new AddEntityCommand(_scene, shape));
            MarkDirty();
            return;
        }

        if (_activeTool == ActiveToolMode.Eraser || _history.IsInTransaction)
        {
            _lastErasePoint = null;
            if (_history.IsInTransaction) _history.CommitTransaction();
            if (_eraserSettings.AutoReturnToPen && _activeTool == ActiveToolMode.Eraser)
            {
                _activeTool = ActiveToolMode.Pen;
                _eraserCursorPos = null;
                SyncToolbarUi();
            }
            PageCanvas.Invalidate();
            return;
        }

        // Ephemeral Laserpoint commit: keep on temporary overlay only (never persisted or added to scene)
        if (_activeTool == ActiveToolMode.Laser && _activeWetStroke is not null)
        {
            _ephemeralLaserStrokes.Add(_activeWetStroke);
            _activeWetStroke = null;
            _renderCache.ResetWet();
            PageCanvas.Invalidate();
            return;
        }

        // Standard Pen commit (with automatic Ink-to-Shape / Ink-to-Shape-and-Line recognition)
        EntityBase? committed = null;
        if (_holdToShapePreview is not null)
        {
            committed = _holdToShapePreview;
            _holdToShapePreview = null;
            _activeWetStroke = null;
        }
        else if (_activeWetStroke is not null)
        {
            var relPt = e.GetCurrentPoint(PageCanvas);
            bool relPen = relPt.PointerDeviceType == PointerDeviceType.Pen;
            var (relSnapped, _) = _ruler.SnapStylusPoint(new PointF((float)relPt.Position.X, (float)relPt.Position.Y));
            var relFiltered = relPen ? relSnapped : _strokeFilter.Filter(relSnapped, relPt.Timestamp / 1_000_000.0);
            if (_activeWetStroke.Points.Count > 0)
            {
                var last = _activeWetStroke.Points[^1];
                float dx = relFiltered.X - last.X;
                float dy = relFiltered.Y - last.Y;
                if (dx * dx + dy * dy >= 0.0625f)
                {
                    float relPressure = relPen ? Math.Clamp(relPt.Properties.Pressure, 0.05f, 1.0f) : 0.6f;
                    _activeWetStroke.Points.Add(new InkPointData(relFiltered.X, relFiltered.Y, relPressure, relPt.Properties.XTilt, relPt.Properties.YTilt, (long)(relPt.Timestamp / 1000UL)));
                }
            }

            if (_inkMode != InkRecognitionMode.Ink && !_ruler.IsVisible)
            {
                bool recLines = _inkMode == InkRecognitionMode.InkToShapeAndLine;
                var match = HoldToShapeRecognizer.TryRecognize(_activeWetStroke.Points, recognizeShapes: true, recognizeLines: recLines);
                if (match is not null)
                {
                    committed = HoldToShapeRecognizer.CreateShapeEntity(match, _activeWetStroke);
                    ShowToast($"Chuyển thành {match.Kind}");
                }
            }

            committed ??= _activeWetStroke;
            _activeWetStroke = null;
        }

        _renderCache.ResetWet();
        if (committed is not null)
        {
            _history.Execute(new AddEntityCommand(_scene, committed));
            MarkDirty();
        }
        PageCanvas.Invalidate();
    }

    private void ClearEphemeralLaserStrokes()
    {
        if (_ephemeralLaserStrokes.Count == 0 && _activeTool != ActiveToolMode.Laser) return;
        _ephemeralLaserStrokes.Clear();
        PageCanvas.Invalidate();
    }

    private void SwitchTool(ActiveToolMode nextTool)
    {
        if (_activeTool == ActiveToolMode.Laser && nextTool != ActiveToolMode.Laser)
            ClearEphemeralLaserStrokes();

        _activeTool = nextTool;
        if (nextTool != ActiveToolMode.Eraser) _eraserCursorPos = null;
        SyncToolbarUi();
    }

    private void RebuildPenPresetsStrip()
    {
        PenPresetsPanel.Children.Clear();

        for (int i = 0; i < _penPresets.Length; i++)
        {
            int idx = i;
            var preset = _penPresets[i];
            bool isSelected = i == _activePenPresetIndex && (_activeTool == ActiveToolMode.Pen || _activeTool == ActiveToolMode.Laser);
            var rgba = RgbaColor.FromHex(preset.ColorHex);
            var dotColor = Color.FromArgb(255, rgba.R, rgba.G, rgba.B);

            var btn = new Button
            {
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(999),
                BorderThickness = new Thickness(0),
                Background = _transparentBrush,
                Tag = idx
            };
            ToolTipService.SetToolTip(btn, $"{preset.Name} ({preset.WidthMm:0.0}mm • {Math.Round(preset.Opacity * 100)}%) — Bấm lại để tùy chỉnh");

            if (isSelected)
            {
                // Matches Reference Images 1 & 2: Active preset expands into big colored circle with crisp white/contrast nib icon
                btn.Width = 34;
                btn.Height = 34;
                btn.Background = new SolidColorBrush(dotColor);

                // Subtle ring for very light colors (e.g., white)
                double luminance = (0.299 * rgba.R + 0.587 * rgba.G + 0.114 * rgba.B) / 255.0;
                var nibStroke = luminance > 0.78
                    ? new SolidColorBrush(Color.FromArgb(255, 17, 24, 39))
                    : new SolidColorBrush(Colors.White);
                if (luminance > 0.85)
                {
                    btn.BorderBrush = new SolidColorBrush(Color.FromArgb(140, 100, 116, 139));
                    btn.BorderThickness = new Thickness(1.5);
                }

                btn.Content = CreateNibIconPath(preset.Kind, nibStroke);
            }
            else
            {
                // Compact colored dot proportional to stroke width (just like the reference strip!)
                btn.Width = 26;
                btn.Height = 34;
                double dotSize = Math.Clamp(6.0 + preset.WidthMm * 2.5, 7.0, 22.0);
                var ellipse = new Ellipse
                {
                    Width = dotSize,
                    Height = dotSize,
                    Fill = new SolidColorBrush(dotColor)
                };
                if (string.Equals(preset.ColorHex, "#FFFFFF", StringComparison.OrdinalIgnoreCase))
                {
                    ellipse.Stroke = new SolidColorBrush(Color.FromArgb(140, 100, 116, 139));
                    ellipse.StrokeThickness = 1;
                }
                btn.Content = ellipse;
            }

            btn.Click += OnPenPresetClick;
            PenPresetsPanel.Children.Add(btn);
        }
    }

    private static Microsoft.UI.Xaml.Shapes.Path CreateNibIconPath(PenKind kind, Brush stroke)
    {
        string pathData = kind switch
        {
            PenKind.Ballpoint => "M4,2 L14,2 L14,6 L11,13 L10,16 L8,16 L7,13 L4,6 Z M4,6 L14,6",
            PenKind.Pencil => "M5,2 L13,2 L13,6 L9,16 L5,6 Z M5,6 L7.5,8 L10.5,8 L13,6",
            PenKind.Calligraphy => "M4,2 L14,2 L14,6 L11,12 L11,15 L7,15 L7,12 L4,6 Z M4,6 L14,6 M7,12 L11,12",
            PenKind.HighlighterRound => "M5,2 L13,2 L13,7 L11,12 A2,2 0 0 1 7,12 L5,7 Z M5,7 L13,7",
            PenKind.HighlighterChisel => "M4,2 L14,2 L14,6 L12,11 L12,14 L6,16 L6,11 L4,6 Z M4,6 L14,6",
            _ => "M6,2 L12,2 L14,8 L9,16 L4,8 Z M9,9 L9,16"
        };

        var geom = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), pathData);
        return new Microsoft.UI.Xaml.Shapes.Path
        {
            Width = 17,
            Height = 17,
            Stretch = Stretch.Uniform,
            Stroke = stroke,
            StrokeThickness = 1.6,
            Data = geom
        };
    }

    private void OnPenPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not int idx) return;

        bool alreadyActivePen = _activeTool == ActiveToolMode.Pen && _activePenPresetIndex == idx;
        ClearEphemeralLaserStrokes();
        _activeTool = ActiveToolMode.Pen;
        _activePenPresetIndex = idx;
        _eraserCursorPos = null;
        SyncToolbarUi();

        if (alreadyActivePen)
        {
            bool show = PenFlyout.Visibility != Visibility.Visible;
            CloseAllFlyouts();
            if (show)
            {
                PenFlyout.LoadProfile(ActivePen);
                PenFlyout.Visibility = Visibility.Visible;
            }
        }
        else if (PenFlyout.Visibility == Visibility.Visible)
        {
            PenFlyout.LoadProfile(ActivePen);
        }
    }

    private void OnInkModeButtonClick(object sender, RoutedEventArgs e)
    {
        bool show = InkModeFlyout.Visibility != Visibility.Visible;
        CloseAllFlyouts();
        if (show)
        {
            InkModeFlyout.SetMode(_inkMode);
            InkModeFlyout.Visibility = Visibility.Visible;
        }
    }

    private void OnEraserButtonClick(object sender, RoutedEventArgs e)
    {
        bool alreadyActive = _activeTool == ActiveToolMode.Eraser;
        SwitchTool(ActiveToolMode.Eraser);
        if (alreadyActive)
        {
            bool show = EraserFlyout.Visibility != Visibility.Visible;
            CloseAllFlyouts();
            if (show)
            {
                EraserFlyout.LoadSettings(_eraserSettings);
                EraserFlyout.Visibility = Visibility.Visible;
            }
        }
        else
        {
            CloseAllFlyouts();
        }
    }

    private void OnLassoButtonClick(object sender, RoutedEventArgs e)
    {
        CloseAllFlyouts();
        SwitchTool(ActiveToolMode.Lasso);
    }

    private void OnSpacerButtonClick(object sender, RoutedEventArgs e)
    {
        CloseAllFlyouts();
        ContextDrawerOverlay.Visibility = Visibility.Collapsed;
        SwitchTool(ActiveToolMode.Spacer);
        ShowToast("Kéo dọc trên trang để thêm/bớt khoảng trống");
    }

    private void OnShapesButtonClick(object sender, RoutedEventArgs e)
    {
        bool alreadyActive = _activeTool == ActiveToolMode.Shape;
        SwitchTool(ActiveToolMode.Shape);
        if (alreadyActive)
        {
            bool show = ShapesFlyout.Visibility != Visibility.Visible;
            CloseAllFlyouts();
            if (show) ShapesFlyout.Visibility = Visibility.Visible;
        }
        else
        {
            CloseAllFlyouts();
        }
    }

    private void OnRulerButtonClick(object sender, RoutedEventArgs e)
    {
        ClearEphemeralLaserStrokes();
        if (!_ruler.IsVisible)
        {
            _ruler.IsVisible = true;
            _ruler.Kind = RulerKind.StraightRuler;
            ShowToast("Thước thẳng đang bật");
        }
        else if (_ruler.Kind == RulerKind.StraightRuler)
        {
            _ruler.Kind = RulerKind.Protractor;
            ShowToast("Thước đo góc đang bật");
        }
        else
        {
            _ruler.IsVisible = false;
        }
        SyncToolbarUi();
        PageCanvas.Invalidate();
    }

    private void OnLaserButtonClick(object sender, RoutedEventArgs e)
    {
        CloseAllFlyouts();
        if (_activeTool == ActiveToolMode.Laser)
        {
            ClearEphemeralLaserStrokes();
            _activeTool = ActiveToolMode.Pen;
            SyncToolbarUi();
            ShowToast("Đã tắt Laserpoint và xoá nét tạm");
        }
        else
        {
            _activeTool = ActiveToolMode.Laser;
            SyncToolbarUi();
            ShowToast($"Laserpoint đang bật ({ActivePen.Name}) — đổi bút để tự xoá nét");
        }
    }

    private async void OnPasteClipboardClick(object sender, RoutedEventArgs e)
    {
        await PasteFromClipboardAsync();
    }

    private async Task PasteFromClipboardAsync()
    {
        if (CurrentTab is null || CurrentPage is null)
        {
            CreateNotebookSession("Untitled");
            LoadTabIntoEditor(0);
            ShowEditorWorkspace();
        }

        try
        {
            var dataView = Clipboard.GetContent();
            if (dataView is null)
            {
                ShowToast("Clipboard đang trống");
                return;
            }

            if (dataView.Contains(StandardDataFormats.Bitmap))
            {
                var streamRef = await dataView.GetBitmapAsync();
                using var stream = await streamRef.OpenReadAsync();
                var decoder = await BitmapDecoder.CreateAsync(stream);
                using var softwareBitmap = await decoder.GetSoftwareBitmapAsync();

                using var pngStream = new InMemoryRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, pngStream);
                encoder.SetSoftwareBitmap(softwareBitmap);
                await encoder.FlushAsync();

                var pngBytes = new byte[pngStream.Size];
                pngStream.Seek(0);
                await pngStream.ReadAsync(pngBytes.AsBuffer(), (uint)pngBytes.Length, InputStreamOptions.None);

                string sha = await CurrentTab!.Store.StoreAssetAsync(pngBytes, ".png");

                pngStream.Seek(0);
                var canvasBmp = await CanvasBitmap.LoadAsync(PageCanvas, pngStream);
                _bitmapCache[$"{sha}.png"] = canvasBmp;

                var (pw, ph) = _scene.Paper.GetLogicalSize();
                float maxW = Math.Min(pw * 0.65f, 460f);
                float scale = Math.Min(1f, maxW / Math.Max(1f, (float)decoder.PixelWidth));
                float w = Math.Max(48f, decoder.PixelWidth * scale);
                float h = Math.Max(48f, decoder.PixelHeight * scale);
                float x = (pw - w) * 0.5f;
                float y = Math.Clamp((float)DeskScrollViewer.VerticalOffset / Math.Max(0.5f, DeskScrollViewer.ZoomFactor) + 80f, 48f, Math.Max(48f, ph - h - 48f));

                var imageEntity = new ImageEntity
                {
                    LayerId = _scene.GetDefaultInkLayerId(),
                    AssetSha256 = sha,
                    AssetExtension = ".png",
                    LocalRect = new RectF(x, y, w, h)
                };

                _history.Execute(new AddEntityCommand(_scene, imageEntity));
                _renderCache.InvalidateDry();
                PageCanvas.Invalidate();
                MarkDirty();
                ShowToast("Đã dán hình ảnh từ Clipboard");
                return;
            }

            if (dataView.Contains(StandardDataFormats.Text))
            {
                var text = (await dataView.GetTextAsync())?.Trim();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    var (pw, _) = _scene.Paper.GetLogicalSize();
                    float y = Math.Max(60f, (float)DeskScrollViewer.VerticalOffset / Math.Max(0.5f, DeskScrollViewer.ZoomFactor) + 90f);
                    var textEntity = new TextEntity
                    {
                        LayerId = _scene.GetDefaultInkLayerId(),
                        LocalRect = new RectF(72f, y, Math.Min(540f, pw - 144f), 110f),
                        PlainText = text,
                        FontFamily = "Segoe UI",
                        FontSizePx = 15f,
                        ColorHex = _isDarkMode ? "#F1F5F9" : "#0F172A"
                    };

                    _history.Execute(new AddEntityCommand(_scene, textEntity));
                    _catalogDb.IndexPageContent(CurrentTab!.Manifest.Id, CurrentPage!.Id, "typed_text", text, textEntity.ComputeWorldBounds());
                    MarkDirty();
                    ShowToast("Đã dán văn bản từ Clipboard");
                    return;
                }
            }

            ShowToast("Clipboard không có ảnh hoặc văn bản hỗ trợ");
        }
        catch (Exception ex)
        {
            ShowToast($"Không thể dán: {ex.Message}");
        }
    }

    private async void OnSaveNowClick(object sender, RoutedEventArgs e)
    {
        if (CurrentTab is null)
        {
            ShowToast("Chưa có ghi chú nào để lưu");
            return;
        }
        await SaveActiveNotebookAsync(isAutoSave: false);
        ShowToast("Đã lưu ghi chú");
    }

    private async void OnOpenSettingsClick(object sender, RoutedEventArgs e)
    {
        CloseAllFlyouts();
        var dlg = new SettingsDialog(_appSettings, _palmGuard.TouchInkingEnabled, _workspaceRoot)
        {
            XamlRoot = RootGrid.XamlRoot
        };
        var result = await dlg.ShowAsync();

        if (dlg.RequestedAction == SettingsQuickAction.OpenPaperSetup)
        {
            if (CurrentTab is not null)
            {
                PaperFlyout.LoadConfig(_scene.Paper);
                PaperFlyout.Visibility = Visibility.Visible;
            }
            return;
        }

        if (dlg.RequestedAction == SettingsQuickAction.OpenExport)
        {
            if (CurrentTab is not null) OnExportShareClick(sender, e);
            return;
        }

        if (dlg.RequestedAction == SettingsQuickAction.SaveNow)
        {
            if (CurrentTab is not null) await SaveActiveNotebookAsync(isAutoSave: false);
            return;
        }

        if (result == ContentDialogResult.Primary)
        {
            bool autoSaveChanged = _appSettings.AutoSaveEnabled != dlg.AutoSaveEnabled;
            bool darkChanged = _isDarkMode != dlg.IsDarkMode;

            _appSettings = _appSettings with
            {
                AutoSaveEnabled = dlg.AutoSaveEnabled,
                AutoSaveIntervalSeconds = 10,
                IsDarkMode = dlg.IsDarkMode
            };
            _settingsStore.Save(_appSettings);

            _palmGuard.TouchInkingEnabled = dlg.TouchInkingEnabled;

            if (_appSettings.AutoSaveEnabled)
            {
                _autoSaveTimer.Interval = TimeSpan.FromSeconds(_appSettings.AutoSaveIntervalSeconds);
                if (!_autoSaveTimer.IsEnabled) _autoSaveTimer.Start();
            }
            else
            {
                _autoSaveTimer.Stop();
            }

            if (darkChanged)
            {
                _isDarkMode = dlg.IsDarkMode;
                RootGrid.RequestedTheme = _isDarkMode ? ElementTheme.Dark : ElementTheme.Light;
                SyncToolbarUi();
                if (CurrentTab is not null)
                {
                    _history.Execute(new UpdatePaperCommand(_scene, _scene.Paper with
                    {
                        IsBlackPaper = _isDarkMode,
                        BackgroundHex = _isDarkMode ? "#16181D" : "#FDFCFA"
                    }));
                }
            }

            UpdateFooterStatus();
            if (autoSaveChanged)
                ShowToast(_appSettings.AutoSaveEnabled ? "Đã bật Auto-Save mỗi 10 giây" : "Đã tắt Auto-Save (lưu thủ công Ctrl+S)");
        }
    }

    private async void OnDocumentTitleClick(object sender, RoutedEventArgs e)
    {
        if (CurrentTab is null)
        {
            ShowGalleryWorkspace();
            return;
        }

        var box = new TextBox { Text = CurrentTab.Manifest.Title, PlaceholderText = "Tên ghi chú..." };
        var dlg = new ContentDialog
        {
            Title = "Đổi tên ghi chú",
            Content = box,
            PrimaryButtonText = "Lưu tên",
            CloseButtonText = "Huỷ",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot
        };

        if (await dlg.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(box.Text))
        {
            CurrentTab.Manifest.Title = box.Text.Trim();
            UpdateDocumentTitle();
            MarkDirty();
            if (_appSettings.AutoSaveEnabled) await SaveActiveNotebookAsync(isAutoSave: false);
            GalleryWorkspace.RefreshNotes();
        }
    }

    private void OnToggleWritingAreaClick(object sender, RoutedEventArgs e)
    {
        ContextDrawerOverlay.Visibility = Visibility.Collapsed;
        WritingPane.Visibility = WritingPane.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        PageCanvas.Invalidate();
    }

    private void OnTogglePaperFlyout(object sender, RoutedEventArgs e)
    {
        if (CurrentTab is null) return;
        ContextDrawerOverlay.Visibility = Visibility.Collapsed;
        bool show = PaperFlyout.Visibility != Visibility.Visible;
        CloseAllFlyouts();
        if (show)
        {
            PaperFlyout.LoadConfig(_scene.Paper);
            PaperFlyout.Visibility = Visibility.Visible;
        }
    }

    private void OnToggleGalleryClick(object sender, RoutedEventArgs e)
    {
        ContextDrawerOverlay.Visibility = Visibility.Collapsed;
        if (GalleryWorkspace.Visibility == Visibility.Visible && _openTabs.Count > 0)
            ShowEditorWorkspace();
        else
            ShowGalleryWorkspace();
    }

    private void ShowGalleryWorkspace()
    {
        ClearEphemeralLaserStrokes();
        CloseAllFlyouts();
        if (CurrentTab is not null) SnapshotCurrentPage();
        GalleryWorkspace.RefreshNotes();
        GalleryWorkspace.Visibility = Visibility.Visible;
        EditorWorkspace.Visibility = Visibility.Collapsed;
        UpdateDocumentTitle();
    }

    private void ShowEditorWorkspace()
    {
        if (_openTabs.Count == 0)
        {
            ShowGalleryWorkspace();
            return;
        }
        GalleryWorkspace.Visibility = Visibility.Collapsed;
        EditorWorkspace.Visibility = Visibility.Visible;
        UpdateDocumentTitle();
    }

    private void OnAddTabClick(object sender, RoutedEventArgs e)
    {
        ContextDrawerOverlay.Visibility = Visibility.Collapsed;
        CreateNotebookSession("Untitled");
        LoadTabIntoEditor(0);
        GalleryWorkspace.RefreshNotes();
        ShowEditorWorkspace();
    }

    private void CloseAllFlyouts()
    {
        PenFlyout.Visibility = Visibility.Collapsed;
        InkModeFlyout.Visibility = Visibility.Collapsed;
        EraserFlyout.Visibility = Visibility.Collapsed;
        PaperFlyout.Visibility = Visibility.Collapsed;
        ShapesFlyout.Visibility = Visibility.Collapsed;
    }

    private void SyncToolbarUi()
    {
        RebuildPenPresetsStrip();

        var accentBg = new SolidColorBrush(Color.FromArgb(255, 11, 92, 173));
        var accentFg = new SolidColorBrush(Colors.White);
        var normalFg = new SolidColorBrush(_isDarkMode
            ? Color.FromArgb(255, 241, 245, 249)
            : Color.FromArgb(255, 24, 34, 48));

        InkModeStarBadge.Visibility = _inkMode == InkRecognitionMode.Ink ? Visibility.Collapsed : Visibility.Visible;

        void StyleTool(Button btn, bool active)
        {
            btn.Background = active ? accentBg : _transparentBrush;
            btn.Foreground = active ? accentFg : normalFg;
        }

        StyleTool(RulerBtn, _ruler.IsVisible);
        StyleTool(ShapesBtn, _activeTool == ActiveToolMode.Shape);
        ShapesBtnIcon.Stroke = _activeTool == ActiveToolMode.Shape ? accentFg : normalFg;
        StyleTool(EraserBtn, _activeTool == ActiveToolMode.Eraser);
        StyleTool(LassoBtn, _activeTool == ActiveToolMode.Lasso);
        StyleTool(LaserBtn, _activeTool == ActiveToolMode.Laser);
        LaserBtnIcon.Stroke = _activeTool == ActiveToolMode.Laser ? accentFg : normalFg;
    }

    private void OnHoldToShapeTimerTick(object? sender, object e)
    {
        _holdToShapeTimer.Stop();
        if (_activeTool != ActiveToolMode.Pen || _activeWetStroke is null || _inkMode == InkRecognitionMode.Ink) return;
        bool recLines = _inkMode == InkRecognitionMode.InkToShapeAndLine;
        var match = HoldToShapeRecognizer.TryRecognize(_activeWetStroke.Points, recognizeShapes: true, recognizeLines: recLines);
        if (match is not null)
        {
            _holdToShapePreview = HoldToShapeRecognizer.CreateShapeEntity(match, _activeWetStroke);
            ShowToast($"Khớp hình: {match.Kind}");
            PageCanvas.Invalidate();
        }
    }

    private void ApplyEraseSegment(PointF e0, PointF e1)
    {
        float r = _eraserSettings.RadiusPx;
        var queryBox = RectF.FromLTRB(Math.Min(e0.X, e1.X) - r - 8f, Math.Min(e0.Y, e1.Y) - r - 8f, Math.Max(e0.X, e1.X) + r + 8f, Math.Max(e0.Y, e1.Y) + r + 8f);
        foreach (var entity in _scene.QueryVisibleEntities(queryBox))
        {
            if (entity.IsLocked) continue;
            if (entity is InkStrokeEntity stroke)
            {
                if (_eraserSettings.HighlighterOnly &&
                    stroke.PenKind is not (PenKind.HighlighterChisel or PenKind.HighlighterRound))
                    continue;
                if (_eraserSettings.Kind == EraserKind.WholeStroke)
                {
                    if (StrokeSplitter.IntersectsCapsule(stroke, e0, e1, r))
                        _history.Execute(new RemoveEntityCommand(_scene, stroke.Id));
                }
                else
                {
                    var split = StrokeSplitter.SplitStroke(stroke, e0, e1, r);
                    if (split.WasModified)
                        _history.Execute(new ReplaceEntitiesCommand(_scene, new[] { stroke }, split.ResultingStrokes, "Precision Segment Erase"));
                }
            }
            else if (!_eraserSettings.HighlighterOnly && entity is ShapeEntity)
            {
                _history.Execute(new RemoveEntityCommand(_scene, entity.Id));
            }
        }
    }

    private void RefreshSelectionBounds()
    {
        var entities = _selectedEntityIds.Select(id => _scene.GetEntity(id)).Where(x => x is not null).Cast<EntityBase>().ToList();
        _selectionBounds = PolylineLasso.ComputeCombinedBounds(entities);
        SelectionPill.Visibility = entities.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (entities.Count == 0) RecognitionCard.Visibility = Visibility.Collapsed;
    }

    private void ClearSelection()
    {
        _selectedEntityIds.Clear();
        _selectionBounds = RectF.Empty;
        _activeSnapGuides.Clear();
        SelectionPill.Visibility = Visibility.Collapsed;
        RecognitionCard.Visibility = Visibility.Collapsed;
    }

    private void DuplicateSelection()
    {
        if (_selectedEntityIds.Count == 0) return;
        _history.BeginTransaction("Duplicate Selection");
        var newIds = new List<Guid>();
        foreach (var id in _selectedEntityIds)
        {
            var e = _scene.GetEntity(id);
            if (e is null) continue;
            var clone = e.DeepClone();
            var copy = clone switch
            {
                InkStrokeEntity s => new InkStrokeEntity { LayerId = s.LayerId, PenKind = s.PenKind, ColorHex = s.ColorHex, BaseWidthPx = s.BaseWidthPx, Opacity = s.Opacity, PressureEnabled = s.PressureEnabled, Points = new(s.Points), Transform = s.Transform * Matrix3x2.CreateTranslation(20, 20) },
                ShapeEntity sh => new ShapeEntity { LayerId = sh.LayerId, ShapeKind = sh.ShapeKind, LocalRect = sh.LocalRect, StrokeColorHex = sh.StrokeColorHex, FillColorHex = sh.FillColorHex, StrokeWidthPx = sh.StrokeWidthPx, IsDashed = sh.IsDashed, Transform = sh.Transform * Matrix3x2.CreateTranslation(20, 20) },
                TextEntity t => new TextEntity { LayerId = t.LayerId, LocalRect = t.LocalRect, PlainText = t.PlainText, FontFamily = t.FontFamily, FontSizePx = t.FontSizePx, ColorHex = t.ColorHex, Transform = t.Transform * Matrix3x2.CreateTranslation(20, 20) },
                ImageEntity img => new ImageEntity { LayerId = img.LayerId, AssetSha256 = img.AssetSha256, AssetExtension = img.AssetExtension, LocalRect = img.LocalRect, CropNormalized = img.CropNormalized, Transform = img.Transform * Matrix3x2.CreateTranslation(20, 20) },
                _ => (EntityBase?)null
            };
            if (copy is not null)
            {
                _history.Execute(new AddEntityCommand(_scene, copy));
                newIds.Add(copy.Id);
            }
        }
        _history.CommitTransaction();
        _selectedEntityIds.Clear();
        _selectedEntityIds.AddRange(newIds);
        RefreshSelectionBounds();
        MarkDirty();
    }

    private void DeleteSelection()
    {
        if (_selectedEntityIds.Count == 0) return;
        _history.BeginTransaction("Delete Selection");
        foreach (var id in _selectedEntityIds.ToList())
            _history.Execute(new RemoveEntityCommand(_scene, id));
        _history.CommitTransaction();
        ClearSelection();
        MarkDirty();
    }

    private void OpenHandwritingRecognitionForSelection()
    {
        int strokes = _selectedEntityIds.Select(id => _scene.GetEntity(id)).OfType<InkStrokeEntity>().Count();
        RecognitionCard.ShowResult("Recognized handwritten note selection.", strokes);
        RecognitionCard.Visibility = Visibility.Visible;
    }

    private void ReplaceSelectionWithText(string text)
    {
        if (_selectedEntityIds.Count == 0 || _selectionBounds.IsEmpty || CurrentTab is null || CurrentPage is null) return;
        var toRemove = _selectedEntityIds.Select(id => _scene.GetEntity(id)).Where(x => x is not null).Cast<EntityBase>().ToList();
        var textEntity = new TextEntity
        {
            LayerId = _scene.GetDefaultInkLayerId(),
            LocalRect = new RectF(_selectionBounds.X, _selectionBounds.Y, Math.Max(220, _selectionBounds.Width), Math.Max(48, _selectionBounds.Height)),
            PlainText = text,
            FontFamily = "Segoe UI",
            FontSizePx = 15f,
            ColorHex = _isDarkMode ? "#F1F5F9" : "#0B1C30"
        };
        _history.Execute(new ReplaceEntitiesCommand(_scene, toRemove, new[] { textEntity }, "Convert Ink to Text"));
        _catalogDb.IndexPageContent(CurrentTab.Manifest.Id, CurrentPage.Id, "handwriting", text, textEntity.ComputeWorldBounds());
        ClearSelection();
        MarkDirty();
        ShowToast("Đã chuyển nét viết thành văn bản");
    }

    private async Task PromptInsertTextAtAsync(PointF pos)
    {
        var box = new TextBox { PlaceholderText = "Nhập nội dung văn bản...", AcceptsReturn = true, MinHeight = 72 };
        var dlg = new ContentDialog
        {
            Title = "Chèn văn bản",
            Content = box,
            PrimaryButtonText = "Chèn",
            CloseButtonText = "Huỷ",
            XamlRoot = RootGrid.XamlRoot
        };
        if (await dlg.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(box.Text))
        {
            var textEntity = new TextEntity
            {
                LayerId = _scene.GetDefaultInkLayerId(),
                LocalRect = new RectF(pos.X, pos.Y, 320, 96),
                PlainText = box.Text.Trim(),
                FontFamily = "Segoe UI",
                FontSizePx = 15f,
                ColorHex = ActivePen.ColorHex
            };
            _history.Execute(new AddEntityCommand(_scene, textEntity));
            MarkDirty();
        }
    }

    private async void OnExportShareClick(object sender, RoutedEventArgs e)
    {
        if (CurrentTab is null)
        {
            ShowToast("Chưa có ghi chú nào để xuất");
            return;
        }

        ContextDrawerOverlay.Visibility = Visibility.Collapsed;
        SnapshotCurrentPage();
        var dlg = new ExportDocumentDialog(CurrentTab.Pages, CurrentTab.ActivePageIndex) { XamlRoot = RootGrid.XamlRoot };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var exportDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "StitchInkExports");
        Directory.CreateDirectory(exportDir);
        var safeTitle = string.Concat(CurrentTab.Manifest.Title.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var opts = dlg.SelectedOptions;

        try
        {
            if (opts.Format == ExportFormat.InkNoteBackup)
            {
                await CurrentTab.Store.SaveManifestAsync(CurrentTab.Manifest);
                foreach (var pg in CurrentTab.Pages) await CurrentTab.Store.SavePageAsync(pg);
                var zipPath = Path.Combine(exportDir, $"{safeTitle}_{DateTime.Now:yyyyMMdd_HHmm}.inknote.zip");
                await VectorPdfExporter.ExportBackupZipAsync(CurrentTab.Store.BundleRoot, zipPath);
                ShowToast($"Đã xuất bản sao lưu: {Path.GetFileName(zipPath)}");
            }
            else
            {
                var pdfPath = Path.Combine(exportDir, $"{safeTitle}_{DateTime.Now:yyyyMMdd_HHmm}.pdf");
                await VectorPdfExporter.ExportVectorPdfAsync(CurrentTab.Pages, pdfPath, CurrentTab.Manifest.Title, opts);
                ShowToast($"Đã xuất PDF: {Path.GetFileName(pdfPath)}");
            }
        }
        catch (Exception ex)
        {
            ShowToast($"Xuất file thất bại: {ex.Message}");
        }
    }

    private void ShowToast(string message)
    {
        StatusToastText.Text = message;
        StatusToast.Visibility = Visibility.Visible;
    }

    private void ClearActivePage()
    {
        var (w, h) = _scene.Paper.GetLogicalSize();
        var all = _scene.QueryVisibleEntities(new RectF(0, 0, w, h));
        if (all.Count == 0) return;
        _history.BeginTransaction("Clear Page");
        foreach (var entity in all) _history.Execute(new RemoveEntityCommand(_scene, entity.Id));
        _history.CommitTransaction();
        MarkDirty();
    }

    private void OnUndoClick(object sender, RoutedEventArgs e) => _history.Undo();
    private void OnRedoClick(object sender, RoutedEventArgs e) => _history.Redo();

    private async void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (ctrl)
        {
            if (e.Key == VirtualKey.Z) { _history.Undo(); e.Handled = true; }
            else if (e.Key == VirtualKey.Y) { _history.Redo(); e.Handled = true; }
            else if (e.Key == VirtualKey.S) { await SaveActiveNotebookAsync(isAutoSave: false); ShowToast("Đã lưu ghi chú"); e.Handled = true; }
            else if (e.Key == VirtualKey.V && EditorWorkspace.Visibility == Visibility.Visible) { await PasteFromClipboardAsync(); e.Handled = true; }
            return;
        }

        if (GalleryWorkspace.Visibility == Visibility.Visible) return;

        switch (e.Key)
        {
            case VirtualKey.Number1: ClearEphemeralLaserStrokes(); _activeTool = ActiveToolMode.Pen; _activePenPresetIndex = 0; SyncToolbarUi(); break;
            case VirtualKey.Number2: ClearEphemeralLaserStrokes(); _activeTool = ActiveToolMode.Pen; _activePenPresetIndex = 1; SyncToolbarUi(); break;
            case VirtualKey.Number3: ClearEphemeralLaserStrokes(); _activeTool = ActiveToolMode.Pen; _activePenPresetIndex = 2; SyncToolbarUi(); break;
            case VirtualKey.Number4: ClearEphemeralLaserStrokes(); _activeTool = ActiveToolMode.Pen; _activePenPresetIndex = 3; SyncToolbarUi(); break;
            case VirtualKey.E: SwitchTool(ActiveToolMode.Eraser); break;
            case VirtualKey.S: SwitchTool(ActiveToolMode.Lasso); break;
            case VirtualKey.L: OnLaserButtonClick(sender, new RoutedEventArgs()); break;
            case VirtualKey.Delete: DeleteSelection(); break;
            case VirtualKey.Escape: CloseAllFlyouts(); ClearSelection(); ClearEphemeralLaserStrokes(); PageCanvas.Invalidate(); break;
        }
    }

    private void OnToggleDrawerClick(object sender, RoutedEventArgs e)
    {
        if (GalleryWorkspace.Visibility == Visibility.Visible)
        {
            if (_openTabs.Count > 0) ShowEditorWorkspace();
            return;
        }

        CloseAllFlyouts();
        ContextDrawerOverlay.Visibility = ContextDrawerOverlay.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void OnSelectPagesDrawer(object sender, RoutedEventArgs e)
    {
        PagesDrawerPanel.Visibility = Visibility.Visible;
        LayersDrawerPanel.Visibility = Visibility.Collapsed;
    }

    private void OnSelectLayersDrawer(object sender, RoutedEventArgs e)
    {
        PagesDrawerPanel.Visibility = Visibility.Collapsed;
        LayersDrawerPanel.Visibility = Visibility.Visible;
        if (_layersDrawerDirty) RebuildLayersDrawer();
    }

    private void RebuildLayersDrawer()
    {
        LayersStack.Children.Clear();
        foreach (var layer in _scene.OrderedLayers.Reverse())
        {
            var chk = new CheckBox { Content = layer.Name, IsChecked = layer.IsVisible, Tag = layer.Id };
            chk.Checked += (_, _) => _scene.SetLayerVisibility(layer.Id, true);
            chk.Unchecked += (_, _) => _scene.SetLayerVisibility(layer.Id, false);
            LayersStack.Children.Add(chk);
        }
        _layersDrawerDirty = false;
    }

    private void OnAddPageClick(object sender, RoutedEventArgs e)
    {
        if (CurrentTab is null || GalleryWorkspace.Visibility == Visibility.Visible)
        {
            CreateNotebookSession("Untitled");
            LoadTabIntoEditor(0);
            GalleryWorkspace.RefreshNotes();
            ShowEditorWorkspace();
            return;
        }

        ClearEphemeralLaserStrokes();
        SnapshotCurrentPage();
        var newPage = PageModel.CreateDefault($"Trang {CurrentTab.Pages.Count + 1:D2} • {CurrentTab.Manifest.Title}", _scene.Paper);
        CurrentTab.Pages.Add(newPage);
        CurrentTab.Manifest.PageOrder.Add(newPage.Id);
        _pageVms.Add(new PageItemViewModel { Model = newPage });
        PageCountBadge.Text = _pageVms.Count.ToString();
        PagesListView.SelectedIndex = _pageVms.Count - 1;
        UpdateDocumentTitle();
        MarkDirty();
        ShowToast($"Đã thêm trang {CurrentTab.Pages.Count}");
    }

    private void OnSelectedPageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressPageSelection || CurrentTab is null) return;
        int idx = PagesListView.SelectedIndex;
        if (idx < 0 || idx >= CurrentTab.Pages.Count || idx == CurrentTab.ActivePageIndex) return;

        ClearEphemeralLaserStrokes();
        SnapshotCurrentPage();
        CurrentTab.ActivePageIndex = idx;
        ClearSelection();
        _history.Clear();

        _suppressDirtyTracking = true;
        _suppressSceneInvalidation = true;
        try
        {
            _scene.LoadFromPage(CurrentPage!);
            SyncPaperDimensions(invalidateCanvas: false);
        }
        finally
        {
            _suppressSceneInvalidation = false;
            _suppressDirtyTracking = false;
        }

        _renderCache.InvalidateAll();
        PageCanvas.Invalidate();
        _ = PreloadCurrentPageImagesAsync();
        _layersDrawerDirty = true;
        if (LayersDrawerPanel.Visibility == Visibility.Visible) RebuildLayersDrawer();
        UpdateDocumentTitle();
    }

    private void OnZoomInClick(object sender, RoutedEventArgs e)
    {
        float next = Math.Min(4.0f, DeskScrollViewer.ZoomFactor + 0.25f);
        DeskScrollViewer.ChangeView(null, null, next);
        ZoomPercentText.Text = $"{Math.Round(next * 100)}%";
    }

    private void OnZoomOutClick(object sender, RoutedEventArgs e)
    {
        float next = Math.Max(0.5f, DeskScrollViewer.ZoomFactor - 0.25f);
        DeskScrollViewer.ChangeView(null, null, next);
        ZoomPercentText.Text = $"{Math.Round(next * 100)}%";
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _autoSaveTimer.Stop();
        _holdToShapeTimer.Stop();

        if (_appSettings.AutoSaveEnabled && _hasUnsavedChanges && CurrentTab is not null)
        {
            try
            {
                SnapshotCurrentPage();
                var tab = CurrentTab;
                var pagesSnapshot = tab.Pages.ToList();
                Task.Run(async () =>
                {
                    await tab.Store.SaveManifestAsync(tab.Manifest).ConfigureAwait(false);
                    foreach (var pg in pagesSnapshot)
                        await tab.Store.SavePageAsync(pg).ConfigureAwait(false);
                }).Wait(TimeSpan.FromSeconds(3));
                _catalogDb.UpsertNote(tab.Manifest, 4096);
            }
            catch
            {
            }
        }

        foreach (var bmp in _bitmapCache.Values) bmp.Dispose();
        _bitmapCache.Clear();
        _renderCache.Dispose();
        _catalogDb.Dispose();
    }

    private static float Hypot(float dx, float dy) => MathF.Sqrt(dx * dx + dy * dy);

    private static PointerSourceKind ToPointerSource(PointerDeviceType type) => type switch
    {
        PointerDeviceType.Pen => PointerSourceKind.Pen,
        PointerDeviceType.Touch => PointerSourceKind.Touch,
        _ => PointerSourceKind.Mouse
    };
}
