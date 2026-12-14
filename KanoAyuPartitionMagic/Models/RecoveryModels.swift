import Foundation

enum ScanDepth: String, CaseIterable, Codable, Sendable, Identifiable {
    case quick = "クイックスキャン (推奨・高速)"
    case deep = "ディープスキャン (精密・全セクタ)"

    var id: String { rawValue }
}

enum RecoveryConfidence: Int, Codable, Comparable, Sendable {
    case lowSignature = 1
    case mediumBootSector = 2
    case highBackupBoot = 3
    case exactBackupGpt = 4

    static func < (lhs: RecoveryConfidence, rhs: RecoveryConfidence) -> Bool {
        lhs.rawValue < rhs.rawValue
    }

    var badgeText: String {
        switch self {
        case .exactBackupGpt: return "バックアップGPT完全一致"
        case .highBackupBoot: return "バックアップブートから復元"
        case .mediumBootSector: return "ブートセクタ検出"
        case .lowSignature: return "署名スキャン検出"
        }
    }
}

struct PreviewFileEntry: Identifiable, Codable, Hashable, Sendable {
    let id: String
    let name: String
    let isDirectory: Bool
    let sizeBytes: UInt64
    let inodeOrRecord: UInt64
}

struct RecoveredCandidate: Identifiable, Codable, Hashable, Sendable {
    let id: UUID
    var filesystem: FilesystemKind
    var label: String
    var startOffsetBytes: UInt64
    var sizeBytes: UInt64
    var confidence: RecoveryConfidence
    var typeGuid: String
    var mbrTypeCode: UInt8
    var previewFiles: [PreviewFileEntry]
    var note: String
    var isSelected: Bool

    var endOffsetBytes: UInt64 {
        startOffsetBytes + sizeBytes
    }
}

struct ScanProgressInfo: Sendable {
    let fractionCompleted: Double
    let scannedBytes: UInt64
    let totalBytes: UInt64
    let foundCount: Int
    let statusText: String
}
