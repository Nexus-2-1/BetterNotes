using System.Diagnostics;
using System.Text;
using BetterNotes.Core.Canvas;
using BetterNotes.Core.Export;
using BetterNotes.Core.Import;
using BetterNotes.Core.Models;
using BetterNotes.Core.Storage;
using Xunit;

namespace BetterNotes.Core.Tests;

public class Release029FeatureTests
{
    [Fact]
    public void WriteOnePkgFile_MultiSectionNotebook_RoundTripsAllSectionsAndContainsValidOneToc2()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"bn_onepkg_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string pkgPath = Path.Combine(tempDir, "StudyNotebook.onepkg");
        string extractDir = Path.Combine(tempDir, "extracted");

        try
        {
            var doc1 = new PageDocument
            {
                PageId = "p1",
                TextNotes =
                [
                    new TextNote { X = 48, Y = 96, Width = 300, Height = 40, Text = "Linear Algebra Summary" }
                ],
                Strokes =
                [
                    new InkStroke
                    {
                        Tool = InkToolKind.Pen,
                        ColorArgb = 0xFF1D4ED8,
                        BaseWidth = 2.4,
                        Points = [new(60, 180, 0.5f), new(180, 210, 0.6f), new(260, 175, 0.5f)]
                    }
                ]
            };

            var doc2 = new PageDocument
            {
                PageId = "p2",
                TextNotes =
                [
                    new TextNote { X = 48, Y = 96, Width = 320, Height = 40, Text = "Thermodynamics Notes" }
                ]
            };

            var sections = new List<OneNoteExportSectionInput>
            {
                new()
                {
                    Name = "Zebra Math",
                    ColorHex = "#3B82F6",
                    Pages =
                    [
                        new OneNoteExportPageInput { Title = "Lecture 1", Document = doc1 }
                    ]
                },
                new()
                {
                    Name = "Alpha Physics",
                    ColorHex = "#10B981",
                    Pages =
                    [
                        new OneNoteExportPageInput { Title = "Entropy", Document = doc2 }
                    ]
                }
            };

            OneNoteBinaryWriter.WriteOnePkgFile(pkgPath, sections, notebookColorHex: "#7C3AED");

            Assert.True(File.Exists(pkgPath));
            byte[] cabHeader = File.ReadAllBytes(pkgPath);
            Assert.True(cabHeader.Length > 100);
            // Microsoft CAB signature "MSCF"
            Assert.Equal((byte)'M', cabHeader[0]);
            Assert.Equal((byte)'S', cabHeader[1]);
            Assert.Equal((byte)'C', cabHeader[2]);
            Assert.Equal((byte)'F', cabHeader[3]);

            // Verify CAB extracts both .one section files cleanly
            Directory.CreateDirectory(extractDir);
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "expand.exe"),
                Arguments = $"\"{pkgPath}\" -F:* \"{extractDir}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using (var p = Process.Start(psi)!)
            {
                Assert.True(p.WaitForExit(30_000));
            }

            Assert.True(File.Exists(Path.Combine(extractDir, "Zebra Math.one")));
            Assert.True(File.Exists(Path.Combine(extractDir, "Alpha Physics.one")));

            // Round-trip parse via OneNoteBinaryParser.ParseFile
            var imported = OneNoteBinaryParser.ParseFile(pkgPath);
            Assert.True(imported.IsNotebookPackage);
            Assert.Equal(2, imported.Sections.Count);
            Assert.Contains(imported.Sections, s => s.Name == "Zebra Math" && s.Pages.Any(pg => pg.Title == "Lecture 1" && pg.Strokes.Count == 1));
            Assert.Contains(imported.Sections, s => s.Name == "Alpha Physics" && s.Pages.Any(pg => pg.Title == "Entropy"));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("diagram.png", DroppedFileKind.Image)]
    [InlineData("photo.JPG", DroppedFileKind.Image)]
    [InlineData("scan.jpeg", DroppedFileKind.Image)]
    [InlineData("icon.bmp", DroppedFileKind.Image)]
    [InlineData("anim.gif", DroppedFileKind.Image)]
    [InlineData("sheet.webp", DroppedFileKind.Image)]
    [InlineData("fax.tif", DroppedFileKind.Image)]
    [InlineData("highres.TIFF", DroppedFileKind.Image)]
    [InlineData("lecture.pdf", DroppedFileKind.Pdf)]
    [InlineData("section.one", DroppedFileKind.OneNote)]
    [InlineData("notebook.ONEPKG", DroppedFileKind.OneNote)]
    [InlineData("mystudy.notes", DroppedFileKind.BetterNotes)]
    [InlineData("readme.txt", DroppedFileKind.Unsupported)]
    [InlineData("", DroppedFileKind.Unsupported)]
    [InlineData(null, DroppedFileKind.Unsupported)]
    public void DropFileClassifier_ClassifiesAllSupportedTypes(string? path, DroppedFileKind expected)
    {
        Assert.Equal(expected, DropFileClassifier.Classify(path));
        Assert.Equal(expected != DroppedFileKind.Unsupported, DropFileClassifier.IsSupported(path));
    }

    [Fact]
    public void ViewportCamera_HorizontalWheelPanDelta_MovesViewportInNaturalDirection()
    {
        var cam = new ViewportCamera();
        Assert.Equal(0.0, cam.PanX);

        // Positive WM_MOUSEHWHEEL (+120 = tilt/scroll right) -> negative pan delta -> viewport moves right (higher WorldX)
        double rightDx = ViewportCamera.ComputeHorizontalWheelPanDelta(120);
        Assert.True(rightDx < 0);
        cam.PanByScreenDelta(rightDx, 0);
        Assert.True(cam.PanX < 0);
        Assert.True(cam.GetVisibleWorldRect(800, 600).Left > 0);

        // Negative WM_MOUSEHWHEEL (-120 = tilt/scroll left) -> positive pan delta -> viewport returns left toward 0
        double leftDx = ViewportCamera.ComputeHorizontalWheelPanDelta(-120);
        Assert.True(leftDx > 0);
        cam.PanByScreenDelta(leftDx, 0);
        Assert.Equal(0.0, cam.PanX, precision: 6);
    }

    [Fact]
    public void AppSettings_IndependentStopwatchAndTodoDefaultSizes_PersistAcrossReload()
    {
        string tempDb = Path.Combine(Path.GetTempPath(), $"bn_settings_{Guid.NewGuid():N}.db");
        string tempNb = Path.Combine(Path.GetTempPath(), $"bn_settings_nb_{Guid.NewGuid():N}");
        try
        {
            var repo = new NotebookRepository(tempDb, tempNb);
            var settings = repo.LoadAppSettings();
            settings.DefaultTodoWidth = 410.0;
            settings.DefaultTodoHeight = 365.0;
            settings.DefaultTodoContentScale = 0.42;
            settings.DefaultStopwatchWidth = 340.0;
            settings.DefaultStopwatchHeight = 190.0;
            settings.DefaultStopwatchContentScale = 1.25;
            repo.SaveAppSettings(settings);

            var reloaded = repo.LoadAppSettings();
            reloaded.NormalizeWidgetDefaults();

            Assert.Equal(410.0, reloaded.DefaultTodoWidth, precision: 3);
            Assert.Equal(365.0, reloaded.DefaultTodoHeight, precision: 3);
            Assert.Equal(0.42, reloaded.DefaultTodoContentScale, precision: 3);
            Assert.Equal(340.0, reloaded.DefaultStopwatchWidth, precision: 3);
            Assert.Equal(190.0, reloaded.DefaultStopwatchHeight, precision: 3);
            Assert.Equal(1.25, reloaded.DefaultStopwatchContentScale, precision: 3);

            // Clamping invalid/extreme values
            reloaded.DefaultTodoContentScale = 0.10;
            reloaded.DefaultStopwatchWidth = 50.0;
            reloaded.NormalizeWidgetDefaults();
            Assert.Equal(0.25, reloaded.DefaultTodoContentScale, precision: 3);
            Assert.Equal(180.0, reloaded.DefaultStopwatchWidth, precision: 3);
        }
        finally
        {
            try { File.Delete(tempDb); } catch { }
            try { Directory.Delete(tempNb, recursive: true); } catch { }
        }
    }
}
