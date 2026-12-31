using System.Text.Json.Serialization;

namespace BetterNotes.Core.Models;

public enum InkToolKind
{
    Pen = 0,
    Highlighter = 1
}

public enum StrokeLineStyle
{
    Solid = 0,
    Dots = 1,
    TightDash = 2,
    MediumDash = 3,
    WideDash = 4
}

public enum DrawingToolKind
{
    Pen = 0,
    Highlighter = 1,
    Eraser = 2
}

public enum EraserMode
{
    Stroke = 0,
    Point = 1
}

public enum CanvasSelectionMode
{
    Rectangle = 0,
    Lasso = 1
}

public sealed class DrawingToolPreset
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DrawingToolKind Kind { get; set; } = DrawingToolKind.Pen;
    public uint ColorArgb { get; set; } = 0xFF1E293B;
    public double Thickness { get; set; } = 2.6;
    public EraserMode EraserMode { get; set; } = EraserMode.Stroke;
    public int SortOrder { get; set; }

    public byte Alpha => (byte)((ColorArgb >> 24) & 0xFF);
    public byte Red => (byte)((ColorArgb >> 16) & 0xFF);
    public byte Green => (byte)((ColorArgb >> 8) & 0xFF);
    public byte Blue => (byte)(ColorArgb & 0xFF);

    public static uint MakeArgb(byte a, byte r, byte g, byte b)
        => ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b;
}

public enum CanvasTool
{
    Pen = 0,
    Highlighter = 1,
    Eraser = 2,
    Text = 3,
    Pan = 4,
    Select = 5,
    SelectText = 6,
    Shape = 7,
    LaserPointer = 8,
    Snapshot = 9,
    InsertSpace = 10
}

public enum PageLayoutMode
{
    Infinite = 0,
    A4Portrait = 1,
    A4Landscape = 2
}

public enum MediaItemKind
{
    Video = 0,
    Audio = 1,
    YouTube = 2
}

public enum CanvasShapeKind
{
    None = 0,
    Line = 1,
    Arrow = 2,
    DoubleArrow = 3,
    ElbowLine = 4,
    ElbowArrow = 5,
    ElbowDoubleArrow = 6,
    Rectangle = 7,
    Ellipse = 8,
    Parallelogram = 9,
    Triangle = 10,
    Diamond = 11,
    Hexagon = 12,
    Graph1Quadrant = 13,
    Graph4Quadrant = 14,
    Graph3D = 15,
    Pentagon = 16,
    Star = 17,
    Polygon = 18,
    ClosedLoop = 19
}

public enum PaperBackground
{
    Dots = 0,
    Grid = 1,
    Ruled = 2,
    Blank = 3
}

public readonly record struct InkPoint(double X, double Y, float Pressure = 0.5f);

public readonly record struct WorldRect(double Left, double Top, double Right, double Bottom)
{
    public double Width => Math.Max(0, Right - Left);
    public double Height => Math.Max(0, Bottom - Top);
    public double CenterX => (Left + Right) * 0.5;
    public double CenterY => (Top + Bottom) * 0.5;
    public bool IsEmpty => Right <= Left || Bottom <= Top;

    public bool Intersects(WorldRect other)
    {
        return Left <= other.Right &&
               Right >= other.Left &&
               Top <= other.Bottom &&
               Bottom >= other.Top;
    }

    public bool Contains(double x, double y)
    {
        return x >= Left && x <= Right && y >= Top && y <= Bottom;
    }

    public WorldRect Expand(double padding)
    {
        return new WorldRect(Left - padding, Top - padding, Right + padding, Bottom + padding);
    }

    public static WorldRect FromXYWH(double x, double y, double width, double height)
    {
        return new WorldRect(x, y, x + width, y + height);
    }

    /// <summary>
    /// Computes the exact axis-aligned bounding box of a rectangle rotated around its center.
    /// </summary>
    public static WorldRect FromRotatedXYWH(double x, double y, double width, double height, double rotationDegrees)
    {
        if (Math.Abs(rotationDegrees % 360.0) < 0.01)
        {
            return new WorldRect(x, y, x + width, y + height);
        }

        double rad = rotationDegrees * (Math.PI / 180.0);
        double absCos = Math.Abs(Math.Cos(rad));
        double absSin = Math.Abs(Math.Sin(rad));
        double halfW = ((width * absCos) + (height * absSin)) * 0.5;
        double halfH = ((width * absSin) + (height * absCos)) * 0.5;
        double cx = x + (width * 0.5);
        double cy = y + (height * 0.5);
        return new WorldRect(cx - halfW, cy - halfH, cx + halfW, cy + halfH);
    }
}

public sealed class InkStroke
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public InkToolKind Tool { get; set; } = InkToolKind.Pen;
    public StrokeLineStyle LineStyle { get; set; } = StrokeLineStyle.Solid;
    public CanvasShapeKind ShapeKind { get; set; } = CanvasShapeKind.None;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GraphGroupId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GraphLabelsJson { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LayerId { get; set; }
    public uint ColorArgb { get; set; } = 0xFF1E293B;
    public uint FillColorArgb { get; set; } = 0x00000000;
    public double BaseWidth { get; set; } = 2.6;
    public List<InkPoint> Points { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<List<InkPoint>>? SubPaths { get; set; }

    [JsonIgnore]
    public bool IsShape => ShapeKind != CanvasShapeKind.None;

    [JsonIgnore]
    public bool IsClosedShape => ShapeKind is CanvasShapeKind.Rectangle
        or CanvasShapeKind.Ellipse
        or CanvasShapeKind.Parallelogram
        or CanvasShapeKind.Triangle
        or CanvasShapeKind.Diamond
        or CanvasShapeKind.Hexagon
        or CanvasShapeKind.Pentagon
        or CanvasShapeKind.Star
        or CanvasShapeKind.Polygon
        or CanvasShapeKind.ClosedLoop;

    private WorldRect _bounds;
    private bool _boundsDirty = true;

    [JsonIgnore]
    public WorldRect Bounds
    {
        get
        {
            if (_boundsDirty)
            {
                RecalculateBounds();
            }
            return _bounds;
        }
    }

    public void MarkBoundsDirty() => _boundsDirty = true;

    public void RecalculateBounds()
    {
        bool hasAny = false;
        double minX = double.PositiveInfinity;
        double minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity;
        double maxY = double.NegativeInfinity;

        for (int i = 0; i < Points.Count; i++)
        {
            var pt = Points[i];
            if (pt.X < minX) minX = pt.X;
            if (pt.Y < minY) minY = pt.Y;
            if (pt.X > maxX) maxX = pt.X;
            if (pt.Y > maxY) maxY = pt.Y;
            hasAny = true;
        }

        if (SubPaths != null)
        {
            for (int s = 0; s < SubPaths.Count; s++)
            {
                var sp = SubPaths[s];
                for (int i = 0; i < sp.Count; i++)
                {
                    var pt = sp[i];
                    if (pt.X < minX) minX = pt.X;
                    if (pt.Y < minY) minY = pt.Y;
                    if (pt.X > maxX) maxX = pt.X;
                    if (pt.Y > maxY) maxY = pt.Y;
                    hasAny = true;
                }
            }
        }

        if (!hasAny)
        {
            _bounds = new WorldRect(0, 0, 0, 0);
            _boundsDirty = false;
            return;
        }

        double pad = Math.Max(BaseWidth * 1.25, 2.0);
        _bounds = new WorldRect(minX - pad, minY - pad, maxX + pad, maxY + pad);
        _boundsDirty = false;
    }
}

public sealed class PdfPageMetric
{
    public const double PointsToWorldScale = 96.0 / 72.0;

    public int PageIndex { get; set; }
    public double WidthPt { get; set; }
    public double HeightPt { get; set; }
    public double TopOffsetWorld { get; set; }
    public double WidthWorld { get; set; }
    public double HeightWorld { get; set; }
    /// <summary>Normalized vertical crop start [0..1] when a PDF page is split horizontally by Insert Space.</summary>
    public double CropTopFraction { get; set; } = 0.0;
    /// <summary>Normalized vertical crop end [0..1] when a PDF page is split horizontally by Insert Space.</summary>
    public double CropBottomFraction { get; set; } = 1.0;
}

public sealed class PdfPlacement
{
    public const double CollapsedHeaderHeightWorld = 40.0;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string FilePath { get; set; } = string.Empty;
    /// <summary>
    /// Content-addressed ID (SHA-256) of the PDF stored inside the notebook's .notes file.
    /// Null/empty for legacy placements that only referenced an external disk path.
    /// </summary>
    public string? EmbeddedAssetId { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public double OriginX { get; set; }
    public double OriginY { get; set; }
    public double Scale { get; set; } = 1.0;
    public double PageGap { get; set; } = 28.0;
    public bool IsCollapsed { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LayerId { get; set; }
    public List<PdfPageMetric> Pages { get; set; } = [];

    private int _cachedMaxWidthCount = -1;
    private double _cachedMaxWidth;

    public static PdfPlacement CreateFromPageSizes(
        string filePath,
        string displayName,
        IReadOnlyList<(double WidthPt, double HeightPt)> pageSizesPt,
        double originX = 0,
        double originY = 0,
        double scale = 1.0,
        double pageGap = 28.0,
        string? embeddedAssetId = null)
    {
        var placement = new PdfPlacement
        {
            FilePath = filePath,
            EmbeddedAssetId = embeddedAssetId,
            DisplayName = displayName,
            OriginX = originX,
            OriginY = originY,
            Scale = scale,
            PageGap = pageGap,
            Pages = new List<PdfPageMetric>(pageSizesPt.Count)
        };

        double y = 0;
        for (int i = 0; i < pageSizesPt.Count; i++)
        {
            var (wPt, hPt) = pageSizesPt[i];
            double wWorld = wPt * PdfPageMetric.PointsToWorldScale * scale;
            double hWorld = hPt * PdfPageMetric.PointsToWorldScale * scale;
            placement.Pages.Add(new PdfPageMetric
            {
                PageIndex = i,
                WidthPt = wPt,
                HeightPt = hPt,
                TopOffsetWorld = y,
                WidthWorld = wWorld,
                HeightWorld = hWorld
            });
            y += hWorld + pageGap;
        }

        return placement;
    }

    public WorldRect GetPageWorldRect(int pageIndex)
    {
        var page = Pages[pageIndex];
        return new WorldRect(
            OriginX,
            OriginY + page.TopOffsetWorld,
            OriginX + page.WidthWorld,
            OriginY + page.TopOffsetWorld + page.HeightWorld);
    }

    public WorldRect GetTotalBounds()
    {
        if (Pages.Count == 0)
        {
            return new WorldRect(OriginX, OriginY, OriginX, OriginY);
        }

        if (_cachedMaxWidthCount != Pages.Count)
        {
            double maxWidth = 0;
            for (int i = 0; i < Pages.Count; i++)
            {
                if (Pages[i].WidthWorld > maxWidth)
                {
                    maxWidth = Pages[i].WidthWorld;
                }
            }
            _cachedMaxWidth = maxWidth;
            _cachedMaxWidthCount = Pages.Count;
        }

        var last = Pages[^1];
        if (IsCollapsed)
        {
            return new WorldRect(OriginX, OriginY, OriginX + Math.Max(320.0, _cachedMaxWidth), OriginY + CollapsedHeaderHeightWorld);
        }
        return new WorldRect(
            OriginX,
            OriginY,
            OriginX + _cachedMaxWidth,
            OriginY + last.TopOffsetWorld + last.HeightWorld);
    }

    public WorldRect GetCollapseToggleRect()
    {
        double w = Pages.Count > 0 ? Math.Max(320.0, Pages.Max(p => p.WidthWorld)) : 320.0;
        if (IsCollapsed)
        {
            return new WorldRect(OriginX, OriginY, OriginX + w, OriginY + CollapsedHeaderHeightWorld);
        }
        return new WorldRect(OriginX, OriginY - 28.0, OriginX + w, OriginY - 2.0);
    }

    /// <summary>
    /// Returns the 0-based PDF page index corresponding to the given world Y coordinate in O(log N).
    /// </summary>
    public int GetCurrentPageIndex(double worldY)
    {
        int count = Pages.Count;
        if (count <= 1)
        {
            return 0;
        }

        double relY = worldY - OriginY;
        if (relY <= Pages[0].TopOffsetWorld)
        {
            return 0;
        }

        if (relY >= Pages[count - 1].TopOffsetWorld)
        {
            return count - 1;
        }

        // Binary search for the last page whose TopOffsetWorld <= relY
        int lo = 0;
        int hi = count - 1;
        int idx = 0;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (Pages[mid].TopOffsetWorld <= relY)
            {
                idx = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        // If relY sits past the bottom of page `idx` (in the inter-page gap) and is past the gap midpoint, advance to idx+1
        double pageBottom = Pages[idx].TopOffsetWorld + Pages[idx].HeightWorld;
        if (idx + 1 < count && relY > pageBottom)
        {
            double nextTop = Pages[idx + 1].TopOffsetWorld;
            if (relY >= (pageBottom + nextTop) * 0.5)
            {
                return idx + 1;
            }
        }

        return idx;
    }

    /// <summary>
    /// Returns the inclusive [startIndex, endIndex] range of PDF pages overlapping the viewport,
    /// using binary search in O(log N) so 1000+ page PDFs cull instantaneously.
    /// </summary>
    public (int StartIndex, int EndIndex) GetVisiblePageRange(WorldRect viewport, double overscanWorld = 400.0)
    {
        if (Pages.Count == 0)
        {
            return (-1, -1);
        }

        var totalBounds = GetTotalBounds().Expand(overscanWorld);
        if (!totalBounds.Intersects(viewport))
        {
            return (-1, -1);
        }

        double viewTop = viewport.Top - overscanWorld;
        double viewBottom = viewport.Bottom + overscanWorld;

        // Binary search for first page whose bottom >= viewTop
        int lo = 0;
        int hi = Pages.Count - 1;
        int first = Pages.Count;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            double pageBottom = OriginY + Pages[mid].TopOffsetWorld + Pages[mid].HeightWorld;
            if (pageBottom >= viewTop)
            {
                first = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }

        if (first >= Pages.Count)
        {
            return (-1, -1);
        }

        // Binary search for last page whose top <= viewBottom
        lo = first;
        hi = Pages.Count - 1;
        int last = first - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            double pageTop = OriginY + Pages[mid].TopOffsetWorld;
            if (pageTop <= viewBottom)
            {
                last = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        if (last < first)
        {
            return (-1, -1);
        }

        return (first, last);
    }
}

public enum TextAlignmentKind
{
    Left = 0,
    Center = 1,
    Right = 2
}

public enum ListMarkerKind
{
    None = 0,
    Bullet = 1,
    Numbered = 2
}

public enum TextScriptKind
{
    Normal = 0,
    Superscript = 1,
    Subscript = 2
}

public sealed class RichTextRun
{
    public string Text { get; set; } = string.Empty;
    public string FontFamily { get; set; } = "Calibri";
    public double FontSize { get; set; } = 16.0;
    public uint ColorArgb { get; set; } = 0xFF1E293B;
    public uint HighlightArgb { get; set; } = 0; // 0 = transparent / no highlight
    public bool Bold { get; set; }
    public bool Italic { get; set; }
    public bool Underline { get; set; }
    public bool Strikethrough { get; set; }
    public TextScriptKind Script { get; set; } = TextScriptKind.Normal;

    public RichTextRun Clone() => new()
    {
        Text = Text,
        FontFamily = FontFamily,
        FontSize = FontSize,
        ColorArgb = ColorArgb,
        HighlightArgb = HighlightArgb,
        Bold = Bold,
        Italic = Italic,
        Underline = Underline,
        Strikethrough = Strikethrough,
        Script = Script
    };
}

public sealed class RichTextParagraph
{
    public List<RichTextRun> Runs { get; set; } = [];
    public TextAlignmentKind Alignment { get; set; } = TextAlignmentKind.Left;
    public ListMarkerKind ListMarker { get; set; } = ListMarkerKind.None;
    public int IndentLevel { get; set; }
    public double LineSpacing { get; set; } = 1.25;
}

public sealed class TextNote
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; } = 120.0;
    public double Height { get; set; } = 32.0;
    public string Text { get; set; } = string.Empty;
    public string FontFamily { get; set; } = "Calibri";
    public double FontSize { get; set; } = 16.0;
    public uint ColorArgb { get; set; } = 0xFF1E293B;
    /// <summary>
    /// Optional fill colour behind the text box (0 = transparent / no background).
    /// </summary>
    public uint BackgroundColorArgb { get; set; }
    /// <summary>
    /// Optional outline colour around the text box (0 = no border).
    /// </summary>
    public uint BorderColorArgb { get; set; }
    public double BorderThickness { get; set; } = 1.4;
    public double CornerRadius { get; set; } = 4.0;
    public double RotationDegrees { get; set; }
    public bool IsDateTimeStamp { get; set; }
    public string? DateTimeFormat { get; set; }
    public bool AutoUpdateDateTime { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GraphGroupId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LayerId { get; set; }
    public List<RichTextParagraph> Paragraphs { get; set; } = [];

    [JsonIgnore]
    public WorldRect Bounds => WorldRect.FromRotatedXYWH(X, Y, Width, Height, RotationDegrees);

    /// <summary>
    /// Replaces the text while strictly preserving paragraph alignment, font family, font size,
    /// colour, highlight, bold, italic, underline, strikethrough, and script formatting.
    /// </summary>
    public void SetPlainTextPreservingStyle(string newText)
    {
        Text = newText ?? string.Empty;
        if (Paragraphs.Count == 0)
        {
            return;
        }

        var firstPara = Paragraphs[0];
        RichTextRun templateRun = firstPara.Runs.Count > 0
            ? firstPara.Runs[0].Clone()
            : new RichTextRun
            {
                FontFamily = string.IsNullOrWhiteSpace(FontFamily) ? "Calibri" : FontFamily,
                FontSize = FontSize > 0 ? FontSize : 16.0,
                ColorArgb = ColorArgb == 0 ? 0xFF1E293B : ColorArgb
            };
        templateRun.Text = Text;

        firstPara.Runs.Clear();
        firstPara.Runs.Add(templateRun);
        if (Paragraphs.Count > 1)
        {
            Paragraphs.RemoveRange(1, Paragraphs.Count - 1);
        }
    }

    /// <summary>
    /// Returns structured rich-text paragraphs, falling back cleanly to plain Text for legacy notes.
    /// </summary>
    public List<RichTextParagraph> GetEffectiveParagraphs()
    {
        if (Paragraphs.Count > 0)
        {
            return Paragraphs;
        }

        var result = new List<RichTextParagraph>();
        var lines = (Text ?? string.Empty).Replace("\r\n", "\n").Split('\n');
        foreach (var line in lines)
        {
            result.Add(new RichTextParagraph
            {
                Runs =
                [
                    new RichTextRun
                    {
                        Text = line,
                        FontFamily = string.IsNullOrWhiteSpace(FontFamily) ? "Calibri" : FontFamily,
                        FontSize = FontSize > 0 ? FontSize : 16.0,
                        ColorArgb = ColorArgb == 0 ? 0xFF1E293B : ColorArgb
                    }
                ]
            });
        }
        return result;
    }

    public string ComputePlainText()
    {
        if (Paragraphs.Count == 0) return Text ?? string.Empty;
        return string.Join("\n", Paragraphs.Select(p => string.Concat(p.Runs.Select(r => r.Text))));
    }
}

public sealed class ImagePlacement
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string? EmbeddedAssetId { get; set; }
    public string FileName { get; set; } = "image.png";
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; } = 320.0;
    public double Height { get; set; } = 240.0;
    public double OriginalWidth { get; set; } = 320.0;
    public double OriginalHeight { get; set; } = 240.0;
    /// <summary>Normalized horizontal crop start [0..1] (0 = left edge of source image).</summary>
    public double CropLeft { get; set; } = 0.0;
    /// <summary>Normalized vertical crop start [0..1] (0 = top edge of source image).</summary>
    public double CropTop { get; set; } = 0.0;
    /// <summary>Normalized horizontal crop end [0..1] (1 = right edge of source image).</summary>
    public double CropRight { get; set; } = 1.0;
    /// <summary>Normalized vertical crop end [0..1] (1 = bottom edge of source image).</summary>
    public double CropBottom { get; set; } = 1.0;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LayerId { get; set; }
    public double RotationDegrees { get; set; }

    [JsonIgnore]
    public bool HasCrop => CropLeft > 0.0005 || CropTop > 0.0005 || CropRight < 0.9995 || CropBottom < 0.9995;

    [JsonIgnore]
    public WorldRect Bounds => WorldRect.FromRotatedXYWH(X, Y, Width, Height, RotationDegrees);
}

public sealed class EquationNote
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; } = 160.0;
    public double Height { get; set; } = 48.0;
    public string Latex { get; set; } = string.Empty;
    public string FontFamily { get; set; } = "Cambria Math";
    public double FontSize { get; set; } = 22.0;
    public uint ColorArgb { get; set; } = 0xFF1E293B;
    public uint HighlightArgb { get; set; }
    public bool Bold { get; set; }
    public bool Italic { get; set; }
    public bool Underline { get; set; }
    public bool Strikethrough { get; set; }
    public TextAlignmentKind Alignment { get; set; } = TextAlignmentKind.Center;
    /// <summary>
    /// Optional fill colour behind the equation box (0 = transparent / no background).
    /// </summary>
    public uint BackgroundColorArgb { get; set; }
    /// <summary>
    /// Optional outline colour around the equation box (0 = no border).
    /// </summary>
    public uint BorderColorArgb { get; set; }
    public double BorderThickness { get; set; } = 1.4;
    public double CornerRadius { get; set; } = 4.0;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LayerId { get; set; }
    public double RotationDegrees { get; set; }

    [JsonIgnore]
    public WorldRect Bounds => WorldRect.FromRotatedXYWH(X, Y, Width, Height, RotationDegrees);
}

public enum CanvasLinkKind
{
    WebUrl = 0,
    InternalPage = 1
}

public sealed class CanvasLink
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; } = 180.0;
    public double Height { get; set; } = 32.0;
    public CanvasLinkKind Kind { get; set; } = CanvasLinkKind.WebUrl;
    public string DisplayText { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string? TargetNotebookId { get; set; }
    public string? TargetSectionId { get; set; }
    public string? TargetPageId { get; set; }
    public double? TargetWorldX { get; set; }
    public double? TargetWorldY { get; set; }
    public double? TargetZoom { get; set; }
    public bool TargetIsExactViewport { get; set; }
    public int? TargetPdfPageIndex { get; set; }
    public uint ColorArgb { get; set; } = 0xFF2563EB;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LayerId { get; set; }
    public double RotationDegrees { get; set; }

    [JsonIgnore]
    public WorldRect Bounds => WorldRect.FromRotatedXYWH(X, Y, Width, Height, RotationDegrees);
}

public sealed class TodoListItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Text { get; set; } = string.Empty;
    public bool IsChecked { get; set; }
}

public sealed class CanvasTodoList
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "To-Do List";
    public double X { get; set; } = 120.0;
    public double Y { get; set; } = 140.0;
    public double Width { get; set; } = 280.0;
    public double Height { get; set; } = 240.0;
    public bool IsPinned { get; set; }
    public double ContentScale { get; set; } = 1.0;
    public double PinnedScreenX { get; set; } = 28.0;
    public double PinnedScreenY { get; set; } = 88.0;
    public double PinnedScale { get; set; } = 1.0;
    public List<TodoListItem> Items { get; set; } = [];
}

public sealed class StopwatchRound
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Round 1";
    public long LapMs { get; set; }
    public long TotalMs { get; set; }
}

public sealed class CanvasStopwatch
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "Stopwatch";
    public double X { get; set; } = 160.0;
    public double Y { get; set; } = 140.0;
    public double Width { get; set; } = 236.0;
    public double Height { get; set; } = 126.0;
    public bool IsPinned { get; set; }
    public double ContentScale { get; set; } = 1.0;
    public double PinnedScreenX { get; set; } = 28.0;
    public double PinnedScreenY { get; set; } = 88.0;
    public double PinnedScale { get; set; } = 1.0;
    public long ElapsedMs { get; set; }
    public bool IsRunning { get; set; }
    public long RunStartUtcTicks { get; set; }
    public List<StopwatchRound> Rounds { get; set; } = [];

    /// <summary>
    /// Computes the true current elapsed time without mutating <see cref="ElapsedMs"/>.
    /// While running, <see cref="ElapsedMs"/> always stays the frozen base accumulated BEFORE
    /// <see cref="RunStartUtcTicks"/>, so page reloads and multi-device sync never double-count time.
    /// </summary>
    public long GetEffectiveElapsedMs(long? utcNowTicks = null)
    {
        long baseMs = Math.Max(0L, ElapsedMs);
        if (!IsRunning || RunStartUtcTicks <= 0)
        {
            return baseMs;
        }

        long now = utcNowTicks ?? DateTime.UtcNow.Ticks;
        long deltaMs = (long)TimeSpan.FromTicks(Math.Max(0L, now - RunStartUtcTicks)).TotalMilliseconds;
        return Math.Clamp(baseMs + deltaMs, 0L, BetterNotes.Core.Canvas.StopwatchTimeParser.MaxElapsedMs);
    }
}

public sealed class CanvasStopwatchResult
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "Stopwatch Result";
    public double X { get; set; } = 180.0;
    public double Y { get; set; } = 200.0;
    public double Width { get; set; } = 270.0;
    public double Height { get; set; } = 190.0;
    public bool IsPinned { get; set; }
    public double ContentScale { get; set; } = 1.0;
    public double PinnedScreenX { get; set; } = 28.0;
    public double PinnedScreenY { get; set; } = 88.0;
    public double PinnedScale { get; set; } = 1.0;
    public long TotalElapsedMs { get; set; }
    public DateTime RecordedAtUtc { get; set; } = DateTime.UtcNow;
    public List<StopwatchRound> Rounds { get; set; } = [];
}

public sealed class CanvasMediaItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public MediaItemKind Kind { get; set; } = MediaItemKind.Video;
    public string Title { get; set; } = "Media";
    public string? EmbeddedAssetId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string SourceUrl { get; set; } = string.Empty;
    public string? YouTubeVideoId { get; set; }
    public double X { get; set; } = 160.0;
    public double Y { get; set; } = 160.0;
    public double Width { get; set; } = 420.0;
    public double Height { get; set; } = 270.0;
    public bool IsPinned { get; set; }
    public double ContentScale { get; set; } = 1.0;
    public double PinnedScreenX { get; set; } = 28.0;
    public double PinnedScreenY { get; set; } = 88.0;
    public double PinnedScale { get; set; } = 1.0;

    [JsonIgnore]
    public WorldRect Bounds => new(X, Y, X + Width, Y + Height);
}

public sealed class SavedStamp
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Stamp";
    public double Width { get; set; } = 120.0;
    public double Height { get; set; } = 60.0;
    public List<InkStroke> Strokes { get; set; } = [];
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class CanvasLayer
{
    public const string DefaultLayerId = "layer_default";

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Layer 1";
    public bool IsVisible { get; set; } = true;
    public double Opacity { get; set; } = 1.0;
    public bool IsPdfLayer { get; set; }

    public CanvasLayer Clone() => new()
    {
        Id = Id,
        Name = Name,
        IsVisible = IsVisible,
        Opacity = Math.Clamp(Opacity, 0.0, 1.0),
        IsPdfLayer = IsPdfLayer
    };
}

public sealed class PageDocument
{
    public const double A4PortraitWidthWorld = 794.0;   // 210mm @ 96 DPI
    public const double A4PortraitHeightWorld = 1123.0; // 297mm @ 96 DPI
    public const double A4SheetGapWorld = 32.0;
    public const double A4DefaultOriginX = 40.0;
    public const double A4DefaultOriginY = 96.0;

    public string PageId { get; set; } = string.Empty;
    public double CameraPanX { get; set; } = 0.0;
    public double CameraPanY { get; set; } = 0.0;
    public double CameraZoom { get; set; } = 1.0;
    public PaperBackground Background { get; set; } = PaperBackground.Blank;
    public PageLayoutMode PageLayout { get; set; } = PageLayoutMode.Infinite;
    public double BackgroundSpacing { get; set; } = 28.0;
    public uint BackgroundLineColorArgb { get; set; } = 0xFF93C5FDu;
    public uint PagePaperColorArgb { get; set; } = 0xFFFFFFFFu;
    public List<InkStroke> Strokes { get; set; } = [];
    public List<PdfPlacement> PdfPlacements { get; set; } = [];
    public List<TextNote> TextNotes { get; set; } = [];
    public List<ImagePlacement> Images { get; set; } = [];
    public List<EquationNote> Equations { get; set; } = [];
    public List<CanvasLink> Links { get; set; } = [];
    public List<CanvasTodoList> TodoLists { get; set; } = [];
    public List<CanvasStopwatch> Stopwatches { get; set; } = [];
    public List<CanvasStopwatchResult> StopwatchResults { get; set; } = [];
    public List<CanvasMediaItem> MediaItems { get; set; } = [];
    public List<CanvasLayer> Layers { get; set; } = [];
    public string ActiveLayerId { get; set; } = CanvasLayer.DefaultLayerId;

    public void EnsureDefaultLayer()
    {
        // Always ensure at least one normal drawing layer exists
        if (!Layers.Any(l => !l.IsPdfLayer))
        {
            Layers.Add(new CanvasLayer
            {
                Id = CanvasLayer.DefaultLayerId,
                Name = "Layer 1",
                IsVisible = true,
                Opacity = 1.0,
                IsPdfLayer = false
            });
        }

        // Give every PDF printout its own dedicated layer (placed at the bottom beneath drawing layers by default)
        int pdfInsertIdx = 0;
        for (int i = 0; i < PdfPlacements.Count; i++)
        {
            var pdf = PdfPlacements[i];
            if (string.IsNullOrWhiteSpace(pdf.LayerId) ||
                !Layers.Any(l => string.Equals(l.Id, pdf.LayerId, StringComparison.Ordinal)))
            {
                string baseName = string.IsNullOrWhiteSpace(pdf.DisplayName)
                    ? "PDF"
                    : System.IO.Path.GetFileNameWithoutExtension(pdf.DisplayName);
                if (string.IsNullOrWhiteSpace(baseName)) baseName = "PDF";
                var pdfLayer = new CanvasLayer
                {
                    Id = $"layer_pdf_{pdf.Id}",
                    Name = baseName,
                    IsVisible = true,
                    Opacity = 1.0,
                    IsPdfLayer = true
                };
                Layers.Insert(Math.Min(pdfInsertIdx, Layers.Count), pdfLayer);
                pdfInsertIdx++;
                pdf.LayerId = pdfLayer.Id;
            }
        }

        // Remove orphaned PDF layers whose PDF printout was deleted
        Layers.RemoveAll(l =>
            l.IsPdfLayer &&
            !PdfPlacements.Any(p => string.Equals(p.LayerId, l.Id, StringComparison.Ordinal)));

        if (string.IsNullOrWhiteSpace(ActiveLayerId) || !Layers.Any(l => string.Equals(l.Id, ActiveLayerId, StringComparison.Ordinal)))
        {
            ActiveLayerId = (Layers.FirstOrDefault(l => !l.IsPdfLayer) ?? Layers[0]).Id;
        }
    }

    public string ResolveLayerId(string? itemLayerId)
    {
        EnsureDefaultLayer();
        if (!string.IsNullOrWhiteSpace(itemLayerId) && Layers.Any(l => string.Equals(l.Id, itemLayerId, StringComparison.Ordinal)))
        {
            return itemLayerId;
        }
        return (Layers.FirstOrDefault(l => !l.IsPdfLayer) ?? Layers[0]).Id;
    }

    public CanvasLayer FindLayer(string? itemLayerId)
    {
        EnsureDefaultLayer();
        if (!string.IsNullOrWhiteSpace(itemLayerId))
        {
            for (int i = 0; i < Layers.Count; i++)
            {
                if (string.Equals(Layers[i].Id, itemLayerId, StringComparison.Ordinal))
                {
                    return Layers[i];
                }
            }
        }
        return Layers.FirstOrDefault(l => !l.IsPdfLayer) ?? Layers[0];
    }

    public (double SheetWidth, double SheetHeight) GetA4SheetSize() => PageLayout switch
    {
        PageLayoutMode.A4Landscape => (A4PortraitHeightWorld, A4PortraitWidthWorld),
        _ => (A4PortraitWidthWorld, A4PortraitHeightWorld)
    };

    /// <summary>
    /// Computes the starting Y coordinate for A4 sheet frames.
    /// If a PDF is inserted, A4 sheets begin strictly BELOW the bottom of all inserted PDFs.
    /// </summary>
    public double GetA4StartY()
    {
        double startY = A4DefaultOriginY;
        foreach (var pdf in PdfPlacements)
        {
            var bounds = pdf.GetTotalBounds();
            if (bounds.Bottom + A4SheetGapWorld > startY)
            {
                startY = bounds.Bottom + A4SheetGapWorld;
            }
        }
        return startY;
    }

    /// <summary>
    /// Returns the stacked A4 sheet rectangles covering all content below <see cref="GetA4StartY"/>
    /// (plus at least 1 sheet, or up to <paramref name="minVisibleBottomY"/> while scrolling).
    /// </summary>
    public List<WorldRect> GetA4SheetRects(double minVisibleBottomY = 0.0)
    {
        var sheets = new List<WorldRect>();
        if (PageLayout == PageLayoutMode.Infinite) return sheets;

        var (w, h) = GetA4SheetSize();
        double startX = A4DefaultOriginX;
        double startY = GetA4StartY();

        double maxContentY = startY + h;
        foreach (var s in Strokes) if (s.Bounds.Bottom > maxContentY) maxContentY = s.Bounds.Bottom;
        foreach (var t in TextNotes) if (t.Bounds.Bottom > maxContentY) maxContentY = t.Bounds.Bottom;
        foreach (var img in Images) if (img.Bounds.Bottom > maxContentY) maxContentY = img.Bounds.Bottom;
        foreach (var eq in Equations) if (eq.Bounds.Bottom > maxContentY) maxContentY = eq.Bounds.Bottom;
        foreach (var lnk in Links) if (lnk.Bounds.Bottom > maxContentY) maxContentY = lnk.Bounds.Bottom;
        if (minVisibleBottomY > maxContentY) maxContentY = minVisibleBottomY;

        double stride = h + A4SheetGapWorld;
        int count = Math.Clamp((int)Math.Ceiling((maxContentY - startY) / stride), 1, 200);
        for (int i = 0; i < count; i++)
        {
            double y = startY + (i * stride);
            sheets.Add(new WorldRect(startX, y, startX + w, y + h));
        }
        return sheets;
    }

    /// <summary>
    /// Returns true when this page has at least one inserted PDF page AND every exportable object
    /// (strokes, non-empty text notes, images, equations, links) lies within one of those PDF pages.
    /// Interactive widgets (To-Do Lists and Stopwatches) are excluded from PDF export and ignored here.
    /// </summary>
    public bool CanExportAsCleanPdfPages(double edgeToleranceWorld = 8.0)
    {
        var pdfPageRects = new List<WorldRect>();
        foreach (var pdf in PdfPlacements)
        {
            for (int i = 0; i < pdf.Pages.Count; i++)
            {
                pdfPageRects.Add(pdf.GetPageWorldRect(i));
            }
        }

        if (pdfPageRects.Count == 0)
        {
            return false;
        }

        bool IsInsideAnyPdfPage(WorldRect r, double tol)
        {
            for (int i = 0; i < pdfPageRects.Count; i++)
            {
                var p = pdfPageRects[i];
                if (r.Left >= p.Left - tol &&
                    r.Right <= p.Right + tol &&
                    r.Top >= p.Top - tol &&
                    r.Bottom <= p.Bottom + tol)
                {
                    return true;
                }
            }
            return false;
        }

        foreach (var s in Strokes)
        {
            if (s.Points.Count == 0) continue;
            double tol = Math.Max(edgeToleranceWorld, s.BaseWidth * 0.75 + 4.0);
            if (!IsInsideAnyPdfPage(s.Bounds, tol)) return false;
        }

        foreach (var n in TextNotes)
        {
            if (string.IsNullOrWhiteSpace(n.Text)) continue;
            if (!IsInsideAnyPdfPage(n.Bounds, edgeToleranceWorld)) return false;
        }

        foreach (var img in Images)
        {
            if (!IsInsideAnyPdfPage(img.Bounds, edgeToleranceWorld)) return false;
        }

        foreach (var eq in Equations)
        {
            if (!IsInsideAnyPdfPage(eq.Bounds, edgeToleranceWorld)) return false;
        }

        foreach (var lnk in Links)
        {
            if (!IsInsideAnyPdfPage(lnk.Bounds, edgeToleranceWorld)) return false;
        }

        return true;
    }
}
