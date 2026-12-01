using InkFlow.Core.Models;
using InkFlow.Storage.Bundle;

namespace InkFlow.Storage.Export;

/// <summary>
/// Merges multiple .inknote document bundles into a single unified notebook (Stitch Screen 5: "Merge Notes").
/// </summary>
public static class NoteMergeService
{
    public static async Task<DocumentManifest> MergeNotesAsync(
        IReadOnlyList<DocumentBundleStore> sources,
        DocumentBundleStore destination,
        string mergedTitle,
        string folderPath,
        CancellationToken ct = default)
    {
        destination.EnsureStructure();
        var mergedManifest = new DocumentManifest
        {
            Title = mergedTitle,
            FolderPath = folderPath,
            Tags = new List<string> { "Merged" }
        };

        int pageNum = 1;
        foreach (var src in sources)
        {
            var manifest = await src.LoadManifestAsync(ct);
            if (manifest is null) continue;

            foreach (var tag in manifest.Tags)
            {
                if (!mergedManifest.Tags.Contains(tag)) mergedManifest.Tags.Add(tag);
            }

            foreach (var pageId in manifest.PageOrder)
            {
                var page = await src.LoadPageAsync(pageId, ct);
                if (page is null) continue;

                var clonedPage = new PageModel
                {
                    Id = Guid.NewGuid(),
                    Label = $"P. {pageNum++:D2} • {manifest.Title}",
                    Paper = page.Paper,
                    Layers = page.Layers,
                    Entities = page.Entities.Select(e => e.DeepClone()).ToList()
                };

                await destination.SavePageAsync(clonedPage, ct);
                mergedManifest.PageOrder.Add(clonedPage.Id);
            }
        }

        await destination.SaveManifestAsync(mergedManifest, ct);
        return mergedManifest;
    }
}
