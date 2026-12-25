using System.Reflection;
using System.Text;
using BetterNotes.Core.Models;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace BetterNotes.Core.Canvas;

/// <summary>
/// 100% local, offline neural handwriting synthesis engine powered by an embedded
/// Alex Graves 3-layer Peephole LSTM + 20-component Mixture Density Network (ONNX).
///
/// Generates genuine, fluid, human-looking connected ink strokes (dx, dy, eos):
/// - Supports a true continuous Neatness / Bias slider (0.0 = loose/expressive .. 1.0 = crisp/neat)
///   fed directly into the ONNX network's bias tensor.
/// - Supports real Style Priming: feeds a short sample of the user's own strokes + text
///   through the LSTM hidden states first so the model continues writing in the user's own style.
/// </summary>
public static class OnnxHandwritingSynthesizer
{
    private const string ModelResourceName = "BetterNotes.Core.Assets.Models.handwriting_synthesis.onnx";

    // Exact 79-character charset from X-rayLaser/pytorch-handwriting-synthesis-toolkit Epoch_52 meta.json
    // Token 0 = <unk>, Tokens 1..79 = Charset[0..78] => alphabet_size = 80.
    private const string Charset = " !\"#%'()+,-./0123456789:;?ABCDEFGHIJKLMNOPQRSTUVWXYZ[abcdefghijklmnopqrstuvwxyz";
    private const int AlphabetSize = 80;
    private const int HiddenSize = 400;
    private const int AttentionComponents = 10;
    private const int MixtureComponents = 20;

    // Exact IAM-OnDB offset normalization constants from Epoch_52 meta.json
    private const float MuX = 8.217162132263184f;
    private const float MuY = 0.1212363988161087f;
    private const float StdX = 42.34926223754883f;
    private const float StdY = 37.07347869873047f;

    private sealed class SessionBundle
    {
        public required InferenceSession Session { get; init; }
        public required string InX { get; init; }
        public required string InC { get; init; }
        public required string InW { get; init; }
        public required string InK { get; init; }
        public required string InH1 { get; init; }
        public required string InC1 { get; init; }
        public required string InH2 { get; init; }
        public required string InC2 { get; init; }
        public required string InH3 { get; init; }
        public required string InC3 { get; init; }
        public required string InBias { get; init; }
    }

    private static readonly Lazy<SessionBundle?> LazySession = new(LoadSession, LazyThreadSafetyMode.ExecutionAndPublication);

    public static bool IsAvailable => LazySession.Value != null;

    private static SessionBundle? LoadSession()
    {
        try
        {
            var asm = typeof(OnnxHandwritingSynthesizer).Assembly;
            using Stream? stream = asm.GetManifestResourceStream(ModelResourceName);
            if (stream == null) return null;

            using var ms = new MemoryStream((int)stream.Length);
            stream.CopyTo(ms);
            byte[] modelBytes = ms.ToArray();

            var opts = new SessionOptions
            {
                IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
                InterOpNumThreads = 1,
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
            };

            var session = new InferenceSession(modelBytes, opts);
            var keys = session.InputMetadata.Keys.ToList();

            string Find(string prefix) =>
                keys.FirstOrDefault(k => k.Equals(prefix, StringComparison.Ordinal))
                ?? keys.First(k => k.StartsWith(prefix + ".", StringComparison.Ordinal));

            return new SessionBundle
            {
                Session = session,
                InX = Find("x"),
                InC = Find("c"),
                InW = Find("w"),
                InK = Find("k"),
                InH1 = Find("h1"),
                InC1 = Find("c1"),
                InH2 = Find("h2"),
                InC2 = Find("c2"),
                InH3 = Find("h3"),
                InC3 = Find("c3"),
                InBias = Find("bias")
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Converts a user's written strokes (for a known recognized phrase) into normalized
    /// IAM-OnDB delta offsets [dxNorm, dyNorm, eos] suitable for LSTM style priming.
    /// </summary>
    public static List<float[]>? BuildStylePrimerOffsets(IReadOnlyList<InkStroke> strokes, string recognizedText)
    {
        string clean = SanitizeText(recognizedText).Trim();
        if (clean.Length < 3 || clean.Length > 28) return null;

        var penStrokes = strokes
            .Where(s => s.Tool == InkToolKind.Pen && !s.IsShape && s.Points.Count >= 2)
            .OrderBy(s => s.Points[0].X)
            .ToList();
        if (penStrokes.Count == 0) return null;

        // Compute stroke bounds to normalize scale to IAM-OnDB vertical scale (~110 units line height)
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (var s in penStrokes)
        {
            foreach (var p in s.Points)
            {
                if (p.X < minX) minX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.X > maxX) maxX = p.X;
                if (p.Y > maxY) maxY = p.Y;
            }
        }

        double h = maxY - minY;
        if (h < 8.0) return null;

        // IAM-OnDB average line height is ~115 units; target ~20 points per character
        double scale = 115.0 / h;
        double targetSpacing = Math.Max(4.0, h * 0.14);

        var rawPts = new List<(double X, double Y, float Eos)>();
        foreach (var s in penStrokes)
        {
            var resampled = ResampleByArcLength(s.Points, targetSpacing);
            if (resampled.Count < 2) continue;
            for (int i = 0; i < resampled.Count; i++)
            {
                float eos = (i == resampled.Count - 1) ? 1.0f : 0.0f;
                rawPts.Add(((resampled[i].X - minX) * scale, (resampled[i].Y - minY) * scale, eos));
            }
        }

        if (rawPts.Count < 12 || rawPts.Count > 240) return null;

        var offsets = new List<float[]>(rawPts.Count);
        double prevX = rawPts[0].X;
        double prevY = rawPts[0].Y;
        for (int i = 0; i < rawPts.Count; i++)
        {
            float dx = (float)(rawPts[i].X - prevX);
            float dy = (float)(rawPts[i].Y - prevY);
            prevX = rawPts[i].X;
            prevY = rawPts[i].Y;

            float dxNorm = Math.Clamp((dx - MuX) / StdX, -6f, 6f);
            float dyNorm = Math.Clamp((dy - MuY) / StdY, -6f, 6f);
            offsets.Add([dxNorm, dyNorm, rawPts[i].Eos]);
        }

        return offsets;
    }

    /// <summary>
    /// Synthesizes natural connected handwriting strokes for a line of text and fits them
    /// cleanly into <paramref name="targetBounds"/> using the user's pen color and width.
    /// </summary>
    /// <param name="text">Recognized text to synthesize.</param>
    /// <param name="targetBounds">World bounding box of the original handwritten line/word.</param>
    /// <param name="colorArgb">Pen color to preserve.</param>
    /// <param name="baseWidth">Pen stroke width to preserve.</param>
    /// <param name="neatness">Continuous 0.0 (loose/expressive) to 1.0 (very neat/consistent).</param>
    /// <param name="styleProfile">Optional user style profile for LSTM style priming.</param>
    /// <param name="useStylePriming">Whether to prime the LSTM with the user's own handwriting sample.</param>
    /// <param name="seed">Deterministic RNG seed (change to sample a fresh natural variation).</param>
    public static List<InkStroke> SynthesizeLine(
        string text,
        WorldRect targetBounds,
        uint colorArgb,
        double baseWidth,
        double neatness = 0.65,
        HandwritingStyleProfile? styleProfile = null,
        bool useStylePriming = true,
        int seed = 42)
    {
        var bundle = LazySession.Value;
        if (bundle == null) return [];

        string cleanText = SanitizeText(text).Trim();
        if (cleanText.Length == 0) return [];

        // Map continuous neatness [0..1] -> Alex Graves bias [0.40 .. 2.35]
        float bias = 0.40f + (float)(Math.Clamp(neatness, 0.0, 1.0) * 1.95);

        // Try primed synthesis first if user has a recorded handwriting primer
        List<List<(double X, double Y)>>? rawStrokes = null;
        if (useStylePriming &&
            styleProfile?.StylePrimer is { Offsets.Count: >= 12 } primer &&
            !string.IsNullOrWhiteSpace(primer.Text))
        {
            rawStrokes = RunSynthesis(bundle, cleanText, bias, seed, primer.Text, primer.Offsets);
        }

        // Fall back to clean unprimed synthesis if no primer or priming produced empty strokes
        if (rawStrokes == null || rawStrokes.Count == 0)
        {
            rawStrokes = RunSynthesis(bundle, cleanText, bias, seed, primerText: null, primerOffsets: null);
        }

        if (rawStrokes == null || rawStrokes.Count == 0) return [];

        return FitStrokesToBounds(rawStrokes, targetBounds, colorArgb, baseWidth, styleProfile);
    }

    private static List<List<(double X, double Y)>>? RunSynthesis(
        SessionBundle bundle,
        string targetText,
        float bias,
        int seed,
        string? primerText,
        List<float[]>? primerOffsets)
    {
        bool isPrimed = !string.IsNullOrWhiteSpace(primerText) && primerOffsets is { Count: >= 12 };
        string fullText = isPrimed
            ? $"{SanitizeText(primerText!).Trim()} {targetText} "
            : $"{targetText} ";

        int seqLen = fullText.Length;
        var cData = EncodeOneHot(fullText);
        var cTensor = new DenseTensor<float>(cData, new[] { 1, seqLen, AlphabetSize });
        var biasTensor = new DenseTensor<float>(new[] { bias }, new[] { 1 });

        var xBuf = new float[3]; // starts at [0, 0, 0]
        var wBuf = new float[AlphabetSize];
        var kBuf = new float[AttentionComponents];
        var h1Buf = new float[HiddenSize];
        var c1Buf = new float[HiddenSize];
        var h2Buf = new float[HiddenSize];
        var c2Buf = new float[HiddenSize];
        var h3Buf = new float[HiddenSize];
        var c3Buf = new float[HiddenSize];

        var rng = new Random(seed);

        // Phase 1: Optional style priming — feed the user's own strokes through the LSTM
        // so the hidden states (h1..h3, c1..c3) capture their personal slant, roundness, and cadence.
        if (isPrimed && primerOffsets != null)
        {
            // Step 0: initial zero input
            StepModel(bundle, xBuf, cTensor, biasTensor, wBuf, kBuf, h1Buf, c1Buf, h2Buf, c2Buf, h3Buf, c3Buf,
                out _, out _, out _, out _, out _, out _);

            for (int t = 0; t < primerOffsets.Count; t++)
            {
                var off = primerOffsets[t];
                xBuf[0] = off[0];
                xBuf[1] = off[1];
                xBuf[2] = off[2];
                StepModel(bundle, xBuf, cTensor, biasTensor, wBuf, kBuf, h1Buf, c1Buf, h2Buf, c2Buf, h3Buf, c3Buf,
                    out _, out _, out _, out _, out _, out _);
            }

            // Ensure last priming step ends with pen-up so target text starts cleanly
            xBuf[2] = 1.0f;
        }

        // Phase 2: Autoregressive generation of targetText
        int maxSteps = Math.Clamp(targetText.Length * 44 + 60, 120, 950);
        var generated = new List<(double Dx, double Dy, bool Eos)>(maxSteps);
        int sentinelSteps = 0;
        int lastCharIdx = seqLen - 1;

        for (int step = 0; step < maxSteps; step++)
        {
            StepModel(bundle, xBuf, cTensor, biasTensor, wBuf, kBuf, h1Buf, c1Buf, h2Buf, c2Buf, h3Buf, c3Buf,
                out float[] pi, out float[] mu, out float[] sd, out float[] ro, out float eosProb, out float[] phi);

            // Check attention window peak to detect end of text cleanly
            int peakChar = ArgMax(phi);
            if (peakChar >= lastCharIdx)
            {
                sentinelSteps++;
            }
            else
            {
                sentinelSteps = 0;
            }

            // Sample mixture component from pi[0..19]
            int m = SampleCategorical(pi, rng);
            float mu1 = mu[m];
            float mu2 = mu[m + MixtureComponents];
            float sd1 = Math.Max(1e-5f, sd[m]);
            float sd2 = Math.Max(1e-5f, sd[m + MixtureComponents]);
            float rho = Math.Clamp(ro[m], -0.995f, 0.995f);

            // Bivariate Gaussian sample via Box-Muller
            SampleStandardNormalPair(rng, out double z1, out double z2);
            double dxNorm = mu1 + (sd1 * z1);
            double dyNorm = mu2 + (sd2 * ((rho * z1) + (Math.Sqrt(1.0 - (rho * rho)) * z2)));

            // Clamp extreme outlier jumps for numerical stability
            dxNorm = Math.Clamp(dxNorm, -6.0, 6.0);
            dyNorm = Math.Clamp(dyNorm, -6.0, 6.0);

            bool eos = rng.NextDouble() < Math.Clamp(eosProb, 0.0f, 1.0f);

            xBuf[0] = (float)dxNorm;
            xBuf[1] = (float)dyNorm;
            xBuf[2] = eos ? 1.0f : 0.0f;

            // Stop once attention has settled on the trailing space sentinel
            if ((eos && sentinelSteps >= 2) || sentinelSteps >= 7)
            {
                if (generated.Count > 0)
                {
                    var last = generated[^1];
                    generated[^1] = (last.Dx, last.Dy, true);
                }
                break;
            }

            double dx = (dxNorm * StdX) + MuX;
            double dy = (dyNorm * StdY) + MuY;
            generated.Add((dx, dy, eos));
        }

        if (generated.Count < 4) return null;

        // Convert delta offsets to absolute polylines split on EOS
        var strokes = new List<List<(double X, double Y)>>();
        var current = new List<(double X, double Y)>();
        double px = 0.0, py = 0.0;

        for (int i = 0; i < generated.Count; i++)
        {
            var (dx, dy, eos) = generated[i];
            px += dx;
            py += dy;
            current.Add((px, py));

            if (eos)
            {
                if (current.Count >= 2)
                {
                    strokes.Add(current);
                }
                current = [];
            }
        }

        if (current.Count >= 2)
        {
            strokes.Add(current);
        }

        return strokes;
    }

    private static void StepModel(
        SessionBundle b,
        float[] xBuf,
        DenseTensor<float> cTensor,
        DenseTensor<float> biasTensor,
        float[] wBuf,
        float[] kBuf,
        float[] h1Buf,
        float[] c1Buf,
        float[] h2Buf,
        float[] c2Buf,
        float[] h3Buf,
        float[] c3Buf,
        out float[] pi,
        out float[] mu,
        out float[] sd,
        out float[] ro,
        out float eosProb,
        out float[] phi)
    {
        var inputs = new List<NamedOnnxValue>(11)
        {
            NamedOnnxValue.CreateFromTensor(b.InX, new DenseTensor<float>(xBuf, [1, 1, 3])),
            NamedOnnxValue.CreateFromTensor(b.InC, cTensor),
            NamedOnnxValue.CreateFromTensor(b.InW, new DenseTensor<float>(wBuf, [1, 1, AlphabetSize])),
            NamedOnnxValue.CreateFromTensor(b.InK, new DenseTensor<float>(kBuf, [1, AttentionComponents])),
            NamedOnnxValue.CreateFromTensor(b.InH1, new DenseTensor<float>(h1Buf, [1, HiddenSize])),
            NamedOnnxValue.CreateFromTensor(b.InC1, new DenseTensor<float>(c1Buf, [1, HiddenSize])),
            NamedOnnxValue.CreateFromTensor(b.InH2, new DenseTensor<float>(h2Buf, [1, HiddenSize])),
            NamedOnnxValue.CreateFromTensor(b.InC2, new DenseTensor<float>(c2Buf, [1, HiddenSize])),
            NamedOnnxValue.CreateFromTensor(b.InH3, new DenseTensor<float>(h3Buf, [1, HiddenSize])),
            NamedOnnxValue.CreateFromTensor(b.InC3, new DenseTensor<float>(c3Buf, [1, HiddenSize])),
            NamedOnnxValue.CreateFromTensor(b.InBias, biasTensor)
        };

        using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = b.Session.Run(inputs);

        pi = [];
        mu = [];
        sd = [];
        ro = [];
        eosProb = 0f;
        phi = [];

        foreach (var r in results)
        {
            var span = r.AsTensor<float>().ToArray();
            switch (r.Name)
            {
                case "pi": pi = span; break;
                case "mu": mu = span; break;
                case "sd": sd = span; break;
                case "ro": ro = span; break;
                case "eos": eosProb = span.Length > 0 ? span[0] : 0f; break;
                case "w": Array.Copy(span, wBuf, Math.Min(span.Length, wBuf.Length)); break;
                case "k": Array.Copy(span, kBuf, Math.Min(span.Length, kBuf.Length)); break;
                case "h1": Array.Copy(span, h1Buf, Math.Min(span.Length, h1Buf.Length)); break;
                case "c1": Array.Copy(span, c1Buf, Math.Min(span.Length, c1Buf.Length)); break;
                case "h2": Array.Copy(span, h2Buf, Math.Min(span.Length, h2Buf.Length)); break;
                case "c2": Array.Copy(span, c2Buf, Math.Min(span.Length, c2Buf.Length)); break;
                case "h3": Array.Copy(span, h3Buf, Math.Min(span.Length, h3Buf.Length)); break;
                case "c3": Array.Copy(span, c3Buf, Math.Min(span.Length, c3Buf.Length)); break;
                case "phi": phi = span; break;
            }
        }
    }

    private static List<InkStroke> FitStrokesToBounds(
        List<List<(double X, double Y)>> rawStrokes,
        WorldRect targetBounds,
        uint colorArgb,
        double baseWidth,
        HandwritingStyleProfile? styleProfile)
    {
        // 1. Gently de-tilt the generated line so the baseline is crisp and horizontal
        var allPts = rawStrokes.SelectMany(s => s).ToList();
        if (allPts.Count < 2) return [];

        double meanX = allPts.Average(p => p.X);
        double meanY = allPts.Average(p => p.Y);
        double cov = 0, varX = 0;
        foreach (var p in allPts)
        {
            double dx = p.X - meanX;
            cov += dx * (p.Y - meanY);
            varX += dx * dx;
        }
        double angle = varX > 1e-3 ? Math.Clamp(Math.Atan2(cov, varX), -0.25, 0.25) : 0.0;
        double cosA = Math.Cos(-angle);
        double sinA = Math.Sin(-angle);

        var leveled = new List<List<(double X, double Y)>>(rawStrokes.Count);
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;

        foreach (var s in rawStrokes)
        {
            var ls = new List<(double X, double Y)>(s.Count);
            foreach (var p in s)
            {
                double dx = p.X - meanX;
                double dy = p.Y - meanY;
                double rx = (dx * cosA) - (dy * sinA);
                double ry = (dx * sinA) + (dy * cosA);
                ls.Add((rx, ry));
                if (rx < minX) minX = rx;
                if (ry < minY) minY = ry;
                if (rx > maxX) maxX = rx;
                if (ry > maxY) maxY = ry;
            }
            leveled.Add(ls);
        }

        double genW = Math.Max(1.0, maxX - minX);
        double genH = Math.Max(1.0, maxY - minY);

        // Preserve natural aspect ratio! Scale primarily by target line height,
        // and only gently compress horizontally if it would vastly exceed the original line width.
        double targetH = Math.Max(16.0, targetBounds.Height);
        double scaleY = targetH / genH;
        double scaleX = scaleY;

        double projectedW = genW * scaleX;
        double maxAllowedW = Math.Max(targetBounds.Width * 1.25, targetBounds.Width + (targetH * 1.5));
        if (projectedW > maxAllowedW && projectedW > 1.0)
        {
            scaleX *= maxAllowedW / projectedW;
        }

        double offsetX = targetBounds.Left - (minX * scaleX);
        double offsetY = targetBounds.Top + ((targetBounds.Height - (genH * scaleY)) * 0.5) - (minY * scaleY);
        float avgPressure = styleProfile != null ? Math.Clamp(styleProfile.AveragePressure, 0.35f, 0.72f) : 0.52f;

        var result = new List<InkStroke>(leveled.Count);
        foreach (var s in leveled)
        {
            // Light 1-pass Chaikin smoothing so discrete MDN steps render as silky-smooth ink curves
            var smooth = ChaikinSmooth(s);
            var inkPts = new List<InkPoint>(smooth.Count);
            for (int i = 0; i < smooth.Count; i++)
            {
                double wx = (smooth[i].X * scaleX) + offsetX;
                double wy = (smooth[i].Y * scaleY) + offsetY;
                float taper = (i == 0 || i == smooth.Count - 1) ? 0.72f : 1.0f;
                inkPts.Add(new InkPoint(wx, wy, avgPressure * taper));
            }

            if (inkPts.Count < 2) continue;

            var stroke = new InkStroke
            {
                Tool = InkToolKind.Pen,
                ColorArgb = colorArgb,
                BaseWidth = baseWidth,
                Points = inkPts
            };
            result.Add(stroke);
        }

        return result;
    }

    private static List<(double X, double Y)> ChaikinSmooth(List<(double X, double Y)> pts)
    {
        if (pts.Count < 3) return pts;
        var outPts = new List<(double X, double Y)>(pts.Count * 2);
        outPts.Add(pts[0]);
        for (int i = 0; i < pts.Count - 1; i++)
        {
            var a = pts[i];
            var b = pts[i + 1];
            outPts.Add(((a.X * 0.75) + (b.X * 0.25), (a.Y * 0.75) + (b.Y * 0.25)));
            outPts.Add(((a.X * 0.25) + (b.X * 0.75), (a.Y * 0.25) + (b.Y * 0.75)));
        }
        outPts.Add(pts[^1]);
        return outPts;
    }

    private static List<InkPoint> ResampleByArcLength(List<InkPoint> pts, double spacing)
    {
        if (pts.Count <= 2) return pts;
        var result = new List<InkPoint> { pts[0] };
        double accum = 0.0;
        var prev = pts[0];
        for (int i = 1; i < pts.Count; i++)
        {
            var cur = pts[i];
            double dx = cur.X - prev.X;
            double dy = cur.Y - prev.Y;
            double dist = Math.Sqrt((dx * dx) + (dy * dy));
            if (accum + dist >= spacing)
            {
                result.Add(cur);
                accum = 0.0;
            }
            else
            {
                accum += dist;
            }
            prev = cur;
        }
        if (result[^1].X != pts[^1].X || result[^1].Y != pts[^1].Y)
        {
            result.Add(pts[^1]);
        }
        return result;
    }

    private static float[] EncodeOneHot(string text)
    {
        var data = new float[text.Length * AlphabetSize];
        for (int i = 0; i < text.Length; i++)
        {
            int idx = Charset.IndexOf(text[i]);
            int token = idx >= 0 ? idx + 1 : 0;
            data[(i * AlphabetSize) + token] = 1.0f;
        }
        return data;
    }

    public static string SanitizeText(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new StringBuilder(text.Length);
        foreach (char ch in text)
        {
            switch (ch)
            {
                case 'ä': sb.Append('a'); break;
                case 'ö': sb.Append('o'); break;
                case 'ü': sb.Append('u'); break;
                case 'Ä': sb.Append('A'); break;
                case 'Ö': sb.Append('O'); break;
                case 'Ü': sb.Append('U'); break;
                case 'ß': sb.Append("ss"); break;
                case 'é': case 'è': case 'ê': case 'ë': sb.Append('e'); break;
                case 'á': case 'à': case 'â': sb.Append('a'); break;
                case 'ó': case 'ò': case 'ô': sb.Append('o'); break;
                case 'ú': case 'ù': case 'û': sb.Append('u'); break;
                case '’': case '‘': sb.Append('\''); break;
                case '“': case '”': sb.Append('"'); break;
                case '–': case '—': sb.Append('-'); break;
                case '\r': case '\n': case '\t': sb.Append(' '); break;
                default:
                    if (Charset.IndexOf(ch) >= 0) sb.Append(ch);
                    else if (char.IsWhiteSpace(ch)) sb.Append(' ');
                    break;
            }
        }
        return sb.ToString();
    }

    private static int ArgMax(float[] arr)
    {
        if (arr.Length == 0) return 0;
        int bestIdx = 0;
        float bestVal = arr[0];
        for (int i = 1; i < arr.Length; i++)
        {
            if (arr[i] > bestVal)
            {
                bestVal = arr[i];
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    private static int SampleCategorical(float[] probs, Random rng)
    {
        double sum = 0.0;
        for (int i = 0; i < probs.Length; i++)
        {
            if (probs[i] > 0f && !float.IsNaN(probs[i])) sum += probs[i];
        }
        if (sum <= 1e-9) return 0;

        double target = rng.NextDouble() * sum;
        double acc = 0.0;
        for (int i = 0; i < probs.Length; i++)
        {
            if (probs[i] > 0f && !float.IsNaN(probs[i])) acc += probs[i];
            if (acc >= target) return i;
        }
        return probs.Length - 1;
    }

    private static void SampleStandardNormalPair(Random rng, out double z1, out double z2)
    {
        double u1 = Math.Max(1e-12, rng.NextDouble());
        double u2 = rng.NextDouble();
        double mag = Math.Sqrt(-2.0 * Math.Log(u1));
        double theta = 2.0 * Math.PI * u2;
        z1 = mag * Math.Cos(theta);
        z2 = mag * Math.Sin(theta);
    }
}
