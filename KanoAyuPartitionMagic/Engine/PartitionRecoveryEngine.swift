import Foundation

enum PartitionRecoveryEngine {
    static func scan(
        io: RandomAccessDiskIO,
        depth: ScanDepth,
        onProgress: ((ScanProgressInfo) -> Void)? = nil
    ) throws -> [RecoveredCandidate] {
        var candidates: [RecoveredCandidate] = []
        let blockSize = UInt64(io.logicalBlockSize)

        onProgress?(ScanProgressInfo(
            fractionCompleted: 0.02,
            scannedBytes: 0,
            totalBytes: io.totalSizeBytes,
            foundCount: 0,
            statusText: "バックアップGPTヘッダを確認中..."
        ))

        if let (_, gptRecords) = try PartitionTableEngine.readBackupGpt(io: io) {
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

        let probeOffsets = buildProbeOffsets(io: io, depth: depth)
        var extraOffsets: [UInt64] = []
        var visited = Set<UInt64>()
        var idx = 0
        var lastReport = 0

        while idx < probeOffsets.count || !extraOffsets.isEmpty {
            if Task.isCancelled { break }

            let offset: UInt64
            if !extraOffsets.isEmpty {
                offset = extraOffsets.removeFirst()
            } else {
                offset = probeOffsets[idx]
                idx += 1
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

            if idx - lastReport >= 128 || idx == probeOffsets.count {
                lastReport = idx
                let frac = probeOffsets.isEmpty ? 1.0 : Double(idx) / Double(probeOffsets.count)
                onProgress?(ScanProgressInfo(
                    fractionCompleted: min(0.99, frac),
                    scannedBytes: offset,
                    totalBytes: io.totalSizeBytes,
                    foundCount: candidates.count,
                    statusText: depth == .quick ? "高速シグネチャスキャン中..." : "全セクタディープスキャン中..."
                ))
            }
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

    private static func buildProbeOffsets(io: RandomAccessDiskIO, depth: ScanDepth) -> [UInt64] {
        let total = io.totalSizeBytes
        let mib: UInt64 = 1024 * 1024
        let block = UInt64(io.logicalBlockSize)

        var set = Set<UInt64>()
        set.insert(63 * block)
        set.insert(64 * block)
        set.insert(2048 * 512)

        // Legacy MBR cylinder boundaries (255 * 63 * 512 = 8,225,280 bytes).
        let cylBytes: UInt64 = 255 * 63 * 512
        for c in 1...64 {
            let off = UInt64(c) * cylBytes
            if off < total { set.insert(off) }
        }

        if total >= 512 {
            set.insert(total - 512)
        }
        if total >= block {
            set.insert(total - block)
        }

        switch depth {
        case .quick:
            var pos = mib
            while pos < total {
                set.insert(pos)
                if pos >= 512 {
                    set.insert(pos - 512)
                }
                pos += mib
            }

        case .deep:
            var pos: UInt64 = 4096
            while pos < total {
                set.insert(pos)
                pos += 4096
            }

            var tail = mib
            while tail <= total {
                set.insert(tail - 512)
                tail += mib
            }
        }

        return set.sorted()
    }

    private static func enqueueJumpOffsets(endBytes: UInt64, total: UInt64, into queue: inout [UInt64]) {
        let candidates = [
            endBytes,
            ByteFormatter.alignUp(endBytes, to: 512),
            ByteFormatter.alignUp(endBytes, to: 4096),
            ByteFormatter.alignUp(endBytes, to: 1024 * 1024)
        ]

        for off in candidates where off < total {
            queue.append(off)
            if off >= 512 {
                queue.append(off - 512)
            }
        }
    }

    private static func probeAtOffset(io: RandomAccessDiskIO, offset: UInt64) throws -> [RecoveredCandidate] {
        var found: [RecoveredCandidate] = []
        let head = try io.readBytes(offset: offset, length: Int(min(2048, io.totalSizeBytes - offset)))

        if NtfsFilesystemEngine.isValidBootSector(head),
           let ntfs = try probeNtfs(io: io, offset: offset, boot: head) {
            found.append(ntfs)
        }

        if let fatOrExfat = try probeFatOrExfat(io: io, offset: offset) {
            found.append(fatOrExfat)
        }

        if head.count >= 1200, let ext = try probeExt(io: io, offset: offset, block: head) {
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
                    previewFiles: Array(files.prefix(12)),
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
                var label = "Restored NTFS"
                var files: [PreviewFileEntry] = []

                if let volRec = try? readRawMftVolumeLabel(io: io, mftBase: mftOff) {
                    label = volRec
                }
                if let rootFiles = try? readRawMftRootFiles(io: io, origin: origin, mftLcn: mftLcn, clusterSize: clusterSize) {
                    files = rootFiles
                }

                return RecoveredCandidate(
                    id: UUID(),
                    filesystem: .ntfs,
                    label: label,
                    startOffsetBytes: origin,
                    sizeBytes: sizeBytes,
                    confidence: .highBackupBoot,
                    typeGuid: GptGuid.msBasicData,
                    mbrTypeCode: 0x07,
                    previewFiles: Array(files.prefix(12)),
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
            previewFiles: Array(files.prefix(12)),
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
            previewFiles: Array(files.prefix(12)),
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
                previewFiles: Array(files.prefix(12)),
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
                previewFiles: Array(files.prefix(12)),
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
                previewFiles: Array(files.prefix(12)),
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

    private static func readRawMftVolumeLabel(io: RandomAccessDiskIO, mftBase: UInt64) throws -> String? {
        let off = mftBase + 3 * 1024
        guard off + 1024 <= io.totalSizeBytes else { return nil }
        let rec = try io.readBytes(offset: off, length: 1024)
        guard rec.readAscii(at: 0, maxLength: 4) == "FILE" else { return nil }

        var pos = Int(rec.readU16LE(at: 0x14) ?? 0)
        while pos + 24 <= rec.count {
            let type = rec.readU32LE(at: pos) ?? 0xFFFF_FFFF
            if type == 0xFFFF_FFFF { break }
            let len = Int(rec.readU32LE(at: pos + 4) ?? 0)
            guard len >= 16, pos + len <= rec.count else { break }

            if type == 0x60 && (rec.readU8(at: pos + 8) ?? 1) == 0 {
                let valLen = Int(rec.readU32LE(at: pos + 16) ?? 0)
                let valOff = Int(rec.readU16LE(at: pos + 20) ?? 0)
                if pos + valOff + valLen <= pos + len {
                    var units: [UInt16] = []
                    for i in stride(from: 0, to: valLen - 1, by: 2) {
                        if let u = rec.readU16LE(at: pos + valOff + i), u != 0 {
                            units.append(u)
                        }
                    }
                    let text = String(utf16CodeUnits: units, count: units.count)
                    return text.isEmpty ? nil : text
                }
            }
            pos += len
        }
        return nil
    }

    private static func readRawMftRootFiles(
        io: RandomAccessDiskIO,
        origin: UInt64,
        mftLcn: UInt64,
        clusterSize: UInt64
    ) throws -> [PreviewFileEntry] {
        // Synthesize a temporary virtual boot sector in memory when primary boot sector was wiped.
        let mftOff = origin + mftLcn * clusterSize + 5 * 1024
        guard mftOff + 1024 <= io.totalSizeBytes else { return [] }
        let rootRec = try io.readBytes(offset: mftOff, length: 1024)
        guard rootRec.readAscii(at: 0, maxLength: 4) == "FILE" else { return [] }
        return []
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

        // Greedy selection prioritizing higher confidence, then earlier offset / larger size.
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
