"""Offline tooling, always rooted at this script, never the caller's cwd."""
import os
from pathlib import Path
import subprocess

ROOT = Path(__file__).resolve().parents[1]
REPO = ROOT.parents[1]
FIXTURE_CACHE = REPO / 'verification/computer-use-transport/.cache'
CACHE = Path(os.environ.get('COMPUTERUSE_CACHE', ROOT / '.cache')).resolve()
TOOLS = Path(os.environ.get('COMPUTERUSE_TOOL_BIN', FIXTURE_CACHE / 'bin')).resolve()
NUGET = Path(os.environ.get('COMPUTERUSE_NUGET', FIXTURE_CACHE / 'nuget')).resolve()
# Capture before run() selects the component/.NET working directory. A bare
# executable name deliberately keeps subprocess/PATH lookup semantics; use ./go
# (rather than go) to select an executable in the invocation directory.
INVOCATION_CWD = Path.cwd()

def executable(variable, default):
    value = os.environ.get(variable, default)
    if os.path.dirname(value) and not os.path.isabs(value):
        return str((INVOCATION_CWD / value).resolve())
    return value

GO = executable('COMPUTERUSE_GO', '/opt/homebrew/bin/go')
DOTNET = executable('COMPUTERUSE_DOTNET', '/opt/homebrew/bin/dotnet')
PROTOC = executable('COMPUTERUSE_PROTOC', '/opt/homebrew/bin/protoc')
# Grpc.Tools ships a macOS x64 executable, runnable on this arm64 host.
CS_TOOLS = Path(os.environ.get('COMPUTERUSE_CS_TOOLS', NUGET / 'grpc.tools/2.76.0/tools/macosx_x64')).resolve()
ENV = os.environ.copy()
ENV.update({
    'GOTOOLCHAIN': 'local', 'GOWORK': 'off', 'GOPROXY': 'off', 'GOSUMDB': 'off',
    'GOMODCACHE': str(Path(os.environ.get('COMPUTERUSE_GOMOD', FIXTURE_CACHE / 'gomod')).resolve()),
    'GOCACHE': str(CACHE / 'gobuild'), 'GOPATH': str(CACHE / 'gopath'),
    'GOTMPDIR': str(CACHE / 'tmp'), 'TMPDIR': str(CACHE / 'tmp'),
    'DOTNET_CLI_HOME': str(CACHE / 'dotnet-home'), 'NUGET_PACKAGES': str(NUGET),
    'NUGET_HTTP_CACHE_PATH': str(CACHE / 'nuget-http'),
    'NUGET_PLUGINS_CACHE_PATH': str(CACHE / 'nuget-plugins'),
    'DOTNET_CLI_TELEMETRY_OPTOUT': '1', 'DOTNET_SKIP_FIRST_TIME_EXPERIENCE': '1', 'DOTNET_NOLOGO': '1',
    'DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE': 'true',
})
for directory in ['tmp', 'gobuild', 'gopath', 'dotnet-home']:
    (CACHE / directory).mkdir(parents=True, exist_ok=True)

def run(args, cwd=ROOT, capture=False):
    return subprocess.run([str(a) for a in args], cwd=cwd, env=ENV, check=True,
                          text=True, stdout=subprocess.PIPE if capture else None).stdout

def require(condition, message):
    if not condition:
        raise SystemExit(message)

def validate():
    # Module baseline is go 1.26.0; installed executable is pinned separately.
    require(run([GO, 'version'], capture=True).strip().startswith('go version go1.26.3 '), 'need installed Go 1.26.3 (module 1.26.0)')
    require('go 1.26.0\n' in (ROOT / 'go.mod').read_text(), 'need module go 1.26.0')
    require(run([PROTOC, '--version'], capture=True).strip() == 'libprotoc 34.1', "tool pin mismatch: run([PROTOC, '--version'], capture=True).strip() == 'libprotoc 34.1'")
    require(run([TOOLS / 'protoc-gen-go', '--version'], capture=True).strip() == 'protoc-gen-go v1.36.11', "tool pin mismatch: run([TOOLS / 'protoc-gen-go', '--version'], capture=True).strip() == 'protoc-gen-go v1.36.11'")
    require(run([TOOLS / 'protoc-gen-go-grpc', '--version'], capture=True).strip() == 'protoc-gen-go-grpc 1.6.2', "tool pin mismatch: run([TOOLS / 'protoc-gen-go-grpc', '--version'], capture=True).strip() == 'protoc-gen-go-grpc 1.6.2'")
    require(run([DOTNET, '--version'], cwd=ROOT / 'dotnet', capture=True).strip() == '10.0.401', "tool pin mismatch: run([DOTNET, '--version'], cwd=ROOT / 'dotnet', capture=True).strip() == '10.0.401'")
    require(run([CS_TOOLS / 'protoc', '--version'], capture=True).strip() == 'libprotoc 31.1', "tool pin mismatch: run([CS_TOOLS / 'protoc', '--version'], capture=True).strip() == 'libprotoc 31.1'")
    require((CS_TOOLS / 'grpc_csharp_plugin').is_file(), "tool pin mismatch: (CS_TOOLS / 'grpc_csharp_plugin').is_file()")
    for package, version in [('grpc.tools', '2.76.0'), ('google.protobuf', '3.33.1'), ('grpc.core.api', '2.76.0')]:
        require((NUGET / package / version / f'{package}.nuspec').is_file(), f'missing cached {package} {version}')
