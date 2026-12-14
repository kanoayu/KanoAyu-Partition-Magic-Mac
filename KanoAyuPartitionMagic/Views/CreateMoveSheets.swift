import SwiftUI

struct CreatePartitionSheet: View {
    @Environment(\.dismiss) private var dismiss
    @ObservedObject var vm: DiskManagerViewModel
    let gap: PartitionItem

    @State private var label: String = "NewVolume"
    @State private var filesystem: FilesystemKind = .ntfs
    @State private var sizeRatio: Double = 1.0

    private var minBytes: UInt64 { 16 * 1024 * 1024 }

    private var selectedSizeBytes: UInt64 {
        let raw = UInt64(Double(gap.sizeBytes) * sizeRatio)
        let aligned = ByteFormatter.alignDown(raw, to: 1024 * 1024)
        return max(min(gap.sizeBytes, minBytes), min(gap.sizeBytes, aligned))
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            Text("新規パーティションを作成")
                .font(.title2.bold())

            Text("空き領域 (\(ByteFormatter.format(gap.sizeBytes))) の中に新しいドライブを作成します。決定後は保留キューに入ります。")
                .font(.callout)
                .foregroundStyle(.secondary)

            Form {
                TextField("ボリューム名 (ラベル)", text: $label)

                Picker("ファイルシステム", selection: $filesystem) {
                    ForEach(FilesystemKind.creatableOptions) { fs in
                        Text(fs.displayName).tag(fs)
                    }
                }

                VStack(alignment: .leading, spacing: 6) {
                    HStack {
                        Text("作成サイズ")
                        Spacer()
                        Text(ByteFormatter.format(selectedSizeBytes))
                            .bold()
                    }
                    Slider(value: $sizeRatio, in: 0.1...1.0)
                }
            }
            .formStyle(.grouped)

            HStack {
                Spacer()
                Button("キャンセル") { dismiss() }
                Button("保留キューへ追加") {
                    vm.queueCreatePartition(
                        in: gap,
                        label: label,
                        filesystem: filesystem,
                        startOffsetBytes: gap.startOffsetBytes,
                        sizeBytes: selectedSizeBytes
                    )
                    dismiss()
                }
                .buttonStyle(.borderedProminent)
            }
        }
        .padding(20)
        .frame(width: 480)
    }
}

struct FormatPartitionSheet: View {
    @Environment(\.dismiss) private var dismiss
    @ObservedObject var vm: DiskManagerViewModel
    let partition: PartitionItem

    @State private var label: String
    @State private var filesystem: FilesystemKind

    init(vm: DiskManagerViewModel, partition: PartitionItem) {
        self.vm = vm
        self.partition = partition
        _label = State(initialValue: partition.label)
        _filesystem = State(initialValue: partition.filesystem.formattableKinds ? partition.filesystem : .ntfs)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            Text("パーティションをフォーマット")
                .font(.title2.bold())

            Text("「\(partition.label)」(\(ByteFormatter.format(partition.sizeBytes))) を初期化します。NTFS / EXT3 はアプリ内蔵エンジンで直接構築します。")
                .font(.callout)
                .foregroundStyle(.secondary)

            Form {
                TextField("新しいラベル名", text: $label)

                Picker("フォーマット形式", selection: $filesystem) {
                    ForEach(FilesystemKind.creatableOptions) { fs in
                        Text(fs.displayName).tag(fs)
                    }
                }
            }
            .formStyle(.grouped)

            HStack {
                Spacer()
                Button("キャンセル") { dismiss() }
                Button("保留キューへ追加") {
                    vm.queueFormatPartition(partition, fs: filesystem, label: label)
                    dismiss()
                }
                .buttonStyle(.borderedProminent)
            }
        }
        .padding(20)
        .frame(width: 480)
    }
}

struct RenameLabelSheet: View {
    @Environment(\.dismiss) private var dismiss
    @ObservedObject var vm: DiskManagerViewModel
    let partition: PartitionItem

    @State private var newLabel: String

    init(vm: DiskManagerViewModel, partition: PartitionItem) {
        self.vm = vm
        self.partition = partition
        _newLabel = State(initialValue: partition.label)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            Text("ボリュームラベルの変更")
                .font(.title2.bold())

            TextField("新しいラベル名", text: $newLabel)
                .textFieldStyle(.roundedBorder)

            HStack {
                Spacer()
                Button("キャンセル") { dismiss() }
                Button("保留キューへ追加") {
                    vm.queueRenameLabel(partition, newLabel: newLabel)
                    dismiss()
                }
                .buttonStyle(.borderedProminent)
                .disabled(newLabel.trimmingCharacters(in: .whitespaces).isEmpty)
            }
        }
        .padding(20)
        .frame(width: 420)
    }
}

struct MoveResizeSheet: View {
    @Environment(\.dismiss) private var dismiss
    @ObservedObject var vm: DiskManagerViewModel
    let disk: DiskDevice
    let partition: PartitionItem

    @State private var startMiB: Double
    @State private var sizeMiB: Double

    private let minWindowStart: UInt64
    private let maxWindowEnd: UInt64

    init(vm: DiskManagerViewModel, disk: DiskDevice, partition: PartitionItem) {
        self.vm = vm
        self.disk = disk
        self.partition = partition

        let segments = vm.projectedSegments(for: disk)
        let idx = segments.firstIndex(where: { $0.id == partition.id }) ?? 0
        let leftFree = (idx > 0 && segments[idx - 1].isUnallocated) ? segments[idx - 1].startOffsetBytes : partition.startOffsetBytes
        let rightFree = (idx + 1 < segments.count && segments[idx + 1].isUnallocated) ? segments[idx + 1].endOffsetBytes : partition.endOffsetBytes

        self.minWindowStart = leftFree
        self.maxWindowEnd = rightFree
        _startMiB = State(initialValue: Double(partition.startOffsetBytes) / 1_048_576.0)
        _sizeMiB = State(initialValue: Double(partition.sizeBytes) / 1_048_576.0)
    }

    private var minMiB: Double { Double(minWindowStart) / 1_048_576.0 }
    private var maxEndMiB: Double { Double(maxWindowEnd) / 1_048_576.0 }
    private var maxStartMiB: Double { max(minMiB, maxEndMiB - sizeMiB) }
    private var maxSizeMiB: Double { max(16.0, maxEndMiB - startMiB) }

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            Text("パーティションの移動 / サイズ変更")
                .font(.title2.bold())

            Text("隣接する未割り当て領域を使って、データを保持したまま位置移動（前詰め/後ろ詰め）や容量調整を行えます。")
                .font(.callout)
                .foregroundStyle(.secondary)

            VStack(alignment: .leading, spacing: 12) {
                VStack(alignment: .leading, spacing: 4) {
                    HStack {
                        Text("開始位置 (移動)")
                        Spacer()
                        Text("\(Int(startMiB)) MiB")
                            .bold()
                    }
                    Slider(
                        value: $startMiB,
                        in: minMiB...max(minMiB + 0.01, maxStartMiB)
                    )
                    .disabled(maxStartMiB <= minMiB)
                }

                VStack(alignment: .leading, spacing: 4) {
                    HStack {
                        Text("パーティションサイズ")
                        Spacer()
                        Text("\(Int(sizeMiB)) MiB")
                            .bold()
                    }
                    Slider(
                        value: $sizeMiB,
                        in: 16.0...max(16.01, maxSizeMiB)
                    )
                    .disabled(maxSizeMiB <= 16.0)
                }
            }
            .padding()
            .background(Color(nsColor: .controlBackgroundColor))
            .clipShape(RoundedRectangle(cornerRadius: 10))

            HStack {
                Spacer()
                Button("キャンセル") { dismiss() }
                Button("保留キューへ追加") {
                    let newStart = ByteFormatter.alignUp(UInt64(startMiB) * 1_048_576, to: 1_048_576)
                    let newSize = ByteFormatter.alignDown(UInt64(sizeMiB) * 1_048_576, to: 1_048_576)
                    vm.queueMoveOrResize(
                        partition,
                        newStartBytes: max(minWindowStart, newStart),
                        newSizeBytes: min(maxWindowEnd - max(minWindowStart, newStart), max(16 * 1_048_576, newSize))
                    )
                    dismiss()
                }
                .buttonStyle(.borderedProminent)
            }
        }
        .padding(20)
        .frame(width: 500)
    }
}

struct TestLabSheet: View {
    @Environment(\.dismiss) private var dismiss
    @ObservedObject var vm: DiskManagerViewModel

    @State private var sizeMiB: Int = 256
    @State private var scheme: TableScheme = .gpt
    @State private var scenario: CorruptScenario = .wipePrimaryGpt

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            Text("仮想ディスク & 障害復元テストラボ")
                .font(.title2.bold())

            Text("実HDD/SSDに触れずに、パーティション操作やWindowsドライブ障害復元のテストができる仮想ディスク (.img) を作成します。")
                .font(.callout)
                .foregroundStyle(.secondary)

            GroupBox("新しいテスト用仮想ディスクを作成") {
                VStack(alignment: .leading, spacing: 10) {
                    Picker("容量", selection: $sizeMiB) {
                        Text("128 MiB (軽量テスト)").tag(128)
                        Text("256 MiB (推奨)").tag(256)
                        Text("512 MiB").tag(512)
                        Text("1024 MiB (1 GiB)").tag(1024)
                    }

                    Picker("パーティション形式", selection: $scheme) {
                        Text("GPT (推奨)").tag(TableScheme.gpt)
                        Text("MBR (旧Windows互換)").tag(TableScheme.mbr)
                    }

                    Button("保存先を選んで仮想ディスクを作成") {
                        vm.createVirtualDisk(sizeMiB: sizeMiB, scheme: scheme)
                        dismiss()
                    }
                    .buttonStyle(.borderedProminent)
                }
                .padding(8)
            }

            if let disk = vm.selectedDisk, disk.canCorruptInTestLab {
                GroupBox("選択中の仮想ディスクで障害シミュレーション") {
                    VStack(alignment: .leading, spacing: 10) {
                        Picker("障害シナリオ", selection: $scenario) {
                            ForEach(CorruptScenario.allCases) { item in
                                Text(item.rawValue).tag(item)
                            }
                        }

                        Button("破損テストを実行 (仮想ディスクのみ)") {
                            vm.runTestLabCorruption(scenario: scenario)
                            dismiss()
                        }
                        .buttonStyle(.bordered)
                        .tint(.orange)
                    }
                    .padding(8)
                }
            }

            HStack {
                Spacer()
                Button("閉じる") { dismiss() }
            }
        }
        .padding(20)
        .frame(width: 540)
    }
}
