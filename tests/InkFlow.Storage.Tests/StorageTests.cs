using System.Text;
using InkFlow.Core.Models;
using InkFlow.Storage.Bundle;
using InkFlow.Storage.Database;
using Xunit;

namespace InkFlow.Storage.Tests;

public sealed class StorageLayerTests : IDisposable
{
    private readonly string _tempRoot;

    public StorageLayerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "InkFlowTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task DocumentBundle_SavesLoadsDeduplicatesAssets_AndRecoversWalAfterCrash()
    {
        var store = new DocumentBundleStore(Path.Combine(_tempRoot, "Lecture04.inknote"));
        var page = PageModel.CreateDefault("P. 01");
        var stroke1 = new InkStrokeEntity { ColorHex = "#1E5AA8" };
        stroke1.Points.Add(new InkPointData(10, 10, 0.7f));
        stroke1.Points.Add(new InkPointData(50, 50, 0.8f));
        page.Entities.Add(stroke1);

        var manifest = new DocumentManifest { Title = "Calculus Lecture 04", PageOrder = new() { page.Id } };
        await store.SaveManifestAsync(manifest);
        await store.SavePageAsync(page);

        // Simulate instant WAL append (without full page resave) -> crash recovery test
        var stroke2 = new InkStrokeEntity { ColorHex = "#DC2626" };
        stroke2.Points.Add(new InkPointData(100, 100, 0.5f));
        await store.AppendWalEntityAsync(page.Id, stroke2);

        var loaded = await store.LoadPageAsync(page.Id);
        Assert.NotNull(loaded);
        Assert.Equal(2, loaded!.Entities.Count);

        // Content-addressed asset deduplication
        var bytes = Encoding.UTF8.GetBytes("mock-pdf-bytes");
        var h1 = await store.StoreAssetAsync(bytes, ".pdf");
        var h2 = await store.StoreAssetAsync(bytes, "PDF");
        Assert.Equal(h1, h2);
        Assert.True(File.Exists(store.GetAssetPath(h1, ".pdf")));
    }

    [Fact]
    public void SqliteCatalogDb_Fts5FullTextSearch_FindsHandwritingAndTitles()
    {
        var dbPath = Path.Combine(_tempRoot, ".inkflow_index.db");
        using var db = new SqliteCatalogDb(dbPath);

        var pageId = Guid.NewGuid();
        var manifest = new DocumentManifest
        {
            Title = "Vector Calculus — Green's Theorem",
            FolderPath = "University/Calculus II",
            Tags = new() { "Exam", "Math" },
            PageOrder = new() { pageId }
        };

        db.UpsertNote(manifest, 42000);
        db.IndexPageContent(manifest.Id, pageId, "handwriting", "Circulation curl formulation along closed boundary curve", new RectF(40, 120, 420, 60));

        var titleHits = db.Search("Green");
        Assert.Single(titleHits);
        Assert.Equal(manifest.Id, titleHits[0].NoteId);

        var inkHits = db.Search("circulation");
        Assert.Single(inkHits);
        Assert.Equal("handwriting", inkHits[0].SourceType);
        Assert.Equal(pageId, inkHits[0].PageId);
        Assert.NotNull(inkHits[0].BoundingBoxJson);
    }

    [Fact]
    public async Task ConcurrentWalAppendsAndCatalogUpserts_CompleteSafelyWithoutLockConflicts()
    {
        var store = new DocumentBundleStore(Path.Combine(_tempRoot, "ConcurrentNote.inknote"));
        var pageId = Guid.NewGuid();
        var walTasks = Enumerable.Range(0, 16).Select(i =>
        {
            var s = new InkStrokeEntity();
            s.Points.Add(new InkPointData(i * 5f, i * 3f));
            return store.AppendWalEntityAsync(pageId, s);
        });
        await Task.WhenAll(walTasks);

        var loaded = await store.LoadPageAsync(pageId);
        Assert.NotNull(loaded);
        Assert.Equal(16, loaded!.Entities.Count);

        using var db = new SqliteCatalogDb(Path.Combine(_tempRoot, ".concurrent.db"));
        var dbTasks = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
        {
            var manifest = new DocumentManifest { Title = $"Note {i}", PageOrder = new() { Guid.NewGuid() } };
            db.UpsertNote(manifest, 1024);
        }));
        await Task.WhenAll(dbTasks);
        Assert.Equal(8, db.ListNotes().Count);
    }

    [Fact]
    public void SqliteCatalogDb_ProjectsAndFolders_CrudAndNoteReassignmentWork()
    {
        var dbPath = Path.Combine(_tempRoot, ".browse_projects.db");
        using var db = new SqliteCatalogDb(dbPath);

        Assert.Contains("Default", db.ListProjects());
        Assert.True(db.CreateProject("Hoc Tap"));
        Assert.True(db.CreateFolder("Hoc Tap", "Toan"));

        var manifest = new DocumentManifest
        {
            Title = "Bai giang 1",
            FolderPath = "Hoc Tap/Toan",
            PageOrder = new() { Guid.NewGuid() }
        };
        db.UpsertNote(manifest, 2048);

        Assert.True(db.RenameFolder("Hoc Tap", "Toan", "Giai Tich"));
        var notesAfterFolderRename = db.ListNotes("Hoc Tap/Giai Tich");
        Assert.Single(notesAfterFolderRename);

        Assert.True(db.RenameProject("Hoc Tap", "Dai Hoc"));
        Assert.Contains("Dai Hoc", db.ListProjects());
        Assert.DoesNotContain("Hoc Tap", db.ListProjects());
        Assert.Single(db.ListNotes("Dai Hoc/Giai Tich"));

        var deletedIds = db.DeleteProject("Dai Hoc");
        Assert.Single(deletedIds);
        Assert.Equal(manifest.Id, deletedIds[0]);
        Assert.Empty(db.ListNotes("Dai Hoc"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { /* ignore SQLite temp locks */ }
    }
}
