using System.Buffers;
using System.Buffers.Binary;
using System.IO.Hashing;
using System.Text;
using BetterNotes.Core.Models;

namespace BetterNotes.Core.Search;

/// <summary>
/// Pure, deterministic, O(N) helpers for handwriting pre-filtering, spatial clustering,
/// translation-invariant XxHash64 cluster fingerprinting, and zero-allocation span matching.
/// </summary>
public static class InkSearchHelpers
{
    /// <summary>
    /// Pre-filters a page's strokes BEFORE spatial clustering to exclude non-text ink:
    /// - Highlighters / translucent markers and geometric shapes
    /// - Giant bounding boxes (&gt; 1400x1000)
    /// - Underlines, horizontal divider rules, vertical margin brackets, and long straight arrows/connectors
    ///   (detected via size relative to median stroke height + aspect ratio + low path-to-chord curvature).
    /// Prevents a single underline or margin line from merging paragraphs or triggering full-page re-OCR.
    /// </summary>
    public static List<InkStroke> ExtractHandwritingStrokes(IReadOnlyList<InkStroke> strokes)
    {
        if (strokes.Count == 0) return [];

        // Pass 1: collect candidate freehand pen strokes & compute median stroke height
        var candidates = new List<InkStroke>(strokes.Count);
        var heights = new List<double>(strokes.Count);

        for (int i = 0; i < strokes.Count; i++)
        {
            var s = strokes[i];
            if (s.Tool != InkToolKind.Pen || s.IsShape || s.Points.Count == 0) continue;

            // Filter translucent marker-like pen strokes (alpha < 180)
            byte alpha = (byte)((s.ColorArgb >> 24) & 0xFF);
            if (s.ColorArgb != 0 && alpha < 180) continue;

            var b = s.Bounds;
            if (!double.IsFinite(b.Left) || !double.IsFinite(b.Top) ||
                !double.IsFinite(b.Right) || !double.IsFinite(b.Bottom))
            {
                continue;
            }
            if (b.Width > 1400.0 || b.Height > 1000.0) continue;

            candidates.Add(s);
            if (b.Height >= 3.0 && b.Height <= 160.0)
            {
                heights.Add(b.Height);
            }
        }

        if (candidates.Count == 0) return [];

        double medianH = 22.0;
        if (heights.Count >= 4)
        {
            heights.Sort();
            medianH = Math.Clamp(heights[heights.Count >> 1], 10.0, 52.0);
        }

        // Pass 2: reject underlines, divider rules, margin brackets, and long straight connectors
        var result = new List<InkStroke>(candidates.Count);
        double underlineMinW = Math.Max(110.0, medianH * 4.5);
        double underlineMaxH = Math.Max(16.0, medianH * 0.72);
        double verticalRuleMinH = Math.Max(140.0, medianH * 5.2);
        double verticalRuleMaxW = Math.Max(18.0, medianH * 0.75);
        double longStraightMinChord = Math.Max(155.0, medianH * 5.8);

        for (int i = 0; i < candidates.Count; i++)
        {
            var s = candidates[i];
            var b = s.Bounds;

            bool maybeFlatRule = b.Width >= underlineMinW && b.Height <= underlineMaxH;
            bool maybeVertRule = b.Height >= verticalRuleMinH && b.Width <= verticalRuleMaxW;
            bool maybeLongLine = b.Width >= longStraightMinChord || b.Height >= longStraightMinChord;

            if (maybeFlatRule || maybeVertRule || maybeLongLine)
            {
                var (pathLen, chordLen) = ComputePathAndChordLength(s.Points);
                double straightnessRatio = chordLen > 1.0 ? pathLen / chordLen : 999.0;

                // Flat underline / horizontal divider rule (straight or gently wavy)
                if (maybeFlatRule && straightnessRatio < 1.32 && (b.Width / Math.Max(1.0, b.Height)) >= 6.5)
                {
                    continue;
                }

                // Tall vertical margin divider / separator line
                if (maybeVertRule && straightnessRatio < 1.28 && (b.Height / Math.Max(1.0, b.Width)) >= 6.5)
                {
                    continue;
                }

                // Long straight arrow shaft or diagonal connector line
                if (chordLen >= longStraightMinChord && straightnessRatio < 1.16)
                {
                    continue;
                }
            }

            result.Add(s);
        }

        return result;
    }

    private static (double PathLen, double ChordLen) ComputePathAndChordLength(List<InkPoint> pts)
    {
        int n = pts.Count;
        if (n < 2) return (0.0, 0.0);

        double path = 0.0;
        var prev = pts[0];
        for (int i = 1; i < n; i++)
        {
            var cur = pts[i];
            double dx = cur.X - prev.X;
            double dy = cur.Y - prev.Y;
            path += Math.Sqrt((dx * dx) + (dy * dy));
            prev = cur;
        }

        double cdx = pts[n - 1].X - pts[0].X;
        double cdy = pts[n - 1].Y - pts[0].Y;
        double chord = Math.Sqrt((cdx * cdx) + (cdy * cdy));
        return (path, chord);
    }

    /// <summary>
    /// Computes the bounding-box origin (minX, minY) of a stroke cluster.
    /// </summary>
    public static (double MinX, double MinY) ComputeClusterOrigin(IReadOnlyList<InkStroke> cluster)
    {
        if (cluster.Count == 0) return (0.0, 0.0);
        double minX = double.PositiveInfinity;
        double minY = double.PositiveInfinity;
        for (int i = 0; i < cluster.Count; i++)
        {
            var b = cluster[i].Bounds;
            if (b.Left < minX) minX = b.Left;
            if (b.Top < minY) minY = b.Top;
        }
        return (double.IsFinite(minX) ? minX : 0.0, double.IsFinite(minY) ? minY : 0.0);
    }

    /// <summary>
    /// Computes a fast, deterministic, <b>translation-invariant</b> 64-bit <see cref="XxHash64"/> fingerprint
    /// for a stroke cluster by normalizing all coordinates relative to <c>(clusterMinX, clusterMinY)</c>
    /// and quantizing to 1.0 px. Moving a paragraph with the lasso tool by (+100, +200) preserves a
    /// 100% cache hit while editing/erasing any stroke changes the hash immediately!
    /// </summary>
    public static long ComputeClusterFingerprint(IReadOnlyList<InkStroke> cluster)
    {
        if (cluster.Count == 0) return 0L;

        var (minX, minY) = ComputeClusterOrigin(cluster);
        var hasher = new XxHash64(seed: 0x424E_494E_4B5F_5632L); // "BNINK_V2"
        Span<byte> buf = stackalloc byte[32];

        BinaryPrimitives.WriteInt32LittleEndian(buf, cluster.Count);
        hasher.Append(buf[..4]);

        for (int i = 0; i < cluster.Count; i++)
        {
            var s = cluster[i];
            int count = s.Points.Count;
            if (count == 0) continue;

            var b = s.Bounds;
            // Write normalized stroke bounds + sampled points (start, 1/4, 1/2, 3/4, end) quantized to 1px
            BinaryPrimitives.WriteInt32LittleEndian(buf[0..4], count);
            BinaryPrimitives.WriteInt32LittleEndian(buf[4..8], QuantizeRel(b.Left - minX));
            BinaryPrimitives.WriteInt32LittleEndian(buf[8..12], QuantizeRel(b.Top - minY));
            BinaryPrimitives.WriteInt32LittleEndian(buf[12..16], QuantizeRel(b.Right - minX));
            BinaryPrimitives.WriteInt32LittleEndian(buf[16..20], QuantizeRel(b.Bottom - minY));
            hasher.Append(buf[..20]);

            var p0 = s.Points[0];
            var p1 = s.Points[count >> 2];
            var p2 = s.Points[count >> 1];
            var p3 = s.Points[(count * 3) >> 2];
            var p4 = s.Points[count - 1];

            BinaryPrimitives.WriteInt32LittleEndian(buf[0..4], QuantizeRel(p0.X - minX));
            BinaryPrimitives.WriteInt32LittleEndian(buf[4..8], QuantizeRel(p0.Y - minY));
            BinaryPrimitives.WriteInt32LittleEndian(buf[8..12], QuantizeRel(p1.X - minX));
            BinaryPrimitives.WriteInt32LittleEndian(buf[12..16], QuantizeRel(p1.Y - minY));
            BinaryPrimitives.WriteInt32LittleEndian(buf[16..20], QuantizeRel(p2.X - minX));
            BinaryPrimitives.WriteInt32LittleEndian(buf[20..24], QuantizeRel(p2.Y - minY));
            BinaryPrimitives.WriteInt32LittleEndian(buf[24..28], QuantizeRel(p3.X - minX));
            BinaryPrimitives.WriteInt32LittleEndian(buf[28..32], QuantizeRel(p3.Y - minY));
            hasher.Append(buf[..32]);

            BinaryPrimitives.WriteInt32LittleEndian(buf[0..4], QuantizeRel(p4.X - minX));
            BinaryPrimitives.WriteInt32LittleEndian(buf[4..8], QuantizeRel(p4.Y - minY));
            hasher.Append(buf[..8]);
        }

        return unchecked((long)hasher.GetCurrentHashAsUInt64());
    }

    /// <summary>
    /// Computes a deterministic 64-bit <see cref="XxHash64"/> page-level fingerprint over all pen strokes
    /// (position-sensitive so moving a paragraph updates world highlight coordinates while reusing
    /// cluster OCR cache hits!).
    /// </summary>
    public static long ComputeStrokeFingerprint(IReadOnlyList<InkStroke> penStrokes)
    {
        if (penStrokes.Count == 0) return 0L;

        var hasher = new XxHash64(seed: 0x424E_5047_4650_5632L); // "BNPGFPV2"
        Span<byte> buf = stackalloc byte[28];

        BinaryPrimitives.WriteInt32LittleEndian(buf, penStrokes.Count);
        hasher.Append(buf[..4]);

        for (int i = 0; i < penStrokes.Count; i++)
        {
            var s = penStrokes[i];
            int count = s.Points.Count;
            BinaryPrimitives.WriteInt32LittleEndian(buf[0..4], count);
            if (count > 0)
            {
                var p0 = s.Points[0];
                var pMid = s.Points[count >> 1];
                var pLast = s.Points[count - 1];
                BinaryPrimitives.WriteInt32LittleEndian(buf[4..8], QuantizeRel(p0.X));
                BinaryPrimitives.WriteInt32LittleEndian(buf[8..12], QuantizeRel(p0.Y));
                BinaryPrimitives.WriteInt32LittleEndian(buf[12..16], QuantizeRel(pMid.X));
                BinaryPrimitives.WriteInt32LittleEndian(buf[16..20], QuantizeRel(pMid.Y));
                BinaryPrimitives.WriteInt32LittleEndian(buf[20..24], QuantizeRel(pLast.X));
                BinaryPrimitives.WriteInt32LittleEndian(buf[24..28], QuantizeRel(pLast.Y));
                hasher.Append(buf[..28]);
            }
            else
            {
                hasher.Append(buf[..4]);
            }
        }

        return unchecked((long)hasher.GetCurrentHashAsUInt64());
    }

    private static int QuantizeRel(double value)
        => double.IsFinite(value) ? (int)Math.Round(value) : 0;

    /// <summary>
    /// Decimates/caps extreme pathological clusters (e.g. a 50,000-point scribble) to a safe point
    /// budget before sending to Windows Ink so native recognition can never OOM or hang.
    /// </summary>
    public static List<InkStroke> NormalizeClusterForWinRt(IReadOnlyList<InkStroke> cluster, int maxTotalPoints = 4000, int maxPointsPerStroke = 64)
    {
        int totalPts = 0;
        for (int i = 0; i < cluster.Count; i++) totalPts += cluster[i].Points.Count;

        int effectivePerStroke = maxPointsPerStroke;
        if (totalPts > maxTotalPoints && cluster.Count > 0)
        {
            effectivePerStroke = Math.Clamp(maxTotalPoints / cluster.Count, 8, maxPointsPerStroke);
        }

        var normalized = new List<InkStroke>(cluster.Count);
        for (int i = 0; i < cluster.Count; i++)
        {
            var s = cluster[i];
            int n = s.Points.Count;
            if (n == 0) continue;

            if (n <= effectivePerStroke)
            {
                normalized.Add(s);
                continue;
            }

            int step = Math.Max(1, n / effectivePerStroke);
            var decimated = new List<InkPoint>(effectivePerStroke + 2);
            for (int p = 0; p < n; p += step)
            {
                decimated.Add(s.Points[p]);
            }
            if ((n - 1) % step != 0)
            {
                decimated.Add(s.Points[n - 1]);
            }

            var clone = new InkStroke
            {
                Id = s.Id,
                Tool = s.Tool,
                Points = decimated
            };
            clone.RecalculateBounds();
            normalized.Add(clone);
        }

        return normalized;
    }

    /// <summary>
    /// Shifts cluster-relative <see cref="IndexedInkWord"/> bounds to world coordinates using
    /// <paramref name="originX"/> and <paramref name="originY"/>.
    /// </summary>
    public static List<IndexedInkWord> TranslateWords(IReadOnlyList<IndexedInkWord> words, double dx, double dy)
    {
        if (words.Count == 0) return [];
        if (Math.Abs(dx) < 0.01 && Math.Abs(dy) < 0.01) return words is List<IndexedInkWord> l ? l : words.ToList();

        var shifted = new List<IndexedInkWord>(words.Count);
        for (int i = 0; i < words.Count; i++)
        {
            var w = words[i];
            var b = w.BoundsWorld;
            shifted.Add(new IndexedInkWord(
                w.Candidates,
                new WorldRect(b.Left + dx, b.Top + dy, b.Right + dx, b.Bottom + dy)));
        }
        return shifted;
    }

    /// <summary>
    /// Groups pre-filtered pen strokes into 2D spatial clusters in O(N) time using a spatial hash grid + union-find,
    /// strictly preserving chronological drawing order inside every cluster.
    /// Oversized clusters (&gt; 80 strokes or &gt; 1200x600 world units) are cleanly split at the largest
    /// vertical line gap (or largest horizontal gap if collinear) so words are never torn in half.
    /// </summary>
    public static List<List<InkStroke>> BuildSpatialClusters(
        IReadOnlyList<InkStroke> penStrokes,
        Func<bool>? shouldStop = null)
    {
        int n = penStrokes.Count;
        if (n == 0) return [];

        var bounds = new WorldRect[n];
        for (int i = 0; i < n; i++)
        {
            bounds[i] = penStrokes[i].Bounds;
        }

        const double padX = 85.0;
        const double padY = 55.0;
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

        var grid = new Dictionary<long, List<int>>(Math.Min(n, 4096));
        for (int i = 0; i < n; i++)
        {
            if ((i & 511) == 0 && shouldStop?.Invoke() == true) return [];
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

        ReadOnlySpan<(int Dx, int Dy)> neighbors = [(1, 0), (-1, 1), (0, 1), (1, 1)];
        foreach (var (cellKey, bucket) in grid)
        {
            if (shouldStop?.Invoke() == true) return [];
            int cx = (int)(cellKey >> 32);
            int cy = (int)cellKey;

            int first = bucket[0];
            for (int k = 1; k < bucket.Count; k++)
            {
                Union(first, bucket[k]);
            }

            foreach (var (dx, dy) in neighbors)
            {
                if (!grid.TryGetValue(PackCell(cx + dx, cy + dy), out var other) || other.Count == 0)
                {
                    continue;
                }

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

        var componentMap = new Dictionary<int, List<InkStroke>>();
        for (int i = 0; i < n; i++)
        {
            int root = Find(i);
            if (!componentMap.TryGetValue(root, out var list))
            {
                list = [];
                componentMap[root] = list;
            }
            list.Add(penStrokes[i]);
        }

        const int maxClusterStrokes = 80;
        const double maxClusterWidth = 1200.0;
        const double maxClusterHeight = 600.0;

        static bool ExceedsClusterLimits(List<InkStroke> list, int startIdx, int count)
        {
            if (count > maxClusterStrokes) return true;
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
            for (int k = startIdx; k < startIdx + count; k++)
            {
                var b = list[k].Bounds;
                if (b.Left < minX) minX = b.Left;
                if (b.Top < minY) minY = b.Top;
                if (b.Right > maxX) maxX = b.Right;
                if (b.Bottom > maxY) maxY = b.Bottom;
            }
            return (maxX - minX) > maxClusterWidth || (maxY - minY) > maxClusterHeight;
        }

        var finalClusters = new List<List<InkStroke>>(componentMap.Count);
        foreach (var comp in componentMap.Values)
        {
            if (!ExceedsClusterLimits(comp, 0, comp.Count))
            {
                finalClusters.Add(comp);
                continue;
            }

            int start = 0;
            while (start < comp.Count)
            {
                int remaining = comp.Count - start;
                if (!ExceedsClusterLimits(comp, start, remaining))
                {
                    finalClusters.Add(comp.GetRange(start, remaining));
                    break;
                }

                // Grow window while within stroke count and bounding box limits
                int limitEnd = start + 1;
                double minX = comp[start].Bounds.Left, maxX = comp[start].Bounds.Right;
                double minY = comp[start].Bounds.Top, maxY = comp[start].Bounds.Bottom;
                int maxAllowedEnd = Math.Min(comp.Count, start + maxClusterStrokes);
                while (limitEnd < maxAllowedEnd)
                {
                    var b = comp[limitEnd].Bounds;
                    double nMinX = Math.Min(minX, b.Left), nMaxX = Math.Max(maxX, b.Right);
                    double nMinY = Math.Min(minY, b.Top), nMaxY = Math.Max(maxY, b.Bottom);
                    if ((nMaxX - nMinX) > maxClusterWidth || (nMaxY - nMinY) > maxClusterHeight)
                    {
                        break;
                    }
                    minX = nMinX; maxX = nMaxX; minY = nMinY; maxY = nMaxY;
                    limitEnd++;
                }

                // Prefer splitting at the largest vertical line break (or horizontal word gap if on the same line)
                int searchFrom = Math.Max(start + 10, limitEnd - 30);
                int bestSplit = limitEnd;
                double bestJump = -1.0;

                for (int k = searchFrom; k < limitEnd; k++)
                {
                    var prev = comp[k - 1].Bounds;
                    var next = comp[k].Bounds;
                    double gapX = Math.Max(0.0, Math.Max(next.Left - prev.Right, prev.Left - next.Right));
                    double gapY = Math.Max(0.0, Math.Max(next.Top - prev.Bottom, prev.Top - next.Bottom));
                    double lineJumpY = Math.Abs(next.CenterY - prev.CenterY);
                    // Strongly reward line breaks (newline carriage return back to left margin!)
                    bool carriageReturn = lineJumpY > 18.0 && next.Left + 30.0 < prev.Left;
                    double jump = gapX + (gapY * 2.4) + (carriageReturn ? 120.0 + lineJumpY : 0.0);
                    if (jump > bestJump)
                    {
                        bestJump = jump;
                        bestSplit = k;
                    }
                }

                if (bestSplit <= start) bestSplit = Math.Min(comp.Count, start + 1);
                finalClusters.Add(comp.GetRange(start, bestSplit - start));
                start = bestSplit;
            }
        }

        return finalClusters;
    }

    public static void SortWordsInReadingOrder(List<IndexedInkWord> words)
    {
        words.Sort((a, b) =>
        {
            double lineTol = Math.Max(14.0, Math.Min(a.BoundsWorld.Height, b.BoundsWorld.Height) * 0.65);
            if (Math.Abs(a.BoundsWorld.CenterY - b.BoundsWorld.CenterY) <= lineTol)
            {
                return a.BoundsWorld.Left.CompareTo(b.BoundsWorld.Left);
            }
            return a.BoundsWorld.Top.CompareTo(b.BoundsWorld.Top);
        });
    }

    /// <summary>
    /// Zero-allocation case-insensitive occurrence counter operating directly on <see cref="ReadOnlySpan{T}"/>.
    /// </summary>
    public static int CountOccurrences(string? haystack, string needle)
    {
        if (string.IsNullOrEmpty(haystack) || string.IsNullOrEmpty(needle)) return 0;
        return CountOccurrences(haystack.AsSpan(), needle.AsSpan());
    }

    public static int CountOccurrences(ReadOnlySpan<char> haystack, ReadOnlySpan<char> needle)
    {
        if (haystack.IsEmpty || needle.IsEmpty) return 0;
        int count = 0;
        int step = needle.Length;
        while (true)
        {
            int idx = haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) break;
            count++;
            int next = idx + step;
            if (next >= haystack.Length) break;
            haystack = haystack[next..];
        }
        return count;
    }

    /// <summary>
    /// Fast multi-term check powered by .NET 9 <see cref="SearchValues{T}"/> for zero-allocation hot-loop filtering.
    /// </summary>
    public static bool ContainsAnyTerm(ReadOnlySpan<char> text, SearchValues<string> terms)
        => !text.IsEmpty && text.ContainsAny(terms);

    /// <summary>
    /// Extracts flat plain text from all TextNotes on a page for fast indexed search.
    /// </summary>
    public static string ExtractTypedNotesPlainText(PageDocument doc)
    {
        if (doc.TextNotes.Count == 0) return string.Empty;
        var sb = new StringBuilder();
        for (int i = 0; i < doc.TextNotes.Count; i++)
        {
            string t = doc.TextNotes[i].Text;
            if (!string.IsNullOrWhiteSpace(t))
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(t);
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Matches a single-word or multi-word query against recognized ink words using zero-allocation spans
    /// and .NET 9 <see cref="SearchValues{T}"/>.
    /// </summary>
    public static List<(string MatchKey, List<WorldRect> Rects, WorldRect FocusBounds)> MatchInkWords(
        IReadOnlyList<IndexedInkWord> words,
        string pageId,
        string query)
    {
        var output = new List<(string, List<WorldRect>, WorldRect)>();
        if (words.Count == 0 || string.IsNullOrWhiteSpace(query)) return output;

        var queryTokens = query.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (queryTokens.Length == 0) return output;

        if (queryTokens.Length == 1)
        {
            ReadOnlySpan<char> tokenSpan = queryTokens[0].AsSpan();
            for (int i = 0; i < words.Count; i++)
            {
                var w = words[i];
                bool matched = false;
                for (int c = 0; c < w.Candidates.Count; c++)
                {
                    if (w.Candidates[c].AsSpan().IndexOf(tokenSpan, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        matched = true;
                        break;
                    }
                }
                if (matched)
                {
                    output.Add(($"ink:{pageId}:{i}", [w.BoundsWorld], w.BoundsWorld));
                }
            }
            return output;
        }

        // Multi-word phrase search (sliding window across all candidates)
        var matchedSpans = new HashSet<(int StartWord, int EndWord)>();
        int winLen = queryTokens.Length;
        for (int i = 0; i + winLen <= words.Count; i++)
        {
            bool allMatch = true;
            for (int k = 0; k < winLen; k++)
            {
                ReadOnlySpan<char> qtSpan = queryTokens[k].AsSpan();
                var candList = words[i + k].Candidates;
                bool tokenHit = false;
                for (int c = 0; c < candList.Count; c++)
                {
                    if (candList[c].AsSpan().IndexOf(qtSpan, StringComparison.OrdinalIgnoreCase) >= 0)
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
                double minL = double.PositiveInfinity, minT = double.PositiveInfinity;
                double maxR = double.NegativeInfinity, maxB = double.NegativeInfinity;
                for (int k = 0; k < winLen; k++)
                {
                    var r = words[i + k].BoundsWorld;
                    hitRects.Add(r);
                    if (r.Left < minL) minL = r.Left;
                    if (r.Top < minT) minT = r.Top;
                    if (r.Right > maxR) maxR = r.Right;
                    if (r.Bottom > maxB) maxB = r.Bottom;
                }
                output.Add(($"ink:{pageId}:phrase:{i}", hitRects, new WorldRect(minL, minT, maxR, maxB)));
            }
        }

        // Fallback: joined top candidates (handles merged/split tokens)
        var sb = new StringBuilder();
        var wordSpans = new List<(int Start, int End, int WordIndex, IndexedInkWord Word)>(words.Count);
        for (int i = 0; i < words.Count; i++)
        {
            if (words[i].Candidates.Count == 0) continue;
            if (sb.Length > 0) sb.Append(' ');
            int start = sb.Length;
            sb.Append(words[i].Candidates[0]);
            wordSpans.Add((start, sb.Length, i, words[i]));
        }

        string joined = sb.ToString();
        ReadOnlySpan<char> trimmedSpan = query.Trim().AsSpan();
        int pos = 0;
        while (pos < joined.Length)
        {
            int rel = joined.AsSpan(pos).IndexOf(trimmedSpan, StringComparison.OrdinalIgnoreCase);
            if (rel < 0) break;
            int idx = pos + rel;

            int endIdx = idx + trimmedSpan.Length;
            var hitRects = new List<WorldRect>();
            int firstWord = int.MaxValue;
            int lastWord = -1;
            double minL = double.PositiveInfinity, minT = double.PositiveInfinity;
            double maxR = double.NegativeInfinity, maxB = double.NegativeInfinity;

            foreach (var span in wordSpans)
            {
                if (span.End > idx && span.Start < endIdx)
                {
                    var r = span.Word.BoundsWorld;
                    hitRects.Add(r);
                    if (r.Left < minL) minL = r.Left;
                    if (r.Top < minT) minT = r.Top;
                    if (r.Right > maxR) maxR = r.Right;
                    if (r.Bottom > maxB) maxB = r.Bottom;
                    if (span.WordIndex < firstWord) firstWord = span.WordIndex;
                    if (span.WordIndex > lastWord) lastWord = span.WordIndex;
                }
            }

            if (hitRects.Count > 0 && !matchedSpans.Contains((firstWord, lastWord)))
            {
                output.Add(($"ink:{pageId}:joined:{idx}", hitRects, new WorldRect(minL, minT, maxR, maxB)));
            }

            pos = idx + Math.Max(1, trimmedSpan.Length);
        }

        return output;
    }
}
