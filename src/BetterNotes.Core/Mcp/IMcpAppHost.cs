using BetterNotes.Core.Storage;

namespace BetterNotes.Core.Mcp;

public sealed record McpExportResult(
    string OutputPath,
    string Format,
    string Scope,
    int NotePagesExported,
    int? TotalPdfPages,
    int? FilesCreated,
    string Title,
    bool IncludeTableOfContents);

public sealed record McpInsertPdfResult(
    string PlacementId,
    string PageId,
    string DisplayName,
    string? EmbeddedAssetId,
    int PageCount,
    double OriginX,
    double OriginY,
    double Scale);

public sealed record McpPdfPageText(int PageNumber, string Text);

public sealed record McpPdfDocumentText(
    string PlacementId,
    string DisplayName,
    int TotalPages,
    int StartPage,
    int EndPage,
    bool HasMore,
    List<McpPdfPageText> Pages);

public sealed record McpHandwritingWord(
    string Text,
    double X,
    double Y,
    double Width,
    double Height,
    List<string> Candidates);

public sealed record McpImageOcrItem(
    string ImageId,
    string FileName,
    string Text);

public sealed record McpHandwritingResult(
    string PageId,
    string RecognizerSummary,
    bool RecognizerAvailable,
    int StrokeCount,
    int RecognizedWordCount,
    string FullText,
    List<string> Lines,
    List<McpHandwritingWord>? Words,
    List<McpImageOcrItem>? ImageOcr);

/// <summary>
/// Platform-specific host capabilities plugged into <see cref="BetterNotesMcpServer"/> by BetterNotes.App
/// (PDF/SVG/OneNote export, PDFium page sizing &amp; text extraction, Windows Ink handwriting OCR, and image OCR).
/// </summary>
public interface IMcpAppHost : IDisposable
{
    McpExportResult Export(ExportRequest request, string outputPath, bool forceOnePkg);

    McpInsertPdfResult InsertPdf(
        string pageId,
        string pdfFilePath,
        double? originX,
        double? originY,
        double scale,
        double pageGap,
        string? displayName,
        bool updatePageTitle);

    List<McpPdfDocumentText> ReadPdfText(
        string pageId,
        string? placementId,
        int startPage,
        int? endPage);

    McpHandwritingResult ReadHandwriting(
        string pageId,
        bool includeWordPositions,
        bool includeImageOcr);
}
