using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace BetterNotes.App.Controls;

/// <summary>
/// OneNote-style infinite frosted translucent Ruler overlay:
/// - 6000 px long so it spans edge-to-edge across any screen at any angle
/// - True center pivot rotation around the circular radial protractor dial
/// - Full Touch support: 1 finger moves, 2 fingers move & rotate smoothly (plus Mouse drag & wheel)
/// - Double-click / double-tap the center angle dial to type an exact angle
/// - Magnetic edge snapping for razor-sharp straight lines with Pen or Highlighter
/// </summary>
public sealed class CanvasRulerOverlay : Canvas
{
    public const double RulerLengthPx = 6000.0;
    public const double RulerThicknessPx = 86.0;
    private const double HalfLength = RulerLengthPx * 0.5;
    private const double HalfThickness = RulerThicknessPx * 0.5;

    private readonly Grid _rulerBody;
    private readonly TranslateTransform _translate;
    private readonly RotateTransform _rotate;
    private readonly Border _angleDialHit;
    private readonly TextBlock _angleText;
    private readonly TextBox _angleInput;
    private readonly RotateTransform _dialCounterRotate;
    private readonly Canvas _dialRedAxisCanvas;

    private bool _isDragging;
    private bool _isRotating;
    private Point _dragLastParentPt;
    private double _rotateStartPointerAngle;
    private double _rotateStartRulerAngle;
    private DateTime _lastDialTapUtc = DateTime.MinValue;

    // Multi-touch state (shared by WM_POINTER native touch & WPF Touch fallback)
    private readonly Dictionary<uint, Point> _touchPoints = new();
    private Point _lastTouchMid;
    private double _lastTouchAngleDeg;
    private double _rawTouchAngleDeg;

    public double CenterX
    {
        get => _translate.X;
        set
        {
            _translate.X = value;
            UpdateBadgeVisual();
        }
    }

    public double CenterY
    {
        get => _translate.Y;
        set
        {
            _translate.Y = value;
            UpdateBadgeVisual();
        }
    }

    public double AngleDegrees
    {
        get => _rotate.Angle;
        set
        {
            double normalized = value % 360.0;
            if (normalized > 180.0) normalized -= 360.0;
            if (normalized <= -180.0) normalized += 360.0;
            if (Math.Abs(normalized) < 0.05) normalized = 0.0;
            _rotate.Angle = Math.Round(normalized, 1);
            UpdateBadgeVisual();
        }
    }

    public bool IsEditingAngle => _angleInput.Visibility == Visibility.Visible;
    public bool HasActiveTouches => _touchPoints.Count > 0;

    public CanvasRulerOverlay()
    {
        Visibility = Visibility.Collapsed;
        ClipToBounds = true;
        IsHitTestVisible = true;
        Background = null;

        _translate = new TranslateTransform(520, 320);
        // Rotate strictly around the exact geometric center of _rulerBody!
        _rotate = new RotateTransform(0, HalfLength, HalfThickness);
        var group = new TransformGroup();
        group.Children.Add(_rotate);
        group.Children.Add(_translate);

        _rulerBody = new Grid
        {
            Width = RulerLengthPx,
            Height = RulerThicknessPx,
            RenderTransform = group,
            Cursor = Cursors.SizeAll,
            IsHitTestVisible = true
        };
        Canvas.SetLeft(_rulerBody, -HalfLength);
        Canvas.SetTop(_rulerBody, -HalfThickness);

        // OneNote-style light matte silver/gray translucent body with crisp edges
        var bgBorder = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(224, 232, 233, 236)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(75, 85, 99)),
            BorderThickness = new Thickness(0, 1.15, 0, 1.15),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 10,
                ShadowDepth = 1,
                Opacity = 0.22
            }
        };
        _rulerBody.Children.Add(bgBorder);

        // High-precision repeating tick pattern along BOTH edges via a frozen VisualBrush/DrawingBrush (fast even at 6000 px!)
        var tickGroup = new DrawingGroup();
        var minorPen = new Pen(new SolidColorBrush(Color.FromArgb(165, 55, 65, 81)), 0.85);
        var midPen = new Pen(new SolidColorBrush(Color.FromArgb(205, 31, 41, 55)), 1.0);
        var majorPen = new Pen(new SolidColorBrush(Color.FromArgb(235, 17, 24, 39)), 1.2);
        minorPen.Freeze();
        midPen.Freeze();
        majorPen.Freeze();

        const double tileW = 60.0;
        // Transparent rect ensures exact tile bounds
        tickGroup.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, tileW, RulerThicknessPx))));
        for (int i = 0; i < 10; i++)
        {
            double x = i * 6.0;
            bool isMajor = i == 0;
            bool isMid = i == 5;
            double len = isMajor ? 18.0 : (isMid ? 13.0 : 7.5);
            var pen = isMajor ? majorPen : (isMid ? midPen : minorPen);

            tickGroup.Children.Add(new GeometryDrawing(null, pen, new LineGeometry(new Point(x, 0), new Point(x, len))));
            tickGroup.Children.Add(new GeometryDrawing(null, pen, new LineGeometry(new Point(x, RulerThicknessPx), new Point(x, RulerThicknessPx - len))));
        }

        var tickBrush = new DrawingBrush(tickGroup)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, tileW, RulerThicknessPx),
            ViewportUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, tileW, RulerThicknessPx),
            ViewboxUnits = BrushMappingMode.Absolute
        };
        tickBrush.Freeze();

        _rulerBody.Children.Add(new Rectangle
        {
            Fill = tickBrush,
            IsHitTestVisible = false
        });

        // Centered OneNote Circular Protractor Angle Dial (bigger & easier to read!)
        const double dialSize = 58.0;
        const double dialHalf = dialSize * 0.5;
        var dialContainer = new Grid
        {
            Width = dialSize,
            Height = dialSize,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        // Radial tick ring (stays aligned with screen North/East, while red ticks rotate with ruler!)
        _dialCounterRotate = new RotateTransform(0, dialHalf, dialHalf);
        var dialRingCanvas = new Canvas
        {
            Width = dialSize,
            Height = dialSize,
            RenderTransform = _dialCounterRotate,
            IsHitTestVisible = false
        };
        var ringTickBrush = new SolidColorBrush(Color.FromArgb(190, 55, 65, 81));
        for (int deg = 0; deg < 360; deg += 10)
        {
            double rad = deg * Math.PI / 180.0;
            bool major = deg % 30 == 0;
            double rOuter = dialHalf - 1.0;
            double rInner = major ? dialHalf - 6.0 : dialHalf - 4.2;
            dialRingCanvas.Children.Add(new Line
            {
                X1 = dialHalf + Math.Cos(rad) * rInner,
                Y1 = dialHalf + Math.Sin(rad) * rInner,
                X2 = dialHalf + Math.Cos(rad) * rOuter,
                Y2 = dialHalf + Math.Sin(rad) * rOuter,
                Stroke = ringTickBrush,
                StrokeThickness = major ? 1.1 : 0.8
            });
        }
        dialContainer.Children.Add(dialRingCanvas);

        // Two bright red opposing axis markers fixed to the ruler's own axis (matching screenshot!)
        _dialRedAxisCanvas = new Canvas { Width = dialSize, Height = dialSize, IsHitTestVisible = false };
        var redBrush = new SolidColorBrush(Color.FromRgb(220, 38, 38));
        _dialRedAxisCanvas.Children.Add(new Line
        {
            X1 = 1.0,
            Y1 = dialHalf,
            X2 = 7.5,
            Y2 = dialHalf,
            Stroke = redBrush,
            StrokeThickness = 2.0,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        });
        _dialRedAxisCanvas.Children.Add(new Line
        {
            X1 = dialSize - 7.5,
            Y1 = dialHalf,
            X2 = dialSize - 1.0,
            Y2 = dialHalf,
            Stroke = redBrush,
            StrokeThickness = 2.0,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        });
        dialContainer.Children.Add(_dialRedAxisCanvas);

        // Upright centered angle text + inline editor on double-click / double-tap
        _angleText = new TextBlock
        {
            Text = "0°",
            Foreground = new SolidColorBrush(Color.FromRgb(17, 24, 39)),
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _angleInput = new TextBox
        {
            Visibility = Visibility.Collapsed,
            Width = 44,
            Height = 24,
            FontSize = 13.0,
            FontWeight = FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = Brushes.White,
            Foreground = new SolidColorBrush(Color.FromRgb(17, 24, 39)),
            CaretBrush = Brushes.Black,
            BorderBrush = new SolidColorBrush(Color.FromRgb(124, 58, 237)),
            BorderThickness = new Thickness(1.2),
            Padding = new Thickness(0)
        };
        _angleInput.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { CommitAngleInput(); e.Handled = true; }
            else if (e.Key == Key.Escape) { CancelAngleInput(); e.Handled = true; }
        };
        _angleInput.LostKeyboardFocus += (_, _) => CommitAngleInput();

        var centerTextGrid = new Grid
        {
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new RotateTransform(0)
        };
        centerTextGrid.Children.Add(_angleText);
        centerTextGrid.Children.Add(_angleInput);

        _angleDialHit = new Border
        {
            Width = dialSize,
            Height = dialSize,
            CornerRadius = new CornerRadius(dialHalf),
            Background = new SolidColorBrush(Color.FromArgb(1, 255, 255, 255)),
            Cursor = Cursors.Hand,
            ToolTip = "Double-click to set exact angle (or drag to rotate with Shift / wheel)",
            Child = centerTextGrid
        };
        _angleDialHit.MouseLeftButtonDown += OnAngleDialMouseDown;
        dialContainer.Children.Add(_angleDialHit);

        _rulerBody.Children.Add(dialContainer);

        // Mouse & Touch events on the ruler body
        _rulerBody.MouseLeftButtonDown += OnRulerBodyMouseDown;
        _rulerBody.MouseRightButtonDown += OnRulerRightRotateDown;
        _rulerBody.MouseMove += OnRulerBodyMouseMove;
        _rulerBody.MouseLeftButtonUp += OnRulerBodyMouseUp;
        _rulerBody.MouseRightButtonUp += OnRulerBodyMouseUp;
        _rulerBody.MouseWheel += OnRulerMouseWheel;

        _rulerBody.TouchDown += OnWpfTouchDown;
        _rulerBody.TouchMove += OnWpfTouchMove;
        _rulerBody.TouchUp += OnWpfTouchUp;
        _rulerBody.TouchLeave += OnWpfTouchUp;

        Children.Add(_rulerBody);
        UpdateBadgeVisual();
    }

    public void ShowCentered(double canvasWidth, double canvasHeight)
    {
        if (Visibility != Visibility.Visible)
        {
            CenterX = Math.Max(220, canvasWidth * 0.5);
            CenterY = Math.Max(140, canvasHeight * 0.5);
            Visibility = Visibility.Visible;
            UpdateBadgeVisual();
        }
    }

    public void Hide()
    {
        CancelAngleInput();
        _touchPoints.Clear();
        Visibility = Visibility.Collapsed;
    }

    public bool IsTouchOwned(uint pointerId) => _touchPoints.ContainsKey(pointerId);

    public bool IsScreenPointInsideRuler(Point screenPt, double marginPx = 0.0)
    {
        if (Visibility != Visibility.Visible) return false;
        var (localX, localY) = ScreenToRulerLocal(screenPt);
        return Math.Abs(localX) <= HalfLength + marginPx && Math.Abs(localY) <= HalfThickness + marginPx;
    }

    public bool IsScreenPointOnAngleDial(Point screenPt)
    {
        if (Visibility != Visibility.Visible) return false;
        double dx = screenPt.X - CenterX;
        double dy = screenPt.Y - CenterY;
        return (dx * dx) + (dy * dy) <= (34.0 * 34.0);
    }

    /// <summary>
    /// Handles native WM_POINTER touch down inside the ruler:
    /// - Double-tap on center dial -> open angle input
    /// - 1 finger -> smooth drag
    /// - 2 fingers -> simultaneous drag + smooth rotation around the center!
    /// </summary>
    public bool HandleNativeTouchDown(uint pointerId, Point screenPt)
    {
        if (Visibility != Visibility.Visible) return false;

        // If already owning 1 touch on ruler, accept a 2nd finger anywhere nearby to rotate comfortably!
        bool inside = IsScreenPointInsideRuler(screenPt, marginPx: _touchPoints.Count > 0 ? 120.0 : 8.0);
        if (!inside) return false;

        if (_touchPoints.Count == 0 && IsScreenPointOnAngleDial(screenPt))
        {
            var now = DateTime.UtcNow;
            if ((now - _lastDialTapUtc).TotalMilliseconds < 420)
            {
                _lastDialTapUtc = DateTime.MinValue;
                BeginAngleInput();
                return true;
            }
            _lastDialTapUtc = now;
        }

        CommitAngleInput();
        _touchPoints[pointerId] = screenPt;
        SyncTouchGestureBaseline();
        return true;
    }

    public bool HandleNativeTouchMove(uint pointerId, Point screenPt)
    {
        if (!_touchPoints.ContainsKey(pointerId)) return false;

        if (_touchPoints.Count == 1)
        {
            var prev = _touchPoints[pointerId];
            _touchPoints[pointerId] = screenPt;
            CenterX += screenPt.X - prev.X;
            CenterY += screenPt.Y - prev.Y;
            return true;
        }

        _touchPoints[pointerId] = screenPt;
        if (_touchPoints.Count >= 2)
        {
            var pts = _touchPoints.Values.Take(2).ToArray();
            var mid = new Point((pts[0].X + pts[1].X) * 0.5, (pts[0].Y + pts[1].Y) * 0.5);
            double ang = Math.Atan2(pts[1].Y - pts[0].Y, pts[1].X - pts[0].X) * 180.0 / Math.PI;

            double deltaAng = ang - _lastTouchAngleDeg;
            while (deltaAng > 180.0) deltaAng -= 360.0;
            while (deltaAng < -180.0) deltaAng += 360.0;

            // Track continuous angle and magnetically snap to 0°, ±45°, ±90°, ±135°, 180° within ±3.2°!
            _rawTouchAngleDeg += deltaAng;
            double prevApplied = AngleDegrees;
            double targetAngle = ApplyCardinalSnap(_rawTouchAngleDeg, toleranceDeg: 3.2);
            double appliedDelta = targetAngle - prevApplied;
            while (appliedDelta > 180.0) appliedDelta -= 360.0;
            while (appliedDelta < -180.0) appliedDelta += 360.0;

            // Rotate ruler around the exact midpoint between the two fingers!
            double rad = appliedDelta * Math.PI / 180.0;
            double cos = Math.Cos(rad);
            double sin = Math.Sin(rad);
            double dx = CenterX - _lastTouchMid.X;
            double dy = CenterY - _lastTouchMid.Y;

            CenterX = mid.X + (dx * cos - dy * sin);
            CenterY = mid.Y + (dx * sin + dy * cos);
            AngleDegrees = targetAngle;

            _lastTouchMid = mid;
            _lastTouchAngleDeg = ang;
        }

        return true;
    }

    public bool HandleNativeTouchUp(uint pointerId)
    {
        if (!_touchPoints.Remove(pointerId)) return false;
        SyncTouchGestureBaseline();
        return true;
    }

    private void SyncTouchGestureBaseline()
    {
        if (_touchPoints.Count >= 2)
        {
            var pts = _touchPoints.Values.Take(2).ToArray();
            var mid = new Point((pts[0].X + pts[1].X) * 0.5, (pts[0].Y + pts[1].Y) * 0.5);
            _lastTouchMid = mid;
            _lastTouchAngleDeg = Math.Atan2(pts[1].Y - pts[0].Y, pts[1].X - pts[0].X) * 180.0 / Math.PI;
            _rawTouchAngleDeg = AngleDegrees;

            // Slide the infinite ruler's center (and angle dial!) along its axis to the exact midpoint
            // between the user's two fingers without shifting the ruler edges!
            var (lx, _) = ScreenToRulerLocal(mid);
            var clampedLx = Math.Clamp(lx, -HalfLength + 200.0, HalfLength - 200.0);
            var newCenter = RulerLocalToScreen(clampedLx, 0.0);
            CenterX = newCenter.X;
            CenterY = newCenter.Y;
        }
    }

    private void OnWpfTouchDown(object? sender, TouchEventArgs e)
    {
        uint id = (uint)e.TouchDevice.Id;
        if (HandleNativeTouchDown(id, e.GetTouchPoint(this).Position))
        {
            _rulerBody.CaptureTouch(e.TouchDevice);
            e.Handled = true;
        }
    }

    private void OnWpfTouchMove(object? sender, TouchEventArgs e)
    {
        uint id = (uint)e.TouchDevice.Id;
        if (HandleNativeTouchMove(id, e.GetTouchPoint(this).Position))
        {
            e.Handled = true;
        }
    }

    private void OnWpfTouchUp(object? sender, TouchEventArgs e)
    {
        uint id = (uint)e.TouchDevice.Id;
        if (HandleNativeTouchUp(id))
        {
            _rulerBody.ReleaseTouchCapture(e.TouchDevice);
            e.Handled = true;
        }
    }

    public int DetectMagneticEdge(Point screenPt, double snapTolerancePx = 22.0)
    {
        if (Visibility != Visibility.Visible) return 0;
        var (localX, localY) = ScreenToRulerLocal(screenPt);
        if (Math.Abs(localX) > HalfLength + 12.0) return 0;

        double distTop = Math.Abs(localY - (-HalfThickness));
        double distBottom = Math.Abs(localY - HalfThickness);
        double minD = Math.Min(distTop, distBottom);
        if (minD > snapTolerancePx) return 0;

        return distTop <= distBottom ? -1 : 1;
    }

    public Point ProjectOntoEdge(Point screenPt, int edgeSign, double strokeHalfWidthPx = 1.5)
    {
        var (localX, _) = ScreenToRulerLocal(screenPt);
        double clampedX = Math.Clamp(localX, -HalfLength, HalfLength);
        double edgeY = edgeSign * (HalfThickness + Math.Clamp(strokeHalfWidthPx, 0.5, 12.0));
        return RulerLocalToScreen(clampedX, edgeY);
    }

    private (double LocalX, double LocalY) ScreenToRulerLocal(Point pt)
    {
        double dx = pt.X - CenterX;
        double dy = pt.Y - CenterY;
        double rad = -AngleDegrees * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        return (dx * cos - dy * sin, dx * sin + dy * cos);
    }

    private Point RulerLocalToScreen(double lx, double ly)
    {
        double rad = AngleDegrees * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        return new Point(CenterX + (lx * cos - ly * sin), CenterY + (lx * sin + ly * cos));
    }

    private void UpdateBadgeVisual()
    {
        // Display clean 0°..90° or signed angle (OneNote shows 0°..90° / -180..180; keep signed exact so user knows orientation)
        double display = AngleDegrees;
        if (Math.Abs(display) < 0.05) display = 0;
        _angleText.Text = Math.Abs(display - Math.Round(display)) < 0.05
            ? $"{Math.Round(display):0}°"
            : $"{display:0.#}°";
        _dialCounterRotate.Angle = -AngleDegrees;
        if (_angleDialHit.Child is Grid g && g.RenderTransform is RotateTransform rt)
        {
            rt.Angle = -AngleDegrees;
        }
    }

    private void BeginAngleInput()
    {
        _angleInput.Text = Math.Abs(AngleDegrees - Math.Round(AngleDegrees)) < 0.05
            ? Math.Round(AngleDegrees).ToString(CultureInfo.InvariantCulture)
            : AngleDegrees.ToString("0.#", CultureInfo.InvariantCulture);
        _angleText.Visibility = Visibility.Collapsed;
        _angleInput.Visibility = Visibility.Visible;
        _angleInput.Focus();
        _angleInput.SelectAll();
    }

    private void CommitAngleInput()
    {
        if (_angleInput.Visibility != Visibility.Visible) return;
        string raw = _angleInput.Text.Trim().TrimEnd('°').Replace(',', '.');
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double deg))
        {
            AngleDegrees = deg;
        }
        _angleInput.Visibility = Visibility.Collapsed;
        _angleText.Visibility = Visibility.Visible;
    }

    private void CancelAngleInput()
    {
        _angleInput.Visibility = Visibility.Collapsed;
        _angleText.Visibility = Visibility.Visible;
    }

    private void OnAngleDialMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (IsEditingAngle)
        {
            e.Handled = true;
            return;
        }

        var now = DateTime.UtcNow;
        bool isDouble = e.ClickCount >= 2 || (now - _lastDialTapUtc).TotalMilliseconds < 400;
        _lastDialTapUtc = now;

        if (isDouble)
        {
            BeginAngleInput();
            e.Handled = true;
        }
    }

    private void OnRulerRightRotateDown(object sender, MouseButtonEventArgs e)
    {
        CommitAngleInput();
        var pt = e.GetPosition(this);
        _isRotating = true;
        _isDragging = false;
        _rotateStartPointerAngle = Math.Atan2(pt.Y - CenterY, pt.X - CenterX) * 180.0 / Math.PI;
        _rotateStartRulerAngle = AngleDegrees;
        _rulerBody.CaptureMouse();
        e.Handled = true;
    }

    private void OnRulerBodyMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (IsEditingAngle) return;
        var pt = e.GetPosition(this);

        // Shift + Left-drag rotates around the center; normal Left-drag moves the ruler
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            _isRotating = true;
            _isDragging = false;
            _rotateStartPointerAngle = Math.Atan2(pt.Y - CenterY, pt.X - CenterX) * 180.0 / Math.PI;
            _rotateStartRulerAngle = AngleDegrees;
        }
        else
        {
            _isDragging = true;
            _isRotating = false;
            _dragLastParentPt = pt;
        }

        _rulerBody.CaptureMouse();
        e.Handled = true;
    }

    private void OnRulerBodyMouseMove(object sender, MouseEventArgs e)
    {
        var pt = e.GetPosition(this);
        if (_isRotating)
        {
            double curAng = Math.Atan2(pt.Y - CenterY, pt.X - CenterX) * 180.0 / Math.PI;
            double next = _rotateStartRulerAngle + (curAng - _rotateStartPointerAngle);
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                next = Math.Round(next / 15.0) * 15.0;
            }
            else if ((Keyboard.Modifiers & ModifierKeys.Alt) == 0)
            {
                next = ApplyCardinalSnap(next, toleranceDeg: 3.2);
            }
            AngleDegrees = next;
            e.Handled = true;
        }
        else if (_isDragging)
        {
            CenterX += pt.X - _dragLastParentPt.X;
            CenterY += pt.Y - _dragLastParentPt.Y;
            _dragLastParentPt = pt;
            e.Handled = true;
        }
    }

    private static double ApplyCardinalSnap(double rawAngleDeg, double toleranceDeg = 3.2)
    {
        double nearest45 = Math.Round(rawAngleDeg / 45.0) * 45.0;
        return Math.Abs(rawAngleDeg - nearest45) <= toleranceDeg ? nearest45 : rawAngleDeg;
    }

    private void OnRulerBodyMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDragging || _isRotating)
        {
            _isDragging = false;
            _isRotating = false;
            _rulerBody.ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    private void OnRulerMouseWheel(object sender, MouseWheelEventArgs e)
    {
        double step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 15.0 : 1.0;
        AngleDegrees += e.Delta > 0 ? step : -step;
        e.Handled = true;
    }
}
