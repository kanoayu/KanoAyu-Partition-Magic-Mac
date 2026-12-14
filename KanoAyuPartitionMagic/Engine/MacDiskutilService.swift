import Foundation

enum MacDiskutilError: LocalizedError {
    case commandFailed(String)
    case parseFailed(String)

    var errorDescription: String? {
        switch self {
        case let .commandFailed(msg): return msg
        case let .parseFailed(msg): return msg
        }
    }
}

enum MacDiskutilService {
    private static let protectedMountRoots = ["/", "/System", "/Volumes/Mac_Data"]

    static func enumeratePhysicalDisks() async -> [DiskDevice] {
        await Task.detached(priority: .userInitiated) {
            fetchPhysicalDisksSync()
        }.value
    }

    static func inspectDiskImage(url: URL) async throws -> DiskDevice {
        try await Task.detached(priority: .userInitiated) {
            try inspectImageSync(url: url)
        }.value
    }

    static func createVirtualImage(at url: URL, sizeBytes: UInt64, scheme: TableScheme) throws -> DiskDevice {
        let blockSize: UInt32 = 512
        let fd = Darwin.open(url.path, O_CREAT | O_RDWR | O_TRUNC, 0o644)
        guard fd >= 0 else {
            throw DiskIOError.openFailed(path: url.path, code: errno)
        }

        if ftruncate(fd, off_t(sizeBytes)) != 0 {
            let err = errno
            Darwin.close(fd)
            throw DiskIOError.writeFailed(offset: 0, code: err)
        }
        Darwin.close(fd)

        let io = try FileDiskIO(path: url.path, mode: .readWrite, knownSizeBytes: sizeBytes, blockSize: blockSize)
        switch scheme {
        case .gpt, .corruptedGpt:
            try PartitionTableEngine.writeGptTable(io: io, diskGuid: UUID().uuidString.uppercased(), records: [])
        case .mbr:
            try PartitionTableEngine.writeMbrTable(io: io, signature: UInt32.random(in: 1...UInt32.max), records: [])
        case .uninitialized:
            break
        }

        return try inspectImageSync(url: url)
    }

    static func unmountDisk(bsdName: String) throws {
        _ = try runCommand("/usr/sbin/diskutil", args: ["unmountDisk", "force", "/dev/\(bsdName)"])
    }

    static func eraseVolume(bsdSlice: String, fs: FilesystemKind, label: String) throws {
        let personality = diskutilPersonality(for: fs)
        let safeLabel = label.isEmpty ? "UNTITLED" : label
        _ = try runCommand("/usr/sbin/diskutil", args: ["eraseVolume", personality, safeLabel, "/dev/\(bsdSlice)"])
    }

    static func formatImageSlice(
        imagePath: String,
        offsetBytes: UInt64,
        sizeBytes: UInt64,
        fs: FilesystemKind,
        label: String
    ) throws {
        let attachOut = try runCommand("/usr/bin/hdiutil", args: ["attach", "-nomount", "-noverify", imagePath])
        let lines = attachOut.split(separator: "\n").map { String($0) }
        guard let firstLine = lines.first,
              let wholeDisk = firstLine.split(whereSeparator: { $0.isWhitespace }).first.map(String.init) else {
            throw MacDiskutilError.commandFailed("hdiutil での仮想ディスクアタッチに失敗しました。")
        }

        defer {
            _ = try? runCommand("/usr/bin/hdiutil", args: ["detach", wholeDisk, "-force"])
        }

        // Find matching slice via diskutil list -plist for attached whole disk.
        let bsdName = URL(fileURLWithPath: wholeDisk).lastPathComponent
        let plistData = try runCommandData("/usr/sbin/diskutil", args: ["list", "-plist", bsdName])
        let targetSlice = findSliceAtOffset(plistData: plistData, wholeDisk: bsdName, offsetBytes: offsetBytes, sizeBytes: sizeBytes)
            ?? findHdiutilSlice(lines: lines)

        guard let sliceDev = targetSlice else {
            throw MacDiskutilError.commandFailed("アタッチされた仮想ディスクの対象パーティションを特定できませんでした。")
        }

        let devNode = sliceDev.hasPrefix("/dev/") ? sliceDev : "/dev/\(sliceDev)"
        let personality = diskutilPersonality(for: fs)
        let safeLabel = label.isEmpty ? "UNTITLED" : label
        _ = try runCommand("/usr/sbin/diskutil", args: ["eraseVolume", personality, safeLabel, devNode])
    }

    static func resizeNativePartition(bsdSlice: String, newSizeBytes: UInt64) throws {
        _ = try runCommand("/usr/sbin/diskutil", args: ["resizeVolume", "/dev/\(bsdSlice)", "\(newSizeBytes)B"])
    }

    static func diskutilPersonality(for fs: FilesystemKind) -> String {
        switch fs {
        case .apfs: return "APFS"
        case .hfsPlus: return "JHFS+"
        case .exfat: return "ExFAT"
        case .fat32, .efiSystem: return "FAT32"
        default: return "ExFAT"
        }
    }

    private static func fetchPhysicalDisksSync() -> [DiskDevice] {
        guard let listData = try? runCommandData("/usr/sbin/diskutil", args: ["list", "-plist"]),
              let plist = try? PropertyListSerialization.propertyList(from: listData, format: nil) as? [String: Any],
              let entries = plist["AllDisksAndPartitions"] as? [[String: Any]] else {
            return []
        }

        var devices: [DiskDevice] = []

        for entry in entries {
            guard let devId = entry["DeviceIdentifier"] as? String else { continue }
            let content = entry["Content"] as? String ?? ""
            if content == "Apple_APFS_Container" { continue }

            let info = fetchDiskInfoPlist(devId: devId)
            let isInternal = (info["Internal"] as? Bool) ?? false
            let osInternal = (entry["OSInternal"] as? Bool) ?? (info["OSInternal"] as? Bool) ?? false
            let totalSize = (entry["Size"] as? NSNumber)?.uint64Value ?? (info["TotalSize"] as? NSNumber)?.uint64Value ?? 0
            let blockSize = (info["DeviceBlockSize"] as? NSNumber)?.uint32Value ?? 512
            let mediaName = (info["MediaName"] as? String) ?? (info["IORegistryEntryName"] as? String) ?? devId
            let busProtocol = (info["BusProtocol"] as? String) ?? "Disk"
            let virtOrPhys = (info["VirtualOrPhysical"] as? String) ?? ""

            if osInternal || totalSize == 0 || virtOrPhys == "Virtual" || busProtocol == "Disk Image" { continue }

            let rawPartitions = (entry["Partitions"] as? [[String: Any]]) ?? []
            var parsedParts = buildPartitionsFromPlist(rawPartitions: rawPartitions, blockSize: blockSize)

            // Cross-check mount points of any synthesized APFS container volumes.
            let apfsMounts = collectMountsForPhysical(devId: devId, allEntries: entries)
            let hasProtectedMount = apfsMounts.contains { mount in
                protectedMountRoots.contains { root in
                    mount == root || mount.hasPrefix("/System/")
                }
            }

            let isProtected = isInternal || hasProtectedMount
            let protection: ProtectionMode = isProtected ? .protectedSystem : .writable
            var scheme = mapTableScheme(content: content)

            // If readable raw device without root, enrich NTFS / EXT3 / GPT-corruption metadata.
            if let io = try? FileDiskIO(path: "/dev/r\(devId)", mode: .readOnly, knownSizeBytes: totalSize, blockSize: blockSize) {
                if let table = try? PartitionTableEngine.readTable(io: io) {
                    switch table {
                    case .corruptedGpt:
                        scheme = .corruptedGpt
                    case let .gpt(_, records):
                        parsedParts = enrichWithRawInspection(io: io, records: records, plistParts: parsedParts, blockSize: blockSize)
                    case let .mbr(_, records):
                        parsedParts = enrichWithRawInspection(io: io, records: records, plistParts: parsedParts, blockSize: blockSize)
                    case .uninitialized:
                        scheme = .uninitialized
                    }
                }
            }

            let title = "\(mediaName) (/dev/\(devId))"
            devices.append(DiskDevice(
                id: devId,
                displayName: title,
                targetKind: .physicalDisk,
                devicePath: "/dev/\(devId)",
                rawDevicePath: "/dev/r\(devId)",
                mediaName: mediaName,
                busProtocol: busProtocol,
                totalSizeBytes: totalSize,
                logicalBlockSize: blockSize,
                tableScheme: scheme,
                protectionMode: protection,
                partitions: parsedParts,
                diagnosticMessage: scheme == .corruptedGpt ? "GPT破損を検出しました。復元ウィザードで確認できます。" : nil
            ))
        }

        return devices
    }

    private static func inspectImageSync(url: URL) throws -> DiskDevice {
        let io = try FileDiskIO(path: url.path, mode: .readOnly, knownSizeBytes: nil, blockSize: 512)
        let table = try PartitionTableEngine.readTable(io: io)

        var scheme: TableScheme = .uninitialized
        var items: [PartitionItem] = []
        var note: String? = nil

        switch table {
        case let .gpt(_, records):
            scheme = .gpt
            items = records.enumerated().map { idx, rec in
                buildItemFromRaw(io: io, index: idx, rec: rec)
            }
        case let .mbr(_, records):
            scheme = .mbr
            items = records.enumerated().map { idx, rec in
                buildItemFromRaw(io: io, index: idx, rec: rec)
            }
        case let .corruptedGpt(msg):
            scheme = .corruptedGpt
            note = msg
        case .uninitialized:
            scheme = .uninitialized
            note = "未初期化、またはパーティションテーブルが消去された状態です。復元ウィザードで検索できます。"
        }

        return DiskDevice(
            id: "img:\(url.path)",
            displayName: "\(url.lastPathComponent) (仮想ディスク)",
            targetKind: .diskImage,
            devicePath: url.path,
            rawDevicePath: url.path,
            mediaName: url.lastPathComponent,
            busProtocol: "Disk Image",
            totalSizeBytes: io.totalSizeBytes,
            logicalBlockSize: io.logicalBlockSize,
            tableScheme: scheme,
            protectionMode: .writable,
            partitions: items,
            diagnosticMessage: note
        )
    }

    private static func buildItemFromRaw(
        io: RandomAccessDiskIO,
        index: Int,
        rec: RawPartitionRecord
    ) -> PartitionItem {
        let blk = UInt64(io.logicalBlockSize)
        let startBytes = rec.startLBA * blk
        let sizeBytes = (rec.endLBA >= rec.startLBA ? (rec.endLBA - rec.startLBA + 1) : 0) * blk

        var fs = guessFilesystem(typeGuid: rec.typeGuid, mbrCode: rec.mbrTypeCode)
        var label = rec.name
        var usedBytes: UInt64? = nil
        var healthNote: String? = nil

        if sizeBytes >= 4096, let slice = try? SliceDiskIO(parent: io, baseOffset: startBytes, sizeBytes: sizeBytes) {
            if let ntfs = try? NtfsFilesystemEngine.inspect(io: slice) {
                fs = .ntfs
                if !ntfs.label.isEmpty { label = ntfs.label }
                usedBytes = ntfs.usedBytes
                healthNote = ntfs.isDirty ? "NTFS v\(ntfs.versionText) (Dirty Flag)" : "NTFS v\(ntfs.versionText)"
            } else if let ext = try? ExtFilesystemEngine.inspect(io: slice) {
                fs = ext.kind
                if !ext.label.isEmpty { label = ext.label }
                usedBytes = ext.usedBytes
                healthNote = ext.hasJournal ? "\(ext.kind.rawValue) (Journal 有効)" : ext.kind.rawValue
            } else if let fat = try? FatExfatPreviewer.inspect(io: slice) {
                fs = fat.kind
                if !fat.label.isEmpty { label = fat.label }
            }
        }

        if label.isEmpty {
            label = fs.rawValue
        }

        return PartitionItem(
            id: "raw-\(index)-\(rec.startLBA)",
            bsdSliceId: nil,
            label: label,
            filesystem: fs,
            startOffsetBytes: startBytes,
            sizeBytes: sizeBytes,
            usedBytes: usedBytes,
            mountPoint: nil,
            typeGuid: rec.typeGuid,
            partGuid: rec.partGuid,
            mbrTypeCode: rec.mbrTypeCode,
            isBootableFlag: rec.isBootable,
            slotStatus: .existing,
            healthNote: healthNote
        )
    }

    private static func buildPartitionsFromPlist(
        rawPartitions: [[String: Any]],
        blockSize: UInt32
    ) -> [PartitionItem] {
        var cursor: UInt64 = UInt64(blockSize) * 34
        var result: [PartitionItem] = []

        for (idx, p) in rawPartitions.enumerated() {
            let sliceId = p["DeviceIdentifier"] as? String ?? "part\(idx)"
            let content = p["Content"] as? String ?? ""
            let size = (p["Size"] as? NSNumber)?.uint64Value ?? 0
            let volName = (p["VolumeName"] as? String) ?? ""
            let mountPoint = p["MountPoint"] as? String
            let info = fetchDiskInfoPlist(devId: sliceId)
            let startOffset = (info["PartitionMapPartitionOffset"] as? NSNumber)?.uint64Value ?? cursor

            let fs = mapFilesystemFromContent(content: content, info: info)
            let label = volName.isEmpty ? ((info["VolumeName"] as? String) ?? fs.rawValue) : volName

            result.append(PartitionItem(
                id: sliceId,
                bsdSliceId: sliceId,
                label: label,
                filesystem: fs,
                startOffsetBytes: startOffset,
                sizeBytes: size,
                usedBytes: nil,
                mountPoint: mountPoint ?? (info["MountPoint"] as? String),
                typeGuid: GptGuid.typeGuid(for: fs),
                partGuid: (p["DiskUUID"] as? String) ?? UUID().uuidString.uppercased(),
                mbrTypeCode: GptGuid.mbrCode(for: fs),
                isBootableFlag: false,
                slotStatus: .existing,
                healthNote: content
            ))

            cursor = startOffset + size
        }

        return result.sorted { $0.startOffsetBytes < $1.startOffsetBytes }
    }

    private static func enrichWithRawInspection(
        io: RandomAccessDiskIO,
        records: [RawPartitionRecord],
        plistParts: [PartitionItem],
        blockSize: UInt32
    ) -> [PartitionItem] {
        var merged: [PartitionItem] = []

        for (idx, rec) in records.enumerated() {
            var item = buildItemFromRaw(io: io, index: idx, rec: rec)
            if let match = plistParts.first(where: { $0.startOffsetBytes == item.startOffsetBytes || abs(Int64($0.sizeBytes) - Int64(item.sizeBytes)) < Int64(blockSize) * 8 }) {
                item.bsdSliceId = match.bsdSliceId
                item.mountPoint = match.mountPoint
                if item.filesystem == .unknown {
                    item.filesystem = match.filesystem
                }
            }
            merged.append(item)
        }

        return merged
    }

    private static func collectMountsForPhysical(devId: String, allEntries: [[String: Any]]) -> [String] {
        var mounts: [String] = []

        for entry in allEntries {
            let entryId = entry["DeviceIdentifier"] as? String ?? ""
            if entryId == devId {
                for p in (entry["Partitions"] as? [[String: Any]]) ?? [] {
                    if let mp = p["MountPoint"] as? String, !mp.isEmpty {
                        mounts.append(mp)
                    }
                }
            }

            if let stores = entry["APFSPhysicalStores"] as? [[String: Any]],
               stores.contains(where: { ($0["DeviceIdentifier"] as? String ?? "").hasPrefix(devId) }) {
                for vol in (entry["APFSVolumes"] as? [[String: Any]]) ?? [] {
                    if let mp = vol["MountPoint"] as? String, !mp.isEmpty {
                        mounts.append(mp)
                    }
                }
            }
        }

        return mounts
    }

    private static func fetchDiskInfoPlist(devId: String) -> [String: Any] {
        guard let data = try? runCommandData("/usr/sbin/diskutil", args: ["info", "-plist", devId]),
              let dict = try? PropertyListSerialization.propertyList(from: data, format: nil) as? [String: Any] else {
            return [:]
        }
        return dict
    }

    private static func findSliceAtOffset(
        plistData: Data,
        wholeDisk: String,
        offsetBytes: UInt64,
        sizeBytes: UInt64
    ) -> String? {
        guard let plist = try? PropertyListSerialization.propertyList(from: plistData, format: nil) as? [String: Any],
              let entries = plist["AllDisksAndPartitions"] as? [[String: Any]] else {
            return nil
        }

        for entry in entries where (entry["DeviceIdentifier"] as? String) == wholeDisk {
            for p in (entry["Partitions"] as? [[String: Any]]) ?? [] {
                guard let sliceId = p["DeviceIdentifier"] as? String else { continue }
                let info = fetchDiskInfoPlist(devId: sliceId)
                let pOff = (info["PartitionMapPartitionOffset"] as? NSNumber)?.uint64Value ?? 0
                let pSize = (p["Size"] as? NSNumber)?.uint64Value ?? 0
                if pOff == offsetBytes || pSize == sizeBytes {
                    return sliceId
                }
            }
        }

        return nil
    }

    private static func findHdiutilSlice(lines: [String]) -> String? {
        for line in lines.dropFirst() {
            let trimmed = line.trimmingCharacters(in: .whitespaces)
            if let token = trimmed.split(whereSeparator: { $0.isWhitespace }).first {
                return String(token)
            }
        }
        return nil
    }

    private static func mapTableScheme(content: String) -> TableScheme {
        switch content {
        case "GUID_partition_scheme": return .gpt
        case "FDisk_partition_scheme": return .mbr
        default: return .uninitialized
        }
    }

    private static func mapFilesystemFromContent(content: String, info: [String: Any]) -> FilesystemKind {
        let fsType = (info["FilesystemType"] as? String ?? "").lowercased()
        if content == "EFI" || fsType == "msdos" && (info["VolumeName"] as? String == "EFI") {
            return .efiSystem
        }
        if content.contains("APFS") || fsType == "apfs" { return .apfs }
        if content.contains("HFS") || fsType == "hfs" { return .hfsPlus }
        if fsType == "exfat" { return .exfat }
        if fsType == "msdos" { return .fat32 }
        if fsType == "ntfs" { return .ntfs }
        if content == "Linux" { return .ext3 }
        return .unknown
    }

    private static func guessFilesystem(typeGuid: String, mbrCode: UInt8) -> FilesystemKind {
        switch typeGuid.uppercased() {
        case GptGuid.efiSystem: return .efiSystem
        case GptGuid.appleApfs: return .apfs
        case GptGuid.appleHfsPlus: return .hfsPlus
        case GptGuid.linuxFilesystem: return .ext3
        default: break
        }

        switch mbrCode {
        case 0xEF: return .efiSystem
        case 0x83: return .ext3
        case 0xAF: return .apfs
        case 0x0B, 0x0C: return .fat32
        default: return .unknown
        }
    }

    @discardableResult
    static func runCommand(_ launchPath: String, args: [String]) throws -> String {
        let data = try runCommandData(launchPath, args: args)
        return String(data: data, encoding: .utf8) ?? ""
    }

    static func runCommandData(_ launchPath: String, args: [String]) throws -> Data {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: launchPath)
        process.arguments = args

        let outPipe = Pipe()
        let errPipe = Pipe()
        process.standardOutput = outPipe
        process.standardError = errPipe

        try process.run()
        process.waitUntilExit()

        let outData = outPipe.fileHandleForReading.readDataToEndOfFile()
        let errData = errPipe.fileHandleForReading.readDataToEndOfFile()

        if process.terminationStatus != 0 {
            let errStr = String(data: errData, encoding: .utf8) ?? ""
            let outStr = String(data: outData, encoding: .utf8) ?? ""
            let msg = errStr.isEmpty ? outStr : errStr
            throw MacDiskutilError.commandFailed(msg.trimmingCharacters(in: .whitespacesAndNewlines))
        }

        return outData
    }
}
