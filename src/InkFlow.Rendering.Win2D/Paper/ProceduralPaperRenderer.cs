using System.Numerics;
using InkFlow.Core.Models;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Windows.Foundation;
using Windows.UI;

namespace InkFlow.Rendering.Win2D.Paper;

/// <summary>
/// GPU procedural vector paper renderer (sharp at infinite zoom, <5KB memory vs 68MB 4K raster PNGs).
/// Supports all 9 Stitch Paper Engine templates with live millimeter spacing and contrast/tint control.
/// </summary>
public static class ProceduralPaperRenderer
{
    private const float PxPerMm = 96f / 25.4f;

    public static void DrawPaper(CanvasDrawingSession ds, PaperConfig config, float width, float height, RectF? clipViewport = null)
    {
        var bg = ToWinUiColor(RgbaColor.FromHex(config.IsBlackPaper ? "#16181D" : config.BackgroundHex));
        if (clipViewport is { IsEmpty: false } clip)
            ds.FillRectangle(clip.X, clip.Y, clip.Width, clip.Height, bg);
        else
            ds.FillRectangle(0, 0, width, height, bg);

        if (config.Pattern == PaperPattern.Blank) return;

        float stepPx = Math.Clamp(config.LineSpacingMm, 3f, 25f) * PxPerMm;
        byte alpha = (byte)Math.Clamp(Math.Round(config.LineOpacity * 255f), 12, 230);

        var lineColor = config.IsBlackPaper
            ? Color.FromArgb(alpha, 0x94, 0xA3, 0xB8)
            : Color.FromArgb(alpha, 0x64, 0x88, 0xB8);

        var marginColor = config.IsBlackPaper
            ? Color.FromArgb((byte)Math.Min(255, alpha + 30), 0xFB, 0x71, 0x85)
            : Color.FromArgb((byte)Math.Min(255, alpha + 30), 0xDC, 0x4C, 0x64);

        switch (config.Pattern)
        {
            case PaperPattern.Ruled:
                DrawHorizontalLines(ds, width, height, stepPx, 72f, lineColor, clipViewport);
                ds.DrawLine(84f, 0, 84f, height, marginColor, 1f);
                break;

            case PaperPattern.NarrowRuled:
                DrawHorizontalLines(ds, width, height, stepPx * 0.75f, 64f, lineColor, clipViewport);
                ds.DrawLine(72f, 0, 72f, height, marginColor, 1f);
                break;

            case PaperPattern.MathGrid:
                DrawGrid(ds, width, height, stepPx, lineColor, clipViewport);
                ds.DrawLine(72f, 0, 72f, height, marginColor, 0.9f);
                break;

            case PaperPattern.DotMatrix:
                DrawDots(ds, width, height, stepPx, lineColor, clipViewport);
                break;

            case PaperPattern.Isometric:
                DrawIsometric(ds, width, height, stepPx, lineColor);
                break;

            case PaperPattern.StaffMusic:
                DrawMusicStaff(ds, width, height, stepPx, lineColor, clipViewport);
                break;

            case PaperPattern.Cornell:
                DrawCornell(ds, width, height, stepPx, lineColor, marginColor);
                break;

            case PaperPattern.Planner:
                DrawPlanner(ds, width, height, stepPx, lineColor, marginColor);
                break;
        }
    }

    private static void DrawHorizontalLines(CanvasDrawingSession ds, float w, float h, float step, float topOffset, Color c, RectF? clip)
    {
        float minY = clip is { IsEmpty: false } cp ? Math.Max(topOffset, cp.Top - step) : topOffset;
        float maxY = clip is { IsEmpty: false } cp2 ? Math.Min(h - 24f, cp2.Bottom + step) : h - 24f;
        float x0 = clip is { IsEmpty: false } cp3 ? Math.Max(0f, cp3.Left) : 0f;
        float x1 = clip is { IsEmpty: false } cp4 ? Math.Min(w, cp4.Right) : w;

        float startY = topOffset + MathF.Max(0f, MathF.Floor((minY - topOffset) / step)) * step;
        for (float y = startY; y < maxY; y += step)
            ds.DrawLine(x0, y, x1, y, c, 0.8f);
    }

    private static void DrawGrid(CanvasDrawingSession ds, float w, float h, float step, Color c, RectF? clip)
    {
        float minX = clip is { IsEmpty: false } cp1 ? Math.Max(step, cp1.Left) : step;
        float maxX = clip is { IsEmpty: false } cp2 ? Math.Min(w, cp2.Right) : w;
        float minY = clip is { IsEmpty: false } cp3 ? Math.Max(step, cp3.Top) : step;
        float maxY = clip is { IsEmpty: false } cp4 ? Math.Min(h, cp4.Bottom) : h;

        float startX = step + MathF.Max(0f, MathF.Floor((minX - step) / step)) * step;
        float startY = step + MathF.Max(0f, MathF.Floor((minY - step) / step)) * step;

        float lineTop = clip is { IsEmpty: false } cpy0 ? Math.Max(0f, cpy0.Top) : 0f;
        float lineBot = clip is { IsEmpty: false } cpy1 ? Math.Min(h, cpy1.Bottom) : h;
        float lineLeft = clip is { IsEmpty: false } cpx0 ? Math.Max(0f, cpx0.Left) : 0f;
        float lineRight = clip is { IsEmpty: false } cpx1 ? Math.Min(w, cpx1.Right) : w;

        for (float x = startX; x < maxX; x += step)
            ds.DrawLine(x, lineTop, x, lineBot, c, 0.75f);
        for (float y = startY; y < maxY; y += step)
            ds.DrawLine(lineLeft, y, lineRight, y, c, 0.75f);
    }

    private static void DrawDots(CanvasDrawingSession ds, float w, float h, float step, Color c, RectF? clip)
    {
        float minX = clip is { IsEmpty: false } cp1 ? Math.Max(step, cp1.Left) : step;
        float maxX = clip is { IsEmpty: false } cp2 ? Math.Min(w, cp2.Right) : w;
        float minY = clip is { IsEmpty: false } cp3 ? Math.Max(step, cp3.Top) : step;
        float maxY = clip is { IsEmpty: false } cp4 ? Math.Min(h, cp4.Bottom) : h;

        float startX = step + MathF.Max(0f, MathF.Floor((minX - step) / step)) * step;
        float startY = step + MathF.Max(0f, MathF.Floor((minY - step) / step)) * step;

        for (float y = startY; y < maxY; y += step)
            for (float x = startX; x < maxX; x += step)
                ds.FillRectangle(x - 1.0f, y - 1.0f, 2.0f, 2.0f, c);
    }

    private static void DrawIsometric(CanvasDrawingSession ds, float w, float h, float step, Color c)
    {
        float dx = step * MathF.Cos(MathF.PI / 6f);
        float tan30 = MathF.Tan(MathF.PI / 6f);
        for (float x = 0; x <= w; x += dx)
            ds.DrawLine(x, 0, x, h, c, 0.65f);

        float maxSpan = h + w * tan30;
        for (float y = -w * tan30; y <= maxSpan; y += step)
        {
            ds.DrawLine(0, y, w, y + w * tan30, c, 0.65f);
            ds.DrawLine(0, y + w * tan30, w, y, c, 0.65f);
        }
    }

    private static void DrawMusicStaff(CanvasDrawingSession ds, float w, float h, float step, Color c, RectF? clip)
    {
        float lineGap = Math.Max(7f, step * 0.35f);
        float staffGap = lineGap * 9f;
        float minY = clip is { IsEmpty: false } cp1 ? cp1.Top - lineGap * 4f : 84f;
        float maxY = clip is { IsEmpty: false } cp2 ? Math.Min(h - 48f, cp2.Bottom) : h - 48f;
        float x0 = clip is { IsEmpty: false } cp3 ? Math.Max(48f, cp3.Left) : 48f;
        float x1 = clip is { IsEmpty: false } cp4 ? Math.Min(w - 48f, cp4.Right) : w - 48f;
        if (x1 <= x0) return;

        float startBase = 84f + MathF.Max(0f, MathF.Floor((minY - 84f) / staffGap)) * staffGap;
        for (float baseY = startBase; baseY + lineGap * 4f < maxY; baseY += staffGap)
        {
            for (int i = 0; i < 5; i++)
            {
                float y = baseY + i * lineGap;
                ds.DrawLine(x0, y, x1, y, c, 1f);
            }
        }
    }

    private static void DrawCornell(CanvasDrawingSession ds, float w, float h, float step, Color c, Color accent)
    {
        float headerY = 110f;
        float cueX = w * 0.28f;
        float summaryY = h - 180f;

        ds.DrawLine(32f, headerY, w - 32f, headerY, accent, 1.2f);
        ds.DrawLine(cueX, headerY, cueX, summaryY, accent, 1.2f);
        ds.DrawLine(32f, summaryY, w - 32f, summaryY, accent, 1.2f);

        for (float y = headerY + step; y < summaryY - 8f; y += step)
            ds.DrawLine(cueX + 12f, y, w - 32f, y, c, 0.75f);
        for (float y = summaryY + step; y < h - 24f; y += step)
            ds.DrawLine(32f, y, w - 32f, y, c, 0.75f);
    }

    private static void DrawPlanner(CanvasDrawingSession ds, float w, float h, float step, Color c, Color accent)
    {
        float pad = 40f;
        float headerH = 90f;
        ds.DrawRoundedRectangle(new Rect(pad, pad, w - pad * 2, headerH), 6, 6, accent, 1.2f);
        float colW = (w - pad * 3) / 3f;
        float topY = pad + headerH + 20f;
        float bodyH = h - topY - pad;
        for (int col = 0; col < 3; col++)
        {
            float x = pad + col * (colW + pad * 0.5f);
            ds.DrawRoundedRectangle(new Rect(x, topY, colW, bodyH), 6, 6, c, 1.1f);
            for (float y = topY + step * 1.4f; y < topY + bodyH - 12f; y += step)
                ds.DrawLine(x + 10f, y, x + colW - 10f, y, c, 0.65f);
        }
    }

    internal static Color ToWinUiColor(RgbaColor rgba) =>
        Color.FromArgb(rgba.A, rgba.R, rgba.G, rgba.B);
}
