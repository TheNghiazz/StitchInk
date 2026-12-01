using System.Numerics;
using InkFlow.Core.Color;
using InkFlow.Core.Models;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Windows.UI;

namespace InkFlow.Rendering.Win2D.Surface;

internal static class Win2DStyleCache
{
    [ThreadStatic] private static CanvasStrokeStyle? _roundStroke;
    [ThreadStatic] private static CanvasStrokeStyle? _flatBevelStroke;
    [ThreadStatic] private static CanvasStrokeStyle? _dashRoundStroke;
    [ThreadStatic] private static CanvasStrokeStyle? _dashFlatStroke;
    [ThreadStatic] private static Dictionary<(string Hex, bool IsBlack), Color>? _colorCache;
    [ThreadStatic] private static Dictionary<(string Family, int SizeTenths), CanvasTextFormat>? _textFormats;

    public static CanvasStrokeStyle RoundStroke => _roundStroke ??= new CanvasStrokeStyle
    {
        StartCap = CanvasCapStyle.Round,
        EndCap = CanvasCapStyle.Round,
        LineJoin = CanvasLineJoin.Round
    };

    public static CanvasStrokeStyle FlatBevelStroke => _flatBevelStroke ??= new CanvasStrokeStyle
    {
        StartCap = CanvasCapStyle.Flat,
        EndCap = CanvasCapStyle.Flat,
        LineJoin = CanvasLineJoin.Bevel
    };

    public static CanvasStrokeStyle DashRoundStroke => _dashRoundStroke ??= new CanvasStrokeStyle
    {
        DashStyle = CanvasDashStyle.Dash,
        StartCap = CanvasCapStyle.Round,
        EndCap = CanvasCapStyle.Round,
        LineJoin = CanvasLineJoin.Round
    };

    public static CanvasStrokeStyle DashFlatStroke => _dashFlatStroke ??= new CanvasStrokeStyle
    {
        DashStyle = CanvasDashStyle.Dash
    };

    public static Color GetAdaptedColor(string hex, bool isBlackPaper)
    {
        _colorCache ??= new Dictionary<(string, bool), Color>(64);
        var key = (hex, isBlackPaper);
        if (_colorCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var adapted = OklchColorSpace.AdaptInkForPaper(RgbaColor.FromHex(hex), isBlackPaper);
        var color = Color.FromArgb(adapted.A, adapted.R, adapted.G, adapted.B);
        if (_colorCache.Count >= 512) _colorCache.Clear();
        _colorCache[key] = color;
        return color;
    }

    public static Color GetAdaptedColor(string hex, bool isBlackPaper, float opacity)
    {
        var baseColor = GetAdaptedColor(hex, isBlackPaper);
        if (opacity >= 0.999f) return baseColor;
        byte a = (byte)Math.Clamp(baseColor.A * opacity, 10, 255);
        return Color.FromArgb(a, baseColor.R, baseColor.G, baseColor.B);
    }

    public static CanvasTextFormat GetTextFormat(string fontFamily, float fontSizePx, CanvasWordWrapping wrapping = CanvasWordWrapping.Wrap)
    {
        if (wrapping != CanvasWordWrapping.Wrap)
        {
            return new CanvasTextFormat
            {
                FontFamily = fontFamily,
                FontSize = fontSizePx,
                WordWrapping = wrapping
            };
        }

        _textFormats ??= new Dictionary<(string, int), CanvasTextFormat>(32);
        var key = (fontFamily, (int)MathF.Round(fontSizePx * 10f));
        if (_textFormats.TryGetValue(key, out var fmt))
        {
            return fmt;
        }

        fmt = new CanvasTextFormat
        {
            FontFamily = fontFamily,
            FontSize = fontSizePx,
            WordWrapping = CanvasWordWrapping.Wrap
        };
        if (_textFormats.Count >= 64) _textFormats.Clear();
        _textFormats[key] = fmt;
        return fmt;
    }
}
