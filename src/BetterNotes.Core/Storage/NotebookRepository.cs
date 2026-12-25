using System.Text.Json;
using BetterNotes.Core.Canvas;
using BetterNotes.Core.Models;
using BetterNotes.Core.Sync;
using Microsoft.Data.Sqlite;

namespace BetterNotes.Core.Storage;

/// <summary>
/// Central app coordinator: stores app-wide settings, drawing tools, custom colours, and the
/// registry of mounted .notes notebook files, while delegating all notebook/section/page content
/// to each notebook's standalone .notes file (NotebookFileStore) and optional hidden .sync engine.
/// </summary>
public sealed class NotebookRepository
{
    private readonly string _connectionString;
    private readonly object _storeLock = new();
    private readonly Dictionary<string, NotebookFileStore> _storeByNotebookId = new();
    private readonly Dictionary<string, NotebookFileStore> _storeBySectionId = new();
    private readonly Dictionary<string, NotebookFileStore> _storeByPageId = new();
    private readonly Dictionary<NotebookFileStore, string> _notebookIdByStore = new();
    private readonly NotebookSyncEngine? _syncEngine;
    private readonly bool _forceSyncAllPaths;

    public NotebookSyncEngine? SyncEngine => _syncEngine;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public string DatabasePath { get; }
    public string DefaultNotebooksFolder { get; }
    public string PdfCacheDirectory { get; }

    public NotebookRepository(
        string databasePath,
        string? defaultNotebooksFolder = null,
        string? pdfCacheDirectory = null,
        bool enableMultiUserSync = false,
        string? syncDeviceId = null,
        string? syncCacheDirectory = null,
        bool forceSyncAllPaths = false)
    {
        DatabasePath = databasePath;
        _forceSyncAllPaths = forceSyncAllPaths;
        var dir = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        DefaultNotebooksFolder = !string.IsNullOrWhiteSpace(defaultNotebooksFolder)
            ? defaultNotebooksFolder
            : Path.Combine(string.IsNullOrWhiteSpace(dir) ? Path.GetTempPath() : dir, "Notebooks");
        Directory.CreateDirectory(DefaultNotebooksFolder);

        PdfCacheDirectory = !string.IsNullOrWhiteSpace(pdfCacheDirectory)
            ? pdfCacheDirectory
            : Path.Combine(Path.GetTempPath(), "BetterNotes", "pdf-cache");
        Directory.CreateDirectory(PdfCacheDirectory);

        if (enableMultiUserSync)
        {
            string appDataBase = string.IsNullOrWhiteSpace(dir) ? Path.GetTempPath() : dir;
            string devId = string.IsNullOrWhiteSpace(syncDeviceId)
                ? NotebookSyncEngine.LoadOrCreateDeviceId(appDataBase)
                : syncDeviceId;
            string cacheDir = string.IsNullOrWhiteSpace(syncCacheDirectory)
                ? Path.Combine(appDataBase, "SyncCache")
                : syncCacheDirectory;
            _syncEngine = new NotebookSyncEngine(devId, cacheDir);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();

        InitializeSchema();
        MigrateLegacyNotebooksIfNeeded();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON; PRAGMA journal_mode = WAL;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private void InitializeSchema()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS NotebookLinks (
                Id TEXT PRIMARY KEY,
                FilePath TEXT NOT NULL UNIQUE,
                SortOrder INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS DrawingTools (
                Id TEXT PRIMARY KEY,
                Kind INTEGER NOT NULL,
                ColorArgb INTEGER NOT NULL,
                Thickness REAL NOT NULL,
                EraserMode INTEGER NOT NULL DEFAULT 0,
                SortOrder INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS CustomColors (
                ColorArgb INTEGER PRIMARY KEY,
                SortOrder INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS AppSettings (
                Key TEXT PRIMARY KEY,
                JsonData TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Seamlessly converts any notebooks saved in the old single-DB format (v0.1-v0.4)
    /// into standalone .notes files inside DefaultNotebooksFolder so no existing notes are lost.
    /// </summary>
    private void MigrateLegacyNotebooksIfNeeded()
    {
        using var conn = OpenConnection();

        using (var checkTbl = conn.CreateCommand())
        {
            checkTbl.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='Notebooks';";
            if (Convert.ToInt64(checkTbl.ExecuteScalar()) == 0)
            {
                return;
            }
        }

        var legacyNotebooks = new List<Notebook>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Id, Name, ColorHex, CreatedAtUtc, SortOrder FROM Notebooks ORDER BY SortOrder, CreatedAtUtc;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                legacyNotebooks.Add(new Notebook
                {
                    Id = reader.GetString(0),
                    Name = reader.GetString(1),
                    ColorHex = reader.GetString(2),
                    CreatedAtUtc = DateTime.Parse(reader.GetString(3)).ToUniversalTime(),
                    SortOrder = reader.GetInt32(4)
                });
            }
        }

        if (legacyNotebooks.Count == 0)
        {
            return;
        }

        bool hasIndentCol = TableHasColumn(conn, "Pages", "IndentLevel");

        foreach (var nb in legacyNotebooks)
        {
            string notesPath = NotebookFileStore.BuildSafeNotesFilePath(DefaultNotebooksFolder, nb.Name);
            nb.FilePath = notesPath;
            var store = new NotebookFileStore(notesPath);
            store.SaveMetadata(nb);

            var sections = new List<Section>();
            using (var sCmd = conn.CreateCommand())
            {
                sCmd.CommandText = "SELECT Id, Name, ColorHex, CreatedAtUtc, SortOrder FROM Sections WHERE NotebookId = $nbId ORDER BY SortOrder, CreatedAtUtc;";
                sCmd.Parameters.AddWithValue("$nbId", nb.Id);
                using var r = sCmd.ExecuteReader();
                while (r.Read())
                {
                    sections.Add(new Section
                    {
                        Id = r.GetString(0),
                        NotebookId = nb.Id,
                        Name = r.GetString(1),
                        ColorHex = r.GetString(2),
                        CreatedAtUtc = DateTime.Parse(r.GetString(3)).ToUniversalTime(),
                        SortOrder = r.GetInt32(4)
                    });
                }
            }

            foreach (var sec in sections)
            {
                store.InsertExistingSection(sec);

                using var pCmd = conn.CreateCommand();
                pCmd.CommandText = hasIndentCol
                    ? "SELECT Id, Title, CreatedAtUtc, UpdatedAtUtc, SortOrder, IndentLevel FROM Pages WHERE SectionId = $secId ORDER BY SortOrder, CreatedAtUtc;"
                    : "SELECT Id, Title, CreatedAtUtc, UpdatedAtUtc, SortOrder, 0 FROM Pages WHERE SectionId = $secId ORDER BY SortOrder, CreatedAtUtc;";
                pCmd.Parameters.AddWithValue("$secId", sec.Id);

                var pages = new List<NotePage>();
                using (var pr = pCmd.ExecuteReader())
                {
                    while (pr.Read())
                    {
                        pages.Add(new NotePage
                        {
                            Id = pr.GetString(0),
                            SectionId = sec.Id,
                            Title = pr.GetString(1),
                            CreatedAtUtc = DateTime.Parse(pr.GetString(2)).ToUniversalTime(),
                            UpdatedAtUtc = DateTime.Parse(pr.GetString(3)).ToUniversalTime(),
                            SortOrder = pr.GetInt32(4),
                            IndentLevel = pr.GetInt32(5)
                        });
                    }
                }

                foreach (var page in pages)
                {
                    PageDocument doc = new() { PageId = page.Id };
                    using (var dCmd = conn.CreateCommand())
                    {
                        dCmd.CommandText = "SELECT JsonData FROM PageDocuments WHERE PageId = $pid;";
                        dCmd.Parameters.AddWithValue("$pid", page.Id);
                        if (dCmd.ExecuteScalar() is string json && !string.IsNullOrWhiteSpace(json))
                        {
                            doc = JsonSerializer.Deserialize<PageDocument>(json, JsonOptions) ?? doc;
                            doc.PageId = page.Id;
                        }
                    }

                    store.InsertExistingPageWithDocument(page, doc);
                }
            }

            RegisterNotebookLink(conn, nb.Id, notesPath, nb.SortOrder);
        }

        // Clear migrated legacy rows so migration runs exactly once
        using var cleanup = conn.CreateCommand();
        cleanup.CommandText = "DELETE FROM Notebooks;";
        cleanup.ExecuteNonQuery();
    }

    private static bool TableHasColumn(SqliteConnection conn, string table, string column)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table});";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static void RegisterNotebookLink(SqliteConnection conn, string id, string filePath, int? explicitSortOrder = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = explicitSortOrder.HasValue
            ? """
              INSERT INTO NotebookLinks (Id, FilePath, SortOrder)
              VALUES ($id, $path, $sort)
              ON CONFLICT(FilePath) DO UPDATE SET Id = excluded.Id;
              """
            : """
              INSERT INTO NotebookLinks (Id, FilePath, SortOrder)
              VALUES ($id, $path, (SELECT COALESCE(MAX(SortOrder), -1) + 1 FROM NotebookLinks))
              ON CONFLICT(FilePath) DO UPDATE SET Id = excluded.Id;
              """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$path", filePath);
        if (explicitSortOrder.HasValue)
        {
            cmd.Parameters.AddWithValue("$sort", explicitSortOrder.Value);
        }
        cmd.ExecuteNonQuery();
    }

    // ==================== NOTEBOOK MOUNTING & HIERARCHY ====================

    public List<Notebook> LoadHierarchy()
    {
        lock (_storeLock)
        {
            _storeByNotebookId.Clear();
            _storeBySectionId.Clear();
            _storeByPageId.Clear();
            _notebookIdByStore.Clear();
        }

        var links = new List<(string Id, string FilePath, int SortOrder)>();
        using (var conn = OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Id, FilePath, SortOrder FROM NotebookLinks ORDER BY SortOrder, rowid;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                links.Add((reader.GetString(0), reader.GetString(1), reader.GetInt32(2)));
            }
        }

        var notebooks = new List<Notebook>();
        var missingLinks = new List<(string Id, string FilePath)>();
        foreach (var (linkId, filePath, sortOrder) in links)
        {
            if (!File.Exists(filePath))
            {
                missingLinks.Add((linkId, filePath));
                continue;
            }

            try
            {
                NotebookFileStore store;
                Notebook nb;
                if (ShouldUseSyncForPath(filePath, linkId))
                {
                    store = _syncEngine!.MountNotebook(filePath, out nb);
                }
                else
                {
                    store = new NotebookFileStore(filePath);
                    nb = store.LoadNotebook();
                }

                nb.SortOrder = sortOrder;
                notebooks.Add(nb);
                IndexNotebookStore(nb, store);
            }
            catch
            {
                // Skip unreadable/corrupted .notes link without crashing startup
            }
        }

        // Automatically clean up orphaned .sync/<nbId> folders for notebooks moved or deleted in Explorer
        if (missingLinks.Count > 0)
        {
            using var cleanConn = OpenConnection();
            foreach (var (missingId, missingPath) in missingLinks)
            {
                NotebookSyncEngine.CleanupOrphanedSyncFolder(missingPath, missingId);
                using var del = cleanConn.CreateCommand();
                del.CommandText = "DELETE FROM NotebookLinks WHERE Id = $id AND FilePath = $path;";
                del.Parameters.AddWithValue("$id", missingId);
                del.Parameters.AddWithValue("$path", missingPath);
                del.ExecuteNonQuery();
            }
        }

        return notebooks;
    }

    private bool ShouldUseSyncForPath(string filePath, string? notebookId = null)
    {
        if (_syncEngine == null) return false;
        if (_forceSyncAllPaths) return true;
        if (NotebookSyncEngine.IsCloudOrSharedPath(filePath)) return true;
        if (!string.IsNullOrWhiteSpace(notebookId) && NotebookSyncEngine.HasExistingSyncFolder(filePath, notebookId))
        {
            return true;
        }
        return false;
    }

    private void IndexNotebookStore(Notebook nb, NotebookFileStore store)
    {
        lock (_storeLock)
        {
            _storeByNotebookId[nb.Id] = store;
            _notebookIdByStore[store] = nb.Id;
            foreach (var sec in nb.Sections)
            {
                _storeBySectionId[sec.Id] = store;
                foreach (var page in sec.Pages)
                {
                    _storeByPageId[page.Id] = store;
                }
            }
        }
    }

    private string? GetNotebookIdForStore(NotebookFileStore? store)
    {
        if (store == null) return null;
        lock (_storeLock)
        {
            return _notebookIdByStore.TryGetValue(store, out var nbId) ? nbId : null;
        }
    }

    public Notebook EnsureDefaultNotebookExists()
    {
        return EnsureDefaultNotebookAndLoadHierarchy()[0];
    }

    /// <summary>
    /// Ensures at least one notebook exists and returns the loaded hierarchy in a single pass
    /// (avoiding redundant double-mounting of all .notes/.sync stores during app startup).
    /// </summary>
    public List<Notebook> EnsureDefaultNotebookAndLoadHierarchy()
    {
        var existing = LoadHierarchy();
        if (existing.Count > 0)
        {
            return existing;
        }

        var notebook = CreateNotebookInFolder("My Notebook", DefaultNotebooksFolder, "#3B82F6");
        var section = CreateSection(notebook.Id, "Quick Notes", "#0EA5E9");
        var page = CreatePage(section.Id, "Welcome");

        var starterDoc = new PageDocument
        {
            PageId = page.Id,
            CameraPanX = 0,
            CameraPanY = 0,
            CameraZoom = 1.0,
            Background = PaperBackground.Blank
        };
        SavePageDocument(starterDoc);

        section.Pages.Add(page);
        notebook.Sections.Add(section);
        return [notebook];
    }

    public Notebook CreateNotebook(string name, string colorHex = "#6366F1")
        => CreateNotebookInFolder(name, DefaultNotebooksFolder, colorHex);

    public Notebook CreateNotebookInFolder(string name, string folderPath, string colorHex = "#3B82F6")
    {
        Directory.CreateDirectory(folderPath);
        string notesPath = NotebookFileStore.BuildSafeNotesFilePath(folderPath, name);
        var nb = new Notebook
        {
            Name = name,
            ColorHex = colorHex,
            FilePath = notesPath,
            CreatedAtUtc = DateTime.UtcNow
        };

        var canonicalStore = new NotebookFileStore(notesPath);
        canonicalStore.SaveMetadata(nb);

        NotebookFileStore activeStore = canonicalStore;
        if (ShouldUseSyncForPath(notesPath, nb.Id))
        {
            activeStore = _syncEngine!.MountNotebook(notesPath, out var syncedNb);
            nb = syncedNb;
        }

        IndexNotebookStore(nb, activeStore);

        using var conn = OpenConnection();
        RegisterNotebookLink(conn, nb.Id, notesPath);
        return nb;
    }

    public Notebook OpenExistingNotebookFile(string notesFilePath)
    {
        string? probedId = NotebookFileStore.TryReadNotebookIdReadOnly(notesFilePath);

        // If this exact Notebook Id was previously linked at an old path where the .notes file no longer exists
        // (i.e. the user moved the .notes file in Explorer), clean up the orphaned .sync folder at the old path!
        if (!string.IsNullOrWhiteSpace(probedId))
        {
            using var moveCheckConn = OpenConnection();
            using var check = moveCheckConn.CreateCommand();
            check.CommandText = "SELECT FilePath FROM NotebookLinks WHERE Id = $id;";
            check.Parameters.AddWithValue("$id", probedId);
            if (check.ExecuteScalar() is string oldPath &&
                !string.Equals(Path.GetFullPath(oldPath), Path.GetFullPath(notesFilePath), StringComparison.OrdinalIgnoreCase) &&
                !File.Exists(oldPath))
            {
                NotebookSyncEngine.CleanupOrphanedSyncFolder(oldPath, probedId);
                using var delOld = moveCheckConn.CreateCommand();
                delOld.CommandText = "DELETE FROM NotebookLinks WHERE Id = $id;";
                delOld.Parameters.AddWithValue("$id", probedId);
                delOld.ExecuteNonQuery();
            }
        }

        NotebookFileStore store;
        Notebook nb;
        if (ShouldUseSyncForPath(notesFilePath, probedId))
        {
            store = _syncEngine!.MountNotebook(notesFilePath, out nb);
        }
        else
        {
            store = new NotebookFileStore(notesFilePath);
            nb = store.LoadNotebook();
        }

        // If another already-mounted notebook at a DIFFERENT existing path shares this Id (e.g. a duplicated .notes file),
        // assign a fresh Notebook Id so NotebookLinks never collides.
        using (var conn = OpenConnection())
        {
            using var check = conn.CreateCommand();
            check.CommandText = "SELECT FilePath FROM NotebookLinks WHERE Id = $id;";
            check.Parameters.AddWithValue("$id", nb.Id);
            if (check.ExecuteScalar() is string existingPath &&
                !string.Equals(Path.GetFullPath(existingPath), Path.GetFullPath(notesFilePath), StringComparison.OrdinalIgnoreCase) &&
                File.Exists(existingPath))
            {
                nb.Id = Guid.NewGuid().ToString("N");
                foreach (var s in nb.Sections) s.NotebookId = nb.Id;
                store.SaveMetadata(nb);
                if (ShouldUseSyncForPath(notesFilePath, nb.Id))
                {
                    store.CopySnapshotToFile(notesFilePath);
                    store = _syncEngine!.MountNotebook(notesFilePath, out nb);
                }
            }
        }

        if (nb.Sections.Count == 0)
        {
            var sec = store.CreateSection(nb.Id, "General", "#0EA5E9");
            var page = store.CreatePage(sec.Id, "Untitled page");
            sec.Pages.Add(page);
            nb.Sections.Add(sec);
            _syncEngine?.RecordSectionUpserted(nb.Id, sec);
            _syncEngine?.RecordPageMetadataUpserted(nb.Id, page);
        }

        store.SaveMetadata(nb);
        IndexNotebookStore(nb, store);

        using var linkConn = OpenConnection();
        RegisterNotebookLink(linkConn, nb.Id, notesFilePath);
        return nb;
    }

    public bool IsMountedNotebookFile(string filePath)
    {
        string full = Path.GetFullPath(filePath);
        lock (_storeLock)
        {
            foreach (var (nbId, store) in _storeByNotebookId)
            {
                string canonical = _syncEngine?.GetCanonicalPath(nbId) ?? store.FilePath;
                if (string.Equals(Path.GetFullPath(canonical), full, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFullPath(store.FilePath), full, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }
    }

    public void RenameNotebook(string notebookId, string newName)
    {
        NotebookFileStore? store;
        lock (_storeLock) { if (!_storeByNotebookId.TryGetValue(notebookId, out store)) return; }
        var nb = store.LoadNotebook();
        nb.Name = newName;
        store.SaveMetadata(nb);
        _syncEngine?.RecordNotebookMetadataChanged(notebookId, nb);
    }

    public void SetNotebookColor(string notebookId, string colorHex)
    {
        NotebookFileStore? store;
        lock (_storeLock) { if (!_storeByNotebookId.TryGetValue(notebookId, out store)) return; }
        var nb = store.LoadNotebook();
        nb.ColorHex = colorHex;
        store.SaveMetadata(nb);
        _syncEngine?.RecordNotebookMetadataChanged(notebookId, nb);
    }

    public void UnlinkNotebook(string notebookId)
    {
        _syncEngine?.UnmountNotebook(notebookId, flushBeforeUnmount: true);
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM NotebookLinks WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", notebookId);
        cmd.ExecuteNonQuery();
        lock (_storeLock)
        {
            if (_storeByNotebookId.TryGetValue(notebookId, out var store))
            {
                _notebookIdByStore.Remove(store);
                _storeByNotebookId.Remove(notebookId);
            }
        }
    }

    public void DeleteNotebook(string notebookId)
    {
        string? filePath = _syncEngine?.GetCanonicalPath(notebookId);
        lock (_storeLock)
        {
            filePath ??= _storeByNotebookId.TryGetValue(notebookId, out var store) ? store.FilePath : null;
        }
        _syncEngine?.UnmountNotebook(notebookId, flushBeforeUnmount: false, deleteSyncFolder: true);
        UnlinkNotebook(notebookId);

        if (!string.IsNullOrWhiteSpace(filePath))
        {
            NotebookSyncEngine.CleanupOrphanedSyncFolder(filePath, notebookId);
            if (File.Exists(filePath))
            {
                SqliteConnection.ClearAllPools();
                try { File.Delete(filePath); } catch { }
            }
        }
    }

    // ==================== SECTIONS ====================

    public Section CreateSection(string notebookId, string name, string colorHex = "#0EA5E9")
    {
        NotebookFileStore store;
        lock (_storeLock) { store = _storeByNotebookId[notebookId]; }
        var sec = store.CreateSection(notebookId, name, colorHex);
        lock (_storeLock) { _storeBySectionId[sec.Id] = store; }
        _syncEngine?.RecordSectionUpserted(notebookId, sec);
        return sec;
    }

    public void RenameSection(string sectionId, string newName)
    {
        NotebookFileStore? store;
        lock (_storeLock) { _storeBySectionId.TryGetValue(sectionId, out store); }
        if (store == null) return;
        store.RenameSection(sectionId, newName);
        if (_syncEngine != null && GetNotebookIdForStore(store) is string nbId)
        {
            var sec = store.LoadNotebook().Sections.FirstOrDefault(s => s.Id == sectionId);
            if (sec != null) _syncEngine.RecordSectionUpserted(nbId, sec);
        }
    }

    public void SetSectionColor(string sectionId, string colorHex)
    {
        NotebookFileStore? store;
        lock (_storeLock) { _storeBySectionId.TryGetValue(sectionId, out store); }
        if (store == null) return;
        store.SetSectionColor(sectionId, colorHex);
        if (_syncEngine != null && GetNotebookIdForStore(store) is string nbId)
        {
            var sec = store.LoadNotebook().Sections.FirstOrDefault(s => s.Id == sectionId);
            if (sec != null) _syncEngine.RecordSectionUpserted(nbId, sec);
        }
    }

    public void DeleteSection(string sectionId)
    {
        NotebookFileStore? store;
        lock (_storeLock)
        {
            _storeBySectionId.TryGetValue(sectionId, out store);
            _storeBySectionId.Remove(sectionId);
        }
        if (store != null)
        {
            store.DeleteSection(sectionId);
            store.PruneUnreferencedEmbeddedPdfs();
            if (_syncEngine != null && GetNotebookIdForStore(store) is string nbId)
            {
                _syncEngine.RecordSectionDeleted(nbId, sectionId);
            }
        }
    }

    // ==================== PAGES & DOCUMENTS ====================

    public NotePage CreatePage(string sectionId, string title = "Untitled page")
    {
        NotebookFileStore store;
        lock (_storeLock) { store = _storeBySectionId[sectionId]; }
        var page = store.CreatePage(sectionId, title);
        lock (_storeLock) { _storeByPageId[page.Id] = store; }
        if (_syncEngine != null && GetNotebookIdForStore(store) is string nbId)
        {
            _syncEngine.RecordPageMetadataUpserted(nbId, page);
        }
        return page;
    }

    public void RenamePage(string pageId, string newTitle)
    {
        NotebookFileStore? store;
        lock (_storeLock) { _storeByPageId.TryGetValue(pageId, out store); }
        if (store == null) return;
        store.RenamePage(pageId, newTitle);
        if (_syncEngine != null && GetNotebookIdForStore(store) is string nbId)
        {
            var pg = store.LoadNotebook().Sections.SelectMany(s => s.Pages).FirstOrDefault(p => p.Id == pageId);
            if (pg != null) _syncEngine.RecordPageMetadataUpserted(nbId, pg);
        }
    }

    public void SetPageIndentLevel(string pageId, int indentLevel)
    {
        NotebookFileStore? store;
        lock (_storeLock) { _storeByPageId.TryGetValue(pageId, out store); }
        if (store == null) return;
        store.SetPageIndentLevel(pageId, indentLevel);
        if (_syncEngine != null && GetNotebookIdForStore(store) is string nbId)
        {
            var pg = store.LoadNotebook().Sections.SelectMany(s => s.Pages).FirstOrDefault(p => p.Id == pageId);
            if (pg != null) _syncEngine.RecordPageMetadataUpserted(nbId, pg);
        }
    }

    public void SaveSectionPageOrder(IReadOnlyList<NotePage> orderedPages)
    {
        if (orderedPages.Count == 0) return;
        NotebookFileStore? store;
        lock (_storeLock) { _storeBySectionId.TryGetValue(orderedPages[0].SectionId, out store); }
        if (store == null) return;
        store.SaveSectionPageOrder(orderedPages);
        if (_syncEngine != null && GetNotebookIdForStore(store) is string nbId)
        {
            _syncEngine.RecordPagesMetadataUpserted(nbId, orderedPages);
        }
    }

    public void MovePagesToSection(IReadOnlyList<NotePage> pagesToMove, string targetSectionId)
    {
        if (pagesToMove.Count == 0) return;
        NotebookFileStore? targetStore;
        lock (_storeLock)
        {
            if (!_storeBySectionId.TryGetValue(targetSectionId, out targetStore)) return;
        }

        var targetNb = targetStore.LoadNotebook();
        var targetSec = targetNb.Sections.FirstOrDefault(s => s.Id == targetSectionId);
        int nextSort = targetSec?.Pages.Count ?? 0;
        int baseIndent = pagesToMove[0].IndentLevel;
        var touchedSourceStores = new HashSet<NotebookFileStore>();

        for (int i = 0; i < pagesToMove.Count; i++)
        {
            var page = pagesToMove[i];
            NotebookFileStore sourceStore;
            lock (_storeLock)
            {
                sourceStore = _storeByPageId.TryGetValue(page.Id, out var s) ? s : targetStore;
            }
            var doc = sourceStore.LoadPageDocument(page.Id);

            int normalizedIndent = Math.Clamp(page.IndentLevel - baseIndent, 0, 2);
            page.SectionId = targetSectionId;
            page.IndentLevel = normalizedIndent;
            page.SortOrder = nextSort + i;

            if (!ReferenceEquals(sourceStore, targetStore))
            {
                foreach (var pdf in doc.PdfPlacements)
                {
                    if (!string.IsNullOrWhiteSpace(pdf.EmbeddedAssetId))
                    {
                        sourceStore.CopyEmbeddedPdfTo(pdf.EmbeddedAssetId, targetStore);
                    }
                }
                foreach (var img in doc.Images)
                {
                    if (!string.IsNullOrWhiteSpace(img.EmbeddedAssetId))
                    {
                        sourceStore.CopyEmbeddedPdfTo(img.EmbeddedAssetId, targetStore);
                    }
                }
                sourceStore.DeletePage(page.Id);
                touchedSourceStores.Add(sourceStore);
            }

            targetStore.InsertExistingPageWithDocument(page, doc);
            lock (_storeLock)
            {
                _storeByPageId[page.Id] = targetStore;
            }
        }

        foreach (var src in touchedSourceStores)
        {
            src.PruneUnreferencedEmbeddedPdfs();
        }
    }

    public void DeletePage(string pageId)
    {
        NotebookFileStore? store;
        lock (_storeLock)
        {
            _storeByPageId.TryGetValue(pageId, out store);
            _storeByPageId.Remove(pageId);
        }
        if (store != null)
        {
            store.DeletePage(pageId);
            store.PruneUnreferencedEmbeddedPdfs();
            if (_syncEngine != null && GetNotebookIdForStore(store) is string nbId)
            {
                _syncEngine.RecordPageDeleted(nbId, pageId);
            }
        }
    }

    public NotePage DuplicatePage(string sourcePageId, string targetSectionId, string newTitle, int indentLevel = 0)
    {
        NotebookFileStore sourceStore;
        NotebookFileStore targetStore;
        lock (_storeLock)
        {
            sourceStore = _storeByPageId[sourcePageId];
            targetStore = _storeBySectionId[targetSectionId];
        }

        var copyPage = targetStore.CreatePage(targetSectionId, newTitle);
        copyPage.IndentLevel = Math.Clamp(indentLevel, 0, 2);
        targetStore.SetPageIndentLevel(copyPage.Id, copyPage.IndentLevel);
        lock (_storeLock)
        {
            _storeByPageId[copyPage.Id] = targetStore;
        }

        var sourceDoc = sourceStore.LoadPageDocument(sourcePageId);
        string json = JsonSerializer.Serialize(sourceDoc, JsonOptions);
        var clonedDoc = JsonSerializer.Deserialize<PageDocument>(json, JsonOptions) ?? new PageDocument();
        clonedDoc.PageId = copyPage.Id;
        foreach (var s in clonedDoc.Strokes) s.Id = Guid.NewGuid().ToString("N");
        foreach (var n in clonedDoc.TextNotes) n.Id = Guid.NewGuid().ToString("N");
        foreach (var p in clonedDoc.PdfPlacements)
        {
            p.Id = Guid.NewGuid().ToString("N");
            if (!ReferenceEquals(sourceStore, targetStore) && !string.IsNullOrWhiteSpace(p.EmbeddedAssetId))
            {
                sourceStore.CopyEmbeddedPdfTo(p.EmbeddedAssetId, targetStore);
            }
        }
        foreach (var img in clonedDoc.Images)
        {
            img.Id = Guid.NewGuid().ToString("N");
            if (!ReferenceEquals(sourceStore, targetStore) && !string.IsNullOrWhiteSpace(img.EmbeddedAssetId))
            {
                sourceStore.CopyEmbeddedPdfTo(img.EmbeddedAssetId, targetStore);
            }
        }
        foreach (var eq in clonedDoc.Equations) eq.Id = Guid.NewGuid().ToString("N");
        foreach (var lnk in clonedDoc.Links) lnk.Id = Guid.NewGuid().ToString("N");

        targetStore.SavePageDocument(clonedDoc);
        if (_syncEngine != null && GetNotebookIdForStore(targetStore) is string targetNbId)
        {
            _syncEngine.RecordPageDocumentSaved(targetNbId, clonedDoc, copyPage);
        }
        return copyPage;
    }

    public PageDocument LoadPageDocument(string pageId)
    {
        NotebookFileStore? store;
        lock (_storeLock)
        {
            _storeByPageId.TryGetValue(pageId, out store);
        }
        if (store != null)
        {
            return store.LoadPageDocument(pageId);
        }
        return new PageDocument { PageId = pageId };
    }

    public void SavePageDocument(PageDocument document)
    {
        NotebookFileStore? store;
        lock (_storeLock)
        {
            _storeByPageId.TryGetValue(document.PageId, out store);
        }
        if (store == null) return;
        store.SavePageDocument(document);
        if (_syncEngine != null && GetNotebookIdForStore(store) is string nbId)
        {
            _syncEngine.RecordPageDocumentSaved(nbId, document);
        }
    }

    // ==================== MULTI-USER SYNC COORDINATION ====================

    public List<SyncCycleResult> PollSyncUpdates(bool allowIdleCanonicalFlush = true)
    {
        if (_syncEngine == null) return [];
        var results = _syncEngine.PollAllNotebooks(allowIdleCanonicalFlush);

        // Refresh section/page index maps for any notebook whose hierarchy changed remotely
        foreach (var res in results)
        {
            if (!res.HierarchyChanged) continue;
            NotebookFileStore? store;
            lock (_storeLock)
            {
                _storeByNotebookId.TryGetValue(res.NotebookId, out store);
            }
            if (store != null)
            {
                var nb = store.LoadNotebook();
                IndexNotebookStore(nb, store);
            }
        }

        return results;
    }

    public void FlushAllNotebooksToCanonicalFiles()
    {
        _syncEngine?.FlushAllOnShutdown(forceFlushAll: true);
    }

    public void ShutdownSync()
    {
        _syncEngine?.Dispose();
    }

    // ==================== EMBEDDED PDF ASSETS ====================

    public string? EmbedPdfForPage(string pageId, string sourceFilePath)
    {
        NotebookFileStore? store;
        lock (_storeLock)
        {
            _storeByPageId.TryGetValue(pageId, out store);
        }
        string? assetId = store?.EmbedPdfFromFile(sourceFilePath);
        if (!string.IsNullOrWhiteSpace(assetId) && store != null && _syncEngine != null &&
            GetNotebookIdForStore(store) is string nbId)
        {
            var bytes = store.TryReadEmbeddedBytes(assetId);
            if (bytes is { Length: > 0 })
            {
                _syncEngine.RecordAssetEmbedded(nbId, assetId, bytes);
            }
        }
        return assetId;
    }

    public string? EmbedImageBytesForPage(string pageId, byte[] imageBytes, string fileName = "image.png")
    {
        NotebookFileStore? store;
        lock (_storeLock)
        {
            _storeByPageId.TryGetValue(pageId, out store);
        }
        string? assetId = store?.EmbedBytes(imageBytes, fileName);
        if (!string.IsNullOrWhiteSpace(assetId) && store != null && _syncEngine != null &&
            GetNotebookIdForStore(store) is string nbId)
        {
            _syncEngine.RecordAssetEmbedded(nbId, assetId, imageBytes);
        }
        return assetId;
    }

    public byte[]? ReadEmbeddedAssetBytes(string assetId, string? preferredPageId = null)
    {
        if (string.IsNullOrWhiteSpace(assetId)) return null;

        NotebookFileStore? preferred = null;
        List<NotebookFileStore> allStores;
        lock (_storeLock)
        {
            if (!string.IsNullOrWhiteSpace(preferredPageId))
            {
                _storeByPageId.TryGetValue(preferredPageId, out preferred);
            }
            allStores = _storeByNotebookId.Values.Distinct().ToList();
        }

        if (preferred != null)
        {
            var bytes = preferred.TryReadEmbeddedBytes(assetId);
            if (bytes != null) return bytes;
        }

        foreach (var store in allStores)
        {
            if (ReferenceEquals(store, preferred)) continue;
            var bytes = store.TryReadEmbeddedBytes(assetId);
            if (bytes != null) return bytes;
        }

        return null;
    }

    /// <summary>
    /// Ensures the embedded PDF identified by assetId is extracted into the local disk cache
    /// so PDFium can stream pages randomly without loading large 1000-page PDFs into RAM.
    /// Safe to call from background render threads.
    /// </summary>
    public string? EnsureEmbeddedPdfCached(string assetId, string? preferredPageId = null)
    {
        if (string.IsNullOrWhiteSpace(assetId)) return null;

        string safeName = new string(assetId.Where(char.IsLetterOrDigit).ToArray());
        if (string.IsNullOrWhiteSpace(safeName)) return null;

        string cachePath = Path.Combine(PdfCacheDirectory, $"{safeName}.pdf");

        NotebookFileStore? preferred = null;
        List<NotebookFileStore> allStores;
        lock (_storeLock)
        {
            if (!string.IsNullOrWhiteSpace(preferredPageId))
            {
                _storeByPageId.TryGetValue(preferredPageId, out preferred);
            }
            allStores = _storeByNotebookId.Values.Distinct().ToList();
        }

        if (preferred != null && preferred.TryExtractEmbeddedPdfToFile(assetId, cachePath))
        {
            return cachePath;
        }

        foreach (var store in allStores)
        {
            if (ReferenceEquals(store, preferred)) continue;
            if (store.TryExtractEmbeddedPdfToFile(assetId, cachePath))
            {
                return cachePath;
            }
        }

        return File.Exists(cachePath) ? cachePath : null;
    }

    // ==================== SELECTIVE .NOTES EXPORT ====================

    /// <summary>
    /// Exports the selected pages/sections into a brand-new, self-contained .notes file
    /// with fresh IDs (so it can be safely re-opened alongside the original notebook) and
    /// all referenced embedded PDFs streamed directly into the exported file.
    /// </summary>
    public void ExportToNotesFile(
        ExportRequest request,
        string outputNotesPath,
        IProgress<(int Current, int Total, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        var nonEmptySections = request.Sections.Where(s => s.Pages.Count > 0).ToList();
        if (nonEmptySections.Count == 0)
        {
            throw new InvalidOperationException("No pages selected for export.");
        }

        string? dir = Path.GetDirectoryName(outputNotesPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (File.Exists(outputNotesPath))
        {
            SqliteConnection.ClearAllPools();
            File.Delete(outputNotesPath);
        }

        var exportStore = new NotebookFileStore(outputNotesPath);
        var exportedNotebook = new Notebook
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = string.IsNullOrWhiteSpace(request.Title) ? Path.GetFileNameWithoutExtension(outputNotesPath) : request.Title.Trim(),
            ColorHex = string.IsNullOrWhiteSpace(request.AccentColorHex) ? "#3B82F6" : request.AccentColorHex,
            FilePath = outputNotesPath,
            CreatedAtUtc = DateTime.UtcNow
        };
        exportStore.SaveMetadata(exportedNotebook);
        exportStore.SetExportScope(request.Scope);

        int totalPages = nonEmptySections.Sum(s => s.Pages.Count);
        int processed = 0;

        for (int sIdx = 0; sIdx < nonEmptySections.Count; sIdx++)
        {
            ct.ThrowIfCancellationRequested();
            var secSpec = nonEmptySections[sIdx];
            var exportedSection = new Section
            {
                Id = Guid.NewGuid().ToString("N"),
                NotebookId = exportedNotebook.Id,
                Name = secSpec.Section.Name,
                ColorHex = secSpec.Section.ColorHex,
                CreatedAtUtc = secSpec.Section.CreatedAtUtc,
                SortOrder = sIdx
            };
            exportStore.InsertExistingSection(exportedSection);

            // Clone page metadata and normalize indent levels cleanly in case a parent was deselected
            var clonedPages = secSpec.Pages.Select((p, idx) => new NotePage
            {
                Id = Guid.NewGuid().ToString("N"),
                SectionId = exportedSection.Id,
                Title = p.Title,
                CreatedAtUtc = p.CreatedAtUtc,
                UpdatedAtUtc = p.UpdatedAtUtc,
                SortOrder = idx,
                IndentLevel = p.IndentLevel
            }).ToList();
            PageHierarchyService.NormalizeHierarchy(clonedPages);

            for (int pIdx = 0; pIdx < secSpec.Pages.Count; pIdx++)
            {
                ct.ThrowIfCancellationRequested();
                var srcPage = secSpec.Pages[pIdx];
                var dstPage = clonedPages[pIdx];

                progress?.Report((processed, totalPages, $"Exporting \"{srcPage.Title}\"..."));

                NotebookFileStore? sourceStore;
                lock (_storeLock)
                {
                    _storeByPageId.TryGetValue(srcPage.Id, out sourceStore);
                }

                var srcDoc = sourceStore?.LoadPageDocument(srcPage.Id) ?? new PageDocument { PageId = srcPage.Id };
                string json = JsonSerializer.Serialize(srcDoc, JsonOptions);
                var clonedDoc = JsonSerializer.Deserialize<PageDocument>(json, JsonOptions) ?? new PageDocument();
                clonedDoc.PageId = dstPage.Id;

                foreach (var pdf in clonedDoc.PdfPlacements)
                {
                    if (!string.IsNullOrWhiteSpace(pdf.EmbeddedAssetId) && sourceStore != null)
                    {
                        sourceStore.CopyEmbeddedPdfTo(pdf.EmbeddedAssetId, exportStore);
                    }
                    else if (string.IsNullOrWhiteSpace(pdf.EmbeddedAssetId) &&
                             !string.IsNullOrWhiteSpace(pdf.FilePath) &&
                             File.Exists(pdf.FilePath))
                    {
                        pdf.EmbeddedAssetId = exportStore.EmbedPdfFromFile(pdf.FilePath);
                    }
                }
                foreach (var img in clonedDoc.Images)
                {
                    if (!string.IsNullOrWhiteSpace(img.EmbeddedAssetId) && sourceStore != null)
                    {
                        sourceStore.CopyEmbeddedPdfTo(img.EmbeddedAssetId, exportStore);
                    }
                }

                exportStore.InsertExistingPageWithDocument(dstPage, clonedDoc);
                processed++;
                progress?.Report((processed, totalPages, $"Exported \"{srcPage.Title}\""));
            }
        }
    }

    // ==================== SMART .NOTES INSPECTION & IMPORT ====================

    public NotesFileInfo InspectNotesFile(string notesFilePath)
    {
        var store = new NotebookFileStore(notesFilePath);
        var nb = store.LoadNotebook();
        var scope = store.GetExportScope();
        return new NotesFileInfo(nb, scope, notesFilePath);
    }

    /// <summary>
    /// Imports all pages from an exported .notes file into a chosen existing section,
    /// assigning fresh IDs and streaming any embedded PDFs into the target notebook's .notes file.
    /// </summary>
    public List<NotePage> ImportPagesFromNotesFile(string notesFilePath, string targetSectionId, string? targetNotebookId = null)
    {
        NotebookFileStore? targetStore = null;
        lock (_storeLock)
        {
            if (!string.IsNullOrWhiteSpace(targetNotebookId))
            {
                _storeByNotebookId.TryGetValue(targetNotebookId, out targetStore);
            }
            targetStore ??= _storeBySectionId.GetValueOrDefault(targetSectionId);
        }

        if (targetStore == null)
        {
            throw new InvalidOperationException("Target notebook or section could not be found.");
        }

        var sourceStore = new NotebookFileStore(notesFilePath);
        var sourceNb = sourceStore.LoadNotebook();
        var targetNb = targetStore.LoadNotebook();

        // Ensure the target section actually exists inside targetStore (guards against stale IDs / overwritten files)
        var targetSec = targetNb.Sections.FirstOrDefault(s => s.Id == targetSectionId)
                        ?? targetNb.Sections.FirstOrDefault();
        if (targetSec == null)
        {
            targetSec = targetStore.CreateSection(targetNb.Id, "Imported", "#0EA5E9");
            lock (_storeLock)
            {
                _storeBySectionId[targetSec.Id] = targetStore;
            }
        }
        string resolvedSectionId = targetSec.Id;
        int nextSort = targetSec.Pages.Count;

        var imported = new List<NotePage>();
        var allSourcePages = sourceNb.Sections.SelectMany(s => s.Pages).ToList();
        if (allSourcePages.Count == 0) return imported;

        var normalized = allSourcePages.Select(p => new NotePage
        {
            Id = Guid.NewGuid().ToString("N"),
            SectionId = resolvedSectionId,
            Title = p.Title,
            CreatedAtUtc = p.CreatedAtUtc,
            UpdatedAtUtc = DateTime.UtcNow,
            IndentLevel = p.IndentLevel
        }).ToList();
        PageHierarchyService.NormalizeHierarchy(normalized);

        for (int i = 0; i < allSourcePages.Count; i++)
        {
            var srcPage = allSourcePages[i];
            var dstPage = normalized[i];
            dstPage.SortOrder = nextSort + i;

            var srcDoc = sourceStore.LoadPageDocument(srcPage.Id);
            string json = JsonSerializer.Serialize(srcDoc, JsonOptions);
            var clonedDoc = JsonSerializer.Deserialize<PageDocument>(json, JsonOptions) ?? new PageDocument();
            clonedDoc.PageId = dstPage.Id;

            foreach (var pdf in clonedDoc.PdfPlacements)
            {
                if (!string.IsNullOrWhiteSpace(pdf.EmbeddedAssetId))
                {
                    sourceStore.CopyEmbeddedPdfTo(pdf.EmbeddedAssetId, targetStore);
                }
            }
            foreach (var img in clonedDoc.Images)
            {
                if (!string.IsNullOrWhiteSpace(img.EmbeddedAssetId))
                {
                    sourceStore.CopyEmbeddedPdfTo(img.EmbeddedAssetId, targetStore);
                }
            }

            targetStore.InsertExistingPageWithDocument(dstPage, clonedDoc);
            lock (_storeLock)
            {
                _storeByPageId[dstPage.Id] = targetStore;
            }
            imported.Add(dstPage);
        }

        return imported;
    }

    /// <summary>
    /// Imports all sections (and their pages + embedded PDFs) from a .notes file into an existing notebook.
    /// </summary>
    public List<Section> ImportSectionsFromNotesFile(string notesFilePath, string targetNotebookId)
    {
        NotebookFileStore targetStore;
        lock (_storeLock)
        {
            targetStore = _storeByNotebookId[targetNotebookId];
        }

        var sourceStore = new NotebookFileStore(notesFilePath);
        var sourceNb = sourceStore.LoadNotebook();
        var targetNb = targetStore.LoadNotebook();
        int nextSecSort = targetNb.Sections.Count;

        var importedSections = new List<Section>();
        for (int sIdx = 0; sIdx < sourceNb.Sections.Count; sIdx++)
        {
            var srcSec = sourceNb.Sections[sIdx];
            var dstSec = new Section
            {
                Id = Guid.NewGuid().ToString("N"),
                NotebookId = targetNotebookId,
                Name = srcSec.Name,
                ColorHex = srcSec.ColorHex,
                CreatedAtUtc = srcSec.CreatedAtUtc,
                SortOrder = nextSecSort + sIdx
            };
            targetStore.InsertExistingSection(dstSec);
            lock (_storeLock)
            {
                _storeBySectionId[dstSec.Id] = targetStore;
            }

            var clonedPages = srcSec.Pages.Select((p, idx) => new NotePage
            {
                Id = Guid.NewGuid().ToString("N"),
                SectionId = dstSec.Id,
                Title = p.Title,
                CreatedAtUtc = p.CreatedAtUtc,
                UpdatedAtUtc = DateTime.UtcNow,
                SortOrder = idx,
                IndentLevel = p.IndentLevel
            }).ToList();
            PageHierarchyService.NormalizeHierarchy(clonedPages);

            for (int pIdx = 0; pIdx < srcSec.Pages.Count; pIdx++)
            {
                var srcPage = srcSec.Pages[pIdx];
                var dstPage = clonedPages[pIdx];

                var srcDoc = sourceStore.LoadPageDocument(srcPage.Id);
                string json = JsonSerializer.Serialize(srcDoc, JsonOptions);
                var clonedDoc = JsonSerializer.Deserialize<PageDocument>(json, JsonOptions) ?? new PageDocument();
                clonedDoc.PageId = dstPage.Id;

                foreach (var pdf in clonedDoc.PdfPlacements)
                {
                    if (!string.IsNullOrWhiteSpace(pdf.EmbeddedAssetId))
                    {
                        sourceStore.CopyEmbeddedPdfTo(pdf.EmbeddedAssetId, targetStore);
                    }
                }
                foreach (var img in clonedDoc.Images)
                {
                    if (!string.IsNullOrWhiteSpace(img.EmbeddedAssetId))
                    {
                        sourceStore.CopyEmbeddedPdfTo(img.EmbeddedAssetId, targetStore);
                    }
                }

                targetStore.InsertExistingPageWithDocument(dstPage, clonedDoc);
                lock (_storeLock)
                {
                    _storeByPageId[dstPage.Id] = targetStore;
                }
                dstSec.Pages.Add(dstPage);
            }

            if (dstSec.Pages.Count == 0)
            {
                var fallbackPage = targetStore.CreatePage(dstSec.Id, "Untitled page");
                lock (_storeLock)
                {
                    _storeByPageId[fallbackPage.Id] = targetStore;
                }
                dstSec.Pages.Add(fallbackPage);
            }

            importedSections.Add(dstSec);
        }

        return importedSections;
    }

    // ==================== APP-WIDE TOOLS, COLOURS & SETTINGS ====================

    public List<DrawingToolPreset> LoadOrCreateDefaultDrawingTools()
    {
        var tools = LoadDrawingTools();
        if (tools.Count > 0)
        {
            return tools;
        }

        var defaults = new List<DrawingToolPreset>
        {
            new() { Kind = DrawingToolKind.Eraser, ColorArgb = 0xFFA855F7, Thickness = 18.0, EraserMode = EraserMode.Stroke, SortOrder = 0 },
            new() { Kind = DrawingToolKind.Pen, ColorArgb = 0xFF000000, Thickness = 2.4, SortOrder = 1 },
            new() { Kind = DrawingToolKind.Pen, ColorArgb = 0xFF005AA7, Thickness = 2.4, SortOrder = 2 },
            new() { Kind = DrawingToolKind.Pen, ColorArgb = 0xFFDC2626, Thickness = 2.4, SortOrder = 3 },
            new() { Kind = DrawingToolKind.Pen, ColorArgb = 0xFF15803D, Thickness = 2.4, SortOrder = 4 },
            new() { Kind = DrawingToolKind.Highlighter, ColorArgb = 0x80FACC15, Thickness = 22.0, SortOrder = 5 },
            new() { Kind = DrawingToolKind.Highlighter, ColorArgb = 0x8038BDF8, Thickness = 22.0, SortOrder = 6 }
        };

        SaveAllDrawingTools(defaults);
        return defaults;
    }

    public List<DrawingToolPreset> LoadDrawingTools()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, Kind, ColorArgb, Thickness, EraserMode, SortOrder FROM DrawingTools ORDER BY SortOrder;";
        var result = new List<DrawingToolPreset>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new DrawingToolPreset
            {
                Id = reader.GetString(0),
                Kind = (DrawingToolKind)reader.GetInt32(1),
                ColorArgb = unchecked((uint)reader.GetInt64(2)),
                Thickness = reader.GetDouble(3),
                EraserMode = (EraserMode)reader.GetInt32(4),
                SortOrder = reader.GetInt32(5)
            });
        }
        return result;
    }

    public void SaveAllDrawingTools(IReadOnlyList<DrawingToolPreset> tools)
    {
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();

        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM DrawingTools;";
            del.ExecuteNonQuery();
        }

        for (int i = 0; i < tools.Count; i++)
        {
            var t = tools[i];
            t.SortOrder = i;
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO DrawingTools (Id, Kind, ColorArgb, Thickness, EraserMode, SortOrder)
                VALUES ($id, $kind, $color, $thickness, $eraserMode, $sort);
                """;
            ins.Parameters.AddWithValue("$id", t.Id);
            ins.Parameters.AddWithValue("$kind", (int)t.Kind);
            ins.Parameters.AddWithValue("$color", (long)t.ColorArgb);
            ins.Parameters.AddWithValue("$thickness", t.Thickness);
            ins.Parameters.AddWithValue("$eraserMode", (int)t.EraserMode);
            ins.Parameters.AddWithValue("$sort", t.SortOrder);
            ins.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public List<uint> LoadCustomColors()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT ColorArgb FROM CustomColors ORDER BY SortOrder ASC;";
        var result = new List<uint>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            result.Add(unchecked((uint)reader.GetInt64(0)));
        }
        return result;
    }

    public void SaveCustomColors(IReadOnlyList<uint> colors)
    {
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();

        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM CustomColors;";
            del.ExecuteNonQuery();
        }

        for (int i = 0; i < colors.Count; i++)
        {
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT OR REPLACE INTO CustomColors (ColorArgb, SortOrder) VALUES ($color, $sort);";
            ins.Parameters.AddWithValue("$color", (long)colors[i]);
            ins.Parameters.AddWithValue("$sort", i);
            ins.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public List<uint> LoadPenCustomColors()
    {
        var stored = LoadColorListSetting("pen_custom_colors");
        if (stored != null) return stored;
        // Migrate legacy opaque custom colours
        return LoadCustomColors().Where(c => ((c >> 24) & 0xFF) == 0xFF).ToList();
    }

    public void SavePenCustomColors(IReadOnlyList<uint> colors) => SaveColorListSetting("pen_custom_colors", colors);

    public List<uint> LoadMarkerCustomColors()
    {
        var stored = LoadColorListSetting("marker_custom_colors");
        if (stored != null) return stored;
        // Migrate legacy translucent custom colours
        return LoadCustomColors().Where(c => ((c >> 24) & 0xFF) < 0xFF).ToList();
    }

    public void SaveMarkerCustomColors(IReadOnlyList<uint> colors) => SaveColorListSetting("marker_custom_colors", colors);

    private List<uint>? LoadColorListSetting(string key)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT JsonData FROM AppSettings WHERE Key = $k;";
        cmd.Parameters.AddWithValue("$k", key);
        var json = cmd.ExecuteScalar() as string;
        if (string.IsNullOrWhiteSpace(json)) return null;
        return JsonSerializer.Deserialize<List<uint>>(json, JsonOptions) ?? [];
    }

    private void SaveColorListSetting(string key, IReadOnlyList<uint> colors)
    {
        string json = JsonSerializer.Serialize(colors, JsonOptions);
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO AppSettings (Key, JsonData)
            VALUES ($k, $json)
            ON CONFLICT(Key) DO UPDATE SET JsonData = excluded.JsonData;
            """;
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$json", json);
        cmd.ExecuteNonQuery();
    }

    public AppSettings LoadAppSettings()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT JsonData FROM AppSettings WHERE Key = 'main';";
        var json = cmd.ExecuteScalar() as string;
        if (string.IsNullOrWhiteSpace(json))
        {
            var fresh = new AppSettings();
            fresh.EnsureLayoutNormalized();
            return fresh;
        }

        var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
        loaded.EnsureLayoutNormalized();
        return loaded;
    }

    public void SaveAppSettings(AppSettings settings)
    {
        string json = JsonSerializer.Serialize(settings, JsonOptions);
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO AppSettings (Key, JsonData)
            VALUES ('main', $json)
            ON CONFLICT(Key) DO UPDATE SET JsonData = excluded.JsonData;
            """;
        cmd.Parameters.AddWithValue("$json", json);
        cmd.ExecuteNonQuery();
    }
}
