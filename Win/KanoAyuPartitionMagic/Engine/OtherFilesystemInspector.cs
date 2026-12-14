using KanoAyuPartitionMagic.Models;

namespace KanoAyuPartitionMagic.Engine;

public sealed class OtherFsInspectionInfo
{
    public FilesystemKind Kind { get; init; }
    public string Label { get; init; } = string.Empty;
    public ulong TotalBytes { get; init; }
    public string DetailNote { get; init; } = string.Empty;
}

public static class OtherFilesystemInspector
{
    public static OtherFsInspectionInfo? Inspect(IRandomAccessDiskIO io)
    {
        if (io.TotalSizeBytes < 2048)
        {
            return null;
        }

        byte[] head = io.ReadBytes(0, 2048);

        OtherFsInspectionInfo? refs = InspectRefs(head, io.TotalSizeBytes);
        if (refs != null)
        {
            return refs;
        }

        OtherFsInspectionInfo? apfs = InspectApfs(head, io.TotalSizeBytes);
        if (apfs != null)
        {
            return apfs;
        }

        return InspectHfsPlus(head, io.TotalSizeBytes);
    }

    private static OtherFsInspectionInfo? InspectRefs(byte[] head, ulong maxBytes)
    {
        if (head.ReadAscii(3, 4) != "ReFS" && head.ReadAscii(0, 4) != "FSRS")
        {
            return null;
        }

        ulong sectors = head.ReadU64LE(0x18) ?? 0;
        uint bps = head.ReadU32LE(0x20) ?? 512;
        byte major = head.ReadU8(0x28) ?? 3;
        byte minor = head.ReadU8(0x29) ?? 0;
        ulong totalBytes = (sectors > 0 && bps is 512 or 4096) ? (sectors * bps) : maxBytes;

        return new OtherFsInspectionInfo
        {
            Kind = FilesystemKind.Refs,
            Label = "ReFS Volume",
            TotalBytes = Math.Min(totalBytes, maxBytes),
            DetailNote = $"Windows ReFS v{major}.{minor} (読み取り検査)"
        };
    }

    private static OtherFsInspectionInfo? InspectApfs(byte[] head, ulong maxBytes)
    {
        if (head.ReadAscii(0x20, 4) != "NXSB")
        {
            return null;
        }

        ulong blockSize = head.ReadU32LE(0x24) ?? 0;
        ulong blockCount = head.ReadU64LE(0x28) ?? 0;
        if (blockSize < 4096 || blockSize > 65536 || blockCount == 0)
        {
            return null;
        }

        ulong sizeBytes = blockSize * blockCount;
        return new OtherFsInspectionInfo
        {
            Kind = FilesystemKind.Apfs,
            Label = "APFS Container",
            TotalBytes = Math.Min(sizeBytes, maxBytes),
            DetailNote = "Apple APFS コンテナ (NXSB)"
        };
    }

    private static OtherFsInspectionInfo? InspectHfsPlus(byte[] head, ulong maxBytes)
    {
        string sig = head.ReadAscii(1024, 2);
        if (sig != "H+" && sig != "HX")
        {
            return null;
        }

        ushort version = head.ReadU16BE(1026) ?? 0;
        if (version != 4 && version != 5)
        {
            return null;
        }

        ulong blockSize = head.ReadU32BE(1024 + 40) ?? 0;
        ulong totalBlocks = head.ReadU32BE(1024 + 44) ?? 0;
        if (blockSize < 512 || totalBlocks == 0)
        {
            return null;
        }

        ulong sizeBytes = blockSize * totalBlocks;
        return new OtherFsInspectionInfo
        {
            Kind = FilesystemKind.HfsPlus,
            Label = "Mac OS Extended",
            TotalBytes = Math.Min(sizeBytes, maxBytes),
            DetailNote = sig == "HX" ? "HFSX ボリューム" : "HFS+ ボリューム"
        };
    }
}
