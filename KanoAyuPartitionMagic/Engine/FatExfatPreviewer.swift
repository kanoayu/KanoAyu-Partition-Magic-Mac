import Foundation

struct FatInspectionInfo: Sendable {
    let kind: FilesystemKind
    let totalBytes: UInt64
    let label: String
    let isEfiPartition: Bool
}

enum FatExfatPreviewer {
    static func inspect(io: RandomAccessDiskIO) throws -> FatInspectionInfo? {
        guard io.totalSizeBytes >= 4096 else { return nil }
        let boot = try io.readBytes(offset: 0, length: 512)

        guard boot.readU8(at: 0x1FE) == 0x55, boot.readU8(at: 0x1FF) == 0xAA else {
            return nil
        }

        if boot.readAscii(at: 3, maxLength: 8) == "EXFAT   " {
            return inspectExfat(boot: boot)
        }

        if boot.readAscii(at: 0x52, maxLength: 8) == "FAT32   " {
            return try inspectFat32(io: io, boot: boot)
        }

        if boot.readAscii(at: 0x36, maxLength: 5) == "FAT16" {
            return inspectFat16(boot: boot)
        }

        return nil
    }

    static func listRoot(io: RandomAccessDiskIO) throws -> [PreviewFileEntry] {
        let boot = try io.readBytes(offset: 0, length: 512)
        guard boot.readU8(at: 0x1FE) == 0x55, boot.readU8(at: 0x1FF) == 0xAA else {
            return []
        }

        if boot.readAscii(at: 3, maxLength: 8) == "EXFAT   " {
            return try listExfatRoot(io: io, boot: boot)
        }

        if boot.readAscii(at: 0x52, maxLength: 8) == "FAT32   " {
            return try listFat32Root(io: io, boot: boot)
        }

        return []
    }

    static func readFat32File(io: RandomAccessDiskIO, startCluster: UInt32, fileSize: UInt32, maxBytes: Int) throws -> Data {
        let boot = try io.readBytes(offset: 0, length: 512)
        guard let bps = boot.readU16LE(at: 0x0B),
              let spc = boot.readU8(at: 0x0D),
              let reserved = boot.readU16LE(at: 0x0E),
              let numFats = boot.readU8(at: 0x10),
              let fatSize32 = boot.readU32LE(at: 0x24),
              bps > 0, spc > 0 else {
            return Data()
        }

        let clusterSize = UInt64(bps) * UInt64(spc)
        let dataStartSec = UInt64(reserved) + UInt64(numFats) * UInt64(fatSize32)
        let dataStartOff = dataStartSec * UInt64(bps)
        let targetLen = min(Int(fileSize), maxBytes)

        guard startCluster >= 2 else { return Data() }

        let clusterOff = dataStartOff + UInt64(startCluster - 2) * clusterSize
        let need = min(Int(clusterSize), targetLen)
        guard clusterOff + UInt64(need) <= io.totalSizeBytes else { return Data() }

        return try io.readBytes(offset: clusterOff, length: need)
    }

    private static func inspectExfat(boot: Data) -> FatInspectionInfo? {
        let bpsShift = boot.readU8(at: 0x6C) ?? 0
        let spcShift = boot.readU8(at: 0x6D) ?? 0
        let volLength = boot.readU64LE(at: 0x48) ?? 0

        guard bpsShift >= 9, bpsShift <= 12, spcShift <= 25, volLength > 0 else {
            return nil
        }

        let totalBytes = volLength << UInt64(bpsShift)
        return FatInspectionInfo(kind: .exfat, totalBytes: totalBytes, label: "ExFAT", isEfiPartition: false)
    }

    private static func inspectFat32(io: RandomAccessDiskIO, boot: Data) throws -> FatInspectionInfo? {
        guard let bps = boot.readU16LE(at: 0x0B),
              let spc = boot.readU8(at: 0x0D),
              bps >= 512, spc > 0 else {
            return nil
        }

        let total32 = UInt64(boot.readU32LE(at: 0x20) ?? 0)
        let total16 = UInt64(boot.readU16LE(at: 0x13) ?? 0)
        let sectors = total32 > 0 ? total32 : total16
        guard sectors > 0 else { return nil }

        let label = boot.readAscii(at: 0x47, maxLength: 11).trimmingCharacters(in: .whitespaces)
        let entries = (try? listFat32Root(io: io, boot: boot)) ?? []
        let hasEfi = entries.contains { $0.isDirectory && $0.name.uppercased() == "EFI" }

        return FatInspectionInfo(
            kind: hasEfi ? .efiSystem : .fat32,
            totalBytes: sectors * UInt64(bps),
            label: label.isEmpty ? (hasEfi ? "EFI" : "FAT32") : label,
            isEfiPartition: hasEfi
        )
    }

    private static func inspectFat16(boot: Data) -> FatInspectionInfo? {
        guard let bps = boot.readU16LE(at: 0x0B), bps >= 512 else { return nil }
        let total32 = UInt64(boot.readU32LE(at: 0x20) ?? 0)
        let total16 = UInt64(boot.readU16LE(at: 0x13) ?? 0)
        let sectors = total16 > 0 ? total16 : total32
        guard sectors > 0 else { return nil }

        let label = boot.readAscii(at: 0x2B, maxLength: 11).trimmingCharacters(in: .whitespaces)
        return FatInspectionInfo(
            kind: .fat32,
            totalBytes: sectors * UInt64(bps),
            label: label.isEmpty ? "FAT16" : label,
            isEfiPartition: false
        )
    }

    private static func listFat32Root(io: RandomAccessDiskIO, boot: Data) throws -> [PreviewFileEntry] {
        guard let bps = boot.readU16LE(at: 0x0B),
              let spc = boot.readU8(at: 0x0D),
              let reserved = boot.readU16LE(at: 0x0E),
              let numFats = boot.readU8(at: 0x10),
              let fatSize32 = boot.readU32LE(at: 0x24),
              let rootCluster = boot.readU32LE(at: 0x2C),
              bps >= 512, spc > 0, rootCluster >= 2 else {
            return []
        }

        let clusterSize = UInt64(bps) * UInt64(spc)
        let dataStartSec = UInt64(reserved) + UInt64(numFats) * UInt64(fatSize32)
        let rootOffset = dataStartSec * UInt64(bps) + UInt64(rootCluster - 2) * clusterSize
        guard rootOffset + clusterSize <= io.totalSizeBytes else { return [] }

        let raw = try io.readBytes(offset: rootOffset, length: Int(min(clusterSize, 65536)))
        var entries: [PreviewFileEntry] = []

        for pos in stride(from: 0, to: raw.count - 31, by: 32) {
            let first = raw.readU8(at: pos) ?? 0
            if first == 0x00 { break }
            if first == 0xE5 { continue }

            let attr = raw.readU8(at: pos + 11) ?? 0
            if (attr & 0x0F) == 0x0F || (attr & 0x08) != 0 { continue }

            let namePart = raw.readAscii(at: pos, maxLength: 8).trimmingCharacters(in: .whitespaces)
            let extPart = raw.readAscii(at: pos + 8, maxLength: 3).trimmingCharacters(in: .whitespaces)
            let fullName = extPart.isEmpty ? namePart : "\(namePart).\(extPart)"
            guard !fullName.isEmpty else { continue }

            let hi = UInt32(raw.readU16LE(at: pos + 20) ?? 0)
            let lo = UInt32(raw.readU16LE(at: pos + 26) ?? 0)
            let cluster = (hi << 16) | lo
            let size = UInt64(raw.readU32LE(at: pos + 28) ?? 0)

            entries.append(PreviewFileEntry(
                id: "fat-\(pos)-\(fullName)",
                name: fullName,
                isDirectory: (attr & 0x10) != 0,
                sizeBytes: size,
                inodeOrRecord: UInt64(cluster)
            ))
        }

        return entries
    }

    private static func listExfatRoot(io: RandomAccessDiskIO, boot: Data) throws -> [PreviewFileEntry] {
        let bpsShift = boot.readU8(at: 0x6C) ?? 9
        let spcShift = boot.readU8(at: 0x6D) ?? 3
        let clusterHeapOff = boot.readU32LE(at: 0x58) ?? 0
        let rootCluster = boot.readU32LE(at: 0x60) ?? 0
        guard rootCluster >= 2 else { return [] }

        let bps = UInt64(1) << UInt64(bpsShift)
        let clusterSize = bps << UInt64(spcShift)
        let rootOffset = UInt64(clusterHeapOff) * bps + UInt64(rootCluster - 2) * clusterSize
        guard rootOffset + clusterSize <= io.totalSizeBytes else { return [] }

        let raw = try io.readBytes(offset: rootOffset, length: Int(min(clusterSize, 65536)))
        var entries: [PreviewFileEntry] = []
        var pos = 0

        while pos + 32 <= raw.count {
            let entryType = raw.readU8(at: pos) ?? 0
            if entryType == 0 { break }

            if entryType == 0x85, pos + 96 <= raw.count {
                let secCount = Int(raw.readU8(at: pos + 1) ?? 0)
                let attrs = raw.readU16LE(at: pos + 4) ?? 0
                let streamType = raw.readU8(at: pos + 32) ?? 0
                let nameEntryType = raw.readU8(at: pos + 64) ?? 0

                if streamType == 0xC0, nameEntryType == 0xC1 {
                    let nameLen = Int(raw.readU8(at: pos + 35) ?? 0)
                    let dataLen = raw.readU64LE(at: pos + 56) ?? 0
                    let name = readExfatFileName(raw: raw, base: pos + 64, charCount: nameLen, maxSecondaries: secCount)
                    if !name.isEmpty {
                        entries.append(PreviewFileEntry(
                            id: "exfat-\(pos)-\(name)",
                            name: name,
                            isDirectory: (attrs & 0x0010) != 0,
                            sizeBytes: dataLen,
                            inodeOrRecord: UInt64(pos)
                        ))
                    }
                }
            }

            pos += 32
        }

        return entries
    }

    private static func readExfatFileName(raw: Data, base: Int, charCount: Int, maxSecondaries: Int) -> String {
        var units: [UInt16] = []
        var offset = base
        var remaining = charCount
        var blocksLeft = maxSecondaries

        while remaining > 0 && blocksLeft > 0 && offset + 32 <= raw.count {
            let entryType = raw.readU8(at: offset) ?? 0
            if entryType != 0xC1 { break }

            for slot in 0..<min(15, remaining) {
                let unit = raw.readU16LE(at: offset + 2 + slot * 2) ?? 0
                if unit == 0 { break }
                units.append(unit)
            }

            remaining -= min(15, remaining)
            offset += 32
            blocksLeft -= 1
        }

        return String(utf16CodeUnits: units, count: units.count)
    }
}
