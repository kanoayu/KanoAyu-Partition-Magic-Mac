using System.Text.Json;
using System.Text.Json.Serialization;

namespace KanoAyuPartitionMagic.Models;

public enum DiskTargetKind
{
    PhysicalDisk,
    DiskImage
}

public enum ProtectionMode
{
    Writable,
    ProtectedSystem,
    ManualLock
}

public enum TableScheme
{
    Gpt,
    Mbr,
    Uninitialized,
    CorruptedGpt
}

public enum FilesystemKind
{
    Apfs,
    HfsPlus,
    Exfat,
    Fat32,
    Ntfs,
    Refs,
    Ext3,
    Ext2,
    Ext4,
    EfiSystem,
    FreeSpace,
    Unknown
}

public enum PartitionSlotStatus
{
    Existing,
    PendingCreate,
    PendingFormat,
    PendingMove,
    PendingResize,
    PendingRecover,
    Unallocated
}

public enum BootFlagState
{
    NonBootable,
    Bootable
}

public enum AlertSeverity
{
    Info,
    Error
}

public static class EnumLabelExtensions
{
    public static string ToRawName(this TableScheme scheme) => scheme switch
    {
        TableScheme.Gpt => "GPT",
        TableScheme.Mbr => "MBR",
        TableScheme.Uninitialized => "未初期化",
        TableScheme.CorruptedGpt => "GPT破損",
        _ => "未初期化"
    };

    public static string ToRawName(this FilesystemKind kind) => kind switch
    {
        FilesystemKind.Apfs => "APFS",
        FilesystemKind.HfsPlus => "HFS+",
        FilesystemKind.Exfat => "ExFAT",
        FilesystemKind.Fat32 => "FAT32",
        FilesystemKind.Ntfs => "NTFS",
        FilesystemKind.Refs => "ReFS",
        FilesystemKind.Ext3 => "EXT3",
        FilesystemKind.Ext2 => "EXT2",
        FilesystemKind.Ext4 => "EXT4",
        FilesystemKind.EfiSystem => "EFI",
        FilesystemKind.FreeSpace => "未割り当て",
        _ => "不明"
    };

    public static string ToDisplayName(this FilesystemKind kind) => kind switch
    {
        FilesystemKind.Apfs => "APFS (macOS)",
        FilesystemKind.HfsPlus => "Mac OS拡張 (HFS+)",
        FilesystemKind.Exfat => "ExFAT (Win/Mac共通)",
        FilesystemKind.Fat32 => "FAT32 (USB互換・32GB超対応)",
        FilesystemKind.Ntfs => "NTFS (Windows標準)",
        FilesystemKind.Refs => "ReFS (Windows Resilient FS)",
        FilesystemKind.Ext3 => "Linux EXT3",
        FilesystemKind.Ext2 => "Linux EXT2",
        FilesystemKind.Ext4 => "Linux EXT4",
        FilesystemKind.EfiSystem => "EFI システム",
        FilesystemKind.FreeSpace => "未割り当て領域",
        _ => "不明 / RAW"
    };

    public static bool CanFormatInApp(this FilesystemKind kind) => kind switch
    {
        FilesystemKind.Ntfs => true,
        FilesystemKind.Exfat => true,
        FilesystemKind.Fat32 => true,
        FilesystemKind.Ext3 => true,
        _ => false
    };

    public static bool CanBrowseInApp(this FilesystemKind kind) => kind switch
    {
        FilesystemKind.Ntfs => true,
        FilesystemKind.Ext3 => true,
        FilesystemKind.Ext2 => true,
        FilesystemKind.Ext4 => true,
        FilesystemKind.Fat32 => true,
        FilesystemKind.Exfat => true,
        _ => false
    };

    public static IReadOnlyList<FilesystemKind> CreatableOptions { get; } =
    [
        FilesystemKind.Ntfs,
        FilesystemKind.Exfat,
        FilesystemKind.Fat32,
        FilesystemKind.Ext3
    ];
}

public sealed class PartitionItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("bsdSliceId")]
    public string? SliceId { get; set; }

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("filesystem")]
    public FilesystemKind Filesystem { get; set; } = FilesystemKind.Unknown;

    [JsonPropertyName("startOffsetBytes")]
    public ulong StartOffsetBytes { get; set; }

    [JsonPropertyName("sizeBytes")]
    public ulong SizeBytes { get; set; }

    [JsonPropertyName("usedBytes")]
    public ulong? UsedBytes { get; set; }

    [JsonPropertyName("mountPoint")]
    public string? MountPoint { get; set; }

    [JsonPropertyName("typeGuid")]
    public string TypeGuid { get; set; } = string.Empty;

    [JsonPropertyName("partGuid")]
    public string PartGuid { get; set; } = string.Empty;

    [JsonPropertyName("mbrTypeCode")]
    public byte MbrTypeCode { get; set; }

    [JsonPropertyName("isBootableFlag")]
    public bool IsBootableFlag { get; set; }

    [JsonPropertyName("slotStatus")]
    public PartitionSlotStatus SlotStatus { get; set; } = PartitionSlotStatus.Existing;

    [JsonPropertyName("healthNote")]
    public string? HealthNote { get; set; }

    [JsonIgnore]
    public ulong EndOffsetBytes => StartOffsetBytes + SizeBytes;

    [JsonIgnore]
    public ulong? FreeBytes => (UsedBytes.HasValue && SizeBytes >= UsedBytes.Value)
        ? SizeBytes - UsedBytes.Value
        : null;

    [JsonIgnore]
    public bool IsUnallocated => Filesystem == FilesystemKind.FreeSpace || SlotStatus == PartitionSlotStatus.Unallocated;

    [JsonIgnore]
    public bool IsPendingSlot => SlotStatus != PartitionSlotStatus.Existing && SlotStatus != PartitionSlotStatus.Unallocated;

    [JsonIgnore]
    public string FilesystemRaw => Filesystem.ToRawName();

    [JsonIgnore]
    public string FilesystemDisplay => Filesystem.ToDisplayName();

    [JsonIgnore]
    public string SizeFormatted => ByteFormatter.Format(SizeBytes);

    [JsonIgnore]
    public string MetadataSummary
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(MountPoint) && UsedBytes.HasValue)
            {
                return $"{MountPoint}  •  使用: {ByteFormatter.Format(UsedBytes.Value)}";
            }

            if (UsedBytes.HasValue)
            {
                return $"使用: {ByteFormatter.Format(UsedBytes.Value)}";
            }

            return MountPoint ?? string.Empty;
        }
    }

    public PartitionItem Clone() => new()
    {
        Id = Id,
        SliceId = SliceId,
        Label = Label,
        Filesystem = Filesystem,
        StartOffsetBytes = StartOffsetBytes,
        SizeBytes = SizeBytes,
        UsedBytes = UsedBytes,
        MountPoint = MountPoint,
        TypeGuid = TypeGuid,
        PartGuid = PartGuid,
        MbrTypeCode = MbrTypeCode,
        IsBootableFlag = IsBootableFlag,
        SlotStatus = SlotStatus,
        HealthNote = HealthNote
    };
}

public sealed class DiskDevice
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("displayName")]
    public string DisplayName { get; set; } = string.Empty;

    [JsonPropertyName("targetKind")]
    public DiskTargetKind TargetKind { get; set; }

    [JsonPropertyName("devicePath")]
    public string DevicePath { get; set; } = string.Empty;

    [JsonPropertyName("rawDevicePath")]
    public string RawDevicePath { get; set; } = string.Empty;

    [JsonPropertyName("mediaName")]
    public string MediaName { get; set; } = string.Empty;

    [JsonPropertyName("busProtocol")]
    public string BusProtocol { get; set; } = string.Empty;

    [JsonPropertyName("totalSizeBytes")]
    public ulong TotalSizeBytes { get; set; }

    [JsonPropertyName("logicalBlockSize")]
    public uint LogicalBlockSize { get; set; } = 512;

    [JsonPropertyName("tableScheme")]
    public TableScheme TableScheme { get; set; } = TableScheme.Uninitialized;

    [JsonPropertyName("protectionMode")]
    public ProtectionMode ProtectionMode { get; set; } = ProtectionMode.Writable;

    [JsonPropertyName("partitions")]
    public List<PartitionItem> Partitions { get; set; } = [];

    [JsonPropertyName("diagnosticMessage")]
    public string? DiagnosticMessage { get; set; }

    [JsonIgnore]
    public int? DiskNumber { get; set; }

    [JsonIgnore]
    public bool IsWritable => ProtectionMode == ProtectionMode.Writable;

    [JsonIgnore]
    public bool IsSystemProtected => ProtectionMode == ProtectionMode.ProtectedSystem;

    [JsonIgnore]
    public bool IsManualLocked => ProtectionMode == ProtectionMode.ManualLock;

    [JsonIgnore]
    public bool CanCorruptInTestLab => TargetKind == DiskTargetKind.DiskImage;

    [JsonIgnore]
    public string SizeFormatted => ByteFormatter.Format(TotalSizeBytes);

    [JsonIgnore]
    public string SchemeLabel => TableScheme.ToRawName();

    [JsonIgnore]
    public string SubtitleText
    {
        get
        {
            string baseText = $"{SizeFormatted} • {SchemeLabel}";
            if (IsSystemProtected)
            {
                return $"{baseText} • 🔒システム保護";
            }

            if (IsManualLocked)
            {
                return $"{baseText} • 🔒手動ロック";
            }

            return baseText;
        }
    }
}

public static class ByteFormatter
{
    public static string Format(ulong bytes)
    {
        const double KiB = 1024.0;
        const double MiB = KiB * 1024.0;
        const double GiB = MiB * 1024.0;
        const double TiB = GiB * 1024.0;

        if (bytes >= TiB)
        {
            return $"{bytes / TiB:0.00} TB";
        }

        if (bytes >= GiB)
        {
            return $"{bytes / GiB:0.00} GB";
        }

        if (bytes >= MiB)
        {
            return $"{bytes / MiB:0.0} MB";
        }

        if (bytes >= KiB)
        {
            return $"{bytes / KiB:0.0} KB";
        }

        return $"{bytes} B";
    }

    public static ulong AlignDown(ulong value, ulong alignment)
    {
        if (alignment == 0)
        {
            return value;
        }

        return (value / alignment) * alignment;
    }

    public static ulong AlignUp(ulong value, ulong alignment)
    {
        if (alignment == 0)
        {
            return value;
        }

        ulong rem = value % alignment;
        if (rem == 0)
        {
            return value;
        }

        return value + (alignment - rem);
    }
}
