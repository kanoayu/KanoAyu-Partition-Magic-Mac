import SwiftUI

struct ApplyConfirmSheet: View {
    @Environment(\.dismiss) private var dismiss
    @ObservedObject var vm: DiskManagerViewModel

    @State private var saveBackup = true
    @State private var confirmedRisk = false

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            HStack(spacing: 10) {
                Image(systemName: "exclamationmark.shield.fill")
                    .font(.title)
                    .foregroundStyle(.orange)

                VStack(alignment: .leading, spacing: 2) {
                    Text("保留中の操作をディスクへ適用します")
                        .font(.title2.bold())
                    Text("以下の順番で実際のディスク書き込みを実行します。実行前に内容をよくご確認ください。")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
            }

            List(vm.pendingOperations) { op in
                HStack(spacing: 8) {
                    Image(systemName: "arrow.right.circle.fill")
                        .foregroundStyle(.orange)
                    VStack(alignment: .leading, spacing: 2) {
                        Text(op.kind.rawValue)
                            .font(.callout.bold())
                        Text(op.summaryText)
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }
                }
            }
            .listStyle(.bordered)
            .frame(height: 170)

            Toggle("適用前に現在のパーティションテーブルを自動バックアップする (.kapm-ptbackup)", isOn: $saveBackup)
            Toggle("上記の変更内容を確認し、ディスクへの書き込みを許可します", isOn: $confirmedRisk)

            if !vm.executionLogs.isEmpty {
                GroupBox("実行ログ") {
                    ScrollView {
                        VStack(alignment: .leading, spacing: 4) {
                            ForEach(vm.executionLogs) { entry in
                                Text(entry.message)
                                    .font(.caption.monospaced())
                                    .foregroundStyle(entry.level == .error ? .red : .primary)
                                    .frame(maxWidth: .infinity, alignment: .leading)
                            }
                        }
                    }
                    .frame(height: 100)
                }
            }

            HStack {
                Spacer()

                Button("キャンセル") {
                    dismiss()
                }
                .disabled(vm.isApplying)

                Button(vm.isApplying ? "適用中..." : "今すぐディスクへ適用") {
                    Task {
                        let opt: BackupOption = saveBackup ? .saveBeforeApply : .skipBackup
                        await vm.applyAllPending(backupOption: opt, backupUrl: nil)
                        if vm.bannerError == nil && !vm.hasPendingChanges {
                            dismiss()
                        }
                    }
                }
                .buttonStyle(.borderedProminent)
                .tint(.orange)
                .disabled(!confirmedRisk || vm.isApplying || vm.pendingOperations.isEmpty)
            }
        }
        .padding(20)
        .frame(width: 600)
    }
}
