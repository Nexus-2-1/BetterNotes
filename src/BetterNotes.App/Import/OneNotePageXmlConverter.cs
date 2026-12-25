using System.Globalization;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Windows.Ink;
using System.Xml.Linq;
using BetterNotes.App.Rendering;
using BetterNotes.Core.Import;
using BetterNotes.Core.Models;

namespace BetterNotes.App.Import;

/// <summary>
/// Converts OneNote Page XML (returned by OneNote Desktop COM GetPageContent) including
/// base64 ISF InkDrawing strokes, Images/PDF printouts, Rich Text Outlines, and Embedded PDFs
/// into a native <see cref="OneNoteImportedPage"/>.
/// </summary>
public static partial class OneNotePageXmlConverter
{
    // OneNote XML positions & sizes are in points (72 pt/in); BetterNotes world units are 96 DIP/in.
    private const double PtToDip = 96.0 / 72.0;

    public static OneNoteImportedPage ConvertPageXml(
        string pageXml,
        string fallbackTitle,
        int indentLevel,
        DateTime? fallbackCreatedUtc,
        Func<string, byte[]?>? binaryCallbackResolver = null)
    {
        var page = new OneNoteImportedPage
        {
            Title = string.IsNullOrWhiteSpace(fallbackTitle) ? "Untitled Page" : fallbackTitle.Trim(),
            IndentLevel = Math.Clamp(indentLevel, 0, 2),
            CreatedAtUtc = fallbackCreatedUtc ?? DateTime.UtcNow
        };

        if (string.IsNullOrWhiteSpace(pageXml)) return page;

        XDocument doc;
        try
        {
            doc = XDocument.Parse(pageXml);
        }
        catch
        {
            return page;
        }

        var root = doc.Root;
        if (root == null) return page;
        XNamespace ns = root.Name.Namespace;

        // Page title & timestamp
        string? nameAttr = root.Attribute("name")?.Value;
        if (!string.IsNullOrWhiteSpace(nameAttr))
        {
            page.Title = nameAttr.Trim();
        }
        if (DateTime.TryParse(root.Attribute("dateTime")?.Value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var dt))
        {
            page.CreatedAtUtc = dt;
        }
        if (int.TryParse(root.Attribute("pageLevel")?.Value, out int lvl) && lvl >= 1)
        {
            page.IndentLevel = Math.Clamp(lvl - 1, 0, 2);
        }

        // Page paper colour, rule lines, and grid settings
        var settingsEl = root.Element(ns + "PageSettings");
        if (settingsEl != null)
        {
            if (TryParseCssColor(settingsEl.Attribute("color")?.Value, out uint paperArgb))
            {
                page.PagePaperColorArgb = paperArgb;
            }

            var ruleLines = settingsEl.Element(ns + "RuleLines");
            if (string.Equals(ruleLines?.Attribute("visible")?.Value, "true", StringComparison.OrdinalIgnoreCase))
            {
                var horiz = ruleLines?.Element(ns + "Horizontal");
                var vert = ruleLines?.Element(ns + "Vertical");
                bool hasHoriz = horiz != null;
                bool hasVert = vert != null;
                page.Background = hasHoriz && hasVert ? PaperBackground.Grid : PaperBackground.Ruled;
                if (TryParseDouble(horiz?.Attribute("spacing")?.Value, out double sp) && sp > 4)
                {
                    page.BackgroundSpacing = Math.Clamp(sp * PtToDip, 14.0, 72.0);
                }
                if (TryParseCssColor(horiz?.Attribute("color")?.Value, out uint lineCol))
                {
                    page.BackgroundLineColorArgb = lineCol;
                }
            }
        }

        // Collect QuickStyleDef map (for heading/default fonts & colors)
        var styleDefs = new Dictionary<string, (string? Font, double? SizePt, uint? Color)>();
        foreach (var qsd in root.Elements(ns + "QuickStyleDef"))
        {
            string? idx = qsd.Attribute("index")?.Value;
            if (string.IsNullOrEmpty(idx)) continue;
            string? font = qsd.Attribute("font")?.Value;
            double? sz = TryParseDouble(qsd.Attribute("fontSize")?.Value, out double fsz) ? fsz : null;
            uint? col = TryParseCssColor(qsd.Attribute("fontColor")?.Value, out uint fc) ? fc : null;
            styleDefs[idx] = (font, sz, col);
        }

        double autoY = 104.0;

        // 1. Top-level Outlines (text boxes, nested images, nested ink, nested files)
        foreach (var outline in root.Elements(ns + "Outline"))
        {
            double ox = 40.0;
            double oy = autoY;
            double ow = 560.0;

            var posEl = outline.Element(ns + "Position");
            if (posEl != null)
            {
                if (TryParseDouble(posEl.Attribute("x")?.Value, out double px)) ox = Math.Max(16.0, px * PtToDip);
                if (TryParseDouble(posEl.Attribute("y")?.Value, out double py)) oy = Math.Max(88.0, py * PtToDip);
            }
            var sizeEl = outline.Element(ns + "Size");
            if (sizeEl != null && TryParseDouble(sizeEl.Attribute("width")?.Value, out double pw) && pw > 20)
            {
                ow = Math.Clamp(pw * PtToDip, 80.0, 1200.0);
            }

            var paragraphs = new List<RichTextParagraph>();
            double childCursorY = oy;

            var oeChildren = outline.Element(ns + "OEChildren");
            if (oeChildren != null)
            {
                ExtractOutlineElements(oeChildren, ns, styleDefs, page, paragraphs, ox, ref childCursorY, indent: 0, binaryCallbackResolver);
            }

            if (paragraphs.Count > 0)
            {
                var note = new TextNote
                {
                    X = ox,
                    Y = oy,
                    FontFamily = paragraphs[0].Runs.FirstOrDefault()?.FontFamily ?? "Calibri",
                    FontSize = paragraphs[0].Runs.FirstOrDefault()?.FontSize ?? 16.0,
                    ColorArgb = paragraphs[0].Runs.FirstOrDefault()?.ColorArgb ?? 0xFF1E293Bu,
                    Paragraphs = paragraphs
                };
                note.Text = note.ComputePlainText();
                var (w, h) = RichTextRenderer.MeasureNoteSize(note, maxWidth: Math.Max(220.0, ow));
                note.Width = w;
                note.Height = h;
                page.TextNotes.Add(note);
                autoY = Math.Max(autoY, oy + h + 20.0);
            }
        }

        // 2. Standalone Images (including PDF printouts placed directly on the page!)
        foreach (var imgEl in root.Elements(ns + "Image"))
        {
            ExtractImageElement(imgEl, ns, page, fallbackX: 40.0, ref autoY, binaryCallbackResolver);
        }

        // 3. Standalone InkDrawings (handwriting strokes in Microsoft ISF format!)
        foreach (var inkEl in root.Elements(ns + "InkDrawing"))
        {
            ExtractInkDrawingElement(inkEl, ns, page, binaryCallbackResolver);
        }

        // 4. Standalone Embedded Files (import embedded PDFs natively!)
        foreach (var fileEl in root.Elements(ns + "InsertedFile"))
        {
            ExtractInsertedFileElement(fileEl, ns, page, fallbackX: 40.0, ref autoY);
        }

        // 5. Deduplicate PDF printout images when the source PDF itself is embedded on the page
        DeduplicatePdfPrintoutImages(page);

        return page;
    }

    private static void DeduplicatePdfPrintoutImages(OneNoteImportedPage page)
    {
        if (page.EmbeddedPdfs.Count == 0 || page.Images.Count == 0) return;

        // OneNote PDF printout images are stacked vertically below the PDF attachment with full page widths (>550 DIPs)
        var consumed = new HashSet<OneNoteImportedImage>();
        foreach (var pdf in page.EmbeddedPdfs)
        {
            var printouts = page.Images
                .Where(im => !consumed.Contains(im) && im.Width >= 520.0 && im.Height >= 600.0 && Math.Abs(im.X - pdf.X) <= 120.0)
                .OrderBy(im => im.Y)
                .ToList();

            if (printouts.Count == 0) continue;

            pdf.X = printouts[0].X;
            pdf.Y = printouts[0].Y;
            pdf.PrintoutPageRects.Clear();
            foreach (var pm in printouts)
            {
                pdf.PrintoutPageRects.Add((pm.X, pm.Y, pm.Width, pm.Height));
                consumed.Add(pm);
            }
        }

        if (consumed.Count > 0)
        {
            page.Images.RemoveAll(consumed.Contains);
        }
    }

    private static void ExtractOutlineElements(
        XElement oeChildren,
        XNamespace ns,
        Dictionary<string, (string? Font, double? SizePt, uint? Color)> styleDefs,
        OneNoteImportedPage page,
        List<RichTextParagraph> paragraphs,
        double outlineX,
        ref double cursorY,
        int indent,
        Func<string, byte[]?>? binaryCallbackResolver)
    {
        foreach (var oe in oeChildren.Elements(ns + "OE"))
        {
            // Determine alignment & list marker
            var align = oe.Attribute("alignment")?.Value?.ToLowerInvariant() switch
            {
                "center" => TextAlignmentKind.Center,
                "right" => TextAlignmentKind.Right,
                _ => TextAlignmentKind.Left
            };

            var listEl = oe.Element(ns + "List");
            var marker = ListMarkerKind.None;
            if (listEl != null)
            {
                if (listEl.Element(ns + "Bullet") != null) marker = ListMarkerKind.Bullet;
                else if (listEl.Element(ns + "Number") != null) marker = ListMarkerKind.Numbered;
            }

            // Inherit quickStyle defaults if specified
            string baseFont = "Calibri";
            double baseSize = 15.0;
            uint baseColor = 0xFF1E293Bu;
            string? qsIdx = oe.Attribute("quickStyleIndex")?.Value;
            if (!string.IsNullOrEmpty(qsIdx) && styleDefs.TryGetValue(qsIdx, out var def))
            {
                if (!string.IsNullOrWhiteSpace(def.Font)) baseFont = def.Font;
                if (def.SizePt is { } pt && pt > 4) baseSize = Math.Clamp(pt * PtToDip, 9.0, 72.0);
                if (def.Color is { } c) baseColor = c;
            }

            // Text content (<one:T>)
            var tEl = oe.Element(ns + "T");
            if (tEl != null && !string.IsNullOrEmpty(tEl.Value))
            {
                var parsedParas = ParseOneNoteHtmlToParagraphs(tEl.Value, baseFont, baseSize, baseColor, align, marker, indent);
                paragraphs.AddRange(parsedParas);
                cursorY += Math.Max(22.0, parsedParas.Count * (baseSize * 1.4));
            }

            // Nested Images inside Outline
            foreach (var imgEl in oe.Elements(ns + "Image"))
            {
                ExtractImageElement(imgEl, ns, page, outlineX, ref cursorY, binaryCallbackResolver);
            }

            // Nested Ink inside Outline
            foreach (var inkEl in oe.Elements(ns + "InkDrawing"))
            {
                ExtractInkDrawingElement(inkEl, ns, page, binaryCallbackResolver);
            }

            // Nested Embedded Files inside Outline
            foreach (var fileEl in oe.Elements(ns + "InsertedFile"))
            {
                ExtractInsertedFileElement(fileEl, ns, page, outlineX, ref cursorY);
            }

            // Nested Tables inside Outline -> convert cell text cleanly into readable lines
            foreach (var tableEl in oe.Elements(ns + "Table"))
            {
                foreach (var row in tableEl.Elements(ns + "Row"))
                {
                    var cellTexts = new List<string>();
                    foreach (var cell in row.Elements(ns + "Cell"))
                    {
                        var cellOes = cell.Element(ns + "OEChildren");
                        if (cellOes == null) continue;
                        var cellParas = new List<RichTextParagraph>();
                        ExtractOutlineElements(cellOes, ns, styleDefs, page, cellParas, outlineX, ref cursorY, indent, binaryCallbackResolver);
                        string joined = string.Join(" ", cellParas.Select(p => string.Concat(p.Runs.Select(r => r.Text)))).Trim();
                        if (!string.IsNullOrEmpty(joined)) cellTexts.Add(joined);
                    }
                    if (cellTexts.Count > 0)
                    {
                        paragraphs.Add(new RichTextParagraph
                        {
                            Alignment = TextAlignmentKind.Left,
                            IndentLevel = indent,
                            Runs = [new RichTextRun { Text = string.Join("  |  ", cellTexts), FontFamily = baseFont, FontSize = baseSize, ColorArgb = baseColor }]
                        });
                    }
                }
            }

            // Recurse into child OEChildren (indented sub-bullets / paragraphs)
            var nested = oe.Element(ns + "OEChildren");
            if (nested != null)
            {
                ExtractOutlineElements(nested, ns, styleDefs, page, paragraphs, outlineX, ref cursorY, Math.Min(6, indent + 1), binaryCallbackResolver);
            }
        }
    }

    private static void ExtractImageElement(
        XElement imgEl,
        XNamespace ns,
        OneNoteImportedPage page,
        double fallbackX,
        ref double cursorY,
        Func<string, byte[]?>? binaryCallbackResolver)
    {
        byte[]? bytes = ResolveBinaryData(imgEl, ns, binaryCallbackResolver);
        if (bytes == null || bytes.Length < 16) return;

        double x = fallbackX;
        double y = cursorY;
        double w = 0;
        double h = 0;

        var posEl = imgEl.Element(ns + "Position");
        if (posEl != null)
        {
            if (TryParseDouble(posEl.Attribute("x")?.Value, out double px)) x = Math.Max(0.0, px * PtToDip);
            if (TryParseDouble(posEl.Attribute("y")?.Value, out double py)) y = Math.Max(0.0, py * PtToDip);
        }

        var sizeEl = imgEl.Element(ns + "Size");
        if (sizeEl != null)
        {
            if (TryParseDouble(sizeEl.Attribute("width")?.Value, out double pw) && pw > 4) w = pw * PtToDip;
            if (TryParseDouble(sizeEl.Attribute("height")?.Value, out double ph) && ph > 4) h = ph * PtToDip;
        }

        string ext = OneNoteBinaryParser.DetectImageExtension(bytes) ?? ".png";
        page.Images.Add(new OneNoteImportedImage
        {
            FileName = $"onenote_img_{page.Images.Count + 1}{ext}",
            Bytes = bytes,
            X = x,
            Y = y,
            Width = w,
            Height = h
        });
        cursorY = Math.Max(cursorY, y + (h > 10 ? h : 320.0) + 8.0);
    }

    private static void ExtractInsertedFileElement(
        XElement fileEl,
        XNamespace ns,
        OneNoteImportedPage page,
        double fallbackX,
        ref double cursorY)
    {
        string preferredName = fileEl.Attribute("preferredName")?.Value ?? string.Empty;
        string? path = fileEl.Attribute("pathCache")?.Value;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            path = fileEl.Attribute("pathSource")?.Value;
        }
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

        if (!preferredName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) &&
            !path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            byte[] pdfBytes = File.ReadAllBytes(path);
            double x = fallbackX;
            double y = Math.Max(92.0, cursorY);
            var posEl = fileEl.Element(ns + "Position");
            if (posEl != null)
            {
                if (TryParseDouble(posEl.Attribute("x")?.Value, out double px)) x = Math.Max(16.0, px * PtToDip);
                if (TryParseDouble(posEl.Attribute("y")?.Value, out double py)) y = Math.Max(92.0, py * PtToDip);
            }

            page.EmbeddedPdfs.Add(new OneNoteImportedPdf
            {
                FileName = string.IsNullOrWhiteSpace(preferredName) ? Path.GetFileName(path) : preferredName,
                Bytes = pdfBytes,
                X = x,
                Y = y
            });
            cursorY = Math.Max(cursorY, y + 600.0);
        }
        catch { }
    }

    private static void ExtractInkDrawingElement(
        XElement inkEl,
        XNamespace ns,
        OneNoteImportedPage page,
        Func<string, byte[]?>? binaryCallbackResolver)
    {
        byte[]? isfBytes = ResolveBinaryData(inkEl, ns, binaryCallbackResolver);
        if (isfBytes == null || isfBytes.Length < 4) return;

        double posX = 40.0;
        double posY = 92.0;
        double targetW = 0;
        double targetH = 0;

        var posEl = inkEl.Element(ns + "Position");
        if (posEl != null)
        {
            if (TryParseDouble(posEl.Attribute("x")?.Value, out double px)) posX = Math.Max(0.0, px * PtToDip);
            if (TryParseDouble(posEl.Attribute("y")?.Value, out double py)) posY = Math.Max(0.0, py * PtToDip);
        }
        var sizeEl = inkEl.Element(ns + "Size");
        if (sizeEl != null)
        {
            if (TryParseDouble(sizeEl.Attribute("width")?.Value, out double pw) && pw > 1) targetW = pw * PtToDip;
            if (TryParseDouble(sizeEl.Attribute("height")?.Value, out double ph) && ph > 1) targetH = ph * PtToDip;
        }

        try
        {
            var strokes = DecodeIsfStrokes(isfBytes, posX, posY, targetW, targetH);
            page.Strokes.AddRange(strokes);
        }
        catch { }
    }

    /// <summary>
    /// Decodes native Microsoft ISF (Ink Serialized Format) bytes using WPF's built-in
    /// <see cref="StrokeCollection"/> into editable BetterNotes <see cref="InkStroke"/> objects.
    /// </summary>
    public static List<InkStroke> DecodeIsfStrokes(
        byte[] isfBytes,
        double offsetX,
        double offsetY,
        double targetWidth = 0,
        double targetHeight = 0)
    {
        var result = new List<InkStroke>();
        using var ms = new MemoryStream(isfBytes, writable: false);
        var collection = new StrokeCollection(ms);
        if (collection.Count == 0) return result;

        var isfBounds = collection.GetBounds();
        double scaleX = 1.0;
        double scaleY = 1.0;
        if (targetWidth > 2.0 && isfBounds.Width > 2.0)
        {
            scaleX = targetWidth / isfBounds.Width;
        }
        if (targetHeight > 2.0 && isfBounds.Height > 2.0)
        {
            scaleY = targetHeight / isfBounds.Height;
        }
        // Keep aspect ratio reasonable if OneNote only set one dimension or slight padding
        if (Math.Abs(scaleX - scaleY) > 0.35 && scaleX > 0 && scaleY > 0)
        {
            double avg = (scaleX + scaleY) * 0.5;
            scaleX = avg;
            scaleY = avg;
        }
        double widthScale = Math.Sqrt(Math.Max(0.1, scaleX * scaleY));

        foreach (var wpfStroke in collection)
        {
            if (wpfStroke.StylusPoints.Count == 0) continue;

            var da = wpfStroke.DrawingAttributes;
            bool isHighlighter = da.IsHighlighter;
            byte a = isHighlighter
                ? (byte)Math.Clamp(da.Color.A < 255 ? da.Color.A : 0x60, 0x59, 0x66)
                : (da.Color.A == 0 ? (byte)0xFF : da.Color.A);
            uint argb = ((uint)a << 24) | ((uint)da.Color.R << 16) | ((uint)da.Color.G << 8) | da.Color.B;
            double baseWidth = Math.Clamp(Math.Max(da.Width, da.Height) * widthScale, isHighlighter ? 6.0 : 0.8, 48.0);

            var pts = new List<InkPoint>(wpfStroke.StylusPoints.Count);
            foreach (var sp in wpfStroke.StylusPoints)
            {
                double wx = offsetX + ((sp.X - isfBounds.Left) * scaleX);
                double wy = offsetY + ((sp.Y - isfBounds.Top) * scaleY);
                float pressure = (isHighlighter || da.IgnorePressure) ? 0.5f : Math.Clamp(sp.PressureFactor, 0.15f, 1.0f);
                pts.Add(new InkPoint(wx, wy, pressure));
            }

            var shapeKind = OneNoteBinaryParser.ClassifyImportedGeometricShape(pts);
            if (shapeKind != CanvasShapeKind.None)
            {
                for (int i = 0; i < pts.Count; i++)
                {
                    pts[i] = new InkPoint(pts[i].X, pts[i].Y, 0.5f);
                }
            }

            var bnStroke = new InkStroke
            {
                Tool = isHighlighter ? InkToolKind.Highlighter : InkToolKind.Pen,
                ShapeKind = shapeKind,
                ColorArgb = argb,
                BaseWidth = baseWidth,
                Points = pts
            };
            bnStroke.RecalculateBounds();
            result.Add(bnStroke);
        }

        return result;
    }

    private static byte[]? ResolveBinaryData(XElement containerEl, XNamespace ns, Func<string, byte[]?>? binaryCallbackResolver)
    {
        var dataEl = containerEl.Element(ns + "Data");
        if (dataEl != null && !string.IsNullOrWhiteSpace(dataEl.Value))
        {
            try
            {
                return Convert.FromBase64String(dataEl.Value.Trim());
            }
            catch { }
        }

        var cbEl = containerEl.Element(ns + "CallbackID");
        string? cbId = cbEl?.Attribute("callbackID")?.Value ?? containerEl.Attribute("callbackID")?.Value;
        if (!string.IsNullOrWhiteSpace(cbId) && binaryCallbackResolver != null)
        {
            return binaryCallbackResolver(cbId);
        }

        return null;
    }

    // ==================== ONENOTE HTML -> BETTERNOTES RICH TEXT ====================

    public static List<RichTextParagraph> ParseOneNoteHtmlToParagraphs(
        string html,
        string baseFont,
        double baseSize,
        uint baseColor,
        TextAlignmentKind alignment,
        ListMarkerKind marker,
        int indent)
    {
        var paragraphs = new List<RichTextParagraph>();
        var currentRuns = new List<RichTextRun>();

        // State stack for nested <span>, <b>, <i>, <u>, <a>, etc.
        var stack = new Stack<(string Font, double Size, uint Color, uint Highlight, bool Bold, bool Italic, bool Underline, bool Strike)>();
        stack.Push((baseFont, baseSize, baseColor, 0u, false, false, false, false));

        int idx = 0;
        var tokenRegex = HtmlTagRegex();
        foreach (Match m in tokenRegex.Matches(html))
        {
            if (m.Index > idx)
            {
                string text = WebUtility.HtmlDecode(html[idx..m.Index]);
                if (!string.IsNullOrEmpty(text))
                {
                    var st = stack.Peek();
                    currentRuns.Add(new RichTextRun
                    {
                        Text = text,
                        FontFamily = st.Font,
                        FontSize = st.Size,
                        ColorArgb = st.Color,
                        HighlightArgb = st.Highlight,
                        Bold = st.Bold,
                        Italic = st.Italic,
                        Underline = st.Underline,
                        Strikethrough = st.Strike
                    });
                }
            }

            string tag = m.Value;
            string inner = tag.Trim('<', '>').Trim();
            bool isClose = inner.StartsWith('/');
            string tagName = inner.TrimStart('/').Split([' ', '\t', '\r', '\n', '/'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToLowerInvariant() ?? string.Empty;

            if (tagName == "br")
            {
                paragraphs.Add(new RichTextParagraph
                {
                    Alignment = alignment,
                    ListMarker = paragraphs.Count == 0 ? marker : ListMarkerKind.None,
                    IndentLevel = indent,
                    Runs = currentRuns
                });
                currentRuns = [];
            }
            else if (isClose)
            {
                if (stack.Count > 1) stack.Pop();
            }
            else if (!inner.EndsWith('/'))
            {
                var cur = stack.Peek();
                string font = cur.Font;
                double size = cur.Size;
                uint col = cur.Color;
                uint hl = cur.Highlight;
                bool bold = cur.Bold || tagName is "b" or "strong";
                bool italic = cur.Italic || tagName is "i" or "em";
                bool underline = cur.Underline || tagName is "u" or "a";
                bool strike = cur.Strike || tagName is "s" or "strike" or "del";
                if (tagName == "a") col = 0xFF2563EBu;

                var styleMatch = StyleAttrRegex().Match(tag);
                if (styleMatch.Success)
                {
                    ApplyInlineCss(styleMatch.Groups[1].Value, ref font, ref size, ref col, ref hl, ref bold, ref italic, ref underline, ref strike);
                }
                stack.Push((font, size, col, hl, bold, italic, underline, strike));
            }

            idx = m.Index + m.Length;
        }

        if (idx < html.Length)
        {
            string tail = WebUtility.HtmlDecode(html[idx..]);
            if (!string.IsNullOrEmpty(tail))
            {
                var st = stack.Peek();
                currentRuns.Add(new RichTextRun
                {
                    Text = tail,
                    FontFamily = st.Font,
                    FontSize = st.Size,
                    ColorArgb = st.Color,
                    HighlightArgb = st.Highlight,
                    Bold = st.Bold,
                    Italic = st.Italic,
                    Underline = st.Underline,
                    Strikethrough = st.Strike
                });
            }
        }

        if (currentRuns.Count > 0 || paragraphs.Count == 0)
        {
            paragraphs.Add(new RichTextParagraph
            {
                Alignment = alignment,
                ListMarker = paragraphs.Count == 0 ? marker : ListMarkerKind.None,
                IndentLevel = indent,
                Runs = currentRuns
            });
        }

        return paragraphs;
    }

    private static void ApplyInlineCss(
        string css,
        ref string font,
        ref double size,
        ref uint col,
        ref uint hl,
        ref bool bold,
        ref bool italic,
        ref bool underline,
        ref bool strike)
    {
        foreach (var decl in css.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = decl.IndexOf(':');
            if (colon <= 0) continue;
            string key = decl[..colon].Trim().ToLowerInvariant();
            string val = decl[(colon + 1)..].Trim();

            switch (key)
            {
                case "font-family":
                    string primary = val.Split(',')[0].Trim('\'', '"', ' ');
                    if (!string.IsNullOrWhiteSpace(primary)) font = primary;
                    break;
                case "font-size":
                    string numStr = val.Replace("pt", "", StringComparison.OrdinalIgnoreCase).Replace("px", "", StringComparison.OrdinalIgnoreCase).Trim();
                    if (double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double sz) && sz > 4)
                    {
                        bool isPt = val.Contains("pt", StringComparison.OrdinalIgnoreCase);
                        size = Math.Clamp(isPt ? sz * PtToDip : sz, 8.0, 96.0);
                    }
                    break;
                case "font-weight":
                    if (val.Equals("bold", StringComparison.OrdinalIgnoreCase) || (int.TryParse(val, out int fw) && fw >= 600))
                        bold = true;
                    break;
                case "font-style":
                    if (val.Equals("italic", StringComparison.OrdinalIgnoreCase)) italic = true;
                    break;
                case "text-decoration":
                    if (val.Contains("underline", StringComparison.OrdinalIgnoreCase)) underline = true;
                    if (val.Contains("line-through", StringComparison.OrdinalIgnoreCase)) strike = true;
                    break;
                case "color":
                    if (TryParseCssColor(val, out uint parsedCol)) col = parsedCol;
                    break;
                case "background":
                case "background-color":
                    if (TryParseCssColor(val, out uint parsedHl))
                        hl = 0xAA000000u | (parsedHl & 0x00FFFFFFu);
                    break;
            }
        }
    }

    public static bool TryParseCssColor(string? value, out uint argb)
    {
        argb = 0;
        if (string.IsNullOrWhiteSpace(value)) return false;
        string s = value.Trim();
        if (s.Equals("automatic", StringComparison.OrdinalIgnoreCase) || s.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (s.StartsWith('#'))
        {
            string hex = s[1..];
            if (hex.Length == 6 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
            {
                argb = 0xFF000000u | rgb;
                return true;
            }
            if (hex.Length == 8 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint aRgb))
            {
                argb = aRgb;
                return true;
            }
        }

        // Common named colours used by OneNote HTML
        argb = s.ToLowerInvariant() switch
        {
            "black" => 0xFF000000u,
            "white" => 0xFFFFFFFFu,
            "red" => 0xFFDC2626u,
            "blue" => 0xFF2563EBu,
            "green" => 0xFF16A34Au,
            "yellow" => 0xFFFEF08Au,
            "orange" => 0xFFEA580Cu,
            "purple" => 0xFF7C3AEDu,
            "gray" or "grey" => 0xFF64748Bu,
            _ => 0u
        };
        return argb != 0;
    }

    private static bool TryParseDouble(string? s, out double val) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out val) && double.IsFinite(val);

    [GeneratedRegex(@"<[^>]+>", RegexOptions.Compiled)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"style\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex StyleAttrRegex();
}
