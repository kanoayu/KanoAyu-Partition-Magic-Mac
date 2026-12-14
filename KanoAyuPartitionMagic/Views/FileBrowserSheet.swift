import AppKit
import SwiftUI

struct FileBrowserSheet: View {
    @Environment(\.dismiss) private var dismiss
    let disk: DiskDevice
    let partition: PartitionItem

    @State private var entries: [PreviewFileEntry] = []
    @State private var statusMessage: String?
    @State private var isLoading = true

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack {
                Image(systemName: "folder.fill.badge.gearshape")
                    .font(.title2)
                    .foregroundStyle(.green)

                VStack(alignment: .leading, spacing: 2) {
                    Text("パーティション内ファイルブラウザ: \(partition.label)")
                        .font(.title3.bold())
                    Text("形式: \(partition.filesystem.displayName) • アプリ内ネイティブパーサーで直接読み取り")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }

                Spacer()
            }

            if isLoading {
                ProgressView("ファイル一覧を読み込み中...")
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
            } else if entries.isEmpty {
                ContentUnavailableView(
                    "ルートディレクトリにファイルがありません",
                    systemImage: "folder",
                    description: Text(statusMessage ?? "フォーマット直後の空ドライブ、またはファイルが存在しません。")
                )
            } else {
                List(entries) { entry in
                    HStack {
                        Image(systemName: entry.isDirectory ? "folder.fill" : "doc.text.fill")
                            .foregroundStyle(entry.isDirectory ? .blue : .secondary)

                        Text(entry.name)
                            .font(.callout)

                        Spacer()

                        if !entry.isDirectory {
                            Text(ByteFormatter.format(entry.sizeBytes))
                                .font(.caption.monospacedDigit())
                                .foregroundStyle(.secondary)

                            Button("取り出し保存...") {
                                rescueFile(entry)
                            }
                            .buttonStyle(.bordered)
                            .controlSize(.small)
                        } else {
                            Text("フォルダ")
                                .font(.caption)
                                .foregroundStyle(.secondary)
                        }
                    }
                }
                .listStyle(.bordered)
            }

            if let msg = statusMessage, !entries.isEmpty {
                Text(msg)
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }

            HStack {
                Spacer()
                Button("閉じる") { dismiss() }
            }
        }
        .padding(20)
        .frame(width: 640, height: 460)
        .task {
            await loadRootEntries()
        }
    }

    private func loadRootEntries() async {
        isLoading = true
        let rawPath = disk.rawDevicePath
        let total = disk.totalSizeBytes
        let blk = disk.logicalBlockSize
        let start = partition.startOffsetBytes
        let size = partition.sizeBytes
        let fs = partition.filesystem

        let result: Result<[PreviewFileEntry], Error> = await Task.detached(priority: .userInitiated) {
            Result {
                let io = try FileDiskIO(path: rawPath, mode: .readOnly, knownSizeBytes: total, blockSize: blk)
                let slice = try SliceDiskIO(parent: io, baseOffset: start, sizeBytes: size)

                switch fs {
                case .ntfs:
                    return try NtfsFilesystemEngine.listDirectory(io: slice)
                case .ext2, .ext3, .ext4:
                    return try ExtFilesystemEngine.listDirectory(io: slice)
                case .fat32, .exfat, .efiSystem:
                    return try FatExfatPreviewer.listRoot(io: slice)
                default:
                    return []
                }
            }
        }.value

        switch result {
        case let .success(list):
            entries = list
        case let .failure(err):
            statusMessage = err.localizedDescription
        }
        isLoading = false
    }

    private func rescueFile(_ entry: PreviewFileEntry) {
        let panel = NSSavePanel()
        panel.title = "救出ファイルの保存先"
        panel.nameFieldStringValue = entry.name

        guard panel.runModal() == .OK, let dest = panel.url else { return }

        do {
            let io = try FileDiskIO(
                path: disk.rawDevicePath,
                mode: .readOnly,
                knownSizeBytes: disk.totalSizeBytes,
                blockSize: disk.logicalBlockSize
            )
            let slice = try SliceDiskIO(parent: io, baseOffset: partition.startOffsetBytes, sizeBytes: partition.sizeBytes)
            let data: Data

            switch partition.filesystem {
            case .ntfs:
                data = try NtfsFilesystemEngine.readFile(io: slice, mftRecord: entry.inodeOrRecord)
            case .ext2, .ext3, .ext4:
                data = try ExtFilesystemEngine.readFile(io: slice, inodeNum: UInt32(entry.inodeOrRecord))
            case .fat32, .efiSystem:
                data = try FatExfatPreviewer.readFat32File(
                    io: slice,
                    startCluster: UInt32(entry.inodeOrRecord),
                    fileSize: UInt32(min(entry.sizeBytes, UInt64(UInt32.max))),
                    maxBytes: 16 * 1024 * 1024
                )
            default:
                data = Data()
            }

            try data.write(to: dest, options: .atomic)
            statusMessage = "ファイルを救出しました: \(dest.lastPathComponent)"
        } catch {
            statusMessage = "救出エラー: \(error.localizedDescription)"
        }
    }
}
