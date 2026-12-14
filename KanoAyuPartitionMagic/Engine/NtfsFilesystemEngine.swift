import Foundation

struct NtfsInspectionInfo: Sendable {
    let bytesPerSector: UInt16
    let sectorsPerCluster: UInt8
    let clusterSize: UInt32
    let mftRecordSize: UInt32
    let totalVolumeBytes: UInt64
    let usedBytes: UInt64
    let freeBytes: UInt64
    let label: String
    let versionText: String
    let isDirty: Bool
    let serialNumberHex: String
}

enum NtfsEngineError: LocalizedError {
    case volumeTooSmall
    case notNtfsFilesystem
    case invalidMftRecord(UInt64)

    var errorDescription: String? {
        switch self {
        case .volumeTooSmall:
            return "NTFS フォーマットには最低 16 MiB 以上のパーティション容量が必要です。"
        case .notNtfsFilesystem:
            return "有効な NTFS ファイルシステムではありません。"
        case let .invalidMftRecord(id):
            return "MFT レコード \(id) の読み取りに失敗しました。"
        }
    }
}

private enum MftEntryKind {
    case file
    case directory
}

enum NtfsFilesystemEngine {
    static let oemSignature = "NTFS    "
    static let mftRecordBytes = 1024
    static let indexBlockBytes = 4096

    static func inspect(io: RandomAccessDiskIO) throws -> NtfsInspectionInfo? {
        guard io.totalSizeBytes >= 4096,
              let boot = try readValidBoot(io: io) else {
            return nil
        }

        let bps = boot.readU16LE(at: 0x0B) ?? 512
        let spc = boot.readU8(at: 0x0D) ?? 8
        let clusterSize = UInt32(bps) * UInt32(spc)
        let bpbTotalSectors = boot.readU64LE(at: 0x28) ?? 0
        let totalVolumeBytes = (bpbTotalSectors + 1) * UInt64(bps)
        let mftLcn = boot.readU64LE(at: 0x30) ?? 4
        let rawRecSz = Int8(bitPattern: boot.readU8(at: 0x40) ?? 0xF6)
        let mftSize = rawRecSz < 0 ? UInt32(1) << UInt32(-Int(rawRecSz)) : UInt32(rawRecSz) * clusterSize
        let serial = boot.readU64LE(at: 0x48) ?? 0

        let mftBase = mftLcn * UInt64(clusterSize)
        var label = ""
        var versionText = "3.1"
        var isDirty = false

        if let volRec = try? readMftRecord(io: io, mftBase: mftBase, recordSize: Int(mftSize), index: 3) {
            if let nameData = findAttribute(in: volRec, type: 0x60) {
                label = decodeUtf16Le(nameData)
            }

            if let infoData = findAttribute(in: volRec, type: 0x70), infoData.count >= 12 {
                let maj = infoData.readU8(at: 8) ?? 3
                let min = infoData.readU8(at: 9) ?? 1
                let flags = infoData.readU16LE(at: 10) ?? 0
                versionText = "\(maj).\(min)"
                isDirty = (flags & 0x0001) != 0
            }
        }

        let totalClusters = bpbTotalSectors / UInt64(spc)
        let usedClusters = (try? countUsedClusters(
            io: io,
            mftBase: mftBase,
            recordSize: Int(mftSize),
            clusterSize: UInt64(clusterSize),
            totalClusters: totalClusters
        )) ?? 0

        let usedBytes = min(totalVolumeBytes, usedClusters * UInt64(clusterSize))
        let freeBytes = totalVolumeBytes >= usedBytes ? (totalVolumeBytes - usedBytes) : 0

        return NtfsInspectionInfo(
            bytesPerSector: bps,
            sectorsPerCluster: spc,
            clusterSize: clusterSize,
            mftRecordSize: mftSize,
            totalVolumeBytes: totalVolumeBytes,
            usedBytes: usedBytes,
            freeBytes: freeBytes,
            label: label,
            versionText: versionText,
            isDirty: isDirty,
            serialNumberHex: String(format: "%016llX", serial)
        )
    }

    static func formatNtfs(io: RandomAccessDiskIO, label: String) throws {
        guard io.totalSizeBytes >= 16 * 1024 * 1024 else {
            throw NtfsEngineError.volumeTooSmall
        }

        let bps: UInt16 = 512
        let spc: UInt8 = 8
        let clusterSize: UInt64 = 4096
        let volumeSectors = io.totalSizeBytes / UInt64(bps)
        let bpbSectors = volumeSectors - 1
        let totalClusters = bpbSectors / UInt64(spc)

        let mftLcn: UInt64 = 4
        let mftClusters: UInt64 = 4
        let upcaseLcn: UInt64 = 8
        let upcaseClusters: UInt64 = 32
        let attrDefLcn: UInt64 = 40
        let attrDefClusters: UInt64 = 1
        let secureLcn: UInt64 = 41
        let secureClusters: UInt64 = 1
        let logLcn: UInt64 = 42
        let logClusters: UInt64 = totalClusters >= 16384 ? 1024 : 256
        let bitmapLcn: UInt64 = logLcn + logClusters
        let bitmapBytesNeeded = Int((totalClusters + 7) / 8)
        let bitmapClusters = UInt64((bitmapBytesNeeded + Int(clusterSize) - 1) / Int(clusterSize))
        let mirrLcn: UInt64 = max(bitmapLcn + bitmapClusters + 2, totalClusters / 2)

        // Wipe first 64 KiB so stale signatures from previous filesystems are erased.
        try io.writeBytes(offset: 0, data: Data(count: 65536))

        let serial = UInt64.random(in: 1...UInt64.max)
        let bootSector = buildBootSector(
            bps: bps,
            spc: spc,
            bpbSectors: bpbSectors,
            mftLcn: mftLcn,
            mirrLcn: mirrLcn,
            serial: serial
        )

        var bootArea = Data(count: Int(2 * clusterSize))
        bootArea.writeBytes(bootSector, at: 0)
        try io.writeBytes(offset: 0, data: bootArea)
        try io.writeBytes(offset: bpbSectors * UInt64(bps), data: bootSector)

        // Write $UpCase, $AttrDef, $Secure, $LogFile, and $Bitmap.
        let upcaseData = buildUpCaseTable()
        try io.writeBytes(offset: upcaseLcn * clusterSize, data: upcaseData)

        let attrDefData = buildAttrDefTable()
        try io.writeBytes(offset: attrDefLcn * clusterSize, data: attrDefData)

        let secureData = Data(count: Int(secureClusters * clusterSize))
        try io.writeBytes(offset: secureLcn * clusterSize, data: secureData)

        let logData = Data(repeating: 0xFF, count: Int(logClusters * clusterSize))
        try io.writeBytes(offset: logLcn * clusterSize, data: logData)

        var bitmapData = Data(count: Int(bitmapClusters * clusterSize))
        markClusterRange(&bitmapData, start: 0, count: 2)
        markClusterRange(&bitmapData, start: mftLcn, count: mftClusters)
        markClusterRange(&bitmapData, start: upcaseLcn, count: upcaseClusters)
        markClusterRange(&bitmapData, start: attrDefLcn, count: attrDefClusters)
        markClusterRange(&bitmapData, start: secureLcn, count: secureClusters)
        markClusterRange(&bitmapData, start: logLcn, count: logClusters)
        markClusterRange(&bitmapData, start: bitmapLcn, count: bitmapClusters)
        markClusterRange(&bitmapData, start: mirrLcn, count: 1)

        let totalBitmapBits = Int(bitmapClusters * clusterSize) * 8
        for bit in Int(totalClusters)..<totalBitmapBits {
            setBitmapBit(&bitmapData, bit: bit)
        }

        try io.writeBytes(offset: bitmapLcn * clusterSize, data: bitmapData)

        // Build MFT records 0..15.
        var mftData = Data(count: Int(mftClusters * clusterSize))
        let nowNtTime = windowsFileTime(from: Date())

        let records: [Data] = [
            buildNonResidentRecord(
                index: 0,
                name: "$MFT",
                nowTime: nowNtTime,
                lcn: mftLcn,
                clusterCount: mftClusters,
                dataSize: mftClusters * clusterSize
            ),
            buildNonResidentRecord(
                index: 1,
                name: "$MFTMirr",
                nowTime: nowNtTime,
                lcn: mirrLcn,
                clusterCount: 1,
                dataSize: clusterSize
            ),
            buildNonResidentRecord(
                index: 2,
                name: "$LogFile",
                nowTime: nowNtTime,
                lcn: logLcn,
                clusterCount: logClusters,
                dataSize: logClusters * clusterSize
            ),
            buildVolumeRecord(nowTime: nowNtTime, label: label),
            buildNonResidentRecord(
                index: 4,
                name: "$AttrDef",
                nowTime: nowNtTime,
                lcn: attrDefLcn,
                clusterCount: attrDefClusters,
                dataSize: UInt64(attrDefData.count)
            ),
            buildRootDirRecord(nowTime: nowNtTime),
            buildNonResidentRecord(
                index: 6,
                name: "$Bitmap",
                nowTime: nowNtTime,
                lcn: bitmapLcn,
                clusterCount: bitmapClusters,
                dataSize: UInt64(bitmapBytesNeeded)
            ),
            buildNonResidentRecord(
                index: 7,
                name: "$Boot",
                nowTime: nowNtTime,
                lcn: 0,
                clusterCount: 2,
                dataSize: 2 * clusterSize
            ),
            buildSimpleMetadataRecord(index: 8, name: "$BadClus", nowTime: nowNtTime),
            buildSimpleMetadataRecord(index: 9, name: "$Secure", nowTime: nowNtTime),
            buildNonResidentRecord(
                index: 10,
                name: "$UpCase",
                nowTime: nowNtTime,
                lcn: upcaseLcn,
                clusterCount: upcaseClusters,
                dataSize: UInt64(upcaseData.count)
            ),
            buildSimpleMetadataRecord(index: 11, name: "$Extend", nowTime: nowNtTime, kind: .directory)
        ]

        for (idx, rec) in records.enumerated() {
            mftData.writeBytes(rec, at: idx * mftRecordBytes)
        }

        for idx in 12..<16 {
            let reserved = buildSimpleMetadataRecord(index: UInt64(idx), name: "$Res\(idx)", nowTime: nowNtTime)
            mftData.writeBytes(reserved, at: idx * mftRecordBytes)
        }

        try io.writeBytes(offset: mftLcn * clusterSize, data: mftData)
        try io.writeBytes(offset: mirrLcn * clusterSize, data: Data(mftData[0..<Int(clusterSize)]))
        try io.flush()
    }

    static func updateLabel(io: RandomAccessDiskIO, label: String) throws {
        guard let info = try inspect(io: io) else {
            throw NtfsEngineError.notNtfsFilesystem
        }

        let boot = try io.readBytes(offset: 0, length: 512)
        let mftLcn = boot.readU64LE(at: 0x30) ?? 4
        let mirrLcn = boot.readU64LE(at: 0x38) ?? 0
        let nowNtTime = windowsFileTime(from: Date())
        let updated = buildVolumeRecord(nowTime: nowNtTime, label: label)

        let mftVolOff = mftLcn * UInt64(info.clusterSize) + UInt64(3 * Int(info.mftRecordSize))
        try io.writeBytes(offset: mftVolOff, data: updated)

        if mirrLcn > 0 {
            let mirrVolOff = mirrLcn * UInt64(info.clusterSize) + UInt64(3 * Int(info.mftRecordSize))
            if mirrVolOff + UInt64(updated.count) <= io.totalSizeBytes {
                try io.writeBytes(offset: mirrVolOff, data: updated)
            }
        }

        try io.flush()
    }

    static func listDirectory(io: RandomAccessDiskIO, mftRecord: UInt64 = 5) throws -> [PreviewFileEntry] {
        guard let info = try inspect(io: io),
              let boot = try readValidBoot(io: io) else {
            throw NtfsEngineError.notNtfsFilesystem
        }
        let mftLcn = boot.readU64LE(at: 0x30) ?? 4
        let mftBase = mftLcn * UInt64(info.clusterSize)

        let dirRec = try readMftRecord(
            io: io,
            mftBase: mftBase,
            recordSize: Int(info.mftRecordSize),
            index: mftRecord,
            clusterSize: UInt64(info.clusterSize)
        )

        var entries: [PreviewFileEntry] = []
        var seenIds = Set<String>()

        if let indexRoot = findAttribute(in: dirRec, type: 0x90), indexRoot.count > 32 {
            let nodeHdrOff = 16
            let entriesStart = nodeHdrOff + Int(indexRoot.readU32LE(at: nodeHdrOff) ?? 16)
            parseIndexEntries(
                buffer: indexRoot,
                startAt: entriesStart,
                entries: &entries,
                seenIds: &seenIds
            )
        }

        if let allocRuns = findNonResidentRuns(in: dirRec, type: 0xA0) {
            let cSize = UInt64(info.clusterSize)
            for run in allocRuns {
                let bytesLen = Int(min(run.clusterCount * cSize, 2 * 1024 * 1024))
                let rawIdx = try io.readBytes(offset: run.lcn * cSize, length: bytesLen)
                var blkOff = 0
                while blkOff + indexBlockBytes <= rawIdx.count {
                    var block = Data(rawIdx[blkOff..<(blkOff + indexBlockBytes)])
                    if block.readAscii(at: 0, maxLength: 4) == "INDX", applyUsaFixup(&block, sectorSize: 512) {
                        let start = 24 + Int(block.readU32LE(at: 24) ?? 16)
                        parseIndexEntries(buffer: block, startAt: start, entries: &entries, seenIds: &seenIds)
                    }
                    blkOff += indexBlockBytes
                }
            }
        }

        return entries.sorted { $0.name.localizedCaseInsensitiveCompare($1.name) == .orderedAscending }
    }

    static func readFile(io: RandomAccessDiskIO, mftRecord: UInt64, maxBytes: Int = 16 * 1024 * 1024) throws -> Data {
        guard let info = try inspect(io: io),
              let boot = try readValidBoot(io: io) else {
            throw NtfsEngineError.notNtfsFilesystem
        }
        let mftLcn = boot.readU64LE(at: 0x30) ?? 4
        let mftBase = mftLcn * UInt64(info.clusterSize)

        let rec = try readMftRecord(
            io: io,
            mftBase: mftBase,
            recordSize: Int(info.mftRecordSize),
            index: mftRecord,
            clusterSize: UInt64(info.clusterSize)
        )

        if let resident = findAttribute(in: rec, type: 0x80) {
            return Data(resident.prefix(maxBytes))
        }

        guard let (runs, realSize) = findNonResidentData(in: rec, type: 0x80) else {
            return Data()
        }

        let targetLen = Int(min(UInt64(maxBytes), realSize))
        var out = Data()
        let cSize = UInt64(info.clusterSize)

        for run in runs {
            if out.count >= targetLen { break }
            let need = min(Int(run.clusterCount * cSize), targetLen - out.count)
            let chunk = try io.readBytes(offset: run.lcn * cSize, length: need)
            out.append(chunk)
        }

        return out
    }

    static func exportFile(io: RandomAccessDiskIO, mftRecord: UInt64, toFilePath: String) throws {
        guard let info = try inspect(io: io),
              let boot = try readValidBoot(io: io) else {
            throw NtfsEngineError.notNtfsFilesystem
        }
        let mftLcn = boot.readU64LE(at: 0x30) ?? 4
        let mftBase = mftLcn * UInt64(info.clusterSize)

        let rec = try readMftRecord(
            io: io,
            mftBase: mftBase,
            recordSize: Int(info.mftRecordSize),
            index: mftRecord,
            clusterSize: UInt64(info.clusterSize)
        )

        if let resident = findAttribute(in: rec, type: 0x80) {
            try PrivilegedHelperService.writeFileInPlace(path: toFilePath, data: resident)
            return
        }

        guard let (runs, realSize) = findNonResidentData(in: rec, type: 0x80) else {
            try PrivilegedHelperService.writeFileInPlace(path: toFilePath, data: Data())
            return
        }

        let fd = Darwin.open(toFilePath, O_WRONLY | O_CREAT | O_TRUNC, 0o644)
        guard fd >= 0 else {
            throw DiskIOError.openFailed(path: toFilePath, code: errno)
        }
        defer { Darwin.close(fd) }

        let cSize = UInt64(info.clusterSize)
        let chunkLimit: UInt64 = 4 * 1024 * 1024
        var remaining = realSize

        for run in runs {
            if remaining == 0 { break }
            var runOffset = run.lcn * cSize
            var runBytesLeft = min(remaining, run.clusterCount * cSize)

            while runBytesLeft > 0 {
                let len = Int(min(chunkLimit, runBytesLeft))
                let data = try io.readBytes(offset: runOffset, length: len)
                try writeAll(fd: fd, data: data)
                runOffset += UInt64(len)
                runBytesLeft -= UInt64(len)
                remaining -= UInt64(len)
            }
        }
    }

    private static func writeAll(fd: Int32, data: Data) throws {
        var written = 0
        while written < data.count {
            let step = data.withUnsafeBytes { rawPtr -> Int in
                guard let base = rawPtr.baseAddress else { return -1 }
                return Darwin.write(fd, base.advanced(by: written), data.count - written)
            }
            if step < 0 {
                let err = errno
                if err == EINTR { continue }
                throw DiskIOError.writeFailed(offset: UInt64(written), code: err)
            }
            written += step
        }
    }

    private static func readValidBoot(io: RandomAccessDiskIO) throws -> Data? {
        if let primary = try? io.readBytes(offset: 0, length: 512), isValidBootSector(primary) {
            return primary
        }
        guard io.totalSizeBytes >= 1024 else { return nil }
        let backupOff = io.totalSizeBytes - 512
        if let backup = try? io.readBytes(offset: backupOff, length: 512), isValidBootSector(backup) {
            return backup
        }
        return nil
    }

    static func isValidBootSector(_ boot: Data) -> Bool {
        guard boot.count >= 512,
              boot.readAscii(at: 3, maxLength: 8) == oemSignature,
              boot.readU8(at: 0x1FE) == 0x55,
              boot.readU8(at: 0x1FF) == 0xAA else {
            return false
        }

        let bps = boot.readU16LE(at: 0x0B) ?? 0
        let spc = boot.readU8(at: 0x0D) ?? 0
        let totalSectors = boot.readU64LE(at: 0x28) ?? 0

        let validBps = (bps == 512 || bps == 1024 || bps == 2048 || bps == 4096)
        let validSpc = spc > 0 && (spc & (spc - 1)) == 0
        return validBps && validSpc && totalSectors > 0
    }

    private static func readMftRecord(
        io: RandomAccessDiskIO,
        mftBase: UInt64,
        recordSize: Int,
        index: UInt64,
        clusterSize: UInt64 = 4096
    ) throws -> Data {
        let directOff = mftBase + index * UInt64(recordSize)
        var targetOff = directOff

        if index >= 16,
           let mftSelf = try? readRawRecordAt(io: io, offset: mftBase, recordSize: recordSize),
           let (runs, _) = findNonResidentData(in: mftSelf, type: 0x80),
           let mappedOff = mapVirtualOffset(virtualOffset: index * UInt64(recordSize), runs: runs, clusterSize: clusterSize) {
            targetOff = mappedOff
        }

        guard let rec = try? readRawRecordAt(io: io, offset: targetOff, recordSize: recordSize) else {
            throw NtfsEngineError.invalidMftRecord(index)
        }
        return rec
    }

    private static func readRawRecordAt(io: RandomAccessDiskIO, offset: UInt64, recordSize: Int) throws -> Data? {
        guard offset + UInt64(recordSize) <= io.totalSizeBytes else { return nil }
        var record = try io.readBytes(offset: offset, length: recordSize)
        guard record.readAscii(at: 0, maxLength: 4) == "FILE",
              applyUsaFixup(&record, sectorSize: 512) else {
            return nil
        }
        return record
    }

    private static func mapVirtualOffset(virtualOffset: UInt64, runs: [DataRun], clusterSize: UInt64) -> UInt64? {
        var cursor: UInt64 = 0
        for run in runs {
            let runLen = run.clusterCount * clusterSize
            if virtualOffset < cursor + runLen {
                return run.lcn * clusterSize + (virtualOffset - cursor)
            }
            cursor += runLen
        }
        return nil
    }

    private static func applyUsaFixup(_ block: inout Data, sectorSize: Int) -> Bool {
        guard let usaOff = block.readU16LE(at: 4),
              let usaCount = block.readU16LE(at: 6),
              usaCount >= 2,
              Int(usaOff) + Int(usaCount) * 2 <= block.count else {
            return false
        }

        let seqNum = block.readU16LE(at: Int(usaOff)) ?? 0
        let sectors = Int(usaCount) - 1

        for idx in 0..<sectors {
            let endOfSec = (idx + 1) * sectorSize - 2
            guard endOfSec + 2 <= block.count else { return false }
            if block.readU16LE(at: endOfSec) != seqNum { return false }
            let orig = block.readU16LE(at: Int(usaOff) + (idx + 1) * 2) ?? 0
            block.writeU16LE(orig, at: endOfSec)
        }

        return true
    }

    private static func stampUsaFixup(_ block: inout Data, sectorSize: Int) {
        guard let usaOff = block.readU16LE(at: 4),
              let usaCount = block.readU16LE(at: 6),
              usaCount >= 2 else {
            return
        }

        let seqNum: UInt16 = 1
        block.writeU16LE(seqNum, at: Int(usaOff))
        let sectors = Int(usaCount) - 1

        for idx in 0..<sectors {
            let endOfSec = (idx + 1) * sectorSize - 2
            guard endOfSec + 2 <= block.count else { break }
            let orig = block.readU16LE(at: endOfSec) ?? 0
            block.writeU16LE(orig, at: Int(usaOff) + (idx + 1) * 2)
            block.writeU16LE(seqNum, at: endOfSec)
        }
    }

    private static func findAttribute(in record: Data, type targetType: UInt32) -> Data? {
        var off = Int(record.readU16LE(at: 0x14) ?? 0)

        while off + 16 <= record.count {
            let attrType = record.readU32LE(at: off) ?? 0xFFFF_FFFF
            if attrType == 0xFFFF_FFFF { break }
            let attrLen = Int(record.readU32LE(at: off + 4) ?? 0)
            guard attrLen >= 16, off + attrLen <= record.count else { break }

            let nonResident = (record.readU8(at: off + 8) ?? 1) != 0
            let nameLen = record.readU8(at: off + 9) ?? 0
            let matchesName = (targetType != 0x80) || (nameLen == 0)
            if attrType == targetType && !nonResident && matchesName {
                let valLen = Int(record.readU32LE(at: off + 16) ?? 0)
                let valOff = Int(record.readU16LE(at: off + 20) ?? 0)
                guard off + valOff + valLen <= off + attrLen else { break }
                return Data(record[(off + valOff)..<(off + valOff + valLen)])
            }

            off += attrLen
        }

        return nil
    }

    private struct DataRun {
        let lcn: UInt64
        let clusterCount: UInt64
    }

    private static func findNonResidentRuns(in record: Data, type targetType: UInt32) -> [DataRun]? {
        findNonResidentData(in: record, type: targetType)?.0
    }

    private static func findNonResidentData(in record: Data, type targetType: UInt32) -> ([DataRun], UInt64)? {
        var off = Int(record.readU16LE(at: 0x14) ?? 0)

        while off + 16 <= record.count {
            let attrType = record.readU32LE(at: off) ?? 0xFFFF_FFFF
            if attrType == 0xFFFF_FFFF { break }
            let attrLen = Int(record.readU32LE(at: off + 4) ?? 0)
            guard attrLen >= 24, off + attrLen <= record.count else { break }

            let nonResident = (record.readU8(at: off + 8) ?? 0) != 0
            let nameLen = record.readU8(at: off + 9) ?? 0
            let matchesName = (targetType != 0x80) || (nameLen == 0)
            if attrType == targetType && nonResident && matchesName {
                let runOff = Int(record.readU16LE(at: off + 32) ?? 0)
                let realSize = record.readU64LE(at: off + 48) ?? 0
                let runSlice = Data(record[(off + runOff)..<(off + attrLen)])
                return (decodeRunlist(runSlice), realSize)
            }

            off += attrLen
        }

        return nil
    }

    private static func decodeRunlist(_ bytes: Data) -> [DataRun] {
        var runs: [DataRun] = []
        var pos = 0
        var prevLcn: Int64 = 0

        while pos < bytes.count {
            let header = bytes[bytes.startIndex + pos]
            if header == 0 { break }
            pos += 1

            let lenBytes = Int(header & 0x0F)
            let offBytes = Int((header >> 4) & 0x0F)
            guard pos + lenBytes + offBytes <= bytes.count else { break }

            var clusterCount: UInt64 = 0
            for i in 0..<lenBytes {
                clusterCount |= UInt64(bytes[bytes.startIndex + pos + i]) << (i * 8)
            }
            pos += lenBytes

            if offBytes == 0 { continue }

            var delta: Int64 = 0
            for i in 0..<offBytes {
                delta |= Int64(bytes[bytes.startIndex + pos + i]) << (i * 8)
            }
            let signBit = Int64(1) << (offBytes * 8 - 1)
            if (delta & signBit) != 0 {
                delta -= (signBit << 1)
            }
            pos += offBytes

            prevLcn += delta
            if prevLcn >= 0 && clusterCount > 0 {
                runs.append(DataRun(lcn: UInt64(prevLcn), clusterCount: clusterCount))
            }
        }

        return runs
    }

    private static func countUsedClusters(
        io: RandomAccessDiskIO,
        mftBase: UInt64,
        recordSize: Int,
        clusterSize: UInt64,
        totalClusters: UInt64
    ) throws -> UInt64 {
        let bmpRec = try readMftRecord(io: io, mftBase: mftBase, recordSize: recordSize, index: 6)
        var bitmapData = Data()

        if let resident = findAttribute(in: bmpRec, type: 0x80) {
            bitmapData = resident
        } else if let (runs, realSize) = findNonResidentData(in: bmpRec, type: 0x80) {
            for run in runs {
                let len = Int(min(run.clusterCount * clusterSize, realSize - UInt64(bitmapData.count)))
                if len <= 0 { break }
                let chunk = try io.readBytes(offset: run.lcn * clusterSize, length: len)
                bitmapData.append(chunk)
            }
        }

        var used: UInt64 = 0
        let maxBytes = min(bitmapData.count, Int((totalClusters + 7) / 8))

        for idx in 0..<maxBytes {
            let byte = bitmapData[bitmapData.startIndex + idx]
            if idx == maxBytes - 1 && (totalClusters % 8) != 0 {
                let validBits = Int(totalClusters % 8)
                let mask = UInt8((1 << validBits) - 1)
                used += UInt64((byte & mask).nonzeroBitCount)
            } else {
                used += UInt64(byte.nonzeroBitCount)
            }
        }

        return used
    }

    private static func parseIndexEntries(
        buffer: Data,
        startAt: Int,
        entries: inout [PreviewFileEntry],
        seenIds: inout Set<String>
    ) {
        var pos = startAt

        while pos + 16 <= buffer.count {
            let mftRef = (buffer.readU64LE(at: pos) ?? 0) & 0x0000_FFFF_FFFF_FFFF
            let entryLen = Int(buffer.readU16LE(at: pos + 8) ?? 0)
            let keyLen = Int(buffer.readU16LE(at: pos + 10) ?? 0)
            let flags = buffer.readU32LE(at: pos + 12) ?? 0

            if (flags & 0x02) != 0 || entryLen < 16 { break }
            guard pos + entryLen <= buffer.count else { break }

            if keyLen >= 66, pos + 16 + keyLen <= buffer.count {
                let keyOff = pos + 16
                let allocOrReal = buffer.readU64LE(at: keyOff + 48) ?? 0
                let fileAttrs = buffer.readU32LE(at: keyOff + 56) ?? 0
                let nameChars = Int(buffer.readU8(at: keyOff + 64) ?? 0)
                let namespace = buffer.readU8(at: keyOff + 65) ?? 0

                if namespace != 2, nameChars > 0, keyOff + 66 + nameChars * 2 <= buffer.count {
                    let nameData = Data(buffer[(keyOff + 66)..<(keyOff + 66 + nameChars * 2)])
                    let name = decodeUtf16Le(nameData)
                    if !name.hasPrefix("$") && name != "." && !name.isEmpty {
                        let key = "\(mftRef)-\(name)"
                        if !seenIds.contains(key) {
                            seenIds.insert(key)
                            let isDir = (fileAttrs & 0x1000_0000) != 0 || (fileAttrs & 0x0010) != 0
                            entries.append(PreviewFileEntry(
                                id: key,
                                name: name,
                                isDirectory: isDir,
                                sizeBytes: allocOrReal,
                                inodeOrRecord: mftRef
                            ))
                        }
                    }
                }
            }

            pos += entryLen
        }
    }

    private static func buildBootSector(
        bps: UInt16,
        spc: UInt8,
        bpbSectors: UInt64,
        mftLcn: UInt64,
        mirrLcn: UInt64,
        serial: UInt64
    ) -> Data {
        var boot = Data(count: 512)
        boot.writeBytes(Data([0xEB, 0x52, 0x90]), at: 0x00)
        boot.writeBytes(Data(oemSignature.utf8), at: 0x03)
        boot.writeU16LE(bps, at: 0x0B)
        boot.writeU8(spc, at: 0x0D)
        boot.writeU16LE(0, at: 0x0E)
        boot.writeU8(0xF8, at: 0x15)
        boot.writeU16LE(63, at: 0x18)
        boot.writeU16LE(255, at: 0x1A)
        boot.writeU32LE(0x0080_0080, at: 0x24)
        boot.writeU64LE(bpbSectors, at: 0x28)
        boot.writeU64LE(mftLcn, at: 0x30)
        boot.writeU64LE(mirrLcn, at: 0x38)
        boot.writeU8(0xF6, at: 0x40) // -10 -> 1024 byte MFT records
        boot.writeU8(1, at: 0x44)    // 1 cluster -> 4096 byte index block
        boot.writeU64LE(serial, at: 0x48)
        boot.writeU8(0x55, at: 0x1FE)
        boot.writeU8(0xAA, at: 0x1FF)
        return boot
    }

    private static func buildBaseRecord(index: UInt64, flags: UInt16) -> Data {
        var rec = Data(count: mftRecordBytes)
        rec.writeBytes(Data("FILE".utf8), at: 0x00)
        rec.writeU16LE(0x0030, at: 0x04) // USA offset
        rec.writeU16LE(0x0003, at: 0x06) // USA count (1 seq + 2 sectors)
        rec.writeU16LE(1, at: 0x10)      // sequence number
        rec.writeU16LE(1, at: 0x12)      // link count
        rec.writeU16LE(0x0038, at: 0x14) // first attribute offset
        rec.writeU16LE(flags, at: 0x16)
        rec.writeU32LE(UInt32(mftRecordBytes), at: 0x1C)
        rec.writeU32LE(UInt32(index), at: 0x2C)
        return rec
    }

    private static func appendStdInfo(_ rec: inout Data, offset: inout Int, nowTime: UInt64, attrs: UInt32) {
        var payload = Data(count: 48)
        payload.writeU64LE(nowTime, at: 0)
        payload.writeU64LE(nowTime, at: 8)
        payload.writeU64LE(nowTime, at: 16)
        payload.writeU64LE(nowTime, at: 24)
        payload.writeU32LE(attrs, at: 32)
        appendResidentAttr(&rec, offset: &offset, type: 0x10, name: nil, payload: payload)
    }

    private static func appendFileName(_ rec: inout Data, offset: inout Int, parentIndex: UInt64, nowTime: UInt64, name: String, attrs: UInt32) {
        let nameUtf16 = encodeUtf16LeData(name)
        var payload = Data(count: 66 + nameUtf16.count)
        payload.writeU64LE((1 << 48) | parentIndex, at: 0)
        payload.writeU64LE(nowTime, at: 8)
        payload.writeU64LE(nowTime, at: 16)
        payload.writeU64LE(nowTime, at: 24)
        payload.writeU64LE(nowTime, at: 32)
        payload.writeU32LE(attrs, at: 56)
        payload.writeU8(UInt8(name.utf16.count), at: 64)
        payload.writeU8(3, at: 65) // Win32 + DOS namespace
        payload.writeBytes(nameUtf16, at: 66)
        appendResidentAttr(&rec, offset: &offset, type: 0x30, name: nil, payload: payload)
    }

    private static func appendResidentAttr(_ rec: inout Data, offset: inout Int, type: UInt32, name: String?, payload: Data) {
        let nameBytes = name.map { encodeUtf16LeData($0) } ?? Data()
        let nameChars = UInt8(nameBytes.count / 2)
        let headerLen = 24
        let alignedNameOff = headerLen
        let valOff = ((alignedNameOff + nameBytes.count) + 7) & ~7
        let totalLen = ((valOff + payload.count) + 7) & ~7

        rec.writeU32LE(type, at: offset)
        rec.writeU32LE(UInt32(totalLen), at: offset + 4)
        rec.writeU8(0, at: offset + 8)
        rec.writeU8(nameChars, at: offset + 9)
        rec.writeU16LE(UInt16(alignedNameOff), at: offset + 10)
        rec.writeU32LE(UInt32(payload.count), at: offset + 16)
        rec.writeU16LE(UInt16(valOff), at: offset + 20)

        if !nameBytes.isEmpty {
            rec.writeBytes(nameBytes, at: offset + alignedNameOff)
        }
        if !payload.isEmpty {
            rec.writeBytes(payload, at: offset + valOff)
        }

        offset += totalLen
    }

    private static func appendNonResidentAttr(
        _ rec: inout Data,
        offset: inout Int,
        type: UInt32,
        lcn: UInt64,
        clusters: UInt64,
        realSize: UInt64
    ) {
        let runBytes = encodeSingleRun(lcn: lcn, clusters: clusters)
        let runOff = 64
        let totalLen = ((runOff + runBytes.count) + 7) & ~7

        rec.writeU32LE(type, at: offset)
        rec.writeU32LE(UInt32(totalLen), at: offset + 4)
        rec.writeU8(1, at: offset + 8)
        rec.writeU64LE(clusters - 1, at: offset + 24)
        rec.writeU16LE(UInt16(runOff), at: offset + 32)
        rec.writeU64LE(clusters * 4096, at: offset + 40)
        rec.writeU64LE(realSize, at: offset + 48)
        rec.writeU64LE(realSize, at: offset + 56)
        rec.writeBytes(runBytes, at: offset + runOff)
        offset += totalLen
    }

    private static func finishRecord(_ rec: inout Data, offset: Int) {
        rec.writeU32LE(0xFFFF_FFFF, at: offset)
        rec.writeU32LE(UInt32(offset + 8), at: 0x18)
        stampUsaFixup(&rec, sectorSize: 512)
    }

    private static func buildNonResidentRecord(
        index: UInt64,
        name: String,
        nowTime: UInt64,
        lcn: UInt64,
        clusterCount: UInt64,
        dataSize: UInt64
    ) -> Data {
        var rec = buildBaseRecord(index: index, flags: 0x0001)
        var off = 0x38
        appendStdInfo(&rec, offset: &off, nowTime: nowTime, attrs: 0x06)
        appendFileName(&rec, offset: &off, parentIndex: 5, nowTime: nowTime, name: name, attrs: 0x06)
        appendNonResidentAttr(&rec, offset: &off, type: 0x80, lcn: lcn, clusters: clusterCount, realSize: dataSize)
        finishRecord(&rec, offset: off)
        return rec
    }

    private static func buildVolumeRecord(nowTime: UInt64, label: String) -> Data {
        var rec = buildBaseRecord(index: 3, flags: 0x0001)
        var off = 0x38
        appendStdInfo(&rec, offset: &off, nowTime: nowTime, attrs: 0x06)
        appendFileName(&rec, offset: &off, parentIndex: 5, nowTime: nowTime, name: "$Volume", attrs: 0x06)
        appendResidentAttr(&rec, offset: &off, type: 0x60, name: nil, payload: encodeUtf16LeData(label))

        var volInfo = Data(count: 12)
        volInfo.writeU8(3, at: 8)
        volInfo.writeU8(1, at: 9)
        volInfo.writeU16LE(0, at: 10)
        appendResidentAttr(&rec, offset: &off, type: 0x70, name: nil, payload: volInfo)

        finishRecord(&rec, offset: off)
        return rec
    }

    private static func buildRootDirRecord(nowTime: UInt64) -> Data {
        var rec = buildBaseRecord(index: 5, flags: 0x0003)
        var off = 0x38
        appendStdInfo(&rec, offset: &off, nowTime: nowTime, attrs: 0x16)
        appendFileName(&rec, offset: &off, parentIndex: 5, nowTime: nowTime, name: ".", attrs: 0x16)

        // $INDEX_ROOT (0x90, "$I30") with empty terminal entry.
        var idxRoot = Data(count: 48)
        idxRoot.writeU32LE(0x30, at: 0)
        idxRoot.writeU32LE(1, at: 4)
        idxRoot.writeU32LE(UInt32(indexBlockBytes), at: 8)
        idxRoot.writeU8(1, at: 12)
        idxRoot.writeU32LE(16, at: 16)
        idxRoot.writeU32LE(32, at: 20)
        idxRoot.writeU32LE(32, at: 24)
        idxRoot.writeU16LE(16, at: 40)
        idxRoot.writeU32LE(0x02, at: 44) // last entry
        appendResidentAttr(&rec, offset: &off, type: 0x90, name: "$I30", payload: idxRoot)

        finishRecord(&rec, offset: off)
        return rec
    }

    private static func buildSimpleMetadataRecord(
        index: UInt64,
        name: String,
        nowTime: UInt64,
        kind: MftEntryKind = .file
    ) -> Data {
        let isDirectory = (kind == .directory)
        var rec = buildBaseRecord(index: index, flags: isDirectory ? 0x0003 : 0x0001)
        var off = 0x38
        let attrs: UInt32 = isDirectory ? 0x16 : 0x06
        appendStdInfo(&rec, offset: &off, nowTime: nowTime, attrs: attrs)
        appendFileName(&rec, offset: &off, parentIndex: 5, nowTime: nowTime, name: name, attrs: attrs)
        finishRecord(&rec, offset: off)
        return rec
    }

    private static func encodeSingleRun(lcn: UInt64, clusters: UInt64) -> Data {
        let lenBytes = minBytesForUnsigned(clusters)
        let offBytes = minBytesForSignedPositive(lcn)
        var out = Data([UInt8((offBytes << 4) | lenBytes), ])

        for i in 0..<lenBytes {
            out.append(UInt8((clusters >> (i * 8)) & 0xFF))
        }
        for i in 0..<offBytes {
            out.append(UInt8((lcn >> (i * 8)) & 0xFF))
        }

        out.append(0x00)
        return out
    }

    private static func minBytesForUnsigned(_ value: UInt64) -> Int {
        var count = 1
        var v = value >> 8
        while v > 0 {
            count += 1
            v >>= 8
        }
        return count
    }

    private static func minBytesForSignedPositive(_ value: UInt64) -> Int {
        var count = minBytesForUnsigned(value)
        let topByte = UInt8((value >> ((count - 1) * 8)) & 0xFF)
        if (topByte & 0x80) != 0 {
            count += 1
        }
        return count
    }

    private static func buildUpCaseTable() -> Data {
        var data = Data(count: 65536 * 2)
        for code in 0..<65536 {
            var upper = UInt16(code)
            if code >= 0x61 && code <= 0x7A {
                upper = UInt16(code - 0x20)
            }
            data.writeU16LE(upper, at: code * 2)
        }
        return data
    }

    private static func buildAttrDefTable() -> Data {
        let defs: [(String, UInt32, UInt32, UInt64, UInt64)] = [
            ("$STANDARD_INFORMATION", 0x10, 0x40, 48, 72),
            ("$ATTRIBUTE_LIST", 0x20, 0x80, 0, UInt64.max),
            ("$FILE_NAME", 0x30, 0x42, 68, 578),
            ("$OBJECT_ID", 0x40, 0x40, 0, 256),
            ("$SECURITY_DESCRIPTOR", 0x50, 0x80, 0, UInt64.max),
            ("$VOLUME_NAME", 0x60, 0x40, 2, 256),
            ("$VOLUME_INFORMATION", 0x70, 0x40, 12, 12),
            ("$DATA", 0x80, 0x00, 0, UInt64.max),
            ("$INDEX_ROOT", 0x90, 0x40, 0, UInt64.max),
            ("$INDEX_ALLOCATION", 0xA0, 0x80, 0, UInt64.max),
            ("$BITMAP", 0xB0, 0x00, 0, UInt64.max)
        ]

        var table = Data(count: 4096)
        for (idx, item) in defs.enumerated() {
            let base = idx * 160
            table.writeBytes(encodeUtf16LeData(item.0), at: base)
            table.writeU32LE(item.1, at: base + 128)
            table.writeU32LE(item.2, at: base + 140)
            table.writeU64LE(item.3, at: base + 144)
            table.writeU64LE(item.4, at: base + 152)
        }
        return table
    }

    private static func markClusterRange(_ bitmap: inout Data, start: UInt64, count: UInt64) {
        for idx in 0..<count {
            setBitmapBit(&bitmap, bit: Int(start + idx))
        }
    }

    private static func setBitmapBit(_ bitmap: inout Data, bit: Int) {
        let byteIdx = bit / 8
        let bitIdx = bit % 8
        guard byteIdx >= 0, byteIdx < bitmap.count else { return }
        bitmap[bitmap.startIndex + byteIdx] |= UInt8(1 << bitIdx)
    }

    private static func windowsFileTime(from date: Date) -> UInt64 {
        let unixSeconds = date.timeIntervalSince1970
        let windowsEpochDiff = 11_644_473_600.0
        return UInt64(max(0.0, (unixSeconds + windowsEpochDiff) * 10_000_000.0))
    }

    private static func encodeUtf16LeData(_ text: String) -> Data {
        var out = Data(capacity: text.utf16.count * 2)
        for unit in text.utf16 {
            out.append(UInt8(unit & 0xFF))
            out.append(UInt8((unit >> 8) & 0xFF))
        }
        return out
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
}
