using BetterNotes.Core.Models;

namespace BetterNotes.Core.Canvas;

/// <summary>
/// Offline intelligent handwriting beautifier:
/// 1. Clusters all selected pen strokes (including short i-dots and t-bars) into writing lines
///    and levels sloped baselines cleanly to horizontal (up to ±22°).
/// 2. Groups touching/overlapping strokes into character glyphs, snaps vertically-drifting
///    letters onto the line's shared baseline, gently regularizes erratic character heights,
///    and harmonizes inconsistent letter slant across each line.
/// 3. Trims pen-landing/lift micro-hooks, resamples cleanly along arc length, and applies
///    adaptive corner-preserving multi-pass curve smoothing + calligraphic pressure smoothing.
/// 4. Straightens nearly-horizontal highlighter strokes into crisp level bars.
/// </summary>
public static class HandwritingBeautifier
{
    public sealed record BeautifiedStrokeChange(
        InkStroke Stroke,
        List<InkPoint> OldPoints,
        List<InkPoint> NewPoints);

    public enum BeautifyMode
    {
        /// <summary>
        /// Continuously refines your own strokes from 0% to 100% using loop-preserving Taubin smoothing,
        /// baseline leveling, slant alignment, and height regularization — zero sudden jumps, zero squished loops.
        /// </summary>
        RefineHandwriting = 0,

        /// <summary>
        /// Rewrites recognized words into the chosen single-stroke handwriting font (Connected Cursive, Clean Print,
        /// or Compact Mono), using strength to smoothly control personal-style fidelity vs textbook uniformity.
        /// </summary>
        RewriteInFont = 1,

        /// <summary>
        /// Local ONNX neural handwriting synthesis (Alex Graves 3-layer LSTM + 20-component MDN).
        /// </summary>
        RewriteWithAi = 2,

        /// <summary>
        /// Zitnick's "Token Means" (Microsoft Research, SIGGRAPH 2013).
        /// </summary>
        TokenMeans = 3,

        /// <summary>
        /// Method #3: Single-Line Stroke Fonts + Typographic Baseline/x-Height Anchoring + DTW Alignment.
        /// </summary>
        DtwFontMorph = 4,

        /// <summary>
        /// Method #4: GPU-trained Coordinate-Displacement Denoising 1D U-Net + Bottleneck Self-Attention (ONNX).
        /// Single forward pass (&lt; 8 ms CPU, zero OCR): P_out = P_raw + alpha * f_ONNX(P_raw).
        /// </summary>
        OnnxDenoiser = 5
    }

    public sealed record BeautifyOptions(
        double Strength = 0.80,
        string FontStyle = HandwritingVectorFonts.FontNaturalScript,
        HandwritingStyleProfile? StyleProfile = null,
        BeautifyMode Mode = BeautifyMode.OnnxDenoiser,
        bool UseStylePriming = true,
        int VariationSeed = 42,
        TokenMeansBank? TokenBank = null,
        IReadOnlyList<InkStroke>? PageContextStrokes = null,
        IReadOnlyList<AnalyzedInkLine>? AnalyzedLines = null,
        bool PreserveUserSlant = false);

    public sealed record BeautifyResult(
        List<InkStroke> StrokesToRemove,
        List<InkStroke> StrokesToAdd,
        List<BeautifiedStrokeChange> InPlaceChanges)
    {
        public bool HasAnyChange => StrokesToRemove.Count > 0 || StrokesToAdd.Count > 0 || InPlaceChanges.Count > 0;
    }

    /// <summary>
    /// Filters freehand pen strokes down to ONLY recognized text, numbers, math expressions,
    /// and horizontal underlines directly beneath recognized text — ignoring random scribbles,
    /// freehand forms, doodles, and standalone random lines.
    /// </summary>
    public static List<InkStroke> FilterToRecognizedWritingAndUnderlines(
        IReadOnlyList<InkStroke> penStrokes,
        IReadOnlyList<RecognizedHandwritingWord>? recognizedWords)
    {
        if (penStrokes.Count == 0 || recognizedWords == null || recognizedWords.Count == 0)
        {
            return [];
        }

        const string mathChars = "=+-*/<>()[]{}%^±×÷√π∑∫≈≠≤≥.,:;?!";
        var eligibleById = penStrokes
            .Where(s => s.Tool == InkToolKind.Pen && !s.IsShape && s.Points.Count >= 2)
            .ToDictionary(s => s.Id, StringComparer.Ordinal);

        var allowedIds = new HashSet<string>(StringComparer.Ordinal);
        var validWordBounds = new List<WorldRect>();

        foreach (var word in recognizedWords)
        {
            string trimmed = word.Text?.Trim() ?? string.Empty;
            if (trimmed.Length == 0) continue;

            // Must contain at least one letter, digit, or math operator
            bool hasValidContent = trimmed.Any(c => char.IsLetterOrDigit(c) || mathChars.Contains(c));
            if (!hasValidContent) continue;

            var wordStrokes = word.Strokes
                .Where(s => eligibleById.ContainsKey(s.Id))
                .ToList();
            if (wordStrokes.Count == 0) continue;

            // Reject giant standalone doodles/scribbles misrecognized as 1-2 chars
            if (trimmed.Length <= 2 && wordStrokes.Count == 1)
            {
                var sb = wordStrokes[0].Bounds;
                if (sb.Height > 180.0 || sb.Width > 260.0) continue;
            }

            // Reject a single standalone long horizontal/vertical random line misrecognized as '-' / '_' / 'l' / '1'
            if (trimmed.Length == 1 && trimmed[0] is '-' or '_' or '—' or '–' or '|' or '/' or '\\' && wordStrokes.Count == 1)
            {
                var sb = wordStrokes[0].Bounds;
                if (Math.Max(sb.Width, sb.Height) > 95.0) continue;
            }

            foreach (var s in wordStrokes)
            {
                allowedIds.Add(s.Id);
            }

            double minX = wordStrokes.Min(s => s.Bounds.Left);
            double minY = wordStrokes.Min(s => s.Bounds.Top);
            double maxX = wordStrokes.Max(s => s.Bounds.Right);
            double maxY = wordStrokes.Max(s => s.Bounds.Bottom);
            validWordBounds.Add(new WorldRect(minX, minY, maxX, maxY));
        }

        if (allowedIds.Count == 0)
        {
            return [];
        }

        // Also include horizontal underlines directly beneath any recognized word!
        foreach (var s in eligibleById.Values)
        {
            if (allowedIds.Contains(s.Id)) continue;
            var b = s.Bounds;
            if (b.Width < 22.0 || b.Height > Math.Max(16.0, b.Width * 0.22)) continue;

            double arcLen = 0.0;
            for (int i = 1; i < s.Points.Count; i++)
            {
                double dx = s.Points[i].X - s.Points[i - 1].X;
                double dy = s.Points[i].Y - s.Points[i - 1].Y;
                arcLen += Math.Sqrt((dx * dx) + (dy * dy));
            }
            if (arcLen < 1e-3) continue;
            double chordLen = Math.Sqrt(
                Math.Pow(s.Points[^1].X - s.Points[0].X, 2) +
                Math.Pow(s.Points[^1].Y - s.Points[0].Y, 2));
            if (chordLen / arcLen < 0.78) continue;

            bool isUnderlineOfWord = validWordBounds.Any(wb =>
            {
                double overlap = Math.Min(b.Right, wb.Right + 10.0) - Math.Max(b.Left, wb.Left - 10.0);
                double minNeeded = Math.Min(b.Width, Math.Max(16.0, wb.Width)) * 0.40;
                return overlap >= minNeeded &&
                       b.Top >= wb.Top + (wb.Height * 0.50) &&
                       b.Top <= wb.Bottom + 36.0;
            });

            if (isUnderlineOfWord)
            {
                allowedIds.Add(s.Id);
            }
        }

        return penStrokes.Where(s => allowedIds.Contains(s.Id)).ToList();
    }

    /// <summary>
    /// Smart handwriting beautification with continuous, jump-free strength [0.0..1.0].
    /// Strictly ignores markers (<see cref="InkToolKind.Highlighter"/>) and drawn shapes (<see cref="InkStroke.IsShape"/>).
    /// </summary>
    public static BeautifyResult BeautifySmart(
        IReadOnlyList<InkStroke> strokes,
        IReadOnlyList<RecognizedHandwritingWord>? recognizedWords,
        BeautifyOptions options)
    {
        double strength = Math.Clamp(options.Strength, 0.0, 1.0);
        if (strength <= 0.01 || strokes.Count == 0)
        {
            return new BeautifyResult([], [], []);
        }

        // Strictly filter out markers (Highlighter) and drawn shapes!
        var eligiblePenStrokes = strokes
            .Where(s => s.Tool == InkToolKind.Pen && !s.IsShape && s.Points.Count > 0)
            .ToList();
        if (eligiblePenStrokes.Count == 0)
        {
            return new BeautifyResult([], [], []);
        }

        var strokesToRemove = new List<InkStroke>();
        var strokesToAdd = new List<InkStroke>();
        var inPlaceChanges = new List<BeautifiedStrokeChange>();
        var rewrittenIds = new HashSet<string>(StringComparer.Ordinal);

        if (options.Mode == BeautifyMode.OnnxDenoiser && OnnxHandwritingDenoiser.IsAvailable)
        {
            var denoised = OnnxHandwritingDenoiser.DenoiseStrokes(
                eligiblePenStrokes,
                strength,
                options.AnalyzedLines,
                options.PreserveUserSlant);
            return new BeautifyResult([], [], denoised);
        }

        if (options.Mode == BeautifyMode.DtwFontMorph)
        {
            return DtwFontMorpher.BeautifyWithDtw(
                eligiblePenStrokes,
                recognizedWords,
                strength,
                options.FontStyle,
                options.StyleProfile);
        }

        if (options.Mode == BeautifyMode.TokenMeans)
        {
            var bank = options.TokenBank ?? new TokenMeansBank();
            var tmChanges = bank.BeautifyStrokes(eligiblePenStrokes, strength, options.PageContextStrokes);
            return new BeautifyResult([], [], tmChanges);
        }

        if (options.Mode == BeautifyMode.RewriteWithAi &&
            recognizedWords != null &&
            recognizedWords.Count > 0 &&
            OnnxHandwritingSynthesizer.IsAvailable)
        {
            var eligibleSet = new HashSet<string>(eligiblePenStrokes.Select(s => s.Id), StringComparer.Ordinal);
            var validWords = new List<(RecognizedHandwritingWord Word, List<InkStroke> Strokes, WorldRect Bounds)>();

            foreach (var word in recognizedWords)
            {
                if (string.IsNullOrWhiteSpace(word.Text)) continue;
                var wStrokes = word.Strokes
                    .Where(s => eligibleSet.Contains(s.Id) && !rewrittenIds.Contains(s.Id))
                    .ToList();
                if (wStrokes.Count == 0) continue;

                double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
                double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
                foreach (var s in wStrokes)
                {
                    var b = s.Bounds;
                    if (b.Left < minX) minX = b.Left;
                    if (b.Top < minY) minY = b.Top;
                    if (b.Right > maxX) maxX = b.Right;
                    if (b.Bottom > maxY) maxY = b.Bottom;
                }
                var wb = minX < maxX && minY < maxY ? new WorldRect(minX, minY, maxX, maxY) : word.BoundsWorld;
                validWords.Add((word, wStrokes, wb));
            }

            // Cluster recognized words into natural horizontal lines (the LSTM produces much smoother,
            // more connected handwriting across a full line/phrase than isolated single words).
            var wordLines = ClusterWordsIntoLines(validWords);
            int lineSeed = options.VariationSeed;

            foreach (var line in wordLines)
            {
                // Split very long lines into chunks of ~36 chars at word boundaries so LSTM attention stays crisp
                var chunks = SplitLineIntoChunks(line, maxChars: 36);
                foreach (var chunk in chunks)
                {
                    string lineText = string.Join(" ", chunk.Select(w => w.Word.Text.Trim()));
                    var lineStrokes = chunk.SelectMany(w => w.Strokes).Distinct().ToList();
                    if (lineStrokes.Count == 0) continue;

                    uint colorArgb = lineStrokes[0].ColorArgb;
                    double avgWidth = lineStrokes.Average(s => s.BaseWidth);
                    double minX = chunk.Min(w => w.Bounds.Left);
                    double minY = chunk.Min(w => w.Bounds.Top);
                    double maxX = chunk.Max(w => w.Bounds.Right);
                    double maxY = chunk.Max(w => w.Bounds.Bottom);
                    var lineBounds = new WorldRect(minX, minY, maxX, maxY);

                    var synthesized = OnnxHandwritingSynthesizer.SynthesizeLine(
                        lineText,
                        lineBounds,
                        colorArgb,
                        avgWidth,
                        neatness: strength,
                        styleProfile: options.StyleProfile,
                        useStylePriming: options.UseStylePriming,
                        seed: lineSeed++);

                    if (synthesized.Count > 0)
                    {
                        foreach (var orig in lineStrokes)
                        {
                            if (rewrittenIds.Add(orig.Id))
                            {
                                strokesToRemove.Add(orig);
                            }
                        }
                        strokesToAdd.AddRange(synthesized);
                    }
                }
            }
        }
        else if (options.Mode == BeautifyMode.RewriteInFont && recognizedWords != null && recognizedWords.Count > 0)
        {
            var eligibleSet = new HashSet<string>(eligiblePenStrokes.Select(s => s.Id), StringComparer.Ordinal);

            foreach (var word in recognizedWords)
            {
                if (string.IsNullOrWhiteSpace(word.Text)) continue;
                var wordPenStrokes = word.Strokes
                    .Where(s => eligibleSet.Contains(s.Id) && !rewrittenIds.Contains(s.Id))
                    .ToList();
                if (wordPenStrokes.Count == 0) continue;

                uint colorArgb = wordPenStrokes[0].ColorArgb;
                double avgWidth = wordPenStrokes.Average(s => s.BaseWidth);

                double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
                double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
                foreach (var s in wordPenStrokes)
                {
                    var b = s.Bounds;
                    if (b.Left < minX) minX = b.Left;
                    if (b.Top < minY) minY = b.Top;
                    if (b.Right > maxX) maxX = b.Right;
                    if (b.Bottom > maxY) maxY = b.Bottom;
                }
                var wordBounds = minX < maxX && minY < maxY
                    ? new WorldRect(minX, minY, maxX, maxY)
                    : word.BoundsWorld;

                var synthesized = HandwritingVectorFonts.SynthesizeWordStrokes(
                    word.Text.Trim(),
                    wordBounds,
                    colorArgb,
                    avgWidth,
                    options.FontStyle,
                    fontPurity: strength,
                    options.StyleProfile);

                if (synthesized.Count > 0)
                {
                    foreach (var orig in wordPenStrokes)
                    {
                        rewrittenIds.Add(orig.Id);
                        strokesToRemove.Add(orig);
                    }
                    strokesToAdd.AddRange(synthesized);
                }
            }
        }

        // Remaining pen strokes (all strokes in RefineHandwriting mode, or unrecognized drawings in RewriteInFont mode):
        // continuous, jump-free loop-preserving Taubin refinement scaled directly by strength [0..1]!
        var remaining = eligiblePenStrokes
            .Where(s => !rewrittenIds.Contains(s.Id))
            .ToList();

        if (remaining.Count > 0)
        {
            var refined = BeautifyStrokes(remaining, strength);
            inPlaceChanges.AddRange(refined);
        }

        return new BeautifyResult(strokesToRemove, strokesToAdd, inPlaceChanges);
    }

    private static List<List<(RecognizedHandwritingWord Word, List<InkStroke> Strokes, WorldRect Bounds)>> ClusterWordsIntoLines(
        List<(RecognizedHandwritingWord Word, List<InkStroke> Strokes, WorldRect Bounds)> words)
    {
        var sorted = words.OrderBy(w => w.Bounds.CenterY).ToList();
        var lines = new List<List<(RecognizedHandwritingWord Word, List<InkStroke> Strokes, WorldRect Bounds)>>();

        foreach (var item in sorted)
        {
            double h = Math.Max(14.0, item.Bounds.Height);
            List<(RecognizedHandwritingWord Word, List<InkStroke> Strokes, WorldRect Bounds)>? bestLine = null;
            double bestDist = double.PositiveInfinity;

            foreach (var line in lines)
            {
                double lineCy = line.Average(x => x.Bounds.CenterY);
                double lineH = Math.Max(h, line.Average(x => x.Bounds.Height));
                double dy = Math.Abs(item.Bounds.CenterY - lineCy);
                if (dy <= lineH * 0.78 && dy < bestDist)
                {
                    bestDist = dy;
                    bestLine = line;
                }
            }

            if (bestLine != null) bestLine.Add(item);
            else lines.Add([item]);
        }

        foreach (var line in lines)
        {
            line.Sort((a, b) => a.Bounds.Left.CompareTo(b.Bounds.Left));
        }
        lines.Sort((a, b) => a.Average(x => x.Bounds.CenterY).CompareTo(b.Average(x => x.Bounds.CenterY)));
        return lines;
    }

    private static List<List<(RecognizedHandwritingWord Word, List<InkStroke> Strokes, WorldRect Bounds)>> SplitLineIntoChunks(
        List<(RecognizedHandwritingWord Word, List<InkStroke> Strokes, WorldRect Bounds)> line,
        int maxChars)
    {
        var chunks = new List<List<(RecognizedHandwritingWord Word, List<InkStroke> Strokes, WorldRect Bounds)>>();
        var current = new List<(RecognizedHandwritingWord Word, List<InkStroke> Strokes, WorldRect Bounds)>();
        int currentChars = 0;

        foreach (var item in line)
        {
            int wLen = item.Word.Text.Trim().Length;
            if (current.Count > 0 && currentChars + 1 + wLen > maxChars)
            {
                chunks.Add(current);
                current = [];
                currentChars = 0;
            }
            current.Add(item);
            currentChars += (current.Count > 1 ? 1 : 0) + wLen;
        }
        if (current.Count > 0) chunks.Add(current);
        return chunks;
    }

    private static List<InkPoint> BlendPointSequences(List<InkPoint> a, List<InkPoint> b, double t)
    {
        if (a.Count == 0) return [.. b];
        if (b.Count == 0) return [.. a];
        if (a.Count == 1 && b.Count == 1)
        {
            return [LerpPoint(a[0], b[0], t)];
        }

        int count = b.Count;
        var outPts = new List<InkPoint>(count);
        for (int i = 0; i < count; i++)
        {
            double u = count <= 1 ? 0.0 : (double)i / (count - 1);
            var pa = SampleAlongPolyline(a, u);
            outPts.Add(LerpPoint(pa, b[i], t));
        }
        return outPts;
    }

    private static InkPoint SampleAlongPolyline(List<InkPoint> pts, double u)
    {
        if (pts.Count == 1 || u <= 0.0) return pts[0];
        if (u >= 1.0) return pts[^1];
        double fIdx = u * (pts.Count - 1);
        int i0 = Math.Clamp((int)Math.Floor(fIdx), 0, pts.Count - 2);
        double frac = fIdx - i0;
        return LerpPoint(pts[i0], pts[i0 + 1], frac);
    }

    private static InkPoint LerpPoint(InkPoint a, InkPoint b, double t) => new(
        a.X + ((b.X - a.X) * t),
        a.Y + ((b.Y - a.Y) * t),
        (float)(a.Pressure + ((b.Pressure - a.Pressure) * t)));

    private sealed class WorkingStroke
    {
        public required InkStroke Original { get; init; }
        public required List<InkPoint> OriginalPoints { get; init; }
        public required List<InkPoint> Points { get; set; }
        public WorldRect RawBounds { get; set; }

        public void RefreshRawBounds()
        {
            if (Points.Count == 0)
            {
                RawBounds = new WorldRect(0, 0, 0, 0);
                return;
            }
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
            for (int i = 0; i < Points.Count; i++)
            {
                var p = Points[i];
                if (p.X < minX) minX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.X > maxX) maxX = p.X;
                if (p.Y > maxY) maxY = p.Y;
            }
            RawBounds = new WorldRect(minX, minY, maxX, maxY);
        }
    }

    public static List<BeautifiedStrokeChange> BeautifyStrokes(IReadOnlyList<InkStroke> strokes, double strength = 1.0)
    {
        var changes = new List<BeautifiedStrokeChange>();
        double sFactor = Math.Clamp(strength, 0.0, 1.0);
        if (strokes.Count == 0 || sFactor <= 0.01) return changes;

        var penWorking = new List<WorkingStroke>();

        foreach (var s in strokes)
        {
            // Strictly ignore markers (Highlighter) and drawn shapes!
            if (s.IsShape || s.Tool != InkToolKind.Pen || s.Points.Count == 0) continue;
            var ws = new WorkingStroke
            {
                Original = s,
                OriginalPoints = [.. s.Points],
                Points = [.. s.Points]
            };
            ws.RefreshRawBounds();
            penWorking.Add(ws);
        }

        // 1. Cluster pen strokes into horizontal writing lines
        var lines = ClusterIntoLines(penWorking, out double globalMedianH);

        foreach (var line in lines)
        {
            // 1a. Level overall line baseline tilt
            LevelLineBaseline(line);

            // 1b. Group into character glyphs, snap drifting letters to shared baseline,
            //     harmonize slant and gently regularize letter heights
            AlignAndRegularizeLineGlyphs(line);
        }

        // 2. Smooth each pen stroke's geometry with loop-preserving Taubin λ|μ filter & smooth pressure
        double targetStep = Math.Clamp(globalMedianH * 0.085, 1.6, 3.0);
        int taubinPasses = Math.Max(1, (int)Math.Round(sFactor * 6.0));
        foreach (var ws in penWorking)
        {
            if (ws.Points.Count >= 4)
            {
                var pts = sFactor >= 0.25 ? TrimEndpointHooks(ws.Points) : ws.Points;
                pts = ResampleUniform(pts, targetStep);
                pts = SmoothTaubinCornerPreserving(pts, passes: taubinPasses);
                pts = SmoothPressure(pts);
                // Smoothly blend global transform (baseline/slant/height) by sFactor without squishing loops
                ws.Points = sFactor >= 0.99 ? pts : BlendGeometryPreservingShape(ws.OriginalPoints, pts, sFactor);
            }
            else if (ws.Points.Count >= 2)
            {
                ws.Points = SmoothPressure(ws.Points);
            }

            if (ws.Points.Count >= 1)
            {
                changes.Add(new BeautifiedStrokeChange(ws.Original, ws.OriginalPoints, ws.Points));
            }
        }

        return changes;
    }

    private static List<InkPoint> BlendGeometryPreservingShape(List<InkPoint> orig, List<InkPoint> target, double t)
    {
        if (orig.Count < 2 || target.Count < 2) return target;
        // Resample original to exact same arc-length distribution as target before blending so loops stay in phase!
        var origAligned = ResampleToCount(orig, target.Count);
        var outPts = new List<InkPoint>(target.Count);
        for (int i = 0; i < target.Count; i++)
        {
            outPts.Add(LerpPoint(origAligned[i], target[i], t));
        }
        return outPts;
    }

    private static List<InkPoint> ResampleToCount(List<InkPoint> pts, int count)
    {
        if (count <= 1 || pts.Count == 1) return [pts[0]];
        double totalLen = 0;
        for (int i = 1; i < pts.Count; i++) totalLen += double.Hypot(pts[i].X - pts[i - 1].X, pts[i].Y - pts[i - 1].Y);
        if (totalLen < 1e-4) return Enumerable.Repeat(pts[0], count).ToList();

        double step = totalLen / (count - 1);
        var res = new List<InkPoint>(count) { pts[0] };
        double accum = 0;
        double nextDist = step;
        for (int i = 1; i < pts.Count && res.Count < count - 1; i++)
        {
            var a = pts[i - 1];
            var b = pts[i];
            double seg = double.Hypot(b.X - a.X, b.Y - a.Y);
            if (seg < 1e-6) continue;
            while (accum + seg >= nextDist && res.Count < count - 1)
            {
                double u = (nextDist - accum) / seg;
                res.Add(LerpPoint(a, b, u));
                nextDist += step;
            }
            accum += seg;
        }
        while (res.Count < count) res.Add(pts[^1]);
        return res;
    }

    private static List<List<WorkingStroke>> ClusterIntoLines(
        List<WorkingStroke> penStrokes,
        out double medianHeight)
    {
        var heights = penStrokes
            .Select(s => s.RawBounds.Height)
            .Where(h => h > 4.0)
            .OrderBy(h => h)
            .ToList();
        medianHeight = heights.Count > 0 ? heights[heights.Count / 2] : 22.0;

        if (penStrokes.Count == 0) return [];
        if (penStrokes.Count == 1) return [[penStrokes[0]]];

        double lineMergeTol = Math.Clamp(medianHeight * 1.15, 16.0, 58.0);
        var sorted = penStrokes.OrderBy(s => s.RawBounds.CenterY).ToList();
        var lines = new List<List<WorkingStroke>>();

        foreach (var s in sorted)
        {
            var b = s.RawBounds;
            List<WorkingStroke>? bestLine = null;
            double bestDist = double.PositiveInfinity;

            foreach (var line in lines)
            {
                double lineCy = line.Average(k => k.RawBounds.CenterY);
                double lineTop = line.Min(k => k.RawBounds.Top);
                double lineBot = line.Max(k => k.RawBounds.Bottom);
                bool overlapsY = b.Top <= lineBot + 5.0 && b.Bottom >= lineTop - 5.0;
                double dist = Math.Abs(b.CenterY - lineCy);

                if ((overlapsY || dist <= lineMergeTol) && dist < bestDist)
                {
                    bestDist = dist;
                    bestLine = line;
                }
            }

            if (bestLine == null)
            {
                lines.Add([s]);
            }
            else
            {
                bestLine.Add(s);
            }
        }

        return lines;
    }

    private static void LevelLineBaseline(List<WorkingStroke> line)
    {
        if (line.Count == 0) return;

        double minX = line.Min(s => s.RawBounds.Left);
        double maxX = line.Max(s => s.RawBounds.Right);
        if (maxX - minX < 36.0) return;

        // Fit weighted least-squares line using stroke bottoms (or point samples for single long cursive strokes)
        double meanX, meanY, sxx = 0, sxy = 0;

        if (line.Count == 1)
        {
            var pts = line[0].Points;
            if (pts.Count < 8) return;
            meanX = pts.Average(p => p.X);
            meanY = pts.Average(p => p.Y);
            foreach (var p in pts)
            {
                double dx = p.X - meanX;
                double dy = p.Y - meanY;
                sxx += dx * dx;
                sxy += dx * dy;
            }
        }
        else
        {
            var bodyStrokes = line.Where(s => s.RawBounds.Height >= 4.0 || s.RawBounds.Width >= 8.0).ToList();
            if (bodyStrokes.Count < 2) return;

            meanX = bodyStrokes.Average(s => s.RawBounds.CenterX);
            meanY = bodyStrokes.Average(s => s.RawBounds.Bottom);

            foreach (var s in bodyStrokes)
            {
                double dx = s.RawBounds.CenterX - meanX;
                double dy = s.RawBounds.Bottom - meanY;
                double w = Math.Max(4.0, s.RawBounds.Width + s.RawBounds.Height * 0.5);
                sxx += w * dx * dx;
                sxy += w * dx * dy;
            }
        }

        if (sxx < 1e-3) return;

        double angle = Math.Atan2(sxy, sxx);
        const double maxCorrectionRad = 22.0 * Math.PI / 180.0;
        if (Math.Abs(angle) < 0.004 || Math.Abs(angle) > maxCorrectionRad) return;

        foreach (var s in line)
        {
            s.Points = RotatePointsAround(s.Points, meanX, meanY, -angle);
            s.RefreshRawBounds();
        }
    }

    private static void AlignAndRegularizeLineGlyphs(List<WorkingStroke> line)
    {
        if (line.Count < 3) return;

        // Group horizontally overlapping/adjacent strokes into character glyphs
        // so multi-stroke letters (t, i, E, H, A, k) stay fused together!
        var ordered = line.OrderBy(s => s.RawBounds.Left).ToList();
        var glyphs = new List<List<WorkingStroke>>();

        foreach (var s in ordered)
        {
            if (glyphs.Count == 0)
            {
                glyphs.Add([s]);
                continue;
            }

            var prevGlyph = glyphs[^1];
            double prevRight = prevGlyph.Max(k => k.RawBounds.Right);
            double prevLeft = prevGlyph.Min(k => k.RawBounds.Left);
            double overlap = Math.Min(prevRight, s.RawBounds.Right) - Math.Max(prevLeft, s.RawBounds.Left);
            double minW = Math.Max(2.0, Math.Min(prevRight - prevLeft, s.RawBounds.Width));

            bool isDotOrAccent = s.RawBounds.Height < 7.0 && s.RawBounds.Width < 10.0;
            bool overlapsHorizontally = overlap > -1.5 && (overlap / minW >= 0.18 || isDotOrAccent);

            if (overlapsHorizontally)
            {
                prevGlyph.Add(s);
            }
            else
            {
                glyphs.Add([s]);
            }
        }

        if (glyphs.Count < 3) return;

        // Compute glyph bounds & line baseline / median height
        var glyphBounds = glyphs.Select(ComputeGroupBounds).ToList();
        var bodyHeights = glyphBounds
            .Select(b => b.Height)
            .Where(h => h > 6.0)
            .OrderBy(h => h)
            .ToList();
        if (bodyHeights.Count < 2) return;

        double medianH = bodyHeights[bodyHeights.Count / 2];
        var bottoms = glyphBounds
            .Where(b => b.Height >= medianH * 0.45)
            .Select(b => b.Bottom)
            .OrderBy(y => y)
            .ToList();
        if (bottoms.Count < 2) return;

        // Median bottom of normal-height characters is the line's baseline
        double baselineY = bottoms[bottoms.Count / 2];

        // Estimate the line's dominant slant angle from near-vertical segments
        double lineSlantTan = EstimateSlantTan(line);

        for (int g = 0; g < glyphs.Count; g++)
        {
            var glyph = glyphs[g];
            var gb = glyphBounds[g];

            // Skip tiny standalone punctuation (periods, commas, hyphens)
            if (gb.Height < medianH * 0.35 && gb.Width < medianH * 0.5) continue;

            // 1) Crisp baseline snapping: pull vertically-drifting characters cleanly onto the shared baseline
            //    (avoid pulling deep descenders like g/j/p/q/y upward)
            double bottomDelta = baselineY - gb.Bottom;
            double shiftY = 0.0;
            if (bottomDelta > -medianH * 0.25 && bottomDelta < medianH * 0.55)
            {
                shiftY = bottomDelta * 0.94;
            }

            // 2) Clear height regularization for mid-zone letters
            double scaleY = 1.0;
            if (gb.Height >= medianH * 0.58 && gb.Height <= medianH * 1.48)
            {
                double targetH = gb.Height + ((medianH - gb.Height) * 0.65);
                scaleY = Math.Clamp(targetH / Math.Max(1.0, gb.Height), 0.72, 1.35);
            }

            // 3) Strong slant harmonization across every letter in the line
            double glyphSlantTan = EstimateSlantTan(glyph);
            double slantDiff = lineSlantTan - glyphSlantTan;
            double shearX = Math.Abs(slantDiff) > 0.04 && Math.Abs(slantDiff) < 0.60
                ? slantDiff * 0.85
                : 0.0;

            if (Math.Abs(shiftY) < 0.15 && Math.Abs(scaleY - 1.0) < 0.01 && Math.Abs(shearX) < 0.01)
            {
                continue;
            }

            double anchorY = gb.Bottom;
            foreach (var s in glyph)
            {
                var updated = new List<InkPoint>(s.Points.Count);
                for (int i = 0; i < s.Points.Count; i++)
                {
                    var p = s.Points[i];
                    double relY = p.Y - anchorY; // negative above baseline
                    double ny = anchorY + (relY * scaleY) + shiftY;
                    double nx = p.X - (relY * shearX);
                    updated.Add(new InkPoint(Math.Max(0.0, nx), Math.Max(0.0, ny), p.Pressure));
                }
                s.Points = updated;
                s.RefreshRawBounds();
            }
        }
    }

    private static WorldRect ComputeGroupBounds(List<WorkingStroke> strokes)
    {
        double l = double.PositiveInfinity, t = double.PositiveInfinity;
        double r = double.NegativeInfinity, b = double.NegativeInfinity;
        foreach (var s in strokes)
        {
            var sb = s.RawBounds;
            if (sb.Left < l) l = sb.Left;
            if (sb.Top < t) t = sb.Top;
            if (sb.Right > r) r = sb.Right;
            if (sb.Bottom > b) b = sb.Bottom;
        }
        return new WorldRect(l, t, r, b);
    }

    private static double EstimateSlantTan(List<WorkingStroke> strokes)
    {
        var tans = new List<double>();
        foreach (var s in strokes)
        {
            var pts = s.Points;
            for (int i = 1; i < pts.Count; i++)
            {
                double dx = pts[i].X - pts[i - 1].X;
                double dy = pts[i].Y - pts[i - 1].Y;
                double absDy = Math.Abs(dy);
                if (absDy < 1.5 || absDy < Math.Abs(dx) * 1.15) continue;

                // Normalize direction downward (dy > 0); positive tan = forward italic slant (top leans right)
                double normDx = dy > 0 ? -dx : dx;
                double tan = Math.Clamp(normDx / absDy, -0.45, 0.45);
                tans.Add(tan);
            }
        }

        if (tans.Count < 3) return 0.0;
        tans.Sort();
        return tans[tans.Count / 2];
    }

    private static List<InkPoint> RotatePointsAround(IReadOnlyList<InkPoint> pts, double cx, double cy, double rad)
    {
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        var outPts = new List<InkPoint>(pts.Count);
        for (int i = 0; i < pts.Count; i++)
        {
            var p = pts[i];
            double dx = p.X - cx;
            double dy = p.Y - cy;
            double nx = Math.Max(0.0, cx + (dx * cos) - (dy * sin));
            double ny = Math.Max(0.0, cy + (dx * sin) + (dy * cos));
            outPts.Add(new InkPoint(nx, ny, p.Pressure));
        }
        return outPts;
    }

    private static List<InkPoint> TrimEndpointHooks(List<InkPoint> pts)
    {
        if (pts.Count < 6) return pts;
        int start = 0;
        int end = pts.Count - 1;

        if (IsMicroHook(pts[0], pts[1], pts[2])) start = 1;
        if (end - start >= 4 && IsMicroHook(pts[end], pts[end - 1], pts[end - 2])) end--;

        return start == 0 && end == pts.Count - 1 ? pts : pts.GetRange(start, end - start + 1);
    }

    private static bool IsMicroHook(InkPoint tip, InkPoint mid, InkPoint next)
    {
        double ax = mid.X - tip.X, ay = mid.Y - tip.Y;
        double bx = next.X - mid.X, by = next.Y - mid.Y;
        double la = double.Hypot(ax, ay);
        double lb = double.Hypot(bx, by);
        if (la < 0.01 || la > 4.5 || lb < 1.2) return false;
        double cos = ((ax * bx) + (ay * by)) / (la * lb);
        return cos < -0.38; // > ~112 degree reversal
    }

    private static List<InkPoint> ResampleUniform(IReadOnlyList<InkPoint> pts, double targetStep)
    {
        if (pts.Count < 3) return [.. pts];

        double totalLen = 0;
        for (int i = 1; i < pts.Count; i++)
        {
            totalLen += double.Hypot(pts[i].X - pts[i - 1].X, pts[i].Y - pts[i - 1].Y);
        }
        if (totalLen < targetStep * 1.5) return [.. pts];

        int segments = Math.Clamp((int)Math.Round(totalLen / targetStep), 2, 1600);
        double step = totalLen / segments;
        var res = new List<InkPoint>(segments + 1) { pts[0] };

        double accum = 0;
        double nextDist = step;
        for (int i = 1; i < pts.Count && res.Count < segments; i++)
        {
            var a = pts[i - 1];
            var b = pts[i];
            double segLen = double.Hypot(b.X - a.X, b.Y - a.Y);
            if (segLen < 1e-6) continue;

            while (accum + segLen >= nextDist && res.Count < segments)
            {
                double t = (nextDist - accum) / segLen;
                res.Add(new InkPoint(
                    a.X + ((b.X - a.X) * t),
                    a.Y + ((b.Y - a.Y) * t),
                    (float)(a.Pressure + ((b.Pressure - a.Pressure) * t))));
                nextDist += step;
            }
            accum += segLen;
        }
        res.Add(pts[^1]);
        return res;
    }

    /// <summary>
    /// Corner-preserving Taubin λ|μ smoothing: removes hand jitter while preserving loop radius/volume
    /// so tight letter loops like 'e', 'o', 'a', 'g' never squish or collapse inward.
    /// </summary>
    private static List<InkPoint> SmoothTaubinCornerPreserving(List<InkPoint> pts, int passes)
    {
        if (pts.Count < 4) return pts;

        var cur = pts;
        for (int pass = 0; pass < passes; pass++)
        {
            // Positive smoothing pass (+λ) removes high-frequency hand wobble
            cur = TaubinStep(cur, factor: 0.52);
            // Gentle negative pass (-μ) restores round loop volume ('e'/'o'/'a') without amplifying zig-zag jitter
            cur = TaubinStep(cur, factor: -0.26);
        }
        return cur;
    }

    private static List<InkPoint> TaubinStep(List<InkPoint> cur, double factor)
    {
        var next = new List<InkPoint>(cur.Count) { cur[0] };
        for (int i = 1; i < cur.Count - 1; i++)
        {
            var p = cur[i];
            var pPrev = cur[i - 1];
            var pNext = cur[i + 1];

            // Preserve real letter corners (like 'v', 'k', 'M', 'A') while smoothing small hand jitter (perpDeflect <= 3.2)
            int chord = Math.Min(4, Math.Min(i, cur.Count - 1 - i));
            var back = cur[i - chord];
            var fwd = cur[i + chord];
            double v1x = p.X - back.X, v1y = p.Y - back.Y;
            double v2x = fwd.X - p.X, v2y = fwd.Y - p.Y;
            double l1 = double.Hypot(v1x, v1y);
            double l2 = double.Hypot(v2x, v2y);

            double chX = fwd.X - back.X, chY = fwd.Y - back.Y;
            double chLen = double.Hypot(chX, chY);
            double perpDeflect = chLen > 1e-4
                ? Math.Abs(((p.X - back.X) * chY) - ((p.Y - back.Y) * chX)) / chLen
                : l1;

            double weight = 1.0;
            if (chord >= 2 && l1 > 2.8 && l2 > 2.8 && perpDeflect > 3.2)
            {
                double cos = Math.Clamp(((v1x * v2x) + (v1y * v2y)) / (l1 * l2), -1.0, 1.0);
                if (cos < 0.36) weight = 0.08;
                else if (cos < 0.72) weight = 0.45;
            }

            double lapX = (0.5 * (pPrev.X + pNext.X)) - p.X;
            double lapY = (0.5 * (pPrev.Y + pNext.Y)) - p.Y;

            next.Add(new InkPoint(
                p.X + (lapX * factor * weight),
                p.Y + (lapY * factor * weight),
                p.Pressure));
        }
        next.Add(cur[^1]);
        return next;
    }

    private static List<InkPoint> SmoothPressure(List<InkPoint> pts)
    {
        if (pts.Count < 3) return pts;
        var res = new List<InkPoint>(pts.Count);
        for (int i = 0; i < pts.Count; i++)
        {
            int i0 = Math.Max(0, i - 3);
            int i1 = Math.Min(pts.Count - 1, i + 3);
            float sum = 0;
            int cnt = 0;
            for (int k = i0; k <= i1; k++)
            {
                sum += pts[k].Pressure;
                cnt++;
            }
            float avgP = sum / Math.Max(1, cnt);
            float neatP = Math.Clamp((avgP * 0.65f) + (0.54f * 0.35f), 0.28f, 0.88f);
            res.Add(new InkPoint(pts[i].X, pts[i].Y, neatP));
        }
        return res;
    }
}
