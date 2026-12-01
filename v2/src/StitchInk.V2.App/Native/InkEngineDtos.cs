using System.Text.Json;
using System.Text.Json.Serialization;
using InkFlow.Core.Models;

namespace StitchInk.V2.App.Native;

public sealed record RustInkPointDto(
    [property: JsonPropertyName("x")] float X,
    [property: JsonPropertyName("y")] float Y,
    [property: JsonPropertyName("pressure")] float Pressure,
    [property: JsonPropertyName("tiltX")] float TiltX,
    [property: JsonPropertyName("tiltY")] float TiltY,
    [property: JsonPropertyName("timestampMs")] long TimestampMs);

public sealed record RustInkStrokeDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("penKind")] uint PenKind,
    [property: JsonPropertyName("colorArgb")] uint ColorArgb,
    [property: JsonPropertyName("baseWidthPx")] float BaseWidthPx,
    [property: JsonPropertyName("opacity")] float Opacity,
    [property: JsonPropertyName("pressureEnabled")] bool PressureEnabled,
    [property: JsonPropertyName("points")] List<RustInkPointDto> Points);

public sealed record RustEngineShapeDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("kind")] uint Kind,
    [property: JsonPropertyName("filled")] bool Filled,
    [property: JsonPropertyName("x0")] float X0,
    [property: JsonPropertyName("y0")] float Y0,
    [property: JsonPropertyName("x1")] float X1,
    [property: JsonPropertyName("y1")] float Y1,
    [property: JsonPropertyName("colorArgb")] uint ColorArgb,
    [property: JsonPropertyName("strokeWidthPx")] float StrokeWidthPx,
    [property: JsonPropertyName("opacity")] float Opacity);

public sealed record RustEngineTextDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("x")] float X,
    [property: JsonPropertyName("y")] float Y,
    [property: JsonPropertyName("fontSizePx")] float FontSizePx,
    [property: JsonPropertyName("colorArgb")] uint ColorArgb,
    [property: JsonPropertyName("text")] string Text);

public sealed record RustPagePayloadDto(
    [property: JsonPropertyName("strokes")] List<RustInkStrokeDto>? Strokes,
    [property: JsonPropertyName("shapes")] List<RustEngineShapeDto>? Shapes,
    [property: JsonPropertyName("texts")] List<RustEngineTextDto>? Texts);

public static class InkEngineDtos
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public static uint ToRustPenKind(PenKind kind) => kind switch
    {
        PenKind.Fountain => 0u,
        PenKind.Ballpoint => 1u,
        PenKind.Pencil => 2u,
        PenKind.Calligraphy => 3u,
        PenKind.HighlighterChisel => 4u,
        PenKind.HighlighterRound => 5u,
        _ => 0u
    };

    public static PenKind FromRustPenKind(uint kind) => kind switch
    {
        0u => PenKind.Fountain,
        1u => PenKind.Ballpoint,
        2u => PenKind.Pencil,
        3u => PenKind.Calligraphy,
        4u => PenKind.HighlighterChisel,
        5u => PenKind.HighlighterRound,
        _ => PenKind.Fountain
    };

    public static uint ToRustShapeKind(ShapeKind kind) => kind switch
    {
        ShapeKind.Line => 0u,
        ShapeKind.LineDashed => 1u,
        ShapeKind.LineDashDot => 2u,
        ShapeKind.Arrow => 3u,
        ShapeKind.ArrowDouble => 4u,
        ShapeKind.LineCircleEnd => 5u,
        ShapeKind.Circle => 6u,
        ShapeKind.Ellipse => 7u,
        ShapeKind.Capsule => 8u,
        ShapeKind.Rectangle => 9u,
        ShapeKind.TriangleRightPointing => 10u,
        ShapeKind.Triangle => 11u,
        ShapeKind.TriangleRight => 12u,
        ShapeKind.Diamond => 13u,
        ShapeKind.Polygon5 => 14u,
        ShapeKind.Polygon6 => 15u,
        ShapeKind.Polygon7 => 16u,
        ShapeKind.Polygon8 => 17u,
        ShapeKind.Polygon9 => 18u,
        ShapeKind.Star => 19u,
        _ => 9u
    };

    public static ShapeKind FromRustShapeKind(uint kind) => kind switch
    {
        0u => ShapeKind.Line,
        1u => ShapeKind.LineDashed,
        2u => ShapeKind.LineDashDot,
        3u => ShapeKind.Arrow,
        4u => ShapeKind.ArrowDouble,
        5u => ShapeKind.LineCircleEnd,
        6u => ShapeKind.Circle,
        7u => ShapeKind.Ellipse,
        8u => ShapeKind.Capsule,
        9u => ShapeKind.Rectangle,
        10u => ShapeKind.TriangleRightPointing,
        11u => ShapeKind.Triangle,
        12u => ShapeKind.TriangleRight,
        13u => ShapeKind.Diamond,
        14u => ShapeKind.Polygon5,
        15u => ShapeKind.Polygon6,
        16u => ShapeKind.Polygon7,
        17u => ShapeKind.Polygon8,
        18u => ShapeKind.Polygon9,
        19u => ShapeKind.Star,
        _ => ShapeKind.Rectangle
    };

    public static uint HexToArgb(string hex, byte alpha = 255)
    {
        var c = RgbaColor.FromHex(hex);
        return ((uint)alpha << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
    }

    public static string ArgbToHex(uint argb)
    {
        byte r = (byte)((argb >> 16) & 0xFF);
        byte g = (byte)((argb >> 8) & 0xFF);
        byte b = (byte)(argb & 0xFF);
        return $"#{r:X2}{g:X2}{b:X2}";
    }

    public static uint ToRustPaperPattern(PaperPattern pattern) => pattern switch
    {
        PaperPattern.Blank => 0u,
        PaperPattern.Ruled => 1u,
        PaperPattern.NarrowRuled => 2u,
        PaperPattern.MathGrid => 3u,
        PaperPattern.DotMatrix => 4u,
        _ => 3u
    };

    internal static PaperConfigC ToNativePaper(PaperConfig paper)
    {
        var (pw, ph) = paper.GetLogicalSize();
        return new PaperConfigC
        {
            Pattern = ToRustPaperPattern(paper.Pattern),
            BgArgb = HexToArgb(paper.BackgroundHex),
            LineSpacingPx = Math.Clamp(paper.LineSpacingMm, 3f, 25f) * (96f / 25.4f),
            LineOpacity = paper.LineOpacity,
            PageWidthPx = pw,
            PageHeightPx = ph,
            IsDarkPaper = (byte)(paper.IsBlackPaper ? 1 : 0)
        };
    }

    public static string PageToRustPayloadJson(PageModel page)
    {
        var strokes = new List<RustInkStrokeDto>();
        var shapes = new List<RustEngineShapeDto>();
        var texts = new List<RustEngineTextDto>();

        foreach (var entity in page.Entities)
        {
            switch (entity)
            {
                case InkStrokeEntity stroke when stroke.Points.Count > 0:
                {
                    var pts = new List<RustInkPointDto>(stroke.Points.Count);
                    foreach (var p in stroke.Points)
                        pts.Add(new RustInkPointDto(p.X, p.Y, p.Pressure, p.TiltX, p.TiltY, p.TimestampMs));

                    strokes.Add(new RustInkStrokeDto(
                        stroke.Id.ToString("N"),
                        ToRustPenKind(stroke.PenKind),
                        HexToArgb(stroke.ColorHex),
                        stroke.BaseWidthPx,
                        stroke.Opacity,
                        stroke.PressureEnabled,
                        pts));
                    break;
                }

                case ShapeEntity shape:
                {
                    float x0 = shape.StartX ?? shape.LocalRect.Left;
                    float y0 = shape.StartY ?? shape.LocalRect.Top;
                    float x1 = shape.EndX ?? shape.LocalRect.Right;
                    float y1 = shape.EndY ?? shape.LocalRect.Bottom;
                    shapes.Add(new RustEngineShapeDto(
                        shape.Id.ToString("N"),
                        ToRustShapeKind(shape.ShapeKind),
                        !string.IsNullOrEmpty(shape.FillColorHex),
                        x0, y0, x1, y1,
                        HexToArgb(shape.StrokeColorHex),
                        shape.StrokeWidthPx,
                        shape.Opacity));
                    break;
                }

                case TextEntity text when !string.IsNullOrWhiteSpace(text.PlainText):
                {
                    texts.Add(new RustEngineTextDto(
                        text.Id.ToString("N"),
                        text.LocalRect.X,
                        text.LocalRect.Y,
                        text.FontSizePx,
                        HexToArgb(text.ColorHex),
                        text.PlainText));
                    break;
                }
            }
        }

        return JsonSerializer.Serialize(new RustPagePayloadDto(strokes, shapes, texts), JsonOptions);
    }

    public static void ApplyRustPayloadJsonToPage(PageModel page, string rustJson)
    {
        var payload = JsonSerializer.Deserialize<RustPagePayloadDto>(rustJson, JsonOptions)
            ?? new RustPagePayloadDto([], [], []);

        Guid defaultLayerId = page.Layers.Count > 0 ? page.Layers[0].Id : Guid.NewGuid();
        if (page.Layers.Count == 0)
        {
            page.Layers.Add(new LayerNode { Id = defaultLayerId, Name = "Ink Layer", Order = 0 });
        }

        // Preserve PdfPageEntity and ImageEntity while replacing strokes, shapes, and texts cleanly
        page.Entities.RemoveAll(e => e is InkStrokeEntity or ShapeEntity or TextEntity);

        int z = 1;
        foreach (var dto in payload.Strokes ?? [])
        {
            if (dto.Points.Count == 0) continue;
            Guid id = Guid.TryParse(dto.Id, out var parsed) ? parsed : Guid.NewGuid();
            var pts = new List<InkPointData>(dto.Points.Count);
            foreach (var p in dto.Points)
                pts.Add(new InkPointData(p.X, p.Y, p.Pressure, p.TiltX, p.TiltY, p.TimestampMs));

            page.Entities.Add(new InkStrokeEntity
            {
                Id = id,
                LayerId = defaultLayerId,
                ZIndex = z++,
                PenKind = FromRustPenKind(dto.PenKind),
                ColorHex = ArgbToHex(dto.ColorArgb),
                BaseWidthPx = dto.BaseWidthPx,
                Opacity = dto.Opacity,
                PressureEnabled = dto.PressureEnabled,
                Points = pts
            });
        }

        foreach (var dto in payload.Shapes ?? [])
        {
            Guid id = Guid.TryParse(dto.Id, out var parsed) ? parsed : Guid.NewGuid();
            string colorHex = ArgbToHex(dto.ColorArgb);
            var kind = FromRustShapeKind(dto.Kind);
            var rect = RectF.FromLTRB(
                Math.Min(dto.X0, dto.X1),
                Math.Min(dto.Y0, dto.Y1),
                Math.Max(dto.X0, dto.X1),
                Math.Max(dto.Y0, dto.Y1));

            page.Entities.Add(new ShapeEntity
            {
                Id = id,
                LayerId = defaultLayerId,
                ZIndex = z++,
                ShapeKind = kind,
                LocalRect = rect,
                StrokeColorHex = colorHex,
                FillColorHex = dto.Filled ? colorHex : null,
                StrokeWidthPx = dto.StrokeWidthPx,
                Opacity = dto.Opacity,
                IsDashed = kind is ShapeKind.LineDashed or ShapeKind.LineDashDot,
                StartX = dto.X0,
                StartY = dto.Y0,
                EndX = dto.X1,
                EndY = dto.Y1
            });
        }

        foreach (var dto in payload.Texts ?? [])
        {
            if (string.IsNullOrWhiteSpace(dto.Text)) continue;
            Guid id = Guid.TryParse(dto.Id, out var parsed) ? parsed : Guid.NewGuid();
            float estW = Math.Max(64f, dto.Text.Length * dto.FontSizePx * 0.62f);
            float estH = Math.Max(26f, dto.FontSizePx * 1.4f);
            page.Entities.Add(new TextEntity
            {
                Id = id,
                LayerId = defaultLayerId,
                ZIndex = z++,
                LocalRect = new RectF(dto.X, dto.Y, estW, estH),
                PlainText = dto.Text,
                FontSizePx = dto.FontSizePx,
                ColorHex = ArgbToHex(dto.ColorArgb)
            });
        }
    }

    // Legacy compatibility wrappers for existing unit tests
    public static string PageStrokesToRustJson(PageModel page) => PageToRustPayloadJson(page);
    public static void ApplyRustJsonToPage(PageModel page, string rustJson) => ApplyRustPayloadJsonToPage(page, rustJson);

    public static RustPagePayloadDto DeserializePayload(string rustJson) =>
        JsonSerializer.Deserialize<RustPagePayloadDto>(rustJson, JsonOptions)
        ?? new RustPagePayloadDto([], [], []);

    public static string SerializePayload(RustPagePayloadDto dto) =>
        JsonSerializer.Serialize(dto, JsonOptions);
}
