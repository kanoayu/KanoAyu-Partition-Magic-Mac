import SwiftUI

private enum CardState {
    case active
    case disabled
}

struct PartitionActionPanel: View {
    @ObservedObject var vm: DiskManagerViewModel
    let disk: DiskDevice

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text("かんたん操作メニュー")
                    .font(.headline)

                Spacer()

                if let seg = vm.selectedPartition {
                    Text("選択中: \(seg.label) (\(seg.filesystem.rawValue))")
                        .font(.caption.bold())
                        .foregroundStyle(Color.accentColor)
                }
            }

            if !disk.isWritable {
                Label(
                    "このドライブは Mac のシステムまたは作業データを保護するため、変更操作がロックされています（読み取り確認・復元スキャンのみ利用可能）。",
                    systemImage: "lock.shield.fill"
                )
                .font(.callout)
                .foregroundStyle(.red)
                .padding(10)
                .background(Color.red.opacity(0.08))
                .clipShape(RoundedRectangle(cornerRadius: 8))
            }

            LazyVGrid(columns: [GridItem(.adaptive(minimum: 185), spacing: 10)], spacing: 10) {
                actionCard(
                    title: "新規パーティション作成",
                    subtitle: "未割り当て領域に作成",
                    icon: "plus.rectangle.fill",
                    color: .blue,
                    state: (disk.isWritable && vm.selectedPartition?.isUnallocated == true) ? .active : .disabled
                ) {
                    vm.showCreateSheet = true
                }

                actionCard(
                    title: "移動 / サイズ変更",
                    subtitle: "位置の移動や容量を調整",
                    icon: "arrow.left.and.right.square.fill",
                    color: .indigo,
                    state: (disk.isWritable && vm.selectedPartition?.isUnallocated == false) ? .active : .disabled
                ) {
                    vm.showMoveResizeSheet = true
                }

                actionCard(
                    title: "フォーマット",
                    subtitle: "NTFS / EXT3 / APFS 等",
                    icon: "wand.and.stars",
                    color: .teal,
                    state: (disk.isWritable && vm.selectedPartition?.isUnallocated == false) ? .active : .disabled
                ) {
                    vm.showFormatSheet = true
                }

                actionCard(
                    title: "ラベル名を変更",
                    subtitle: "ドライブ名を変更",
                    icon: "tag.fill",
                    color: .cyan,
                    state: (disk.isWritable && vm.selectedPartition?.isUnallocated == false) ? .active : .disabled
                ) {
                    vm.showRenameSheet = true
                }

                actionCard(
                    title: "パーティション削除",
                    subtitle: "領域を未割り当てへ戻す",
                    icon: "trash.fill",
                    color: .red,
                    state: (disk.isWritable && vm.selectedPartition?.isUnallocated == false) ? .active : .disabled
                ) {
                    if let part = vm.selectedPartition {
                        vm.queueDeletePartition(part)
                    }
                }

                actionCard(
                    title: "中身のファイルを閲覧",
                    subtitle: "NTFS / EXT3 / FAT 救出",
                    icon: "folder.fill.badge.gearshape",
                    color: .green,
                    state: (vm.selectedPartition?.filesystem.supportsInAppBrowse == true) ? .active : .disabled
                ) {
                    vm.showFileBrowser = true
                }

                actionCard(
                    title: "紛失パーティション復元",
                    subtitle: "消えたMBR/GPTを自動復旧",
                    icon: "lifepreserver.fill",
                    color: .orange,
                    state: .active
                ) {
                    vm.showRecoveryWizard = true
                }
            }
        }
        .padding(14)
        .background(Color(nsColor: .controlBackgroundColor))
        .clipShape(RoundedRectangle(cornerRadius: 12))
    }

    private func actionCard(
        title: String,
        subtitle: String,
        icon: String,
        color: Color,
        state: CardState,
        action: @escaping () -> Void
    ) -> some View {
        let enabled = (state == .active)
        return Button(action: action) {
            HStack(spacing: 10) {
                Image(systemName: icon)
                    .font(.title2)
                    .foregroundStyle(enabled ? color : .gray)
                    .frame(width: 30)

                VStack(alignment: .leading, spacing: 2) {
                    Text(title)
                        .font(.callout.bold())
                        .foregroundStyle(enabled ? .primary : .secondary)
                    Text(subtitle)
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                }

                Spacer()
            }
            .padding(10)
            .background(enabled ? color.opacity(0.09) : Color.gray.opacity(0.06))
            .clipShape(RoundedRectangle(cornerRadius: 10))
            .overlay(
                RoundedRectangle(cornerRadius: 10)
                    .strokeBorder(enabled ? color.opacity(0.30) : Color.gray.opacity(0.15), lineWidth: 1)
            )
        }
        .buttonStyle(.plain)
        .disabled(!enabled)
    }
}
