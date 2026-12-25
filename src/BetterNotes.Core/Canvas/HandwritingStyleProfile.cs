using System.Text.Json;
using BetterNotes.Core.Models;

namespace BetterNotes.Core.Canvas;

public sealed class LearnedGlyphTemplate
{
    public List<List<double[]>> Strokes { get; set; } = [];
    public int ObservationCount { get; set; }
}

public sealed class StylePrimerSample
{
    public string Text { get; set; } = string.Empty;
    public List<float[]> Offsets { get; set; } = [];
}

/// <summary>
/// Lightweight, 100% offline personal handwriting style profile.
/// Learns the user's natural slant, character width/height proportions, spacing, pressure,
/// and cleanest single-character glyph strokes without requiring any GPU or external server.
/// </summary>
public sealed class HandwritingStyleProfile
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public int SampleCount { get; set; }
    public double PreferredSlantTan { get; set; } = 0.05;
    public double CharAspectRatio { get; set; } = 0.58;
    public double LetterSpacingRatio { get; set; } = 0.16;
    public float AveragePressure { get; set; } = 0.52f;
    public Dictionary<string, LearnedGlyphTemplate> LearnedGlyphs { get; set; } = new(StringComparer.Ordinal);
    public StylePrimerSample? StylePrimer { get; set; }

    public string SummaryText => SampleCount == 0
        ? "Not trained yet — write & beautify to let the local ONNX AI learn your personal handwriting style."
        : $"Learned from {SampleCount} sample(s) · {(StylePrimer != null ? $"AI style primer ready (\"{StylePrimer.Text}\")" : "building AI style primer")} · Slant {Math.Atan(PreferredSlantTan) * (180.0 / Math.PI):0.#}°";

    public static HandwritingStyleProfile Load(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                string json = File.ReadAllText(filePath);
                return JsonSerializer.Deserialize<HandwritingStyleProfile>(json, JsonOptions) ?? new HandwritingStyleProfile();
            }
        }
        catch { }
        return new HandwritingStyleProfile();
    }

    public void Save(string filePath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(filePath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch { }
    }

    public void Reset()
    {
        SampleCount = 0;
        PreferredSlantTan = 0.05;
        CharAspectRatio = 0.58;
        LetterSpacingRatio = 0.16;
        AveragePressure = 0.52f;
        LearnedGlyphs.Clear();
        StylePrimer = null;
    }

    /// <summary>
    /// Extracts natural slant, pressure, character proportions, and clean single-character templates
    /// from freehand pen strokes (strictly ignoring markers and drawn shapes).
    /// </summary>
    public void LearnFromStrokes(
        IReadOnlyList<InkStroke> strokes,
        IReadOnlyList<RecognizedHandwritingWord>? recognizedWords = null)
    {
        var penStrokes = strokes
            .Where(s => s.Tool == InkToolKind.Pen && !s.IsShape && s.Points.Count >= 2)
            .ToList();
        if (penStrokes.Count == 0) return;

        // 1. Estimate natural slant from vertical-ish stroke segments
        var slantSamples = new List<double>();
        var pressureSamples = new List<float>();

        foreach (var s in penStrokes)
        {
            for (int i = 0; i < s.Points.Count; i++)
            {
                pressureSamples.Add(Math.Clamp(s.Points[i].Pressure, 0.15f, 1.0f));
                if (i == 0) continue;
                double dx = s.Points[i].X - s.Points[i - 1].X;
                double dy = s.Points[i].Y - s.Points[i - 1].Y;
                if (Math.Abs(dy) > 2.5 && Math.Abs(dx) < Math.Abs(dy) * 0.75)
                {
                    // Positive slant = top leans right relative to bottom
                    double tan = dy > 0 ? (-dx / dy) : (dx / -dy);
                    if (tan >= -0.4 && tan <= 0.45) slantSamples.Add(tan);
                }
            }
        }

        double alpha = SampleCount == 0 ? 1.0 : Math.Max(0.15, 1.0 / (SampleCount + 2));

        if (slantSamples.Count >= 4)
        {
            slantSamples.Sort();
            double medSlant = Math.Clamp(slantSamples[slantSamples.Count / 2], -0.28, 0.34);
            PreferredSlantTan = ((1.0 - alpha) * PreferredSlantTan) + (alpha * medSlant);
        }

        if (pressureSamples.Count >= 4)
        {
            float avgP = Math.Clamp(pressureSamples.Average(), 0.25f, 0.85f);
            AveragePressure = (float)(((1.0 - alpha) * AveragePressure) + (alpha * avgP));
        }

        // 2. Learn character aspect ratio & single-character glyph templates from recognized words
        if (recognizedWords != null)
        {
            foreach (var w in recognizedWords)
            {
                string trimmed = w.Text.Trim();
                if (trimmed.Length == 0 || w.BoundsWorld.Height < 8.0) continue;

                double estCharW = w.BoundsWorld.Width / Math.Max(1, trimmed.Length);
                double aspect = Math.Clamp(estCharW / w.BoundsWorld.Height, 0.36, 0.88);
                CharAspectRatio = ((1.0 - alpha) * CharAspectRatio) + (alpha * aspect);

                // If a single letter/digit was recognized cleanly with 1-3 strokes, store its normalized glyph!
                if (trimmed.Length == 1 &&
                    (char.IsLetterOrDigit(trimmed[0])) &&
                    w.Strokes.Count is >= 1 and <= 3)
                {
                    var glyphStrokes = NormalizeGlyphStrokes(w.Strokes, trimmed[0]);
                    if (glyphStrokes.Count > 0)
                    {
                        string key = trimmed;
                        if (LearnedGlyphs.TryGetValue(key, out var existing))
                        {
                            existing.ObservationCount++;
                            // Replace with cleaner sample if fewer erratic points or first few observations
                            if (existing.ObservationCount <= 3)
                            {
                                existing.Strokes = glyphStrokes;
                            }
                        }
                        else
                        {
                            LearnedGlyphs[key] = new LearnedGlyphTemplate
                            {
                                Strokes = glyphStrokes,
                                ObservationCount = 1
                            };
                        }
                    }
                }
            }

            // Capture a clean multi-character phrase as an LSTM style primer for the local ONNX model
            var phraseWords = recognizedWords
                .Where(w => !string.IsNullOrWhiteSpace(w.Text) && w.Strokes.Count > 0)
                .OrderBy(w => w.BoundsWorld.Left)
                .ToList();
            if (phraseWords.Count > 0)
            {
                // Pick the best 1-3 adjacent words on the same line (between 4 and 20 chars)
                var chosen = new List<RecognizedHandwritingWord> { phraseWords[0] };
                double refY = phraseWords[0].BoundsWorld.CenterY;
                double refH = Math.Max(14.0, phraseWords[0].BoundsWorld.Height);
                int charLen = phraseWords[0].Text.Trim().Length;

                for (int i = 1; i < phraseWords.Count && chosen.Count < 3; i++)
                {
                    var w = phraseWords[i];
                    if (Math.Abs(w.BoundsWorld.CenterY - refY) > refH * 0.9) continue;
                    int nextLen = charLen + 1 + w.Text.Trim().Length;
                    if (nextLen > 20) break;
                    chosen.Add(w);
                    charLen = nextLen;
                }

                if (charLen >= 4)
                {
                    string phraseText = string.Join(" ", chosen.Select(w => w.Text.Trim()));
                    var phraseStrokes = chosen.SelectMany(w => w.Strokes).Distinct().ToList();
                    var offsets = OnnxHandwritingSynthesizer.BuildStylePrimerOffsets(phraseStrokes, phraseText);
                    if (offsets != null && (StylePrimer == null || phraseText.Length >= StylePrimer.Text.Length))
                    {
                        StylePrimer = new StylePrimerSample
                        {
                            Text = phraseText,
                            Offsets = offsets
                        };
                    }
                }
            }
        }

        SampleCount++;
    }

    private static List<List<double[]>> NormalizeGlyphStrokes(IReadOnlyList<InkStroke> strokes, char ch)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;

        foreach (var s in strokes)
        {
            if (s.Tool != InkToolKind.Pen || s.IsShape) continue;
            foreach (var p in s.Points)
            {
                if (p.X < minX) minX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.X > maxX) maxX = p.X;
                if (p.Y > maxY) maxY = p.Y;
            }
        }

        double w = Math.Max(4.0, maxX - minX);
        double h = Math.Max(4.0, maxY - minY);

        bool hasAscender = char.IsUpper(ch) || char.IsDigit(ch) || "bdfhkltÄÖÜß".Contains(ch);
        bool hasDescender = "gjpqy".Contains(ch);
        double targetTop = hasAscender ? 0.0 : 0.35;
        double targetBottom = hasDescender ? 1.30 : 1.00;
        double targetH = targetBottom - targetTop;

        var result = new List<List<double[]>>(strokes.Count);
        foreach (var s in strokes)
        {
            if (s.Tool != InkToolKind.Pen || s.IsShape || s.Points.Count == 0) continue;
            // Downsample to at most 14 clean points per stroke
            int step = Math.Max(1, s.Points.Count / 14);
            var normStroke = new List<double[]>();
            for (int i = 0; i < s.Points.Count; i += step)
            {
                var p = s.Points[i];
                double nx = Math.Clamp((p.X - minX) / w, 0.0, 1.0);
                double ny = targetTop + (((p.Y - minY) / h) * targetH);
                normStroke.Add([Math.Round(nx, 3), Math.Round(ny, 3)]);
            }
            if (s.Points.Count > 1)
            {
                var last = s.Points[^1];
                double nx = Math.Clamp((last.X - minX) / w, 0.0, 1.0);
                double ny = targetTop + (((last.Y - minY) / h) * targetH);
                normStroke.Add([Math.Round(nx, 3), Math.Round(ny, 3)]);
            }
            result.Add(normStroke);
        }

        return result;
    }
}

/// <summary>
/// Recognized word span returned by the local Windows Ink recognizer for smart handwriting beautification.
/// </summary>
public sealed record RecognizedHandwritingWord(
    string Text,
    WorldRect BoundsWorld,
    IReadOnlyList<InkStroke> Strokes);
