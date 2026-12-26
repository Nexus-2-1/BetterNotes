using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using BetterNotes.Core.Models;
using PDFtoImage;
using SkiaSharp;

namespace BetterNotes.App.Rendering;

/// <summary>
/// Virtualized, memory-bounded PDFium page renderer using an LRU bitmap cache, a persistent
/// native FPDF_DOCUMENT handle pool (so 1000+ page PDFs never re-parse XRef tables per page),
/// and a BelowNormal-priority LIFO background worker thread that never stalls UI panning.
/// </summary>
public sealed class PdfRenderService : IPdfPageBitmapProvider
{
    private readonly record struct CacheKey(string SourceKey, int PageIndex, int DpiBucket);
    private readonly record struct RenderRequest(CacheKey Key, string? EmbeddedAssetId, string FallbackFilePath);

    private sealed class CacheEntry
    {
        public required CacheKey Key { get; init; }
        public required SKImage Image { get; init; }
        public required long EstimatedBytes { get; init; }
        public LinkedListNode<CacheKey>? LruNode { get; set; }
    }

    private sealed class OpenPdfDocEntry
    {
        public required string DiskPath { get; init; }
        public required nint DocumentHandle { get; init; }
        public LinkedListNode<string>? LruNode { get; set; }
    }

    private const long MaxCacheBytes = 220L * 1024 * 1024; // ~220 MB hard pixel cap
    private const int MaxPendingQueue = 36;
    private const int MaxOpenDocuments = 4;

    private const int FPDFBitmap_BGRA = 4;
    private const int FPDF_ANNOT = 0x01;

    private readonly Func<string, string?>? _embeddedPdfResolver;
    private readonly ConcurrentDictionary<string, string> _resolvedDiskPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _missingSources = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _cacheLock = new();
    private readonly Dictionary<CacheKey, CacheEntry> _cache = new();
    private readonly LinkedList<CacheKey> _lru = new();
    private long _currentCacheBytes;

    // Persistent native PDFium document handle pool (accessed strictly inside PdfiumGate.SyncRoot)
    private readonly Dictionary<string, OpenPdfDocEntry> _openDocs = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _openDocsLru = new();

    private readonly object _queueLock = new();
    private readonly LinkedList<RenderRequest> _workStack = new();
    private readonly HashSet<CacheKey> _queuedOrInFlight = new();
    private readonly SemaphoreSlim _workSignal = new(0);

    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _workerThread;
    private bool _disposed;

    public event Action? PageRendered;

    public PdfRenderService(Func<string, string?>? embeddedPdfResolver = null)
    {
        _embeddedPdfResolver = embeddedPdfResolver;
        _workerThread = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = "BetterNotes.PdfRenderWorker"
        };
        _workerThread.Start();
    }

    public Task<IReadOnlyList<(double WidthPt, double HeightPt)>> ReadPageSizesAsync(string filePath, CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<(double WidthPt, double HeightPt)>>(() =>
        {
            ct.ThrowIfCancellationRequested();

            // Fast native PDFium path (instantaneous even on 1000+ page PDFs)
            try
            {
                PdfiumGate.EnsureInitialized();
                using (PdfiumGate.AcquireHighPriority())
                {
                    nint doc = Native.FPDF_LoadDocument(filePath, null);
                    if (doc != 0)
                    {
                        try
                        {
                            int pageCount = Native.FPDF_GetPageCount(doc);
                            if (pageCount > 0)
                            {
                                var nativeResult = new List<(double WidthPt, double HeightPt)>(pageCount);
                                for (int i = 0; i < pageCount; i++)
                                {
                                    ct.ThrowIfCancellationRequested();
                                    if (Native.FPDF_GetPageSizeByIndex(doc, i, out double w, out double h) != 0 && w > 0 && h > 0)
                                    {
                                        nativeResult.Add((w, h));
                                    }
                                    else
                                    {
                                        nativeResult.Add((595.0, 842.0));
                                    }
                                }
                                return nativeResult;
                            }
                        }
                        finally
                        {
                            Native.FPDF_CloseDocument(doc);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Fall through to stream-based fallback below
            }

            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            IReadOnlyList<System.Drawing.SizeF> sizes;
            using (PdfiumGate.AcquireHighPriority())
            {
                sizes = Conversion.GetPageSizes(stream, leaveOpen: false).ToList();
            }
            var result = new List<(double WidthPt, double HeightPt)>(sizes.Count);
            foreach (var sz in sizes)
            {
                result.Add((sz.Width, sz.Height));
            }
            return result;
        }, ct);
    }

    public static string GetSourceKey(PdfPlacement pdf)
        => !string.IsNullOrWhiteSpace(pdf.EmbeddedAssetId)
            ? $"embedded:{pdf.EmbeddedAssetId}"
            : pdf.FilePath;

    public SKImage? RequestPageImage(PdfPlacement pdf, int pageIndex, int dpiBucket, out bool isExactDpi, out bool isSourceMissing, bool allowEnqueue = true)
    {
        string sourceKey = GetSourceKey(pdf);
        if (_missingSources.ContainsKey(sourceKey))
        {
            isExactDpi = false;
            isSourceMissing = true;
            return null;
        }

        isSourceMissing = false;
        var key = new CacheKey(sourceKey, pageIndex, dpiBucket);
        SKImage? fallback = null;

        lock (_cacheLock)
        {
            if (_cache.TryGetValue(key, out var exact))
            {
                TouchLruNoLock(exact);
                isExactDpi = true;
                return exact.Image;
            }

            // Look for any cached DPI version of the same page to display immediately while target DPI renders
            int bestDiff = int.MaxValue;
            foreach (var kvp in _cache)
            {
                if (kvp.Key.PageIndex == pageIndex &&
                    string.Equals(kvp.Key.SourceKey, sourceKey, StringComparison.OrdinalIgnoreCase))
                {
                    int diff = Math.Abs(kvp.Key.DpiBucket - dpiBucket);
                    if (diff < bestDiff)
                    {
                        bestDiff = diff;
                        fallback = kvp.Value.Image;
                    }
                }
            }
        }

        isExactDpi = false;
        if (allowEnqueue)
        {
            EnqueueRender(new RenderRequest(key, pdf.EmbeddedAssetId, pdf.FilePath));
        }
        return fallback;
    }

    private void EnqueueRender(RenderRequest request)
    {
        if (_disposed) return;

        bool shouldSignal = false;
        lock (_queueLock)
        {
            if (_queuedOrInFlight.Contains(request.Key))
            {
                // Bump to top of LIFO stack if still queued so currently visible pages render first
                for (var node = _workStack.First; node != null; node = node.Next)
                {
                    if (node.Value.Key == request.Key)
                    {
                        if (node != _workStack.First)
                        {
                            _workStack.Remove(node);
                            _workStack.AddFirst(node);
                        }
                        break;
                    }
                }
                return;
            }

            _queuedOrInFlight.Add(request.Key);
            _workStack.AddFirst(request);
            shouldSignal = true;

            // Drop oldest off-screen queued pages if user scrolled rapidly
            while (_workStack.Count > MaxPendingQueue)
            {
                var stale = _workStack.Last!.Value;
                _workStack.RemoveLast();
                _queuedOrInFlight.Remove(stale.Key);
            }
        }

        if (shouldSignal)
        {
            try { _workSignal.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private string? ResolveDiskPath(RenderRequest request)
    {
        string sourceKey = request.Key.SourceKey;
        if (_resolvedDiskPaths.TryGetValue(sourceKey, out var cachedPath) && File.Exists(cachedPath))
        {
            return cachedPath;
        }

        string? resolved = null;
        if (!string.IsNullOrWhiteSpace(request.EmbeddedAssetId) && _embeddedPdfResolver != null)
        {
            try
            {
                resolved = _embeddedPdfResolver(request.EmbeddedAssetId);
            }
            catch
            {
                resolved = null;
            }
        }

        if (string.IsNullOrWhiteSpace(resolved) &&
            !string.IsNullOrWhiteSpace(request.FallbackFilePath) &&
            File.Exists(request.FallbackFilePath))
        {
            resolved = request.FallbackFilePath;
        }

        if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
        {
            _resolvedDiskPaths[sourceKey] = resolved;
            _missingSources.TryRemove(sourceKey, out _);
            return resolved;
        }

        _missingSources[sourceKey] = 1;
        return null;
    }

    private void WorkerLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                _workSignal.Wait(_cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            RenderRequest request;
            lock (_queueLock)
            {
                if (_workStack.Count == 0)
                {
                    continue;
                }
                request = _workStack.First!.Value;
                _workStack.RemoveFirst();
            }

            try
            {
                string? diskPath = ResolveDiskPath(request);
                if (diskPath != null)
                {
                    SKImage? image = RenderPageToImage(diskPath, request.Key.PageIndex, request.Key.DpiBucket, out long bytes);
                    if (image != null)
                    {
                        PutInCache(request.Key, image, bytes);
                        PageRendered?.Invoke();
                    }
                }
                else
                {
                    PageRendered?.Invoke();
                }
            }
            catch
            {
                // Ignore transient file access or corrupted page render errors without crashing UI
            }
            finally
            {
                lock (_queueLock)
                {
                    _queuedOrInFlight.Remove(request.Key);
                }
            }
        }
    }

    private SKImage? RenderPageToImage(string diskPath, int pageIndex, int dpiBucket, out long estimatedBytes)
    {
        estimatedBytes = 0;

        // 1. Fast path: persistent native FPDF_DOCUMENT handle pool + direct BGRA render into SKBitmap (~10-25ms/page)
        try
        {
            PdfiumGate.EnsureInitialized();
            using (PdfiumGate.AcquireHighPriority())
            {
                if (_disposed) return null;

                nint doc = GetOrOpenDocumentNoLock(diskPath);
                if (doc != 0)
                {
                    nint page = Native.FPDF_LoadPage(doc, pageIndex);
                    if (page != 0)
                    {
                        try
                        {
                            double widthPt = Native.FPDF_GetPageWidth(page);
                            double heightPt = Native.FPDF_GetPageHeight(page);
                            if (widthPt > 0.5 && heightPt > 0.5)
                            {
                                double scale = dpiBucket / 72.0;
                                int pixelW = Math.Clamp((int)Math.Round(widthPt * scale), 1, 8192);
                                int pixelH = Math.Clamp((int)Math.Round(heightPt * scale), 1, 8192);

                                using var bitmap = new SKBitmap(pixelW, pixelH, SKColorType.Bgra8888, SKAlphaType.Premul);
                                nint fpdfBmp = Native.FPDFBitmap_CreateEx(pixelW, pixelH, FPDFBitmap_BGRA, bitmap.GetPixels(), bitmap.RowBytes);
                                if (fpdfBmp != 0)
                                {
                                    try
                                    {
                                        Native.FPDFBitmap_FillRect(fpdfBmp, 0, 0, pixelW, pixelH, 0xFFFFFFFFu);
                                        Native.FPDF_RenderPageBitmap(fpdfBmp, page, 0, 0, pixelW, pixelH, 0, FPDF_ANNOT);
                                    }
                                    finally
                                    {
                                        Native.FPDFBitmap_Destroy(fpdfBmp);
                                    }

                                    // SetImmutable makes SKImage.FromBitmap share the pixel buffer with zero memcpy
                                    bitmap.SetImmutable();
                                    var img = SKImage.FromBitmap(bitmap);
                                    if (img != null)
                                    {
                                        estimatedBytes = (long)pixelW * pixelH * 4L;
                                        return img;
                                    }
                                }
                            }
                        }
                        finally
                        {
                            Native.FPDF_ClosePage(page);
                        }
                    }
                }
            }
        }
        catch
        {
            // Fall through to stream-based fallback below
        }

        // 2. Fallback path (e.g., unusual path encoding or stream-only edge cases)
        using var stream = new FileStream(diskPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var options = new RenderOptions(
            Dpi: dpiBucket,
            WithAnnotations: true,
            WithFormFill: true,
            BackgroundColor: SKColors.White);

        SKBitmap fallbackBmp;
        using (PdfiumGate.AcquireHighPriority())
        {
            if (_disposed) return null;
            fallbackBmp = Conversion.ToImage(stream, page: new Index(pageIndex), leaveOpen: false, password: null, options: options);
        }

        using (fallbackBmp)
        {
            fallbackBmp.SetImmutable();
            var image = SKImage.FromBitmap(fallbackBmp);
            if (image != null)
            {
                estimatedBytes = (long)fallbackBmp.Width * fallbackBmp.Height * 4L;
            }
            return image;
        }
    }

    private nint GetOrOpenDocumentNoLock(string diskPath)
    {
        if (_openDocs.TryGetValue(diskPath, out var existing))
        {
            if (existing.LruNode != null && existing.LruNode != _openDocsLru.First)
            {
                _openDocsLru.Remove(existing.LruNode);
                _openDocsLru.AddFirst(existing.LruNode);
            }
            return existing.DocumentHandle;
        }

        nint handle = Native.FPDF_LoadDocument(diskPath, null);
        if (handle == 0)
        {
            return 0;
        }

        var node = _openDocsLru.AddFirst(diskPath);
        _openDocs[diskPath] = new OpenPdfDocEntry
        {
            DiskPath = diskPath,
            DocumentHandle = handle,
            LruNode = node
        };

        while (_openDocs.Count > MaxOpenDocuments && _openDocsLru.Last != null)
        {
            string oldestPath = _openDocsLru.Last.Value;
            _openDocsLru.RemoveLast();
            if (_openDocs.Remove(oldestPath, out var evicted))
            {
                Native.FPDF_CloseDocument(evicted.DocumentHandle);
            }
        }

        return handle;
    }

    private void CloseAllOpenDocuments()
    {
        using (PdfiumGate.AcquireHighPriority())
        {
            foreach (var entry in _openDocs.Values)
            {
                if (entry.DocumentHandle != 0)
                {
                    Native.FPDF_CloseDocument(entry.DocumentHandle);
                }
            }
            _openDocs.Clear();
            _openDocsLru.Clear();
        }
    }

    private void PutInCache(CacheKey key, SKImage image, long estimatedBytes)
    {
        lock (_cacheLock)
        {
            if (_disposed)
            {
                image.Dispose();
                return;
            }

            if (_cache.TryGetValue(key, out var existing))
            {
                if (existing.LruNode != null) _lru.Remove(existing.LruNode);
                _currentCacheBytes -= existing.EstimatedBytes;
                existing.Image.Dispose();
                _cache.Remove(key);
            }

            var node = _lru.AddFirst(key);
            _cache[key] = new CacheEntry
            {
                Key = key,
                Image = image,
                EstimatedBytes = estimatedBytes,
                LruNode = node
            };
            _currentCacheBytes += estimatedBytes;

            while (_currentCacheBytes > MaxCacheBytes && _lru.Count > 4)
            {
                var oldestKey = _lru.Last!.Value;
                _lru.RemoveLast();
                if (_cache.TryGetValue(oldestKey, out var evicted))
                {
                    _cache.Remove(oldestKey);
                    _currentCacheBytes -= evicted.EstimatedBytes;
                    evicted.Image.Dispose();
                }
            }
        }
    }

    private void TouchLruNoLock(CacheEntry entry)
    {
        if (entry.LruNode != null && entry.LruNode != _lru.First)
        {
            _lru.Remove(entry.LruNode);
            _lru.AddFirst(entry.LruNode);
        }
    }

    public void ClearCache()
    {
        _resolvedDiskPaths.Clear();
        _missingSources.Clear();
        CloseAllOpenDocuments();

        lock (_cacheLock)
        {
            foreach (var entry in _cache.Values)
            {
                entry.Image.Dispose();
            }
            _cache.Clear();
            _lru.Clear();
            _currentCacheBytes = 0;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        try { _workerThread.Join(TimeSpan.FromMilliseconds(500)); } catch { }
        ClearCache();
        _workSignal.Dispose();
        _cts.Dispose();
    }

    private static class Native
    {
        private const string DllName = "pdfium.dll";

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern nint FPDF_LoadDocument(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string filePath,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string? password);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void FPDF_CloseDocument(nint document);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int FPDF_GetPageCount(nint document);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int FPDF_GetPageSizeByIndex(nint document, int pageIndex, out double width, out double height);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern nint FPDF_LoadPage(nint document, int pageIndex);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void FPDF_ClosePage(nint page);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern double FPDF_GetPageWidth(nint page);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern double FPDF_GetPageHeight(nint page);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern nint FPDFBitmap_CreateEx(int width, int height, int format, nint firstScan, int stride);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int FPDFBitmap_FillRect(nint bitmap, int left, int top, int width, int height, uint color);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void FPDF_RenderPageBitmap(nint bitmap, nint page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void FPDFBitmap_Destroy(nint bitmap);
    }
}
