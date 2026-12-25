using BetterNotes.Core.Models;

namespace BetterNotes.Core.Canvas;

/// <summary>
/// Built-in single-stroke vector handwriting fonts for smart handwriting beautification.
/// Coordinates are normalized with cap/ascender top = 0.0, x-height top = 0.35, baseline = 1.0, descender = 1.32.
/// Supports English, German umlauts (ä/ö/ü/Ä/Ö/Ü/ß), digits, and common punctuation/math symbols.
/// </summary>
public static class HandwritingVectorFonts
{
    public const string FontCleanPrint = "clean-print";
    public const string FontNaturalScript = "natural-script";
    public const string FontCompactMono = "compact-mono";

    public static readonly (string Id, string DisplayName, string Description)[] AvailableFonts =
    [
        (FontNaturalScript, "Connected Cursive", "Flowing, connected cursive handwriting"),
        (FontCleanPrint, "Clean Print", "Neat, upright tablet print handwriting"),
        (FontCompactMono, "Compact Mono", "Uniform, crisp technical note lettering")
    ];

    public sealed record GlyphDef(double AdvanceWidth, double[][][] Strokes);

    /// <summary>
    /// Connected cursive glyph: PrimaryStroke flows continuously from left entry to right exit tail,
    /// while SecondaryStrokes hold dots/crossbars (i-dot, t-bar, umlauts) lifted after the connected chain.
    /// </summary>
    public sealed record CursiveGlyphDef(double AdvanceWidth, double[][] PrimaryStroke, double[][][] SecondaryStrokes);

    private static readonly Dictionary<char, GlyphDef> Glyphs = BuildGlyphTable();
    private static readonly Dictionary<char, CursiveGlyphDef> CursiveGlyphs = BuildCursiveGlyphTable();

    public static GlyphDef? GetGlyph(char c)
    {
        if (Glyphs.TryGetValue(c, out var g)) return g;
        char lower = char.ToLowerInvariant(c);
        if (Glyphs.TryGetValue(lower, out g)) return g;
        return null;
    }

    /// <summary>
    /// Renders a recognized word as smooth, natural <see cref="InkStroke"/>s inside <paramref name="targetBounds"/>,
    /// matching original color &amp; stroke width, and blending between the user's learned personal style and the chosen clean font.
    /// Optionally accepts line-wide shared <paramref name="overrideBaselineY"/> and <paramref name="overrideScale"/>
    /// for typographic anchoring across an entire line of words.
    /// </summary>
    public static List<InkStroke> SynthesizeWordStrokes(
        string text,
        WorldRect targetBounds,
        uint colorArgb,
        double baseWidth,
        string fontId,
        double fontPurity, // 0.0 = strong personal style influence, 1.0 = pure uniform font
        HandwritingStyleProfile? styleProfile,
        double? overrideBaselineY = null,
        double? overrideScale = null)
    {
        var result = new List<InkStroke>();
        if (string.IsNullOrWhiteSpace(text)) return result;

        string normalizedFont = string.IsNullOrWhiteSpace(fontId) ? FontCleanPrint : fontId.Trim().ToLowerInvariant();
        double purity = Math.Clamp(fontPurity, 0.0, 1.0);
        bool useProfile = styleProfile != null && styleProfile.SampleCount > 0;

        // Determine font-specific defaults
        bool isCursive = normalizedFont == FontNaturalScript;
        double fontSlant = normalizedFont switch
        {
            FontNaturalScript => 0.19,
            FontCompactMono => 0.0,
            _ => 0.04
        };
        double fontSpacing = normalizedFont switch
        {
            FontNaturalScript => 0.02, // tight connected ligatures!
            FontCompactMono => 0.18,
            _ => 0.15
        };
        double fontAspectScale = normalizedFont switch
        {
            FontNaturalScript => 0.96,
            FontCompactMono => 1.0,
            _ => 1.0
        };

        // Blend slant, spacing, aspect, and pressure between personal style and pure font
        double slantTan = useProfile
            ? Lerp(styleProfile!.PreferredSlantTan, fontSlant, purity)
            : fontSlant;
        double spacing = isCursive
            ? 0.02 // keep cursive letters connected smoothly
            : (useProfile ? Lerp(styleProfile!.LetterSpacingRatio, fontSpacing, purity) : fontSpacing);
        double aspectScale = useProfile
            ? Lerp(styleProfile!.CharAspectRatio / 0.58, fontAspectScale, purity)
            : fontAspectScale;
        float avgPressure = useProfile
            ? (float)Lerp(styleProfile!.AveragePressure, 0.52, purity)
            : 0.52f;

        // Collect glyphs for the word
        var charInfos = new List<(char Ch, GlyphDef? Def, CursiveGlyphDef? CursiveDef, double Adv)>(text.Length);
        double totalNormWidth = 0.0;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (char.IsWhiteSpace(ch))
            {
                double spaceAdv = 0.42;
                charInfos.Add((ch, null, null, spaceAdv));
                totalNormWidth += spaceAdv;
                continue;
            }

            CursiveGlyphDef? cg = isCursive && CursiveGlyphs.TryGetValue(ch, out var foundC) ? foundC : null;
            var g = GetGlyph(ch);
            double rawAdv = cg?.AdvanceWidth ?? g?.AdvanceWidth ?? 0.52;
            double adv = normalizedFont == FontCompactMono ? 0.60 : rawAdv * aspectScale;
            charInfos.Add((ch, g, cg, adv));
            totalNormWidth += adv;
            if (i + 1 < text.Length && !char.IsWhiteSpace(text[i + 1]))
            {
                totalNormWidth += spacing;
            }
        }

        if (totalNormWidth <= 0.01) return result;

        // Compute scale so the rewritten word fits naturally inside targetBounds without distortion
        double boxH = Math.Max(14.0, targetBounds.Height);
        double boxW = Math.Max(10.0, targetBounds.Width);
        bool hasDescender = text.Any(c => "gjpqy,;_()".Contains(c));
        bool hasAscenderOrCap = text.Any(c => char.IsUpper(c) || char.IsDigit(c) || "bdfhkltÄÖÜß!?()[]/".Contains(c));

        double normTop = hasAscenderOrCap ? 0.0 : 0.30;
        double normBottom = hasDescender ? 1.32 : 1.02;
        double normSpanH = Math.Max(0.55, normBottom - normTop);

        double scaleByH = boxH / normSpanH;
        double scaleByW = (boxW * 1.08) / totalNormWidth;
        double scale = overrideScale ?? Math.Min(scaleByH, scaleByW);
        scale = Math.Clamp(scale, 8.0, Math.Max(22.0, boxH * 1.65));

        double renderedW = totalNormWidth * scale;
        double renderedH = normSpanH * scale;

        // When typographically anchored to a word box (overrideScale != null), gently fit the horizontal
        // width to the user's actual word span (clamped to 0.72x..1.45x so glyphs never look squashed/stretched)
        // so each target letter lands directly on top of the corresponding raw letter!
        double horizFit = 1.0;
        if (overrideScale.HasValue && renderedW > 4.0 && boxW > 8.0 && text.Length >= 2)
        {
            horizFit = Math.Clamp(boxW / renderedW, 0.72, 1.45);
            renderedW *= horizFit;
        }

        double startX = targetBounds.Left + Math.Max(0.0, (boxW - renderedW) * 0.10);
        double baselineY = overrideBaselineY ?? (targetBounds.Top + ((boxH - renderedH) * 0.5) + ((1.0 - normTop) * scale));

        double cursorX = startX;
        double organicAmp = (1.0 - purity) * 0.016 * scale;
        int seed = text.GetHashCode();

        InkPoint MapPt(double nx, double ny, double glyphX, double glyphW, double jitterY)
        {
            double yOff = (ny - 1.0) * scale;
            double wx = glyphX + (nx * glyphW) - (yOff * slantTan);
            double wy = baselineY + yOff + jitterY;
            return new InkPoint(wx, wy, avgPressure);
        }

        void EmitStroke(List<InkPoint> ctrlPts)
        {
            if (ctrlPts.Count == 0) return;
            var smoothPts = ctrlPts.Count >= 3
                ? SubdivideCatmullRom(ctrlPts, samplesPerSegment: 4)
                : (ctrlPts.Count == 2 ? SubdivideLine(ctrlPts[0], ctrlPts[1], steps: 4) : ctrlPts);
            ApplyNaturalPressure(smoothPts, avgPressure);
            var ink = new InkStroke
            {
                Tool = InkToolKind.Pen,
                ColorArgb = colorArgb,
                BaseWidth = Math.Clamp(baseWidth, 1.0, 12.0),
                Points = smoothPts
            };
            ink.RecalculateBounds();
            result.Add(ink);
        }

        // For Connected Cursive, stitch consecutive cursive letters into ONE continuous flowing stroke!
        var activeCursiveChain = new List<InkPoint>();
        var pendingDiacritics = new List<List<InkPoint>>();

        void FlushCursiveChain()
        {
            if (activeCursiveChain.Count > 0)
            {
                EmitStroke(activeCursiveChain);
                activeCursiveChain.Clear();
            }
            foreach (var diac in pendingDiacritics)
            {
                EmitStroke(diac);
            }
            pendingDiacritics.Clear();
        }

        for (int ci = 0; ci < charInfos.Count; ci++)
        {
            var (ch, glyph, cursiveGlyph, adv) = charInfos[ci];
            if (char.IsWhiteSpace(ch) || (glyph == null && cursiveGlyph == null))
            {
                FlushCursiveChain();
                cursorX += adv * scale * horizFit;
                continue;
            }

            double glyphW = adv * scale * horizFit;
            double charJitterY = organicAmp * Math.Sin((ci * 2.17) + (seed & 0xFF));

            if (isCursive && cursiveGlyph != null)
            {
                // Append this letter's primary connected stroke directly into the running word chain!
                for (int pi = 0; pi < cursiveGlyph.PrimaryStroke.Length; pi++)
                {
                    var pt = MapPt(cursiveGlyph.PrimaryStroke[pi][0], cursiveGlyph.PrimaryStroke[pi][1], cursorX, glyphW, charJitterY);
                    if (activeCursiveChain.Count > 0 && pi == 0)
                    {
                        // Smooth midpoint connector from previous letter's exit tail into this letter's entry
                        var prev = activeCursiveChain[^1];
                        if (double.Hypot(pt.X - prev.X, pt.Y - prev.Y) > 1.0)
                        {
                            activeCursiveChain.Add(new InkPoint((prev.X + pt.X) * 0.5, (prev.Y + pt.Y) * 0.5 + (0.04 * scale), avgPressure));
                        }
                    }
                    activeCursiveChain.Add(pt);
                }

                // Queue dots / crossbars to be drawn cleanly after the connected word stroke
                foreach (var sec in cursiveGlyph.SecondaryStrokes)
                {
                    var secPts = new List<InkPoint>(sec.Length);
                    for (int pi = 0; pi < sec.Length; pi++)
                    {
                        secPts.Add(MapPt(sec[pi][0], sec[pi][1], cursorX, glyphW, charJitterY));
                    }
                    pendingDiacritics.Add(secPts);
                }
            }
            else
            {
                FlushCursiveChain();

                // If user has a learned personal glyph for this character and purity < 0.78, use it!
                double[][][]? strokeDefs = null;
                if (useProfile && purity < 0.78 &&
                    styleProfile!.LearnedGlyphs.TryGetValue(ch.ToString(), out var learned) &&
                    learned.Strokes.Count > 0)
                {
                    strokeDefs = learned.Strokes
                        .Select(st => st.Select(pt => new[] { pt[0], pt[1] }).ToArray())
                        .ToArray();
                }
                strokeDefs ??= glyph!.Strokes;

                foreach (var rawStroke in strokeDefs)
                {
                    if (rawStroke.Length == 0) continue;
                    var worldCtrl = new List<InkPoint>(rawStroke.Length);
                    for (int pi = 0; pi < rawStroke.Length; pi++)
                    {
                        worldCtrl.Add(MapPt(rawStroke[pi][0], rawStroke[pi][1], cursorX, glyphW, charJitterY));
                    }
                    EmitStroke(worldCtrl);
                }
            }

            cursorX += glyphW;
            if (ci + 1 < charInfos.Count && !char.IsWhiteSpace(charInfos[ci + 1].Ch))
            {
                cursorX += spacing * scale * horizFit;
            }
        }

        FlushCursiveChain();
        return result;
    }

    private static double Lerp(double a, double b, double t) => a + ((b - a) * t);

    private static List<InkPoint> SubdivideLine(InkPoint a, InkPoint b, int steps)
    {
        var pts = new List<InkPoint>(steps + 1);
        for (int i = 0; i <= steps; i++)
        {
            double t = (double)i / steps;
            pts.Add(new InkPoint(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Pressure));
        }
        return pts;
    }

    private static List<InkPoint> SubdivideCatmullRom(List<InkPoint> ctrl, int samplesPerSegment)
    {
        int n = ctrl.Count;
        var outPts = new List<InkPoint>((n - 1) * samplesPerSegment + 1);
        outPts.Add(ctrl[0]);

        for (int i = 0; i < n - 1; i++)
        {
            var p0 = ctrl[Math.Max(0, i - 1)];
            var p1 = ctrl[i];
            var p2 = ctrl[i + 1];
            var p3 = ctrl[Math.Min(n - 1, i + 2)];

            // Preserve sharp corners by checking angle at p1/p2
            for (int s = 1; s <= samplesPerSegment; s++)
            {
                double t = (double)s / samplesPerSegment;
                double t2 = t * t;
                double t3 = t2 * t;

                double x = 0.5 * ((2.0 * p1.X) +
                                  (-p0.X + p2.X) * t +
                                  (2.0 * p0.X - 5.0 * p1.X + 4.0 * p2.X - p3.X) * t2 +
                                  (-p0.X + 3.0 * p1.X - 3.0 * p2.X + p3.X) * t3);
                double y = 0.5 * ((2.0 * p1.Y) +
                                  (-p0.Y + p2.Y) * t +
                                  (2.0 * p0.Y - 5.0 * p1.Y + 4.0 * p2.Y - p3.Y) * t2 +
                                  (-p0.Y + 3.0 * p1.Y - 3.0 * p2.Y + p3.Y) * t3);
                outPts.Add(new InkPoint(x, y, p1.Pressure));
            }
        }

        return outPts;
    }

    private static void ApplyNaturalPressure(List<InkPoint> pts, float basePressure)
    {
        int n = pts.Count;
        if (n <= 1) return;
        for (int i = 0; i < n; i++)
        {
            double u = (double)i / (n - 1);
            double taper = 1.0;
            if (u < 0.12) taper = 0.72 + (u / 0.12) * 0.28;
            else if (u > 0.88) taper = 0.72 + ((1.0 - u) / 0.12) * 0.28;
            float p = (float)Math.Clamp(basePressure * taper, 0.22, 0.95);
            pts[i] = new InkPoint(pts[i].X, pts[i].Y, p);
        }
    }

    // ==================== VECTOR GLYPH DEFINITIONS ====================

    private static double[][] S(params double[] xy)
    {
        int count = xy.Length / 2;
        var arr = new double[count][];
        for (int i = 0; i < count; i++) arr[i] = [xy[i * 2], xy[i * 2 + 1]];
        return arr;
    }

    private static GlyphDef G(double adv, params double[][][] strokes) => new(adv, strokes);

    private static Dictionary<char, GlyphDef> BuildGlyphTable()
    {
        var d = new Dictionary<char, GlyphDef>
        {
            // Lowercase a-z (x-height 0.35..1.0, ascender 0.0, descender 1.32)
            ['a'] = G(0.56, S(0.86, 0.45, 0.66, 0.35, 0.30, 0.39, 0.10, 0.62, 0.12, 0.88, 0.36, 1.00, 0.68, 0.94, 0.86, 0.74), S(0.86, 0.38, 0.84, 0.88, 0.92, 1.00)),
            ['b'] = G(0.56, S(0.14, 0.00, 0.14, 1.00), S(0.14, 0.56, 0.36, 0.36, 0.70, 0.38, 0.88, 0.60, 0.86, 0.88, 0.62, 1.00, 0.30, 0.96, 0.14, 0.82)),
            ['c'] = G(0.50, S(0.86, 0.48, 0.66, 0.35, 0.32, 0.38, 0.12, 0.62, 0.14, 0.88, 0.38, 1.00, 0.70, 0.98, 0.88, 0.86)),
            ['d'] = G(0.56, S(0.84, 0.54, 0.64, 0.36, 0.30, 0.38, 0.12, 0.62, 0.14, 0.88, 0.38, 1.00, 0.68, 0.95, 0.84, 0.78), S(0.86, 0.00, 0.85, 0.90, 0.92, 1.00)),
            ['e'] = G(0.54, S(0.14, 0.66, 0.86, 0.62, 0.84, 0.44, 0.58, 0.35, 0.26, 0.42, 0.12, 0.66, 0.18, 0.92, 0.46, 1.00, 0.82, 0.92)),
            ['f'] = G(0.38, S(0.84, 0.10, 0.62, 0.00, 0.42, 0.14, 0.40, 1.00), S(0.14, 0.42, 0.78, 0.42)),
            ['g'] = G(0.56, S(0.84, 0.48, 0.62, 0.35, 0.28, 0.38, 0.12, 0.62, 0.14, 0.88, 0.40, 0.98, 0.70, 0.92, 0.84, 0.74), S(0.86, 0.38, 0.84, 1.12, 0.68, 1.30, 0.38, 1.32, 0.16, 1.22)),
            ['h'] = G(0.56, S(0.14, 0.00, 0.14, 1.00), S(0.14, 0.58, 0.36, 0.38, 0.68, 0.38, 0.84, 0.56, 0.86, 1.00)),
            ['i'] = G(0.24, S(0.50, 0.38, 0.50, 0.92, 0.56, 1.00), S(0.48, 0.15, 0.53, 0.18)),
            ['j'] = G(0.28, S(0.58, 0.38, 0.56, 1.14, 0.42, 1.30, 0.18, 1.30), S(0.56, 0.15, 0.61, 0.18)),
            ['k'] = G(0.52, S(0.16, 0.00, 0.16, 1.00), S(0.82, 0.38, 0.20, 0.70), S(0.36, 0.62, 0.86, 1.00)),
            ['l'] = G(0.24, S(0.48, 0.00, 0.48, 0.92, 0.62, 1.00)),
            ['m'] = G(0.82, S(0.08, 0.38, 0.08, 1.00), S(0.08, 0.56, 0.24, 0.37, 0.42, 0.38, 0.50, 0.54, 0.50, 1.00), S(0.50, 0.56, 0.66, 0.37, 0.84, 0.38, 0.92, 0.56, 0.92, 1.00)),
            ['n'] = G(0.56, S(0.14, 0.38, 0.14, 1.00), S(0.14, 0.56, 0.36, 0.37, 0.68, 0.38, 0.84, 0.56, 0.86, 1.00)),
            ['o'] = G(0.56, S(0.50, 0.35, 0.20, 0.44, 0.10, 0.68, 0.20, 0.92, 0.50, 1.00, 0.80, 0.92, 0.90, 0.68, 0.80, 0.44, 0.50, 0.35)),
            ['p'] = G(0.56, S(0.14, 0.38, 0.14, 1.32), S(0.14, 0.54, 0.36, 0.36, 0.70, 0.38, 0.88, 0.60, 0.86, 0.88, 0.62, 1.00, 0.30, 0.96, 0.14, 0.82)),
            ['q'] = G(0.56, S(0.84, 0.50, 0.62, 0.35, 0.28, 0.38, 0.12, 0.62, 0.14, 0.88, 0.40, 1.00, 0.70, 0.94, 0.84, 0.78), S(0.86, 0.38, 0.86, 1.32)),
            ['r'] = G(0.38, S(0.18, 0.38, 0.18, 1.00), S(0.18, 0.58, 0.38, 0.38, 0.72, 0.36, 0.88, 0.44)),
            ['s'] = G(0.48, S(0.84, 0.46, 0.62, 0.35, 0.28, 0.38, 0.16, 0.52, 0.32, 0.64, 0.68, 0.72, 0.86, 0.84, 0.74, 0.98, 0.40, 1.00, 0.14, 0.90)),
            ['t'] = G(0.38, S(0.44, 0.12, 0.44, 0.88, 0.56, 1.00, 0.78, 0.96), S(0.14, 0.40, 0.78, 0.40)),
            ['u'] = G(0.56, S(0.14, 0.38, 0.14, 0.82, 0.30, 0.98, 0.60, 0.98, 0.84, 0.80), S(0.86, 0.38, 0.86, 1.00)),
            ['v'] = G(0.52, S(0.10, 0.38, 0.50, 1.00), S(0.50, 1.00, 0.90, 0.38)),
            ['w'] = G(0.76, S(0.06, 0.38, 0.26, 1.00), S(0.26, 1.00, 0.50, 0.52), S(0.50, 0.52, 0.74, 1.00), S(0.74, 1.00, 0.94, 0.38)),
            ['x'] = G(0.50, S(0.12, 0.38, 0.88, 1.00), S(0.88, 0.38, 0.12, 1.00)),
            ['y'] = G(0.54, S(0.12, 0.38, 0.50, 0.96), S(0.88, 0.38, 0.48, 1.04, 0.28, 1.32)),
            ['z'] = G(0.50, S(0.12, 0.38, 0.88, 0.38), S(0.88, 0.38, 0.12, 1.00), S(0.12, 1.00, 0.88, 1.00)),

            // German umlauts & eszett
            ['ä'] = G(0.56, S(0.86, 0.45, 0.66, 0.35, 0.30, 0.39, 0.10, 0.62, 0.12, 0.88, 0.36, 1.00, 0.68, 0.94, 0.86, 0.74), S(0.86, 0.38, 0.84, 0.88, 0.92, 1.00), S(0.30, 0.16, 0.34, 0.19), S(0.68, 0.16, 0.72, 0.19)),
            ['ö'] = G(0.56, S(0.50, 0.35, 0.20, 0.44, 0.10, 0.68, 0.20, 0.92, 0.50, 1.00, 0.80, 0.92, 0.90, 0.68, 0.80, 0.44, 0.50, 0.35), S(0.30, 0.16, 0.34, 0.19), S(0.68, 0.16, 0.72, 0.19)),
            ['ü'] = G(0.56, S(0.14, 0.38, 0.14, 0.82, 0.30, 0.98, 0.60, 0.98, 0.84, 0.80), S(0.86, 0.38, 0.86, 1.00), S(0.30, 0.16, 0.34, 0.19), S(0.68, 0.16, 0.72, 0.19)),
            ['ß'] = G(0.58, S(0.18, 1.12, 0.18, 0.16, 0.36, 0.00, 0.66, 0.04, 0.76, 0.22, 0.58, 0.42, 0.40, 0.48, 0.74, 0.56, 0.86, 0.78, 0.70, 0.98, 0.42, 1.00)),

            // Uppercase A-Z (0.0..1.0)
            ['A'] = G(0.66, S(0.08, 1.00, 0.50, 0.00), S(0.50, 0.00, 0.92, 1.00), S(0.24, 0.66, 0.76, 0.66)),
            ['B'] = G(0.62, S(0.14, 0.00, 0.14, 1.00), S(0.14, 0.00, 0.62, 0.00, 0.84, 0.14, 0.82, 0.36, 0.58, 0.48, 0.14, 0.48), S(0.14, 0.48, 0.66, 0.48, 0.88, 0.64, 0.86, 0.86, 0.62, 1.00, 0.14, 1.00)),
            ['C'] = G(0.62, S(0.88, 0.18, 0.64, 0.00, 0.30, 0.04, 0.12, 0.32, 0.10, 0.68, 0.28, 0.96, 0.64, 1.00, 0.88, 0.84)),
            ['D'] = G(0.64, S(0.14, 0.00, 0.14, 1.00), S(0.14, 0.00, 0.56, 0.02, 0.86, 0.24, 0.90, 0.50, 0.84, 0.78, 0.56, 0.98, 0.14, 1.00)),
            ['E'] = G(0.56, S(0.16, 0.00, 0.16, 1.00), S(0.16, 0.00, 0.86, 0.00), S(0.16, 0.48, 0.74, 0.48), S(0.16, 1.00, 0.88, 1.00)),
            ['F'] = G(0.54, S(0.16, 0.00, 0.16, 1.00), S(0.16, 0.00, 0.86, 0.00), S(0.16, 0.48, 0.74, 0.48)),
            ['G'] = G(0.66, S(0.88, 0.18, 0.64, 0.00, 0.30, 0.04, 0.12, 0.34, 0.12, 0.70, 0.32, 0.98, 0.68, 1.00, 0.88, 0.84, 0.88, 0.54, 0.54, 0.54)),
            ['H'] = G(0.64, S(0.14, 0.00, 0.14, 1.00), S(0.86, 0.00, 0.86, 1.00), S(0.14, 0.48, 0.86, 0.48)),
            ['I'] = G(0.32, S(0.50, 0.00, 0.50, 1.00), S(0.24, 0.00, 0.76, 0.00), S(0.24, 1.00, 0.76, 1.00)),
            ['J'] = G(0.50, S(0.76, 0.00, 0.76, 0.74, 0.62, 0.96, 0.34, 1.00, 0.14, 0.86)),
            ['K'] = G(0.62, S(0.16, 0.00, 0.16, 1.00), S(0.86, 0.00, 0.18, 0.54), S(0.36, 0.44, 0.88, 1.00)),
            ['L'] = G(0.54, S(0.16, 0.00, 0.16, 1.00), S(0.16, 1.00, 0.86, 1.00)),
            ['M'] = G(0.80, S(0.10, 1.00, 0.10, 0.00), S(0.10, 0.00, 0.50, 0.68), S(0.50, 0.68, 0.90, 0.00), S(0.90, 0.00, 0.90, 1.00)),
            ['N'] = G(0.66, S(0.14, 1.00, 0.14, 0.00), S(0.14, 0.00, 0.86, 1.00), S(0.86, 1.00, 0.86, 0.00)),
            ['O'] = G(0.68, S(0.50, 0.00, 0.20, 0.12, 0.10, 0.50, 0.20, 0.88, 0.50, 1.00, 0.80, 0.88, 0.90, 0.50, 0.80, 0.12, 0.50, 0.00)),
            ['P'] = G(0.60, S(0.16, 0.00, 0.16, 1.00), S(0.16, 0.00, 0.64, 0.02, 0.86, 0.18, 0.84, 0.42, 0.60, 0.54, 0.16, 0.54)),
            ['Q'] = G(0.68, S(0.50, 0.00, 0.20, 0.12, 0.10, 0.50, 0.20, 0.88, 0.50, 1.00, 0.80, 0.88, 0.90, 0.50, 0.80, 0.12, 0.50, 0.00), S(0.60, 0.76, 0.92, 1.04)),
            ['R'] = G(0.62, S(0.16, 0.00, 0.16, 1.00), S(0.16, 0.00, 0.64, 0.02, 0.86, 0.18, 0.84, 0.42, 0.60, 0.54, 0.16, 0.54), S(0.52, 0.54, 0.88, 1.00)),
            ['S'] = G(0.58, S(0.84, 0.16, 0.62, 0.00, 0.26, 0.04, 0.14, 0.24, 0.26, 0.44, 0.72, 0.56, 0.88, 0.74, 0.76, 0.96, 0.38, 1.00, 0.12, 0.86)),
            ['T'] = G(0.60, S(0.08, 0.00, 0.92, 0.00), S(0.50, 0.00, 0.50, 1.00)),
            ['U'] = G(0.64, S(0.14, 0.00, 0.14, 0.74, 0.28, 0.96, 0.50, 1.00, 0.72, 0.96, 0.86, 0.74, 0.86, 0.00)),
            ['V'] = G(0.64, S(0.10, 0.00, 0.50, 1.00), S(0.50, 1.00, 0.90, 0.00)),
            ['W'] = G(0.84, S(0.06, 0.00, 0.26, 1.00), S(0.26, 1.00, 0.50, 0.36), S(0.50, 0.36, 0.74, 1.00), S(0.74, 1.00, 0.94, 0.00)),
            ['X'] = G(0.60, S(0.12, 0.00, 0.88, 1.00), S(0.88, 0.00, 0.12, 1.00)),
            ['Y'] = G(0.62, S(0.10, 0.00, 0.50, 0.50), S(0.90, 0.00, 0.50, 0.50), S(0.50, 0.50, 0.50, 1.00)),
            ['Z'] = G(0.58, S(0.12, 0.00, 0.88, 0.00), S(0.88, 0.00, 0.12, 1.00), S(0.12, 1.00, 0.88, 1.00)),

            ['Ä'] = G(0.66, S(0.08, 1.00, 0.50, 0.08), S(0.50, 0.08, 0.92, 1.00), S(0.24, 0.68, 0.76, 0.68), S(0.32, -0.08, 0.36, -0.05), S(0.64, -0.08, 0.68, -0.05)),
            ['Ö'] = G(0.68, S(0.50, 0.08, 0.20, 0.20, 0.10, 0.54, 0.20, 0.88, 0.50, 1.00, 0.80, 0.88, 0.90, 0.54, 0.80, 0.20, 0.50, 0.08), S(0.32, -0.08, 0.36, -0.05), S(0.64, -0.08, 0.68, -0.05)),
            ['Ü'] = G(0.64, S(0.14, 0.08, 0.14, 0.76, 0.28, 0.96, 0.50, 1.00, 0.72, 0.96, 0.86, 0.76, 0.86, 0.08), S(0.32, -0.08, 0.36, -0.05), S(0.64, -0.08, 0.68, -0.05)),

            // Digits 0-9
            ['0'] = G(0.58, S(0.50, 0.00, 0.20, 0.14, 0.12, 0.50, 0.20, 0.86, 0.50, 1.00, 0.80, 0.86, 0.88, 0.50, 0.80, 0.14, 0.50, 0.00)),
            ['1'] = G(0.42, S(0.24, 0.24, 0.54, 0.00, 0.54, 1.00), S(0.24, 1.00, 0.82, 1.00)),
            ['2'] = G(0.56, S(0.16, 0.24, 0.36, 0.02, 0.68, 0.04, 0.86, 0.24, 0.76, 0.50, 0.14, 1.00, 0.88, 1.00)),
            ['3'] = G(0.56, S(0.18, 0.14, 0.48, 0.00, 0.80, 0.12, 0.80, 0.36, 0.50, 0.48, 0.82, 0.60, 0.86, 0.84, 0.58, 1.00, 0.20, 0.92)),
            ['4'] = G(0.58, S(0.66, 0.00, 0.12, 0.68, 0.90, 0.68), S(0.68, 0.00, 0.68, 1.00)),
            ['5'] = G(0.56, S(0.84, 0.00, 0.22, 0.00, 0.18, 0.46, 0.54, 0.40, 0.84, 0.56, 0.84, 0.84, 0.56, 1.00, 0.18, 0.92)),
            ['6'] = G(0.56, S(0.76, 0.04, 0.44, 0.02, 0.18, 0.28, 0.12, 0.68, 0.24, 0.96, 0.56, 1.00, 0.86, 0.84, 0.84, 0.58, 0.56, 0.46, 0.18, 0.62)),
            ['7'] = G(0.54, S(0.12, 0.00, 0.88, 0.00, 0.34, 1.00)),
            ['8'] = G(0.56, S(0.50, 0.48, 0.20, 0.36, 0.18, 0.14, 0.50, 0.00, 0.82, 0.14, 0.80, 0.36, 0.50, 0.48, 0.16, 0.64, 0.14, 0.86, 0.50, 1.00, 0.86, 0.86, 0.84, 0.64, 0.50, 0.48)),
            ['9'] = G(0.56, S(0.84, 0.34, 0.62, 0.50, 0.28, 0.48, 0.14, 0.28, 0.26, 0.04, 0.60, 0.00, 0.84, 0.18, 0.86, 0.54, 0.72, 0.92, 0.36, 1.00)),

            // Punctuation & math
            ['.'] = G(0.22, S(0.46, 0.94, 0.54, 0.98)),
            [','] = G(0.24, S(0.52, 0.92, 0.44, 1.14)),
            ['!'] = G(0.24, S(0.50, 0.00, 0.50, 0.74), S(0.48, 0.94, 0.54, 0.98)),
            ['?'] = G(0.50, S(0.18, 0.22, 0.38, 0.02, 0.72, 0.04, 0.84, 0.24, 0.72, 0.44, 0.50, 0.56, 0.50, 0.74), S(0.48, 0.94, 0.54, 0.98)),
            [':'] = G(0.22, S(0.46, 0.44, 0.54, 0.48), S(0.46, 0.92, 0.54, 0.96)),
            [';'] = G(0.24, S(0.48, 0.44, 0.54, 0.48), S(0.52, 0.92, 0.42, 1.14)),
            ['-'] = G(0.44, S(0.16, 0.64, 0.84, 0.64)),
            ['–'] = G(0.52, S(0.10, 0.64, 0.90, 0.64)),
            ['_'] = G(0.54, S(0.08, 1.06, 0.92, 1.06)),
            ['+'] = G(0.56, S(0.14, 0.58, 0.86, 0.58), S(0.50, 0.26, 0.50, 0.90)),
            ['='] = G(0.56, S(0.14, 0.46, 0.86, 0.46), S(0.14, 0.72, 0.86, 0.72)),
            ['/'] = G(0.44, S(0.80, 0.00, 0.20, 1.04)),
            ['('] = G(0.32, S(0.72, 0.00, 0.34, 0.28, 0.30, 0.64, 0.46, 0.94, 0.72, 1.12)),
            [')'] = G(0.32, S(0.28, 0.00, 0.66, 0.28, 0.70, 0.64, 0.54, 0.94, 0.28, 1.12)),
            ['\''] = G(0.22, S(0.52, 0.04, 0.46, 0.28)),
            ['"'] = G(0.36, S(0.34, 0.04, 0.30, 0.26), S(0.66, 0.04, 0.62, 0.26)),
            ['%'] = G(0.72, S(0.84, 0.04, 0.16, 0.98), S(0.24, 0.10, 0.14, 0.22, 0.26, 0.34, 0.36, 0.22, 0.24, 0.10), S(0.76, 0.68, 0.66, 0.80, 0.78, 0.92, 0.88, 0.80, 0.76, 0.68)),
            ['&'] = G(0.66, S(0.86, 0.98, 0.26, 0.38, 0.26, 0.14, 0.48, 0.04, 0.64, 0.16, 0.52, 0.38, 0.16, 0.68, 0.24, 0.96, 0.56, 0.98, 0.86, 0.62)),
            ['*'] = G(0.50, S(0.50, 0.16, 0.50, 0.68), S(0.20, 0.30, 0.80, 0.54), S(0.80, 0.30, 0.20, 0.54)),
            ['<'] = G(0.54, S(0.84, 0.26, 0.16, 0.58, 0.84, 0.90)),
            ['>'] = G(0.54, S(0.16, 0.26, 0.84, 0.58, 0.16, 0.90)),
            ['#'] = G(0.62, S(0.36, 0.04, 0.26, 0.98), S(0.74, 0.04, 0.64, 0.98), S(0.12, 0.36, 0.88, 0.36), S(0.10, 0.68, 0.86, 0.68))
        };
        return d;
    }

    private static CursiveGlyphDef CG(double adv, double[][] primary, params double[][][] secondary)
        => new(adv, primary, secondary);

    private static Dictionary<char, CursiveGlyphDef> BuildCursiveGlyphTable()
    {
        return new Dictionary<char, CursiveGlyphDef>
        {
            ['a'] = CG(0.58, S(0.02, 0.80, 0.24, 0.42, 0.56, 0.36, 0.74, 0.48, 0.50, 0.38, 0.22, 0.58, 0.18, 0.88, 0.42, 0.99, 0.68, 0.80, 0.76, 0.42, 0.74, 0.94, 0.98, 0.78)),
            ['b'] = CG(0.56, S(0.02, 0.78, 0.34, 0.26, 0.46, 0.02, 0.26, 0.08, 0.16, 0.52, 0.18, 0.96, 0.48, 0.98, 0.74, 0.78, 0.72, 0.54, 0.52, 0.54, 0.74, 0.64, 0.98, 0.58)),
            ['c'] = CG(0.50, S(0.02, 0.78, 0.32, 0.42, 0.66, 0.36, 0.78, 0.46, 0.46, 0.38, 0.20, 0.62, 0.22, 0.90, 0.48, 1.00, 0.98, 0.78)),
            ['d'] = CG(0.58, S(0.02, 0.78, 0.28, 0.42, 0.62, 0.36, 0.24, 0.56, 0.18, 0.88, 0.42, 0.98, 0.70, 0.72, 0.82, 0.02, 0.76, 0.94, 0.98, 0.78)),
            ['e'] = CG(0.48, S(0.02, 0.78, 0.44, 0.62, 0.68, 0.42, 0.50, 0.35, 0.24, 0.52, 0.22, 0.86, 0.48, 1.00, 0.98, 0.78)),
            ['f'] = CG(0.46, S(0.02, 0.78, 0.38, 0.24, 0.58, 0.00, 0.40, 0.08, 0.34, 0.64, 0.26, 1.24, 0.42, 1.30, 0.56, 1.08, 0.40, 0.76, 0.98, 0.74)),
            ['g'] = CG(0.58, S(0.02, 0.78, 0.28, 0.42, 0.64, 0.36, 0.24, 0.58, 0.20, 0.88, 0.46, 0.98, 0.72, 0.70, 0.76, 0.40, 0.66, 1.24, 0.44, 1.32, 0.28, 1.18, 0.64, 0.90, 0.98, 0.78)),
            ['h'] = CG(0.58, S(0.02, 0.78, 0.30, 0.26, 0.40, 0.02, 0.22, 0.08, 0.16, 0.98, 0.32, 0.56, 0.56, 0.38, 0.72, 0.52, 0.74, 0.96, 0.98, 0.78)),
            ['i'] = CG(0.32, S(0.02, 0.78, 0.42, 0.40, 0.44, 0.94, 0.98, 0.78), S(0.44, 0.15, 0.50, 0.18)),
            ['j'] = CG(0.36, S(0.02, 0.78, 0.48, 0.40, 0.44, 1.24, 0.26, 1.32, 0.16, 1.16, 0.56, 0.88, 0.98, 0.78), S(0.50, 0.15, 0.56, 0.18)),
            ['k'] = CG(0.56, S(0.02, 0.78, 0.28, 0.24, 0.38, 0.02, 0.22, 0.08, 0.16, 0.98, 0.32, 0.58, 0.64, 0.38, 0.70, 0.52, 0.42, 0.66, 0.72, 0.96, 0.98, 0.78)),
            ['l'] = CG(0.38, S(0.02, 0.78, 0.46, 0.26, 0.56, 0.02, 0.36, 0.08, 0.30, 0.60, 0.38, 0.96, 0.98, 0.78)),
            ['m'] = CG(0.84, S(0.02, 0.78, 0.16, 0.40, 0.20, 0.96, 0.32, 0.50, 0.46, 0.38, 0.52, 0.96, 0.64, 0.50, 0.78, 0.38, 0.84, 0.96, 0.98, 0.78)),
            ['n'] = CG(0.58, S(0.02, 0.78, 0.22, 0.40, 0.24, 0.96, 0.44, 0.48, 0.64, 0.38, 0.74, 0.96, 0.98, 0.78)),
            ['o'] = CG(0.56, S(0.02, 0.78, 0.30, 0.40, 0.62, 0.36, 0.78, 0.62, 0.66, 0.96, 0.34, 0.98, 0.18, 0.74, 0.30, 0.42, 0.66, 0.46, 0.98, 0.52)),
            ['p'] = CG(0.58, S(0.02, 0.78, 0.24, 0.38, 0.22, 1.30, 0.24, 0.54, 0.50, 0.38, 0.76, 0.54, 0.72, 0.88, 0.46, 0.98, 0.28, 0.86, 0.64, 0.94, 0.98, 0.78)),
            ['q'] = CG(0.58, S(0.02, 0.78, 0.30, 0.40, 0.66, 0.36, 0.22, 0.60, 0.22, 0.90, 0.48, 0.98, 0.72, 0.66, 0.74, 0.40, 0.70, 1.30, 0.86, 1.12, 0.76, 0.92, 0.98, 0.78)),
            ['r'] = CG(0.46, S(0.02, 0.78, 0.28, 0.40, 0.52, 0.38, 0.70, 0.44, 0.68, 0.94, 0.98, 0.78)),
            ['s'] = CG(0.50, S(0.02, 0.78, 0.42, 0.36, 0.54, 0.44, 0.76, 0.70, 0.64, 0.96, 0.32, 0.98, 0.22, 0.86, 0.62, 0.92, 0.98, 0.78)),
            ['t'] = CG(0.42, S(0.02, 0.78, 0.42, 0.14, 0.44, 0.94, 0.66, 0.98, 0.98, 0.78), S(0.18, 0.42, 0.76, 0.40)),
            ['u'] = CG(0.58, S(0.02, 0.78, 0.22, 0.40, 0.24, 0.90, 0.46, 0.98, 0.72, 0.72, 0.76, 0.40, 0.76, 0.96, 0.98, 0.78)),
            ['v'] = CG(0.54, S(0.02, 0.78, 0.22, 0.40, 0.46, 0.98, 0.74, 0.46, 0.66, 0.54, 0.98, 0.54)),
            ['w'] = CG(0.76, S(0.02, 0.78, 0.16, 0.40, 0.28, 0.98, 0.48, 0.44, 0.62, 0.98, 0.82, 0.44, 0.76, 0.54, 0.98, 0.54)),
            ['x'] = CG(0.52, S(0.02, 0.78, 0.26, 0.40, 0.72, 0.96, 0.98, 0.78), S(0.74, 0.40, 0.22, 0.98)),
            ['y'] = CG(0.56, S(0.02, 0.78, 0.22, 0.40, 0.26, 0.90, 0.50, 0.96, 0.72, 0.42, 0.64, 1.24, 0.42, 1.32, 0.26, 1.16, 0.64, 0.90, 0.98, 0.78)),
            ['z'] = CG(0.52, S(0.02, 0.78, 0.24, 0.40, 0.68, 0.40, 0.24, 0.98, 0.64, 0.96, 0.98, 0.78)),
            ['ä'] = CG(0.58, S(0.02, 0.80, 0.24, 0.42, 0.56, 0.36, 0.74, 0.48, 0.50, 0.38, 0.22, 0.58, 0.18, 0.88, 0.42, 0.99, 0.68, 0.80, 0.76, 0.42, 0.74, 0.94, 0.98, 0.78), S(0.32, 0.16, 0.36, 0.19), S(0.66, 0.16, 0.70, 0.19)),
            ['ö'] = CG(0.56, S(0.02, 0.78, 0.30, 0.40, 0.62, 0.36, 0.78, 0.62, 0.66, 0.96, 0.34, 0.98, 0.18, 0.74, 0.30, 0.42, 0.66, 0.46, 0.98, 0.52), S(0.32, 0.16, 0.36, 0.19), S(0.66, 0.16, 0.70, 0.19)),
            ['ü'] = CG(0.58, S(0.02, 0.78, 0.22, 0.40, 0.24, 0.90, 0.46, 0.98, 0.72, 0.72, 0.76, 0.40, 0.76, 0.96, 0.98, 0.78), S(0.32, 0.16, 0.36, 0.19), S(0.66, 0.16, 0.70, 0.19)),
            ['ß'] = CG(0.60, S(0.02, 0.78, 0.24, 0.16, 0.40, 0.02, 0.28, 0.14, 0.22, 1.10, 0.26, 0.20, 0.50, 0.06, 0.68, 0.24, 0.50, 0.46, 0.76, 0.62, 0.78, 0.88, 0.56, 0.98, 0.98, 0.78))
        };
    }
}
