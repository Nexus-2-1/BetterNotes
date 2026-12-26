using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using BetterNotes.Core.Import;

namespace BetterNotes.App.Import;

/// <summary>
/// Unified OneNote (.one / .onepkg) importer for Windows:
/// 1. When OneNote for Windows Desktop is installed, uses late-bound COM (<c>OneNote.Application</c>)
///    to extract lossless editable ISF ink, rich HTML text, embedded images/PDF printouts, and page hierarchy.
/// 2. Automatically falls back to <see cref="OneNoteBinaryParser"/> (100% offline pure-C# parser)
///    when OneNote Desktop is not installed or cannot open the file.
/// </summary>
public static class OneNoteFileImporter
{
    private const int CreateFileTypeNone = 0;
    private const int HierarchyScopePages = 4;
    private const int PageInfoAll = 7;
    private const int XmlSchema2013 = 2;

    public static bool IsOneNoteDesktopInstalled()
    {
        try
        {
            return Type.GetTypeFromProgID("OneNote.Application") != null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Imports a .one section file or .onepkg notebook package into a <see cref="OneNoteImportBundle"/>.
    /// Uses the fast, self-contained pure-C# [MS-ONESTORE]/[MS-ONE] binary parser first (zero COM/UI interference),
    /// and automatically falls back to OneNote Desktop COM if the file uses an older/legacy format.
    /// </summary>
    public static OneNoteImportBundle ImportFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            throw new FileNotFoundException("OneNote file not found.", filePath);
        }

        Exception? binaryError = null;
        try
        {
            var binBundle = OneNoteBinaryParser.ParseFile(filePath);
            bool hasContent = binBundle.Sections.Any(s => s.Pages.Any(p =>
                p.TextNotes.Count > 0 || p.Strokes.Count > 0 || p.Images.Count > 0 || p.EmbeddedPdfs.Count > 0));
            if (binBundle.TotalPageCount > 0 && hasContent)
            {
                return binBundle;
            }
        }
        catch (Exception ex)
        {
            binaryError = ex;
        }

        if (TryImportViaOneNoteCom(filePath, out var comBundle) && comBundle != null && comBundle.TotalPageCount > 0)
        {
            return comBundle;
        }

        if (binaryError != null)
        {
            throw binaryError;
        }

        return OneNoteBinaryParser.ParseFile(filePath);
    }

    private static bool TryImportViaOneNoteCom(string filePath, out OneNoteImportBundle? bundle)
    {
        bundle = null;
        Type? comType;
        try
        {
            comType = Type.GetTypeFromProgID("OneNote.Application");
        }
        catch
        {
            return false;
        }
        if (comType == null) return false;

        object? app = null;
        string? tempDir = null;
        try
        {
            app = Activator.CreateInstance(comType);
            if (app == null) return false;

            string ext = Path.GetExtension(filePath);
            bool isPkg = ext.Equals(".onepkg", StringComparison.OrdinalIgnoreCase);

            List<string> oneFilesToRead;
            if (isPkg)
            {
                tempDir = Path.Combine(Path.GetTempPath(), $"BetterNotes_OneCom_{Guid.NewGuid():N}");
                oneFilesToRead = OneNoteBinaryParser.ExtractOnePkgArchive(filePath, tempDir);
                if (oneFilesToRead.Count == 0) return false;
            }
            else
            {
                oneFilesToRead = [filePath];
            }

            var result = new OneNoteImportBundle
            {
                SourceFilePath = filePath,
                Name = Path.GetFileNameWithoutExtension(filePath),
                IsNotebookPackage = isPkg,
                EngineUsed = "OneNote Desktop COM"
            };

            foreach (var onePath in oneFilesToRead)
            {
                var section = ReadOneSectionViaCom(app, comType, onePath);
                if (section != null)
                {
                    result.Sections.Add(section);
                }
            }

            if (result.Sections.Count > 0)
            {
                bundle = result;
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (app != null)
            {
                try { Marshal.ReleaseComObject(app); } catch { }
            }
            if (tempDir != null)
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    private static OneNoteImportedSection? ReadOneSectionViaCom(object app, Type comType, string oneFilePath)
    {
        string? openedId = null;
        try
        {
            // OpenHierarchy(bstrPath, bstrRelativeToObjectID, out pbstrObjectID, cftIfNotExist)
            var openArgs = new object[] { oneFilePath, string.Empty, string.Empty, CreateFileTypeNone };
            var openMods = new ParameterModifier(4);
            openMods[2] = true; // out pbstrObjectID
            comType.InvokeMember("OpenHierarchy", BindingFlags.InvokeMethod, null, app, openArgs, [openMods], null, null);
            openedId = openArgs[2] as string;
            if (string.IsNullOrWhiteSpace(openedId)) return null;

            // GetHierarchy(bstrStartNodeID, hsScope, out pbstrHierarchyXmlOut, xsSchema)
            var hierArgs = new object[] { openedId, HierarchyScopePages, string.Empty, XmlSchema2013 };
            var hierMods = new ParameterModifier(4);
            hierMods[2] = true; // out pbstrHierarchyXmlOut
            comType.InvokeMember("GetHierarchy", BindingFlags.InvokeMethod, null, app, hierArgs, [hierMods], null, null);
            string? hierXml = hierArgs[2] as string;
            if (string.IsNullOrWhiteSpace(hierXml)) return null;

            var hierDoc = XDocument.Parse(hierXml);
            var root = hierDoc.Root;
            if (root == null) return null;
            XNamespace ns = root.Name.Namespace;

            var secEl = root.Name.LocalName == "Section" ? root : root.Descendants(ns + "Section").FirstOrDefault();
            string secName = secEl?.Attribute("name")?.Value ?? Path.GetFileNameWithoutExtension(oneFilePath);
            string rawColor = secEl?.Attribute("color")?.Value ?? "#6B3FA0";
            string secColor = OneNoteImportWriter.NormalizeImportedSectionColor(rawColor);

            var section = new OneNoteImportedSection
            {
                Name = secName,
                ColorHex = secColor
            };

            var pageElements = (secEl ?? root).Descendants(ns + "Page").ToList();
            foreach (var pEl in pageElements)
            {
                string? pageId = pEl.Attribute("ID")?.Value;
                string pageName = pEl.Attribute("name")?.Value ?? "Untitled Page";
                int level = int.TryParse(pEl.Attribute("pageLevel")?.Value, out int l) && l >= 1 ? l - 1 : 0;
                DateTime? created = DateTime.TryParse(pEl.Attribute("dateTime")?.Value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var dt)
                    ? dt
                    : null;

                if (string.IsNullOrWhiteSpace(pageId)) continue;

                // GetPageContent(bstrPageID, out pbstrPageXmlOut, pageInfoToExport, xsSchema)
                var pageArgs = new object[] { pageId, string.Empty, PageInfoAll, XmlSchema2013 };
                var pageMods = new ParameterModifier(4);
                pageMods[1] = true; // out pbstrPageXmlOut
                comType.InvokeMember("GetPageContent", BindingFlags.InvokeMethod, null, app, pageArgs, [pageMods], null, null);
                string? pageXml = pageArgs[1] as string;
                if (string.IsNullOrWhiteSpace(pageXml)) continue;

                var importedPage = OneNotePageXmlConverter.ConvertPageXml(
                    pageXml,
                    pageName,
                    level,
                    created,
                    binaryCallbackResolver: cbId => FetchBinaryContentViaCom(app, comType, pageId, cbId));

                section.Pages.Add(importedPage);
            }

            return section;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(openedId))
            {
                try
                {
                    comType.InvokeMember("CloseNotebook", BindingFlags.InvokeMethod, null, app, [openedId, false]);
                }
                catch { }
            }
        }
    }

    private static byte[]? FetchBinaryContentViaCom(object app, Type comType, string pageId, string callbackId)
    {
        try
        {
            var args = new object[] { pageId, callbackId, string.Empty };
            var mods = new ParameterModifier(3);
            mods[2] = true; // out pbstrBinaryObjectB64Out
            comType.InvokeMember("GetBinaryPageContent", BindingFlags.InvokeMethod, null, app, args, [mods], null, null);
            string? b64 = args[2] as string;
            return string.IsNullOrWhiteSpace(b64) ? null : Convert.FromBase64String(b64.Trim());
        }
        catch
        {
            return null;
        }
    }
}
