import SwiftUI

struct RecoveryWizardView: View {
    @Environment(\.dismiss) private var dismiss
    @ObservedObject var vm: DiskManagerViewModel
    let disk: DiskDevice

    @State private var step = 1
    @State private var scanDepth: ScanDepth = .quick
    @State private var targetScheme: TableScheme = .gpt
    @State private var isScanning = false
    @State private var progress = ScanProgressInfo(fractionCompleted: 0, scannedBytes: 0, totalBytes: 1, foundCount: 0, statusText: "スキャン待機中")
    @State private var candidates: [RecoveredCandidate] = []
    @State private var scanError: String?
    @State private var previewCandidate: RecoveredCandidate?
    @State private var browsingCandidate: RecoveredCandidate?
    @State private var showPermissionSetup = false
    @State private var scanTask: Task<Void, Never>?
    @ObservedObject private var permManager = DiskPermissionManager.shared
    @ObservedObject private var touchIdManager = TouchIdHelperManager.shared

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            wizardHeader

            Divider()

            if step == 1 {
                stepOneSetup
            } else if step == 2 {
                stepTwoScanning
            } else {
                stepThreeReview
            }

            Divider()

            wizardFooter
        }
        .padding(20)
        .frame(width: 780, height: 560)
        .onDisappear {
            scanTask?.cancel()
        }
        .sheet(item: $browsingCandidate) { cand in
            let tempPart = PartitionItem(
                id: "rec-browse-\(cand.id.uuidString)",
                bsdSliceId: nil,
                label: cand.label,
                filesystem: cand.filesystem,
                startOffsetBytes: cand.startOffsetBytes,
                sizeBytes: cand.sizeBytes,
                usedBytes: nil,
                mountPoint: nil,
                typeGuid: cand.typeGuid,
                partGuid: UUID().uuidString.uppercased(),
                mbrTypeCode: cand.mbrTypeCode,
                isBootableFlag: false,
                slotStatus: .pendingRecover,
                healthNote: cand.note
            )
            FileBrowserSheet(disk: disk, partition: tempPart)
        }
        .sheet(isPresented: $showPermissionSetup) {
            PermissionSetupSheet()
        }
    }

    private var wizardHeader: some View {
        HStack {
            Image(systemName: "lifepreserver.fill")
                .font(.title)
                .foregroundStyle(.orange)

            VStack(alignment: .leading, spacing: 2) {
                Text("かんたんパーティション復元ウィザード")
                    .font(.title2.bold())
                Text("パーティション情報が消えてしまった Windows (MBR/GPT) や Linux / Mac ドライブから中身を探し出します")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }

            Spacer()

            Text("ステップ \(step) / 3")
                .font(.caption.bold())
                .padding(.horizontal, 10)
                .padding(.vertical, 4)
                .background(Color.orange.opacity(0.15))
                .clipShape(Capsule())
        }
    }

    private var stepOneSetup: some View {
        VStack(alignment: .leading, spacing: 16) {
            GroupBox("1. 復元対象のドライブ") {
                HStack {
                    VStack(alignment: .leading, spacing: 4) {
                        Text(disk.displayName)
                            .font(.headline)
                        Text("容量: \(ByteFormatter.format(disk.totalSizeBytes)) • 現在の状態: \(disk.tableScheme.rawValue)")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }
                    Spacer()
                }
                .padding(8)
            }

            GroupBox("2. スキャン方法を選択 (初心者の方は「クイックスキャン」がおすすめ)") {
                VStack(alignment: .leading, spacing: 10) {
                    Picker("スキャン深度", selection: $scanDepth) {
                        ForEach(ScanDepth.allCases) { mode in
                            Text(mode.rawValue).tag(mode)
                        }
                    }
                    .pickerStyle(.radioGroup)

                    Text("• クイックスキャン: バックアップGPTや標準境界、NTFSバックアップブートセクタを高速に探します。\n• ディープスキャン: 先頭ブートセクタが壊れている場合でも、ディスク全体から破損前の痕跡を精密に検索します。")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
                .padding(8)
            }

            if disk.targetKind == .physicalDisk {
                GroupBox("3. 権限＆Touch ID 状態") {
                    HStack(spacing: 12) {
                        Label(
                            permManager.hasFullDiskAccess ? "フルディスクアクセス: 許可済み" : "フルディスクアクセス: 未許可 (要設定)",
                            systemImage: permManager.hasFullDiskAccess ? "checkmark.seal.fill" : "exclamationmark.triangle.fill"
                        )
                        .font(.caption.bold())
                        .foregroundStyle(permManager.hasFullDiskAccess ? .green : .orange)

                        Label(
                            touchIdManager.installState == .installed ? "Touch ID: 有効" : "Touch ID: 未設定",
                            systemImage: "touchid"
                        )
                        .font(.caption.bold())
                        .foregroundStyle(touchIdManager.installState == .installed ? .green : .secondary)

                        Spacer()

                        Button("権限・Touch IDを設定...") {
                            showPermissionSetup = true
                        }
                        .buttonStyle(.bordered)
                        .controlSize(.small)
                    }
                    .padding(6)
                }
            }

            Spacer()
        }
    }

    private var stepTwoScanning: some View {
        VStack(alignment: .leading, spacing: 16) {
            Text(progress.statusText)
                .font(.headline)

            ProgressView(value: progress.fractionCompleted)
                .progressViewStyle(.linear)

            HStack {
                Text("検出されたパーティション候補: \(progress.foundCount) 個")
                    .font(.callout.bold())
                Spacer()
                Text("\(Int(progress.fractionCompleted * 100))%")
                    .font(.callout.monospacedDigit())
            }

            if let err = scanError {
                Label(err, systemImage: "exclamationmark.triangle.fill")
                    .foregroundStyle(.red)
                    .font(.callout)

                HStack(spacing: 10) {
                    if err.contains("[TCC_FDA_REQUIRED]") || !permManager.hasFullDiskAccess {
                        Button {
                            showPermissionSetup = true
                        } label: {
                            Label("フルディスクアクセス・Touch ID を設定する...", systemImage: "lock.shield.fill")
                        }
                        .buttonStyle(.borderedProminent)
                        .tint(.orange)
                    }

                    Button("設定に戻る / 再試行") {
                        step = 1
                        scanError = nil
                    }
                    .buttonStyle(.bordered)
                }
            }

            Spacer()
        }
        .padding(.top, 20)
    }

    private var stepThreeReview: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text("見つかったパーティション候補 (重複しない最適な組み合わせを自動選択済み)")
                    .font(.headline)

                Spacer()

                Picker("復元後のテーブル形式", selection: $targetScheme) {
                    Text("GPT (Windows 10/11・Mac推奨)").tag(TableScheme.gpt)
                    Text("MBR (旧Windows向け・最大4区画)").tag(TableScheme.mbr)
                }
                .frame(width: 300)
            }

            if candidates.isEmpty {
                ContentUnavailableView(
                    "復元可能なパーティションが見つかりませんでした",
                    systemImage: "magnifyingglass",
                    description: Text("「ディープスキャン」をお試しください。")
                )
            } else {
                List {
                    ForEach($candidates) { $cand in
                        candidateRow($cand)
                    }
                }
                .listStyle(.bordered)
            }

            if let preview = previewCandidate {
                GroupBox("「\(preview.label)」の中身プレビュー (\(preview.previewFiles.count)件)") {
                    if preview.previewFiles.isEmpty {
                        Text("ルートディレクトリにファイルがないか、プレビュー未対応の形式です。")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                            .padding(6)
                    } else {
                        ScrollView(.horizontal) {
                            HStack(spacing: 12) {
                                ForEach(preview.previewFiles) { file in
                                    Label(file.name, systemImage: file.isDirectory ? "folder.fill" : "doc.fill")
                                        .font(.caption)
                                        .padding(6)
                                        .background(Color.secondary.opacity(0.1))
                                        .clipShape(RoundedRectangle(cornerRadius: 6))
                                }
                            }
                        }
                        .padding(4)
                    }
                }
            }
        }
    }

    private func candidateRow(_ cand: Binding<RecoveredCandidate>) -> some View {
        let item = cand.wrappedValue
        return HStack(spacing: 12) {
            Toggle("", isOn: cand.isSelected)
                .labelsHidden()

            VStack(alignment: .leading, spacing: 3) {
                HStack(spacing: 8) {
                    Text(item.label)
                        .font(.callout.bold())
                    Text(item.filesystem.rawValue)
                        .font(.caption2.bold())
                        .padding(.horizontal, 6)
                        .padding(.vertical, 2)
                        .background(Color.accentColor.opacity(0.15))
                        .clipShape(Capsule())
                    Text(item.confidence.badgeText)
                        .font(.caption2)
                        .foregroundStyle(.green)
                }

                Text("開始位置: \(ByteFormatter.format(item.startOffsetBytes)) • サイズ: \(ByteFormatter.format(item.sizeBytes)) • \(item.note)")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }

            Spacer()

            HStack(spacing: 6) {
                Button("中身を確認") {
                    previewCandidate = item
                }
                .buttonStyle(.bordered)
                .controlSize(.small)

                if item.filesystem.supportsInAppBrowse {
                    Button("ファイル救出...") {
                        browsingCandidate = item
                    }
                    .buttonStyle(.bordered)
                    .controlSize(.small)
                }
            }
        }
        .padding(.vertical, 4)
    }

    private var wizardFooter: some View {
        HStack {
            if step == 3 {
                Button("やり直す") {
                    step = 1
                }
            }

            Spacer()

            Button("キャンセル") {
                scanTask?.cancel()
                dismiss()
            }

            if step == 1 {
                Button("スキャン開始") {
                    startScan()
                }
                .buttonStyle(.borderedProminent)
                .tint(.orange)
            } else if step == 3 {
                Button("復元プランを保留キューへ追加") {
                    vm.queueRecovery(disk: disk, candidates: candidates, scheme: targetScheme)
                    dismiss()
                }
                .buttonStyle(.borderedProminent)
                .tint(.orange)
                .disabled(!disk.isWritable || !candidates.contains(where: \.isSelected))
            }
        }
    }

    private func startScan() {
        step = 2
        isScanning = true
        scanError = nil
        progress = ScanProgressInfo(
            fractionCompleted: 0.01,
            scannedBytes: 0,
            totalBytes: disk.totalSizeBytes,
            foundCount: 0,
            statusText: disk.targetKind == .physicalDisk
                ? "管理者認証（Touch ID / パスワード）の確認後、スキャンを開始します..."
                : "スキャンを開始しています..."
        )

        let targetDisk = disk
        let depth = scanDepth

        scanTask = Task {
            do {
                let found = try await PrivilegedHelperService.scanDisk(disk: targetDisk, depth: depth) { info in
                    Task { @MainActor in
                        progress = info
                    }
                }

                await MainActor.run {
                    candidates = found
                    previewCandidate = found.first
                    isScanning = false
                    step = 3
                }
            } catch {
                await MainActor.run {
                    scanError = error.localizedDescription
                    isScanning = false
                }
            }
        }
    }
}
