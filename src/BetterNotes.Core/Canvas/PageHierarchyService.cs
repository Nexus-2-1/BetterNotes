using BetterNotes.Core.Models;

namespace BetterNotes.Core.Canvas;

/// <summary>
/// Pure, testable page-list hierarchy engine supporting OneNote-style parent/subpage trees,
/// left/right indent dragging, up/down block reordering, hierarchy normalization, and sorting.
/// </summary>
public static class PageHierarchyService
{
    public const int MaxIndentLevel = 2;

    /// <summary>
    /// Ensures valid OneNote hierarchy invariants while preserving sibling groups:
    /// - Index 0 always has IndentLevel == 0.
    /// - Every page i > 0 has IndentLevel clamped to [0, min(MaxIndentLevel, parentNormalized + 1)]
    ///   using an ancestor outline stack so skipping a level (e.g. OneNote [0, 2, 2, 2]) normalizes
    ///   cleanly to [0, 1, 1, 1] instead of falsely nesting later siblings under the first item.
    /// - SortOrder matches sequential list index.
    /// </summary>
    public static void NormalizeHierarchy(IList<NotePage> pages)
    {
        var stack = new List<(int Raw, int Normalized)>(4);
        for (int i = 0; i < pages.Count; i++)
        {
            int raw = Math.Max(0, pages[i].IndentLevel);
            int norm;
            if (i == 0 || raw == 0)
            {
                stack.Clear();
                norm = 0;
                stack.Add((raw, 0));
            }
            else
            {
                while (stack.Count > 0 && stack[^1].Raw >= raw)
                {
                    stack.RemoveAt(stack.Count - 1);
                }

                norm = stack.Count == 0
                    ? 0
                    : Math.Min(MaxIndentLevel, stack[^1].Normalized + 1);
                stack.Add((raw, norm));
            }

            pages[i].IndentLevel = norm;
            pages[i].SortOrder = i;
        }
    }

    /// <summary>
    /// Returns true if the page at index has one or more descendant subpages immediately following it.
    /// </summary>
    public static bool HasChildren(IReadOnlyList<NotePage> pages, int index)
    {
        if (index < 0 || index + 1 >= pages.Count) return false;
        return pages[index + 1].IndentLevel > pages[index].IndentLevel;
    }

    /// <summary>
    /// Returns the contiguous [startIndex, count] block consisting of the page at startIndex
    /// and all of its descendant subpages.
    /// </summary>
    public static (int StartIndex, int Count) GetSubtreeRange(IReadOnlyList<NotePage> pages, int startIndex)
    {
        if (startIndex < 0 || startIndex >= pages.Count) return (-1, 0);
        int baseIndent = pages[startIndex].IndentLevel;
        int end = startIndex + 1;
        while (end < pages.Count && pages[end].IndentLevel > baseIndent)
        {
            end++;
        }
        return (startIndex, end - startIndex);
    }

    /// <summary>
    /// Computes the maximum allowed indent level if a page were placed immediately after the given index
    /// (passing -1 means placing at the very top of the list, where max indent is always 0).
    /// </summary>
    public static int GetMaxAllowedIndentAfter(IReadOnlyList<NotePage> pages, int precedingIndex)
    {
        if (precedingIndex < 0 || precedingIndex >= pages.Count) return 0;
        return Math.Min(MaxIndentLevel, pages[precedingIndex].IndentLevel + 1);
    }

    /// <summary>
    /// Computes the natural indent level for a pure vertical up/down drop without horizontal X jitter:
    /// dropping above a page matches that page's level; dropping below a parent with children nests into it;
    /// otherwise matches the target row's level.
    /// </summary>
    public static int ComputeVerticalDropIndent(IReadOnlyList<NotePage> pages, int targetIndex, bool insertBefore)
    {
        if (targetIndex < 0 || targetIndex >= pages.Count) return 0;

        if (insertBefore)
        {
            return targetIndex == 0 ? 0 : pages[targetIndex].IndentLevel;
        }

        if (targetIndex + 1 < pages.Count && pages[targetIndex + 1].IndentLevel > pages[targetIndex].IndentLevel)
        {
            return pages[targetIndex + 1].IndentLevel;
        }

        return pages[targetIndex].IndentLevel;
    }

    /// <summary>
    /// Indents the page (and its descendants) one level to the right, making the page above it the parent.
    /// Top-most page (index 0) cannot be indented.
    /// Returns true if any indent changed.
    /// </summary>
    public static bool TryIndentRight(IList<NotePage> pages, int index)
    {
        if (index <= 0 || index >= pages.Count) return false;
        int maxAllowed = Math.Min(MaxIndentLevel, pages[index - 1].IndentLevel + 1);
        if (pages[index].IndentLevel >= maxAllowed) return false;

        var (start, count) = GetSubtreeRange((IReadOnlyList<NotePage>)pages, index);
        for (int i = start; i < start + count; i++)
        {
            pages[i].IndentLevel = Math.Min(MaxIndentLevel, pages[i].IndentLevel + 1);
        }

        NormalizeHierarchy(pages);
        return true;
    }

    /// <summary>
    /// Promotes the page (and its descendants) one level to the left.
    /// Returns true if any indent changed.
    /// </summary>
    public static bool TryOutdentLeft(IList<NotePage> pages, int index)
    {
        if (index < 0 || index >= pages.Count) return false;
        if (pages[index].IndentLevel <= 0) return false;

        var (start, count) = GetSubtreeRange((IReadOnlyList<NotePage>)pages, index);
        for (int i = start; i < start + count; i++)
        {
            pages[i].IndentLevel = Math.Max(0, pages[i].IndentLevel - 1);
        }

        NormalizeHierarchy(pages);
        return true;
    }

    /// <summary>
    /// Moves a page (along with any descendant subpages) to a new target position and desired indent level.
    /// targetIndex is an index in the original list before removal; insertBefore determines whether to place
    /// above or below targetIndex.
    /// </summary>
    public static bool TryMoveSubtree(
        List<NotePage> pages,
        string draggedPageId,
        string targetPageId,
        bool insertBefore,
        int desiredIndentLevel)
    {
        int dragIdx = pages.FindIndex(p => p.Id == draggedPageId);
        int targetIdx = pages.FindIndex(p => p.Id == targetPageId);
        if (dragIdx < 0 || targetIdx < 0) return false;

        var (subStart, subCount) = GetSubtreeRange(pages, dragIdx);

        // Dropping onto self: only apply indent adjustment if requested
        if (targetIdx >= subStart && targetIdx < subStart + subCount)
        {
            int curIndent = pages[subStart].IndentLevel;
            if (desiredIndentLevel > curIndent) return TryIndentRight(pages, subStart);
            if (desiredIndentLevel < curIndent) return TryOutdentLeft(pages, subStart);
            return false;
        }

        var block = pages.GetRange(subStart, subCount);
        int oldBaseIndent = block[0].IndentLevel;

        // If dropping AFTER a collapsed/expanded parent without dropping into its children:
        // keep exact drop position relative to targetPageId
        pages.RemoveRange(subStart, subCount);

        int newTargetIdx = pages.FindIndex(p => p.Id == targetPageId);
        if (newTargetIdx < 0) return false;

        int insertAt = insertBefore ? newTargetIdx : newTargetIdx + 1;
        insertAt = Math.Clamp(insertAt, 0, pages.Count);

        int maxIndent = GetMaxAllowedIndentAfter(pages, insertAt - 1);
        int clampedBaseIndent = Math.Clamp(desiredIndentLevel, 0, maxIndent);
        int deltaIndent = clampedBaseIndent - oldBaseIndent;

        foreach (var item in block)
        {
            item.IndentLevel = Math.Clamp(item.IndentLevel + deltaIndent, 0, MaxIndentLevel);
        }

        pages.InsertRange(insertAt, block);
        NormalizeHierarchy(pages);
        return true;
    }

    /// <summary>
    /// Returns pages in display order for the given PageSortMode.
    /// In sorted modes (Alphabetical / DateCreated / DateModified), top-level trees are sorted
    /// and child subpages are recursively sorted underneath their parent so folders stay intact.
    /// </summary>
    public static List<NotePage> GetDisplayOrder(IReadOnlyList<NotePage> pages, PageSortMode sortMode)
    {
        if (sortMode == PageSortMode.None || pages.Count <= 1)
        {
            return [.. pages];
        }

        // Build temporary tree nodes from IndentLevel
        var roots = new List<PageTreeNode>();
        var stack = new Stack<PageTreeNode>();

        foreach (var page in pages)
        {
            var node = new PageTreeNode(page);
            while (stack.Count > 0 && stack.Peek().Page.IndentLevel >= page.IndentLevel)
            {
                stack.Pop();
            }

            if (stack.Count == 0)
            {
                roots.Add(node);
            }
            else
            {
                stack.Peek().Children.Add(node);
            }
            stack.Push(node);
        }

        Comparison<PageTreeNode> cmp = sortMode switch
        {
            PageSortMode.Alphabetical => (a, b) => string.Compare(a.Page.Title, b.Page.Title, StringComparison.CurrentCultureIgnoreCase),
            PageSortMode.DateCreated => (a, b) => b.Page.CreatedAtUtc.CompareTo(a.Page.CreatedAtUtc),
            PageSortMode.DateModified => (a, b) => b.Page.UpdatedAtUtc.CompareTo(a.Page.UpdatedAtUtc),
            _ => (_, _) => 0
        };

        void SortRecursive(List<PageTreeNode> list)
        {
            list.Sort(cmp);
            foreach (var n in list)
            {
                if (n.Children.Count > 1) SortRecursive(n.Children);
            }
        }

        SortRecursive(roots);

        var flat = new List<NotePage>(pages.Count);
        void Flatten(List<PageTreeNode> list)
        {
            foreach (var n in list)
            {
                flat.Add(n.Page);
                Flatten(n.Children);
            }
        }
        Flatten(roots);
        return flat;
    }

    private sealed class PageTreeNode(NotePage page)
    {
        public NotePage Page { get; } = page;
        public List<PageTreeNode> Children { get; } = [];
    }
}
