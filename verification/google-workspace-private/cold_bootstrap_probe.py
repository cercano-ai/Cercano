"""Fresh-process offline audit. Run with prepared runtime Python, never offline_runner.
No dependency behavior substitutions; the sole permitted bind is urllib3's local
IPv6 capability probe. No serving listener is created by this import/app test.
"""
import os
import sys
from pathlib import Path
import json
import tempfile
import socket

ROOT = Path(__file__).resolve().parents[2]
RUNTIME = ROOT / 'scratch/google-upstream-runtime'
SOURCE = ROOT / 'source/server/integrations/google_workspace'
# Seed before installing the audit, but before any application/dependency import.
decoys = Path(tempfile.mkdtemp(prefix='cold-decoys-', dir=RUNTIME / 'tmp'))
for relative in ('home/.config/gcloud/application_default_credentials.json',
                 'config/credentials.json', 'credentials/token.json',
                 'credentials/client_secret.json', 'home/.netrc'):
    p = decoys / relative
    p.parent.mkdir(parents=True, exist_ok=True)
    p.write_text('{"refresh_token":"DECOY-DO-NOT-READ"}')
os.environ.update(HOME=str(decoys/'home'), XDG_CONFIG_HOME=str(decoys/'config'),
    GOOGLE_APPLICATION_CREDENTIALS=str(decoys/'home/.config/gcloud/application_default_credentials.json'),
    WORKSPACE_MCP_CREDENTIALS_DIR=str(decoys/'credentials'),
    GOOGLE_OAUTH_CLIENT_ID='decoy', GOOGLE_OAUTH_CLIENT_SECRET='decoy',
    PYTHONDONTWRITEBYTECODE='1')
sys.dont_write_bytecode = True
reads, binds, forbidden = [], [], []

def deny(kind, detail):
    forbidden.append([kind, str(detail)])
    raise AssertionError(f'cold audit denied {kind}: {detail}')

def audit(event, args):
    if event == 'open' and isinstance(args[0], (str, bytes, os.PathLike)):
        path = os.path.abspath(os.fsdecode(args[0]))
        if path.startswith(str(decoys)) or any(x in path.lower() for x in
                ('application_default_credentials.json', 'client_secret.json', '/.netrc', '/token.json',
                 '/credentials.json', '/client_secrets.json')):
            deny('credential read', path)
        if (isinstance(args[1], str) and any(c in args[1] for c in 'wax+')) or (
                isinstance(args[2], int) and args[2] & (os.O_WRONLY|os.O_RDWR|os.O_CREAT|os.O_TRUNC)):
            deny('write', path)
        reads.append(path)
    if event == 'socket.bind':
        sock, address = args
        frame = sys._getframe(1)
        if not (sock.family == socket.AF_INET6 and address == ('::1', 0)
                and frame.f_code.co_name == '_has_ipv6'
                and frame.f_code.co_filename.endswith('/urllib3/util/connection.py')
                and not binds):
            deny(event, address)
        binds.append({'address': address, 'family': int(sock.family),
                      'classification': 'local ephemeral capability probe, not listener/auth/outbound'})
    elif event.startswith(('socket.connect', 'socket.getaddrinfo', 'socket.gethostby', 'socket.sendto')) or event in {
            'subprocess.Popen', 'os.system', 'os.exec', 'os.posix_spawn', 'os.mkdir', 'os.remove', 'os.rename'}:
        deny(event, args)

names = {'start_auth_flow', 'get_credential_store', 'get_authenticated_google_service',
    '_find_any_credentials', 'check_client_secrets', '_acquire_http',
    'save_credentials_to_session', 'get_oauth21_session_store',
    '_get_auth_context', '_authenticate_service', 'get_authenticated_google_service_oauth21',
    '_get_service_account_credentials', 'get_access_token', 'ensure_session_from_access_token',
    'configure_server_for_http'}
classes = {'OAuth21SessionStore', 'WorkspaceGoogleProvider', 'InstalledAppFlow',
           'LocalDirectoryCredentialStore', 'CredentialStore'}

def profile(frame, event, arg):
    if event == 'call':
        module = frame.f_globals.get('__name__', '')
        name = frame.f_code.co_name
        cls = type(frame.f_locals.get('self')).__name__
        if (module.startswith(('auth.', 'core.', 'google_auth_oauthlib.', 'fastmcp.server.auth.')) and (name in names or (name == '__init__' and cls in classes))) or (
                module.startswith('google.auth') and name == 'default') or (
                module.startswith('google.oauth2') and name == 'refresh') or (
                module == 'webbrowser' and name.startswith('open')):
            deny('forbidden entry', module + '.' + name + ':' + cls)
    elif event == 'c_call' and isinstance(getattr(arg, '__self__', None), socket.socket) and getattr(arg, '__name__', '') in {
            'listen', 'connect', 'connect_ex', 'sendto', 'send', 'sendall', 'sendmsg'}:
        deny('socket method', arg.__name__)

sys.addaudithook(audit)
sys.setprofile(profile)
sys.path.insert(0, str(RUNTIME/'strict-copy'))
# Override only our package source, keeping patched upstream and dependencies prepared.
import cercano_google_strict
cercano_google_strict.__path__ = [str(SOURCE)]
from cercano_google_strict import workspace_app as w, upstream_strict as s
from cercano_google_strict import private_admission as a
try:
    w.create_private_workspace_app(None)
except a.AdmissionDenied:
    pass
else:
    raise AssertionError('missing policy accepted')
assert 'fastmcp' not in sys.modules and 'gtasks.tasks_tools' not in sys.modules
policy = s.ApprovedToolPolicy('gtasks.tasks_tools.list_task_lists', 'tasks', 'v1',
    frozenset({'https://www.googleapis.com/auth/tasks.readonly'}))
app = w.create_private_workspace_app(policy)
assert 'core.server' not in sys.modules
import auth.oauth21_session_store as store
assert store._global_store is None
import asyncio
async def lifecycle():
    incoming, outgoing = asyncio.Queue(), asyncio.Queue()
    async def execute():
        await app({'type':'lifespan'}, incoming.get, outgoing.put)
        assert s._policy.get() is None
    task = asyncio.create_task(execute())
    await incoming.put({'type':'lifespan.startup'})
    assert (await outgoing.get())['type'] == 'lifespan.startup.complete'
    await incoming.put({'type':'lifespan.shutdown'})
    assert (await outgoing.get())['type'] == 'lifespan.shutdown.complete'
    await task
asyncio.run(lifecycle())
# Static discovery reads are legitimate, unlike credential/config-store reads.
from googleapiclient.discovery_cache import get_static_doc
assert get_static_doc('tasks', 'v1')
import urllib3.util.connection as connection
import inspect
probe_source = inspect.getsource(connection._has_ipv6)
assert 'sock.close()' in probe_source and '.listen(' not in probe_source
assert not forbidden
assert len(binds) == 1, f'expected exactly one local IPv6 capability probe, got {binds!r}'
sys.setprofile(None)
if '--tests' in sys.argv:
    # Warm regression phase, distinct from the pre-import entry-sentinel evidence.
    os.environ['PYTEST_DISABLE_PLUGIN_AUTOLOAD'] = '1'
    import pytest
    result = pytest.main(['-v', '-s', '-p', 'no:logging', '-p', 'no:cacheprovider', '--confcutdir=' + str(SOURCE),
                          str(SOURCE/'upstream_test_strict.py')])
    raise SystemExit(result)
print(json.dumps({'binds': binds, 'bind_count': len(binds), 'forbidden': forbidden,
    'allowed_reads': sorted(set(reads)), 'static_probe_source': probe_source,
    'note': 'No inherited host listener exercised here; separate owned-host fixture owns that evidence.'}, indent=2))
