using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using BetterNotes.App.Services;

namespace BetterNotes.App.Dialogs;

/// <summary>
/// Modern, theme-matched GitHub Update dialog displaying formatted release notes ("What's New"),
/// live download progress (MB / %), cancellation support, and one-click Install &amp; Restart.
/// </summary>
public sealed class UpdateAvailableDialog : Window
{
    private readonly GitHubUpdateService.UpdateCheckResult _check;
    private readonly bool _isInstallerUpgrade;

    private CancellationTokenSource? _downloadCts;
    private bool _isDownloading;
    private bool _downloadCompleted;

    private StackPanel _progressPanel = null!;
    private TextBlock _txtProgressStatus = null!;
    private TextBlock _txtProgressNumbers = null!;
    private Border _progressTrack = null!;
    private Border _progressFill = null!;
    private Button _btnPrimary = null!;
    private Button _btnSecondary = null!;
    private Button _btnClose = null!;

    public string? DownloadedExePath { get; private set; }
    public bool DownloadedIsInstaller => _isInstallerUpgrade;
    public bool ShouldInstallAndRestart { get; private set; }

    public UpdateAvailableDialog(Window? owner, GitHubUpdateService.UpdateCheckResult check)
    {
        Owner = owner;
        _check = check;
        _isInstallerUpgrade = GitHubUpdateService.IsInstalledApp() &&
            check.SetupExeAsset != null &&
            check.AppExeAsset != null &&
            string.Equals(check.AppExeAsset.Name, check.SetupExeAsset.Name, StringComparison.OrdinalIgnoreCase);

        Title = $"BetterNotes {check.LatestTag} Update";
        WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        SizeToContent = SizeToContent.WidthAndHeight;

        BuildUi();

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && !_isDownloading)
            {
                DialogResult = false;
                Close();
                e.Handled = true;
            }
        };
    }

    private void BuildUi()
    {
        var outer = new Border { Padding = new Thickness(18), Background = Brushes.Transparent };
        var card = new Border
        {
            Width = 500,
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 28,
                ShadowDepth = 6,
                Opacity = 0.45
            }
        };
        card.SetResourceReference(Border.BackgroundProperty, "BgCardDark");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderDark");

        var root = new StackPanel();

        // ==================== HEADER ====================
        var header = new Border
        {
            CornerRadius = new CornerRadius(13, 13, 0, 0),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(18, 15, 14, 15),
            Cursor = Cursors.SizeAll
        };
        header.SetResourceReference(Border.BackgroundProperty, "BgPagesPane");
        header.SetResourceReference(Border.BorderBrushProperty, "BorderDark");
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                try { DragMove(); } catch { }
            }
        };

        var headerDock = new DockPanel { LastChildFill = true };

        _btnClose = new Button
        {
            Content = "✕",
            Width = 28,
            Height = 28,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            FontSize = 12,
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Top,
            ToolTip = "Close"
        };
        _btnClose.SetResourceReference(Button.ForegroundProperty, "TextMutedDark");
        _btnClose.Click += (_, _) =>
        {
            if (_isDownloading)
            {
                _downloadCts?.Cancel();
                return;
            }
            DialogResult = false;
            Close();
        };
        DockPanel.SetDock(_btnClose, Dock.Right);

        var iconBadge = new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(0, 0, 14, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = "✦",
                FontSize = 20,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        iconBadge.Background = new LinearGradientBrush(
            Color.FromRgb(124, 58, 237),
            Color.FromRgb(168, 85, 247),
            new Point(0, 0),
            new Point(1, 1));
        DockPanel.SetDock(iconBadge, Dock.Left);

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleText = new TextBlock
        {
            Text = "Update Available",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold
        };
        titleText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");

        var versionRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 4, 0, 0)
        };

        var versionPill = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(0, 0, 8, 0)
        };
        versionPill.SetResourceReference(Border.BackgroundProperty, "AccentOutlineBg");
        var versionPillText = new TextBlock
        {
            Text = $"{GitHubUpdateService.GetCurrentVersionDisplay()}  →  {_check.LatestTag}",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold
        };
        versionPillText.SetResourceReference(TextBlock.ForegroundProperty, "OneNotePurple");
        versionPill.Child = versionPillText;
        versionRow.Children.Add(versionPill);

        if (_check.AppExeAsset != null)
        {
            double sizeMb = _check.AppExeAsset.SizeBytes / (1024.0 * 1024.0);
            string kindLabel = _isInstallerUpgrade ? "Installer" : "Portable";
            var sizeText = new TextBlock
            {
                Text = $"{sizeMb:0.0} MB · {kindLabel}",
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            sizeText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
            versionRow.Children.Add(sizeText);
        }

        titleStack.Children.Add(titleText);
        titleStack.Children.Add(versionRow);

        headerDock.Children.Add(_btnClose);
        headerDock.Children.Add(iconBadge);
        headerDock.Children.Add(titleStack);
        header.Child = headerDock;
        root.Children.Add(header);

        // ==================== WHAT'S NEW BODY ====================
        var bodyStack = new StackPanel { Margin = new Thickness(18, 14, 18, 14) };

        var whatsNewLabel = new TextBlock
        {
            Text = $"What's new in {_check.LatestTag}",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8)
        };
        whatsNewLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        bodyStack.Children.Add(whatsNewLabel);

        var notesBox = new Border
        {
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 12, 10),
            MaxHeight = 220
        };
        notesBox.SetResourceReference(Border.BackgroundProperty, "BgInputDark");
        notesBox.SetResourceReference(Border.BorderBrushProperty, "BorderDark");

        var notesStack = BuildFormattedReleaseNotes(_check.ReleaseNotes);
        notesBox.Child = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = notesStack
        };
        bodyStack.Children.Add(notesBox);

        // ==================== LIVE DOWNLOAD PROGRESS ====================
        _progressPanel = new StackPanel
        {
            Margin = new Thickness(0, 14, 0, 0),
            Visibility = Visibility.Collapsed
        };

        var progHeader = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 6) };
        _txtProgressNumbers = new TextBlock
        {
            Text = "0%",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        _txtProgressNumbers.SetResourceReference(TextBlock.ForegroundProperty, "OneNotePurple");
        DockPanel.SetDock(_txtProgressNumbers, Dock.Right);

        _txtProgressStatus = new TextBlock
        {
            Text = "Preparing download...",
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        _txtProgressStatus.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");

        progHeader.Children.Add(_txtProgressNumbers);
        progHeader.Children.Add(_txtProgressStatus);

        _progressTrack = new Border
        {
            Height = 7,
            CornerRadius = new CornerRadius(3.5),
            ClipToBounds = true
        };
        _progressTrack.SetResourceReference(Border.BackgroundProperty, "BgInputDark");

        _progressFill = new Border
        {
            Height = 7,
            Width = 0,
            HorizontalAlignment = HorizontalAlignment.Left,
            CornerRadius = new CornerRadius(3.5),
            Background = new LinearGradientBrush(
                Color.FromRgb(124, 58, 237),
                Color.FromRgb(168, 85, 247),
                new Point(0, 0),
                new Point(1, 0))
        };
        _progressTrack.Child = _progressFill;

        _progressPanel.Children.Add(progHeader);
        _progressPanel.Children.Add(_progressTrack);
        bodyStack.Children.Add(_progressPanel);

        root.Children.Add(bodyStack);

        // ==================== FOOTER ACTIONS ====================
        var footer = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(18, 12, 18, 14)
        };
        footer.SetResourceReference(Border.BorderBrushProperty, "BorderDark");

        var btnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        _btnSecondary = new Button
        {
            Content = "Later",
            MinWidth = 88,
            Height = 34,
            Padding = new Thickness(14, 0, 14, 0),
            Margin = new Thickness(0, 0, 10, 0),
            FontSize = 12.5,
            Cursor = Cursors.Hand
        };
        _btnSecondary.SetResourceReference(Button.BackgroundProperty, "BgInputDark");
        _btnSecondary.SetResourceReference(Button.ForegroundProperty, "TextPrimaryDark");
        _btnSecondary.SetResourceReference(Button.BorderBrushProperty, "BorderDark");
        _btnSecondary.Click += (_, _) =>
        {
            if (_isDownloading)
            {
                _downloadCts?.Cancel();
                return;
            }
            DialogResult = false;
            Close();
        };

        _btnPrimary = new Button
        {
            Content = "Download Update",
            MinWidth = 148,
            Height = 34,
            Padding = new Thickness(16, 0, 16, 0),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(0)
        };
        ApplyPrimaryButtonTemplate(_btnPrimary);
        _btnPrimary.Click += async (_, _) => await OnPrimaryButtonClickAsync();

        btnRow.Children.Add(_btnSecondary);
        btnRow.Children.Add(_btnPrimary);
        footer.Child = btnRow;
        root.Children.Add(footer);

        card.Child = root;
        outer.Child = card;
        Content = outer;
    }

    private async Task OnPrimaryButtonClickAsync()
    {
        if (_downloadCompleted && !string.IsNullOrWhiteSpace(DownloadedExePath))
        {
            ShouldInstallAndRestart = true;
            DialogResult = true;
            Close();
            return;
        }

        if (_isDownloading || _check.AppExeAsset == null) return;

        _isDownloading = true;
        _downloadCts = new CancellationTokenSource();
        _progressPanel.Visibility = Visibility.Visible;
        _btnPrimary.IsEnabled = false;
        _btnPrimary.Content = "Downloading...";
        _btnSecondary.Content = "Cancel";
        _txtProgressStatus.Text = $"Downloading {_check.AppExeAsset.Name}...";
        _txtProgressNumbers.Text = "0%";
        SetProgressFraction(0.0);

        var progress = new Progress<(long BytesRead, long TotalBytes)>(p =>
        {
            double frac = p.TotalBytes > 0 ? Math.Clamp((double)p.BytesRead / p.TotalBytes, 0.0, 1.0) : 0.0;
            SetProgressFraction(frac);
            double readMb = p.BytesRead / (1024.0 * 1024.0);
            if (p.TotalBytes > 0)
            {
                double totalMb = p.TotalBytes / (1024.0 * 1024.0);
                _txtProgressNumbers.Text = $"{readMb:0.0} / {totalMb:0.0} MB ({frac * 100.0:0}%)";
            }
            else
            {
                _txtProgressNumbers.Text = $"{readMb:0.0} MB";
            }
        });

        try
        {
            string exeDest = GitHubUpdateService.ResolveAppUpdateDownloadPath(_check.AppExeAsset, _isInstallerUpgrade);
            DownloadedExePath = await GitHubUpdateService.DownloadFileAsync(
                _check.AppExeAsset,
                exeDest,
                progress,
                _downloadCts.Token);

            _isDownloading = false;
            _downloadCompleted = true;
            SetProgressFraction(1.0);
            _txtProgressStatus.Text = _isInstallerUpgrade
                ? "Download complete! Ready to install and restart BetterNotes."
                : $"Download complete! Saved to {Path.GetFileName(DownloadedExePath)}.";
            _txtProgressStatus.Foreground = new SolidColorBrush(Color.FromRgb(16, 185, 129));
            _txtProgressNumbers.Text = "100%";
            _btnPrimary.IsEnabled = true;
            _btnPrimary.Content = _isInstallerUpgrade ? "Install & Restart" : "Launch New Version";
            _btnSecondary.Content = "Later";
        }
        catch (OperationCanceledException)
        {
            _isDownloading = false;
            _txtProgressStatus.Text = "Download cancelled.";
            _txtProgressNumbers.Text = "";
            SetProgressFraction(0.0);
            _btnPrimary.IsEnabled = true;
            _btnPrimary.Content = "Download Update";
            _btnSecondary.Content = "Later";
        }
        catch (Exception ex)
        {
            _isDownloading = false;
            _txtProgressStatus.Text = $"Download failed: {ex.Message}";
            _txtProgressStatus.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
            _txtProgressNumbers.Text = "";
            _btnPrimary.IsEnabled = true;
            _btnPrimary.Content = "Retry Download";
            _btnSecondary.Content = "Close";
        }
        finally
        {
            _downloadCts?.Dispose();
            _downloadCts = null;
        }
    }

    private void SetProgressFraction(double fraction)
    {
        double clamped = Math.Clamp(fraction, 0.0, 1.0);
        double trackW = _progressTrack.ActualWidth > 10 ? _progressTrack.ActualWidth : 464.0;
        _progressFill.Width = trackW * clamped;
    }

    private static StackPanel BuildFormattedReleaseNotes(string? rawNotes)
    {
        var panel = new StackPanel();
        if (string.IsNullOrWhiteSpace(rawNotes))
        {
            var fallback = new TextBlock
            {
                Text = "Includes performance improvements, new features, and bug fixes.",
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap
            };
            fallback.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
            panel.Children.Add(fallback);
            return panel;
        }

        string[] lines = rawNotes.Replace("\r\n", "\n").Split('\n');
        bool addedAny = false;

        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            // Stop before the "### Downloads" boilerplate section since our dialog already handles downloading
            if (line.StartsWith("### Download", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("## Download", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            // Skip redundant top-level "## What's New" header since our dialog already displays it
            if (line.StartsWith("## What's New", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("# What's New", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (line.StartsWith("### ") || line.StartsWith("## "))
            {
                string heading = line.TrimStart('#', ' ');
                var hBlock = new TextBlock
                {
                    Text = heading,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, addedAny ? 8 : 0, 0, 3),
                    TextWrapping = TextWrapping.Wrap
                };
                hBlock.SetResourceReference(TextBlock.ForegroundProperty, "OneNotePurple");
                panel.Children.Add(hBlock);
                addedAny = true;
                continue;
            }

            bool isBullet = line.StartsWith("- ") || line.StartsWith("* ") || line.StartsWith("• ");
            string content = isBullet ? line[2..].Trim() : line;

            var tb = new TextBlock
            {
                FontSize = 12.2,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 18.5,
                Margin = new Thickness(isBullet ? 4 : 0, 2, 0, 4)
            };
            tb.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");

            if (isBullet)
            {
                var bulletRun = new Run("•  ") { FontWeight = FontWeights.Bold };
                bulletRun.SetResourceReference(Run.ForegroundProperty, "OneNotePurple");
                tb.Inlines.Add(bulletRun);
            }

            AppendFormattedMarkdownInlines(tb, content);
            panel.Children.Add(tb);
            addedAny = true;
        }

        if (!addedAny)
        {
            var fallback = new TextBlock
            {
                Text = "Includes performance improvements, new features, and bug fixes.",
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap
            };
            fallback.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
            panel.Children.Add(fallback);
        }

        return panel;
    }

    private static void AppendFormattedMarkdownInlines(TextBlock tb, string text)
    {
        int i = 0;
        while (i < text.Length)
        {
            int boldStart = text.IndexOf("**", i, StringComparison.Ordinal);
            if (boldStart < 0)
            {
                tb.Inlines.Add(new Run(text[i..].Replace("`", "")));
                break;
            }

            if (boldStart > i)
            {
                tb.Inlines.Add(new Run(text[i..boldStart].Replace("`", "")));
            }

            int boldEnd = text.IndexOf("**", boldStart + 2, StringComparison.Ordinal);
            if (boldEnd < 0)
            {
                tb.Inlines.Add(new Run(text[boldStart..].Replace("`", "")));
                break;
            }

            string boldText = text[(boldStart + 2)..boldEnd].Replace("`", "");
            tb.Inlines.Add(new Run(boldText) { FontWeight = FontWeights.SemiBold });
            i = boldEnd + 2;
        }
    }

    private static void ApplyPrimaryButtonTemplate(Button btn)
    {
        var normalBg = new SolidColorBrush(Color.FromRgb(124, 58, 237));
        var hoverBg = new SolidColorBrush(Color.FromRgb(139, 92, 246));
        var pressedBg = new SolidColorBrush(Color.FromRgb(109, 40, 217));
        var disabledBg = new SolidColorBrush(Color.FromRgb(82, 82, 91));

        var template = new ControlTemplate(typeof(Button));
        var bdFactory = new FrameworkElementFactory(typeof(Border), "bd");
        bdFactory.SetValue(Border.BackgroundProperty, normalBg);
        bdFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        bdFactory.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding("Padding")
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent)
        });

        var cpFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        cpFactory.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cpFactory.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        bdFactory.AppendChild(cpFactory);
        template.VisualTree = bdFactory;

        var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, hoverBg, "bd"));
        template.Triggers.Add(hoverTrigger);

        var pressTrigger = new Trigger { Property = System.Windows.Controls.Primitives.ButtonBase.IsPressedProperty, Value = true };
        pressTrigger.Setters.Add(new Setter(Border.BackgroundProperty, pressedBg, "bd"));
        template.Triggers.Add(pressTrigger);

        var disabledTrigger = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabledTrigger.Setters.Add(new Setter(Border.BackgroundProperty, disabledBg, "bd"));
        template.Triggers.Add(disabledTrigger);

        btn.Template = template;
    }
}
