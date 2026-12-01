using System.Globalization;
using System.IO.Compression;
using System.Text;
using InkFlow.Core.Color;
using InkFlow.Core.Models;

namespace InkFlow.Storage.Export;

public enum ExportFormat
{
    VectorPdf,
    HighResPng,
    InkNoteBackup
}

public sealed record ExportOptions(
    ExportFormat Format = ExportFormat.VectorPdf,
    bool IncludePaperBackground = true,
    bool PreserveVectorText = true,
    bool IncludeBookmarks = true,
    bool AdaptBlackPaperToLight = false,
    string? CustomPageRange = null,
    int? SinglePageIndex = null);

/// <summary>
/// Standards-compliant Vector PDF 1.4 generator emitting true vector ink curves, vector shapes,
/// procedural paper grids, and searchable PDF text (zero rasterization blur, tiny file size).
/// </summary>
public static class VectorPdfExporter
{
    private const float PxToPt = 72f / 96f;

    public static List<int> ResolvePageIndices(int totalPages, ExportOptions options)
    {
        if (totalPages <= 0) return new();
        if (options.SinglePageIndex is int idx && idx >= 0 && idx < totalPages)
            return new List<int> { idx };

        if (!string.IsNullOrWhiteSpace(options.CustomPageRange))
        {
            var set = new SortedSet<int>();
            foreach (var part in options.CustomPageRange.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (part.Contains('-'))
                {
                    var bounds = part.Split('-');
                    if (bounds.Length == 2 && int.TryParse(bounds[0], out int a) && int.TryParse(bounds[1], out int b))
                    {
                        for (int p = Math.Max(1, a); p <= Math.Min(totalPages, b); p++) set.Add(p - 1);
                    }
                }
                else if (int.TryParse(part, out int single) && single >= 1 && single <= totalPages)
                {
                    set.Add(single - 1);
                }
            }
            if (set.Count > 0) return set.ToList();
        }

        return Enumerable.Range(0, totalPages).ToList();
    }

    public static long EstimateExportBytes(IReadOnlyList<PageModel> pages, ExportOptions options)
    {
        var indices = ResolvePageIndices(pages.Count, options);
        long strokes = indices.Sum(i => pages[i].Entities.OfType<InkStrokeEntity>().Sum(s => (long)s.Points.Count));
        return options.Format switch
        {
            ExportFormat.VectorPdf => 4096 + indices.Count * 1800 + strokes * 18,
            ExportFormat.HighResPng => indices.Count * 420_000L,
            ExportFormat.InkNoteBackup => 2048 + indices.Count * 1200 + strokes * 14,
            _ => 8192
        };
    }

    public static Task<string> ExportVectorPdfAsync(
        IReadOnlyList<PageModel> pages,
        string outputPdfPath,
        string documentTitle,
        ExportOptions options,
        CancellationToken ct = default)
        => ExportVectorPdfAsync(pages, outputPdfPath, documentTitle, options, pageBackgroundResolver: null, ct);

    public static async Task<string> ExportVectorPdfAsync(
        IReadOnlyList<PageModel> pages,
        string outputPdfPath,
        string documentTitle,
        ExportOptions options,
        Func<PageModel, CancellationToken, Task<(byte[] JpegBytes, int PixelWidth, int PixelHeight)?>>? pageBackgroundResolver,
        CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(outputPdfPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var selectedIndices = ResolvePageIndices(pages.Count, options);
        if (selectedIndices.Count == 0) throw new InvalidOperationException("No pages selected for export.");

        var objects = new List<byte[]>();
        // Reserve Obj 1 (Catalog), Obj 2 (Pages), Obj 3 (Helvetica Font)
        objects.Add(Array.Empty<byte>());
        objects.Add(Array.Empty<byte>());
        objects.Add(Encoding.ASCII.GetBytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"));

        var pageObjIds = new List<int>();

        foreach (var pageIdx in selectedIndices)
        {
            ct.ThrowIfCancellationRequested();
            var page = pages[pageIdx];
            var (wPx, hPx) = page.Paper.GetLogicalSize();
            float wPt = wPx * PxToPt;
            float hPt = hPx * PxToPt;

            int? bgImageObjId = null;
            if (pageBackgroundResolver is not null)
            {
                var bg = await pageBackgroundResolver(page, ct);
                if (bg is { JpegBytes.Length: > 0, PixelWidth: > 0, PixelHeight: > 0 } img)
                {
                    bgImageObjId = objects.Count + 1;
                    using var imgMs = new MemoryStream(img.JpegBytes.Length + 160);
                    string imgHeader = string.Format(
                        CultureInfo.InvariantCulture,
                        "<< /Type /XObject /Subtype /Image /Width {0} /Height {1} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length {2} >>\nstream\n",
                        img.PixelWidth, img.PixelHeight, img.JpegBytes.Length);
                    imgMs.Write(Encoding.ASCII.GetBytes(imgHeader));
                    imgMs.Write(img.JpegBytes);
                    imgMs.Write(Encoding.ASCII.GetBytes("\nendstream"));
                    objects.Add(imgMs.ToArray());
                }
            }

            string contentStream = BuildPageContentStream(page, wPx, hPx, hPt, options, hasBackgroundImage: bgImageObjId.HasValue);
            byte[] streamBytes = Encoding.ASCII.GetBytes(contentStream);

            int contentObjId = objects.Count + 1;
            using (var ms = new MemoryStream())
            {
                var header = Encoding.ASCII.GetBytes($"<< /Length {streamBytes.Length} >>\nstream\n");
                var footer = Encoding.ASCII.GetBytes("\nendstream");
                ms.Write(header);
                ms.Write(streamBytes);
                ms.Write(footer);
                objects.Add(ms.ToArray());
            }

            int pageObjId = objects.Count + 1;
            string xObjectClause = bgImageObjId.HasValue
                ? $" /XObject << /Bg0 {bgImageObjId.Value} 0 R >>"
                : string.Empty;
            string pageDict = string.Format(
                CultureInfo.InvariantCulture,
                "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {0:0.##} {1:0.##}] /Resources << /Font << /F1 3 0 R >>{2} >> /Contents {3} 0 R >>",
                wPt, hPt, xObjectClause, contentObjId);
            objects.Add(Encoding.ASCII.GetBytes(pageDict));
            pageObjIds.Add(pageObjId);
        }

        // Fill Obj 2: Pages root
        string kids = string.Join(" ", pageObjIds.Select(id => $"{id} 0 R"));
        objects[1] = Encoding.ASCII.GetBytes($"<< /Type /Pages /Kids [{kids}] /Count {pageObjIds.Count} >>");

        // Fill Obj 1: Catalog
        objects[0] = Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>");

        // Serialize PDF with accurate XRef byte offsets
        await using var outStream = new MemoryStream();
        var headerBytes = Encoding.ASCII.GetBytes("%PDF-1.4\n%\u00E2\u00E3\u00CF\u00D3\n");
        await outStream.WriteAsync(headerBytes, ct);

        var offsets = new long[objects.Count + 1];
        for (int i = 0; i < objects.Count; i++)
        {
            offsets[i + 1] = outStream.Position;
            await outStream.WriteAsync(Encoding.ASCII.GetBytes($"{i + 1} 0 obj\n"), ct);
            await outStream.WriteAsync(objects[i], ct);
            await outStream.WriteAsync(Encoding.ASCII.GetBytes("\nendobj\n"), ct);
        }

        long xrefStart = outStream.Position;
        var xref = new StringBuilder();
        xref.AppendLine("xref");
        xref.AppendLine($"0 {objects.Count + 1}");
        xref.AppendLine("0000000000 65535 f ");
        for (int i = 1; i <= objects.Count; i++)
        {
            xref.AppendLine($"{offsets[i]:D10} 00000 n ");
        }
        xref.AppendLine("trailer");
        xref.AppendLine($"<< /Size {objects.Count + 1} /Root 1 0 R >>");
        xref.AppendLine("startxref");
        xref.AppendLine(xrefStart.ToString(CultureInfo.InvariantCulture));
        xref.Append("%%EOF");

        await outStream.WriteAsync(Encoding.ASCII.GetBytes(xref.ToString()), ct);
        await File.WriteAllBytesAsync(outputPdfPath, outStream.ToArray(), ct);
        return outputPdfPath;
    }

    public static Task ExportBackupZipAsync(string bundleRoot, string outputZipPath, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var dir = Path.GetDirectoryName(outputZipPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (File.Exists(outputZipPath)) File.Delete(outputZipPath);
            ZipFile.CreateFromDirectory(bundleRoot, outputZipPath, CompressionLevel.Optimal, includeBaseDirectory: true);
        }, ct);
    }

    private static string BuildPageContentStream(PageModel page, float wPx, float hPx, float hPt, ExportOptions options, bool hasBackgroundImage = false)
    {
        var sb = new StringBuilder(4096);
        bool blackPaper = page.Paper.IsBlackPaper && !options.AdaptBlackPaperToLight;

        if (hasBackgroundImage)
        {
            sb.AppendFormat(CultureInfo.InvariantCulture,
                "q {0:0.##} 0 0 {1:0.##} 0 0 cm /Bg0 Do Q\n",
                wPx * PxToPt, hPt);
        }
        else if (options.IncludePaperBackground)
        {
            var bg = RgbaColor.FromHex(blackPaper ? "#16181D" : (options.AdaptBlackPaperToLight ? "#FDFCFA" : page.Paper.BackgroundHex));
            sb.AppendFormat(CultureInfo.InvariantCulture,
                "q {0:0.###} {1:0.###} {2:0.###} rg 0 0 {3:0.##} {4:0.##} re f Q\n",
                bg.R / 255f, bg.G / 255f, bg.B / 255f, wPx * PxToPt, hPt);

            if (page.Paper.Pattern is PaperPattern.Ruled or PaperPattern.MathGrid or PaperPattern.NarrowRuled)
            {
                float stepPx = Math.Clamp(page.Paper.LineSpacingMm, 3f, 25f) * (96f / 25.4f);
                sb.Append(blackPaper ? "q 0.22 0.26 0.34 RG 0.45 w\n" : "q 0.82 0.87 0.94 RG 0.45 w\n");
                for (float y = 64f; y < hPx - 24f; y += stepPx)
                {
                    float py = hPt - y * PxToPt;
                    sb.AppendFormat(CultureInfo.InvariantCulture, "0 {0:0.##} m {1:0.##} {0:0.##} l S\n", py, wPx * PxToPt);
                }
                if (page.Paper.Pattern == PaperPattern.MathGrid)
                {
                    for (float x = stepPx; x < wPx; x += stepPx)
                    {
                        float px = x * PxToPt;
                        sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.##} 0 m {0:0.##} {1:0.##} l S\n", px, hPt);
                    }
                }
                sb.AppendLine("Q");
            }
        }

        // Vector Ink Strokes & Shapes
        foreach (var entity in page.Entities.OrderBy(e => e.ZIndex))
        {
            var m = entity.Transform;
            switch (entity)
            {
                case InkStrokeEntity stroke when stroke.Points.Count >= 2:
                {
                    var c = OklchColorSpace.AdaptInkForPaper(RgbaColor.FromHex(stroke.ColorHex), blackPaper);
                    sb.AppendFormat(CultureInfo.InvariantCulture,
                        "q {0:0.###} {1:0.###} {2:0.###} RG {3:0.##} w 1 J 1 j\n",
                        c.R / 255f, c.G / 255f, c.B / 255f, Math.Max(0.5f, stroke.BaseWidthPx * PxToPt));
                    var p0 = System.Numerics.Vector2.Transform(new System.Numerics.Vector2(stroke.Points[0].X, stroke.Points[0].Y), m);
                    sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.##} {1:0.##} m\n", p0.X * PxToPt, hPt - p0.Y * PxToPt);
                    for (int i = 1; i < stroke.Points.Count; i++)
                    {
                        var pi = System.Numerics.Vector2.Transform(new System.Numerics.Vector2(stroke.Points[i].X, stroke.Points[i].Y), m);
                        sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.##} {1:0.##} l\n", pi.X * PxToPt, hPt - pi.Y * PxToPt);
                    }
                    sb.AppendLine("S Q");
                    break;
                }

                case ShapeEntity shape:
                {
                    AppendVectorShape(sb, shape, hPt, blackPaper);
                    break;
                }

                case TextEntity text when options.PreserveVectorText && !string.IsNullOrWhiteSpace(text.PlainText):
                {
                    var c = OklchColorSpace.AdaptInkForPaper(RgbaColor.FromHex(text.ColorHex), blackPaper);
                    var b = text.ComputeWorldBounds();
                    string safeText = EscapePdfLiteral(text.PlainText);
                    sb.AppendFormat(CultureInfo.InvariantCulture,
                        "q BT {0:0.###} {1:0.###} {2:0.###} rg /F1 {3:0.##} Tf {4:0.##} {5:0.##} Td ({6}) Tj ET Q\n",
                        c.R / 255f, c.G / 255f, c.B / 255f, Math.Max(8f, text.FontSizePx * PxToPt),
                        b.X * PxToPt, hPt - (b.Y + text.FontSizePx) * PxToPt, safeText);
                    break;
                }
            }
        }

        return sb.ToString();
    }

    private static void AppendVectorShape(StringBuilder sb, ShapeEntity shape, float hPt, bool blackPaper)
    {
        var c = OklchColorSpace.AdaptInkForPaper(RgbaColor.FromHex(shape.StrokeColorHex), blackPaper);
        float r = c.R / 255f, g = c.G / 255f, bCol = c.B / 255f;
        float sw = Math.Max(0.6f, shape.StrokeWidthPx * PxToPt);
        bool filled = !string.IsNullOrEmpty(shape.FillColorHex);
        string op = filled ? "f" : "S";

        float x0 = (shape.StartX ?? shape.LocalRect.Left) * PxToPt;
        float y0 = hPt - (shape.StartY ?? shape.LocalRect.Top) * PxToPt;
        float x1 = (shape.EndX ?? shape.LocalRect.Right) * PxToPt;
        float y1 = hPt - (shape.EndY ?? shape.LocalRect.Bottom) * PxToPt;

        sb.AppendFormat(CultureInfo.InvariantCulture,
            "q {0:0.###} {1:0.###} {2:0.###} RG {0:0.###} {1:0.###} {2:0.###} rg {3:0.##} w 1 J 1 j ",
            r, g, bCol, sw);

        if (shape.ShapeKind == ShapeKind.LineDashed || shape.IsDashed)
            sb.Append("[6 4] 0 d ");
        else if (shape.ShapeKind == ShapeKind.LineDashDot)
            sb.Append("[6 3 1.5 3] 0 d ");

        var box = shape.ComputeWorldBounds();
        float lx = box.Left * PxToPt;
        float by = hPt - box.Bottom * PxToPt;
        float rw = Math.Max(1f, box.Width * PxToPt);
        float rh = Math.Max(1f, box.Height * PxToPt);

        switch (shape.ShapeKind)
        {
            case ShapeKind.Line:
            case ShapeKind.LineDashed:
            case ShapeKind.LineDashDot:
            case ShapeKind.LineCircleEnd:
                sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.##} {1:0.##} m {2:0.##} {3:0.##} l S ", x0, y0, x1, y1);
                break;

            case ShapeKind.Arrow:
            case ShapeKind.ArrowDouble:
            {
                AppendVectorArrow(sb, x0, y0, x1, y1, sw, shape.ShapeKind == ShapeKind.ArrowDouble);
                break;
            }

            case ShapeKind.Circle:
            case ShapeKind.Ellipse:
            {
                float cx = lx + rw * 0.5f;
                float cy = by + rh * 0.5f;
                float rx = rw * 0.5f;
                float ry = rh * 0.5f;
                const float k = 0.55228475f;
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "{0:0.##} {1:0.##} m {2:0.##} {3:0.##} {4:0.##} {5:0.##} {6:0.##} {7:0.##} c " +
                    "{8:0.##} {9:0.##} {10:0.##} {11:0.##} {12:0.##} {13:0.##} c " +
                    "{14:0.##} {15:0.##} {16:0.##} {17:0.##} {18:0.##} {19:0.##} c " +
                    "{20:0.##} {21:0.##} {22:0.##} {23:0.##} {0:0.##} {1:0.##} c {24} ",
                    cx + rx, cy,
                    cx + rx, cy + ry * k, cx + rx * k, cy + ry, cx, cy + ry,
                    cx - rx * k, cy + ry, cx - rx, cy + ry * k, cx - rx, cy,
                    cx - rx, cy - ry * k, cx - rx * k, cy - ry, cx, cy - ry,
                    cx + rx * k, cy - ry, cx + rx, cy - ry * k,
                    op);
                break;
            }

            case ShapeKind.Triangle:
                AppendPolygonPdf(sb, new[] { (lx + rw * 0.5f, by + rh), (lx + rw, by), (lx, by) }, op);
                break;
            case ShapeKind.TriangleRightPointing:
                AppendPolygonPdf(sb, new[] { (lx, by + rh), (lx + rw, by + rh * 0.5f), (lx, by) }, op);
                break;
            case ShapeKind.TriangleRight:
                AppendPolygonPdf(sb, new[] { (lx, by + rh), (lx + rw, by), (lx, by) }, op);
                break;
            case ShapeKind.Diamond:
                AppendPolygonPdf(sb, new[] { (lx + rw * 0.5f, by + rh), (lx + rw, by + rh * 0.5f), (lx + rw * 0.5f, by), (lx, by + rh * 0.5f) }, op);
                break;
            case ShapeKind.Polygon5:
                AppendRegularPolygonPdf(sb, lx + rw * 0.5f, by + rh * 0.5f, rw * 0.5f, rh * 0.5f, 5, op);
                break;
            case ShapeKind.Polygon6:
                AppendRegularPolygonPdf(sb, lx + rw * 0.5f, by + rh * 0.5f, rw * 0.5f, rh * 0.5f, 6, op);
                break;
            case ShapeKind.Polygon7:
                AppendRegularPolygonPdf(sb, lx + rw * 0.5f, by + rh * 0.5f, rw * 0.5f, rh * 0.5f, 7, op);
                break;
            case ShapeKind.Polygon8:
                AppendRegularPolygonPdf(sb, lx + rw * 0.5f, by + rh * 0.5f, rw * 0.5f, rh * 0.5f, 8, op);
                break;
            case ShapeKind.Polygon9:
                AppendRegularPolygonPdf(sb, lx + rw * 0.5f, by + rh * 0.5f, rw * 0.5f, rh * 0.5f, 9, op);
                break;
            case ShapeKind.Star:
            {
                var pts = new (float X, float Y)[10];
                float cx = lx + rw * 0.5f, cy = by + rh * 0.5f;
                for (int i = 0; i < 10; i++)
                {
                    float ang = MathF.PI * 0.5f - i * (MathF.PI / 5f);
                    float scale = (i % 2 == 0) ? 0.5f : 0.21f;
                    pts[i] = (cx + MathF.Cos(ang) * rw * scale, cy + MathF.Sin(ang) * rh * scale);
                }
                AppendPolygonPdf(sb, pts, op);
                break;
            }

            default:
                sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.##} {1:0.##} {2:0.##} {3:0.##} re {4} ", lx, by, rw, rh, op);
                break;
        }

        sb.AppendLine("Q");
    }

    private static void AppendVectorArrow(StringBuilder sb, float x0, float y0, float x1, float y1, float sw, bool doubleHeaded)
    {
        float dx = x1 - x0;
        float dy = y1 - y0;
        float len = MathF.Sqrt(dx * dx + dy * dy);
        if (len < 1f) return;

        float ux = dx / len;
        float uy = dy / len;
        float nx = -uy;
        float ny = ux;
        float hw = Math.Max(0.4f, sw * 0.5f);
        float desiredHeadLen = Math.Clamp(sw * 4.0f, 9.0f, 39.0f);
        float desiredHeadW = Math.Max(desiredHeadLen * 0.50f, hw * 2.1f);

        if (!doubleHeaded)
        {
            float headLen = Math.Min(desiredHeadLen, len);
            float scale = Math.Clamp(headLen / desiredHeadLen, 0.45f, 1.0f);
            float headW = Math.Max(desiredHeadW * scale, hw * 1.35f);
            float bx = x1 - ux * headLen;
            float by = y1 - uy * headLen;

            if (len <= headLen + 0.5f)
            {
                AppendPolygonPdf(sb, [(x1, y1), (bx + nx * headW, by + ny * headW), (bx - nx * headW, by - ny * headW)], "f");
                return;
            }

            AppendPolygonPdf(sb,
            [
                (x0 + nx * hw, y0 + ny * hw),
                (bx + nx * hw, by + ny * hw),
                (bx + nx * headW, by + ny * headW),
                (x1, y1),
                (bx - nx * headW, by - ny * headW),
                (bx - nx * hw, by - ny * hw),
                (x0 - nx * hw, y0 - ny * hw)
            ], "f");
            return;
        }

        float dHeadLen = Math.Min(desiredHeadLen, len * 0.48f);
        float dScale = Math.Clamp(dHeadLen / desiredHeadLen, 0.45f, 1.0f);
        float dHeadW = Math.Max(desiredHeadW * dScale, hw * 1.35f);

        if (len <= dHeadLen * 2.0f + 0.5f)
        {
            float mx = (x0 + x1) * 0.5f;
            float my = (y0 + y1) * 0.5f;
            AppendPolygonPdf(sb,
            [
                (x0, y0),
                (mx + nx * dHeadW, my + ny * dHeadW),
                (x1, y1),
                (mx - nx * dHeadW, my - ny * dHeadW)
            ], "f");
            return;
        }

        float b0x = x0 + ux * dHeadLen;
        float b0y = y0 + uy * dHeadLen;
        float b1x = x1 - ux * dHeadLen;
        float b1y = y1 - uy * dHeadLen;

        AppendPolygonPdf(sb,
        [
            (x0, y0),
            (b0x + nx * dHeadW, b0y + ny * dHeadW),
            (b0x + nx * hw, b0y + ny * hw),
            (b1x + nx * hw, b1y + ny * hw),
            (b1x + nx * dHeadW, b1y + ny * dHeadW),
            (x1, y1),
            (b1x - nx * dHeadW, b1y - ny * dHeadW),
            (b1x - nx * hw, b1y - ny * hw),
            (b0x - nx * hw, b0y - ny * hw),
            (b0x - nx * dHeadW, b0y - ny * dHeadW)
        ], "f");
    }

    private static void AppendPolygonPdf(StringBuilder sb, (float X, float Y)[] pts, string op)
    {
        if (pts.Length < 3) return;
        sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.##} {1:0.##} m ", pts[0].X, pts[0].Y);
        for (int i = 1; i < pts.Length; i++)
            sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.##} {1:0.##} l ", pts[i].X, pts[i].Y);
        sb.AppendFormat(CultureInfo.InvariantCulture, "h {0} ", op);
    }

    private static void AppendRegularPolygonPdf(StringBuilder sb, float cx, float cy, float rx, float ry, int sides, string op)
    {
        var pts = new (float X, float Y)[sides];
        for (int i = 0; i < sides; i++)
        {
            float ang = MathF.PI * 0.5f - i * (2f * MathF.PI / sides);
            pts[i] = (cx + MathF.Cos(ang) * rx, cy + MathF.Sin(ang) * ry);
        }
        AppendPolygonPdf(sb, pts, op);
    }

    private static string EscapePdfLiteral(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char ch in text)
        {
            if (ch == '(' || ch == ')' || ch == '\\') sb.Append('\\').Append(ch);
            else if (ch >= 32 && ch <= 126) sb.Append(ch);
            else if (ch == '\n' || ch == '\r') sb.Append(' ');
            else sb.Append('?');
        }
        return sb.ToString();
    }
}
