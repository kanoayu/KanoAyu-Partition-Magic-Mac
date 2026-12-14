import Foundation
import XCTest
@testable import KanoAyu_Partition_Magic

final class PartitionEngineTests: XCTestCase {
    private var tempUrls: [URL] = []

    override func tearDown() {
        for url in tempUrls {
            try? FileManager.default.removeItem(at: url)
        }
        tempUrls.removeAll()
        super.tearDown()
    }

    private func makeTempImage(sizeMiB: Int) throws -> (URL, FileDiskIO) {
        let url = FileManager.default.temporaryDirectory
            .appendingPathComponent("kapm-test-\(UUID().uuidString).img")
        tempUrls.append(url)

        let bytes = UInt64(sizeMiB) * 1024 * 1024
        let fd = Darwin.open(url.path, O_CREAT | O_RDWR | O_TRUNC, 0o644)
        XCTAssertGreaterThanOrEqual(fd, 0)
        XCTAssertEqual(ftruncate(fd, off_t(bytes)), 0)
        Darwin.close(fd)

        let io = try FileDiskIO(path: url.path, mode: .readWrite, knownSizeBytes: bytes, blockSize: 512)
        return (url, io)
    }

    func testGptGuidMixedEndianAndCrc32() {
        let crc = CRC32.compute(Data("123456789".utf8))
        XCTAssertEqual(crc, 0xCBF4_3926)

        let encoded = GptGuid.encode(GptGuid.efiSystem)
        XCTAssertEqual(encoded.count, 16)
        XCTAssertEqual(
            Array(encoded.prefix(8)),
            [0x28, 0x73, 0x2A, 0xC1, 0x1F, 0xF8, 0xD2, 0x11]
        )
        XCTAssertEqual(GptGuid.decode(encoded), GptGuid.efiSystem)
    }

    func testGptMbrRoundTripAndPtBackupRestore() throws {
        let (_, io) = try makeTempImage(sizeMiB: 64)
        let rec1 = RawPartitionRecord(
            typeGuid: GptGuid.msBasicData,
            partGuid: UUID().uuidString.uppercased(),
            startLBA: 2048,
            endLBA: 67583,
            attributes: 0,
            name: "WinData",
            mbrTypeCode: 0x07,
            isBootable: false
        )

        try PartitionTableEngine.writeGptTable(
            io: io,
            diskGuid: UUID().uuidString.uppercased(),
            records: [rec1]
        )

        let parsed = try PartitionTableEngine.readTable(io: io)
        guard case let .gpt(_, records) = parsed else {
            return XCTFail("Expected valid GPT table")
        }

        XCTAssertEqual(records.count, 1)
        XCTAssertEqual(records[0].name, "WinData")
        XCTAssertEqual(records[0].startLBA, 2048)

        let backup = try PartitionTableEngine.exportBackup(io: io, sourceId: "test-disk")
        try io.writeBytes(offset: 0, data: Data(count: 34 * 512))

        if case .gpt = try PartitionTableEngine.readTable(io: io) {
            XCTFail("Expected wiped GPT to fail primary read")
        }

        try PartitionTableEngine.restoreBackup(io: io, archive: backup)
        guard case let .gpt(_, restored) = try PartitionTableEngine.readTable(io: io) else {
            return XCTFail("Expected GPT table after backup restore")
        }

        XCTAssertEqual(restored.count, 1)
        XCTAssertEqual(restored[0].name, "WinData")

        try PartitionTableEngine.writeMbrTable(io: io, signature: 0x1234_5678, records: [rec1])
        guard case let .mbr(sig, mbrRecs) = try PartitionTableEngine.readTable(io: io) else {
            return XCTFail("Expected valid MBR table")
        }

        XCTAssertEqual(sig, 0x1234_5678)
        XCTAssertEqual(mbrRecs.count, 1)
        XCTAssertEqual(mbrRecs[0].mbrTypeCode, 0x07)
    }

    func testExt3FormatInspectRelabelAndBrowse() throws {
        let (_, io) = try makeTempImage(sizeMiB: 48)
        let partStart: UInt64 = 1024 * 1024
        let partSize: UInt64 = 32 * 1024 * 1024
        let slice = try SliceDiskIO(parent: io, baseOffset: partStart, sizeBytes: partSize)

        try ExtFilesystemEngine.formatExt3(io: slice, label: "LinuxData")

        let info = try ExtFilesystemEngine.inspect(io: slice)
        XCTAssertNotNil(info)
        XCTAssertEqual(info?.kind, .ext3)
        XCTAssertEqual(info?.hasJournal, true)
        XCTAssertEqual(info?.label, "LinuxData")
        XCTAssertGreaterThan(info?.freeBytes ?? 0, 16 * 1024 * 1024)

        try ExtFilesystemEngine.updateLabel(io: slice, label: "RenamedExt3")
        let updated = try ExtFilesystemEngine.inspect(io: slice)
        XCTAssertEqual(updated?.label, "RenamedExt3")

        let rootFiles = try ExtFilesystemEngine.listDirectory(io: slice, inodeNum: 2)
        XCTAssertTrue(rootFiles.contains { $0.name == "lost+found" && $0.isDirectory })
    }

    func testNtfsFormatInspectRelabelAndBrowse() throws {
        let (_, io) = try makeTempImage(sizeMiB: 48)
        let partStart: UInt64 = 1024 * 1024
        let partSize: UInt64 = 32 * 1024 * 1024
        let slice = try SliceDiskIO(parent: io, baseOffset: partStart, sizeBytes: partSize)

        try NtfsFilesystemEngine.formatNtfs(io: slice, label: "WinDrive")

        let info = try NtfsFilesystemEngine.inspect(io: slice)
        XCTAssertNotNil(info)
        XCTAssertEqual(info?.label, "WinDrive")
        XCTAssertEqual(info?.versionText, "3.1")
        XCTAssertEqual(info?.isDirty, false)
        XCTAssertGreaterThan(info?.freeBytes ?? 0, 16 * 1024 * 1024)

        try NtfsFilesystemEngine.updateLabel(io: slice, label: "WinBackup")
        let relabeled = try NtfsFilesystemEngine.inspect(io: slice)
        XCTAssertEqual(relabeled?.label, "WinBackup")

        let rootFiles = try NtfsFilesystemEngine.listDirectory(io: slice, mftRecord: 5)
        XCTAssertEqual(rootFiles.count, 0)
    }

    func testRecoveryFromBackupGptAfterPrimaryWipe() throws {
        let (_, io) = try makeTempImage(sizeMiB: 96)
        let blk: UInt64 = 512
        let p1Start: UInt64 = 1024 * 1024
        let p1Size: UInt64 = 32 * 1024 * 1024
        let p2Start: UInt64 = 33 * 1024 * 1024
        let p2Size: UInt64 = 32 * 1024 * 1024

        let rec1 = RawPartitionRecord(
            typeGuid: GptGuid.msBasicData,
            partGuid: UUID().uuidString.uppercased(),
            startLBA: p1Start / blk,
            endLBA: (p1Start + p1Size) / blk - 1,
            attributes: 0,
            name: "WinNTFS",
            mbrTypeCode: 0x07,
            isBootable: false
        )
        let rec2 = RawPartitionRecord(
            typeGuid: GptGuid.linuxFilesystem,
            partGuid: UUID().uuidString.uppercased(),
            startLBA: p2Start / blk,
            endLBA: (p2Start + p2Size) / blk - 1,
            attributes: 0,
            name: "LinuxExt3",
            mbrTypeCode: 0x83,
            isBootable: false
        )

        try PartitionTableEngine.writeGptTable(io: io, diskGuid: UUID().uuidString.uppercased(), records: [rec1, rec2])
        try NtfsFilesystemEngine.formatNtfs(io: try SliceDiskIO(parent: io, baseOffset: p1Start, sizeBytes: p1Size), label: "WinNTFS")
        try ExtFilesystemEngine.formatExt3(io: try SliceDiskIO(parent: io, baseOffset: p2Start, sizeBytes: p2Size), label: "LinuxExt3")

        // Wipe Protective MBR + Primary GPT (first 34 sectors).
        try io.writeBytes(offset: 0, data: Data(count: 34 * 512))

        let candidates = try PartitionRecoveryEngine.scan(io: io, depth: .quick)
        XCTAssertGreaterThanOrEqual(candidates.count, 2)
        XCTAssertTrue(candidates.contains { $0.filesystem == .ntfs && $0.startOffsetBytes == p1Start && $0.sizeBytes == p1Size && $0.confidence == .exactBackupGpt })
        XCTAssertTrue(candidates.contains { $0.filesystem == .ext3 && $0.startOffsetBytes == p2Start && $0.sizeBytes == p2Size && $0.confidence == .exactBackupGpt })
    }

    func testRecoveryWithWipedGptAndDamagedNtfsPrimaryBoot() throws {
        let (_, io) = try makeTempImage(sizeMiB: 96)
        let p1Start: UInt64 = 1024 * 1024
        let p1Size: UInt64 = 32 * 1024 * 1024
        let p2Start: UInt64 = 33 * 1024 * 1024
        let p2Size: UInt64 = 32 * 1024 * 1024

        try NtfsFilesystemEngine.formatNtfs(io: try SliceDiskIO(parent: io, baseOffset: p1Start, sizeBytes: p1Size), label: "DamagedBootWin")
        try ExtFilesystemEngine.formatExt3(io: try SliceDiskIO(parent: io, baseOffset: p2Start, sizeBytes: p2Size), label: "SurvivingExt3")

        // Destroy primary NTFS boot sector, leaving backup boot sector at partition end + $MFT intact.
        try io.writeBytes(offset: p1Start, data: Data(count: 512))

        let candidates = try PartitionRecoveryEngine.scan(io: io, depth: .deep)
        let ntfsFound = candidates.first { $0.filesystem == .ntfs }
        let extFound = candidates.first { $0.filesystem == .ext3 }

        XCTAssertNotNil(ntfsFound)
        XCTAssertEqual(ntfsFound?.startOffsetBytes, p1Start)
        XCTAssertEqual(ntfsFound?.sizeBytes, p1Size)
        XCTAssertEqual(ntfsFound?.confidence, .highBackupBoot)
        XCTAssertEqual(ntfsFound?.label, "DamagedBootWin")

        XCTAssertNotNil(extFound)
        XCTAssertEqual(extFound?.startOffsetBytes, p2Start)
        XCTAssertEqual(extFound?.sizeBytes, p2Size)
        XCTAssertEqual(extFound?.label, "SurvivingExt3")
    }

    func testOverlapSafePartitionMove() throws {
        let (_, io) = try makeTempImage(sizeMiB: 80)
        let srcStart: UInt64 = 4 * 1024 * 1024
        let partSize: UInt64 = 24 * 1024 * 1024
        let dstStart: UInt64 = 16 * 1024 * 1024 // Overlaps srcStart..srcStart+partSize!

        let srcSlice = try SliceDiskIO(parent: io, baseOffset: srcStart, sizeBytes: partSize)
        try ExtFilesystemEngine.formatExt3(io: srcSlice, label: "MovedExt3")

        try BlockMoverService.moveRange(io: io, from: srcStart, to: dstStart, byteCount: partSize)

        let dstSlice = try SliceDiskIO(parent: io, baseOffset: dstStart, sizeBytes: partSize)
        let movedInfo = try ExtFilesystemEngine.inspect(io: dstSlice)
        XCTAssertEqual(movedInfo?.kind, .ext3)
        XCTAssertEqual(movedInfo?.label, "MovedExt3")

        let files = try ExtFilesystemEngine.listDirectory(io: dstSlice, inodeNum: 2)
        XCTAssertTrue(files.contains { $0.name == "lost+found" })
    }

    func testBatchExecutionAndCliWorkerOnImage() throws {
        let (imgUrl, io) = try makeTempImage(sizeMiB: 64)
        try PartitionTableEngine.writeGptTable(io: io, diskGuid: UUID().uuidString.uppercased(), records: [])

        let opCreate = PendingDiskOperation(
            id: UUID(),
            diskId: "img:\(imgUrl.path)",
            targetKind: .diskImage,
            rawDevicePath: imgUrl.path,
            bsdDiskName: imgUrl.lastPathComponent,
            logicalBlockSize: 512,
            totalDiskBytes: 64 * 1024 * 1024,
            kind: .createPartition,
            summaryText: "Create NTFS partition",
            newStartBytes: 1024 * 1024,
            newSizeBytes: 32 * 1024 * 1024,
            newLabel: "BatchWin",
            newFilesystem: .ntfs
        )

        let plan = ExecutionBatchPlan(
            schemaVersion: "1.0",
            createdAtIso: "2026-12-14T00:00:00Z",
            diskId: "img:\(imgUrl.path)",
            targetKind: .diskImage,
            rawDevicePath: imgUrl.path,
            bsdDiskName: imgUrl.lastPathComponent,
            totalDiskBytes: 64 * 1024 * 1024,
            logicalBlockSize: 512,
            backupFilePath: nil,
            operations: [opCreate]
        )

        let planUrl = FileManager.default.temporaryDirectory
            .appendingPathComponent("kapm-plan-\(UUID().uuidString).json")
        tempUrls.append(planUrl)
        try JSONEncoder().encode(plan).write(to: planUrl)

        let code = CliWorkerRunner.run(planPath: planUrl.path)
        XCTAssertEqual(code, 0)

        let readIo = try FileDiskIO(path: imgUrl.path, mode: .readOnly, knownSizeBytes: 64 * 1024 * 1024, blockSize: 512)
        guard case let .gpt(_, records) = try PartitionTableEngine.readTable(io: readIo) else {
            return XCTFail("Expected GPT after CLI worker run")
        }

        XCTAssertEqual(records.count, 1)
        XCTAssertEqual(records[0].name, "BatchWin")

        let slice = try SliceDiskIO(parent: readIo, baseOffset: 1024 * 1024, sizeBytes: 32 * 1024 * 1024)
        let ntfsInfo = try NtfsFilesystemEngine.inspect(io: slice)
        XCTAssertEqual(ntfsInfo?.label, "BatchWin")
    }

    func testDamagedPrimaryBootNtfsBrowseAndInspect() throws {
        let (_, io) = try makeTempImage(sizeMiB: 48)
        let partStart: UInt64 = 1024 * 1024
        let partSize: UInt64 = 32 * 1024 * 1024
        let slice = try SliceDiskIO(parent: io, baseOffset: partStart, sizeBytes: partSize)

        try NtfsFilesystemEngine.formatNtfs(io: slice, label: "BackupBootOk")
        // Wipe primary sector 0, leaving backup boot sector at partition end.
        try slice.writeBytes(offset: 0, data: Data(count: 512))

        let info = try NtfsFilesystemEngine.inspect(io: slice)
        XCTAssertNotNil(info)
        XCTAssertEqual(info?.label, "BackupBootOk")

        let files = try NtfsFilesystemEngine.listDirectory(io: slice, mftRecord: 5)
        XCTAssertEqual(files.count, 0)
    }

    func testCliRpcRecoveryScanListAndBackup() throws {
        let (imgUrl, io) = try makeTempImage(sizeMiB: 64)
        let pStart: UInt64 = 1024 * 1024
        let pSize: UInt64 = 32 * 1024 * 1024
        let rec = RawPartitionRecord(
            typeGuid: GptGuid.linuxFilesystem,
            partGuid: UUID().uuidString.uppercased(),
            startLBA: pStart / 512,
            endLBA: (pStart + pSize) / 512 - 1,
            attributes: 0,
            name: "RpcExt3",
            mbrTypeCode: 0x83,
            isBootable: false
        )

        try PartitionTableEngine.writeGptTable(io: io, diskGuid: UUID().uuidString.uppercased(), records: [rec])
        let slice = try SliceDiskIO(parent: io, baseOffset: pStart, sizeBytes: pSize)
        try ExtFilesystemEngine.formatExt3(io: slice, label: "RpcExt3")

        // Wipe primary GPT header so recovery scan must reconstruct it.
        try io.writeBytes(offset: 0, data: Data(count: 34 * 512))

        let rpcDir = FileManager.default.temporaryDirectory.appendingPathComponent("kapm-rpc-test-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: rpcDir, withIntermediateDirectories: true)
        tempUrls.append(rpcDir)

        let reqUrl = rpcDir.appendingPathComponent("req.json")
        let progUrl = rpcDir.appendingPathComponent("prog.json")
        let respUrl = rpcDir.appendingPathComponent("resp.json")
        let cancelUrl = rpcDir.appendingPathComponent("cancel.flag")

        let scanReq = WorkerRpcRequest(
            command: .scanRecovery,
            rawDevicePath: imgUrl.path,
            bsdDiskName: imgUrl.lastPathComponent,
            totalSizeBytes: 64 * 1024 * 1024,
            logicalBlockSize: 512,
            scanDepth: .quick
        )
        try JSONEncoder().encode(scanReq).write(to: reqUrl)

        let scanCode = CliRpcRunner.run(
            reqPath: reqUrl.path,
            progPath: progUrl.path,
            respPath: respUrl.path,
            cancelPath: cancelUrl.path
        )
        XCTAssertEqual(scanCode, 0)

        let scanResp = try JSONDecoder().decode(WorkerRpcResponse.self, from: Data(contentsOf: respUrl))
        XCTAssertEqual(scanResp.status, .ok)
        XCTAssertTrue(scanResp.candidates?.contains { $0.filesystem == .ext3 && $0.label == "RpcExt3" } == true)

        let listReq = WorkerRpcRequest(
            command: .listDir,
            rawDevicePath: imgUrl.path,
            bsdDiskName: imgUrl.lastPathComponent,
            totalSizeBytes: 64 * 1024 * 1024,
            logicalBlockSize: 512,
            sliceOffsetBytes: pStart,
            sliceSizeBytes: pSize,
            filesystem: .ext3,
            recordOrInode: 2
        )
        try JSONEncoder().encode(listReq).write(to: reqUrl)
        let listCode = CliRpcRunner.run(
            reqPath: reqUrl.path,
            progPath: progUrl.path,
            respPath: respUrl.path,
            cancelPath: cancelUrl.path
        )
        XCTAssertEqual(listCode, 0)

        let listResp = try JSONDecoder().decode(WorkerRpcResponse.self, from: Data(contentsOf: respUrl))
        XCTAssertEqual(listResp.status, .ok)
        XCTAssertTrue(listResp.entries?.contains { $0.name == "lost+found" } == true)

        let backupOut = rpcDir.appendingPathComponent("out.kapm-ptbackup")
        let backupReq = WorkerRpcRequest(
            command: .exportBackup,
            rawDevicePath: imgUrl.path,
            bsdDiskName: imgUrl.lastPathComponent,
            totalSizeBytes: 64 * 1024 * 1024,
            logicalBlockSize: 512,
            outputPath: backupOut.path
        )
        try JSONEncoder().encode(backupReq).write(to: reqUrl)
        let backupCode = CliRpcRunner.run(
            reqPath: reqUrl.path,
            progPath: progUrl.path,
            respPath: respUrl.path,
            cancelPath: cancelUrl.path
        )
        XCTAssertEqual(backupCode, 0)
        XCTAssertTrue(FileManager.default.fileExists(atPath: backupOut.path))
    }

    func testTccErrorTextAndTouchIdHelperTemplates() {
        let err = DiskIOError.tccFullDiskAccessRequired(path: "/dev/rdisk99")
        let desc = err.localizedDescription
        XCTAssertTrue(desc.contains("[TCC_FDA_REQUIRED]"))
        XCTAssertTrue(desc.contains("/dev/rdisk99"))

        let sudoers = TouchIdHelperManager.buildSudoersRule(username: "testuser")
        XCTAssertTrue(sudoers.contains("testuser ALL=(root) NOPASSWD: \(TouchIdHelperManager.helperPath)"))

        let script = TouchIdHelperManager.buildHelperScript()
        XCTAssertTrue(script.contains("HELPER_VERSION=\"\(TouchIdHelperManager.helperVersion)\""))
        XCTAssertTrue(script.contains("--cli-rpc"))
        XCTAssertTrue(script.contains("--cli-worker"))
        XCTAssertTrue(script.contains("/tmp/kapm-rpc-"))
        XCTAssertTrue(script.contains("/tmp/kapm-plan-"))
    }
}
