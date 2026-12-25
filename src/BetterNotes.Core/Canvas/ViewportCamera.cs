using BetterNotes.Core.Models;

namespace BetterNotes.Core.Canvas;

/// <summary>
/// OneNote-style 2D double-precision camera anchored at (0, 0) top-left,
/// extending infinitely to the RIGHT (+X) and BOTTOM (+Y).
/// ScreenX = WorldX * Zoom + PanX  (with PanX <= 0)
/// ScreenY = WorldY * Zoom + PanY  (with PanY <= 0)
/// </summary>
public sealed class ViewportCamera
{
    public const double MinZoom = 0.1;
    public const double MaxZoom = 10.0;

    private double _panX;
    private double _panY;

    public double PanX
    {
        get => _panX;
        set => _panX = Math.Min(0.0, value);
    }

    public double PanY
    {
        get => _panY;
        set => _panY = Math.Min(0.0, value);
    }

    public double Zoom { get; private set; } = 1.0;

    public void SetZoomClamped(double zoom)
    {
        Zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        ClampPan();
    }

    public void ClampPan()
    {
        if (_panX > 0.0) _panX = 0.0;
        if (_panY > 0.0) _panY = 0.0;
    }

    public (double WorldX, double WorldY) ScreenToWorld(double screenX, double screenY)
    {
        return ((screenX - _panX) / Zoom, (screenY - _panY) / Zoom);
    }

    public (double ScreenX, double ScreenY) WorldToScreen(double worldX, double worldY)
    {
        return (worldX * Zoom + _panX, worldY * Zoom + _panY);
    }

    public void PanByScreenDelta(double deltaScreenX, double deltaScreenY)
    {
        PanX = _panX + deltaScreenX;
        PanY = _panY + deltaScreenY;
    }

    /// <summary>
    /// Converts a signed Windows WM_MOUSEHWHEEL delta (+120 = tilt/scroll right, -120 = tilt/scroll left)
    /// into a screen-space horizontal pan delta (negative moves content left so the viewport shifts right).
    /// </summary>
    public static double ComputeHorizontalWheelPanDelta(int wheelDelta, double sensitivity = 0.8)
    {
        return -wheelDelta * sensitivity;
    }

    public void ZoomAtScreenPoint(double zoomFactor, double screenX, double screenY)
    {
        if (zoomFactor <= 0 || double.IsNaN(zoomFactor) || double.IsInfinity(zoomFactor))
        {
            return;
        }

        var (worldX, worldY) = ScreenToWorld(screenX, screenY);
        double nextZoom = Math.Clamp(Zoom * zoomFactor, MinZoom, MaxZoom);
        Zoom = nextZoom;
        PanX = screenX - (worldX * nextZoom);
        PanY = screenY - (worldY * nextZoom);
    }

    public WorldRect GetVisibleWorldRect(double viewportWidth, double viewportHeight)
    {
        var (left, top) = ScreenToWorld(0, 0);
        var (right, bottom) = ScreenToWorld(Math.Max(1, viewportWidth), Math.Max(1, viewportHeight));
        return new WorldRect(left, top, right, bottom);
    }

    public void ResetToTopLeft()
    {
        Zoom = 1.0;
        _panX = 0.0;
        _panY = 0.0;
    }

    /// <summary>
    /// Frames the top of a PDF anchored cleanly on the left with generous open space to the right and bottom.
    /// </summary>
    public void FramePdfWithRightSpace(PdfPlacement pdf, double viewportWidth, double viewportHeight, double rightMarginRatio = 0.34)
    {
        if (pdf.Pages.Count == 0 || viewportWidth <= 100 || viewportHeight <= 100)
        {
            ResetToTopLeft();
            return;
        }

        var firstPage = pdf.GetPageWorldRect(0);
        double targetPdfScreenWidth = viewportWidth * (1.0 - Math.Clamp(rightMarginRatio, 0.1, 0.65)) - 64.0;
        double desiredZoom = Math.Clamp(targetPdfScreenWidth / Math.Max(1.0, firstPage.Width), 0.35, 1.35);
        SetZoomClamped(desiredZoom);

        PanX = 32.0 - (firstPage.Left * Zoom);
        PanY = 24.0 - (firstPage.Top * Zoom);
        ClampPan();
    }
}
