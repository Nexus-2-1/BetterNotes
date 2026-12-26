using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using BetterNotes.Core.Models;

namespace BetterNotes.Core.Import;

/// <summary>
/// Pure-C# offline parser for Microsoft OneNote section files (.one) and notebook packages (.onepkg),
/// implementing [MS-ONESTORE] (Revision Store File Format) and [MS-ONE] (OneNote File Format).
/// Requires NO OneNote installation or internet connection.
/// </summary>
public static class OneNoteBinaryParser
{
    // [MS-ONESTORE] Mandatory GUIDs
    public static readonly Guid OneNoteSectionFileTypeGuid = new("7B5C52E4-D88C-4DA7-AEB1-5378D02996D3");
    public static readonly Guid OneNoteFileFormatGuid = new("109ADD3F-911B-49F5-A5D0-1791EDC8AED8");
    private static readonly Guid FileDataStoreObjectHeaderGuid = new("BDE316E7-2665-4511-A4C4-8D4D0B7A9EAC");

    private const ulong FileNodeListHeaderMagic = 0xA4567AB1F5F7F4C4UL;
    private const ulong FileNodeListFooterMagic = 0x8BC215C38233BA4BUL;

    // [MS-ONESTORE] FileNodeIDs
    private const uint FndObjectSpaceManifestRoot = 0x004;
    private const uint FndObjectSpaceManifestListReference = 0x008;
    private const uint FndObjectSpaceManifestListStart = 0x00C;
    private const uint FndRevisionManifestListReference = 0x010;
    private const uint FndRevisionManifestListStart = 0x014;
    private const uint FndRevisionManifestStart4 = 0x01B;
    private const uint FndRevisionManifestStart6 = 0x01E;
    private const uint FndRevisionManifestStart7 = 0x01F;
    private const uint FndGlobalIdTableStart2 = 0x022;
    private const uint FndGlobalIdTableEntry = 0x024;
    private const uint FndGlobalIdTableEntry2 = 0x025;
    private const uint FndGlobalIdTableEntry3 = 0x026;
    private const uint FndObjectDeclarationWithRefCount = 0x02D;
    private const uint FndObjectDeclarationWithRefCount2 = 0x02E;
    private const uint FndObjectDeclarationFileData3RefCount = 0x072;
    private const uint FndObjectDeclarationFileData3LargeRefCount = 0x073;
    private const uint FndReadOnlyObjectDeclaration2RefCount = 0x0C4;
    private const uint FndReadOnlyObjectDeclaration2LargeRefCount = 0x0C5;
    private const uint FndObjectDeclaration2RefCount = 0x0A4;
    private const uint FndObjectDeclaration2LargeRefCount = 0x0A5;
    private const uint FndObjectGroupListReference = 0x0B0;
    private const uint FndObjectGroupStart = 0x0B4;
    private const uint FndFileDataStoreListReference = 0x090;
    private const uint FndFileDataStoreObjectReference = 0x094;
    private const uint FndChunkTerminator = 0x0FF;

    // [MS-ONE] JCID lower 16-bit indices (flag bits in upper 16 bits vary by object type)
    private const uint JcidIdxCharacterStyle = 0x0001;
    private const uint JcidIdxSectionNode = 0x0007;
    private const uint JcidIdxPageSeriesNode = 0x0008;
    private const uint JcidIdxPageNode = 0x000B;
    private const uint JcidIdxOutlineNode = 0x000C;
    private const uint JcidIdxOutlineElementNode = 0x000D;
    private const uint JcidIdxRichTextOeNode = 0x000E;
    private const uint JcidIdxImageNode = 0x0011;
    private const uint JcidIdxInkContainer = 0x0014;
    private const uint JcidIdxTitleNode = 0x002C;
    private const uint JcidIdxPageMetaData = 0x0030;
    private const uint JcidIdxEmbeddedFileNode = 0x0035;
    private const uint JcidIdxPageManifestNode = 0x0037;
    private const uint JcidIdxInkDataNode = 0x003B;
    private const uint JcidIdxInkStrokeNode = 0x0047;
    private const uint JcidIdxInkToolProperties = 0x0048;
    private const uint JcidIdxParagraphStyle = 0x004D;

    // [MS-ONE] Property IDs (full 32-bit packed PropertyIDs with MSB=0)
    private const uint PropLayoutMaxWidth = 0x14001C1B;
    private const uint PropLayoutMaxHeight = 0x14001C1C;
    private const uint PropIsLayoutSizeSetByUser = 0x08001CBD;
    private const uint PropLayoutMaxWidthLegacy = 0x14001C12;
    private const uint PropOffsetFromParentHoriz = 0x14001C14;
    private const uint PropOffsetFromParentVert = 0x14001C15;
    private const uint PropInkScalingX = 0x14001C46;
    private const uint PropInkScalingY = 0x14001C47;
    private const uint PropRichEditTextUnicode = 0x1C001C22;
    private const uint PropTextExtendedAscii = 0x1C003498;
    private const uint PropContentChildNodes = 0x24001C1F;
    private const uint PropElementChildNodes = 0x24001C20;
    private const uint PropNotebookManagementEntityGuid = 0x1C001C30;
    private const uint PropPageTitleNodes = 0x24001D5F;
    private const uint PropChildGraphSpaceNodes = 0x2C001D63;
    private const uint PropIsDeletedGraphSpaceContent = 0x08001D7B;
    private const uint PropMetaDataAboveGraphSpace = 0x24003442;
    private const uint PropPictureContainer = 0x20001C3F;
    private const uint PropPrintoutSourceRef = 0x200035C1;
    private const uint PropEmbeddedFileContainer = 0x20001D9B;
    private const uint PropEmbeddedFileContainerLegacy = 0x20001C3E;
    private const uint PropEmbeddedFileName = 0x1C001D9C;
    private const uint PropEmbeddedFileNameAlt = 0x1C001D9D;
    private const uint PropEmbeddedFileNameLegacy = 0x1C001D77;
    private const uint PropImageFilename = 0x1C001DD7;
    private const uint PropPictureWidth = 0x140034CD;
    private const uint PropPictureHeight = 0x140034CE;
    private const uint PropPictureWidthLegacy = 0x14001C3C;
    private const uint PropPictureHeightLegacy = 0x14001C3D;
    private const uint PropCachedTitleString = 0x1C001CF3;
    private const uint PropPageLevel = 0x14001DFF;
    private const uint PropPageLevelLegacy = 0x14001D0C;
    private const uint PropCreationTimeStamp = 0x14001D09;
    private const uint PropParagraphStyleRef = 0x2000342C;
    private const uint PropTextRunIndex = 0x1C001E12;
    private const uint PropCharacterStyleRefs = 0x24001E13;
    private const uint PropFontName = 0x1C001C0A;
    private const uint PropFontSizeHalfPt = 0x10001C0B;
    private const uint PropFontColor = 0x14001C0C;
    private const uint PropHighlightColor = 0x14001C0D;
    private const uint PropBold = 0x08001C04;
    private const uint PropItalic = 0x08001C05;
    private const uint PropUnderline = 0x08001C06;
    private const uint PropStrikethrough = 0x08001C07;
    private const uint PropSuperscript = 0x08001C08;
    private const uint PropSubscript = 0x08001C09;
    private const uint PropInkDataRef = 0x20003415;
    private const uint PropInkStrokesRef = 0x24003416;
    private const uint PropInkStrokePropsRef = 0x20003409;
    private const uint PropInkMetricTable = 0x1C00340A;
    private const uint PropInkPath = 0x1C00340B;
    private const uint PropInkToolWidth = 0x1400340C;
    private const uint PropInkToolHeight = 0x1400340D;
    private const uint PropInkToolHighlighter = 0x0800340E;
    private const uint PropInkToolColor = 0x1400340F;
    private const uint PropInkIgnorePressure = 0x08003411;
    private const uint PropInkPenTip = 0x0C003412;
    private const uint PropInkRasterOperation = 0x0C003413;
    private const uint PropInkTransparency = 0x0C003414;
    private const uint PropInkFlags = 0x1000341B;
    private const uint PropInkStrokeSubType = 0x0C00341C;
    private const uint PropGridVisible = 0x08001CDC;
    private const uint PropGridSpacingHoriz = 0x14001C9E;
    private const uint PropGridSpacingVert = 0x14001C9F;

    private static readonly Guid MetricGuidX = new("598A6A8F-52C0-4BA0-93AF-AF357411A561");
    private static readonly Guid MetricGuidY = new("B53F9F75-04E0-4498-A7EE-C30DBB5A9011");
    private static readonly Guid MetricGuidPressure = new("7307502D-F9F4-4E18-B3F2-2CE1B1A3610C");

    // OneNote layout units: 1 unit = 0.5 inch = 48.0 DIPs (96 DPI). Ink HIMETRIC = 0.01 mm (2540 units/in).
    private const double HalfInchToDip = 48.0;
    private const double HimetricToDip = 96.0 / 2540.0;

    public static bool IsOneNoteFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;
        string ext = Path.GetExtension(filePath);
        return ext.Equals(".one", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".onepkg", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Parses either a single .one section file or a .onepkg CAB archive containing multiple .one sections.
    /// </summary>
    public static OneNoteImportBundle ParseFile(string filePath)
    {
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException("OneNote file not found.", filePath);
        }

        string ext = Path.GetExtension(filePath);
        if (ext.Equals(".onepkg", StringComparison.OrdinalIgnoreCase))
        {
            return ParseOnePkgFile(filePath);
        }

        var section = ParseOneSectionBytes(File.ReadAllBytes(filePath), Path.GetFileNameWithoutExtension(filePath));
        return new OneNoteImportBundle
        {
            SourceFilePath = filePath,
            Name = section.Name,
            IsNotebookPackage = false,
            EngineUsed = "Offline Binary Parser",
            Sections = [section]
        };
    }

    public static OneNoteImportBundle ParseOnePkgFile(string onepkgPath)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"BetterNotes_OnePkg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var extractedOneFiles = ExtractOnePkgArchive(onepkgPath, tempDir);
            if (extractedOneFiles.Count == 0)
            {
                throw new InvalidDataException("No OneNote section (.one) files were found inside this .onepkg archive.");
            }

            var bundle = new OneNoteImportBundle
            {
                SourceFilePath = onepkgPath,
                Name = Path.GetFileNameWithoutExtension(onepkgPath),
                IsNotebookPackage = true,
                EngineUsed = "Offline Binary Parser"
            };

            var (tocOrder, tocColors) = ExtractSectionMetadataFromOneToc2(tempDir);

            // Order sections according to OneNote's .onetoc2 tab order (instead of alphabetical filename order)
            if (tocOrder.Count > 0)
            {
                var orderMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < tocOrder.Count; i++)
                {
                    orderMap.TryAdd(tocOrder[i], i);
                }
                extractedOneFiles = extractedOneFiles
                    .OrderBy(p => orderMap.TryGetValue(Path.GetFileName(p), out int idx) ? idx : int.MaxValue)
                    .ThenBy(p => Path.GetRelativePath(tempDir, p), StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            foreach (var oneFile in extractedOneFiles)
            {
                try
                {
                    string relDir = Path.GetDirectoryName(Path.GetRelativePath(tempDir, oneFile)) ?? string.Empty;
                    string baseName = Path.GetFileNameWithoutExtension(oneFile);
                    // Preserve OneNote Section Group subfolder hierarchy in the section name when present
                    string sectionName = string.IsNullOrWhiteSpace(relDir) || relDir == "."
                        ? baseName
                        : $"{relDir.Replace('\\', '/').Trim('/')} / {baseName}";

                    var sec = ParseOneSectionBytes(File.ReadAllBytes(oneFile), sectionName);
                    if (string.IsNullOrWhiteSpace(sec.ColorHex) &&
                        tocColors.TryGetValue(Path.GetFileName(oneFile), out var tocColor))
                    {
                        sec.ColorHex = tocColor;
                    }
                    bundle.Sections.Add(sec);
                }
                catch (Exception ex)
                {
                    bundle.Warnings.Add($"Skipped section '{Path.GetFileName(oneFile)}': {ex.Message}");
                }
            }

            if (bundle.Sections.Count == 0)
            {
                throw new InvalidDataException("Could not parse any sections inside this .onepkg archive.");
            }

            return bundle;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// Unpacks a Microsoft CAB (.onepkg) archive into <paramref name="destDir"/> using Windows' built-in expand.exe.
    /// </summary>
    public static List<string> ExtractOnePkgArchive(string onepkgPath, string destDir)
    {
        Directory.CreateDirectory(destDir);
        string expandExe = Path.Combine(Environment.SystemDirectory, "expand.exe");
        if (!File.Exists(expandExe))
        {
            expandExe = "expand.exe";
        }

        var psi = new ProcessStartInfo
        {
            FileName = expandExe,
            Arguments = $"\"{onepkgPath}\" -F:* \"{destDir}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var proc = Process.Start(psi);
        if (proc != null)
        {
            proc.WaitForExit(30_000);
        }

        return Directory.GetFiles(destDir, "*.one", SearchOption.AllDirectories)
            .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Parses a single OneNote section (.one) binary buffer per [MS-ONESTORE] &amp; [MS-ONE].
    /// </summary>
    public static OneNoteImportedSection ParseOneSectionBytes(byte[] data, string sectionName)
    {
        if (data.Length < 1024)
        {
            throw new InvalidDataException("File is too small to be a valid OneNote (.one) section file.");
        }

        var fileTypeGuid = ReadGuid(data, 0);
        var fileFormatGuid = ReadGuid(data, 48);
        if (fileTypeGuid != OneNoteSectionFileTypeGuid && fileFormatGuid != OneNoteFileFormatGuid)
        {
            throw new InvalidDataException("File does not have a valid OneNote (.one) header.");
        }

        // Read fcrFileNodeListRoot (FileChunkReference64x32 at Header offset 0xAC = 172)
        ulong rootStp = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(0xAC, 8));
        uint rootCb = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0xB4, 4));

        // Verify magic; if a legacy/variant header shifted it, locate the first FileNodeListHeader magic
        if (!HasValidListMagic(data, rootStp))
        {
            rootStp = FindFirstListHeaderOffset(data);
            rootCb = rootStp > 0 ? (uint)Math.Min((ulong)data.Length - rootStp, 4096UL) : 0;
        }

        var store = new RevisionStoreContext(data);
        if (rootStp > 0 && rootCb >= 36)
        {
            store.WalkFileNodeList(rootStp, rootCb);
        }

        var section = new OneNoteImportedSection
        {
            Name = string.IsNullOrWhiteSpace(sectionName) ? "Imported Section" : sectionName,
            ColorHex = TryExtractSectionColorHex(store) ?? string.Empty
        };

        var pages = BuildPagesFromStore(store);
        if (pages.Count > 0)
        {
            section.Pages.AddRange(pages);
        }
        else
        {
            // Graceful fallback for exotic/newer .one variants: recover any embedded images & UTF-16 text chunks
            var recovered = BuildFallbackRecoveredPage(data, section.Name);
            section.Pages.Add(recovered);
        }

        return section;
    }

    private static string? TryExtractSectionColorHex(RevisionStoreContext store)
    {
        const uint PropSectionColor = 0x14001CBEu;
        foreach (var obj in store.Objects.Values)
        {
            if ((obj.Jcid & 0xFFFFu) == 0x0031u &&
                obj.Properties.TryGetValue(PropSectionColor, out var pv))
            {
                string? hex = ColorRefToHex((uint)pv.IntVal);
                if (hex != null) return hex;
            }
        }
        return null;
    }

    private static (List<string> OrderedFileNames, Dictionary<string, string> ColorsByFileName) ExtractSectionMetadataFromOneToc2(string extractedDir)
    {
        var orderedNames = new List<string>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var colors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var tocFiles = Directory.GetFiles(extractedDir, "*.onetoc2", SearchOption.AllDirectories)
                .OrderBy(p => p.Length) // Prefer root Open Notebook.onetoc2 first
                .ToList();
            foreach (string tocFile in tocFiles)
            {
                byte[] data = File.ReadAllBytes(tocFile);
                if (data.Length < 1024) continue;
                // Scan UTF-16LE ".one\0" entries followed immediately by 4-byte COLORREF in OneNote 2007/365 .onetoc2
                byte[] suffix = Encoding.Unicode.GetBytes(".one\0");
                for (int i = 1024; i < data.Length - suffix.Length - 4; i++)
                {
                    bool match = true;
                    for (int j = 0; j < suffix.Length; j++)
                    {
                        if (data[i + j] != suffix[j]) { match = false; break; }
                    }
                    if (!match) continue;

                    // Walk backward to start of UTF-16LE filename
                    int start = i;
                    while (start >= 2)
                    {
                        ushort ch = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(start - 2, 2));
                        if (ch < 32 || ch > 0xFFFD || ch == '<' || ch == '>' || ch == ':' || ch == '"' || ch == '/' || ch == '\\' || ch == '|' || ch == '?' || ch == '*')
                        {
                            break;
                        }
                        start -= 2;
                    }
                    int nameByteLen = (i + suffix.Length - 2) - start;
                    if (nameByteLen < 10 || nameByteLen > 240) continue;
                    string fileName = Encoding.Unicode.GetString(data, start, nameByteLen).Trim();
                    if (!fileName.EndsWith(".one", StringComparison.OrdinalIgnoreCase)) continue;

                    if (seenNames.Add(fileName))
                    {
                        orderedNames.Add(fileName);
                    }

                    uint colorRef = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i + suffix.Length, 4));
                    string? hex = ColorRefToHex(colorRef);
                    if (hex != null)
                    {
                        colors[fileName] = hex;
                    }
                }
            }
        }
        catch { }
        return (orderedNames, colors);
    }

    private static string? ColorRefToHex(uint colorRef)
    {
        // Standard Win32 COLORREF is 0x00BBGGRR (high byte must be 0x00; 0xFF000000 = automatic/none)
        if (colorRef == 0 || (colorRef & 0xFF000000u) != 0) return null;
        byte r = (byte)(colorRef & 0xFFu);
        byte g = (byte)((colorRef >> 8) & 0xFFu);
        byte b = (byte)((colorRef >> 16) & 0xFFu);
        return OneNoteImportWriter.NormalizeImportedSectionColor($"#{r:X2}{g:X2}{b:X2}");
    }

    private static bool HasValidListMagic(byte[] data, ulong offset)
    {
        if (offset == 0 || offset + 16 > (ulong)data.Length) return false;
        return BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan((int)offset, 8)) == FileNodeListHeaderMagic;
    }

    private static ulong FindFirstListHeaderOffset(byte[] data)
    {
        byte[] magicBytes = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(magicBytes, FileNodeListHeaderMagic);
        for (int i = 1024; i <= data.Length - 36; i += 4)
        {
            if (data[i] == magicBytes[0] &&
                data[i + 1] == magicBytes[1] &&
                data[i + 2] == magicBytes[2] &&
                data[i + 3] == magicBytes[3] &&
                BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(i, 8)) == FileNodeListHeaderMagic)
            {
                return (ulong)i;
            }
        }
        return 0;
    }

    private static Guid ReadGuid(byte[] data, int offset) =>
        new(data.AsSpan(offset, 16));

    // ==================== REVISION STORE WALKER ([MS-ONESTORE]) ====================

    private readonly record struct ExGuid(Guid Guid, uint N)
    {
        public static readonly ExGuid Zero = new(Guid.Empty, 0);
        public bool IsZero => Guid == Guid.Empty && N == 0;
    }

    private sealed class StoredObject
    {
        public ExGuid Oid { get; init; }
        public ExGuid ObjectSpaceId { get; init; }
        public uint Jcid { get; init; }
        public ulong DataStp { get; init; }
        public uint DataCb { get; init; }
        public Dictionary<uint, PropValue> Properties { get; } = new();
    }

    private sealed class PropValue
    {
        public byte Type { get; init; }
        public bool BoolVal { get; init; }
        public ulong IntVal { get; init; }
        public byte[]? Bytes { get; init; }
        public List<ExGuid>? ObjectIds { get; init; }
        public List<ExGuid>? ObjectSpaceIds { get; init; }
    }

    private sealed class RevisionStoreContext
    {
        public readonly byte[] Data;
        public readonly Dictionary<ExGuid, StoredObject> Objects = new();
        public readonly Dictionary<Guid, byte[]> FileDataBlobs = new();
        public readonly Dictionary<ExGuid, (Guid BlobGuid, string Extension)> FileDataRefs = new();
        private readonly HashSet<ulong> _visitedFragments = [];
        private Dictionary<uint, Guid> _globalGuidTable = new();
        private ExGuid _currentObjectSpaceId = ExGuid.Zero;

        public RevisionStoreContext(byte[] data)
        {
            Data = data;
        }

        public void WalkFileNodeList(ulong stp, uint cb)
        {
            ulong curStp = stp;
            uint curCb = cb;
            int safety = 0;

            while (curStp > 0 && curCb >= 36 && safety++ < 2048)
            {
                if (!_visitedFragments.Add(curStp)) break;
                if (curStp + curCb > (ulong)Data.Length) break;

                int fragStart = (int)curStp;
                ulong magic = BinaryPrimitives.ReadUInt64LittleEndian(Data.AsSpan(fragStart, 8));
                if (magic != FileNodeListHeaderMagic) break;

                // Fragment layout: 16B FileNodeListHeader | rgFileNodes | 12B nextFragment (FileChunkReference64x32) | 8B footer
                int nodesStart = fragStart + 16;
                int nodesEnd = fragStart + (int)curCb - 20;
                if (nodesEnd < nodesStart) break;

                int pos = nodesStart;
                while (pos + 4 <= nodesEnd)
                {
                    uint header = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(pos, 4));
                    uint fileNodeId = header & 0x3FFu;
                    int size = (int)((header >> 10) & 0x1FFFu);
                    int stpFormat = (int)((header >> 23) & 0x3u);
                    int cbFormat = (int)((header >> 25) & 0x3u);
                    int baseType = (int)((header >> 27) & 0xFu);

                    if (fileNodeId == FndChunkTerminator || fileNodeId == 0 || size < 4)
                    {
                        break;
                    }
                    if (pos + size > nodesEnd)
                    {
                        break;
                    }

                    int bodyOffset = pos + 4;
                    int bodyLen = size - 4;
                    ProcessFileNode(fileNodeId, stpFormat, cbFormat, baseType, bodyOffset, bodyLen);

                    pos += size;
                }

                // Follow linked nextFragment
                int nextOff = fragStart + (int)curCb - 20;
                ulong nextStp = BinaryPrimitives.ReadUInt64LittleEndian(Data.AsSpan(nextOff, 8));
                uint nextCb = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(nextOff + 8, 4));
                if (nextStp == ulong.MaxValue || nextStp == 0 || nextCb == 0)
                {
                    break;
                }
                curStp = nextStp;
                curCb = nextCb;
            }
        }

        private void ProcessFileNode(uint fileNodeId, int stpFormat, int cbFormat, int baseType, int bodyOffset, int bodyLen)
        {
            int cur = bodyOffset;
            int end = bodyOffset + bodyLen;

            ulong refStp = 0;
            uint refCb = 0;
            if (baseType is 1 or 2)
            {
                if (!ReadCompressedRef(ref cur, end, stpFormat, cbFormat, out refStp, out refCb))
                {
                    return;
                }
            }

            switch (fileNodeId)
            {
                case FndObjectSpaceManifestListReference:
                    if (refStp > 0 && refCb >= 36)
                    {
                        var savedTable = _globalGuidTable;
                        var savedOsid = _currentObjectSpaceId;
                        if (cur + 20 <= end)
                        {
                            _currentObjectSpaceId = ReadExGuid(cur);
                        }
                        WalkFileNodeList(refStp, refCb);
                        _currentObjectSpaceId = savedOsid;
                        _globalGuidTable = savedTable;
                    }
                    break;

                case FndObjectSpaceManifestListStart:
                case FndRevisionManifestListStart:
                    if (cur + 20 <= end)
                    {
                        var osid = ReadExGuid(cur);
                        if (!osid.IsZero)
                        {
                            _currentObjectSpaceId = osid;
                        }
                    }
                    break;

                case FndRevisionManifestListReference:
                case FndObjectGroupListReference:
                case FndFileDataStoreListReference:
                    if (refStp > 0 && refCb >= 36)
                    {
                        var savedTable = _globalGuidTable;
                        WalkFileNodeList(refStp, refCb);
                        _globalGuidTable = savedTable;
                    }
                    break;

                case FndGlobalIdTableStart2:
                case FndObjectGroupStart:
                    _globalGuidTable = new Dictionary<uint, Guid>();
                    break;

                case FndGlobalIdTableEntry:
                    if (cur + 20 <= end)
                    {
                        uint index = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(cur, 4));
                        var guid = ReadGuid(Data, cur + 4);
                        _globalGuidTable[index] = guid;
                    }
                    break;

                case FndFileDataStoreObjectReference:
                    if (cur + 16 <= end && refStp > 0 && refCb > 36)
                    {
                        var guidRef = ReadGuid(Data, cur);
                        var blob = ReadFileDataStoreObject(refStp, refCb);
                        if (blob != null)
                        {
                            FileDataBlobs[guidRef] = blob;
                        }
                    }
                    break;

                case FndObjectDeclarationFileData3RefCount:
                case FndObjectDeclarationFileData3LargeRefCount:
                    ParseFileData3Ref(cur, end, isLargeRefCount: fileNodeId == FndObjectDeclarationFileData3LargeRefCount);
                    break;

                case FndObjectDeclaration2RefCount:
                case FndObjectDeclaration2LargeRefCount:
                case FndReadOnlyObjectDeclaration2RefCount:
                case FndReadOnlyObjectDeclaration2LargeRefCount:
                    // ObjectDeclaration2Body: 4B CompactID (oid) + 4B JCID + 1B flags (fHasOidReferences/etc.)
                    if (cur + 9 <= end && refStp > 0 && refCb > 0)
                    {
                        var oid = ReadCompactId(cur);
                        uint jcid = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(cur + 4, 4));
                        var obj = new StoredObject
                        {
                            Oid = oid,
                            ObjectSpaceId = _currentObjectSpaceId,
                            Jcid = jcid,
                            DataStp = refStp,
                            DataCb = refCb
                        };
                        ParseObjectSpaceObjectPropSet(obj);
                        if (!oid.IsZero)
                        {
                            Objects[oid] = obj;
                        }
                    }
                    break;
            }
        }

        private void ParseFileData3Ref(int cur, int end, bool isLargeRefCount)
        {
            int cRefBytes = isLargeRefCount ? 4 : 1;
            if (cur + 8 + cRefBytes + 4 > end) return;

            var oid = ReadCompactId(cur);
            int p = cur + 8 + cRefBytes;
            int cchRef = (int)BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(p, 4));
            p += 4;
            int byteLenRef = cchRef * 2;
            if (cchRef <= 0 || p + byteLenRef > end) return;

            string refStr = Encoding.Unicode.GetString(Data, p, byteLenRef);
            p += byteLenRef;

            string ext = string.Empty;
            if (p + 4 <= end)
            {
                int cchExt = (int)BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(p, 4));
                p += 4;
                if (cchExt > 0 && p + cchExt * 2 <= end)
                {
                    ext = Encoding.Unicode.GetString(Data, p, cchExt * 2).Trim('\0');
                }
            }

            // Typical refStr is "<ifndf>{6AEBA541-10EE-4693-89DC-A36CBF365ECA}"
            int braceStart = refStr.IndexOf('{');
            int braceEnd = braceStart >= 0 ? refStr.IndexOf('}', braceStart + 1) : -1;
            if (braceStart >= 0 && braceEnd > braceStart &&
                Guid.TryParse(refStr.AsSpan(braceStart, braceEnd - braceStart + 1), out var blobGuid))
            {
                FileDataRefs[oid] = (blobGuid, ext);
            }
        }

        private byte[]? ReadFileDataStoreObject(ulong stp, uint cb)
        {
            if (stp + 36 > (ulong)Data.Length) return null;
            int off = (int)stp;
            var hdrGuid = ReadGuid(Data, off);
            if (hdrGuid != FileDataStoreObjectHeaderGuid) return null;
            ulong dataLen = BinaryPrimitives.ReadUInt64LittleEndian(Data.AsSpan(off + 16, 8));
            int payloadOff = off + 36; // 16B guidHeader + 8B cbLength + 4B unused + 8B reserved
            if (dataLen == 0 || payloadOff + (long)dataLen > Data.Length)
            {
                return null;
            }
            var bytes = new byte[dataLen];
            Buffer.BlockCopy(Data, payloadOff, bytes, 0, (int)dataLen);
            return bytes;
        }

        private void ParseObjectSpaceObjectPropSet(StoredObject obj)
        {
            if (obj.DataStp == 0 || obj.DataStp + obj.DataCb > (ulong)Data.Length) return;
            int pos = (int)obj.DataStp;
            int end = pos + (int)obj.DataCb;

            // [MS-ONESTORE] 2.6.5 ObjectSpaceObjectStreamHeader:
            //   Bit 31 (0x80000000): OsidStreamNotPresent (if 1, neither OSIDs nor ContextIDs exist)
            //   Bit 30 (0x40000000): ExtendedStreamsPresent (if 1 and OsidStreamNotPresent==0, ContextIDs follows OSIDs)
            var oidRefs = ReadCompactIdStream(ref pos, end, out bool osidNotPresent, out bool extendedStreamsPresent);
            List<ExGuid> osidRefs = [];
            if (!osidNotPresent && pos < end)
            {
                osidRefs = ReadCompactIdStream(ref pos, end, out _, out _);
                if (extendedStreamsPresent && pos < end)
                {
                    _ = ReadCompactIdStream(ref pos, end, out _, out _);
                }
            }

            if (pos + 2 > end) return;
            int cProperties = BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan(pos, 2));
            pos += 2;

            if (cProperties <= 0 || pos + (cProperties * 4) > end) return;
            var propIds = new uint[cProperties];
            for (int i = 0; i < cProperties; i++)
            {
                propIds[i] = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(pos, 4));
                pos += 4;
            }

            int oidCursor = 0;
            int osidCursor = 0;
            for (int i = 0; i < cProperties; i++)
            {
                uint pid = propIds[i];
                byte type = (byte)((pid >> 26) & 0x1Fu);
                bool boolBit = (pid >> 31) != 0;

                switch (type)
                {
                    case 0x01: // NoData
                        obj.Properties[pid] = new PropValue { Type = type };
                        break;
                    case 0x02: // Bool (stored inline in MSB of PropertyID!)
                        obj.Properties[pid & 0x7FFFFFFFu] = new PropValue { Type = type, BoolVal = boolBit };
                        break;
                    case 0x03: // 1 byte
                        if (pos + 1 > end) return;
                        obj.Properties[pid] = new PropValue { Type = type, IntVal = Data[pos] };
                        pos += 1;
                        break;
                    case 0x04: // 2 bytes
                        if (pos + 2 > end) return;
                        obj.Properties[pid] = new PropValue { Type = type, IntVal = BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan(pos, 2)) };
                        pos += 2;
                        break;
                    case 0x05: // 4 bytes
                        if (pos + 4 > end) return;
                        obj.Properties[pid] = new PropValue { Type = type, IntVal = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(pos, 4)) };
                        pos += 4;
                        break;
                    case 0x06: // 8 bytes
                        if (pos + 8 > end) return;
                        obj.Properties[pid] = new PropValue { Type = type, IntVal = BinaryPrimitives.ReadUInt64LittleEndian(Data.AsSpan(pos, 8)) };
                        pos += 8;
                        break;
                    case 0x07: // 4-byte length + bytes
                        if (pos + 4 > end) return;
                        int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(pos, 4));
                        pos += 4;
                        if (len < 0 || pos + len > end) return;
                        var bytes = new byte[len];
                        Buffer.BlockCopy(Data, pos, bytes, 0, len);
                        pos += len;
                        obj.Properties[pid] = new PropValue { Type = type, Bytes = bytes };
                        break;
                    case 0x08: // Single ObjectID
                        if (oidCursor < oidRefs.Count)
                        {
                            obj.Properties[pid] = new PropValue { Type = type, ObjectIds = [oidRefs[oidCursor++]] };
                        }
                        break;
                    case 0x09: // Array of ObjectIDs (4-byte count in rgData)
                        if (pos + 4 > end) return;
                        int count = (int)BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(pos, 4));
                        pos += 4;
                        var refs = new List<ExGuid>(Math.Max(0, count));
                        for (int k = 0; k < count && oidCursor < oidRefs.Count; k++)
                        {
                            refs.Add(oidRefs[oidCursor++]);
                        }
                        obj.Properties[pid] = new PropValue { Type = type, ObjectIds = refs };
                        break;
                    case 0x0A: // Single ObjectSpaceID
                        if (osidCursor < osidRefs.Count)
                        {
                            obj.Properties[pid] = new PropValue { Type = type, ObjectSpaceIds = [osidRefs[osidCursor++]] };
                        }
                        break;
                    case 0x0C: // Single ContextID
                        break;
                    case 0x0B: // Array of OSIDs
                        if (pos + 4 > end) return;
                        int osidCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(pos, 4));
                        pos += 4;
                        var osidList = new List<ExGuid>(Math.Max(0, osidCount));
                        for (int k = 0; k < osidCount && osidCursor < osidRefs.Count; k++)
                        {
                            osidList.Add(osidRefs[osidCursor++]);
                        }
                        obj.Properties[pid] = new PropValue { Type = type, ObjectSpaceIds = osidList };
                        break;
                    case 0x0D: // Array of ContextIDs
                        if (pos + 4 > end) return;
                        pos += 4;
                        break;
                    case 0x10: // ArrayOfPropertyValues (skip nested length gracefully)
                        return;
                    case 0x11: // Nested PropertySet
                        return;
                    default:
                        return;
                }
            }
        }

        private List<ExGuid> ReadCompactIdStream(ref int pos, int end, out bool osidStreamNotPresent, out bool extendedStreamsPresent)
        {
            osidStreamNotPresent = true;
            extendedStreamsPresent = false;
            var list = new List<ExGuid>();
            if (pos + 4 > end) return list;

            uint header = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(pos, 4));
            pos += 4;
            int count = (int)(header & 0xFFFFFFu);
            osidStreamNotPresent = ((header >> 31) & 1u) != 0;
            extendedStreamsPresent = ((header >> 30) & 1u) != 0;

            for (int i = 0; i < count && pos + 4 <= end; i++)
            {
                list.Add(ReadCompactId(pos));
                pos += 4;
            }
            return list;
        }

        private ExGuid ReadExGuid(int offset)
        {
            var g = ReadGuid(Data, offset);
            uint n = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(offset + 16, 4));
            return new ExGuid(g, n);
        }

        private ExGuid ReadCompactId(int offset)
        {
            uint raw = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(offset, 4));
            uint n = raw & 0xFFu;
            uint guidIndex = raw >> 8;
            if (_globalGuidTable.TryGetValue(guidIndex, out var guid))
            {
                return new ExGuid(guid, n);
            }
            // Use deterministic synthetic GUID from guidIndex so references within the same revision still link
            Span<byte> b = stackalloc byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(b, guidIndex);
            return new ExGuid(new Guid(b), n);
        }

        private bool ReadCompressedRef(ref int cur, int end, int stpFormat, int cbFormat, out ulong stp, out uint cb)
        {
            stp = 0;
            cb = 0;

            switch (stpFormat)
            {
                case 0: // 8B uncompressed
                    if (cur + 8 > end) return false;
                    stp = BinaryPrimitives.ReadUInt64LittleEndian(Data.AsSpan(cur, 8));
                    cur += 8;
                    break;
                case 1: // 4B uncompressed
                    if (cur + 4 > end) return false;
                    stp = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(cur, 4));
                    cur += 4;
                    break;
                case 2: // 2B compressed (*8)
                    if (cur + 2 > end) return false;
                    stp = (ulong)BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan(cur, 2)) * 8UL;
                    cur += 2;
                    break;
                case 3: // 4B compressed (*8)
                    if (cur + 4 > end) return false;
                    stp = (ulong)BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(cur, 4)) * 8UL;
                    cur += 4;
                    break;
            }

            switch (cbFormat)
            {
                case 0: // 4B uncompressed
                    if (cur + 4 > end) return false;
                    cb = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(cur, 4));
                    cur += 4;
                    break;
                case 1: // 8B uncompressed
                    if (cur + 8 > end) return false;
                    cb = (uint)Math.Min(uint.MaxValue, BinaryPrimitives.ReadUInt64LittleEndian(Data.AsSpan(cur, 8)));
                    cur += 8;
                    break;
                case 2: // 1B compressed (*8)
                    if (cur + 1 > end) return false;
                    cb = (uint)Data[cur] * 8u;
                    cur += 1;
                    break;
                case 3: // 2B compressed (*8)
                    if (cur + 2 > end) return false;
                    cb = (uint)BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan(cur, 2)) * 8u;
                    cur += 2;
                    break;
            }

            return true;
        }
    }

    // ==================== [MS-ONE] OBJECT GRAPH -> BETTERNOTES PAGES ====================

    private sealed class ExtractedImageCandidate
    {
        public required Guid BlobGuid { get; init; }
        public required byte[] Bytes { get; init; }
        public required string FileName { get; init; }
        public Guid? PrintoutSourcePdfGuid { get; init; }
        public double X { get; init; }
        public double Y { get; init; }
        public double Width { get; init; }
        public double Height { get; init; }
    }

    private sealed class ExtractedPdfCandidate
    {
        public required Guid BlobGuid { get; init; }
        public required string FileName { get; init; }
        public required byte[] Bytes { get; init; }
        public double X { get; init; }
        public double Y { get; init; }
    }

    private static List<OneNoteImportedPage> BuildPagesFromStore(RevisionStoreContext store)
    {
        // Map each Page ObjectSpace (OSID) -> its live PageNode (preferring the PageNode referenced by PageManifestNode)
        var pageNodeByOsid = new Dictionary<ExGuid, StoredObject>();
        var pageNodeByOsidGuid = new Dictionary<Guid, StoredObject>();
        var manifestPageOids = new List<ExGuid>();

        foreach (var obj in store.Objects.Values)
        {
            if ((obj.Jcid & 0xFFFFu) == JcidIdxPageManifestNode)
            {
                if (obj.Properties.TryGetValue(PropContentChildNodes, out var chProp) && chProp.ObjectIds != null)
                {
                    foreach (var oid in chProp.ObjectIds)
                    {
                        if (store.Objects.TryGetValue(oid, out var target) &&
                            (target.Jcid & 0xFFFFu) == JcidIdxPageNode)
                        {
                            if (!manifestPageOids.Contains(oid)) manifestPageOids.Add(oid);
                            var osid = !target.ObjectSpaceId.IsZero ? target.ObjectSpaceId : obj.ObjectSpaceId;
                            if (!osid.IsZero)
                            {
                                pageNodeByOsid[osid] = target;
                                pageNodeByOsidGuid[osid.Guid] = target;
                            }
                        }
                    }
                }
            }
        }

        foreach (var obj in store.Objects.Values)
        {
            if ((obj.Jcid & 0xFFFFu) == JcidIdxPageNode && !obj.ObjectSpaceId.IsZero)
            {
                pageNodeByOsid.TryAdd(obj.ObjectSpaceId, obj);
                pageNodeByOsidGuid.TryAdd(obj.ObjectSpaceId.Guid, obj);
            }
        }

        // Follow [MS-ONE] SectionNode -> PageSeriesNode -> (PropChildGraphSpaceNodes OSIDs + PropMetaDataAboveGraphSpace PageMetaData)
        // This gives the EXACT OneNote page order AND pairs each page with its PageMetaData (where PageLevel & deleted flags live!).
        var orderedPageSeries = new List<StoredObject>();
        var seenSeries = new HashSet<ExGuid>();
        foreach (var secObj in store.Objects.Values.Where(o => (o.Jcid & 0xFFFFu) == JcidIdxSectionNode))
        {
            if (secObj.Properties.TryGetValue(PropElementChildNodes, out var chProp) && chProp.ObjectIds != null)
            {
                foreach (var oid in chProp.ObjectIds)
                {
                    if (seenSeries.Add(oid) && store.Objects.TryGetValue(oid, out var ps) &&
                        (ps.Jcid & 0xFFFFu) == JcidIdxPageSeriesNode)
                    {
                        orderedPageSeries.Add(ps);
                    }
                }
            }
        }
        foreach (var ps in store.Objects.Values.Where(o => (o.Jcid & 0xFFFFu) == JcidIdxPageSeriesNode))
        {
            if (seenSeries.Add(ps.Oid)) orderedPageSeries.Add(ps);
        }

        var orderedPairs = new List<(StoredObject PageObj, StoredObject? MetaObj)>();
        var addedPageOids = new HashSet<ExGuid>();

        foreach (var ps in orderedPageSeries)
        {
            var childOsids = ps.Properties.TryGetValue(PropChildGraphSpaceNodes, out var osidProp)
                ? osidProp.ObjectSpaceIds
                : null;
            var metaOids = ps.Properties.TryGetValue(PropMetaDataAboveGraphSpace, out var metaProp)
                ? metaProp.ObjectIds
                : null;

            if (childOsids == null || childOsids.Count == 0) continue;

            for (int i = 0; i < childOsids.Count; i++)
            {
                var osid = childOsids[i];
                StoredObject? metaObj = null;
                if (metaOids != null && i < metaOids.Count && store.Objects.TryGetValue(metaOids[i], out var mObj))
                {
                    metaObj = mObj;
                }

                // Skip pages that are in OneNote's deleted/recycle bin state
                if (metaObj != null &&
                    metaObj.Properties.TryGetValue(PropIsDeletedGraphSpaceContent, out var delProp) &&
                    delProp.BoolVal)
                {
                    continue;
                }

                if (!pageNodeByOsid.TryGetValue(osid, out var pageObj) &&
                    !pageNodeByOsidGuid.TryGetValue(osid.Guid, out pageObj))
                {
                    continue;
                }

                if (addedPageOids.Add(pageObj.Oid))
                {
                    orderedPairs.Add((pageObj, metaObj));
                }
            }
        }

        // Graceful fallback for partial/synthetic .one files without a PageSeriesNode
        if (orderedPairs.Count == 0)
        {
            var fallbackNodes = manifestPageOids.Count > 0
                ? manifestPageOids.Select(id => store.Objects[id]).ToList()
                : store.Objects.Values.Where(o => (o.Jcid & 0xFFFFu) == JcidIdxPageNode).ToList();

            foreach (var pageObj in fallbackNodes)
            {
                if (!addedPageOids.Add(pageObj.Oid)) continue;
                var pageMetaObj = store.Objects.Values.FirstOrDefault(o =>
                    (o.Jcid & 0xFFFFu) == JcidIdxPageMetaData && o.Oid.Guid == pageObj.Oid.Guid);
                orderedPairs.Add((pageObj, pageMetaObj));
            }
        }

        // Auto-detect whether PageLevel in this .one file is 0-based (standard Microsoft OneNote: omitted/0 = top-level, 1 = subpage, 2 = sub-subpage)
        // or 1-based (1 = top-level, 2 = subpage, 3 = sub-subpage).
        var rawLevels = new int[orderedPairs.Count];
        bool anyExplicitZeroOrMissing = false;
        int minPositiveLevel = int.MaxValue;
        for (int i = 0; i < orderedPairs.Count; i++)
        {
            var (pageObj, pageMetaObj) = orderedPairs[i];
            bool hasLvl =
                (pageMetaObj != null && pageMetaObj.Properties.TryGetValue(PropPageLevel, out var lvlProp)) ||
                pageObj.Properties.TryGetValue(PropPageLevel, out lvlProp) ||
                pageObj.Properties.TryGetValue(PropPageLevelLegacy, out lvlProp);
            if (!hasLvl || lvlProp!.IntVal == 0)
            {
                rawLevels[i] = 0;
                anyExplicitZeroOrMissing = true;
            }
            else
            {
                int v = (int)lvlProp.IntVal;
                rawLevels[i] = v;
                if (v < minPositiveLevel) minPositiveLevel = v;
            }
        }
        bool isOneBasedLevels = !anyExplicitZeroOrMissing && minPositiveLevel >= 1 && rawLevels.Length > 0 && rawLevels[0] >= 1;

        var result = new List<OneNoteImportedPage>();
        var usedBlobs = new HashSet<Guid>();
        var levelStack = new List<(int Raw, int Normalized)>(4);

        for (int pIdx = 0; pIdx < orderedPairs.Count; pIdx++)
        {
            var (pageObj, pageMetaObj) = orderedPairs[pIdx];
            var page = new OneNoteImportedPage();

            if (TryGetStringProp(pageObj, PropCachedTitleString, out var cachedTitle) && !string.IsNullOrWhiteSpace(cachedTitle))
            {
                page.Title = CleanOneNoteText(cachedTitle);
            }
            else if (pageMetaObj != null && TryGetStringProp(pageMetaObj, PropCachedTitleString, out var metaTitle) && !string.IsNullOrWhiteSpace(metaTitle))
            {
                page.Title = CleanOneNoteText(metaTitle);
            }

            int rawLvl = rawLevels[pIdx];
            int unnormalizedIndent = isOneBasedLevels
                ? Math.Max(0, rawLvl - 1)
                : Math.Max(0, rawLvl);

            // Use an ancestor outline stack so skipping a level in OneNote (e.g. [0, 2, 2, 2])
            // normalizes cleanly to [0, 1, 1, 1] rather than nesting siblings under the first child!
            int normalizedIndent;
            if (result.Count == 0 || unnormalizedIndent == 0)
            {
                levelStack.Clear();
                normalizedIndent = 0;
                levelStack.Add((unnormalizedIndent, 0));
            }
            else
            {
                while (levelStack.Count > 0 && levelStack[^1].Raw >= unnormalizedIndent)
                {
                    levelStack.RemoveAt(levelStack.Count - 1);
                }
                normalizedIndent = levelStack.Count == 0
                    ? 0
                    : Math.Min(2, levelStack[^1].Normalized + 1);
                levelStack.Add((unnormalizedIndent, normalizedIndent));
            }
            page.IndentLevel = normalizedIndent;

            if (pageObj.Properties.TryGetValue(PropCreationTimeStamp, out var tsProp) && tsProp.IntVal > 0)
            {
                try { page.CreatedAtUtc = new DateTime(1980, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(tsProp.IntVal); } catch { }
            }

            // 1. Extract Title from PageTitleNodes (0x24001D5F -> TitleNode) without emitting date/time as canvas text boxes
            var visited = new HashSet<ExGuid> { pageObj.Oid };
            if (pageObj.Properties.TryGetValue(PropPageTitleNodes, out var titleRefProp) && titleRefProp.ObjectIds != null)
            {
                foreach (var titleOid in titleRefProp.ObjectIds)
                {
                    if (store.Objects.TryGetValue(titleOid, out var titleNode))
                    {
                        ExtractTitleNode(store, titleNode, page, visited);
                    }
                }
            }

            // 2. Collect all live page content from ElementChildNodes (0x24001C20) and ContentChildNodes (0x24001C1F)
            var imageCandidates = new List<ExtractedImageCandidate>();
            var pdfCandidates = new List<ExtractedPdfCandidate>();
            double autoY = 104.0;

            foreach (var child in GetDirectChildObjects(store, pageObj, PropElementChildNodes, PropContentChildNodes))
            {
                CollectPageNode(store, child, page, visited, usedBlobs, imageCandidates, pdfCandidates, ref autoY);
            }

            // 3. Reconcile Embedded PDFs with PDF Printout Images so a PDF is NEVER duplicated!
            ReconcilePdfsAndImages(store, page, imageCandidates, pdfCandidates, usedBlobs);

            if (page.TextNotes.Count > 0 || page.Images.Count > 0 || page.Strokes.Count > 0 ||
                page.EmbeddedPdfs.Count > 0 || page.Title != "Untitled Page")
            {
                result.Add(page);
            }
        }

        return result;
    }

    private static void ExtractTitleNode(
        RevisionStoreContext store,
        StoredObject titleNode,
        OneNoteImportedPage page,
        HashSet<ExGuid> visited)
    {
        MarkSubtreeVisited(store, titleNode, visited);

        // TitleNode's first child outline holds the actual page title; second child holds Date/Time metadata
        var titleOutlines = GetDirectChildObjects(store, titleNode, PropElementChildNodes, PropContentChildNodes).ToList();
        var primaryOutline = titleOutlines.FirstOrDefault();
        if (primaryOutline != null && page.Title == "Untitled Page")
        {
            var texts = new List<string>();
            CollectPlainTextFromSubtree(store, primaryOutline, texts, new HashSet<ExGuid>());
            string titleText = string.Join(" ", texts).Trim();
            if (!string.IsNullOrWhiteSpace(titleText))
            {
                page.Title = titleText.Split('\n')[0].Trim();
            }
        }
    }

    private static void MarkSubtreeVisited(RevisionStoreContext store, StoredObject node, HashSet<ExGuid> visited)
    {
        if (!visited.Add(node.Oid)) return;
        foreach (var ch in GetDirectChildObjects(store, node, PropElementChildNodes, PropContentChildNodes))
        {
            MarkSubtreeVisited(store, ch, visited);
        }
    }

    private static void CollectPlainTextFromSubtree(
        RevisionStoreContext store,
        StoredObject node,
        List<string> results,
        HashSet<ExGuid> seen)
    {
        if (!seen.Add(node.Oid)) return;
        if ((node.Jcid & 0xFFFFu) == JcidIdxRichTextOeNode)
        {
            var t = ExtractNodeText(node);
            if (!string.IsNullOrWhiteSpace(t)) results.Add(t);
        }
        foreach (var ch in GetDirectChildObjects(store, node, PropElementChildNodes, PropContentChildNodes))
        {
            CollectPlainTextFromSubtree(store, ch, results, seen);
        }
    }

    private static void CollectPageNode(
        RevisionStoreContext store,
        StoredObject node,
        OneNoteImportedPage page,
        HashSet<ExGuid> visited,
        HashSet<Guid> usedBlobs,
        List<ExtractedImageCandidate> imageCandidates,
        List<ExtractedPdfCandidate> pdfCandidates,
        ref double autoY)
    {
        if (!visited.Add(node.Oid)) return;
        uint jcidLow = node.Jcid & 0xFFFFu;

        switch (jcidLow)
        {
            case JcidIdxTitleNode:
                ExtractTitleNode(store, node, page, visited);
                return;

            case JcidIdxOutlineNode:
                ExtractOutlineNode(store, node, page, visited, usedBlobs, imageCandidates, pdfCandidates, ref autoY);
                return;

            case JcidIdxRichTextOeNode:
            {
                var para = BuildRichParagraph(store, node);
                if (para != null)
                {
                    double x = TryGetFloatProp(node, PropOffsetFromParentHoriz, out float ox) ? Math.Max(0.0, ox * HalfInchToDip) : 40.0;
                    double y = TryGetFloatProp(node, PropOffsetFromParentVert, out float oy) ? Math.Max(0.0, oy * HalfInchToDip) : autoY;
                    AddTextNoteFromParagraphs(page, [para], x, y, maxWidth: 520.0);
                    autoY = Math.Max(autoY, y + 48.0);
                }
                return;
            }

            case JcidIdxImageNode:
                ExtractImageNode(store, node, imageCandidates, usedBlobs, fallbackX: 40.0, fallbackY: autoY, ref autoY, isInsideOutline: false);
                return;

            case JcidIdxEmbeddedFileNode:
                ExtractEmbeddedFileNode(store, node, pdfCandidates, usedBlobs, fallbackX: 40.0, fallbackY: autoY);
                return;

            case JcidIdxInkContainer:
                ExtractInkContainer(store, node, page, visited, parentOffsetX: 0.0, parentOffsetY: 0.0);
                return;

            case JcidIdxInkStrokeNode:
            {
                var stroke = TryDecodeInkStrokeNode(store, node, offsetX: 0.0, offsetY: 0.0, scaleX: 1.0, scaleY: 1.0);
                if (stroke != null) page.Strokes.Add(stroke);
                return;
            }
        }

        // Generic container fallback (OutlineElementNode, InkDataNode, etc.)
        foreach (var child in GetDirectChildObjects(store, node, PropElementChildNodes, PropContentChildNodes, PropInkDataRef, PropInkStrokesRef))
        {
            CollectPageNode(store, child, page, visited, usedBlobs, imageCandidates, pdfCandidates, ref autoY);
        }
    }

    private static void ExtractOutlineNode(
        RevisionStoreContext store,
        StoredObject outlineNode,
        OneNoteImportedPage page,
        HashSet<ExGuid> visited,
        HashSet<Guid> usedBlobs,
        List<ExtractedImageCandidate> imageCandidates,
        List<ExtractedPdfCandidate> pdfCandidates,
        ref double autoY)
    {
        bool hasOx = TryGetFloatProp(outlineNode, PropOffsetFromParentHoriz, out float ox);
        bool hasOy = TryGetFloatProp(outlineNode, PropOffsetFromParentVert, out float oy);
        double x = hasOx ? Math.Max(0.0, ox * HalfInchToDip) : 40.0;
        double y = hasOy ? Math.Max(0.0, oy * HalfInchToDip) : autoY;

        double maxWidth = 520.0;
        if (TryGetFloatProp(outlineNode, PropLayoutMaxWidth, out float lw) && lw > 0.5f)
        {
            maxWidth = Math.Clamp(lw * HalfInchToDip, 120.0, 960.0);
        }
        else if (TryGetFloatProp(outlineNode, PropLayoutMaxWidthLegacy, out float lw2) && lw2 > 0.5f)
        {
            maxWidth = Math.Clamp(lw2 * HalfInchToDip, 120.0, 960.0);
        }

        var paragraphs = new List<RichTextParagraph>();
        double cursorY = y;
        CollectOutlineSubtree(store, outlineNode, page, visited, usedBlobs, imageCandidates, pdfCandidates, paragraphs, x, ref cursorY);

        if (paragraphs.Count > 0)
        {
            AddTextNoteFromParagraphs(page, paragraphs, x, y, maxWidth);
            autoY = Math.Max(autoY, y + paragraphs.Count * 28.0 + 24.0);
        }
        else if (cursorY > y)
        {
            autoY = Math.Max(autoY, cursorY);
        }
    }

    private static void CollectOutlineSubtree(
        RevisionStoreContext store,
        StoredObject container,
        OneNoteImportedPage page,
        HashSet<ExGuid> visited,
        HashSet<Guid> usedBlobs,
        List<ExtractedImageCandidate> imageCandidates,
        List<ExtractedPdfCandidate> pdfCandidates,
        List<RichTextParagraph> paragraphs,
        double outlineX,
        ref double cursorY)
    {
        foreach (var child in GetDirectChildObjects(store, container, PropElementChildNodes, PropContentChildNodes))
        {
            if (!visited.Add(child.Oid)) continue;
            uint idx = child.Jcid & 0xFFFFu;

            if (idx == JcidIdxRichTextOeNode)
            {
                var para = BuildRichParagraph(store, child);
                if (para != null)
                {
                    paragraphs.Add(para);
                    cursorY += 22.0;
                }
            }
            else if (idx == JcidIdxImageNode)
            {
                ExtractImageNode(store, child, imageCandidates, usedBlobs, outlineX, cursorY, ref cursorY, isInsideOutline: true);
            }
            else if (idx == JcidIdxEmbeddedFileNode)
            {
                ExtractEmbeddedFileNode(store, child, pdfCandidates, usedBlobs, outlineX, cursorY);
            }
            else if (idx == JcidIdxInkContainer)
            {
                ExtractInkContainer(store, child, page, visited, parentOffsetX: outlineX, parentOffsetY: cursorY);
            }
            else
            {
                CollectOutlineSubtree(store, child, page, visited, usedBlobs, imageCandidates, pdfCandidates, paragraphs, outlineX, ref cursorY);
            }
        }
    }

    private static RichTextParagraph? BuildRichParagraph(RevisionStoreContext store, StoredObject rtNode)
    {
        // Keep raw text (without trimming leading/trailing spaces yet) so TextRunIndex character offsets align 100%!
        string? rawText = ExtractNodeTextRaw(rtNode);
        if (string.IsNullOrWhiteSpace(rawText)) return null;

        // 1. Resolve base paragraph style from ParagraphStyle (0x2000342C)
        var baseStyle = new TextRunStyle
        {
            FontFamily = "Calibri",
            FontSize = 15.0,
            ColorArgb = 0xFF1E293Bu,
            HighlightArgb = 0u
        };

        if (rtNode.Properties.TryGetValue(PropParagraphStyleRef, out var pStyleRef) &&
            pStyleRef.ObjectIds is { Count: > 0 } &&
            store.Objects.TryGetValue(pStyleRef.ObjectIds[0], out var pStyleObj))
        {
            ApplyStyleObject(pStyleObj, ref baseStyle);
        }

        // 2. Resolve per-run formatting from TextRunIndex (0x1C001E12) + TextRunFormatting (0x24001E13)
        List<ExGuid>? runStyleOids = rtNode.Properties.TryGetValue(PropCharacterStyleRefs, out var cStyleRef)
            ? cStyleRef.ObjectIds
            : null;

        var splitIndices = new List<int>();
        if (rtNode.Properties.TryGetValue(PropTextRunIndex, out var idxProp) &&
            idxProp.Bytes is { Length: >= 4 } idxBytes)
        {
            int count = idxBytes.Length / 4;
            for (int i = 0; i < count; i++)
            {
                int splitAt = (int)BinaryPrimitives.ReadUInt32LittleEndian(idxBytes.AsSpan(i * 4, 4));
                if (splitAt > 0 && splitAt < rawText.Length && (splitIndices.Count == 0 || splitAt > splitIndices[^1]))
                {
                    splitIndices.Add(splitAt);
                }
            }
        }

        var runs = new List<RichTextRun>();
        if (runStyleOids is { Count: > 0 })
        {
            int start = 0;
            int runCount = Math.Max(1, splitIndices.Count + 1);
            for (int r = 0; r < runCount; r++)
            {
                int end = r < splitIndices.Count ? splitIndices[r] : rawText.Length;
                if (end <= start) continue;

                string slice = rawText[start..end];
                start = end;

                var runStyle = baseStyle;
                if (r < runStyleOids.Count && store.Objects.TryGetValue(runStyleOids[r], out var rStyleObj))
                {
                    ApplyStyleObject(rStyleObj, ref runStyle);
                }

                runs.Add(CreateRunFromStyle(slice, runStyle));
            }
        }

        if (runs.Count == 0)
        {
            runs.Add(CreateRunFromStyle(rawText.Trim(), baseStyle));
        }

        return new RichTextParagraph
        {
            Alignment = TextAlignmentKind.Left,
            Runs = runs
        };
    }

    private struct TextRunStyle
    {
        public string FontFamily;
        public double FontSize;
        public uint ColorArgb;
        public uint HighlightArgb;
        public bool Bold;
        public bool Italic;
        public bool Underline;
        public bool Strikethrough;
        public bool Superscript;
        public bool Subscript;
    }

    private static void ApplyStyleObject(StoredObject styleObj, ref TextRunStyle style)
    {
        if (TryGetStringProp(styleObj, PropFontName, out var fn) && !string.IsNullOrWhiteSpace(fn))
        {
            style.FontFamily = CleanOneNoteText(fn);
        }
        if (styleObj.Properties.TryGetValue(PropFontSizeHalfPt, out var fsz) && fsz.IntVal >= 10 && fsz.IntVal <= 240)
        {
            style.FontSize = Math.Clamp((fsz.IntVal / 2.0) * (96.0 / 72.0), 10.0, 64.0);
        }
        if (styleObj.Properties.TryGetValue(PropFontColor, out var fcol) && fcol.IntVal != 0xFF000000u)
        {
            style.ColorArgb = ColorRefToArgb((uint)fcol.IntVal);
        }
        if (styleObj.Properties.TryGetValue(PropHighlightColor, out var hcol) && hcol.IntVal != 0xFF000000u && hcol.IntVal != 0)
        {
            style.HighlightArgb = ColorRefToArgb((uint)hcol.IntVal);
        }
        if (styleObj.Properties.TryGetValue(PropBold, out var bProp)) style.Bold = bProp.BoolVal;
        if (styleObj.Properties.TryGetValue(PropItalic, out var iProp)) style.Italic = iProp.BoolVal;
        if (styleObj.Properties.TryGetValue(PropUnderline, out var uProp)) style.Underline = uProp.BoolVal;
        if (styleObj.Properties.TryGetValue(PropStrikethrough, out var sProp)) style.Strikethrough = sProp.BoolVal;
        if (styleObj.Properties.TryGetValue(PropSuperscript, out var supProp)) style.Superscript = supProp.BoolVal;
        if (styleObj.Properties.TryGetValue(PropSubscript, out var subProp)) style.Subscript = subProp.BoolVal;
    }

    private static RichTextRun CreateRunFromStyle(string text, TextRunStyle s) => new()
    {
        Text = text,
        FontFamily = s.FontFamily,
        FontSize = s.FontSize,
        ColorArgb = s.ColorArgb,
        HighlightArgb = s.HighlightArgb,
        Bold = s.Bold,
        Italic = s.Italic,
        Underline = s.Underline,
        Strikethrough = s.Strikethrough,
        Script = s.Superscript ? TextScriptKind.Superscript : s.Subscript ? TextScriptKind.Subscript : TextScriptKind.Normal
    };

    private static string? ExtractNodeTextRaw(StoredObject node)
    {
        if (TryGetStringProp(node, PropRichEditTextUnicode, out var uni) && !string.IsNullOrWhiteSpace(uni))
        {
            return StripControlCharsKeepSpaces(uni);
        }
        if (node.Properties.TryGetValue(PropTextExtendedAscii, out var asc) && asc.Bytes is { Length: > 0 })
        {
            string s = Encoding.Latin1.GetString(asc.Bytes);
            string cleaned = StripControlCharsKeepSpaces(s);
            if (!string.IsNullOrWhiteSpace(cleaned)) return cleaned;
        }
        return null;
    }

    private static string StripControlCharsKeepSpaces(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (c == '\0' || c == '\uFDD0' || c == '\uFFFC' || c == '\uFEFF') continue;
            if (c == '\r') { sb.Append('\n'); continue; }
            if (c == '\n' || c == '\t' || !char.IsControl(c)) sb.Append(c);
        }
        return sb.ToString();
    }

    private static void AddTextNoteFromParagraphs(
        OneNoteImportedPage page,
        List<RichTextParagraph> paragraphs,
        double x,
        double y,
        double maxWidth)
    {
        var firstRun = paragraphs[0].Runs.FirstOrDefault();
        double fontSize = firstRun?.FontSize ?? 15.0;
        string plain = string.Join("\n", paragraphs.Select(p => string.Concat(p.Runs.Select(r => r.Text))));
        int longestLine = plain.Split('\n').Max(l => l.Length);
        double estWidth = Math.Clamp((longestLine * fontSize * 0.62) + 28.0, 96.0, maxWidth);
        int lineCount = Math.Max(1, plain.Split('\n').Sum(l => Math.Max(1, (int)Math.Ceiling(Math.Max(1, l.Length) * fontSize * 0.60 / Math.Max(80.0, estWidth - 16.0)))));
        double estHeight = Math.Max(30.0, (lineCount * fontSize * 1.45) + 14.0);

        page.TextNotes.Add(new TextNote
        {
            X = x,
            Y = y,
            Width = estWidth,
            Height = estHeight,
            FontFamily = firstRun?.FontFamily ?? "Calibri",
            FontSize = fontSize,
            ColorArgb = firstRun?.ColorArgb ?? 0xFF1E293Bu,
            Text = plain,
            Paragraphs = paragraphs
        });
    }

    private static void ExtractImageNode(
        RevisionStoreContext store,
        StoredObject node,
        List<ExtractedImageCandidate> imageCandidates,
        HashSet<Guid> usedBlobs,
        double fallbackX,
        double fallbackY,
        ref double autoY,
        bool isInsideOutline)
    {
        if (!TryResolveFileBlob(store, node, PropPictureContainer, out var blobGuid, out var imgBytes) || imgBytes == null)
        {
            return;
        }
        usedBlobs.Add(blobGuid);

        // Per [MS-ONE] 2.2.24, OffsetFromParentHoriz/Vert are set when directly under jcidPageNode
        // and omitted when contained by a jcidOutlineElementNode (where images flow vertically inside the outline).
        float ox = 0f;
        float oy = 0f;
        bool hasOx = !isInsideOutline && TryGetFloatProp(node, PropOffsetFromParentHoriz, out ox);
        bool hasOy = !isInsideOutline && TryGetFloatProp(node, PropOffsetFromParentVert, out oy);
        double x = hasOx ? Math.Max(0.0, ox * HalfInchToDip) : fallbackX;
        double y = hasOy ? Math.Max(0.0, oy * HalfInchToDip) : fallbackY;

        // Per [MS-ONE] 2.2.24 / 2.3.21 / 2.3.23 / 2.3.100 / 2.3.101:
        // LayoutMaxWidth / LayoutMaxHeight specify the displayed size on the OneNote canvas (including user resizes
        // and PDF printout physical page dimensions), whereas PictureWidth / PictureHeight are the intrinsic image
        // dimensions. Always prefer LayoutMaxWidth / LayoutMaxHeight over PictureWidth / PictureHeight, and preserve
        // aspect ratio if only one layout dimension was explicitly set.
        double layoutW = TryGetFloatProp(node, PropLayoutMaxWidth, out float lw) && lw > 0.05f ? lw * HalfInchToDip : 0.0;
        double layoutH = TryGetFloatProp(node, PropLayoutMaxHeight, out float lh) && lh > 0.05f ? lh * HalfInchToDip : 0.0;

        double picW = 0.0;
        if (TryGetFloatProp(node, PropPictureWidth, out float pw) && pw > 0.05f) picW = pw * HalfInchToDip;
        else if (TryGetFloatProp(node, PropPictureWidthLegacy, out float pw2) && pw2 > 0.05f) picW = pw2 * HalfInchToDip;

        double picH = 0.0;
        if (TryGetFloatProp(node, PropPictureHeight, out float ph) && ph > 0.05f) picH = ph * HalfInchToDip;
        else if (TryGetFloatProp(node, PropPictureHeightLegacy, out float ph2) && ph2 > 0.05f) picH = ph2 * HalfInchToDip;

        double w;
        double h;
        if (layoutW > 0 && layoutH > 0)
        {
            w = layoutW;
            h = layoutH;
        }
        else if (layoutW > 0)
        {
            w = layoutW;
            h = (picW > 0 && picH > 0) ? layoutW * (picH / picW) : 0.0;
        }
        else if (layoutH > 0)
        {
            h = layoutH;
            w = (picW > 0 && picH > 0) ? layoutH * (picW / picH) : 0.0;
        }
        else
        {
            w = picW;
            h = picH;
        }

        string ext = DetectImageExtension(imgBytes) ?? ".png";
        string fileName = TryGetStringProp(node, PropImageFilename, out var imgFn) && !string.IsNullOrWhiteSpace(imgFn)
            ? CleanOneNoteText(imgFn)
            : $"onenote_image_{imageCandidates.Count + 1}{ext}";

        Guid? printoutPdfGuid = null;
        if (TryResolveFileBlob(store, node, PropPrintoutSourceRef, out var srcPdfGuid, out var srcPdfBytes) &&
            srcPdfBytes != null && IsPdfBytes(srcPdfBytes))
        {
            printoutPdfGuid = srcPdfGuid;
        }

        imageCandidates.Add(new ExtractedImageCandidate
        {
            BlobGuid = blobGuid,
            Bytes = imgBytes,
            FileName = fileName,
            PrintoutSourcePdfGuid = printoutPdfGuid,
            X = x,
            Y = y,
            Width = w,
            Height = h
        });
        // Inside an outline, OneNote stacks consecutive printout/image elements tightly (~8 DIP gap)
        double verticalGap = isInsideOutline ? 8.0 : 14.0;
        autoY = Math.Max(autoY, y + (h > 20 ? h : 320.0) + verticalGap);
    }

    private static void ExtractEmbeddedFileNode(
        RevisionStoreContext store,
        StoredObject node,
        List<ExtractedPdfCandidate> pdfCandidates,
        HashSet<Guid> usedBlobs,
        double fallbackX,
        double fallbackY)
    {
        // Mark the tiny PDF attachment icon blob as used so it is never dumped as an orphan image
        if (TryResolveFileBlob(store, node, PropPictureContainer, out var iconGuid, out _))
        {
            usedBlobs.Add(iconGuid);
        }

        bool found = TryResolveFileBlob(store, node, PropEmbeddedFileContainer, out var blobGuid, out var fileBytes) ||
                     TryResolveFileBlob(store, node, PropEmbeddedFileContainerLegacy, out blobGuid, out fileBytes);
        if (!found || fileBytes == null) return;

        usedBlobs.Add(blobGuid);
        string fName = string.Empty;
        if (TryGetStringProp(node, PropEmbeddedFileName, out var fn1) && !string.IsNullOrWhiteSpace(fn1)) fName = CleanOneNoteText(fn1);
        else if (TryGetStringProp(node, PropEmbeddedFileNameAlt, out var fn2) && !string.IsNullOrWhiteSpace(fn2)) fName = CleanOneNoteText(fn2);
        else if (TryGetStringProp(node, PropRichEditTextUnicode, out var fn3) && !string.IsNullOrWhiteSpace(fn3)) fName = CleanOneNoteText(fn3);
        else if (TryGetStringProp(node, PropEmbeddedFileNameLegacy, out var fn4) && !string.IsNullOrWhiteSpace(fn4)) fName = CleanOneNoteText(fn4);
        if (string.IsNullOrWhiteSpace(fName)) fName = $"embedded_{pdfCandidates.Count + 1}.pdf";

        if (IsPdfBytes(fileBytes) || fName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            double x = TryGetFloatProp(node, PropOffsetFromParentHoriz, out float ox) ? Math.Max(0.0, ox * HalfInchToDip) : fallbackX;
            double y = TryGetFloatProp(node, PropOffsetFromParentVert, out float oy) ? Math.Max(0.0, oy * HalfInchToDip) : fallbackY;
            pdfCandidates.Add(new ExtractedPdfCandidate
            {
                BlobGuid = blobGuid,
                FileName = fName,
                Bytes = fileBytes,
                X = x,
                Y = y
            });
        }
    }

    /// <summary>
    /// Pairs any PDF printout images with their underlying embedded PDF so the PDF is imported
    /// ONCE as a crisp native BetterNotes PdfPlacement positioned at the exact printout coordinates
    /// (keeping all handwriting strokes pixel-aligned!). Non-printout images are kept normally.
    /// </summary>
    private static void ReconcilePdfsAndImages(
        RevisionStoreContext store,
        OneNoteImportedPage page,
        List<ExtractedImageCandidate> imageCandidates,
        List<ExtractedPdfCandidate> pdfCandidates,
        HashSet<Guid> usedBlobs)
    {
        // Also discover PDFs referenced solely by PrintoutSourceRef on ImageNodes (even if no EmbeddedFileNode existed)
        var pdfByGuid = new Dictionary<Guid, ExtractedPdfCandidate>();
        foreach (var pdf in pdfCandidates)
        {
            pdfByGuid.TryAdd(pdf.BlobGuid, pdf);
        }

        foreach (var img in imageCandidates)
        {
            if (img.PrintoutSourcePdfGuid is { } pGuid && !pdfByGuid.ContainsKey(pGuid) &&
                store.FileDataBlobs.TryGetValue(pGuid, out var pBytes) && IsPdfBytes(pBytes))
            {
                usedBlobs.Add(pGuid);
                string baseName = img.FileName;
                int underscore = baseName.LastIndexOf('_');
                if (underscore > 0 && baseName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                {
                    baseName = baseName[..underscore] + ".pdf";
                }
                else if (!baseName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                {
                    baseName = "document.pdf";
                }

                var syntheticPdf = new ExtractedPdfCandidate
                {
                    BlobGuid = pGuid,
                    FileName = baseName,
                    Bytes = pBytes,
                    X = img.X,
                    Y = img.Y
                };
                pdfByGuid[pGuid] = syntheticPdf;
                pdfCandidates.Add(syntheticPdf);
            }
        }

        var consumedImages = new HashSet<ExtractedImageCandidate>();
        foreach (var pdf in pdfByGuid.Values)
        {
            string stem = Path.GetFileNameWithoutExtension(pdf.FileName);
            var matchedPrintouts = imageCandidates
                .Where(im => !consumedImages.Contains(im) &&
                             (im.PrintoutSourcePdfGuid == pdf.BlobGuid ||
                              (!string.IsNullOrEmpty(stem) &&
                               im.FileName.StartsWith(stem + "_", StringComparison.OrdinalIgnoreCase) &&
                               im.FileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))))
                .OrderBy(im => im.Y)
                .ToList();

            var importedPdf = new OneNoteImportedPdf
            {
                FileName = pdf.FileName,
                Bytes = pdf.Bytes,
                X = matchedPrintouts.Count > 0 ? matchedPrintouts[0].X : pdf.X,
                Y = matchedPrintouts.Count > 0 ? matchedPrintouts[0].Y : pdf.Y
            };

            foreach (var pm in matchedPrintouts)
            {
                consumedImages.Add(pm);
                if (pm.Width > 20 && pm.Height > 20)
                {
                    importedPdf.PrintoutPageRects.Add((pm.X, pm.Y, pm.Width, pm.Height));
                }
            }

            page.EmbeddedPdfs.Add(importedPdf);
        }

        // Emit all remaining genuine (non-printout) images
        foreach (var img in imageCandidates)
        {
            if (consumedImages.Contains(img)) continue;
            string ext = DetectImageExtension(img.Bytes) ?? ".png";
            string safeName = img.FileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase)
                ? img.FileName
                : $"{Path.GetFileNameWithoutExtension(img.FileName)}{ext}";
            page.Images.Add(new OneNoteImportedImage
            {
                FileName = safeName,
                Bytes = img.Bytes,
                X = img.X,
                Y = img.Y,
                Width = img.Width,
                Height = img.Height
            });
        }
    }

    private static void ExtractInkContainer(
        RevisionStoreContext store,
        StoredObject inkContainer,
        OneNoteImportedPage page,
        HashSet<ExGuid> visited,
        double parentOffsetX,
        double parentOffsetY)
    {
        // InkContainer OffsetFromParent* is in half-inches (can be 0 or negative!) — do NOT clamp!
        double offsetX = parentOffsetX + (TryGetFloatProp(inkContainer, PropOffsetFromParentHoriz, out float ox) ? ox * HalfInchToDip : 0.0);
        double offsetY = parentOffsetY + (TryGetFloatProp(inkContainer, PropOffsetFromParentVert, out float oy) ? oy * HalfInchToDip : 0.0);

        // OneNote stores draw-and-hold / resized ink scale factors in InkScalingX (0x14001C46) and InkScalingY (0x14001C47)
        double scaleX = TryGetFloatProp(inkContainer, PropInkScalingX, out float sx) && sx > 0.001f && sx < 1000f ? sx : 1.0;
        double scaleY = TryGetFloatProp(inkContainer, PropInkScalingY, out float sy) && sy > 0.001f && sy < 1000f ? sy : 1.0;

        foreach (var inkData in GetDirectChildObjects(store, inkContainer, PropInkDataRef, PropElementChildNodes, PropContentChildNodes))
        {
            if (!visited.Add(inkData.Oid)) continue;
            double dataScaleX = TryGetFloatProp(inkData, PropInkScalingX, out float dsx) && dsx > 0.001f && dsx < 1000f ? scaleX * dsx : scaleX;
            double dataScaleY = TryGetFloatProp(inkData, PropInkScalingY, out float dsy) && dsy > 0.001f && dsy < 1000f ? scaleY * dsy : scaleY;

            uint idx = inkData.Jcid & 0xFFFFu;
            if (idx == JcidIdxInkStrokeNode)
            {
                var st = TryDecodeInkStrokeNode(store, inkData, offsetX, offsetY, dataScaleX, dataScaleY);
                if (st != null) page.Strokes.Add(st);
                continue;
            }

            foreach (var strokeObj in GetDirectChildObjects(store, inkData, PropInkStrokesRef, PropElementChildNodes, PropContentChildNodes))
            {
                if (!visited.Add(strokeObj.Oid)) continue;
                if ((strokeObj.Jcid & 0xFFFFu) == JcidIdxInkStrokeNode)
                {
                    var st = TryDecodeInkStrokeNode(store, strokeObj, offsetX, offsetY, dataScaleX, dataScaleY);
                    if (st != null) page.Strokes.Add(st);
                }
            }
        }
    }

    private static InkStroke? TryDecodeInkStrokeNode(
        RevisionStoreContext store,
        StoredObject strokeObj,
        double offsetX,
        double offsetY,
        double scaleX,
        double scaleY)
    {
        if (!strokeObj.Properties.TryGetValue(PropInkPath, out var pathProp) || pathProp.Bytes is not { Length: >= 4 })
        {
            return null;
        }

        // Default pen properties (overridden by InkToolProperties 0x0048)
        uint colorArgb = 0xFF000000u;
        double baseWidth = 1.4;
        bool isHighlighter = false;
        bool ignorePressure = false;
        int channelCount = 2;
        int xChannel = 0;
        int yChannel = 1;
        int pressureChannel = -1;
        float pressureMax = 32767f;

        if (strokeObj.Properties.TryGetValue(PropInkStrokePropsRef, out var toolRefProp) &&
            toolRefProp.ObjectIds is { Count: > 0 } &&
            store.Objects.TryGetValue(toolRefProp.ObjectIds[0], out var toolObj))
        {
            if (toolObj.Properties.TryGetValue(PropInkToolColor, out var colProp))
            {
                colorArgb = ColorRefToArgb((uint)colProp.IntVal);
            }

            float wHimetric = TryGetFloatProp(toolObj, PropInkToolWidth, out float wVal) && wVal > 0 ? wVal : 35f;
            float hHimetric = TryGetFloatProp(toolObj, PropInkToolHeight, out float hVal) && hVal > 0 ? hVal : wHimetric;
            if (toolObj.Properties.TryGetValue(PropInkIgnorePressure, out var ignP))
            {
                ignorePressure = ignP.BoolVal;
            }

            bool hasRasterOp = toolObj.Properties.TryGetValue(PropInkRasterOperation, out var ropProp) && ropProp != null;
            byte rasterOp = hasRasterOp ? (byte)(ropProp!.IntVal & 0xFFu) : (byte)13; // 13 = R2_COPYPEN, 9 = R2_MASKPEN
            bool hasTransparency = toolObj.Properties.TryGetValue(PropInkTransparency, out var transProp) && transProp != null;
            byte transparency = hasTransparency ? (byte)(transProp!.IntVal & 0xFFu) : (byte)0;
            bool hasPenTip = toolObj.Properties.TryGetValue(PropInkPenTip, out var tipProp) && tipProp != null;
            byte penTip = hasPenTip ? (byte)(tipProp!.IntVal & 0xFFu) : (byte)0; // 0 = Ball, 1 = Rectangle/Chisel

            // Detect OneNote highlighters reliably across OneNote 2010–365 and BetterNotes exports:
            // - RasterOperation == 9 (R2_MASKPEN)
            // - Transparency > 0
            // - Explicit legacy highlighter boolean (0x0800340E)
            // - Rectangle/chisel pen tip with wide nib, or strong aspect ratio chisel nib in either axis
            if ((hasRasterOp && rasterOp == 9) ||
                (hasTransparency && transparency > 0) ||
                (toolObj.Properties.TryGetValue(PropInkToolHighlighter, out var hlProp) && hlProp.BoolVal) ||
                (hasPenTip && penTip == 1 && Math.Max(wHimetric, hHimetric) >= 180f) ||
                (Math.Max(wHimetric, hHimetric) >= 220f && (hHimetric >= wHimetric * 1.5f || wHimetric >= hHimetric * 1.5f)))
            {
                isHighlighter = true;
            }

            if (isHighlighter)
            {
                baseWidth = Math.Clamp(Math.Max(wHimetric, hHimetric) * HimetricToDip, 6.0, 48.0);
                // Keep imported markers cleanly translucent (~35-40% opacity, default 0x60 = 37.6%)
                byte markerAlpha = hasTransparency && transparency > 0
                    ? (byte)Math.Clamp(255 - transparency, 0x59, 0x66)
                    : (byte)0x60;
                colorArgb = (colorArgb & 0x00FFFFFFu) | ((uint)markerAlpha << 24);
                ignorePressure = true;
            }
            else
            {
                // Exact HIMETRIC (0.01 mm) -> DIP conversion (25=0.94 DIP, 35=1.32 DIP, 50=1.89 DIP, 100=3.78 DIP)
                baseWidth = Math.Clamp(wHimetric * HimetricToDip, 0.8, 32.0);
            }

            if (toolObj.Properties.TryGetValue(PropInkMetricTable, out var mtProp) &&
                mtProp.Bytes is { Length: >= 64 } mtBytes)
            {
                int metrics = mtBytes.Length / 32;
                if (metrics >= 2 && metrics <= 12)
                {
                    channelCount = metrics;
                    for (int m = 0; m < metrics; m++)
                    {
                        var guid = new Guid(mtBytes.AsSpan(m * 32, 16));
                        if (guid == MetricGuidX) xChannel = m;
                        else if (guid == MetricGuidY) yChannel = m;
                        else if (guid == MetricGuidPressure)
                        {
                            pressureChannel = m;
                            int maxP = BinaryPrimitives.ReadInt32LittleEndian(mtBytes.AsSpan(m * 32 + 20, 4));
                            if (maxP > 0) pressureMax = maxP;
                        }
                    }
                }
            }
        }

        // Read all base-128 unsigned varints from InkPath
        var rawVarInts = ReadAllUnsignedVarInts(pathProp.Bytes);
        if (rawVarInts.Count < 1 + channelCount) return null;

        int totalValues = rawVarInts.Count - 1;
        // Verify channelCount divides totalValues cleanly (header varint >> 1 == totalValues)
        if (totalValues % channelCount != 0)
        {
            int hdrValues = (int)(rawVarInts[0] >> 1);
            if (hdrValues > 0 && hdrValues <= totalValues && hdrValues % channelCount == 0)
            {
                totalValues = hdrValues;
            }
            else
            {
                return null;
            }
        }

        int pointCount = totalValues / channelCount;
        if (pointCount <= 0) return null;

        int xStart = 1 + (xChannel * pointCount);
        int yStart = 1 + (yChannel * pointCount);
        int pStart = pressureChannel >= 0 ? 1 + (pressureChannel * pointCount) : -1;

        var pts = new List<InkPoint>(pointCount);
        long curX = 0;
        long curY = 0;
        long curP = 0;

        for (int i = 0; i < pointCount; i++)
        {
            curX += DecodeSignMagnitude(rawVarInts[xStart + i]);
            curY += DecodeSignMagnitude(rawVarInts[yStart + i]);

            float pressure = 0.5f;
            if (pStart >= 0)
            {
                curP += DecodeSignMagnitude(rawVarInts[pStart + i]);
                if (!ignorePressure)
                {
                    pressure = Math.Clamp(curP / pressureMax, 0.15f, 1.0f);
                }
            }

            double px = (curX * HimetricToDip * scaleX) + offsetX;
            double py = (curY * HimetricToDip * scaleY) + offsetY;
            if (double.IsFinite(px) && double.IsFinite(py) && px > -50_000 && px < 500_000 && py > -50_000 && py < 500_000)
            {
                pts.Add(new InkPoint(px, py, pressure));
            }
        }

        if (pts.Count == 1)
        {
            // Preserve single-point dots (periods, i-dots!) cleanly
            pts.Add(new InkPoint(pts[0].X + 0.5, pts[0].Y + 0.5, pts[0].Pressure));
        }

        if (pts.Count < 2) return null;

        // Classify geometric shapes (especially OneNote draw-and-hold rectangles, triangles, lines, and polygons)
        // so CanvasRenderer draws crisp straight LineTo edges with sharp corners instead of rounded Bezier curves!
        var detectedShape = ClassifyImportedGeometricShape(pts);
        if (detectedShape != CanvasShapeKind.None)
        {
            // Geometric shapes have uniform stroke thickness (pressure = 0.5 => exact 1.0x BaseWidth)
            for (int i = 0; i < pts.Count; i++)
            {
                pts[i] = new InkPoint(pts[i].X, pts[i].Y, 0.5f);
            }
        }

        var stroke = new InkStroke
        {
            Tool = isHighlighter ? InkToolKind.Highlighter : InkToolKind.Pen,
            ShapeKind = detectedShape,
            ColorArgb = colorArgb,
            BaseWidth = baseWidth,
            Points = pts
        };
        stroke.RecalculateBounds();
        return stroke;
    }

    /// <summary>
    /// Detects sharp-cornered geometric ink shapes imported from OneNote (draw-and-hold shapes or gallery shapes:
    /// straight lines, triangles, rectangles, and polygons) so they render with crisp straight edges instead of
    /// midpoint quadratic-Bezier rounding. Returns <see cref="CanvasShapeKind.None"/> for normal freehand writing.
    /// </summary>
    public static CanvasShapeKind ClassifyImportedGeometricShape(IReadOnlyList<InkPoint> pts)
    {
        if (pts.Count < 2) return CanvasShapeKind.None;

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        for (int i = 0; i < pts.Count; i++)
        {
            if (pts[i].X < minX) minX = pts[i].X;
            if (pts[i].Y < minY) minY = pts[i].Y;
            if (pts[i].X > maxX) maxX = pts[i].X;
            if (pts[i].Y > maxY) maxY = pts[i].Y;
        }
        double diag = double.Hypot(maxX - minX, maxY - minY);
        if (diag < 8.0) return CanvasShapeKind.None;

        // 1. Exact 2-point straight line (standard OneNote line/arrow shaft)
        if (pts.Count == 2)
        {
            return CanvasShapeKind.Line;
        }

        // Simplify with a tight tolerance so truly straight polygonal edges collapse cleanly to their corners,
        // while curved handwriting / letters retain many intermediate points.
        double eps = Math.Max(1.2, diag * 0.012);
        var simplified = SimplifyPolylineRdp(pts, eps);

        // Verify how faithfully the simplified polyline fits every original point
        double maxDev = ComputeMaxDeviationFromPolyline(pts, simplified);
        double maxAllowedDev = Math.Max(1.6, diag * 0.016);
        if (maxDev > maxAllowedDev)
        {
            return CanvasShapeKind.None;
        }

        // 2. Straight line (even if resampled into many collinear points)
        if (simplified.Count == 2 && diag >= 14.0)
        {
            return CanvasShapeKind.Line;
        }

        // 3. Closed polygon / rectangle / triangle (e.g., OneNote draw-and-hold 5-point rect or resampled rect)
        double closeDist = double.Hypot(pts[0].X - pts[^1].X, pts[0].Y - pts[^1].Y);
        bool isClosed = closeDist <= Math.Max(10.0, diag * 0.06);
        if (isClosed && simplified.Count >= 4 && simplified.Count <= 13)
        {
            // Drop duplicate closing vertex
            int cornerCount = simplified.Count;
            if (double.Hypot(simplified[0].X - simplified[^1].X, simplified[0].Y - simplified[^1].Y) <= Math.Max(10.0, diag * 0.06))
            {
                cornerCount--;
            }

            if (cornerCount >= 3 && cornerCount <= 8)
            {
                // Verify all edges are genuine straight sides (not tiny handwriting loops) and corners are sharp
                double minEdge = double.PositiveInfinity;
                double minTurnDeg = double.PositiveInfinity;
                for (int i = 0; i < cornerCount; i++)
                {
                    var prev = simplified[(i - 1 + cornerCount) % cornerCount];
                    var curr = simplified[i];
                    var next = simplified[(i + 1) % cornerCount];

                    double edgeLen = double.Hypot(next.X - curr.X, next.Y - curr.Y);
                    if (edgeLen < minEdge) minEdge = edgeLen;

                    double vx1 = curr.X - prev.X, vy1 = curr.Y - prev.Y;
                    double vx2 = next.X - curr.X, vy2 = next.Y - curr.Y;
                    double l1 = double.Hypot(vx1, vy1), l2 = double.Hypot(vx2, vy2);
                    if (l1 > 1e-3 && l2 > 1e-3)
                    {
                        double cos = Math.Clamp(((vx1 * vx2) + (vy1 * vy2)) / (l1 * l2), -1.0, 1.0);
                        double turnDeg = Math.Acos(cos) * (180.0 / Math.PI);
                        if (turnDeg < minTurnDeg) minTurnDeg = turnDeg;
                    }
                }

                // Require meaningful side lengths and crisp turns (for sparse vertex shapes from OneNote like 4-5 pts,
                // allow smaller sides down to 8 DIP; for dense resampled strokes require >= 12 DIP)
                double minEdgeThreshold = pts.Count <= cornerCount + 2 ? 8.0 : 12.0;
                if (minEdge >= minEdgeThreshold && minTurnDeg >= 28.0)
                {
                    if (cornerCount == 3) return CanvasShapeKind.Triangle;
                    if (cornerCount == 4)
                    {
                        // Check if all 4 corners are approximately 90° (rectangle)
                        bool allRightAngles = true;
                        for (int i = 0; i < 4; i++)
                        {
                            var prev = simplified[(i + 3) % 4];
                            var curr = simplified[i];
                            var next = simplified[(i + 1) % 4];
                            double vx1 = curr.X - prev.X, vy1 = curr.Y - prev.Y;
                            double vx2 = next.X - curr.X, vy2 = next.Y - curr.Y;
                            double l1 = double.Hypot(vx1, vy1), l2 = double.Hypot(vx2, vy2);
                            double cos = Math.Clamp(((vx1 * vx2) + (vy1 * vy2)) / Math.Max(1e-6, l1 * l2), -1.0, 1.0);
                            double turnDeg = Math.Acos(cos) * (180.0 / Math.PI);
                            if (Math.Abs(turnDeg - 90.0) > 18.0)
                            {
                                allRightAngles = false;
                                break;
                            }
                        }
                        return allRightAngles ? CanvasShapeKind.Rectangle : CanvasShapeKind.Polygon;
                    }
                    return CanvasShapeKind.Polygon;
                }
            }
        }

        // 4. Open sharp-cornered polyline (e.g., OneNote draw-and-hold 3-5 point arrow / bracket / L-shape)
        if (!isClosed && pts.Count <= 8 && simplified.Count >= 3 && simplified.Count <= 6)
        {
            double minEdge = double.PositiveInfinity;
            for (int i = 0; i < simplified.Count - 1; i++)
            {
                double len = double.Hypot(simplified[i + 1].X - simplified[i].X, simplified[i + 1].Y - simplified[i].Y);
                if (len < minEdge) minEdge = len;
            }
            if (minEdge >= 10.0)
            {
                return CanvasShapeKind.Line;
            }
        }

        return CanvasShapeKind.None;
    }

    private static List<InkPoint> SimplifyPolylineRdp(IReadOnlyList<InkPoint> pts, double epsilon)
    {
        if (pts.Count <= 2) return [.. pts];

        var keep = new bool[pts.Count];
        keep[0] = true;
        keep[^1] = true;

        var stack = new Stack<(int Start, int End)>();
        stack.Push((0, pts.Count - 1));

        while (stack.Count > 0)
        {
            var (start, end) = stack.Pop();
            if (end <= start + 1) continue;

            double maxDist = -1.0;
            int maxIdx = start;
            var a = pts[start];
            var b = pts[end];

            for (int i = start + 1; i < end; i++)
            {
                double d = PointToSegmentDistance(pts[i].X, pts[i].Y, a.X, a.Y, b.X, b.Y);
                if (d > maxDist)
                {
                    maxDist = d;
                    maxIdx = i;
                }
            }

            if (maxDist > epsilon)
            {
                keep[maxIdx] = true;
                stack.Push((start, maxIdx));
                stack.Push((maxIdx, end));
            }
        }

        var result = new List<InkPoint>();
        for (int i = 0; i < pts.Count; i++)
        {
            if (keep[i]) result.Add(pts[i]);
        }
        return result;
    }

    private static double ComputeMaxDeviationFromPolyline(IReadOnlyList<InkPoint> original, IReadOnlyList<InkPoint> simplified)
    {
        if (simplified.Count < 2) return double.PositiveInfinity;
        double worst = 0.0;
        for (int i = 0; i < original.Count; i++)
        {
            double best = double.PositiveInfinity;
            double ox = original[i].X, oy = original[i].Y;
            for (int s = 0; s < simplified.Count - 1; s++)
            {
                double d = PointToSegmentDistance(ox, oy, simplified[s].X, simplified[s].Y, simplified[s + 1].X, simplified[s + 1].Y);
                if (d < best) best = d;
            }
            if (best > worst) worst = best;
        }
        return worst;
    }

    private static double PointToSegmentDistance(double px, double py, double ax, double ay, double bx, double by)
    {
        double dx = bx - ax;
        double dy = by - ay;
        double lenSq = (dx * dx) + (dy * dy);
        if (lenSq < 1e-9) return double.Hypot(px - ax, py - ay);
        double t = Math.Clamp((((px - ax) * dx) + ((py - ay) * dy)) / lenSq, 0.0, 1.0);
        return double.Hypot(px - (ax + t * dx), py - (ay + t * dy));
    }

    private static List<ulong> ReadAllUnsignedVarInts(byte[] data)
    {
        var result = new List<ulong>(data.Length / 2);
        int pos = 0;
        while (pos < data.Length)
        {
            ulong value = 0;
            int shift = 0;
            while (pos < data.Length && shift < 63)
            {
                byte b = data[pos++];
                value |= (ulong)(b & 0x7Fu) << shift;
                if ((b & 0x80) == 0) break;
                shift += 7;
            }
            result.Add(value);
        }
        return result;
    }

    private static long DecodeSignMagnitude(ulong raw)
    {
        long mag = (long)(raw >> 1);
        return (raw & 1UL) != 0 ? -mag : mag;
    }

    private static uint ColorRefToArgb(uint colorRef)
    {
        byte r = (byte)(colorRef & 0xFFu);
        byte g = (byte)((colorRef >> 8) & 0xFFu);
        byte b = (byte)((colorRef >> 16) & 0xFFu);
        return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
    }

    private static IEnumerable<StoredObject> GetDirectChildObjects(
        RevisionStoreContext store,
        StoredObject node,
        params uint[] propertyIds)
    {
        foreach (uint propId in propertyIds)
        {
            if (node.Properties.TryGetValue(propId, out var prop) && prop.ObjectIds != null)
            {
                foreach (var oid in prop.ObjectIds)
                {
                    if (store.Objects.TryGetValue(oid, out var child))
                    {
                        yield return child;
                    }
                }
            }
        }
    }

    private static bool TryResolveFileBlob(
        RevisionStoreContext store,
        StoredObject node,
        uint containerPropId,
        out Guid blobGuid,
        out byte[]? bytes)
    {
        blobGuid = Guid.Empty;
        bytes = null;
        if (!node.Properties.TryGetValue(containerPropId, out var prop) || prop.ObjectIds is not { Count: > 0 })
        {
            return false;
        }

        var refOid = prop.ObjectIds[0];

        // 1. Standard OneNote 2010–365 path: 0x072/0x073 ObjectDeclarationFileData3RefCount maps ExGuid -> BlobGuid
        if (store.FileDataRefs.TryGetValue(refOid, out var fileRef) &&
            store.FileDataBlobs.TryGetValue(fileRef.BlobGuid, out bytes))
        {
            blobGuid = fileRef.BlobGuid;
            return true;
        }

        // 2. Direct GUID match (used by simplified/synthetic stores)
        if (store.FileDataBlobs.TryGetValue(refOid.Guid, out bytes))
        {
            blobGuid = refOid.Guid;
            return true;
        }

        // 3. Nested container object storing a 16-byte GUID property
        if (store.Objects.TryGetValue(refOid, out var containerObj))
        {
            foreach (var kv in containerObj.Properties)
            {
                if (kv.Value.Bytes is { Length: >= 16 })
                {
                    var g = new Guid(kv.Value.Bytes.AsSpan(0, 16));
                    if (store.FileDataBlobs.TryGetValue(g, out bytes))
                    {
                        blobGuid = g;
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static string? ExtractNodeText(StoredObject node)
    {
        if (TryGetStringProp(node, PropRichEditTextUnicode, out var uni) && !string.IsNullOrWhiteSpace(uni))
        {
            return CleanOneNoteText(uni);
        }
        if (node.Properties.TryGetValue(PropTextExtendedAscii, out var asc) && asc.Bytes is { Length: > 0 })
        {
            string s = Encoding.Latin1.GetString(asc.Bytes);
            string cleaned = CleanOneNoteText(s);
            if (!string.IsNullOrWhiteSpace(cleaned)) return cleaned;
        }
        return null;
    }

    private static bool TryGetStringProp(StoredObject node, uint propId, out string value)
    {
        value = string.Empty;
        if (!node.Properties.TryGetValue(propId, out var prop) || prop.Bytes is not { Length: >= 2 })
        {
            return false;
        }
        value = Encoding.Unicode.GetString(prop.Bytes);
        return true;
    }

    private static bool TryGetFloatProp(StoredObject node, uint propId, out float value)
    {
        value = 0;
        if (!node.Properties.TryGetValue(propId, out var prop) || prop.Type != 0x05)
        {
            return false;
        }
        value = BitConverter.UInt32BitsToSingle((uint)prop.IntVal);
        return float.IsFinite(value);
    }

    private static string CleanOneNoteText(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (c == '\0' || c == '\uFDD0' || c == '\uFFFC') continue;
            if (c == '\r') { sb.Append('\n'); continue; }
            if (c == '\n' || c == '\t' || !char.IsControl(c)) sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    private static OneNoteImportedPage BuildFallbackRecoveredPage(byte[] data, string title)
    {
        var page = new OneNoteImportedPage { Title = title };

        // Recover any embedded PNG/JPEG streams stored inside FileDataStoreObject blocks
        byte[] fdsGuidBytes = FileDataStoreObjectHeaderGuid.ToByteArray();
        double nextY = 104.0;
        for (int i = 1024; i <= data.Length - 44; i += 4)
        {
            if (data[i] == fdsGuidBytes[0] &&
                data[i + 1] == fdsGuidBytes[1] &&
                data.AsSpan(i, 16).SequenceEqual(fdsGuidBytes))
            {
                ulong len = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(i + 16, 8));
                int payloadOff = i + 36;
                if (len > 32 && payloadOff + (long)len <= data.Length)
                {
                    var blob = new byte[len];
                    Buffer.BlockCopy(data, payloadOff, blob, 0, (int)len);
                    if (IsPdfBytes(blob))
                    {
                        page.EmbeddedPdfs.Add(new OneNoteImportedPdf
                        {
                            FileName = $"{title}_{page.EmbeddedPdfs.Count + 1}.pdf",
                            Bytes = blob,
                            X = 40,
                            Y = nextY
                        });
                        nextY += 640.0;
                    }
                    else if (DetectImageExtension(blob) is { } ext)
                    {
                        page.Images.Add(new OneNoteImportedImage
                        {
                            FileName = $"onenote_image_{page.Images.Count + 1}{ext}",
                            Bytes = blob,
                            X = 40,
                            Y = nextY
                        });
                        nextY += 340.0;
                    }
                    i = payloadOff + (int)len - 4;
                }
            }
        }

        return page;
    }

    private static bool IsPdfBytes(byte[] bytes) =>
        bytes.Length >= 5 && bytes[0] == '%' && bytes[1] == 'P' && bytes[2] == 'D' && bytes[3] == 'F' && bytes[4] == '-';

    public static string? DetectImageExtension(byte[] bytes)
    {
        if (bytes.Length < 8) return null;
        if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return ".png";
        if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return ".jpg";
        if (bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x38) return ".gif";
        if (bytes[0] == 0x42 && bytes[1] == 0x4D) return ".bmp";
        if (bytes.Length >= 12 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F' &&
            bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P') return ".webp";
        return null;
    }
}
