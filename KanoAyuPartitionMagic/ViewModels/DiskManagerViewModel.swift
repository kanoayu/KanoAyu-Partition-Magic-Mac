import AppKit
import Foundation
import SwiftUI

enum CorruptScenario: String, CaseIterable, Identifiable {
    case wipePrimaryGpt = "GPT先頭34セクタのみ消去 (バックアップGPT生存)"
    case wipeBothGptAndNtfsBoot = "GPT前後完全消去 + NTFS先頭ブート破損 (重度障害)"

    var id: String { rawValue }
}

@MainActor
final class DiskManagerViewModel: ObservableObject {
    @Published var disks: [DiskDevice] = []
    @Published var selectedDiskId: String?
    @Published var selectedPartitionId: String?
    @Published var pendingOperations: [PendingDiskOperation] = []
    @Published var isScanningDisks = false
    @Published var isApplying = false
    @Published var executionLogs: [ExecutionLogEntry] = []
    @Published var bannerError: String?
    @Published var bannerInfo: String?

    @Published var showCreateSheet = false
    @Published var showMoveResizeSheet = false
    @Published var showFormatSheet = false
    @Published var showRenameSheet = false
    @Published var showRecoveryWizard = false
    @Published var showFileBrowser = false
    @Published var showApplyConfirm = false
    @Published var showTestLabSheet = false

    private var openedImageUrls: [URL] = []

    var selectedDisk: DiskDevice? {
        disks.first { $0.id == selectedDiskId }
    }

    var selectedProjectedSegments: [PartitionItem] {
        guard let disk = selectedDisk else { return [] }
        return projectedSegments(for: disk)
    }

    var selectedPartition: PartitionItem? {
        guard let id = selectedPartitionId else { return nil }
        return selectedProjectedSegments.first { $0.id == id }
    }

    var hasPendingChanges: Bool {
        !pendingOperations.isEmpty
    }

    func refreshAllDisks() async {
        isScanningDisks = true
        let physical = await MacDiskutilService.enumeratePhysicalDisks()
        var merged = physical

        for url in openedImageUrls where FileManager.default.fileExists(atPath: url.path) {
            if let imgDisk = try? await MacDiskutilService.inspectDiskImage(url: url) {
                merged.append(imgDisk)
            }
        }

        disks = merged
        if selectedDiskId == nil || !merged.contains(where: { $0.id == selectedDiskId }) {
            selectedDiskId = merged.first(where: { $0.isWritable })?.id ?? merged.first?.id
        }

        isScanningDisks = false
    }

    func openImageFile() {
        let panel = NSOpenPanel()
        panel.title = "仮想ディスクイメージ (.img / .raw) を開く"
        panel.canChooseFiles = true
        panel.canChooseDirectories = false
        panel.allowsMultipleSelection = false

        guard panel.runModal() == .OK, let url = panel.url else { return }

        if !openedImageUrls.contains(url) {
            openedImageUrls.append(url)
        }

        Task {
            await refreshAllDisks()
            selectedDiskId = "img:\(url.path)"
            selectedPartitionId = nil
            bannerInfo = "仮想ディスク「\(url.lastPathComponent)」を読み込みました。"
        }
    }

    func createVirtualDisk(sizeMiB: Int, scheme: TableScheme) {
        let panel = NSSavePanel()
        panel.title = "テスト用仮想ディスク (.img) の保存先"
        panel.nameFieldStringValue = "TestDisk_\(sizeMiB)MB.img"

        guard panel.runModal() == .OK, let url = panel.url else { return }

        do {
            let bytes = UInt64(sizeMiB) * 1024 * 1024
            let disk = try MacDiskutilService.createVirtualImage(at: url, sizeBytes: bytes, scheme: scheme)
            if !openedImageUrls.contains(url) {
                openedImageUrls.append(url)
            }

            Task {
                await refreshAllDisks()
                selectedDiskId = disk.id
                selectedPartitionId = nil
                bannerInfo = "仮想ディスク (\(sizeMiB) MiB / \(scheme.rawValue)) を作成しました。"
            }
        } catch {
            bannerError = error.localizedDescription
        }
    }

    func runTestLabCorruption(scenario: CorruptScenario) {
        guard let disk = selectedDisk, disk.canCorruptInTestLab else {
            bannerError = "安全のため、障害シミュレーションは仮想ディスクイメージ (.img) 専用です。"
            return
        }

        do {
            let io = try FileDiskIO(
                path: disk.rawDevicePath,
                mode: .readWrite,
                knownSizeBytes: disk.totalSizeBytes,
                blockSize: disk.logicalBlockSize
            )
            let blk = UInt64(disk.logicalBlockSize)
            let zeroHead = Data(count: Int(34 * blk))
            try io.writeBytes(offset: 0, data: zeroHead)

            if scenario == .wipeBothGptAndNtfsBoot {
                let tailOffset = disk.totalSizeBytes - UInt64(34 * blk)
                try io.writeBytes(offset: tailOffset, data: zeroHead)

                for part in disk.partitions where part.filesystem == .ntfs {
                    try io.writeBytes(offset: part.startOffsetBytes, data: Data(count: Int(blk)))
                }
            }

            try io.flush()
            pendingOperations.removeAll { $0.diskId == disk.id }
            Task {
                await refreshAllDisks()
                bannerInfo = "障害テストを実行しました。「復元ウィザード」で復旧をお試しください。"
            }
        } catch {
            bannerError = error.localizedDescription
        }
    }

    func projectedSegments(for disk: DiskDevice) -> [PartitionItem] {
        var working = disk.partitions
        let diskOps = pendingOperations.filter { $0.diskId == disk.id }

        for op in diskOps {
            working = applyVirtualOp(op, to: working, disk: disk)
        }

        return fillUnallocatedGaps(partitions: working, disk: disk)
    }

    func queueInitTable(scheme: TableScheme) {
        guard let disk = writableSelectedDisk() else { return }

        let op = PendingDiskOperation(
            id: UUID(),
            diskId: disk.id,
            targetKind: disk.targetKind,
            rawDevicePath: disk.rawDevicePath,
            bsdDiskName: disk.id,
            logicalBlockSize: disk.logicalBlockSize,
            totalDiskBytes: disk.totalSizeBytes,
            kind: .initTable,
            summaryText: "\(disk.mediaName) を \(scheme.rawValue) 形式で初期化",
            newTableScheme: scheme
        )
        pendingOperations.append(op)
    }

    func queueCreatePartition(
        in gap: PartitionItem,
        label: String,
        filesystem: FilesystemKind,
        startOffsetBytes: UInt64,
        sizeBytes: UInt64
    ) {
        guard let disk = writableSelectedDisk() else { return }

        let op = PendingDiskOperation(
            id: UUID(),
            diskId: disk.id,
            targetKind: disk.targetKind,
            rawDevicePath: disk.rawDevicePath,
            bsdDiskName: disk.id,
            logicalBlockSize: disk.logicalBlockSize,
            totalDiskBytes: disk.totalSizeBytes,
            kind: .createPartition,
            summaryText: "新規作成: \(label.isEmpty ? filesystem.rawValue : label) (\(filesystem.rawValue) / \(ByteFormatter.format(sizeBytes)))",
            targetPartitionId: gap.id,
            newStartBytes: startOffsetBytes,
            newSizeBytes: sizeBytes,
            newLabel: label,
            newFilesystem: filesystem
        )
        pendingOperations.append(op)
    }

    func queueDeletePartition(_ part: PartitionItem) {
        guard let disk = writableSelectedDisk(), !part.isUnallocated else { return }

        let op = PendingDiskOperation(
            id: UUID(),
            diskId: disk.id,
            targetKind: disk.targetKind,
            rawDevicePath: disk.rawDevicePath,
            bsdDiskName: disk.id,
            logicalBlockSize: disk.logicalBlockSize,
            totalDiskBytes: disk.totalSizeBytes,
            kind: .deletePartition,
            summaryText: "削除: \(part.label) (\(ByteFormatter.format(part.sizeBytes)))",
            targetPartitionId: part.id,
            targetSliceId: part.bsdSliceId,
            targetStartBytes: part.startOffsetBytes,
            targetSizeBytes: part.sizeBytes
        )
        pendingOperations.append(op)
        selectedPartitionId = nil
    }

    func queueFormatPartition(_ part: PartitionItem, fs: FilesystemKind, label: String) {
        guard let disk = writableSelectedDisk(), !part.isUnallocated else { return }

        let op = PendingDiskOperation(
            id: UUID(),
            diskId: disk.id,
            targetKind: disk.targetKind,
            rawDevicePath: disk.rawDevicePath,
            bsdDiskName: disk.id,
            logicalBlockSize: disk.logicalBlockSize,
            totalDiskBytes: disk.totalSizeBytes,
            kind: .formatPartition,
            summaryText: "フォーマット: \(part.label) → \(fs.rawValue) (\(label))",
            targetPartitionId: part.id,
            targetSliceId: part.bsdSliceId,
            targetStartBytes: part.startOffsetBytes,
            targetSizeBytes: part.sizeBytes,
            newLabel: label,
            newFilesystem: fs
        )
        pendingOperations.append(op)
    }

    func queueRenameLabel(_ part: PartitionItem, newLabel: String) {
        guard let disk = writableSelectedDisk(), !part.isUnallocated else { return }

        let op = PendingDiskOperation(
            id: UUID(),
            diskId: disk.id,
            targetKind: disk.targetKind,
            rawDevicePath: disk.rawDevicePath,
            bsdDiskName: disk.id,
            logicalBlockSize: disk.logicalBlockSize,
            totalDiskBytes: disk.totalSizeBytes,
            kind: .renameLabel,
            summaryText: "ラベル変更: \(part.label) → \(newLabel)",
            targetPartitionId: part.id,
            targetSliceId: part.bsdSliceId,
            targetStartBytes: part.startOffsetBytes,
            targetSizeBytes: part.sizeBytes,
            newLabel: newLabel
        )
        pendingOperations.append(op)
    }

    func queueMoveOrResize(
        _ part: PartitionItem,
        newStartBytes: UInt64,
        newSizeBytes: UInt64
    ) {
        guard let disk = writableSelectedDisk(), !part.isUnallocated else { return }

        let isMoveOnly = (newSizeBytes == part.sizeBytes) && (newStartBytes != part.startOffsetBytes)
        let kind: OperationKind = isMoveOnly ? .movePartition : .resizePartition
        let label = isMoveOnly ? "移動" : "サイズ変更/移動"

        let op = PendingDiskOperation(
            id: UUID(),
            diskId: disk.id,
            targetKind: disk.targetKind,
            rawDevicePath: disk.rawDevicePath,
            bsdDiskName: disk.id,
            logicalBlockSize: disk.logicalBlockSize,
            totalDiskBytes: disk.totalSizeBytes,
            kind: kind,
            summaryText: "\(label): \(part.label) (\(ByteFormatter.format(newSizeBytes)))",
            targetPartitionId: part.id,
            targetSliceId: part.bsdSliceId,
            targetStartBytes: part.startOffsetBytes,
            targetSizeBytes: part.sizeBytes,
            newStartBytes: newStartBytes,
            newSizeBytes: newSizeBytes,
            newFilesystem: part.filesystem
        )
        pendingOperations.append(op)
    }

    func queueRecovery(
        disk: DiskDevice,
        candidates: [RecoveredCandidate],
        scheme: TableScheme
    ) {
        guard disk.isWritable else {
            bannerError = ExecutionPrivilegeError.protectedDiskBlocked.localizedDescription
            return
        }

        let specs = candidates.filter(\.isSelected).map { cand in
            RecoveryPartitionSpec(
                label: cand.label,
                filesystem: cand.filesystem,
                startOffsetBytes: cand.startOffsetBytes,
                sizeBytes: cand.sizeBytes,
                typeGuid: cand.typeGuid,
                mbrTypeCode: cand.mbrTypeCode
            )
        }

        let op = PendingDiskOperation(
            id: UUID(),
            diskId: disk.id,
            targetKind: disk.targetKind,
            rawDevicePath: disk.rawDevicePath,
            bsdDiskName: disk.id,
            logicalBlockSize: disk.logicalBlockSize,
            totalDiskBytes: disk.totalSizeBytes,
            kind: .recoverTable,
            summaryText: "パーティション復元 (\(scheme.rawValue) / \(specs.count) 区画)",
            newTableScheme: scheme,
            recoveredSpecs: specs
        )
        pendingOperations.append(op)
    }

    func undoLastOperation() {
        guard !pendingOperations.isEmpty else { return }
        pendingOperations.removeLast()
    }

    func clearPendingOperations() {
        pendingOperations.removeAll()
    }

    func applyAllPending(backupOption: BackupOption, backupUrl: URL?) async {
        guard !pendingOperations.isEmpty else { return }

        isApplying = true
        executionLogs.removeAll()
        bannerError = nil

        let grouped = Dictionary(grouping: pendingOperations, by: \.diskId)
        var succeededDiskIds = Set<String>()

        for (diskId, ops) in grouped {
            guard let first = ops.first else { continue }
            if let disk = disks.first(where: { $0.id == diskId }), !disk.isWritable {
                appendLog(ExecutionPrivilegeError.protectedDiskBlocked.localizedDescription, level: .error)
                continue
            }

            let backupPath = (backupOption == .saveBeforeApply)
                ? (backupUrl?.path ?? defaultBackupUrl(diskName: first.bsdDiskName).path)
                : nil

            let plan = ExecutionBatchPlan(
                schemaVersion: "1.0",
                createdAtIso: ISO8601DateFormatter().string(from: Date()),
                diskId: diskId,
                targetKind: first.targetKind,
                rawDevicePath: first.rawDevicePath,
                bsdDiskName: first.bsdDiskName,
                totalDiskBytes: first.totalDiskBytes,
                logicalBlockSize: first.logicalBlockSize,
                backupFilePath: backupPath,
                operations: ops
            )

            do {
                try await Task.detached(priority: .userInitiated) {
                    try OperationExecutor.executeBatch(plan: plan) { msg in
                        Task { @MainActor [weak self] in
                            self?.appendLog(msg, level: .info)
                        }
                    }
                }.value

                succeededDiskIds.insert(diskId)
            } catch {
                appendLog("適用失敗 (\(first.bsdDiskName)): \(error.localizedDescription)", level: .error)
                bannerError = error.localizedDescription
            }
        }

        pendingOperations.removeAll { succeededDiskIds.contains($0.diskId) }
        await refreshAllDisks()

        if bannerError == nil {
            bannerInfo = "保留していたすべての変更をディスクへ安全に適用しました。"
        }
        isApplying = false
    }

    func appendLog(_ msg: String, level: LogLevel) {
        executionLogs.append(ExecutionLogEntry(timestamp: Date(), message: msg, level: level))
    }

    func backupTableNow() {
        guard let disk = selectedDisk else { return }

        let panel = NSSavePanel()
        panel.title = "パーティションテーブルのバックアップを保存"
        panel.nameFieldStringValue = "\(disk.mediaName).kapm-ptbackup"

        guard panel.runModal() == .OK, let url = panel.url else { return }

        do {
            let io = try FileDiskIO(
                path: disk.rawDevicePath,
                mode: .readOnly,
                knownSizeBytes: disk.totalSizeBytes,
                blockSize: disk.logicalBlockSize
            )
            let archive = try PartitionTableEngine.exportBackup(io: io, sourceId: disk.id)
            let encoder = JSONEncoder()
            encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
            let data = try encoder.encode(archive)
            try data.write(to: url, options: .atomic)
            bannerInfo = "パーティションテーブルをバックアップしました: \(url.lastPathComponent)"
        } catch {
            bannerError = error.localizedDescription
        }
    }

    private func writableSelectedDisk() -> DiskDevice? {
        guard let disk = selectedDisk else {
            bannerError = "左側のリストから操作対象のディスクを選択してください。"
            return nil
        }

        guard disk.isWritable else {
            bannerError = ExecutionPrivilegeError.protectedDiskBlocked.localizedDescription
            return nil
        }

        return disk
    }

    private func defaultBackupUrl(diskName: String) -> URL {
        let safeName = diskName.replacingOccurrences(of: "/", with: "_")
        let docs = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask).first
            ?? FileManager.default.temporaryDirectory
        let dir = docs.appendingPathComponent("KanoAyuPartitionMagic_Backups", isDirectory: true)
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir.appendingPathComponent("\(safeName)_\(Int(Date().timeIntervalSince1970)).kapm-ptbackup")
    }

    private func applyVirtualOp(
        _ op: PendingDiskOperation,
        to current: [PartitionItem],
        disk: DiskDevice
    ) -> [PartitionItem] {
        var list = current

        switch op.kind {
        case .initTable:
            return []

        case .createPartition:
            guard let start = op.newStartBytes, let size = op.newSizeBytes else { return list }
            let fs = op.newFilesystem ?? .ntfs
            let item = PartitionItem(
                id: "pending-\(op.id.uuidString)",
                bsdSliceId: nil,
                label: (op.newLabel?.isEmpty == false ? op.newLabel : nil) ?? fs.rawValue,
                filesystem: fs,
                startOffsetBytes: start,
                sizeBytes: size,
                usedBytes: 0,
                mountPoint: nil,
                typeGuid: GptGuid.typeGuid(for: fs),
                partGuid: UUID().uuidString.uppercased(),
                mbrTypeCode: GptGuid.mbrCode(for: fs),
                isBootableFlag: false,
                slotStatus: .pendingCreate,
                healthNote: "適用待ち (新規作成)"
            )
            list.append(item)

        case .deletePartition:
            list.removeAll { $0.id == op.targetPartitionId || $0.startOffsetBytes == op.targetStartBytes }

        case .formatPartition:
            for idx in list.indices where list[idx].id == op.targetPartitionId || list[idx].startOffsetBytes == op.targetStartBytes {
                list[idx].filesystem = op.newFilesystem ?? list[idx].filesystem
                list[idx].label = op.newLabel ?? list[idx].label
                list[idx].usedBytes = 0
                list[idx].slotStatus = .pendingFormat
                list[idx].healthNote = "適用待ち (フォーマット)"
            }

        case .renameLabel:
            for idx in list.indices where list[idx].id == op.targetPartitionId || list[idx].startOffsetBytes == op.targetStartBytes {
                list[idx].label = op.newLabel ?? list[idx].label
            }

        case .movePartition, .resizePartition:
            for idx in list.indices where list[idx].id == op.targetPartitionId || list[idx].startOffsetBytes == op.targetStartBytes {
                if let s = op.newStartBytes { list[idx].startOffsetBytes = s }
                if let sz = op.newSizeBytes { list[idx].sizeBytes = sz }
                list[idx].slotStatus = op.kind == .movePartition ? .pendingMove : .pendingResize
                list[idx].healthNote = "適用待ち (\(op.kind.rawValue))"
            }

        case .recoverTable:
            guard let specs = op.recoveredSpecs else { return list }
            list = specs.enumerated().map { idx, spec in
                PartitionItem(
                    id: "rec-\(idx)-\(spec.startOffsetBytes)",
                    bsdSliceId: nil,
                    label: spec.label,
                    filesystem: spec.filesystem,
                    startOffsetBytes: spec.startOffsetBytes,
                    sizeBytes: spec.sizeBytes,
                    usedBytes: nil,
                    mountPoint: nil,
                    typeGuid: spec.typeGuid,
                    partGuid: UUID().uuidString.uppercased(),
                    mbrTypeCode: spec.mbrTypeCode,
                    isBootableFlag: false,
                    slotStatus: .pendingRecover,
                    healthNote: "適用待ち (復元候補)"
                )
            }
        }

        return list.sorted { $0.startOffsetBytes < $1.startOffsetBytes }
    }

    private func fillUnallocatedGaps(partitions: [PartitionItem], disk: DiskDevice) -> [PartitionItem] {
        let minGap: UInt64 = 1024 * 1024
        let usableStart = UInt64(disk.logicalBlockSize) * 34
        let usableEnd = disk.totalSizeBytes > usableStart ? disk.totalSizeBytes - usableStart : disk.totalSizeBytes

        let sorted = partitions.sorted { $0.startOffsetBytes < $1.startOffsetBytes }
        var segments: [PartitionItem] = []
        var cursor = ByteFormatter.alignUp(usableStart, to: 1024 * 1024)
        if cursor >= usableEnd { cursor = usableStart }

        for part in sorted {
            if part.startOffsetBytes > cursor && (part.startOffsetBytes - cursor) >= minGap {
                segments.append(makeUnallocatedSegment(start: cursor, size: part.startOffsetBytes - cursor))
            }
            segments.append(part)
            cursor = max(cursor, part.endOffsetBytes)
        }

        if usableEnd > cursor && (usableEnd - cursor) >= minGap {
            segments.append(makeUnallocatedSegment(start: cursor, size: usableEnd - cursor))
        }

        return segments
    }

    private func makeUnallocatedSegment(start: UInt64, size: UInt64) -> PartitionItem {
        PartitionItem(
            id: "free-\(start)",
            bsdSliceId: nil,
            label: "未割り当て領域",
            filesystem: .freeSpace,
            startOffsetBytes: start,
            sizeBytes: size,
            usedBytes: nil,
            mountPoint: nil,
            typeGuid: GptGuid.zeroGuid,
            partGuid: GptGuid.zeroGuid,
            mbrTypeCode: 0,
            isBootableFlag: false,
            slotStatus: .unallocated,
            healthNote: "空き領域"
        )
    }
}
