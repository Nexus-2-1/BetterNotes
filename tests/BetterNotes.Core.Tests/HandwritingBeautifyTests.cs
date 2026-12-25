using BetterNotes.Core.Canvas;
using BetterNotes.Core.History;
using BetterNotes.Core.Models;
using Xunit;

namespace BetterNotes.Core.Tests;

public class HandwritingBeautifyTests
{
    [Fact]
    public void BeautifySmart_StrictlyIgnoresMarkersAndDrawnShapes()
    {
        var marker = new InkStroke
        {
            Tool = InkToolKind.Highlighter,
            ColorArgb = 0x60FDE047,
            BaseWidth = 14.0,
            Points = [new(10, 100, 0.5f), new(120, 104, 0.5f), new(240, 101, 0.5f)]
        };
        var rectShape = new InkStroke
        {
            Tool = InkToolKind.Pen,
            ShapeKind = CanvasShapeKind.Rectangle,
            ColorArgb = 0xFF1E293B,
            BaseWidth = 2.5,
            Points = [new(50, 50), new(200, 50), new(200, 140), new(50, 140), new(50, 50)]
        };
        var penStroke = new InkStroke
        {
            Tool = InkToolKind.Pen,
            ColorArgb = 0xFF1E293B,
            BaseWidth = 2.5,
            Points = [new(10, 200, 0.5f), new(22, 205, 0.6f), new(35, 198, 0.5f), new(48, 203, 0.5f), new(62, 199, 0.5f)]
        };

        // Markers & shapes alone -> zero changes!
        var onlyIgnored = HandwritingBeautifier.BeautifySmart(
            [marker, rectShape],
            recognizedWords: null,
            new HandwritingBeautifier.BeautifyOptions(Strength: 1.0));
        Assert.False(onlyIgnored.HasAnyChange);

        // Mixed selection -> only penStroke is touched; marker & rectShape are never in remove/change lists!
        var mixed = HandwritingBeautifier.BeautifySmart(
            [marker, rectShape, penStroke],
            recognizedWords: null,
            new HandwritingBeautifier.BeautifyOptions(Strength: 0.4));
        Assert.True(mixed.HasAnyChange);
        Assert.Empty(mixed.StrokesToRemove);
        Assert.DoesNotContain(mixed.InPlaceChanges, c => ReferenceEquals(c.Stroke, marker) || ReferenceEquals(c.Stroke, rectShape));
        Assert.Contains(mixed.InPlaceChanges, c => ReferenceEquals(c.Stroke, penStroke));
    }

    [Fact]
    public void BeautifySmart_StrengthZero_MakesNoChanges()
    {
        var pen = new InkStroke
        {
            Tool = InkToolKind.Pen,
            Points = [new(10, 10), new(30, 15), new(50, 12), new(70, 16)]
        };

        var res = HandwritingBeautifier.BeautifySmart(
            [pen],
            recognizedWords: [new RecognizedHandwritingWord("Hi", new WorldRect(10, 10, 70, 30), [pen])],
            new HandwritingBeautifier.BeautifyOptions(Strength: 0.0));

        Assert.False(res.HasAnyChange);
    }

    [Theory]
    [InlineData(HandwritingVectorFonts.FontCleanPrint)]
    [InlineData(HandwritingVectorFonts.FontNaturalScript)]
    [InlineData(HandwritingVectorFonts.FontCompactMono)]
    public void BeautifySmart_HighStrength_RewritesRecognizedWordIncludingGermanUmlautsAndSupportsUndo(string fontId)
    {
        var doc = new PageDocument { PageId = "p1" };
        var origStroke = new InkStroke
        {
            Tool = InkToolKind.Pen,
            ColorArgb = 0xFF2563EB,
            BaseWidth = 3.2,
            Points = [new(100, 100, 0.5f), new(180, 120, 0.5f), new(260, 105, 0.5f)]
        };
        origStroke.RecalculateBounds();
        doc.Strokes.Add(origStroke);

        var recognized = new List<RecognizedHandwritingWord>
        {
            new("Übung 1!", new WorldRect(100, 90, 260, 130), [origStroke])
        };

        var res = HandwritingBeautifier.BeautifySmart(
            [origStroke],
            recognized,
            new HandwritingBeautifier.BeautifyOptions(
                Strength: 1.0,
                FontStyle: fontId,
                Mode: HandwritingBeautifier.BeautifyMode.RewriteInFont));

        Assert.Single(res.StrokesToRemove);
        Assert.True(res.StrokesToAdd.Count >= 2);
        Assert.All(res.StrokesToAdd, s =>
        {
            Assert.Equal(InkToolKind.Pen, s.Tool);
            Assert.Equal(0xFF2563EBu, s.ColorArgb);
            Assert.Equal(3.2, s.BaseWidth, precision: 2);
            Assert.True(s.Points.Count >= 2);
        });

        // Verify single-step Execute & Undo restores exact original stroke
        var history = new UndoRedoManager();
        history.Execute(new ReplaceBeautifiedStrokesAction(
            doc,
            res.StrokesToRemove,
            res.StrokesToAdd,
            res.InPlaceChanges.Select(c => (c.Stroke, c.OldPoints, c.NewPoints)).ToList()));

        Assert.DoesNotContain(origStroke, doc.Strokes);
        Assert.Equal(res.StrokesToAdd.Count, doc.Strokes.Count);

        history.Undo();
        Assert.Single(doc.Strokes);
        Assert.Same(origStroke, doc.Strokes[0]);
    }

    [Fact]
    public void HandwritingStyleProfile_LearnsSlantPressureAndGlyphs_AndPersistsToDisk()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"bn_style_{Guid.NewGuid():N}.json");
        try
        {
            var profile = new HandwritingStyleProfile();
            Assert.Equal(0, profile.SampleCount);

            // Slanted downstroke: top-right (110, 100) -> bottom-left (100, 150) => positive slant ~ +0.20
            var slantedStroke = new InkStroke
            {
                Tool = InkToolKind.Pen,
                Points =
                [
                    new(110, 100, 0.72f),
                    new(108, 110, 0.72f),
                    new(106, 120, 0.72f),
                    new(104, 130, 0.72f),
                    new(102, 140, 0.72f),
                    new(100, 150, 0.72f)
                ]
            };
            slantedStroke.RecalculateBounds();

            var words = new List<RecognizedHandwritingWord>
            {
                new("l", slantedStroke.Bounds, [slantedStroke])
            };

            profile.LearnFromStrokes([slantedStroke], words);
            profile.Save(tempFile);

            var reloaded = HandwritingStyleProfile.Load(tempFile);
            Assert.Equal(1, reloaded.SampleCount);
            Assert.InRange(reloaded.PreferredSlantTan, 0.15, 0.25);
            Assert.InRange(reloaded.AveragePressure, 0.68f, 0.76f);
            Assert.True(reloaded.LearnedGlyphs.ContainsKey("l"));

            reloaded.Reset();
            Assert.Equal(0, reloaded.SampleCount);
            Assert.Empty(reloaded.LearnedGlyphs);
        }
        finally
        {
            try { File.Delete(tempFile); } catch { }
        }
    }

    [Fact]
    public void ConnectedCursiveFont_ConnectsLowercaseWordIntoSingleContinuousStroke()
    {
        var strokes = HandwritingVectorFonts.SynthesizeWordStrokes(
            "hello",
            new WorldRect(100, 100, 260, 140),
            0xFF1E293B,
            2.4,
            HandwritingVectorFonts.FontNaturalScript,
            fontPurity: 1.0,
            styleProfile: null);

        // "hello" has no dots/crossbars -> Connected Cursive stitches all 5 letters into ONE continuous stroke!
        Assert.Single(strokes);
        Assert.True(strokes[0].Points.Count > 40);
    }
}
