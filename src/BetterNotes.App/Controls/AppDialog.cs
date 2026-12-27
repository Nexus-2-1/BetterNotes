using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace BetterNotes.App.Controls;

public enum AppDialogTone
{
    Info,
    Warning,
    Danger,
    Error
}

/// <summary>
/// Modern, borderless, theme-matched confirmation and alert dialog replacing legacy Win32 MessageBox popups.
/// </summary>
public sealed class AppDialog : Window
{
    private AppDialog(
        Window? owner,
        string title,
        string message,
        AppDialogTone tone,
        string primaryButtonText,
        string? secondaryButtonText,
        string? detailText = null)
    {
        Owner = owner;
        WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        SizeToContent = SizeToContent.WidthAndHeight;

        var outerHost = new Border
        {
            Padding = new Thickness(18),
            Background = Brushes.Transparent
        };

        var card = new Border
        {
            Width = 420,
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 26,
                ShadowDepth = 6,
                Opacity = 0.42
            }
        };
        card.SetResourceReference(Border.BackgroundProperty, "BgCardDark");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderDark");

        card.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Left && e.OriginalSource is not Button)
            {
                try { DragMove(); } catch { }
            }
        };

        var rootStack = new StackPanel();

        // Content section
        var bodyGrid = new Grid { Margin = new Thickness(22, 22, 22, 18) };
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var iconBadge = BuildIconBadge(tone);
        iconBadge.VerticalAlignment = VerticalAlignment.Top;
        iconBadge.Margin = new Thickness(0, 2, 14, 0);
        Grid.SetColumn(iconBadge, 0);
        bodyGrid.Children.Add(iconBadge);

        var textStack = new StackPanel();
        var titleBlock = new TextBlock
        {
            Text = title,
            FontSize = 15.5,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6)
        };
        titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        textStack.Children.Add(titleBlock);

        var msgBlock = new TextBlock
        {
            Text = message,
            FontSize = 13,
            LineHeight = 19,
            TextWrapping = TextWrapping.Wrap
        };
        msgBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        textStack.Children.Add(msgBlock);

        if (!string.IsNullOrWhiteSpace(detailText))
        {
            var detailBorder = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 10, 0, 0),
                BorderThickness = new Thickness(1)
            };
            detailBorder.SetResourceReference(Border.BackgroundProperty, "BgInputDark");
            detailBorder.SetResourceReference(Border.BorderBrushProperty, "BorderDark");

            var detailBlock = new TextBlock
            {
                Text = detailText,
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                FontFamily = new FontFamily("Consolas, Segoe UI")
            };
            detailBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
            detailBorder.Child = detailBlock;
            textStack.Children.Add(detailBorder);
        }

        Grid.SetColumn(textStack, 1);
        bodyGrid.Children.Add(textStack);
        rootStack.Children.Add(bodyGrid);

        // Divider + Footer actions
        var divider = new Border { Height = 1 };
        divider.SetResourceReference(Border.BackgroundProperty, "BorderDark");
        rootStack.Children.Add(divider);

        var footer = new Border
        {
            Padding = new Thickness(20, 13, 20, 13),
            CornerRadius = new CornerRadius(0, 0, 12, 12)
        };
        footer.SetResourceReference(Border.BackgroundProperty, "BgPagesPane");

        var btnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        if (!string.IsNullOrWhiteSpace(secondaryButtonText))
        {
            var cancelBtn = CreateRoundedButton(
                secondaryButtonText,
                isPrimary: false,
                isDanger: false);
            cancelBtn.IsCancel = true;
            cancelBtn.Margin = new Thickness(0, 0, 10, 0);
            cancelBtn.Click += (_, _) =>
            {
                DialogResult = false;
                Close();
            };
            btnRow.Children.Add(cancelBtn);
        }

        var okBtn = CreateRoundedButton(
            primaryButtonText,
            isPrimary: true,
            isDanger: tone == AppDialogTone.Danger || tone == AppDialogTone.Error);
        okBtn.IsDefault = true;
        okBtn.Click += (_, _) =>
        {
            DialogResult = true;
            Close();
        };
        btnRow.Children.Add(okBtn);

        footer.Child = btnRow;
        rootStack.Children.Add(footer);

        card.Child = rootStack;
        outerHost.Child = card;
        Content = outerHost;

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                DialogResult = false;
                Close();
                e.Handled = true;
            }
        };
    }

    public static bool ConfirmDelete(
        Window? owner,
        string title,
        string message,
        string confirmLabel = "Delete",
        string? detailText = null)
    {
        var dlg = new AppDialog(owner, title, message, AppDialogTone.Danger, confirmLabel, "Cancel", detailText);
        return dlg.ShowDialog() == true;
    }

    public static void ShowInfo(Window? owner, string title, string message)
    {
        var dlg = new AppDialog(owner, title, message, AppDialogTone.Info, "OK", null);
        dlg.ShowDialog();
    }

    public static void ShowWarning(Window? owner, string title, string message)
    {
        var dlg = new AppDialog(owner, title, message, AppDialogTone.Warning, "OK", null);
        dlg.ShowDialog();
    }

    public static void ShowError(Window? owner, string title, string message)
    {
        var dlg = new AppDialog(owner, title, message, AppDialogTone.Error, "OK", null);
        dlg.ShowDialog();
    }

    private static Border BuildIconBadge(AppDialogTone tone)
    {
        Color bgColor;
        Color fgColor;
        string pathData;

        switch (tone)
        {
            case AppDialogTone.Danger:
                bgColor = Color.FromArgb(42, 239, 68, 68);
                fgColor = Color.FromRgb(248, 113, 113);
                // Crisp trash can icon
                pathData = "M 5,7 H 19 M 9,7 V 5 C 9,4.2 9.6,3.5 10.5,3.5 H 13.5 C 14.4,3.5 15,4.2 15,5 V 7 M 7,7 L 7.8,19.2 C 7.9,20.2 8.7,21 9.7,21 H 14.3 C 15.3,21 16.1,20.2 16.2,19.2 L 17,7 M 10.2,11 V 17 M 13.8,11 V 17";
                break;
            case AppDialogTone.Error:
                bgColor = Color.FromArgb(42, 239, 68, 68);
                fgColor = Color.FromRgb(248, 113, 113);
                // Circle X icon
                pathData = "M 12,3 A 9,9 0 1 1 11.99,3 Z M 9,9 L 15,15 M 15,9 L 9,15";
                break;
            case AppDialogTone.Warning:
                bgColor = Color.FromArgb(44, 245, 158, 11);
                fgColor = Color.FromRgb(251, 191, 36);
                // Warning triangle icon
                pathData = "M 12,3.5 L 21,19.5 H 3 Z M 12,9.5 V 14 M 12,16.8 V 17.2";
                break;
            default:
                bgColor = Color.FromArgb(42, 139, 92, 246);
                fgColor = Color.FromRgb(167, 139, 250);
                // Info circle icon
                pathData = "M 12,3 A 9,9 0 1 1 11.99,3 Z M 12,11 V 16.5 M 12,7.8 V 8.2";
                break;
        }

        var canvas = new Canvas { Width = 24, Height = 24 };
        canvas.Children.Add(new Path
        {
            Data = Geometry.Parse(pathData),
            Stroke = new SolidColorBrush(fgColor),
            StrokeThickness = 1.85,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Fill = Brushes.Transparent
        });

        return new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(20),
            Background = new SolidColorBrush(bgColor),
            Child = new Viewbox
            {
                Width = 20,
                Height = 20,
                Child = canvas
            }
        };
    }

    private static Button CreateRoundedButton(string text, bool isPrimary, bool isDanger)
    {
        var btn = new Button
        {
            Content = text,
            MinWidth = 88,
            Height = 34,
            Padding = new Thickness(16, 0, 16, 0),
            FontSize = 13,
            FontWeight = isPrimary ? FontWeights.SemiBold : FontWeights.Normal,
            Cursor = Cursors.Hand
        };

        Brush normalBg;
        Brush hoverBg;
        Brush pressedBg;
        Brush borderBrush;

        if (isPrimary && isDanger)
        {
            normalBg = new SolidColorBrush(Color.FromRgb(220, 38, 38));
            hoverBg = new SolidColorBrush(Color.FromRgb(239, 68, 68));
            pressedBg = new SolidColorBrush(Color.FromRgb(185, 28, 28));
            borderBrush = normalBg;
            btn.Foreground = Brushes.White;
        }
        else if (isPrimary)
        {
            normalBg = new SolidColorBrush(Color.FromRgb(124, 58, 237));
            hoverBg = new SolidColorBrush(Color.FromRgb(139, 92, 246));
            pressedBg = new SolidColorBrush(Color.FromRgb(109, 40, 217));
            borderBrush = normalBg;
            btn.Foreground = Brushes.White;
        }
        else
        {
            normalBg = Brushes.Transparent;
            hoverBg = Application.Current.TryFindResource("BgHoverDark") as Brush ?? new SolidColorBrush(Color.FromRgb(60, 60, 60));
            pressedBg = Application.Current.TryFindResource("BgActiveDark") as Brush ?? new SolidColorBrush(Color.FromRgb(75, 75, 75));
            borderBrush = Application.Current.TryFindResource("BorderDark") as Brush ?? new SolidColorBrush(Color.FromRgb(80, 80, 80));
            btn.SetResourceReference(Button.ForegroundProperty, "TextPrimaryDark");
        }

        var template = new ControlTemplate(typeof(Button));
        var bdFactory = new FrameworkElementFactory(typeof(Border), "bd");
        bdFactory.SetValue(Border.BackgroundProperty, normalBg);
        bdFactory.SetValue(Border.BorderBrushProperty, borderBrush);
        bdFactory.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        bdFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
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

        var pressedTrigger = new Trigger { Property = Button.IsPressedProperty, Value = true };
        pressedTrigger.Setters.Add(new Setter(Border.BackgroundProperty, pressedBg, "bd"));
        template.Triggers.Add(pressedTrigger);

        btn.Template = template;
        return btn;
    }

    public static string? PromptText(Window? owner, string title, string prompt, string defaultValue = "")
    {
        var win = new Window
        {
            Owner = owner,
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false
        };
        win.SetResourceReference(BackgroundProperty, "BgCardDark");
        win.SetResourceReference(ForegroundProperty, "TextPrimaryDark");

        var stack = new StackPanel { Margin = new Thickness(18) };
        var lbl = new TextBlock
        {
            Text = prompt,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        };
        lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        stack.Children.Add(lbl);

        var tb = new TextBox
        {
            Text = defaultValue,
            Padding = new Thickness(8, 6, 8, 6),
            FontSize = 13,
            Margin = new Thickness(0, 0, 0, 14)
        };
        tb.SetResourceReference(Control.BackgroundProperty, "BgInputDark");
        tb.SetResourceReference(Control.ForegroundProperty, "TextPrimaryDark");
        tb.SetResourceReference(Control.BorderBrushProperty, "BorderDark");
        stack.Children.Add(tb);

        string? result = null;
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var btnCancel = new Button
        {
            Content = "Cancel",
            Style = (Style)Application.Current.FindResource("RibbonToolButtonStyle"),
            Padding = new Thickness(14, 6, 14, 6),
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true
        };
        btnCancel.Click += (_, _) => win.Close();

        var btnOk = new Button
        {
            Content = "OK",
            Style = (Style)Application.Current.FindResource("OneNotePurpleOutlineButtonStyle"),
            Padding = new Thickness(18, 6, 18, 6),
            IsDefault = true
        };
        btnOk.Click += (_, _) =>
        {
            result = tb.Text;
            win.Close();
        };
        btnRow.Children.Add(btnCancel);
        btnRow.Children.Add(btnOk);
        stack.Children.Add(btnRow);

        win.Content = stack;
        win.Loaded += (_, _) => { tb.Focus(); tb.SelectAll(); };
        BetterNotes.App.Services.AppLocalization.TranslateVisualTree(win);
        win.ShowDialog();
        return result;
    }
}
