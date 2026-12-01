using InkFlow.Core.Geometry;
using InkFlow.Core.History;
using InkFlow.Core.Models;
using InkFlow.Core.Scene;
using InkFlow.Core.Tools;
using Xunit;

namespace InkFlow.Core.Tests;

public sealed class M2ToM5Tests
{
    [Fact]
    public void PolylineLasso_SelectsEntitiesInsidePolygon_AndRespectsFilter()
    {
        var scene = new SceneGraph();
        scene.LoadFromPage(PageModel.CreateDefault());

        var insideStroke = new InkStrokeEntity();
        insideStroke.Points.Add(new InkPointData(120, 120));
        insideStroke.Points.Add(new InkPointData(160, 160));
        scene.AddEntity(insideStroke);

        var outsideStroke = new InkStrokeEntity();
        outsideStroke.Points.Add(new InkPointData(500, 500));
        outsideStroke.Points.Add(new InkPointData(550, 550));
        scene.AddEntity(outsideStroke);

        var insideShape = new ShapeEntity { LocalRect = new RectF(130, 130, 40, 40) };
        scene.AddEntity(insideShape);

        var lasso = new[] { new PointF(100, 100), new PointF(220, 100), new PointF(220, 220), new PointF(100, 220) };
        var allHits = PolylineLasso.SelectWithPolygon(scene, lasso);
        Assert.Equal(2, allHits.Count);
        Assert.DoesNotContain(allHits, e => e.Id == outsideStroke.Id);

        var shapesOnly = PolylineLasso.SelectWithPolygon(scene, lasso, new SelectionFilter(IncludeInk: false, IncludeShapes: true));
        Assert.Single(shapesOnly);
        Assert.Equal(insideShape.Id, shapesOnly[0].Id);
    }

    [Fact]
    public void SnapEngine_SnapsToMargin56px_AndEmitsGuideBadge()
    {
        var moving = new RectF(50, 200, 140, 60);
        // Moving right by +3px brings Left to 53px -> within 8px threshold of 56px margin!
        var snap = SnapEngine.ComputeSnap(moving, 3f, 0f, 794f, 1123f, Array.Empty<RectF>(), marginX: 56f);

        Assert.Equal(6f, snap.SnappedDx, 2);
        Assert.Contains(snap.Guides, g => g.IsVertical && MathF.Abs(g.Coordinate - 56f) < 0.1f && g.BadgeLabel.Contains("56px"));
    }

    [Fact]
    public void ArrangeService_AlignsAndDistributesAndRecolors_WithAtomicUndo()
    {
        var scene = new SceneGraph();
        scene.LoadFromPage(PageModel.CreateDefault());
        var history = new UndoRedoStack();

        var s1 = new ShapeEntity { LocalRect = new RectF(50, 100, 40, 40), StrokeColorHex = "#000000" };
        var s2 = new ShapeEntity { LocalRect = new RectF(180, 120, 40, 40), StrokeColorHex = "#000000" };
        var s3 = new ShapeEntity { LocalRect = new RectF(250, 140, 40, 40), StrokeColorHex = "#000000" };
        scene.AddEntity(s1); scene.AddEntity(s2); scene.AddEntity(s3);

        var ids = new[] { s1.Id, s2.Id, s3.Id };
        ArrangeService.Align(scene, history, ids, AlignMode.Left);
        Assert.Equal(s1.ComputeWorldBounds().Left, s2.ComputeWorldBounds().Left, 1);
        Assert.Equal(s1.ComputeWorldBounds().Left, s3.ComputeWorldBounds().Left, 1);

        Assert.True(history.Undo());
        Assert.NotEqual(s1.ComputeWorldBounds().Left, s3.ComputeWorldBounds().Left);

        ArrangeService.RecolorSelection(scene, history, ids, "#1E5AA8");
        Assert.Equal("#1E5AA8", ((ShapeEntity)scene.GetEntity(s1.Id)!).StrokeColorHex);
    }

    [Fact]
    public void SpacerReflowEngine_PushesItemsAndOverflowsToNewNextPage()
    {
        var page1 = PageModel.CreateDefault("P. 01");
        var pages = new List<PageModel> { page1 };
        var scene = new SceneGraph();
        scene.LoadFromPage(page1);
        var history = new UndoRedoStack();

        var topItem = new ShapeEntity { LocalRect = new RectF(100, 100, 60, 40) };
        var origTop = topItem.ComputeWorldBounds().Top;
        var midItem = new ShapeEntity { LocalRect = new RectF(100, 500, 60, 40) };
        var bottomItem = new ShapeEntity { LocalRect = new RectF(100, 1040, 60, 40) };
        scene.AddEntity(topItem); scene.AddEntity(midItem); scene.AddEntity(bottomItem);

        // Push everything below y=400 down by 120px -> midItem stays shifted, bottomItem overflows to Page 2!
        var outcome = SpacerReflowEngine.ApplySpacer(scene, history, 400f, 120f, SpacerScope.WholeDocument, pages, 0);

        Assert.Equal(1, outcome.MovedOnCurrentPage);
        Assert.Equal(1, outcome.OverflowedToNextPage);
        Assert.True(outcome.CreatedNewPage);
        Assert.Equal(2, pages.Count);
        Assert.Single(pages[1].Entities);
        Assert.Equal(origTop, topItem.ComputeWorldBounds().Top, 2); // Untouched above split
    }

    [Fact]
    public void RulerState_SnapsAngleAndProjectsStylusPointOntoEdge()
    {
        var ruler = new RulerState { IsVisible = true, Kind = RulerKind.StraightRuler, Center = new PointF(300, 300), HalfThicknessPx = 25f };
        ruler.SetAngleWithMagneticSnap(44.1f);
        Assert.Equal(45f, ruler.AngleDegrees);

        ruler.SetAngleWithMagneticSnap(0f);
        var (projected, snapped) = ruler.SnapStylusPoint(new PointF(320, 270)); // 5px above top edge y=275
        Assert.True(snapped);
        Assert.Equal(320f, projected.X, 1);
        Assert.Equal(275f, projected.Y, 1);
    }
}
