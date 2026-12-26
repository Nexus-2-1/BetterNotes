using System.IO;
using BetterNotes.App.Rendering;
using BetterNotes.Core.Canvas;
using BetterNotes.Core.Export;
using BetterNotes.Core.Models;
using BetterNotes.Core.Storage;
using PDFtoImage;
using SkiaSharp;

namespace BetterNotes.App.Export;

/// <summary>
/// Prepares BetterNotes pages (resolving embedded images and rendering crisp PDF printout PNGs)
/// and writes a pure binary Microsoft OneNote section (.one) file via <see cref="OneNoteBinaryWriter"/>
/// without requiring OneNote Desktop or any COM API.
/// </summary>
public sealed class OneNoteExportService
{
    private const int PrintoutRenderDpi = 135;

    public int ExportToOneNote(
        NotebookRepository repository,
        ExportRequest request,
        string outputOnePath,
        IProgress<(int Current, int Total, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        var sectionPlans = new List<(Section Section, List<NotePage> Pages)>();
        int totalPages = 0;
        foreach (var secSpec in request.Sections)
        {
            if (secSpec.Pages.Count == 0) continue;
            var normalized = secSpec.Pages.Select(p => new NotePage
            {
                Id = p.Id,
                SectionId = p.SectionId,
                Title = p.Title,
                CreatedAtUtc = p.CreatedAtUtc,
                UpdatedAtUtc = p.UpdatedAtUtc,
                SortOrder = p.SortOrder,
                IndentLevel = p.IndentLevel
            }).ToList();
            PageHierarchyService.NormalizeHierarchy(normalized);
            sectionPlans.Add((secSpec.Section, normalized));
            totalPages += normalized.Count;
        }

        if (totalPages == 0)
        {
            throw new InvalidOperationException("No pages selected for export.");
        }

        bool isOnePkg = request.Scope == ExportScope.Notebook ||
                        outputOnePath.EndsWith(".onepkg", StringComparison.OrdinalIgnoreCase);

        int totalSteps = totalPages + 1;
        int preparedCount = 0;
        var exportSections = new List<OneNoteExportSectionInput>(sectionPlans.Count);
        var flatPages = new List<OneNoteExportPageInput>(totalPages);

        foreach (var (section, pages) in sectionPlans)
        {
            var sectionInputs = new List<OneNoteExportPageInput>(pages.Count);
            foreach (var notePage in pages)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report((preparedCount, totalSteps, $"Preparing page {preparedCount + 1} of {totalPages}: {notePage.Title}"));

                var doc = repository.LoadPageDocument(notePage.Id);
                var resolvedImages = new Dictionary<string, byte[]>();
                var resolvedPdfs = new Dictionary<string, OneNoteExportPdfData>();

                // Resolve embedded images directly from SQLite asset store
                foreach (var img in doc.Images)
                {
                    if (string.IsNullOrWhiteSpace(img.EmbeddedAssetId)) continue;
                    try
                    {
                        var bytes = repository.ReadEmbeddedAssetBytes(img.EmbeddedAssetId, notePage.Id);
                        if (bytes is { Length: > 0 })
                        {
                            resolvedImages[img.Id] = bytes;
                        }
                    }
                    catch { }
                }

                // Resolve embedded / disk PDFs and render crisp printout PNGs aligned with each PDF page rect
                foreach (var pdf in doc.PdfPlacements)
                {
                    ct.ThrowIfCancellationRequested();
                    byte[]? pdfBytes = null;
                    if (!string.IsNullOrWhiteSpace(pdf.EmbeddedAssetId))
                    {
                        try { pdfBytes = repository.ReadEmbeddedAssetBytes(pdf.EmbeddedAssetId, notePage.Id); } catch { }
                    }
                    if ((pdfBytes == null || pdfBytes.Length < 8) &&
                        !string.IsNullOrWhiteSpace(pdf.FilePath) && File.Exists(pdf.FilePath))
                    {
                        try { pdfBytes = File.ReadAllBytes(pdf.FilePath); } catch { }
                    }
                    if (pdfBytes == null || pdfBytes.Length < 8)
                    {
                        continue;
                    }

                    try
                    {
                        string fileName = !string.IsNullOrWhiteSpace(pdf.DisplayName)
                            ? pdf.DisplayName
                            : Path.GetFileName(pdf.FilePath);
                        if (string.IsNullOrWhiteSpace(fileName)) fileName = "document.pdf";
                        if (!fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                        {
                            fileName += ".pdf";
                        }

                        var printoutPages = new List<(byte[] PngBytes, double X, double Y, double Width, double Height)>(pdf.Pages.Count);
                        var renderOpts = new RenderOptions(Dpi: PrintoutRenderDpi, WithAnnotations: true, WithFormFill: true);

                        using var pdfStream = new MemoryStream(pdfBytes, writable: false);
                        for (int pIdx = 0; pIdx < pdf.Pages.Count; pIdx++)
                        {
                            ct.ThrowIfCancellationRequested();
                            var metric = pdf.Pages[pIdx];
                            try
                            {
                                SKBitmap? bmp;
                                using (PdfiumGate.AcquireHighPriority())
                                {
                                    pdfStream.Position = 0;
                                    bmp = Conversion.ToImage(pdfStream, page: new Index(pIdx), leaveOpen: true, password: null, options: renderOpts);
                                }

                                if (bmp != null)
                                {
                                    using (bmp)
                                    {
                                        DrawPrintoutBorder(bmp);
                                        using var skImg = SKImage.FromBitmap(bmp);
                                        using var encoded = skImg.Encode(SKEncodedImageFormat.Png, 90);
                                        if (encoded != null)
                                        {
                                            printoutPages.Add((
                                                encoded.ToArray(),
                                                pdf.OriginX,
                                                pdf.OriginY + metric.TopOffsetWorld,
                                                metric.WidthWorld,
                                                metric.HeightWorld));
                                        }
                                    }
                                }
                            }
                            catch { }
                        }

                        resolvedPdfs[pdf.Id] = new OneNoteExportPdfData
                        {
                            FileName = fileName,
                            PdfBytes = pdfBytes,
                            PrintoutPages = printoutPages
                        };
                    }
                    catch { }
                }

                var pageInput = new OneNoteExportPageInput
                {
                    Title = notePage.Title,
                    CreatedAtUtc = notePage.CreatedAtUtc,
                    IndentLevel = notePage.IndentLevel,
                    Document = doc,
                    ResolvedImages = resolvedImages,
                    ResolvedPdfs = resolvedPdfs
                };
                sectionInputs.Add(pageInput);
                flatPages.Add(pageInput);
                preparedCount++;
            }

            exportSections.Add(new OneNoteExportSectionInput
            {
                Name = section.Name,
                ColorHex = section.ColorHex,
                Pages = sectionInputs
            });
        }

        if (isOnePkg)
        {
            progress?.Report((totalPages, totalSteps, "Writing OneNote Notebook Package (.onepkg)..."));
            OneNoteBinaryWriter.WriteOnePkgFile(outputOnePath, exportSections, request.AccentColorHex);
        }
        else
        {
            progress?.Report((totalPages, totalSteps, "Writing OneNote (.one) binary file..."));
            string? secColor = sectionPlans.FirstOrDefault().Section?.ColorHex ?? request.AccentColorHex;
            OneNoteBinaryWriter.WriteOneSectionFile(outputOnePath, flatPages, secColor);
        }

        progress?.Report((totalSteps, totalSteps, "Export complete."));
        return flatPages.Count;
    }

    /// <summary>
    /// Draws a crisp subtle gray border around a rendered PDF printout bitmap,
    /// matching OneNote's native PDF printout page framing so white pages stay clearly visible on OneNote's canvas.
    /// </summary>
    public static void DrawPrintoutBorder(SKBitmap bitmap, float strokeWidth = 2f)
    {
        if (bitmap.Width < 4 || bitmap.Height < 4) return;

        float sw = Math.Clamp(strokeWidth, 1f, 6f);
        float half = sw * 0.5f;
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            Color = new SKColor(0xA6, 0xA6, 0xA6, 0xFF),
            StrokeWidth = sw,
            IsAntialias = false
        };
        canvas.DrawRect(
            new SKRect(half, half, bitmap.Width - half, bitmap.Height - half),
            paint);
    }
}
