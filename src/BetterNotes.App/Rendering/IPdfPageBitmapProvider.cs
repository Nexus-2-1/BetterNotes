using BetterNotes.Core.Models;
using SkiaSharp;

namespace BetterNotes.App.Rendering;

public interface IPdfPageBitmapProvider : IDisposable
{
    event Action? PageRendered;

    /// <summary>
    /// Reads page sizes (in PDF points) quickly without rasterizing page bitmaps.
    /// </summary>
    Task<IReadOnlyList<(double WidthPt, double HeightPt)>> ReadPageSizesAsync(string filePath, CancellationToken ct = default);

    /// <summary>
    /// Returns a cached SKImage for the requested PDF placement page and DPI bucket if ready
    /// (or a fallback DPI image while rendering). Automatically extracts embedded PDFs from .notes
    /// on a background thread and schedules rasterization if not cached yet.
    /// </summary>
    SKImage? RequestPageImage(PdfPlacement pdf, int pageIndex, int dpiBucket, out bool isExactDpi, out bool isSourceMissing, bool allowEnqueue = true);

    /// <summary>
    /// Clears cached images for all files.
    /// </summary>
    void ClearCache();
}
