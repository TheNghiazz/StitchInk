using InkFlow.Core.Geometry;
using InkFlow.Core.History;
using InkFlow.Core.Models;
using InkFlow.Core.Scene;
using InkFlow.Core.Tools;
using Xunit;

namespace InkFlow.Core.Tests;

public sealed class M1ToolTests
{
    [Fact]
    public void StrokeSplitter_SplitsLongStrokeIntoTwoCleanSubStrokes_AndUndoRestoresOriginal()
    {
        var scene = new SceneGraph();
        scene.LoadFromPage(PageModel.CreateDefault());
        var history = new UndoRedoStack();

        var stroke = new InkStrokeEntity { ColorHex = "#1E3A5F", BaseWidthPx = 3f };
        for (int x = 0; x <= 200; x += 10)
            stroke.Points.Add(new InkPointData(x, 100, 0.3f + (x / 200f) * 0.6f, 0, 0, x));
        scene.AddEntity(stroke);

        var split = StrokeSplitter.SplitStroke(stroke, new PointF(100, 80), new PointF(100, 120), 12f);
        Assert.True(split.WasModified);
        Assert.Equal(2, split.ResultingStrokes.Count);

        // Left fragment ends near x=88, right fragment starts near x=112
        Assert.True(split.ResultingStrokes[0].Points[^1].X < 92f);
        Assert.True(split.ResultingStrokes[1].Points[0].X > 108f);
        // Interpolated pressure preserved smoothly at cut boundaries
        Assert.InRange(split.ResultingStrokes[0].Points[^1].Pressure, 0.45f, 0.70f);

        // Atomic ReplaceEntitiesCommand Undo/Redo
        history.Execute(new ReplaceEntitiesCommand(scene, new[] { stroke }, split.ResultingStrokes));
        Assert.Equal(2, scene.EntityCount);
        Assert.True(history.Undo());
        Assert.Equal(1, scene.EntityCount);
        Assert.NotNull(scene.GetEntity(stroke.Id));
    }

    [Fact]
    public void HoldToShapeRecognizer_RecognizesLineCircleRectangleAndTriangle()
    {
        // 1. Nearly horizontal line -> snapped flat
        var linePts = Enumerable.Range(0, 20)
            .Select(i => new InkPointData(50 + i * 10f, 100f + (i % 2 == 0 ? 1.5f : -1.5f)))
            .ToList();
        var lineMatch = HoldToShapeRecognizer.TryRecognize(linePts);
        Assert.NotNull(lineMatch);
        Assert.Equal(ShapeKind.Line, lineMatch!.Kind);

        // 2. Hand-drawn circle
        var circlePts = Enumerable.Range(0, 48)
            .Select(i =>
            {
                float a = i * (2f * MathF.PI / 47f);
                return new InkPointData(200f + MathF.Cos(a) * 60f, 200f + MathF.Sin(a) * 60f);
            }).ToList();
        var circleMatch = HoldToShapeRecognizer.TryRecognize(circlePts);
        Assert.NotNull(circleMatch);
        Assert.Equal(ShapeKind.Circle, circleMatch!.Kind);

        // 3. Hand-drawn rectangle (closed 4-sided path)
        var rectPts = new List<InkPointData>();
        for (int i = 0; i <= 10; i++) rectPts.Add(new InkPointData(100 + i * 16f, 100));
        for (int i = 1; i <= 10; i++) rectPts.Add(new InkPointData(260, 100 + i * 10f));
        for (int i = 1; i <= 10; i++) rectPts.Add(new InkPointData(260 - i * 16f, 200));
        for (int i = 1; i <= 10; i++) rectPts.Add(new InkPointData(100, 200 - i * 10f));
        var rectMatch = HoldToShapeRecognizer.TryRecognize(rectPts);
        Assert.NotNull(rectMatch);
        Assert.Equal(ShapeKind.Rectangle, rectMatch!.Kind);

        // 4. Hand-drawn triangle (closed 3-sided path)
        var triPts = new List<InkPointData>();
        for (int i = 0; i <= 10; i++) triPts.Add(new InkPointData(200 + i * 8f, 100 + i * 14f));
        for (int i = 1; i <= 10; i++) triPts.Add(new InkPointData(280 - i * 16f, 240));
        for (int i = 1; i <= 10; i++) triPts.Add(new InkPointData(120 + i * 8f, 240 - i * 14f));
        var triMatch = HoldToShapeRecognizer.TryRecognize(triPts);
        Assert.NotNull(triMatch);
        Assert.Equal(ShapeKind.Triangle, triMatch!.Kind);
    }

    [Fact]
    public void PalmRejectionGuard_EnforcesAllThreeProtectionLayers()
    {
        var guard = new PalmRejectionGuard { TouchInkingEnabled = false };

        // Layer 1: Touch blocked when TouchInkingEnabled = false
        Assert.False(guard.ShouldAcceptForInking(PointerSourceKind.Touch, 10, 10, 1000));
        Assert.True(guard.ShouldAcceptForInking(PointerSourceKind.Pen, 2, 2, 1000));

        // Enable touch inking -> Layer 2 Temporal cooldown (350ms after pen activity at t=1000)
        guard.TouchInkingEnabled = true;
        Assert.False(guard.ShouldAcceptForInking(PointerSourceKind.Touch, 10, 10, 1200));
        Assert.True(guard.ShouldAcceptForInking(PointerSourceKind.Touch, 10, 10, 1400));

        // Layer 1b: Pen hover blocks touch
        guard.RecordPenHover(true, 2000);
        Assert.False(guard.ShouldAcceptForInking(PointerSourceKind.Touch, 10, 10, 2050));
        guard.RecordPenHover(false, 2050);

        // Layer 3: Large palm contact area (>24px) blocked even after cooldown
        Assert.False(guard.ShouldAcceptForInking(PointerSourceKind.Touch, 48, 36, 3000));
        Assert.True(guard.ShouldAcceptForInking(PointerSourceKind.Touch, 12, 12, 3000));
    }

    [Fact]
    public void FadingLaserTrail_ExpiresOldPointsAutomatically()
    {
        var trail = new FadingLaserTrail { LifetimeMs = 1000 };
        trail.AddPoint(10, 10, 100);
        trail.AddPoint(20, 20, 600);
        Assert.Equal(2, trail.GetActivePoints(900).Count);
        Assert.Single(trail.GetActivePoints(1200));
        Assert.Empty(trail.GetActivePoints(2000));
    }
}
