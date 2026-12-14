using System.Text;
using KanoAyuPartitionMagic.Models;

namespace KanoAyuPartitionMagic.Engine;

public static class BinaryDataHelpers
{
    public static byte? ReadU8(this byte[] data, int offset)
    {
        if (offset < 0 || offset >= data.Length)
        {
            return null;
        }

        return data[offset];
    }

    public static ushort? ReadU16LE(this byte[] data, int offset)
    {
        if (offset < 0 || offset + 2 > data.Length)
        {
            return null;
        }

        return (ushort)(data[offset] | (data[offset + 1] << 8));
    }

    public static uint? ReadU32LE(this byte[] data, int offset)
    {
        if (offset < 0 || offset + 4 > data.Length)
        {
            return null;
        }

        return (uint)data[offset]
            | ((uint)data[offset + 1] << 8)
            | ((uint)data[offset + 2] << 16)
            | ((uint)data[offset + 3] << 24);
    }

    public static ulong? ReadU64LE(this byte[] data, int offset)
    {
        uint? low = data.ReadU32LE(offset);
        uint? high = data.ReadU32LE(offset + 4);
        if (!low.HasValue || !high.HasValue)
        {
            return null;
        }

        return low.Value | ((ulong)high.Value << 32);
    }

    public static ushort? ReadU16BE(this byte[] data, int offset)
    {
        if (offset < 0 || offset + 2 > data.Length)
        {
            return null;
        }

        return (ushort)((data[offset] << 8) | data[offset + 1]);
    }

    public static uint? ReadU32BE(this byte[] data, int offset)
    {
        if (offset < 0 || offset + 4 > data.Length)
        {
            return null;
        }

        return ((uint)data[offset] << 24)
            | ((uint)data[offset + 1] << 16)
            | ((uint)data[offset + 2] << 8)
            | data[offset + 3];
    }

    public static ulong? ReadU64BE(this byte[] data, int offset)
    {
        uint? high = data.ReadU32BE(offset);
        uint? low = data.ReadU32BE(offset + 4);
        if (!high.HasValue || !low.HasValue)
        {
            return null;
        }

        return ((ulong)high.Value << 32) | low.Value;
    }

    public static string ReadAscii(this byte[] data, int offset, int maxLength)
    {
        if (offset < 0 || maxLength <= 0 || offset + maxLength > data.Length)
        {
            return string.Empty;
        }

        int len = 0;
        while (len < maxLength && data[offset + len] != 0)
        {
            len++;
        }

        return Encoding.UTF8.GetString(data, offset, len);
    }

    public static void WriteU8(this byte[] data, byte value, int offset)
    {
        if (offset < 0 || offset >= data.Length)
        {
            return;
        }

        data[offset] = value;
    }

    public static void WriteU16LE(this byte[] data, ushort value, int offset)
    {
        if (offset < 0 || offset + 2 > data.Length)
        {
            return;
        }

        data[offset] = (byte)(value & 0xFF);
        data[offset + 1] = (byte)((value >> 8) & 0xFF);
    }

    public static void WriteU32LE(this byte[] data, uint value, int offset)
    {
        if (offset < 0 || offset + 4 > data.Length)
        {
            return;
        }

        data[offset] = (byte)(value & 0xFF);
        data[offset + 1] = (byte)((value >> 8) & 0xFF);
        data[offset + 2] = (byte)((value >> 16) & 0xFF);
        data[offset + 3] = (byte)((value >> 24) & 0xFF);
    }

    public static void WriteU64LE(this byte[] data, ulong value, int offset)
    {
        data.WriteU32LE((uint)(value & 0xFFFF_FFFF), offset);
        data.WriteU32LE((uint)((value >> 32) & 0xFFFF_FFFF), offset + 4);
    }

    public static void WriteU16BE(this byte[] data, ushort value, int offset)
    {
        if (offset < 0 || offset + 2 > data.Length)
        {
            return;
        }

        data[offset] = (byte)((value >> 8) & 0xFF);
        data[offset + 1] = (byte)(value & 0xFF);
    }

    public static void WriteU32BE(this byte[] data, uint value, int offset)
    {
        if (offset < 0 || offset + 4 > data.Length)
        {
            return;
        }

        data[offset] = (byte)((value >> 24) & 0xFF);
        data[offset + 1] = (byte)((value >> 16) & 0xFF);
        data[offset + 2] = (byte)((value >> 8) & 0xFF);
        data[offset + 3] = (byte)(value & 0xFF);
    }

    public static void WriteU64BE(this byte[] data, ulong value, int offset)
    {
        data.WriteU32BE((uint)((value >> 32) & 0xFFFF_FFFF), offset);
        data.WriteU32BE((uint)(value & 0xFFFF_FFFF), offset + 4);
    }

    public static void WriteBytes(this byte[] data, ReadOnlySpan<byte> bytes, int offset)
    {
        if (offset < 0 || offset + bytes.Length > data.Length)
        {
            return;
        }

        bytes.CopyTo(data.AsSpan(offset, bytes.Length));
    }
}

public static class Crc32
{
    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        uint[] tbl = new uint[256];

        for (uint i = 0; i < 256; i++)
        {
            uint val = i;
            for (int bit = 0; bit < 8; bit++)
            {
                val = (val & 1) != 0 ? (0xEDB8_8320u ^ (val >> 1)) : (val >> 1);
            }

            tbl[i] = val;
        }

        return tbl;
    }

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFF_FFFFu;

        foreach (byte b in data)
        {
            uint idx = (crc ^ b) & 0xFFu;
            crc = Table[idx] ^ (crc >> 8);
        }

        return crc ^ 0xFFFF_FFFFu;
    }
}

public static class GptGuid
{
    public const string EfiSystem = "C12A7328-F81F-11D2-BA4B-00A0C93EC93B";
    public const string MsReserved = "E3C9E316-0B5C-4DB8-817D-F92DF00215AE";
    public const string MsBasicData = "EBD0A0A2-B9E5-4433-87C0-68B6B72699C7";
    public const string WinRecovery = "DE94BBA4-06D1-4D40-A16A-BFD50179D6AC";
    public const string LinuxFilesystem = "0FC63DAF-8483-4772-8E79-3D69D8477DE4";
    public const string AppleApfs = "7C3457EF-0000-11AA-AA11-00306543ECAC";
    public const string AppleHfsPlus = "48465300-0000-11AA-AA11-00306543ECAC";
    public const string ZeroGuid = "00000000-0000-0000-0000-000000000000";

    public static byte[] Encode(string uuidString)
    {
        if (!Guid.TryParse(uuidString, out Guid guid))
        {
            return new byte[16];
        }

        byte[] mixed = new byte[16];
        guid.TryWriteBytes(mixed, bigEndian: false, out _);
        return mixed;
    }

    public static string Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 16)
        {
            return ZeroGuid;
        }

        Guid guid = new(data[..16], bigEndian: false);
        return guid.ToString("D").ToUpperInvariant();
    }

    public static string TypeGuid(FilesystemKind fs) => fs switch
    {
        FilesystemKind.EfiSystem => EfiSystem,
        FilesystemKind.Apfs => AppleApfs,
        FilesystemKind.HfsPlus => AppleHfsPlus,
        FilesystemKind.Ext2 or FilesystemKind.Ext3 or FilesystemKind.Ext4 => LinuxFilesystem,
        _ => MsBasicData
    };

    public static byte MbrCode(FilesystemKind fs) => fs switch
    {
        FilesystemKind.Ntfs or FilesystemKind.Exfat or FilesystemKind.Refs => 0x07,
        FilesystemKind.Fat32 => 0x0C,
        FilesystemKind.EfiSystem => 0xEF,
        FilesystemKind.Ext2 or FilesystemKind.Ext3 or FilesystemKind.Ext4 => 0x83,
        FilesystemKind.Apfs or FilesystemKind.HfsPlus => 0xAF,
        _ => 0x00
    };
}
