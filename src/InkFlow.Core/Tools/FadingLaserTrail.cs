using InkFlow.Core.Models;

namespace InkFlow.Core.Tools;

public readonly record struct LaserTrailPoint(float X, float Y, long TimestampMs);

/// <summary>
/// Fading comet-tail laser pointer state for live presentations (points dissolve after ~1.5s).
/// </summary>
public sealed class FadingLaserTrail
{
    private readonly List<LaserTrailPoint> _points = new();
    public long LifetimeMs { get; set; } = 1500;
    public string ColorHex { get; set; } = "#FB7185";
    public bool HasActiveTrail => _points.Count > 0;

    public void AddPoint(float x, float y, long nowMs)
    {
        _points.Add(new LaserTrailPoint(x, y, nowMs));
        Prune(nowMs);
    }

    public void Prune(long nowMs)
    {
        long cutoff = nowMs - LifetimeMs;
        int removeCount = 0;
        while (removeCount < _points.Count && _points[removeCount].TimestampMs < cutoff)
            removeCount++;
        if (removeCount > 0)
            _points.RemoveRange(0, removeCount);
    }

    public IReadOnlyList<LaserTrailPoint> GetActivePoints(long nowMs)
    {
        Prune(nowMs);
        return _points;
    }

    public void Clear() => _points.Clear();
}
