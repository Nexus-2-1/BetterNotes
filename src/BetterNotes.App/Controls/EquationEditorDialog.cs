using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using BetterNotes.App.Rendering;
using SkiaSharp;

namespace BetterNotes.App.Controls;

/// <summary>
/// Clean dark modal Equation Box editor with live Skia math preview,
/// one-click LaTeX templates/Greek/operator buttons, font size, and colour.
/// </summary>
public sealed class EquationEditorDialog : Window
{
    private static readonly (string Label, string Insert, int CaretBack)[] QuickTemplates =
    [
        ("a/b", @"\frac{}{}", 3),
        ("√x", @"\sqrt{}", 1),
        ("x²", "^{}", 1),
        ("xᵢ", "_{}", 1),
        ("∑", @"\sum_{i=1}^{n} ", 0),
        ("∫", @"\int_{0}^{\infty} ", 0),
        ("lim", @"\lim_{x \to 0} ", 0),
        ("[::]", @"\begin{pmatrix} a & b \\ c & d \end{pmatrix}", 0),
        ("v⃗", @"\vec{}", 1),
        ("π", @"\pi ", 0),
        ("α", @"\alpha ", 0),
        ("β", @"\beta ", 0),
        ("θ", @"\theta ", 0),
        ("Δ", @"\Delta ", 0),
        ("λ", @"\lambda ", 0),
        ("ω", @"\omega ", 0),
        ("±", @"\pm ", 0),
        ("×", @"\times ", 0),
        ("·", @"\cdot ", 0),
        ("≤", @"\le ", 0),
        ("≥", @"\ge ", 0),
        ("≠", @"\neq ", 0),
        ("≈", @"\approx ", 0),
        ("∞", @"\infty ", 0),
        ("∂", @"\partial ", 0),
        ("→", @"\to ", 0),
        ("⇒", @"\Rightarrow ", 0),
        ("∈", @"\in ", 0)
    ];

    private static readonly double[] FontSizes = [16, 20, 24, 28, 34, 42];
    private static readonly uint[] InkColors = [0xFF1E293Bu, 0xFF000000u, 0xFF2563EBu, 0xFFDC2626u, 0xFF15803Du, 0xFF7C3AEDu, 0xFFFFFFFFu];

    private readonly TextBox _txtLatex;
    private readonly Image _previewImage;
    private double _fontSize;
    private uint _colorArgb;
    private readonly string _fontFamily;
    private readonly bool _bold;
    private readonly bool _italic;
    private readonly bool _underline;
    private readonly bool _strikethrough;
    private readonly uint _highlightArgb;

    public string ResultLatex { get; private set; } = string.Empty;
    public double ResultFontSize => _fontSize;
    public uint ResultColorArgb => _colorArgb;

    public EquationEditorDialog(
        Window? owner,
        string initialLatex = "",
        double initialFontSize = 24.0,
        uint initialColorArgb = 0xFF1E293Bu,
        string? initialFontFamily = null,
        bool initialBold = false,
        bool initialItalic = false,
        bool initialUnderline = false,
        bool initialStrikethrough = false,
        uint initialHighlightArgb = 0)
    {
        Owner = owner;
        _fontSize = initialFontSize > 8 ? initialFontSize : 24.0;
        _colorArgb = initialColorArgb == 0 ? 0xFF1E293Bu : initialColorArgb;
        _fontFamily = string.IsNullOrWhiteSpace(initialFontFamily) ? "Cambria Math" : initialFontFamily;
        _bold = initialBold;
        _italic = initialItalic;
        _underline = initialUnderline;
        _strikethrough = initialStrikethrough;
        _highlightArgb = initialHighlightArgb;

        WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        SizeToContent = SizeToContent.WidthAndHeight;

        var outerHost = new Border { Padding = new Thickness(16), Background = Brushes.Transparent };
        var card = new Border
        {
            Width = 540,
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(18, 16, 18, 16),
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 26,
                ShadowDepth = 6,
                Opacity = 0.45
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
        var btnX = new Button
        {
            Content = "✕",
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Style = (Style)Application.Current.FindResource("ThemeOptionButtonStyle")
        };
        btnX.Click += (_, _) => { DialogResult = false; Close(); };
        DockPanel.SetDock(btnX, Dock.Right);
        header.Children.Add(btnX);

        var title = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(initialLatex) ? "Insert Equation" : "Edit Equation",
            FontSize = 15.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        header.Children.Add(title);
        root.Children.Add(header);

        // Live rendered math preview card
        _previewImage = new Image
        {
            Width = 500,
            Height = 96,
            Stretch = Stretch.Uniform
        };
        var previewBorder = new Border
        {
            Height = 104,
            CornerRadius = new CornerRadius(8),
            Background = Brushes.White,
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 12),
            Padding = new Thickness(4),
            Child = _previewImage
        };
        previewBorder.SetResourceReference(Border.BorderBrushProperty, "BorderDark");
        root.Children.Add(previewBorder);

        // Quick symbols / templates palette
        var paletteWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        var btnStyle = (Style)Application.Current.FindResource("ThemeOptionButtonStyle");
        foreach (var (label, insert, caretBack) in QuickTemplates)
        {
            var b = new Button
            {
                Content = label,
                Style = btnStyle,
                MinWidth = 34,
                Height = 28,
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(0, 0, 4, 4),
                FontSize = 12.5,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                ToolTip = insert.Trim()
            };
            string capIns = insert;
            int capBack = caretBack;
            b.Click += (_, _) => InsertTemplate(capIns, capBack);
            paletteWrap.Children.Add(b);
        }
        root.Children.Add(paletteWrap);

        // LaTeX text input
        _txtLatex = new TextBox
        {
            Text = initialLatex,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 14,
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 12),
            BorderThickness = new Thickness(1)
        };
        _txtLatex.SetResourceReference(TextBox.BackgroundProperty, "BgInputDark");
        _txtLatex.SetResourceReference(TextBox.ForegroundProperty, "TextPrimaryDark");
        _txtLatex.SetResourceReference(TextBox.CaretBrushProperty, "TextPrimaryDark");
        _txtLatex.SetResourceReference(TextBox.BorderBrushProperty, "BorderDark");
        _txtLatex.TextChanged += (_, _) => UpdatePreview();
        root.Children.Add(_txtLatex);

        // Size & colour strip
        var styleRow = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };

        var sizePanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var sizeLbl = new TextBlock { Text = "Size:", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        sizeLbl.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        sizePanel.Children.Add(sizeLbl);

        var sizeButtons = new List<(Button Btn, double Val)>();
        var activeStyle = (Style)Application.Current.FindResource("ActiveThemeOptionButtonStyle");
        foreach (var sz in FontSizes)
        {
            var sb = new Button
            {
                Content = sz.ToString("0"),
                Style = Math.Abs(sz - _fontSize) < 2.0 ? activeStyle : btnStyle,
                Padding = new Thickness(7, 3, 7, 3),
                Margin = new Thickness(0, 0, 3, 0),
                FontSize = 11.5
            };
            double capSz = sz;
            sb.Click += (_, _) =>
            {
                _fontSize = capSz;
                foreach (var pair in sizeButtons) pair.Btn.Style = Math.Abs(pair.Val - _fontSize) < 0.5 ? activeStyle : btnStyle;
                UpdatePreview();
            };
            sizeButtons.Add((sb, sz));
            sizePanel.Children.Add(sb);
        }
        DockPanel.SetDock(sizePanel, Dock.Left);
        styleRow.Children.Add(sizePanel);

        var colorPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        var colorBorders = new List<(Border Bd, uint Argb)>();
        foreach (var cArgb in InkColors)
        {
            var c = Color.FromRgb((byte)((cArgb >> 16) & 0xFF), (byte)((cArgb >> 8) & 0xFF), (byte)(cArgb & 0xFF));
            var bd = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(11),
                Background = new SolidColorBrush(c),
                BorderBrush = cArgb == _colorArgb ? Brushes.White : new SolidColorBrush(Color.FromRgb(90, 90, 98)),
                BorderThickness = new Thickness(cArgb == _colorArgb ? 2 : 1),
                Margin = new Thickness(3, 0, 0, 0),
                Cursor = Cursors.Hand
            };
            uint capCol = cArgb;
            bd.MouseLeftButtonUp += (_, _) =>
            {
                _colorArgb = capCol;
                foreach (var pair in colorBorders)
                {
                    pair.Bd.BorderBrush = pair.Argb == _colorArgb ? Brushes.White : new SolidColorBrush(Color.FromRgb(90, 90, 98));
                    pair.Bd.BorderThickness = new Thickness(pair.Argb == _colorArgb ? 2 : 1);
                }
                UpdatePreview();
            };
            colorBorders.Add((bd, cArgb));
            colorPanel.Children.Add(bd);
        }
        styleRow.Children.Add(colorPanel);
        root.Children.Add(styleRow);

        // Footer buttons
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var btnCancel = new Button
        {
            Content = "Cancel",
            Style = btnStyle,
            Padding = new Thickness(14, 6, 14, 6),
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true
        };
        btnCancel.Click += (_, _) => { DialogResult = false; Close(); };

        var btnOk = new Button
        {
            Content = string.IsNullOrWhiteSpace(initialLatex) ? "Insert Equation" : "Save Changes",
            Style = (Style)Application.Current.FindResource("OneNotePurpleOutlineButtonStyle"),
            Padding = new Thickness(16, 6, 16, 6),
            FontWeight = FontWeights.SemiBold,
            IsDefault = true
        };
        btnOk.Click += (_, _) =>
        {
            string val = _txtLatex.Text.Trim();
            if (string.IsNullOrWhiteSpace(val)) return;
            ResultLatex = val;
            DialogResult = true;
            Close();
        };

        footer.Children.Add(btnCancel);
        footer.Children.Add(btnOk);
        root.Children.Add(footer);

        card.Child = root;
        outerHost.Child = card;
        Content = outerHost;

        Loaded += (_, _) =>
        {
            UpdatePreview();
            _txtLatex.Focus();
            _txtLatex.CaretIndex = _txtLatex.Text.Length;
        };
    }

    private void InsertTemplate(string text, int caretBack)
    {
        int start = _txtLatex.SelectionStart;
        int len = _txtLatex.SelectionLength;
        string cur = _txtLatex.Text;
        _txtLatex.Text = cur[..start] + text + cur[(start + len)..];
        _txtLatex.CaretIndex = Math.Clamp(start + text.Length - caretBack, 0, _txtLatex.Text.Length);
        _txtLatex.Focus();
    }

    private void UpdatePreview()
    {
        const int pxW = 1000;
        const int pxH = 192;
        using var bmp = new SKBitmap(pxW, pxH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bmp))
        {
            // Use subtle dark preview background if white ink is selected
            bool isWhiteInk = (_colorArgb & 0x00FFFFFFu) == 0x00FFFFFFu;
            canvas.Clear(isWhiteInk ? new SKColor(0x1E, 0x1E, 0x24) : SKColors.White);
            MathFormulaRenderer.RenderPreview(
                canvas,
                _txtLatex.Text,
                pxW,
                pxH,
                (float)(_fontSize * 2.0),
                new SKColor(_colorArgb),
                _fontFamily,
                _bold,
                _italic,
                _underline,
                _strikethrough,
                _highlightArgb);
        }

        var wb = new WriteableBitmap(pxW, pxH, 96, 96, PixelFormats.Pbgra32, null);
        wb.WritePixels(new Int32Rect(0, 0, pxW, pxH), bmp.GetPixels(), bmp.ByteCount, bmp.RowBytes);
        _previewImage.Source = wb;
    }
}
