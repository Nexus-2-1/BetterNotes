using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using BetterNotes.Core.Models;
using BetterNotes.Core.Search;

namespace BetterNotes.App.Rendering;

/// <summary>
/// Process-wide priority synchronization gate for native <c>pdfium.dll</c> calls.
/// PDFium is NOT thread-safe across threads; this gate strictly serializes all native calls while
/// giving interactive rendering (<see cref="PdfRenderService"/>) and <c>SearchPageHighlighter</c>
/// priority over Phase 2 background PDF text extraction.
/// </summary>
internal static class PdfiumGate
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly object InitLock = new();
    private static int _highPriorityWaiters;
    private static volatile bool _initialized;

    public static bool HasHighPriorityWaiters => Volatile.Read(ref _highPriorityWaiters) > 0;

    public static void EnsureInitialized()
    {
        if (_initialized) return;
        lock (InitLock)
        {
            if (_initialized) return;
            Gate.Wait();
            try
            {
                if (!_initialized)
                {
                    FPDF_InitLibrary();
                    _initialized = true;
                }
            }
            finally
            {
                Gate.Release();
            }
        }
    }

    /// <summary>
    /// Acquires exclusive PDFium access with high priority (for interactive rendering &amp; active page highlighting).
    /// </summary>
    public static Lease AcquireHighPriority()
    {
        Interlocked.Increment(ref _highPriorityWaiters);
        try
        {
            Gate.Wait();
        }
        finally
        {
            Interlocked.Decrement(ref _highPriorityWaiters);
        }
        return new Lease(acquired: true);
    }

    /// <summary>
    /// Acquires exclusive PDFium access for background Phase 2 indexing, politely yielding whenever
    /// high-priority rendering or active-page highlighting is waiting.
    /// Returns a non-acquired lease if <paramref name="shouldStop"/> becomes true while waiting.
    /// </summary>
    public static Lease AcquireBackground(Func<bool>? shouldStop = null)
    {
        while (true)
        {
            if (shouldStop?.Invoke() == true)
            {
                return new Lease(acquired: false);
            }

            if (HasHighPriorityWaiters)
            {
                Thread.Sleep(2);
                continue;
            }

            if (Gate.Wait(15))
            {
                return new Lease(acquired: true);
            }
        }
    }

    public readonly struct Lease : IDisposable
    {
        public bool Acquired { get; }

        public Lease(bool acquired)
        {
            Acquired = acquired;
        }

        public void Dispose()
        {
            if (Acquired)
            {
                Gate.Release();
            }
        }
    }

    [DllImport("pdfium.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDF_InitLibrary();
}

public readonly record struct NormalizedRect(double Left, double Top, double Right, double Bottom)
{
    public bool IsEmpty => Right <= Left || Bottom <= Top;
    public double Width => Math.Max(0, Right - Left);
    public double Height => Math.Max(0, Bottom - Top);
    public double CenterX => (Left + Right) * 0.5;
    public double CenterY => (Top + Bottom) * 0.5;

    public WorldRect ToWorldRect(WorldRect pageWorldRect)
    {
        return new WorldRect(
            pageWorldRect.Left + (Left * pageWorldRect.Width),
            pageWorldRect.Top + (Top * pageWorldRect.Height),
            pageWorldRect.Left + (Right * pageWorldRect.Width),
            pageWorldRect.Top + (Bottom * pageWorldRect.Height));
    }
}

public sealed record PdfSearchMatch(
    string PlacementId,
    int PageIndex,
    int CharStart,
    int CharLength,
    List<WorldRect> HighlightRectsWorld,
    WorldRect FocusBoundsWorld);

/// <summary>
/// Cached per-page text and normalized character bounding boxes extracted directly from pdfium.dll.
/// Enables 120 FPS drag selection, word double-click, copy, and search highlighting with zero P/Invoke per mouse move.
/// </summary>
public sealed class PdfPageTextLayout
{
    public required string Text { get; init; }
    public required NormalizedRect[] CharBoxes { get; init; }

    public int CharCount => Text.Length;

    /// <summary>
    /// Finds the closest character index at normalized page coordinates (u, v in [0..1]).
    /// Returns -1 if the page has no selectable text.
    /// </summary>
    public int FindNearestCharIndex(double u, double v)
    {
        if (CharBoxes.Length == 0) return -1;

        int bestExact = -1;
        int bestSameLine = -1;
        double bestSameLineDx = double.PositiveInfinity;
        int bestOverall = -1;
        double bestOverallDistSq = double.PositiveInfinity;

        for (int i = 0; i < CharBoxes.Length; i++)
        {
            var box = CharBoxes[i];
            if (box.IsEmpty) continue;

            double padY = Math.Max(0.004, box.Height * 0.25);
            double padX = Math.Max(0.002, box.Width * 0.25);
            if (u >= box.Left - padX && u <= box.Right + padX &&
                v >= box.Top - padY && v <= box.Bottom + padY)
            {
                bestExact = i;
                break;
            }

            if (v >= box.Top - padY && v <= box.Bottom + padY)
            {
                double dx = u < box.Left ? (box.Left - u) : (u > box.Right ? (u - box.Right) : 0.0);
                if (dx < bestSameLineDx)
                {
                    bestSameLineDx = dx;
                    bestSameLine = i;
                }
            }

            double cx = box.CenterX;
            double cy = box.CenterY;
            double ddx = u - cx;
            double ddy = (v - cy) * 2.4;
            double distSq = (ddx * ddx) + (ddy * ddy);
            if (distSq < bestOverallDistSq)
            {
                bestOverallDistSq = distSq;
                bestOverall = i;
            }
        }

        if (bestExact >= 0) return bestExact;
        if (bestSameLine >= 0) return bestSameLine;
        return bestOverall;
    }

    public (int Start, int End) GetWordRange(int charIndex)
    {
        if (Text.Length == 0) return (-1, -1);
        int idx = Math.Clamp(charIndex, 0, Text.Length - 1);

        static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '-';

        if (!IsWordChar(Text[idx]))
        {
            return (idx, idx);
        }

        int start = idx;
        while (start > 0 && IsWordChar(Text[start - 1])) start--;

        int end = idx;
        while (end < Text.Length - 1 && IsWordChar(Text[end + 1])) end++;

        return (start, end);
    }

    public string ExtractText(int anchorIndex, int activeIndex)
    {
        if (Text.Length == 0 || anchorIndex < 0 || activeIndex < 0) return string.Empty;
        int start = Math.Clamp(Math.Min(anchorIndex, activeIndex), 0, Text.Length - 1);
        int end = Math.Clamp(Math.Max(anchorIndex, activeIndex), 0, Text.Length - 1);
        int len = end - start + 1;
        if (len <= 0) return string.Empty;

        var raw = Text.AsSpan(start, len);
        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '\0') continue;
            if (c == '\r')
            {
                if (i + 1 < raw.Length && raw[i + 1] == '\n') continue;
                sb.AppendLine();
            }
            else if (c == '\n')
            {
                sb.AppendLine();
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Merges consecutive character boxes on the same visual line into smooth highlight rectangles.
    /// </summary>
    public List<NormalizedRect> BuildSelectionRects(int anchorIndex, int activeIndex)
    {
        var rects = new List<NormalizedRect>();
        if (CharBoxes.Length == 0 || anchorIndex < 0 || activeIndex < 0) return rects;

        int start = Math.Clamp(Math.Min(anchorIndex, activeIndex), 0, CharBoxes.Length - 1);
        int end = Math.Clamp(Math.Max(anchorIndex, activeIndex), 0, CharBoxes.Length - 1);

        bool hasCurrent = false;
        double curL = 0, curT = 0, curR = 0, curB = 0;

        for (int i = start; i <= end; i++)
        {
            var b = CharBoxes[i];
            if (b.IsEmpty)
            {
                if (Text[i] is '\r' or '\n')
                {
                    if (hasCurrent)
                    {
                        rects.Add(new NormalizedRect(curL, curT, curR, curB));
                        hasCurrent = false;
                    }
                }
                continue;
            }

            if (!hasCurrent)
            {
                curL = b.Left;
                curT = b.Top;
                curR = b.Right;
                curB = b.Bottom;
                hasCurrent = true;
                continue;
            }

            double curH = Math.Max(0.004, curB - curT);
            double bH = Math.Max(0.004, b.Bottom - b.Top);
            double maxH = Math.Max(curH, bH);
            double curMidY = (curT + curB) * 0.5;
            double bMidY = (b.Top + b.Bottom) * 0.5;

            bool sameLine = Math.Abs(bMidY - curMidY) <= maxH * 0.65 &&
                            b.Left >= curL - maxH * 0.5 &&
                            (b.Left - curR) <= maxH * 3.0;

            if (sameLine)
            {
                curL = Math.Min(curL, b.Left);
                curT = Math.Min(curT, b.Top);
                curR = Math.Max(curR, b.Right);
                curB = Math.Max(curB, b.Bottom);
            }
            else
            {
                rects.Add(new NormalizedRect(curL, curT, curR, curB));
                curL = b.Left;
                curT = b.Top;
                curR = b.Right;
                curB = b.Bottom;
            }
        }

        if (hasCurrent)
        {
            rects.Add(new NormalizedRect(curL, curT, curR, curB));
        }

        return rects;
    }
}

/// <summary>
/// Crash-safe, memory-bounded PDFium text extraction, selection hit-testing, and per-page search service.
/// Routes all native <c>pdfium.dll</c> calls through <see cref="PdfiumGate"/>, validates inputs &amp; bounds
/// before marshaling, persists per-page text into <see cref="SearchIndexStore"/>, and skips poison-pill PDFs.
/// </summary>
public sealed class PdfTextService
{
    private const int NormScale = 10000;
    private const int MaxCachedPageLayouts = 64;
    private const int MaxCachedPlainTextDocs = 24;
    private const int MaxSupportedPdfPages = 20000;
    private const int MaxSupportedCharsPerPage = 2_000_000;

    private readonly Func<string, string?>? _embeddedPdfResolver;
    private readonly SearchIndexStore? _indexStore;

    private readonly object _layoutCacheLock = new();
    private readonly Dictionary<(string DiskPath, int PageIndex), PdfPageTextLayout> _layoutCache = new();
    private readonly LinkedList<(string DiskPath, int PageIndex)> _layoutLru = new();

    private readonly object _plainTextCacheLock = new();
    private readonly Dictionary<string, string[]> _documentPlainTextCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _plainTextLru = new();

    public PdfTextService(Func<string, string?>? embeddedPdfResolver = null, SearchIndexStore? indexStore = null)
    {
        _embeddedPdfResolver = embeddedPdfResolver;
        _indexStore = indexStore;
    }

    public string? ResolvePdfDiskPath(PdfPlacement pdf) => ResolvePdfDiskPath(pdf, null);

    public string? ResolvePdfDiskPath(PdfPlacement pdf, Func<string, string?>? customEmbeddedResolver)
    {
        var resolver = customEmbeddedResolver ?? _embeddedPdfResolver;
        if (!string.IsNullOrWhiteSpace(pdf.EmbeddedAssetId) && resolver != null)
        {
            try
            {
                var cached = resolver(pdf.EmbeddedAssetId);
                if (!string.IsNullOrWhiteSpace(cached) && File.Exists(cached))
                {
                    return cached;
                }
            }
            catch { }
        }

        if (!string.IsNullOrWhiteSpace(pdf.FilePath) && File.Exists(pdf.FilePath))
        {
            return pdf.FilePath;
        }

        return null;
    }

    public PdfPageTextLayout? GetPageTextLayout(PdfPlacement pdf, int pageIndex)
    {
        string? diskPath = ResolvePdfDiskPath(pdf);
        if (string.IsNullOrWhiteSpace(diskPath)) return null;
        return GetPageTextLayout(diskPath, pageIndex);
    }

    public PdfPageTextLayout? GetPageTextLayout(string diskPath, int pageIndex)
    {
        if (string.IsNullOrWhiteSpace(diskPath) || pageIndex < 0 || !File.Exists(diskPath)) return null;

        var key = (diskPath, pageIndex);
        lock (_layoutCacheLock)
        {
            if (_layoutCache.TryGetValue(key, out var cached))
            {
                return cached;
            }
        }

        if (!IsValidPdfFileHeader(diskPath, out _))
        {
            return null;
        }

        PdfPageTextLayout? extracted = ExtractPageTextLayoutFromPdfium(diskPath, pageIndex);
        if (extracted == null) return null;

        lock (_layoutCacheLock)
        {
            if (!_layoutCache.ContainsKey(key))
            {
                _layoutCache[key] = extracted;
                _layoutLru.AddFirst(key);
                while (_layoutLru.Count > MaxCachedPageLayouts && _layoutLru.Last != null)
                {
                    var oldest = _layoutLru.Last.Value;
                    _layoutLru.RemoveLast();
                    _layoutCache.Remove(oldest);
                }
            }
        }

        return extracted;
    }

    /// <summary>
    /// Fast path: returns cached plain text pages from RAM or persistent per-page SQLite table
    /// without touching pdfium.dll. Returns null if not yet fully indexed.
    /// </summary>
    public string[]? TryGetCachedPageTexts(string cacheKey)
    {
        if (string.IsNullOrWhiteSpace(cacheKey)) return null;

        lock (_plainTextCacheLock)
        {
            if (_documentPlainTextCache.TryGetValue(cacheKey, out var ram))
            {
                return ram;
            }
        }

        if (_indexStore != null)
        {
            var persisted = _indexStore.TryGetPdfPageTexts(cacheKey);
            if (persisted != null)
            {
                CachePlainTextInRam(cacheKey, persisted);
                return persisted;
            }
        }

        return null;
    }

    /// <summary>
    /// Returns plain text per page for a PDF placement, reading from RAM or persistent per-page
    /// <see cref="SearchIndexStore"/> when available, skipping poison-pill failed PDFs, and
    /// falling back to polite single-page-at-a-time PDFium extraction with strict handle disposal.
    /// </summary>
    public string[]? GetOrExtractPdfPageTexts(
        PdfPlacement pdf,
        Func<bool>? shouldStop = null,
        Func<string, string?>? customEmbeddedResolver = null,
        bool highPriority = false,
        Action<int, int, string>? onPageExtracted = null)
    {
        string cacheKey = SearchIndexStore.BuildPdfCacheKey(pdf);
        if (!string.IsNullOrWhiteSpace(cacheKey))
        {
            if (_indexStore?.IsFailedPdf(cacheKey) == true) return null;
            var cached = TryGetCachedPageTexts(cacheKey);
            if (cached != null) return cached;
        }

        if (shouldStop?.Invoke() == true) return null;

        string? diskPath = ResolvePdfDiskPath(pdf, customEmbeddedResolver);
        if (string.IsNullOrWhiteSpace(diskPath)) return null;

        if (string.IsNullOrWhiteSpace(cacheKey))
        {
            cacheKey = SearchIndexStore.BuildPdfCacheKey(pdf, diskPath);
            if (!string.IsNullOrWhiteSpace(cacheKey))
            {
                if (_indexStore?.IsFailedPdf(cacheKey) == true) return null;
                var cached = TryGetCachedPageTexts(cacheKey);
                if (cached != null) return cached;
            }
        }

        string storeKey = !string.IsNullOrWhiteSpace(cacheKey) ? cacheKey : diskPath;
        if (_indexStore?.IsFailedPdf(storeKey) == true) return null;

        var extracted = ExtractPdfPagesToStore(storeKey, diskPath, shouldStop, highPriority, onPageExtracted);
        if (extracted != null)
        {
            CachePlainTextInRam(storeKey, extracted);
        }
        return extracted;
    }

    /// <summary>
    /// Extracts text page-by-page from a PDF on disk into <see cref="SearchIndexStore"/> with full
    /// crash/bounds/poison-pill safety, cooperative yielding between every single page, and strict
    /// <c>finally</c> disposal of every PDFium handle.
    /// </summary>
    public string[]? ExtractPdfPagesToStore(
        string pdfCacheKey,
        string diskPath,
        Func<bool>? shouldStop = null,
        bool highPriority = false,
        Action<int, int, string>? onPageExtracted = null)
    {
        if (string.IsNullOrWhiteSpace(diskPath) || !File.Exists(diskPath)) return null;
        if (_indexStore?.IsFailedPdf(pdfCacheKey) == true) return null;

        // Pre-validate file size & %PDF- header before calling native pdfium.dll
        if (!IsValidPdfFileHeader(diskPath, out string headerErr))
        {
            _indexStore?.RecordFailedPdf(pdfCacheKey, headerErr);
            return null;
        }

        EnsureInitialized();
        nint doc = 0;
        int pageCount;

        using (var lease = highPriority ? PdfiumGate.AcquireHighPriority() : PdfiumGate.AcquireBackground(shouldStop))
        {
            if (!lease.Acquired) return null;
            doc = Native.FPDF_LoadDocument(diskPath, null);
            if (doc == 0)
            {
                uint err = Native.FPDF_GetLastError();
                _indexStore?.RecordFailedPdf(pdfCacheKey, MapPdfiumErrorCode(err));
                return null;
            }

            pageCount = Native.FPDF_GetPageCount(doc);
            if (pageCount <= 0 || pageCount > MaxSupportedPdfPages)
            {
                Native.FPDF_CloseDocument(doc);
                _indexStore?.RecordFailedPdf(pdfCacheKey, pageCount <= 0 ? "ZERO_PAGES" : "PAGE_COUNT_OUT_OF_RANGE");
                return null;
            }
        }

        try
        {
            var texts = new string[pageCount];
            for (int i = 0; i < pageCount; i++)
            {
                if (shouldStop?.Invoke() == true) return null;

                // Cooperative yield between every PDF page during Phase 2 so UI rendering & scrolling stay smooth
                if (!highPriority)
                {
                    if (PdfiumGate.HasHighPriorityWaiters) Thread.Sleep(2);
                    else if ((i & 1) == 0) Thread.Sleep(0);
                }

                string pageText = string.Empty;
                using (var lease = highPriority ? PdfiumGate.AcquireHighPriority() : PdfiumGate.AcquireBackground(shouldStop))
                {
                    if (!lease.Acquired) return null;

                    nint page = Native.FPDF_LoadPage(doc, i);
                    if (page != 0)
                    {
                        try
                        {
                            nint textPage = Native.FPDFText_LoadPage(page);
                            if (textPage != 0)
                            {
                                try
                                {
                                    int count = Native.FPDFText_CountChars(textPage);
                                    if (count > 0 && count <= MaxSupportedCharsPerPage)
                                    {
                                        var buf = new char[count + 1];
                                        int written = Native.FPDFText_GetText(textPage, 0, count, buf);
                                        if (written > 1)
                                        {
                                            int len = Math.Clamp(written - 1, 0, count);
                                            pageText = new string(buf, 0, len);
                                        }
                                    }
                                }
                                finally
                                {
                                    Native.FPDFText_ClosePage(textPage);
                                }
                            }
                        }
                        finally
                        {
                            Native.FPDF_ClosePage(page);
                        }
                    }
                }

                texts[i] = pageText;
                _indexStore?.SavePdfPageText(pdfCacheKey, i, pageCount, pageText);
                onPageExtracted?.Invoke(i, pageCount, pageText);
            }

            return texts;
        }
        finally
        {
            using var closeLease = PdfiumGate.AcquireHighPriority();
            if (doc != 0)
            {
                Native.FPDF_CloseDocument(doc);
            }
        }
    }

    private static bool IsValidPdfFileHeader(string diskPath, out string errorCode)
    {
        errorCode = string.Empty;
        try
        {
            var fi = new FileInfo(diskPath);
            if (!fi.Exists)
            {
                errorCode = "FILE_NOT_FOUND";
                return false;
            }
            if (fi.Length < 8)
            {
                errorCode = "EMPTY_OR_TRUNCATED_PDF";
                return false;
            }

            Span<byte> probe = stackalloc byte[1024];
            using var fs = new FileStream(diskPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int read = fs.Read(probe);
            if (read < 5)
            {
                errorCode = "EMPTY_OR_TRUNCATED_PDF";
                return false;
            }

            // PDF spec allows %PDF- anywhere within the first 1024 bytes
            ReadOnlySpan<byte> magic = "%PDF-"u8;
            if (probe[..read].IndexOf(magic) < 0)
            {
                errorCode = "INVALID_PDF_HEADER";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            errorCode = $"IO_ERROR:{ex.GetType().Name}";
            return false;
        }
    }

    private static string MapPdfiumErrorCode(uint err) => err switch
    {
        2 => "FPDF_ERR_FILE",
        3 => "FPDF_ERR_FORMAT",
        4 => "FPDF_ERR_PASSWORD",
        5 => "FPDF_ERR_SECURITY",
        6 => "FPDF_ERR_PAGE",
        _ => $"FPDF_ERR_{err}"
    };

    private void CachePlainTextInRam(string key, string[] texts)
    {
        lock (_plainTextCacheLock)
        {
            if (_documentPlainTextCache.ContainsKey(key))
            {
                _documentPlainTextCache[key] = texts;
                return;
            }

            _documentPlainTextCache[key] = texts;
            _plainTextLru.AddFirst(key);
            while (_plainTextLru.Count > MaxCachedPlainTextDocs && _plainTextLru.Last != null)
            {
                string oldest = _plainTextLru.Last.Value;
                _plainTextLru.RemoveLast();
                _documentPlainTextCache.Remove(oldest);
            }
        }
    }

    /// <summary>
    /// Searches all PDF placements on a single PageDocument and returns exact world-space highlight rectangles.
    /// When <paramref name="candidatePageIndices"/> is supplied (from FTS5 <c>chunk_ref</c>), ONLY opens and
    /// computes character highlight boxes for those matching PDF pages instead of scanning from page 0!
    /// </summary>
    public List<PdfSearchMatch> SearchDocumentPdfs(
        PageDocument doc,
        string query,
        CancellationToken ct = default,
        Func<bool>? shouldStop = null,
        Func<string, string?>? customEmbeddedResolver = null,
        IReadOnlyCollection<int>? candidatePageIndices = null)
    {
        var results = new List<PdfSearchMatch>();
        if (string.IsNullOrWhiteSpace(query) || doc.PdfPlacements.Count == 0)
        {
            return results;
        }

        string trimmed = query.Trim();
        const int MaxMatchesPerDocument = 400;
        bool IsStopped() => ct.IsCancellationRequested || shouldStop?.Invoke() == true;

        foreach (var pdf in doc.PdfPlacements)
        {
            if (results.Count >= MaxMatchesPerDocument || IsStopped()) break;

            // Targeted fast-path: if FTS already told us the exact matching PDF page indices, skip full-doc text scan!
            if (candidatePageIndices != null && candidatePageIndices.Count > 0 && doc.PdfPlacements.Count == 1)
            {
                string? targetedDiskPath = ResolvePdfDiskPath(pdf, customEmbeddedResolver);
                if (!string.IsNullOrWhiteSpace(targetedDiskPath))
                {
                    foreach (int pageIdx in candidatePageIndices)
                    {
                        if (results.Count >= MaxMatchesPerDocument || IsStopped()) break;
                        if (pageIdx < 0 || pageIdx >= pdf.Pages.Count) continue;

                        ExtractMatchesFromSinglePdfPage(pdf, targetedDiskPath, pageIdx, trimmed, MaxMatchesPerDocument, results);
                    }
                    continue;
                }
            }

            var pageTexts = GetOrExtractPdfPageTexts(pdf, IsStopped, customEmbeddedResolver, highPriority: true);
            if (pageTexts == null || pageTexts.Length == 0) continue;

            string? diskPath = null;
            int pageCount = Math.Min(pageTexts.Length, pdf.Pages.Count);
            for (int pageIdx = 0; pageIdx < pageCount; pageIdx++)
            {
                if (results.Count >= MaxMatchesPerDocument || IsStopped()) break;
                string pageText = pageTexts[pageIdx];
                if (string.IsNullOrEmpty(pageText)) continue;

                if (pageText.AsSpan().IndexOf(trimmed.AsSpan(), StringComparison.OrdinalIgnoreCase) < 0) continue;

                diskPath ??= ResolvePdfDiskPath(pdf, customEmbeddedResolver);
                if (string.IsNullOrWhiteSpace(diskPath)) break;

                ExtractMatchesFromSinglePdfPage(pdf, diskPath, pageIdx, trimmed, MaxMatchesPerDocument, results);
            }
        }

        return results;
    }

    private void ExtractMatchesFromSinglePdfPage(
        PdfPlacement pdf,
        string diskPath,
        int pageIdx,
        string trimmed,
        int maxMatches,
        List<PdfSearchMatch> results)
    {
        var layout = GetPageTextLayout(diskPath, pageIdx);
        if (layout == null || layout.CharCount == 0) return;

        var pageWorldRect = pdf.GetPageWorldRect(pageIdx);
        ReadOnlySpan<char> textSpan = layout.Text.AsSpan();
        ReadOnlySpan<char> querySpan = trimmed.AsSpan();
        int searchPos = 0;

        while (searchPos < textSpan.Length && results.Count < maxMatches)
        {
            int rel = textSpan.Slice(searchPos).IndexOf(querySpan, StringComparison.OrdinalIgnoreCase);
            if (rel < 0) break;
            int idx = searchPos + rel;

            int endIdx = idx + trimmed.Length - 1;
            var normRects = layout.BuildSelectionRects(idx, endIdx);
            if (normRects.Count > 0)
            {
                var worldRects = new List<WorldRect>(normRects.Count);
                double minL = double.PositiveInfinity, minT = double.PositiveInfinity;
                double maxR = double.NegativeInfinity, maxB = double.NegativeInfinity;
                foreach (var nr in normRects)
                {
                    var wr = nr.ToWorldRect(pageWorldRect);
                    worldRects.Add(wr);
                    if (wr.Left < minL) minL = wr.Left;
                    if (wr.Top < minT) minT = wr.Top;
                    if (wr.Right > maxR) maxR = wr.Right;
                    if (wr.Bottom > maxB) maxB = wr.Bottom;
                }

                results.Add(new PdfSearchMatch(
                    pdf.Id,
                    pageIdx,
                    idx,
                    trimmed.Length,
                    worldRects,
                    new WorldRect(minL, minT, maxR, maxB)));
            }

            searchPos = idx + Math.Max(1, trimmed.Length);
        }
    }

    /// <summary>
    /// Counts how many text matches exist in a PageDocument's PDFs (and TextNotes) without building char boxes.
    /// </summary>
    public int CountDocumentMatches(PageDocument doc, string query, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return 0;
        string trimmed = query.Trim();
        int total = 0;

        foreach (var note in doc.TextNotes)
        {
            if (!string.IsNullOrEmpty(note.Text))
            {
                total += InkSearchHelpers.CountOccurrences(note.Text, trimmed);
            }
        }

        foreach (var pdf in doc.PdfPlacements)
        {
            ct.ThrowIfCancellationRequested();
            var pageTexts = GetOrExtractPdfPageTexts(pdf, () => ct.IsCancellationRequested);
            if (pageTexts == null) continue;

            for (int i = 0; i < pageTexts.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (!string.IsNullOrEmpty(pageTexts[i]))
                {
                    total += InkSearchHelpers.CountOccurrences(pageTexts[i], trimmed);
                }
            }
        }

        return total;
    }

    private static PdfPageTextLayout? ExtractPageTextLayoutFromPdfium(string diskPath, int pageIndex)
    {
        EnsureInitialized();

        using var lease = PdfiumGate.AcquireHighPriority();
        nint doc = Native.FPDF_LoadDocument(diskPath, null);
        if (doc == 0) return null;

        try
        {
            int pageCount = Native.FPDF_GetPageCount(doc);
            if (pageCount <= 0 || pageIndex < 0 || pageIndex >= pageCount) return null;

            nint page = Native.FPDF_LoadPage(doc, pageIndex);
            if (page == 0) return null;

            try
            {
                nint textPage = Native.FPDFText_LoadPage(page);
                if (textPage == 0) return null;

                try
                {
                    int count = Native.FPDFText_CountChars(textPage);
                    if (count <= 0 || count > MaxSupportedCharsPerPage)
                    {
                        return new PdfPageTextLayout { Text = string.Empty, CharBoxes = [] };
                    }

                    var chars = new char[count];
                    var boxes = new NormalizedRect[count];
                    for (int i = 0; i < count; i++)
                    {
                        uint cp = Native.FPDFText_GetUnicode(textPage, i);
                        char ch = cp is > 0 and <= 0xFFFF ? (char)cp : ' ';
                        chars[i] = ch;

                        if (char.IsControl(ch))
                        {
                            boxes[i] = default;
                            continue;
                        }

                        if (Native.FPDFText_GetCharBox(textPage, i, out double left, out double right, out double bottom, out double top) != 0)
                        {
                            Native.FPDF_PageToDevice(page, 0, 0, NormScale, NormScale, 0, left, top, out int devL, out int devT);
                            Native.FPDF_PageToDevice(page, 0, 0, NormScale, NormScale, 0, right, bottom, out int devR, out int devB);

                            double nl = Math.Clamp(Math.Min(devL, devR) / (double)NormScale, 0.0, 1.0);
                            double nr = Math.Clamp(Math.Max(devL, devR) / (double)NormScale, 0.0, 1.0);
                            double nt = Math.Clamp(Math.Min(devT, devB) / (double)NormScale, 0.0, 1.0);
                            double nb = Math.Clamp(Math.Max(devT, devB) / (double)NormScale, 0.0, 1.0);

                            if (nr > nl && nb > nt)
                            {
                                boxes[i] = new NormalizedRect(nl, nt, nr, nb);
                            }
                        }
                    }

                    return new PdfPageTextLayout
                    {
                        Text = new string(chars),
                        CharBoxes = boxes
                    };
                }
                finally
                {
                    Native.FPDFText_ClosePage(textPage);
                }
            }
            finally
            {
                Native.FPDF_ClosePage(page);
            }
        }
        finally
        {
            Native.FPDF_CloseDocument(doc);
        }
    }

    private static void EnsureInitialized() => PdfiumGate.EnsureInitialized();

    private static class Native
    {
        private const string DllName = "pdfium.dll";

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint FPDF_GetLastError();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern nint FPDF_LoadDocument(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string filePath,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string? password);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void FPDF_CloseDocument(nint document);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int FPDF_GetPageCount(nint document);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern nint FPDF_LoadPage(nint document, int pageIndex);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void FPDF_ClosePage(nint page);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int FPDF_PageToDevice(
            nint page,
            int startX,
            int startY,
            int sizeX,
            int sizeY,
            int rotate,
            double pageX,
            double pageY,
            out int deviceX,
            out int deviceY);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern nint FPDFText_LoadPage(nint page);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void FPDFText_ClosePage(nint textPage);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int FPDFText_CountChars(nint textPage);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint FPDFText_GetUnicode(nint textPage, int index);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        public static extern int FPDFText_GetText(nint textPage, int startIndex, int count, [Out] char[] result);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int FPDFText_GetCharBox(
            nint textPage,
            int index,
            out double left,
            out double right,
            out double bottom,
            out double top);
    }
}
