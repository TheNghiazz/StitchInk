using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using InkFlow.Storage.Database;

namespace StitchInk.V2.App.Views;

public sealed record GalleryNoteItem(
    Guid Id,
    string Title,
    string Subtitle,
    string UpdatedText);

public partial class GalleryWindow : Window
{
    private readonly SqliteCatalogDb _catalogDb;
    private readonly Action<Guid> _deleteHandler;

    public Guid? SelectedNoteId { get; private set; }
    public bool CreateNewRequested { get; private set; }

    public GalleryWindow(SqliteCatalogDb catalogDb, Action<Guid> deleteHandler)
    {
        InitializeComponent();
        _catalogDb = catalogDb;
        _deleteHandler = deleteHandler;
        RefreshList();
    }

    private void RefreshList(string? filter = null)
    {
        var all = _catalogDb.ListNotes();
        var items = all
            .Where(n => string.IsNullOrWhiteSpace(filter) ||
                        n.Title.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .Select(n => new GalleryNoteItem(
                n.Id,
                n.Title,
                $"{n.PageCount} trang • {(n.EstimatedSizeBytes / 1024.0):0.0} KB",
                n.UpdatedAtUtc.ToLocalTime().ToString("dd/MM HH:mm")))
            .ToList();

        NotesList.ItemsSource = items;
        if (items.Count > 0) NotesList.SelectedIndex = 0;
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        RefreshList(SearchBox.Text);
    }

    private void OnNewNoteClick(object sender, RoutedEventArgs e)
    {
        CreateNewRequested = true;
        DialogResult = true;
        Close();
    }

    private void OnDeleteNoteClick(object sender, RoutedEventArgs e)
    {
        if (NotesList.SelectedItem is not GalleryNoteItem item) return;
        var res = MessageBox.Show(
            $"Xóa ghi chú \"{item.Title}\"?",
            "Xác nhận xóa",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes) return;

        _deleteHandler(item.Id);
        RefreshList(SearchBox.Text);
    }

    private void OnOpenSelectedClick(object sender, RoutedEventArgs e)
    {
        if (NotesList.SelectedItem is not GalleryNoteItem item) return;
        SelectedNoteId = item.Id;
        DialogResult = true;
        Close();
    }

    private void OnNotesDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (NotesList.SelectedItem is not GalleryNoteItem item) return;
        SelectedNoteId = item.Id;
        DialogResult = true;
        Close();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
