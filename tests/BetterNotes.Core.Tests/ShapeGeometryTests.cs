using BetterNotes.Core.Canvas;
using BetterNotes.Core.History;
using BetterNotes.Core.Models;
using Xunit;

namespace BetterNotes.Core.Tests;

public class ShapeGeometryTests
{
    [Fact]
    public void RectangleAndEllipse_ProduceClosedLoops_WithExactBounds()
    {
        var rect = ShapeGeometryBuilder.Build(CanvasShapeKind.Rectangle, 10, 20, 110, 80);
        Assert.Equal(5, rect.MainPoints.Count);
        Assert.Equal(rect.MainPoints[0], rect.MainPoints[^1]);
        Assert.Null(rect.SubPaths);

        var oval = ShapeGeometryBuilder.Build(CanvasShapeKind.Ellipse, 10, 20, 110, 80);
        Assert.True(oval.MainPoints.Count >= 64);
        Assert.Equal(oval.MainPoints[0].X, oval.MainPoints[^1].X, precision: 5);
        Assert.Equal(oval.MainPoints[0].Y, oval.MainPoints[^1].Y, precision: 5);
    }

    [Fact]
    public void ShiftConstrain_MakesSquareAnd45DegreeLine()
    {
        var square = ShapeGeometryBuilder.Build(CanvasShapeKind.Rectangle, 20, 20, 120, 60, constrainAspect: true);
        double w = square.MainPoints.Max(p => p.X) - square.MainPoints.Min(p => p.X);
        double h = square.MainPoints.Max(p => p.Y) - square.MainPoints.Min(p => p.Y);
        Assert.Equal(100.0, w, precision: 5);
        Assert.Equal(100.0, h, precision: 5);

        var diag = ShapeGeometryBuilder.Build(CanvasShapeKind.Line, 0, 0, 100, 80, constrainAspect: true);
        Assert.Equal(diag.MainPoints[1].X, diag.MainPoints[1].Y, precision: 5);
    }

    [Fact]
    public void ArrowsAndGraphs_GenerateSubPaths_AndRecalculateBoundsIncludesSubPaths()
    {
        var dblArrow = ShapeGeometryBuilder.Build(CanvasShapeKind.DoubleArrow, 20, 40, 220, 40);
        Assert.NotNull(dblArrow.SubPaths);
        Assert.Equal(2, dblArrow.SubPaths!.Count);

        var graph3d = ShapeGeometryBuilder.Build(CanvasShapeKind.Graph3D, 50, 50, 250, 250);
        Assert.NotNull(graph3d.SubPaths);
        Assert.Equal(5, graph3d.SubPaths!.Count);

        var stroke = new InkStroke
        {
            ShapeKind = CanvasShapeKind.Graph3D,
            Points = graph3d.MainPoints,
            SubPaths = graph3d.SubPaths
        };
        stroke.RecalculateBounds();
        Assert.True(stroke.Bounds.Right >= 250);
        Assert.True(stroke.Bounds.Bottom >= 250);
    }

    [Fact]
    public void FilledClosedShape_HitTestsInterior_AndSupportsFillColorUndoRedo()
    {
        var built = ShapeGeometryBuilder.Build(CanvasShapeKind.Rectangle, 100, 100, 200, 200);
        var shape = new InkStroke
        {
            ShapeKind = CanvasShapeKind.Rectangle,
            ColorArgb = 0xFF000000,
            FillColorArgb = 0x00000000, // default: no fill
            BaseWidth = 2.6,
            Points = built.MainPoints
        };
        shape.RecalculateBounds();

        // Unfilled rectangle does NOT hit dead center
        Assert.False(StrokeGeometry.HitTestStroke(shape, 150, 150, 6.0));
        // Border hits cleanly
        Assert.True(StrokeGeometry.HitTestStroke(shape, 100, 150, 6.0));

        // Apply fill color via UndoRedoManager
        var history = new UndoRedoManager();
        history.Execute(new RecolorShapeFillAction([(shape, shape.FillColorArgb, 0x803B82F6u)]));
        Assert.Equal(0x803B82F6u, shape.FillColorArgb);
        Assert.Equal(0xFF000000u, shape.ColorArgb); // outline color preserved!

        // Filled rectangle hits interior cleanly
        Assert.True(StrokeGeometry.HitTestStroke(shape, 150, 150, 6.0));

        // Undo restores transparent no-fill
        history.Undo();
        Assert.Equal(0x00000000u, shape.FillColorArgb);
        Assert.False(StrokeGeometry.HitTestStroke(shape, 150, 150, 6.0));

        // Redo reapplies fill
        history.Redo();
        Assert.Equal(0x803B82F6u, shape.FillColorArgb);
    }

    [Fact]
    public void SnapPointToGrid_SnapsToNearestGridMultiple()
    {
        var (x, y) = ShapeGeometryBuilder.SnapPointToGrid(53.0, 91.0, 24.0);
        Assert.Equal(48.0, x, precision: 6);
        Assert.Equal(96.0, y, precision: 6);
    }
}
