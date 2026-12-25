using BetterNotes.Core.Models;

namespace BetterNotes.Core.Canvas;

/// <summary>
/// Method #3: Single-Line Stroke Fonts + Typographic Anchoring + Locally-Normalized Hungarian &amp; DTW Alignment.
///
/// Key guarantees:
/// 1. Underlines, strikethroughs, and structural bars are detected and separated BEFORE word morphing
///    so they stay intact (and straighten cleanly into crisp horizontal lines instead of vanishing into letters).
/// 2. Diacritics (i-dots, t-bars, umlauts) are separated from main letter bodies and matched only to nearby diacritics.
/// 3. Main strokes are matched/sliced strictly by horizontal X-overlap so parts of one character NEVER morph into another character.
/// 4. Direction checks, cyclic loop start-point rotation (for closed loops like 'o', '0', 'a'), and DTW alignment
///    all run in locally normalized [0..1]x[0..1] box coordinates so top ALWAYS aligns to top and bottom ALWAYS aligns to bottom.
/// </summary>
public static class DtwFontMorpher
{
    private const int ResampleN = 44;

    public static HandwritingBeautifier.BeautifyResult BeautifyWithDtw(
        IReadOnlyList<InkStroke> eligiblePenStrokes,
        IReadOnlyList<RecognizedHandwritingWord>? recognizedWords,
        double strength,
        string fontStyle,
        HandwritingStyleProfile? styleProfile)
    {
        double alpha = Math.Clamp(strength, 0.0, 1.0);
        if (alpha <= 0.005 || eligiblePenStrokes.Count == 0)
        {
            return new HandwritingBeautifier.BeautifyResult([], [], []);
        }

        var strokesToRemove = new List<InkStroke>();
        var strokesToAdd = new List<InkStroke>();
        var inPlaceChanges = new List<HandwritingBeautifier.BeautifiedStrokeChange>();
        var handledIds = new HashSet<string>(StringComparer.Ordinal);

        if (recognizedWords != null && recognizedWords.Count > 0)
        {
            var eligibleSet = new HashSet<string>(eligiblePenStrokes.Select(s => s.Id), StringComparer.Ordinal);
            var validWords = new List<(RecognizedHandwritingWord Word, List<InkStroke> Strokes, WorldRect Bounds)>();

            foreach (var word in recognizedWords)
            {
                if (string.IsNullOrWhiteSpace(word.Text)) continue;
                var rawCandidates = word.Strokes
                    .Where(s => eligibleSet.Contains(s.Id) && !handledIds.Contains(s.Id))
                    .ToList();
                if (rawCandidates.Count == 0) continue;

                // Filter out underlines, strikethroughs, and enclosing boxes so they NEVER get swallowed into letters!
                var wordOnlyStrokes = FilterOutDecorationStrokes(rawCandidates, word.Text.Trim());
                if (wordOnlyStrokes.Count == 0) continue;

                var wb = ComputeUnionBounds(wordOnlyStrokes, word.BoundsWorld);
                validWords.Add((word, wordOnlyStrokes, wb));
            }

            // 1. Cluster recognized words into horizontal writing lines and compute shared typographic baseline + scale
            var wordLines = ClusterWordsIntoLines(validWords);
            foreach (var line in wordLines)
            {
                ComputeTypographicLineMetrics(line, out double lineBaselineY, out double lineScale);

                foreach (var (word, rawWordStrokes, wordBounds) in line)
                {
                    string text = word.Text.Trim();
                    uint colorArgb = rawWordStrokes[0].ColorArgb;
                    double avgWidth = rawWordStrokes.Average(s => s.BaseWidth);

                    // Compute typographically anchored target single-line font strokes fitted to wordBounds!
                    var fontStrokes = HandwritingVectorFonts.SynthesizeWordStrokes(
                        text,
                        wordBounds,
                        colorArgb,
                        avgWidth,
                        fontStyle,
                        fontPurity: 0.92,
                        styleProfile,
                        overrideBaselineY: lineBaselineY,
                        overrideScale: lineScale);

                    if (fontStrokes.Count == 0) continue;

                    // At >= 98%, snap cleanly to the crisp single-line font strokes (decorations/underlines remain untouched!)
                    if (alpha >= 0.98)
                    {
                        foreach (var orig in rawWordStrokes)
                        {
                            if (handledIds.Add(orig.Id)) strokesToRemove.Add(orig);
                        }
                        strokesToAdd.AddRange(fontStrokes);
                        continue;
                    }

                    // Otherwise, continuously DTW-morph raw strokes toward the locally X-aligned font strokes!
                    MorphWordStrokes(rawWordStrokes, fontStrokes, lineScale, alpha, handledIds, inPlaceChanges, strokesToRemove, strokesToAdd);
                }
            }
        }

        // 2. Remaining pen strokes (underlines, strikethroughs, '=', standalone 'l', standalone 'o', unrecognized symbols):
        //    Straighten straight lines cleanly (e.g. underlines become crisp flat lines!) and round/close open ovals.
        var remaining = eligiblePenStrokes
            .Where(s => !handledIds.Contains(s.Id))
            .ToList();

        foreach (var s in remaining)
        {
            var newPts = BeautifyUnrecognizedStroke(s.Points, alpha);
            if (newPts != null)
            {
                inPlaceChanges.Add(new HandwritingBeautifier.BeautifiedStrokeChange(
                    s,
                    new List<InkPoint>(s.Points),
                    newPts));
            }
        }

        return new HandwritingBeautifier.BeautifyResult(strokesToRemove, strokesToAdd, inPlaceChanges);
    }

    /// <summary>
    /// Removes underlines, strikethroughs, and enclosing circles/boxes that Windows Ink occasionally bundles
    /// into <see cref="RecognizedHandwritingWord.Strokes"/>, leaving them to be cleanly straightened on their own.
    /// </summary>
    public static List<InkStroke> FilterOutDecorationStrokes(List<InkStroke> wordStrokes, string text)
    {
        if (wordStrokes.Count <= 1) return wordStrokes;

        // If the recognized text itself is just a line/equals symbol, keep all strokes
        if (text.All(c => c is '-' or '_' or '=' or '—' or '–' or '/')) return wordStrokes;

        var kept = new List<InkStroke>(wordStrokes.Count);

        for (int i = 0; i < wordStrokes.Count; i++)
        {
            var s = wordStrokes[i];
            var b = s.Bounds;
            double sw = b.Width;
            double sh = b.Height;
            double arcLen = ComputeArcLength(s.Points);
            double chordLen = s.Points.Count >= 2 ? Dist(s.Points[0].X, s.Points[0].Y, s.Points[^1].X, s.Points[^1].Y) : 0;

            // Compute bounds of all OTHER strokes in this word
            double oMinX = double.PositiveInfinity, oMaxX = double.NegativeInfinity;
            double oMinY = double.PositiveInfinity, oMaxY = double.NegativeInfinity;
            for (int j = 0; j < wordStrokes.Count; j++)
            {
                if (j == i) continue;
                var ob = wordStrokes[j].Bounds;
                if (ob.Left < oMinX) oMinX = ob.Left;
                if (ob.Right > oMaxX) oMaxX = ob.Right;
                if (ob.Top < oMinY) oMinY = ob.Top;
                if (ob.Bottom > oMaxY) oMaxY = ob.Bottom;
            }
            double oW = Math.Max(1.0, oMaxX - oMinX);
            double oH = Math.Max(1.0, oMaxY - oMinY);

            bool isFlatHorizontal =
                sw >= 26.0 &&
                arcLen > 1e-3 &&
                (chordLen / arcLen) >= 0.80 &&
                sh <= Math.Max(14.0, sw * 0.22);

            // Underline: wide horizontal line sitting near or below the bottom of the word
            bool isUnderline =
                isFlatHorizontal &&
                sw >= oW * 0.55 &&
                b.CenterY >= oMinY + (oH * 0.72);

            // Strikethrough: wide horizontal line spanning most of a multi-letter word across its middle
            bool isStrikethrough =
                isFlatHorizontal &&
                text.Length >= 2 &&
                sw >= oW * 0.78 &&
                b.CenterY >= oMinY + (oH * 0.20) &&
                b.CenterY <= oMaxY - (oH * 0.15) &&
                !text.Contains('t') && !text.Contains('T') && !text.Contains('f') && !text.Contains('F');

            // Enclosing circle / box around the word
            bool isEnclosingFrame =
                sw >= oW * 0.95 &&
                sh >= oH * 1.15 &&
                arcLen >= (sw + sh) * 1.65 &&
                chordLen <= Math.Max(sw, sh) * 0.45 &&
                b.Left <= oMinX + 4 && b.Right >= oMaxX - 4 &&
                b.Top <= oMinY + 4 && b.Bottom >= oMaxY - 4;

            if (isUnderline || isStrikethrough || isEnclosingFrame)
            {
                continue;
            }

            kept.Add(s);
        }

        return kept.Count > 0 ? kept : wordStrokes;
    }

    private static void ComputeTypographicLineMetrics(
        List<(RecognizedHandwritingWord Word, List<InkStroke> Strokes, WorldRect Bounds)> line,
        out double sharedBaselineY,
        out double sharedScale)
    {
        var scaleEstimates = new List<double>(line.Count);
        var baselineEstimates = new List<double>(line.Count);

        foreach (var (word, _, b) in line)
        {
            string text = word.Text.Trim();
            bool hasAsc = text.Any(c => char.IsUpper(c) || char.IsDigit(c) || "bdfhkltÄÖÜß!?()[]/".Contains(c));
            bool hasDesc = text.Any(c => "gjpqy,;_()".Contains(c));

            double normTop = hasAsc ? 0.0 : 0.35;
            double normBottom = hasDesc ? 1.32 : 1.00;
            double normSpan = Math.Max(0.55, normBottom - normTop);

            double h = Math.Max(12.0, b.Height);
            double estScale = h / normSpan;
            double estBase = b.Top + ((1.0 - normTop) * estScale);

            scaleEstimates.Add(estScale);
            baselineEstimates.Add(estBase);
        }

        scaleEstimates.Sort();
        baselineEstimates.Sort();
        sharedScale = Math.Clamp(scaleEstimates[scaleEstimates.Count / 2], 14.0, 140.0);
        sharedBaselineY = baselineEstimates[baselineEstimates.Count / 2];
    }

    private static void MorphWordStrokes(
        List<InkStroke> rawStrokes,
        List<InkStroke> fontStrokes,
        double lineScale,
        double alpha,
        HashSet<string> handledIds,
        List<HandwritingBeautifier.BeautifiedStrokeChange> inPlaceChanges,
        List<InkStroke> strokesToRemove,
        List<InkStroke> strokesToAdd)
    {
        // 1. Separate small diacritics (i-dots, j-dots, t-bars, umlauts) from main letter body strokes!
        //    Diacritics must NEVER be matched against letter bodies or vice versa.
        static bool IsDiacritic(InkStroke s, double scale)
        {
            var b = s.Bounds;
            double maxDim = Math.Max(b.Width, b.Height);
            double arc = ComputeArcLength(s.Points);
            return maxDim < scale * 0.42 && arc < scale * 0.95;
        }

        var rawMain = rawStrokes.Where(s => !IsDiacritic(s, lineScale)).OrderBy(s => s.Bounds.Left).ToList();
        var rawDiac = rawStrokes.Where(s => IsDiacritic(s, lineScale)).OrderBy(s => s.Bounds.CenterX).ToList();
        var fontMain = fontStrokes.Where(s => !IsDiacritic(s, lineScale)).OrderBy(s => s.Bounds.Left).ToList();
        var fontDiac = fontStrokes.Where(s => IsDiacritic(s, lineScale)).OrderBy(s => s.Bounds.CenterX).ToList();

        // If every stroke was tiny (e.g. single punctuation), treat all as main
        if (rawMain.Count == 0 || fontMain.Count == 0)
        {
            rawMain = rawStrokes.OrderBy(s => s.Bounds.Left).ToList();
            rawDiac = [];
            fontMain = fontStrokes.OrderBy(s => s.Bounds.Left).ToList();
            fontDiac = [];
        }

        // 2. Match diacritics strictly to nearby diacritics (within 0.85 * lineScale horizontally)
        var usedFontDiac = new HashSet<int>();
        foreach (var rd in rawDiac)
        {
            int bestIdx = -1;
            double bestDist = lineScale * 0.95;
            for (int j = 0; j < fontDiac.Count; j++)
            {
                if (usedFontDiac.Contains(j)) continue;
                double d = Dist(rd.Bounds.CenterX, rd.Bounds.CenterY, fontDiac[j].Bounds.CenterX, fontDiac[j].Bounds.CenterY);
                if (d < bestDist)
                {
                    bestDist = d;
                    bestIdx = j;
                }
            }

            handledIds.Add(rd.Id);
            if (bestIdx >= 0)
            {
                usedFontDiac.Add(bestIdx);
                var morphed = DtwMorphSingleStroke(rd.Points, fontDiac[bestIdx].Points, alpha, out _);
                inPlaceChanges.Add(new HandwritingBeautifier.BeautifiedStrokeChange(rd, new List<InkPoint>(rd.Points), morphed));
            }
            else
            {
                // Keep unmatched diacritic gently refined in place instead of merging into a letter!
                var clean = BeautifyUnrecognizedStroke(rd.Points, alpha);
                if (clean != null)
                {
                    inPlaceChanges.Add(new HandwritingBeautifier.BeautifiedStrokeChange(rd, new List<InkPoint>(rd.Points), clean));
                }
            }
        }

        // 3. Match MAIN letter body strokes strictly respecting horizontal character positions!
        if (rawMain.Count == fontMain.Count)
        {
            MorphEqualCountGroup(rawMain, fontMain, alpha, handledIds, inPlaceChanges);
            return;
        }

        // Case B: Multi-stroke raw writing -> 1-stroke Connected Cursive font!
        // Slice the single cursive font stroke monotonically by each raw stroke's normalized horizontal span [u0..u1]
        // so letter k in raw ALWAYS morphs into letter k in the cursive font (never crossing characters!).
        if (fontMain.Count == 1 && rawMain.Count > 1)
        {
            var fontLine = ResampleExact(fontMain[0].Points, Math.Clamp(rawMain.Count * 28, 64, 180));
            double rawMinX = rawMain.Min(s => s.Bounds.Left);
            double rawSpanX = Math.Max(1.0, rawMain.Max(s => s.Bounds.Right) - rawMinX);
            double fontMinX = fontLine.Min(p => p.X);
            double fontSpanX = Math.Max(1.0, fontLine.Max(p => p.X) - fontMinX);

            int cursor = 0;
            for (int idx = 0; idx < rawMain.Count; idx++)
            {
                var rs = rawMain[idx];
                double uRight = Math.Clamp((rs.Bounds.Right - rawMinX) / rawSpanX, 0.0, 1.0);
                double targetRightX = fontMinX + (uRight * fontSpanX);

                int remainingStrokes = rawMain.Count - 1 - idx;
                int maxEnd = Math.Max(cursor + 2, fontLine.Count - 1 - (remainingStrokes * 2));
                int endIdx = idx == rawMain.Count - 1 ? fontLine.Count - 1 : cursor + 2;

                if (idx < rawMain.Count - 1)
                {
                    // Advance monotonically until the cursive path crosses targetRightX
                    for (int p = cursor + 2; p <= maxEnd; p++)
                    {
                        endIdx = p;
                        if (fontLine[p].X >= targetRightX) break;
                    }
                }

                var slice = fontLine.GetRange(cursor, Math.Max(2, endIdx - cursor + 1));
                cursor = Math.Min(endIdx, fontLine.Count - 2);

                var morphed = DtwMorphSingleStroke(rs.Points, slice, alpha, out double normRms);
                handledIds.Add(rs.Id);
                if (normRms <= 0.56)
                {
                    inPlaceChanges.Add(new HandwritingBeautifier.BeautifiedStrokeChange(rs, new List<InkPoint>(rs.Points), morphed));
                }
                else
                {
                    var fallback = BeautifyUnrecognizedStroke(rs.Points, alpha);
                    if (fallback != null)
                        inPlaceChanges.Add(new HandwritingBeautifier.BeautifiedStrokeChange(rs, new List<InkPoint>(rs.Points), fallback));
                }
            }
            return;
        }

        // Case C: 1-stroke cursive raw writing -> multi-stroke Print/Mono font!
        // Slice the single raw cursive stroke monotonically by each target font stroke's normalized horizontal span
        // and morph each slice directly into its corresponding target font stroke!
        if (rawMain.Count == 1 && fontMain.Count > 1)
        {
            var rawStroke = rawMain[0];
            var rawLine = ResampleExact(rawStroke.Points, Math.Clamp(fontMain.Count * 24, 64, 180));
            double rawMinX = rawLine.Min(p => p.X);
            double rawSpanX = Math.Max(1.0, rawLine.Max(p => p.X) - rawMinX);
            double fontMinX = fontMain.Min(s => s.Bounds.Left);
            double fontSpanX = Math.Max(1.0, fontMain.Max(s => s.Bounds.Right) - fontMinX);

            handledIds.Add(rawStroke.Id);
            strokesToRemove.Add(rawStroke);

            int cursor = 0;
            for (int idx = 0; idx < fontMain.Count; idx++)
            {
                var fs = fontMain[idx];
                double uRight = Math.Clamp((fs.Bounds.Right - fontMinX) / fontSpanX, 0.0, 1.0);
                double targetRightX = rawMinX + (uRight * rawSpanX);

                int remainingFont = fontMain.Count - 1 - idx;
                int maxEnd = Math.Max(cursor + 2, rawLine.Count - 1 - (remainingFont * 2));
                int endIdx = idx == fontMain.Count - 1 ? rawLine.Count - 1 : cursor + 2;

                if (idx < fontMain.Count - 1)
                {
                    for (int p = cursor + 2; p <= maxEnd; p++)
                    {
                        endIdx = p;
                        if (rawLine[p].X >= targetRightX) break;
                    }
                }

                var rawSlice = rawLine.GetRange(cursor, Math.Max(2, endIdx - cursor + 1));
                cursor = Math.Min(endIdx, rawLine.Count - 2);

                var morphed = DtwMorphSingleStroke(rawSlice, fs.Points, alpha, out _);
                var outStroke = new InkStroke
                {
                    Tool = InkToolKind.Pen,
                    ColorArgb = rawStroke.ColorArgb,
                    BaseWidth = rawStroke.BaseWidth,
                    Points = morphed
                };
                outStroke.RecalculateBounds();
                strokesToAdd.Add(outStroke);
            }
            return;
        }

        // Case D: Both have > 1 strokes, with different counts (e.g. 5 raw strokes vs 6 font strokes).
        // Match each raw stroke strictly to the nearest horizontally-overlapping font stroke(s)
        // in normalized word-X space — NEVER letting a letter morph into an unrelated neighbor!
        double rMinX = rawMain.Min(s => s.Bounds.Left);
        double rSpanX = Math.Max(1.0, rawMain.Max(s => s.Bounds.Right) - rMinX);
        double fMinX = fontMain.Min(s => s.Bounds.Left);
        double fSpanX = Math.Max(1.0, fontMain.Max(s => s.Bounds.Right) - fMinX);

        for (int i = 0; i < rawMain.Count; i++)
        {
            var rs = rawMain[i];
            double ru0 = (rs.Bounds.Left - rMinX) / rSpanX;
            double ru1 = (rs.Bounds.Right - rMinX) / rSpanX;
            double ruc = (ru0 + ru1) * 0.5;

            // Find all font strokes whose normalized X-center falls inside [ru0 - 0.08 .. ru1 + 0.08]
            var overlapping = new List<InkStroke>();
            for (int j = 0; j < fontMain.Count; j++)
            {
                double fu0 = (fontMain[j].Bounds.Left - fMinX) / fSpanX;
                double fu1 = (fontMain[j].Bounds.Right - fMinX) / fSpanX;
                double fuc = (fu0 + fu1) * 0.5;
                double overlap = Math.Min(ru1, fu1) - Math.Max(ru0, fu0);
                if (overlap > 0.0 || Math.Abs(fuc - ruc) <= 0.12)
                {
                    overlapping.Add(fontMain[j]);
                }
            }

            handledIds.Add(rs.Id);
            if (overlapping.Count == 1)
            {
                var morphed = DtwMorphSingleStroke(rs.Points, overlapping[0].Points, alpha, out double rms);
                if (rms <= 0.54)
                {
                    inPlaceChanges.Add(new HandwritingBeautifier.BeautifiedStrokeChange(rs, new List<InkPoint>(rs.Points), morphed));
                    continue;
                }
            }
            else if (overlapping.Count > 1)
            {
                // Pick the single best-matching local candidate by normalized box shape + X-center proximity
                InkStroke? bestTarget = null;
                double bestScore = double.PositiveInfinity;
                List<InkPoint>? bestMorphed = null;

                foreach (var cand in overlapping)
                {
                    var morphed = DtwMorphSingleStroke(rs.Points, cand.Points, alpha, out double rms);
                    double fuc = (((cand.Bounds.Left + cand.Bounds.Right) * 0.5) - fMinX) / fSpanX;
                    double score = rms + (Math.Abs(fuc - ruc) * 1.4);
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestTarget = cand;
                        bestMorphed = morphed;
                    }
                }

                if (bestTarget != null && bestMorphed != null && bestScore <= 0.62)
                {
                    inPlaceChanges.Add(new HandwritingBeautifier.BeautifiedStrokeChange(rs, new List<InkPoint>(rs.Points), bestMorphed));
                    continue;
                }
            }

            // Safe fallback: gently clean this stroke in place instead of warping into a wrong letter!
            var cleanPts = BeautifyUnrecognizedStroke(rs.Points, alpha);
            if (cleanPts != null)
            {
                inPlaceChanges.Add(new HandwritingBeautifier.BeautifiedStrokeChange(rs, new List<InkPoint>(rs.Points), cleanPts));
            }
        }
    }

    private static void MorphEqualCountGroup(
        List<InkStroke> rawMain,
        List<InkStroke> fontMain,
        double alpha,
        HashSet<string> handledIds,
        List<HandwritingBeautifier.BeautifiedStrokeChange> inPlaceChanges)
    {
        int n = rawMain.Count;
        double rMinX = rawMain.Min(s => s.Bounds.Left);
        double rSpanX = Math.Max(1.0, rawMain.Max(s => s.Bounds.Right) - rMinX);
        double fMinX = fontMain.Min(s => s.Bounds.Left);
        double fSpanX = Math.Max(1.0, fontMain.Max(s => s.Bounds.Right) - fMinX);

        var cost = new double[n, n];
        for (int i = 0; i < n; i++)
        {
            var rb = rawMain[i].Bounds;
            double rux = (rb.CenterX - rMinX) / rSpanX;
            for (int j = 0; j < n; j++)
            {
                var fb = fontMain[j].Bounds;
                double fux = (fb.CenterX - fMinX) / fSpanX;
                // Heavily weight normalized horizontal X-order so letters NEVER swap across the word!
                double xOrderPenalty = Math.Abs(rux - fux) * 260.0;
                double cDist = Dist(rb.CenterX, rb.CenterY, fb.CenterX, fb.CenterY);
                cost[i, j] = cDist + xOrderPenalty;
            }
        }

        int[] assignment = SolveHungarian(cost, n);
        for (int i = 0; i < n; i++)
        {
            var raw = rawMain[i];
            var target = fontMain[assignment[i]];
            var morphed = DtwMorphSingleStroke(raw.Points, target.Points, alpha, out double normRms);
            handledIds.Add(raw.Id);

            if (normRms <= 0.56)
            {
                inPlaceChanges.Add(new HandwritingBeautifier.BeautifiedStrokeChange(raw, new List<InkPoint>(raw.Points), morphed));
            }
            else
            {
                var fallback = BeautifyUnrecognizedStroke(raw.Points, alpha);
                if (fallback != null)
                    inPlaceChanges.Add(new HandwritingBeautifier.BeautifiedStrokeChange(raw, new List<InkPoint>(raw.Points), fallback));
            }
        }
    }

    /// <summary>
    /// Aligns <paramref name="rawPts"/> and <paramref name="targetPts"/> in locally normalized [0..1]x[0..1]
    /// box coordinates (testing forward/reverse direction AND cyclic start-point shifts for closed loops),
    /// runs Sakoe-Chiba DTW in normalized space (so top ALWAYS maps to top and bottom ALWAYS maps to bottom!),
    /// and linearly blends the world-space coordinates by <paramref name="alpha"/>.
    /// </summary>
    public static List<InkPoint> DtwMorphSingleStroke(
        List<InkPoint> rawPts,
        List<InkPoint> targetPts,
        double alpha,
        out double normalizedRms)
    {
        int n = Math.Clamp(Math.Max(rawPts.Count, ResampleN), 24, 64);
        var r = ResampleExact(rawPts, n);
        var f = ResampleExact(targetPts, n);

        // Normalize BOTH strokes into their own local [0..1]x[0..1] bounding box!
        // This guarantees top (y=0) ALWAYS aligns to top (y=0) and bottom (y=1) ALWAYS aligns to bottom (y=1),
        // even when a letter needs to translate onto the baseline or scale to match the line's x-height.
        var rNorm = NormalizeToUnitBox(r);
        var fNorm = NormalizeToUnitBox(f);

        bool rawIsClosed = IsNearlyClosedLoop(r);
        bool targetIsClosed = IsNearlyClosedLoop(f);

        // Find best direction (and cyclic start-point rotation for closed loops like 'o', '0', 'a', 'e')
        bool bestReverse = false;
        int bestShift = 0;
        double bestAlignCost = double.PositiveInfinity;

        int shiftStep = (rawIsClosed || targetIsClosed) ? 2 : n; // only rotate closed loops!
        for (int rev = 0; rev < 2; rev++)
        {
            var candNorm = rev == 0 ? fNorm : ReverseCopy(fNorm);
            for (int shift = 0; shift < n; shift += shiftStep)
            {
                double cost = 0;
                for (int i = 0; i < n; i++)
                {
                    int j = (i + shift) % n;
                    double dx = rNorm[i].X - candNorm[j].X;
                    double dy = rNorm[i].Y - candNorm[j].Y;
                    cost += (dx * dx) + (dy * dy);
                }
                if (cost < bestAlignCost)
                {
                    bestAlignCost = cost;
                    bestReverse = rev == 1;
                    bestShift = shift;
                }
                if (!(rawIsClosed || targetIsClosed)) break;
            }
        }

        if (bestReverse)
        {
            f.Reverse();
            fNorm.Reverse();
        }
        if (bestShift > 0)
        {
            f = RotateCopy(f, bestShift);
            fNorm = RotateCopy(fNorm, bestShift);
        }

        // Compute optimal DTW warping path strictly in locally normalized [0..1]x[0..1] space!
        var alignedWorld = ComputeNormalizedDtwAlignedTarget(r, rNorm, f, fNorm, out normalizedRms);

        var outPts = new List<InkPoint>(n);
        for (int i = 0; i < n; i++)
        {
            outPts.Add(new InkPoint(
                r[i].X + ((alignedWorld[i].X - r[i].X) * alpha),
                r[i].Y + ((alignedWorld[i].Y - r[i].Y) * alpha),
                r[i].Pressure));
        }
        return outPts;
    }

    public static List<InkPoint> DtwMorphSingleStroke(List<InkPoint> rawPts, List<InkPoint> targetPts, double alpha) =>
        DtwMorphSingleStroke(rawPts, targetPts, alpha, out _);

    private static List<InkPoint> ComputeNormalizedDtwAlignedTarget(
        List<InkPoint> rawWorld,
        List<(double X, double Y)> rNorm,
        List<InkPoint> targetWorld,
        List<(double X, double Y)> tNorm,
        out double normalizedRms)
    {
        int n = rNorm.Count;
        int m = tNorm.Count;
        if (n == 0 || m == 0)
        {
            normalizedRms = 0;
            return [.. rawWorld];
        }

        var rTan = ComputeUnitTangents(rNorm);
        var tTan = ComputeUnitTangents(tNorm);

        // Tight Sakoe-Chiba band prevents extreme warping jumps
        int band = Math.Max(Math.Abs(n - m) + 3, Math.Max(n, m) / 5);

        var dp = new double[n, m];
        var back = new byte[n, m];
        for (int i = 0; i < n; i++)
            for (int j = 0; j < m; j++) dp[i, j] = double.PositiveInfinity;

        for (int i = 0; i < n; i++)
        {
            int jCenter = (int)Math.Round((double)i * (m - 1) / Math.Max(1, n - 1));
            int jMin = Math.Max(0, jCenter - band);
            int jMax = Math.Min(m - 1, jCenter + band);

            for (int j = jMin; j <= jMax; j++)
            {
                double dx = rNorm[i].X - tNorm[j].X;
                double dy = rNorm[i].Y - tNorm[j].Y;
                double posCost = Math.Sqrt((dx * dx) + (dy * dy));
                double dot = (rTan[i].X * tTan[j].X) + (rTan[i].Y * tTan[j].Y);
                double dirCost = (1.0 - dot) * 0.22;
                double c = posCost + dirCost;

                if (i == 0 && j == 0)
                {
                    dp[0, 0] = c;
                    back[0, 0] = 0;
                    continue;
                }

                double best = double.PositiveInfinity;
                byte dir = 1;
                if (i > 0 && j > 0 && dp[i - 1, j - 1] < best) { best = dp[i - 1, j - 1]; dir = 1; }
                if (i > 0 && dp[i - 1, j] < best) { best = dp[i - 1, j]; dir = 2; }
                if (j > 0 && dp[i, j - 1] < best) { best = dp[i, j - 1]; dir = 3; }

                dp[i, j] = c + best;
                back[i, j] = dir;
            }
        }

        var sumX = new double[n];
        var sumY = new double[n];
        var sumNormSq = 0.0;
        var pathLen = 0;
        var cnt = new int[n];

        int ci = n - 1, cj = m - 1;
        while (ci >= 0 && cj >= 0)
        {
            sumX[ci] += targetWorld[cj].X;
            sumY[ci] += targetWorld[cj].Y;
            cnt[ci]++;

            double ndx = rNorm[ci].X - tNorm[cj].X;
            double ndy = rNorm[ci].Y - tNorm[cj].Y;
            sumNormSq += (ndx * ndx) + (ndy * ndy);
            pathLen++;

            if (ci == 0 && cj == 0) break;
            byte b = back[ci, cj];
            if (b == 1) { ci--; cj--; }
            else if (b == 2) { ci--; }
            else if (b == 3) { cj--; }
            else
            {
                if (ci > 0) ci--;
                if (cj > 0) cj--;
            }
        }

        normalizedRms = pathLen > 0 ? Math.Sqrt(sumNormSq / pathLen) : 0.0;

        var aligned = new List<InkPoint>(n);
        for (int i = 0; i < n; i++)
        {
            if (cnt[i] > 0)
            {
                aligned.Add(new InkPoint(sumX[i] / cnt[i], sumY[i] / cnt[i], rawWorld[i].Pressure));
            }
            else
            {
                int fallbackJ = Math.Clamp((int)Math.Round((double)i * (m - 1) / Math.Max(1, n - 1)), 0, m - 1);
                aligned.Add(targetWorld[fallbackJ]);
            }
        }
        return aligned;
    }

    private static List<(double X, double Y)> NormalizeToUnitBox(List<InkPoint> pts)
    {
        double minX = pts.Min(p => p.X), maxX = pts.Max(p => p.X);
        double minY = pts.Min(p => p.Y), maxY = pts.Max(p => p.Y);
        double w = maxX - minX;
        double h = maxY - minY;

        var norm = new List<(double X, double Y)>(pts.Count);
        for (int i = 0; i < pts.Count; i++)
        {
            double nx = w > 4.0 ? (pts[i].X - minX) / w : 0.5;
            double ny = h > 4.0 ? (pts[i].Y - minY) / h : 0.5;
            norm.Add((nx, ny));
        }
        return norm;
    }

    private static bool IsNearlyClosedLoop(List<InkPoint> pts)
    {
        if (pts.Count < 8) return false;
        double minX = pts.Min(p => p.X), maxX = pts.Max(p => p.X);
        double minY = pts.Min(p => p.Y), maxY = pts.Max(p => p.Y);
        double maxDim = Math.Max(maxX - minX, maxY - minY);
        if (maxDim < 8.0) return false;
        double endDist = Dist(pts[0].X, pts[0].Y, pts[^1].X, pts[^1].Y);
        double arcLen = ComputeArcLength(pts);
        return endDist <= maxDim * 0.48 && arcLen >= maxDim * 2.0;
    }

    private static List<T> ReverseCopy<T>(List<T> src)
    {
        var copy = new List<T>(src);
        copy.Reverse();
        return copy;
    }

    private static List<T> RotateCopy<T>(List<T> src, int shift)
    {
        int n = src.Count;
        var res = new List<T>(n);
        for (int i = 0; i < n; i++) res.Add(src[(i + shift) % n]);
        return res;
    }

    /// <summary>
    /// Beautifies unrecognized strokes (underlines, '=', standalone 'l', standalone 'o', math dashes):
    /// - Straightens nearly-straight strokes (snapping near-horizontal underlines / '=' and near-vertical 'l').
    /// - Rounds and seamlessly closes nearly-closed oval loops (like 'o' or '0').
    /// </summary>
    private static List<InkPoint>? BeautifyUnrecognizedStroke(List<InkPoint> pts, double alpha)
    {
        if (pts.Count < 3) return null;

        double arcLen = ComputeArcLength(pts);
        if (arcLen < 4.0) return null;

        double chordLen = Dist(pts[0].X, pts[0].Y, pts[^1].X, pts[^1].Y);
        double minX = pts.Min(p => p.X), maxX = pts.Max(p => p.X);
        double minY = pts.Min(p => p.Y), maxY = pts.Max(p => p.Y);
        double maxDim = Math.Max(maxX - minX, maxY - minY);

        // 1. Nearly straight stroke (e.g. underline, 'l', '-', '=', '/', '1')
        if (chordLen / arcLen >= 0.85 && maxDim >= 8.0)
        {
            var p0 = pts[0];
            var p1 = pts[^1];
            double dx = p1.X - p0.X;
            double dy = p1.Y - p0.Y;
            double angle = Math.Atan2(dy, dx);
            double cx = (p0.X + p1.X) * 0.5;
            double cy = (p0.Y + p1.Y) * 0.5;
            double halfLen = chordLen * 0.5;

            // Snap nearly horizontal (underlines, =, -) or nearly vertical (l, |) lines within ±12°
            double snappedAngle = angle;
            double snapStep = Math.PI / 2.0;
            double nearestAxis = Math.Round(angle / snapStep) * snapStep;
            if (Math.Abs(angle - nearestAxis) <= 0.21)
            {
                snappedAngle = nearestAxis;
            }

            double tx0 = cx - (Math.Cos(snappedAngle) * halfLen);
            double ty0 = cy - (Math.Sin(snappedAngle) * halfLen);
            double tx1 = cx + (Math.Cos(snappedAngle) * halfLen);
            double ty1 = cy + (Math.Sin(snappedAngle) * halfLen);

            var outPts = new List<InkPoint>(pts.Count);
            double acc = 0;
            for (int i = 0; i < pts.Count; i++)
            {
                if (i > 0) acc += Dist(pts[i - 1].X, pts[i - 1].Y, pts[i].X, pts[i].Y);
                double u = acc / arcLen;
                double lx = tx0 + ((tx1 - tx0) * u);
                double ly = ty0 + ((ty1 - ty0) * u);
                outPts.Add(new InkPoint(
                    pts[i].X + ((lx - pts[i].X) * alpha),
                    pts[i].Y + ((ly - pts[i].Y) * alpha),
                    pts[i].Pressure));
            }
            return outPts;
        }

        // 2. Nearly closed oval/loop (e.g. standalone 'o' or '0'): round & seamlessly connect start and end!
        if (maxDim >= 10.0 && chordLen <= maxDim * 0.42 && arcLen >= maxDim * 2.15)
        {
            double cx = (minX + maxX) * 0.5;
            double cy = (minY + maxY) * 0.5;
            double rx = Math.Max(4.0, (maxX - minX) * 0.5);
            double ry = Math.Max(4.0, (maxY - minY) * 0.5);

            double startAngle = Math.Atan2((pts[0].Y - cy) / ry, (pts[0].X - cx) / rx);
            double signedArea = 0;
            for (int i = 0; i < pts.Count - 1; i++)
            {
                signedArea += ((pts[i].X - cx) * (pts[i + 1].Y - cy)) - ((pts[i + 1].X - cx) * (pts[i].Y - cy));
            }
            double dir = signedArea >= 0 ? 1.0 : -1.0;

            var outPts = new List<InkPoint>(pts.Count);
            double acc = 0;
            for (int i = 0; i < pts.Count; i++)
            {
                if (i > 0) acc += Dist(pts[i - 1].X, pts[i - 1].Y, pts[i].X, pts[i].Y);
                double u = acc / arcLen;
                double ang = startAngle + (dir * 2.0 * Math.PI * u);
                double ex = cx + (rx * Math.Cos(ang));
                double ey = cy + (ry * Math.Sin(ang));
                outPts.Add(new InkPoint(
                    pts[i].X + ((ex - pts[i].X) * alpha),
                    pts[i].Y + ((ey - pts[i].Y) * alpha),
                    pts[i].Pressure));
            }
            return outPts;
        }

        // 3. Fallback: gentle loop-preserving smoothing
        var fallback = HandwritingBeautifier.BeautifyStrokes(
            [new InkStroke { Tool = InkToolKind.Pen, Points = new List<InkPoint>(pts) }],
            alpha);
        return fallback.Count > 0 ? fallback[0].NewPoints : null;
    }

    private static int[] SolveHungarian(double[,] cost, int n)
    {
        var u = new double[n + 1];
        var v = new double[n + 1];
        var p = new int[n + 1];
        var way = new int[n + 1];

        for (int i = 1; i <= n; i++)
        {
            p[0] = i;
            int j0 = 0;
            var minv = new double[n + 1];
            Array.Fill(minv, double.PositiveInfinity);
            var used = new bool[n + 1];

            do
            {
                used[j0] = true;
                int i0 = p[j0];
                double delta = double.PositiveInfinity;
                int j1 = 0;

                for (int j = 1; j <= n; j++)
                {
                    if (used[j]) continue;
                    double cur = cost[i0 - 1, j - 1] - u[i0] - v[j];
                    if (cur < minv[j])
                    {
                        minv[j] = cur;
                        way[j] = j0;
                    }
                    if (minv[j] < delta)
                    {
                        delta = minv[j];
                        j1 = j;
                    }
                }

                for (int j = 0; j <= n; j++)
                {
                    if (used[j]) { u[p[j]] += delta; v[j] -= delta; }
                    else minv[j] -= delta;
                }
                j0 = j1;
            } while (p[j0] != 0);

            do
            {
                int j1 = way[j0];
                p[j0] = p[j1];
                j0 = j1;
            } while (j0 != 0);
        }

        var result = new int[n];
        for (int j = 1; j <= n; j++)
        {
            if (p[j] > 0) result[p[j] - 1] = j - 1;
        }
        return result;
    }

    private static List<List<(RecognizedHandwritingWord Word, List<InkStroke> Strokes, WorldRect Bounds)>> ClusterWordsIntoLines(
        List<(RecognizedHandwritingWord Word, List<InkStroke> Strokes, WorldRect Bounds)> words)
    {
        var sorted = words.OrderBy(w => w.Bounds.CenterY).ToList();
        var lines = new List<List<(RecognizedHandwritingWord Word, List<InkStroke> Strokes, WorldRect Bounds)>>();

        foreach (var item in sorted)
        {
            double h = Math.Max(14.0, item.Bounds.Height);
            List<(RecognizedHandwritingWord Word, List<InkStroke> Strokes, WorldRect Bounds)>? best = null;
            double bestDist = double.PositiveInfinity;

            foreach (var line in lines)
            {
                double lCy = line.Average(x => x.Bounds.CenterY);
                double lH = Math.Max(h, line.Average(x => x.Bounds.Height));
                double dy = Math.Abs(item.Bounds.CenterY - lCy);
                if (dy <= lH * 0.80 && dy < bestDist)
                {
                    bestDist = dy;
                    best = line;
                }
            }

            if (best != null) best.Add(item);
            else lines.Add([item]);
        }

        foreach (var line in lines) line.Sort((a, b) => a.Bounds.Left.CompareTo(b.Bounds.Left));
        return lines;
    }

    private static WorldRect ComputeUnionBounds(List<InkStroke> strokes, WorldRect fallback)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (var s in strokes)
        {
            var b = s.Bounds;
            if (b.Left < minX) minX = b.Left;
            if (b.Top < minY) minY = b.Top;
            if (b.Right > maxX) maxX = b.Right;
            if (b.Bottom > maxY) maxY = b.Bottom;
        }
        return minX < maxX && minY < maxY ? new WorldRect(minX, minY, maxX, maxY) : fallback;
    }

    private static List<InkPoint> ResampleExact(List<InkPoint> pts, int count)
    {
        if (pts.Count == 0) return [];
        if (pts.Count == 1 || count <= 1) return [pts[0]];

        var cum = new double[pts.Count];
        for (int i = 1; i < pts.Count; i++)
        {
            cum[i] = cum[i - 1] + Dist(pts[i - 1].X, pts[i - 1].Y, pts[i].X, pts[i].Y);
        }
        double total = cum[^1];
        if (total < 1e-6)
        {
            var flat = new List<InkPoint>(count);
            for (int i = 0; i < count; i++) flat.Add(pts[0]);
            return flat;
        }

        var result = new List<InkPoint>(count);
        int seg = 0;
        for (int i = 0; i < count; i++)
        {
            double targetDist = (total * i) / (count - 1);
            while (seg < pts.Count - 2 && cum[seg + 1] < targetDist) seg++;
            double segLen = cum[seg + 1] - cum[seg];
            double t = segLen > 1e-6 ? Math.Clamp((targetDist - cum[seg]) / segLen, 0.0, 1.0) : 0.0;
            var a = pts[seg];
            var b = pts[seg + 1];
            result.Add(new InkPoint(
                a.X + ((b.X - a.X) * t),
                a.Y + ((b.Y - a.Y) * t),
                (float)(a.Pressure + ((b.Pressure - a.Pressure) * t))));
        }
        return result;
    }

    private static (double X, double Y)[] ComputeUnitTangents(List<(double X, double Y)> pts)
    {
        int n = pts.Count;
        var res = new (double X, double Y)[n];
        for (int i = 0; i < n; i++)
        {
            int i0 = Math.Max(0, i - 1);
            int i1 = Math.Min(n - 1, i + 1);
            double dx = pts[i1].X - pts[i0].X;
            double dy = pts[i1].Y - pts[i0].Y;
            double len = Math.Sqrt((dx * dx) + (dy * dy));
            res[i] = len > 1e-6 ? (dx / len, dy / len) : (1.0, 0.0);
        }
        return res;
    }

    private static double ComputeArcLength(List<InkPoint> pts)
    {
        double len = 0;
        for (int i = 1; i < pts.Count; i++)
        {
            len += Dist(pts[i - 1].X, pts[i - 1].Y, pts[i].X, pts[i].Y);
        }
        return len;
    }

    private static double Dist(double x1, double y1, double x2, double y2)
    {
        double dx = x2 - x1;
        double dy = y2 - y1;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }
}
