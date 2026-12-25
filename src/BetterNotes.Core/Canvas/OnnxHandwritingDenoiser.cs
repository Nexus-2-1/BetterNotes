using System.Text.Json;
using BetterNotes.Core.Models;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace BetterNotes.Core.Canvas;

/// <summary>
/// A single recognized word returned by Windows <c>InkAnalyzer</c> (<c>InkAnalysisNodeKind.InkWord</c>),
/// strictly excluding non-text <c>InkDrawing</c> strokes (circles, arrows, underlines, sketches).
/// </summary>
public sealed record AnalyzedInkWord(
    string RecognizedText,
    IReadOnlyList<InkStroke> Strokes,
    WorldRect BoundsWorld);

/// <summary>
/// A parent text line returned by Windows <c>InkAnalyzer</c> (<c>InkAnalysisNodeKind.Line</c>),
/// carrying ordered child words and the rotated line baseline angle.
/// </summary>
public sealed record AnalyzedInkLine(
    IReadOnlyList<AnalyzedInkWord> Words,
    double LineAngleRadians,
    WorldRect BoundsWorld);

/// <summary>
/// BetterNotes v5 Text-Conditioned 4-Step Rectified Flow Handwriting Beautifier (ONNX)
/// with automatic backwards-compatible support for legacy v4 single-shot models.
///
/// v5 ONNX Contract:
/// - Inputs:
///     strokes:   float32 [1, 8, 384]  (x_n, y_n, tx, ty, is_start, is_end, valid_mask, flow_t)
///     text_ids:  int64   [1, 32]      (character IDs from vocab.json; 0=&lt;PAD&gt;, 1=&lt;UNK&gt;)
///     text_mask: float32 [1, 32]      (1.0 valid char, 0.0 padding; all 0.0 when unrecognized)
/// - Output:
///     velocity:  float32 [1, 2, 384]  (Rectified Flow velocity v(P_t, t, text))
///
/// Runs 4 Euler steps (t = 0.00, 0.25, 0.50, 0.75, dt = 0.25) ONCE per word, applies deterministic
/// line-level baseline/x-height alignment, and caches all 5 states P_0..P_1.0 for zero-latency
/// 60 FPS live slider scrubbing.
/// </summary>
public static class OnnxHandwritingDenoiser
{
    public const int DefaultSeqLen = 384;
    public const int DefaultTextLen = 32;
    public const int PadTokenId = 0;
    public const int UnkTokenId = 1;
    private const string DefaultModelFileName = "handwriting_denoiser.onnx";
    private const string DefaultVocabFileName = "vocab.json";

    private const string BuiltinVocabChars =
        "abcdefghijklmnopqrstuvwxyz" +
        "ABCDEFGHIJKLMNOPQRSTUVWXYZ" +
        "0123456789" +
        "äöüÄÖÜß" +
        " +-=×÷*/()[]{}.,:;!?'\"_<>^%√∑∫π≈≠≤≥±°|";

    private static readonly Dictionary<char, long> BuiltinCharToId = BuildBuiltinVocab();

    private static readonly object SessionGate = new();
    private static InferenceSession? _session;
    private static int _modelSeqLen = DefaultSeqLen;
    private static int _modelTextLen = DefaultTextLen;
    private static bool _isV5RectifiedFlow;
    private static Dictionary<char, long> _charToId = new(BuiltinCharToId);
    private static string? _loadedPath;
    private static string? _lastError;
    private static bool _autoLoadAttempted;

    /// <summary>
    /// Cached 5-state Rectified Flow trajectory for one or more words so UI slider scrubbing
    /// (0% -> 100%) runs via instant piecewise-linear interpolation without re-invoking ONNX.
    /// </summary>
    public sealed class BeautifyFlowSession
    {
        internal sealed record CachedStrokeTrajectory(
            InkStroke Stroke,
            List<InkPoint> OriginalPoints,
            List<InkPoint>[] States5); // States5[0]=P_0.00, [1]=P_0.25, [2]=P_0.50, [3]=P_0.75, [4]=P_1.00

        private readonly List<CachedStrokeTrajectory> _trajectories;

        internal BeautifyFlowSession(List<CachedStrokeTrajectory> trajectories)
        {
            _trajectories = trajectories;
        }

        public bool HasChanges => _trajectories.Count > 0;
        public int StrokeCount => _trajectories.Count;

        /// <summary>
        /// Evaluates the cached 5-state trajectory at any strength alpha in [0, 1] via piecewise-linear
        /// interpolation between adjacent Euler checkpoints, followed by corner-preserving Catmull-Rom upsampling.
        /// </summary>
        public List<HandwritingBeautifier.BeautifiedStrokeChange> EvaluateAtStrength(double strength)
        {
            double alpha = Math.Clamp(strength, 0.0, 1.0);
            var changes = new List<HandwritingBeautifier.BeautifiedStrokeChange>(_trajectories.Count);
            if (alpha <= 0.005 || _trajectories.Count == 0)
            {
                return changes;
            }

            double scaled = alpha * 4.0;
            int idx0 = Math.Clamp((int)Math.Floor(scaled), 0, 3);
            int idx1 = idx0 + 1;
            double frac = Math.Clamp(scaled - idx0, 0.0, 1.0);

            foreach (var traj in _trajectories)
            {
                var s0 = traj.States5[idx0];
                var s1 = traj.States5[idx1];
                int n = Math.Min(s0.Count, s1.Count);
                if (n < 2) continue;

                var blended = new List<InkPoint>(n);
                for (int i = 0; i < n; i++)
                {
                    double x = s0[i].X + ((s1[i].X - s0[i].X) * frac);
                    double y = s0[i].Y + ((s1[i].Y - s0[i].Y) * frac);
                    blended.Add(new InkPoint(x, y, s0[i].Pressure));
                }

                ApplySeamlessLoopClosure(blended, alpha);
                var highRes = UpsampleCurvesPreservingCorners(blended);
                changes.Add(new HandwritingBeautifier.BeautifiedStrokeChange(
                    traj.Stroke,
                    new List<InkPoint>(traj.OriginalPoints),
                    highRes));
            }

            return changes;
        }
    }

    private static Dictionary<char, long> BuildBuiltinVocab()
    {
        var map = new Dictionary<char, long>();
        long nextId = 2; // 0 = <PAD>, 1 = <UNK>
        foreach (char ch in BuiltinVocabChars)
        {
            if (!map.ContainsKey(ch))
            {
                map[ch] = nextId++;
            }
        }
        return map;
    }

    public static string? CurrentModelPath
    {
        get { lock (SessionGate) return _loadedPath; }
    }

    public static bool IsV5RectifiedFlowModel
    {
        get
        {
            EnsureAutoLoaded();
            lock (SessionGate) return _session != null && _isV5RectifiedFlow;
        }
    }

    public static string StatusSummary
    {
        get
        {
            EnsureAutoLoaded();
            lock (SessionGate)
            {
                if (_session != null && !string.IsNullOrWhiteSpace(_loadedPath))
                {
                    string sizeText = "";
                    try
                    {
                        if (File.Exists(_loadedPath))
                        {
                            double mb = new FileInfo(_loadedPath).Length / (1024.0 * 1024.0);
                            sizeText = $" ({mb:0.00} MB)";
                        }
                    }
                    catch { }
                    string archLabel = _isV5RectifiedFlow ? "v5 4-Step Flow + Text" : "v4 1-Shot";
                    return $"Loaded [{archLabel}]: {Path.GetFileName(_loadedPath)}{sizeText}";
                }
                return string.IsNullOrWhiteSpace(_lastError)
                    ? "No model loaded — select a .onnx model file in Settings."
                    : $"Model not loaded: {_lastError}";
            }
        }
    }

    public static bool IsAvailable
    {
        get
        {
            EnsureAutoLoaded();
            lock (SessionGate) return _session != null;
        }
    }

    private static void EnsureAutoLoaded()
    {
        lock (SessionGate)
        {
            if (_session != null || _autoLoadAttempted) return;
            _autoLoadAttempted = true;
        }
        LoadModel(null);
    }

    /// <summary>
    /// Tokenizes recognized word text identically to Python's <c>encode_text_tokens</c> using the loaded <c>vocab.json</c>.
    /// Empty or whitespace text produces all-zero IDs and all-zero mask (safe geometric fallback).
    /// </summary>
    public static (long[] TextIds, float[] TextMask) TokenizeText(string? recognizedText, int maxTextLen = DefaultTextLen)
    {
        var ids = new long[maxTextLen];
        var mask = new float[maxTextLen];
        if (string.IsNullOrWhiteSpace(recognizedText))
        {
            return (ids, mask);
        }

        Dictionary<char, long> map;
        lock (SessionGate) map = _charToId;

        string clean = recognizedText.Trim();
        int len = Math.Min(clean.Length, maxTextLen);
        for (int i = 0; i < len; i++)
        {
            ids[i] = map.TryGetValue(clean[i], out long tid) ? tid : UnkTokenId;
            mask[i] = 1.0f;
        }
        return (ids, mask);
    }

    /// <summary>
    /// Loads (or hot-reloads) the ONNX model and accompanying <c>vocab.json</c> using <c>File.ReadAllBytes</c>
    /// so files on disk are never locked while training.
    /// </summary>
    public static bool LoadModel(string? explicitPath)
    {
        string? resolved = ResolveModelPath(explicitPath);
        if (string.IsNullOrWhiteSpace(resolved) || !File.Exists(resolved))
        {
            lock (SessionGate)
            {
                _session?.Dispose();
                _session = null;
                _loadedPath = null;
                _isV5RectifiedFlow = false;
                _lastError = string.IsNullOrWhiteSpace(explicitPath)
                    ? $"'{DefaultModelFileName}' not found"
                    : $"File not found: {explicitPath}";
                _autoLoadAttempted = true;
            }
            return false;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(resolved);
            var opts = new SessionOptions
            {
                IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
                InterOpNumThreads = 1,
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
            };
            var nextSession = new InferenceSession(bytes, opts);

            bool isV5 = nextSession.InputMetadata.ContainsKey("strokes") &&
                        nextSession.InputMetadata.ContainsKey("text_ids") &&
                        nextSession.InputMetadata.ContainsKey("text_mask");

            int detectedSeqLen = DefaultSeqLen;
            int detectedTextLen = DefaultTextLen;
            if (isV5)
            {
                if (nextSession.InputMetadata.TryGetValue("strokes", out var sMeta) &&
                    sMeta.Dimensions.Length >= 3 && sMeta.Dimensions[2] > 0)
                {
                    detectedSeqLen = sMeta.Dimensions[2];
                }
                if (nextSession.InputMetadata.TryGetValue("text_ids", out var tMeta) &&
                    tMeta.Dimensions.Length >= 2 && tMeta.Dimensions[1] > 0)
                {
                    detectedTextLen = tMeta.Dimensions[1];
                }
            }
            else if (nextSession.InputMetadata.TryGetValue("input", out var meta) &&
                     meta.Dimensions.Length >= 3 && meta.Dimensions[2] > 0)
            {
                detectedSeqLen = meta.Dimensions[2];
            }

            var vocabMap = TryLoadVocabNextToModel(resolved) ?? new Dictionary<char, long>(BuiltinCharToId);

            lock (SessionGate)
            {
                _session?.Dispose();
                _session = nextSession;
                _modelSeqLen = detectedSeqLen;
                _modelTextLen = detectedTextLen;
                _isV5RectifiedFlow = isV5;
                _charToId = vocabMap;
                _loadedPath = resolved;
                _lastError = null;
                _autoLoadAttempted = true;
            }
            return true;
        }
        catch (Exception ex)
        {
            lock (SessionGate)
            {
                _lastError = ex.Message;
                _autoLoadAttempted = true;
            }
            return false;
        }
    }

    private static Dictionary<char, long>? TryLoadVocabNextToModel(string modelPath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(modelPath);
            if (string.IsNullOrWhiteSpace(dir)) return null;
            string vocabPath = Path.Combine(dir, DefaultVocabFileName);
            if (!File.Exists(vocabPath)) return null;

            using var doc = JsonDocument.Parse(File.ReadAllText(vocabPath));
            if (!doc.RootElement.TryGetProperty("char_to_id", out var mapEl) || mapEl.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var loaded = new Dictionary<char, long>();
            foreach (var prop in mapEl.EnumerateObject())
            {
                if (prop.Name.Length == 1 && prop.Value.TryGetInt64(out long id))
                {
                    loaded[prop.Name[0]] = id;
                }
            }
            return loaded.Count >= 40 ? loaded : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveModelPath(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
        {
            return explicitPath;
        }

        var candidates = new List<string>
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BetterNotes", DefaultModelFileName),
            Path.Combine(AppContext.BaseDirectory, DefaultModelFileName)
        };

        string? dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 6 && !string.IsNullOrWhiteSpace(dir); depth++)
        {
            candidates.Add(Path.Combine(dir, "scripts", "models", DefaultModelFileName));
            candidates.Add(Path.Combine(dir, "src", "BetterNotes.Core", "Assets", "Models", DefaultModelFileName));
            dir = Directory.GetParent(dir)?.FullName;
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// Prepares a cached 5-state Rectified Flow session from structured <see cref="AnalyzedInkLine"/>s
    /// produced by Windows <c>InkAnalyzer</c>, including word-level text conditioning and deterministic
    /// cross-word line baseline / x-height alignment.
    /// </summary>
    public static BeautifyFlowSession PrepareFlowSession(
        IReadOnlyList<AnalyzedInkLine> lines,
        bool preserveUserSlant = false)
    {
        var allTrajectories = new List<BeautifyFlowSession.CachedStrokeTrajectory>();
        if (lines.Count == 0) return new BeautifyFlowSession(allTrajectories);

        EnsureAutoLoaded();
        InferenceSession? session;
        int seqLen, textLen;
        bool isV5;
        lock (SessionGate)
        {
            session = _session;
            seqLen = _modelSeqLen;
            textLen = _modelTextLen;
            isV5 = _isV5RectifiedFlow;
        }
        if (session == null) return new BeautifyFlowSession(allTrajectories);

        foreach (var line in lines)
        {
            if (line.Words.Count == 0) continue;

            // Optional personal slant estimation across the whole line (un-shear before ONNX, re-shear after)
            double userSlant = preserveUserSlant ? EstimateLineMedianSlant(line) : 0.0;

            var lineWordResults = new List<(AnalyzedInkWord Word, List<BeautifyFlowSession.CachedStrokeTrajectory> Trajs)>();
            foreach (var word in line.Words)
            {
                var eligible = word.Strokes
                    .Where(s => s.Tool == InkToolKind.Pen && !s.IsShape && s.Points.Count >= 2)
                    .ToList();
                if (eligible.Count == 0) continue;

                var wordTrajs = RunWordFlowInference(session, isV5, seqLen, textLen, eligible, word.RecognizedText, userSlant);
                if (wordTrajs.Count > 0)
                {
                    lineWordResults.Add((word, wordTrajs));
                }
            }

            if (lineWordResults.Count >= 2 || Math.Abs(line.LineAngleRadians) > 0.015)
            {
                ApplyDeterministicLineLayoutAlignment(line, lineWordResults);
            }

            foreach (var (_, trajs) in lineWordResults)
            {
                allTrajectories.AddRange(trajs);
            }
        }

        return new BeautifyFlowSession(allTrajectories);
    }

    /// <summary>
    /// Fallback overload when running without <c>InkAnalyzer</c> (e.g. unit tests or empty-text mode):
    /// clusters strokes into lines and runs the same 4-step Rectified Flow / v4 pipeline with empty text.
    /// </summary>
    public static BeautifyFlowSession PrepareFlowSession(
        IReadOnlyList<InkStroke> strokes,
        string? optionalRecognizedText = null,
        bool preserveUserSlant = false)
    {
        var eligible = strokes
            .Where(s => s.Tool == InkToolKind.Pen && !s.IsShape && s.Points.Count >= 2)
            .ToList();
        if (eligible.Count == 0) return new BeautifyFlowSession([]);

        var clusteredLines = ClusterStrokesIntoLines(eligible);
        var analyzedLines = new List<AnalyzedInkLine>(clusteredLines.Count);
        foreach (var lineStrokes in clusteredLines)
        {
            var b = ComputeBounds(lineStrokes);
            string txt = clusteredLines.Count == 1 ? (optionalRecognizedText ?? string.Empty) : string.Empty;
            var word = new AnalyzedInkWord(txt, lineStrokes, b);
            analyzedLines.Add(new AnalyzedInkLine([word], 0.0, b));
        }

        return PrepareFlowSession(analyzedLines, preserveUserSlant);
    }

    /// <summary>
    /// Convenience one-shot method (evaluates a prepared flow session at <paramref name="strength"/>).
    /// </summary>
    public static List<HandwritingBeautifier.BeautifiedStrokeChange> DenoiseStrokes(
        IReadOnlyList<InkStroke> strokes,
        double strength,
        IReadOnlyList<AnalyzedInkLine>? analyzedLines = null,
        bool preserveUserSlant = false)
    {
        double alpha = Math.Clamp(strength, 0.0, 1.0);
        if (alpha <= 0.005) return [];

        var flowSession = analyzedLines != null && analyzedLines.Count > 0
            ? PrepareFlowSession(analyzedLines, preserveUserSlant)
            : PrepareFlowSession(strokes, optionalRecognizedText: null, preserveUserSlant: preserveUserSlant);

        return flowSession.EvaluateAtStrength(alpha);
    }

    // -------------------------------------------------------------------------
    // Core Word-Level 4-Step Rectified Flow (v5) & Legacy 1-Shot (v4) Runner
    // -------------------------------------------------------------------------

    private static List<BeautifyFlowSession.CachedStrokeTrajectory> RunWordFlowInference(
        InferenceSession session,
        bool isV5,
        int seqLen,
        int textLen,
        List<InkStroke> wordStrokes,
        string? recognizedText,
        double userSlant)
    {
        var results = new List<BeautifyFlowSession.CachedStrokeTrajectory>(wordStrokes.Count);

        // Order strokes left-to-right within the word (matches training order!)
        var ordered = wordStrokes.OrderBy(s => s.Bounds.Left).ToList();
        double wordScaleEst = EstimateLineScale(ordered);
        double baseSpacing = Math.Clamp(wordScaleEst * 0.075, 1.5, 4.0);

        double totalArc = 0.0;
        int estPts = 0;
        foreach (var s in ordered)
        {
            double ln = ComputeArcLength(s.Points);
            totalArc += ln;
            estPts += Math.Max(2, (int)Math.Round(ln / baseSpacing) + 1);
        }

        double effSpacing = baseSpacing;
        if (estPts > seqLen && ordered.Count <= 36)
        {
            int budget = Math.Max(16, seqLen - (ordered.Count * 2));
            effSpacing = Math.Max(baseSpacing, totalArc / budget);
        }

        // Prepare uniformly resampled strokes (optionally un-shearing personal slant before ONNX)
        var wordBounds = ComputeBounds(ordered);
        double wordCy = wordBounds.CenterY;

        var prepared = new List<(InkStroke Stroke, List<InkPoint> ResampledOrig, List<InkPoint> ResampledWork)>(ordered.Count);
        foreach (var s in ordered)
        {
            var resOrig = ResampleUniform(s.Points, effSpacing);
            if (resOrig.Count > seqLen)
            {
                resOrig = ResampleExactCount(resOrig, seqLen);
            }
            if (resOrig.Count < 2) continue;

            List<InkPoint> resWork;
            if (Math.Abs(userSlant) > 0.015)
            {
                resWork = new List<InkPoint>(resOrig.Count);
                foreach (var pt in resOrig)
                {
                    // Un-shear x by +userSlant * (y - wordCy) so model sees upright ink
                    resWork.Add(new InkPoint(pt.X + (pt.Y - wordCy) * userSlant, pt.Y, pt.Pressure));
                }
            }
            else
            {
                resWork = resOrig;
            }
            prepared.Add((s, resOrig, resWork));
        }

        // Pack into chunks <= seqLen points
        int idx = 0;
        while (idx < prepared.Count)
        {
            var chunk = new List<(InkStroke Stroke, List<InkPoint> ResampledOrig, List<InkPoint> ResampledWork)>();
            int totalPts = 0;
            while (idx < prepared.Count)
            {
                int nextCount = prepared[idx].ResampledWork.Count;
                if (chunk.Count > 0 && totalPts + nextCount > seqLen) break;
                chunk.Add(prepared[idx]);
                totalPts += nextCount;
                idx++;
            }

            if (totalPts < 4) continue;

            // Only attach text conditioning when the whole word fits in a single chunk
            string? chunkText = (chunk.Count == prepared.Count) ? recognizedText : null;
            RunChunkTrajectory(session, isV5, seqLen, textLen, chunk, totalPts, chunkText, userSlant, wordCy, results);
        }

        return results;
    }

    private static void RunChunkTrajectory(
        InferenceSession session,
        bool isV5,
        int seqLen,
        int textLen,
        List<(InkStroke Stroke, List<InkPoint> ResampledOrig, List<InkPoint> ResampledWork)> chunk,
        int nValid,
        string? recognizedText,
        double userSlant,
        double wordCy,
        List<BeautifyFlowSession.CachedStrokeTrajectory> results)
    {
        if (nValid > seqLen) nValid = seqLen;

        var flatX = new double[nValid];
        var flatY = new double[nValid];
        var starts = new float[nValid];
        var ends = new float[nValid];
        var ranges = new List<(InkStroke Stroke, List<InkPoint> ResampledOrig, int Start, int Count)>(chunk.Count);

        int cursor = 0;
        double sumX = 0, sumY = 0;
        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;

        foreach (var (stroke, resOrig, resWork) in chunk)
        {
            int count = Math.Min(resWork.Count, nValid - cursor);
            if (count < 2) break;
            ranges.Add((stroke, resOrig, cursor, count));
            for (int i = 0; i < count; i++)
            {
                double x = resWork[i].X;
                double y = resWork[i].Y;
                flatX[cursor + i] = x;
                flatY[cursor + i] = y;
                starts[cursor + i] = (i == 0) ? 1.0f : 0.0f;
                ends[cursor + i] = (i == count - 1) ? 1.0f : 0.0f;
                sumX += x;
                sumY += y;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
            cursor += count;
        }

        if (cursor < 4) return;
        nValid = cursor;

        // Exact isotropic normalization matching Python encode_pair()
        double ox = sumX / nValid;
        double oy = sumY / nValid;
        double spanX = maxX - minX;
        double spanY = maxY - minY;
        double scale = Math.Max(Math.Max(spanY, spanX * 0.28), 24.0);
        double invScale = 1.0 / scale;

        var curNormX = new float[nValid];
        var curNormY = new float[nValid];
        for (int i = 0; i < nValid; i++)
        {
            curNormX[i] = (float)((flatX[i] - ox) * invScale);
            curNormY[i] = (float)((flatY[i] - oy) * invScale);
        }

        // 5 normalized coordinate snapshots: [0]=t0.00, [1]=t0.25, [2]=t0.50, [3]=t0.75, [4]=t1.00
        var normStatesX = new float[5][];
        var normStatesY = new float[5][];
        normStatesX[0] = (float[])curNormX.Clone();
        normStatesY[0] = (float[])curNormY.Clone();

        if (isV5)
        {
            var (textIds, textMask) = TokenizeText(recognizedText, textLen);
            var textIdsTensor = new DenseTensor<long>(textIds, new[] { 1, textLen });
            var textMaskTensor = new DenseTensor<float>(textMask, new[] { 1, textLen });
            var strokeBuf = new float[8 * seqLen];

            const float dt = 0.25f;
            for (int step = 0; step < 4; step++)
            {
                float tVal = step * dt;
                Array.Clear(strokeBuf, 0, strokeBuf.Length);

                for (int i = 0; i < nValid; i++)
                {
                    int i0 = starts[i] > 0.5f ? i : Math.Max(0, i - 1);
                    int i1 = ends[i] > 0.5f ? i : Math.Min(nValid - 1, i + 1);
                    float dx = curNormX[i1] - curNormX[i0];
                    float dy = curNormY[i1] - curNormY[i0];
                    float ln = MathF.Sqrt((dx * dx) + (dy * dy));
                    float tx = ln > 1e-5f ? dx / ln : 0f;
                    float ty = ln > 1e-5f ? dy / ln : 0f;

                    strokeBuf[(0 * seqLen) + i] = curNormX[i];
                    strokeBuf[(1 * seqLen) + i] = curNormY[i];
                    strokeBuf[(2 * seqLen) + i] = tx;
                    strokeBuf[(3 * seqLen) + i] = ty;
                    strokeBuf[(4 * seqLen) + i] = starts[i];
                    strokeBuf[(5 * seqLen) + i] = ends[i];
                    strokeBuf[(6 * seqLen) + i] = 1.0f;
                    strokeBuf[(7 * seqLen) + i] = tVal;
                }

                var strokeTensor = new DenseTensor<float>(strokeBuf, new[] { 1, 8, seqLen });
                var inputs = new List<NamedOnnxValue>(3)
                {
                    NamedOnnxValue.CreateFromTensor("strokes", strokeTensor),
                    NamedOnnxValue.CreateFromTensor("text_ids", textIdsTensor),
                    NamedOnnxValue.CreateFromTensor("text_mask", textMaskTensor)
                };

                using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs = session.Run(inputs);
                var velArr = outputs[0].AsTensor<float>().ToArray();
                if (velArr.Length < 2 * seqLen) break;

                for (int i = 0; i < nValid; i++)
                {
                    float vx = velArr[(0 * seqLen) + i];
                    float vy = velArr[(1 * seqLen) + i];
                    if (float.IsNaN(vx) || float.IsInfinity(vx)) vx = 0f;
                    if (float.IsNaN(vy) || float.IsInfinity(vy)) vy = 0f;
                    curNormX[i] += dt * Math.Clamp(vx, -1.2f, 1.2f);
                    curNormY[i] += dt * Math.Clamp(vy, -1.2f, 1.2f);
                }

                normStatesX[step + 1] = (float[])curNormX.Clone();
                normStatesY[step + 1] = (float[])curNormY.Clone();
            }
        }
        else
        {
            // Backwards-compatible legacy v4 single-shot displacement
            var inputData = new float[7 * seqLen];
            for (int i = 0; i < nValid; i++)
            {
                int i0 = starts[i] > 0.5f ? i : Math.Max(0, i - 1);
                int i1 = ends[i] > 0.5f ? i : Math.Min(nValid - 1, i + 1);
                float dx = curNormX[i1] - curNormX[i0];
                float dy = curNormY[i1] - curNormY[i0];
                float ln = MathF.Sqrt((dx * dx) + (dy * dy));
                float tx = ln > 1e-5f ? dx / ln : 0f;
                float ty = ln > 1e-5f ? dy / ln : 0f;

                inputData[(0 * seqLen) + i] = curNormX[i];
                inputData[(1 * seqLen) + i] = curNormY[i];
                inputData[(2 * seqLen) + i] = tx;
                inputData[(3 * seqLen) + i] = ty;
                inputData[(4 * seqLen) + i] = starts[i];
                inputData[(5 * seqLen) + i] = ends[i];
                inputData[(6 * seqLen) + i] = 1.0f;
            }

            var inputTensor = new DenseTensor<float>(inputData, new[] { 1, 7, seqLen });
            var inputs = new List<NamedOnnxValue>(1) { NamedOnnxValue.CreateFromTensor("input", inputTensor) };
            using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs = session.Run(inputs);
            var deltaArr = outputs[0].AsTensor<float>().ToArray();
            if (deltaArr.Length < 2 * seqLen) return;

            for (int st = 1; st <= 4; st++)
            {
                float frac = st * 0.25f;
                var sx = new float[nValid];
                var sy = new float[nValid];
                for (int i = 0; i < nValid; i++)
                {
                    float ddx = Math.Clamp(deltaArr[(0 * seqLen) + i], -0.65f, 0.65f);
                    float ddy = Math.Clamp(deltaArr[(1 * seqLen) + i], -0.65f, 0.65f);
                    sx[i] = curNormX[i] + (frac * ddx);
                    sy[i] = curNormY[i] + (frac * ddy);
                }
                normStatesX[st] = sx;
                normStatesY[st] = sy;
            }
        }

        // Denormalize all 5 states back into world coordinates (re-applying optional userSlant)
        foreach (var (stroke, resOrig, start, count) in ranges)
        {
            var states5 = new List<InkPoint>[5];
            states5[0] = resOrig; // Exact P_0 = raw resampled points!

            for (int st = 1; st <= 4; st++)
            {
                var sx = normStatesX[st] ?? normStatesX[0];
                var sy = normStatesY[st] ?? normStatesY[0];
                var pts = new List<InkPoint>(count);
                double maxDisp = scale * 0.85;

                for (int i = 0; i < count; i++)
                {
                    int k = start + i;
                    double wx = ox + (sx[k] * scale);
                    double wy = oy + (sy[k] * scale);
                    if (Math.Abs(userSlant) > 0.015)
                    {
                        wx -= (wy - wordCy) * userSlant;
                    }

                    var orig = resOrig[i];
                    double ddx = Math.Clamp(wx - orig.X, -maxDisp, maxDisp);
                    double ddy = Math.Clamp(wy - orig.Y, -maxDisp, maxDisp);
                    pts.Add(new InkPoint(orig.X + ddx, orig.Y + ddy, orig.Pressure));
                }
                states5[st] = pts;
            }

            results.Add(new BeautifyFlowSession.CachedStrokeTrajectory(
                stroke,
                new List<InkPoint>(stroke.Points),
                states5));
        }
    }

    // -------------------------------------------------------------------------
    // Deterministic Line-Level Layout Alignment (Baseline, x-Height, Line Angle)
    // -------------------------------------------------------------------------

    private static (double TopFrac, double BotFrac) ComputeTypographicBandFractions(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return (-0.64, 0.0);
        }

        bool hasAscender = false;
        bool hasDescender = false;
        foreach (char ch in text)
        {
            if (char.IsUpper(ch) || char.IsDigit(ch) || "bdfhkltÄÖÜß!?()[]/\\".Contains(ch))
            {
                hasAscender = true;
            }
            if ("gjpqy".Contains(ch))
            {
                hasDescender = true;
            }
        }

        double topFrac = hasAscender ? -0.82 : -0.46;
        double botFrac = hasDescender ? 0.28 : 0.0;
        return (topFrac, botFrac);
    }

    /// <summary>
    /// Computes shared line baseline Y, x-height, and rotation leveling across all words on a parent
    /// <see cref="AnalyzedInkLine"/> using typographic ascender/descender metrics from <c>RecognizedText</c>,
    /// and blends it progressively into the cached states P_0.25 .. P_1.00.
    /// Strictly detects and preserves compact superscripts/exponents (e.g. x², e⁻ˣ, 10³) and
    /// subscripts (e.g. H₂O, x₁, v₀) so they are never flattened onto the main baseline or upscaled.
    /// </summary>
    internal static void ApplyDeterministicLineLayoutAlignment(
        AnalyzedInkLine line,
        List<(AnalyzedInkWord Word, List<BeautifyFlowSession.CachedStrokeTrajectory> Trajs)> lineWordResults)
    {
        if (lineWordResults.Count == 0) return;

        var wordBoxes = new List<(
            int Index,
            string Text,
            double MinX, double MaxX,
            double MinY, double MaxY,
            double BaselineY,
            double UnitScale,
            bool IsScriptToken)>(lineWordResults.Count);

        for (int wi = 0; wi < lineWordResults.Count; wi++)
        {
            var (word, trajs) = lineWordResults[wi];
            double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
            double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
            foreach (var tr in trajs)
            {
                foreach (var pt in tr.States5[4])
                {
                    if (pt.X < minX) minX = pt.X;
                    if (pt.X > maxX) maxX = pt.X;
                    if (pt.Y < minY) minY = pt.Y;
                    if (pt.Y > maxY) maxY = pt.Y;
                }
            }
            if (!double.IsFinite(minY) || maxY - minY < 3.0) continue;

            var (topFrac, botFrac) = ComputeTypographicBandFractions(word.RecognizedText);
            double spanFrac = Math.Max(0.25, botFrac - topFrac);
            double estUnitScale = (maxY - minY) / spanFrac;
            double estBaselineY = maxY - (botFrac * estUnitScale);
            wordBoxes.Add((wi, word.RecognizedText?.Trim() ?? string.Empty, minX, maxX, minY, maxY, estBaselineY, estUnitScale, false));
        }

        if (wordBoxes.Count == 0) return;

        // First pass: detect standalone superscript (exponent) & subscript tokens relative to their left neighbor
        // so they are excluded from median line metrics AND never snapped onto the main baseline or scaled up!
        double roughMedianH = wordBoxes.Select(w => w.MaxY - w.MinY).OrderBy(v => v).ElementAt(wordBoxes.Count / 2);
        for (int i = 1; i < wordBoxes.Count; i++)
        {
            var cur = wordBoxes[i];
            var prev = wordBoxes[i - 1];
            double curH = cur.MaxY - cur.MinY;
            double prevH = Math.Max(10.0, prev.MaxY - prev.MinY);
            double refH = Math.Max(prevH, roughMedianH);
            double gapX = cur.MinX - prev.MaxX;

            bool compactText = cur.Text.Length <= 4;
            bool isSmaller = curH <= refH * 0.72;
            bool isCloseHorizontally = gapX >= -refH * 0.30 && gapX <= refH * 1.35;

            double prevMidY = (prev.MinY + prev.MaxY) * 0.5;
            bool looksSuperscript = cur.MaxY <= prevMidY + (prevH * 0.16) && cur.MinY <= prev.MinY + (prevH * 0.25);
            bool looksSubscript = cur.MinY >= prevMidY - (prevH * 0.10) && cur.MaxY >= prev.MaxY + (prevH * 0.06);

            if (compactText && isSmaller && isCloseHorizontally && (looksSuperscript || looksSubscript))
            {
                wordBoxes[i] = cur with { IsScriptToken = true };
            }
        }

        var mainWords = wordBoxes.Where(w => !w.IsScriptToken).ToList();
        if (mainWords.Count == 0) mainWords = wordBoxes;

        // Robust median line scale (x-height unit) and target horizontal baseline Y from non-script words
        var sortedScales = mainWords.Select(m => m.UnitScale).OrderBy(v => v).ToList();
        double targetUnitScale = sortedScales[sortedScales.Count / 2];

        var sortedBaselines = mainWords.Select(m => m.BaselineY).OrderBy(v => v).ToList();
        double targetBaselineY = sortedBaselines[sortedBaselines.Count / 2];

        // Estimate overall line slope (prefer InkAnalysisLine angle when within reasonable writing range ±18°)
        double lineAngle = Math.Clamp(line.LineAngleRadians, -0.32, 0.32);
        double lineCenterX = mainWords.Average(m => (m.MinX + m.MaxX) * 0.5);

        foreach (var wb in wordBoxes)
        {
            var (_, trajs) = lineWordResults[wb.Index];
            double wCx = (wb.MinX + wb.MaxX) * 0.5;

            // For detected superscripts/subscripts: preserve their compact scale and vertical offset!
            // Only apply whole-line tilt leveling (if the whole line was sloped) so x² rotates cleanly with x.
            double clampedScale = wb.IsScriptToken
                ? 1.0
                : Math.Clamp(targetUnitScale / Math.Max(8.0, wb.UnitScale), 0.80, 1.24);
            double dyShift = wb.IsScriptToken
                ? 0.0
                : Math.Clamp(targetBaselineY - wb.BaselineY, -targetUnitScale * 0.90, targetUnitScale * 0.90);

            if (Math.Abs(clampedScale - 1.0) < 0.015 && Math.Abs(dyShift) < 0.8 && Math.Abs(lineAngle) < 0.015)
            {
                continue;
            }

            // Progressively blend line alignment into states 1..4 (t = 0.25, 0.50, 0.75, 1.00)
            for (int st = 1; st <= 4; st++)
            {
                double t = st * 0.25;
                double sNow = 1.0 + ((clampedScale - 1.0) * t);
                double dyNow = dyShift * t;
                double rotNow = -lineAngle * t;
                double cosR = Math.Cos(rotNow);
                double sinR = Math.Sin(rotNow);

                foreach (var tr in trajs)
                {
                    var pts = tr.States5[st];
                    for (int i = 0; i < pts.Count; i++)
                    {
                        var p = pts[i];
                        // 1. Scale around word's own baseline anchor (wCx, wb.BaselineY)
                        double sx = wCx + ((p.X - wCx) * sNow);
                        double sy = wb.BaselineY + ((p.Y - wb.BaselineY) * sNow) + dyNow;

                        // 2. Gently level whole line tilt around (lineCenterX, targetBaselineY)
                        if (Math.Abs(rotNow) > 0.002)
                        {
                            double rx = sx - lineCenterX;
                            double ry = sy - targetBaselineY;
                            sx = lineCenterX + (rx * cosR) - (ry * sinR);
                            sy = targetBaselineY + (rx * sinR) + (ry * cosR);
                        }

                        pts[i] = new InkPoint(sx, sy, p.Pressure);
                    }
                }
            }
        }
    }

    private static double EstimateLineMedianSlant(AnalyzedInkLine line)
    {
        var angles = new List<double>();
        foreach (var word in line.Words)
        {
            foreach (var s in word.Strokes)
            {
                if (s.Points.Count < 3) continue;
                for (int i = 1; i < s.Points.Count; i++)
                {
                    double dx = s.Points[i].X - s.Points[i - 1].X;
                    double dy = s.Points[i].Y - s.Points[i - 1].Y;
                    if (dy > 2.5 && Math.Abs(dx) < dy * 0.75)
                    {
                        // Downward stroke shear tan(theta) = -dx / dy (italic forward lean -> positive)
                        angles.Add(Math.Clamp(-dx / dy, -0.28, 0.28));
                    }
                }
            }
        }
        if (angles.Count < 6) return 0.0;
        angles.Sort();
        return angles[angles.Count / 2];
    }

    // -------------------------------------------------------------------------
    // Geometry & Resampling Helpers
    // -------------------------------------------------------------------------

    private static WorldRect ComputeBounds(IReadOnlyList<InkStroke> strokes)
    {
        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        foreach (var s in strokes)
        {
            var b = s.Bounds;
            if (b.Left < minX) minX = b.Left;
            if (b.Right > maxX) maxX = b.Right;
            if (b.Top < minY) minY = b.Top;
            if (b.Bottom > maxY) maxY = b.Bottom;
        }
        if (!double.IsFinite(minX)) return new WorldRect(0, 0, 0, 0);
        return new WorldRect(minX, minY, maxX, maxY);
    }

    private static List<InkPoint> UpsampleCurvesPreservingCorners(List<InkPoint> pts)
    {
        if (pts.Count < 3) return pts;

        const double cosCornerThreshold = 0.5878; // cos(54 deg)
        var runs = new List<List<InkPoint>>();
        var current = new List<InkPoint> { pts[0] };

        for (int i = 1; i < pts.Count - 1; i++)
        {
            var p0 = pts[i - 1];
            var p1 = pts[i];
            var p2 = pts[i + 1];
            double v1x = p1.X - p0.X, v1y = p1.Y - p0.Y;
            double v2x = p2.X - p1.X, v2y = p2.Y - p1.Y;
            double l1 = Math.Sqrt((v1x * v1x) + (v1y * v1y));
            double l2 = Math.Sqrt((v2x * v2x) + (v2y * v2y));
            current.Add(p1);
            if (l1 > 1e-4 && l2 > 1e-4)
            {
                double dot = ((v1x * v2x) + (v1y * v2y)) / (l1 * l2);
                if (dot < cosCornerThreshold)
                {
                    runs.Add(current);
                    current = [p1];
                }
            }
        }
        current.Add(pts[^1]);
        runs.Add(current);

        var output = new List<InkPoint>(pts.Count * 3);
        const int subSteps = 3;

        static double DistAlpha(InkPoint a, InkPoint b) =>
            Math.Max(1e-4, Math.Sqrt(Math.Sqrt(Math.Pow(b.X - a.X, 2) + Math.Pow(b.Y - a.Y, 2))));

        static (double X, double Y) LerpPt((double X, double Y) pa, (double X, double Y) pb, double t, double ta, double tb)
        {
            double denom = tb - ta;
            if (Math.Abs(denom) < 1e-6) return pa;
            double w1 = (tb - t) / denom;
            double w2 = (t - ta) / denom;
            return ((w1 * pa.X) + (w2 * pb.X), (w1 * pa.Y) + (w2 * pb.Y));
        }

        for (int r = 0; r < runs.Count; r++)
        {
            var run = runs[r];
            if (run.Count < 3)
            {
                int startIdx = (r > 0 && output.Count > 0) ? 1 : 0;
                for (int i = startIdx; i < run.Count; i++) output.Add(run[i]);
                continue;
            }

            int n = run.Count;
            for (int i = 0; i < n - 1; i++)
            {
                var p1 = run[i];
                var p2 = run[i + 1];
                var p0 = i == 0
                    ? new InkPoint((2.0 * p1.X) - p2.X, (2.0 * p1.Y) - p2.Y, p1.Pressure)
                    : run[i - 1];
                var p3 = i == n - 2
                    ? new InkPoint((2.0 * p2.X) - p1.X, (2.0 * p2.Y) - p1.Y, p2.Pressure)
                    : run[i + 2];

                double t0 = 0.0;
                double t1 = t0 + DistAlpha(p0, p1);
                double t2 = t1 + DistAlpha(p1, p2);
                double t3 = t2 + DistAlpha(p2, p3);

                var q0 = (p0.X, p0.Y);
                var q1 = (p1.X, p1.Y);
                var q2 = (p2.X, p2.Y);
                var q3 = (p3.X, p3.Y);

                int sStart = (r > 0 && i == 0 && output.Count > 0) ? 1 : 0;
                for (int s = sStart; s < subSteps; s++)
                {
                    double u = (double)s / subSteps;
                    double t = t1 + ((t2 - t1) * u);
                    var a1 = LerpPt(q0, q1, t, t0, t1);
                    var a2 = LerpPt(q1, q2, t, t1, t2);
                    var a3 = LerpPt(q2, q3, t, t2, t3);
                    var b1 = LerpPt(a1, a2, t, t0, t2);
                    var b2 = LerpPt(a2, a3, t, t1, t3);
                    var c = LerpPt(b1, b2, t, t1, t2);
                    float pr = (float)(p1.Pressure + ((p2.Pressure - p1.Pressure) * u));
                    output.Add(new InkPoint(c.X, c.Y, pr));
                }
            }
            output.Add(run[^1]);
        }

        return output;
    }

    private static double ComputeArcLength(List<InkPoint> pts)
    {
        double sum = 0.0;
        for (int i = 1; i < pts.Count; i++)
        {
            double dx = pts[i].X - pts[i - 1].X;
            double dy = pts[i].Y - pts[i - 1].Y;
            sum += Math.Sqrt((dx * dx) + (dy * dy));
        }
        return sum;
    }

    private static void ApplySeamlessLoopClosure(List<InkPoint> pts, double alpha)
    {
        if (pts.Count < 10 || alpha <= 0.01) return;

        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        double arcLen = 0.0;
        for (int i = 0; i < pts.Count; i++)
        {
            if (pts[i].X < minX) minX = pts[i].X;
            if (pts[i].X > maxX) maxX = pts[i].X;
            if (pts[i].Y < minY) minY = pts[i].Y;
            if (pts[i].Y > maxY) maxY = pts[i].Y;
            if (i > 0)
            {
                arcLen += Math.Sqrt(Math.Pow(pts[i].X - pts[i - 1].X, 2) + Math.Pow(pts[i].Y - pts[i - 1].Y, 2));
            }
        }

        double maxDim = Math.Max(maxX - minX, maxY - minY);
        if (maxDim < 10.0) return;

        double gap = Math.Sqrt(Math.Pow(pts[0].X - pts[^1].X, 2) + Math.Pow(pts[0].Y - pts[^1].Y, 2));
        if (gap <= 0.5 || gap > maxDim * 0.34 || arcLen < maxDim * 2.2) return;

        double midX = (pts[0].X + pts[^1].X) * 0.5;
        double midY = (pts[0].Y + pts[^1].Y) * 0.5;
        double dStartX = midX - pts[0].X;
        double dStartY = midY - pts[0].Y;
        double dEndX = midX - pts[^1].X;
        double dEndY = midY - pts[^1].Y;
        int ramp = Math.Min(5, pts.Count / 4);

        for (int k = 0; k < ramp; k++)
        {
            double w = Math.Pow(1.0 - ((double)k / ramp), 2.0) * alpha;
            pts[k] = new InkPoint(
                pts[k].X + (dStartX * w),
                pts[k].Y + (dStartY * w),
                pts[k].Pressure);

            int tailIdx = pts.Count - 1 - k;
            pts[tailIdx] = new InkPoint(
                pts[tailIdx].X + (dEndX * w),
                pts[tailIdx].Y + (dEndY * w),
                pts[tailIdx].Pressure);
        }
    }

    private static List<List<InkStroke>> ClusterStrokesIntoLines(List<InkStroke> strokes)
    {
        var sorted = strokes.OrderBy(s => s.Bounds.CenterY).ToList();
        var lines = new List<List<InkStroke>>();

        foreach (var s in sorted)
        {
            var sb = s.Bounds;
            double sh = Math.Max(14.0, sb.Height);
            List<InkStroke>? bestLine = null;
            double bestDist = double.PositiveInfinity;

            foreach (var line in lines)
            {
                double minY = line.Min(x => x.Bounds.Top);
                double maxY = line.Max(x => x.Bounds.Bottom);
                double lCy = (minY + maxY) * 0.5;
                double lH = Math.Max(sh, maxY - minY);
                double dy = Math.Abs(sb.CenterY - lCy);
                double threshold = Math.Max(lH * 0.72, 22.0);

                if (dy <= threshold && dy < bestDist)
                {
                    bestDist = dy;
                    bestLine = line;
                }
            }

            if (bestLine != null) bestLine.Add(s);
            else lines.Add([s]);
        }

        foreach (var line in lines)
        {
            line.Sort((a, b) => a.Bounds.Left.CompareTo(b.Bounds.Left));
        }
        return lines;
    }

    private static double EstimateLineScale(List<InkStroke> line)
    {
        var heights = new List<double>(line.Count);
        foreach (var s in line)
        {
            double h = s.Bounds.Height;
            if (h >= 12.0 && h <= 160.0) heights.Add(h);
        }
        if (heights.Count == 0)
        {
            double maxW = line.Max(s => s.Bounds.Width);
            return Math.Clamp(maxW * 0.32, 24.0, 64.0);
        }
        heights.Sort();
        return Math.Clamp(heights[heights.Count / 2], 20.0, 90.0);
    }

    private static List<InkPoint> ResampleUniform(List<InkPoint> pts, double spacing)
    {
        if (pts.Count < 2) return [.. pts];
        var outPts = new List<InkPoint> { pts[0] };
        double carry = 0.0;
        var prev = pts[0];

        for (int i = 1; i < pts.Count; i++)
        {
            var cur = pts[i];
            double dx = cur.X - prev.X;
            double dy = cur.Y - prev.Y;
            double segLen = Math.Sqrt((dx * dx) + (dy * dy));
            if (segLen < 1e-6) continue;

            double dist = carry + segLen;
            while (dist >= spacing)
            {
                double t = (spacing - carry) / segLen;
                double nx = prev.X + (dx * t);
                double ny = prev.Y + (dy * t);
                float np = (float)(prev.Pressure + ((cur.Pressure - prev.Pressure) * t));
                var newPt = new InkPoint(nx, ny, np);
                outPts.Add(newPt);

                prev = newPt;
                dx = cur.X - prev.X;
                dy = cur.Y - prev.Y;
                segLen = Math.Sqrt((dx * dx) + (dy * dy));
                carry = 0.0;
                dist = segLen;
            }
            carry = dist;
            prev = cur;
        }

        if (outPts.Count == 1 ||
            Math.Abs(outPts[^1].X - pts[^1].X) > 0.5 ||
            Math.Abs(outPts[^1].Y - pts[^1].Y) > 0.5)
        {
            outPts.Add(pts[^1]);
        }

        return outPts;
    }

    private static List<InkPoint> ResampleExactCount(List<InkPoint> pts, int count)
    {
        var result = new List<InkPoint>(count);
        for (int i = 0; i < count; i++)
        {
            double u = (double)i / (count - 1) * (pts.Count - 1);
            int i0 = Math.Clamp((int)Math.Floor(u), 0, pts.Count - 2);
            double f = u - i0;
            result.Add(new InkPoint(
                pts[i0].X + ((pts[i0 + 1].X - pts[i0].X) * f),
                pts[i0].Y + ((pts[i0 + 1].Y - pts[i0].Y) * f),
                (float)(pts[i0].Pressure + ((pts[i0 + 1].Pressure - pts[i0].Pressure) * f))));
        }
        return result;
    }
}
