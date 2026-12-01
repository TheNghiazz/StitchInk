using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using InkFlow.Core.Models;
using InkFlow.Storage.Bundle;
using InkFlow.Storage.Database;
using StitchInk.V2.App.Controls;
using StitchInk.V2.App.Services;
using IOPath = System.IO.Path;

namespace StitchInk.V2.App.Views;

public partial class BrowseView : UserControl
{
    private SqliteCatalogDb? _catalogDb;
    private PdfBackgroundService? _pdfService;
    private string _workspaceRoot = string.Empty;

    private string _activeProject = "Default";
    private string _activeFolder = "Chung";
    private readonly HashSet<Guid> _selectedNoteIds = [];
    private CancellationTokenSource? _thumbCts;

    public event Action? BackRequested;
    public event Action<Guid>? OpenNoteRequested;
    public event Action<string, string>? CreateNewNoteRequested;
    public event Action<Guid, string>? RenameNoteRequested;
    public event Action<Guid>? DeleteNoteRequested;

    public BrowseView()
    {
        InitializeComponent();
    }

    public void Initialize(SqliteCatalogDb catalogDb, string workspaceRoot, PdfBackgroundService pdfService)
    {
        _catalogDb = catalogDb;
        _workspaceRoot = workspaceRoot;
        _pdfService = pdfService;
    }

    public void RefreshWorkspace(string? preferredProject = null)
    {
        if (_catalogDb is null) return;

        var projects = _catalogDb.ListProjects();
        if (!string.IsNullOrWhiteSpace(preferredProject) && projects.Contains(preferredProject))
        {
            _activeProject = preferredProject;
        }
        else if (!projects.Contains(_activeProject))
        {
            _activeProject = projects[0];
        }

        _selectedNoteIds.Clear();
        BuildProjectsSidebar(projects);
        BuildFoldersWorkspace();
    }

    private void BuildProjectsSidebar(List<string> projects)
    {
        ProjectsPanel.Children.Clear();
        foreach (var proj in projects)
        {
            bool isActive = string.Equals(proj, _activeProject, StringComparison.Ordinal);
            var btn = new Button
            {
                Content = proj,
                Focusable = false,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(12, 9, 12, 9),
                Margin = new Thickness(8, 2, 8, 2),
                FontSize = 13,
                FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = isActive ? Brushes.White : new SolidColorBrush(Color.FromRgb(15, 23, 42)),
                Background = isActive
                    ? new SolidColorBrush(Color.FromRgb(11, 92, 173))
                    : Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand
            };
            btn.Template = CreateFlatListButtonTemplate(isActive);
            btn.Click += (_, _) =>
            {
                _activeProject = proj;
                _selectedNoteIds.Clear();
                BuildProjectsSidebar(_catalogDb!.ListProjects());
                BuildFoldersWorkspace();
            };
            ProjectsPanel.Children.Add(btn);
        }

        BtnRenameProject.IsEnabled = projects.Count > 0;
        BtnDeleteProject.IsEnabled = projects.Count > 1;
    }

    private static ControlTemplate CreateFlatListButtonTemplate(bool isActive)
    {
        var template = new ControlTemplate(typeof(Button));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));

        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Left);
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);

        template.VisualTree = border;
        if (!isActive)
        {
            var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(BackgroundProperty, new SolidColorBrush(Color.FromRgb(241, 245, 249))));
            template.Triggers.Add(hover);
        }
        return template;
    }

    private void BuildFoldersWorkspace()
    {
        if (_catalogDb is null) return;

        _thumbCts?.Cancel();
        var cts = new CancellationTokenSource();
        _thumbCts = cts;

        FoldersContentPanel.Children.Clear();

        string search = SearchBox.Text.Trim();
        var allNotes = _catalogDb.ListNotes();
        var projectNotes = allNotes
            .Where(n => string.Equals(SqliteCatalogDb.ParseFolderPath(n.FolderPath).Project, _activeProject, StringComparison.Ordinal))
            .ToList();

        var folders = _catalogDb.ListFolders(_activeProject);
        foreach (var n in projectNotes)
        {
            var (_, f) = SqliteCatalogDb.ParseFolderPath(n.FolderPath);
            if (!folders.Contains(f)) folders.Add(f);
        }
        if (folders.Count == 0) folders.Add("Chung");
        if (!folders.Contains(_activeFolder)) _activeFolder = folders[0];

        var thumbTargets = new List<(CatalogNoteSummary Note, Image ImgControl, Border FallbackPaper)>();

        foreach (var folderName in folders)
        {
            var folderNotes = projectNotes
                .Where(n => string.Equals(SqliteCatalogDb.ParseFolderPath(n.FolderPath).Folder, folderName, StringComparison.Ordinal))
                .Where(n => string.IsNullOrWhiteSpace(search)
                            || n.Title.Contains(search, StringComparison.OrdinalIgnoreCase)
                            || folderName.Contains(search, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (!string.IsNullOrWhiteSpace(search) && folderNotes.Count == 0)
                continue;

            // Folder header row (Folder name + subtle actions + 1px bottom line)
            var headerGrid = new Grid { Margin = new Thickness(0, 6, 0, 12) };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var folderTitle = new TextBlock
            {
                Text = folderName,
                FontSize = 16,
                FontWeight = FontWeights.Normal,
                Foreground = new SolidColorBrush(Color.FromRgb(17, 24, 39)),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(folderTitle, 0);
            headerGrid.Children.Add(folderTitle);

            var folderActions = new StackPanel { Orientation = Orientation.Horizontal };
            var addHereBtn = new Button
            {
                Content = "+ Note",
                Style = (Style)FindResource("BrowseBarBtn"),
                FontSize = 11.5,
                Padding = new Thickness(8, 3, 8, 3),
                Foreground = new SolidColorBrush(Color.FromRgb(75, 85, 99))
            };
            addHereBtn.Click += (_, _) =>
            {
                _activeFolder = folderName;
                string title = PromptTextDialog.Show(
                    Window.GetWindow(this),
                    "Tạo ghi chú mới",
                    $"Tên ghi chú trong thư mục \"{folderName}\":",
                    $"Ghi chú {DateTime.Now:dd-MM HH:mm}") ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(title))
                    CreateNewNoteRequested?.Invoke(SqliteCatalogDb.CombineFolderPath(_activeProject, folderName), title.Trim());
            };
            folderActions.Children.Add(addHereBtn);

            var renameFolderBtn = new Button
            {
                Content = "Đổi tên",
                Style = (Style)FindResource("BrowseBarBtn"),
                FontSize = 11.5,
                Padding = new Thickness(8, 3, 8, 3),
                Foreground = new SolidColorBrush(Color.FromRgb(75, 85, 99))
            };
            renameFolderBtn.Click += (_, _) =>
            {
                string? next = PromptTextDialog.Show(
                    Window.GetWindow(this),
                    "Đổi tên thư mục",
                    "Tên thư mục mới:",
                    folderName);
                if (!string.IsNullOrWhiteSpace(next) && _catalogDb.RenameFolder(_activeProject, folderName, next))
                {
                    if (_activeFolder == folderName) _activeFolder = next.Trim();
                    BuildFoldersWorkspace();
                }
            };
            folderActions.Children.Add(renameFolderBtn);

            Grid.SetColumn(folderActions, 1);
            headerGrid.Children.Add(folderActions);

            var headerBorder = new Border
            {
                BorderBrush = new SolidColorBrush(Color.FromRgb(209, 213, 219)),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Child = headerGrid
            };
            FoldersContentPanel.Children.Add(headerBorder);

            // WrapPanel of Note Cards
            var wrap = new WrapPanel { Margin = new Thickness(0, 4, 0, 18) };
            foreach (var note in folderNotes)
            {
                var (card, imgCtrl, paperFallback) = CreateNoteCard(note, folderName);
                wrap.Children.Add(card);
                thumbTargets.Add((note, imgCtrl, paperFallback));
            }

            if (folderNotes.Count == 0)
            {
                wrap.Children.Add(new TextBlock
                {
                    Text = "Thư mục trống — bấm \"+ Note\" hoặc \"New Note\" để tạo ghi chú mới.",
                    FontSize = 12.5,
                    Foreground = new SolidColorBrush(Color.FromRgb(107, 114, 128)),
                    Margin = new Thickness(0, 6, 0, 10)
                });
            }

            FoldersContentPanel.Children.Add(wrap);
        }

        if (FoldersContentPanel.Children.Count == 0)
        {
            FoldersContentPanel.Children.Add(new TextBlock
            {
                Text = "Không tìm thấy ghi chú phù hợp.",
                FontSize = 14,
                Foreground = new SolidColorBrush(Color.FromRgb(107, 114, 128)),
                Margin = new Thickness(0, 24, 0, 0)
            });
        }

        _ = LoadThumbnailsAsync(thumbTargets, cts.Token);
    }

    private (Border Card, Image PreviewImage, Border PaperFallback) CreateNoteCard(CatalogNoteSummary note, string folderName)
    {
        bool isSelected = _selectedNoteIds.Contains(note.Id);

        var cardShadow = new DropShadowEffect
        {
            Color = Color.FromRgb(15, 23, 42),
            BlurRadius = 8,
            ShadowDepth = 1.5,
            Opacity = 0.06
        };

        var outer = new Border
        {
            Width = 196,
            Height = 266,
            Margin = new Thickness(0, 0, 18, 18),
            CornerRadius = new CornerRadius(8),
            Background = Brushes.White,
            BorderBrush = isSelected
                ? new SolidColorBrush(Color.FromRgb(11, 92, 173))
                : new SolidColorBrush(Color.FromRgb(226, 232, 240)),
            BorderThickness = new Thickness(isSelected ? 2 : 1),
            Cursor = Cursors.Hand,
            Effect = cardShadow
        };
        UiMotion.AttachCardHoverMotion(outer, cardShadow);

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Preview canvas area
        var previewHost = new Grid { Margin = new Thickness(2, 2, 2, 0), ClipToBounds = true, Background = Brushes.White };
        var paperFallback = new Border { Background = new SolidColorBrush(Color.FromRgb(253, 252, 250)), CornerRadius = new CornerRadius(6, 6, 0, 0) };
        var previewImage = new Image { Stretch = Stretch.UniformToFill, Opacity = 0.0 };
        RenderOptions.SetBitmapScalingMode(previewImage, BitmapScalingMode.HighQuality);

        previewHost.Children.Add(paperFallback);
        previewHost.Children.Add(previewImage);

        // Top-right selection checkmark circle (Flaticon IconCheck + pop animation)
        var checkCircle = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(13),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 8, 8, 0),
            Background = isSelected
                ? new SolidColorBrush(Color.FromRgb(11, 92, 173))
                : new SolidColorBrush(Color.FromArgb(195, 226, 232, 240)),
            Opacity = isSelected ? 1.0 : 0.72,
            ToolTip = "Chọn ghi chú"
        };
        checkCircle.Child = new System.Windows.Shapes.Path
        {
            Width = 11,
            Height = 11,
            Stretch = Stretch.Uniform,
            Fill = Brushes.White,
            Data = (Geometry)Application.Current.FindResource("IconCheck")
        };

        checkCircle.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (_selectedNoteIds.Contains(note.Id)) _selectedNoteIds.Remove(note.Id);
            else _selectedNoteIds.Add(note.Id);

            bool nowSel = _selectedNoteIds.Contains(note.Id);
            outer.BorderBrush = nowSel
                ? new SolidColorBrush(Color.FromRgb(11, 92, 173))
                : new SolidColorBrush(Color.FromRgb(226, 232, 240));
            outer.BorderThickness = new Thickness(nowSel ? 2 : 1);
            checkCircle.Background = nowSel
                ? new SolidColorBrush(Color.FromRgb(11, 92, 173))
                : new SolidColorBrush(Color.FromArgb(195, 226, 232, 240));
            checkCircle.Opacity = nowSel ? 1.0 : 0.72;
            UiMotion.AnimatePopConfirm(checkCircle, 0.78, 165);
        };

        previewHost.Children.Add(checkCircle);
        Grid.SetRow(previewHost, 0);
        rootGrid.Children.Add(previewHost);

        // Card footer (Title)
        var titleBlock = new TextBlock
        {
            Text = note.Title,
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(31, 41, 55)),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(10, 8, 10, 10)
        };
        Grid.SetRow(titleBlock, 1);
        rootGrid.Children.Add(titleBlock);

        outer.Child = rootGrid;
        outer.MouseLeftButtonUp += (_, e) =>
        {
            if (e.Handled) return;
            _activeFolder = folderName;
            OpenNoteRequested?.Invoke(note.Id);
        };

        // Right-click context menu on card
        var menu = new ContextMenu();
        var miOpen = new MenuItem { Header = "Mở ghi chú" };
        miOpen.Click += (_, _) => OpenNoteRequested?.Invoke(note.Id);
        var miRename = new MenuItem { Header = "Đổi tên" };
        miRename.Click += (_, _) => RenameSingleNote(note);
        var miMove = new MenuItem { Header = "Chuyển thư mục..." };
        miMove.Click += (_, _) => MoveNotesToFolder([note.Id]);
        var miDelete = new MenuItem { Header = "Xóa ghi chú" };
        miDelete.Click += (_, _) => DeleteNotes([note.Id], note.Title);
        menu.Items.Add(miOpen);
        menu.Items.Add(miRename);
        menu.Items.Add(miMove);
        menu.Items.Add(new Separator());
        menu.Items.Add(miDelete);
        outer.ContextMenu = menu;

        return (outer, previewImage, paperFallback);
    }

    private async Task LoadThumbnailsAsync(
        List<(CatalogNoteSummary Note, Image ImgControl, Border FallbackPaper)> targets,
        CancellationToken ct)
    {
        foreach (var (note, imgCtrl, _) in targets)
        {
            if (ct.IsCancellationRequested) return;
            try
            {
                string bundleDir = IOPath.Combine(_workspaceRoot, $"{note.Id:N}.inknote");
                if (!Directory.Exists(bundleDir)) continue;
                var store = new DocumentBundleStore(bundleDir);
                var manifest = await store.LoadManifestAsync(ct);
                if (manifest is null || manifest.PageOrder.Count == 0) continue;

                var firstPage = await store.LoadPageAsync(manifest.PageOrder[0], ct);
                if (firstPage is null || ct.IsCancellationRequested) continue;

                var pdfEntity = firstPage.Entities.OfType<PdfPageEntity>().FirstOrDefault();
                BitmapSource? bgBitmap = null;
                if (pdfEntity is not null && _pdfService is not null && !string.IsNullOrWhiteSpace(pdfEntity.PdfAssetSha256))
                {
                    string pdfPath = store.GetAssetPath(pdfEntity.PdfAssetSha256, ".pdf");
                    if (File.Exists(pdfPath))
                    {
                        var rendered = await _pdfService.RenderPageBgraAsync(pdfPath, pdfEntity.PdfPageIndex, 380f, 520f, ct);
                        if (rendered is not null)
                        {
                            bgBitmap = BitmapSource.Create(
                                rendered.Width,
                                rendered.Height,
                                96,
                                96,
                                PixelFormats.Pbgra32,
                                null,
                                rendered.BgraPixels,
                                rendered.Width * 4);
                            bgBitmap.Freeze();
                        }
                    }
                }

                if (ct.IsCancellationRequested) return;
                var thumb = PageThumbnailRenderer.Render(firstPage, bgBitmap, 240, 320);
                imgCtrl.Source = thumb;
                UiMotion.FadeInElement(imgCtrl, 185);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                // Keep clean paper fallback if thumbnail fails
            }
        }
    }

    // =========================================================================
    //  TOP BAR & POPUP COMMANDS
    // =========================================================================

    private void OnBackClick(object sender, RoutedEventArgs e) => BackRequested?.Invoke();

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        bool empty = string.IsNullOrEmpty(SearchBox.Text);
        SearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        BtnClearSearch.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        BuildFoldersWorkspace();
    }

    private void OnClearSearchClick(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void OnNewNoteClick(object sender, RoutedEventArgs e)
    {
        string? title = PromptTextDialog.Show(
            Window.GetWindow(this),
            "New Note",
            $"Tên ghi chú mới (Project: {_activeProject} / {_activeFolder}):",
            $"Ghi chú {DateTime.Now:dd-MM HH:mm}");
        if (string.IsNullOrWhiteSpace(title)) return;
        CreateNewNoteRequested?.Invoke(SqliteCatalogDb.CombineFolderPath(_activeProject, _activeFolder), title.Trim());
    }

    private void OnNewFolderClick(object sender, RoutedEventArgs e)
    {
        if (_catalogDb is null) return;
        string? name = PromptTextDialog.Show(
            Window.GetWindow(this),
            "New Folder",
            $"Tên thư mục mới trong \"{_activeProject}\":",
            string.Empty);
        if (string.IsNullOrWhiteSpace(name)) return;
        if (_catalogDb.CreateFolder(_activeProject, name))
        {
            _activeFolder = name.Trim();
            BuildFoldersWorkspace();
        }
        else
        {
            MessageBox.Show("Thư mục này đã tồn tại hoặc tên không hợp lệ.", "Browse", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void OnNewProjectClick(object sender, RoutedEventArgs e)
    {
        if (_catalogDb is null) return;
        string? name = PromptTextDialog.Show(
            Window.GetWindow(this),
            "New Project",
            "Tên Project mới:",
            string.Empty);
        if (string.IsNullOrWhiteSpace(name)) return;
        if (_catalogDb.CreateProject(name))
        {
            _activeProject = name.Trim();
            _activeFolder = "Chung";
            BuildProjectsSidebar(_catalogDb.ListProjects());
            BuildFoldersWorkspace();
        }
        else
        {
            MessageBox.Show("Project đã tồn tại hoặc tên không hợp lệ.", "Browse", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void OnRenameProjectClick(object sender, RoutedEventArgs e)
    {
        if (_catalogDb is null) return;
        string? next = PromptTextDialog.Show(
            Window.GetWindow(this),
            "Rename Project",
            "Tên Project mới:",
            _activeProject);
        if (string.IsNullOrWhiteSpace(next)) return;
        if (_catalogDb.RenameProject(_activeProject, next))
        {
            _activeProject = next.Trim();
            BuildProjectsSidebar(_catalogDb.ListProjects());
            BuildFoldersWorkspace();
        }
        else
        {
            MessageBox.Show("Không thể đổi tên Project (tên trùng hoặc không hợp lệ).", "Browse", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnDeleteProjectClick(object sender, RoutedEventArgs e)
    {
        if (_catalogDb is null) return;
        var projects = _catalogDb.ListProjects();
        if (projects.Count <= 1)
        {
            MessageBox.Show("Cần giữ lại ít nhất 1 Project.", "Delete Project", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var confirm = MessageBox.Show(
            $"Xóa Project \"{_activeProject}\" và toàn bộ ghi chú bên trong?",
            "Delete Project",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        var deletedIds = _catalogDb.DeleteProject(_activeProject);
        foreach (var id in deletedIds)
        {
            DeleteNoteRequested?.Invoke(id);
        }

        var remaining = _catalogDb.ListProjects();
        _activeProject = remaining[0];
        _selectedNoteIds.Clear();
        BuildProjectsSidebar(remaining);
        BuildFoldersWorkspace();
    }

    private void OnMoreClick(object sender, RoutedEventArgs e)
    {
        int count = _selectedNoteIds.Count;
        SelectedCountHint.Text = count == 0
            ? "Chọn thẻ (dấu ✓) để thao tác"
            : $"Đã chọn {count} ghi chú";
        BtnRenameSelectedNote.IsEnabled = count == 1;
        BtnMoveSelectedNote.IsEnabled = count >= 1;
        BtnDeleteSelectedNotes.IsEnabled = count >= 1;
        MoreActionsPopup.IsOpen = !MoreActionsPopup.IsOpen;
    }

    private void OnRenameSelectedNoteClick(object sender, RoutedEventArgs e)
    {
        MoreActionsPopup.IsOpen = false;
        if (_catalogDb is null || _selectedNoteIds.Count != 1) return;
        Guid id = _selectedNoteIds.First();
        var note = _catalogDb.ListNotes().FirstOrDefault(n => n.Id == id);
        if (note is not null) RenameSingleNote(note);
    }

    private void OnMoveSelectedNoteClick(object sender, RoutedEventArgs e)
    {
        MoreActionsPopup.IsOpen = false;
        if (_selectedNoteIds.Count == 0) return;
        MoveNotesToFolder(_selectedNoteIds.ToList());
    }

    private void OnDeleteSelectedNotesClick(object sender, RoutedEventArgs e)
    {
        MoreActionsPopup.IsOpen = false;
        if (_selectedNoteIds.Count == 0) return;
        DeleteNotes(_selectedNoteIds.ToList(), $"{_selectedNoteIds.Count} ghi chú đã chọn");
    }

    private void RenameSingleNote(CatalogNoteSummary note)
    {
        string? next = PromptTextDialog.Show(Window.GetWindow(this), "Đổi tên ghi chú", "Tên ghi chú mới:", note.Title);
        if (string.IsNullOrWhiteSpace(next) || next.Trim() == note.Title) return;
        RenameNoteRequested?.Invoke(note.Id, next.Trim());
        BuildFoldersWorkspace();
    }

    private void MoveNotesToFolder(List<Guid> ids)
    {
        if (_catalogDb is null || ids.Count == 0) return;
        string? folder = PromptTextDialog.Show(
            Window.GetWindow(this),
            "Chuyển thư mục",
            $"Nhập tên thư mục đích trong Project \"{_activeProject}\":",
            _activeFolder);
        if (string.IsNullOrWhiteSpace(folder)) return;

        string targetPath = SqliteCatalogDb.CombineFolderPath(_activeProject, folder.Trim());
        foreach (var id in ids)
        {
            _catalogDb.UpdateNoteFolder(id, targetPath);
        }
        _selectedNoteIds.Clear();
        BuildFoldersWorkspace();
    }

    private void DeleteNotes(List<Guid> ids, string label)
    {
        var res = MessageBox.Show($"Xóa {label}?", "Xác nhận xóa", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes) return;

        foreach (var id in ids)
        {
            DeleteNoteRequested?.Invoke(id);
            _selectedNoteIds.Remove(id);
        }
        BuildFoldersWorkspace();
    }

    // Lightweight native-styled text prompt dialog
    private sealed class PromptTextDialog : Window
    {
        private readonly TextBox _input;

        private PromptTextDialog(string title, string label, string initialValue)
        {
            Title = title;
            Width = 380;
            Height = 165;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ResizeMode = ResizeMode.NoResize;
            Background = Brushes.White;

            var grid = new Grid { Margin = new Thickness(16) };
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var lbl = new TextBlock
            {
                Text = label,
                FontSize = 12.5,
                Foreground = new SolidColorBrush(Color.FromRgb(55, 65, 81)),
                Margin = new Thickness(0, 0, 0, 8)
            };
            Grid.SetRow(lbl, 0);
            grid.Children.Add(lbl);

            _input = new TextBox
            {
                Text = initialValue,
                FontSize = 13,
                Padding = new Thickness(8, 6, 8, 6),
                BorderBrush = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                BorderThickness = new Thickness(1)
            };
            Grid.SetRow(_input, 1);
            grid.Children.Add(_input);

            var btns = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 14, 0, 0)
            };
            var ok = new Button
            {
                Content = "OK",
                Width = 82,
                Height = 30,
                IsDefault = true,
                Style = (Style)Application.Current.FindResource("PrimaryAccentBtn"),
                Margin = new Thickness(0, 0, 8, 0)
            };
            ok.Click += (_, _) => { DialogResult = true; Close(); };
            var cancel = new Button
            {
                Content = "Hủy",
                Width = 76,
                Height = 30,
                IsCancel = true,
                Style = (Style)Application.Current.FindResource("StudioToolBtn")
            };
            cancel.Click += (_, _) => { DialogResult = false; Close(); };
            btns.Children.Add(ok);
            btns.Children.Add(cancel);
            Grid.SetRow(btns, 2);
            grid.Children.Add(btns);

            Content = grid;
            Loaded += (_, _) =>
            {
                _input.Focus();
                _input.SelectAll();
            };
        }

        public static string? Show(Window? owner, string title, string label, string initialValue)
        {
            var dlg = new PromptTextDialog(title, label, initialValue) { Owner = owner };
            return dlg.ShowDialog() == true ? dlg._input.Text : null;
        }
    }
}
