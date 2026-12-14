import Foundation

enum PartitionRecoveryEngine {
    static func scan(
        io: RandomAccessDiskIO,
        depth: ScanDepth,
        shouldStop: (() -> Bool)? = nil,
        onProgress: ((ScanProgressInfo) -> Void)? = nil
    ) throws -> [RecoveredCandidate] {
        var candidates: [RecoveredCandidate] = []
        let blockSize = UInt64(io.logicalBlockSize)

        onProgress?(ScanProgressInfo(
            fractionCompleted: 0.01,
            scannedBytes: 0,
            totalBytes: io.totalSizeBytes,
            foundCount: 0,
            statusText: "バックアップGPTヘッダを確認中..."
        ))

        if let (_, gptRecords) = try? PartitionTableEngine.readBackupGpt(io: io) {
            for rec in gptRecords {
                let startBytes = rec.startLBA * blockSize
                let sizeBytes = (rec.endLBA - rec.startLBA + 1) * blockSize
                if let candidate = inspectCandidate(
                    io: io,
                    offset: startBytes,
                    hintSize: sizeBytes,
                    hintLabel: rec.name,
                    hintTypeGuid: rec.typeGuid,
                    confidence: .exactBackupGpt,
                    note: "バックアップGPTテーブルから検出"
                ) {
                    candidates.append(candidate)
                }
            }
        }

        if depth == .quick {
            try runQuickScan(io: io, candidates: &candidates, shouldStop: shouldStop, onProgress: onProgress)
        } else {
            try runStreamingDeepScan(io: io, candidates: &candidates, shouldStop: shouldStop, onProgress: onProgress)
        }

        let deduped = deduplicate(candidates)
        let resolved = markOptimalNonOverlapping(deduped)

        onProgress?(ScanProgressInfo(
            fractionCompleted: 1.0,
            scannedBytes: io.totalSizeBytes,
            totalBytes: io.totalSizeBytes,
            foundCount: resolved.count,
            statusText: "スキャン完了 (\(resolved.count) 個の候補を検出)"
        ))

        return resolved
    }

    private static func runQuickScan(
        io: RandomAccessDiskIO,
        candidates: inout [RecoveredCandidate],
        shouldStop: (() -> Bool)?,
        onProgress: ((ScanProgressInfo) -> Void)?
    ) throws {
        var visited = Set<UInt64>()
        let headSpan = min(io.totalSizeBytes, 16 * 1024 * 1024)
        try sweepContiguousRegion(
            io: io,
            startOffset: 0,
            endOffset: headSpan,
            candidates: &candidates,
            visited: &visited,
            shouldStop: shouldStop
        )

        let tailStart = io.totalSizeBytes > 16 * 1024 * 1024 ? (io.totalSizeBytes - 16 * 1024 * 1024) : 0
        if tailStart >= headSpan {
            try sweepContiguousRegion(
                io: io,
                startOffset: tailStart,
                endOffset: io.totalSizeBytes,
                candidates: &candidates,
                visited: &visited,
                shouldStop: shouldStop
            )
        }

        let probeOffsets = buildQuickBoundaries(io: io)
        var extraOffsets: [UInt64] = []

        for item in candidates {
            enqueueJumpOffsets(endBytes: item.endOffsetBytes, total: io.totalSizeBytes, into: &extraOffsets)
        }

        var idx = 0
        var lastReport = 0

        while idx < probeOffsets.count || !extraOffsets.isEmpty {
            if isCancelled(shouldStop) { break }

            let offset: UInt64
            if !extraOffsets.isEmpty {
                offset = extraOffsets.removeFirst()
            } else {
                offset = probeOffsets[idx]
                idx += 1
                if shouldSkipInsideVerified(offset: offset, candidates: candidates) {
                    continue
                }
            }

            if visited.contains(offset) || offset + 2048 > io.totalSizeBytes {
                continue
            }
            visited.insert(offset)

            let found = try probeAtOffset(io: io, offset: offset)
            for item in found {
                candidates.append(item)
                enqueueJumpOffsets(endBytes: item.endOffsetBytes, total: io.totalSizeBytes, into: &extraOffsets)
            }

            if idx - lastReport >= 64 || idx == probeOffsets.count {
                lastReport = idx
                let frac = probeOffsets.isEmpty ? 0.99 : Double(idx) / Double(probeOffsets.count)
                onProgress?(ScanProgressInfo(
                    fractionCompleted: min(0.99, max(0.05, frac)),
                    scannedBytes: offset,
                    totalBytes: io.totalSizeBytes,
                    foundCount: candidates.count,
                    statusText: "高速スキャン中: \(ByteFormatter.format(offset)) / \(ByteFormatter.format(io.totalSizeBytes))"
                ))
            }
        }
    }

    private static func runStreamingDeepScan(
        io: RandomAccessDiskIO,
        candidates: inout [RecoveredCandidate],
        shouldStop: (() -> Bool)?,
        onProgress: ((ScanProgressInfo) -> Void)?
    ) throws {
        let total = io.totalSizeBytes
        let chunkStep: UInt64 = 1024 * 1024
        var visited = Set<UInt64>()
        var cursor: UInt64 = 0
        var lastReportOffset: UInt64 = 0

        while cursor < total {
            if isCancelled(shouldStop) { break }

            let span = min(chunkStep, total - cursor)
            try sweepContiguousRegion(
                io: io,
                startOffset: cursor,
                endOffset: cursor + span,
                candidates: &candidates,
                visited: &visited,
                shouldStop: shouldStop
            )

            cursor += span
            if cursor - lastReportOffset >= 8 * chunkStep || cursor >= total {
                lastReportOffset = cursor
                let frac = total == 0 ? 1.0 : Double(cursor) / Double(total)
                onProgress?(ScanProgressInfo(
                    fractionCompleted: min(0.99, frac),
                    scannedBytes: cursor,
                    totalBytes: total,
                    foundCount: candidates.count,
                    statusText: "ディープスキャン中: \(ByteFormatter.format(cursor)) / \(ByteFormatter.format(total))"
                ))
            }
        }
    }

    private static func sweepContiguousRegion(
        io: RandomAccessDiskIO,
        startOffset: UInt64,
        endOffset: UInt64,
        candidates: inout [RecoveredCandidate],
        visited: inout Set<UInt64>,
        shouldStop: (() -> Bool)?
    ) throws {
        let chunkStep: UInt64 = 1024 * 1024
        let overlap: UInt64 = 2048
        var cursor = startOffset

        while cursor < endOffset {
            if isCancelled(shouldStop) { break }

            let logicalSpan = min(chunkStep, endOffset - cursor)
            let readLen = Int(min(logicalSpan + overlap, io.totalSizeBytes - cursor))
            guard readLen >= 512 else { break }

            if let buffer = try? io.readBytes(offset: cursor, length: readLen) {
                scanBufferForSignatures(
                    io: io,
                    buffer: buffer,
                    baseOffset: cursor,
                    logicalSpan: Int(logicalSpan),
                    candidates: &candidates,
                    visited: &visited
                )
            } else {
                try sweepBadSectors(
                    io: io,
                    start: cursor,
                    end: cursor + logicalSpan,
                    candidates: &candidates,
                    visited: &visited,
                    shouldStop: shouldStop
                )
            }

            cursor += logicalSpan
        }
    }

    private static func sweepBadSectors(
        io: RandomAccessDiskIO,
        start: UInt64,
        end: UInt64,
        candidates: inout [RecoveredCandidate],
        visited: inout Set<UInt64>,
        shouldStop: (() -> Bool)?
    ) throws {
        let smallStep: UInt64 = 4096
        var pos = start

        while pos < end {
            if isCancelled(shouldStop) { break }
            let readLen = Int(min(smallStep + 2048, io.totalSizeBytes - pos))
            if readLen >= 512, let buf = try? io.readBytes(offset: pos, length: readLen) {
                scanBufferForSignatures(
                    io: io,
                    buffer: buf,
                    baseOffset: pos,
                    logicalSpan: Int(min(smallStep, end - pos)),
                    candidates: &candidates,
                    visited: &visited
                )
            }
            pos += smallStep
        }
    }

    private static func scanBufferForSignatures(
        io: RandomAccessDiskIO,
        buffer: Data,
        baseOffset: UInt64,
        logicalSpan: Int,
        candidates: inout [RecoveredCandidate],
        visited: inout Set<UInt64>
    ) {
        var rel = 0
        while rel < logicalSpan && rel + 512 <= buffer.count {
            let absOffset = baseOffset + UInt64(rel)
            if !visited.contains(absOffset) && hasSignatureHint(buffer: buffer, at: rel) {
                visited.insert(absOffset)
                if let found = try? probeAtOffset(io: io, offset: absOffset) {
                    candidates.append(contentsOf: found)
                }
            }
            rel += 512
        }
    }

    private static func hasSignatureHint(buffer: Data, at rel: Int) -> Bool {
        if rel + 512 <= buffer.count,
           buffer.readU8(at: rel + 0x1FE) == 0x55,
           buffer.readU8(at: rel + 0x1FF) == 0xAA {
            return true
        }

        if rel + 1024 + 0x3A <= buffer.count,
           buffer.readU16LE(at: rel + 1024 + 0x38) == ExtFilesystemEngine.magic {
            return true
        }

        if rel + 0x24 <= buffer.count,
           buffer.readU32LE(at: rel + 0x20) == 0x4253_584E {
            return true
        }

        if rel + 1026 <= buffer.count {
            let b0 = buffer.readU8(at: rel + 1024) ?? 0
            let b1 = buffer.readU8(at: rel + 1025) ?? 0
            if b0 == 0x48 && (b1 == 0x2B || b1 == 0x58) {
                return true
            }
        }

        return false
    }

    private static func buildQuickBoundaries(io: RandomAccessDiskIO) -> [UInt64] {
        let total = io.totalSizeBytes
        let mib: UInt64 = 1024 * 1024
        let block = UInt64(io.logicalBlockSize)
        var set = Set<UInt64>()

        set.insert(63 * block)
        set.insert(64 * block)
        set.insert(2048 * 512)

        let cylBytes: UInt64 = 255 * 63 * 512
        for c in 1...128 {
            let off = UInt64(c) * cylBytes
            if off < total { set.insert(off) }
        }

        let headFineLimit = min(total, 2048 * mib)
        var pos = mib
        while pos < headFineLimit {
            set.insert(pos)
            if pos >= 512 { set.insert(pos - 512) }
            pos += mib
        }

        if total > 2048 * mib {
            let tailStart = total - 2048 * mib
            var tailPos = ByteFormatter.alignUp(tailStart, to: mib)
            while tailPos < total {
                set.insert(tailPos)
                if tailPos >= 512 { set.insert(tailPos - 512) }
                tailPos += mib
            }

            let midStep = 64 * mib
            var midPos = ByteFormatter.alignUp(headFineLimit, to: midStep)
            while midPos < tailStart {
                set.insert(midPos)
                if midPos >= 512 { set.insert(midPos - 512) }
                midPos += midStep
            }
        }

        return set.sorted()
    }

    private static func shouldSkipInsideVerified(offset: UInt64, candidates: [RecoveredCandidate]) -> Bool {
        let margin: UInt64 = 16 * 1024 * 1024
        for cand in candidates where cand.confidence >= .highBackupBoot && cand.sizeBytes > margin * 2 {
            if offset > cand.startOffsetBytes + margin && offset < cand.endOffsetBytes - margin {
                return true
            }
        }
        return false
    }

    private static func enqueueJumpOffsets(endBytes: UInt64, total: UInt64, into queue: inout [UInt64]) {
        let mib: UInt64 = 1024 * 1024
        var points: [UInt64] = [
            endBytes,
            ByteFormatter.alignUp(endBytes, to: 512),
            ByteFormatter.alignUp(endBytes, to: 4096),
            ByteFormatter.alignUp(endBytes, to: mib)
        ]

        for extraMb in 1...16 {
            points.append(ByteFormatter.alignUp(endBytes, to: mib) + UInt64(extraMb) * mib)
        }

        for off in points where off < total {
            queue.append(off)
            if off >= 512 {
                queue.append(off - 512)
            }
        }
    }

    private static func isCancelled(_ shouldStop: (() -> Bool)?) -> Bool {
        Task.isCancelled || (shouldStop?() == true)
    }

    private static func probeAtOffset(io: RandomAccessDiskIO, offset: UInt64) throws -> [RecoveredCandidate] {
        var found: [RecoveredCandidate] = []
        guard let head = try? io.readBytes(offset: offset, length: Int(min(2048, io.totalSizeBytes - offset))) else {
            return found
        }

        if NtfsFilesystemEngine.isValidBootSector(head),
           let ntfs = try? probeNtfs(io: io, offset: offset, boot: head) {
            found.append(ntfs)
        }

        if let fatOrExfat = try? probeFatOrExfat(io: io, offset: offset) {
            found.append(fatOrExfat)
        }

        if head.count >= 1200, let ext = try? probeExt(io: io, offset: offset, block: head) {
            found.append(ext)
        }

        if head.count >= 64, let apfs = probeApfs(io: io, offset: offset, head: head) {
            found.append(apfs)
        }

        if head.count >= 1060, let hfs = probeHfsPlus(io: io, offset: offset, block: head) {
            found.append(hfs)
        }

        return found
    }

    private static func probeNtfs(
        io: RandomAccessDiskIO,
        offset: UInt64,
        boot: Data
    ) throws -> RecoveredCandidate? {
        let bps = UInt64(boot.readU16LE(at: 0x0B) ?? 512)
        let spc = UInt64(boot.readU8(at: 0x0D) ?? 8)
        let clusterSize = bps * spc
        let bpbSectors = boot.readU64LE(at: 0x28) ?? 0
        let mftLcn = boot.readU64LE(at: 0x30) ?? 4
        let sizeBytes = (bpbSectors + 1) * bps

        guard sizeBytes >= 4 * 1024 * 1024, sizeBytes <= io.totalSizeBytes else { return nil }

        // Case 1: Primary boot sector at `offset`.
        if offset + sizeBytes <= io.totalSizeBytes {
            let mftOff = offset + mftLcn * clusterSize
            let hasMft = (try? checkMagic(io: io, offset: mftOff, ascii: "FILE")) ?? false
            let backupOff = offset + bpbSectors * bps
            let hasBackup = (try? checkMagic(io: io, offset: backupOff + 3, ascii: "NTFS    ")) ?? false

            if hasMft || hasBackup {
                let slice = try SliceDiskIO(parent: io, baseOffset: offset, sizeBytes: sizeBytes)
                let info = try? NtfsFilesystemEngine.inspect(io: slice)
                let files = (try? NtfsFilesystemEngine.listDirectory(io: slice)) ?? []
                let label = (info?.label.isEmpty == false ? info?.label : nil) ?? "NTFS Volume"

                return RecoveredCandidate(
                    id: UUID(),
                    filesystem: .ntfs,
                    label: label,
                    startOffsetBytes: offset,
                    sizeBytes: sizeBytes,
                    confidence: hasBackup ? .highBackupBoot : .mediumBootSector,
                    typeGuid: GptGuid.msBasicData,
                    mbrTypeCode: 0x07,
                    previewFiles: Array(files.prefix(50)),
                    note: hasBackup ? "プライマリ & バックアップブート一致" : "プライマリブート + $MFT 検出",
                    isSelected: true
                )
            }
        }

        // Case 2: `offset` is the NTFS Backup Boot Sector at partition tail (primary sector wiped).
        let spanToBackup = bpbSectors * bps
        if offset >= spanToBackup {
            let origin = offset - spanToBackup
            let mftOff = origin + mftLcn * clusterSize
            let hasMftAtOrigin = (try? checkMagic(io: io, offset: mftOff, ascii: "FILE")) ?? false

            if hasMftAtOrigin, origin + sizeBytes <= io.totalSizeBytes {
                let slice = try SliceDiskIO(parent: io, baseOffset: origin, sizeBytes: sizeBytes)
                let info = try? NtfsFilesystemEngine.inspect(io: slice)
                let files = (try? NtfsFilesystemEngine.listDirectory(io: slice)) ?? []
                let label = (info?.label.isEmpty == false ? info?.label : nil) ?? "Restored NTFS"

                return RecoveredCandidate(
                    id: UUID(),
                    filesystem: .ntfs,
                    label: label,
                    startOffsetBytes: origin,
                    sizeBytes: sizeBytes,
                    confidence: .highBackupBoot,
                    typeGuid: GptGuid.msBasicData,
                    mbrTypeCode: 0x07,
                    previewFiles: Array(files.prefix(50)),
                    note: "先頭セクタ破損を末尾のNTFSバックアップブートセクタと$MFTから復元",
                    isSelected: true
                )
            }
        }

        return nil
    }

    private static func probeFatOrExfat(io: RandomAccessDiskIO, offset: UInt64) throws -> RecoveredCandidate? {
        let maxSlice = io.totalSizeBytes - offset
        guard maxSlice >= 1024 * 1024 else { return nil }

        let probeSlice = try SliceDiskIO(parent: io, baseOffset: offset, sizeBytes: maxSlice)
        guard let info = try FatExfatPreviewer.inspect(io: probeSlice),
              info.totalBytes >= 1024 * 1024,
              offset + info.totalBytes <= io.totalSizeBytes else {
            return nil
        }

        let exactSlice = try SliceDiskIO(parent: io, baseOffset: offset, sizeBytes: info.totalBytes)
        let files = (try? FatExfatPreviewer.listRoot(io: exactSlice)) ?? []

        return RecoveredCandidate(
            id: UUID(),
            filesystem: info.kind,
            label: info.label,
            startOffsetBytes: offset,
            sizeBytes: info.totalBytes,
            confidence: .mediumBootSector,
            typeGuid: info.isEfiPartition ? GptGuid.efiSystem : GptGuid.msBasicData,
            mbrTypeCode: info.isEfiPartition ? 0xEF : GptGuid.mbrCode(for: info.kind),
            previewFiles: Array(files.prefix(50)),
            note: info.isEfiPartition ? "EFIシステムパーティションを検出" : "\(info.kind.rawValue) ブートセクタを検出",
            isSelected: true
        )
    }

    private static func probeExt(io: RandomAccessDiskIO, offset: UInt64, block: Data) throws -> RecoveredCandidate? {
        guard block.readU16LE(at: 1024 + 0x38) == ExtFilesystemEngine.magic else { return nil }
        let blockGroupNr = block.readU16LE(at: 1024 + 0x5A) ?? 0
        guard blockGroupNr == 0 else { return nil }

        let maxSlice = io.totalSizeBytes - offset
        guard maxSlice >= 2 * 1024 * 1024 else { return nil }

        let probeSlice = try SliceDiskIO(parent: io, baseOffset: offset, sizeBytes: maxSlice)
        guard let info = try ExtFilesystemEngine.inspect(io: probeSlice),
              info.totalBytes >= 2 * 1024 * 1024,
              offset + info.totalBytes <= io.totalSizeBytes else {
            return nil
        }

        let exactSlice = try SliceDiskIO(parent: io, baseOffset: offset, sizeBytes: info.totalBytes)
        let files = (try? ExtFilesystemEngine.listDirectory(io: exactSlice, inodeNum: 2)) ?? []
        let label = info.label.isEmpty ? "\(info.kind.rawValue) Volume" : info.label

        return RecoveredCandidate(
            id: UUID(),
            filesystem: info.kind,
            label: label,
            startOffsetBytes: offset,
            sizeBytes: info.totalBytes,
            confidence: .mediumBootSector,
            typeGuid: GptGuid.linuxFilesystem,
            mbrTypeCode: 0x83,
            previewFiles: Array(files.prefix(50)),
            note: "EXT スーパーブロック (UUID: \(info.uuidString.prefix(8))...)",
            isSelected: true
        )
    }

    private static func probeApfs(io: RandomAccessDiskIO, offset: UInt64, head: Data) -> RecoveredCandidate? {
        guard head.readAscii(at: 0x20, maxLength: 4) == "NXSB" else { return nil }
        let blockSize = UInt64(head.readU32LE(at: 0x24) ?? 0)
        let blockCount = head.readU64LE(at: 0x28) ?? 0
        guard blockSize >= 4096, blockSize <= 65536, blockCount > 0 else { return nil }

        let sizeBytes = blockSize * blockCount
        guard sizeBytes >= 4 * 1024 * 1024, offset + sizeBytes <= io.totalSizeBytes else { return nil }

        return RecoveredCandidate(
            id: UUID(),
            filesystem: .apfs,
            label: "APFS Container",
            startOffsetBytes: offset,
            sizeBytes: sizeBytes,
            confidence: .mediumBootSector,
            typeGuid: GptGuid.appleApfs,
            mbrTypeCode: 0xAF,
            previewFiles: [],
            note: "APFS コンテナスーパーブロック (NXSB) を検出",
            isSelected: true
        )
    }

    private static func probeHfsPlus(io: RandomAccessDiskIO, offset: UInt64, block: Data) -> RecoveredCandidate? {
        let sig = block.readAscii(at: 1024, maxLength: 2)
        guard sig == "H+" || sig == "HX" else { return nil }

        let version = block.readU16BE(at: 1026) ?? 0
        guard version == 4 || version == 5 else { return nil }

        let blockSize = UInt64(block.readU32BE(at: 1024 + 40) ?? 0)
        let totalBlocks = UInt64(block.readU32BE(at: 1024 + 44) ?? 0)
        guard blockSize >= 512, totalBlocks > 0 else { return nil }

        let sizeBytes = blockSize * totalBlocks
        guard sizeBytes >= 2 * 1024 * 1024, offset + sizeBytes <= io.totalSizeBytes else { return nil }

        return RecoveredCandidate(
            id: UUID(),
            filesystem: .hfsPlus,
            label: "Mac OS Extended",
            startOffsetBytes: offset,
            sizeBytes: sizeBytes,
            confidence: .mediumBootSector,
            typeGuid: GptGuid.appleHfsPlus,
            mbrTypeCode: 0xAF,
            previewFiles: [],
            note: "HFS+ ボリュームヘッダを検出",
            isSelected: true
        )
    }

    private static func inspectCandidate(
        io: RandomAccessDiskIO,
        offset: UInt64,
        hintSize: UInt64,
        hintLabel: String,
        hintTypeGuid: String,
        confidence: RecoveryConfidence,
        note: String
    ) -> RecoveredCandidate? {
        guard offset + hintSize <= io.totalSizeBytes,
              let slice = try? SliceDiskIO(parent: io, baseOffset: offset, sizeBytes: hintSize) else {
            return nil
        }

        if let ntfs = try? NtfsFilesystemEngine.inspect(io: slice) {
            let files = (try? NtfsFilesystemEngine.listDirectory(io: slice)) ?? []
            let label = ntfs.label.isEmpty ? (hintLabel.isEmpty ? "NTFS" : hintLabel) : ntfs.label
            return RecoveredCandidate(
                id: UUID(),
                filesystem: .ntfs,
                label: label,
                startOffsetBytes: offset,
                sizeBytes: hintSize,
                confidence: confidence,
                typeGuid: GptGuid.msBasicData,
                mbrTypeCode: 0x07,
                previewFiles: Array(files.prefix(50)),
                note: note,
                isSelected: true
            )
        }

        if let ext = try? ExtFilesystemEngine.inspect(io: slice) {
            let files = (try? ExtFilesystemEngine.listDirectory(io: slice, inodeNum: 2)) ?? []
            let label = ext.label.isEmpty ? (hintLabel.isEmpty ? ext.kind.rawValue : hintLabel) : ext.label
            return RecoveredCandidate(
                id: UUID(),
                filesystem: ext.kind,
                label: label,
                startOffsetBytes: offset,
                sizeBytes: hintSize,
                confidence: confidence,
                typeGuid: GptGuid.linuxFilesystem,
                mbrTypeCode: 0x83,
                previewFiles: Array(files.prefix(50)),
                note: note,
                isSelected: true
            )
        }

        if let fat = try? FatExfatPreviewer.inspect(io: slice) {
            let files = (try? FatExfatPreviewer.listRoot(io: slice)) ?? []
            let label = fat.label.isEmpty ? hintLabel : fat.label
            return RecoveredCandidate(
                id: UUID(),
                filesystem: fat.kind,
                label: label,
                startOffsetBytes: offset,
                sizeBytes: hintSize,
                confidence: confidence,
                typeGuid: fat.isEfiPartition ? GptGuid.efiSystem : GptGuid.msBasicData,
                mbrTypeCode: GptGuid.mbrCode(for: fat.kind),
                previewFiles: Array(files.prefix(50)),
                note: note,
                isSelected: true
            )
        }

        let fs = inferFilesystem(fromTypeGuid: hintTypeGuid)
        return RecoveredCandidate(
            id: UUID(),
            filesystem: fs,
            label: hintLabel.isEmpty ? fs.rawValue : hintLabel,
            startOffsetBytes: offset,
            sizeBytes: hintSize,
            confidence: confidence,
            typeGuid: hintTypeGuid,
            mbrTypeCode: GptGuid.mbrCode(for: fs),
            previewFiles: [],
            note: note,
            isSelected: true
        )
    }

    private static func inferFilesystem(fromTypeGuid guid: String) -> FilesystemKind {
        switch guid.uppercased() {
        case GptGuid.efiSystem: return .efiSystem
        case GptGuid.appleApfs: return .apfs
        case GptGuid.appleHfsPlus: return .hfsPlus
        case GptGuid.linuxFilesystem: return .ext3
        default: return .unknown
        }
    }

    private static func checkMagic(io: RandomAccessDiskIO, offset: UInt64, ascii: String) throws -> Bool {
        let len = ascii.utf8.count
        guard offset + UInt64(len) <= io.totalSizeBytes else { return false }
        let data = try io.readBytes(offset: offset, length: len)
        return data.readAscii(at: 0, maxLength: len) == ascii
    }

    private static func deduplicate(_ list: [RecoveredCandidate]) -> [RecoveredCandidate] {
        var map: [String: RecoveredCandidate] = [:]

        for item in list {
            let key = "\(item.startOffsetBytes)-\(item.sizeBytes)-\(item.filesystem.rawValue)"
            if let existing = map[key] {
                if item.confidence > existing.confidence {
                    map[key] = item
                }
            } else {
                map[key] = item
            }
        }

        return map.values.sorted {
            if $0.startOffsetBytes != $1.startOffsetBytes {
                return $0.startOffsetBytes < $1.startOffsetBytes
            }
            return $0.confidence > $1.confidence
        }
    }

    private static func markOptimalNonOverlapping(_ sorted: [RecoveredCandidate]) -> [RecoveredCandidate] {
        var items = sorted.map { item -> RecoveredCandidate in
            var copy = item
            copy.isSelected = false
            return copy
        }

        let rankedIndices = items.indices.sorted { lhs, rhs in
            if items[lhs].confidence != items[rhs].confidence {
                return items[lhs].confidence > items[rhs].confidence
            }
            return items[lhs].sizeBytes > items[rhs].sizeBytes
        }

        var chosenRanges: [(UInt64, UInt64)] = []
        for idx in rankedIndices {
            let cand = items[idx]
            let overlaps = chosenRanges.contains { (s, e) in
                cand.startOffsetBytes < e && cand.endOffsetBytes > s
            }
            if !overlaps {
                items[idx].isSelected = true
                chosenRanges.append((cand.startOffsetBytes, cand.endOffsetBytes))
            }
        }

        return items
    }
}
