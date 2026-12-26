using System.Buffers.Binary;
using System.Text;
using BetterNotes.Core.Export;
using BetterNotes.Core.Import;
using BetterNotes.Core.Models;
using BetterNotes.Core.Storage;
using Xunit;

namespace BetterNotes.Core.Tests;

public class OneNoteImportTests : IDisposable
{
    private readonly string _tempRoot;

    public OneNoteImportTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"BetterNotes_OneNoteTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void IsOneNoteFile_RecognizesOneAndOnepkgExtensions()
    {
        string onePath = Path.Combine(_tempRoot, "Lectures.one");
        string pkgPath = Path.Combine(_tempRoot, "Semester.onepkg");
        string notesPath = Path.Combine(_tempRoot, "Regular.notes");
        File.WriteAllText(onePath, "stub");
        File.WriteAllText(pkgPath, "stub");
        File.WriteAllText(notesPath, "stub");

        Assert.True(OneNoteBinaryParser.IsOneNoteFile(onePath));
        Assert.True(OneNoteBinaryParser.IsOneNoteFile(pkgPath));
        Assert.False(OneNoteBinaryParser.IsOneNoteFile(notesPath));
        Assert.False(OneNoteBinaryParser.IsOneNoteFile(Path.Combine(_tempRoot, "Missing.one")));
    }

    [Fact]
    public void ParseOneSectionBytes_RejectsInvalidHeader()
    {
        byte[] garbage = new byte[2048];
        Assert.Throws<InvalidDataException>(() => OneNoteBinaryParser.ParseOneSectionBytes(garbage, "Bad"));
        Assert.Throws<InvalidDataException>(() => OneNoteBinaryParser.ParseOneSectionBytes(new byte[128], "Tiny"));
    }

    [Fact]
    public void ParseOneSectionBytes_ParsesSyntheticMsOneStorePageTextAndImage()
    {
        byte[] fakePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52];
        byte[] oneBytes = BuildSyntheticOneSection(
            pageTitle: "Linear Algebra Notes",
            bodyText: "Eigenvalues and eigenvectors satisfy A*v = lambda*v.",
            pngBytes: fakePng);

        var section = OneNoteBinaryParser.ParseOneSectionBytes(oneBytes, "Math");

        Assert.Equal("Math", section.Name);
        Assert.Single(section.Pages);

        var page = section.Pages[0];
        Assert.Equal("Linear Algebra Notes", page.Title);
        Assert.Contains(page.TextNotes, n => n.Text.Contains("Eigenvalues and eigenvectors", StringComparison.Ordinal));
        Assert.Single(page.Images);
        Assert.Equal(fakePng, page.Images[0].Bytes);
    }

    [Fact]
    public void OneNoteImportWriter_ImportAsNewNotebook_PersistsSectionsPagesSubpagesTextInkAndImages()
    {
        string dbPath = Path.Combine(_tempRoot, "index.db");
        string nbDir = Path.Combine(_tempRoot, "Notebooks");
        Directory.CreateDirectory(nbDir);
        var repo = new NotebookRepository(dbPath, nbDir);

        byte[] pngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];
        var stroke = new InkStroke
        {
            ColorArgb = 0xFF1E3A8Au,
            BaseWidth = 3.0,
            Points =
            [
                new InkPoint(10, 20, 0.5f),
                new InkPoint(80, 95, 0.6f)
            ]
        };

        var bundle = new OneNoteImportBundle
        {
            SourceFilePath = Path.Combine(_tempRoot, "Physics.onepkg"),
            Name = "Physics Notebook",
            IsNotebookPackage = true,
            EngineUsed = "Test",
            Sections =
            [
                new OneNoteImportedSection
                {
                    Name = "Mechanics",
                    ColorHex = "#2E7D32",
                    Pages =
                    [
                        new OneNoteImportedPage
                        {
                            Title = "Kinematics",
                            IndentLevel = 0,
                            Background = PaperBackground.Grid,
                            BackgroundSpacing = 28,
                            TextNotes = [new TextNote { X = 40, Y = 110, Text = "v = u + at" }],
                            Strokes = [stroke],
                            Images = [new OneNoteImportedImage { FileName = "diagram.png", Bytes = pngBytes, X = 40, Y = 200, Width = 320, Height = 180 }]
                        },
                        new OneNoteImportedPage
                        {
                            Title = "Projectile Motion",
                            IndentLevel = 1,
                            TextNotes = [new TextNote { X = 40, Y = 110, Text = "Parabolic trajectory" }]
                        }
                    ]
                }
            ]
        };

        var preview = bundle.ToPreviewNotesFileInfo();
        Assert.Equal(ExportScope.Notebook, preview.ExportScope);
        Assert.Single(preview.PreviewNotebook.Sections);
        Assert.Equal(2, preview.PreviewNotebook.Sections[0].Pages.Count);

        string outFolder = Path.Combine(_tempRoot, "ImportedOut");
        Directory.CreateDirectory(outFolder);

        var (nbId, secId, pageId, pagesImported) = OneNoteImportWriter.ImportAsNewNotebook(repo, bundle, outFolder);

        Assert.Equal(2, pagesImported);
        Assert.False(string.IsNullOrWhiteSpace(nbId));
        Assert.False(string.IsNullOrWhiteSpace(secId));
        Assert.False(string.IsNullOrWhiteSpace(pageId));

        var hierarchy = repo.LoadHierarchy();
        var importedNb = hierarchy.First(n => n.Id == nbId);
        Assert.Equal("Physics Notebook", importedNb.Name);
        Assert.Single(importedNb.Sections);
        Assert.Equal("Mechanics", importedNb.Sections[0].Name);
        Assert.Equal(2, importedNb.Sections[0].Pages.Count);
        Assert.Equal("Kinematics", importedNb.Sections[0].Pages[0].Title);
        Assert.Equal(0, importedNb.Sections[0].Pages[0].IndentLevel);
        Assert.Equal("Projectile Motion", importedNb.Sections[0].Pages[1].Title);
        Assert.Equal(1, importedNb.Sections[0].Pages[1].IndentLevel);

        var doc = repo.LoadPageDocument(pageId);
        Assert.Equal(PaperBackground.Grid, doc.Background);
        Assert.Single(doc.TextNotes);
        Assert.Equal("v = u + at", doc.TextNotes[0].Text);
        Assert.Single(doc.Strokes);
        Assert.Equal(2, doc.Strokes[0].Points.Count);
        Assert.Single(doc.Images);
        Assert.False(string.IsNullOrWhiteSpace(doc.Images[0].EmbeddedAssetId));
    }

    [Fact]
    public void OneNoteImportWriter_ImportSectionsAndPagesIntoExistingTargets_RoundTrips()
    {
        string dbPath = Path.Combine(_tempRoot, "index2.db");
        string nbDir = Path.Combine(_tempRoot, "Notebooks2");
        Directory.CreateDirectory(nbDir);
        var repo = new NotebookRepository(dbPath, nbDir);

        var existingNb = repo.CreateNotebook("Existing");
        var existingSec = repo.CreateSection(existingNb.Id, "General");

        var sectionBundle = new OneNoteImportBundle
        {
            Name = "Chemistry",
            IsNotebookPackage = false,
            Sections =
            [
                new OneNoteImportedSection
                {
                    Name = "Organic",
                    Pages =
                    [
                        new OneNoteImportedPage
                        {
                            Title = "Alkanes",
                            TextNotes = [new TextNote { X = 40, Y = 110, Text = "CnH2n+2" }]
                        }
                    ]
                }
            ]
        };

        var secRes = OneNoteImportWriter.ImportSectionsIntoNotebook(repo, sectionBundle, existingNb.Id);
        Assert.Equal(1, secRes.PagesImported);

        var pageRes = OneNoteImportWriter.ImportPagesIntoSection(repo, sectionBundle, existingSec.Id);
        Assert.Equal(1, pageRes.PagesImported);

        var reloaded = repo.LoadHierarchy().First(n => n.Id == existingNb.Id);
        Assert.Contains(reloaded.Sections, s => s.Id == secRes.SectionId && s.Name == "Organic");
        var generalSec = reloaded.Sections.First(s => s.Id == existingSec.Id);
        Assert.Contains(generalSec.Pages, p => p.Id == pageRes.PageId && p.Title == "Alkanes");
    }

    [Fact]
    public void ParseFile_RealExportedTestOne_ExtractsTitleTextAllStrokesAndSingleAlignedPdf()
    {
        string testOnePath = @"C:\Users\Daniel\Privat\VibeCodedApps\betterNotes\test.one";
        if (!File.Exists(testOnePath)) return;

        var bundle = OneNoteBinaryParser.ParseFile(testOnePath);
        Assert.Single(bundle.Sections);
        Assert.Single(bundle.Sections[0].Pages);

        var page = bundle.Sections[0].Pages[0];
        Assert.Contains("ebung9", page.Title, StringComparison.OrdinalIgnoreCase);

        // Single deduplicated native PDF with 2 exact printout page rects (zero duplicate PNG printouts!)
        Assert.Single(page.EmbeddedPdfs);
        Assert.Empty(page.Images);
        var pdf = page.EmbeddedPdfs[0];
        Assert.Equal("Uebung9.pdf", pdf.FileName);
        Assert.Equal(2, pdf.PrintoutPageRects.Count);
        Assert.InRange(pdf.PrintoutPageRects[0].X, 40.0, 56.0);
        Assert.InRange(pdf.PrintoutPageRects[0].Y, 200.0, 230.0);
        Assert.InRange(pdf.PrintoutPageRects[0].Width, 780.0, 810.0);
        Assert.InRange(pdf.PrintoutPageRects[1].Y, 1340.0, 1385.0);

        // Text box extracted at its exact canvas position with per-run rich formatting preserved!
        Assert.Single(page.TextNotes);
        Assert.Equal("This is a Test", page.TextNotes[0].Text);
        Assert.InRange(page.TextNotes[0].X, 950.0, 1030.0);
        Assert.InRange(page.TextNotes[0].Y, 310.0, 370.0);
        Assert.Single(page.TextNotes[0].Paragraphs);
        var runs = page.TextNotes[0].Paragraphs[0].Runs;
        Assert.True(runs.Count >= 2, $"Expected multiple styled runs in 'This is a Test', got {runs.Count}");
        Assert.Contains(runs, r => r.Text.Contains("a Te", StringComparison.Ordinal) && r.ColorArgb == 0xFFC00000u);

        // All live handwriting strokes decoded with exact colors & aligned coordinates!
        Assert.InRange(page.Strokes.Count, 1400, 1500);
        Assert.Contains(page.Strokes, s => s.ColorArgb == 0xFF005696u); // OneNote Blue pen
        Assert.Contains(page.Strokes, s => s.ColorArgb == 0xFFE71225u); // OneNote Red pen
        Assert.Contains(page.Strokes, s => s.ColorArgb == 0xFF000000u); // Black pen

        // Verify stroke coordinates sit right in the note region beside/over the 2-page PDF
        double minX = page.Strokes.Min(s => s.Bounds.Left);
        double maxX = page.Strokes.Max(s => s.Bounds.Right);
        double minY = page.Strokes.Min(s => s.Bounds.Top);
        double maxY = page.Strokes.Max(s => s.Bounds.Bottom);
        Assert.InRange(minX, 0.0, 1200.0);
        Assert.InRange(maxX, 800.0, 2500.0);
        Assert.InRange(minY, 150.0, 600.0);
        Assert.InRange(maxY, 2000.0, 3000.0);
    }

    [Fact]
    public void OneNoteBinaryWriter_ComputeCrc32_MatchesRealOneNoteTransactionLog()
    {
        byte[] txEntry1 = [0x10, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        Assert.Equal(0x1999EE42u, OneNoteBinaryWriter.ComputeCrc32(txEntry1));
    }

    [Fact]
    public void OneNoteBinaryWriter_RoundTripsMultiPageTextInkShapesImagesAndPdfWithoutApi()
    {
        byte[] png1 = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52, 1, 2, 3, 4];
        byte[] png2 = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52, 5, 6, 7, 8];
        byte[] fakePdf = Encoding.ASCII.GetBytes("%PDF-1.5\n1 0 obj\n<<>>\nendobj\n%%EOF\n");

        var doc1 = new PageDocument { PageId = "p1" };
        doc1.TextNotes.Add(new TextNote
        {
            X = 640,
            Y = 240,
            Width = 320,
            Height = 48,
            Text = "Exported from BetterNotes",
            FontFamily = "Calibri",
            FontSize = 16,
            ColorArgb = 0xFF1E3A8Au
        });
        doc1.Strokes.Add(new InkStroke
        {
            Tool = InkToolKind.Pen,
            ColorArgb = 0xFF005696u,
            BaseWidth = 2.4,
            Points = [new InkPoint(120, 300, 0.5f), new InkPoint(280, 360, 0.7f), new InkPoint(410, 330, 0.6f)]
        });
        doc1.Strokes.Add(new InkStroke
        {
            Tool = InkToolKind.Highlighter,
            ColorArgb = 0x77FDE047u,
            BaseWidth = 18.0,
            Points = [new InkPoint(100, 500, 0.5f), new InkPoint(420, 500, 0.5f)]
        });
        doc1.Strokes.Add(new InkStroke
        {
            Tool = InkToolKind.Pen,
            ShapeKind = CanvasShapeKind.Arrow,
            ColorArgb = 0xFFE71225u,
            BaseWidth = 2.2,
            Points = [new InkPoint(200, 600, 0.5f), new InkPoint(350, 600, 0.5f)],
            SubPaths = [[new InkPoint(335, 590, 0.5f), new InkPoint(350, 600, 0.5f), new InkPoint(335, 610, 0.5f)]]
        });
        var imgPlacement = new ImagePlacement { Id = "img1", FileName = "sketch.png", X = 900, Y = 420, Width = 300, Height = 200 };
        doc1.Images.Add(imgPlacement);
        var pdfPlacement = new PdfPlacement { Id = "pdf1", DisplayName = "Lecture1.pdf", OriginX = 48, OriginY = 216 };
        doc1.PdfPlacements.Add(pdfPlacement);

        // Page 2 with 320 strokes to stress-test CompactID rollover (>250 objects) & fragment chaining!
        var doc2 = new PageDocument { PageId = "p2" };
        doc2.TextNotes.Add(new TextNote { X = 80, Y = 140, Width = 240, Height = 40, Text = "Subpage notes" });
        for (int i = 0; i < 320; i++)
        {
            doc2.Strokes.Add(new InkStroke
            {
                Tool = InkToolKind.Pen,
                ColorArgb = 0xFF000000u,
                BaseWidth = 1.8,
                Points = [new InkPoint(50 + (i % 40) * 15, 220 + (i / 40) * 30, 0.5f), new InkPoint(62 + (i % 40) * 15, 232 + (i / 40) * 30, 0.5f)]
            });
        }

        byte[] oneBytes = OneNoteBinaryWriter.BuildOneSectionBytes(
        [
            new OneNoteExportPageInput
            {
                Title = "Physics Lecture",
                IndentLevel = 0,
                Document = doc1,
                ResolvedImages = new() { ["img1"] = png1 },
                ResolvedPdfs = new()
                {
                    ["pdf1"] = new OneNoteExportPdfData
                    {
                        FileName = "Lecture1.pdf",
                        PdfBytes = fakePdf,
                        PrintoutPages =
                        [
                            (png1, 48.0, 216.0, 793.0, 1122.0),
                            (png2, 48.0, 1362.0, 793.0, 1122.0)
                        ]
                    }
                }
            },
            new OneNoteExportPageInput
            {
                Title = "Practice Problems",
                IndentLevel = 1,
                Document = doc2
            }
        ]);

        // Verify [MS-ONESTORE] header integrity
        Assert.Equal((ulong)oneBytes.Length, BinaryPrimitives.ReadUInt64LittleEndian(oneBytes.AsSpan(0xC4, 8)));
        Assert.Equal(OneNoteBinaryParser.OneNoteSectionFileTypeGuid, new Guid(oneBytes.AsSpan(0, 16)));
        Assert.Equal(OneNoteBinaryParser.OneNoteFileFormatGuid, new Guid(oneBytes.AsSpan(48, 16)));

        // Round-trip through our own OneNoteBinaryParser!
        var parsed = OneNoteBinaryParser.ParseOneSectionBytes(oneBytes, "Exported");
        Assert.Equal(2, parsed.Pages.Count);

        var p1 = parsed.Pages[0];
        Assert.Equal("Physics Lecture", p1.Title);
        Assert.Equal(0, p1.IndentLevel);
        Assert.Contains(p1.TextNotes, n => n.Text == "Exported from BetterNotes" && Math.Abs(n.X - 640) < 2 && Math.Abs(n.Y - 240) < 2);
        Assert.Equal(4, p1.Strokes.Count); // pen + highlighter + arrow shaft + arrow head
        Assert.Contains(p1.Strokes, s => s.Tool == InkToolKind.Highlighter);
        Assert.Contains(p1.Strokes, s => s.ColorArgb == 0xFF005696u && Math.Abs(s.Points[0].X - 120) < 1.5 && Math.Abs(s.Points[0].Y - 300) < 1.5);
        Assert.Contains(p1.Strokes, s => s.ColorArgb == 0xFFE71225u);
        Assert.Single(p1.Images); // Only standalone sketch.png (printout PNGs paired cleanly with Lecture1.pdf!)
        Assert.Equal(png1, p1.Images[0].Bytes);
        Assert.Single(p1.EmbeddedPdfs);
        Assert.Equal("Lecture1.pdf", p1.EmbeddedPdfs[0].FileName);
        Assert.Equal(2, p1.EmbeddedPdfs[0].PrintoutPageRects.Count);

        var p2 = parsed.Pages[1];
        Assert.Equal("Practice Problems", p2.Title);
        Assert.Equal(1, p2.IndentLevel);
        Assert.Single(p2.TextNotes);
        Assert.Equal("Subpage notes", p2.TextNotes[0].Text);
        Assert.Equal(320, p2.Strokes.Count);

        // Strict [MS-ONESTORE] / [MS-ONE] structural audit matching real OneNote Desktop validation rules:
        AssertStrictOneNoteBinaryInvariants(oneBytes, expectLargeReadOnlyRefCount: true, expectedPageSpaces: 2);
    }

    [Fact]
    public void OneNoteBinaryWriter_EmptyPageTitleOnly_MatchesStrictOneNoteDesktopInvariants()
    {
        var emptyDoc = new PageDocument { PageId = "empty-test" };
        byte[] oneBytes = OneNoteBinaryWriter.BuildOneSectionBytes(
        [
            new OneNoteExportPageInput
            {
                Title = "Test",
                IndentLevel = 0,
                Document = emptyDoc
            }
        ]);

        var parsed = OneNoteBinaryParser.ParseOneSectionBytes(oneBytes, "TestSection");
        Assert.Single(parsed.Pages);
        Assert.Equal("Test", parsed.Pages[0].Title);
        Assert.Equal(0, parsed.Pages[0].IndentLevel);
        Assert.Empty(parsed.Pages[0].TextNotes);
        Assert.Empty(parsed.Pages[0].Strokes);
        Assert.Empty(parsed.Pages[0].Images);
        Assert.Empty(parsed.Pages[0].EmbeddedPdfs);

        AssertStrictOneNoteBinaryInvariants(oneBytes, expectLargeReadOnlyRefCount: false, expectedPageSpaces: 1, requireEmptyPageNoElementChildren: true);
    }

    private static void AssertStrictOneNoteBinaryInvariants(
        byte[] data,
        bool expectLargeReadOnlyRefCount,
        int expectedPageSpaces,
        bool requireEmptyPageNoElementChildren = false)
    {
        List<(uint Fnid, int Bt, ulong Stp, uint Cb, byte[] Body)> ReadFnl(ulong stp, uint cb)
        {
            var res = new List<(uint, int, ulong, uint, byte[])>();
            ulong curStp = stp;
            uint curCb = cb;
            while (curStp != ulong.MaxValue && curCb >= 36 && (long)curStp + curCb <= data.Length)
            {
                int off = (int)curStp;
                Assert.Equal(0xA4567AB1F5F7F4C4UL, BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(off, 8)));
                int pos = off + 16;
                int end = off + (int)curCb - 20;
                while (pos + 4 <= end)
                {
                    uint hdr = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
                    uint fnid = hdr & 0x3FFu;
                    int size = (int)((hdr >> 10) & 0x1FFFu);
                    int bt = (int)((hdr >> 27) & 0xFu);
                    if (fnid == 0) break;
                    // [MS-ONESTORE] 2.4.3: Bit 31 (Reserved) MUST ALWAYS be 1 on every FileNode (including 0x0FF ChunkTerminator)!
                    Assert.Equal(1u, (hdr >> 31) & 1u);
                    if (fnid == 0xFF || size < 4 || pos + size > end) break;
                    int p = pos + 4;
                    ulong rStp = 0;
                    uint rCb = 0;
                    if (bt is 1 or 2)
                    {
                        rStp = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(p, 8));
                        rCb = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p + 8, 4));
                        p += 12;
                    }
                    byte[] body = data[p..(pos + size)];
                    res.Add((fnid, bt, rStp, rCb, body));
                    pos += size;
                }
                curStp = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(end, 8));
                curCb = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(end + 8, 4));
            }
            return res;
        }

        // Verify HashedChunkList (fcrHashedChunkList @ Header 0x94) contains valid 0x0C2 descriptors
        ulong hclStp = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(0x94, 8));
        uint hclCb = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x9C, 4));
        Assert.NotEqual(ulong.MaxValue, hclStp);
        Assert.True(hclCb >= 36);
        var hclNodes = ReadFnl(hclStp, hclCb);
        var hashedChunkMap = new Dictionary<(ulong Stp, uint Cb), byte[]>();
        foreach (var hn in hclNodes)
        {
            Assert.Equal(0x0C2u, hn.Fnid);
            Assert.Equal(16, hn.Body.Length);
            byte[] expectedMd5 = System.Security.Cryptography.MD5.HashData(data.AsSpan((int)hn.Stp, (int)hn.Cb));
            Assert.Equal(expectedMd5, hn.Body);
            hashedChunkMap[(hn.Stp, hn.Cb)] = hn.Body;
        }

        ulong rootStp = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(0xAC, 8));
        uint rootCb = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0xB4, 4));
        var rootNodes = ReadFnl(rootStp, rootCb);

        int pageSpaceCount = 0;
        bool sawLargeReadOnlyRefCount = false;

        foreach (var rn in rootNodes.Where(n => n.Fnid == 0x008))
        {
            var osNodes = ReadFnl(rn.Stp, rn.Cb);
            foreach (var osn in osNodes.Where(n => n.Fnid == 0x010))
            {
                var revNodes = ReadFnl(osn.Stp, osn.Cb);
                // Every 0x0B0 ObjectGroupListReference MUST be followed by 0x084 ObjectInfoDependencyOverrides
                for (int i = 0; i < revNodes.Count; i++)
                {
                    if (revNodes[i].Fnid == 0x0B0)
                    {
                        Assert.True(i + 1 < revNodes.Count && revNodes[i + 1].Fnid == 0x084,
                            "ObjectGroupListReference (0x0B0) must be followed by ObjectInfoDependencyOverrides (0x084).");
                    }
                }

                var roots = revNodes.Where(n => n.Fnid == 0x05A)
                    .ToDictionary(n => BinaryPrimitives.ReadUInt32LittleEndian(n.Body.AsSpan(20, 4)),
                                  n => BinaryPrimitives.ReadUInt32LittleEndian(n.Body.AsSpan(16, 4)));

                bool isPageSpace = roots.ContainsKey(4);
                if (isPageSpace) pageSpaceCount++;

                for (int rIdx = 0; rIdx < revNodes.Count; rIdx++)
                {
                    if (revNodes[rIdx].Fnid != 0x0B0) continue;
                    var ogRef = revNodes[rIdx];
                    var depNode = revNodes[rIdx + 1];
                    var ogNodes = ReadFnl(ogRef.Stp, ogRef.Cb);
                    var declJcidsByN = new Dictionary<uint, uint>();
                    var declCRefs = new List<uint>();

                    foreach (var ogn in ogNodes)
                    {
                        if (ogn.Fnid is 0x072 or 0x073)
                        {
                            uint cRef = ogn.Fnid == 0x072
                                ? ogn.Body[8]
                                : BinaryPrimitives.ReadUInt32LittleEndian(ogn.Body.AsSpan(8, 4));
                            declCRefs.Add(cRef);
                        }
                        else if (ogn.Fnid is 0x0A4 or 0x0A5 or 0x0C4 or 0x0C5)
                        {
                            uint coid = BinaryPrimitives.ReadUInt32LittleEndian(ogn.Body.AsSpan(0, 4));
                            uint jcid = BinaryPrimitives.ReadUInt32LittleEndian(ogn.Body.AsSpan(4, 4));
                            uint cRef = ogn.Fnid is 0x0A4 or 0x0C4
                                ? ogn.Body[9]
                                : BinaryPrimitives.ReadUInt32LittleEndian(ogn.Body.AsSpan(9, 4));
                            declCRefs.Add(cRef);

                            // Never emit 0x00020001 (TOCContainer) for text styles!
                            Assert.NotEqual(0x00020001u, jcid);

                            bool isReadOnly = (jcid & 0x00100000u) != 0;
                            if (isReadOnly)
                            {
                                Assert.True(ogn.Fnid is 0x0C4 or 0x0C5,
                                    $"ReadOnly JCID 0x{jcid:X8} must use 0x0C4/0x0C5, got 0x{ogn.Fnid:X3}");
                                int md5Off = ogn.Fnid == 0x0C4 ? 10 : 13;
                                byte[] storedMd5 = ogn.Body[md5Off..(md5Off + 16)];
                                byte[] expectedMd5 = System.Security.Cryptography.MD5.HashData(data.AsSpan((int)ogn.Stp, (int)ogn.Cb));
                                Assert.Equal(expectedMd5, storedMd5);
                                Assert.True(hashedChunkMap.ContainsKey((ogn.Stp, ogn.Cb)),
                                    "Every ReadOnly (0x0C4/0x0C5) chunk must be registered in HashedChunkList (0x0C2).");
                                if (ogn.Fnid == 0x0C5) sawLargeReadOnlyRefCount = true;
                            }
                            else
                            {
                                Assert.True(ogn.Fnid is 0x0A4 or 0x0A5,
                                    $"Non-ReadOnly JCID 0x{jcid:X8} must use 0x0A4/0x0A5, got 0x{ogn.Fnid:X3}");
                            }

                            if ((coid >> 8) == 0) declJcidsByN[coid & 0xFFu] = jcid;

                            // Verify zero corrupt property IDs (0x14001C04 / 0x14001D0C) inside PropSet
                            int p = (int)ogn.Stp;
                            uint oh = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p, 4));
                            p += 4 + (int)(oh & 0xFFFFFFu) * 4;
                            if (((oh >> 31) & 1) == 0)
                            {
                                uint sh = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p, 4));
                                p += 4 + (int)(sh & 0xFFFFFFu) * 4;
                            }
                            ushort cProps = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(p, 2));
                            p += 2;
                            var propIds = new List<uint>(cProps);
                            for (int k = 0; k < cProps; k++)
                            {
                                uint pid = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p + k * 4, 4)) & 0x7FFFFFFFu;
                                Assert.NotEqual(0x14001C04u, pid);
                                Assert.NotEqual(0x14001D0Cu, pid);
                                propIds.Add(pid);
                            }

                            if (requireEmptyPageNoElementChildren && jcid == 0x0006000Bu)
                            {
                                Assert.DoesNotContain(0x24001C20u, propIds);
                                Assert.Contains(0x1C001C30u, propIds);
                            }

                            // [MS-ONE] PageMetaData (0x00020030) MUST NOT set HasVersionPages (0x08003462) when no VersionHistoryObjectSpace exists!
                            if (jcid == 0x00020030u)
                            {
                                Assert.DoesNotContain(0x08003462u, propIds);
                            }

                            // [MS-ONE] ImageNode (0x00060011) and EmbeddedFileNode (0x00060035) MUST set LanguageID (0x14001C3B)!
                            if (jcid is 0x00060011u or 0x00060035u)
                            {
                                Assert.Contains(0x14001C3Bu, propIds);
                            }
                        }
                    }

                    // Verify 0x084 ObjectInfoDependencyOverrides CRC matches exact uint32[] cRef array CRC!
                    byte[] cRefBytes = new byte[declCRefs.Count * 4];
                    for (int k = 0; k < declCRefs.Count; k++)
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(cRefBytes.AsSpan(k * 4, 4), declCRefs[k]);
                    }
                    uint expectedDepCrc = OneNoteBinaryWriter.ComputeCrc32(cRefBytes);
                    uint storedDepCrc = BinaryPrimitives.ReadUInt32LittleEndian(depNode.Body.AsSpan(8, 4));
                    Assert.Equal(expectedDepCrc, storedDepCrc);

                    if (isPageSpace)
                    {
                        // Page ObjectSpace rootRole=2 MUST be JcidPageMetaData (0x00020030), NEVER SectionMetaData!
                        Assert.Equal(0x00020030u, declJcidsByN[roots[2]]);
                        Assert.Equal(0x00060037u, declJcidsByN[roots[1]]);
                        Assert.Equal(0x00020044u, declJcidsByN[roots[4]]);
                    }
                }
            }
        }

        // Verify TransactionLogFragment: 8-byte aligned AND nextFragment in the exact last 12 bytes (fcrZero, never shifted!)
        ulong txStp = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(0xA0, 8));
        uint txCb = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0xA8, 4));
        Assert.True(txStp >= 1024 && txCb >= 28 && txStp + txCb <= (ulong)data.Length);
        Assert.Equal(0u, txCb % 8u);
        ulong txNextStp = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan((int)(txStp + txCb - 12), 8));
        uint txNextCb = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)(txStp + txCb - 4), 4));
        Assert.Equal(0UL, txNextStp);
        Assert.Equal(0u, txNextCb);

        Assert.Equal(expectedPageSpaces, pageSpaceCount);
        if (expectLargeReadOnlyRefCount)
        {
            Assert.True(sawLargeReadOnlyRefCount, "Expected 320-stroke InkToolProperties to automatically promote to 0x0C5 (LargeRefCount)!");
        }
    }

    /// <summary>
    /// Builds a minimal spec-compliant [MS-ONESTORE] / [MS-ONE] binary section containing
    /// 1 PageNode, 1 RichTextOENode, 1 ImageNode, and 1 FileDataStoreObject PNG blob.
    /// </summary>
    private static byte[] BuildSyntheticOneSection(string pageTitle, string bodyText, byte[] pngBytes)
    {
        var ms = new MemoryStream();
        ms.Write(new byte[1024]); // 1024-byte Header placeholder

        var baseGuid = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var imageBlobGuid = Guid.Parse("AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE");

        // 1. Write FileDataStoreObject at offset 1024
        ulong blobStp = (ulong)ms.Position;
        var fdsHeaderGuid = Guid.Parse("BDE316E7-2665-4511-A4C4-8D4D0B7A9EAC");
        ms.Write(fdsHeaderGuid.ToByteArray());
        WriteUInt64(ms, (ulong)pngBytes.Length);
        WriteUInt32(ms, 0);
        WriteUInt64(ms, 0);
        ms.Write(pngBytes);
        uint blobCb = (uint)((ulong)ms.Position - blobStp);
        Align4(ms);

        // 2. Write ObjectSpaceObjectPropSet for RichTextOENode (CompactID: guidIndex=0, n=2)
        ulong richTextStp = (ulong)ms.Position;
        WriteObjectPropSet(ms, oidRefs: [], props:
        [
            (0x1C001C22u, Encoding.Unicode.GetBytes(bodyText + "\0"))
        ]);
        uint richTextCb = (uint)((ulong)ms.Position - richTextStp);
        Align4(ms);

        // 3. Write ObjectSpaceObjectPropSet for ImageNode (CompactID: guidIndex=0, n=3)
        // PropPictureContainer (0x20001C3F) is type 0x08 (Single ObjectID) referencing GlobalIdTable[1] = imageBlobGuid!
        ulong imgObjStp = (ulong)ms.Position;
        WriteObjectPropSet(ms, oidRefs: [MakeCompactId(1, 1)], props:
        [
            (0x20001C3Fu, [])
        ]);
        uint imgObjCb = (uint)((ulong)ms.Position - imgObjStp);
        Align4(ms);

        // 4. Write ObjectSpaceObjectPropSet for PageNode (CompactID: guidIndex=0, n=1)
        // Children: [oid(0,2), oid(0,3)]
        ulong pageObjStp = (ulong)ms.Position;
        byte[] childCountBytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(childCountBytes, 2);
        WriteObjectPropSet(ms, oidRefs: [MakeCompactId(2, 0), MakeCompactId(3, 0)], props:
        [
            (0x1C001CF3u, Encoding.Unicode.GetBytes(pageTitle + "\0")), // PropCachedTitleString
            (0x24001C1Fu, childCountBytes) // PropElementChildNodes (array of 2 ObjectIDs)
        ]);
        uint pageObjCb = (uint)((ulong)ms.Position - pageObjStp);
        Align4(ms);

        // 5. Write single root FileNodeListFragment
        ulong fragStp = (ulong)ms.Position;
        WriteUInt64(ms, 0xA4567AB1F5F7F4C4UL); // uintMagic
        WriteUInt32(ms, 1); // FileNodeListID
        WriteUInt32(ms, 0); // nFragmentSequence

        // GlobalIdTableEntry (0x024, baseType=0): index 0 = baseGuid, index 1 = imageBlobGuid
        WriteFileNode(ms, 0x024u, baseType: 0, stp: 0, cb: 0, payload =>
        {
            WriteUInt32(payload, 0);
            payload.Write(baseGuid.ToByteArray());
        });
        WriteFileNode(ms, 0x024u, baseType: 0, stp: 0, cb: 0, payload =>
        {
            WriteUInt32(payload, 1);
            payload.Write(imageBlobGuid.ToByteArray());
        });

        // FileDataStoreObjectReference (0x094, baseType=2): ref + 16B guidRef
        WriteFileNode(ms, 0x094u, baseType: 2, stp: blobStp, cb: blobCb, payload =>
        {
            payload.Write(imageBlobGuid.ToByteArray());
        });

        // ObjectDeclaration2RefCount (0x0A4, baseType=1) for RichTextOENode
        WriteFileNode(ms, 0x0A4u, baseType: 1, stp: richTextStp, cb: richTextCb, payload =>
        {
            WriteUInt32(payload, MakeCompactId(2, 0));
            WriteUInt32(payload, 0x0006000Eu); // JcidRichTextOeNode
            payload.WriteByte(0);
        });

        // ObjectDeclaration2RefCount (0x0A4, baseType=1) for ImageNode
        WriteFileNode(ms, 0x0A4u, baseType: 1, stp: imgObjStp, cb: imgObjCb, payload =>
        {
            WriteUInt32(payload, MakeCompactId(3, 0));
            WriteUInt32(payload, 0x00060011u); // JcidImageNode
            payload.WriteByte(0);
        });

        // ObjectDeclaration2RefCount (0x0A4, baseType=1) for PageNode
        WriteFileNode(ms, 0x0A4u, baseType: 1, stp: pageObjStp, cb: pageObjCb, payload =>
        {
            WriteUInt32(payload, MakeCompactId(1, 0));
            WriteUInt32(payload, 0x0006000Bu); // JcidPageNode
            payload.WriteByte(0);
        });

        // ChunkTerminator (0x0FF)
        WriteUInt32(ms, 0x0FFu | (4u << 10));

        // nextFragment (12B: nil) + Footer (8B)
        WriteUInt64(ms, ulong.MaxValue);
        WriteUInt32(ms, 0);
        WriteUInt64(ms, 0x8BC215C38233BA4BUL);
        uint fragCb = (uint)((ulong)ms.Position - fragStp);

        byte[] result = ms.ToArray();

        // Populate [MS-ONESTORE] Header
        OneNoteBinaryParser.OneNoteSectionFileTypeGuid.ToByteArray().CopyTo(result, 0);
        OneNoteBinaryParser.OneNoteFileFormatGuid.ToByteArray().CopyTo(result, 48);
        BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(0xAC, 8), fragStp);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0xB4, 4), fragCb);

        return result;
    }

    private static uint MakeCompactId(uint n, uint guidIndex) => (n & 0xFFu) | (guidIndex << 8);

    private static void WriteFileNode(MemoryStream ms, uint fileNodeId, int baseType, ulong stp, uint cb, Action<MemoryStream> writeBody)
    {
        using var body = new MemoryStream();
        if (baseType is 1 or 2)
        {
            // stpFormat=0 (8B uncompressed), cbFormat=0 (4B uncompressed)
            WriteUInt64(body, stp);
            WriteUInt32(body, cb);
        }
        writeBody(body);

        uint totalSize = (uint)(4 + body.Length);
        uint header = (fileNodeId & 0x3FFu)
                      | ((totalSize & 0x1FFFu) << 10)
                      | ((uint)(baseType & 0xF) << 27);
        WriteUInt32(ms, header);
        body.Position = 0;
        body.CopyTo(ms);
    }

    private static void WriteObjectPropSet(MemoryStream ms, uint[] oidRefs, (uint PropId, byte[] Data)[] props)
    {
        // OIDs stream header: count + EndOfStreams(bit31) + OsidStreamNotPresent(bit30)
        uint oidHeader = (uint)oidRefs.Length | 0x80000000u | 0x40000000u;
        WriteUInt32(ms, oidHeader);
        foreach (uint c in oidRefs)
        {
            WriteUInt32(ms, c);
        }

        // PropertySet: uint16 cProperties + rgPrids[cProperties] + rgData
        WriteUInt16(ms, (ushort)props.Length);
        foreach (var (propId, _) in props)
        {
            WriteUInt32(ms, propId);
        }

        foreach (var (propId, data) in props)
        {
            byte propType = (byte)((propId >> 26) & 0x1Fu);
            if (propType == 0x07) // PrtFourBytesOfLengthFollowedByData
            {
                WriteUInt32(ms, (uint)data.Length);
                ms.Write(data);
            }
            else if (propType == 0x08 || propType == 0x09) // ObjectID / ArrayOfObjectIDs
            {
                // ObjectID / ContextID count is 4B uint (for 0x09) or 0B inline (for 0x08: wait 0x08 is single ObjectID or 4B?)
                ms.Write(data);
            }
            else
            {
                ms.Write(data);
            }
        }
    }

    [Fact]
    public void ParseOneSectionBytes_ImageSizePrefersLayoutMaxOverIntrinsicPictureSize()
    {
        // Intrinsic PictureWidth/Height = 20 x 10 half-inches (960 x 480 DIP),
        // but user resized it in OneNote to LayoutMaxWidth/Height = 8 x 4 half-inches (384 x 192 DIP).
        byte[] pngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52, 0x00, 0x00, 0x00, 0x01];
        byte[] oneBytes = BuildSyntheticImageWithLayoutSizeSection(
            pngBytes,
            picWidthHalfIn: 20f,
            picHeightHalfIn: 10f,
            layoutMaxWidthHalfIn: 8f,
            layoutMaxHeightHalfIn: 4f);

        var section = OneNoteBinaryParser.ParseOneSectionBytes(oneBytes, "ResizedImg");
        Assert.Single(section.Pages);
        Assert.Single(section.Pages[0].Images);
        var img = section.Pages[0].Images[0];
        Assert.InRange(img.Width, 383.0, 385.0);
        Assert.InRange(img.Height, 191.0, 193.0);
    }

    [Fact]
    public void ParseOneSectionBytes_SingleAxisLayoutWidth_PreservesImageAspectRatio()
    {
        // Intrinsic 20 x 10 half-in (2:1 aspect), only LayoutMaxWidth = 6 half-in (288 DIP) set -> height must be 144 DIP.
        byte[] pngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52, 0x00, 0x00, 0x00, 0x01];
        byte[] oneBytes = BuildSyntheticImageWithLayoutSizeSection(
            pngBytes,
            picWidthHalfIn: 20f,
            picHeightHalfIn: 10f,
            layoutMaxWidthHalfIn: 6f,
            layoutMaxHeightHalfIn: null);

        var section = OneNoteBinaryParser.ParseOneSectionBytes(oneBytes, "AspectImg");
        var img = Assert.Single(section.Pages[0].Images);
        Assert.InRange(img.Width, 287.0, 289.0);
        Assert.InRange(img.Height, 143.0, 145.0);
    }

    [Fact]
    public void ParseOneSectionBytes_ScaledDrawAndHoldRectangle_ImportsExactBoundsAndSharpShapeKind()
    {
        // OneNote draw-and-hold 5-point rectangle in HIMETRIC: (1000, 1000) .. (3540, 2270)
        // scaled by InkScalingX = 2.0, InkScalingY = 1.5 with OffsetFromParent = (2.0, 1.0) half-in = (96, 48) DIP
        byte[] oneBytes = BuildSyntheticInkSection(
            pointsHimetric: [(1000, 1000), (3540, 1000), (3540, 2270), (1000, 2270), (1000, 1000)],
            offsetHorizHalfIn: 2.0f,
            offsetVertHalfIn: 1.0f,
            scaleX: 2.0f,
            scaleY: 1.5f,
            widthHimetric: 50f,
            heightHimetric: 50f,
            rasterOp: 13,
            transparency: 0,
            ignorePressure: true);

        var section = OneNoteBinaryParser.ParseOneSectionBytes(oneBytes, "DrawHoldRect");
        var stroke = Assert.Single(section.Pages[0].Strokes);

        Assert.Equal(InkToolKind.Pen, stroke.Tool);
        Assert.Equal(CanvasShapeKind.Rectangle, stroke.ShapeKind);
        // Exact HIMETRIC->DIP thickness (50 * 96 / 2540 = 1.89 DIP, no 1.35x inflation!)
        Assert.InRange(stroke.BaseWidth, 1.80, 1.98);
        // Expected X range: [1000 * 96/2540 * 2 + 96 .. 3540 * 96/2540 * 2 + 96] = [171.59 .. 363.59]
        // Expected Y range: [1000 * 96/2540 * 1.5 + 48 .. 2270 * 96/2540 * 1.5 + 48] = [104.69 .. 176.69]
        Assert.InRange(stroke.Points[0].X, 170.5, 172.6);
        Assert.InRange(stroke.Points[0].Y, 103.6, 105.7);
        Assert.InRange(stroke.Points[2].X, 362.5, 364.6);
        Assert.InRange(stroke.Points[2].Y, 175.6, 177.7);
    }

    [Fact]
    public void ParseOneSectionBytes_HighlighterViaRasterOpAndTransparency_IsTranslucent35To40Percent()
    {
        // Real OneNote highlighter uses RasterOperation=9 (R2_MASKPEN) & Transparency=155 (no 0x0800340E bool!)
        byte[] oneBytes = BuildSyntheticInkSection(
            pointsHimetric: [(1000, 1000), (2000, 1010), (3000, 1000)],
            offsetHorizHalfIn: 0f,
            offsetVertHalfIn: 0f,
            scaleX: 1f,
            scaleY: 1f,
            widthHimetric: 400f,
            heightHimetric: 400f,
            rasterOp: 9,
            transparency: 155,
            ignorePressure: true);

        var section = OneNoteBinaryParser.ParseOneSectionBytes(oneBytes, "MarkerTest");
        var stroke = Assert.Single(section.Pages[0].Strokes);

        Assert.Equal(InkToolKind.Highlighter, stroke.Tool);
        byte alpha = (byte)((stroke.ColorArgb >> 24) & 0xFFu);
        // 35%..40% opacity => alpha in [89..102] (0x59..0x66)
        Assert.InRange(alpha, (byte)0x59, (byte)0x66);
    }

    [Fact]
    public void ClassifyImportedGeometricShape_DistinguishesSharpShapesFromCurvedHandwriting()
    {
        // 1. 5-point rectangle -> Rectangle
        var rect = new List<InkPoint>
        {
            new(100, 100, 0.5f), new(300, 100, 0.5f), new(300, 220, 0.5f), new(100, 220, 0.5f), new(100, 100, 0.5f)
        };
        Assert.Equal(CanvasShapeKind.Rectangle, OneNoteBinaryParser.ClassifyImportedGeometricShape(rect));

        // 2. 2-point line -> Line
        var line = new List<InkPoint> { new(50, 50, 0.5f), new(250, 150, 0.5f) };
        Assert.Equal(CanvasShapeKind.Line, OneNoteBinaryParser.ClassifyImportedGeometricShape(line));

        // 3. 4-point triangle -> Triangle
        var tri = new List<InkPoint>
        {
            new(200, 50, 0.5f), new(320, 220, 0.5f), new(80, 220, 0.5f), new(200, 50, 0.5f)
        };
        Assert.Equal(CanvasShapeKind.Triangle, OneNoteBinaryParser.ClassifyImportedGeometricShape(tri));

        // 4. Smooth curved handwriting wave ("m"/"s") -> None (keeps smooth Bezier rendering!)
        var curve = new List<InkPoint>();
        for (int i = 0; i <= 24; i++)
        {
            double x = 100 + i * 4.0;
            double y = 100 + Math.Sin(i * 0.55) * 18.0;
            curve.Add(new InkPoint(x, y, 0.5f));
        }
        Assert.Equal(CanvasShapeKind.None, OneNoteBinaryParser.ClassifyImportedGeometricShape(curve));
    }

    [Fact]
    public void ImportWriter_PdfPrintoutOffsets_PreservesTightInterPageGap()
    {
        string tempDb = Path.Combine(Path.GetTempPath(), $"bn_pdf_gap_{Guid.NewGuid():N}.notes");
        try
        {
            var repo = new NotebookRepository(tempDb);
            var nb = repo.CreateNotebook("PdfGapNb");
            var sec = repo.CreateSection(nb.Id, "Sec");

            var bundle = new OneNoteImportBundle
            {
                Name = "PdfGapTest",
                Sections =
                [
                    new OneNoteImportedSection
                    {
                        Name = "Sec",
                        Pages =
                        [
                            new OneNoteImportedPage
                            {
                                Title = "Printout Page",
                                EmbeddedPdfs =
                                [
                                    new OneNoteImportedPdf
                                    {
                                        FileName = "slides.pdf",
                                        Bytes = Encoding.ASCII.GetBytes("%PDF-1.4\n%%EOF\n"),
                                        X = 48.0,
                                        Y = 120.0,
                                        PrintoutPageRects =
                                        [
                                            (48.0, 120.0, 793.7, 1122.5),
                                            (48.0, 1254.5, 793.7, 1122.5) // exact 12.0 DIP gap
                                        ]
                                    }
                                ]
                            }
                        ]
                    }
                ]
            };

            var res = OneNoteImportWriter.ImportPagesIntoSection(
                repo,
                bundle,
                sec.Id,
                pdfPageSizesResolver: _ => [(595.0, 842.0), (595.0, 842.0)]);

            Assert.NotNull(res.PageId);
            var doc = repo.LoadPageDocument(res.PageId!);
            var pdf = Assert.Single(doc.PdfPlacements);
            Assert.Equal(2, pdf.Pages.Count);
            Assert.InRange(pdf.PageGap, 11.5, 12.5);
            Assert.InRange(pdf.Pages[0].TopOffsetWorld, 0.0, 0.1);
            Assert.InRange(pdf.Pages[1].TopOffsetWorld, 1134.0, 1135.0);
        }
        finally
        {
            try { if (File.Exists(tempDb)) File.Delete(tempDb); } catch { }
        }
    }

    private static byte[] BuildSyntheticImageWithLayoutSizeSection(
        byte[] pngBytes,
        float picWidthHalfIn,
        float picHeightHalfIn,
        float? layoutMaxWidthHalfIn,
        float? layoutMaxHeightHalfIn)
    {
        var ms = new MemoryStream();
        ms.Write(new byte[1024]);

        var baseGuid = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var imageBlobGuid = Guid.Parse("BBBBBBBB-CCCC-DDDD-EEEE-FFFFFFFFFFFF");

        ulong blobStp = (ulong)ms.Position;
        ms.Write(Guid.Parse("BDE316E7-2665-4511-A4C4-8D4D0B7A9EAC").ToByteArray());
        WriteUInt64(ms, (ulong)pngBytes.Length);
        WriteUInt32(ms, 0);
        WriteUInt64(ms, 0);
        ms.Write(pngBytes);
        uint blobCb = (uint)((ulong)ms.Position - blobStp);
        Align4(ms);

        var imgProps = new List<(uint PropId, byte[] Data)>
        {
            (0x20001C3Fu, []),
            (0x140034CDu, BitConverter.GetBytes(picWidthHalfIn)),
            (0x140034CEu, BitConverter.GetBytes(picHeightHalfIn))
        };
        if (layoutMaxWidthHalfIn is { } lw) imgProps.Add((0x14001C1Bu, BitConverter.GetBytes(lw)));
        if (layoutMaxHeightHalfIn is { } lh) imgProps.Add((0x14001C1Cu, BitConverter.GetBytes(lh)));

        ulong imgObjStp = (ulong)ms.Position;
        WriteObjectPropSet(ms, oidRefs: [MakeCompactId(1, 1)], props: imgProps.ToArray());
        uint imgObjCb = (uint)((ulong)ms.Position - imgObjStp);
        Align4(ms);

        ulong pageObjStp = (ulong)ms.Position;
        byte[] childCountBytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(childCountBytes, 1);
        WriteObjectPropSet(ms, oidRefs: [MakeCompactId(2, 0)], props:
        [
            (0x1C001CF3u, Encoding.Unicode.GetBytes("ImageSizePage\0")),
            (0x24001C20u, childCountBytes)
        ]);
        uint pageObjCb = (uint)((ulong)ms.Position - pageObjStp);
        Align4(ms);

        ulong fragStp = (ulong)ms.Position;
        WriteUInt64(ms, 0xA4567AB1F5F7F4C4UL);
        WriteUInt32(ms, 1);
        WriteUInt32(ms, 0);
        WriteFileNode(ms, 0x024u, 0, 0, 0, p => { WriteUInt32(p, 0); p.Write(baseGuid.ToByteArray()); });
        WriteFileNode(ms, 0x024u, 0, 0, 0, p => { WriteUInt32(p, 1); p.Write(imageBlobGuid.ToByteArray()); });
        WriteFileNode(ms, 0x094u, 2, blobStp, blobCb, p => p.Write(imageBlobGuid.ToByteArray()));
        WriteFileNode(ms, 0x0A4u, 1, imgObjStp, imgObjCb, p => { WriteUInt32(p, MakeCompactId(2, 0)); WriteUInt32(p, 0x00060011u); p.WriteByte(0); });
        WriteFileNode(ms, 0x0A4u, 1, pageObjStp, pageObjCb, p => { WriteUInt32(p, MakeCompactId(1, 0)); WriteUInt32(p, 0x0006000Bu); p.WriteByte(0); });
        WriteUInt32(ms, 0x0FFu | (4u << 10));
        WriteUInt64(ms, ulong.MaxValue);
        WriteUInt32(ms, 0);
        WriteUInt64(ms, 0x8BC215C38233BA4BUL);
        uint fragCb = (uint)((ulong)ms.Position - fragStp);

        byte[] result = ms.ToArray();
        OneNoteBinaryParser.OneNoteSectionFileTypeGuid.ToByteArray().CopyTo(result, 0);
        OneNoteBinaryParser.OneNoteFileFormatGuid.ToByteArray().CopyTo(result, 48);
        BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(0xAC, 8), fragStp);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0xB4, 4), fragCb);
        return result;
    }

    private static byte[] BuildSyntheticInkSection(
        IReadOnlyList<(long X, long Y)> pointsHimetric,
        float offsetHorizHalfIn,
        float offsetVertHalfIn,
        float scaleX,
        float scaleY,
        float widthHimetric,
        float heightHimetric,
        byte rasterOp,
        byte transparency,
        bool ignorePressure)
    {
        var ms = new MemoryStream();
        ms.Write(new byte[1024]);
        var baseGuid = Guid.Parse("22222222-3333-4444-5555-666666666666");

        // Build 2-channel (X, Y) InkPath varint stream
        using var pathMs = new MemoryStream();
        static void WriteVarInt(Stream s, ulong v)
        {
            do
            {
                byte b = (byte)(v & 0x7Fu);
                v >>= 7;
                if (v != 0) b |= 0x80;
                s.WriteByte(b);
            } while (v != 0);
        }
        static ulong EncSigned(long v) => v < 0 ? (((ulong)(-v) << 1) | 1UL) : ((ulong)v << 1);

        WriteVarInt(pathMs, (ulong)(pointsHimetric.Count * 2) << 1);
        long prevX = 0;
        foreach (var pt in pointsHimetric) { WriteVarInt(pathMs, EncSigned(pt.X - prevX)); prevX = pt.X; }
        long prevY = 0;
        foreach (var pt in pointsHimetric) { WriteVarInt(pathMs, EncSigned(pt.Y - prevY)); prevY = pt.Y; }
        byte[] pathBytes = pathMs.ToArray();

        // 1. InkToolProperties (n=5, JCID 0x00120048)
        ulong toolStp = (ulong)ms.Position;
        var toolProps = new List<(uint PropId, byte[] Data)>
        {
            (0x1400340Cu, BitConverter.GetBytes(widthHimetric)),
            (0x1400340Du, BitConverter.GetBytes(heightHimetric)),
            (0x1400340Fu, BitConverter.GetBytes(0x0000FFFFu)), // yellow COLORREF
            (0x0C003413u, [rasterOp]),
            (0x0C003414u, [transparency]),
            (ignorePressure ? (0x08003411u | 0x80000000u) : 0x08003411u, [])
        };
        WriteObjectPropSet(ms, oidRefs: [], props: toolProps.ToArray());
        uint toolCb = (uint)((ulong)ms.Position - toolStp);
        Align4(ms);

        // 2. InkStrokeNode (n=4, JCID 0x00020047)
        ulong strokeStp = (ulong)ms.Position;
        WriteObjectPropSet(ms, oidRefs: [MakeCompactId(5, 0)], props:
        [
            (0x1C00340Bu, pathBytes),
            (0x20003409u, [])
        ]);
        uint strokeCb = (uint)((ulong)ms.Position - strokeStp);
        Align4(ms);

        // 3. InkDataNode (n=3, JCID 0x0002003B)
        ulong dataStp = (ulong)ms.Position;
        byte[] oneCount = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(oneCount, 1);
        WriteObjectPropSet(ms, oidRefs: [MakeCompactId(4, 0)], props: [(0x24003416u, oneCount)]);
        uint dataCb = (uint)((ulong)ms.Position - dataStp);
        Align4(ms);

        // 4. InkContainer (n=2, JCID 0x00060014)
        ulong containerStp = (ulong)ms.Position;
        WriteObjectPropSet(ms, oidRefs: [MakeCompactId(3, 0)], props:
        [
            (0x14001C14u, BitConverter.GetBytes(offsetHorizHalfIn)),
            (0x14001C15u, BitConverter.GetBytes(offsetVertHalfIn)),
            (0x14001C46u, BitConverter.GetBytes(scaleX)),
            (0x14001C47u, BitConverter.GetBytes(scaleY)),
            (0x20003415u, [])
        ]);
        uint containerCb = (uint)((ulong)ms.Position - containerStp);
        Align4(ms);

        // 5. PageNode (n=1, JCID 0x0006000B)
        ulong pageStp = (ulong)ms.Position;
        WriteObjectPropSet(ms, oidRefs: [MakeCompactId(2, 0)], props:
        [
            (0x1C001CF3u, Encoding.Unicode.GetBytes("InkTestPage\0")),
            (0x24001C20u, oneCount)
        ]);
        uint pageCb = (uint)((ulong)ms.Position - pageStp);
        Align4(ms);

        ulong fragStp = (ulong)ms.Position;
        WriteUInt64(ms, 0xA4567AB1F5F7F4C4UL);
        WriteUInt32(ms, 1);
        WriteUInt32(ms, 0);
        WriteFileNode(ms, 0x024u, 0, 0, 0, p => { WriteUInt32(p, 0); p.Write(baseGuid.ToByteArray()); });
        WriteFileNode(ms, 0x0A4u, 1, toolStp, toolCb, p => { WriteUInt32(p, MakeCompactId(5, 0)); WriteUInt32(p, 0x00120048u); p.WriteByte(0); });
        WriteFileNode(ms, 0x0A4u, 1, strokeStp, strokeCb, p => { WriteUInt32(p, MakeCompactId(4, 0)); WriteUInt32(p, 0x00020047u); p.WriteByte(0); });
        WriteFileNode(ms, 0x0A4u, 1, dataStp, dataCb, p => { WriteUInt32(p, MakeCompactId(3, 0)); WriteUInt32(p, 0x0002003Bu); p.WriteByte(0); });
        WriteFileNode(ms, 0x0A4u, 1, containerStp, containerCb, p => { WriteUInt32(p, MakeCompactId(2, 0)); WriteUInt32(p, 0x00060014u); p.WriteByte(0); });
        WriteFileNode(ms, 0x0A4u, 1, pageStp, pageCb, p => { WriteUInt32(p, MakeCompactId(1, 0)); WriteUInt32(p, 0x0006000Bu); p.WriteByte(0); });
        WriteUInt32(ms, 0x0FFu | (4u << 10));
        WriteUInt64(ms, ulong.MaxValue);
        WriteUInt32(ms, 0);
        WriteUInt64(ms, 0x8BC215C38233BA4BUL);
        uint fragCb = (uint)((ulong)ms.Position - fragStp);

        byte[] result = ms.ToArray();
        OneNoteBinaryParser.OneNoteSectionFileTypeGuid.ToByteArray().CopyTo(result, 0);
        OneNoteBinaryParser.OneNoteFileFormatGuid.ToByteArray().CopyTo(result, 48);
        BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(0xAC, 8), fragStp);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0xB4, 4), fragCb);
        return result;
    }

    [Fact]
    public void WriteOneSectionBytes_UnicodeText_IsNullTerminatedAndRoundTrips()
    {
        var doc = new PageDocument();
        doc.TextNotes.Add(new TextNote
        {
            X = 60,
            Y = 120,
            Width = 300,
            Height = 50,
            Text = "Übung ÄÖÜ ß"
        });

        byte[] bytes = OneNoteBinaryWriter.BuildOneSectionBytes(
        [
            new OneNoteExportPageInput
            {
                Title = "Übung 1",
                Document = doc
            }
        ]);

        AssertStrictOneNoteBinaryInvariants(bytes, expectLargeReadOnlyRefCount: false, expectedPageSpaces: 1);

        // Verify the UTF-16LE bytes for "Übung ÄÖÜ ß\0" exist null-terminated inside the section
        byte[] expectedNullTerm = Encoding.Unicode.GetBytes("Übung ÄÖÜ ß\0");
        Assert.True(bytes.AsSpan().IndexOf(expectedNullTerm) >= 0,
            "RichEditTextUnicode (0x1C001C22) MUST be null-terminated per [MS-ONE] 2.2.5/2.2.9 WzInAtom.");

        var parsed = OneNoteBinaryParser.ParseOneSectionBytes(bytes, "UnicodeSection");
        var page = Assert.Single(parsed.Pages);
        Assert.Equal("Übung 1", page.Title);
        var note = Assert.Single(page.TextNotes);
        Assert.Equal("Übung ÄÖÜ ß", note.Text);
    }

    [Theory]
    [InlineData("#9BBCE8")] // OneNote pastel blue
    [InlineData("#B0D99B")] // OneNote pastel green
    [InlineData("#C0A9DE")] // OneNote pastel purple
    [InlineData("#F7E38D")] // OneNote pastel yellow
    [InlineData("#EE9A9A")] // OneNote pastel coral/red
    [InlineData("#E6A9C5")] // OneNote pastel pink/magenta
    [InlineData("#A1DCE6")] // OneNote pastel teal
    public void NormalizeImportedSectionColor_EnrichesOneNotePastelsIntoVividTabColors(string pastelHex)
    {
        string normalized = OneNoteImportWriter.NormalizeImportedSectionColor(pastelHex);
        Assert.StartsWith("#", normalized);
        Assert.Equal(7, normalized.Length);

        byte r = Convert.ToByte(normalized.Substring(1, 2), 16);
        byte g = Convert.ToByte(normalized.Substring(3, 2), 16);
        byte b = Convert.ToByte(normalized.Substring(5, 2), 16);

        double max = Math.Max(r, Math.Max(g, b)) / 255.0;
        double min = Math.Min(r, Math.Min(g, b)) / 255.0;
        double lum = (max + min) * 0.5;
        double sat = (max - min) < 1e-6 ? 0 : (lum > 0.5 ? (max - min) / (2.0 - max - min) : (max - min) / (max + min));

        // Must no longer be washed-out pastel: rich lightness [0.34..0.52] and vivid saturation >= 0.50
        Assert.InRange(lum, 0.34, 0.52);
        Assert.True(sat >= 0.50, $"Expected vivid saturation for {pastelHex} -> {normalized}, got S={sat:F2}");
    }

    [Fact]
    public void NormalizeImportedSectionColor_LeavesAlreadyVividColorsExact()
    {
        Assert.Equal("#6B3FA0", OneNoteImportWriter.NormalizeImportedSectionColor("#6B3FA0"));
        Assert.Equal("#2E7D32", OneNoteImportWriter.NormalizeImportedSectionColor("#2E7D32"));
        Assert.Equal("#9E1B24", OneNoteImportWriter.NormalizeImportedSectionColor("#9E1B24"));
    }

    [Fact]
    public void OneNoteBinaryParser_PreservesExactPageOrderAndThreeLevelHierarchy()
    {
        var pages = new List<OneNoteExportPageInput>
        {
            new() { Title = "Chapter 1", IndentLevel = 0, Document = new PageDocument { PageId = "c1" } },
            new() { Title = "Section 1.1", IndentLevel = 1, Document = new PageDocument { PageId = "c11" } },
            new() { Title = "Detail 1.1.1", IndentLevel = 2, Document = new PageDocument { PageId = "c111" } },
            new() { Title = "Section 1.2", IndentLevel = 1, Document = new PageDocument { PageId = "c12" } },
            new() { Title = "Chapter 2", IndentLevel = 0, Document = new PageDocument { PageId = "c2" } },
            new() { Title = "Section 2.1", IndentLevel = 1, Document = new PageDocument { PageId = "c21" } }
        };

        byte[] oneBytes = OneNoteBinaryWriter.BuildOneSectionBytes(pages, sectionColorHex: "#3B82F6");
        var parsed = OneNoteBinaryParser.ParseOneSectionBytes(oneBytes, "HierarchyTest");

        Assert.Equal(6, parsed.Pages.Count);
        Assert.Equal(
            new[] { ("Chapter 1", 0), ("Section 1.1", 1), ("Detail 1.1.1", 2), ("Section 1.2", 1), ("Chapter 2", 0), ("Section 2.1", 1) },
            parsed.Pages.Select(p => (p.Title, p.IndentLevel)).ToArray());
    }

    private static void Align4(MemoryStream ms)
    {
        while (ms.Position % 4 != 0) ms.WriteByte(0);
    }

    private static void WriteUInt16(MemoryStream ms, ushort val)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, val);
        ms.Write(b);
    }

    private static void WriteUInt32(MemoryStream ms, uint val)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, val);
        ms.Write(b);
    }

    private static void WriteUInt64(MemoryStream ms, ulong val)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(b, val);
        ms.Write(b);
    }
}
