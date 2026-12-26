using System.Text;
using System.Text.Json;
using BetterNotes.Core.Models;
using Microsoft.Data.Sqlite;

namespace BetterNotes.Core.Storage;

/// <summary>
/// Split per-section notebook store (Format v2):
/// - Lightweight JSON manifest (<c>NotebookName.notes</c>, ~1-4 KB) containing notebook metadata,
///   ordered sections, and all page titles/hierarchy so the full sidebar loads in ~1 ms without
///   downloading untouched section files.
/// - One standalone SQLite file per section (<c>&lt;SectionName&gt;.bnsec</c>) holding ONLY that
///   section's pages, ink/text documents, and embedded PDFs/images, lazily hydrated on demand.
/// - When backed by a local sync cache (<paramref name="canonicalManifestPath"/> != <paramref name="workingManifestPath"/>),
///   flushing to OneDrive writes ONLY the modified <c>.bnsec</c> section file(s) and tiny manifest,
///   dramatically reducing cloud upload/download traffic for large notebooks.
/// </summary>
public sealed class SplitNotebookStore : INotebookStore
{
    public const int CurrentFormatVersion = 2;
    public const string SectionFileExtension = ".bnsec";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private sealed class ManifestModel
    {
        public int FormatVersion { get; set; } = CurrentFormatVersion;
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "Notebook";
        public string ColorHex { get; set; } = "#3B82F6";
        public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
        public string ExportScope { get; set; } = "Notebook";
        public List<ManifestSection> Sections { get; set; } = [];
    }

    private sealed class ManifestSection
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "Section";
        public string ColorHex { get; set; } = "#0EA5E9";
        public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
        public int SortOrder { get; set; }
        public string FileName { get; set; } = string.Empty;
        public List<ManifestPage> Pages { get; set; } = [];
    }

    private sealed class ManifestPage
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Title { get; set; } = "Untitled page";
        public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
        public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
        public int SortOrder { get; set; }
        public int IndentLevel { get; set; }
    }

    private readonly object _lock = new();
    private readonly string _workingManifestPath;
    private readonly string _workingSectionsDir;
    private readonly string? _canonicalManifestPath;
    private readonly string? _canonicalSectionsDir;
    private readonly bool _useWalMode;
    private readonly string _syncStateDbPath;
    private readonly Dictionary<string, NotebookFileStore> _sectionStores = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _pageToSectionId = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dirtySectionIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _deletedCanonicalSectionFiles = new(StringComparer.OrdinalIgnoreCase);
    private ManifestModel _manifest;
    private bool _manifestDirty;

    public string FilePath { get; }
    public bool IsSplitFormat => true;

    /// <summary>
    /// Opens or creates a split-section notebook directly at <paramref name="manifestPath"/> (local mode)
    /// or backed by a separate local working cache (<paramref name="workingManifestPath"/>) for cloud sync.
    /// </summary>
    public SplitNotebookStore(
        string manifestPath,
        string? workingManifestPath = null,
        bool useWalMode = false)
    {
        string fullCanonical = Path.GetFullPath(manifestPath);
        FilePath = fullCanonical;
        _useWalMode = useWalMode;

        if (!string.IsNullOrWhiteSpace(workingManifestPath))
        {
            _canonicalManifestPath = fullCanonical;
            _canonicalSectionsDir = Path.GetDirectoryName(fullCanonical) ?? ".";
            _workingManifestPath = Path.GetFullPath(workingManifestPath);
            string workDir = Path.GetDirectoryName(_workingManifestPath) ?? ".";
            _workingSectionsDir = Path.Combine(workDir, "sections");
            _syncStateDbPath = Path.Combine(workDir, "sync_state.db");
        }
        else
        {
            _canonicalManifestPath = null;
            _canonicalSectionsDir = null;
            _workingManifestPath = fullCanonical;
            _workingSectionsDir = Path.GetDirectoryName(fullCanonical) ?? ".";
            _syncStateDbPath = Path.Combine(_workingSectionsDir, ".sync_state.db");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_workingManifestPath)!);
        Directory.CreateDirectory(_workingSectionsDir);

        _manifest = LoadOrInitializeManifest();
        RebuildPageToSectionIndex();
    }

    // ==================== STATIC DETECTION & PATH HELPERS ====================

    /// <summary>
    /// Fast O(1) sniff: returns true if <paramref name="notesFilePath"/> is a Format v2 split JSON manifest
    /// (first non-whitespace byte is '{'), false if it is a Format v1 SQLite database ("SQLite format 3\0").
    /// </summary>
    public static bool IsSplitManifestFile(string? notesFilePath)
    {
        if (string.IsNullOrWhiteSpace(notesFilePath) || !File.Exists(notesFilePath)) return false;
        try
        {
            using var fs = new FileStream(notesFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> buf = stackalloc byte[32];
            int read = fs.Read(buf);
            for (int i = 0; i < read; i++)
            {
                byte b = buf[i];
                // Skip UTF-8 BOM & ASCII whitespace
                if (i == 0 && read >= 3 && buf[0] == 0xEF && buf[1] == 0xBB && buf[2] == 0xBF)
                {
                    i = 2;
                    continue;
                }
                if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') continue;
                return b == (byte)'{';
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static string? TryReadNotebookIdReadOnly(string notesFilePath)
    {
        if (!IsSplitManifestFile(notesFilePath)) return null;
        try
        {
            string json = File.ReadAllText(notesFilePath, Encoding.UTF8);
            var m = JsonSerializer.Deserialize<ManifestModel>(json, JsonOptions);
            return string.IsNullOrWhiteSpace(m?.Id) ? null : m.Id;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Builds a clean notebook folder path: <c>&lt;parentFolder&gt;\&lt;NotebookName&gt;\&lt;NotebookName&gt;.notes</c>.
    /// </summary>
    public static string BuildSafeSplitNotebookPath(string parentFolder, string notebookName)
    {
        string cleaned = SanitizeFileName(notebookName, "Notebook");
        string nbDir = Path.Combine(parentFolder, cleaned);
        string candidateManifest = Path.Combine(nbDir, $"{cleaned}.notes");
        if (!Directory.Exists(nbDir) && !File.Exists(candidateManifest))
        {
            return candidateManifest;
        }

        for (int i = 2; i < 1000; i++)
        {
            string numberedName = $"{cleaned} ({i})";
            string dir = Path.Combine(parentFolder, numberedName);
            string manifest = Path.Combine(dir, $"{numberedName}.notes");
            if (!Directory.Exists(dir) && !File.Exists(manifest))
            {
                return manifest;
            }
        }

        string unique = $"{cleaned}-{Guid.NewGuid():N}";
        return Path.Combine(parentFolder, unique, $"{unique}.notes");
    }

    private static string SanitizeFileName(string? name, string fallback)
    {
        var invalid = Path.GetInvalidFileNameChars();
        string raw = (name ?? string.Empty).Trim();
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            sb.Append(invalid.Contains(c) ? '_' : c);
        }
        string cleaned = sb.ToString().Trim().TrimEnd('.');
        if (cleaned.Length > 80) cleaned = cleaned[..80].Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    // ==================== MANIFEST PERSISTENCE ====================

    private ManifestModel LoadOrInitializeManifest()
    {
        if (File.Exists(_workingManifestPath) && IsSplitManifestFile(_workingManifestPath))
        {
            var m = TryReadManifestFile(_workingManifestPath);
            if (m != null)
            {
                // If canonical manifest exists and is newer/changed, merge any newly added sections/pages from canonical
                if (_canonicalManifestPath != null &&
                    File.Exists(_canonicalManifestPath) &&
                    IsSplitManifestFile(_canonicalManifestPath))
                {
                    var canon = TryReadManifestFile(_canonicalManifestPath);
                    if (canon != null)
                    {
                        MergeManifestMetadata(m, canon);
                    }
                }
                return m;
            }
        }

        if (_canonicalManifestPath != null &&
            File.Exists(_canonicalManifestPath) &&
            IsSplitManifestFile(_canonicalManifestPath))
        {
            var canon = TryReadManifestFile(_canonicalManifestPath);
            if (canon != null)
            {
                WriteManifestAtomic(_workingManifestPath, canon);
                return canon;
            }
        }

        var fresh = new ManifestModel
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = Path.GetFileNameWithoutExtension(FilePath),
            ColorHex = "#3B82F6",
            CreatedAtUtc = DateTime.UtcNow
        };
        WriteManifestAtomic(_workingManifestPath, fresh);
        _manifestDirty = true;
        return fresh;
    }

    private static ManifestModel? TryReadManifestFile(string path)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                string json = File.ReadAllText(path, Encoding.UTF8);
                return JsonSerializer.Deserialize<ManifestModel>(json, JsonOptions);
            }
            catch (IOException) when (attempt < 3)
            {
                Thread.Sleep(40 * (attempt + 1));
            }
            catch
            {
                return null;
            }
        }
        return null;
    }

    private static void WriteManifestAtomic(string path, ManifestModel manifest)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        string tmp = Path.Combine(dir ?? ".", $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            string json = JsonSerializer.Serialize(manifest, JsonOptions);
            File.WriteAllText(tmp, json, Encoding.UTF8);
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    File.Move(tmp, path, overwrite: true);
                    return;
                }
                catch (IOException) when (attempt < 4)
                {
                    Thread.Sleep(50 * (attempt + 1));
                }
            }
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    private void SaveWorkingManifestLocked()
    {
        WriteManifestAtomic(_workingManifestPath, _manifest);
        _manifestDirty = true;
    }

    private static bool MergeManifestMetadata(ManifestModel target, ManifestModel source)
    {
        bool changed = false;
        var targetSecById = target.Sections.ToDictionary(s => s.Id, StringComparer.Ordinal);
        foreach (var srcSec in source.Sections)
        {
            if (!targetSecById.TryGetValue(srcSec.Id, out var dstSec))
            {
                dstSec = new ManifestSection
                {
                    Id = srcSec.Id,
                    Name = srcSec.Name,
                    ColorHex = srcSec.ColorHex,
                    CreatedAtUtc = srcSec.CreatedAtUtc,
                    SortOrder = srcSec.SortOrder,
                    FileName = srcSec.FileName,
                    Pages = srcSec.Pages.Select(p => new ManifestPage
                    {
                        Id = p.Id,
                        Title = p.Title,
                        CreatedAtUtc = p.CreatedAtUtc,
                        UpdatedAtUtc = p.UpdatedAtUtc,
                        SortOrder = p.SortOrder,
                        IndentLevel = p.IndentLevel
                    }).ToList()
                };
                target.Sections.Add(dstSec);
                targetSecById[dstSec.Id] = dstSec;
                changed = true;
            }
            else
            {
                if (string.IsNullOrWhiteSpace(dstSec.FileName) && !string.IsNullOrWhiteSpace(srcSec.FileName))
                {
                    dstSec.FileName = srcSec.FileName;
                    changed = true;
                }
                var dstPageById = dstSec.Pages.ToDictionary(p => p.Id, StringComparer.Ordinal);
                foreach (var sp in srcSec.Pages)
                {
                    if (!dstPageById.TryGetValue(sp.Id, out var dp))
                    {
                        dstSec.Pages.Add(new ManifestPage
                        {
                            Id = sp.Id,
                            Title = sp.Title,
                            CreatedAtUtc = sp.CreatedAtUtc,
                            UpdatedAtUtc = sp.UpdatedAtUtc,
                            SortOrder = sp.SortOrder,
                            IndentLevel = sp.IndentLevel
                        });
                        changed = true;
                    }
                    else if (sp.UpdatedAtUtc > dp.UpdatedAtUtc)
                    {
                        dp.Title = sp.Title;
                        dp.UpdatedAtUtc = sp.UpdatedAtUtc;
                        dp.SortOrder = sp.SortOrder;
                        dp.IndentLevel = sp.IndentLevel;
                        changed = true;
                    }
                }
            }
        }
        return changed;
    }

    private void RebuildPageToSectionIndex()
    {
        _pageToSectionId.Clear();
        foreach (var sec in _manifest.Sections)
        {
            foreach (var p in sec.Pages)
            {
                _pageToSectionId[p.Id] = sec.Id;
            }
        }
    }

    private string AllocateUniqueSectionFileNameLocked(string sectionName, string sectionId)
    {
        string baseName = SanitizeFileName(sectionName, "Section");
        var used = new HashSet<string>(_manifest.Sections.Select(s => s.FileName), StringComparer.OrdinalIgnoreCase);
        string candidate = $"{baseName}{SectionFileExtension}";
        if (!used.Contains(candidate) &&
            !File.Exists(Path.Combine(_workingSectionsDir, candidate)) &&
            (_canonicalSectionsDir == null || !File.Exists(Path.Combine(_canonicalSectionsDir, candidate))))
        {
            return candidate;
        }

        for (int i = 2; i < 1000; i++)
        {
            string numbered = $"{baseName} ({i}){SectionFileExtension}";
            if (!used.Contains(numbered) &&
                !File.Exists(Path.Combine(_workingSectionsDir, numbered)) &&
                (_canonicalSectionsDir == null || !File.Exists(Path.Combine(_canonicalSectionsDir, numbered))))
            {
                return numbered;
            }
        }

        return $"{baseName}_{sectionId[..Math.Min(8, sectionId.Length)]}{SectionFileExtension}";
    }

    // ==================== LAZY PER-SECTION SQLITE HYDRATION ====================

    /// <summary>
    /// Lazily hydrates and opens ONLY the requested section's <c>.bnsec</c> SQLite store.
    /// Untouched sections in the notebook are never opened or downloaded from OneDrive!
    /// </summary>
    private NotebookFileStore EnsureSectionStoreLocked(string sectionId, bool createIfMissing = true)
    {
        if (_sectionStores.TryGetValue(sectionId, out var existing))
        {
            return existing;
        }

        var sec = _manifest.Sections.FirstOrDefault(s => s.Id == sectionId);
        if (sec == null)
        {
            if (!createIfMissing)
            {
                throw new KeyNotFoundException($"Section '{sectionId}' not found in split notebook '{_manifest.Name}'.");
            }
            sec = new ManifestSection
            {
                Id = sectionId,
                Name = "Section",
                ColorHex = "#0EA5E9",
                CreatedAtUtc = DateTime.UtcNow,
                SortOrder = _manifest.Sections.Count
            };
            sec.FileName = AllocateUniqueSectionFileNameLocked(sec.Name, sec.Id);
            _manifest.Sections.Add(sec);
            SaveWorkingManifestLocked();
        }

        if (string.IsNullOrWhiteSpace(sec.FileName))
        {
            sec.FileName = AllocateUniqueSectionFileNameLocked(sec.Name, sec.Id);
            SaveWorkingManifestLocked();
        }

        string workingSecPath = Path.Combine(_workingSectionsDir, sec.FileName);
        if (_canonicalSectionsDir != null)
        {
            string canonicalSecPath = Path.Combine(_canonicalSectionsDir, sec.FileName);
            string stampPath = workingSecPath + ".stamp";
            bool workingExisted = File.Exists(workingSecPath);

            if (!workingExisted && File.Exists(canonicalSecPath))
            {
                // Copy ONLY this single section's .bnsec file into local WAL SyncCache
                CopyFileWithRetry(canonicalSecPath, workingSecPath);
                WriteFileStamp(canonicalSecPath, stampPath);
            }

            var secStore = new NotebookFileStore(workingSecPath, useWalMode: _useWalMode);
            if (workingExisted &&
                File.Exists(canonicalSecPath) &&
                !Sync.NotebookSyncEngine.IsCloudPlaceholderFile(canonicalSecPath) &&
                !FileStampMatches(canonicalSecPath, stampPath))
            {
                try
                {
                    var canonSecStore = new NotebookFileStore(canonicalSecPath);
                    Sync.NotebookSyncMerger.MergeNotebookStores(secStore, canonSecStore);
                    WriteFileStamp(canonicalSecPath, stampPath);
                }
                catch { }
            }

            EnsureSectionRowExists(secStore, sec);
            _sectionStores[sectionId] = secStore;
            return secStore;
        }
        else
        {
            var secStore = new NotebookFileStore(workingSecPath, useWalMode: _useWalMode);
            EnsureSectionRowExists(secStore, sec);
            _sectionStores[sectionId] = secStore;
            return secStore;
        }
    }

    private void EnsureSectionRowExists(NotebookFileStore secStore, ManifestSection sec)
    {
        secStore.UpsertSection(new Section
        {
            Id = sec.Id,
            NotebookId = _manifest.Id,
            Name = sec.Name,
            ColorHex = sec.ColorHex,
            CreatedAtUtc = sec.CreatedAtUtc,
            SortOrder = sec.SortOrder
        });
    }

    private NotebookFileStore? TryGetStoreForPageLocked(string? pageId)
    {
        if (string.IsNullOrWhiteSpace(pageId)) return null;
        if (_pageToSectionId.TryGetValue(pageId, out var secId))
        {
            return EnsureSectionStoreLocked(secId);
        }
        return null;
    }

    private NotebookFileStore GetFallbackSectionStoreLocked()
    {
        var first = _manifest.Sections.FirstOrDefault();
        if (first != null) return EnsureSectionStoreLocked(first.Id);
        var created = CreateSectionInternalLocked(_manifest.Id, "Quick Notes", "#0EA5E9");
        return EnsureSectionStoreLocked(created.Id);
    }

    public void WarmSection(string sectionId)
    {
        if (string.IsNullOrWhiteSpace(sectionId)) return;
        lock (_lock)
        {
            if (_manifest.Sections.Any(s => s.Id == sectionId))
            {
                EnsureSectionStoreLocked(sectionId);
            }
        }
    }

    public bool IsSectionHydratedLocally(string sectionId)
    {
        lock (_lock)
        {
            if (_sectionStores.ContainsKey(sectionId)) return true;
            var sec = _manifest.Sections.FirstOrDefault(s => s.Id == sectionId);
            if (sec == null || string.IsNullOrWhiteSpace(sec.FileName)) return false;
            string path = Path.Combine(_workingSectionsDir, sec.FileName);
            return File.Exists(path) && new FileInfo(path).Length > 0;
        }
    }

    public string? GetCanonicalSectionFilePath(string sectionId)
    {
        lock (_lock)
        {
            var sec = _manifest.Sections.FirstOrDefault(s => s.Id == sectionId);
            if (sec == null || string.IsNullOrWhiteSpace(sec.FileName)) return null;
            string dir = _canonicalSectionsDir ?? _workingSectionsDir;
            return Path.Combine(dir, sec.FileName);
        }
    }

    public IReadOnlyList<(string SectionId, string FileName)> GetAllSectionFiles()
    {
        lock (_lock)
        {
            return _manifest.Sections
                .Where(s => !string.IsNullOrWhiteSpace(s.FileName))
                .Select(s => (s.Id, s.FileName))
                .ToList();
        }
    }

    /// <summary>
    /// Merges a OneDrive section conflict file (e.g. <c>Mechanics-PC2.bnsec</c>) directly into the matching section store.
    /// </summary>
    public (bool HierarchyChanged, HashSet<string> ChangedPages) MergeSectionConflictFile(string sectionId, string conflictBnsecPath)
    {
        lock (_lock)
        {
            var secStore = EnsureSectionStoreLocked(sectionId);
            var conflictStore = new NotebookFileStore(conflictBnsecPath);
            var (hierChanged, changedPages) = Sync.NotebookSyncMerger.MergeNotebookStores(secStore, conflictStore);

            // Sync merged page metadata back into manifest
            var reloadedSec = secStore.LoadNotebook().Sections.FirstOrDefault(s => s.Id == sectionId)
                              ?? secStore.LoadNotebook().Sections.FirstOrDefault();
            if (reloadedSec != null)
            {
                var mSec = _manifest.Sections.FirstOrDefault(s => s.Id == sectionId);
                if (mSec != null)
                {
                    mSec.Pages = reloadedSec.Pages
                        .OrderBy(p => p.SortOrder)
                        .Select(p => new ManifestPage
                        {
                            Id = p.Id,
                            Title = p.Title,
                            CreatedAtUtc = p.CreatedAtUtc,
                            UpdatedAtUtc = p.UpdatedAtUtc,
                            SortOrder = p.SortOrder,
                            IndentLevel = p.IndentLevel
                        }).ToList();
                    RebuildPageToSectionIndex();
                    SaveWorkingManifestLocked();
                }
            }

            _dirtySectionIds.Add(sectionId);
            return (hierChanged, changedPages);
        }
    }

    // ==================== INotebookStore IMPLEMENTATION ====================

    public Notebook LoadNotebook()
    {
        lock (_lock)
        {
            // Reads ONLY from in-memory manifest (~0.1 ms, zero .bnsec disk/OneDrive I/O!)
            var nb = new Notebook
            {
                Id = _manifest.Id,
                Name = _manifest.Name,
                ColorHex = _manifest.ColorHex,
                CreatedAtUtc = _manifest.CreatedAtUtc,
                FilePath = FilePath
            };

            foreach (var ms in _manifest.Sections.OrderBy(s => s.SortOrder).ThenBy(s => s.CreatedAtUtc))
            {
                var sec = new Section
                {
                    Id = ms.Id,
                    NotebookId = nb.Id,
                    Name = ms.Name,
                    ColorHex = ms.ColorHex,
                    CreatedAtUtc = ms.CreatedAtUtc,
                    SortOrder = ms.SortOrder
                };
                foreach (var mp in ms.Pages.OrderBy(p => p.SortOrder).ThenBy(p => p.CreatedAtUtc))
                {
                    sec.Pages.Add(new NotePage
                    {
                        Id = mp.Id,
                        SectionId = sec.Id,
                        Title = mp.Title,
                        CreatedAtUtc = mp.CreatedAtUtc,
                        UpdatedAtUtc = mp.UpdatedAtUtc,
                        SortOrder = mp.SortOrder,
                        IndentLevel = mp.IndentLevel
                    });
                }
                nb.Sections.Add(sec);
            }

            return nb;
        }
    }

    public void SaveMetadata(Notebook nb)
    {
        lock (_lock)
        {
            _manifest.Id = nb.Id;
            _manifest.Name = nb.Name;
            _manifest.ColorHex = nb.ColorHex;
            _manifest.CreatedAtUtc = nb.CreatedAtUtc;
            SaveWorkingManifestLocked();
        }
    }

    public void SetExportScope(ExportScope scope)
    {
        lock (_lock)
        {
            _manifest.ExportScope = scope.ToString();
            SaveWorkingManifestLocked();
        }
    }

    public ExportScope GetExportScope()
    {
        lock (_lock)
        {
            return Enum.TryParse<ExportScope>(_manifest.ExportScope, ignoreCase: true, out var parsed)
                ? parsed
                : ExportScope.Notebook;
        }
    }

    public Section? LoadSectionById(string sectionId, string notebookId)
    {
        lock (_lock)
        {
            var ms = _manifest.Sections.FirstOrDefault(s => s.Id == sectionId);
            if (ms == null) return null;
            return new Section
            {
                Id = ms.Id,
                NotebookId = notebookId,
                Name = ms.Name,
                ColorHex = ms.ColorHex,
                CreatedAtUtc = ms.CreatedAtUtc,
                SortOrder = ms.SortOrder
            };
        }
    }

    public NotePage? LoadPageById(string pageId)
    {
        lock (_lock)
        {
            if (!_pageToSectionId.TryGetValue(pageId, out var secId)) return null;
            var ms = _manifest.Sections.FirstOrDefault(s => s.Id == secId);
            var mp = ms?.Pages.FirstOrDefault(p => p.Id == pageId);
            if (mp == null) return null;
            return new NotePage
            {
                Id = mp.Id,
                SectionId = secId,
                Title = mp.Title,
                CreatedAtUtc = mp.CreatedAtUtc,
                UpdatedAtUtc = mp.UpdatedAtUtc,
                SortOrder = mp.SortOrder,
                IndentLevel = mp.IndentLevel
            };
        }
    }

    public Section CreateSection(string notebookId, string name, string colorHex = "#0EA5E9")
    {
        lock (_lock)
        {
            return CreateSectionInternalLocked(notebookId, name, colorHex);
        }
    }

    private Section CreateSectionInternalLocked(string notebookId, string name, string colorHex)
    {
        var sec = new Section
        {
            NotebookId = notebookId,
            Name = name,
            ColorHex = colorHex,
            CreatedAtUtc = DateTime.UtcNow,
            SortOrder = _manifest.Sections.Count == 0 ? 0 : _manifest.Sections.Max(s => s.SortOrder) + 1
        };

        var ms = new ManifestSection
        {
            Id = sec.Id,
            Name = sec.Name,
            ColorHex = sec.ColorHex,
            CreatedAtUtc = sec.CreatedAtUtc,
            SortOrder = sec.SortOrder,
            FileName = AllocateUniqueSectionFileNameLocked(sec.Name, sec.Id)
        };

        _manifest.Sections.Add(ms);
        SaveWorkingManifestLocked();

        var secStore = EnsureSectionStoreLocked(sec.Id);
        EnsureSectionRowExists(secStore, ms);
        _dirtySectionIds.Add(sec.Id);
        return sec;
    }

    public void InsertExistingSection(Section sec)
    {
        UpsertSection(sec);
    }

    public void UpsertSection(Section sec)
    {
        lock (_lock)
        {
            var ms = _manifest.Sections.FirstOrDefault(s => s.Id == sec.Id);
            if (ms == null)
            {
                ms = new ManifestSection
                {
                    Id = sec.Id,
                    Name = sec.Name,
                    ColorHex = sec.ColorHex,
                    CreatedAtUtc = sec.CreatedAtUtc,
                    SortOrder = sec.SortOrder,
                    FileName = AllocateUniqueSectionFileNameLocked(sec.Name, sec.Id)
                };
                _manifest.Sections.Add(ms);
            }
            else
            {
                ms.Name = sec.Name;
                ms.ColorHex = sec.ColorHex;
                ms.SortOrder = sec.SortOrder;
            }
            SaveWorkingManifestLocked();

            if (_sectionStores.TryGetValue(sec.Id, out var secStore))
            {
                EnsureSectionRowExists(secStore, ms);
                _dirtySectionIds.Add(sec.Id);
            }
        }
    }

    public void RenameSection(string sectionId, string newName)
    {
        lock (_lock)
        {
            var ms = _manifest.Sections.FirstOrDefault(s => s.Id == sectionId);
            if (ms == null) return;
            ms.Name = newName;
            // Intentionally keep ms.FileName stable so renaming a section updates ONLY the tiny ~2 KB manifest
            // instead of forcing OneDrive to delete & re-upload a 30 MB .bnsec file!
            SaveWorkingManifestLocked();
            if (_sectionStores.TryGetValue(sectionId, out var secStore))
            {
                secStore.RenameSection(sectionId, newName);
            }
        }
    }

    public void SetSectionColor(string sectionId, string colorHex)
    {
        lock (_lock)
        {
            var ms = _manifest.Sections.FirstOrDefault(s => s.Id == sectionId);
            if (ms == null) return;
            ms.ColorHex = colorHex;
            SaveWorkingManifestLocked();
            if (_sectionStores.TryGetValue(sectionId, out var secStore))
            {
                secStore.SetSectionColor(sectionId, colorHex);
            }
        }
    }

    public void SaveNotebookSectionOrder(IReadOnlyList<Section> orderedSections)
    {
        if (orderedSections.Count == 0) return;
        lock (_lock)
        {
            var byId = _manifest.Sections.ToDictionary(s => s.Id, StringComparer.Ordinal);
            var reordered = new List<ManifestSection>(_manifest.Sections.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < orderedSections.Count; i++)
            {
                var sec = orderedSections[i];
                sec.SortOrder = i;
                if (byId.TryGetValue(sec.Id, out var ms) && seen.Add(sec.Id))
                {
                    ms.SortOrder = i;
                    reordered.Add(ms);
                }
            }

            foreach (var ms in _manifest.Sections)
            {
                if (seen.Add(ms.Id))
                {
                    ms.SortOrder = reordered.Count;
                    reordered.Add(ms);
                }
            }

            _manifest.Sections = reordered;
            // Only updates the ~2 KB manifest — zero .bnsec section files touched or re-uploaded!
            SaveWorkingManifestLocked();
        }
    }

    public void DeleteSection(string sectionId)
    {
        lock (_lock)
        {
            var ms = _manifest.Sections.FirstOrDefault(s => s.Id == sectionId);
            if (ms == null) return;

            foreach (var p in ms.Pages)
            {
                _pageToSectionId.Remove(p.Id);
            }

            _manifest.Sections.Remove(ms);
            _sectionStores.Remove(sectionId);
            _dirtySectionIds.Remove(sectionId);

            if (!string.IsNullOrWhiteSpace(ms.FileName))
            {
                string workFile = Path.Combine(_workingSectionsDir, ms.FileName);
                TryDeleteSectionFile(workFile);

                if (_canonicalSectionsDir != null)
                {
                    _deletedCanonicalSectionFiles.Add(ms.FileName);
                }
            }

            SaveWorkingManifestLocked();
        }
    }

    public int GetNextPageSortOrder(string sectionId)
    {
        lock (_lock)
        {
            var ms = _manifest.Sections.FirstOrDefault(s => s.Id == sectionId);
            if (ms == null || ms.Pages.Count == 0) return 0;
            return ms.Pages.Max(p => p.SortOrder) + 1;
        }
    }

    public NotePage CreatePage(string sectionId, string title = "Untitled page", int indentLevel = 0)
    {
        lock (_lock)
        {
            var secStore = EnsureSectionStoreLocked(sectionId);
            var page = secStore.CreatePage(sectionId, title, indentLevel);
            UpsertManifestPageLocked(sectionId, page);
            _dirtySectionIds.Add(sectionId);
            SaveWorkingManifestLocked();
            return page;
        }
    }

    public NotePage CreatePageWithDocument(string sectionId, string title, PageDocument doc, int indentLevel = 0)
    {
        lock (_lock)
        {
            var secStore = EnsureSectionStoreLocked(sectionId);
            var page = secStore.CreatePageWithDocument(sectionId, title, doc, indentLevel);
            UpsertManifestPageLocked(sectionId, page);
            _dirtySectionIds.Add(sectionId);
            SaveWorkingManifestLocked();
            return page;
        }
    }

    public void InsertExistingPageWithDocument(NotePage page, PageDocument doc)
    {
        lock (_lock)
        {
            // If this page previously lived in another section of this split notebook, remove it from the old section
            if (_pageToSectionId.TryGetValue(page.Id, out var oldSecId) && oldSecId != page.SectionId)
            {
                RemovePageFromSectionLocked(oldSecId, page.Id);
            }

            var secStore = EnsureSectionStoreLocked(page.SectionId);
            secStore.InsertExistingPageWithDocument(page, doc);
            UpsertManifestPageLocked(page.SectionId, page);
            _dirtySectionIds.Add(page.SectionId);
            SaveWorkingManifestLocked();
        }
    }

    public void MovePagesToSectionFast(IReadOnlyList<NotePage> pages)
    {
        if (pages.Count == 0) return;
        lock (_lock)
        {
            string targetSecId = pages[0].SectionId;
            var targetSecStore = EnsureSectionStoreLocked(targetSecId);
            var touchedSourceSections = new HashSet<string>(StringComparer.Ordinal);
            var copiedAssets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var page in pages)
            {
                if (_pageToSectionId.TryGetValue(page.Id, out var oldSecId) && oldSecId != targetSecId)
                {
                    var srcSecStore = EnsureSectionStoreLocked(oldSecId);
                    var doc = srcSecStore.LoadPageDocument(page.Id);

                    foreach (var pdf in doc.PdfPlacements)
                    {
                        if (!string.IsNullOrWhiteSpace(pdf.EmbeddedAssetId) && copiedAssets.Add(pdf.EmbeddedAssetId))
                        {
                            srcSecStore.CopyEmbeddedPdfTo(pdf.EmbeddedAssetId, targetSecStore);
                        }
                    }
                    foreach (var img in doc.Images)
                    {
                        if (!string.IsNullOrWhiteSpace(img.EmbeddedAssetId) && copiedAssets.Add(img.EmbeddedAssetId))
                        {
                            srcSecStore.CopyEmbeddedPdfTo(img.EmbeddedAssetId, targetSecStore);
                        }
                    }

                    targetSecStore.InsertExistingPageWithDocument(page, doc);
                    srcSecStore.DeletePage(page.Id);
                    RemoveManifestPageOnlyLocked(oldSecId, page.Id);
                    _dirtySectionIds.Add(oldSecId);
                    touchedSourceSections.Add(oldSecId);
                }
                else
                {
                    targetSecStore.UpsertPageMetadata(page);
                }

                UpsertManifestPageLocked(targetSecId, page);
            }

            _dirtySectionIds.Add(targetSecId);
            SaveWorkingManifestLocked();
        }
    }

    public void RenamePage(string pageId, string newTitle)
    {
        lock (_lock)
        {
            if (!_pageToSectionId.TryGetValue(pageId, out var secId)) return;
            var ms = _manifest.Sections.FirstOrDefault(s => s.Id == secId);
            var mp = ms?.Pages.FirstOrDefault(p => p.Id == pageId);
            if (mp != null)
            {
                mp.Title = newTitle;
                mp.UpdatedAtUtc = DateTime.UtcNow;
                SaveWorkingManifestLocked();
            }

            var secStore = EnsureSectionStoreLocked(secId);
            secStore.RenamePage(pageId, newTitle);
            _dirtySectionIds.Add(secId);
        }
    }

    public void SetPageIndentLevel(string pageId, int indentLevel)
    {
        lock (_lock)
        {
            if (!_pageToSectionId.TryGetValue(pageId, out var secId)) return;
            int clamped = Math.Clamp(indentLevel, 0, 2);
            var ms = _manifest.Sections.FirstOrDefault(s => s.Id == secId);
            var mp = ms?.Pages.FirstOrDefault(p => p.Id == pageId);
            if (mp != null)
            {
                mp.IndentLevel = clamped;
                SaveWorkingManifestLocked();
            }

            var secStore = EnsureSectionStoreLocked(secId);
            secStore.SetPageIndentLevel(pageId, clamped);
            _dirtySectionIds.Add(secId);
        }
    }

    public void SaveSectionPageOrder(IReadOnlyList<NotePage> orderedPages)
    {
        if (orderedPages.Count == 0) return;
        lock (_lock)
        {
            string secId = orderedPages[0].SectionId;
            var ms = _manifest.Sections.FirstOrDefault(s => s.Id == secId);
            if (ms != null)
            {
                var byId = ms.Pages.ToDictionary(p => p.Id, StringComparer.Ordinal);
                var reordered = new List<ManifestPage>(Math.Max(orderedPages.Count, ms.Pages.Count));
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < orderedPages.Count; i++)
                {
                    var p = orderedPages[i];
                    if (!seen.Add(p.Id)) continue;
                    p.SortOrder = reordered.Count;
                    if (!byId.TryGetValue(p.Id, out var mp))
                    {
                        mp = new ManifestPage
                        {
                            Id = p.Id,
                            Title = p.Title,
                            CreatedAtUtc = p.CreatedAtUtc,
                            UpdatedAtUtc = p.UpdatedAtUtc
                        };
                    }
                    mp.SortOrder = p.SortOrder;
                    mp.IndentLevel = Math.Clamp(p.IndentLevel, 0, 2);
                    reordered.Add(mp);
                    _pageToSectionId[p.Id] = secId;
                }

                // Never drop existing pages in the section if caller passed a partial subset
                foreach (var existing in ms.Pages)
                {
                    if (seen.Add(existing.Id))
                    {
                        existing.SortOrder = reordered.Count;
                        reordered.Add(existing);
                        _pageToSectionId[existing.Id] = secId;
                    }
                }

                ms.Pages = reordered;
                SaveWorkingManifestLocked();
            }

            var secStore = EnsureSectionStoreLocked(secId);
            secStore.SaveSectionPageOrder(orderedPages);
            _dirtySectionIds.Add(secId);
        }
    }

    public void DeletePage(string pageId) => DeletePages([pageId]);

    public void DeletePages(IReadOnlyList<string> pageIds)
    {
        if (pageIds.Count == 0) return;
        lock (_lock)
        {
            var bySec = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var pid in pageIds)
            {
                if (_pageToSectionId.TryGetValue(pid, out var secId))
                {
                    if (!bySec.TryGetValue(secId, out var list))
                    {
                        list = [];
                        bySec[secId] = list;
                    }
                    list.Add(pid);
                    _pageToSectionId.Remove(pid);
                    RemoveManifestPageOnlyLocked(secId, pid);
                }
            }

            foreach (var (secId, ids) in bySec)
            {
                var secStore = EnsureSectionStoreLocked(secId);
                secStore.DeletePages(ids);
                _dirtySectionIds.Add(secId);
            }

            if (bySec.Count > 0)
            {
                SaveWorkingManifestLocked();
            }
        }
    }

    public PageDocument LoadPageDocument(string pageId)
    {
        lock (_lock)
        {
            var secStore = TryGetStoreForPageLocked(pageId);
            return secStore != null ? secStore.LoadPageDocument(pageId) : new PageDocument { PageId = pageId };
        }
    }

    public void SavePageDocument(PageDocument document)
    {
        if (string.IsNullOrWhiteSpace(document.PageId)) return;
        lock (_lock)
        {
            if (!_pageToSectionId.TryGetValue(document.PageId, out var secId)) return;
            var secStore = EnsureSectionStoreLocked(secId);
            secStore.SavePageDocument(document);
            _dirtySectionIds.Add(secId);

            var ms = _manifest.Sections.FirstOrDefault(s => s.Id == secId);
            var mp = ms?.Pages.FirstOrDefault(p => p.Id == document.PageId);
            if (mp != null)
            {
                mp.UpdatedAtUtc = DateTime.UtcNow;
                // Keep working manifest timestamp current (don't even force a OneDrive manifest re-upload for pure ink edits!)
                WriteManifestAtomic(_workingManifestPath, _manifest);
            }
        }
    }

    // ==================== EMBEDDED ASSETS (PER-SECTION) ====================

    public string EmbedPdfFromFile(string sourceFilePath, string? hintPageId = null)
    {
        lock (_lock)
        {
            var secStore = TryGetStoreForPageLocked(hintPageId) ?? GetFallbackSectionStoreLocked();
            string assetId = secStore.EmbedPdfFromFile(sourceFilePath);
            MarkStoreDirtyLocked(secStore);
            return assetId;
        }
    }

    public string EmbedBytes(byte[] data, string fileName, string? hintPageId = null)
    {
        lock (_lock)
        {
            var secStore = TryGetStoreForPageLocked(hintPageId) ?? GetFallbackSectionStoreLocked();
            string assetId = secStore.EmbedBytes(data, fileName);
            MarkStoreDirtyLocked(secStore);
            return assetId;
        }
    }

    public byte[]? TryReadEmbeddedBytes(string assetId, string? hintPageId = null)
    {
        if (string.IsNullOrWhiteSpace(assetId)) return null;
        lock (_lock)
        {
            var preferred = TryGetStoreForPageLocked(hintPageId);
            if (preferred != null)
            {
                var bytes = preferred.TryReadEmbeddedBytes(assetId);
                if (bytes != null) return bytes;
            }

            // Search already-loaded section stores first (avoids hydrating untouched cloud sections)
            foreach (var secStore in _sectionStores.Values)
            {
                if (ReferenceEquals(secStore, preferred)) continue;
                var bytes = secStore.TryReadEmbeddedBytes(assetId);
                if (bytes != null) return bytes;
            }
            return null;
        }
    }

    public bool HasEmbeddedPdf(string assetId, string? hintPageId = null)
    {
        if (string.IsNullOrWhiteSpace(assetId)) return false;
        lock (_lock)
        {
            var preferred = TryGetStoreForPageLocked(hintPageId);
            if (preferred != null && preferred.HasEmbeddedPdf(assetId)) return true;

            foreach (var secStore in _sectionStores.Values)
            {
                if (ReferenceEquals(secStore, preferred)) continue;
                if (secStore.HasEmbeddedPdf(assetId)) return true;
            }
            return false;
        }
    }

    public bool TryExtractEmbeddedPdfToFile(string assetId, string destinationFilePath, string? hintPageId = null)
    {
        if (string.IsNullOrWhiteSpace(assetId)) return false;

        // Snapshot section store references under _lock, then run disk/SQLite extraction OUTSIDE _lock
        // so background PDF render/search threads never block UI saves or page loads.
        NotebookFileStore? preferred;
        List<NotebookFileStore> others;
        lock (_lock)
        {
            preferred = TryGetStoreForPageLocked(hintPageId);
            others = new List<NotebookFileStore>(_sectionStores.Count);
            foreach (var secStore in _sectionStores.Values)
            {
                if (!ReferenceEquals(secStore, preferred))
                {
                    others.Add(secStore);
                }
            }
        }

        if (preferred != null && preferred.TryExtractEmbeddedPdfToFile(assetId, destinationFilePath))
        {
            return true;
        }

        foreach (var secStore in others)
        {
            if (secStore.TryExtractEmbeddedPdfToFile(assetId, destinationFilePath)) return true;
        }
        return false;
    }

    public bool CopyEmbeddedPdfTo(string assetId, INotebookStore targetStore, string? sourceHintPageId = null, string? targetHintPageId = null)
    {
        if (string.IsNullOrWhiteSpace(assetId)) return false;
        if (targetStore.HasEmbeddedPdf(assetId, targetHintPageId)) return true;

        NotebookFileStore? srcSecStore;
        lock (_lock)
        {
            srcSecStore = TryGetStoreForPageLocked(sourceHintPageId);
            if (srcSecStore == null || !srcSecStore.HasEmbeddedPdf(assetId))
            {
                srcSecStore = _sectionStores.Values.FirstOrDefault(s => s.HasEmbeddedPdf(assetId));
            }
        }
        if (srcSecStore == null) return false;

        if (targetStore is NotebookFileStore targetSingle)
        {
            return srcSecStore.CopyEmbeddedPdfTo(assetId, targetSingle);
        }

        if (targetStore is SplitNotebookStore targetSplit)
        {
            return targetSplit.ReceiveCopiedAssetFrom(srcSecStore, assetId, targetHintPageId);
        }

        var bytes = srcSecStore.TryReadEmbeddedBytes(assetId);
        if (bytes == null) return false;
        string fileName = srcSecStore.GetEmbeddedAssetFileName(assetId) ?? "asset.bin";
        targetStore.StoreEmbeddedAsset(assetId, fileName, bytes, targetHintPageId);
        return true;
    }

    internal bool ReceiveCopiedAssetFrom(NotebookFileStore sourceSecStore, string assetId, string? targetHintPageId)
    {
        lock (_lock)
        {
            var dstSecStore = TryGetStoreForPageLocked(targetHintPageId) ?? GetFallbackSectionStoreLocked();
            if (ReferenceEquals(sourceSecStore, dstSecStore)) return true;
            bool ok = sourceSecStore.CopyEmbeddedPdfTo(assetId, dstSecStore);
            if (ok) MarkStoreDirtyLocked(dstSecStore);
            return ok;
        }
    }

    public bool HasAnyEmbeddedPdfs()
    {
        lock (_lock)
        {
            return _sectionStores.Values.Any(s => s.HasAnyEmbeddedPdfs());
        }
    }

    public bool PagesReferenceAnyEmbeddedAsset(IReadOnlyList<string> pageIds)
    {
        lock (_lock)
        {
            var bySec = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var pid in pageIds)
            {
                if (_pageToSectionId.TryGetValue(pid, out var secId))
                {
                    if (!bySec.TryGetValue(secId, out var list))
                    {
                        list = [];
                        bySec[secId] = list;
                    }
                    list.Add(pid);
                }
            }

            foreach (var (secId, ids) in bySec)
            {
                var secStore = EnsureSectionStoreLocked(secId);
                if (secStore.PagesReferenceAnyEmbeddedAsset(ids)) return true;
            }
            return false;
        }
    }

    public int PruneUnreferencedEmbeddedPdfs(bool runVacuum = true)
    {
        lock (_lock)
        {
            int totalRemoved = 0;
            // Only prune sections that have been touched/opened in this session (never download untouched sections!)
            foreach (var (secId, secStore) in _sectionStores)
            {
                int removed = secStore.PruneUnreferencedEmbeddedPdfs(runVacuum);
                if (removed > 0)
                {
                    totalRemoved += removed;
                    _dirtySectionIds.Add(secId);
                }
            }
            return totalRemoved;
        }
    }

    public List<(string AssetId, string FileName)> ListEmbeddedAssetHeaders()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<(string, string)>();
        lock (_lock)
        {
            foreach (var sec in _manifest.Sections)
            {
                var secStore = EnsureSectionStoreLocked(sec.Id);
                foreach (var item in secStore.ListEmbeddedAssetHeaders())
                {
                    if (seen.Add(item.AssetId)) list.Add(item);
                }
            }
        }
        return list;
    }

    public List<(string AssetId, string FileName, byte[] Bytes)> ReadAllEmbeddedAssets()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<(string, string, byte[])>();
        lock (_lock)
        {
            foreach (var sec in _manifest.Sections)
            {
                var secStore = EnsureSectionStoreLocked(sec.Id);
                foreach (var item in secStore.ReadAllEmbeddedAssets())
                {
                    if (seen.Add(item.AssetId)) list.Add(item);
                }
            }
        }
        return list;
    }

    public string? GetEmbeddedAssetFileName(string assetId, string? hintPageId = null)
    {
        if (string.IsNullOrWhiteSpace(assetId)) return null;
        lock (_lock)
        {
            var preferred = TryGetStoreForPageLocked(hintPageId);
            if (preferred != null)
            {
                var name = preferred.GetEmbeddedAssetFileName(assetId);
                if (name != null) return name;
            }
            foreach (var secStore in _sectionStores.Values)
            {
                if (ReferenceEquals(secStore, preferred)) continue;
                var name = secStore.GetEmbeddedAssetFileName(assetId);
                if (name != null) return name;
            }
            return null;
        }
    }

    public void StoreEmbeddedAsset(string assetId, string fileName, byte[] bytes, string? hintPageId = null)
    {
        if (string.IsNullOrWhiteSpace(assetId) || bytes.Length == 0) return;
        lock (_lock)
        {
            var secStore = TryGetStoreForPageLocked(hintPageId) ?? GetFallbackSectionStoreLocked();
            secStore.StoreEmbeddedAsset(assetId, fileName, bytes);
            MarkStoreDirtyLocked(secStore);
        }
    }

    // ==================== SYNC HELPERS ====================

    public string? GetSectionIdForPage(string pageId)
    {
        if (string.IsNullOrWhiteSpace(pageId)) return null;
        lock (_lock)
        {
            return _pageToSectionId.TryGetValue(pageId, out var secId) ? secId : null;
        }
    }

    public void UpsertPageMetadata(NotePage page)
    {
        lock (_lock)
        {
            if (_pageToSectionId.TryGetValue(page.Id, out var oldSecId) && oldSecId != page.SectionId)
            {
                if (_sectionStores.ContainsKey(oldSecId))
                {
                    RemovePageFromSectionLocked(oldSecId, page.Id);
                }
                else
                {
                    RemoveManifestPageOnlyLocked(oldSecId, page.Id);
                }
            }

            if (!_manifest.Sections.Any(s => s.Id == page.SectionId))
            {
                return;
            }

            // Update manifest immediately; only write into the section's .bnsec if it is already hydrated locally
            // (so replaying remote hierarchy metadata never triggers downloading untouched cloud sections!).
            UpsertManifestPageLocked(page.SectionId, page);
            if (_sectionStores.TryGetValue(page.SectionId, out var secStore))
            {
                secStore.UpsertPageMetadata(page);
                _dirtySectionIds.Add(page.SectionId);
            }
            SaveWorkingManifestLocked();
        }
    }

    public bool IsSyncOpApplied(string opId)
    {
        lock (_lock)
        {
            using var conn = OpenSyncStateConnectionLocked();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM SyncAppliedOps WHERE OpId = $id LIMIT 1;";
            cmd.Parameters.AddWithValue("$id", opId);
            return cmd.ExecuteScalar() != null;
        }
    }

    public void MarkSyncOpApplied(string opId)
    {
        lock (_lock)
        {
            using var conn = OpenSyncStateConnectionLocked();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT OR IGNORE INTO SyncAppliedOps (OpId, AppliedAtUtc) VALUES ($id, $ts);";
            cmd.Parameters.AddWithValue("$id", opId);
            cmd.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
    }

    public Dictionary<string, (long Ticks, string DeviceId, bool IsDeleted)> LoadPageObjectVersions(string pageId)
    {
        lock (_lock)
        {
            var secStore = TryGetStoreForPageLocked(pageId);
            return secStore != null
                ? secStore.LoadPageObjectVersions(pageId)
                : new Dictionary<string, (long, string, bool)>(StringComparer.Ordinal);
        }
    }

    public void SavePageObjectVersions(string pageId, IReadOnlyDictionary<string, (long Ticks, string DeviceId, bool IsDeleted)> versions)
    {
        if (versions.Count == 0) return;
        lock (_lock)
        {
            var secStore = TryGetStoreForPageLocked(pageId);
            if (secStore == null) return;
            secStore.SavePageObjectVersions(pageId, versions);
            MarkStoreDirtyLocked(secStore);
        }
    }

    /// <summary>
    /// Selective canonical flush: writes ONLY modified <c>.bnsec</c> section file(s) and the tiny manifest
    /// to <paramref name="destinationPath"/>, leaving untouched section files completely untouched in OneDrive!
    /// </summary>
    public void CopySnapshotToFile(string destinationPath)
    {
        string fullDest = Path.GetFullPath(destinationPath);
        string destDir = Path.GetDirectoryName(fullDest) ?? ".";
        Directory.CreateDirectory(destDir);

        List<(string SecId, string FileName, NotebookFileStore Store)> dirtySections;
        List<string> deletedFiles;
        ManifestModel? manifestToWrite = null;

        lock (_lock)
        {
            // Ensure any section whose canonical .bnsec doesn't exist yet in destDir is also flushed
            foreach (var ms in _manifest.Sections)
            {
                if (!string.IsNullOrWhiteSpace(ms.FileName) &&
                    _sectionStores.ContainsKey(ms.Id) &&
                    !File.Exists(Path.Combine(destDir, ms.FileName)))
                {
                    _dirtySectionIds.Add(ms.Id);
                }
            }

            dirtySections = [];
            foreach (string secId in _dirtySectionIds)
            {
                var ms = _manifest.Sections.FirstOrDefault(s => s.Id == secId);
                if (ms != null && !string.IsNullOrWhiteSpace(ms.FileName) &&
                    _sectionStores.TryGetValue(secId, out var secStore))
                {
                    dirtySections.Add((secId, ms.FileName, secStore));
                }
            }

            deletedFiles = _deletedCanonicalSectionFiles.ToList();

            if (_manifestDirty || !File.Exists(fullDest) || dirtySections.Count > 0 || deletedFiles.Count > 0)
            {
                // Deep clone manifest JSON so we write cleanly outside the lock
                string snapJson = JsonSerializer.Serialize(_manifest, JsonOptions);
                manifestToWrite = JsonSerializer.Deserialize<ManifestModel>(snapJson, JsonOptions);
            }
        }

        // 1. Flush ONLY the dirty .bnsec files (completely outside _lock so UI edits never block!)
        var flushedIds = new List<string>(dirtySections.Count);
        foreach (var (secId, fileName, secStore) in dirtySections)
        {
            string destSecPath = Path.Combine(destDir, fileName);
            secStore.CopySnapshotToFile(destSecPath);
            // Update local stamp so next startup skips redundant MergeNotebookStores!
            WriteFileStamp(destSecPath, Path.Combine(_workingSectionsDir, fileName) + ".stamp");
            flushedIds.Add(secId);
        }

        // 2. Delete removed .bnsec files from canonical folder
        foreach (string delFile in deletedFiles)
        {
            TryDeleteSectionFile(Path.Combine(destDir, delFile));
        }

        // 3. Atomically write the tiny (~2 KB) .notes manifest
        if (manifestToWrite != null)
        {
            WriteManifestAtomic(fullDest, manifestToWrite);
        }

        lock (_lock)
        {
            foreach (var id in flushedIds) _dirtySectionIds.Remove(id);
            foreach (var f in deletedFiles) _deletedCanonicalSectionFiles.Remove(f);
            _manifestDirty = false;
        }
    }

    // ==================== INTERNALS ====================

    internal static bool FileStampMatches(string canonicalPath, string stampPath)
    {
        try
        {
            if (!File.Exists(canonicalPath) || !File.Exists(stampPath)) return false;
            var fi = new FileInfo(canonicalPath);
            string expected = $"{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
            string actual = File.ReadAllText(stampPath).Trim();
            return string.Equals(expected, actual, StringComparison.Ordinal);
        }
        catch { return false; }
    }

    internal static void WriteFileStamp(string canonicalPath, string stampPath)
    {
        try
        {
            if (!File.Exists(canonicalPath)) return;
            var fi = new FileInfo(canonicalPath);
            File.WriteAllText(stampPath, $"{fi.Length}|{fi.LastWriteTimeUtc.Ticks}");
        }
        catch { }
    }

    private void UpsertManifestPageLocked(string sectionId, NotePage page)
    {
        var ms = _manifest.Sections.FirstOrDefault(s => s.Id == sectionId);
        if (ms == null) return;
        var mp = ms.Pages.FirstOrDefault(p => p.Id == page.Id);
        if (mp == null)
        {
            ms.Pages.Add(new ManifestPage
            {
                Id = page.Id,
                Title = page.Title,
                CreatedAtUtc = page.CreatedAtUtc,
                UpdatedAtUtc = page.UpdatedAtUtc,
                SortOrder = page.SortOrder,
                IndentLevel = Math.Clamp(page.IndentLevel, 0, 2)
            });
        }
        else
        {
            mp.Title = page.Title;
            mp.UpdatedAtUtc = page.UpdatedAtUtc;
            mp.SortOrder = page.SortOrder;
            mp.IndentLevel = Math.Clamp(page.IndentLevel, 0, 2);
        }
        _pageToSectionId[page.Id] = sectionId;
    }

    private void RemoveManifestPageOnlyLocked(string sectionId, string pageId)
    {
        var ms = _manifest.Sections.FirstOrDefault(s => s.Id == sectionId);
        ms?.Pages.RemoveAll(p => p.Id == pageId);
    }

    private void RemovePageFromSectionLocked(string sectionId, string pageId)
    {
        RemoveManifestPageOnlyLocked(sectionId, pageId);
        var secStore = EnsureSectionStoreLocked(sectionId);
        secStore.DeletePage(pageId);
        _dirtySectionIds.Add(sectionId);
    }

    private void MarkStoreDirtyLocked(NotebookFileStore store)
    {
        foreach (var (secId, s) in _sectionStores)
        {
            if (ReferenceEquals(s, store))
            {
                _dirtySectionIds.Add(secId);
                return;
            }
        }
    }

    private SqliteConnection OpenSyncStateConnectionLocked()
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = _syncStateDbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();
        var conn = new SqliteConnection(cs);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            CREATE TABLE IF NOT EXISTS SyncAppliedOps (
                OpId TEXT PRIMARY KEY,
                AppliedAtUtc TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
        return conn;
    }

    private static void CopyFileWithRetry(string sourcePath, string destPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
        string tmp = Path.Combine(Path.GetDirectoryName(destPath)!, $".{Path.GetFileName(destPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None);
                    src.CopyTo(dst, 128 * 1024);
                    break;
                }
                catch (IOException) when (attempt < 4)
                {
                    Thread.Sleep(60 * (attempt + 1));
                }
            }
            File.Move(tmp, destPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    private static void TryDeleteSectionFile(string path)
    {
        try
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + "-wal")) File.Delete(path + "-wal");
            if (File.Exists(path + "-shm")) File.Delete(path + "-shm");
        }
        catch { }
    }
}
