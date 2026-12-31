using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace BetterNotes.App.Dialogs;

/// <summary>
/// Interactive non-destructive Image Crop dialog with draggable 8-point handles,
/// interior pan drag, aspect-ratio presets, rule-of-thirds guides, live pixel readout, and Reset.
/// </summary>
public sealed class ImageCropDialog : Window
{
    private enum DragMode
    {
        None,
        Move,
        Left,
        Right,
        Top,
        Bottom,
        TopLeft,
        TopRight,
        BottomLeft,
        BottomRight
    }

    private const double MinNormSpan = 0.04;
    private const double HandleHitRadius = 12.0;

    private readonly BitmapSource _bitmap;
    private readonly double _imgPxW;
    private readonly double _imgPxH;
    private readonly double _displayW;
    private readonly double _displayH;

    private double _cropL;
    private double _cropT;
    private double _cropR;
    private double _cropB;
    private double? _lockedAspect; // null = Free

    private DragMode _dragMode = DragMode.None;
    private Point _dragStartPt;
    private double _origL, _origT, _origR, _origB;

    private readonly Canvas _cropCanvas;
    private readonly Rectangle _dimTop;
    private readonly Rectangle _dimBottom;
    private readonly Rectangle _dimLeft;
    private readonly Rectangle _dimRight;
    private readonly Rectangle _cropOutline;
    private readonly Line _gridV1;
    private readonly Line _gridV2;
    private readonly Line _gridH1;
    private readonly Line _gridH2;
    private readonly Border[] _handles = new Border[8];
    private readonly TextBlock _txtSizeReadout;
    private readonly List<(Button Btn, double? Aspect)> _aspectButtons = [];

    public double ResultCropLeft => _cropL;
    public double ResultCropTop => _cropT;
    public double ResultCropRight => _cropR;
    public double ResultCropBottom => _cropB;

    public ImageCropDialog(
        Window? owner,
        byte[] imageBytes,
        double initialLeft,
        double initialTop,
        double initialRight,
        double initialBottom)
    {
        Owner = owner;
        WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        SizeToContent = SizeToContent.WidthAndHeight;

        using var ms = new MemoryStream(imageBytes);
        var bi = new BitmapImage();
        bi.BeginInit();
        bi.CacheOption = BitmapCacheOption.OnLoad;
        bi.StreamSource = ms;
        bi.EndInit();
        bi.Freeze();
        _bitmap = bi;

        _imgPxW = Math.Max(1.0, bi.PixelWidth);
        _imgPxH = Math.Max(1.0, bi.PixelHeight);

        const double maxStageW = 680.0;
        const double maxStageH = 440.0;
        double scale = Math.Min(maxStageW / _imgPxW, maxStageH / _imgPxH);
        scale = Math.Min(scale, 2.5);
        _displayW = Math.Max(120.0, Math.Round(_imgPxW * scale));
        _displayH = Math.Max(90.0, Math.Round(_imgPxH * scale));

        _cropL = Math.Clamp(initialLeft, 0.0, 1.0 - MinNormSpan);
        _cropT = Math.Clamp(initialTop, 0.0, 1.0 - MinNormSpan);
        _cropR = Math.Clamp(initialRight, _cropL + MinNormSpan, 1.0);
        _cropB = Math.Clamp(initialBottom, _cropT + MinNormSpan, 1.0);

        var outer = new Border { Padding = new Thickness(16), Background = Brushes.Transparent };
        var card = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(18, 16, 18, 16),
            MinWidth = Math.Max(520.0, _displayW + 40.0),
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 26,
                ShadowDepth = 6,
                Opacity = 0.48
            }
        };
        card.SetResourceReference(Border.BackgroundProperty, "BgCardDark");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderDark");

        var root = new StackPanel();

        // Header
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12), Background = Brushes.Transparent };
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Left && e.OriginalSource is not Button)
            {
                try { DragMove(); } catch { }
            }
        };

        var btnStyle = (Style)Application.Current.FindResource("ThemeOptionButtonStyle");
        var activeStyle = (Style)Application.Current.FindResource("ActiveThemeOptionButtonStyle");

        var btnX = new Button
        {
            Content = "✕",
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Style = btnStyle
        };
        btnX.Click += (_, _) => { DialogResult = false; Close(); };
        DockPanel.SetDock(btnX, Dock.Right);
        header.Children.Add(btnX);

        var title = new TextBlock
        {
            Text = "Crop Image",
            FontSize = 15.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        header.Children.Add(title);
        root.Children.Add(header);

        // Aspect ratio toolbar + pixel size readout
        var toolRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };

        _txtSizeReadout = new TextBlock
        {
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        _txtSizeReadout.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        DockPanel.SetDock(_txtSizeReadout, Dock.Right);
        toolRow.Children.Add(_txtSizeReadout);

        var aspectPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var aspectLbl = new TextBlock
        {
            Text = "Aspect:",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        };
        aspectLbl.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        aspectPanel.Children.Add(aspectLbl);

        (string Label, double? Ratio)[] presets =
        [
            ("Free", null),
            ("Original", _imgPxW / _imgPxH),
            ("1:1", 1.0),
            ("4:3", 4.0 / 3.0),
            ("16:9", 16.0 / 9.0)
        ];

        foreach (var (label, ratio) in presets)
        {
            var b = new Button
            {
                Content = label,
                Style = ratio == null ? activeStyle : btnStyle,
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(0, 0, 4, 0),
                FontSize = 11.5
            };
            double? capRatio = ratio;
            b.Click += (_, _) => SetAspectLock(capRatio, activeStyle, btnStyle);
            _aspectButtons.Add((b, ratio));
            aspectPanel.Children.Add(b);
        }
        toolRow.Children.Add(aspectPanel);
        root.Children.Add(toolRow);

        // Stage container
        var stageHost = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12),
            Margin = new Thickness(0, 0, 0, 14),
            Background = new SolidColorBrush(Color.FromRgb(20, 20, 24)),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        stageHost.SetResourceReference(Border.BorderBrushProperty, "BorderDark");

        _cropCanvas = new Canvas
        {
            Width = _displayW,
            Height = _displayH,
            Background = Brushes.Transparent,
            ClipToBounds = false
        };

        var imgView = new Image
        {
            Source = _bitmap,
            Width = _displayW,
            Height = _displayH,
            Stretch = Stretch.Fill,
            IsHitTestVisible = false
        };
        _cropCanvas.Children.Add(imgView);

        var dimBrush = new SolidColorBrush(Color.FromArgb(160, 0, 0, 0));
        _dimTop = new Rectangle { Fill = dimBrush, IsHitTestVisible = false };
        _dimBottom = new Rectangle { Fill = dimBrush, IsHitTestVisible = false };
        _dimLeft = new Rectangle { Fill = dimBrush, IsHitTestVisible = false };
        _dimRight = new Rectangle { Fill = dimBrush, IsHitTestVisible = false };
        _cropCanvas.Children.Add(_dimTop);
        _cropCanvas.Children.Add(_dimBottom);
        _cropCanvas.Children.Add(_dimLeft);
        _cropCanvas.Children.Add(_dimRight);

        var gridBrush = new SolidColorBrush(Color.FromArgb(115, 255, 255, 255));
        _gridV1 = new Line { Stroke = gridBrush, StrokeThickness = 1, IsHitTestVisible = false };
        _gridV2 = new Line { Stroke = gridBrush, StrokeThickness = 1, IsHitTestVisible = false };
        _gridH1 = new Line { Stroke = gridBrush, StrokeThickness = 1, IsHitTestVisible = false };
        _gridH2 = new Line { Stroke = gridBrush, StrokeThickness = 1, IsHitTestVisible = false };
        _cropCanvas.Children.Add(_gridV1);
        _cropCanvas.Children.Add(_gridV2);
        _cropCanvas.Children.Add(_gridH1);
        _cropCanvas.Children.Add(_gridH2);

        _cropOutline = new Rectangle
        {
            Stroke = new SolidColorBrush(Color.FromRgb(168, 85, 247)),
            StrokeThickness = 2.0,
            Fill = Brushes.Transparent,
            IsHitTestVisible = false
        };
        _cropCanvas.Children.Add(_cropOutline);

        for (int i = 0; i < 8; i++)
        {
            var h = new Border
            {
                Width = 10,
                Height = 10,
                CornerRadius = new CornerRadius(i < 4 ? 5 : 2),
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(124, 58, 237)),
                BorderThickness = new Thickness(1.8),
                IsHitTestVisible = false
            };
            _handles[i] = h;
            _cropCanvas.Children.Add(h);
        }

        _cropCanvas.MouseLeftButtonDown += OnStageMouseDown;
        _cropCanvas.MouseMove += OnStageMouseMove;
        _cropCanvas.MouseLeftButtonUp += OnStageMouseUp;
        _cropCanvas.LostMouseCapture += (_, _) => _dragMode = DragMode.None;

        stageHost.Child = _cropCanvas;
        root.Children.Add(stageHost);

        // Footer buttons
        var footer = new DockPanel();
        var btnReset = new Button
        {
            Content = "Reset",
            Style = btnStyle,
            Padding = new Thickness(14, 6, 14, 6)
        };
        btnReset.Click += (_, _) =>
        {
            _cropL = 0.0;
            _cropT = 0.0;
            _cropR = 1.0;
            _cropB = 1.0;
            SetAspectLock(null, activeStyle, btnStyle);
            UpdateOverlayVisuals();
        };
        DockPanel.SetDock(btnReset, Dock.Left);
        footer.Children.Add(btnReset);

        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var btnCancel = new Button
        {
            Content = "Cancel",
            Style = btnStyle,
            Padding = new Thickness(14, 6, 14, 6),
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true
        };
        btnCancel.Click += (_, _) => { DialogResult = false; Close(); };

        var btnApply = new Button
        {
            Content = "Apply Crop",
            Style = (Style)Application.Current.FindResource("OneNotePurpleOutlineButtonStyle"),
            Padding = new Thickness(16, 6, 16, 6),
            FontWeight = FontWeights.SemiBold,
            IsDefault = true
        };
        btnApply.Click += (_, _) => { DialogResult = true; Close(); };

        rightBtns.Children.Add(btnCancel);
        rightBtns.Children.Add(btnApply);
        footer.Children.Add(rightBtns);
        root.Children.Add(footer);

        card.Child = root;
        outer.Child = card;
        Content = outer;

        UpdateOverlayVisuals();
    }

    private void SetAspectLock(double? ratio, Style activeStyle, Style normalStyle)
    {
        _lockedAspect = ratio;
        foreach (var (btn, r) in _aspectButtons)
        {
            bool sel = (ratio == null && r == null) || (ratio.HasValue && r.HasValue && Math.Abs(ratio.Value - r.Value) < 1e-4);
            btn.Style = sel ? activeStyle : normalStyle;
        }

        if (_lockedAspect is double targetRatio && targetRatio > 0.01)
        {
            double cx = (_cropL + _cropR) * 0.5 * _imgPxW;
            double cy = (_cropT + _cropB) * 0.5 * _imgPxH;
            double curW = (_cropR - _cropL) * _imgPxW;
            double curH = (_cropB - _cropT) * _imgPxH;

            double newW = curW;
            double newH = curW / targetRatio;
            if (newH > curH)
            {
                newH = curH;
                newW = curH * targetRatio;
            }
            newW = Math.Clamp(newW, MinNormSpan * _imgPxW, _imgPxW);
            newH = newW / targetRatio;
            if (newH > _imgPxH)
            {
                newH = _imgPxH;
                newW = newH * targetRatio;
            }

            double halfW = newW * 0.5;
            double halfH = newH * 0.5;
            double leftPx = Math.Clamp(cx - halfW, 0.0, _imgPxW - newW);
            double topPx = Math.Clamp(cy - halfH, 0.0, _imgPxH - newH);

            _cropL = leftPx / _imgPxW;
            _cropT = topPx / _imgPxH;
            _cropR = (leftPx + newW) / _imgPxW;
            _cropB = (topPx + newH) / _imgPxH;
            UpdateOverlayVisuals();
        }
    }

    private DragMode HitTest(Point pt)
    {
        double x1 = _cropL * _displayW;
        double y1 = _cropT * _displayH;
        double x2 = _cropR * _displayW;
        double y2 = _cropB * _displayH;
        double mx = (x1 + x2) * 0.5;
        double my = (y1 + y2) * 0.5;

        static bool Near(Point p, double tx, double ty)
            => Math.Abs(p.X - tx) <= HandleHitRadius && Math.Abs(p.Y - ty) <= HandleHitRadius;

        if (Near(pt, x1, y1)) return DragMode.TopLeft;
        if (Near(pt, x2, y1)) return DragMode.TopRight;
        if (Near(pt, x1, y2)) return DragMode.BottomLeft;
        if (Near(pt, x2, y2)) return DragMode.BottomRight;
        if (Near(pt, mx, y1) || (Math.Abs(pt.Y - y1) <= 8 && pt.X >= x1 && pt.X <= x2)) return DragMode.Top;
        if (Near(pt, mx, y2) || (Math.Abs(pt.Y - y2) <= 8 && pt.X >= x1 && pt.X <= x2)) return DragMode.Bottom;
        if (Near(pt, x1, my) || (Math.Abs(pt.X - x1) <= 8 && pt.Y >= y1 && pt.Y <= y2)) return DragMode.Left;
        if (Near(pt, x2, my) || (Math.Abs(pt.X - x2) <= 8 && pt.Y >= y1 && pt.Y <= y2)) return DragMode.Right;
        if (pt.X >= x1 && pt.X <= x2 && pt.Y >= y1 && pt.Y <= y2) return DragMode.Move;
        return DragMode.None;
    }

    private static Cursor CursorForMode(DragMode mode) => mode switch
    {
        DragMode.TopLeft or DragMode.BottomRight => Cursors.SizeNWSE,
        DragMode.TopRight or DragMode.BottomLeft => Cursors.SizeNESW,
        DragMode.Top or DragMode.Bottom => Cursors.SizeNS,
        DragMode.Left or DragMode.Right => Cursors.SizeWE,
        DragMode.Move => Cursors.SizeAll,
        _ => Cursors.Arrow
    };

    private void OnStageMouseDown(object sender, MouseButtonEventArgs e)
    {
        var pt = e.GetPosition(_cropCanvas);
        _dragMode = HitTest(pt);
        if (_dragMode == DragMode.None) return;

        _dragStartPt = pt;
        _origL = _cropL;
        _origT = _cropT;
        _origR = _cropR;
        _origB = _cropB;
        _cropCanvas.CaptureMouse();
        e.Handled = true;
    }

    private void OnStageMouseMove(object sender, MouseEventArgs e)
    {
        var pt = e.GetPosition(_cropCanvas);
        if (_dragMode == DragMode.None)
        {
            _cropCanvas.Cursor = CursorForMode(HitTest(pt));
            return;
        }

        double dx = (pt.X - _dragStartPt.X) / _displayW;
        double dy = (pt.Y - _dragStartPt.Y) / _displayH;

        if (_dragMode == DragMode.Move)
        {
            double spanW = _origR - _origL;
            double spanH = _origB - _origT;
            double nl = Math.Clamp(_origL + dx, 0.0, 1.0 - spanW);
            double nt = Math.Clamp(_origT + dy, 0.0, 1.0 - spanH);
            _cropL = nl;
            _cropT = nt;
            _cropR = nl + spanW;
            _cropB = nt + spanH;
            UpdateOverlayVisuals();
            return;
        }

        double l = _origL, t = _origT, r = _origR, b = _origB;
        bool moveL = _dragMode is DragMode.Left or DragMode.TopLeft or DragMode.BottomLeft;
        bool moveR = _dragMode is DragMode.Right or DragMode.TopRight or DragMode.BottomRight;
        bool moveT = _dragMode is DragMode.Top or DragMode.TopLeft or DragMode.TopRight;
        bool moveB = _dragMode is DragMode.Bottom or DragMode.BottomLeft or DragMode.BottomRight;

        if (moveL) l = Math.Clamp(_origL + dx, 0.0, _origR - MinNormSpan);
        if (moveR) r = Math.Clamp(_origR + dx, _origL + MinNormSpan, 1.0);
        if (moveT) t = Math.Clamp(_origT + dy, 0.0, _origB - MinNormSpan);
        if (moveB) b = Math.Clamp(_origB + dy, _origT + MinNormSpan, 1.0);

        if (_lockedAspect is double ratio && ratio > 0.01)
        {
            // Enforce target pixel aspect ratio (widthPx / heightPx == ratio)
            double normRatio = ratio * (_imgPxH / _imgPxW);
            bool driveByWidth = moveL || moveR;
            if (driveByWidth)
            {
                double desiredH = (r - l) / normRatio;
                if (moveT && !moveB)
                {
                    t = b - desiredH;
                    if (t < 0.0)
                    {
                        t = 0.0;
                        double clampedW = (b - t) * normRatio;
                        if (moveL) l = r - clampedW;
                        else r = l + clampedW;
                    }
                }
                else if (moveB && !moveT)
                {
                    b = t + desiredH;
                    if (b > 1.0)
                    {
                        b = 1.0;
                        double clampedW = (b - t) * normRatio;
                        if (moveL) l = r - clampedW;
                        else r = l + clampedW;
                    }
                }
                else
                {
                    double cy = (_origT + _origB) * 0.5;
                    double maxH = Math.Min(1.0, desiredH);
                    double clampedW = maxH * normRatio;
                    if (moveL) l = r - clampedW;
                    else r = l + clampedW;
                    t = Math.Clamp(cy - maxH * 0.5, 0.0, 1.0 - maxH);
                    b = t + maxH;
                }
            }
            else
            {
                double desiredW = (b - t) * normRatio;
                double cx = (_origL + _origR) * 0.5;
                double maxW = Math.Min(1.0, desiredW);
                double clampedH = maxW / normRatio;
                if (moveT) t = b - clampedH;
                else b = t + clampedH;
                l = Math.Clamp(cx - maxW * 0.5, 0.0, 1.0 - maxW);
                r = l + maxW;
            }
        }

        _cropL = Math.Clamp(l, 0.0, 1.0 - MinNormSpan);
        _cropT = Math.Clamp(t, 0.0, 1.0 - MinNormSpan);
        _cropR = Math.Clamp(r, _cropL + MinNormSpan, 1.0);
        _cropB = Math.Clamp(b, _cropT + MinNormSpan, 1.0);
        UpdateOverlayVisuals();
    }

    private void OnStageMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragMode != DragMode.None)
        {
            _dragMode = DragMode.None;
            _cropCanvas.ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    private void UpdateOverlayVisuals()
    {
        double x1 = _cropL * _displayW;
        double y1 = _cropT * _displayH;
        double x2 = _cropR * _displayW;
        double y2 = _cropB * _displayH;
        double cw = Math.Max(1.0, x2 - x1);
        double ch = Math.Max(1.0, y2 - y1);

        // 4 outer dim panels
        Canvas.SetLeft(_dimTop, 0);
        Canvas.SetTop(_dimTop, 0);
        _dimTop.Width = _displayW;
        _dimTop.Height = Math.Max(0, y1);

        Canvas.SetLeft(_dimBottom, 0);
        Canvas.SetTop(_dimBottom, y2);
        _dimBottom.Width = _displayW;
        _dimBottom.Height = Math.Max(0, _displayH - y2);

        Canvas.SetLeft(_dimLeft, 0);
        Canvas.SetTop(_dimLeft, y1);
        _dimLeft.Width = Math.Max(0, x1);
        _dimLeft.Height = ch;

        Canvas.SetLeft(_dimRight, x2);
        Canvas.SetTop(_dimRight, y1);
        _dimRight.Width = Math.Max(0, _displayW - x2);
        _dimRight.Height = ch;

        // Outline
        Canvas.SetLeft(_cropOutline, x1);
        Canvas.SetTop(_cropOutline, y1);
        _cropOutline.Width = cw;
        _cropOutline.Height = ch;

        // Rule of thirds lines
        _gridV1.X1 = _gridV1.X2 = x1 + cw / 3.0;
        _gridV1.Y1 = y1;
        _gridV1.Y2 = y2;
        _gridV2.X1 = _gridV2.X2 = x1 + (cw * 2.0 / 3.0);
        _gridV2.Y1 = y1;
        _gridV2.Y2 = y2;

        _gridH1.X1 = x1;
        _gridH1.X2 = x2;
        _gridH1.Y1 = _gridH1.Y2 = y1 + ch / 3.0;
        _gridH2.X1 = x1;
        _gridH2.X2 = x2;
        _gridH2.Y1 = _gridH2.Y2 = y1 + (ch * 2.0 / 3.0);

        // 8 handle positions (4 corners, 4 midpoints)
        (double hx, double hy)[] pts =
        [
            (x1, y1), (x2, y1), (x1, y2), (x2, y2),
            ((x1 + x2) * 0.5, y1), ((x1 + x2) * 0.5, y2),
            (x1, (y1 + y2) * 0.5), (x2, (y1 + y2) * 0.5)
        ];
        for (int i = 0; i < 8; i++)
        {
            Canvas.SetLeft(_handles[i], pts[i].hx - 5.0);
            Canvas.SetTop(_handles[i], pts[i].hy - 5.0);
        }

        int outW = Math.Max(1, (int)Math.Round((_cropR - _cropL) * _imgPxW));
        int outH = Math.Max(1, (int)Math.Round((_cropB - _cropT) * _imgPxH));
        _txtSizeReadout.Text = $"{outW} × {outH} px";
    }
}
