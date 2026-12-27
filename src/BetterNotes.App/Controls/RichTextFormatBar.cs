using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using BetterNotes.App.Services;
using BetterNotes.Core.Models;

namespace BetterNotes.App.Controls;

/// <summary>
/// Sleek Word/OneNote-style rich text formatting toolbar matching the reference screenshot:
/// Font Family, Font Size, Bold, Italic, Underline, Strikethrough, Font Color, Highlight Color,
/// Superscript/Subscript, Clear Formatting, Bullets, Numbering, Indent, Alignment, and Line Spacing.
/// All buttons have Focusable=False so clicking them formats only the selected text without interrupting typing.
/// </summary>
public sealed class RichTextFormatBar : Border
{
    private static readonly uint[] FontColorSwatches =
    [
        0xFF000000, 0xFF1E293B, 0xFF64748B, 0xFFFFFFFF,
        0xFFDC2626, 0xFFEA580C, 0xFFD97706, 0xFF16A34A,
        0xFF0D9488, 0xFF2563EB, 0xFF7C3AED, 0xFFDB2777
    ];

    private static readonly uint[] HighlightSwatches =
    [
        0xAAFEF08A, // Yellow
        0xAA86EFAC, // Green
        0xAA7DD3FC, // Cyan
        0xAAF9A8D4, // Pink
        0xAAC4B5FD, // Lavender
        0xAAFDBA74, // Orange
        0xAAFCA5A5, // Coral Red
        0xAAD1D5DB  // Light Gray
    ];

    private static readonly uint[] BoxBackgroundSwatches =
    [
        0xFFFFFFFF, // White
        0xFFFEF9C3, // Soft Yellow
        0xFFDCFCE7, // Soft Mint
        0xFFE0F2FE, // Soft Sky
        0xFFFCE7F3, // Soft Rose
        0xFFEDE9FE, // Soft Lavender
        0xFFF1F5F9, // Light Slate
        0xFF1E293B  // Dark Slate
    ];

    private static readonly uint[] BoxBorderSwatches =
    [
        0xFF1E293B, // Charcoal
        0xFF64748B, // Slate
        0xFFCBD5E1, // Light Gray
        0xFF2563EB, // Blue
        0xFF7C3AED, // Purple
        0xFF16A34A, // Green
        0xFFEA580C, // Orange
        0xFFDC2626  // Red
    ];

    private readonly InfiniteCanvasControl _canvas;
    private readonly Func<uint, uint?> _openRgbaPicker;
    private readonly Popup _dropdownPopup;

    private readonly TextBlock _txtFontFamily;
    private readonly TextBlock _txtFontSize;
    private readonly Button _btnBold;
    private readonly Button _btnItalic;
    private readonly Button _btnUnderline;
    private readonly Button _btnStrike;
    private readonly Border _fontColorIndicator;
    private readonly Border _highlightColorIndicator;
    private readonly Border _boxBgIndicator;
    private readonly Border _boxBorderIndicator;
    private readonly Button _btnScript;
    private readonly Button _btnBullets;
    private readonly Button _btnNumbered;
    private readonly Button _btnAlignLeft;
    private readonly Button _btnAlignCenter;
    private readonly Button _btnAlignRight;
    private readonly Button _btnFormatPainter;

    private uint _activeFontColorArgb = 0xFFDC2626;
    private uint _activeHighlightArgb = 0xAAFEF08A;
    private uint _activeBoxBgArgb = 0xFFFEF9C3;
    private uint _activeBoxBorderArgb = 0xFF64748B;
    private RichTextFormatState _lastState = new();

    public RichTextFormatBar(InfiniteCanvasControl canvas, Func<uint, uint?> openRgbaPicker)
    {
        _canvas = canvas;
        _openRgbaPicker = openRgbaPicker;

        Background = Brushes.Transparent;
        BorderThickness = new Thickness(0);
        Padding = new Thickness(0);

        _dropdownPopup = new Popup
        {
            StaysOpen = false,
            AllowsTransparency = true,
            Placement = PlacementMode.Bottom,
            VerticalOffset = 4,
            PopupAnimation = PopupAnimation.Fade
        };

        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        // 1. Font Family Dropdown
        _txtFontFamily = new TextBlock { Text = "Calibri", FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
        _txtFontFamily.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        var btnFont = CreateDropdownBoxButton(_txtFontFamily, width: 112, "Font Family");
        btnFont.Click += (_, _) => OpenFontFamilyPopup(btnFont);
        panel.Children.Add(btnFont);

        // 2. Font Size Dropdown
        _txtFontSize = new TextBlock { Text = "16", FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
        _txtFontSize.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryDark");
        var btnSize = CreateDropdownBoxButton(_txtFontSize, width: 54, "Font Size");
        btnSize.Margin = new Thickness(6, 0, 8, 0);
        btnSize.Click += (_, _) => OpenFontSizePopup(btnSize);
        panel.Children.Add(btnSize);

        // 3. B / I / U / Strikethrough
        _btnBold = CreateIconButton(new TextBlock { Text = "B", FontWeight = FontWeights.Bold, FontSize = 14 }, "Bold (Ctrl+B)");
        _btnBold.Click += (_, _) => _canvas.ToggleTextBold();
        panel.Children.Add(_btnBold);

        _btnItalic = CreateIconButton(new TextBlock { Text = "I", FontStyle = FontStyles.Italic, FontFamily = new FontFamily("Georgia"), FontSize = 14 }, "Italic (Ctrl+I)");
        _btnItalic.Click += (_, _) => _canvas.ToggleTextItalic();
        panel.Children.Add(_btnItalic);

        _btnUnderline = CreateIconButton(new TextBlock { Text = "U", TextDecorations = TextDecorations.Underline, FontSize = 14 }, "Underline (Ctrl+U)");
        _btnUnderline.Click += (_, _) => _canvas.ToggleTextUnderline();
        panel.Children.Add(_btnUnderline);

        _btnStrike = CreateIconButton(new TextBlock { Text = "ab", TextDecorations = TextDecorations.Strikethrough, FontSize = 13 }, "Strikethrough");
        _btnStrike.Click += (_, _) => _canvas.ToggleTextStrikethrough();
        panel.Children.Add(_btnStrike);

        panel.Children.Add(CreateDivider());

        // 4. Font Color (Split: click A applies active colour, click ⌄ opens colour palette)
        _fontColorIndicator = new Border
        {
            Height = 3.5,
            Width = 16,
            CornerRadius = new CornerRadius(1),
            Background = RichTextDocumentConverter.ArgbToBrush(_activeFontColorArgb),
            Margin = new Thickness(0, 1, 0, 0)
        };
        var fontColorStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        fontColorStack.Children.Add(new TextBlock { Text = "A", FontSize = 13.5, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, -2, 0, -2) });
        fontColorStack.Children.Add(_fontColorIndicator);

        var btnFontColorApply = CreateIconButton(fontColorStack, "Apply Font Colour to selected text");
        btnFontColorApply.Click += (_, _) => _canvas.ApplyTextFontColor(_activeFontColorArgb);
        var btnFontColorDrop = CreateChevronButton("Choose Font Colour");
        btnFontColorDrop.Click += (_, _) => OpenFontColorPopup(btnFontColorApply);
        panel.Children.Add(btnFontColorApply);
        panel.Children.Add(btnFontColorDrop);

        // 5. Text Highlight Color (Split: click icon applies highlight, click ⌄ opens highlight palette)
        _highlightColorIndicator = new Border
        {
            Height = 3.5,
            Width = 16,
            CornerRadius = new CornerRadius(1),
            Background = RichTextDocumentConverter.ArgbToBrush(_activeHighlightArgb),
            Margin = new Thickness(0, 1, 0, 0)
        };
        var hlStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        hlStack.Children.Add(CreateVectorGlyph("M 13,4 L 19,10 L 10,19 L 4,19 L 4,13 Z M 11,6 L 17,12", 14));
        hlStack.Children.Add(_highlightColorIndicator);

        var btnHlApply = CreateIconButton(hlStack, "Highlight selected text");
        btnHlApply.Margin = new Thickness(4, 0, 0, 0);
        btnHlApply.Click += (_, _) => _canvas.ApplyTextHighlightColor(_activeHighlightArgb);
        var btnHlDrop = CreateChevronButton("Choose Text Highlight Colour");
        btnHlDrop.Click += (_, _) => OpenHighlightPopup(btnHlApply);
        panel.Children.Add(btnHlApply);
        panel.Children.Add(btnHlDrop);

        // 6. Superscript / Subscript (x² ⌄)
        var scriptContent = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        scriptContent.Children.Add(new TextBlock { Text = "x", FontSize = 13.5, VerticalAlignment = VerticalAlignment.Center });
        scriptContent.Children.Add(new TextBlock { Text = "2", FontSize = 9.5, Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248)), Margin = new Thickness(1, -6, 3, 0), VerticalAlignment = VerticalAlignment.Center });
        scriptContent.Children.Add(new TextBlock { Text = "⌄", FontSize = 10, Opacity = 0.75, VerticalAlignment = VerticalAlignment.Center });
        _btnScript = CreateIconButton(scriptContent, "Superscript / Subscript");
        _btnScript.Margin = new Thickness(4, 0, 0, 0);
        _btnScript.Click += (_, _) => OpenScriptPopup(_btnScript);
        panel.Children.Add(_btnScript);

        // 7. Clear Formatting (✕)
        var btnClear = CreateIconButton(CreateVectorGlyph("M 6,6 L 18,18 M 18,6 L 6,18", 13), "Clear Formatting on selected text");
        btnClear.Click += (_, _) => _canvas.ClearTextFormatting();
        panel.Children.Add(btnClear);

        panel.Children.Add(CreateDivider());

        // 8. Bullet List & Numbered List
        _btnBullets = CreateIconButton(CreateVectorGlyph("M 4,6 H 6 M 9,6 H 20 M 4,12 H 6 M 9,12 H 20 M 4,18 H 6 M 9,18 H 20", 15), "Bullet List (Ctrl+Shift+L)");
        _btnBullets.Click += (_, _) => _canvas.ToggleTextBullets();
        panel.Children.Add(_btnBullets);

        _btnNumbered = CreateIconButton(CreateVectorGlyph("M 4,5 V 8 M 3.5,11 H 6 L 4,14 H 6 M 3.5,17 H 6 M 9,6 H 20 M 9,12 H 20 M 9,18 H 20", 15), "Numbered List");
        _btnNumbered.Click += (_, _) => _canvas.ToggleTextNumbering();
        panel.Children.Add(_btnNumbered);

        // 9. Decrease / Increase Indent
        var btnOutdent = CreateIconButton(CreateVectorGlyph("M 3,6 H 21 M 10,12 H 21 M 10,18 H 21 M 7,10 L 3,13 L 7,16", 15), "Decrease Indent (Shift+Tab)");
        btnOutdent.Click += (_, _) => _canvas.ChangeTextIndent(-1);
        panel.Children.Add(btnOutdent);

        var btnIndent = CreateIconButton(CreateVectorGlyph("M 3,6 H 21 M 10,12 H 21 M 10,18 H 21 M 3,10 L 7,13 L 3,16", 15), "Increase Indent (Tab)");
        btnIndent.Click += (_, _) => _canvas.ChangeTextIndent(1);
        panel.Children.Add(btnIndent);

        panel.Children.Add(CreateDivider());

        // 10. Alignment (Left / Center / Right)
        _btnAlignLeft = CreateIconButton(CreateVectorGlyph("M 3,6 H 21 M 3,10.5 H 16 M 3,15 H 21 M 3,19.5 H 14", 15), "Align Left");
        _btnAlignLeft.Click += (_, _) => _canvas.ApplyTextAlignment(TextAlignmentKind.Left);
        panel.Children.Add(_btnAlignLeft);

        _btnAlignCenter = CreateIconButton(CreateVectorGlyph("M 3,6 H 21 M 6,10.5 H 18 M 3,15 H 21 M 7,19.5 H 17", 15), "Align Center");
        _btnAlignCenter.Click += (_, _) => _canvas.ApplyTextAlignment(TextAlignmentKind.Center);
        panel.Children.Add(_btnAlignCenter);

        _btnAlignRight = CreateIconButton(CreateVectorGlyph("M 3,6 H 21 M 8,10.5 H 21 M 3,15 H 21 M 10,19.5 H 21", 15), "Align Right");
        _btnAlignRight.Click += (_, _) => _canvas.ApplyTextAlignment(TextAlignmentKind.Right);
        panel.Children.Add(_btnAlignRight);

        // 11. Line Spacing
        var btnSpacing = CreateIconButton(CreateVectorGlyph("M 6,5 V 19 M 4,7 L 6,5 L 8,7 M 4,17 L 6,19 L 8,17 M 11,7 H 21 M 11,12 H 21 M 11,17 H 21", 15), "Line Spacing");
        btnSpacing.Margin = new Thickness(4, 0, 0, 0);
        btnSpacing.Click += (_, _) => OpenLineSpacingPopup(btnSpacing);
        panel.Children.Add(btnSpacing);

        panel.Children.Add(CreateDivider());

        // 12. Text Box Background Colour
        _boxBgIndicator = new Border
        {
            Height = 3.5,
            Width = 16,
            CornerRadius = new CornerRadius(1),
            Background = Brushes.Transparent,
            BorderBrush = new SolidColorBrush(Color.FromRgb(120, 120, 128)),
            BorderThickness = new Thickness(0.6),
            Margin = new Thickness(0, 1, 0, 0)
        };
        var boxBgStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var boxBgGlyph = new Border
        {
            Width = 13,
            Height = 11,
            CornerRadius = new CornerRadius(2),
            BorderThickness = new Thickness(1.3),
            Background = new SolidColorBrush(Color.FromArgb(0x45, 0x94, 0xA3, 0xB8))
        };
        boxBgGlyph.SetResourceReference(Border.BorderBrushProperty, "TextPrimaryDark");
        boxBgStack.Children.Add(boxBgGlyph);
        boxBgStack.Children.Add(_boxBgIndicator);

        var btnBoxBgApply = CreateIconButton(boxBgStack, "Text Box Background Colour");
        btnBoxBgApply.Click += (_, _) => OpenBoxBackgroundPopup(btnBoxBgApply);
        var btnBoxBgDrop = CreateChevronButton("Choose Text Box Background Colour");
        btnBoxBgDrop.Click += (_, _) => OpenBoxBackgroundPopup(btnBoxBgApply);
        panel.Children.Add(btnBoxBgApply);
        panel.Children.Add(btnBoxBgDrop);

        // 13. Text Box Border Colour
        _boxBorderIndicator = new Border
        {
            Height = 3.5,
            Width = 16,
            CornerRadius = new CornerRadius(1),
            Background = Brushes.Transparent,
            BorderBrush = new SolidColorBrush(Color.FromRgb(120, 120, 128)),
            BorderThickness = new Thickness(0.6),
            Margin = new Thickness(0, 1, 0, 0)
        };
        var boxBorderStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var boxBorderGlyph = new Border
        {
            Width = 13,
            Height = 11,
            CornerRadius = new CornerRadius(2),
            BorderThickness = new Thickness(1.6),
            Background = Brushes.Transparent
        };
        boxBorderGlyph.SetResourceReference(Border.BorderBrushProperty, "TextPrimaryDark");
        boxBorderStack.Children.Add(boxBorderGlyph);
        boxBorderStack.Children.Add(_boxBorderIndicator);

        var btnBoxBorderApply = CreateIconButton(boxBorderStack, "Text Box Border Colour");
        btnBoxBorderApply.Margin = new Thickness(4, 0, 0, 0);
        btnBoxBorderApply.Click += (_, _) => OpenBoxBorderPopup(btnBoxBorderApply);
        var btnBoxBorderDrop = CreateChevronButton("Choose Text Box Border Colour");
        btnBoxBorderDrop.Click += (_, _) => OpenBoxBorderPopup(btnBoxBorderApply);
        panel.Children.Add(btnBoxBorderApply);
        panel.Children.Add(btnBoxBorderDrop);

        panel.Children.Add(CreateDivider());

        // 14. Format Painter & Emoji Picker
        _btnFormatPainter = CreateIconButton(DrawingToolUiBuilder.CreateFormatPainterIcon(16), "Format Painter — Click once to paint one note, double-click to lock until clicked again");
        _btnFormatPainter.Click += (_, _) => _canvas.ToggleFormatPainter(lockContinuous: false);
        panel.Children.Add(_btnFormatPainter);

        var btnEmoji = CreateIconButton(new TextBlock { Text = "😊", FontSize = 14, FontFamily = new FontFamily("Segoe UI Emoji") }, "Insert Emoji");
        btnEmoji.Margin = new Thickness(3, 0, 0, 0);
        btnEmoji.Click += (_, _) => OpenEmojiPopup(btnEmoji);
        panel.Children.Add(btnEmoji);

        _canvas.FormatPainterStateChanged += active =>
        {
            var act = (Style)Application.Current.FindResource("ActiveRibbonToolButtonStyle");
            var norm = (Style)Application.Current.FindResource("RibbonToolButtonStyle");
            _btnFormatPainter.Style = active ? act : norm;
            _btnFormatPainter.ToolTip = !active
                ? "Format Painter — Click once to paint one note, double-click to lock until clicked again"
                : (_canvas.IsFormatPainterLocked
                    ? "Format Painter LOCKED (click again or press Esc to stop)"
                    : "Format Painter active (double-click to lock)");
        };

        var host = new Grid();
        host.Children.Add(new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = panel
        });
        host.Children.Add(_dropdownPopup);
        Child = host;
        AppLocalization.TranslateVisualTree(this);
    }

    public void RefreshLocalization() => AppLocalization.TranslateVisualTree(this);

    public void UpdateFromState(RichTextFormatState state)
    {
        _lastState = state;
        _txtFontFamily.Text = state.FontFamily;
        _txtFontSize.Text = Math.Round(state.FontSize).ToString("0");

        if (state.ColorArgb != 0)
        {
            _activeFontColorArgb = state.ColorArgb;
            _fontColorIndicator.Background = RichTextDocumentConverter.ArgbToBrush(_activeFontColorArgb);
        }
        if (state.HasActiveHighlight && (state.HighlightArgb >> 24) > 0)
        {
            _activeHighlightArgb = state.HighlightArgb;
            _highlightColorIndicator.Background = RichTextDocumentConverter.ArgbToBrush(_activeHighlightArgb);
        }

        if ((state.BoxBackgroundArgb >> 24) > 0)
        {
            _activeBoxBgArgb = state.BoxBackgroundArgb;
            _boxBgIndicator.Background = RichTextDocumentConverter.ArgbToBrush(state.BoxBackgroundArgb);
        }
        else
        {
            _boxBgIndicator.Background = Brushes.Transparent;
        }

        if ((state.BoxBorderArgb >> 24) > 0)
        {
            _activeBoxBorderArgb = state.BoxBorderArgb;
            _boxBorderIndicator.Background = RichTextDocumentConverter.ArgbToBrush(state.BoxBorderArgb);
        }
        else
        {
            _boxBorderIndicator.Background = Brushes.Transparent;
        }

        var active = (Style)Application.Current.FindResource("ActiveRibbonToolButtonStyle");
        var normal = (Style)Application.Current.FindResource("RibbonToolButtonStyle");

        _btnBold.Style = state.Bold ? active : normal;
        _btnItalic.Style = state.Italic ? active : normal;
        _btnUnderline.Style = state.Underline ? active : normal;
        _btnStrike.Style = state.Strikethrough ? active : normal;
        _btnScript.Style = state.Script != TextScriptKind.Normal ? active : normal;
        _btnBullets.Style = state.ListMarker == ListMarkerKind.Bullet ? active : normal;
        _btnNumbered.Style = state.ListMarker == ListMarkerKind.Numbered ? active : normal;
        _btnAlignLeft.Style = state.Alignment == TextAlignmentKind.Left ? active : normal;
        _btnAlignCenter.Style = state.Alignment == TextAlignmentKind.Center ? active : normal;
        _btnAlignRight.Style = state.Alignment == TextAlignmentKind.Right ? active : normal;
    }

    // ==================== OPAQUE DROPDOWN POPUPS ====================

    private void OpenFontFamilyPopup(UIElement anchor)
    {
        var stack = new StackPanel { Width = 175 };
        foreach (var font in RichTextDocumentConverter.AvailableFonts)
        {
            bool isSel = string.Equals(font, _lastState.FontFamily, StringComparison.OrdinalIgnoreCase);
            var btn = CreatePopupMenuButton(font, isSel);
            btn.FontFamily = new FontFamily(font);
            string captured = font;
            btn.Click += (_, _) =>
            {
                _dropdownPopup.IsOpen = false;
                _canvas.ApplyTextFontFamily(captured);
            };
            stack.Children.Add(btn);
        }
        ShowPopup(anchor, stack);
    }

    private void OpenFontSizePopup(UIElement anchor)
    {
        var stack = new StackPanel { Width = 78 };
        foreach (var size in RichTextDocumentConverter.AvailableFontSizes)
        {
            bool isSel = Math.Abs(size - _lastState.FontSize) < 0.5;
            var btn = CreatePopupMenuButton(size.ToString("0"), isSel);
            double captured = size;
            btn.Click += (_, _) =>
            {
                _dropdownPopup.IsOpen = false;
                _canvas.ApplyTextFontSize(captured);
            };
            stack.Children.Add(btn);
        }
        ShowPopup(anchor, stack);
    }

    private void OpenFontColorPopup(UIElement anchor)
    {
        var stack = new StackPanel { Width = 176 };
        var lbl = new TextBlock { Text = "Font Colour", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 2, 4, 6) };
        lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        stack.Children.Add(lbl);

        var grid = new UniformGrid { Columns = 4, Margin = new Thickness(2, 0, 2, 8) };
        foreach (var argb in FontColorSwatches)
        {
            grid.Children.Add(CreateColorSwatch(argb, isSelected: argb == _activeFontColorArgb, onClick: col =>
            {
                _dropdownPopup.IsOpen = false;
                _activeFontColorArgb = col;
                _fontColorIndicator.Background = RichTextDocumentConverter.ArgbToBrush(col);
                _canvas.ApplyTextFontColor(col);
            }));
        }
        stack.Children.Add(grid);

        var customBtn = CreatePopupMenuButton("🎨  More Colours...", isActive: false);
        customBtn.Click += (_, _) =>
        {
            _dropdownPopup.IsOpen = false;
            var picked = _openRgbaPicker(_activeFontColorArgb);
            if (picked is { } col)
            {
                _activeFontColorArgb = col;
                _fontColorIndicator.Background = RichTextDocumentConverter.ArgbToBrush(col);
                _canvas.ApplyTextFontColor(col);
            }
        };
        stack.Children.Add(customBtn);

        ShowPopup(anchor, stack);
    }

    private void OpenHighlightPopup(UIElement anchor)
    {
        var stack = new StackPanel { Width = 176 };
        var lbl = new TextBlock { Text = "Text Highlight", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 2, 4, 6) };
        lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        stack.Children.Add(lbl);

        var grid = new UniformGrid { Columns = 4, Margin = new Thickness(2, 0, 2, 8) };
        foreach (var argb in HighlightSwatches)
        {
            grid.Children.Add(CreateColorSwatch(argb, isSelected: argb == _activeHighlightArgb, onClick: col =>
            {
                _dropdownPopup.IsOpen = false;
                _activeHighlightArgb = col;
                _highlightColorIndicator.Background = RichTextDocumentConverter.ArgbToBrush(col);
                _canvas.ApplyTextHighlightColor(col);
            }));
        }
        stack.Children.Add(grid);

        var noHlBtn = CreatePopupMenuButton("✕  No Highlight", isActive: !_lastState.HasActiveHighlight);
        noHlBtn.Click += (_, _) =>
        {
            _dropdownPopup.IsOpen = false;
            _canvas.ApplyTextHighlightColor(0);
        };
        stack.Children.Add(noHlBtn);

        var customBtn = CreatePopupMenuButton("🎨  Custom Highlight...", isActive: false);
        customBtn.Click += (_, _) =>
        {
            _dropdownPopup.IsOpen = false;
            var picked = _openRgbaPicker(_activeHighlightArgb);
            if (picked is { } col)
            {
                _activeHighlightArgb = col;
                _highlightColorIndicator.Background = RichTextDocumentConverter.ArgbToBrush(col);
                _canvas.ApplyTextHighlightColor(col);
            }
        };
        stack.Children.Add(customBtn);

        ShowPopup(anchor, stack);
    }

    private void OpenScriptPopup(UIElement anchor)
    {
        var stack = new StackPanel { Width = 152 };

        var btnNormal = CreatePopupMenuButton("Normal (x)", _lastState.Script == TextScriptKind.Normal);
        btnNormal.Click += (_, _) => { _dropdownPopup.IsOpen = false; _canvas.ApplyTextScript(TextScriptKind.Normal); };
        var btnSuper = CreatePopupMenuButton("Superscript (x²)", _lastState.Script == TextScriptKind.Superscript);
        btnSuper.Click += (_, _) => { _dropdownPopup.IsOpen = false; _canvas.ApplyTextScript(TextScriptKind.Superscript); };
        var btnSub = CreatePopupMenuButton("Subscript (x₂)", _lastState.Script == TextScriptKind.Subscript);
        btnSub.Click += (_, _) => { _dropdownPopup.IsOpen = false; _canvas.ApplyTextScript(TextScriptKind.Subscript); };

        stack.Children.Add(btnNormal);
        stack.Children.Add(btnSuper);
        stack.Children.Add(btnSub);
        ShowPopup(anchor, stack);
    }

    private void OpenLineSpacingPopup(UIElement anchor)
    {
        var stack = new StackPanel { Width = 128 };
        foreach (var sp in RichTextDocumentConverter.AvailableLineSpacings)
        {
            bool isSel = Math.Abs(sp - _lastState.LineSpacing) < 0.06;
            var btn = CreatePopupMenuButton($"{sp:0.##}×  Spacing", isSel);
            double captured = sp;
            btn.Click += (_, _) =>
            {
                _dropdownPopup.IsOpen = false;
                _canvas.ApplyTextLineSpacing(captured);
            };
            stack.Children.Add(btn);
        }
        ShowPopup(anchor, stack);
    }

    private void OpenBoxBackgroundPopup(UIElement anchor)
    {
        var stack = new StackPanel { Width = 176 };
        var lbl = new TextBlock { Text = "Box Background", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 2, 4, 6) };
        lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        stack.Children.Add(lbl);

        var grid = new UniformGrid { Columns = 4, Margin = new Thickness(2, 0, 2, 8) };
        foreach (var argb in BoxBackgroundSwatches)
        {
            grid.Children.Add(CreateColorSwatch(argb, isSelected: argb == _lastState.BoxBackgroundArgb, onClick: col =>
            {
                _dropdownPopup.IsOpen = false;
                _activeBoxBgArgb = col;
                _boxBgIndicator.Background = RichTextDocumentConverter.ArgbToBrush(col);
                _canvas.ApplyTextBoxBackgroundColor(col);
            }));
        }
        stack.Children.Add(grid);

        var noneBtn = CreatePopupMenuButton("✕  No Background", isActive: (_lastState.BoxBackgroundArgb >> 24) == 0);
        noneBtn.Click += (_, _) =>
        {
            _dropdownPopup.IsOpen = false;
            _boxBgIndicator.Background = Brushes.Transparent;
            _canvas.ApplyTextBoxBackgroundColor(0);
        };
        stack.Children.Add(noneBtn);

        var customBtn = CreatePopupMenuButton("🎨  Custom Colour...", isActive: false);
        customBtn.Click += (_, _) =>
        {
            _dropdownPopup.IsOpen = false;
            var picked = _openRgbaPicker(_activeBoxBgArgb);
            if (picked is { } col)
            {
                _activeBoxBgArgb = col;
                _boxBgIndicator.Background = RichTextDocumentConverter.ArgbToBrush(col);
                _canvas.ApplyTextBoxBackgroundColor(col);
            }
        };
        stack.Children.Add(customBtn);

        ShowPopup(anchor, stack);
    }

    private void OpenBoxBorderPopup(UIElement anchor)
    {
        var stack = new StackPanel { Width = 200 };
        var lbl = new TextBlock { Text = "Box Border", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 2, 4, 6) };
        lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        stack.Children.Add(lbl);

        var grid = new UniformGrid { Columns = 4, Margin = new Thickness(2, 0, 2, 8) };
        foreach (var argb in BoxBorderSwatches)
        {
            grid.Children.Add(CreateColorSwatch(argb, isSelected: argb == _lastState.BoxBorderArgb, onClick: col =>
            {
                _dropdownPopup.IsOpen = false;
                _activeBoxBorderArgb = col;
                _boxBorderIndicator.Background = RichTextDocumentConverter.ArgbToBrush(col);
                _canvas.ApplyTextBoxBorderColor(col);
            }));
        }
        stack.Children.Add(grid);

        var noneBtn = CreatePopupMenuButton("✕  No Border", isActive: (_lastState.BoxBorderArgb >> 24) == 0);
        noneBtn.Click += (_, _) =>
        {
            _dropdownPopup.IsOpen = false;
            _boxBorderIndicator.Background = Brushes.Transparent;
            _canvas.ApplyTextBoxBorderColor(0);
        };
        stack.Children.Add(noneBtn);

        var customBtn = CreatePopupMenuButton("🎨  Custom Colour...", isActive: false);
        customBtn.Click += (_, _) =>
        {
            _dropdownPopup.IsOpen = false;
            var picked = _openRgbaPicker(_activeBoxBorderArgb);
            if (picked is { } col)
            {
                _activeBoxBorderArgb = col;
                _boxBorderIndicator.Background = RichTextDocumentConverter.ArgbToBrush(col);
                _canvas.ApplyTextBoxBorderColor(col);
            }
        };
        stack.Children.Add(customBtn);

        // Border Thickness pills
        var div1 = new Border { Height = 1, Margin = new Thickness(2, 6, 2, 6) };
        div1.SetResourceReference(Border.BackgroundProperty, "BorderDark");
        stack.Children.Add(div1);

        var lblThick = new TextBlock { Text = "Border Thickness", FontSize = 11, FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 0, 4, 4) };
        lblThick.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        stack.Children.Add(lblThick);

        var thickGrid = new UniformGrid { Columns = 4, Margin = new Thickness(2, 0, 2, 6) };
        double[] thicknesses = [1.0, 2.0, 3.5, 5.0];
        foreach (double t in thicknesses)
        {
            bool isSel = Math.Abs(_lastState.BoxBorderThickness - t) < 0.45;
            var btnT = new Button
            {
                Content = $"{t:0.#}px",
                Height = 26,
                Margin = new Thickness(2),
                Padding = new Thickness(2),
                FontSize = 11,
                Focusable = false,
                Style = (Style)Application.Current.FindResource(isSel ? "ActivePopupOptionButtonStyle" : "PopupOptionButtonStyle")
            };
            double capT = t;
            btnT.Click += (_, _) =>
            {
                _dropdownPopup.IsOpen = false;
                _canvas.ApplyTextBoxBorderThickness(capT);
            };
            thickGrid.Children.Add(btnT);
        }
        stack.Children.Add(thickGrid);

        // Corner Radius pills
        var lblRad = new TextBlock { Text = "Corner Radius", FontSize = 11, FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 2, 4, 4) };
        lblRad.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        stack.Children.Add(lblRad);

        var radGrid = new UniformGrid { Columns = 4, Margin = new Thickness(2, 0, 2, 2) };
        double[] radii = [0.0, 4.0, 10.0, 18.0];
        foreach (double r in radii)
        {
            bool isSel = Math.Abs(_lastState.BoxCornerRadius - r) < 1.5;
            var btnR = new Button
            {
                Content = r <= 0.1 ? "Sharp" : $"{r:0}px",
                Height = 26,
                Margin = new Thickness(2),
                Padding = new Thickness(2),
                FontSize = 11,
                Focusable = false,
                Style = (Style)Application.Current.FindResource(isSel ? "ActivePopupOptionButtonStyle" : "PopupOptionButtonStyle")
            };
            double capR = r;
            btnR.Click += (_, _) =>
            {
                _dropdownPopup.IsOpen = false;
                _canvas.ApplyTextBoxCornerRadius(capR);
            };
            radGrid.Children.Add(btnR);
        }
        stack.Children.Add(radGrid);

        ShowPopup(anchor, stack);
    }

    private void OpenEmojiPopup(UIElement anchor)
    {
        var picker = EmojiPickerPopup.Build(emoji =>
        {
            _dropdownPopup.IsOpen = false;
            _canvas.InsertEmojiText(emoji);
        });
        _dropdownPopup.PlacementTarget = anchor;
        _dropdownPopup.Child = picker;
        _dropdownPopup.IsOpen = true;
    }

    private void ShowPopup(UIElement anchor, UIElement content)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6),
            Child = content
        };
        card.SetResourceReference(Border.BackgroundProperty, "BgCardDark");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderDark");
        AppLocalization.TranslateVisualTree(card);

        _dropdownPopup.PlacementTarget = anchor;
        _dropdownPopup.Child = card;
        _dropdownPopup.IsOpen = true;
    }

    // ==================== UI BUILDERS ====================

    private static Button CreateDropdownBoxButton(TextBlock label, double width, string tooltip)
    {
        var dock = new DockPanel { Width = width - 16 };
        var arrow = new TextBlock { Text = "⌄", FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
        arrow.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedDark");
        DockPanel.SetDock(arrow, Dock.Right);
        dock.Children.Add(arrow);
        dock.Children.Add(label);

        var btn = new Button
        {
            Content = dock,
            Width = width,
            Height = 28,
            Padding = new Thickness(8, 0, 8, 0),
            ToolTip = tooltip,
            Focusable = false,
            Cursor = Cursors.Hand,
            Style = (Style)Application.Current.FindResource("RibbonToolButtonStyle")
        };
        btn.SetResourceReference(BorderBrushProperty, "BorderDark");
        btn.SetResourceReference(BackgroundProperty, "BgInputDark");
        return btn;
    }

    private static Button CreateIconButton(object content, string tooltip)
    {
        return new Button
        {
            Content = content,
            MinWidth = 28,
            Height = 28,
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(1, 0, 1, 0),
            ToolTip = tooltip,
            Focusable = false,
            Style = (Style)Application.Current.FindResource("RibbonToolButtonStyle")
        };
    }

    private static Button CreateChevronButton(string tooltip)
    {
        return new Button
        {
            Content = "⌄",
            Width = 16,
            Height = 28,
            Padding = new Thickness(0),
            Margin = new Thickness(-2, 0, 2, 0),
            FontSize = 10,
            ToolTip = tooltip,
            Focusable = false,
            Style = (Style)Application.Current.FindResource("RibbonToolButtonStyle")
        };
    }

    private static Button CreatePopupMenuButton(string text, bool isActive)
    {
        return new Button
        {
            Content = text,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(10, 6, 10, 6),
            FontSize = 12.5,
            Focusable = false,
            Style = (Style)Application.Current.FindResource(isActive ? "ActivePopupOptionButtonStyle" : "PopupOptionButtonStyle")
        };
    }

    private static Border CreateColorSwatch(uint argb, bool isSelected, Action<uint> onClick)
    {
        var swatch = new Border
        {
            Width = 30,
            Height = 26,
            CornerRadius = new CornerRadius(5),
            Background = RichTextDocumentConverter.ArgbToBrush(argb),
            BorderBrush = isSelected ? Brushes.White : new SolidColorBrush(Color.FromArgb(65, 160, 160, 170)),
            BorderThickness = new Thickness(isSelected ? 2 : 1),
            Margin = new Thickness(3),
            Cursor = Cursors.Hand
        };
        swatch.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            onClick(argb);
        };
        return swatch;
    }

    private static Border CreateDivider()
    {
        var div = new Border
        {
            Width = 1,
            Height = 20,
            Margin = new Thickness(7, 0, 7, 0)
        };
        div.SetResourceReference(Border.BackgroundProperty, "BorderDark");
        return div;
    }

    private static Viewbox CreateVectorGlyph(string pathData, double size)
    {
        var c = new Canvas { Width = 24, Height = 24 };
        var path = new Path
        {
            Data = Geometry.Parse(pathData),
            StrokeThickness = 1.9,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Fill = Brushes.Transparent
        };
        path.SetResourceReference(Shape.StrokeProperty, "TextPrimaryDark");
        c.Children.Add(path);
        return new Viewbox { Width = size, Height = size, Child = c };
    }
}
