using System.Numerics;
using System.Text.Json.Serialization;

namespace InkFlow.Core.Models;

public enum PenKind
{
    Fountain,
    Ballpoint,
    Pencil,
    Calligraphy,
    HighlighterChisel,
    Laser,
    HighlighterRound
}

public enum EraserKind
{
    PrecisionSegment,
    WholeStroke
}

public enum PaperPattern
{
    Blank,
    Ruled,
    NarrowRuled,
    MathGrid,
    DotMatrix,
    Isometric,
    StaffMusic,
    Cornell,
    Planner
}

public enum PaperStandard
{
    A4,
    A5,
    Letter,
    Infinite,
    A3,
    A2
}

public enum EntityKind
{
    InkStroke,
    Shape,
    Image,
    Text,
    PdfPage
}

public enum ShapeKind
{
    Line,
    LineDashed,
    Arrow,
    ArrowDouble,
    Rectangle,
    Circle,
    Ellipse,
    Triangle,
    TriangleRight,
    Polygon5,
    Polygon6,
    Star,
    Callout,
    LineDashDot,
    LineCircleEnd,
    Capsule,
    TriangleRightPointing,
    Diamond,
    Polygon7,
    Polygon8,
    Polygon9
}

public sealed record PenProfile(
    string Name,
    PenKind Kind,
    string ColorHex,
    float WidthMm,
    bool PressureEnabled = true,
    bool HoldToShapeEnabled = true,
    float Opacity = 1.0f);

public sealed record PaperConfig(
    PaperPattern Pattern = PaperPattern.MathGrid,
    PaperStandard Standard = PaperStandard.A4,
    bool IsLandscape = false,
    string BackgroundHex = "#FDFCFA",
    float LineSpacingMm = 7.0f,
    float LineOpacity = 0.35f,
    bool IsBlackPaper = false,
    string? CustomBackgroundAssetHash = null,
    float? CustomWidthPx = null,
    float? CustomHeightPx = null)
{
    /// <summary>Returns canonical page size in logical pixels (96 DPI).</summary>
    public (float Width, float Height) GetLogicalSize()
    {
        if (CustomWidthPx is float cw && CustomHeightPx is float ch && cw > 100f && ch > 100f)
        {
            return (cw, ch);
        }

        var (w, h) = Standard switch
        {
            PaperStandard.A2 => (1588f, 2246f),
            PaperStandard.A3 => (1123f, 1588f),
            PaperStandard.A4 => (794f, 1123f),
            PaperStandard.A5 => (559f, 794f),
            PaperStandard.Letter => (816f, 1056f),
            PaperStandard.Infinite => (2400f, 3200f),
            _ => (794f, 1123f)
        };
        return IsLandscape ? (h, w) : (w, h);
    }
}

public sealed class LayerNode
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; set; } = "Ink Layer";
    public string BadgeColorHex { get; set; } = "#1E5AA8";
    public bool IsVisible { get; set; } = true;
    public bool IsLocked { get; set; }
    public int Order { get; set; }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(InkStrokeEntity), "ink")]
[JsonDerivedType(typeof(ShapeEntity), "shape")]
[JsonDerivedType(typeof(ImageEntity), "image")]
[JsonDerivedType(typeof(TextEntity), "text")]
[JsonDerivedType(typeof(PdfPageEntity), "pdf")]
public abstract class EntityBase
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid LayerId { get; set; }
    public int ZIndex { get; set; }
    public bool IsLocked { get; set; }
    public float M11 { get; set; } = 1f;
    public float M12 { get; set; }
    public float M21 { get; set; }
    public float M22 { get; set; } = 1f;
    public float M31 { get; set; }
    public float M32 { get; set; }

    [JsonIgnore]
    public Matrix3x2 Transform
    {
        get => new(M11, M12, M21, M22, M31, M32);
        set
        {
            M11 = value.M11; M12 = value.M12;
            M21 = value.M21; M22 = value.M22;
            M31 = value.M31; M32 = value.M32;
        }
    }

    public abstract EntityKind Kind { get; }
    public abstract RectF ComputeWorldBounds();
    public abstract EntityBase DeepClone();
}

public sealed class InkStrokeEntity : EntityBase
{
    public PenKind PenKind { get; set; } = PenKind.Fountain;
    public string ColorHex { get; set; } = "#1E3A5F";
    public float BaseWidthPx { get; set; } = 2.6f;
    public float Opacity { get; set; } = 1.0f;
    public bool PressureEnabled { get; set; } = true;
    public List<InkPointData> Points { get; set; } = new();

    public override EntityKind Kind => EntityKind.InkStroke;

    public override RectF ComputeWorldBounds()
    {
        if (Points.Count == 0) return RectF.Empty;
        var m = Transform;
        float minX = float.MaxValue, minY = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue;
        foreach (var pt in Points)
        {
            var v = Vector2.Transform(new Vector2(pt.X, pt.Y), m);
            if (v.X < minX) minX = v.X;
            if (v.Y < minY) minY = v.Y;
            if (v.X > maxX) maxX = v.X;
            if (v.Y > maxY) maxY = v.Y;
        }
        var pad = Math.Max(1f, BaseWidthPx);
        return RectF.FromLTRB(minX - pad, minY - pad, maxX + pad, maxY + pad);
    }

    public override EntityBase DeepClone() => new InkStrokeEntity
    {
        Id = Id,
        LayerId = LayerId,
        ZIndex = ZIndex,
        IsLocked = IsLocked,
        Transform = Transform,
        PenKind = PenKind,
        ColorHex = ColorHex,
        BaseWidthPx = BaseWidthPx,
        Opacity = Opacity,
        PressureEnabled = PressureEnabled,
        Points = new List<InkPointData>(Points)
    };
}

public sealed class ShapeEntity : EntityBase
{
    public ShapeKind ShapeKind { get; set; } = ShapeKind.Rectangle;
    public RectF LocalRect { get; set; }
    public string StrokeColorHex { get; set; } = "#1E5AA8";
    public string? FillColorHex { get; set; }
    public float StrokeWidthPx { get; set; } = 2f;
    public float Opacity { get; set; } = 1.0f;
    public bool IsDashed { get; set; }
    public float? StartX { get; set; }
    public float? StartY { get; set; }
    public float? EndX { get; set; }
    public float? EndY { get; set; }

    public override EntityKind Kind => EntityKind.Shape;

    public override RectF ComputeWorldBounds()
    {
        if (LocalRect.IsEmpty) return RectF.Empty;
        var m = Transform;
        var corners = new[]
        {
            Vector2.Transform(new Vector2(LocalRect.Left, LocalRect.Top), m),
            Vector2.Transform(new Vector2(LocalRect.Right, LocalRect.Top), m),
            Vector2.Transform(new Vector2(LocalRect.Right, LocalRect.Bottom), m),
            Vector2.Transform(new Vector2(LocalRect.Left, LocalRect.Bottom), m)
        };
        float minX = corners.Min(c => c.X), minY = corners.Min(c => c.Y);
        float maxX = corners.Max(c => c.X), maxY = corners.Max(c => c.Y);
        var pad = Math.Max(1f, StrokeWidthPx);
        return RectF.FromLTRB(minX - pad, minY - pad, maxX + pad, maxY + pad);
    }

    public override EntityBase DeepClone() => new ShapeEntity
    {
        Id = Id,
        LayerId = LayerId,
        ZIndex = ZIndex,
        IsLocked = IsLocked,
        Transform = Transform,
        ShapeKind = ShapeKind,
        LocalRect = LocalRect,
        StrokeColorHex = StrokeColorHex,
        FillColorHex = FillColorHex,
        StrokeWidthPx = StrokeWidthPx,
        Opacity = Opacity,
        IsDashed = IsDashed,
        StartX = StartX,
        StartY = StartY,
        EndX = EndX,
        EndY = EndY
    };
}

public sealed class ImageEntity : EntityBase
{
    public string AssetSha256 { get; set; } = string.Empty;
    public string AssetExtension { get; set; } = ".png";
    public RectF LocalRect { get; set; }
    /// <summary>Normalized non-destructive crop rect in [0..1] space.</summary>
    public RectF CropNormalized { get; set; } = new(0, 0, 1, 1);

    public override EntityKind Kind => EntityKind.Image;

    public override RectF ComputeWorldBounds()
    {
        if (LocalRect.IsEmpty) return RectF.Empty;
        var m = Transform;
        var corners = new[]
        {
            Vector2.Transform(new Vector2(LocalRect.Left, LocalRect.Top), m),
            Vector2.Transform(new Vector2(LocalRect.Right, LocalRect.Top), m),
            Vector2.Transform(new Vector2(LocalRect.Right, LocalRect.Bottom), m),
            Vector2.Transform(new Vector2(LocalRect.Left, LocalRect.Bottom), m)
        };
        return RectF.FromLTRB(corners.Min(c => c.X), corners.Min(c => c.Y), corners.Max(c => c.X), corners.Max(c => c.Y));
    }

    public override EntityBase DeepClone() => new ImageEntity
    {
        Id = Id,
        LayerId = LayerId,
        ZIndex = ZIndex,
        IsLocked = IsLocked,
        Transform = Transform,
        AssetSha256 = AssetSha256,
        AssetExtension = AssetExtension,
        LocalRect = LocalRect,
        CropNormalized = CropNormalized
    };
}

public sealed class TextEntity : EntityBase
{
    public RectF LocalRect { get; set; }
    public string PlainText { get; set; } = string.Empty;
    public string RichAstJson { get; set; } = "{}";
    public string FontFamily { get; set; } = "Inter";
    public float FontSizePx { get; set; } = 15f;
    public string ColorHex { get; set; } = "#0B1C30";

    public override EntityKind Kind => EntityKind.Text;

    public override RectF ComputeWorldBounds()
    {
        if (LocalRect.IsEmpty) return RectF.Empty;
        var m = Transform;
        var p0 = Vector2.Transform(new Vector2(LocalRect.Left, LocalRect.Top), m);
        var p1 = Vector2.Transform(new Vector2(LocalRect.Right, LocalRect.Bottom), m);
        return RectF.FromLTRB(Math.Min(p0.X, p1.X), Math.Min(p0.Y, p1.Y), Math.Max(p0.X, p1.X), Math.Max(p0.Y, p1.Y));
    }

    public override EntityBase DeepClone() => new TextEntity
    {
        Id = Id,
        LayerId = LayerId,
        ZIndex = ZIndex,
        IsLocked = IsLocked,
        Transform = Transform,
        LocalRect = LocalRect,
        PlainText = PlainText,
        RichAstJson = RichAstJson,
        FontFamily = FontFamily,
        FontSizePx = FontSizePx,
        ColorHex = ColorHex
    };
}

public sealed class PdfPageEntity : EntityBase
{
    public string PdfAssetSha256 { get; set; } = string.Empty;
    public int PdfPageIndex { get; set; }
    public RectF LocalRect { get; set; }

    public override EntityKind Kind => EntityKind.PdfPage;
    public override RectF ComputeWorldBounds() => LocalRect;

    public override EntityBase DeepClone() => new PdfPageEntity
    {
        Id = Id,
        LayerId = LayerId,
        ZIndex = ZIndex,
        IsLocked = IsLocked,
        Transform = Transform,
        PdfAssetSha256 = PdfAssetSha256,
        PdfPageIndex = PdfPageIndex,
        LocalRect = LocalRect
    };
}

public sealed class PageModel
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Label { get; set; } = string.Empty;
    public PaperConfig Paper { get; set; } = new();
    public List<LayerNode> Layers { get; set; } = new();
    public List<EntityBase> Entities { get; set; } = new();
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public static PageModel CreateDefault(string label = "Page 1", PaperConfig? paper = null)
    {
        var inkLayer = new LayerNode { Name = "Handwriting & Ink", BadgeColorHex = "#1E5AA8", Order = 2 };
        var shapesLayer = new LayerNode { Name = "Shapes & Text", BadgeColorHex = "#D97706", Order = 1 };
        var bgLayer = new LayerNode { Name = "PDF & Media", BadgeColorHex = "#64748B", Order = 0 };
        return new PageModel
        {
            Label = label,
            Paper = paper ?? new PaperConfig(),
            Layers = new List<LayerNode> { bgLayer, shapesLayer, inkLayer }
        };
    }
}

public sealed class DocumentManifest
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Title { get; set; } = "Untitled Notebook";
    public string FolderPath { get; set; } = "All Notes";
    public List<string> Tags { get; set; } = new();
    public bool IsFavorite { get; set; }
    public bool IsPdfBacked { get; set; }
    public List<Guid> PageOrder { get; set; } = new();
    public PaperConfig DefaultPaper { get; set; } = new();
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}
