namespace BetterNotes.Core.Canvas;

/// <summary>
/// Frame-rate-independent kinetic pan inertia ("roll-out") and smooth wheel scrolling controller.
/// - Drag panning (Touch, Mouse drag, Pen pan) records timestamped drag deltas and coasts smoothly
///   with exact exponential deceleration on release, supporting flick-stacking to fly across pages.
/// - Mouse wheel scrolling smoothly interpolates discrete wheel notches without inertial coasting.
/// </summary>
public sealed class PanInertiaController
{
    private readonly record struct DragSample(double Dx, double Dy, double TimeSec);

    private readonly List<DragSample> _samples = new(24);

    // Kinetic inertia state (pixels / second)
    private double _velX;
    private double _velY;
    private double _prevCoastVx;
    private double _prevCoastVy;
    private bool _hasPrevCoast;

    // Smooth mouse-wheel remainder (pixels) — eases quickly with NO roll-out
    private double _wheelRemX;
    private double _wheelRemY;

    // Tuned physics constants
    public const double InertiaFriction = 2.85;           // 1/sec exponential decay (long, silky glide)
    public const double MinLaunchSpeedPxPerSec = 90.0;    // ignore tiny micro-jitters on lift
    public const double StopSpeedPxPerSec = 12.0;         // clean stop threshold
    public const double MaxSpeedPxPerSec = 7500.0;        // cap extreme noise spikes
    public const double SampleWindowSec = 0.080;          // 80ms sliding window for release velocity
    public const double PauseCancelSec = 0.065;           // pausing >= 65ms before lift stops dead
    public const double WheelEaseRate = 24.0;             // ~120ms crisp settle for mouse wheel
    public const double WheelStopPx = 0.25;

    public bool IsInertiaActive => Math.Abs(_velX) > 1e-3 || Math.Abs(_velY) > 1e-3;
    public bool IsWheelAnimating => Math.Abs(_wheelRemX) > 1e-3 || Math.Abs(_wheelRemY) > 1e-3;
    public bool IsAnimating => IsInertiaActive || IsWheelAnimating;

    public double VelocityX => _velX;
    public double VelocityY => _velY;
    public double CurrentSpeed => double.Hypot(_velX, _velY);

    /// <summary>
    /// Stops all kinetic inertia and smooth wheel motion immediately.
    /// </summary>
    public void StopAll()
    {
        _samples.Clear();
        _velX = 0;
        _velY = 0;
        _prevCoastVx = 0;
        _prevCoastVy = 0;
        _hasPrevCoast = false;
        _wheelRemX = 0;
        _wheelRemY = 0;
    }

    public void StopInertia()
    {
        _velX = 0;
        _velY = 0;
        _prevCoastVx = 0;
        _prevCoastVy = 0;
        _hasPrevCoast = false;
    }

    /// <summary>
    /// Called when a drag-pan gesture begins (Touch finger down, Mouse drag down, Pen pan down).
    /// Captures existing coasting velocity so rapid consecutive flicks can boost speed smoothly.
    /// </summary>
    public void BeginDrag(bool allowFlickBoost = true)
    {
        _samples.Clear();
        _wheelRemX = 0;
        _wheelRemY = 0;

        if (allowFlickBoost && IsInertiaActive)
        {
            _prevCoastVx = _velX;
            _prevCoastVy = _velY;
            _hasPrevCoast = true;
        }
        else
        {
            _prevCoastVx = 0;
            _prevCoastVy = 0;
            _hasPrevCoast = false;
        }

        _velX = 0;
        _velY = 0;
    }

    /// <summary>
    /// Records an incremental screen-space drag delta at the given monotonic timestamp (seconds).
    /// </summary>
    public void RecordDragSample(double dx, double dy, double nowSec)
    {
        if (Math.Abs(dx) < 1e-6 && Math.Abs(dy) < 1e-6)
        {
            return;
        }

        _samples.Add(new DragSample(dx, dy, nowSec));
        TrimOldSamples(nowSec);
    }

    /// <summary>
    /// Called when the drag-pan finishes (finger/mouse/pen lifted). Computes release velocity
    /// and starts inertial roll-out if the release was a genuine flick.
    /// </summary>
    public bool EndDrag(double nowSec)
    {
        TrimOldSamples(nowSec);

        if (_samples.Count == 0)
        {
            _hasPrevCoast = false;
            return false;
        }

        // If user paused their finger/mouse still before releasing, stop dead with no drift
        double idleBeforeLift = nowSec - _samples[^1].TimeSec;
        if (idleBeforeLift > PauseCancelSec)
        {
            _samples.Clear();
            _hasPrevCoast = false;
            return false;
        }

        // Compute exponentially time-weighted displacement & span over recent samples
        double totalDx = 0;
        double totalDy = 0;
        double firstTime = _samples[0].TimeSec;
        double lastTime = _samples[^1].TimeSec;

        for (int i = 0; i < _samples.Count; i++)
        {
            totalDx += _samples[i].Dx;
            totalDy += _samples[i].Dy;
        }

        // Use actual sample duration (clamped to a minimum 16ms frame so single-packet flicks don't explode)
        double span = Math.Max(0.016, Math.Max(lastTime - firstTime, nowSec - firstTime));
        double vx = totalDx / span;
        double vy = totalDy / span;

        // Slight responsiveness boost for very recent tail velocity when multiple samples exist
        if (_samples.Count >= 3)
        {
            double tailStart = nowSec - 0.032;
            double tailDx = 0, tailDy = 0;
            double tailFirst = lastTime;
            int tailCount = 0;
            for (int i = _samples.Count - 1; i >= 0; i--)
            {
                if (_samples[i].TimeSec < tailStart && tailCount >= 2) break;
                tailDx += _samples[i].Dx;
                tailDy += _samples[i].Dy;
                tailFirst = _samples[i].TimeSec;
                tailCount++;
            }
            double tailSpan = Math.Max(0.012, nowSec - tailFirst);
            double tailVx = tailDx / tailSpan;
            double tailVy = tailDy / tailSpan;
            vx = vx * 0.45 + tailVx * 0.55;
            vy = vy * 0.45 + tailVy * 0.55;
        }

        double speed = double.Hypot(vx, vy);
        _samples.Clear();

        if (speed < MinLaunchSpeedPxPerSec)
        {
            _hasPrevCoast = false;
            return false;
        }

        // Flick-stacking: if already gliding in the same direction and user flicks again, boost momentum!
        if (_hasPrevCoast && speed > 320.0)
        {
            double prevSpeed = double.Hypot(_prevCoastVx, _prevCoastVy);
            if (prevSpeed > 150.0)
            {
                double dot = (vx * _prevCoastVx + vy * _prevCoastVy) / (speed * prevSpeed);
                if (dot > 0.65)
                {
                    vx += _prevCoastVx * 0.45;
                    vy += _prevCoastVy * 0.45;
                    speed = double.Hypot(vx, vy);
                }
            }
        }
        _hasPrevCoast = false;

        if (speed > MaxSpeedPxPerSec)
        {
            double scale = MaxSpeedPxPerSec / speed;
            vx *= scale;
            vy *= scale;
        }

        _velX = vx;
        _velY = vy;
        return true;
    }

    /// <summary>
    /// Adds a discrete mouse-wheel pan delta to be eased smoothly over ~120ms (NO roll-out).
    /// </summary>
    public void AddWheelScroll(double deltaScreenX, double deltaScreenY)
    {
        StopInertia();
        _wheelRemX += deltaScreenX;
        _wheelRemY += deltaScreenY;
    }

    /// <summary>
    /// Advances active inertia and/or smooth wheel easing by dtSec using exact analytical exponential decay.
    /// Returns the screen-space delta (dx, dy) to apply to the camera this frame.
    /// </summary>
    public (double Dx, double Dy) Step(double dtSec)
    {
        double dt = Math.Clamp(dtSec, 0.001, 0.05);
        double dx = 0;
        double dy = 0;

        if (IsInertiaActive)
        {
            double decay = Math.Exp(-InertiaFriction * dt);
            double factor = (1.0 - decay) / InertiaFriction;

            dx += _velX * factor;
            dy += _velY * factor;

            _velX *= decay;
            _velY *= decay;

            if (double.Hypot(_velX, _velY) < StopSpeedPxPerSec)
            {
                _velX = 0;
                _velY = 0;
            }
        }

        if (IsWheelAnimating)
        {
            double alpha = 1.0 - Math.Exp(-WheelEaseRate * dt);
            double wx = _wheelRemX * alpha;
            double wy = _wheelRemY * alpha;

            _wheelRemX -= wx;
            _wheelRemY -= wy;

            if (Math.Abs(_wheelRemX) < WheelStopPx)
            {
                wx += _wheelRemX;
                _wheelRemX = 0;
            }
            if (Math.Abs(_wheelRemY) < WheelStopPx)
            {
                wy += _wheelRemY;
                _wheelRemY = 0;
            }

            dx += wx;
            dy += wy;
        }

        return (dx, dy);
    }

    /// <summary>
    /// Zeroes velocity/remainder on an axis when the camera hits its top or left boundary (0, 0).
    /// </summary>
    public void ClampAgainstBounds(bool hitLeftWall, bool hitTopWall)
    {
        if (hitLeftWall)
        {
            if (_velX > 0) _velX = 0;
            if (_wheelRemX > 0) _wheelRemX = 0;
        }
        if (hitTopWall)
        {
            if (_velY > 0) _velY = 0;
            if (_wheelRemY > 0) _wheelRemY = 0;
        }
    }

    private void TrimOldSamples(double nowSec)
    {
        double cutoff = nowSec - SampleWindowSec;
        int removeCount = 0;
        while (removeCount < _samples.Count && _samples[removeCount].TimeSec < cutoff)
        {
            removeCount++;
        }
        if (removeCount > 0)
        {
            _samples.RemoveRange(0, removeCount);
        }
    }
}
