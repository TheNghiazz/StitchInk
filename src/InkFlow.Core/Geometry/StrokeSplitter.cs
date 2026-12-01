using InkFlow.Core.Models;

namespace InkFlow.Core.Geometry;

/// <summary>
/// Precision vector segment eraser that splits ink strokes cleanly along swept eraser capsules,
/// preserving exact interpolated pressure/tilt at cut endpoints without distorting unaffected segments.
/// </summary>
public static class StrokeSplitter
{
    public sealed record SplitResult(bool WasModified, List<InkStrokeEntity> ResultingStrokes);

    /// <summary>
    /// Tests if any segment of <paramref name="stroke"/> intersects the swept eraser capsule (e0 -> e1, radius).
    /// </summary>
    public static bool IntersectsCapsule(InkStrokeEntity stroke, PointF e0, PointF e1, float radius)
    {
        var pts = stroke.Points;
        if (pts.Count == 0) return false;
        float effRadius = radius + stroke.BaseWidthPx * 0.4f;
        float rSq = effRadius * effRadius;

        if (pts.Count == 1)
            return DistancePointToSegmentSq(new PointF(pts[0].X, pts[0].Y), e0, e1) <= rSq;

        for (int i = 1; i < pts.Count; i++)
        {
            var a = new PointF(pts[i - 1].X, pts[i - 1].Y);
            var b = new PointF(pts[i].X, pts[i].Y);
            if (DistanceSegmentToSegmentSq(a, b, e0, e1) <= rSq)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Precision Segment Eraser: removes portions inside the swept eraser circle and outputs
    /// 0, 1, or N clean sub-strokes with exact boundary-interpolated cut points.
    /// </summary>
    public static SplitResult SplitStroke(InkStrokeEntity stroke, PointF e0, PointF e1, float radius)
    {
        var pts = stroke.Points;
        if (pts.Count == 0) return new SplitResult(false, new List<InkStrokeEntity> { stroke });

        if (!IntersectsCapsule(stroke, e0, e1, radius))
            return new SplitResult(false, new List<InkStrokeEntity> { stroke });

        float effR = Math.Max(2f, radius + stroke.BaseWidthPx * 0.25f);
        float effRSq = effR * effR;

        // Densify long segments slightly so exact circle exit/entry interpolation is smooth
        var dense = SubdivideForCut(pts, Math.Max(2.5f, effR * 0.35f));

        var fragments = new List<List<InkPointData>>();
        List<InkPointData>? current = null;

        for (int i = 0; i < dense.Count; i++)
        {
            var p = dense[i];
            bool inside = DistancePointToSegmentSq(new PointF(p.X, p.Y), e0, e1) <= effRSq;

            if (!inside)
            {
                if (current is null)
                {
                    current = new List<InkPointData>();
                    // If previous point was inside, interpolate exact exit point on the boundary
                    if (i > 0)
                    {
                        var exitPt = BinarySearchBoundary(dense[i - 1], p, e0, e1, effRSq, prevInside: true);
                        current.Add(exitPt);
                    }
                }
                current.Add(p);
            }
            else if (current is not null)
            {
                // Interpolate exact entry point on the boundary before closing fragment
                var entryPt = BinarySearchBoundary(dense[i - 1], p, e0, e1, effRSq, prevInside: false);
                current.Add(entryPt);
                if (current.Count >= 2 && ComputePolylineLength(current) >= 2.0f)
                {
                    fragments.Add(current);
                }
                current = null;
            }
        }

        if (current is not null && current.Count >= 2 && ComputePolylineLength(current) >= 2.0f)
        {
            fragments.Add(current);
        }

        var resultStrokes = new List<InkStrokeEntity>(fragments.Count);
        foreach (var frag in fragments)
        {
            resultStrokes.Add(new InkStrokeEntity
            {
                LayerId = stroke.LayerId,
                ZIndex = stroke.ZIndex,
                Transform = stroke.Transform,
                PenKind = stroke.PenKind,
                ColorHex = stroke.ColorHex,
                BaseWidthPx = stroke.BaseWidthPx,
                Opacity = stroke.Opacity,
                PressureEnabled = stroke.PressureEnabled,
                Points = frag
            });
        }

        return new SplitResult(true, resultStrokes);
    }

    private static List<InkPointData> SubdivideForCut(List<InkPointData> pts, float maxStep)
    {
        var output = new List<InkPointData>(pts.Count * 2) { pts[0] };
        for (int i = 1; i < pts.Count; i++)
        {
            var a = pts[i - 1];
            var b = pts[i];
            float dist = Hypot(b.X - a.X, b.Y - a.Y);
            if (dist > maxStep)
            {
                int steps = Math.Clamp((int)MathF.Ceiling(dist / maxStep), 2, 32);
                for (int s = 1; s < steps; s++)
                {
                    float t = s / (float)steps;
                    output.Add(LerpPoint(a, b, t));
                }
            }
            output.Add(b);
        }
        return output;
    }

    private static InkPointData BinarySearchBoundary(
        InkPointData a, InkPointData b, PointF e0, PointF e1, float rSq, bool prevInside)
    {
        float lo = 0f, hi = 1f;
        for (int iter = 0; iter < 6; iter++)
        {
            float mid = (lo + hi) * 0.5f;
            var m = LerpPoint(a, b, mid);
            bool inside = DistancePointToSegmentSq(new PointF(m.X, m.Y), e0, e1) <= rSq;
            if (inside == prevInside) lo = mid;
            else hi = mid;
        }
        return LerpPoint(a, b, (lo + hi) * 0.5f);
    }

    private static InkPointData LerpPoint(InkPointData a, InkPointData b, float t) => new(
        a.X + (b.X - a.X) * t,
        a.Y + (b.Y - a.Y) * t,
        a.Pressure + (b.Pressure - a.Pressure) * t,
        a.TiltX + (b.TiltX - a.TiltX) * t,
        a.TiltY + (b.TiltY - a.TiltY) * t,
        a.TimestampMs + (long)((b.TimestampMs - a.TimestampMs) * t));

    private static float ComputePolylineLength(List<InkPointData> pts)
    {
        float len = 0f;
        for (int i = 1; i < pts.Count; i++)
            len += Hypot(pts[i].X - pts[i - 1].X, pts[i].Y - pts[i - 1].Y);
        return len;
    }

    internal static float Hypot(float dx, float dy) => MathF.Sqrt(dx * dx + dy * dy);

    public static float DistancePointToSegmentSq(PointF p, PointF a, PointF b)
    {
        float dx = b.X - a.X;
        float dy = b.Y - a.Y;
        float lenSq = dx * dx + dy * dy;
        if (lenSq < 1e-6f)
        {
            float px = p.X - a.X, py = p.Y - a.Y;
            return px * px + py * py;
        }
        float t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lenSq, 0f, 1f);
        float cx = a.X + t * dx - p.X;
        float cy = a.Y + t * dy - p.Y;
        return cx * cx + cy * cy;
    }

    private static float DistanceSegmentToSegmentSq(PointF a1, PointF a2, PointF b1, PointF b2)
    {
        if (SegmentsIntersect(a1, a2, b1, b2)) return 0f;
        float d1 = DistancePointToSegmentSq(a1, b1, b2);
        float d2 = DistancePointToSegmentSq(a2, b1, b2);
        float d3 = DistancePointToSegmentSq(b1, a1, a2);
        float d4 = DistancePointToSegmentSq(b2, a1, a2);
        return Math.Min(Math.Min(d1, d2), Math.Min(d3, d4));
    }

    private static bool SegmentsIntersect(PointF a1, PointF a2, PointF b1, PointF b2)
    {
        static float Cross(PointF o, PointF u, PointF v) => (u.X - o.X) * (v.Y - o.Y) - (u.Y - o.Y) * (v.X - o.X);
        float c1 = Cross(a1, a2, b1);
        float c2 = Cross(a1, a2, b2);
        float c3 = Cross(b1, b2, a1);
        float c4 = Cross(b1, b2, a2);
        return ((c1 > 0 && c2 < 0) || (c1 < 0 && c2 > 0)) &&
               ((c3 > 0 && c4 < 0) || (c3 < 0 && c4 > 0));
    }
}
