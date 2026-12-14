import Foundation

enum DiskTargetKind: String, Codable, Sendable {
    case physicalDisk
    case diskImage
}

enum ProtectionMode: String, Codable, Sendable {
    case writable
    case protectedSystem
}

enum TableScheme: String, Codable, CaseIterable, Sendable {
    case gpt = "GPT"
    case mbr = "MBR"
    case uninitialized = "未初期化"
    case corruptedGpt = "GPT破損"
}

enum FilesystemKind: String, Codable, CaseIterable, Sendable, Identifiable {
    case apfs = "APFS"
    case hfsPlus = "HFS+"
    case exfat = "ExFAT"
    case fat32 = "FAT32"
    case ntfs = "NTFS"
    case ext3 = "EXT3"
    case ext2 = "EXT2"
    case ext4 = "EXT4"
    case efiSystem = "EFI"
    case freeSpace = "未割り当て"
    case unknown = "不明"

    var id: String { rawValue }

    var displayName: String {
        switch self {
        case .apfs: return "APFS (macOS)"
        case .hfsPlus: return "Mac OS拡張 (HFS+)"
        case .exfat: return "ExFAT (Win/Mac共通)"
        case .fat32: return "FAT32 (互換/USB)"
        case .ntfs: return "NTFS (Windows)"
        case .ext3: return "Linux EXT3"
        case .ext2: return "Linux EXT2"
        case .ext4: return "Linux EXT4"
        case .efiSystem: return "EFI システム"
        case .freeSpace: return "未割り当て領域"
        case .unknown: return "不明 / RAW"
        }
    }

    var formattableKinds: Bool {
        switch self {
        case .apfs, .hfsPlus, .exfat, .fat32, .ntfs, .ext3:
            return true
        case .ext2, .ext4, .efiSystem, .freeSpace, .unknown:
            return false
        }
    }

    var supportsInAppBrowse: Bool {
        switch self {
        case .ntfs, .ext3, .ext2, .ext4, .fat32, .exfat:
            return true
        default:
            return false
        }
    }

    static var creatableOptions: [FilesystemKind] {
        [.ntfs, .ext3, .exfat, .fat32, .apfs, .hfsPlus]
    }
}

enum PartitionSlotStatus: String, Codable, Sendable {
    case existing
    case pendingCreate
    case pendingFormat
    case pendingMove
    case pendingResize
    case pendingRecover
    case unallocated
}

struct PartitionItem: Identifiable, Codable, Hashable, Sendable {
    let id: String
    var bsdSliceId: String?
    var label: String
    var filesystem: FilesystemKind
    var startOffsetBytes: UInt64
    var sizeBytes: UInt64
    var usedBytes: UInt64?
    var mountPoint: String?
    var typeGuid: String
    var partGuid: String
    var mbrTypeCode: UInt8
    var isBootableFlag: Bool
    var slotStatus: PartitionSlotStatus
    var healthNote: String?

    var endOffsetBytes: UInt64 {
        startOffsetBytes + sizeBytes
    }

    var freeBytes: UInt64? {
        guard let used = usedBytes, sizeBytes >= used else {
            return nil
        }

        return sizeBytes - used
    }

    var isUnallocated: Bool {
        filesystem == .freeSpace || slotStatus == .unallocated
    }
}

struct DiskDevice: Identifiable, Codable, Hashable, Sendable {
    let id: String
    var displayName: String
    var targetKind: DiskTargetKind
    var devicePath: String
    var rawDevicePath: String
    var mediaName: String
    var busProtocol: String
    var totalSizeBytes: UInt64
    var logicalBlockSize: UInt32
    var tableScheme: TableScheme
    var protectionMode: ProtectionMode
    var partitions: [PartitionItem]
    var diagnosticMessage: String?

    var isWritable: Bool {
        protectionMode == .writable
    }

    var canCorruptInTestLab: Bool {
        targetKind == .diskImage
    }
}

enum ByteFormatter {
    static func format(_ bytes: UInt64) -> String {
        let formatter = ByteCountFormatter()
        formatter.countStyle = .binary
        formatter.allowedUnits = [.useBytes, .useKB, .useMB, .useGB, .useTB]
        return formatter.string(fromByteCount: Int64(min(bytes, UInt64(Int64.max))))
    }

    static func alignDown(_ value: UInt64, to alignment: UInt64) -> UInt64 {
        guard alignment > 0 else { return value }
        return (value / alignment) * alignment
    }

    static func alignUp(_ value: UInt64, to alignment: UInt64) -> UInt64 {
        guard alignment > 0 else { return value }
        let rem = value % alignment
        if rem == 0 {
            return value
        }

        return value + (alignment - rem)
    }
}
