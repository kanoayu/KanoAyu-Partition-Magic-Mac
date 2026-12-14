using System.IO;
using System.Text;
using KanoAyuPartitionMagic.Models;

namespace KanoAyuPartitionMagic.Engine;

public sealed class ExtInspectionInfo
{
    public FilesystemKind Kind { get; init; }
    public uint BlockSize { get; init; }
    public ulong TotalBytes { get; init; }
    public ulong FreeBytes { get; init; }
    public ulong UsedBytes { get; init; }
    public string Label { get; init; } = string.Empty;
    public string UuidString { get; init; } = string.Empty;
    public bool HasJournal { get; init; }
}

public sealed class ExtEngineException : Exception
{
    public ExtEngineException(string message) : base(message) { }
}

public static class ExtFilesystemEngine
{
    public const ulong SuperblockOffset = 1024;
    public const ushort Magic = 0xEF53;

    private const uint BlockSize = 4096;
    private const uint BlocksPerGroup = 32768;
    private const uint InodesPerGroup = 2048;
    private const ushort InodeSize = 128;
    private const uint InodeTableBlocks = 64;

    public static ExtInspectionInfo? Inspect(IRandomAccessDiskIO io)
    {
        if (io.TotalSizeBytes < 2048)
        {
            return null;
        }

        byte[] sb = io.ReadBytes(SuperblockOffset, 1024);
        if (sb.ReadU16LE(0x38) != Magic)
        {
            return null;
        }

        uint? inodesCount = sb.ReadU32LE(0x00);
        uint? blocksLo = sb.ReadU32LE(0x04);
        uint? freeBlocksLo = sb.ReadU32LE(0x0C);
        uint? logBlockSize = sb.ReadU32LE(0x18);

        if (!inodesCount.HasValue || !blocksLo.HasValue || !freeBlocksLo.HasValue || !logBlockSize.HasValue
            || inodesCount.Value == 0 || blocksLo.Value == 0 || logBlockSize.Value > 6)
        {
            return null;
        }

        uint bSize = 1024u << (int)logBlockSize.Value;
        uint compat = sb.ReadU32LE(0x5C) ?? 0;
        uint incompat = sb.ReadU32LE(0x60) ?? 0;
        uint roCompat = sb.ReadU32LE(0x64) ?? 0;
        bool is64Bit = (incompat & 0x0080u) != 0;

        ulong blocksHi = is64Bit ? (sb.ReadU32LE(0x150) ?? 0) : 0ul;
        ulong freeHi = is64Bit ? (sb.ReadU32LE(0x158) ?? 0) : 0ul;
        ulong totalBlocks = (blocksHi << 32) | blocksLo.Value;
        ulong freeBlocks = Math.Min(totalBlocks, (freeHi << 32) | freeBlocksLo.Value);

        bool hasJournal = (compat & 0x0004u) != 0;
        bool hasExtents = (incompat & 0x0040u) != 0 || (roCompat & 0x0008u) != 0;

        FilesystemKind kind = (hasExtents || is64Bit)
            ? FilesystemKind.Ext4
            : (hasJournal ? FilesystemKind.Ext3 : FilesystemKind.Ext2);

        ulong totalBytes = totalBlocks * bSize;
        ulong freeBytes = freeBlocks * bSize;
        ulong usedBytes = totalBytes >= freeBytes ? (totalBytes - freeBytes) : 0;
        string label = sb.ReadAscii(0x78, 16);
        string uuidStr = FormatRawUuid(sb.AsSpan(0x68, 16));

        return new ExtInspectionInfo
        {
            Kind = kind,
            BlockSize = bSize,
            TotalBytes = totalBytes,
            FreeBytes = freeBytes,
            UsedBytes = usedBytes,
            Label = label,
            UuidString = uuidStr,
            HasJournal = hasJournal
        };
    }

    public static void FormatExt3(IRandomAccessDiskIO io, string label)
    {
        if (io.TotalSizeBytes < 16ul * 1024 * 1024)
        {
            throw new ExtEngineException("EXT3 フォーマットには最低 16 MiB 以上のパーティション容量が必要です。");
        }

        uint totalBlocks = (uint)Math.Min(io.TotalSizeBytes / BlockSize, uint.MaxValue);
        uint remainder = totalBlocks % BlocksPerGroup;
        if (remainder > 0 && remainder < 200)
        {
            totalBlocks -= remainder;
        }

        uint groupCount = (totalBlocks + BlocksPerGroup - 1) / BlocksPerGroup;
        uint gdtBlocks = (groupCount * 32 + BlockSize - 1) / BlockSize;
        uint totalInodes = groupCount * InodesPerGroup;
        uint journalBlocks = totalBlocks >= 65536 ? 4096u : 1024u;
        uint journalNeed = journalBlocks
            + (journalBlocks > 12 ? 1u : 0u)
            + (journalBlocks > 1036 ? 1u : 0u);

        io.WriteBytes(0, new byte[BlockSize]);

        byte[] fsUuid = Guid.NewGuid().ToByteArray();
        byte[] journalUuid = Guid.NewGuid().ToByteArray();
        uint nowSec = (uint)Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        byte[] gdtData = new byte[gdtBlocks * BlockSize];
        uint totalFreeBlocks = 0;
        uint totalFreeInodes = 0;
        List<uint> journalAllocated = [];
        uint rootDataBlk = 0;
        uint lostDataBlk = 0;
        uint rootInodeTableBlk = 0;

        for (uint group = 0; group < groupCount; group++)
        {
            uint groupStart = group * BlocksPerGroup;
            uint blocksInGroup = Math.Min(BlocksPerGroup, totalBlocks - groupStart);
            uint metaPrefix = IsSparseGroup(group) ? (1 + gdtBlocks) : 0;

            uint blockBitmapBlk = groupStart + metaPrefix;
            uint inodeBitmapBlk = blockBitmapBlk + 1;
            uint inodeTableBlk = inodeBitmapBlk + 1;

            if (group == 0)
            {
                rootInodeTableBlk = inodeTableBlk;
            }

            int usedRelBlocks = (int)(metaPrefix + 2 + InodeTableBlocks);
            byte[] blockBitmap = new byte[BlockSize];

            for (int rel = 0; rel < usedRelBlocks; rel++)
            {
                SetBit(blockBitmap, rel);
            }

            for (int rel = (int)blocksInGroup; rel < (int)BlocksPerGroup; rel++)
            {
                SetBit(blockBitmap, rel);
            }

            int usedInodes = 0;
            byte[] inodeBitmap = new byte[BlockSize];
            for (int rel = (int)InodesPerGroup; rel < (int)(BlockSize * 8); rel++)
            {
                SetBit(inodeBitmap, rel);
            }

            io.WriteBytes((ulong)inodeTableBlk * BlockSize, new byte[InodeTableBlocks * BlockSize]);

            ushort usedDirs = 0;
            if (group == 0)
            {
                rootDataBlk = groupStart + (uint)usedRelBlocks;
                SetBit(blockBitmap, usedRelBlocks++);

                lostDataBlk = groupStart + (uint)usedRelBlocks;
                SetBit(blockBitmap, usedRelBlocks++);

                for (int inoIdx = 0; inoIdx < 11; inoIdx++)
                {
                    SetBit(inodeBitmap, inoIdx);
                }

                usedInodes = 11;
                usedDirs = 2;

                for (uint j = 0; j < journalNeed; j++)
                {
                    uint absBlk = groupStart + (uint)usedRelBlocks;
                    SetBit(blockBitmap, usedRelBlocks++);
                    journalAllocated.Add(absBlk);
                }
            }

            io.WriteBytes((ulong)blockBitmapBlk * BlockSize, blockBitmap);
            io.WriteBytes((ulong)inodeBitmapBlk * BlockSize, inodeBitmap);

            uint freeBlocksInGrp = blocksInGroup - (uint)usedRelBlocks;
            uint freeInodesInGrp = InodesPerGroup - (uint)usedInodes;
            totalFreeBlocks += freeBlocksInGrp;
            totalFreeInodes += freeInodesInGrp;

            int gdOff = (int)group * 32;
            gdtData.WriteU32LE(blockBitmapBlk, gdOff + 0);
            gdtData.WriteU32LE(inodeBitmapBlk, gdOff + 4);
            gdtData.WriteU32LE(inodeTableBlk, gdOff + 8);
            gdtData.WriteU16LE((ushort)freeBlocksInGrp, gdOff + 12);
            gdtData.WriteU16LE((ushort)freeInodesInGrp, gdOff + 14);
            gdtData.WriteU16LE(usedDirs, gdOff + 16);
        }

        WriteRootDirs(io, rootDataBlk, lostDataBlk);
        WriteJournalAndInodes(io, journalAllocated, journalBlocks, journalUuid, nowSec, rootInodeTableBlk, rootDataBlk, lostDataBlk);

        byte[] sbData = BuildSuperblock(totalInodes, totalBlocks, totalFreeBlocks, totalFreeInodes, nowSec, fsUuid, journalUuid, label);
        WriteSuperblockCopies(io, groupCount, sbData, gdtData);
        io.Flush();
    }

    public static void UpdateLabel(IRandomAccessDiskIO io, string label)
    {
        ExtInspectionInfo? info = Inspect(io);
        if (info == null)
        {
            throw new ExtEngineException("有効な EXT2 / EXT3 / EXT4 ファイルシステムではありません。");
        }

        byte[] sb0 = io.ReadBytes(SuperblockOffset, 1024);
        uint blocksLo = sb0.ReadU32LE(0x04) ?? 0;
        uint blocksPerGrp = sb0.ReadU32LE(0x20) ?? BlocksPerGroup;
        uint groupCount = blocksPerGrp > 0 ? (blocksLo + blocksPerGrp - 1) / blocksPerGrp : 1;
        byte[] labelBytes = EncodeLabel(label, 16);

        for (uint group = 0; group < groupCount; group++)
        {
            if (!IsSparseGroup(group))
            {
                continue;
            }

            ulong sbOff = group == 0
                ? SuperblockOffset
                : (ulong)group * blocksPerGrp * info.BlockSize;

            if (sbOff + 1024 > io.TotalSizeBytes)
            {
                break;
            }

            byte[] sb = io.ReadBytes(sbOff, 1024);
            if (sb.ReadU16LE(0x38) != Magic)
            {
                continue;
            }

            sb.WriteBytes(labelBytes, 0x78);
            io.WriteBytes(sbOff, sb);
        }

        io.Flush();
    }

    public static List<PreviewFileEntry> ListDirectory(IRandomAccessDiskIO io, uint inodeNum = 2)
    {
        ExtInspectionInfo? info = Inspect(io);
        if (info == null)
        {
            throw new ExtEngineException("有効な EXT2 / EXT3 / EXT4 ファイルシステムではありません。");
        }

        byte[] inodeData = ReadInode(io, info, inodeNum);
        byte[] rawDir = ReadInodeData(io, info, inodeData, 512 * 1024);

        List<PreviewFileEntry> entries = [];
        int pos = 0;

        while (pos + 8 <= rawDir.Length)
        {
            uint childInode = rawDir.ReadU32LE(pos) ?? 0;
            int recLen = rawDir.ReadU16LE(pos + 4) ?? 0;
            int nameLen = rawDir.ReadU8(pos + 6) ?? 0;
            byte fileType = rawDir.ReadU8(pos + 7) ?? 0;

            if (recLen < 8 || pos + recLen > rawDir.Length)
            {
                break;
            }

            if (childInode > 0 && nameLen > 0 && pos + 8 + nameLen <= rawDir.Length)
            {
                string name = Encoding.UTF8.GetString(rawDir, pos + 8, nameLen);
                if (!string.IsNullOrEmpty(name) && name != "." && name != "..")
                {
                    ulong childSize = TryReadInodeSize(io, info, childInode);
                    entries.Add(new PreviewFileEntry
                    {
                        Id = $"ext-{childInode}-{name}",
                        Name = name,
                        IsDirectory = fileType == 2,
                        SizeBytes = childSize,
                        InodeOrRecord = childInode
                    });
                }
            }

            pos += recLen;
        }

        return entries;
    }

    public static byte[] ReadFile(IRandomAccessDiskIO io, uint inodeNum, int maxBytes = 16 * 1024 * 1024)
    {
        ExtInspectionInfo? info = Inspect(io);
        if (info == null)
        {
            throw new ExtEngineException("有効な EXT2 / EXT3 / EXT4 ファイルシステムではありません。");
        }

        byte[] inode = ReadInode(io, info, inodeNum);
        return ReadInodeData(io, info, inode, maxBytes);
    }

    public static void ExportFile(IRandomAccessDiskIO io, uint inodeNum, string destPath)
    {
        byte[] data = ReadFile(io, inodeNum, 128 * 1024 * 1024);
        File.WriteAllBytes(destPath, data);
    }

    private static void WriteSuperblockCopies(IRandomAccessDiskIO io, uint groupCount, byte[] sbData, byte[] gdtData)
    {
        for (uint group = 0; group < groupCount; group++)
        {
            if (!IsSparseGroup(group))
            {
                continue;
            }

            byte[] groupSb = (byte[])sbData.Clone();
            groupSb.WriteU16LE((ushort)group, 0x5A);

            ulong sbOff = group == 0
                ? SuperblockOffset
                : (ulong)group * BlocksPerGroup * BlockSize;

            io.WriteBytes(sbOff, groupSb);

            ulong gdtOff = ((ulong)group * BlocksPerGroup + 1) * BlockSize;
            io.WriteBytes(gdtOff, gdtData);
        }
    }

    private static void WriteRootDirs(IRandomAccessDiskIO io, uint rootBlk, uint lostBlk)
    {
        byte[] rootDir = new byte[BlockSize];
        WriteDirEntry(rootDir, 0, 2, 12, 2, ".");
        WriteDirEntry(rootDir, 12, 2, 12, 2, "..");
        WriteDirEntry(rootDir, 24, 11, (ushort)(BlockSize - 24), 2, "lost+found");
        io.WriteBytes((ulong)rootBlk * BlockSize, rootDir);

        byte[] lostDir = new byte[BlockSize];
        WriteDirEntry(lostDir, 0, 11, 12, 2, ".");
        WriteDirEntry(lostDir, 12, 2, (ushort)(BlockSize - 12), 2, "..");
        io.WriteBytes((ulong)lostBlk * BlockSize, lostDir);
    }

    private static void WriteJournalAndInodes(
        IRandomAccessDiskIO io,
        List<uint> allocatedBlocks,
        uint dataBlockCount,
        byte[] journalUuid,
        uint nowSec,
        uint inodeTableBlk,
        uint rootDataBlk,
        uint lostDataBlk)
    {
        int dataCount = (int)dataBlockCount;
        List<uint> dataBlocks = allocatedBlocks.GetRange(0, Math.Min(dataCount, allocatedBlocks.Count));
        List<uint> extraBlocks = allocatedBlocks.Count > dataCount
            ? allocatedBlocks.GetRange(dataCount, allocatedBlocks.Count - dataCount)
            : [];

        byte[] jbd = new byte[BlockSize];
        jbd.WriteU32BE(0xC03B_3998u, 0);
        jbd.WriteU32BE(4u, 4);
        jbd.WriteU32BE(0u, 8);
        jbd.WriteU32BE(BlockSize, 12);
        jbd.WriteU32BE(dataBlockCount, 16);
        jbd.WriteU32BE(1u, 20);
        jbd.WriteU32BE(1u, 24);
        jbd.WriteU32BE(0u, 28);
        jbd.WriteBytes(journalUuid, 48);
        jbd.WriteU32BE(1u, 64);

        if (dataBlocks.Count > 0)
        {
            io.WriteBytes((ulong)dataBlocks[0] * BlockSize, jbd);
        }

        byte[] rootInode = BuildDirInode(BlockSize, 8, 3, rootDataBlk, nowSec);
        byte[] lostInode = BuildDirInode(BlockSize, 8, 2, lostDataBlk, nowSec);
        byte[] journalInode = BuildJournalInode(io, dataBlocks, extraBlocks, nowSec);

        ulong baseTableOff = (ulong)inodeTableBlk * BlockSize;
        io.WriteBytes(baseTableOff + 1ul * InodeSize, rootInode);
        io.WriteBytes(baseTableOff + 7ul * InodeSize, journalInode);
        io.WriteBytes(baseTableOff + 10ul * InodeSize, lostInode);
    }

    private static byte[] BuildDirInode(uint size, uint blocksCount512, ushort links, uint blockPtr, uint nowSec)
    {
        byte[] inode = new byte[InodeSize];
        inode.WriteU16LE(0x41ED, 0x00);
        inode.WriteU32LE(size, 0x04);
        inode.WriteU32LE(nowSec, 0x08);
        inode.WriteU32LE(nowSec, 0x0C);
        inode.WriteU32LE(nowSec, 0x10);
        inode.WriteU16LE(links, 0x1A);
        inode.WriteU32LE(blocksCount512, 0x1C);
        inode.WriteU32LE(blockPtr, 0x28);
        return inode;
    }

    private static byte[] BuildJournalInode(
        IRandomAccessDiskIO io,
        List<uint> dataBlocks,
        List<uint> extraBlocks,
        uint nowSec)
    {
        byte[] inode = new byte[InodeSize];
        uint byteSize = (uint)dataBlocks.Count * BlockSize;
        uint sectorCount = (uint)(dataBlocks.Count + extraBlocks.Count) * (BlockSize / 512);

        inode.WriteU16LE(0x8180, 0x00);
        inode.WriteU32LE(byteSize, 0x04);
        inode.WriteU32LE(nowSec, 0x08);
        inode.WriteU32LE(nowSec, 0x0C);
        inode.WriteU32LE(nowSec, 0x10);
        inode.WriteU16LE(1, 0x1A);
        inode.WriteU32LE(sectorCount, 0x1C);

        for (int idx = 0; idx < Math.Min(12, dataBlocks.Count); idx++)
        {
            inode.WriteU32LE(dataBlocks[idx], 0x28 + idx * 4);
        }

        int ptrsPerBlock = (int)(BlockSize / 4);
        int cursor = 12;
        int extraIdx = 0;

        if (cursor < dataBlocks.Count && extraIdx < extraBlocks.Count)
        {
            uint indBlk = extraBlocks[extraIdx++];
            inode.WriteU32LE(indBlk, 0x28 + 12 * 4);

            byte[] indData = new byte[BlockSize];
            int count = Math.Min(ptrsPerBlock, dataBlocks.Count - cursor);
            for (int slot = 0; slot < count; slot++)
            {
                indData.WriteU32LE(dataBlocks[cursor++], slot * 4);
            }

            io.WriteBytes((ulong)indBlk * BlockSize, indData);
        }

        if (cursor < dataBlocks.Count && extraIdx < extraBlocks.Count)
        {
            uint dindBlk = extraBlocks[extraIdx++];
            inode.WriteU32LE(dindBlk, 0x28 + 13 * 4);
            WriteDoubleIndirect(io, dindBlk, dataBlocks, extraBlocks, ref cursor, ref extraIdx, ptrsPerBlock);
        }

        return inode;
    }

    private static void WriteDoubleIndirect(
        IRandomAccessDiskIO io,
        uint dindBlk,
        List<uint> dataBlocks,
        List<uint> extraBlocks,
        ref int cursor,
        ref int extraIdx,
        int ptrsPerBlock)
    {
        byte[] dindData = new byte[BlockSize];
        int dindSlot = 0;

        while (cursor < dataBlocks.Count && extraIdx < extraBlocks.Count && dindSlot < ptrsPerBlock)
        {
            uint subIndBlk = extraBlocks[extraIdx++];
            dindData.WriteU32LE(subIndBlk, dindSlot++ * 4);

            byte[] subData = new byte[BlockSize];
            int count = Math.Min(ptrsPerBlock, dataBlocks.Count - cursor);
            for (int slot = 0; slot < count; slot++)
            {
                subData.WriteU32LE(dataBlocks[cursor++], slot * 4);
            }

            io.WriteBytes((ulong)subIndBlk * BlockSize, subData);
        }

        io.WriteBytes((ulong)dindBlk * BlockSize, dindData);
    }

    private static byte[] BuildSuperblock(
        uint totalInodes,
        uint totalBlocks,
        uint freeBlocks,
        uint freeInodes,
        uint nowSec,
        byte[] fsUuid,
        byte[] journalUuid,
        string label)
    {
        byte[] sb = new byte[1024];
        sb.WriteU32LE(totalInodes, 0x00);
        sb.WriteU32LE(totalBlocks, 0x04);
        sb.WriteU32LE(totalBlocks / 20, 0x08);
        sb.WriteU32LE(freeBlocks, 0x0C);
        sb.WriteU32LE(freeInodes, 0x10);
        sb.WriteU32LE(0, 0x14);
        sb.WriteU32LE(2, 0x18);
        sb.WriteU32LE(2, 0x1C);
        sb.WriteU32LE(BlocksPerGroup, 0x20);
        sb.WriteU32LE(BlocksPerGroup, 0x24);
        sb.WriteU32LE(InodesPerGroup, 0x28);
        sb.WriteU32LE(0, 0x2C);
        sb.WriteU32LE(nowSec, 0x30);
        sb.WriteU16LE(0, 0x34);
        sb.WriteU16LE(30, 0x36);
        sb.WriteU16LE(Magic, 0x38);
        sb.WriteU16LE(1, 0x3A);
        sb.WriteU16LE(1, 0x3C);
        sb.WriteU16LE(0, 0x3E);
        sb.WriteU32LE(nowSec, 0x40);
        sb.WriteU32LE(15_552_000, 0x44);
        sb.WriteU32LE(1, 0x4C);
        sb.WriteU32LE(11, 0x54);
        sb.WriteU16LE(InodeSize, 0x58);
        sb.WriteU16LE(0, 0x5A);
        sb.WriteU32LE(0x0004, 0x5C);
        sb.WriteU32LE(0x0002, 0x60);
        sb.WriteU32LE(0x0001, 0x64);
        sb.WriteBytes(fsUuid, 0x68);
        sb.WriteBytes(EncodeLabel(label, 16), 0x78);
        sb.WriteBytes(journalUuid, 0xD0);
        sb.WriteU32LE(8, 0xE0);
        return sb;
    }

    private static byte[] ReadInode(IRandomAccessDiskIO io, ExtInspectionInfo info, uint inodeNum)
    {
        byte[] sb = io.ReadBytes(SuperblockOffset, 1024);
        uint inodesPerGrp = sb.ReadU32LE(0x28) ?? InodesPerGroup;
        int iSize = sb.ReadU16LE(0x58) ?? InodeSize;

        if (inodeNum < 1 || inodesPerGrp == 0)
        {
            throw new ExtEngineException($"指定された inode ({inodeNum}) を読み取れませんでした。");
        }

        uint group = (inodeNum - 1) / inodesPerGrp;
        uint indexInGroup = (inodeNum - 1) % inodesPerGrp;

        ulong gdtBlock = info.BlockSize == 1024 ? 2ul : 1ul;
        ulong gdOffset = gdtBlock * info.BlockSize + group * 32ul;
        byte[] gd = io.ReadBytes(gdOffset, 32);
        uint? tableBlock = gd.ReadU32LE(8);
        if (!tableBlock.HasValue)
        {
            throw new ExtEngineException($"指定された inode ({inodeNum}) を読み取れませんでした。");
        }

        ulong inodeOff = (ulong)tableBlock.Value * info.BlockSize + (ulong)indexInGroup * (ulong)iSize;
        return io.ReadBytes(inodeOff, iSize);
    }

    private static ulong TryReadInodeSize(IRandomAccessDiskIO io, ExtInspectionInfo info, uint inodeNum)
    {
        try
        {
            byte[] data = ReadInode(io, info, inodeNum);
            ulong lo = data.ReadU32LE(0x04) ?? 0;
            ushort mode = data.ReadU16LE(0x00) ?? 0;
            bool isDir = (mode & 0xF000) == 0x4000;
            ulong hi = isDir ? 0ul : (data.ReadU32LE(0x6C) ?? 0);
            return (hi << 32) | lo;
        }
        catch
        {
            return 0;
        }
    }

    private static byte[] ReadInodeData(IRandomAccessDiskIO io, ExtInspectionInfo info, byte[] inode, int maxBytes)
    {
        ulong lo = inode.ReadU32LE(0x04) ?? 0;
        ushort mode = inode.ReadU16LE(0x00) ?? 0;
        bool isDir = (mode & 0xF000) == 0x4000;
        ulong hi = isDir ? 0ul : (inode.ReadU32LE(0x6C) ?? 0);
        int targetLen = (int)Math.Min((ulong)maxBytes, (hi << 32) | lo);
        uint flags = inode.ReadU32LE(0x20) ?? 0;

        if ((flags & 0x0008_0000u) != 0)
        {
            return ReadExtentData(io, info, inode, targetLen);
        }

        return ReadBlockPtrData(io, info, inode, targetLen);
    }

    private static byte[] ReadBlockPtrData(IRandomAccessDiskIO io, ExtInspectionInfo info, byte[] inode, int targetLen)
    {
        using MemoryStream ms = new(targetLen);
        int bSize = (int)info.BlockSize;

        for (int idx = 0; idx < 12 && ms.Length < targetLen; idx++)
        {
            uint blk = inode.ReadU32LE(0x28 + idx * 4) ?? 0;
            AppendBlock(io, ms, blk, bSize, targetLen);
        }

        if (ms.Length < targetLen)
        {
            uint indBlk = inode.ReadU32LE(0x28 + 12 * 4) ?? 0;
            if (indBlk != 0)
            {
                byte[] indData = io.ReadBytes((ulong)indBlk * (ulong)bSize, bSize);
                for (int pos = 0; pos < bSize && ms.Length < targetLen; pos += 4)
                {
                    uint blk = indData.ReadU32LE(pos) ?? 0;
                    if (blk != 0)
                    {
                        AppendBlock(io, ms, blk, bSize, targetLen);
                    }
                }
            }
        }

        return ms.ToArray();
    }

    private static void AppendBlock(IRandomAccessDiskIO io, MemoryStream ms, uint blk, int bSize, int targetLen)
    {
        int need = Math.Min(bSize, targetLen - (int)ms.Length);
        if (blk == 0)
        {
            ms.Write(new byte[need], 0, need);
            return;
        }

        byte[] chunk = io.ReadBytes((ulong)blk * (ulong)bSize, bSize);
        ms.Write(chunk, 0, need);
    }

    private static byte[] ReadExtentData(IRandomAccessDiskIO io, ExtInspectionInfo info, byte[] inode, int targetLen)
    {
        if (inode.Length < 0x64)
        {
            return [];
        }

        byte[] blockArea = new byte[0x3C];
        Buffer.BlockCopy(inode, 0x28, blockArea, 0, 0x3C);

        using MemoryStream ms = new(targetLen);
        ReadExtentNode(io, info, blockArea, ms, targetLen);
        return ms.ToArray();
    }

    private static void ReadExtentNode(
        IRandomAccessDiskIO io,
        ExtInspectionInfo info,
        byte[] node,
        MemoryStream ms,
        int targetLen)
    {
        if (node.ReadU16LE(0) != 0xF30A)
        {
            return;
        }

        int entries = node.ReadU16LE(2) ?? 0;
        ushort depth = node.ReadU16LE(6) ?? 0;
        int bSize = (int)info.BlockSize;

        if (depth > 0)
        {
            for (int idx = 0; idx < entries && ms.Length < targetLen; idx++)
            {
                int off = 12 + idx * 12;
                if (off + 12 > node.Length)
                {
                    break;
                }

                ulong leafLo = node.ReadU32LE(off + 4) ?? 0;
                ulong leafHi = node.ReadU16LE(off + 8) ?? 0;
                ulong leafBlk = (leafHi << 32) | leafLo;
                byte[] child = io.ReadBytes(leafBlk * (ulong)bSize, bSize);
                ReadExtentNode(io, info, child, ms, targetLen);
            }

            return;
        }

        for (int idx = 0; idx < entries && ms.Length < targetLen; idx++)
        {
            int off = 12 + idx * 12;
            if (off + 12 > node.Length)
            {
                break;
            }

            int len = (node.ReadU16LE(off + 4) ?? 0) & 0x7FFF;
            ulong startHi = node.ReadU16LE(off + 6) ?? 0;
            ulong startLo = node.ReadU32LE(off + 8) ?? 0;
            ulong physStart = (startHi << 32) | startLo;

            for (int step = 0; step < len && ms.Length < targetLen; step++)
            {
                byte[] chunk = io.ReadBytes((physStart + (ulong)step) * (ulong)bSize, bSize);
                int need = Math.Min(chunk.Length, targetLen - (int)ms.Length);
                ms.Write(chunk, 0, need);
            }
        }
    }

    private static void WriteDirEntry(byte[] data, int offset, uint inode, ushort recLen, byte fileType, string name)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        data.WriteU32LE(inode, offset);
        data.WriteU16LE(recLen, offset + 4);
        data.WriteU8((byte)nameBytes.Length, offset + 6);
        data.WriteU8(fileType, offset + 7);
        data.WriteBytes(nameBytes, offset + 8);
    }

    private static bool IsSparseGroup(uint group)
    {
        if (group == 0 || group == 1)
        {
            return true;
        }

        return IsPower(group, 3) || IsPower(group, 5) || IsPower(group, 7);
    }

    private static bool IsPower(uint value, uint radix)
    {
        uint cur = radix;
        while (cur < value)
        {
            cur *= radix;
        }

        return cur == value;
    }

    private static void SetBit(byte[] bitmap, int index)
    {
        int byteIdx = index / 8;
        int bitIdx = index % 8;
        if (byteIdx >= 0 && byteIdx < bitmap.Length)
        {
            bitmap[byteIdx] |= (byte)(1 << bitIdx);
        }
    }

    private static byte[] EncodeLabel(string label, int maxBytes)
    {
        byte[] output = new byte[maxBytes];
        byte[] bytes = Encoding.UTF8.GetBytes(label);
        int len = Math.Min(bytes.Length, maxBytes);
        Buffer.BlockCopy(bytes, 0, output, 0, len);
        return output;
    }

    private static string FormatRawUuid(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 16)
        {
            return GptGuid.ZeroGuid;
        }

        return $"{Convert.ToHexString(bytes[0..4])}-{Convert.ToHexString(bytes[4..6])}-"
            + $"{Convert.ToHexString(bytes[6..8])}-{Convert.ToHexString(bytes[8..10])}-"
            + $"{Convert.ToHexString(bytes[10..16])}";
    }
}
