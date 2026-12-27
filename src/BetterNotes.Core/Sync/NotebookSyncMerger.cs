using System.Text.Json;
using BetterNotes.Core.Models;
using BetterNotes.Core.Storage;

namespace BetterNotes.Core.Sync;

/// <summary>
/// Deterministic object-level LWW / CRDT merger for BetterNotes pages and notebooks.
/// Tracks per-object (TimestampUtcTicks, DeviceId) versions so two devices editing the exact same object
/// concurrently ALWAYS converge to the identical state regardless of sync arrival order, and merges
/// To-Do List items individually so concurrent checkbox/task edits on the same list never overwrite each other.
/// </summary>
public static class NotebookSyncMerger
{
    private static readonly JsonSerializerOptions CompareJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static bool IsIncomingNewer(long incomingTicks, string incomingDeviceId, (long Ticks, string DeviceId, bool IsDeleted) current)
    {
        if (incomingTicks != current.Ticks)
        {
            return incomingTicks > current.Ticks;
        }
        return string.CompareOrdinal(incomingDeviceId, current.DeviceId) > 0;
    }

    public static SyncPageDocumentDelta ComputePageDelta(
        PageDocument? previous,
        PageDocument current,
        long timestampUtcTicks,
        Func<string, string?>? assetFileNameResolver = null)
    {
        var delta = new SyncPageDocumentDelta
        {
            PageId = current.PageId,
            TimestampUtcTicks = timestampUtcTicks
        };

        if (previous == null || previous.Background != current.Background)
            delta.Background = current.Background;
        if (previous == null || previous.PageLayout != current.PageLayout)
            delta.PageLayout = current.PageLayout;
        if (previous == null || !LayersEqual(previous.Layers, current.Layers))
            delta.Layers = current.Layers.Select(l => l.Clone()).ToList();
        if (previous == null || !string.Equals(previous.ActiveLayerId, current.ActiveLayerId, StringComparison.Ordinal))
            delta.ActiveLayerId = current.ActiveLayerId;
        if (previous == null || Math.Abs(previous.BackgroundSpacing - current.BackgroundSpacing) > 1e-4)
            delta.BackgroundSpacing = current.BackgroundSpacing;
        if (previous == null || previous.BackgroundLineColorArgb != current.BackgroundLineColorArgb)
            delta.BackgroundLineColorArgb = current.BackgroundLineColorArgb;
        if (previous == null || previous.PagePaperColorArgb != current.PagePaperColorArgb)
            delta.PagePaperColorArgb = current.PagePaperColorArgb;

        DiffList(previous?.Strokes, current.Strokes, s => s.Id, delta.UpsertedStrokes, delta.DeletedStrokeIds);
        DiffList(previous?.TextNotes, current.TextNotes, n => n.Id, delta.UpsertedTextNotes, delta.DeletedTextNoteIds);
        DiffList(previous?.Images, current.Images, i => i.Id, delta.UpsertedImages, delta.DeletedImageIds);
        DiffList(previous?.Equations, current.Equations, e => e.Id, delta.UpsertedEquations, delta.DeletedEquationIds);
        DiffList(previous?.Links, current.Links, l => l.Id, delta.UpsertedLinks, delta.DeletedLinkIds);
        DiffList(previous?.TodoLists, current.TodoLists, t => t.Id, delta.UpsertedTodoLists, delta.DeletedTodoListIds);
        foreach (var todo in delta.UpsertedTodoLists)
        {
            var prevTodo = previous?.TodoLists.FirstOrDefault(p => p.Id == todo.Id);
            var prevItems = prevTodo?.Items.ToDictionary(i => i.Id, StringComparer.Ordinal)
                            ?? new Dictionary<string, TodoListItem>(StringComparer.Ordinal);
            var curIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in todo.Items)
            {
                curIds.Add(item.Id);
                if (!prevItems.TryGetValue(item.Id, out var prevItem) ||
                    prevItem.IsChecked != item.IsChecked ||
                    !string.Equals(prevItem.Text, item.Text, StringComparison.Ordinal))
                {
                    delta.ModifiedTodoItemKeys.Add($"{todo.Id}:{item.Id}");
                }
            }
            foreach (var prevId in prevItems.Keys)
            {
                if (!curIds.Contains(prevId))
                {
                    delta.DeletedTodoItemKeys.Add($"{todo.Id}:{prevId}");
                }
            }
        }
        DiffList(previous?.Stopwatches, current.Stopwatches, w => w.Id, delta.UpsertedStopwatches, delta.DeletedStopwatchIds);
        DiffList(previous?.StopwatchResults, current.StopwatchResults, r => r.Id, delta.UpsertedStopwatchResults, delta.DeletedStopwatchResultIds);
        DiffList(previous?.PdfPlacements, current.PdfPlacements, p => p.Id, delta.UpsertedPdfPlacements, delta.DeletedPdfPlacementIds);
        DiffList(previous?.MediaItems, current.MediaItems, m => m.Id, delta.UpsertedMediaItems, delta.DeletedMediaItemIds);

        foreach (var m in delta.UpsertedMediaItems)
        {
            if (!string.IsNullOrWhiteSpace(m.EmbeddedAssetId))
            {
                delta.ReferencedAssets[m.EmbeddedAssetId] = assetFileNameResolver?.Invoke(m.EmbeddedAssetId)
                    ?? (string.IsNullOrWhiteSpace(m.FileName) ? "media.bin" : m.FileName);
            }
        }

        foreach (var img in delta.UpsertedImages)
        {
            if (!string.IsNullOrWhiteSpace(img.EmbeddedAssetId))
            {
                delta.ReferencedAssets[img.EmbeddedAssetId] = assetFileNameResolver?.Invoke(img.EmbeddedAssetId)
                    ?? (string.IsNullOrWhiteSpace(img.FileName) ? "image.png" : img.FileName);
            }
        }

        foreach (var pdf in delta.UpsertedPdfPlacements)
        {
            if (!string.IsNullOrWhiteSpace(pdf.EmbeddedAssetId))
            {
                delta.ReferencedAssets[pdf.EmbeddedAssetId] = assetFileNameResolver?.Invoke(pdf.EmbeddedAssetId)
                    ?? (string.IsNullOrWhiteSpace(pdf.DisplayName) ? "document.pdf" : pdf.DisplayName);
            }
        }

        return delta;
    }

    private static bool LayersEqual(List<CanvasLayer> a, List<CanvasLayer> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i].Id, b[i].Id, StringComparison.Ordinal) ||
                !string.Equals(a[i].Name, b[i].Name, StringComparison.Ordinal) ||
                a[i].IsVisible != b[i].IsVisible ||
                a[i].IsPdfLayer != b[i].IsPdfLayer ||
                Math.Abs(a[i].Opacity - b[i].Opacity) > 0.0005)
            {
                return false;
            }
        }
        return true;
    }

    public static bool HasAnyChange(SyncPageDocumentDelta delta)
    {
        return delta.Background.HasValue ||
               delta.PageLayout.HasValue ||
               delta.Layers != null ||
               delta.ActiveLayerId != null ||
               delta.BackgroundSpacing.HasValue ||
               delta.BackgroundLineColorArgb.HasValue ||
               delta.PagePaperColorArgb.HasValue ||
               delta.UpsertedStrokes.Count > 0 || delta.DeletedStrokeIds.Count > 0 ||
               delta.UpsertedTextNotes.Count > 0 || delta.DeletedTextNoteIds.Count > 0 ||
               delta.UpsertedImages.Count > 0 || delta.DeletedImageIds.Count > 0 ||
               delta.UpsertedEquations.Count > 0 || delta.DeletedEquationIds.Count > 0 ||
               delta.UpsertedLinks.Count > 0 || delta.DeletedLinkIds.Count > 0 ||
               delta.UpsertedTodoLists.Count > 0 || delta.DeletedTodoListIds.Count > 0 ||
               delta.UpsertedStopwatches.Count > 0 || delta.DeletedStopwatchIds.Count > 0 ||
               delta.UpsertedStopwatchResults.Count > 0 || delta.DeletedStopwatchResultIds.Count > 0 ||
               delta.UpsertedPdfPlacements.Count > 0 || delta.DeletedPdfPlacementIds.Count > 0 ||
               delta.UpsertedMediaItems.Count > 0 || delta.DeletedMediaItemIds.Count > 0;
    }

    /// <summary>
    /// Stamps local LWW versions for every object modified/deleted by a locally-emitted delta,
    /// including per-item versions for modified To-Do List items.
    /// </summary>
    public static Dictionary<string, (long Ticks, string DeviceId, bool IsDeleted)> RecordLocalDeltaVersions(
        PageDocument? previous,
        SyncPageDocumentDelta delta,
        string localDeviceId,
        Dictionary<string, (long Ticks, string DeviceId, bool IsDeleted)> versions)
    {
        var updated = new Dictionary<string, (long, string, bool)>(StringComparer.Ordinal);
        long t = delta.RevisionCounter > 0 ? delta.RevisionCounter : delta.TimestampUtcTicks;

        void Stamp(string key, bool isDeleted)
        {
            var ver = (t, localDeviceId, isDeleted);
            versions[key] = ver;
            updated[key] = ver;
        }

        if (delta.Background.HasValue) Stamp("__page:bg", false);
        if (delta.PageLayout.HasValue) Stamp("__page:layout", false);
        if (delta.Layers != null) Stamp("__page:layers", false);
        if (delta.ActiveLayerId != null) Stamp("__page:active_layer", false);
        if (delta.BackgroundSpacing.HasValue) Stamp("__page:spacing", false);
        if (delta.BackgroundLineColorArgb.HasValue) Stamp("__page:lineColor", false);
        if (delta.PagePaperColorArgb.HasValue) Stamp("__page:paperColor", false);

        foreach (var x in delta.UpsertedStrokes) Stamp($"stroke:{x.Id}", false);
        foreach (var id in delta.DeletedStrokeIds) Stamp($"stroke:{id}", true);

        foreach (var x in delta.UpsertedTextNotes) Stamp($"text:{x.Id}", false);
        foreach (var id in delta.DeletedTextNoteIds) Stamp($"text:{id}", true);

        foreach (var x in delta.UpsertedImages) Stamp($"img:{x.Id}", false);
        foreach (var id in delta.DeletedImageIds) Stamp($"img:{id}", true);

        foreach (var x in delta.UpsertedEquations) Stamp($"eq:{x.Id}", false);
        foreach (var id in delta.DeletedEquationIds) Stamp($"eq:{id}", true);

        foreach (var x in delta.UpsertedLinks) Stamp($"link:{x.Id}", false);
        foreach (var id in delta.DeletedLinkIds) Stamp($"link:{id}", true);

        foreach (var todo in delta.UpsertedTodoLists)
        {
            var prevTodo = previous?.TodoLists.FirstOrDefault(p => p.Id == todo.Id);
            if (prevTodo == null || !TodoHeaderEquals(prevTodo, todo))
            {
                Stamp($"todo:{todo.Id}", false);
            }

            var prevItems = prevTodo?.Items.ToDictionary(i => i.Id, StringComparer.Ordinal)
                            ?? new Dictionary<string, TodoListItem>(StringComparer.Ordinal);
            var curIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in todo.Items)
            {
                curIds.Add(item.Id);
                if (!prevItems.TryGetValue(item.Id, out var prevItem) ||
                    prevItem.IsChecked != item.IsChecked ||
                    !string.Equals(prevItem.Text, item.Text, StringComparison.Ordinal))
                {
                    Stamp($"todoitem:{todo.Id}:{item.Id}", false);
                }
            }
            foreach (var prevId in prevItems.Keys)
            {
                if (!curIds.Contains(prevId))
                {
                    Stamp($"todoitem:{todo.Id}:{prevId}", true);
                }
            }
        }
        foreach (var id in delta.DeletedTodoListIds) Stamp($"todo:{id}", true);

        foreach (var x in delta.UpsertedStopwatches) Stamp($"sw:{x.Id}", false);
        foreach (var id in delta.DeletedStopwatchIds) Stamp($"sw:{id}", true);

        foreach (var x in delta.UpsertedStopwatchResults) Stamp($"swres:{x.Id}", false);
        foreach (var id in delta.DeletedStopwatchResultIds) Stamp($"swres:{id}", true);

        foreach (var x in delta.UpsertedPdfPlacements) Stamp($"pdf:{x.Id}", false);
        foreach (var id in delta.DeletedPdfPlacementIds) Stamp($"pdf:{id}", true);

        foreach (var x in delta.UpsertedMediaItems) Stamp($"media:{x.Id}", false);
        foreach (var id in delta.DeletedMediaItemIds) Stamp($"media:{id}", true);

        return updated;
    }

    /// <summary>
    /// Overload that populates a caller-supplied <paramref name="updatedVersionsOut"/> dictionary.
    /// </summary>
    public static bool ApplyPageDelta(
        PageDocument local,
        SyncPageDocumentDelta delta,
        string incomingDeviceId,
        Dictionary<string, (long Ticks, string DeviceId, bool IsDeleted)> versions,
        Dictionary<string, (long Ticks, string DeviceId, bool IsDeleted)> updatedVersionsOut)
    {
        var (changed, updated) = ApplyPageDelta(local, delta, incomingDeviceId, versions);
        foreach (var kv in updated) updatedVersionsOut[kv.Key] = kv.Value;
        return changed;
    }

    /// <summary>
    /// Applies a remote object-level delta onto <paramref name="local"/> using deterministic Lamport
    /// <c>(RevisionCounter, DeviceId)</c> versioning (falling back to UTC ticks for legacy v1 deltas)
    /// so concurrent edits to the same object always converge regardless of clock skew.
    /// </summary>
    public static (bool Changed, Dictionary<string, (long Ticks, string DeviceId, bool IsDeleted)> UpdatedVersions) ApplyPageDelta(
        PageDocument local,
        SyncPageDocumentDelta delta,
        string incomingDeviceId,
        Dictionary<string, (long Ticks, string DeviceId, bool IsDeleted)> versions)
    {
        bool changed = false;
        var updatedVersions = new Dictionary<string, (long, string, bool)>(StringComparer.Ordinal);
        long t = delta.RevisionCounter > 0 ? delta.RevisionCounter : delta.TimestampUtcTicks;

        bool TryWin(string key, bool isDeleted)
        {
            if (versions.TryGetValue(key, out var cur) && !IsIncomingNewer(t, incomingDeviceId, cur))
            {
                return false;
            }
            var next = (t, incomingDeviceId, isDeleted);
            versions[key] = next;
            updatedVersions[key] = next;
            return true;
        }

        if (delta.Background.HasValue && TryWin("__page:bg", false) && local.Background != delta.Background.Value)
        {
            local.Background = delta.Background.Value;
            changed = true;
        }
        if (delta.PageLayout.HasValue && TryWin("__page:layout", false) && local.PageLayout != delta.PageLayout.Value)
        {
            local.PageLayout = delta.PageLayout.Value;
            changed = true;
        }
        if (delta.Layers != null && TryWin("__page:layers", false) && !LayersEqual(local.Layers, delta.Layers))
        {
            local.Layers = delta.Layers.Select(l => l.Clone()).ToList();
            changed = true;
        }
        if (delta.ActiveLayerId != null && TryWin("__page:active_layer", false) && !string.Equals(local.ActiveLayerId, delta.ActiveLayerId, StringComparison.Ordinal))
        {
            local.ActiveLayerId = delta.ActiveLayerId;
            changed = true;
        }
        if (delta.BackgroundSpacing.HasValue && TryWin("__page:spacing", false) && Math.Abs(local.BackgroundSpacing - delta.BackgroundSpacing.Value) > 1e-4)
        {
            local.BackgroundSpacing = delta.BackgroundSpacing.Value;
            changed = true;
        }
        if (delta.BackgroundLineColorArgb.HasValue && TryWin("__page:lineColor", false) && local.BackgroundLineColorArgb != delta.BackgroundLineColorArgb.Value)
        {
            local.BackgroundLineColorArgb = delta.BackgroundLineColorArgb.Value;
            changed = true;
        }
        if (delta.PagePaperColorArgb.HasValue && TryWin("__page:paperColor", false) && local.PagePaperColorArgb != delta.PagePaperColorArgb.Value)
        {
            local.PagePaperColorArgb = delta.PagePaperColorArgb.Value;
            changed = true;
        }

        changed |= ApplyListDeltaLww(local.Strokes, "stroke", s => s.Id, delta.UpsertedStrokes, delta.DeletedStrokeIds, TryWin);
        changed |= ApplyListDeltaLww(local.TextNotes, "text", n => n.Id, delta.UpsertedTextNotes, delta.DeletedTextNoteIds, TryWin);
        changed |= ApplyListDeltaLww(local.Images, "img", i => i.Id, delta.UpsertedImages, delta.DeletedImageIds, TryWin);
        changed |= ApplyListDeltaLww(local.Equations, "eq", e => e.Id, delta.UpsertedEquations, delta.DeletedEquationIds, TryWin);
        changed |= ApplyListDeltaLww(local.Links, "link", l => l.Id, delta.UpsertedLinks, delta.DeletedLinkIds, TryWin);
        changed |= ApplyTodoListDeltaLww(
            local.TodoLists,
            delta.UpsertedTodoLists,
            delta.DeletedTodoListIds,
            delta.ModifiedTodoItemKeys,
            delta.DeletedTodoItemKeys,
            t,
            incomingDeviceId,
            versions,
            updatedVersions);
        changed |= ApplyListDeltaLww(local.Stopwatches, "sw", w => w.Id, delta.UpsertedStopwatches, delta.DeletedStopwatchIds, TryWin);
        changed |= ApplyListDeltaLww(local.StopwatchResults, "swres", r => r.Id, delta.UpsertedStopwatchResults, delta.DeletedStopwatchResultIds, TryWin);
        changed |= ApplyListDeltaLww(local.PdfPlacements, "pdf", p => p.Id, delta.UpsertedPdfPlacements, delta.DeletedPdfPlacementIds, TryWin);
        changed |= ApplyListDeltaLww(local.MediaItems, "media", m => m.Id, delta.UpsertedMediaItems, delta.DeletedMediaItemIds, TryWin);

        return (changed, updatedVersions);
    }

    public static bool MergeFullPageDocuments(
        PageDocument target,
        PageDocument incoming,
        DateTime targetUpdatedUtc,
        DateTime incomingUpdatedUtc)
    {
        bool incomingIsNewer = incomingUpdatedUtc > targetUpdatedUtc;
        bool changed = false;

        if (incomingIsNewer)
        {
            if (target.Background != incoming.Background) { target.Background = incoming.Background; changed = true; }
            if (target.PageLayout != incoming.PageLayout) { target.PageLayout = incoming.PageLayout; changed = true; }
            if (incoming.Layers.Count > 0 && !LayersEqual(target.Layers, incoming.Layers))
            {
                target.Layers = incoming.Layers.Select(l => l.Clone()).ToList();
                changed = true;
            }
            if (Math.Abs(target.BackgroundSpacing - incoming.BackgroundSpacing) > 1e-4) { target.BackgroundSpacing = incoming.BackgroundSpacing; changed = true; }
            if (target.BackgroundLineColorArgb != incoming.BackgroundLineColorArgb) { target.BackgroundLineColorArgb = incoming.BackgroundLineColorArgb; changed = true; }
            if (target.PagePaperColorArgb != incoming.PagePaperColorArgb) { target.PagePaperColorArgb = incoming.PagePaperColorArgb; changed = true; }
        }

        changed |= MergeFullList(target.Strokes, incoming.Strokes, s => s.Id, incomingIsNewer);
        changed |= MergeFullList(target.TextNotes, incoming.TextNotes, n => n.Id, incomingIsNewer);
        changed |= MergeFullList(target.Images, incoming.Images, i => i.Id, incomingIsNewer);
        changed |= MergeFullList(target.Equations, incoming.Equations, e => e.Id, incomingIsNewer);
        changed |= MergeFullList(target.Links, incoming.Links, l => l.Id, incomingIsNewer);
        changed |= MergeFullList(target.TodoLists, incoming.TodoLists, t => t.Id, incomingIsNewer);
        changed |= MergeFullList(target.Stopwatches, incoming.Stopwatches, w => w.Id, incomingIsNewer);
        changed |= MergeFullList(target.StopwatchResults, incoming.StopwatchResults, r => r.Id, incomingIsNewer);
        changed |= MergeFullList(target.PdfPlacements, incoming.PdfPlacements, p => p.Id, incomingIsNewer);
        changed |= MergeFullList(target.MediaItems, incoming.MediaItems, m => m.Id, incomingIsNewer);

        return changed;
    }

    public static (bool HierarchyChanged, HashSet<string> ChangedPageIds) MergeNotebookStores(
        INotebookStore targetStore,
        INotebookStore sourceStore)
    {
        var targetNb = targetStore.LoadNotebook();
        var sourceNb = sourceStore.LoadNotebook();

        bool hierarchyChanged = false;
        var changedPageIds = new HashSet<string>(StringComparer.Ordinal);

        // Only read bytes for embedded PDFs/images that targetStore does NOT already have (avoids loading 200+ MB into RAM!)
        foreach (var (assetId, fileName) in sourceStore.ListEmbeddedAssetHeaders())
        {
            if (!targetStore.HasEmbeddedPdf(assetId))
            {
                var bytes = sourceStore.TryReadEmbeddedBytes(assetId);
                if (bytes is { Length: > 0 })
                {
                    targetStore.StoreEmbeddedAsset(assetId, fileName, bytes);
                }
            }
        }

        var targetSectionsById = targetNb.Sections.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var targetPagesById = targetNb.Sections
            .SelectMany(s => s.Pages)
            .ToDictionary(p => p.Id, StringComparer.Ordinal);

        foreach (var srcSec in sourceNb.Sections)
        {
            if (!targetSectionsById.ContainsKey(srcSec.Id))
            {
                var clonedSec = new Section
                {
                    Id = srcSec.Id,
                    NotebookId = targetNb.Id,
                    Name = srcSec.Name,
                    ColorHex = srcSec.ColorHex,
                    CreatedAtUtc = srcSec.CreatedAtUtc,
                    SortOrder = srcSec.SortOrder
                };
                targetStore.InsertExistingSection(clonedSec);
                targetSectionsById[clonedSec.Id] = clonedSec;
                hierarchyChanged = true;
            }

            foreach (var srcPage in srcSec.Pages)
            {
                if (!targetPagesById.TryGetValue(srcPage.Id, out var existingPage))
                {
                    var srcDoc = sourceStore.LoadPageDocument(srcPage.Id);
                    var clonedPage = new NotePage
                    {
                        Id = srcPage.Id,
                        SectionId = srcSec.Id,
                        Title = srcPage.Title,
                        CreatedAtUtc = srcPage.CreatedAtUtc,
                        UpdatedAtUtc = srcPage.UpdatedAtUtc,
                        SortOrder = srcPage.SortOrder,
                        IndentLevel = srcPage.IndentLevel
                    };
                    targetStore.InsertExistingPageWithDocument(clonedPage, srcDoc);
                    targetPagesById[clonedPage.Id] = clonedPage;
                    changedPageIds.Add(clonedPage.Id);
                    hierarchyChanged = true;
                }
                else
                {
                    // Skip decompressing & diffing completely identical pages!
                    if (srcPage.UpdatedAtUtc == existingPage.UpdatedAtUtc &&
                        string.Equals(existingPage.Title, srcPage.Title, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (srcPage.UpdatedAtUtc > existingPage.UpdatedAtUtc &&
                        !string.Equals(existingPage.Title, srcPage.Title, StringComparison.Ordinal))
                    {
                        targetStore.RenamePage(existingPage.Id, srcPage.Title);
                        hierarchyChanged = true;
                    }

                    var srcDoc = sourceStore.LoadPageDocument(srcPage.Id);
                    var targetDoc = targetStore.LoadPageDocument(existingPage.Id);
                    if (MergeFullPageDocuments(targetDoc, srcDoc, existingPage.UpdatedAtUtc, srcPage.UpdatedAtUtc))
                    {
                        targetStore.SavePageDocument(targetDoc);
                        changedPageIds.Add(existingPage.Id);
                    }
                }
            }
        }

        return (hierarchyChanged, changedPageIds);
    }

    public static PageDocument CloneDocument(PageDocument doc)
    {
        string json = JsonSerializer.Serialize(doc, CompareJsonOptions);
        return JsonSerializer.Deserialize<PageDocument>(json, CompareJsonOptions) ?? new PageDocument { PageId = doc.PageId };
    }

    private static bool TodoHeaderEquals(CanvasTodoList a, CanvasTodoList b)
    {
        return string.Equals(a.Title, b.Title, StringComparison.Ordinal) &&
               Math.Abs(a.X - b.X) < 1e-3 &&
               Math.Abs(a.Y - b.Y) < 1e-3 &&
               Math.Abs(a.Width - b.Width) < 1e-3 &&
               Math.Abs(a.Height - b.Height) < 1e-3 &&
               a.IsPinned == b.IsPinned &&
               Math.Abs(a.ContentScale - b.ContentScale) < 1e-4;
    }

    private static bool ApplyTodoListDeltaLww(
        List<CanvasTodoList> target,
        List<CanvasTodoList> upserts,
        List<string> deletes,
        List<string> modifiedTodoItemKeys,
        List<string> deletedTodoItemKeys,
        long t,
        string incomingDeviceId,
        Dictionary<string, (long Ticks, string DeviceId, bool IsDeleted)> versions,
        Dictionary<string, (long Ticks, string DeviceId, bool IsDeleted)> updatedVersions)
    {
        bool changed = false;
        bool hasExplicitItemDiffs = modifiedTodoItemKeys.Count > 0 || deletedTodoItemKeys.Count > 0;
        var modItemSet = hasExplicitItemDiffs ? new HashSet<string>(modifiedTodoItemKeys, StringComparer.Ordinal) : null;
        var delItemSet = hasExplicitItemDiffs ? new HashSet<string>(deletedTodoItemKeys, StringComparer.Ordinal) : null;

        bool TryWinKey(string key, bool isDeleted)
        {
            if (versions.TryGetValue(key, out var cur) && !IsIncomingNewer(t, incomingDeviceId, cur))
            {
                return false;
            }
            var next = (t, incomingDeviceId, isDeleted);
            versions[key] = next;
            updatedVersions[key] = next;
            return true;
        }

        foreach (string delId in deletes)
        {
            if (TryWinKey($"todo:{delId}", true))
            {
                if (target.RemoveAll(x => x.Id == delId) > 0) changed = true;
            }
        }

        foreach (var incoming in upserts)
        {
            string todoKey = $"todo:{incoming.Id}";
            if (versions.TryGetValue(todoKey, out var curTodoVer) && curTodoVer.IsDeleted && !IsIncomingNewer(t, incomingDeviceId, curTodoVer))
            {
                continue;
            }

            var existing = target.FirstOrDefault(x => x.Id == incoming.Id);
            if (existing == null)
            {
                TryWinKey(todoKey, false);
                foreach (var item in incoming.Items)
                {
                    TryWinKey($"todoitem:{incoming.Id}:{item.Id}", false);
                }
                target.Add(incoming);
                changed = true;
                continue;
            }

            // Merge container header (title, position, size, scale) via LWW
            if (!TodoHeaderEquals(existing, incoming) && TryWinKey(todoKey, false))
            {
                existing.Title = incoming.Title;
                existing.X = incoming.X;
                existing.Y = incoming.Y;
                existing.Width = incoming.Width;
                existing.Height = incoming.Height;
                existing.IsPinned = incoming.IsPinned;
                existing.PinnedScreenX = incoming.PinnedScreenX;
                existing.PinnedScreenY = incoming.PinnedScreenY;
                existing.PinnedScale = incoming.PinnedScale;
                existing.ContentScale = incoming.ContentScale;
                changed = true;
            }

            // Item-level LWW merge: concurrent checkbox/task edits on the SAME To-Do List both survive!
            var existingItemsById = existing.Items.ToDictionary(i => i.Id, StringComparer.Ordinal);
            var incomingItemIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (var inItem in incoming.Items)
            {
                incomingItemIds.Add(inItem.Id);
                string itemKey = $"todoitem:{incoming.Id}:{inItem.Id}";
                if (!existingItemsById.TryGetValue(inItem.Id, out var curItem))
                {
                    if (TryWinKey(itemKey, false))
                    {
                        existing.Items.Add(new TodoListItem
                        {
                            Id = inItem.Id,
                            Text = inItem.Text,
                            IsChecked = inItem.IsChecked
                        });
                        changed = true;
                    }
                }
                else if (curItem.IsChecked != inItem.IsChecked || !string.Equals(curItem.Text, inItem.Text, StringComparison.Ordinal))
                {
                    // When explicit per-item diffs are present, only overwrite items that the remote device actually modified!
                    if (modItemSet != null && !modItemSet.Contains($"{incoming.Id}:{inItem.Id}"))
                    {
                        continue;
                    }
                    if (TryWinKey(itemKey, false))
                    {
                        curItem.Text = inItem.Text;
                        curItem.IsChecked = inItem.IsChecked;
                        changed = true;
                    }
                }
            }

            // Items explicitly deleted on the remote device (or older items missing in legacy deltas)
            for (int i = existing.Items.Count - 1; i >= 0; i--)
            {
                var curItem = existing.Items[i];
                if (incomingItemIds.Contains(curItem.Id)) continue;
                if (delItemSet != null && !delItemSet.Contains($"{incoming.Id}:{curItem.Id}")) continue;
                string itemKey = $"todoitem:{incoming.Id}:{curItem.Id}";
                if ((delItemSet != null && TryWinKey(itemKey, true)) ||
                    (delItemSet == null && versions.TryGetValue(itemKey, out var itemVer) && IsIncomingNewer(t, incomingDeviceId, itemVer)))
                {
                    if (delItemSet == null) TryWinKey(itemKey, true);
                    existing.Items.RemoveAt(i);
                    changed = true;
                }
            }
        }

        return changed;
    }

    private static void DiffList<T>(
        List<T>? previous,
        List<T> current,
        Func<T, string> getId,
        List<T> upsertsOut,
        List<string> deletesOut)
    {
        if (previous == null || previous.Count == 0)
        {
            upsertsOut.AddRange(current);
            return;
        }

        var prevById = new Dictionary<string, string>(previous.Count, StringComparer.Ordinal);
        foreach (var item in previous)
        {
            prevById[getId(item)] = JsonSerializer.Serialize(item, CompareJsonOptions);
        }

        var curIds = new HashSet<string>(current.Count, StringComparer.Ordinal);
        foreach (var item in current)
        {
            string id = getId(item);
            curIds.Add(id);
            string curJson = JsonSerializer.Serialize(item, CompareJsonOptions);
            if (!prevById.TryGetValue(id, out var prevJson) || !string.Equals(prevJson, curJson, StringComparison.Ordinal))
            {
                upsertsOut.Add(item);
            }
        }

        foreach (string prevId in prevById.Keys)
        {
            if (!curIds.Contains(prevId))
            {
                deletesOut.Add(prevId);
            }
        }
    }

    private static bool ApplyListDeltaLww<T>(
        List<T> target,
        string prefix,
        Func<T, string> getId,
        List<T> upserts,
        List<string> deletes,
        Func<string, bool, bool> tryWin)
    {
        bool changed = false;

        foreach (string delId in deletes)
        {
            if (tryWin($"{prefix}:{delId}", true))
            {
                if (target.RemoveAll(item => getId(item) == delId) > 0)
                {
                    changed = true;
                }
            }
        }

        if (upserts.Count > 0)
        {
            var idxById = new Dictionary<string, int>(target.Count, StringComparer.Ordinal);
            for (int i = 0; i < target.Count; i++)
            {
                idxById[getId(target[i])] = i;
            }

            foreach (var item in upserts)
            {
                string id = getId(item);
                if (!tryWin($"{prefix}:{id}", false))
                {
                    continue;
                }

                if (idxById.TryGetValue(id, out int idx))
                {
                    string oldJson = JsonSerializer.Serialize(target[idx], CompareJsonOptions);
                    string newJson = JsonSerializer.Serialize(item, CompareJsonOptions);
                    if (!string.Equals(oldJson, newJson, StringComparison.Ordinal))
                    {
                        target[idx] = item;
                        changed = true;
                    }
                }
                else
                {
                    idxById[id] = target.Count;
                    target.Add(item);
                    changed = true;
                }
            }
        }

        return changed;
    }

    private static bool MergeFullList<T>(
        List<T> target,
        List<T> incoming,
        Func<T, string> getId,
        bool incomingIsNewer)
    {
        bool changed = false;
        var idxById = new Dictionary<string, int>(target.Count, StringComparer.Ordinal);
        for (int i = 0; i < target.Count; i++)
        {
            idxById[getId(target[i])] = i;
        }

        foreach (var item in incoming)
        {
            string id = getId(item);
            if (!idxById.TryGetValue(id, out int idx))
            {
                idxById[id] = target.Count;
                target.Add(item);
                changed = true;
            }
            else if (incomingIsNewer)
            {
                string oldJson = JsonSerializer.Serialize(target[idx], CompareJsonOptions);
                string newJson = JsonSerializer.Serialize(item, CompareJsonOptions);
                if (!string.Equals(oldJson, newJson, StringComparison.Ordinal))
                {
                    target[idx] = item;
                    changed = true;
                }
            }
        }

        return changed;
    }
}
