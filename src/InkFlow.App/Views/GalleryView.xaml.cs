using System.Collections.ObjectModel;
using InkFlow.Storage.Database;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace InkFlow.App.Views;

public sealed class GalleryNoteCardVm
{
    public required CatalogNoteSummary Summary { get; init; }
    public Guid Id => Summary.Id;
    public string Title => Summary.Title;
    public string FolderPath => Summary.FolderPath;
    public string BadgeText => Summary.IsPdfBacked ? $"PDF • {Summary.PageCount}p" : $"{Summary.PageCount} trang";
    public string MetaLine => $"{Summary.UpdatedAtUtc.ToLocalTime():dd/MM HH:mm}  •  {Math.Max(1, Summary.EstimatedSizeBytes / 1024)} KB";
}

public sealed partial class GalleryView : UserControl
{
    private readonly ObservableCollection<GalleryNoteCardVm> _cards = new();
    private SqliteCatalogDb? _catalogDb;
    private string _activeFilter = "All Notes";

    public event Action<Guid>? OpenNoteRequested;
    public event Action<string>? CreateNewNoteRequested;
    public event Action<IReadOnlyList<Guid>>? MergeNotesRequested;
    public event Action<IReadOnlyList<Guid>>? DeleteNotesRequested;

    public GalleryView()
    {
        InitializeComponent();
        NotesGridView.ItemsSource = _cards;
    }

    public void AttachCatalog(SqliteCatalogDb db, string workspacePath)
    {
        _catalogDb = db;
        WorkspacePathText.Text = workspacePath;
        RefreshNotes();
    }

    public void RefreshNotes()
    {
        if (_catalogDb is null) return;
        _cards.Clear();

        var allNotes = _catalogDb.ListNotes();
        RebuildDynamicFolderTree(allNotes);

        var query = GallerySearchBox.Text?.Trim();
        List<CatalogNoteSummary> rows;
        if (!string.IsNullOrWhiteSpace(query))
        {
            var hitIds = _catalogDb.Search(query).Select(h => h.NoteId).ToHashSet();
            rows = allNotes.Where(n => hitIds.Contains(n.Id)).ToList();
        }
        else
        {
            rows = _activeFilter switch
            {
                "Favorites" => allNotes.Where(n => n.IsFavorite).ToList(),
                "PDF" => allNotes.Where(n => n.IsPdfBacked).ToList(),
                "All Notes" => allNotes,
                _ => _catalogDb.ListNotes(_activeFilter)
            };
        }

        foreach (var row in rows)
            _cards.Add(new GalleryNoteCardVm { Summary = row });

        EmptyStatePanel.Visibility = _cards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        NotesGridView.Visibility = _cards.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RebuildDynamicFolderTree(IReadOnlyList<CatalogNoteSummary> allNotes)
    {
        ProjectTree.RootNodes.Clear();
        var folders = allNotes
            .Select(n => n.FolderPath)
            .Where(f => !string.IsNullOrWhiteSpace(f) && !string.Equals(f, "All Notes", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);

        foreach (var folder in folders)
            ProjectTree.RootNodes.Add(new TreeViewNode { Content = folder });
    }

    private void OnFilterFolderClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string tag)
        {
            _activeFilter = tag;
            string label = tag switch
            {
                "Favorites" => "Yêu thích",
                "PDF" => "Tài liệu PDF",
                _ => "Tất cả ghi chú"
            };
            BreadcrumbText.Text = $"Thư viện  ›  {label}";
            FolderTitleText.Text = label;
            RefreshNotes();
        }
    }

    private void OnFolderNodeInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        if (args.InvokedItem is TreeViewNode node && node.Content is string path)
        {
            _activeFilter = path;
            BreadcrumbText.Text = $"Thư viện  ›  {path.Replace("/", "  ›  ")}";
            FolderTitleText.Text = path.Split('/').Last();
            RefreshNotes();
        }
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => RefreshNotes();

    private void OnNoteCardClicked(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is GalleryNoteCardVm vm)
            OpenNoteRequested?.Invoke(vm.Id);
    }

    private void OnNotesSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        int count = NotesGridView.SelectedItems.Count;
        SelectionBar.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectionCountText.Text = $"{count} ghi chú đã chọn";
    }

    private void OnNewNoteClick(object sender, RoutedEventArgs e)
    {
        string folder = _activeFilter is "Favorites" or "PDF" ? "All Notes" : _activeFilter;
        CreateNewNoteRequested?.Invoke(folder);
    }

    private void OnMergeSelectedClick(object sender, RoutedEventArgs e)
    {
        var ids = NotesGridView.SelectedItems.OfType<GalleryNoteCardVm>().Select(x => x.Id).ToList();
        if (ids.Count >= 2)
        {
            MergeNotesRequested?.Invoke(ids);
            NotesGridView.SelectedItems.Clear();
        }
    }

    private void OnDeleteSelectedClick(object sender, RoutedEventArgs e)
    {
        var ids = NotesGridView.SelectedItems.OfType<GalleryNoteCardVm>().Select(x => x.Id).ToList();
        NotesGridView.SelectedItems.Clear();
        if (ids.Count > 0)
            DeleteNotesRequested?.Invoke(ids);
    }

    private void OnClearSelectionClick(object sender, RoutedEventArgs e) => NotesGridView.SelectedItems.Clear();
}
