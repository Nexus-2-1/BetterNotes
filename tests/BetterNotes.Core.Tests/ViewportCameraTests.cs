using BetterNotes.Core.Canvas;
using BetterNotes.Core.Models;
using Xunit;

namespace BetterNotes.Core.Tests;

public class ViewportCameraTests
{
    [Fact]
    public void ScreenToWorld_And_WorldToScreen_AreInverses()
    {
        var cam = new ViewportCamera { PanX = -420.5, PanY = -125.25 };
        cam.SetZoomClamped(1.75);

        var (wx, wy) = cam.ScreenToWorld(640, 360);
        var (sx, sy) = cam.WorldToScreen(wx, wy);

        Assert.Equal(640, sx, precision: 6);
        Assert.Equal(360, sy, precision: 6);
    }

    [Fact]
    public void ZoomAtScreenPoint_KeepsAnchorWorldPointFixed_WhenWithinInfiniteRightBottomSpace()
    {
        var cam = new ViewportCamera { PanX = -600, PanY = -400 };
        cam.SetZoomClamped(1.0);

        const double anchorScreenX = 512;
        const double anchorScreenY = 288;
        var (worldBeforeX, worldBeforeY) = cam.ScreenToWorld(anchorScreenX, anchorScreenY);

        cam.ZoomAtScreenPoint(2.5, anchorScreenX, anchorScreenY);

        var (worldAfterX, worldAfterY) = cam.ScreenToWorld(anchorScreenX, anchorScreenY);
        Assert.Equal(worldBeforeX, worldAfterX, precision: 6);
        Assert.Equal(worldBeforeY, worldAfterY, precision: 6);
        Assert.Equal(2.5, cam.Zoom, precision: 6);
    }

    [Fact]
    public void ClampsLeftAndTopAtZero_WhileAllowingInfiniteRightAndBottomSpace()
    {
        var cam = new ViewportCamera();
        // Attempting to pan into negative left or negative top is clamped at 0
        cam.PanByScreenDelta(500, 300);
        Assert.Equal(0.0, cam.PanX);
        Assert.Equal(0.0, cam.PanY);

        // Panning infinitely to the right (+X) and bottom (+Y) works without limit
        cam.PanByScreenDelta(-50_000, -80_000);
        var visible = cam.GetVisibleWorldRect(1920, 1080);
        Assert.True(visible.Right > 50_000);
        Assert.True(visible.Bottom > 80_000);
    }

    [Fact]
    public void PdfPlacement_GetVisiblePageRange_HandlesLargePdfInLogTime()
    {
        var sizes = Enumerable.Repeat((595.0, 842.0), 1000).ToList();
        var pdf = PdfPlacement.CreateFromPageSizes("big.pdf", "big.pdf", sizes, originX: 40, originY: 24);

        var page500Rect = pdf.GetPageWorldRect(500);
        var viewport = new WorldRect(page500Rect.Left, page500Rect.Top, page500Rect.Right + 500, page500Rect.Top + 1200);

        var (start, end) = pdf.GetVisiblePageRange(viewport, overscanWorld: 100);
        Assert.True(start >= 499 && start <= 500);
        Assert.True(end >= 501 && end <= 502);
    }

    [Fact]
    public void PdfPlacement_GetCurrentPageIndex_Tracks1000PagePdfAccurately()
    {
        var sizes = Enumerable.Repeat((595.0, 842.0), 1000).ToList();
        var pdf = PdfPlacement.CreateFromPageSizes("big.pdf", "big.pdf", sizes, originX: 40, originY: 24, pageGap: 28.0);

        Assert.Equal(0, pdf.GetCurrentPageIndex(-100));
        Assert.Equal(0, pdf.GetCurrentPageIndex(24));

        var p42 = pdf.GetPageWorldRect(42);
        Assert.Equal(42, pdf.GetCurrentPageIndex(p42.Top + 10));
        Assert.Equal(42, pdf.GetCurrentPageIndex(p42.CenterY));
        Assert.Equal(42, pdf.GetCurrentPageIndex(p42.Bottom + 5)); // before gap midpoint
        Assert.Equal(43, pdf.GetCurrentPageIndex(p42.Bottom + 20)); // past gap midpoint

        var p999 = pdf.GetPageWorldRect(999);
        Assert.Equal(999, pdf.GetCurrentPageIndex(p999.Top + 1));
        Assert.Equal(999, pdf.GetCurrentPageIndex(p999.Bottom + 5000));
    }
}
