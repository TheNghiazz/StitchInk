using System.Numerics;
using InkFlow.Core.Models;
using InkFlow.Rendering.Win2D.Surface;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Input.Inking;

namespace InkFlow.Rendering.Win2D.Brushes;

/// <summary>
/// Writing &amp; rendering engine extracted from Scrble Ink (InkNotes.dll) via REA + Ghidra:
/// uses Windows.UI.Input.Inking (InkDrawingAttributes, InkStrokeBuilder, InkPoint,
/// InkStroke.GetRenderingSegments) paired with Win2D CanvasGeometry / CanvasPathBuilder
/// for smooth cubic-Bezier Ballpoint, Fountain, tilt-aware Pencil grain,
/// 45-degree 1:2 Calligraphy nib, and Round/Squared Highlighters.
/// </summary>
internal static class ScrbleInkEngine
{
    private readonly record struct StrokeCacheKey(
        Guid Id,
        int PointCount,
        PenKind Kind,
        uint Argb,
        int WidthTenths,
        int OpacityPct,
        bool PressureEnabled);

    [ThreadStatic]
    private static InkStrokeBuilder? _strokeBuilder;

    [ThreadStatic]
    private static List<InkPoint>? _inkPointScratch;

    [ThreadStatic]
    private static Dictionary<StrokeCacheKey, IReadOnlyList<InkStrokeRenderingSegment>>? _segmentCache;

    private static InkStrokeBuilder StrokeBuilder => _strokeBuilder ??= new InkStrokeBuilder();

    /// <summary>
    /// Creates Windows.UI.Input.Inking.InkDrawingAttributes matching Scrble Ink's
    /// FUN_1811f4420 / FUN_1811f4760 / FUN_1811f4640 nib configuration.
    /// </summary>
    public static InkDrawingAttributes CreateDrawingAttributes(
        PenKind kind,
        Color color,
        float baseWidthPx,
        float opacity,
        bool pressureEnabled)
    {
        float w = Math.Clamp(baseWidthPx, 0.8f, 180f);

        if (kind == PenKind.Pencil)
        {
            var pencil = InkDrawingAttributes.CreateForPencil();
            pencil.Color = Color.FromArgb(255, color.R, color.G, color.B);
            pencil.Size = new Size(w, w);
            pencil.IgnorePressure = !pressureEnabled;
            pencil.FitToCurve = true;
            pencil.PencilProperties.Opacity = Math.Clamp(opacity, 0.08f, 1.0f);
            return pencil;
        }

        var attrs = new InkDrawingAttributes
        {
            Color = color,
            FitToCurve = true
        };

        switch (kind)
        {
            case PenKind.Calligraphy:
                // Scrble Ink PenType == 2: Rectangle PenTip, 1:2 aspect ratio, rotated 45 deg (pi/4)
                attrs.PenTip = PenTipShape.Rectangle;
                attrs.IgnorePressure = !pressureEnabled;
                attrs.DrawAsHighlighter = false;
                attrs.Size = new Size(w, Math.Clamp(w * 2.0f, 1.5f, 220f));
                attrs.PenTipTransform = Matrix3x2.CreateRotation(MathF.PI / 4f);
                break;

            case PenKind.HighlighterRound:
                // Scrble Ink PenType == 3 (_HighlighterButton): Circle PenTip, DrawAsHighlighter, IgnorePressure
                attrs.PenTip = PenTipShape.Circle;
                attrs.DrawAsHighlighter = true;
                attrs.IgnorePressure = true;
                attrs.Size = new Size(Math.Clamp(w, 6f, 220f), Math.Clamp(w, 6f, 220f));
                attrs.PenTipTransform = Matrix3x2.Identity;
                break;

            case PenKind.HighlighterChisel:
                // Scrble Ink PenType == 4 (_HighlighterSquaredButton): Rectangle PenTip, DrawAsHighlighter, IgnorePressure
                attrs.PenTip = PenTipShape.Rectangle;
                attrs.DrawAsHighlighter = true;
                attrs.IgnorePressure = true;
                attrs.Size = new Size(Math.Clamp(w, 6f, 220f), Math.Clamp(w, 6f, 220f));
                attrs.PenTipTransform = Matrix3x2.Identity;
                break;

            case PenKind.Fountain:
            case PenKind.Ballpoint:
            default:
                // Scrble Ink PenType == 0 (BallpointPen): Circle PenTip, Identity PenTipTransform
                attrs.PenTip = PenTipShape.Circle;
                attrs.DrawAsHighlighter = false;
                attrs.IgnorePressure = !pressureEnabled;
                attrs.Size = new Size(w, w);
                attrs.PenTipTransform = Matrix3x2.Identity;
                break;
        }

        return attrs;
    }

    public static bool TryDrawStroke(
        CanvasDrawingSession ds,
        InkStrokeEntity stroke,
        bool isBlackPaper,
        bool isLiveWet = false)
    {
        if (stroke.Points.Count == 0 || stroke.PenKind == PenKind.Laser)
            return false;

        try
        {
            var color = ResolveColor(stroke, isBlackPaper);
            var segments = isLiveWet
                ? BuildRenderingSegments(stroke, color)
                : GetOrBuildCachedSegments(stroke, color);

            if (segments is null || segments.Count == 0)
                return false;

            switch (stroke.PenKind)
            {
                case PenKind.HighlighterRound:
                    DrawHighlighterSegments(ds, stroke, segments, color, isBlackPaper, isRound: true);
                    return true;

                case PenKind.HighlighterChisel:
                    DrawHighlighterSegments(ds, stroke, segments, color, isBlackPaper, isRound: false);
                    return true;

                case PenKind.Calligraphy:
                    DrawCalligraphySegments(ds, stroke, segments, color);
                    return true;

                case PenKind.Pencil:
                    DrawPencilSegments(ds, stroke, segments, isBlackPaper);
                    return true;

                case PenKind.Fountain:
                    DrawVariableWidthSegments(ds, stroke, segments, color, isFountain: true, isLiveWet);
                    return true;

                case PenKind.Ballpoint:
                default:
                    DrawBallpointSegments(ds, stroke, segments, color);
                    return true;
            }
        }
        catch
        {
            return false;
        }
    }

    internal static void DrawPencilGrainStipple(
        CanvasDrawingSession ds,
        uint baseSeed,
        int segmentIndex,
        float p0x,
        float p0y,
        float p1x,
        float p1y,
        float strokeWidth,
        float tiltBoost,
        Color grainColor,
        ref float grainCarry,
        bool useCarry)
    {
        float sdx = p1x - p0x;
        float sdy = p1y - p0y;
        float segLen = MathF.Sqrt(sdx * sdx + sdy * sdy);
        if (segLen < 0.05f) return;

        uint seed = baseSeed ^ ((uint)segmentIndex * 2654435761u);
        seed = seed * 1664525u + 1013904223u;

        int grains;
        if (useCarry)
        {
            grainCarry += segLen * 0.65f * tiltBoost;
            grains = Math.Min(14, (int)grainCarry);
            grainCarry -= grains;
        }
        else
        {
            float expected = segLen * 0.65f * tiltBoost;
            grains = (int)expected;
            float frac = ((seed >> 8) & 0xFF) / 255f;
            if (frac < (expected - grains)) grains++;
            grains = Math.Min(14, grains);
        }

        if (grains <= 0) return;

        float w = strokeWidth * tiltBoost;
        float halfW = w * 0.48f;
        float r = Math.Max(0.45f, w * 0.16f);
        float d = r * 2f;

        for (int g = 0; g < grains; g++)
        {
            seed = seed * 1664525u + 1013904223u;
            float t = ((seed >> 8) & 0xFF) / 255f;
            seed = seed * 1664525u + 1013904223u;
            float ox = ((((seed >> 8) & 0xFF) / 255f) * 2f - 1f) * halfW;
            seed = seed * 1664525u + 1013904223u;
            float oy = ((((seed >> 8) & 0xFF) / 255f) * 2f - 1f) * halfW;

            ds.FillRectangle(p0x + sdx * t + ox - r, p0y + sdy * t + oy - r, d, d, grainColor);
        }
    }

    private static IReadOnlyList<InkStrokeRenderingSegment>? GetOrBuildCachedSegments(
        InkStrokeEntity stroke,
        Color color)
    {
        uint argb = ((uint)color.A << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;
        var key = new StrokeCacheKey(
            stroke.Id,
            stroke.Points.Count,
            stroke.PenKind,
            argb,
            (int)MathF.Round(stroke.BaseWidthPx * 10f),
            (int)Math.Round(stroke.Opacity * 100f),
            stroke.PressureEnabled);

        _segmentCache ??= new Dictionary<StrokeCacheKey, IReadOnlyList<InkStrokeRenderingSegment>>(256);
        if (_segmentCache.TryGetValue(key, out var cached))
            return cached;

        var built = BuildRenderingSegments(stroke, color);
        if (built is null) return null;

        if (_segmentCache.Count >= 1024)
            _segmentCache.Clear();

        _segmentCache[key] = built;
        return built;
    }

    private static IReadOnlyList<InkStrokeRenderingSegment>? BuildRenderingSegments(
        InkStrokeEntity stroke,
        Color color)
    {
        var pts = stroke.Points;
        if (pts.Count == 0) return null;

        var attrs = CreateDrawingAttributes(
            stroke.PenKind,
            color,
            stroke.BaseWidthPx,
            stroke.Opacity,
            stroke.PressureEnabled);

        var builder = StrokeBuilder;
        builder.SetDefaultDrawingAttributes(attrs);

        var inkPoints = _inkPointScratch ??= new List<InkPoint>(256);
        inkPoints.Clear();
        if (inkPoints.Capacity < pts.Count)
            inkPoints.Capacity = pts.Count;

        bool isFountain = stroke.PenKind == PenKind.Fountain;
        int lastIdx = pts.Count - 1;

        for (int i = 0; i < pts.Count; i++)
        {
            var p = pts[i];
            float pressure = Math.Clamp(p.Pressure, 0.05f, 1.0f);

            if (isFountain && i > 0)
            {
                var prev = pts[i - 1];
                float dt = Math.Max(1f, p.TimestampMs - prev.TimestampMs);
                float dx = p.X - prev.X;
                float dy = p.Y - prev.Y;
                float vel = MathF.Sqrt(dx * dx + dy * dy) / dt;
                float velFactor = Math.Clamp(1.12f - vel * 0.14f, 0.65f, 1.15f);
                float endTaper = i == lastIdx ? 0.80f : 1.0f;
                pressure = Math.Clamp(pressure * velFactor * endTaper, 0.08f, 1.0f);
            }

            float tiltX = Math.Clamp(p.TiltX, -90f, 90f);
            float tiltY = Math.Clamp(p.TiltY, -90f, 90f);
            ulong ts = (ulong)Math.Max(0L, p.TimestampMs) * 1000UL;
            inkPoints.Add(new InkPoint(new Point(p.X, p.Y), pressure, tiltX, tiltY, ts));
        }

        var inkStroke = builder.CreateStrokeFromInkPoints(inkPoints, Matrix3x2.Identity);
        inkPoints.Clear();
        return inkStroke.GetRenderingSegments();
    }

    private static void DrawBallpointSegments(
        CanvasDrawingSession ds,
        InkStrokeEntity stroke,
        IReadOnlyList<InkStrokeRenderingSegment> segments,
        Color color)
    {
        if (segments.Count == 1)
        {
            var p = segments[0].Position;
            ds.FillCircle((float)p.X, (float)p.Y, Math.Max(0.6f, stroke.BaseWidthPx * 0.46f), color);
            return;
        }

        if (!stroke.PressureEnabled)
        {
            using var geom = BuildBezierGeometry(ds, segments);
            ds.DrawGeometry(geom, color, Math.Max(0.7f, stroke.BaseWidthPx * 0.92f), Win2DStyleCache.RoundStroke);
            return;
        }

        DrawVariableWidthSegments(ds, stroke, segments, color, isFountain: false, isLiveWet: false);
    }

    private static void DrawVariableWidthSegments(
        CanvasDrawingSession ds,
        InkStrokeEntity stroke,
        IReadOnlyList<InkStrokeRenderingSegment> segments,
        Color color,
        bool isFountain,
        bool isLiveWet)
    {
        if (segments.Count == 1)
        {
            var p = segments[0].Position;
            ds.FillCircle((float)p.X, (float)p.Y, Math.Max(0.7f, stroke.BaseWidthPx * 0.5f), color);
            return;
        }

        var style = Win2DStyleCache.RoundStroke;
        int lastIdx = segments.Count - 1;
        int batchStart = 1;
        float anchorW = ComputeSegmentWidth(stroke, segments[1], 1, lastIdx, isFountain, isLiveWet);
        float sumW = anchorW;

        for (int i = 2; i <= lastIdx; i++)
        {
            float w = ComputeSegmentWidth(stroke, segments[i], i, lastIdx, isFountain, isLiveWet);
            if (MathF.Abs(w - anchorW) > 0.14f)
            {
                FlushBezierBatch(ds, segments, batchStart, i - 1, sumW / (i - batchStart), color, style);
                batchStart = i;
                anchorW = w;
                sumW = w;
            }
            else
            {
                sumW += w;
            }
        }

        FlushBezierBatch(ds, segments, batchStart, lastIdx, sumW / (lastIdx - batchStart + 1), color, style);
    }

    private static float ComputeSegmentWidth(
        InkStrokeEntity stroke,
        InkStrokeRenderingSegment seg,
        int idx,
        int lastIdx,
        bool isFountain,
        bool isLiveWet)
    {
        float pFactor = stroke.PressureEnabled
            ? (isFountain ? 0.38f + seg.Pressure * 1.15f : 0.65f + seg.Pressure * 0.55f)
            : 1.0f;
        float endTaper = isFountain && (idx == 1 || (!isLiveWet && idx == lastIdx)) ? 0.82f : 1.0f;
        return Math.Max(0.7f, stroke.BaseWidthPx * pFactor * endTaper);
    }

    private static void DrawCalligraphySegments(
        CanvasDrawingSession ds,
        InkStrokeEntity stroke,
        IReadOnlyList<InkStrokeRenderingSegment> segments,
        Color color)
    {
        // Scrble Ink PenType == 2: 45-degree rotated 1:2 rectangular nib
        const float nibAngle = -MathF.PI / 4f;
        var nibDir = new Vector2(MathF.Cos(nibAngle), MathF.Sin(nibAngle));

        if (segments.Count == 1)
        {
            var p = segments[0].Position;
            var half = nibDir * Math.Max(1.5f, stroke.BaseWidthPx * 0.9f);
            ds.DrawLine((float)p.X - half.X, (float)p.Y - half.Y, (float)p.X + half.X, (float)p.Y + half.Y, color, 2.2f);
            return;
        }

        using var pb = new CanvasPathBuilder(ds);
        pb.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Winding);
        bool hasAnyQuad = false;

        for (int i = 1; i < segments.Count; i++)
        {
            var s0 = segments[i - 1];
            var s1 = segments[i];
            var p0 = new Vector2((float)s0.Position.X, (float)s0.Position.Y);
            var p1 = new Vector2((float)s1.Position.X, (float)s1.Position.Y);
            float dx = p1.X - p0.X;
            float dy = p1.Y - p0.Y;
            if (dx * dx + dy * dy < 1e-4f) continue;

            float p0Scale = stroke.PressureEnabled ? (0.55f + s0.Pressure * 0.9f) : 1.0f;
            float p1Scale = stroke.PressureEnabled ? (0.55f + s1.Pressure * 0.9f) : 1.0f;
            var h0 = nibDir * Math.Max(1.2f, stroke.BaseWidthPx * 0.95f * p0Scale);
            var h1 = nibDir * Math.Max(1.2f, stroke.BaseWidthPx * 0.95f * p1Scale);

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

    private static void DrawPencilSegments(
        CanvasDrawingSession ds,
        InkStrokeEntity stroke,
        IReadOnlyList<InkStrokeRenderingSegment> segments,
        bool isBlackPaper)
    {
        var baseColor = Win2DStyleCache.GetAdaptedColor(stroke.ColorHex, isBlackPaper, stroke.Opacity * 0.52f);
        var grainColor = Win2DStyleCache.GetAdaptedColor(stroke.ColorHex, isBlackPaper, stroke.Opacity * 0.78f);

        if (segments.Count == 1)
        {
            var p = segments[0].Position;
            ds.FillCircle((float)p.X, (float)p.Y, Math.Max(0.6f, stroke.BaseWidthPx * 0.48f), baseColor);
            return;
        }

        var style = Win2DStyleCache.RoundStroke;
        int lastIdx = segments.Count - 1;
        int batchStart = 1;
        float anchorW = ComputePencilSegWidth(stroke, segments[1]);
        float sumW = anchorW;

        for (int i = 2; i <= lastIdx; i++)
        {
            float w = ComputePencilSegWidth(stroke, segments[i]);
            if (MathF.Abs(w - anchorW) > 0.14f)
            {
                FlushBezierBatch(ds, segments, batchStart, i - 1, sumW / (i - batchStart), baseColor, style);
                batchStart = i;
                anchorW = w;
                sumW = w;
            }
            else
            {
                sumW += w;
            }
        }
        FlushBezierBatch(ds, segments, batchStart, lastIdx, sumW / (lastIdx - batchStart + 1), baseColor, style);

        uint baseSeed = (uint)(stroke.Id.GetHashCode() ^ 0x5A17);
        float grainCarry = 0f;

        for (int i = 1; i <= lastIdx; i++)
        {
            var s0 = segments[i - 1];
            var s1 = segments[i];
            float tiltBoost = 1f + Math.Clamp((MathF.Abs(s1.TiltX) + MathF.Abs(s1.TiltY)) / 90f, 0f, 0.8f);
            float w = ComputePencilSegWidth(stroke, s1);
            DrawPencilGrainStipple(
                ds,
                baseSeed,
                i,
                (float)s0.Position.X,
                (float)s0.Position.Y,
                (float)s1.Position.X,
                (float)s1.Position.Y,
                w,
                tiltBoost,
                grainColor,
                ref grainCarry,
                useCarry: true);
        }
    }

    private static float ComputePencilSegWidth(InkStrokeEntity stroke, InkStrokeRenderingSegment seg)
    {
        float pFactor = stroke.PressureEnabled ? (0.45f + seg.Pressure * 0.95f) : 1.0f;
        return Math.Max(1.0f, stroke.BaseWidthPx * pFactor);
    }

    private static void DrawHighlighterSegments(
        CanvasDrawingSession ds,
        InkStrokeEntity stroke,
        IReadOnlyList<InkStrokeRenderingSegment> segments,
        Color color,
        bool isBlackPaper,
        bool isRound)
    {
        if (segments.Count == 1)
        {
            var p = segments[0].Position;
            float half = Math.Max(4f, stroke.BaseWidthPx * 0.5f);
            var prevB = ds.Blend;
            ds.Blend = isBlackPaper ? CanvasBlend.SourceOver : CanvasBlend.Min;
            if (isRound)
                ds.FillCircle((float)p.X, (float)p.Y, half, color);
            else
                ds.FillRectangle((float)p.X - half, (float)p.Y - half, half * 2f, half * 2f, color);
            ds.Blend = prevB;
            return;
        }

        using var geom = BuildBezierGeometry(ds, segments);
        var prevBlend = ds.Blend;
        ds.Blend = isBlackPaper ? CanvasBlend.SourceOver : CanvasBlend.Min;
        var style = isRound ? Win2DStyleCache.RoundStroke : Win2DStyleCache.FlatBevelStroke;
        ds.DrawGeometry(geom, color, Math.Max(8f, stroke.BaseWidthPx), style);
        ds.Blend = prevBlend;
    }

    private static CanvasGeometry BuildBezierGeometry(
        CanvasDrawingSession ds,
        IReadOnlyList<InkStrokeRenderingSegment> segments)
    {
        using var pb = new CanvasPathBuilder(ds);
        var p0 = segments[0].Position;
        pb.BeginFigure((float)p0.X, (float)p0.Y);
        for (int i = 1; i < segments.Count; i++)
        {
            var seg = segments[i];
            pb.AddCubicBezier(
                new Vector2((float)seg.BezierControlPoint1.X, (float)seg.BezierControlPoint1.Y),
                new Vector2((float)seg.BezierControlPoint2.X, (float)seg.BezierControlPoint2.Y),
                new Vector2((float)seg.Position.X, (float)seg.Position.Y));
        }
        pb.EndFigure(CanvasFigureLoop.Open);
        return CanvasGeometry.CreatePath(pb);
    }

    private static void FlushBezierBatch(
        CanvasDrawingSession ds,
        IReadOnlyList<InkStrokeRenderingSegment> segments,
        int startIdx,
        int endIdx,
        float width,
        Color color,
        CanvasStrokeStyle style)
    {
        if (endIdx < startIdx) return;

        using var pb = new CanvasPathBuilder(ds);
        var startPt = segments[startIdx - 1].Position;
        pb.BeginFigure((float)startPt.X, (float)startPt.Y);
        for (int i = startIdx; i <= endIdx; i++)
        {
            var seg = segments[i];
            pb.AddCubicBezier(
                new Vector2((float)seg.BezierControlPoint1.X, (float)seg.BezierControlPoint1.Y),
                new Vector2((float)seg.BezierControlPoint2.X, (float)seg.BezierControlPoint2.Y),
                new Vector2((float)seg.Position.X, (float)seg.Position.Y));
        }
        pb.EndFigure(CanvasFigureLoop.Open);
        using var geom = CanvasGeometry.CreatePath(pb);
        ds.DrawGeometry(geom, color, width, style);
    }

    private static Color ResolveColor(InkStrokeEntity stroke, bool isBlackPaper)
    {
        if (stroke.PenKind is PenKind.HighlighterChisel or PenKind.HighlighterRound)
        {
            var raw = RgbaColor.FromHex(stroke.ColorHex);
            float opacity = Math.Clamp(stroke.Opacity, 0.15f, 1.0f);
            byte alpha = isBlackPaper
                ? (byte)Math.Clamp(opacity * 175f, 25, 175)
                : (byte)Math.Clamp(opacity * 200f, 28, 200);
            return Color.FromArgb(alpha, raw.R, raw.G, raw.B);
        }

        if (stroke.PenKind == PenKind.Pencil)
        {
            return Win2DStyleCache.GetAdaptedColor(stroke.ColorHex, isBlackPaper, 1.0f);
        }

        return Win2DStyleCache.GetAdaptedColor(stroke.ColorHex, isBlackPaper, stroke.Opacity);
    }
}
