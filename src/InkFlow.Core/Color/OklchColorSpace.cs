using InkFlow.Core.Models;

namespace InkFlow.Core.Color;

public readonly record struct OklchColor(double L, double C, double H, byte A = 255);

/// <summary>
/// Perceptual OKLCH color conversion & Smart Black Paper inverter that preserves hue and chroma
/// while inverting lightness for high legibility (WCAG contrast >= 4.5:1).
/// </summary>
public static class OklchColorSpace
{
    public static OklchColor FromRgba(RgbaColor rgba)
    {
        double r = SrgbToLinear(rgba.R / 255.0);
        double g = SrgbToLinear(rgba.G / 255.0);
        double b = SrgbToLinear(rgba.B / 255.0);

        double l = 0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b;
        double m = 0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b;
        double s = 0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b;

        double l_ = Math.Cbrt(l);
        double m_ = Math.Cbrt(m);
        double s_ = Math.Cbrt(s);

        double L = 0.2104542553 * l_ + 0.7936177850 * m_ - 0.0040720468 * s_;
        double a = 1.9779984951 * l_ - 2.4285922050 * m_ + 0.4505937099 * s_;
        double bLab = 0.0259040371 * l_ + 0.7827717662 * m_ - 0.8086757660 * s_;

        double C = Math.Sqrt(a * a + bLab * bLab);
        double H = C < 1e-6 ? 0.0 : (Math.Atan2(bLab, a) * 180.0 / Math.PI + 360.0) % 360.0;
        return new OklchColor(L, C, H, rgba.A);
    }

    public static RgbaColor ToRgba(OklchColor oklch)
    {
        double hRad = oklch.H * Math.PI / 180.0;
        double a = oklch.C * Math.Cos(hRad);
        double bLab = oklch.C * Math.Sin(hRad);

        double l_ = oklch.L + 0.3963377774 * a + 0.2158037573 * bLab;
        double m_ = oklch.L - 0.1055613458 * a - 0.0638541728 * bLab;
        double s_ = oklch.L - 0.0894841775 * a - 1.2914855480 * bLab;

        double l = l_ * l_ * l_;
        double m = m_ * m_ * m_;
        double s = s_ * s_ * s_;

        double r = +4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s;
        double g = -1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s;
        double b = -0.0041960863 * l - 0.7034186147 * m + 1.7076147010 * s;

        return new RgbaColor(
            (byte)Math.Clamp(Math.Round(LinearToSrgb(r) * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round(LinearToSrgb(g) * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round(LinearToSrgb(b) * 255.0), 0, 255),
            oklch.A);
    }

    /// <summary>
    /// Adapts an ink color for Smart Black Paper mode while preserving its perceptual hue.
    /// Dark neutral inks become crisp ivory (#F1F5F9); colored inks lift into luminous dark-paper range.
    /// </summary>
    public static RgbaColor AdaptInkForPaper(RgbaColor ink, bool isBlackPaper)
    {
        if (!isBlackPaper) return ink;

        var oklch = FromRgba(ink);
        // Near-achromatic or very dark midnight ink (black / slate / deep midnight navy) -> crisp ivory
        if ((oklch.C < 0.035 && oklch.L < 0.45) || (oklch.C < 0.065 && oklch.L < 0.28))
        {
            return new RgbaColor(0xF1, 0xF5, 0xF9, ink.A);
        }

        // Invert lightness smoothly and guarantee WCAG AA contrast (>= 4.8:1) on #16181D obsidian paper
        var blackPaper = new RgbaColor(0x16, 0x18, 0x1D);
        double invertedL = Math.Clamp(1.08 - oklch.L, 0.64, 0.94);
        double boostedC = Math.Min(oklch.C * 1.06, 0.26);
        var candidate = ToRgba(new OklchColor(invertedL, boostedC, oklch.H, ink.A));
        while (ContrastRatio(candidate, blackPaper) < 4.8 && invertedL < 0.96)
        {
            invertedL = Math.Min(0.96, invertedL + 0.04);
            boostedC *= 0.92;
            candidate = ToRgba(new OklchColor(invertedL, boostedC, oklch.H, ink.A));
        }
        return candidate;
    }

    public static double RelativeLuminance(RgbaColor c)
    {
        double r = SrgbToLinear(c.R / 255.0);
        double g = SrgbToLinear(c.G / 255.0);
        double b = SrgbToLinear(c.B / 255.0);
        return 0.2126 * r + 0.7152 * g + 0.0722 * b;
    }

    public static double ContrastRatio(RgbaColor fg, RgbaColor bg)
    {
        double l1 = RelativeLuminance(fg);
        double l2 = RelativeLuminance(bg);
        if (l1 < l2) (l1, l2) = (l2, l1);
        return (l1 + 0.05) / (l2 + 0.05);
    }

    private static double SrgbToLinear(double c) =>
        c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);

    private static double LinearToSrgb(double c)
    {
        c = Math.Clamp(c, 0.0, 1.0);
        return c <= 0.0031308 ? 12.92 * c : 1.055 * Math.Pow(c, 1.0 / 2.4) - 0.055;
    }
}
