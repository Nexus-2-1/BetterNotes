using BetterNotes.Core.Canvas;
using BetterNotes.Core.History;
using BetterNotes.Core.Models;
using Xunit;

namespace BetterNotes.Core.Tests;

public class FreehandShapeRecognizerTests
{
    private static List<InkPoint> TracePolyline(double jitterAmp, params (double X, double Y)[] vertices)
    {
        var pts = new List<InkPoint>();
        int idx = 0;
        for (int i = 0; i < vertices.Length - 1; i++)
        {
            var a = vertices[i];
            var b = vertices[i + 1];
            const int steps = 16;
            for (int k = 0; k < steps; k++)
            {
                double t = (double)k / steps;
                double jx = Math.Sin(idx * 1.7) * jitterAmp;
                double jy = Math.Cos(idx * 2.3) * jitterAmp;
                pts.Add(new InkPoint(a.X + ((b.X - a.X) * t) + jx, a.Y + ((b.Y - a.Y) * t) + jy, 0.5f));
                idx++;
            }
        }
        var last = vertices[^1];
        pts.Add(new InkPoint(last.X, last.Y, 0.5f));
        return pts;
    }

    [Fact]
    public void StraightLine_RecognizedAndEndpointMovesOnDrag()
    {
        var raw = TracePolyline(1.8, (50, 100), (260, 106)); // slightly off-horizontal
        var shape = FreehandShapeRecognizer.TryRecognize(raw);

        Assert.NotNull(shape);
        Assert.Equal(CanvasShapeKind.Line, shape!.Kind);
        Assert.True(shape.IsLine);
        // Should snap nearly-horizontal line flat
        Assert.Equal(shape.LineStart.Y, shape.LineEnd.Y, precision: 3);

        // Moving while still holding moves endpoint while keeping start fixed
        var adjusted = shape.BuildAdjustedWorldPoints(320, 220);
        Assert.Equal(2, adjusted.Count);
        Assert.Equal(shape.LineStart.X, adjusted[0].X, precision: 3);
        Assert.Equal(shape.LineStart.Y, adjusted[0].Y, precision: 3);
        Assert.Equal(320, adjusted[1].X, precision: 2);
        Assert.Equal(220, adjusted[1].Y, precision: 2);
    }

    [Fact]
    public void FreehandCircle_RecognizedAsSymmetricCircle_AndScalesOnDrag()
    {
        var pts = new List<InkPoint>();
        for (int i = 0; i <= 80; i++)
        {
            double a = (i / 80.0) * 2.0 * Math.PI;
            double r = 60.0 + (Math.Sin(a * 3.0) * 2.5);
            pts.Add(new InkPoint(200 + (Math.Cos(a) * r), 200 + (Math.Sin(a) * r), 0.5f));
        }

        var shape = FreehandShapeRecognizer.TryRecognize(pts);
        Assert.NotNull(shape);
        Assert.Equal(CanvasShapeKind.Ellipse, shape!.Kind);
        Assert.False(shape.IsLine);

        var initial = shape.BuildInitialWorldPoints();
        double w0 = initial.Max(p => p.X) - initial.Min(p => p.X);
        double h0 = initial.Max(p => p.Y) - initial.Min(p => p.Y);
        Assert.Equal(w0, h0, precision: 2); // perfect symmetric circle!

        // Dragging outward to 2x distance doubles the circle size
        var scaled = shape.BuildAdjustedWorldPoints(200 + 120, 200);
        double w1 = scaled.Max(p => p.X) - scaled.Min(p => p.X);
        Assert.True(w1 > w0 * 1.75, $"Expected scaled width ({w1:F1}) to grow significantly over ({w0:F1})");
    }

    [Fact]
    public void FreehandTriangle_RecognizedAsTriangle()
    {
        var raw = TracePolyline(1.6, (200, 80), (290, 236), (110, 236), (200, 82));
        var shape = FreehandShapeRecognizer.TryRecognize(raw);

        Assert.NotNull(shape);
        Assert.Equal(CanvasShapeKind.Triangle, shape!.Kind);
        Assert.Equal(4, shape.BuildInitialWorldPoints().Count); // 3 vertices + closing point
    }

    [Fact]
    public void FreehandRectangle_RecognizedAsRectangle()
    {
        var raw = TracePolyline(2.0, (100, 100), (280, 102), (278, 210), (102, 208), (100, 101));
        var shape = FreehandShapeRecognizer.TryRecognize(raw);

        Assert.NotNull(shape);
        Assert.Equal(CanvasShapeKind.Rectangle, shape!.Kind);
        Assert.Equal(5, shape.BuildInitialWorldPoints().Count);
    }

    [Fact]
    public void FreehandParallelogram_RecognizedAsParallelogram()
    {
        var raw = TracePolyline(1.5, (150, 100), (310, 100), (260, 210), (100, 210), (150, 102));
        var shape = FreehandShapeRecognizer.TryRecognize(raw);

        Assert.NotNull(shape);
        Assert.Equal(CanvasShapeKind.Parallelogram, shape!.Kind);
        Assert.Equal(5, shape.BuildInitialWorldPoints().Count);
    }

    [Fact]
    public void FreehandPentagon_RecognizedAsSymmetricPentagon()
    {
        var verts = new (double X, double Y)[6];
        for (int i = 0; i <= 5; i++)
        {
            double a = (-Math.PI * 0.5) + ((i % 5) * 2.0 * Math.PI / 5.0);
            verts[i] = (200 + (Math.Cos(a) * 80), 200 + (Math.Sin(a) * 80));
        }
        var raw = TracePolyline(1.4, verts);
        var shape = FreehandShapeRecognizer.TryRecognize(raw);

        Assert.NotNull(shape);
        Assert.Equal(CanvasShapeKind.Pentagon, shape!.Kind);
        Assert.Equal(6, shape.BuildInitialWorldPoints().Count);
    }

    [Fact]
    public void FreehandHexagon_RecognizedAsSymmetricHexagon_NotCircle()
    {
        var verts = new (double X, double Y)[7];
        for (int i = 0; i <= 6; i++)
        {
            double a = (i % 6) * 2.0 * Math.PI / 6.0;
            verts[i] = (220 + (Math.Cos(a) * 85), 220 + (Math.Sin(a) * 85));
        }
        var raw = TracePolyline(1.3, verts);
        var shape = FreehandShapeRecognizer.TryRecognize(raw);

        Assert.NotNull(shape);
        Assert.Equal(CanvasShapeKind.Hexagon, shape!.Kind);
        Assert.Equal(7, shape.BuildInitialWorldPoints().Count);
    }

    [Fact]
    public void ClassicOneStrokePentagramStar_RecognizedAsFivePointStar()
    {
        // Classic 1-stroke star drawn in pentagram order: 0 -> 2 -> 4 -> 1 -> 3 -> 0
        var outer = new (double X, double Y)[5];
        for (int i = 0; i < 5; i++)
        {
            double a = (-Math.PI * 0.5) + (i * 2.0 * Math.PI / 5.0);
            outer[i] = (240 + (Math.Cos(a) * 90), 240 + (Math.Sin(a) * 90));
        }
        var raw = TracePolyline(1.5, outer[0], outer[2], outer[4], outer[1], outer[3], outer[0]);
        var shape = FreehandShapeRecognizer.TryRecognize(raw);

        Assert.NotNull(shape);
        Assert.Equal(CanvasShapeKind.Star, shape!.Kind);
        Assert.Equal(11, shape.BuildInitialWorldPoints().Count); // 10 vertices + closing point
    }

    [Fact]
    public void TenCornerStarOutline_RecognizedAsFivePointStar()
    {
        var verts = new (double X, double Y)[11];
        for (int i = 0; i <= 10; i++)
        {
            double a = (-Math.PI * 0.5) + ((i % 10) * Math.PI / 5.0);
            double r = (i % 2 == 0) ? 90.0 : 38.0;
            verts[i] = (240 + (Math.Cos(a) * r), 240 + (Math.Sin(a) * r));
        }
        var raw = TracePolyline(1.2, verts);
        var shape = FreehandShapeRecognizer.TryRecognize(raw);

        Assert.NotNull(shape);
        Assert.Equal(CanvasShapeKind.Star, shape!.Kind);
        Assert.Equal(11, shape.BuildInitialWorldPoints().Count);
    }

    [Fact]
    public void OpenWavySquiggleOrLetterS_IsNotMisrecognizedAsShape()
    {
        var pts = new List<InkPoint>();
        for (int i = 0; i <= 60; i++)
        {
            double t = i / 60.0;
            pts.Add(new InkPoint(100 + (t * 140), 150 + (Math.Sin(t * Math.PI * 2.5) * 40), 0.5f));
        }

        Assert.Null(FreehandShapeRecognizer.TryRecognize(pts));
    }

    [Fact]
    public void SnappedRectangle_AlignsCloselyToOriginalDrawnEdges()
    {
        var raw = TracePolyline(1.0, (100, 100), (260, 100), (260, 200), (100, 200), (100, 100));
        var shape = FreehandShapeRecognizer.TryRecognize(raw);

        Assert.NotNull(shape);
        Assert.Equal(CanvasShapeKind.Rectangle, shape!.Kind);

        var pts = shape.BuildInitialWorldPoints();
        Assert.InRange(pts.Min(p => p.X), 97.0, 103.0);
        Assert.InRange(pts.Max(p => p.X), 257.0, 263.0);
        Assert.InRange(pts.Min(p => p.Y), 97.0, 103.0);
        Assert.InRange(pts.Max(p => p.Y), 197.0, 203.0);
    }

    [Fact]
    public void TwoStepUndo_RestoresOriginalFreehandStrokeBeforeRemoving()
    {
        var doc = new PageDocument();
        var history = new UndoRedoManager();
        var original = new InkStroke { ShapeKind = CanvasShapeKind.None, Points = TracePolyline(1.0, (10, 10), (110, 10)) };
        var snapped = new InkStroke { ShapeKind = CanvasShapeKind.Line, Points = [new InkPoint(10, 10, 0.5f), new InkPoint(110, 10, 0.5f)] };

        doc.Strokes.Add(original);
        history.RecordAlreadyExecuted(new AddStrokeAction(doc, original));
        history.Execute(new ReplaceStrokeAction(doc, original, snapped, "Snap to shape"));

        Assert.Single(doc.Strokes);
        Assert.Same(snapped, doc.Strokes[0]);

        // 1st Ctrl+Z restores the original freehand stroke before snap
        Assert.True(history.Undo());
        Assert.Single(doc.Strokes);
        Assert.Same(original, doc.Strokes[0]);

        // 2nd Ctrl+Z removes the freehand stroke completely
        Assert.True(history.Undo());
        Assert.Empty(doc.Strokes);

        // Redo restores freehand, then re-snaps
        Assert.True(history.Redo());
        Assert.Same(original, doc.Strokes[0]);
        Assert.True(history.Redo());
        Assert.Same(snapped, doc.Strokes[0]);
    }

    [Fact]
    public void OneStrokeArrowWithTwoWings_RecognizedAndTipAdjustsWithArrowhead()
    {
        // Classic 1-stroke arrow: shaft (40,120)->(240,120), flick back to upper wing (215,100),
        // back to tip (240,120), flick back to lower wing (215,140)
        var raw = TracePolyline(1.2, (40, 120), (240, 120), (215, 100), (240, 120), (215, 140));
        var shape = FreehandShapeRecognizer.TryRecognize(raw);

        Assert.NotNull(shape);
        Assert.Equal(CanvasShapeKind.Arrow, shape!.Kind);
        Assert.True(shape.IsLine);

        var initGeom = shape.BuildInitialGeometry();
        Assert.Equal(2, initGeom.MainPoints.Count);
        Assert.NotNull(initGeom.SubPaths);
        Assert.Single(initGeom.SubPaths!);

        // Dragging tip while still holding keeps tail fixed and rebuilds arrowhead at new tip
        var adjGeom = shape.BuildAdjustedGeometry(280, 220);
        Assert.Equal(shape.LineStart.X, adjGeom.MainPoints[0].X, precision: 2);
        Assert.Equal(280, adjGeom.MainPoints[1].X, precision: 2);
        Assert.Equal(220, adjGeom.MainPoints[1].Y, precision: 2);
        Assert.NotNull(adjGeom.SubPaths);
        Assert.Single(adjGeom.SubPaths!);
    }

    [Fact]
    public void OneStrokeArrowWithTriangleHead_AndSharpHarpoon_AreRecognized()
    {
        // Closed triangle head at end of shaft
        var triArrow = TracePolyline(1.0, (50, 200), (220, 80), (195, 78), (210, 105), (220, 80));
        var shape1 = FreehandShapeRecognizer.TryRecognize(triArrow);
        Assert.NotNull(shape1);
        Assert.Equal(CanvasShapeKind.Arrow, shape1!.Kind);

        // Single sharp barb harpoon arrow
        var harpoon = TracePolyline(1.0, (40, 150), (240, 150), (215, 134));
        var shape2 = FreehandShapeRecognizer.TryRecognize(harpoon);
        Assert.NotNull(shape2);
        Assert.Equal(CanvasShapeKind.Arrow, shape2!.Kind);
    }

    [Fact]
    public void PolygonAndClosedLoop_AreClosedFillableShapes()
    {
        Assert.True(ShapeGeometryBuilder.IsClosedShape(CanvasShapeKind.Polygon));
        Assert.True(ShapeGeometryBuilder.IsClosedShape(CanvasShapeKind.ClosedLoop));

        var poly = new InkStroke { ShapeKind = CanvasShapeKind.Polygon };
        var loop = new InkStroke { ShapeKind = CanvasShapeKind.ClosedLoop };
        Assert.True(poly.IsClosedShape);
        Assert.True(loop.IsClosedShape);
    }
}
