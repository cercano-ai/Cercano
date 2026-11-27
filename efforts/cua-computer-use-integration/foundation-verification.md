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

Next required input: authorize a worktree-local, pinned NuGet restore for the isolated transport proof (no global SDK install, desktop permission changes or live broker), or supply pre-provisioned package paths. Native Windows transport acceptance also needs an authorized Windows test environment; macOS results cannot substitute for it.
