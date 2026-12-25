using BetterNotes.Core.Canvas;
using BetterNotes.Core.Models;
using Xunit;

namespace BetterNotes.Core.Tests;

public class DtwFontMorpherTests
{
    [Fact]
    public void DtwMorph_ReversedOvalDirection_DoesNotCollapseLoopAtHalfStrength()
    {
        // Draw a clockwise 'o' and morph toward a counter-clockwise 'o'
        var raw = new List<InkPoint>();
        var target = new List<InkPoint>();
        for (int i = 0; i <= 32; i++)
        {
            double aCw = (2.0 * Math.PI * i) / 32.0;
            double aCcw = -(2.0 * Math.PI * i) / 32.0;
            raw.Add(new InkPoint(100 + (18 * Math.Cos(aCw)), 100 + (20 * Math.Sin(aCw)), 0.5f));
            target.Add(new InkPoint(100 + (18 * Math.Cos(aCcw)), 100 + (20 * Math.Sin(aCcw)), 0.5f));
        }

        var mid = DtwFontMorpher.DtwMorphSingleStroke(raw, target, 0.5);
        double minX = mid.Min(p => p.X), maxX = mid.Max(p => p.X);
        double minY = mid.Min(p => p.Y), maxY = mid.Max(p => p.Y);

        // If direction wasn't flipped, the loop would collapse to ~0 height at 50%!
        Assert.True((maxX - minX) > 30.0, $"Loop width collapsed: {maxX - minX:F1}");
        Assert.True((maxY - minY) > 34.0, $"Loop height collapsed: {maxY - minY:F1}");
    }

    [Fact]
    public void DtwMorph_StraightensWavyEqualsAndClosesOpenOval()
    {
        // Wavy horizontal '=' bar
        var wavyBar = new InkStroke
        {
            Tool = InkToolKind.Pen,
            Points =
            [
                new InkPoint(50, 100, 0.5f),
                new InkPoint(65, 103, 0.5f),
                new InkPoint(80, 98, 0.5f),
                new InkPoint(95, 102, 0.5f),
                new InkPoint(110, 101, 0.5f)
            ]
        };

        // Slightly open, bumpy 'o'
        var openO = new InkStroke { Tool = InkToolKind.Pen, Points = [] };
        for (int i = 0; i <= 24; i++)
        {
            double a = (1.85 * Math.PI * i) / 24.0;
            openO.Points.Add(new InkPoint(200 + (16 * Math.Cos(a)), 100 + (18 * Math.Sin(a)), 0.5f));
        }

        var res = HandwritingBeautifier.BeautifySmart(
            [wavyBar, openO],
            null,
            new HandwritingBeautifier.BeautifyOptions(Strength: 1.0, Mode: HandwritingBeautifier.BeautifyMode.DtwFontMorph));

        Assert.Equal(2, res.InPlaceChanges.Count);

        // Bar should be dead-flat horizontal
        var flatBar = res.InPlaceChanges.First(c => c.Stroke.Id == wavyBar.Id).NewPoints;
        double ySpread = flatBar.Max(p => p.Y) - flatBar.Min(p => p.Y);
        Assert.True(ySpread < 0.5, $"Expected straight horizontal bar, got ySpread={ySpread:F2}");

        // Open 'o' should seamlessly close start and end
        var closedO = res.InPlaceChanges.First(c => c.Stroke.Id == openO.Id).NewPoints;
        double gap = Math.Sqrt(Math.Pow(closedO[0].X - closedO[^1].X, 2) + Math.Pow(closedO[0].Y - closedO[^1].Y, 2));
        Assert.True(gap < 0.5, $"Expected seamlessly closed 'o', got gap={gap:F2}");
    }

    [Fact]
    public void DtwMorph_ContinuousFrom0To100AndIgnoresMarkers()
    {
        var stroke = new InkStroke
        {
            Tool = InkToolKind.Pen,
            ColorArgb = 0xFF111827u,
            BaseWidth = 2.0,
            Points =
            [
                new InkPoint(100, 120, 0.5f),
                new InkPoint(120, 100, 0.5f),
                new InkPoint(140, 120, 0.5f),
                new InkPoint(160, 100, 0.5f)
            ]
        };
        var marker = new InkStroke
        {
            Tool = InkToolKind.Highlighter,
            ColorArgb = 0x80FDE047u,
            BaseWidth = 14.0,
            Points = [new InkPoint(100, 110, 0.5f), new InkPoint(200, 110, 0.5f)]
        };
        var word = new RecognizedHandwritingWord("hello", stroke.Bounds, [stroke]);

        var res50 = HandwritingBeautifier.BeautifySmart(
            [stroke, marker],
            [word],
            new HandwritingBeautifier.BeautifyOptions(Strength: 0.5, Mode: HandwritingBeautifier.BeautifyMode.DtwFontMorph));
        var res100 = HandwritingBeautifier.BeautifySmart(
            [stroke, marker],
            [word],
            new HandwritingBeautifier.BeautifyOptions(Strength: 1.0, Mode: HandwritingBeautifier.BeautifyMode.DtwFontMorph));

        Assert.True(res50.HasAnyChange);
        Assert.True(res100.HasAnyChange);
        Assert.DoesNotContain(marker, res100.StrokesToRemove);
        Assert.DoesNotContain(res50.InPlaceChanges, c => c.Stroke.Id == marker.Id);
    }

    [Fact]
    public void DtwMorph_PreservesAndStraightensUnderlineBundledInWordStrokes()
    {
        var letter1 = new InkStroke
        {
            Tool = InkToolKind.Pen,
            Points = [new InkPoint(100, 100, 0.5f), new InkPoint(100, 140, 0.5f), new InkPoint(120, 140, 0.5f)]
        };
        var letter2 = new InkStroke
        {
            Tool = InkToolKind.Pen,
            Points = [new InkPoint(135, 115, 0.5f), new InkPoint(155, 115, 0.5f), new InkPoint(155, 140, 0.5f), new InkPoint(135, 140, 0.5f)]
        };
        var underline = new InkStroke
        {
            Tool = InkToolKind.Pen,
            Points =
            [
                new InkPoint(95, 152, 0.5f),
                new InkPoint(115, 155, 0.5f),
                new InkPoint(135, 150, 0.5f),
                new InkPoint(160, 154, 0.5f)
            ]
        };

        // Windows Ink often bundles the underline right inside word.Strokes!
        var word = new RecognizedHandwritingWord("lo", new WorldRect(95, 100, 160, 155), [letter1, letter2, underline]);

        var res100 = HandwritingBeautifier.BeautifySmart(
            [letter1, letter2, underline],
            [word],
            new HandwritingBeautifier.BeautifyOptions(Strength: 1.0, Mode: HandwritingBeautifier.BeautifyMode.DtwFontMorph));

        // Underline MUST NOT be removed/swallowed into the word!
        Assert.DoesNotContain(underline, res100.StrokesToRemove);
        // Underline MUST be straightened cleanly in place!
        var ulChange = res100.InPlaceChanges.FirstOrDefault(c => c.Stroke.Id == underline.Id);
        Assert.NotNull(ulChange);
        double ulYSpread = ulChange!.NewPoints.Max(p => p.Y) - ulChange.NewPoints.Min(p => p.Y);
        Assert.True(ulYSpread < 0.5, $"Expected crisp flat underline, got ySpread={ulYSpread:F2}");
    }

    [Fact]
    public void DtwMorph_ShiftedOvalWithOppositeStartPoint_TopStaysTopAndLoopStaysOpen()
    {
        // Raw 'o' starts at BOTTOM (angle = +pi/2), clockwise, shifted 28px BELOW target 'o'
        // Target 'o' starts at TOP (angle = -pi/2), counter-clockwise
        var raw = new List<InkPoint>();
        var target = new List<InkPoint>();
        for (int i = 0; i <= 32; i++)
        {
            double aRaw = (Math.PI * 0.5) + ((2.0 * Math.PI * i) / 32.0);
            double aTgt = (-Math.PI * 0.5) - ((2.0 * Math.PI * i) / 32.0);
            raw.Add(new InkPoint(100 + (18 * Math.Cos(aRaw)), 150 + (20 * Math.Sin(aRaw)), 0.5f));
            target.Add(new InkPoint(100 + (18 * Math.Cos(aTgt)), 122 + (20 * Math.Sin(aTgt)), 0.5f));
        }

        var mid = DtwFontMorpher.DtwMorphSingleStroke(raw, target, 0.5);
        double midH = mid.Max(p => p.Y) - mid.Min(p => p.Y);
        double midW = mid.Max(p => p.X) - mid.Min(p => p.X);

        // Starting point raw[0] was at the BOTTOM -> mid[0] MUST remain near the BOTTOM of mid, NOT jump to top!
        double midCenterY = (mid.Max(p => p.Y) + mid.Min(p => p.Y)) * 0.5;
        Assert.True(mid[0].Y > midCenterY + 10.0, $"Bottom start point jumped toward top! mid[0].Y={mid[0].Y:F1}, centerY={midCenterY:F1}");
        Assert.True(midW > 30.0 && midH > 34.0, $"Oval collapsed at 50%: w={midW:F1}, h={midH:F1}");
    }
}
