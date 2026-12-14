import Foundation
import LocalAuthentication

enum HelperInstallState: Sendable {
    case installed
    case outdated
    case missing
}

enum AuthReusePolicy: Sendable {
    case reuseRecent
    case requireFresh
}

@MainActor
final class TouchIdHelperManager: ObservableObject {
    static let shared = TouchIdHelperManager()

    nonisolated static let helperVersion = "1.0.2"
    nonisolated static let helperPath = "/Library/PrivilegedHelperTools/com.kanoayu.partitionmagic.helper"
    nonisolated static let workerCopyPath = "/Library/PrivilegedHelperTools/com.kanoayu.partitionmagic.worker"
    nonisolated static let sudoersPath = "/private/etc/sudoers.d/kanoayu_partitionmagic"

    @Published private(set) var installState: HelperInstallState = .missing

    private var lastVerifiedAt: Date?
    private let reuseWindowSeconds: TimeInterval = 300

    private init() {
        Task {
            await refreshHelperState()
        }
    }

    var isTouchIdReady: Bool {
        let context = LAContext()
        var err: NSError?
        return context.canEvaluatePolicy(.deviceOwnerAuthenticationWithBiometrics, error: &err)
    }

    @discardableResult
    func refreshHelperState() async -> HelperInstallState {
        let state = await detectInstallState()
        installState = state
        return state
    }

    func installHelper() async throws {
        guard let execPath = Bundle.main.executablePath else {
            throw ExecutionPrivilegeError.workerFailed("実行バイナリのパスが見つかりません。")
        }

        let workDir = FileManager.default.temporaryDirectory
            .appendingPathComponent("KAPMHelperSetup-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: workDir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: workDir) }

        let scriptUrl = workDir.appendingPathComponent("helper.sh")
        let sudoersUrl = workDir.appendingPathComponent("sudoers")

        try Self.buildHelperScript().write(to: scriptUrl, atomically: true, encoding: .utf8)
        try Self.buildSudoersRule().write(to: sudoersUrl, atomically: true, encoding: .utf8)

        let cmd = [
            "/bin/mkdir -p /Library/PrivilegedHelperTools /private/etc/sudoers.d",
            "/usr/sbin/visudo -cf '\(sudoersUrl.path)' >/dev/null",
            "/usr/bin/install -o root -g wheel -m 755 '\(execPath)' '\(Self.workerCopyPath)'",
            "/usr/bin/install -o root -g wheel -m 755 '\(scriptUrl.path)' '\(Self.helperPath)'",
            "/usr/bin/install -o root -g wheel -m 440 '\(sudoersUrl.path)' '\(Self.sudoersPath)'",
            "{ /usr/sbin/visudo -c >/dev/null || { /bin/rm -f '\(Self.sudoersPath)'; exit 1; }; }"
        ].joined(separator: " && ")

        try await Task.detached(priority: .userInitiated) {
            try PrivilegedHelperService.runOsascriptPrivileged(commandLine: cmd)
        }.value

        lastVerifiedAt = nil
        await refreshHelperState()
    }

    func uninstallHelper() async throws {
        let cmd = "/bin/rm -f '\(Self.sudoersPath)' '\(Self.helperPath)' '\(Self.workerCopyPath)'"
        try await Task.detached(priority: .userInitiated) {
            try PrivilegedHelperService.runOsascriptPrivileged(commandLine: cmd)
        }.value

        lastVerifiedAt = nil
        await refreshHelperState()
    }

    func verifyTouchId(reason: String, policy: AuthReusePolicy) async throws {
        if policy == .reuseRecent,
           let last = lastVerifiedAt,
           Date().timeIntervalSince(last) < reuseWindowSeconds {
            return
        }

        let context = LAContext()
        context.localizedCancelTitle = "キャンセル"

        var evalError: NSError?
        let laPolicy: LAPolicy = context.canEvaluatePolicy(.deviceOwnerAuthenticationWithBiometrics, error: &evalError)
            ? .deviceOwnerAuthenticationWithBiometrics
            : .deviceOwnerAuthentication

        guard context.canEvaluatePolicy(laPolicy, error: &evalError) else {
            throw ExecutionPrivilegeError.workerFailed(evalError?.localizedDescription ?? "生体認証またはパスワード認証を利用できません。")
        }

        try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
            context.evaluatePolicy(laPolicy, localizedReason: reason) { ok, err in
                if ok {
                    continuation.resume(returning: ())
                    return
                }

                if let laErr = err as? LAError,
                   laErr.code == .userCancel || laErr.code == .appCancel || laErr.code == .systemCancel {
                    continuation.resume(throwing: ExecutionPrivilegeError.authorizationCancelled)
                    return
                }

                continuation.resume(throwing: ExecutionPrivilegeError.workerFailed(err?.localizedDescription ?? "Touch ID 認証に失敗しました。"))
            }
        }

        lastVerifiedAt = Date()
    }

    nonisolated static func buildSudoersRule(username: String = NSUserName()) -> String {
        let isSimple = username.allSatisfy { $0.isLetter || $0.isNumber || "._-".contains($0) }
        let spec = isSimple ? username : "\"\(username)\""

        return """
        # KanoAyu Partition Magic: Touch ID 認証後に特権ヘルパーを実行するルール
        \(spec) ALL=(root) NOPASSWD: \(helperPath)

        """
    }

    nonisolated static func buildHelperScript() -> String {
        #"""
        #!/bin/sh
        PATH=/usr/bin:/bin:/usr/sbin:/sbin
        export PATH
        umask 022

        HELPER_VERSION="__VERSION__"
        APP_BIN="/Applications/KanoAyu Partition Magic.app/Contents/MacOS/KanoAyuPartitionMagic"
        FALLBACK_BIN="__WORKER_COPY__"

        resolve_bin() {
            if [ -x "$APP_BIN" ]; then
                printf "%s" "$APP_BIN"
                return 0
            fi
            printf "%s" "$FALLBACK_BIN"
        }

        validate_tmp_path() {
            p="$1"
            prefix="$2"
            case "$p" in
                "$prefix"*) ;;
                *) echo "DENIED $p" >&2; exit 64 ;;
            esac
            case "$p" in
                *../*|*/..*|..) echo "DENIED $p" >&2; exit 64 ;;
            esac
            if [ -L "$p" ]; then
                echo "DENIED symlink $p" >&2
                exit 64
            fi
        }

        case "${1:-}" in
            version)
                echo "$HELPER_VERSION"
                ;;
            rpc)
                if [ "$#" -ne 5 ]; then
                    exit 64
                fi
                validate_tmp_path "$2" "/tmp/kapm-rpc-"
                validate_tmp_path "$3" "/tmp/kapm-rpc-"
                validate_tmp_path "$4" "/tmp/kapm-rpc-"
                validate_tmp_path "$5" "/tmp/kapm-rpc-"
                BIN="$(resolve_bin)"
                exec "$BIN" --cli-rpc "$2" "$3" "$4" "$5"
                ;;
            worker)
                if [ "$#" -ne 2 ]; then
                    exit 64
                fi
                validate_tmp_path "$2" "/tmp/kapm-plan-"
                BIN="$(resolve_bin)"
                exec "$BIN" --cli-worker "$2"
                ;;
            *)
                exit 64
                ;;
        esac
        """#
        .replacingOccurrences(of: "__VERSION__", with: helperVersion)
        .replacingOccurrences(of: "__WORKER_COPY__", with: workerCopyPath)
    }

    private func detectInstallState() async -> HelperInstallState {
        guard FileManager.default.fileExists(atPath: Self.helperPath) else {
            return .missing
        }

        let res = await runSudoVersion()
        guard res.exitCode == 0 else {
            return .missing
        }

        let ver = res.output.trimmingCharacters(in: .whitespacesAndNewlines)
        return ver == Self.helperVersion ? .installed : .outdated
    }

    private func runSudoVersion() async -> (output: String, exitCode: Int32) {
        await withCheckedContinuation { continuation in
            DispatchQueue.global(qos: .userInitiated).async {
                let process = Process()
                let pipe = Pipe()

                process.executableURL = URL(fileURLWithPath: "/usr/bin/sudo")
                process.arguments = ["-n", Self.helperPath, "version"]
                process.standardOutput = pipe
                process.standardError = pipe
                process.standardInput = FileHandle.nullDevice

                do {
                    try process.run()
                } catch {
                    continuation.resume(returning: (error.localizedDescription, -1))
                    return
                }

                let data = pipe.fileHandleForReading.readDataToEndOfFile()
                process.waitUntilExit()
                let text = String(data: data, encoding: .utf8) ?? ""
                continuation.resume(returning: (text, process.terminationStatus))
            }
        }
    }
}
