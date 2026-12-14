using System.Text;
using KanoAyuPartitionMagic.Models;

namespace KanoAyuPartitionMagic.Engine;

public sealed class RawPartitionRecord
{
    public string TypeGuid { get; init; } = GptGuid.MsBasicData;
    public string PartGuid { get; init; } = Guid.NewGuid().ToString("D").ToUpperInvariant();
    public ulong StartLBA { get; init; }
    public ulong EndLBA { get; init; }
    public ulong Attributes { get; init; }
    public string Name { get; init; } = string.Empty;
    public byte MbrTypeCode { get; init; }
    public bool IsBootable { get; init; }
}

public sealed class GptHeaderInfo
{
    public string DiskGuid { get; init; } = GptGuid.ZeroGuid;
    public ulong MyLBA { get; init; }
    public ulong AlternateLBA { get; init; }
    public ulong FirstUsableLBA { get; init; }
    public ulong LastUsableLBA { get; init; }
    public uint EntryCount { get; init; }
    public uint EntrySize { get; init; }
    public ulong EntryStartLBA { get; init; }
}

public sealed class ParsedPartitionTable
{
    public TableScheme Scheme { get; init; }
    public GptHeaderInfo? GptHeader { get; init; }
    public uint MbrSignature { get; init; }
    public List<RawPartitionRecord> Records { get; init; } = [];
    public string? CorruptionNote { get; init; }
}

public sealed class PartitionTableException : Exception
{
    public PartitionTableException(string message) : base(message) { }
}

public static class PartitionTableEngine
{
    public const string GptSignature = "EFI PART";
    public const uint StandardGptEntries = 128;
    public const uint StandardGptEntrySize = 128;

    public static ParsedPartitionTable ReadTable(IRandomAccessDiskIO io)
    {
        ulong blockSize = io.LogicalBlockSize;
        ulong totalLBAs = io.TotalSizeBytes / blockSize;

        if (totalLBAs < 68)
        {
            return new ParsedPartitionTable { Scheme = TableScheme.Uninitialized };
        }

        (GptHeaderInfo Header, List<RawPartitionRecord> Records)? primaryGpt = ReadGptAt(io, 1);
        if (primaryGpt.HasValue)
        {
            return new ParsedPartitionTable
            {
                Scheme = TableScheme.Gpt,
                GptHeader = primaryGpt.Value.Header,
                Records = primaryGpt.Value.Records
            };
        }

        byte[] mbrData = io.ReadBytes(0, (int)blockSize);
        if (mbrData.ReadU8(0x1FE) != 0x55 || mbrData.ReadU8(0x1FF) != 0xAA)
        {
            if (ReadGptAt(io, totalLBAs - 1).HasValue)
            {
                return new ParsedPartitionTable
                {
                    Scheme = TableScheme.CorruptedGpt,
                    CorruptionNote = "プライマリGPTが破損していますが、バックアップGPTが残存しています。"
                };
            }

            return new ParsedPartitionTable { Scheme = TableScheme.Uninitialized };
        }

        (uint sig, List<RawPartitionRecord> mbrRecords, bool hasProtectiveEE) = ParseMbr(mbrData, totalLBAs);
        if (hasProtectiveEE)
        {
            return new ParsedPartitionTable
            {
                Scheme = TableScheme.CorruptedGpt,
                CorruptionNote = "保護MBRのみ検出されましたがGPTヘッダが破損しています。復元ウィザードで修復できます。"
            };
        }

        return new ParsedPartitionTable
        {
            Scheme = TableScheme.Mbr,
            MbrSignature = sig,
            Records = mbrRecords
        };
    }

    public static (GptHeaderInfo Header, List<RawPartitionRecord> Records)? ReadBackupGpt(IRandomAccessDiskIO io)
    {
        ulong blockSize = io.LogicalBlockSize;
        ulong totalLBAs = io.TotalSizeBytes / blockSize;

        if (totalLBAs < 68)
        {
            return null;
        }

        return ReadGptAt(io, totalLBAs - 1);
    }

    public static void WriteGptTable(
        IRandomAccessDiskIO io,
        string diskGuid,
        IReadOnlyList<RawPartitionRecord> records)
    {
        ulong blockSize = io.LogicalBlockSize;
        ulong totalLBAs = io.TotalSizeBytes / blockSize;

        int entryBytes = (int)(StandardGptEntries * StandardGptEntrySize);
        ulong entryBlocks = (ulong)((entryBytes + (int)blockSize - 1) / (int)blockSize);

        if (totalLBAs <= entryBlocks * 2 + 4)
        {
            throw new PartitionTableException("ディスク容量が小さすぎてパーティションテーブルを作成できません。");
        }

        ulong firstUsable = 2 + entryBlocks;
        ulong lastUsable = totalLBAs - 2 - entryBlocks;
        byte[] arrayData = BuildGptArray(records, entryBytes);
        uint arrayCrc = Crc32.Compute(arrayData);

        byte[] protectiveMbr = BuildProtectiveMbr(totalLBAs, (int)blockSize);
        io.WriteBytes(0, protectiveMbr);

        byte[] primaryHeader = BuildGptHeader(
            (int)blockSize, diskGuid, 1, totalLBAs - 1, firstUsable, lastUsable, 2, arrayCrc);

        io.WriteBytes(blockSize, primaryHeader);
        io.WriteBytes(2 * blockSize, arrayData);

        ulong backupEntryLBA = totalLBAs - 1 - entryBlocks;
        byte[] backupHeader = BuildGptHeader(
            (int)blockSize, diskGuid, totalLBAs - 1, 1, firstUsable, lastUsable, backupEntryLBA, arrayCrc);

        io.WriteBytes(backupEntryLBA * blockSize, arrayData);
        io.WriteBytes((totalLBAs - 1) * blockSize, backupHeader);
        io.Flush();
    }

    public static void WriteMbrTable(
        IRandomAccessDiskIO io,
        uint signature,
        IReadOnlyList<RawPartitionRecord> records)
    {
        if (records.Count > 4)
        {
            throw new PartitionTableException("MBR形式ではプライマリパーティションは最大4つまでです。5つ以上はGPTを選択してください。");
        }

        ulong blockSize = io.LogicalBlockSize;
        byte[] existingMbr = io.ReadBytes(0, (int)blockSize);
        byte[] sector = new byte[blockSize];

        if (existingMbr.Length >= 0x1B8)
        {
            Buffer.BlockCopy(existingMbr, 0, sector, 0, 0x1B8);
        }

        sector.WriteU32LE(signature, 0x1B8);
        sector.WriteU16LE(0, 0x1BC);

        for (int idx = 0; idx < 4; idx++)
        {
            int slotOffset = 0x1BE + idx * 16;
            if (idx >= records.Count)
            {
                Array.Clear(sector, slotOffset, 16);
                continue;
            }

            RawPartitionRecord rec = records[idx];
            ulong count = rec.EndLBA >= rec.StartLBA ? (rec.EndLBA - rec.StartLBA + 1) : 0;
            if (rec.StartLBA > uint.MaxValue || count > uint.MaxValue)
            {
                throw new PartitionTableException("MBR形式の2TiB制限を超えています。GPT形式を使用してください。");
            }

            sector.WriteU8(rec.IsBootable ? (byte)0x80 : (byte)0x00, slotOffset);
            sector.WriteBytes(ChsTuple(rec.StartLBA), slotOffset + 1);
            sector.WriteU8(rec.MbrTypeCode == 0 ? (byte)0x07 : rec.MbrTypeCode, slotOffset + 4);
            sector.WriteBytes(ChsTuple(rec.EndLBA), slotOffset + 5);
            sector.WriteU32LE((uint)rec.StartLBA, slotOffset + 8);
            sector.WriteU32LE((uint)count, slotOffset + 12);
        }

        sector.WriteU8(0x55, 0x1FE);
        sector.WriteU8(0xAA, 0x1FF);

        io.WriteBytes(0, sector);
        io.WriteBytes(blockSize, new byte[blockSize]);
        io.Flush();
    }

    public static PtBackupArchive ExportBackup(IRandomAccessDiskIO io, string sourceId)
    {
        ulong blockSize = io.LogicalBlockSize;
        int regionBytes = (int)Math.Min(io.TotalSizeBytes / 2, 34 * blockSize);
        byte[] headData = io.ReadBytes(0, regionBytes);
        ulong tailOffset = io.TotalSizeBytes - (ulong)regionBytes;
        byte[] tailData = io.ReadBytes(tailOffset, regionBytes);

        return new PtBackupArchive
        {
            SchemaVersion = "1.0",
            CreatedAtIso = DateTimeOffset.UtcNow.ToString("O"),
            SourceIdentifier = sourceId,
            TotalSizeBytes = io.TotalSizeBytes,
            LogicalBlockSize = io.LogicalBlockSize,
            HeadOffsetBytes = 0,
            HeadBase64 = Convert.ToBase64String(headData),
            TailOffsetBytes = tailOffset,
            TailBase64 = Convert.ToBase64String(tailData)
        };
    }

    public static void RestoreBackup(IRandomAccessDiskIO io, PtBackupArchive archive)
    {
        if (archive.TotalSizeBytes != io.TotalSizeBytes)
        {
            throw new PartitionTableException("パーティションテーブルバックアップが不正です: ディスクサイズがバックアップ元と一致しません。");
        }

        byte[] headData;
        byte[] tailData;

        try
        {
            headData = Convert.FromBase64String(archive.HeadBase64);
            tailData = Convert.FromBase64String(archive.TailBase64);
        }
        catch (FormatException)
        {
            throw new PartitionTableException("パーティションテーブルバックアップが不正です: Base64データが破損しています。");
        }

        io.WriteBytes(archive.HeadOffsetBytes, headData);
        io.WriteBytes(archive.TailOffsetBytes, tailData);
        io.Flush();
    }

    private static (GptHeaderInfo Header, List<RawPartitionRecord> Records)? ReadGptAt(
        IRandomAccessDiskIO io,
        ulong headerLBA)
    {
        ulong blockSize = io.LogicalBlockSize;
        ulong headerOffset = headerLBA * blockSize;

        if (headerOffset + blockSize > io.TotalSizeBytes)
        {
            return null;
        }

        byte[] sector = io.ReadBytes(headerOffset, (int)blockSize);
        if (sector.ReadAscii(0, 8) != GptSignature)
        {
            return null;
        }

        uint? headerSize = sector.ReadU32LE(12);
        uint? storedCrc = sector.ReadU32LE(16);
        ulong? myLBA = sector.ReadU64LE(24);
        ulong? altLBA = sector.ReadU64LE(32);
        ulong? firstUsable = sector.ReadU64LE(40);
        ulong? lastUsable = sector.ReadU64LE(48);
        ulong? entryStartLBA = sector.ReadU64LE(72);
        uint? entryCount = sector.ReadU32LE(80);
        uint? entrySize = sector.ReadU32LE(84);
        uint? storedEntryCrc = sector.ReadU32LE(88);

        if (!headerSize.HasValue || headerSize.Value < 92 || headerSize.Value > sector.Length
            || !storedCrc.HasValue || !myLBA.HasValue || !altLBA.HasValue
            || !firstUsable.HasValue || !lastUsable.HasValue || !entryStartLBA.HasValue
            || !entryCount.HasValue || !entrySize.HasValue || !storedEntryCrc.HasValue)
        {
            return null;
        }

        byte[] checkHeader = new byte[headerSize.Value];
        Buffer.BlockCopy(sector, 0, checkHeader, 0, (int)headerSize.Value);
        checkHeader.WriteU32LE(0, 16);

        if (Crc32.Compute(checkHeader) != storedCrc.Value)
        {
            return null;
        }

        if (entrySize.Value < 128 || entryCount.Value == 0 || entryCount.Value > 512)
        {
            return null;
        }

        int arrayLength = (int)(entryCount.Value * entrySize.Value);
        ulong arrayOffset = entryStartLBA.Value * blockSize;
        if (arrayOffset + (ulong)arrayLength > io.TotalSizeBytes)
        {
            return null;
        }

        byte[] arrayData = io.ReadBytes(arrayOffset, arrayLength);
        if (Crc32.Compute(arrayData) != storedEntryCrc.Value)
        {
            return null;
        }

        GptHeaderInfo header = new()
        {
            DiskGuid = GptGuid.Decode(sector.AsSpan(56, 16)),
            MyLBA = myLBA.Value,
            AlternateLBA = altLBA.Value,
            FirstUsableLBA = firstUsable.Value,
            LastUsableLBA = lastUsable.Value,
            EntryCount = entryCount.Value,
            EntrySize = entrySize.Value,
            EntryStartLBA = entryStartLBA.Value
        };

        List<RawPartitionRecord> records = ParseGptEntries(arrayData, (int)entryCount.Value, (int)entrySize.Value);
        return (header, records);
    }

    private static List<RawPartitionRecord> ParseGptEntries(byte[] arrayData, int entryCount, int entrySize)
    {
        List<RawPartitionRecord> result = [];

        for (int idx = 0; idx < entryCount; idx++)
        {
            int b = idx * entrySize;
            string typeGuid = GptGuid.Decode(arrayData.AsSpan(b, 16));
            if (typeGuid == GptGuid.ZeroGuid)
            {
                continue;
            }

            string partGuid = GptGuid.Decode(arrayData.AsSpan(b + 16, 16));
            ulong? startLBA = arrayData.ReadU64LE(b + 32);
            ulong? endLBA = arrayData.ReadU64LE(b + 40);
            ulong? attrs = arrayData.ReadU64LE(b + 48);

            if (!startLBA.HasValue || !endLBA.HasValue || !attrs.HasValue || endLBA.Value < startLBA.Value)
            {
                continue;
            }

            string name = DecodeUtf16Le(arrayData.AsSpan(b + 56, 72));

            result.Add(new RawPartitionRecord
            {
                TypeGuid = typeGuid,
                PartGuid = partGuid,
                StartLBA = startLBA.Value,
                EndLBA = endLBA.Value,
                Attributes = attrs.Value,
                Name = name,
                MbrTypeCode = 0,
                IsBootable = false
            });
        }

        result.Sort((a, b) => a.StartLBA.CompareTo(b.StartLBA));
        return result;
    }

    private static (uint Signature, List<RawPartitionRecord> Records, bool HasProtectiveEE) ParseMbr(
        byte[] mbrData,
        ulong totalLBAs)
    {
        uint sig = mbrData.ReadU32LE(0x1B8) ?? 0;
        List<RawPartitionRecord> records = [];
        bool hasProtectiveEE = false;

        for (int idx = 0; idx < 4; idx++)
        {
            int off = 0x1BE + idx * 16;
            byte status = mbrData.ReadU8(off) ?? 0;
            byte typeCode = mbrData.ReadU8(off + 4) ?? 0;
            ulong startLBA = mbrData.ReadU32LE(off + 8) ?? 0;
            ulong count = mbrData.ReadU32LE(off + 12) ?? 0;

            if (typeCode == 0 || count == 0)
            {
                continue;
            }

            if (typeCode == 0xEE)
            {
                hasProtectiveEE = true;
                continue;
            }

            if (startLBA + count > totalLBAs)
            {
                continue;
            }

            records.Add(new RawPartitionRecord
            {
                TypeGuid = GptGuid.MsBasicData,
                PartGuid = Guid.NewGuid().ToString("D").ToUpperInvariant(),
                StartLBA = startLBA,
                EndLBA = startLBA + count - 1,
                Attributes = 0,
                Name = $"MBR Partition {idx + 1}",
                MbrTypeCode = typeCode,
                IsBootable = status == 0x80
            });
        }

        records.Sort((a, b) => a.StartLBA.CompareTo(b.StartLBA));
        return (sig, records, hasProtectiveEE);
    }

    private static byte[] BuildProtectiveMbr(ulong totalLBAs, int blockSize)
    {
        byte[] mbr = new byte[blockSize];
        ulong sectors = Math.Min(totalLBAs > 0 ? totalLBAs - 1 : 0, uint.MaxValue);

        mbr.WriteU8(0x00, 0x1BE);
        mbr.WriteU8(0x00, 0x1BF);
        mbr.WriteU8(0x02, 0x1C0);
        mbr.WriteU8(0x00, 0x1C1);
        mbr.WriteU8(0xEE, 0x1C2);
        mbr.WriteU8(0xFF, 0x1C3);
        mbr.WriteU8(0xFF, 0x1C4);
        mbr.WriteU8(0xFF, 0x1C5);
        mbr.WriteU32LE(1, 0x1C6);
        mbr.WriteU32LE((uint)sectors, 0x1CA);
        mbr.WriteU8(0x55, 0x1FE);
        mbr.WriteU8(0xAA, 0x1FF);
        return mbr;
    }

    private static byte[] BuildGptArray(IReadOnlyList<RawPartitionRecord> records, int totalBytes)
    {
        byte[] array = new byte[totalBytes];
        int count = Math.Min(records.Count, (int)StandardGptEntries);

        for (int idx = 0; idx < count; idx++)
        {
            RawPartitionRecord rec = records[idx];
            int b = idx * (int)StandardGptEntrySize;

            array.WriteBytes(GptGuid.Encode(rec.TypeGuid), b);
            array.WriteBytes(GptGuid.Encode(rec.PartGuid), b + 16);
            array.WriteU64LE(rec.StartLBA, b + 32);
            array.WriteU64LE(rec.EndLBA, b + 40);
            array.WriteU64LE(rec.Attributes, b + 48);
            array.WriteBytes(EncodeUtf16Le(rec.Name, 72), b + 56);
        }

        return array;
    }

    private static byte[] BuildGptHeader(
        int blockSize,
        string diskGuid,
        ulong myLBA,
        ulong alternateLBA,
        ulong firstUsable,
        ulong lastUsable,
        ulong entryStartLBA,
        uint arrayCrc)
    {
        byte[] header = new byte[blockSize];
        header.WriteBytes(Encoding.ASCII.GetBytes(GptSignature), 0);
        header.WriteU32LE(0x0001_0000u, 8);
        header.WriteU32LE(92u, 12);
        header.WriteU32LE(0u, 16);
        header.WriteU32LE(0u, 20);
        header.WriteU64LE(myLBA, 24);
        header.WriteU64LE(alternateLBA, 32);
        header.WriteU64LE(firstUsable, 40);
        header.WriteU64LE(lastUsable, 48);
        header.WriteBytes(GptGuid.Encode(diskGuid), 56);
        header.WriteU64LE(entryStartLBA, 72);
        header.WriteU32LE(StandardGptEntries, 80);
        header.WriteU32LE(StandardGptEntrySize, 84);
        header.WriteU32LE(arrayCrc, 88);

        uint crc = Crc32.Compute(header.AsSpan(0, 92));
        header.WriteU32LE(crc, 16);
        return header;
    }

    private static byte[] ChsTuple(ulong lba)
    {
        const ulong heads = 255;
        const ulong sectors = 63;
        ulong cyl = lba / (heads * sectors);

        if (cyl >= 1024)
        {
            return [0xFE, 0xFF, 0xFF];
        }

        byte head = (byte)((lba / sectors) % heads);
        byte sec = (byte)((lba % sectors) + 1);
        byte cylLow = (byte)(cyl & 0xFF);
        byte cylHighSec = (byte)(((cyl >> 2) & 0xC0ul) | (ulong)(sec & 0x3Fu));
        return [head, cylHighSec, cylLow];
    }

    private static string DecodeUtf16Le(ReadOnlySpan<byte> data)
    {
        int byteLen = 0;
        while (byteLen + 1 < data.Length)
        {
            if (data[byteLen] == 0 && data[byteLen + 1] == 0)
            {
                break;
            }

            byteLen += 2;
        }

        return Encoding.Unicode.GetString(data[..byteLen]);
    }

    private static byte[] EncodeUtf16Le(string text, int byteCount)
    {
        byte[] output = new byte[byteCount];
        byte[] encoded = Encoding.Unicode.GetBytes(text);
        int maxBytes = Math.Min(encoded.Length, byteCount - 2);

        if (maxBytes > 0)
        {
            Buffer.BlockCopy(encoded, 0, output, 0, maxBytes);
        }

        return output;
    }
}
