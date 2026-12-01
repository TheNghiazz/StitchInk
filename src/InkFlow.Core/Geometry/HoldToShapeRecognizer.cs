using InkFlow.Core.Models;

namespace InkFlow.Core.Geometry;

/// <summary>
/// Geometric Hold-to-Shape recognizer converting hand-drawn strokes into crisp vector shapes
/// (Straight Line, Circle, Ellipse, Rectangle, Triangle) when the user pauses at stroke end.
/// </summary>
public static class HoldToShapeRecognizer
{
    public sealed record RecognitionMatch(ShapeKind Kind, RectF Bounds, PointF Start, PointF End, float Confidence);

    public static RecognitionMatch? TryRecognize(
        IReadOnlyList<InkPointData> points,
        bool recognizeShapes = true,
        bool recognizeLines = true)
    {
        if (points.Count < 4 || (!recognizeShapes && !recognizeLines)) return null;

        float minX = float.MaxValue, minY = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue;
        float pathLen = 0f;

        for (int i = 0; i < points.Count; i++)
        {
            var p = points[i];
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
            if (i > 0)
                pathLen += StrokeSplitter.Hypot(p.X - points[i - 1].X, p.Y - points[i - 1].Y);
        }

        if (pathLen < 24f) return null;

        var start = new PointF(points[0].X, points[0].Y);
        var end = new PointF(points[^1].X, points[^1].Y);
        float startEndDist = StrokeSplitter.Hypot(end.X - start.X, end.Y - start.Y);
        var bbox = RectF.FromLTRB(minX, minY, maxX, maxY);
        float diag = StrokeSplitter.Hypot(bbox.Width, bbox.Height);

        // 1. Straight Line Test: path length closely matches chord length & low max perpendicular deviation
        if (recognizeLines && startEndDist > 20f && pathLen / startEndDist <= 1.12f)
        {
            float maxDev = 0f;
            for (int i = 1; i < points.Count - 1; i++)
            {
                float d = MathF.Sqrt(StrokeSplitter.DistancePointToSegmentSq(
                    new PointF(points[i].X, points[i].Y), start, end));
                if (d > maxDev) maxDev = d;
            }
            if (maxDev <= Math.Max(8f, startEndDist * 0.065f))
            {
                // Snap near-horizontal or near-vertical lines within 5 degrees
                var snappedEnd = SnapCardinalAngle(start, end, 5f);
                return new RecognitionMatch(ShapeKind.Line, bbox, start, snappedEnd, 0.96f);
            }
        }

        if (!recognizeShapes) return null;

        // 2. Closed Shape Tests (Circle, Ellipse, Rectangle, Triangle)
        bool isClosed = startEndDist <= Math.Max(34f, diag * 0.28f) && diag >= 28f;
        if (!isClosed) return null;

        float aspect = bbox.Width / Math.Max(1f, bbox.Height);

        // Compute normalized ellipse residual error: ((x-cx)/rx)^2 + ((y-cy)/ry)^2 ≈ 1
        float cx = bbox.Center.X, cy = bbox.Center.Y;
        float rx = Math.Max(1f, bbox.Width * 0.5f);
        float ry = Math.Max(1f, bbox.Height * 0.5f);

        double ellipseErrSum = 0;
        double rectErrSum = 0;
        for (int i = 0; i < points.Count; i++)
        {
            float nx = (points[i].X - cx) / rx;
            float ny = (points[i].Y - cy) / ry;
            double rad = Math.Sqrt(nx * nx + ny * ny);
            ellipseErrSum += Math.Abs(rad - 1.0);

            // Distance to nearest side of normalized [-1,1]^2 square
            double dxEdge = Math.Abs(Math.Abs(nx) - 1.0);
            double dyEdge = Math.Abs(Math.Abs(ny) - 1.0);
            rectErrSum += Math.Min(dxEdge, dyEdge);
        }

        double meanEllipseErr = ellipseErrSum / points.Count;
        double meanRectErr = rectErrSum / points.Count;

        // Simplify polygon with Douglas-Peucker to count strong corners
        var simplified = RamerDouglasPeucker(points, Math.Max(8f, diag * 0.075f));
        int vertexCount = simplified.Count;
        if (vertexCount >= 2 && StrokeSplitter.Hypot(simplified[0].X - simplified[^1].X, simplified[0].Y - simplified[^1].Y) < Math.Max(20f, diag * 0.22f))
        {
            vertexCount--;
        }

        // Circle vs Ellipse
        if (meanEllipseErr < 0.145 && meanEllipseErr < meanRectErr * 0.92)
        {
            if (aspect >= 0.80f && aspect <= 1.25f)
            {
                float side = (bbox.Width + bbox.Height) * 0.5f;
                var sq = new RectF(cx - side * 0.5f, cy - side * 0.5f, side, side);
                return new RecognitionMatch(ShapeKind.Circle, sq, start, end, 0.92f);
            }
            return new RecognitionMatch(ShapeKind.Ellipse, bbox, start, end, 0.89f);
        }

        // Triangle (3 vertices)
        if (vertexCount == 3)
        {
            return new RecognitionMatch(ShapeKind.Triangle, bbox, start, end, 0.88f);
        }

        // Rectangle (4 vertices or tight fit to bounding rectangle edges)
        if (vertexCount == 4 || meanRectErr < 0.13)
        {
            return new RecognitionMatch(ShapeKind.Rectangle, bbox, start, end, 0.90f);
        }

        return null;
    }

    public static ShapeEntity CreateShapeEntity(RecognitionMatch match, InkStrokeEntity source)
    {
        var rect = match.Kind == ShapeKind.Line
            ? new RectF(match.Start.X, match.Start.Y, match.End.X - match.Start.X, match.End.Y - match.Start.Y)
            : match.Bounds;

        return new ShapeEntity
        {
            LayerId = source.LayerId,
            ZIndex = source.ZIndex,
            ShapeKind = match.Kind,
            LocalRect = rect,
            StrokeColorHex = source.ColorHex,
            StrokeWidthPx = source.BaseWidthPx,
            IsDashed = false
        };
    }

    private static PointF SnapCardinalAngle(PointF a, PointF b, float maxDeg)
    {
        float dx = b.X - a.X, dy = b.Y - a.Y;
        float angle = MathF.Atan2(dy, dx) * 180f / MathF.PI;
        float absA = MathF.Abs(angle);
        if (absA <= maxDeg || MathF.Abs(absA - 180f) <= maxDeg)
            return new PointF(b.X, a.Y);
        if (MathF.Abs(absA - 90f) <= maxDeg)
            return new PointF(a.X, b.Y);
        return b;
    }

    private static List<PointF> RamerDouglasPeucker(IReadOnlyList<InkPointData> pts, float epsilon)
    {
        var raw = new List<PointF>(pts.Count);
        for (int i = 0; i < pts.Count; i++) raw.Add(new PointF(pts[i].X, pts[i].Y));
        return RdpRecursive(raw, 0, raw.Count - 1, epsilon);
    }

    private static List<PointF> RdpRecursive(List<PointF> pts, int start, int end, float eps)
    {
        float maxDistSq = 0f;
        int index = start;
        for (int i = start + 1; i < end; i++)
        {
            float dSq = StrokeSplitter.DistancePointToSegmentSq(pts[i], pts[start], pts[end]);
            if (dSq > maxDistSq)
            {
                maxDistSq = dSq;
                index = i;
            }
        }

        if (maxDistSq > eps * eps)
        {
            var left = RdpRecursive(pts, start, index, eps);
            var right = RdpRecursive(pts, index, end, eps);
            left.RemoveAt(left.Count - 1);
            left.AddRange(right);
            return left;
        }
        return new List<PointF> { pts[start], pts[end] };
    }
}
