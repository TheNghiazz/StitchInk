using System.Text;
using InkFlow.Core.Models;
using InkFlow.Storage.Bundle;
using InkFlow.Storage.Export;
using Xunit;

namespace InkFlow.Storage.Tests;

public sealed class ExportAndMergeTests : IDisposable
{
    private readonly string _tempRoot;

    public ExportAndMergeTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "InkFlowExportTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task VectorPdfExporter_GeneratesValidSearchableVectorPdf_AndHonorsCustomRanges()
    {
        var p1 = PageModel.CreateDefault("P. 01", new PaperConfig(Pattern: PaperPattern.MathGrid, IsBlackPaper: true));
        var stroke = new InkStrokeEntity { ColorHex = "#1E5AA8", BaseWidthPx = 3f };
        stroke.Points.Add(new InkPointData(60, 120));
        stroke.Points.Add(new InkPointData(260, 180));
        p1.Entities.Add(stroke);
        p1.Entities.Add(new TextEntity { LocalRect = new RectF(80, 220, 300, 40), PlainText = "Green Theorem Vector Export" });

        var p2 = PageModel.CreateDefault("P. 02");
        var pages = new List<PageModel> { p1, p2 };

        var outPdf = Path.Combine(_tempRoot, "VectorOut.pdf");
        await VectorPdfExporter.ExportVectorPdfAsync(
            pages, outPdf, "Calculus 04",
            new ExportOptions(ExportFormat.VectorPdf, IncludePaperBackground: true, PreserveVectorText: true, AdaptBlackPaperToLight: true, CustomPageRange: "1"));

        Assert.True(File.Exists(outPdf));
        var raw = await File.ReadAllTextAsync(outPdf, Encoding.ASCII);
        Assert.StartsWith("%PDF-1.4", raw);
        Assert.Contains("(Green Theorem Vector Export) Tj", raw);
        Assert.Contains("/Count 1", raw);
        Assert.EndsWith("%%EOF", raw);
    }

    [Fact]
    public async Task NoteMergeService_CombinesMultipleBundlesPreservingPagesAndTags()
    {
        var s1 = new DocumentBundleStore(Path.Combine(_tempRoot, "NoteA.inknote"));
        var pA = PageModel.CreateDefault("Page A");
        var mA = new DocumentManifest { Title = "Note A", Tags = new() { "Math" }, PageOrder = new() { pA.Id } };
        await s1.SaveManifestAsync(mA);
        await s1.SavePageAsync(pA);

        var s2 = new DocumentBundleStore(Path.Combine(_tempRoot, "NoteB.inknote"));
        var pB = PageModel.CreateDefault("Page B");
        var mB = new DocumentManifest { Title = "Note B", Tags = new() { "Exam" }, PageOrder = new() { pB.Id } };
        await s2.SaveManifestAsync(mB);
        await s2.SavePageAsync(pB);

        var dest = new DocumentBundleStore(Path.Combine(_tempRoot, "Merged.inknote"));
        var merged = await NoteMergeService.MergeNotesAsync(new[] { s1, s2 }, dest, "Combined Study Pack", "University/Calculus II");

        Assert.Equal(2, merged.PageOrder.Count);
        Assert.Contains("Math", merged.Tags);
        Assert.Contains("Exam", merged.Tags);
        Assert.NotNull(await dest.LoadPageAsync(merged.PageOrder[0]));
        Assert.NotNull(await dest.LoadPageAsync(merged.PageOrder[1]));
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }
}
