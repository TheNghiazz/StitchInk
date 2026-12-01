using System.Numerics;
using InkFlow.Core.Color;
using InkFlow.Core.Geometry;
using InkFlow.Core.History;
using InkFlow.Core.Models;
using InkFlow.Core.Scene;
using Xunit;

namespace InkFlow.Core.Tests;

public sealed class CoreArchitectureTests
{
    [Fact]
    public void RTree_InsertsQueriesAndRemovesCorrectly_AtScale()
    {
        var tree = new RTreeSpatialIndex();
        var ids = new List<Guid>();
        for (int i = 0; i < 1000; i++)
        {
            var id = Guid.NewGuid();
            ids.Add(id);
            tree.Insert(id, new RectF(i * 10f, (i % 20) * 15f, 8f, 8f));
        }

        Assert.Equal(1000, tree.Count);
        var hits = tree.Query(new RectF(0, 0, 100, 100));
        Assert.NotEmpty(hits);
        Assert.Contains(ids[0], hits);

        Assert.True(tree.Remove(ids[0]));
        Assert.Equal(999, tree.Count);
        Assert.DoesNotContain(ids[0], tree.Query(new RectF(0, 0, 100, 100)));
    }

    [Fact]
    public void UndoRedoStack_AtomicTransactionAndInvariantRoundTrip()
    {
        var scene = new SceneGraph();
        scene.LoadFromPage(PageModel.CreateDefault());
        var stack = new UndoRedoStack();

        stack.BeginTransaction("Multi-Stroke Draw");
        for (int i = 0; i < 5; i++)
        {
            var stroke = new InkStrokeEntity();
            stroke.Points.Add(new InkPointData(i * 10, 10));
            stroke.Points.Add(new InkPointData(i * 10 + 20, 40));
            stack.Execute(new AddEntityCommand(scene, stroke));
        }
        stack.CommitTransaction();

        Assert.Equal(5, scene.EntityCount);
        Assert.Equal(1, stack.UndoCount);

        // Single Undo removes all 5 strokes atomically
        Assert.True(stack.Undo());
        Assert.Equal(0, scene.EntityCount);

        // Redo restores all 5 strokes
        Assert.True(stack.Redo());
        Assert.Equal(5, scene.EntityCount);

        // Transform & Undo restores exact bounds
        var first = scene.QueryVisibleEntities(new RectF(-100, -100, 500, 500))[0];
        var origBounds = first.ComputeWorldBounds();
        stack.Execute(new TransformEntitiesCommand(scene, new[] { first.Id }, Matrix3x2.CreateTranslation(50, 25)));
        Assert.NotEqual(origBounds, first.ComputeWorldBounds());

        Assert.True(stack.Undo());
        Assert.Equal(origBounds.X, first.ComputeWorldBounds().X, 2);
        Assert.Equal(origBounds.Y, first.ComputeWorldBounds().Y, 2);
    }

    [Fact]
    public void OklchSmartDarkMode_MeetsWcagContrast_AndPreservesChromaticInk()
    {
        var blackPaper = RgbaColor.FromHex("#16181D");
        var darkInk = RgbaColor.FromHex("#0B1C30");
        var cobaltBlue = RgbaColor.FromHex("#1E5AA8");
        var crimsonRed = RgbaColor.FromHex("#BA1A1A");

        var adaptedDark = OklchColorSpace.AdaptInkForPaper(darkInk, true);
        var adaptedBlue = OklchColorSpace.AdaptInkForPaper(cobaltBlue, true);
        var adaptedRed = OklchColorSpace.AdaptInkForPaper(crimsonRed, true);

        Assert.True(OklchColorSpace.ContrastRatio(adaptedDark, blackPaper) >= 12.0);
        Assert.True(OklchColorSpace.ContrastRatio(adaptedBlue, blackPaper) >= 4.5);
        Assert.True(OklchColorSpace.ContrastRatio(adaptedRed, blackPaper) >= 4.5);

        // Hue stays in blue vs red families
        Assert.True(adaptedBlue.B > adaptedBlue.R);
        Assert.True(adaptedRed.R > adaptedRed.B);
    }

    [Fact]
    public void OneEuroFilter_SmoothsJitterWithoutDiverging()
    {
        var filter = new OneEuroFilter2D();
        var p0 = filter.Filter(new PointF(100, 100), 0.000);
        var p1 = filter.Filter(new PointF(104, 102), 0.008);
        var p2 = filter.Filter(new PointF(101, 101), 0.016);

        Assert.Equal(100f, p0.X, 3);
        Assert.InRange(p1.X, 100f, 104f);
        Assert.InRange(p2.X, 100f, 104f);
    }

    [Fact]
    public void SceneGraph_BatchTransformAndNonCloningExport_MaintainSpatialIndex()
    {
        var scene = new SceneGraph();
        scene.LoadFromPage(PageModel.CreateDefault());

        var s1 = new InkStrokeEntity();
        s1.Points.Add(new InkPointData(10, 10));
        s1.Points.Add(new InkPointData(30, 30));
        var s2 = new InkStrokeEntity();
        s2.Points.Add(new InkPointData(40, 40));
        s2.Points.Add(new InkPointData(60, 60));

        int addedEvents = 0;
        int contentChangedEvents = 0;
        scene.EntityAdded += _ => addedEvents++;
        scene.SceneContentChanged += () => contentChangedEvents++;

        scene.AddEntity(s1);
        scene.AddEntity(s2);
        Assert.Equal(2, addedEvents);
        Assert.True(scene.TryGetLayerOrder(s1.LayerId, out int layerOrder));
        Assert.True(layerOrder >= 0);

        // Silent batch transform should not emit SceneContentChanged
        int beforeSilent = contentChangedEvents;
        scene.ApplyTransformBatch(new[] { s1.Id, s2.Id }, Matrix3x2.CreateTranslation(200, 300), silent: true);
        Assert.Equal(beforeSilent, contentChangedEvents);
        Assert.Empty(scene.QueryVisibleEntities(new RectF(0, 0, 100, 100)));
        Assert.Equal(2, scene.QueryVisibleEntities(new RectF(190, 290, 100, 100)).Count);

        // Non-silent batch transform emits a single SceneContentChanged for all items
        scene.ApplyTransformBatch(new[] { s1.Id, s2.Id }, Matrix3x2.CreateTranslation(10, 10));
        Assert.Equal(beforeSilent + 1, contentChangedEvents);

        var exported = scene.ExportToPage(Guid.NewGuid(), "P1", cloneEntities: false);
        Assert.Equal(2, exported.Entities.Count);
    }
}
