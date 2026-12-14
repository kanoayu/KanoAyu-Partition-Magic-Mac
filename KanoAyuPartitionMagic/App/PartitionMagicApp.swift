import SwiftUI

struct PartitionMagicApp: App {
    @StateObject private var viewModel = DiskManagerViewModel()

    var body: some Scene {
        WindowGroup {
            MainWorkspaceView(vm: viewModel)
                .frame(minWidth: 1120, minHeight: 740)
                .task {
                    await viewModel.refreshAllDisks()
                }
        }
        .defaultSize(width: 1260, height: 820)
        .commands {
            CommandGroup(replacing: .newItem) {
                Button("仮想ディスクを開く (.img)...") {
                    viewModel.openImageFile()
                }
                .keyboardShortcut("o", modifiers: [.command])

                Button("テスト用仮想ディスクを作成...") {
                    viewModel.showTestLabSheet = true
                }
                .keyboardShortcut("n", modifiers: [.command])
            }
        }
    }
}
