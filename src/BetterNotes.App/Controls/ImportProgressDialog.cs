using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace BetterNotes.App.Controls;

/// <summary>
/// Theme-aware live progress dialog shown while parsing or importing large .one, .onepkg, or .notes notebooks
/// so the UI stays responsive and the user sees real-time progress.
/// </summary>
public sealed class ImportProgressDialog : Window
{
    private readonly TextBlock _txtTitle;
    private readonly TextBlock _txtStatus;
    private readonly TextBlock _txtPercent;
    private readonly ProgressBar _progressBar;

    public ImportProgressDialog(Window owner, string title, string initialStatus)
    {
        Owner = owner;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        var outer = new Border
        {
            Padding = new Thickness(18),
            Background = Brushes.Transparent
        };

        var card = new Border
        {
            Width = 420,
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(22, 18, 22, 20),
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 26,
                ShadowDepth = 6,
                Opacity = 0.35
            }
        };
        card.SetResourceReference(Border.BackgroundProperty, "BgCardDark");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderDark");

        var stack = new StackPanel();

        _txtTitle = new TextBlock
        {
            Text = title,
            FontSize = 15.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6)
        };
        _txtTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        stack.Children.Add(_txtTitle);

        var statusRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        _txtPercent = new TextBlock
        {
            Text = string.Empty,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
        _txtPercent.SetResourceReference(TextBlock.ForegroundProperty, "OneNotePurple");
        DockPanel.SetDock(_txtPercent, Dock.Right);

        _txtStatus = new TextBlock
        {
            Text = initialStatus,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        _txtStatus.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");

        statusRow.Children.Add(_txtPercent);
        statusRow.Children.Add(_txtStatus);
        stack.Children.Add(statusRow);

        _progressBar = new ProgressBar
        {
            Height = 8,
            Minimum = 0,
            Maximum = 100,
            IsIndeterminate = true,
            BorderThickness = new Thickness(0)
        };
        _progressBar.SetResourceReference(ProgressBar.BackgroundProperty, "BgInputDark");
        _progressBar.SetResourceReference(ProgressBar.ForegroundProperty, "OneNotePurple");
        stack.Children.Add(_progressBar);

        card.Child = stack;
        outer.Child = card;
        Content = outer;
    }

    public void SetIndeterminate(string status)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => SetIndeterminate(status));
            return;
        }
        _progressBar.IsIndeterminate = true;
        _txtStatus.Text = status;
        _txtPercent.Text = string.Empty;
    }

    public void UpdateProgress(int current, int total, string status)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => UpdateProgress(current, total, status));
            return;
        }

        if (total <= 0)
        {
            _progressBar.IsIndeterminate = true;
            _txtPercent.Text = string.Empty;
        }
        else
        {
            _progressBar.IsIndeterminate = false;
            double pct = Math.Clamp((current * 100.0) / total, 0.0, 100.0);
            _progressBar.Value = pct;
            _txtPercent.Text = $"{(int)Math.Round(pct)}%";
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            _txtStatus.Text = status;
        }
    }
}
