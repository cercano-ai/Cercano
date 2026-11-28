# Bounded Phase 1 generation/layout verification

2026-11-27, darwin/arm64. This is evidence for the independent `source/computeruse` generation/layout slice only, not completion of Phase 1/2 or a change to approved spec or onboarding policy. The child generation implementation did not update plan statuses; the parent now owns plan-status updates for the completed generation task and the next transport investigation. This does not assert that the whole checkpoint leaves the plan unchanged. Foundation/onboarding/contract/transport fixture documentation informed the implementation; their historical runtime results are not new acceptance evidence here.

## Delivered boundary

- Explicitly unstable `cercano.computeruse.development` schema at `source/computeruse/proto/cercano/computeruse/development/broker.proto`; public `DevelopmentIdentity` strings are fingerprint format, source-bundle SHA-256 and diagnostic build identity. Identity-only generated service compiles, without an implementation or listener.
- Generated Go bindings in `gen/development`, generated C# bindings in `dotnet/Protocol/Generated`; minimal `net10.0` protocol library and console consumer, plus Go `cmd/identitycheck`. Generated sources, shared vectors and NuGet lockfiles are repository source deliverables, not build artifacts. No git commit was made.
- Reusable standard-library `contract/Fingerprint` promoted with attribution from `verification/computer-use-contract/fingerprint.go`; no runtime verification-module import. Golden vectors are copied unchanged, including the historical transport-probe snapshot (not a runtime dependency on fixture files). Independent C# implementation follows the exact documented encoding. Complete own proto closure is explicitly one source without imports/WKTs; generation rejects added sources/imports until closure review. Both languages embed that source themselves.
- Both consumers independently check golden fingerprints, recompute the own-source digest, decode the shared serialized protobuf identity and roundtrip exact wire bytes, and reject incorrect fingerprint format/source identity. Go tests additionally cover ordering, nonmutation, invalid paths/UTF-8, length framing and source/name/content drift; the .NET console independently exercises corresponding rejection/drift cases including invalid UTF-16. Diagnostic build-label changes are accepted by validators: labels are not authority.
- `authorization` implementation and tests remain unchanged. Diagnostic identity never supplies evaluator inputs or creates an authenticated attachment. No credentials, consent booleans, executor authority, desktop RPC or product-policy change was introduced.

## Pins and offline reproduction

| Item | Validated value |
| --- | --- |
| Go module baseline / installed executable | `go 1.26.0` / `go1.26.3 darwin/arm64` (deliberately distinguished) |
| Go protoc | `libprotoc 34.1` |
| Go generators | `protoc-gen-go v1.36.11`, `protoc-gen-go-grpc 1.6.2` |
| Go runtimes | grpc-go `1.77.0`, protobuf `1.36.11`; transitive versions/hashes in module files |
| .NET SDK | `10.0.401`, `global.json` roll-forward disabled |
| C# compiler | Grpc.Tools `2.76.0`, bundled `libprotoc 31.1`, cached `macosx_x64` tools |
| C# runtime packages | Google.Protobuf `3.33.1`, Grpc.Core.Api `2.76.0` |

Tool executables default to `/opt/homebrew/bin/{go,protoc,dotnet}`. Go plugins, modules and NuGet packages come from existing `verification/computer-use-transport/.cache/{bin,gomod,nuget}`. `scripts/common.py` checks versions/cache presence and sets `GOTOOLCHAIN=local`, `GOWORK=off`, `GOPROXY=off`, `GOSUMDB=off`, explicit module/package/build/temp caches and disabled .NET telemetry/workload update notification. `dotnet/NuGet.Config` clears package sources; restore disables NuGet audit. No provisioning script, download or install was run for this slice. These settings are offline dependency controls, not a network sandbox or packet-level traffic audit.

Scripts root source paths at their own location, not caller cwd. Configure paths with `COMPUTERUSE_GO`, `COMPUTERUSE_PROTOC`, `COMPUTERUSE_DOTNET`, `COMPUTERUSE_TOOL_BIN`, `COMPUTERUSE_GOMOD`, `COMPUTERUSE_NUGET`, `COMPUTERUSE_CS_TOOLS`, `COMPUTERUSE_CACHE`; see component README. Relative directory overrides and executable overrides with directory components resolve against the original invocation directory. Absolute executable paths remain unchanged; bare executable names deliberately use subprocess `PATH` lookup (use `./go` for an invocation-directory file). Defaults remain absolute Homebrew executable paths, not bare names. Paths with spaces are supported without shell parsing. Only build/CLI state goes to component ignored `.cache`, .NET `bin/obj`; generation goes to temporary output and either compares bytes or copies reviewed output into this component. Fixture source trees are not generation targets. Missing offline dependencies are fatal; do not fetch them.

Initial lock creation used `python3 -B source/computeruse/scripts/verify.py --create-locks` with both lockfiles absent, using only local caches. Normal verification requires existing locks and uses `--locked-mode`. The initial option now preflights both lockfiles before restoring and refuses to replace either existing lock. Lock creation is not part of normal verification.

### Exact final verification command (repository root)

```sh
python3 -B source/computeruse/scripts/verify.py
```

Passed after identity-package separation and final script validation/preflight changes. The entry point executes these commands (paths shown component-relative except executables):

```sh
# cwd source/computeruse/dotnet; --configfile is resolved absolute by script
dotnet restore Protocol/Protocol.csproj --configfile NuGet.Config -p:NuGetAudit=false --locked-mode
dotnet restore Consumer/Consumer.csproj --configfile NuGet.Config -p:NuGetAudit=false --locked-mode
# cwd source/computeruse; scripts/executables resolved absolute
python3 scripts/generate.py --check
python3 scripts/generate.py --check
go test -mod=readonly ./... -race -count=1 -timeout=30s
go vet -mod=readonly ./...
go build -mod=readonly -o .cache/bin/identitycheck ./cmd/identitycheck
.cache/bin/identitycheck
# cwd source/computeruse/dotnet
dotnet build Consumer/Consumer.csproj --no-restore -c Release -warnaserror
# cwd source/computeruse/.cache; DLL path resolved absolute
dotnet ../dotnet/Consumer/bin/Release/net10.0/Consumer.dll
```

Results: two independent temporary generations matched bindings/vector; race tests passed (`authorization` 1.145s, `contract` 1.328s, `internal/selfcheck` 1.344s); vet emitted no diagnostics. Go build succeeded and consumer printed `Go shared fingerprint/identity/wire/mismatch checks PASS (not authentication or attachment)`. Protocol and Consumer Release builds succeeded with **0 warnings, 0 errors**; C# consumer printed `.NET shared fingerprint/identity/wire/mismatch checks PASS (not authentication or attachment)`. Overall command exited 0 in 4.83s. Generation tools intentionally differ between Go and C#; these tests prove this tiny shared wire vector, not every future protocol shape or compatibility range.

### Exact drift-rejection/location-independence probe (repository root)

The following reproduces the executed Python probe (invoked with `python3 -B -c`); it restores original bytes even if checking fails. Both check invocations run with caller cwd inside the .NET subtree, rather than repository/module root.

```sh
python3 -B - <<'PY'
from pathlib import Path
import subprocess, sys
root = Path('source/computeruse').resolve()
p = root / 'gen/development/broker.pb.go'
original = p.read_bytes()
try:
    p.write_bytes(original + b'\n// deliberate drift probe\n')
    result = subprocess.run([sys.executable, '-B', str(root / 'scripts/generate.py'), '--check'], cwd=root / 'dotnet', text=True, capture_output=True)
    print(result.stdout + result.stderr, end='')
    if result.returncode == 0 or 'generated drift: gen/development' not in result.stdout + result.stderr:
        raise SystemExit('drift rejection failed')
    print('deliberate drift rejection PASS')
finally:
    p.write_bytes(original)
subprocess.run([sys.executable, '-B', str(root / 'scripts/generate.py'), '--check'], cwd=root / 'dotnet', check=True)
PY
```

Result: nonzero check with `generated drift: gen/development`, explicit negative-probe PASS, restoration and clean generation check PASS; wrapper exit 0 (0.518s). Check mode compares complete output file maps and rejects missing, extra or changed files, including the serialized identity vector; it does not rewrite committed outputs.

### Reviewed executable-override regression (2026-11-27)

Before the fix, a repo-root `python3 -B -c` probe created a local executable stub at `.override-repro-<temporary>/go`, set `COMPUTERUSE_GO` to that relative path, imported `scripts/common.py`, and called `common.run([common.GO, 'version'], capture=True)`. The executable existed relative to the invocation directory, but `run()` changed cwd to the component: the child exited **1**, `FileNotFoundError: [Errno 2] No such file or directory: '.override-repro-<temporary>/go'`. The wrapper confirmed the expected failure and removed the temporary stub. No actual Go executable or native action was needed to reproduce.

The narrow fix resolves explicit relative executable paths before subprocess cwd changes, preserving absolute defaults and bare-name `PATH` lookup. Regression tests import the real common module in fresh subprocesses from a temporary invocation directory, execute local stubs for all three overrides from both component and .NET working directories, and cover relative/absolute paths with spaces, explicit `./` paths, and bare names. Default paths are inspected without executing installed tools. The first test-harness run failed on macOS `/var` versus `/private/var` temporary-directory spelling; canonicalizing the test invocation directory corrected that harness assertion.

Exact final commands, from repository root:

```sh
python3 -B -m unittest discover -s source/computeruse/scripts -p test_common.py -v
python3 -B source/computeruse/scripts/verify.py
```

Results: **5 tests passed**, unittest exit **0** (1.707s test time). Offline verification exit **0** (5.112s): both locked restores up to date; two generation checks PASS; Go race tests PASS (`authorization` 1.146s, `contract` 1.324s, `internal/selfcheck` 1.339s); vet/build passed; Go and .NET fingerprint/identity/wire/mismatch consumers PASS; .NET build **0 warnings, 0 errors**. No network/native acceptance actions, provisioning, commit or push were performed.

## Limitations / remaining gates

No authentication, authenticated attachment, fake attachment negotiation, consent issuance, durable grants/revocation storage, native stores, production endpoint protection, host/CLI tool registration, executor integration, network listener or desktop action was implemented or tested. The identity service is generated-code compilation only. A matching source fingerprint does not authenticate a peer, grant any permission, establish semantic compatibility or prove binding freshness; check mode supplies a separate binding-freshness gate. Existing pure evaluator tests do not prove atomic authorization-to-native-dispatch behavior.

**Native Windows was not run.** No new Windows cross-compile or transport execution is claimed for this slice. Prior transport fixture evidence remains historical and does not supply production ACL/authentication acceptance. Native macOS/Windows transport/security, credential protection, real attachment/replay/revocation handling, lifecycle/retention, packaging and later authenticated selected-executor integration remain separate work. Repository-wide application tests and native desktop trials were not run. No SDK/package install, OS setting change, git commit/push/land, approved spec edit or onboarding-policy edit was performed. The child generation implementation and this executable-path fix did not edit `plan.md`; parent-owned plan-status updates are separate, as noted above. No offline dependency blocker was encountered for this bounded scaffold.
