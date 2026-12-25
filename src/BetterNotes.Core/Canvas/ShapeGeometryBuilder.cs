using BetterNotes.Core.Models;

namespace BetterNotes.Core.Canvas;

/// <summary>
/// Builds clean geometric polylines (main path + optional sub-paths for arrowheads / graph axes)
/// for all supported OneNote-style Shapes: Lines, Basic Shapes, and Coordinate Graphs.
/// </summary>
public static class ShapeGeometryBuilder
{
    public readonly record struct ShapeBuildResult(
        List<InkPoint> MainPoints,
        List<List<InkPoint>>? SubPaths);

    public static bool IsClosedShape(CanvasShapeKind kind)
        => kind is CanvasShapeKind.Rectangle
            or CanvasShapeKind.Ellipse
            or CanvasShapeKind.Parallelogram
            or CanvasShapeKind.Triangle
            or CanvasShapeKind.Diamond
            or CanvasShapeKind.Hexagon
            or CanvasShapeKind.Pentagon
            or CanvasShapeKind.Star
            or CanvasShapeKind.Polygon
            or CanvasShapeKind.ClosedLoop;

    public static (double X, double Y) SnapPointToGrid(double x, double y, double gridSpacing)
    {
        double step = Math.Clamp(gridSpacing <= 0 ? 24.0 : gridSpacing, 8.0, 120.0);
        return (Math.Round(x / step) * step, Math.Round(y / step) * step);
    }

    public static ShapeBuildResult Build(
        CanvasShapeKind kind,
        double startX,
        double startY,
        double endX,
        double endY,
        bool constrainAspect = false)
    {
        double x0 = Math.Max(0.0, startX);
        double y0 = Math.Max(0.0, startY);
        double x1 = Math.Max(0.0, endX);
        double y1 = Math.Max(0.0, endY);

        if (constrainAspect)
        {
            if (kind is CanvasShapeKind.Line or CanvasShapeKind.Arrow or CanvasShapeKind.DoubleArrow)
            {
                double dx = x1 - x0;
                double dy = y1 - y0;
                double len = Math.Sqrt((dx * dx) + (dy * dy));
                if (len > 1e-4)
                {
                    double snappedAngle = Math.Round(Math.Atan2(dy, dx) / (Math.PI / 4.0)) * (Math.PI / 4.0);
                    x1 = Math.Max(0.0, x0 + (Math.Cos(snappedAngle) * len));
                    y1 = Math.Max(0.0, y0 + (Math.Sin(snappedAngle) * len));
                }
            }
            else
            {
                double dx = x1 - x0;
                double dy = y1 - y0;
                double size = Math.Max(Math.Abs(dx), Math.Abs(dy));
                x1 = Math.Max(0.0, x0 + (dx < 0 ? -size : size));
                y1 = Math.Max(0.0, y0 + (dy < 0 ? -size : size));
            }
        }

        double left = Math.Min(x0, x1);
        double top = Math.Min(y0, y1);
        double right = Math.Max(x0, x1);
        double bottom = Math.Max(y0, y1);
        double width = right - left;
        double height = bottom - top;
        double cx = (left + right) * 0.5;
        double cy = (top + bottom) * 0.5;

        return kind switch
        {
            CanvasShapeKind.Line => new ShapeBuildResult([Pt(x0, y0), Pt(x1, y1)], null),

            CanvasShapeKind.Arrow => BuildArrow(x0, y0, x1, y1, doubleEnded: false),

            CanvasShapeKind.DoubleArrow => BuildArrow(x0, y0, x1, y1, doubleEnded: true),

            CanvasShapeKind.ElbowLine => new ShapeBuildResult([Pt(x0, y0), Pt(x1, y0), Pt(x1, y1)], null),

            CanvasShapeKind.ElbowArrow => BuildElbowArrow(x0, y0, x1, y1, doubleEnded: false),

            CanvasShapeKind.ElbowDoubleArrow => BuildElbowArrow(x0, y0, x1, y1, doubleEnded: true),

            CanvasShapeKind.Rectangle => new ShapeBuildResult(
                [Pt(left, top), Pt(right, top), Pt(right, bottom), Pt(left, bottom), Pt(left, top)],
                null),

            CanvasShapeKind.Ellipse => BuildEllipse(cx, cy, width * 0.5, height * 0.5),

            CanvasShapeKind.Parallelogram => BuildParallelogram(left, top, right, bottom),

            CanvasShapeKind.Triangle => new ShapeBuildResult(
                [Pt(cx, top), Pt(right, bottom), Pt(left, bottom), Pt(cx, top)],
                null),

            CanvasShapeKind.Diamond => new ShapeBuildResult(
                [Pt(cx, top), Pt(right, cy), Pt(cx, bottom), Pt(left, cy), Pt(cx, top)],
                null),

            CanvasShapeKind.Hexagon => BuildHexagon(left, top, right, bottom),

            CanvasShapeKind.Pentagon => BuildRegularPolygonInBox(cx, cy, width * 0.5, height * 0.5, sides: 5),

            CanvasShapeKind.Star => BuildFivePointStarInBox(cx, cy, width * 0.5, height * 0.5),

            CanvasShapeKind.Graph1Quadrant => BuildGraph1Quadrant(left, top, right, bottom),

            CanvasShapeKind.Graph4Quadrant => BuildGraph4Quadrant(left, top, right, bottom),

            CanvasShapeKind.Graph3D => BuildGraph3D(left, top, right, bottom),

            _ => new ShapeBuildResult([Pt(x0, y0), Pt(x1, y1)], null)
        };
    }

    private static InkPoint Pt(double x, double y) => new(x, y, 0.5f);

    private static List<InkPoint> BuildArrowHead(double fromX, double fromY, double tipX, double tipY, double maxHeadLen = 20.0)
    {
        double dx = tipX - fromX;
        double dy = tipY - fromY;
        double len = Math.Sqrt((dx * dx) + (dy * dy));
        if (len < 1.0)
        {
            return [Pt(tipX, tipY)];
        }

        double ux = dx / len;
        double uy = dy / len;
        double headLen = Math.Clamp(len * 0.22, 8.0, maxHeadLen);
        double headSpread = headLen * 0.52;

        double baseX = tipX - (ux * headLen);
        double baseY = tipY - (uy * headLen);
        double perpX = -uy * headSpread;
        double perpY = ux * headSpread;

        return
        [
            Pt(baseX + perpX, baseY + perpY),
            Pt(tipX, tipY),
            Pt(baseX - perpX, baseY - perpY)
        ];
    }

    private static ShapeBuildResult BuildArrow(double x0, double y0, double x1, double y1, bool doubleEnded)
    {
        var main = new List<InkPoint> { Pt(x0, y0), Pt(x1, y1) };
        var subs = new List<List<InkPoint>> { BuildArrowHead(x0, y0, x1, y1) };
        if (doubleEnded)
        {
            subs.Add(BuildArrowHead(x1, y1, x0, y0));
        }
        return new ShapeBuildResult(main, subs);
    }

    private static ShapeBuildResult BuildElbowArrow(double x0, double y0, double x1, double y1, bool doubleEnded)
    {
        var main = new List<InkPoint> { Pt(x0, y0), Pt(x1, y0), Pt(x1, y1) };
        var subs = new List<List<InkPoint>>();

        double endSegLen = Math.Abs(y1 - y0);
        if (endSegLen >= 2.0)
        {
            subs.Add(BuildArrowHead(x1, y0, x1, y1));
        }
        else if (Math.Abs(x1 - x0) >= 2.0)
        {
            subs.Add(BuildArrowHead(x0, y0, x1, y0));
        }

        if (doubleEnded)
        {
            double startSegLen = Math.Abs(x1 - x0);
            if (startSegLen >= 2.0)
            {
                subs.Add(BuildArrowHead(x1, y0, x0, y0));
            }
            else if (endSegLen >= 2.0)
            {
                subs.Add(BuildArrowHead(x1, y1, x1, y0));
            }
        }

        return new ShapeBuildResult(main, subs.Count > 0 ? subs : null);
    }

    private static ShapeBuildResult BuildEllipse(double cx, double cy, double rx, double ry)
    {
        const int segments = 64;
        var pts = new List<InkPoint>(segments + 1);
        for (int i = 0; i <= segments; i++)
        {
            double theta = (i * 2.0 * Math.PI) / segments;
            pts.Add(Pt(cx + (Math.Cos(theta) * rx), cy + (Math.Sin(theta) * ry)));
        }
        return new ShapeBuildResult(pts, null);
    }

    private static ShapeBuildResult BuildParallelogram(double left, double top, double right, double bottom)
    {
        double skew = (right - left) * 0.22;
        return new ShapeBuildResult(
            [
                Pt(left + skew, top),
                Pt(right, top),
                Pt(right - skew, bottom),
                Pt(left, bottom),
                Pt(left + skew, top)
            ],
            null);
    }

    private static ShapeBuildResult BuildHexagon(double left, double top, double right, double bottom)
    {
        double w = right - left;
        double cy = (top + bottom) * 0.5;
        double inset = w * 0.25;
        return new ShapeBuildResult(
            [
                Pt(left + inset, top),
                Pt(right - inset, top),
                Pt(right, cy),
                Pt(right - inset, bottom),
                Pt(left + inset, bottom),
                Pt(left, cy),
                Pt(left + inset, top)
            ],
            null);
    }

    private static ShapeBuildResult BuildRegularPolygonInBox(double cx, double cy, double rx, double ry, int sides)
    {
        var pts = new List<InkPoint>(sides + 1);
        for (int i = 0; i <= sides; i++)
        {
            double angle = (-Math.PI * 0.5) + ((i % sides) * (2.0 * Math.PI / sides));
            pts.Add(Pt(cx + (Math.Cos(angle) * rx), cy + (Math.Sin(angle) * ry)));
        }
        return new ShapeBuildResult(pts, null);
    }

    private static ShapeBuildResult BuildFivePointStarInBox(double cx, double cy, double rx, double ry)
    {
        const double innerRatio = 0.382; // Golden-ratio 5-point star
        var pts = new List<InkPoint>(11);
        for (int i = 0; i <= 10; i++)
        {
            double angle = (-Math.PI * 0.5) + ((i % 10) * (Math.PI / 5.0));
            double scale = (i % 2 == 0) ? 1.0 : innerRatio;
            pts.Add(Pt(cx + (Math.Cos(angle) * rx * scale), cy + (Math.Sin(angle) * ry * scale)));
        }
        return new ShapeBuildResult(pts, null);
    }

    private static ShapeBuildResult BuildGraph1Quadrant(double left, double top, double right, double bottom)
    {
        // L-axis: top of Y -> origin (left, bottom) -> right of X
        var main = new List<InkPoint> { Pt(left, top), Pt(left, bottom), Pt(right, bottom) };
        var subs = new List<List<InkPoint>>
        {
            BuildArrowHead(left, bottom, left, top, maxHeadLen: 16.0),
            BuildArrowHead(left, bottom, right, bottom, maxHeadLen: 16.0)
        };
        return new ShapeBuildResult(main, subs);
    }

    private static ShapeBuildResult BuildGraph4Quadrant(double left, double top, double right, double bottom)
    {
        double cx = (left + right) * 0.5;
        double cy = (top + bottom) * 0.5;
        // Main path: vertical Y axis; SubPaths: horizontal X axis + arrowheads
        var main = new List<InkPoint> { Pt(cx, bottom), Pt(cx, top) };
        var subs = new List<List<InkPoint>>
        {
            new() { Pt(left, cy), Pt(right, cy) },
            BuildArrowHead(cx, bottom, cx, top, maxHeadLen: 15.0),
            BuildArrowHead(left, cy, right, cy, maxHeadLen: 15.0)
        };
        return new ShapeBuildResult(main, subs);
    }

    private static ShapeBuildResult BuildGraph3D(double left, double top, double right, double bottom)
    {
        double ox = left + ((right - left) * 0.34);
        double oy = top + ((bottom - top) * 0.66);

        // Main path: Y axis (origin -> top); SubPaths: X axis (origin -> right), Z axis (origin -> bottom-left), + 3 arrowheads
        var main = new List<InkPoint> { Pt(ox, oy), Pt(ox, top) };
        var subs = new List<List<InkPoint>>
        {
            new() { Pt(ox, oy), Pt(right, oy) },
            new() { Pt(ox, oy), Pt(left, bottom) },
            BuildArrowHead(ox, oy, ox, top, maxHeadLen: 14.0),
            BuildArrowHead(ox, oy, right, oy, maxHeadLen: 14.0),
            BuildArrowHead(ox, oy, left, bottom, maxHeadLen: 14.0)
        };
        return new ShapeBuildResult(main, subs);
    }
}
