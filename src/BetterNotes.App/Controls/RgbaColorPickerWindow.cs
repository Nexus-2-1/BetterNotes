using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using BetterNotes.Core.Models;

namespace BetterNotes.App.Controls;

/// <summary>
/// Dark OneNote-themed RGBA color picker dialog with interactive 2D Saturation/Value pad,
/// Hue spectrum bar, R/G/B/Opacity sliders, and #AARRGGBB hex editing.
/// </summary>
public sealed class RgbaColorPickerWindow : Window
{
    private double _hue; // 0..360
    private double _sat; // 0..1
    private double _val; // 0..1
    private byte _alpha;
    private byte _r, _g, _b;
    private bool _suppressSync;
    private bool _draggingSv;

    private readonly Border _svHueLayer;
    private readonly Canvas _svOverlay;
    private readonly Ellipse _svThumb;
    private readonly Slider _hueSlider;
    private readonly Slider _sliderR, _sliderG, _sliderB, _sliderA;
    private readonly TextBlock _valR, _valG, _valB, _valA;
    private readonly Border _previewFill;
    private readonly TextBox _hexBox;

    public uint SelectedArgb => DrawingToolPreset.MakeArgb(_alpha, _r, _g, _b);

    public RgbaColorPickerWindow(uint initialArgb)
    {
        Title = "Custom Colour";
        Width = 340;
        Height = 470;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(28, 28, 32));
        Foreground = Brushes.White;

        _alpha = (byte)((initialArgb >> 24) & 0xFF);
        _r = (byte)((initialArgb >> 16) & 0xFF);
        _g = (byte)((initialArgb >> 8) & 0xFF);
        _b = (byte)(initialArgb & 0xFF);
        RgbToHsv(_r, _g, _b, out _hue, out _sat, out _val);

        var mainStack = new StackPanel { Margin = new Thickness(16) };

        // 1. 2D Saturation / Value color pad
        var svContainer = new Grid { Height = 165, Margin = new Thickness(0, 0, 0, 10), ClipToBounds = true };
        _svHueLayer = new Border { CornerRadius = new CornerRadius(5) };

        var whiteGrad = new Border
        {
            CornerRadius = new CornerRadius(5),
            Background = new LinearGradientBrush(Colors.White, Color.FromArgb(0, 255, 255, 255), 0)
        };
        var blackGrad = new Border
        {
            CornerRadius = new CornerRadius(5),
            Background = new LinearGradientBrush(Color.FromArgb(0, 0, 0, 0), Colors.Black, 90)
        };

        _svThumb = new Ellipse
        {
            Width = 14,
            Height = 14,
            Stroke = Brushes.White,
            StrokeThickness = 2,
            Fill = Brushes.Transparent,
            IsHitTestVisible = false
        };
        _svOverlay = new Canvas { Background = Brushes.Transparent, Cursor = Cursors.Cross };
        _svOverlay.Children.Add(_svThumb);

        svContainer.Children.Add(_svHueLayer);
        svContainer.Children.Add(whiteGrad);
        svContainer.Children.Add(blackGrad);
        svContainer.Children.Add(_svOverlay);

        _svOverlay.MouseLeftButtonDown += (_, e) =>
        {
            _draggingSv = true;
            _svOverlay.CaptureMouse();
            UpdateSvFromPoint(e.GetPosition(_svOverlay));
        };
        _svOverlay.MouseMove += (_, e) =>
        {
            if (_draggingSv) UpdateSvFromPoint(e.GetPosition(_svOverlay));
        };
        _svOverlay.MouseLeftButtonUp += (_, _) =>
        {
            _draggingSv = false;
            _svOverlay.ReleaseMouseCapture();
        };
        _svOverlay.SizeChanged += (_, _) => UpdateThumbPosition();

        mainStack.Children.Add(svContainer);

        // 2. Hue rainbow bar
        var hueBar = new Border
        {
            Height = 16,
            CornerRadius = new CornerRadius(4),
            Margin = new Thickness(0, 0, 0, 4),
            Background = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new(Color.FromRgb(255, 0, 0), 0.00),
                    new(Color.FromRgb(255, 255, 0), 0.17),
                    new(Color.FromRgb(0, 255, 0), 0.33),
                    new(Color.FromRgb(0, 255, 255), 0.50),
                    new(Color.FromRgb(0, 0, 255), 0.67),
                    new(Color.FromRgb(255, 0, 255), 0.83),
                    new(Color.FromRgb(255, 0, 0), 1.00)
                },
                new Point(0, 0.5),
                new Point(1, 0.5))
        };
        mainStack.Children.Add(hueBar);

        _hueSlider = new Slider
        {
            Minimum = 0,
            Maximum = 360,
            Value = _hue,
            Margin = new Thickness(0, 0, 0, 10)
        };
        _hueSlider.ValueChanged += (_, _) =>
        {
            if (_suppressSync) return;
            _hue = _hueSlider.Value;
            HsvToRgb(_hue, _sat, _val, out _r, out _g, out _b);
            SyncUiFromState();
        };
        mainStack.Children.Add(_hueSlider);

        // 3. R / G / B / Opacity sliders
        var (rowR, sR, vR) = CreateChannelRow("R", Color.FromRgb(248, 113, 113));
        var (rowG, sG, vG) = CreateChannelRow("G", Color.FromRgb(74, 222, 128));
        var (rowB, sB, vB) = CreateChannelRow("B", Color.FromRgb(96, 165, 250));
        var (rowA, sA, vA) = CreateChannelRow("A", Color.FromRgb(209, 213, 219));
        _sliderR = sR; _valR = vR;
        _sliderG = sG; _valG = vG;
        _sliderB = sB; _valB = vB;
        _sliderA = sA; _valA = vA;

        void OnRgbSliderChanged()
        {
            if (_suppressSync) return;
            _r = (byte)Math.Round(_sliderR.Value);
            _g = (byte)Math.Round(_sliderG.Value);
            _b = (byte)Math.Round(_sliderB.Value);
            _alpha = (byte)Math.Round(_sliderA.Value);
            RgbToHsv(_r, _g, _b, out _hue, out _sat, out _val);
            SyncUiFromState();
        }

        _sliderR.ValueChanged += (_, _) => OnRgbSliderChanged();
        _sliderG.ValueChanged += (_, _) => OnRgbSliderChanged();
        _sliderB.ValueChanged += (_, _) => OnRgbSliderChanged();
        _sliderA.ValueChanged += (_, _) => OnRgbSliderChanged();

        mainStack.Children.Add(rowR);
        mainStack.Children.Add(rowG);
        mainStack.Children.Add(rowB);
        mainStack.Children.Add(rowA);

        // 4. Preview + Hex row
        var previewRow = new DockPanel { Margin = new Thickness(0, 12, 0, 14) };
        var checker = new Border
        {
            Width = 64,
            Height = 32,
            CornerRadius = new CornerRadius(5),
            BorderBrush = new SolidColorBrush(Color.FromRgb(100, 100, 110)),
            BorderThickness = new Thickness(1),
            Background = DrawingToolUiBuilder.CreateLightCheckerboardBrush()
        };
        _previewFill = new Border { CornerRadius = new CornerRadius(4) };
        checker.Child = _previewFill;
        DockPanel.SetDock(checker, Dock.Left);
        previewRow.Children.Add(checker);

        var hexPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        hexPanel.Children.Add(new TextBlock
        {
            Text = "HEX (AARRGGBB)",
            Foreground = new SolidColorBrush(Color.FromRgb(156, 163, 175)),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        });
        _hexBox = new TextBox
        {
            Width = 100,
            Height = 28,
            Background = new SolidColorBrush(Color.FromRgb(42, 42, 48)),
            Foreground = Brushes.White,
            CaretBrush = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(90, 90, 100)),
            BorderThickness = new Thickness(1),
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(6, 0, 6, 0)
        };
        _hexBox.TextChanged += (_, _) =>
        {
            if (_suppressSync) return;
            string clean = _hexBox.Text.Trim().TrimStart('#');
            if (clean.Length == 8 && uint.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint argb))
            {
                _alpha = (byte)((argb >> 24) & 0xFF);
                _r = (byte)((argb >> 16) & 0xFF);
                _g = (byte)((argb >> 8) & 0xFF);
                _b = (byte)(argb & 0xFF);
                RgbToHsv(_r, _g, _b, out _hue, out _sat, out _val);
                SyncUiFromState();
            }
            else if (clean.Length == 6 && uint.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
            {
                _r = (byte)((rgb >> 16) & 0xFF);
                _g = (byte)((rgb >> 8) & 0xFF);
                _b = (byte)(rgb & 0xFF);
                RgbToHsv(_r, _g, _b, out _hue, out _sat, out _val);
                SyncUiFromState();
            }
        };
        hexPanel.Children.Add(_hexBox);
        previewRow.Children.Add(hexPanel);
        mainStack.Children.Add(previewRow);

        // 5. Cancel / Add & Select buttons
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var btnCancel = new Button
        {
            Content = "Cancel",
            Width = 82,
            Height = 30,
            IsCancel = true,
            Margin = new Thickness(0, 0, 8, 0),
            Style = (Style)Application.Current.FindResource("PopupOptionButtonStyle"),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Background = new SolidColorBrush(Color.FromRgb(45, 45, 52)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(75, 75, 84))
        };
        var btnOk = new Button
        {
            Content = "Add & Select",
            Width = 108,
            Height = 30,
            IsDefault = true,
            Style = (Style)Application.Current.FindResource("ActivePopupOptionButtonStyle"),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Background = new SolidColorBrush(Color.FromRgb(124, 58, 237)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(167, 139, 250)),
            FontWeight = FontWeights.SemiBold
        };
        btnOk.Click += (_, _) => { DialogResult = true; Close(); };
        btnRow.Children.Add(btnCancel);
        btnRow.Children.Add(btnOk);
        mainStack.Children.Add(btnRow);

        Content = mainStack;
        Loaded += (_, _) => SyncUiFromState();
    }

    private void UpdateSvFromPoint(Point pt)
    {
        if (_svOverlay.ActualWidth <= 1 || _svOverlay.ActualHeight <= 1) return;
        _sat = Math.Clamp(pt.X / _svOverlay.ActualWidth, 0.0, 1.0);
        _val = Math.Clamp(1.0 - (pt.Y / _svOverlay.ActualHeight), 0.0, 1.0);
        HsvToRgb(_hue, _sat, _val, out _r, out _g, out _b);
        SyncUiFromState();
    }

    private void SyncUiFromState()
    {
        _suppressSync = true;
        try
        {
            HsvToRgb(_hue, 1.0, 1.0, out byte hr, out byte hg, out byte hb);
            _svHueLayer.Background = new SolidColorBrush(Color.FromRgb(hr, hg, hb));

            _hueSlider.Value = _hue;
            _sliderR.Value = _r;
            _sliderG.Value = _g;
            _sliderB.Value = _b;
            _sliderA.Value = _alpha;

            _valR.Text = _r.ToString();
            _valG.Text = _g.ToString();
            _valB.Text = _b.ToString();
            _valA.Text = $"{Math.Round(_alpha / 255.0 * 100)}%";

            _previewFill.Background = new SolidColorBrush(Color.FromArgb(_alpha, _r, _g, _b));
            if (!_hexBox.IsKeyboardFocusWithin)
            {
                _hexBox.Text = $"#{SelectedArgb:X8}";
            }

            UpdateThumbPosition();
        }
        finally
        {
            _suppressSync = false;
        }
    }

    private void UpdateThumbPosition()
    {
        if (_svOverlay.ActualWidth <= 1 || _svOverlay.ActualHeight <= 1) return;
        Canvas.SetLeft(_svThumb, (_sat * _svOverlay.ActualWidth) - 7);
        Canvas.SetTop(_svThumb, ((1.0 - _val) * _svOverlay.ActualHeight) - 7);
    }

    private static (Grid Row, Slider Slider, TextBlock Value) CreateChannelRow(string label, Color color)
    {
        var g = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });

        var lbl = new TextBlock
        {
            Text = label,
            Foreground = new SolidColorBrush(color),
            FontWeight = FontWeights.SemiBold,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        var slider = new Slider
        {
            Minimum = 0,
            Maximum = 255,
            IsSnapToTickEnabled = true,
            TickFrequency = 1,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 8, 0)
        };
        var val = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(229, 231, 235)),
            FontSize = 11.5,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };

        Grid.SetColumn(lbl, 0);
        Grid.SetColumn(slider, 1);
        Grid.SetColumn(val, 2);
        g.Children.Add(lbl);
        g.Children.Add(slider);
        g.Children.Add(val);
        return (g, slider, val);
    }

    private static void RgbToHsv(byte r, byte g, byte b, out double h, out double s, out double v)
    {
        double rf = r / 255.0, gf = g / 255.0, bf = b / 255.0;
        double max = Math.Max(rf, Math.Max(gf, bf));
        double min = Math.Min(rf, Math.Min(gf, bf));
        double delta = max - min;

        h = 0;
        if (delta > 1e-6)
        {
            if (Math.Abs(max - rf) < 1e-6) h = 60.0 * (((gf - bf) / delta) % 6.0);
            else if (Math.Abs(max - gf) < 1e-6) h = 60.0 * (((bf - rf) / delta) + 2.0);
            else h = 60.0 * (((rf - gf) / delta) + 4.0);
            if (h < 0) h += 360.0;
        }

        s = max <= 1e-6 ? 0.0 : delta / max;
        v = max;
    }

    private static void HsvToRgb(double h, double s, double v, out byte r, out byte g, out byte b)
    {
        double c = v * s;
        double x = c * (1.0 - Math.Abs(((h / 60.0) % 2.0) - 1.0));
        double m = v - c;
        double rf, gf, bf;

        if (h < 60) (rf, gf, bf) = (c, x, 0);
        else if (h < 120) (rf, gf, bf) = (x, c, 0);
        else if (h < 180) (rf, gf, bf) = (0, c, x);
        else if (h < 240) (rf, gf, bf) = (0, x, c);
        else if (h < 300) (rf, gf, bf) = (x, 0, c);
        else (rf, gf, bf) = (c, 0, x);

        r = (byte)Math.Clamp((int)Math.Round((rf + m) * 255.0), 0, 255);
        g = (byte)Math.Clamp((int)Math.Round((gf + m) * 255.0), 0, 255);
        b = (byte)Math.Clamp((int)Math.Round((bf + m) * 255.0), 0, 255);
    }
}
