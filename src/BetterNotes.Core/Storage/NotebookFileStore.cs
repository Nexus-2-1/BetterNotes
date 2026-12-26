using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BetterNotes.Core.Models;
using Microsoft.Data.Sqlite;

namespace BetterNotes.Core.Storage;

/// <summary>
/// Single-file portable notebook store (.notes).
/// Uses a standalone SQLite container (journal_mode=DELETE so no sidecar -wal/-shm files linger)
/// with GZip-compressed UTF-8 JSON page blobs for O(1) instant auto-save and high space efficiency.
/// </summary>
public sealed class NotebookFileStore : INotebookStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _connectionString;
    private readonly bool _useWalMode;
    public string FilePath { get; }
    public bool IsSplitFormat => false;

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

        InitializeSchema();
    }

    private static bool IsTransientStorageError(Exception ex)
    {
        if (ex is IOException) return true;
        if (ex is SqliteException se)
        {
            // 5 = SQLITE_BUSY, 6 = SQLITE_LOCKED, 10 = SQLITE_IOERR, 14 = SQLITE_CANTOPEN
            return se.SqliteErrorCode is 5 or 6 or 10 or 14;
        }
        return false;
    }

    private static T ExecuteWithRetry<T>(Func<T> action)
    {
        int delayMs = 45;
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

    private SqliteConnection OpenConnection()
    {
        return ExecuteWithRetry(() =>
        {
            var conn = new SqliteConnection(_connectionString);
            try
            {
                conn.Open();
                using var pragma = conn.CreateCommand();
                string journalMode = _useWalMode ? "WAL" : "DELETE";
                pragma.CommandText = $"PRAGMA foreign_keys = ON; PRAGMA journal_mode = {journalMode}; PRAGMA synchronous = NORMAL; PRAGMA temp_store = MEMORY; PRAGMA busy_timeout = 5000;";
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
            CREATE TABLE IF NOT EXISTS NotebookMeta (
                Key TEXT PRIMARY KEY,
                Value TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS Sections (
                Id TEXT PRIMARY KEY,
                Name TEXT NOT NULL,
                ColorHex TEXT NOT NULL,
                CreatedAtUtc TEXT NOT NULL,
                SortOrder INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS Pages (
                Id TEXT PRIMARY KEY,
                SectionId TEXT NOT NULL,
                Title TEXT NOT NULL,
                CreatedAtUtc TEXT NOT NULL,
                UpdatedAtUtc TEXT NOT NULL,
                SortOrder INTEGER NOT NULL DEFAULT 0,
                IndentLevel INTEGER NOT NULL DEFAULT 0,
                FOREIGN KEY (SectionId) REFERENCES Sections(Id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS PageDocuments (
                PageId TEXT PRIMARY KEY,
                DataBlob BLOB NOT NULL,
                UpdatedAtUtc TEXT NOT NULL,
                FOREIGN KEY (PageId) REFERENCES Pages(Id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS EmbeddedPdfs (
                AssetId TEXT PRIMARY KEY,
                FileName TEXT NOT NULL,
                ByteLength INTEGER NOT NULL,
                DataBlob BLOB NOT NULL,
                CreatedAtUtc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS SyncAppliedOps (
                OpId TEXT PRIMARY KEY,
                AppliedAtUtc TEXT NOT NULL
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
        using var conn = OpenConnection();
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
            cmd.CommandText = "SELECT Id, Name, ColorHex, CreatedAtUtc, SortOrder FROM Sections ORDER BY SortOrder, CreatedAtUtc;";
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
            cmd.CommandText = "SELECT Id, SectionId, Title, CreatedAtUtc, UpdatedAtUtc, SortOrder, IndentLevel FROM Pages ORDER BY SortOrder, CreatedAtUtc;";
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
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, Name, ColorHex, CreatedAtUtc, SortOrder FROM Sections WHERE Id = $id LIMIT 1;";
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
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, SectionId, Title, CreatedAtUtc, UpdatedAtUtc, SortOrder, IndentLevel FROM Pages WHERE Id = $id LIMIT 1;";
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
            INSERT INTO Sections (Id, Name, ColorHex, CreatedAtUtc, SortOrder)
            VALUES ($id, $name, $color, $created, $sort)
            ON CONFLICT(Id) DO UPDATE SET
                Name = excluded.Name,
                ColorHex = excluded.ColorHex,
                SortOrder = excluded.SortOrder;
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
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM Sections WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", sectionId);
        cmd.ExecuteNonQuery();
    }

    public int GetNextPageSortOrder(string sectionId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(SortOrder), -1) + 1 FROM Pages WHERE SectionId = $secId;";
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
                INSERT INTO Pages (Id, SectionId, Title, CreatedAtUtc, UpdatedAtUtc, SortOrder, IndentLevel)
                VALUES ($id, $secId, $title, $created, $updated, $sort, $indent)
                ON CONFLICT(Id) DO UPDATE SET
                    SectionId = excluded.SectionId,
                    Title = excluded.Title,
                    UpdatedAtUtc = excluded.UpdatedAtUtc,
                    SortOrder = excluded.SortOrder,
                    IndentLevel = excluded.IndentLevel;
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
                INSERT INTO PageDocuments (PageId, DataBlob, UpdatedAtUtc)
                VALUES ($id, $blob, $updated)
                ON CONFLICT(PageId) DO UPDATE SET DataBlob = excluded.DataBlob, UpdatedAtUtc = excluded.UpdatedAtUtc;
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

    public void DeletePage(string pageId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM Pages WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", pageId);
        cmd.ExecuteNonQuery();
    }

    public void DeletePages(IReadOnlyList<string> pageIds)
    {
        if (pageIds.Count == 0) return;
        ExecuteWithRetry(() =>
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM Pages WHERE Id = $id;";
            var pId = cmd.Parameters.Add("$id", SqliteType.Text);
            for (int i = 0; i < pageIds.Count; i++)
            {
                pId.Value = pageIds[i];
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
            return 0;
        });
    }

    public bool HasAnyEmbeddedPdfs()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM EmbeddedPdfs LIMIT 1;";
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
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DataBlob FROM PageDocuments WHERE PageId = $id;";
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
        cmd.CommandText = "SELECT DataBlob FROM EmbeddedPdfs WHERE AssetId = $id;";
        cmd.Parameters.AddWithValue("$id", assetId);
        return cmd.ExecuteScalar() as byte[];
    }

    public bool HasEmbeddedPdf(string assetId, string? hintPageId = null)
    {
        if (string.IsNullOrWhiteSpace(assetId)) return false;
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM EmbeddedPdfs WHERE AssetId = $id;";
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
    /// Removes embedded PDF blobs no longer referenced by any page in this .notes file and reclaims disk space.
    /// </summary>
    public int PruneUnreferencedEmbeddedPdfs(bool runVacuum = true)
    {
        using var conn = OpenConnection();

        var existingAssets = new List<(string AssetId, long ByteLength)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT AssetId, ByteLength FROM EmbeddedPdfs;";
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
            cmd.CommandText = "SELECT PageId, DataBlob FROM PageDocuments;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string pageId = reader.GetString(0);
                if (reader.GetValue(1) is byte[] bytes && bytes.Length > 0)
                {
                    string json = DecompressToJson(bytes);
                    // Fast skip: pages with no PDFs or images don't need full JSON deserialization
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
                }
            }
        }

        int removed = 0;
        long bytesRemoved = 0;
        using (var tx = conn.BeginTransaction())
        {
            using var del = conn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = "DELETE FROM EmbeddedPdfs WHERE AssetId = $id;";
            var pId = del.Parameters.Add("$id", SqliteType.Text);
            foreach (var (assetId, byteLen) in existingAssets)
            {
                if (!referencedAssets.Contains(assetId))
                {
                    pId.Value = assetId;
                    int rows = del.ExecuteNonQuery();
                    if (rows > 0)
                    {
                        removed += rows;
                        bytesRemoved += byteLen;
                    }
                }
            }
            tx.Commit();
        }

        // Only rewrite the entire SQLite container via VACUUM when meaningful space (>= 2 MB) is reclaimed
        if (runVacuum && removed > 0 && bytesRemoved >= 2L * 1024 * 1024)
        {
            using var vac = conn.CreateCommand();
            vac.CommandText = "VACUUM;";
            vac.ExecuteNonQuery();
        }

        return removed;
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
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT AssetId, FileName FROM EmbeddedPdfs;";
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
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT AssetId, FileName, DataBlob FROM EmbeddedPdfs;";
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
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT FileName FROM EmbeddedPdfs WHERE AssetId = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", assetId);
        return cmd.ExecuteScalar() as string;
    }

    public void StoreEmbeddedAsset(string assetId, string fileName, byte[] bytes, string? hintPageId = null)
    {
        if (string.IsNullOrWhiteSpace(assetId) || bytes.Length == 0) return;
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR IGNORE INTO EmbeddedPdfs (AssetId, FileName, ByteLength, DataBlob, CreatedAtUtc)
            VALUES ($id, $name, $len, $blob, $created);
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
            INSERT INTO Sections (Id, Name, ColorHex, CreatedAtUtc, SortOrder)
            VALUES ($id, $name, $color, $created, $sort)
            ON CONFLICT(Id) DO UPDATE SET
                Name = excluded.Name,
                ColorHex = excluded.ColorHex,
                SortOrder = excluded.SortOrder;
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
            INSERT INTO Pages (Id, SectionId, Title, CreatedAtUtc, UpdatedAtUtc, SortOrder, IndentLevel)
            VALUES ($id, $secId, $title, $created, $updated, $sort, $indent)
            ON CONFLICT(Id) DO UPDATE SET
                SectionId = excluded.SectionId,
                Title = excluded.Title,
                UpdatedAtUtc = excluded.UpdatedAtUtc,
                SortOrder = excluded.SortOrder,
                IndentLevel = excluded.IndentLevel;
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
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM SyncAppliedOps WHERE OpId = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", opId);
        return cmd.ExecuteScalar() != null;
    }

    public void MarkSyncOpApplied(string opId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO SyncAppliedOps (OpId, AppliedAtUtc) VALUES ($id, $ts);";
        cmd.Parameters.AddWithValue("$id", opId);
        cmd.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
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
                        dstPragma.CommandText = "PRAGMA journal_mode = DELETE;";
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
