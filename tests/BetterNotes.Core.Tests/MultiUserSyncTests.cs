using BetterNotes.Core.Models;
using BetterNotes.Core.Storage;
using BetterNotes.Core.Sync;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BetterNotes.Core.Tests;

public class MultiUserSyncTests
{
    [Fact]
    public void TwoDevices_SimultaneousEditsOnSamePage_MergeLosslesslyViaHiddenSyncFolder()
    {
        string root = Path.Combine(Path.GetTempPath(), $"bn_sync_2dev_{Guid.NewGuid():N}");
        string sharedOneDriveDir = Path.Combine(root, "OneDriveShared");
        string pc1AppData = Path.Combine(root, "PC1_AppData");
        string pc2AppData = Path.Combine(root, "PC2_AppData");
        Directory.CreateDirectory(sharedOneDriveDir);

        try
        {
            // PC1 creates notebook in shared OneDrive folder and flushes initial .notes file
            var repo1 = new NotebookRepository(
                Path.Combine(pc1AppData, "pc1.db"),
                sharedOneDriveDir,
                enableMultiUserSync: true,
                syncDeviceId: "PC1_AAA",
                forceSyncAllPaths: true);
            repo1.SyncEngine!.JournalWriteDebounce = TimeSpan.Zero;

            var nb1 = repo1.CreateNotebookInFolder("TeamNotes", sharedOneDriveDir, "#3B82F6");
            var sec1 = repo1.CreateSection(nb1.Id, "General", "#0EA5E9");
            var page1 = repo1.CreatePage(sec1.Id, "Shared Page");
            repo1.SavePageDocument(new PageDocument { PageId = page1.Id });
            repo1.FlushAllNotebooksToCanonicalFiles();

            // Verify hidden .sync folder exists right next to TeamNotes.notes
            string hiddenSyncDir = Path.Combine(sharedOneDriveDir, ".sync");
            Assert.True(Directory.Exists(hiddenSyncDir));
            Assert.True((File.GetAttributes(hiddenSyncDir) & FileAttributes.Hidden) != 0);

            // PC2 opens the exact same TeamNotes.notes from the shared OneDrive folder
            var repo2 = new NotebookRepository(
                Path.Combine(pc2AppData, "pc2.db"),
                sharedOneDriveDir,
                enableMultiUserSync: true,
                syncDeviceId: "PC2_BBB",
                forceSyncAllPaths: true);
            repo2.SyncEngine!.JournalWriteDebounce = TimeSpan.Zero;

            var nb2 = repo2.OpenExistingNotebookFile(nb1.FilePath);
            Assert.Equal(nb1.Id, nb2.Id);

            // Both PC1 and PC2 edit the SAME page simultaneously!
            var doc1 = repo1.LoadPageDocument(page1.Id);
            doc1.Strokes.Add(new InkStroke
            {
                Id = "stroke-from-pc1",
                Points = [new(10, 10, 0.5f), new(120, 40, 0.5f)]
            });
            doc1.TextNotes.Add(new TextNote { Id = "note-from-pc1", Text = "Written on PC1" });
            repo1.SavePageDocument(doc1);

            var doc2 = repo2.LoadPageDocument(page1.Id);
            byte[] fakePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02, 0x03, 0x04];
            string? imgAssetId = repo2.EmbedImageBytesForPage(page1.Id, fakePng, "diagram.png");
            Assert.False(string.IsNullOrWhiteSpace(imgAssetId));
            doc2.Strokes.Add(new InkStroke
            {
                Id = "stroke-from-pc2",
                Points = [new(200, 100, 0.5f), new(320, 140, 0.5f)]
            });
            doc2.Images.Add(new ImagePlacement
            {
                Id = "img-from-pc2",
                EmbeddedAssetId = imgAssetId,
                FileName = "diagram.png",
                X = 50,
                Y = 50,
                Width = 100,
                Height = 80
            });
            repo2.SavePageDocument(doc2);

            // Both PCs poll for remote deltas
            var res1 = repo1.PollSyncUpdates(allowIdleCanonicalFlush: false);
            var res2 = repo2.PollSyncUpdates(allowIdleCanonicalFlush: false);

            Assert.Contains(res1, r => r.AppliedRemoteOps > 0 && r.ChangedPageIds.Contains(page1.Id));
            Assert.Contains(res2, r => r.AppliedRemoteOps > 0 && r.ChangedPageIds.Contains(page1.Id));

            // Verify BOTH PCs have ALL objects from BOTH PCs + hydrated image bytes!
            var merged1 = repo1.LoadPageDocument(page1.Id);
            var merged2 = repo2.LoadPageDocument(page1.Id);

            Assert.Contains(merged1.Strokes, s => s.Id == "stroke-from-pc1");
            Assert.Contains(merged1.Strokes, s => s.Id == "stroke-from-pc2");
            Assert.Contains(merged1.TextNotes, n => n.Id == "note-from-pc1");
            Assert.Contains(merged1.Images, i => i.Id == "img-from-pc2" && i.EmbeddedAssetId == imgAssetId);
            Assert.Equal(fakePng, repo1.ReadEmbeddedAssetBytes(imgAssetId!, page1.Id));

            Assert.Contains(merged2.Strokes, s => s.Id == "stroke-from-pc1");
            Assert.Contains(merged2.Strokes, s => s.Id == "stroke-from-pc2");
            Assert.Contains(merged2.TextNotes, n => n.Id == "note-from-pc1");
            Assert.Contains(merged2.Images, i => i.Id == "img-from-pc2");

            // Flush on shutdown and verify moving ONLY TeamNotes.notes (without .sync/) preserves 100% of data!
            repo1.ShutdownSync();
            repo2.ShutdownSync();

            string standaloneDir = Path.Combine(root, "MovedWithoutSync");
            Directory.CreateDirectory(standaloneDir);
            string movedNotesPath = Path.Combine(standaloneDir, "TeamNotes.notes");
            File.Copy(nb1.FilePath, movedNotesPath);
            Assert.False(Directory.Exists(Path.Combine(standaloneDir, ".sync")));

            var standaloneStore = new NotebookFileStore(movedNotesPath);
            var standaloneDoc = standaloneStore.LoadPageDocument(page1.Id);
            Assert.Contains(standaloneDoc.Strokes, s => s.Id == "stroke-from-pc1");
            Assert.Contains(standaloneDoc.Strokes, s => s.Id == "stroke-from-pc2");
            Assert.Contains(standaloneDoc.TextNotes, n => n.Id == "note-from-pc1");
            Assert.Contains(standaloneDoc.Images, i => i.Id == "img-from-pc2");
            Assert.Equal(fakePng, standaloneStore.TryReadEmbeddedBytes(imgAssetId!));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void OneDriveConflictCopy_SameNotebookId_AutoMergesAndDeletesDuplicate_IgnoringUnrelatedNotebooks()
    {
        string root = Path.Combine(Path.GetTempPath(), $"bn_sync_conflict_{Guid.NewGuid():N}");
        string sharedDir = Path.Combine(root, "OneDriveShared");
        string pc1AppData = Path.Combine(root, "PC1_AppData");
        Directory.CreateDirectory(sharedDir);

        try
        {
            var repo = new NotebookRepository(
                Path.Combine(pc1AppData, "pc1.db"),
                sharedDir,
                enableMultiUserSync: true,
                syncDeviceId: "PC1_MAIN",
                forceSyncAllPaths: true);
            repo.SyncEngine!.JournalWriteDebounce = TimeSpan.Zero;

            var nb = repo.CreateNotebookInFolder("Physics", sharedDir, "#3B82F6");
            var sec = repo.CreateSection(nb.Id, "Mechanics", "#0EA5E9");
            var page = repo.CreatePage(sec.Id, "Kinematics");
            var baseDoc = new PageDocument
            {
                PageId = page.Id,
                Strokes = [new InkStroke { Id = "orig-stroke", Points = [new(1, 1), new(50, 50)] }]
            };
            repo.SavePageDocument(baseDoc);
            repo.FlushAllNotebooksToCanonicalFiles();

            // Simulate OneDrive creating a conflict copy "Physics-PC2.notes" with the EXACT SAME Notebook.Id
            string conflictPath = Path.Combine(sharedDir, "Physics-PC2.notes");
            File.Copy(nb.FilePath, conflictPath);
            var conflictStore = new NotebookFileStore(conflictPath);
            var conflictDoc = conflictStore.LoadPageDocument(page.Id);
            conflictDoc.Strokes.Add(new InkStroke { Id = "conflict-stroke-pc2", Points = [new(80, 80), new(160, 120)] });
            conflictStore.SavePageDocument(conflictDoc);
            var extraPage = conflictStore.CreatePage(sec.Id, "Quantum From PC2");
            conflictStore.SavePageDocument(new PageDocument
            {
                PageId = extraPage.Id,
                TextNotes = [new TextNote { Id = "q-note", Text = "Schrodinger" }]
            });

            // Also place an UNRELATED notebook named "Physics-Lab.notes" (different Notebook.Id) in the same folder!
            string unrelatedPath = Path.Combine(sharedDir, "Physics-Lab.notes");
            var unrelatedStore = new NotebookFileStore(unrelatedPath);
            unrelatedStore.SaveMetadata(new Notebook { Id = Guid.NewGuid().ToString("N"), Name = "Physics-Lab" });
            SqliteConnection.ClearAllPools();

            // Poll sync on PC1 -> must merge Physics-PC2.notes, delete it, and leave Physics-Lab.notes untouched!
            var results = repo.PollSyncUpdates(allowIdleCanonicalFlush: false);
            Assert.Contains(results, r => r.MergedConflictCopies == 1);
            Assert.False(File.Exists(conflictPath));
            Assert.True(File.Exists(unrelatedPath));

            var mergedDoc = repo.LoadPageDocument(page.Id);
            Assert.Contains(mergedDoc.Strokes, s => s.Id == "orig-stroke");
            Assert.Contains(mergedDoc.Strokes, s => s.Id == "conflict-stroke-pc2");

            var mergedNb = repo.LoadHierarchy().Single(n => n.Id == nb.Id);
            Assert.Contains(mergedNb.Sections.SelectMany(s => s.Pages), p => p.Title == "Quantum From PC2");
            var mergedExtraDoc = repo.LoadPageDocument(extraPage.Id);
            Assert.Contains(mergedExtraDoc.TextNotes, n => n.Text == "Schrodinger");

            repo.ShutdownSync();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("MyNotebook", "MyNotebook-PC2", true)]
    [InlineData("MyNotebook", "MyNotebook-DESKTOP-ABC123", true)]
    [InlineData("MyNotebook", "MyNotebook (1)", true)]
    [InlineData("MyNotebook", "MyNotebook - Copy", true)]
    [InlineData("MyNotebook", "MyNotebook", false)]
    [InlineData("MyNotebook", "OtherNotebook", false)]
    [InlineData("Math", "Mathematics", false)]
    public void IsLikelyOneDriveConflictName_MatchesExpectedPatterns(string canonical, string candidate, bool expected)
    {
        Assert.Equal(expected, NotebookSyncEngine.IsLikelyOneDriveConflictName(canonical, candidate));
    }

    [Fact]
    public void TwoDevices_SameObjectLwwAndTodoItemCheckboxMerge_ConvergeIdentically()
    {
        string root = Path.Combine(Path.GetTempPath(), $"bn_sync_lww_{Guid.NewGuid():N}");
        string sharedDir = Path.Combine(root, "OneDriveShared");
        Directory.CreateDirectory(sharedDir);

        try
        {
            var repo1 = new NotebookRepository(Path.Combine(root, "p1.db"), sharedDir, enableMultiUserSync: true, syncDeviceId: "PC1", forceSyncAllPaths: true);
            repo1.SyncEngine!.JournalWriteDebounce = TimeSpan.Zero;
            var nb = repo1.CreateNotebookInFolder("Shared", sharedDir);
            var sec = repo1.CreateSection(nb.Id, "Tasks");
            var page = repo1.CreatePage(sec.Id, "Board");

            var initialDoc = new PageDocument
            {
                PageId = page.Id,
                TextNotes = [new TextNote { Id = "shared-note", Text = "Initial" }],
                TodoLists =
                [
                    new CanvasTodoList
                    {
                        Id = "shared-todo",
                        Title = "Sprint",
                        Items =
                        [
                            new TodoListItem { Id = "item-1", Text = "Task A", IsChecked = false },
                            new TodoListItem { Id = "item-2", Text = "Task B", IsChecked = false }
                        ]
                    }
                ],
                Stopwatches =
                [
                    new CanvasStopwatch { Id = "shared-sw", ElapsedMs = 0, IsRunning = false }
                ]
            };
            repo1.SavePageDocument(initialDoc);
            repo1.FlushAllNotebooksToCanonicalFiles();

            var repo2 = new NotebookRepository(Path.Combine(root, "p2.db"), sharedDir, enableMultiUserSync: true, syncDeviceId: "PC2", forceSyncAllPaths: true);
            repo2.SyncEngine!.JournalWriteDebounce = TimeSpan.Zero;
            repo2.OpenExistingNotebookFile(nb.FilePath);

            // PC1 edits shared-note first (earlier timestamp), checks item-1, and starts stopwatch with a round
            var d1 = repo1.LoadPageDocument(page.Id);
            d1.TextNotes[0].Text = "Edited by PC1 (older)";
            d1.TodoLists[0].Items.Single(i => i.Id == "item-1").IsChecked = true;
            d1.Stopwatches[0].ElapsedMs = 45_000;
            d1.Stopwatches[0].Rounds.Add(new StopwatchRound { Id = "r1", Name = "Warmup", LapMs = 45_000, TotalMs = 45_000 });
            repo1.SavePageDocument(d1);

            Thread.Sleep(25); // ensure PC2 timestamp is strictly newer

            // PC2 edits the SAME shared-note (newer timestamp!), checks item-2, and adds item-3 on the SAME To-Do List!
            var d2 = repo2.LoadPageDocument(page.Id);
            d2.TextNotes[0].Text = "Edited by PC2 (newer)";
            d2.TodoLists[0].Items.Single(i => i.Id == "item-2").IsChecked = true;
            d2.TodoLists[0].Items.Add(new TodoListItem { Id = "item-3", Text = "Task C from PC2", IsChecked = false });
            repo2.SavePageDocument(d2);

            // Both poll each other -> MUST converge to the EXACT SAME state!
            repo1.PollSyncUpdates(allowIdleCanonicalFlush: false);
            repo2.PollSyncUpdates(allowIdleCanonicalFlush: false);

            var final1 = repo1.LoadPageDocument(page.Id);
            var final2 = repo2.LoadPageDocument(page.Id);

            // Same-object LWW convergence: BOTH PCs agree on PC2's newer text!
            Assert.Equal("Edited by PC2 (newer)", final1.TextNotes[0].Text);
            Assert.Equal("Edited by PC2 (newer)", final2.TextNotes[0].Text);

            // Item-level To-Do merge: BOTH PCs have item-1 checked, item-2 checked, AND item-3 present!
            Assert.True(final1.TodoLists[0].Items.Single(i => i.Id == "item-1").IsChecked);
            Assert.True(final1.TodoLists[0].Items.Single(i => i.Id == "item-2").IsChecked);
            Assert.Contains(final1.TodoLists[0].Items, i => i.Id == "item-3" && i.Text == "Task C from PC2");

            Assert.True(final2.TodoLists[0].Items.Single(i => i.Id == "item-1").IsChecked);
            Assert.True(final2.TodoLists[0].Items.Single(i => i.Id == "item-2").IsChecked);
            Assert.Contains(final2.TodoLists[0].Items, i => i.Id == "item-3" && i.Text == "Task C from PC2");

            // Stopwatch rounds synced cleanly to PC2!
            Assert.Equal(45_000, final2.Stopwatches[0].ElapsedMs);
            Assert.Contains(final2.Stopwatches[0].Rounds, r => r.Name == "Warmup");

            repo1.ShutdownSync();
            repo2.ShutdownSync();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void CloudOnlySync_And_OrphanedSyncCleanup_WorkAutomatically()
    {
        string root = Path.Combine(Path.GetTempPath(), $"bn_cloud_only_{Guid.NewGuid():N}");
        string localFolder = Path.Combine(root, "LocalOnlyNotebooks");
        string oneDriveFolder = Path.Combine(root, "OneDrive", "Notes");
        string movedFolder = Path.Combine(root, "MovedLocation");
        Directory.CreateDirectory(localFolder);
        Directory.CreateDirectory(oneDriveFolder);
        Directory.CreateDirectory(movedFolder);

        try
        {
            Assert.False(NotebookSyncEngine.IsCloudOrSharedPath(Path.Combine(localFolder, "Local.notes")));
            Assert.True(NotebookSyncEngine.IsCloudOrSharedPath(Path.Combine(oneDriveFolder, "Cloud.notes")));
            Assert.True(NotebookSyncEngine.IsCloudOrSharedPath(@"C:\Users\Test\Dropbox\Study.notes"));
            Assert.True(NotebookSyncEngine.IsCloudOrSharedPath(@"C:\Users\Test\Google Drive\Study.notes"));
            Assert.True(NotebookSyncEngine.IsCloudOrSharedPath(@"\\NAS\Shared\Study.notes"));

            var repo = new NotebookRepository(Path.Combine(root, "app.db"), localFolder, enableMultiUserSync: true, syncDeviceId: "PC1");

            // 1. Local notebook must NOT create a .sync folder
            var localNb = repo.CreateNotebookInFolder("LocalBook", localFolder);
            Assert.False(Directory.Exists(Path.Combine(localFolder, ".sync")));

            // 2. Cloud (OneDrive) notebook MUST create a hidden .sync folder
            var cloudNb = repo.CreateNotebookInFolder("CloudBook", oneDriveFolder);
            Assert.True(Directory.Exists(Path.Combine(oneDriveFolder, ".sync", cloudNb.Id)));
            repo.FlushAllNotebooksToCanonicalFiles();
            repo.ShutdownSync();

            // 3. Simulate moving CloudBook.notes out of OneDrive in Explorer -> opening at new path cleans up old orphaned .sync!
            string movedPath = Path.Combine(movedFolder, "CloudBook.notes");
            File.Move(cloudNb.FilePath, movedPath);

            var repoAfterMove = new NotebookRepository(Path.Combine(root, "app.db"), localFolder, enableMultiUserSync: true, syncDeviceId: "PC1");
            repoAfterMove.OpenExistingNotebookFile(movedPath);
            Assert.False(Directory.Exists(Path.Combine(oneDriveFolder, ".sync", cloudNb.Id)));
            Assert.False(Directory.Exists(Path.Combine(oneDriveFolder, ".sync")));
            repoAfterMove.ShutdownSync();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void OneNoteExportImport_PreservesSectionColorsInOneAndOnePkg()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"bn_sec_color_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string pkgPath = Path.Combine(tempDir, "ColoredNb.onepkg");

        try
        {
            var sections = new List<BetterNotes.Core.Export.OneNoteExportSectionInput>
            {
                new()
                {
                    Name = "BlueSec",
                    ColorHex = "#3B82F6",
                    Pages = [new BetterNotes.Core.Export.OneNoteExportPageInput { Title = "P1", Document = new PageDocument { PageId = "p1" } }]
                },
                new()
                {
                    Name = "GreenSec",
                    ColorHex = "#10B981",
                    Pages = [new BetterNotes.Core.Export.OneNoteExportPageInput { Title = "P2", Document = new PageDocument { PageId = "p2" } }]
                }
            };

            BetterNotes.Core.Export.OneNoteBinaryWriter.WriteOnePkgFile(pkgPath, sections);
            var imported = BetterNotes.Core.Import.OneNoteBinaryParser.ParseFile(pkgPath);

            Assert.Equal("#3B82F6", imported.Sections.Single(s => s.Name == "BlueSec").ColorHex);
            Assert.Equal("#10B981", imported.Sections.Single(s => s.Name == "GreenSec").ColorHex);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
