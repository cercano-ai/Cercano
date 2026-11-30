"""Finite offline target payload. Invoked as -c by dependency_runtime.py, never as site code."""
import sys
import os
import json
import traceback
import importlib
import importlib.metadata as metadata
import socket


def main():
    deps, expected_json = sys.argv[1:]
    expected = json.loads(expected_json)
    assert sys.flags.isolated and sys.flags.no_site and sys.flags.dont_write_bytecode
    assert sys.version_info[:3] == (3, 13, 9)
    assert all(os.path.commonpath([p, sys.prefix]) == sys.prefix for p in sys.path)
    sys.path[:] = [deps] + sys.path
    result = {'path': sys.path[:], 'prefix': sys.prefix, 'imports': [], 'capabilities': []}
    # Observe, never suppress or translate, capability failures during cold imports.
    original_bind = socket.socket.bind
    def bind(self, address):
        event = {'operation': 'socket.bind', 'family': int(self.family), 'address': address}
        result['capabilities'].append(event)
        try:
            value = original_bind(self, address)
        except OSError as exc:
            event.update(errno=exc.errno, error=str(exc))
            raise
        event['allowed'] = True
        return value
    socket.socket.bind = bind
    errors = []
    def check(name, function):
        try:
            value = function()
            result['imports'].append({'name': name, 'status': 'PASS', 'value': value})
        except Exception:
            error = {'name': name, 'status': 'ERROR', 'traceback': traceback.format_exc()}
            result['imports'].append(error)
            errors.append(error)
    modules = '''fastmcp fastapi mcp googleapiclient.discovery google.auth google.auth.transport.requests google_auth_httplib2 google_auth_oauthlib.flow httplib2 pydantic pydantic_core pydantic_settings httpx urllib3 key_value jwt dotenv yaml cryptography defusedxml email_validator pypdf pytz tzdata markdown_it _cffi_backend charset_normalizer.cd charset_normalizer.md cryptography.hazmat.bindings._rust google._upb._message pydantic_core._pydantic_core rpds.rpds watchfiles._rust_notify websockets.speedups yaml._yaml caio.thread_aio'''.split()
    for name in modules:
        check(name, lambda name=name: getattr(importlib.import_module(name), '__file__', None))
    def capability_result():
        from urllib3.util.connection import HAS_IPV6
        assert HAS_IPV6 is False
        assert result['capabilities']
        assert all(e.get('errno') == 1 and not e.get('allowed') for e in result['capabilities'])
        return 'urllib3 caught EPERM IPv6 capability failure; no network grant'
    check('caught network capability failure', capability_result)
    def native_functions():
        from pydantic import BaseModel
        class Model(BaseModel):
            number: int
        assert Model(number='7').number == 7
        from cryptography.hazmat.primitives import hashes
        h = hashes.Hash(hashes.SHA256()); h.update(b'bounded smoke')
        assert len(h.finalize()) == 32
        from google.protobuf import struct_pb2
        message = struct_pb2.Struct(); message['value'] = 7
        assert struct_pb2.Struct.FromString(message.SerializeToString())['value'] == 7
        import yaml
        assert yaml.load('a: 7', Loader=yaml.CSafeLoader) == {'a': 7}
        from rpds import HashTrieMap
        assert HashTrieMap({'a': 7})['a'] == 7
        return 'pydantic coercion; Rust SHA256; protobuf roundtrip; C YAML; rpds map'
    check('native functions', native_functions)
    def closure():
        from packaging.requirements import Requirement
        from packaging.markers import default_environment
        from packaging.utils import canonicalize_name as canon
        distributions = list(metadata.distributions(path=[deps]))
        actual = {canon(d.metadata['Name']): d for d in distributions}
        assert len(distributions) == len(actual) == len(expected) == 89
        assert 'workspace-mcp' not in actual
        environment = default_environment()
        active = 0
        for name, rec in expected.items():
            dist = actual[name]
            assert dist.version == rec['version'], name
            declarations = dist.requires or []
            assert sorted(declarations) == sorted(rec['requires']), name
            for text in declarations:
                req = Requirement(text)
                if req.marker and not any(req.marker.evaluate(dict(environment, extra=e)) for e in [''] + rec['extras']):
                    continue
                assert not req.url
                dependency = actual[canon(req.name)]
                assert req.specifier.contains(dependency.version, prereleases=True), text
                assert set(req.extras) <= set(expected[canon(req.name)]['extras']), text
                active += 1
        return {'count': len(actual), 'active_declarations': active, 'versions': {n:d.version for n,d in actual.items()}}
    check('distribution versions and Requires closure', closure)
    def origins():
        loaded = {}
        for name, module in sorted(sys.modules.items()):
            file = getattr(module, '__file__', None)
            if file and not file.startswith('<'):
                path = os.path.realpath(file)
                assert any(os.path.commonpath([path, root]) == root for root in [sys.prefix, deps]), (name, path)
                loaded[name] = path
            for path in getattr(module, '__path__', []):
                assert any(os.path.commonpath([os.path.realpath(path), root]) == root for root in [sys.prefix, deps]), (name, path)
        native = {os.path.join(root, name) for root, dirs, files in os.walk(deps)
                  for name in files if name.endswith('.so')}
        assert len(native) == 12
        assert native <= set(loaded.values()), native - set(loaded.values())
        return loaded
    check('all loaded module origins', origins)
    result['status'] = 'PASS' if not errors else 'DEPENDENCY_ERRORS'
    print(json.dumps(result, sort_keys=True))


if __name__ == '__main__':
    main()
