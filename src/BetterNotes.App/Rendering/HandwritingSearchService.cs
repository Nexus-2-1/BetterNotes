using System.Collections.Concurrent;
using BetterNotes.Core.Canvas;
using BetterNotes.Core.Models;
using Windows.Foundation;
using Windows.UI.Input.Inking;
using Windows.UI.Input.Inking.Analysis;
using InkStroke = BetterNotes.Core.Models.InkStroke;
using WinInkPoint = Windows.UI.Input.Inking.InkPoint;

namespace BetterNotes.App.Rendering;

/// <summary>
/// Offline handwriting search service powered by the native Windows 10/11 InkRecognizerContainer.
/// Groups pen strokes into 2D spatial clusters while strictly preserving chronological drawing order,
/// recognizes words asynchronously on a background thread, and caches results per page keyed by
/// a stroke fingerprint so repeated searches are instant.
/// </summary>
public sealed class HandwritingSearchService
{
    public sealed record RecognizedInkWord(
        IReadOnlyList<string> Candidates,
        WorldRect BoundsWorld);

    private sealed record CachedPageRecognition(
        ulong StrokeFingerprint,
        List<RecognizedInkWord> Words);

    private sealed class InFlightRecognition
    {
        public Task<List<RecognizedInkWord>> Task { get; set; } = System.Threading.Tasks.Task.FromResult(new List<RecognizedInkWord>());
    }

    private readonly ConcurrentDictionary<string, CachedPageRecognition> _pageCache = new(StringComparer.Ordinal);
    private readonly object _inFlightLock = new();
    private readonly Dictionary<(string PageId, ulong Fingerprint), InFlightRecognition> _inFlightRecognitions = new();
    private readonly SemaphoreSlim _recognizerGate = new(1, 1);
    private InkRecognizerContainer? _sharedRecognizerContainer;
    private bool _recognizerUnavailable;
    private string? _cachedRecognizerSummary;
    private int _cacheGeneration;
    private volatile string? _activePageId;

    public void ClearCache()
    {
        Interlocked.Increment(ref _cacheGeneration);
        _pageCache.Clear();
        lock (_inFlightLock)
        {
            _inFlightRecognitions.Clear();
        }
    }

    public string GetActiveRecognizerSummary()
    {
        if (_cachedRecognizerSummary != null)
        {
            return _cachedRecognizerSummary;
        }

        try
        {
            var container = new InkRecognizerContainer();
            var recognizers = container.GetRecognizers();
            if (recognizers == null || recognizers.Count == 0)
            {
                _recognizerUnavailable = true;
                _cachedRecognizerSummary = "No Windows Ink handwriting recognizer installed on this PC.";
                return _cachedRecognizerSummary;
            }

            _cachedRecognizerSummary = $"Active recognizer: {recognizers[0].Name}";
            return _cachedRecognizerSummary;
        }
        catch (Exception ex)
        {
            _recognizerUnavailable = true;
            _cachedRecognizerSummary = $"Windows Ink recognizer unavailable ({ex.Message})";
            return _cachedRecognizerSummary;
        }
    }

    public async Task<List<PdfSearchMatch>> SearchDocumentAsync(
        PageDocument doc,
        string query,
        CancellationToken ct = default)
    {
        var results = new List<PdfSearchMatch>();
        if (_recognizerUnavailable || string.IsNullOrWhiteSpace(query))
        {
            return results;
        }

        var words = await GetOrRecognizePageWordsAsync(doc, ct).ConfigureAwait(false);
        if (words.Count == 0)
        {
            return results;
        }

        MatchWords(words, doc.PageId, query.Trim(), results);
        return results;
    }

    public async Task<int> CountDocumentMatchesAsync(
        PageDocument doc,
        string query,
        CancellationToken ct = default)
    {
        var matches = await SearchDocumentAsync(doc, query, ct).ConfigureAwait(false);
        return matches.Count;
    }

    /// <summary>
    /// Recognizes all handwritten words on a page (or returns the cached recognition results if strokes
    /// have not changed). Deduplicates in-flight recognition per (pageId, strokeFingerprint) so typing
    /// multiple search characters reuses the same background recognition pass without ever calling
    /// WinRT IAsyncInfo.Cancel() (which deadlocks cross-thread when triggered from the WPF UI thread).
    /// </summary>
    public async Task<List<RecognizedInkWord>> GetOrRecognizePageWordsAsync(PageDocument doc, CancellationToken ct = default)
    {
        // Snapshot the stroke list quickly, then perform ALL fingerprinting, 2D spatial clustering,
        // and WinRT recognition strictly off the UI thread so large PDFs with thousands of strokes never freeze the app.
        var strokeSnapshot = doc.Strokes.ToList();
        string pageId = doc.PageId ?? string.Empty;
        if (!string.IsNullOrEmpty(pageId))
        {
            _activePageId = pageId;
        }

        // Compute stroke filtering + fingerprint off the UI thread
        var (penStrokes, fingerprint) = await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var list = new List<InkStroke>(strokeSnapshot.Count);
            for (int i = 0; i < strokeSnapshot.Count; i++)
            {
                var s = strokeSnapshot[i];
                if (s.Tool == InkToolKind.Pen && !s.IsShape && s.Points.Count > 0)
                {
                    var b = s.Bounds;
                    // Skip giant non-handwriting border/separator strokes that can stress or crash Windows Ink
                    if (b.Width <= 1400.0 && b.Height <= 1000.0)
                    {
                        list.Add(s);
                    }
                }
            }
            ulong fp = list.Count > 0 ? ComputeStrokeFingerprint(list) : 0UL;
            return (list, fp);
        }, ct).ConfigureAwait(false);

        if (penStrokes.Count == 0)
        {
            return [];
        }

        if (!string.IsNullOrEmpty(pageId) &&
            _pageCache.TryGetValue(pageId, out var cached) &&
            cached.StrokeFingerprint == fingerprint)
        {
            return cached.Words;
        }

        // Deduplicate per (pageId, fingerprint): typing 'k' -> 'kr' -> 'kra' attaches to the same
        // in-flight page indexing pass, and cancelling a keystroke only cancels WaitAsync(ct) in 0ms!
        var key = (pageId, fingerprint);
        Task<List<RecognizedInkWord>> sharedTask;
        int startGeneration = Volatile.Read(ref _cacheGeneration);

        lock (_inFlightLock)
        {
            if (_inFlightRecognitions.TryGetValue(key, out var existing) && !existing.Task.IsCompleted)
            {
                sharedTask = existing.Task;
            }
            else
            {
                var entry = new InFlightRecognition();
                _inFlightRecognitions[key] = entry;
                sharedTask = RunPageRecognitionUnboundAsync(pageId, fingerprint, penStrokes, startGeneration, entry);
                entry.Task = sharedTask;
            }
        }

        return await sharedTask.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task<List<RecognizedInkWord>> RunPageRecognitionUnboundAsync(
        string pageId,
        ulong fingerprint,
        List<InkStroke> penStrokes,
        int startGeneration,
        InFlightRecognition entry)
    {
        var key = (pageId, fingerprint);
        try
        {
            return await Task.Run(async () =>
            {
                var clusters = BuildSpatialClusters(penStrokes, CancellationToken.None);
                var recognizedWords = new List<RecognizedInkWord>();
                bool allSucceeded = true;

                foreach (var cluster in clusters)
                {
                    // Cooperatively yield/stop between clusters if cache was cleared or user switched pages
                    if (Volatile.Read(ref _cacheGeneration) != startGeneration)
                    {
                        return [];
                    }
                    if (!string.IsNullOrEmpty(pageId) &&
                        !string.IsNullOrEmpty(_activePageId) &&
                        !string.Equals(_activePageId, pageId, StringComparison.Ordinal))
                    {
                        return [];
                    }

                    var (clusterWords, succeeded) = await RecognizeClusterAsync(cluster).ConfigureAwait(false);
                    if (_recognizerUnavailable) return [];
                    if (!succeeded) allSucceeded = false;
                    recognizedWords.AddRange(clusterWords);
                }

                // Sort into natural reading order (top-to-bottom lines, left-to-right within a line)
                recognizedWords.Sort((a, b) =>
                {
                    double lineTol = Math.Max(14.0, Math.Min(a.BoundsWorld.Height, b.BoundsWorld.Height) * 0.65);
                    if (Math.Abs(a.BoundsWorld.CenterY - b.BoundsWorld.CenterY) <= lineTol)
                    {
                        return a.BoundsWorld.Left.CompareTo(b.BoundsWorld.Left);
                    }
                    return a.BoundsWorld.Top.CompareTo(b.BoundsWorld.Top);
                });

                // Only cache when recognition succeeded cleanly and cache was not invalidated mid-run
                if (allSucceeded &&
                    !string.IsNullOrEmpty(pageId) &&
                    Volatile.Read(ref _cacheGeneration) == startGeneration)
                {
                    _pageCache[pageId] = new CachedPageRecognition(fingerprint, recognizedWords);
                }

                return recognizedWords;
            }).ConfigureAwait(false);
        }
        finally
        {
            lock (_inFlightLock)
            {
                if (_inFlightRecognitions.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
                {
                    _inFlightRecognitions.Remove(key);
                }
            }
        }
    }

    /// <summary>
    /// Recognizes selected freehand pen strokes (strictly ignoring markers and drawn shapes)
    /// and returns each recognized word paired with its exact source <see cref="InkStroke"/>s.
    /// </summary>
    public async Task<List<RecognizedHandwritingWord>> RecognizeSelectedPenStrokesAsync(
        IReadOnlyList<InkStroke> strokes,
        CancellationToken ct = default)
    {
        var penStrokes = strokes
            .Where(s => s.Tool == InkToolKind.Pen && !s.IsShape && s.Points.Count > 0)
            .ToList();
        if (penStrokes.Count == 0 || _recognizerUnavailable)
        {
            return [];
        }

        var clusters = BuildSpatialClusters(penStrokes);
        var recognized = new List<RecognizedHandwritingWord>();

        foreach (var cluster in clusters)
        {
            ct.ThrowIfCancellationRequested();
            var clusterWords = await RecognizeClusterWithStrokeMappingAsync(cluster, ct).ConfigureAwait(false);
            if (_recognizerUnavailable) return [];
            recognized.AddRange(clusterWords);
        }

        return recognized;
    }

    /// <summary>
    /// Windows <see cref="InkAnalyzer"/> gatekeeper for BetterNotes v5 Handwriting Beautifier:
    /// - Queries <c>InkAnalysisNodeKind.InkWord</c> and groups words under their parent <c>InkAnalysisLine</c>
    ///   (extracting <c>RotatedBoundingRect</c> line angle and <c>RecognizedText</c>).
    /// - Strictly ignores <c>InkAnalysisNodeKind.InkDrawing</c> nodes so circles around words, arrows,
    ///   underlines, sketches, and diagrams are NEVER touched by the beautifier.
    /// </summary>
    public async Task<List<AnalyzedInkLine>> AnalyzeInkForBeautificationAsync(
        IReadOnlyList<InkStroke> strokes,
        CancellationToken ct = default)
    {
        var penStrokes = strokes
            .Where(s => s.Tool == InkToolKind.Pen && !s.IsShape && s.Points.Count >= 2)
            .ToList();
        if (penStrokes.Count == 0 || _recognizerUnavailable)
        {
            return [];
        }

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        foreach (var s in penStrokes)
        {
            var b = s.Bounds;
            if (b.Left < minX) minX = b.Left;
            if (b.Top < minY) minY = b.Top;
        }

        const double pad = 24.0;
        double offsetX = minX - pad;
        double offsetY = minY - pad;

        return await Task.Run(async () =>
        {
            await _recognizerGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                var analyzer = new InkAnalyzer();
                var builder = new InkStrokeBuilder();
                var strokeByWinId = new Dictionary<uint, InkStroke>(penStrokes.Count);
                var winStrokes = new List<Windows.UI.Input.Inking.InkStroke>(penStrokes.Count);

                foreach (var s in penStrokes)
                {
                    var winPoints = new List<WinInkPoint>(Math.Max(2, s.Points.Count));
                    foreach (var pt in s.Points)
                    {
                        double lx = Math.Max(0.0, pt.X - offsetX);
                        double ly = Math.Max(0.0, pt.Y - offsetY);
                        if (double.IsNaN(lx) || double.IsNaN(ly) || double.IsInfinity(lx) || double.IsInfinity(ly)) continue;
                        winPoints.Add(new WinInkPoint(new Point(lx, ly), Math.Clamp(pt.Pressure, 0.05f, 1.0f)));
                    }
                    if (winPoints.Count < 2) continue;

                    var ws = builder.CreateStrokeFromInkPoints(winPoints, System.Numerics.Matrix3x2.Identity);
                    winStrokes.Add(ws);
                    strokeByWinId[ws.Id] = s;
                }

                if (winStrokes.Count == 0)
                {
                    return new List<AnalyzedInkLine>();
                }

                analyzer.AddDataForStrokes(winStrokes);
                // Never pass CancellationToken into WinRT AsTask() — WinRT IAsyncInfo.Cancel() can deadlock cross-thread
                var analysisResult = await analyzer.AnalyzeAsync().AsTask().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (analysisResult.Status != InkAnalysisStatus.Updated)
                {
                    return new List<AnalyzedInkLine>();
                }

                // Collect ONLY InkWord nodes (strictly ignoring InkDrawing: circles, arrows, underlines, sketches!)
                var wordNodes = analyzer.AnalysisRoot.FindNodes(InkAnalysisNodeKind.InkWord);
                if (wordNodes == null || wordNodes.Count == 0)
                {
                    return new List<AnalyzedInkLine>();
                }

                // Group InkWords by their parent InkAnalysisLine (preserving line angle & cross-word order)
                var wordsByLineId = new Dictionary<uint, (InkAnalysisLine? LineNode, List<AnalyzedInkWord> Words)>();
                uint orphanLineKey = uint.MaxValue;

                foreach (var node in wordNodes)
                {
                    if (node is not InkAnalysisInkWord wordNode) continue;

                    var mappedStrokes = new List<InkStroke>();
                    var seenCoreIds = new HashSet<string>(StringComparer.Ordinal);
                    foreach (uint sid in wordNode.GetStrokeIds())
                    {
                        if (strokeByWinId.TryGetValue(sid, out var coreStroke) && seenCoreIds.Add(coreStroke.Id))
                        {
                            mappedStrokes.Add(coreStroke);
                        }
                    }
                    if (mappedStrokes.Count == 0) continue;

                    var wr = wordNode.BoundingRect;
                    var worldBounds = new WorldRect(
                        wr.X + offsetX,
                        wr.Y + offsetY,
                        wr.X + wr.Width + offsetX,
                        wr.Y + wr.Height + offsetY);

                    string recognizedText = wordNode.RecognizedText?.Trim() ?? string.Empty;
                    var analyzedWord = new AnalyzedInkWord(recognizedText, mappedStrokes, worldBounds);

                    if (wordNode.Parent is InkAnalysisLine parentLine)
                    {
                        if (!wordsByLineId.TryGetValue(parentLine.Id, out var bucket))
                        {
                            bucket = (parentLine, new List<AnalyzedInkWord>());
                            wordsByLineId[parentLine.Id] = bucket;
                        }
                        bucket.Words.Add(analyzedWord);
                    }
                    else
                    {
                        wordsByLineId[orphanLineKey--] = (null, [analyzedWord]);
                    }
                }

                var resultLines = new List<AnalyzedInkLine>(wordsByLineId.Count);
                foreach (var (_, (lineNode, words)) in wordsByLineId)
                {
                    if (words.Count == 0) continue;
                    words.Sort((a, b) => a.BoundsWorld.Left.CompareTo(b.BoundsWorld.Left));

                    double lineAngle = 0.0;
                    WorldRect lineBounds;
                    if (lineNode != null)
                    {
                        var lr = lineNode.BoundingRect;
                        lineBounds = new WorldRect(
                            lr.X + offsetX,
                            lr.Y + offsetY,
                            lr.X + lr.Width + offsetX,
                            lr.Y + lr.Height + offsetY);

                        var rotPts = lineNode.RotatedBoundingRect;
                        if (rotPts != null && rotPts.Count >= 2)
                        {
                            double dx = rotPts[1].X - rotPts[0].X;
                            double dy = rotPts[1].Y - rotPts[0].Y;
                            if (Math.Sqrt((dx * dx) + (dy * dy)) > 4.0)
                            {
                                double ang = Math.Atan2(dy, dx);
                                if (Math.Abs(ang) <= 0.45)
                                {
                                    lineAngle = ang;
                                }
                            }
                        }
                    }
                    else
                    {
                        lineBounds = new WorldRect(
                            words.Min(w => w.BoundsWorld.Left),
                            words.Min(w => w.BoundsWorld.Top),
                            words.Max(w => w.BoundsWorld.Right),
                            words.Max(w => w.BoundsWorld.Bottom));
                    }

                    resultLines.Add(new AnalyzedInkLine(words, lineAngle, lineBounds));
                }

                resultLines.Sort((a, b) => a.BoundsWorld.Top.CompareTo(b.BoundsWorld.Top));
                return resultLines;
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                return new List<AnalyzedInkLine>();
            }
            finally
            {
                _recognizerGate.Release();
            }
        }).ConfigureAwait(false);
    }

    private async Task<List<RecognizedHandwritingWord>> RecognizeClusterWithStrokeMappingAsync(
        List<InkStroke> cluster,
        CancellationToken ct)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        foreach (var s in cluster)
        {
            var b = s.Bounds;
            if (b.Left < minX) minX = b.Left;
            if (b.Top < minY) minY = b.Top;
        }

        const double pad = 20.0;
        double offsetX = minX - pad;
        double offsetY = minY - pad;

        return await Task.Run(async () =>
        {
            await _recognizerGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                InkRecognizerContainer recognizerContainer;
                try
                {
                    recognizerContainer = new InkRecognizerContainer();
                    var recognizers = recognizerContainer.GetRecognizers();
                    if (recognizers == null || recognizers.Count == 0)
                    {
                        _recognizerUnavailable = true;
                        return new List<RecognizedHandwritingWord>();
                    }
                }
                catch
                {
                    _recognizerUnavailable = true;
                    return new List<RecognizedHandwritingWord>();
                }

                var strokeContainer = new InkStrokeContainer();
                var builder = new InkStrokeBuilder();
                var strokeByWinId = new Dictionary<uint, InkStroke>();

                foreach (var s in cluster)
                {
                    var winPoints = new List<WinInkPoint>(Math.Max(2, s.Points.Count));
                    foreach (var pt in s.Points)
                    {
                        double lx = Math.Max(0.0, pt.X - offsetX);
                        double ly = Math.Max(0.0, pt.Y - offsetY);
                        if (double.IsNaN(lx) || double.IsNaN(ly) || double.IsInfinity(lx) || double.IsInfinity(ly)) continue;
                        winPoints.Add(new WinInkPoint(new Point(lx, ly), Math.Clamp(pt.Pressure, 0.05f, 1.0f)));
                    }
                    if (winPoints.Count == 0) continue;
                    if (winPoints.Count == 1)
                    {
                        var p0 = winPoints[0].Position;
                        winPoints.Add(new WinInkPoint(new Point(p0.X + 0.5, p0.Y + 0.5), winPoints[0].Pressure));
                    }

                    var winStroke = builder.CreateStrokeFromInkPoints(winPoints, System.Numerics.Matrix3x2.Identity);
                    strokeContainer.AddStroke(winStroke);
                    strokeByWinId[winStroke.Id] = s;
                }

                if (strokeContainer.GetStrokes().Count == 0)
                {
                    return new List<RecognizedHandwritingWord>();
                }

                // Never pass CancellationToken into WinRT AsTask() — WinRT IAsyncInfo.Cancel() can deadlock cross-thread
                var results = await recognizerContainer
                    .RecognizeAsync(strokeContainer, InkRecognitionTarget.All)
                    .AsTask()
                    .ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                var words = new List<RecognizedHandwritingWord>(results.Count);
                foreach (var r in results)
                {
                    var candidates = r.GetTextCandidates();
                    string? topText = candidates?.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c));
                    if (string.IsNullOrWhiteSpace(topText)) continue;

                    var mapped = new List<InkStroke>();
                    var seenIds = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var ws in r.GetStrokes())
                    {
                        if (strokeByWinId.TryGetValue(ws.Id, out var orig) && seenIds.Add(orig.Id))
                        {
                            mapped.Add(orig);
                        }
                    }
                    if (mapped.Count == 0) continue;

                    var rect = r.BoundingRect;
                    var worldRect = new WorldRect(
                        Math.Max(0, rect.X + offsetX),
                        Math.Max(0, rect.Y + offsetY),
                        rect.X + rect.Width + offsetX,
                        rect.Y + rect.Height + offsetY);
                    words.Add(new RecognizedHandwritingWord(topText.Trim(), worldRect, mapped));
                }

                return words;
            }
            catch (OperationCanceledException) { throw; }
            catch { return new List<RecognizedHandwritingWord>(); }
            finally { _recognizerGate.Release(); }
        }, ct).ConfigureAwait(false);
    }

    private async Task<(List<RecognizedInkWord> Words, bool Succeeded)> RecognizeClusterAsync(
        List<InkStroke> cluster)
    {
        double minX = double.PositiveInfinity;
        double minY = double.PositiveInfinity;
        foreach (var s in cluster)
        {
            var b = s.Bounds;
            if (b.Left < minX) minX = b.Left;
            if (b.Top < minY) minY = b.Top;
        }

        const double pad = 20.0;
        double offsetX = minX - pad;
        double offsetY = minY - pad;

        // Always offload WinRT recognizer setup + stroke building onto a background ThreadPool thread
        return await Task.Run(async () =>
        {
            await _recognizerGate.WaitAsync().ConfigureAwait(false);
            try
            {
                InkRecognizerContainer recognizerContainer;
                try
                {
                    // Reuse a single WinRT InkRecognizerContainer instead of leaking a fresh native COM engine per cluster
                    if (_sharedRecognizerContainer == null)
                    {
                        var created = new InkRecognizerContainer();
                        var recognizers = created.GetRecognizers();
                        if (recognizers == null || recognizers.Count == 0)
                        {
                            _recognizerUnavailable = true;
                            return (new List<RecognizedInkWord>(), false);
                        }
                        _sharedRecognizerContainer = created;
                        _cachedRecognizerSummary ??= $"Active recognizer: {recognizers[0].Name}";
                    }
                    recognizerContainer = _sharedRecognizerContainer;
                }
                catch (Exception ex)
                {
                    _recognizerUnavailable = true;
                    _cachedRecognizerSummary ??= $"Windows Ink recognizer unavailable ({ex.Message})";
                    return (new List<RecognizedInkWord>(), false);
                }

                var strokeContainer = new InkStrokeContainer();
                var builder = new InkStrokeBuilder();

                foreach (var s in cluster)
                {
                    int ptCount = s.Points.Count;
                    // Downsample very long freehand strokes (> 180 pts) so Windows Ink native recognizer never OOMs/crashes
                    int step = ptCount > 180 ? Math.Max(1, ptCount / 120) : 1;
                    var winPoints = new List<WinInkPoint>(Math.Min(ptCount, 140));
                    for (int pi = 0; pi < ptCount; pi += step)
                    {
                        var pt = s.Points[pi];
                        double lx = Math.Max(0.0, pt.X - offsetX);
                        double ly = Math.Max(0.0, pt.Y - offsetY);
                        if (double.IsNaN(lx) || double.IsNaN(ly) || double.IsInfinity(lx) || double.IsInfinity(ly))
                        {
                            continue;
                        }
                        winPoints.Add(new WinInkPoint(new Point(lx, ly), Math.Clamp(pt.Pressure, 0.05f, 1.0f)));
                    }
                    if (step > 1 && ptCount > 1)
                    {
                        var lastPt = s.Points[ptCount - 1];
                        double lx = Math.Max(0.0, lastPt.X - offsetX);
                        double ly = Math.Max(0.0, lastPt.Y - offsetY);
                        if (!double.IsNaN(lx) && !double.IsNaN(ly) && !double.IsInfinity(lx) && !double.IsInfinity(ly))
                        {
                            winPoints.Add(new WinInkPoint(new Point(lx, ly), Math.Clamp(lastPt.Pressure, 0.05f, 1.0f)));
                        }
                    }

                    if (winPoints.Count == 0) continue;

                    // InkStrokeBuilder handles single-dot strokes (like i-dots or periods) cleanly if slightly extended
                    if (winPoints.Count == 1)
                    {
                        var p0 = winPoints[0].Position;
                        winPoints.Add(new WinInkPoint(new Point(p0.X + 0.5, p0.Y + 0.5), winPoints[0].Pressure));
                    }

                    var winStroke = builder.CreateStrokeFromInkPoints(winPoints, System.Numerics.Matrix3x2.Identity);
                    strokeContainer.AddStroke(winStroke);
                }

                if (strokeContainer.GetStrokes().Count == 0)
                {
                    return (new List<RecognizedInkWord>(), true);
                }

                // CRITICAL: Never pass CancellationToken into WinRT RecognizeAsync().AsTask() or call
                // asyncOp.Cancel() — invoking WinRT IAsyncInfo.Cancel() synchronously from cts.Cancel()
                // on the WPF UI thread causes a permanent cross-thread COM deadlock (AppHangB1)!
                var results = await recognizerContainer
                    .RecognizeAsync(strokeContainer, InkRecognitionTarget.All)
                    .AsTask()
                    .ConfigureAwait(false);

                var words = new List<RecognizedInkWord>(results.Count);
                foreach (var r in results)
                {
                    var rawCandidates = r.GetTextCandidates();
                    if (rawCandidates == null || rawCandidates.Count == 0) continue;

                    var topCandidates = rawCandidates
                        .Where(c => !string.IsNullOrWhiteSpace(c))
                        .Take(10)
                        .ToList();
                    if (topCandidates.Count == 0) continue;

                    var rect = r.BoundingRect;
                    var worldRect = new WorldRect(
                        Math.Max(0, rect.X + offsetX - 4.0),
                        Math.Max(0, rect.Y + offsetY - 4.0),
                        rect.X + rect.Width + offsetX + 4.0,
                        rect.Y + rect.Height + offsetY + 4.0);

                    words.Add(new RecognizedInkWord(topCandidates, worldRect));
                }

                return (words, true);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return (new List<RecognizedInkWord>(), false);
            }
            finally
            {
                _recognizerGate.Release();
            }
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Groups strokes into 2D spatial clusters using proximity union-find, while STRICTLY preserving
    /// original chronological drawing order inside every cluster. Preserving temporal stroke order is
    /// essential for Windows Ink recognition accuracy (sorting strokes by Bounds.Top scrambles ascenders
    /// like 'h'/'l' ahead of 'a'/'o').
    /// </summary>
    internal static List<List<InkStroke>> BuildSpatialClusters(List<InkStroke> penStrokes, CancellationToken ct = default)
    {
        int n = penStrokes.Count;
        if (n == 0) return [];

        var bounds = new WorldRect[n];
        for (int i = 0; i < n; i++)
        {
            bounds[i] = penStrokes[i].Bounds;
        }

        // Disjoint-set union over 2D proximity using a 2D spatial hash grid (O(N) even on 100-page PDFs
        // where all pages share the same X column and an X-only sweep would degrade to O(N^2)!).
        const double padX = 160.0;
        const double padY = 120.0;
        const double invCellX = 1.0 / padX;
        const double invCellY = 1.0 / padY;

        int[] parent = new int[n];
        for (int i = 0; i < n; i++) parent[i] = i;

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        void Union(int a, int b)
        {
            int ra = Find(a);
            int rb = Find(b);
            if (ra != rb) parent[rb] = ra;
        }

        static long PackCell(int cx, int cy) => ((long)cx << 32) | (uint)cy;

        var grid = new Dictionary<long, List<int>>(n);
        for (int i = 0; i < n; i++)
        {
            if ((i & 511) == 0) ct.ThrowIfCancellationRequested();
            var b = bounds[i];
            int cx = (int)Math.Floor(b.CenterX * invCellX);
            int cy = (int)Math.Floor(b.CenterY * invCellY);
            long key = PackCell(cx, cy);
            if (!grid.TryGetValue(key, out var bucket))
            {
                bucket = [];
                grid[key] = bucket;
            }
            bucket.Add(i);
        }

        foreach (var (cellKey, bucket) in grid)
        {
            ct.ThrowIfCancellationRequested();
            int cx = (int)(cellKey >> 32);
            int cy = (int)cellKey;

            // Every stroke in the same cell is within padX x padY of all other strokes in that cell -> union in O(k)
            int first = bucket[0];
            for (int k = 1; k < bucket.Count; k++)
            {
                Union(first, bucket[k]);
            }

            // Check only the 4 forward neighbor cells to avoid duplicate work across cell pairs
            ReadOnlySpan<(int Dx, int Dy)> neighbors = [(1, 0), (-1, 1), (0, 1), (1, 1)];
            foreach (var (dx, dy) in neighbors)
            {
                if (!grid.TryGetValue(PackCell(cx + dx, cy + dy), out var other) || other.Count == 0)
                {
                    continue;
                }

                // If both buckets are already in the same component, skip pairwise box checks
                if (Find(first) == Find(other[0])) continue;

                bool linked = false;
                for (int a = 0; a < bucket.Count && !linked; a++)
                {
                    var bi = bounds[bucket[a]];
                    for (int bIdx = 0; bIdx < other.Count; bIdx++)
                    {
                        var bj = bounds[other[bIdx]];
                        if (bi.Left - padX <= bj.Right && bi.Right + padX >= bj.Left &&
                            bi.Top - padY <= bj.Bottom && bi.Bottom + padY >= bj.Top)
                        {
                            Union(first, other[0]);
                            linked = true;
                            break;
                        }
                    }
                }
            }
        }

        // Collect connected components preserving exact original chronological stroke indices (0..n-1)
        var componentMap = new Dictionary<int, List<InkStroke>>();
        for (int i = 0; i < n; i++)
        {
            int root = Find(i);
            if (!componentMap.TryGetValue(root, out var list))
            {
                list = [];
                componentMap[root] = list;
            }
            list.Add(penStrokes[i]); // Added in ascending chronological index i!
        }

        // Split oversized clusters (> MaxClusterStrokes) at natural chronological gaps so we never split mid-word
        const int maxClusterStrokes = 220;
        var finalClusters = new List<List<InkStroke>>(componentMap.Count);
        foreach (var comp in componentMap.Values)
        {
            if (comp.Count <= maxClusterStrokes)
            {
                finalClusters.Add(comp);
                continue;
            }

            int start = 0;
            while (start < comp.Count)
            {
                int remaining = comp.Count - start;
                if (remaining <= maxClusterStrokes)
                {
                    finalClusters.Add(comp.GetRange(start, remaining));
                    break;
                }

                // Look backwards within the last 40 strokes of the window for the largest spatial jump
                int idealEnd = start + maxClusterStrokes;
                int searchFrom = Math.Max(start + 40, idealEnd - 40);
                int bestSplit = idealEnd;
                double bestJump = -1.0;

                for (int k = searchFrom; k < idealEnd; k++)
                {
                    var prev = comp[k - 1].Bounds;
                    var next = comp[k].Bounds;
                    double dx = Math.Max(0.0, Math.Max(next.Left - prev.Right, prev.Left - next.Right));
                    double dy = Math.Max(0.0, Math.Max(next.Top - prev.Bottom, prev.Top - next.Bottom));
                    double jump = dx + dy * 1.5;
                    if (jump > bestJump)
                    {
                        bestJump = jump;
                        bestSplit = k;
                    }
                }

                finalClusters.Add(comp.GetRange(start, bestSplit - start));
                start = bestSplit;
            }
        }

        return finalClusters;
    }

    internal static void MatchWords(
        List<RecognizedInkWord> words,
        string pageId,
        string query,
        List<PdfSearchMatch> output)
    {
        var queryTokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (queryTokens.Length == 0) return;

        if (queryTokens.Length == 1)
        {
            string token = queryTokens[0];
            for (int i = 0; i < words.Count; i++)
            {
                var w = words[i];
                bool matched = false;
                for (int c = 0; c < w.Candidates.Count; c++)
                {
                    if (w.Candidates[c].Contains(token, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = true;
                        break;
                    }
                }

                if (matched)
                {
                    output.Add(new PdfSearchMatch(
                        $"ink:{pageId}:{i}",
                        0,
                        i,
                        token.Length,
                        [w.BoundsWorld],
                        w.BoundsWorld));
                }
            }
            return;
        }

        // Multi-word phrase search:
        // 1) Sliding-window token match checking ALL candidates of each consecutive recognized word
        var matchedSpans = new HashSet<(int StartWord, int EndWord)>();
        int winLen = queryTokens.Length;
        for (int i = 0; i + winLen <= words.Count; i++)
        {
            bool allMatch = true;
            for (int k = 0; k < winLen; k++)
            {
                string qt = queryTokens[k];
                var candList = words[i + k].Candidates;
                bool tokenHit = false;
                for (int c = 0; c < candList.Count; c++)
                {
                    if (candList[c].Contains(qt, StringComparison.OrdinalIgnoreCase))
                    {
                        tokenHit = true;
                        break;
                    }
                }
                if (!tokenHit)
                {
                    allMatch = false;
                    break;
                }
            }

            if (allMatch)
            {
                matchedSpans.Add((i, i + winLen - 1));
                var hitRects = new List<WorldRect>(winLen);
                for (int k = 0; k < winLen; k++)
                {
                    hitRects.Add(words[i + k].BoundsWorld);
                }

                double minL = hitRects.Min(r => r.Left);
                double minT = hitRects.Min(r => r.Top);
                double maxR = hitRects.Max(r => r.Right);
                double maxB = hitRects.Max(r => r.Bottom);
                output.Add(new PdfSearchMatch(
                    $"ink:{pageId}:phrase:{i}",
                    0,
                    i,
                    query.Length,
                    hitRects,
                    new WorldRect(minL, minT, maxR, maxB)));
            }
        }

        // 2) Fallback: joined top candidates (handles recognizer merging two words into one token or splitting differently)
        var sb = new System.Text.StringBuilder();
        var wordSpans = new List<(int Start, int End, int WordIndex, RecognizedInkWord Word)>(words.Count);
        for (int i = 0; i < words.Count; i++)
        {
            if (i > 0) sb.Append(' ');
            int start = sb.Length;
            sb.Append(words[i].Candidates[0]);
            wordSpans.Add((start, sb.Length, i, words[i]));
        }

        string joined = sb.ToString();
        int pos = 0;
        while (pos < joined.Length)
        {
            int idx = joined.IndexOf(query, pos, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) break;

            int endIdx = idx + query.Length;
            var hitRects = new List<WorldRect>();
            int firstWord = int.MaxValue;
            int lastWord = -1;
            foreach (var span in wordSpans)
            {
                if (span.End > idx && span.Start < endIdx)
                {
                    hitRects.Add(span.Word.BoundsWorld);
                    if (span.WordIndex < firstWord) firstWord = span.WordIndex;
                    if (span.WordIndex > lastWord) lastWord = span.WordIndex;
                }
            }

            if (hitRects.Count > 0 && !matchedSpans.Contains((firstWord, lastWord)))
            {
                double minL = hitRects.Min(r => r.Left);
                double minT = hitRects.Min(r => r.Top);
                double maxR = hitRects.Max(r => r.Right);
                double maxB = hitRects.Max(r => r.Bottom);
                output.Add(new PdfSearchMatch(
                    $"ink:{pageId}:joined:{idx}",
                    0,
                    idx,
                    query.Length,
                    hitRects,
                    new WorldRect(minL, minT, maxR, maxB)));
            }

            pos = idx + Math.Max(1, query.Length);
        }
    }

    private static ulong ComputeStrokeFingerprint(List<InkStroke> penStrokes)
    {
        unchecked
        {
            ulong hash = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;

            foreach (var s in penStrokes)
            {
                hash ^= (ulong)s.Id.GetHashCode(StringComparison.Ordinal);
                hash *= prime;
                hash ^= (ulong)s.Points.Count;
                hash *= prime;
                if (s.Points.Count > 0)
                {
                    var p0 = s.Points[0];
                    var pLast = s.Points[^1];
                    hash ^= (ulong)BitConverter.DoubleToInt64Bits(Math.Round(p0.X, 1));
                    hash *= prime;
                    hash ^= (ulong)BitConverter.DoubleToInt64Bits(Math.Round(p0.Y, 1));
                    hash *= prime;
                    hash ^= (ulong)BitConverter.DoubleToInt64Bits(Math.Round(pLast.X, 1));
                    hash *= prime;
                    hash ^= (ulong)BitConverter.DoubleToInt64Bits(Math.Round(pLast.Y, 1));
                    hash *= prime;
                }
            }

            return hash;
        }
    }
}
