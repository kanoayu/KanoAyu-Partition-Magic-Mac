using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KanoAyuPartitionMagic.Models;

public static class KapmJsonOptions
{
    public static JsonSerializerOptions Compact { get; } = CreateOptions(JsonIndentMode.Compact);
    public static JsonSerializerOptions Indented { get; } = CreateOptions(JsonIndentMode.Indented);

    private enum JsonIndentMode
    {
        Compact,
        Indented
    }

    private static JsonSerializerOptions CreateOptions(JsonIndentMode mode)
    {
        JsonSerializerOptions options = new()
        {
            WriteIndented = mode == JsonIndentMode.Indented,
            PropertyNameCaseInsensitive = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        options.Converters.Add(new DiskTargetKindConverter());
        options.Converters.Add(new ProtectionModeConverter());
        options.Converters.Add(new TableSchemeConverter());
        options.Converters.Add(new FilesystemKindConverter());
        options.Converters.Add(new OperationKindConverter());
        options.Converters.Add(new PartitionSlotStatusConverter());
        return options;
    }
}

internal sealed class DiskTargetKindConverter : JsonConverter<DiskTargetKind>
{
    public override DiskTargetKind Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string raw = reader.GetString() ?? string.Empty;
        return raw.Equals("diskImage", StringComparison.OrdinalIgnoreCase)
            ? DiskTargetKind.DiskImage
            : DiskTargetKind.PhysicalDisk;
    }

    public override void Write(Utf8JsonWriter writer, DiskTargetKind value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value == DiskTargetKind.DiskImage ? "diskImage" : "physicalDisk");
    }
}

internal sealed class ProtectionModeConverter : JsonConverter<ProtectionMode>
{
    public override ProtectionMode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string raw = reader.GetString() ?? string.Empty;
        if (raw.Equals("protectedSystem", StringComparison.OrdinalIgnoreCase))
        {
            return ProtectionMode.ProtectedSystem;
        }

        if (raw.Equals("manualLock", StringComparison.OrdinalIgnoreCase))
        {
            return ProtectionMode.ManualLock;
        }

        return ProtectionMode.Writable;
    }

    public override void Write(Utf8JsonWriter writer, ProtectionMode value, JsonSerializerOptions options)
    {
        string text = value switch
        {
            ProtectionMode.ProtectedSystem => "protectedSystem",
            ProtectionMode.ManualLock => "manualLock",
            _ => "writable"
        };
        writer.WriteStringValue(text);
    }
}

internal sealed class TableSchemeConverter : JsonConverter<TableScheme>
{
    public override TableScheme Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string raw = reader.GetString() ?? string.Empty;
        return raw switch
        {
            "GPT" or "gpt" or "Gpt" => TableScheme.Gpt,
            "MBR" or "mbr" or "Mbr" => TableScheme.Mbr,
            "GPT破損" or "corruptedGpt" or "CorruptedGpt" => TableScheme.CorruptedGpt,
            _ => TableScheme.Uninitialized
        };
    }

    public override void Write(Utf8JsonWriter writer, TableScheme value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToRawName());
    }
}

internal sealed class FilesystemKindConverter : JsonConverter<FilesystemKind>
{
    public override FilesystemKind Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string raw = reader.GetString() ?? string.Empty;
        return raw switch
        {
            "APFS" or "apfs" or "Apfs" => FilesystemKind.Apfs,
            "HFS+" or "hfsPlus" or "HfsPlus" => FilesystemKind.HfsPlus,
            "ExFAT" or "exfat" or "Exfat" => FilesystemKind.Exfat,
            "FAT32" or "fat32" or "Fat32" => FilesystemKind.Fat32,
            "NTFS" or "ntfs" or "Ntfs" => FilesystemKind.Ntfs,
            "ReFS" or "refs" or "Refs" => FilesystemKind.Refs,
            "EXT3" or "ext3" or "Ext3" => FilesystemKind.Ext3,
            "EXT2" or "ext2" or "Ext2" => FilesystemKind.Ext2,
            "EXT4" or "ext4" or "Ext4" => FilesystemKind.Ext4,
            "EFI" or "efiSystem" or "EfiSystem" => FilesystemKind.EfiSystem,
            "未割り当て" or "freeSpace" or "FreeSpace" => FilesystemKind.FreeSpace,
            _ => FilesystemKind.Unknown
        };
    }

    public override void Write(Utf8JsonWriter writer, FilesystemKind value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToRawName());
    }
}

internal sealed class OperationKindConverter : JsonConverter<OperationKind>
{
    public override OperationKind Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string raw = reader.GetString() ?? string.Empty;
        return raw switch
        {
            "テーブル初期化" or "initTable" or "InitTable" => OperationKind.InitTable,
            "新規作成" or "createPartition" or "CreatePartition" => OperationKind.CreatePartition,
            "削除" or "deletePartition" or "DeletePartition" => OperationKind.DeletePartition,
            "フォーマット" or "formatPartition" or "FormatPartition" => OperationKind.FormatPartition,
            "ラベル変更" or "renameLabel" or "RenameLabel" => OperationKind.RenameLabel,
            "移動" or "movePartition" or "MovePartition" => OperationKind.MovePartition,
            "サイズ変更" or "resizePartition" or "ResizePartition" => OperationKind.ResizePartition,
            "パーティション復元" or "recoverTable" or "RecoverTable" => OperationKind.RecoverTable,
            _ => OperationKind.InitTable
        };
    }

    public override void Write(Utf8JsonWriter writer, OperationKind value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToRawName());
    }
}

internal sealed class PartitionSlotStatusConverter : JsonConverter<PartitionSlotStatus>
{
    public override PartitionSlotStatus Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string raw = reader.GetString() ?? string.Empty;
        if (Enum.TryParse(raw, ignoreCase: true, out PartitionSlotStatus parsed))
        {
            return parsed;
        }

        return PartitionSlotStatus.Existing;
    }

    public override void Write(Utf8JsonWriter writer, PartitionSlotStatus value, JsonSerializerOptions options)
    {
        string name = value.ToString();
        string camel = char.ToLowerInvariant(name[0]) + name[1..];
        writer.WriteStringValue(camel);
    }
}
