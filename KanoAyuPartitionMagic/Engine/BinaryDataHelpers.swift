import Foundation

enum BinaryDataError: LocalizedError {
    case outOfBounds(offset: Int, length: Int, total: Int)

    var errorDescription: String? {
        switch self {
        case let .outOfBounds(offset, length, total):
            return "バイナリアクセス範囲外です (offset=\(offset), len=\(length), total=\(total))"
        }
    }
}

extension Data {
    func readU8(at offset: Int) -> UInt8? {
        guard offset >= 0, offset < count else { return nil }
        return self[startIndex + offset]
    }

    func readU16LE(at offset: Int) -> UInt16? {
        guard offset >= 0, offset + 2 <= count else { return nil }
        let b0 = UInt16(self[startIndex + offset])
        let b1 = UInt16(self[startIndex + offset + 1]) << 8
        return b0 | b1
    }

    func readU32LE(at offset: Int) -> UInt32? {
        guard offset >= 0, offset + 4 <= count else { return nil }
        let idx = startIndex + offset
        return UInt32(self[idx])
            | (UInt32(self[idx + 1]) << 8)
            | (UInt32(self[idx + 2]) << 16)
            | (UInt32(self[idx + 3]) << 24)
    }

    func readU64LE(at offset: Int) -> UInt64? {
        guard offset >= 0, offset + 8 <= count else { return nil }
        guard let low = readU32LE(at: offset),
              let high = readU32LE(at: offset + 4) else {
            return nil
        }

        return UInt64(low) | (UInt64(high) << 32)
    }

    func readU16BE(at offset: Int) -> UInt16? {
        guard offset >= 0, offset + 2 <= count else { return nil }
        let b0 = UInt16(self[startIndex + offset]) << 8
        let b1 = UInt16(self[startIndex + offset + 1])
        return b0 | b1
    }

    func readU32BE(at offset: Int) -> UInt32? {
        guard offset >= 0, offset + 4 <= count else { return nil }
        let idx = startIndex + offset
        return (UInt32(self[idx]) << 24)
            | (UInt32(self[idx + 1]) << 16)
            | (UInt32(self[idx + 2]) << 8)
            | UInt32(self[idx + 3])
    }

    func readU64BE(at offset: Int) -> UInt64? {
        guard offset >= 0, offset + 8 <= count else { return nil }
        guard let high = readU32BE(at: offset),
              let low = readU32BE(at: offset + 4) else {
            return nil
        }

        return (UInt64(high) << 32) | UInt64(low)
    }

    func readAscii(at offset: Int, maxLength: Int) -> String {
        guard offset >= 0, offset + maxLength <= count else { return "" }
        let slice = self[(startIndex + offset)..<(startIndex + offset + maxLength)]
        let trimmed = slice.prefix { $0 != 0 }
        return String(data: Data(trimmed), encoding: .utf8) ?? ""
    }

    mutating func writeU8(_ value: UInt8, at offset: Int) {
        guard offset >= 0, offset < count else { return }
        self[startIndex + offset] = value
    }

    mutating func writeU16LE(_ value: UInt16, at offset: Int) {
        guard offset >= 0, offset + 2 <= count else { return }
        let idx = startIndex + offset
        self[idx] = UInt8(value & 0xFF)
        self[idx + 1] = UInt8((value >> 8) & 0xFF)
    }

    mutating func writeU32LE(_ value: UInt32, at offset: Int) {
        guard offset >= 0, offset + 4 <= count else { return }
        let idx = startIndex + offset
        self[idx] = UInt8(value & 0xFF)
        self[idx + 1] = UInt8((value >> 8) & 0xFF)
        self[idx + 2] = UInt8((value >> 16) & 0xFF)
        self[idx + 3] = UInt8((value >> 24) & 0xFF)
    }

    mutating func writeU64LE(_ value: UInt64, at offset: Int) {
        writeU32LE(UInt32(value & 0xFFFF_FFFF), at: offset)
        writeU32LE(UInt32((value >> 32) & 0xFFFF_FFFF), at: offset + 4)
    }

    mutating func writeU16BE(_ value: UInt16, at offset: Int) {
        guard offset >= 0, offset + 2 <= count else { return }
        let idx = startIndex + offset
        self[idx] = UInt8((value >> 8) & 0xFF)
        self[idx + 1] = UInt8(value & 0xFF)
    }

    mutating func writeU32BE(_ value: UInt32, at offset: Int) {
        guard offset >= 0, offset + 4 <= count else { return }
        let idx = startIndex + offset
        self[idx] = UInt8((value >> 24) & 0xFF)
        self[idx + 1] = UInt8((value >> 16) & 0xFF)
        self[idx + 2] = UInt8((value >> 8) & 0xFF)
        self[idx + 3] = UInt8(value & 0xFF)
    }

    mutating func writeBytes(_ bytes: Data, at offset: Int) {
        guard offset >= 0, offset + bytes.count <= count else { return }
        let range = (startIndex + offset)..<(startIndex + offset + bytes.count)
        replaceSubrange(range, with: bytes)
    }
}

enum CRC32 {
    private static let table: [UInt32] = {
        (0..<256).map { index -> UInt32 in
            var value = UInt32(index)
            for _ in 0..<8 {
                if (value & 1) != 0 {
                    value = 0xEDB88320 ^ (value >> 1)
                } else {
                    value >>= 1
                }
            }
            return value
        }
    }()

    static func compute(_ data: Data) -> UInt32 {
        var crc: UInt32 = 0xFFFF_FFFF

        for byte in data {
            let idx = Int((crc ^ UInt32(byte)) & 0xFF)
            crc = table[idx] ^ (crc >> 8)
        }

        return crc ^ 0xFFFF_FFFF
    }
}

enum GptGuid {
    static let efiSystem = "C12A7328-F81F-11D2-BA4B-00A0C93EC93B"
    static let msBasicData = "EBD0A0A2-B9E5-4433-87C0-68B6B72699C7"
    static let linuxFilesystem = "0FC63DAF-8483-4772-8E79-3D69D8477DE4"
    static let appleApfs = "7C3457EF-0000-11AA-AA11-00306543ECAC"
    static let appleHfsPlus = "48465300-0000-11AA-AA11-00306543ECAC"
    static let zeroGuid = "00000000-0000-0000-0000-000000000000"

    static func encode(_ uuidString: String) -> Data {
        guard let uuid = UUID(uuidString: uuidString) else {
            return Data(count: 16)
        }

        let tuple = uuid.uuid
        let raw = [
            tuple.0, tuple.1, tuple.2, tuple.3,
            tuple.4, tuple.5, tuple.6, tuple.7,
            tuple.8, tuple.9, tuple.10, tuple.11,
            tuple.12, tuple.13, tuple.14, tuple.15
        ]

        // GPT uses mixed-endian UUID encoding: first 3 fields LE, last 2 fields BE.
        let mixed: [UInt8] = [
            raw[3], raw[2], raw[1], raw[0],
            raw[5], raw[4],
            raw[7], raw[6],
            raw[8], raw[9], raw[10], raw[11], raw[12], raw[13], raw[14], raw[15]
        ]

        return Data(mixed)
    }

    static func decode(_ data: Data) -> String {
        guard data.count >= 16 else { return zeroGuid }

        let b = Array(data.prefix(16))
        let canonical: uuid_t = (
            b[3], b[2], b[1], b[0],
            b[5], b[4],
            b[7], b[6],
            b[8], b[9], b[10], b[11], b[12], b[13], b[14], b[15]
        )

        return UUID(uuid: canonical).uuidString.uppercased()
    }

    static func typeGuid(for fs: FilesystemKind) -> String {
        switch fs {
        case .efiSystem: return efiSystem
        case .apfs: return appleApfs
        case .hfsPlus: return appleHfsPlus
        case .ext2, .ext3, .ext4: return linuxFilesystem
        case .ntfs, .exfat, .fat32, .unknown, .freeSpace: return msBasicData
        }
    }

    static func mbrCode(for fs: FilesystemKind) -> UInt8 {
        switch fs {
        case .ntfs, .exfat: return 0x07
        case .fat32: return 0x0C
        case .efiSystem: return 0xEF
        case .ext2, .ext3, .ext4: return 0x83
        case .apfs, .hfsPlus: return 0xAF
        case .freeSpace, .unknown: return 0x00
        }
    }
}
