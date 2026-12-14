import Foundation

enum BackupOption: String, Codable, Sendable {
    case saveBeforeApply
    case skipBackup
}

enum OperationKind: String, Codable, Sendable {
    case initTable = "テーブル初期化"
    case createPartition = "新規作成"
    case deletePartition = "削除"
    case formatPartition = "フォーマット"
    case renameLabel = "ラベル変更"
    case movePartition = "移動"
    case resizePartition = "サイズ変更"
    case recoverTable = "パーティション復元"
}

struct RecoveryPartitionSpec: Codable, Hashable, Sendable {
    var label: String
    var filesystem: FilesystemKind
    var startOffsetBytes: UInt64
    var sizeBytes: UInt64
    var typeGuid: String
    var mbrTypeCode: UInt8
}

struct PendingDiskOperation: Identifiable, Codable, Hashable, Sendable {
    let id: UUID
    let diskId: String
    let targetKind: DiskTargetKind
    let rawDevicePath: String
    let bsdDiskName: String
    let logicalBlockSize: UInt32
    let totalDiskBytes: UInt64
    let kind: OperationKind
    var summaryText: String

    var targetPartitionId: String?
    var targetSliceId: String?
    var targetStartBytes: UInt64?
    var targetSizeBytes: UInt64?
    var newStartBytes: UInt64?
    var newSizeBytes: UInt64?
    var newLabel: String?
    var newFilesystem: FilesystemKind?
    var newTableScheme: TableScheme?
    var recoveredSpecs: [RecoveryPartitionSpec]?
}

struct ExecutionBatchPlan: Codable, Sendable {
    let schemaVersion: String
    let createdAtIso: String
    let diskId: String
    let targetKind: DiskTargetKind
    let rawDevicePath: String
    let bsdDiskName: String
    let totalDiskBytes: UInt64
    let logicalBlockSize: UInt32
    let backupFilePath: String?
    let operations: [PendingDiskOperation]
}

struct PtBackupArchive: Codable, Sendable {
    let schemaVersion: String
    let createdAtIso: String
    let sourceIdentifier: String
    let totalSizeBytes: UInt64
    let logicalBlockSize: UInt32
    let headOffsetBytes: UInt64
    let headBase64: String
    let tailOffsetBytes: UInt64
    let tailBase64: String
}

enum LogLevel: Sendable {
    case info
    case error
}

struct ExecutionLogEntry: Identifiable, Sendable {
    let id = UUID()
    let timestamp: Date
    let message: String
    let level: LogLevel
}
