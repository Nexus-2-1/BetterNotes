using BetterNotes.Core.Models;

namespace BetterNotes.Core.Canvas;

/// <summary>
/// Represents a freehand stroke recognized during Hold-to-Shape, along with its geometric anchor
/// so the user can smoothly drag to move a line's endpoint or scale/rotate a closed shape
/// before lifting the pen.
/// </summary>
public sealed class RecognizedShape
{
    public required CanvasShapeKind Kind { get; init; }
    public required bool IsLine { get; init; }
    public (double X, double Y) LineStart { get; init; }
    public (double X, double Y) LineEnd { get; init; }
    public (double X, double Y) Center { get; init; }
    /// <summary>
    /// Closed outline vertices relative to <see cref="Center"/> (last vertex equals first).
    /// </summary>
    public required List<(double X, double Y)> BaseLocalVertices { get; init; }
    public double ReferenceRadius { get; init; }
    public double ReferenceAngleRad { get; init; }

    public ShapeGeometryBuilder.ShapeBuildResult BuildInitialGeometry()
    {
        if (IsLine)
        {
            if (Kind is CanvasShapeKind.Arrow or CanvasShapeKind.DoubleArrow)
            {
                return ShapeGeometryBuilder.Build(Kind, LineStart.X, LineStart.Y, LineEnd.X, LineEnd.Y);
            }

            return new ShapeGeometryBuilder.ShapeBuildResult(
                [
                    new InkPoint(Math.Max(0.0, LineStart.X), Math.Max(0.0, LineStart.Y), 0.5f),
                    new InkPoint(Math.Max(0.0, LineEnd.X), Math.Max(0.0, LineEnd.Y), 0.5f)
                ],
                null);
        }

        var pts = new List<InkPoint>(BaseLocalVertices.Count);
        for (int i = 0; i < BaseLocalVertices.Count; i++)
        {
            var v = BaseLocalVertices[i];
            pts.Add(new InkPoint(Math.Max(0.0, Center.X + v.X), Math.Max(0.0, Center.Y + v.Y), 0.5f));
        }
        return new ShapeGeometryBuilder.ShapeBuildResult(pts, null);
    }

    public List<InkPoint> BuildInitialWorldPoints() => BuildInitialGeometry().MainPoints;

    /// <summary>
    /// Computes updated world geometry (main path + optional arrowhead sub-paths) while the user
    /// keeps holding down and drags to adjust the shape:
    /// - For a Line or Arrow: drags the tip/endpoint freely (with gentle magnetic H/V/45° snap).
    /// - For closed shapes: scales smoothly around the center (and rotates if swung past ±8°).
    /// </summary>
    public ShapeGeometryBuilder.ShapeBuildResult BuildAdjustedGeometry(
        double currentWorldX,
        double currentWorldY,
        bool snapToGrid = false,
        double gridSpacing = 24.0,
        bool constrainAngles = false)
    {
        double wx = Math.Max(0.0, currentWorldX);
        double wy = Math.Max(0.0, currentWorldY);
        if (snapToGrid)
        {
            (wx, wy) = ShapeGeometryBuilder.SnapPointToGrid(wx, wy, gridSpacing);
        }

        if (IsLine)
        {
            double dx = wx - LineStart.X;
            double dy = wy - LineStart.Y;
            double len = double.Hypot(dx, dy);
            if (len > 4.0)
            {
                double angle = Math.Atan2(dy, dx);
                if (constrainAngles)
                {
                    double snapped = Math.Round(angle / (Math.PI / 4.0)) * (Math.PI / 4.0);
                    wx = Math.Max(0.0, LineStart.X + (Math.Cos(snapped) * len));
                    wy = Math.Max(0.0, LineStart.Y + (Math.Sin(snapped) * len));
                }
                else
                {
                    // Gentle ±4.5° magnetic snap to horizontal / vertical / 45° diagonals
                    double snapped = Math.Round(angle / (Math.PI / 4.0)) * (Math.PI / 4.0);
                    if (Math.Abs(NormalizeAngle(angle - snapped)) <= 4.5 * Math.PI / 180.0)
                    {
                        wx = Math.Max(0.0, LineStart.X + (Math.Cos(snapped) * len));
                        wy = Math.Max(0.0, LineStart.Y + (Math.Sin(snapped) * len));
                    }
                }
            }

            if (Kind is CanvasShapeKind.Arrow or CanvasShapeKind.DoubleArrow)
            {
                return ShapeGeometryBuilder.Build(Kind, LineStart.X, LineStart.Y, wx, wy);
            }

            return new ShapeGeometryBuilder.ShapeBuildResult(
                [
                    new InkPoint(Math.Max(0.0, LineStart.X), Math.Max(0.0, LineStart.Y), 0.5f),
                    new InkPoint(wx, wy, 0.5f)
                ],
                null);
        }

        double rx = wx - Center.X;
        double ry = wy - Center.Y;
        double curRadius = double.Hypot(rx, ry);
        double scale = Math.Clamp(curRadius / Math.Max(8.0, ReferenceRadius), 0.20, 8.0);

        double deltaAngle = 0.0;
        if (curRadius > 6.0)
        {
            double rawDelta = NormalizeAngle(Math.Atan2(ry, rx) - ReferenceAngleRad);
            if (constrainAngles)
            {
                deltaAngle = Math.Round(rawDelta / (Math.PI / 12.0)) * (Math.PI / 12.0);
            }
            else
            {
                // Snap cleanly to 0° / ±90° / 180° within ±8° so pulling outward scales without wobbling
                double nearestQuarter = Math.Round(rawDelta / (Math.PI / 2.0)) * (Math.PI / 2.0);
                if (Math.Abs(NormalizeAngle(rawDelta - nearestQuarter)) <= 8.0 * Math.PI / 180.0)
                {
                    deltaAngle = nearestQuarter;
                }
                else
                {
                    deltaAngle = rawDelta;
                }
            }
        }

        double cosA = Math.Cos(deltaAngle);
        double sinA = Math.Sin(deltaAngle);

        var result = new List<InkPoint>(BaseLocalVertices.Count);
        for (int i = 0; i < BaseLocalVertices.Count; i++)
        {
            var v = BaseLocalVertices[i];
            double sx = v.X * scale;
            double sy = v.Y * scale;
            double rotX = (sx * cosA) - (sy * sinA);
            double rotY = (sx * sinA) + (sy * cosA);
            result.Add(new InkPoint(Math.Max(0.0, Center.X + rotX), Math.Max(0.0, Center.Y + rotY), 0.5f));
        }
        return new ShapeGeometryBuilder.ShapeBuildResult(result, null);
    }

    public List<InkPoint> BuildAdjustedWorldPoints(
        double currentWorldX,
        double currentWorldY,
        bool snapToGrid = false,
        double gridSpacing = 24.0,
        bool constrainAngles = false)
        => BuildAdjustedGeometry(currentWorldX, currentWorldY, snapToGrid, gridSpacing, constrainAngles).MainPoints;

    internal static double NormalizeAngle(double rad)
    {
        while (rad > Math.PI) rad -= 2.0 * Math.PI;
        while (rad < -Math.PI) rad += 2.0 * Math.PI;
        return rad;
    }
}

/// <summary>
/// Recognizes freehand drawn shapes when the user pauses/holds at the end of a stroke:
/// - Straight Lines (with gentle magnetic H/V/45° snap)
/// - Circles &amp; Ellipses
/// - Symmetric Polygons: Triangle (equilateral / right / isosceles), Rectangle / Square,
///   Diamond / Rhombus, Parallelogram, Pentagon (5), Hexagon (6)
/// - 5-Pointed Star (both 1-stroke pentagram ★ and 10-corner star outline ☆)
/// </summary>
public static class FreehandShapeRecognizer
{
    public static RecognizedShape? TryRecognize(IReadOnlyList<InkPoint> rawPoints)
    {
        if (rawPoints.Count < 6)
        {
            return null;
        }

        double totalLen = ComputePathLength(rawPoints);
        if (totalLen < 24.0)
        {
            return null;
        }

        var holdPoint = (X: rawPoints[^1].X, Y: rawPoints[^1].Y);
        var pts = ResampleUniform(rawPoints, 96);
        if (pts.Count < 8)
        {
            return null;
        }

        ComputeBounds(pts, out double minX, out double minY, out double maxX, out double maxY);
        double diag = double.Hypot(maxX - minX, maxY - minY);
        if (diag < 18.0)
        {
            return null;
        }

        // 1. Straight Line check
        var line = TryRecognizeLine(pts, totalLen);
        if (line != null)
        {
            return line;
        }

        // 1b. Single-stroke Arrow check (shaft + V-head / triangle head / sharp barb at tip)
        var arrow = TryRecognizeArrow(pts);
        if (arrow != null)
        {
            return arrow;
        }

        // 2. Closed loop check (with slight overshoot trimming)
        var loop = ExtractClosedLoop(pts, diag);
        if (loop == null || loop.Count < 12)
        {
            return null;
        }

        // 3. 5-Pointed Star check (1-stroke pentagram ★ OR 10-corner outline star ☆)
        var star = TryRecognizeFivePointStar(loop, diag, holdPoint);
        if (star != null)
        {
            return star;
        }

        // 4. Ellipse / Circle fit via 2D PCA
        var ellipseFit = FitEllipse(loop);

        // 5. Polygon corner extraction (rotate loop so index 0 is farthest from centroid -> always a real corner!)
        var corners = ExtractPolygonCorners(loop, ellipseFit.Center, diag);

        // 5b. Direct Oriented-Rectangle check: hand-drawn rectangles often have slightly rounded corners
        // (producing 5-6 RDP vertices -> wrongly classified as Hexagon) or narrow aspect ratios (producing
        // 3 vertices -> wrongly classified as Triangle). Fit an oriented rectangle directly to the loop
        // and verify edge coverage + area fill ratio!
        var directRect = TryFitDirectOrientedRectangle(loop, ellipseFit.Center, diag, holdPoint, out double directRectRms);

        // Evaluate polygon fit & edge flatness (crucial to distinguish Hexagon/Pentagon from Circle)
        double polyRmsErr = double.PositiveInfinity;
        double avgEdgeBulge = double.PositiveInfinity;
        bool isConvex = false;
        if (corners.Count is >= 3 and <= 6)
        {
            (polyRmsErr, avgEdgeBulge) = EvaluatePolygonFit(loop, corners, diag);
            isConvex = IsConvexPolygon(corners);
        }

        // If a direct rectangle fits cleanly AND beats (or matches) the polygon/ellipse fit, prefer Rectangle!
        if (directRect != null &&
            directRectRms <= 0.048 &&
            (corners.Count != 3 || directRectRms <= polyRmsErr * 1.15) &&
            directRectRms <= ellipseFit.RmsErr * 1.05)
        {
            return directRect;
        }

        // Decide Polygon vs Circle/Ellipse
        if (corners.Count == 3 && polyRmsErr <= 0.085 && avgEdgeBulge <= 0.16)
        {
            return BuildSnappedTriangle(corners, loop, holdPoint);
        }

        if (corners.Count == 4 && isConvex && polyRmsErr <= 0.075 && avgEdgeBulge <= 0.13)
        {
            return BuildSnappedQuad(corners, loop, holdPoint);
        }

        if (corners.Count == 5 && isConvex && polyRmsErr <= 0.065 && avgEdgeBulge <= 0.095)
        {
            // Reject false pentagons that are actually rounded-corner rectangles
            if (directRect != null && directRectRms <= polyRmsErr * 1.25)
            {
                return directRect;
            }
            // Compare carefully against Circle: a circle's 5-chord bulge is ~0.191
            if (avgEdgeBulge < 0.085 || polyRmsErr < ellipseFit.RmsErr * 0.90)
            {
                return BuildRegularPolygonShape(CanvasShapeKind.Pentagon, corners, loop, sides: 5, holdPoint);
            }
        }

        if (corners.Count == 6 && isConvex && polyRmsErr <= 0.055 && avgEdgeBulge <= 0.078)
        {
            // Reject false hexagons that are actually hand-drawn rectangles with 2 slightly rounded corners
            if (directRect != null && directRectRms <= polyRmsErr * 1.30)
            {
                return directRect;
            }
            // Compare carefully against Circle: a circle's 6-chord bulge is ~0.134
            if (avgEdgeBulge < 0.072 || polyRmsErr < ellipseFit.RmsErr * 0.85)
            {
                return BuildRegularPolygonShape(CanvasShapeKind.Hexagon, corners, loop, sides: 6, holdPoint);
            }
        }

        // If direct rectangle fit was good (slightly rougher hand-drawn box), prefer it over a distorted ellipse
        if (directRect != null && directRectRms <= 0.062 && directRectRms <= ellipseFit.RmsErr * 1.05)
        {
            return directRect;
        }

        // 6. Circle / Oval fallback (smooth closed curve without sharp corners)
        if (ellipseFit.RmsErr <= 0.115 && ellipseFit.MaxDev <= 0.28 && ellipseFit.SemiMajor >= 10.0 && ellipseFit.SemiMinor >= 6.0)
        {
            return BuildSnappedEllipseOrCircle(ellipseFit, holdPoint);
        }

        // Secondary relaxed polygon pass for hand-drawn quads/triangles with slightly rougher corners
        if (corners.Count == 3 && polyRmsErr <= 0.11)
        {
            return BuildSnappedTriangle(corners, loop, holdPoint);
        }
        if (corners.Count == 4 && isConvex && polyRmsErr <= 0.10)
        {
            return BuildSnappedQuad(corners, loop, holdPoint);
        }

        return null;
    }

    private static RecognizedShape? TryRecognizeLine(List<(double X, double Y)> pts, double totalLen)
    {
        var start = pts[0];
        var end = pts[^1];
        double chord = double.Hypot(end.X - start.X, end.Y - start.Y);
        if (chord < 22.0) return null;
        if (chord / totalLen < 0.89) return null;

        double maxDev = 0.0;
        for (int i = 1; i < pts.Count - 1; i++)
        {
            double d = Math.Sqrt(StrokeGeometry.PointToSegmentDistanceSquared(
                pts[i].X, pts[i].Y, start.X, start.Y, end.X, end.Y));
            if (d > maxDev) maxDev = d;
        }

        if (maxDev > Math.Max(6.5, chord * 0.08))
        {
            return null;
        }

        // Gentle ±3.5° magnetic snap to 0° / 45° / 90° so slightly tilted lines stay dead-on the pen tip
        double angle = Math.Atan2(end.Y - start.Y, end.X - start.X);
        double snappedAngle = Math.Round(angle / (Math.PI / 4.0)) * (Math.PI / 4.0);
        var finalEnd = end;
        if (Math.Abs(RecognizedShape.NormalizeAngle(angle - snappedAngle)) <= 3.5 * Math.PI / 180.0)
        {
            finalEnd = (
                Math.Max(0.0, start.X + (Math.Cos(snappedAngle) * chord)),
                Math.Max(0.0, start.Y + (Math.Sin(snappedAngle) * chord)));
        }

        return new RecognizedShape
        {
            Kind = CanvasShapeKind.Line,
            IsLine = true,
            LineStart = start,
            LineEnd = finalEnd,
            Center = ((start.X + finalEnd.X) * 0.5, (start.Y + finalEnd.Y) * 0.5),
            BaseLocalVertices = [],
            ReferenceRadius = Math.Max(8.0, chord * 0.5),
            ReferenceAngleRad = Math.Atan2(finalEnd.Y - start.Y, finalEnd.X - start.X)
        };
    }

    private static RecognizedShape? TryRecognizeArrow(List<(double X, double Y)> pts)
    {
        int n = pts.Count;
        if (n < 12) return null;

        var start = pts[0];
        // Find global max distance from start, then pick the FIRST local peak reaching >= 94% of it.
        // This handles closed-triangle arrowheads (start -> tip -> w1 -> w2 -> tip) where the
        // final point also returns right back to the tip!
        var dists = new double[n];
        double globalMaxDist = 0.0;
        for (int i = 1; i < n; i++)
        {
            double d = Dist(start, pts[i]);
            dists[i] = d;
            if (d > globalMaxDist) globalMaxDist = d;
        }

        if (globalMaxDist < 34.0)
        {
            return null;
        }

        int minTipIdx = (int)(n * 0.28);
        int maxTipIdx = (int)(n * 0.92);
        int tipIdx = -1;
        double threshold = globalMaxDist * 0.94;
        for (int i = minTipIdx; i <= maxTipIdx; i++)
        {
            if (dists[i] >= threshold)
            {
                // Advance to the exact crest of this first peak
                int crest = i;
                while (crest + 1 <= maxTipIdx && dists[crest + 1] >= dists[crest])
                {
                    crest++;
                }
                tipIdx = crest;
                break;
            }
        }

        if (tipIdx < 0)
        {
            return null;
        }

        double shaftLen = dists[tipIdx];
        if (shaftLen < 34.0)
        {
            return null;
        }

        var tip = pts[tipIdx];

        // 1. Verify shaft pts[0..tipIdx] is straight
        double shaftPathLen = 0.0;
        double maxShaftDev = 0.0;
        for (int i = 1; i <= tipIdx; i++)
        {
            shaftPathLen += Dist(pts[i - 1], pts[i]);
            double d = Math.Sqrt(StrokeGeometry.PointToSegmentDistanceSquared(
                pts[i].X, pts[i].Y, start.X, start.Y, tip.X, tip.Y));
            if (d > maxShaftDev) maxShaftDev = d;
        }
        if (shaftPathLen < 1.0 || shaftLen / shaftPathLen < 0.87 || maxShaftDev > Math.Max(7.0, shaftLen * 0.085))
        {
            return null;
        }

        // 2. Analyze arrowhead region pts[tipIdx..n-1]
        double ux = (tip.X - start.X) / shaftLen;
        double uy = (tip.Y - start.Y) / shaftLen;
        double nx = -uy, ny = ux;

        double maxHeadDist = Math.Clamp(shaftLen * 0.42, 16.0, 82.0);
        double maxBackAlong = 0.0;
        double maxForwardPast = 0.0;
        double maxPosPerp = 0.0;
        double maxNegPerp = 0.0;
        int firstBarbPeakIdx = tipIdx;
        double firstBarbPeakDist = 0.0;

        for (int i = tipIdx + 1; i < n; i++)
        {
            double dx = pts[i].X - tip.X;
            double dy = pts[i].Y - tip.Y;
            double distFromTip = double.Hypot(dx, dy);
            if (distFromTip > maxHeadDist)
            {
                return null; // Tail wanders too far from tip -> not an arrowhead
            }

            double along = (dx * ux) + (dy * uy);
            double perp = (dx * nx) + (dy * ny);
            if (along > maxForwardPast) maxForwardPast = along;
            if (-along > maxBackAlong) maxBackAlong = -along;
            if (perp > maxPosPerp) maxPosPerp = perp;
            if (-perp > maxNegPerp) maxNegPerp = -perp;

            if (distFromTip > firstBarbPeakDist)
            {
                firstBarbPeakDist = distFromTip;
                firstBarbPeakIdx = i;
            }
        }

        double maxPerp = Math.Max(maxPosPerp, maxNegPerp);
        // Reject straight back-and-forth retracing (needs visible sideways barb flare!)
        // and reject stray forward continuation past tip.
        if (maxForwardPast > Math.Max(6.0, shaftLen * 0.08) ||
            maxBackAlong < Math.Max(7.0, shaftLen * 0.065) ||
            maxPerp < Math.Max(5.0, shaftLen * 0.055) ||
            maxPerp > shaftLen * 0.40)
        {
            return null;
        }

        // Verify the barb leaves the tip sharply backward (acute arrowhead angle <= ~62° from -u)
        double bdx = pts[firstBarbPeakIdx].X - tip.X;
        double bdy = pts[firstBarbPeakIdx].Y - tip.Y;
        double bLen = double.Hypot(bdx, bdy);
        if (bLen < 6.0) return null;
        double backDot = ((bdx * ux) + (bdy * uy)) / bLen;
        if (backDot > -0.42)
        {
            return null;
        }

        // If only a single-sided barb (no wing on opposite side), require an extra-sharp harpoon angle
        // and shorter barb ratio so letters like '7' or 'L' never false-trigger
        bool hasBothWings = maxPosPerp >= Math.Max(4.5, shaftLen * 0.045) &&
                            maxNegPerp >= Math.Max(4.5, shaftLen * 0.045);
        if (!hasBothWings && (backDot > -0.58 || bLen > shaftLen * 0.36))
        {
            return null;
        }

        // Gentle ±3.5° magnetic snap to 0° / 45° / 90°
        double angle = Math.Atan2(tip.Y - start.Y, tip.X - start.X);
        double snappedAngle = Math.Round(angle / (Math.PI / 4.0)) * (Math.PI / 4.0);
        var finalEnd = tip;
        if (Math.Abs(RecognizedShape.NormalizeAngle(angle - snappedAngle)) <= 3.5 * Math.PI / 180.0)
        {
            finalEnd = (
                Math.Max(0.0, start.X + (Math.Cos(snappedAngle) * shaftLen)),
                Math.Max(0.0, start.Y + (Math.Sin(snappedAngle) * shaftLen)));
        }

        return new RecognizedShape
        {
            Kind = CanvasShapeKind.Arrow,
            IsLine = true,
            LineStart = start,
            LineEnd = finalEnd,
            Center = ((start.X + finalEnd.X) * 0.5, (start.Y + finalEnd.Y) * 0.5),
            BaseLocalVertices = [],
            ReferenceRadius = Math.Max(8.0, shaftLen * 0.5),
            ReferenceAngleRad = Math.Atan2(finalEnd.Y - start.Y, finalEnd.X - start.X)
        };
    }

    private static List<(double X, double Y)>? ExtractClosedLoop(List<(double X, double Y)> pts, double diag)
    {
        int n = pts.Count;
        double directGap = Dist(pts[0], pts[^1]);
        if (directGap <= Math.Max(28.0, diag * 0.36))
        {
            return pts;
        }

        // Allow slight start/end overshoot when drawing a closed shape quickly
        int window = Math.Max(3, n / 6);
        double bestDist = double.PositiveInfinity;
        int bestI = 0, bestJ = n - 1;
        for (int i = 0; i < window; i++)
        {
            for (int j = n - window; j < n; j++)
            {
                double d = Dist(pts[i], pts[j]);
                if (d < bestDist)
                {
                    bestDist = d;
                    bestI = i;
                    bestJ = j;
                }
            }
        }

        if (bestDist <= Math.Max(22.0, diag * 0.24) && bestJ - bestI >= 16)
        {
            return pts.GetRange(bestI, bestJ - bestI + 1);
        }

        return null;
    }

    private static RecognizedShape? TryRecognizeFivePointStar(
        List<(double X, double Y)> loop,
        double diag,
        (double X, double Y) holdPoint)
    {
        var centroid = ComputeCentroid(loop);

        // Way A: Classic 1-stroke pentagram (5 sharp outer tips + self-intersecting chords)
        var simplified = RamerDouglasPeucker(loop, Math.Clamp(diag * 0.055, 5.0, 24.0));
        simplified = MergeCloseVertices(simplified, diag * 0.14, isClosed: true);

        if (simplified.Count == 5)
        {
            int crossings = CountSelfIntersections(simplified);
            int sharpTips = 0;
            for (int i = 0; i < 5; i++)
            {
                var prev = simplified[(i + 4) % 5];
                var cur = simplified[i];
                var next = simplified[(i + 1) % 5];
                double cosTurn = ComputeTurnCosine(prev, cur, next);
                // Pentagram tip turns ~144° (interior angle ~36° -> cosTurn ≈ -0.81)
                if (cosTurn <= -0.45)
                {
                    sharpTips++;
                }
            }

            if (crossings >= 3 && sharpTips >= 4)
            {
                double cx = simplified.Average(p => p.X);
                double cy = simplified.Average(p => p.Y);
                double avgR = simplified.Average(p => double.Hypot(p.X - cx, p.Y - cy));
                double topAngle = FindNearestTopAngle(simplified, (cx, cy));
                return BuildStarShape((cx, cy), avgR, avgR * 0.382, topAngle, holdPoint);
            }
        }

        // Way B: 10-corner outline star (5 outer radial peaks alternating with 5 inner valleys)
        int n = loop.Count;
        var radii = new double[n];
        for (int i = 0; i < n; i++)
        {
            radii[i] = double.Hypot(loop[i].X - centroid.X, loop[i].Y - centroid.Y);
        }

        // Smooth circularly (radius 2 window) to suppress hand jitter
        var smoothR = new double[n];
        for (int i = 0; i < n; i++)
        {
            double sum = 0;
            for (int k = -2; k <= 2; k++) sum += radii[(i + k + n) % n];
            smoothR[i] = sum / 5.0;
        }

        double maxR = smoothR.Max();
        double minR = smoothR.Min();
        if (maxR > 12.0 && minR / maxR >= 0.18 && minR / maxR <= 0.72)
        {
            var peakIndices = new List<int>();
            var valleyIndices = new List<int>();
            int halfWin = Math.Max(3, n / 24);
            for (int i = 0; i < n; i++)
            {
                double val = smoothR[i];
                bool isMax = true, isMin = true;
                for (int k = -halfWin; k <= halfWin; k++)
                {
                    if (k == 0) continue;
                    double nb = smoothR[(i + k + n) % n];
                    if (nb > val) isMax = false;
                    if (nb < val) isMin = false;
                }
                if (isMax && val >= minR + ((maxR - minR) * 0.55))
                {
                    if (peakIndices.Count == 0 || CircularIndexDist(i, peakIndices[^1], n) >= halfWin)
                    {
                        peakIndices.Add(i);
                    }
                }
                else if (isMin && val <= minR + ((maxR - minR) * 0.45))
                {
                    if (valleyIndices.Count == 0 || CircularIndexDist(i, valleyIndices[^1], n) >= halfWin)
                    {
                        valleyIndices.Add(i);
                    }
                }
            }

            // Merge wrap-around duplicates
            if (peakIndices.Count > 1 && CircularIndexDist(peakIndices[0], peakIndices[^1], n) < halfWin)
            {
                peakIndices.RemoveAt(peakIndices.Count - 1);
            }
            if (valleyIndices.Count > 1 && CircularIndexDist(valleyIndices[0], valleyIndices[^1], n) < halfWin)
            {
                valleyIndices.RemoveAt(valleyIndices.Count - 1);
            }

            if (peakIndices.Count == 5 && valleyIndices.Count is >= 4 and <= 6)
            {
                var peakPts = peakIndices.Select(idx => loop[idx]).ToList();
                double avgPeak = peakIndices.Average(idx => smoothR[idx]);
                double avgValley = valleyIndices.Average(idx => smoothR[idx]);
                double ratio = avgValley / Math.Max(1.0, avgPeak);
                if (ratio is >= 0.22 and <= 0.68)
                {
                    // Verify angular spacing of the 5 peaks is roughly pentagonal (~72° apart)
                    var angles = peakPts.Select(p => Math.Atan2(p.Y - centroid.Y, p.X - centroid.X)).OrderBy(a => a).ToList();
                    bool goodSpacing = true;
                    for (int i = 0; i < 5; i++)
                    {
                        double diff = i < 4 ? (angles[i + 1] - angles[i]) : ((angles[0] + 2.0 * Math.PI) - angles[4]);
                        if (diff < 36.0 * Math.PI / 180.0 || diff > 108.0 * Math.PI / 180.0)
                        {
                            goodSpacing = false;
                            break;
                        }
                    }

                    if (goodSpacing)
                    {
                        double topAngle = FindNearestTopAngle(peakPts, centroid);
                        double cleanInner = Math.Clamp(avgValley, avgPeak * 0.34, avgPeak * 0.52);
                        return BuildStarShape(centroid, avgPeak, cleanInner, topAngle, holdPoint);
                    }
                }
            }
        }

        return null;
    }

    private static RecognizedShape BuildStarShape(
        (double X, double Y) center,
        double outerRadius,
        double innerRadius,
        double startAngleRad,
        (double X, double Y) holdPoint)
    {
        // Snap topmost tip cleanly vertical (-90°) only if already within ±10° so tilted stars don't jump
        double verticalUp = -Math.PI * 0.5;
        if (Math.Abs(RecognizedShape.NormalizeAngle(startAngleRad - verticalUp)) <= 10.0 * Math.PI / 180.0)
        {
            startAngleRad = verticalUp;
        }

        var local = new List<(double X, double Y)>(11);
        for (int i = 0; i <= 10; i++)
        {
            double ang = startAngleRad + ((i % 10) * (Math.PI / 5.0));
            double r = (i % 2 == 0) ? outerRadius : innerRadius;
            local.Add((Math.Cos(ang) * r, Math.Sin(ang) * r));
        }

        return CreateClosedShapeResult(CanvasShapeKind.Star, center, local, holdPoint);
    }

    private static List<(double X, double Y)> ExtractPolygonCorners(
        List<(double X, double Y)> loop,
        (double X, double Y) center,
        double diag)
    {
        // Rotate loop so index 0 is the point farthest from the centroid (always a genuine corner on polygons!)
        int farIdx = 0;
        double maxDistSq = -1;
        for (int i = 0; i < loop.Count; i++)
        {
            double dx = loop[i].X - center.X;
            double dy = loop[i].Y - center.Y;
            double dSq = (dx * dx) + (dy * dy);
            if (dSq > maxDistSq)
            {
                maxDistSq = dSq;
                farIdx = i;
            }
        }

        var rotated = new List<(double X, double Y)>(loop.Count + 1);
        for (int i = 0; i < loop.Count; i++)
        {
            rotated.Add(loop[(farIdx + i) % loop.Count]);
        }
        rotated.Add(rotated[0]);

        double eps = Math.Clamp(diag * 0.045, 4.0, 20.0);
        var simplified = RamerDouglasPeucker(rotated, eps);
        if (simplified.Count > 1 && Dist(simplified[0], simplified[^1]) < diag * 0.08)
        {
            simplified.RemoveAt(simplified.Count - 1);
        }

        ComputeBounds(loop, out double lMinX, out double lMinY, out double lMaxX, out double lMaxY);
        double minSide = Math.Max(8.0, Math.Min(lMaxX - lMinX, lMaxY - lMinY));
        double mergeDist = Math.Min(diag * 0.085, minSide * 0.35);
        simplified = MergeCloseVertices(simplified, mergeDist, isClosed: true);

        // Iteratively remove shallow pseudo-corners (< 22° turn)
        bool removed = true;
        while (removed && simplified.Count > 3)
        {
            removed = false;
            for (int i = 0; i < simplified.Count; i++)
            {
                var prev = simplified[(i - 1 + simplified.Count) % simplified.Count];
                var cur = simplified[i];
                var next = simplified[(i + 1) % simplified.Count];
                double cosTurn = ComputeTurnCosine(prev, cur, next);
                // Turn < 22° means cos(turn) > cos(22°) ≈ 0.927
                if (cosTurn > 0.927)
                {
                    simplified.RemoveAt(i);
                    removed = true;
                    break;
                }
            }
        }

        return simplified;
    }

    /// <summary>
    /// Directly fits an oriented rectangle to the closed loop using 90°-folded tangent orientation
    /// (plus axis-aligned 0° candidate), checking area fill ratio, 4-edge coverage, and RMS fit.
    /// Prevents hand-drawn rectangles with slightly rounded corners or narrow proportions from
    /// being misclassified as hexagons, pentagons, or triangles.
    /// </summary>
    private static RecognizedShape? TryFitDirectOrientedRectangle(
        List<(double X, double Y)> loop,
        (double X, double Y) center,
        double diag,
        (double X, double Y) holdPoint,
        out double bestRmsErr)
    {
        bestRmsErr = double.PositiveInfinity;
        int n = loop.Count;
        if (n < 16) return null;

        // Compute dominant 90°-folded tangent angle across the loop
        double sumCos4 = 0, sumSin4 = 0;
        for (int i = 0; i < n; i++)
        {
            var a = loop[i];
            var b = loop[(i + 2) % n];
            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            double segLen = double.Hypot(dx, dy);
            if (segLen < 0.5) continue;
            double ea = Math.Atan2(dy, dx);
            sumCos4 += segLen * Math.Cos(4.0 * ea);
            sumSin4 += segLen * Math.Sin(4.0 * ea);
        }
        double dominantTheta = 0.25 * Math.Atan2(sumSin4, sumCos4);
        double snap90 = Math.Round(dominantTheta / (Math.PI / 2.0)) * (Math.PI / 2.0);
        if (Math.Abs(RecognizedShape.NormalizeAngle(dominantTheta - snap90)) <= 10.0 * Math.PI / 180.0)
        {
            dominantTheta = snap90;
        }

        // Compute actual signed polygon area of the loop
        double signedArea2 = 0.0;
        for (int i = 0; i < n; i++)
        {
            var p = loop[i];
            var q = loop[(i + 1) % n];
            signedArea2 += (p.X * q.Y) - (q.X * p.Y);
        }
        double loopArea = Math.Abs(signedArea2) * 0.5;

        double[] candidateAngles = [0.0, dominantTheta];
        double bestTheta = 0.0;
        double bestMinU = 0, bestMaxU = 0, bestMinV = 0, bestMaxV = 0;
        bool foundValid = false;

        foreach (double theta in candidateAngles)
        {
            double ux = Math.Cos(theta), uy = Math.Sin(theta);
            double vx = -uy, vy = ux;

            double minU = double.PositiveInfinity, maxU = double.NegativeInfinity;
            double minV = double.PositiveInfinity, maxV = double.NegativeInfinity;
            for (int i = 0; i < n; i++)
            {
                double pu = ((loop[i].X - center.X) * ux) + ((loop[i].Y - center.Y) * uy);
                double pv = ((loop[i].X - center.X) * vx) + ((loop[i].Y - center.Y) * vy);
                if (pu < minU) minU = pu;
                if (pu > maxU) maxU = pu;
                if (pv < minV) minV = pv;
                if (pv > maxV) maxV = pv;
            }

            double w = maxU - minU;
            double h = maxV - minV;
            if (w < 12.0 || h < 12.0) continue;

            double rectArea = w * h;
            double areaRatio = loopArea / Math.Max(1.0, rectArea);
            // Triangles have areaRatio ~0.50; ellipses ~0.785; regular hexagons ~0.75; rectangles ~0.85..1.02!
            if (areaRatio < 0.80 || areaRatio > 1.08) continue;

            // Check distance of every loop point to the 4 rectangle edges + verify all 4 edges are populated
            double edgeTol = Math.Max(8.0, Math.Min(w, h) * 0.22);
            int[] edgeCounts = new int[4];
            double sumSq = 0.0;
            for (int i = 0; i < n; i++)
            {
                double pu = ((loop[i].X - center.X) * ux) + ((loop[i].Y - center.Y) * uy);
                double pv = ((loop[i].X - center.X) * vx) + ((loop[i].Y - center.Y) * vy);
                double dL = Math.Abs(pu - minU);
                double dR = Math.Abs(maxU - pu);
                double dT = Math.Abs(pv - minV);
                double dB = Math.Abs(maxV - pv);

                double dMin = dL;
                int edgeIdx = 0;
                if (dR < dMin) { dMin = dR; edgeIdx = 1; }
                if (dT < dMin) { dMin = dT; edgeIdx = 2; }
                if (dB < dMin) { dMin = dB; edgeIdx = 3; }

                sumSq += dMin * dMin;
                if (dMin <= edgeTol) edgeCounts[edgeIdx]++;
            }

            // All 4 sides of the rectangle must actually have drawn stroke points along them
            int minEdgePts = Math.Max(3, n / 28);
            if (edgeCounts[0] < minEdgePts || edgeCounts[1] < minEdgePts ||
                edgeCounts[2] < minEdgePts || edgeCounts[3] < minEdgePts)
            {
                continue;
            }

            double rms = Math.Sqrt(sumSq / n) / Math.Max(1.0, diag);
            if (rms < bestRmsErr)
            {
                bestRmsErr = rms;
                bestTheta = theta;
                bestMinU = minU;
                bestMaxU = maxU;
                bestMinV = minV;
                bestMaxV = maxV;
                foundValid = true;
            }
        }

        if (!foundValid || bestRmsErr > 0.065)
        {
            return null;
        }

        double bux = Math.Cos(bestTheta), buy = Math.Sin(bestTheta);
        double bvx = -buy, bvy = bux;
        double midU = (bestMinU + bestMaxU) * 0.5;
        double midV = (bestMinV + bestMaxV) * 0.5;
        var exactCenter = (
            X: center.X + (midU * bux) + (midV * bvx),
            Y: center.Y + (midU * buy) + (midV * bvy));
        double halfW = (bestMaxU - bestMinU) * 0.5;
        double halfH = (bestMaxV - bestMinV) * 0.5;
        if (Math.Min(halfW, halfH) / Math.Max(1.0, Math.Max(halfW, halfH)) >= 0.88)
        {
            double avg = (halfW + halfH) * 0.5;
            halfW = avg;
            halfH = avg;
        }

        bool isDiamondTilt = Math.Abs(RecognizedShape.NormalizeAngle(bestTheta - (Math.PI / 4.0))) <= 9.0 * Math.PI / 180.0 ||
                             Math.Abs(RecognizedShape.NormalizeAngle(bestTheta + (Math.PI / 4.0))) <= 9.0 * Math.PI / 180.0;
        (double X, double Y) MakePt(double u, double v) => ((u * bux) + (v * bvx), (u * buy) + (v * bvy));
        List<(double X, double Y)> local =
        [
            MakePt(-halfW, -halfH),
            MakePt(halfW, -halfH),
            MakePt(halfW, halfH),
            MakePt(-halfW, halfH),
            MakePt(-halfW, -halfH)
        ];
        return CreateClosedShapeResult(isDiamondTilt ? CanvasShapeKind.Diamond : CanvasShapeKind.Rectangle, exactCenter, local, holdPoint);
    }

    private static (double RmsErr, double AvgEdgeBulgeRatio) EvaluatePolygonFit(
        List<(double X, double Y)> loop,
        List<(double X, double Y)> corners,
        double diag)
    {
        int m = corners.Count;
        double sumSq = 0.0;
        var edgeMaxDev = new double[m];

        for (int i = 0; i < loop.Count; i++)
        {
            var p = loop[i];
            double bestDistSq = double.PositiveInfinity;
            int bestEdge = 0;
            for (int e = 0; e < m; e++)
            {
                var a = corners[e];
                var b = corners[(e + 1) % m];
                double dSq = StrokeGeometry.PointToSegmentDistanceSquared(p.X, p.Y, a.X, a.Y, b.X, b.Y);
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    bestEdge = e;
                }
            }
            sumSq += bestDistSq;
            double d = Math.Sqrt(bestDistSq);
            if (d > edgeMaxDev[bestEdge])
            {
                edgeMaxDev[bestEdge] = d;
            }
        }

        double rms = Math.Sqrt(sumSq / Math.Max(1, loop.Count)) / Math.Max(1.0, diag);

        double bulgeSum = 0.0;
        int bulgeCount = 0;
        for (int e = 0; e < m; e++)
        {
            double edgeLen = Dist(corners[e], corners[(e + 1) % m]);
            if (edgeLen > 1.0)
            {
                bulgeSum += edgeMaxDev[e] / edgeLen;
                bulgeCount++;
            }
        }

        double avgBulge = bulgeCount > 0 ? bulgeSum / bulgeCount : 1.0;
        return (rms, avgBulge);
    }

    private static RecognizedShape BuildSnappedTriangle(
        List<(double X, double Y)> c,
        List<(double X, double Y)> loop,
        (double X, double Y) holdPoint)
    {
        double s0 = Dist(c[0], c[1]);
        double s1 = Dist(c[1], c[2]);
        double s2 = Dist(c[2], c[0]);
        double minS = Math.Min(s0, Math.Min(s1, s2));
        double maxS = Math.Max(s0, Math.Max(s1, s2));

        double a0 = ComputeInteriorAngleDeg(c[2], c[0], c[1]);
        double a1 = ComputeInteriorAngleDeg(c[0], c[1], c[2]);
        double a2 = ComputeInteriorAngleDeg(c[1], c[2], c[0]);

        // 1. Equilateral triangle (symmetric 3-gon)
        if (minS / Math.Max(1.0, maxS) >= 0.78 &&
            Math.Abs(a0 - 60.0) <= 16.0 &&
            Math.Abs(a1 - 60.0) <= 16.0 &&
            Math.Abs(a2 - 60.0) <= 16.0)
        {
            return BuildRegularPolygonShape(CanvasShapeKind.Triangle, c, loop, sides: 3, holdPoint);
        }

        // 2. Right triangle (one angle near 90°)
        double[] angles = [a0, a1, a2];
        int rightIdx = -1;
        double bestRightDiff = 15.0;
        for (int i = 0; i < 3; i++)
        {
            double diff = Math.Abs(angles[i] - 90.0);
            if (diff < bestRightDiff)
            {
                bestRightDiff = diff;
                rightIdx = i;
            }
        }

        if (rightIdx >= 0)
        {
            var vRight = c[rightIdx];
            var vA = c[(rightIdx + 1) % 3];
            var vB = c[(rightIdx + 2) % 3];

            double lenA = Dist(vRight, vA);
            double lenB = Dist(vRight, vB);
            double angA = Math.Atan2(vA.Y - vRight.Y, vA.X - vRight.X);
            double snappedA = Math.Round(angA / (Math.PI / 2.0)) * (Math.PI / 2.0);
            if (Math.Abs(RecognizedShape.NormalizeAngle(angA - snappedA)) <= 14.0 * Math.PI / 180.0)
            {
                angA = snappedA;
            }

            // Pick perpendicular direction (+90° or -90°) matching original handedness
            double cross = ((vA.X - vRight.X) * (vB.Y - vRight.Y)) - ((vA.Y - vRight.Y) * (vB.X - vRight.X));
            double angB = angA + (cross >= 0 ? Math.PI * 0.5 : -Math.PI * 0.5);

            var cleanA = (X: vRight.X + (Math.Cos(angA) * lenA), Y: vRight.Y + (Math.Sin(angA) * lenA));
            var cleanB = (X: vRight.X + (Math.Cos(angB) * lenB), Y: vRight.Y + (Math.Sin(angB) * lenB));
            var center = (X: (vRight.X + cleanA.X + cleanB.X) / 3.0, Y: (vRight.Y + cleanA.Y + cleanB.Y) / 3.0);
            List<(double X, double Y)> local =
            [
                (vRight.X - center.X, vRight.Y - center.Y),
                (cleanA.X - center.X, cleanA.Y - center.Y),
                (cleanB.X - center.X, cleanB.Y - center.Y),
                (vRight.X - center.X, vRight.Y - center.Y)
            ];
            return CreateClosedShapeResult(CanvasShapeKind.Triangle, center, local, holdPoint);
        }

        // 3. Clean symmetric isosceles or general crisp 3-vertex triangle
        var triCenter = (X: (c[0].X + c[1].X + c[2].X) / 3.0, Y: (c[0].Y + c[1].Y + c[2].Y) / 3.0);
        // Check if two legs are roughly equal -> symmetrize apex over base midpoint
        int apexIdx = -1;
        double[] oppLens = [s1, s2, s0]; // side opposite c[0], c[1], c[2]
        for (int i = 0; i < 3; i++)
        {
            double l1 = oppLens[(i + 1) % 3];
            double l2 = oppLens[(i + 2) % 3];
            if (Math.Min(l1, l2) / Math.Max(1.0, Math.Max(l1, l2)) >= 0.80)
            {
                apexIdx = i;
                break;
            }
        }

        if (apexIdx >= 0)
        {
            var b1 = c[(apexIdx + 1) % 3];
            var b2 = c[(apexIdx + 2) % 3];
            var apex = c[apexIdx];
            var mid = (X: (b1.X + b2.X) * 0.5, Y: (b1.Y + b2.Y) * 0.5);
            double baseLen = Dist(b1, b2);
            double baseAng = Math.Atan2(b2.Y - b1.Y, b2.X - b1.X);
            double snapBase = Math.Round(baseAng / (Math.PI / 2.0)) * (Math.PI / 2.0);
            if (Math.Abs(RecognizedShape.NormalizeAngle(baseAng - snapBase)) <= 14.0 * Math.PI / 180.0)
            {
                baseAng = snapBase;
            }
            double ux = Math.Cos(baseAng), uy = Math.Sin(baseAng);
            double nx = -uy, ny = ux;
            double signedH = ((apex.X - mid.X) * nx) + ((apex.Y - mid.Y) * ny);

            var cleanB1 = (X: mid.X - (ux * baseLen * 0.5), Y: mid.Y - (uy * baseLen * 0.5));
            var cleanB2 = (X: mid.X + (ux * baseLen * 0.5), Y: mid.Y + (uy * baseLen * 0.5));
            var cleanApex = (X: mid.X + (nx * signedH), Y: mid.Y + (ny * signedH));
            var isoCenter = (X: (cleanB1.X + cleanB2.X + cleanApex.X) / 3.0, Y: (cleanB1.Y + cleanB2.Y + cleanApex.Y) / 3.0);
            List<(double X, double Y)> local =
            [
                (cleanApex.X - isoCenter.X, cleanApex.Y - isoCenter.Y),
                (cleanB2.X - isoCenter.X, cleanB2.Y - isoCenter.Y),
                (cleanB1.X - isoCenter.X, cleanB1.Y - isoCenter.Y),
                (cleanApex.X - isoCenter.X, cleanApex.Y - isoCenter.Y)
            ];
            return CreateClosedShapeResult(CanvasShapeKind.Triangle, isoCenter, local, holdPoint);
        }

        List<(double X, double Y)> rawLocal =
        [
            (c[0].X - triCenter.X, c[0].Y - triCenter.Y),
            (c[1].X - triCenter.X, c[1].Y - triCenter.Y),
            (c[2].X - triCenter.X, c[2].Y - triCenter.Y),
            (c[0].X - triCenter.X, c[0].Y - triCenter.Y)
        ];
        return CreateClosedShapeResult(CanvasShapeKind.Triangle, triCenter, rawLocal, holdPoint);
    }

    private static RecognizedShape BuildSnappedQuad(
        List<(double X, double Y)> c,
        List<(double X, double Y)> loop,
        (double X, double Y) holdPoint)
    {
        var center = (
            X: (c[0].X + c[1].X + c[2].X + c[3].X) * 0.25,
            Y: (c[0].Y + c[1].Y + c[2].Y + c[3].Y) * 0.25);

        var e = new (double X, double Y)[4];
        var len = new double[4];
        var ang = new double[4];
        for (int i = 0; i < 4; i++)
        {
            var ptA = c[i];
            var ptB = c[(i + 1) % 4];
            e[i] = (ptB.X - ptA.X, ptB.Y - ptA.Y);
            len[i] = double.Hypot(e[i].X, e[i].Y);
            ang[i] = ComputeInteriorAngleDeg(c[(i + 3) % 4], c[i], c[(i + 1) % 4]);
        }

        double avgRightDev = ang.Average(a => Math.Abs(a - 90.0));
        double maxRightDev = ang.Max(a => Math.Abs(a - 90.0));

        // 1. Rectangle / Square / 45°-Rotated Diamond
        if (avgRightDev <= 16.0 && maxRightDev <= 26.0)
        {
            // Weighted dominant edge angle across all 4 edges (90° folded) for zero tilt drift
            double sumCos4 = 0, sumSin4 = 0;
            for (int i = 0; i < 4; i++)
            {
                if (len[i] < 1.0) continue;
                double ea = Math.Atan2(e[i].Y, e[i].X);
                sumCos4 += len[i] * Math.Cos(4.0 * ea);
                sumSin4 += len[i] * Math.Sin(4.0 * ea);
            }
            double theta = 0.25 * Math.Atan2(sumSin4, sumCos4);

            // Gentle ±9° magnetic snap to 0°/90° or 45°/135° so edges stay right on the drawn lines
            double snap90 = Math.Round(theta / (Math.PI / 2.0)) * (Math.PI / 2.0);
            double snap45 = Math.Round(theta / (Math.PI / 4.0)) * (Math.PI / 4.0);
            bool isDiamondTilt = false;

            if (Math.Abs(RecognizedShape.NormalizeAngle(theta - snap90)) <= 9.0 * Math.PI / 180.0)
            {
                theta = snap90;
            }
            else if (Math.Abs(RecognizedShape.NormalizeAngle(theta - snap45)) <= 9.0 * Math.PI / 180.0)
            {
                theta = snap45;
                isDiamondTilt = true;
            }

            double ux = Math.Cos(theta), uy = Math.Sin(theta);
            double vx = -uy, vy = ux;

            // Project ALL resampled loop points onto the oriented frame so rounded corners never pull
            // the snapped rectangle inward or shift its center away from the drawn edges!
            double minU = double.PositiveInfinity, maxU = double.NegativeInfinity;
            double minV = double.PositiveInfinity, maxV = double.NegativeInfinity;
            for (int i = 0; i < loop.Count; i++)
            {
                double pu = ((loop[i].X - center.X) * ux) + ((loop[i].Y - center.Y) * uy);
                double pv = ((loop[i].X - center.X) * vx) + ((loop[i].Y - center.Y) * vy);
                if (pu < minU) minU = pu;
                if (pu > maxU) maxU = pu;
                if (pv < minV) minV = pv;
                if (pv > maxV) maxV = pv;
            }

            // Re-center strictly on the exact geometric midpoint of the drawn edges (eliminates offset!)
            double midU = (minU + maxU) * 0.5;
            double midV = (minV + maxV) * 0.5;
            var exactCenter = (
                X: center.X + (midU * ux) + (midV * vx),
                Y: center.Y + (midU * uy) + (midV * vy));

            double halfW = (maxU - minU) * 0.5;
            double halfH = (maxV - minV) * 0.5;
            // Snap nearly-equal sides to an exact symmetric Square
            if (Math.Min(halfW, halfH) / Math.Max(1.0, Math.Max(halfW, halfH)) >= 0.88)
            {
                double avg = (halfW + halfH) * 0.5;
                halfW = avg;
                halfH = avg;
            }

            (double X, double Y) MakePt(double u, double v) => ((u * ux) + (v * vx), (u * uy) + (v * vy));
            List<(double X, double Y)> local =
            [
                MakePt(-halfW, -halfH),
                MakePt(halfW, -halfH),
                MakePt(halfW, halfH),
                MakePt(-halfW, halfH),
                MakePt(-halfW, -halfH)
            ];

            var kind = isDiamondTilt ? CanvasShapeKind.Diamond : CanvasShapeKind.Rectangle;
            return CreateClosedShapeResult(kind, exactCenter, local, holdPoint);
        }

        // 2. Diamond / Rhombus (equal-ish sides & perpendicular diagonals)
        double minLen = len.Min();
        double maxLen = len.Max();
        double d0x = c[2].X - c[0].X, d0y = c[2].Y - c[0].Y;
        double d1x = c[3].X - c[1].X, d1y = c[3].Y - c[1].Y;
        double d0Len = double.Hypot(d0x, d0y);
        double d1Len = double.Hypot(d1x, d1y);
        double diagDot = (d0Len > 1 && d1Len > 1)
            ? Math.Abs(((d0x * d1x) + (d0y * d1y)) / (d0Len * d1Len))
            : 1.0;

        if (minLen / Math.Max(1.0, maxLen) >= 0.74 && diagDot <= 0.28)
        {
            double ang0 = Math.Atan2(d0y, d0x);
            double snapAxis = Math.Round(ang0 / (Math.PI / 2.0)) * (Math.PI / 2.0);
            if (Math.Abs(RecognizedShape.NormalizeAngle(ang0 - snapAxis)) <= 15.0 * Math.PI / 180.0)
            {
                ang0 = snapAxis;
            }
            double ux = Math.Cos(ang0), uy = Math.Sin(ang0);
            double vx = -uy, vy = ux;
            double r0 = d0Len * 0.5;
            double r1 = d1Len * 0.5;
            List<(double X, double Y)> local =
            [
                (ux * r0, uy * r0),
                (vx * r1, vy * r1),
                (-ux * r0, -uy * r0),
                (-vx * r1, -vy * r1),
                (ux * r0, uy * r0)
            ];
            return CreateClosedShapeResult(CanvasShapeKind.Diamond, center, local, holdPoint);
        }

        // 3. Parallelogram (opposite sides parallel, slanted corners)
        double para02 = (len[0] > 1 && len[2] > 1)
            ? Math.Abs(((e[0].X * e[2].X) + (e[0].Y * e[2].Y)) / (len[0] * len[2]))
            : 0.0;
        double para13 = (len[1] > 1 && len[3] > 1)
            ? Math.Abs(((e[1].X * e[3].X) + (e[1].Y * e[3].Y)) / (len[1] * len[3]))
            : 0.0;

        if (para02 >= 0.80 && para13 >= 0.80)
        {
            var vA = (X: (e[0].X - e[2].X) * 0.5, Y: (e[0].Y - e[2].Y) * 0.5);
            var vB = (X: (e[1].X - e[3].X) * 0.5, Y: (e[1].Y - e[3].Y) * 0.5);

            // Snap the longer base vector cleanly to horizontal/vertical if within ±13°
            double lenA = double.Hypot(vA.X, vA.Y);
            double lenB = double.Hypot(vB.X, vB.Y);
            if (lenA >= lenB && lenA > 1.0)
            {
                double a = Math.Atan2(vA.Y, vA.X);
                double snap = Math.Round(a / (Math.PI / 2.0)) * (Math.PI / 2.0);
                double diff = RecognizedShape.NormalizeAngle(snap - a);
                if (Math.Abs(diff) <= 13.0 * Math.PI / 180.0)
                {
                    vA = Rotate(vA, diff);
                    vB = Rotate(vB, diff);
                }
            }
            else if (lenB > 1.0)
            {
                double a = Math.Atan2(vB.Y, vB.X);
                double snap = Math.Round(a / (Math.PI / 2.0)) * (Math.PI / 2.0);
                double diff = RecognizedShape.NormalizeAngle(snap - a);
                if (Math.Abs(diff) <= 13.0 * Math.PI / 180.0)
                {
                    vA = Rotate(vA, diff);
                    vB = Rotate(vB, diff);
                }
            }

            double hAx = vA.X * 0.5, hAy = vA.Y * 0.5;
            double hBx = vB.X * 0.5, hBy = vB.Y * 0.5;
            List<(double X, double Y)> local =
            [
                (-hAx - hBx, -hAy - hBy),
                (hAx - hBx, hAy - hBy),
                (hAx + hBx, hAy + hBy),
                (-hAx + hBx, -hAy + hBy),
                (-hAx - hBx, -hAy - hBy)
            ];
            return CreateClosedShapeResult(CanvasShapeKind.Parallelogram, center, local, holdPoint);
        }

        // Fallback: clean axis-aligned rectangle from bounding box
        ComputeBounds(c, out double l, out double t, out double r, out double b);
        double hw = (r - l) * 0.5;
        double hh = (b - t) * 0.5;
        var rectCenter = ((l + r) * 0.5, (t + b) * 0.5);
        List<(double X, double Y)> fallbackLocal =
        [
            (-hw, -hh), (hw, -hh), (hw, hh), (-hw, hh), (-hw, -hh)
        ];
        return CreateClosedShapeResult(CanvasShapeKind.Rectangle, rectCenter, fallbackLocal, holdPoint);
    }

    private static RecognizedShape BuildRegularPolygonShape(
        CanvasShapeKind kind,
        List<(double X, double Y)> corners,
        List<(double X, double Y)> loop,
        int sides,
        (double X, double Y) holdPoint)
    {
        // Use geometric bounding midpoint of the drawn loop so overlap/slow sides never shift center
        ComputeBounds(loop, out double bMinX, out double bMinY, out double bMaxX, out double bMaxY);
        var rawCentroid = ComputeCentroid(corners);
        var center = (
            X: (rawCentroid.X * 0.55) + (((bMinX + bMaxX) * 0.5) * 0.45),
            Y: (rawCentroid.Y * 0.55) + (((bMinY + bMaxY) * 0.5) * 0.45));

        double step = 2.0 * Math.PI / sides;

        // Procrustes circular-mean optimal orientation across ALL N corners (minimizes total corner error!)
        double sumCos = 0.0, sumSin = 0.0;
        for (int i = 0; i < corners.Count; i++)
        {
            double a = Math.Atan2(corners[i].Y - center.Y, corners[i].X - center.X);
            sumCos += Math.Cos(sides * a);
            sumSin += Math.Sin(sides * a);
        }
        double optimalAngle = Math.Atan2(sumSin, sumCos) / sides;

        // Pick the vertex phase closest to top (-90°)
        double uprightAngle = -Math.PI * 0.5;
        double bestAngle = optimalAngle;
        double bestDiff = double.PositiveInfinity;
        for (int k = 0; k < sides; k++)
        {
            double cand = optimalAngle + (k * step);
            double diff = Math.Abs(RecognizedShape.NormalizeAngle(cand - uprightAngle));
            if (diff < bestDiff)
            {
                bestDiff = diff;
                bestAngle = cand;
            }
        }

        // Gentle ±9° snap to upright pointy-top (or flat-top for Hexagon) so tilted polygons stay right on drawn corners
        if (bestDiff <= 9.0 * Math.PI / 180.0)
        {
            bestAngle = uprightAngle;
        }
        else if (sides == 6)
        {
            double flatTop1 = -Math.PI / 3.0;
            double flatTop2 = -2.0 * Math.PI / 3.0;
            if (Math.Abs(RecognizedShape.NormalizeAngle(bestAngle - flatTop1)) <= 9.0 * Math.PI / 180.0 ||
                Math.Abs(RecognizedShape.NormalizeAngle(bestAngle - flatTop2)) <= 9.0 * Math.PI / 180.0)
            {
                bestAngle = 0.0;
            }
        }

        // Fit circumradius from actual corner distances + loop max extent so edges match the drawn perimeter
        double avgCornerR = corners.Average(p => double.Hypot(p.X - center.X, p.Y - center.Y));
        double maxLoopR = 0.0;
        for (int i = 0; i < loop.Count; i++)
        {
            double r = double.Hypot(loop[i].X - center.X, loop[i].Y - center.Y);
            if (r > maxLoopR) maxLoopR = r;
        }
        double fittedRadius = (avgCornerR * 0.72) + (maxLoopR * 0.28);

        // Fine-tune center by aligning the snapped vertices' bounding box center to the drawn loop's bounding center
        var rawLocal = new List<(double X, double Y)>(sides + 1);
        for (int i = 0; i <= sides; i++)
        {
            double ang = bestAngle + ((i % sides) * step);
            rawLocal.Add((Math.Cos(ang) * fittedRadius, Math.Sin(ang) * fittedRadius));
        }
        ComputeBounds(rawLocal, out double lMinX, out double lMinY, out double lMaxX, out double lMaxY);
        double shiftX = ((bMinX + bMaxX) * 0.5) - (center.X + ((lMinX + lMaxX) * 0.5));
        double shiftY = ((bMinY + bMaxY) * 0.5) - (center.Y + ((lMinY + lMaxY) * 0.5));
        center = (center.X + (shiftX * 0.65), center.Y + (shiftY * 0.65));

        return CreateClosedShapeResult(kind, center, rawLocal, holdPoint);
    }

    private readonly record struct EllipseFit(
        (double X, double Y) Center,
        double SemiMajor,
        double SemiMinor,
        double AngleRad,
        double RmsErr,
        double MaxDev);

    private static EllipseFit FitEllipse(List<(double X, double Y)> loop)
    {
        var center = ComputeCentroid(loop);
        double sxx = 0, syy = 0, sxy = 0;
        for (int i = 0; i < loop.Count; i++)
        {
            double dx = loop[i].X - center.X;
            double dy = loop[i].Y - center.Y;
            sxx += dx * dx;
            syy += dy * dy;
            sxy += dx * dy;
        }
        sxx /= loop.Count;
        syy /= loop.Count;
        sxy /= loop.Count;

        double angle = 0.5 * Math.Atan2(2.0 * sxy, sxx - syy);
        double ux = Math.Cos(angle), uy = Math.Sin(angle);
        double vx = -uy, vy = ux;

        double varU = 0, varV = 0;
        for (int i = 0; i < loop.Count; i++)
        {
            double dx = loop[i].X - center.X;
            double dy = loop[i].Y - center.Y;
            double u = (dx * ux) + (dy * uy);
            double v = (dx * vx) + (dy * vy);
            varU += u * u;
            varV += v * v;
        }
        double a = Math.Sqrt(Math.Max(1.0, 2.0 * varU / loop.Count));
        double b = Math.Sqrt(Math.Max(1.0, 2.0 * varV / loop.Count));

        // Ensure a >= b
        if (b > a)
        {
            (a, b) = (b, a);
            angle += Math.PI * 0.5;
            ux = Math.Cos(angle);
            uy = Math.Sin(angle);
            vx = -uy;
            vy = ux;
        }

        // Re-center on the geometric bounding midpoint in PCA space so closing overlap never drifts the center
        double minU = double.PositiveInfinity, maxU = double.NegativeInfinity;
        double minV = double.PositiveInfinity, maxV = double.NegativeInfinity;
        for (int i = 0; i < loop.Count; i++)
        {
            double dx = loop[i].X - center.X;
            double dy = loop[i].Y - center.Y;
            double pu = (dx * ux) + (dy * uy);
            double pv = (dx * vx) + (dy * vy);
            if (pu < minU) minU = pu;
            if (pu > maxU) maxU = pu;
            if (pv < minV) minV = pv;
            if (pv > maxV) maxV = pv;
        }
        double midU = (minU + maxU) * 0.5;
        double midV = (minV + maxV) * 0.5;
        center = (
            X: center.X + (midU * ux) + (midV * vx),
            Y: center.Y + (midU * uy) + (midV * vy));
        double bboxA = Math.Max(1.0, (maxU - minU) * 0.5);
        double bboxB = Math.Max(1.0, (maxV - minV) * 0.5);

        // Calibrate scale blending exact bounding-box extent (edges touch drawn outline) with mean radius
        double meanNormR = 0;
        var normR = new double[loop.Count];
        for (int i = 0; i < loop.Count; i++)
        {
            double dx = loop[i].X - center.X;
            double dy = loop[i].Y - center.Y;
            double u = ((dx * ux) + (dy * uy)) / bboxA;
            double v = ((dx * vx) + (dy * vy)) / bboxB;
            double r = double.Hypot(u, v);
            normR[i] = r;
            meanNormR += r;
        }
        meanNormR /= loop.Count;
        double fitA = (bboxA * 0.65) + ((bboxA * meanNormR) * 0.35);
        double fitB = (bboxB * 0.65) + ((bboxB * meanNormR) * 0.35);
        if (fitB > fitA)
        {
            (fitA, fitB) = (fitB, fitA);
            angle += Math.PI * 0.5;
        }

        double sumSqErr = 0;
        double maxDev = 0;
        for (int i = 0; i < loop.Count; i++)
        {
            double err = Math.Abs((normR[i] / Math.Max(1e-4, meanNormR)) - 1.0);
            sumSqErr += err * err;
            if (err > maxDev) maxDev = err;
        }
        double rmsErr = Math.Sqrt(sumSqErr / loop.Count);

        return new EllipseFit(center, fitA, fitB, angle, rmsErr, maxDev);
    }

    private static RecognizedShape BuildSnappedEllipseOrCircle(EllipseFit fit, (double X, double Y) holdPoint)
    {
        double a = fit.SemiMajor;
        double b = fit.SemiMinor;
        double angle = fit.AngleRad;

        // If aspect ratio >= 0.80 -> snap to a perfect symmetric Circle!
        if (b / Math.Max(1.0, a) >= 0.80)
        {
            double r = (a + b) * 0.5;
            a = r;
            b = r;
            angle = 0.0;
        }
        else
        {
            // Snap ellipse axes to horizontal/vertical if within ±14°
            double snap = Math.Round(angle / (Math.PI / 2.0)) * (Math.PI / 2.0);
            if (Math.Abs(RecognizedShape.NormalizeAngle(angle - snap)) <= 14.0 * Math.PI / 180.0)
            {
                angle = snap;
            }
        }

        const int segments = 64;
        double cosA = Math.Cos(angle), sinA = Math.Sin(angle);
        var local = new List<(double X, double Y)>(segments + 1);
        for (int i = 0; i <= segments; i++)
        {
            double t = (i * 2.0 * Math.PI) / segments;
            double ex = Math.Cos(t) * a;
            double ey = Math.Sin(t) * b;
            local.Add(((ex * cosA) - (ey * sinA), (ex * sinA) + (ey * cosA)));
        }

        return CreateClosedShapeResult(CanvasShapeKind.Ellipse, fit.Center, local, holdPoint);
    }

    private static RecognizedShape CreateClosedShapeResult(
        CanvasShapeKind kind,
        (double X, double Y) center,
        List<(double X, double Y)> localVertices,
        (double X, double Y) holdPoint)
    {
        double refRadius = double.Hypot(holdPoint.X - center.X, holdPoint.Y - center.Y);
        if (refRadius < 10.0)
        {
            refRadius = Math.Max(12.0, localVertices.Average(v => double.Hypot(v.X, v.Y)));
        }
        double refAngle = Math.Atan2(holdPoint.Y - center.Y, holdPoint.X - center.X);

        return new RecognizedShape
        {
            Kind = kind,
            IsLine = false,
            Center = center,
            BaseLocalVertices = localVertices,
            ReferenceRadius = refRadius,
            ReferenceAngleRad = refAngle
        };
    }

    // ==================== GEOMETRY UTILITIES ====================

    private static double ComputePathLength(IReadOnlyList<InkPoint> pts)
    {
        double len = 0.0;
        for (int i = 1; i < pts.Count; i++)
        {
            len += double.Hypot(pts[i].X - pts[i - 1].X, pts[i].Y - pts[i - 1].Y);
        }
        return len;
    }

    private static List<(double X, double Y)> ResampleUniform(IReadOnlyList<InkPoint> raw, int targetCount)
    {
        double total = ComputePathLength(raw);
        if (total < 1e-4) return [];

        double step = total / (targetCount - 1);
        var res = new List<(double X, double Y)>(targetCount) { (raw[0].X, raw[0].Y) };
        double accum = 0.0;
        var prev = (X: raw[0].X, Y: raw[0].Y);

        for (int i = 1; i < raw.Count; i++)
        {
            var cur = (X: raw[i].X, Y: raw[i].Y);
            double d = Dist(prev, cur);
            while (d > 1e-6 && accum + d >= step)
            {
                double t = (step - accum) / d;
                var q = (X: prev.X + ((cur.X - prev.X) * t), Y: prev.Y + ((cur.Y - prev.Y) * t));
                res.Add(q);
                prev = q;
                d = Dist(prev, cur);
                accum = 0.0;
                if (res.Count == targetCount) return res;
            }
            accum += d;
            prev = cur;
        }

        if (res.Count < targetCount)
        {
            res.Add((raw[^1].X, raw[^1].Y));
        }
        return res;
    }

    private static List<(double X, double Y)> RamerDouglasPeucker(List<(double X, double Y)> pts, double epsilon)
    {
        if (pts.Count <= 2) return [.. pts];

        double maxDistSq = -1;
        int index = 0;
        var first = pts[0];
        var last = pts[^1];

        for (int i = 1; i < pts.Count - 1; i++)
        {
            double dSq = StrokeGeometry.PointToSegmentDistanceSquared(
                pts[i].X, pts[i].Y, first.X, first.Y, last.X, last.Y);
            if (dSq > maxDistSq)
            {
                maxDistSq = dSq;
                index = i;
            }
        }

        if (maxDistSq > epsilon * epsilon)
        {
            var left = RamerDouglasPeucker(pts.GetRange(0, index + 1), epsilon);
            var right = RamerDouglasPeucker(pts.GetRange(index, pts.Count - index), epsilon);
            left.RemoveAt(left.Count - 1);
            left.AddRange(right);
            return left;
        }

        return [first, last];
    }

    private static List<(double X, double Y)> MergeCloseVertices(List<(double X, double Y)> verts, double minDist, bool isClosed)
    {
        if (verts.Count <= 2) return [.. verts];
        var res = new List<(double X, double Y)> { verts[0] };
        for (int i = 1; i < verts.Count; i++)
        {
            if (Dist(verts[i], res[^1]) >= minDist)
            {
                res.Add(verts[i]);
            }
        }
        if (isClosed && res.Count > 2 && Dist(res[0], res[^1]) < minDist)
        {
            res[0] = ((res[0].X + res[^1].X) * 0.5, (res[0].Y + res[^1].Y) * 0.5);
            res.RemoveAt(res.Count - 1);
        }
        return res;
    }

    private static bool IsConvexPolygon(List<(double X, double Y)> pts)
    {
        int n = pts.Count;
        if (n < 3) return false;
        int sign = 0;
        for (int i = 0; i < n; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % n];
            var c = pts[(i + 2) % n];
            double cross = ((b.X - a.X) * (c.Y - b.Y)) - ((b.Y - a.Y) * (c.X - b.X));
            if (Math.Abs(cross) < 1e-4) continue;
            int s = cross > 0 ? 1 : -1;
            if (sign == 0) sign = s;
            else if (sign != s) return false;
        }
        return sign != 0;
    }

    private static int CountSelfIntersections(List<(double X, double Y)> closedVerts)
    {
        int n = closedVerts.Count;
        int count = 0;
        for (int i = 0; i < n; i++)
        {
            var a = closedVerts[i];
            var b = closedVerts[(i + 1) % n];
            for (int j = i + 2; j < n; j++)
            {
                if (i == 0 && j == n - 1) continue; // adjacent wrap-around
                var c = closedVerts[j];
                var d = closedVerts[(j + 1) % n];
                if (SegmentsProperlyIntersect(a, b, c, d))
                {
                    count++;
                }
            }
        }
        return count;
    }

    private static bool SegmentsProperlyIntersect(
        (double X, double Y) a, (double X, double Y) b,
        (double X, double Y) c, (double X, double Y) d)
    {
        static double Cross((double X, double Y) p, (double X, double Y) q, (double X, double Y) r)
            => ((q.X - p.X) * (r.Y - p.Y)) - ((q.Y - p.Y) * (r.X - p.X));

        double o1 = Cross(a, b, c);
        double o2 = Cross(a, b, d);
        double o3 = Cross(c, d, a);
        double o4 = Cross(c, d, b);
        return ((o1 > 0 && o2 < 0) || (o1 < 0 && o2 > 0)) &&
               ((o3 > 0 && o4 < 0) || (o3 < 0 && o4 > 0));
    }

    private static double ComputeTurnCosine((double X, double Y) prev, (double X, double Y) cur, (double X, double Y) next)
    {
        double v1x = cur.X - prev.X, v1y = cur.Y - prev.Y;
        double v2x = next.X - cur.X, v2y = next.Y - cur.Y;
        double l1 = double.Hypot(v1x, v1y);
        double l2 = double.Hypot(v2x, v2y);
        if (l1 < 1e-6 || l2 < 1e-6) return 1.0;
        return Math.Clamp(((v1x * v2x) + (v1y * v2y)) / (l1 * l2), -1.0, 1.0);
    }

    private static double ComputeInteriorAngleDeg((double X, double Y) prev, (double X, double Y) cur, (double X, double Y) next)
    {
        double v1x = prev.X - cur.X, v1y = prev.Y - cur.Y;
        double v2x = next.X - cur.X, v2y = next.Y - cur.Y;
        double l1 = double.Hypot(v1x, v1y);
        double l2 = double.Hypot(v2x, v2y);
        if (l1 < 1e-6 || l2 < 1e-6) return 0.0;
        double cos = Math.Clamp(((v1x * v2x) + (v1y * v2y)) / (l1 * l2), -1.0, 1.0);
        return Math.Acos(cos) * 180.0 / Math.PI;
    }

    private static double FindNearestTopAngle(List<(double X, double Y)> pts, (double X, double Y) center)
    {
        double bestAngle = -Math.PI * 0.5;
        double bestDiff = double.PositiveInfinity;
        for (int i = 0; i < pts.Count; i++)
        {
            double ang = Math.Atan2(pts[i].Y - center.Y, pts[i].X - center.X);
            double diff = Math.Abs(RecognizedShape.NormalizeAngle(ang - (-Math.PI * 0.5)));
            if (diff < bestDiff)
            {
                bestDiff = diff;
                bestAngle = ang;
            }
        }
        return bestAngle;
    }

    private static (double X, double Y) ComputeCentroid(List<(double X, double Y)> pts)
    {
        double sx = 0, sy = 0;
        for (int i = 0; i < pts.Count; i++)
        {
            sx += pts[i].X;
            sy += pts[i].Y;
        }
        return (sx / Math.Max(1, pts.Count), sy / Math.Max(1, pts.Count));
    }

    private static void ComputeBounds(List<(double X, double Y)> pts, out double minX, out double minY, out double maxX, out double maxY)
    {
        minX = double.PositiveInfinity;
        minY = double.PositiveInfinity;
        maxX = double.NegativeInfinity;
        maxY = double.NegativeInfinity;
        for (int i = 0; i < pts.Count; i++)
        {
            if (pts[i].X < minX) minX = pts[i].X;
            if (pts[i].Y < minY) minY = pts[i].Y;
            if (pts[i].X > maxX) maxX = pts[i].X;
            if (pts[i].Y > maxY) maxY = pts[i].Y;
        }
    }

    private static (double X, double Y) Rotate((double X, double Y) v, double rad)
    {
        double c = Math.Cos(rad), s = Math.Sin(rad);
        return ((v.X * c) - (v.Y * s), (v.X * s) + (v.Y * c));
    }

    private static int CircularIndexDist(int a, int b, int n)
    {
        int d = Math.Abs(a - b);
        return Math.Min(d, n - d);
    }

    private static double Dist((double X, double Y) a, (double X, double Y) b)
        => double.Hypot(b.X - a.X, b.Y - a.Y);
}
