using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkiaSharp;

namespace BetterNotes.App.Controls;

/// <summary>
/// High-performance persistent-backbuffer SkiaSharp WPF host.
/// Unlike SKElement (which uploads the entire window bitmap on every invalidation),
/// FastSkiaCanvas keeps a persistent Pbgra32 WriteableBitmap and supports:
///   1. Full-scene redraws when panning, zooming, erasing, or changing page state.
///   2. Sub-millisecond incremental dirty-rect stamping (StampWorldRect) so finishing a
///      handwritten stroke uploads only a tiny ~15 KB rectangle instead of 15+ MB!
/// </summary>
public sealed class FastSkiaCanvas : FrameworkElement
{
    private WriteableBitmap? _bitmap;
    private int _pixelWidth;
    private int _pixelHeight;
    private double _dpiX = 96.0;
    private double _dpiY = 96.0;
    private bool _needsFullRedraw = true;

    public event Action<SKCanvas, int, int, float>? PaintFullScene;

    public bool HasValidBackBuffer => _bitmap != null && !_needsFullRedraw && _pixelWidth > 0 && _pixelHeight > 0;
    public int PixelWidth => _pixelWidth;
    public int PixelHeight => _pixelHeight;

    public FastSkiaCanvas()
    {
        Focusable = false;
        SnapsToDevicePixels = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
    }

    public void InvalidateFullScene()
    {
        _needsFullRedraw = true;
        InvalidateVisual();
    }

    /// <summary>
    /// Incrementally draws onto the existing persistent backbuffer clipped to a small screen-space
    /// dirty rectangle (in WPF DIPs), uploading ONLY that tiny region to the GPU.
    /// Returns false if a full redraw is required instead.
    /// </summary>
    public bool TryStampDirtyDipRect(Rect dirtyDipRect, Action<SKCanvas, float> drawAction)
    {
        if (_bitmap == null || _needsFullRedraw || _pixelWidth <= 0 || _pixelHeight <= 0)
        {
            return false;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        if (Math.Abs(dpi.PixelsPerInchX - _dpiX) > 0.5 || Math.Abs(dpi.PixelsPerInchY - _dpiY) > 0.5)
        {
            return false;
        }

        float dpiScale = (float)Math.Max(1.0, dpi.DpiScaleX);
        int x0 = Math.Clamp((int)Math.Floor(dirtyDipRect.Left * dpiScale), 0, _pixelWidth);
        int y0 = Math.Clamp((int)Math.Floor(dirtyDipRect.Top * dpiScale), 0, _pixelHeight);
        int x1 = Math.Clamp((int)Math.Ceiling(dirtyDipRect.Right * dpiScale), 0, _pixelWidth);
        int y1 = Math.Clamp((int)Math.Ceiling(dirtyDipRect.Bottom * dpiScale), 0, _pixelHeight);

        int w = x1 - x0;
        int h = y1 - y0;
        if (w <= 0 || h <= 0)
        {
            return true; // Completely off-screen — nothing to upload
        }

        _bitmap.Lock();
        try
        {
            var info = new SKImageInfo(_pixelWidth, _pixelHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info, _bitmap.BackBuffer, _bitmap.BackBufferStride);
            if (surface == null)
            {
                return false;
            }

            var canvas = surface.Canvas;
            canvas.Save();
            canvas.ClipRect(new SKRect(x0, y0, x1, y1));
            drawAction(canvas, dpiScale);
            canvas.Restore();

            _bitmap.AddDirtyRect(new Int32Rect(x0, y0, w, h));
        }
        finally
        {
            _bitmap.Unlock();
        }

        return true;
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        _needsFullRedraw = true;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _needsFullRedraw = true;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);

        double actualW = ActualWidth;
        double actualH = ActualHeight;
        if (!double.IsFinite(actualW) || !double.IsFinite(actualH) || actualW <= 0 || actualH <= 0)
        {
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        float dpiScale = (float)Math.Max(1.0, dpi.DpiScaleX);
        int targetPxW = Math.Max(1, (int)Math.Ceiling(actualW * dpi.DpiScaleX));
        int targetPxH = Math.Max(1, (int)Math.Ceiling(actualH * dpi.DpiScaleY));

        if (_bitmap == null ||
            _pixelWidth != targetPxW ||
            _pixelHeight != targetPxH ||
            Math.Abs(_dpiX - dpi.PixelsPerInchX) > 0.5 ||
            Math.Abs(_dpiY - dpi.PixelsPerInchY) > 0.5)
        {
            _pixelWidth = targetPxW;
            _pixelHeight = targetPxH;
            _dpiX = dpi.PixelsPerInchX;
            _dpiY = dpi.PixelsPerInchY;
            _bitmap = new WriteableBitmap(_pixelWidth, _pixelHeight, _dpiX, _dpiY, PixelFormats.Pbgra32, null);
            _needsFullRedraw = true;
        }

        if (_needsFullRedraw)
        {
            _needsFullRedraw = false;
            _bitmap.Lock();
            try
            {
                var info = new SKImageInfo(_pixelWidth, _pixelHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
                using var surface = SKSurface.Create(info, _bitmap.BackBuffer, _bitmap.BackBufferStride);
                if (surface != null)
                {
                    PaintFullScene?.Invoke(surface.Canvas, _pixelWidth, _pixelHeight, dpiScale);
                    _bitmap.AddDirtyRect(new Int32Rect(0, 0, _pixelWidth, _pixelHeight));
                }
            }
            finally
            {
                _bitmap.Unlock();
            }
        }

        drawingContext.DrawImage(_bitmap, new Rect(0, 0, actualW, actualH));
    }
}
