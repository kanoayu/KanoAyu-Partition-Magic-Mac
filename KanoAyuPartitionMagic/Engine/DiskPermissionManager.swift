import AppKit
import Foundation

@MainActor
final class DiskPermissionManager: ObservableObject {
    static let shared = DiskPermissionManager()

    @Published private(set) var hasFullDiskAccess: Bool = false

    private var activeObserver: NSObjectProtocol?

    private init() {
        refreshPermissions()
        activeObserver = NotificationCenter.default.addObserver(
            forName: NSApplication.didBecomeActiveNotification,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            Task { @MainActor [weak self] in
                self?.refreshPermissions()
            }
        }
    }

    func refreshPermissions() {
        let home = NSHomeDirectory()
        let probes = [
            "\(home)/Library/Safari",
            "\(home)/Library/Mail",
            "/Library/Application Support/com.apple.TCC"
        ]

        let fm = FileManager.default
        hasFullDiskAccess = probes.contains { path in
            (try? fm.contentsOfDirectory(atPath: path)) != nil
        }
    }

    func openFullDiskSettings() {
        guard let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_AllFiles") else {
            return
        }
        NSWorkspace.shared.open(url)
    }

    func revealAppInFinder() {
        NSWorkspace.shared.activateFileViewerSelecting([Bundle.main.bundleURL])
    }
}
