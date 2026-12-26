using BetterNotes.Core.Models;

namespace BetterNotes.Core.Storage;

/// <summary>
/// Common storage abstraction implemented by both:
/// - <see cref="NotebookFileStore"/> (Format v1: single portable SQLite .notes file, also used for single-file exports)
/// - <see cref="SplitNotebookStore"/> (Format v2: lightweight .notes JSON manifest + 1 lazy-loaded .bnsec SQLite file per section)
/// </summary>
public interface INotebookStore
{
    string FilePath { get; }
    bool IsSplitFormat { get; }

    Notebook LoadNotebook();
    void SaveMetadata(Notebook nb);
    void SetExportScope(ExportScope scope);
    ExportScope GetExportScope();

    Section? LoadSectionById(string sectionId, string notebookId);
    NotePage? LoadPageById(string pageId);

    Section CreateSection(string notebookId, string name, string colorHex = "#0EA5E9");
    void InsertExistingSection(Section sec);
    void RenameSection(string sectionId, string newName);
    void SetSectionColor(string sectionId, string colorHex);
    void SaveNotebookSectionOrder(IReadOnlyList<Section> orderedSections);
    void DeleteSection(string sectionId);

    int GetNextPageSortOrder(string sectionId);
    NotePage CreatePage(string sectionId, string title = "Untitled page", int indentLevel = 0);
    NotePage CreatePageWithDocument(string sectionId, string title, PageDocument doc, int indentLevel = 0);
    void InsertExistingPageWithDocument(NotePage page, PageDocument doc);
    void MovePagesToSectionFast(IReadOnlyList<NotePage> pages);
    void RenamePage(string pageId, string newTitle);
    void SetPageIndentLevel(string pageId, int indentLevel);
    void SaveSectionPageOrder(IReadOnlyList<NotePage> orderedPages);
    void DeletePage(string pageId);
    void DeletePages(IReadOnlyList<string> pageIds);

    PageDocument LoadPageDocument(string pageId);
    void SavePageDocument(PageDocument document);

    string EmbedPdfFromFile(string sourceFilePath, string? hintPageId = null);
    string EmbedBytes(byte[] data, string fileName, string? hintPageId = null);
    byte[]? TryReadEmbeddedBytes(string assetId, string? hintPageId = null);
    bool HasEmbeddedPdf(string assetId, string? hintPageId = null);
    bool TryExtractEmbeddedPdfToFile(string assetId, string destinationFilePath, string? hintPageId = null);
    bool CopyEmbeddedPdfTo(string assetId, INotebookStore targetStore, string? sourceHintPageId = null, string? targetHintPageId = null);
    bool HasAnyEmbeddedPdfs();
    bool PagesReferenceAnyEmbeddedAsset(IReadOnlyList<string> pageIds);
    int PruneUnreferencedEmbeddedPdfs(bool runVacuum = true);

    List<(string AssetId, string FileName, byte[] Bytes)> ReadAllEmbeddedAssets();
    List<(string AssetId, string FileName)> ListEmbeddedAssetHeaders();
    string? GetEmbeddedAssetFileName(string assetId, string? hintPageId = null);
    void StoreEmbeddedAsset(string assetId, string fileName, byte[] bytes, string? hintPageId = null);

    void UpsertSection(Section sec);
    void UpsertPageMetadata(NotePage page);
    bool IsSyncOpApplied(string opId);
    void MarkSyncOpApplied(string opId);
    Dictionary<string, (long Ticks, string DeviceId, bool IsDeleted)> LoadPageObjectVersions(string pageId);
    void SavePageObjectVersions(string pageId, IReadOnlyDictionary<string, (long Ticks, string DeviceId, bool IsDeleted)> versions);

    /// <summary>
    /// Ensures a specific section's backing store is hydrated locally (no-op for single-file stores;
    /// lazily downloads/opens ONLY that section's .bnsec file for split stores).
    /// </summary>
    void WarmSection(string sectionId);

    /// <summary>
    /// Atomically flushes the current store (or only dirty sections + manifest for split stores)
    /// to the canonical destination path.
    /// </summary>
    void CopySnapshotToFile(string destinationPath);
}
