using BetterNotes.Core.Canvas;
using BetterNotes.Core.History;
using BetterNotes.Core.Models;
using Xunit;

namespace BetterNotes.Core.Tests;

public class HandwritingBeautifierAndBoundsTests
{
    [Fact]
    public void WorldRect_FromRotatedXYWH_MatchesUnrotatedAndRotatedExtents()
    {
        var r0 = WorldRect.FromRotatedXYWH(100, 50, 200, 40, 0);
        Assert.Equal(100, r0.Left, 3);
        Assert.Equal(50, r0.Top, 3);
        Assert.Equal(300, r0.Right, 3);
        Assert.Equal(90, r0.Bottom, 3);

        // Rotating 200x40 around center (200, 70) by 90° swaps width & height -> 40x200!
        var r90 = WorldRect.FromRotatedXYWH(100, 50, 200, 40, 90);
        Assert.Equal(40, r90.Width, 3);
        Assert.Equal(200, r90.Height, 3);
        Assert.Equal(200, r90.CenterX, 3);
        Assert.Equal(70, r90.CenterY, 3);

        // Rotating 100x100 square by 45° gives ~141.42 x 141.42 around same center
        var r45 = WorldRect.FromRotatedXYWH(100, 100, 100, 100, 45);
        Assert.Equal(100 * Math.Sqrt(2), r45.Width, 2);
        Assert.Equal(100 * Math.Sqrt(2), r45.Height, 2);
        Assert.Equal(150, r45.CenterX, 3);
        Assert.Equal(150, r45.CenterY, 3);
    }

    [Fact]
    public void TextNoteAndCanvasLink_BoundsReflectRotation()
    {
        var note = new TextNote { X = 100, Y = 100, Width = 240, Height = 32, RotationDegrees = 90 };
        Assert.Equal(32, note.Bounds.Width, 2);
        Assert.Equal(240, note.Bounds.Height, 2);

        var link = new CanvasLink { X = 200, Y = 150, Width = 180, Height = 30, RotationDegrees = 90 };
        Assert.Equal(30, link.Bounds.Width, 2);
        Assert.Equal(180, link.Bounds.Height, 2);
    }

    [Fact]
    public void HandwritingBeautifier_SmoothsJitterAndUndoRestoresOriginal()
    {
        // Build a slightly shaky horizontal pen stroke
        var pts = new List<InkPoint>();
        for (int i = 0; i <= 30; i++)
        {
            double x = 100 + (i * 4.0);
            double jitter = (i % 2 == 0 ? 1.8 : -1.8);
            pts.Add(new InkPoint(x, 200 + jitter, i % 2 == 0 ? 0.4f : 0.7f));
        }

        var stroke = new InkStroke
        {
            Tool = InkToolKind.Pen,
            ColorArgb = 0xFF1E293Bu,
            BaseWidth = 2.5,
            Points = [.. pts]
        };
        stroke.RecalculateBounds();

        var changes = HandwritingBeautifier.BeautifyStrokes([stroke]);
        Assert.Single(changes);

        var history = new UndoRedoManager();
        history.Execute(new BeautifyStrokesAction(
            changes.Select(c => (c.Stroke, c.OldPoints, c.NewPoints)).ToList()));

        // Interior vertical wobble (excluding pinned start/end tip) should be substantially reduced
        double origInteriorSpanY = pts.Skip(2).Take(pts.Count - 4).Max(p => p.Y) - pts.Skip(2).Take(pts.Count - 4).Min(p => p.Y);
        double afterInteriorSpanY = stroke.Points.Skip(4).Take(stroke.Points.Count - 8).Max(p => p.Y) - stroke.Points.Skip(4).Take(stroke.Points.Count - 8).Min(p => p.Y);
        Assert.True(afterInteriorSpanY < origInteriorSpanY * 0.5, $"Expected reduced vertical jitter: before={origInteriorSpanY:F2}, after={afterInteriorSpanY:F2}");

        // Undo must restore exact original points
        history.Undo();
        Assert.Equal(pts.Count, stroke.Points.Count);
        Assert.Equal(pts[5].Y, stroke.Points[5].Y, 4);
    }

    [Fact]
    public void HandwritingBeautifier_IgnoresHighlighterMarkers()
    {
        var pts = new List<InkPoint>();
        for (int i = 0; i <= 25; i++)
        {
            double x = 50 + (i * 8.0);
            double y = 300 + (Math.Sin(i * 0.4) * 5.0);
            pts.Add(new InkPoint(x, y, 0.5f));
        }

        var hl = new InkStroke
        {
            Tool = InkToolKind.Highlighter,
            ColorArgb = 0x80FACC15u,
            BaseWidth = 18.0,
            Points = pts
        };
        hl.RecalculateBounds();

        var changes = HandwritingBeautifier.BeautifyStrokes([hl]);
        Assert.Empty(changes);
    }

    [Fact]
    public void HandwritingBeautifier_LevelsTiltedLineAndAlignsDriftingLetters()
    {
        // Build 5 vertical letter strokes rising along a 12-degree upward slope with vertical bounce
        var strokes = new List<InkStroke>();
        double[] bounce = [0.0, -7.0, 5.0, -4.0, 2.0];
        for (int k = 0; k < 5; k++)
        {
            double x = 100.0 + (k * 26.0);
            double baseBottom = 220.0 - (k * 5.0) + bounce[k];
            var s = new InkStroke
            {
                Tool = InkToolKind.Pen,
                BaseWidth = 2.4,
                Points =
                [
                    new InkPoint(x, baseBottom - 24.0, 0.5f),
                    new InkPoint(x, baseBottom - 16.0, 0.5f),
                    new InkPoint(x, baseBottom - 8.0, 0.5f),
                    new InkPoint(x, baseBottom, 0.5f)
                ]
            };
            s.RecalculateBounds();
            strokes.Add(s);
        }

        double beforeBottomSpread = strokes.Max(s => s.Points.Max(p => p.Y)) - strokes.Min(s => s.Points.Max(p => p.Y));

        var changes = HandwritingBeautifier.BeautifyStrokes(strokes);
        Assert.Equal(5, changes.Count);

        foreach (var c in changes)
        {
            c.Stroke.Points = c.NewPoints;
            c.Stroke.RecalculateBounds();
        }

        double afterBottomSpread = strokes.Max(s => s.Points.Max(p => p.Y)) - strokes.Min(s => s.Points.Max(p => p.Y));
        Assert.True(afterBottomSpread < beforeBottomSpread * 0.45,
            $"Expected leveled & aligned baseline: before={beforeBottomSpread:F2}, after={afterBottomSpread:F2}");
    }

    [Fact]
    public void PdfInsertAndRemove_AreFullyUndoableAndRedoable()
    {
        var doc = new PageDocument();
        var pdf = PdfPlacement.CreateFromPageSizes("test.pdf", "test.pdf", [(595, 842)], originX: 40, originY: 92);
        string title = "Untitled page";

        var history = new UndoRedoManager();
        history.Execute(new AddPdfPlacementAction(doc, pdf, () => title = "test", () => title = "Untitled page"));
        Assert.Single(doc.PdfPlacements);
        Assert.Equal("test", title);

        Assert.True(history.Undo());
        Assert.Empty(doc.PdfPlacements);
        Assert.Equal("Untitled page", title);

        Assert.True(history.Redo());
        Assert.Single(doc.PdfPlacements);
        Assert.Equal("test", title);

        history.Execute(new RemovePdfPlacementsAction(doc, [(pdf, 0)]));
        Assert.Empty(doc.PdfPlacements);

        Assert.True(history.Undo());
        Assert.Single(doc.PdfPlacements);
        Assert.Same(pdf, doc.PdfPlacements[0]);
    }

    [Fact]
    public void PageDocument_CanExportAsCleanPdfPages_IgnoresWidgetsAndDetectsOutsideObjects()
    {
        var pdf = PdfPlacement.CreateFromPageSizes("doc.pdf", "doc.pdf", [(595, 842)], originX: 40, originY: 92);
        var pageRect = pdf.GetPageWorldRect(0);

        var doc = new PageDocument { PdfPlacements = [pdf] };

        // Stroke inside the PDF page
        var insideStroke = new InkStroke
        {
            Tool = InkToolKind.Pen,
            BaseWidth = 2.5,
            Points = [new InkPoint(pageRect.Left + 50, pageRect.Top + 50), new InkPoint(pageRect.Left + 150, pageRect.Top + 80)]
        };
        insideStroke.RecalculateBounds();
        doc.Strokes.Add(insideStroke);

        // Widgets far outside the PDF page must be ignored for clean PDF export
        doc.TodoLists.Add(new CanvasTodoList { X = pageRect.Right + 200, Y = 50, Width = 280, Height = 240 });
        doc.Stopwatches.Add(new CanvasStopwatch { X = pageRect.Right + 200, Y = 400, Width = 236, Height = 126 });

        Assert.True(doc.CanExportAsCleanPdfPages());

        // Adding a margin note outside the PDF page switches back to normal canvas export
        doc.TextNotes.Add(new TextNote { X = pageRect.Right + 80, Y = pageRect.Top + 40, Width = 140, Height = 30, Text = "Margin note" });
        Assert.False(doc.CanExportAsCleanPdfPages());
    }
}
