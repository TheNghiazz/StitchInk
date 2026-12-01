using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Storage;
using Windows.Storage.Streams;

namespace StitchInk.V2.App.Services;

public sealed record RenderedPdfBitmap(byte[] BgraPixels, int Width, int Height);

public sealed class PdfBackgroundService : IDisposable
{
    private const int MaxCachedPages = 12;
    private const int MaxRenderDimensionPx = 3600;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, PdfDocument> _docs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RenderedPdfBitmap> _bgraCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _lruOrder = new();
    private int _disposed;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public bool HighQualityImport { get; set; } = true;
    public bool DefaultSaveQuality { get; set; }

    public void ClearRenderCache()
    {
        if (IsDisposed) return;

        _gate.Wait();
        try
        {
            if (IsDisposed) return;
            _bgraCache.Clear();
            _lruOrder.Clear();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<List<(float WidthPx, float HeightPx)>> LoadPdfPageSizesAsync(string pdfFilePath, CancellationToken ct = default)
    {
        if (IsDisposed)
            return new List<(float WidthPx, float HeightPx)>();

        var doc = await GetOrOpenDocumentAsync(pdfFilePath, ct);
        if (doc is null || IsDisposed)
            return new List<(float WidthPx, float HeightPx)>();

        var result = new List<(float WidthPx, float HeightPx)>((int)doc.PageCount);

        for (uint i = 0; i < doc.PageCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (IsDisposed)
                return new List<(float WidthPx, float HeightPx)>();
            using var page = doc.GetPage(i);
            double rawW = Math.Max(100.0, page.Size.Width);
            double rawH = Math.Max(100.0, page.Size.Height);

            // Normalize width to canonical A4 logical width (794px) while preserving exact aspect ratio
            const double canonicalWidth = 794.0;
            double scale = canonicalWidth / rawW;
            float logicalW = (float)Math.Clamp(Math.Round(rawW * scale), 300.0, 2400.0);
            float logicalH = (float)Math.Clamp(Math.Round(rawH * scale), 300.0, 3600.0);
            result.Add((logicalW, logicalH));
        }

        return result;
    }

    public async Task<RenderedPdfBitmap?> RenderPageBgraAsync(
        string pdfFilePath,
        int pageIndex,
        float targetLogicalWidth,
        float targetLogicalHeight,
        CancellationToken ct = default)
    {
        if (IsDisposed || string.IsNullOrWhiteSpace(pdfFilePath) || !File.Exists(pdfFilePath) || pageIndex < 0)
            return null;

        string key = $"{pdfFilePath}|{pageIndex}";
        await _gate.WaitAsync(ct);
        try
        {
            if (IsDisposed) return null;
            if (_bgraCache.TryGetValue(key, out var cached))
            {
                TouchLru(key);
                return cached;
            }
        }
        finally
        {
            _gate.Release();
        }

        var doc = await GetOrOpenDocumentAsync(pdfFilePath, ct);
        if (doc is null || IsDisposed || (uint)pageIndex >= doc.PageCount) return null;

        float dpiScale = HighQualityImport ? 3.0f : 1.6f;
        var (destW, destH) = ComputeRenderDimensions(targetLogicalWidth, targetLogicalHeight, dpiScale);
        byte[] pngBytes = await RenderPageToPngBytesAsync(doc, (uint)pageIndex, destW, destH, ct);
        if (IsDisposed) return null;

        var decoded = DecodePngToPremultipliedBgra(pngBytes);

        await _gate.WaitAsync(ct);
        try
        {
            if (IsDisposed) return null;
            if (!_bgraCache.ContainsKey(key))
            {
                _bgraCache[key] = decoded;
                _lruOrder.AddFirst(key);
                EvictIfNeeded();
            }
            else
            {
                TouchLru(key);
            }
        }
        finally
        {
            _gate.Release();
        }

        return decoded;
    }

    public async Task<(byte[] JpegBytes, int PixelWidth, int PixelHeight)?> RenderPageJpegAsync(
        string pdfFilePath,
        int pageIndex,
        float targetLogicalWidth,
        float targetLogicalHeight,
        CancellationToken ct = default)
    {
        if (IsDisposed || string.IsNullOrWhiteSpace(pdfFilePath) || !File.Exists(pdfFilePath) || pageIndex < 0)
            return null;

        var doc = await GetOrOpenDocumentAsync(pdfFilePath, ct);
        if (doc is null || IsDisposed || (uint)pageIndex >= doc.PageCount) return null;

        float dpiScale = HighQualityImport ? 3.0f : 1.6f;
        var (destW, destH) = ComputeRenderDimensions(targetLogicalWidth, targetLogicalHeight, dpiScale);
        byte[] pngBytes = await RenderPageToPngBytesAsync(doc, (uint)pageIndex, destW, destH, ct);
        if (IsDisposed) return null;

        using var msIn = new MemoryStream(pngBytes, writable: false);
        var decoder = new PngBitmapDecoder(msIn, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        var rgbFrame = new FormatConvertedBitmap(frame, PixelFormats.Bgr24, null, 0);
        rgbFrame.Freeze();

        int quality = DefaultSaveQuality ? 76 : (HighQualityImport ? 92 : 84);
        var encoder = new JpegBitmapEncoder { QualityLevel = quality };
        encoder.Frames.Add(BitmapFrame.Create(rgbFrame));
        using var msOut = new MemoryStream();
        encoder.Save(msOut);
        return (msOut.ToArray(), rgbFrame.PixelWidth, rgbFrame.PixelHeight);
    }

    private async Task<PdfDocument?> GetOrOpenDocumentAsync(string pdfFilePath, CancellationToken ct)
    {
        if (IsDisposed) return null;

        await _gate.WaitAsync(ct);
        try
        {
            if (IsDisposed) return null;
            if (_docs.TryGetValue(pdfFilePath, out var existing))
                return existing;
        }
        finally
        {
            _gate.Release();
        }

        var storageFile = await StorageFile.GetFileFromPathAsync(pdfFilePath).AsTask(ct);
        if (IsDisposed) return null;

        var opened = await PdfDocument.LoadFromFileAsync(storageFile).AsTask(ct);
        if (IsDisposed) return null;

        await _gate.WaitAsync(ct);
        try
        {
            if (IsDisposed) return null;
            _docs[pdfFilePath] = opened;
            return opened;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static (uint Width, uint Height) ComputeRenderDimensions(float logicalW, float logicalH, float dpiScale)
    {
        float w = Math.Max(200f, logicalW) * dpiScale;
        float h = Math.Max(200f, logicalH) * dpiScale;
        float maxDim = Math.Max(w, h);
        if (maxDim > MaxRenderDimensionPx)
        {
            float factor = MaxRenderDimensionPx / maxDim;
            w *= factor;
            h *= factor;
        }
        return ((uint)Math.Max(64, Math.Round(w)), (uint)Math.Max(64, Math.Round(h)));
    }

    private static async Task<byte[]> RenderPageToPngBytesAsync(
        PdfDocument doc,
        uint pageIndex,
        uint destWidth,
        uint destHeight,
        CancellationToken ct)
    {
        using var page = doc.GetPage(pageIndex);
        using var ras = new InMemoryRandomAccessStream();
        var options = new PdfPageRenderOptions
        {
            DestinationWidth = destWidth,
            DestinationHeight = destHeight,
            BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255)
        };
        await page.RenderToStreamAsync(ras, options).AsTask(ct);
        ras.Seek(0);
        using var netStream = ras.AsStreamForRead();
        using var ms = new MemoryStream((int)Math.Min(ras.Size, 16 * 1024 * 1024));
        await netStream.CopyToAsync(ms, ct);
        return ms.ToArray();
    }

    private static RenderedPdfBitmap DecodePngToPremultipliedBgra(byte[] pngBytes)
    {
        using var ms = new MemoryStream(pngBytes, writable: false);
        var decoder = new PngBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapSource source = decoder.Frames[0];
        if (source.Format != PixelFormats.Pbgra32)
        {
            var converted = new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);
            converted.Freeze();
            source = converted;
        }

        int width = source.PixelWidth;
        int height = source.PixelHeight;
        int stride = width * 4;
        byte[] pixels = new byte[stride * height];
        source.CopyPixels(pixels, stride, 0);
        return new RenderedPdfBitmap(pixels, width, height);
    }

    private void TouchLru(string key)
    {
        var node = _lruOrder.Find(key);
        if (node is not null)
        {
            _lruOrder.Remove(node);
            _lruOrder.AddFirst(node);
        }
    }

    private void EvictIfNeeded()
    {
        while (_bgraCache.Count > MaxCachedPages && _lruOrder.Last is not null)
        {
            string victim = _lruOrder.Last.Value;
            _lruOrder.RemoveLast();
            _bgraCache.Remove(victim);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        bool acquired = false;
        try
        {
            acquired = _gate.Wait(250);
            if (acquired)
            {
                _docs.Clear();
                _bgraCache.Clear();
                _lruOrder.Clear();
            }
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            if (acquired)
            {
                _gate.Release();
            }
        }
    }
}
