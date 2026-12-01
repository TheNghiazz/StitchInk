using System.Numerics;
using InkFlow.Core.History;
using InkFlow.Core.Models;
using InkFlow.Core.Scene;

namespace InkFlow.Core.Tools;

public enum AlignMode
{
    Left,
    Center,
    Right,
    Top,
    Middle,
    Bottom,
    DistributeHorizontally,
    DistributeVertically
}

/// <summary>
/// Professional object alignment & equal-distribution engine + batch style editing for selected entities.
/// </summary>
public static class ArrangeService
{
    public static void Align(SceneGraph scene, UndoRedoStack history, IReadOnlyList<Guid> entityIds, AlignMode mode)
    {
        var items = entityIds
            .Select(id => scene.GetEntity(id))
            .Where(e => e is not null)
            .Cast<EntityBase>()
            .Select(e => (Entity: e, Bounds: e.ComputeWorldBounds()))
            .ToList();

        if (items.Count < 2) return;

        history.BeginTransaction($"Align {mode}");

        switch (mode)
        {
            case AlignMode.Left:
                float minLeft = items.Min(x => x.Bounds.Left);
                foreach (var it in items) TranslateIfNeeded(scene, history, it.Entity.Id, minLeft - it.Bounds.Left, 0);
                break;

            case AlignMode.Right:
                float maxRight = items.Max(x => x.Bounds.Right);
                foreach (var it in items) TranslateIfNeeded(scene, history, it.Entity.Id, maxRight - it.Bounds.Right, 0);
                break;

            case AlignMode.Center:
                float avgCx = (items.Min(x => x.Bounds.Left) + items.Max(x => x.Bounds.Right)) * 0.5f;
                foreach (var it in items) TranslateIfNeeded(scene, history, it.Entity.Id, avgCx - it.Bounds.Center.X, 0);
                break;

            case AlignMode.Top:
                float minTop = items.Min(x => x.Bounds.Top);
                foreach (var it in items) TranslateIfNeeded(scene, history, it.Entity.Id, 0, minTop - it.Bounds.Top);
                break;

            case AlignMode.Bottom:
                float maxBottom = items.Max(x => x.Bounds.Bottom);
                foreach (var it in items) TranslateIfNeeded(scene, history, it.Entity.Id, 0, maxBottom - it.Bounds.Bottom);
                break;

            case AlignMode.Middle:
                float avgCy = (items.Min(x => x.Bounds.Top) + items.Max(x => x.Bounds.Bottom)) * 0.5f;
                foreach (var it in items) TranslateIfNeeded(scene, history, it.Entity.Id, 0, avgCy - it.Bounds.Center.Y);
                break;

            case AlignMode.DistributeHorizontally when items.Count >= 3:
                var sortedX = items.OrderBy(x => x.Bounds.Center.X).ToList();
                float firstX = sortedX[0].Bounds.Center.X;
                float stepX = (sortedX[^1].Bounds.Center.X - firstX) / (sortedX.Count - 1);
                for (int i = 1; i < sortedX.Count - 1; i++)
                {
                    float target = firstX + stepX * i;
                    TranslateIfNeeded(scene, history, sortedX[i].Entity.Id, target - sortedX[i].Bounds.Center.X, 0);
                }
                break;

            case AlignMode.DistributeVertically when items.Count >= 3:
                var sortedY = items.OrderBy(x => x.Bounds.Center.Y).ToList();
                float firstY = sortedY[0].Bounds.Center.Y;
                float stepY = (sortedY[^1].Bounds.Center.Y - firstY) / (sortedY.Count - 1);
                for (int i = 1; i < sortedY.Count - 1; i++)
                {
                    float target = firstY + stepY * i;
                    TranslateIfNeeded(scene, history, sortedY[i].Entity.Id, 0, target - sortedY[i].Bounds.Center.Y);
                }
                break;
        }

        history.CommitTransaction();
    }

    public static void RecolorSelection(SceneGraph scene, UndoRedoStack history, IReadOnlyList<Guid> entityIds, string newColorHex)
    {
        var originals = new List<EntityBase>();
        var updated = new List<EntityBase>();

        foreach (var id in entityIds)
        {
            var e = scene.GetEntity(id);
            if (e is null) continue;
            var clone = e.DeepClone();
            bool changed = false;
            switch (clone)
            {
                case InkStrokeEntity s: s.ColorHex = newColorHex; changed = true; break;
                case ShapeEntity sh: sh.StrokeColorHex = newColorHex; changed = true; break;
                case TextEntity t: t.ColorHex = newColorHex; changed = true; break;
            }
            if (changed)
            {
                originals.Add(e);
                updated.Add(clone);
            }
        }

        if (originals.Count > 0)
        {
            history.Execute(new ReplaceEntitiesCommand(scene, originals, updated, "Recolor Selection"));
        }
    }

    private static void TranslateIfNeeded(SceneGraph scene, UndoRedoStack history, Guid id, float dx, float dy)
    {
        if (MathF.Abs(dx) < 0.05f && MathF.Abs(dy) < 0.05f) return;
        history.Execute(new TransformEntitiesCommand(scene, new[] { id }, Matrix3x2.CreateTranslation(dx, dy)));
    }
}
