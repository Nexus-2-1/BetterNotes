using System.IO;
using BetterNotes.Core.Canvas;
using BetterNotes.Core.Models;
using BetterNotes.Core.Storage;
using PDFtoImage;
using SkiaSharp;

namespace BetterNotes.App.Rendering;

/// <summary>
/// Exports a Page, Section, or Notebook to crisp vector SVG file(s) using SkiaSharp's SKSvgCanvas.
/// Preserves A4 sheets, backgrounds, vector ink paths, highlighters, text notes, equations,
/// links, embedded images, and embedded PDF pages.
/// </summary>
public sealed class SvgExportService
{
    private static readonly HashSet<string> EmptySelection = [];

    public (int NotePagesExported, int FilesCreated) ExportToSvg(
        NotebookRepository repository,
        ExportRequest request,
        string outputSvgPath,
        IProgress<(int Current, int Total, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        var pagesToExport = new List<(Section Section, NotePage Page, PageDocument Document)>();
        foreach (var sec in request.Sections)
        {
            foreach (var p in sec.Pages)
            {
                ct.ThrowIfCancellationRequested();
                var doc = repository.LoadPageDocument(p.Id);
                pagesToExport.Add((sec.Section, p, doc));
            }
        }

        if (pagesToExport.Count == 0)
        {
            throw new InvalidOperationException("No pages selected for SVG export.");
        }

        string dir = Path.GetDirectoryName(outputSvgPath) ?? Environment.CurrentDirectory;
        Directory.CreateDirectory(dir);
        string baseName = Path.GetFileNameWithoutExtension(outputSvgPath);

        int exported = 0;
        for (int i = 0; i < pagesToExport.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (_, page, doc) = pagesToExport[i];
            progress?.Report((i + 1, pagesToExport.Count, $"Exporting \"{page.Title}\" to SVG ({i + 1}/{pagesToExport.Count})..."));

            string targetPath = pagesToExport.Count == 1
                ? outputSvgPath
                : Path.Combine(dir, $"{baseName}_{i + 1:D2}_{SanitizeFileName(page.Title)}.svg");

            ExportSinglePageToSvg(repository, page.Id, doc, targetPath);
            exported++;
        }

        return (exported, exported);
    }

    public static void ExportSinglePageToSvg(
        NotebookRepository repository,
        string pageId,
        PageDocument doc,
        string outputSvgPath)
    {
        var bounds = ComputeExportBounds(doc);
        float svgW = (float)Math.Max(200.0, bounds.Width);
        float svgH = (float)Math.Max(200.0, bounds.Height);

        using var fileStream = new FileStream(outputSvgPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var skStream = new SKManagedWStream(fileStream);
        using var canvas = SKSvgCanvas.Create(new SKRect(0, 0, svgW, svgH), skStream);

        uint paperArgb = doc.PagePaperColorArgb == 0 ? 0xFFFFFFFFu : doc.PagePaperColorArgb;
        bool isA4 = doc.PageLayout != PageLayoutMode.Infinite;

        if (!isA4)
        {
            using var bgFill = new SKPaint { Color = new SKColor(paperArgb), Style = SKPaintStyle.Fill };
            canvas.DrawRect(0, 0, svgW, svgH, bgFill);
        }

        canvas.Save();
        canvas.Translate((float)-bounds.Left, (float)-bounds.Top);

        if (isA4)
        {
            var sheets = doc.GetA4SheetRects(bounds.Bottom);
            using var sheetFill = new SKPaint { Color = new SKColor(paperArgb), Style = SKPaintStyle.Fill };
            using var sheetBorder = new SKPaint { Color = new SKColor(0xCB, 0xD5, 0xE1), Style = SKPaintStyle.Stroke, StrokeWidth = 1f };
            foreach (var s in sheets)
            {
                if (!s.Intersects(bounds)) continue;
                var r = new SKRect((float)s.Left, (float)s.Top, (float)s.Right, (float)s.Bottom);
                canvas.DrawRect(r, sheetFill);
                if (doc.Background != PaperBackground.Blank)
                {
                    canvas.Save();
                    canvas.ClipRect(r);
                    CanvasRenderer.DrawBackgroundPatternInWorldRect(canvas, doc, s, 1.0);
                    canvas.Restore();
                }
                canvas.DrawRect(r, sheetBorder);
            }
        }
        else if (doc.Background != PaperBackground.Blank)
        {
            CanvasRenderer.DrawBackgroundPatternInWorldRect(canvas, doc, bounds, 1.0);
        }

        // PDF pages
        DrawSvgPdfPlacements(canvas, repository, pageId, doc, bounds);

        // Layered images, highlighters, pen strokes, text notes, equations, links (respecting visibility & opacity)
        CanvasRenderer.DrawDocumentLayeredContent(
            canvas, doc, bounds, activeStroke: null, editingTextNoteId: null, EmptySelection, EmptySelection, zoom: 1.0);

        canvas.Restore();
        canvas.Flush();
    }

    private static WorldRect ComputeExportBounds(PageDocument doc)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;

        void Expand(WorldRect r)
        {
            if (r.IsEmpty) return;
            if (r.Left < minX) minX = r.Left;
            if (r.Top < minY) minY = r.Top;
            if (r.Right > maxX) maxX = r.Right;
            if (r.Bottom > maxY) maxY = r.Bottom;
        }

        foreach (var s in doc.Strokes) if (s.Points.Count > 0) Expand(s.Bounds);
        foreach (var n in doc.TextNotes) if (!string.IsNullOrWhiteSpace(n.Text)) Expand(n.Bounds);
        foreach (var im in doc.Images) Expand(im.Bounds);
        foreach (var eq in doc.Equations) Expand(eq.Bounds);
        foreach (var lnk in doc.Links) Expand(lnk.Bounds);
        foreach (var pdf in doc.PdfPlacements) if (!pdf.IsCollapsed) Expand(pdf.GetTotalBounds());

        if (doc.PageLayout != PageLayoutMode.Infinite)
        {
            foreach (var sheet in doc.GetA4SheetRects())
            {
                Expand(sheet);
            }
        }

        if (double.IsPositiveInfinity(minX))
        {
            var (w, h) = doc.GetA4SheetSize();
            return new WorldRect(0, 0, w, h);
        }

        double pad = doc.PageLayout != PageLayoutMode.Infinite ? 0.0 : 24.0;
        return new WorldRect(minX - pad, minY - pad, maxX + pad, maxY + pad);
    }

    private static void DrawSvgPdfPlacements(
        SKCanvas canvas,
        NotebookRepository repository,
        string pageId,
        PageDocument doc,
        WorldRect visibleWorld)
    {
        if (doc.PdfPlacements.Count == 0) return;

        using var paperPaint = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill };
        using var borderPaint = new SKPaint { Color = new SKColor(0xCB, 0xD5, 0xE1), Style = SKPaintStyle.Stroke, StrokeWidth = 1f };
        var renderOpts = new RenderOptions(Dpi: 144, WithAnnotations: true, WithFormFill: true, BackgroundColor: SKColors.White);

        foreach (var pdf in doc.PdfPlacements)
        {
            var pdfLayer = doc.FindLayer(pdf.LayerId);
            if (!pdfLayer.IsVisible || pdfLayer.Opacity <= 0.001) continue;
            string? diskPath = !string.IsNullOrWhiteSpace(pdf.EmbeddedAssetId)
                ? repository.EnsureEmbeddedPdfCached(pdf.EmbeddedAssetId, pageId)
                : null;
            if (string.IsNullOrWhiteSpace(diskPath) && !string.IsNullOrWhiteSpace(pdf.FilePath) && File.Exists(pdf.FilePath))
            {
                diskPath = pdf.FilePath;
            }
            if (string.IsNullOrWhiteSpace(diskPath) || !File.Exists(diskPath)) continue;

            using var stream = new FileStream(diskPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            for (int i = 0; i < pdf.Pages.Count; i++)
            {
                var r = pdf.GetPageWorldRect(i);
                if (!r.Intersects(visibleWorld)) continue;
                var metric = pdf.Pages[i];
                var skRect = new SKRect((float)r.Left, (float)r.Top, (float)r.Right, (float)r.Bottom);
                canvas.DrawRect(skRect, paperPaint);

                try
                {
                    SKBitmap bmp;
                    using (PdfiumGate.AcquireHighPriority())
                    {
                        stream.Position = 0;
                        bmp = Conversion.ToImage(stream, page: new Index(metric.PageIndex), leaveOpen: true, password: null, options: renderOpts);
                    }
                    using (bmp)
                    {
                        bool isCropped = metric.CropTopFraction > 0.001 || metric.CropBottomFraction < 0.999;
                        if (isCropped)
                        {
                            float srcTop = (float)(bmp.Height * Math.Clamp(metric.CropTopFraction, 0.0, 0.99));
                            float srcBot = (float)(bmp.Height * Math.Clamp(metric.CropBottomFraction, 0.01, 1.0));
                            canvas.DrawBitmap(bmp, new SKRect(0, srcTop, bmp.Width, Math.Max(srcTop + 1f, srcBot)), skRect);
                        }
                        else
                        {
                            canvas.DrawBitmap(bmp, skRect);
                        }
                    }
                }
                catch { }

                canvas.DrawRect(skRect, borderPaint);
            }
        }
    }

    private static string SanitizeFileName(string name)
    {
        string safe = string.IsNullOrWhiteSpace(name) ? "Page" : name.Trim();
        foreach (char c in Path.GetInvalidFileNameChars())
        {
            safe = safe.Replace(c, '_');
        }
        return safe.Length > 48 ? safe[..48] : safe;
    }
}
