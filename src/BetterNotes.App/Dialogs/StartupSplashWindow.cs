using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace BetterNotes.App.Dialogs;

/// <summary>
/// Live, hardware-accelerated WPF startup splash screen matching Assets/SplashScreen.png
/// with a real smoothly animated progress bar and live status text (e.g. loading/downloading
/// the last-opened notebook before showing MainWindow).
/// </summary>
public sealed class StartupSplashWindow : Window
{
    private const double TrackWidth = 340.0;
    private readonly Border _fillBar;
    private readonly TextBlock _statusText;
    private readonly DispatcherTimer _creepTimer;
    private double _targetFraction = 0.08;
    private double _displayFraction = 0.08;
    private double _maxCreepFraction = 0.25;

    public StartupSplashWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Width = 540;
        Height = 300;

        var outerGrid = new Grid { Margin = new Thickness(18) };

        var card = new Border
        {
            CornerRadius = new CornerRadius(18),
            BorderBrush = new SolidColorBrush(Color.FromRgb(108, 92, 165)),
            BorderThickness = new Thickness(1.2),
            Effect = new DropShadowEffect
            {
                BlurRadius = 24,
                ShadowDepth = 6,
                Opacity = 0.55,
                Color = Colors.Black
            }
        };

        var bgBrush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1)
        };
        bgBrush.GradientStops.Add(new GradientStop(Color.FromRgb(30, 25, 52), 0.0));
        bgBrush.GradientStops.Add(new GradientStop(Color.FromRgb(20, 20, 32), 0.55));
        bgBrush.GradientStops.Add(new GradientStop(Color.FromRgb(20, 28, 46), 1.0));
        card.Background = bgBrush;

        var layout = new Grid { Margin = new Thickness(34, 28, 34, 24) };
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Header: App icon + BetterNotes title & subtitle
        var headerRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        try
        {
            var iconUri = new Uri("pack://application:,,,/Assets/BetterNotes.ico");
            var decoder = BitmapDecoder.Create(
                iconUri,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
            BitmapSource? bestFrame = decoder.Frames
                .OrderByDescending(f => f.PixelWidth)
                .ThenByDescending(f => f.Format.BitsPerPixel)
                .FirstOrDefault();

            var iconImg = new Image
            {
                Source = bestFrame ?? new BitmapImage(iconUri),
                Width = 72,
                Height = 72,
                Margin = new Thickness(0, 0, 20, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Stretch = Stretch.Uniform,
                SnapsToDevicePixels = true
            };
            RenderOptions.SetBitmapScalingMode(iconImg, BitmapScalingMode.HighQuality);
            headerRow.Children.Add(iconImg);
        }
        catch { }

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new TextBlock
        {
            Text = "BetterNotes",
            FontSize = 32,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
            Margin = new Thickness(0, 0, 0, 2)
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = "Infinite Ink & PDF Workspace",
            FontSize = 14,
            Foreground = new SolidColorBrush(Color.FromRgb(164, 170, 188))
        });
        headerRow.Children.Add(titleStack);
        Grid.SetRow(headerRow, 0);
        layout.Children.Add(headerRow);

        // Animated rainbow progress bar (exact match to SplashScreen.png palette)
        var track = new Border
        {
            Width = TrackWidth,
            Height = 6,
            CornerRadius = new CornerRadius(3),
            Background = new SolidColorBrush(Color.FromRgb(76, 80, 96)),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 14, 0, 12),
            ClipToBounds = true
        };

        var fillGradient = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.5),
            EndPoint = new Point(1, 0.5)
        };
        fillGradient.GradientStops.Add(new GradientStop(Color.FromRgb(147, 51, 234), 0.0));
        fillGradient.GradientStops.Add(new GradientStop(Color.FromRgb(59, 130, 246), 0.35));
        fillGradient.GradientStops.Add(new GradientStop(Color.FromRgb(16, 185, 129), 0.70));
        fillGradient.GradientStops.Add(new GradientStop(Color.FromRgb(245, 158, 11), 1.0));

        _fillBar = new Border
        {
            Width = TrackWidth * _displayFraction,
            Height = 6,
            CornerRadius = new CornerRadius(3),
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = fillGradient
        };

        track.Child = _fillBar;
        Grid.SetRow(track, 1);
        layout.Children.Add(track);

        // Live status label
        _statusText = new TextBlock
        {
            Text = "Starting workspace...",
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.FromRgb(176, 182, 198)),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 420
        };
        Grid.SetRow(_statusText, 2);
        layout.Children.Add(_statusText);

        card.Child = layout;
        outerGrid.Children.Add(card);
        Content = outerGrid;

        // Smooth 60 FPS animation tick so the bar glides continuously and gently creeps during OneDrive downloads
        _creepTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(25)
        };
        _creepTimer.Tick += (_, _) =>
        {
            if (_displayFraction < _targetFraction)
            {
                _displayFraction += (_targetFraction - _displayFraction) * 0.22;
                if (_targetFraction - _displayFraction < 0.003) _displayFraction = _targetFraction;
            }
            else if (_displayFraction < _maxCreepFraction)
            {
                // Gentle asymptotic creep while a long stage (e.g. OneDrive download) is in progress
                _displayFraction += (_maxCreepFraction - _displayFraction) * 0.012;
            }
            _fillBar.Width = Math.Max(8.0, TrackWidth * Math.Clamp(_displayFraction, 0.02, 1.0));
        };
        _creepTimer.Start();

        Closed += (_, _) => _creepTimer.Stop();
    }

    public void SetProgress(double fraction, string status, double? creepCeiling = null)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => SetProgress(fraction, status, creepCeiling), DispatcherPriority.Render);
            return;
        }

        double clamped = Math.Clamp(fraction, 0.02, 1.0);
        if (clamped > _targetFraction)
        {
            _targetFraction = clamped;
        }
        double ceilingUpper = Math.Max(_targetFraction, 0.96);
        double desiredCreep = creepCeiling ?? Math.Min(0.94, _targetFraction + 0.16);
        _maxCreepFraction = Math.Clamp(desiredCreep, _targetFraction, Math.Min(1.0, ceilingUpper));

        if (!string.IsNullOrWhiteSpace(status))
        {
            _statusText.Text = status;
        }

        if (clamped >= 0.999)
        {
            _displayFraction = 1.0;
            _fillBar.Width = TrackWidth;
        }
    }
}
