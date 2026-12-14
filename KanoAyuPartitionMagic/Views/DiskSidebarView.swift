import SwiftUI

struct DiskSidebarView: View {
    @ObservedObject var vm: DiskManagerViewModel

    var body: some View {
        VStack(spacing: 0) {
            List(selection: $vm.selectedDiskId) {
                Section("接続中のドライブ・仮想ディスク") {
                    ForEach(vm.disks) { disk in
                        diskRow(disk)
                            .tag(disk.id)
                    }
                }

                if vm.hasPendingChanges {
                    Section("適用待ちキュー (\(vm.pendingOperations.count)件)") {
                        ForEach(vm.pendingOperations) { op in
                            HStack(spacing: 8) {
                                Image(systemName: "clock.arrow.circlepath")
                                    .foregroundStyle(.orange)
                                VStack(alignment: .leading, spacing: 2) {
                                    Text(op.kind.rawValue)
                                        .font(.caption.bold())
                                    Text(op.summaryText)
                                        .font(.caption2)
                                        .foregroundStyle(.secondary)
                                        .lineLimit(2)
                                }
                            }
                            .padding(.vertical, 2)
                        }
                    }
                }
            }
            .listStyle(.sidebar)

            Divider()

            VStack(spacing: 8) {
                Button {
                    vm.showTestLabSheet = true
                } label: {
                    Label("テスト用仮想ディスクを作成", systemImage: "plus.square.on.square")
                        .frame(maxWidth: .infinity)
                }
                .buttonStyle(.bordered)

                if vm.hasPendingChanges {
                    HStack(spacing: 8) {
                        Button("すべて破棄") {
                            vm.clearPendingOperations()
                        }
                        .buttonStyle(.bordered)

                        Button("適用する") {
                            vm.showApplyConfirm = true
                        }
                        .buttonStyle(.borderedProminent)
                        .tint(.orange)
                        .frame(maxWidth: .infinity)
                    }
                }
            }
            .padding(12)
        }
    }

    private func diskRow(_ disk: DiskDevice) -> some View {
        HStack(spacing: 10) {
            Image(systemName: diskIconName(disk))
                .font(.title3)
                .foregroundStyle(disk.isWritable ? Color.accentColor : Color.secondary)

            VStack(alignment: .leading, spacing: 2) {
                Text(disk.mediaName)
                    .font(.callout.bold())
                    .lineLimit(1)

                HStack(spacing: 6) {
                    Text(ByteFormatter.format(disk.totalSizeBytes))
                    Text("•")
                    Text(disk.tableScheme.rawValue)
                    if !disk.isWritable {
                        Text("🔒保護")
                            .foregroundStyle(.red)
                    }
                }
                .font(.caption2)
                .foregroundStyle(.secondary)
            }
        }
        .padding(.vertical, 3)
    }

    private func diskIconName(_ disk: DiskDevice) -> String {
        if disk.targetKind == .diskImage { return "doc.circle.fill" }
        return disk.isWritable ? "externaldrive.fill" : "internaldrive.fill"
    }
}
