import Foundation

struct RawPartitionRecord: Sendable {
    let typeGuid: String
    let partGuid: String
    let startLBA: UInt64
    let endLBA: UInt64
    let attributes: UInt64
    let name: String
    let mbrTypeCode: UInt8
    let isBootable: Bool
}

struct GptHeaderInfo: Sendable {
    let diskGuid: String
    let myLBA: UInt64
    let alternateLBA: UInt64
    let firstUsableLBA: UInt64
    let lastUsableLBA: UInt64
    let entryCount: UInt32
    let entrySize: UInt32
    let entryStartLBA: UInt64
}

enum ParsedPartitionTable: Sendable {
    case gpt(header: GptHeaderInfo, records: [RawPartitionRecord])
    case mbr(signature: UInt32, records: [RawPartitionRecord])
    case corruptedGpt(note: String)
    case uninitialized
}

enum PartitionTableError: LocalizedError {
    case diskTooSmall
    case tooManyMbrPartitions
    case mbrExceeds2TiB
    case invalidBackupArchive(String)

    var errorDescription: String? {
        switch self {
        case .diskTooSmall:
            return "ディスク容量が小さすぎてパーティションテーブルを作成できません。"
        case .tooManyMbrPartitions:
            return "MBR形式ではプライマリパーティションは最大4つまでです。5つ以上はGPTを選択してください。"
        case .mbrExceeds2TiB:
            return "MBR形式の2TiB制限を超えています。GPT形式を使用してください。"
        case let .invalidBackupArchive(reason):
            return "パーティションテーブルバックアップが不正です: \(reason)"
        }
    }
}

enum PartitionTableEngine {
    static let gptSignature = "EFI PART"
    static let standardGptEntries: UInt32 = 128
    static let standardGptEntrySize: UInt32 = 128

    static func readTable(io: RandomAccessDiskIO) throws -> ParsedPartitionTable {
        let blockSize = UInt64(io.logicalBlockSize)
        let totalLBAs = io.totalSizeBytes / blockSize

        guard totalLBAs >= 68 else {
            return .uninitialized
        }

        if let (header, records) = try readGptAt(io: io, headerLBA: 1) {
            return .gpt(header: header, records: records)
        }

        let mbrData = try io.readBytes(offset: 0, length: Int(blockSize))
        guard mbrData.readU8(at: 0x1FE) == 0x55, mbrData.readU8(at: 0x1FF) == 0xAA else {
            if let _ = try readGptAt(io: io, headerLBA: totalLBAs - 1) {
                return .corruptedGpt(note: "プライマリGPTが破損していますが、バックアップGPTが残存しています。")
            }

            return .uninitialized
        }

        let (sig, mbrRecords, hasProtectiveEE) = parseMbr(mbrData: mbrData, totalLBAs: totalLBAs)
        if hasProtectiveEE {
            return .corruptedGpt(note: "保護MBRのみ検出されましたがGPTヘッダが破損しています。復元ウィザードで修復できます。")
        }

        return .mbr(signature: sig, records: mbrRecords)
    }

    static func readBackupGpt(io: RandomAccessDiskIO) throws -> (GptHeaderInfo, [RawPartitionRecord])? {
        let blockSize = UInt64(io.logicalBlockSize)
        let totalLBAs = io.totalSizeBytes / blockSize
        guard totalLBAs >= 68 else { return nil }

        return try readGptAt(io: io, headerLBA: totalLBAs - 1)
    }

    static func writeGptTable(
        io: RandomAccessDiskIO,
        diskGuid: String,
        records: [RawPartitionRecord]
    ) throws {
        let blockSize = UInt64(io.logicalBlockSize)
        let totalLBAs = io.totalSizeBytes / blockSize

        let entryBytes = Int(standardGptEntries * standardGptEntrySize)
        let entryBlocks = UInt64((entryBytes + Int(blockSize) - 1) / Int(blockSize))
        guard totalLBAs > entryBlocks * 2 + 4 else {
            throw PartitionTableError.diskTooSmall
        }

        let firstUsable = 2 + entryBlocks
        let lastUsable = totalLBAs - 2 - entryBlocks
        let arrayData = buildGptArray(records: records, totalBytes: entryBytes)
        let arrayCrc = CRC32.compute(arrayData)

        let protectiveMbr = buildProtectiveMbr(totalLBAs: totalLBAs, blockSize: Int(blockSize))
        try io.writeBytes(offset: 0, data: protectiveMbr)

        let primaryHeader = buildGptHeader(
            blockSize: Int(blockSize),
            diskGuid: diskGuid,
            myLBA: 1,
            alternateLBA: totalLBAs - 1,
            firstUsable: firstUsable,
            lastUsable: lastUsable,
            entryStartLBA: 2,
            arrayCrc: arrayCrc
        )

        try io.writeBytes(offset: blockSize, data: primaryHeader)
        try io.writeBytes(offset: 2 * blockSize, data: arrayData)

        let backupEntryLBA = totalLBAs - 1 - entryBlocks
        let backupHeader = buildGptHeader(
            blockSize: Int(blockSize),
            diskGuid: diskGuid,
            myLBA: totalLBAs - 1,
            alternateLBA: 1,
            firstUsable: firstUsable,
            lastUsable: lastUsable,
            entryStartLBA: backupEntryLBA,
            arrayCrc: arrayCrc
        )

        try io.writeBytes(offset: backupEntryLBA * blockSize, data: arrayData)
        try io.writeBytes(offset: (totalLBAs - 1) * blockSize, data: backupHeader)
        try io.flush()
    }

    static func writeMbrTable(
        io: RandomAccessDiskIO,
        signature: UInt32,
        records: [RawPartitionRecord]
    ) throws {
        guard records.count <= 4 else {
            throw PartitionTableError.tooManyMbrPartitions
        }

        let blockSize = UInt64(io.logicalBlockSize)
        let existingMbr = try io.readBytes(offset: 0, length: Int(blockSize))
        var sector = Data(count: Int(blockSize))

        if existingMbr.count >= 0x1B8 {
            sector.writeBytes(Data(existingMbr[0..<0x1B8]), at: 0)
        }

        sector.writeU32LE(signature, at: 0x1B8)
        sector.writeU16LE(0, at: 0x1BC)

        for idx in 0..<4 {
            let slotOffset = 0x1BE + idx * 16
            if idx >= records.count {
                sector.writeBytes(Data(count: 16), at: slotOffset)
                continue
            }

            let rec = records[idx]
            let count = rec.endLBA >= rec.startLBA ? (rec.endLBA - rec.startLBA + 1) : 0
            if rec.startLBA > UInt64(UInt32.max) || count > UInt64(UInt32.max) {
                throw PartitionTableError.mbrExceeds2TiB
            }

            sector.writeU8(rec.isBootable ? 0x80 : 0x00, at: slotOffset)
            sector.writeBytes(chsTuple(lba: rec.startLBA), at: slotOffset + 1)
            sector.writeU8(rec.mbrTypeCode == 0 ? 0x07 : rec.mbrTypeCode, at: slotOffset + 4)
            sector.writeBytes(chsTuple(lba: rec.endLBA), at: slotOffset + 5)
            sector.writeU32LE(UInt32(rec.startLBA), at: slotOffset + 8)
            sector.writeU32LE(UInt32(count), at: slotOffset + 12)
        }

        sector.writeU8(0x55, at: 0x1FE)
        sector.writeU8(0xAA, at: 0x1FF)

        try io.writeBytes(offset: 0, data: sector)
        // Clear stale primary GPT header so MBR and GPT do not conflict.
        try io.writeBytes(offset: blockSize, data: Data(count: Int(blockSize)))
        try io.flush()
    }

    static func exportBackup(io: RandomAccessDiskIO, sourceId: String) throws -> PtBackupArchive {
        let blockSize = UInt64(io.logicalBlockSize)
        let regionBytes = Int(min(io.totalSizeBytes / 2, 34 * blockSize))
        let headData = try io.readBytes(offset: 0, length: regionBytes)
        let tailOffset = io.totalSizeBytes - UInt64(regionBytes)
        let tailData = try io.readBytes(offset: tailOffset, length: regionBytes)

        return PtBackupArchive(
            schemaVersion: "1.0",
            createdAtIso: ISO8601DateFormatter().string(from: Date()),
            sourceIdentifier: sourceId,
            totalSizeBytes: io.totalSizeBytes,
            logicalBlockSize: io.logicalBlockSize,
            headOffsetBytes: 0,
            headBase64: headData.base64EncodedString(),
            tailOffsetBytes: tailOffset,
            tailBase64: tailData.base64EncodedString()
        )
    }

    static func restoreBackup(io: RandomAccessDiskIO, archive: PtBackupArchive) throws {
        guard archive.totalSizeBytes == io.totalSizeBytes else {
            throw PartitionTableError.invalidBackupArchive("ディスクサイズがバックアップ元と一致しません。")
        }

        guard let headData = Data(base64Encoded: archive.headBase64),
              let tailData = Data(base64Encoded: archive.tailBase64) else {
            throw PartitionTableError.invalidBackupArchive("Base64データが破損しています。")
        }

        try io.writeBytes(offset: archive.headOffsetBytes, data: headData)
        try io.writeBytes(offset: archive.tailOffsetBytes, data: tailData)
        try io.flush()
    }

    private static func readGptAt(
        io: RandomAccessDiskIO,
        headerLBA: UInt64
    ) throws -> (GptHeaderInfo, [RawPartitionRecord])? {
        let blockSize = UInt64(io.logicalBlockSize)
        let headerOffset = headerLBA * blockSize
        guard headerOffset + blockSize <= io.totalSizeBytes else { return nil }

        let sector = try io.readBytes(offset: headerOffset, length: Int(blockSize))
        guard sector.readAscii(at: 0, maxLength: 8) == gptSignature else { return nil }

        guard let headerSize = sector.readU32LE(at: 12),
              headerSize >= 92,
              Int(headerSize) <= sector.count,
              let storedCrc = sector.readU32LE(at: 16),
              let myLBA = sector.readU64LE(at: 24),
              let altLBA = sector.readU64LE(at: 32),
              let firstUsable = sector.readU64LE(at: 40),
              let lastUsable = sector.readU64LE(at: 48),
              let entryStartLBA = sector.readU64LE(at: 72),
              let entryCount = sector.readU32LE(at: 80),
              let entrySize = sector.readU32LE(at: 84),
              let storedEntryCrc = sector.readU32LE(at: 88) else {
            return nil
        }

        var checkHeader = Data(sector[0..<Int(headerSize)])
        checkHeader.writeU32LE(0, at: 16)
        guard CRC32.compute(checkHeader) == storedCrc else { return nil }

        guard entrySize >= 128, entryCount > 0, entryCount <= 512 else { return nil }

        let arrayLength = Int(entryCount) * Int(entrySize)
        let arrayOffset = entryStartLBA * blockSize
        guard arrayOffset + UInt64(arrayLength) <= io.totalSizeBytes else { return nil }

        let arrayData = try io.readBytes(offset: arrayOffset, length: arrayLength)
        guard CRC32.compute(arrayData) == storedEntryCrc else { return nil }

        let diskGuid = GptGuid.decode(Data(sector[56..<72]))
        let header = GptHeaderInfo(
            diskGuid: diskGuid,
            myLBA: myLBA,
            alternateLBA: altLBA,
            firstUsableLBA: firstUsable,
            lastUsableLBA: lastUsable,
            entryCount: entryCount,
            entrySize: entrySize,
            entryStartLBA: entryStartLBA
        )

        let records = parseGptEntries(arrayData: arrayData, entryCount: Int(entryCount), entrySize: Int(entrySize))
        return (header, records)
    }

    private static func parseGptEntries(
        arrayData: Data,
        entryCount: Int,
        entrySize: Int
    ) -> [RawPartitionRecord] {
        var result: [RawPartitionRecord] = []

        for idx in 0..<entryCount {
            let base = idx * entrySize
            let typeGuid = GptGuid.decode(Data(arrayData[base..<(base + 16)]))
            if typeGuid == GptGuid.zeroGuid { continue }

            let partGuid = GptGuid.decode(Data(arrayData[(base + 16)..<(base + 32)]))
            guard let startLBA = arrayData.readU64LE(at: base + 32),
                  let endLBA = arrayData.readU64LE(at: base + 40),
                  let attrs = arrayData.readU64LE(at: base + 48),
                  endLBA >= startLBA else {
                continue
            }

            let nameData = Data(arrayData[(base + 56)..<(base + 128)])
            let name = decodeUtf16Le(nameData)

            result.append(RawPartitionRecord(
                typeGuid: typeGuid,
                partGuid: partGuid,
                startLBA: startLBA,
                endLBA: endLBA,
                attributes: attrs,
                name: name,
                mbrTypeCode: 0,
                isBootable: false
            ))
        }

        return result.sorted { $0.startLBA < $1.startLBA }
    }

    private static func parseMbr(
        mbrData: Data,
        totalLBAs: UInt64
    ) -> (UInt32, [RawPartitionRecord], Bool) {
        let sig = mbrData.readU32LE(at: 0x1B8) ?? 0
        var records: [RawPartitionRecord] = []
        var hasProtectiveEE = false

        for idx in 0..<4 {
            let off = 0x1BE + idx * 16
            let status = mbrData.readU8(at: off) ?? 0
            let typeCode = mbrData.readU8(at: off + 4) ?? 0
            let startLBA = UInt64(mbrData.readU32LE(at: off + 8) ?? 0)
            let count = UInt64(mbrData.readU32LE(at: off + 12) ?? 0)

            if typeCode == 0 || count == 0 { continue }
            if typeCode == 0xEE {
                hasProtectiveEE = true
                continue
            }

            guard startLBA + count <= totalLBAs else { continue }

            records.append(RawPartitionRecord(
                typeGuid: GptGuid.msBasicData,
                partGuid: UUID().uuidString.uppercased(),
                startLBA: startLBA,
                endLBA: startLBA + count - 1,
                attributes: 0,
                name: "MBR Partition \(idx + 1)",
                mbrTypeCode: typeCode,
                isBootable: status == 0x80
            ))
        }

        return (sig, records.sorted { $0.startLBA < $1.startLBA }, hasProtectiveEE)
    }

    private static func buildProtectiveMbr(totalLBAs: UInt64, blockSize: Int) -> Data {
        var mbr = Data(count: blockSize)
        let sectors = min(totalLBAs > 0 ? totalLBAs - 1 : 0, UInt64(UInt32.max))

        mbr.writeU8(0x00, at: 0x1BE)
        mbr.writeU8(0x00, at: 0x1BF)
        mbr.writeU8(0x02, at: 0x1C0)
        mbr.writeU8(0x00, at: 0x1C1)
        mbr.writeU8(0xEE, at: 0x1C2)
        mbr.writeU8(0xFF, at: 0x1C3)
        mbr.writeU8(0xFF, at: 0x1C4)
        mbr.writeU8(0xFF, at: 0x1C5)
        mbr.writeU32LE(1, at: 0x1C6)
        mbr.writeU32LE(UInt32(sectors), at: 0x1CA)
        mbr.writeU8(0x55, at: 0x1FE)
        mbr.writeU8(0xAA, at: 0x1FF)
        return mbr
    }

    private static func buildGptArray(records: [RawPartitionRecord], totalBytes: Int) -> Data {
        var array = Data(count: totalBytes)
        let count = min(records.count, Int(standardGptEntries))

        for idx in 0..<count {
            let rec = records[idx]
            let base = idx * Int(standardGptEntrySize)

            array.writeBytes(GptGuid.encode(rec.typeGuid), at: base)
            array.writeBytes(GptGuid.encode(rec.partGuid), at: base + 16)
            array.writeU64LE(rec.startLBA, at: base + 32)
            array.writeU64LE(rec.endLBA, at: base + 40)
            array.writeU64LE(rec.attributes, at: base + 48)
            array.writeBytes(encodeUtf16Le(rec.name, byteCount: 72), at: base + 56)
        }

        return array
    }

    private static func buildGptHeader(
        blockSize: Int,
        diskGuid: String,
        myLBA: UInt64,
        alternateLBA: UInt64,
        firstUsable: UInt64,
        lastUsable: UInt64,
        entryStartLBA: UInt64,
        arrayCrc: UInt32
    ) -> Data {
        var header = Data(count: blockSize)
        header.writeBytes(Data(gptSignature.utf8), at: 0)
        header.writeU32LE(0x0001_0000, at: 8)
        header.writeU32LE(92, at: 12)
        header.writeU32LE(0, at: 16)
        header.writeU32LE(0, at: 20)
        header.writeU64LE(myLBA, at: 24)
        header.writeU64LE(alternateLBA, at: 32)
        header.writeU64LE(firstUsable, at: 40)
        header.writeU64LE(lastUsable, at: 48)
        header.writeBytes(GptGuid.encode(diskGuid), at: 56)
        header.writeU64LE(entryStartLBA, at: 72)
        header.writeU32LE(standardGptEntries, at: 80)
        header.writeU32LE(standardGptEntrySize, at: 84)
        header.writeU32LE(arrayCrc, at: 88)

        let crc = CRC32.compute(Data(header[0..<92]))
        header.writeU32LE(crc, at: 16)
        return header
    }

    private static func chsTuple(lba: UInt64) -> Data {
        let heads = UInt64(255)
        let sectors = UInt64(63)
        let cyl = lba / (heads * sectors)

        if cyl >= 1024 {
            return Data([0xFE, 0xFF, 0xFF])
        }

        let head = UInt8((lba / sectors) % heads)
        let sec = UInt8((lba % sectors) + 1)
        let cylLow = UInt8(cyl & 0xFF)
        let cylHighSec = UInt8(((cyl >> 2) & 0xC0) | UInt64(sec & 0x3F))
        return Data([head, cylHighSec, cylLow])
    }

    private static func decodeUtf16Le(_ data: Data) -> String {
        var units: [UInt16] = []
        var pos = 0

        while pos + 1 < data.count {
            let unit = UInt16(data[data.startIndex + pos]) | (UInt16(data[data.startIndex + pos + 1]) << 8)
            if unit == 0 { break }
            units.append(unit)
            pos += 2
        }

        return String(utf16CodeUnits: units, count: units.count)
    }

    private static func encodeUtf16Le(_ text: String, byteCount: Int) -> Data {
        var out = Data(count: byteCount)
        let units = Array(text.utf16)
        let maxUnits = min(units.count, (byteCount / 2) - 1)

        for i in 0..<maxUnits {
            out.writeU16LE(units[i], at: i * 2)
        }

        return out
    }
}
