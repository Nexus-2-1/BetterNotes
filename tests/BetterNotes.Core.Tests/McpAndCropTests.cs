using System.Text.Json.Nodes;
using BetterNotes.Core.History;
using BetterNotes.Core.Mcp;
using BetterNotes.Core.Models;
using BetterNotes.Core.Storage;
using Xunit;

namespace BetterNotes.Core.Tests;

public class McpAndCropTests
{
    [Fact]
    public void CropImageAction_AppliesAndUndoesNonDestructiveCrop()
    {
        var img = new ImagePlacement
        {
            X = 100,
            Y = 80,
            Width = 400,
            Height = 200,
            OriginalWidth = 800,
            OriginalHeight = 400
        };
        Assert.False(img.HasCrop);

        var history = new UndoRedoManager();
        history.Execute(new CropImageAction(
            img,
            100, 80, 400, 200, 0.0, 0.0, 1.0, 1.0,
            150, 100, 200, 100, 0.125, 0.10, 0.625, 0.60));

        Assert.True(img.HasCrop);
        Assert.Equal(150, img.X);
        Assert.Equal(100, img.Y);
        Assert.Equal(200, img.Width);
        Assert.Equal(100, img.Height);
        Assert.Equal(0.125, img.CropLeft);
        Assert.Equal(0.625, img.CropRight);

        history.Undo();
        Assert.False(img.HasCrop);
        Assert.Equal(100, img.X);
        Assert.Equal(400, img.Width);
        Assert.Equal(0.0, img.CropLeft);
        Assert.Equal(1.0, img.CropRight);
    }

    [Fact]
    public void McpServer_InitializeListAndCallAllCoreTools_EndToEnd()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "BetterNotes_McpTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var repo = new NotebookRepository(
                Path.Combine(tempDir, "betternotes.db"),
                Path.Combine(tempDir, "Notebooks"),
                enableMultiUserSync: false);
            var nb = repo.CreateNotebook("Physics");

            var mutatedPages = new List<string?>();
            var server = new BetterNotesMcpServer(repo, p => mutatedPages.Add(p), "1.3.0");

            // 1. Initialize
            string? initResp = server.HandleJsonRpcMessage("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05"}}""");
            Assert.NotNull(initResp);
            var initJson = JsonNode.Parse(initResp!)!.AsObject();
            Assert.Equal("betternotes", initJson["result"]!["serverInfo"]!["name"]!.GetValue<string>());

            // 2. Notification produces no response
            Assert.Null(server.HandleJsonRpcMessage("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""));

            // 3. tools/list returns all 16 tools
            var listJson = JsonNode.Parse(server.HandleJsonRpcMessage("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""")!)!.AsObject();
            Assert.Equal(16, listJson["result"]!["tools"]!.AsArray().Count);

            // 4. list_notebooks
            var nbsPayload = CallTool(server, "list_notebooks", new JsonObject());
            Assert.Equal(1, nbsPayload["total"]!.GetValue<int>());
            Assert.Equal(nb.Id, nbsPayload["notebooks"]![0]!["id"]!.GetValue<string>());

            // 5. create_section
            var secPayload = CallTool(server, "create_section", new JsonObject
            {
                ["notebookId"] = nb.Id,
                ["name"] = "Quantum"
            });
            string secId = secPayload["id"]!.GetValue<string>();
            Assert.Equal("Quantum", secPayload["name"]!.GetValue<string>());

            // 6. create_page with initialText
            var pagePayload = CallTool(server, "create_page", new JsonObject
            {
                ["sectionId"] = secId,
                ["title"] = "Wave Function",
                ["initialText"] = "Schrodinger equation overview"
            });
            string pageId = pagePayload["id"]!.GetValue<string>();

            // 7. add_text_note, add_equation, add_todo_list, toggle_todo_item, rename_page
            CallTool(server, "add_text_note", new JsonObject { ["pageId"] = pageId, ["text"] = "Probability density is |psi|^2" });
            CallTool(server, "add_equation", new JsonObject { ["pageId"] = pageId, ["latex"] = @"i\hbar \frac{\partial \psi}{\partial t} = \hat{H}\psi" });
            var todoPayload = CallTool(server, "add_todo_list", new JsonObject
            {
                ["pageId"] = pageId,
                ["title"] = "Study Tasks",
                ["items"] = new JsonArray("Derive particle in a box", "Solve harmonic oscillator")
            });
            string firstTodoItemId = todoPayload["items"]![0]!["id"]!.GetValue<string>();

            var toggled = CallTool(server, "toggle_todo_item", new JsonObject
            {
                ["pageId"] = pageId,
                ["itemId"] = firstTodoItemId,
                ["done"] = true
            });
            Assert.True(toggled["isDone"]!.GetValue<bool>());

            CallTool(server, "rename_page", new JsonObject { ["pageId"] = pageId, ["title"] = "Wave Function Notes" });

            // 8. get_page reads all added items back
            var gotPage = CallTool(server, "get_page", new JsonObject { ["pageId"] = pageId });
            Assert.Equal("Wave Function Notes", gotPage["title"]!.GetValue<string>());
            Assert.Equal(2, gotPage["textNotes"]!.AsArray().Count);
            Assert.Single(gotPage["equations"]!.AsArray());
            Assert.Single(gotPage["todoLists"]!.AsArray());
            Assert.True(gotPage["todoLists"]![0]!["items"]![0]!["isDone"]!.GetValue<bool>());

            // 9. search_notes finds matches across text, equations, and todos
            var searchText = CallTool(server, "search_notes", new JsonObject { ["query"] = "harmonic oscillator" });
            Assert.Equal(1, searchText["total"]!.GetValue<int>());
            Assert.Equal(pageId, searchText["results"]![0]!["pageId"]!.GetValue<string>());

            // 10. export_notes (.notes format works natively even without IMcpAppHost)
            string exportedNotesPath = Path.Combine(tempDir, "out", "physics_export.notes");
            var exportNotesRes = CallTool(server, "export_notes", new JsonObject
            {
                ["format"] = "notes",
                ["scope"] = "notebook",
                ["notebookId"] = nb.Id,
                ["outputPath"] = exportedNotesPath,
                ["title"] = "Physics Export"
            });
            Assert.True(File.Exists(exportedNotesPath));
            Assert.Equal("notes", exportNotesRes["format"]!.GetValue<string>());
            Assert.Equal(1, exportNotesRes["notePagesExported"]!.GetValue<int>());

            Assert.NotEmpty(mutatedPages);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void McpServer_HostTools_ExportInsertPdfReadPdfAndHandwriting_DelegateAllOptionsCleanly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "BetterNotes_McpHostTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var repo = new NotebookRepository(
                Path.Combine(tempDir, "betternotes.db"),
                Path.Combine(tempDir, "Notebooks"),
                enableMultiUserSync: false);
            var nb = repo.CreateNotebook("Math");
            var sec = repo.CreateSection(nb.Id, "Calculus");
            var page = repo.CreatePage(sec.Id, "Integrals");

            string dummyPdf = Path.Combine(tempDir, "lecture.pdf");
            File.WriteAllText(dummyPdf, "%PDF-1.4\n");

            var fakeHost = new FakeMcpAppHost();
            var server = new BetterNotesMcpServer(repo, null, "1.3.0", fakeHost);

            // 1. export_notes with PDF + selective pageIds + custom title/accent/TOC=false
            var expRes = CallTool(server, "export_notes", new JsonObject
            {
                ["format"] = "pdf",
                ["scope"] = "notebook",
                ["notebookId"] = nb.Id,
                ["pageIds"] = new JsonArray(page.Id),
                ["outputPath"] = Path.Combine(tempDir, "calculus_out"),
                ["title"] = "Custom Calculus PDF",
                ["accentColorHex"] = "#16A34A",
                ["includeTableOfContents"] = false
            });
            Assert.NotNull(fakeHost.LastExportRequest);
            Assert.Equal(ExportFormat.Pdf, fakeHost.LastExportRequest!.Format);
            Assert.Equal(ExportScope.Notebook, fakeHost.LastExportRequest.Scope);
            Assert.Equal("Custom Calculus PDF", fakeHost.LastExportRequest.Title);
            Assert.Equal("#16A34A", fakeHost.LastExportRequest.AccentColorHex);
            Assert.False(fakeHost.LastExportRequest.IncludeTableOfContents);
            Assert.EndsWith(".pdf", fakeHost.LastExportOutputPath!, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(2, expRes["totalPdfPages"]!.GetValue<int>());

            // 2. export_notes with onepkg for notebook
            CallTool(server, "export_notes", new JsonObject
            {
                ["format"] = "onepkg",
                ["scope"] = "notebook",
                ["notebookId"] = nb.Id,
                ["outputPath"] = Path.Combine(tempDir, "math_backup")
            });
            Assert.True(fakeHost.LastForceOnePkg);
            Assert.EndsWith(".onepkg", fakeHost.LastExportOutputPath!, StringComparison.OrdinalIgnoreCase);

            // 3. insert_pdf
            var insRes = CallTool(server, "insert_pdf", new JsonObject
            {
                ["pageId"] = page.Id,
                ["filePath"] = dummyPdf,
                ["scale"] = 1.25,
                ["updatePageTitle"] = true
            });
            Assert.Equal(page.Id, fakeHost.LastInsertPageId);
            Assert.Equal(1.25, fakeHost.LastInsertScale);
            Assert.True(fakeHost.LastUpdatePageTitle);
            Assert.Equal(3, insRes["pageCount"]!.GetValue<int>());

            // 4. read_pdf_text
            var pdfTxt = CallTool(server, "read_pdf_text", new JsonObject
            {
                ["pageId"] = page.Id,
                ["startPage"] = 1,
                ["endPage"] = 2
            });
            Assert.Equal(1, pdfTxt["pdfCount"]!.GetValue<int>());
            Assert.Equal("Fundamental theorem of calculus", pdfTxt["pdfs"]![0]!["pages"]![0]!["text"]!.GetValue<string>());

            // 5. read_handwriting
            var hw = CallTool(server, "read_handwriting", new JsonObject
            {
                ["pageId"] = page.Id,
                ["includeWordPositions"] = true,
                ["includeImageOcr"] = true
            });
            Assert.Equal("Hello handwritten notes", hw["fullText"]!.GetValue<string>());
            Assert.Single(hw["words"]!.AsArray());
            Assert.Single(hw["imageOcr"]!.AsArray());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class FakeMcpAppHost : IMcpAppHost
    {
        public ExportRequest? LastExportRequest { get; private set; }
        public string? LastExportOutputPath { get; private set; }
        public bool LastForceOnePkg { get; private set; }
        public string? LastInsertPageId { get; private set; }
        public double LastInsertScale { get; private set; }
        public bool LastUpdatePageTitle { get; private set; }

        public McpExportResult Export(ExportRequest request, string outputPath, bool forceOnePkg)
        {
            LastExportRequest = request;
            LastExportOutputPath = outputPath;
            LastForceOnePkg = forceOnePkg;
            return new McpExportResult(outputPath, request.Format.ToString().ToLowerInvariant(), request.Scope.ToString().ToLowerInvariant(), request.TotalSelectedPages, 2, 1, request.Title, request.IncludeTableOfContents);
        }

        public McpInsertPdfResult InsertPdf(string pageId, string pdfFilePath, double? originX, double? originY, double scale, double pageGap, string? displayName, bool updatePageTitle)
        {
            LastInsertPageId = pageId;
            LastInsertScale = scale;
            LastUpdatePageTitle = updatePageTitle;
            return new McpInsertPdfResult("pdf-1", pageId, displayName ?? Path.GetFileName(pdfFilePath), "sha256-abc", 3, originX ?? 40, originY ?? 92, scale);
        }

        public List<McpPdfDocumentText> ReadPdfText(string pageId, string? placementId, int startPage, int? endPage) =>
        [
            new McpPdfDocumentText("pdf-1", "lecture.pdf", 3, startPage, endPage ?? 3, HasMore: false,
            [
                new McpPdfPageText(1, "Fundamental theorem of calculus")
            ])
        ];

        public McpHandwritingResult ReadHandwriting(string pageId, bool includeWordPositions, bool includeImageOcr) =>
            new(
                pageId,
                "Mock Recognizer",
                true,
                12,
                3,
                "Hello handwritten notes",
                ["Hello handwritten notes"],
                includeWordPositions ? [new McpHandwritingWord("Hello", 10, 20, 40, 18, ["Hello"])] : null,
                includeImageOcr ? [new McpImageOcrItem("img-1", "slide.png", "Diagram label")] : null);

        public void Dispose() { }
    }

    private static JsonObject CallTool(BetterNotesMcpServer server, string toolName, JsonObject args)
    {
        var req = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 99,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = toolName,
                ["arguments"] = args
            }
        };
        string? raw = server.HandleJsonRpcMessage(req.ToJsonString());
        Assert.NotNull(raw);
        var resp = JsonNode.Parse(raw!)!.AsObject();
        var result = resp["result"]!.AsObject();
        Assert.False(result["isError"]!.GetValue<bool>(), result["content"]![0]!["text"]!.GetValue<string>());
        string payloadText = result["content"]![0]!["text"]!.GetValue<string>();
        return JsonNode.Parse(payloadText)!.AsObject();
    }
}
