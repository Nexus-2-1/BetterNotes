using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using BetterNotes.Core.Canvas;

namespace BetterNotes.App.Controls;

/// <summary>
/// Compact, theme-aware live Beautify Handwriting dialog powered by the external ONNX AI Denoiser,
/// with full touch &amp; pen drag support on the continuous 0%–100% strength slider.
/// </summary>
public sealed class BeautifyHandwritingDialog : Window
{
    private readonly Slider _slider;
    private readonly TextBlock _txtPercent;
    private readonly TextBlock _txtModeBadge;

    private readonly Action<double, string, HandwritingBeautifier.BeautifyMode, int> _onPreviewChanged;

    public double SelectedStrength { get; private set; }
    public string SelectedFontStyle { get; private set; }
    public HandwritingBeautifier.BeautifyMode SelectedMode => HandwritingBeautifier.BeautifyMode.OnnxDenoiser;
    public int SelectedSeed { get; private set; } = 42;

    public BeautifyHandwritingDialog(
        Window owner,
        double initialStrength,
        string initialFontStyle,
        HandwritingBeautifier.BeautifyMode initialMode,
        string modelStatusText,
        string styleSummary,
        Action<double, string, HandwritingBeautifier.BeautifyMode, int> onPreviewChanged,
        Func<string>? onLearnStyle = null)
    {
        Owner = owner;
        SelectedStrength = Math.Clamp(initialStrength, 0.0, 1.0);
        SelectedFontStyle = string.IsNullOrWhiteSpace(initialFontStyle)
            ? HandwritingVectorFonts.FontNaturalScript
            : initialFontStyle;
        _onPreviewChanged = onPreviewChanged;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        var outer = new Border { Padding = new Thickness(16), Background = Brushes.Transparent };
        var card = new Border
        {
            Width = 410,
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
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

        var root = new StackPanel();

        // Header (draggable)
        var header = new DockPanel { Margin = new Thickness(18, 14, 14, 10), Background = Brushes.Transparent };
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is not Button)
            {
                try { DragMove(); } catch { }
            }
        };

        var btnX = new Button
        {
            Content = "✕",
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            BorderThickness = new Thickness(0),
            Style = (Style)Application.Current.FindResource("ThemeOptionButtonStyle")
        };
        btnX.Click += (_, _) => { DialogResult = false; Close(); };
        DockPanel.SetDock(btnX, Dock.Right);
        header.Children.Add(btnX);

        var titleTxt = new TextBlock
        {
            Text = "✨ AI Handwriting Denoiser",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        header.Children.Add(titleTxt);
        root.Children.Add(header);

        var body = new StackPanel { Margin = new Thickness(18, 2, 18, 14) };

        // Model status info
        var txtStatus = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(modelStatusText)
                ? OnnxHandwritingDenoiser.StatusSummary
                : modelStatusText,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        };
        txtStatus.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        body.Children.Add(txtStatus);

        // Continuous 0%-100% Strength header row
        var strRow = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        _txtPercent = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center
        };
        _txtPercent.SetResourceReference(TextBlock.ForegroundProperty, "OneNotePurple");
        DockPanel.SetDock(_txtPercent, Dock.Right);

        _txtModeBadge = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        _txtModeBadge.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");

        strRow.Children.Add(_txtPercent);
        strRow.Children.Add(_txtModeBadge);
        body.Children.Add(strRow);

        _slider = new Slider
        {
            Minimum = 0,
            Maximum = 100,
            Value = Math.Round(SelectedStrength * 100.0),
            TickFrequency = 5,
            IsSnapToTickEnabled = false,
            MinHeight = 32,
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 10)
        };
        EnableTouchAndPenSliderDrag(_slider);
        _slider.ValueChanged += (_, _) =>
        {
            SelectedStrength = Math.Clamp(_slider.Value / 100.0, 0.0, 1.0);
            UpdateStrengthLabels();
            _onPreviewChanged(SelectedStrength, SelectedFontStyle, SelectedMode, SelectedSeed);
        };
        body.Children.Add(_slider);

        // Quick preset buttons
        var presetsRow = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        presetsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        presetsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        presetsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        presetsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        presetsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var presets = new (string Label, double Val, int Col)[]
        {
            ("40% Subtle", 40, 0),
            ("75% Clean", 75, 2),
            ("100% Full AI", 100, 4)
        };
        foreach (var (label, val, col) in presets)
        {
            var btn = new Button
            {
                Content = label,
                Height = 30,
                FontSize = 11.5,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Style = (Style)Application.Current.FindResource("ThemeOptionButtonStyle")
            };
            double capVal = val;
            btn.Click += (_, _) => _slider.Value = capVal;
            Grid.SetColumn(btn, col);
            presetsRow.Children.Add(btn);
        }
        body.Children.Add(presetsRow);

        root.Children.Add(body);

        // Footer
        var divider = new Border { Height = 1 };
        divider.SetResourceReference(Border.BackgroundProperty, "BorderDark");
        root.Children.Add(divider);

        var footer = new Border
        {
            Padding = new Thickness(18, 11, 18, 11),
            CornerRadius = new CornerRadius(0, 0, 12, 12)
        };
        footer.SetResourceReference(Border.BackgroundProperty, "BgPagesPane");

        var footerBtns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var btnCancel = new Button
        {
            Content = "Cancel",
            MinWidth = 78,
            Height = 32,
            Margin = new Thickness(0, 0, 8, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            IsCancel = true,
            Style = (Style)Application.Current.FindResource("ThemeOptionButtonStyle")
        };
        btnCancel.Click += (_, _) => { DialogResult = false; Close(); };

        var btnApply = new Button
        {
            Content = "Apply",
            MinWidth = 90,
            Height = 32,
            Padding = new Thickness(16, 0, 16, 0),
            FontWeight = FontWeights.SemiBold,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            IsDefault = true,
            Style = (Style)Application.Current.FindResource("OneNotePurpleOutlineButtonStyle")
        };
        btnApply.Click += (_, _) => { DialogResult = true; Close(); };

        footerBtns.Children.Add(btnCancel);
        footerBtns.Children.Add(btnApply);
        footer.Child = footerBtns;
        root.Children.Add(footer);

        card.Child = root;
        outer.Child = card;
        Content = outer;

        UpdateStrengthLabels();
        Loaded += (_, _) => _onPreviewChanged(SelectedStrength, SelectedFontStyle, SelectedMode, SelectedSeed);
    }

    private void UpdateStrengthLabels()
    {
        int pct = (int)Math.Round(SelectedStrength * 100.0);
        _txtPercent.Text = $"{pct}%";
        _txtModeBadge.Text = pct == 0
            ? "Strength — Original Strokes"
            : (OnnxHandwritingDenoiser.IsV5RectifiedFlowModel
                ? "Strength — 4-Step Rectified Flow"
                : "Strength — ONNX Coordinate Cleanup");
    }

    /// <summary>
    /// Makes a WPF Slider smoothly draggable with both finger touch and stylus pen
    /// (preventing ScrollViewer panning or press-and-hold gestures from stealing horizontal drags).
    /// </summary>
    public static void EnableTouchAndPenSliderDrag(Slider slider)
    {
        slider.IsMoveToPointEnabled = true;
        Stylus.SetIsPressAndHoldEnabled(slider, false);
        Stylus.SetIsFlicksEnabled(slider, false);
        Stylus.SetIsTapFeedbackEnabled(slider, false);
        Stylus.SetIsTouchFeedbackEnabled(slider, false);

        void SetFromX(double x)
        {
            double usableW = Math.Max(1.0, slider.ActualWidth - 16.0);
            double ratio = Math.Clamp((x - 8.0) / usableW, 0.0, 1.0);
            slider.Value = slider.Minimum + (ratio * (slider.Maximum - slider.Minimum));
        }

        bool touchDragging = false;
        slider.PreviewTouchDown += (_, e) =>
        {
            touchDragging = true;
            slider.CaptureTouch(e.TouchDevice);
            SetFromX(e.GetTouchPoint(slider).Position.X);
            e.Handled = true;
        };
        slider.PreviewTouchMove += (_, e) =>
        {
            if (!touchDragging) return;
            SetFromX(e.GetTouchPoint(slider).Position.X);
            e.Handled = true;
        };
        slider.PreviewTouchUp += (_, e) =>
        {
            if (!touchDragging) return;
            touchDragging = false;
            slider.ReleaseTouchCapture(e.TouchDevice);
            e.Handled = true;
        };

        bool stylusDragging = false;
        slider.PreviewStylusDown += (_, e) =>
        {
            stylusDragging = true;
            slider.CaptureStylus();
            SetFromX(e.GetPosition(slider).X);
            e.Handled = true;
        };
        slider.PreviewStylusMove += (_, e) =>
        {
            if (!stylusDragging) return;
            SetFromX(e.GetPosition(slider).X);
            e.Handled = true;
        };
        slider.PreviewStylusUp += (_, e) =>
        {
            if (!stylusDragging) return;
            stylusDragging = false;
            slider.ReleaseStylusCapture();
            e.Handled = true;
        };
    }
}
