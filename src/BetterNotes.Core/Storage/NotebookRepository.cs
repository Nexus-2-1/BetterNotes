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
    private readonly Dictionary<string, INotebookStore> _storeByNotebookId = new();
    private readonly Dictionary<string, INotebookStore> _storeBySectionId = new();
    private readonly Dictionary<string, INotebookStore> _storeByPageId = new();
    private readonly Dictionary<INotebookStore, string> _notebookIdByStore = new();

    private static INotebookStore OpenNotebookStore(string filePath)
    {
        return SplitNotebookStore.IsSplitManifestFile(filePath)
            ? new SplitNotebookStore(filePath)
            : new NotebookFileStore(filePath);
    }

    public bool IsNotebookSplitFormat(string notebookId)
    {
        lock (_storeLock)
        {
            return _storeByNotebookId.TryGetValue(notebookId, out var store) && store.IsSplitFormat;
        }
    }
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
            Pooling = false
        }.ToString();

        InitializeSchema();
        MigrateLegacyNotebooksIfNeeded();
    }

    private SqliteConnection OpenConnection()
    {
        return NotebookFileStore.ExecuteWithRetry(() =>
        {
            var conn = new SqliteConnection(_connectionString);
            try
            {
                conn.Open();
                using var pragma = conn.CreateCommand();
                pragma.CommandText = "PRAGMA foreign_keys = ON; PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA busy_timeout = 5000;";
                pragma.ExecuteNonQuery();
                return conn;
            }
            catch
            {
                conn.Dispose();
                throw;
            }
        });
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
        return LoadHierarchy(deferCloudPlaceholders: false, out _);
    }

    public bool IsNotebookMounted(string notebookId)
    {
        lock (_storeLock)
        {
            return _storeByNotebookId.ContainsKey(notebookId);
        }
    }

    public List<Notebook> LoadHierarchy(
        bool deferCloudPlaceholders,
        out List<(string Id, string FilePath, int SortOrder)> deferredCloudLinks,
        string? priorityNotebookId = null,
        Action<double, string>? progressCallback = null,
        string? prioritySectionId = null,
        bool onlyPriorityNotebook = false,
        bool deferRemoteSync = false)
    {
        deferredCloudLinks = [];

        Dictionary<string, INotebookStore> existingLocalByPath;
        lock (_storeLock)
        {
            existingLocalByPath = new Dictionary<string, INotebookStore>(StringComparer.OrdinalIgnoreCase);
            foreach (var store in _storeByNotebookId.Values)
            {
                try
                {
                    existingLocalByPath[Path.GetFullPath(store.FilePath)] = store;
                }
                catch { }
            }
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

        // Load the last-opened (priority) notebook first so progress reports it immediately
        if (!string.IsNullOrWhiteSpace(priorityNotebookId) && links.Count > 1)
        {
            int pIdx = links.FindIndex(l => string.Equals(l.Id, priorityNotebookId, StringComparison.Ordinal));
            if (pIdx > 0)
            {
                var p = links[pIdx];
                links.RemoveAt(pIdx);
                links.Insert(0, p);
            }
        }

        var notebooks = new List<Notebook>();
        var missingLinks = new List<(string Id, string FilePath)>();
        int totalLinks = onlyPriorityNotebook ? 1 : Math.Max(1, links.Count);

        for (int idx = 0; idx < links.Count; idx++)
        {
            var (linkId, filePath, sortOrder) = links[idx];
            if (!File.Exists(filePath))
            {
                missingLinks.Add((linkId, filePath));
                continue;
            }

            try
            {
                string displayName = Path.GetFileNameWithoutExtension(filePath);
                bool isPriority = !string.IsNullOrWhiteSpace(priorityNotebookId)
                    ? string.Equals(linkId, priorityNotebookId, StringComparison.Ordinal)
                    : idx == 0;

                // When onlyPriorityNotebook is true (startup), open ONLY the latest-used notebook and
                // keep all other notebooks deferred until the user actually switches to them!
                if (onlyPriorityNotebook && !isPriority && notebooks.Count > 0)
                {
                    deferredCloudLinks.Add((linkId, filePath, sortOrder));
                    continue;
                }

                bool useSync = ShouldUseSyncForPath(filePath, linkId);
                bool isCloudPlaceholder = NotebookSyncEngine.IsCloudPlaceholderFile(filePath);
                bool hasLocalCache = useSync && _syncEngine != null && _syncEngine.HasLocalWorkingCache(linkId);

                // Defer non-priority cloud-only notebooks so startup doesn't wait for unrelated OneDrive downloads,
                // while ALWAYS loading the last-opened (priority) notebook on the splash screen with live status.
                if (deferCloudPlaceholders && isCloudPlaceholder && !hasLocalCache && !isPriority)
                {
                    deferredCloudLinks.Add((linkId, filePath, sortOrder));
                    continue;
                }

                double stepFrac = onlyPriorityNotebook ? 0.15 : (double)idx / totalLinks;
                if (isCloudPlaceholder && !hasLocalCache)
                {
                    progressCallback?.Invoke(stepFrac, $"Downloading \"{displayName}\" from OneDrive...");
                }
                else
                {
                    progressCallback?.Invoke(stepFrac, $"Loading \"{displayName}\"...");
                }

                INotebookStore store;
                Notebook nb;
                string? targetSecForThisNb = isPriority ? prioritySectionId : null;
                if (useSync)
                {
                    // Reuse already-mounted sync store instead of re-merging the whole .notes DB on every hierarchy refresh!
                    if (_syncEngine!.TryGetMountedStore(filePath, out _, out var mountedStore))
                    {
                        store = mountedStore;
                        nb = store.LoadNotebook();
                        nb.FilePath = Path.GetFullPath(filePath);
                    }
                    else
                    {
                        store = _syncEngine!.MountNotebook(
                            filePath,
                            out nb,
                            knownNotebookId: linkId,
                            prioritySectionId: targetSecForThisNb,
                            deferRemoteSync: deferRemoteSync);
                    }
                }
                else
                {
                    string fullPath = Path.GetFullPath(filePath);
                    store = existingLocalByPath.TryGetValue(fullPath, out var existing)
                        ? existing
                        : OpenNotebookStore(filePath);
                    nb = store.LoadNotebook();
                    if (isPriority && store.IsSplitFormat)
                    {
                        string? secToWarm = !string.IsNullOrWhiteSpace(targetSecForThisNb) &&
                                            nb.Sections.Any(s => s.Id == targetSecForThisNb)
                            ? targetSecForThisNb
                            : nb.Sections.FirstOrDefault()?.Id;
                        if (!string.IsNullOrWhiteSpace(secToWarm))
                        {
                            var secObj = nb.Sections.FirstOrDefault(s => s.Id == secToWarm);
                            if (secObj != null)
                            {
                                progressCallback?.Invoke(stepFrac + 0.5 / totalLinks, $"Loading section \"{secObj.Name}\"...");
                            }
                            store.WarmSection(secToWarm);
                        }
                    }
                }

                nb.SortOrder = sortOrder;
                notebooks.Add(nb);
                IndexNotebookStore(nb, store);
                progressCallback?.Invoke((double)(idx + 1) / totalLinks, $"Loaded \"{nb.Name}\"");
            }
            catch
            {
                // Skip unreadable/corrupted .notes link without crashing startup
            }
        }

        // Restore original SortOrder after priority-first mounting
        notebooks.Sort((a, b) => a.SortOrder.CompareTo(b.SortOrder));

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

    public Notebook? MountDeferredNotebookLink(string linkId, string filePath, int sortOrder)
    {
        if (!File.Exists(filePath)) return null;
        try
        {
            INotebookStore store;
            Notebook nb;
            if (ShouldUseSyncForPath(filePath, linkId))
            {
                if (_syncEngine!.TryGetMountedStore(filePath, out _, out var mountedStore))
                {
                    store = mountedStore;
                    nb = store.LoadNotebook();
                    nb.FilePath = Path.GetFullPath(filePath);
                }
                else
                {
                    store = _syncEngine!.MountNotebook(filePath, out nb, knownNotebookId: linkId);
                }
            }
            else
            {
                store = OpenNotebookStore(filePath);
                nb = store.LoadNotebook();
            }

            nb.SortOrder = sortOrder;
            IndexNotebookStore(nb, store);
            return nb;
        }
        catch
        {
            return null;
        }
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

    private void IndexNotebookStore(Notebook nb, INotebookStore store)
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

    private string? GetNotebookIdForStore(INotebookStore? store)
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
        return EnsureDefaultNotebookAndLoadHierarchyFast(out _);
    }

    public List<Notebook> EnsureDefaultNotebookAndLoadHierarchyFast(
        out List<(string Id, string FilePath, int SortOrder)> deferredCloudLinks,
        bool deferCloudPlaceholders = false,
        string? priorityNotebookId = null,
        Action<double, string>? progressCallback = null,
        string? prioritySectionId = null,
        bool onlyPriorityNotebook = false,
        bool deferRemoteSync = false)
    {
        var existing = LoadHierarchy(
            deferCloudPlaceholders,
            out deferredCloudLinks,
            priorityNotebookId,
            progressCallback,
            prioritySectionId,
            onlyPriorityNotebook,
            deferRemoteSync);
        if (existing.Count > 0 || deferredCloudLinks.Count > 0)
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

    public Notebook CreateNotebookInFolder(string name, string folderPath, string colorHex = "#3B82F6", bool useSplitSections = false)
    {
        Directory.CreateDirectory(folderPath);
        string notesPath = useSplitSections
            ? SplitNotebookStore.BuildSafeSplitNotebookPath(folderPath, name)
            : NotebookFileStore.BuildSafeNotesFilePath(folderPath, name);
        var nb = new Notebook
        {
            Name = name,
            ColorHex = colorHex,
            FilePath = notesPath,
            CreatedAtUtc = DateTime.UtcNow
        };

        INotebookStore canonicalStore = useSplitSections
            ? new SplitNotebookStore(notesPath)
            : new NotebookFileStore(notesPath);
        canonicalStore.SaveMetadata(nb);

        INotebookStore activeStore = canonicalStore;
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

    /// <summary>
    /// Safely converts an existing legacy single-file <c>MyNotebook.notes</c> into a split per-section
    /// folder (<c>MyNotebook\MyNotebook.notes</c> + one <c>.bnsec</c> file per section), preserving all
    /// Notebook/Section/Page IDs, internal page links, ink, text, widgets, and embedded PDFs/images.
    /// </summary>
    public Notebook ConvertNotebookToSplitSections(
        string notebookId,
        IProgress<(int Current, int Total, string Status)>? progress = null)
    {
        INotebookStore? oldStore;
        lock (_storeLock)
        {
            _storeByNotebookId.TryGetValue(notebookId, out oldStore);
        }
        if (oldStore == null)
        {
            throw new InvalidOperationException("Notebook is not mounted.");
        }
        if (oldStore.IsSplitFormat)
        {
            return oldStore.LoadNotebook();
        }

        string oldCanonicalPath = _syncEngine?.GetCanonicalPath(notebookId) ?? oldStore.FilePath;
        string parentDir = Path.GetDirectoryName(oldCanonicalPath) ?? DefaultNotebooksFolder;
        var sourceNb = oldStore.LoadNotebook();
        string newManifestPath = SplitNotebookStore.BuildSafeSplitNotebookPath(parentDir, sourceNb.Name);

        int totalPages = Math.Max(1, sourceNb.Sections.Sum(s => s.Pages.Count));
        int done = 0;

        progress?.Report((0, totalPages, $"Creating split folder for \"{sourceNb.Name}\"..."));

        var splitStore = new SplitNotebookStore(newManifestPath);
        splitStore.SaveMetadata(new Notebook
        {
            Id = sourceNb.Id,
            Name = sourceNb.Name,
            ColorHex = sourceNb.ColorHex,
            CreatedAtUtc = sourceNb.CreatedAtUtc,
            FilePath = newManifestPath
        });

        foreach (var sec in sourceNb.Sections)
        {
            splitStore.InsertExistingSection(new Section
            {
                Id = sec.Id,
                NotebookId = sourceNb.Id,
                Name = sec.Name,
                ColorHex = sec.ColorHex,
                CreatedAtUtc = sec.CreatedAtUtc,
                SortOrder = sec.SortOrder
            });

            var copiedAssetsForSec = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var page in sec.Pages)
            {
                progress?.Report((done, totalPages, $"Splitting \"{sec.Name}\" / \"{page.Title}\"..."));
                var doc = oldStore.LoadPageDocument(page.Id);
                splitStore.InsertExistingPageWithDocument(page, doc);

                foreach (var pdf in doc.PdfPlacements)
                {
                    if (!string.IsNullOrWhiteSpace(pdf.EmbeddedAssetId) && copiedAssetsForSec.Add(pdf.EmbeddedAssetId))
                    {
                        oldStore.CopyEmbeddedPdfTo(pdf.EmbeddedAssetId, splitStore, page.Id, page.Id);
                    }
                }
                foreach (var img in doc.Images)
                {
                    if (!string.IsNullOrWhiteSpace(img.EmbeddedAssetId) && copiedAssetsForSec.Add(img.EmbeddedAssetId))
                    {
                        oldStore.CopyEmbeddedPdfTo(img.EmbeddedAssetId, splitStore, page.Id, page.Id);
                    }
                }
                done++;
            }
        }

        splitStore.CopySnapshotToFile(newManifestPath);

        // Preserve original SortOrder in NotebookLinks
        int oldSortOrder = 0;
        using (var conn = OpenConnection())
        {
            using (var getSort = conn.CreateCommand())
            {
                getSort.CommandText = "SELECT SortOrder FROM NotebookLinks WHERE Id = $id;";
                getSort.Parameters.AddWithValue("$id", sourceNb.Id);
                var obj = getSort.ExecuteScalar();
                if (obj != null && obj != DBNull.Value) oldSortOrder = Convert.ToInt32(obj);
            }

            _syncEngine?.UnmountNotebook(sourceNb.Id, flushBeforeUnmount: false, deleteSyncFolder: true);

            using (var delOldLink = conn.CreateCommand())
            {
                delOldLink.CommandText = "DELETE FROM NotebookLinks WHERE Id = $id;";
                delOldLink.Parameters.AddWithValue("$id", sourceNb.Id);
                delOldLink.ExecuteNonQuery();
            }
            RegisterNotebookLink(conn, sourceNb.Id, newManifestPath, explicitSortOrder: oldSortOrder);
        }

        // Remove old single-file .notes only AFTER the new split folder is verified on disk
        if (File.Exists(newManifestPath) && File.Exists(oldCanonicalPath) &&
            !string.Equals(Path.GetFullPath(oldCanonicalPath), Path.GetFullPath(newManifestPath), StringComparison.OrdinalIgnoreCase))
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(oldCanonicalPath); } catch { }
        }

        // Mount the new split folder cleanly (with sync if in OneDrive/cloud)
        INotebookStore mountedStore;
        Notebook mountedNb;
        if (ShouldUseSyncForPath(newManifestPath, sourceNb.Id))
        {
            mountedStore = _syncEngine!.MountNotebook(newManifestPath, out mountedNb, knownNotebookId: sourceNb.Id);
        }
        else
        {
            mountedStore = splitStore;
            mountedNb = splitStore.LoadNotebook();
        }
        mountedNb.SortOrder = oldSortOrder;
        IndexNotebookStore(mountedNb, mountedStore);

        progress?.Report((totalPages, totalPages, "Split complete."));
        return mountedNb;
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

        INotebookStore store;
        Notebook nb;
        if (ShouldUseSyncForPath(notesFilePath, probedId))
        {
            store = _syncEngine!.MountNotebook(notesFilePath, out nb);
        }
        else
        {
            store = OpenNotebookStore(notesFilePath);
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
        INotebookStore? store;
        lock (_storeLock) { if (!_storeByNotebookId.TryGetValue(notebookId, out store)) return; }
        var nb = store.LoadNotebook();
        nb.Name = newName;
        store.SaveMetadata(nb);
        _syncEngine?.RecordNotebookMetadataChanged(notebookId, nb);
    }

    public void SetNotebookColor(string notebookId, string colorHex)
    {
        INotebookStore? store;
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
        bool isSplit = false;
        lock (_storeLock)
        {
            if (_storeByNotebookId.TryGetValue(notebookId, out var store))
            {
                filePath ??= store.FilePath;
                isSplit = store.IsSplitFormat;
            }
        }
        _syncEngine?.UnmountNotebook(notebookId, flushBeforeUnmount: false, deleteSyncFolder: true);
        UnlinkNotebook(notebookId);

        if (!string.IsNullOrWhiteSpace(filePath))
        {
            NotebookSyncEngine.CleanupOrphanedSyncFolder(filePath, notebookId);
            SqliteConnection.ClearAllPools();
            if (isSplit || SplitNotebookStore.IsSplitManifestFile(filePath))
            {
                string? nbDir = Path.GetDirectoryName(filePath);
                try { if (File.Exists(filePath)) File.Delete(filePath); } catch { }
                if (!string.IsNullOrWhiteSpace(nbDir) && Directory.Exists(nbDir))
                {
                    foreach (var secFile in Directory.GetFiles(nbDir, $"*{SplitNotebookStore.SectionFileExtension}"))
                    {
                        try { File.Delete(secFile); } catch { }
                    }
                    try
                    {
                        if (Directory.GetFileSystemEntries(nbDir).Length == 0)
                        {
                            Directory.Delete(nbDir, recursive: false);
                        }
                    }
                    catch { }
                }
            }
            else if (File.Exists(filePath))
            {
                try { File.Delete(filePath); } catch { }
            }
        }
    }

    // ==================== SECTIONS ====================

    public Section CreateSection(string notebookId, string name, string colorHex = "#0EA5E9")
    {
        INotebookStore store;
        lock (_storeLock) { store = _storeByNotebookId[notebookId]; }
        var sec = store.CreateSection(notebookId, name, colorHex);
        lock (_storeLock) { _storeBySectionId[sec.Id] = store; }
        _syncEngine?.RecordSectionUpserted(notebookId, sec);
        return sec;
    }

    public void RenameSection(string sectionId, string newName)
    {
        INotebookStore? store;
        lock (_storeLock) { _storeBySectionId.TryGetValue(sectionId, out store); }
        if (store == null) return;
        store.RenameSection(sectionId, newName);
        if (_syncEngine != null && GetNotebookIdForStore(store) is string nbId)
        {
            var sec = store.LoadSectionById(sectionId, nbId);
            if (sec != null) _syncEngine.RecordSectionUpserted(nbId, sec);
        }
    }

    public void SetSectionColor(string sectionId, string colorHex)
    {
        INotebookStore? store;
        lock (_storeLock) { _storeBySectionId.TryGetValue(sectionId, out store); }
        if (store == null) return;
        store.SetSectionColor(sectionId, colorHex);
        if (_syncEngine != null && GetNotebookIdForStore(store) is string nbId)
        {
            var sec = store.LoadSectionById(sectionId, nbId);
            if (sec != null) _syncEngine.RecordSectionUpserted(nbId, sec);
        }
    }

    public void SaveNotebookSectionOrder(string notebookId, IReadOnlyList<Section> orderedSections)
    {
        if (orderedSections.Count == 0) return;
        INotebookStore? store;
        lock (_storeLock) { _storeByNotebookId.TryGetValue(notebookId, out store); }
        if (store == null) return;
        store.SaveNotebookSectionOrder(orderedSections);
        _syncEngine?.RecordSectionsUpserted(notebookId, orderedSections);
    }

    public void DeleteSection(string sectionId, bool deferAssetPrune = false)
    {
        INotebookStore? store;
        lock (_storeLock)
        {
            _storeBySectionId.TryGetValue(sectionId, out store);
            _storeBySectionId.Remove(sectionId);
        }
        if (store != null)
        {
            bool hasAssets = !store.IsSplitFormat && store.HasAnyEmbeddedPdfs();
            store.DeleteSection(sectionId);
            if (_syncEngine != null && GetNotebookIdForStore(store) is string nbId)
            {
                _syncEngine.RecordSectionDeleted(nbId, sectionId);
            }
            if (hasAssets)
            {
                if (deferAssetPrune)
                {
                    var capturedStore = store;
                    _ = Task.Run(() =>
                    {
                        try { capturedStore.PruneUnreferencedEmbeddedPdfs(); } catch { }
                    });
                }
                else
                {
                    store.PruneUnreferencedEmbeddedPdfs();
                }
            }
        }
    }

    // ==================== PAGES & DOCUMENTS ====================

    public NotePage CreatePage(string sectionId, string title = "Untitled page")
    {
        INotebookStore store;
        lock (_storeLock) { store = _storeBySectionId[sectionId]; }
        var page = store.CreatePage(sectionId, title);
        lock (_storeLock) { _storeByPageId[page.Id] = store; }
        if (_syncEngine != null && GetNotebookIdForStore(store) is string nbId)
        {
            _syncEngine.MarkNewPageSnapshotEmpty(nbId, page.Id);
            _syncEngine.RecordPageMetadataUpserted(nbId, page);
        }
        return page;
    }

    public NotePage CreatePageWithDocument(string sectionId, string title, PageDocument doc, int indentLevel = 0)
    {
        INotebookStore store;
        lock (_storeLock) { store = _storeBySectionId[sectionId]; }
        var page = store.CreatePageWithDocument(sectionId, title, doc, indentLevel);
        lock (_storeLock) { _storeByPageId[page.Id] = store; }
        if (_syncEngine != null && GetNotebookIdForStore(store) is string nbId)
        {
            _syncEngine.MarkNewPageSnapshotEmpty(nbId, page.Id);
            _syncEngine.RecordPageDocumentSaved(nbId, doc, page);
        }
        return page;
    }

    public void RenamePage(string pageId, string newTitle)
    {
        INotebookStore? store;
        lock (_storeLock) { _storeByPageId.TryGetValue(pageId, out store); }
        if (store == null) return;
        store.RenamePage(pageId, newTitle);
        if (_syncEngine != null && GetNotebookIdForStore(store) is string nbId)
        {
            var pg = store.LoadPageById(pageId);
            if (pg != null) _syncEngine.RecordPageMetadataUpserted(nbId, pg);
        }
    }

    public void SetPageIndentLevel(string pageId, int indentLevel)
    {
        INotebookStore? store;
        lock (_storeLock) { _storeByPageId.TryGetValue(pageId, out store); }
        if (store == null) return;
        store.SetPageIndentLevel(pageId, indentLevel);
        if (_syncEngine != null && GetNotebookIdForStore(store) is string nbId)
        {
            var pg = store.LoadPageById(pageId);
            if (pg != null) _syncEngine.RecordPageMetadataUpserted(nbId, pg);
        }
    }

    public void SaveSectionPageOrder(IReadOnlyList<NotePage> orderedPages)
    {
        if (orderedPages.Count == 0) return;
        INotebookStore? store;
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
        INotebookStore? targetStore;
        lock (_storeLock)
        {
            if (!_storeBySectionId.TryGetValue(targetSectionId, out targetStore)) return;
        }

        int nextSort = targetStore.GetNextPageSortOrder(targetSectionId);
        int baseIndent = pagesToMove[0].IndentLevel;

        // Check whether every page already lives in targetStore (same-notebook move -> instant metadata UPDATE or split section transfer)
        bool allSameStore = true;
        var sourceStores = new List<INotebookStore>(pagesToMove.Count);
        lock (_storeLock)
        {
            for (int i = 0; i < pagesToMove.Count; i++)
            {
                var src = _storeByPageId.TryGetValue(pagesToMove[i].Id, out var s) ? s : targetStore;
                sourceStores.Add(src);
                if (!ReferenceEquals(src, targetStore))
                {
                    allSameStore = false;
                }
            }
        }

        if (allSameStore)
        {
            for (int i = 0; i < pagesToMove.Count; i++)
            {
                var page = pagesToMove[i];
                page.SectionId = targetSectionId;
                page.IndentLevel = Math.Clamp(page.IndentLevel - baseIndent, 0, 2);
                page.SortOrder = nextSort + i;
            }

            targetStore.MovePagesToSectionFast(pagesToMove);
            if (_syncEngine != null && GetNotebookIdForStore(targetStore) is string targetNbId)
            {
                _syncEngine.RecordPagesMetadataUpserted(targetNbId, pagesToMove);
            }
            return;
        }

        // Cross-notebook move: stream embedded assets and copy documents into targetStore
        var touchedSourceStoresWithAssets = new HashSet<INotebookStore>();
        string? dstNbId = GetNotebookIdForStore(targetStore);

        for (int i = 0; i < pagesToMove.Count; i++)
        {
            var page = pagesToMove[i];
            var sourceStore = sourceStores[i];
            var doc = sourceStore.LoadPageDocument(page.Id);

            int normalizedIndent = Math.Clamp(page.IndentLevel - baseIndent, 0, 2);
            page.SectionId = targetSectionId;
            page.IndentLevel = normalizedIndent;
            page.SortOrder = nextSort + i;

            if (!ReferenceEquals(sourceStore, targetStore))
            {
                targetStore.InsertExistingPageWithDocument(page, doc);
                bool hadAssets = false;
                foreach (var pdf in doc.PdfPlacements)
                {
                    if (!string.IsNullOrWhiteSpace(pdf.EmbeddedAssetId))
                    {
                        hadAssets = true;
                        sourceStore.CopyEmbeddedPdfTo(pdf.EmbeddedAssetId, targetStore, page.Id, page.Id);
                    }
                }
                foreach (var img in doc.Images)
                {
                    if (!string.IsNullOrWhiteSpace(img.EmbeddedAssetId))
                    {
                        hadAssets = true;
                        sourceStore.CopyEmbeddedPdfTo(img.EmbeddedAssetId, targetStore, page.Id, page.Id);
                    }
                }
                sourceStore.DeletePage(page.Id);
                if (_syncEngine != null && GetNotebookIdForStore(sourceStore) is string srcNbId)
                {
                    _syncEngine.RecordPageDeleted(srcNbId, page.Id);
                }
                if (hadAssets)
                {
                    touchedSourceStoresWithAssets.Add(sourceStore);
                }
            }
            else
            {
                targetStore.InsertExistingPageWithDocument(page, doc);
            }

            lock (_storeLock)
            {
                _storeByPageId[page.Id] = targetStore;
            }

            if (_syncEngine != null && dstNbId != null)
            {
                if (!ReferenceEquals(sourceStore, targetStore))
                {
                    _syncEngine.MarkNewPageSnapshotEmpty(dstNbId, page.Id);
                    _syncEngine.RecordPageDocumentSaved(dstNbId, doc, page);
                }
                else
                {
                    _syncEngine.RecordPageMetadataUpserted(dstNbId, page);
                }
            }
        }

        foreach (var src in touchedSourceStoresWithAssets)
        {
            src.PruneUnreferencedEmbeddedPdfs();
        }
    }

    public void DeletePage(string pageId)
    {
        DeletePages([pageId]);
    }

    public void DeletePages(IReadOnlyList<string> pageIds, bool deferAssetPrune = false)
    {
        if (pageIds.Count == 0) return;

        var idsByStore = new Dictionary<INotebookStore, List<string>>();
        lock (_storeLock)
        {
            foreach (var pageId in pageIds)
            {
                if (_storeByPageId.TryGetValue(pageId, out var store))
                {
                    _storeByPageId.Remove(pageId);
                    if (!idsByStore.TryGetValue(store, out var list))
                    {
                        list = [];
                        idsByStore[store] = list;
                    }
                    list.Add(pageId);
                }
            }
        }

        foreach (var (store, ids) in idsByStore)
        {
            bool mayHaveOrphanAssets = store.PagesReferenceAnyEmbeddedAsset(ids);
            store.DeletePages(ids);
            if (_syncEngine != null && GetNotebookIdForStore(store) is string nbId)
            {
                foreach (var id in ids)
                {
                    _syncEngine.RecordPageDeleted(nbId, id);
                }
            }
            if (mayHaveOrphanAssets)
            {
                if (deferAssetPrune)
                {
                    var capturedStore = store;
                    _ = Task.Run(() =>
                    {
                        try { capturedStore.PruneUnreferencedEmbeddedPdfs(); } catch { }
                    });
                }
                else
                {
                    store.PruneUnreferencedEmbeddedPdfs();
                }
            }
        }
    }

    public NotePage DuplicatePage(string sourcePageId, string targetSectionId, string newTitle, int indentLevel = 0)
    {
        return DuplicatePages([(sourcePageId, newTitle, indentLevel)], targetSectionId)[0];
    }

    public List<NotePage> DuplicatePages(
        IReadOnlyList<(string SourcePageId, string NewTitle, int IndentLevel)> items,
        string targetSectionId)
    {
        var results = new List<NotePage>(items.Count);
        if (items.Count == 0) return results;

        INotebookStore targetStore;
        lock (_storeLock)
        {
            targetStore = _storeBySectionId[targetSectionId];
        }
        string? targetNbId = GetNotebookIdForStore(targetStore);
        var copiedAssets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (sourcePageId, newTitle, indentLevel) in items)
        {
            INotebookStore sourceStore;
            lock (_storeLock)
            {
                if (!_storeByPageId.TryGetValue(sourcePageId, out sourceStore!)) continue;
            }

            // LoadPageDocument already returns a freshly deserialized PageDocument instance —
            // no need for a redundant JsonSerializer.Serialize + Deserialize round-trip!
            var clonedDoc = sourceStore.LoadPageDocument(sourcePageId);
            foreach (var s in clonedDoc.Strokes) s.Id = Guid.NewGuid().ToString("N");
            foreach (var n in clonedDoc.TextNotes) n.Id = Guid.NewGuid().ToString("N");
            foreach (var p in clonedDoc.PdfPlacements) p.Id = Guid.NewGuid().ToString("N");
            foreach (var img in clonedDoc.Images) img.Id = Guid.NewGuid().ToString("N");
            foreach (var eq in clonedDoc.Equations) eq.Id = Guid.NewGuid().ToString("N");
            foreach (var lnk in clonedDoc.Links) lnk.Id = Guid.NewGuid().ToString("N");
            foreach (var td in clonedDoc.TodoLists) td.Id = Guid.NewGuid().ToString("N");
            foreach (var sw in clonedDoc.Stopwatches) sw.Id = Guid.NewGuid().ToString("N");
            foreach (var swr in clonedDoc.StopwatchResults) swr.Id = Guid.NewGuid().ToString("N");

            var copyPage = targetStore.CreatePageWithDocument(targetSectionId, newTitle, clonedDoc, indentLevel);
            lock (_storeLock)
            {
                _storeByPageId[copyPage.Id] = targetStore;
            }

            // Copy referenced PDFs/images when moving across notebooks OR across sections of a split notebook
            bool needsAssetCopy = !ReferenceEquals(sourceStore, targetStore) || targetStore.IsSplitFormat;
            if (needsAssetCopy)
            {
                foreach (var p in clonedDoc.PdfPlacements)
                {
                    if (!string.IsNullOrWhiteSpace(p.EmbeddedAssetId) && copiedAssets.Add($"{copyPage.SectionId}:{p.EmbeddedAssetId}"))
                    {
                        sourceStore.CopyEmbeddedPdfTo(p.EmbeddedAssetId, targetStore, sourcePageId, copyPage.Id);
                    }
                }
                foreach (var img in clonedDoc.Images)
                {
                    if (!string.IsNullOrWhiteSpace(img.EmbeddedAssetId) && copiedAssets.Add($"{copyPage.SectionId}:{img.EmbeddedAssetId}"))
                    {
                        sourceStore.CopyEmbeddedPdfTo(img.EmbeddedAssetId, targetStore, sourcePageId, copyPage.Id);
                    }
                }
            }

            if (_syncEngine != null && targetNbId != null)
            {
                _syncEngine.MarkNewPageSnapshotEmpty(targetNbId, copyPage.Id);
                _syncEngine.RecordPageDocumentSaved(targetNbId, clonedDoc, copyPage);
            }

            results.Add(copyPage);
        }

        return results;
    }

    public PageDocument LoadPageDocument(string pageId, bool seedSyncSnapshot = true)
    {
        INotebookStore? store;
        lock (_storeLock)
        {
            _storeByPageId.TryGetValue(pageId, out store);
        }
        if (store != null)
        {
            var doc = store.LoadPageDocument(pageId);
            if (seedSyncSnapshot && _syncEngine != null && GetNotebookIdForStore(store) is string nbId)
            {
                _syncEngine.SeedPageSnapshotIfMissing(nbId, pageId, doc);
            }
            return doc;
        }
        return new PageDocument { PageId = pageId };
    }

    public void SavePageDocument(PageDocument document)
    {
        INotebookStore? store;
        lock (_storeLock)
        {
            _storeByPageId.TryGetValue(document.PageId, out store);
        }
        if (store == null) return;
        string? nbId = _syncEngine != null ? GetNotebookIdForStore(store) : null;
        if (_syncEngine != null && nbId != null)
        {
            _syncEngine.EnsurePageSnapshotSeeded(nbId, document.PageId);
        }
        store.SavePageDocument(document);
        if (_syncEngine != null && nbId != null)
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
            INotebookStore? store;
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
        _syncEngine?.CompactAllNow();
    }

    public void ShutdownSync()
    {
        _syncEngine?.Dispose();
    }

    /// <summary>
    /// Flushes the notebook's local cache DB directly to a standalone, portable <c>.notes</c> file on demand.
    /// </summary>
    public bool ExportPortableNotebookCopy(string notebookId, string destinationPath)
    {
        if (_syncEngine != null && _syncEngine.ExportPortableCopy(notebookId, destinationPath))
        {
            return true;
        }
        INotebookStore? store;
        lock (_storeLock) { _storeByNotebookId.TryGetValue(notebookId, out store); }
        if (store == null) return false;
        store.CopySnapshotToFile(destinationPath);
        return true;
    }

    public bool IsNotebookCloudPlaceholder(string notebookId)
    {
        if (_syncEngine != null && _syncEngine.IsNotebookCloudPlaceholder(notebookId))
        {
            return true;
        }
        INotebookStore? store;
        lock (_storeLock) { _storeByNotebookId.TryGetValue(notebookId, out store); }
        return store != null && NotebookSyncEngine.IsCloudPlaceholderFile(store.FilePath);
    }

    public bool IsNotebookReadOnlyNewerSchema(string notebookId)
    {
        if (_syncEngine != null && _syncEngine.IsNotebookReadOnlyNewerSchema(notebookId))
        {
            return true;
        }
        INotebookStore? store;
        lock (_storeLock) { _storeByNotebookId.TryGetValue(notebookId, out store); }
        return store is NotebookFileStore nfs && nfs.IsReadOnlyNewerSchema;
    }

    public int GetNotebookFileSchemaVersion(string notebookId)
    {
        INotebookStore? store;
        lock (_storeLock) { _storeByNotebookId.TryGetValue(notebookId, out store); }
        return store is NotebookFileStore nfs ? nfs.FileSchemaVersion : NotebookFileStore.CurrentSchemaVersion;
    }

    // ==================== EMBEDDED PDF ASSETS ====================

    public string? EmbedPdfForPage(string pageId, string sourceFilePath)
    {
        INotebookStore? store;
        lock (_storeLock)
        {
            _storeByPageId.TryGetValue(pageId, out store);
        }
        string? assetId = store?.EmbedPdfFromFile(sourceFilePath, pageId);
        if (!string.IsNullOrWhiteSpace(assetId) && store != null && _syncEngine != null &&
            GetNotebookIdForStore(store) is string nbId)
        {
            var bytes = store.TryReadEmbeddedBytes(assetId, pageId);
            if (bytes is { Length: > 0 })
            {
                _syncEngine.RecordAssetEmbedded(nbId, assetId, bytes);
            }
        }
        return assetId;
    }

    public string? EmbedImageBytesForPage(string pageId, byte[] imageBytes, string fileName = "image.png")
    {
        INotebookStore? store;
        lock (_storeLock)
        {
            _storeByPageId.TryGetValue(pageId, out store);
        }
        string? assetId = store?.EmbedBytes(imageBytes, fileName, pageId);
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

        INotebookStore? preferred = null;
        List<INotebookStore> allStores;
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
            var bytes = preferred.TryReadEmbeddedBytes(assetId, preferredPageId);
            if (bytes != null) return bytes;
        }

        foreach (var store in allStores)
        {
            if (ReferenceEquals(store, preferred)) continue;
            var bytes = store.TryReadEmbeddedBytes(assetId, preferredPageId);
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
        => EnsureEmbeddedAssetCached(assetId, ".pdf", preferredPageId);

    public string? EnsureEmbeddedMediaCached(string assetId, string fileName, string? preferredPageId = null)
    {
        string ext = Path.GetExtension(fileName);
        if (string.IsNullOrWhiteSpace(ext) || ext.Length > 8) ext = ".bin";
        return EnsureEmbeddedAssetCached(assetId, ext, preferredPageId);
    }

    private string? EnsureEmbeddedAssetCached(string assetId, string extension, string? preferredPageId = null)
    {
        if (string.IsNullOrWhiteSpace(assetId)) return null;

        string safeName = new string(assetId.Where(char.IsLetterOrDigit).ToArray());
        if (string.IsNullOrWhiteSpace(safeName)) return null;

        string cachePath = Path.Combine(PdfCacheDirectory, $"{safeName}{extension}");

        INotebookStore? preferred = null;
        List<INotebookStore> allStores;
        lock (_storeLock)
        {
            if (!string.IsNullOrWhiteSpace(preferredPageId))
            {
                _storeByPageId.TryGetValue(preferredPageId, out preferred);
            }
            allStores = _storeByNotebookId.Values.Distinct().ToList();
        }

        if (preferred != null && preferred.TryExtractEmbeddedPdfToFile(assetId, cachePath, preferredPageId))
        {
            return cachePath;
        }

        foreach (var store in allStores)
        {
            if (ReferenceEquals(store, preferred)) continue;
            if (store.TryExtractEmbeddedPdfToFile(assetId, cachePath, preferredPageId))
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

                INotebookStore? sourceStore;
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
                        sourceStore.CopyEmbeddedPdfTo(pdf.EmbeddedAssetId, exportStore, srcPage.Id, dstPage.Id);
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
                        sourceStore.CopyEmbeddedPdfTo(img.EmbeddedAssetId, exportStore, srcPage.Id, dstPage.Id);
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
        var store = OpenNotebookStore(notesFilePath);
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
        INotebookStore? targetStore = null;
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

        var sourceStore = OpenNotebookStore(notesFilePath);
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
        int nextSort = targetStore.GetNextPageSortOrder(resolvedSectionId);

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

        string? syncNbId = GetNotebookIdForStore(targetStore);
        for (int i = 0; i < allSourcePages.Count; i++)
        {
            var srcPage = allSourcePages[i];
            var dstPage = normalized[i];
            dstPage.SortOrder = nextSort + i;

            var srcDoc = sourceStore.LoadPageDocument(srcPage.Id);
            string json = JsonSerializer.Serialize(srcDoc, JsonOptions);
            var clonedDoc = JsonSerializer.Deserialize<PageDocument>(json, JsonOptions) ?? new PageDocument();
            clonedDoc.PageId = dstPage.Id;

            targetStore.InsertExistingPageWithDocument(dstPage, clonedDoc);
            foreach (var pdf in clonedDoc.PdfPlacements)
            {
                if (!string.IsNullOrWhiteSpace(pdf.EmbeddedAssetId))
                {
                    sourceStore.CopyEmbeddedPdfTo(pdf.EmbeddedAssetId, targetStore, srcPage.Id, dstPage.Id);
                }
            }
            foreach (var img in clonedDoc.Images)
            {
                if (!string.IsNullOrWhiteSpace(img.EmbeddedAssetId))
                {
                    sourceStore.CopyEmbeddedPdfTo(img.EmbeddedAssetId, targetStore, srcPage.Id, dstPage.Id);
                }
            }

            lock (_storeLock)
            {
                _storeByPageId[dstPage.Id] = targetStore;
            }
            if (_syncEngine != null && !string.IsNullOrWhiteSpace(syncNbId))
            {
                _syncEngine.MarkNewPageSnapshotEmpty(syncNbId, dstPage.Id);
                _syncEngine.RecordPageDocumentSaved(syncNbId, clonedDoc, dstPage);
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
        INotebookStore targetStore;
        lock (_storeLock)
        {
            targetStore = _storeByNotebookId[targetNotebookId];
        }

        var sourceStore = OpenNotebookStore(notesFilePath);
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

                targetStore.InsertExistingPageWithDocument(dstPage, clonedDoc);
                foreach (var pdf in clonedDoc.PdfPlacements)
                {
                    if (!string.IsNullOrWhiteSpace(pdf.EmbeddedAssetId))
                    {
                        sourceStore.CopyEmbeddedPdfTo(pdf.EmbeddedAssetId, targetStore, srcPage.Id, dstPage.Id);
                    }
                }
                foreach (var img in clonedDoc.Images)
                {
                    if (!string.IsNullOrWhiteSpace(img.EmbeddedAssetId))
                    {
                        sourceStore.CopyEmbeddedPdfTo(img.EmbeddedAssetId, targetStore, srcPage.Id, dstPage.Id);
                    }
                }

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
