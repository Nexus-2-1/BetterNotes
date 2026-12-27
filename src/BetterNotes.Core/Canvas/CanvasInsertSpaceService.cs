using BetterNotes.Core.Models;

namespace BetterNotes.Core.Canvas;

/// <summary>
/// Deterministic engine for the "Insert Space" tool:
/// - Shifts all strokes, text notes, images, equations, links, todo lists, stopwatches,
///   stopwatch results, media items, and PDF pages vertically by deltaY.
/// - By default, snaps cleanly between PDF pages so PDFs are never torn mid-page.
/// - When Shift is held (allowPdfSplit = true), splits a PDF page cleanly into two
///   non-destructive cropped PdfPageMetric slices with the gap inserted between them.
/// </summary>
public static class CanvasInsertSpaceService
{
    public readonly record struct InsertLineResolution(
        double EffectiveY,
        bool WillSplitPdf,
        bool SnappedBetweenPdfPages);

    public static InsertLineResolution ResolveInsertY(PageDocument doc, double rawWorldY, bool allowPdfSplit)
    {
        foreach (var pdf in doc.PdfPlacements)
        {
            if (pdf.IsCollapsed || pdf.Pages.Count == 0) continue;
            for (int i = 0; i < pdf.Pages.Count; i++)
            {
                var r = pdf.GetPageWorldRect(i);
                if (rawWorldY > r.Top + 4.0 && rawWorldY < r.Bottom - 4.0)
                {
                    if (allowPdfSplit)
                    {
                        return new InsertLineResolution(rawWorldY, WillSplitPdf: true, SnappedBetweenPdfPages: false);
                    }

                    double distTop = rawWorldY - r.Top;
                    double distBot = r.Bottom - rawWorldY;
                    double snappedY = distTop <= distBot ? r.Top - 2.0 : r.Bottom + 2.0;
                    return new InsertLineResolution(snappedY, WillSplitPdf: false, SnappedBetweenPdfPages: true);
                }
            }
        }

        return new InsertLineResolution(rawWorldY, WillSplitPdf: false, SnappedBetweenPdfPages: false);
    }

    public static bool ApplyInsertSpace(PageDocument doc, double rawWorldY, double deltaY, bool allowPdfSplit)
    {
        if (Math.Abs(deltaY) < 1.0) return false;

        var res = ResolveInsertY(doc, rawWorldY, allowPdfSplit);
        double lineY = res.EffectiveY;

        // 1. Strokes
        for (int i = 0; i < doc.Strokes.Count; i++)
        {
            var s = doc.Strokes[i];
            if (s.Points.Count == 0) continue;
            double refY = (s.Bounds.Top + s.Bounds.Bottom) * 0.5;
            if (refY >= lineY)
            {
                for (int p = 0; p < s.Points.Count; p++)
                {
                    var pt = s.Points[p];
                    s.Points[p] = new InkPoint(pt.X, pt.Y + deltaY, pt.Pressure);
                }
                if (s.SubPaths != null)
                {
                    for (int sp = 0; sp < s.SubPaths.Count; sp++)
                    {
                        var sub = s.SubPaths[sp];
                        for (int p = 0; p < sub.Count; p++)
                        {
                            var pt = sub[p];
                            sub[p] = new InkPoint(pt.X, pt.Y + deltaY, pt.Pressure);
                        }
                    }
                }
                s.RecalculateBounds();
            }
        }

        // 2. Text notes
        foreach (var n in doc.TextNotes)
        {
            if (n.Y + (n.Height * 0.5) >= lineY) n.Y += deltaY;
        }

        // 3. Images
        foreach (var img in doc.Images)
        {
            if (img.Y + (img.Height * 0.5) >= lineY) img.Y += deltaY;
        }

        // 4. Equations
        foreach (var eq in doc.Equations)
        {
            if (eq.Y + (eq.Height * 0.5) >= lineY) eq.Y += deltaY;
        }

        // 5. Links
        foreach (var lnk in doc.Links)
        {
            if (lnk.Y + (lnk.Height * 0.5) >= lineY) lnk.Y += deltaY;
        }

        // 6. Todo lists
        foreach (var todo in doc.TodoLists)
        {
            if (todo.Y >= lineY) todo.Y += deltaY;
        }

        // 7. Stopwatches & Stopwatch results
        foreach (var sw in doc.Stopwatches)
        {
            if (sw.Y >= lineY) sw.Y += deltaY;
        }
        foreach (var sr in doc.StopwatchResults)
        {
            if (sr.Y >= lineY) sr.Y += deltaY;
        }

        // 8. Media items (video / audio / YouTube)
        foreach (var media in doc.MediaItems)
        {
            if (media.Y >= lineY) media.Y += deltaY;
        }

        // 9. PDF placements (either shift whole PDF, shift pages below gap, or split page cleanly if Shift held)
        foreach (var pdf in doc.PdfPlacements)
        {
            if (pdf.IsCollapsed)
            {
                if (pdf.OriginY >= lineY)
                {
                    pdf.OriginY = Math.Max(0.0, pdf.OriginY + deltaY);
                }
                continue;
            }

            if (pdf.Pages.Count == 0) continue;

            var firstRect = pdf.GetPageWorldRect(0);
            if (lineY <= firstRect.Top + 2.0)
            {
                pdf.OriginY = Math.Max(0.0, pdf.OriginY + deltaY);
                continue;
            }

            for (int i = 0; i < pdf.Pages.Count; i++)
            {
                var r = pdf.GetPageWorldRect(i);
                var m = pdf.Pages[i];

                // Shift-split a PDF page cleanly into two cropped slices
                if (allowPdfSplit && deltaY > 2.0 && lineY > r.Top + 12.0 && lineY < r.Bottom - 12.0)
                {
                    double localFrac = (lineY - r.Top) / Math.Max(1.0, r.Height);
                    double origTopFrac = m.CropTopFraction;
                    double origBotFrac = m.CropBottomFraction;
                    double splitCropFrac = origTopFrac + (origBotFrac - origTopFrac) * localFrac;

                    double topHeightWorld = lineY - r.Top;
                    double botHeightWorld = r.Bottom - lineY;
                    double topHeightPt = m.HeightPt * localFrac;
                    double botHeightPt = m.HeightPt * (1.0 - localFrac);

                    m.HeightWorld = topHeightWorld;
                    m.HeightPt = topHeightPt;
                    m.CropBottomFraction = splitCropFrac;

                    var bottomSlice = new PdfPageMetric
                    {
                        PageIndex = m.PageIndex,
                        WidthPt = m.WidthPt,
                        HeightPt = botHeightPt,
                        WidthWorld = m.WidthWorld,
                        HeightWorld = botHeightWorld,
                        TopOffsetWorld = m.TopOffsetWorld + topHeightWorld + deltaY,
                        CropTopFraction = splitCropFrac,
                        CropBottomFraction = origBotFrac
                    };

                    pdf.Pages.Insert(i + 1, bottomSlice);
                    // Advance past the newly inserted bottom slice; subsequent pages shift below
                    i++;
                    for (int j = i + 1; j < pdf.Pages.Count; j++)
                    {
                        pdf.Pages[j].TopOffsetWorld = Math.Max(0.0, pdf.Pages[j].TopOffsetWorld + deltaY);
                    }
                    break;
                }

                if (r.Top >= lineY - 2.0)
                {
                    double newOffset = m.TopOffsetWorld + deltaY;
                    if (i > 0)
                    {
                        double minOffset = pdf.Pages[i - 1].TopOffsetWorld + pdf.Pages[i - 1].HeightWorld + 4.0;
                        newOffset = Math.Max(minOffset, newOffset);
                    }
                    else
                    {
                        newOffset = Math.Max(0.0, newOffset);
                    }
                    m.TopOffsetWorld = newOffset;
                }
            }
        }

        return true;
    }
}
