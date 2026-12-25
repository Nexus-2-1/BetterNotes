using BetterNotes.Core.Canvas;
using BetterNotes.Core.Models;
using Xunit;

namespace BetterNotes.Core.Tests;

public class TokenMeansBankTests
{
    private static InkStroke MakeArchStroke(double offsetX, double offsetY, double noiseAmp, int seed)
    {
        var rng = new Random(seed);
        var pts = new List<InkPoint>();
        for (int i = 0; i <= 32; i++)
        {
            double t = i / 32.0;
            double x = offsetX + (t * 44.0) + ((rng.NextDouble() - 0.5) * 2.0 * noiseAmp);
            double y = offsetY + (28.0 - (28.0 * Math.Sin(Math.PI * t))) + ((rng.NextDouble() - 0.5) * 2.0 * noiseAmp);
            pts.Add(new InkPoint(x, y, 0.55f));
        }
        return new InkStroke
        {
            Tool = InkToolKind.Pen,
            ColorArgb = 0xFF111827u,
            BaseWidth = 2.0,
            Points = pts
        };
    }

    [Fact]
    public void TokenMeans_ReducesMotorNoiseAndScalesContinuouslyWithStrength()
    {
        var bank = new TokenMeansBank();

        // Simulate 12 prior arch strokes written by the user with random motor noise
        var history = new List<InkStroke>();
        for (int i = 0; i < 12; i++)
        {
            history.Add(MakeArchStroke(i * 60.0, 100.0, noiseAmp: 2.2, seed: 100 + i));
        }
        int learned = bank.LearnFromStrokes(history);
        Assert.True(learned >= 12);

        // Now beautify a noisy arch at 0%, 50%, and 100%
        var noisy = MakeArchStroke(0.0, 200.0, noiseAmp: 3.5, seed: 999);
        var res0 = HandwritingBeautifier.BeautifySmart([noisy], null,
            new HandwritingBeautifier.BeautifyOptions(Strength: 0.0, Mode: HandwritingBeautifier.BeautifyMode.TokenMeans, TokenBank: bank));
        var res50 = HandwritingBeautifier.BeautifySmart([noisy], null,
            new HandwritingBeautifier.BeautifyOptions(Strength: 0.5, Mode: HandwritingBeautifier.BeautifyMode.TokenMeans, TokenBank: bank));
        var res100 = HandwritingBeautifier.BeautifySmart([noisy], null,
            new HandwritingBeautifier.BeautifyOptions(Strength: 1.0, Mode: HandwritingBeautifier.BeautifyMode.TokenMeans, TokenBank: bank));

        Assert.False(res0.HasAnyChange);
        Assert.Single(res50.InPlaceChanges);
        Assert.Single(res100.InPlaceChanges);

        // Measure error against the true noiseless arch curve
        static double MeanArchError(List<InkPoint> pts)
        {
            double sum = 0;
            foreach (var p in pts)
            {
                double t = Math.Clamp(p.X / 44.0, 0.0, 1.0);
                double idealY = 200.0 + (28.0 - (28.0 * Math.Sin(Math.PI * t)));
                sum += Math.Abs(p.Y - idealY);
            }
            return sum / pts.Count;
        }

        double errRaw = MeanArchError(noisy.Points);
        double err50 = MeanArchError(res50.InPlaceChanges[0].NewPoints);
        double err100 = MeanArchError(res100.InPlaceChanges[0].NewPoints);

        Assert.True(err100 < errRaw, $"Expected Token Means to reduce noise: raw={errRaw:F2}, 100%={err100:F2}");
        Assert.True(err50 < errRaw, $"Expected 50% Token Means to reduce noise: raw={errRaw:F2}, 50%={err50:F2}");
        Assert.Equal(res50.InPlaceChanges[0].NewPoints.Count, res100.InPlaceChanges[0].NewPoints.Count);
    }

    [Fact]
    public void TokenMeans_IgnoresMarkersAndShapes()
    {
        var bank = new TokenMeansBank();
        var marker = new InkStroke
        {
            Tool = InkToolKind.Highlighter,
            ColorArgb = 0x80FDE047u,
            BaseWidth = 14.0,
            Points = [new InkPoint(0, 50, 0.5f), new InkPoint(100, 50, 0.5f), new InkPoint(200, 50, 0.5f)]
        };
        var shape = new InkStroke
        {
            Tool = InkToolKind.Pen,
            ColorArgb = 0xFF111827u,
            BaseWidth = 2.0,
            ShapeKind = CanvasShapeKind.Line,
            Points = [new InkPoint(0, 100, 0.5f), new InkPoint(150, 100, 0.5f), new InkPoint(300, 100, 0.5f)]
        };

        var res = HandwritingBeautifier.BeautifySmart([marker, shape], null,
            new HandwritingBeautifier.BeautifyOptions(Strength: 1.0, Mode: HandwritingBeautifier.BeautifyMode.TokenMeans, TokenBank: bank));
        Assert.False(res.HasAnyChange);
    }
}
