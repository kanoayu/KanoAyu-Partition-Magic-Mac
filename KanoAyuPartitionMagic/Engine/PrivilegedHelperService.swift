import Darwin
import Foundation

enum RpcCommand: String, Codable, Sendable {
    case scanRecovery
    case listDir
    case extractFile
    case exportBackup
    case executeBatch
}

enum RpcStatus: String, Codable, Sendable {
    case ok
    case failed
}

struct WorkerRpcRequest: Codable, Sendable {
    let command: RpcCommand
    let rawDevicePath: String
    let bsdDiskName: String
    let totalSizeBytes: UInt64
    let logicalBlockSize: UInt32
    var scanDepth: ScanDepth?
    var sliceOffsetBytes: UInt64?
    var sliceSizeBytes: UInt64?
    var filesystem: FilesystemKind?
    var recordOrInode: UInt64?
    var fileSizeHint: UInt64?
    var outputPath: String?
    var batchPlan: ExecutionBatchPlan?
}

struct WorkerRpcProgress: Codable, Sendable {
    let fractionCompleted: Double
    let scannedBytes: UInt64
    let totalBytes: UInt64
    let foundCount: Int
    let statusText: String
}

struct WorkerRpcResponse: Codable, Sendable {
    let status: RpcStatus
    var errorMessage: String?
    var candidates: [RecoveredCandidate]?
    var entries: [PreviewFileEntry]?
    var logs: [String]?
}

enum PrivilegedHelperService {
    static func scanDisk(
        disk: DiskDevice,
        depth: ScanDepth,
        onProgress: @escaping @Sendable (ScanProgressInfo) -> Void
    ) async throws -> [RecoveredCandidate] {
        if disk.targetKind == .diskImage {
            return try await runLocalScan(disk: disk, depth: depth, onProgress: onProgress)
        }

        if let local = try? await runLocalScan(disk: disk, depth: depth, onProgress: onProgress) {
            return local
        }

        let req = WorkerRpcRequest(
            command: .scanRecovery,
            rawDevicePath: disk.rawDevicePath,
            bsdDiskName: disk.id,
            totalSizeBytes: disk.totalSizeBytes,
            logicalBlockSize: disk.logicalBlockSize,
            scanDepth: depth
        )

        let resp = try await runPrivilegedRpc(request: req, onProgress: onProgress)
        return resp.candidates ?? []
    }

    static func listDir(
        disk: DiskDevice,
        partition: PartitionItem,
        recordOrInode: UInt64?
    ) async throws -> [PreviewFileEntry] {
        if disk.targetKind == .diskImage {
            return try await runLocalListDir(disk: disk, partition: partition, recordOrInode: recordOrInode)
        }

        if let entries = try? await runLocalListDir(disk: disk, partition: partition, recordOrInode: recordOrInode) {
            return entries
        }

        let req = WorkerRpcRequest(
            command: .listDir,
            rawDevicePath: disk.rawDevicePath,
            bsdDiskName: disk.id,
            totalSizeBytes: disk.totalSizeBytes,
            logicalBlockSize: disk.logicalBlockSize,
            sliceOffsetBytes: partition.startOffsetBytes,
            sliceSizeBytes: partition.sizeBytes,
            filesystem: partition.filesystem,
            recordOrInode: recordOrInode
        )

        let resp = try await runPrivilegedRpc(request: req, onProgress: nil)
        return resp.entries ?? []
    }

    static func rescueFile(
        disk: DiskDevice,
        partition: PartitionItem,
        entry: PreviewFileEntry,
        destUrl: URL
    ) async throws {
        if disk.targetKind == .diskImage {
            try await runLocalExtract(disk: disk, partition: partition, entry: entry, destUrl: destUrl)
            return
        }

        do {
            try await runLocalExtract(disk: disk, partition: partition, entry: entry, destUrl: destUrl)
            return
        } catch DiskIOError.permissionDenied {
            // Fall through to elevated worker.
        }

        try precreateOutputFile(at: destUrl)

        let req = WorkerRpcRequest(
            command: .extractFile,
            rawDevicePath: disk.rawDevicePath,
            bsdDiskName: disk.id,
            totalSizeBytes: disk.totalSizeBytes,
            logicalBlockSize: disk.logicalBlockSize,
            sliceOffsetBytes: partition.startOffsetBytes,
            sliceSizeBytes: partition.sizeBytes,
            filesystem: partition.filesystem,
            recordOrInode: entry.inodeOrRecord,
            fileSizeHint: entry.sizeBytes,
            outputPath: destUrl.path
        )

        _ = try await runPrivilegedRpc(request: req, onProgress: nil)
    }

    static func exportBackup(disk: DiskDevice, destUrl: URL) async throws {
        if disk.targetKind == .diskImage {
            try await runLocalBackup(disk: disk, destUrl: destUrl)
            return
        }

        do {
            try await runLocalBackup(disk: disk, destUrl: destUrl)
            return
        } catch DiskIOError.permissionDenied {
            // Fall through to elevated worker.
        }

        try precreateOutputFile(at: destUrl)

        let req = WorkerRpcRequest(
            command: .exportBackup,
            rawDevicePath: disk.rawDevicePath,
            bsdDiskName: disk.id,
            totalSizeBytes: disk.totalSizeBytes,
            logicalBlockSize: disk.logicalBlockSize,
            outputPath: destUrl.path
        )

        _ = try await runPrivilegedRpc(request: req, onProgress: nil)
    }

    static func runOsascriptPrivileged(commandLine: String) throws {
        let escaped = escapeForAppleScript(commandLine)
        let script = "do shell script \"\(escaped)\" with administrator privileges"

        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/usr/bin/osascript")
        process.arguments = ["-e", script]

        let errPipe = Pipe()
        process.standardOutput = Pipe()
        process.standardError = errPipe

        try process.run()
        process.waitUntilExit()

        let errData = errPipe.fileHandleForReading.readDataToEndOfFile()
        let errText = String(data: errData, encoding: .utf8) ?? ""

        if process.terminationStatus != 0 {
            if errText.contains("-128") || errText.localizedCaseInsensitiveContains("cancel") {
                throw ExecutionPrivilegeError.authorizationCancelled
            }
            let cleaned = errText.trimmingCharacters(in: .whitespacesAndNewlines)
            throw ExecutionPrivilegeError.workerFailed(cleaned.isEmpty ? "終了コード \(process.terminationStatus)" : cleaned)
        }
    }

    static func runPrivilegedRpc(
        request: WorkerRpcRequest,
        onProgress: (@Sendable (ScanProgressInfo) -> Void)?
    ) async throws -> WorkerRpcResponse {
        guard let execPath = Bundle.main.executablePath else {
            throw ExecutionPrivilegeError.workerFailed("実行バイナリパスが取得できません。")
        }

        let rpcDir = URL(fileURLWithPath: "/tmp")
            .appendingPathComponent("kapm-rpc-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: rpcDir, withIntermediateDirectories: true)
        chmod(rpcDir.path, 0o700)

        let reqUrl = rpcDir.appendingPathComponent("request.json")
        let progUrl = rpcDir.appendingPathComponent("progress.json")
        let respUrl = rpcDir.appendingPathComponent("response.json")
        let cancelUrl = rpcDir.appendingPathComponent("cancel.flag")

        defer {
            try? FileManager.default.removeItem(at: rpcDir)
        }

        let reqData = try JSONEncoder().encode(request)
        try reqData.write(to: reqUrl, options: .atomic)
        chmod(reqUrl.path, 0o600)

        FileManager.default.createFile(atPath: progUrl.path, contents: Data())
        chmod(progUrl.path, 0o644)

        FileManager.default.createFile(atPath: respUrl.path, contents: Data())
        chmod(respUrl.path, 0o600)

        let useTouchId = await TouchIdHelperManager.shared.refreshHelperState() == .installed
        let process = Process()
        let errPipe = Pipe()
        process.standardOutput = Pipe()
        process.standardError = errPipe

        if useTouchId {
            let policy: AuthReusePolicy = (request.command == .executeBatch) ? .requireFresh : .reuseRecent
            let reason = rpcAuthReason(for: request.command)
            try await TouchIdHelperManager.shared.verifyTouchId(reason: reason, policy: policy)

            process.executableURL = URL(fileURLWithPath: "/usr/bin/sudo")
            process.arguments = [
                "-n",
                TouchIdHelperManager.helperPath,
                "rpc",
                reqUrl.path,
                progUrl.path,
                respUrl.path,
                cancelUrl.path
            ]
        } else {
            let cmd = "\"\(escapeShellArg(execPath))\" --cli-rpc \"\(escapeShellArg(reqUrl.path))\" \"\(escapeShellArg(progUrl.path))\" \"\(escapeShellArg(respUrl.path))\" \"\(escapeShellArg(cancelUrl.path))\""
            let script = "do shell script \"\(escapeForAppleScript(cmd))\" with administrator privileges"

            process.executableURL = URL(fileURLWithPath: "/usr/bin/osascript")
            process.arguments = ["-e", script]
        }

        try process.run()

        while process.isRunning {
            if Task.isCancelled {
                try? Data("1".utf8).write(to: cancelUrl, options: .atomic)
            }

            if let onProgress,
               let progData = try? Data(contentsOf: progUrl),
               !progData.isEmpty,
               let decoded = try? JSONDecoder().decode(WorkerRpcProgress.self, from: progData) {
                onProgress(ScanProgressInfo(
                    fractionCompleted: decoded.fractionCompleted,
                    scannedBytes: decoded.scannedBytes,
                    totalBytes: decoded.totalBytes,
                    foundCount: decoded.foundCount,
                    statusText: decoded.statusText
                ))
            }

            try? await Task.sleep(nanoseconds: 150_000_000)
        }

        let errData = errPipe.fileHandleForReading.readDataToEndOfFile()
        let errText = String(data: errData, encoding: .utf8) ?? ""

        if process.terminationStatus != 0 {
            if errText.contains("-128") || errText.localizedCaseInsensitiveContains("cancel") {
                throw ExecutionPrivilegeError.authorizationCancelled
            }
            if let respData = try? Data(contentsOf: respUrl),
               !respData.isEmpty,
               let decoded = try? JSONDecoder().decode(WorkerRpcResponse.self, from: respData),
               let msg = decoded.errorMessage,
               !msg.isEmpty {
                throw ExecutionPrivilegeError.workerFailed(msg)
            }
            let cleaned = errText.trimmingCharacters(in: .whitespacesAndNewlines)
            throw ExecutionPrivilegeError.workerFailed(cleaned.isEmpty ? "終了コード \(process.terminationStatus)" : cleaned)
        }

        let respData = try Data(contentsOf: respUrl)
        let response = try JSONDecoder().decode(WorkerRpcResponse.self, from: respData)
        if response.status == .failed {
            throw ExecutionPrivilegeError.workerFailed(response.errorMessage ?? "処理に失敗しました。")
        }

        return response
    }

    private static func runLocalScan(
        disk: DiskDevice,
        depth: ScanDepth,
        onProgress: @escaping @Sendable (ScanProgressInfo) -> Void
    ) async throws -> [RecoveredCandidate] {
        try await Task.detached(priority: .userInitiated) {
            let io = try FileDiskIO(
                path: disk.rawDevicePath,
                mode: .readOnly,
                knownSizeBytes: disk.totalSizeBytes,
                blockSize: disk.logicalBlockSize
            )
            return try PartitionRecoveryEngine.scan(
                io: io,
                depth: depth,
                shouldStop: { Task.isCancelled },
                onProgress: onProgress
            )
        }.value
    }

    private static func runLocalListDir(
        disk: DiskDevice,
        partition: PartitionItem,
        recordOrInode: UInt64?
    ) async throws -> [PreviewFileEntry] {
        try await Task.detached(priority: .userInitiated) {
            let io = try FileDiskIO(
                path: disk.rawDevicePath,
                mode: .readOnly,
                knownSizeBytes: disk.totalSizeBytes,
                blockSize: disk.logicalBlockSize
            )
            let slice = try SliceDiskIO(
                parent: io,
                baseOffset: partition.startOffsetBytes,
                sizeBytes: partition.sizeBytes
            )
            return try listEntriesInSlice(slice: slice, fs: partition.filesystem, recordOrInode: recordOrInode)
        }.value
    }

    private static func runLocalExtract(
        disk: DiskDevice,
        partition: PartitionItem,
        entry: PreviewFileEntry,
        destUrl: URL
    ) async throws {
        try await Task.detached(priority: .userInitiated) {
            let io = try FileDiskIO(
                path: disk.rawDevicePath,
                mode: .readOnly,
                knownSizeBytes: disk.totalSizeBytes,
                blockSize: disk.logicalBlockSize
            )
            let slice = try SliceDiskIO(
                parent: io,
                baseOffset: partition.startOffsetBytes,
                sizeBytes: partition.sizeBytes
            )
            try exportFileInSlice(
                slice: slice,
                fs: partition.filesystem,
                recordOrInode: entry.inodeOrRecord,
                fileSizeHint: entry.sizeBytes,
                destPath: destUrl.path
            )
        }.value
    }

    private static func runLocalBackup(disk: DiskDevice, destUrl: URL) async throws {
        try await Task.detached(priority: .userInitiated) {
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
            try writeFileInPlace(path: destUrl.path, data: data)
        }.value
    }

    static func listEntriesInSlice(
        slice: SliceDiskIO,
        fs: FilesystemKind,
        recordOrInode: UInt64?
    ) throws -> [PreviewFileEntry] {
        switch fs {
        case .ntfs:
            return try NtfsFilesystemEngine.listDirectory(io: slice, mftRecord: recordOrInode ?? 5)
        case .ext2, .ext3, .ext4:
            let targetInode = UInt32(recordOrInode ?? 2)
            return try ExtFilesystemEngine.listDirectory(io: slice, inodeNum: targetInode)
        case .fat32, .exfat, .efiSystem:
            return try FatExfatPreviewer.listRoot(io: slice)
        default:
            return []
        }
    }

    static func exportFileInSlice(
        slice: SliceDiskIO,
        fs: FilesystemKind,
        recordOrInode: UInt64,
        fileSizeHint: UInt64,
        destPath: String
    ) throws {
        switch fs {
        case .ntfs:
            try NtfsFilesystemEngine.exportFile(io: slice, mftRecord: recordOrInode, toFilePath: destPath)
        case .ext2, .ext3, .ext4:
            try ExtFilesystemEngine.exportFile(io: slice, inodeNum: UInt32(recordOrInode), toFilePath: destPath)
        case .fat32, .efiSystem:
            let data = try FatExfatPreviewer.readFat32File(
                io: slice,
                startCluster: UInt32(recordOrInode),
                fileSize: UInt32(min(fileSizeHint, UInt64(UInt32.max))),
                maxBytes: 64 * 1024 * 1024
            )
            try writeFileInPlace(path: destPath, data: data)
        default:
            try writeFileInPlace(path: destPath, data: Data())
        }
    }

    static func writeFileInPlace(path: String, data: Data) throws {
        let fd = Darwin.open(path, O_WRONLY | O_CREAT | O_TRUNC, 0o644)
        guard fd >= 0 else {
            throw DiskIOError.openFailed(path: path, code: errno)
        }
        defer { Darwin.close(fd) }

        var written = 0
        while written < data.count {
            let chunk = data.withUnsafeBytes { rawPtr -> Int in
                guard let base = rawPtr.baseAddress else { return -1 }
                return Darwin.write(fd, base.advanced(by: written), data.count - written)
            }
            if chunk < 0 {
                let err = errno
                if err == EINTR { continue }
                throw DiskIOError.writeFailed(offset: UInt64(written), code: err)
            }
            written += chunk
        }
    }

    private static func precreateOutputFile(at url: URL) throws {
        if !FileManager.default.fileExists(atPath: url.path) {
            FileManager.default.createFile(atPath: url.path, contents: Data())
        }
        chmod(url.path, 0o644)
    }

    private static func rpcAuthReason(for command: RpcCommand) -> String {
        switch command {
        case .scanRecovery: return "外付けドライブのパーティション復元スキャンを実行します"
        case .listDir: return "ドライブ内のファイル一覧を読み取ります"
        case .extractFile: return "ドライブからファイルを救出します"
        case .exportBackup: return "パーティションテーブルのバックアップを作成します"
        case .executeBatch: return "ディスクへのパーティション変更を適用します"
        }
    }

    private static func escapeShellArg(_ value: String) -> String {
        value.replacingOccurrences(of: "\\", with: "\\\\")
            .replacingOccurrences(of: "\"", with: "\\\"")
    }

    private static func escapeForAppleScript(_ value: String) -> String {
        value.replacingOccurrences(of: "\\", with: "\\\\")
            .replacingOccurrences(of: "\"", with: "\\\"")
    }
}

enum CliRpcRunner {
    static func run(
        reqPath: String,
        progPath: String,
        respPath: String,
        cancelPath: String
    ) -> Int32 {
        do {
            let reqData = try Data(contentsOf: URL(fileURLWithPath: reqPath))
            let req = try JSONDecoder().decode(WorkerRpcRequest.self, from: reqData)
            let response = try handleRequest(req: req, progPath: progPath, cancelPath: cancelPath)
            let respData = try JSONEncoder().encode(response)
            try PrivilegedHelperService.writeFileInPlace(path: respPath, data: respData)
            return 0
        } catch {
            let fail = WorkerRpcResponse(status: .failed, errorMessage: error.localizedDescription)
            if let data = try? JSONEncoder().encode(fail) {
                try? PrivilegedHelperService.writeFileInPlace(path: respPath, data: data)
            }
            fputs("[KanoAyuPartitionMagic RPC ERROR] \(error.localizedDescription)\n", stderr)
            return 1
        }
    }

    private static func handleRequest(
        req: WorkerRpcRequest,
        progPath: String,
        cancelPath: String
    ) throws -> WorkerRpcResponse {
        switch req.command {
        case .scanRecovery:
            let io = try FileDiskIO(
                path: req.rawDevicePath,
                mode: .readOnly,
                knownSizeBytes: req.totalSizeBytes,
                blockSize: req.logicalBlockSize
            )
            let depth = req.scanDepth ?? .quick
            let candidates = try PartitionRecoveryEngine.scan(
                io: io,
                depth: depth,
                shouldStop: { FileManager.default.fileExists(atPath: cancelPath) },
                onProgress: { info in
                    let p = WorkerRpcProgress(
                        fractionCompleted: info.fractionCompleted,
                        scannedBytes: info.scannedBytes,
                        totalBytes: info.totalBytes,
                        foundCount: info.foundCount,
                        statusText: info.statusText
                    )
                    if let data = try? JSONEncoder().encode(p) {
                        try? PrivilegedHelperService.writeFileInPlace(path: progPath, data: data)
                    }
                }
            )
            return WorkerRpcResponse(status: .ok, candidates: candidates)

        case .listDir:
            guard let offset = req.sliceOffsetBytes,
                  let size = req.sliceSizeBytes,
                  let fs = req.filesystem else {
                throw ExecutionPrivilegeError.workerFailed("ディレクトリ一覧要求のパラメータが不足しています。")
            }
            let io = try FileDiskIO(
                path: req.rawDevicePath,
                mode: .readOnly,
                knownSizeBytes: req.totalSizeBytes,
                blockSize: req.logicalBlockSize
            )
            let slice = try SliceDiskIO(parent: io, baseOffset: offset, sizeBytes: size)
            let entries = try PrivilegedHelperService.listEntriesInSlice(
                slice: slice,
                fs: fs,
                recordOrInode: req.recordOrInode
            )
            return WorkerRpcResponse(status: .ok, entries: entries)

        case .extractFile:
            guard let offset = req.sliceOffsetBytes,
                  let size = req.sliceSizeBytes,
                  let fs = req.filesystem,
                  let record = req.recordOrInode,
                  let outPath = req.outputPath else {
                throw ExecutionPrivilegeError.workerFailed("ファイル救出要求のパラメータが不足しています。")
            }
            let io = try FileDiskIO(
                path: req.rawDevicePath,
                mode: .readOnly,
                knownSizeBytes: req.totalSizeBytes,
                blockSize: req.logicalBlockSize
            )
            let slice = try SliceDiskIO(parent: io, baseOffset: offset, sizeBytes: size)
            try PrivilegedHelperService.exportFileInSlice(
                slice: slice,
                fs: fs,
                recordOrInode: record,
                fileSizeHint: req.fileSizeHint ?? 0,
                destPath: outPath
            )
            return WorkerRpcResponse(status: .ok)

        case .exportBackup:
            guard let outPath = req.outputPath else {
                throw ExecutionPrivilegeError.workerFailed("バックアップ出力先が指定されていません。")
            }
            let io = try FileDiskIO(
                path: req.rawDevicePath,
                mode: .readOnly,
                knownSizeBytes: req.totalSizeBytes,
                blockSize: req.logicalBlockSize
            )
            let archive = try PartitionTableEngine.exportBackup(io: io, sourceId: req.bsdDiskName)
            let encoder = JSONEncoder()
            encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
            let data = try encoder.encode(archive)
            try PrivilegedHelperService.writeFileInPlace(path: outPath, data: data)
            return WorkerRpcResponse(status: .ok)

        case .executeBatch:
            guard let plan = req.batchPlan else {
                throw ExecutionPrivilegeError.workerFailed("実行プランが指定されていません。")
            }
            var logs: [String] = []
            try OperationExecutor.executeInProcess(plan: plan) { line in
                logs.append(line)
            }
            return WorkerRpcResponse(status: .ok, logs: logs)
        }
    }
}
