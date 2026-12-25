namespace BetterNotes.Core.Models;

public sealed class Notebook
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Untitled Notebook";
    public string ColorHex { get; set; } = "#6366F1";
    public string FilePath { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public int SortOrder { get; set; }
    public List<Section> Sections { get; set; } = [];
}

public sealed class Section
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string NotebookId { get; set; } = string.Empty;
    public string Name { get; set; } = "New Section";
    public string ColorHex { get; set; } = "#0EA5E9";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public int SortOrder { get; set; }
    public List<NotePage> Pages { get; set; } = [];
}

public enum PageSortMode
{
    None = 0,
    Alphabetical = 1,
    DateCreated = 2,
    DateModified = 3
}

public sealed class NotePage
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string SectionId { get; set; } = string.Empty;
    public string Title { get; set; } = "Untitled page";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public int SortOrder { get; set; }
    public int IndentLevel { get; set; }
}
