using System.Globalization;

namespace InkFlow.Core.Models;

public readonly record struct PointF(float X, float Y);

public readonly record struct RectF(float X, float Y, float Width, float Height)
{
    public float Left => X;
    public float Top => Y;
    public float Right => X + Width;
    public float Bottom => Y + Height;
    public float Area => Math.Max(0f, Width) * Math.Max(0f, Height);
    public bool IsEmpty => Width <= 0f || Height <= 0f;
    public PointF Center => new(X + Width * 0.5f, Y + Height * 0.5f);

    public static RectF Empty => new(0, 0, 0, 0);

    public static RectF FromLTRB(float left, float top, float right, float bottom) =>
        new(left, top, Math.Max(0f, right - left), Math.Max(0f, bottom - top));

    public bool Intersects(RectF other) =>
        Left <= other.Right && Right >= other.Left &&
        Top <= other.Bottom && Bottom >= other.Top;

    public bool Contains(PointF pt) =>
        pt.X >= Left && pt.X <= Right && pt.Y >= Top && pt.Y <= Bottom;

    public RectF Inflate(float delta) =>
        new(X - delta, Y - delta, Width + delta * 2f, Height + delta * 2f);

    public RectF Union(RectF other)
    {
        if (IsEmpty) return other;
        if (other.IsEmpty) return this;
        var left = Math.Min(Left, other.Left);
        var top = Math.Min(Top, other.Top);
        var right = Math.Max(Right, other.Right);
        var bottom = Math.Max(Bottom, other.Bottom);
        return FromLTRB(left, top, right, bottom);
    }
}

public readonly record struct InkPointData(
    float X,
    float Y,
    float Pressure = 0.5f,
    float TiltX = 0f,
    float TiltY = 0f,
    long TimestampMs = 0);

public readonly record struct RgbaColor(byte R, byte G, byte B, byte A = 255)
{
    public string ToHex() => A == 255
        ? $"#{R:X2}{G:X2}{B:X2}"
        : $"#{A:X2}{R:X2}{G:X2}{B:X2}";

    public static RgbaColor FromHex(string hex)
    {
        var s = hex.Trim().TrimStart('#');
        if (s.Length == 6)
        {
            return new RgbaColor(
                byte.Parse(s[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                byte.Parse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                byte.Parse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                255);
        }
        if (s.Length == 8)
        {
            return new RgbaColor(
                byte.Parse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                byte.Parse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                byte.Parse(s[6..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                byte.Parse(s[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        }
        throw new FormatException($"Invalid hex color: {hex}");
    }
}
