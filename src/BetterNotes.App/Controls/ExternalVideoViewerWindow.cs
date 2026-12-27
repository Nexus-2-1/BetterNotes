using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using BetterNotes.App.Services;

namespace BetterNotes.App.Controls;

public static class YouTubeUrlHelper
{
    private static readonly Regex IdRegex = new(
        @"(?:youtube\.com/(?:watch\?(?:.*&)?v=|embed/|shorts/|live/)|youtu\.be/)([A-Za-z0-9_-]{11})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool TryExtractVideoId(string? url, out string videoId)
    {
        videoId = string.Empty;
        if (string.IsNullOrWhiteSpace(url)) return false;
        var m = IdRegex.Match(url.Trim());
        if (!m.Success) return false;
        videoId = m.Groups[1].Value;
        return true;
    }

    public static string GetEmbedUrl(string videoId)
        => $"https://www.youtube.com/embed/{videoId}?rel=0&modestbranding=1";

    public static string GetWatchUrl(string videoId)
        => $"https://www.youtube.com/watch?v={videoId}";

    public static string GetThumbnailUrl(string videoId)
        => $"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg";

    private static Task<Microsoft.Web.WebView2.Core.CoreWebView2Environment>? _sharedEnvTask;
    private const string VirtualHostName = "player.betternotes.local";

    public static Task<Microsoft.Web.WebView2.Core.CoreWebView2Environment> GetSharedWebView2EnvironmentAsync()
    {
        if (_sharedEnvTask == null)
        {
            string userDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BetterNotes",
                "WebView2Cache");
            Directory.CreateDirectory(userDataDir);
            _sharedEnvTask = Microsoft.Web.WebView2.Core.CoreWebView2Environment.CreateAsync(null, userDataDir);
        }
        return _sharedEnvTask;
    }

    /// <summary>
    /// Configures a local HTTPS virtual host hosting a clean YouTube iframe player wrapper
    /// with referrerpolicy="strict-origin-when-cross-origin" so YouTube always receives a valid
    /// HTTPS Referer header and NEVER fails with Error 153.
    /// </summary>
    public static async Task NavigateYouTubeAsync(Microsoft.Web.WebView2.Wpf.WebView2 webView, string urlOrVideoId)
    {
        var env = await GetSharedWebView2EnvironmentAsync();
        await webView.EnsureCoreWebView2Async(env);
        var core = webView.CoreWebView2;
        if (core == null) return;

        if (TryExtractVideoId(urlOrVideoId, out string vidId))
        {
            string hostDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BetterNotes",
                "WebView2Player");
            Directory.CreateDirectory(hostDir);
            string htmlPath = Path.Combine(hostDir, "yt.html");
            const string playerHtml = """
<!DOCTYPE html>
<html>
<head>
  <meta charset="utf-8" />
  <meta name="referrer" content="strict-origin-when-cross-origin" />
  <style>
    html, body { margin: 0; padding: 0; width: 100%; height: 100%; background: #000; overflow: hidden; }
    iframe { width: 100%; height: 100%; border: 0; display: block; }
  </style>
</head>
<body>
  <iframe id="yt" referrerpolicy="strict-origin-when-cross-origin"
          allow="accelerometer; autoplay; clipboard-write; encrypted-media; gyroscope; picture-in-picture; web-share; fullscreen"
          allowfullscreen></iframe>
  <script>
    const p = new URLSearchParams(location.search);
    const v = p.get('v') || '';
    if (v) {
      document.getElementById('yt').src = 'https://www.youtube.com/embed/' + encodeURIComponent(v) + '?rel=0&playsinline=1&origin=' + encodeURIComponent(location.origin);
    }
  </script>
</body>
</html>
""";
            if (!File.Exists(htmlPath) || File.ReadAllText(htmlPath) != playerHtml)
            {
                File.WriteAllText(htmlPath, playerHtml);
            }

            core.SetVirtualHostNameToFolderMapping(
                VirtualHostName,
                hostDir,
                Microsoft.Web.WebView2.Core.CoreWebView2HostResourceAccessKind.Allow);

            string target = $"https://{VirtualHostName}/yt.html?v={Uri.EscapeDataString(vidId)}";
            if (!string.Equals(core.Source, target, StringComparison.OrdinalIgnoreCase))
            {
                core.Navigate(target);
            }
        }
        else
        {
            core.Navigate(urlOrVideoId);
        }
    }
}

/// <summary>
/// Floating, resizable, always-on-top toggleable External Video Viewer for YouTube links
/// and popped-out local video files, allowing users to watch lectures while taking notes.
/// </summary>
public sealed class ExternalVideoViewerWindow : Window
{
    private readonly string _urlOrPath;
    private readonly bool _isLocalFile;
    private readonly MediaElement? _localMedia;
    private readonly DispatcherTimer? _seekTimer;
    private bool _localPlaying;

    public ExternalVideoViewerWindow(string title, string urlOrPath, bool isLocalFile = false)
    {
        _urlOrPath = urlOrPath;
        _isLocalFile = isLocalFile;

        Title = string.IsNullOrWhiteSpace(title) ? "Video Viewer" : $"{title} — BetterNotes Video Viewer";
        Width = 760;
        Height = 490;
        MinWidth = 420;
        MinHeight = 280;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SetResourceReference(BackgroundProperty, "BgCardDark");
        SetResourceReference(ForegroundProperty, "TextPrimaryDark");

        var root = new DockPanel();

        // Top toolbar: title + Always on Top pin + Open in Browser
        var topBar = new Border
        {
            Padding = new Thickness(12, 8, 12, 8),
            BorderThickness = new Thickness(0, 0, 0, 1)
        };
        topBar.SetResourceReference(Border.BackgroundProperty, "BgRibbon");
        topBar.SetResourceReference(Border.BorderBrushProperty, "BorderDark");

        var barDock = new DockPanel();

        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var chkPin = new CheckBox
        {
            Content = "📌 Always on Top",
            IsChecked = true,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            FontSize = 12
        };
        chkPin.SetResourceReference(CheckBox.ForegroundProperty, "TextPrimaryDark");
        chkPin.Checked += (_, _) => Topmost = true;
        chkPin.Unchecked += (_, _) => Topmost = false;
        rightBtns.Children.Add(chkPin);

        if (!_isLocalFile)
        {
            var btnBrowser = new Button
            {
                Content = "🌐 Open in Browser",
                Style = (Style)Application.Current.FindResource("RibbonToolButtonStyle"),
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 12
            };
            btnBrowser.Click += (_, _) =>
            {
                try
                {
                    Process.Start(new ProcessStartInfo(_urlOrPath) { UseShellExecute = true });
                }
                catch { }
            };
            rightBtns.Children.Add(btnBrowser);
        }

        DockPanel.SetDock(rightBtns, Dock.Right);
        barDock.Children.Add(rightBtns);

        var lblTitle = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(title) ? _urlOrPath : title,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        lblTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        barDock.Children.Add(lblTitle);

        topBar.Child = barDock;
        DockPanel.SetDock(topBar, Dock.Top);
        root.Children.Add(topBar);

        if (_isLocalFile && File.Exists(_urlOrPath))
        {
            var mediaGrid = new DockPanel { Background = Brushes.Black };
            var controlsBar = new Border
            {
                Padding = new Thickness(12, 8, 12, 8),
                Background = new SolidColorBrush(Color.FromRgb(22, 22, 28))
            };
            var ctrlDock = new DockPanel();
            var btnPlay = new Button
            {
                Content = "⏸ Pause",
                Style = (Style)Application.Current.FindResource("RibbonToolButtonStyle"),
                Padding = new Thickness(12, 4, 12, 4),
                Margin = new Thickness(0, 0, 10, 0)
            };
            var lblTime = new TextBlock
            {
                Text = "00:00 / 00:00",
                Foreground = Brushes.White,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0)
            };
            var slider = new Slider
            {
                Minimum = 0,
                Maximum = 100,
                VerticalAlignment = VerticalAlignment.Center
            };

            DockPanel.SetDock(btnPlay, Dock.Left);
            DockPanel.SetDock(lblTime, Dock.Right);
            ctrlDock.Children.Add(btnPlay);
            ctrlDock.Children.Add(lblTime);
            ctrlDock.Children.Add(slider);
            controlsBar.Child = ctrlDock;

            DockPanel.SetDock(controlsBar, Dock.Bottom);
            mediaGrid.Children.Add(controlsBar);

            _localMedia = new MediaElement
            {
                LoadedBehavior = MediaState.Manual,
                UnloadedBehavior = MediaState.Stop,
                Stretch = Stretch.Uniform,
                Source = new Uri(_urlOrPath, UriKind.Absolute)
            };
            mediaGrid.Children.Add(_localMedia);
            root.Children.Add(mediaGrid);

            bool draggingSlider = false;
            slider.PreviewMouseLeftButtonDown += (_, _) => draggingSlider = true;
            slider.PreviewMouseLeftButtonUp += (_, _) =>
            {
                draggingSlider = false;
                if (_localMedia.NaturalDuration.HasTimeSpan)
                {
                    _localMedia.Position = TimeSpan.FromSeconds(slider.Value);
                }
            };

            btnPlay.Click += (_, _) =>
            {
                if (_localPlaying)
                {
                    _localMedia.Pause();
                    _localPlaying = false;
                    btnPlay.Content = "▶ Play";
                }
                else
                {
                    _localMedia.Play();
                    _localPlaying = true;
                    btnPlay.Content = "⏸ Pause";
                }
            };

            _seekTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _seekTimer.Tick += (_, _) =>
            {
                if (_localMedia.NaturalDuration.HasTimeSpan)
                {
                    double totalSec = _localMedia.NaturalDuration.TimeSpan.TotalSeconds;
                    slider.Maximum = Math.Max(1.0, totalSec);
                    if (!draggingSlider)
                    {
                        slider.Value = _localMedia.Position.TotalSeconds;
                    }
                    lblTime.Text = $"{_localMedia.Position:mm\\:ss} / {_localMedia.NaturalDuration.TimeSpan:mm\\:ss}";
                }
            };

            Loaded += (_, _) =>
            {
                _localMedia.Play();
                _localPlaying = true;
                _seekTimer.Start();
            };
            Closed += (_, _) =>
            {
                _seekTimer?.Stop();
                try { _localMedia.Stop(); _localMedia.Close(); } catch { }
            };
        }
        else
        {
            // YouTube / external web video viewer powered by Chromium WebView2 (avoids IE11/Error 153)
            string targetUrl = YouTubeUrlHelper.TryExtractVideoId(_urlOrPath, out string vidId)
                ? YouTubeUrlHelper.GetEmbedUrl(vidId)
                : _urlOrPath;

            var webView = new Microsoft.Web.WebView2.Wpf.WebView2
            {
                DefaultBackgroundColor = System.Drawing.Color.Black
            };
            root.Children.Add(webView);

            WindowStyle prevStyle = WindowStyle;
            WindowState prevState = WindowState;
            ResizeMode prevResize = ResizeMode;

            Loaded += async (_, _) =>
            {
                try
                {
                    await YouTubeUrlHelper.NavigateYouTubeAsync(webView, _urlOrPath);
                    if (webView.CoreWebView2 != null)
                    {
                        webView.CoreWebView2.ContainsFullScreenElementChanged += (_, _) =>
                        {
                            bool fs = webView.CoreWebView2.ContainsFullScreenElement;
                            if (fs)
                            {
                                prevStyle = WindowStyle;
                                prevState = WindowState;
                                prevResize = ResizeMode;
                                topBar.Visibility = Visibility.Collapsed;
                                WindowStyle = WindowStyle.None;
                                ResizeMode = ResizeMode.NoResize;
                                WindowState = WindowState.Maximized;
                            }
                            else
                            {
                                topBar.Visibility = Visibility.Visible;
                                WindowStyle = prevStyle;
                                ResizeMode = prevResize;
                                WindowState = prevState;
                            }
                        };
                    }
                }
                catch { }
            };
            Closed += (_, _) =>
            {
                try { webView.Dispose(); } catch { }
            };
        }

        Content = root;
        AppLocalization.TranslateVisualTree(this);
    }
}
