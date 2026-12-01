using InkFlow.Core.Models;

namespace InkFlow.Core.Tools;

public enum RulerKind
{
    StraightRuler,
    Protractor
}

/// <summary>
/// Precision Ruler & Protractor geometry: orthogonal projection onto ruler edge,
/// magnetic angle snapping (0/15/30/45/60/90 deg), and physical centimeter readout.
/// </summary>
public sealed class RulerState
{
    private const float PxPerCm = 96f / 2.54f;
    private static readonly float[] SnapAngles = [0f, 15f, 30f, 45f, 60f, 90f, 120f, 135f, 150f, 180f, -15f, -30f, -45f, -60f, -90f, -120f, -135f, -150f];

    public bool IsVisible { get; set; }
    public RulerKind Kind { get; set; } = RulerKind.StraightRuler;
    public PointF Center { get; set; } = new(397f, 460f);
    public float AngleDegrees { get; set; }
    public float LengthPx { get; set; } = 460f;
    public float HalfThicknessPx { get; set; } = 28f;
    public float ProtractorRadiusPx { get; set; } = 135f;

    public void SetAngleWithMagneticSnap(float rawDegrees, float snapToleranceDeg = 3.2f)
    {
        float norm = ((rawDegrees + 180f) % 360f + 360f) % 360f - 180f;
        foreach (var target in SnapAngles)
        {
            if (MathF.Abs(norm - target) <= snapToleranceDeg)
            {
                AngleDegrees = target;
                return;
            }
        }
        AngleDegrees = norm;
    }

    /// <summary>
    /// If the pointer is within the ruler's magnetic snap corridor, projects it onto the ruler edge or protractor arc.
    /// </summary>
    public (PointF Projected, bool WasSnapped) SnapStylusPoint(PointF raw, float corridorPx = 20f)
    {
        if (!IsVisible) return (raw, false);

        if (Kind == RulerKind.Protractor)
        {
            float dx = raw.X - Center.X, dy = raw.Y - Center.Y;
            float dist = MathF.Sqrt(dx * dx + dy * dy);
            if (MathF.Abs(dist - ProtractorRadiusPx) <= corridorPx && dist > 1f)
            {
                float scale = ProtractorRadiusPx / dist;
                return (new PointF(Center.X + dx * scale, Center.Y + dy * scale), true);
            }
            return (raw, false);
        }

        float rad = AngleDegrees * MathF.PI / 180f;
        float cos = MathF.Cos(rad), sin = MathF.Sin(rad);
        float rx = raw.X - Center.X, ry = raw.Y - Center.Y;

        // Local coordinates along ruler (u) and perpendicular (v)
        float u = rx * cos + ry * sin;
        float v = -rx * sin + ry * cos;

        if (MathF.Abs(u) > LengthPx * 0.5f + 12f) return (raw, false);

        // Snap to top edge (-HalfThicknessPx) or bottom edge (+HalfThicknessPx)
        float distTop = MathF.Abs(v - (-HalfThicknessPx));
        float distBot = MathF.Abs(v - HalfThicknessPx);
        float targetV;
        if (distTop <= corridorPx && distTop <= distBot) targetV = -HalfThicknessPx;
        else if (distBot <= corridorPx) targetV = HalfThicknessPx;
        else return (raw, false);

        float worldX = Center.X + u * cos - targetV * sin;
        float worldY = Center.Y + u * sin + targetV * cos;
        return (new PointF(worldX, worldY), true);
    }

    public static float PixelsToCentimeters(float px) => px / PxPerCm;
}
