using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using BetterNotes.Core.Models;

namespace BetterNotes.Core.Export;

/// <summary>
/// Section input for exporting a multi-section OneNote Notebook Package (.onepkg).
/// </summary>
public sealed class OneNoteExportSectionInput
{
    public required string Name { get; init; }
    public string? ColorHex { get; init; }
    public required IReadOnlyList<OneNoteExportPageInput> Pages { get; init; }
}

/// <summary>
/// Input model for exporting one or more BetterNotes pages into a Microsoft OneNote (.one) section file
/// without using the OneNote COM API.
/// </summary>
public sealed class OneNoteExportPageInput
{
    public required string Title { get; init; }
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
    public int IndentLevel { get; init; }
    public required PageDocument Document { get; init; }

    /// <summary>
    /// Pre-resolved image bytes keyed by <see cref="ImagePlacement.Id"/>.
    /// </summary>
    public Dictionary<string, byte[]> ResolvedImages { get; init; } = new();

    /// <summary>
    /// Pre-resolved PDF bytes + rendered PNG printout pages keyed by <see cref="PdfPlacement.Id"/>.
    /// </summary>
    public Dictionary<string, OneNoteExportPdfData> ResolvedPdfs { get; init; } = new();
}

public sealed class OneNoteExportPdfData
{
    public required string FileName { get; init; }
    public required byte[] PdfBytes { get; init; }
    /// <summary>
    /// Rendered PNG image bytes and exact world DIP coordinates for each page of the PDF printout.
    /// </summary>
    public List<(byte[] PngBytes, double X, double Y, double Width, double Height)> PrintoutPages { get; init; } = [];
}

/// <summary>
/// Pure-C# binary writer for Microsoft OneNote section files (.one), implementing the
/// [MS-ONESTORE] (Revision Store File Format) and [MS-ONE] (OneNote File Format) specifications
/// with zero OneNote COM/API dependencies.
/// </summary>
public static class OneNoteBinaryWriter
{
    // [MS-ONESTORE] Mandatory GUIDs & Magics
    private static readonly Guid OneNoteSectionFileTypeGuid = new("7B5C52E4-D88C-4DA7-AEB1-5378D02996D3");
    private static readonly Guid OneNoteFileFormatGuid = new("109ADD3F-911B-49F5-A5D0-1791EDC8AED8");
    private static readonly Guid FileDataStoreHeaderGuid = new("BDE316E7-2665-4511-A4C4-8D4D0B7A9EAC");
    private static readonly Guid FileDataStoreFooterGuid = new("71FBA722-0F79-4A0B-BB13-899256426B24");

    private static readonly Guid MetricGuidX = new("598A6A8F-52C0-4BA0-93AF-AF357411A561");
    private static readonly Guid MetricGuidY = new("B53F9F75-04E0-4498-A7EE-C30DBB5A9011");
    private static readonly Guid MetricGuidPressure = new("7307502D-F9F4-4E18-B3F2-2CE1B1A3610C");

    private const ulong FileNodeListHeaderMagic = 0xA4567AB1F5F7F4C4UL;
    private const ulong FileNodeListFooterMagic = 0x8BC215C38233BA4BUL;
    private const uint FormatVersion2010Plus = 0x0000002Au;
    private const uint OneNoteBuildNumber = 0x3C210916u;

    // [MS-ONESTORE] FileNodeIDs
    private const uint FndObjectSpaceManifestRoot = 0x004;
    private const uint FndObjectSpaceManifestListReference = 0x008;
    private const uint FndObjectSpaceManifestListStart = 0x00C;
    private const uint FndRevisionManifestListReference = 0x010;
    private const uint FndRevisionManifestListStart = 0x014;
    private const uint FndRevisionManifestEnd = 0x01C;
    private const uint FndRevisionManifestStart6 = 0x01E;
    private const uint FndGlobalIdTableStart2 = 0x022;
    private const uint FndGlobalIdTableEntry = 0x024;
    private const uint FndGlobalIdTableEnd = 0x028;
    private const uint FndRootObjectReference3 = 0x05A;
    private const uint FndObjectDeclarationFileData3RefCount = 0x072;
    private const uint FndObjectDeclarationFileData3LargeRefCount = 0x073;
    private const uint FndObjectInfoDependencyOverrides = 0x084;
    private const uint FndDataSignatureGroupDefinition = 0x08C;
    private const uint FndFileDataStoreListReference = 0x090;
    private const uint FndFileDataStoreObjectReference = 0x094;
    private const uint FndObjectDeclaration2RefCount = 0x0A4;
    private const uint FndObjectDeclaration2LargeRefCount = 0x0A5;
    private const uint FndObjectGroupListReference = 0x0B0;
    private const uint FndObjectGroupStart = 0x0B4;
    private const uint FndObjectGroupEnd = 0x0B8;
    private const uint FndReadOnlyObjectDeclaration2RefCount = 0x0C4;
    private const uint FndReadOnlyObjectDeclaration2LargeRefCount = 0x0C5;
    private const uint FndHashedChunkDescriptor2 = 0x0C2;
    private const uint FndChunkTerminator = 0x0FF;

    // [MS-ONE] Full JCIDs (verified against real OneNote 2016/365 .one exports)
    private const uint JcidAuthor = 0x00120001u;
    private const uint JcidSectionNode = 0x00060007u;
    private const uint JcidPageSeriesNode = 0x00060008u;
    private const uint JcidPageNode = 0x0006000Bu;
    private const uint JcidOutlineNode = 0x0006000Cu;
    private const uint JcidOutlineElementNode = 0x0006000Du;
    private const uint JcidRichTextOeNode = 0x0006000Eu;
    private const uint JcidImageNode = 0x00060011u;
    private const uint JcidInkContainer = 0x00060014u;
    private const uint JcidTitleNode = 0x0006002Cu;
    private const uint JcidPageMetaData = 0x00020030u;
    private const uint JcidSectionMetaData = 0x00020031u;
    private const uint JcidEmbeddedFileNode = 0x00060035u;
    private const uint JcidEmbeddedFileData = 0x00080036u;
    private const uint JcidPageManifestNode = 0x00060037u;
    private const uint JcidPictureFileData = 0x00080039u;
    private const uint JcidInkDataNode = 0x0002003Bu;
    private const uint JcidRevisionMetaData = 0x00020044u;
    private const uint JcidInkStrokeNode = 0x00020047u;
    private const uint JcidInkToolProperties = 0x00120048u;
    private const uint JcidParagraphStyle = 0x0012004Du;
    private const uint JcidPrintoutSourceData = 0x00080060u;

    // [MS-ONE] Property IDs (verified against [MS-ONE] section 2.1.12 and real OneNote 2016/365 .one exports)
    private const uint PropLayoutTightLayout = 0x08001C00u;
    private const uint PropPageWidth = 0x14001C01u;
    private const uint PropPageHeight = 0x14001C02u;
    private const uint PropOutlineElementChildLevel = 0x0C001C03u;
    private const uint PropBold = 0x08001C04u;
    private const uint PropItalic = 0x08001C05u;
    private const uint PropUnderline = 0x08001C06u;
    private const uint PropStrikethrough = 0x08001C07u;
    private const uint PropSuperscript = 0x08001C08u;
    private const uint PropSubscript = 0x08001C09u;
    private const uint PropFontName = 0x1C001C0Au;
    private const uint PropFontSizeHalfPt = 0x10001C0Bu;
    private const uint PropFontColor = 0x14001C0Cu;
    private const uint PropHighlightColor = 0x14001C0Du;
    private const uint PropRgOutlineIndentDistance = 0x1C001C12u;
    private const uint PropBodyTextAlignment = 0x0C001C13u;
    private const uint PropOffsetFromParentHoriz = 0x14001C14u;
    private const uint PropOffsetFromParentVert = 0x14001C15u;
    private const uint PropLayoutMaxWidth = 0x14001C1Bu;
    private const uint PropLayoutMaxHeight = 0x14001C1Cu;
    private const uint PropContentChildNodes = 0x24001C1Fu;
    private const uint PropElementChildNodes = 0x24001C20u;
    private const uint PropRichEditTextUnicode = 0x1C001C22u;
    private const uint PropNotebookManagementEntityGuid = 0x1C001C30u;
    private const uint PropOutlineElementRtl = 0x08001C34u;
    private const uint PropLanguageId32 = 0x14001C3Bu;
    private const uint PropLayoutAlignmentInParent = 0x14001C3Eu;
    private const uint PropPictureContainer = 0x20001C3Fu;
    private const uint PropPageMarginTop = 0x14001C4Cu;
    private const uint PropPageMarginBottom = 0x14001C4Du;
    private const uint PropPageMarginLeft = 0x14001C4Eu;
    private const uint PropPageMarginRight = 0x14001C4Fu;
    private const uint PropTopologyCreationTimeStamp = 0x18001C65u;
    private const uint PropLayoutAlignmentSelf = 0x14001C84u;
    private const uint PropIsTitleTime = 0x08001C87u;
    private const uint PropIsBoilerText = 0x08001C88u;
    private const uint PropPageSize = 0x14001C8Bu;
    private const uint PropPortraitPage = 0x08001C8Eu;
    private const uint PropEnforceOutlineStructure = 0x08001C91u;
    private const uint PropEditRootRtl = 0x08001C92u;
    private const uint PropGridSpacingHoriz = 0x14001C9Eu;
    private const uint PropGridSpacingVert = 0x14001C9Fu;
    private const uint PropGridSubSpacingHoriz = 0x14001CA0u;
    private const uint PropGridSubSpacingVert = 0x14001CA1u;
    private const uint PropCannotBeSelected = 0x08001CB2u;
    private const uint PropIsTitleText = 0x08001CB4u;
    private const uint PropIsTitleDate = 0x08001CB5u;
    private const uint PropIsLayoutSizeSetByUser = 0x08001CBDu;
    private const uint PropSectionColor = 0x14001CBEu;
    private const uint PropLayoutResolveChildCollisions = 0x08001CDCu;
    private const uint PropIsReadOnly = 0x08001CDEu;
    private const uint PropLayoutMinimumOutlineWidth = 0x14001CECu;
    private const uint PropLayoutCollisionPriority = 0x14001CF1u;
    private const uint PropCachedTitleString = 0x1C001CF3u;
    private const uint PropDescendantsCannotBeMoved = 0x08001CF9u;
    private const uint PropRichEditTextLangId = 0x10001CFEu;
    private const uint PropLayoutTightAlignment = 0x08001CFFu;
    private const uint PropCharset = 0x0C001D01u;
    private const uint PropCreationTimeStamp = 0x14001D09u;
    private const uint PropDeletable = 0x08001D0Cu;
    private const uint PropPageMarginOriginX = 0x14001D0Fu;
    private const uint PropPageMarginOriginY = 0x14001D10u;
    private const uint PropStructureElementChildNodes = 0x24001D5Fu;
    private const uint PropChildGraphSpaceNodes = 0x2C001D63u;
    private const uint PropAuthorName = 0x1C001D75u;
    private const uint PropRevisionModifiedTime = 0x18001D77u;
    private const uint PropAuthorOriginal = 0x20001D78u;
    private const uint PropAuthorMostRecent = 0x20001D79u;
    private const uint PropLastModifiedTime = 0x14001D7Au;
    private const uint PropSchemaRevRead = 0x14001D82u;
    private const uint PropEmbeddedFileContainer = 0x20001D9Bu;
    private const uint PropEmbeddedFileName = 0x1C001D9Cu;
    private const uint PropSourceFilepath = 0x1C001D9Du;
    private const uint PropImageFilename = 0x1C001DD7u;
    private const uint PropAuthorInitials = 0x1C001DF8u;
    private const uint PropPageLevel = 0x14001DFFu;
    private const uint PropTextRunIndex = 0x1C001E12u;
    private const uint PropTextRunFormatting = 0x24001E13u;
    private const uint PropHyperlink = 0x08001E14u;
    private const uint PropUnderlineType = 0x0C001E15u;
    private const uint PropHidden = 0x08001E16u;
    private const uint PropHyperlinkProtected = 0x08001E19u;
    private const uint PropAuthorExtended = 0x1C001E30u;
    private const uint PropMathFormatting = 0x08003401u;
    private const uint PropTextRunFlag6 = 0x08003405u;
    private const uint PropTextRunFlag7 = 0x08003406u;
    private const uint PropInkStrokePropsRef = 0x20003409u;
    private const uint PropInkMetricTable = 0x1C00340Au;
    private const uint PropInkPath = 0x1C00340Bu;
    private const uint PropInkToolWidth = 0x1400340Cu;
    private const uint PropInkToolHeight = 0x1400340Du;
    private const uint PropInkToolHighlighter = 0x0800340Eu;
    private const uint PropInkToolColor = 0x1400340Fu;
    private const uint PropInkIgnorePressure = 0x08003411u;
    private const uint PropInkPenTip = 0x0C003412u;
    private const uint PropInkRasterOperation = 0x0C003413u;
    private const uint PropInkTransparency = 0x0C003414u;
    private const uint PropInkDataRef = 0x20003415u;
    private const uint PropInkStrokesRef = 0x24003416u;
    private const uint PropInkStrokeId = 0x14003419u;
    private const uint PropInkStrokeGuid = 0x1C00341Au;
    private const uint PropInkFlags = 0x1000341Bu;
    private const uint PropInkStrokeSubType = 0x0C00341Cu;
    private const uint PropInkStrokeTimestamp = 0x1C00341Du;
    private const uint PropParagraphStyleRef = 0x2000342Cu;
    private const uint PropParagraphSpaceBefore = 0x1400342Eu;
    private const uint PropParagraphSpaceAfter = 0x1400342Fu;
    private const uint PropParagraphLineSpacing = 0x14003430u;
    private const uint PropMetaDataAboveGraphSpace = 0x24003442u;
    private const uint PropTextRunByte2 = 0x0C003452u;
    private const uint PropStyleIdName = 0x1C00345Au;
    private const uint PropSchemaRevWrite = 0x1400348Bu;
    private const uint PropTextExtendedAscii = 0x1C003498u;
    private const uint PropTextRunFlag2 = 0x080034AAu;
    private const uint PropPictureWidth = 0x140034CDu;
    private const uint PropPictureHeight = 0x140034CEu;
    private const uint PropPrintoutSourceRef = 0x200035C1u;
    private const uint PropInkContainerFlags = 0x14001D4Eu;

    // Standard OneNote OutlineNode ListSpacingMu (count=4 + 0.5f, 0.0f, 0.75f, 0.75f)
    private static readonly byte[] StandardListSpacingMu = BuildStandardListSpacingMu();

    private const double DipToHalfInch = 1.0 / 48.0;
    private const double DipToHimetric = 2540.0 / 96.0;
    private const int MaxFragmentBodyBytes = 32_768;

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    // Minimal valid 1x1 transparent PNG used for PDF attachment icon in EmbeddedFileNode
    private static readonly byte[] MinimalPdfIconPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    public static byte[] BuildOneSectionBytes(
        IReadOnlyList<OneNoteExportPageInput> pages,
        Guid? explicitFileGuid = null,
        string? sectionColorHex = null)
    {
        if (pages.Count == 0)
        {
            throw new InvalidOperationException("At least one page is required to export a OneNote (.one) section.");
        }

        var writer = new StoreWriter();

        // 1. Reserve 1024-byte [MS-ONESTORE] Header at offset 0x000
        writer.ReserveHeader();

        var sectionOsidGuid = Guid.NewGuid();
        var sectionObjGuid = Guid.NewGuid();
        var pageOsids = pages.Select(_ => Guid.NewGuid()).ToList();
        var pageEntityGuids = pages.Select(_ => Guid.NewGuid()).ToList();

        // Track shared FileDataStore blobs (deduplicated by Guid)
        var fileDataBlobs = new List<(Guid BlobGuid, ulong Stp, uint Cb)>();

        Guid WriteBlob(byte[] bytes)
        {
            var g = Guid.NewGuid();
            var (stp, cb) = writer.WriteFileDataStoreObject(bytes);
            fileDataBlobs.Add((g, stp, cb));
            return g;
        }

        // 2. Build Section Metadata ObjectSpace (SectionNode + SectionMetaData + PageSeriesNode + PageMetaDatas)
        var sectionOsListRef = BuildSectionMetadataObjectSpace(
            writer,
            sectionOsidGuid,
            sectionObjGuid,
            pageOsids,
            pageEntityGuids,
            pages,
            sectionColorHex);

        // 3. Build one Page ObjectSpace per page
        var pageOsListRefs = new List<(Guid PageOsidGuid, ulong Stp, uint Cb)>(pages.Count);
        for (int i = 0; i < pages.Count; i++)
        {
            var pageRef = BuildPageObjectSpace(
                writer,
                pageOsids[i],
                pageEntityGuids[i],
                pages[i],
                WriteBlob);
            pageOsListRefs.Add((pageOsids[i], pageRef.Stp, pageRef.Cb));
        }

        // 4. Write FileDataStoreList if any images or PDFs were embedded
        (ulong Stp, uint Cb)? fdsListRef = null;
        if (fileDataBlobs.Count > 0)
        {
            var fdsNodes = new List<byte[]>(fileDataBlobs.Count);
            foreach (var (blobGuid, stp, cb) in fileDataBlobs)
            {
                fdsNodes.Add(EncodeFileNode(
                    FndFileDataStoreObjectReference,
                    baseType: 1,
                    refStp: stp,
                    refCb: cb,
                    body: blobGuid.ToByteArray()));
            }
            fdsListRef = writer.WriteFileNodeList(fdsNodes);
        }

        // 5. Write HashedChunkList (0x0C2 descriptors for every ReadOnly 0x0C4/0x0C5 chunk)
        var hashedChunkListRef = writer.WriteHashedChunkList();

        // 6. Write Root FileNodeList (listId = 0x10)
        var rootNodes = new List<byte[]>
        {
            EncodeFileNode(
                FndObjectSpaceManifestListReference,
                baseType: 2,
                refStp: sectionOsListRef.Stp,
                refCb: sectionOsListRef.Cb,
                body: MakeExGuidBytes(sectionOsidGuid, 1)),
            EncodeFileNode(
                FndObjectSpaceManifestRoot,
                baseType: 0,
                refStp: 0,
                refCb: 0,
                body: MakeExGuidBytes(sectionOsidGuid, 1))
        };

        foreach (var (pageOsidGuid, stp, cb) in pageOsListRefs)
        {
            rootNodes.Add(EncodeFileNode(
                FndObjectSpaceManifestListReference,
                baseType: 2,
                refStp: stp,
                refCb: cb,
                body: MakeExGuidBytes(pageOsidGuid, 1)));
        }

        if (fdsListRef is { } fdsRef)
        {
            rootNodes.Add(EncodeFileNode(
                FndFileDataStoreListReference,
                baseType: 2,
                refStp: fdsRef.Stp,
                refCb: fdsRef.Cb,
                body: []));
        }

        var rootListRef = writer.WriteFileNodeList(rootNodes, explicitListId: 0x10u);

        // 7. Write TransactionLogFragment (with IEEE CRC-32 sentinel)
        var txLogRef = writer.WriteTransactionLog();

        // 8. Finalize 1024-byte Header with exact file length & references
        return writer.FinalizeWithHeader(
            rootListRef,
            txLogRef,
            hashedChunkListRef,
            fileTypeGuid: OneNoteSectionFileTypeGuid,
            explicitFileGuid: explicitFileGuid);
    }

    public static void WriteOneSectionFile(
        string outputPath,
        IReadOnlyList<OneNoteExportPageInput> pages,
        string? sectionColorHex = null)
    {
        string? dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        byte[] bytes = BuildOneSectionBytes(pages, sectionColorHex: sectionColorHex);
        File.WriteAllBytes(outputPath, bytes);
    }

    /// <summary>
    /// Exports a full multi-section BetterNotes notebook as a Microsoft OneNote Notebook Package (.onepkg)
    /// CAB archive containing one .one section file per section.
    /// When opened in Microsoft OneNote Desktop, OneNote unpacks all sections and automatically creates
    /// its native Open Notebook.onetoc2 index.
    /// </summary>
    public static void WriteOnePkgFile(
        string outputPath,
        IReadOnlyList<OneNoteExportSectionInput> sections,
        string? notebookColorHex = null)
    {
        var nonEmptySections = sections.Where(s => s.Pages.Count > 0).ToList();
        if (nonEmptySections.Count == 0)
        {
            throw new InvalidOperationException("At least one section with pages is required to export a OneNote package (.onepkg).");
        }

        string? outDir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"BetterNotes_OnePkgBuild_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var cabFiles = new List<string>(nonEmptySections.Count);

            foreach (var sec in nonEmptySections)
            {
                string safeBase = SanitizeOnePkgSectionFileName(sec.Name);
                string candidate = safeBase;
                int suffix = 2;
                while (!usedNames.Add(candidate + ".one"))
                {
                    candidate = $"{safeBase} ({suffix++})";
                }

                string fileName = candidate + ".one";
                byte[] oneBytes = BuildOneSectionBytes(sec.Pages, sectionColorHex: sec.ColorHex);
                File.WriteAllBytes(Path.Combine(tempDir, fileName), oneBytes);
                cabFiles.Add(fileName);
            }

            const string tempPkgName = "package.onepkg";
            string ddfPath = Path.Combine(tempDir, "package.ddf");
            var ddf = new StringBuilder();
            ddf.AppendLine(".OPTION EXPLICIT");
            ddf.AppendLine($".Set CabinetNameTemplate={tempPkgName}");
            ddf.AppendLine(".Set DiskDirectoryTemplate=.");
            ddf.AppendLine(".Set CompressionType=MSZIP");
            ddf.AppendLine(".Set Cabinet=on");
            ddf.AppendLine(".Set Compress=on");
            ddf.AppendLine(".Set MaxDiskSize=0");
            ddf.AppendLine(".Set InfFileName=NUL");
            ddf.AppendLine(".Set RptFileName=NUL");
            foreach (string f in cabFiles)
            {
                ddf.AppendLine($"\"{f}\" \"{f}\"");
            }

            // makecab.exe reads .ddf files using the local ANSI codepage (no UTF-8 BOM).
            File.WriteAllText(ddfPath, ddf.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            string makecabExe = Path.Combine(Environment.SystemDirectory, "makecab.exe");
            if (!File.Exists(makecabExe))
            {
                makecabExe = "makecab.exe";
            }

            var psi = new ProcessStartInfo
            {
                FileName = makecabExe,
                Arguments = "/F \"package.ddf\"",
                WorkingDirectory = tempDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var proc = Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to launch makecab.exe to create .onepkg archive.");
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            if (!proc.WaitForExit(60_000))
            {
                try { proc.Kill(); } catch { }
                throw new TimeoutException("Timed out while creating OneNote .onepkg package.");
            }

            string builtPkgPath = Path.Combine(tempDir, tempPkgName);
            if (proc.ExitCode != 0 || !File.Exists(builtPkgPath))
            {
                throw new IOException($"makecab.exe failed (exit {proc.ExitCode}) while creating .onepkg package: {stderr} {stdout}".Trim());
            }

            File.Copy(builtPkgPath, outputPath, overwrite: true);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static string SanitizeOnePkgSectionFileName(string? raw)
    {
        string name = string.IsNullOrWhiteSpace(raw) ? "Section" : raw.Trim();
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            // Keep clean ASCII/printable characters compatible with makecab.exe .ddf & Windows filenames
            if (Array.IndexOf(invalid, c) >= 0 || c == '"' || c == '%' || c == '^' || c < 32 || c > 126)
            {
                sb.Append(c switch
                {
                    'ä' => "ae",
                    'ö' => "oe",
                    'ü' => "ue",
                    'Ä' => "Ae",
                    'Ö' => "Oe",
                    'Ü' => "Ue",
                    'ß' => "ss",
                    _ => '_'
                });
            }
            else
            {
                sb.Append(c);
            }
        }
        string cleaned = sb.ToString().Trim().TrimEnd('.');
        if (cleaned.Length > 60) cleaned = cleaned[..60].Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(cleaned) ? "Section" : cleaned;
    }

    private static uint? TryParseHexToColorRef(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        string s = hex.Trim().TrimStart('#');
        if (s.Length == 8) s = s[2..];
        if (s.Length != 6) return null;
        if (!byte.TryParse(s[0..2], System.Globalization.NumberStyles.HexNumber, null, out byte r)) return null;
        if (!byte.TryParse(s[2..4], System.Globalization.NumberStyles.HexNumber, null, out byte g)) return null;
        if (!byte.TryParse(s[4..6], System.Globalization.NumberStyles.HexNumber, null, out byte b)) return null;
        return (uint)(r | (g << 8) | (b << 16));
    }

    // ==================== SECTION METADATA OBJECT SPACE ====================

    private static (ulong Stp, uint Cb) BuildSectionMetadataObjectSpace(
        StoreWriter writer,
        Guid sectionOsidGuid,
        Guid sectionObjGuid,
        IReadOnlyList<Guid> pageOsids,
        IReadOnlyList<Guid> pageEntityGuids,
        IReadOnlyList<OneNoteExportPageInput> pages,
        string? sectionColorHex = null)
    {
        var group = new ObjectGroupBuilder(sectionObjGuid);

        // Register Page OSIDs in GlobalIdTable so PageSeriesNode can reference them via OSIDs stream
        var pageOsidCompacts = new List<uint>(pageOsids.Count);
        foreach (var pgGuid in pageOsids)
        {
            uint gIdx = group.RegisterExternalGuid(pgGuid);
            pageOsidCompacts.Add(MakeCompactId(1, gIdx));
        }

        uint oidSectionNode = group.AllocCompactId(explicitN: 0x0A);
        uint oidSectionMeta = group.AllocCompactId(explicitN: 0x0B);
        uint oidPageSeries = group.AllocCompactId(explicitN: 0x0C);
        group.AddRootRef(oidSectionNode);
        group.AddRootRef(oidSectionMeta);

        var pageMetaOids = new List<uint>(pages.Count);
        long nowFileTime = DateTime.UtcNow.ToFileTimeUtc();

        for (int i = 0; i < pages.Count; i++)
        {
            var page = pages[i];
            uint oidPm = group.AllocCompactId();
            pageMetaOids.Add(oidPm);

            string safeTitle = string.IsNullOrWhiteSpace(page.Title) ? "Untitled Page" : page.Title.Trim();
            byte[] pmBlob = EncodePropSet(
                oidRefs: [],
                osidRefs: [],
                props:
                [
                    PropUtf16Null(PropCachedTitleString, safeTitle),
                    PropBytes(PropNotebookManagementEntityGuid, pageEntityGuids[i].ToByteArray()),
                    PropUInt32(PropPageLevel, 1u + (uint)Math.Clamp(page.IndentLevel, 0, 2)),
                    PropUInt32(PropSchemaRevRead, 0x28u),
                    PropUInt32(PropSchemaRevWrite, 0x28u),
                    PropUInt64(PropTopologyCreationTimeStamp, (ulong)page.CreatedAtUtc.ToFileTimeUtc())
                ]);
            group.AddObject(writer, oidPm, JcidPageMetaData, flags: 0x00, oidRefs: [], propSetBlob: pmBlob);
        }

        // SectionMetaData (0x00020031)
        var smProps = new List<(uint PropId, byte[] Data, bool BoolVal)>
        {
            PropUInt32(PropSchemaRevRead, 0x28u),
            PropUInt32(PropSchemaRevWrite, 0x28u)
        };
        if (TryParseHexToColorRef(sectionColorHex) is uint secColorRef)
        {
            smProps.Add(PropUInt32(PropSectionColor, secColorRef));
        }
        byte[] smBlob = EncodePropSet(
            oidRefs: [],
            osidRefs: [],
            props: smProps);
        group.AddObject(writer, oidSectionMeta, JcidSectionMetaData, flags: 0x00, oidRefs: [], propSetBlob: smBlob);

        // SectionNode (0x00060007) -> child PageSeriesNode
        uint[] secOidRefs = [oidPageSeries];
        byte[] secBlob = EncodePropSet(
            oidRefs: secOidRefs,
            osidRefs: [],
            props:
            [
                PropBytes(PropNotebookManagementEntityGuid, Guid.NewGuid().ToByteArray()),
                PropUInt64(PropTopologyCreationTimeStamp, (ulong)nowFileTime),
                PropOidArray(PropElementChildNodes, 1)
            ]);
        group.AddObject(writer, oidSectionNode, JcidSectionNode, flags: 0x01, oidRefs: secOidRefs, propSetBlob: secBlob);

        // PageSeriesNode (0x00060008) -> OSIDs for pages + OIDs for PageMetaData
        byte[] psBlob = EncodePropSet(
            oidRefs: pageMetaOids,
            osidRefs: pageOsidCompacts,
            props:
            [
                PropOsidArray(PropChildGraphSpaceNodes, (uint)pageOsidCompacts.Count),
                PropBytes(PropNotebookManagementEntityGuid, Guid.NewGuid().ToByteArray()),
                PropUInt64(PropTopologyCreationTimeStamp, (ulong)nowFileTime),
                PropOidArray(PropMetaDataAboveGraphSpace, (uint)pageMetaOids.Count)
            ]);
        group.AddObject(writer, oidPageSeries, JcidPageSeriesNode, flags: 0x03, oidRefs: pageMetaOids, propSetBlob: psBlob);

        var (objGroupRef, depOverridesCrc) = group.WriteObjectGroupList(writer);

        // RevisionManifestList for Section Metadata OSID
        var revGuid = Guid.NewGuid();
        var revNodes = new List<byte[]>
        {
            EncodeFileNode(FndRevisionManifestListStart, 0, 0, 0, MakeRevisionListStartBody(sectionOsidGuid)),
            EncodeFileNode(FndRevisionManifestStart6, 0, 0, 0, MakeRevisionManifestStart6Body(revGuid, revisionRole: 1)),
            EncodeFileNode(FndObjectGroupListReference, 2, objGroupRef.Stp, objGroupRef.Cb, MakeExGuidBytes(group.GroupIdGuid, 1)),
            EncodeFileNode(FndObjectInfoDependencyOverrides, 1, ulong.MaxValue, 0, MakeEmptyDependencyOverridesBody(depOverridesCrc)),
            EncodeFileNode(FndRootObjectReference3, 0, 0, 0, MakeRootObjectRef3Body(sectionObjGuid, 0x0A, rootRole: 1)),
            EncodeFileNode(FndRootObjectReference3, 0, 0, 0, MakeRootObjectRef3Body(sectionObjGuid, 0x0B, rootRole: 2)),
            EncodeFileNode(FndRevisionManifestEnd, 0, 0, 0, [])
        };
        var revListRef = writer.WriteFileNodeList(revNodes);

        // ObjectSpaceManifestList for Section Metadata OSID
        var osNodes = new List<byte[]>
        {
            EncodeFileNode(FndObjectSpaceManifestListStart, 0, 0, 0, MakeExGuidBytes(sectionOsidGuid, 1)),
            EncodeFileNode(FndRevisionManifestListReference, 2, revListRef.Stp, revListRef.Cb, [])
        };
        return writer.WriteFileNodeList(osNodes);
    }

    // ==================== PAGE OBJECT SPACE ====================

    private static (ulong Stp, uint Cb) BuildPageObjectSpace(
        StoreWriter writer,
        Guid pageOsidGuid,
        Guid pageEntityGuid,
        OneNoteExportPageInput input,
        Func<byte[], Guid> writeBlob)
    {
        var pageObjGuid = Guid.NewGuid();
        var group = new ObjectGroupBuilder(pageObjGuid);

        uint oidPageManifest = group.AllocCompactId(explicitN: 0x0A);
        uint oidPageMeta = group.AllocCompactId(explicitN: 0x0B);
        uint oidRevMeta = group.AllocCompactId(explicitN: 0x0C);
        uint oidPageNode = group.AllocCompactId(explicitN: 0x0E);
        uint oidAuthor = group.AllocCompactId(explicitN: 0x0F);

        group.AddRootRef(oidPageManifest);
        group.AddRootRef(oidPageMeta);
        group.AddRootRef(oidRevMeta);

        uint lastModTime32 = ToOneNoteTime32(DateTime.UtcNow);
        uint createdTime32 = ToOneNoteTime32(input.CreatedAtUtc);
        ulong nowFileTime = (ulong)DateTime.UtcNow.ToFileTimeUtc();
        ulong createdFileTime = (ulong)input.CreatedAtUtc.ToFileTimeUtc();
        string safeTitle = string.IsNullOrWhiteSpace(input.Title) ? "Untitled Page" : input.Title.Trim();

        // ReadOnly Author objects (0x00120001) referenced by RevisionMetaData, PageNode, and OutlineElements
        byte[] authorBlob = EncodePropSet([], [],
        [
            PropUtf16Null(PropAuthorInitials, "BN"),
            PropUtf16Null(PropAuthorName, "BetterNotes"),
            PropUtf16Null(PropAuthorExtended, string.Empty)
        ]);
        group.AddObject(writer, oidAuthor, JcidAuthor, flags: 0x00, oidRefs: [], propSetBlob: authorBlob);

        // PageMetaData (0x00020030) — rootRole=2 of Page ObjectSpace (omit HasVersionPages since there is no VersionHistoryObjectSpace!)
        byte[] pageMetaBlob = EncodePropSet([], [],
        [
            PropUtf16Null(PropCachedTitleString, safeTitle),
            PropBytes(PropNotebookManagementEntityGuid, pageEntityGuid.ToByteArray()),
            PropUInt32(PropPageLevel, 1u + (uint)Math.Clamp(input.IndentLevel, 0, 2)),
            PropUInt32(PropSchemaRevRead, 0x28u),
            PropUInt32(PropSchemaRevWrite, 0x28u),
            PropUInt64(PropTopologyCreationTimeStamp, createdFileTime)
        ]);
        group.AddObject(writer, oidPageMeta, JcidPageMetaData, flags: 0x00, oidRefs: [], propSetBlob: pageMetaBlob);

        // RevisionMetaData (0x00020044) — rootRole=4, references Author via AuthorMostRecent (0x20001D79)
        uint[] revMetaOidRefs = [oidAuthor];
        byte[] revMetaBlob = EncodePropSet(revMetaOidRefs, [],
        [
            PropOid(PropAuthorMostRecent),
            PropUInt64(PropRevisionModifiedTime, nowFileTime)
        ]);
        group.AddObject(writer, oidRevMeta, JcidRevisionMetaData, flags: 0x01, oidRefs: revMetaOidRefs, propSetBlob: revMetaBlob);

        // Style caches so identical ReadOnly ParagraphStyles & TextRunStyles (both 0x0012004D) are cleanly deduplicated
        var paraStyleCache = new Dictionary<string, uint>();
        var charStyleCache = new Dictionary<string, uint>();

        uint GetOrCreateParagraphStyle(string styleId, string font, double sizeDip, uint colorArgb, uint hlArgb, bool bold, bool italic, bool underline, bool strike, bool sup, bool sub, bool useAutoColor = false)
        {
            string normFont = string.IsNullOrWhiteSpace(font) ? "Calibri" : font.Trim();
            ushort halfPts = (ushort)Math.Clamp(Math.Round(sizeDip * (72.0 / 96.0) * 2.0), 12, 200);
            uint colRef = useAutoColor ? 0xFF000000u : ArgbToColorRef(colorArgb);
            uint hlRef = (hlArgb >> 24) > 0 ? ArgbToColorRef(hlArgb) : 0xFF000000u;
            string key = $"{styleId}|{normFont}|{halfPts}|{colRef:X8}|{hlRef:X8}|{bold}|{italic}|{underline}|{strike}|{sup}|{sub}";
            if (paraStyleCache.TryGetValue(key, out uint existing)) return existing;

            uint oid = EmitParagraphStyle(writer, group, styleId, normFont, halfPts, colRef, hlRef, bold, italic, underline, strike, sup, sub);
            paraStyleCache[key] = oid;
            return oid;
        }

        uint GetOrCreateDefaultRunStyle(uint langId = 1033u)
        {
            string key = $"DEFAULT_RUN|{langId}";
            if (charStyleCache.TryGetValue(key, out uint existing)) return existing;

            uint oid = EmitDefaultTextRunStyle(writer, group, langId);
            charStyleCache[key] = oid;
            return oid;
        }

        uint GetOrCreateCharacterStyle(string font, double sizeDip, uint colorArgb, uint hlArgb, bool bold, bool italic, bool underline, bool strike, bool sup, bool sub)
        {
            string normFont = string.IsNullOrWhiteSpace(font) ? "Calibri" : font.Trim();
            ushort halfPts = (ushort)Math.Clamp(Math.Round(sizeDip * (72.0 / 96.0) * 2.0), 12, 200);
            uint colRef = ArgbToColorRef(colorArgb);
            uint hlRef = (hlArgb >> 24) > 0 ? ArgbToColorRef(hlArgb) : 0xFF000000u;
            string key = $"{normFont}|{halfPts}|{colRef:X8}|{hlRef:X8}|{bold}|{italic}|{underline}|{strike}|{sup}|{sub}";
            if (charStyleCache.TryGetValue(key, out uint existing)) return existing;

            uint oid = EmitCharacterStyle(writer, group, normFont, halfPts, colRef, hlRef, bold, italic, underline, strike, sup, sub);
            charStyleCache[key] = oid;
            return oid;
        }

        // PageTitle style + PageDateTime style & TitleNode (matching [MS-ONE] 2.1.16 & 3.1)
        uint oidTitleParaStyle = GetOrCreateParagraphStyle("PageTitle", "Calibri Light", 26.67, 0xFF000000u, 0u, false, false, false, false, false, false, useAutoColor: true);
        uint oidTitleRunStyle = GetOrCreateDefaultRunStyle(1033u);
        uint oidTitleRt = group.AllocCompactId();
        uint[] titleRtOids = [oidTitleParaStyle, oidTitleRunStyle];
        group.AddObject(writer, oidTitleRt, JcidRichTextOeNode, flags: 0x01, oidRefs: titleRtOids, propSetBlob: EncodePropSet(
            oidRefs: titleRtOids,
            osidRefs: [],
            props:
            [
                PropUInt32(PropLastModifiedTime, lastModTime32),
                PropOid(PropParagraphStyleRef),
                PropBool(PropIsTitleText, true),
                PropUInt16(PropRichEditTextLangId, 1033),
                PropOidArray(PropTextRunFormatting, 1),
                PropRichText(safeTitle)
            ]));

        uint oidTitleOe = group.AllocCompactId();
        uint[] titleOeOids = [oidAuthor, oidAuthor, oidTitleRt];
        group.AddObject(writer, oidTitleOe, JcidOutlineElementNode, flags: 0x01, oidRefs: titleOeOids, propSetBlob: EncodePropSet(
            oidRefs: titleOeOids,
            osidRefs: [],
            props:
            [
                PropUInt32(PropLastModifiedTime, lastModTime32),
                PropOid(PropAuthorMostRecent),
                PropOid(PropAuthorOriginal),
                PropUInt32(PropCreationTimeStamp, createdTime32),
                PropByte(PropOutlineElementChildLevel, 1),
                PropOidArray(PropContentChildNodes, 1),
                PropBool(PropCannotBeSelected, true),
                PropBool(PropIsTitleText, true)
            ]));

        uint oidTitleOutline = group.AllocCompactId();
        uint[] titleOutlineOids = [oidTitleOe];
        group.AddObject(writer, oidTitleOutline, JcidOutlineNode, flags: 0x01, oidRefs: titleOutlineOids, propSetBlob: EncodePropSet(
            oidRefs: titleOutlineOids,
            osidRefs: [],
            props:
            [
                PropUInt32(PropLastModifiedTime, lastModTime32),
                PropOidArray(PropElementChildNodes, 1),
                PropBytes(PropRgOutlineIndentDistance, StandardListSpacingMu),
                PropByte(PropOutlineElementChildLevel, 1),
                PropByte(PropBodyTextAlignment, 0),
                PropFloat(PropLayoutMaxHeight, 0.6f),
                PropBool(PropDescendantsCannotBeMoved, true),
                PropBool(PropCannotBeSelected, true),
                PropBool(PropIsTitleText, true),
                PropBool(PropEnforceOutlineStructure, true),
                PropFloat(PropLayoutMinimumOutlineWidth, 4.5f),
                PropBool(PropLayoutTightAlignment, true),
                PropUInt32(PropLayoutAlignmentInParent, 0u),
                PropUInt32(PropLayoutAlignmentSelf, 0x0Cu)
            ]));

        // Second child of TitleNode: standard OneNote Page Date & Time outline ([MS-ONE] 2.1.16 & 3.1)
        uint oidDateParaStyle = GetOrCreateParagraphStyle("PageDateTime", "Calibri", 13.33, 0xFF767676u, 0u, false, false, false, false, false, false);
        var localCreated = input.CreatedAtUtc.ToLocalTime();
        string dateText = localCreated.ToString("dddd, d. MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture);
        string timeText = localCreated.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);

        uint oidDateRt = group.AllocCompactId();
        uint[] dateRtOids = [oidDateParaStyle, oidTitleRunStyle];
        group.AddObject(writer, oidDateRt, JcidRichTextOeNode, flags: 0x01, oidRefs: dateRtOids, propSetBlob: EncodePropSet(
            oidRefs: dateRtOids,
            osidRefs: [],
            props:
            [
                PropUInt32(PropLastModifiedTime, createdTime32),
                PropOid(PropParagraphStyleRef),
                PropBool(PropIsReadOnly, true),
                PropUInt32(PropLayoutAlignmentInParent, 1u),
                PropUInt32(PropLayoutAlignmentSelf, 0x0Cu),
                PropBool(PropLayoutTightLayout, true),
                PropBool(PropIsBoilerText, true),
                PropBool(PropDeletable, true),
                PropBool(PropIsTitleDate, true),
                PropUInt16(PropRichEditTextLangId, 1033),
                PropRichText(dateText),
                PropOidArray(PropTextRunFormatting, 1)
            ]));

        uint oidDateOe = group.AllocCompactId();
        uint[] dateOeOids = [oidAuthor, oidAuthor, oidDateRt];
        group.AddObject(writer, oidDateOe, JcidOutlineElementNode, flags: 0x01, oidRefs: dateOeOids, propSetBlob: EncodePropSet(
            oidRefs: dateOeOids,
            osidRefs: [],
            props:
            [
                PropUInt32(PropLastModifiedTime, createdTime32),
                PropOid(PropAuthorMostRecent),
                PropOid(PropAuthorOriginal),
                PropUInt32(PropCreationTimeStamp, createdTime32),
                PropByte(PropOutlineElementChildLevel, 1),
                PropOidArray(PropContentChildNodes, 1),
                PropBool(PropCannotBeSelected, true),
                PropBool(PropDeletable, true),
                PropBool(PropOutlineElementRtl, false)
            ]));

        uint oidTimeRt = group.AllocCompactId();
        uint[] timeRtOids = [oidDateParaStyle, oidTitleRunStyle];
        group.AddObject(writer, oidTimeRt, JcidRichTextOeNode, flags: 0x01, oidRefs: timeRtOids, propSetBlob: EncodePropSet(
            oidRefs: timeRtOids,
            osidRefs: [],
            props:
            [
                PropUInt32(PropLastModifiedTime, createdTime32),
                PropOid(PropParagraphStyleRef),
                PropBool(PropIsReadOnly, true),
                PropUInt32(PropLayoutAlignmentInParent, 1u),
                PropUInt32(PropLayoutAlignmentSelf, 0x0Cu),
                PropBool(PropLayoutTightLayout, true),
                PropBool(PropIsBoilerText, true),
                PropBool(PropDeletable, true),
                PropBool(PropIsTitleTime, true),
                PropUInt16(PropRichEditTextLangId, 1033),
                PropRichText(timeText),
                PropOidArray(PropTextRunFormatting, 1)
            ]));

        uint oidTimeOe = group.AllocCompactId();
        uint[] timeOeOids = [oidAuthor, oidAuthor, oidTimeRt];
        group.AddObject(writer, oidTimeOe, JcidOutlineElementNode, flags: 0x01, oidRefs: timeOeOids, propSetBlob: EncodePropSet(
            oidRefs: timeOeOids,
            osidRefs: [],
            props:
            [
                PropUInt32(PropLastModifiedTime, createdTime32),
                PropOid(PropAuthorMostRecent),
                PropOid(PropAuthorOriginal),
                PropUInt32(PropCreationTimeStamp, createdTime32),
                PropByte(PropOutlineElementChildLevel, 1),
                PropOidArray(PropContentChildNodes, 1),
                PropBool(PropCannotBeSelected, true),
                PropBool(PropDeletable, true),
                PropBool(PropOutlineElementRtl, false)
            ]));

        uint oidDateOutline = group.AllocCompactId();
        uint[] dateOutlineOids = [oidDateOe, oidTimeOe];
        group.AddObject(writer, oidDateOutline, JcidOutlineNode, flags: 0x01, oidRefs: dateOutlineOids, propSetBlob: EncodePropSet(
            oidRefs: dateOutlineOids,
            osidRefs: [],
            props:
            [
                PropUInt32(PropLastModifiedTime, lastModTime32),
                PropOidArray(PropElementChildNodes, 2),
                PropBytes(PropRgOutlineIndentDistance, StandardListSpacingMu),
                PropByte(PropOutlineElementChildLevel, 1),
                PropByte(PropBodyTextAlignment, 0),
                PropFloat(PropLayoutMaxHeight, 0.6f),
                PropBool(PropIsTitleDate, true),
                PropBool(PropLayoutTightLayout, true),
                PropBool(PropCannotBeSelected, true),
                PropBool(PropIsReadOnly, true),
                PropBool(PropDeletable, true),
                PropUInt32(PropLayoutAlignmentInParent, 0u),
                PropUInt32(PropLayoutAlignmentSelf, 0x0Cu)
            ]));

        uint oidTitleNode = group.AllocCompactId();
        uint[] titleNodeOids = [oidTitleOutline, oidDateOutline];
        group.AddObject(writer, oidTitleNode, JcidTitleNode, flags: 0x01, oidRefs: titleNodeOids, propSetBlob: EncodePropSet(
            oidRefs: titleNodeOids,
            osidRefs: [],
            props:
            [
                PropUInt32(PropLastModifiedTime, lastModTime32),
                PropFloat(PropOffsetFromParentHoriz, 0f),
                PropFloat(PropOffsetFromParentVert, 0f),
                PropUInt32(PropLayoutAlignmentInParent, 0x0009000Cu),
                PropUInt32(PropLayoutAlignmentSelf, 0u),
                PropUInt32(PropLayoutCollisionPriority, 0u),
                PropOidArray(PropElementChildNodes, 2)
            ]));

        var pageChildOids = new List<uint>();
        var doc = input.Document;

        // 1. Export Embedded PDFs (Original .pdf attachment + Printout PNG ImageNodes linked via 0x200035C1!)
        foreach (var pdf in doc.PdfPlacements)
        {
            if (!input.ResolvedPdfs.TryGetValue(pdf.Id, out var pdfData) || pdfData.PdfBytes.Length < 8)
            {
                continue;
            }

            Guid pdfBlobGuid = writeBlob(pdfData.PdfBytes);
            uint oidPdfFileData = group.AllocCompactId();
            group.AddFileData3Ref(oidPdfFileData, JcidEmbeddedFileData, pdfBlobGuid, ".pdf");

            Guid iconBlobGuid = writeBlob(MinimalPdfIconPng);
            uint oidIconData = group.AllocCompactId();
            group.AddFileData3Ref(oidIconData, JcidPictureFileData, iconBlobGuid, ".png");

            uint oidEmbeddedFile = group.AllocCompactId();
            string pdfFileName = (string.IsNullOrWhiteSpace(pdfData.FileName) ? "document.pdf" : pdfData.FileName)
                .Replace("\r", string.Empty)
                .Replace("\n", string.Empty);
            uint[] efOids = [oidPdfFileData, oidIconData];
            group.AddObject(writer, oidEmbeddedFile, JcidEmbeddedFileNode, flags: 0x01, oidRefs: efOids, propSetBlob: EncodePropSet(
                oidRefs: efOids,
                osidRefs: [],
                props:
                [
                    PropUInt32(PropLastModifiedTime, lastModTime32),
                    PropOid(PropEmbeddedFileContainer),
                    PropFloat(PropPictureWidth, 0.667f),
                    PropFloat(PropPictureHeight, 0.667f),
                    PropOid(PropPictureContainer),
                    PropUInt32(PropLanguageId32, 1033u),
                    PropUtf16Null(PropEmbeddedFileName, pdfFileName),
                    PropUtf16Null(PropRichEditTextUnicode, pdfFileName),
                    PropUtf16Null(PropSourceFilepath, pdfFileName),
                    PropUInt32(PropLayoutAlignmentInParent, 1u),
                    PropUInt32(PropLayoutAlignmentSelf, 1u)
                ]));

            uint oidPdfOe = group.AllocCompactId();
            uint[] pdfOeOids = [oidAuthor, oidAuthor, oidEmbeddedFile];
            group.AddObject(writer, oidPdfOe, JcidOutlineElementNode, flags: 0x01, oidRefs: pdfOeOids, propSetBlob: EncodePropSet(
                oidRefs: pdfOeOids,
                osidRefs: [],
                props:
                [
                    PropUInt32(PropLastModifiedTime, lastModTime32),
                    PropOid(PropAuthorMostRecent),
                    PropOid(PropAuthorOriginal),
                    PropUInt32(PropCreationTimeStamp, createdTime32),
                    PropByte(PropOutlineElementChildLevel, 1),
                    PropOidArray(PropContentChildNodes, 1)
                ]));

            float attachX = (float)Math.Max(0.5, pdf.OriginX * DipToHalfInch);
            float attachY = (float)Math.Max(1.0, (pdf.OriginY - 64.0) * DipToHalfInch);
            uint oidPdfOutline = group.AllocCompactId();
            uint[] pdfOutlineOids = [oidPdfOe];
            group.AddObject(writer, oidPdfOutline, JcidOutlineNode, flags: 0x01, oidRefs: pdfOutlineOids, propSetBlob: EncodePropSet(
                oidRefs: pdfOutlineOids,
                osidRefs: [],
                props:
                [
                    PropUInt32(PropLastModifiedTime, lastModTime32),
                    PropOidArray(PropElementChildNodes, 1),
                    PropBytes(PropRgOutlineIndentDistance, StandardListSpacingMu),
                    PropByte(PropOutlineElementChildLevel, 1),
                    PropByte(PropBodyTextAlignment, 0),
                    PropFloat(PropLayoutMaxWidth, 8f),
                    PropFloat(PropLayoutMaxHeight, 0.7f),
                    PropFloat(PropOffsetFromParentHoriz, attachX),
                    PropFloat(PropOffsetFromParentVert, attachY),
                    PropUInt32(PropLayoutAlignmentSelf, 9u)
                ]));
            pageChildOids.Add(oidPdfOutline);

            // Emit one ImageNode per rendered PDF printout page, linked to the SAME pdfBlobGuid via PropPrintoutSourceRef!
            if (pdfData.PrintoutPages.Count > 0)
            {
                uint oidPrintoutSrc = group.AllocCompactId();
                group.AddFileData3Ref(oidPrintoutSrc, JcidPrintoutSourceData, pdfBlobGuid, ".pdf");
                string stem = Path.GetFileNameWithoutExtension(pdfFileName);

                for (int pIdx = 0; pIdx < pdfData.PrintoutPages.Count; pIdx++)
                {
                    var (pngBytes, px, py, pw, ph) = pdfData.PrintoutPages[pIdx];
                    if (pngBytes == null || pngBytes.Length < 16) continue;

                    Guid pngGuid = writeBlob(pngBytes);
                    uint oidPicData = group.AllocCompactId();
                    group.AddFileData3Ref(oidPicData, JcidPictureFileData, pngGuid, ".png");

                    float hx = (float)Math.Max(0.0, px * DipToHalfInch);
                    float hy = (float)Math.Max(0.0, py * DipToHalfInch);
                    float hw = (float)Math.Max(1.0, pw * DipToHalfInch);
                    float hh = (float)Math.Max(1.0, ph * DipToHalfInch);

                    uint oidImgNode = group.AllocCompactId();
                    uint[] imgOids = [oidPrintoutSrc, oidPicData];
                    group.AddObject(writer, oidImgNode, JcidImageNode, flags: 0x01, oidRefs: imgOids, propSetBlob: EncodePropSet(
                        oidRefs: imgOids,
                        osidRefs: [],
                        props:
                        [
                            PropUInt32(PropLastModifiedTime, lastModTime32),
                            PropUtf16Null(PropImageFilename, $"{stem}_{pIdx + 1}.pdf"),
                            PropUInt32(PropLanguageId32, 1033u),
                            PropBool(PropIsLayoutSizeSetByUser, true),
                            PropFloat(PropLayoutMaxWidth, hw),
                            PropFloat(PropLayoutMaxHeight, hh),
                            PropOid(PropPrintoutSourceRef),
                            PropFloat(PropPictureWidth, hw),
                            PropFloat(PropPictureHeight, hh),
                            PropOid(PropPictureContainer),
                            PropFloat(PropOffsetFromParentHoriz, hx),
                            PropFloat(PropOffsetFromParentVert, hy),
                            PropUInt32(PropLayoutAlignmentSelf, 9u)
                        ]));
                    pageChildOids.Add(oidImgNode);
                }
            }
        }

        // 2. Export Standalone Images
        foreach (var img in doc.Images)
        {
            if (!input.ResolvedImages.TryGetValue(img.Id, out var imgBytes) || imgBytes.Length < 8)
            {
                continue;
            }

            string ext = Import.OneNoteBinaryParser.DetectImageExtension(imgBytes) ?? ".png";
            Guid blobGuid = writeBlob(imgBytes);
            uint oidPicData = group.AllocCompactId();
            group.AddFileData3Ref(oidPicData, JcidPictureFileData, blobGuid, ext);

            float hx = (float)Math.Max(0.0, img.X * DipToHalfInch);
            float hy = (float)Math.Max(0.0, img.Y * DipToHalfInch);
            float hw = (float)Math.Max(0.5, img.Width * DipToHalfInch);
            float hh = (float)Math.Max(0.5, img.Height * DipToHalfInch);
            string fileName = string.IsNullOrWhiteSpace(img.FileName) ? $"image{ext}" : img.FileName;

            uint oidImgNode = group.AllocCompactId();
            uint[] imgOids = [oidPicData];
            group.AddObject(writer, oidImgNode, JcidImageNode, flags: 0x01, oidRefs: imgOids, propSetBlob: EncodePropSet(
                oidRefs: imgOids,
                osidRefs: [],
                props:
                [
                    PropUInt32(PropLastModifiedTime, lastModTime32),
                    PropUtf16Null(PropImageFilename, fileName),
                    PropUInt32(PropLanguageId32, 1033u),
                    PropBool(PropIsLayoutSizeSetByUser, true),
                    PropFloat(PropLayoutMaxWidth, hw),
                    PropFloat(PropLayoutMaxHeight, hh),
                    PropFloat(PropPictureWidth, hw),
                    PropFloat(PropPictureHeight, hh),
                    PropOid(PropPictureContainer),
                    PropFloat(PropOffsetFromParentHoriz, hx),
                    PropFloat(PropOffsetFromParentVert, hy),
                    PropUInt32(PropLayoutAlignmentSelf, 9u)
                ]));
            pageChildOids.Add(oidImgNode);
        }

        // 3. Export Rich Text Boxes (with full per-run TextRunIndex + TextRunFormatting!)
        foreach (var note in doc.TextNotes)
        {
            var paragraphs = note.GetEffectiveParagraphs();
            var oeOids = new List<uint>();

            foreach (var para in paragraphs)
            {
                var nonEmptyRuns = para.Runs.Where(r => !string.IsNullOrEmpty(r.Text)).ToList();
                string lineText = string.Concat(nonEmptyRuns.Select(r => r.Text));
                if (string.IsNullOrEmpty(lineText) && paragraphs.Count == 1) continue;

                var primaryRun = nonEmptyRuns.FirstOrDefault() ?? para.Runs.FirstOrDefault();
                string baseFont = string.IsNullOrWhiteSpace(primaryRun?.FontFamily) ? note.FontFamily : primaryRun.FontFamily;
                double baseSizeDip = primaryRun?.FontSize > 4 ? primaryRun.FontSize : note.FontSize;
                uint baseColor = primaryRun?.ColorArgb ?? note.ColorArgb;
                uint baseHl = primaryRun?.HighlightArgb ?? 0u;
                bool baseBold = primaryRun?.Bold ?? false;
                bool baseItalic = primaryRun?.Italic ?? false;
                bool baseUnderline = primaryRun?.Underline ?? false;
                bool baseStrike = primaryRun?.Strikethrough ?? false;
                bool baseSup = primaryRun?.Script == TextScriptKind.Superscript;
                bool baseSub = primaryRun?.Script == TextScriptKind.Subscript;

                uint oidParaStyle = GetOrCreateParagraphStyle("p", baseFont, baseSizeDip, baseColor, baseHl, baseBold, baseItalic, baseUnderline, baseStrike, baseSup, baseSub);

                var charStyleOids = new List<uint>();
                var runSplitOffsets = new List<uint>();
                if (nonEmptyRuns.Count <= 1)
                {
                    charStyleOids.Add(GetOrCreateCharacterStyle(baseFont, baseSizeDip, baseColor, baseHl, baseBold, baseItalic, baseUnderline, baseStrike, baseSup, baseSub));
                }
                else
                {
                    uint charCursor = 0;
                    for (int rIdx = 0; rIdx < nonEmptyRuns.Count; rIdx++)
                    {
                        var r = nonEmptyRuns[rIdx];
                        string rf = string.IsNullOrWhiteSpace(r.FontFamily) ? note.FontFamily : r.FontFamily;
                        double rs = r.FontSize > 4 ? r.FontSize : note.FontSize;
                        uint rc = r.ColorArgb != 0 ? r.ColorArgb : note.ColorArgb;
                        charStyleOids.Add(GetOrCreateCharacterStyle(rf, rs, rc, r.HighlightArgb, r.Bold, r.Italic, r.Underline, r.Strikethrough, r.Script == TextScriptKind.Superscript, r.Script == TextScriptKind.Subscript));
                        charCursor += (uint)r.Text.Length;
                        if (rIdx < nonEmptyRuns.Count - 1)
                        {
                            runSplitOffsets.Add(charCursor);
                        }
                    }
                }

                var rtOidRefs = new List<uint>(1 + charStyleOids.Count) { oidParaStyle };
                rtOidRefs.AddRange(charStyleOids);

                var rtProps = new List<(uint PropId, byte[] Data, bool BoolVal)>
                {
                    PropUInt32(PropLastModifiedTime, lastModTime32),
                    PropOid(PropParagraphStyleRef),
                    PropUInt16(PropRichEditTextLangId, 1033),
                    PropOidArray(PropTextRunFormatting, (uint)charStyleOids.Count),
                    PropRichText(lineText)
                };
                if (runSplitOffsets.Count > 0)
                {
                    var idxBytes = new byte[runSplitOffsets.Count * 4];
                    for (int k = 0; k < runSplitOffsets.Count; k++)
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(idxBytes.AsSpan(k * 4, 4), runSplitOffsets[k]);
                    }
                    rtProps.Add(PropBytes(PropTextRunIndex, idxBytes));
                }

                uint oidRt = group.AllocCompactId();
                group.AddObject(writer, oidRt, JcidRichTextOeNode, flags: 0x01, oidRefs: rtOidRefs, propSetBlob: EncodePropSet(
                    oidRefs: rtOidRefs,
                    osidRefs: [],
                    props: rtProps));

                uint oidOe = group.AllocCompactId();
                uint[] oeOidRefs = [oidAuthor, oidAuthor, oidRt];
                group.AddObject(writer, oidOe, JcidOutlineElementNode, flags: 0x01, oidRefs: oeOidRefs, propSetBlob: EncodePropSet(
                    oidRefs: oeOidRefs,
                    osidRefs: [],
                    props:
                    [
                        PropUInt32(PropLastModifiedTime, lastModTime32),
                        PropOid(PropAuthorMostRecent),
                        PropOid(PropAuthorOriginal),
                        PropUInt32(PropCreationTimeStamp, createdTime32),
                        PropByte(PropOutlineElementChildLevel, 1),
                        PropOidArray(PropContentChildNodes, 1)
                    ]));
                oeOids.Add(oidOe);
            }

            if (oeOids.Count == 0) continue;

            uint oidOutline = group.AllocCompactId();
            float ox = (float)Math.Max(0.0, note.X * DipToHalfInch);
            float oy = (float)Math.Max(0.0, note.Y * DipToHalfInch);
            float ow = (float)Math.Clamp(note.Width * DipToHalfInch, 1.0, 24.0);
            float oh = (float)Math.Max(0.6, note.Height * DipToHalfInch);

            group.AddObject(writer, oidOutline, JcidOutlineNode, flags: 0x01, oidRefs: oeOids, propSetBlob: EncodePropSet(
                oidRefs: oeOids,
                osidRefs: [],
                props:
                [
                    PropUInt32(PropLastModifiedTime, lastModTime32),
                    PropOidArray(PropElementChildNodes, (uint)oeOids.Count),
                    PropBytes(PropRgOutlineIndentDistance, StandardListSpacingMu),
                    PropByte(PropOutlineElementChildLevel, 1),
                    PropByte(PropBodyTextAlignment, 0),
                    PropFloat(PropLayoutMaxWidth, ow),
                    PropFloat(PropLayoutMaxHeight, oh),
                    PropFloat(PropOffsetFromParentHoriz, ox),
                    PropFloat(PropOffsetFromParentVert, oy),
                    PropUInt32(PropLayoutAlignmentSelf, 9u)
                ]));
            pageChildOids.Add(oidOutline);
        }

        // 4. Export Canvas Links as clean blue underlined text boxes (OneNote doesn't have BetterNotes internal canvas links)
        foreach (var link in doc.Links)
        {
            string display = string.IsNullOrWhiteSpace(link.DisplayText) ? link.Url : link.DisplayText.Trim();
            if (link.Kind == CanvasLinkKind.WebUrl && !string.IsNullOrWhiteSpace(link.Url) &&
                !display.Equals(link.Url, StringComparison.OrdinalIgnoreCase))
            {
                display = $"{display} ({link.Url})";
            }
            if (string.IsNullOrWhiteSpace(display)) continue;

            uint oidParaStyle = GetOrCreateParagraphStyle("p", "Calibri", 14.5, 0xFF2563EBu, 0u, false, false, true, false, false, false);
            uint oidCharStyle = GetOrCreateCharacterStyle("Calibri", 14.5, 0xFF2563EBu, 0u, false, false, true, false, false, false);
            uint oidRt = group.AllocCompactId();
            uint[] rtOids = [oidParaStyle, oidCharStyle];
            group.AddObject(writer, oidRt, JcidRichTextOeNode, flags: 0x01, oidRefs: rtOids, propSetBlob: EncodePropSet(
                oidRefs: rtOids,
                osidRefs: [],
                props:
                [
                    PropUInt32(PropLastModifiedTime, lastModTime32),
                    PropOid(PropParagraphStyleRef),
                    PropUInt16(PropRichEditTextLangId, 1033),
                    PropOidArray(PropTextRunFormatting, 1),
                    PropRichText(display)
                ]));

            uint oidOe = group.AllocCompactId();
            uint[] oeOids = [oidAuthor, oidAuthor, oidRt];
            group.AddObject(writer, oidOe, JcidOutlineElementNode, flags: 0x01, oidRefs: oeOids, propSetBlob: EncodePropSet(
                oidRefs: oeOids,
                osidRefs: [],
                props:
                [
                    PropUInt32(PropLastModifiedTime, lastModTime32),
                    PropOid(PropAuthorMostRecent),
                    PropOid(PropAuthorOriginal),
                    PropUInt32(PropCreationTimeStamp, createdTime32),
                    PropByte(PropOutlineElementChildLevel, 1),
                    PropOidArray(PropContentChildNodes, 1)
                ]));

            uint oidOutline = group.AllocCompactId();
            uint[] outlineOids = [oidOe];
            group.AddObject(writer, oidOutline, JcidOutlineNode, flags: 0x01, oidRefs: outlineOids, propSetBlob: EncodePropSet(
                oidRefs: outlineOids,
                osidRefs: [],
                props:
                [
                    PropUInt32(PropLastModifiedTime, lastModTime32),
                    PropOidArray(PropElementChildNodes, 1),
                    PropBytes(PropRgOutlineIndentDistance, StandardListSpacingMu),
                    PropByte(PropOutlineElementChildLevel, 1),
                    PropByte(PropBodyTextAlignment, 0),
                    PropFloat(PropLayoutMaxWidth, 8f),
                    PropFloat(PropLayoutMaxHeight, 0.7f),
                    PropFloat(PropOffsetFromParentHoriz, (float)Math.Max(0.0, link.X * DipToHalfInch)),
                    PropFloat(PropOffsetFromParentVert, (float)Math.Max(0.0, link.Y * DipToHalfInch)),
                    PropUInt32(PropLayoutAlignmentSelf, 9u)
                ]));
            pageChildOids.Add(oidOutline);
        }

        // 5. Export Handwriting, Highlighters & Shapes (outline-only ink, deduplicating ReadOnly InkToolProperties!)
        var toolCache = new Dictionary<(uint ColorRef, int WidthBucket, bool IsHighlighter, bool IgnorePressure), uint>();
        byte[] standardMetricTable = BuildStandard3ChannelMetricTable();
        uint nextInkStrokeId = 1;

        uint GetOrCreateInkTool(uint argb, double baseWidthDip, bool isHighlighter, bool ignorePressure)
        {
            uint colorRef = ArgbToColorRef(argb);
            // Exact DIP -> HIMETRIC (0.01 mm) conversion so OneNote & BetterNotes match 1:1
            float wHimetric = isHighlighter
                ? (float)Math.Clamp(baseWidthDip * DipToHimetric * 0.45, 160.0, 1200.0)
                : (float)Math.Clamp(baseWidthDip * DipToHimetric, 20.0, 800.0);
            float hHimetric = isHighlighter
                ? (float)Math.Clamp(baseWidthDip * DipToHimetric, 220.0, 1400.0)
                : wHimetric;
            int bucket = (int)Math.Round(isHighlighter ? hHimetric : wHimetric);

            var key = (colorRef, bucket, isHighlighter, ignorePressure || isHighlighter);
            if (toolCache.TryGetValue(key, out uint existingOid)) return existingOid;

            uint oidTool = group.AllocCompactId();
            var props = new List<(uint PropId, byte[] Data, bool BoolVal)>
            {
                PropBytes(PropInkMetricTable, standardMetricTable),
                PropFloat(PropInkToolWidth, wHimetric),
                PropFloat(PropInkToolHeight, hHimetric),
                PropUInt32(PropInkToolColor, colorRef)
            };
            if (isHighlighter)
            {
                props.Add(PropBool(PropInkToolHighlighter, true));
                props.Add(PropBool(PropInkIgnorePressure, true));
                props.Add(PropByte(PropInkPenTip, 1));          // Rectangle/Chisel nib
                props.Add(PropByte(PropInkRasterOperation, 9)); // R2_MASKPEN (Highlighter)
                props.Add(PropByte(PropInkTransparency, 159));  // ~37.6% opacity (255 - 159 = 96)
            }
            else if (ignorePressure)
            {
                props.Add(PropBool(PropInkIgnorePressure, true));
            }

            group.AddObject(writer, oidTool, JcidInkToolProperties, flags: 0x00, oidRefs: [], propSetBlob: EncodePropSet([], [], props));
            toolCache[key] = oidTool;
            return oidTool;
        }

        void EmitInkPolyline(IReadOnlyList<InkPoint> points, uint oidTool)
        {
            if (points.Count == 0) return;

            byte[] inkPath = EncodeOneNoteInkPath(points);
            if (inkPath.Length < 4) return;

            uint oidStroke = group.AllocCompactId();
            uint[] strokeOids = [oidTool];
            byte[] tsBytes = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(tsBytes, nowFileTime);

            group.AddObject(writer, oidStroke, JcidInkStrokeNode, flags: 0x01, oidRefs: strokeOids, propSetBlob: EncodePropSet(
                oidRefs: strokeOids,
                osidRefs: [],
                props:
                [
                    PropBytes(PropInkPath, inkPath),
                    PropUInt32(PropInkStrokeId, nextInkStrokeId++),
                    PropUInt16(PropInkFlags, 8192),
                    PropByte(PropInkStrokeSubType, 0),
                    PropBytes(PropInkStrokeGuid, Guid.NewGuid().ToByteArray()),
                    PropBytes(PropInkStrokeTimestamp, tsBytes),
                    PropOid(PropInkStrokePropsRef)
                ]));

            uint oidInkData = group.AllocCompactId();
            uint[] inkDataOids = [oidStroke];
            group.AddObject(writer, oidInkData, JcidInkDataNode, flags: 0x01, oidRefs: inkDataOids, propSetBlob: EncodePropSet(
                oidRefs: inkDataOids,
                osidRefs: [],
                props:
                [
                    PropOidArray(PropInkStrokesRef, 1)
                ]));

            uint oidInkContainer = group.AllocCompactId();
            uint[] containerOids = [oidInkData];
            group.AddObject(writer, oidInkContainer, JcidInkContainer, flags: 0x01, oidRefs: containerOids, propSetBlob: EncodePropSet(
                oidRefs: containerOids,
                osidRefs: [],
                props:
                [
                    PropUInt32(PropLastModifiedTime, lastModTime32),
                    PropFloat(PropOffsetFromParentHoriz, 0f),
                    PropFloat(PropOffsetFromParentVert, 0f),
                    PropOid(PropInkDataRef),
                    PropUInt32(PropInkContainerFlags, 1u)
                ]));
            pageChildOids.Add(oidInkContainer);
        }

        foreach (var stroke in doc.Strokes)
        {
            bool isHl = stroke.Tool == InkToolKind.Highlighter;
            uint oidTool = GetOrCreateInkTool(stroke.ColorArgb, stroke.BaseWidth, isHl, ignorePressure: stroke.IsShape);

            if (stroke.Points.Count > 0)
            {
                EmitInkPolyline(stroke.Points, oidTool);
            }
            if (stroke.SubPaths != null)
            {
                foreach (var sub in stroke.SubPaths)
                {
                    if (sub.Count > 0) EmitInkPolyline(sub, oidTool);
                }
            }
        }

        // 6. Emit PageNode (0x0006000B) — omit empty ElementChildNodes when page has no body elements!
        var pageOidRefs = new List<uint>(pageChildOids.Count + 2);
        var pageProps = new List<(uint PropId, byte[] Data, bool BoolVal)>
        {
            PropUInt32(PropLastModifiedTime, lastModTime32)
        };
        if (pageChildOids.Count > 0)
        {
            pageOidRefs.AddRange(pageChildOids);
            pageProps.Add(PropOidArray(PropElementChildNodes, (uint)pageChildOids.Count));
        }
        pageOidRefs.Add(oidTitleNode);
        pageOidRefs.Add(oidAuthor);
        pageProps.AddRange(
        [
            PropOidArray(PropStructureElementChildNodes, 1),
            PropBool(PropLayoutResolveChildCollisions, true),
            PropBool(PropPortraitPage, true),
            PropFloat(PropPageMarginTop, 1.0f),
            PropFloat(PropPageMarginBottom, 1.0f),
            PropFloat(PropPageMarginLeft, 2.0f),
            PropFloat(PropPageMarginRight, 2.0f),
            PropFloat(PropPageWidth, 20.944f),
            PropFloat(PropPageHeight, 21.75f),
            PropFloat(PropGridSpacingHoriz, 0.5f),
            PropFloat(PropGridSpacingVert, 0.5f),
            PropFloat(PropGridSubSpacingHoriz, 0.25f),
            PropFloat(PropGridSubSpacingVert, 0.25f),
            PropUtf16Null(PropAuthorName, "BetterNotes"),
            PropUtf16Null(PropAuthorInitials, "BN"),
            PropBool(PropEditRootRtl, false),
            PropFloat(PropPageMarginOriginX, 1.0f),
            PropFloat(PropPageMarginOriginY, 0.4f),
            PropUInt32(PropPageSize, 0u),
            PropOid(PropAuthorMostRecent),
            PropBytes(PropNotebookManagementEntityGuid, Guid.NewGuid().ToByteArray())
        ]);

        byte[] pageBlob = EncodePropSet(
            oidRefs: pageOidRefs,
            osidRefs: [],
            props: pageProps);
        group.AddObject(writer, oidPageNode, JcidPageNode, flags: 0x01, oidRefs: pageOidRefs, propSetBlob: pageBlob);

        // 7. Emit PageManifestNode (0x00060037) -> [PageNode]
        uint[] manifestOids = [oidPageNode];
        byte[] manifestBlob = EncodePropSet(
            oidRefs: manifestOids,
            osidRefs: [],
            props:
            [
                PropOidArray(PropContentChildNodes, 1)
            ]);
        group.AddObject(writer, oidPageManifest, JcidPageManifestNode, flags: 0x01, oidRefs: manifestOids, propSetBlob: manifestBlob);

        // 8. Write Page ObjectGroup + RevisionManifestList + ObjectSpaceManifestList
        var (objGroupRef, depOverridesCrc) = group.WriteObjectGroupList(writer);

        var revGuid = Guid.NewGuid();
        var revNodes = new List<byte[]>
        {
            EncodeFileNode(FndRevisionManifestListStart, 0, 0, 0, MakeRevisionListStartBody(pageOsidGuid)),
            EncodeFileNode(FndRevisionManifestStart6, 0, 0, 0, MakeRevisionManifestStart6Body(revGuid, revisionRole: 1)),
            EncodeFileNode(FndObjectGroupListReference, 2, objGroupRef.Stp, objGroupRef.Cb, MakeExGuidBytes(group.GroupIdGuid, 1)),
            EncodeFileNode(FndObjectInfoDependencyOverrides, 1, ulong.MaxValue, 0, MakeEmptyDependencyOverridesBody(depOverridesCrc)),
            EncodeFileNode(FndRootObjectReference3, 0, 0, 0, MakeRootObjectRef3Body(pageObjGuid, 0x0A, rootRole: 1)),
            EncodeFileNode(FndRootObjectReference3, 0, 0, 0, MakeRootObjectRef3Body(pageObjGuid, 0x0B, rootRole: 2)),
            EncodeFileNode(FndRootObjectReference3, 0, 0, 0, MakeRootObjectRef3Body(pageObjGuid, 0x0C, rootRole: 4)),
            EncodeFileNode(FndRevisionManifestEnd, 0, 0, 0, [])
        };
        var revListRef = writer.WriteFileNodeList(revNodes);

        var osNodes = new List<byte[]>
        {
            EncodeFileNode(FndObjectSpaceManifestListStart, 0, 0, 0, MakeExGuidBytes(pageOsidGuid, 1)),
            EncodeFileNode(FndRevisionManifestListReference, 2, revListRef.Stp, revListRef.Cb, [])
        };
        return writer.WriteFileNodeList(osNodes);
    }

    private static uint EmitParagraphStyle(
        StoreWriter writer,
        ObjectGroupBuilder group,
        string styleId,
        string fontFamily,
        ushort halfPts,
        uint colorRef,
        uint hlRef,
        bool bold,
        bool italic,
        bool underline,
        bool strikethrough,
        bool superscript,
        bool subscript)
    {
        uint oid = group.AllocCompactId();
        var props = new List<(uint PropId, byte[] Data, bool BoolVal)>
        {
            PropUtf16Null(PropStyleIdName, styleId),
            PropBool(PropBold, bold),
            PropBool(PropItalic, italic),
            PropBool(PropUnderline, underline),
            PropUInt32(PropFontColor, colorRef),
            PropFloat(PropParagraphSpaceBefore, 0f),
            PropFloat(PropParagraphSpaceAfter, 0f),
            PropFloat(PropParagraphLineSpacing, 0f),
            PropBool(PropStrikethrough, strikethrough),
            PropUInt32(PropHighlightColor, hlRef),
            PropBool(PropSubscript, subscript),
            PropBool(PropSuperscript, superscript),
            PropUtf16Null(PropFontName, fontFamily),
            PropUInt16(PropFontSizeHalfPt, halfPts)
        };
        // [MS-ONE] 2.3.78 UnderlineType: MUST be set to 0x01 if Underline is true; otherwise MUST NOT be set!
        if (underline)
        {
            props.Add(PropByte(PropUnderlineType, 1));
        }

        byte[] blob = EncodePropSet([], [], props);
        group.AddObject(writer, oid, JcidParagraphStyle, flags: 0x00, oidRefs: [], propSetBlob: blob);
        return oid;
    }

    private static uint EmitDefaultTextRunStyle(
        StoreWriter writer,
        ObjectGroupBuilder group,
        uint langId)
    {
        uint oid = group.AllocCompactId();
        byte[] blob = EncodePropSet([], [],
        [
            PropBool(PropHidden, false),
            PropBool(PropTextRunFlag2, false),
            PropBool(PropHyperlink, false),
            PropBool(PropHyperlinkProtected, false),
            PropUInt32(PropLanguageId32, langId),
            PropByte(PropCharset, 0),
            PropByte(PropTextRunByte2, 0),
            PropBool(PropMathFormatting, false),
            PropBool(PropTextRunFlag6, false),
            PropBool(PropTextRunFlag7, false)
        ]);
        group.AddObject(writer, oid, JcidParagraphStyle, flags: 0x00, oidRefs: [], propSetBlob: blob);
        return oid;
    }

    private static uint EmitCharacterStyle(
        StoreWriter writer,
        ObjectGroupBuilder group,
        string fontFamily,
        ushort halfPts,
        uint colorRef,
        uint hlRef,
        bool bold,
        bool italic,
        bool underline,
        bool strikethrough,
        bool superscript,
        bool subscript)
    {
        // [MS-ONE] TextRunFormatting (0x24001E13) targets MUST be ReadOnly JcidParagraphStyle (0x0012004D), NEVER 0x00020001!
        uint oid = group.AllocCompactId();
        var props = new List<(uint PropId, byte[] Data, bool BoolVal)>
        {
            PropBool(PropHidden, false),
            PropBool(PropTextRunFlag2, false),
            PropBool(PropHyperlink, false),
            PropBool(PropHyperlinkProtected, false),
            PropUInt32(PropLanguageId32, 1033u),
            PropByte(PropCharset, 0),
            PropByte(PropTextRunByte2, 0),
            PropBool(PropMathFormatting, false),
            PropBool(PropTextRunFlag6, false),
            PropBool(PropTextRunFlag7, false),
            PropBool(PropBold, bold),
            PropBool(PropItalic, italic),
            PropBool(PropUnderline, underline),
            PropUInt32(PropFontColor, colorRef),
            PropBool(PropStrikethrough, strikethrough),
            PropUInt32(PropHighlightColor, hlRef),
            PropBool(PropSubscript, subscript),
            PropBool(PropSuperscript, superscript),
            PropUtf16Null(PropFontName, fontFamily),
            PropUInt16(PropFontSizeHalfPt, halfPts)
        };
        if (underline)
        {
            props.Add(PropByte(PropUnderlineType, 1));
        }

        byte[] blob = EncodePropSet([], [], props);
        group.AddObject(writer, oid, JcidParagraphStyle, flags: 0x00, oidRefs: [], propSetBlob: blob);
        return oid;
    }

    private static byte[] BuildStandardListSpacingMu()
    {
        var buf = new byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 4u);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(4, 4), 0.5f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(8, 4), 0.0f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(12, 4), 0.75f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(16, 4), 0.75f);
        return buf;
    }

    // ==================== INK ENCODING ([MS-ONE] 0x1C00340B) ====================

    private static byte[] BuildStandard3ChannelMetricTable()
    {
        var buf = new byte[96]; // 3 × 32-byte metric entries: X, Y, NormalPressure
        WriteMetricEntry(buf, 0, MetricGuidX, int.MinValue, int.MaxValue, unit: 2, resolution: 1000f);
        WriteMetricEntry(buf, 32, MetricGuidY, int.MinValue, int.MaxValue, unit: 2, resolution: 1000f);
        WriteMetricEntry(buf, 64, MetricGuidPressure, 0, 32767, unit: 0, resolution: 0f);
        return buf;
    }

    private static void WriteMetricEntry(byte[] buf, int offset, Guid guid, int min, int max, int unit, float resolution)
    {
        guid.ToByteArray().CopyTo(buf, offset);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(offset + 16, 4), min);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(offset + 20, 4), max);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(offset + 24, 4), unit);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(offset + 28, 4), resolution);
    }

    private static byte[] EncodeOneNoteInkPath(IReadOnlyList<InkPoint> points)
    {
        int n = points.Count;
        // 3 channels: X (HIMETRIC), Y (HIMETRIC), Pressure (0..32767)
        int totalValues = n * 3;
        using var ms = new MemoryStream(totalValues * 3);

        // Header varint: (totalValues << 1)
        WriteUnsignedVarInt(ms, (ulong)totalValues << 1);

        // Channel 0: X deltas (absolute X0, then delta X_i)
        long prevX = 0;
        for (int i = 0; i < n; i++)
        {
            long hx = (long)Math.Round(points[i].X * DipToHimetric);
            long delta = hx - prevX;
            prevX = hx;
            WriteUnsignedVarInt(ms, EncodeSignMagnitude(delta));
        }

        // Channel 1: Y deltas
        long prevY = 0;
        for (int i = 0; i < n; i++)
        {
            long hy = (long)Math.Round(points[i].Y * DipToHimetric);
            long delta = hy - prevY;
            prevY = hy;
            WriteUnsignedVarInt(ms, EncodeSignMagnitude(delta));
        }

        // Channel 2: Pressure deltas (0..32767)
        long prevP = 0;
        for (int i = 0; i < n; i++)
        {
            long hp = (long)Math.Round(Math.Clamp(points[i].Pressure, 0.05f, 1.0f) * 32767.0);
            long delta = hp - prevP;
            prevP = hp;
            WriteUnsignedVarInt(ms, EncodeSignMagnitude(delta));
        }

        return ms.ToArray();
    }

    private static ulong EncodeSignMagnitude(long value)
    {
        if (value < 0)
        {
            ulong mag = (ulong)(-value);
            return (mag << 1) | 1UL;
        }
        return (ulong)value << 1;
    }

    private static void WriteUnsignedVarInt(Stream ms, ulong value)
    {
        do
        {
            byte b = (byte)(value & 0x7Fu);
            value >>= 7;
            if (value != 0) b |= 0x80;
            ms.WriteByte(b);
        } while (value != 0);
    }

    // ==================== LOW-LEVEL [MS-ONESTORE] ENCODING ====================

    private sealed class ObjectGroupBuilder
    {
        private sealed record PendingObjectDecl(
            bool IsFileData3,
            uint CompactOid,
            uint Jcid,
            byte Flags,
            ulong Stp,
            uint Cb,
            byte[]? Md5Hash,
            Guid BlobGuid,
            string? Extension);

        public Guid GroupIdGuid { get; } = Guid.NewGuid();
        private readonly List<Guid> _globalGuids = [];
        private readonly List<PendingObjectDecl> _pendingDecls = [];
        private readonly Dictionary<uint, uint> _refCounts = new();
        private uint _curGuidIndex;
        private uint _nextN = 0x10;

        public ObjectGroupBuilder(Guid primaryGuid)
        {
            _globalGuids.Add(primaryGuid);
            _curGuidIndex = 0;
        }

        public uint RegisterExternalGuid(Guid guid)
        {
            _globalGuids.Add(guid);
            return (uint)(_globalGuids.Count - 1);
        }

        public void AddRootRef(uint compactOid)
        {
            _refCounts[compactOid] = _refCounts.TryGetValue(compactOid, out uint c) ? c + 1 : 1;
        }

        public uint AllocCompactId(uint? explicitN = null)
        {
            if (explicitN is { } n)
            {
                return MakeCompactId(n, 0);
            }

            if (_nextN > 250)
            {
                _globalGuids.Add(Guid.NewGuid());
                _curGuidIndex = (uint)(_globalGuids.Count - 1);
                _nextN = 1;
            }

            return MakeCompactId(_nextN++, _curGuidIndex);
        }

        public void AddObject(
            StoreWriter writer,
            uint compactOid,
            uint jcid,
            byte flags,
            IReadOnlyList<uint> oidRefs,
            byte[] propSetBlob)
        {
            foreach (uint target in oidRefs)
            {
                _refCounts[target] = _refCounts.TryGetValue(target, out uint c) ? c + 1 : 1;
            }

            var (stp, cb, paddedBytes) = writer.WriteAlignedChunkWithBytes(propSetBlob);
            bool isReadOnly = (jcid & 0x00100000u) != 0;
            byte[]? md5 = isReadOnly ? MD5.HashData(paddedBytes) : null;
            if (md5 != null)
            {
                writer.RegisterHashedChunk(stp, cb, md5);
            }
            _pendingDecls.Add(new PendingObjectDecl(false, compactOid, jcid, flags, stp, cb, md5, Guid.Empty, null));
        }

        public void AddFileData3Ref(uint compactOid, uint jcid, Guid blobGuid, string extension)
        {
            _pendingDecls.Add(new PendingObjectDecl(true, compactOid, jcid, 0, 0, 0, null, blobGuid, extension));
        }

        public ((ulong Stp, uint Cb) ListRef, uint DependencyOverridesCrc) WriteObjectGroupList(StoreWriter writer)
        {
            var nodes = new List<byte[]>(_globalGuids.Count + _pendingDecls.Count + 6)
            {
                EncodeFileNode(FndObjectGroupStart, 0, 0, 0, MakeExGuidBytes(GroupIdGuid, 1)),
                EncodeFileNode(FndGlobalIdTableStart2, 0, 0, 0, [])
            };

            for (int i = 0; i < _globalGuids.Count; i++)
            {
                var entry = new byte[20];
                BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0, 4), (uint)i);
                _globalGuids[i].ToByteArray().CopyTo(entry, 4);
                nodes.Add(EncodeFileNode(FndGlobalIdTableEntry, 0, 0, 0, entry));
            }

            nodes.Add(EncodeFileNode(FndGlobalIdTableEnd, 0, 0, 0, []));
            nodes.Add(EncodeFileNode(FndDataSignatureGroupDefinition, 0, 0, 0, MakeExGuidBytes(Guid.NewGuid(), 1)));

            // [MS-ONESTORE] ObjectInfoDependencyOverrides (0x084) crc is IEEE CRC-32 over the array of uint32 cRefs in declaration order!
            byte[] cRefArrayBytes = new byte[_pendingDecls.Count * 4];
            int declIndex = 0;

            foreach (var d in _pendingDecls)
            {
                uint cRef = _refCounts.TryGetValue(d.CompactOid, out uint c) && c > 0 ? c : 1u;
                BinaryPrimitives.WriteUInt32LittleEndian(cRefArrayBytes.AsSpan(declIndex * 4, 4), cRef);
                declIndex++;
                bool largeRef = cRef > 255u;

                if (d.IsFileData3)
                {
                    string refStr = $"<ifndf>{{{d.BlobGuid.ToString().ToUpperInvariant()}}}";
                    byte[] refBytes = Encoding.Unicode.GetBytes(refStr);
                    string ext = d.Extension ?? string.Empty;
                    byte[] extBytes = Encoding.Unicode.GetBytes(ext);
                    int cRefLen = largeRef ? 4 : 1;

                    var body = new byte[8 + cRefLen + 4 + refBytes.Length + 4 + extBytes.Length];
                    BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(0, 4), d.CompactOid);
                    BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4, 4), d.Jcid);
                    int p = 8;
                    if (largeRef)
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(p, 4), cRef);
                        p += 4;
                    }
                    else
                    {
                        body[p++] = (byte)cRef;
                    }
                    BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(p, 4), (uint)refStr.Length);
                    p += 4;
                    refBytes.CopyTo(body, p);
                    p += refBytes.Length;
                    BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(p, 4), (uint)ext.Length);
                    p += 4;
                    extBytes.CopyTo(body, p);

                    uint fndId = largeRef ? FndObjectDeclarationFileData3LargeRefCount : FndObjectDeclarationFileData3RefCount;
                    nodes.Add(EncodeFileNode(fndId, baseType: 0, refStp: 0, refCb: 0, body: body));
                }
                else if (d.Md5Hash != null)
                {
                    // [MS-ONESTORE] 2.5.29 / 2.5.30: ReadOnly objects (JCID bit 20 = 1) MUST use 0x0C4 or 0x0C5!
                    int cRefLen = largeRef ? 4 : 1;
                    var body = new byte[9 + cRefLen + 16];
                    BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(0, 4), d.CompactOid);
                    BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4, 4), d.Jcid);
                    body[8] = d.Flags;
                    int p = 9;
                    if (largeRef)
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(p, 4), cRef);
                        p += 4;
                    }
                    else
                    {
                        body[p++] = (byte)cRef;
                    }
                    d.Md5Hash.CopyTo(body, p);

                    uint fndId = largeRef ? FndReadOnlyObjectDeclaration2LargeRefCount : FndReadOnlyObjectDeclaration2RefCount;
                    nodes.Add(EncodeFileNode(fndId, baseType: 1, refStp: d.Stp, refCb: d.Cb, body: body));
                }
                else
                {
                    int cRefLen = largeRef ? 4 : 1;
                    var body = new byte[9 + cRefLen];
                    BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(0, 4), d.CompactOid);
                    BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4, 4), d.Jcid);
                    body[8] = d.Flags;
                    if (largeRef)
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(9, 4), cRef);
                    }
                    else
                    {
                        body[9] = (byte)cRef;
                    }

                    uint fndId = largeRef ? FndObjectDeclaration2LargeRefCount : FndObjectDeclaration2RefCount;
                    nodes.Add(EncodeFileNode(fndId, baseType: 1, refStp: d.Stp, refCb: d.Cb, body: body));
                }
            }

            nodes.Add(EncodeFileNode(FndObjectGroupEnd, 0, 0, 0, []));

            return (writer.WriteFileNodeList(nodes), ComputeCrc32(cRefArrayBytes));
        }
    }

    private sealed class StoreWriter
    {
        private readonly MemoryStream _stream = new();
        private readonly List<(uint ListId, uint NodeCount)> _txEntries = [];
        private readonly List<(ulong Stp, uint Cb, byte[] Md5)> _hashedChunks = [];
        private uint _nextListId = 0x11u;

        public void ReserveHeader()
        {
            _stream.Write(new byte[1024]);
        }

        public void RegisterHashedChunk(ulong stp, uint cb, byte[] md5)
        {
            _hashedChunks.Add((stp, cb, md5));
        }

        public (ulong Stp, uint Cb)? WriteHashedChunkList()
        {
            if (_hashedChunks.Count == 0) return null;
            var nodes = new List<byte[]>(_hashedChunks.Count);
            foreach (var (stp, cb, md5) in _hashedChunks)
            {
                nodes.Add(EncodeFileNode(FndHashedChunkDescriptor2, baseType: 1, refStp: stp, refCb: cb, body: md5));
            }
            return WriteFileNodeList(nodes);
        }

        public (ulong Stp, uint Cb, byte[] PaddedBytes) WriteAlignedChunkWithBytes(byte[] payload)
        {
            Align8();
            ulong stp = (ulong)_stream.Position;
            int paddedLen = (payload.Length + 7) & ~7;
            byte[] padded = new byte[paddedLen];
            Buffer.BlockCopy(payload, 0, padded, 0, payload.Length);
            _stream.Write(padded, 0, padded.Length);
            return (stp, (uint)padded.Length, padded);
        }

        public (ulong Stp, uint Cb) WriteFileDataStoreObject(byte[] payload)
        {
            Align8();
            ulong stp = (ulong)_stream.Position;
            _stream.Write(FileDataStoreHeaderGuid.ToByteArray());
            WriteUInt64((ulong)payload.Length);
            WriteUInt32(0); // unused
            WriteUInt64(0); // reserved
            _stream.Write(payload, 0, payload.Length);
            Align8();
            _stream.Write(FileDataStoreFooterGuid.ToByteArray());
            uint cb = (uint)((ulong)_stream.Position - stp);
            return (stp, cb);
        }

        public (ulong Stp, uint Cb) WriteFileNodeList(IReadOnlyList<byte[]> nodes, uint? explicitListId = null)
        {
            uint listId = explicitListId ?? _nextListId++;
            _txEntries.Add((listId, (uint)nodes.Count));

            // Partition nodes into one or more chained FileNodeListFragments (each <= ~32 KB body)
            var chunks = new List<List<byte[]>>();
            var cur = new List<byte[]>();
            int curBytes = 0;

            foreach (var n in nodes)
            {
                if (cur.Count > 0 && curBytes + n.Length + 4 > MaxFragmentBodyBytes)
                {
                    chunks.Add(cur);
                    cur = [];
                    curBytes = 0;
                }
                cur.Add(n);
                curBytes += n.Length;
            }
            chunks.Add(cur);

            // Write fragments in reverse order so each fragment already knows nextFragment's exact (stp, cb)
            ulong nextStp = ulong.MaxValue;
            uint nextCb = 0;
            ulong firstStp = 0;
            uint firstCb = 0;

            for (int f = chunks.Count - 1; f >= 0; f--)
            {
                bool hasNext = f < chunks.Count - 1;
                Align8();
                ulong fragStp = (ulong)_stream.Position;

                WriteUInt64(FileNodeListHeaderMagic);
                WriteUInt32(listId);
                WriteUInt32((uint)f);

                foreach (var n in chunks[f])
                {
                    _stream.Write(n, 0, n.Length);
                }

                if (hasNext)
                {
                    // ChunkTerminator (0x0FF, size=4, Reserved bit31=1 -> 0x800010FF) signals continuation in nextFragment
                    WriteUInt32(0x80000000u | FndChunkTerminator | (4u << 10));
                }
                else
                {
                    // Terminating zero padding (4B)
                    WriteUInt32(0u);
                }

                // Pad so total fragment size (including 12B nextFragment + 8B footer) is 8-byte aligned
                long bodySoFar = _stream.Position - (long)fragStp;
                long targetTotal = ((bodySoFar + 20 + 7) / 8) * 8;
                int padBytes = (int)(targetTotal - (bodySoFar + 20));
                for (int p = 0; p < padBytes; p++) _stream.WriteByte(0);

                WriteUInt64(nextStp);
                WriteUInt32(nextCb);
                WriteUInt64(FileNodeListFooterMagic);

                uint fragCb = (uint)((ulong)_stream.Position - fragStp);
                nextStp = fragStp;
                nextCb = fragCb;
                firstStp = fragStp;
                firstCb = fragCb;
            }

            return (firstStp, firstCb);
        }

        public (ulong Stp, uint Cb) WriteTransactionLog()
        {
            Align8();
            ulong stp = (ulong)_stream.Position;

            // Build single transaction: all (listId, nodeCount) pairs + sentinel (0x00000001, IEEE CRC32)
            byte[] entryBytes = new byte[_txEntries.Count * 8];
            for (int i = 0; i < _txEntries.Count; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(entryBytes.AsSpan(i * 8, 4), _txEntries[i].ListId);
                BinaryPrimitives.WriteUInt32LittleEndian(entryBytes.AsSpan(i * 8 + 4, 4), _txEntries[i].NodeCount);
            }

            uint crc = ComputeCrc32(entryBytes);
            _stream.Write(entryBytes, 0, entryBytes.Length);
            WriteUInt32(0x00000001u); // sentinel srcID
            WriteUInt32(crc);         // TransactionEntrySwitch = CRC32

            // [MS-ONESTORE] 2.3.3.1 TransactionLogFragment:
            // nextFragment (12B FileChunkReference64x32) MUST occupy the exact final 12 bytes (stp + cb - 12 .. stp + cb).
            // Place the 4-byte alignment padding BEFORE nextFragment so total cb is 8-byte aligned without shifting nextFragment!
            WriteUInt64(0); // unused trailing TransactionEntry slot (8B)
            WriteUInt32(0); // 4B pre-padding so (8*(N+2) + 4 + 12) is 8-byte aligned
            WriteUInt64(0); // nextFragment.stp = 0 (fcrZero, matching real OneNote 2016/365)
            WriteUInt32(0); // nextFragment.cb  = 0

            uint cb = (uint)((ulong)_stream.Position - stp);
            return (stp, cb);
        }

        public byte[] FinalizeWithHeader(
            (ulong Stp, uint Cb) rootListRef,
            (ulong Stp, uint Cb) txLogRef,
            (ulong Stp, uint Cb)? hashedChunkListRef,
            Guid? fileTypeGuid = null,
            Guid? explicitFileGuid = null)
        {
            Align8();
            byte[] fileBytes = _stream.ToArray();
            Span<byte> hdr = fileBytes.AsSpan(0, 1024);

            (fileTypeGuid ?? OneNoteSectionFileTypeGuid).ToByteArray().CopyTo(hdr[0x000..0x010]);
            (explicitFileGuid ?? Guid.NewGuid()).ToByteArray().CopyTo(hdr[0x010..0x020]); // guidFile
            // 0x020..0x02F guidLegacyFileVersion = Guid.Empty
            OneNoteFileFormatGuid.ToByteArray().CopyTo(hdr[0x030..0x040]);

            BinaryPrimitives.WriteUInt32LittleEndian(hdr[0x040..0x044], FormatVersion2010Plus);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[0x044..0x048], FormatVersion2010Plus);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[0x048..0x04C], FormatVersion2010Plus);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[0x04C..0x050], FormatVersion2010Plus);

            // Legacy nil references
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[0x058..0x05C], uint.MaxValue); // fcrLegacyTransactionLog.stp
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[0x060..0x064], 1u);            // cTransactionsInLog = 1
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[0x070..0x074], uint.MaxValue); // fcrLegacyFileNodeListRoot.stp

            // fcrHashedChunkList
            if (hashedChunkListRef is { } hcl)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(hdr[0x094..0x09C], hcl.Stp);
                BinaryPrimitives.WriteUInt32LittleEndian(hdr[0x09C..0x0A0], hcl.Cb);
            }
            else
            {
                BinaryPrimitives.WriteUInt64LittleEndian(hdr[0x094..0x09C], ulong.MaxValue);
                BinaryPrimitives.WriteUInt32LittleEndian(hdr[0x09C..0x0A0], 0u);
            }

            // fcrTransactionLog
            BinaryPrimitives.WriteUInt64LittleEndian(hdr[0x0A0..0x0A8], txLogRef.Stp);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[0x0A8..0x0AC], txLogRef.Cb);

            // fcrFileNodeListRoot
            BinaryPrimitives.WriteUInt64LittleEndian(hdr[0x0AC..0x0B4], rootListRef.Stp);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[0x0B4..0x0B8], rootListRef.Cb);

            // fcrFreeChunkList = fcrNil
            BinaryPrimitives.WriteUInt64LittleEndian(hdr[0x0B8..0x0C0], ulong.MaxValue);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[0x0C0..0x0C4], 0u);

            // cbExpectedFileLength
            BinaryPrimitives.WriteUInt64LittleEndian(hdr[0x0C4..0x0CC], (ulong)fileBytes.Length);

            // Version tracking GUIDs
            Guid.NewGuid().ToByteArray().CopyTo(hdr[0x0D4..0x0E4]);
            BinaryPrimitives.WriteUInt64LittleEndian(hdr[0x0E4..0x0EC], 1UL);
            Guid.NewGuid().ToByteArray().CopyTo(hdr[0x0EC..0x0FC]);

            // Build numbers
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[0x118..0x11C], OneNoteBuildNumber);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[0x11C..0x120], OneNoteBuildNumber);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[0x120..0x124], OneNoteBuildNumber);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[0x124..0x128], OneNoteBuildNumber);

            return fileBytes;
        }

        private void Align8()
        {
            while ((_stream.Position & 7) != 0) _stream.WriteByte(0);
        }

        private void WriteUInt32(uint v)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(b, v);
            _stream.Write(b);
        }

        private void WriteUInt64(ulong v)
        {
            Span<byte> b = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(b, v);
            _stream.Write(b);
        }
    }

    private static byte[] EncodeFileNode(uint fileNodeId, int baseType, ulong refStp, uint refCb, byte[] body)
    {
        int refLen = baseType is 1 or 2 ? 12 : 0; // stpFormat=0 (8B), cbFormat=0 (4B)
        int totalSize = 4 + refLen + body.Length;
        var buf = new byte[totalSize];

        // [MS-ONESTORE] 2.4.3 FileNode: Bit 31 (Reserved) MUST ALWAYS be 1!
        uint header = 0x80000000u
                      | (fileNodeId & 0x3FFu)
                      | (((uint)totalSize & 0x1FFFu) << 10)
                      | (((uint)baseType & 0xFu) << 27);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), header);

        int p = 4;
        if (baseType is 1 or 2)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(p, 8), refStp);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(p + 8, 4), refCb);
            p += 12;
        }

        if (body.Length > 0)
        {
            Buffer.BlockCopy(body, 0, buf, p, body.Length);
        }

        return buf;
    }

    private static byte[] EncodePropSet(
        IReadOnlyList<uint> oidRefs,
        IReadOnlyList<uint> osidRefs,
        IReadOnlyList<(uint PropId, byte[] Data, bool BoolVal)> props)
    {
        using var ms = new MemoryStream(128);
        bool hasOsids = osidRefs.Count > 0;

        // ObjectSpaceObjectStreamHeader for OIDs: Bit31 = OsidStreamNotPresent, Bit30 = ExtendedStreamsPresent (0)
        uint oidHeader = ((uint)oidRefs.Count & 0xFFFFFFu) | (hasOsids ? 0u : 0x80000000u);
        WriteUInt32(ms, oidHeader);
        foreach (uint c in oidRefs) WriteUInt32(ms, c);

        if (hasOsids)
        {
            uint osidHeader = ((uint)osidRefs.Count & 0xFFFFFFu);
            WriteUInt32(ms, osidHeader);
            foreach (uint c in osidRefs) WriteUInt32(ms, c);
        }

        // PropertySet: uint16 cProperties + rgPrids + rgData
        WriteUInt16(ms, (ushort)props.Count);
        foreach (var (pid, _, boolVal) in props)
        {
            uint packedPid = boolVal ? (pid | 0x80000000u) : (pid & 0x7FFFFFFFu);
            WriteUInt32(ms, packedPid);
        }

        foreach (var (pid, data, _) in props)
        {
            byte propType = (byte)((pid >> 26) & 0x1Fu);
            if (propType == 0x07) // FourBytesOfLengthFollowedByData
            {
                WriteUInt32(ms, (uint)data.Length);
                if (data.Length > 0) ms.Write(data, 0, data.Length);
            }
            else if (data.Length > 0)
            {
                ms.Write(data, 0, data.Length);
            }
        }

        return ms.ToArray();
    }

    private static (uint, byte[], bool) PropBool(uint propId, bool val) => (propId, [], val);
    private static (uint, byte[], bool) PropByte(uint propId, byte val) => (propId, [val], false);
    private static (uint, byte[], bool) PropOid(uint propId) => (propId, [], false);
    private static (uint, byte[], bool) PropOidArray(uint propId, uint count) => (propId, UInt32Bytes(count), false);
    private static (uint, byte[], bool) PropOsidArray(uint propId, uint count) => (propId, UInt32Bytes(count), false);
    private static (uint, byte[], bool) PropUInt16(uint propId, ushort val)
    {
        var b = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, val);
        return (propId, b, false);
    }
    private static (uint, byte[], bool) PropUInt32(uint propId, uint val) => (propId, UInt32Bytes(val), false);
    private static (uint, byte[], bool) PropUInt64(uint propId, ulong val)
    {
        var b = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(b, val);
        return (propId, b, false);
    }
    private static (uint, byte[], bool) PropFloat(uint propId, float val)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(b, val);
        return (propId, b, false);
    }
    private static (uint, byte[], bool) PropBytes(uint propId, byte[] bytes) => (propId, bytes, false);
    private static (uint, byte[], bool) PropUtf16Null(uint propId, string text) => (propId, Encoding.Unicode.GetBytes(text + "\0"), false);
    private static (uint, byte[], bool) PropUtf16Raw(uint propId, string text) => (propId, Encoding.Unicode.GetBytes(text), false);

    /// <summary>
    /// Encodes paragraph text for <c>jcidRichTextOENode</c> per [MS-ONE] 2.2.23 &amp; 3.1:
    /// strips line feeds (0x0A), uses <c>TextExtendedAscii</c> (0x1C003498) for pure ASCII strings
    /// (matching OneNote 2010–365), and <c>RichEditTextUnicode</c> (0x1C001C22) for non-ASCII Unicode text.
    /// </summary>
    private static (uint, byte[], bool) PropRichText(string text)
    {
        string clean = (text ?? string.Empty).Replace("\n", string.Empty);
        bool allAscii = true;
        for (int i = 0; i < clean.Length; i++)
        {
            char c = clean[i];
            if (c < 0x20 || c > 0x7E)
            {
                allAscii = false;
                break;
            }
        }

        if (allAscii)
        {
            return (PropTextExtendedAscii, Encoding.ASCII.GetBytes(clean), false);
        }

        // [MS-ONE] 2.2.5 / 2.2.9: RichEditTextUnicode is a WzInAtom (null-terminated UTF-16LE string)!
        return (PropRichEditTextUnicode, Encoding.Unicode.GetBytes(clean + "\0"), false);
    }

    private static byte[] UInt32Bytes(uint val)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, val);
        return b;
    }

    private static uint MakeCompactId(uint n, uint guidIndex) => (n & 0xFFu) | (guidIndex << 8);

    private static byte[] MakeExGuidBytes(Guid guid, uint n)
    {
        var b = new byte[20];
        guid.ToByteArray().CopyTo(b, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16, 4), n);
        return b;
    }

    private static byte[] MakeRevisionListStartBody(Guid osidGuid)
    {
        var b = new byte[24];
        osidGuid.ToByteArray().CopyTo(b, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16, 4), 1u);
        // bytes 20..23 = nInstanceIgnored (0)
        return b;
    }

    private static byte[] MakeRevisionManifestStart6Body(Guid revGuid, uint revisionRole)
    {
        var b = new byte[46];
        revGuid.ToByteArray().CopyTo(b, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16, 4), 1u);
        // bytes 20..39 = ridDependent (zero)
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(40, 4), revisionRole);
        // bytes 44..45 = odcsDefault (0)
        return b;
    }

    private static byte[] MakeEmptyDependencyOverridesBody(uint depOverridesCrc)
    {
        var b = new byte[12];
        // c8bitOverrides = 0, c32bitOverrides = 0, crc = CRC32 over uint32[] cRef values of the revision's declared objects
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8, 4), depOverridesCrc);
        return b;
    }

    private static byte[] MakeRootObjectRef3Body(Guid objGuid, uint n, uint rootRole)
    {
        var b = new byte[24];
        objGuid.ToByteArray().CopyTo(b, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16, 4), n);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(20, 4), rootRole);
        return b;
    }

    private static uint ArgbToColorRef(uint argb)
    {
        byte r = (byte)((argb >> 16) & 0xFFu);
        byte g = (byte)((argb >> 8) & 0xFFu);
        byte b = (byte)(argb & 0xFFu);
        return r | ((uint)g << 8) | ((uint)b << 16);
    }

    private static uint ToOneNoteTime32(DateTime utc)
    {
        var epoch = new DateTime(1980, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        double sec = (utc.ToUniversalTime() - epoch).TotalSeconds;
        return sec > 0 && sec < uint.MaxValue ? (uint)sec : 0u;
    }

    private static void WriteUInt16(Stream ms, ushort val)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, val);
        ms.Write(b);
    }

    private static void WriteUInt32(Stream ms, uint val)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, val);
        ms.Write(b);
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        const uint poly = 0xEDB88320u;
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1u) != 0 ? (c >> 1) ^ poly : (c >> 1);
            }
            table[i] = c;
        }
        return table;
    }

    public static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < data.Length; i++)
        {
            crc = Crc32Table[(crc ^ data[i]) & 0xFFu] ^ (crc >> 8);
        }
        return crc ^ 0xFFFFFFFFu;
    }
}
