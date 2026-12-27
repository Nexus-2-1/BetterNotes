using BetterNotes.Core.Models;

namespace BetterNotes.Core.Sync;

public sealed class SyncHeartbeat
{
    public string DeviceId { get; set; } = string.Empty;
    public string MachineName { get; set; } = string.Empty;
    public long LastSeenUtcTicks { get; set; }
    public bool IsActive { get; set; }
}

public sealed class SyncDeletedEntity
{
    public string Id { get; set; } = string.Empty;
    public long DeletedAtUtcTicks { get; set; }
    public long RevisionCounter { get; set; }
    public string DeviceId { get; set; } = string.Empty;
}

public sealed class SyncNotebookMetaOp
{
    public string Name { get; set; } = string.Empty;
    public string ColorHex { get; set; } = "#3B82F6";
    public long UpdatedAtUtcTicks { get; set; }
    public long RevisionCounter { get; set; }
    public string DeviceId { get; set; } = string.Empty;
}

public sealed class SyncSectionOp
{
    public string Id { get; set; } = string.Empty;
    public string NotebookId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ColorHex { get; set; } = "#0EA5E9";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public int SortOrder { get; set; }
    public long UpdatedAtUtcTicks { get; set; }
    public long RevisionCounter { get; set; }
    public string DeviceId { get; set; } = string.Empty;
}

public sealed class SyncPageMetaOp
{
    public string Id { get; set; } = string.Empty;
    public string SectionId { get; set; } = string.Empty;
    public string Title { get; set; } = "Untitled page";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public int SortOrder { get; set; }
    public int IndentLevel { get; set; }
    public long UpdatedAtUtcTicks { get; set; }
    public long RevisionCounter { get; set; }
    public string DeviceId { get; set; } = string.Empty;
}

/// <summary>
/// Object-level page delta emitted whenever a page is saved on a device.
/// Contains upserted objects + tombstones for objects explicitly deleted since the previous snapshot,
/// allowing two devices editing the same page simultaneously to merge cleanly without losing strokes/items.
/// </summary>
public sealed class SyncPageDocumentDelta
{
    public string PageId { get; set; } = string.Empty;
    public long TimestampUtcTicks { get; set; }
    public long RevisionCounter { get; set; }

    public PaperBackground? Background { get; set; }
    public PageLayoutMode? PageLayout { get; set; }
    public List<CanvasLayer>? Layers { get; set; }
    public string? ActiveLayerId { get; set; }
    public double? BackgroundSpacing { get; set; }
    public uint? BackgroundLineColorArgb { get; set; }
    public uint? PagePaperColorArgb { get; set; }

    public List<InkStroke> UpsertedStrokes { get; set; } = [];
    public List<string> DeletedStrokeIds { get; set; } = [];

    public List<TextNote> UpsertedTextNotes { get; set; } = [];
    public List<string> DeletedTextNoteIds { get; set; } = [];

    public List<ImagePlacement> UpsertedImages { get; set; } = [];
    public List<string> DeletedImageIds { get; set; } = [];

    public List<EquationNote> UpsertedEquations { get; set; } = [];
    public List<string> DeletedEquationIds { get; set; } = [];

    public List<CanvasLink> UpsertedLinks { get; set; } = [];
    public List<string> DeletedLinkIds { get; set; } = [];

    public List<CanvasTodoList> UpsertedTodoLists { get; set; } = [];
    public List<string> DeletedTodoListIds { get; set; } = [];
    public List<string> ModifiedTodoItemKeys { get; set; } = [];
    public List<string> DeletedTodoItemKeys { get; set; } = [];

    public List<CanvasStopwatch> UpsertedStopwatches { get; set; } = [];
    public List<string> DeletedStopwatchIds { get; set; } = [];

    public List<CanvasStopwatchResult> UpsertedStopwatchResults { get; set; } = [];
    public List<string> DeletedStopwatchResultIds { get; set; } = [];

    public List<PdfPlacement> UpsertedPdfPlacements { get; set; } = [];
    public List<string> DeletedPdfPlacementIds { get; set; } = [];

    public List<CanvasMediaItem> UpsertedMediaItems { get; set; } = [];
    public List<string> DeletedMediaItemIds { get; set; } = [];

    /// <summary>
    /// Referenced asset IDs (SHA-256) and their display filenames so receivers can hydrate missing blobs from .sync/assets/.
    /// </summary>
    public Dictionary<string, string> ReferencedAssets { get; set; } = new();
}

/// <summary>
/// Single immutable gzip-compressed operation packet written only by its owning DeviceId
/// into <c>.sync/&lt;notebookId&gt;/devices/&lt;deviceId&gt;/&lt;ticks&gt;_&lt;seq&gt;.op.gz</c>.
/// </summary>
public sealed class SyncOperationPacket
{
    public int FormatVersion { get; set; } = 2;
    public string OpId { get; set; } = Guid.NewGuid().ToString("N");
    public string NotebookId { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public long TimestampUtcTicks { get; set; } = DateTime.UtcNow.Ticks;
    public long RevisionCounter { get; set; }
    public bool IsImmediateAttachment { get; set; }

    public SyncNotebookMetaOp? NotebookMeta { get; set; }
    public List<SyncSectionOp> SectionUpserts { get; set; } = [];
    public List<SyncDeletedEntity> DeletedSections { get; set; } = [];
    public List<SyncPageMetaOp> PageUpserts { get; set; } = [];
    public List<SyncDeletedEntity> DeletedPages { get; set; } = [];
    public List<SyncPageDocumentDelta> PageDeltas { get; set; } = [];
    public List<SyncDeletedEntity> DeletedAssets { get; set; } = [];
}

public enum SyncNodeRole
{
    SoloLocal = 0,
    Slave = 1,
    Candidate = 2,
    Master = 3
}

/// <summary>
/// Single per-device journal file (<c>.sync/&lt;notebookId&gt;/devices/&lt;deviceId&gt;.sync.gz</c>).
/// Replaces per-op file spam and periodic heartbeat files with one compact file per device.
/// </summary>
public sealed class SyncDeviceJournal
{
    public int FormatVersion { get; set; } = 2;
    public string NotebookId { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public string MachineName { get; set; } = string.Empty;
    public long LastModifiedUtcTicks { get; set; } = DateTime.UtcNow.Ticks;
    public bool IsActive { get; set; } = true;
    public List<SyncOperationPacket> Ops { get; set; } = [];
}

/// <summary>
/// Result returned after a sync poll or conflict merge so the UI knows what to refresh.
/// </summary>
public sealed class SyncCycleResult
{
    public string NotebookId { get; init; } = string.Empty;
    public int AppliedRemoteOps { get; set; }
    public int MergedConflictCopies { get; set; }
    public bool HierarchyChanged { get; set; }
    public HashSet<string> ChangedPageIds { get; } = new(StringComparer.Ordinal);
    public bool FlushedToCanonicalNotes { get; set; }
}
