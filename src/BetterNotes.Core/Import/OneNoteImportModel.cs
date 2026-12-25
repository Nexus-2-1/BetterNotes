using BetterNotes.Core.Models;
using BetterNotes.Core.Storage;

namespace BetterNotes.Core.Import;

public sealed class OneNoteImportBundle
{
    public string SourceFilePath { get; set; } = string.Empty;
    public string Name { get; set; } = "Imported OneNote";
    public bool IsNotebookPackage { get; set; }
    public string EngineUsed { get; set; } = "Offline";
    public List<OneNoteImportedSection> Sections { get; set; } = [];
    public List<string> Warnings { get; set; } = [];

    public int TotalPageCount => Sections.Sum(s => s.Pages.Count);

    public NotesFileInfo ToPreviewNotesFileInfo()
    {
        var previewNb = new Notebook
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = Name,
            ColorHex = "#7C3AED",
            Sections = Sections.Select(s => new Section
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = s.Name,
                ColorHex = s.ColorHex,
                Pages = s.Pages.Select(p => new NotePage
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Title = p.Title,
                    IndentLevel = p.IndentLevel,
                    CreatedAtUtc = p.CreatedAtUtc
                }).ToList()
            }).ToList()
        };

        var scope = IsNotebookPackage || Sections.Count > 1
            ? ExportScope.Notebook
            : ExportScope.Section;

        return new NotesFileInfo(previewNb, scope, SourceFilePath);
    }
}

public sealed class OneNoteImportedSection
{
    public string Name { get; set; } = "Imported Section";
    public string ColorHex { get; set; } = "#6B3FA0";
    public List<OneNoteImportedPage> Pages { get; set; } = [];
}

public sealed class OneNoteImportedPage
{
    public string Title { get; set; } = "Untitled Page";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public int IndentLevel { get; set; }
    public uint PagePaperColorArgb { get; set; } = 0xFFFFFFFFu;
    public PaperBackground Background { get; set; } = PaperBackground.Blank;
    public double BackgroundSpacing { get; set; } = 28.0;
    public uint BackgroundLineColorArgb { get; set; } = 0xFF93C5FDu;
    public List<TextNote> TextNotes { get; set; } = [];
    public List<InkStroke> Strokes { get; set; } = [];
    public List<OneNoteImportedImage> Images { get; set; } = [];
    public List<OneNoteImportedPdf> EmbeddedPdfs { get; set; } = [];
    public List<CanvasLink> Links { get; set; } = [];
}

public sealed class OneNoteImportedImage
{
    public string FileName { get; set; } = "image.png";
    public byte[] Bytes { get; set; } = [];
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
}

public sealed class OneNoteImportedPdf
{
    public string FileName { get; set; } = "document.pdf";
    public byte[] Bytes { get; set; } = [];
    public double X { get; set; } = 40.0;
    public double Y { get; set; } = 92.0;
    /// <summary>
    /// Optional exact per-page printout rectangles (in BetterNotes world DIPs) captured from
    /// OneNote's PDF printout images so the live vector PDF aligns pixel-for-pixel with handwriting.
    /// </summary>
    public List<(double X, double Y, double Width, double Height)> PrintoutPageRects { get; set; } = [];
}

/// <summary>
/// Persists a parsed <see cref="OneNoteImportBundle"/> into BetterNotes' <see cref="NotebookRepository"/>
/// (either as a brand-new standalone .notes notebook, new sections in a notebook, or pages in a section).
/// </summary>
public static class OneNoteImportWriter
{
    private static readonly string[] DefaultSectionColors =
    [
        "#6B3FA0", "#2E7D32", "#394978", "#9A7400",
        "#9E1B24", "#006978", "#7A4E34", "#6B7280"
    ];

    public static (string NotebookId, string SectionId, string PageId, int PagesImported) ImportAsNewNotebook(
        NotebookRepository repository,
        OneNoteImportBundle bundle,
        string targetFolder,
        Func<byte[], (int Width, int Height)?>? imageSizeResolver = null,
        Func<byte[], IReadOnlyList<(double WidthPt, double HeightPt)>>? pdfPageSizesResolver = null,
        IProgress<(int Current, int Total, string Status)>? progress = null)
    {
        var nb = repository.CreateNotebookInFolder(
            string.IsNullOrWhiteSpace(bundle.Name) ? "Imported OneNote" : bundle.Name,
            targetFolder,
            "#7C3AED");

        // Remove the auto-created empty default section/page after we populate real sections
        var initialDefaultSec = nb.Sections.FirstOrDefault();

        string? firstSecId = null;
        string? firstPageId = null;
        int totalPages = 0;
        int expectedTotal = Math.Max(1, bundle.TotalPageCount);

        for (int sIdx = 0; sIdx < bundle.Sections.Count; sIdx++)
        {
            var srcSec = bundle.Sections[sIdx];
            string color = string.IsNullOrWhiteSpace(srcSec.ColorHex)
                ? DefaultSectionColors[sIdx % DefaultSectionColors.Length]
                : srcSec.ColorHex;
            var dstSec = repository.CreateSection(nb.Id, srcSec.Name, color);
            firstSecId ??= dstSec.Id;

            var importedPages = WritePagesIntoSection(
                repository,
                dstSec.Id,
                srcSec.Pages,
                imageSizeResolver,
                pdfPageSizesResolver,
                progress,
                ref totalPages,
                expectedTotal);

            if (importedPages.Count == 0)
            {
                var empty = repository.CreatePage(dstSec.Id, "Untitled Page");
                importedPages.Add(empty);
            }

            firstPageId ??= importedPages[0].Id;
        }

        if (initialDefaultSec != null && firstSecId != null && initialDefaultSec.Id != firstSecId)
        {
            try { repository.DeleteSection(initialDefaultSec.Id); } catch { }
        }

        progress?.Report((expectedTotal, expectedTotal, "Import complete."));
        return (nb.Id, firstSecId ?? initialDefaultSec?.Id ?? string.Empty, firstPageId ?? string.Empty, totalPages);
    }

    public static (string SectionId, string PageId, int PagesImported) ImportSectionsIntoNotebook(
        NotebookRepository repository,
        OneNoteImportBundle bundle,
        string targetNotebookId,
        Func<byte[], (int Width, int Height)?>? imageSizeResolver = null,
        Func<byte[], IReadOnlyList<(double WidthPt, double HeightPt)>>? pdfPageSizesResolver = null,
        IProgress<(int Current, int Total, string Status)>? progress = null)
    {
        string? firstSecId = null;
        string? firstPageId = null;
        int totalPages = 0;
        int expectedTotal = Math.Max(1, bundle.TotalPageCount);

        for (int sIdx = 0; sIdx < bundle.Sections.Count; sIdx++)
        {
            var srcSec = bundle.Sections[sIdx];
            string color = string.IsNullOrWhiteSpace(srcSec.ColorHex)
                ? DefaultSectionColors[sIdx % DefaultSectionColors.Length]
                : srcSec.ColorHex;
            var dstSec = repository.CreateSection(targetNotebookId, srcSec.Name, color);
            firstSecId ??= dstSec.Id;

            var importedPages = WritePagesIntoSection(
                repository,
                dstSec.Id,
                srcSec.Pages,
                imageSizeResolver,
                pdfPageSizesResolver,
                progress,
                ref totalPages,
                expectedTotal);

            if (importedPages.Count == 0)
            {
                var empty = repository.CreatePage(dstSec.Id, "Untitled Page");
                importedPages.Add(empty);
            }

            firstPageId ??= importedPages[0].Id;
        }

        progress?.Report((expectedTotal, expectedTotal, "Import complete."));
        return (firstSecId ?? string.Empty, firstPageId ?? string.Empty, totalPages);
    }

    public static (string PageId, int PagesImported) ImportPagesIntoSection(
        NotebookRepository repository,
        OneNoteImportBundle bundle,
        string targetSectionId,
        Func<byte[], (int Width, int Height)?>? imageSizeResolver = null,
        Func<byte[], IReadOnlyList<(double WidthPt, double HeightPt)>>? pdfPageSizesResolver = null,
        IProgress<(int Current, int Total, string Status)>? progress = null)
    {
        var allPages = bundle.Sections.SelectMany(s => s.Pages).ToList();
        int totalPages = 0;
        int expectedTotal = Math.Max(1, allPages.Count);
        var imported = WritePagesIntoSection(
            repository,
            targetSectionId,
            allPages,
            imageSizeResolver,
            pdfPageSizesResolver,
            progress,
            ref totalPages,
            expectedTotal);
        progress?.Report((expectedTotal, expectedTotal, "Import complete."));
        return (imported.FirstOrDefault()?.Id ?? string.Empty, imported.Count);
    }

    private static List<NotePage> WritePagesIntoSection(
        NotebookRepository repository,
        string sectionId,
        IReadOnlyList<OneNoteImportedPage> pages,
        Func<byte[], (int Width, int Height)?>? imageSizeResolver,
        Func<byte[], IReadOnlyList<(double WidthPt, double HeightPt)>>? pdfPageSizesResolver,
        IProgress<(int Current, int Total, string Status)>? progress,
        ref int completedPages,
        int expectedTotalPages)
    {
        var createdPages = new List<NotePage>(pages.Count);

        foreach (var srcPage in pages)
        {
            string safeTitle = string.IsNullOrWhiteSpace(srcPage.Title) ? "Untitled Page" : srcPage.Title.Trim();
            completedPages++;
            progress?.Report((completedPages, expectedTotalPages, $"Importing page {completedPages} of {expectedTotalPages}: {safeTitle}"));
            var page = repository.CreatePage(sectionId, safeTitle);
            page.IndentLevel = Math.Clamp(srcPage.IndentLevel, 0, 2);
            if (page.IndentLevel > 0)
            {
                repository.SetPageIndentLevel(page.Id, page.IndentLevel);
            }

            var doc = new PageDocument
            {
                PageId = page.Id,
                PagePaperColorArgb = srcPage.PagePaperColorArgb == 0 ? 0xFFFFFFFFu : srcPage.PagePaperColorArgb,
                Background = srcPage.Background,
                BackgroundSpacing = srcPage.BackgroundSpacing > 4 ? srcPage.BackgroundSpacing : 28.0,
                BackgroundLineColorArgb = srcPage.BackgroundLineColorArgb == 0 ? 0xFF93C5FDu : srcPage.BackgroundLineColorArgb
            };

            foreach (var note in srcPage.TextNotes)
            {
                note.Id = Guid.NewGuid().ToString("N");
                if (note.Paragraphs.Count > 0 && string.IsNullOrEmpty(note.Text))
                {
                    note.Text = note.ComputePlainText();
                }
                doc.TextNotes.Add(note);
            }

            foreach (var stroke in srcPage.Strokes)
            {
                if (stroke.Points.Count == 0) continue;
                stroke.Id = Guid.NewGuid().ToString("N");
                stroke.RecalculateBounds();
                doc.Strokes.Add(stroke);
            }

            foreach (var link in srcPage.Links)
            {
                link.Id = Guid.NewGuid().ToString("N");
                doc.Links.Add(link);
            }

            foreach (var img in srcPage.Images)
            {
                if (img.Bytes == null || img.Bytes.Length == 0) continue;
                string? assetId = repository.EmbedImageBytesForPage(page.Id, img.Bytes, img.FileName);
                if (string.IsNullOrWhiteSpace(assetId)) continue;

                double w = img.Width;
                double h = img.Height;
                if (w < 8 || h < 8)
                {
                    var dims = imageSizeResolver?.Invoke(img.Bytes);
                    if (dims is { Width: > 0, Height: > 0 })
                    {
                        if (w >= 8 && h < 8)
                        {
                            // Preserve explicit OneNote LayoutMaxWidth while computing proportional height
                            h = w * ((double)dims.Value.Height / dims.Value.Width);
                        }
                        else if (h >= 8 && w < 8)
                        {
                            // Preserve explicit OneNote LayoutMaxHeight while computing proportional width
                            w = h * ((double)dims.Value.Width / dims.Value.Height);
                        }
                        else
                        {
                            w = dims.Value.Width;
                            h = dims.Value.Height;
                            if (w > 780.0)
                            {
                                double scale = 780.0 / w;
                                w *= scale;
                                h *= scale;
                            }
                        }
                    }
                    else
                    {
                        if (w < 8) w = 420.0;
                        if (h < 8) h = 300.0;
                    }
                }

                doc.Images.Add(new ImagePlacement
                {
                    Id = Guid.NewGuid().ToString("N"),
                    EmbeddedAssetId = assetId,
                    FileName = img.FileName,
                    X = Math.Max(0.0, img.X),
                    Y = Math.Max(0.0, img.Y),
                    Width = Math.Max(24.0, w),
                    Height = Math.Max(24.0, h)
                });
            }

            foreach (var pdf in srcPage.EmbeddedPdfs)
            {
                if (pdf.Bytes == null || pdf.Bytes.Length < 8) continue;
                string tempPdf = Path.Combine(Path.GetTempPath(), $"bn_one_pdf_{Guid.NewGuid():N}.pdf");
                try
                {
                    File.WriteAllBytes(tempPdf, pdf.Bytes);
                    string? assetId = repository.EmbedPdfForPage(page.Id, tempPdf);
                    var pageSizes = pdfPageSizesResolver?.Invoke(pdf.Bytes);
                    if (!string.IsNullOrWhiteSpace(assetId) && pageSizes is { Count: > 0 })
                    {
                        PdfPlacement placement;
                        if (pdf.PrintoutPageRects.Count > 0)
                        {
                            var sortedRects = pdf.PrintoutPageRects.OrderBy(r => r.Y).ToList();
                            double originX = Math.Max(0.0, sortedRects[0].X);
                            double originY = Math.Max(0.0, sortedRects[0].Y);
                            double avgScale = sortedRects[0].Width > 10 && pageSizes[0].WidthPt > 10
                                ? sortedRects[0].Width / (pageSizes[0].WidthPt * PdfPageMetric.PointsToWorldScale)
                                : 1.0;

                            // Compute the actual inter-page gap from OneNote's displayed printout rects
                            double gap = 12.0;
                            if (sortedRects.Count > 1)
                            {
                                var gaps = new List<double>(sortedRects.Count - 1);
                                for (int g = 0; g < sortedRects.Count - 1; g++)
                                {
                                    double hG = sortedRects[g].Height > 20
                                        ? sortedRects[g].Height
                                        : pageSizes[Math.Min(g, pageSizes.Count - 1)].HeightPt * PdfPageMetric.PointsToWorldScale * avgScale;
                                    double d = sortedRects[g + 1].Y - (sortedRects[g].Y + hG);
                                    if (double.IsFinite(d) && d >= 0.0) gaps.Add(d);
                                }
                                if (gaps.Count > 0)
                                {
                                    gaps.Sort();
                                    gap = Math.Max(4.0, gaps[gaps.Count / 2]);
                                }
                            }

                            placement = new PdfPlacement
                            {
                                FilePath = pdf.FileName,
                                EmbeddedAssetId = assetId,
                                DisplayName = pdf.FileName,
                                OriginX = originX,
                                OriginY = originY,
                                Scale = avgScale,
                                PageGap = gap,
                                Pages = new List<PdfPageMetric>(pageSizes.Count)
                            };

                            double nextYOffset = 0.0;
                            for (int i = 0; i < pageSizes.Count; i++)
                            {
                                var (wPt, hPt) = pageSizes[i];
                                double wWorld;
                                double hWorld;
                                double topOffset;

                                if (i < sortedRects.Count)
                                {
                                    var rect = sortedRects[i];
                                    wWorld = rect.Width > 20 ? rect.Width : wPt * PdfPageMetric.PointsToWorldScale * avgScale;
                                    // If only width was present or height was missing, derive height from exact PDF page aspect ratio
                                    hWorld = rect.Height > 20
                                        ? rect.Height
                                        : (wPt > 1 ? wWorld * (hPt / wPt) : hPt * PdfPageMetric.PointsToWorldScale * avgScale);
                                    topOffset = Math.Max(0.0, rect.Y - originY);
                                }
                                else
                                {
                                    wWorld = wPt * PdfPageMetric.PointsToWorldScale * avgScale;
                                    hWorld = hPt * PdfPageMetric.PointsToWorldScale * avgScale;
                                    topOffset = nextYOffset;
                                }

                                placement.Pages.Add(new PdfPageMetric
                                {
                                    PageIndex = i,
                                    WidthPt = wPt,
                                    HeightPt = hPt,
                                    TopOffsetWorld = topOffset,
                                    WidthWorld = Math.Max(40.0, wWorld),
                                    HeightWorld = Math.Max(40.0, hWorld)
                                });
                                nextYOffset = topOffset + Math.Max(40.0, hWorld) + gap;
                            }
                        }
                        else
                        {
                            placement = PdfPlacement.CreateFromPageSizes(
                                pdf.FileName,
                                pdf.FileName,
                                pageSizes,
                                originX: Math.Max(0.0, pdf.X),
                                originY: Math.Max(0.0, pdf.Y),
                                pageGap: 14.0,
                                embeddedAssetId: assetId);
                        }

                        doc.PdfPlacements.Add(placement);
                    }
                }
                catch { }
                finally
                {
                    try { if (File.Exists(tempPdf)) File.Delete(tempPdf); } catch { }
                }
            }

            repository.SavePageDocument(doc);
            createdPages.Add(page);
        }

        return createdPages;
    }
}
