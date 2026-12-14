import Foundation
import SwiftUI

@main
enum MainEntry {
    static func main() {
        let args = CommandLine.arguments

        if let idx = args.firstIndex(of: "--cli-worker"), idx + 1 < args.count {
            let code = CliWorkerRunner.run(planPath: args[idx + 1])
            Foundation.exit(code)
        }

        PartitionMagicApp.main()
    }
}
