using System.Numerics;
using InkFlow.Core.Models;
using InkFlow.Core.Tools;
using InkFlow.Rendering.Win2D.Surface;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Windows.UI;

namespace InkFlow.Rendering.Win2D.Brushes;

/// <summary>
/// Specialized Win2D GPU brush renderers for all 5 InkFlow Studio nib engines:
/// Fountain, Ballpoint, Pencil (deterministic graphite grain), Calligraphy (oriented flat nib),
/// Chisel Highlighter (Min/Multiply-safe compositing), plus Fading Laser Trail & Live Stroke Preview.
/// </summary>
public static class InkBrushRenderer
{
    public static void DrawStroke(CanvasDrawingSession ds, InkStrokeEntity stroke, bool isBlackPaper)
    {
        var pts = stroke.Points;
        if (pts.Count == 0) return;

        if (ScrbleInkEngine.TryDrawStroke(ds, stroke, isBlackPaper, isLiveWet: false))
            return;

        DrawStrokeRange(ds, stroke, 1, pts.Count - 1, isBlackPaper, isLiveTip: false);
    }

    public static void DrawStrokeRange(
        CanvasDrawingSession ds,
        InkStrokeEntity stroke,
        int startSegIdx,
        int endSegIdx,
        bool isBlackPaper,
        bool isLiveTip = false,
        bool forceVectorFallback = false)
    {
        var pts = stroke.Points;
        if (pts.Count == 0) return;

        if (!forceVectorFallback &&
            startSegIdx <= 1 &&
            endSegIdx >= pts.Count - 1 &&
            ScrbleInkEngine.TryDrawStroke(ds, stroke, isBlackPaper, isLiveWet: isLiveTip))
        {
            return;
        }

        switch (stroke.PenKind)
        {
            case PenKind.HighlighterChisel:
            case PenKind.HighlighterRound:
                DrawChiselHighlighter(ds, stroke, isBlackPaper);
                break;
            case PenKind.Calligraphy:
                DrawCalligraphyRange(ds, stroke, startSegIdx, endSegIdx, isBlackPaper);
                break;
            case PenKind.Pencil:
                DrawGraphitePencilRange(ds, stroke, startSegIdx, endSegIdx, isBlackPaper);
                break;
            case PenKind.Ballpoint:
                DrawBallpointRange(ds, stroke, startSegIdx, endSegIdx, isBlackPaper);
                break;
            default:
                DrawFountainPenRange(ds, stroke, startSegIdx, endSegIdx, isBlackPaper, isLiveTip);
                break;
        }
    }

    private static void DrawFountainPenRange(
        CanvasDrawingSession ds,
        InkStrokeEntity stroke,
        int startSegIdx,
        int endSegIdx,
        bool isBlackPaper,
        bool isLiveTip)
    {
        var color = Win2DStyleCache.GetAdaptedColor(stroke.ColorHex, isBlackPaper, stroke.Opacity);
        var pts = stroke.Points;
        if (pts.Count == 1)
        {
            ds.FillCircle(pts[0].X, pts[0].Y, Math.Max(0.7f, stroke.BaseWidthPx * 0.5f), color);
            return;
        }

        int from = Math.Max(1, startSegIdx);
        int to = Math.Min(pts.Count - 1, endSegIdx);
        if (from > to) return;

        var style = Win2DStyleCache.RoundStroke;
        int lastIdx = pts.Count - 1;

        int batchStart = from;
        float batchAnchorW = ComputeFountainWidth(stroke, pts, from, lastIdx, isLiveTip);
        float batchSumW = batchAnchorW;

        for (int i = from + 1; i <= to; i++)
        {
            float w = ComputeFountainWidth(stroke, pts, i, lastIdx, isLiveTip);
            if (MathF.Abs(w - batchAnchorW) > 0.14f)
            {
                FlushPolylineBatch(ds, pts, batchStart, i - 1, batchSumW / (i - batchStart), color, style);
                batchStart = i;
                batchAnchorW = w;
                batchSumW = w;
            }
            else
            {
                batchSumW += w;
            }
        }

        FlushPolylineBatch(ds, pts, batchStart, to, batchSumW / (to - batchStart + 1), color, style);
    }

    private static float ComputeFountainWidth(InkStrokeEntity stroke, List<InkPointData> pts, int idx, int lastIdx, bool isLiveTip)
    {
        var p0 = pts[idx - 1];
        var p1 = pts[idx];
        float dt = Math.Max(1f, p1.TimestampMs - p0.TimestampMs);
        float dx = p1.X - p0.X, dy = p1.Y - p0.Y;
        float dist = MathF.Sqrt(dx * dx + dy * dy);
        float velocity = dist / dt;

        float pressureFactor = stroke.PressureEnabled
            ? 0.38f + ((p0.Pressure + p1.Pressure) * 0.5f) * 1.15f
            : 1.0f;
        float velFactor = Math.Clamp(1.12f - velocity * 0.14f, 0.72f, 1.16f);
        float endTaper = (idx == 1 || (!isLiveTip && idx == lastIdx)) ? 0.82f : 1.0f;
        return Math.Max(0.7f, stroke.BaseWidthPx * pressureFactor * velFactor * endTaper);
    }

    private static void DrawBallpointRange(
        CanvasDrawingSession ds,
        InkStrokeEntity stroke,
        int startSegIdx,
        int endSegIdx,
        bool isBlackPaper)
    {
        var color = Win2DStyleCache.GetAdaptedColor(stroke.ColorHex, isBlackPaper, stroke.Opacity);
        var pts = stroke.Points;
        if (pts.Count == 1)
        {
            ds.FillCircle(pts[0].X, pts[0].Y, Math.Max(0.6f, stroke.BaseWidthPx * 0.45f), color);
            return;
        }

        int from = Math.Max(1, startSegIdx);
        int to = Math.Min(pts.Count - 1, endSegIdx);
        if (from > to) return;

        var style = Win2DStyleCache.RoundStroke;
        float width = Math.Max(0.7f, stroke.BaseWidthPx * 0.92f);
        FlushPolylineBatch(ds, pts, from, to, width, color, style);
    }

    private static void DrawGraphitePencilRange(
        CanvasDrawingSession ds,
        InkStrokeEntity stroke,
        int startSegIdx,
        int endSegIdx,
        bool isBlackPaper)
    {
        var baseColor = Win2DStyleCache.GetAdaptedColor(stroke.ColorHex, isBlackPaper, stroke.Opacity * 0.52f);
        var grainColor = Win2DStyleCache.GetAdaptedColor(stroke.ColorHex, isBlackPaper, stroke.Opacity * 0.78f);
        var pts = stroke.Points;
        if (pts.Count == 0) return;

        if (pts.Count == 1)
        {
            float r = Math.Max(0.6f, stroke.BaseWidthPx * 0.48f);
            ds.FillCircle(pts[0].X, pts[0].Y, r, baseColor);
            return;
        }

        int from = Math.Max(1, startSegIdx);
        int to = Math.Min(pts.Count - 1, endSegIdx);
        if (from > to) return;

        var style = Win2DStyleCache.RoundStroke;

        // 1. Batched soft graphite base pass
        int batchStart = from;
        float batchAnchorW = ComputePencilWidth(stroke, pts[from - 1], pts[from]);
        float batchSumW = batchAnchorW;

        for (int i = from + 1; i <= to; i++)
        {
            float w = ComputePencilWidth(stroke, pts[i - 1], pts[i]);
            if (MathF.Abs(w - batchAnchorW) > 0.14f)
            {
                FlushPolylineBatch(ds, pts, batchStart, i - 1, batchSumW / (i - batchStart), baseColor, style);
                batchStart = i;
                batchAnchorW = w;
                batchSumW = w;
            }
            else
            {
                batchSumW += w;
            }
        }
        FlushPolylineBatch(ds, pts, batchStart, to, batchSumW / (to - batchStart + 1), baseColor, style);

        // 2. Arc-length proportional deterministic grain stipples (shared with ScrbleInkEngine)
        uint baseSeed = (uint)(stroke.Id.GetHashCode() ^ 0x5A17);
        float grainCarry = 0f;
        bool useCarry = from == 1;

        for (int i = from; i <= to; i++)
        {
            var p0 = pts[i - 1];
            var p1 = pts[i];
            float w = ComputePencilWidth(stroke, p0, p1);
            ScrbleInkEngine.DrawPencilGrainStipple(
                ds,
                baseSeed,
                i,
                p0.X,
                p0.Y,
                p1.X,
                p1.Y,
                w,
                tiltBoost: 1f,
                grainColor,
                ref grainCarry,
                useCarry);
        }
    }

    private static float ComputePencilWidth(InkStrokeEntity stroke, InkPointData p0, InkPointData p1)
    {
        float pFactor = stroke.PressureEnabled ? (0.45f + ((p0.Pressure + p1.Pressure) * 0.5f) * 0.95f) : 1.0f;
        return Math.Max(1.0f, stroke.BaseWidthPx * pFactor);
    }

    private static void DrawCalligraphyRange(
        CanvasDrawingSession ds,
        InkStrokeEntity stroke,
        int startSegIdx,
        int endSegIdx,
        bool isBlackPaper)
    {
        var color = Win2DStyleCache.GetAdaptedColor(stroke.ColorHex, isBlackPaper, stroke.Opacity);
        var pts = stroke.Points;
        if (pts.Count == 0) return;

        // Flat calligraphy nib oriented at 45° angle (matches ScrbleInkEngine PenType == 2)
        const float nibAngle = -MathF.PI / 4f;
        var nibDir = new Vector2(MathF.Cos(nibAngle), MathF.Sin(nibAngle));

        if (pts.Count == 1)
        {
            var half = nibDir * Math.Max(1.5f, stroke.BaseWidthPx * 0.95f);
            ds.DrawLine(pts[0].X - half.X, pts[0].Y - half.Y, pts[0].X + half.X, pts[0].Y + half.Y, color, 2.2f);
            return;
        }

        int from = Math.Max(1, startSegIdx);
        int to = Math.Min(pts.Count - 1, endSegIdx);
        if (from > to) return;

        using var pb = new CanvasPathBuilder(ds);
        pb.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Winding);
        bool hasAnyQuad = false;

        for (int i = from; i <= to; i++)
        {
            var p0 = pts[i - 1];
            var p1 = pts[i];
            float dx = p1.X - p0.X, dy = p1.Y - p0.Y;
            if (dx * dx + dy * dy < 1e-4f) continue;

            float p0Scale = stroke.PressureEnabled ? (0.55f + p0.Pressure * 0.9f) : 1.0f;
            float p1Scale = stroke.PressureEnabled ? (0.55f + p1.Pressure * 0.9f) : 1.0f;

            var h0 = nibDir * Math.Max(1.2f, stroke.BaseWidthPx * 0.95f * p0Scale);
            var h1 = nibDir * Math.Max(1.2f, stroke.BaseWidthPx * 0.95f * p1Scale);

            // Enforce consistent winding so overlapping quads never cancel under Winding fill
            if (h0.X * dy - h0.Y * dx >= 0f)
            {
                pb.BeginFigure(p0.X - h0.X, p0.Y - h0.Y);
                pb.AddLine(p0.X + h0.X, p0.Y + h0.Y);
                pb.AddLine(p1.X + h1.X, p1.Y + h1.Y);
                pb.AddLine(p1.X - h1.X, p1.Y - h1.Y);
            }
            else
            {
                pb.BeginFigure(p0.X + h0.X, p0.Y + h0.Y);
                pb.AddLine(p0.X - h0.X, p0.Y - h0.Y);
                pb.AddLine(p1.X - h1.X, p1.Y - h1.Y);
                pb.AddLine(p1.X + h1.X, p1.Y + h1.Y);
            }
            pb.EndFigure(CanvasFigureLoop.Closed);
            hasAnyQuad = true;
        }

        if (hasAnyQuad)
        {
            using var geom = CanvasGeometry.CreatePath(pb);
            ds.FillGeometry(geom, color);
        }
    }

    private static void DrawChiselHighlighter(CanvasDrawingSession ds, InkStrokeEntity stroke, bool isBlackPaper)
    {
        var pts = stroke.Points;
        if (pts.Count == 0) return;

        var raw = RgbaColor.FromHex(stroke.ColorHex);
        float opacity = Math.Clamp(stroke.Opacity, 0.15f, 1.0f);
        byte alpha = isBlackPaper
            ? (byte)Math.Clamp(opacity * 175f, 25, 175)
            : (byte)Math.Clamp(opacity * 200f, 28, 200);
        var color = Color.FromArgb(alpha, raw.R, raw.G, raw.B);

        bool isRound = stroke.PenKind == PenKind.HighlighterRound;
        if (pts.Count == 1)
        {
            float half = Math.Max(4f, stroke.BaseWidthPx * 0.5f);
            var prevB = ds.Blend;
            ds.Blend = isBlackPaper ? CanvasBlend.SourceOver : CanvasBlend.Min;
            if (isRound)
                ds.FillCircle(pts[0].X, pts[0].Y, half, color);
            else
                ds.FillRectangle(pts[0].X - half, pts[0].Y - half, half * 2f, half * 2f, color);
            ds.Blend = prevB;
            return;
        }

        using var pb = new CanvasPathBuilder(ds);
        pb.BeginFigure(pts[0].X, pts[0].Y);
        for (int i = 1; i < pts.Count; i++) pb.AddLine(pts[i].X, pts[i].Y);
        pb.EndFigure(CanvasFigureLoop.Open);
        using var geom = CanvasGeometry.CreatePath(pb);

        var prevBlend = ds.Blend;
        // Min blend preserves dark text crispness on light paper; SourceOver glows gently on black paper
        ds.Blend = isBlackPaper ? CanvasBlend.SourceOver : CanvasBlend.Min;
        var style = isRound ? Win2DStyleCache.RoundStroke : Win2DStyleCache.FlatBevelStroke;
        ds.DrawGeometry(geom, color, Math.Max(8f, stroke.BaseWidthPx), style);
        ds.Blend = prevBlend;
    }

    private static void FlushPolylineBatch(
        CanvasDrawingSession ds,
        List<InkPointData> pts,
        int startSegIdx,
        int endSegIdx,
        float width,
        Color color,
        CanvasStrokeStyle style)
    {
        int segCount = endSegIdx - startSegIdx + 1;
        if (segCount <= 0) return;

        if (segCount <= 3)
        {
            for (int k = startSegIdx; k <= endSegIdx; k++)
            {
                ds.DrawLine(pts[k - 1].X, pts[k - 1].Y, pts[k].X, pts[k].Y, color, width, style);
            }
            return;
        }

        using var pb = new CanvasPathBuilder(ds);
        pb.BeginFigure(pts[startSegIdx - 1].X, pts[startSegIdx - 1].Y);
        for (int k = startSegIdx; k <= endSegIdx; k++)
        {
            pb.AddLine(pts[k].X, pts[k].Y);
        }
        pb.EndFigure(CanvasFigureLoop.Open);
        using var geom = CanvasGeometry.CreatePath(pb);
        ds.DrawGeometry(geom, color, width, style);
    }

    /// <summary>Draws a smooth glowing comet-tail laser trail dissolving over time.</summary>
    public static void DrawLaserTrail(CanvasDrawingSession ds, FadingLaserTrail trail, long nowMs)
    {
        var pts = trail.GetActivePoints(nowMs);
        if (pts.Count == 0) return;

        var baseRgb = RgbaColor.FromHex(trail.ColorHex);
        var style = Win2DStyleCache.RoundStroke;

        for (int i = 1; i < pts.Count; i++)
        {
            var a = pts[i - 1];
            var b = pts[i];
            float ageRatio = 1f - Math.Clamp((nowMs - b.TimestampMs) / (float)trail.LifetimeMs, 0f, 1f);
            if (ageRatio <= 0.02f) continue;

            var glowColor = Color.FromArgb((byte)(ageRatio * 140), baseRgb.R, baseRgb.G, baseRgb.B);
            var coreColor = Color.FromArgb((byte)(ageRatio * 245), 255, 255, 255);
            ds.DrawLine(a.X, a.Y, b.X, b.Y, glowColor, 3f + ageRatio * 10f, style);
            ds.DrawLine(a.X, a.Y, b.X, b.Y, coreColor, 1f + ageRatio * 2.5f, style);
        }

        // Bright active laser dot at tip
        var tip = pts[^1];
        float tipLife = 1f - Math.Clamp((nowMs - tip.TimestampMs) / (float)trail.LifetimeMs, 0f, 1f);
        if (tipLife > 0.1f)
        {
            ds.FillCircle(tip.X, tip.Y, 9f * tipLife, Color.FromArgb((byte)(tipLife * 140), baseRgb.R, baseRgb.G, baseRgb.B));
            ds.FillCircle(tip.X, tip.Y, 3.5f * tipLife, Color.FromArgb((byte)(tipLife * 255), 255, 255, 255));
        }
    }

    /// <summary>Draws a clean tactile eraser contact ring at the active stylus/mouse point.</summary>
    public static void DrawEraserCursor(CanvasDrawingSession ds, PointF pos, float radius, bool isBlackPaper)
    {
        var fill = isBlackPaper ? Color.FromArgb(40, 251, 113, 133) : Color.FromArgb(32, 30, 90, 168);
        var ring = isBlackPaper ? Color.FromArgb(200, 251, 113, 133) : Color.FromArgb(190, 30, 90, 168);
        ds.FillCircle(pos.X, pos.Y, radius, fill);
        ds.DrawCircle(pos.X, pos.Y, radius, ring, 1.5f);
    }

    /// <summary>Draws the Stitch Screen 2 "Live Stroke Dynamics" S-curve preview for any PenProfile.</summary>
    public static void DrawLiveStrokePreview(CanvasDrawingSession ds, PenProfile profile, float width, float height, bool isDarkUi)
    {
        if (width <= 8f || height <= 8f) return;

        var sample = new InkStrokeEntity
        {
            PenKind = profile.Kind,
            ColorHex = profile.ColorHex,
            BaseWidthPx = Math.Clamp(profile.WidthMm * 2.8f, 1.4f, 18f),
            Opacity = profile.Opacity,
            PressureEnabled = profile.PressureEnabled
        };

        const int steps = 40;
        float padX = 18f;
        float midY = height * 0.52f;
        float amp = height * 0.24f;
        for (int i = 0; i <= steps; i++)
        {
            float t = i / (float)steps;
            float x = padX + (width - padX * 2f) * t;
            float y = midY + MathF.Sin(t * MathF.PI * 2f) * amp * MathF.Sin(t * MathF.PI);
            float pressure = 0.25f + 0.75f * MathF.Sin(t * MathF.PI);
            sample.Points.Add(new InkPointData(x, y, pressure, 0, 0, i * 8));
        }

        DrawStroke(ds, sample, isDarkUi);
    }
}
