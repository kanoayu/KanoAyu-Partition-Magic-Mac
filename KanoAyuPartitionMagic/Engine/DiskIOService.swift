import Darwin
import Foundation

enum AccessMode: Sendable {
    case readOnly
    case readWrite
}

enum DiskIOError: LocalizedError {
    case openFailed(path: String, code: Int32)
    case permissionDenied(path: String)
    case tccFullDiskAccessRequired(path: String)
    case readOnlyTarget
    case rangeExceeded(offset: UInt64, length: Int, total: UInt64)
    case readFailed(offset: UInt64, code: Int32)
    case writeFailed(offset: UInt64, code: Int32)
    case invalidSize(path: String)

    var errorDescription: String? {
        switch self {
        case let .openFailed(path, code):
            return "デバイスを開けません: \(path) (errno \(code): \(String(cString: strerror(code))))"
        case let .permissionDenied(path):
            return "アクセス権限が不足しています: \(path)"
        case let .tccFullDiskAccessRequired(path):
            return "[TCC_FDA_REQUIRED] macOSのプライバシー保護により \(path) への直接アクセスがブロックされました。「システム設定 ＞ プライバシーとセキュリティ ＞ フルディスクアクセス」で『KanoAyu Partition Magic』をオンにしてください。"
        case .readOnlyTarget:
            return "読み取り専用モードのため書き込みできません。"
        case let .rangeExceeded(offset, length, total):
            return "ディスク範囲外のアクセス要求です (offset=\(offset), len=\(length), total=\(total))"
        case let .readFailed(offset, code):
            return "読み取りに失敗しました (offset=\(offset), errno \(code))"
        case let .writeFailed(offset, code):
            return "書き込みに失敗しました (offset=\(offset), errno \(code))"
        case let .invalidSize(path):
            return "ディスクサイズを取得できませんでした: \(path)"
        }
    }
}

protocol RandomAccessDiskIO {
    var totalSizeBytes: UInt64 { get }
    var logicalBlockSize: UInt32 { get }
    var accessMode: AccessMode { get }

    func readBytes(offset: UInt64, length: Int) throws -> Data
    func writeBytes(offset: UInt64, data: Data) throws
    func flush() throws
}

final class FileDiskIO: RandomAccessDiskIO {
    let path: String
    let totalSizeBytes: UInt64
    let logicalBlockSize: UInt32
    let accessMode: AccessMode
    private let fd: Int32

    init(
        path: String,
        mode: AccessMode,
        knownSizeBytes: UInt64? = nil,
        blockSize: UInt32 = 512
    ) throws {
        self.path = path
        self.accessMode = mode
        self.logicalBlockSize = max(512, blockSize)

        let flags = (mode == .readWrite) ? O_RDWR : O_RDONLY
        let descriptor = Darwin.open(path, flags)

        if descriptor < 0 {
            let err = errno
            if err == EPERM && Darwin.geteuid() == 0 {
                throw DiskIOError.tccFullDiskAccessRequired(path: path)
            }
            if err == EACCES || err == EPERM {
                throw DiskIOError.permissionDenied(path: path)
            }

            throw DiskIOError.openFailed(path: path, code: err)
        }

        self.fd = descriptor

        if let known = knownSizeBytes, known > 0 {
            self.totalSizeBytes = known
            return
        }

        var st = stat()
        if fstat(descriptor, &st) == 0, st.st_size > 0 {
            self.totalSizeBytes = UInt64(st.st_size)
            return
        }

        let seekEnd = lseek(descriptor, 0, SEEK_END)
        if seekEnd > 0 {
            _ = lseek(descriptor, 0, SEEK_SET)
            self.totalSizeBytes = UInt64(seekEnd)
            return
        }

        Darwin.close(descriptor)
        throw DiskIOError.invalidSize(path: path)
    }

    deinit {
        if fd >= 0 {
            Darwin.close(fd)
        }
    }

    func readBytes(offset: UInt64, length: Int) throws -> Data {
        guard length >= 0 else {
            throw DiskIOError.rangeExceeded(offset: offset, length: length, total: totalSizeBytes)
        }

        if length == 0 {
            return Data()
        }

        let end = offset + UInt64(length)
        guard end <= totalSizeBytes else {
            throw DiskIOError.rangeExceeded(offset: offset, length: length, total: totalSizeBytes)
        }

        let blk = UInt64(logicalBlockSize)
        let alignedStart = ByteFormatter.alignDown(offset, to: blk)
        let alignedEnd = min(totalSizeBytes, ByteFormatter.alignUp(end, to: blk))
        let alignedLen = Int(alignedEnd - alignedStart)

        let raw = try readAligned(offset: alignedStart, length: alignedLen)
        let sliceStart = Int(offset - alignedStart)
        return Data(raw[sliceStart..<(sliceStart + length)])
    }

    func writeBytes(offset: UInt64, data: Data) throws {
        guard accessMode == .readWrite else {
            throw DiskIOError.readOnlyTarget
        }

        if data.isEmpty {
            return
        }

        let end = offset + UInt64(data.count)
        guard end <= totalSizeBytes else {
            throw DiskIOError.rangeExceeded(offset: offset, length: data.count, total: totalSizeBytes)
        }

        let blk = UInt64(logicalBlockSize)
        let isAligned = (offset % blk == 0) && (UInt64(data.count) % blk == 0)

        if isAligned {
            try writeAligned(offset: offset, data: data)
            return
        }

        // Read-modify-write bounce buffer keeps raw character device writes sector-aligned.
        let alignedStart = ByteFormatter.alignDown(offset, to: blk)
        let alignedEnd = ByteFormatter.alignUp(end, to: blk)
        let bounceLen = Int(alignedEnd - alignedStart)

        var bounce = try readAligned(offset: alignedStart, length: bounceLen)
        let innerStart = Int(offset - alignedStart)
        bounce.replaceSubrange(innerStart..<(innerStart + data.count), with: data)
        try writeAligned(offset: alignedStart, data: bounce)
    }

    func flush() throws {
        if accessMode == .readWrite {
            _ = fsync(fd)
        }
    }

    private func readAligned(offset: UInt64, length: Int) throws -> Data {
        var buffer = Data(count: length)
        var totalRead = 0

        while totalRead < length {
            let chunk = buffer.withUnsafeMutableBytes { rawPtr -> Int in
                guard let base = rawPtr.baseAddress else { return -1 }
                let ptr = base.advanced(by: totalRead)
                return Darwin.pread(fd, ptr, length - totalRead, off_t(offset + UInt64(totalRead)))
            }

            if chunk < 0 {
                let err = errno
                if err == EINTR { continue }
                throw DiskIOError.readFailed(offset: offset + UInt64(totalRead), code: err)
            }

            if chunk == 0 {
                throw DiskIOError.readFailed(offset: offset + UInt64(totalRead), code: EIO)
            }

            totalRead += chunk
        }

        return buffer
    }

    private func writeAligned(offset: UInt64, data: Data) throws {
        var totalWritten = 0

        while totalWritten < data.count {
            let chunk = data.withUnsafeBytes { rawPtr -> Int in
                guard let base = rawPtr.baseAddress else { return -1 }
                let ptr = base.advanced(by: totalWritten)
                return Darwin.pwrite(fd, ptr, data.count - totalWritten, off_t(offset + UInt64(totalWritten)))
            }

            if chunk < 0 {
                let err = errno
                if err == EINTR { continue }
                if err == EPERM && Darwin.geteuid() == 0 {
                    throw DiskIOError.tccFullDiskAccessRequired(path: path)
                }
                if err == EACCES || err == EPERM {
                    throw DiskIOError.permissionDenied(path: path)
                }

                throw DiskIOError.writeFailed(offset: offset + UInt64(totalWritten), code: err)
            }

            totalWritten += chunk
        }
    }
}

final class SliceDiskIO: RandomAccessDiskIO {
    private let parent: RandomAccessDiskIO
    private let baseOffset: UInt64
    let totalSizeBytes: UInt64

    var logicalBlockSize: UInt32 { parent.logicalBlockSize }
    var accessMode: AccessMode { parent.accessMode }

    init(parent: RandomAccessDiskIO, baseOffset: UInt64, sizeBytes: UInt64) throws {
        guard baseOffset + sizeBytes <= parent.totalSizeBytes else {
            throw DiskIOError.rangeExceeded(offset: baseOffset, length: Int(min(sizeBytes, UInt64(Int.max))), total: parent.totalSizeBytes)
        }

        self.parent = parent
        self.baseOffset = baseOffset
        self.totalSizeBytes = sizeBytes
    }

    func readBytes(offset: UInt64, length: Int) throws -> Data {
        guard offset + UInt64(length) <= totalSizeBytes else {
            throw DiskIOError.rangeExceeded(offset: offset, length: length, total: totalSizeBytes)
        }

        return try parent.readBytes(offset: baseOffset + offset, length: length)
    }

    func writeBytes(offset: UInt64, data: Data) throws {
        guard offset + UInt64(data.count) <= totalSizeBytes else {
            throw DiskIOError.rangeExceeded(offset: offset, length: data.count, total: totalSizeBytes)
        }

        try parent.writeBytes(offset: baseOffset + offset, data: data)
    }

    func flush() throws {
        try parent.flush()
    }
}
