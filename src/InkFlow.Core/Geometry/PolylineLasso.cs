using InkFlow.Core.Models;
using InkFlow.Core.Scene;

namespace InkFlow.Core.Geometry;

public sealed record SelectionFilter(
    bool IncludeInk = true,
    bool IncludeShapes = true,
    bool IncludeImages = true,
    bool IncludeText = true);

/// <summary>
/// Ray-casting polygon lasso and rectangular multi-entity selector across unified SceneGraph layers.
/// </summary>
public static class PolylineLasso
{
    public static bool IsPointInPolygon(PointF pt, IReadOnlyList<PointF> polygon)
    {
        if (polygon.Count < 3) return false;
        bool inside = false;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            var pi = polygon[i];
            var pj = polygon[j];
            bool intersect = ((pi.Y > pt.Y) != (pj.Y > pt.Y)) &&
                             (pt.X < (pj.X - pi.X) * (pt.Y - pi.Y) / (pj.Y - pi.Y + 1e-6f) + pi.X);
            if (intersect) inside = !inside;
        }
        return inside;
    }

    public static List<EntityBase> SelectWithPolygon(
        SceneGraph scene,
        IReadOnlyList<PointF> polygon,
        SelectionFilter? filter = null)
    {
        if (polygon.Count < 3) return new();
        filter ??= new SelectionFilter();

        float minX = polygon.Min(p => p.X), minY = polygon.Min(p => p.Y);
        float maxX = polygon.Max(p => p.X), maxY = polygon.Max(p => p.Y);
        var queryRect = RectF.FromLTRB(minX, minY, maxX, maxY);

        var candidates = scene.QueryVisibleEntities(queryRect);
        var selected = new List<EntityBase>();

        foreach (var e in candidates)
        {
            if (e.IsLocked || !MatchesFilter(e, filter)) continue;

            if (e is InkStrokeEntity stroke && stroke.Points.Count > 0)
            {
                int insideCount = 0;
                var m = stroke.Transform;
                foreach (var pt in stroke.Points)
                {
                    var wp = System.Numerics.Vector2.Transform(new System.Numerics.Vector2(pt.X, pt.Y), m);
                    if (IsPointInPolygon(new PointF(wp.X, wp.Y), polygon))
                        insideCount++;
                }
                if (insideCount > 0 && insideCount >= Math.Max(1, stroke.Points.Count / 3))
                    selected.Add(e);
            }
            else
            {
                var bounds = e.ComputeWorldBounds();
                if (IsPointInPolygon(bounds.Center, polygon))
                    selected.Add(e);
            }
        }
        return selected;
    }

    public static RectF ComputeCombinedBounds(IEnumerable<EntityBase> entities)
    {
        var rect = RectF.Empty;
        foreach (var e in entities) rect = rect.Union(e.ComputeWorldBounds());
        return rect;
    }

    private static bool MatchesFilter(EntityBase e, SelectionFilter f) => e.Kind switch
    {
        EntityKind.InkStroke => f.IncludeInk,
        EntityKind.Shape => f.IncludeShapes,
        EntityKind.Image => f.IncludeImages,
        EntityKind.Text => f.IncludeText,
        _ => false
    };
}
