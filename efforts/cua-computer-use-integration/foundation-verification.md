# Foundation inventory verification

2026-11-27. The delegated inventory in foundation.md is source-oriented work product, not independently verified runtime evidence. The task was stopped after exceeding its bounded scope of investigation; it returned no final result. Its proposed locations and security details remain proposals.

The parent read the adapter/identity/prerequisite and tooling sections. User approved native local transports (Unix socket on macOS, named pipe on Windows), subject to Go/.NET interoperability verification. Isolated fixture development is already in approved scope; statements in the inventory demanding fresh authorization for ordinary fixture development are not additional approval gates. Installing missing software, changing OS settings and native desktop trials remain outside existing authorization.

Parent tooling probe (worktree root):

```sh
command -v grpc_csharp_plugin || true
dotnet --list-sdks
ls "$HOME/.nuget/packages/grpc.tools" "$HOME/.nuget/packages/grpc.net.client" 2>/dev/null
```

Observed: .NET SDK 10.0.401 at /opt/homebrew/Cellar/dotnet/10.0.401/libexec/sdk; no plugin path output; default NuGet directory probe exited 1. This differs from the child-reported SDK inventory, so do not rely on child tool versions for reproduction. This bounded probe does not prove packages are absent everywhere, only that the normal locations did not supply them. No build, generation or interoperability test ran.

Dependency authorization was subsequently granted by the user. The isolated fixture is now in `verification/computer-use-transport`, with pinned Go/NuGet dependencies and fixture-local caches. No global SDK install or desktop action was needed.

## Parent verification after implementation

Parent source spot-checks confirmed legacy InvokeCapability fields in `source/proto/agent.proto:1217`, capability-context propagation in `source/server/internal/capabilities/agentadapter/adapter.go:61`, and the intended trusted-executor boundary in `efforts/client-side-tool-execution/spec.md:35–69`. Foundation identity/prerequisite tasks are documentation completion only. Parent also checked Homebrew dependency declarations and Chocolatey install/before-modify/uninstall guards; their inventory does not establish release acceptance.

From `verification/computer-use-transport`, parent executed:

```sh
bash build.sh
bash run.sh
TRANSPORT_FIXTURE_NEGATIVE=1 bash run.sh
source ./env.sh
GOPROXY=off go test ./cmd/server -race -count=1 -timeout=30s
```

All passed. Both .NET builds reported zero warnings/errors. macOS native socket integration checked exact 256 KiB payload and metadata, concurrent clients, continued service after first channel closes, ordered stream, absent endpoint, prompt explicit cancellation separately from unary deadline expiry. Server observed stream canceled=1, before-deadline=1, deadline=0; unary canceled=1, deadline=0 (client observed DeadlineExceeded). Negative regression deliberately omits cancellation and confirms rejection before stream deadline. The initial aggregate cancellation counter was insufficient; independent review caught it, a bounded reproducer confirmed it, and reason-specific assertions replaced it. The server regression passed with the race detector.

Go Windows server/test compilation and .NET x64 managed compilation passed; no native Windows execution occurred. Native Windows transport acceptance still needs an authorized Windows test environment. Production authentication, endpoint protection, credential storage, desktop grants, lifecycle/retention and packaging remain open; transport success does not authorize or verify them.
