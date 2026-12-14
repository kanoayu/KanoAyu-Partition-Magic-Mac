using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using KanoAyuPartitionMagic.Models;

namespace KanoAyuPartitionMagic.Engine;

public sealed class NtfsInspectionInfo
{
    public ushort BytesPerSector { get; init; }
    public byte SectorsPerCluster { get; init; }
    public uint ClusterSize { get; init; }
    public uint MftRecordSize { get; init; }
    public ulong TotalVolumeBytes { get; init; }
    public ulong UsedBytes { get; init; }
    public ulong FreeBytes { get; init; }
    public string Label { get; init; } = string.Empty;
    public string VersionText { get; init; } = "3.1";
    public bool IsDirty { get; init; }
    public string SerialNumberHex { get; init; } = string.Empty;
}

public sealed class NtfsEngineException : Exception
{
    public NtfsEngineException(string message) : base(message) { }
}

internal enum MftEntryKind
{
    FileEntry,
    DirectoryEntry
}

public static class NtfsFilesystemEngine
{
    public const string OemSignature = "NTFS    ";
    public const int MftRecordBytes = 1024;
    public const int IndexBlockBytes = 4096;

    public static NtfsInspectionInfo? Inspect(IRandomAccessDiskIO io)
    {
        if (io.TotalSizeBytes < 4096)
        {
            return null;
        }

        byte[]? boot = ReadValidBoot(io);
        if (boot == null)
        {
            return null;
        }

        ushort bps = boot.ReadU16LE(0x0B) ?? 512;
        byte spc = boot.ReadU8(0x0D) ?? 8;
        uint clusterSize = (uint)bps * spc;
        ulong bpbTotalSectors = boot.ReadU64LE(0x28) ?? 0;
        ulong totalVolumeBytes = (bpbTotalSectors + 1) * bps;
        ulong mftLcn = boot.ReadU64LE(0x30) ?? 4;
        sbyte rawRecSz = unchecked((sbyte)(boot.ReadU8(0x40) ?? 0xF6));
        uint mftSize = rawRecSz < 0 ? (1u << -rawRecSz) : ((uint)rawRecSz * clusterSize);
        ulong serial = boot.ReadU64LE(0x48) ?? 0;

        ulong mftBase = mftLcn * clusterSize;
        string label = string.Empty;
        string versionText = "3.1";
        bool isDirty = false;

        try
        {
            byte[] volRec = ReadMftRecord(io, mftBase, (int)mftSize, 3, clusterSize);
            byte[]? nameData = FindAttribute(volRec, 0x60);
            if (nameData != null)
            {
                label = DecodeUtf16Le(nameData);
            }

            byte[]? infoData = FindAttribute(volRec, 0x70);
            if (infoData != null && infoData.Length >= 12)
            {
                byte maj = infoData.ReadU8(8) ?? 3;
                byte min = infoData.ReadU8(9) ?? 1;
                ushort flags = infoData.ReadU16LE(10) ?? 0;
                versionText = $"{maj}.{min}";
                isDirty = (flags & 0x0001) != 0;
            }
        }
        catch
        {
            // Keep basic BPB info even if $Volume record cannot be read.
        }

        ulong totalClusters = bpbTotalSectors / spc;
        ulong usedClusters = 0;

        try
        {
            usedClusters = CountUsedClusters(io, mftBase, (int)mftSize, clusterSize, totalClusters);
        }
        catch
        {
            usedClusters = 0;
        }

        ulong usedBytes = Math.Min(totalVolumeBytes, usedClusters * clusterSize);
        ulong freeBytes = totalVolumeBytes >= usedBytes ? (totalVolumeBytes - usedBytes) : 0;

        return new NtfsInspectionInfo
        {
            BytesPerSector = bps,
            SectorsPerCluster = spc,
            ClusterSize = clusterSize,
            MftRecordSize = mftSize,
            TotalVolumeBytes = totalVolumeBytes,
            UsedBytes = usedBytes,
            FreeBytes = freeBytes,
            Label = label,
            VersionText = versionText,
            IsDirty = isDirty,
            SerialNumberHex = $"{serial:X16}"
        };
    }

    public static void FormatNtfs(IRandomAccessDiskIO io, string label)
    {
        if (io.TotalSizeBytes < 16ul * 1024 * 1024)
        {
            throw new NtfsEngineException("NTFS フォーマットには最低 16 MiB 以上のパーティション容量が必要です。");
        }

        const ushort bps = 512;
        const byte spc = 8;
        const ulong clusterSize = 4096;
        ulong volumeSectors = io.TotalSizeBytes / bps;
        ulong bpbSectors = volumeSectors - 1;
        ulong totalClusters = bpbSectors / spc;

        const ulong mftLcn = 4;
        const ulong mftClusters = 4;
        const ulong upcaseLcn = 8;
        const ulong upcaseClusters = 32;
        const ulong attrDefLcn = 40;
        const ulong attrDefClusters = 1;
        const ulong secureLcn = 41;
        const ulong secureClusters = 1;
        const ulong logLcn = 42;
        ulong logClusters = totalClusters >= 16384 ? 1024ul : 256ul;
        ulong bitmapLcn = logLcn + logClusters;
        int bitmapBytesNeeded = (int)((totalClusters + 7) / 8);
        ulong bitmapClusters = (ulong)((bitmapBytesNeeded + (int)clusterSize - 1) / (int)clusterSize);
        ulong mirrLcn = Math.Max(bitmapLcn + bitmapClusters + 2, totalClusters / 2);

        io.WriteBytes(0, new byte[65536]);

        ulong serial = GenerateRandomU64();
        byte[] bootSector = BuildBootSector(bps, spc, bpbSectors, mftLcn, mirrLcn, serial);
        byte[] bootArea = new byte[2 * clusterSize];
        bootArea.WriteBytes(bootSector, 0);

        io.WriteBytes(0, bootArea);
        io.WriteBytes(bpbSectors * bps, bootSector);

        byte[] upcaseData = BuildUpCaseTable();
        io.WriteBytes(upcaseLcn * clusterSize, upcaseData);

        byte[] attrDefData = BuildAttrDefTable();
        io.WriteBytes(attrDefLcn * clusterSize, attrDefData);

        io.WriteBytes(secureLcn * clusterSize, new byte[secureClusters * clusterSize]);

        byte[] logData = new byte[logClusters * clusterSize];
        Array.Fill(logData, (byte)0xFF);
        io.WriteBytes(logLcn * clusterSize, logData);

        byte[] bitmapData = BuildInitialBitmap(
            bitmapClusters, clusterSize, totalClusters,
            mftLcn, mftClusters, upcaseLcn, upcaseClusters,
            attrDefLcn, attrDefClusters, secureLcn, secureClusters,
            logLcn, logClusters, bitmapLcn, mirrLcn);

        io.WriteBytes(bitmapLcn * clusterSize, bitmapData);

        byte[] mftData = BuildInitialMft(
            mftClusters, clusterSize, label, mftLcn, mirrLcn,
            logLcn, logClusters, attrDefLcn, attrDefClusters, (ulong)attrDefData.Length,
            bitmapLcn, bitmapClusters, (ulong)bitmapBytesNeeded,
            upcaseLcn, upcaseClusters, (ulong)upcaseData.Length);

        io.WriteBytes(mftLcn * clusterSize, mftData);
        io.WriteBytes(mirrLcn * clusterSize, mftData.AsSpan(0, (int)clusterSize));
        io.Flush();
    }

    public static void UpdateLabel(IRandomAccessDiskIO io, string label)
    {
        NtfsInspectionInfo? info = Inspect(io);
        if (info == null)
        {
            throw new NtfsEngineException("有効な NTFS ファイルシステムではありません。");
        }

        byte[]? boot = ReadValidBoot(io);
        if (boot == null)
        {
            throw new NtfsEngineException("有効な NTFS ブートセクタが見つかりません。");
        }

        ulong mftLcn = boot.ReadU64LE(0x30) ?? 4;
        ulong mirrLcn = boot.ReadU64LE(0x38) ?? 0;
        ulong nowNtTime = WindowsFileTime(DateTime.UtcNow);
        byte[] updated = BuildVolumeRecord(nowNtTime, label);

        ulong mftVolOff = mftLcn * info.ClusterSize + 3ul * info.MftRecordSize;
        io.WriteBytes(mftVolOff, updated);

        if (mirrLcn > 0)
        {
            ulong mirrVolOff = mirrLcn * info.ClusterSize + 3ul * info.MftRecordSize;
            if (mirrVolOff + (ulong)updated.Length <= io.TotalSizeBytes)
            {
                io.WriteBytes(mirrVolOff, updated);
            }
        }

        io.Flush();
    }

    public static void ResizeMetadata(IRandomAccessDiskIO io, ulong newSizeBytes)
    {
        if (newSizeBytes < 16ul * 1024 * 1024 || newSizeBytes > io.TotalSizeBytes)
        {
            return;
        }

        byte[]? boot = ReadValidBoot(io);
        if (boot == null)
        {
            return;
        }

        ushort bps = boot.ReadU16LE(0x0B) ?? 512;
        if (bps == 0)
        {
            return;
        }

        ulong newBpbSectors = (newSizeBytes / bps) - 1;
        byte[] updatedBoot = new byte[512];
        Buffer.BlockCopy(boot, 0, updatedBoot, 0, 512);
        updatedBoot.WriteU64LE(newBpbSectors, 0x28);

        io.WriteBytes(0, updatedBoot);
        io.WriteBytes(newBpbSectors * bps, updatedBoot);
        io.Flush();
    }

    public static List<PreviewFileEntry> ListDirectory(IRandomAccessDiskIO io, ulong mftRecord = 5)
    {
        NtfsInspectionInfo? info = Inspect(io);
        byte[]? boot = ReadValidBoot(io);
        if (info == null || boot == null)
        {
            throw new NtfsEngineException("有効な NTFS ファイルシステムではありません。");
        }

        ulong mftLcn = boot.ReadU64LE(0x30) ?? 4;
        ulong mftBase = mftLcn * info.ClusterSize;
        byte[] dirRec = ReadMftRecord(io, mftBase, (int)info.MftRecordSize, mftRecord, info.ClusterSize);

        List<PreviewFileEntry> entries = [];
        HashSet<string> seenIds = [];

        byte[]? indexRoot = FindAttribute(dirRec, 0x90);
        if (indexRoot != null && indexRoot.Length > 32)
        {
            int entriesStart = 16 + (int)(indexRoot.ReadU32LE(16) ?? 16);
            ParseIndexEntries(indexRoot, entriesStart, entries, seenIds);
        }

        (List<DataRun> Runs, ulong RealSize)? allocData = FindNonResidentData(dirRec, 0xA0);
        if (allocData.HasValue)
        {
            ReadIndexAllocBlocks(io, info.ClusterSize, allocData.Value.Runs, entries, seenIds);
        }

        entries.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return entries;
    }

    public static byte[] ReadFile(IRandomAccessDiskIO io, ulong mftRecord, int maxBytes = 16 * 1024 * 1024)
    {
        NtfsInspectionInfo? info = Inspect(io);
        byte[]? boot = ReadValidBoot(io);
        if (info == null || boot == null)
        {
            throw new NtfsEngineException("有効な NTFS ファイルシステムではありません。");
        }

        ulong mftLcn = boot.ReadU64LE(0x30) ?? 4;
        ulong mftBase = mftLcn * info.ClusterSize;
        byte[] rec = ReadMftRecord(io, mftBase, (int)info.MftRecordSize, mftRecord, info.ClusterSize);

        byte[]? resident = FindAttribute(rec, 0x80);
        if (resident != null)
        {
            int len = Math.Min(resident.Length, maxBytes);
            return resident[..len];
        }

        (List<DataRun> Runs, ulong RealSize)? nonRes = FindNonResidentData(rec, 0x80);
        if (!nonRes.HasValue)
        {
            return [];
        }

        int targetLen = (int)Math.Min((ulong)maxBytes, nonRes.Value.RealSize);
        using MemoryStream ms = new(targetLen);
        ulong cSize = info.ClusterSize;

        foreach (DataRun run in nonRes.Value.Runs)
        {
            if (ms.Length >= targetLen)
            {
                break;
            }

            int need = (int)Math.Min(run.ClusterCount * cSize, (ulong)(targetLen - ms.Length));
            byte[] chunk = io.ReadBytes(run.Lcn * cSize, need);
            ms.Write(chunk, 0, chunk.Length);
        }

        return ms.ToArray();
    }

    public static void ExportFile(IRandomAccessDiskIO io, ulong mftRecord, string destPath)
    {
        NtfsInspectionInfo? info = Inspect(io);
        byte[]? boot = ReadValidBoot(io);
        if (info == null || boot == null)
        {
            throw new NtfsEngineException("有効な NTFS ファイルシステムではありません。");
        }

        ulong mftLcn = boot.ReadU64LE(0x30) ?? 4;
        ulong mftBase = mftLcn * info.ClusterSize;
        byte[] rec = ReadMftRecord(io, mftBase, (int)info.MftRecordSize, mftRecord, info.ClusterSize);

        byte[]? resident = FindAttribute(rec, 0x80);
        if (resident != null)
        {
            File.WriteAllBytes(destPath, resident);
            return;
        }

        (List<DataRun> Runs, ulong RealSize)? nonRes = FindNonResidentData(rec, 0x80);
        if (!nonRes.HasValue)
        {
            File.WriteAllBytes(destPath, []);
            return;
        }

        using FileStream outStream = new(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
        ulong cSize = info.ClusterSize;
        const ulong chunkLimit = 4ul * 1024 * 1024;
        ulong remaining = nonRes.Value.RealSize;

        foreach (DataRun run in nonRes.Value.Runs)
        {
            if (remaining == 0)
            {
                break;
            }

            ulong runOffset = run.Lcn * cSize;
            ulong runBytesLeft = Math.Min(remaining, run.ClusterCount * cSize);

            while (runBytesLeft > 0)
            {
                int len = (int)Math.Min(chunkLimit, runBytesLeft);
                byte[] chunk = io.ReadBytes(runOffset, len);
                outStream.Write(chunk, 0, chunk.Length);
                runOffset += (ulong)len;
                runBytesLeft -= (ulong)len;
                remaining -= (ulong)len;
            }
        }
    }

    public static bool IsValidBootSector(byte[] boot)
    {
        if (boot.Length < 512)
        {
            return false;
        }

        if (boot.ReadAscii(3, 8) != OemSignature || boot.ReadU8(0x1FE) != 0x55 || boot.ReadU8(0x1FF) != 0xAA)
        {
            return false;
        }

        ushort bps = boot.ReadU16LE(0x0B) ?? 0;
        byte spc = boot.ReadU8(0x0D) ?? 0;
        ulong totalSectors = boot.ReadU64LE(0x28) ?? 0;

        bool validBps = bps is 512 or 1024 or 2048 or 4096;
        bool validSpc = spc > 0 && (spc & (spc - 1)) == 0;
        return validBps && validSpc && totalSectors > 0;
    }

    private static byte[]? ReadValidBoot(IRandomAccessDiskIO io)
    {
        try
        {
            byte[] primary = io.ReadBytes(0, 512);
            if (IsValidBootSector(primary))
            {
                return primary;
            }
        }
        catch
        {
            // Fall through to backup boot sector at volume end.
        }

        if (io.TotalSizeBytes < 1024)
        {
            return null;
        }

        try
        {
            byte[] backup = io.ReadBytes(io.TotalSizeBytes - 512, 512);
            if (IsValidBootSector(backup))
            {
                return backup;
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    private static void ReadIndexAllocBlocks(
        IRandomAccessDiskIO io,
        ulong clusterSize,
        List<DataRun> runs,
        List<PreviewFileEntry> entries,
        HashSet<string> seenIds)
    {
        foreach (DataRun run in runs)
        {
            int bytesLen = (int)Math.Min(run.ClusterCount * clusterSize, 2ul * 1024 * 1024);
            byte[] rawIdx = io.ReadBytes(run.Lcn * clusterSize, bytesLen);

            for (int blkOff = 0; blkOff + IndexBlockBytes <= rawIdx.Length; blkOff += IndexBlockBytes)
            {
                byte[] block = new byte[IndexBlockBytes];
                Buffer.BlockCopy(rawIdx, blkOff, block, 0, IndexBlockBytes);

                if (block.ReadAscii(0, 4) != "INDX" || !ApplyUsaFixup(block, 512))
                {
                    continue;
                }

                int start = 24 + (int)(block.ReadU32LE(24) ?? 16);
                ParseIndexEntries(block, start, entries, seenIds);
            }
        }
    }

    private static byte[] ReadMftRecord(
        IRandomAccessDiskIO io,
        ulong mftBase,
        int recordSize,
        ulong index,
        ulong clusterSize = 4096)
    {
        ulong targetOff = mftBase + index * (ulong)recordSize;

        if (index >= 16)
        {
            byte[]? mftSelf = TryReadRawRecord(io, mftBase, recordSize);
            if (mftSelf != null)
            {
                (List<DataRun> Runs, ulong _)? mftRuns = FindNonResidentData(mftSelf, 0x80);
                if (mftRuns.HasValue)
                {
                    ulong? mapped = MapVirtualOffset(index * (ulong)recordSize, mftRuns.Value.Runs, clusterSize);
                    if (mapped.HasValue)
                    {
                        targetOff = mapped.Value;
                    }
                }
            }
        }

        byte[]? rec = TryReadRawRecord(io, targetOff, recordSize);
        if (rec == null)
        {
            throw new NtfsEngineException($"MFT レコード {index} の読み取りに失敗しました。");
        }

        return rec;
    }

    private static byte[]? TryReadRawRecord(IRandomAccessDiskIO io, ulong offset, int recordSize)
    {
        if (offset + (ulong)recordSize > io.TotalSizeBytes)
        {
            return null;
        }

        try
        {
            byte[] record = io.ReadBytes(offset, recordSize);
            if (record.ReadAscii(0, 4) != "FILE" || !ApplyUsaFixup(record, 512))
            {
                return null;
            }

            return record;
        }
        catch
        {
            return null;
        }
    }

    private static ulong? MapVirtualOffset(ulong virtualOffset, List<DataRun> runs, ulong clusterSize)
    {
        ulong cursor = 0;

        foreach (DataRun run in runs)
        {
            ulong runLen = run.ClusterCount * clusterSize;
            if (virtualOffset < cursor + runLen)
            {
                return run.Lcn * clusterSize + (virtualOffset - cursor);
            }

            cursor += runLen;
        }

        return null;
    }

    private static bool ApplyUsaFixup(byte[] block, int sectorSize)
    {
        ushort? usaOff = block.ReadU16LE(4);
        ushort? usaCount = block.ReadU16LE(6);

        if (!usaOff.HasValue || !usaCount.HasValue || usaCount.Value < 2)
        {
            return false;
        }

        if (usaOff.Value + usaCount.Value * 2 > block.Length)
        {
            return false;
        }

        ushort seqNum = block.ReadU16LE(usaOff.Value) ?? 0;
        int sectors = usaCount.Value - 1;

        for (int idx = 0; idx < sectors; idx++)
        {
            int endOfSec = (idx + 1) * sectorSize - 2;
            if (endOfSec + 2 > block.Length)
            {
                return false;
            }

            if (block.ReadU16LE(endOfSec) != seqNum)
            {
                return false;
            }

            ushort orig = block.ReadU16LE(usaOff.Value + (idx + 1) * 2) ?? 0;
            block.WriteU16LE(orig, endOfSec);
        }

        return true;
    }

    private static void StampUsaFixup(byte[] block, int sectorSize)
    {
        ushort? usaOff = block.ReadU16LE(4);
        ushort? usaCount = block.ReadU16LE(6);

        if (!usaOff.HasValue || !usaCount.HasValue || usaCount.Value < 2)
        {
            return;
        }

        const ushort seqNum = 1;
        block.WriteU16LE(seqNum, usaOff.Value);
        int sectors = usaCount.Value - 1;

        for (int idx = 0; idx < sectors; idx++)
        {
            int endOfSec = (idx + 1) * sectorSize - 2;
            if (endOfSec + 2 > block.Length)
            {
                break;
            }

            ushort orig = block.ReadU16LE(endOfSec) ?? 0;
            block.WriteU16LE(orig, usaOff.Value + (idx + 1) * 2);
            block.WriteU16LE(seqNum, endOfSec);
        }
    }

    private static byte[]? FindAttribute(byte[] record, uint targetType)
    {
        int off = record.ReadU16LE(0x14) ?? 0;

        while (off + 16 <= record.Length)
        {
            uint attrType = record.ReadU32LE(off) ?? 0xFFFF_FFFFu;
            if (attrType == 0xFFFF_FFFFu)
            {
                break;
            }

            int attrLen = (int)(record.ReadU32LE(off + 4) ?? 0);
            if (attrLen < 16 || off + attrLen > record.Length)
            {
                break;
            }

            bool nonResident = (record.ReadU8(off + 8) ?? 1) != 0;
            byte nameLen = record.ReadU8(off + 9) ?? 0;
            bool matchesName = (targetType != 0x80) || (nameLen == 0);

            if (attrType == targetType && !nonResident && matchesName)
            {
                int valLen = (int)(record.ReadU32LE(off + 16) ?? 0);
                int valOff = record.ReadU16LE(off + 20) ?? 0;
                if (off + valOff + valLen > off + attrLen)
                {
                    break;
                }

                byte[] payload = new byte[valLen];
                Buffer.BlockCopy(record, off + valOff, payload, 0, valLen);
                return payload;
            }

            off += attrLen;
        }

        return null;
    }

    private readonly record struct DataRun(ulong Lcn, ulong ClusterCount);

    private static (List<DataRun> Runs, ulong RealSize)? FindNonResidentData(byte[] record, uint targetType)
    {
        int off = record.ReadU16LE(0x14) ?? 0;

        while (off + 16 <= record.Length)
        {
            uint attrType = record.ReadU32LE(off) ?? 0xFFFF_FFFFu;
            if (attrType == 0xFFFF_FFFFu)
            {
                break;
            }

            int attrLen = (int)(record.ReadU32LE(off + 4) ?? 0);
            if (attrLen < 24 || off + attrLen > record.Length)
            {
                break;
            }

            bool nonResident = (record.ReadU8(off + 8) ?? 0) != 0;
            byte nameLen = record.ReadU8(off + 9) ?? 0;
            bool matchesName = (targetType != 0x80) || (nameLen == 0);

            if (attrType == targetType && nonResident && matchesName)
            {
                int runOff = record.ReadU16LE(off + 32) ?? 0;
                ulong realSize = record.ReadU64LE(off + 48) ?? 0;
                int runLen = attrLen - runOff;
                if (runLen <= 0 || off + runOff + runLen > record.Length)
                {
                    break;
                }

                ReadOnlySpan<byte> runSlice = record.AsSpan(off + runOff, runLen);
                return (DecodeRunlist(runSlice), realSize);
            }

            off += attrLen;
        }

        return null;
    }

    private static List<DataRun> DecodeRunlist(ReadOnlySpan<byte> bytes)
    {
        List<DataRun> runs = [];
        int pos = 0;
        long prevLcn = 0;

        while (pos < bytes.Length)
        {
            byte header = bytes[pos++];
            if (header == 0)
            {
                break;
            }

            int lenBytes = header & 0x0F;
            int offBytes = (header >> 4) & 0x0F;
            if (pos + lenBytes + offBytes > bytes.Length)
            {
                break;
            }

            ulong clusterCount = 0;
            for (int i = 0; i < lenBytes; i++)
            {
                clusterCount |= (ulong)bytes[pos + i] << (i * 8);
            }

            pos += lenBytes;
            if (offBytes == 0)
            {
                continue;
            }

            long delta = 0;
            for (int i = 0; i < offBytes; i++)
            {
                delta |= (long)bytes[pos + i] << (i * 8);
            }

            long signBit = 1L << (offBytes * 8 - 1);
            if ((delta & signBit) != 0)
            {
                delta -= signBit << 1;
            }

            pos += offBytes;
            prevLcn += delta;
            if (prevLcn >= 0 && clusterCount > 0)
            {
                runs.Add(new DataRun((ulong)prevLcn, clusterCount));
            }
        }

        return runs;
    }

    private static ulong CountUsedClusters(
        IRandomAccessDiskIO io,
        ulong mftBase,
        int recordSize,
        ulong clusterSize,
        ulong totalClusters)
    {
        byte[] bmpRec = ReadMftRecord(io, mftBase, recordSize, 6, clusterSize);
        byte[]? bitmapData = FindAttribute(bmpRec, 0x80);

        if (bitmapData == null)
        {
            (List<DataRun> Runs, ulong RealSize)? nonRes = FindNonResidentData(bmpRec, 0x80);
            if (!nonRes.HasValue)
            {
                return 0;
            }

            using MemoryStream ms = new();
            foreach (DataRun run in nonRes.Value.Runs)
            {
                int len = (int)Math.Min(run.ClusterCount * clusterSize, nonRes.Value.RealSize - (ulong)ms.Length);
                if (len <= 0)
                {
                    break;
                }

                byte[] chunk = io.ReadBytes(run.Lcn * clusterSize, len);
                ms.Write(chunk, 0, chunk.Length);
            }

            bitmapData = ms.ToArray();
        }

        ulong used = 0;
        int maxBytes = Math.Min(bitmapData.Length, (int)((totalClusters + 7) / 8));

        for (int idx = 0; idx < maxBytes; idx++)
        {
            byte val = bitmapData[idx];
            if (idx == maxBytes - 1 && (totalClusters % 8) != 0)
            {
                int validBits = (int)(totalClusters % 8);
                byte mask = (byte)((1 << validBits) - 1);
                used += (ulong)BitOperations.PopCount((uint)(val & mask));
            }
            else
            {
                used += (ulong)BitOperations.PopCount(val);
            }
        }

        return used;
    }

    private static void ParseIndexEntries(
        byte[] buffer,
        int startAt,
        List<PreviewFileEntry> entries,
        HashSet<string> seenIds)
    {
        int pos = startAt;

        while (pos + 16 <= buffer.Length)
        {
            ulong mftRef = (buffer.ReadU64LE(pos) ?? 0) & 0x0000_FFFF_FFFF_FFFFul;
            int entryLen = buffer.ReadU16LE(pos + 8) ?? 0;
            int keyLen = buffer.ReadU16LE(pos + 10) ?? 0;
            uint flags = buffer.ReadU32LE(pos + 12) ?? 0;

            if ((flags & 0x02) != 0 || entryLen < 16 || pos + entryLen > buffer.Length)
            {
                break;
            }

            TryAddIndexEntry(buffer, pos, keyLen, mftRef, entries, seenIds);
            pos += entryLen;
        }
    }

    private static void TryAddIndexEntry(
        byte[] buffer,
        int pos,
        int keyLen,
        ulong mftRef,
        List<PreviewFileEntry> entries,
        HashSet<string> seenIds)
    {
        if (keyLen < 66 || pos + 16 + keyLen > buffer.Length)
        {
            return;
        }

        int keyOff = pos + 16;
        ulong allocOrReal = buffer.ReadU64LE(keyOff + 48) ?? 0;
        uint fileAttrs = buffer.ReadU32LE(keyOff + 56) ?? 0;
        int nameChars = buffer.ReadU8(keyOff + 64) ?? 0;
        byte ns = buffer.ReadU8(keyOff + 65) ?? 0;

        if (ns == 2 || nameChars <= 0 || keyOff + 66 + nameChars * 2 > buffer.Length)
        {
            return;
        }

        string name = DecodeUtf16Le(buffer.AsSpan(keyOff + 66, nameChars * 2));
        if (string.IsNullOrEmpty(name) || name.StartsWith('$') || name == ".")
        {
            return;
        }

        string key = $"{mftRef}-{name}";
        if (!seenIds.Add(key))
        {
            return;
        }

        bool isDir = (fileAttrs & 0x1000_0000u) != 0 || (fileAttrs & 0x0010u) != 0;
        entries.Add(new PreviewFileEntry
        {
            Id = key,
            Name = name,
            IsDirectory = isDir,
            SizeBytes = allocOrReal,
            InodeOrRecord = mftRef
        });
    }

    private static byte[] BuildInitialBitmap(
        ulong bitmapClusters,
        ulong clusterSize,
        ulong totalClusters,
        ulong mftLcn,
        ulong mftClusters,
        ulong upcaseLcn,
        ulong upcaseClusters,
        ulong attrDefLcn,
        ulong attrDefClusters,
        ulong secureLcn,
        ulong secureClusters,
        ulong logLcn,
        ulong logClusters,
        ulong bitmapLcn,
        ulong mirrLcn)
    {
        byte[] bitmapData = new byte[bitmapClusters * clusterSize];
        MarkClusterRange(bitmapData, 0, 2);
        MarkClusterRange(bitmapData, mftLcn, mftClusters);
        MarkClusterRange(bitmapData, upcaseLcn, upcaseClusters);
        MarkClusterRange(bitmapData, attrDefLcn, attrDefClusters);
        MarkClusterRange(bitmapData, secureLcn, secureClusters);
        MarkClusterRange(bitmapData, logLcn, logClusters);
        MarkClusterRange(bitmapData, bitmapLcn, bitmapClusters);
        MarkClusterRange(bitmapData, mirrLcn, 1);

        int totalBitmapBits = bitmapData.Length * 8;
        for (int bit = (int)totalClusters; bit < totalBitmapBits; bit++)
        {
            SetBitmapBit(bitmapData, bit);
        }

        return bitmapData;
    }

    private static byte[] BuildInitialMft(
        ulong mftClusters,
        ulong clusterSize,
        string label,
        ulong mftLcn,
        ulong mirrLcn,
        ulong logLcn,
        ulong logClusters,
        ulong attrDefLcn,
        ulong attrDefClusters,
        ulong attrDefBytes,
        ulong bitmapLcn,
        ulong bitmapClusters,
        ulong bitmapBytesNeeded,
        ulong upcaseLcn,
        ulong upcaseClusters,
        ulong upcaseBytes)
    {
        byte[] mftData = new byte[mftClusters * clusterSize];
        ulong now = WindowsFileTime(DateTime.UtcNow);

        byte[][] records =
        [
            BuildNonResidentRec(0, "$MFT", now, mftLcn, mftClusters, mftClusters * clusterSize),
            BuildNonResidentRec(1, "$MFTMirr", now, mirrLcn, 1, clusterSize),
            BuildNonResidentRec(2, "$LogFile", now, logLcn, logClusters, logClusters * clusterSize),
            BuildVolumeRecord(now, label),
            BuildNonResidentRec(4, "$AttrDef", now, attrDefLcn, attrDefClusters, attrDefBytes),
            BuildRootDirRecord(now),
            BuildNonResidentRec(6, "$Bitmap", now, bitmapLcn, bitmapClusters, bitmapBytesNeeded),
            BuildNonResidentRec(7, "$Boot", now, 0, 2, 2 * clusterSize),
            BuildSimpleMetaRec(8, "$BadClus", now, MftEntryKind.FileEntry),
            BuildSimpleMetaRec(9, "$Secure", now, MftEntryKind.FileEntry),
            BuildNonResidentRec(10, "$UpCase", now, upcaseLcn, upcaseClusters, upcaseBytes),
            BuildSimpleMetaRec(11, "$Extend", now, MftEntryKind.DirectoryEntry)
        ];

        for (int idx = 0; idx < records.Length; idx++)
        {
            mftData.WriteBytes(records[idx], idx * MftRecordBytes);
        }

        for (int idx = 12; idx < 16; idx++)
        {
            byte[] res = BuildSimpleMetaRec((ulong)idx, $"$Res{idx}", now, MftEntryKind.FileEntry);
            mftData.WriteBytes(res, idx * MftRecordBytes);
        }

        return mftData;
    }

    private static byte[] BuildBootSector(
        ushort bps,
        byte spc,
        ulong bpbSectors,
        ulong mftLcn,
        ulong mirrLcn,
        ulong serial)
    {
        byte[] boot = new byte[512];
        boot.WriteBytes([0xEB, 0x52, 0x90], 0x00);
        boot.WriteBytes(Encoding.ASCII.GetBytes(OemSignature), 0x03);
        boot.WriteU16LE(bps, 0x0B);
        boot.WriteU8(spc, 0x0D);
        boot.WriteU16LE(0, 0x0E);
        boot.WriteU8(0xF8, 0x15);
        boot.WriteU16LE(63, 0x18);
        boot.WriteU16LE(255, 0x1A);
        boot.WriteU32LE(0x0080_0080u, 0x24);
        boot.WriteU64LE(bpbSectors, 0x28);
        boot.WriteU64LE(mftLcn, 0x30);
        boot.WriteU64LE(mirrLcn, 0x38);
        boot.WriteU8(0xF6, 0x40);
        boot.WriteU8(1, 0x44);
        boot.WriteU64LE(serial, 0x48);
        boot.WriteU8(0x55, 0x1FE);
        boot.WriteU8(0xAA, 0x1FF);
        return boot;
    }

    private static byte[] BuildBaseRecord(ulong index, ushort flags)
    {
        byte[] rec = new byte[MftRecordBytes];
        rec.WriteBytes("FILE"u8, 0x00);
        rec.WriteU16LE(0x0030, 0x04);
        rec.WriteU16LE(0x0003, 0x06);
        rec.WriteU16LE(1, 0x10);
        rec.WriteU16LE(1, 0x12);
        rec.WriteU16LE(0x0038, 0x14);
        rec.WriteU16LE(flags, 0x16);
        rec.WriteU32LE((uint)MftRecordBytes, 0x1C);
        rec.WriteU32LE((uint)index, 0x2C);
        return rec;
    }

    private static void AppendStdInfo(byte[] rec, ref int offset, ulong nowTime, uint attrs)
    {
        byte[] payload = new byte[48];
        payload.WriteU64LE(nowTime, 0);
        payload.WriteU64LE(nowTime, 8);
        payload.WriteU64LE(nowTime, 16);
        payload.WriteU64LE(nowTime, 24);
        payload.WriteU32LE(attrs, 32);
        AppendResidentAttr(rec, ref offset, 0x10, null, payload);
    }

    private static void AppendFileName(byte[] rec, ref int offset, ulong parentIdx, ulong nowTime, string name, uint attrs)
    {
        byte[] nameUtf16 = Encoding.Unicode.GetBytes(name);
        byte[] payload = new byte[66 + nameUtf16.Length];
        payload.WriteU64LE((1ul << 48) | parentIdx, 0);
        payload.WriteU64LE(nowTime, 8);
        payload.WriteU64LE(nowTime, 16);
        payload.WriteU64LE(nowTime, 24);
        payload.WriteU64LE(nowTime, 32);
        payload.WriteU32LE(attrs, 56);
        payload.WriteU8((byte)name.Length, 64);
        payload.WriteU8(3, 65);
        payload.WriteBytes(nameUtf16, 66);
        AppendResidentAttr(rec, ref offset, 0x30, null, payload);
    }

    private static void AppendResidentAttr(byte[] rec, ref int offset, uint type, string? name, byte[] payload)
    {
        byte[] nameBytes = string.IsNullOrEmpty(name) ? [] : Encoding.Unicode.GetBytes(name);
        byte nameChars = (byte)(nameBytes.Length / 2);
        const int alignedNameOff = 24;
        int valOff = ((alignedNameOff + nameBytes.Length) + 7) & ~7;
        int totalLen = ((valOff + payload.Length) + 7) & ~7;

        rec.WriteU32LE(type, offset);
        rec.WriteU32LE((uint)totalLen, offset + 4);
        rec.WriteU8(0, offset + 8);
        rec.WriteU8(nameChars, offset + 9);
        rec.WriteU16LE(alignedNameOff, offset + 10);
        rec.WriteU32LE((uint)payload.Length, offset + 16);
        rec.WriteU16LE((ushort)valOff, offset + 20);

        if (nameBytes.Length > 0)
        {
            rec.WriteBytes(nameBytes, offset + alignedNameOff);
        }

        if (payload.Length > 0)
        {
            rec.WriteBytes(payload, offset + valOff);
        }

        offset += totalLen;
    }

    private static void AppendNonResidentAttr(byte[] rec, ref int offset, uint type, ulong lcn, ulong clusters, ulong realSize)
    {
        byte[] runBytes = EncodeSingleRun(lcn, clusters);
        const int runOff = 64;
        int totalLen = ((runOff + runBytes.Length) + 7) & ~7;

        rec.WriteU32LE(type, offset);
        rec.WriteU32LE((uint)totalLen, offset + 4);
        rec.WriteU8(1, offset + 8);
        rec.WriteU64LE(clusters - 1, offset + 24);
        rec.WriteU16LE(runOff, offset + 32);
        rec.WriteU64LE(clusters * 4096, offset + 40);
        rec.WriteU64LE(realSize, offset + 48);
        rec.WriteU64LE(realSize, offset + 56);
        rec.WriteBytes(runBytes, offset + runOff);
        offset += totalLen;
    }

    private static void FinishRecord(byte[] rec, int offset)
    {
        rec.WriteU32LE(0xFFFF_FFFFu, offset);
        rec.WriteU32LE((uint)(offset + 8), 0x18);
        StampUsaFixup(rec, 512);
    }

    private static byte[] BuildNonResidentRec(ulong index, string name, ulong nowTime, ulong lcn, ulong clusters, ulong dataSize)
    {
        byte[] rec = BuildBaseRecord(index, 0x0001);
        int off = 0x38;
        AppendStdInfo(rec, ref off, nowTime, 0x06);
        AppendFileName(rec, ref off, 5, nowTime, name, 0x06);
        AppendNonResidentAttr(rec, ref off, 0x80, lcn, clusters, dataSize);
        FinishRecord(rec, off);
        return rec;
    }

    private static byte[] BuildVolumeRecord(ulong nowTime, string label)
    {
        byte[] rec = BuildBaseRecord(3, 0x0001);
        int off = 0x38;
        AppendStdInfo(rec, ref off, nowTime, 0x06);
        AppendFileName(rec, ref off, 5, nowTime, "$Volume", 0x06);
        AppendResidentAttr(rec, ref off, 0x60, null, Encoding.Unicode.GetBytes(label));

        byte[] volInfo = new byte[12];
        volInfo.WriteU8(3, 8);
        volInfo.WriteU8(1, 9);
        volInfo.WriteU16LE(0, 10);
        AppendResidentAttr(rec, ref off, 0x70, null, volInfo);

        FinishRecord(rec, off);
        return rec;
    }

    private static byte[] BuildRootDirRecord(ulong nowTime)
    {
        byte[] rec = BuildBaseRecord(5, 0x0003);
        int off = 0x38;
        AppendStdInfo(rec, ref off, nowTime, 0x16);
        AppendFileName(rec, ref off, 5, nowTime, ".", 0x16);

        byte[] idxRoot = new byte[48];
        idxRoot.WriteU32LE(0x30, 0);
        idxRoot.WriteU32LE(1, 4);
        idxRoot.WriteU32LE(IndexBlockBytes, 8);
        idxRoot.WriteU8(1, 12);
        idxRoot.WriteU32LE(16, 16);
        idxRoot.WriteU32LE(32, 20);
        idxRoot.WriteU32LE(32, 24);
        idxRoot.WriteU16LE(16, 40);
        idxRoot.WriteU32LE(0x02, 44);
        AppendResidentAttr(rec, ref off, 0x90, "$I30", idxRoot);

        FinishRecord(rec, off);
        return rec;
    }

    private static byte[] BuildSimpleMetaRec(ulong index, string name, ulong nowTime, MftEntryKind kind)
    {
        bool isDir = kind == MftEntryKind.DirectoryEntry;
        byte[] rec = BuildBaseRecord(index, isDir ? (ushort)0x0003 : (ushort)0x0001);
        int off = 0x38;
        uint attrs = isDir ? 0x16u : 0x06u;
        AppendStdInfo(rec, ref off, nowTime, attrs);
        AppendFileName(rec, ref off, 5, nowTime, name, attrs);
        FinishRecord(rec, off);
        return rec;
    }

    private static byte[] EncodeSingleRun(ulong lcn, ulong clusters)
    {
        int lenBytes = MinUnsignedBytes(clusters);
        int offBytes = MinSignedPosBytes(lcn);
        List<byte> output = [(byte)((offBytes << 4) | lenBytes)];

        for (int i = 0; i < lenBytes; i++)
        {
            output.Add((byte)((clusters >> (i * 8)) & 0xFF));
        }

        for (int i = 0; i < offBytes; i++)
        {
            output.Add((byte)((lcn >> (i * 8)) & 0xFF));
        }

        output.Add(0x00);
        return [.. output];
    }

    private static int MinUnsignedBytes(ulong value)
    {
        int count = 1;
        ulong v = value >> 8;
        while (v > 0)
        {
            count++;
            v >>= 8;
        }

        return count;
    }

    private static int MinSignedPosBytes(ulong value)
    {
        int count = MinUnsignedBytes(value);
        byte topByte = (byte)((value >> ((count - 1) * 8)) & 0xFF);
        if ((topByte & 0x80) != 0)
        {
            count++;
        }

        return count;
    }

    private static byte[] BuildUpCaseTable()
    {
        byte[] data = new byte[65536 * 2];

        for (int code = 0; code < 65536; code++)
        {
            ushort upper = (ushort)code;
            if (code >= 0x61 && code <= 0x7A)
            {
                upper = (ushort)(code - 0x20);
            }

            data.WriteU16LE(upper, code * 2);
        }

        return data;
    }

    private static byte[] BuildAttrDefTable()
    {
        (string Name, uint Type, uint Flags, ulong Min, ulong Max)[] defs =
        [
            ("$STANDARD_INFORMATION", 0x10, 0x40, 48, 72),
            ("$ATTRIBUTE_LIST", 0x20, 0x80, 0, ulong.MaxValue),
            ("$FILE_NAME", 0x30, 0x42, 68, 578),
            ("$OBJECT_ID", 0x40, 0x40, 0, 256),
            ("$SECURITY_DESCRIPTOR", 0x50, 0x80, 0, ulong.MaxValue),
            ("$VOLUME_NAME", 0x60, 0x40, 2, 256),
            ("$VOLUME_INFORMATION", 0x70, 0x40, 12, 12),
            ("$DATA", 0x80, 0x00, 0, ulong.MaxValue),
            ("$INDEX_ROOT", 0x90, 0x40, 0, ulong.MaxValue),
            ("$INDEX_ALLOCATION", 0xA0, 0x80, 0, ulong.MaxValue),
            ("$BITMAP", 0xB0, 0x00, 0, ulong.MaxValue)
        ];

        byte[] table = new byte[4096];
        for (int idx = 0; idx < defs.Length; idx++)
        {
            int b = idx * 160;
            table.WriteBytes(Encoding.Unicode.GetBytes(defs[idx].Name), b);
            table.WriteU32LE(defs[idx].Type, b + 128);
            table.WriteU32LE(defs[idx].Flags, b + 140);
            table.WriteU64LE(defs[idx].Min, b + 144);
            table.WriteU64LE(defs[idx].Max, b + 152);
        }

        return table;
    }

    private static void MarkClusterRange(byte[] bitmap, ulong start, ulong count)
    {
        for (ulong idx = 0; idx < count; idx++)
        {
            SetBitmapBit(bitmap, (int)(start + idx));
        }
    }

    private static void SetBitmapBit(byte[] bitmap, int bit)
    {
        int byteIdx = bit / 8;
        int bitIdx = bit % 8;
        if (byteIdx >= 0 && byteIdx < bitmap.Length)
        {
            bitmap[byteIdx] |= (byte)(1 << bitIdx);
        }
    }

    private static ulong WindowsFileTime(DateTime utcDate)
    {
        return (ulong)utcDate.ToFileTimeUtc();
    }

    private static ulong GenerateRandomU64()
    {
        byte[] buf = RandomNumberGenerator.GetBytes(8);
        ulong val = BitConverter.ToUInt64(buf, 0);
        return val == 0 ? 1ul : val;
    }

    private static string DecodeUtf16Le(ReadOnlySpan<byte> data)
    {
        int len = 0;
        while (len + 1 < data.Length)
        {
            if (data[len] == 0 && data[len + 1] == 0)
            {
                break;
            }

            len += 2;
        }

        return Encoding.Unicode.GetString(data[..len]);
    }
}
