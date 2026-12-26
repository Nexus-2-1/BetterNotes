using BetterNotes.Core.Models;
using BetterNotes.Core.Storage;
using Microsoft.Data.Sqlite;

namespace BetterNotes.Core.Sync;

/// <summary>
/// Cloud-Synced Single-File SQLite Notes Engine (zero-server, single-process, OneDrive-friendly).
///
/// Layout in cloud folder:
/// - <c>Notebook.notes</c> — Canonical self-contained SQLite DB (<c>journal_mode=DELETE</c>, <c>synchronous=FULL</c>,
///   <c>auto_vacuum=INCREMENTAL</c>, <c>user_version=2</c>). Copying this single file anywhere works standalone.
/// - <c>.Notebook.sync/</c> — Hidden transient sidecar directory (only used during active sync):
///   - <c>master_&lt;deviceID&gt;.lock</c> — Master election &amp; 3-minute lazy UTC heartbeat (stale after 6 min).
///   - <c>&lt;deviceID&gt;_&lt;sessionID&gt;.log</c> — Append-only CRC32-framed binary delta logs (Multi-User mode only).
///
/// Local device cache (<c>%LocalAppData%\BetterNotes\SyncCache\&lt;notebook_id&gt;.notes</c>):
/// - UI reads/writes exclusively to the local cache DB; never holds a persistent handle on OneDrive's <c>Notebook.notes</c>.
///
/// Execution modes:
/// - Solo-Master Fast Path: zero <c>.log</c> files written; compacts dirty deltas directly in-place into <c>Notebook.notes</c>
///   every 60s (1 short transaction modifying only changed SQLite pages for optimal OneDrive differential sync).
/// - Multi-User Mode: Slaves append 5s batches to CRC32-framed <c>.log</c> files; peers tail logs live via byte offsets;
///   Master compacts all logs into <c>Notebook.notes</c> every 60s and deletes fully-merged logs idle &gt; 10 min.
/// - Cheap Catch-Up: reads SQLite header byte offset 24 (4-byte change counter) without opening SQLite, then briefly
///   <c>ATTACH</c>es <c>Notebook.notes</c> read-only to pull only <c>WHERE SyncSeq &gt; last_seen_sync_seq</c>.
/// </summary>
public sealed class NotebookSyncEngine : IDisposable
{
    private static readonly string[] CloudFolderMarkers =
    [
        "OneDrive", "Google Drive", "My Drive", "Dropbox", "iCloudDrive", "iCloud Drive",
        "Nextcloud", "ownCloud", "Box", "pCloud", "MEGA", "Syncthing"
    ];

    private sealed class SyncedNotebookEntry : IDisposable
    {
        public required string NotebookId { get; init; }
        public required string CanonicalNotesPath { get; init; }
        public required string SyncSidecarDir { get; init; }
        public required string AssetsDir { get; init; }
        public required string OwnLockPath { get; init; }
        public required string OwnLogPath { get; init; }
        public required string SessionId { get; init; }
        public required INotebookStore WorkingStore { get; init; }
        public NotebookFileStore? SingleFileWorkingStore => WorkingStore as NotebookFileStore;

        public readonly object SyncLock = new();
        public readonly object FlushLock = new();

        public readonly Dictionary<string, PageDocument> LastEmittedPageSnapshots = new(StringComparer.Ordinal);
        public readonly Dictionary<string, Dictionary<string, (long Ticks, string DeviceId, bool IsDeleted)>> PageObjectVersions = new(StringComparer.Ordinal);

        // 5-second RAM buffer of outgoing deltas not yet flushed to .log or PendingCompactionDeltas
        public readonly List<SyncOperationPacket> RamBuffer = [];
        // Deltas awaiting Master in-place compaction into Notebook.notes
        public readonly List<SyncOperationPacket> PendingCompactionDeltas = [];
        // OpIds already appended to OwnLogPath (prevents duplicate .log frames when switching Solo -> Multi-User)
        public readonly HashSet<string> LoggedOpIds = new(StringComparer.Ordinal);
        // Byte offsets tracked per peer .log file for live incremental tailing
        public readonly Dictionary<string, long> PeerLogReadOffsets = new(StringComparer.OrdinalIgnoreCase);
        // Byte offsets compacted into Notebook.notes by Master (used for safe 10-min idle log cleanup)
        public readonly Dictionary<string, long> MasterCompactedLogOffsets = new(StringComparer.OrdinalIgnoreCase);

        public SyncNodeRole Role { get; set; } = SyncNodeRole.Slave;
        public DateTime CandidateStartedUtc { get; set; } = DateTime.MinValue;
        public DateTime LastHeartbeatWriteUtc { get; set; } = DateTime.MinValue;
        public DateTime LastRamFlushUtc { get; set; } = DateTime.UtcNow;
        public DateTime LastCompactionUtc { get; set; } = DateTime.UtcNow;
        public DateTime LastActivityUtc { get; set; } = DateTime.UtcNow;
        public uint? LastKnownCanonicalChangeCounter { get; set; }

        public bool DirtyForCanonicalFlush { get; set; }
        public bool HasOtherActivePeers { get; set; }
        public bool IsCloudPlaceholderWarning { get; set; }
        public bool IsReadOnlyNewerSchema { get; set; }
        public bool NeedsPoll { get; set; }

        public FileSystemWatcher? SidecarWatcher { get; set; }
        public FileSystemWatcher? CanonicalWatcher { get; set; }

        public void Dispose()
        {
            try { SidecarWatcher?.Dispose(); } catch { }
            try { CanonicalWatcher?.Dispose(); } catch { }
            SidecarWatcher = null;
            CanonicalWatcher = null;
        }
    }

    private readonly object _entriesLock = new();
    private readonly Dictionary<string, SyncedNotebookEntry> _entries = new(StringComparer.Ordinal);
    private bool _disposed;

    public string DeviceId { get; }
    public string MachineName { get; }
    public string SyncCacheDirectory { get; }

    // Configurable timing intervals (exact spec defaults; tunable for fast automated tests)
    public TimeSpan ElectionWaitWindow { get; set; } = TimeSpan.FromSeconds(15);
    public TimeSpan MasterHeartbeatInterval { get; set; } = TimeSpan.FromMinutes(3);
    public TimeSpan MasterStaleThreshold { get; set; } = TimeSpan.FromMinutes(6);
    public TimeSpan RamBufferFlushInterval { get; set; } = TimeSpan.FromSeconds(5);
    public TimeSpan CompactionInterval { get; set; } = TimeSpan.FromSeconds(60);
    public TimeSpan LogCleanupIdleAge { get; set; } = TimeSpan.FromMinutes(10);

    // Backwards-compatible aliases used by existing callers/tests
    public TimeSpan JournalWriteDebounce
    {
        get => RamBufferFlushInterval;
        set => RamBufferFlushInterval = value;
    }

    public TimeSpan IdleFlushDelay
    {
        get => CompactionInterval;
        set => CompactionInterval = value;
    }

    public NotebookSyncEngine(string deviceId, string syncCacheDirectory, string? machineName = null)
    {
        DeviceId = SanitizeDeviceId(deviceId);
        MachineName = string.IsNullOrWhiteSpace(machineName) ? Environment.MachineName : machineName;
        SyncCacheDirectory = syncCacheDirectory;
        Directory.CreateDirectory(SyncCacheDirectory);
    }

    public static string LoadOrCreateDeviceId(string appDataDir)
    {
        Directory.CreateDirectory(appDataDir);
        string path = Path.Combine(appDataDir, "device.id");
        try
        {
            if (File.Exists(path))
            {
                string existing = File.ReadAllText(path).Trim();
                if (!string.IsNullOrWhiteSpace(existing))
                {
                    return SanitizeDeviceId(existing);
                }
            }
        }
        catch { }

        string generated = SanitizeDeviceId($"{Environment.MachineName}_{Guid.NewGuid():N}"[..Math.Min(24, Environment.MachineName.Length + 9)]);
        try { File.WriteAllText(path, generated); } catch { }
        return generated;
    }

    /// <summary>
    /// Computes the hidden per-notebook sidecar path <c>.Notebook.sync</c> next to <c>Notebook.notes</c>.
    /// </summary>
    public static string GetSidecarDirectoryPath(string canonicalNotesPath)
    {
        string full = Path.GetFullPath(canonicalNotesPath);
        string dir = Path.GetDirectoryName(full) ?? ".";
        string baseName = Path.GetFileNameWithoutExtension(full);
        return Path.Combine(dir, $".{baseName}.sync");
    }

    public static bool IsCloudOrSharedPath(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;

        string full;
        try { full = Path.GetFullPath(filePath); }
        catch { return false; }

        if (full.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return true;
        }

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
        string sidecar = GetSidecarDirectoryPath(canonicalNotesPath);
        if (Directory.Exists(sidecar)) return true;

        string? dir = Path.GetDirectoryName(canonicalNotesPath);
        return !string.IsNullOrWhiteSpace(dir) && Directory.Exists(Path.Combine(dir, ".sync", notebookId));
    }

    /// <summary>
    /// Removes orphaned <c>.Notebook.sync</c> (and legacy <c>.sync\&lt;notebookId&gt;</c>) directories
    /// when a notebook is deleted, unlinked, or moved out of a cloud folder.
    /// </summary>
    public static void CleanupOrphanedSyncFolder(string oldCanonicalNotesPath, string notebookId)
    {
        if (string.IsNullOrWhiteSpace(oldCanonicalNotesPath)) return;
        try
        {
            string sidecar = GetSidecarDirectoryPath(oldCanonicalNotesPath);
            if (Directory.Exists(sidecar))
            {
                Directory.Delete(sidecar, recursive: true);
            }

            string? dir = Path.GetDirectoryName(oldCanonicalNotesPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                string legacySyncRoot = Path.Combine(dir, ".sync");
                string legacyNbDir = Path.Combine(legacySyncRoot, notebookId);
                if (Directory.Exists(legacyNbDir))
                {
                    Directory.Delete(legacyNbDir, recursive: true);
                }
                if (Directory.Exists(legacySyncRoot) && !Directory.EnumerateFileSystemEntries(legacySyncRoot).Any())
                {
                    Directory.Delete(legacySyncRoot, recursive: false);
                }
            }
        }
        catch { }
    }

    private static string SanitizeDeviceId(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "dev-" + Guid.NewGuid().ToString("N")[..8];
        var chars = raw.Trim().Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_').ToArray();
        return chars.Length == 0 ? "dev-" + Guid.NewGuid().ToString("N")[..8] : new string(chars);
    }

    public string GetWorkingCachePath(string notebookId)
        => Path.Combine(SyncCacheDirectory, $"{notebookId}.notes");

    public string GetSplitWorkingManifestPath(string notebookId)
        => Path.Combine(SyncCacheDirectory, "split", notebookId, "manifest.notes");

    public bool HasLocalWorkingCache(string notebookId)
        => !string.IsNullOrWhiteSpace(notebookId) &&
           (File.Exists(GetWorkingCachePath(notebookId)) || File.Exists(GetSplitWorkingManifestPath(notebookId)));

    /// <summary>
    /// Detects Windows OneDrive Files On-Demand cloud-only placeholders (<c>FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS</c>,
    /// <c>FILE_ATTRIBUTE_RECALL_ON_OPEN</c>, <c>FILE_ATTRIBUTE_OFFLINE</c>).
    /// </summary>
    public static bool IsCloudPlaceholderFile(string filePath)
    {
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

    public SyncNodeRole GetNotebookRole(string notebookId)
        => TryGetEntry(notebookId, out var entry) ? entry.Role : SyncNodeRole.SoloLocal;

    public bool IsNotebookCloudPlaceholder(string notebookId)
        => TryGetEntry(notebookId, out var entry) && entry.IsCloudPlaceholderWarning;

    public bool IsNotebookReadOnlyNewerSchema(string notebookId)
        => TryGetEntry(notebookId, out var entry) && entry.IsReadOnlyNewerSchema;

    // ==================== MOUNTING & LOCAL CACHE ====================

    public INotebookStore MountNotebook(
        string canonicalNotesPath,
        out Notebook loadedNotebook,
        string? knownNotebookId = null,
        string? prioritySectionId = null,
        bool deferRemoteSync = false)
    {
        string fullCanonical = Path.GetFullPath(canonicalNotesPath);
        bool canonicalIsCloudPlaceholder = IsCloudPlaceholderFile(fullCanonical);

        // Preserve read/write support for any legacy split-format notebooks while defaulting new ones to single-file SQLite
        bool isSplit = !canonicalIsCloudPlaceholder && SplitNotebookStore.IsSplitManifestFile(fullCanonical);
        if (!isSplit && canonicalIsCloudPlaceholder && !string.IsNullOrWhiteSpace(knownNotebookId) &&
            File.Exists(GetSplitWorkingManifestPath(knownNotebookId)))
        {
            isSplit = true;
        }

        string? existingId = null;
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
                    existingId = new SplitNotebookStore(fullCanonical).LoadNotebook().Id;
                }
                else
                {
                    existingId = new NotebookFileStore(fullCanonical).LoadNotebook().Id;
                }
            }
            else if (!isSplit && SplitNotebookStore.IsSplitManifestFile(fullCanonical))
            {
                isSplit = true;
            }
        }

        string notebookId = existingId;
        INotebookStore workingStore;
        bool isReadOnlyNewerSchema = false;

        if (isSplit)
        {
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

            var singleStore = new NotebookFileStore(workingPath, useWalMode: true);
            isReadOnlyNewerSchema = singleStore.IsReadOnlyNewerSchema;

            if (!isReadOnlyNewerSchema &&
                workingExisted &&
                File.Exists(fullCanonical) &&
                !canonicalIsCloudPlaceholder &&
                !SplitNotebookStore.FileStampMatches(fullCanonical, stampPath))
            {
                // Fast incremental catch-up via read-only ATTACH first; fallback to merge for legacy v1 files without SyncSeq
                try
                {
                    var (pulled, _, _) = singleStore.PullMissingChangesFromCanonical(fullCanonical);
                    if (pulled == 0 && singleStore.GetSyncStateInt("last_seen_sync_seq") == 0)
                    {
                        var canonicalStore = new NotebookFileStore(fullCanonical);
                        NotebookSyncMerger.MergeNotebookStores(singleStore, canonicalStore);
                    }
                    SplitNotebookStore.WriteFileStamp(fullCanonical, stampPath);
                }
                catch { }
            }

            workingStore = singleStore;
        }

        string sidecarDir = GetSidecarDirectoryPath(fullCanonical);
        string assetsDir = Path.Combine(sidecarDir, "assets");
        string sessionId = Guid.NewGuid().ToString("N")[..8];
        string ownLockPath = Path.Combine(sidecarDir, $"master_{DeviceId}.lock");
        string ownLogPath = Path.Combine(sidecarDir, $"{DeviceId}_{sessionId}.log");

        EnsureHiddenSidecarDirectory(sidecarDir);

        var entry = new SyncedNotebookEntry
        {
            NotebookId = notebookId,
            CanonicalNotesPath = fullCanonical,
            SyncSidecarDir = sidecarDir,
            AssetsDir = assetsDir,
            OwnLockPath = ownLockPath,
            OwnLogPath = ownLogPath,
            SessionId = sessionId,
            WorkingStore = workingStore,
            IsCloudPlaceholderWarning = canonicalIsCloudPlaceholder,
            IsReadOnlyNewerSchema = isReadOnlyNewerSchema,
            LastKnownCanonicalChangeCounter = canonicalIsCloudPlaceholder
                ? null
                : NotebookFileStore.ReadSqliteFileChangeCounter(fullCanonical)
        };

        lock (_entriesLock)
        {
            if (_entries.TryGetValue(notebookId, out var oldEntry))
            {
                oldEntry.Dispose();
            }
            _entries[notebookId] = entry;
        }

        if (workingStore.IsSplitFormat)
        {
            var preNb = workingStore.LoadNotebook();
            string? secId = !string.IsNullOrWhiteSpace(prioritySectionId) && preNb.Sections.Any(s => s.Id == prioritySectionId)
                ? prioritySectionId
                : preNb.Sections.FirstOrDefault()?.Id;
            if (!string.IsNullOrWhiteSpace(secId)) workingStore.WarmSection(secId);
        }

        // Start election & watchers immediately; defer heavy conflict/log scans on startup fast-path
        if (!isReadOnlyNewerSchema)
        {
            AdvanceMasterElectionInternal(entry);
            if (!deferRemoteSync)
            {
                ReadAllPeerLogsIntoWorkingCacheInternal(entry);
                if (entry.Role == SyncNodeRole.Master)
                {
                    MergeOneDriveConflictCopiesInternal(entry);
                }
            }
        }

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
            if (flushBeforeUnmount && !entry.IsReadOnlyNewerSchema)
            {
                FlushSingleEntryOnShutdownLocked(entry, forceFlushCanonical: false);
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

    /// <summary>
    /// Exports a standalone, portable single-file <c>.notes</c> copy directly from the local cache DB (Spec §7).
    /// </summary>
    public bool ExportPortableCopy(string notebookId, string destinationPath)
    {
        if (!TryGetEntry(notebookId, out var entry)) return false;
        lock (entry.FlushLock)
        {
            entry.WorkingStore.CopySnapshotToFile(destinationPath);
            return true;
        }
    }

    // ==================== LOCAL EDIT RECORDING (RAM BUFFER + IMMEDIATE ATTACHMENTS) ====================

    private long NextRevision(SyncedNotebookEntry entry)
    {
        return entry.SingleFileWorkingStore?.NextLamportRevision() ?? DateTime.UtcNow.Ticks;
    }

    /// <summary>
    /// Large attachments (PDFs / Images) bypass the 5-second RAM buffer and are persisted immediately
    /// to local cache + sidecar/canonical sync target before returning (Spec §6A).
    /// </summary>
    public void RecordAssetEmbedded(string notebookId, string assetId, byte[] bytes)
    {
        if (string.IsNullOrWhiteSpace(assetId) || bytes.Length == 0) return;
        if (!TryGetEntry(notebookId, out var entry) || entry.IsReadOnlyNewerSchema) return;

        // Immediately write binary attachment outside the 5-second RAM buffer
        MirrorAssetToSidecar(entry, assetId, bytes);
        lock (entry.SyncLock)
        {
            entry.DirtyForCanonicalFlush = true;
            entry.LastActivityUtc = DateTime.UtcNow;
        }
    }

    public void RecordPageDocumentSaved(string notebookId, PageDocument document, NotePage? pageMeta = null)
    {
        if (!TryGetEntry(notebookId, out var entry) || entry.IsReadOnlyNewerSchema) return;

        bool hasNewAttachment = false;
        lock (entry.SyncLock)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            long rev = NextRevision(entry);
            entry.LastEmittedPageSnapshots.TryGetValue(document.PageId, out var previous);

            var delta = NotebookSyncMerger.ComputePageDelta(
                previous,
                document,
                nowTicks,
                assetId => entry.WorkingStore.GetEmbeddedAssetFileName(assetId, document.PageId));
            delta.RevisionCounter = rev;

            foreach (string assetId in delta.ReferencedAssets.Keys)
            {
                hasNewAttachment = true;
                string assetPath = Path.Combine(entry.AssetsDir, $"{assetId}.bin");
                if (!File.Exists(assetPath))
                {
                    var bytes = entry.WorkingStore.TryReadEmbeddedBytes(assetId, document.PageId);
                    if (bytes is { Length: > 0 })
                    {
                        MirrorAssetToSidecar(entry, assetId, bytes);
                    }
                }
            }

            bool hasPageDelta = NotebookSyncMerger.HasAnyChange(delta);
            if (!hasPageDelta && pageMeta == null)
            {
                return;
            }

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
                TimestampUtcTicks = nowTicks,
                RevisionCounter = rev,
                IsImmediateAttachment = hasNewAttachment
            };

            if (pageMeta != null)
            {
                packet.PageUpserts.Add(ToSyncPageOp(pageMeta, nowTicks, rev, DeviceId));
            }
            if (hasPageDelta)
            {
                packet.PageDeltas.Add(delta);
            }

            BufferOutgoingPacketLocked(entry, packet);
            entry.LastEmittedPageSnapshots[document.PageId] = NotebookSyncMerger.CloneDocument(document);
        }

        // Large attachments bypass the 5-second RAM buffer and flush immediately!
        // Also flush immediately when RamBufferFlushInterval == TimeSpan.Zero (fast deterministic tests).
        if (hasNewAttachment || RamBufferFlushInterval <= TimeSpan.Zero)
        {
            lock (entry.FlushLock)
            {
                UpdatePeerPresenceInternal(entry);
                FlushRamBufferUnderFlushLock(entry, forceImmediate: true);
            }
        }
    }

    public void RecordNotebookMetadataChanged(string notebookId, Notebook nb)
    {
        if (!TryGetEntry(notebookId, out var entry) || entry.IsReadOnlyNewerSchema) return;

        lock (entry.SyncLock)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            long rev = NextRevision(entry);
            BufferOutgoingPacketLocked(entry, new SyncOperationPacket
            {
                NotebookId = notebookId,
                DeviceId = DeviceId,
                TimestampUtcTicks = nowTicks,
                RevisionCounter = rev,
                NotebookMeta = new SyncNotebookMetaOp
                {
                    Name = nb.Name,
                    ColorHex = nb.ColorHex,
                    UpdatedAtUtcTicks = nowTicks,
                    RevisionCounter = rev,
                    DeviceId = DeviceId
                }
            });
        }
        bool flushNow = RamBufferFlushInterval <= TimeSpan.Zero;
        if (flushNow)
        {
            lock (entry.FlushLock)
            {
                UpdatePeerPresenceInternal(entry);
                FlushRamBufferUnderFlushLock(entry, forceImmediate: true);
            }
        }
    }

    public void RecordSectionUpserted(string notebookId, Section sec)
    {
        if (!TryGetEntry(notebookId, out var entry) || entry.IsReadOnlyNewerSchema) return;

        lock (entry.SyncLock)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            long rev = NextRevision(entry);
            BufferOutgoingPacketLocked(entry, new SyncOperationPacket
            {
                NotebookId = notebookId,
                DeviceId = DeviceId,
                TimestampUtcTicks = nowTicks,
                RevisionCounter = rev,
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
                        UpdatedAtUtcTicks = nowTicks,
                        RevisionCounter = rev,
                        DeviceId = DeviceId
                    }
                ]
            });
        }
    }

    public void RecordSectionsUpserted(string notebookId, IReadOnlyList<Section> sections)
    {
        if (sections.Count == 0 || !TryGetEntry(notebookId, out var entry) || entry.IsReadOnlyNewerSchema) return;

        lock (entry.SyncLock)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            long rev = NextRevision(entry);
            var packet = new SyncOperationPacket
            {
                NotebookId = notebookId,
                DeviceId = DeviceId,
                TimestampUtcTicks = nowTicks,
                RevisionCounter = rev
            };
            foreach (var sec in sections)
            {
                packet.SectionUpserts.Add(new SyncSectionOp
                {
                    Id = sec.Id,
                    NotebookId = notebookId,
                    Name = sec.Name,
                    ColorHex = sec.ColorHex,
                    CreatedAtUtc = sec.CreatedAtUtc,
                    SortOrder = sec.SortOrder,
                    UpdatedAtUtcTicks = nowTicks,
                    RevisionCounter = rev,
                    DeviceId = DeviceId
                });
            }
            BufferOutgoingPacketLocked(entry, packet);
        }
    }

    public void RecordSectionDeleted(string notebookId, string sectionId)
    {
        if (!TryGetEntry(notebookId, out var entry) || entry.IsReadOnlyNewerSchema) return;

        lock (entry.SyncLock)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            long rev = NextRevision(entry);
            BufferOutgoingPacketLocked(entry, new SyncOperationPacket
            {
                NotebookId = notebookId,
                DeviceId = DeviceId,
                TimestampUtcTicks = nowTicks,
                RevisionCounter = rev,
                DeletedSections = [new SyncDeletedEntity { Id = sectionId, DeletedAtUtcTicks = nowTicks, RevisionCounter = rev, DeviceId = DeviceId }]
            });
        }
    }

    public void RecordPageMetadataUpserted(string notebookId, NotePage page)
    {
        if (!TryGetEntry(notebookId, out var entry) || entry.IsReadOnlyNewerSchema) return;

        lock (entry.SyncLock)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            long rev = NextRevision(entry);
            BufferOutgoingPacketLocked(entry, new SyncOperationPacket
            {
                NotebookId = notebookId,
                DeviceId = DeviceId,
                TimestampUtcTicks = nowTicks,
                RevisionCounter = rev,
                PageUpserts = [ToSyncPageOp(page, nowTicks, rev, DeviceId)]
            });
        }
    }

    public void RecordPagesMetadataUpserted(string notebookId, IReadOnlyList<NotePage> pages)
    {
        if (pages.Count == 0 || !TryGetEntry(notebookId, out var entry) || entry.IsReadOnlyNewerSchema) return;

        lock (entry.SyncLock)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            long rev = NextRevision(entry);
            var packet = new SyncOperationPacket
            {
                NotebookId = notebookId,
                DeviceId = DeviceId,
                TimestampUtcTicks = nowTicks,
                RevisionCounter = rev
            };
            foreach (var p in pages) packet.PageUpserts.Add(ToSyncPageOp(p, nowTicks, rev, DeviceId));
            BufferOutgoingPacketLocked(entry, packet);
        }
    }

    public void RecordPageDeleted(string notebookId, string pageId)
    {
        if (!TryGetEntry(notebookId, out var entry) || entry.IsReadOnlyNewerSchema) return;

        lock (entry.SyncLock)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            long rev = NextRevision(entry);
            entry.LastEmittedPageSnapshots.Remove(pageId);
            entry.PageObjectVersions.Remove(pageId);
            BufferOutgoingPacketLocked(entry, new SyncOperationPacket
            {
                NotebookId = notebookId,
                DeviceId = DeviceId,
                TimestampUtcTicks = nowTicks,
                RevisionCounter = rev,
                DeletedPages = [new SyncDeletedEntity { Id = pageId, DeletedAtUtcTicks = nowTicks, RevisionCounter = rev, DeviceId = DeviceId }]
            });
        }
    }

    public void RecordPagesDeleted(string notebookId, IReadOnlyList<string> pageIds)
    {
        if (pageIds.Count == 0 || !TryGetEntry(notebookId, out var entry) || entry.IsReadOnlyNewerSchema) return;

        lock (entry.SyncLock)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            long rev = NextRevision(entry);
            var packet = new SyncOperationPacket
            {
                NotebookId = notebookId,
                DeviceId = DeviceId,
                TimestampUtcTicks = nowTicks,
                RevisionCounter = rev
            };
            foreach (var pid in pageIds)
            {
                entry.LastEmittedPageSnapshots.Remove(pid);
                entry.PageObjectVersions.Remove(pid);
                packet.DeletedPages.Add(new SyncDeletedEntity { Id = pid, DeletedAtUtcTicks = nowTicks, RevisionCounter = rev, DeviceId = DeviceId });
            }
            BufferOutgoingPacketLocked(entry, packet);
        }
    }

    private static void BufferOutgoingPacketLocked(SyncedNotebookEntry entry, SyncOperationPacket packet)
    {
        entry.RamBuffer.Add(packet);
        entry.DirtyForCanonicalFlush = true;
        entry.LastActivityUtc = DateTime.UtcNow;
        entry.WorkingStore.MarkSyncOpApplied(packet.OpId);
    }

    // ==================== ASYNC TIMER POLLING, ELECTION, COMPACTION & CATCH-UP ====================

    public List<SyncCycleResult> PollAllNotebooks(bool allowIdleCanonicalFlush = true)
    {
        var results = new List<SyncCycleResult>();
        List<SyncedNotebookEntry> snapshot;
        lock (_entriesLock) snapshot = _entries.Values.ToList();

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
        if (entry.IsReadOnlyNewerSchema) return result;

        lock (entry.FlushLock)
        {
            // Refresh cloud placeholder attribute status
            entry.IsCloudPlaceholderWarning = IsCloudPlaceholderFile(entry.CanonicalNotesPath);

            // 1. Master election & 3-minute lazy heartbeat (Spec §5)
            AdvanceMasterElectionInternal(entry);

            // 2. Detect peer activity & flush 5-second RAM buffer (Spec §6A / §6B / §6C)
            UpdatePeerPresenceInternal(entry);
            FlushRamBufferUnderFlushLock(entry, forceImmediate: false);

            // 3. Live reading of peer framed .log files (Slaves & Master both read peer logs via byte offsets!)
            var (appliedOps, opsHierChanged, opsPages) = ReadAllPeerLogsIntoWorkingCacheInternal(entry);
            result.AppliedRemoteOps += appliedOps;
            result.HierarchyChanged |= opsHierChanged;
            foreach (var pid in opsPages) result.ChangedPageIds.Add(pid);

            // 4. Cheap Catch-Up from Notebook.notes via byte-offset-24 SQLite change counter (Spec §6D)
            if (entry.SingleFileWorkingStore != null && !entry.IsCloudPlaceholderWarning)
            {
                uint? currentCounter = NotebookFileStore.ReadSqliteFileChangeCounter(entry.CanonicalNotesPath);
                if (currentCounter.HasValue && currentCounter != entry.LastKnownCanonicalChangeCounter)
                {
                    var (pulled, pullHier, pullPages) = entry.SingleFileWorkingStore.PullMissingChangesFromCanonical(entry.CanonicalNotesPath);
                    entry.LastKnownCanonicalChangeCounter = currentCounter;
                    if (pulled > 0)
                    {
                        result.AppliedRemoteOps += pulled;
                        result.HierarchyChanged |= pullHier;
                        foreach (var pid in pullPages)
                        {
                            result.ChangedPageIds.Add(pid);
                            lock (entry.SyncLock)
                            {
                                entry.LastEmittedPageSnapshots[pid] = entry.WorkingStore.LoadPageDocument(pid);
                            }
                        }
                    }
                }
            }

            // 5. Master-only duties: Conflict copy auto-heal, 60s compaction into Notebook.notes, log & tombstone cleanup!
            if (entry.Role == SyncNodeRole.Master)
            {
                var (mergedConflicts, conflictHier, conflictPages) = MergeOneDriveConflictCopiesInternal(entry);
                result.MergedConflictCopies += mergedConflicts;
                result.HierarchyChanged |= conflictHier;
                foreach (var pid in conflictPages) result.ChangedPageIds.Add(pid);

                bool dueForCompaction;
                lock (entry.SyncLock)
                {
                    bool hasWork = entry.DirtyForCanonicalFlush || entry.PendingCompactionDeltas.Count > 0;
                    dueForCompaction = allowIdleCanonicalFlush &&
                                       hasWork &&
                                       (DateTime.UtcNow - entry.LastCompactionUtc) >= CompactionInterval;
                }

                if (dueForCompaction)
                {
                    if (CompactToCanonicalNotesUnderFlushLock(entry))
                    {
                        result.FlushedToCanonicalNotes = true;
                        CleanupIdleMergedLogsInternal(entry);
                        RunPeriodicTombstonePruningInternal(entry);
                    }
                }
            }
        }

        return result;
    }

    // ==================== MASTER ELECTION & LAZY HEARTBEAT (SPEC §5) ====================

    private void AdvanceMasterElectionInternal(SyncedNotebookEntry entry)
    {
        EnsureHiddenSidecarDirectory(entry.SyncSidecarDir);
        DateTime now = DateTime.UtcNow;

        var activeLocks = ScanMasterLocksAndPruneStaleInternal(entry.SyncSidecarDir, now);
        bool hasOtherActiveMaster = activeLocks.Any(l => !string.Equals(l.DeviceId, DeviceId, StringComparison.OrdinalIgnoreCase));

        if (entry.Role == SyncNodeRole.Master)
        {
            // Check if a lower-ID competing master appeared due to offline split-brain
            string? lowerCompetitor = activeLocks
                .Where(l => string.CompareOrdinal(l.DeviceId, DeviceId) < 0)
                .Select(l => l.DeviceId)
                .FirstOrDefault();

            if (lowerCompetitor != null)
            {
                // Yield Master cleanly to alphabetically lower DeviceId!
                TryDeleteFileWithRetry(entry.OwnLockPath);
                entry.Role = SyncNodeRole.Slave;
                return;
            }

            // Lazy heartbeat: refresh UTC timestamp every 3 minutes
            if (!File.Exists(entry.OwnLockPath) || (now - entry.LastHeartbeatWriteUtc) >= MasterHeartbeatInterval)
            {
                WriteMasterLockTimestamp(entry.OwnLockPath, now);
                entry.LastHeartbeatWriteUtc = now;
            }
            return;
        }

        if (entry.Role == SyncNodeRole.Candidate)
        {
            // If a strictly lower active lock already exists, step down immediately
            if (activeLocks.Any(l => string.CompareOrdinal(l.DeviceId, DeviceId) < 0))
            {
                TryDeleteFileWithRetry(entry.OwnLockPath);
                entry.Role = SyncNodeRole.Slave;
                return;
            }

            // Wait full 15-second Wait-and-Verify window before taking Master ownership
            if ((now - entry.CandidateStartedUtc) >= ElectionWaitWindow)
            {
                // Re-scan after wait window
                activeLocks = ScanMasterLocksAndPruneStaleInternal(entry.SyncSidecarDir, now);
                string? winner = activeLocks
                    .OrderBy(l => l.DeviceId, StringComparer.Ordinal)
                    .Select(l => l.DeviceId)
                    .FirstOrDefault();

                if (string.Equals(winner, DeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    entry.Role = SyncNodeRole.Master;
                    WriteMasterLockTimestamp(entry.OwnLockPath, now);
                    entry.LastHeartbeatWriteUtc = now;
                }
                else
                {
                    TryDeleteFileWithRetry(entry.OwnLockPath);
                    entry.Role = SyncNodeRole.Slave;
                }
            }
            return;
        }

        // Currently Slave: if NO active master lock exists, start a Wait-and-Verify election!
        if (!hasOtherActiveMaster)
        {
            WriteMasterLockTimestamp(entry.OwnLockPath, now);
            entry.LastHeartbeatWriteUtc = now;
            entry.CandidateStartedUtc = now;
            if (ElectionWaitWindow <= TimeSpan.Zero)
            {
                entry.Role = SyncNodeRole.Master;
            }
            else
            {
                entry.Role = SyncNodeRole.Candidate;
            }
        }
    }

    private List<(string DeviceId, string LockPath, DateTime TimestampUtc)> ScanMasterLocksAndPruneStaleInternal(string sidecarDir, DateTime nowUtc)
    {
        var active = new List<(string DeviceId, string LockPath, DateTime TimestampUtc)>();
        if (!Directory.Exists(sidecarDir)) return active;

        string[] lockFiles;
        try { lockFiles = Directory.GetFiles(sidecarDir, "master_*.lock", SearchOption.TopDirectoryOnly); }
        catch { return active; }

        foreach (string path in lockFiles)
        {
            string fileName = Path.GetFileNameWithoutExtension(path); // master_<deviceId>
            if (!fileName.StartsWith("master_", StringComparison.OrdinalIgnoreCase)) continue;
            string lockDevId = fileName["master_".Length..];
            if (string.IsNullOrWhiteSpace(lockDevId)) continue;

            DateTime ts = ReadMasterLockTimestamp(path);
            if ((nowUtc - ts) > MasterStaleThreshold)
            {
                // Stale (> 6 minutes without heartbeat): delete cleanly!
                TryDeleteFileWithRetry(path);
                continue;
            }

            active.Add((lockDevId, path, ts));
        }

        return active;
    }

    private static void WriteMasterLockTimestamp(string lockPath, DateTime utcNow)
    {
        try
        {
            SyncDeltaLog.ExecuteWithBackoff(() =>
            {
                File.WriteAllText(lockPath, utcNow.ToString("O"));
            });
        }
        catch { }
    }

    private static DateTime ReadMasterLockTimestamp(string lockPath)
    {
        try
        {
            string text = File.ReadAllText(lockPath).Trim();
            if (DateTime.TryParse(text, null, System.Globalization.DateTimeStyles.RoundtripKind, out var dt))
            {
                return dt.ToUniversalTime();
            }
            return File.GetLastWriteTimeUtc(lockPath);
        }
        catch
        {
            try { return File.GetLastWriteTimeUtc(lockPath); }
            catch { return DateTime.MinValue; }
        }
    }

    // ==================== RAM BUFFER FLUSH (SOLO-MASTER FAST PATH VS MULTI-USER LOGS) ====================

    private void UpdatePeerPresenceInternal(SyncedNotebookEntry entry)
    {
        if (!Directory.Exists(entry.SyncSidecarDir))
        {
            entry.HasOtherActivePeers = false;
            return;
        }

        try
        {
            string ownLogPrefix = $"{DeviceId}_";
            bool anyPeerLog = Directory.EnumerateFiles(entry.SyncSidecarDir, "*.log", SearchOption.TopDirectoryOnly)
                .Any(f => !Path.GetFileName(f).StartsWith(ownLogPrefix, StringComparison.OrdinalIgnoreCase));
            bool anyPeerLock = Directory.EnumerateFiles(entry.SyncSidecarDir, "master_*.lock", SearchOption.TopDirectoryOnly)
                .Any(f => !string.Equals(Path.GetFileName(f), $"master_{DeviceId}.lock", StringComparison.OrdinalIgnoreCase));
            entry.HasOtherActivePeers = anyPeerLog || anyPeerLock;
        }
        catch
        {
            entry.HasOtherActivePeers = false;
        }
    }

    private void FlushRamBufferUnderFlushLock(SyncedNotebookEntry entry, bool forceImmediate)
    {
        List<SyncOperationPacket> batch;
        List<SyncOperationPacket>? backfilledForPeers = null;
        lock (entry.SyncLock)
        {
            bool timeElapsed = (DateTime.UtcNow - entry.LastRamFlushUtc) >= RamBufferFlushInterval;
            if (entry.RamBuffer.Count > 0 && (forceImmediate || timeElapsed))
            {
                batch = entry.RamBuffer.ToList();
                entry.RamBuffer.Clear();
                entry.LastRamFlushUtc = DateTime.UtcNow;
                entry.PendingCompactionDeltas.AddRange(batch);
            }
            else
            {
                batch = [];
            }

            // If a second peer just appeared while Master had uncompacted solo deltas, backfill them to OwnLogPath
            // so the peer receives them live in seconds instead of waiting up to 60s for compaction!
            if (entry.HasOtherActivePeers && entry.PendingCompactionDeltas.Count > 0)
            {
                var unlogged = entry.PendingCompactionDeltas
                    .Where(p => string.Equals(p.DeviceId, DeviceId, StringComparison.OrdinalIgnoreCase) && !entry.LoggedOpIds.Contains(p.OpId))
                    .ToList();
                if (unlogged.Count > 0)
                {
                    backfilledForPeers = unlogged;
                }
            }
        }

        if (batch.Count == 0 && backfilledForPeers == null) return;

        // Spec §6B — Solo-Master Fast Path (Zero Sidecar Churn):
        // If Master and no other active peer .log files or locks exist, DO NOT write any .log file!
        if (entry.Role == SyncNodeRole.Master && !entry.HasOtherActivePeers)
        {
            // Large attachments bypass the 60s compaction window and commit to Notebook.notes right away!
            if (forceImmediate && batch.Any(p => p.IsImmediateAttachment))
            {
                CompactToCanonicalNotesUnderFlushLock(entry);
            }
            return;
        }

        // Spec §6C — Multi-User Mode (Slave, Candidate, or Master with active peers):
        // Append CRC32-framed delta batch to .Notebook.sync/<deviceID>_<sessionID>.log
        var toWrite = new List<SyncOperationPacket>();
        lock (entry.SyncLock)
        {
            if (backfilledForPeers != null)
            {
                foreach (var p in backfilledForPeers)
                {
                    if (entry.LoggedOpIds.Add(p.OpId)) toWrite.Add(p);
                }
            }
            foreach (var p in batch)
            {
                if (entry.LoggedOpIds.Add(p.OpId)) toWrite.Add(p);
            }
        }

        if (toWrite.Count == 0) return;

        try
        {
            EnsureHiddenSidecarDirectory(entry.SyncSidecarDir);
            SyncDeltaLog.AppendFrames(entry.OwnLogPath, toWrite);
        }
        catch { }
    }

    // ==================== LIVE PEER LOG READING (SPEC §6C) ====================

    private (int AppliedOps, bool HierarchyChanged, HashSet<string> ChangedPages) ReadAllPeerLogsIntoWorkingCacheInternal(SyncedNotebookEntry entry)
    {
        int applied = 0;
        bool hierarchyChanged = false;
        var changedPages = new HashSet<string>(StringComparer.Ordinal);

        if (!Directory.Exists(entry.SyncSidecarDir)) return (0, false, changedPages);

        string[] logFiles;
        try { logFiles = Directory.GetFiles(entry.SyncSidecarDir, "*.log", SearchOption.TopDirectoryOnly); }
        catch { return (0, false, changedPages); }

        string ownLogPrefix = $"{DeviceId}_";

        foreach (string logPath in logFiles)
        {
            string fileName = Path.GetFileName(logPath);
            if (fileName.StartsWith(ownLogPrefix, StringComparison.OrdinalIgnoreCase)) continue;

            entry.PeerLogReadOffsets.TryGetValue(logPath, out long offset);
            List<SyncOperationPacket> newPackets;
            try
            {
                newPackets = SyncDeltaLog.ReadValidFrames(logPath, ref offset);
            }
            catch
            {
                continue;
            }

            entry.PeerLogReadOffsets[logPath] = offset;
            if (newPackets.Count == 0) continue;

            // Apply peer deltas directly into our local cache DB for near-instant UI updates!
            int cnt;
            bool hier;
            HashSet<string> pages;
            if (entry.SingleFileWorkingStore != null)
            {
                (cnt, _, hier, pages) = entry.SingleFileWorkingStore.ApplyDeltaPacketsInPlace(
                    newPackets,
                    assetId => TryReadSidecarAsset(entry, assetId));
            }
            else
            {
                (cnt, hier, pages) = ApplyPacketsToGenericStoreInternal(entry, newPackets);
            }

            if (cnt > 0)
            {
                applied += cnt;
                hierarchyChanged |= hier;
                foreach (var pid in pages)
                {
                    changedPages.Add(pid);
                    lock (entry.SyncLock)
                    {
                        entry.LastEmittedPageSnapshots[pid] = entry.WorkingStore.LoadPageDocument(pid);
                    }
                }

                // If we are Master, queue these peer deltas for the next Notebook.notes compaction too!
                if (entry.Role == SyncNodeRole.Master)
                {
                    lock (entry.SyncLock)
                    {
                        entry.PendingCompactionDeltas.AddRange(newPackets);
                        entry.DirtyForCanonicalFlush = true;
                    }
                }
            }
        }

        return (applied, hierarchyChanged, changedPages);
    }

    private (int AppliedCount, bool HierarchyChanged, HashSet<string> ChangedPages) ApplyPacketsToGenericStoreInternal(
        SyncedNotebookEntry entry,
        IReadOnlyList<SyncOperationPacket> packets)
    {
        int count = 0;
        bool hierChanged = false;
        var changedPages = new HashSet<string>(StringComparer.Ordinal);
        foreach (var packet in packets)
        {
            if (string.IsNullOrWhiteSpace(packet.OpId) || entry.WorkingStore.IsSyncOpApplied(packet.OpId)) continue;
            if (packet.NotebookMeta != null)
            {
                var nb = entry.WorkingStore.LoadNotebook();
                nb.Name = packet.NotebookMeta.Name;
                nb.ColorHex = packet.NotebookMeta.ColorHex;
                entry.WorkingStore.SaveMetadata(nb);
                hierChanged = true;
            }
            foreach (var sec in packet.SectionUpserts)
            {
                entry.WorkingStore.UpsertSection(new Section { Id = sec.Id, NotebookId = sec.NotebookId, Name = sec.Name, ColorHex = sec.ColorHex, CreatedAtUtc = sec.CreatedAtUtc, SortOrder = sec.SortOrder });
                hierChanged = true;
            }
            foreach (var del in packet.DeletedSections)
            {
                entry.WorkingStore.DeleteSection(del.Id);
                hierChanged = true;
            }
            foreach (var pg in packet.PageUpserts)
            {
                entry.WorkingStore.UpsertPageMetadata(new NotePage { Id = pg.Id, SectionId = pg.SectionId, Title = pg.Title, CreatedAtUtc = pg.CreatedAtUtc, UpdatedAtUtc = pg.UpdatedAtUtc, SortOrder = pg.SortOrder, IndentLevel = pg.IndentLevel });
                hierChanged = true;
            }
            foreach (var del in packet.DeletedPages)
            {
                entry.WorkingStore.DeletePage(del.Id);
                hierChanged = true;
                changedPages.Add(del.Id);
            }
            foreach (var delta in packet.PageDeltas)
            {
                foreach (var (assetId, fileName) in delta.ReferencedAssets)
                {
                    if (!entry.WorkingStore.HasEmbeddedPdf(assetId, delta.PageId))
                    {
                        var bytes = TryReadSidecarAsset(entry, assetId);
                        if (bytes is { Length: > 0 })
                        {
                            entry.WorkingStore.StoreEmbeddedAsset(assetId, fileName, bytes, delta.PageId);
                        }
                    }
                }
                var doc = entry.WorkingStore.LoadPageDocument(delta.PageId);
                var versions = GetOrLoadPageObjectVersions(entry, delta.PageId);
                var updated = new Dictionary<string, (long Ticks, string DeviceId, bool IsDeleted)>(StringComparer.Ordinal);
                if (NotebookSyncMerger.ApplyPageDelta(doc, delta, packet.DeviceId, versions, updated))
                {
                    entry.WorkingStore.SavePageDocument(doc);
                    changedPages.Add(delta.PageId);
                }
                if (updated.Count > 0) entry.WorkingStore.SavePageObjectVersions(delta.PageId, updated);
            }
            entry.WorkingStore.MarkSyncOpApplied(packet.OpId);
            count++;
        }
        return (count, hierChanged, changedPages);
    }

    // ==================== MASTER IN-PLACE COMPACTION INTO NOTEBOOK.NOTES (SPEC §6B & §6C) ====================

    private bool CompactToCanonicalNotesUnderFlushLock(SyncedNotebookEntry entry)
    {
        if (entry.IsReadOnlyNewerSchema || entry.IsCloudPlaceholderWarning) return false;

        // First make sure all peer logs have been read up to their latest valid offset
        ReadAllPeerLogsIntoWorkingCacheInternal(entry);

        List<SyncOperationPacket> toCompact;
        lock (entry.SyncLock)
        {
            if (entry.RamBuffer.Count > 0)
            {
                entry.PendingCompactionDeltas.AddRange(entry.RamBuffer);
                entry.RamBuffer.Clear();
            }
            toCompact = entry.PendingCompactionDeltas.ToList();
        }

        try
        {
            if (entry.WorkingStore.IsSplitFormat)
            {
                entry.WorkingStore.CopySnapshotToFile(entry.CanonicalNotesPath);
            }
            else if (File.Exists(entry.CanonicalNotesPath) && toCompact.Count > 0)
            {
                // Open Notebook.notes directly in DELETE/FULL mode, apply ONLY the incremental deltas in ONE short
                // transaction assigning monotonic SyncSeq, and IMMEDIATELY close Notebook.notes!
                var canonicalStore = new NotebookFileStore(entry.CanonicalNotesPath, useWalMode: false);
                var (_, maxSeq, _, _) = canonicalStore.ApplyDeltaPacketsInPlace(
                    toCompact,
                    assetId => entry.WorkingStore.TryReadEmbeddedBytes(assetId) ?? TryReadSidecarAsset(entry, assetId));

                // Keep local cache's last_seen_sync_seq aligned with canonical so we don't re-pull our own writes
                if (entry.SingleFileWorkingStore != null && maxSeq > 0)
                {
                    entry.SingleFileWorkingStore.SetSyncStateInt("last_seen_sync_seq", maxSeq);
                    entry.SingleFileWorkingStore.SetSyncStateInt("next_sync_seq", maxSeq);
                }

                // Record updated header change counter & local stamp
                entry.LastKnownCanonicalChangeCounter = NotebookFileStore.ReadSqliteFileChangeCounter(entry.CanonicalNotesPath);
                SplitNotebookStore.WriteFileStamp(entry.CanonicalNotesPath, entry.WorkingStore.FilePath + ".stamp");
            }
            else if (!File.Exists(entry.CanonicalNotesPath))
            {
                // First-time creation of Notebook.notes
                entry.WorkingStore.CopySnapshotToFile(entry.CanonicalNotesPath);
                entry.LastKnownCanonicalChangeCounter = NotebookFileStore.ReadSqliteFileChangeCounter(entry.CanonicalNotesPath);
                SplitNotebookStore.WriteFileStamp(entry.CanonicalNotesPath, entry.WorkingStore.FilePath + ".stamp");
            }

            // Record compacted byte offsets for every .log file so CleanupIdleMergedLogsInternal knows they're safe to delete
            if (Directory.Exists(entry.SyncSidecarDir))
            {
                foreach (var kv in entry.PeerLogReadOffsets)
                {
                    entry.MasterCompactedLogOffsets[kv.Key] = kv.Value;
                }
                if (File.Exists(entry.OwnLogPath))
                {
                    try { entry.MasterCompactedLogOffsets[entry.OwnLogPath] = new FileInfo(entry.OwnLogPath).Length; } catch { }
                }
            }

            lock (entry.SyncLock)
            {
                foreach (var p in toCompact)
                {
                    entry.PendingCompactionDeltas.Remove(p);
                    entry.LoggedOpIds.Remove(p.OpId);
                }
                if (entry.PendingCompactionDeltas.Count == 0 && entry.RamBuffer.Count == 0)
                {
                    entry.DirtyForCanonicalFlush = false;
                }
                entry.LastCompactionUtc = DateTime.UtcNow;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    // ==================== CLEANUP & AUTO-HEALING (SPEC §8) ====================

    private void CleanupIdleMergedLogsInternal(SyncedNotebookEntry entry)
    {
        if (!Directory.Exists(entry.SyncSidecarDir)) return;
        DateTime now = DateTime.UtcNow;

        try
        {
            foreach (string logPath in Directory.GetFiles(entry.SyncSidecarDir, "*.log", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var fi = new FileInfo(logPath);
                    if (!fi.Exists) continue;
                    bool isIdle = (now - fi.LastWriteTimeUtc) >= LogCleanupIdleAge;
                    bool fullyMerged = entry.MasterCompactedLogOffsets.TryGetValue(logPath, out long mergedOff) &&
                                       mergedOff >= fi.Length;

                    if (isIdle && fullyMerged)
                    {
                        TryDeleteFileWithRetry(logPath);
                        entry.PeerLogReadOffsets.Remove(logPath);
                        entry.MasterCompactedLogOffsets.Remove(logPath);
                    }
                }
                catch { }
            }

            // Also prune transient .Notebook.sync/assets/*.bin files already safely embedded in Notebook.notes & idle > 10 min
            if (Directory.Exists(entry.AssetsDir) && !entry.WorkingStore.IsSplitFormat && File.Exists(entry.CanonicalNotesPath))
            {
                var canonicalStore = new NotebookFileStore(entry.CanonicalNotesPath, useWalMode: false);
                foreach (string binPath in Directory.GetFiles(entry.AssetsDir, "*.bin", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        var fi = new FileInfo(binPath);
                        if ((now - fi.LastWriteTimeUtc) < LogCleanupIdleAge) continue;
                        string assetId = Path.GetFileNameWithoutExtension(binPath);
                        if (canonicalStore.HasEmbeddedPdf(assetId))
                        {
                            TryDeleteFileWithRetry(binPath);
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }
    }

    private void RunPeriodicTombstonePruningInternal(SyncedNotebookEntry entry)
    {
        if (entry.WorkingStore.IsSplitFormat || !File.Exists(entry.CanonicalNotesPath)) return;
        try
        {
            var canonicalStore = new NotebookFileStore(entry.CanonicalNotesPath, useWalMode: false);
            int pruned = canonicalStore.PruneOldTombstonesAndIncrementalVacuum(TimeSpan.FromDays(30), minTombstones: 1000, maxVacuumPages: 100);
            if (pruned > 0)
            {
                entry.LastKnownCanonicalChangeCounter = NotebookFileStore.ReadSqliteFileChangeCounter(entry.CanonicalNotesPath);
                SplitNotebookStore.WriteFileStamp(entry.CanonicalNotesPath, entry.WorkingStore.FilePath + ".stamp");
                entry.SingleFileWorkingStore?.PruneOldTombstonesAndIncrementalVacuum(TimeSpan.FromDays(30), minTombstones: 1000, maxVacuumPages: 100, force: true);
            }
        }
        catch { }
    }

    private (int MergedCount, bool HierarchyChanged, HashSet<string> ChangedPages) MergeOneDriveConflictCopiesInternal(SyncedNotebookEntry entry)
    {
        int merged = 0;
        bool hierarchyChanged = false;
        var changedPages = new HashSet<string>(StringComparer.Ordinal);

        string canonicalFull = Path.GetFullPath(entry.CanonicalNotesPath);
        string? dir = Path.GetDirectoryName(canonicalFull);
        string canonicalBase = Path.GetFileNameWithoutExtension(canonicalFull);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return (0, false, changedPages);

        string[] candidates;
        try { candidates = Directory.GetFiles(dir, "*.notes", SearchOption.TopDirectoryOnly); }
        catch { return (0, false, changedPages); }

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

                // Merge into canonical Notebook.notes as well
                if (!entry.WorkingStore.IsSplitFormat && File.Exists(canonicalFull))
                {
                    var canonicalStore = new NotebookFileStore(canonicalFull, useWalMode: false);
                    NotebookSyncMerger.MergeNotebookStores(canonicalStore, conflictStore);
                    entry.LastKnownCanonicalChangeCounter = NotebookFileStore.ReadSqliteFileChangeCounter(canonicalFull);
                    SplitNotebookStore.WriteFileStamp(canonicalFull, entry.WorkingStore.FilePath + ".stamp");
                }

                hierarchyChanged |= hierChanged;
                foreach (string pid in pagesChanged)
                {
                    changedPages.Add(pid);
                    lock (entry.SyncLock)
                    {
                        entry.LastEmittedPageSnapshots[pid] = entry.WorkingStore.LoadPageDocument(pid);
                    }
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

    // ==================== MID-SESSION COMPACT & GRACEFUL SHUTDOWN (SPEC §7) ====================

    /// <summary>
    /// Mid-session flush: flushes pending RAM buffers and compacts Master notebooks directly into
    /// <c>Notebook.notes</c> WITHOUT releasing the Master lock or ending the session.
    /// </summary>
    public void CompactAllNow()
    {
        List<SyncedNotebookEntry> snapshot;
        lock (_entriesLock) snapshot = _entries.Values.ToList();

        foreach (var entry in snapshot)
        {
            if (entry.IsReadOnlyNewerSchema) continue;
            try
            {
                lock (entry.FlushLock)
                {
                    UpdatePeerPresenceInternal(entry);
                    FlushRamBufferUnderFlushLock(entry, forceImmediate: true);
                    if (entry.Role == SyncNodeRole.Master || (entry.Role == SyncNodeRole.Candidate && !entry.HasOtherActivePeers))
                    {
                        CompactToCanonicalNotesUnderFlushLock(entry);
                    }
                }
            }
            catch { }
        }
    }

    public void FlushAllOnShutdown(bool forceFlushAll = false)
    {
        List<SyncedNotebookEntry> snapshot;
        lock (_entriesLock) snapshot = _entries.Values.ToList();

        foreach (var entry in snapshot)
        {
            if (entry.IsReadOnlyNewerSchema) continue;
            try
            {
                lock (entry.FlushLock)
                {
                    FlushSingleEntryOnShutdownLocked(entry, forceFlushCanonical: forceFlushAll);
                }
            }
            catch { }
        }
    }

    public void FlushAllJournalsNow()
    {
        List<SyncedNotebookEntry> snapshot;
        lock (_entriesLock) snapshot = _entries.Values.ToList();

        foreach (var entry in snapshot)
        {
            if (entry.IsReadOnlyNewerSchema) continue;
            lock (entry.FlushLock)
            {
                FlushRamBufferUnderFlushLock(entry, forceImmediate: true);
            }
        }
    }

    private void FlushSingleEntryOnShutdownLocked(SyncedNotebookEntry entry, bool forceFlushCanonical)
    {
        // 1. Flush any pending 5-second RAM buffer
        FlushRamBufferUnderFlushLock(entry, forceImmediate: true);

        bool shouldCompact;
        lock (entry.SyncLock)
        {
            shouldCompact = forceFlushCanonical || entry.DirtyForCanonicalFlush || entry.PendingCompactionDeltas.Count > 0;
        }

        // 2. If Master (or solo candidate with dirty edits): run one final compaction & delete master_<deviceID>.lock!
        if (entry.Role == SyncNodeRole.Master || (entry.Role == SyncNodeRole.Candidate && !entry.HasOtherActivePeers))
        {
            if (shouldCompact)
            {
                CompactToCanonicalNotesUnderFlushLock(entry);
            }
            TryDeleteFileWithRetry(entry.OwnLockPath);
            entry.Role = SyncNodeRole.Slave;

            // Remove sidecar directory cleanly if empty (keeps OneDrive folder spotless in solo mode!)
            TryDeleteDirectoryIfEmpty(entry.AssetsDir);
            TryDeleteDirectoryIfEmpty(entry.SyncSidecarDir);
        }
        else if (entry.Role == SyncNodeRole.Candidate)
        {
            TryDeleteFileWithRetry(entry.OwnLockPath);
            entry.Role = SyncNodeRole.Slave;
        }
    }

    // ==================== WATCHERS & HELPERS ====================

    private void StartWatchers(SyncedNotebookEntry entry)
    {
        try
        {
            if (Directory.Exists(entry.SyncSidecarDir))
            {
                var sidecarWatcher = new FileSystemWatcher(entry.SyncSidecarDir)
                {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    IncludeSubdirectories = false,
                    EnableRaisingEvents = true
                };
                void OnSidecarEvent(object? _, FileSystemEventArgs __)
                {
                    lock (entry.SyncLock) entry.NeedsPoll = true;
                }
                sidecarWatcher.Created += OnSidecarEvent;
                sidecarWatcher.Changed += OnSidecarEvent;
                sidecarWatcher.Deleted += OnSidecarEvent;
                entry.SidecarWatcher = sidecarWatcher;
            }

            string? dir = Path.GetDirectoryName(entry.CanonicalNotesPath);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                var canonWatcher = new FileSystemWatcher(dir, "*.notes")
                {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    IncludeSubdirectories = false,
                    EnableRaisingEvents = true
                };
                void OnCanonEvent(object? _, FileSystemEventArgs __)
                {
                    lock (entry.SyncLock) entry.NeedsPoll = true;
                }
                canonWatcher.Created += OnCanonEvent;
                canonWatcher.Changed += OnCanonEvent;
                canonWatcher.Renamed += OnCanonEvent;
                entry.CanonicalWatcher = canonWatcher;
            }
        }
        catch { }
    }

    private static void EnsureHiddenSidecarDirectory(string sidecarDir)
    {
        try
        {
            if (!Directory.Exists(sidecarDir))
            {
                Directory.CreateDirectory(sidecarDir);
            }
            var attrs = File.GetAttributes(sidecarDir);
            if ((attrs & FileAttributes.Hidden) == 0)
            {
                File.SetAttributes(sidecarDir, attrs | FileAttributes.Hidden);
            }
        }
        catch { }
    }

    private static void MirrorAssetToSidecar(SyncedNotebookEntry entry, string assetId, byte[] bytes)
    {
        try
        {
            EnsureHiddenSidecarDirectory(entry.SyncSidecarDir);
            Directory.CreateDirectory(entry.AssetsDir);
            string assetPath = Path.Combine(entry.AssetsDir, $"{assetId}.bin");
            if (File.Exists(assetPath)) return;

            string tmp = Path.Combine(entry.AssetsDir, $".{assetId}.{Guid.NewGuid():N}.tmp");
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, assetPath, overwrite: true);
        }
        catch { }
    }

    private static byte[]? TryReadSidecarAsset(SyncedNotebookEntry entry, string assetId)
    {
        string path = Path.Combine(entry.AssetsDir, $"{assetId}.bin");
        if (!File.Exists(path)) return null;
        try { return File.ReadAllBytes(path); }
        catch { return null; }
    }

    private Dictionary<string, (long Ticks, string DeviceId, bool IsDeleted)> GetOrLoadPageObjectVersions(SyncedNotebookEntry entry, string pageId)
    {
        if (!entry.PageObjectVersions.TryGetValue(pageId, out var map))
        {
            map = entry.WorkingStore.LoadPageObjectVersions(pageId);
            entry.PageObjectVersions[pageId] = map;
        }
        return map;
    }

    private static SyncPageMetaOp ToSyncPageOp(NotePage page, long nowTicks, long rev, string deviceId) => new()
    {
        Id = page.Id,
        SectionId = page.SectionId,
        Title = page.Title,
        CreatedAtUtc = page.CreatedAtUtc,
        UpdatedAtUtc = page.UpdatedAtUtc,
        SortOrder = page.SortOrder,
        IndentLevel = page.IndentLevel,
        UpdatedAtUtcTicks = nowTicks,
        RevisionCounter = rev,
        DeviceId = deviceId
    };

    private bool TryGetEntry(string notebookId, out SyncedNotebookEntry entry)
    {
        lock (_entriesLock)
        {
            return _entries.TryGetValue(notebookId, out entry!);
        }
    }

    private static void CopyFileWithRetry(string sourcePath, string destinationPath)
    {
        string? dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        SyncDeltaLog.ExecuteWithBackoff(() => File.Copy(sourcePath, destinationPath, overwrite: true));
    }

    private static void TryDeleteFileWithRetry(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                SyncDeltaLog.ExecuteWithBackoff(() =>
                {
                    if (File.Exists(path)) File.Delete(path);
                });
            }
        }
        catch { }
    }

    private static void TryDeleteDirectoryIfEmpty(string dirPath)
    {
        try
        {
            if (Directory.Exists(dirPath) && !Directory.EnumerateFileSystemEntries(dirPath).Any())
            {
                Directory.Delete(dirPath, recursive: false);
            }
        }
        catch { }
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
