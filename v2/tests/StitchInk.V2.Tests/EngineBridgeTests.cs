using System.IO;
using System.Text;
using InkFlow.Core.Models;
using InkFlow.Storage.Export;
using StitchInk.V2.App;
using StitchInk.V2.App.Controls;
using StitchInk.V2.App.Native;
using Xunit;

namespace StitchInk.V2.Tests;

public sealed class EngineBridgeTests
{
    [Theory]
    [InlineData(PenKind.Fountain, 0u)]
    [InlineData(PenKind.Ballpoint, 1u)]
    [InlineData(PenKind.Pencil, 2u)]
    [InlineData(PenKind.Calligraphy, 3u)]
    [InlineData(PenKind.HighlighterChisel, 4u)]
    [InlineData(PenKind.HighlighterRound, 5u)]
    public void PenKind_RoundTrips_ThroughRustEnum(PenKind kind, uint expectedRust)
    {
        Assert.Equal(expectedRust, InkEngineDtos.ToRustPenKind(kind));
        Assert.Equal(kind, InkEngineDtos.FromRustPenKind(expectedRust));
    }

    [Theory]
    [InlineData(ShapeKind.Line, 0u)]
    [InlineData(ShapeKind.LineDashed, 1u)]
    [InlineData(ShapeKind.LineDashDot, 2u)]
    [InlineData(ShapeKind.Arrow, 3u)]
    [InlineData(ShapeKind.ArrowDouble, 4u)]
    [InlineData(ShapeKind.LineCircleEnd, 5u)]
    [InlineData(ShapeKind.Circle, 6u)]
    [InlineData(ShapeKind.Ellipse, 7u)]
    [InlineData(ShapeKind.Capsule, 8u)]
    [InlineData(ShapeKind.Rectangle, 9u)]
    [InlineData(ShapeKind.TriangleRightPointing, 10u)]
    [InlineData(ShapeKind.Triangle, 11u)]
    [InlineData(ShapeKind.TriangleRight, 12u)]
    [InlineData(ShapeKind.Diamond, 13u)]
    [InlineData(ShapeKind.Polygon5, 14u)]
    [InlineData(ShapeKind.Polygon6, 15u)]
    [InlineData(ShapeKind.Polygon7, 16u)]
    [InlineData(ShapeKind.Polygon8, 17u)]
    [InlineData(ShapeKind.Polygon9, 18u)]
    [InlineData(ShapeKind.Star, 19u)]
    public void ShapeKind_All20Kinds_RoundTrip_ThroughRustEnum(ShapeKind kind, uint expectedRust)
    {
        Assert.Equal(expectedRust, InkEngineDtos.ToRustShapeKind(kind));
        Assert.Equal(kind, InkEngineDtos.FromRustShapeKind(expectedRust));
    }

    [Fact]
    public void PagePayload_RoundTrip_PreservesStrokesShapesTextAndPdfBackgroundEntity()
    {
        var page = new PageModel();
        var layer = new LayerNode { Name = "Ink", Order = 0 };
        page.Layers.Add(layer);

        page.Entities.Add(new PdfPageEntity
        {
            LayerId = layer.Id,
            ZIndex = 0,
            PdfAssetSha256 = "deadbeef1234",
            PdfPageIndex = 2,
            LocalRect = new RectF(0, 0, 794, 1123)
        });
        page.Entities.Add(new InkStrokeEntity
        {
            LayerId = layer.Id,
            PenKind = PenKind.Calligraphy,
            ColorHex = "#0B5CAD",
            BaseWidthPx = 4.5f,
            Opacity = 0.85f,
            PressureEnabled = true,
            Points =
            [
                new InkPointData(10.25f, 20.5f, 0.72f, 12f, -8f, 1000),
                new InkPointData(42.75f, 55.0f, 0.91f, 14f, -6f, 1012)
            ]
        });
        page.Entities.Add(new ShapeEntity
        {
            LayerId = layer.Id,
            ShapeKind = ShapeKind.Star,
            LocalRect = new RectF(100, 100, 80, 80),
            StrokeColorHex = "#DC2626",
            FillColorHex = "#DC2626",
            StrokeWidthPx = 3f,
            StartX = 100,
            StartY = 100,
            EndX = 180,
            EndY = 180
        });
        page.Entities.Add(new TextEntity
        {
            LayerId = layer.Id,
            LocalRect = new RectF(60, 80, 120, 30),
            PlainText = "Dinh luat Charles",
            FontSizePx = 20f,
            ColorHex = "#111827"
        });

        string json = InkEngineDtos.PageToRustPayloadJson(page);
        InkEngineDtos.ApplyRustPayloadJsonToPage(page, json);

        Assert.Equal(4, page.Entities.Count);
        var pdf = Assert.Single(page.Entities.OfType<PdfPageEntity>());
        Assert.Equal("deadbeef1234", pdf.PdfAssetSha256);
        Assert.Equal(2, pdf.PdfPageIndex);

        var restoredStroke = Assert.Single(page.Entities.OfType<InkStrokeEntity>());
        Assert.Equal(PenKind.Calligraphy, restoredStroke.PenKind);
        Assert.Equal("#0B5CAD", restoredStroke.ColorHex);
        Assert.Equal(2, restoredStroke.Points.Count);

        var restoredShape = Assert.Single(page.Entities.OfType<ShapeEntity>());
        Assert.Equal(ShapeKind.Star, restoredShape.ShapeKind);
        Assert.Equal("#DC2626", restoredShape.FillColorHex);

        var restoredText = Assert.Single(page.Entities.OfType<TextEntity>());
        Assert.Equal("Dinh luat Charles", restoredText.PlainText);
    }

    [Fact]
    public async Task VectorPdfExporter_EmbedsJpegBackgroundAndVectorAnnotations()
    {
        var page = new PageModel { Paper = new PaperConfig(Pattern: PaperPattern.Blank, CustomWidthPx: 794, CustomHeightPx: 1123) };
        var layer = new LayerNode { Name = "PDF", Order = 0 };
        page.Layers.Add(layer);
        page.Entities.Add(new InkStrokeEntity
        {
            LayerId = layer.Id,
            ColorHex = "#2563EB",
            BaseWidthPx = 3f,
            Points = [new InkPointData(40, 40), new InkPointData(200, 120)]
        });
        page.Entities.Add(new ShapeEntity
        {
            LayerId = layer.Id,
            ShapeKind = ShapeKind.Circle,
            LocalRect = new RectF(100, 200, 80, 80),
            StrokeColorHex = "#DC2626",
            FillColorHex = "#DC2626"
        });

        string tempPdf = Path.Combine(Path.GetTempPath(), $"stitchink_v2_test_{Guid.NewGuid():N}.pdf");
        try
        {
            byte[] fakeJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0xFF, 0xD9];
            await VectorPdfExporter.ExportVectorPdfAsync(
                [page],
                tempPdf,
                "PDF Test",
                new ExportOptions(),
                (_, _) => Task.FromResult<(byte[], int, int)?>((fakeJpeg, 1588, 2246)));

            Assert.True(File.Exists(tempPdf));
            string raw = Encoding.ASCII.GetString(await File.ReadAllBytesAsync(tempPdf));
            Assert.Contains("/Filter /DCTDecode", raw);
            Assert.Contains("/Bg0 Do", raw);
            Assert.Contains("%%EOF", raw);
        }
        finally
        {
            if (File.Exists(tempPdf)) File.Delete(tempPdf);
        }
    }

    [Fact]
    public void ArgbHexConversion_IsLossless()
    {
        uint argb = InkEngineDtos.HexToArgb("#EF4444");
        Assert.Equal(0xFFEF4444u, argb);
        Assert.Equal("#EF4444", InkEngineDtos.ArgbToHex(argb));
    }

    [Fact]
    public void InkCanvasHost_IsInteracting_IsFalseBeforeEngineInit()
    {
        Exception? threadEx = null;
        bool engineReady = true;
        bool interacting = true;

        var sta = new Thread(() =>
        {
            try
            {
                using var host = new InkCanvasHost();
                engineReady = host.IsEngineReady;
                interacting = host.IsInteracting;
            }
            catch (Exception ex)
            {
                threadEx = ex;
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();

        Assert.Null(threadEx);
        Assert.False(engineReady);
        Assert.False(interacting);
    }

    [Fact]
    public void IdleDeferralPolicy_ThumbnailRefresh_RespectsVisibilityAndInteractionState()
    {
        Assert.Equal(1400, IdleDeferralPolicy.ThumbnailIdleMs);
        Assert.False(IdleDeferralPolicy.ShouldStartThumbnailTimerOnSchedule(pagesPaneVisible: false));
        Assert.True(IdleDeferralPolicy.ShouldStartThumbnailTimerOnSchedule(pagesPaneVisible: true));

        Assert.Equal(
            ThumbnailRefreshAction.DeferHidden,
            IdleDeferralPolicy.EvaluateThumbnailRefresh(
                pagesPaneVisible: false,
                isInteracting: false,
                pendingPageIndex: 0,
                pageCount: 2,
                isEngineReady: true));

        Assert.Equal(
            ThumbnailRefreshAction.DeferInteracting,
            IdleDeferralPolicy.EvaluateThumbnailRefresh(
                pagesPaneVisible: true,
                isInteracting: true,
                pendingPageIndex: 0,
                pageCount: 2,
                isEngineReady: true));

        Assert.Equal(
            ThumbnailRefreshAction.Execute,
            IdleDeferralPolicy.EvaluateThumbnailRefresh(
                pagesPaneVisible: true,
                isInteracting: false,
                pendingPageIndex: 1,
                pageCount: 2,
                isEngineReady: true));

        Assert.Equal(
            ThumbnailRefreshAction.ClearPending,
            IdleDeferralPolicy.EvaluateThumbnailRefresh(
                pagesPaneVisible: true,
                isInteracting: false,
                pendingPageIndex: -1,
                pageCount: 2,
                isEngineReady: true));

        Assert.Equal(
            ThumbnailRefreshAction.ClearPending,
            IdleDeferralPolicy.EvaluateThumbnailRefresh(
                pagesPaneVisible: true,
                isInteracting: false,
                pendingPageIndex: 0,
                pageCount: 2,
                isEngineReady: false));
    }

    [Fact]
    public void IdleDeferralPolicy_AutoSave_DefersWhenInteractingAndClampsNormalInterval()
    {
        Assert.Equal(2, IdleDeferralPolicy.AutoSaveDeferSeconds);
        Assert.Equal(AutoSaveTickAction.DeferInteracting, IdleDeferralPolicy.EvaluateAutoSaveTick(isInteracting: true));
        Assert.Equal(AutoSaveTickAction.SaveNow, IdleDeferralPolicy.EvaluateAutoSaveTick(isInteracting: false));
        Assert.Equal(TimeSpan.FromSeconds(5), IdleDeferralPolicy.GetNormalAutoSaveInterval(1));
        Assert.Equal(TimeSpan.FromSeconds(10), IdleDeferralPolicy.GetNormalAutoSaveInterval(10));
        Assert.Equal(TimeSpan.FromSeconds(300), IdleDeferralPolicy.GetNormalAutoSaveInterval(999));
    }
}
