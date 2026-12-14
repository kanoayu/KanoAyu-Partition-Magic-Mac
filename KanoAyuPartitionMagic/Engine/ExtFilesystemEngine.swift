import Foundation

struct ExtInspectionInfo: Sendable {
    let kind: FilesystemKind
    let blockSize: UInt32
    let totalBytes: UInt64
    let freeBytes: UInt64
    let usedBytes: UInt64
    let label: String
    let uuidString: String
    let hasJournal: Bool
}

enum ExtEngineError: LocalizedError {
    case volumeTooSmall
    case notExtFilesystem
    case invalidInode(UInt32)

    var errorDescription: String? {
        switch self {
        case .volumeTooSmall:
            return "EXT3 フォーマットには最低 16 MiB 以上のパーティション容量が必要です。"
        case .notExtFilesystem:
            return "有効な EXT2 / EXT3 / EXT4 ファイルシステムではありません。"
        case let .invalidInode(num):
            return "指定された inode (\(num)) を読み取れませんでした。"
        }
    }
}

enum ExtFilesystemEngine {
    static let superblockOffset: UInt64 = 1024
    static let magic: UInt16 = 0xEF53

    private static let blockSize: UInt32 = 4096
    private static let blocksPerGroup: UInt32 = 32768
    private static let inodesPerGroup: UInt32 = 2048
    private static let inodeSize: UInt16 = 128
    private static let inodeTableBlocks: UInt32 = 64

    static func inspect(io: RandomAccessDiskIO) throws -> ExtInspectionInfo? {
        guard io.totalSizeBytes >= 2048 else { return nil }

        let sb = try io.readBytes(offset: superblockOffset, length: 1024)
        guard sb.readU16LE(at: 0x38) == magic else { return nil }

        guard let inodesCount = sb.readU32LE(at: 0x00),
              let blocksLo = sb.readU32LE(at: 0x04),
              let freeBlocksLo = sb.readU32LE(at: 0x0C),
              let logBlockSize = sb.readU32LE(at: 0x18),
              inodesCount > 0,
              blocksLo > 0,
              logBlockSize <= 6 else {
            return nil
        }

        let bSize = UInt32(1024) << logBlockSize
        let compat = sb.readU32LE(at: 0x5C) ?? 0
        let incompat = sb.readU32LE(at: 0x60) ?? 0
        let roCompat = sb.readU32LE(at: 0x64) ?? 0
        let is64Bit = (incompat & 0x0080) != 0

        let blocksHi = is64Bit ? UInt64(sb.readU32LE(at: 0x150) ?? 0) : 0
        let freeHi = is64Bit ? UInt64(sb.readU32LE(at: 0x158) ?? 0) : 0
        let totalBlocks = (blocksHi << 32) | UInt64(blocksLo)
        let freeBlocks = min(totalBlocks, (freeHi << 32) | UInt64(freeBlocksLo))

        let hasJournal = (compat & 0x0004) != 0
        let hasExtents = (incompat & 0x0040) != 0 || (roCompat & 0x0008) != 0

        let kind: FilesystemKind
        if hasExtents || is64Bit {
            kind = .ext4
        } else if hasJournal {
            kind = .ext3
        } else {
            kind = .ext2
        }

        let totalBytes = totalBlocks * UInt64(bSize)
        let freeBytes = freeBlocks * UInt64(bSize)
        let usedBytes = totalBytes >= freeBytes ? (totalBytes - freeBytes) : 0
        let label = sb.readAscii(at: 0x78, maxLength: 16)
        let uuidStr = formatRawUuid(Data(sb[0x68..<0x78]))

        return ExtInspectionInfo(
            kind: kind,
            blockSize: bSize,
            totalBytes: totalBytes,
            freeBytes: freeBytes,
            usedBytes: usedBytes,
            label: label,
            uuidString: uuidStr,
            hasJournal: hasJournal
        )
    }

    static func formatExt3(io: RandomAccessDiskIO, label: String) throws {
        guard io.totalSizeBytes >= 16 * 1024 * 1024 else {
            throw ExtEngineError.volumeTooSmall
        }

        var totalBlocks = UInt32(min(io.totalSizeBytes / UInt64(blockSize), UInt64(UInt32.max)))
        let remainder = totalBlocks % blocksPerGroup
        if remainder > 0 && remainder < 200 {
            totalBlocks -= remainder
        }

        let groupCount = (totalBlocks + blocksPerGroup - 1) / blocksPerGroup
        let gdtBlocks = (groupCount * 32 + blockSize - 1) / blockSize
        let totalInodes = groupCount * inodesPerGroup
        let journalBlocks: UInt32 = totalBlocks >= 65536 ? 4096 : 1024
        let journalIndirect: UInt32 = journalBlocks > 12 ? 1 : 0
        let journalDoubleInd: UInt32 = journalBlocks > (12 + 1024) ? 1 : 0
        let journalNeed = journalBlocks + journalIndirect + journalDoubleInd

        // Clear boot sector padding before superblock so stale NTFS/FAT headers do not linger.
        try io.writeBytes(offset: 0, data: Data(count: Int(blockSize)))

        let fsUuid = randomUuidBytes()
        let journalUuid = randomUuidBytes()
        let nowSec = UInt32(max(0, Int64(Date().timeIntervalSince1970)))
        var gdtData = Data(count: Int(gdtBlocks * blockSize))
        var totalFreeBlocks: UInt32 = 0
        var totalFreeInodes: UInt32 = 0
        var firstJournalDataBlk: UInt32 = 0
        var journalAllocated: [UInt32] = []
        var rootDataBlk: UInt32 = 0
        var lostDataBlk: UInt32 = 0
        var rootInodeTableBlock: UInt32 = 0

        for group in 0..<groupCount {
            let groupStart = group * blocksPerGroup
            let blocksInThisGroup = min(blocksPerGroup, totalBlocks - groupStart)
            let hasSuper = isSparseGroup(group)
            let metaPrefix = hasSuper ? (1 + gdtBlocks) : 0

            let blockBitmapBlk = groupStart + metaPrefix
            let inodeBitmapBlk = blockBitmapBlk + 1
            let inodeTableBlk = inodeBitmapBlk + 1
            let firstDataBlk = inodeTableBlk + inodeTableBlocks

            if group == 0 {
                rootInodeTableBlock = inodeTableBlk
            }

            let metadataCount = metaPrefix + 2 + inodeTableBlocks
            var usedRelBlocks = Int(metadataCount)
            var blockBitmap = Data(count: Int(blockSize))

            for rel in 0..<usedRelBlocks {
                setBit(&blockBitmap, index: rel)
            }

            // Mark out-of-range tail bits in block bitmap as allocated.
            for rel in Int(blocksInThisGroup)..<Int(blocksPerGroup) {
                setBit(&blockBitmap, index: rel)
            }

            var usedInodesCount = 0
            var inodeBitmap = Data(count: Int(blockSize))
            for rel in Int(inodesPerGroup)..<(Int(blockSize) * 8) {
                setBit(&inodeBitmap, index: rel)
            }

            // Zero inode table for this group.
            let inodeTableBytes = Data(count: Int(inodeTableBlocks * blockSize))
            try io.writeBytes(offset: UInt64(inodeTableBlk) * UInt64(blockSize), data: inodeTableBytes)

            var usedDirsCount: UInt16 = 0
            if group == 0 {
                rootDataBlk = groupStart + UInt32(usedRelBlocks)
                setBit(&blockBitmap, index: usedRelBlocks)
                usedRelBlocks += 1

                lostDataBlk = groupStart + UInt32(usedRelBlocks)
                setBit(&blockBitmap, index: usedRelBlocks)
                usedRelBlocks += 1

                // Reserve inodes 1..11 (reserved + root + journal + lost+found).
                for inoIdx in 0..<11 {
                    setBit(&inodeBitmap, index: inoIdx)
                }

                usedInodesCount = 11
                usedDirsCount = 2

                for _ in 0..<journalNeed {
                    let absBlk = groupStart + UInt32(usedRelBlocks)
                    setBit(&blockBitmap, index: usedRelBlocks)
                    journalAllocated.append(absBlk)
                    usedRelBlocks += 1
                }

                firstJournalDataBlk = journalAllocated.first ?? 0
                _ = firstDataBlk
            }

            try io.writeBytes(offset: UInt64(blockBitmapBlk) * UInt64(blockSize), data: blockBitmap)
            try io.writeBytes(offset: UInt64(inodeBitmapBlk) * UInt64(blockSize), data: inodeBitmap)

            let freeBlocksInGrp = blocksInThisGroup - UInt32(usedRelBlocks)
            let freeInodesInGrp = inodesPerGroup - UInt32(usedInodesCount)
            totalFreeBlocks += freeBlocksInGrp
            totalFreeInodes += freeInodesInGrp

            let gdOff = Int(group) * 32
            gdtData.writeU32LE(blockBitmapBlk, at: gdOff + 0)
            gdtData.writeU32LE(inodeBitmapBlk, at: gdOff + 4)
            gdtData.writeU32LE(inodeTableBlk, at: gdOff + 8)
            gdtData.writeU16LE(UInt16(freeBlocksInGrp), at: gdOff + 12)
            gdtData.writeU16LE(UInt16(freeInodesInGrp), at: gdOff + 14)
            gdtData.writeU16LE(usedDirsCount, at: gdOff + 16)
        }

        // Write root & lost+found directories + journal + inodes in Group 0.
        try writeRootDirs(io: io, rootBlk: rootDataBlk, lostBlk: lostDataBlk)
        try writeJournalData(
            io: io,
            allocatedBlocks: journalAllocated,
            dataBlockCount: journalBlocks,
            journalUuid: journalUuid,
            nowSec: nowSec,
            inodeTableBlock: rootInodeTableBlock,
            rootDataBlk: rootDataBlk,
            lostDataBlk: lostDataBlk
        )

        // Write Superblock & GDT across group 0 and all sparse backup groups.
        let sbData = buildSuperblock(
            totalInodes: totalInodes,
            totalBlocks: totalBlocks,
            freeBlocks: totalFreeBlocks,
            freeInodes: totalFreeInodes,
            nowSec: nowSec,
            fsUuid: fsUuid,
            journalUuid: journalUuid,
            label: label
        )

        for group in 0..<groupCount where isSparseGroup(group) {
            var groupSb = sbData
            groupSb.writeU16LE(UInt16(group), at: 0x5A)

            let sbOff: UInt64 = (group == 0)
                ? superblockOffset
                : UInt64(group * blocksPerGroup) * UInt64(blockSize)

            try io.writeBytes(offset: sbOff, data: groupSb)

            let gdtOff = UInt64(group * blocksPerGroup + 1) * UInt64(blockSize)
            try io.writeBytes(offset: gdtOff, data: gdtData)
        }

        _ = firstJournalDataBlk
        try io.flush()
    }

    static func updateLabel(io: RandomAccessDiskIO, label: String) throws {
        guard let info = try inspect(io: io) else {
            throw ExtEngineError.notExtFilesystem
        }

        let sb0 = try io.readBytes(offset: superblockOffset, length: 1024)
        let blocksLo = sb0.readU32LE(at: 0x04) ?? 0
        let blocksPerGrp = sb0.readU32LE(at: 0x20) ?? blocksPerGroup
        let groupCount = blocksPerGrp > 0 ? (blocksLo + blocksPerGrp - 1) / blocksPerGrp : 1
        let labelBytes = encodeLabel(label, maxBytes: 16)

        for group in 0..<groupCount where isSparseGroup(group) {
            let sbOff: UInt64 = (group == 0)
                ? superblockOffset
                : UInt64(group * blocksPerGrp) * UInt64(info.blockSize)

            guard sbOff + 1024 <= io.totalSizeBytes else { break }

            var sb = try io.readBytes(offset: sbOff, length: 1024)
            guard sb.readU16LE(at: 0x38) == magic else { continue }
            sb.writeBytes(labelBytes, at: 0x78)
            try io.writeBytes(offset: sbOff, data: sb)
        }

        try io.flush()
    }

    static func listDirectory(io: RandomAccessDiskIO, inodeNum: UInt32 = 2) throws -> [PreviewFileEntry] {
        guard let info = try inspect(io: io) else {
            throw ExtEngineError.notExtFilesystem
        }

        let inodeData = try readInode(io: io, info: info, inodeNum: inodeNum)
        let rawDir = try readInodeData(io: io, info: info, inode: inodeData, maxBytes: 512 * 1024)

        var entries: [PreviewFileEntry] = []
        var pos = 0

        while pos + 8 <= rawDir.count {
            let childInode = rawDir.readU32LE(at: pos) ?? 0
            let recLen = Int(rawDir.readU16LE(at: pos + 4) ?? 0)
            let nameLen = Int(rawDir.readU8(at: pos + 6) ?? 0)
            let fileType = rawDir.readU8(at: pos + 7) ?? 0

            guard recLen >= 8, pos + recLen <= rawDir.count else { break }

            if childInode > 0, nameLen > 0, pos + 8 + nameLen <= rawDir.count {
                let nameSlice = Data(rawDir[(pos + 8)..<(pos + 8 + nameLen)])
                let name = String(data: nameSlice, encoding: .utf8) ?? ""

                if name != "." && name != ".." && !name.isEmpty {
                    let childSize = (try? readInodeSize(io: io, info: info, inodeNum: childInode)) ?? 0
                    entries.append(PreviewFileEntry(
                        id: "ext-\(childInode)-\(name)",
                        name: name,
                        isDirectory: fileType == 2,
                        sizeBytes: childSize,
                        inodeOrRecord: UInt64(childInode)
                    ))
                }
            }

            pos += recLen
        }

        return entries
    }

    static func readFile(io: RandomAccessDiskIO, inodeNum: UInt32, maxBytes: Int = 16 * 1024 * 1024) throws -> Data {
        guard let info = try inspect(io: io) else {
            throw ExtEngineError.notExtFilesystem
        }

        let inode = try readInode(io: io, info: info, inodeNum: inodeNum)
        return try readInodeData(io: io, info: info, inode: inode, maxBytes: maxBytes)
    }

    static func exportFile(io: RandomAccessDiskIO, inodeNum: UInt32, toFilePath: String) throws {
        guard let info = try inspect(io: io) else {
            throw ExtEngineError.notExtFilesystem
        }

        let inode = try readInode(io: io, info: info, inodeNum: inodeNum)
        let data = try readInodeData(io: io, info: info, inode: inode, maxBytes: 128 * 1024 * 1024)
        try PrivilegedHelperService.writeFileInPlace(path: toFilePath, data: data)
    }

    private static func writeRootDirs(
        io: RandomAccessDiskIO,
        rootBlk: UInt32,
        lostBlk: UInt32
    ) throws {
        var rootDir = Data(count: Int(blockSize))
        writeDirEntry(&rootDir, at: 0, inode: 2, recLen: 12, fileType: 2, name: ".")
        writeDirEntry(&rootDir, at: 12, inode: 2, recLen: 12, fileType: 2, name: "..")
        writeDirEntry(&rootDir, at: 24, inode: 11, recLen: UInt16(blockSize - 24), fileType: 2, name: "lost+found")
        try io.writeBytes(offset: UInt64(rootBlk) * UInt64(blockSize), data: rootDir)

        var lostDir = Data(count: Int(blockSize))
        writeDirEntry(&lostDir, at: 0, inode: 11, recLen: 12, fileType: 2, name: ".")
        writeDirEntry(&lostDir, at: 12, inode: 2, recLen: UInt16(blockSize - 12), fileType: 2, name: "..")
        try io.writeBytes(offset: UInt64(lostBlk) * UInt64(blockSize), data: lostDir)
    }

    private static func writeJournalData(
        io: RandomAccessDiskIO,
        allocatedBlocks: [UInt32],
        dataBlockCount: UInt32,
        journalUuid: Data,
        nowSec: UInt32,
        inodeTableBlock: UInt32,
        rootDataBlk: UInt32,
        lostDataBlk: UInt32
    ) throws {
        let dataCount = Int(dataBlockCount)
        let dataBlocks = Array(allocatedBlocks.prefix(dataCount))
        let extraBlocks = Array(allocatedBlocks.dropFirst(dataCount))

        // Write JBD2 superblock v2 into journal logical block 0.
        var jbd = Data(count: Int(blockSize))
        jbd.writeU32BE(0xC03B_3998, at: 0)
        jbd.writeU32BE(4, at: 4)
        jbd.writeU32BE(0, at: 8)
        jbd.writeU32BE(blockSize, at: 12)
        jbd.writeU32BE(dataBlockCount, at: 16)
        jbd.writeU32BE(1, at: 20)
        jbd.writeU32BE(1, at: 24)
        jbd.writeU32BE(0, at: 28)
        jbd.writeBytes(journalUuid, at: 48)
        jbd.writeU32BE(1, at: 64)

        if let firstBlk = dataBlocks.first {
            try io.writeBytes(offset: UInt64(firstBlk) * UInt64(blockSize), data: jbd)
        }

        // Write Inode 2 (root), Inode 11 (lost+found), Inode 8 (journal).
        let rootInode = buildDirInode(size: blockSize, blocksCount512: 8, links: 3, blockPtr: rootDataBlk, nowSec: nowSec)
        let lostInode = buildDirInode(size: blockSize, blocksCount512: 8, links: 2, blockPtr: lostDataBlk, nowSec: nowSec)
        let journalInode = try buildJournalInode(
            io: io,
            dataBlocks: dataBlocks,
            extraBlocks: extraBlocks,
            nowSec: nowSec
        )

        let baseTableOff = UInt64(inodeTableBlock) * UInt64(blockSize)
        try io.writeBytes(offset: baseTableOff + UInt64(1 * Int(inodeSize)), data: rootInode)
        try io.writeBytes(offset: baseTableOff + UInt64(7 * Int(inodeSize)), data: journalInode)
        try io.writeBytes(offset: baseTableOff + UInt64(10 * Int(inodeSize)), data: lostInode)
    }

    private static func buildDirInode(
        size: UInt32,
        blocksCount512: UInt32,
        links: UInt16,
        blockPtr: UInt32,
        nowSec: UInt32
    ) -> Data {
        var inode = Data(count: Int(inodeSize))
        inode.writeU16LE(0x41ED, at: 0x00) // drwxr-xr-x
        inode.writeU32LE(size, at: 0x04)
        inode.writeU32LE(nowSec, at: 0x08)
        inode.writeU32LE(nowSec, at: 0x0C)
        inode.writeU32LE(nowSec, at: 0x10)
        inode.writeU16LE(links, at: 0x1A)
        inode.writeU32LE(blocksCount512, at: 0x1C)
        inode.writeU32LE(blockPtr, at: 0x28)
        return inode
    }

    private static func buildJournalInode(
        io: RandomAccessDiskIO,
        dataBlocks: [UInt32],
        extraBlocks: [UInt32],
        nowSec: UInt32
    ) throws -> Data {
        var inode = Data(count: Int(inodeSize))
        let byteSize = UInt32(dataBlocks.count) * blockSize
        let sectorCount = UInt32(dataBlocks.count + extraBlocks.count) * (blockSize / 512)

        inode.writeU16LE(0x8180, at: 0x00) // -rw-------
        inode.writeU32LE(byteSize, at: 0x04)
        inode.writeU32LE(nowSec, at: 0x08)
        inode.writeU32LE(nowSec, at: 0x0C)
        inode.writeU32LE(nowSec, at: 0x10)
        inode.writeU16LE(1, at: 0x1A)
        inode.writeU32LE(sectorCount, at: 0x1C)

        for idx in 0..<min(12, dataBlocks.count) {
            inode.writeU32LE(dataBlocks[idx], at: 0x28 + idx * 4)
        }

        let ptrsPerBlock = Int(blockSize / 4)
        var cursor = 12
        var extraIdx = 0

        if cursor < dataBlocks.count, extraIdx < extraBlocks.count {
            let indBlk = extraBlocks[extraIdx]
            extraIdx += 1
            inode.writeU32LE(indBlk, at: 0x28 + 12 * 4)

            var indData = Data(count: Int(blockSize))
            for slot in 0..<min(ptrsPerBlock, dataBlocks.count - cursor) {
                indData.writeU32LE(dataBlocks[cursor], at: slot * 4)
                cursor += 1
            }

            try io.writeBytes(offset: UInt64(indBlk) * UInt64(blockSize), data: indData)
        }

        if cursor < dataBlocks.count, extraIdx < extraBlocks.count {
            let dindBlk = extraBlocks[extraIdx]
            extraIdx += 1
            inode.writeU32LE(dindBlk, at: 0x28 + 13 * 4)

            var dindData = Data(count: Int(blockSize))
            var dindSlot = 0
            while cursor < dataBlocks.count && extraIdx < extraBlocks.count && dindSlot < ptrsPerBlock {
                let subIndBlk = extraBlocks[extraIdx]
                extraIdx += 1
                dindData.writeU32LE(subIndBlk, at: dindSlot * 4)
                dindSlot += 1

                var subData = Data(count: Int(blockSize))
                for slot in 0..<min(ptrsPerBlock, dataBlocks.count - cursor) {
                    subData.writeU32LE(dataBlocks[cursor], at: slot * 4)
                    cursor += 1
                }

                try io.writeBytes(offset: UInt64(subIndBlk) * UInt64(blockSize), data: subData)
            }

            try io.writeBytes(offset: UInt64(dindBlk) * UInt64(blockSize), data: dindData)
        }

        return inode
    }

    private static func buildSuperblock(
        totalInodes: UInt32,
        totalBlocks: UInt32,
        freeBlocks: UInt32,
        freeInodes: UInt32,
        nowSec: UInt32,
        fsUuid: Data,
        journalUuid: Data,
        label: String
    ) -> Data {
        var sb = Data(count: 1024)
        sb.writeU32LE(totalInodes, at: 0x00)
        sb.writeU32LE(totalBlocks, at: 0x04)
        sb.writeU32LE(totalBlocks / 20, at: 0x08) // 5% reserved blocks
        sb.writeU32LE(freeBlocks, at: 0x0C)
        sb.writeU32LE(freeInodes, at: 0x10)
        sb.writeU32LE(0, at: 0x14) // s_first_data_block = 0 (4K)
        sb.writeU32LE(2, at: 0x18) // s_log_block_size = 2 (4096)
        sb.writeU32LE(2, at: 0x1C)
        sb.writeU32LE(blocksPerGroup, at: 0x20)
        sb.writeU32LE(blocksPerGroup, at: 0x24)
        sb.writeU32LE(inodesPerGroup, at: 0x28)
        sb.writeU32LE(0, at: 0x2C)
        sb.writeU32LE(nowSec, at: 0x30)
        sb.writeU16LE(0, at: 0x34)
        sb.writeU16LE(30, at: 0x36)
        sb.writeU16LE(magic, at: 0x38)
        sb.writeU16LE(1, at: 0x3A) // EXT2_VALID_FS
        sb.writeU16LE(1, at: 0x3C)
        sb.writeU16LE(0, at: 0x3E)
        sb.writeU32LE(nowSec, at: 0x40)
        sb.writeU32LE(15_552_000, at: 0x44)
        sb.writeU32LE(1, at: 0x4C) // dynamic rev
        sb.writeU32LE(11, at: 0x54) // s_first_ino
        sb.writeU16LE(inodeSize, at: 0x58)
        sb.writeU16LE(0, at: 0x5A)
        sb.writeU32LE(0x0004, at: 0x5C) // HAS_JOURNAL
        sb.writeU32LE(0x0002, at: 0x60) // FILETYPE
        sb.writeU32LE(0x0001, at: 0x64) // SPARSE_SUPER
        sb.writeBytes(fsUuid, at: 0x68)
        sb.writeBytes(encodeLabel(label, maxBytes: 16), at: 0x78)
        sb.writeBytes(journalUuid, at: 0xD0)
        sb.writeU32LE(8, at: 0xE0) // s_journal_inum
        return sb
    }

    private static func readInode(
        io: RandomAccessDiskIO,
        info: ExtInspectionInfo,
        inodeNum: UInt32
    ) throws -> Data {
        let sb = try io.readBytes(offset: superblockOffset, length: 1024)
        let inodesPerGrp = sb.readU32LE(at: 0x28) ?? inodesPerGroup
        let iSize = Int(sb.readU16LE(at: 0x58) ?? inodeSize)

        guard inodeNum >= 1, inodesPerGrp > 0 else {
            throw ExtEngineError.invalidInode(inodeNum)
        }

        let group = (inodeNum - 1) / inodesPerGrp
        let indexInGroup = (inodeNum - 1) % inodesPerGrp

        let gdtBlock = info.blockSize == 1024 ? UInt64(2) : UInt64(1)
        let gdOffset = gdtBlock * UInt64(info.blockSize) + UInt64(group) * 32
        let gd = try io.readBytes(offset: gdOffset, length: 32)
        guard let tableBlock = gd.readU32LE(at: 8) else {
            throw ExtEngineError.invalidInode(inodeNum)
        }

        let inodeOff = UInt64(tableBlock) * UInt64(info.blockSize) + UInt64(indexInGroup) * UInt64(iSize)
        return try io.readBytes(offset: inodeOff, length: iSize)
    }

    private static func readInodeSize(
        io: RandomAccessDiskIO,
        info: ExtInspectionInfo,
        inodeNum: UInt32
    ) throws -> UInt64 {
        let data = try readInode(io: io, info: info, inodeNum: inodeNum)
        let lo = UInt64(data.readU32LE(at: 0x04) ?? 0)
        let mode = data.readU16LE(at: 0x00) ?? 0
        let isDir = (mode & 0xF000) == 0x4000
        let hi = isDir ? 0 : UInt64(data.readU32LE(at: 0x6C) ?? 0)
        return (hi << 32) | lo
    }

    private static func readInodeData(
        io: RandomAccessDiskIO,
        info: ExtInspectionInfo,
        inode: Data,
        maxBytes: Int
    ) throws -> Data {
        let lo = UInt64(inode.readU32LE(at: 0x04) ?? 0)
        let mode = inode.readU16LE(at: 0x00) ?? 0
        let isDir = (mode & 0xF000) == 0x4000
        let hi = isDir ? 0 : UInt64(inode.readU32LE(at: 0x6C) ?? 0)
        let targetLen = Int(min(UInt64(maxBytes), (hi << 32) | lo))
        let flags = inode.readU32LE(at: 0x20) ?? 0

        if (flags & 0x0008_0000) != 0 {
            return try readExtentData(io: io, info: info, inode: inode, targetLen: targetLen)
        }

        return try readBlockPtrData(io: io, info: info, inode: inode, targetLen: targetLen)
    }

    private static func readBlockPtrData(
        io: RandomAccessDiskIO,
        info: ExtInspectionInfo,
        inode: Data,
        targetLen: Int
    ) throws -> Data {
        var result = Data()
        let bSize = Int(info.blockSize)

        for idx in 0..<12 {
            if result.count >= targetLen { break }
            let blk = inode.readU32LE(at: 0x28 + idx * 4) ?? 0
            if blk == 0 {
                result.append(Data(count: min(bSize, targetLen - result.count)))
                continue
            }

            let chunk = try io.readBytes(offset: UInt64(blk) * UInt64(bSize), length: bSize)
            result.append(chunk.prefix(targetLen - result.count))
        }

        if result.count < targetLen {
            let indBlk = inode.readU32LE(at: 0x28 + 12 * 4) ?? 0
            if indBlk != 0 {
                let indData = try io.readBytes(offset: UInt64(indBlk) * UInt64(bSize), length: bSize)
                for pos in stride(from: 0, to: bSize, by: 4) {
                    if result.count >= targetLen { break }
                    let blk = indData.readU32LE(at: pos) ?? 0
                    if blk == 0 { continue }
                    let chunk = try io.readBytes(offset: UInt64(blk) * UInt64(bSize), length: bSize)
                    result.append(chunk.prefix(targetLen - result.count))
                }
            }
        }

        return result
    }

    private static func readExtentData(
        io: RandomAccessDiskIO,
        info: ExtInspectionInfo,
        inode: Data,
        targetLen: Int
    ) throws -> Data {
        guard inode.count >= 0x64 else { return Data() }
        let blockArea = Data(inode[0x28..<0x64])
        guard blockArea.readU16LE(at: 0) == 0xF30A else { return Data() }

        let entries = Int(blockArea.readU16LE(at: 2) ?? 0)
        let depth = blockArea.readU16LE(at: 6) ?? 0
        guard depth == 0 else { return Data() }

        var result = Data()
        let bSize = Int(info.blockSize)

        for idx in 0..<entries {
            if result.count >= targetLen { break }
            let off = 12 + idx * 12
            guard off + 12 <= blockArea.count else { break }

            let len = Int(blockArea.readU16LE(at: off + 4) ?? 0) & 0x7FFF
            let startHi = UInt64(blockArea.readU16LE(at: off + 6) ?? 0)
            let startLo = UInt64(blockArea.readU32LE(at: off + 8) ?? 0)
            let physStart = (startHi << 32) | startLo

            for step in 0..<len {
                if result.count >= targetLen { break }
                let blkOff = (physStart + UInt64(step)) * UInt64(bSize)
                let chunk = try io.readBytes(offset: blkOff, length: bSize)
                result.append(chunk.prefix(targetLen - result.count))
            }
        }

        return result
    }

    private static func writeDirEntry(
        _ data: inout Data,
        at offset: Int,
        inode: UInt32,
        recLen: UInt16,
        fileType: UInt8,
        name: String
    ) {
        let nameBytes = Data(name.utf8)
        data.writeU32LE(inode, at: offset)
        data.writeU16LE(recLen, at: offset + 4)
        data.writeU8(UInt8(nameBytes.count), at: offset + 6)
        data.writeU8(fileType, at: offset + 7)
        data.writeBytes(nameBytes, at: offset + 8)
    }

    private static func isSparseGroup(_ group: UInt32) -> Bool {
        if group == 0 || group == 1 { return true }
        return isPower(group, base: 3) || isPower(group, base: 5) || isPower(group, base: 7)
    }

    private static func isPower(_ value: UInt32, base: UInt32) -> Bool {
        var cur = base
        while cur < value {
            cur *= base
        }

        return cur == value
    }

    private static func setBit(_ bitmap: inout Data, index: Int) {
        let byteIdx = index / 8
        let bitIdx = index % 8
        guard byteIdx >= 0, byteIdx < bitmap.count else { return }
        bitmap[bitmap.startIndex + byteIdx] |= UInt8(1 << bitIdx)
    }

    private static func encodeLabel(_ label: String, maxBytes: Int) -> Data {
        var out = Data(count: maxBytes)
        let bytes = Data(label.utf8.prefix(maxBytes))
        out.writeBytes(bytes, at: 0)
        return out
    }

    private static func randomUuidBytes() -> Data {
        let uuid = UUID().uuid
        return Data([
            uuid.0, uuid.1, uuid.2, uuid.3,
            uuid.4, uuid.5, uuid.6, uuid.7,
            uuid.8, uuid.9, uuid.10, uuid.11,
            uuid.12, uuid.13, uuid.14, uuid.15
        ])
    }

    private static func formatRawUuid(_ bytes: Data) -> String {
        guard bytes.count >= 16 else { return GptGuid.zeroGuid }
        let hex = bytes.map { String(format: "%02X", $0) }
        return "\(hex[0...3].joined())-\(hex[4...5].joined())-\(hex[6...7].joined())-\(hex[8...9].joined())-\(hex[10...15].joined())"
    }
}
