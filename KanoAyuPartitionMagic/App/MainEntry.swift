import Foundation
import SwiftUI

@main
enum MainEntry {
    static func main() {
        let args = CommandLine.arguments

        if let rpcIdx = args.firstIndex(of: "--cli-rpc"), rpcIdx + 4 < args.count {
            let code = CliRpcRunner.run(
                reqPath: args[rpcIdx + 1],
                progPath: args[rpcIdx + 2],
                respPath: args[rpcIdx + 3],
                cancelPath: args[rpcIdx + 4]
            )
            Foundation.exit(code)
        }

        if let idx = args.firstIndex(of: "--cli-worker"), idx + 1 < args.count {
            let code = CliWorkerRunner.run(planPath: args[idx + 1])
            Foundation.exit(code)
        }

        PartitionMagicApp.main()
    }
}
