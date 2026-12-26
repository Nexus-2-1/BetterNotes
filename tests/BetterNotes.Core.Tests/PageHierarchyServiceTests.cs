using BetterNotes.Core.Canvas;
using BetterNotes.Core.Models;
using BetterNotes.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BetterNotes.Core.Tests;

public class PageHierarchyServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _tempDbPath;
    private readonly string _notebooksDir;

    public PageHierarchyServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"betternotes-hier-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _tempDbPath = Path.Combine(_tempDir, "app.db");
        _notebooksDir = Path.Combine(_tempDir, "Notebooks");
    }

    [Fact]
    public void TopMostPage_CannotBeIndentedRight_WhileLowerPagesCanIndentAndOutdent()
    {
        var pages = new List<NotePage>
        {
            new() { Id = "p0", Title = "Praktikum", IndentLevel = 0 },
            new() { Id = "p1", Title = "P1", IndentLevel = 0 },
            new() { Id = "p2", Title = "P2", IndentLevel = 0 }
        };

        Assert.False(PageHierarchyService.TryIndentRight(pages, 0));
        Assert.Equal(0, pages[0].IndentLevel);

        Assert.True(PageHierarchyService.TryIndentRight(pages, 1));
        Assert.Equal(1, pages[1].IndentLevel);
        Assert.True(PageHierarchyService.HasChildren(pages, 0));

        Assert.True(PageHierarchyService.TryOutdentLeft(pages, 1));
        Assert.Equal(0, pages[1].IndentLevel);
        Assert.False(PageHierarchyService.HasChildren(pages, 0));
    }

    [Fact]
    public void TryMoveSubtree_MovesParentWithChildrenTogether_AndClampsIndentAtTop()
    {
        var pages = new List<NotePage>
        {
            new() { Id = "a", Title = "Intro", IndentLevel = 0 },
            new() { Id = "b", Title = "Übungen", IndentLevel = 0 },
            new() { Id = "b1", Title = "U1", IndentLevel = 1 },
            new() { Id = "b2", Title = "U2", IndentLevel = 1 }
        };

        // Drag "Übungen" above "Intro" (even with desiredIndentLevel=1, top-most must clamp to 0)
        Assert.True(PageHierarchyService.TryMoveSubtree(pages, "b", "a", insertBefore: true, desiredIndentLevel: 1));
        Assert.Equal(["b", "b1", "b2", "a"], pages.Select(p => p.Id).ToArray());
        Assert.Equal(0, pages[0].IndentLevel);
        Assert.Equal(1, pages[1].IndentLevel);
        Assert.Equal(1, pages[2].IndentLevel);
    }

    [Fact]
    public void GetDisplayOrder_SortsAlphabeticalAndDates_KeepingSubpagesGroupedUnderParent()
    {
        var t0 = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
        var pages = new List<NotePage>
        {
            new() { Id = "u", Title = "Übungen", IndentLevel = 0, CreatedAtUtc = t0, UpdatedAtUtc = t0 },
            new() { Id = "u2", Title = "U2", IndentLevel = 1, CreatedAtUtc = t0.AddHours(1), UpdatedAtUtc = t0.AddHours(5) },
            new() { Id = "u1", Title = "U1", IndentLevel = 1, CreatedAtUtc = t0.AddHours(2), UpdatedAtUtc = t0.AddHours(1) },
            new() { Id = "a", Title = "Analysis", IndentLevel = 0, CreatedAtUtc = t0.AddHours(3), UpdatedAtUtc = t0.AddHours(2) }
        };

        var alpha = PageHierarchyService.GetDisplayOrder(pages, PageSortMode.Alphabetical);
        Assert.Equal(["a", "u", "u1", "u2"], alpha.Select(p => p.Id).ToArray());

        var byCreated = PageHierarchyService.GetDisplayOrder(pages, PageSortMode.DateCreated);
        Assert.Equal(["a", "u", "u1", "u2"], byCreated.Select(p => p.Id).ToArray());

        var byModified = PageHierarchyService.GetDisplayOrder(pages, PageSortMode.DateModified);
        Assert.Equal(["a", "u", "u2", "u1"], byModified.Select(p => p.Id).ToArray());

        var manual = PageHierarchyService.GetDisplayOrder(pages, PageSortMode.None);
        Assert.Equal(["u", "u2", "u1", "a"], manual.Select(p => p.Id).ToArray());
    }

    [Fact]
    public void MovePagesToSection_PersistsSubtreeInTargetSection()
    {
        var repo = new NotebookRepository(_tempDbPath, _notebooksDir);
        var nb = repo.EnsureDefaultNotebookExists();
        var sec1 = nb.Sections[0];
        var sec2 = repo.CreateSection(nb.Id, "Other Folder");
        repo.CreatePage(sec2.Id, "Existing");

        var parent = repo.CreatePage(sec1.Id, "Praktikum");
        var child = repo.CreatePage(sec1.Id, "P1");
        child.IndentLevel = 1;
        repo.SaveSectionPageOrder([sec1.Pages[0], parent, child]);

        repo.MovePagesToSection([parent, child], sec2.Id);

        var hierarchy = repo.LoadHierarchy();
        var reloadedSec2 = hierarchy[0].Sections.Single(s => s.Id == sec2.Id);
        Assert.Equal(3, reloadedSec2.Pages.Count);
        Assert.Equal("Praktikum", reloadedSec2.Pages[1].Title);
        Assert.Equal(0, reloadedSec2.Pages[1].IndentLevel);
        Assert.Equal("P1", reloadedSec2.Pages[2].Title);
        Assert.Equal(1, reloadedSec2.Pages[2].IndentLevel);
    }

    [Fact]
    public void ComputeVerticalDropIndent_RespectsTargetHierarchyWithoutHorizontalJitter()
    {
        var pages = new List<NotePage>
        {
            new() { Id = "p0", Title = "Intro", IndentLevel = 0 },
            new() { Id = "p1", Title = "Übungen", IndentLevel = 0 },
            new() { Id = "p2", Title = "U1", IndentLevel = 1 },
            new() { Id = "p3", Title = "U2", IndentLevel = 1 }
        };

        Assert.Equal(0, PageHierarchyService.ComputeVerticalDropIndent(pages, 0, insertBefore: true));
        Assert.Equal(0, PageHierarchyService.ComputeVerticalDropIndent(pages, 1, insertBefore: true));
        // Dropping directly below a parent with children nests into it
        Assert.Equal(1, PageHierarchyService.ComputeVerticalDropIndent(pages, 1, insertBefore: false));
        // Dropping between U1 and U2 stays at level 1
        Assert.Equal(1, PageHierarchyService.ComputeVerticalDropIndent(pages, 3, insertBefore: true));
        Assert.Equal(1, PageHierarchyService.ComputeVerticalDropIndent(pages, 3, insertBefore: false));
    }

    [Fact]
    public void NormalizeHierarchy_SkippedLevelSiblingBlock_StaysFlatUnderParent()
    {
        // Reproduces OneNote hierarchy where Übungen (level 0) has level-2 subpages ELT1_1..ELT1_4 directly beneath it.
        var pages = new List<NotePage>
        {
            new() { Id = "p0", Title = "Übungen", IndentLevel = 0 },
            new() { Id = "p1", Title = "ELT1_1", IndentLevel = 2 },
            new() { Id = "p2", Title = "ELT1_2", IndentLevel = 2 },
            new() { Id = "p3", Title = "ELT1_3", IndentLevel = 2 },
            new() { Id = "p4", Title = "ELT1_4", IndentLevel = 2 }
        };

        PageHierarchyService.NormalizeHierarchy(pages);

        Assert.Equal(new[] { 0, 1, 1, 1, 1 }, pages.Select(p => p.IndentLevel).ToArray());
        Assert.True(PageHierarchyService.HasChildren(pages, 0));
        Assert.False(PageHierarchyService.HasChildren(pages, 1));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }
}
