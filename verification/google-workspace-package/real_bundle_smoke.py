"""Bounded bundle discovery only: never invoke a tool or private fd launcher."""
import hashlib
import importlib.util
import json
import pathlib
import runpy
import sys
import traceback

root = pathlib.Path(sys.argv[1]).resolve()
assert sys.version_info[:3] == (3, 13, 9)
assert sys.flags.isolated and sys.flags.no_site and sys.dont_write_bytecode
assert pathlib.Path(sys.executable).resolve() == root/'runtime/bin/python3.13'
assert all(pathlib.Path(p).resolve().is_relative_to(root/'runtime') for p in sys.path)
result = {'interpreter': sys.executable, 'prefix': sys.prefix, 'initial_path': sys.path[:], 'stages': {}}
import mimetypes
assert not mimetypes.inited and mimetypes._db is None
# Existing denied fixture proves clearing knownfiles, not absence, prevents reads.
mime_fixture = sys.argv[2]
expected_tools = tuple(json.loads(sys.argv[3]))
assert pathlib.Path(mime_fixture).is_file()
mimetypes.knownfiles.append(mime_fixture)
mime_paths = set(mimetypes.knownfiles)
mime_opens = []
# Defense in depth: storage construction is not part of factory discovery.
def audit(event, args):
    if event == 'import' and (args[0] == 'fastmcp' or args[0].startswith('fastmcp.')):
        assert mimetypes.inited and mimetypes.knownfiles == []
    if event == 'open' and str(args[0]) in mime_paths:
        mime_opens.append(str(args[0]))
        raise RuntimeError('ambient MIME read forbidden')
    if event == 'sqlite3.connect':
        raise RuntimeError('native storage forbidden in discovery')
sys.addaudithook(audit)
sys.path[:0] = [str(root/'source'), str(root/'dependencies')]
try:
    spec = importlib.util.find_spec('cercano_bundle_policy')
    assert pathlib.Path(spec.origin) == root/'source/cercano_bundle_policy.py'
    result['policy_origin'] = spec.origin
    result['policy_sha256'] = hashlib.sha256(pathlib.Path(spec.origin).read_bytes()).hexdigest()
    from cercano_bundle_policy import POLICY
    from cercano_google_strict.upstream_strict import validate_policy
    assert validate_policy(POLICY) is POLICY and POLICY.tools == expected_tools
    result['stages']['static_policy_validation'] = 'PASS'
    from cercano_google_strict import workspace_app
    result['stages']['bootstrap_module_import'] = 'PASS'
    # Run exact entry bytes through verification/policy import, replacing only the
    # final launcher call with an identity assertion. No inherited fd listener.
    calls = []
    def no_listener(policy):
        assert policy is POLICY
        calls.append(True)
    workspace_app.run_private_workspace = no_listener
    sys.argv = [str(root/'entry.py')]
    runpy.run_path(str(root/'entry.py'), run_name='__main__')
    assert calls == [True]
    result['stages']['entry_no_listener'] = 'PASS'
    assert not mime_opens and mimetypes.inited
    assert mimetypes.knownfiles == []
    samples = {'.json': ('application/json', None), '.md': ('text/markdown', None), '.txt': ('text/plain', None), '.html': ('text/html', None), '.js': ('text/javascript', None), '.png': ('image/png', None), '.pdf': ('application/pdf', None), '.svg': ('image/svg+xml', None), '.wasm': ('application/wasm', None), '.tar.gz': ('application/x-tar', 'gzip'), '.foo': (None, None)}
    def mappings():
        actual = {suffix: mimetypes.guess_type('sample'+suffix) for suffix in samples}
        assert actual == samples, actual
        return actual
    result['mime_before_fastmcp'] = mappings()
    # Demonstrate real FastMCP Markdown registration, not merely a builtin match.
    mimetypes.add_type('application/x-before-fastmcp', '.md')
    assert 'fastmcp.server.providers.skills.skill_provider' not in sys.modules
    import fastmcp
    tools = []
    original = fastmcp.FastMCP.add_tool
    assert 'fastmcp.server.providers.skills.skill_provider' in sys.modules
    result['mime_after_fastmcp'] = mappings()
    assert not mime_opens
    result['mime_open_attempts'] = mime_opens
    result['mime_fixture'] = mime_fixture
    result['stages']['cold_mime_boot_order'] = 'PASS'
    def record(server, tool):
        tools.append(tool)
        return original(server, tool)
    fastmcp.FastMCP.add_tool = record
    app = workspace_app.create_private_workspace_app(POLICY)
    assert callable(app)
    assert {t.name for t in tools} == {t.rsplit('.', 1)[1] for t in POLICY.tools}
    assert all('user_google_email' not in t.parameters['properties'] for t in tools)
    for t in tools:
        if t.name in ('manage_task_list', 'manage_calendar'):
            assert t.parameters['properties']['action']['const'] == 'create'
    result['tools'] = [{'name': t.name, 'parameters': t.parameters} for t in tools]
    result['stages']['factory_discovery'] = 'PASS'
    result['status'] = 'PASS_DISCOVERY_ONLY'
except Exception as e:
    result['error'] = {'type': type(e).__name__, 'message': str(e), 'traceback': traceback.format_exc()}
    result['status'] = 'BLOCKED_NO_INSTALL_OR_RELAXATION'
finally:
    origins = {}
    for name, module in list(sys.modules.items()):
        origin = getattr(module, '__file__', None)
        if origin and not origin.startswith('<'):
            path = pathlib.Path(origin).resolve()
            assert path.is_relative_to(root), (name, origin)
            origins[name] = str(path)
    result['origins'] = origins
print(json.dumps(result, sort_keys=True))
