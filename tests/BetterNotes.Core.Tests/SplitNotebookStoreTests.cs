using BetterNotes.Core.Models;
using BetterNotes.Core.Storage;
using BetterNotes.Core.Sync;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BetterNotes.Core.Tests;

public sealed class SplitNotebookStoreTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"bn_split_test_{Guid.NewGuid():N}");

    public SplitNotebookStoreTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void SplitNotebook_LazyHydration_OnlyLoadsPrioritySection_AndFlushesOnlyDirtySection()
    {
        string sharedDir = Path.Combine(_tempDir, "OneDriveShared");
        string pc1AppData = Path.Combine(_tempDir, "PC1");
        string pc2AppData = Path.Combine(_tempDir, "PC2");
        Directory.CreateDirectory(sharedDir);

        var repo1 = new NotebookRepository(
            Path.Combine(pc1AppData, "pc1.db"),
            sharedDir,
            enableMultiUserSync: true,
            syncDeviceId: "PC1_SPLIT",
            forceSyncAllPaths: true);
        repo1.SyncEngine!.JournalWriteDebounce = TimeSpan.Zero;
        repo1.SyncEngine!.ElectionWaitWindow = TimeSpan.Zero;

        var nb = repo1.CreateNotebookInFolder("Physics", sharedDir, "#3B82F6", useSplitSections: true);
        Assert.True(repo1.IsNotebookSplitFormat(nb.Id));
        Assert.True(SplitNotebookStore.IsSplitManifestFile(nb.FilePath));

        var sec1 = repo1.CreateSection(nb.Id, "Mechanics", "#2E7D32");
        var p1 = repo1.CreatePage(sec1.Id, "Kinematics");
        var d1 = repo1.LoadPageDocument(p1.Id);
        d1.TextNotes.Add(new TextNote { Text = "F = m * a" });
        repo1.SavePageDocument(d1);

        var sec2 = repo1.CreateSection(nb.Id, "Optics", "#6B3FA0");
        var p2 = repo1.CreatePage(sec2.Id, "Snell Law");
        var d2 = repo1.LoadPageDocument(p2.Id);
        d2.TextNotes.Add(new TextNote { Text = "n1 sin(theta1) = n2 sin(theta2)" });
        repo1.SavePageDocument(d2);

        repo1.FlushAllNotebooksToCanonicalFiles();

        string nbDir = Path.GetDirectoryName(nb.FilePath)!;
        string mechFile = Path.Combine(nbDir, "Mechanics.bnsec");
        string opticsFile = Path.Combine(nbDir, "Optics.bnsec");
        Assert.True(File.Exists(nb.FilePath));
        Assert.True(File.Exists(mechFile));
        Assert.True(File.Exists(opticsFile));

        // Solo-Master Fast Path: zero .log files created in .Physics.sync!
        string sidecarDir = NotebookSyncEngine.GetSidecarDirectoryPath(nb.FilePath);
        if (Directory.Exists(sidecarDir))
        {
            Assert.Empty(Directory.GetFiles(sidecarDir, "*.log"));
        }

        // Record Optics.bnsec timestamp, then edit ONLY Mechanics and flush -> Optics.bnsec must NOT be touched!
        DateTime opticsMtimeBefore = File.GetLastWriteTimeUtc(opticsFile);
        Thread.Sleep(40);
        d1.TextNotes.Add(new TextNote { Text = "v = v0 + a*t" });
        repo1.SavePageDocument(d1);
        repo1.FlushAllNotebooksToCanonicalFiles();

        Assert.Equal(opticsMtimeBefore, File.GetLastWriteTimeUtc(opticsFile));

        // PC2 mounts the split notebook prioritizing ONLY Optics -> Mechanics.bnsec must NOT be hydrated yet!
        var repo2 = new NotebookRepository(
            Path.Combine(pc2AppData, "pc2.db"),
            sharedDir,
            enableMultiUserSync: true,
            syncDeviceId: "PC2_SPLIT",
            forceSyncAllPaths: true);
        repo2.SyncEngine!.JournalWriteDebounce = TimeSpan.Zero;
        repo2.SyncEngine!.ElectionWaitWindow = TimeSpan.Zero;

        var mountedStore = repo2.SyncEngine.MountNotebook(nb.FilePath, out var loadedOnPc2, prioritySectionId: sec2.Id);
        var splitStore2 = Assert.IsType<SplitNotebookStore>(mountedStore);

        // Full sidebar hierarchy (both sections + titles) is immediately loaded from the ~2 KB manifest
        Assert.Equal(2, loadedOnPc2.Sections.Count);
        Assert.True(splitStore2.IsSectionHydratedLocally(sec2.Id));
        Assert.False(splitStore2.IsSectionHydratedLocally(sec1.Id));

        // Reading p2 succeeds immediately; reading p1 lazily hydrates Mechanics on demand
        Assert.Contains(splitStore2.LoadPageDocument(p2.Id).TextNotes, n => n.Text.Contains("Snell") || n.Text.Contains("sin"));
        Assert.False(splitStore2.IsSectionHydratedLocally(sec1.Id));
        Assert.Equal(2, splitStore2.LoadPageDocument(p1.Id).TextNotes.Count);
        Assert.True(splitStore2.IsSectionHydratedLocally(sec1.Id));

        repo1.ShutdownSync();
        repo2.ShutdownSync();
    }

    [Fact]
    public void SplitNotebook_TwoDevicesSimultaneousEdit_ConvergesLosslessly()
    {
        string sharedDir = Path.Combine(_tempDir, "OneDriveSync2Dev");
        string pc1Dir = Path.Combine(_tempDir, "Dev1");
        string pc2Dir = Path.Combine(_tempDir, "Dev2");
        Directory.CreateDirectory(sharedDir);

        var repo1 = new NotebookRepository(
            Path.Combine(pc1Dir, "app.db"),
            sharedDir,
            enableMultiUserSync: true,
            syncDeviceId: "DEV_A",
            forceSyncAllPaths: true);
        repo1.SyncEngine!.JournalWriteDebounce = TimeSpan.Zero;
        repo1.SyncEngine!.ElectionWaitWindow = TimeSpan.Zero;

        var nb1 = repo1.CreateNotebookInFolder("Math", sharedDir, "#2E7D32", useSplitSections: true);
        var sec = repo1.CreateSection(nb1.Id, "Calculus", "#0EA5E9");
        var page = repo1.CreatePage(sec.Id, "Integrals");
        repo1.SavePageDocument(new PageDocument { PageId = page.Id });
        repo1.FlushAllNotebooksToCanonicalFiles();

        var repo2 = new NotebookRepository(
            Path.Combine(pc2Dir, "app.db"),
            sharedDir,
            enableMultiUserSync: true,
            syncDeviceId: "DEV_B",
            forceSyncAllPaths: true);
        repo2.SyncEngine!.JournalWriteDebounce = TimeSpan.Zero;
        repo2.SyncEngine!.ElectionWaitWindow = TimeSpan.Zero;

        var nb2 = repo2.OpenExistingNotebookFile(nb1.FilePath);
        Assert.Equal(nb1.Id, nb2.Id);
        Assert.True(repo2.IsNotebookSplitFormat(nb2.Id));

        // Both devices edit the SAME page simultaneously
        var doc1 = repo1.LoadPageDocument(page.Id);
        doc1.Strokes.Add(new InkStroke { Id = "s-pc1", Points = [new(10, 10), new(50, 50)] });
        repo1.SavePageDocument(doc1);

        var doc2 = repo2.LoadPageDocument(page.Id);
        byte[] fakePng = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4];
        string? imgId = repo2.EmbedImageBytesForPage(page.Id, fakePng, "graph.png");
        Assert.False(string.IsNullOrWhiteSpace(imgId));
        doc2.Images.Add(new ImagePlacement { Id = "img-pc2", EmbeddedAssetId = imgId, FileName = "graph.png", Width = 100, Height = 80 });
        repo2.SavePageDocument(doc2);

        repo1.PollSyncUpdates(allowIdleCanonicalFlush: false);
        repo2.PollSyncUpdates(allowIdleCanonicalFlush: false);

        var merged1 = repo1.LoadPageDocument(page.Id);
        var merged2 = repo2.LoadPageDocument(page.Id);
        Assert.Contains(merged1.Strokes, s => s.Id == "s-pc1");
        Assert.Contains(merged1.Images, i => i.Id == "img-pc2");
        Assert.Equal(fakePng, repo1.ReadEmbeddedAssetBytes(imgId!, page.Id));

        Assert.Contains(merged2.Strokes, s => s.Id == "s-pc1");
        Assert.Contains(merged2.Images, i => i.Id == "img-pc2");

        repo1.ShutdownSync();
        repo2.ShutdownSync();
    }

    [Fact]
    public void ConvertSingleFileToSplit_AndExportBackToSingleFileNotes_PreservesAllContentAndAssets()
    {
        string workDir = Path.Combine(_tempDir, "ConvertTest");
        Directory.CreateDirectory(workDir);
        var repo = new NotebookRepository(Path.Combine(workDir, "app.db"), workDir);

        // Create legacy single-file notebook with embedded PDF + 2 sections
        var legacyNb = repo.CreateNotebookInFolder("Chemistry", workDir, "#9E1B24", useSplitSections: false);
        Assert.False(repo.IsNotebookSplitFormat(legacyNb.Id));

        var secA = repo.CreateSection(legacyNb.Id, "Organic", "#2E7D32");
        var secB = repo.CreateSection(legacyNb.Id, "Inorganic", "#394978");
        var pageA = repo.CreatePage(secA.Id, "Alkanes");
        var pageB = repo.CreatePage(secB.Id, "Metals");

        string fakePdf = Path.Combine(_tempDir, "chem.pdf");
        byte[] pdfBytes = "%PDF-1.4\nchemistry handout"u8.ToArray();
        File.WriteAllBytes(fakePdf, pdfBytes);
        string? assetId = repo.EmbedPdfForPage(pageA.Id, fakePdf);

        var docA = repo.LoadPageDocument(pageA.Id);
        docA.TextNotes.Add(new TextNote { Text = "CH4 Methane" });
        docA.PdfPlacements.Add(PdfPlacement.CreateFromPageSizes(fakePdf, "chem.pdf", [(595, 842)], embeddedAssetId: assetId));
        repo.SavePageDocument(docA);

        var docB = repo.LoadPageDocument(pageB.Id);
        docB.Strokes.Add(new InkStroke { Points = [new(5, 5), new(40, 40)] });
        repo.SavePageDocument(docB);

        string oldLegacyPath = legacyNb.FilePath;

        // 1. Convert single-file notebook -> split-section folder preserving all IDs!
        var splitNb = repo.ConvertNotebookToSplitSections(legacyNb.Id);
        Assert.Equal(legacyNb.Id, splitNb.Id);
        Assert.True(repo.IsNotebookSplitFormat(splitNb.Id));
        Assert.True(SplitNotebookStore.IsSplitManifestFile(splitNb.FilePath));
        Assert.False(File.Exists(oldLegacyPath));

        var reloadedDocA = repo.LoadPageDocument(pageA.Id);
        Assert.Equal("CH4 Methane", reloadedDocA.TextNotes[0].Text);
        Assert.Equal(pdfBytes, repo.ReadEmbeddedAssetBytes(assetId!, pageA.Id));
        Assert.Single(repo.LoadPageDocument(pageB.Id).Strokes);

        // 2. Move pageA (with embedded PDF) across sections inside split notebook -> PDF moves cleanly!
        repo.MovePagesToSection([pageA], secB.Id);
        Assert.Equal(pdfBytes, repo.ReadEmbeddedAssetBytes(assetId!, pageA.Id));

        // 3. Export entire split notebook as a clean SINGLE portable .notes file!
        string exportedSinglePath = Path.Combine(_tempDir, "ExportedSingle", "Chemistry_Export.notes");
        var reloadedHier = repo.LoadHierarchy()[0];
        repo.ExportToNotesFile(new ExportRequest
        {
            Title = "Chemistry Export",
            Scope = ExportScope.Notebook,
            Format = ExportFormat.Notes,
            Sections = reloadedHier.Sections.Select(s => new ExportSectionSpec { Section = s, Pages = s.Pages }).ToList()
        }, exportedSinglePath);

        Assert.True(File.Exists(exportedSinglePath));
        Assert.False(SplitNotebookStore.IsSplitManifestFile(exportedSinglePath)); // Single portable SQLite .notes!

        var expInfo = repo.InspectNotesFile(exportedSinglePath);
        Assert.Equal("Chemistry Export", expInfo.PreviewNotebook.Name);
        Assert.Equal(2, expInfo.PreviewNotebook.Sections.Sum(s => s.Pages.Count));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SaveNotebookSectionOrder_PersistsAcrossReload(bool useSplitSections)
    {
        string workDir = Path.Combine(_tempDir, $"Reorder_{useSplitSections}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        var repo = new NotebookRepository(Path.Combine(workDir, "app.db"), workDir);

        var nb = repo.CreateNotebookInFolder("OrderTest", workDir, "#3B82F6", useSplitSections);
        var s1 = repo.CreateSection(nb.Id, "First", "#2E7D32");
        var s2 = repo.CreateSection(nb.Id, "Second", "#6B3FA0");
        var s3 = repo.CreateSection(nb.Id, "Third", "#9E1B24");

        // Reorder to [Third, First, Second]
        repo.SaveNotebookSectionOrder(nb.Id, [s3, s1, s2]);

        var reloaded = repo.LoadHierarchy().Single(n => n.Id == nb.Id);
        Assert.Equal(new[] { "Third", "First", "Second" }, reloaded.Sections.Select(s => s.Name).ToArray());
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
