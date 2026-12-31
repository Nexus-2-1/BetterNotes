using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BetterNotes.Core.Models;
using BetterNotes.Core.Storage;

namespace BetterNotes.Core.Mcp;

/// <summary>
/// Zero-dependency Model Context Protocol (MCP) stdio JSON-RPC 2.0 server for BetterNotes.
/// Run via <c>BetterNotes.exe --mcp</c> so AI assistants (Antigravity, Claude Desktop, Cursor, etc.)
/// can browse, search, read, and edit notebooks, sections, pages, text notes, equations, and canvas todos.
/// </summary>
public sealed class BetterNotesMcpServer
{
    public const string DefaultProtocolVersion = "2024-11-05";

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly NotebookRepository _repository;
    private readonly Action<string?>? _onMutation;
    private readonly string _serverVersion;
    private readonly IMcpAppHost? _appHost;

    public BetterNotesMcpServer(
        NotebookRepository repository,
        Action<string?>? onMutation = null,
        string serverVersion = "1.3.0",
        IMcpAppHost? appHost = null)
    {
        _repository = repository;
        _onMutation = onMutation;
        _serverVersion = string.IsNullOrWhiteSpace(serverVersion) ? "1.3.0" : serverVersion;
        _appHost = appHost;
    }

    /// <summary>
    /// Runs the stdio JSON-RPC 2.0 loop until EOF on <paramref name="input"/>.
    /// </summary>
    public int RunStdioLoop(TextReader input, TextWriter output)
    {
        while (true)
        {
            string? message = ReadNextMessage(input);
            if (message == null) break;
            if (string.IsNullOrWhiteSpace(message)) continue;

            string? response = HandleJsonRpcMessage(message);
            if (response != null)
            {
                output.WriteLine(response);
                output.Flush();
            }
        }
        return 0;
    }

    private static string? ReadNextMessage(TextReader input)
    {
        string? line;
        while ((line = input.ReadLine()) != null)
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0) continue;

            // Support optional LSP-style Content-Length framing as well as standard MCP newline-delimited JSON
            if (trimmed.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(trimmed["Content-Length:".Length..].Trim(), out int contentLength) || contentLength <= 0)
                {
                    continue;
                }
                while ((line = input.ReadLine()) != null && line.Length > 0) { }
                char[] buf = new char[contentLength];
                int readTotal = 0;
                while (readTotal < contentLength)
                {
                    int n = input.Read(buf, readTotal, contentLength - readTotal);
                    if (n <= 0) break;
                    readTotal += n;
                }
                return new string(buf, 0, readTotal);
            }

            return trimmed;
        }
        return null;
    }

    /// <summary>
    /// Processes a single JSON-RPC 2.0 message and returns the serialized JSON-RPC response,
    /// or <c>null</c> for notifications that expect no response.
    /// </summary>
    public string? HandleJsonRpcMessage(string json)
    {
        json = json.TrimStart('\uFEFF').Trim();
        if (string.IsNullOrEmpty(json)) return null;

        JsonNode? rootNode;
        try
        {
            rootNode = JsonNode.Parse(json);
        }
        catch (Exception ex)
        {
            return BuildErrorResponse(null, -32700, $"Parse error: {ex.Message}");
        }

        if (rootNode is not JsonObject req)
        {
            return BuildErrorResponse(null, -32600, "Invalid Request: expected JSON object.");
        }

        JsonNode? idNode = req.TryGetPropertyValue("id", out var rawId) ? rawId?.DeepClone() : null;
        string? method = req["method"]?.GetValue<string>();
        JsonObject? @params = req["params"] as JsonObject;

        if (string.IsNullOrWhiteSpace(method))
        {
            return idNode == null ? null : BuildErrorResponse(idNode, -32600, "Invalid Request: missing 'method'.");
        }

        // JSON-RPC notifications have no "id" and must never receive a response
        bool isNotification = idNode == null;

        try
        {
            switch (method)
            {
                case "initialize":
                {
                    string requestedVer = @params?["protocolVersion"]?.GetValue<string>() ?? DefaultProtocolVersion;
                    var result = new JsonObject
                    {
                        ["protocolVersion"] = string.IsNullOrWhiteSpace(requestedVer) ? DefaultProtocolVersion : requestedVer,
                        ["capabilities"] = new JsonObject
                        {
                            ["tools"] = new JsonObject { ["listChanged"] = false }
                        },
                        ["serverInfo"] = new JsonObject
                        {
                            ["name"] = "betternotes",
                            ["version"] = _serverVersion
                        }
                    };
                    return isNotification ? null : BuildResultResponse(idNode, result);
                }

                case "notifications/initialized":
                case "notifications/cancelled":
                    return null;

                case "ping":
                    return isNotification ? null : BuildResultResponse(idNode, new JsonObject());

                case "tools/list":
                    return isNotification ? null : BuildResultResponse(idNode, new JsonObject
                    {
                        ["tools"] = BuildToolDefinitions()
                    });

                case "tools/call":
                {
                    if (isNotification) return null;
                    string? toolName = @params?["name"]?.GetValue<string>();
                    JsonObject args = @params?["arguments"] as JsonObject ?? new JsonObject();
                    if (string.IsNullOrWhiteSpace(toolName))
                    {
                        return BuildErrorResponse(idNode, -32602, "Invalid params: missing tool 'name'.");
                    }
                    var callResult = ExecuteTool(toolName, args);
                    return BuildResultResponse(idNode, callResult);
                }

                default:
                    if (isNotification || method.StartsWith("notifications/", StringComparison.Ordinal))
                    {
                        return null;
                    }
                    return BuildErrorResponse(idNode, -32601, $"Method not found: {method}");
            }
        }
        catch (Exception ex)
        {
            return isNotification ? null : BuildErrorResponse(idNode, -32603, $"Internal error: {ex.Message}");
        }
    }

    private JsonObject ExecuteTool(string toolName, JsonObject args)
    {
        try
        {
            return toolName switch
            {
                "list_notebooks" => ToolListNotebooks(),
                "list_sections" => ToolListSections(args),
                "list_pages" => ToolListPages(args),
                "get_page" => ToolGetPage(args),
                "search_notes" => ToolSearchNotes(args),
                "create_section" => ToolCreateSection(args),
                "create_page" => ToolCreatePage(args),
                "rename_page" => ToolRenamePage(args),
                "add_text_note" => ToolAddTextNote(args),
                "add_equation" => ToolAddEquation(args),
                "add_todo_list" => ToolAddTodoList(args),
                "toggle_todo_item" => ToolToggleTodoItem(args),
                "export_notes" => ToolExportNotes(args),
                "insert_pdf" => ToolInsertPdf(args),
                "read_pdf_text" => ToolReadPdfText(args),
                "read_handwriting" => ToolReadHandwriting(args),
                _ => ToolError($"Unknown tool: '{toolName}'.")
            };
        }
        catch (Exception ex)
        {
            return ToolError($"Tool '{toolName}' failed: {ex.Message}");
        }
    }

    private List<Notebook> RefreshHierarchy()
    {
        return _repository.LoadHierarchy();
    }

    private JsonObject ToolListNotebooks()
    {
        var notebooks = RefreshHierarchy();
        var list = notebooks.Select(nb => new
        {
            nb.Id,
            nb.Name,
            nb.ColorHex,
            nb.FilePath,
            SectionCount = nb.Sections.Count,
            PageCount = nb.Sections.Sum(s => s.Pages.Count)
        }).ToList();

        return ToolJsonOk(new { Notebooks = list, Total = list.Count });
    }

    private JsonObject ToolListSections(JsonObject args)
    {
        string? notebookId = GetOptionalString(args, "notebookId");
        var notebooks = RefreshHierarchy();

        var filtered = string.IsNullOrWhiteSpace(notebookId)
            ? notebooks
            : notebooks.Where(n => string.Equals(n.Id, notebookId, StringComparison.OrdinalIgnoreCase)).ToList();

        if (!string.IsNullOrWhiteSpace(notebookId) && filtered.Count == 0)
        {
            return ToolError($"Notebook '{notebookId}' not found.");
        }

        var sections = new List<object>();
        foreach (var nb in filtered)
        {
            foreach (var sec in nb.Sections)
            {
                sections.Add(new
                {
                    sec.Id,
                    sec.Name,
                    sec.ColorHex,
                    NotebookId = nb.Id,
                    NotebookName = nb.Name,
                    PageCount = sec.Pages.Count
                });
            }
        }
        return ToolJsonOk(new { Sections = sections, Total = sections.Count });
    }

    private JsonObject ToolListPages(JsonObject args)
    {
        string? sectionId = GetOptionalString(args, "sectionId");
        string? notebookId = GetOptionalString(args, "notebookId");
        var notebooks = RefreshHierarchy();

        var pages = new List<object>();
        foreach (var nb in notebooks)
        {
            if (!string.IsNullOrWhiteSpace(notebookId) &&
                !string.Equals(nb.Id, notebookId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            foreach (var sec in nb.Sections)
            {
                if (!string.IsNullOrWhiteSpace(sectionId) &&
                    !string.Equals(sec.Id, sectionId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                foreach (var page in sec.Pages)
                {
                    pages.Add(new
                    {
                        page.Id,
                        page.Title,
                        page.IndentLevel,
                        page.UpdatedAtUtc,
                        SectionId = sec.Id,
                        SectionName = sec.Name,
                        NotebookId = nb.Id,
                        NotebookName = nb.Name
                    });
                }
            }
        }
        return ToolJsonOk(new { Pages = pages, Total = pages.Count });
    }

    private JsonObject ToolGetPage(JsonObject args)
    {
        string? pageId = GetOptionalString(args, "pageId");
        if (string.IsNullOrWhiteSpace(pageId)) return ToolError("Missing required parameter 'pageId'.");

        var notebooks = RefreshHierarchy();
        var match = FindPageMeta(notebooks, pageId);
        if (match == null) return ToolError($"Page '{pageId}' not found.");

        var (nb, sec, page) = match.Value;
        var doc = _repository.LoadPageDocument(page.Id, seedSyncSnapshot: false);

        return ToolJsonOk(new
        {
            page.Id,
            page.Title,
            page.IndentLevel,
            page.UpdatedAtUtc,
            Notebook = new { nb.Id, nb.Name },
            Section = new { sec.Id, sec.Name },
            Layout = doc.PageLayout.ToString(),
            Background = doc.Background.ToString(),
            TextNotes = doc.TextNotes.Select(n => new
            {
                n.Id,
                Text = n.ComputePlainText(),
                n.X,
                n.Y,
                n.Width,
                n.Height,
                n.FontFamily,
                n.FontSize,
                n.LayerId
            }).ToList(),
            Equations = doc.Equations.Select(e => new
            {
                e.Id,
                e.Latex,
                e.X,
                e.Y,
                e.FontSize,
                e.LayerId
            }).ToList(),
            Links = doc.Links.Select(l => new
            {
                l.Id,
                l.DisplayText,
                Kind = l.Kind.ToString(),
                l.Url,
                l.TargetPageId,
                l.X,
                l.Y
            }).ToList(),
            TodoLists = doc.TodoLists.Select(t => new
            {
                t.Id,
                t.Title,
                t.X,
                t.Y,
                Items = t.Items.Select(i => new { i.Id, i.Text, IsDone = i.IsChecked }).ToList()
            }).ToList(),
            StopwatchResults = doc.StopwatchResults.Select(r => new
            {
                r.Id,
                r.Title,
                r.TotalElapsedMs,
                r.RecordedAtUtc,
                Rounds = r.Rounds.Select(rd => new { rd.Name, rd.LapMs, rd.TotalMs }).ToList()
            }).ToList(),
            Pdfs = doc.PdfPlacements.Select(p => new
            {
                p.Id,
                p.DisplayName,
                PageCount = p.Pages.Count,
                p.IsCollapsed
            }).ToList(),
            Layers = doc.Layers.Select(l => new { l.Id, l.Name, l.IsVisible, l.Opacity }).ToList(),
            StrokeCount = doc.Strokes.Count,
            ImageCount = doc.Images.Count,
            MediaCount = doc.MediaItems.Count
        });
    }

    private JsonObject ToolSearchNotes(JsonObject args)
    {
        string? query = GetOptionalString(args, "query");
        if (string.IsNullOrWhiteSpace(query)) return ToolError("Missing required parameter 'query'.");

        string? notebookId = GetOptionalString(args, "notebookId");
        int limit = Math.Clamp(GetOptionalInt(args, "limit") ?? 25, 1, 100);

        var notebooks = RefreshHierarchy();
        var hits = new List<object>();

        foreach (var nb in notebooks)
        {
            if (!string.IsNullOrWhiteSpace(notebookId) &&
                !string.Equals(nb.Id, notebookId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            foreach (var sec in nb.Sections)
            {
                foreach (var page in sec.Pages)
                {
                    if (hits.Count >= limit) break;

                    var snippets = new List<string>();
                    if (page.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
                    {
                        snippets.Add($"Title: {page.Title}");
                    }

                    var doc = _repository.LoadPageDocument(page.Id, seedSyncSnapshot: false);
                    foreach (var note in doc.TextNotes)
                    {
                        string txt = note.ComputePlainText();
                        if (txt.Contains(query, StringComparison.OrdinalIgnoreCase))
                        {
                            snippets.Add($"Text: {TrimSnippet(txt, query)}");
                        }
                    }
                    foreach (var eq in doc.Equations)
                    {
                        if (eq.Latex.Contains(query, StringComparison.OrdinalIgnoreCase))
                        {
                            snippets.Add($"Equation: {eq.Latex}");
                        }
                    }
                    foreach (var lnk in doc.Links)
                    {
                        if (lnk.DisplayText.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            lnk.Url.Contains(query, StringComparison.OrdinalIgnoreCase))
                        {
                            snippets.Add($"Link: {lnk.DisplayText} ({lnk.Url})");
                        }
                    }
                    foreach (var tl in doc.TodoLists)
                    {
                        if (tl.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
                        {
                            snippets.Add($"Todo List: {tl.Title}");
                        }
                        foreach (var item in tl.Items)
                        {
                            if (item.Text.Contains(query, StringComparison.OrdinalIgnoreCase))
                            {
                                snippets.Add($"Todo [{(item.IsChecked ? "x" : " ")}]: {item.Text}");
                            }
                        }
                    }

                    if (snippets.Count > 0)
                    {
                        hits.Add(new
                        {
                            PageId = page.Id,
                            PageTitle = page.Title,
                            SectionId = sec.Id,
                            SectionName = sec.Name,
                            NotebookId = nb.Id,
                            NotebookName = nb.Name,
                            Matches = snippets.Take(5).ToList()
                        });
                    }
                }
            }
        }

        return ToolJsonOk(new { Query = query, Results = hits, Total = hits.Count });
    }

    private JsonObject ToolCreateSection(JsonObject args)
    {
        string? notebookId = GetOptionalString(args, "notebookId");
        string? name = GetOptionalString(args, "name");
        string colorHex = GetOptionalString(args, "colorHex") ?? "#0EA5E9";

        if (string.IsNullOrWhiteSpace(notebookId)) return ToolError("Missing required parameter 'notebookId'.");
        if (string.IsNullOrWhiteSpace(name)) return ToolError("Missing required parameter 'name'.");

        var notebooks = RefreshHierarchy();
        if (!notebooks.Any(n => string.Equals(n.Id, notebookId, StringComparison.OrdinalIgnoreCase)))
        {
            return ToolError($"Notebook '{notebookId}' not found.");
        }

        var sec = _repository.CreateSection(notebookId, name.Trim(), colorHex);
        FlushAndNotify(pageId: null);
        return ToolJsonOk(new { sec.Id, sec.Name, sec.ColorHex, NotebookId = notebookId });
    }

    private JsonObject ToolCreatePage(JsonObject args)
    {
        string? sectionId = GetOptionalString(args, "sectionId");
        string title = GetOptionalString(args, "title")?.Trim() ?? "Untitled page";
        string? initialText = GetOptionalString(args, "initialText");

        if (string.IsNullOrWhiteSpace(sectionId)) return ToolError("Missing required parameter 'sectionId'.");
        if (string.IsNullOrWhiteSpace(title)) title = "Untitled page";

        var notebooks = RefreshHierarchy();
        bool sectionExists = notebooks.Any(nb => nb.Sections.Any(s => string.Equals(s.Id, sectionId, StringComparison.OrdinalIgnoreCase)));
        if (!sectionExists) return ToolError($"Section '{sectionId}' not found.");

        NotePage page;
        if (!string.IsNullOrWhiteSpace(initialText))
        {
            var doc = new PageDocument();
            doc.TextNotes.Add(CreateTextNoteModel(initialText, 60.0, 60.0, 16.0));
            page = _repository.CreatePageWithDocument(sectionId, title, doc);
        }
        else
        {
            page = _repository.CreatePage(sectionId, title);
        }

        FlushAndNotify(pageId: null);
        return ToolJsonOk(new { page.Id, page.Title, SectionId = sectionId });
    }

    private JsonObject ToolRenamePage(JsonObject args)
    {
        string? pageId = GetOptionalString(args, "pageId");
        string? title = GetOptionalString(args, "title");
        if (string.IsNullOrWhiteSpace(pageId)) return ToolError("Missing required parameter 'pageId'.");
        if (string.IsNullOrWhiteSpace(title)) return ToolError("Missing required parameter 'title'.");

        var notebooks = RefreshHierarchy();
        if (FindPageMeta(notebooks, pageId) == null) return ToolError($"Page '{pageId}' not found.");

        _repository.RenamePage(pageId, title.Trim());
        FlushAndNotify(pageId: null);
        return ToolJsonOk(new { PageId = pageId, Title = title.Trim() });
    }

    private JsonObject ToolAddTextNote(JsonObject args)
    {
        string? pageId = GetOptionalString(args, "pageId");
        string? text = GetOptionalString(args, "text");
        if (string.IsNullOrWhiteSpace(pageId)) return ToolError("Missing required parameter 'pageId'.");
        if (string.IsNullOrWhiteSpace(text)) return ToolError("Missing required parameter 'text'.");

        var notebooks = RefreshHierarchy();
        if (FindPageMeta(notebooks, pageId) == null) return ToolError($"Page '{pageId}' not found.");

        var doc = _repository.LoadPageDocument(pageId);
        double x = GetOptionalDouble(args, "x") ?? 60.0;
        double y = GetOptionalDouble(args, "y") ?? ComputeNextContentY(doc);
        double fontSize = Math.Clamp(GetOptionalDouble(args, "fontSize") ?? 16.0, 8.0, 72.0);

        var note = CreateTextNoteModel(text, Math.Max(0, x), Math.Max(0, y), fontSize);
        doc.TextNotes.Add(note);
        _repository.SavePageDocument(doc);
        FlushAndNotify(pageId);

        return ToolJsonOk(new { note.Id, PageId = pageId, note.X, note.Y, Text = note.ComputePlainText() });
    }

    private JsonObject ToolAddEquation(JsonObject args)
    {
        string? pageId = GetOptionalString(args, "pageId");
        string? latex = GetOptionalString(args, "latex");
        if (string.IsNullOrWhiteSpace(pageId)) return ToolError("Missing required parameter 'pageId'.");
        if (string.IsNullOrWhiteSpace(latex)) return ToolError("Missing required parameter 'latex'.");

        var notebooks = RefreshHierarchy();
        if (FindPageMeta(notebooks, pageId) == null) return ToolError($"Page '{pageId}' not found.");

        var doc = _repository.LoadPageDocument(pageId);
        double x = GetOptionalDouble(args, "x") ?? 60.0;
        double y = GetOptionalDouble(args, "y") ?? ComputeNextContentY(doc);
        double fontSize = Math.Clamp(GetOptionalDouble(args, "fontSize") ?? 22.0, 10.0, 96.0);

        var eq = new EquationNote
        {
            X = Math.Max(0, x),
            Y = Math.Max(0, y),
            Width = Math.Clamp(latex.Length * fontSize * 0.55 + 32.0, 90.0, 640.0),
            Height = Math.Max(44.0, fontSize * 2.1),
            Latex = latex.Trim(),
            FontSize = fontSize
        };
        doc.Equations.Add(eq);
        _repository.SavePageDocument(doc);
        FlushAndNotify(pageId);

        return ToolJsonOk(new { eq.Id, PageId = pageId, eq.Latex, eq.X, eq.Y, eq.FontSize });
    }

    private JsonObject ToolAddTodoList(JsonObject args)
    {
        string? pageId = GetOptionalString(args, "pageId");
        string title = GetOptionalString(args, "title")?.Trim() ?? "To-Do List";
        if (string.IsNullOrWhiteSpace(pageId)) return ToolError("Missing required parameter 'pageId'.");
        if (string.IsNullOrWhiteSpace(title)) title = "To-Do List";

        var itemTexts = new List<string>();
        if (args["items"] is JsonArray arr)
        {
            foreach (var n in arr)
            {
                string? s = n?.GetValue<string>()?.Trim();
                if (!string.IsNullOrWhiteSpace(s)) itemTexts.Add(s);
            }
        }

        var notebooks = RefreshHierarchy();
        if (FindPageMeta(notebooks, pageId) == null) return ToolError($"Page '{pageId}' not found.");

        var doc = _repository.LoadPageDocument(pageId);
        double x = GetOptionalDouble(args, "x") ?? 60.0;
        double y = GetOptionalDouble(args, "y") ?? ComputeNextContentY(doc);

        var list = new CanvasTodoList
        {
            Title = title,
            X = Math.Max(20, x),
            Y = Math.Max(20, y),
            Width = 260.0,
            Height = Math.Clamp(120.0 + (itemTexts.Count * 30.0), 160.0, 420.0),
            Items = itemTexts.Select(t => new TodoListItem { Text = t, IsChecked = false }).ToList()
        };
        doc.TodoLists.Add(list);
        _repository.SavePageDocument(doc);
        FlushAndNotify(pageId);

        return ToolJsonOk(new
        {
            list.Id,
            PageId = pageId,
            list.Title,
            Items = list.Items.Select(i => new { i.Id, i.Text, IsDone = i.IsChecked }).ToList()
        });
    }

    private JsonObject ToolToggleTodoItem(JsonObject args)
    {
        string? pageId = GetOptionalString(args, "pageId");
        string? todoListId = GetOptionalString(args, "todoListId");
        string? itemId = GetOptionalString(args, "itemId");
        string? itemText = GetOptionalString(args, "itemText");
        bool? explicitDone = GetOptionalBool(args, "done");

        if (string.IsNullOrWhiteSpace(pageId)) return ToolError("Missing required parameter 'pageId'.");
        if (string.IsNullOrWhiteSpace(itemId) && string.IsNullOrWhiteSpace(itemText))
        {
            return ToolError("Provide either 'itemId' or 'itemText'.");
        }

        var notebooks = RefreshHierarchy();
        if (FindPageMeta(notebooks, pageId) == null) return ToolError($"Page '{pageId}' not found.");

        var doc = _repository.LoadPageDocument(pageId);
        var lists = string.IsNullOrWhiteSpace(todoListId)
            ? doc.TodoLists
            : doc.TodoLists.Where(l => string.Equals(l.Id, todoListId, StringComparison.OrdinalIgnoreCase)).ToList();

        TodoListItem? target = null;
        string? matchedListId = null;
        foreach (var l in lists)
        {
            target = !string.IsNullOrWhiteSpace(itemId)
                ? l.Items.FirstOrDefault(i => string.Equals(i.Id, itemId, StringComparison.OrdinalIgnoreCase))
                : l.Items.FirstOrDefault(i => string.Equals(i.Text, itemText, StringComparison.OrdinalIgnoreCase)
                                           || i.Text.Contains(itemText!, StringComparison.OrdinalIgnoreCase));
            if (target != null)
            {
                matchedListId = l.Id;
                break;
            }
        }

        if (target == null) return ToolError("Matching todo item not found on page.");

        target.IsChecked = explicitDone ?? !target.IsChecked;
        _repository.SavePageDocument(doc);
        FlushAndNotify(pageId);

        return ToolJsonOk(new
        {
            PageId = pageId,
            TodoListId = matchedListId,
            ItemId = target.Id,
            target.Text,
            IsDone = target.IsChecked
        });
    }

    private JsonObject ToolExportNotes(JsonObject args)
    {
        string? rawFormat = GetOptionalString(args, "format")?.Trim().ToLowerInvariant();
        string? outputPath = GetOptionalString(args, "outputPath")?.Trim();
        if (string.IsNullOrWhiteSpace(rawFormat)) return ToolError("Missing required parameter 'format' (pdf, svg, notes, one, onepkg).");
        if (string.IsNullOrWhiteSpace(outputPath)) return ToolError("Missing required parameter 'outputPath'.");

        bool forceOnePkg = rawFormat is "onepkg" or ".onepkg";
        ExportFormat format;
        string defaultExt;
        switch (rawFormat)
        {
            case "pdf":
            case ".pdf":
                format = ExportFormat.Pdf;
                defaultExt = ".pdf";
                break;
            case "svg":
            case ".svg":
                format = ExportFormat.Svg;
                defaultExt = ".svg";
                break;
            case "notes":
            case ".notes":
            case "betternotes":
                format = ExportFormat.Notes;
                defaultExt = ".notes";
                break;
            case "one":
            case ".one":
            case "onenote":
                format = ExportFormat.OneNote;
                defaultExt = ".one";
                break;
            case "onepkg":
            case ".onepkg":
                format = ExportFormat.OneNote;
                defaultExt = ".onepkg";
                break;
            default:
                return ToolError($"Unsupported export format '{rawFormat}'. Expected: pdf, svg, notes, one, or onepkg.");
        }

        string? rawScope = GetOptionalString(args, "scope")?.Trim().ToLowerInvariant();
        string? notebookId = GetOptionalString(args, "notebookId");
        string? sectionId = GetOptionalString(args, "sectionId");
        string? pageId = GetOptionalString(args, "pageId");
        var sectionFilter = GetOptionalStringSet(args, "sectionIds");
        var pageFilter = GetOptionalStringSet(args, "pageIds");
        string? customTitle = GetOptionalString(args, "title")?.Trim();
        string? customAccent = GetOptionalString(args, "accentColorHex")?.Trim();
        bool includeToc = GetOptionalBool(args, "includeTableOfContents") ?? true;

        var notebooks = RefreshHierarchy();
        if (notebooks.Count == 0) return ToolError("No notebooks found.");

        // Infer scope when omitted
        ExportScope scope;
        if (!string.IsNullOrWhiteSpace(rawScope))
        {
            scope = rawScope switch
            {
                "page" => ExportScope.Page,
                "section" => ExportScope.Section,
                "notebook" => ExportScope.Notebook,
                _ => throw new ArgumentException($"Unsupported scope '{rawScope}'. Expected: page, section, or notebook.")
            };
        }
        else if (!string.IsNullOrWhiteSpace(pageId)) scope = ExportScope.Page;
        else if (!string.IsNullOrWhiteSpace(sectionId)) scope = ExportScope.Section;
        else scope = ExportScope.Notebook;

        var req = new ExportRequest
        {
            Scope = scope,
            Format = format,
            IncludeTableOfContents = includeToc
        };

        if (scope == ExportScope.Page)
        {
            if (string.IsNullOrWhiteSpace(pageId)) return ToolError("Parameter 'pageId' is required when scope is 'page'.");
            var match = FindPageMeta(notebooks, pageId);
            if (match == null) return ToolError($"Page '{pageId}' not found.");
            var (nb, sec, page) = match.Value;
            req.Title = string.IsNullOrWhiteSpace(customTitle) ? page.Title : customTitle;
            req.AccentColorHex = !string.IsNullOrWhiteSpace(customAccent) ? customAccent : sec.ColorHex;
            req.Sections.Add(new ExportSectionSpec { Section = sec, Pages = [page] });
        }
        else if (scope == ExportScope.Section)
        {
            if (string.IsNullOrWhiteSpace(sectionId)) return ToolError("Parameter 'sectionId' is required when scope is 'section'.");
            (Notebook Nb, Section Sec)? secMatch = null;
            foreach (var nb in notebooks)
            {
                var found = nb.Sections.FirstOrDefault(s => string.Equals(s.Id, sectionId, StringComparison.OrdinalIgnoreCase));
                if (found != null) { secMatch = (nb, found); break; }
            }
            if (secMatch == null) return ToolError($"Section '{sectionId}' not found.");
            var (_, sec) = secMatch.Value;
            var pages = pageFilter is { Count: > 0 }
                ? sec.Pages.Where(p => pageFilter.Contains(p.Id)).ToList()
                : sec.Pages.ToList();
            if (pages.Count == 0) return ToolError("No pages matched the selection in the target section.");
            req.Title = string.IsNullOrWhiteSpace(customTitle) ? sec.Name : customTitle;
            req.AccentColorHex = !string.IsNullOrWhiteSpace(customAccent) ? customAccent : sec.ColorHex;
            req.Sections.Add(new ExportSectionSpec { Section = sec, Pages = pages });
        }
        else
        {
            Notebook? nb = !string.IsNullOrWhiteSpace(notebookId)
                ? notebooks.FirstOrDefault(n => string.Equals(n.Id, notebookId, StringComparison.OrdinalIgnoreCase))
                : notebooks.FirstOrDefault();
            if (nb == null) return ToolError($"Notebook '{notebookId}' not found.");

            req.Title = string.IsNullOrWhiteSpace(customTitle) ? nb.Name : customTitle;
            req.AccentColorHex = !string.IsNullOrWhiteSpace(customAccent) ? customAccent : nb.ColorHex;

            foreach (var sec in nb.Sections)
            {
                if (sectionFilter is { Count: > 0 } && !sectionFilter.Contains(sec.Id)) continue;
                var pages = pageFilter is { Count: > 0 }
                    ? sec.Pages.Where(p => pageFilter.Contains(p.Id)).ToList()
                    : sec.Pages.ToList();
                if (pages.Count > 0)
                {
                    req.Sections.Add(new ExportSectionSpec { Section = sec, Pages = pages });
                }
            }
            if (req.TotalSelectedPages == 0) return ToolError("No pages matched the selection in the target notebook.");
        }

        // Normalize output extension for OneNote notebook vs section and missing extensions
        if (format == ExportFormat.OneNote && scope == ExportScope.Notebook && !outputPath.EndsWith(".onepkg", StringComparison.OrdinalIgnoreCase))
        {
            defaultExt = ".onepkg";
            forceOnePkg = true;
        }
        if (string.IsNullOrWhiteSpace(Path.GetExtension(outputPath)))
        {
            outputPath += defaultExt;
        }

        if (_appHost != null)
        {
            var result = _appHost.Export(req, outputPath, forceOnePkg);
            return ToolJsonOk(result);
        }

        if (format == ExportFormat.Notes)
        {
            _repository.ExportToNotesFile(req, outputPath);
            return ToolJsonOk(new McpExportResult(
                outputPath,
                "notes",
                scope.ToString().ToLowerInvariant(),
                req.TotalSelectedPages,
                null,
                1,
                req.Title,
                req.IncludeTableOfContents));
        }

        return ToolError($"Export format '{rawFormat}' requires the BetterNotes app host.");
    }

    private JsonObject ToolInsertPdf(JsonObject args)
    {
        if (_appHost == null) return ToolError("PDF insertion requires the BetterNotes app host.");

        string? pageId = GetOptionalString(args, "pageId");
        string? filePath = GetOptionalString(args, "filePath");
        if (string.IsNullOrWhiteSpace(pageId)) return ToolError("Missing required parameter 'pageId'.");
        if (string.IsNullOrWhiteSpace(filePath)) return ToolError("Missing required parameter 'filePath'.");
        if (!File.Exists(filePath)) return ToolError($"PDF file not found: '{filePath}'.");

        var notebooks = RefreshHierarchy();
        if (FindPageMeta(notebooks, pageId) == null) return ToolError($"Page '{pageId}' not found.");

        double? originX = GetOptionalDouble(args, "x");
        double? originY = GetOptionalDouble(args, "y");
        double scale = Math.Clamp(GetOptionalDouble(args, "scale") ?? 1.0, 0.25, 4.0);
        double pageGap = Math.Clamp(GetOptionalDouble(args, "pageGap") ?? 28.0, 0.0, 200.0);
        string? displayName = GetOptionalString(args, "displayName")?.Trim();
        bool updatePageTitle = GetOptionalBool(args, "updatePageTitle") ?? false;

        var res = _appHost.InsertPdf(pageId, filePath, originX, originY, scale, pageGap, displayName, updatePageTitle);
        FlushAndNotify(updatePageTitle ? null : pageId);
        return ToolJsonOk(res);
    }

    private JsonObject ToolReadPdfText(JsonObject args)
    {
        if (_appHost == null) return ToolError("PDF text extraction requires the BetterNotes app host.");

        string? pageId = GetOptionalString(args, "pageId");
        if (string.IsNullOrWhiteSpace(pageId)) return ToolError("Missing required parameter 'pageId'.");

        var notebooks = RefreshHierarchy();
        if (FindPageMeta(notebooks, pageId) == null) return ToolError($"Page '{pageId}' not found.");

        string? placementId = GetOptionalString(args, "placementId");
        int startPage = Math.Max(1, GetOptionalInt(args, "startPage") ?? 1);
        int? endPage = GetOptionalInt(args, "endPage");

        var pdfs = _appHost.ReadPdfText(pageId, placementId, startPage, endPage);
        return ToolJsonOk(new { PageId = pageId, PdfCount = pdfs.Count, Pdfs = pdfs });
    }

    private JsonObject ToolReadHandwriting(JsonObject args)
    {
        if (_appHost == null) return ToolError("Handwriting recognition requires the BetterNotes app host.");

        string? pageId = GetOptionalString(args, "pageId");
        if (string.IsNullOrWhiteSpace(pageId)) return ToolError("Missing required parameter 'pageId'.");

        var notebooks = RefreshHierarchy();
        if (FindPageMeta(notebooks, pageId) == null) return ToolError($"Page '{pageId}' not found.");

        bool includeWordPositions = GetOptionalBool(args, "includeWordPositions") ?? false;
        bool includeImageOcr = GetOptionalBool(args, "includeImageOcr") ?? true;

        var result = _appHost.ReadHandwriting(pageId, includeWordPositions, includeImageOcr);
        return ToolJsonOk(result);
    }

    private void FlushAndNotify(string? pageId)
    {
        try { _repository.FlushAllNotebooksToCanonicalFiles(); } catch { }
        try { _onMutation?.Invoke(pageId); } catch { }
    }

    private static TextNote CreateTextNoteModel(string text, double x, double y, double fontSize)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        int maxLen = lines.Max(l => l.Length);
        double width = Math.Clamp((maxLen * fontSize * 0.56) + 28.0, 120.0, 680.0);
        double height = Math.Max(34.0, (lines.Length * fontSize * 1.45) + 14.0);

        return new TextNote
        {
            X = x,
            Y = y,
            Width = width,
            Height = height,
            Text = text,
            FontFamily = "Calibri",
            FontSize = fontSize,
            ColorArgb = 0xFF1E293B,
            Paragraphs = lines.Select(line => new RichTextParagraph
            {
                Runs =
                [
                    new RichTextRun
                    {
                        Text = line,
                        FontFamily = "Calibri",
                        FontSize = fontSize,
                        ColorArgb = 0xFF1E293B
                    }
                ]
            }).ToList()
        };
    }

    private static double ComputeNextContentY(PageDocument doc)
    {
        double maxBottom = 40.0;
        foreach (var n in doc.TextNotes) maxBottom = Math.Max(maxBottom, n.Bounds.Bottom);
        foreach (var e in doc.Equations) maxBottom = Math.Max(maxBottom, e.Bounds.Bottom);
        foreach (var im in doc.Images) maxBottom = Math.Max(maxBottom, im.Bounds.Bottom);
        foreach (var s in doc.Strokes) if (s.Points.Count > 0) maxBottom = Math.Max(maxBottom, s.Bounds.Bottom);
        foreach (var t in doc.TodoLists) if (!t.IsPinned) maxBottom = Math.Max(maxBottom, t.Y + t.Height);
        foreach (var l in doc.Links) maxBottom = Math.Max(maxBottom, l.Bounds.Bottom);
        return maxBottom + 24.0;
    }

    private static (Notebook Nb, Section Sec, NotePage Page)? FindPageMeta(List<Notebook> notebooks, string pageId)
    {
        foreach (var nb in notebooks)
        {
            foreach (var sec in nb.Sections)
            {
                foreach (var p in sec.Pages)
                {
                    if (string.Equals(p.Id, pageId, StringComparison.OrdinalIgnoreCase))
                    {
                        return (nb, sec, p);
                    }
                }
            }
        }
        return null;
    }

    private static string TrimSnippet(string text, string query)
    {
        string singleLine = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (singleLine.Length <= 140) return singleLine;
        int idx = singleLine.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        int start = Math.Max(0, idx - 45);
        int len = Math.Min(140, singleLine.Length - start);
        string sub = singleLine.Substring(start, len);
        return (start > 0 ? "…" : "") + sub + (start + len < singleLine.Length ? "…" : "");
    }

    private static string? GetOptionalString(JsonObject obj, string key)
        => obj.TryGetPropertyValue(key, out var node) && node != null ? node.GetValue<string>() : null;

    private static double? GetOptionalDouble(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node == null) return null;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out double d)) return d;
            if (v.TryGetValue<int>(out int i)) return i;
        }
        return null;
    }

    private static int? GetOptionalInt(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node == null) return null;
        if (node is JsonValue v && v.TryGetValue<int>(out int i)) return i;
        return null;
    }

    private static bool? GetOptionalBool(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node == null) return null;
        if (node is JsonValue v && v.TryGetValue<bool>(out bool b)) return b;
        return null;
    }

    private static HashSet<string>? GetOptionalStringSet(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is not JsonArray arr) return null;
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in arr)
        {
            string? s = item?.GetValue<string>()?.Trim();
            if (!string.IsNullOrWhiteSpace(s)) set.Add(s);
        }
        return set.Count > 0 ? set : null;
    }

    private static JsonObject ToolJsonOk(object payload)
    {
        string text = JsonSerializer.Serialize(payload, PrettyJson);
        return new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = text
                }
            },
            ["isError"] = false
        };
    }

    private static JsonObject ToolError(string message)
    {
        return new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = message
                }
            },
            ["isError"] = true
        };
    }

    private static string BuildResultResponse(JsonNode? id, JsonNode result)
    {
        var resp = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = result
        };
        return resp.ToJsonString(CompactJson);
    }

    private static string BuildErrorResponse(JsonNode? id, int code, string message)
    {
        var resp = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        };
        return resp.ToJsonString(CompactJson);
    }

    private static JsonArray BuildToolDefinitions()
    {
        return
        [
            MakeTool("list_notebooks", "List all BetterNotes notebooks with section and page counts.", new JsonObject()),
            MakeTool("list_sections", "List sections across all notebooks or within a specific notebook.", new JsonObject
            {
                ["notebookId"] = Prop("string", "Optional notebook ID to filter sections.")
            }),
            MakeTool("list_pages", "List pages across all notebooks, or filtered by sectionId or notebookId.", new JsonObject
            {
                ["sectionId"] = Prop("string", "Optional section ID to filter pages."),
                ["notebookId"] = Prop("string", "Optional notebook ID to filter pages.")
            }),
            MakeTool("get_page", "Read a page's full structured content: text notes, LaTeX equations, links, canvas todos, stopwatch results, PDFs, layers, and item counts.", new JsonObject
            {
                ["pageId"] = Prop("string", "ID of the page to read.")
            }, ["pageId"]),
            MakeTool("search_notes", "Search across page titles, text notes, LaTeX equations, links, and todo items.", new JsonObject
            {
                ["query"] = Prop("string", "Case-insensitive search query."),
                ["notebookId"] = Prop("string", "Optional notebook ID to restrict the search."),
                ["limit"] = Prop("integer", "Maximum matching pages to return (1-100, default 25).")
            }, ["query"]),
            MakeTool("create_section", "Create a new section in a notebook.", new JsonObject
            {
                ["notebookId"] = Prop("string", "ID of the target notebook."),
                ["name"] = Prop("string", "Display name of the new section."),
                ["colorHex"] = Prop("string", "Optional hex accent colour (e.g. #0EA5E9).")
            }, ["notebookId", "name"]),
            MakeTool("create_page", "Create a new page inside a section, optionally with an initial text note.", new JsonObject
            {
                ["sectionId"] = Prop("string", "ID of the target section."),
                ["title"] = Prop("string", "Title of the new page."),
                ["initialText"] = Prop("string", "Optional initial text content to add as a text box on the page.")
            }, ["sectionId", "title"]),
            MakeTool("rename_page", "Rename an existing BetterNotes page.", new JsonObject
            {
                ["pageId"] = Prop("string", "ID of the page to rename."),
                ["title"] = Prop("string", "New page title.")
            }, ["pageId", "title"]),
            MakeTool("add_text_note", "Add a text note box to a page (automatically positioned below existing content if x/y are omitted).", new JsonObject
            {
                ["pageId"] = Prop("string", "ID of the target page."),
                ["text"] = Prop("string", "Plain text content of the note."),
                ["x"] = Prop("number", "Optional world X coordinate."),
                ["y"] = Prop("number", "Optional world Y coordinate."),
                ["fontSize"] = Prop("number", "Optional font size (8-72, default 16).")
            }, ["pageId", "text"]),
            MakeTool("add_equation", "Add a rendered LaTeX equation to a page.", new JsonObject
            {
                ["pageId"] = Prop("string", "ID of the target page."),
                ["latex"] = Prop("string", "LaTeX formula expression (e.g. \\\\frac{a}{b} = c)."),
                ["x"] = Prop("number", "Optional world X coordinate."),
                ["y"] = Prop("number", "Optional world Y coordinate."),
                ["fontSize"] = Prop("number", "Optional font size (10-96, default 22).")
            }, ["pageId", "latex"]),
            MakeTool("add_todo_list", "Add an interactive canvas to-do list widget to a page.", new JsonObject
            {
                ["pageId"] = Prop("string", "ID of the target page."),
                ["title"] = Prop("string", "Heading for the to-do list."),
                ["items"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = "List of to-do item texts.",
                    ["items"] = new JsonObject { ["type"] = "string" }
                },
                ["x"] = Prop("number", "Optional world X coordinate."),
                ["y"] = Prop("number", "Optional world Y coordinate.")
            }, ["pageId", "title", "items"]),
            MakeTool("toggle_todo_item", "Check or uncheck an item in a canvas to-do list on a page.", new JsonObject
            {
                ["pageId"] = Prop("string", "ID of the target page."),
                ["todoListId"] = Prop("string", "Optional ID of a specific to-do list widget."),
                ["itemId"] = Prop("string", "ID of the to-do item to toggle."),
                ["itemText"] = Prop("string", "Text (or substring) of the to-do item when itemId is omitted."),
                ["done"] = Prop("boolean", "Explicit done state; omit to toggle.")
            }, ["pageId"]),
            MakeTool("export_notes", "Export a page, section, or notebook to PDF, SVG, BetterNotes (.notes), or Microsoft OneNote (.one / .onepkg) with full export options.", new JsonObject
            {
                ["format"] = Prop("string", "Export file format: 'pdf', 'svg', 'notes', 'one', or 'onepkg'."),
                ["outputPath"] = Prop("string", "Destination file path on disk (extension added automatically if omitted)."),
                ["scope"] = Prop("string", "Export scope: 'page', 'section', or 'notebook' (auto-inferred from pageId/sectionId/notebookId if omitted)."),
                ["notebookId"] = Prop("string", "Target notebook ID (used when scope is 'notebook')."),
                ["sectionId"] = Prop("string", "Target section ID (used when scope is 'section')."),
                ["pageId"] = Prop("string", "Target page ID (used when scope is 'page')."),
                ["sectionIds"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = "Optional list of specific section IDs to include when exporting a notebook.",
                    ["items"] = new JsonObject { ["type"] = "string" }
                },
                ["pageIds"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = "Optional list of specific page IDs to include when exporting a section or notebook.",
                    ["items"] = new JsonObject { ["type"] = "string" }
                },
                ["title"] = Prop("string", "Optional custom title for the exported document or notebook."),
                ["accentColorHex"] = Prop("string", "Optional hex accent colour (e.g. #3B82F6) for PDF cover/TOC and notebook metadata."),
                ["includeTableOfContents"] = Prop("boolean", "Include a clickable Table of Contents in PDF exports (default true).")
            }, ["format", "outputPath"]),
            MakeTool("insert_pdf", "Embed and insert a local PDF printout onto a BetterNotes page.", new JsonObject
            {
                ["pageId"] = Prop("string", "ID of the target page."),
                ["filePath"] = Prop("string", "Absolute path to the local .pdf file to embed and insert."),
                ["x"] = Prop("number", "Optional world X origin (defaults to 40 or aligned with the last PDF on the page)."),
                ["y"] = Prop("number", "Optional world Y origin (defaults to 92 or stacked below the last PDF on the page)."),
                ["scale"] = Prop("number", "Optional PDF display scale factor (0.25-4.0, default 1.0)."),
                ["pageGap"] = Prop("number", "Optional vertical gap between PDF pages in world units (0-200, default 28)."),
                ["displayName"] = Prop("string", "Optional display label for the inserted PDF."),
                ["updatePageTitle"] = Prop("boolean", "If true, rename the page to the PDF filename (default false).")
            }, ["pageId", "filePath"]),
            MakeTool("read_pdf_text", "Extract text from embedded or linked PDF printout(s) on a page, with optional page-range pagination.", new JsonObject
            {
                ["pageId"] = Prop("string", "ID of the page containing PDF(s)."),
                ["placementId"] = Prop("string", "Optional PdfPlacement ID to read only one specific PDF on the page."),
                ["startPage"] = Prop("integer", "Optional 1-based start PDF page number (default 1)."),
                ["endPage"] = Prop("integer", "Optional 1-based inclusive end PDF page number (defaults to up to 50 pages from startPage).")
            }, ["pageId"]),
            MakeTool("read_handwriting", "Recognize and read handwritten ink strokes on a page (via Windows Ink OCR + cache), and optionally OCR text from embedded images on the page.", new JsonObject
            {
                ["pageId"] = Prop("string", "ID of the page to read handwriting from."),
                ["includeWordPositions"] = Prop("boolean", "Include per-word bounding boxes and alternate recognition candidates (default false)."),
                ["includeImageOcr"] = Prop("boolean", "Also run OCR on embedded images on the page (default true).")
            }, ["pageId"])
        ];
    }

    private static JsonObject Prop(string type, string description) => new()
    {
        ["type"] = type,
        ["description"] = description
    };

    private static JsonObject MakeTool(string name, string description, JsonObject properties, string[]? required = null)
    {
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties
        };
        if (required is { Length: > 0 })
        {
            var reqArr = new JsonArray();
            foreach (var r in required) reqArr.Add(r);
            schema["required"] = reqArr;
        }
        return new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = schema
        };
    }
}
