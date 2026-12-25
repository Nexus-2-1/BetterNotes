using System.Windows;
using System.Windows.Media;
using BetterNotes.Core.Canvas;
using BetterNotes.Core.Models;

namespace BetterNotes.App.Controls;

/// <summary>
/// Hardware GPU-accelerated wet-ink overlay using WPF's VisualCollection + DrawingVisuals.
/// Appends each newly sampled pen segment incrementally (~0.1 ms, zero full-screen redraw!)
/// directly on WPF's Direct3D composition thread so pen writing tracks the stylus tip with
/// virtually zero latency even over huge PDFs and thousands of existing strokes.
/// </summary>
public sealed class LiveInkOverlay : FrameworkElement
{
    private readonly VisualCollection _visuals;
    private readonly ContainerVisual _strokeContainer;
    private readonly ContainerVisual _segmentsContainer;
    private readonly DrawingVisual _tipCapVisual;
    private readonly DrawingVisual _shapePreviewVisual;
    private readonly DrawingVisual _lassoVisual;
    private readonly DrawingVisual _marqueeVisual;
    private readonly DrawingVisual _snapshotVisual;
    private readonly DrawingVisual _laserVisual;
    private readonly DrawingVisual _eraserVisual;

    // Laser pointer ephemeral trail state (fades live OR holds 3s after pointer lift!)
    private readonly List<(Point Pt, double TimeSec, uint ColorArgb, int StrokeId)> _laserTrail = new(128);
    private int _laserStrokeCounter;
    private bool _laserIsPointerDown;
    private double _laserHoldReleaseSec;
    private bool _laserHoldActive;
    private bool _snapshotActive;
    private static readonly SolidColorBrush SnapshotDimBrush = CreateFrozenBrush(0x55, 0x0F, 0x17, 0x2A);
    private static readonly Pen SnapshotBorderPen = CreateFrozenDashedPen(0xFF, 0xA7, 0x8B, 0xFA, 2.0, [5.0, 3.0]);
    private readonly TranslateTransform _eraserTransform;
    private double _eraserDrawnRadius = -1;
    private bool _eraserVisible;
    private bool _shapePreviewActive;

    // GPU-composited live selection overlays (Lasso & Marquee — zero Skia full-screen redraws!)
    private static readonly SolidColorBrush LassoFillBrush = CreateFrozenBrush(0x16, 0x3B, 0x82, 0xF6);
    private static readonly Pen LassoStrokePen = CreateFrozenDashedPen(0xFF, 0x3B, 0x82, 0xF6, 1.6, [5.0, 4.0]);
    private static readonly Pen LassoClosePen = CreateFrozenDashedPen(0x70, 0x3B, 0x82, 0xF6, 1.2, [2.0, 4.0]);
    private static readonly SolidColorBrush MarqueeFillBrush = CreateFrozenBrush(0x1C, 0x3B, 0x82, 0xF6);
    private static readonly Pen MarqueeStrokePen = CreateFrozenDashedPen(0xFF, 0x3B, 0x82, 0xF6, 1.35, [4.0, 3.0]);

    private readonly List<Point> _lassoScreenPoints = new(128);
    private bool _lassoActive;
    private bool _marqueeActive;

    private InkToolKind _tool;
    private StrokeLineStyle _lineStyle = StrokeLineStyle.Solid;
    private double _baseWidth;
    private double _zoom = 1.0;
    private SolidColorBrush _opaqueBrush = Brushes.Black;
    private Pen? _constantPen;
    private Pen? _dashedPen;

    // Incremental quadratic Bézier state (in screen DIPs)
    private bool _isActive;
    private int _pointCount;
    private Point _prevPt;
    private Point _prevMid;
    private float _prevPressure;

    // Periodic coalescing keeps visual tree tiny even on extremely long continuous strokes
    private readonly List<(Point Pt, float Pressure)> _recordedScreenPoints = new(128);
    private const int MaxSegmentVisualsBeforeCoalesce = 96;

    public bool IsActive => _isActive;
    public bool IsShapePreviewActive => _shapePreviewActive;
    public bool IsLassoActive => _lassoActive;
    public bool IsMarqueeActive => _marqueeActive;
    public bool HasActiveLaserTrail => _laserTrail.Count > 0;
    public bool IsSnapshotActive => _snapshotActive;

    public LiveInkOverlay()
    {
        _segmentsContainer = new ContainerVisual();
        _tipCapVisual = new DrawingVisual();
        _strokeContainer = new ContainerVisual();
        _strokeContainer.Children.Add(_segmentsContainer);
        _strokeContainer.Children.Add(_tipCapVisual);

        _shapePreviewVisual = new DrawingVisual();
        _lassoVisual = new DrawingVisual();
        _marqueeVisual = new DrawingVisual();
        _snapshotVisual = new DrawingVisual();
        _laserVisual = new DrawingVisual();

        _eraserTransform = new TranslateTransform();
        _eraserVisual = new DrawingVisual { Transform = _eraserTransform };

        _visuals = new VisualCollection(this)
        {
            _strokeContainer,
            _shapePreviewVisual,
            _lassoVisual,
            _marqueeVisual,
            _snapshotVisual,
            _laserVisual,
            _eraserVisual
        };

        Focusable = false;
        IsHitTestVisible = false;
        SnapsToDevicePixels = false;
    }

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private static Pen CreateFrozenDashedPen(byte a, byte r, byte g, byte b, double thickness, double[] dashes)
    {
        var brush = CreateFrozenBrush(a, r, g, b);
        var dashStyle = new DashStyle(dashes, 0.0);
        dashStyle.Freeze();
        var pen = new Pen(brush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            DashCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
            DashStyle = dashStyle
        };
        pen.Freeze();
        return pen;
    }

    public void BeginLasso(Point startScreenPt)
    {
        _lassoScreenPoints.Clear();
        _lassoScreenPoints.Add(startScreenPt);
        _lassoActive = true;
        FlushLassoVisual();
    }

    public void AppendLassoScreenPoint(Point screenPt, bool render = true)
    {
        if (!_lassoActive) return;
        _lassoScreenPoints.Add(screenPt);
        if (render)
        {
            FlushLassoVisual();
        }
    }

    public void FlushLassoVisual()
    {
        if (!_lassoActive) return;

        using var dc = _lassoVisual.RenderOpen();
        int n = _lassoScreenPoints.Count;
        if (n < 2)
        {
            return;
        }

        if (n >= 3)
        {
            var fillGeo = new StreamGeometry();
            using (var ctx = fillGeo.Open())
            {
                ctx.BeginFigure(_lassoScreenPoints[0], isFilled: true, isClosed: true);
                ctx.PolyLineTo(_lassoScreenPoints, isStroked: false, isSmoothJoin: false);
            }
            fillGeo.Freeze();
            dc.DrawGeometry(LassoFillBrush, null, fillGeo);
        }

        var strokeGeo = new StreamGeometry();
        using (var ctx = strokeGeo.Open())
        {
            ctx.BeginFigure(_lassoScreenPoints[0], isFilled: false, isClosed: false);
            for (int i = 1; i < n; i++)
            {
                ctx.LineTo(_lassoScreenPoints[i], isStroked: true, isSmoothJoin: true);
            }
        }
        strokeGeo.Freeze();
        dc.DrawGeometry(null, LassoStrokePen, strokeGeo);

        if (n >= 3)
        {
            dc.DrawLine(LassoClosePen, _lassoScreenPoints[^1], _lassoScreenPoints[0]);
        }
    }

    public void ClearLasso()
    {
        if (!_lassoActive && _lassoScreenPoints.Count == 0) return;
        _lassoActive = false;
        _lassoScreenPoints.Clear();
        using var dc = _lassoVisual.RenderOpen();
    }

    public void UpdateMarquee(Rect screenRect)
    {
        _marqueeActive = true;
        using var dc = _marqueeVisual.RenderOpen();
        if (screenRect.Width >= 0.5 || screenRect.Height >= 0.5)
        {
            dc.DrawRectangle(MarqueeFillBrush, MarqueeStrokePen, screenRect);
        }
    }

    public void ClearMarquee()
    {
        if (!_marqueeActive) return;
        _marqueeActive = false;
        using var dc = _marqueeVisual.RenderOpen();
    }

    public void UpdateSnapshotRect(Rect screenRect, double canvasWidth, double canvasHeight)
    {
        _snapshotActive = true;
        using var dc = _snapshotVisual.RenderOpen();
        if (canvasWidth <= 0 || canvasHeight <= 0) return;

        // Dim outside the capture rectangle so the snapshot frame pops clearly
        var full = new RectangleGeometry(new Rect(0, 0, canvasWidth, canvasHeight));
        var hole = new RectangleGeometry(screenRect);
        var combined = new CombinedGeometry(GeometryCombineMode.Exclude, full, hole);
        dc.DrawGeometry(SnapshotDimBrush, null, combined);

        if (screenRect.Width >= 1 && screenRect.Height >= 1)
        {
            dc.DrawRectangle(null, SnapshotBorderPen, screenRect);
        }
    }

    public void ClearSnapshotRect()
    {
        if (!_snapshotActive) return;
        _snapshotActive = false;
        using var dc = _snapshotVisual.RenderOpen();
    }

    public void BeginLaserStroke(Point screenPt, double nowSec, uint colorArgb, bool holdAfterLift)
    {
        _laserStrokeCounter++;
        _laserIsPointerDown = true;
        _laserHoldActive = holdAfterLift;
        _laserHoldReleaseSec = double.PositiveInfinity;
        if (holdAfterLift && _laserTrail.Count > 0 && !_laserIsPointerDown)
        {
            _laserTrail.Clear();
        }
        _laserTrail.Add((screenPt, nowSec, colorArgb, _laserStrokeCounter));
        RenderLaser(nowSec);
    }

    public void AddLaserPoint(Point screenPt, double nowSec, uint colorArgb = 0xFFEF4444u, bool holdAfterLift = false)
    {
        _laserHoldActive = holdAfterLift;
        if (!_laserIsPointerDown)
        {
            BeginLaserStroke(screenPt, nowSec, colorArgb, holdAfterLift);
            return;
        }
        if (_laserTrail.Count > 0 && _laserTrail[^1].StrokeId == _laserStrokeCounter)
        {
            var last = _laserTrail[^1].Pt;
            double dx = screenPt.X - last.X;
            double dy = screenPt.Y - last.Y;
            if ((dx * dx) + (dy * dy) < 2.25)
            {
                _laserTrail[^1] = (screenPt, nowSec, colorArgb, _laserStrokeCounter);
                RenderLaser(nowSec);
                return;
            }
        }
        _laserTrail.Add((screenPt, nowSec, colorArgb, _laserStrokeCounter));
        RenderLaser(nowSec);
    }

    public void EndLaserStroke(double nowSec)
    {
        _laserIsPointerDown = false;
        if (_laserHoldActive)
        {
            _laserHoldReleaseSec = nowSec;
        }
        RenderLaser(nowSec);
    }

    public bool TickLaserFade(double nowSec)
    {
        if (_laserTrail.Count == 0) return false;
        RenderLaser(nowSec);
        return _laserTrail.Count > 0;
    }

    public void ClearLaser()
    {
        bool hadLaser = _laserTrail.Count > 0 || _laserIsPointerDown || _laserHoldActive;
        _laserTrail.Clear();
        _laserIsPointerDown = false;
        _laserHoldActive = false;
        _laserHoldReleaseSec = double.PositiveInfinity;
        if (hadLaser)
        {
            using var dc = _laserVisual.RenderOpen();
        }
    }

    private void RenderLaser(double nowSec)
    {
        const double fadeLifetimeSec = 0.85;
        const double holdDurationSec = 3.0;
        const double holdFadeOutSec = 0.65;

        double holdGlobalLife = 1.0;
        if (_laserHoldActive)
        {
            if (!_laserIsPointerDown)
            {
                double elapsedAfterLift = nowSec - _laserHoldReleaseSec;
                if (elapsedAfterLift >= holdDurationSec + holdFadeOutSec)
                {
                    _laserTrail.Clear();
                }
                else if (elapsedAfterLift > holdDurationSec)
                {
                    holdGlobalLife = Math.Clamp(1.0 - ((elapsedAfterLift - holdDurationSec) / holdFadeOutSec), 0.0, 1.0);
                }
            }
        }
        else
        {
            int removeCount = 0;
            while (removeCount < _laserTrail.Count && (nowSec - _laserTrail[removeCount].TimeSec) > fadeLifetimeSec)
            {
                removeCount++;
            }
            if (removeCount > 0)
            {
                _laserTrail.RemoveRange(0, removeCount);
            }
        }

        using var dc = _laserVisual.RenderOpen();
        int n = _laserTrail.Count;
        if (n == 0) return;

        // Split into contiguous strokes by StrokeId and render smooth quadratic-Bezier curves
        // without overlapping semi-transparent segment end-caps (so no individual dots/beads appear!).
        int segStart = 0;
        while (segStart < n)
        {
            int strokeId = _laserTrail[segStart].StrokeId;
            int segEnd = segStart + 1;
            while (segEnd < n && _laserTrail[segEnd].StrokeId == strokeId) segEnd++;

            int count = segEnd - segStart;
            if (count >= 2)
            {
                if (_laserHoldActive)
                {
                    // Single unified smooth Bezier geometry for the entire held stroke -> zero joint overlap!
                    var sample = _laserTrail[segEnd - 1];
                    var geom = BuildSmoothLaserGeometry(segStart, segEnd);
                    DrawLaserGeometry(dc, geom, sample.ColorArgb, holdGlobalLife, isHold: true);
                }
                else
                {
                    // Smoothly subdivide into overlapping-free quadratic Bezier chunks quantized by fade bucket
                    // (uses flat inner caps on interior chunks so semi-transparent glow never doubles up!)
                    const int bucketCount = 14;
                    int prevIdx = segStart;
                    int prevBucket = -1;
                    var bucketStart = segStart;

                    for (int i = segStart; i < segEnd; i++)
                    {
                        double life = 1.0 - Math.Clamp((nowSec - _laserTrail[i].TimeSec) / fadeLifetimeSec, 0.0, 1.0);
                        int bucket = Math.Clamp((int)Math.Floor(life * bucketCount), 0, bucketCount - 1);
                        if (prevBucket < 0)
                        {
                            prevBucket = bucket;
                            bucketStart = i;
                        }
                        else if (bucket != prevBucket)
                        {
                            int chunkEnd = i + 1; // share exact junction point with next chunk
                            double chunkLife = (prevBucket + 0.5) / bucketCount;
                            var geom = BuildSmoothLaserGeometry(bucketStart, chunkEnd, segStart, segEnd);
                            DrawLaserGeometry(
                                dc,
                                geom,
                                _laserTrail[i].ColorArgb,
                                chunkLife,
                                isHold: false,
                                roundStart: bucketStart == segStart,
                                roundEnd: chunkEnd == segEnd);
                            bucketStart = i;
                            prevBucket = bucket;
                        }
                        prevIdx = i;
                    }

                    if (prevIdx >= bucketStart)
                    {
                        double chunkLife = (Math.Max(0, prevBucket) + 0.5) / bucketCount;
                        var geom = BuildSmoothLaserGeometry(bucketStart, segEnd, segStart, segEnd);
                        DrawLaserGeometry(
                            dc,
                            geom,
                            _laserTrail[segEnd - 1].ColorArgb,
                            chunkLife,
                            isHold: false,
                            roundStart: bucketStart == segStart,
                            roundEnd: true);
                    }
                }
            }

            segStart = segEnd;
        }

        // Bright glowing laser dot at newest point
        var head = _laserTrail[^1];
        double headLife = _laserHoldActive
            ? holdGlobalLife
            : Math.Clamp(1.0 - ((nowSec - head.TimeSec) / fadeLifetimeSec), 0.0, 1.0);
        if (headLife > 0.05)
        {
            byte r = (byte)((head.ColorArgb >> 16) & 0xFF);
            byte g = (byte)((head.ColorArgb >> 8) & 0xFF);
            byte b = (byte)(head.ColorArgb & 0xFF);
            dc.DrawEllipse(new SolidColorBrush(Color.FromArgb((byte)(headLife * 90), r, g, b)), null, head.Pt, 11.0 * headLife, 11.0 * headLife);
            dc.DrawEllipse(new SolidColorBrush(Color.FromArgb((byte)(headLife * 235), r, g, b)), null, head.Pt, 5.2 * headLife, 5.2 * headLife);
            dc.DrawEllipse(new SolidColorBrush(Color.FromArgb((byte)(headLife * 255), 255, 255, 255)), null, head.Pt, 2.4 * headLife, 2.4 * headLife);
        }
    }

    private StreamGeometry BuildSmoothLaserGeometry(int startIdx, int endIdx, int strokeStart = -1, int strokeEnd = -1)
    {
        if (strokeStart < 0) strokeStart = startIdx;
        if (strokeEnd < 0) strokeEnd = endIdx;

        var geom = new StreamGeometry();
        using var ctx = geom.Open();
        int count = endIdx - startIdx;
        if (count < 2) return geom;

        Point GetMid(int a, int b)
        {
            var pa = _laserTrail[a].Pt;
            var pb = _laserTrail[b].Pt;
            return new Point((pa.X + pb.X) * 0.5, (pa.Y + pb.Y) * 0.5);
        }

        Point firstPt = startIdx > strokeStart ? GetMid(startIdx - 1, startIdx) : _laserTrail[startIdx].Pt;
        ctx.BeginFigure(firstPt, isFilled: false, isClosed: false);

        if (count == 2 && startIdx == strokeStart && endIdx == strokeEnd)
        {
            ctx.LineTo(_laserTrail[startIdx + 1].Pt, isStroked: true, isSmoothJoin: true);
        }
        else
        {
            for (int i = startIdx; i < endIdx - 1; i++)
            {
                var ctrl = _laserTrail[i].Pt;
                var mid = GetMid(i, i + 1);
                if (i == strokeStart)
                {
                    ctx.LineTo(mid, isStroked: true, isSmoothJoin: true);
                }
                else
                {
                    ctx.QuadraticBezierTo(ctrl, mid, isStroked: true, isSmoothJoin: true);
                }
            }

            if (endIdx == strokeEnd)
            {
                ctx.LineTo(_laserTrail[endIdx - 1].Pt, isStroked: true, isSmoothJoin: true);
            }
        }

        geom.Freeze();
        return geom;
    }

    private static void DrawLaserGeometry(
        DrawingContext dc,
        StreamGeometry geom,
        uint colorArgb,
        double life,
        bool isHold,
        bool roundStart = true,
        bool roundEnd = true)
    {
        double alphaCurve = isHold ? life : life * life;
        double widthFactor = isHold ? (0.85 + 0.15 * life) : (0.35 + 0.65 * life);

        byte r = (byte)((colorArgb >> 16) & 0xFF);
        byte g = (byte)((colorArgb >> 8) & 0xFF);
        byte b = (byte)(colorArgb & 0xFF);

        byte outerAlpha = (byte)Math.Clamp(alphaCurve * 95.0, 0, 255);
        byte midAlpha = (byte)Math.Clamp(alphaCurve * 215.0, 0, 255);
        byte coreAlpha = (byte)Math.Clamp(alphaCurve * 255.0, 0, 255);

        PenLineCap startCap = roundStart ? PenLineCap.Round : PenLineCap.Flat;
        PenLineCap endCap = roundEnd ? PenLineCap.Round : PenLineCap.Flat;

        var outerPen = new Pen(new SolidColorBrush(Color.FromArgb(outerAlpha, r, g, b)), 13.0 * widthFactor)
        {
            StartLineCap = startCap,
            EndLineCap = endCap,
            LineJoin = PenLineJoin.Round
        };
        var midPen = new Pen(new SolidColorBrush(Color.FromArgb(midAlpha, r, g, b)), 6.0 * widthFactor)
        {
            StartLineCap = startCap,
            EndLineCap = endCap,
            LineJoin = PenLineJoin.Round
        };
        var corePen = new Pen(new SolidColorBrush(Color.FromArgb(coreAlpha, 255, 255, 255)), 2.2 * widthFactor)
        {
            StartLineCap = startCap,
            EndLineCap = endCap,
            LineJoin = PenLineJoin.Round
        };

        dc.DrawGeometry(null, outerPen, geom);
        dc.DrawGeometry(null, midPen, geom);
        dc.DrawGeometry(null, corePen, geom);
    }

    public void UpdateShapePreview(
        IReadOnlyList<Point> mainScreenPts,
        IReadOnlyList<List<Point>>? subScreenPaths,
        bool isClosed,
        uint colorArgb,
        double baseWidth,
        double zoom,
        InkToolKind tool,
        StrokeLineStyle lineStyle,
        Point? rubberBandEndPt = null,
        bool showClosingGuide = false,
        Point? startSnapMarker = null,
        bool startMarkerHighlighted = false)
    {
        _shapePreviewActive = true;
        byte a = (byte)((colorArgb >> 24) & 0xFF);
        byte r = (byte)((colorArgb >> 16) & 0xFF);
        byte g = (byte)((colorArgb >> 8) & 0xFF);
        byte b = (byte)(colorArgb & 0xFF);

        // Apply opacity on the DrawingVisual so overlapping arrowhead/elbow segments stay uniform
        _shapePreviewVisual.Opacity = a / 255.0;
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();

        double thickness = Math.Max(1.0, StrokeGeometry.ComputePressureWidth(baseWidth, 0.5f, tool) * Math.Max(0.1, zoom));
        var pen = new Pen(brush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };

        var dashSpec = StrokeGeometry.GetDashPatternMultipliers(lineStyle);
        if (dashSpec is { } ds)
        {
            var dashStyle = new DashStyle([ds.DashMultiplier, ds.GapMultiplier], 0.0);
            dashStyle.Freeze();
            pen.DashStyle = dashStyle;
            pen.DashCap = PenLineCap.Round;
        }
        pen.Freeze();

        using var dc = _shapePreviewVisual.RenderOpen();
        if (mainScreenPts.Count >= 2 || (mainScreenPts.Count == 1 && rubberBandEndPt != null))
        {
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(mainScreenPts[0], isFilled: false, isClosed: isClosed && rubberBandEndPt == null);
                for (int i = 1; i < mainScreenPts.Count; i++)
                {
                    ctx.LineTo(mainScreenPts[i], isStroked: true, isSmoothJoin: false);
                }
                if (rubberBandEndPt is { } rbPt)
                {
                    ctx.LineTo(rbPt, isStroked: true, isSmoothJoin: false);
                }

                if (subScreenPaths != null)
                {
                    for (int s = 0; s < subScreenPaths.Count; s++)
                    {
                        var sp = subScreenPaths[s];
                        if (sp.Count < 2) continue;
                        ctx.BeginFigure(sp[0], isFilled: false, isClosed: false);
                        for (int i = 1; i < sp.Count; i++)
                        {
                            ctx.LineTo(sp[i], isStroked: true, isSmoothJoin: false);
                        }
                    }
                }
            }
            geo.Freeze();
            dc.DrawGeometry(null, pen, geo);
        }

        if (showClosingGuide && mainScreenPts.Count >= 2)
        {
            var endPt = rubberBandEndPt ?? mainScreenPts[^1];
            dc.DrawLine(LassoClosePen, endPt, mainScreenPts[0]);
        }

        if (startSnapMarker is { } marker)
        {
            var markerFill = startMarkerHighlighted
                ? CreateFrozenBrush(0xCC, 0x22, 0xC5, 0x5E)
                : CreateFrozenBrush(0x44, 0x3B, 0x82, 0xF6);
            var markerStroke = startMarkerHighlighted
                ? new Pen(CreateFrozenBrush(0xFF, 0x22, 0xC5, 0x5E), 2.0)
                : new Pen(CreateFrozenBrush(0xFF, 0x3B, 0x82, 0xF6), 1.6);
            markerStroke.Freeze();
            double rad = startMarkerHighlighted ? 7.0 : 5.0;
            dc.DrawEllipse(markerFill, markerStroke, marker, rad, rad);
        }
    }

    public void ClearShapePreview()
    {
        if (!_shapePreviewActive) return;
        _shapePreviewActive = false;
        _shapePreviewVisual.Opacity = 1.0;
        using var dc = _shapePreviewVisual.RenderOpen();
    }

    public void SetEraserCursor(double screenX, double screenY, double radiusPx)
    {
        double r = Math.Max(3.0, radiusPx);
        if (!_eraserVisible || Math.Abs(_eraserDrawnRadius - r) > 0.25)
        {
            _eraserDrawnRadius = r;
            _eraserVisible = true;
            var fill = new SolidColorBrush(Color.FromArgb(0x22, 0xEF, 0x44, 0x44));
            fill.Freeze();
            var ringBrush = new SolidColorBrush(Color.FromArgb(0xCC, 0xEF, 0x44, 0x44));
            ringBrush.Freeze();
            var ringPen = new Pen(ringBrush, 1.5);
            ringPen.Freeze();

            using var dc = _eraserVisual.RenderOpen();
            dc.DrawEllipse(fill, ringPen, new Point(0, 0), r, r);
        }

        _eraserTransform.X = screenX;
        _eraserTransform.Y = screenY;
    }

    public void HideEraserCursor()
    {
        if (!_eraserVisible) return;
        _eraserVisible = false;
        _eraserDrawnRadius = -1;
        using var dc = _eraserVisual.RenderOpen();
    }

    protected override int VisualChildrenCount => _visuals?.Count ?? 0;
    protected override Visual GetVisualChild(int index) => _visuals[index];

    public void BeginStroke(uint colorArgb, double baseWidth, double zoom, InkToolKind tool, StrokeLineStyle lineStyle = StrokeLineStyle.Solid)
    {
        _segmentsContainer.Children.Clear();
        using (var dc = _tipCapVisual.RenderOpen()) { }
        _recordedScreenPoints.Clear();

        _tool = tool;
        _lineStyle = lineStyle;
        _baseWidth = baseWidth;
        _zoom = Math.Max(0.1, zoom);
        _isActive = true;
        _pointCount = 0;

        byte a = (byte)((colorArgb >> 24) & 0xFF);
        byte r = (byte)((colorArgb >> 16) & 0xFF);
        byte g = (byte)((colorArgb >> 8) & 0xFF);
        byte b = (byte)(colorArgb & 0xFF);

        // Apply translucency at the ContainerVisual level so overlapping round-capped segments
        // never create dark joint dots while drawing with semi-transparent pens or highlighters!
        _strokeContainer.Opacity = a / 255.0;

        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        _opaqueBrush = brush;

        var dashSpec = StrokeGeometry.GetDashPatternMultipliers(lineStyle);
        if (dashSpec is { } ds)
        {
            double thickness = Math.Max(1.0, StrokeGeometry.ComputePressureWidth(baseWidth, 0.5f, tool) * _zoom);
            var dashStyle = new DashStyle([ds.DashMultiplier, ds.GapMultiplier], 0.0);
            dashStyle.Freeze();
            var dPen = new Pen(brush, thickness)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                DashCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round,
                DashStyle = dashStyle
            };
            dPen.Freeze();
            _dashedPen = dPen;
            _constantPen = null;
        }
        else if (tool == InkToolKind.Highlighter)
        {
            var pen = new Pen(brush, Math.Max(1.0, baseWidth * _zoom))
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            pen.Freeze();
            _constantPen = pen;
            _dashedPen = null;
        }
        else
        {
            _constantPen = null;
            _dashedPen = null;
        }
    }

    public void AppendScreenPoint(Point screenPt, float pressure)
    {
        if (!_isActive) return;

        _recordedScreenPoints.Add((screenPt, pressure));

        // Dotted/dashed live preview: draw one continuous StreamGeometry so dash phase flows seamlessly
        // along the entire curve without resetting on each segment!
        if (_dashedPen != null)
        {
            RenderContinuousDashedPreview();
            _pointCount++;
            return;
        }

        if (_pointCount == 0)
        {
            _prevPt = screenPt;
            _prevMid = screenPt;
            _prevPressure = pressure;
            _pointCount = 1;

            // Draw initial contact dot immediately on WM_POINTERDOWN for instant visual response
            double w = StrokeGeometry.ComputePressureWidth(_baseWidth, pressure, _tool) * _zoom;
            double rad = Math.Max(0.5, w * 0.5);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawEllipse(_opaqueBrush, null, screenPt, rad, rad);
            }
            _segmentsContainer.Children.Add(dv);
            return;
        }

        Point nextMid = new((_prevPt.X + screenPt.X) * 0.5, (_prevPt.Y + screenPt.Y) * 0.5);
        float avgPressure = (_prevPressure + pressure) * 0.5f;

        Pen segmentPen = CreateSegmentPen(avgPressure);
        var segVisual = new DrawingVisual();
        using (var dc = segVisual.RenderOpen())
        {
            if (_pointCount == 1)
            {
                dc.DrawLine(segmentPen, _prevPt, nextMid);
            }
            else
            {
                var geo = new StreamGeometry();
                using (var ctx = geo.Open())
                {
                    ctx.BeginFigure(_prevMid, isFilled: false, isClosed: false);
                    ctx.QuadraticBezierTo(_prevPt, nextMid, isStroked: true, isSmoothJoin: true);
                }
                geo.Freeze();
                dc.DrawGeometry(null, segmentPen, geo);
            }
        }

        _segmentsContainer.Children.Add(segVisual);

        // Extend live tip cap all the way to the exact current pen nib position (zero half-segment lag!)
        Pen tipPen = CreateSegmentPen(pressure);
        using (var tipDc = _tipCapVisual.RenderOpen())
        {
            tipDc.DrawLine(tipPen, nextMid, screenPt);
        }

        _prevMid = nextMid;
        _prevPt = screenPt;
        _prevPressure = pressure;
        _pointCount++;

        if (_segmentsContainer.Children.Count >= MaxSegmentVisualsBeforeCoalesce)
        {
            CoalesceVisuals();
        }
    }

    public void Clear()
    {
        if (!_isActive && _segmentsContainer.Children.Count == 0)
        {
            return;
        }

        _isActive = false;
        _pointCount = 0;
        _recordedScreenPoints.Clear();
        _segmentsContainer.Children.Clear();
        using (var dc = _tipCapVisual.RenderOpen()) { }
        _strokeContainer.Opacity = 1.0;
    }

    private void RenderContinuousDashedPreview()
    {
        if (_dashedPen == null) return;
        int n = _recordedScreenPoints.Count;
        if (n == 0) return;

        using var dc = _tipCapVisual.RenderOpen();
        if (n == 1)
        {
            double rad = Math.Max(0.5, _dashedPen.Thickness * 0.5);
            dc.DrawEllipse(_opaqueBrush, null, _recordedScreenPoints[0].Pt, rad, rad);
            return;
        }

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(_recordedScreenPoints[0].Pt, isFilled: false, isClosed: false);
            for (int i = 1; i < n - 1; i++)
            {
                var cur = _recordedScreenPoints[i].Pt;
                var nxt = _recordedScreenPoints[i + 1].Pt;
                var mid = new Point((cur.X + nxt.X) * 0.5, (cur.Y + nxt.Y) * 0.5);
                ctx.QuadraticBezierTo(cur, mid, isStroked: true, isSmoothJoin: true);
            }
            ctx.LineTo(_recordedScreenPoints[^1].Pt, isStroked: true, isSmoothJoin: true);
        }
        geo.Freeze();
        dc.DrawGeometry(null, _dashedPen, geo);
    }

    private Pen CreateSegmentPen(float pressure)
    {
        if (_constantPen != null)
        {
            return _constantPen;
        }

        double thickness = Math.Max(0.75, StrokeGeometry.ComputePressureWidth(_baseWidth, pressure, _tool) * _zoom);
        var pen = new Pen(_opaqueBrush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();
        return pen;
    }

    /// <summary>
    /// Flattens accumulated micro-visuals into a single DrawingVisual when drawing very long strokes,
    /// keeping WPF's visual tree compact while preserving smooth curves and variable thickness.
    /// </summary>
    private void CoalesceVisuals()
    {
        int n = _recordedScreenPoints.Count;
        if (n < 2) return;

        var merged = new DrawingVisual();
        using (var dc = merged.RenderOpen())
        {
            if (_constantPen != null)
            {
                var geo = new StreamGeometry();
                using (var ctx = geo.Open())
                {
                    ctx.BeginFigure(_recordedScreenPoints[0].Pt, isFilled: false, isClosed: false);
                    for (int i = 1; i < n - 1; i++)
                    {
                        var cur = _recordedScreenPoints[i].Pt;
                        var nxt = _recordedScreenPoints[i + 1].Pt;
                        var mid = new Point((cur.X + nxt.X) * 0.5, (cur.Y + nxt.Y) * 0.5);
                        ctx.QuadraticBezierTo(cur, mid, isStroked: true, isSmoothJoin: true);
                    }
                    ctx.LineTo(_recordedScreenPoints[^1].Pt, isStroked: true, isSmoothJoin: true);
                }
                geo.Freeze();
                dc.DrawGeometry(null, _constantPen, geo);
            }
            else
            {
                Point prevMid = _recordedScreenPoints[0].Pt;
                for (int i = 1; i < n - 1; i++)
                {
                    var cur = _recordedScreenPoints[i];
                    var nxt = _recordedScreenPoints[i + 1];
                    var mid = new Point((cur.Pt.X + nxt.Pt.X) * 0.5, (cur.Pt.Y + nxt.Pt.Y) * 0.5);
                    float avgP = (_recordedScreenPoints[i - 1].Pressure + cur.Pressure) * 0.5f;
                    var pen = CreateSegmentPen(avgP);
                    var geo = new StreamGeometry();
                    using (var ctx = geo.Open())
                    {
                        ctx.BeginFigure(prevMid, isFilled: false, isClosed: false);
                        ctx.QuadraticBezierTo(cur.Pt, mid, isStroked: true, isSmoothJoin: true);
                    }
                    geo.Freeze();
                    dc.DrawGeometry(null, pen, geo);
                    prevMid = mid;
                }
                var lastPen = CreateSegmentPen(_recordedScreenPoints[^1].Pressure);
                dc.DrawLine(lastPen, prevMid, _recordedScreenPoints[^1].Pt);
            }
        }

        _segmentsContainer.Children.Clear();
        _segmentsContainer.Children.Add(merged);
    }
}
