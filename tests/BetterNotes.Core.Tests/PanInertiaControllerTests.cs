using BetterNotes.Core.Canvas;
using Xunit;

namespace BetterNotes.Core.Tests;

public class PanInertiaControllerTests
{
    [Fact]
    public void FastFlick_LaunchesInertialGlideAndSettlesCleanly()
    {
        var ctrl = new PanInertiaController();
        ctrl.BeginDrag();
        ctrl.RecordDragSample(0, -24, 1.000);
        ctrl.RecordDragSample(0, -28, 1.016);
        ctrl.RecordDragSample(0, -32, 1.032);

        bool launched = ctrl.EndDrag(1.038);
        Assert.True(launched);
        Assert.True(ctrl.IsInertiaActive);
        Assert.True(ctrl.VelocityY < -1000);

        double totalGlideY = 0;
        int frames = 0;
        while (ctrl.IsAnimating && frames < 300)
        {
            var (_, dy) = ctrl.Step(1.0 / 60.0);
            totalGlideY += dy;
            frames++;
        }

        Assert.False(ctrl.IsAnimating);
        Assert.True(totalGlideY < -350, $"Expected meaningful roll-out glide, got {totalGlideY}");
        Assert.True(frames > 20, $"Expected smooth multi-frame roll-out, got {frames} frames");
    }

    [Fact]
    public void PauseBeforeLift_CancelsInertiaCompletely()
    {
        var ctrl = new PanInertiaController();
        ctrl.BeginDrag();
        ctrl.RecordDragSample(0, -40, 1.000);
        ctrl.RecordDragSample(0, -40, 1.016);

        // User holds finger still for 120ms before lifting
        bool launched = ctrl.EndDrag(1.136);
        Assert.False(launched);
        Assert.False(ctrl.IsInertiaActive);
    }

    [Fact]
    public void ConsecutiveSameDirectionFlicks_BoostMomentum()
    {
        var ctrl = new PanInertiaController();

        // First flick
        ctrl.BeginDrag();
        ctrl.RecordDragSample(0, -30, 1.000);
        ctrl.RecordDragSample(0, -30, 1.016);
        Assert.True(ctrl.EndDrag(1.024));
        double firstSpeed = Math.Abs(ctrl.VelocityY);

        // Second flick in same direction while still gliding
        ctrl.Step(0.05);
        ctrl.BeginDrag(allowFlickBoost: true);
        ctrl.RecordDragSample(0, -30, 1.100);
        ctrl.RecordDragSample(0, -30, 1.116);
        Assert.True(ctrl.EndDrag(1.124));
        double secondSpeed = Math.Abs(ctrl.VelocityY);

        Assert.True(secondSpeed > firstSpeed * 1.25, $"Expected flick boost: first={firstSpeed}, second={secondSpeed}");
    }

    [Fact]
    public void MouseWheelScroll_EasesExactDeltaWithoutRollOutOvershoot()
    {
        var ctrl = new PanInertiaController();
        ctrl.AddWheelScroll(0, -96.0);
        Assert.False(ctrl.IsInertiaActive);
        Assert.True(ctrl.IsWheelAnimating);

        double totalY = 0;
        int frames = 0;
        while (ctrl.IsAnimating && frames < 120)
        {
            var (_, dy) = ctrl.Step(1.0 / 60.0);
            totalY += dy;
            frames++;
        }

        Assert.False(ctrl.IsAnimating);
        Assert.InRange(totalY, -96.05, -95.95);
        Assert.True(frames <= 25, $"Expected crisp wheel settle without long roll-out, took {frames} frames");
    }

    [Fact]
    public void ClampAgainstBounds_StopsOnlyBlockedAxis()
    {
        var ctrl = new PanInertiaController();
        ctrl.BeginDrag();
        ctrl.RecordDragSample(30, -30, 1.000);
        ctrl.RecordDragSample(30, -30, 1.016);
        Assert.True(ctrl.EndDrag(1.022));

        // Hitting left wall (PanX == 0) stops positive X velocity while preserving vertical glide
        ctrl.ClampAgainstBounds(hitLeftWall: true, hitTopWall: false);
        Assert.Equal(0, ctrl.VelocityX);
        Assert.True(ctrl.VelocityY < -500);
    }
}
