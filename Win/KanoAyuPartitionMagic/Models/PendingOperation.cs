using System.Text.Json.Serialization;

namespace KanoAyuPartitionMagic.Models;

public enum BackupOption
{
    SaveBeforeApply,
    SkipBackup
}

public enum OperationKind
{
    InitTable,
    CreatePartition,
    DeletePartition,
    FormatPartition,
    RenameLabel,
    MovePartition,
    ResizePartition,
    RecoverTable
}

public static class OperationKindExtensions
{
    public static string ToRawName(this OperationKind kind) => kind switch
    {
        OperationKind.InitTable => "テーブル初期化",
        OperationKind.CreatePartition => "新規作成",
        OperationKind.DeletePartition => "削除",
        OperationKind.FormatPartition => "フォーマット",
        OperationKind.RenameLabel => "ラベル変更",
        OperationKind.MovePartition => "移動",
        OperationKind.ResizePartition => "サイズ変更",
        OperationKind.RecoverTable => "パーティション復元",
        _ => "不明"
    };
}

public sealed class RecoveryPartitionSpec
{
    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("filesystem")]
    public FilesystemKind Filesystem { get; set; } = FilesystemKind.Unknown;

    [JsonPropertyName("startOffsetBytes")]
    public ulong StartOffsetBytes { get; set; }

    [JsonPropertyName("sizeBytes")]
    public ulong SizeBytes { get; set; }

    [JsonPropertyName("typeGuid")]
    public string TypeGuid { get; set; } = string.Empty;

    [JsonPropertyName("mbrTypeCode")]
    public byte MbrTypeCode { get; set; }
}

public sealed class PendingDiskOperation
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString().ToUpperInvariant();

    [JsonPropertyName("diskId")]
    public string DiskId { get; set; } = string.Empty;

    [JsonPropertyName("targetKind")]
    public DiskTargetKind TargetKind { get; set; }

    [JsonPropertyName("rawDevicePath")]
    public string RawDevicePath { get; set; } = string.Empty;

    [JsonPropertyName("bsdDiskName")]
    public string BsdDiskName { get; set; } = string.Empty;

    [JsonPropertyName("logicalBlockSize")]
    public uint LogicalBlockSize { get; set; } = 512;

    [JsonPropertyName("totalDiskBytes")]
    public ulong TotalDiskBytes { get; set; }

    [JsonPropertyName("kind")]
    public OperationKind Kind { get; set; }

    [JsonPropertyName("summaryText")]
    public string SummaryText { get; set; } = string.Empty;

    [JsonPropertyName("targetPartitionId")]
    public string? TargetPartitionId { get; set; }

    [JsonPropertyName("targetSliceId")]
    public string? TargetSliceId { get; set; }

    [JsonPropertyName("targetStartBytes")]
    public ulong? TargetStartBytes { get; set; }

    [JsonPropertyName("targetSizeBytes")]
    public ulong? TargetSizeBytes { get; set; }

    [JsonPropertyName("newStartBytes")]
    public ulong? NewStartBytes { get; set; }

    [JsonPropertyName("newSizeBytes")]
    public ulong? NewSizeBytes { get; set; }

    [JsonPropertyName("newLabel")]
    public string? NewLabel { get; set; }

    [JsonPropertyName("newFilesystem")]
    public FilesystemKind? NewFilesystem { get; set; }

    [JsonPropertyName("newTableScheme")]
    public TableScheme? NewTableScheme { get; set; }

    [JsonPropertyName("recoveredSpecs")]
    public List<RecoveryPartitionSpec>? RecoveredSpecs { get; set; }

    [JsonIgnore]
    public string KindDisplay => Kind.ToRawName();
}

public sealed class ExecutionBatchPlan
{
    [JsonPropertyName("schemaVersion")]
    public string SchemaVersion { get; set; } = "1.0";

    [JsonPropertyName("createdAtIso")]
    public string CreatedAtIso { get; set; } = DateTimeOffset.UtcNow.ToString("O");

    [JsonPropertyName("diskId")]
    public string DiskId { get; set; } = string.Empty;

    [JsonPropertyName("targetKind")]
    public DiskTargetKind TargetKind { get; set; }

    [JsonPropertyName("rawDevicePath")]
    public string RawDevicePath { get; set; } = string.Empty;

    [JsonPropertyName("bsdDiskName")]
    public string BsdDiskName { get; set; } = string.Empty;

    [JsonPropertyName("totalDiskBytes")]
    public ulong TotalDiskBytes { get; set; }

    [JsonPropertyName("logicalBlockSize")]
    public uint LogicalBlockSize { get; set; } = 512;

    [JsonPropertyName("backupFilePath")]
    public string? BackupFilePath { get; set; }

    [JsonPropertyName("operations")]
    public List<PendingDiskOperation> Operations { get; set; } = [];
}

public sealed class PtBackupArchive
{
    [JsonPropertyName("schemaVersion")]
    public string SchemaVersion { get; set; } = "1.0";

    [JsonPropertyName("createdAtIso")]
    public string CreatedAtIso { get; set; } = DateTimeOffset.UtcNow.ToString("O");

    [JsonPropertyName("sourceIdentifier")]
    public string SourceIdentifier { get; set; } = string.Empty;

    [JsonPropertyName("totalSizeBytes")]
    public ulong TotalSizeBytes { get; set; }

    [JsonPropertyName("logicalBlockSize")]
    public uint LogicalBlockSize { get; set; } = 512;

    [JsonPropertyName("headOffsetBytes")]
    public ulong HeadOffsetBytes { get; set; }

    [JsonPropertyName("headBase64")]
    public string HeadBase64 { get; set; } = string.Empty;

    [JsonPropertyName("tailOffsetBytes")]
    public ulong TailOffsetBytes { get; set; }

    [JsonPropertyName("tailBase64")]
    public string TailBase64 { get; set; } = string.Empty;
}

public enum LogLevel
{
    Info,
    Error
}

public sealed class ExecutionLogEntry
{
    public Guid Id { get; } = Guid.NewGuid();
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.Now;
    public string Message { get; init; } = string.Empty;
    public LogLevel Level { get; init; } = LogLevel.Info;
    public bool IsError => Level == LogLevel.Error;
    public string FormattedLine => $"[{Timestamp:HH:mm:ss}] {Message}";
}
