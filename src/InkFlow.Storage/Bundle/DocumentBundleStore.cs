using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InkFlow.Core.Models;

namespace InkFlow.Storage.Bundle;

/// <summary>
/// Manages folder-based Document Bundles (.inknote/) friendly to cloud sync (OneDrive/Dropbox):
/// - manifest.json
/// - pages/{pageId}.bin (Brotli-compressed page payload)
/// - pages/{pageId}.wal (append-only NDJSON entity journal for crash-safe <2ms AutoSave)
/// - assets/{sha256}{ext} (content-addressed deduplicated media/PDF store)
/// - thumbs/{pageId}.webp
/// </summary>
public sealed class DocumentBundleStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly JsonSerializerOptions PrettyJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public string BundleRoot { get; }
    private string ManifestPath => Path.Combine(BundleRoot, "manifest.json");
    private string PagesDir => Path.Combine(BundleRoot, "pages");
    private string AssetsDir => Path.Combine(BundleRoot, "assets");
    private string ThumbsDir => Path.Combine(BundleRoot, "thumbs");

    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private volatile bool _structureEnsured;

    public DocumentBundleStore(string bundleRoot)
    {
        BundleRoot = bundleRoot;
    }

    public void EnsureStructure()
    {
        if (_structureEnsured) return;
        Directory.CreateDirectory(BundleRoot);
        Directory.CreateDirectory(PagesDir);
        Directory.CreateDirectory(AssetsDir);
        Directory.CreateDirectory(ThumbsDir);
        _structureEnsured = true;
    }

    public async Task SaveManifestAsync(DocumentManifest manifest, CancellationToken ct = default)
    {
        EnsureStructure();
        manifest.UpdatedAtUtc = DateTimeOffset.UtcNow;
        var tmp = ManifestPath + ".tmp";
        await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, true))
        {
            await JsonSerializer.SerializeAsync(fs, manifest, PrettyJsonOptions, ct).ConfigureAwait(false);
        }
        File.Move(tmp, ManifestPath, overwrite: true);
    }

    public async Task<DocumentManifest?> LoadManifestAsync(CancellationToken ct = default)
    {
        if (!File.Exists(ManifestPath)) return null;
        await using var fs = File.OpenRead(ManifestPath);
        return await JsonSerializer.DeserializeAsync<DocumentManifest>(fs, PrettyJsonOptions, ct).ConfigureAwait(false);
    }

    /// <summary>Saves a page atomically as Brotli-compressed binary and clears its WAL journal.</summary>
    public async Task SavePageAsync(PageModel page, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureStructure();
            page.UpdatedAtUtc = DateTimeOffset.UtcNow;
            var pagePath = GetPagePath(page.Id);
            var tmp = pagePath + ".tmp";

            await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 8192, true))
            await using (var brotli = new BrotliStream(fs, CompressionLevel.Fastest, leaveOpen: false))
            {
                await JsonSerializer.SerializeAsync(brotli, page, JsonOptions, ct).ConfigureAwait(false);
            }

            File.Move(tmp, pagePath, overwrite: true);

            var walPath = GetWalPath(page.Id);
            if (File.Exists(walPath))
            {
                File.Delete(walPath);
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <summary>Appends a single entity commit to the page's WAL journal (< 2ms crash-safe AutoSave).</summary>
    public async Task AppendWalEntityAsync(Guid pageId, EntityBase entity, CancellationToken ct = default)
    {
        // Offload JSON serialization and WAL disk flush from the UI thread while preserving write order.
        await Task.Run(async () =>
        {
            var line = JsonSerializer.Serialize(entity, JsonOptions) + "\n";
            var bytes = Encoding.UTF8.GetBytes(line);

            await _ioLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                EnsureStructure();
                var walPath = GetWalPath(pageId);
                try
                {
                    await using var fs = new FileStream(walPath, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, true);
                    await fs.WriteAsync(bytes, ct).ConfigureAwait(false);
                    await fs.FlushAsync(ct).ConfigureAwait(false);
                }
                catch (DirectoryNotFoundException)
                {
                    _structureEnsured = false;
                    EnsureStructure();
                    await using var fs = new FileStream(walPath, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, true);
                    await fs.WriteAsync(bytes, ct).ConfigureAwait(false);
                    await fs.FlushAsync(ct).ConfigureAwait(false);
                }
            }
            finally
            {
                _ioLock.Release();
            }
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Loads a page and automatically replays any uncommitted crash-recovery WAL entries.</summary>
    public async Task<PageModel?> LoadPageAsync(Guid pageId, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var pagePath = GetPagePath(pageId);
            PageModel? page = null;

            if (File.Exists(pagePath))
            {
                await using var fs = File.OpenRead(pagePath);
                await using var brotli = new BrotliStream(fs, CompressionMode.Decompress);
                page = await JsonSerializer.DeserializeAsync<PageModel>(brotli, JsonOptions, ct).ConfigureAwait(false);
            }

            var walPath = GetWalPath(pageId);
            if (File.Exists(walPath))
            {
                page ??= PageModel.CreateDefault();
                var existingById = page.Entities.ToDictionary(e => e.Id);
                foreach (var line in await File.ReadAllLinesAsync(walPath, ct).ConfigureAwait(false))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var recovered = JsonSerializer.Deserialize<EntityBase>(line, JsonOptions);
                        if (recovered is null) continue;
                        existingById[recovered.Id] = recovered;
                    }
                    catch (JsonException)
                    {
                        // Ignore partial trailing line from an abrupt power loss
                    }
                }
                page.Entities = existingById.Values.OrderBy(e => e.ZIndex).ToList();
            }

            return page;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <summary>Stores a binary asset deduplicated by SHA-256 hash.</summary>
    public async Task<string> StoreAssetAsync(byte[] data, string extension, CancellationToken ct = default)
    {
        EnsureStructure();
        var hash = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        var ext = extension.StartsWith('.') ? extension.ToLowerInvariant() : "." + extension.ToLowerInvariant();
        var assetPath = Path.Combine(AssetsDir, hash + ext);
        if (!File.Exists(assetPath))
        {
            var tmp = assetPath + ".tmp";
            await File.WriteAllBytesAsync(tmp, data, ct).ConfigureAwait(false);
            File.Move(tmp, assetPath, overwrite: true);
        }
        return hash;
    }

    public string GetAssetPath(string sha256, string extension)
    {
        var ext = extension.StartsWith('.') ? extension.ToLowerInvariant() : "." + extension.ToLowerInvariant();
        return Path.Combine(AssetsDir, sha256.ToLowerInvariant() + ext);
    }

    private string GetPagePath(Guid pageId) => Path.Combine(PagesDir, $"pg_{pageId:N}.bin");
    private string GetWalPath(Guid pageId) => Path.Combine(PagesDir, $"pg_{pageId:N}.wal");
}
