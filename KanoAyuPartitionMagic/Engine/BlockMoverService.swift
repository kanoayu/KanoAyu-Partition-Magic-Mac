import Foundation

enum BlockMoverError: LocalizedError {
    case invalidRange
    case outOfDiskBounds

    var errorDescription: String? {
        switch self {
        case .invalidRange:
            return "移動サイズまたはオフセットが不正です。"
        case .outOfDiskBounds:
            return "移動先がディスク容量の範囲を超えています。"
        }
    }
}

enum BlockMoverService {
    static let defaultChunkBytes = 4 * 1024 * 1024

    static func moveRange(
        io: RandomAccessDiskIO,
        from srcOffset: UInt64,
        to dstOffset: UInt64,
        byteCount: UInt64,
        onProgress: ((Double) -> Void)? = nil
    ) throws {
        guard byteCount > 0 else { throw BlockMoverError.invalidRange }
        guard srcOffset + byteCount <= io.totalSizeBytes,
              dstOffset + byteCount <= io.totalSizeBytes else {
            throw BlockMoverError.outOfDiskBounds
        }

        if srcOffset == dstOffset {
            onProgress?(1.0)
            return
        }

        let chunk = UInt64(defaultChunkBytes)
        var copied: UInt64 = 0

        if dstOffset < srcOffset {
            // Shifting left (earlier on disk): copy forward from start to end to prevent overwriting unread data.
            while copied < byteCount {
                let len = Int(min(chunk, byteCount - copied))
                let data = try io.readBytes(offset: srcOffset + copied, length: len)
                try io.writeBytes(offset: dstOffset + copied, data: data)
                copied += UInt64(len)
                onProgress?(Double(copied) / Double(byteCount))
            }
        } else {
            // Shifting right (later on disk): copy backward from end to start so overlap is safe.
            while copied < byteCount {
                let remaining = byteCount - copied
                let len = Int(min(chunk, remaining))
                let srcPos = srcOffset + remaining - UInt64(len)
                let dstPos = dstOffset + remaining - UInt64(len)
                let data = try io.readBytes(offset: srcPos, length: len)
                try io.writeBytes(offset: dstPos, data: data)
                copied += UInt64(len)
                onProgress?(Double(copied) / Double(byteCount))
            }
        }

        try io.flush()
    }
}
