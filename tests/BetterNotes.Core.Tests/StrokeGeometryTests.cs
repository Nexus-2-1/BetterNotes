using BetterNotes.Core.Canvas;
using BetterNotes.Core.Models;
using Xunit;

namespace BetterNotes.Core.Tests;

public class StrokeGeometryTests
{
    [Fact]
    public void HitTestStroke_DetectsDirectHitAndRejectsMiss()
    {
        var stroke = new InkStroke
        {
            BaseWidth = 3.0,
            Points =
            [
                new InkPoint(-200, 100, 0.5f),
                new InkPoint(-100, 100, 0.7f),
                new InkPoint(0, 100, 0.6f)
            ]
        };

        Assert.True(StrokeGeometry.HitTestStroke(stroke, -150, 105, eraserRadiusWorld: 10));
        Assert.False(StrokeGeometry.HitTestStroke(stroke, -150, 150, eraserRadiusWorld: 10));
    }

    [Fact]
    public void HitTestStrokeSegment_DetectsCrossingSwipe()
    {
        var stroke = new InkStroke
        {
            BaseWidth = 2.0,
            Points =
            [
                new InkPoint(0, 0, 0.5f),
                new InkPoint(100, 0, 0.5f)
            ]
        };

        // Fast vertical swipe crossing horizontally drawn stroke
        Assert.True(StrokeGeometry.HitTestStrokeSegment(stroke, 50, -40, 50, 40, eraserRadiusWorld: 4));
        Assert.False(StrokeGeometry.HitTestStrokeSegment(stroke, 200, -40, 200, 40, eraserRadiusWorld: 4));
    }

    [Fact]
    public void ComputePressureWidth_VariesForPen_ConstantForHighlighter()
    {
        double light = StrokeGeometry.ComputePressureWidth(3.0, 0.1f, InkToolKind.Pen);
        double firm = StrokeGeometry.ComputePressureWidth(3.0, 0.95f, InkToolKind.Pen);
        Assert.True(firm > light * 1.5);

        double hlLight = StrokeGeometry.ComputePressureWidth(20.0, 0.1f, InkToolKind.Highlighter);
        double hlFirm = StrokeGeometry.ComputePressureWidth(20.0, 1.0f, InkToolKind.Highlighter);
        Assert.Equal(hlLight, hlFirm);
    }

    [Fact]
    public void TryPointEraseStroke_SplitsStrokeCleanlyInMiddle()
    {
        var stroke = new InkStroke
        {
            ColorArgb = 0xAA005AA7,
            BaseWidth = 3.0,
            Points =
            [
                new InkPoint(0, 50, 0.5f),
                new InkPoint(200, 50, 0.5f)
            ]
        };

        bool hit = StrokeGeometry.TryPointEraseStroke(
            stroke,
            eraserAx: 100, eraserAy: 20,
            eraserBx: 100, eraserBy: 80,
            eraserRadiusWorld: 12,
            out var pieces);

        Assert.True(hit);
        Assert.Equal(2, pieces.Count);
        Assert.Equal(0xAA005AA7u, pieces[0].ColorArgb);
        Assert.True(pieces[0].Points[^1].X < 95);
        Assert.True(pieces[1].Points[0].X > 105);
    }

    [Fact]
    public void LassoSelection_SelectsOnlyCompletelySurroundedObjects()
    {
        // Square lasso from (0,0) to (100,100)
        var lasso = new List<(double X, double Y)>
        {
            (0, 0), (100, 0), (100, 100), (0, 100)
        };
        var bounds = StrokeGeometry.ComputePolygonBounds(lasso);

        var insideStroke = new InkStroke
        {
            Points = [new InkPoint(20, 20), new InkPoint(80, 80)]
        };
        var partialStroke = new InkStroke
        {
            Points = [new InkPoint(50, 50), new InkPoint(130, 50)]
        };

        Assert.True(StrokeGeometry.IsStrokeCompletelyInsidePolygon(insideStroke, lasso, bounds));
        Assert.False(StrokeGeometry.IsStrokeCompletelyInsidePolygon(partialStroke, lasso, bounds));

        var insideNote = WorldRect.FromXYWH(10, 10, 40, 30);
        var partialNote = WorldRect.FromXYWH(80, 10, 40, 30);
        Assert.True(StrokeGeometry.IsRectCompletelyInsidePolygon(insideNote, lasso, bounds));
        Assert.False(StrokeGeometry.IsRectCompletelyInsidePolygon(partialNote, lasso, bounds));
    }

    [Fact]
    public void LassoSelection_RejectsStrokeCrossingOutsideConcaveNotch()
    {
        // U-shaped concave lasso
        var uShape = new List<(double X, double Y)>
        {
            (0, 0), (30, 0), (30, 70), (70, 70), (70, 0), (100, 0), (100, 100), (0, 100)
        };
        var bounds = StrokeGeometry.ComputePolygonBounds(uShape);

        // Straight segment jumping from left arm (15,20) across the empty notch to right arm (85,20)
        var crossingNotch = new InkStroke
        {
            Points = [new InkPoint(15, 20), new InkPoint(85, 20)]
        };
        // Stroke tucked cleanly inside the bottom bar of the U
        var insideBottomBar = new InkStroke
        {
            Points = [new InkPoint(15, 85), new InkPoint(85, 85)]
        };

        Assert.False(StrokeGeometry.IsStrokeCompletelyInsidePolygon(crossingNotch, uShape, bounds));
        Assert.True(StrokeGeometry.IsStrokeCompletelyInsidePolygon(insideBottomBar, uShape, bounds));
    }

    [Fact]
    public void DashPatternMultipliers_ProvideExpectedDistinctPatterns()
    {
        Assert.Null(StrokeGeometry.GetDashPatternMultipliers(StrokeLineStyle.Solid));

        var dots = StrokeGeometry.GetDashPatternMultipliers(StrokeLineStyle.Dots);
        var tight = StrokeGeometry.GetDashPatternMultipliers(StrokeLineStyle.TightDash);
        var medium = StrokeGeometry.GetDashPatternMultipliers(StrokeLineStyle.MediumDash);
        var wide = StrokeGeometry.GetDashPatternMultipliers(StrokeLineStyle.WideDash);

        Assert.NotNull(dots);
        Assert.NotNull(tight);
        Assert.NotNull(medium);
        Assert.NotNull(wide);

        // Dots have tiny dash length (draws round dots with round caps)
        Assert.True(dots!.Value.DashMultiplier < 0.1);
        // Tight < Medium < Wide spacing progression
        Assert.True(tight!.Value.GapMultiplier < medium!.Value.GapMultiplier);
        Assert.True(medium.Value.GapMultiplier < wide!.Value.GapMultiplier);
        // WideDash is exact half line / half gap once round caps (+1w dash, -1w gap) are applied
        Assert.Equal(wide.Value.DashMultiplier + 1.0, wide.Value.GapMultiplier - 1.0, precision: 6);
    }

    [Fact]
    public void PointErase_PreservesLineStyleOnSurvivingPieces()
    {
        var stroke = new InkStroke
        {
            Tool = InkToolKind.Pen,
            LineStyle = StrokeLineStyle.Dots,
            BaseWidth = 3.0,
            Points = [new InkPoint(0, 0), new InkPoint(50, 0), new InkPoint(100, 0)]
        };

        bool hit = StrokeGeometry.TryPointEraseStroke(stroke, 50, -5, 50, 5, 6.0, out var pieces);

        Assert.True(hit);
        Assert.Equal(2, pieces.Count);
        Assert.All(pieces, p => Assert.Equal(StrokeLineStyle.Dots, p.LineStyle));
    }
}
