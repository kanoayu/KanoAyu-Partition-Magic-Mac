using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace KanoAyuPartitionMagic.Engine;

public static class VhdImageHelper
{
    private static readonly DateTime VhdEpochUtc = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static void CreateRawImage(string path, ulong sizeBytes)
    {
        using FileStream fs = new(path, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite);
        fs.SetLength((long)sizeBytes);
        fs.Flush(true);
    }

    public static void CreateFixedVhd(string path, ulong sizeBytes)
    {
        ulong alignedSize = Models.ByteFormatter.AlignUp(sizeBytes, 512);
        byte[] footer = BuildFixedFooter(alignedSize);

        using FileStream fs = new(path, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite);
        fs.SetLength((long)alignedSize + 512);
        fs.Seek((long)alignedSize, SeekOrigin.Begin);
        fs.Write(footer, 0, footer.Length);
        fs.Flush(true);
    }

    public static bool ValidateFixedVhd(string path)
    {
        FileInfo info = new(path);
        if (!info.Exists || info.Length < 1024)
        {
            return false;
        }

        byte[] footer = new byte[512];
        using (FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            fs.Seek(info.Length - 512, SeekOrigin.Begin);
            if (fs.Read(footer, 0, 512) != 512)
            {
                return false;
            }
        }

        if (footer.ReadAscii(0, 8) != "conectix")
        {
            return false;
        }

        uint stored = footer.ReadU32BE(0x40) ?? 0;
        uint computed = ComputeFooterChecksum(footer);
        return stored == computed && (footer.ReadU32BE(0x3C) == 2);
    }

    public static byte[] BuildFixedFooter(ulong diskSizeBytes)
    {
        byte[] footer = new byte[512];
        footer.WriteBytes("conectix"u8, 0x00);
        footer.WriteU32BE(0x0000_0002u, 0x08);
        footer.WriteU32BE(0x0001_0000u, 0x0C);
        footer.WriteU64BE(0xFFFF_FFFF_FFFF_FFFFul, 0x10);

        uint timestamp = (uint)Math.Max(0, (DateTime.UtcNow - VhdEpochUtc).TotalSeconds);
        footer.WriteU32BE(timestamp, 0x18);
        footer.WriteBytes("kapm"u8, 0x1C);
        footer.WriteU32BE(0x0001_0000u, 0x20);
        footer.WriteBytes("Wi2k"u8, 0x24);
        footer.WriteU64BE(diskSizeBytes, 0x28);
        footer.WriteU64BE(diskSizeBytes, 0x30);

        (ushort cyl, byte heads, byte spt) = ComputeChs(diskSizeBytes / 512);
        footer.WriteU16BE(cyl, 0x38);
        footer.WriteU8(heads, 0x3A);
        footer.WriteU8(spt, 0x3B);

        footer.WriteU32BE(2u, 0x3C);
        footer.WriteBytes(Guid.NewGuid().ToByteArray(), 0x44);

        uint checksum = ComputeFooterChecksum(footer);
        footer.WriteU32BE(checksum, 0x40);
        return footer;
    }

    public static uint ComputeFooterChecksum(byte[] footer)
    {
        uint sum = 0;

        for (int i = 0; i < 512; i++)
        {
            if (i >= 0x40 && i < 0x44)
            {
                continue;
            }

            sum += footer[i];
        }

        return ~sum;
    }

    public static string? AttachVhdxReadWrite(string vhdxPath)
    {
        VirtualStorageType storageType = new()
        {
            DeviceId = 3, // VIRTUAL_STORAGE_TYPE_DEVICE_VHDX
            VendorId = new Guid("EC984AEC-A0F9-47E9-901F-71415A66345B")
        };

        OpenVirtualDiskParameters openParams = new()
        {
            Version = 1,
            RwDepth = 1
        };

        uint rc = VirtDiskApi.OpenVirtualDisk(
            ref storageType,
            vhdxPath,
            0x003F_0000u, // VIRTUAL_DISK_ACCESS_ALL
            0,
            ref openParams,
            out IntPtr handle);

        if (rc != 0 || handle == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            const uint attachPermanentNoLetter = 0x0000_0002u | 0x0000_0004u;
            uint attachRc = VirtDiskApi.AttachVirtualDisk(handle, IntPtr.Zero, attachPermanentNoLetter, 0, IntPtr.Zero, IntPtr.Zero);
            if (attachRc != 0 && attachRc != 0x8007_0020u)
            {
                return null;
            }

            StringBuilder physPath = new(512);
            uint bufBytes = (uint)(physPath.Capacity * 2);
            uint pathRc = VirtDiskApi.GetVirtualDiskPhysicalPath(handle, ref bufBytes, physPath);
            return pathRc == 0 ? physPath.ToString() : null;
        }
        finally
        {
            VirtDiskApi.CloseHandle(handle);
        }
    }

    private static (ushort Cylinders, byte Heads, byte SectorsPerTrack) ComputeChs(ulong totalSectors)
    {
        ulong capped = Math.Min(totalSectors, 65535ul * 16 * 255);
        byte spt;
        byte heads;
        ulong cylTimesHeads;

        if (capped >= 65535ul * 16 * 63)
        {
            spt = 255;
            heads = 16;
            cylTimesHeads = capped / spt;
        }
        else
        {
            spt = 17;
            cylTimesHeads = capped / spt;
            heads = (byte)Math.Max(4, (cylTimesHeads + 1023) / 1024);

            if (cylTimesHeads >= (ulong)heads * 1024 || heads > 16)
            {
                spt = 31;
                heads = 16;
                cylTimesHeads = capped / spt;
            }

            if (cylTimesHeads >= (ulong)heads * 1024)
            {
                spt = 63;
                heads = 16;
                cylTimesHeads = capped / spt;
            }
        }

        ushort cyl = (ushort)Math.Min(65535ul, cylTimesHeads / heads);
        return (cyl, heads, spt);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VirtualStorageType
    {
        public uint DeviceId;
        public Guid VendorId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenVirtualDiskParameters
    {
        public uint Version;
        public uint RwDepth;
    }

    private static class VirtDiskApi
    {
        [DllImport("virtdisk.dll", CharSet = CharSet.Unicode)]
        public static extern uint OpenVirtualDisk(
            ref VirtualStorageType virtualStorageType,
            string path,
            uint virtualDiskAccessMask,
            uint flags,
            ref OpenVirtualDiskParameters parameters,
            out IntPtr handle);

        [DllImport("virtdisk.dll")]
        public static extern uint AttachVirtualDisk(
            IntPtr virtualDiskHandle,
            IntPtr securityDescriptor,
            uint flags,
            uint providerSpecificFlags,
            IntPtr parameters,
            IntPtr overlapped);

        [DllImport("virtdisk.dll", CharSet = CharSet.Unicode)]
        public static extern uint GetVirtualDiskPhysicalPath(
            IntPtr virtualDiskHandle,
            ref uint diskPathSizeInBytes,
            [Out] StringBuilder diskPath);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(IntPtr hObject);
    }
}
