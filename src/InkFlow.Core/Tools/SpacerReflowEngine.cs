using System.Numerics;
using InkFlow.Core.History;
using InkFlow.Core.Models;
using InkFlow.Core.Scene;

namespace InkFlow.Core.Tools;

public enum SpacerScope
{
    OnePage,
    WholeDocument
}

/// <summary>
/// Continuous Vertical Spacer engine: inserts or removes vertical space below splitY.
/// In WholeDocument mode, entities overflowing past the bottom margin automatically reflow to the next page.
/// </summary>
public static class SpacerReflowEngine
{
    public sealed record ReflowOutcome(int MovedOnCurrentPage, int OverflowedToNextPage, bool CreatedNewPage);

    public static ReflowOutcome ApplySpacer(
        SceneGraph activeScene,
        UndoRedoStack history,
        float splitY,
        float deltaY,
        SpacerScope scope,
        IList<PageModel>? documentPages = null,
        int currentPageIndex = 0)
    {
        if (MathF.Abs(deltaY) < 1f) return new ReflowOutcome(0, 0, false);

        var (pageW, pageH) = activeScene.Paper.GetLogicalSize();
        var all = activeScene.QueryVisibleEntities(new RectF(-200, -200, pageW + 400, pageH + 400));

        var belowSplit = all
            .Where(e => !e.IsLocked && e.Kind != EntityKind.PdfPage && e.ComputeWorldBounds().Center.Y >= splitY)
            .ToList();

        if (belowSplit.Count == 0) return new ReflowOutcome(0, 0, false);

        var stayOnPage = new List<Guid>();
        var overflowEntities = new List<EntityBase>();

        foreach (var e in belowSplit)
        {
            var b = e.ComputeWorldBounds();
            float projectedCenterY = b.Center.Y + deltaY;
            if (scope == SpacerScope.WholeDocument && documentPages is not null && projectedCenterY > pageH - 24f)
            {
                overflowEntities.Add(e);
            }
            else
            {
                stayOnPage.Add(e.Id);
            }
        }

        bool createdPage = false;
        history.BeginTransaction($"Spacer ({scope})");

        if (stayOnPage.Count > 0)
        {
            history.Execute(new TransformEntitiesCommand(activeScene, stayOnPage, Matrix3x2.CreateTranslation(0, deltaY)));
        }

        if (overflowEntities.Count > 0 && documentPages is not null)
        {
            int nextIndex = currentPageIndex + 1;
            if (nextIndex >= documentPages.Count)
            {
                var nextPage = PageModel.CreateDefault($"P. {documentPages.Count + 1:D2} • Reflow", activeScene.Paper);
                documentPages.Add(nextPage);
                createdPage = true;
            }

            var targetPage = documentPages[nextIndex];
            float topMargin = 64f;
            float minOverflowTop = overflowEntities.Min(e => e.ComputeWorldBounds().Top);

            foreach (var entity in overflowEntities)
            {
                history.Execute(new RemoveEntityCommand(activeScene, entity.Id));
                var movedClone = entity.DeepClone();
                float shiftY = topMargin - minOverflowTop;
                movedClone.Transform = movedClone.Transform * Matrix3x2.CreateTranslation(0, shiftY);
                if (targetPage.Layers.Count > 0) movedClone.LayerId = targetPage.Layers[^1].Id;
                targetPage.Entities.Add(movedClone);
            }
        }

        history.CommitTransaction();
        return new ReflowOutcome(stayOnPage.Count, overflowEntities.Count, createdPage);
    }
}
