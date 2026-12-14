import AppKit
import SwiftUI

private struct DirCrumb: Identifiable, Hashable {
    let id: String
    let title: String
    let recordOrInode: UInt64?
}

struct FileBrowserSheet: View {
    @Environment(\.dismiss) private var dismiss
    let disk: DiskDevice
    let partition: PartitionItem

    @State private var entries: [PreviewFileEntry] = []
    @State private var breadcrumbs: [DirCrumb] = [DirCrumb(id: "root", title: "ルート", recordOrInode: nil)]
    @State private var statusMessage: String?
    @State private var isLoading = true
    @State private var isExporting = false

    private var currentRecord: UInt64? {
        breadcrumbs.last?.recordOrInode
    }

    private var canNavigateFolders: Bool {
        partition.filesystem == .ntfs
            || partition.filesystem == .ext2
            || partition.filesystem == .ext3
            || partition.filesystem == .ext4
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            headerBar

            breadcrumbBar

            contentArea

            if let msg = statusMessage {
                Text(msg)
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }

            HStack {
                if breadcrumbs.count > 1 {
                    Button("上のフォルダへ") {
                        breadcrumbs.removeLast()
                        Task { await loadEntries(recordOrInode: currentRecord) }
                    }
                    .buttonStyle(.bordered)
                }

                Spacer()

                Button("閉じる") { dismiss() }
            }
        }
        .padding(20)
        .frame(width: 680, height: 500)
        .task {
            await loadEntries(recordOrInode: nil)
        }
    }

    private var headerBar: some View {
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

            if isExporting {
                ProgressView()
                    .controlSize(.small)
            }
        }
    }

    private var breadcrumbBar: some View {
        ScrollView(.horizontal, showsIndicators: false) {
            HStack(spacing: 6) {
                ForEach(Array(breadcrumbs.enumerated()), id: \.element.id) { idx, crumb in
                    if idx > 0 {
                        Image(systemName: "chevron.right")
                            .font(.caption2)
                            .foregroundStyle(.secondary)
                    }

                    Button(crumb.title) {
                        breadcrumbs = Array(breadcrumbs.prefix(idx + 1))
                        Task { await loadEntries(recordOrInode: crumb.recordOrInode) }
                    }
                    .buttonStyle(.borderless)
                    .font(idx == breadcrumbs.count - 1 ? .caption.bold() : .caption)
                }
            }
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 6)
        .background(Color(nsColor: .controlBackgroundColor))
        .clipShape(RoundedRectangle(cornerRadius: 8))
    }

    @ViewBuilder
    private var contentArea: some View {
        if isLoading {
            ProgressView("管理者権限またはディスクからファイル一覧を読み込み中...")
                .frame(maxWidth: .infinity, maxHeight: .infinity)
        } else if entries.isEmpty {
            ContentUnavailableView(
                "このフォルダにファイルがありません",
                systemImage: "folder",
                description: Text(statusMessage ?? "フォーマット直後の空ドライブ、またはファイルが存在しません。")
            )
        } else {
            List(entries) { entry in
                entryRow(entry)
            }
            .listStyle(.bordered)
        }
    }

    private func entryRow(_ entry: PreviewFileEntry) -> some View {
        HStack {
            Image(systemName: entry.isDirectory ? "folder.fill" : "doc.text.fill")
                .foregroundStyle(entry.isDirectory ? .blue : .secondary)

            Text(entry.name)
                .font(.callout)

            Spacer()

            if entry.isDirectory {
                if canNavigateFolders {
                    Button("開く") {
                        openDirectory(entry)
                    }
                    .buttonStyle(.bordered)
                    .controlSize(.small)
                } else {
                    Text("フォルダ")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
            } else {
                Text(ByteFormatter.format(entry.sizeBytes))
                    .font(.caption.monospacedDigit())
                    .foregroundStyle(.secondary)

                Button("取り出し保存...") {
                    rescueFile(entry)
                }
                .buttonStyle(.bordered)
                .controlSize(.small)
                .disabled(isExporting)
            }
        }
    }

    private func openDirectory(_ entry: PreviewFileEntry) {
        let crumb = DirCrumb(
            id: "\(entry.inodeOrRecord)-\(breadcrumbs.count)",
            title: entry.name,
            recordOrInode: entry.inodeOrRecord
        )
        breadcrumbs.append(crumb)
        Task { await loadEntries(recordOrInode: entry.inodeOrRecord) }
    }

    private func loadEntries(recordOrInode: UInt64?) async {
        isLoading = true
        statusMessage = nil

        do {
            let list = try await PrivilegedHelperService.listDir(
                disk: disk,
                partition: partition,
                recordOrInode: recordOrInode
            )
            entries = list
        } catch {
            entries = []
            statusMessage = error.localizedDescription
        }

        isLoading = false
    }

    private func rescueFile(_ entry: PreviewFileEntry) {
        let panel = NSSavePanel()
        panel.title = "救出ファイルの保存先"
        panel.nameFieldStringValue = entry.name

        guard panel.runModal() == .OK, let dest = panel.url else { return }

        isExporting = true
        statusMessage = "「\(entry.name)」を救出中..."

        Task {
            do {
                try await PrivilegedHelperService.rescueFile(
                    disk: disk,
                    partition: partition,
                    entry: entry,
                    destUrl: dest
                )
                statusMessage = "ファイルを救出しました: \(dest.lastPathComponent)"
            } catch {
                statusMessage = "救出エラー: \(error.localizedDescription)"
            }
            isExporting = false
        }
    }
}
