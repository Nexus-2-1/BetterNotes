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
            repo1.SyncEngine!.ElectionWaitWindow = TimeSpan.Zero;

            var nb1 = repo1.CreateNotebookInFolder("TeamNotes", sharedOneDriveDir, "#3B82F6");
            var sec1 = repo1.CreateSection(nb1.Id, "General", "#0EA5E9");
            var page1 = repo1.CreatePage(sec1.Id, "Shared Page");
            repo1.SavePageDocument(new PageDocument { PageId = page1.Id });
            repo1.FlushAllNotebooksToCanonicalFiles();

            // Verify hidden .TeamNotes.sync sidecar exists right next to TeamNotes.notes
            string hiddenSyncDir = NotebookSyncEngine.GetSidecarDirectoryPath(nb1.FilePath);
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
            repo2.SyncEngine!.ElectionWaitWindow = TimeSpan.Zero;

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
            repo.SyncEngine!.ElectionWaitWindow = TimeSpan.Zero;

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
            var repo1 = new NotebookRepository(Path.Combine(root, "PC1", "p1.db"), sharedDir, enableMultiUserSync: true, syncDeviceId: "PC1", forceSyncAllPaths: true);
            repo1.SyncEngine!.JournalWriteDebounce = TimeSpan.Zero;
            repo1.SyncEngine!.ElectionWaitWindow = TimeSpan.Zero;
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

            var repo2 = new NotebookRepository(Path.Combine(root, "PC2", "p2.db"), sharedDir, enableMultiUserSync: true, syncDeviceId: "PC2", forceSyncAllPaths: true);
            repo2.SyncEngine!.JournalWriteDebounce = TimeSpan.Zero;
            repo2.SyncEngine!.ElectionWaitWindow = TimeSpan.Zero;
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

            // 1. Local notebook must NOT create a hidden sidecar folder
            var localNb = repo.CreateNotebookInFolder("LocalBook", localFolder);
            Assert.False(Directory.Exists(NotebookSyncEngine.GetSidecarDirectoryPath(localNb.FilePath)));

            // 2. Cloud (OneDrive) notebook MUST create a hidden .CloudBook.sync sidecar folder while mounted
            var cloudNb = repo.CreateNotebookInFolder("CloudBook", oneDriveFolder);
            string cloudSidecar = NotebookSyncEngine.GetSidecarDirectoryPath(cloudNb.FilePath);
            Assert.True(Directory.Exists(cloudSidecar));
            Assert.True((File.GetAttributes(cloudSidecar) & FileAttributes.Hidden) != 0);
            repo.FlushAllNotebooksToCanonicalFiles();
            // Simulate a leftover file in sidecar before moving so we verify orphan cleanup deletes it
            File.WriteAllText(Path.Combine(cloudSidecar, "stale.tmp"), "x");
            repo.ShutdownSync();

            // 3. Simulate moving CloudBook.notes out of OneDrive in Explorer -> opening at new path cleans up old orphaned .CloudBook.sync!
            string movedPath = Path.Combine(movedFolder, "CloudBook.notes");
            File.Move(cloudNb.FilePath, movedPath);

            var repoAfterMove = new NotebookRepository(Path.Combine(root, "app.db"), localFolder, enableMultiUserSync: true, syncDeviceId: "PC1");
            repoAfterMove.OpenExistingNotebookFile(movedPath);
            Assert.False(Directory.Exists(cloudSidecar));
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

    [Fact]
    public void CanonicalSqlitePragmas_And_NewerSchemaReadOnlyProtection_AreStrictlyEnforced()
    {
        string root = Path.Combine(Path.GetTempPath(), $"bn_pragmas_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        string notesPath = Path.Combine(root, "PragmasTest.notes");

        try
        {
            var store = new NotebookFileStore(notesPath, useWalMode: false);
            store.SaveMetadata(new Notebook { Name = "PragmasTest" });
            SqliteConnection.ClearAllPools();

            // Verify mandatory pragmas directly on the canonical .notes SQLite file
            var cs = new SqliteConnectionStringBuilder { DataSource = notesPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
            using (var conn = new SqliteConnection(cs))
            {
                conn.Open();
                string jMode = Convert.ToString(new SqliteCommand("PRAGMA journal_mode;", conn).ExecuteScalar()) ?? "";
                long autoVac = Convert.ToInt64(new SqliteCommand("PRAGMA auto_vacuum;", conn).ExecuteScalar() ?? 0);
                long userVer = Convert.ToInt64(new SqliteCommand("PRAGMA user_version;", conn).ExecuteScalar() ?? 0);

                Assert.Equal("delete", jMode, ignoreCase: true);
                Assert.Equal(2L, autoVac); // 2 = INCREMENTAL
                Assert.Equal(NotebookFileStore.CurrentSchemaVersion, userVer);
            }

            // Never leave -wal or -shm files next to canonical .notes
            Assert.False(File.Exists(notesPath + "-wal"));
            Assert.False(File.Exists(notesPath + "-shm"));

            // Simulate a future app writing user_version = 99
            var rwCs = new SqliteConnectionStringBuilder { DataSource = notesPath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString();
            using (var conn = new SqliteConnection(rwCs))
            {
                conn.Open();
                new SqliteCommand("PRAGMA user_version = 99;", conn).ExecuteNonQuery();
            }

            var roStore = new NotebookFileStore(notesPath, useWalMode: false);
            Assert.True(roStore.IsReadOnlyNewerSchema);
            Assert.Equal(99, roStore.FileSchemaVersion);
            // Reading works cleanly
            Assert.Equal("PragmasTest", roStore.LoadNotebook().Name);
            // Mutating throws InvalidOperationException to protect newer-schema data
            Assert.Throws<InvalidOperationException>(() => roStore.CreateSection(roStore.LoadNotebook().Id, "Blocked"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void MasterElection_LowestDeviceIdWins_And_StaleLockIsReclaimed()
    {
        string root = Path.Combine(Path.GetTempPath(), $"bn_election_{Guid.NewGuid():N}");
        string sharedDir = Path.Combine(root, "OneDrive - Shared");
        Directory.CreateDirectory(sharedDir);

        try
        {
            // Seed an initial canonical .notes file
            string notesPath = Path.Combine(sharedDir, "ElectionBook.notes");
            var initStore = new NotebookFileStore(notesPath);
            var nb = new Notebook { Name = "ElectionBook", FilePath = notesPath };
            initStore.SaveMetadata(nb);
            SqliteConnection.ClearAllPools();

            var engineB = new NotebookSyncEngine("DEV_B", Path.Combine(root, "cacheB"))
            {
                ElectionWaitWindow = TimeSpan.FromMilliseconds(120),
                MasterStaleThreshold = TimeSpan.FromMinutes(6)
            };
            var engineA = new NotebookSyncEngine("DEV_A", Path.Combine(root, "cacheA"))
            {
                ElectionWaitWindow = TimeSpan.FromMilliseconds(120),
                MasterStaleThreshold = TimeSpan.FromMinutes(6)
            };

            // 1. DEV_B mounts first -> no lock exists -> enters Candidate & writes master_DEV_B.lock
            engineB.MountNotebook(notesPath, out _);
            Assert.Equal(SyncNodeRole.Candidate, engineB.GetNotebookRole(nb.Id));

            string sidecar = NotebookSyncEngine.GetSidecarDirectoryPath(notesPath);
            string lockA = Path.Combine(sidecar, "master_DEV_A.lock");
            string lockB = Path.Combine(sidecar, "master_DEV_B.lock");
            Assert.True(File.Exists(lockB));

            // 2. Simulate OneDrive delivering competing master_DEV_A.lock created concurrently on DEV_A before the Wait-and-Verify window elapses!
            File.WriteAllText(lockA, DateTime.UtcNow.ToString("O"));
            Thread.Sleep(180);

            // DEV_B re-scans after Wait-and-Verify -> alphabetically lowest DEV_A wins -> DEV_B deletes master_DEV_B.lock & becomes Slave!
            engineB.PollAllNotebooks(allowIdleCanonicalFlush: false);
            Assert.Equal(SyncNodeRole.Slave, engineB.GetNotebookRole(nb.Id));
            Assert.False(File.Exists(lockB));
            Assert.True(File.Exists(lockA));

            // Now remove lockA and let engineA mount cleanly as Master
            File.Delete(lockA);
            engineA.MountNotebook(notesPath, out _);
            Assert.Equal(SyncNodeRole.Candidate, engineA.GetNotebookRole(nb.Id));
            Thread.Sleep(180);
            engineA.PollAllNotebooks(allowIdleCanonicalFlush: false);
            Assert.Equal(SyncNodeRole.Master, engineA.GetNotebookRole(nb.Id));
            Assert.True(File.Exists(lockA));

            // 3. Simulate DEV_A crashing unexpectedly (stale heartbeat > 6 minutes ago)
            File.WriteAllText(lockA, DateTime.UtcNow.AddMinutes(-10).ToString("O"));

            // DEV_B polls -> prunes stale lockA and starts Candidate election -> wins Master after wait window!
            engineB.PollAllNotebooks(allowIdleCanonicalFlush: false);
            Assert.False(File.Exists(lockA));
            Assert.Equal(SyncNodeRole.Candidate, engineB.GetNotebookRole(nb.Id));
            Thread.Sleep(180);
            engineB.PollAllNotebooks(allowIdleCanonicalFlush: false);
            Assert.Equal(SyncNodeRole.Master, engineB.GetNotebookRole(nb.Id));

            engineB.Dispose();
            // Do not call engineA.Dispose() after simulating crash; clean lock manually if any
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SoloMasterFastPath_WritesZeroLogFiles_AndCleansSidecarOnGracefulShutdown()
    {
        string root = Path.Combine(Path.GetTempPath(), $"bn_solo_fast_{Guid.NewGuid():N}");
        string sharedDir = Path.Combine(root, "OneDrive - OST");
        Directory.CreateDirectory(sharedDir);

        try
        {
            var repo = new NotebookRepository(
                Path.Combine(root, "app.db"),
                sharedDir,
                enableMultiUserSync: true,
                syncDeviceId: "SOLO_PC",
                forceSyncAllPaths: true);
            repo.SyncEngine!.ElectionWaitWindow = TimeSpan.Zero;
            repo.SyncEngine!.RamBufferFlushInterval = TimeSpan.Zero;
            repo.SyncEngine!.CompactionInterval = TimeSpan.Zero;

            var nb = repo.CreateNotebookInFolder("SoloBook", sharedDir);
            var sec = repo.CreateSection(nb.Id, "Notes");
            var page = repo.CreatePage(sec.Id, "Page 1");
            var doc = repo.LoadPageDocument(page.Id);
            doc.Strokes.Add(new InkStroke { Id = "solo-s1", Points = [new(1, 2), new(20, 30)] });
            repo.SavePageDocument(doc);

            // Poll compacts directly in-place into SoloBook.notes with ZERO .log files written!
            var res = repo.PollSyncUpdates(allowIdleCanonicalFlush: true);
            Assert.Contains(res, r => r.FlushedToCanonicalNotes);

            string sidecar = NotebookSyncEngine.GetSidecarDirectoryPath(nb.FilePath);
            Assert.Empty(Directory.GetFiles(sidecar, "*.log"));

            // Graceful shutdown removes master_SOLO_PC.lock AND empty .SoloBook.sync/ directory!
            repo.ShutdownSync();
            Assert.False(Directory.Exists(sidecar));

            // Canonical single file has all data standalone!
            var standalone = new NotebookFileStore(nb.FilePath);
            Assert.Contains(standalone.LoadPageDocument(page.Id).Strokes, s => s.Id == "solo-s1");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SyncDeltaLog_HandlesTruncatedAndCorruptTrailingFramesCleanly()
    {
        string root = Path.Combine(Path.GetTempPath(), $"bn_crc_log_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        string logPath = Path.Combine(root, "PC1_sess.log");

        try
        {
            var p1 = new SyncOperationPacket { NotebookId = "nb1", DeviceId = "PC1", OpId = "op-1", RevisionCounter = 1 };
            var p2 = new SyncOperationPacket { NotebookId = "nb1", DeviceId = "PC1", OpId = "op-2", RevisionCounter = 2 };
            SyncDeltaLog.AppendFrames(logPath, [p1, p2]);
            long validLen = new FileInfo(logPath).Length;

            // Simulate OneDrive mid-sync partial tail frame (length header says 500 bytes, only 10 bytes present)
            using (var fs = new FileStream(logPath, FileMode.Append, FileAccess.Write))
            {
                fs.Write(BitConverter.GetBytes((uint)500));
                fs.Write(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 });
            }

            long offset = 0;
            var read1 = SyncDeltaLog.ReadValidFrames(logPath, ref offset);
            Assert.Equal(2, read1.Count);
            Assert.Equal("op-1", read1[0].OpId);
            Assert.Equal("op-2", read1[1].OpId);
            Assert.Equal(validLen, offset); // Stopped cleanly at end of last valid frame!

            // Truncate back to validLen and append a 3rd valid frame -> resumes cleanly from saved offset!
            using (var fs = new FileStream(logPath, FileMode.Open, FileAccess.Write))
            {
                fs.SetLength(validLen);
            }
            var p3 = new SyncOperationPacket { NotebookId = "nb1", DeviceId = "PC1", OpId = "op-3", RevisionCounter = 3 };
            SyncDeltaLog.AppendFrames(logPath, [p3]);

            var read2 = SyncDeltaLog.ReadValidFrames(logPath, ref offset);
            Assert.Single(read2);
            Assert.Equal("op-3", read2[0].OpId);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ChangeCounterOffset24_And_ReadOnlyAttachCatchUp_WorkOnPathsWithSpaces()
    {
        string root = Path.Combine(Path.GetTempPath(), $"bn_attach_spaces_{Guid.NewGuid():N}");
        string sharedDir = Path.Combine(root, "OneDrive - OST Shared Folder");
        Directory.CreateDirectory(sharedDir);

        try
        {
            var repoMaster = new NotebookRepository(
                Path.Combine(root, "PC_Master", "master.db"), sharedDir, enableMultiUserSync: true, syncDeviceId: "DEV_A", forceSyncAllPaths: true);
            repoMaster.SyncEngine!.ElectionWaitWindow = TimeSpan.Zero;
            repoMaster.SyncEngine!.RamBufferFlushInterval = TimeSpan.Zero;
            repoMaster.SyncEngine!.CompactionInterval = TimeSpan.Zero;

            var nb = repoMaster.CreateNotebookInFolder("Calculus Notes", sharedDir);
            var sec = repoMaster.CreateSection(nb.Id, "Limits");
            var page = repoMaster.CreatePage(sec.Id, "Intro");
            repoMaster.SavePageDocument(new PageDocument { PageId = page.Id, TextNotes = [new TextNote { Id = "n1", Text = "Initial" }] });
            repoMaster.FlushAllNotebooksToCanonicalFiles();

            uint? counterBefore = NotebookFileStore.ReadSqliteFileChangeCounter(nb.FilePath);
            Assert.NotNull(counterBefore);

            // Offline Slave opens notebook (in its own isolated local AppData cache!), then Master writes directly to Calculus Notes.notes
            var repoSlave = new NotebookRepository(
                Path.Combine(root, "PC_Slave", "slave.db"), sharedDir, enableMultiUserSync: true, syncDeviceId: "DEV_B", forceSyncAllPaths: true);
            repoSlave.SyncEngine!.ElectionWaitWindow = TimeSpan.Zero;
            repoSlave.OpenExistingNotebookFile(nb.FilePath);

            // Master creates a new page and compacts straight into Calculus Notes.notes (deleting any logs to prove ATTACH catch-up!)
            var page2 = repoMaster.CreatePage(sec.Id, "Derivatives");
            var doc2 = repoMaster.LoadPageDocument(page2.Id);
            doc2.TextNotes.Add(new TextNote { Id = "n2", Text = "d/dx x^2 = 2x" });
            repoMaster.SavePageDocument(doc2);
            repoMaster.FlushAllNotebooksToCanonicalFiles();

            // Delete any .log files so Slave MUST catch up exclusively via byte-offset-24 + read-only ATTACH!
            string sidecar = NotebookSyncEngine.GetSidecarDirectoryPath(nb.FilePath);
            foreach (var f in Directory.GetFiles(sidecar, "*.log")) File.Delete(f);

            uint? counterAfter = NotebookFileStore.ReadSqliteFileChangeCounter(nb.FilePath);
            Assert.NotNull(counterAfter);
            Assert.NotEqual(counterBefore, counterAfter);

            // Slave polls -> detects offset-24 change -> ATTACHes read-only -> pulls ONLY missing rows!
            var slavePoll = repoSlave.PollSyncUpdates(allowIdleCanonicalFlush: false);
            Assert.Contains(slavePoll, r => r.AppliedRemoteOps > 0 && r.HierarchyChanged);

            var slaveDoc2 = repoSlave.LoadPageDocument(page2.Id);
            Assert.Contains(slaveDoc2.TextNotes, n => n.Text == "d/dx x^2 = 2x");

            repoMaster.ShutdownSync();
            repoSlave.ShutdownSync();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Tombstones_ImmediateBlobReclamation_IdleLogCleanup_And_ExportPortableCopy_WorkEndToEnd()
    {
        string root = Path.Combine(Path.GetTempPath(), $"bn_cleanup_{Guid.NewGuid():N}");
        string sharedDir = Path.Combine(root, "OneDriveShared");
        Directory.CreateDirectory(sharedDir);

        try
        {
            var repo = new NotebookRepository(
                Path.Combine(root, "app.db"), sharedDir, enableMultiUserSync: true, syncDeviceId: "PC_MAIN", forceSyncAllPaths: true);
            repo.SyncEngine!.ElectionWaitWindow = TimeSpan.Zero;
            repo.SyncEngine!.RamBufferFlushInterval = TimeSpan.Zero;
            repo.SyncEngine!.CompactionInterval = TimeSpan.Zero;
            repo.SyncEngine!.LogCleanupIdleAge = TimeSpan.FromMinutes(10);

            var nb = repo.CreateNotebookInFolder("CleanupBook", sharedDir);
            var sec = repo.CreateSection(nb.Id, "Docs");
            var p1 = repo.CreatePage(sec.Id, "With PDF");
            var p2 = repo.CreatePage(sec.Id, "Keeper");

            byte[] bigAsset = new byte[128 * 1024];
            Random.Shared.NextBytes(bigAsset);
            string? assetId = repo.EmbedImageBytesForPage(p1.Id, bigAsset, "large.png");
            Assert.False(string.IsNullOrWhiteSpace(assetId));

            var d1 = repo.LoadPageDocument(p1.Id);
            d1.Images.Add(new ImagePlacement { Id = "img-1", EmbeddedAssetId = assetId, FileName = "large.png", Width = 100, Height = 100 });
            repo.SavePageDocument(d1);

            var d2 = repo.LoadPageDocument(p2.Id);
            d2.TextNotes.Add(new TextNote { Id = "keep-note", Text = "Still here" });
            repo.SavePageDocument(d2);

            // Export Portable Copy before deleting p1
            string portablePath = Path.Combine(root, "Exported", "CleanupBook_Portable.notes");
            Assert.True(repo.ExportPortableNotebookCopy(nb.Id, portablePath));
            Assert.True(File.Exists(portablePath));
            var portableStore = new NotebookFileStore(portablePath);
            Assert.Equal(bigAsset, portableStore.TryReadEmbeddedBytes(assetId!));

            // Delete p1 -> soft tombstone + immediate blob reclamation!
            repo.DeletePages([p1.Id], deferAssetPrune: false);
            Assert.Null(repo.ReadEmbeddedAssetBytes(assetId!));

            // Verify tombstone exists in working cache with DataBlob cleared & IsDeleted = 1
            string cachePath = repo.SyncEngine.GetWorkingCachePath(nb.Id);
            var cs = new SqliteConnectionStringBuilder { DataSource = cachePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
            using (var conn = new SqliteConnection(cs))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT IsDeleted, ByteLength, DataBlob FROM EmbeddedPdfs WHERE AssetId = $id;";
                cmd.Parameters.AddWithValue("$id", assetId);
                using var r = cmd.ExecuteReader();
                Assert.True(r.Read());
                Assert.Equal(1, r.GetInt32(0));
                Assert.Equal(0L, r.GetInt64(1));
                Assert.True(r.IsDBNull(2) || ((byte[])r.GetValue(2)).Length == 0);
            }

            // Backdate tombstones to 45 days ago and verify PruneOldTombstonesAndIncrementalVacuum removes them
            var rwCs = new SqliteConnectionStringBuilder { DataSource = cachePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString();
            using (var conn = new SqliteConnection(rwCs))
            {
                conn.Open();
                long oldTicks = DateTime.UtcNow.AddDays(-45).Ticks;
                using var upd = conn.CreateCommand();
                upd.CommandText = "UPDATE Pages SET DeletedAtTicks = $t WHERE IsDeleted = 1; UPDATE EmbeddedPdfs SET DeletedAtTicks = $t WHERE IsDeleted = 1;";
                upd.Parameters.AddWithValue("$t", oldTicks);
                upd.ExecuteNonQuery();
            }

            var cacheStore = new NotebookFileStore(cachePath, useWalMode: true);
            int pruned = cacheStore.PruneOldTombstonesAndIncrementalVacuum(TimeSpan.FromDays(30), minTombstones: 1, maxVacuumPages: 100, force: true);
            Assert.True(pruned >= 2);

            // Simulate a peer .log file idle for 15 minutes -> Master reads, compacts, and deletes it!
            string sidecar = NotebookSyncEngine.GetSidecarDirectoryPath(nb.FilePath);
            string oldPeerLog = Path.Combine(sidecar, "PEER_OLD_sess1.log");
            SyncDeltaLog.AppendFrames(oldPeerLog, [new SyncOperationPacket { NotebookId = nb.Id, DeviceId = "PEER_OLD", OpId = "peer-op-1", RevisionCounter = 5 }]);
            File.SetLastWriteTimeUtc(oldPeerLog, DateTime.UtcNow.AddMinutes(-15));

            repo.PollSyncUpdates(allowIdleCanonicalFlush: true);
            Assert.False(File.Exists(oldPeerLog));

            repo.ShutdownSync();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RunningStopwatch_EffectiveElapsedMs_NeverDoubleCountsAcrossSyncAndReload()
    {
        long startUtc = new DateTime(2026, 12, 26, 19, 0, 0, DateTimeKind.Utc).Ticks;
        var sw = new CanvasStopwatch
        {
            Id = "sw-sync-test",
            ElapsedMs = 30_000, // 30s accumulated before resuming
            IsRunning = true,
            RunStartUtcTicks = startUtc
        };

        long fiveMinLater = startUtc + TimeSpan.FromMinutes(5).Ticks;
        long firstRead = sw.GetEffectiveElapsedMs(fiveMinLater);
        long secondRead = sw.GetEffectiveElapsedMs(fiveMinLater);

        // Must equal 5m 30s (330_000 ms) consistently without mutating ElapsedMs or double-counting!
        Assert.Equal(330_000, firstRead);
        Assert.Equal(330_000, secondRead);
        Assert.Equal(30_000, sw.ElapsedMs);
        Assert.Equal(startUtc, sw.RunStartUtcTicks);
    }
}
