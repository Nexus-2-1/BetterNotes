using System.Collections.Concurrent;
using BetterNotes.Core.Models;
using SkiaSharp;

namespace BetterNotes.App.Rendering;

/// <summary>
/// Shared SkiaSharp rich-text layout and rendering engine used by both the live canvas
/// (completely transparent, auto-sized to content) and the vector PDF exporter.
/// </summary>
public static class RichTextRenderer
{
    public const double PadX = 4.0;
    public const double PadY = 3.0;
    public const double IndentStepWorld = 22.0;
    public const double MarkerGutterWorld = 20.0;
    public const double DefaultMaxAutoWidth = 760.0;

    private static readonly ConcurrentDictionary<(string Family, bool Bold, bool Italic), SKTypeface> TypefaceCache = new();

    private sealed record StyledChunk(
        string Text,
        RichTextRun Style,
        float EffectiveFontSize,
        float Width,
        float Ascent,
        float Descent);

    private sealed class VisualLine
    {
        public List<StyledChunk> Chunks { get; } = [];
        public float TotalWidth { get; set; }
        public float MaxAscent { get; set; }
        public float MaxDescent { get; set; }
        public float MaxBaseFontSize { get; set; }
        public string? ListMarkerText { get; set; }
        public uint ListMarkerColorArgb { get; set; } = 0xFF1E293B;
        public string ListMarkerFontFamily { get; set; } = "Calibri";
        public float ListMarkerFontSize { get; set; } = 16f;
        public float IndentOffset { get; set; }
        public TextAlignmentKind Alignment { get; set; }
        public double LineSpacing { get; set; } = 1.25;
    }

    private static SKTypeface GetTypeface(string? family, bool bold, bool italic)
    {
        string normalized = string.IsNullOrWhiteSpace(family) ? "Calibri" : family.Trim();
        return TypefaceCache.GetOrAdd((normalized, bold, italic), key =>
        {
            var weight = key.Bold ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal;
            var slant = key.Italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright;
            var style = new SKFontStyle(weight, SKFontStyleWidth.Normal, slant);
            return SKTypeface.FromFamilyName(key.Family, style)
                   ?? SKTypeface.FromFamilyName("Segoe UI", style)
                   ?? SKTypeface.Default;
        });
    }

    /// <summary>
    /// Measures the exact tight bounding box (in world DIPs) required to render the note without clipping.
    /// </summary>
    public static (double Width, double Height) MeasureNoteSize(TextNote note, double maxWidth = DefaultMaxAutoWidth)
    {
        double wrapWidth = Math.Max(80.0, maxWidth - (PadX * 2));
        var lines = LayoutParagraphs(note, wrapWidth);

        double maxLineRight = 0;
        double totalY = 0;

        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            double lineRight = line.IndentOffset + line.TotalWidth;
            if (lineRight > maxLineRight) maxLineRight = lineRight;

            double lineHeight = Math.Max(line.MaxBaseFontSize * 1.15, line.MaxAscent + line.MaxDescent) * Math.Clamp(line.LineSpacing, 0.9, 3.0);
            totalY += lineHeight;
        }

        double minHeight = Math.Max(26.0, (note.FontSize > 0 ? note.FontSize : 16.0) * 1.55);
        double w = Math.Clamp(maxLineRight + (PadX * 2) + 8.0, 44.0, maxWidth);
        double h = Math.Max(minHeight, totalY + (PadY * 2) + 4.0);
        return (w, h);
    }

    /// <summary>
    /// Draws a TextNote onto the Skia canvas, including optional box background and border.
    /// </summary>
    public static void DrawTextNote(SKCanvas canvas, TextNote note)
    {
        bool rotated = Math.Abs(note.RotationDegrees) > 0.05;
        if (rotated)
        {
            canvas.Save();
            canvas.RotateDegrees((float)note.RotationDegrees, (float)(note.X + note.Width * 0.5), (float)(note.Y + note.Height * 0.5));
        }

        bool hasBg = (note.BackgroundColorArgb >> 24) > 0;
        bool hasBorder = (note.BorderColorArgb >> 24) > 0;
        if (hasBg || hasBorder)
        {
            var boxRect = new SKRect(
                (float)note.X,
                (float)note.Y,
                (float)(note.X + Math.Max(24.0, note.Width)),
                (float)(note.Y + Math.Max(20.0, note.Height)));
            float radius = (float)Math.Clamp(note.CornerRadius, 0.0, 32.0);

            if (hasBg)
            {
                using var bgPaint = new SKPaint
                {
                    Color = new SKColor(note.BackgroundColorArgb),
                    Style = SKPaintStyle.Fill,
                    IsAntialias = true
                };
                canvas.DrawRoundRect(boxRect, radius, radius, bgPaint);
            }

            if (hasBorder)
            {
                using var borderPaint = new SKPaint
                {
                    Color = new SKColor(note.BorderColorArgb),
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = (float)Math.Clamp(note.BorderThickness > 0 ? note.BorderThickness : 1.4, 0.5, 12.0),
                    IsAntialias = true
                };
                canvas.DrawRoundRect(boxRect, radius, radius, borderPaint);
            }
        }

        double availWidth = Math.Max(36.0, note.Width - (PadX * 2));
        var lines = LayoutParagraphs(note, availWidth);
        if (lines.Count == 0)
        {
            if (rotated) canvas.Restore();
            return;
        }

        float xBase = (float)(note.X + PadX);
        float yCursor = (float)(note.Y + PadY);

        using var highlightPaint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
        using var textPaint = new SKPaint { IsAntialias = true };
        using var decoPaint = new SKPaint { Style = SKPaintStyle.Stroke, IsAntialias = true };

        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            float lineHeight = (float)(Math.Max(line.MaxBaseFontSize * 1.15, line.MaxAscent + line.MaxDescent) * Math.Clamp(line.LineSpacing, 0.9, 3.0));
            float baselineY = yCursor + line.MaxAscent + ((lineHeight - (line.MaxAscent + line.MaxDescent)) * 0.25f);

            float usableW = (float)Math.Max(10.0, availWidth - line.IndentOffset);
            float alignShift = line.Alignment switch
            {
                TextAlignmentKind.Center => Math.Max(0f, (usableW - line.TotalWidth) * 0.5f),
                TextAlignmentKind.Right => Math.Max(0f, usableW - line.TotalWidth),
                _ => 0f
            };

            float curX = xBase + line.IndentOffset + alignShift;

            // Draw list bullet or number in the left gutter
            if (!string.IsNullOrEmpty(line.ListMarkerText))
            {
                using var markerFont = new SKFont(GetTypeface(line.ListMarkerFontFamily, bold: false, italic: false), line.ListMarkerFontSize);
                textPaint.Color = new SKColor(line.ListMarkerColorArgb);
                float markerX = xBase + Math.Max(0f, line.IndentOffset - (float)MarkerGutterWorld);
                canvas.DrawText(line.ListMarkerText, markerX, baselineY, SKTextAlign.Left, markerFont, textPaint);
            }

            foreach (var chunk in line.Chunks)
            {
                float scriptOffsetY = chunk.Style.Script switch
                {
                    TextScriptKind.Superscript => -line.MaxBaseFontSize * 0.34f,
                    TextScriptKind.Subscript => line.MaxBaseFontSize * 0.18f,
                    _ => 0f
                };

                float drawBaseline = baselineY + scriptOffsetY;

                // 1. Per-run highlight background
                if ((chunk.Style.HighlightArgb >> 24) > 0)
                {
                    highlightPaint.Color = new SKColor(chunk.Style.HighlightArgb);
                    var hlRect = new SKRect(
                        curX,
                        drawBaseline - chunk.Ascent - 1f,
                        curX + chunk.Width,
                        drawBaseline + chunk.Descent + 1f);
                    canvas.DrawRect(hlRect, highlightPaint);
                }

                // 2. Text glyphs
                var tf = GetTypeface(chunk.Style.FontFamily, chunk.Style.Bold, chunk.Style.Italic);
                using var font = new SKFont(tf, chunk.EffectiveFontSize);
                var runColor = new SKColor(chunk.Style.ColorArgb == 0 ? 0xFF1E293Bu : chunk.Style.ColorArgb);
                textPaint.Color = runColor;

                if (!string.IsNullOrEmpty(chunk.Text))
                {
                    canvas.DrawText(chunk.Text, curX, drawBaseline, SKTextAlign.Left, font, textPaint);
                }

                // 3. Underline & Strikethrough
                if (chunk.Style.Underline || chunk.Style.Strikethrough)
                {
                    decoPaint.Color = runColor;
                    decoPaint.StrokeWidth = Math.Max(1.0f, chunk.EffectiveFontSize * 0.07f);

                    if (chunk.Style.Underline)
                    {
                        float uy = drawBaseline + Math.Max(1.5f, chunk.EffectiveFontSize * 0.12f);
                        canvas.DrawLine(curX, uy, curX + chunk.Width, uy, decoPaint);
                    }
                    if (chunk.Style.Strikethrough)
                    {
                        float sy = drawBaseline - (chunk.Ascent * 0.36f);
                        canvas.DrawLine(curX, sy, curX + chunk.Width, sy, decoPaint);
                    }
                }

                curX += chunk.Width;
            }

            yCursor += lineHeight;
        }

        if (rotated) canvas.Restore();
    }

    /// <summary>
    /// Searches a rich TextNote for all case-insensitive occurrences of query and returns
    /// exact world-space highlight rectangles aligned with the laid-out text runs.
    /// </summary>
    public static List<PdfSearchMatch> FindTextMatches(TextNote note, string query)
    {
        var results = new List<PdfSearchMatch>();
        if (string.IsNullOrWhiteSpace(query)) return results;

        string needle = query.Trim();
        double availWidth = Math.Max(36.0, note.Width - (PadX * 2));
        var lines = LayoutParagraphs(note, availWidth);
        if (lines.Count == 0) return results;

        // Build flat searchable text + per-character WorldRect map across all visual lines
        var sb = new System.Text.StringBuilder();
        var charRects = new List<WorldRect>();

        float xBase = (float)(note.X + PadX);
        float yCursor = (float)(note.Y + PadY);

        for (int lineIdx = 0; lineIdx < lines.Count; lineIdx++)
        {
            var line = lines[lineIdx];
            float lineHeight = (float)(Math.Max(line.MaxBaseFontSize * 1.15, line.MaxAscent + line.MaxDescent) * Math.Clamp(line.LineSpacing, 0.9, 3.0));
            float baselineY = yCursor + line.MaxAscent + ((lineHeight - (line.MaxAscent + line.MaxDescent)) * 0.25f);

            float usableW = (float)Math.Max(10.0, availWidth - line.IndentOffset);
            float alignShift = line.Alignment switch
            {
                TextAlignmentKind.Center => Math.Max(0f, (usableW - line.TotalWidth) * 0.5f),
                TextAlignmentKind.Right => Math.Max(0f, usableW - line.TotalWidth),
                _ => 0f
            };

            float curX = xBase + line.IndentOffset + alignShift;

            if (lineIdx > 0)
            {
                sb.Append('\n');
                charRects.Add(default);
            }

            foreach (var chunk in line.Chunks)
            {
                if (string.IsNullOrEmpty(chunk.Text)) continue;

                float scriptOffsetY = chunk.Style.Script switch
                {
                    TextScriptKind.Superscript => -line.MaxBaseFontSize * 0.34f,
                    TextScriptKind.Subscript => line.MaxBaseFontSize * 0.18f,
                    _ => 0f
                };
                float drawBaseline = baselineY + scriptOffsetY;
                double rectTop = drawBaseline - chunk.Ascent - 1.0;
                double rectBottom = drawBaseline + chunk.Descent + 1.0;

                var tf = GetTypeface(chunk.Style.FontFamily, chunk.Style.Bold, chunk.Style.Italic);
                using var font = new SKFont(tf, chunk.EffectiveFontSize);

                float runOffset = 0f;
                for (int c = 0; c < chunk.Text.Length; c++)
                {
                    float nextOffset = font.MeasureText(chunk.Text.AsSpan(0, c + 1));
                    double l = curX + runOffset;
                    double r = curX + Math.Max(runOffset + 1f, nextOffset);
                    sb.Append(chunk.Text[c]);
                    charRects.Add(new WorldRect(l, rectTop, r, rectBottom));
                    runOffset = nextOffset;
                }

                curX += chunk.Width;
            }

            yCursor += lineHeight;
        }

        string flat = sb.ToString();
        int pos = 0;
        while (pos < flat.Length)
        {
            int idx = flat.IndexOf(needle, pos, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) break;

            // Merge per-char rects per line into smooth highlight boxes
            var merged = new List<WorldRect>();
            bool hasCur = false;
            double curL = 0, curT = 0, curR = 0, curB = 0;

            for (int k = idx; k < idx + needle.Length && k < charRects.Count; k++)
            {
                var r = charRects[k];
                if (r.IsEmpty)
                {
                    if (hasCur)
                    {
                        merged.Add(new WorldRect(curL, curT, curR, curB));
                        hasCur = false;
                    }
                    continue;
                }

                if (!hasCur)
                {
                    curL = r.Left; curT = r.Top; curR = r.Right; curB = r.Bottom;
                    hasCur = true;
                }
                else if (Math.Abs(r.CenterY - ((curT + curB) * 0.5)) <= Math.Max(curB - curT, r.Height) * 0.6)
                {
                    curL = Math.Min(curL, r.Left);
                    curT = Math.Min(curT, r.Top);
                    curR = Math.Max(curR, r.Right);
                    curB = Math.Max(curB, r.Bottom);
                }
                else
                {
                    merged.Add(new WorldRect(curL, curT, curR, curB));
                    curL = r.Left; curT = r.Top; curR = r.Right; curB = r.Bottom;
                }
            }

            if (hasCur)
            {
                merged.Add(new WorldRect(curL, curT, curR, curB));
            }

            if (merged.Count > 0)
            {
                double minL = merged.Min(r => r.Left);
                double minT = merged.Min(r => r.Top);
                double maxR = merged.Max(r => r.Right);
                double maxB = merged.Max(r => r.Bottom);
                results.Add(new PdfSearchMatch(
                    $"text:{note.Id}",
                    0,
                    idx,
                    needle.Length,
                    merged,
                    new WorldRect(minL, minT, maxR, maxB)));
            }

            pos = idx + Math.Max(1, needle.Length);
        }

        return results;
    }

    private static List<VisualLine> LayoutParagraphs(TextNote note, double availWidth)
    {
        var paragraphs = note.GetEffectiveParagraphs();
        var visualLines = new List<VisualLine>();
        int numberedCounter = 0;

        foreach (var para in paragraphs)
        {
            if (para.ListMarker == ListMarkerKind.Numbered)
            {
                numberedCounter++;
            }
            else
            {
                numberedCounter = 0;
            }

            double indentPx = Math.Clamp(para.IndentLevel, 0, 6) * IndentStepWorld;
            if (para.ListMarker != ListMarkerKind.None)
            {
                indentPx += MarkerGutterWorld;
            }

            double lineMaxWidth = Math.Max(32.0, availWidth - indentPx);

            var firstRun = para.Runs.FirstOrDefault();
            float fallbackSize = (float)(firstRun?.FontSize > 0 ? firstRun.FontSize : (note.FontSize > 0 ? note.FontSize : 16.0));
            string fallbackFamily = firstRun?.FontFamily ?? note.FontFamily ?? "Calibri";
            uint fallbackColor = firstRun != null && firstRun.ColorArgb != 0 ? firstRun.ColorArgb : note.ColorArgb;

            string? markerText = para.ListMarker switch
            {
                ListMarkerKind.Bullet => "•",
                ListMarkerKind.Numbered => $"{numberedCounter}.",
                _ => null
            };

            VisualLine CreateNewLine(bool isFirstInPara) => new()
            {
                IndentOffset = (float)indentPx,
                Alignment = para.Alignment,
                LineSpacing = para.LineSpacing > 0.5 ? para.LineSpacing : 1.25,
                MaxBaseFontSize = fallbackSize,
                MaxAscent = fallbackSize * 0.85f,
                MaxDescent = fallbackSize * 0.25f,
                ListMarkerText = isFirstInPara ? markerText : null,
                ListMarkerColorArgb = fallbackColor == 0 ? 0xFF1E293Bu : fallbackColor,
                ListMarkerFontFamily = fallbackFamily,
                ListMarkerFontSize = fallbackSize
            };

            var currentLine = CreateNewLine(isFirstInPara: true);

            if (para.Runs.Count == 0 || para.Runs.All(r => string.IsNullOrEmpty(r.Text)))
            {
                visualLines.Add(currentLine);
                continue;
            }

            foreach (var run in para.Runs)
            {
                if (string.IsNullOrEmpty(run.Text)) continue;

                float baseSize = (float)Math.Clamp(run.FontSize > 0 ? run.FontSize : fallbackSize, 6.0, 144.0);
                float effectiveSize = run.Script == TextScriptKind.Normal ? baseSize : baseSize * 0.64f;
                var tf = GetTypeface(run.FontFamily, run.Bold, run.Italic);
                using var font = new SKFont(tf, effectiveSize);
                font.GetFontMetrics(out var metrics);
                float ascent = Math.Max(effectiveSize * 0.78f, -metrics.Ascent);
                float descent = Math.Max(effectiveSize * 0.22f, metrics.Descent);

                foreach (var token in TokenizePreservingSpaces(run.Text))
                {
                    if (token == "\n")
                    {
                        visualLines.Add(currentLine);
                        currentLine = CreateNewLine(isFirstInPara: false);
                        continue;
                    }

                    float tokenWidth = font.MeasureText(token);

                    if (currentLine.Chunks.Count > 0 &&
                        !string.IsNullOrWhiteSpace(token) &&
                        currentLine.TotalWidth + tokenWidth > lineMaxWidth)
                    {
                        visualLines.Add(currentLine);
                        currentLine = CreateNewLine(isFirstInPara: false);
                    }

                    var chunk = new StyledChunk(token, run, effectiveSize, tokenWidth, ascent, descent);
                    currentLine.Chunks.Add(chunk);
                    currentLine.TotalWidth += tokenWidth;
                    if (baseSize > currentLine.MaxBaseFontSize) currentLine.MaxBaseFontSize = baseSize;
                    if (ascent > currentLine.MaxAscent) currentLine.MaxAscent = ascent;
                    if (descent > currentLine.MaxDescent) currentLine.MaxDescent = descent;
                }
            }

            visualLines.Add(currentLine);
        }

        return visualLines;
    }

    private static IEnumerable<string> TokenizePreservingSpaces(string text)
    {
        int i = 0;
        while (i < text.Length)
        {
            if (text[i] == '\r')
            {
                i++;
                continue;
            }
            if (text[i] == '\n')
            {
                yield return "\n";
                i++;
                continue;
            }

            int start = i;
            if (text[i] == ' ')
            {
                while (i < text.Length && text[i] == ' ') i++;
            }
            else
            {
                while (i < text.Length && text[i] != ' ' && text[i] != '\n' && text[i] != '\r') i++;
            }

            yield return text[start..i];
        }
    }
}
