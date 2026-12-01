namespace InkFlow.Core.Tools;

public enum PointerSourceKind
{
    Mouse,
    Pen,
    Touch
}

/// <summary>
/// 3-Layer Multi-Stage Palm Rejection:
/// 1) Hardware/Stylus Lock (rejects touch inking when TouchInkingEnabled=false or stylus is hovering)
/// 2) Temporal Cooldown (suppresses stray touch input for 350ms after pen lift)
/// 3) Geometric Contact Guard (rejects large palm contact rects > threshold)
/// </summary>
public sealed class PalmRejectionGuard
{
    public bool TouchInkingEnabled { get; set; }
    public bool IsPenInHoverRange { get; private set; }
    public long TemporalCooldownMs { get; set; } = 350;
    public float MaxFingerContactPx { get; set; } = 24f;

    private long _lastPenActivityMs = long.MinValue;

    public void RecordPenHover(bool inRange, long nowMs)
    {
        IsPenInHoverRange = inRange;
        if (inRange) _lastPenActivityMs = nowMs;
    }

    public void RecordPenActivity(long nowMs) => _lastPenActivityMs = nowMs;

    public bool ShouldAcceptForInking(PointerSourceKind kind, float contactWidthPx, float contactHeightPx, long nowMs)
    {
        if (kind == PointerSourceKind.Pen)
        {
            _lastPenActivityMs = nowMs;
            return true;
        }

        if (kind == PointerSourceKind.Mouse)
            return true;

        // Touch pointer checks:
        if (!TouchInkingEnabled) return false;
        if (IsPenInHoverRange) return false;
        if (_lastPenActivityMs != long.MinValue && (nowMs - _lastPenActivityMs) < TemporalCooldownMs)
            return false;
        if (contactWidthPx > MaxFingerContactPx || contactHeightPx > MaxFingerContactPx)
            return false;

        return true;
    }
}
