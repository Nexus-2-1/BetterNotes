using System.Collections.Concurrent;
using System.IO;
using System.Runtime.CompilerServices;
using BetterNotes.Core.Canvas;
using BetterNotes.Core.Models;
using SkiaSharp;

namespace BetterNotes.App.Rendering;

public sealed class CanvasRenderer
{
    private static readonly ConcurrentDictionary<string, SKImage?> ImageCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Delegate set by the host app to resolve embedded image bytes from the notebook repository.
    /// </summary>
    public static Func<string, byte[]?>? EmbeddedImageBytesResolver { get; set; }

    public static SKImage? ResolveCachedImage(string? assetId)
    {
        if (string.IsNullOrWhiteSpace(assetId)) return null;
        if (ImageCache.TryGetValue(assetId, out var existing)) return existing;

        var bytes = EmbeddedImageBytesResolver?.Invoke(assetId);
        if (bytes == null || bytes.Length == 0) return null;

        var img = SKImage.FromEncodedData(bytes);
        if (img != null)
        {
            if (ImageCache.Count > 128)
            {
                ImageCache.Clear();
            }
            ImageCache[assetId] = img;
        }
        return img;
    }

    public static (double Width, double Height) MeasureCanvasLinkSize(CanvasLink link)
    {
        string text = string.IsNullOrWhiteSpace(link.DisplayText)
            ? (link.Kind == CanvasLinkKind.WebUrl ? link.Url : "Page Link")
            : link.DisplayText;
        using var font = new SKFont(SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Normal) ?? SKTypeface.Default, 14f);
        float textW = font.MeasureText(text);
        return (Math.Clamp(textW + 44.0, 92.0, 520.0), 32.0);
    }
    private static readonly SKColor CanvasBgColor = SKColors.White;
    private static readonly SKColor PatternColor = new(0xCB, 0xD5, 0xE1);
    private static readonly SKColor PageShadowColor = new(0x0F, 0x17, 0x2A, 0x1A);
    private static readonly SKColor PageBorderColor = new(0xCB, 0xD5, 0xE1);
    private static readonly SKColor PageLabelColor = new(0x64, 0x74, 0x8B);
    private static readonly SKColor MissingPdfBgColor = new(0xFE, 0xF2, 0xF2);
    private static readonly SKColor MissingPdfTextColor = new(0xB9, 0x1C, 0x1C);
    private static readonly SKColor TextNoteSelectedBorder = new(0x3B, 0x82, 0xF6);

    private static readonly SKSamplingOptions HighQualitySampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);
    private static readonly SKSamplingOptions FastPanSampling = new(SKFilterMode.Linear, SKMipmapMode.None);

    public int LastRenderedPdfPages { get; private set; }
    public int LastRenderedStrokes { get; private set; }

    public readonly record struct InsertSpaceOverlay(
        double WorldY,
        bool IsDragging,
        double DeltaY,
        bool WillSplitPdf,
        bool SnappedBetweenPdfPages);

    public void Render(
        SKCanvas canvas,
        int pixelWidth,
        int pixelHeight,
        float dpiScale,
        PageDocument document,
        ViewportCamera camera,
        IPdfPageBitmapProvider pdfProvider,
        InkStroke? activeStroke,
        string? editingTextNoteId,
        IReadOnlySet<string> selectedStrokeIds,
        IReadOnlySet<string> selectedTextNoteIds,
        WorldRect? selectionBoundsWorld,
        WorldRect? marqueeWorld,
        IReadOnlyList<(double X, double Y)>? lassoPolygonWorld,
        (double ScreenX, double ScreenY, double RadiusPx)? eraserCursor,
        IReadOnlyList<WorldRect>? pdfTextSelectionRectsWorld = null,
        IReadOnlyList<WorldRect>? pdfSearchHighlightRectsWorld = null,
        IReadOnlyList<WorldRect>? activePdfSearchRectsWorld = null,
        bool deferNewPdfRasters = false,
        WorldRect? clipWorldOverride = null,
        bool isNavigating = false,
        InsertSpaceOverlay? insertSpaceOverlay = null,
        (SavedStamp Stamp, double WorldX, double WorldY)? stampGhost = null)
    {
        uint paperArgb = document.PagePaperColorArgb == 0 ? 0xFFFFFFFFu : document.PagePaperColorArgb;
        bool isA4Layout = document.PageLayout != PageLayoutMode.Infinite;
        if (isA4Layout)
        {
            byte pr = (byte)((paperArgb >> 16) & 0xFF);
            byte pg = (byte)((paperArgb >> 8) & 0xFF);
            byte pb = (byte)(paperArgb & 0xFF);
            bool isDarkPaper = (0.299 * pr + 0.587 * pg + 0.114 * pb) < 128.0;
            canvas.Clear(isDarkPaper ? new SKColor(0x0F, 0x14, 0x1E) : new SKColor(0xDD, 0xE3, 0xEC));
        }
        else
        {
            canvas.Clear(new SKColor(paperArgb));
        }
        if (pixelWidth <= 0 || pixelHeight <= 0)
        {
            return;
        }

        double logicalWidth = pixelWidth / dpiScale;
        double logicalHeight = pixelHeight / dpiScale;
        var visibleWorld = clipWorldOverride ?? camera.GetVisibleWorldRect(logicalWidth, logicalHeight);

        canvas.Save();
        // Map WPF DIPs -> physical pixels
        canvas.Scale(dpiScale, dpiScale);

        // 1. Background pattern (in Infinite mode covers the whole canvas; in A4 mode drawn strictly inside each A4 sheet)
        if (!isA4Layout)
        {
            DrawBackgroundPattern(canvas, document, camera, logicalWidth, logicalHeight);
        }

        // Apply world-to-screen camera transform
        canvas.Save();
        canvas.Translate((float)camera.PanX, (float)camera.PanY);
        canvas.Scale((float)camera.Zoom, (float)camera.Zoom);

        // 1b. A4 paper frames (placed strictly below any inserted PDFs, with background pattern clipped inside each frame)
        if (isA4Layout)
        {
            DrawA4Sheets(canvas, document, camera, visibleWorld, paperArgb, isNavigating);
        }

        int DrawWorldContentPass(WorldRect passVisible)
        {
            var (drawnStrokes, drawnPdfPages) = DrawDocumentLayeredContent(
                canvas,
                document,
                passVisible,
                activeStroke,
                editingTextNoteId,
                selectedStrokeIds,
                selectedTextNoteIds,
                camera.Zoom,
                isNavigating,
                camera,
                pdfProvider,
                dpiScale,
                deferNewPdfRasters);

            LastRenderedPdfPages = drawnPdfPages;

            DrawPdfTextOverlays(
                canvas,
                passVisible,
                camera.Zoom,
                pdfSearchHighlightRectsWorld,
                activePdfSearchRectsWorld,
                pdfTextSelectionRectsWorld);

            return drawnStrokes;
        }

        // Fast 120 FPS live preview while dragging Insert Space (zero document mutation, O(visible) cost!)
        if (insertSpaceOverlay is { IsDragging: true } liveSpace && Math.Abs(liveSpace.DeltaY) > 0.5)
        {
            double splitY = liveSpace.WorldY;
            double dy = liveSpace.DeltaY;
            float leftF = (float)visibleWorld.Left - 4f;
            float rightF = (float)visibleWorld.Right + 4f;

            // Pass 1: Content ABOVE splitY (shifts visually UP when dragging upward, stationary when dragging down)
            double topShift = dy < 0 ? dy : 0.0;
            canvas.Save();
            canvas.Translate(0f, (float)topShift);
            canvas.ClipRect(new SKRect(leftF, (float)(visibleWorld.Top - Math.Abs(dy) - 8.0), rightF, (float)splitY));
            var topVis = new WorldRect(visibleWorld.Left, visibleWorld.Top - Math.Abs(dy), visibleWorld.Right, Math.Min(visibleWorld.Bottom - topShift, splitY));
            int c1 = topVis.Bottom > topVis.Top ? DrawWorldContentPass(topVis) : 0;
            canvas.Restore();

            // Pass 2: Content BELOW splitY (shifts visually DOWN when dragging downward, stationary when dragging up)
            double botShift = dy > 0 ? dy : 0.0;
            canvas.Save();
            canvas.Translate(0f, (float)botShift);
            canvas.ClipRect(new SKRect(leftF, (float)splitY, rightF, (float)(visibleWorld.Bottom + Math.Abs(dy) + 8.0)));
            var botVis = new WorldRect(visibleWorld.Left, Math.Max(visibleWorld.Top - botShift, splitY), visibleWorld.Right, visibleWorld.Bottom - botShift);
            int c2 = botVis.Bottom > botVis.Top ? DrawWorldContentPass(botVis) : 0;
            canvas.Restore();

            LastRenderedStrokes = c1 + c2;
        }
        else
        {
            LastRenderedStrokes = DrawWorldContentPass(visibleWorld);
        }

        // 6. Active selection bounding box & marquee box
        if (selectionBoundsWorld is { IsEmpty: false } selBox)
        {
            DrawSelectionBounds(canvas, selBox, camera.Zoom);
        }

        if (marqueeWorld is { IsEmpty: false } mq)
        {
            DrawMarqueeRect(canvas, mq, camera.Zoom);
        }

        if (lassoPolygonWorld is { Count: >= 2 })
        {
            DrawLassoPolygon(canvas, lassoPolygonWorld, camera.Zoom);
        }

        if (insertSpaceOverlay is { } spaceOverlay)
        {
            DrawInsertSpaceOverlay(canvas, visibleWorld, camera.Zoom, spaceOverlay);
        }

        if (stampGhost is { } ghost)
        {
            DrawStampGhost(canvas, ghost.Stamp, ghost.WorldX, ghost.WorldY, camera.Zoom);
        }

        canvas.Restore(); // leave world transform

        // 7. Eraser cursor overlay in screen space
        if (eraserCursor is { } cursor)
        {
            using var eraserFill = new SKPaint
            {
                Color = new SKColor(0xEF, 0x44, 0x44, 0x22),
                IsAntialias = true,
                Style = SKPaintStyle.Fill
            };
            using var eraserRing = new SKPaint
            {
                Color = new SKColor(0xEF, 0x44, 0x44, 0xCC),
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.5f
            };
            canvas.DrawCircle((float)cursor.ScreenX, (float)cursor.ScreenY, (float)cursor.RadiusPx, eraserFill);
            canvas.DrawCircle((float)cursor.ScreenX, (float)cursor.ScreenY, (float)cursor.RadiusPx, eraserRing);
        }

        canvas.Restore();
    }

    internal static void DrawBackgroundPattern(
        SKCanvas canvas,
        PageDocument document,
        ViewportCamera camera,
        double viewportWidth,
        double viewportHeight)
    {
        if (document.Background == PaperBackground.Blank)
        {
            return;
        }

        double worldStep = Math.Clamp(document.BackgroundSpacing <= 0 ? 28.0 : document.BackgroundSpacing, 10.0, 120.0);
        // Only coarsen if zoomed extremely far out so lines never turn into a solid block
        while (worldStep * camera.Zoom < 6.0) worldStep *= 2.0;

        double screenStep = worldStep * camera.Zoom;
        double startX = ((camera.PanX % screenStep) + screenStep) % screenStep;
        double startY = ((camera.PanY % screenStep) + screenStep) % screenStep;

        uint lineArgb = document.BackgroundLineColorArgb == 0 ? 0xFF93C5FDu : document.BackgroundLineColorArgb;
        var lineColor = new SKColor(lineArgb);

        using var paint = new SKPaint
        {
            Color = lineColor,
            IsAntialias = true
        };

        if (document.Background == PaperBackground.Dots)
        {
            float diameter = Math.Clamp((float)(2.9 * Math.Sqrt(camera.Zoom)), 1.8f, 5.2f);
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = diameter;
            paint.StrokeCap = SKStrokeCap.Round;

            int cols = (int)Math.Ceiling((viewportWidth - startX) / screenStep) + 1;
            int rows = (int)Math.Ceiling((viewportHeight - startY) / screenStep) + 1;
            if (cols > 0 && rows > 0)
            {
                var pts = new List<SKPoint>(Math.Min(cols * rows, 8192));
                for (double y = startY; y < viewportHeight; y += screenStep)
                {
                    float fy = (float)y;
                    for (double x = startX; x < viewportWidth; x += screenStep)
                    {
                        pts.Add(new SKPoint((float)x, fy));
                    }
                }
                if (pts.Count > 0)
                {
                    canvas.DrawPoints(SKPointMode.Points, pts.ToArray(), paint);
                }
            }
        }
        else if (document.Background == PaperBackground.Grid)
        {
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = 1f;
            var linePts = new List<SKPoint>(128);
            float vw = (float)viewportWidth;
            float vh = (float)viewportHeight;
            for (double x = startX; x < viewportWidth; x += screenStep)
            {
                float fx = (float)x;
                linePts.Add(new SKPoint(fx, 0));
                linePts.Add(new SKPoint(fx, vh));
            }
            for (double y = startY; y < viewportHeight; y += screenStep)
            {
                float fy = (float)y;
                linePts.Add(new SKPoint(0, fy));
                linePts.Add(new SKPoint(vw, fy));
            }
            if (linePts.Count > 0)
            {
                canvas.DrawPoints(SKPointMode.Lines, linePts.ToArray(), paint);
            }
        }
        else if (document.Background == PaperBackground.Ruled)
        {
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = 1f;
            var linePts = new List<SKPoint>(128);
            float vw = (float)viewportWidth;
            for (double y = startY; y < viewportHeight; y += screenStep)
            {
                float fy = (float)y;
                linePts.Add(new SKPoint(0, fy));
                linePts.Add(new SKPoint(vw, fy));
            }
            if (linePts.Count > 0)
            {
                canvas.DrawPoints(SKPointMode.Lines, linePts.ToArray(), paint);
            }

            // Classic OneNote subtle vertical red margin line at worldX = 72
            double marginScreenX = (72.0 * camera.Zoom) + camera.PanX;
            if (marginScreenX >= 0 && marginScreenX <= viewportWidth)
            {
                using var marginPaint = new SKPaint
                {
                    Color = new SKColor(0xF8, 0x71, 0x71, 0xB5),
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1.25f,
                    IsAntialias = true
                };
                canvas.DrawLine((float)marginScreenX, 0, (float)marginScreenX, (float)viewportHeight, marginPaint);
            }
        }
    }

    private static int ChooseDpiBucket(double zoom, float dpiScale)
    {
        double effectiveDpi = 96.0 * zoom * dpiScale;
        if (effectiveDpi <= 96) return 96;
        if (effectiveDpi <= 144) return 144;
        if (effectiveDpi <= 192) return 192;
        return 256;
    }

    private static int DrawPdfPlacements(
        SKCanvas canvas,
        PageDocument document,
        ViewportCamera camera,
        WorldRect visibleWorld,
        IPdfPageBitmapProvider pdfProvider,
        float dpiScale,
        bool deferNewPdfRasters,
        bool isNavigating,
        Func<string?, bool>? layerFilter = null)
    {
        if (document.PdfPlacements.Count == 0)
        {
            return 0;
        }

        int dpiBucket = ChooseDpiBucket(camera.Zoom, dpiScale);
        int drawnPages = 0;

        // During active pan/glide, use SIMD bilinear sampling (zero CPU mipmap build cost!)
        // and switch back to trilinear mipmapped sampling the instant navigation settles.
        var imageSampling = isNavigating ? FastPanSampling : HighQualitySampling;

        using var shadowPaint = new SKPaint { Color = PageShadowColor, Style = SKPaintStyle.Fill, IsAntialias = !isNavigating };
        using var paperPaint = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill };
        using var borderPaint = new SKPaint
        {
            Color = PageBorderColor,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = (float)(1.0 / Math.Max(0.25, camera.Zoom)),
            IsAntialias = !isNavigating
        };
        using var labelPaint = new SKPaint { Color = PageLabelColor, IsAntialias = true };
        using var labelFont = new SKFont(SKTypeface.Default, (float)(12.0 / Math.Max(0.35, camera.Zoom)));
        using var placeholderBg = new SKPaint { Color = MissingPdfBgColor, Style = SKPaintStyle.Fill };
        using var placeholderText = new SKPaint { Color = MissingPdfTextColor, IsAntialias = true };

        // When settled, warm nearby offscreen pages ahead of the next scroll without drawing them.
        // During active pan/glide, avoid extra offscreen work altogether.
        double overscanWorld = isNavigating ? 0.0 : (350.0 / Math.Max(0.2, camera.Zoom));

        foreach (var pdf in document.PdfPlacements)
        {
            if (layerFilter != null && !layerFilter(pdf.LayerId)) continue;
            var (startIdx, endIdx) = pdf.GetVisiblePageRange(visibleWorld, overscanWorld);
            if (startIdx < 0 || endIdx < startIdx)
            {
                continue;
            }

            for (int pageIdx = startIdx; pageIdx <= endIdx; pageIdx++)
            {
                var metric = pdf.Pages[pageIdx];
                int sourcePdfPage = metric.PageIndex;
                var rectWorld = pdf.GetPageWorldRect(pageIdx);
                if (!rectWorld.Intersects(visibleWorld))
                {
                    // Offscreen overscan page: only warm the background cache when settled, never draw.
                    if (!isNavigating && !deferNewPdfRasters)
                    {
                        pdfProvider.RequestPageImage(pdf, sourcePdfPage, dpiBucket, out _, out _, allowEnqueue: true);
                    }
                    continue;
                }

                var skRect = new SKRect((float)rectWorld.Left, (float)rectWorld.Top, (float)rectWorld.Right, (float)rectWorld.Bottom);

                // Subtle drop shadow
                float shadowOffset = (float)(4.0 / Math.Max(0.5, Math.Min(camera.Zoom, 1.5)));
                var shadowRect = new SKRect(
                    skRect.Left + shadowOffset,
                    skRect.Top + shadowOffset,
                    skRect.Right + shadowOffset,
                    skRect.Bottom + shadowOffset);
                canvas.DrawRect(shadowRect, shadowPaint);

                // White page sheet
                canvas.DrawRect(skRect, paperPaint);

                var pageImage = pdfProvider.RequestPageImage(pdf, sourcePdfPage, dpiBucket, out _, out bool isSourceMissing, allowEnqueue: !deferNewPdfRasters);
                if (pageImage != null)
                {
                    bool isCropped = metric.CropTopFraction > 0.001 || metric.CropBottomFraction < 0.999;
                    if (isCropped)
                    {
                        float srcTop = (float)(pageImage.Height * Math.Clamp(metric.CropTopFraction, 0.0, 0.99));
                        float srcBot = (float)(pageImage.Height * Math.Clamp(metric.CropBottomFraction, 0.01, 1.0));
                        var srcRect = new SKRect(0, srcTop, pageImage.Width, Math.Max(srcTop + 1f, srcBot));
                        canvas.DrawImage(pageImage, srcRect, skRect, imageSampling);
                    }
                    else
                    {
                        canvas.DrawImage(pageImage, skRect, imageSampling);
                    }
                }
                else if (isSourceMissing)
                {
                    canvas.DrawRect(skRect, placeholderBg);
                    canvas.DrawText($"PDF not found: {pdf.DisplayName}", skRect.Left + 24, skRect.Top + 40, SKTextAlign.Left, labelFont, placeholderText);
                }
                else
                {
                    // Subtle loading indicator text while background thread extracts/rasterizes
                    string loading = $"Rendering page {sourcePdfPage + 1}...";
                    canvas.DrawText(loading, skRect.Left + 24, skRect.Top + 36, SKTextAlign.Left, labelFont, labelPaint);
                }

                // Crisp border
                canvas.DrawRect(skRect, borderPaint);

                // Subtle page number above top-right corner
                if (camera.Zoom >= 0.25)
                {
                    bool isSplit = metric.CropTopFraction > 0.001 || metric.CropBottomFraction < 0.999;
                    string pageWord = BetterNotes.App.Services.AppLocalization.L("Page");
                    string splitSuffix = BetterNotes.App.Services.AppLocalization.L("(split)");
                    string pageLabel = isSplit
                        ? $"{pdf.DisplayName}  •  {pageWord} {sourcePdfPage + 1} {splitSuffix}"
                        : $"{pdf.DisplayName}  •  {pageWord} {sourcePdfPage + 1} / {pdf.Pages.Count}";
                    canvas.DrawText(
                        pageLabel,
                        skRect.Left,
                        skRect.Top - (float)(6.0 / Math.Max(0.4, camera.Zoom)),
                        SKTextAlign.Left,
                        labelFont,
                        labelPaint);
                }

                drawnPages++;
            }
        }

        return drawnPages;
    }

    private static void DrawStampGhost(
        SKCanvas canvas,
        SavedStamp stamp,
        double centerWorldX,
        double centerWorldY,
        double zoom)
    {
        double ox = centerWorldX - (stamp.Width * 0.5);
        double oy = centerWorldY - (stamp.Height * 0.5);

        canvas.Save();
        canvas.Translate((float)ox, (float)oy);

        float invZoom = (float)(1.0 / Math.Max(0.25, zoom));
        using var framePaint = new SKPaint
        {
            Color = new SKColor(0x7C, 0x3A, 0xED, 0xB0),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.5f * invZoom,
            PathEffect = SKPathEffect.CreateDash([6f * invZoom, 4f * invZoom], 0),
            IsAntialias = true
        };
        canvas.DrawRect(new SKRect(-4f, -4f, (float)stamp.Width + 4f, (float)stamp.Height + 4f), framePaint);

        using var layerPaint = new SKPaint { Color = new SKColor(255, 255, 255, 190) };
        canvas.SaveLayer(layerPaint);
        foreach (var s in stamp.Strokes)
        {
            DrawStroke(canvas, s);
        }
        canvas.Restore();
        canvas.Restore();
    }

    private static void DrawA4Sheets(
        SKCanvas canvas,
        PageDocument document,
        ViewportCamera camera,
        WorldRect visibleWorld,
        uint paperArgb,
        bool isNavigating)
    {
        var sheets = document.GetA4SheetRects(visibleWorld.Bottom);
        using var shadowPaint = new SKPaint { Color = PageShadowColor, Style = SKPaintStyle.Fill, IsAntialias = !isNavigating };
        using var paperPaint = new SKPaint { Color = new SKColor(paperArgb), Style = SKPaintStyle.Fill };
        using var borderPaint = new SKPaint
        {
            Color = PageBorderColor,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = (float)(1.0 / Math.Max(0.25, camera.Zoom)),
            IsAntialias = !isNavigating
        };
        using var labelPaint = new SKPaint { Color = PageLabelColor, IsAntialias = true };
        using var labelFont = new SKFont(SKTypeface.Default, (float)(11.5 / Math.Max(0.35, camera.Zoom)));

        float shadowOffset = (float)(5.0 / Math.Max(0.5, Math.Min(camera.Zoom, 1.5)));
        string orientLabel = document.PageLayout == PageLayoutMode.A4Landscape ? "A4 Landscape" : "A4";

        for (int i = 0; i < sheets.Count; i++)
        {
            var r = sheets[i];
            if (!r.Intersects(visibleWorld)) continue;

            var skRect = new SKRect((float)r.Left, (float)r.Top, (float)r.Right, (float)r.Bottom);
            var shadowRect = new SKRect(skRect.Left + shadowOffset, skRect.Top + shadowOffset, skRect.Right + shadowOffset, skRect.Bottom + shadowOffset);
            canvas.DrawRect(shadowRect, shadowPaint);
            canvas.DrawRect(skRect, paperPaint);

            // Clip and draw background pattern strictly inside the A4 sheet
            if (document.Background != PaperBackground.Blank)
            {
                canvas.Save();
                canvas.ClipRect(skRect);
                DrawBackgroundPatternInWorldRect(canvas, document, r, camera.Zoom);
                canvas.Restore();
            }

            canvas.DrawRect(skRect, borderPaint);

            if (camera.Zoom >= 0.22)
            {
                canvas.DrawText(
                    $"{orientLabel}  •  Page {i + 1}",
                    skRect.Left,
                    skRect.Top - (float)(6.0 / Math.Max(0.4, camera.Zoom)),
                    SKTextAlign.Left,
                    labelFont,
                    labelPaint);
            }
        }
    }

    internal static void DrawBackgroundPatternInWorldRect(
        SKCanvas canvas,
        PageDocument document,
        WorldRect rect,
        double zoom)
    {
        if (document.Background == PaperBackground.Blank) return;

        double step = Math.Clamp(document.BackgroundSpacing <= 0 ? 28.0 : document.BackgroundSpacing, 10.0, 120.0);
        while (step * zoom < 6.0) step *= 2.0;

        uint lineArgb = document.BackgroundLineColorArgb == 0 ? 0xFF93C5FDu : document.BackgroundLineColorArgb;
        using var paint = new SKPaint
        {
            Color = new SKColor(lineArgb),
            IsAntialias = true
        };

        if (document.Background == PaperBackground.Dots)
        {
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = (float)(2.4 / Math.Max(0.45, Math.Sqrt(zoom)));
            paint.StrokeCap = SKStrokeCap.Round;
            var pts = new List<SKPoint>(1024);
            for (double y = rect.Top + step; y < rect.Bottom; y += step)
            {
                float fy = (float)y;
                for (double x = rect.Left + step; x < rect.Right; x += step)
                {
                    pts.Add(new SKPoint((float)x, fy));
                }
            }
            if (pts.Count > 0) canvas.DrawPoints(SKPointMode.Points, pts.ToArray(), paint);
        }
        else if (document.Background == PaperBackground.Grid)
        {
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = (float)(1.0 / Math.Max(0.4, zoom));
            var lines = new List<SKPoint>(256);
            for (double x = rect.Left + step; x < rect.Right; x += step)
            {
                float fx = (float)x;
                lines.Add(new SKPoint(fx, (float)rect.Top));
                lines.Add(new SKPoint(fx, (float)rect.Bottom));
            }
            for (double y = rect.Top + step; y < rect.Bottom; y += step)
            {
                float fy = (float)y;
                lines.Add(new SKPoint((float)rect.Left, fy));
                lines.Add(new SKPoint((float)rect.Right, fy));
            }
            if (lines.Count > 0) canvas.DrawPoints(SKPointMode.Lines, lines.ToArray(), paint);
        }
        else if (document.Background == PaperBackground.Ruled)
        {
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = (float)(1.0 / Math.Max(0.4, zoom));
            var lines = new List<SKPoint>(256);
            for (double y = rect.Top + step; y < rect.Bottom; y += step)
            {
                float fy = (float)y;
                lines.Add(new SKPoint((float)rect.Left, fy));
                lines.Add(new SKPoint((float)rect.Right, fy));
            }
            if (lines.Count > 0) canvas.DrawPoints(SKPointMode.Lines, lines.ToArray(), paint);

            double marginX = rect.Left + 56.0;
            if (marginX < rect.Right)
            {
                using var marginPaint = new SKPaint
                {
                    Color = new SKColor(0xF8, 0x71, 0x71, 0xB5),
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = (float)(1.25 / Math.Max(0.4, zoom)),
                    IsAntialias = true
                };
                canvas.DrawLine((float)marginX, (float)rect.Top, (float)marginX, (float)rect.Bottom, marginPaint);
            }
        }
    }

    private static void DrawInsertSpaceOverlay(
        SKCanvas canvas,
        WorldRect visibleWorld,
        double zoom,
        InsertSpaceOverlay overlay)
    {
        float invZoom = (float)(1.0 / Math.Max(0.25, zoom));
        var accent = overlay.WillSplitPdf
            ? new SKColor(0xF5, 0x9E, 0x0B) // amber warning when Shift-splitting a PDF page
            : new SKColor(0x7C, 0x3A, 0xED); // signature purple

        if (overlay.IsDragging && Math.Abs(overlay.DeltaY) > 1.0)
        {
            float bandTop = (float)Math.Min(overlay.WorldY, overlay.WorldY + overlay.DeltaY);
            float bandBot = (float)Math.Max(overlay.WorldY, overlay.WorldY + overlay.DeltaY);
            using var bandPaint = new SKPaint
            {
                Color = accent.WithAlpha(0x28),
                Style = SKPaintStyle.Fill
            };
            canvas.DrawRect(new SKRect((float)visibleWorld.Left, bandTop, (float)visibleWorld.Right, bandBot), bandPaint);
        }

        using var linePaint = new SKPaint
        {
            Color = accent,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 2.0f * invZoom,
            PathEffect = SKPathEffect.CreateDash([8f * invZoom, 5f * invZoom], 0),
            IsAntialias = true
        };
        float y = (float)overlay.WorldY;
        canvas.DrawLine((float)visibleWorld.Left, y, (float)visibleWorld.Right, y, linePaint);

        if (overlay.IsDragging && Math.Abs(overlay.DeltaY) > 1.0)
        {
            float y2 = (float)(overlay.WorldY + overlay.DeltaY);
            canvas.DrawLine((float)visibleWorld.Left, y2, (float)visibleWorld.Right, y2, linePaint);
        }

        // Badge label on the left (vector up/down arrow icon + pure localized text, zero tofu boxes!)
        string badge = overlay.IsDragging
            ? $"{(overlay.DeltaY >= 0 ? "+" : "")}{Math.Round(Math.Abs(overlay.DeltaY))} px" + (overlay.WillSplitPdf ? $" ({BetterNotes.App.Services.AppLocalization.L("Split PDF")})" : "")
            : overlay.WillSplitPdf
                ? BetterNotes.App.Services.AppLocalization.L("Split PDF Page (Shift) — Drag to insert space (Esc to cancel)")
                : overlay.SnappedBetweenPdfPages
                    ? BetterNotes.App.Services.AppLocalization.L("Insert Space (Snapped between PDF pages — Hold Shift to split)")
                    : BetterNotes.App.Services.AppLocalization.L("Drag down or up to insert space (Esc to cancel)");

        using var font = new SKFont(SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold) ?? SKTypeface.Default, 12f * invZoom);
        float textW = font.MeasureText(badge);
        float iconAreaW = 18f * invZoom;
        float bx = (float)visibleWorld.Left + 18f * invZoom;
        float by = y - 28f * invZoom;
        var pill = new SKRect(bx, by, bx + iconAreaW + textW + 20f * invZoom, by + 22f * invZoom);
        using var pillBg = new SKPaint { Color = accent, Style = SKPaintStyle.Fill, IsAntialias = true };
        using var pillTxt = new SKPaint { Color = SKColors.White, IsAntialias = true };
        canvas.DrawRoundRect(pill, 5f * invZoom, 5f * invZoom, pillBg);

        // Crisp vector up/down arrow icon drawn directly with Skia lines (never renders as a missing-glyph box)
        using var iconStroke = new SKPaint
        {
            Color = SKColors.White,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.6f * invZoom,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true
        };
        float ix = pill.Left + 11f * invZoom;
        float iTop = pill.MidY - 5.5f * invZoom;
        float iBot = pill.MidY + 5.5f * invZoom;
        float arm = 3.2f * invZoom;
        canvas.DrawLine(ix, iTop, ix, iBot, iconStroke);
        canvas.DrawLine(ix - arm, iTop + arm, ix, iTop, iconStroke);
        canvas.DrawLine(ix + arm, iTop + arm, ix, iTop, iconStroke);
        canvas.DrawLine(ix - arm, iBot - arm, ix, iBot, iconStroke);
        canvas.DrawLine(ix + arm, iBot - arm, ix, iBot, iconStroke);

        canvas.DrawText(badge, pill.Left + iconAreaW + 8f * invZoom, pill.MidY + 4.5f * invZoom, SKTextAlign.Left, font, pillTxt);
    }

    private static void DrawPdfTextOverlays(
        SKCanvas canvas,
        WorldRect visibleWorld,
        double zoom,
        IReadOnlyList<WorldRect>? searchRects,
        IReadOnlyList<WorldRect>? activeSearchRects,
        IReadOnlyList<WorldRect>? textSelectionRects)
    {
        if (searchRects is { Count: > 0 })
        {
            using var searchFill = new SKPaint
            {
                Color = new SKColor(0xFA, 0xCC, 0x15, 0x7A),
                Style = SKPaintStyle.Fill,
                IsAntialias = true
            };
            for (int i = 0; i < searchRects.Count; i++)
            {
                var r = searchRects[i];
                if (!r.Intersects(visibleWorld)) continue;
                canvas.DrawRect(new SKRect((float)r.Left, (float)r.Top, (float)r.Right, (float)r.Bottom), searchFill);
            }
        }

        if (activeSearchRects is { Count: > 0 })
        {
            using var activeFill = new SKPaint
            {
                Color = new SKColor(0xF9, 0x73, 0x16, 0x8F),
                Style = SKPaintStyle.Fill,
                IsAntialias = true
            };
            using var activeBorder = new SKPaint
            {
                Color = new SKColor(0xEA, 0x58, 0x0C, 0xEE),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = (float)(1.6 / Math.Max(0.25, zoom)),
                IsAntialias = true
            };
            for (int i = 0; i < activeSearchRects.Count; i++)
            {
                var r = activeSearchRects[i];
                if (!r.Intersects(visibleWorld)) continue;
                var sk = new SKRect((float)r.Left, (float)r.Top, (float)r.Right, (float)r.Bottom);
                canvas.DrawRect(sk, activeFill);
                canvas.DrawRect(sk, activeBorder);
            }
        }

        if (textSelectionRects is { Count: > 0 })
        {
            using var selFill = new SKPaint
            {
                Color = new SKColor(0x3B, 0x82, 0xF6, 0x5C),
                Style = SKPaintStyle.Fill,
                IsAntialias = true
            };
            for (int i = 0; i < textSelectionRects.Count; i++)
            {
                var r = textSelectionRects[i];
                if (!r.Intersects(visibleWorld)) continue;
                canvas.DrawRect(new SKRect((float)r.Left, (float)r.Top, (float)r.Right, (float)r.Bottom), selFill);
            }
        }
    }

    private sealed class CachedStrokePath
    {
        public readonly object SyncRoot = new();
        public int PointCount;
        public double BaseWidth;
        public WorldRect Bounds;
        public InkToolKind Tool;
        public StrokeLineStyle LineStyle;
        public bool IsFilledRibbon;
        public float ConstantStrokeWidth;
        public SKPath? Path;
    }

    private static readonly ConditionalWeakTable<InkStroke, CachedStrokePath> StrokePathCache = new();

    /// <summary>
    /// Renders visible highlighter strokes grouped by identical ColorArgb so overlapping strokes
    /// of the same marker never stack or darken, while preserving crisp Multiply blending over
    /// PDF text and natural color mixing between different marker colors.
    /// </summary>
    internal static (int StrokesRendered, int PdfPagesRendered) DrawDocumentLayeredContent(
        SKCanvas canvas,
        PageDocument document,
        WorldRect visibleWorld,
        InkStroke? activeStroke,
        string? editingTextNoteId,
        IReadOnlySet<string> selectedStrokeIds,
        IReadOnlySet<string> selectedTextNoteIds,
        double zoom,
        bool isNavigating = false,
        ViewportCamera? camera = null,
        IPdfPageBitmapProvider? pdfProvider = null,
        float dpiScale = 1f,
        bool deferNewPdfRasters = false)
    {
        document.EnsureDefaultLayer();
        int totalStrokes = 0;
        int totalPdfPages = 0;
        var layers = document.Layers;
        var defaultNonPdfLayer = layers.FirstOrDefault(l => !l.IsPdfLayer) ?? layers[0];

        for (int li = 0; li < layers.Count; li++)
        {
            var layer = layers[li];
            if (!layer.IsVisible || layer.Opacity <= 0.001) continue;

            string targetId = layer.Id;
            bool isDefaultDrawingLayer = string.Equals(targetId, defaultNonPdfLayer.Id, StringComparison.Ordinal);
            bool MatchesLayer(string? itemLayerId)
            {
                if (string.IsNullOrWhiteSpace(itemLayerId)) return isDefaultDrawingLayer;
                if (string.Equals(itemLayerId, targetId, StringComparison.Ordinal)) return true;
                if (isDefaultDrawingLayer && !layers.Any(l => string.Equals(l.Id, itemLayerId, StringComparison.Ordinal))) return true;
                return false;
            }

            bool needsOpacityLayer = layer.Opacity < 0.999;
            if (needsOpacityLayer)
            {
                byte alpha = (byte)Math.Clamp((int)Math.Round(layer.Opacity * 255.0), 0, 255);
                using var layerPaint = new SKPaint { Color = new SKColor(255, 255, 255, alpha) };
                canvas.SaveLayer(layerPaint);
            }

            if (camera != null && pdfProvider != null && document.PdfPlacements.Count > 0)
            {
                totalPdfPages += DrawPdfPlacements(
                    canvas,
                    document,
                    camera,
                    visibleWorld,
                    pdfProvider,
                    dpiScale,
                    deferNewPdfRasters,
                    isNavigating,
                    MatchesLayer);
            }

            DrawImages(canvas, document, visibleWorld, isNavigating, MatchesLayer);

            var activeHigh = activeStroke is { Tool: InkToolKind.Highlighter } && MatchesLayer(activeStroke.LayerId)
                ? activeStroke
                : null;
            totalStrokes += DrawHighlighterStrokes(
                canvas,
                document.Strokes,
                visibleWorld,
                activeHigh,
                selectedStrokeIds,
                zoom,
                MatchesLayer,
                document);

            for (int i = 0; i < document.Strokes.Count; i++)
            {
                var s = document.Strokes[i];
                if (s.Tool != InkToolKind.Pen) continue;
                if (!MatchesLayer(s.LayerId)) continue;
                if (!s.Bounds.Intersects(visibleWorld)) continue;
                if (selectedStrokeIds.Contains(s.Id))
                {
                    DrawSelectedStrokeHalo(canvas, s, zoom);
                }
                DrawStroke(canvas, s);
                totalStrokes++;
            }

            if (activeStroke is { Tool: InkToolKind.Pen } && MatchesLayer(activeStroke.LayerId))
            {
                DrawStroke(canvas, activeStroke);
                totalStrokes++;
            }

            DrawTextNotes(canvas, document, visibleWorld, editingTextNoteId, selectedTextNoteIds, zoom, MatchesLayer);
            DrawEquations(canvas, document, visibleWorld, MatchesLayer);
            DrawLinks(canvas, document, visibleWorld, MatchesLayer);

            if (needsOpacityLayer)
            {
                canvas.Restore();
            }
        }

        return (totalStrokes, totalPdfPages);
    }

    private static bool IsDarkPaper(uint paperArgb)
    {
        uint effective = paperArgb == 0 ? 0xFFFFFFFFu : paperArgb;
        byte r = (byte)((effective >> 16) & 0xFF);
        byte g = (byte)((effective >> 8) & 0xFF);
        byte b = (byte)(effective & 0xFF);
        return (0.299 * r + 0.587 * g + 0.114 * b) < 128.0;
    }

    private static bool StrokeOverlapsPdfOrImage(InkStroke s, PageDocument? document)
    {
        if (document == null) return false;
        var b = s.Bounds;
        for (int i = 0; i < document.PdfPlacements.Count; i++)
        {
            if (document.PdfPlacements[i].GetTotalBounds().Intersects(b)) return true;
        }
        for (int i = 0; i < document.Images.Count; i++)
        {
            if (document.Images[i].Bounds.Intersects(b)) return true;
        }
        return false;
    }

    internal static int DrawHighlighterStrokes(
        SKCanvas canvas,
        IReadOnlyList<InkStroke> strokes,
        WorldRect visibleWorld,
        InkStroke? activeHighlighter = null,
        IReadOnlySet<string>? selectedStrokeIds = null,
        double zoom = 1.0,
        Func<string?, bool>? layerFilter = null,
        PageDocument? document = null)
    {
        bool darkPaper = document != null && IsDarkPaper(document.PagePaperColorArgb);
        List<(uint Argb, bool UseMultiply)>? groupOrder = null;
        Dictionary<(uint Argb, bool UseMultiply), List<InkStroke>>? groups = null;
        int totalRendered = 0;

        void AddVisible(InkStroke s)
        {
            if (selectedStrokeIds != null && selectedStrokeIds.Contains(s.Id))
            {
                DrawSelectedStrokeHalo(canvas, s, zoom);
            }

            // Use Multiply blending over light paper, PDFs, and images so dark text/formulas stay
            // crisp and jet-black on top of the highlighter (as if the marker is behind the content).
            // Fall back to SrcOver only on dark paper outside PDFs/images so markers remain visible.
            bool useMultiply = !darkPaper || StrokeOverlapsPdfOrImage(s, document);
            var key = (s.ColorArgb, useMultiply);

            groupOrder ??= [];
            groups ??= [];
            if (!groups.TryGetValue(key, out var list))
            {
                list = [];
                groups[key] = list;
                groupOrder.Add(key);
            }
            list.Add(s);
            totalRendered++;
        }

        for (int i = 0; i < strokes.Count; i++)
        {
            var s = strokes[i];
            if (s.Tool != InkToolKind.Highlighter) continue;
            if (layerFilter != null && !layerFilter(s.LayerId)) continue;
            if (!s.Bounds.Intersects(visibleWorld)) continue;
            AddVisible(s);
        }

        if (activeHighlighter is { Tool: InkToolKind.Highlighter, Points.Count: > 0 })
        {
            AddVisible(activeHighlighter);
        }

        if (groupOrder == null || groups == null)
        {
            return 0;
        }

        for (int c = 0; c < groupOrder.Count; c++)
        {
            var key = groupOrder[c];
            var group = groups[key];
            var blendMode = key.UseMultiply ? SKBlendMode.Multiply : SKBlendMode.SrcOver;

            // Fast zero-overhead path: single visible stroke of this color needs no offscreen layer
            if (group.Count == 1)
            {
                DrawStroke(canvas, group[0], blendMode: blendMode);
                continue;
            }

            // Draw closed-shape interior fills before the marker outline SaveLayer so fill opacity stays exact
            for (int i = 0; i < group.Count; i++)
            {
                DrawShapeFill(canvas, group[i], blendMode);
            }

            // Compute tight clipped bounds in world coordinates so SaveLayer only allocates the visible overlap area
            double minL = double.PositiveInfinity, minT = double.PositiveInfinity;
            double maxR = double.NegativeInfinity, maxB = double.NegativeInfinity;
            for (int i = 0; i < group.Count; i++)
            {
                var b = group[i].Bounds;
                if (b.Left < minL) minL = b.Left;
                if (b.Top < minT) minT = b.Top;
                if (b.Right > maxR) maxR = b.Right;
                if (b.Bottom > maxB) maxB = b.Bottom;
            }

            float cl = (float)Math.Max(minL, visibleWorld.Left);
            float ct = (float)Math.Max(minT, visibleWorld.Top);
            float cr = (float)Math.Min(maxR, visibleWorld.Right);
            float cb = (float)Math.Min(maxB, visibleWorld.Bottom);
            if (cr <= cl || cb <= ct) continue;

            byte alpha = (byte)((key.Argb >> 24) & 0xFF);
            var layerBounds = new SKRect(cl, ct, cr, cb);
            using var layerPaint = new SKPaint
            {
                Color = new SKColor(255, 255, 255, alpha),
                BlendMode = blendMode
            };

            canvas.SaveLayer(layerBounds, layerPaint);
            for (int i = 0; i < group.Count; i++)
            {
                DrawStroke(canvas, group[i], forceOpaqueSrcOver: true);
            }
            canvas.Restore();
        }

        return totalRendered;
    }

    internal static void DrawShapeFill(SKCanvas canvas, InkStroke stroke, SKBlendMode blendMode = SKBlendMode.SrcOver)
    {
        if (!stroke.IsClosedShape || (stroke.FillColorArgb >> 24) == 0 || stroke.Points.Count < 3)
        {
            return;
        }

        var pts = stroke.Points;
        using var fillPath = new SKPath();
        fillPath.MoveTo((float)pts[0].X, (float)pts[0].Y);
        for (int i = 1; i < pts.Count; i++)
        {
            fillPath.LineTo((float)pts[i].X, (float)pts[i].Y);
        }
        fillPath.Close();

        using var fillPaint = new SKPaint
        {
            Color = new SKColor(stroke.FillColorArgb),
            Style = SKPaintStyle.Fill,
            IsAntialias = true,
            BlendMode = blendMode
        };
        canvas.DrawPath(fillPath, fillPaint);
    }

    internal static void DrawStroke(SKCanvas canvas, InkStroke stroke, bool forceOpaqueSrcOver = false, SKBlendMode blendMode = SKBlendMode.SrcOver)
    {
        var pts = stroke.Points;
        if (pts.Count == 0)
        {
            return;
        }

        // For closed shapes with a fill color, paint the fill first underneath the pen/marker outline
        if (!forceOpaqueSrcOver && stroke.IsClosedShape && (stroke.FillColorArgb >> 24) > 0)
        {
            DrawShapeFill(canvas, stroke, blendMode);
        }

        var color = new SKColor(stroke.ColorArgb);
        using var paint = new SKPaint
        {
            Color = forceOpaqueSrcOver ? color.WithAlpha(255) : color,
            IsAntialias = true,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            BlendMode = forceOpaqueSrcOver ? SKBlendMode.SrcOver : blendMode
        };

        if (pts.Count == 1)
        {
            paint.Style = SKPaintStyle.Fill;
            float r = (float)(StrokeGeometry.ComputePressureWidth(stroke.BaseWidth, pts[0].Pressure, stroke.Tool) * 0.5);
            canvas.DrawCircle((float)pts[0].X, (float)pts[0].Y, Math.Max(0.5f, r), paint);
            return;
        }

        var cached = StrokePathCache.GetOrCreateValue(stroke);
        var bounds = stroke.Bounds;

        lock (cached.SyncRoot)
        {
            if (cached.Path == null ||
                cached.PointCount != pts.Count ||
                Math.Abs(cached.BaseWidth - stroke.BaseWidth) > 1e-6 ||
                cached.Tool != stroke.Tool ||
                cached.LineStyle != stroke.LineStyle ||
                cached.Bounds != bounds)
            {
                cached.Path?.Dispose();
                cached.Path = BuildCachedStrokePath(stroke, out bool isFilledRibbon, out float constWidth);
                cached.PointCount = pts.Count;
                cached.BaseWidth = stroke.BaseWidth;
                cached.Tool = stroke.Tool;
                cached.LineStyle = stroke.LineStyle;
                cached.Bounds = bounds;
                cached.IsFilledRibbon = isFilledRibbon;
                cached.ConstantStrokeWidth = constWidth;
            }

            if (cached.IsFilledRibbon)
            {
                paint.Style = SKPaintStyle.Fill;
                canvas.DrawPath(cached.Path, paint);
            }
            else
            {
                paint.Style = SKPaintStyle.Stroke;
                paint.StrokeWidth = cached.ConstantStrokeWidth;

                var dashSpec = StrokeGeometry.GetDashPatternMultipliers(stroke.LineStyle);
                if (dashSpec is { } ds)
                {
                    float w = MathF.Max(1.0f, cached.ConstantStrokeWidth);
                    using var dashEffect = SKPathEffect.CreateDash(
                        [MathF.Max(0.01f, (float)(ds.DashMultiplier * w)), MathF.Max(0.5f, (float)(ds.GapMultiplier * w))],
                        0f);
                    paint.PathEffect = dashEffect;
                    canvas.DrawPath(cached.Path, paint);
                    paint.PathEffect = null;
                }
                else
                {
                    canvas.DrawPath(cached.Path, paint);
                }
            }
        }
    }

    private static SKPath BuildCachedStrokePath(InkStroke stroke, out bool isFilledRibbon, out float constantWidth)
    {
        var pts = stroke.Points;

        // Geometric shapes: crisp straight vertices (closed loops cleanly joined) + any arrow/graph SubPaths
        if (stroke.IsShape)
        {
            isFilledRibbon = false;
            constantWidth = (float)StrokeGeometry.ComputePressureWidth(stroke.BaseWidth, 0.5f, stroke.Tool);
            var shapePath = new SKPath();
            shapePath.MoveTo((float)pts[0].X, (float)pts[0].Y);
            for (int i = 1; i < pts.Count; i++)
            {
                shapePath.LineTo((float)pts[i].X, (float)pts[i].Y);
            }
            if (stroke.IsClosedShape)
            {
                shapePath.Close();
            }

            if (stroke.SubPaths != null)
            {
                for (int s = 0; s < stroke.SubPaths.Count; s++)
                {
                    var sp = stroke.SubPaths[s];
                    if (sp.Count < 2) continue;
                    shapePath.MoveTo((float)sp[0].X, (float)sp[0].Y);
                    for (int i = 1; i < sp.Count; i++)
                    {
                        shapePath.LineTo((float)sp[i].X, (float)sp[i].Y);
                    }
                }
            }
            return shapePath;
        }

        // Dotted/dashed lines always use a smooth stroked centerline so SKPathEffect.CreateDash
        // spaces every dot/dash evenly along arc length for both Pens and Markers!
        if (stroke.LineStyle != StrokeLineStyle.Solid)
        {
            isFilledRibbon = false;
            float avgPressure = 0.5f;
            if (stroke.Tool == InkToolKind.Pen && pts.Count > 0)
            {
                float sum = 0f;
                for (int i = 0; i < pts.Count; i++) sum += pts[i].Pressure;
                avgPressure = sum / pts.Count;
            }
            constantWidth = (float)StrokeGeometry.ComputePressureWidth(stroke.BaseWidth, avgPressure, stroke.Tool);

            var dashPath = new SKPath();
            dashPath.MoveTo((float)pts[0].X, (float)pts[0].Y);
            for (int i = 1; i < pts.Count - 1; i++)
            {
                float midX = (float)((pts[i].X + pts[i + 1].X) * 0.5);
                float midY = (float)((pts[i].Y + pts[i + 1].Y) * 0.5);
                dashPath.QuadTo((float)pts[i].X, (float)pts[i].Y, midX, midY);
            }
            var dashLast = pts[^1];
            dashPath.LineTo((float)dashLast.X, (float)dashLast.Y);
            return dashPath;
        }

        bool hasPressureVariation = false;
        if (stroke.Tool == InkToolKind.Pen)
        {
            float firstP = pts[0].Pressure;
            for (int i = 1; i < pts.Count; i++)
            {
                if (MathF.Abs(pts[i].Pressure - firstP) > 0.04f)
                {
                    hasPressureVariation = true;
                    break;
                }
            }
        }

        if (!hasPressureVariation)
        {
            isFilledRibbon = false;
            constantWidth = (float)StrokeGeometry.ComputePressureWidth(stroke.BaseWidth, pts[0].Pressure, stroke.Tool);
            var path = new SKPath();
            path.MoveTo((float)pts[0].X, (float)pts[0].Y);
            for (int i = 1; i < pts.Count - 1; i++)
            {
                float midX = (float)((pts[i].X + pts[i + 1].X) * 0.5);
                float midY = (float)((pts[i].Y + pts[i + 1].Y) * 0.5);
                path.QuadTo((float)pts[i].X, (float)pts[i].Y, midX, midY);
            }
            var last = pts[^1];
            path.LineTo((float)last.X, (float)last.Y);
            return path;
        }

        // Smooth variable-width tapered ribbon outline (renders in 1 single DrawPath call with zero joint dots!)
        isFilledRibbon = true;
        constantWidth = (float)stroke.BaseWidth;
        return BuildSmoothRibbonPath(stroke);
    }

    private static SKPath BuildSmoothRibbonPath(InkStroke stroke)
    {
        var pts = stroke.Points;
        int n = pts.Count;

        // 1. Sample smooth quadratic midpoint centerline with smoothly interpolated half-widths
        var samples = new List<(float X, float Y, float R)>(n * 2);

        void TryAddSample(float x, float y, float r)
        {
            if (samples.Count > 0)
            {
                var prev = samples[^1];
                float dx = x - prev.X;
                float dy = y - prev.Y;
                if ((dx * dx) + (dy * dy) < 0.04f)
                {
                    if (r > prev.R) samples[^1] = (prev.X, prev.Y, r);
                    return;
                }
            }
            samples.Add((x, y, r));
        }

        float RadiusAt(float pressure)
            => MathF.Max(0.4f, (float)(StrokeGeometry.ComputePressureWidth(stroke.BaseWidth, pressure, stroke.Tool) * 0.5));

        TryAddSample((float)pts[0].X, (float)pts[0].Y, RadiusAt(pts[0].Pressure));

        if (n == 2)
        {
            TryAddSample((float)pts[1].X, (float)pts[1].Y, RadiusAt(pts[1].Pressure));
        }
        else
        {
            float prevMidX = (float)pts[0].X;
            float prevMidY = (float)pts[0].Y;
            float prevMidR = RadiusAt(pts[0].Pressure);

            for (int i = 1; i < n - 1; i++)
            {
                float cx = (float)pts[i].X;
                float cy = (float)pts[i].Y;
                float cr = RadiusAt(pts[i].Pressure);

                float nextMidX = (float)((pts[i].X + pts[i + 1].X) * 0.5);
                float nextMidY = (float)((pts[i].Y + pts[i + 1].Y) * 0.5);
                float nextMidR = RadiusAt((pts[i].Pressure + pts[i + 1].Pressure) * 0.5f);

                // Evaluate quadratic Bézier midpoint (t = 0.5) for buttery smooth curvature
                float qx = 0.25f * prevMidX + 0.5f * cx + 0.25f * nextMidX;
                float qy = 0.25f * prevMidY + 0.5f * cy + 0.25f * nextMidY;
                float qr = 0.25f * prevMidR + 0.5f * cr + 0.25f * nextMidR;

                TryAddSample(qx, qy, qr);
                TryAddSample(nextMidX, nextMidY, nextMidR);

                prevMidX = nextMidX;
                prevMidY = nextMidY;
                prevMidR = nextMidR;
            }

            TryAddSample((float)pts[^1].X, (float)pts[^1].Y, RadiusAt(pts[^1].Pressure));
        }

        var path = new SKPath { FillType = SKPathFillType.Winding };
        int m = samples.Count;
        if (m == 0) return path;
        if (m == 1)
        {
            path.AddCircle(samples[0].X, samples[0].Y, samples[0].R);
            return path;
        }

        var leftPts = new SKPoint[m];
        var rightPts = new SKPoint[m];
        var tangents = new (float Tx, float Ty)[m];
        var sharpJoints = new List<(float X, float Y, float R)>();

        for (int i = 0; i < m; i++)
        {
            float tx, ty;
            if (i == 0)
            {
                tx = samples[1].X - samples[0].X;
                ty = samples[1].Y - samples[0].Y;
            }
            else if (i == m - 1)
            {
                tx = samples[m - 1].X - samples[m - 2].X;
                ty = samples[m - 1].Y - samples[m - 2].Y;
            }
            else
            {
                float d1x = samples[i].X - samples[i - 1].X;
                float d1y = samples[i].Y - samples[i - 1].Y;
                float l1 = MathF.Sqrt(d1x * d1x + d1y * d1y);
                if (l1 > 1e-4f) { d1x /= l1; d1y /= l1; }

                float d2x = samples[i + 1].X - samples[i].X;
                float d2y = samples[i + 1].Y - samples[i].Y;
                float l2 = MathF.Sqrt(d2x * d2x + d2y * d2y);
                if (l2 > 1e-4f) { d2x /= l2; d2y /= l2; }

                float dot = (d1x * d2x) + (d1y * d2y);
                if (dot < 0.35f)
                {
                    sharpJoints.Add((samples[i].X, samples[i].Y, samples[i].R));
                }

                tx = d1x + d2x;
                ty = d1y + d2y;
                if ((tx * tx) + (ty * ty) < 1e-4f)
                {
                    tx = d2x;
                    ty = d2y;
                }
            }

            float len = MathF.Sqrt(tx * tx + ty * ty);
            if (len < 1e-5f) { tx = 1f; ty = 0f; }
            else { tx /= len; ty /= len; }

            tangents[i] = (tx, ty);
            // In screen Y-down coords: (-ty, tx) points clockwise (+90°); (ty, -tx) points counter-clockwise (-90°)
            float nx = -ty;
            float ny = tx;
            float r = samples[i].R;
            rightPts[i] = new SKPoint(samples[i].X - nx * r, samples[i].Y - ny * r);
            leftPts[i] = new SKPoint(samples[i].X + nx * r, samples[i].Y + ny * r);
        }

        // Single continuous CLOCKWISE closed contour: rightPts -> rounded end cap -> leftPts -> rounded start cap
        path.MoveTo(rightPts[0]);
        for (int i = 1; i < m; i++)
        {
            path.LineTo(rightPts[i]);
        }

        // Semicircular clockwise end cap around samples[m - 1]
        {
            var (ex, ey, er) = samples[m - 1];
            var (tx, ty) = tangents[m - 1];
            float startAngle = MathF.Atan2(-tx, ty); // angle of (-nx, -ny) = (ty, -tx)
            const int capSteps = 6;
            for (int s = 1; s < capSteps; s++)
            {
                float a = startAngle + (MathF.PI * s / capSteps);
                path.LineTo(ex + MathF.Cos(a) * er, ey + MathF.Sin(a) * er);
            }
        }

        for (int i = m - 1; i >= 0; i--)
        {
            path.LineTo(leftPts[i]);
        }

        // Semicircular clockwise start cap around samples[0]
        {
            var (sx, sy, sr) = samples[0];
            var (tx, ty) = tangents[0];
            float startAngle = MathF.Atan2(tx, -ty); // angle of (+nx, +ny) = (-ty, tx)
            const int capSteps = 6;
            for (int s = 1; s < capSteps; s++)
            {
                float a = startAngle + (MathF.PI * s / capSteps);
                path.LineTo(sx + MathF.Cos(a) * sr, sy + MathF.Sin(a) * sr);
            }
        }
        path.Close();

        // Matching CLOCKWISE circles on sharp interior bends so acute angles stay crisp and full
        for (int j = 0; j < sharpJoints.Count; j++)
        {
            var (jx, jy, jr) = sharpJoints[j];
            path.AddCircle(jx, jy, jr, SKPathDirection.Clockwise);
        }

        return path;
    }

    private static void DrawSelectedStrokeHalo(SKCanvas canvas, InkStroke stroke, double zoom)
    {
        var pts = stroke.Points;
        if (pts.Count == 0) return;

        float haloPad = (float)(7.5 / Math.Clamp(zoom, 0.5, 2.5));
        using var haloPaint = new SKPaint
        {
            Color = new SKColor(0x9C, 0xA3, 0xAF, 0x7A),
            IsAntialias = true,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            BlendMode = SKBlendMode.SrcOver
        };

        if (pts.Count == 1)
        {
            haloPaint.Style = SKPaintStyle.Fill;
            float r = (float)((StrokeGeometry.ComputePressureWidth(stroke.BaseWidth, pts[0].Pressure, stroke.Tool) + haloPad) * 0.5);
            canvas.DrawCircle((float)pts[0].X, (float)pts[0].Y, Math.Max(2f, r), haloPaint);
            return;
        }

        haloPaint.Style = SKPaintStyle.Stroke;
        haloPaint.StrokeWidth = (float)stroke.BaseWidth + haloPad;

        using var path = new SKPath();
        path.MoveTo((float)pts[0].X, (float)pts[0].Y);
        if (stroke.IsShape)
        {
            for (int i = 1; i < pts.Count; i++)
            {
                path.LineTo((float)pts[i].X, (float)pts[i].Y);
            }
            if (stroke.IsClosedShape)
            {
                path.Close();
            }
            if (stroke.SubPaths != null)
            {
                for (int s = 0; s < stroke.SubPaths.Count; s++)
                {
                    var sp = stroke.SubPaths[s];
                    if (sp.Count < 2) continue;
                    path.MoveTo((float)sp[0].X, (float)sp[0].Y);
                    for (int i = 1; i < sp.Count; i++)
                    {
                        path.LineTo((float)sp[i].X, (float)sp[i].Y);
                    }
                }
            }
        }
        else
        {
            for (int i = 1; i < pts.Count - 1; i++)
            {
                float midX = (float)((pts[i].X + pts[i + 1].X) * 0.5);
                float midY = (float)((pts[i].Y + pts[i + 1].Y) * 0.5);
                path.QuadTo((float)pts[i].X, (float)pts[i].Y, midX, midY);
            }
            var last = pts[^1];
            path.LineTo((float)last.X, (float)last.Y);
        }
        canvas.DrawPath(path, haloPaint);
    }

    private static void DrawSelectionBounds(SKCanvas canvas, WorldRect bounds, double zoom)
    {
        float invZoom = (float)(1.0 / Math.Max(0.15, zoom));
        var rect = new SKRect((float)bounds.Left, (float)bounds.Top, (float)bounds.Right, (float)bounds.Bottom);
        var grayColor = new SKColor(0x78, 0x78, 0x78);

        using var dashEffect = SKPathEffect.CreateDash([4.5f * invZoom, 3.5f * invZoom], 0);
        using var borderPaint = new SKPaint
        {
            Color = grayColor,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.15f * invZoom,
            PathEffect = dashEffect,
            IsAntialias = true
        };
        using var handleFill = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill };
        using var handleStroke = new SKPaint
        {
            Color = grayColor,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.1f * invZoom,
            IsAntialias = true
        };

        // Crisp transparent dashed bounding box (no blue background fill)
        canvas.DrawRect(rect, borderPaint);

        // 8 OneNote-style crisp white square handles (4 corners + 4 edge midpoints)
        float half = 2.75f * invZoom;
        float midX = (rect.Left + rect.Right) * 0.5f;
        float midY = (rect.Top + rect.Bottom) * 0.5f;

        ReadOnlySpan<(float X, float Y)> handles =
        [
            (rect.Left, rect.Top),
            (midX, rect.Top),
            (rect.Right, rect.Top),
            (rect.Left, midY),
            (rect.Right, midY),
            (rect.Left, rect.Bottom),
            (midX, rect.Bottom),
            (rect.Right, rect.Bottom)
        ];

        foreach (var (hx, hy) in handles)
        {
            var hRect = new SKRect(hx - half, hy - half, hx + half, hy + half);
            canvas.DrawRect(hRect, handleFill);
            canvas.DrawRect(hRect, handleStroke);
        }

        // OneNote-style circular rotation handle above top-center handle
        float rotStemLen = 22f * invZoom;
        float rotCy = rect.Top - rotStemLen;
        float rotR = 6.5f * invZoom;
        canvas.DrawLine(midX, rect.Top - half, midX, rotCy + rotR, borderPaint);
        canvas.DrawCircle(midX, rotCy, rotR, handleFill);
        canvas.DrawCircle(midX, rotCy, rotR, handleStroke);

        // Crisp curved rotation arrow icon inside circle
        using var arcPath = new SKPath();
        float ar = 3.2f * invZoom;
        arcPath.AddArc(new SKRect(midX - ar, rotCy - ar, midX + ar, rotCy + ar), -55f, 250f);
        canvas.DrawPath(arcPath, handleStroke);
    }

    private static void DrawMarqueeRect(SKCanvas canvas, WorldRect marquee, double zoom)
    {
        float invZoom = (float)(1.0 / Math.Max(0.15, zoom));
        var rect = new SKRect((float)marquee.Left, (float)marquee.Top, (float)marquee.Right, (float)marquee.Bottom);

        using var fillPaint = new SKPaint
        {
            Color = new SKColor(0x3B, 0x82, 0xF6, 0x26),
            Style = SKPaintStyle.Fill
        };
        using var borderPaint = new SKPaint
        {
            Color = TextNoteSelectedBorder,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.25f * invZoom,
            IsAntialias = true
        };

        canvas.DrawRect(rect, fillPaint);
        canvas.DrawRect(rect, borderPaint);
    }

    private static void DrawLassoPolygon(SKCanvas canvas, IReadOnlyList<(double X, double Y)> points, double zoom)
    {
        float invZoom = (float)(1.0 / Math.Max(0.15, zoom));
        using var path = new SKPath();
        path.MoveTo((float)points[0].X, (float)points[0].Y);
        for (int i = 1; i < points.Count; i++)
        {
            path.LineTo((float)points[i].X, (float)points[i].Y);
        }
        path.Close();

        using var fillPaint = new SKPaint
        {
            Color = new SKColor(0x3B, 0x82, 0xF6, 0x22),
            Style = SKPaintStyle.Fill,
            IsAntialias = true
        };
        using var dashEffect = SKPathEffect.CreateDash([6f * invZoom, 4f * invZoom], 0);
        using var strokePaint = new SKPaint
        {
            Color = TextNoteSelectedBorder,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.6f * invZoom,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            PathEffect = dashEffect,
            IsAntialias = true
        };
        using var startDotPaint = new SKPaint
        {
            Color = TextNoteSelectedBorder,
            Style = SKPaintStyle.Fill,
            IsAntialias = true
        };

        canvas.DrawPath(path, fillPaint);
        canvas.DrawPath(path, strokePaint);
        canvas.DrawCircle((float)points[0].X, (float)points[0].Y, 3.5f * invZoom, startDotPaint);
    }

    internal static void DrawTextNotes(
        SKCanvas canvas,
        PageDocument document,
        WorldRect visibleWorld,
        string? editingTextNoteId,
        IReadOnlySet<string> selectedTextNoteIds,
        double zoom,
        Func<string?, bool>? layerFilter = null)
    {
        if (document.TextNotes.Count == 0)
        {
            return;
        }

        foreach (var note in document.TextNotes)
        {
            if (note.Id == editingTextNoteId)
            {
                continue;
            }
            if (layerFilter != null && !layerFilter(note.LayerId))
            {
                continue;
            }

            if (!note.Bounds.Intersects(visibleWorld))
            {
                continue;
            }

            // Transparent text box: render formatted text directly onto the canvas / PDF
            RichTextRenderer.DrawTextNote(canvas, note);
        }
    }

    internal static void DrawImages(
        SKCanvas canvas,
        PageDocument document,
        WorldRect visibleWorld,
        bool isNavigating = false,
        Func<string?, bool>? layerFilter = null)
    {
        if (document.Images.Count == 0) return;
        var sampling = isNavigating ? FastPanSampling : HighQualitySampling;

        for (int i = 0; i < document.Images.Count; i++)
        {
            var img = document.Images[i];
            if (layerFilter != null && !layerFilter(img.LayerId)) continue;
            if (!img.Bounds.Intersects(visibleWorld)) continue;

            var dest = new SKRect(
                (float)img.X,
                (float)img.Y,
                (float)(img.X + Math.Max(8.0, img.Width)),
                (float)(img.Y + Math.Max(8.0, img.Height)));

            var skImg = ResolveCachedImage(img.EmbeddedAssetId);
            bool rotated = Math.Abs(img.RotationDegrees) > 0.05;
            if (rotated)
            {
                canvas.Save();
                canvas.RotateDegrees((float)img.RotationDegrees, dest.MidX, dest.MidY);
            }
            if (skImg != null)
            {
                double cl = Math.Clamp(img.CropLeft, 0.0, 0.98);
                double ct = Math.Clamp(img.CropTop, 0.0, 0.98);
                double cr = Math.Clamp(img.CropRight, cl + 0.02, 1.0);
                double cb = Math.Clamp(img.CropBottom, ct + 0.02, 1.0);
                if (cl > 0.0005 || ct > 0.0005 || cr < 0.9995 || cb < 0.9995)
                {
                    var src = new SKRect(
                        (float)(cl * skImg.Width),
                        (float)(ct * skImg.Height),
                        (float)(cr * skImg.Width),
                        (float)(cb * skImg.Height));
                    canvas.DrawImage(skImg, src, dest, sampling);
                }
                else
                {
                    canvas.DrawImage(skImg, dest, sampling);
                }
            }
            else
            {
                using var bg = new SKPaint { Color = new SKColor(0xF1, 0xF5, 0xF9), Style = SKPaintStyle.Fill };
                using var bd = new SKPaint { Color = PageBorderColor, Style = SKPaintStyle.Stroke, StrokeWidth = 1f };
                canvas.DrawRect(dest, bg);
                canvas.DrawRect(dest, bd);
            }
            if (rotated) canvas.Restore();
        }
    }

    internal static void DrawEquations(SKCanvas canvas, PageDocument document, WorldRect visibleWorld, Func<string?, bool>? layerFilter = null)
    {
        if (document.Equations.Count == 0) return;
        for (int i = 0; i < document.Equations.Count; i++)
        {
            var eq = document.Equations[i];
            if (layerFilter != null && !layerFilter(eq.LayerId)) continue;
            if (!eq.Bounds.Intersects(visibleWorld)) continue;
            MathFormulaRenderer.DrawEquationNote(canvas, eq);
        }
    }

    internal static void DrawLinks(SKCanvas canvas, PageDocument document, WorldRect visibleWorld, Func<string?, bool>? layerFilter = null)
    {
        if (document.Links.Count == 0) return;
        using var font = new SKFont(SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Normal) ?? SKTypeface.Default, 13.5f);
        using var iconFont = new SKFont(SKTypeface.FromFamilyName("Segoe UI Emoji") ?? SKTypeface.Default, 13f);

        for (int i = 0; i < document.Links.Count; i++)
        {
            var lnk = document.Links[i];
            if (layerFilter != null && !layerFilter(lnk.LayerId)) continue;
            if (!lnk.Bounds.Intersects(visibleWorld)) continue;

            var rect = new SKRect(
                (float)lnk.X,
                (float)lnk.Y,
                (float)(lnk.X + Math.Max(64.0, lnk.Width)),
                (float)(lnk.Y + Math.Max(26.0, lnk.Height)));

            bool rotated = Math.Abs(lnk.RotationDegrees) > 0.05;
            if (rotated)
            {
                canvas.Save();
                canvas.RotateDegrees((float)lnk.RotationDegrees, rect.MidX, rect.MidY);
            }

            uint colArgb = lnk.ColorArgb == 0
                ? (lnk.Kind == CanvasLinkKind.WebUrl ? 0xFF2563EBu : 0xFF7C3AEDu)
                : lnk.ColorArgb;
            var accent = new SKColor(colArgb);

            using var bgPaint = new SKPaint
            {
                Color = accent.WithAlpha(0x18),
                Style = SKPaintStyle.Fill,
                IsAntialias = true
            };
            using var borderPaint = new SKPaint
            {
                Color = accent.WithAlpha(0x78),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.15f,
                IsAntialias = true
            };
            canvas.DrawRoundRect(rect, 6f, 6f, bgPaint);
            canvas.DrawRoundRect(rect, 6f, 6f, borderPaint);

            string icon = lnk.Kind == CanvasLinkKind.WebUrl ? "🌐" : "📄";
            string label = string.IsNullOrWhiteSpace(lnk.DisplayText)
                ? (lnk.Kind == CanvasLinkKind.WebUrl ? lnk.Url : "Page Link")
                : lnk.DisplayText;

            using var txtPaint = new SKPaint { Color = accent, IsAntialias = true };
            float baselineY = rect.MidY + 4.8f;
            canvas.DrawText(icon, rect.Left + 8f, baselineY, SKTextAlign.Left, iconFont, txtPaint);

            float textX = rect.Left + 30f;
            float maxTextW = MathF.Max(20f, rect.Width - 38f);
            string drawn = label;
            if (font.MeasureText(drawn) > maxTextW && drawn.Length > 4)
            {
                while (drawn.Length > 3 && font.MeasureText(drawn + "…") > maxTextW)
                {
                    drawn = drawn[..^1];
                }
                drawn += "…";
            }

            canvas.DrawText(drawn, textX, baselineY, SKTextAlign.Left, font, txtPaint);
            float measuredW = font.MeasureText(drawn);
            using var ulPaint = new SKPaint
            {
                Color = accent.WithAlpha(0xB0),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1f,
                IsAntialias = true
            };
            canvas.DrawLine(textX, baselineY + 2f, textX + measuredW, baselineY + 2f, ulPaint);
            if (rotated) canvas.Restore();
        }
    }
}
