using BetterNotes.Core.Models;
using BetterNotes.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BetterNotes.Core.Tests;

public class NotebookRepositoryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _tempDbPath;
    private readonly string _notebooksDir;

    public NotebookRepositoryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"betternotes-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _tempDbPath = Path.Combine(_tempDir, "app.db");
        _notebooksDir = Path.Combine(_tempDir, "Notebooks");
    }

    private NotebookRepository CreateRepo() => new(_tempDbPath, _notebooksDir);

    [Fact]
    public void EnsureDefaultNotebook_CreatesHierarchyAndPersistsPageDocument()
    {
        var repo = CreateRepo();
        var notebook = repo.EnsureDefaultNotebookExists();

        Assert.NotEmpty(notebook.Sections);
        var page = notebook.Sections[0].Pages[0];

        var doc = repo.LoadPageDocument(page.Id);
        doc.Strokes.Add(new InkStroke
        {
            ColorArgb = 0xFF2563EB,
            BaseWidth = 3.2,
            Points = [new InkPoint(-450, 120, 0.8f), new InkPoint(-410, 145, 0.9f)]
        });
        doc.PdfPlacements.Add(PdfPlacement.CreateFromPageSizes(
            @"C:\docs\lecture.pdf",
            "lecture.pdf",
            [(595, 842), (595, 842)]));

        repo.SavePageDocument(doc);

        var reloaded = repo.LoadPageDocument(page.Id);
        Assert.Single(reloaded.Strokes);
        Assert.Equal(-450, reloaded.Strokes[0].Points[0].X);
        Assert.Single(reloaded.PdfPlacements);
        Assert.Equal(2, reloaded.PdfPlacements[0].Pages.Count);

        repo.SetPageIndentLevel(page.Id, 1);
        var hierarchy = repo.LoadHierarchy();
        Assert.Equal(1, hierarchy[0].Sections[0].Pages[0].IndentLevel);
    }

    [Fact]
    public void DrawingTools_PersistCustomRgbAlphaThicknessAndEraserMode()
    {
        var repo = CreateRepo();
        var tools = repo.LoadOrCreateDefaultDrawingTools();
        Assert.True(tools.Count >= 5);

        tools.Add(new DrawingToolPreset
        {
            Kind = DrawingToolKind.Pen,
            ColorArgb = DrawingToolPreset.MakeArgb(140, 12, 180, 240),
            Thickness = 5.2
        });
        tools[0].EraserMode = EraserMode.Point;
        tools[0].Thickness = 32.0;

        repo.SaveAllDrawingTools(tools);

        var reloaded = repo.LoadDrawingTools();
        Assert.Equal(tools.Count, reloaded.Count);
        Assert.Equal(EraserMode.Point, reloaded[0].EraserMode);
        Assert.Equal(32.0, reloaded[0].Thickness);

        var customPen = reloaded[^1];
        Assert.Equal((byte)140, customPen.Alpha);
        Assert.Equal((byte)12, customPen.Red);
        Assert.Equal((byte)180, customPen.Green);
        Assert.Equal((byte)240, customPen.Blue);
        Assert.Equal(5.2, customPen.Thickness);
    }

    [Fact]
    public void CustomColors_PersistInExactOrder()
    {
        var repo = CreateRepo();
        uint c1 = DrawingToolPreset.MakeArgb(180, 255, 64, 128);
        uint c2 = DrawingToolPreset.MakeArgb(255, 32, 160, 96);

        repo.SaveCustomColors([c1, c2]);
        var loaded = repo.LoadCustomColors();

        Assert.Equal(2, loaded.Count);
        Assert.Equal(c1, loaded[0]);
        Assert.Equal(c2, loaded[1]);
    }

    [Fact]
    public void PageBackground_StyleSpacingAndLineColor_AreScopedPerPage()
    {
        var repo = CreateRepo();
        var nb = repo.EnsureDefaultNotebookExists();
        var section = nb.Sections[0];
        var page1 = section.Pages[0];
        var page2 = repo.CreatePage(section.Id, "Page 2");

        var doc1 = repo.LoadPageDocument(page1.Id);
        doc1.Background = PaperBackground.Grid;
        doc1.BackgroundSpacing = 18.0;
        doc1.BackgroundLineColorArgb = 0xFF86EFACu;
        repo.SavePageDocument(doc1);

        var doc2 = repo.LoadPageDocument(page2.Id);
        doc2.Background = PaperBackground.Ruled;
        doc2.BackgroundSpacing = 52.0;
        doc2.BackgroundLineColorArgb = 0xFFF9A8D4u;
        repo.SavePageDocument(doc2);

        var r1 = repo.LoadPageDocument(page1.Id);
        var r2 = repo.LoadPageDocument(page2.Id);

        Assert.Equal(PaperBackground.Grid, r1.Background);
        Assert.Equal(18.0, r1.BackgroundSpacing);
        Assert.Equal(0xFF86EFACu, r1.BackgroundLineColorArgb);

        Assert.Equal(PaperBackground.Ruled, r2.Background);
        Assert.Equal(52.0, r2.BackgroundSpacing);
        Assert.Equal(0xFFF9A8D4u, r2.BackgroundLineColorArgb);
    }

    [Fact]
    public void AppSettings_PersistThemeAndDefaultBackground()
    {
        var repo = CreateRepo();
        var initial = repo.LoadAppSettings();
        Assert.Equal("onenote-dark", initial.ThemeId);
        Assert.Equal(PaperBackground.Blank, initial.DefaultBackground);

        initial.ThemeId = "catppuccin-mocha";
        initial.DefaultBackground = PaperBackground.Grid;
        initial.DefaultBackgroundSpacing = 26.0;
        initial.DefaultBackgroundLineColorArgb = 0xFF86EFACu;
        initial.DefaultPagePaperColorArgb = 0xFFFFFDF5u;
        initial.AutoNamePageFromPdf = false;
        initial.EnableHandwritingSearch = false;
        repo.SaveAppSettings(initial);

        var reloaded = repo.LoadAppSettings();
        Assert.Equal("catppuccin-mocha", reloaded.ThemeId);
        Assert.Equal(PaperBackground.Grid, reloaded.DefaultBackground);
        Assert.Equal(26.0, reloaded.DefaultBackgroundSpacing);
        Assert.Equal(0xFF86EFACu, reloaded.DefaultBackgroundLineColorArgb);
        Assert.Equal(0xFFFFFDF5u, reloaded.DefaultPagePaperColorArgb);
        Assert.False(reloaded.AutoNamePageFromPdf);
        Assert.False(reloaded.EnableHandwritingSearch);
    }

    [Fact]
    public void DuplicatePage_ClonesDocumentWithIndependentStrokeIds()
    {
        var repo = CreateRepo();
        var nb = repo.EnsureDefaultNotebookExists();
        var sec = nb.Sections[0];
        var origPage = sec.Pages[0];

        var doc = repo.LoadPageDocument(origPage.Id);
        doc.Background = PaperBackground.Grid;
        doc.Strokes.Add(new InkStroke { ColorArgb = 0xFFDC2626, Points = [new InkPoint(10, 20), new InkPoint(50, 60)] });
        repo.SavePageDocument(doc);

        var copyPage = repo.DuplicatePage(origPage.Id, sec.Id, "Welcome (Copy)", indentLevel: 1);
        var copyDoc = repo.LoadPageDocument(copyPage.Id);

        Assert.Equal("Welcome (Copy)", copyPage.Title);
        Assert.Equal(1, copyPage.IndentLevel);
        Assert.Equal(PaperBackground.Grid, copyDoc.Background);
        Assert.Single(copyDoc.Strokes);
        Assert.NotEqual(doc.Strokes[0].Id, copyDoc.Strokes[0].Id);
        Assert.Equal(0xFFDC2626u, copyDoc.Strokes[0].ColorArgb);
    }

    [Fact]
    public void CreateNotebookInFolder_CreatesSingleCompressedNotesFile_AndOpensInFreshRepo()
    {
        var repo = CreateRepo();
        string customFolder = Path.Combine(_tempDir, "SchoolNotes");
        var nb = repo.CreateNotebookInFolder("Physics 101", customFolder, "#3B82F6");

        Assert.EndsWith(".notes", nb.FilePath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(customFolder, Path.GetDirectoryName(nb.FilePath));
        Assert.True(File.Exists(nb.FilePath));

        var sec = repo.CreateSection(nb.Id, "Mechanics");
        var page = repo.CreatePage(sec.Id, "Kinematics");
        var doc = repo.LoadPageDocument(page.Id);
        for (int i = 0; i < 20; i++)
        {
            doc.Strokes.Add(new InkStroke
            {
                ColorArgb = 0xFF1E40AF,
                BaseWidth = 2.5,
                Points = Enumerable.Range(0, 40).Select(x => new InkPoint(x * 3.0, i * 12.0, 0.7f)).ToList()
            });
        }
        repo.SavePageDocument(doc);

        // Verify strictly single .notes file (no lingering -wal / -shm sidecar files)
        var filesInFolder = Directory.GetFiles(customFolder);
        Assert.Single(filesInFolder);
        Assert.Equal(nb.FilePath, filesInFolder[0]);

        // Verify stored DataBlob uses GZip magic header (0x1F, 0x8B)
        using (var conn = new SqliteConnection($"Data Source={nb.FilePath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT DataBlob FROM PageDocuments WHERE PageId = $id;";
            cmd.Parameters.AddWithValue("$id", page.Id);
            var blob = (byte[]?)cmd.ExecuteScalar();
            Assert.NotNull(blob);
            Assert.True(blob!.Length > 2);
            Assert.Equal((byte)0x1F, blob[0]);
            Assert.Equal((byte)0x8B, blob[1]);
        }

        // Verify another BetterNotes instance can open the standalone .notes file
        string secondDbPath = Path.Combine(_tempDir, "other-pc.db");
        var otherRepo = new NotebookRepository(secondDbPath, Path.Combine(_tempDir, "OtherDefault"));
        var opened = otherRepo.OpenExistingNotebookFile(nb.FilePath);
        Assert.Equal("Physics 101", opened.Name);
        Assert.Single(opened.Sections);
        Assert.Single(opened.Sections[0].Pages);
        var loadedDoc = otherRepo.LoadPageDocument(opened.Sections[0].Pages[0].Id);
        Assert.Equal(20, loadedDoc.Strokes.Count);
    }

    [Fact]
    public void MovePagesToSection_WorksAcrossSeparateNotesFiles()
    {
        var repo = CreateRepo();
        string folderA = Path.Combine(_tempDir, "FolderA");
        string folderB = Path.Combine(_tempDir, "FolderB");

        var nbA = repo.CreateNotebookInFolder("Notebook A", folderA);
        var secA = repo.CreateSection(nbA.Id, "Sec A");
        var page1 = repo.CreatePage(secA.Id, "Stay");
        var page2 = repo.CreatePage(secA.Id, "Move Me");
        var doc2 = repo.LoadPageDocument(page2.Id);
        doc2.Strokes.Add(new InkStroke { ColorArgb = 0xFF16A34A, Points = [new InkPoint(5, 5), new InkPoint(80, 90)] });
        repo.SavePageDocument(doc2);

        var nbB = repo.CreateNotebookInFolder("Notebook B", folderB);
        var secB = repo.CreateSection(nbB.Id, "Sec B");
        repo.CreatePage(secB.Id, "Existing B");

        repo.MovePagesToSection([page2], secB.Id);

        var hierarchy = repo.LoadHierarchy();
        var reloadedSecA = hierarchy.Single(n => n.Id == nbA.Id).Sections.Single(s => s.Id == secA.Id);
        var reloadedSecB = hierarchy.Single(n => n.Id == nbB.Id).Sections.Single(s => s.Id == secB.Id);

        Assert.Single(reloadedSecA.Pages);
        Assert.Equal(page1.Id, reloadedSecA.Pages[0].Id);
        Assert.Equal(2, reloadedSecB.Pages.Count);
        Assert.Equal("Move Me", reloadedSecB.Pages[1].Title);

        var movedDoc = repo.LoadPageDocument(page2.Id);
        Assert.Single(movedDoc.Strokes);
        Assert.Equal(0xFF16A34Au, movedDoc.Strokes[0].ColorArgb);
    }

    [Fact]
    public void EmbeddedPdf_WorksAfterOriginalDeleted_Deduplicates_TransfersAcrossNotebooks_AndPrunes()
    {
        string cacheDir = Path.Combine(_tempDir, "pdf-cache");
        var repo = new NotebookRepository(_tempDbPath, _notebooksDir, cacheDir);

        // Create a deterministic multi-chunk synthetic PDF payload (~220 KB, spans multiple 64 KB stream chunks)
        string originalPdfPath = Path.Combine(_tempDir, "big-textbook.pdf");
        byte[] pdfBytes = new byte[220 * 1024];
        new Random(42).NextBytes(pdfBytes);
        pdfBytes[0] = (byte)'%'; pdfBytes[1] = (byte)'P'; pdfBytes[2] = (byte)'D'; pdfBytes[3] = (byte)'F';
        File.WriteAllBytes(originalPdfPath, pdfBytes);

        var nbA = repo.CreateNotebookInFolder("Math", Path.Combine(_tempDir, "NB_A"));
        var secA = repo.CreateSection(nbA.Id, "Lectures");
        var pageStay = repo.CreatePage(secA.Id, "Stay");
        var pagePdf = repo.CreatePage(secA.Id, "Textbook");

        // Embed twice -> deduplicated to the exact same content-addressed AssetId
        string? assetId1 = repo.EmbedPdfForPage(pagePdf.Id, originalPdfPath);
        string? assetId2 = repo.EmbedPdfForPage(pagePdf.Id, originalPdfPath);
        Assert.False(string.IsNullOrWhiteSpace(assetId1));
        Assert.Equal(assetId1, assetId2);

        var doc = repo.LoadPageDocument(pagePdf.Id);
        doc.PdfPlacements.Add(PdfPlacement.CreateFromPageSizes(
            originalPdfPath,
            "big-textbook.pdf",
            [(595, 842), (595, 842)],
            embeddedAssetId: assetId1));
        repo.SavePageDocument(doc);

        // Delete the original PDF from disk to simulate sending .notes to another PC
        File.Delete(originalPdfPath);
        Assert.False(File.Exists(originalPdfPath));

        // Open the .notes file on a fresh repo with a fresh cache directory
        string otherCacheDir = Path.Combine(_tempDir, "other-pc-cache");
        var otherRepo = new NotebookRepository(
            Path.Combine(_tempDir, "other-pc-2.db"),
            Path.Combine(_tempDir, "OtherDefaults"),
            otherCacheDir);
        var openedNb = otherRepo.OpenExistingNotebookFile(nbA.FilePath);
        var openedDoc = otherRepo.LoadPageDocument(pagePdf.Id);
        Assert.Single(openedDoc.PdfPlacements);
        Assert.Equal(assetId1, openedDoc.PdfPlacements[0].EmbeddedAssetId);

        string? extractedPath = otherRepo.EnsureEmbeddedPdfCached(assetId1!, pagePdf.Id);
        Assert.NotNull(extractedPath);
        Assert.True(File.Exists(extractedPath));
        Assert.Equal(pdfBytes, File.ReadAllBytes(extractedPath!));

        // Move the PDF page to Notebook B -> PDF transfers to Notebook B and gets pruned from Notebook A
        var nbB = repo.CreateNotebookInFolder("Archive", Path.Combine(_tempDir, "NB_B"));
        var secB = repo.CreateSection(nbB.Id, "Old");
        repo.CreatePage(secB.Id, "Existing");
        repo.MovePagesToSection([pagePdf], secB.Id);

        var storeA = new NotebookFileStore(nbA.FilePath);
        var storeB = new NotebookFileStore(nbB.FilePath);
        Assert.False(storeA.HasEmbeddedPdf(assetId1!));
        Assert.True(storeB.HasEmbeddedPdf(assetId1!));

        // Delete the page from Notebook B -> embedded PDF is pruned from Notebook B
        repo.DeletePage(pagePdf.Id);
        Assert.False(storeB.HasEmbeddedPdf(assetId1!));
    }

    [Fact]
    public void SetNotebookColor_And_SetSectionColor_PersistAcrossReload()
    {
        var repo = CreateRepo();
        var nb = repo.EnsureDefaultNotebookExists();
        var sec = nb.Sections[0];

        repo.SetNotebookColor(nb.Id, "#EC4899");
        repo.SetSectionColor(sec.Id, "#10B981");

        var reloaded = repo.LoadHierarchy();
        Assert.Equal("#EC4899", reloaded[0].ColorHex);
        Assert.Equal("#10B981", reloaded[0].Sections[0].ColorHex);
    }

    [Fact]
    public void ExportToNotesFile_ExportsOnlySelectedPagesWithEmbeddedPdfsAndFreshIds()
    {
        var repo = new NotebookRepository(_tempDbPath, _notebooksDir, Path.Combine(_tempDir, "cache"));
        var nb = repo.CreateNotebookInFolder("Physics", Path.Combine(_tempDir, "SrcNb"), "#6366F1");
        var sec1 = repo.CreateSection(nb.Id, "Mechanics", "#22C55E");
        var p1 = repo.CreatePage(sec1.Id, "Keep Me");
        var p2 = repo.CreatePage(sec1.Id, "Skip Me");
        var sec2 = repo.CreateSection(nb.Id, "Optics", "#F59E0B");
        var p3 = repo.CreatePage(sec2.Id, "Lenses");

        string fakePdf = Path.Combine(_tempDir, "slides.pdf");
        byte[] pdfBytes = "%PDF-1.4\nhello world slides"u8.ToArray();
        File.WriteAllBytes(fakePdf, pdfBytes);
        string? assetId = repo.EmbedPdfForPage(p1.Id, fakePdf);

        var d1 = repo.LoadPageDocument(p1.Id);
        d1.Strokes.Add(new InkStroke { ColorArgb = 0xFFDC2626, Points = [new InkPoint(10, 10), new InkPoint(80, 90)] });
        d1.PdfPlacements.Add(PdfPlacement.CreateFromPageSizes(fakePdf, "slides.pdf", [(595, 842)], embeddedAssetId: assetId));
        repo.SavePageDocument(d1);

        string exportPath = Path.Combine(_tempDir, "Exported", "Physics_Subset.notes");
        var req = new ExportRequest
        {
            Title = "Physics Subset",
            AccentColorHex = nb.ColorHex,
            Scope = ExportScope.Notebook,
            Format = ExportFormat.Notes,
            Sections =
            [
                new ExportSectionSpec { Section = sec1, Pages = [p1] } // p2 and sec2 excluded!
            ]
        };
        repo.ExportToNotesFile(req, exportPath);
        Assert.True(File.Exists(exportPath));

        // Open exported .notes alongside the original notebook in the SAME repo without ID collision
        var opened = repo.OpenExistingNotebookFile(exportPath);
        Assert.NotEqual(nb.Id, opened.Id);
        Assert.Equal("Physics Subset", opened.Name);
        Assert.Single(opened.Sections);
        Assert.Equal("Mechanics", opened.Sections[0].Name);
        Assert.Equal("#22C55E", opened.Sections[0].ColorHex);
        Assert.Single(opened.Sections[0].Pages);
        Assert.Equal("Keep Me", opened.Sections[0].Pages[0].Title);
        Assert.NotEqual(p1.Id, opened.Sections[0].Pages[0].Id);

        var expDoc = repo.LoadPageDocument(opened.Sections[0].Pages[0].Id);
        Assert.Single(expDoc.Strokes);
        Assert.Single(expDoc.PdfPlacements);
        Assert.Equal(assetId, expDoc.PdfPlacements[0].EmbeddedAssetId);

        var expStore = new NotebookFileStore(exportPath);
        Assert.True(expStore.HasEmbeddedPdf(assetId!));
    }

    [Fact]
    public void ExportPageAndSection_RecordExportScope_AndImportIntoChosenTargetWithEmbeddedPdf()
    {
        var repo = new NotebookRepository(_tempDbPath, _notebooksDir, Path.Combine(_tempDir, "cache2"));
        var srcNb = repo.CreateNotebookInFolder("SourceNB", Path.Combine(_tempDir, "Src"));
        var srcSec = repo.CreateSection(srcNb.Id, "Thermodynamics", "#F97316");
        var srcPage = repo.CreatePage(srcSec.Id, "Entropy");

        string fakePdf = Path.Combine(_tempDir, "thermo.pdf");
        File.WriteAllBytes(fakePdf, "%PDF-1.4\nentropy notes"u8.ToArray());
        string? assetId = repo.EmbedPdfForPage(srcPage.Id, fakePdf);

        var srcDoc = repo.LoadPageDocument(srcPage.Id);
        srcDoc.Strokes.Add(new InkStroke { ColorArgb = 0xFF2563EB, Points = [new InkPoint(5, 5), new InkPoint(50, 50)] });
        srcDoc.PdfPlacements.Add(PdfPlacement.CreateFromPageSizes(fakePdf, "thermo.pdf", [(595, 842)], embeddedAssetId: assetId));
        repo.SavePageDocument(srcDoc);

        // 1. Export single Page -> Inspect reports ExportScope.Page -> Import into another section
        string pageNotesPath = Path.Combine(_tempDir, "Exports", "Entropy.notes");
        repo.ExportToNotesFile(new ExportRequest
        {
            Title = "Entropy",
            Scope = ExportScope.Page,
            Format = ExportFormat.Notes,
            Sections = [new ExportSectionSpec { Section = srcSec, Pages = [srcPage] }]
        }, pageNotesPath);

        var pageInfo = repo.InspectNotesFile(pageNotesPath);
        Assert.Equal(ExportScope.Page, pageInfo.ExportScope);

        var dstNb = repo.CreateNotebookInFolder("TargetNB", Path.Combine(_tempDir, "Dst"));
        var dstSec = repo.CreateSection(dstNb.Id, "Inbox", "#14B8A6");
        repo.CreatePage(dstSec.Id, "Existing");

        var importedPages = repo.ImportPagesFromNotesFile(pageNotesPath, dstSec.Id);
        Assert.Single(importedPages);
        Assert.Equal("Entropy", importedPages[0].Title);
        var importedDoc = repo.LoadPageDocument(importedPages[0].Id);
        Assert.Single(importedDoc.Strokes);
        Assert.Single(importedDoc.PdfPlacements);
        Assert.True(new NotebookFileStore(dstNb.FilePath).HasEmbeddedPdf(assetId!));

        // 2. Export Section -> Inspect reports ExportScope.Section -> Import into TargetNB as a new section
        string secNotesPath = Path.Combine(_tempDir, "Exports", "Thermodynamics.notes");
        repo.ExportToNotesFile(new ExportRequest
        {
            Title = "Thermodynamics",
            Scope = ExportScope.Section,
            Format = ExportFormat.Notes,
            Sections = [new ExportSectionSpec { Section = srcSec, Pages = [srcPage] }]
        }, secNotesPath);

        var secInfo = repo.InspectNotesFile(secNotesPath);
        Assert.Equal(ExportScope.Section, secInfo.ExportScope);

        var importedSections = repo.ImportSectionsFromNotesFile(secNotesPath, dstNb.Id);
        Assert.Single(importedSections);
        Assert.Equal("Thermodynamics", importedSections[0].Name);
        Assert.Equal("#F97316", importedSections[0].ColorHex);
        Assert.Single(importedSections[0].Pages);
        Assert.Equal("Entropy", importedSections[0].Pages[0].Title);

        // 3. Stale sectionId / stale SavePageDocument / copied .notes file never throw SQLite Error 19
        var fallbackImported = repo.ImportPagesFromNotesFile(pageNotesPath, "non-existent-section-id", dstNb.Id);
        Assert.Single(fallbackImported);

        repo.SavePageDocument(new PageDocument { PageId = "deleted-page-id" });

        string copiedPath = Path.Combine(_tempDir, "CopiedNotebook.notes");
        File.Copy(srcNb.FilePath, copiedPath);
        var openedCopy = repo.OpenExistingNotebookFile(copiedPath);
        Assert.NotEqual(srcNb.Id, openedCopy.Id);
    }

    [Fact]
    public void RichTextNote_PersistsPerRunFormattingHighlightsListsAndAlignment()
    {
        var repo = CreateRepo();
        var nb = repo.EnsureDefaultNotebookExists();
        var page = nb.Sections[0].Pages[0];

        var doc = repo.LoadPageDocument(page.Id);
        var note = new TextNote
        {
            X = 120,
            Y = 80,
            Width = 260,
            Height = 64,
            FontFamily = "Calibri",
            FontSize = 16,
            Paragraphs =
            [
                new RichTextParagraph
                {
                    Alignment = TextAlignmentKind.Center,
                    ListMarker = ListMarkerKind.Bullet,
                    IndentLevel = 1,
                    LineSpacing = 1.5,
                    Runs =
                    [
                        new RichTextRun { Text = "Hello ", Bold = true, ColorArgb = 0xFFDC2626 },
                        new RichTextRun { Text = "world", Italic = true, Underline = true, HighlightArgb = 0xAAFEF08A, Script = TextScriptKind.Superscript }
                    ]
                }
            ]
        };
        note.Text = note.ComputePlainText();
        doc.TextNotes.Add(note);
        repo.SavePageDocument(doc);

        var reloaded = repo.LoadPageDocument(page.Id);
        Assert.Single(reloaded.TextNotes);
        var loadedNote = reloaded.TextNotes[0];
        Assert.Equal("Hello world", loadedNote.Text);
        Assert.Single(loadedNote.Paragraphs);
        Assert.Equal(TextAlignmentKind.Center, loadedNote.Paragraphs[0].Alignment);
        Assert.Equal(ListMarkerKind.Bullet, loadedNote.Paragraphs[0].ListMarker);
        Assert.Equal(1, loadedNote.Paragraphs[0].IndentLevel);
        Assert.Equal(1.5, loadedNote.Paragraphs[0].LineSpacing);
        Assert.Equal(2, loadedNote.Paragraphs[0].Runs.Count);
        Assert.True(loadedNote.Paragraphs[0].Runs[0].Bold);
        Assert.Equal(0xFFDC2626u, loadedNote.Paragraphs[0].Runs[0].ColorArgb);
        Assert.True(loadedNote.Paragraphs[0].Runs[1].Underline);
        Assert.Equal(0xAAFEF08Au, loadedNote.Paragraphs[0].Runs[1].HighlightArgb);
        Assert.Equal(TextScriptKind.Superscript, loadedNote.Paragraphs[0].Runs[1].Script);
    }

    [Fact]
    public void PenAndMarkerCustomColors_PersistSeparately_AndIndependentLayoutNormalizes()
    {
        var repo = CreateRepo();
        repo.SavePenCustomColors([0xFF112233u, 0xFF445566u]);
        repo.SaveMarkerCustomColors([0x80AABBCCu, 0x60DDEEFFu]);

        var penColors = repo.LoadPenCustomColors();
        var markerColors = repo.LoadMarkerCustomColors();

        Assert.Equal([0xFF112233u, 0xFF445566u], penColors);
        Assert.Equal([0x80AABBCCu, 0x60DDEEFFu], markerColors);

        var settings = new AppSettings
        {
            HasIndependentLayoutSettings = true,
            SectionsPosition = SectionsPanePosition.Left,
            PagesPosition = PagesPanePosition.Right,
            LaserColorArgb = 0xFF22C55Eu,
            LaserHoldAfterLift = true
        };
        repo.SaveAppSettings(settings);
        var loaded = repo.LoadAppSettings();
        Assert.Equal(SectionsPanePosition.Left, loaded.SectionsPosition);
        Assert.Equal(PagesPanePosition.Right, loaded.PagesPosition);
        Assert.Equal(0xFF22C55Eu, loaded.LaserColorArgb);
        Assert.True(loaded.LaserHoldAfterLift);

        // Legacy layout migration when HasIndependentLayoutSettings is false
        var legacy = new AppSettings { LayoutMode = NavigationLayoutMode.TopSectionsRightPages, HasIndependentLayoutSettings = false };
        legacy.EnsureLayoutNormalized();
        Assert.Equal(SectionsPanePosition.Top, legacy.SectionsPosition);
        Assert.Equal(PagesPanePosition.Right, legacy.PagesPosition);
    }

    [Fact]
    public void MovePagesToSection_SameNotebookFastPath_PreservesDocumentsAndUpdatesSection()
    {
        var repo = CreateRepo();
        var nb = repo.EnsureDefaultNotebookExists();
        var secA = nb.Sections[0];
        var secB = repo.CreateSection(nb.Id, "Target Section", "#2E7D32");
        repo.CreatePage(secB.Id, "Existing Target");

        var p1 = repo.CreatePage(secA.Id, "Lecture 1");
        var p2 = repo.CreatePage(secA.Id, "Lecture 1 Notes");
        p2.IndentLevel = 1;
        repo.SetPageIndentLevel(p2.Id, 1);

        var d1 = repo.LoadPageDocument(p1.Id);
        d1.TextNotes.Add(new TextNote { Text = "Fast move content 1" });
        repo.SavePageDocument(d1);

        var d2 = repo.LoadPageDocument(p2.Id);
        d2.Strokes.Add(new InkStroke { Points = [new InkPoint(1, 2), new InkPoint(30, 40)] });
        repo.SavePageDocument(d2);

        repo.MovePagesToSection([p1, p2], secB.Id);

        var reloaded = repo.LoadHierarchy()[0];
        var reloadedB = reloaded.Sections.First(s => s.Id == secB.Id);
        Assert.Equal(3, reloadedB.Pages.Count);
        Assert.Contains(reloadedB.Pages, p => p.Id == p1.Id && p.IndentLevel == 0);
        Assert.Contains(reloadedB.Pages, p => p.Id == p2.Id && p.IndentLevel == 1);
        Assert.Equal("Fast move content 1", repo.LoadPageDocument(p1.Id).TextNotes[0].Text);
        Assert.Single(repo.LoadPageDocument(p2.Id).Strokes);
    }

    [Fact]
    public void DuplicatePages_BatchClonesMultiplePagesWithFreshIdsAndPreservedOrder()
    {
        var repo = CreateRepo();
        var nb = repo.EnsureDefaultNotebookExists();
        var secA = nb.Sections[0];
        var secB = repo.CreateSection(nb.Id, "Copy Target", "#394978");

        var p1 = repo.CreatePage(secA.Id, "Page One");
        var p2 = repo.CreatePage(secA.Id, "Page Two");

        var doc1 = repo.LoadPageDocument(p1.Id);
        doc1.Strokes.Add(new InkStroke { Id = "orig-stroke-1", Points = [new InkPoint(0, 0), new InkPoint(20, 20)] });
        doc1.TodoLists.Add(new CanvasTodoList { Id = "orig-todo-1", Title = "Tasks" });
        repo.SavePageDocument(doc1);

        var doc2 = repo.LoadPageDocument(p2.Id);
        doc2.TextNotes.Add(new TextNote { Id = "orig-note-2", Text = "Second page body" });
        repo.SavePageDocument(doc2);

        var copies = repo.DuplicatePages(
            [(p1.Id, "Page One", 0), (p2.Id, "Page Two", 1)],
            secB.Id);

        Assert.Equal(2, copies.Count);
        Assert.Equal("Page One", copies[0].Title);
        Assert.Equal(0, copies[0].IndentLevel);
        Assert.Equal("Page Two", copies[1].Title);
        Assert.Equal(1, copies[1].IndentLevel);

        var copyDoc1 = repo.LoadPageDocument(copies[0].Id);
        Assert.Single(copyDoc1.Strokes);
        Assert.NotEqual("orig-stroke-1", copyDoc1.Strokes[0].Id);
        Assert.Single(copyDoc1.TodoLists);
        Assert.NotEqual("orig-todo-1", copyDoc1.TodoLists[0].Id);

        var copyDoc2 = repo.LoadPageDocument(copies[1].Id);
        Assert.Single(copyDoc2.TextNotes);
        Assert.Equal("Second page body", copyDoc2.TextNotes[0].Text);
        Assert.NotEqual("orig-note-2", copyDoc2.TextNotes[0].Id);
    }

    [Fact]
    public void AppSettings_SidePaneWidths_PersistAndClampCleanly()
    {
        var repo = CreateRepo();
        var settings = new AppSettings
        {
            NotebooksPaneWidth = 268.0,
            PagesPaneWidth = 310.0
        };
        settings.NormalizeWidgetDefaults();
        repo.SaveAppSettings(settings);

        var loaded = repo.LoadAppSettings();
        loaded.NormalizeWidgetDefaults();
        Assert.Equal(268.0, loaded.NotebooksPaneWidth);
        Assert.Equal(310.0, loaded.PagesPaneWidth);

        // Extreme values clamp cleanly
        loaded.NotebooksPaneWidth = 10.0;
        loaded.PagesPaneWidth = 9999.0;
        loaded.NormalizeWidgetDefaults();
        Assert.Equal(130.0, loaded.NotebooksPaneWidth);
        Assert.Equal(520.0, loaded.PagesPaneWidth);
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
