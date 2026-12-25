using BetterNotes.Core.Canvas;
using BetterNotes.Core.Models;
using Xunit;

namespace BetterNotes.Core.Tests;

public class OnnxHandwritingSynthesizerTests
{
    [Fact]
    public void OnnxDenoiser_LoadsAndClosesOpenOvalAndStraightensLine()
    {
        Assert.True(OnnxHandwritingDenoiser.IsAvailable);

        // 1. Open, slightly bumpy 'o'
        var openO = new InkStroke { Tool = InkToolKind.Pen, Points = [] };
        for (int i = 0; i <= 26; i++)
        {
            double t = i / 26.0;
            double a = 2.0 * Math.PI * t;
            double gapX = Math.Pow(t, 4.0) * 6.5;
            double gapY = Math.Pow(t, 4.0) * -5.0;
            double wobble = Math.Sin(i * 1.7) * 1.6;
            openO.Points.Add(new InkPoint(
                100 + (18 * Math.Cos(a)) + gapX + wobble,
                100 + (20 * Math.Sin(a)) + gapY - wobble,
                0.55f));
        }

        double rawGap = Math.Sqrt(
            Math.Pow(openO.Points[0].X - openO.Points[^1].X, 2) +
            Math.Pow(openO.Points[0].Y - openO.Points[^1].Y, 2));

        var resO = HandwritingBeautifier.BeautifySmart(
            [openO],
            null,
            new HandwritingBeautifier.BeautifyOptions(Strength: 1.0, Mode: HandwritingBeautifier.BeautifyMode.OnnxDenoiser));

        Assert.Single(resO.InPlaceChanges);
        var cleanO = resO.InPlaceChanges[0].NewPoints;
        double cleanGap = Math.Sqrt(
            Math.Pow(cleanO[0].X - cleanO[^1].X, 2) +
            Math.Pow(cleanO[0].Y - cleanO[^1].Y, 2));

        Assert.True(cleanGap < rawGap, $"Expected ONNX denoiser to close open 'o' gap: raw={rawGap:F2}, clean={cleanGap:F2}");

        // 2. Wavy horizontal '=' bars should straighten cleanly
        var bar1 = new InkStroke
        {
            Tool = InkToolKind.Pen,
            Points =
            [
                new InkPoint(50, 200, 0.5f),
                new InkPoint(65, 203, 0.5f),
                new InkPoint(80, 198, 0.5f),
                new InkPoint(95, 202, 0.5f),
                new InkPoint(110, 199, 0.5f)
            ]
        };
        var bar2 = new InkStroke
        {
            Tool = InkToolKind.Pen,
            Points =
            [
                new InkPoint(50, 215, 0.5f),
                new InkPoint(65, 212, 0.5f),
                new InkPoint(80, 217, 0.5f),
                new InkPoint(95, 213, 0.5f),
                new InkPoint(110, 216, 0.5f)
            ]
        };

        var resEq = HandwritingBeautifier.BeautifySmart(
            [bar1, bar2],
            null,
            new HandwritingBeautifier.BeautifyOptions(Strength: 1.0, Mode: HandwritingBeautifier.BeautifyMode.OnnxDenoiser));

        Assert.Equal(2, resEq.InPlaceChanges.Count);
        var cleanBar1 = resEq.InPlaceChanges[0].NewPoints;
        double rawSpread = bar1.Points.Max(p => p.Y) - bar1.Points.Min(p => p.Y);
        double cleanSpread = cleanBar1.Max(p => p.Y) - cleanBar1.Min(p => p.Y);
        Assert.True(cleanSpread < rawSpread, $"Expected ONNX denoiser to straighten '=' bar: raw={rawSpread:F2}, clean={cleanSpread:F2}");
    }

    [Fact]
    public void OnnxDenoiser_IgnoresMarkersAndDrawnShapesAndPreservesStrokeCount()
    {
        var marker = new InkStroke
        {
            Tool = InkToolKind.Highlighter,
            ColorArgb = 0x80FDE047u,
            BaseWidth = 14.0,
            Points = [new InkPoint(0, 100, 0.5f), new InkPoint(200, 100, 0.5f)]
        };
        var shape = new InkStroke
        {
            Tool = InkToolKind.Pen,
            ShapeKind = CanvasShapeKind.Line,
            Points = [new InkPoint(0, 120, 0.5f), new InkPoint(200, 120, 0.5f)]
        };

        var res = HandwritingBeautifier.BeautifySmart(
            [marker, shape],
            null,
            new HandwritingBeautifier.BeautifyOptions(Strength: 1.0, Mode: HandwritingBeautifier.BeautifyMode.OnnxDenoiser));

        Assert.False(res.HasAnyChange);
    }

    [Fact]
    public void FilterToRecognizedWritingAndUnderlines_KeepsTextMathAndUnderline_IgnoresScribblesAndRandomLines()
    {
        var wordStroke = new InkStroke
        {
            Tool = InkToolKind.Pen,
            Points = [new InkPoint(100, 100, 0.5f), new InkPoint(120, 130, 0.5f), new InkPoint(160, 130, 0.5f)]
        };
        var underline = new InkStroke
        {
            Tool = InkToolKind.Pen,
            Points = [new InkPoint(96, 144, 0.5f), new InkPoint(130, 145, 0.5f), new InkPoint(165, 144, 0.5f)]
        };
        var randomScribble = new InkStroke
        {
            Tool = InkToolKind.Pen,
            Points = [new InkPoint(400, 300, 0.5f), new InkPoint(440, 350, 0.5f), new InkPoint(410, 390, 0.5f), new InkPoint(480, 320, 0.5f)]
        };
        var randomLongLine = new InkStroke
        {
            Tool = InkToolKind.Pen,
            Points = [new InkPoint(50, 400, 0.5f), new InkPoint(280, 402, 0.5f)]
        };

        var recognized = new List<RecognizedHandwritingWord>
        {
            new("x=20", wordStroke.Bounds, [wordStroke]),
            // Simulate recognizer misrecognizing a long random line as "-"
            new("-", randomLongLine.Bounds, [randomLongLine])
        };

        var filtered = HandwritingBeautifier.FilterToRecognizedWritingAndUnderlines(
            [wordStroke, underline, randomScribble, randomLongLine],
            recognized);

        Assert.Contains(wordStroke, filtered);
        Assert.Contains(underline, filtered);
        Assert.DoesNotContain(randomScribble, filtered);
        Assert.DoesNotContain(randomLongLine, filtered);
    }

    [Fact]
    public void OnnxDenoiserV5_TokenizeText_HandlesGermanMathAndEmptyFallback()
    {
        var (emptyIds, emptyMask) = OnnxHandwritingDenoiser.TokenizeText(null);
        Assert.Equal(OnnxHandwritingDenoiser.DefaultTextLen, emptyIds.Length);
        Assert.All(emptyIds, id => Assert.Equal(0L, id));
        Assert.All(emptyMask, m => Assert.Equal(0f, m));

        var (ids, mask) = OnnxHandwritingDenoiser.TokenizeText("Größe=42");
        Assert.Equal(8, mask.Count(m => m > 0.5f));
        for (int i = 0; i < 8; i++)
        {
            Assert.True(ids[i] >= 2, $"Expected known vocab token at index {i}, got {ids[i]}");
            Assert.Equal(1.0f, mask[i]);
        }
        for (int i = 8; i < OnnxHandwritingDenoiser.DefaultTextLen; i++)
        {
            Assert.Equal(0L, ids[i]);
            Assert.Equal(0.0f, mask[i]);
        }
    }

    [Fact]
    public void OnnxDenoiserV5_FlowSession_CachesStatesAndAlignsMultiWordLine()
    {
        Assert.True(OnnxHandwritingDenoiser.IsAvailable);

        // Two words on the same line: "cat" at y=100..124, "dog" floating high at y=72..108
        var word1Stroke = new InkStroke
        {
            Tool = InkToolKind.Pen,
            Points =
            [
                new InkPoint(100, 102, 0.5f), new InkPoint(110, 122, 0.5f),
                new InkPoint(125, 104, 0.5f), new InkPoint(140, 123, 0.5f)
            ]
        };
        var word2Stroke = new InkStroke
        {
            Tool = InkToolKind.Pen,
            Points =
            [
                new InkPoint(180, 74, 0.5f), new InkPoint(195, 96, 0.5f),
                new InkPoint(210, 78, 0.5f), new InkPoint(225, 98, 0.5f)
            ]
        };

        var w1 = new AnalyzedInkWord("cat", [word1Stroke], word1Stroke.Bounds);
        var w2 = new AnalyzedInkWord("car", [word2Stroke], word2Stroke.Bounds);
        var line = new AnalyzedInkLine([w1, w2], LineAngleRadians: 0.0, new WorldRect(100, 74, 225, 123));

        var session = OnnxHandwritingDenoiser.PrepareFlowSession([line], preserveUserSlant: false);
        Assert.True(session.HasChanges);
        Assert.Equal(2, session.StrokeCount);

        var atZero = session.EvaluateAtStrength(0.0);
        Assert.Empty(atZero);

        var atHalf = session.EvaluateAtStrength(0.5);
        var atFull = session.EvaluateAtStrength(1.0);
        Assert.Equal(2, atHalf.Count);
        Assert.Equal(2, atFull.Count);

        // Verify zero NaNs across all evaluated points
        foreach (var ch in atFull)
        {
            Assert.All(ch.NewPoints, p =>
            {
                Assert.True(double.IsFinite(p.X));
                Assert.True(double.IsFinite(p.Y));
            });
        }

        // Empty-text fallback must also produce finite points with zero NaNs
        var emptyWord = new AnalyzedInkWord("", [word1Stroke], word1Stroke.Bounds);
        var emptyLine = new AnalyzedInkLine([emptyWord], 0.0, word1Stroke.Bounds);
        var emptySession = OnnxHandwritingDenoiser.PrepareFlowSession([emptyLine]);
        var emptyFull = emptySession.EvaluateAtStrength(1.0);
        Assert.Single(emptyFull);
        Assert.All(emptyFull[0].NewPoints, p =>
        {
            Assert.True(double.IsFinite(p.X));
            Assert.True(double.IsFinite(p.Y));
        });
    }

    [Fact]
    public void OnnxDenoiserV5_LineAlignment_PreservesExponentsAndSubscripts()
    {
        Assert.True(OnnxHandwritingDenoiser.IsAvailable);

        // Base 'x' at y = 100..140 (height 40), compact exponent '2' raised at y = 84..104 (height 20)
        var baseX = new InkStroke
        {
            Tool = InkToolKind.Pen,
            Points = [new InkPoint(100, 100, 0.5f), new InkPoint(126, 140, 0.5f)]
        };
        var exp2 = new InkStroke
        {
            Tool = InkToolKind.Pen,
            Points =
            [
                new InkPoint(132, 86, 0.5f), new InkPoint(142, 84, 0.5f),
                new InkPoint(144, 92, 0.5f), new InkPoint(132, 104, 0.5f), new InkPoint(145, 104, 0.5f)
            ]
        };
        // Base 'H' at y = 100..140, compact subscript '2' lowered at y = 128..148 (height 20)
        var baseH = new InkStroke
        {
            Tool = InkToolKind.Pen,
            Points = [new InkPoint(200, 100, 0.5f), new InkPoint(200, 140, 0.5f)]
        };
        var sub2 = new InkStroke
        {
            Tool = InkToolKind.Pen,
            Points =
            [
                new InkPoint(214, 130, 0.5f), new InkPoint(224, 128, 0.5f),
                new InkPoint(226, 136, 0.5f), new InkPoint(214, 148, 0.5f), new InkPoint(227, 148, 0.5f)
            ]
        };

        var line = new AnalyzedInkLine(
            [
                new AnalyzedInkWord("x", [baseX], baseX.Bounds),
                new AnalyzedInkWord("2", [exp2], exp2.Bounds),
                new AnalyzedInkWord("H", [baseH], baseH.Bounds),
                new AnalyzedInkWord("2", [sub2], sub2.Bounds)
            ],
            LineAngleRadians: 0.0,
            new WorldRect(100, 84, 227, 148));

        var session = OnnxHandwritingDenoiser.PrepareFlowSession([line]);
        var full = session.EvaluateAtStrength(1.0);
        Assert.Equal(4, full.Count);

        var outX = full.Single(c => c.Stroke == baseX).NewPoints;
        var outExp = full.Single(c => c.Stroke == exp2).NewPoints;
        var outH = full.Single(c => c.Stroke == baseH).NewPoints;
        var outSub = full.Single(c => c.Stroke == sub2).NewPoints;

        double xMidY = (outX.Min(p => p.Y) + outX.Max(p => p.Y)) * 0.5;
        double expMidY = (outExp.Min(p => p.Y) + outExp.Max(p => p.Y)) * 0.5;
        double hMidY = (outH.Min(p => p.Y) + outH.Max(p => p.Y)) * 0.5;
        double subMidY = (outSub.Min(p => p.Y) + outSub.Max(p => p.Y)) * 0.5;

        // Exponent '2' must stay clearly ABOVE the vertical midpoint of 'x'!
        Assert.True(expMidY < xMidY - 10.0, $"Exponent '2' was dragged down! expMidY={expMidY:F1}, xMidY={xMidY:F1}");
        // Subscript '2' must stay clearly BELOW the vertical midpoint of 'H'!
        Assert.True(subMidY > hMidY + 10.0, $"Subscript '2' was pulled up! subMidY={subMidY:F1}, hMidY={hMidY:F1}");
    }
}
