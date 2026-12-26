using System.Buffers.Binary;
using System.IO.Hashing;
using System.Text.Json;

namespace BetterNotes.Core.Sync;

/// <summary>
/// Append-only CRC32-framed binary delta log for multi-user slave sessions:
/// <c>.Notebook.sync/&lt;deviceID&gt;_&lt;sessionID&gt;.log</c>.
///
/// Frame layout:
/// <c>[4-byte uint32 LE payloadLength][UTF-8 JSON payload (delta_id + operations)][4-byte uint32 LE CRC32]</c>
///
/// If a reader encounters an incomplete frame or bad CRC mid-sync (e.g. OneDrive still streaming),
/// it stops cleanly at the last valid byte offset and resumes on the next FileSystemWatcher event.
/// </summary>
public static class SyncDeltaLog
{
    private const int MaxFramePayloadBytes = 64 * 1024 * 1024; // 64 MB safety cap per frame

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>
    /// Appends one or more <see cref="SyncOperationPacket"/> records as CRC32-framed entries to
    /// <paramref name="logFilePath"/> using exponential backoff retry for transient OneDrive locks.
    /// </summary>
    public static void AppendFrames(string logFilePath, IReadOnlyList<SyncOperationPacket> packets)
    {
        if (packets.Count == 0) return;

        string? dir = Path.GetDirectoryName(logFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        // Pre-serialize all frames in memory before touching the file so the file handle is held for <1 ms
        using var batchBuf = new MemoryStream(packets.Count * 512);
        Span<byte> header = stackalloc byte[4];
        Span<byte> crcBuf = stackalloc byte[4];

        for (int i = 0; i < packets.Count; i++)
        {
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(packets[i], JsonOptions);
            uint crc = Crc32.HashToUInt32(payload);

            BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(crcBuf, crc);

            batchBuf.Write(header);
            batchBuf.Write(payload);
            batchBuf.Write(crcBuf);
        }

        byte[] frameBytes = batchBuf.ToArray();
        ExecuteWithBackoff(() =>
        {
            using var fs = new FileStream(logFilePath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
            fs.Seek(0, SeekOrigin.End);
            fs.Write(frameBytes, 0, frameBytes.Length);
            fs.Flush(flushToDisk: true);
        });
    }

    /// <summary>
    /// Reads all complete, CRC32-verified frames starting at <paramref name="byteOffset"/>.
    /// Advances <paramref name="byteOffset"/> strictly past the last valid complete frame; stops cleanly
    /// if a trailing partial or corrupted frame is encountered mid-sync.
    /// </summary>
    public static List<SyncOperationPacket> ReadValidFrames(string logFilePath, ref long byteOffset)
    {
        var packets = new List<SyncOperationPacket>();
        if (!File.Exists(logFilePath)) return packets;

        long workingOffset = Math.Max(0L, byteOffset);
        ExecuteWithBackoff(() =>
        {
            using var fs = new FileStream(logFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long fileLen = fs.Length;
            if (workingOffset >= fileLen) return;

            fs.Seek(workingOffset, SeekOrigin.Begin);
            byte[] lenBuf = new byte[4];
            byte[] crcBuf = new byte[4];

            while (workingOffset + 8 <= fileLen)
            {
                if (!ReadExact(fs, lenBuf, 4)) break;
                uint payloadLen = BinaryPrimitives.ReadUInt32LittleEndian(lenBuf);

                if (payloadLen == 0 || payloadLen > MaxFramePayloadBytes)
                {
                    // Corrupted or mid-write length prefix — stop at last valid offset
                    break;
                }

                if (workingOffset + 4L + payloadLen + 4L > fileLen)
                {
                    // Trailing frame is still streaming from OneDrive — stop cleanly and retry on next event
                    break;
                }

                byte[] payload = new byte[payloadLen];
                if (!ReadExact(fs, payload, (int)payloadLen)) break;
                if (!ReadExact(fs, crcBuf, 4)) break;

                uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(crcBuf);
                uint actualCrc = Crc32.HashToUInt32(payload);
                if (actualCrc != expectedCrc)
                {
                    // Bad CRC (incomplete/corrupted frame) — stop cleanly at last valid frame
                    break;
                }

                try
                {
                    var packet = JsonSerializer.Deserialize<SyncOperationPacket>(payload, JsonOptions);
                    if (packet != null)
                    {
                        packets.Add(packet);
                    }
                    workingOffset += 4L + payloadLen + 4L;
                }
                catch
                {
                    break;
                }
            }
        });

        byteOffset = workingOffset;
        return packets;
    }

    private static bool ReadExact(Stream s, byte[] buffer, int count)
    {
        int readTotal = 0;
        while (readTotal < count)
        {
            int n = s.Read(buffer, readTotal, count - readTotal);
            if (n <= 0) return false;
            readTotal += n;
        }
        return true;
    }

    internal static void ExecuteWithBackoff(Action action)
    {
        int delayMs = 100;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(delayMs);
                delayMs *= 2;
            }
            catch (UnauthorizedAccessException) when (attempt < 4)
            {
                Thread.Sleep(delayMs);
                delayMs *= 2;
            }
        }
        action();
    }
}
