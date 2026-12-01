using InkFlow.Core.Models;
using InkFlow.Storage.Database;
using InkFlow.Storage.Settings;
using Xunit;

namespace InkFlow.Storage.Tests;

public sealed class StitchInkSettingsAndDeleteTests : IDisposable
{
    private readonly string _tempRoot;

    public StitchInkSettingsAndDeleteTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "StitchInkTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public void AppSettingsStore_DefaultsToAutoSave10s_AndPersistsToggleChanges()
    {
        var path = Path.Combine(_tempRoot, "settings.json");
        var store = new AppSettingsStore(path);

        var defaults = store.Load();
        Assert.True(defaults.AutoSaveEnabled);
        Assert.Equal(10, defaults.AutoSaveIntervalSeconds);

        store.Save(defaults with { AutoSaveEnabled = false, IsDarkMode = true });
        var reloaded = store.Load();
        Assert.False(reloaded.AutoSaveEnabled);
        Assert.Equal(10, reloaded.AutoSaveIntervalSeconds);
        Assert.True(reloaded.IsDarkMode);
    }

    [Fact]
    public void AppSettingsStore_RoundTripsFullSettingsPanelOptions_AndPaperStandardA2A3()
    {
        var path = Path.Combine(_tempRoot, "full-settings.json");
        var store = new AppSettingsStore(path);

        var updated = new AppSettings(
            AutoSaveEnabled: false,
            AutoSaveIntervalSeconds: 10,
            IsDarkMode: false,
            PageSizeStandard: "A2",
            SaveLocation: SaveLocationKind.CustomFolder,
            CustomSaveFolder: @"C:\Notes\StitchInk",
            DefaultQuality: true,
            TitleBoxEnabled: false,
            PdfImportHighQuality: false,
            BackToPenAfterErase: false,
            DoubleTapZoomEnabled: false,
            WritingArea: WritingAreaMode.TopWithPalmGuard,
            AutoScrollLeftToRight: true,
            InputMode: CanvasInputMode.PenAndTouch);

        store.Save(updated);
        var loaded = store.Load();
        Assert.Equal(updated, loaded);

        var a2 = new PaperConfig(Standard: PaperStandard.A2).GetLogicalSize();
        Assert.Equal((1588f, 2246f), a2);
        var a3 = new PaperConfig(Standard: PaperStandard.A3).GetLogicalSize();
        Assert.Equal((1123f, 1588f), a3);
    }

    [Fact]
    public void SqliteCatalogDb_DeleteNote_RemovesNoteAndFtsEntries()
    {
        var dbPath = Path.Combine(_tempRoot, "index.db");
        using var db = new SqliteCatalogDb(dbPath);

        var manifest = new DocumentManifest
        {
            Title = "Physics Chapter 3",
            FolderPath = "All Notes"
        };
        var pageId = Guid.NewGuid();
        manifest.PageOrder.Add(pageId);

        db.UpsertNote(manifest, 2048);
        db.IndexPageContent(manifest.Id, pageId, "typed_text", "Quantum harmonic oscillator");

        Assert.Single(db.ListNotes());
        Assert.NotEmpty(db.Search("oscillator"));

        db.DeleteNote(manifest.Id);

        Assert.Empty(db.ListNotes());
        Assert.Empty(db.Search("oscillator"));
        Assert.Empty(db.Search("Physics"));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, true); } catch { }
    }
}
