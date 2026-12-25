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
        public required NotebookFileStore WorkingStore { get; init; }

        public readonly object SyncLock = new();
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

    public NotebookFileStore MountNotebook(string canonicalNotesPath, out Notebook loadedNotebook)
    {
        string fullCanonical = Path.GetFullPath(canonicalNotesPath);
        string notebookDir = Path.GetDirectoryName(fullCanonical) ?? SyncCacheDirectory;

        string? existingId = NotebookFileStore.TryReadNotebookIdReadOnly(fullCanonical);
        if (string.IsNullOrWhiteSpace(existingId))
        {
            var bootstrapStore = new NotebookFileStore(fullCanonical);
            var bootstrapNb = bootstrapStore.LoadNotebook();
            existingId = bootstrapNb.Id;
        }

        string notebookId = existingId;
        string workingPath = GetWorkingCachePath(notebookId);

        bool workingExisted = File.Exists(workingPath);
        if (!workingExisted && File.Exists(fullCanonical))
        {
            CopyFileWithRetry(fullCanonical, workingPath);
        }

        var workingStore = new NotebookFileStore(workingPath);
        if (workingExisted && File.Exists(fullCanonical))
        {
            try
            {
                var canonicalStore = new NotebookFileStore(fullCanonical);
                NotebookSyncMerger.MergeNotebookStores(workingStore, canonicalStore);
            }
            catch { }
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

        // 1. Auto-merge any existing OneDrive conflict copies (e.g. MyNotebook-PC2.notes)
        MergeOneDriveConflictCopiesInternal(entry);

        // 2. Replay all unapplied remote ops from devices/*.sync.gz (and legacy *.op.gz)
        ApplyRemoteOpsInternal(entry);

        // 3. Seed per-page baseline snapshots & object version tables
        SeedPageSnapshots(entry);

        // 4. Start lightweight filesystem watchers
        StartWatchers(entry);

        loadedNotebook = workingStore.LoadNotebook();
        loadedNotebook.FilePath = fullCanonical;
        return workingStore;
    }

    public void UnmountNotebook(string notebookId, bool flushBeforeUnmount = true, bool deleteSyncFolder = false)
    {
        SyncedNotebookEntry? entry;
        lock (_entriesLock)
        {
            if (!_entries.TryGetValue(notebookId, out entry)) return;
            _entries.Remove(notebookId);
        }

        lock (entry.SyncLock)
        {
            if (flushBeforeUnmount)
            {
                if (entry.JournalDirty) WriteOwnJournalInternal(entry, isActive: false);
                if (entry.DirtyForCanonicalFlush) TryFlushCanonicalInternal(entry);
            }
            entry.Dispose();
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
                assetId => entry.WorkingStore.GetEmbeddedAssetFileName(assetId));

            foreach (string assetId in delta.ReferencedAssets.Keys)
            {
                string assetPath = Path.Combine(entry.AssetsDir, $"{assetId}.bin");
                if (!File.Exists(assetPath))
                {
                    var bytes = entry.WorkingStore.TryReadEmbeddedBytes(assetId);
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

        lock (entry.SyncLock)
        {
            entry.NeedsPoll = false;

            // 1. Flush any pending local journal ops to our single <deviceId>.sync.gz file (debounced)
            if (entry.JournalDirty && (DateTime.UtcNow - entry.LastJournalWriteUtc) >= JournalWriteDebounce)
            {
                WriteOwnJournalInternal(entry, isActive: true);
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

            // 4. Single-leader idle flush to canonical .notes file
            if (allowIdleCanonicalFlush &&
                entry.DirtyForCanonicalFlush &&
                !entry.JournalDirty &&
                (DateTime.UtcNow - entry.LastActivityUtc) >= IdleFlushDelay &&
                IsElectedLeaderInternal(entry))
            {
                if (TryFlushCanonicalInternal(entry))
                {
                    result.FlushedToCanonicalNotes = true;
                    PruneOldOwnJournalOpsInternal(entry);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Flushes all pending journals and writes every dirty notebook to its canonical <c>.notes</c> file immediately.
    /// Called on normal close, crash handlers, and ProcessExit so 0% work is ever lost.
    /// </summary>
    public void FlushAllOnShutdown(bool forceFlushAll = true)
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
                lock (entry.SyncLock)
                {
                    if (entry.JournalDirty || File.Exists(entry.OwnJournalPath))
                    {
                        WriteOwnJournalInternal(entry, isActive: false);
                    }
                    if (entry.DirtyForCanonicalFlush || forceFlushAll)
                    {
                        TryFlushCanonicalInternal(entry);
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
            lock (entry.SyncLock)
            {
                if (entry.JournalDirty)
                {
                    WriteOwnJournalInternal(entry, isActive: true);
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

        // Write immediately if enough time elapsed since last journal write (otherwise debounced to next poll tick)
        if ((DateTime.UtcNow - entry.LastJournalWriteUtc) >= JournalWriteDebounce)
        {
            WriteOwnJournalInternal(entry, isActive: true);
        }
    }

    private void WriteOwnJournalInternal(SyncedNotebookEntry entry, bool isActive)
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
                Ops = entry.OwnJournalOps
            };

            string tempPath = Path.Combine(entry.DevicesDir, $".{DeviceId}.{Guid.NewGuid():N}.tmp");
            byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(journal, JsonOptions);
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
            {
                gz.Write(utf8, 0, utf8.Length);
            }

            File.Move(tempPath, entry.OwnJournalPath, overwrite: true);
            entry.JournalDirty = false;
            entry.LastJournalWriteUtc = DateTime.UtcNow;
        }
        catch { }
    }

    private (int AppliedOps, bool HierarchyChanged, HashSet<string> ChangedPages) ApplyRemoteOpsInternal(SyncedNotebookEntry entry)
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
                entry.LastEmittedPageSnapshots.Remove(delPg.Id);
                entry.PageObjectVersions.Remove(delPg.Id);
                hierarchyChanged = true;
            }

            foreach (var delta in packet.PageDeltas)
            {
                foreach (var (assetId, fileName) in delta.ReferencedAssets)
                {
                    if (entry.WorkingStore.TryReadEmbeddedBytes(assetId) == null)
                    {
                        string assetFile = Path.Combine(entry.AssetsDir, $"{assetId}.bin");
                        if (File.Exists(assetFile))
                        {
                            try
                            {
                                byte[] bytes = File.ReadAllBytes(assetFile);
                                entry.WorkingStore.StoreEmbeddedAsset(assetId, fileName, bytes);
                            }
                            catch { }
                        }
                    }
                }

                try
                {
                    var localDoc = entry.WorkingStore.LoadPageDocument(delta.PageId);
                    var versions = GetOrLoadPageObjectVersions(entry, delta.PageId);
                    var (docChanged, updatedVers) = NotebookSyncMerger.ApplyPageDelta(localDoc, delta, packet.DeviceId, versions);
                    if (updatedVers.Count > 0)
                    {
                        entry.WorkingStore.SavePageObjectVersions(delta.PageId, updatedVers);
                    }
                    if (docChanged)
                    {
                        entry.WorkingStore.SavePageDocument(localDoc);
                        entry.LastEmittedPageSnapshots[delta.PageId] = NotebookSyncMerger.CloneDocument(localDoc);
                        changedPages.Add(delta.PageId);
                    }
                }
                catch { }
            }

            entry.WorkingStore.MarkSyncOpApplied(packet.OpId);
            entry.DirtyForCanonicalFlush = true;
            entry.LastActivityUtc = DateTime.UtcNow;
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
                    entry.LastEmittedPageSnapshots[pid] = NotebookSyncMerger.CloneDocument(doc);
                }

                if (packet.SectionUpserts.Count > 0 || packet.PageUpserts.Count > 0 || packet.PageDeltas.Count > 0)
                {
                    QueueOperationInternal(entry, packet);
                    WriteOwnJournalInternal(entry, isActive: true);
                }

                hierarchyChanged |= hierChanged;
                foreach (string pid in pagesChanged) changedPages.Add(pid);
                entry.DirtyForCanonicalFlush = true;
                entry.LastActivityUtc = DateTime.UtcNow;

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

    private static bool TryFlushCanonicalInternal(SyncedNotebookEntry entry)
    {
        try
        {
            entry.WorkingStore.CopySnapshotToFile(entry.CanonicalNotesPath);
            entry.DirtyForCanonicalFlush = false;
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
        FlushAllOnShutdown(forceFlushAll: true);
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
