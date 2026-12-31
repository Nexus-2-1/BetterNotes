using System.IO;
using System.Text;
using BetterNotes.App.Export;
using BetterNotes.App.Rendering;
using BetterNotes.App.Search;
using BetterNotes.Core.Mcp;
using BetterNotes.Core.Models;
using BetterNotes.Core.Search;
using BetterNotes.Core.Storage;
using SkiaSharp;

namespace BetterNotes.App.Services;

/// <summary>
/// Full-featured Windows host for <see cref="BetterNotesMcpServer"/>:
/// bridges MCP tool calls to BetterNotes's native PDF/SVG/OneNote/.notes exporters,
/// PDFium page sizing &amp; text extraction, out-of-process Windows Ink handwriting OCR, and image OCR.
/// </summary>
internal sealed class BetterNotesMcpAppHost : IMcpAppHost
{
    private const int DefaultMaxPdfPagesPerCall = 50;

    private readonly NotebookRepository _repository;
    private readonly SearchIndexStore _searchIndexStore;
    private readonly PdfRenderService _pdfRenderService;
    private readonly PdfTextService _pdfTextService;
    private readonly InkRecognizerWorkerProcess.Client _inkWorker;
    private bool _disposed;

    public BetterNotesMcpAppHost(NotebookRepository repository, string searchIndexDbPath)
    {
        _repository = repository;
        _searchIndexStore = new SearchIndexStore(searchIndexDbPath);
        _pdfRenderService = new PdfRenderService(assetId => _repository.EnsureEmbeddedPdfCached(assetId));
        _pdfTextService = new PdfTextService(assetId => _repository.EnsureEmbeddedPdfCached(assetId), _searchIndexStore);
        _inkWorker = new InkRecognizerWorkerProcess.Client();

        // Ensure headless PDF & SVG exports can resolve embedded images cleanly
        CanvasRenderer.EmbeddedImageBytesResolver = assetId => _repository.ReadEmbeddedAssetBytes(assetId);
    }

    public McpExportResult Export(ExportRequest request, string outputPath, bool forceOnePkg)
    {
        string normalizedPath = outputPath;
        if (request.Format == ExportFormat.OneNote && forceOnePkg &&
            !normalizedPath.EndsWith(".onepkg", StringComparison.OrdinalIgnoreCase))
        {
            normalizedPath = Path.ChangeExtension(normalizedPath, ".onepkg");
        }

        string scopeName = request.Scope.ToString().ToLowerInvariant();
        switch (request.Format)
        {
            case ExportFormat.Pdf:
            {
                var pdfService = new PdfExportService();
                var (notePages, totalPdfPages) = pdfService.ExportToPdf(_repository, request, normalizedPath);
                return new McpExportResult(
                    normalizedPath,
                    "pdf",
                    scopeName,
                    notePages,
                    totalPdfPages,
                    1,
                    request.Title,
                    request.IncludeTableOfContents);
            }
            case ExportFormat.Svg:
            {
                var svgService = new SvgExportService();
                var (notePages, filesCreated) = svgService.ExportToSvg(_repository, request, normalizedPath);
                return new McpExportResult(
                    normalizedPath,
                    "svg",
                    scopeName,
                    notePages,
                    null,
                    filesCreated,
                    request.Title,
                    request.IncludeTableOfContents);
            }
            case ExportFormat.Notes:
            {
                _repository.ExportToNotesFile(request, normalizedPath);
                return new McpExportResult(
                    normalizedPath,
                    "notes",
                    scopeName,
                    request.TotalSelectedPages,
                    null,
                    1,
                    request.Title,
                    request.IncludeTableOfContents);
            }
            case ExportFormat.OneNote:
            {
                var oneService = new OneNoteExportService();
                int exported = oneService.ExportToOneNote(_repository, request, normalizedPath);
                string fmt = normalizedPath.EndsWith(".onepkg", StringComparison.OrdinalIgnoreCase) ? "onepkg" : "one";
                return new McpExportResult(
                    normalizedPath,
                    fmt,
                    scopeName,
                    exported,
                    null,
                    1,
                    request.Title,
                    request.IncludeTableOfContents);
            }
            default:
                throw new InvalidOperationException($"Unsupported export format: {request.Format}");
        }
    }

    public McpInsertPdfResult InsertPdf(
        string pageId,
        string pdfFilePath,
        double? originX,
        double? originY,
        double scale,
        double pageGap,
        string? displayName,
        bool updatePageTitle)
    {
        var pageSizes = _pdfRenderService.ReadPageSizesAsync(pdfFilePath).GetAwaiter().GetResult();
        if (pageSizes.Count == 0)
        {
            throw new InvalidOperationException("The PDF file contains no pages or could not be parsed.");
        }

        string? embeddedAssetId = _repository.EmbedPdfForPage(pageId, pdfFilePath);
        var doc = _repository.LoadPageDocument(pageId);

        double x = originX ?? 40.0;
        double y = originY ?? 92.0;
        if (!originX.HasValue && !originY.HasValue && doc.PdfPlacements.Count > 0)
        {
            var lastBounds = doc.PdfPlacements[^1].GetTotalBounds();
            x = lastBounds.Left;
            y = lastBounds.Bottom + 96.0;
        }

        string effectiveName = !string.IsNullOrWhiteSpace(displayName)
            ? displayName
            : Path.GetFileName(pdfFilePath);

        var placement = PdfPlacement.CreateFromPageSizes(
            pdfFilePath,
            effectiveName,
            pageSizes,
            originX: Math.Max(0.0, x),
            originY: Math.Max(0.0, y),
            scale: scale,
            pageGap: pageGap,
            embeddedAssetId: embeddedAssetId);

        doc.PdfPlacements.Add(placement);
        _repository.SavePageDocument(doc);

        if (updatePageTitle)
        {
            string titleFromPdf = Path.GetFileNameWithoutExtension(effectiveName).Trim();
            if (!string.IsNullOrWhiteSpace(titleFromPdf))
            {
                _repository.RenamePage(pageId, titleFromPdf);
            }
        }

        return new McpInsertPdfResult(
            placement.Id,
            pageId,
            placement.DisplayName,
            placement.EmbeddedAssetId,
            placement.Pages.Count,
            placement.OriginX,
            placement.OriginY,
            placement.Scale);
    }

    public List<McpPdfDocumentText> ReadPdfText(
        string pageId,
        string? placementId,
        int startPage,
        int? endPage)
    {
        var doc = _repository.LoadPageDocument(pageId, seedSyncSnapshot: false);
        var placements = string.IsNullOrWhiteSpace(placementId)
            ? doc.PdfPlacements
            : doc.PdfPlacements.Where(p => string.Equals(p.Id, placementId, StringComparison.OrdinalIgnoreCase)).ToList();

        var results = new List<McpPdfDocumentText>(placements.Count);
        foreach (var pdf in placements)
        {
            var pageTexts = _pdfTextService.GetOrExtractPdfPageTexts(
                pdf,
                shouldStop: null,
                customEmbeddedResolver: assetId => _repository.EnsureEmbeddedPdfCached(assetId, pageId),
                highPriority: true);

            if (pageTexts == null)
            {
                results.Add(new McpPdfDocumentText(
                    pdf.Id,
                    pdf.DisplayName,
                    pdf.Pages.Count,
                    startPage,
                    startPage - 1,
                    HasMore: false,
                    Pages: []));
                continue;
            }

            int total = pageTexts.Length;
            int effStart = Math.Clamp(startPage, 1, Math.Max(1, total));
            int effEnd = endPage.HasValue
                ? Math.Clamp(endPage.Value, effStart, total)
                : Math.Min(total, effStart + DefaultMaxPdfPagesPerCall - 1);

            var pages = new List<McpPdfPageText>();
            if (total > 0 && effStart <= total)
            {
                for (int p = effStart; p <= effEnd; p++)
                {
                    pages.Add(new McpPdfPageText(p, pageTexts[p - 1] ?? string.Empty));
                }
            }

            results.Add(new McpPdfDocumentText(
                pdf.Id,
                pdf.DisplayName,
                total,
                effStart,
                total > 0 ? effEnd : 0,
                HasMore: effEnd < total,
                Pages: pages));
        }

        return results;
    }

    public McpHandwritingResult ReadHandwriting(
        string pageId,
        bool includeWordPositions,
        bool includeImageOcr)
    {
        var doc = _repository.LoadPageDocument(pageId, seedSyncSnapshot: false);
        var penStrokes = InkSearchHelpers.ExtractHandwritingStrokes(doc.Strokes);
        long pageInkFp = InkSearchHelpers.ComputeStrokeFingerprint(penStrokes);

        List<IndexedInkWord> words;
        bool recognizerAvailable = true;
        string summary = "Windows Ink recognizer";

        if (penStrokes.Count == 0)
        {
            words = [];
            summary = "No handwriting strokes on page.";
        }
        else if (_searchIndexStore.TryGetPageInkWordsIfCurrent(pageId, pageInkFp, out var cachedWords))
        {
            words = cachedWords;
            InkSearchHelpers.SortWordsInReadingOrder(words);
            summary = "Loaded from local handwriting OCR index cache.";
        }
        else
        {
            summary = _inkWorker.GetActiveRecognizerSummary();
            recognizerAvailable = !_inkWorker.IsUnavailable;

            var clusters = InkSearchHelpers.BuildSpatialClusters(penStrokes, () => false);
            var existingByCluster = _searchIndexStore.GetPageInkClusters(pageId);
            var activeClusters = new List<SearchIndexStore.StoredInkCluster>(clusters.Count);
            words = [];
            bool allSucceeded = true;

            foreach (var cluster in clusters)
            {
                long cfp = InkSearchHelpers.ComputeClusterFingerprint(cluster);
                var (ox, oy) = InkSearchHelpers.ComputeClusterOrigin(cluster);

                if (_searchIndexStore.IsPoisonInkCluster(cfp))
                {
                    activeClusters.Add(new SearchIndexStore.StoredInkCluster(cfp, ox, oy, []));
                    continue;
                }

                if (existingByCluster.TryGetValue(cfp, out var stored))
                {
                    activeClusters.Add(new SearchIndexStore.StoredInkCluster(cfp, ox, oy, stored.RelativeWords));
                    if (stored.RelativeWords.Count > 0)
                    {
                        words.AddRange(InkSearchHelpers.TranslateWords(stored.RelativeWords, ox, oy));
                    }
                    continue;
                }

                var (worldWords, ok) = _inkWorker.RecognizeCluster(cluster);
                if (_inkWorker.IsUnavailable)
                {
                    recognizerAvailable = false;
                    allSucceeded = false;
                    break;
                }
                if (!ok)
                {
                    allSucceeded = false;
                    _searchIndexStore.RecordPoisonInkCluster(cfp, "WINRT_CLUSTER_FAILURE");
                    activeClusters.Add(new SearchIndexStore.StoredInkCluster(cfp, ox, oy, []));
                    continue;
                }

                var relWords = InkSearchHelpers.TranslateWords(worldWords, -ox, -oy);
                activeClusters.Add(new SearchIndexStore.StoredInkCluster(cfp, ox, oy, relWords));
                if (worldWords.Count > 0)
                {
                    words.AddRange(worldWords);
                }
            }

            InkSearchHelpers.SortWordsInReadingOrder(words);
            if (recognizerAvailable && (allSucceeded || activeClusters.Count == clusters.Count))
            {
                _searchIndexStore.SavePageInkClusters(pageId, pageInkFp, activeClusters);
                _searchIndexStore.Flush();
            }
        }

        var lines = GroupWordsIntoLines(words);
        string fullText = string.Join("\n", lines);

        List<McpHandwritingWord>? wordDtos = includeWordPositions
            ? words.Select(w => new McpHandwritingWord(
                w.Candidates.Count > 0 ? w.Candidates[0] : string.Empty,
                Math.Round(w.BoundsWorld.Left, 1),
                Math.Round(w.BoundsWorld.Top, 1),
                Math.Round(w.BoundsWorld.Width, 1),
                Math.Round(w.BoundsWorld.Height, 1),
                w.Candidates.ToList())).ToList()
            : null;

        List<McpImageOcrItem>? imageOcr = null;
        if (includeImageOcr && doc.Images.Count > 0)
        {
            imageOcr = [];
            foreach (var img in doc.Images)
            {
                if (string.IsNullOrWhiteSpace(img.EmbeddedAssetId)) continue;
                var bytes = _repository.ReadEmbeddedAssetBytes(img.EmbeddedAssetId, pageId);
                if (bytes == null || bytes.Length == 0) continue;

                string ocrKey = img.EmbeddedAssetId;
                if (img.HasCrop)
                {
                    try
                    {
                        using var skImg = SKImage.FromEncodedData(bytes);
                        if (skImg != null)
                        {
                            int cx = Math.Clamp((int)Math.Round(img.CropLeft * skImg.Width), 0, Math.Max(0, skImg.Width - 1));
                            int cy = Math.Clamp((int)Math.Round(img.CropTop * skImg.Height), 0, Math.Max(0, skImg.Height - 1));
                            int cw = Math.Clamp((int)Math.Round((img.CropRight - img.CropLeft) * skImg.Width), 1, skImg.Width - cx);
                            int ch = Math.Clamp((int)Math.Round((img.CropBottom - img.CropTop) * skImg.Height), 1, skImg.Height - cy);
                            using var sub = skImg.Subset(new SKRectI(cx, cy, cx + cw, cy + ch));
                            using var enc = sub?.Encode(SKEncodedImageFormat.Png, 100);
                            if (enc != null)
                            {
                                bytes = enc.ToArray();
                                ocrKey = $"{img.EmbeddedAssetId}:crop:{cx},{cy},{cw},{ch}";
                            }
                        }
                    }
                    catch { }
                }

                try
                {
                    var ocr = ImageOcrService.Shared.RecognizeAsync(ocrKey, bytes).GetAwaiter().GetResult();
                    if (!string.IsNullOrWhiteSpace(ocr.FullText))
                    {
                        imageOcr.Add(new McpImageOcrItem(img.Id, img.FileName, ocr.FullText));
                    }
                }
                catch { }
            }
        }

        return new McpHandwritingResult(
            pageId,
            summary,
            recognizerAvailable,
            penStrokes.Count,
            words.Count,
            fullText,
            lines,
            wordDtos,
            imageOcr);
    }

    private static List<string> GroupWordsIntoLines(List<IndexedInkWord> words)
    {
        var lines = new List<string>();
        if (words.Count == 0) return lines;

        var currentLine = new List<IndexedInkWord>();
        double currentLineCenterY = 0;
        double currentLineHeight = 0;

        void FlushLine()
        {
            if (currentLine.Count == 0) return;
            currentLine.Sort((a, b) => a.BoundsWorld.Left.CompareTo(b.BoundsWorld.Left));
            var sb = new StringBuilder();
            for (int i = 0; i < currentLine.Count; i++)
            {
                string tok = currentLine[i].Candidates.Count > 0 ? currentLine[i].Candidates[0] : string.Empty;
                if (string.IsNullOrWhiteSpace(tok)) continue;
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(tok);
            }
            if (sb.Length > 0) lines.Add(sb.ToString());
            currentLine.Clear();
        }

        for (int i = 0; i < words.Count; i++)
        {
            var w = words[i];
            double h = Math.Max(14.0, w.BoundsWorld.Height);
            double cy = w.BoundsWorld.CenterY;

            if (currentLine.Count == 0)
            {
                currentLine.Add(w);
                currentLineCenterY = cy;
                currentLineHeight = h;
                continue;
            }

            double threshold = Math.Max(currentLineHeight, h) * 0.72;
            if (Math.Abs(cy - currentLineCenterY) <= threshold)
            {
                currentLine.Add(w);
                currentLineCenterY = ((currentLineCenterY * (currentLine.Count - 1)) + cy) / currentLine.Count;
                currentLineHeight = Math.Max(currentLineHeight, h);
            }
            else
            {
                FlushLine();
                currentLine.Add(w);
                currentLineCenterY = cy;
                currentLineHeight = h;
            }
        }
        FlushLine();
        return lines;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _inkWorker.Dispose(); } catch { }
        try { _pdfRenderService.Dispose(); } catch { }
        try { _searchIndexStore.Dispose(); } catch { }
    }
}
