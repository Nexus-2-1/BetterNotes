using BetterNotes.Core.Models;

namespace BetterNotes.Core.Storage;

public enum ExportScope
{
    Page,
    Section,
    Notebook
}

public enum ExportFormat
{
    Pdf,
    Notes,
    OneNote,
    Svg
}

public sealed class ExportSectionSpec
{
    public required Section Section { get; init; }
    public List<NotePage> Pages { get; init; } = [];
}

public sealed class ExportRequest
{
    public string Title { get; set; } = "BetterNotes Export";
    public string AccentColorHex { get; set; } = "#3B82F6";
    public ExportScope Scope { get; set; } = ExportScope.Notebook;
    public ExportFormat Format { get; set; } = ExportFormat.Pdf;
    public bool IncludeTableOfContents { get; set; } = true;
    public List<ExportSectionSpec> Sections { get; set; } = [];

    public int TotalSelectedPages => Sections.Sum(s => s.Pages.Count);
}

public sealed record NotesFileInfo(
    Notebook PreviewNotebook,
    ExportScope ExportScope,
    string FilePath);
