using BetterNotes.Core.Models;

namespace BetterNotes.Core.Canvas;

public static class StrokeGeometry
{
    public static double PointToSegmentDistanceSquared(
        double px, double py,
        double ax, double ay,
        double bx, double by)
    {
        double dx = bx - ax;
        double dy = by - ay;
        double lenSq = (dx * dx) + (dy * dy);
        if (lenSq <= 1e-12)
        {
            double ex = px - ax;
            double ey = py - ay;
            return (ex * ex) + (ey * ey);
        }

        double t = (((px - ax) * dx) + ((py - ay) * dy)) / lenSq;
        t = Math.Clamp(t, 0.0, 1.0);
        double projX = ax + (t * dx);
        double projY = ay + (t * dy);
        double rx = px - projX;
        double ry = py - projY;
        return (rx * rx) + (ry * ry);
    }

    private static double Orientation(double ax, double ay, double bx, double by, double cx, double cy)
    {
        return ((bx - ax) * (cy - ay)) - ((by - ay) * (cx - ax));
    }

    private static bool SegmentsIntersect(
        double ax, double ay, double bx, double by,
        double cx, double cy, double dx, double dy)
    {
        double o1 = Orientation(ax, ay, bx, by, cx, cy);
        double o2 = Orientation(ax, ay, bx, by, dx, dy);
        double o3 = Orientation(cx, cy, dx, dy, ax, ay);
        double o4 = Orientation(cx, cy, dx, dy, bx, by);

        return ((o1 > 0 && o2 < 0) || (o1 < 0 && o2 > 0)) &&
               ((o3 > 0 && o4 < 0) || (o3 < 0 && o4 > 0));
    }

    public static double SegmentToSegmentDistanceSquared(
        double ax, double ay, double bx, double by,
        double cx, double cy, double dx, double dy)
    {
        if (SegmentsIntersect(ax, ay, bx, by, cx, cy, dx, dy))
        {
            return 0.0;
        }

        double d1 = PointToSegmentDistanceSquared(ax, ay, cx, cy, dx, dy);
        double d2 = PointToSegmentDistanceSquared(bx, by, cx, cy, dx, dy);
        double d3 = PointToSegmentDistanceSquared(cx, cy, ax, ay, bx, by);
        double d4 = PointToSegmentDistanceSquared(dx, dy, ax, ay, bx, by);
        return Math.Min(Math.Min(d1, d2), Math.Min(d3, d4));
    }

    public static bool HitTestStroke(InkStroke stroke, double worldX, double worldY, double eraserRadiusWorld)
    {
        if (stroke.Points.Count == 0)
        {
            return false;
        }

        double threshold = eraserRadiusWorld + (stroke.BaseWidth * 0.5);
        if (!stroke.Bounds.Expand(eraserRadiusWorld).Contains(worldX, worldY))
        {
            return false;
        }

        double thresholdSq = threshold * threshold;
        if (stroke.Points.Count == 1)
        {
            var p = stroke.Points[0];
            double dx = worldX - p.X;
            double dy = worldY - p.Y;
            return (dx * dx) + (dy * dy) <= thresholdSq;
        }

        for (int i = 0; i < stroke.Points.Count - 1; i++)
        {
            var a = stroke.Points[i];
            var b = stroke.Points[i + 1];
            if (PointToSegmentDistanceSquared(worldX, worldY, a.X, a.Y, b.X, b.Y) <= thresholdSq)
            {
                return true;
            }
        }

        if (stroke.SubPaths != null)
        {
            for (int s = 0; s < stroke.SubPaths.Count; s++)
            {
                var sp = stroke.SubPaths[s];
                for (int i = 0; i < sp.Count - 1; i++)
                {
                    var a = sp[i];
                    var b = sp[i + 1];
                    if (PointToSegmentDistanceSquared(worldX, worldY, a.X, a.Y, b.X, b.Y) <= thresholdSq)
                    {
                        return true;
                    }
                }
            }
        }

        // Filled closed shapes are also clickable anywhere inside their filled interior
        if (stroke.IsClosedShape && (stroke.FillColorArgb >> 24) > 0 && stroke.Points.Count >= 3)
        {
            var poly = new List<(double X, double Y)>(stroke.Points.Count);
            for (int i = 0; i < stroke.Points.Count; i++)
            {
                poly.Add((stroke.Points[i].X, stroke.Points[i].Y));
            }
            if (IsPointInPolygon(worldX, worldY, poly))
            {
                return true;
            }
        }

        return false;
    }

    public static bool HitTestStrokeSegment(
        InkStroke stroke,
        double eraserAx, double eraserAy,
        double eraserBx, double eraserBy,
        double eraserRadiusWorld)
    {
        if (stroke.Points.Count == 0)
        {
            return false;
        }

        var eraserRect = new WorldRect(
            Math.Min(eraserAx, eraserBx) - eraserRadiusWorld,
            Math.Min(eraserAy, eraserBy) - eraserRadiusWorld,
            Math.Max(eraserAx, eraserBx) + eraserRadiusWorld,
            Math.Max(eraserAy, eraserBy) + eraserRadiusWorld);

        if (!stroke.Bounds.Intersects(eraserRect))
        {
            return false;
        }

        double threshold = eraserRadiusWorld + (stroke.BaseWidth * 0.5);
        double thresholdSq = threshold * threshold;

        if (stroke.Points.Count == 1)
        {
            var p = stroke.Points[0];
            return PointToSegmentDistanceSquared(p.X, p.Y, eraserAx, eraserAy, eraserBx, eraserBy) <= thresholdSq;
        }

        for (int i = 0; i < stroke.Points.Count - 1; i++)
        {
            var a = stroke.Points[i];
            var b = stroke.Points[i + 1];
            if (SegmentToSegmentDistanceSquared(a.X, a.Y, b.X, b.Y, eraserAx, eraserAy, eraserBx, eraserBy) <= thresholdSq)
            {
                return true;
            }
        }

        if (stroke.SubPaths != null)
        {
            for (int s = 0; s < stroke.SubPaths.Count; s++)
            {
                var sp = stroke.SubPaths[s];
                for (int i = 0; i < sp.Count - 1; i++)
                {
                    var a = sp[i];
                    var b = sp[i + 1];
                    if (SegmentToSegmentDistanceSquared(a.X, a.Y, b.X, b.Y, eraserAx, eraserAy, eraserBx, eraserBy) <= thresholdSq)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Returns dash and gap multipliers (relative to stroke width, assuming round line caps)
    /// for dotted and dashed stroke styles, or null for Solid lines.
    /// With round caps, each dash visually extends by +1.0w and each gap shrinks by -1.0w.
    /// </summary>
    public static (double DashMultiplier, double GapMultiplier)? GetDashPatternMultipliers(StrokeLineStyle style)
    {
        return style switch
        {
            StrokeLineStyle.Dots => (0.01, 1.55),        // Tight crisp circular dots (~1.0w dot, ~0.55w gap)
            StrokeLineStyle.TightDash => (3.2, 1.65),    // Long dashes with almost no spacing (~4.2w dash, ~0.65w gap)
            StrokeLineStyle.MediumDash => (2.8, 2.6),    // Balanced in-between dashes (~3.8w dash, ~1.6w gap)
            StrokeLineStyle.WideDash => (2.2, 4.2),      // Half line, half spacing (~3.2w dash, ~3.2w gap)
            _ => null
        };
    }

    /// <summary>
    /// Computes effective stroke width from stylus pressure (0..1) while keeping mouse input (0.5) crisp.
    /// </summary>
    public static double ComputePressureWidth(double baseWidth, float pressure, InkToolKind tool)
    {
        if (tool == InkToolKind.Highlighter)
        {
            return baseWidth;
        }

        double p = Math.Clamp(pressure, 0.05f, 1.0f);
        // Smooth nonlinear curve: light touch = 0.45x, normal = 1.0x, firm press = 1.45x
        double factor = 0.45 + (1.0 * Math.Pow(p, 0.85));
        return Math.Max(0.75, baseWidth * factor);
    }

    /// <summary>
    /// Applies light weighted smoothing to reduce micro-jitter while preserving sharp corners of handwriting.
    /// </summary>
    public static List<InkPoint> SmoothStrokePoints(IReadOnlyList<InkPoint> points)
    {
        if (points.Count <= 2)
        {
            return [.. points];
        }

        var result = new List<InkPoint>(points.Count) { points[0] };
        for (int i = 1; i < points.Count - 1; i++)
        {
            var prev = points[i - 1];
            var curr = points[i];
            var next = points[i + 1];
            double x = (prev.X * 0.2) + (curr.X * 0.6) + (next.X * 0.2);
            double y = (prev.Y * 0.2) + (curr.Y * 0.6) + (next.Y * 0.2);
            float pressure = (prev.Pressure * 0.2f) + (curr.Pressure * 0.6f) + (next.Pressure * 0.2f);
            result.Add(new InkPoint(x, y, pressure));
        }
        result.Add(points[^1]);
        return result;
    }

    /// <summary>
    /// Point-erases a stroke along an eraser swipe segment, splitting the stroke into
    /// zero, one, or multiple surviving sub-strokes when hit.
    /// Returns true if the stroke was modified/hit; otherwise false.
    /// </summary>
    public static bool TryPointEraseStroke(
        InkStroke stroke,
        double eraserAx, double eraserAy,
        double eraserBx, double eraserBy,
        double eraserRadiusWorld,
        out List<InkStroke> survivingPieces)
    {
        survivingPieces = [];
        if (!HitTestStrokeSegment(stroke, eraserAx, eraserAy, eraserBx, eraserBy, eraserRadiusWorld))
        {
            return false;
        }

        double threshold = eraserRadiusWorld + (stroke.BaseWidth * 0.45);
        double thresholdSq = threshold * threshold;
        var pts = stroke.Points;

        if (pts.Count <= 1)
        {
            // Single dot hit -> fully erased
            return true;
        }

        // Subdivide long segments slightly so fast straight lines split cleanly right at the eraser
        var dense = new List<InkPoint>(pts.Count);
        double maxSegLen = Math.Max(2.0, eraserRadiusWorld * 0.45);
        for (int i = 0; i < pts.Count - 1; i++)
        {
            var a = pts[i];
            var b = pts[i + 1];
            dense.Add(a);
            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            double dist = Math.Sqrt((dx * dx) + (dy * dy));
            if (dist > maxSegLen)
            {
                int steps = Math.Min(64, (int)Math.Ceiling(dist / maxSegLen));
                for (int s = 1; s < steps; s++)
                {
                    double t = (double)s / steps;
                    dense.Add(new InkPoint(
                        a.X + (dx * t),
                        a.Y + (dy * t),
                        a.Pressure + ((b.Pressure - a.Pressure) * (float)t)));
                }
            }
        }
        dense.Add(pts[^1]);

        var currentRun = new List<InkPoint>();
        for (int i = 0; i < dense.Count; i++)
        {
            var p = dense[i];
            double distSq = PointToSegmentDistanceSquared(p.X, p.Y, eraserAx, eraserAy, eraserBx, eraserBy);
            bool erased = distSq <= thresholdSq;

            if (!erased)
            {
                currentRun.Add(p);
            }
            else if (currentRun.Count >= 2)
            {
                survivingPieces.Add(CreatePiece(stroke, currentRun));
                currentRun = [];
            }
            else
            {
                currentRun.Clear();
            }
        }

        if (currentRun.Count >= 2)
        {
            survivingPieces.Add(CreatePiece(stroke, currentRun));
        }

        return true;
    }

    private static InkStroke CreatePiece(InkStroke source, List<InkPoint> points)
    {
        var piece = new InkStroke
        {
            Tool = source.Tool,
            LineStyle = source.LineStyle,
            LayerId = source.LayerId,
            ColorArgb = source.ColorArgb,
            BaseWidth = source.BaseWidth,
            Points = points
        };
        piece.RecalculateBounds();
        return piece;
    }

    /// <summary>
    /// Computes the axis-aligned bounding box of a polygon.
    /// </summary>
    public static WorldRect ComputePolygonBounds(IReadOnlyList<(double X, double Y)> polygon)
    {
        if (polygon.Count == 0)
        {
            return new WorldRect(0, 0, 0, 0);
        }

        double minX = double.PositiveInfinity;
        double minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity;
        double maxY = double.NegativeInfinity;

        for (int i = 0; i < polygon.Count; i++)
        {
            var (x, y) = polygon[i];
            if (x < minX) minX = x;
            if (y < minY) minY = y;
            if (x > maxX) maxX = x;
            if (y > maxY) maxY = y;
        }

        return new WorldRect(minX, minY, maxX, maxY);
    }

    /// <summary>
    /// Ray-casting point-in-polygon test supporting arbitrary concave freeform lasso shapes.
    /// </summary>
    public static bool IsPointInPolygon(double px, double py, IReadOnlyList<(double X, double Y)> polygon)
    {
        int n = polygon.Count;
        if (n < 3) return false;

        bool inside = false;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            double xi = polygon[i].X, yi = polygon[i].Y;
            double xj = polygon[j].X, yj = polygon[j].Y;

            bool intersects = ((yi > py) != (yj > py)) &&
                              (px < ((xj - xi) * (py - yi) / ((yj - yi) == 0 ? 1e-12 : (yj - yi))) + xi);
            if (intersects)
            {
                inside = !inside;
            }
        }
        return inside;
    }

    /// <summary>
    /// Returns true only if every point (and segment midpoint) of the stroke is completely inside the lasso polygon.
    /// </summary>
    public static bool IsStrokeCompletelyInsidePolygon(
        InkStroke stroke,
        IReadOnlyList<(double X, double Y)> polygon,
        WorldRect polygonBounds)
    {
        if (polygon.Count < 3 || stroke.Points.Count == 0)
        {
            return false;
        }

        // Fast AABB reject on raw stroke points
        var pts = stroke.Points;
        for (int i = 0; i < pts.Count; i++)
        {
            var p = pts[i];
            if (!polygonBounds.Contains(p.X, p.Y))
            {
                return false;
            }
        }

        for (int i = 0; i < pts.Count; i++)
        {
            var p = pts[i];
            if (!IsPointInPolygon(p.X, p.Y, polygon))
            {
                return false;
            }

            if (i + 1 < pts.Count)
            {
                var next = pts[i + 1];
                double midX = (p.X + next.X) * 0.5;
                double midY = (p.Y + next.Y) * 0.5;
                if (!IsPointInPolygon(midX, midY, polygon))
                {
                    return false;
                }
            }
        }

        if (stroke.SubPaths != null)
        {
            for (int s = 0; s < stroke.SubPaths.Count; s++)
            {
                var sp = stroke.SubPaths[s];
                for (int i = 0; i < sp.Count; i++)
                {
                    var p = sp[i];
                    if (!polygonBounds.Contains(p.X, p.Y) || !IsPointInPolygon(p.X, p.Y, polygon))
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Returns true only if a rectangular object (such as a TextNote) is completely surrounded by the lasso polygon.
    /// </summary>
    public static bool IsRectCompletelyInsidePolygon(
        WorldRect rect,
        IReadOnlyList<(double X, double Y)> polygon,
        WorldRect polygonBounds)
    {
        if (polygon.Count < 3 || rect.IsEmpty)
        {
            return false;
        }

        if (rect.Left < polygonBounds.Left || rect.Right > polygonBounds.Right ||
            rect.Top < polygonBounds.Top || rect.Bottom > polygonBounds.Bottom)
        {
            return false;
        }

        // Check all 4 corners, 4 edge midpoints, and center
        double cx = rect.CenterX;
        double cy = rect.CenterY;
        return IsPointInPolygon(rect.Left, rect.Top, polygon) &&
               IsPointInPolygon(rect.Right, rect.Top, polygon) &&
               IsPointInPolygon(rect.Right, rect.Bottom, polygon) &&
               IsPointInPolygon(rect.Left, rect.Bottom, polygon) &&
               IsPointInPolygon(cx, rect.Top, polygon) &&
               IsPointInPolygon(cx, rect.Bottom, polygon) &&
               IsPointInPolygon(rect.Left, cy, polygon) &&
               IsPointInPolygon(rect.Right, cy, polygon) &&
               IsPointInPolygon(cx, cy, polygon);
    }
}
