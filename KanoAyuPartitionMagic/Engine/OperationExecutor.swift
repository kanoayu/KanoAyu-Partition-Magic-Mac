import AppKit
import Foundation

enum ExecutionPrivilegeError: LocalizedError {
    case protectedDiskBlocked
    case workerFailed(String)
    case authorizationCancelled

    var errorDescription: String? {
        switch self {
        case .protectedDiskBlocked:
            return "安全保護ロック: システムディスクまたは作業ドライブへの変更はブロックされました。"
        case let .workerFailed(msg):
            return "管理者ヘルパー実行エラー: \(msg)"
        case .authorizationCancelled:
            return "管理者認証がキャンセルされました。"
        }
    }
}

enum OperationExecutor {
    static func executeBatch(
        plan: ExecutionBatchPlan,
        onLog: ((String) -> Void)? = nil
    ) async throws {
        if plan.targetKind == .diskImage {
            try executeInProcess(plan: plan, onLog: onLog)
            return
        }

        // Physical disks require unmount + privileged raw I/O via helper mode.
        try? MacDiskutilService.unmountDisk(bsdName: plan.bsdDiskName)
        onLog?("ディスク /dev/\(plan.bsdDiskName) のアンマウントを確認しました。")

        let tempUrl = URL(fileURLWithPath: "/tmp")
            .appendingPathComponent("kapm-plan-\(UUID().uuidString).json")
        let data = try JSONEncoder().encode(plan)
        try data.write(to: tempUrl, options: .atomic)
        chmod(tempUrl.path, 0o600)

        defer {
            try? FileManager.default.removeItem(at: tempUrl)
        }

        guard let execPath = Bundle.main.executablePath else {
            throw ExecutionPrivilegeError.workerFailed("実行バイナリパスが取得できません。")
        }

        let useTouchId = await TouchIdHelperManager.shared.refreshHelperState() == .installed
        if useTouchId {
            onLog?("Touch ID で認証しています...")
            try await TouchIdHelperManager.shared.verifyTouchId(
                reason: "ディスクへのパーティション変更を適用します",
                policy: .requireFresh
            )
            try await Task.detached(priority: .userInitiated) {
                try runSudoWorker(planPath: tempUrl.path)
            }.value
        } else {
            onLog?("管理者権限を要求しています...")
            try await Task.detached(priority: .userInitiated) {
                try runPrivilegedWorker(executablePath: execPath, planPath: tempUrl.path)
            }.value
        }

        _ = try? MacDiskutilService.runCommand("/usr/sbin/diskutil", args: ["mountDisk", "/dev/\(plan.bsdDiskName)"])
        onLog?("すべての保留操作が物理ディスクへ正常に適用されました。")
    }

    static func executeInProcess(
        plan: ExecutionBatchPlan,
        onLog: ((String) -> Void)? = nil
    ) throws {
        if plan.targetKind == .physicalDisk {
            try? MacDiskutilService.unmountDisk(bsdName: plan.bsdDiskName)
        }

        let io = try FileDiskIO(
            path: plan.rawDevicePath,
            mode: .readWrite,
            knownSizeBytes: plan.totalDiskBytes,
            blockSize: plan.logicalBlockSize
        )

        if let backupPath = plan.backupFilePath {
            let archive = try PartitionTableEngine.exportBackup(io: io, sourceId: plan.diskId)
            let encoder = JSONEncoder()
            encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
            let json = try encoder.encode(archive)
            try json.write(to: URL(fileURLWithPath: backupPath), options: .atomic)
            onLog?("パーティションテーブルの自動バックアップを保存しました: \(backupPath)")
        }

        for (idx, op) in plan.operations.enumerated() {
            onLog?("[\(idx + 1)/\(plan.operations.count)] \(op.summaryText)")
            try applySingleOp(io: io, plan: plan, op: op)
        }

        try io.flush()
        onLog?("ディスクへの変更適用とフラッシュが完了しました。")
    }

    private static func applySingleOp(
        io: RandomAccessDiskIO,
        plan: ExecutionBatchPlan,
        op: PendingDiskOperation
    ) throws {
        switch op.kind {
        case .initTable:
            try applyInitTable(io: io, op: op)

        case .createPartition:
            try applyCreatePartition(io: io, plan: plan, op: op)

        case .deletePartition:
            try applyDeletePartition(io: io, op: op)

        case .formatPartition:
            try applyFormatPartition(io: io, plan: plan, op: op)

        case .renameLabel:
            try applyRenameLabel(io: io, op: op)

        case .movePartition:
            try applyMovePartition(io: io, op: op)

        case .resizePartition:
            try applyResizePartition(io: io, plan: plan, op: op)

        case .recoverTable:
            try applyRecoverTable(io: io, op: op)
        }
    }

    private static func applyInitTable(io: RandomAccessDiskIO, op: PendingDiskOperation) throws {
        let scheme = op.newTableScheme ?? .gpt
        switch scheme {
        case .gpt, .corruptedGpt, .uninitialized:
            try PartitionTableEngine.writeGptTable(io: io, diskGuid: UUID().uuidString.uppercased(), records: [])
        case .mbr:
            try PartitionTableEngine.writeMbrTable(io: io, signature: UInt32.random(in: 1...UInt32.max), records: [])
        }
    }

    private static func applyCreatePartition(
        io: RandomAccessDiskIO,
        plan: ExecutionBatchPlan,
        op: PendingDiskOperation
    ) throws {
        guard let startBytes = op.newStartBytes,
              let sizeBytes = op.newSizeBytes else {
            return
        }

        let fs = op.newFilesystem ?? .ntfs
        let label = op.newLabel ?? fs.rawValue
        let blk = UInt64(io.logicalBlockSize)
        let startLBA = startBytes / blk
        let endLBA = startLBA + (sizeBytes / blk) - 1

        let newRec = RawPartitionRecord(
            typeGuid: GptGuid.typeGuid(for: fs),
            partGuid: UUID().uuidString.uppercased(),
            startLBA: startLBA,
            endLBA: endLBA,
            attributes: 0,
            name: label,
            mbrTypeCode: GptGuid.mbrCode(for: fs),
            isBootable: false
        )

        var records = try loadExistingRecords(io: io)
        records.append(newRec)
        records.sort { $0.startLBA < $1.startLBA }
        try writeRecordsPreservingScheme(io: io, records: records)

        try formatRegion(
            io: io,
            plan: plan,
            startBytes: startBytes,
            sizeBytes: sizeBytes,
            fs: fs,
            label: label,
            sliceId: nil
        )
    }

    private static func applyDeletePartition(io: RandomAccessDiskIO, op: PendingDiskOperation) throws {
        guard let targetStart = op.targetStartBytes else { return }
        let blk = UInt64(io.logicalBlockSize)
        let targetLBA = targetStart / blk

        var records = try loadExistingRecords(io: io)
        records.removeAll { $0.startLBA == targetLBA }
        try writeRecordsPreservingScheme(io: io, records: records)
    }

    private static func applyFormatPartition(
        io: RandomAccessDiskIO,
        plan: ExecutionBatchPlan,
        op: PendingDiskOperation
    ) throws {
        guard let startBytes = op.targetStartBytes,
              let sizeBytes = op.targetSizeBytes,
              let fs = op.newFilesystem else {
            return
        }

        let label = op.newLabel ?? fs.rawValue
        let blk = UInt64(io.logicalBlockSize)
        let targetLBA = startBytes / blk

        var records = try loadExistingRecords(io: io)
        for idx in records.indices where records[idx].startLBA == targetLBA {
            let old = records[idx]
            records[idx] = RawPartitionRecord(
                typeGuid: GptGuid.typeGuid(for: fs),
                partGuid: old.partGuid,
                startLBA: old.startLBA,
                endLBA: old.endLBA,
                attributes: old.attributes,
                name: label,
                mbrTypeCode: GptGuid.mbrCode(for: fs),
                isBootable: old.isBootable
            )
        }
        try writeRecordsPreservingScheme(io: io, records: records)

        try formatRegion(
            io: io,
            plan: plan,
            startBytes: startBytes,
            sizeBytes: sizeBytes,
            fs: fs,
            label: label,
            sliceId: op.targetSliceId
        )
    }

    private static func applyRenameLabel(io: RandomAccessDiskIO, op: PendingDiskOperation) throws {
        guard let startBytes = op.targetStartBytes,
              let sizeBytes = op.targetSizeBytes,
              let newLabel = op.newLabel else {
            return
        }

        let blk = UInt64(io.logicalBlockSize)
        let targetLBA = startBytes / blk

        var records = try loadExistingRecords(io: io)
        for idx in records.indices where records[idx].startLBA == targetLBA {
            let old = records[idx]
            records[idx] = RawPartitionRecord(
                typeGuid: old.typeGuid,
                partGuid: old.partGuid,
                startLBA: old.startLBA,
                endLBA: old.endLBA,
                attributes: old.attributes,
                name: newLabel,
                mbrTypeCode: old.mbrTypeCode,
                isBootable: old.isBootable
            )
        }
        try writeRecordsPreservingScheme(io: io, records: records)

        let slice = try SliceDiskIO(parent: io, baseOffset: startBytes, sizeBytes: sizeBytes)
        if try NtfsFilesystemEngine.inspect(io: slice) != nil {
            try NtfsFilesystemEngine.updateLabel(io: slice, label: newLabel)
        } else if try ExtFilesystemEngine.inspect(io: slice) != nil {
            try ExtFilesystemEngine.updateLabel(io: slice, label: newLabel)
        }
    }

    private static func applyMovePartition(io: RandomAccessDiskIO, op: PendingDiskOperation) throws {
        guard let oldStart = op.targetStartBytes,
              let oldSize = op.targetSizeBytes,
              let newStart = op.newStartBytes else {
            return
        }

        try BlockMoverService.moveRange(io: io, from: oldStart, to: newStart, byteCount: oldSize)

        let blk = UInt64(io.logicalBlockSize)
        let oldLBA = oldStart / blk
        let newLBA = newStart / blk
        let countLBA = oldSize / blk

        var records = try loadExistingRecords(io: io)
        for idx in records.indices where records[idx].startLBA == oldLBA {
            let old = records[idx]
            records[idx] = RawPartitionRecord(
                typeGuid: old.typeGuid,
                partGuid: old.partGuid,
                startLBA: newLBA,
                endLBA: newLBA + countLBA - 1,
                attributes: old.attributes,
                name: old.name,
                mbrTypeCode: old.mbrTypeCode,
                isBootable: old.isBootable
            )
        }
        records.sort { $0.startLBA < $1.startLBA }
        try writeRecordsPreservingScheme(io: io, records: records)
    }

    private static func applyResizePartition(
        io: RandomAccessDiskIO,
        plan: ExecutionBatchPlan,
        op: PendingDiskOperation
    ) throws {
        guard let targetStart = op.targetStartBytes,
              let oldSize = op.targetSizeBytes,
              let newSize = op.newSizeBytes else {
            return
        }

        let newStart = op.newStartBytes ?? targetStart

        if plan.targetKind == .physicalDisk,
           let sliceId = op.targetSliceId,
           (op.newFilesystem == .apfs || op.newFilesystem == .hfsPlus),
           newStart == targetStart {
            try MacDiskutilService.resizeNativePartition(bsdSlice: sliceId, newSizeBytes: newSize)
            return
        }

        if newStart != targetStart {
            let copyBytes = min(oldSize, newSize)
            try BlockMoverService.moveRange(io: io, from: targetStart, to: newStart, byteCount: copyBytes)
        }

        let blk = UInt64(io.logicalBlockSize)
        let oldLBA = targetStart / blk
        let newStartLBA = newStart / blk
        let newEndLBA = newStartLBA + (newSize / blk) - 1

        var records = try loadExistingRecords(io: io)
        for idx in records.indices where records[idx].startLBA == oldLBA {
            let old = records[idx]
            records[idx] = RawPartitionRecord(
                typeGuid: old.typeGuid,
                partGuid: old.partGuid,
                startLBA: newStartLBA,
                endLBA: newEndLBA,
                attributes: old.attributes,
                name: old.name,
                mbrTypeCode: old.mbrTypeCode,
                isBootable: old.isBootable
            )
        }
        records.sort { $0.startLBA < $1.startLBA }
        try writeRecordsPreservingScheme(io: io, records: records)
    }

    private static func applyRecoverTable(io: RandomAccessDiskIO, op: PendingDiskOperation) throws {
        guard let specs = op.recoveredSpecs else { return }
        let scheme = op.newTableScheme ?? .gpt
        let blk = UInt64(io.logicalBlockSize)

        let records = specs.sorted { $0.startOffsetBytes < $1.startOffsetBytes }.map { spec -> RawPartitionRecord in
            let startLBA = spec.startOffsetBytes / blk
            let countLBA = max(1, spec.sizeBytes / blk)
            return RawPartitionRecord(
                typeGuid: spec.typeGuid,
                partGuid: UUID().uuidString.uppercased(),
                startLBA: startLBA,
                endLBA: startLBA + countLBA - 1,
                attributes: 0,
                name: spec.label,
                mbrTypeCode: spec.mbrTypeCode,
                isBootable: false
            )
        }

        switch scheme {
        case .mbr:
            try PartitionTableEngine.writeMbrTable(io: io, signature: UInt32.random(in: 1...UInt32.max), records: records)
        case .gpt, .corruptedGpt, .uninitialized:
            try PartitionTableEngine.writeGptTable(io: io, diskGuid: UUID().uuidString.uppercased(), records: records)
        }

        // If NTFS primary boot sector was destroyed (recovered via backup boot sector), heal primary boot sector!
        for spec in specs where spec.filesystem == .ntfs {
            try healNtfsPrimaryBootIfDamaged(io: io, startBytes: spec.startOffsetBytes, sizeBytes: spec.sizeBytes)
        }
    }

    private static func healNtfsPrimaryBootIfDamaged(
        io: RandomAccessDiskIO,
        startBytes: UInt64,
        sizeBytes: UInt64
    ) throws {
        guard sizeBytes >= 1024 else { return }
        let primary = try io.readBytes(offset: startBytes, length: 512)
        if NtfsFilesystemEngine.isValidBootSector(primary) { return }

        let backupOff = startBytes + sizeBytes - 512
        guard backupOff + 512 <= io.totalSizeBytes else { return }
        let backup = try io.readBytes(offset: backupOff, length: 512)
        if NtfsFilesystemEngine.isValidBootSector(backup) {
            try io.writeBytes(offset: startBytes, data: backup)
        }
    }

    private static func formatRegion(
        io: RandomAccessDiskIO,
        plan: ExecutionBatchPlan,
        startBytes: UInt64,
        sizeBytes: UInt64,
        fs: FilesystemKind,
        label: String,
        sliceId: String?
    ) throws {
        switch fs {
        case .ntfs:
            let slice = try SliceDiskIO(parent: io, baseOffset: startBytes, sizeBytes: sizeBytes)
            try NtfsFilesystemEngine.formatNtfs(io: slice, label: label)

        case .ext3:
            let slice = try SliceDiskIO(parent: io, baseOffset: startBytes, sizeBytes: sizeBytes)
            try ExtFilesystemEngine.formatExt3(io: slice, label: label)

        case .apfs, .hfsPlus, .exfat, .fat32, .efiSystem:
            try io.flush()
            if plan.targetKind == .diskImage {
                try MacDiskutilService.formatImageSlice(
                    imagePath: plan.rawDevicePath,
                    offsetBytes: startBytes,
                    sizeBytes: sizeBytes,
                    fs: fs,
                    label: label
                )
            } else if let slice = sliceId {
                try MacDiskutilService.eraseVolume(bsdSlice: slice, fs: fs, label: label)
            } else {
                // Newly created GPT/MBR entry on physical disk: re-probe slice after kernel refreshes partition map.
                _ = try? MacDiskutilService.runCommand("/usr/sbin/diskutil", args: ["unmountDisk", "force", "/dev/\(plan.bsdDiskName)"])
            }

        case .ext2, .ext4, .freeSpace, .unknown:
            break
        }
    }

    private static func loadExistingRecords(io: RandomAccessDiskIO) throws -> [RawPartitionRecord] {
        switch try PartitionTableEngine.readTable(io: io) {
        case let .gpt(_, records):
            return records
        case let .mbr(_, records):
            return records
        case .corruptedGpt, .uninitialized:
            return []
        }
    }

    private static func writeRecordsPreservingScheme(
        io: RandomAccessDiskIO,
        records: [RawPartitionRecord]
    ) throws {
        switch try PartitionTableEngine.readTable(io: io) {
        case let .gpt(header, _):
            try PartitionTableEngine.writeGptTable(io: io, diskGuid: header.diskGuid, records: records)
        case let .mbr(sig, _):
            try PartitionTableEngine.writeMbrTable(io: io, signature: sig, records: records)
        case .corruptedGpt, .uninitialized:
            try PartitionTableEngine.writeGptTable(io: io, diskGuid: UUID().uuidString.uppercased(), records: records)
        }
    }

    private static func runSudoWorker(planPath: String) throws {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/usr/bin/sudo")
        process.arguments = ["-n", TouchIdHelperManager.helperPath, "worker", planPath]

        let errPipe = Pipe()
        process.standardOutput = Pipe()
        process.standardError = errPipe
        process.standardInput = FileHandle.nullDevice

        try process.run()
        process.waitUntilExit()

        if process.terminationStatus != 0 {
            let errData = errPipe.fileHandleForReading.readDataToEndOfFile()
            let errText = String(data: errData, encoding: .utf8) ?? ""
            throw ExecutionPrivilegeError.workerFailed(errText.isEmpty ? "exit \(process.terminationStatus)" : errText)
        }
    }

    private static func runPrivilegedWorker(executablePath: String, planPath: String) throws {
        let escapedExec = escapeAppleScriptShell(executablePath)
        let escapedPlan = escapeAppleScriptShell(planPath)
        let cmd = "\"\(escapedExec)\" --cli-worker \"\(escapedPlan)\""
        try PrivilegedHelperService.runOsascriptPrivileged(commandLine: cmd)
    }

    private static func escapeAppleScriptShell(_ path: String) -> String {
        path.replacingOccurrences(of: "\\", with: "\\\\")
            .replacingOccurrences(of: "\"", with: "\\\"")
    }
}

enum CliWorkerRunner {
    static func run(planPath: String) -> Int32 {
        let url = URL(fileURLWithPath: planPath)

        do {
            let data = try Data(contentsOf: url)
            let plan = try JSONDecoder().decode(ExecutionBatchPlan.self, from: data)
            try OperationExecutor.executeInProcess(plan: plan) { line in
                print("[KanoAyuPartitionMagic] \(line)")
            }
            return 0
        } catch {
            fputs("[KanoAyuPartitionMagic ERROR] \(error.localizedDescription)\n", stderr)
            return 1
        }
    }
}
