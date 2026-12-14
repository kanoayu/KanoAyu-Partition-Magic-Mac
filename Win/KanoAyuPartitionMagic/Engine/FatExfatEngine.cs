using System.IO;
using System.Security.Cryptography;
using System.Text;
using KanoAyuPartitionMagic.Models;

namespace KanoAyuPartitionMagic.Engine;

public sealed class FatInspectionInfo
{
    public FilesystemKind Kind { get; init; }
    public ulong TotalBytes { get; init; }
    public string Label { get; init; } = string.Empty;
    public bool IsEfiPartition { get; init; }
}

public sealed class FatEngineException : Exception
{
    public FatEngineException(string message) : base(message) { }
}

public static class FatExfatEngine
{
    public static FatInspectionInfo? Inspect(IRandomAccessDiskIO io)
    {
        if (io.TotalSizeBytes < 4096)
        {
            return null;
        }

        byte[] boot = io.ReadBytes(0, 512);
        if (boot.ReadU8(0x1FE) != 0x55 || boot.ReadU8(0x1FF) != 0xAA)
        {
            return null;
        }

        if (boot.ReadAscii(3, 8) == "EXFAT   ")
        {
            return InspectExfat(io, boot);
        }

        if (boot.ReadAscii(0x52, 8) == "FAT32   ")
        {
            return InspectFat32(io, boot);
        }

        if (boot.ReadAscii(0x36, 5) == "FAT16")
        {
            return InspectFat16(boot);
        }

        return null;
    }

    public static List<PreviewFileEntry> ListRoot(IRandomAccessDiskIO io)
    {
        byte[] boot = io.ReadBytes(0, 512);
        if (boot.ReadU8(0x1FE) != 0x55 || boot.ReadU8(0x1FF) != 0xAA)
        {
            return [];
        }

        if (boot.ReadAscii(3, 8) == "EXFAT   ")
        {
            return ListExfatRoot(io, boot);
        }

        if (boot.ReadAscii(0x52, 8) == "FAT32   ")
        {
            return ListFat32Directory(io, boot, boot.ReadU32LE(0x2C) ?? 2);
        }

        return [];
    }

    public static List<PreviewFileEntry> ListFat32Folder(IRandomAccessDiskIO io, uint startCluster)
    {
        byte[] boot = io.ReadBytes(0, 512);
        if (boot.ReadAscii(0x52, 8) != "FAT32   ")
        {
            return [];
        }

        return ListFat32Directory(io, boot, startCluster < 2 ? (boot.ReadU32LE(0x2C) ?? 2) : startCluster);
    }

    public static byte[] ReadFile(IRandomAccessDiskIO io, PreviewFileEntry entry, int maxBytes = 16 * 1024 * 1024)
    {
        byte[] boot = io.ReadBytes(0, 512);
        if (boot.ReadAscii(0x52, 8) == "FAT32   ")
        {
            return ReadFat32File(io, boot, (uint)entry.InodeOrRecord, entry.SizeBytes, maxBytes);
        }

        if (boot.ReadAscii(3, 8) == "EXFAT   ")
        {
            return ReadExfatFile(io, boot, (uint)entry.InodeOrRecord, entry.SizeBytes, maxBytes);
        }

        return [];
    }

    public static void ExportFile(IRandomAccessDiskIO io, PreviewFileEntry entry, string destPath)
    {
        byte[] data = ReadFile(io, entry, 128 * 1024 * 1024);
        File.WriteAllBytes(destPath, data);
    }

    public static void FormatFat32(IRandomAccessDiskIO io, string label)
    {
        if (io.TotalSizeBytes < 16ul * 1024 * 1024)
        {
            throw new FatEngineException("FAT32 フォーマットには最低 16 MiB 以上のパーティション容量が必要です。");
        }

        const ushort bps = 512;
        ulong totalSectors = io.TotalSizeBytes / bps;
        if (totalSectors > uint.MaxValue)
        {
            throw new FatEngineException("FAT32 の最大容量 (2 TiB) を超えています。NTFS または ExFAT を選択してください。");
        }

        byte spc = SelectFat32Spc(io.TotalSizeBytes);
        const ushort reservedSectors = 32;
        const byte numFats = 2;

        ulong dataEstimate = totalSectors - reservedSectors;
        ulong clusterEst = dataEstimate / spc;
        uint fatSize = (uint)(((clusterEst + 2) * 4 + bps - 1) / bps);
        uint totalClusters = (uint)((totalSectors - reservedSectors - (ulong)numFats * fatSize) / spc);
        uint volSerial = BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4), 0);

        byte[] cleanLabel = FormatFat11Label(label);
        byte[] boot = BuildFat32Boot(bps, spc, reservedSectors, numFats, (uint)totalSectors, fatSize, volSerial, cleanLabel);
        byte[] fsInfo = BuildFat32FsInfo(totalClusters - 1);

        io.WriteBytes(0, new byte[reservedSectors * bps]);
        io.WriteBytes(0, boot);
        io.WriteBytes(bps, fsInfo);
        io.WriteBytes(6ul * bps, boot);
        io.WriteBytes(7ul * bps, fsInfo);

        byte[] fatHeader = new byte[4096];
        fatHeader.WriteU32LE(0x0FFF_FFF8u, 0);
        fatHeader.WriteU32LE(0x0FFF_FFFFu, 4);
        fatHeader.WriteU32LE(0x0FFF_FFFFu, 8);

        ulong fat1Off = (ulong)reservedSectors * bps;
        ulong fat2Off = fat1Off + (ulong)fatSize * bps;

        ZeroSectorsChunked(io, fat1Off, (ulong)fatSize * bps * numFats);
        io.WriteBytes(fat1Off, fatHeader);
        io.WriteBytes(fat2Off, fatHeader);

        ulong rootOff = ((ulong)reservedSectors + (ulong)numFats * fatSize) * bps;
        byte[] rootCluster = new byte[bps * spc];
        if (!string.IsNullOrWhiteSpace(label))
        {
            rootCluster.WriteBytes(cleanLabel, 0);
            rootCluster.WriteU8(0x08, 11);
        }

        io.WriteBytes(rootOff, rootCluster);
        io.Flush();
    }

    public static void FormatExfat(IRandomAccessDiskIO io, string label)
    {
        if (io.TotalSizeBytes < 16ul * 1024 * 1024)
        {
            throw new FatEngineException("ExFAT フォーマットには最低 16 MiB 以上のパーティション容量が必要です。");
        }

        const byte bpsShift = 9;
        const uint bps = 512;
        byte spcShift = SelectExfatSpcShift(io.TotalSizeBytes);
        uint spc = 1u << spcShift;
        uint clusterSize = bps * spc;
        ulong volumeSectors = io.TotalSizeBytes / bps;

        const uint fatOffsetSec = 24;
        ulong approxClusters = (volumeSectors - 256) / spc;
        uint fatLengthSec = (uint)Math.Max(8ul, ((approxClusters + 2) * 4 + bps - 1) / bps);
        uint clusterHeapSec = (uint)ByteFormatter.AlignUp(fatOffsetSec + fatLengthSec, spc);
        uint clusterCount = (uint)((volumeSectors - clusterHeapSec) / spc);

        uint bitmapBytes = (clusterCount + 7) / 8;
        uint bitmapClusters = (bitmapBytes + clusterSize - 1) / clusterSize;

        byte[] upCaseData = BuildExfatUpCaseTable();
        uint upCaseChecksum = ComputeExfatChecksum(upCaseData);
        uint upCaseClusters = ((uint)upCaseData.Length + clusterSize - 1) / clusterSize;

        uint bitmapFirstCluster = 2;
        uint upCaseFirstCluster = bitmapFirstCluster + bitmapClusters;
        uint rootFirstCluster = upCaseFirstCluster + upCaseClusters;

        uint volSerial = BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4), 0);
        byte[] vbrRegion = BuildExfatVbrRegion(
            volumeSectors, fatOffsetSec, fatLengthSec, clusterHeapSec,
            clusterCount, rootFirstCluster, volSerial, bpsShift, spcShift);

        io.WriteBytes(0, vbrRegion);
        io.WriteBytes(12ul * bps, vbrRegion);

        WriteExfatFat(io, (ulong)fatOffsetSec * bps, (ulong)fatLengthSec * bps, bitmapFirstCluster, bitmapClusters, upCaseFirstCluster, upCaseClusters, rootFirstCluster);
        WriteExfatBitmap(io, clusterHeapSec * (ulong)bps, bitmapFirstCluster, bitmapClusters, clusterSize, rootFirstCluster - 2 + 1);
        io.WriteBytes((ulong)clusterHeapSec * bps + (ulong)(upCaseFirstCluster - 2) * clusterSize, upCaseData);

        byte[] rootDir = BuildExfatRootDir(label, bitmapFirstCluster, bitmapBytes, upCaseFirstCluster, (ulong)upCaseData.Length, upCaseChecksum, clusterSize);
        io.WriteBytes((ulong)clusterHeapSec * bps + (ulong)(rootFirstCluster - 2) * clusterSize, rootDir);
        io.Flush();
    }

    public static void UpdateLabel(IRandomAccessDiskIO io, string label)
    {
        byte[] boot = io.ReadBytes(0, 512);
        if (boot.ReadAscii(0x52, 8) == "FAT32   ")
        {
            UpdateFat32Label(io, boot, label);
            return;
        }

        if (boot.ReadAscii(3, 8) == "EXFAT   ")
        {
            UpdateExfatLabel(io, boot, label);
        }
    }

    private static void UpdateFat32Label(IRandomAccessDiskIO io, byte[] boot, string label)
    {
        byte[] clean = FormatFat11Label(label);
        boot.WriteBytes(clean, 0x47);
        io.WriteBytes(0, boot);
        io.WriteBytes(6ul * 512, boot);

        ushort bps = boot.ReadU16LE(0x0B) ?? 512;
        byte spc = boot.ReadU8(0x0D) ?? 8;
        ushort reserved = boot.ReadU16LE(0x0E) ?? 32;
        byte numFats = boot.ReadU8(0x10) ?? 2;
        uint fatSize = boot.ReadU32LE(0x24) ?? 0;
        uint rootCluster = boot.ReadU32LE(0x2C) ?? 2;

        ulong clusterSize = (ulong)bps * spc;
        ulong rootOff = ((ulong)reserved + (ulong)numFats * fatSize) * bps + (ulong)(rootCluster - 2) * clusterSize;
        if (rootOff + clusterSize > io.TotalSizeBytes)
        {
            io.Flush();
            return;
        }

        byte[] root = io.ReadBytes(rootOff, (int)Math.Min(clusterSize, 65536));
        int targetPos = -1;

        for (int pos = 0; pos + 32 <= root.Length; pos += 32)
        {
            byte first = root[pos];
            byte attr = root[pos + 11];
            if (first == 0x00)
            {
                if (targetPos < 0)
                {
                    targetPos = pos;
                }

                break;
            }

            if (first != 0xE5 && (attr & 0x0F) != 0x0F && (attr & 0x08) != 0)
            {
                targetPos = pos;
                break;
            }
        }

        if (targetPos >= 0)
        {
            root.WriteBytes(clean, targetPos);
            root.WriteU8(0x08, targetPos + 11);
            io.WriteBytes(rootOff, root);
        }

        io.Flush();
    }

    private static void UpdateExfatLabel(IRandomAccessDiskIO io, byte[] boot, string label)
    {
        byte bpsShift = boot.ReadU8(0x6C) ?? 9;
        byte spcShift = boot.ReadU8(0x6D) ?? 3;
        uint heapOff = boot.ReadU32LE(0x58) ?? 0;
        uint rootCluster = boot.ReadU32LE(0x60) ?? 0;
        if (rootCluster < 2)
        {
            return;
        }

        ulong bps = 1ul << bpsShift;
        ulong clusterSize = bps << spcShift;
        ulong rootOff = heapOff * bps + (ulong)(rootCluster - 2) * clusterSize;
        if (rootOff + clusterSize > io.TotalSizeBytes)
        {
            return;
        }

        byte[] root = io.ReadBytes(rootOff, (int)Math.Min(clusterSize, 65536));
        string trimmed = label.Length > 11 ? label[..11] : label;

        for (int pos = 0; pos + 32 <= root.Length; pos += 32)
        {
            byte type = root[pos];
            if (type == 0x83 || type == 0x03 || type == 0x00)
            {
                Array.Clear(root, pos, 32);
                root.WriteU8(string.IsNullOrEmpty(trimmed) ? (byte)0x03 : (byte)0x83, pos);
                root.WriteU8((byte)trimmed.Length, pos + 1);
                if (!string.IsNullOrEmpty(trimmed))
                {
                    root.WriteBytes(Encoding.Unicode.GetBytes(trimmed), pos + 2);
                }

                io.WriteBytes(rootOff, root);
                io.Flush();
                return;
            }
        }
    }

    private static FatInspectionInfo? InspectExfat(IRandomAccessDiskIO io, byte[] boot)
    {
        byte bpsShift = boot.ReadU8(0x6C) ?? 0;
        byte spcShift = boot.ReadU8(0x6D) ?? 0;
        ulong volLength = boot.ReadU64LE(0x48) ?? 0;

        if (bpsShift < 9 || bpsShift > 12 || spcShift > 25 || volLength == 0)
        {
            return null;
        }

        string label = ReadExfatVolumeLabel(io, boot);
        return new FatInspectionInfo
        {
            Kind = FilesystemKind.Exfat,
            TotalBytes = volLength << bpsShift,
            Label = string.IsNullOrWhiteSpace(label) ? "ExFAT" : label,
            IsEfiPartition = false
        };
    }

    private static string ReadExfatVolumeLabel(IRandomAccessDiskIO io, byte[] boot)
    {
        try
        {
            byte bpsShift = boot.ReadU8(0x6C) ?? 9;
            byte spcShift = boot.ReadU8(0x6D) ?? 3;
            uint heapOff = boot.ReadU32LE(0x58) ?? 0;
            uint rootCluster = boot.ReadU32LE(0x60) ?? 0;
            if (rootCluster < 2)
            {
                return string.Empty;
            }

            ulong bps = 1ul << bpsShift;
            ulong clusterSize = bps << spcShift;
            ulong rootOff = heapOff * bps + (ulong)(rootCluster - 2) * clusterSize;
            if (rootOff + 512 > io.TotalSizeBytes)
            {
                return string.Empty;
            }

            byte[] raw = io.ReadBytes(rootOff, (int)Math.Min(clusterSize, 4096));
            for (int pos = 0; pos + 32 <= raw.Length; pos += 32)
            {
                byte entryType = raw[pos];
                if (entryType == 0)
                {
                    break;
                }

                if (entryType == 0x83)
                {
                    int charCount = Math.Min(11, (int)raw[pos + 1]);
                    return Encoding.Unicode.GetString(raw, pos + 2, charCount * 2).Trim();
                }
            }
        }
        catch
        {
            return string.Empty;
        }

        return string.Empty;
    }

    private static FatInspectionInfo? InspectFat32(IRandomAccessDiskIO io, byte[] boot)
    {
        ushort? bps = boot.ReadU16LE(0x0B);
        byte? spc = boot.ReadU8(0x0D);
        if (!bps.HasValue || !spc.HasValue || bps.Value < 512 || spc.Value == 0)
        {
            return null;
        }

        ulong total32 = boot.ReadU32LE(0x20) ?? 0;
        ulong total16 = boot.ReadU16LE(0x13) ?? 0;
        ulong sectors = total32 > 0 ? total32 : total16;
        if (sectors == 0)
        {
            return null;
        }

        string label = boot.ReadAscii(0x47, 11).Trim();
        List<PreviewFileEntry> entries = [];
        try
        {
            entries = ListFat32Directory(io, boot, boot.ReadU32LE(0x2C) ?? 2);
        }
        catch
        {
            // Ignore unreadable root directory during quick inspection.
        }

        bool hasEfi = entries.Any(e => e.IsDirectory && e.Name.Equals("EFI", StringComparison.OrdinalIgnoreCase));
        if (label.Equals("NO NAME", StringComparison.OrdinalIgnoreCase))
        {
            label = string.Empty;
        }

        return new FatInspectionInfo
        {
            Kind = hasEfi ? FilesystemKind.EfiSystem : FilesystemKind.Fat32,
            TotalBytes = sectors * bps.Value,
            Label = string.IsNullOrEmpty(label) ? (hasEfi ? "EFI" : "FAT32") : label,
            IsEfiPartition = hasEfi
        };
    }

    private static FatInspectionInfo? InspectFat16(byte[] boot)
    {
        ushort? bps = boot.ReadU16LE(0x0B);
        if (!bps.HasValue || bps.Value < 512)
        {
            return null;
        }

        ulong total32 = boot.ReadU32LE(0x20) ?? 0;
        ulong total16 = boot.ReadU16LE(0x13) ?? 0;
        ulong sectors = total16 > 0 ? total16 : total32;
        if (sectors == 0)
        {
            return null;
        }

        string label = boot.ReadAscii(0x2B, 11).Trim();
        return new FatInspectionInfo
        {
            Kind = FilesystemKind.Fat32,
            TotalBytes = sectors * bps.Value,
            Label = string.IsNullOrEmpty(label) ? "FAT16" : label,
            IsEfiPartition = false
        };
    }

    private static List<PreviewFileEntry> ListFat32Directory(IRandomAccessDiskIO io, byte[] boot, uint startCluster)
    {
        ushort bps = boot.ReadU16LE(0x0B) ?? 0;
        byte spc = boot.ReadU8(0x0D) ?? 0;
        ushort reserved = boot.ReadU16LE(0x0E) ?? 0;
        byte numFats = boot.ReadU8(0x10) ?? 0;
        uint fatSize32 = boot.ReadU32LE(0x24) ?? 0;

        if (bps < 512 || spc == 0 || startCluster < 2)
        {
            return [];
        }

        ulong clusterSize = (ulong)bps * spc;
        ulong dataStartOff = ((ulong)reserved + (ulong)numFats * fatSize32) * bps;
        ulong dirOff = dataStartOff + (ulong)(startCluster - 2) * clusterSize;
        if (dirOff + clusterSize > io.TotalSizeBytes)
        {
            return [];
        }

        byte[] raw = io.ReadBytes(dirOff, (int)Math.Min(clusterSize, 65536));
        List<PreviewFileEntry> entries = [];
        List<string> lfnParts = [];

        for (int pos = 0; pos + 32 <= raw.Length; pos += 32)
        {
            byte first = raw[pos];
            if (first == 0x00)
            {
                break;
            }

            if (first == 0xE5)
            {
                lfnParts.Clear();
                continue;
            }

            byte attr = raw[pos + 11];
            if ((attr & 0x0F) == 0x0F)
            {
                lfnParts.Insert(0, ReadFatLfnPart(raw, pos));
                continue;
            }

            if ((attr & 0x08) != 0)
            {
                lfnParts.Clear();
                continue;
            }

            string shortName = BuildFat83Name(raw, pos);
            string fullName = lfnParts.Count > 0 ? string.Concat(lfnParts).TrimEnd('\0', '\uFFFF') : shortName;
            lfnParts.Clear();

            if (string.IsNullOrEmpty(fullName) || fullName == "." || fullName == "..")
            {
                continue;
            }

            uint hi = raw.ReadU16LE(pos + 20) ?? 0;
            uint lo = raw.ReadU16LE(pos + 26) ?? 0;
            uint cluster = (hi << 16) | lo;
            ulong size = raw.ReadU32LE(pos + 28) ?? 0;

            entries.Add(new PreviewFileEntry
            {
                Id = $"fat-{pos}-{fullName}",
                Name = fullName,
                IsDirectory = (attr & 0x10) != 0,
                SizeBytes = size,
                InodeOrRecord = cluster
            });
        }

        return entries;
    }

    private static string ReadFatLfnPart(byte[] raw, int pos)
    {
        StringBuilder sb = new(13);
        int[] offsets = [1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30];

        foreach (int off in offsets)
        {
            ushort ch = raw.ReadU16LE(pos + off) ?? 0;
            if (ch == 0x0000 || ch == 0xFFFF)
            {
                break;
            }

            sb.Append((char)ch);
        }

        return sb.ToString();
    }

    private static string BuildFat83Name(byte[] raw, int pos)
    {
        string namePart = raw.ReadAscii(pos, 8).Trim();
        string extPart = raw.ReadAscii(pos + 8, 3).Trim();
        return string.IsNullOrEmpty(extPart) ? namePart : $"{namePart}.{extPart}";
    }

    private static List<PreviewFileEntry> ListExfatRoot(IRandomAccessDiskIO io, byte[] boot)
    {
        byte bpsShift = boot.ReadU8(0x6C) ?? 9;
        byte spcShift = boot.ReadU8(0x6D) ?? 3;
        uint heapOff = boot.ReadU32LE(0x58) ?? 0;
        uint rootCluster = boot.ReadU32LE(0x60) ?? 0;
        if (rootCluster < 2)
        {
            return [];
        }

        ulong bps = 1ul << bpsShift;
        ulong clusterSize = bps << spcShift;
        ulong rootOff = heapOff * bps + (ulong)(rootCluster - 2) * clusterSize;
        if (rootOff + clusterSize > io.TotalSizeBytes)
        {
            return [];
        }

        byte[] raw = io.ReadBytes(rootOff, (int)Math.Min(clusterSize, 65536));
        List<PreviewFileEntry> entries = [];

        for (int pos = 0; pos + 32 <= raw.Length; pos += 32)
        {
            byte entryType = raw[pos];
            if (entryType == 0)
            {
                break;
            }

            if (entryType != 0x85 || pos + 96 > raw.Length)
            {
                continue;
            }

            int secCount = raw[pos + 1];
            ushort attrs = raw.ReadU16LE(pos + 4) ?? 0;
            byte streamType = raw[pos + 32];
            byte nameEntryType = raw[pos + 64];

            if (streamType != 0xC0 || nameEntryType != 0xC1)
            {
                continue;
            }

            int nameLen = raw[pos + 35];
            uint firstCluster = raw.ReadU32LE(pos + 52) ?? 0;
            ulong dataLen = raw.ReadU64LE(pos + 56) ?? 0;
            string name = ReadExfatName(raw, pos + 64, nameLen, secCount);

            if (!string.IsNullOrEmpty(name))
            {
                entries.Add(new PreviewFileEntry
                {
                    Id = $"exfat-{pos}-{name}",
                    Name = name,
                    IsDirectory = (attrs & 0x0010) != 0,
                    SizeBytes = dataLen,
                    InodeOrRecord = firstCluster
                });
            }
        }

        return entries;
    }

    private static string ReadExfatName(byte[] raw, int baseOff, int charCount, int maxSecondaries)
    {
        StringBuilder sb = new(charCount);
        int offset = baseOff;
        int remaining = charCount;
        int blocksLeft = maxSecondaries;

        while (remaining > 0 && blocksLeft > 0 && offset + 32 <= raw.Length)
        {
            if (raw[offset] != 0xC1)
            {
                break;
            }

            int step = Math.Min(15, remaining);
            for (int slot = 0; slot < step; slot++)
            {
                ushort unit = raw.ReadU16LE(offset + 2 + slot * 2) ?? 0;
                if (unit == 0)
                {
                    break;
                }

                sb.Append((char)unit);
            }

            remaining -= step;
            offset += 32;
            blocksLeft--;
        }

        return sb.ToString();
    }

    private static byte[] ReadFat32File(IRandomAccessDiskIO io, byte[] boot, uint startCluster, ulong fileSize, int maxBytes)
    {
        ushort bps = boot.ReadU16LE(0x0B) ?? 0;
        byte spc = boot.ReadU8(0x0D) ?? 0;
        ushort reserved = boot.ReadU16LE(0x0E) ?? 0;
        byte numFats = boot.ReadU8(0x10) ?? 0;
        uint fatSize32 = boot.ReadU32LE(0x24) ?? 0;

        if (bps == 0 || spc == 0 || startCluster < 2)
        {
            return [];
        }

        ulong clusterSize = (ulong)bps * spc;
        ulong fatStartOff = (ulong)reserved * bps;
        ulong dataStartOff = ((ulong)reserved + (ulong)numFats * fatSize32) * bps;
        int targetLen = (int)Math.Min(fileSize, (ulong)maxBytes);

        using MemoryStream ms = new(targetLen);
        uint current = startCluster;
        HashSet<uint> visited = [];

        while (ms.Length < targetLen && current >= 2 && current < 0x0FFF_FFF8u && visited.Add(current))
        {
            ulong clusterOff = dataStartOff + (ulong)(current - 2) * clusterSize;
            int need = (int)Math.Min(clusterSize, (ulong)(targetLen - ms.Length));
            if (clusterOff + (ulong)need > io.TotalSizeBytes)
            {
                break;
            }

            byte[] chunk = io.ReadBytes(clusterOff, need);
            ms.Write(chunk, 0, chunk.Length);

            ulong fatEntryOff = fatStartOff + (ulong)current * 4;
            if (fatEntryOff + 4 > io.TotalSizeBytes)
            {
                break;
            }

            byte[] nextBytes = io.ReadBytes(fatEntryOff, 4);
            current = (nextBytes.ReadU32LE(0) ?? 0x0FFF_FFFFu) & 0x0FFF_FFFFu;
        }

        return ms.ToArray();
    }

    private static byte[] ReadExfatFile(IRandomAccessDiskIO io, byte[] boot, uint startCluster, ulong fileSize, int maxBytes)
    {
        byte bpsShift = boot.ReadU8(0x6C) ?? 9;
        byte spcShift = boot.ReadU8(0x6D) ?? 3;
        uint heapOff = boot.ReadU32LE(0x58) ?? 0;
        if (startCluster < 2)
        {
            return [];
        }

        ulong bps = 1ul << bpsShift;
        ulong clusterSize = bps << spcShift;
        ulong startOff = heapOff * bps + (ulong)(startCluster - 2) * clusterSize;
        int targetLen = (int)Math.Min(fileSize, (ulong)maxBytes);
        if (startOff + (ulong)targetLen > io.TotalSizeBytes)
        {
            targetLen = (int)Math.Max(0, (long)(io.TotalSizeBytes - startOff));
        }

        return targetLen > 0 ? io.ReadBytes(startOff, targetLen) : [];
    }

    private static byte SelectFat32Spc(ulong sizeBytes)
    {
        const ulong gib = 1024ul * 1024 * 1024;
        if (sizeBytes <= 256ul * 1024 * 1024) return 1;
        if (sizeBytes <= 8ul * gib) return 8;
        if (sizeBytes <= 16ul * gib) return 16;
        if (sizeBytes <= 32ul * gib) return 32;
        return 64; // Supports >32GB up to 2TiB cleanly.
    }

    private static byte SelectExfatSpcShift(ulong sizeBytes)
    {
        const ulong mib = 1024ul * 1024;
        const ulong gib = 1024ul * mib;
        if (sizeBytes <= 256ul * mib) return 3;  // 4 KB
        if (sizeBytes <= 32ul * gib) return 6;   // 32 KB
        return 8;                                // 128 KB
    }

    private static byte[] FormatFat11Label(string label)
    {
        byte[] output = new byte[11];
        Array.Fill(output, (byte)' ');
        string upper = (string.IsNullOrWhiteSpace(label) ? "NO NAME" : label.Trim().ToUpperInvariant());
        byte[] ascii = Encoding.ASCII.GetBytes(upper);
        int len = Math.Min(ascii.Length, 11);
        Buffer.BlockCopy(ascii, 0, output, 0, len);
        return output;
    }

    private static byte[] BuildFat32Boot(
        ushort bps,
        byte spc,
        ushort reservedSectors,
        byte numFats,
        uint totalSectors,
        uint fatSize,
        uint volSerial,
        byte[] label11)
    {
        byte[] boot = new byte[512];
        boot.WriteBytes([0xEB, 0x58, 0x90], 0x00);
        boot.WriteBytes("MSDOS5.0"u8, 0x03);
        boot.WriteU16LE(bps, 0x0B);
        boot.WriteU8(spc, 0x0D);
        boot.WriteU16LE(reservedSectors, 0x0E);
        boot.WriteU8(numFats, 0x10);
        boot.WriteU8(0xF8, 0x15);
        boot.WriteU16LE(63, 0x18);
        boot.WriteU16LE(255, 0x1A);
        boot.WriteU32LE(totalSectors, 0x20);
        boot.WriteU32LE(fatSize, 0x24);
        boot.WriteU32LE(2, 0x2C);
        boot.WriteU16LE(1, 0x30);
        boot.WriteU16LE(6, 0x32);
        boot.WriteU8(0x80, 0x40);
        boot.WriteU8(0x29, 0x42);
        boot.WriteU32LE(volSerial, 0x43);
        boot.WriteBytes(label11, 0x47);
        boot.WriteBytes("FAT32   "u8, 0x52);
        boot.WriteU8(0x55, 0x1FE);
        boot.WriteU8(0xAA, 0x1FF);
        return boot;
    }

    private static byte[] BuildFat32FsInfo(uint freeClusters)
    {
        byte[] fsInfo = new byte[512];
        fsInfo.WriteU32LE(0x4161_5252u, 0x00);
        fsInfo.WriteU32LE(0x6141_7272u, 0x1E4);
        fsInfo.WriteU32LE(freeClusters, 0x1E8);
        fsInfo.WriteU32LE(3, 0x1EC);
        fsInfo.WriteU32LE(0xAA55_0000u, 0x1FC);
        return fsInfo;
    }

    private static byte[] BuildExfatVbrRegion(
        ulong volumeSectors,
        uint fatOffsetSec,
        uint fatLengthSec,
        uint clusterHeapSec,
        uint clusterCount,
        uint rootFirstCluster,
        uint volSerial,
        byte bpsShift,
        byte spcShift)
    {
        byte[] region = new byte[12 * 512];
        region.WriteBytes([0xEB, 0x76, 0x90], 0x00);
        region.WriteBytes("EXFAT   "u8, 0x03);
        region.WriteU64LE(0, 0x40);
        region.WriteU64LE(volumeSectors, 0x48);
        region.WriteU32LE(fatOffsetSec, 0x50);
        region.WriteU32LE(fatLengthSec, 0x54);
        region.WriteU32LE(clusterHeapSec, 0x58);
        region.WriteU32LE(clusterCount, 0x5C);
        region.WriteU32LE(rootFirstCluster, 0x60);
        region.WriteU32LE(volSerial, 0x64);
        region.WriteU16LE(0x0100, 0x68);
        region.WriteU16LE(0, 0x6A);
        region.WriteU8(bpsShift, 0x6C);
        region.WriteU8(spcShift, 0x6D);
        region.WriteU8(1, 0x6E);
        region.WriteU8(0x80, 0x6F);
        region.WriteU8(0xFF, 0x70);
        region.WriteU8(0x55, 0x1FE);
        region.WriteU8(0xAA, 0x1FF);

        for (int sec = 1; sec <= 8; sec++)
        {
            int secOff = sec * 512;
            region.WriteU8(0x55, secOff + 0x1FE);
            region.WriteU8(0xAA, secOff + 0x1FF);
        }

        uint checksum = ComputeExfatVbrChecksum(region, 11 * 512);
        for (int pos = 11 * 512; pos < 12 * 512; pos += 4)
        {
            region.WriteU32LE(checksum, pos);
        }

        return region;
    }

    private static uint ComputeExfatVbrChecksum(byte[] region, int length)
    {
        uint sum = 0;

        for (int i = 0; i < length; i++)
        {
            if (i == 106 || i == 107 || i == 112)
            {
                continue;
            }

            sum = ((sum & 1) != 0 ? 0x8000_0000u : 0u) + (sum >> 1) + region[i];
        }

        return sum;
    }

    private static uint ComputeExfatChecksum(byte[] data)
    {
        uint sum = 0;

        foreach (byte b in data)
        {
            sum = ((sum & 1) != 0 ? 0x8000_0000u : 0u) + (sum >> 1) + b;
        }

        return sum;
    }

    private static byte[] BuildExfatUpCaseTable()
    {
        byte[] table = new byte[128 * 2];

        for (int i = 0; i < 128; i++)
        {
            ushort val = (ushort)((i >= 'a' && i <= 'z') ? (i - 32) : i);
            table.WriteU16LE(val, i * 2);
        }

        return table;
    }

    private static void WriteExfatFat(
        IRandomAccessDiskIO io,
        ulong fatOffsetBytes,
        ulong fatLengthBytes,
        uint bitmapFirst,
        uint bitmapClusters,
        uint upCaseFirst,
        uint upCaseClusters,
        uint rootCluster)
    {
        ZeroSectorsChunked(io, fatOffsetBytes, fatLengthBytes);

        int headSize = (int)Math.Min(fatLengthBytes, Math.Max(4096ul, (ulong)(rootCluster + 4) * 4));
        byte[] fat = new byte[headSize];
        fat.WriteU32LE(0xFFFF_FFF8u, 0);
        fat.WriteU32LE(0xFFFF_FFFFu, 4);

        WriteClusterChain(fat, bitmapFirst, bitmapClusters);
        WriteClusterChain(fat, upCaseFirst, upCaseClusters);
        WriteClusterChain(fat, rootCluster, 1);

        io.WriteBytes(fatOffsetBytes, fat);
    }

    private static void WriteClusterChain(byte[] fat, uint firstCluster, uint count)
    {
        for (uint i = 0; i < count; i++)
        {
            uint cluster = firstCluster + i;
            uint next = (i + 1 < count) ? (cluster + 1) : 0xFFFF_FFFFu;
            fat.WriteU32LE(next, (int)cluster * 4);
        }
    }

    private static void WriteExfatBitmap(
        IRandomAccessDiskIO io,
        ulong heapOffsetBytes,
        uint bitmapFirst,
        uint bitmapClusters,
        uint clusterSize,
        uint usedCount)
    {
        byte[] bmp = new byte[bitmapClusters * clusterSize];
        for (uint i = 0; i < usedCount; i++)
        {
            int byteIdx = (int)(i / 8);
            int bitIdx = (int)(i % 8);
            if (byteIdx < bmp.Length)
            {
                bmp[byteIdx] |= (byte)(1 << bitIdx);
            }
        }

        io.WriteBytes(heapOffsetBytes + (ulong)(bitmapFirst - 2) * clusterSize, bmp);
    }

    private static byte[] BuildExfatRootDir(
        string label,
        uint bitmapCluster,
        ulong bitmapLen,
        uint upCaseCluster,
        ulong upCaseLen,
        uint upCaseChecksum,
        uint clusterSize)
    {
        byte[] root = new byte[clusterSize];
        string trimmed = string.IsNullOrWhiteSpace(label) ? string.Empty : label.Trim();
        if (trimmed.Length > 11)
        {
            trimmed = trimmed[..11];
        }

        root.WriteU8(string.IsNullOrEmpty(trimmed) ? (byte)0x03 : (byte)0x83, 0);
        root.WriteU8((byte)trimmed.Length, 1);
        if (!string.IsNullOrEmpty(trimmed))
        {
            root.WriteBytes(Encoding.Unicode.GetBytes(trimmed), 2);
        }

        root.WriteU8(0x81, 32);
        root.WriteU32LE(bitmapCluster, 32 + 20);
        root.WriteU64LE(bitmapLen, 32 + 24);

        root.WriteU8(0x82, 64);
        root.WriteU32LE(upCaseChecksum, 64 + 4);
        root.WriteU32LE(upCaseCluster, 64 + 20);
        root.WriteU64LE(upCaseLen, 64 + 24);
        return root;
    }

    private static void ZeroSectorsChunked(IRandomAccessDiskIO io, ulong startOffset, ulong totalBytes)
    {
        const int chunk = 1024 * 1024;
        byte[] zeros = new byte[Math.Min(chunk, (int)Math.Min(totalBytes, int.MaxValue))];
        ulong done = 0;

        while (done < totalBytes)
        {
            int step = (int)Math.Min((ulong)zeros.Length, totalBytes - done);
            io.WriteBytes(startOffset + done, zeros.AsSpan(0, step));
            done += (ulong)step;
        }
    }
}
