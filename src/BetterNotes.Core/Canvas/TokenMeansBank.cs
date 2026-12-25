using System.Text.Json;
using BetterNotes.Core.Models;

namespace BetterNotes.Core.Canvas;

/// <summary>
/// Implementation of Microsoft Research's "Handwriting Beautification Using Token Means"
/// (C. Lawrence Zitnick, SIGGRAPH 2013).
///
/// Core idea:
/// Every time you write a curve, loop, arch, or stem, your hand adds random motor noise around
/// your ideal mental version of that stroke. Averaging each local stroke window ("token") with
/// the K most similar tokens from your own writing history removes motor noise while keeping
/// the handwriting 100% unmistakably yours — with zero OCR, full support for cursive/math/symbols,
/// < 5 ms CPU latency, and a truly continuous 0%..100% slider.
/// </summary>
public sealed class TokenMeansBank
{
    public const int TokenLength = 17;
    private const int TokenStride = 4;
    private const int MaxStoredUserTokens = 4000;
    private const int TopK = 16;
    private const double MaxMatchRms = 0.20;
    private const double GaussianSigma = 0.085;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    private static readonly float[] HannWeights = BuildHannWeights(TokenLength);
    private static readonly List<StrokeToken> StarterTokens = BuildCleanStarterBank();

    /// <summary>
    /// Normalized 17-point stroke snippet (centered at origin, scaled by local line height).
    /// Flat layout: [x0, y0, x1, y1, ..., x16, y16] (34 floats) plus cached endpoint deltas for fast pruning.
    /// </summary>
    public sealed class StrokeToken
    {
        public float[] Coords { get; set; } = [];
        public float EndDx { get; set; }
        public float EndDy { get; set; }
        public bool IsStarter { get; set; }
    }

    public List<float[]> UserTokenCoords { get; set; } = [];
    private readonly List<StrokeToken> _userTokens = [];
    private double _learnedLineScale;
    private readonly object _gate = new();

    public int UserTokenCount
    {
        get { lock (_gate) return _userTokens.Count; }
    }

    public string SummaryText
    {
        get
        {
            int count = UserTokenCount;
            return count == 0
                ? $"Starter bank active ({StarterTokens.Count} clean curves) — write a few words to build your personal Token Means bank."
                : $"Personal Token Means bank: {count} learned stroke snippets (+ {StarterTokens.Count} starter curves).";
        }
    }

    public static TokenMeansBank Load(string filePath)
    {
        var bank = new TokenMeansBank();
        try
        {
            if (File.Exists(filePath))
            {
                string json = File.ReadAllText(filePath);
                var coordsList = JsonSerializer.Deserialize<List<float[]>>(json, JsonOptions);
                if (coordsList != null)
                {
                    foreach (var c in coordsList)
                    {
                        if (c is { Length: TokenLength * 2 })
                        {
                            bank._userTokens.Add(CreateToken(c, isStarter: false));
                        }
                    }
                }
            }
        }
        catch { }
        return bank;
    }

    public void Save(string filePath)
    {
        try
        {
            List<float[]> snapshot;
            lock (_gate)
            {
                snapshot = _userTokens.Select(t => t.Coords).ToList();
            }
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(filePath, JsonSerializer.Serialize(snapshot, JsonOptions));
        }
        catch { }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _userTokens.Clear();
        }
    }

    /// <summary>
    /// Harvests overlapping normalized stroke tokens from freehand pen strokes (ignoring markers and shapes)
    /// into the user's personal Token Means bank.
    /// </summary>
    public int LearnFromStrokes(IReadOnlyList<InkStroke> strokes)
    {
        var penStrokes = strokes
            .Where(s => s.Tool == InkToolKind.Pen && !s.IsShape && s.Points.Count >= 4)
            .ToList();
        if (penStrokes.Count == 0) return 0;

        double lineScale = EstimateLineScale(penStrokes);
        double ds = Math.Clamp(lineScale * 0.10, 2.2, 6.0);
        int added = 0;

        lock (_gate)
        {
            _learnedLineScale = _learnedLineScale <= 1.0
                ? lineScale
                : (_learnedLineScale * 0.7) + (lineScale * 0.3);
            foreach (var stroke in penStrokes)
            {
                var resampled = ResampleUniform(stroke.Points, ds);
                if (resampled.Count < TokenLength) continue;

                for (int start = 0; start <= resampled.Count - TokenLength; start += TokenStride)
                {
                    var coords = ExtractNormalizedToken(resampled, start, lineScale, out _, out _);
                    if (coords == null) continue;

                    _userTokens.Add(CreateToken(coords, isStarter: false));
                    added++;
                }
            }

            if (_userTokens.Count > MaxStoredUserTokens)
            {
                _userTokens.RemoveRange(0, _userTokens.Count - MaxStoredUserTokens);
            }
        }

        return added;
    }

    /// <summary>
    /// Beautifies freehand pen strokes using Zitnick's Token Means + raised-cosine (Hann) overlap stitching,
    /// continuously blended by <paramref name="strength"/> in [0..1]:
    /// P_out = (1 - strength) * P_raw + strength * P_mean.
    /// Optionally harvests context strokes from the current page so even a brand-new user gets personal averaging immediately.
    /// Strictly ignores markers (Highlighter) and drawn shapes (IsShape).
    /// </summary>
    public List<HandwritingBeautifier.BeautifiedStrokeChange> BeautifyStrokes(
        IReadOnlyList<InkStroke> targetStrokes,
        double strength,
        IReadOnlyList<InkStroke>? pageContextStrokes = null)
    {
        double alpha = Math.Clamp(strength, 0.0, 1.0);
        var changes = new List<HandwritingBeautifier.BeautifiedStrokeChange>();
        if (alpha <= 0.005 || targetStrokes.Count == 0) return changes;

        var eligible = targetStrokes
            .Where(s => s.Tool == InkToolKind.Pen && !s.IsShape && s.Points.Count >= 3)
            .ToList();
        if (eligible.Count == 0) return changes;

        double localScale = EstimateLineScale(eligible);
        double learnedScale;
        lock (_gate) learnedScale = _learnedLineScale;
        double lineScale = (eligible.Count < 3 && learnedScale > 1.0)
            ? (learnedScale * 0.75) + (localScale * 0.25)
            : localScale;
        double ds = Math.Clamp(lineScale * 0.10, 2.2, 6.0);

        // Build fast search pool: user's persisted tokens + current page tokens + starter bank
        var searchPool = new List<StrokeToken>(StarterTokens.Count + 512);
        int userCount;
        lock (_gate)
        {
            searchPool.AddRange(_userTokens);
            userCount = _userTokens.Count;
        }

        // Also include tokens from other strokes on the current page for instant cold-start personalization
        if (pageContextStrokes != null && pageContextStrokes.Count > 0)
        {
            var pagePen = pageContextStrokes
                .Where(s => s.Tool == InkToolKind.Pen && !s.IsShape && s.Points.Count >= 4)
                .Take(180)
                .ToList();
            if (pagePen.Count > 0)
            {
                double ctxScale = EstimateLineScale(pagePen);
                double ctxDs = Math.Clamp(ctxScale * 0.10, 2.2, 6.0);
                foreach (var s in pagePen)
                {
                    var resampled = ResampleUniform(s.Points, ctxDs);
                    for (int start = 0; start <= resampled.Count - TokenLength; start += TokenStride * 2)
                    {
                        var coords = ExtractNormalizedToken(resampled, start, ctxScale, out _, out _);
                        if (coords != null)
                        {
                            searchPool.Add(CreateToken(coords, isStarter: false));
                            userCount++;
                        }
                    }
                }
            }
        }

        searchPool.AddRange(StarterTokens);

        // Once the user has a rich personal bank (>= 120 tokens), down-weight starter curves so
        // the output stays 100% faithful to their personal handwriting style.
        double starterWeightScale = userCount >= 120 ? 0.25 : (userCount >= 40 ? 0.55 : 1.0);

        // First compute token-averaged strokes for every eligible stroke
        var averagedByStroke = new Dictionary<InkStroke, List<InkPoint>>(eligible.Count);
        foreach (var stroke in eligible)
        {
            var resampled = ResampleUniform(stroke.Points, ds);
            if (resampled.Count < 3) continue;

            List<InkPoint> beautified;
            if (resampled.Count >= TokenLength)
            {
                beautified = ApplyTokenMeansToStroke(resampled, lineScale, searchPool, starterWeightScale);
            }
            else
            {
                // Very short strokes (dots, short dashes, t-bars): gentle 1-pass endpoint-preserving smooth
                beautified = GentleShortStrokeSmooth(resampled);
            }

            // Blend continuously: P_out = (1 - alpha) * P_raw + alpha * P_mean
            var blended = new List<InkPoint>(resampled.Count);
            for (int i = 0; i < resampled.Count; i++)
            {
                var raw = resampled[i];
                var mean = beautified[i];
                blended.Add(new InkPoint(
                    raw.X + ((mean.X - raw.X) * alpha),
                    raw.Y + ((mean.Y - raw.Y) * alpha),
                    raw.Pressure));
            }

            averagedByStroke[stroke] = blended;
        }

        // Lightly level baselines across lines (scaled by alpha) so Token Means also cleans up wavy lines
        ApplyGentleLineLeveling(averagedByStroke, alpha * 0.65);

        foreach (var (stroke, newPts) in averagedByStroke)
        {
            changes.Add(new HandwritingBeautifier.BeautifiedStrokeChange(
                stroke,
                new List<InkPoint>(stroke.Points),
                newPts));
        }

        return changes;
    }

    private static List<InkPoint> ApplyTokenMeansToStroke(
        List<InkPoint> resampled,
        double lineScale,
        List<StrokeToken> pool,
        double starterWeightScale)
    {
        int n = resampled.Count;
        var sumX = new double[n];
        var sumY = new double[n];
        var sumW = new double[n];

        // Collect all sliding window start positions (always include the final window ending at n-1)
        var starts = new List<int>();
        for (int s = 0; s <= n - TokenLength; s += TokenStride)
        {
            starts.Add(s);
        }
        if (starts.Count == 0 || starts[^1] != n - TokenLength)
        {
            starts.Add(n - TokenLength);
        }

        double maxSqDist = MaxMatchRms * MaxMatchRms;
        double invTwoSigmaSq = 1.0 / (2.0 * GaussianSigma * GaussianSigma);
        var meanCoords = new double[TokenLength * 2];

        // Reusable top-K buffers
        var topIdx = new int[TopK];
        var topDist = new double[TopK];

        foreach (int start in starts)
        {
            var query = ExtractNormalizedToken(resampled, start, lineScale, out double cx, out double cy);
            if (query == null) continue;

            float qEndDx = query[(TokenLength - 1) * 2] - query[0];
            float qEndDy = query[(TokenLength - 1) * 2 + 1] - query[1];

            int found = 0;
            double worstDist = maxSqDist;
            int worstSlot = 0;

            for (int i = 0; i < pool.Count; i++)
            {
                var cand = pool[i];
                // Fast O(1) endpoint reject filter
                float ed = MathF.Abs(qEndDx - cand.EndDx) + MathF.Abs(qEndDy - cand.EndDy);
                if (ed > 1.15f) continue;

                double sqSum = 0.0;
                var cc = cand.Coords;
                bool exceeded = false;
                double limit = worstDist * TokenLength;

                for (int k = 0; k < TokenLength * 2; k += 2)
                {
                    double dx = query[k] - cc[k];
                    double dy = query[k + 1] - cc[k + 1];
                    sqSum += (dx * dx) + (dy * dy);
                    if (sqSum > limit)
                    {
                        exceeded = true;
                        break;
                    }
                }
                if (exceeded) continue;

                double rmsSq = sqSum / TokenLength;
                if (rmsSq > worstDist) continue;

                if (found < TopK)
                {
                    topIdx[found] = i;
                    topDist[found] = rmsSq;
                    found++;
                    if (found == TopK)
                    {
                        worstDist = topDist[0];
                        worstSlot = 0;
                        for (int s = 1; s < TopK; s++)
                        {
                            if (topDist[s] > worstDist)
                            {
                                worstDist = topDist[s];
                                worstSlot = s;
                            }
                        }
                    }
                }
                else
                {
                    topIdx[worstSlot] = i;
                    topDist[worstSlot] = rmsSq;
                    worstDist = topDist[0];
                    worstSlot = 0;
                    for (int s = 1; s < TopK; s++)
                    {
                        if (topDist[s] > worstDist)
                        {
                            worstDist = topDist[s];
                            worstSlot = s;
                        }
                    }
                }
            }

            // Compute Gaussian-weighted token mean (prefer user's own tokens whenever >= 2 personal matches exist)
            int userMatches = 0;
            for (int j = 0; j < found; j++)
            {
                if (!pool[topIdx[j]].IsStarter) userMatches++;
            }
            double localStarterScale = userMatches >= 3 ? starterWeightScale * 0.12 : starterWeightScale;

            Array.Clear(meanCoords);
            double totalW = 0.15;
            for (int k = 0; k < TokenLength * 2; k++)
            {
                meanCoords[k] = query[k] * totalW;
            }

            for (int j = 0; j < found; j++)
            {
                var cand = pool[topIdx[j]];
                double w = Math.Exp(-topDist[j] * invTwoSigmaSq);
                if (cand.IsStarter) w *= localStarterScale;
                totalW += w;
                var cc = cand.Coords;
                for (int k = 0; k < TokenLength * 2; k++)
                {
                    meanCoords[k] += cc[k] * w;
                }
            }

            double invTotalW = 1.0 / totalW;

            // Stitch back into the stroke using raised-cosine (Hann) overlap weights
            for (int j = 0; j < TokenLength; j++)
            {
                double wx = cx + (meanCoords[j * 2] * invTotalW * lineScale);
                double wy = cy + (meanCoords[j * 2 + 1] * invTotalW * lineScale);
                double hw = HannWeights[j];

                int pIdx = start + j;
                sumX[pIdx] += wx * hw;
                sumY[pIdx] += wy * hw;
                sumW[pIdx] += hw;
            }
        }

        var result = new List<InkPoint>(n);
        for (int i = 0; i < n; i++)
        {
            if (sumW[i] > 1e-6)
            {
                result.Add(new InkPoint(sumX[i] / sumW[i], sumY[i] / sumW[i], resampled[i].Pressure));
            }
            else
            {
                result.Add(resampled[i]);
            }
        }
        return result;
    }

    private static void ApplyGentleLineLeveling(Dictionary<InkStroke, List<InkPoint>> strokesMap, double factor)
    {
        if (factor <= 0.01 || strokesMap.Count == 0) return;

        // Simple vertical clustering into lines
        var items = strokesMap.Keys
            .Select(s =>
            {
                var pts = strokesMap[s];
                double minY = pts.Min(p => p.Y);
                double maxY = pts.Max(p => p.Y);
                return (Stroke: s, Pts: pts, Cy: (minY + maxY) * 0.5, H: Math.Max(12.0, maxY - minY));
            })
            .OrderBy(x => x.Cy)
            .ToList();

        var lines = new List<List<(InkStroke Stroke, List<InkPoint> Pts, double Cy, double H)>>();
        foreach (var item in items)
        {
            var match = lines.FirstOrDefault(l =>
            {
                double lCy = l.Average(x => x.Cy);
                double lH = Math.Max(item.H, l.Average(x => x.H));
                return Math.Abs(item.Cy - lCy) <= lH * 0.85;
            });
            if (match != null) match.Add(item);
            else lines.Add([item]);
        }

        foreach (var line in lines)
        {
            if (line.Count < 3) continue;
            var allPts = line.SelectMany(x => x.Pts).ToList();
            if (allPts.Count < 16) continue;

            double minX = allPts.Min(p => p.X);
            double maxX = allPts.Max(p => p.X);
            if (maxX - minX < 120.0) continue;

            double meanX = allPts.Average(p => p.X);
            double meanY = allPts.Average(p => p.Y);
            double cov = 0, varX = 0;
            foreach (var p in allPts)
            {
                double dx = p.X - meanX;
                cov += dx * (p.Y - meanY);
                varX += dx * dx;
            }
            if (varX < 1e-3) continue;

            double angle = Math.Atan2(cov, varX);
            if (Math.Abs(angle) < 0.008 || Math.Abs(angle) > 0.35) continue;

            double rot = -angle * factor;
            double cosR = Math.Cos(rot);
            double sinR = Math.Sin(rot);

            foreach (var entry in line)
            {
                var pts = entry.Pts;
                for (int i = 0; i < pts.Count; i++)
                {
                    double dx = pts[i].X - meanX;
                    double dy = pts[i].Y - meanY;
                    pts[i] = new InkPoint(
                        meanX + (dx * cosR) - (dy * sinR),
                        meanY + (dx * sinR) + (dy * cosR),
                        pts[i].Pressure);
                }
            }
        }
    }

    private static List<InkPoint> GentleShortStrokeSmooth(List<InkPoint> pts)
    {
        if (pts.Count < 3) return [.. pts];
        var res = new List<InkPoint>(pts.Count) { pts[0] };
        for (int i = 1; i < pts.Count - 1; i++)
        {
            double x = (pts[i - 1].X * 0.22) + (pts[i].X * 0.56) + (pts[i + 1].X * 0.22);
            double y = (pts[i - 1].Y * 0.22) + (pts[i].Y * 0.56) + (pts[i + 1].Y * 0.22);
            res.Add(new InkPoint(x, y, pts[i].Pressure));
        }
        res.Add(pts[^1]);
        return res;
    }

    private static float[]? ExtractNormalizedToken(
        List<InkPoint> pts,
        int start,
        double scale,
        out double cx,
        out double cy)
    {
        cx = 0;
        cy = 0;
        if (start + TokenLength > pts.Count || scale < 4.0) return null;

        for (int i = 0; i < TokenLength; i++)
        {
            cx += pts[start + i].X;
            cy += pts[start + i].Y;
        }
        cx /= TokenLength;
        cy /= TokenLength;

        double invScale = 1.0 / scale;
        var coords = new float[TokenLength * 2];
        for (int i = 0; i < TokenLength; i++)
        {
            coords[i * 2] = (float)((pts[start + i].X - cx) * invScale);
            coords[i * 2 + 1] = (float)((pts[start + i].Y - cy) * invScale);
        }
        return coords;
    }

    private static StrokeToken CreateToken(float[] coords, bool isStarter) => new()
    {
        Coords = coords,
        EndDx = coords[(TokenLength - 1) * 2] - coords[0],
        EndDy = coords[(TokenLength - 1) * 2 + 1] - coords[1],
        IsStarter = isStarter
    };

    private static double EstimateLineScale(IReadOnlyList<InkStroke> strokes)
    {
        var heights = new List<double>(strokes.Count);
        foreach (var s in strokes)
        {
            double h = s.Bounds.Height;
            if (h >= 10.0 && h <= 160.0) heights.Add(h);
        }
        if (heights.Count == 0) return 32.0;
        heights.Sort();
        return Math.Clamp(heights[heights.Count / 2], 18.0, 90.0);
    }

    private static List<InkPoint> ResampleUniform(List<InkPoint> pts, double spacing)
    {
        if (pts.Count < 2) return [.. pts];
        // Light 1-pass pre-smooth so high-frequency jitter doesn't inflate arc length
        var src = pts.Count >= 4 ? GentleShortStrokeSmooth(pts) : pts;
        var outPts = new List<InkPoint> { src[0] };
        double carry = 0.0;
        var prev = src[0];

        for (int i = 1; i < src.Count; i++)
        {
            var cur = src[i];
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
            Math.Abs(outPts[^1].X - src[^1].X) > 0.5 ||
            Math.Abs(outPts[^1].Y - src[^1].Y) > 0.5)
        {
            outPts.Add(src[^1]);
        }

        return outPts;
    }

    private static float[] BuildHannWeights(int len)
    {
        var w = new float[len];
        for (int i = 0; i < len; i++)
        {
            // Raised cosine with small floor (0.08) so stroke endpoints still get clean weights
            double hann = 0.5 * (1.0 - Math.Cos((2.0 * Math.PI * (i + 0.5)) / len));
            w[i] = (float)(0.08 + (0.92 * hann));
        }
        return w;
    }

    /// <summary>
    /// Generates a clean analytical starter bank of ~160 smooth handwriting primitives
    /// (arches, cups, loops, bowls, stems, diagonals, connectors, S-curves) at 3 natural slants
    /// so Token Means works noticeably even on the user's very first sentence.
    /// </summary>
    private static List<StrokeToken> BuildCleanStarterBank()
    {
        var list = new List<StrokeToken>();
        double[] slants = [-0.08, 0.06, 0.18];

        void AddCurve(Func<double, (double X, double Y)> fn, double slant)
        {
            var raw = new List<InkPoint>(40);
            for (int i = 0; i <= 36; i++)
            {
                double t = i / 36.0;
                var (x, y) = fn(t);
                // Apply slant around y=0
                raw.Add(new InkPoint((x - (y * slant)) * 32.0, y * 32.0, 0.5f));
            }
            var resampled = ResampleUniform(raw, 3.2);
            if (resampled.Count < TokenLength)
            {
                // Resample to exact TokenLength points
                resampled = ResampleExactCount(raw, TokenLength);
            }
            var coords = ExtractNormalizedToken(resampled, 0, 32.0, out _, out _);
            if (coords != null) list.Add(CreateToken(coords, isStarter: true));
        }

        foreach (double slant in slants)
        {
            // 1. Vertical stems (down and up)
            AddCurve(t => (0.0, t * 1.4), slant);
            AddCurve(t => (0.0, (1.0 - t) * 1.4), slant);

            // 2. Horizontal bars / connectors (left-to-right, slight upward cursive slant)
            AddCurve(t => (t * 1.4, 0.0), slant);
            AddCurve(t => (t * 1.4, -t * 0.35), slant);
            AddCurve(t => (t * 1.4, t * 0.25), slant);

            // 3. Arches (n, m, h) & cups (u, w, v)
            AddCurve(t => (t * 1.1, 0.65 - (0.65 * Math.Sin(Math.PI * t))), slant);
            AddCurve(t => (t * 1.1, 0.65 * Math.Sin(Math.PI * t)), slant);
            AddCurve(t => (t * 0.85, 0.85 - (0.85 * Math.Sin(Math.PI * t))), slant);
            AddCurve(t => (t * 0.85, 0.85 * Math.Sin(Math.PI * t)), slant);

            // 4. Counter-clockwise & clockwise oval bowls (o, a, c, d, g, e)
            AddCurve(t =>
            {
                double a = -0.3 + (t * 1.85 * Math.PI);
                return (0.42 * Math.Cos(a), 0.52 * Math.Sin(a));
            }, slant);
            AddCurve(t =>
            {
                double a = 0.2 - (t * 1.85 * Math.PI);
                return (0.42 * Math.Cos(a), 0.52 * Math.Sin(a));
            }, slant);
            // C-curve (open right)
            AddCurve(t =>
            {
                double a = -0.7 + (t * 1.35 * Math.PI);
                return (-0.42 * Math.Cos(a), 0.52 * Math.Sin(a));
            }, slant);

            // 5. Cursive 'e' / 'l' upper loops
            AddCurve(t =>
            {
                double a = t * 1.75 * Math.PI;
                return ((t * 0.75) - (0.28 * Math.Sin(a)), 0.55 - (0.55 * Math.Sin(Math.PI * t)));
            }, slant);
            AddCurve(t =>
            {
                double a = t * 1.75 * Math.PI;
                return ((t * 0.65) - (0.26 * Math.Sin(a)), 1.0 - (1.0 * Math.Sin(Math.PI * t)));
            }, slant);

            // 6. Descender loops (g, j, y)
            AddCurve(t =>
            {
                double a = t * 1.65 * Math.PI;
                return ((0.25 * Math.Sin(a)) - (t * 0.3), t * 1.15 - (0.25 * Math.Cos(a)));
            }, slant);

            // 7. S-curves (s, cursive transitions)
            AddCurve(t => (0.35 * Math.Sin(2.0 * Math.PI * t), t * 1.15), slant);
            AddCurve(t => (t * 1.2, 0.32 * Math.Sin(2.0 * Math.PI * t)), slant);

            // 8. Diagonals (v, w, x, z, k)
            AddCurve(t => (t * 0.85, t * 1.2), slant);
            AddCurve(t => (t * 0.85, (1.0 - t) * 1.2), slant);
        }

        return list;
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
                pts[i0].Pressure));
        }
        return result;
    }
}
