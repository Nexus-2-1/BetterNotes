using BetterNotes.Core.Canvas;
using BetterNotes.Core.Import;
using BetterNotes.Core.Models;
using BetterNotes.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BetterNotes.Core.Tests;

public sealed class ImportAndStopwatchTests : IDisposable
{
    private readonly string _tempDir;

    public ImportAndStopwatchTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "BetterNotes_ImpSwTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public void OneNoteImportPagesIntoSplitSection_PreservesExistingPages()
    {
        var repo = new NotebookRepository(
            Path.Combine(_tempDir, "app.db"),
            defaultNotebooksFolder: _tempDir);

        var nb = repo.CreateNotebookInFolder("SplitNb", _tempDir, "#7719AA");
        var sec = repo.CreateSection(nb.Id, "Physics", "#2563EB");
        var existing1 = repo.CreatePage(sec.Id, "Existing Page 1");
        var existing2 = repo.CreatePage(sec.Id, "Existing Page 2");

        var bundle = new OneNoteImportBundle
        {
            Name = "ImportedBundle",
            Sections =
            [
                new OneNoteImportedSection
                {
                    Name = "ImportedSec",
                    Pages =
                    [
                        new OneNoteImportedPage { Title = "Imported A", IndentLevel = 0 },
                        new OneNoteImportedPage { Title = "Imported B", IndentLevel = 1 }
                    ]
                }
            ]
        };

        var (_, count) = OneNoteImportWriter.ImportPagesIntoSection(repo, bundle, sec.Id);
        Assert.Equal(2, count);

        var reloaded = repo.LoadHierarchy();
        var reloadedSec = reloaded.Single(n => n.Id == nb.Id).Sections.Single(s => s.Id == sec.Id);
        Assert.Equal(4, reloadedSec.Pages.Count);
        Assert.Equal("Existing Page 1", reloadedSec.Pages[0].Title);
        Assert.Equal("Existing Page 2", reloadedSec.Pages[1].Title);
        Assert.Equal("Imported A", reloadedSec.Pages[2].Title);
        Assert.Equal("Imported B", reloadedSec.Pages[3].Title);
        Assert.Equal(1, reloadedSec.Pages[3].IndentLevel);
        Assert.Contains(reloadedSec.Pages, p => p.Id == existing1.Id);
        Assert.Contains(reloadedSec.Pages, p => p.Id == existing2.Id);
    }

    [Fact]
    public void SplitNotebookStore_SaveSectionPageOrder_NeverDropsUnlistedPages()
    {
        string nbPath = Path.Combine(_tempDir, "partial_order.notes");
        var store = new SplitNotebookStore(nbPath);
        var nb = store.LoadNotebook();
        var sec = store.CreateSection(nb.Id, "Sec1", "#10B981");
        var p1 = store.CreatePage(sec.Id, "Keep Me 1");
        var p2 = store.CreatePage(sec.Id, "Keep Me 2");
        var p3 = store.CreatePage(sec.Id, "Imported 3");

        // Passing only a subset [p3] must NOT erase p1 and p2 from the section manifest
        store.SaveSectionPageOrder([p3]);

        var after = store.LoadNotebook().Sections.Single(s => s.Id == sec.Id);
        Assert.Equal(3, after.Pages.Count);
        Assert.Contains(after.Pages, p => p.Id == p1.Id);
        Assert.Contains(after.Pages, p => p.Id == p2.Id);
        Assert.Contains(after.Pages, p => p.Id == p3.Id);
    }

    [Theory]
    [InlineData("05:30", 330_000)]
    [InlineData("12:34.5", 754_500)]
    [InlineData("1:05:30", 3_930_000)]
    [InlineData("1:05:30.2", 3_930_200)]
    [InlineData("90", 90_000)]
    [InlineData("45.5s", 45_500)]
    [InlineData("15m", 900_000)]
    [InlineData("1h30m20s", 5_420_000)]
    [InlineData("00:00.0", 0)]
    public void StopwatchTimeParser_ParsesValidFormats(string input, long expectedMs)
    {
        Assert.True(StopwatchTimeParser.TryParse(input, out long actual));
        Assert.Equal(expectedMs, actual);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("-5:00")]
    [InlineData("1:2:3:4")]
    public void StopwatchTimeParser_RejectsInvalidFormats(string input)
    {
        Assert.False(StopwatchTimeParser.TryParse(input, out _));
    }
}
