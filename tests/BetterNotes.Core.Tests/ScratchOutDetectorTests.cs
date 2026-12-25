using BetterNotes.Core.Canvas;
using BetterNotes.Core.Models;
using Xunit;

namespace BetterNotes.Core.Tests;

public class ScratchOutDetectorTests
{
    private static InkStroke MakeStroke(InkToolKind tool, params (double X, double Y)[] pts)
    {
        var s = new InkStroke
        {
            Tool = tool,
            BaseWidth = 2.6,
            Points = pts.Select(p => new InkPoint(p.X, p.Y, 0.5f)).ToList()
        };
        s.RecalculateBounds();
        return s;
    }

    private static InkStroke MakeDenseZigZag(
        InkToolKind tool,
        params (double X, double Y)[] vertices)
    {
        var pts = new List<InkPoint>();
        for (int i = 0; i < vertices.Length - 1; i++)
        {
            var a = vertices[i];
            var b = vertices[i + 1];
            const int steps = 6;
            for (int k = 0; k < steps; k++)
            {
                double t = (double)k / steps;
                pts.Add(new InkPoint(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, 0.5f));
            }
        }
        var last = vertices[^1];
        pts.Add(new InkPoint(last.X, last.Y, 0.5f));

        var s = new InkStroke { Tool = tool, BaseWidth = 2.6, Points = pts };
        s.RecalculateBounds();
        return s;
    }

    [Fact]
    public void HorizontalScribbleOverWord_DetectsCrossedStrokesAndNestedIDot()
    {
        var letterH = MakeStroke(InkToolKind.Pen, (20, 10), (20, 50));
        var letterIStem = MakeStroke(InkToolKind.Pen, (50, 26), (50, 50));
        var letterIDot = MakeStroke(InkToolKind.Pen, (50, 18), (51, 18));
        var untouchedFarWord = MakeStroke(InkToolKind.Pen, (300, 10), (300, 50));

        // 4 sweeps back and forth horizontally across (10..70, y=15..45)
        var scribble = MakeDenseZigZag(InkToolKind.Pen,
            (10, 16), (70, 20), (12, 28), (72, 34), (10, 44));

        var targets = ScratchOutDetector.DetectTargets(
            scribble,
            [letterH, letterIStem, letterIDot, untouchedFarWord]);

        Assert.Contains(letterH, targets);
        Assert.Contains(letterIStem, targets);
        Assert.Contains(letterIDot, targets);
        Assert.DoesNotContain(untouchedFarWord, targets);
    }

    [Fact]
    public void DiagonalScribbleOverInk_DetectsTargetsAt45Degrees()
    {
        var existing = MakeStroke(InkToolKind.Pen, (40, 20), (40, 80));

        // Diagonal back-and-forth sweeps (~45 deg) across the stroke
        var diagonalScribble = MakeDenseZigZag(InkToolKind.Pen,
            (15, 25), (65, 65),
            (20, 35), (70, 75),
            (18, 45), (68, 85));

        var targets = ScratchOutDetector.DetectTargets(diagonalScribble, [existing]);
        Assert.Single(targets);
        Assert.Same(existing, targets[0]);
    }

    [Fact]
    public void VerticalScribbleOverHorizontalLine_DetectsTarget()
    {
        var horizontal = MakeStroke(InkToolKind.Pen, (10, 50), (90, 50));

        var verticalScribble = MakeDenseZigZag(InkToolKind.Pen,
            (25, 20), (30, 80),
            (40, 20), (45, 80),
            (55, 20), (60, 80));

        var targets = ScratchOutDetector.DetectTargets(verticalScribble, [horizontal]);
        Assert.Single(targets);
        Assert.Same(horizontal, targets[0]);
    }

    [Fact]
    public void MarkerHighlighterScribble_NeverTriggersScratchOut()
    {
        var existing = MakeStroke(InkToolKind.Pen, (30, 10), (30, 50));

        var markerScribble = MakeDenseZigZag(InkToolKind.Highlighter,
            (10, 16), (70, 20), (12, 28), (72, 34), (10, 44));

        var targets = ScratchOutDetector.DetectTargets(markerScribble, [existing]);
        Assert.Empty(targets);
    }

    [Fact]
    public void ScribbleOnEmptyCanvas_DoesNotTriggerErase()
    {
        var farStroke = MakeStroke(InkToolKind.Pen, (500, 500), (550, 500));

        var scribble = MakeDenseZigZag(InkToolKind.Pen,
            (10, 16), (70, 20), (12, 28), (72, 34), (10, 44));

        var targets = ScratchOutDetector.DetectTargets(scribble, [farStroke]);
        Assert.Empty(targets);
    }

    [Fact]
    public void SingleCrossOutLineOrLetterZ_DoesNotTriggerFalsePositive()
    {
        var existing = MakeStroke(InkToolKind.Pen, (40, 10), (40, 60));

        // Single straight cross-out line
        var singleLine = MakeDenseZigZag(InkToolKind.Pen, (10, 35), (80, 35));
        Assert.Empty(ScratchOutDetector.DetectTargets(singleLine, [existing]));

        // Letter 'Z' (only 2 reversals)
        var letterZ = MakeDenseZigZag(InkToolKind.Pen,
            (15, 15), (65, 15), (15, 55), (65, 55));
        Assert.Empty(ScratchOutDetector.DetectTargets(letterZ, [existing]));
    }

    [Fact]
    public void SmallSingleDigitScratchOut_WorksCleanly()
    {
        var smallDigit = MakeStroke(InkToolKind.Pen, (100, 100), (112, 100), (106, 112), (114, 122), (100, 122));

        var smallScribble = MakeDenseZigZag(InkToolKind.Pen,
            (96, 102), (118, 105), (96, 110), (118, 114), (96, 120));

        var targets = ScratchOutDetector.DetectTargets(smallScribble, [smallDigit]);
        Assert.Single(targets);
        Assert.Same(smallDigit, targets[0]);
    }

    [Fact]
    public void FastContinuousCursiveWordTouchingUnderline_DoesNotFalseTrigger()
    {
        // Existing horizontal underline right below where user writes fast continuous cursive "minimum"
        var underline = MakeStroke(InkToolKind.Pen, (20, 52), (240, 52));

        // Fast continuous cursive arches marching from left to right across the underline (oscillating up/down!)
        var cursivePts = new List<InkPoint>();
        for (int i = 0; i <= 120; i++)
        {
            double t = i / 120.0;
            double x = 25 + (t * 200.0);
            double y = 38 + Math.Sin(t * Math.PI * 12.0) * 16.0; // 6 arches dipping across y=52
            cursivePts.Add(new InkPoint(x, y, 0.5f));
        }
        var cursiveWord = new InkStroke { Tool = InkToolKind.Pen, BaseWidth = 2.4, Points = cursivePts };
        cursiveWord.RecalculateBounds();

        Assert.Empty(ScratchOutDetector.DetectTargets(cursiveWord, [underline]));
    }

    [Fact]
    public void FastCursiveLoopsOverExistingInk_DoesNotFalseTrigger()
    {
        var existing = MakeStroke(InkToolKind.Pen, (40, 40), (140, 40));

        // Continuous cursive "eeee" loops (curved, non-parallel)
        var loopPts = new List<InkPoint>();
        for (int i = 0; i <= 100; i++)
        {
            double a = (i / 100.0) * Math.PI * 8.0;
            double x = 40 + (i * 1.0) + Math.Cos(a) * 12.0;
            double y = 40 + Math.Sin(a) * 16.0;
            loopPts.Add(new InkPoint(x, y, 0.5f));
        }
        var loops = new InkStroke { Tool = InkToolKind.Pen, BaseWidth = 2.4, Points = loopPts };
        loops.RecalculateBounds();

        Assert.Empty(ScratchOutDetector.DetectTargets(loops, [existing]));
    }
}
