using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace BetterNotes.App.Controls;

/// <summary>
/// Lightweight native Windows screen eyedropper overlay that samples the exact RGB pixel
/// under the cursor anywhere on screen (including PDFs and drawings).
/// </summary>
public sealed class ScreenColorPickerWindow : Window
{
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [DllImport("gdi32.dll")]
    private static extern uint GetPixel(nint hdc, int nXPos, int nYPos);

    private readonly Canvas _canvas;
    private readonly Border _previewBadge;
    private readonly Border _swatch;
    private readonly TextBlock _hexLabel;

    public Color? PickedColor { get; private set; }
    private Color _currentColor = Colors.White;

    public ScreenColorPickerWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Topmost = true;
        ShowInTaskbar = false;
        Cursor = Cursors.Cross;
        Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)); // invisible hit-testable overlay

        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;

        _canvas = new Canvas();

        _swatch = new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(4),
            BorderBrush = Brushes.White,
            BorderThickness = new Thickness(1.5),
            Margin = new Thickness(0, 0, 8, 0)
        };
        _hexLabel = new TextBlock
        {
            Text = "#FFFFFF",
            Foreground = Brushes.White,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(_swatch);
        row.Children.Add(_hexLabel);

        _previewBadge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(230, 28, 28, 32)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(120, 120, 130)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 5, 10, 5),
            Child = row,
            IsHitTestVisible = false
        };
        _canvas.Children.Add(_previewBadge);
        Content = _canvas;

        MouseMove += OnOverlayMouseMove;
        MouseLeftButtonDown += (_, _) =>
        {
            SampleUnderCursor();
            PickedColor = _currentColor;
            DialogResult = true;
            Close();
        };
        MouseRightButtonDown += (_, _) =>
        {
            DialogResult = false;
            Close();
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                DialogResult = false;
                Close();
            }
        };
        Loaded += (_, _) => SampleAndPositionBadge(Mouse.GetPosition(this));
    }

    private void OnOverlayMouseMove(object sender, MouseEventArgs e)
    {
        SampleAndPositionBadge(e.GetPosition(this));
    }

    private void SampleAndPositionBadge(Point localPos)
    {
        SampleUnderCursor();
        _swatch.Background = new SolidColorBrush(_currentColor);
        _hexLabel.Text = $"#{_currentColor.R:X2}{_currentColor.G:X2}{_currentColor.B:X2}";

        double x = localPos.X + 18;
        double y = localPos.Y + 18;
        if (x + 130 > Width) x = localPos.X - 135;
        if (y + 42 > Height) y = localPos.Y - 46;
        Canvas.SetLeft(_previewBadge, x);
        Canvas.SetTop(_previewBadge, y);
    }

    private void SampleUnderCursor()
    {
        if (!GetCursorPos(out var pt)) return;
        nint hdc = GetDC(nint.Zero);
        if (hdc == nint.Zero) return;
        try
        {
            uint pixel = GetPixel(hdc, pt.X, pt.Y);
            if (pixel != 0xFFFFFFFFu)
            {
                byte r = (byte)(pixel & 0xFF);
                byte g = (byte)((pixel >> 8) & 0xFF);
                byte b = (byte)((pixel >> 16) & 0xFF);
                _currentColor = Color.FromRgb(r, g, b);
            }
        }
        finally
        {
            ReleaseDC(nint.Zero, hdc);
        }
    }
}
