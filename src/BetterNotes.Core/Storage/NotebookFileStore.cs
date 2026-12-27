using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BetterNotes.Core.Models;
using BetterNotes.Core.Sync;
using Microsoft.Data.Sqlite;

namespace BetterNotes.Core.Storage;

/// <summary>
/// Single-file portable notebook store (.notes).
/// Uses a standalone SQLite container (journal_mode=DELETE so no sidecar -wal/-shm files linger)
/// with GZip-compressed UTF-8 JSON page blobs for O(1) instant auto-save and high space efficiency.
/// </summary>
public sealed class NotebookFileStore : INotebookStore
{
    public const int CurrentSchemaVersion = 2;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _connectionString;
    private readonly string _readOnlyConnectionString;
    private readonly bool _useWalMode;
    public string FilePath { get; }
    public bool IsSplitFormat => false;
    public int FileSchemaVersion { get; private set; }
    public bool IsReadOnlyNewerSchema { get; private set; }

    public void WarmSection(string sectionId) { }

    public NotebookFileStore(string filePath, bool useWalMode = false)
    {
        FilePath = filePath;
        _useWalMode = useWalMode;
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = filePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();

        _readOnlyConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = filePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        InitializeSchema();
    }

    private static bool IsTransientStorageError(Exception ex)
    {
        if (ex is IOException or UnauthorizedAccessException) return true;
        if (ex is SqliteException se)
        {
            // 5 = SQLITE_BUSY, 6 = SQLITE_LOCKED, 10 = SQLITE_IOERR, 14 = SQLITE_CANTOPEN
            return se.SqliteErrorCode is 5 or 6 or 10 or 14;
        }
        return false;
    }

    internal static T ExecuteWithRetry<T>(Func<T> action)
    {
        // Exponential backoff: 100ms -> 200ms -> 400ms -> 800ms -> 1600ms (resilient to transient OneDrive locks)
        int delayMs = 100;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception ex) when (attempt < 4 && IsTransientStorageError(ex))
            {
                Thread.Sleep(delayMs);
                delayMs *= 2;
            }
        }
        return action();
    }

    private SqliteConnection OpenConnection(bool readOnly = false)
    {
        if (!readOnly && IsReadOnlyNewerSchema)
        {
            throw new InvalidOperationException(
                $"This notebook uses a newer schema version (v{FileSchemaVersion} > v{CurrentSchemaVersion}) and is open in read-only mode. Please update BetterNotes.");
        }

        return ExecuteWithRetry(() =>
        {
            var conn = new SqliteConnection(readOnly ? _readOnlyConnectionString : _connectionString);
            try
            {
                conn.Open();
                using var pragma = conn.CreateCommand();
                if (readOnly)
                {
                    pragma.CommandText = "PRAGMA temp_store = MEMORY; PRAGMA busy_timeout = 5000;";
                }
                else
                {
                    // Mandatory SQLite pragmas:
                    // Canonical cloud-synced .notes: journal_mode = DELETE + synchronous = FULL (never WAL on OneDrive!)
                    // Local cache DB: journal_mode = WAL + synchronous = NORMAL for fast UI reads/writes
                    string journalMode = _useWalMode ? "WAL" : "DELETE";
                    string syncMode = _useWalMode ? "NORMAL" : "FULL";
                    pragma.CommandText = $"PRAGMA foreign_keys = ON; PRAGMA journal_mode = {journalMode}; PRAGMA synchronous = {syncMode}; PRAGMA temp_store = MEMORY; PRAGMA busy_timeout = 5000;";
                }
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
        // 1. Inspect PRAGMA user_version before mutating an existing database
        if (File.Exists(FilePath) && new FileInfo(FilePath).Length > 0)
        {
            try
            {
                using var roConn = OpenConnection(readOnly: true);
                using var verCmd = roConn.CreateCommand();
                verCmd.CommandText = "PRAGMA user_version;";
                int existingVer = Convert.ToInt32(verCmd.ExecuteScalar() ?? 0);
                FileSchemaVersion = existingVer;
                if (existingVer > CurrentSchemaVersion)
                {
                    // Newer schema from a future version of BetterNotes -> stay strictly read-only!
                    IsReadOnlyNewerSchema = true;
                    return;
                }
            }
            catch { }
        }

        using var conn = OpenConnection();

        // Set auto_vacuum = INCREMENTAL on brand-new databases (must run before creating first table; never run full VACUUM!)
        using (var pcCmd = conn.CreateCommand())
        {
            pcCmd.CommandText = "PRAGMA page_count;";
            long pageCount = Convert.ToInt64(pcCmd.ExecuteScalar() ?? 0);
            if (pageCount == 0)
            {
                using var avCmd = conn.CreateCommand();
                avCmd.CommandText = "PRAGMA auto_vacuum = INCREMENTAL;";
                avCmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS NotebookMeta (
                    Key TEXT PRIMARY KEY,
                    Value TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS Sections (
                    Id TEXT PRIMARY KEY,
                    Name TEXT NOT NULL,
                    ColorHex TEXT NOT NULL,
                    CreatedAtUtc TEXT NOT NULL,
                    SortOrder INTEGER NOT NULL DEFAULT 0,
                    IsDeleted INTEGER NOT NULL DEFAULT 0,
                    DeletedAtTicks INTEGER NOT NULL DEFAULT 0,
                    SyncSeq INTEGER NOT NULL DEFAULT 0,
                    RevCounter INTEGER NOT NULL DEFAULT 0,
                    RevDeviceId TEXT NOT NULL DEFAULT ''
                );

                CREATE TABLE IF NOT EXISTS Pages (
                    Id TEXT PRIMARY KEY,
                    SectionId TEXT NOT NULL,
                    Title TEXT NOT NULL,
                    CreatedAtUtc TEXT NOT NULL,
                    UpdatedAtUtc TEXT NOT NULL,
                    SortOrder INTEGER NOT NULL DEFAULT 0,
                    IndentLevel INTEGER NOT NULL DEFAULT 0,
                    IsDeleted INTEGER NOT NULL DEFAULT 0,
                    DeletedAtTicks INTEGER NOT NULL DEFAULT 0,
                    SyncSeq INTEGER NOT NULL DEFAULT 0,
                    RevCounter INTEGER NOT NULL DEFAULT 0,
                    RevDeviceId TEXT NOT NULL DEFAULT '',
                    FOREIGN KEY (SectionId) REFERENCES Sections(Id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS PageDocuments (
                    PageId TEXT PRIMARY KEY,
                    DataBlob BLOB NOT NULL,
                    UpdatedAtUtc TEXT NOT NULL,
                    IsDeleted INTEGER NOT NULL DEFAULT 0,
                    DeletedAtTicks INTEGER NOT NULL DEFAULT 0,
                    SyncSeq INTEGER NOT NULL DEFAULT 0,
                    RevCounter INTEGER NOT NULL DEFAULT 0,
                    RevDeviceId TEXT NOT NULL DEFAULT '',
                    FOREIGN KEY (PageId) REFERENCES Pages(Id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS EmbeddedPdfs (
                    AssetId TEXT PRIMARY KEY,
                    FileName TEXT NOT NULL,
                    ByteLength INTEGER NOT NULL,
                    DataBlob BLOB,
                    CreatedAtUtc TEXT NOT NULL,
                    IsDeleted INTEGER NOT NULL DEFAULT 0,
                    DeletedAtTicks INTEGER NOT NULL DEFAULT 0,
                    SyncSeq INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS SyncAppliedOps (
                    OpId TEXT PRIMARY KEY,
                    AppliedAtUtc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS _applied_deltas (
                    delta_id TEXT PRIMARY KEY,
                    applied_at INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS SyncState (
                    Key TEXT PRIMARY KEY,
                    IntValue INTEGER NOT NULL DEFAULT 0,
                    TextValue TEXT NOT NULL DEFAULT ''
                );

                CREATE TABLE IF NOT EXISTS SyncObjectVersions (
                    PageId TEXT NOT NULL,
                    ObjectId TEXT NOT NULL,
                    UpdatedTicks INTEGER NOT NULL,
                    DeviceId TEXT NOT NULL,
                    IsDeleted INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (PageId, ObjectId)
                );

                CREATE INDEX IF NOT EXISTS IX_Pages_SectionId ON Pages(SectionId, SortOrder);
                """;
            cmd.ExecuteNonQuery();
        }

        // Seamless in-place schema migration for existing v0/v1 .notes files (adds tombstone + SyncSeq + Lamport columns)
        EnsureColumnExists(conn, "Sections", "IsDeleted", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnExists(conn, "Sections", "DeletedAtTicks", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnExists(conn, "Sections", "SyncSeq", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnExists(conn, "Sections", "RevCounter", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnExists(conn, "Sections", "RevDeviceId", "TEXT NOT NULL DEFAULT ''");

        EnsureColumnExists(conn, "Pages", "IsDeleted", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnExists(conn, "Pages", "DeletedAtTicks", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnExists(conn, "Pages", "SyncSeq", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnExists(conn, "Pages", "RevCounter", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnExists(conn, "Pages", "RevDeviceId", "TEXT NOT NULL DEFAULT ''");

        EnsureColumnExists(conn, "PageDocuments", "IsDeleted", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnExists(conn, "PageDocuments", "DeletedAtTicks", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnExists(conn, "PageDocuments", "SyncSeq", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnExists(conn, "PageDocuments", "RevCounter", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnExists(conn, "PageDocuments", "RevDeviceId", "TEXT NOT NULL DEFAULT ''");

        EnsureColumnExists(conn, "EmbeddedPdfs", "IsDeleted", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnExists(conn, "EmbeddedPdfs", "DeletedAtTicks", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnExists(conn, "EmbeddedPdfs", "SyncSeq", "INTEGER NOT NULL DEFAULT 0");

        using (var idxCmd = conn.CreateCommand())
        {
            idxCmd.CommandText = $"""
                CREATE INDEX IF NOT EXISTS IX_Sections_SyncSeq ON Sections(SyncSeq);
                CREATE INDEX IF NOT EXISTS IX_Pages_SyncSeq ON Pages(SyncSeq);
                CREATE INDEX IF NOT EXISTS IX_PageDocuments_SyncSeq ON PageDocuments(SyncSeq);
                CREATE INDEX IF NOT EXISTS IX_EmbeddedPdfs_SyncSeq ON EmbeddedPdfs(SyncSeq);
                PRAGMA user_version = {CurrentSchemaVersion};
                """;
            idxCmd.ExecuteNonQuery();
        }
        FileSchemaVersion = CurrentSchemaVersion;
    }

    private static void EnsureColumnExists(SqliteConnection conn, string table, string column, string definition)
    {
        using var check = conn.CreateCommand();
        check.CommandText = $"PRAGMA table_info({table});";
        using var r = check.ExecuteReader();
        while (r.Read())
        {
            if (string.Equals(r.GetString(1), column, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }
        r.Close();
        using var alter = conn.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        alter.ExecuteNonQuery();
    }

    public void SaveMetadata(Notebook nb)
    {
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();
        SetMeta(conn, tx, "Id", nb.Id);
        SetMeta(conn, tx, "Name", nb.Name);
        SetMeta(conn, tx, "ColorHex", nb.ColorHex);
        SetMeta(conn, tx, "CreatedAtUtc", nb.CreatedAtUtc.ToString("O"));
        SetMeta(conn, tx, "FormatVersion", "1");
        tx.Commit();
    }

    public void SetExportScope(ExportScope scope)
    {
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();
        SetMeta(conn, tx, "ExportScope", scope.ToString());
        tx.Commit();
    }

    public ExportScope GetExportScope()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Value FROM NotebookMeta WHERE Key = 'ExportScope';";
        var val = cmd.ExecuteScalar() as string;
        if (!string.IsNullOrWhiteSpace(val) && Enum.TryParse<ExportScope>(val, ignoreCase: true, out var parsed))
        {
            return parsed;
        }
        return ExportScope.Notebook;
    }

    private static void SetMeta(SqliteConnection conn, SqliteTransaction tx, string key, string value)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO NotebookMeta (Key, Value) VALUES ($k, $v) ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    public Notebook LoadNotebook()
    {
        using var conn = OpenConnection(readOnly: IsReadOnlyNewerSchema);
        var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Key, Value FROM NotebookMeta;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                meta[reader.GetString(0)] = reader.GetString(1);
            }
        }

        string fallbackName = Path.GetFileNameWithoutExtension(FilePath);
        var nb = new Notebook
        {
            Id = meta.TryGetValue("Id", out var id) && !string.IsNullOrWhiteSpace(id) ? id : Guid.NewGuid().ToString("N"),
            Name = meta.TryGetValue("Name", out var name) && !string.IsNullOrWhiteSpace(name) ? name : fallbackName,
            ColorHex = meta.TryGetValue("ColorHex", out var color) && !string.IsNullOrWhiteSpace(color) ? color : "#3B82F6",
            CreatedAtUtc = meta.TryGetValue("CreatedAtUtc", out var created) && DateTime.TryParse(created, out var dt)
                ? dt.ToUniversalTime()
                : DateTime.UtcNow,
            FilePath = FilePath
        };

        var sectionById = new Dictionary<string, Section>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Id, Name, ColorHex, CreatedAtUtc, SortOrder FROM Sections WHERE IsDeleted = 0 ORDER BY SortOrder, CreatedAtUtc;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var sec = new Section
                {
                    Id = reader.GetString(0),
                    NotebookId = nb.Id,
                    Name = reader.GetString(1),
                    ColorHex = reader.GetString(2),
                    CreatedAtUtc = DateTime.Parse(reader.GetString(3)).ToUniversalTime(),
                    SortOrder = reader.GetInt32(4)
                };
                nb.Sections.Add(sec);
                sectionById[sec.Id] = sec;
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Id, SectionId, Title, CreatedAtUtc, UpdatedAtUtc, SortOrder, IndentLevel FROM Pages WHERE IsDeleted = 0 ORDER BY SortOrder, CreatedAtUtc;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var page = new NotePage
                {
                    Id = reader.GetString(0),
                    SectionId = reader.GetString(1),
                    Title = reader.GetString(2),
                    CreatedAtUtc = DateTime.Parse(reader.GetString(3)).ToUniversalTime(),
                    UpdatedAtUtc = DateTime.Parse(reader.GetString(4)).ToUniversalTime(),
                    SortOrder = reader.GetInt32(5),
                    IndentLevel = reader.GetInt32(6)
                };
                if (sectionById.TryGetValue(page.SectionId, out var sec))
                {
                    sec.Pages.Add(page);
                }
            }
        }

        return nb;
    }

    public Section? LoadSectionById(string sectionId, string notebookId)
    {
        using var conn = OpenConnection(readOnly: IsReadOnlyNewerSchema);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, Name, ColorHex, CreatedAtUtc, SortOrder FROM Sections WHERE Id = $id AND IsDeleted = 0 LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", sectionId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return new Section
        {
            Id = reader.GetString(0),
            NotebookId = notebookId,
            Name = reader.GetString(1),
            ColorHex = reader.GetString(2),
            CreatedAtUtc = DateTime.Parse(reader.GetString(3)).ToUniversalTime(),
            SortOrder = reader.GetInt32(4)
        };
    }

    public NotePage? LoadPageById(string pageId)
    {
        using var conn = OpenConnection(readOnly: IsReadOnlyNewerSchema);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, SectionId, Title, CreatedAtUtc, UpdatedAtUtc, SortOrder, IndentLevel FROM Pages WHERE Id = $id AND IsDeleted = 0 LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", pageId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return new NotePage
        {
            Id = reader.GetString(0),
            SectionId = reader.GetString(1),
            Title = reader.GetString(2),
            CreatedAtUtc = DateTime.Parse(reader.GetString(3)).ToUniversalTime(),
            UpdatedAtUtc = DateTime.Parse(reader.GetString(4)).ToUniversalTime(),
            SortOrder = reader.GetInt32(5),
            IndentLevel = reader.GetInt32(6)
        };
    }

    public Section CreateSection(string notebookId, string name, string colorHex = "#0EA5E9")
    {
        var sec = new Section
        {
            NotebookId = notebookId,
            Name = name,
            ColorHex = colorHex,
            CreatedAtUtc = DateTime.UtcNow
        };
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Sections (Id, Name, ColorHex, CreatedAtUtc, SortOrder)
            VALUES ($id, $name, $color, $created, (SELECT COALESCE(MAX(SortOrder), -1) + 1 FROM Sections));
            """;
        cmd.Parameters.AddWithValue("$id", sec.Id);
        cmd.Parameters.AddWithValue("$name", sec.Name);
        cmd.Parameters.AddWithValue("$color", sec.ColorHex);
        cmd.Parameters.AddWithValue("$created", sec.CreatedAtUtc.ToString("O"));
        cmd.ExecuteNonQuery();
        return sec;
    }

    public void InsertExistingSection(Section sec)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Sections (Id, Name, ColorHex, CreatedAtUtc, SortOrder, IsDeleted, DeletedAtTicks)
            VALUES ($id, $name, $color, $created, $sort, 0, 0)
            ON CONFLICT(Id) DO UPDATE SET
                Name = excluded.Name,
                ColorHex = excluded.ColorHex,
                SortOrder = excluded.SortOrder,
                IsDeleted = 0,
                DeletedAtTicks = 0;
            """;
        cmd.Parameters.AddWithValue("$id", sec.Id);
        cmd.Parameters.AddWithValue("$name", sec.Name);
        cmd.Parameters.AddWithValue("$color", sec.ColorHex);
        cmd.Parameters.AddWithValue("$created", sec.CreatedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$sort", sec.SortOrder);
        cmd.ExecuteNonQuery();
    }

    public void RenameSection(string sectionId, string newName)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Sections SET Name = $name WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$name", newName);
        cmd.Parameters.AddWithValue("$id", sectionId);
        cmd.ExecuteNonQuery();
    }

    public void SetSectionColor(string sectionId, string colorHex)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Sections SET ColorHex = $color WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$color", colorHex);
        cmd.Parameters.AddWithValue("$id", sectionId);
        cmd.ExecuteNonQuery();
    }

    public void SaveNotebookSectionOrder(IReadOnlyList<Section> orderedSections)
    {
        if (orderedSections.Count == 0) return;
        ExecuteWithRetry(() =>
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE Sections SET SortOrder = $sort WHERE Id = $id;";
            var pSort = cmd.Parameters.Add("$sort", SqliteType.Integer);
            var pId = cmd.Parameters.Add("$id", SqliteType.Text);
            for (int i = 0; i < orderedSections.Count; i++)
            {
                orderedSections[i].SortOrder = i;
                pSort.Value = i;
                pId.Value = orderedSections[i].Id;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
            return 0;
        });
    }

    public void DeleteSection(string sectionId)
    {
        // Soft-delete via tombstones so sync never resurrects deleted sections or pages
        long nowTicks = DateTime.UtcNow.Ticks;
        ExecuteWithRetry(() =>
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using (var c1 = conn.CreateCommand())
            {
                c1.Transaction = tx;
                c1.CommandText = "UPDATE PageDocuments SET IsDeleted = 1, DeletedAtTicks = $ts WHERE PageId IN (SELECT Id FROM Pages WHERE SectionId = $id);";
                c1.Parameters.AddWithValue("$ts", nowTicks);
                c1.Parameters.AddWithValue("$id", sectionId);
                c1.ExecuteNonQuery();
            }
            using (var c2 = conn.CreateCommand())
            {
                c2.Transaction = tx;
                c2.CommandText = "UPDATE Pages SET IsDeleted = 1, DeletedAtTicks = $ts WHERE SectionId = $id;";
                c2.Parameters.AddWithValue("$ts", nowTicks);
                c2.Parameters.AddWithValue("$id", sectionId);
                c2.ExecuteNonQuery();
            }
            using (var c3 = conn.CreateCommand())
            {
                c3.Transaction = tx;
                c3.CommandText = "UPDATE Sections SET IsDeleted = 1, DeletedAtTicks = $ts WHERE Id = $id;";
                c3.Parameters.AddWithValue("$ts", nowTicks);
                c3.Parameters.AddWithValue("$id", sectionId);
                c3.ExecuteNonQuery();
            }
            tx.Commit();
            return 0;
        });
    }

    public int GetNextPageSortOrder(string sectionId)
    {
        using var conn = OpenConnection(readOnly: IsReadOnlyNewerSchema);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(SortOrder), -1) + 1 FROM Pages WHERE SectionId = $secId AND IsDeleted = 0;";
        cmd.Parameters.AddWithValue("$secId", sectionId);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public NotePage CreatePage(string sectionId, string title = "Untitled page", int indentLevel = 0)
    {
        var now = DateTime.UtcNow;
        int clampedIndent = Math.Clamp(indentLevel, 0, 2);
        var page = new NotePage
        {
            SectionId = sectionId,
            Title = title,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            IndentLevel = clampedIndent
        };
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Pages (Id, SectionId, Title, CreatedAtUtc, UpdatedAtUtc, SortOrder, IndentLevel)
            VALUES ($id, $secId, $title, $created, $updated,
                    (SELECT COALESCE(MAX(SortOrder), -1) + 1 FROM Pages WHERE SectionId = $secId), $indent);
            SELECT SortOrder FROM Pages WHERE Id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", page.Id);
        cmd.Parameters.AddWithValue("$secId", page.SectionId);
        cmd.Parameters.AddWithValue("$title", page.Title);
        cmd.Parameters.AddWithValue("$created", page.CreatedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$updated", page.UpdatedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$indent", clampedIndent);
        page.SortOrder = Convert.ToInt32(cmd.ExecuteScalar());
        return page;
    }

    public NotePage CreatePageWithDocument(string sectionId, string title, PageDocument doc, int indentLevel = 0)
    {
        var now = DateTime.UtcNow;
        int clampedIndent = Math.Clamp(indentLevel, 0, 2);
        var page = new NotePage
        {
            SectionId = sectionId,
            Title = title,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            IndentLevel = clampedIndent
        };
        doc.PageId = page.Id;
        byte[] compressed = CompressDocument(doc);
        string nowIso = now.ToString("O");

        ExecuteWithRetry(() =>
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO Pages (Id, SectionId, Title, CreatedAtUtc, UpdatedAtUtc, SortOrder, IndentLevel)
                    VALUES ($id, $secId, $title, $created, $updated,
                            (SELECT COALESCE(MAX(SortOrder), -1) + 1 FROM Pages WHERE SectionId = $secId), $indent);
                    SELECT SortOrder FROM Pages WHERE Id = $id;
                    """;
                cmd.Parameters.AddWithValue("$id", page.Id);
                cmd.Parameters.AddWithValue("$secId", page.SectionId);
                cmd.Parameters.AddWithValue("$title", page.Title);
                cmd.Parameters.AddWithValue("$created", nowIso);
                cmd.Parameters.AddWithValue("$updated", nowIso);
                cmd.Parameters.AddWithValue("$indent", clampedIndent);
                page.SortOrder = Convert.ToInt32(cmd.ExecuteScalar());
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO PageDocuments (PageId, DataBlob, UpdatedAtUtc)
                    VALUES ($id, $blob, $updated);
                    """;
                cmd.Parameters.AddWithValue("$id", page.Id);
                cmd.Parameters.AddWithValue("$blob", compressed);
                cmd.Parameters.AddWithValue("$updated", nowIso);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
            return 0;
        });

        return page;
    }

    public void MovePagesToSectionFast(IReadOnlyList<NotePage> pages)
    {
        if (pages.Count == 0) return;
        string nowIso = DateTime.UtcNow.ToString("O");
        ExecuteWithRetry(() =>
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE Pages
                SET SectionId = $secId,
                    SortOrder = $sort,
                    IndentLevel = $indent,
                    UpdatedAtUtc = $updated
                WHERE Id = $id;
                """;
            var pSec = cmd.Parameters.Add("$secId", SqliteType.Text);
            var pSort = cmd.Parameters.Add("$sort", SqliteType.Integer);
            var pIndent = cmd.Parameters.Add("$indent", SqliteType.Integer);
            var pUpdated = cmd.Parameters.Add("$updated", SqliteType.Text);
            var pId = cmd.Parameters.Add("$id", SqliteType.Text);
            pUpdated.Value = nowIso;

            for (int i = 0; i < pages.Count; i++)
            {
                var p = pages[i];
                p.UpdatedAtUtc = DateTime.UtcNow;
                pSec.Value = p.SectionId;
                pSort.Value = p.SortOrder;
                pIndent.Value = Math.Clamp(p.IndentLevel, 0, 2);
                pId.Value = p.Id;
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
            return 0;
        });
    }

    public void InsertExistingPageWithDocument(NotePage page, PageDocument doc)
    {
        byte[] compressed = CompressDocument(doc);
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO Pages (Id, SectionId, Title, CreatedAtUtc, UpdatedAtUtc, SortOrder, IndentLevel, IsDeleted, DeletedAtTicks)
                VALUES ($id, $secId, $title, $created, $updated, $sort, $indent, 0, 0)
                ON CONFLICT(Id) DO UPDATE SET
                    SectionId = excluded.SectionId,
                    Title = excluded.Title,
                    UpdatedAtUtc = excluded.UpdatedAtUtc,
                    SortOrder = excluded.SortOrder,
                    IndentLevel = excluded.IndentLevel,
                    IsDeleted = 0,
                    DeletedAtTicks = 0;
                """;
            cmd.Parameters.AddWithValue("$id", page.Id);
            cmd.Parameters.AddWithValue("$secId", page.SectionId);
            cmd.Parameters.AddWithValue("$title", page.Title);
            cmd.Parameters.AddWithValue("$created", page.CreatedAtUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$updated", page.UpdatedAtUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$sort", page.SortOrder);
            cmd.Parameters.AddWithValue("$indent", Math.Clamp(page.IndentLevel, 0, 2));
            cmd.ExecuteNonQuery();
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO PageDocuments (PageId, DataBlob, UpdatedAtUtc, IsDeleted, DeletedAtTicks)
                VALUES ($id, $blob, $updated, 0, 0)
                ON CONFLICT(PageId) DO UPDATE SET DataBlob = excluded.DataBlob, UpdatedAtUtc = excluded.UpdatedAtUtc, IsDeleted = 0, DeletedAtTicks = 0;
                """;
            cmd.Parameters.AddWithValue("$id", page.Id);
            cmd.Parameters.AddWithValue("$blob", compressed);
            cmd.Parameters.AddWithValue("$updated", page.UpdatedAtUtc.ToString("O"));
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public void RenamePage(string pageId, string newTitle)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Pages SET Title = $title, UpdatedAtUtc = $updated WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$title", newTitle);
        cmd.Parameters.AddWithValue("$updated", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$id", pageId);
        cmd.ExecuteNonQuery();
    }

    public void SetPageIndentLevel(string pageId, int indentLevel)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Pages SET IndentLevel = $indent WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$indent", Math.Clamp(indentLevel, 0, 2));
        cmd.Parameters.AddWithValue("$id", pageId);
        cmd.ExecuteNonQuery();
    }

    public void SaveSectionPageOrder(IReadOnlyList<NotePage> orderedPages)
    {
        if (orderedPages.Count == 0) return;
        ExecuteWithRetry(() =>
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE Pages SET SortOrder = $sort, IndentLevel = $indent WHERE Id = $id;";
            var pSort = cmd.Parameters.Add("$sort", SqliteType.Integer);
            var pIndent = cmd.Parameters.Add("$indent", SqliteType.Integer);
            var pId = cmd.Parameters.Add("$id", SqliteType.Text);
            for (int i = 0; i < orderedPages.Count; i++)
            {
                var p = orderedPages[i];
                p.SortOrder = i;
                pSort.Value = i;
                pIndent.Value = Math.Clamp(p.IndentLevel, 0, 2);
                pId.Value = p.Id;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
            return 0;
        });
    }

    public void DeletePage(string pageId) => DeletePages([pageId]);

    public void DeletePages(IReadOnlyList<string> pageIds)
    {
        if (pageIds.Count == 0) return;
        long nowTicks = DateTime.UtcNow.Ticks;
        ExecuteWithRetry(() =>
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using var cmdPages = conn.CreateCommand();
            cmdPages.Transaction = tx;
            cmdPages.CommandText = "UPDATE Pages SET IsDeleted = 1, DeletedAtTicks = $ts WHERE Id = $id;";
            var pTs1 = cmdPages.Parameters.Add("$ts", SqliteType.Integer);
            var pId1 = cmdPages.Parameters.Add("$id", SqliteType.Text);
            pTs1.Value = nowTicks;

            using var cmdDocs = conn.CreateCommand();
            cmdDocs.Transaction = tx;
            cmdDocs.CommandText = "UPDATE PageDocuments SET IsDeleted = 1, DeletedAtTicks = $ts WHERE PageId = $id;";
            var pTs2 = cmdDocs.Parameters.Add("$ts", SqliteType.Integer);
            var pId2 = cmdDocs.Parameters.Add("$id", SqliteType.Text);
            pTs2.Value = nowTicks;

            for (int i = 0; i < pageIds.Count; i++)
            {
                pId1.Value = pageIds[i];
                cmdPages.ExecuteNonQuery();
                pId2.Value = pageIds[i];
                cmdDocs.ExecuteNonQuery();
            }
            tx.Commit();
            return 0;
        });
    }

    public bool HasAnyEmbeddedPdfs()
    {
        using var conn = OpenConnection(readOnly: IsReadOnlyNewerSchema);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM EmbeddedPdfs WHERE IsDeleted = 0 AND DataBlob IS NOT NULL AND length(DataBlob) > 0 LIMIT 1;";
        return cmd.ExecuteScalar() != null;
    }

    public bool PagesReferenceAnyEmbeddedAsset(IReadOnlyList<string> pageIds)
    {
        if (pageIds.Count == 0) return false;
        using var conn = OpenConnection();
        using (var hasAssets = conn.CreateCommand())
        {
            hasAssets.CommandText = "SELECT 1 FROM EmbeddedPdfs LIMIT 1;";
            if (hasAssets.ExecuteScalar() == null) return false;
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DataBlob FROM PageDocuments WHERE PageId = $id;";
        var pId = cmd.Parameters.Add("$id", SqliteType.Text);
        for (int i = 0; i < pageIds.Count; i++)
        {
            pId.Value = pageIds[i];
            if (cmd.ExecuteScalar() is byte[] bytes && bytes.Length > 0)
            {
                string json = DecompressToJson(bytes);
                if (json.Contains("embeddedAssetId", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }

    public PageDocument LoadPageDocument(string pageId)
    {
        using var conn = OpenConnection(readOnly: IsReadOnlyNewerSchema);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DataBlob FROM PageDocuments WHERE PageId = $id AND IsDeleted = 0;";
        cmd.Parameters.AddWithValue("$id", pageId);
        var raw = cmd.ExecuteScalar();
        if (raw is not byte[] bytes || bytes.Length == 0)
        {
            return new PageDocument { PageId = pageId };
        }

        var doc = DecompressDocument(bytes, pageId);
        doc.PageId = pageId;
        foreach (var s in doc.Strokes) s.MarkBoundsDirty();
        return doc;
    }

    public void SavePageDocument(PageDocument document)
    {
        if (string.IsNullOrWhiteSpace(document.PageId)) return;

        byte[] compressed = CompressDocument(document);
        string now = DateTime.UtcNow.ToString("O");

        ExecuteWithRetry(() =>
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            using (var existsCmd = conn.CreateCommand())
            {
                existsCmd.Transaction = tx;
                existsCmd.CommandText = "SELECT 1 FROM Pages WHERE Id = $id;";
                existsCmd.Parameters.AddWithValue("$id", document.PageId);
                if (existsCmd.ExecuteScalar() == null)
                {
                    tx.Rollback();
                    return 0;
                }
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO PageDocuments (PageId, DataBlob, UpdatedAtUtc)
                    VALUES ($id, $blob, $updated)
                    ON CONFLICT(PageId) DO UPDATE SET DataBlob = excluded.DataBlob, UpdatedAtUtc = excluded.UpdatedAtUtc;
                    """;
                cmd.Parameters.AddWithValue("$id", document.PageId);
                cmd.Parameters.AddWithValue("$blob", compressed);
                cmd.Parameters.AddWithValue("$updated", now);
                cmd.ExecuteNonQuery();
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE Pages SET UpdatedAtUtc = $updated WHERE Id = $id;";
                cmd.Parameters.AddWithValue("$updated", now);
                cmd.Parameters.AddWithValue("$id", document.PageId);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
            return 0;
        });
    }

    // ==================== STREAMING EMBEDDED PDF ASSETS ====================

    /// <summary>
    /// Streams a PDF file directly into this .notes SQLite container in 64 KB chunks
    /// (deduplicated by SHA-256), using constant low RAM even for 1000+ page / 200 MB PDFs.
    /// </summary>
    public string EmbedPdfFromFile(string sourceFilePath, string? hintPageId = null) => EmbedPdfFromFileCore(sourceFilePath);

    private string EmbedPdfFromFileCore(string sourceFilePath)
    {
        const int bufferSize = 64 * 1024;
        string sha256Hex;
        long byteLength;

        using (var fs = new FileStream(sourceFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize))
        {
            byteLength = fs.Length;
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buf = new byte[bufferSize];
            int read;
            while ((read = fs.Read(buf, 0, buf.Length)) > 0)
            {
                hasher.AppendData(buf, 0, read);
            }
            sha256Hex = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        }

        string fileName = Path.GetFileName(sourceFilePath);

        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();

        using (var checkCmd = conn.CreateCommand())
        {
            checkCmd.Transaction = tx;
            checkCmd.CommandText = "SELECT 1 FROM EmbeddedPdfs WHERE AssetId = $id;";
            checkCmd.Parameters.AddWithValue("$id", sha256Hex);
            if (checkCmd.ExecuteScalar() != null)
            {
                tx.Commit();
                return sha256Hex;
            }
        }

        long rowid;
        using (var insCmd = conn.CreateCommand())
        {
            insCmd.Transaction = tx;
            insCmd.CommandText = """
                INSERT INTO EmbeddedPdfs (AssetId, FileName, ByteLength, DataBlob, CreatedAtUtc)
                VALUES ($id, $name, $len, ZEROBLOB($len), $created);
                SELECT last_insert_rowid();
                """;
            insCmd.Parameters.AddWithValue("$id", sha256Hex);
            insCmd.Parameters.AddWithValue("$name", fileName);
            insCmd.Parameters.AddWithValue("$len", byteLength);
            insCmd.Parameters.AddWithValue("$created", DateTime.UtcNow.ToString("O"));
            rowid = Convert.ToInt64(insCmd.ExecuteScalar());
        }

        if (byteLength > 0)
        {
            using var blob = new SqliteBlob(conn, "EmbeddedPdfs", "DataBlob", rowid, readOnly: false);
            using var fs = new FileStream(sourceFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize);
            fs.CopyTo(blob, bufferSize);
        }

        tx.Commit();
        return sha256Hex;
    }

    public string EmbedBytes(byte[] data, string fileName, string? hintPageId = null) => EmbedBytesCore(data, fileName);

    private string EmbedBytesCore(byte[] data, string fileName)
    {
        string sha256Hex = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();

        using (var checkCmd = conn.CreateCommand())
        {
            checkCmd.Transaction = tx;
            checkCmd.CommandText = "SELECT 1 FROM EmbeddedPdfs WHERE AssetId = $id;";
            checkCmd.Parameters.AddWithValue("$id", sha256Hex);
            if (checkCmd.ExecuteScalar() != null)
            {
                tx.Commit();
                return sha256Hex;
            }
        }

        using (var insCmd = conn.CreateCommand())
        {
            insCmd.Transaction = tx;
            insCmd.CommandText = """
                INSERT INTO EmbeddedPdfs (AssetId, FileName, ByteLength, DataBlob, CreatedAtUtc)
                VALUES ($id, $name, $len, $blob, $created);
                """;
            insCmd.Parameters.AddWithValue("$id", sha256Hex);
            insCmd.Parameters.AddWithValue("$name", string.IsNullOrWhiteSpace(fileName) ? "asset.bin" : fileName);
            insCmd.Parameters.AddWithValue("$len", (long)data.Length);
            insCmd.Parameters.AddWithValue("$blob", data);
            insCmd.Parameters.AddWithValue("$created", DateTime.UtcNow.ToString("O"));
            insCmd.ExecuteNonQuery();
        }

        tx.Commit();
        return sha256Hex;
    }

    public byte[]? TryReadEmbeddedBytes(string assetId, string? hintPageId = null)
    {
        if (string.IsNullOrWhiteSpace(assetId)) return null;
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DataBlob FROM EmbeddedPdfs WHERE AssetId = $id AND IsDeleted = 0 AND DataBlob IS NOT NULL AND length(DataBlob) > 0;";
        cmd.Parameters.AddWithValue("$id", assetId);
        return cmd.ExecuteScalar() as byte[];
    }

    public bool HasEmbeddedPdf(string assetId, string? hintPageId = null)
    {
        if (string.IsNullOrWhiteSpace(assetId)) return false;
        using var conn = OpenConnection(readOnly: IsReadOnlyNewerSchema);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM EmbeddedPdfs WHERE AssetId = $id AND IsDeleted = 0 AND DataBlob IS NOT NULL AND length(DataBlob) > 0;";
        cmd.Parameters.AddWithValue("$id", assetId);
        return cmd.ExecuteScalar() != null;
    }

    /// <summary>
    /// Streams an embedded PDF out of this .notes file to a local cache file in 64 KB chunks.
    /// Skips extraction immediately if the cache file already exists with the exact expected byte size.
    /// </summary>
    public bool TryExtractEmbeddedPdfToFile(string assetId, string destinationFilePath, string? hintPageId = null)
    {
        if (string.IsNullOrWhiteSpace(assetId)) return false;

        using var conn = OpenConnection();
        long rowid;
        long byteLength;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT rowid, ByteLength FROM EmbeddedPdfs WHERE AssetId = $id;";
            cmd.Parameters.AddWithValue("$id", assetId);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
            {
                return false;
            }
            rowid = reader.GetInt64(0);
            byteLength = reader.GetInt64(1);
        }

        if (File.Exists(destinationFilePath))
        {
            try
            {
                if (new FileInfo(destinationFilePath).Length == byteLength)
                {
                    return true;
                }
            }
            catch { }
        }

        string? dir = Path.GetDirectoryName(destinationFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = $"{destinationFilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            const int bufferSize = 64 * 1024;
            using (var blob = new SqliteBlob(conn, "EmbeddedPdfs", "DataBlob", rowid, readOnly: true))
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize))
            {
                blob.CopyTo(fs, bufferSize);
            }

            try
            {
                File.Move(tempPath, destinationFilePath, overwrite: true);
            }
            catch (IOException)
            {
                // Another thread/instance may have already populated or opened the identical cache file
                if (File.Exists(destinationFilePath) && new FileInfo(destinationFilePath).Length == byteLength)
                {
                    try { File.Delete(tempPath); } catch { }
                    return true;
                }
                throw;
            }

            return true;
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    /// <summary>
    /// Streams an embedded PDF directly from this .notes file into another .notes file (e.g. cross-notebook Move/Copy)
    /// without buffering the PDF in RAM.
    /// </summary>
    public bool CopyEmbeddedPdfTo(string assetId, INotebookStore targetStore, string? sourceHintPageId = null, string? targetHintPageId = null)
    {
        if (string.IsNullOrWhiteSpace(assetId)) return false;
        if (ReferenceEquals(this, targetStore) || targetStore.HasEmbeddedPdf(assetId, targetHintPageId)) return true;

        if (targetStore is NotebookFileStore targetFileStore)
        {
            return CopyEmbeddedPdfToFileStore(assetId, targetFileStore);
        }

        if (targetStore is SplitNotebookStore targetSplitStore)
        {
            return targetSplitStore.ReceiveCopiedAssetFrom(this, assetId, targetHintPageId);
        }

        var bytes = TryReadEmbeddedBytes(assetId);
        if (bytes == null) return false;
        string fileName = GetEmbeddedAssetFileName(assetId) ?? "asset.bin";
        targetStore.StoreEmbeddedAsset(assetId, fileName, bytes, targetHintPageId);
        return true;
    }

    public bool CopyEmbeddedPdfTo(string assetId, NotebookFileStore targetStore) => CopyEmbeddedPdfToFileStore(assetId, targetStore);

    private bool CopyEmbeddedPdfToFileStore(string assetId, NotebookFileStore targetStore)
    {
        if (string.IsNullOrWhiteSpace(assetId)) return false;
        if (ReferenceEquals(this, targetStore) || targetStore.HasEmbeddedPdf(assetId)) return true;

        using var srcConn = OpenConnection();
        long srcRowId;
        string fileName;
        long byteLength;
        string createdAt;
        using (var cmd = srcConn.CreateCommand())
        {
            cmd.CommandText = "SELECT rowid, FileName, ByteLength, CreatedAtUtc FROM EmbeddedPdfs WHERE AssetId = $id;";
            cmd.Parameters.AddWithValue("$id", assetId);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
            {
                return false;
            }
            srcRowId = reader.GetInt64(0);
            fileName = reader.GetString(1);
            byteLength = reader.GetInt64(2);
            createdAt = reader.GetString(3);
        }

        using var dstConn = targetStore.OpenConnection();
        using var tx = dstConn.BeginTransaction();

        long dstRowId;
        using (var ins = dstConn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT OR IGNORE INTO EmbeddedPdfs (AssetId, FileName, ByteLength, DataBlob, CreatedAtUtc)
                VALUES ($id, $name, $len, ZEROBLOB($len), $created);
                SELECT rowid FROM EmbeddedPdfs WHERE AssetId = $id;
                """;
            ins.Parameters.AddWithValue("$id", assetId);
            ins.Parameters.AddWithValue("$name", fileName);
            ins.Parameters.AddWithValue("$len", byteLength);
            ins.Parameters.AddWithValue("$created", createdAt);
            dstRowId = Convert.ToInt64(ins.ExecuteScalar());
        }

        if (byteLength > 0)
        {
            const int bufferSize = 64 * 1024;
            using var srcBlob = new SqliteBlob(srcConn, "EmbeddedPdfs", "DataBlob", srcRowId, readOnly: true);
            using var dstBlob = new SqliteBlob(dstConn, "EmbeddedPdfs", "DataBlob", dstRowId, readOnly: false);
            srcBlob.CopyTo(dstBlob, bufferSize);
        }

        tx.Commit();
        return true;
    }

    /// <summary>
    /// Reclaims embedded PDF/image blobs no longer referenced by any active page via tombstones
    /// (immediately nulling/clearing DataBlob so tombstones remain ~50 bytes) + incremental_vacuum.
    /// NEVER runs full VACUUM so OneDrive block-level differential sync is preserved!
    /// </summary>
    public int PruneUnreferencedEmbeddedPdfs(bool runVacuum = true)
    {
        using var conn = OpenConnection();

        var existingAssets = new List<(string AssetId, long ByteLength)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT AssetId, ByteLength FROM EmbeddedPdfs WHERE IsDeleted = 0;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                existingAssets.Add((reader.GetString(0), reader.IsDBNull(1) ? 0L : reader.GetInt64(1)));
            }
        }

        if (existingAssets.Count == 0)
        {
            return 0;
        }

        var referencedAssets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT PageId, DataBlob FROM PageDocuments WHERE IsDeleted = 0;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (reader.GetValue(1) is byte[] bytes && bytes.Length > 0)
                {
                    string json = DecompressToJson(bytes);
                    if (!json.Contains("embeddedAssetId", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    var doc = JsonSerializer.Deserialize<PageDocument>(json, JsonOptions);
                    if (doc == null) continue;
                    foreach (var pdf in doc.PdfPlacements)
                    {
                        if (!string.IsNullOrWhiteSpace(pdf.EmbeddedAssetId))
                        {
                            referencedAssets.Add(pdf.EmbeddedAssetId);
                        }
                    }
                    foreach (var img in doc.Images)
                    {
                        if (!string.IsNullOrWhiteSpace(img.EmbeddedAssetId))
                        {
                            referencedAssets.Add(img.EmbeddedAssetId);
                        }
                    }
                    foreach (var media in doc.MediaItems)
                    {
                        if (!string.IsNullOrWhiteSpace(media.EmbeddedAssetId))
                        {
                            referencedAssets.Add(media.EmbeddedAssetId);
                        }
                    }
                }
            }
        }

        int removed = 0;
        long nowTicks = DateTime.UtcNow.Ticks;
        using (var tx = conn.BeginTransaction())
        {
            foreach (var (assetId, _) in existingAssets)
            {
                if (!referencedAssets.Contains(assetId))
                {
                    if (ReclaimEmbeddedBlobInternal(conn, tx, assetId, nowTicks) > 0)
                    {
                        removed++;
                    }
                }
            }
            tx.Commit();
        }

        // Use incremental_vacuum (NEVER full VACUUM!) so SQLite byte offsets stay intact for OneDrive differential sync
        if (runVacuum && removed > 0)
        {
            try
            {
                using var vac = conn.CreateCommand();
                vac.CommandText = "PRAGMA incremental_vacuum(100);";
                vac.ExecuteNonQuery();
            }
            catch { }
        }

        return removed;
    }

    private static int ReclaimEmbeddedBlobInternal(SqliteConnection conn, SqliteTransaction tx, string assetId, long deletedAtTicks, long syncSeq = 0)
    {
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = syncSeq > 0
                ? "UPDATE EmbeddedPdfs SET DataBlob = NULL, ByteLength = 0, IsDeleted = 1, DeletedAtTicks = $ts, SyncSeq = $seq WHERE AssetId = $id;"
                : "UPDATE EmbeddedPdfs SET DataBlob = NULL, ByteLength = 0, IsDeleted = 1, DeletedAtTicks = $ts WHERE AssetId = $id;";
            cmd.Parameters.AddWithValue("$ts", deletedAtTicks);
            cmd.Parameters.AddWithValue("$id", assetId);
            if (syncSeq > 0) cmd.Parameters.AddWithValue("$seq", syncSeq);
            return cmd.ExecuteNonQuery();
        }
        catch (SqliteException)
        {
            // Fallback for migrated legacy v1 .notes files where DataBlob had a NOT NULL constraint
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = syncSeq > 0
                ? "UPDATE EmbeddedPdfs SET DataBlob = zeroblob(0), ByteLength = 0, IsDeleted = 1, DeletedAtTicks = $ts, SyncSeq = $seq WHERE AssetId = $id;"
                : "UPDATE EmbeddedPdfs SET DataBlob = zeroblob(0), ByteLength = 0, IsDeleted = 1, DeletedAtTicks = $ts WHERE AssetId = $id;";
            cmd.Parameters.AddWithValue("$ts", deletedAtTicks);
            cmd.Parameters.AddWithValue("$id", assetId);
            if (syncSeq > 0) cmd.Parameters.AddWithValue("$seq", syncSeq);
            return cmd.ExecuteNonQuery();
        }
    }

    public static byte[] CompressDocument(PageDocument document)
    {
        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            gz.Write(utf8, 0, utf8.Length);
        }
        return ms.ToArray();
    }

    public static string DecompressToJson(byte[] blob)
    {
        // Detect GZip magic bytes 0x1F 0x8B
        if (blob.Length >= 2 && blob[0] == 0x1F && blob[1] == 0x8B)
        {
            using var input = new MemoryStream(blob);
            using var gz = new GZipStream(input, CompressionMode.Decompress);
            using var sr = new StreamReader(gz, Encoding.UTF8);
            return sr.ReadToEnd();
        }
        return Encoding.UTF8.GetString(blob);
    }

    public static PageDocument DecompressDocument(byte[] blob, string pageId)
    {
        string json = DecompressToJson(blob);
        return JsonSerializer.Deserialize<PageDocument>(json, JsonOptions) ?? new PageDocument { PageId = pageId };
    }

    public static string BuildSafeNotesFilePath(string folderPath, string notebookName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(notebookName.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        if (string.IsNullOrWhiteSpace(cleaned)) cleaned = "Notebook";
        string basePath = Path.Combine(folderPath, $"{cleaned}.notes");
        if (!File.Exists(basePath)) return basePath;

        for (int i = 2; i < 1000; i++)
        {
            string candidate = Path.Combine(folderPath, $"{cleaned} ({i}).notes");
            if (!File.Exists(candidate)) return candidate;
        }
        return Path.Combine(folderPath, $"{cleaned}-{Guid.NewGuid():N}.notes");
    }

    // ==================== MULTI-USER SYNC STORAGE HELPERS ====================

    /// <summary>
    /// Reads only the Notebook Id from an existing .notes SQLite file in strict ReadOnly mode
    /// without modifying or creating the file (used to safely verify OneDrive conflict copies).
    /// </summary>
    public static string? TryReadNotebookIdReadOnly(string notesFilePath)
    {
        if (string.IsNullOrWhiteSpace(notesFilePath) || !File.Exists(notesFilePath))
        {
            return null;
        }

        if (SplitNotebookStore.IsSplitManifestFile(notesFilePath))
        {
            return SplitNotebookStore.TryReadNotebookIdReadOnly(notesFilePath);
        }

        try
        {
            var cs = new SqliteConnectionStringBuilder
            {
                DataSource = notesFilePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString();

            using var conn = new SqliteConnection(cs);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Value FROM NotebookMeta WHERE Key = 'Id' LIMIT 1;";
            return cmd.ExecuteScalar() as string;
        }
        catch
        {
            return null;
        }
    }

    public List<(string AssetId, string FileName)> ListEmbeddedAssetHeaders()
    {
        var list = new List<(string, string)>();
        using var conn = OpenConnection(readOnly: IsReadOnlyNewerSchema);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT AssetId, FileName FROM EmbeddedPdfs WHERE IsDeleted = 0 AND DataBlob IS NOT NULL AND length(DataBlob) > 0;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add((reader.GetString(0), reader.GetString(1)));
        }
        return list;
    }

    public List<(string AssetId, string FileName, byte[] Bytes)> ReadAllEmbeddedAssets()
    {
        var list = new List<(string, string, byte[])>();
        using var conn = OpenConnection(readOnly: IsReadOnlyNewerSchema);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT AssetId, FileName, DataBlob FROM EmbeddedPdfs WHERE IsDeleted = 0 AND DataBlob IS NOT NULL AND length(DataBlob) > 0;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string id = reader.GetString(0);
            string name = reader.GetString(1);
            if (reader.GetValue(2) is byte[] bytes && bytes.Length > 0)
            {
                list.Add((id, name, bytes));
            }
        }
        return list;
    }

    public string? GetEmbeddedAssetFileName(string assetId, string? hintPageId = null)
    {
        using var conn = OpenConnection(readOnly: IsReadOnlyNewerSchema);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT FileName FROM EmbeddedPdfs WHERE AssetId = $id AND IsDeleted = 0 LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", assetId);
        return cmd.ExecuteScalar() as string;
    }

    public void StoreEmbeddedAsset(string assetId, string fileName, byte[] bytes, string? hintPageId = null)
    {
        if (string.IsNullOrWhiteSpace(assetId) || bytes.Length == 0) return;
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO EmbeddedPdfs (AssetId, FileName, ByteLength, DataBlob, CreatedAtUtc, IsDeleted, DeletedAtTicks)
            VALUES ($id, $name, $len, $blob, $created, 0, 0)
            ON CONFLICT(AssetId) DO UPDATE SET
                FileName = excluded.FileName,
                ByteLength = excluded.ByteLength,
                DataBlob = excluded.DataBlob,
                IsDeleted = 0,
                DeletedAtTicks = 0;
            """;
        cmd.Parameters.AddWithValue("$id", assetId);
        cmd.Parameters.AddWithValue("$name", string.IsNullOrWhiteSpace(fileName) ? "asset.bin" : fileName);
        cmd.Parameters.AddWithValue("$len", bytes.Length);
        cmd.Parameters.AddWithValue("$blob", bytes);
        cmd.Parameters.AddWithValue("$created", DateTime.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    public void UpsertSection(Section sec)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Sections (Id, Name, ColorHex, CreatedAtUtc, SortOrder, IsDeleted, DeletedAtTicks)
            VALUES ($id, $name, $color, $created, $sort, 0, 0)
            ON CONFLICT(Id) DO UPDATE SET
                Name = excluded.Name,
                ColorHex = excluded.ColorHex,
                SortOrder = excluded.SortOrder,
                IsDeleted = 0,
                DeletedAtTicks = 0;
            """;
        cmd.Parameters.AddWithValue("$id", sec.Id);
        cmd.Parameters.AddWithValue("$name", sec.Name);
        cmd.Parameters.AddWithValue("$color", sec.ColorHex);
        cmd.Parameters.AddWithValue("$created", sec.CreatedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$sort", sec.SortOrder);
        cmd.ExecuteNonQuery();
    }

    public void UpsertPageMetadata(NotePage page)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Pages (Id, SectionId, Title, CreatedAtUtc, UpdatedAtUtc, SortOrder, IndentLevel, IsDeleted, DeletedAtTicks)
            VALUES ($id, $secId, $title, $created, $updated, $sort, $indent, 0, 0)
            ON CONFLICT(Id) DO UPDATE SET
                SectionId = excluded.SectionId,
                Title = excluded.Title,
                UpdatedAtUtc = excluded.UpdatedAtUtc,
                SortOrder = excluded.SortOrder,
                IndentLevel = excluded.IndentLevel,
                IsDeleted = 0,
                DeletedAtTicks = 0;
            """;
        cmd.Parameters.AddWithValue("$id", page.Id);
        cmd.Parameters.AddWithValue("$secId", page.SectionId);
        cmd.Parameters.AddWithValue("$title", page.Title);
        cmd.Parameters.AddWithValue("$created", page.CreatedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$updated", page.UpdatedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$sort", page.SortOrder);
        cmd.Parameters.AddWithValue("$indent", page.IndentLevel);
        cmd.ExecuteNonQuery();
    }

    public bool IsSyncOpApplied(string opId)
    {
        using var conn = OpenConnection(readOnly: IsReadOnlyNewerSchema);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM _applied_deltas WHERE delta_id = $id UNION ALL SELECT 1 FROM SyncAppliedOps WHERE OpId = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", opId);
        return cmd.ExecuteScalar() != null;
    }

    public void MarkSyncOpApplied(string opId)
    {
        long nowTicks = DateTime.UtcNow.Ticks;
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();
        using (var c1 = conn.CreateCommand())
        {
            c1.Transaction = tx;
            c1.CommandText = "INSERT OR IGNORE INTO _applied_deltas (delta_id, applied_at) VALUES ($id, $ts);";
            c1.Parameters.AddWithValue("$id", opId);
            c1.Parameters.AddWithValue("$ts", nowTicks);
            c1.ExecuteNonQuery();
        }
        using (var c2 = conn.CreateCommand())
        {
            c2.Transaction = tx;
            c2.CommandText = "INSERT OR IGNORE INTO SyncAppliedOps (OpId, AppliedAtUtc) VALUES ($id, $ts);";
            c2.Parameters.AddWithValue("$id", opId);
            c2.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("O"));
            c2.ExecuteNonQuery();
        }
        tx.Commit();
    }

    // ==================== CLOUD SYNC v2: CHANGE COUNTER, IN-PLACE COMPACTION & ATTACH CATCH-UP ====================

    /// <summary>
    /// Reads SQLite's 4-byte big-endian file change counter at byte offset 24 WITHOUT opening SQLite
    /// or locking the file (<see cref="FileShare.ReadWrite"/>). Completes in &lt; 0.05 ms.
    /// </summary>
    public static uint? ReadSqliteFileChangeCounter(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;
        try
        {
            return ExecuteWithRetry<uint?>(() =>
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (fs.Length < 28) return null;
                fs.Seek(24, SeekOrigin.Begin);
                Span<byte> buf = stackalloc byte[4];
                int read = fs.Read(buf);
                return read == 4 ? BinaryPrimitives.ReadUInt32BigEndian(buf) : null;
            });
        }
        catch
        {
            return null;
        }
    }

    public long GetSyncStateInt(string key, long defaultValue = 0)
    {
        using var conn = OpenConnection(readOnly: IsReadOnlyNewerSchema);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT IntValue FROM SyncState WHERE Key = $k LIMIT 1;";
        cmd.Parameters.AddWithValue("$k", key);
        var val = cmd.ExecuteScalar();
        return val is long l ? l : defaultValue;
    }

    public void SetSyncStateInt(string key, long value)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO SyncState (Key, IntValue) VALUES ($k, $v) ON CONFLICT(Key) DO UPDATE SET IntValue = excluded.IntValue;";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    public long NextLamportRevision()
    {
        return ExecuteWithRetry(() =>
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            long cur = 0;
            using (var sel = conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = "SELECT IntValue FROM SyncState WHERE Key = 'lamport_counter' LIMIT 1;";
                var v = sel.ExecuteScalar();
                if (v is long l) cur = l;
            }
            long next = cur + 1;
            using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = "INSERT INTO SyncState (Key, IntValue) VALUES ('lamport_counter', $v) ON CONFLICT(Key) DO UPDATE SET IntValue = excluded.IntValue;";
                upd.Parameters.AddWithValue("$v", next);
                upd.ExecuteNonQuery();
            }
            tx.Commit();
            return next;
        });
    }

    public void ObserveLamportRevision(long remoteRev)
    {
        if (remoteRev <= 0) return;
        ExecuteWithRetry(() =>
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            long cur = 0;
            using (var sel = conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = "SELECT IntValue FROM SyncState WHERE Key = 'lamport_counter' LIMIT 1;";
                var v = sel.ExecuteScalar();
                if (v is long l) cur = l;
            }
            long next = Math.Max(cur, remoteRev) + 1;
            using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = "INSERT INTO SyncState (Key, IntValue) VALUES ('lamport_counter', $v) ON CONFLICT(Key) DO UPDATE SET IntValue = excluded.IntValue;";
                upd.Parameters.AddWithValue("$v", next);
                upd.ExecuteNonQuery();
            }
            tx.Commit();
            return 0;
        });
    }

    /// <summary>
    /// Compacts a batch of delta packets directly into this database in ONE short in-place SQLite transaction
    /// (assigning monotonic <c>SyncSeq</c> values, recording <c>_applied_deltas</c>, and modifying ONLY the
    /// affected SQLite pages so OneDrive's differential sync uploads minimal blocks).
    /// </summary>
    public (int AppliedCount, long MaxSyncSeq, bool HierarchyChanged, HashSet<string> ChangedPages) ApplyDeltaPacketsInPlace(
        IReadOnlyList<SyncOperationPacket> packets,
        Func<string, byte[]?>? assetByteResolver = null)
    {
        int appliedCount = 0;
        bool hierarchyChanged = false;
        var changedPages = new HashSet<string>(StringComparer.Ordinal);
        long maxSeq = 0;

        if (packets.Count == 0)
        {
            return (0, GetSyncStateInt("next_sync_seq"), false, changedPages);
        }

        ExecuteWithRetry(() =>
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            long nextSeq = 0;
            using (var seqSel = conn.CreateCommand())
            {
                seqSel.Transaction = tx;
                seqSel.CommandText = "SELECT IntValue FROM SyncState WHERE Key = 'next_sync_seq' LIMIT 1;";
                if (seqSel.ExecuteScalar() is long l) nextSeq = l;
            }

            long lamport = 0;
            using (var lamSel = conn.CreateCommand())
            {
                lamSel.Transaction = tx;
                lamSel.CommandText = "SELECT IntValue FROM SyncState WHERE Key = 'lamport_counter' LIMIT 1;";
                if (lamSel.ExecuteScalar() is long l) lamport = l;
            }

            foreach (var packet in packets)
            {
                if (string.IsNullOrWhiteSpace(packet.OpId)) continue;

                // Idempotency check via _applied_deltas
                using (var chk = conn.CreateCommand())
                {
                    chk.Transaction = tx;
                    chk.CommandText = "SELECT 1 FROM _applied_deltas WHERE delta_id = $id LIMIT 1;";
                    chk.Parameters.AddWithValue("$id", packet.OpId);
                    if (chk.ExecuteScalar() != null) continue;
                }

                if (packet.RevisionCounter > 0)
                {
                    lamport = Math.Max(lamport, packet.RevisionCounter) + 1;
                }

                // 1. Notebook metadata
                if (packet.NotebookMeta != null)
                {
                    SetMeta(conn, tx, "Name", packet.NotebookMeta.Name);
                    SetMeta(conn, tx, "ColorHex", packet.NotebookMeta.ColorHex);
                    hierarchyChanged = true;
                }

                // 2. Section upserts (Lamport revision guard)
                foreach (var sec in packet.SectionUpserts)
                {
                    long seq = ++nextSeq;
                    long rev = sec.RevisionCounter > 0 ? sec.RevisionCounter : packet.RevisionCounter;
                    string dev = !string.IsNullOrWhiteSpace(sec.DeviceId) ? sec.DeviceId : packet.DeviceId;
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        INSERT INTO Sections (Id, Name, ColorHex, CreatedAtUtc, SortOrder, IsDeleted, DeletedAtTicks, SyncSeq, RevCounter, RevDeviceId)
                        VALUES ($id, $name, $color, $created, $sort, 0, 0, $seq, $rev, $dev)
                        ON CONFLICT(Id) DO UPDATE SET
                            Name = excluded.Name,
                            ColorHex = excluded.ColorHex,
                            SortOrder = excluded.SortOrder,
                            IsDeleted = 0,
                            DeletedAtTicks = 0,
                            SyncSeq = excluded.SyncSeq,
                            RevCounter = excluded.RevCounter,
                            RevDeviceId = excluded.RevDeviceId
                        WHERE (excluded.RevCounter > Sections.RevCounter)
                           OR (excluded.RevCounter = Sections.RevCounter AND excluded.RevDeviceId >= Sections.RevDeviceId)
                           OR (Sections.RevCounter = 0);
                        """;
                    cmd.Parameters.AddWithValue("$id", sec.Id);
                    cmd.Parameters.AddWithValue("$name", sec.Name);
                    cmd.Parameters.AddWithValue("$color", sec.ColorHex);
                    cmd.Parameters.AddWithValue("$created", sec.CreatedAtUtc.ToString("O"));
                    cmd.Parameters.AddWithValue("$sort", sec.SortOrder);
                    cmd.Parameters.AddWithValue("$seq", seq);
                    cmd.Parameters.AddWithValue("$rev", rev);
                    cmd.Parameters.AddWithValue("$dev", dev);
                    if (cmd.ExecuteNonQuery() > 0) hierarchyChanged = true;
                }

                // 3. Deleted sections (tombstones)
                foreach (var del in packet.DeletedSections)
                {
                    long seq = ++nextSeq;
                    using (var c1 = conn.CreateCommand())
                    {
                        c1.Transaction = tx;
                        c1.CommandText = "UPDATE PageDocuments SET IsDeleted = 1, DeletedAtTicks = $ts, SyncSeq = $seq WHERE PageId IN (SELECT Id FROM Pages WHERE SectionId = $id);";
                        c1.Parameters.AddWithValue("$ts", del.DeletedAtUtcTicks);
                        c1.Parameters.AddWithValue("$seq", seq);
                        c1.Parameters.AddWithValue("$id", del.Id);
                        c1.ExecuteNonQuery();
                    }
                    using (var c2 = conn.CreateCommand())
                    {
                        c2.Transaction = tx;
                        c2.CommandText = "UPDATE Pages SET IsDeleted = 1, DeletedAtTicks = $ts, SyncSeq = $seq WHERE SectionId = $id;";
                        c2.Parameters.AddWithValue("$ts", del.DeletedAtUtcTicks);
                        c2.Parameters.AddWithValue("$seq", seq);
                        c2.Parameters.AddWithValue("$id", del.Id);
                        c2.ExecuteNonQuery();
                    }
                    using (var c3 = conn.CreateCommand())
                    {
                        c3.Transaction = tx;
                        c3.CommandText = "UPDATE Sections SET IsDeleted = 1, DeletedAtTicks = $ts, SyncSeq = $seq WHERE Id = $id;";
                        c3.Parameters.AddWithValue("$ts", del.DeletedAtUtcTicks);
                        c3.Parameters.AddWithValue("$seq", seq);
                        c3.Parameters.AddWithValue("$id", del.Id);
                        c3.ExecuteNonQuery();
                    }
                    hierarchyChanged = true;
                }

                // 4. Page metadata upserts
                foreach (var pg in packet.PageUpserts)
                {
                    long seq = ++nextSeq;
                    long rev = pg.RevisionCounter > 0 ? pg.RevisionCounter : packet.RevisionCounter;
                    string dev = !string.IsNullOrWhiteSpace(pg.DeviceId) ? pg.DeviceId : packet.DeviceId;
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        INSERT INTO Pages (Id, SectionId, Title, CreatedAtUtc, UpdatedAtUtc, SortOrder, IndentLevel, IsDeleted, DeletedAtTicks, SyncSeq, RevCounter, RevDeviceId)
                        VALUES ($id, $secId, $title, $created, $updated, $sort, $indent, 0, 0, $seq, $rev, $dev)
                        ON CONFLICT(Id) DO UPDATE SET
                            SectionId = excluded.SectionId,
                            Title = excluded.Title,
                            UpdatedAtUtc = excluded.UpdatedAtUtc,
                            SortOrder = excluded.SortOrder,
                            IndentLevel = excluded.IndentLevel,
                            IsDeleted = 0,
                            DeletedAtTicks = 0,
                            SyncSeq = excluded.SyncSeq,
                            RevCounter = excluded.RevCounter,
                            RevDeviceId = excluded.RevDeviceId
                        WHERE (excluded.RevCounter > Pages.RevCounter)
                           OR (excluded.RevCounter = Pages.RevCounter AND excluded.RevDeviceId >= Pages.RevDeviceId)
                           OR (Pages.RevCounter = 0);
                        """;
                    cmd.Parameters.AddWithValue("$id", pg.Id);
                    cmd.Parameters.AddWithValue("$secId", pg.SectionId);
                    cmd.Parameters.AddWithValue("$title", pg.Title);
                    cmd.Parameters.AddWithValue("$created", pg.CreatedAtUtc.ToString("O"));
                    cmd.Parameters.AddWithValue("$updated", pg.UpdatedAtUtc.ToString("O"));
                    cmd.Parameters.AddWithValue("$sort", pg.SortOrder);
                    cmd.Parameters.AddWithValue("$indent", Math.Clamp(pg.IndentLevel, 0, 2));
                    cmd.Parameters.AddWithValue("$seq", seq);
                    cmd.Parameters.AddWithValue("$rev", rev);
                    cmd.Parameters.AddWithValue("$dev", dev);
                    if (cmd.ExecuteNonQuery() > 0) hierarchyChanged = true;
                }

                // 5. Deleted pages (tombstones)
                foreach (var del in packet.DeletedPages)
                {
                    long seq = ++nextSeq;
                    using (var c1 = conn.CreateCommand())
                    {
                        c1.Transaction = tx;
                        c1.CommandText = "UPDATE PageDocuments SET IsDeleted = 1, DeletedAtTicks = $ts, SyncSeq = $seq WHERE PageId = $id;";
                        c1.Parameters.AddWithValue("$ts", del.DeletedAtUtcTicks);
                        c1.Parameters.AddWithValue("$seq", seq);
                        c1.Parameters.AddWithValue("$id", del.Id);
                        c1.ExecuteNonQuery();
                    }
                    using (var c2 = conn.CreateCommand())
                    {
                        c2.Transaction = tx;
                        c2.CommandText = "UPDATE Pages SET IsDeleted = 1, DeletedAtTicks = $ts, SyncSeq = $seq WHERE Id = $id;";
                        c2.Parameters.AddWithValue("$ts", del.DeletedAtUtcTicks);
                        c2.Parameters.AddWithValue("$seq", seq);
                        c2.Parameters.AddWithValue("$id", del.Id);
                        c2.ExecuteNonQuery();
                    }
                    hierarchyChanged = true;
                    changedPages.Add(del.Id);
                }

                // 6. Deleted assets (immediate blob reclamation!)
                foreach (var delAsset in packet.DeletedAssets)
                {
                    long seq = ++nextSeq;
                    ReclaimEmbeddedBlobInternal(conn, tx, delAsset.Id, delAsset.DeletedAtUtcTicks, seq);
                }

                // 7. Page document object-level CRDT deltas + referenced assets
                foreach (var delta in packet.PageDeltas)
                {
                    if (string.IsNullOrWhiteSpace(delta.PageId)) continue;

                    // Hydrate any missing binary attachments referenced by this delta
                    foreach (var (assetId, fileName) in delta.ReferencedAssets)
                    {
                        using var hasCmd = conn.CreateCommand();
                        hasCmd.Transaction = tx;
                        hasCmd.CommandText = "SELECT 1 FROM EmbeddedPdfs WHERE AssetId = $id AND IsDeleted = 0 AND DataBlob IS NOT NULL AND length(DataBlob) > 0 LIMIT 1;";
                        hasCmd.Parameters.AddWithValue("$id", assetId);
                        if (hasCmd.ExecuteScalar() == null && assetByteResolver != null)
                        {
                            byte[]? bytes = assetByteResolver(assetId);
                            if (bytes is { Length: > 0 })
                            {
                                long aSeq = ++nextSeq;
                                using var insAsset = conn.CreateCommand();
                                insAsset.Transaction = tx;
                                insAsset.CommandText = """
                                    INSERT INTO EmbeddedPdfs (AssetId, FileName, ByteLength, DataBlob, CreatedAtUtc, IsDeleted, DeletedAtTicks, SyncSeq)
                                    VALUES ($id, $name, $len, $blob, $created, 0, 0, $seq)
                                    ON CONFLICT(AssetId) DO UPDATE SET
                                        FileName = excluded.FileName,
                                        ByteLength = excluded.ByteLength,
                                        DataBlob = excluded.DataBlob,
                                        IsDeleted = 0,
                                        DeletedAtTicks = 0,
                                        SyncSeq = excluded.SyncSeq;
                                    """;
                                insAsset.Parameters.AddWithValue("$id", assetId);
                                insAsset.Parameters.AddWithValue("$name", string.IsNullOrWhiteSpace(fileName) ? "asset.bin" : fileName);
                                insAsset.Parameters.AddWithValue("$len", bytes.Length);
                                insAsset.Parameters.AddWithValue("$blob", bytes);
                                insAsset.Parameters.AddWithValue("$created", DateTime.UtcNow.ToString("O"));
                                insAsset.Parameters.AddWithValue("$seq", aSeq);
                                insAsset.ExecuteNonQuery();
                            }
                        }
                    }

                    // Ensure Page row exists before writing PageDocuments (FK integrity)
                    using (var pgChk = conn.CreateCommand())
                    {
                        pgChk.Transaction = tx;
                        pgChk.CommandText = "SELECT 1 FROM Pages WHERE Id = $id LIMIT 1;";
                        pgChk.Parameters.AddWithValue("$id", delta.PageId);
                        if (pgChk.ExecuteScalar() == null) continue;
                    }

                    // Load current doc & object versions inside transaction
                    PageDocument doc = new() { PageId = delta.PageId };
                    using (var docCmd = conn.CreateCommand())
                    {
                        docCmd.Transaction = tx;
                        docCmd.CommandText = "SELECT DataBlob FROM PageDocuments WHERE PageId = $id;";
                        docCmd.Parameters.AddWithValue("$id", delta.PageId);
                        if (docCmd.ExecuteScalar() is byte[] raw && raw.Length > 0)
                        {
                            doc = DecompressDocument(raw, delta.PageId);
                            doc.PageId = delta.PageId;
                        }
                    }

                    var versions = new Dictionary<string, (long Ticks, string DeviceId, bool IsDeleted)>(StringComparer.Ordinal);
                    using (var verCmd = conn.CreateCommand())
                    {
                        verCmd.Transaction = tx;
                        verCmd.CommandText = "SELECT ObjectId, UpdatedTicks, DeviceId, IsDeleted FROM SyncObjectVersions WHERE PageId = $pid;";
                        verCmd.Parameters.AddWithValue("$pid", delta.PageId);
                        using var vr = verCmd.ExecuteReader();
                        while (vr.Read())
                        {
                            versions[vr.GetString(0)] = (vr.GetInt64(1), vr.GetString(2), vr.GetInt32(3) != 0);
                        }
                    }

                    var updatedVersions = new Dictionary<string, (long Ticks, string DeviceId, bool IsDeleted)>(StringComparer.Ordinal);
                    bool docChanged = NotebookSyncMerger.ApplyPageDelta(doc, delta, packet.DeviceId, versions, updatedVersions);

                    if (updatedVersions.Count > 0)
                    {
                        using var upVer = conn.CreateCommand();
                        upVer.Transaction = tx;
                        upVer.CommandText = """
                            INSERT INTO SyncObjectVersions (PageId, ObjectId, UpdatedTicks, DeviceId, IsDeleted)
                            VALUES ($pid, $oid, $ticks, $dev, $del)
                            ON CONFLICT(PageId, ObjectId) DO UPDATE SET
                                UpdatedTicks = excluded.UpdatedTicks,
                                DeviceId = excluded.DeviceId,
                                IsDeleted = excluded.IsDeleted;
                            """;
                        var pPid = upVer.Parameters.Add("$pid", SqliteType.Text);
                        var pOid = upVer.Parameters.Add("$oid", SqliteType.Text);
                        var pTicks = upVer.Parameters.Add("$ticks", SqliteType.Integer);
                        var pDev = upVer.Parameters.Add("$dev", SqliteType.Text);
                        var pDel = upVer.Parameters.Add("$del", SqliteType.Integer);
                        pPid.Value = delta.PageId;
                        foreach (var (oid, v) in updatedVersions)
                        {
                            pOid.Value = oid;
                            pTicks.Value = v.Ticks;
                            pDev.Value = v.DeviceId;
                            pDel.Value = v.IsDeleted ? 1 : 0;
                            upVer.ExecuteNonQuery();
                        }
                    }

                    if (docChanged)
                    {
                        long dSeq = ++nextSeq;
                        long rev = delta.RevisionCounter > 0 ? delta.RevisionCounter : packet.RevisionCounter;
                        byte[] compressed = CompressDocument(doc);
                        string nowIso = DateTime.UtcNow.ToString("O");
                        using (var saveDoc = conn.CreateCommand())
                        {
                            saveDoc.Transaction = tx;
                            saveDoc.CommandText = """
                                INSERT INTO PageDocuments (PageId, DataBlob, UpdatedAtUtc, IsDeleted, DeletedAtTicks, SyncSeq, RevCounter, RevDeviceId)
                                VALUES ($id, $blob, $upd, 0, 0, $seq, $rev, $dev)
                                ON CONFLICT(PageId) DO UPDATE SET
                                    DataBlob = excluded.DataBlob,
                                    UpdatedAtUtc = excluded.UpdatedAtUtc,
                                    IsDeleted = 0,
                                    DeletedAtTicks = 0,
                                    SyncSeq = excluded.SyncSeq,
                                    RevCounter = excluded.RevCounter,
                                    RevDeviceId = excluded.RevDeviceId;
                                """;
                            saveDoc.Parameters.AddWithValue("$id", delta.PageId);
                            saveDoc.Parameters.AddWithValue("$blob", compressed);
                            saveDoc.Parameters.AddWithValue("$upd", nowIso);
                            saveDoc.Parameters.AddWithValue("$seq", dSeq);
                            saveDoc.Parameters.AddWithValue("$rev", rev);
                            saveDoc.Parameters.AddWithValue("$dev", packet.DeviceId);
                            saveDoc.ExecuteNonQuery();
                        }
                        using (var touchPage = conn.CreateCommand())
                        {
                            touchPage.Transaction = tx;
                            touchPage.CommandText = "UPDATE Pages SET UpdatedAtUtc = $upd, SyncSeq = $seq WHERE Id = $id;";
                            touchPage.Parameters.AddWithValue("$upd", nowIso);
                            touchPage.Parameters.AddWithValue("$seq", dSeq);
                            touchPage.Parameters.AddWithValue("$id", delta.PageId);
                            touchPage.ExecuteNonQuery();
                        }
                        changedPages.Add(delta.PageId);
                    }
                }

                // Mark delta_id applied in _applied_deltas + SyncAppliedOps
                using (var mark = conn.CreateCommand())
                {
                    mark.Transaction = tx;
                    mark.CommandText = "INSERT OR IGNORE INTO _applied_deltas (delta_id, applied_at) VALUES ($id, $ts);";
                    mark.Parameters.AddWithValue("$id", packet.OpId);
                    mark.Parameters.AddWithValue("$ts", DateTime.UtcNow.Ticks);
                    mark.ExecuteNonQuery();
                }

                appliedCount++;
            }

            // Persist updated SyncSeq & Lamport clock
            using (var saveSeq = conn.CreateCommand())
            {
                saveSeq.Transaction = tx;
                saveSeq.CommandText = "INSERT INTO SyncState (Key, IntValue) VALUES ('next_sync_seq', $v) ON CONFLICT(Key) DO UPDATE SET IntValue = excluded.IntValue;";
                saveSeq.Parameters.AddWithValue("$v", nextSeq);
                saveSeq.ExecuteNonQuery();
            }
            using (var saveLam = conn.CreateCommand())
            {
                saveLam.Transaction = tx;
                saveLam.CommandText = "INSERT INTO SyncState (Key, IntValue) VALUES ('lamport_counter', $v) ON CONFLICT(Key) DO UPDATE SET IntValue = excluded.IntValue;";
                saveLam.Parameters.AddWithValue("$v", lamport);
                saveLam.ExecuteNonQuery();
            }

            tx.Commit();
            maxSeq = nextSeq;
            return 0;
        });

        return (appliedCount, maxSeq, hierarchyChanged, changedPages);
    }

    /// <summary>
    /// Cheap catch-up from the canonical <c>Notebook.notes</c> file: briefly ATTACHes it in read-only mode,
    /// pulls ONLY rows with <c>SyncSeq &gt; last_seen_sync_seq</c> (sections, pages, documents, assets, applied deltas),
    /// merges them cleanly into this local cache DB, and immediately DETACHes and closes <c>Notebook.notes</c>.
    /// </summary>
    public (int PulledRows, bool HierarchyChanged, HashSet<string> ChangedPages) PullMissingChangesFromCanonical(string canonicalNotesPath)
    {
        int pulled = 0;
        bool hierarchyChanged = false;
        var changedPages = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(canonicalNotesPath) || !File.Exists(canonicalNotesPath))
        {
            return (0, false, changedPages);
        }

        ExecuteWithRetry(() =>
        {
            // Open local cache DB with URI mode enabled so ATTACH DATABASE 'file:///...?mode=ro' parses URI flags
            // and handles Windows paths containing spaces (e.g. "OneDrive - OST") reliably.
            string localUri = new Uri(Path.GetFullPath(FilePath)).AbsoluteUri + "?mode=rwc";
            var uriConnStr = new SqliteConnectionStringBuilder
            {
                DataSource = localUri,
                Pooling = false
            }.ToString();

            using var conn = new SqliteConnection(uriConnStr);
            conn.Open();
            using (var initPragma = conn.CreateCommand())
            {
                string journalMode = _useWalMode ? "WAL" : "DELETE";
                string syncMode = _useWalMode ? "NORMAL" : "FULL";
                initPragma.CommandText = $"PRAGMA foreign_keys = ON; PRAGMA journal_mode = {journalMode}; PRAGMA synchronous = {syncMode}; PRAGMA temp_store = MEMORY; PRAGMA busy_timeout = 5000;";
                initPragma.ExecuteNonQuery();
            }

            long lastSeen = 0;
            using (var sel = conn.CreateCommand())
            {
                sel.CommandText = "SELECT IntValue FROM SyncState WHERE Key = 'last_seen_sync_seq' LIMIT 1;";
                if (sel.ExecuteScalar() is long l) lastSeen = l;
            }

            // Attach canonical Notebook.notes strictly READ-ONLY so Windows never holds a write lock on OneDrive!
            string roUri = new Uri(Path.GetFullPath(canonicalNotesPath)).AbsoluteUri + "?mode=ro";
            using (var attach = conn.CreateCommand())
            {
                attach.CommandText = "ATTACH DATABASE $uri AS canonical;";
                attach.Parameters.AddWithValue("$uri", roUri);
                attach.ExecuteNonQuery();
            }

            try
            {
                // Guard against legacy v1 .notes files that predate SyncSeq
                bool hasSyncSeq = false;
                using (var chkCols = conn.CreateCommand())
                {
                    chkCols.CommandText = "PRAGMA canonical.table_info(Sections);";
                    using var r = chkCols.ExecuteReader();
                    while (r.Read())
                    {
                        if (string.Equals(r.GetString(1), "SyncSeq", StringComparison.OrdinalIgnoreCase))
                        {
                            hasSyncSeq = true;
                            break;
                        }
                    }
                }
                if (!hasSyncSeq)
                {
                    return 0;
                }

                long maxSeq = lastSeen;
                using var tx = conn.BeginTransaction();

                // 1. NotebookMeta (Name, ColorHex)
                using (var metaCmd = conn.CreateCommand())
                {
                    metaCmd.Transaction = tx;
                    metaCmd.CommandText = """
                        INSERT INTO NotebookMeta (Key, Value)
                        SELECT Key, Value FROM canonical.NotebookMeta WHERE Key IN ('Name', 'ColorHex')
                        ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
                        """;
                    metaCmd.ExecuteNonQuery();
                }

                // 2. Pull newly applied delta IDs so we never re-apply compacted deltas
                using (var deltaCmd = conn.CreateCommand())
                {
                    deltaCmd.Transaction = tx;
                    deltaCmd.CommandText = "INSERT OR IGNORE INTO _applied_deltas (delta_id, applied_at) SELECT delta_id, applied_at FROM canonical._applied_deltas;";
                    deltaCmd.ExecuteNonQuery();
                }

                // 3. Pull Sections with SyncSeq > lastSeen
                using (var secCmd = conn.CreateCommand())
                {
                    secCmd.Transaction = tx;
                    secCmd.CommandText = """
                        SELECT Id, Name, ColorHex, CreatedAtUtc, SortOrder, IsDeleted, DeletedAtTicks, SyncSeq, RevCounter, RevDeviceId
                        FROM canonical.Sections
                        WHERE SyncSeq > $lastSeen;
                        """;
                    secCmd.Parameters.AddWithValue("$lastSeen", lastSeen);
                    var rows = new List<(string Id, string Name, string Color, string Created, int Sort, int Del, long DelTs, long Seq, long Rev, string Dev)>();
                    using (var r = secCmd.ExecuteReader())
                    {
                        while (r.Read())
                        {
                            rows.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4),
                                r.GetInt32(5), r.GetInt64(6), r.GetInt64(7), r.GetInt64(8), r.GetString(9)));
                        }
                    }

                    foreach (var row in rows)
                    {
                        if (row.Seq > maxSeq) maxSeq = row.Seq;
                        using var up = conn.CreateCommand();
                        up.Transaction = tx;
                        up.CommandText = """
                            INSERT INTO Sections (Id, Name, ColorHex, CreatedAtUtc, SortOrder, IsDeleted, DeletedAtTicks, SyncSeq, RevCounter, RevDeviceId)
                            VALUES ($id, $name, $color, $created, $sort, $del, $delTs, $seq, $rev, $dev)
                            ON CONFLICT(Id) DO UPDATE SET
                                Name = excluded.Name,
                                ColorHex = excluded.ColorHex,
                                SortOrder = excluded.SortOrder,
                                IsDeleted = excluded.IsDeleted,
                                DeletedAtTicks = excluded.DeletedAtTicks,
                                SyncSeq = excluded.SyncSeq,
                                RevCounter = excluded.RevCounter,
                                RevDeviceId = excluded.RevDeviceId
                            WHERE (excluded.RevCounter >= Sections.RevCounter) OR (Sections.RevCounter = 0) OR (excluded.IsDeleted = 1);
                            """;
                        up.Parameters.AddWithValue("$id", row.Id);
                        up.Parameters.AddWithValue("$name", row.Name);
                        up.Parameters.AddWithValue("$color", row.Color);
                        up.Parameters.AddWithValue("$created", row.Created);
                        up.Parameters.AddWithValue("$sort", row.Sort);
                        up.Parameters.AddWithValue("$del", row.Del);
                        up.Parameters.AddWithValue("$delTs", row.DelTs);
                        up.Parameters.AddWithValue("$seq", row.Seq);
                        up.Parameters.AddWithValue("$rev", row.Rev);
                        up.Parameters.AddWithValue("$dev", row.Dev);
                        if (up.ExecuteNonQuery() > 0)
                        {
                            pulled++;
                            hierarchyChanged = true;
                        }
                    }
                }

                // 4. Pull Pages with SyncSeq > lastSeen
                using (var pgCmd = conn.CreateCommand())
                {
                    pgCmd.Transaction = tx;
                    pgCmd.CommandText = """
                        SELECT Id, SectionId, Title, CreatedAtUtc, UpdatedAtUtc, SortOrder, IndentLevel, IsDeleted, DeletedAtTicks, SyncSeq, RevCounter, RevDeviceId
                        FROM canonical.Pages
                        WHERE SyncSeq > $lastSeen;
                        """;
                    pgCmd.Parameters.AddWithValue("$lastSeen", lastSeen);
                    var rows = new List<(string Id, string SecId, string Title, string Created, string Updated, int Sort, int Indent, int Del, long DelTs, long Seq, long Rev, string Dev)>();
                    using (var r = pgCmd.ExecuteReader())
                    {
                        while (r.Read())
                        {
                            rows.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                                r.GetInt32(5), r.GetInt32(6), r.GetInt32(7), r.GetInt64(8), r.GetInt64(9), r.GetInt64(10), r.GetString(11)));
                        }
                    }

                    foreach (var row in rows)
                    {
                        if (row.Seq > maxSeq) maxSeq = row.Seq;
                        using var up = conn.CreateCommand();
                        up.Transaction = tx;
                        up.CommandText = """
                            INSERT INTO Pages (Id, SectionId, Title, CreatedAtUtc, UpdatedAtUtc, SortOrder, IndentLevel, IsDeleted, DeletedAtTicks, SyncSeq, RevCounter, RevDeviceId)
                            VALUES ($id, $secId, $title, $created, $updated, $sort, $indent, $del, $delTs, $seq, $rev, $dev)
                            ON CONFLICT(Id) DO UPDATE SET
                                SectionId = excluded.SectionId,
                                Title = excluded.Title,
                                UpdatedAtUtc = excluded.UpdatedAtUtc,
                                SortOrder = excluded.SortOrder,
                                IndentLevel = excluded.IndentLevel,
                                IsDeleted = excluded.IsDeleted,
                                DeletedAtTicks = excluded.DeletedAtTicks,
                                SyncSeq = excluded.SyncSeq,
                                RevCounter = excluded.RevCounter,
                                RevDeviceId = excluded.RevDeviceId
                            WHERE (excluded.RevCounter >= Pages.RevCounter) OR (Pages.RevCounter = 0) OR (excluded.IsDeleted = 1);
                            """;
                        up.Parameters.AddWithValue("$id", row.Id);
                        up.Parameters.AddWithValue("$secId", row.SecId);
                        up.Parameters.AddWithValue("$title", row.Title);
                        up.Parameters.AddWithValue("$created", row.Created);
                        up.Parameters.AddWithValue("$updated", row.Updated);
                        up.Parameters.AddWithValue("$sort", row.Sort);
                        up.Parameters.AddWithValue("$indent", row.Indent);
                        up.Parameters.AddWithValue("$del", row.Del);
                        up.Parameters.AddWithValue("$delTs", row.DelTs);
                        up.Parameters.AddWithValue("$seq", row.Seq);
                        up.Parameters.AddWithValue("$rev", row.Rev);
                        up.Parameters.AddWithValue("$dev", row.Dev);
                        if (up.ExecuteNonQuery() > 0)
                        {
                            pulled++;
                            hierarchyChanged = true;
                        }
                    }
                }

                // 5. Pull EmbeddedPdfs with SyncSeq > lastSeen (reclaiming deleted blobs too)
                using (var assetCmd = conn.CreateCommand())
                {
                    assetCmd.Transaction = tx;
                    assetCmd.CommandText = """
                        SELECT AssetId, FileName, ByteLength, DataBlob, CreatedAtUtc, IsDeleted, DeletedAtTicks, SyncSeq
                        FROM canonical.EmbeddedPdfs
                        WHERE SyncSeq > $lastSeen;
                        """;
                    assetCmd.Parameters.AddWithValue("$lastSeen", lastSeen);
                    var rows = new List<(string Id, string Name, long Len, byte[]? Blob, string Created, int Del, long DelTs, long Seq)>();
                    using (var r = assetCmd.ExecuteReader())
                    {
                        while (r.Read())
                        {
                            byte[]? blob = r.IsDBNull(3) ? null : r.GetValue(3) as byte[];
                            rows.Add((r.GetString(0), r.GetString(1), r.GetInt64(2), blob, r.GetString(4), r.GetInt32(5), r.GetInt64(6), r.GetInt64(7)));
                        }
                    }

                    foreach (var row in rows)
                    {
                        if (row.Seq > maxSeq) maxSeq = row.Seq;
                        if (row.Del != 0)
                        {
                            ReclaimEmbeddedBlobInternal(conn, tx, row.Id, row.DelTs, row.Seq);
                            pulled++;
                        }
                        else if (row.Blob is { Length: > 0 })
                        {
                            using var up = conn.CreateCommand();
                            up.Transaction = tx;
                            up.CommandText = """
                                INSERT INTO EmbeddedPdfs (AssetId, FileName, ByteLength, DataBlob, CreatedAtUtc, IsDeleted, DeletedAtTicks, SyncSeq)
                                VALUES ($id, $name, $len, $blob, $created, 0, 0, $seq)
                                ON CONFLICT(AssetId) DO UPDATE SET
                                    FileName = excluded.FileName,
                                    ByteLength = excluded.ByteLength,
                                    DataBlob = excluded.DataBlob,
                                    IsDeleted = 0,
                                    DeletedAtTicks = 0,
                                    SyncSeq = excluded.SyncSeq;
                                """;
                            up.Parameters.AddWithValue("$id", row.Id);
                            up.Parameters.AddWithValue("$name", row.Name);
                            up.Parameters.AddWithValue("$len", row.Len);
                            up.Parameters.AddWithValue("$blob", row.Blob);
                            up.Parameters.AddWithValue("$created", row.Created);
                            up.Parameters.AddWithValue("$seq", row.Seq);
                            up.ExecuteNonQuery();
                            pulled++;
                        }
                    }
                }

                // 6. Pull PageDocuments with SyncSeq > lastSeen (merge cleanly with local cache!)
                using (var docCmd = conn.CreateCommand())
                {
                    docCmd.Transaction = tx;
                    docCmd.CommandText = """
                        SELECT PageId, DataBlob, UpdatedAtUtc, IsDeleted, DeletedAtTicks, SyncSeq, RevCounter, RevDeviceId
                        FROM canonical.PageDocuments
                        WHERE SyncSeq > $lastSeen;
                        """;
                    docCmd.Parameters.AddWithValue("$lastSeen", lastSeen);
                    var rows = new List<(string PageId, byte[]? Blob, string Updated, int Del, long DelTs, long Seq, long Rev, string Dev)>();
                    using (var r = docCmd.ExecuteReader())
                    {
                        while (r.Read())
                        {
                            byte[]? blob = r.IsDBNull(1) ? null : r.GetValue(1) as byte[];
                            rows.Add((r.GetString(0), blob, r.GetString(2), r.GetInt32(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.GetString(7)));
                        }
                    }

                    foreach (var row in rows)
                    {
                        if (row.Seq > maxSeq) maxSeq = row.Seq;
                        if (row.Del != 0)
                        {
                            using var del = conn.CreateCommand();
                            del.Transaction = tx;
                            del.CommandText = "UPDATE PageDocuments SET IsDeleted = 1, DeletedAtTicks = $ts, SyncSeq = $seq WHERE PageId = $id;";
                            del.Parameters.AddWithValue("$ts", row.DelTs);
                            del.Parameters.AddWithValue("$seq", row.Seq);
                            del.Parameters.AddWithValue("$id", row.PageId);
                            del.ExecuteNonQuery();
                            changedPages.Add(row.PageId);
                            pulled++;
                            continue;
                        }

                        if (row.Blob is not { Length: > 0 }) continue;
                        var remoteDoc = DecompressDocument(row.Blob, row.PageId);

                        // Check if local cache has an existing version to merge losslessly
                        PageDocument? localDoc = null;
                        string? localUpdatedStr = null;
                        using (var loc = conn.CreateCommand())
                        {
                            loc.Transaction = tx;
                            loc.CommandText = "SELECT DataBlob, UpdatedAtUtc FROM PageDocuments WHERE PageId = $id AND IsDeleted = 0;";
                            loc.Parameters.AddWithValue("$id", row.PageId);
                            using var lr = loc.ExecuteReader();
                            if (lr.Read() && lr.GetValue(0) is byte[] lb && lb.Length > 0)
                            {
                                localDoc = DecompressDocument(lb, row.PageId);
                                localUpdatedStr = lr.GetString(1);
                            }
                        }

                        byte[] finalBlob = row.Blob;
                        if (localDoc != null)
                        {
                            DateTime localDt = DateTime.TryParse(localUpdatedStr, out var ldt) ? ldt.ToUniversalTime() : DateTime.MinValue;
                            DateTime remoteDt = DateTime.TryParse(row.Updated, out var rdt) ? rdt.ToUniversalTime() : DateTime.UtcNow;
                            NotebookSyncMerger.MergeFullPageDocuments(localDoc, remoteDoc, localDt, remoteDt);
                            finalBlob = CompressDocument(localDoc);
                        }

                        using var up = conn.CreateCommand();
                        up.Transaction = tx;
                        up.CommandText = """
                            INSERT INTO PageDocuments (PageId, DataBlob, UpdatedAtUtc, IsDeleted, DeletedAtTicks, SyncSeq, RevCounter, RevDeviceId)
                            VALUES ($id, $blob, $upd, 0, 0, $seq, $rev, $dev)
                            ON CONFLICT(PageId) DO UPDATE SET
                                DataBlob = excluded.DataBlob,
                                UpdatedAtUtc = excluded.UpdatedAtUtc,
                                IsDeleted = 0,
                                DeletedAtTicks = 0,
                                SyncSeq = excluded.SyncSeq,
                                RevCounter = excluded.RevCounter,
                                RevDeviceId = excluded.RevDeviceId;
                            """;
                        up.Parameters.AddWithValue("$id", row.PageId);
                        up.Parameters.AddWithValue("$blob", finalBlob);
                        up.Parameters.AddWithValue("$upd", row.Updated);
                        up.Parameters.AddWithValue("$seq", row.Seq);
                        up.Parameters.AddWithValue("$rev", row.Rev);
                        up.Parameters.AddWithValue("$dev", row.Dev);
                        up.ExecuteNonQuery();
                        changedPages.Add(row.PageId);
                        pulled++;
                    }
                }

                // 7. Advance last_seen_sync_seq & next_sync_seq
                if (maxSeq > lastSeen)
                {
                    using var s1 = conn.CreateCommand();
                    s1.Transaction = tx;
                    s1.CommandText = "INSERT INTO SyncState (Key, IntValue) VALUES ('last_seen_sync_seq', $v) ON CONFLICT(Key) DO UPDATE SET IntValue = excluded.IntValue;";
                    s1.Parameters.AddWithValue("$v", maxSeq);
                    s1.ExecuteNonQuery();

                    using var s2 = conn.CreateCommand();
                    s2.Transaction = tx;
                    s2.CommandText = "INSERT INTO SyncState (Key, IntValue) VALUES ('next_sync_seq', $v) ON CONFLICT(Key) DO UPDATE SET IntValue = MAX(IntValue, excluded.IntValue);";
                    s2.Parameters.AddWithValue("$v", maxSeq);
                    s2.ExecuteNonQuery();
                }

                tx.Commit();
            }
            finally
            {
                try
                {
                    using var detach = conn.CreateCommand();
                    detach.CommandText = "DETACH DATABASE canonical;";
                    detach.ExecuteNonQuery();
                }
                catch { }
            }

            return 0;
        });

        return (pulled, hierarchyChanged, changedPages);
    }

    /// <summary>
    /// Periodic tombstone &amp; space cleanup (run by Master monthly or when tombstones exceed 1,000 rows).
    /// Hard-deletes tombstones older than <paramref name="maxAge"/> and runs <c>PRAGMA incremental_vacuum(100);</c>
    /// — NEVER runs full <c>VACUUM</c>.
    /// </summary>
    public int PruneOldTombstonesAndIncrementalVacuum(TimeSpan maxAge, int minTombstones = 1000, int maxVacuumPages = 100, bool force = false)
    {
        int deletedRows = 0;
        ExecuteWithRetry(() =>
        {
            using var conn = OpenConnection();

            long totalTombstones = 0;
            using (var cnt = conn.CreateCommand())
            {
                cnt.CommandText = """
                    SELECT
                        (SELECT COUNT(*) FROM Sections WHERE IsDeleted = 1) +
                        (SELECT COUNT(*) FROM Pages WHERE IsDeleted = 1) +
                        (SELECT COUNT(*) FROM PageDocuments WHERE IsDeleted = 1) +
                        (SELECT COUNT(*) FROM EmbeddedPdfs WHERE IsDeleted = 1) +
                        (SELECT COUNT(*) FROM SyncObjectVersions WHERE IsDeleted = 1);
                    """;
                totalTombstones = Convert.ToInt64(cnt.ExecuteScalar() ?? 0);
            }

            long lastPruneTicks = 0;
            using (var lp = conn.CreateCommand())
            {
                lp.CommandText = "SELECT IntValue FROM SyncState WHERE Key = 'last_prune_utc_ticks' LIMIT 1;";
                if (lp.ExecuteScalar() is long l) lastPruneTicks = l;
            }

            long nowTicks = DateTime.UtcNow.Ticks;
            bool monthlyDue = lastPruneTicks == 0 || (nowTicks - lastPruneTicks) >= TimeSpan.FromDays(30).Ticks;
            if (!force && totalTombstones < minTombstones && !monthlyDue)
            {
                return 0;
            }

            long cutoffTicks = (DateTime.UtcNow - maxAge).Ticks;
            using (var tx = conn.BeginTransaction())
            {
                string[] cleanupSql =
                [
                    "DELETE FROM PageDocuments WHERE IsDeleted = 1 AND DeletedAtTicks > 0 AND DeletedAtTicks < $cut;",
                    "DELETE FROM Pages WHERE IsDeleted = 1 AND DeletedAtTicks > 0 AND DeletedAtTicks < $cut;",
                    "DELETE FROM Sections WHERE IsDeleted = 1 AND DeletedAtTicks > 0 AND DeletedAtTicks < $cut;",
                    "DELETE FROM EmbeddedPdfs WHERE IsDeleted = 1 AND DeletedAtTicks > 0 AND DeletedAtTicks < $cut;",
                    "DELETE FROM SyncObjectVersions WHERE IsDeleted = 1 AND UpdatedTicks > 0 AND UpdatedTicks < $cut;",
                    "DELETE FROM _applied_deltas WHERE applied_at > 0 AND applied_at < $cut;"
                ];

                foreach (string sql in cleanupSql)
                {
                    using var del = conn.CreateCommand();
                    del.Transaction = tx;
                    del.CommandText = sql;
                    del.Parameters.AddWithValue("$cut", cutoffTicks);
                    deletedRows += del.ExecuteNonQuery();
                }

                using var upd = conn.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = "INSERT INTO SyncState (Key, IntValue) VALUES ('last_prune_utc_ticks', $now) ON CONFLICT(Key) DO UPDATE SET IntValue = excluded.IntValue;";
                upd.Parameters.AddWithValue("$now", nowTicks);
                upd.ExecuteNonQuery();

                tx.Commit();
            }

            if (deletedRows > 0 || force)
            {
                using var vac = conn.CreateCommand();
                vac.CommandText = $"PRAGMA incremental_vacuum({Math.Clamp(maxVacuumPages, 1, 1000)});";
                vac.ExecuteNonQuery();
            }

            return 0;
        });

        return deletedRows;
    }

    public Dictionary<string, (long Ticks, string DeviceId, bool IsDeleted)> LoadPageObjectVersions(string pageId)
    {
        var map = new Dictionary<string, (long, string, bool)>(StringComparer.Ordinal);
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT ObjectId, UpdatedTicks, DeviceId, IsDeleted FROM SyncObjectVersions WHERE PageId = $pid;";
        cmd.Parameters.AddWithValue("$pid", pageId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            map[reader.GetString(0)] = (reader.GetInt64(1), reader.GetString(2), reader.GetInt32(3) != 0);
        }
        return map;
    }

    public void SavePageObjectVersions(string pageId, IReadOnlyDictionary<string, (long Ticks, string DeviceId, bool IsDeleted)> versions)
    {
        if (versions.Count == 0) return;
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO SyncObjectVersions (PageId, ObjectId, UpdatedTicks, DeviceId, IsDeleted)
            VALUES ($pid, $oid, $ticks, $dev, $del)
            ON CONFLICT(PageId, ObjectId) DO UPDATE SET
                UpdatedTicks = excluded.UpdatedTicks,
                DeviceId = excluded.DeviceId,
                IsDeleted = excluded.IsDeleted;
            """;
        var pPid = cmd.Parameters.Add("$pid", SqliteType.Text);
        var pOid = cmd.Parameters.Add("$oid", SqliteType.Text);
        var pTicks = cmd.Parameters.Add("$ticks", SqliteType.Integer);
        var pDev = cmd.Parameters.Add("$dev", SqliteType.Text);
        var pDel = cmd.Parameters.Add("$del", SqliteType.Integer);
        pPid.Value = pageId;

        foreach (var (oid, v) in versions)
        {
            pOid.Value = oid;
            pTicks.Value = v.Ticks;
            pDev.Value = v.DeviceId;
            pDel.Value = v.IsDeleted ? 1 : 0;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>
    /// Atomically writes a complete, self-consistent SQLite snapshot of this notebook store to
    /// <paramref name="destinationPath"/> using SQLite's online Backup API + temp-file swap.
    /// </summary>
    public void CopySnapshotToFile(string destinationPath)
    {
        string? destDir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(destDir))
        {
            Directory.CreateDirectory(destDir);
        }

        string tempPath = Path.Combine(
            destDir ?? Path.GetTempPath(),
            $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            ExecuteWithRetry(() =>
            {
                using var srcConn = OpenConnection();
                var dstCs = new SqliteConnectionStringBuilder
                {
                    DataSource = tempPath,
                    Mode = SqliteOpenMode.ReadWriteCreate,
                    Pooling = false
                }.ToString();

                using (var dstConn = new SqliteConnection(dstCs))
                {
                    dstConn.Open();
                    using (var dstPragma = dstConn.CreateCommand())
                    {
                        dstPragma.CommandText = "PRAGMA auto_vacuum = INCREMENTAL; PRAGMA journal_mode = DELETE; PRAGMA synchronous = FULL;";
                        dstPragma.ExecuteNonQuery();
                    }
                    srcConn.BackupDatabase(dstConn);
                }

                return true;
            });

            ExecuteWithRetry(() =>
            {
                File.Move(tempPath, destinationPath, overwrite: true);
                return true;
            });
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch { }
        }
    }
}
