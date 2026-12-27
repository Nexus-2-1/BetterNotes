using System.Globalization;
using System.IO;
using BetterNotes.Core.Canvas;
using BetterNotes.Core.Models;
using BetterNotes.Core.Storage;
using PDFtoImage;
using SkiaSharp;

namespace BetterNotes.App.Rendering;

/// <summary>
/// Exports a Page, Section, or Notebook (with selective section/page inclusion) to a crisp vector PDF
/// including backgrounds, embedded PDF printouts, handwriting, highlighters, text notes, and an
/// automatically paginated, clickable Table of Contents with exact starting PDF page numbers.
/// </summary>
public sealed class PdfExportService
{
    private const float A4WidthPt = 595f;
    private const float A4HeightPt = 842f;
    private const float MarginPt = 28f;
    private const float PageHeaderFirstSlicePt = 54f;
    private const float PageFooterPt = 26f;
    private const double WorldPxToPt = 72.0 / 96.0; // 0.75 pt per WPF/world DIP

    private static readonly HashSet<string> EmptySelection = [];

    private sealed class PlannedPageSlice
    {
        public required WorldRect WorldRect { get; init; }
        public required float PdfWidthPt { get; init; }
        public required float PdfHeightPt { get; init; }
        public required double WorldToPtScale { get; init; }
        public required float ContentOffsetXPt { get; init; }
        public required float ContentOffsetYPt { get; init; }
        public required bool IsFirstSliceOfPage { get; init; }
        public bool IsCleanPdfPage { get; init; }
        public bool IsA4SheetPage { get; init; }
    }

    private sealed class PlannedNotePage
    {
        public required Section Section { get; init; }
        public required NotePage Page { get; init; }
        public required PageDocument Document { get; init; }
        public required List<PlannedPageSlice> Slices { get; init; }
        public required string AnchorName { get; init; }
        public int StartPdfPageNumber { get; set; }
    }

    private sealed class PlannedSection
    {
        public required Section Section { get; init; }
        public required List<PlannedNotePage> Pages { get; init; }
        public required string AnchorName { get; init; }
        public int StartPdfPageNumber { get; set; }
    }

    private sealed class TocEntry
    {
        public required bool IsSectionHeader { get; init; }
        public required string Title { get; init; }
        public required string AnchorName { get; init; }
        public required int IndentLevel { get; init; }
        public required string AccentHex { get; init; }
        public required int TargetPdfPageNumber { get; set; }
    }

    public (int NotePagesExported, int TotalPdfPages) ExportToPdf(
        NotebookRepository repository,
        ExportRequest request,
        string outputPdfPath,
        IProgress<(int Current, int Total, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        var nonEmptySections = request.Sections.Where(s => s.Pages.Count > 0).ToList();
        if (nonEmptySections.Count == 0)
        {
            throw new InvalidOperationException("No pages selected for export.");
        }

        string? dir = Path.GetDirectoryName(outputPdfPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        // ==================== PASS 1: LAYOUT & EXACT PAGE NUMBERING ====================
        var plannedSections = new List<PlannedSection>(nonEmptySections.Count);
        int anchorCounter = 0;

        for (int sIdx = 0; sIdx < nonEmptySections.Count; sIdx++)
        {
            ct.ThrowIfCancellationRequested();
            var spec = nonEmptySections[sIdx];
            var normalizedPages = spec.Pages.Select(p => new NotePage
            {
                Id = p.Id,
                SectionId = p.SectionId,
                Title = p.Title,
                CreatedAtUtc = p.CreatedAtUtc,
                UpdatedAtUtc = p.UpdatedAtUtc,
                SortOrder = p.SortOrder,
                IndentLevel = p.IndentLevel
            }).ToList();
            PageHierarchyService.NormalizeHierarchy(normalizedPages);

            var plannedSec = new PlannedSection
            {
                Section = spec.Section,
                Pages = [],
                AnchorName = $"bn_sec_{++anchorCounter}"
            };

            foreach (var notePage in normalizedPages)
            {
                ct.ThrowIfCancellationRequested();
                var doc = repository.LoadPageDocument(notePage.Id);
                if (!HasAnyContent(doc))
                {
                    continue;
                }

                var slices = ComputePageSlices(doc);
                if (slices.Count == 0)
                {
                    continue;
                }

                plannedSec.Pages.Add(new PlannedNotePage
                {
                    Section = spec.Section,
                    Page = notePage,
                    Document = doc,
                    Slices = slices,
                    AnchorName = $"bn_page_{++anchorCounter}"
                });
            }

            if (plannedSec.Pages.Count > 0)
            {
                // Re-normalize indent levels in case an empty parent page was skipped
                var keptMeta = plannedSec.Pages.Select(p => p.Page).ToList();
                PageHierarchyService.NormalizeHierarchy(keptMeta);
                plannedSections.Add(plannedSec);
            }
        }

        if (plannedSections.Count == 0)
        {
            throw new InvalidOperationException("None of the selected pages contain any handwriting, text notes, or PDFs to export.");
        }

        bool includeToc = request.IncludeTableOfContents && request.Scope != ExportScope.Page;
        var tocEntries = includeToc ? BuildTocEntries(plannedSections, request.Scope) : [];
        var tocPages = includeToc ? PaginateTocEntries(tocEntries) : [];
        int tocPageCount = tocPages.Count;

        // Assign final 1-based PDF page numbers to every section, note page, and TOC entry
        int runningPdfPage = tocPageCount + 1;
        var anchorToPageNumber = new Dictionary<string, int>(StringComparer.Ordinal);
        int totalNoteSlices = 0;

        foreach (var sec in plannedSections)
        {
            sec.StartPdfPageNumber = runningPdfPage;
            anchorToPageNumber[sec.AnchorName] = runningPdfPage;

            foreach (var p in sec.Pages)
            {
                p.StartPdfPageNumber = runningPdfPage;
                anchorToPageNumber[p.AnchorName] = runningPdfPage;
                runningPdfPage += p.Slices.Count;
                totalNoteSlices += p.Slices.Count;
            }
        }

        foreach (var entry in tocEntries)
        {
            if (anchorToPageNumber.TryGetValue(entry.AnchorName, out int targetPage))
            {
                entry.TargetPdfPageNumber = targetPage;
            }
        }

        int totalPdfPages = tocPageCount + totalNoteSlices;

        // ==================== PASS 2: RENDER VECTOR PDF ====================
        var metadata = new SKDocumentPdfMetadata
        {
            Title = request.Title,
            Creator = "BetterNotes",
            Producer = "BetterNotes PDF Exporter",
            Creation = DateTime.Now,
            Modified = DateTime.Now,
            RasterDpi = 150f,
            EncodingQuality = 90
        };

        int renderedPdfPages = 0;

        using var fileStream = new FileStream(outputPdfPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var pdfDoc = SKDocument.CreatePdf(fileStream, metadata);

        // 2a. Render clickable Table of Contents pages
        for (int tocIdx = 0; tocIdx < tocPages.Count; tocIdx++)
        {
            ct.ThrowIfCancellationRequested();
            renderedPdfPages++;
            progress?.Report((renderedPdfPages, totalPdfPages, $"Generating Table of Contents ({tocIdx + 1}/{tocPages.Count})..."));

            using var canvas = pdfDoc.BeginPage(A4WidthPt, A4HeightPt);
            RenderTocPage(canvas, request, tocPages[tocIdx], tocIdx, tocPages.Count, renderedPdfPages, totalPdfPages);
            pdfDoc.EndPage();
        }

        // 2b. Render every Section & Page slice
        foreach (var sec in plannedSections)
        {
            bool emittedSectionAnchor = false;

            foreach (var notePage in sec.Pages)
            {
                ct.ThrowIfCancellationRequested();
                var openPdfStreams = new Dictionary<string, FileStream>(StringComparer.OrdinalIgnoreCase);

                try
                {
                    for (int sliceIdx = 0; sliceIdx < notePage.Slices.Count; sliceIdx++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var slice = notePage.Slices[sliceIdx];
                        renderedPdfPages++;
                        progress?.Report((renderedPdfPages, totalPdfPages, $"Rendering \"{notePage.Page.Title}\" ({renderedPdfPages}/{totalPdfPages})..."));

                        using var canvas = pdfDoc.BeginPage(slice.PdfWidthPt, slice.PdfHeightPt);

                        if (!emittedSectionAnchor)
                        {
                            canvas.DrawNamedDestinationAnnotation(new SKPoint(0, 0), sec.AnchorName);
                            emittedSectionAnchor = true;
                        }
                        if (slice.IsFirstSliceOfPage)
                        {
                            canvas.DrawNamedDestinationAnnotation(new SKPoint(0, 0), notePage.AnchorName);
                        }

                        RenderNotePageSlice(
                            canvas,
                            repository,
                            notePage,
                            slice,
                            renderedPdfPages,
                            totalPdfPages,
                            openPdfStreams);

                        pdfDoc.EndPage();
                    }
                }
                finally
                {
                    foreach (var fs in openPdfStreams.Values)
                    {
                        try { fs.Dispose(); } catch { }
                    }
                }
            }
        }

        pdfDoc.Close();
        int notePagesExported = plannedSections.Sum(s => s.Pages.Count);
        return (notePagesExported, totalPdfPages);
    }

    private static List<TocEntry> BuildTocEntries(List<PlannedSection> sections, ExportScope scope)
    {
        var entries = new List<TocEntry>();
        bool showSectionHeaders = scope == ExportScope.Notebook || sections.Count > 1;

        foreach (var sec in sections)
        {
            if (showSectionHeaders)
            {
                entries.Add(new TocEntry
                {
                    IsSectionHeader = true,
                    Title = sec.Section.Name,
                    AnchorName = sec.AnchorName,
                    IndentLevel = 0,
                    AccentHex = sec.Section.ColorHex,
                    TargetPdfPageNumber = 1
                });
            }

            foreach (var p in sec.Pages)
            {
                entries.Add(new TocEntry
                {
                    IsSectionHeader = false,
                    Title = string.IsNullOrWhiteSpace(p.Page.Title) ? "Untitled page" : p.Page.Title,
                    AnchorName = p.AnchorName,
                    IndentLevel = (showSectionHeaders ? 1 : 0) + Math.Clamp(p.Page.IndentLevel, 0, 2),
                    AccentHex = sec.Section.ColorHex,
                    TargetPdfPageNumber = 1
                });
            }
        }

        return entries;
    }

    private static List<List<TocEntry>> PaginateTocEntries(List<TocEntry> entries)
    {
        var pages = new List<List<TocEntry>>();
        if (entries.Count == 0) return pages;

        var currentPage = new List<TocEntry>();
        float y = 148f; // First TOC page has full title banner
        const float bottomLimit = A4HeightPt - 52f;

        foreach (var entry in entries)
        {
            float rowHeight = entry.IsSectionHeader ? (currentPage.Count > 0 ? 34f : 28f) : 23f;
            if (y + rowHeight > bottomLimit && currentPage.Count > 0)
            {
                pages.Add(currentPage);
                currentPage = [];
                y = 92f; // Continuation TOC pages have compact header
                rowHeight = entry.IsSectionHeader ? 28f : 23f;
            }

            currentPage.Add(entry);
            y += rowHeight;
        }

        if (currentPage.Count > 0)
        {
            pages.Add(currentPage);
        }

        return pages;
    }

    private static void RenderTocPage(
        SKCanvas canvas,
        ExportRequest request,
        List<TocEntry> pageEntries,
        int tocPageIndex,
        int tocPageCount,
        int currentPdfPage,
        int totalPdfPages)
    {
        canvas.Clear(SKColors.White);

        var accent = ParseSkColor(request.AccentColorHex, new SKColor(0x7C, 0x3A, 0xED));
        using var regularTypeface = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Normal);
        using var boldTypeface = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold);

        float left = 44f;
        float right = A4WidthPt - 44f;
        float y;

        if (tocPageIndex == 0)
        {
            // Top accent strip
            using var accentPaint = new SKPaint { Color = accent, Style = SKPaintStyle.Fill };
            canvas.DrawRect(new SKRect(0, 0, A4WidthPt, 6f), accentPaint);

            using var titleFont = new SKFont(boldTypeface, 22f);
            using var titlePaint = new SKPaint { Color = new SKColor(0x11, 0x18, 0x27), IsAntialias = true };
            canvas.DrawText(TruncateToWidth(request.Title, titleFont, right - left), left, 56f, SKTextAlign.Left, titleFont, titlePaint);

            using var subFont = new SKFont(regularTypeface, 11.5f);
            using var subPaint = new SKPaint { Color = new SKColor(0x6B, 0x72, 0x80), IsAntialias = true };
            string subtitle = $"Table of Contents  •  {DateTime.Now.ToString("d. MMMM yyyy", CultureInfo.CurrentCulture)}  •  {totalPdfPages} pages";
            canvas.DrawText(subtitle, left, 78f, SKTextAlign.Left, subFont, subPaint);

            using var rulePaint = new SKPaint { Color = new SKColor(0xE5, 0xE7, 0xEB), StrokeWidth = 1f, Style = SKPaintStyle.Stroke };
            canvas.DrawLine(left, 94f, right, 94f, rulePaint);

            // Column headers
            using var hdrFont = new SKFont(boldTypeface, 9.5f);
            using var hdrPaint = new SKPaint { Color = new SKColor(0x9C, 0xA3, 0xAF), IsAntialias = true };
            canvas.DrawText("SECTION / PAGE", left, 116f, SKTextAlign.Left, hdrFont, hdrPaint);
            canvas.DrawText("PAGE", right, 116f, SKTextAlign.Right, hdrFont, hdrPaint);
            canvas.DrawLine(left, 124f, right, 124f, rulePaint);

            y = 148f;
        }
        else
        {
            using var accentPaint = new SKPaint { Color = accent, Style = SKPaintStyle.Fill };
            canvas.DrawRect(new SKRect(0, 0, A4WidthPt, 4f), accentPaint);

            using var subFont = new SKFont(boldTypeface, 12f);
            using var subPaint = new SKPaint { Color = new SKColor(0x4B, 0x55, 0x63), IsAntialias = true };
            canvas.DrawText($"{request.Title}  —  Table of Contents (cont. {tocPageIndex + 1}/{tocPageCount})", left, 54f, SKTextAlign.Left, subFont, subPaint);

            using var rulePaint = new SKPaint { Color = new SKColor(0xE5, 0xE7, 0xEB), StrokeWidth = 1f, Style = SKPaintStyle.Stroke };
            canvas.DrawLine(left, 66f, right, 66f, rulePaint);
            y = 92f;
        }

        using var secFont = new SKFont(boldTypeface, 12.5f);
        using var pageFont = new SKFont(regularTypeface, 11f);
        using var secTextPaint = new SKPaint { Color = new SKColor(0x11, 0x18, 0x27), IsAntialias = true };
        using var pageTextPaint = new SKPaint { Color = new SKColor(0x37, 0x41, 0x51), IsAntialias = true };
        using var numPaint = new SKPaint { Color = new SKColor(0x4F, 0x46, 0xE5), IsAntialias = true };
        using var dotEffect = SKPathEffect.CreateDash([1.5f, 3.5f], 0);
        using var leaderPaint = new SKPaint
        {
            Color = new SKColor(0xD1, 0xD5, 0xDB),
            StrokeWidth = 0.85f,
            Style = SKPaintStyle.Stroke,
            PathEffect = dotEffect
        };

        for (int i = 0; i < pageEntries.Count; i++)
        {
            var entry = pageEntries[i];
            if (entry.IsSectionHeader && i > 0)
            {
                y += 6f;
            }

            float rowTop = y - 16f;
            float rowBottom = y + 6f;
            string pageNumStr = entry.TargetPdfPageNumber.ToString(CultureInfo.InvariantCulture);

            if (entry.IsSectionHeader)
            {
                // Subtle tinted background pill for section header row
                var secColor = ParseSkColor(entry.AccentHex, accent);
                using var secBarPaint = new SKPaint { Color = secColor, Style = SKPaintStyle.Fill };
                using var rowBgPaint = new SKPaint { Color = new SKColor(0xF8, 0xFA, 0xFC), Style = SKPaintStyle.Fill };
                canvas.DrawRoundRect(new SKRoundRect(new SKRect(left, rowTop, right, rowBottom), 4f, 4f), rowBgPaint);
                canvas.DrawRoundRect(new SKRoundRect(new SKRect(left, rowTop + 3f, left + 4f, rowBottom - 3f), 2f, 2f), secBarPaint);

                float textLeft = left + 12f;
                float numWidth = secFont.MeasureText(pageNumStr);
                float maxTitleWidth = Math.Max(60f, right - numWidth - 22f - textLeft);
                string title = TruncateToWidth(entry.Title, secFont, maxTitleWidth);

                canvas.DrawText(title, textLeft, y, SKTextAlign.Left, secFont, secTextPaint);
                canvas.DrawText(pageNumStr, right - 6f, y, SKTextAlign.Right, secFont, numPaint);

                // Clickable PDF link jumping directly to the section start page
                canvas.DrawLinkDestinationAnnotation(new SKRect(left, rowTop, right, rowBottom), entry.AnchorName);
                y += 28f;
            }
            else
            {
                float indentPx = entry.IndentLevel * 18f;
                float textLeft = left + indentPx;
                float numWidth = pageFont.MeasureText(pageNumStr);
                float maxTitleWidth = Math.Max(60f, right - numWidth - 24f - textLeft);
                string title = TruncateToWidth(entry.Title, pageFont, maxTitleWidth);
                float measuredTitle = pageFont.MeasureText(title);

                canvas.DrawText(title, textLeft, y, SKTextAlign.Left, pageFont, pageTextPaint);

                float leaderStart = textLeft + measuredTitle + 8f;
                float leaderEnd = right - numWidth - 10f;
                if (leaderEnd > leaderStart + 8f)
                {
                    canvas.DrawLine(leaderStart, y - 2.5f, leaderEnd, y - 2.5f, leaderPaint);
                }

                canvas.DrawText(pageNumStr, right - 6f, y, SKTextAlign.Right, pageFont, numPaint);

                // Clickable PDF link jumping directly to this page
                canvas.DrawLinkDestinationAnnotation(new SKRect(left, rowTop, right, rowBottom), entry.AnchorName);
                y += 23f;
            }
        }

        DrawPageFooter(canvas, A4WidthPt, A4HeightPt, "Table of Contents", currentPdfPage, totalPdfPages);
    }

    private static bool HasAnyContent(PageDocument doc)
    {
        if (doc.Strokes.Any(s => s.Points.Count > 0)) return true;
        if (doc.TextNotes.Any(n => !string.IsNullOrWhiteSpace(n.Text))) return true;
        if (doc.PdfPlacements.Any(p => p.Pages.Count > 0)) return true;
        if (doc.Images.Count > 0 || doc.Equations.Count > 0 || doc.Links.Count > 0) return true;
        return false;
    }

    private static bool SliceHasContent(PageDocument doc, WorldRect sliceRect)
    {
        const double eps = 1.5;
        double top = sliceRect.Top + eps;
        double bottom = sliceRect.Bottom - eps;
        if (bottom <= top)
        {
            top = sliceRect.Top;
            bottom = sliceRect.Bottom;
        }

        foreach (var s in doc.Strokes)
        {
            if (s.Points.Count == 0) continue;
            var b = s.Bounds;
            if (b.Bottom > top && b.Top < bottom)
            {
                return true;
            }
        }

        foreach (var n in doc.TextNotes)
        {
            if (string.IsNullOrWhiteSpace(n.Text)) continue;
            var b = n.Bounds;
            if (b.Bottom > top && b.Top < bottom)
            {
                return true;
            }
        }

        foreach (var pdf in doc.PdfPlacements)
        {
            for (int i = 0; i < pdf.Pages.Count; i++)
            {
                var r = pdf.GetPageWorldRect(i);
                if (r.Bottom > top && r.Top < bottom)
                {
                    return true;
                }
            }
        }

        foreach (var img in doc.Images)
        {
            var b = img.Bounds;
            if (b.Bottom > top && b.Top < bottom) return true;
        }
        foreach (var eq in doc.Equations)
        {
            var b = eq.Bounds;
            if (b.Bottom > top && b.Top < bottom) return true;
        }
        foreach (var lnk in doc.Links)
        {
            var b = lnk.Bounds;
            if (b.Bottom > top && b.Top < bottom) return true;
        }

        return false;
    }

    private static List<PlannedPageSlice> ComputePageSlices(PageDocument doc)
    {
        // Clean PDF-only mode: when the page contains inserted PDF(s) and NO exportable objects sit outside
        // the PDF pages, export each PDF page directly at its exact original size with zero margins,
        // headers, footers, background patterns, or borders (looks as if you edited the PDF directly).
        if (doc.CanExportAsCleanPdfPages())
        {
            var cleanSlices = new List<PlannedPageSlice>();
            bool first = true;
            foreach (var pdf in doc.PdfPlacements)
            {
                for (int i = 0; i < pdf.Pages.Count; i++)
                {
                    var metric = pdf.Pages[i];
                    var pageRect = pdf.GetPageWorldRect(i);
                    float pdfW = (float)Math.Max(72.0, metric.WidthPt > 1.0 ? metric.WidthPt : pageRect.Width * WorldPxToPt);
                    float pdfH = (float)Math.Max(72.0, metric.HeightPt > 1.0 ? metric.HeightPt : pageRect.Height * WorldPxToPt);
                    double scale = pageRect.Width > 1e-3 ? (pdfW / pageRect.Width) : WorldPxToPt;

                    cleanSlices.Add(new PlannedPageSlice
                    {
                        WorldRect = pageRect,
                        PdfWidthPt = pdfW,
                        PdfHeightPt = pdfH,
                        WorldToPtScale = scale,
                        ContentOffsetXPt = 0f,
                        ContentOffsetYPt = 0f,
                        IsFirstSliceOfPage = first,
                        IsCleanPdfPage = true
                    });
                    first = false;
                }
            }
            return cleanSlices;
        }

        // Exact A4 Layout mode: export any inserted PDF pages above + every A4 sheet frame 1:1
        if (doc.PageLayout != PageLayoutMode.Infinite)
        {
            var a4Slices = new List<PlannedPageSlice>();
            bool first = true;

            // 1. Any non-collapsed PDF pages above the A4 sheets
            foreach (var pdf in doc.PdfPlacements)
            {
                if (pdf.IsCollapsed) continue;
                for (int i = 0; i < pdf.Pages.Count; i++)
                {
                    var metric = pdf.Pages[i];
                    var pageRect = pdf.GetPageWorldRect(i);
                    float pdfW = (float)Math.Max(72.0, metric.WidthPt > 1.0 ? metric.WidthPt : pageRect.Width * WorldPxToPt);
                    float pdfH = (float)Math.Max(72.0, metric.HeightPt > 1.0 ? metric.HeightPt : pageRect.Height * WorldPxToPt);
                    double scale = pageRect.Width > 1e-3 ? (pdfW / pageRect.Width) : WorldPxToPt;
                    a4Slices.Add(new PlannedPageSlice
                    {
                        WorldRect = pageRect,
                        PdfWidthPt = pdfW,
                        PdfHeightPt = pdfH,
                        WorldToPtScale = scale,
                        ContentOffsetXPt = 0f,
                        ContentOffsetYPt = 0f,
                        IsFirstSliceOfPage = first,
                        IsCleanPdfPage = true
                    });
                    first = false;
                }
            }

            // 2. Exact A4 sheet frames
            var sheets = doc.GetA4SheetRects();
            float a4W = doc.PageLayout == PageLayoutMode.A4Landscape ? A4HeightPt : A4WidthPt;
            float a4H = doc.PageLayout == PageLayoutMode.A4Landscape ? A4WidthPt : A4HeightPt;
            for (int i = 0; i < sheets.Count; i++)
            {
                var sheet = sheets[i];
                if (!SliceHasContent(doc, sheet) && a4Slices.Count > 0)
                {
                    continue;
                }
                double scale = sheet.Width > 1e-3 ? (a4W / sheet.Width) : WorldPxToPt;
                a4Slices.Add(new PlannedPageSlice
                {
                    WorldRect = sheet,
                    PdfWidthPt = a4W,
                    PdfHeightPt = a4H,
                    WorldToPtScale = scale,
                    ContentOffsetXPt = 0f,
                    ContentOffsetYPt = 0f,
                    IsFirstSliceOfPage = first,
                    IsA4SheetPage = true
                });
                first = false;
            }

            if (a4Slices.Count > 0)
            {
                return a4Slices;
            }
        }

        // Compute tight bounding box across all strokes, non-empty text notes, and PDF placements
        double minX = double.PositiveInfinity;
        double minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity;
        double maxY = double.NegativeInfinity;

        foreach (var s in doc.Strokes)
        {
            if (s.Points.Count == 0) continue;
            var b = s.Bounds;
            if (b.Left < minX) minX = b.Left;
            if (b.Top < minY) minY = b.Top;
            if (b.Right > maxX) maxX = b.Right;
            if (b.Bottom > maxY) maxY = b.Bottom;
        }

        foreach (var n in doc.TextNotes)
        {
            if (string.IsNullOrWhiteSpace(n.Text)) continue;
            var b = n.Bounds;
            if (b.Left < minX) minX = b.Left;
            if (b.Top < minY) minY = b.Top;
            if (b.Right > maxX) maxX = b.Right;
            if (b.Bottom > maxY) maxY = b.Bottom;
        }

        foreach (var img in doc.Images)
        {
            var b = img.Bounds;
            if (b.Left < minX) minX = b.Left;
            if (b.Top < minY) minY = b.Top;
            if (b.Right > maxX) maxX = b.Right;
            if (b.Bottom > maxY) maxY = b.Bottom;
        }

        foreach (var eq in doc.Equations)
        {
            var b = eq.Bounds;
            if (b.Left < minX) minX = b.Left;
            if (b.Top < minY) minY = b.Top;
            if (b.Right > maxX) maxX = b.Right;
            if (b.Bottom > maxY) maxY = b.Bottom;
        }

        foreach (var lnk in doc.Links)
        {
            var b = lnk.Bounds;
            if (b.Left < minX) minX = b.Left;
            if (b.Top < minY) minY = b.Top;
            if (b.Right > maxX) maxX = b.Right;
            if (b.Bottom > maxY) maxY = b.Bottom;
        }

        var pdfPageBands = new List<(double Top, double Bottom)>();
        foreach (var pdf in doc.PdfPlacements)
        {
            if (pdf.Pages.Count == 0) continue;
            var tb = pdf.GetTotalBounds();
            if (tb.Left < minX) minX = tb.Left;
            if (tb.Top < minY) minY = tb.Top;
            if (tb.Right > maxX) maxX = tb.Right;
            if (tb.Bottom > maxY) maxY = tb.Bottom;

            for (int i = 0; i < pdf.Pages.Count; i++)
            {
                var r = pdf.GetPageWorldRect(i);
                pdfPageBands.Add((r.Top, r.Bottom));
            }
        }

        // Empty page (no handwriting, no text notes, no PDFs) -> skip completely
        if (double.IsPositiveInfinity(minX))
        {
            return [];
        }

        double contentLeft = Math.Max(0, minX - 24.0);
        double contentRight = Math.Max(contentLeft + 740.0, maxX + 32.0);
        double contentTop = Math.Max(0, minY - 20.0);
        double contentBottom = maxY + 18.0;
        double contentWidthWorld = contentRight - contentLeft;

        // Choose output PDF page width: A4 portrait (595pt) for normal width; expand up to wide landscape
        // when the user wrote margin notes beside a PDF so side-by-side notes stay together on the same page!
        float pdfWidthPt = contentWidthWorld <= 840.0
            ? A4WidthPt
            : (float)Math.Clamp(contentWidthWorld * WorldPxToPt + (MarginPt * 2), A4WidthPt, 1190.0);

        double availWidthPt = pdfWidthPt - (MarginPt * 2);
        double worldToPt = availWidthPt / contentWidthWorld;

        // Target slice height for non-PDF infinite-canvas bands (~A4 portrait aspect, or taller for wide sheets)
        double defaultSliceHeightPt = Math.Max(A4HeightPt, pdfWidthPt * 1.12);
        pdfPageBands.Sort((a, b) => a.Top.CompareTo(b.Top));

        var rawBands = new List<(double Top, double Bottom)>();
        double cursorY = contentTop;
        int safetyGuard = 0;

        while (cursorY < contentBottom - 2.0 && safetyGuard++ < 4000)
        {
            bool isFirst = rawBands.Count == 0;
            float headerPt = isFirst ? PageHeaderFirstSlicePt : 0f;
            double maxBodyHeightPt = defaultSliceHeightPt - MarginPt - headerPt - PageFooterPt;
            double maxBandHeightWorld = maxBodyHeightPt / worldToPt;

            double sliceBottom = Math.Min(contentBottom, cursorY + maxBandHeightWorld);

            // Avoid splitting through the middle of an embedded PDF page!
            for (int i = 0; i < pdfPageBands.Count; i++)
            {
                var (pTop, pBottom) = pdfPageBands[i];
                if (pBottom <= cursorY + 2.0) continue;
                if (pTop >= sliceBottom - 2.0) break;

                // If cursorY starts at or just before this PDF page and the PDF page fits on one slice,
                // snap this slice cleanly to finish right after this PDF page (plus gap/margin) so each PDF page
                // + its side-margin notes become a crisp page!
                if (pTop >= cursorY - 8.0 && pTop <= cursorY + 80.0 && (pBottom - cursorY) <= maxBandHeightWorld * 1.45)
                {
                    sliceBottom = Math.Min(contentBottom, pBottom + 14.0);
                    break;
                }

                // Otherwise if sliceBottom would cut through the middle of a PDF page, break BEFORE it
                if (pTop > cursorY + 40.0 && pBottom > sliceBottom)
                {
                    sliceBottom = Math.Max(cursorY + 60.0, pTop - 10.0);
                    break;
                }
            }

            if (sliceBottom <= cursorY + 1.0)
            {
                sliceBottom = Math.Min(contentBottom, cursorY + Math.Max(100.0, maxBandHeightWorld));
            }

            // Never leave a tiny trailing padding sliver at the bottom of the page
            if (contentBottom - sliceBottom <= 48.0 || !SliceHasContent(doc, new WorldRect(contentLeft, sliceBottom, contentRight, contentBottom)))
            {
                sliceBottom = contentBottom;
            }

            var candidateRect = new WorldRect(contentLeft, cursorY, contentRight, sliceBottom);
            if (SliceHasContent(doc, candidateRect))
            {
                rawBands.Add((cursorY, sliceBottom));
            }

            cursorY = sliceBottom;
        }

        var slices = new List<PlannedPageSlice>(rawBands.Count);
        for (int i = 0; i < rawBands.Count; i++)
        {
            var (top, bottom) = rawBands[i];
            bool isFirst = i == 0;
            float headerPt = isFirst ? PageHeaderFirstSlicePt : 0f;
            float bodyHeightPt = (float)((bottom - top) * worldToPt);
            float pdfHeightPt = Math.Max(
                rawBands.Count == 1 ? A4HeightPt : 300f,
                MarginPt + headerPt + bodyHeightPt + PageFooterPt);

            slices.Add(new PlannedPageSlice
            {
                WorldRect = new WorldRect(contentLeft, top, contentRight, bottom),
                PdfWidthPt = pdfWidthPt,
                PdfHeightPt = pdfHeightPt,
                WorldToPtScale = worldToPt,
                ContentOffsetXPt = MarginPt,
                ContentOffsetYPt = MarginPt + headerPt,
                IsFirstSliceOfPage = isFirst
            });
        }

        return slices;
    }

    private static void RenderNotePageSlice(
        SKCanvas canvas,
        NotebookRepository repository,
        PlannedNotePage notePage,
        PlannedPageSlice slice,
        int currentPdfPage,
        int totalPdfPages,
        Dictionary<string, FileStream> openPdfStreams)
    {
        var doc = notePage.Document;

        if (slice.IsCleanPdfPage || slice.IsA4SheetPage)
        {
            uint cleanPaperArgb = slice.IsA4SheetPage
                ? (doc.PagePaperColorArgb == 0 ? 0xFFFFFFFFu : doc.PagePaperColorArgb)
                : 0xFFFFFFFFu;
            canvas.Clear(new SKColor(cleanPaperArgb));

            var cleanClip = new SKRect(0f, 0f, slice.PdfWidthPt, slice.PdfHeightPt);
            double cleanPanX = -(slice.WorldRect.Left * slice.WorldToPtScale);
            double cleanPanY = -(slice.WorldRect.Top * slice.WorldToPtScale);

            canvas.Save();
            canvas.ClipRect(cleanClip);
            canvas.Translate((float)cleanPanX, (float)cleanPanY);
            canvas.Scale((float)slice.WorldToPtScale, (float)slice.WorldToPtScale);

            if (slice.IsA4SheetPage)
            {
                CanvasRenderer.DrawBackgroundPatternInWorldRect(canvas, doc, slice.WorldRect, 1.0);
            }

            DrawExportPdfPlacements(canvas, repository, notePage.Page.Id, doc, slice.WorldRect, openPdfStreams, drawPageBorder: false, renderDpi: 200);
            CanvasRenderer.DrawDocumentLayeredContent(
                canvas, doc, slice.WorldRect, activeStroke: null, editingTextNoteId: null, EmptySelection, EmptySelection, zoom: 1.0);

            canvas.Restore();
            return;
        }

        uint paperArgb = doc.PagePaperColorArgb == 0 ? 0xFFFFFFFFu : doc.PagePaperColorArgb;
        canvas.Clear(new SKColor(paperArgb));

        var bodyClipRect = new SKRect(
            slice.ContentOffsetXPt,
            slice.ContentOffsetYPt,
            slice.PdfWidthPt - MarginPt,
            slice.PdfHeightPt - PageFooterPt);

        double panX = slice.ContentOffsetXPt - (slice.WorldRect.Left * slice.WorldToPtScale);
        double panY = slice.ContentOffsetYPt - (slice.WorldRect.Top * slice.WorldToPtScale);

        // 1. Background pattern (clipped cleanly to the content area)
        canvas.Save();
        canvas.ClipRect(bodyClipRect);
        DrawExportBackgroundPattern(canvas, doc, slice.WorldToPtScale, panX, panY, bodyClipRect);

        // Enter world coordinates
        canvas.Translate((float)panX, (float)panY);
        canvas.Scale((float)slice.WorldToPtScale, (float)slice.WorldToPtScale);

        // 2. Embedded / disk PDF pages overlapping this slice (synchronous high-DPI PDFium rasterization)
        DrawExportPdfPlacements(canvas, repository, notePage.Page.Id, doc, slice.WorldRect, openPdfStreams, drawPageBorder: true, renderDpi: 150);

        // 2a-5. Layered images, highlighters, pen strokes, text notes, equations & links (respecting visibility & opacity)
        CanvasRenderer.DrawDocumentLayeredContent(
            canvas, doc, slice.WorldRect, activeStroke: null, editingTextNoteId: null, EmptySelection, EmptySelection, zoom: 1.0);

        canvas.Restore();

        // 6. Clean Note Page Title header on Slice 0
        if (slice.IsFirstSliceOfPage)
        {
            DrawNotePageHeader(canvas, notePage, slice.PdfWidthPt, paperArgb);
        }

        // 7. Page number footer
        string breadcrumb = $"{notePage.Section.Name}  •  {notePage.Page.Title}";
        DrawPageFooter(canvas, slice.PdfWidthPt, slice.PdfHeightPt, breadcrumb, currentPdfPage, totalPdfPages);
    }

    private static void DrawExportPdfPlacements(
        SKCanvas canvas,
        NotebookRepository repository,
        string pageId,
        PageDocument doc,
        WorldRect sliceWorld,
        Dictionary<string, FileStream> openPdfStreams,
        bool drawPageBorder = true,
        int renderDpi = 150)
    {
        if (doc.PdfPlacements.Count == 0) return;

        using var paperPaint = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill };
        using var borderPaint = new SKPaint
        {
            Color = new SKColor(0xCB, 0xD5, 0xE1),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1f,
            IsAntialias = true
        };
        using var missingBg = new SKPaint { Color = new SKColor(0xFE, 0xF2, 0xF2), Style = SKPaintStyle.Fill };
        using var missingTxt = new SKPaint { Color = new SKColor(0xB9, 0x1C, 0x1C), IsAntialias = true };
        using var missingFont = new SKFont(SKTypeface.Default, 13f);

        foreach (var pdf in doc.PdfPlacements)
        {
            var pdfLayer = doc.FindLayer(pdf.LayerId);
            if (!pdfLayer.IsVisible || pdfLayer.Opacity <= 0.001) continue;
            var (startIdx, endIdx) = pdf.GetVisiblePageRange(sliceWorld, overscanWorld: 8.0);
            if (startIdx < 0 || endIdx < startIdx) continue;

            string? diskPath = null;
            if (!string.IsNullOrWhiteSpace(pdf.EmbeddedAssetId))
            {
                diskPath = repository.EnsureEmbeddedPdfCached(pdf.EmbeddedAssetId, pageId);
            }
            if (string.IsNullOrWhiteSpace(diskPath) && !string.IsNullOrWhiteSpace(pdf.FilePath) && File.Exists(pdf.FilePath))
            {
                diskPath = pdf.FilePath;
            }

            FileStream? stream = null;
            if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
            {
                if (!openPdfStreams.TryGetValue(diskPath, out stream))
                {
                    stream = new FileStream(diskPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    openPdfStreams[diskPath] = stream;
                }
            }

            var renderOpts = new RenderOptions(
                Dpi: renderDpi,
                WithAnnotations: true,
                WithFormFill: true,
                BackgroundColor: SKColors.White);

            for (int pageIdx = startIdx; pageIdx <= endIdx; pageIdx++)
            {
                var metric = pdf.Pages[pageIdx];
                int sourcePdfPage = metric.PageIndex;
                var rectWorld = pdf.GetPageWorldRect(pageIdx);
                var skRect = new SKRect((float)rectWorld.Left, (float)rectWorld.Top, (float)rectWorld.Right, (float)rectWorld.Bottom);

                canvas.DrawRect(skRect, paperPaint);

                if (stream != null)
                {
                    try
                    {
                        SKBitmap bitmap;
                        using (PdfiumGate.AcquireHighPriority())
                        {
                            stream.Position = 0;
                            bitmap = Conversion.ToImage(stream, page: new Index(sourcePdfPage), leaveOpen: true, password: null, options: renderOpts);
                        }
                        using (bitmap)
                        {
                            bool isCropped = metric.CropTopFraction > 0.001 || metric.CropBottomFraction < 0.999;
                            if (isCropped)
                            {
                                float srcTop = (float)(bitmap.Height * Math.Clamp(metric.CropTopFraction, 0.0, 0.99));
                                float srcBot = (float)(bitmap.Height * Math.Clamp(metric.CropBottomFraction, 0.01, 1.0));
                                var srcRect = new SKRect(0, srcTop, bitmap.Width, Math.Max(srcTop + 1f, srcBot));
                                canvas.DrawBitmap(bitmap, srcRect, skRect);
                            }
                            else
                            {
                                canvas.DrawBitmap(bitmap, skRect);
                            }
                        }
                    }
                    catch
                    {
                        canvas.DrawRect(skRect, missingBg);
                        canvas.DrawText($"Could not render PDF page {sourcePdfPage + 1}", skRect.Left + 18, skRect.Top + 34, SKTextAlign.Left, missingFont, missingTxt);
                    }
                }
                else
                {
                    canvas.DrawRect(skRect, missingBg);
                    canvas.DrawText($"PDF not found: {pdf.DisplayName}", skRect.Left + 18, skRect.Top + 34, SKTextAlign.Left, missingFont, missingTxt);
                }

                if (drawPageBorder)
                {
                    canvas.DrawRect(skRect, borderPaint);
                }
            }
        }
    }

    private static void DrawExportBackgroundPattern(
        SKCanvas canvas,
        PageDocument document,
        double zoom,
        double panX,
        double panY,
        SKRect bounds)
    {
        if (document.Background == PaperBackground.Blank)
        {
            return;
        }

        double worldStep = Math.Clamp(document.BackgroundSpacing <= 0 ? 28.0 : document.BackgroundSpacing, 10.0, 120.0);
        while (worldStep * zoom < 6.0) worldStep *= 2.0;

        double step = worldStep * zoom;
        double startX = bounds.Left + ((((panX - bounds.Left) % step) + step) % step);
        double startY = bounds.Top + ((((panY - bounds.Top) % step) + step) % step);

        uint lineArgb = document.BackgroundLineColorArgb == 0 ? 0xFF93C5FDu : document.BackgroundLineColorArgb;
        using var paint = new SKPaint
        {
            Color = new SKColor(lineArgb),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 0.75f,
            IsAntialias = true
        };

        if (document.Background == PaperBackground.Dots)
        {
            paint.Style = SKPaintStyle.Fill;
            float radius = (float)Math.Clamp(1.0 * zoom, 0.7, 2.0);
            for (double x = startX; x <= bounds.Right; x += step)
            {
                for (double y = startY; y <= bounds.Bottom; y += step)
                {
                    canvas.DrawCircle((float)x, (float)y, radius, paint);
                }
            }
            return;
        }

        for (double y = startY; y <= bounds.Bottom; y += step)
        {
            canvas.DrawLine(bounds.Left, (float)y, bounds.Right, (float)y, paint);
        }

        if (document.Background == PaperBackground.Grid)
        {
            for (double x = startX; x <= bounds.Right; x += step)
            {
                canvas.DrawLine((float)x, bounds.Top, (float)x, bounds.Bottom, paint);
            }
        }
        else if (document.Background == PaperBackground.Ruled)
        {
            double marginX = (72.0 * zoom) + panX;
            if (marginX >= bounds.Left && marginX <= bounds.Right)
            {
                using var marginPaint = new SKPaint
                {
                    Color = new SKColor(0xF8, 0x71, 0x71, 0xB5),
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1.0f,
                    IsAntialias = true
                };
                canvas.DrawLine((float)marginX, bounds.Top, (float)marginX, bounds.Bottom, marginPaint);
            }
        }
    }

    private static void DrawNotePageHeader(SKCanvas canvas, PlannedNotePage notePage, float pdfWidthPt, uint paperArgb)
    {
        bool isDarkPaper = IsDarkColor(paperArgb);
        var titleColor = isDarkPaper ? new SKColor(0xF3, 0xF4, 0xF6) : new SKColor(0x11, 0x18, 0x27);
        var mutedColor = isDarkPaper ? new SKColor(0x9C, 0xA3, 0xAF) : new SKColor(0x6B, 0x72, 0x80);
        var ruleColor = isDarkPaper ? new SKColor(0x3F, 0x3F, 0x46) : new SKColor(0xD1, 0xD5, 0xDB);

        using var boldTypeface = SKTypeface.FromFamilyName("Segoe UI", new SKFontStyle(SKFontStyleWeight.SemiBold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright));
        using var regularTypeface = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Normal);
        using var titleFont = new SKFont(boldTypeface, 16.5f);
        using var dateFont = new SKFont(regularTypeface, 9.5f);
        using var titlePaint = new SKPaint { Color = titleColor, IsAntialias = true };
        using var datePaint = new SKPaint { Color = mutedColor, IsAntialias = true };
        using var rulePaint = new SKPaint { Color = ruleColor, StrokeWidth = 0.9f, Style = SKPaintStyle.Stroke };

        float left = MarginPt;
        float right = pdfWidthPt - MarginPt;
        string title = string.IsNullOrWhiteSpace(notePage.Page.Title) ? "Untitled page" : notePage.Page.Title;

        // Section colour indicator bar
        var secColor = ParseSkColor(notePage.Section.ColorHex, new SKColor(0x3B, 0x82, 0xF6));
        using var barPaint = new SKPaint { Color = secColor, Style = SKPaintStyle.Fill };
        canvas.DrawRoundRect(new SKRoundRect(new SKRect(left, MarginPt + 2f, left + 4f, MarginPt + 24f), 2f, 2f), barPaint);

        canvas.DrawText(TruncateToWidth(title, titleFont, right - left - 16f), left + 12f, MarginPt + 19f, SKTextAlign.Left, titleFont, titlePaint);

        var localDate = notePage.Page.CreatedAtUtc.ToLocalTime();
        string dateLine = $"{notePage.Section.Name}  •  {localDate.ToString("dddd, d. MMMM yyyy  HH:mm", CultureInfo.CurrentCulture)}";
        canvas.DrawText(dateLine, left + 12f, MarginPt + 35f, SKTextAlign.Left, dateFont, datePaint);

        canvas.DrawLine(left, MarginPt + 44f, right, MarginPt + 44f, rulePaint);
    }

    private static void DrawPageFooter(SKCanvas canvas, float pdfWidthPt, float pdfHeightPt, string leftText, int pageNum, int totalPages)
    {
        using var regularTypeface = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Normal);
        using var font = new SKFont(regularTypeface, 8.5f);
        using var paint = new SKPaint { Color = new SKColor(0x9C, 0xA3, 0xAF), IsAntialias = true };

        float y = pdfHeightPt - 10f;
        string rightText = $"Page {pageNum} of {totalPages}";
        float rightW = font.MeasureText(rightText);

        canvas.DrawText(TruncateToWidth(leftText, font, Math.Max(40f, pdfWidthPt - (MarginPt * 2) - rightW - 16f)), MarginPt, y, SKTextAlign.Left, font, paint);
        canvas.DrawText(rightText, pdfWidthPt - MarginPt, y, SKTextAlign.Right, font, paint);
    }

    private static string TruncateToWidth(string text, SKFont font, float maxWidth)
    {
        if (string.IsNullOrEmpty(text) || font.MeasureText(text) <= maxWidth)
        {
            return text;
        }

        const string ellipsis = "…";
        int lo = 0;
        int hi = text.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            string candidate = text[..mid] + ellipsis;
            if (font.MeasureText(candidate) <= maxWidth)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return lo <= 0 ? ellipsis : text[..lo] + ellipsis;
    }

    private static SKColor ParseSkColor(string hex, SKColor fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        return SKColor.TryParse(hex.Trim(), out var col) ? col : fallback;
    }

    private static bool IsDarkColor(uint argb)
    {
        byte r = (byte)((argb >> 16) & 0xFF);
        byte g = (byte)((argb >> 8) & 0xFF);
        byte b = (byte)(argb & 0xFF);
        return (0.299 * r) + (0.587 * g) + (0.114 * b) < 128.0;
    }
}
