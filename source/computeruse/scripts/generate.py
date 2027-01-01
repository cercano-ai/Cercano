#!/usr/bin/env python3
"""Generate into temporary output; --check rejects missing/extra/changed bindings."""
import argparse
import hashlib
import json
import re
import shutil
import struct
import tempfile
from pathlib import Path
from common import ROOT, CACHE, TOOLS, CS_TOOLS, PROTOC, validate, run, require

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--check', action='store_true')
args = parser.parse_args()
validate()
# Complete own source closure: intentionally one source with no imports/WKTs.
name = 'cercano/computeruse/development/broker.proto'
proto = ROOT / 'proto'
require(sorted(p.relative_to(proto).as_posix() for p in proto.rglob('*.proto')) == [name], 'review/update explicit closure')
text = (proto / name).read_bytes()
require(not re.search(rb'\bimport\s', re.sub(rb'//[^\n]*', b'', text)), 'imports require explicit source closure review')

def u64(n):
    return struct.pack('>Q', n)

# Same documented encoding as verification/computer-use-contract (not protobuf descriptors).
digest = hashlib.sha256(b'cercano-contract-source-v1\0' + u64(1) + u64(len(name)) + name.encode('ascii') + u64(len(text)) + text).hexdigest()
identity = {'FingerprintFormat': 'cercano-contract-source-v1', 'SourceBundleSha256': digest, 'BuildIdentity': 'development-scaffold'}
# Fixed wire vector, independently parsed and reserialized by both generated consumers.
# All strings are <128 bytes in this intentionally tiny vector.
wire = b''.join(bytes([tag, len(value.encode())]) + value.encode() for tag, value in zip([10, 18, 26], identity.values()))
identity['SerializedHex'] = wire.hex()
with tempfile.TemporaryDirectory(prefix='generation-', dir=CACHE / 'tmp') as tmp:
    temp = Path(tmp)
    go = temp / 'gen/development'
    cs = temp / 'dotnet/Protocol/Generated'
    go.mkdir(parents=True)
    cs.mkdir(parents=True)
    run([PROTOC, '-I', proto, f'--plugin=protoc-gen-go={TOOLS / "protoc-gen-go"}',
         f'--plugin=protoc-gen-go-grpc={TOOLS / "protoc-gen-go-grpc"}',
         f'--go_out={go}', '--go_opt=paths=source_relative',
         f'--go-grpc_out={go}', '--go-grpc_opt=paths=source_relative', name], cwd=proto)
    # Flatten only after protoc has resolved imports against canonical source paths.
    for p in list(go.rglob('*.go')):
        shutil.move(p, go / p.name)
    shutil.rmtree(go / 'cercano')
    run([CS_TOOLS / 'protoc', '-I', proto, f'--csharp_out={cs}', f'--grpc_out={cs}',
         f'--plugin=protoc-gen-grpc={CS_TOOLS / "grpc_csharp_plugin"}', name], cwd=proto)
    (temp / 'testdata').mkdir()
    (temp / 'testdata/identity.json').write_text(json.dumps(identity, indent=2) + '\n')
    outputs = ['gen/development', 'dotnet/Protocol/Generated', 'testdata/identity.json']
    for output in outputs:
        src, dst = temp / output, ROOT / output
        if args.check:
            def files(p):
                if p.is_file():
                    return {p.name: p.read_bytes()}
                return {f.relative_to(p).as_posix(): f.read_bytes() for f in p.rglob('*') if f.is_file()}
            if files(src) != files(dst):
                raise SystemExit(f'generated drift: {output}; review then run scripts/generate.py')
        else:
            dst.parent.mkdir(parents=True, exist_ok=True)
            if src.is_dir():
                if dst.exists():
                    shutil.rmtree(dst)
                shutil.copytree(src, dst)
            else:
                shutil.copyfile(src, dst)
print('generation check PASS' if args.check else 'generation complete')
