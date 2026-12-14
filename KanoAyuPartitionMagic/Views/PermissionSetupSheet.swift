import SwiftUI

struct PermissionSetupSheet: View {
    @Environment(\.dismiss) private var dismiss
    @ObservedObject private var permManager = DiskPermissionManager.shared
    @ObservedObject private var touchIdManager = TouchIdHelperManager.shared

    @State private var isBusy = false
    @State private var feedbackMessage: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 18) {
            headerSection

            Divider()

            fullDiskAccessCard

            touchIdHelperCard

            if let msg = feedbackMessage {
                Text(msg)
                    .font(.callout)
                    .foregroundStyle(.secondary)
            }

            HStack {
                Spacer()
                Button("閉じる") {
                    dismiss()
                }
                .buttonStyle(.borderedProminent)
            }
        }
        .padding(22)
        .frame(width: 610)
        .task {
            permManager.refreshPermissions()
            await touchIdManager.refreshHelperState()
        }
    }

    private var headerSection: some View {
        HStack(spacing: 12) {
            Image(systemName: "lock.shield.fill")
                .font(.system(size: 32))
                .foregroundStyle(.blue)

            VStack(alignment: .leading, spacing: 2) {
                Text("アクセス権限・Touch ID セットアップ")
                    .font(.title2.bold())
                Text("外付けHDD/SSDの復元スキャン・ファイル救出・パーティション変更を安全かつスムーズに行うための設定です。")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
        }
    }

    private var fullDiskAccessCard: some View {
        GroupBox {
            VStack(alignment: .leading, spacing: 10) {
                HStack {
                    Label("1. フルディスクアクセス (生ディスク読み書きに必須)", systemImage: "externaldrive.badge.checkmark")
                        .font(.headline)

                    Spacer()

                    statusBadge(
                        text: permManager.hasFullDiskAccess ? "許可済み" : "未設定",
                        color: permManager.hasFullDiskAccess ? .green : .orange
                    )
                }

                Text("macOS のセキュリティ保護により、未許可のアプリは /dev/rdiskX への直接アクセスが EPERM で拒否されます。\n1) 「システム設定を開く」を押す → 2) 「KanoAyu Partition Magic」をオンにする（既にある場合は一度オフ→オン、なければ「Finderで表示」からドラッグ＆ドロップ）。")
                    .font(.caption)
                    .foregroundStyle(.secondary)

                HStack(spacing: 10) {
                    Button {
                        permManager.openFullDiskSettings()
                    } label: {
                        Label("システム設定を開く", systemImage: "gearshape.fill")
                    }
                    .buttonStyle(.borderedProminent)

                    Button("Finderでアプリを表示") {
                        permManager.revealAppInFinder()
                    }
                    .buttonStyle(.bordered)

                    Button("状態を再確認") {
                        permManager.refreshPermissions()
                    }
                    .buttonStyle(.bordered)
                }
            }
            .padding(6)
        }
    }

    private var touchIdHelperCard: some View {
        GroupBox {
            VStack(alignment: .leading, spacing: 10) {
                HStack {
                    Label("2. Touch ID 特権ヘルパー (パスワード入力を省略)", systemImage: "touchid")
                        .font(.headline)

                    Spacer()

                    statusBadge(
                        text: touchIdStatusText,
                        color: touchIdManager.installState == .installed ? .green : .secondary
                    )
                }

                Text("初回のみ管理者パスワードで専用ヘルパーを登録すると、以降は復元スキャン・ファイル救出・変更の適用まで Touch ID の指紋認証だけで実行でき、macOS の権限判定も安定します。")
                    .font(.caption)
                    .foregroundStyle(.secondary)

                HStack(spacing: 10) {
                    if touchIdManager.installState == .installed {
                        Button("Touch ID ヘルパーを解除") {
                            Task { await runUninstall() }
                        }
                        .buttonStyle(.bordered)
                        .disabled(isBusy)
                    } else {
                        Button {
                            Task { await runInstall() }
                        } label: {
                            Label(
                                touchIdManager.installState == .outdated ? "Touch ID ヘルパーを更新" : "Touch ID を有効化する",
                                systemImage: "touchid"
                            )
                        }
                        .buttonStyle(.borderedProminent)
                        .tint(.teal)
                        .disabled(isBusy)
                    }
                }
            }
            .padding(6)
        }
    }

    private var touchIdStatusText: String {
        switch touchIdManager.installState {
        case .installed: return "Touch ID 有効"
        case .outdated: return "更新が必要"
        case .missing: return "未セットアップ"
        }
    }

    private func statusBadge(text: String, color: Color) -> some View {
        Text(text)
            .font(.caption.bold())
            .padding(.horizontal, 9)
            .padding(.vertical, 3)
            .background(color.opacity(0.16))
            .foregroundStyle(color)
            .clipShape(Capsule())
    }

    private func runInstall() async {
        isBusy = true
        feedbackMessage = nil

        do {
            try await touchIdManager.installHelper()
            feedbackMessage = "Touch ID 特権ヘルパーを有効化しました！以降は Touch ID で操作できます。"
        } catch {
            feedbackMessage = "セットアップ失敗: \(error.localizedDescription)"
        }

        isBusy = false
    }

    private func runUninstall() async {
        isBusy = true
        feedbackMessage = nil

        do {
            try await touchIdManager.uninstallHelper()
            feedbackMessage = "Touch ID ヘルパーを解除しました。"
        } catch {
            feedbackMessage = "解除エラー: \(error.localizedDescription)"
        }

        isBusy = false
    }
}
