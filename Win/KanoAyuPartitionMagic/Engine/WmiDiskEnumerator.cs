using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using KanoAyuPartitionMagic.Models;
using KanoAyuPartitionMagic.Services;

namespace KanoAyuPartitionMagic.Engine;

public static class WmiDiskEnumerator
{
    private const uint GenericRead = 0x8000_0000u;
    private const uint FileShareRead = 0x0000_0001u;
    private const uint FileShareWrite = 0x0000_0002u;
    private const uint OpenExisting = 3u;

    private const uint IoctlDiskGetDriveGeometryEx = 0x0007_00A0u;
    private const uint IoctlDiskGetLengthInfo = 0x0007_405Cu;
    private const uint IoctlStorageQueryProperty = 0x002D_1400u;
    private const uint IoctlVolumeGetDiskExtents = 0x0056_0000u;

    public static Task<List<DiskDevice>> EnumerateDisksAsync(AppSettings settings)
    {
        return Task.Run(() => EnumeratePhysicalDisks(settings));
    }

    public static List<DiskDevice> EnumeratePhysicalDisks(AppSettings settings)
    {
        HashSet<int> protectedDiskNumbers = DetectSystemDiskNumbers();
        Dictionary<string, DriveInfo> driveMap = BuildDriveInfoMap();
        Dictionary<int, List<VolumeExtentMeta>> volumeMap = MapVolumesToDisks(driveMap);
        HashSet<string> manualLocks = new(settings.ManuallyLockedDiskIds, StringComparer.OrdinalIgnoreCase);

        List<DiskDevice> devices = [];

        for (int diskNum = 0; diskNum < 32; diskNum++)
        {
            DiskDevice? disk = ProbePhysicalDisk(diskNum, protectedDiskNumbers, volumeMap, driveMap, manualLocks);
            if (disk != null)
            {
                devices.Add(disk);
            }
        }

        return devices;
    }

    public static HashSet<int> DetectSystemDiskNumbers()
    {
        HashSet<int> result = [];
        string[] systemPaths =
        [
            Environment.SystemDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.Windows)
        ];

        foreach (string path in systemPaths)
        {
            if (string.IsNullOrEmpty(path) || !char.IsLetter(path[0]))
            {
                continue;
            }

            foreach (int num in Win32VolumeLockSession.GetDiskNumbersForDrive(path[0]))
            {
                result.Add(num);
            }
        }

        return result;
    }

    public static DiskDevice InspectDiskImage(string path)
    {
        string rawTarget = path;
        string bus = "Disk Image";

        if (path.EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase))
        {
            string? attached = VhdImageHelper.AttachVhdxReadWrite(path);
            if (!string.IsNullOrEmpty(attached))
            {
                rawTarget = attached;
                bus = "VHDX Attached";
            }
        }
        else if (path.EndsWith(".vhd", StringComparison.OrdinalIgnoreCase))
        {
            bus = "Fixed VHD";
        }

        using Win32RawDiskIO io = new(rawTarget, AccessMode.ReadOnly, null, 512);
        ParsedPartitionTable table = PartitionTableEngine.ReadTable(io);

        TableScheme scheme = table.Scheme;
        List<PartitionItem> items = [];
        string? note = table.CorruptionNote;

        if (scheme == TableScheme.Gpt || scheme == TableScheme.Mbr)
        {
            for (int idx = 0; idx < table.Records.Count; idx++)
            {
                items.Add(BuildItemFromRaw(io, idx, table.Records[idx]));
            }
        }
        else if (scheme == TableScheme.Uninitialized)
        {
            note = "未初期化、またはパーティションテーブルが消去された状態です。復元ウィザードで検索できます。";
        }

        string fileName = Path.GetFileName(path);
        return new DiskDevice
        {
            Id = $"img:{path}",
            DisplayName = $"{fileName} (仮想ディスク)",
            TargetKind = DiskTargetKind.DiskImage,
            DevicePath = path,
            RawDevicePath = rawTarget,
            MediaName = fileName,
            BusProtocol = bus,
            TotalSizeBytes = io.TotalSizeBytes,
            LogicalBlockSize = io.LogicalBlockSize,
            TableScheme = scheme,
            ProtectionMode = ProtectionMode.Writable,
            Partitions = items,
            DiagnosticMessage = note
        };
    }

    public static DiskDevice CreateVirtualImage(string path, ulong sizeBytes, TableScheme scheme)
    {
        if (path.EndsWith(".vhd", StringComparison.OrdinalIgnoreCase))
        {
            VhdImageHelper.CreateFixedVhd(path, sizeBytes);
        }
        else
        {
            VhdImageHelper.CreateRawImage(path, sizeBytes);
        }

        using (Win32RawDiskIO io = new(path, AccessMode.ReadWrite, null, 512))
        {
            if (scheme == TableScheme.Gpt || scheme == TableScheme.CorruptedGpt)
            {
                PartitionTableEngine.WriteGptTable(io, Guid.NewGuid().ToString("D").ToUpperInvariant(), []);
            }
            else if (scheme == TableScheme.Mbr)
            {
                uint sig = BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4), 0);
                PartitionTableEngine.WriteMbrTable(io, sig == 0 ? 1u : sig, []);
            }
        }

        return InspectDiskImage(path);
    }

    private static DiskDevice? ProbePhysicalDisk(
        int diskNum,
        HashSet<int> protectedDisks,
        Dictionary<int, List<VolumeExtentMeta>> volumeMap,
        Dictionary<string, DriveInfo> driveMap,
        HashSet<string> manualLocks)
    {
        string rawPath = $@"\\.\PhysicalDrive{diskNum}";

        using SafeFileHandle metaHandle = OpenMetadataHandle(rawPath);
        if (metaHandle.IsInvalid)
        {
            return null;
        }

        ulong size = QueryDiskLength(metaHandle);
        if (size == 0)
        {
            return null;
        }

        uint blockSize = QueryDiskBlockSize(metaHandle);
        (string model, string bus) = QueryStorageDescriptor(metaHandle, diskNum);

        string diskId = $"PhysicalDrive{diskNum}";
        ProtectionMode protection = ProtectionMode.Writable;
        if (protectedDisks.Contains(diskNum))
        {
            protection = ProtectionMode.ProtectedSystem;
        }
        else if (manualLocks.Contains(diskId))
        {
            protection = ProtectionMode.ManualLock;
        }

        List<VolumeExtentMeta> volumes = volumeMap.TryGetValue(diskNum, out List<VolumeExtentMeta>? foundVols)
            ? foundVols
            : [];

        TableScheme scheme = TableScheme.Uninitialized;
        List<PartitionItem> items = BuildFallbackPartitions(volumes, driveMap);
        string? diagnostic = null;

        TryEnrichPhysicalRaw(rawPath, size, blockSize, volumes, driveMap, ref scheme, ref items, ref diagnostic);

        return new DiskDevice
        {
            Id = diskId,
            DiskNumber = diskNum,
            DisplayName = $"{model} (Disk {diskNum})",
            TargetKind = DiskTargetKind.PhysicalDisk,
            DevicePath = rawPath,
            RawDevicePath = rawPath,
            MediaName = model,
            BusProtocol = bus,
            TotalSizeBytes = size,
            LogicalBlockSize = blockSize,
            TableScheme = scheme,
            ProtectionMode = protection,
            Partitions = items,
            DiagnosticMessage = diagnostic
        };
    }

    private static SafeFileHandle OpenMetadataHandle(string rawPath)
    {
        SafeFileHandle readHandle = NativeDiskApi.CreateFileW(
            rawPath,
            GenericRead,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);

        if (!readHandle.IsInvalid)
        {
            return readHandle;
        }

        readHandle.Dispose();
        return NativeDiskApi.CreateFileW(
            rawPath,
            0,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);
    }

    private static ulong QueryDiskLength(SafeFileHandle handle)
    {
        byte[] buf = new byte[8];
        bool ok = NativeDiskApi.DeviceIoControl(
            handle,
            IoctlDiskGetLengthInfo,
            IntPtr.Zero,
            0,
            buf,
            8,
            out uint returned,
            IntPtr.Zero);

        if (ok && returned >= 8)
        {
            return buf.ReadU64LE(0) ?? 0;
        }

        byte[] geomBuf = new byte[64];
        bool geomOk = NativeDiskApi.DeviceIoControl(
            handle,
            IoctlDiskGetDriveGeometryEx,
            IntPtr.Zero,
            0,
            geomBuf,
            (uint)geomBuf.Length,
            out uint geomRet,
            IntPtr.Zero);

        return geomOk && geomRet >= 32 ? (geomBuf.ReadU64LE(24) ?? 0) : 0;
    }

    private static uint QueryDiskBlockSize(SafeFileHandle handle)
    {
        byte[] buf = new byte[64];
        bool ok = NativeDiskApi.DeviceIoControl(
            handle,
            IoctlDiskGetDriveGeometryEx,
            IntPtr.Zero,
            0,
            buf,
            (uint)buf.Length,
            out uint returned,
            IntPtr.Zero);

        if (ok && returned >= 24)
        {
            uint bps = buf.ReadU32LE(20) ?? 512u;
            if (bps is 512 or 1024 or 2048 or 4096)
            {
                return bps;
            }
        }

        return 512u;
    }

    private static (string Model, string Bus) QueryStorageDescriptor(SafeFileHandle handle, int diskNum)
    {
        byte[] query = new byte[12];
        byte[] desc = new byte[1024];

        bool ok = Win32StorageApi.DeviceIoControl(
            handle,
            IoctlStorageQueryProperty,
            query,
            (uint)query.Length,
            desc,
            (uint)desc.Length,
            out uint returned,
            IntPtr.Zero);

        if (!ok || returned < 32)
        {
            return ($"PhysicalDrive {diskNum}", "Disk");
        }

        uint vendorOff = desc.ReadU32LE(12) ?? 0;
        uint productOff = desc.ReadU32LE(16) ?? 0;
        uint busVal = desc.ReadU32LE(28) ?? 0;

        string vendor = ReadNullAscii(desc, vendorOff, (int)returned).Trim();
        string product = ReadNullAscii(desc, productOff, (int)returned).Trim();

        string model = string.Join(" ", new[] { vendor, product }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (string.IsNullOrWhiteSpace(model))
        {
            model = $"PhysicalDrive {diskNum}";
        }

        return (model, MapBusType(busVal));
    }

    private static string ReadNullAscii(byte[] buffer, uint offset, int validLength)
    {
        if (offset == 0 || offset >= (uint)validLength)
        {
            return string.Empty;
        }

        int start = (int)offset;
        int end = start;
        while (end < validLength && buffer[end] != 0)
        {
            end++;
        }

        return Encoding.ASCII.GetString(buffer, start, end - start);
    }

    private static Dictionary<int, List<VolumeExtentMeta>> MapVolumesToDisks(Dictionary<string, DriveInfo> driveMap)
    {
        Dictionary<int, List<VolumeExtentMeta>> map = [];
        StringBuilder volBuf = new(1024);

        IntPtr findHandle = NativeDiskApi.FindFirstVolumeW(volBuf, (uint)volBuf.Capacity);
        if (findHandle == new IntPtr(-1))
        {
            return map;
        }

        try
        {
            while (true)
            {
                string volSlash = volBuf.ToString();
                string volTrimmed = volSlash.TrimEnd('\\');
                string? mountRoot = GetPrimaryMountRoot(volSlash);

                CollectVolumeExtents(volTrimmed, mountRoot, map);

                volBuf.Clear();
                if (!NativeDiskApi.FindNextVolumeW(findHandle, volBuf, (uint)volBuf.Capacity))
                {
                    break;
                }
            }
        }
        finally
        {
            NativeDiskApi.FindVolumeClose(findHandle);
        }

        return map;
    }

    private static string? GetPrimaryMountRoot(string volumeNameWithSlash)
    {
        char[] buf = new char[1024];
        bool ok = Win32StorageApi.GetVolumePathNamesForVolumeNameW(
            volumeNameWithSlash,
            buf,
            (uint)buf.Length,
            out uint returned);

        if (!ok || returned == 0)
        {
            return null;
        }

        int end = Array.IndexOf(buf, '\0');
        if (end <= 0)
        {
            return null;
        }

        return new string(buf, 0, end);
    }

    private static void CollectVolumeExtents(
        string volumePathNoSlash,
        string? mountRoot,
        Dictionary<int, List<VolumeExtentMeta>> map)
    {
        using SafeFileHandle handle = NativeDiskApi.CreateFileW(
            volumePathNoSlash,
            0,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            return;
        }

        byte[] buf = new byte[1024];
        bool ok = NativeDiskApi.DeviceIoControl(
            handle,
            IoctlVolumeGetDiskExtents,
            IntPtr.Zero,
            0,
            buf,
            (uint)buf.Length,
            out uint returned,
            IntPtr.Zero);

        if (!ok || returned < 32)
        {
            return;
        }

        uint count = buf.ReadU32LE(0) ?? 0;
        for (int i = 0; i < count; i++)
        {
            int entryOff = 8 + i * 24;
            if (entryOff + 24 > buf.Length)
            {
                break;
            }

            int diskNum = (int)(buf.ReadU32LE(entryOff) ?? uint.MaxValue);
            ulong startOffset = buf.ReadU64LE(entryOff + 8) ?? 0;
            ulong extentLen = buf.ReadU64LE(entryOff + 16) ?? 0;

            if (diskNum < 0 || extentLen == 0)
            {
                continue;
            }

            if (!map.TryGetValue(diskNum, out List<VolumeExtentMeta>? list))
            {
                list = [];
                map[diskNum] = list;
            }

            list.Add(new VolumeExtentMeta
            {
                DiskNumber = diskNum,
                VolumePath = volumePathNoSlash,
                MountRoot = mountRoot,
                StartOffset = startOffset,
                Length = extentLen
            });
        }
    }

    private static void TryEnrichPhysicalRaw(
        string rawPath,
        ulong size,
        uint blockSize,
        List<VolumeExtentMeta> volumes,
        Dictionary<string, DriveInfo> driveMap,
        ref TableScheme scheme,
        ref List<PartitionItem> items,
        ref string? diagnostic)
    {
        try
        {
            using Win32RawDiskIO io = new(rawPath, AccessMode.ReadOnly, size, blockSize);
            ParsedPartitionTable table = PartitionTableEngine.ReadTable(io);
            scheme = table.Scheme;

            if (table.Scheme == TableScheme.CorruptedGpt)
            {
                diagnostic = table.CorruptionNote ?? "GPT破損を検出しました。復元ウィザードで確認できます。";
                return;
            }

            if (table.Scheme == TableScheme.Uninitialized)
            {
                diagnostic = "未初期化ディスクです。GPT/MBRで初期化するか復元ウィザードを使用できます。";
                return;
            }

            List<PartitionItem> merged = [];
            for (int idx = 0; idx < table.Records.Count; idx++)
            {
                PartitionItem item = BuildItemFromRaw(io, idx, table.Records[idx]);
                MergeVolumeMeta(item, volumes, driveMap, blockSize);
                merged.Add(item);
            }

            items = merged;
        }
        catch (Exception ex)
        {
            SettingsService.AppendLogFile($"Raw 読み取りフォールバック ({rawPath}): {ex.Message}");
        }
    }

    private static void MergeVolumeMeta(
        PartitionItem item,
        List<VolumeExtentMeta> volumes,
        Dictionary<string, DriveInfo> driveMap,
        uint blockSize)
    {
        VolumeExtentMeta? match = volumes.FirstOrDefault(v =>
            v.StartOffset == item.StartOffsetBytes
            || Math.Abs((long)v.StartOffset - (long)item.StartOffsetBytes) < (long)blockSize * 8);

        if (match == null)
        {
            return;
        }

        item.SliceId = match.VolumePath;
        if (string.IsNullOrWhiteSpace(match.MountRoot))
        {
            return;
        }

        item.MountPoint = match.MountRoot;
        if (driveMap.TryGetValue(match.MountRoot, out DriveInfo? drv) && drv.IsReady)
        {
            item.UsedBytes = (ulong)Math.Max(0L, drv.TotalSize - drv.TotalFreeSpace);
            if (!string.IsNullOrWhiteSpace(drv.VolumeLabel) && string.IsNullOrWhiteSpace(item.Label))
            {
                item.Label = drv.VolumeLabel;
            }
        }
    }

    private static List<PartitionItem> BuildFallbackPartitions(
        List<VolumeExtentMeta> volumes,
        Dictionary<string, DriveInfo> driveMap)
    {
        List<PartitionItem> list = [];

        foreach (VolumeExtentMeta vol in volumes.OrderBy(v => v.StartOffset))
        {
            FilesystemKind fs = FilesystemKind.Unknown;
            string label = "Volume";
            ulong? usedBytes = null;

            if (!string.IsNullOrWhiteSpace(vol.MountRoot) && driveMap.TryGetValue(vol.MountRoot, out DriveInfo? drv) && drv.IsReady)
            {
                fs = MapDriveFormat(drv.DriveFormat, FilesystemKind.Unknown);
                label = string.IsNullOrWhiteSpace(drv.VolumeLabel) ? fs.ToRawName() : drv.VolumeLabel;
                usedBytes = (ulong)Math.Max(0L, drv.TotalSize - drv.TotalFreeSpace);
            }

            list.Add(new PartitionItem
            {
                Id = $"vol-{vol.DiskNumber}-{vol.StartOffset}",
                SliceId = vol.VolumePath,
                Label = label,
                Filesystem = fs,
                StartOffsetBytes = vol.StartOffset,
                SizeBytes = vol.Length,
                UsedBytes = usedBytes,
                MountPoint = vol.MountRoot,
                TypeGuid = GptGuid.TypeGuid(fs),
                PartGuid = Guid.NewGuid().ToString("D").ToUpperInvariant(),
                MbrTypeCode = GptGuid.MbrCode(fs),
                SlotStatus = PartitionSlotStatus.Existing
            });
        }

        return list;
    }

    private static PartitionItem BuildItemFromRaw(IRandomAccessDiskIO io, int index, RawPartitionRecord rec)
    {
        ulong blk = io.LogicalBlockSize;
        ulong startBytes = rec.StartLBA * blk;
        ulong sizeBytes = (rec.EndLBA >= rec.StartLBA ? (rec.EndLBA - rec.StartLBA + 1) : 0) * blk;

        FilesystemKind fs = GuessFilesystem(rec.TypeGuid, rec.MbrTypeCode);
        string label = rec.Name;
        ulong? usedBytes = null;
        string? healthNote = BuildTypeGuidNote(rec.TypeGuid);

        if (sizeBytes >= 4096 && startBytes + sizeBytes <= io.TotalSizeBytes)
        {
            InspectSliceMetadata(io, startBytes, sizeBytes, ref fs, ref label, ref usedBytes, ref healthNote);
        }

        if (string.IsNullOrWhiteSpace(label))
        {
            label = fs.ToRawName();
        }

        return new PartitionItem
        {
            Id = $"raw-{index}-{rec.StartLBA}",
            Label = label,
            Filesystem = fs,
            StartOffsetBytes = startBytes,
            SizeBytes = sizeBytes,
            UsedBytes = usedBytes,
            TypeGuid = rec.TypeGuid,
            PartGuid = rec.PartGuid,
            MbrTypeCode = rec.MbrTypeCode,
            IsBootableFlag = rec.IsBootable,
            SlotStatus = PartitionSlotStatus.Existing,
            HealthNote = healthNote
        };
    }

    private static void InspectSliceMetadata(
        IRandomAccessDiskIO io,
        ulong startBytes,
        ulong sizeBytes,
        ref FilesystemKind fs,
        ref string label,
        ref ulong? usedBytes,
        ref string? healthNote)
    {
        try
        {
            using SliceDiskIO slice = new(io, startBytes, sizeBytes);

            NtfsInspectionInfo? ntfs = NtfsFilesystemEngine.Inspect(slice);
            if (ntfs != null)
            {
                fs = FilesystemKind.Ntfs;
                if (!string.IsNullOrWhiteSpace(ntfs.Label)) label = ntfs.Label;
                usedBytes = ntfs.UsedBytes;
                healthNote = ntfs.IsDirty ? $"NTFS v{ntfs.VersionText} (Dirty Flag)" : $"NTFS v{ntfs.VersionText}";
                return;
            }

            ExtInspectionInfo? ext = ExtFilesystemEngine.Inspect(slice);
            if (ext != null)
            {
                fs = ext.Kind;
                if (!string.IsNullOrWhiteSpace(ext.Label)) label = ext.Label;
                usedBytes = ext.UsedBytes;
                healthNote = ext.HasJournal ? $"{ext.Kind.ToRawName()} (Journal 有効)" : ext.Kind.ToRawName();
                return;
            }

            FatInspectionInfo? fat = FatExfatEngine.Inspect(slice);
            if (fat != null)
            {
                fs = fat.Kind;
                if (!string.IsNullOrWhiteSpace(fat.Label)) label = fat.Label;
                return;
            }

            OtherFsInspectionInfo? other = OtherFilesystemInspector.Inspect(slice);
            if (other != null)
            {
                fs = other.Kind;
                if (string.IsNullOrWhiteSpace(label)) label = other.Label;
                healthNote = other.DetailNote;
            }
        }
        catch
        {
            // Keep partition table fallback metadata if slice read fails.
        }
    }

    private static Dictionary<string, DriveInfo> BuildDriveInfoMap()
    {
        Dictionary<string, DriveInfo> map = new(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (DriveInfo drv in DriveInfo.GetDrives())
            {
                map[drv.Name] = drv;
            }
        }
        catch
        {
            // Ignore transient drive query errors.
        }

        return map;
    }

    private static string MapBusType(uint busType) => busType switch
    {
        1 => "SCSI",
        3 => "ATA",
        7 => "USB",
        8 => "RAID",
        10 => "SAS",
        11 => "SATA",
        12 => "SD",
        13 => "MMC",
        14 => "Virtual",
        15 => "File-Backed Virtual",
        17 => "NVMe",
        _ => "Disk"
    };

    private static FilesystemKind MapDriveFormat(string driveFormat, FilesystemKind fallback) => driveFormat.ToUpperInvariant() switch
    {
        "NTFS" => FilesystemKind.Ntfs,
        "EXFAT" => FilesystemKind.Exfat,
        "FAT32" => FilesystemKind.Fat32,
        "REFS" => FilesystemKind.Refs,
        _ => fallback
    };

    private static FilesystemKind GuessFilesystem(string typeGuid, byte mbrCode)
    {
        string upper = typeGuid.Trim('{', '}').ToUpperInvariant();
        if (upper == GptGuid.EfiSystem) return FilesystemKind.EfiSystem;
        if (upper == GptGuid.AppleApfs) return FilesystemKind.Apfs;
        if (upper == GptGuid.AppleHfsPlus) return FilesystemKind.HfsPlus;
        if (upper == GptGuid.LinuxFilesystem) return FilesystemKind.Ext3;

        return mbrCode switch
        {
            0xEF => FilesystemKind.EfiSystem,
            0x83 => FilesystemKind.Ext3,
            0xAF => FilesystemKind.Apfs,
            0x0B or 0x0C => FilesystemKind.Fat32,
            _ => FilesystemKind.Unknown
        };
    }

    private static string? BuildTypeGuidNote(string typeGuid) => typeGuid.Trim('{', '}').ToUpperInvariant() switch
    {
        GptGuid.MsReserved => "Microsoft 予約パーティション (MSR)",
        GptGuid.WinRecovery => "Windows 回復パーティション",
        GptGuid.EfiSystem => "EFI システムパーティション",
        _ => null
    };

    private sealed class VolumeExtentMeta
    {
        public int DiskNumber { get; init; }
        public string VolumePath { get; init; } = string.Empty;
        public string? MountRoot { get; init; }
        public ulong StartOffset { get; init; }
        public ulong Length { get; init; }
    }

    private static class Win32StorageApi
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            byte[] lpInBuffer,
            uint nInBufferSize,
            [Out] byte[] lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetVolumePathNamesForVolumeNameW(
            string lpszVolumeName,
            [Out] char[] lpszVolumePathNames,
            uint cchBufferLength,
            out uint lpcchReturnLength);
    }
}
