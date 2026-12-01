using System.Numerics;
using InkFlow.Core.Geometry;
using InkFlow.Core.Models;
using InkFlow.Core.Scene;
using InkFlow.Core.Tools;
using InkFlow.Rendering.Win2D.Brushes;
using InkFlow.Rendering.Win2D.Paper;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Windows.Foundation;
using Windows.UI;

namespace InkFlow.Rendering.Win2D.Surface;

public sealed record CanvasOverlayState(
    InkStrokeEntity? ActiveWetStroke = null,
    ShapeEntity? HoldToShapePreview = null,
    ShapeEntity? ActiveShapeDrag = null,
    FadingLaserTrail? LaserTrail = null,
    IReadOnlyList<InkStrokeEntity>? EphemeralLaserStrokes = null,
    long NowMs = 0,
    PointF? EraserCursorPosition = null,
    float EraserRadiusPx = 18f,
    IReadOnlyList<PointF>? ActiveLassoPolygon = null,
    RectF? SelectionBounds = null,
    IReadOnlyList<SnapGuideLine>? SnapGuides = null,
    float? SpacerSplitY = null,
    float SpacerDeltaY = 0f,
    RulerState? Ruler = null,
    RectF? ZoomTargetArea = null,
    Func<ImageEntity, CanvasBitmap?>? ImageResolver = null);

/// <summary>
/// Full M1–M3 GPU Renderer: Procedural Paper, 5-nib Ink, 13 Vector Shapes, DirectWrite Text,
/// Pasted Images, Lasso & Selection Adorners, Magnetic Snap Guides, Spacer Gap Highlight,
/// Ruler/Protractor HUD, Zoomed Writing Area Viewport Box, and Ephemeral Laserpoint Strokes.
/// </summary>
public static class SceneWin2DRenderer
{
    public static void RenderPage(
        CanvasDrawingSession ds,
        SceneGraph scene,
        RectF viewport,
        CanvasOverlayState? overlays = null,
        bool clipPaperToViewport = false)
    {
        var (w, h) = scene.Paper.GetLogicalSize();
        ProceduralPaperRenderer.DrawPaper(ds, scene.Paper, w, h, clipPaperToViewport ? viewport : null);

        bool isBlackPaper = scene.Paper.IsBlackPaper;
        var entities = scene.QueryVisibleEntities(viewport);
        DrawEntities(ds, entities, isBlackPaper, overlays?.ImageResolver);

        if (overlays is null) return;

        if (overlays.EphemeralLaserStrokes is { Count: > 0 } laserStrokes)
        {
            for (int i = 0; i < laserStrokes.Count; i++)
                InkBrushRenderer.DrawStroke(ds, laserStrokes[i], isBlackPaper);
        }

        if (overlays.HoldToShapePreview is not null)
            DrawShape(ds, overlays.HoldToShapePreview, isBlackPaper);
        else if (overlays.ActiveShapeDrag is not null)
            DrawShape(ds, overlays.ActiveShapeDrag, isBlackPaper);
        else if (overlays.ActiveWetStroke is not null)
            InkBrushRenderer.DrawStrokeRange(ds, overlays.ActiveWetStroke, 1, overlays.ActiveWetStroke.Points.Count - 1, isBlackPaper, isLiveTip: true, forceVectorFallback: true);

        DrawOverlaysAfterWet(ds, w, h, isBlackPaper, overlays);
    }

    public static void DrawEntities(
        CanvasDrawingSession ds,
        IReadOnlyList<EntityBase> entities,
        bool isBlackPaper,
        Func<ImageEntity, CanvasBitmap?>? imageResolver = null)
    {
        for (int i = 0; i < entities.Count; i++)
        {
            DrawSingleEntity(ds, entities[i], isBlackPaper, imageResolver);
        }
    }

    public static void DrawSingleEntity(
        CanvasDrawingSession ds,
        EntityBase entity,
        bool isBlackPaper,
        Func<ImageEntity, CanvasBitmap?>? imageResolver = null)
    {
        var prevTransform = ds.Transform;
        bool hasTransform = !entity.Transform.IsIdentity;
        if (hasTransform)
        {
            ds.Transform = entity.Transform * prevTransform;
        }

        switch (entity)
        {
            case InkStrokeEntity stroke:
                InkBrushRenderer.DrawStroke(ds, stroke, isBlackPaper);
                break;
            case ShapeEntity shape:
                DrawShape(ds, shape, isBlackPaper);
                break;
            case TextEntity text:
                DrawText(ds, text, isBlackPaper);
                break;
            case ImageEntity image:
                DrawImage(ds, image, imageResolver, isBlackPaper);
                break;
        }

        if (hasTransform)
        {
            ds.Transform = prevTransform;
        }
    }

    private static void DrawImage(
        CanvasDrawingSession ds,
        ImageEntity image,
        Func<ImageEntity, CanvasBitmap?>? imageResolver,
        bool isBlackPaper)
    {
        if (image.LocalRect.IsEmpty) return;
        var dest = new Rect(image.LocalRect.X, image.LocalRect.Y, image.LocalRect.Width, image.LocalRect.Height);
        var bmp = imageResolver?.Invoke(image);
        if (bmp is not null)
        {
            ds.DrawImage(bmp, dest);
            ds.DrawRectangle(dest, isBlackPaper ? Color.FromArgb(80, 255, 255, 255) : Color.FromArgb(40, 15, 23, 42), 1f);
        }
        else
        {
            ds.FillRectangle(dest, isBlackPaper ? Color.FromArgb(40, 148, 163, 184) : Color.FromArgb(30, 100, 116, 139));
            ds.DrawRectangle(dest, Color.FromArgb(140, 100, 116, 139), 1f);
        }
    }

    public static void DrawOverlaysAfterWet(
        CanvasDrawingSession ds,
        float w,
        float h,
        bool isBlackPaper,
        CanvasOverlayState overlays)
    {
        if (overlays.SpacerSplitY is { } splitY)
            DrawSpacerOverlay(ds, w, splitY, overlays.SpacerDeltaY, isBlackPaper);

        if (overlays.ActiveLassoPolygon is { Count: >= 2 } lasso)
            DrawLassoPolygon(ds, lasso, isBlackPaper);

        if (overlays.SnapGuides is { Count: > 0 } guides)
            DrawSnapGuides(ds, guides, w, h);

        if (overlays.SelectionBounds is { IsEmpty: false } sel)
            DrawSelectionAdorner(ds, sel, isBlackPaper);

        if (overlays.ZoomTargetArea is { IsEmpty: false } zoomBox)
            DrawZoomTargetBox(ds, zoomBox, isBlackPaper);

        if (overlays.Ruler is { IsVisible: true } ruler)
            DrawRulerOverlay(ds, ruler, isBlackPaper);

        if (overlays.LaserTrail is not null && overlays.LaserTrail.HasActiveTrail)
            InkBrushRenderer.DrawLaserTrail(ds, overlays.LaserTrail, overlays.NowMs);

        if (overlays.EraserCursorPosition is { } eraserPos)
            InkBrushRenderer.DrawEraserCursor(ds, eraserPos, overlays.EraserRadiusPx, isBlackPaper);
    }

    public static void DrawShape(CanvasDrawingSession ds, ShapeEntity shape, bool isBlackPaper)
    {
        var strokeColor = Win2DStyleCache.GetAdaptedColor(shape.StrokeColorHex, isBlackPaper);
        Color? fillColor = string.IsNullOrEmpty(shape.FillColorHex)
            ? null
            : Win2DStyleCache.GetAdaptedColor(shape.FillColorHex, isBlackPaper);

        var r = shape.LocalRect;
        var norm = new Rect(Math.Min(r.X, r.X + r.Width), Math.Min(r.Y, r.Y + r.Height), Math.Abs(r.Width), Math.Abs(r.Height));

        var style = (shape.IsDashed || shape.ShapeKind == ShapeKind.LineDashed)
            ? Win2DStyleCache.DashRoundStroke
            : Win2DStyleCache.RoundStroke;

        switch (shape.ShapeKind)
        {
            case ShapeKind.Line:
            case ShapeKind.LineDashed:
                ds.DrawLine(r.X, r.Y, r.X + r.Width, r.Y + r.Height, strokeColor, shape.StrokeWidthPx, style);
                break;

            case ShapeKind.Arrow:
            case ShapeKind.ArrowDouble:
                DrawArrow(ds, new Vector2(r.X, r.Y), new Vector2(r.X + r.Width, r.Y + r.Height), strokeColor, shape.StrokeWidthPx, style, shape.ShapeKind == ShapeKind.ArrowDouble);
                break;

            case ShapeKind.Circle:
            case ShapeKind.Ellipse:
                float cx = (float)(norm.X + norm.Width * 0.5), cy = (float)(norm.Y + norm.Height * 0.5);
                float rx = (float)(norm.Width * 0.5), ry = (float)(norm.Height * 0.5);
                if (fillColor.HasValue) ds.FillEllipse(cx, cy, rx, ry, fillColor.Value);
                ds.DrawEllipse(cx, cy, rx, ry, strokeColor, shape.StrokeWidthPx, style);
                break;

            case ShapeKind.Triangle:
                DrawPolygonPath(ds, new[]
                {
                    new Vector2((float)(norm.X + norm.Width * 0.5), (float)norm.Y),
                    new Vector2((float)(norm.X + norm.Width), (float)(norm.Y + norm.Height)),
                    new Vector2((float)norm.X, (float)(norm.Y + norm.Height))
                }, strokeColor, fillColor, shape.StrokeWidthPx, style);
                break;

            case ShapeKind.TriangleRight:
                DrawPolygonPath(ds, new[]
                {
                    new Vector2((float)norm.X, (float)norm.Y),
                    new Vector2((float)(norm.X + norm.Width), (float)(norm.Y + norm.Height)),
                    new Vector2((float)norm.X, (float)(norm.Y + norm.Height))
                }, strokeColor, fillColor, shape.StrokeWidthPx, style);
                break;

            case ShapeKind.Polygon5:
                DrawRegularPolygon(ds, norm, 5, strokeColor, fillColor, shape.StrokeWidthPx, style);
                break;

            case ShapeKind.Polygon6:
                DrawRegularPolygon(ds, norm, 6, strokeColor, fillColor, shape.StrokeWidthPx, style);
                break;

            case ShapeKind.Star:
                DrawStar(ds, norm, 5, strokeColor, fillColor, shape.StrokeWidthPx, style);
                break;

            case ShapeKind.Callout:
                if (fillColor.HasValue) ds.FillRoundedRectangle(norm, 10, 10, fillColor.Value);
                ds.DrawRoundedRectangle(norm, 10, 10, strokeColor, shape.StrokeWidthPx, style);
                break;

            default:
                if (fillColor.HasValue) ds.FillRectangle(norm, fillColor.Value);
                ds.DrawRectangle(norm, strokeColor, shape.StrokeWidthPx, style);
                break;
        }
    }

    private static void DrawArrow(CanvasDrawingSession ds, Vector2 p0, Vector2 p1, Color c, float w, CanvasStrokeStyle style, bool doubleEnded)
    {
        ds.DrawLine(p0, p1, c, w, style);
        var dir = p1 - p0;
        float len = dir.Length();
        if (len < 4f) return;
        dir /= len;
        var perp = new Vector2(-dir.Y, dir.X);
        float head = Math.Clamp(w * 4.5f, 10f, 22f);

        ds.DrawLine(p1, p1 - dir * head + perp * (head * 0.48f), c, w, style);
        ds.DrawLine(p1, p1 - dir * head - perp * (head * 0.48f), c, w, style);

        if (doubleEnded)
        {
            ds.DrawLine(p0, p0 + dir * head + perp * (head * 0.48f), c, w, style);
            ds.DrawLine(p0, p0 + dir * head - perp * (head * 0.48f), c, w, style);
        }
    }

    private static void DrawRegularPolygon(CanvasDrawingSession ds, Rect norm, int sides, Color stroke, Color? fill, float w, CanvasStrokeStyle style)
    {
        var pts = new Vector2[sides];
        float cx = (float)(norm.X + norm.Width * 0.5), cy = (float)(norm.Y + norm.Height * 0.5);
        float rx = (float)(norm.Width * 0.5), ry = (float)(norm.Height * 0.5);
        for (int i = 0; i < sides; i++)
        {
            float a = -MathF.PI * 0.5f + i * (2f * MathF.PI / sides);
            pts[i] = new Vector2(cx + MathF.Cos(a) * rx, cy + MathF.Sin(a) * ry);
        }
        DrawPolygonPath(ds, pts, stroke, fill, w, style);
    }

    private static void DrawStar(CanvasDrawingSession ds, Rect norm, int points, Color stroke, Color? fill, float w, CanvasStrokeStyle style)
    {
        var pts = new Vector2[points * 2];
        float cx = (float)(norm.X + norm.Width * 0.5), cy = (float)(norm.Y + norm.Height * 0.5);
        float rx = (float)(norm.Width * 0.5), ry = (float)(norm.Height * 0.5);
        for (int i = 0; i < points * 2; i++)
        {
            float a = -MathF.PI * 0.5f + i * (MathF.PI / points);
            float scale = (i % 2 == 0) ? 1.0f : 0.44f;
            pts[i] = new Vector2(cx + MathF.Cos(a) * rx * scale, cy + MathF.Sin(a) * ry * scale);
        }
        DrawPolygonPath(ds, pts, stroke, fill, w, style);
    }

    private static void DrawPolygonPath(CanvasDrawingSession ds, Vector2[] pts, Color stroke, Color? fill, float w, CanvasStrokeStyle style)
    {
        using var pb = new CanvasPathBuilder(ds);
        pb.BeginFigure(pts[0]);
        for (int i = 1; i < pts.Length; i++) pb.AddLine(pts[i]);
        pb.EndFigure(CanvasFigureLoop.Closed);
        using var geom = CanvasGeometry.CreatePath(pb);
        if (fill.HasValue) ds.FillGeometry(geom, fill.Value);
        ds.DrawGeometry(geom, stroke, w, style);
    }

    private static void DrawText(CanvasDrawingSession ds, TextEntity text, bool isBlackPaper)
    {
        var color = Win2DStyleCache.GetAdaptedColor(text.ColorHex, isBlackPaper);
        var fmt = Win2DStyleCache.GetTextFormat(text.FontFamily, text.FontSizePx);
        ds.DrawText(text.PlainText, new Rect(text.LocalRect.X, text.LocalRect.Y, text.LocalRect.Width, text.LocalRect.Height), color, fmt);
    }

    private static void DrawLassoPolygon(CanvasDrawingSession ds, IReadOnlyList<PointF> poly, bool isBlackPaper)
    {
        var accent = isBlackPaper ? Color.FromArgb(230, 56, 189, 248) : Color.FromArgb(230, 30, 90, 168);
        var fill = isBlackPaper ? Color.FromArgb(28, 56, 189, 248) : Color.FromArgb(24, 30, 90, 168);

        using var pb = new CanvasPathBuilder(ds);
        pb.BeginFigure(poly[0].X, poly[0].Y);
        for (int i = 1; i < poly.Count; i++) pb.AddLine(poly[i].X, poly[i].Y);
        pb.EndFigure(CanvasFigureLoop.Closed);
        using var geom = CanvasGeometry.CreatePath(pb);
        ds.FillGeometry(geom, fill);
        ds.DrawGeometry(geom, accent, 1.5f, Win2DStyleCache.DashFlatStroke);
    }

    private static void DrawSelectionAdorner(CanvasDrawingSession ds, RectF bounds, bool isBlackPaper)
    {
        var accent = isBlackPaper ? Color.FromArgb(255, 59, 130, 246) : Color.FromArgb(255, 30, 90, 168);
        var pad = bounds.Inflate(8f);
        var rect = new Rect(pad.X, pad.Y, pad.Width, pad.Height);

        ds.DrawRectangle(rect, accent, 1.6f, Win2DStyleCache.DashFlatStroke);

        // 4 Circular Corner Resize Handles (Stitch Screen 4)
        var white = Color.FromArgb(255, 255, 255, 255);
        var corners = new[]
        {
            new PointF(pad.Left, pad.Top),
            new PointF(pad.Right, pad.Top),
            new PointF(pad.Right, pad.Bottom),
            new PointF(pad.Left, pad.Bottom)
        };
        foreach (var c in corners)
        {
            ds.FillCircle(c.X, c.Y, 5.5f, white);
            ds.DrawCircle(c.X, c.Y, 5.5f, accent, 2f);
        }

        // Top-Center Rotation Stem & Handle
        float topCx = pad.Center.X;
        ds.DrawLine(topCx, pad.Top, topCx, pad.Top - 22f, accent, 1.5f);
        ds.FillCircle(topCx, pad.Top - 24f, 6f, white);
        ds.DrawCircle(topCx, pad.Top - 24f, 6f, accent, 2f);
    }

    private static void DrawSnapGuides(CanvasDrawingSession ds, IReadOnlyList<SnapGuideLine> guides, float w, float h)
    {
        var snapColor = Color.FromArgb(215, 217, 119, 6);
        var badgeBg = Color.FromArgb(235, 254, 243, 199);
        var badgeFg = Color.FromArgb(255, 146, 64, 14);
        var fmt = Win2DStyleCache.GetTextFormat("Inter", 10f);

        foreach (var g in guides)
        {
            if (g.IsVertical)
            {
                ds.DrawLine(g.Coordinate, 0, g.Coordinate, h, snapColor, 1.2f);
                ds.FillRoundedRectangle(new Rect(g.Coordinate + 6, 18, 128, 20), 6, 6, badgeBg);
                ds.DrawText(g.BadgeLabel, g.Coordinate + 12, 21, badgeFg, fmt);
            }
            else
            {
                ds.DrawLine(0, g.Coordinate, w, g.Coordinate, snapColor, 1.2f);
                ds.FillRoundedRectangle(new Rect(18, g.Coordinate + 6, 116, 20), 6, 6, badgeBg);
                ds.DrawText(g.BadgeLabel, 24, g.Coordinate + 9, badgeFg, fmt);
            }
        }
    }

    private static void DrawSpacerOverlay(CanvasDrawingSession ds, float w, float splitY, float deltaY, bool isBlackPaper)
    {
        var accent = isBlackPaper ? Color.FromArgb(220, 56, 189, 248) : Color.FromArgb(220, 30, 90, 168);
        var fill = isBlackPaper ? Color.FromArgb(42, 56, 189, 248) : Color.FromArgb(32, 30, 90, 168);
        float top = Math.Min(splitY, splitY + deltaY);
        float height = Math.Abs(deltaY);
        if (height > 1f)
            ds.FillRectangle(0, top, w, height, fill);

        ds.DrawLine(0, splitY, w, splitY, accent, 1.5f, Win2DStyleCache.DashFlatStroke);
        ds.DrawLine(0, splitY + deltaY, w, splitY + deltaY, accent, 2f);
    }

    private static void DrawZoomTargetBox(CanvasDrawingSession ds, RectF box, bool isBlackPaper)
    {
        var accent = isBlackPaper ? Color.FromArgb(240, 59, 130, 246) : Color.FromArgb(240, 30, 90, 168);
        var fill = isBlackPaper ? Color.FromArgb(28, 59, 130, 246) : Color.FromArgb(20, 30, 90, 168);
        var rect = new Rect(box.X, box.Y, box.Width, box.Height);
        ds.FillRectangle(rect, fill);
        ds.DrawRectangle(rect, accent, 1.8f);

        var fmt = Win2DStyleCache.GetTextFormat("Inter", 10f);
        ds.FillRoundedRectangle(new Rect(box.X, Math.Max(4, box.Y - 22), 118, 19), 5, 5, accent);
        ds.DrawText("2.5x Target Area", box.X + 8, Math.Max(6, box.Y - 20), Color.FromArgb(255, 255, 255, 255), fmt);
    }

    private static void DrawRulerOverlay(CanvasDrawingSession ds, RulerState ruler, bool isBlackPaper)
    {
        var prev = ds.Transform;
        var bodyFill = isBlackPaper ? Color.FromArgb(195, 28, 43, 60) : Color.FromArgb(215, 248, 250, 252);
        var border = isBlackPaper ? Color.FromArgb(230, 56, 189, 248) : Color.FromArgb(230, 30, 90, 168);
        var tickColor = isBlackPaper ? Color.FromArgb(200, 226, 232, 240) : Color.FromArgb(200, 15, 23, 42);
        var fmt = Win2DStyleCache.GetTextFormat("JetBrains Mono", 11f);

        if (ruler.Kind == RulerKind.Protractor)
        {
            ds.FillCircle(ruler.Center.X, ruler.Center.Y, ruler.ProtractorRadiusPx, bodyFill);
            ds.DrawCircle(ruler.Center.X, ruler.Center.Y, ruler.ProtractorRadiusPx, border, 2f);
            for (int deg = 0; deg < 360; deg += 15)
            {
                float rad = deg * MathF.PI / 180f;
                float r0 = ruler.ProtractorRadiusPx - (deg % 45 == 0 ? 14f : 7f);
                ds.DrawLine(
                    ruler.Center.X + MathF.Cos(rad) * r0,
                    ruler.Center.Y + MathF.Sin(rad) * r0,
                    ruler.Center.X + MathF.Cos(rad) * ruler.ProtractorRadiusPx,
                    ruler.Center.Y + MathF.Sin(rad) * ruler.ProtractorRadiusPx,
                    tickColor, 1f);
            }
            ds.DrawText($"{ruler.AngleDegrees:0.0}°", ruler.Center.X - 18, ruler.Center.Y - 8, border, fmt);
            return;
        }

        float radAngle = ruler.AngleDegrees * MathF.PI / 180f;
        ds.Transform = Matrix3x2.CreateRotation(radAngle) * Matrix3x2.CreateTranslation(ruler.Center.X, ruler.Center.Y) * prev;

        float hw = ruler.LengthPx * 0.5f;
        float hh = ruler.HalfThicknessPx;
        ds.FillRoundedRectangle(new Rect(-hw, -hh, ruler.LengthPx, hh * 2f), 6, 6, bodyFill);
        ds.DrawRoundedRectangle(new Rect(-hw, -hh, ruler.LengthPx, hh * 2f), 6, 6, border, 1.5f);

        float cmStep = 96f / 2.54f;
        for (float x = -hw + 12f; x <= hw - 12f; x += cmStep * 0.5f)
        {
            bool major = MathF.Abs(((x + hw - 12f) / cmStep) % 1f) < 0.1f;
            float tickH = major ? 12f : 6f;
            ds.DrawLine(x, -hh, x, -hh + tickH, tickColor, 1f);
            ds.DrawLine(x, hh - tickH, x, hh, tickColor, 1f);
        }

        ds.DrawText($"{ruler.AngleDegrees:0.0}°", -16f, -7f, border, fmt);
        ds.Transform = prev;
    }
}
