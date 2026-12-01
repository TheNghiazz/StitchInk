using InkFlow.Core.Models;

namespace InkFlow.Core.Geometry;

/// <summary>
/// Adaptive One-Euro Filter (Casiez et al.) reducing slow-stroke jitter while keeping fast-stroke latency near zero.
/// </summary>
public sealed class OneEuroFilter2D
{
    private readonly double _minCutoff;
    private readonly double _beta;
    private readonly double _dCutoff;

    private bool _initialized;
    private double _prevX, _prevY;
    private double _prevDx, _prevDy;
    private double _prevTimeSec;

    public OneEuroFilter2D(double minCutoff = 1.2, double beta = 0.007, double dCutoff = 1.0)
    {
        _minCutoff = minCutoff;
        _beta = beta;
        _dCutoff = dCutoff;
    }

    public void Reset() => _initialized = false;

    public PointF Filter(PointF point, double timestampSec)
    {
        if (!_initialized)
        {
            _initialized = true;
            _prevX = point.X;
            _prevY = point.Y;
            _prevDx = 0;
            _prevDy = 0;
            _prevTimeSec = timestampSec;
            return point;
        }

        double dt = Math.Max(1e-4, timestampSec - _prevTimeSec);
        _prevTimeSec = timestampSec;

        double dx = (point.X - _prevX) / dt;
        double dy = (point.Y - _prevY) / dt;

        double alphaD = Alpha(_dCutoff, dt);
        double edx = LowPass(dx, _prevDx, alphaD);
        double edy = LowPass(dy, _prevDy, alphaD);
        _prevDx = edx;
        _prevDy = edy;

        double speed = Math.Sqrt(edx * edx + edy * edy);
        double cutoff = _minCutoff + _beta * speed;
        double alpha = Alpha(cutoff, dt);

        _prevX = LowPass(point.X, _prevX, alpha);
        _prevY = LowPass(point.Y, _prevY, alpha);

        return new PointF((float)_prevX, (float)_prevY);
    }

    private static double Alpha(double cutoff, double dt)
    {
        double tau = 1.0 / (2.0 * Math.PI * cutoff);
        return 1.0 / (1.0 + tau / dt);
    }

    private static double LowPass(double x, double prev, double alpha) =>
        alpha * x + (1.0 - alpha) * prev;
}
