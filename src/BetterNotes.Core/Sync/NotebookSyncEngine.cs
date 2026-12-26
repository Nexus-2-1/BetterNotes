using System.IO.Compression;
using System.Text;
using System.Text.Json;
using BetterNotes.Core.Models;
using BetterNotes.Core.Storage;
using Microsoft.Data.Sqlite;

namespace BetterNotes.Core.Sync;

/// <summary>
/// Hybrid zero-server multi-user sync engine for cloud-synced BetterNotes notebooks.
/// Keeps a complete, portable <c>MyNotebook.notes</c> file alongside a hidden <c>.sync\&lt;notebookId&gt;\</c> folder
/// with ONE compact journal file per device (<c>devices\&lt;deviceId&gt;.sync.gz</c>) and immutable SHA-256 assets
/// (<c>assets\&lt;sha256&gt;.bin</c>).
/// <para>
/// Only activated for cloud/shared folders (OneDrive, Google Drive, Dropbox, iCloud, Nextcloud, SMB, etc.).
/// Uses deterministic LWW <c>(TimestampUtcTicks, DeviceId)</c> versioning + item-level To-Do List merging so
/// two PCs editing the same object always converge identically, with minimal file churn so OneDrive stays quiet.
/// </para>
/// </summary>
public sealed class NotebookSyncEngine : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly string[] CloudFolderMarkers =
    [
        "OneDrive", "Google Drive", "My Drive", "Dropbox", "iCloudDrive", "iCloud Drive",
        "Nextcloud", "ownCloud", "Box", "pCloud", "MEGA", "Syncthing"
    ];

    private sealed class SyncedNotebookEntry : IDisposable
    {
        public required string NotebookId { get; init; }
        public required string CanonicalNotesPath { get; init; }
        public required string SyncRootHiddenDir { get; init; }
        public required string NotebookSyncDir { get; init; }
        public required string AssetsDir { get; init; }
        public required string DevicesDir { get; init; }
        public required string OwnJournalPath { get; init; }
        public required INotebookStore WorkingStore { get; init; }

        public readonly object SyncLock = new();
        public readonly object FlushLock = new();
        public readonly Dictionary<string, PageDocument> LastEmittedPageSnapshots = new(StringComparer.Ordinal);
        public readonly Dictionary<string, Dictionary<string, (long Ticks, string DeviceId, bool IsDeleted)>> PageObjectVersions = new(StringComparer.Ordinal);
        public readonly List<SyncOperationPacket> OwnJournalOps = [];
        public DateTime LastActivityUtc { get; set; } = DateTime.UtcNow;
        public DateTime LastJournalWriteUtc { get; set; } = DateTime.MinValue;
        public bool JournalDirty { get; set; }
        public bool DirtyForCanonicalFlush { get; set; }
        public bool NeedsPoll { get; set; }
        public FileSystemWatcher? DevicesWatcher { get; set; }
        public FileSystemWatcher? ConflictWatcher { get; set; }

        public void Dispose()
        {
            try { DevicesWatcher?.Dispose(); } catch { }
            try { ConflictWatcher?.Dispose(); } catch { }
            DevicesWatcher = null;
            ConflictWatcher = null;
        }
    }

    private readonly object _entriesLock = new();
    private readonly Dictionary<string, SyncedNotebookEntry> _entries = new(StringComparer.Ordinal);
    private bool _disposed;

    public string DeviceId { get; }
    public string MachineName { get; }
    public string SyncCacheDirectory { get; }

    /// <summary>
    /// Minimum interval between writes of this device's single .sync.gz journal while editing
    /// (coalesces rapid edits into 1 tiny upload so OneDrive doesn't spam download notifications).
    /// </summary>
    public TimeSpan JournalWriteDebounce { get; set; } = TimeSpan.FromSeconds(4);

    public TimeSpan IdleFlushDelay { get; set; } = TimeSpan.FromSeconds(25);
    public TimeSpan ActiveDeviceWindow { get; set; } = TimeSpan.FromSeconds(60);

    public NotebookSyncEngine(string deviceId, string syncCacheDirectory, string? machineName = null)
    {
        DeviceId = SanitizeDeviceId(deviceId);
        MachineName = string.IsNullOrWhiteSpace(machineName) ? Environment.MachineName : machineName;
        SyncCacheDirectory = syncCacheDirectory;
        Directory.CreateDirectory(SyncCacheDirectory);
    }

    /// <summary>
    /// Returns true when <paramref name="filePath"/> resides inside a cloud-synced folder
    /// (OneDrive, Google Drive, Dropbox, iCloud, Nextcloud, Box, Syncthing) or network share (UNC).
    /// Purely local folders return false so no hidden <c>.sync</c> folder is created there.
    /// </summary>
    public static bool IsCloudOrSharedPath(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;

        string full;
        try { full = Path.GetFullPath(filePath); }
        catch { return false; }

        // Network share (\\server\share\...)
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return true;
        }

        // Check standard Windows OneDrive environment variables first
        foreach (string envName in new[] { "OneDrive", "OneDriveCommercial", "OneDriveConsumer" })
        {
            string? envPath = Environment.GetEnvironmentVariable(envName);
            if (!string.IsNullOrWhiteSpace(envPath))
            {
                string normEnv = Path.GetFullPath(envPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (full.StartsWith(normEnv + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(full, normEnv, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        // Check path segments for well-known cloud drive folder names
        string[] segments = full.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (string seg in segments)
        {
            foreach (string marker in CloudFolderMarkers)
            {
                if (seg.Equals(marker, StringComparison.OrdinalIgnoreCase) ||
                    seg.StartsWith(marker + " ", StringComparison.OrdinalIgnoreCase) ||
                    seg.StartsWith(marker + "-", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static bool HasExistingSyncFolder(string canonicalNotesPath, string notebookId)
    {
        string? dir = Path.GetDirectoryName(canonicalNotesPath);
        if (string.IsNullOrWhiteSpace(dir)) return false;
        return Directory.Exists(Path.Combine(dir, ".sync", notebookId));
    }

    /// <summary>
    /// Removes an orphaned <c>.sync\&lt;notebookId&gt;</c> folder from <paramref name="oldCanonicalNotesPath"/>'s directory,
    /// and removes the parent <c>.sync</c> folder too if it is now empty.
    /// </summary>
    public static void CleanupOrphanedSyncFolder(string? oldCanonicalNotesPath, string? notebookId)
    {
        if (string.IsNullOrWhiteSpace(oldCanonicalNotesPath) || string.IsNullOrWhiteSpace(notebookId)) return;

        try
        {
            string? dir = Path.GetDirectoryName(oldCanonicalNotesPath);
            if (string.IsNullOrWhiteSpace(dir)) return;

            string syncRoot = Path.Combine(dir, ".sync");
            string nbSyncDir = Path.Combine(syncRoot, notebookId);
            if (Directory.Exists(nbSyncDir))
            {
                Directory.Delete(nbSyncDir, recursive: true);
            }

            if (Directory.Exists(syncRoot) &&
                Directory.GetFileSystemEntries(syncRoot).Length == 0)
            {
                Directory.Delete(syncRoot, recursive: false);
            }
        }
        catch { }
    }

    public static string LoadOrCreateDeviceId(string appDataDir)
    {
        Directory.CreateDirectory(appDataDir);
        string idFile = Path.Combine(appDataDir, "sync_device_id.txt");
        try
        {
            if (File.Exists(idFile))
            {
                string existing = File.ReadAllText(idFile).Trim();
                if (!string.IsNullOrWhiteSpace(existing))
                {
                    return SanitizeDeviceId(existing);
                }
            }
        }
        catch { }

        string generated = SanitizeDeviceId($"{Environment.MachineName}_{Guid.NewGuid().ToString("N")[..8]}");
        try { File.WriteAllText(idFile, generated); } catch { }
        return generated;
    }

    public static string SanitizeDeviceId(string? raw)
    {
        string s = string.IsNullOrWhiteSpace(raw) ? Guid.NewGuid().ToString("N")[..12] : raw.Trim();
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (char.IsLetterOrDigit(c) || c == '-' || c == '_') sb.Append(c);
            else sb.Append('_');
        }
        string cleaned = sb.ToString().Trim('_');
        return string.IsNullOrWhiteSpace(cleaned) ? "Device" : cleaned;
    }

    public string GetWorkingCachePath(string notebookId)
    {
        return Path.Combine(SyncCacheDirectory, $"{notebookId}.notes");
    }

    public string GetSplitWorkingManifestPath(string notebookId)
    {
        return Path.Combine(SyncCacheDirectory, notebookId, "manifest.notes");
    }

    public bool HasLocalWorkingCache(string notebookId)
    {
        if (string.IsNullOrWhiteSpace(notebookId)) return false;
        try
        {
            string singlePath = GetWorkingCachePath(notebookId);
            if (File.Exists(singlePath) && new FileInfo(singlePath).Length > 0) return true;
            string splitPath = GetSplitWorkingManifestPath(notebookId);
            return File.Exists(splitPath) && new FileInfo(splitPath).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Detects Windows OneDrive / Cloud Files On-Demand unhydrated placeholder files
    /// whose bytes are not currently local on disk (opening them blocks until downloaded).
    /// </summary>
    public static bool IsCloudPlaceholderFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        try
        {
            if (!File.Exists(filePath)) return false;
            int attrs = (int)File.GetAttributes(filePath);
            const int FileAttrOffline = 0x00001000;
            const int FileAttrRecallOnOpen = 0x00040000;
            const int FileAttrRecallOnDataAccess = 0x00400000;
            return (attrs & (FileAttrOffline | FileAttrRecallOnOpen | FileAttrRecallOnDataAccess)) != 0;
        }
        catch
        {
            return false;
        }
    }

    public INotebookStore MountNotebook(
        string canonicalNotesPath,
        out Notebook loadedNotebook,
        string? knownNotebookId = null,
        string? prioritySectionId = null,
        bool deferRemoteSync = false)
    {
        string fullCanonical = Path.GetFullPath(canonicalNotesPath);
        string notebookDir = Path.GetDirectoryName(fullCanonical) ?? SyncCacheDirectory;
        bool canonicalIsCloudPlaceholder = IsCloudPlaceholderFile(fullCanonical);

        // Detect Format v2 split-section notebook (.notes JSON manifest + per-section .bnsec files)
        bool isSplit = !canonicalIsCloudPlaceholder && SplitNotebookStore.IsSplitManifestFile(fullCanonical);
        if (!isSplit && canonicalIsCloudPlaceholder && !string.IsNullOrWhiteSpace(knownNotebookId) &&
            File.Exists(GetSplitWorkingManifestPath(knownNotebookId)))
        {
            isSplit = true;
        }

        string? existingId = null;
        // If canonical file is a cloud-only OneDrive placeholder and we already know its NotebookId + have a local working cache,
        // do NOT open the cloud placeholder synchronously (that would trigger a blocking OneDrive download).
        if (canonicalIsCloudPlaceholder && !string.IsNullOrWhiteSpace(knownNotebookId) && HasLocalWorkingCache(knownNotebookId))
        {
            existingId = knownNotebookId;
        }
        else
        {
            existingId = NotebookFileStore.TryReadNotebookIdReadOnly(fullCanonical);
            if (string.IsNullOrWhiteSpace(existingId))
            {
                if (SplitNotebookStore.IsSplitManifestFile(fullCanonical))
                {
                    isSplit = true;
                    var bootstrapSplit = new SplitNotebookStore(fullCanonical);
                    existingId = bootstrapSplit.LoadNotebook().Id;
                }
                else
                {
                    var bootstrapStore = new NotebookFileStore(fullCanonical);
                    existingId = bootstrapStore.LoadNotebook().Id;
                }
            }
            else if (!isSplit && SplitNotebookStore.IsSplitManifestFile(fullCanonical))
            {
                isSplit = true;
            }
        }

        string notebookId = existingId;
        INotebookStore workingStore;

        if (isSplit)
        {
            // Format v2 Split-Section Sync Store:
            // Only reads the ~2 KB manifest immediately; section .bnsec files are lazily hydrated on demand!
            string workingManifestPath = GetSplitWorkingManifestPath(notebookId);
            workingStore = new SplitNotebookStore(fullCanonical, workingManifestPath: workingManifestPath, useWalMode: true);
        }
        else
        {
            string workingPath = GetWorkingCachePath(notebookId);
            string stampPath = workingPath + ".stamp";
            bool workingExisted = File.Exists(workingPath);
            if (!workingExisted && File.Exists(fullCanonical))
            {
                CopyFileWithRetry(fullCanonical, workingPath);
                SplitNotebookStore.WriteFileStamp(fullCanonical, stampPath);
            }

            // Local working cache uses WAL mode so background canonical backups (BackupDatabase)
            // never block UI page additions, saves, or page switches with SQLITE_BUSY!
            var singleStore = new NotebookFileStore(workingPath, useWalMode: true);
            if (workingExisted &&
                File.Exists(fullCanonical) &&
                !canonicalIsCloudPlaceholder &&
                !SplitNotebookStore.FileStampMatches(fullCanonical, stampPath))
            {
                try
                {
                    var canonicalStore = new NotebookFileStore(fullCanonical);
                    NotebookSyncMerger.MergeNotebookStores(singleStore, canonicalStore);
                    SplitNotebookStore.WriteFileStamp(fullCanonical, stampPath);
                }
                catch { }
            }
            workingStore = singleStore;
        }

        string hiddenSyncRoot = Path.Combine(notebookDir, ".sync");
        string nbSyncDir = Path.Combine(hiddenSyncRoot, notebookId);
        string assetsDir = Path.Combine(nbSyncDir, "assets");
        string devicesDir = Path.Combine(nbSyncDir, "devices");
        string ownJournalPath = Path.Combine(devicesDir, $"{DeviceId}.sync.gz");

        EnsureHiddenSyncDirectory(hiddenSyncRoot, nbSyncDir, assetsDir, devicesDir);

        var entry = new SyncedNotebookEntry
        {
            NotebookId = notebookId,
            CanonicalNotesPath = fullCanonical,
            SyncRootHiddenDir = hiddenSyncRoot,
            NotebookSyncDir = nbSyncDir,
            AssetsDir = assetsDir,
            DevicesDir = devicesDir,
            OwnJournalPath = ownJournalPath,
            WorkingStore = workingStore
        };

        // Load our own existing journal ops if present (keeps recent 24h ops for offline peers)
        if (File.Exists(ownJournalPath))
        {
            try
            {
                var ownJournal = ReadDeviceJournal(ownJournalPath);
                if (ownJournal != null)
                {
                    long cutoff = DateTime.UtcNow.AddHours(-24).Ticks;
                    entry.OwnJournalOps.AddRange(ownJournal.Ops.Where(o => o.TimestampUtcTicks >= cutoff));
                }
            }
            catch { }
        }

        lock (_entriesLock)
        {
            if (_entries.TryGetValue(notebookId, out var oldEntry))
            {
                oldEntry.Dispose();
            }
            _entries[notebookId] = entry;
        }

        // 0. For split-section notebooks, lazily hydrate ONLY the priority (last-opened) section first
        //    so startup never downloads untouched .bnsec files from OneDrive!
        string? startupOnlySectionId = null;
        if (workingStore.IsSplitFormat)
        {
            var preNb = workingStore.LoadNotebook();
            startupOnlySectionId = !string.IsNullOrWhiteSpace(prioritySectionId) &&
                                   preNb.Sections.Any(s => s.Id == prioritySectionId)
                ? prioritySectionId
                : preNb.Sections.FirstOrDefault()?.Id;
            if (!string.IsNullOrWhiteSpace(startupOnlySectionId))
            {
                workingStore.WarmSection(startupOnlySectionId);
            }
        }

        // 1 & 2. When deferRemoteSync is true (startup fast-path), skip blocking conflict scans & remote journal replay
        //        so the last-opened page renders immediately; the post-open background sync poll replays them seamlessly!
        if (!deferRemoteSync)
        {
            MergeOneDriveConflictCopiesInternal(entry);
            ApplyRemoteOpsInternal(entry, startupOnlySectionId);
        }

        // 3. Per-page baseline snapshots are seeded lazily on demand (when a page is loaded or saved)
        //    so mounting large notebooks never deserializes hundreds of untouched pages.
        entry.LastEmittedPageSnapshots.Clear();

        // 4. Start lightweight filesystem watchers
        StartWatchers(entry);

        loadedNotebook = workingStore.LoadNotebook();
        loadedNotebook.FilePath = fullCanonical;

        return workingStore;
    }

    public bool TryGetMountedStore(string canonicalNotesPath, out string notebookId, out INotebookStore store)
    {
        string fullCanonical = Path.GetFullPath(canonicalNotesPath);
        lock (_entriesLock)
        {
            foreach (var entry in _entries.Values)
            {
                if (string.Equals(entry.CanonicalNotesPath, fullCanonical, StringComparison.OrdinalIgnoreCase))
                {
                    notebookId = entry.NotebookId;
                    store = entry.WorkingStore;
                    return true;
                }
            }
        }

        notebookId = string.Empty;
        store = null!;
        return false;
    }

    public void SeedPageSnapshotIfMissing(string notebookId, string pageId, PageDocument doc)
    {
        if (string.IsNullOrWhiteSpace(pageId) || !TryGetEntry(notebookId, out var entry)) return;
        lock (entry.SyncLock)
        {
            if (!entry.LastEmittedPageSnapshots.ContainsKey(pageId))
            {
                entry.LastEmittedPageSnapshots[pageId] = NotebookSyncMerger.CloneDocument(doc);
            }
        }
    }

    public void EnsurePageSnapshotSeeded(string notebookId, string pageId)
    {
        if (string.IsNullOrWhiteSpace(pageId) || !TryGetEntry(notebookId, out var entry)) return;
        lock (entry.SyncLock)
        {
            if (!entry.LastEmittedPageSnapshots.ContainsKey(pageId))
            {
                entry.LastEmittedPageSnapshots[pageId] = entry.WorkingStore.LoadPageDocument(pageId);
            }
        }
    }

    public void MarkNewPageSnapshotEmpty(string notebookId, string pageId)
    {
        if (string.IsNullOrWhiteSpace(pageId) || !TryGetEntry(notebookId, out var entry)) return;
        lock (entry.SyncLock)
        {
            entry.LastEmittedPageSnapshots[pageId] = new PageDocument { PageId = pageId };
        }
    }

    public void UnmountNotebook(string notebookId, bool flushBeforeUnmount = true, bool deleteSyncFolder = false)
    {
        SyncedNotebookEntry? entry;
        lock (_entriesLock)
        {
            if (!_entries.TryGetValue(notebookId, out entry)) return;
            _entries.Remove(notebookId);
        }

        lock (entry.FlushLock)
        {
            if (flushBeforeUnmount)
            {
                bool journalDirty;
                bool canonicalDirty;
                lock (entry.SyncLock)
                {
                    journalDirty = entry.JournalDirty;
                    canonicalDirty = entry.DirtyForCanonicalFlush;
                }
                if (journalDirty) FlushOwnJournalUnderFlushLock(entry, isActive: false);
                if (canonicalDirty) TryFlushCanonicalUnderFlushLock(entry);
            }
            lock (entry.SyncLock)
            {
                entry.Dispose();
            }
            if (deleteSyncFolder)
            {
                CleanupOrphanedSyncFolder(entry.CanonicalNotesPath, entry.NotebookId);
            }
        }
    }

    public string? GetCanonicalPath(string notebookId)
    {
        lock (_entriesLock)
        {
            return _entries.TryGetValue(notebookId, out var entry) ? entry.CanonicalNotesPath : null;
        }
    }

    // ==================== LOCAL EDIT RECORDING ====================

    public void RecordAssetEmbedded(string notebookId, string assetId, byte[] bytes)
    {
        if (string.IsNullOrWhiteSpace(assetId) || bytes.Length == 0) return;
        if (!TryGetEntry(notebookId, out var entry)) return;

        lock (entry.SyncLock)
        {
            MirrorAssetToSyncFolder(entry, assetId, bytes);
            entry.DirtyForCanonicalFlush = true;
            entry.LastActivityUtc = DateTime.UtcNow;
        }
    }

    public void RecordPageDocumentSaved(string notebookId, PageDocument document, NotePage? pageMeta = null)
    {
        if (!TryGetEntry(notebookId, out var entry)) return;

        lock (entry.SyncLock)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            entry.LastEmittedPageSnapshots.TryGetValue(document.PageId, out var previous);

            var delta = NotebookSyncMerger.ComputePageDelta(
                previous,
                document,
                nowTicks,
                assetId => entry.WorkingStore.GetEmbeddedAssetFileName(assetId, document.PageId));

            foreach (string assetId in delta.ReferencedAssets.Keys)
            {
                string assetPath = Path.Combine(entry.AssetsDir, $"{assetId}.bin");
                if (!File.Exists(assetPath))
                {
                    var bytes = entry.WorkingStore.TryReadEmbeddedBytes(assetId, document.PageId);
                    if (bytes is { Length: > 0 })
                    {
                        MirrorAssetToSyncFolder(entry, assetId, bytes);
                    }
                }
            }

            bool hasPageDelta = NotebookSyncMerger.HasAnyChange(delta);
            if (!hasPageDelta && pageMeta == null)
            {
                return;
            }

            // Stamp local LWW versions so incoming older remote ops can NEVER overwrite our newer local edits
            if (hasPageDelta)
            {
                var versions = GetOrLoadPageObjectVersions(entry, document.PageId);
                var stamped = NotebookSyncMerger.RecordLocalDeltaVersions(previous, delta, DeviceId, versions);
                entry.WorkingStore.SavePageObjectVersions(document.PageId, stamped);
            }

            var packet = new SyncOperationPacket
            {
                NotebookId = notebookId,
                DeviceId = DeviceId,
                TimestampUtcTicks = nowTicks
            };

            if (pageMeta != null)
            {
                packet.PageUpserts.Add(ToSyncPageOp(pageMeta, nowTicks));
            }
            if (hasPageDelta)
            {
                packet.PageDeltas.Add(delta);
            }

            QueueOperationInternal(entry, packet);
            entry.LastEmittedPageSnapshots[document.PageId] = NotebookSyncMerger.CloneDocument(document);
        }
    }

    public void RecordNotebookMetadataChanged(string notebookId, Notebook nb)
    {
        if (!TryGetEntry(notebookId, out var entry)) return;

        lock (entry.SyncLock)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            QueueOperationInternal(entry, new SyncOperationPacket
            {
                NotebookId = notebookId,
                DeviceId = DeviceId,
                TimestampUtcTicks = nowTicks,
                NotebookMeta = new SyncNotebookMetaOp
                {
                    Name = nb.Name,
                    ColorHex = nb.ColorHex,
                    UpdatedAtUtcTicks = nowTicks
                }
            });
        }
    }

    public void RecordSectionUpserted(string notebookId, Section sec)
    {
        if (!TryGetEntry(notebookId, out var entry)) return;

        lock (entry.SyncLock)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            QueueOperationInternal(entry, new SyncOperationPacket
            {
                NotebookId = notebookId,
                DeviceId = DeviceId,
                TimestampUtcTicks = nowTicks,
                SectionUpserts =
                [
                    new SyncSectionOp
                    {
                        Id = sec.Id,
                        NotebookId = notebookId,
                        Name = sec.Name,
                        ColorHex = sec.ColorHex,
                        CreatedAtUtc = sec.CreatedAtUtc,
                        SortOrder = sec.SortOrder,
                        UpdatedAtUtcTicks = nowTicks
                    }
                ]
            });
        }
    }

    public void RecordSectionsUpserted(string notebookId, IReadOnlyList<Section> sections)
    {
        if (sections.Count == 0 || !TryGetEntry(notebookId, out var entry)) return;

        lock (entry.SyncLock)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            QueueOperationInternal(entry, new SyncOperationPacket
            {
                NotebookId = notebookId,
                DeviceId = DeviceId,
                TimestampUtcTicks = nowTicks,
                SectionUpserts = sections.Select(sec => new SyncSectionOp
                {
                    Id = sec.Id,
                    NotebookId = notebookId,
                    Name = sec.Name,
                    ColorHex = sec.ColorHex,
                    CreatedAtUtc = sec.CreatedAtUtc,
                    SortOrder = sec.SortOrder,
                    UpdatedAtUtcTicks = nowTicks
                }).ToList()
            });
        }
    }

    public void RecordSectionDeleted(string notebookId, string sectionId)
    {
        if (!TryGetEntry(notebookId, out var entry)) return;

        lock (entry.SyncLock)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            QueueOperationInternal(entry, new SyncOperationPacket
            {
                NotebookId = notebookId,
                DeviceId = DeviceId,
                TimestampUtcTicks = nowTicks,
                DeletedSections = [new SyncDeletedEntity { Id = sectionId, DeletedAtUtcTicks = nowTicks }]
            });
        }
    }

    public void RecordPageMetadataUpserted(string notebookId, NotePage page)
    {
        if (!TryGetEntry(notebookId, out var entry)) return;

        lock (entry.SyncLock)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            QueueOperationInternal(entry, new SyncOperationPacket
            {
                NotebookId = notebookId,
                DeviceId = DeviceId,
                TimestampUtcTicks = nowTicks,
                PageUpserts = [ToSyncPageOp(page, nowTicks)]
            });
        }
    }

    public void RecordPagesMetadataUpserted(string notebookId, IReadOnlyList<NotePage> pages)
    {
        if (pages.Count == 0 || !TryGetEntry(notebookId, out var entry)) return;

        lock (entry.SyncLock)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            QueueOperationInternal(entry, new SyncOperationPacket
            {
                NotebookId = notebookId,
                DeviceId = DeviceId,
                TimestampUtcTicks = nowTicks,
                PageUpserts = pages.Select(p => ToSyncPageOp(p, nowTicks)).ToList()
            });
        }
    }

    public void RecordPageDeleted(string notebookId, string pageId)
    {
        if (!TryGetEntry(notebookId, out var entry)) return;

        lock (entry.SyncLock)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            entry.LastEmittedPageSnapshots.Remove(pageId);
            QueueOperationInternal(entry, new SyncOperationPacket
            {
                NotebookId = notebookId,
                DeviceId = DeviceId,
                TimestampUtcTicks = nowTicks,
                DeletedPages = [new SyncDeletedEntity { Id = pageId, DeletedAtUtcTicks = nowTicks }]
            });
        }
    }

    // ==================== PERIODIC SYNC TICK & LEADER FLUSH ====================

    public List<SyncCycleResult> PollAllNotebooks(bool allowIdleCanonicalFlush = true)
    {
        List<SyncedNotebookEntry> snapshot;
        lock (_entriesLock)
        {
            snapshot = _entries.Values.ToList();
        }

        var results = new List<SyncCycleResult>(snapshot.Count);
        foreach (var entry in snapshot)
        {
            results.Add(PollEntry(entry, allowIdleCanonicalFlush));
        }
        return results;
    }

    public SyncCycleResult? PollNotebook(string notebookId, bool allowIdleCanonicalFlush = true)
    {
        if (!TryGetEntry(notebookId, out var entry)) return null;
        return PollEntry(entry, allowIdleCanonicalFlush);
    }

    private SyncCycleResult PollEntry(SyncedNotebookEntry entry, bool allowIdleCanonicalFlush)
    {
        var result = new SyncCycleResult { NotebookId = entry.NotebookId };

        // All disk / OneDrive I/O runs under FlushLock (NOT SyncLock) so UI page adds, saves,
        // and page switches NEVER block waiting for a multi-second OneDrive flush or backup!
        lock (entry.FlushLock)
        {
            bool shouldWriteJournal;
            lock (entry.SyncLock)
            {
                entry.NeedsPoll = false;
                shouldWriteJournal = entry.JournalDirty &&
                                     (DateTime.UtcNow - entry.LastJournalWriteUtc) >= JournalWriteDebounce;
            }

            // 1. Flush any pending local journal ops to our single <deviceId>.sync.gz file (debounced)
            if (shouldWriteJournal)
            {
                FlushOwnJournalUnderFlushLock(entry, isActive: true);
            }

            // 2. Detect & auto-merge any OneDrive conflict copies (<Notebook>-PC2.notes)
            var (mergedConflicts, conflictHierChanged, conflictPages) = MergeOneDriveConflictCopiesInternal(entry);
            result.MergedConflictCopies = mergedConflicts;
            result.HierarchyChanged |= conflictHierChanged;
            foreach (var pid in conflictPages) result.ChangedPageIds.Add(pid);

            // 3. Apply any new remote ops from other devices' <deviceId>.sync.gz journals
            var (appliedOps, opsHierChanged, opsPages) = ApplyRemoteOpsInternal(entry);
            result.AppliedRemoteOps = appliedOps;
            result.HierarchyChanged |= opsHierChanged;
            foreach (var pid in opsPages) result.ChangedPageIds.Add(pid);

            // 4. Single-leader idle flush to canonical .notes file (runs completely outside SyncLock!)
            bool shouldFlushCanonical;
            lock (entry.SyncLock)
            {
                shouldFlushCanonical = allowIdleCanonicalFlush &&
                                       entry.DirtyForCanonicalFlush &&
                                       !entry.JournalDirty &&
                                       (DateTime.UtcNow - entry.LastActivityUtc) >= IdleFlushDelay;
            }
            if (shouldFlushCanonical && IsElectedLeaderInternal(entry))
            {
                if (TryFlushCanonicalUnderFlushLock(entry))
                {
                    result.FlushedToCanonicalNotes = true;
                    lock (entry.SyncLock)
                    {
                        PruneOldOwnJournalOpsInternal(entry);
                    }
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Flushes all pending journals and writes every dirty notebook to its canonical <c>.notes</c> file immediately.
    /// Called on normal close, crash handlers, and ProcessExit so 0% work is ever lost.
    /// </summary>
    public void FlushAllOnShutdown(bool forceFlushAll = false)
    {
        List<SyncedNotebookEntry> snapshot;
        lock (_entriesLock)
        {
            snapshot = _entries.Values.ToList();
        }

        foreach (var entry in snapshot)
        {
            try
            {
                lock (entry.FlushLock)
                {
                    bool writeJournal;
                    bool flushCanonical;
                    lock (entry.SyncLock)
                    {
                        writeJournal = entry.JournalDirty;
                        flushCanonical = entry.DirtyForCanonicalFlush || forceFlushAll;
                    }
                    if (writeJournal)
                    {
                        FlushOwnJournalUnderFlushLock(entry, isActive: false);
                    }
                    if (flushCanonical)
                    {
                        TryFlushCanonicalUnderFlushLock(entry);
                    }
                }
            }
            catch { }
        }
    }

    public void FlushAllJournalsNow()
    {
        List<SyncedNotebookEntry> snapshot;
        lock (_entriesLock)
        {
            snapshot = _entries.Values.ToList();
        }

        foreach (var entry in snapshot)
        {
            lock (entry.FlushLock)
            {
                bool dirty;
                lock (entry.SyncLock) dirty = entry.JournalDirty;
                if (dirty)
                {
                    FlushOwnJournalUnderFlushLock(entry, isActive: true);
                }
            }
        }
    }

    // ==================== INTERNALS ====================

    private bool TryGetEntry(string notebookId, out SyncedNotebookEntry entry)
    {
        lock (_entriesLock)
        {
            return _entries.TryGetValue(notebookId, out entry!);
        }
    }

    private Dictionary<string, (long Ticks, string DeviceId, bool IsDeleted)> GetOrLoadPageObjectVersions(
        SyncedNotebookEntry entry,
        string pageId)
    {
        if (!entry.PageObjectVersions.TryGetValue(pageId, out var map))
        {
            map = entry.WorkingStore.LoadPageObjectVersions(pageId);
            entry.PageObjectVersions[pageId] = map;
        }
        return map;
    }

    private static void EnsureHiddenSyncDirectory(
        string hiddenSyncRoot,
        string nbSyncDir,
        string assetsDir,
        string devicesDir)
    {
        bool rootCreated = !Directory.Exists(hiddenSyncRoot);
        Directory.CreateDirectory(hiddenSyncRoot);
        if (rootCreated || (File.GetAttributes(hiddenSyncRoot) & FileAttributes.Hidden) == 0)
        {
            try
            {
                File.SetAttributes(hiddenSyncRoot, File.GetAttributes(hiddenSyncRoot) | FileAttributes.Hidden);
            }
            catch { }
        }

        Directory.CreateDirectory(nbSyncDir);
        Directory.CreateDirectory(assetsDir);
        Directory.CreateDirectory(devicesDir);
    }

    private static void SeedPageSnapshots(SyncedNotebookEntry entry)
    {
        entry.LastEmittedPageSnapshots.Clear();
        var nb = entry.WorkingStore.LoadNotebook();
        foreach (var sec in nb.Sections)
        {
            foreach (var page in sec.Pages)
            {
                entry.LastEmittedPageSnapshots[page.Id] = entry.WorkingStore.LoadPageDocument(page.Id);
            }
        }
    }

    private void StartWatchers(SyncedNotebookEntry entry)
    {
        try
        {
            var devWatcher = new FileSystemWatcher(entry.DevicesDir, "*.sync.gz")
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime
            };
            devWatcher.Created += (_, _) => entry.NeedsPoll = true;
            devWatcher.Changed += (_, _) => entry.NeedsPoll = true;
            devWatcher.Renamed += (_, _) => entry.NeedsPoll = true;
            devWatcher.EnableRaisingEvents = true;
            entry.DevicesWatcher = devWatcher;
        }
        catch { }

        try
        {
            string? parentDir = Path.GetDirectoryName(entry.CanonicalNotesPath);
            if (!string.IsNullOrWhiteSpace(parentDir) && Directory.Exists(parentDir))
            {
                var confWatcher = new FileSystemWatcher(parentDir, "*.notes")
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime
                };
                confWatcher.Created += (_, _) => entry.NeedsPoll = true;
                confWatcher.Renamed += (_, _) => entry.NeedsPoll = true;
                confWatcher.EnableRaisingEvents = true;
                entry.ConflictWatcher = confWatcher;
            }
        }
        catch { }
    }

    private void QueueOperationInternal(SyncedNotebookEntry entry, SyncOperationPacket packet)
    {
        entry.OwnJournalOps.Add(packet);
        entry.WorkingStore.MarkSyncOpApplied(packet.OpId);
        entry.JournalDirty = true;
        entry.DirtyForCanonicalFlush = true;
        entry.LastActivityUtc = DateTime.UtcNow;

        // When debounce is zero (tests/explicit immediate sync), write synchronously;
        // otherwise let the background PollEntry tick flush to OneDrive without blocking the UI thread.
        if (JournalWriteDebounce <= TimeSpan.Zero)
        {
            WriteOwnJournalInternal(entry, isActive: true);
        }
    }

    private void FlushOwnJournalUnderFlushLock(SyncedNotebookEntry entry, bool isActive)
    {
        List<SyncOperationPacket> opsSnapshot;
        int opCountBefore;
        lock (entry.SyncLock)
        {
            opsSnapshot = entry.OwnJournalOps.ToList();
            opCountBefore = entry.OwnJournalOps.Count;
        }

        if (WriteOwnJournalSnapshot(entry, opsSnapshot, isActive))
        {
            lock (entry.SyncLock)
            {
                if (entry.OwnJournalOps.Count == opCountBefore)
                {
                    entry.JournalDirty = false;
                }
                entry.LastJournalWriteUtc = DateTime.UtcNow;
            }
        }
    }

    private void WriteOwnJournalInternal(SyncedNotebookEntry entry, bool isActive)
    {
        // Called only while SyncLock is already held (zero-debounce tests or conflict merge)
        var opsSnapshot = entry.OwnJournalOps.ToList();
        if (WriteOwnJournalSnapshot(entry, opsSnapshot, isActive))
        {
            entry.JournalDirty = false;
            entry.LastJournalWriteUtc = DateTime.UtcNow;
        }
    }

    private bool WriteOwnJournalSnapshot(SyncedNotebookEntry entry, List<SyncOperationPacket> opsSnapshot, bool isActive)
    {
        try
        {
            EnsureHiddenSyncDirectory(entry.SyncRootHiddenDir, entry.NotebookSyncDir, entry.AssetsDir, entry.DevicesDir);

            var journal = new SyncDeviceJournal
            {
                NotebookId = entry.NotebookId,
                DeviceId = DeviceId,
                MachineName = MachineName,
                LastModifiedUtcTicks = DateTime.UtcNow.Ticks,
                IsActive = isActive,
                Ops = opsSnapshot
            };

            string tempPath = Path.Combine(entry.DevicesDir, $".{DeviceId}.{Guid.NewGuid():N}.tmp");
            byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(journal, JsonOptions);
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
            {
                gz.Write(utf8, 0, utf8.Length);
            }

            File.Move(tempPath, entry.OwnJournalPath, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private (int AppliedOps, bool HierarchyChanged, HashSet<string> ChangedPages) ApplyRemoteOpsInternal(
        SyncedNotebookEntry entry,
        string? onlySectionId = null)
    {
        int applied = 0;
        bool hierarchyChanged = false;
        var changedPages = new HashSet<string>(StringComparer.Ordinal);

        if (!Directory.Exists(entry.DevicesDir))
        {
            return (0, false, changedPages);
        }

        var packets = new List<SyncOperationPacket>();

        // 1. Read single-file per-device journals (devices/*.sync.gz)
        try
        {
            foreach (string journalPath in Directory.GetFiles(entry.DevicesDir, "*.sync.gz"))
            {
                if (string.Equals(Path.GetFullPath(journalPath), Path.GetFullPath(entry.OwnJournalPath), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                try
                {
                    var j = ReadDeviceJournal(journalPath);
                    if (j != null && string.Equals(j.NotebookId, entry.NotebookId, StringComparison.Ordinal))
                    {
                        packets.AddRange(j.Ops);
                    }
                }
                catch { }
            }
        }
        catch { }

        // 2. Also read any legacy v0.30.0 per-op files (devices/<dev>/*.op.gz) if present
        try
        {
            foreach (string subDir in Directory.GetDirectories(entry.DevicesDir))
            {
                foreach (string opPath in Directory.GetFiles(subDir, "*.op.gz"))
                {
                    try
                    {
                        var pkt = ReadLegacyOperationPacket(opPath);
                        if (pkt != null && string.Equals(pkt.NotebookId, entry.NotebookId, StringComparison.Ordinal))
                        {
                            packets.Add(pkt);
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }

        // Sort deterministically by (TimestampUtcTicks, DeviceId, OpId)
        packets.Sort((a, b) =>
        {
            int c = a.TimestampUtcTicks.CompareTo(b.TimestampUtcTicks);
            if (c != 0) return c;
            c = string.CompareOrdinal(a.DeviceId, b.DeviceId);
            return c != 0 ? c : string.CompareOrdinal(a.OpId, b.OpId);
        });

        foreach (var packet in packets)
        {
            if (string.IsNullOrWhiteSpace(packet.OpId)) continue;
            if (entry.WorkingStore.IsSyncOpApplied(packet.OpId)) continue;

            if (packet.NotebookMeta != null)
            {
                var nb = entry.WorkingStore.LoadNotebook();
                if (!string.Equals(nb.Name, packet.NotebookMeta.Name, StringComparison.Ordinal) ||
                    !string.Equals(nb.ColorHex, packet.NotebookMeta.ColorHex, StringComparison.Ordinal))
                {
                    nb.Name = packet.NotebookMeta.Name;
                    nb.ColorHex = packet.NotebookMeta.ColorHex;
                    entry.WorkingStore.SaveMetadata(nb);
                    hierarchyChanged = true;
                }
            }

            foreach (var secOp in packet.SectionUpserts)
            {
                entry.WorkingStore.UpsertSection(new Section
                {
                    Id = secOp.Id,
                    NotebookId = entry.NotebookId,
                    Name = secOp.Name,
                    ColorHex = secOp.ColorHex,
                    CreatedAtUtc = secOp.CreatedAtUtc,
                    SortOrder = secOp.SortOrder
                });
                hierarchyChanged = true;
            }

            foreach (var delSec in packet.DeletedSections)
            {
                entry.WorkingStore.DeleteSection(delSec.Id);
                hierarchyChanged = true;
            }

            foreach (var pgOp in packet.PageUpserts)
            {
                try
                {
                    entry.WorkingStore.UpsertPageMetadata(new NotePage
                    {
                        Id = pgOp.Id,
                        SectionId = pgOp.SectionId,
                        Title = pgOp.Title,
                        CreatedAtUtc = pgOp.CreatedAtUtc,
                        UpdatedAtUtc = pgOp.UpdatedAtUtc,
                        SortOrder = pgOp.SortOrder,
                        IndentLevel = pgOp.IndentLevel
                    });
                    hierarchyChanged = true;
                }
                catch { }
            }

            foreach (var delPg in packet.DeletedPages)
            {
                entry.WorkingStore.DeletePage(delPg.Id);
                lock (entry.SyncLock)
                {
                    entry.LastEmittedPageSnapshots.Remove(delPg.Id);
                    entry.PageObjectVersions.Remove(delPg.Id);
                }
                hierarchyChanged = true;
            }

            bool deferredAnyDelta = false;
            var splitStore = entry.WorkingStore as SplitNotebookStore;

            foreach (var delta in packet.PageDeltas)
            {
                // During split-notebook startup (or for unhydrated cloud sections), defer page deltas
                // targeting sections other than onlySectionId so untouched .bnsec files are NOT downloaded!
                if (splitStore != null && !string.IsNullOrWhiteSpace(onlySectionId))
                {
                    string? deltaSecId = splitStore.GetSectionIdForPage(delta.PageId);
                    if (!string.IsNullOrWhiteSpace(deltaSecId) &&
                        !string.Equals(deltaSecId, onlySectionId, StringComparison.Ordinal) &&
                        !splitStore.IsSectionHydratedLocally(deltaSecId))
                    {
                        deferredAnyDelta = true;
                        continue;
                    }
                }

                foreach (var (assetId, fileName) in delta.ReferencedAssets)
                {
                    if (!entry.WorkingStore.HasEmbeddedPdf(assetId, delta.PageId))
                    {
                        string assetFile = Path.Combine(entry.AssetsDir, $"{assetId}.bin");
                        if (File.Exists(assetFile))
                        {
                            try
                            {
                                byte[] bytes = File.ReadAllBytes(assetFile);
                                entry.WorkingStore.StoreEmbeddedAsset(assetId, fileName, bytes, delta.PageId);
                            }
                            catch { }
                        }
                    }
                }

                try
                {
                    var localDoc = entry.WorkingStore.LoadPageDocument(delta.PageId);
                    bool docChanged;
                    Dictionary<string, (long Ticks, string DeviceId, bool IsDeleted)> updatedVers;
                    lock (entry.SyncLock)
                    {
                        var versions = GetOrLoadPageObjectVersions(entry, delta.PageId);
                        (docChanged, updatedVers) = NotebookSyncMerger.ApplyPageDelta(localDoc, delta, packet.DeviceId, versions);
                    }
                    if (updatedVers.Count > 0)
                    {
                        entry.WorkingStore.SavePageObjectVersions(delta.PageId, updatedVers);
                    }
                    if (docChanged)
                    {
                        entry.WorkingStore.SavePageDocument(localDoc);
                        lock (entry.SyncLock)
                        {
                            entry.LastEmittedPageSnapshots[delta.PageId] = NotebookSyncMerger.CloneDocument(localDoc);
                        }
                        changedPages.Add(delta.PageId);
                    }
                }
                catch { }
            }

            if (!deferredAnyDelta)
            {
                entry.WorkingStore.MarkSyncOpApplied(packet.OpId);
            }
            lock (entry.SyncLock)
            {
                entry.DirtyForCanonicalFlush = true;
                entry.LastActivityUtc = DateTime.UtcNow;
            }
            applied++;
        }

        return (applied, hierarchyChanged, changedPages);
    }

    private (int MergedCount, bool HierarchyChanged, HashSet<string> ChangedPages) MergeOneDriveConflictCopiesInternal(SyncedNotebookEntry entry)
    {
        int merged = 0;
        bool hierarchyChanged = false;
        var changedPages = new HashSet<string>(StringComparer.Ordinal);

        string? dir = Path.GetDirectoryName(entry.CanonicalNotesPath);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            return (0, false, changedPages);
        }

        string canonicalFull = Path.GetFullPath(entry.CanonicalNotesPath);
        string canonicalBase = Path.GetFileNameWithoutExtension(canonicalFull);

        // For split-section notebooks, detect & auto-merge OneDrive section conflict copies (e.g. Mechanics-PC2.bnsec)
        if (entry.WorkingStore is SplitNotebookStore splitStore)
        {
            try
            {
                var bnsecCandidates = Directory.GetFiles(dir, $"*{SplitNotebookStore.SectionFileExtension}", SearchOption.TopDirectoryOnly);
                var sectionFiles = splitStore.GetAllSectionFiles();
                foreach (string cand in bnsecCandidates)
                {
                    string fullCand = Path.GetFullPath(cand);
                    string candBase = Path.GetFileNameWithoutExtension(fullCand);
                    foreach (var (secId, secFileName) in sectionFiles)
                    {
                        string expectedBase = Path.GetFileNameWithoutExtension(secFileName);
                        if (string.Equals(candBase, expectedBase, StringComparison.OrdinalIgnoreCase)) continue;
                        if (!IsLikelyOneDriveConflictName(expectedBase, candBase)) continue;

                        try
                        {
                            var (hierChanged, pagesChanged) = splitStore.MergeSectionConflictFile(secId, fullCand);
                            hierarchyChanged |= hierChanged;
                            foreach (var pid in pagesChanged)
                            {
                                changedPages.Add(pid);
                                var doc = splitStore.LoadPageDocument(pid);
                                long nowTicks = DateTime.UtcNow.Ticks;
                                var delta = NotebookSyncMerger.ComputePageDelta(
                                    previous: null,
                                    current: doc,
                                    timestampUtcTicks: nowTicks,
                                    assetId => splitStore.GetEmbeddedAssetFileName(assetId, pid));
                                foreach (string assetId in delta.ReferencedAssets.Keys)
                                {
                                    var bytes = splitStore.TryReadEmbeddedBytes(assetId, pid);
                                    if (bytes is { Length: > 0 }) MirrorAssetToSyncFolder(entry, assetId, bytes);
                                }
                                var pkt = new SyncOperationPacket
                                {
                                    NotebookId = entry.NotebookId,
                                    DeviceId = DeviceId,
                                    TimestampUtcTicks = nowTicks,
                                    PageDeltas = [delta]
                                };
                                lock (entry.SyncLock)
                                {
                                    entry.LastEmittedPageSnapshots[pid] = NotebookSyncMerger.CloneDocument(doc);
                                    QueueOperationInternal(entry, pkt);
                                }
                            }
                            if (pagesChanged.Count > 0 || hierChanged)
                            {
                                FlushOwnJournalUnderFlushLock(entry, isActive: true);
                                lock (entry.SyncLock)
                                {
                                    entry.DirtyForCanonicalFlush = true;
                                    entry.LastActivityUtc = DateTime.UtcNow;
                                }
                            }
                            SqliteConnection.ClearAllPools();
                            TryDeleteFileWithRetry(fullCand);
                            merged++;
                        }
                        catch { }
                        break;
                    }
                }
            }
            catch { }
            return (merged, hierarchyChanged, changedPages);
        }

        string[] candidates;
        try
        {
            candidates = Directory.GetFiles(dir, "*.notes", SearchOption.TopDirectoryOnly);
        }
        catch
        {
            return (0, false, changedPages);
        }

        foreach (string candidate in candidates)
        {
            string fullCandidate = Path.GetFullPath(candidate);
            if (string.Equals(fullCandidate, canonicalFull, StringComparison.OrdinalIgnoreCase)) continue;

            string candBase = Path.GetFileNameWithoutExtension(fullCandidate);
            if (!IsLikelyOneDriveConflictName(canonicalBase, candBase)) continue;

            string? candNbId = NotebookFileStore.TryReadNotebookIdReadOnly(fullCandidate);
            if (!string.Equals(candNbId, entry.NotebookId, StringComparison.Ordinal)) continue;

            try
            {
                var conflictStore = new NotebookFileStore(fullCandidate);
                var (hierChanged, pagesChanged) = NotebookSyncMerger.MergeNotebookStores(entry.WorkingStore, conflictStore);

                var mergedNb = entry.WorkingStore.LoadNotebook();
                long nowTicks = DateTime.UtcNow.Ticks;
                var packet = new SyncOperationPacket
                {
                    NotebookId = entry.NotebookId,
                    DeviceId = DeviceId,
                    TimestampUtcTicks = nowTicks
                };

                if (hierChanged)
                {
                    foreach (var sec in mergedNb.Sections)
                    {
                        packet.SectionUpserts.Add(new SyncSectionOp
                        {
                            Id = sec.Id,
                            NotebookId = entry.NotebookId,
                            Name = sec.Name,
                            ColorHex = sec.ColorHex,
                            CreatedAtUtc = sec.CreatedAtUtc,
                            SortOrder = sec.SortOrder,
                            UpdatedAtUtcTicks = nowTicks
                        });
                        foreach (var pg in sec.Pages)
                        {
                            packet.PageUpserts.Add(ToSyncPageOp(pg, nowTicks));
                        }
                    }
                }

                foreach (string pid in pagesChanged)
                {
                    var doc = entry.WorkingStore.LoadPageDocument(pid);
                    var delta = NotebookSyncMerger.ComputePageDelta(
                        previous: null,
                        current: doc,
                        timestampUtcTicks: nowTicks,
                        assetId => entry.WorkingStore.GetEmbeddedAssetFileName(assetId));
                    foreach (string assetId in delta.ReferencedAssets.Keys)
                    {
                        var bytes = entry.WorkingStore.TryReadEmbeddedBytes(assetId);
                        if (bytes is { Length: > 0 })
                        {
                            MirrorAssetToSyncFolder(entry, assetId, bytes);
                        }
                    }
                    packet.PageDeltas.Add(delta);
                    lock (entry.SyncLock)
                    {
                        entry.LastEmittedPageSnapshots[pid] = NotebookSyncMerger.CloneDocument(doc);
                    }
                }

                if (packet.SectionUpserts.Count > 0 || packet.PageUpserts.Count > 0 || packet.PageDeltas.Count > 0)
                {
                    lock (entry.SyncLock)
                    {
                        QueueOperationInternal(entry, packet);
                    }
                    FlushOwnJournalUnderFlushLock(entry, isActive: true);
                }

                hierarchyChanged |= hierChanged;
                foreach (string pid in pagesChanged) changedPages.Add(pid);
                lock (entry.SyncLock)
                {
                    entry.DirtyForCanonicalFlush = true;
                    entry.LastActivityUtc = DateTime.UtcNow;
                }

                SqliteConnection.ClearAllPools();
                TryDeleteFileWithRetry(fullCandidate);
                merged++;
            }
            catch { }
        }

        return (merged, hierarchyChanged, changedPages);
    }

    public static bool IsLikelyOneDriveConflictName(string canonicalBaseName, string candidateBaseName)
    {
        if (string.IsNullOrWhiteSpace(canonicalBaseName) || string.IsNullOrWhiteSpace(candidateBaseName)) return false;
        if (candidateBaseName.Length <= canonicalBaseName.Length) return false;
        if (!candidateBaseName.StartsWith(canonicalBaseName, StringComparison.OrdinalIgnoreCase)) return false;

        char next = candidateBaseName[canonicalBaseName.Length];
        return next is '-' or ' ' or '(' or '_';
    }

    private bool IsElectedLeaderInternal(SyncedNotebookEntry entry)
    {
        try
        {
            if (!Directory.Exists(entry.DevicesDir)) return true;

            long cutoffTicks = (DateTime.UtcNow - ActiveDeviceWindow).Ticks;
            var activeDevices = new List<string> { DeviceId };

            foreach (string journalPath in Directory.GetFiles(entry.DevicesDir, "*.sync.gz"))
            {
                try
                {
                    var j = ReadDeviceJournal(journalPath);
                    if (j != null &&
                        j.IsActive &&
                        j.LastModifiedUtcTicks >= cutoffTicks &&
                        !string.IsNullOrWhiteSpace(j.DeviceId) &&
                        !activeDevices.Contains(j.DeviceId, StringComparer.OrdinalIgnoreCase))
                    {
                        activeDevices.Add(j.DeviceId);
                    }
                }
                catch { }
            }

            activeDevices.Sort(StringComparer.OrdinalIgnoreCase);
            return string.Equals(activeDevices[0], DeviceId, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return true;
        }
    }

    private static bool TryFlushCanonicalUnderFlushLock(SyncedNotebookEntry entry)
    {
        DateTime flushStartActivity;
        lock (entry.SyncLock)
        {
            flushStartActivity = entry.LastActivityUtc;
        }

        try
        {
            // Runs completely outside SyncLock against WAL-mode WorkingStore so UI edits never wait!
            entry.WorkingStore.CopySnapshotToFile(entry.CanonicalNotesPath);
            if (!entry.WorkingStore.IsSplitFormat)
            {
                SplitNotebookStore.WriteFileStamp(entry.CanonicalNotesPath, entry.WorkingStore.FilePath + ".stamp");
            }
            lock (entry.SyncLock)
            {
                if (entry.LastActivityUtc == flushStartActivity)
                {
                    entry.DirtyForCanonicalFlush = false;
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void PruneOldOwnJournalOpsInternal(SyncedNotebookEntry entry)
    {
        if (entry.OwnJournalOps.Count <= 30) return;
        long cutoff = DateTime.UtcNow.AddHours(-24).Ticks;
        int keepFrom = Math.Max(0, entry.OwnJournalOps.Count - 30);
        var pruned = new List<SyncOperationPacket>(30);
        for (int i = 0; i < entry.OwnJournalOps.Count; i++)
        {
            if (i >= keepFrom || entry.OwnJournalOps[i].TimestampUtcTicks >= cutoff)
            {
                pruned.Add(entry.OwnJournalOps[i]);
            }
        }
        entry.OwnJournalOps.Clear();
        entry.OwnJournalOps.AddRange(pruned);
    }

    private static void MirrorAssetToSyncFolder(SyncedNotebookEntry entry, string assetId, byte[] bytes)
    {
        string assetPath = Path.Combine(entry.AssetsDir, $"{assetId}.bin");
        if (File.Exists(assetPath)) return;

        try
        {
            Directory.CreateDirectory(entry.AssetsDir);
            string tmpPath = Path.Combine(entry.AssetsDir, $".{assetId}.{Guid.NewGuid():N}.tmp");
            File.WriteAllBytes(tmpPath, bytes);
            File.Move(tmpPath, assetPath, overwrite: true);
        }
        catch { }
    }

    private static SyncDeviceJournal? ReadDeviceJournal(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        return JsonSerializer.Deserialize<SyncDeviceJournal>(gz, JsonOptions);
    }

    private static SyncOperationPacket? ReadLegacyOperationPacket(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        return JsonSerializer.Deserialize<SyncOperationPacket>(gz, JsonOptions);
    }

    private static SyncPageMetaOp ToSyncPageOp(NotePage page, long updatedTicks) => new()
    {
        Id = page.Id,
        SectionId = page.SectionId,
        Title = page.Title,
        CreatedAtUtc = page.CreatedAtUtc,
        UpdatedAtUtc = page.UpdatedAtUtc,
        SortOrder = page.SortOrder,
        IndentLevel = page.IndentLevel,
        UpdatedAtUtcTicks = updatedTicks
    };

    private static void CopyFileWithRetry(string sourcePath, string destPath)
    {
        string? dir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

        int delayMs = 45;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                File.Copy(sourcePath, destPath, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(delayMs);
                delayMs *= 2;
            }
        }
    }

    private static void TryDeleteFileWithRetry(string path)
    {
        int delayMs = 60;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }
            catch (IOException) when (attempt < 3)
            {
                Thread.Sleep(delayMs);
                delayMs *= 2;
            }
            catch
            {
                return;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        FlushAllOnShutdown(forceFlushAll: false);
        lock (_entriesLock)
        {
            foreach (var entry in _entries.Values)
            {
                entry.Dispose();
            }
            _entries.Clear();
        }
    }
}
