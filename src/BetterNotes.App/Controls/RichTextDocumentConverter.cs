using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using BetterNotes.App.Rendering;
using BetterNotes.Core.Models;

namespace BetterNotes.App.Controls;

public sealed class RichTextFormatState
{
    public string FontFamily { get; set; } = "Calibri";
    public double FontSize { get; set; } = 16.0;
    public uint ColorArgb { get; set; } = 0xFF1E293B;
    public uint HighlightArgb { get; set; } = 0xFFFFFF00;
    public bool HasActiveHighlight { get; set; }
    public bool Bold { get; set; }
    public bool Italic { get; set; }
    public bool Underline { get; set; }
    public bool Strikethrough { get; set; }
    public TextScriptKind Script { get; set; } = TextScriptKind.Normal;
    public TextAlignmentKind Alignment { get; set; } = TextAlignmentKind.Left;
    public ListMarkerKind ListMarker { get; set; } = ListMarkerKind.None;
    public double LineSpacing { get; set; } = 1.25;
    public uint BoxBackgroundArgb { get; set; }
    public uint BoxBorderArgb { get; set; }
    public double BoxBorderThickness { get; set; } = 1.4;
    public double BoxCornerRadius { get; set; } = 4.0;
}

/// <summary>
/// Converts cleanly between portable TextNote rich-text models and WPF FlowDocument (RichTextBox),
/// and provides Word-style per-selection formatting commands.
/// </summary>
public static class RichTextDocumentConverter
{
    public static readonly string[] AvailableFonts =
    [
        "Calibri",
        "Segoe UI",
        "Arial",
        "Times New Roman",
        "Georgia",
        "Cambria",
        "Cambria Math",
        "Consolas",
        "Verdana",
        "Comic Sans MS"
    ];

    public static readonly double[] AvailableFontSizes =
    [
        8, 9, 10, 11, 12, 14, 16, 18, 20, 24, 28, 36, 48, 72
    ];

    public static readonly double[] AvailableLineSpacings =
    [
        1.0, 1.15, 1.25, 1.5, 2.0
    ];

    public static FlowDocument BuildFlowDocument(TextNote note)
    {
        var doc = new FlowDocument
        {
            PagePadding = new Thickness(RichTextRenderer.PadX, RichTextRenderer.PadY, RichTextRenderer.PadX, RichTextRenderer.PadY),
            FontFamily = new FontFamily(string.IsNullOrWhiteSpace(note.FontFamily) ? "Calibri" : note.FontFamily),
            FontSize = note.FontSize > 0 ? note.FontSize : 16.0,
            Foreground = ArgbToBrush(note.ColorArgb == 0 ? 0xFF1E293Bu : note.ColorArgb),
            Background = Brushes.Transparent
        };

        var paragraphs = note.GetEffectiveParagraphs();
        if (paragraphs.Count == 0)
        {
            doc.Blocks.Add(new Paragraph { Margin = new Thickness(0) });
            return doc;
        }

        List? activeList = null;
        ListMarkerKind activeListKind = ListMarkerKind.None;

        foreach (var pModel in paragraphs)
        {
            var para = CreateWpfParagraph(pModel, note);

            if (pModel.ListMarker != ListMarkerKind.None)
            {
                if (activeList == null || activeListKind != pModel.ListMarker)
                {
                    activeList = new List
                    {
                        MarkerStyle = pModel.ListMarker == ListMarkerKind.Bullet ? TextMarkerStyle.Disc : TextMarkerStyle.Decimal,
                        Margin = new Thickness(0),
                        Padding = new Thickness(RichTextRenderer.MarkerGutterWorld, 0, 0, 0)
                    };
                    activeListKind = pModel.ListMarker;
                    doc.Blocks.Add(activeList);
                }

                activeList.ListItems.Add(new ListItem(para) { Margin = new Thickness(0) });
            }
            else
            {
                activeList = null;
                activeListKind = ListMarkerKind.None;
                doc.Blocks.Add(para);
            }
        }

        return doc;
    }

    private static Paragraph CreateWpfParagraph(RichTextParagraph pModel, TextNote note)
    {
        double maxFont = pModel.Runs.Count > 0
            ? pModel.Runs.Max(r => r.FontSize > 0 ? r.FontSize : note.FontSize)
            : (note.FontSize > 0 ? note.FontSize : 16.0);
        double spacing = pModel.LineSpacing > 0.5 ? pModel.LineSpacing : 1.25;

        var para = new Paragraph
        {
            Margin = new Thickness(Math.Clamp(pModel.IndentLevel, 0, 6) * RichTextRenderer.IndentStepWorld, 0, 0, 0),
            TextAlignment = pModel.Alignment switch
            {
                TextAlignmentKind.Center => TextAlignment.Center,
                TextAlignmentKind.Right => TextAlignment.Right,
                _ => TextAlignment.Left
            },
            LineHeight = Math.Max(10.0, maxFont * spacing),
            LineStackingStrategy = LineStackingStrategy.MaxHeight
        };

        foreach (var rModel in pModel.Runs)
        {
            var run = new Run(rModel.Text)
            {
                FontFamily = new FontFamily(string.IsNullOrWhiteSpace(rModel.FontFamily) ? "Calibri" : rModel.FontFamily),
                FontSize = Math.Clamp(rModel.FontSize > 0 ? rModel.FontSize : 16.0, 6.0, 144.0),
                Foreground = ArgbToBrush(rModel.ColorArgb == 0 ? 0xFF1E293Bu : rModel.ColorArgb),
                FontWeight = rModel.Bold ? FontWeights.Bold : FontWeights.Normal,
                FontStyle = rModel.Italic ? FontStyles.Italic : FontStyles.Normal,
                BaselineAlignment = rModel.Script switch
                {
                    TextScriptKind.Superscript => BaselineAlignment.Superscript,
                    TextScriptKind.Subscript => BaselineAlignment.Subscript,
                    _ => BaselineAlignment.Baseline
                }
            };

            if ((rModel.HighlightArgb >> 24) > 0)
            {
                run.Background = ArgbToBrush(rModel.HighlightArgb);
            }

            if (rModel.Underline || rModel.Strikethrough)
            {
                var decos = new TextDecorationCollection();
                if (rModel.Underline) decos.Add(TextDecorations.Underline);
                if (rModel.Strikethrough) decos.Add(TextDecorations.Strikethrough);
                run.TextDecorations = decos;
            }

            para.Inlines.Add(run);
        }

        return para;
    }

    public static void SyncFlowDocumentToNote(FlowDocument doc, TextNote note)
    {
        var extracted = new List<RichTextParagraph>();
        foreach (var block in doc.Blocks)
        {
            ExtractBlock(block, ListMarkerKind.None, 0, extracted, note);
        }

        if (extracted.Count == 0)
        {
            extracted.Add(new RichTextParagraph());
        }

        note.Paragraphs = extracted;
        note.Text = note.ComputePlainText();

        var firstRun = extracted.SelectMany(p => p.Runs).FirstOrDefault(r => !string.IsNullOrEmpty(r.Text));
        if (firstRun != null)
        {
            note.FontFamily = firstRun.FontFamily;
            note.FontSize = firstRun.FontSize;
            note.ColorArgb = firstRun.ColorArgb;
        }
    }

    private static void ExtractBlock(
        Block block,
        ListMarkerKind inheritedListKind,
        int extraIndent,
        List<RichTextParagraph> output,
        TextNote note)
    {
        if (block is Paragraph para)
        {
            var runs = new List<RichTextRun>();
            var defaultRun = new RichTextRun
            {
                FontFamily = para.FontFamily?.Source ?? note.FontFamily ?? "Calibri",
                FontSize = para.FontSize > 0 ? para.FontSize : (note.FontSize > 0 ? note.FontSize : 16.0),
                ColorArgb = BrushToArgb(para.Foreground, note.ColorArgb == 0 ? 0xFF1E293Bu : note.ColorArgb),
                Bold = para.FontWeight >= FontWeights.SemiBold,
                Italic = para.FontStyle == FontStyles.Italic
            };

            ExtractInlines(para.Inlines, defaultRun, runs);
            MergeAdjacentRuns(runs);

            double maxFont = runs.Count > 0 ? runs.Max(r => r.FontSize) : defaultRun.FontSize;
            double spacing = !double.IsNaN(para.LineHeight) && para.LineHeight > 0 && maxFont > 0
                ? Math.Clamp(para.LineHeight / maxFont, 0.9, 2.5)
                : 1.25;

            int marginIndent = (int)Math.Round(Math.Max(0, para.Margin.Left) / RichTextRenderer.IndentStepWorld);

            output.Add(new RichTextParagraph
            {
                Runs = runs,
                Alignment = para.TextAlignment switch
                {
                    TextAlignment.Center => TextAlignmentKind.Center,
                    TextAlignment.Right => TextAlignmentKind.Right,
                    _ => TextAlignmentKind.Left
                },
                ListMarker = inheritedListKind,
                IndentLevel = Math.Clamp(marginIndent + extraIndent, 0, 6),
                LineSpacing = Math.Round(spacing, 2)
            });
        }
        else if (block is List list)
        {
            var listKind = list.MarkerStyle is TextMarkerStyle.Decimal or TextMarkerStyle.LowerLatin or TextMarkerStyle.UpperLatin or TextMarkerStyle.LowerRoman or TextMarkerStyle.UpperRoman
                ? ListMarkerKind.Numbered
                : ListMarkerKind.Bullet;

            foreach (var item in list.ListItems)
            {
                foreach (var child in item.Blocks)
                {
                    ExtractBlock(child, listKind, extraIndent, output, note);
                }
            }
        }
    }

    private static void ExtractInlines(InlineCollection inlines, RichTextRun inherited, List<RichTextRun> output)
    {
        foreach (var inline in inlines)
        {
            var style = inherited.Clone();
            if (inline.ReadLocalValue(TextElement.FontFamilyProperty) != DependencyProperty.UnsetValue && inline.FontFamily != null)
            {
                style.FontFamily = inline.FontFamily.Source;
            }
            if (inline.ReadLocalValue(TextElement.FontSizeProperty) != DependencyProperty.UnsetValue && inline.FontSize > 0)
            {
                style.FontSize = inline.FontSize;
            }
            if (inline.ReadLocalValue(TextElement.ForegroundProperty) != DependencyProperty.UnsetValue)
            {
                style.ColorArgb = BrushToArgb(inline.Foreground, style.ColorArgb);
            }
            if (inline.ReadLocalValue(TextElement.BackgroundProperty) != DependencyProperty.UnsetValue)
            {
                style.HighlightArgb = BrushToArgb(inline.Background, 0);
            }
            if (inline.ReadLocalValue(TextElement.FontWeightProperty) != DependencyProperty.UnsetValue)
            {
                style.Bold = inline.FontWeight >= FontWeights.SemiBold;
            }
            if (inline.ReadLocalValue(TextElement.FontStyleProperty) != DependencyProperty.UnsetValue)
            {
                style.Italic = inline.FontStyle == FontStyles.Italic;
            }
            if (inline.ReadLocalValue(Inline.BaselineAlignmentProperty) != DependencyProperty.UnsetValue)
            {
                style.Script = inline.BaselineAlignment switch
                {
                    BaselineAlignment.Superscript => TextScriptKind.Superscript,
                    BaselineAlignment.Subscript => TextScriptKind.Subscript,
                    _ => TextScriptKind.Normal
                };
            }
            if (inline.ReadLocalValue(Inline.TextDecorationsProperty) != DependencyProperty.UnsetValue && inline.TextDecorations != null)
            {
                foreach (var deco in inline.TextDecorations)
                {
                    if (deco.Location == TextDecorationLocation.Underline) style.Underline = true;
                    if (deco.Location == TextDecorationLocation.Strikethrough) style.Strikethrough = true;
                }
            }

            if (inline is Bold) style.Bold = true;
            if (inline is Italic) style.Italic = true;
            if (inline is Underline) style.Underline = true;

            if (inline is Run run)
            {
                style.Text = run.Text ?? string.Empty;
                output.Add(style);
            }
            else if (inline is LineBreak)
            {
                style.Text = "\n";
                output.Add(style);
            }
            else if (inline is Span span)
            {
                ExtractInlines(span.Inlines, style, output);
            }
        }
    }

    private static void MergeAdjacentRuns(List<RichTextRun> runs)
    {
        for (int i = runs.Count - 1; i > 0; i--)
        {
            var prev = runs[i - 1];
            var cur = runs[i];
            if (string.Equals(prev.FontFamily, cur.FontFamily, StringComparison.OrdinalIgnoreCase) &&
                Math.Abs(prev.FontSize - cur.FontSize) < 0.01 &&
                prev.ColorArgb == cur.ColorArgb &&
                prev.HighlightArgb == cur.HighlightArgb &&
                prev.Bold == cur.Bold &&
                prev.Italic == cur.Italic &&
                prev.Underline == cur.Underline &&
                prev.Strikethrough == cur.Strikethrough &&
                prev.Script == cur.Script)
            {
                prev.Text += cur.Text;
                runs.RemoveAt(i);
            }
        }
    }

    // ==================== SELECTION FORMAT INSPECTION & COMMANDS ====================

    public static RichTextFormatState ReadSelectionState(RichTextBox rtb, uint fallbackColor, uint lastHighlightColor)
    {
        var sel = rtb.Selection;
        var state = new RichTextFormatState
        {
            ColorArgb = fallbackColor,
            HighlightArgb = lastHighlightColor
        };

        if (sel.GetPropertyValue(TextElement.FontFamilyProperty) is FontFamily ff)
        {
            state.FontFamily = ff.Source;
        }
        if (sel.GetPropertyValue(TextElement.FontSizeProperty) is double fs && fs > 0)
        {
            state.FontSize = Math.Round(fs, 1);
        }
        if (sel.GetPropertyValue(TextElement.ForegroundProperty) is SolidColorBrush fg)
        {
            state.ColorArgb = ColorToArgb(fg.Color);
        }
        if (sel.GetPropertyValue(TextElement.BackgroundProperty) is SolidColorBrush bg && bg.Color.A > 0)
        {
            state.HighlightArgb = ColorToArgb(bg.Color);
            state.HasActiveHighlight = true;
        }
        if (sel.GetPropertyValue(TextElement.FontWeightProperty) is FontWeight fw)
        {
            state.Bold = fw >= FontWeights.SemiBold;
        }
        if (sel.GetPropertyValue(TextElement.FontStyleProperty) is FontStyle fst)
        {
            state.Italic = fst == FontStyles.Italic;
        }
        if (sel.GetPropertyValue(Inline.TextDecorationsProperty) is TextDecorationCollection decos)
        {
            foreach (var d in decos)
            {
                if (d.Location == TextDecorationLocation.Underline) state.Underline = true;
                if (d.Location == TextDecorationLocation.Strikethrough) state.Strikethrough = true;
            }
        }
        if (sel.GetPropertyValue(Inline.BaselineAlignmentProperty) is BaselineAlignment ba)
        {
            state.Script = ba switch
            {
                BaselineAlignment.Superscript => TextScriptKind.Superscript,
                BaselineAlignment.Subscript => TextScriptKind.Subscript,
                _ => TextScriptKind.Normal
            };
        }

        var para = sel.Start.Paragraph;
        if (para != null)
        {
            state.Alignment = para.TextAlignment switch
            {
                TextAlignment.Center => TextAlignmentKind.Center,
                TextAlignment.Right => TextAlignmentKind.Right,
                _ => TextAlignmentKind.Left
            };

            if (para.Parent is ListItem li && li.Parent is List list)
            {
                state.ListMarker = list.MarkerStyle == TextMarkerStyle.Decimal
                    ? ListMarkerKind.Numbered
                    : ListMarkerKind.Bullet;
            }

            if (!double.IsNaN(para.LineHeight) && para.LineHeight > 0 && state.FontSize > 0)
            {
                state.LineSpacing = Math.Round(Math.Clamp(para.LineHeight / state.FontSize, 1.0, 2.0), 2);
            }
        }

        return state;
    }

    public static void ApplyFontFamily(RichTextBox rtb, string fontFamily)
        => rtb.Selection.ApplyPropertyValue(TextElement.FontFamilyProperty, new FontFamily(fontFamily));

    public static void ApplyFontSize(RichTextBox rtb, double fontSize)
        => rtb.Selection.ApplyPropertyValue(TextElement.FontSizeProperty, Math.Clamp(fontSize, 6.0, 144.0));

    public static void ToggleBold(RichTextBox rtb)
    {
        bool isBold = rtb.Selection.GetPropertyValue(TextElement.FontWeightProperty) is FontWeight fw && fw >= FontWeights.SemiBold;
        rtb.Selection.ApplyPropertyValue(TextElement.FontWeightProperty, isBold ? FontWeights.Normal : FontWeights.Bold);
    }

    public static void ToggleItalic(RichTextBox rtb)
    {
        bool isItalic = rtb.Selection.GetPropertyValue(TextElement.FontStyleProperty) is FontStyle fs && fs == FontStyles.Italic;
        rtb.Selection.ApplyPropertyValue(TextElement.FontStyleProperty, isItalic ? FontStyles.Normal : FontStyles.Italic);
    }

    public static void ToggleDecoration(RichTextBox rtb, TextDecorationLocation location)
    {
        bool hasUnderline = false;
        bool hasStrike = false;
        if (rtb.Selection.GetPropertyValue(Inline.TextDecorationsProperty) is TextDecorationCollection existing)
        {
            foreach (var d in existing)
            {
                if (d.Location == TextDecorationLocation.Underline) hasUnderline = true;
                if (d.Location == TextDecorationLocation.Strikethrough) hasStrike = true;
            }
        }

        if (location == TextDecorationLocation.Underline) hasUnderline = !hasUnderline;
        if (location == TextDecorationLocation.Strikethrough) hasStrike = !hasStrike;

        var next = new TextDecorationCollection();
        if (hasUnderline) next.Add(TextDecorations.Underline);
        if (hasStrike) next.Add(TextDecorations.Strikethrough);
        rtb.Selection.ApplyPropertyValue(Inline.TextDecorationsProperty, next);
    }

    public static void ApplyFontColor(RichTextBox rtb, uint argb)
        => rtb.Selection.ApplyPropertyValue(TextElement.ForegroundProperty, ArgbToBrush(argb));

    public static void ApplyHighlightColor(RichTextBox rtb, uint argb)
    {
        if ((argb >> 24) == 0)
        {
            rtb.Selection.ApplyPropertyValue(TextElement.BackgroundProperty, Brushes.Transparent);
        }
        else
        {
            rtb.Selection.ApplyPropertyValue(TextElement.BackgroundProperty, ArgbToBrush(argb));
        }
    }

    public static void ApplyScript(RichTextBox rtb, TextScriptKind script)
    {
        var ba = script switch
        {
            TextScriptKind.Superscript => BaselineAlignment.Superscript,
            TextScriptKind.Subscript => BaselineAlignment.Subscript,
            _ => BaselineAlignment.Baseline
        };
        rtb.Selection.ApplyPropertyValue(Inline.BaselineAlignmentProperty, ba);
    }

    public static void ClearFormatting(RichTextBox rtb, string defaultFamily, double defaultSize, uint defaultColorArgb)
    {
        var sel = rtb.Selection;
        sel.ApplyPropertyValue(TextElement.FontFamilyProperty, new FontFamily(defaultFamily));
        sel.ApplyPropertyValue(TextElement.FontSizeProperty, defaultSize);
        sel.ApplyPropertyValue(TextElement.ForegroundProperty, ArgbToBrush(defaultColorArgb));
        sel.ApplyPropertyValue(TextElement.BackgroundProperty, Brushes.Transparent);
        sel.ApplyPropertyValue(TextElement.FontWeightProperty, FontWeights.Normal);
        sel.ApplyPropertyValue(TextElement.FontStyleProperty, FontStyles.Normal);
        sel.ApplyPropertyValue(Inline.TextDecorationsProperty, new TextDecorationCollection());
        sel.ApplyPropertyValue(Inline.BaselineAlignmentProperty, BaselineAlignment.Baseline);
    }

    public static void ToggleBullets(RichTextBox rtb)
        => EditingCommands.ToggleBullets.Execute(null, rtb);

    public static void ToggleNumbering(RichTextBox rtb)
        => EditingCommands.ToggleNumbering.Execute(null, rtb);

    public static void ChangeIndent(RichTextBox rtb, int delta)
    {
        foreach (var para in GetSelectedParagraphs(rtb))
        {
            int cur = (int)Math.Round(Math.Max(0, para.Margin.Left) / RichTextRenderer.IndentStepWorld);
            int next = Math.Clamp(cur + delta, 0, 6);
            para.Margin = new Thickness(next * RichTextRenderer.IndentStepWorld, para.Margin.Top, para.Margin.Right, para.Margin.Bottom);
        }
    }

    public static void ApplyAlignment(RichTextBox rtb, TextAlignmentKind alignment)
    {
        var ta = alignment switch
        {
            TextAlignmentKind.Center => TextAlignment.Center,
            TextAlignmentKind.Right => TextAlignment.Right,
            _ => TextAlignment.Left
        };
        foreach (var para in GetSelectedParagraphs(rtb))
        {
            para.TextAlignment = ta;
        }
    }

    public static void ApplyLineSpacing(RichTextBox rtb, double multiplier)
    {
        double clamped = Math.Clamp(multiplier, 0.9, 2.5);
        foreach (var para in GetSelectedParagraphs(rtb))
        {
            double maxFont = para.FontSize > 0 ? para.FontSize : 16.0;
            foreach (var inline in para.Inlines)
            {
                if (inline.FontSize > maxFont) maxFont = inline.FontSize;
            }
            para.LineHeight = Math.Max(10.0, maxFont * clamped);
            para.LineStackingStrategy = LineStackingStrategy.MaxHeight;
        }
    }

    private static List<Paragraph> GetSelectedParagraphs(RichTextBox rtb)
    {
        var result = new List<Paragraph>();
        var startPara = rtb.Selection.Start.Paragraph;
        var endPara = rtb.Selection.End.Paragraph;
        if (startPara == null) return result;

        var allParas = new List<Paragraph>();
        CollectParagraphs(rtb.Document.Blocks, allParas);

        int idxStart = allParas.IndexOf(startPara);
        int idxEnd = endPara != null ? allParas.IndexOf(endPara) : idxStart;
        if (idxStart < 0) return [startPara];
        if (idxEnd < idxStart) (idxStart, idxEnd) = (idxEnd, idxStart);

        for (int i = idxStart; i <= idxEnd && i < allParas.Count; i++)
        {
            result.Add(allParas[i]);
        }
        return result;
    }

    private static void CollectParagraphs(BlockCollection blocks, List<Paragraph> output)
    {
        foreach (var b in blocks)
        {
            if (b is Paragraph p) output.Add(p);
            else if (b is List list)
            {
                foreach (var li in list.ListItems)
                {
                    CollectParagraphs(li.Blocks, output);
                }
            }
        }
    }

    public static SolidColorBrush ArgbToBrush(uint argb)
    {
        byte a = (byte)((argb >> 24) & 0xFF);
        byte r = (byte)((argb >> 16) & 0xFF);
        byte g = (byte)((argb >> 8) & 0xFF);
        byte b = (byte)(argb & 0xFF);
        return new SolidColorBrush(Color.FromArgb(a, r, g, b));
    }

    public static uint BrushToArgb(Brush? brush, uint fallback)
    {
        if (brush is SolidColorBrush scb)
        {
            return ColorToArgb(scb.Color);
        }
        return fallback;
    }

    public static uint ColorToArgb(Color c)
        => ((uint)c.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
}
