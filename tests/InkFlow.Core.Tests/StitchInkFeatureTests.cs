using InkFlow.Core.Geometry;
using InkFlow.Core.Models;
using Xunit;

namespace InkFlow.Core.Tests;

public sealed class StitchInkFeatureTests
{
    [Fact]
    public void HoldToShapeRecognizer_RespectsInkToShapeVsInkToShapeAndLineModes()
    {
        var linePoints = new List<InkPointData>();
        for (int i = 0; i <= 20; i++)
            linePoints.Add(new InkPointData(40 + i * 10, 120, 0.6f, 0, 0, i * 10));

        // Ink to shape only -> should NOT convert straight lines
        var shapeOnlyResult = HoldToShapeRecognizer.TryRecognize(linePoints, recognizeShapes: true, recognizeLines: false);
        Assert.Null(shapeOnlyResult);

        // Ink to shape and line -> SHOULD snap straight lines
        var shapeAndLineResult = HoldToShapeRecognizer.TryRecognize(linePoints, recognizeShapes: true, recognizeLines: true);
        Assert.NotNull(shapeAndLineResult);
        Assert.Equal(ShapeKind.Line, shapeAndLineResult!.Kind);
    }

    [Fact]
    public void HoldToShapeRecognizer_RecognizesCircleWhenShapesEnabled()
    {
        var circlePoints = new List<InkPointData>();
        const int steps = 36;
        for (int i = 0; i <= steps; i++)
        {
            float angle = (float)(2 * Math.PI * i / steps);
            float x = 200f + 60f * MathF.Cos(angle);
            float y = 200f + 60f * MathF.Sin(angle);
            circlePoints.Add(new InkPointData(x, y, 0.6f, 0, 0, i * 10));
        }

        var match = HoldToShapeRecognizer.TryRecognize(circlePoints, recognizeShapes: true, recognizeLines: false);
        Assert.NotNull(match);
        Assert.True(match!.Kind is ShapeKind.Circle or ShapeKind.Ellipse);
    }
}
