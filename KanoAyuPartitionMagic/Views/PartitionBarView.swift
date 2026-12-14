import SwiftUI

struct PartitionBarView: View {
    let disk: DiskDevice
    let segments: [PartitionItem]
    @Binding var selectedId: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Text("ディスクレイアウト（変更後プレビュー）")
                    .font(.headline)

                Spacer()

                Text("クリックでパーティションを選択できます")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }

            GeometryReader { geo in
                let total = max(1.0, Double(disk.totalSizeBytes))
                HStack(spacing: 4) {
                    ForEach(segments) { seg in
                        let ratio = Double(seg.sizeBytes) / total
                        let minWidth = segments.count > 1 ? max(46.0, geo.size.width * ratio - 4.0) : geo.size.width
                        segmentTile(seg)
                            .frame(width: minWidth)
                            .onTapGesture {
                                selectedId = seg.id
                            }
                    }
                }
                .frame(maxWidth: .infinity, alignment: .leading)
            }
            .frame(height: 82)

            partitionTableList
        }
        .padding(14)
        .background(Color(nsColor: .controlBackgroundColor))
        .clipShape(RoundedRectangle(cornerRadius: 12))
    }

    private func segmentTile(_ seg: PartitionItem) -> some View {
        let isSelected = (selectedId == seg.id)
        let baseColor = colorForFilesystem(seg.filesystem)

        return VStack(alignment: .leading, spacing: 3) {
            HStack(spacing: 4) {
                Text(seg.label)
                    .font(.caption.bold())
                    .lineLimit(1)

                Spacer()

                if seg.slotStatus != .existing && seg.slotStatus != .unallocated {
                    Text("保留")
                        .font(.system(size: 9, weight: .bold))
                        .padding(.horizontal, 4)
                        .padding(.vertical, 1)
                        .background(Color.orange)
                        .foregroundStyle(.white)
                        .clipShape(Capsule())
                }
            }

            Text(seg.filesystem.rawValue)
                .font(.caption2.bold())
                .foregroundStyle(.secondary)

            Spacer(minLength: 0)

            Text(ByteFormatter.format(seg.sizeBytes))
                .font(.caption2)
                .foregroundStyle(.secondary)
        }
        .padding(8)
        .frame(maxHeight: .infinity)
        .background(
            RoundedRectangle(cornerRadius: 9)
                .fill(seg.isUnallocated ? Color.gray.opacity(0.14) : baseColor.opacity(0.22))
        )
        .overlay(
            RoundedRectangle(cornerRadius: 9)
                .strokeBorder(isSelected ? Color.accentColor : baseColor.opacity(0.65), lineWidth: isSelected ? 2.5 : 1)
        )
    }

    private var partitionTableList: some View {
        VStack(spacing: 6) {
            ForEach(segments) { seg in
                partitionRow(seg)
            }
        }
    }

    private func partitionRow(_ seg: PartitionItem) -> some View {
        let isSelected = (selectedId == seg.id)
        let dotColor = colorForFilesystem(seg.filesystem)

        return HStack(spacing: 12) {
            Circle()
                .fill(dotColor)
                .frame(width: 10, height: 10)

            Text(seg.label)
                .font(.callout.bold())
                .frame(width: 150, alignment: .leading)
                .lineLimit(1)

            Text(seg.filesystem.displayName)
                .font(.caption)
                .frame(width: 150, alignment: .leading)

            Text(ByteFormatter.format(seg.sizeBytes))
                .font(.caption.monospacedDigit())
                .frame(width: 90, alignment: .trailing)

            rowMetadataText(seg)

            Spacer()

            rowHealthNote(seg)
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 6)
        .background(isSelected ? Color.accentColor.opacity(0.14) : Color.clear)
        .clipShape(RoundedRectangle(cornerRadius: 8))
        .contentShape(Rectangle())
        .onTapGesture {
            selectedId = seg.id
        }
    }

    @ViewBuilder
    private func rowMetadataText(_ seg: PartitionItem) -> some View {
        if let used = seg.usedBytes {
            Text("使用: \(ByteFormatter.format(used))")
                .font(.caption)
                .foregroundStyle(.secondary)
        } else if let mp = seg.mountPoint, !mp.isEmpty {
            Text(mp)
                .font(.caption)
                .foregroundStyle(.secondary)
                .lineLimit(1)
        }
    }

    @ViewBuilder
    private func rowHealthNote(_ seg: PartitionItem) -> some View {
        if let note = seg.healthNote, !note.isEmpty {
            let noteColor: Color = (seg.slotStatus == .existing) ? .secondary : .orange
            Text(note)
                .font(.caption2)
                .foregroundStyle(noteColor)
        }
    }

    private func colorForFilesystem(_ fs: FilesystemKind) -> Color {
        switch fs {
        case .apfs: return .blue
        case .hfsPlus: return .cyan
        case .ntfs: return .indigo
        case .ext3, .ext2, .ext4: return .green
        case .exfat: return .teal
        case .fat32, .efiSystem: return .purple
        case .freeSpace: return .gray
        case .unknown: return .orange
        }
    }
}
