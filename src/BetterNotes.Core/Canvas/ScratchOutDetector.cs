using BetterNotes.Core.Models;

namespace BetterNotes.Core.Canvas;

/// <summary>
/// Detects OneNote-style scratch-out / scribble-to-erase pen gestures:
/// requires multiple roughly straight, parallel back-and-forth lines folding over the same region
/// on top of existing ink (at any angle: horizontal, diagonal, or vertical).
/// Strictly ignores Markers/Highlighters, empty canvas, and fast continuous cursive handwriting.
/// </summary>
public static class ScratchOutDetector
{
    private readonly record struct SweepSegment(int StartIdx, int EndIdx);

    /// <summary>
    /// Analyzes a newly finished stroke against existing strokes on the page.
    /// Returns the list of existing strokes to erase if the stroke is a genuine parallel
    /// scratch-out gesture over existing ink; otherwise returns an empty list.
    /// </summary>
    public static List<InkStroke> DetectTargets(
        InkStroke scribble,
        IReadOnlyList<InkStroke> existingStrokes)
    {
        // Strictly Pen-only (never triggers on Highlighter/Marker) and requires existing ink to erase
        if (scribble.Tool != InkToolKind.Pen ||
            scribble.Points.Count < 8 ||
            existingStrokes.Count == 0)
        {
            return [];
        }

        var pts = scribble.Points;
        double minX = pts[0].X, maxX = pts[0].X, minY = pts[0].Y, maxY = pts[0].Y;
        double totalLength = 0.0;
        for (int i = 1; i < pts.Count; i++)
        {
            double px = pts[i].X;
            double py = pts[i].Y;
            if (px < minX) minX = px;
            if (px > maxX) maxX = px;
            if (py < minY) minY = py;
            if (py > maxY) maxY = py;
            double dx = px - pts[i - 1].X;
            double dy = py - pts[i - 1].Y;
            totalLength += Math.Sqrt((dx * dx) + (dy * dy));
        }

        // Measure centerline extent (excluding stroke-width padding so small single-digit scribbles scale accurately)
        double rawW = maxX - minX;
        double rawH = maxY - minY;
        double rawDiag = Math.Sqrt((rawW * rawW) + (rawH * rawH));
        if (rawDiag < 10.0)
        {
            return [];
        }

        // 1. Quick AABB prefilter: must overlap at least one existing stroke
        var scribbleBounds = scribble.Bounds;
        double hitPad = Math.Max(4.0, scribble.BaseWidth * 1.5);
        var queryRect = scribbleBounds.Expand(hitPad);
        var candidates = new List<InkStroke>();
        for (int i = 0; i < existingStrokes.Count; i++)
        {
            var s = existingStrokes[i];
            if (ReferenceEquals(s, scribble) || s.Points.Count == 0) continue;
            if (s.Bounds.Intersects(queryRect))
            {
                candidates.Add(s);
            }
        }
        if (candidates.Count == 0)
        {
            return [];
        }

        // 2. Total path length must show dense folding (>= 2.55x centerline diagonal)
        if (totalLength < Math.Max(40.0, rawDiag * 2.55))
        {
            return [];
        }

        // 3. Dominant oscillation axis via 2D covariance of step vectors (rotation-invariant!)
        double sxx = 0.0, syy = 0.0, sxy = 0.0;
        for (int i = 1; i < pts.Count; i++)
        {
            double dx = pts[i].X - pts[i - 1].X;
            double dy = pts[i].Y - pts[i - 1].Y;
            sxx += dx * dx;
            syy += dy * dy;
            sxy += dx * dy;
        }

        double angle = 0.5 * Math.Atan2(2.0 * sxy, sxx - syy);
        double ux = Math.Cos(angle);
        double uy = Math.Sin(angle);

        var proj = new double[pts.Count];
        double minT = double.PositiveInfinity;
        double maxT = double.NegativeInfinity;
        for (int i = 0; i < pts.Count; i++)
        {
            double t = (pts[i].X * ux) + (pts[i].Y * uy);
            proj[i] = t;
            if (t < minT) minT = t;
            if (t > maxT) maxT = t;
        }

        double axisSpan = maxT - minT;
        if (axisSpan < 8.0)
        {
            return [];
        }

        // 4. Extract back-and-forth sweeps along the dominant axis
        double minSwing = Math.Max(6.0, axisSpan * 0.30);
        var sweeps = ExtractBackAndForthSweeps(proj, minSwing);

        // Need at least 4 sweeps (= 3 full back-and-forth reversals)
        if (sweeps.Count < 4)
        {
            return [];
        }

        // 5. Verify parallel, straight, overlapping back-and-forth lines (rejects cursive writing!)
        int parallelAlignedSweeps = 0;
        int fullWidthSweeps = 0;
        double straightnessSum = 0.0;
        int straightnessCount = 0;

        var sweepUnitVecs = new (double Vx, double Vy, double MinP, double MaxP)[sweeps.Count];

        for (int i = 0; i < sweeps.Count; i++)
        {
            var sw = sweeps[i];
            double vx = pts[sw.EndIdx].X - pts[sw.StartIdx].X;
            double vy = pts[sw.EndIdx].Y - pts[sw.StartIdx].Y;
            double chord = Math.Sqrt((vx * vx) + (vy * vy));

            double arc = 0.0;
            for (int k = sw.StartIdx + 1; k <= sw.EndIdx; k++)
            {
                double dx = pts[k].X - pts[k - 1].X;
                double dy = pts[k].Y - pts[k - 1].Y;
                arc += Math.Sqrt((dx * dx) + (dy * dy));
            }

            if (chord < 1e-3 || arc < 1e-3)
            {
                sweepUnitVecs[i] = (0, 0, 0, 0);
                continue;
            }

            double nvx = vx / chord;
            double nvy = vy / chord;
            double p0 = proj[sw.StartIdx];
            double p1 = proj[sw.EndIdx];
            double minP = Math.Min(p0, p1);
            double maxP = Math.Max(p0, p1);
            sweepUnitVecs[i] = (nvx, nvy, minP, maxP);

            // Must align closely with the shared dominant axis (within ~28 deg)
            double axisAlign = Math.Abs((nvx * ux) + (nvy * uy));
            if (axisAlign >= 0.86)
            {
                parallelAlignedSweeps++;
            }

            // Must cover a large portion of the scribble width (cursive letters only span a tiny slice of a word)
            if ((maxP - minP) >= axisSpan * 0.45)
            {
                fullWidthSweeps++;
            }

            // Straightness = chord / arc (straight scratch lines >= 0.84; curly loops ~ 0.55 - 0.78)
            straightnessSum += Math.Min(1.0, chord / arc);
            straightnessCount++;
        }

        if (parallelAlignedSweeps < 4 || fullWidthSweeps < 3 || straightnessCount < 4)
        {
            return [];
        }

        double avgStraightness = straightnessSum / straightnessCount;
        if (avgStraightness < 0.83)
        {
            return [];
        }

        // Consecutive sweeps must be strongly antiparallel (parallel back-and-forth lines)
        // AND genuinely fold back over the same axis interval (>= 50% overlap!)
        int parallelReversals = 0;
        int overlappingFoldBacks = 0;
        for (int i = 0; i < sweeps.Count - 1; i++)
        {
            var a = sweepUnitVecs[i];
            var b = sweepUnitVecs[i + 1];
            double cosAngle = (a.Vx * b.Vx) + (a.Vy * b.Vy);
            if (cosAngle <= -0.74)
            {
                parallelReversals++;
            }

            double overlap = Math.Min(a.MaxP, b.MaxP) - Math.Max(a.MinP, b.MinP);
            double minLen = Math.Min(a.MaxP - a.MinP, b.MaxP - b.MinP);
            if (minLen > 1e-3 && overlap >= minLen * 0.50)
            {
                overlappingFoldBacks++;
            }
        }

        if (parallelReversals < 3 || overlappingFoldBacks < 3)
        {
            return [];
        }

        // 6. Find which existing strokes are actually crossed by the scribble sweeps
        double hitRadius = Math.Max(4.0, scribble.BaseWidth * 1.5);
        var targets = new List<InkStroke>();
        int totalSweepCrossings = 0;

        foreach (var candidate in candidates)
        {
            int sweepsHittingCandidate = 0;
            for (int s = 0; s < sweeps.Count; s++)
            {
                if (DoesSweepHitStroke(pts, sweeps[s], candidate, hitRadius))
                {
                    sweepsHittingCandidate++;
                }
            }

            if (sweepsHittingCandidate > 0)
            {
                targets.Add(candidate);
                totalSweepCrossings += sweepsHittingCandidate;
            }
            else if (IsSmallDotInsideScribble(candidate, scribbleBounds))
            {
                targets.Add(candidate);
            }
        }

        // Require at least 3 sweep-to-ink crossings so stray touches while writing never erase
        if (targets.Count == 0 || totalSweepCrossings < 3)
        {
            return [];
        }

        return targets;
    }

    private static List<SweepSegment> ExtractBackAndForthSweeps(double[] proj, double minSwing)
    {
        var sweeps = new List<SweepSegment>();
        int n = proj.Length;
        if (n < 2) return sweeps;

        int sweepStart = 0;
        int dir = 0; // +1 increasing, -1 decreasing
        double extremeVal = proj[0];
        int extremeIdx = 0;

        for (int i = 1; i < n; i++)
        {
            double val = proj[i];
            if (dir == 0)
            {
                double delta = val - proj[sweepStart];
                if (Math.Abs(delta) >= minSwing)
                {
                    dir = delta > 0 ? 1 : -1;
                    extremeVal = val;
                    extremeIdx = i;
                }
            }
            else if (dir > 0)
            {
                if (val >= extremeVal)
                {
                    extremeVal = val;
                    extremeIdx = i;
                }
                else if (extremeVal - val >= minSwing)
                {
                    sweeps.Add(new SweepSegment(sweepStart, extremeIdx));
                    sweepStart = extremeIdx;
                    dir = -1;
                    extremeVal = val;
                    extremeIdx = i;
                }
            }
            else
            {
                if (val <= extremeVal)
                {
                    extremeVal = val;
                    extremeIdx = i;
                }
                else if (val - extremeVal >= minSwing)
                {
                    sweeps.Add(new SweepSegment(sweepStart, extremeIdx));
                    sweepStart = extremeIdx;
                    dir = 1;
                    extremeVal = val;
                    extremeIdx = i;
                }
            }
        }

        if (dir != 0 && Math.Abs(extremeVal - proj[sweepStart]) >= minSwing * 0.75)
        {
            sweeps.Add(new SweepSegment(sweepStart, extremeIdx));
        }

        return sweeps;
    }

    private static bool DoesSweepHitStroke(
        List<InkPoint> scribblePts,
        SweepSegment sweep,
        InkStroke target,
        double hitRadius)
    {
        int step = Math.Max(1, (sweep.EndIdx - sweep.StartIdx) / 10);
        int prev = sweep.StartIdx;
        for (int i = sweep.StartIdx + step; i <= sweep.EndIdx; i += step)
        {
            var a = scribblePts[prev];
            var b = scribblePts[i];
            if (StrokeGeometry.HitTestStrokeSegment(target, a.X, a.Y, b.X, b.Y, hitRadius))
            {
                return true;
            }
            prev = i;
        }

        if (prev < sweep.EndIdx)
        {
            var a = scribblePts[prev];
            var b = scribblePts[sweep.EndIdx];
            if (StrokeGeometry.HitTestStrokeSegment(target, a.X, a.Y, b.X, b.Y, hitRadius))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSmallDotInsideScribble(InkStroke candidate, WorldRect scribbleBounds)
    {
        var b = candidate.Bounds;
        if (b.Width > 14.0 || b.Height > 14.0)
        {
            return false;
        }
        return scribbleBounds.Expand(3.0).Contains(b.CenterX, b.CenterY);
    }
}
