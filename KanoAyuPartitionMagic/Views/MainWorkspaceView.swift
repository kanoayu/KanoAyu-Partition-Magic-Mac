import SwiftUI

private enum AlertKind {
    case info
    case error
}

struct MainWorkspaceView: View {
    @ObservedObject var vm: DiskManagerViewModel
    @ObservedObject private var permManager = DiskPermissionManager.shared
    @ObservedObject private var touchIdManager = TouchIdHelperManager.shared
    @State private var showPermissionSheet = false

    var body: some View {
        NavigationSplitView {
            DiskSidebarView(vm: vm)
                .navigationSplitViewColumnWidth(min: 280, ideal: 310, max: 360)
        } detail: {
            detailContent
        }
        .toolbar {
            ToolbarItemGroup(placement: .primaryAction) {
                Button {
                    Task { await vm.refreshAllDisks() }
                } label: {
                    Label("再スキャン", systemImage: "arrow.clockwise")
                }

                Button {
                    vm.openImageFile()
                } label: {
                    Label("仮想ディスクを開く", systemImage: "doc.badge.plus")
                }

                Button {
                    vm.showRecoveryWizard = true
                } label: {
                    Label("パーティション復元", systemImage: "lifepreserver.fill")
                }
                .disabled(vm.selectedDisk == nil)

                Button {
                    showPermissionSheet = true
                } label: {
                    Label(
                        touchIdManager.installState == .installed ? "Touch ID 有効" : "権限・Touch ID",
                        systemImage: touchIdManager.installState == .installed ? "touchid" : "lock.shield"
                    )
                }

                Divider()

                Button {
                    vm.undoLastOperation()
                } label: {
                    Label("1つ戻す", systemImage: "arrow.uturn.backward")
                }
                .disabled(!vm.hasPendingChanges)

                Button {
                    vm.showApplyConfirm = true
                } label: {
                    Label("適用 (\(vm.pendingOperations.count))", systemImage: "checkmark.seal.fill")
                }
                .buttonStyle(.borderedProminent)
                .tint(vm.hasPendingChanges ? .orange : .gray)
                .disabled(!vm.hasPendingChanges || vm.isApplying)
            }
        }
        .sheet(isPresented: $vm.showCreateSheet) {
            if let seg = vm.selectedPartition, seg.isUnallocated {
                CreatePartitionSheet(vm: vm, gap: seg)
            }
        }
        .sheet(isPresented: $vm.showMoveResizeSheet) {
            if let disk = vm.selectedDisk, let seg = vm.selectedPartition, !seg.isUnallocated {
                MoveResizeSheet(vm: vm, disk: disk, partition: seg)
            }
        }
        .sheet(isPresented: $vm.showFormatSheet) {
            if let seg = vm.selectedPartition, !seg.isUnallocated {
                FormatPartitionSheet(vm: vm, partition: seg)
            }
        }
        .sheet(isPresented: $vm.showRenameSheet) {
            if let seg = vm.selectedPartition, !seg.isUnallocated {
                RenameLabelSheet(vm: vm, partition: seg)
            }
        }
        .sheet(isPresented: $vm.showRecoveryWizard) {
            if let disk = vm.selectedDisk {
                RecoveryWizardView(vm: vm, disk: disk)
            }
        }
        .sheet(isPresented: $vm.showFileBrowser) {
            if let disk = vm.selectedDisk, let seg = vm.selectedPartition {
                FileBrowserSheet(disk: disk, partition: seg)
            }
        }
        .sheet(isPresented: $vm.showApplyConfirm) {
            ApplyConfirmSheet(vm: vm)
        }
        .sheet(isPresented: $vm.showTestLabSheet) {
            TestLabSheet(vm: vm)
        }
        .sheet(isPresented: $showPermissionSheet) {
            PermissionSetupSheet()
        }
    }

    @ViewBuilder
    private var detailContent: some View {
        VStack(spacing: 14) {
            safetyTopBanner

            if !permManager.hasFullDiskAccess {
                permissionWarningBanner
            }

            if let err = vm.bannerError {
                alertStrip(text: err, kind: .error) {
                    vm.bannerError = nil
                }
            } else if let info = vm.bannerInfo {
                alertStrip(text: info, kind: .info) {
                    vm.bannerInfo = nil
                }
            }

            if let disk = vm.selectedDisk {
                diskHeaderCard(disk)

                PartitionBarView(
                    disk: disk,
                    segments: vm.selectedProjectedSegments,
                    selectedId: $vm.selectedPartitionId
                )

                PartitionActionPanel(vm: vm, disk: disk)
            } else {
                ContentUnavailableView(
                    "ディスクが選択されていません",
                    systemImage: "externaldrive.badge.questionmark",
                    description: Text("左のリストから外付けHDD/SSDまたはテスト用仮想ディスクを選択してください。")
                )
            }

            Spacer(minLength: 0)
        }
        .padding(18)
        .background(Color(nsColor: .windowBackgroundColor))
    }

    private var safetyTopBanner: some View {
        HStack(spacing: 10) {
            Image(systemName: "shield.lefthalf.filled")
                .font(.title3)
                .foregroundStyle(.blue)

            VStack(alignment: .leading, spacing: 2) {
                Text("安全設計: 変更は保留キューに蓄積され、「適用」を押すまで実ディスクには書き込まれません")
                    .font(.headline)
                Text("操作を間違えても「1つ戻す」または「すべて破棄」で元に戻せます。Mac内蔵ドライブは誤操作防止のため保護されています。")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }

            Spacer()

            if vm.hasPendingChanges {
                Text("保留中の操作: \(vm.pendingOperations.count)件")
                    .font(.caption.bold())
                    .padding(.horizontal, 10)
                    .padding(.vertical, 5)
                    .background(Color.orange.opacity(0.18))
                    .foregroundStyle(.orange)
                    .clipShape(Capsule())
            }
        }
        .padding(12)
        .background(Color.blue.opacity(0.08))
        .clipShape(RoundedRectangle(cornerRadius: 12))
    }

    private var permissionWarningBanner: some View {
        HStack(spacing: 10) {
            Image(systemName: "exclamationmark.lock.fill")
                .font(.title3)
                .foregroundStyle(.orange)

            VStack(alignment: .leading, spacing: 2) {
                Text("外付けHDD/SSDの復元スキャンやファイル救出には「フルディスクアクセス」が必要です")
                    .font(.callout.bold())
                Text("macOS の制限により、未許可のまま物理ドライブ (/dev/rdiskX) へアクセスすると「アクセス権限不足」になります。右のボタンから設定と Touch ID 登録を行ってください。")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }

            Spacer()

            Button("設定＆Touch IDを有効化...") {
                showPermissionSheet = true
            }
            .buttonStyle(.borderedProminent)
            .tint(.orange)
        }
        .padding(12)
        .background(Color.orange.opacity(0.12))
        .clipShape(RoundedRectangle(cornerRadius: 12))
    }

    private func diskHeaderCard(_ disk: DiskDevice) -> some View {
        HStack(spacing: 14) {
            Image(systemName: disk.targetKind == .diskImage ? "doc.zipper" : "externaldrive.fill")
                .font(.system(size: 30))
                .foregroundStyle(disk.isWritable ? Color.accentColor : Color.secondary)

            VStack(alignment: .leading, spacing: 4) {
                HStack(spacing: 8) {
                    Text(disk.displayName)
                        .font(.title3.bold())

                    badge(disk.tableScheme.rawValue, color: disk.tableScheme == .corruptedGpt ? .red : .indigo)

                    if !disk.isWritable {
                        badge("システム保護ロック", color: .red)
                    } else if disk.targetKind == .diskImage {
                        badge("仮想ディスク", color: .teal)
                    }
                }

                Text("合計容量: \(ByteFormatter.format(disk.totalSizeBytes)) • セクタ: \(disk.logicalBlockSize)B • 接続: \(disk.busProtocol)")
                    .font(.caption)
                    .foregroundStyle(.secondary)

                if let diag = disk.diagnosticMessage {
                    Text(diag)
                        .font(.caption.bold())
                        .foregroundStyle(.orange)
                }
            }

            Spacer()

            if disk.isWritable {
                Menu {
                    Button("パーティションテーブルをバックアップ (.kapm-ptbackup)") {
                        vm.backupTableNow()
                    }

                    Divider()

                    Button("GPT 形式で初期化 (最新 Win / Mac 向け)") {
                        vm.queueInitTable(scheme: .gpt)
                    }

                    Button("MBR 形式で初期化 (旧 Windows / USB 向け)") {
                        vm.queueInitTable(scheme: .mbr)
                    }

                    if disk.canCorruptInTestLab {
                        Divider()
                        Button("障害テスト: 仮想ディスクのパーティション情報を破損させる...") {
                            vm.showTestLabSheet = true
                        }
                    }
                } label: {
                    Label("ドライブ操作", systemImage: "gearshape.2")
                }
            }
        }
        .padding(14)
        .background(Color(nsColor: .controlBackgroundColor))
        .clipShape(RoundedRectangle(cornerRadius: 12))
    }

    private func badge(_ title: String, color: Color) -> some View {
        Text(title)
            .font(.caption2.bold())
            .padding(.horizontal, 8)
            .padding(.vertical, 3)
            .background(color.opacity(0.16))
            .foregroundStyle(color)
            .clipShape(Capsule())
    }

    private func alertStrip(text: String, kind: AlertKind, onClose: @escaping () -> Void) -> some View {
        let isError = (kind == .error)
        return HStack {
            Image(systemName: isError ? "exclamationmark.triangle.fill" : "checkmark.circle.fill")
                .foregroundStyle(isError ? .red : .green)
            Text(text)
                .font(.callout)
            Spacer()
            Button("閉じる", action: onClose)
                .buttonStyle(.borderless)
        }
        .padding(10)
        .background((isError ? Color.red : Color.green).opacity(0.12))
        .clipShape(RoundedRectangle(cornerRadius: 10))
    }
}
