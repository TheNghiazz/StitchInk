using InkFlow.Core.Models;

namespace InkFlow.Core.Geometry;

public sealed record SnapGuideLine(bool IsVertical, float Coordinate, string BadgeLabel);
public sealed record SnapResult(float SnappedDx, float SnappedDy, List<SnapGuideLine> Guides);

/// <summary>
/// Magnetic alignment snapping engine matching Stitch Screen 4 ("Margin Snap • 56px", page center & sibling alignment).
/// </summary>
public static class SnapEngine
{
    public const float DefaultSnapThresholdPx = 8f;

    public static SnapResult ComputeSnap(
        RectF movingBounds,
        float rawDx,
        float rawDy,
        float pageWidth,
        float pageHeight,
        IEnumerable<RectF> siblingBounds,
        float marginX = 56f,
        float threshold = DefaultSnapThresholdPx)
    {
        var proposed = new RectF(movingBounds.X + rawDx, movingBounds.Y + rawDy, movingBounds.Width, movingBounds.Height);
        var guides = new List<SnapGuideLine>();

        float bestDx = rawDx;
        float bestDistX = threshold + 1f;
        SnapGuideLine? bestGuideX = null;

        void TrySnapX(float targetX, float candidateEdgeX, string label)
        {
            float dist = MathF.Abs(candidateEdgeX - targetX);
            if (dist < bestDistX)
            {
                bestDistX = dist;
                bestDx = rawDx + (targetX - candidateEdgeX);
                bestGuideX = new SnapGuideLine(true, targetX, label);
            }
        }

        // Page margin & horizontal center targets
        TrySnapX(marginX, proposed.Left, $"Margin Snap • {MathF.Round(marginX)}px");
        TrySnapX(pageWidth - marginX, proposed.Right, $"Right Margin • {MathF.Round(marginX)}px");
        TrySnapX(pageWidth * 0.5f, proposed.Center.X, "Page Center X");

        float bestDy = rawDy;
        float bestDistY = threshold + 1f;
        SnapGuideLine? bestGuideY = null;

        void TrySnapY(float targetY, float candidateEdgeY, string label)
        {
            float dist = MathF.Abs(candidateEdgeY - targetY);
            if (dist < bestDistY)
            {
                bestDistY = dist;
                bestDy = rawDy + (targetY - candidateEdgeY);
                bestGuideY = new SnapGuideLine(false, targetY, label);
            }
        }

        TrySnapY(pageHeight * 0.5f, proposed.Center.Y, "Page Center Y");

        foreach (var sib in siblingBounds)
        {
            TrySnapX(sib.Left, proposed.Left, "Align Left");
            TrySnapX(sib.Center.X, proposed.Center.X, "Align Center");
            TrySnapX(sib.Right, proposed.Right, "Align Right");

            TrySnapY(sib.Top, proposed.Top, "Align Top");
            TrySnapY(sib.Center.Y, proposed.Center.Y, "Align Middle");
            TrySnapY(sib.Bottom, proposed.Bottom, "Align Bottom");
        }

        if (bestGuideX is not null) guides.Add(bestGuideX);
        if (bestGuideY is not null) guides.Add(bestGuideY);

        return new SnapResult(bestDx, bestDy, guides);
    }
}
