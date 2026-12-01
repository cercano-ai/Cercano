"""Offline lifecycle fixture for the pinned 24-tool source ceiling (not activation)."""
import hashlib
import json
from pathlib import Path
import sys
from urllib.parse import parse_qsl

HERE = Path(__file__).resolve().parent
ledger = (HERE.parent / 'google-workspace-policy/support-ledger.json').read_bytes()
assert hashlib.sha256(ledger).hexdigest() == '4eb67787708f98b165cde459d6f2b371513e5c7ff2b641a8ff3dc07e5313835c'
tools = tuple(row['tool_id'] for row in json.loads(ledger)['tools']
              if row['disposition'] == 'implemented-offline-only')
assert len(tools) == 24

# The existing fixture is a script, not an importable helper. Reuse its exact
# guarded bootstrap, prepared-byte verification, and write oracle; substitute
# only its terminal launch so neither the original file nor runtime is edited.
base = HERE / 'tasks_item_create_acceptance_fixture.py'
source = base.read_bytes()
assert hashlib.sha256(source).hexdigest() == 'ab0420313b326113ea2b4d9a5a40872220c98b4115b2797dcf0ad77aa2b67160'
footer = b'launcher.run_private(factory, required_scopes=SCOPES)\n'
assert source.endswith(footer)
runtime, events, attempts, admitted = sys.argv[1:]
sys.argv = [str(base), runtime, events, attempts, admitted, 'approved-create']
fixture = {'__name__': '__main__', '__file__': str(base)}
exec(compile(source[:-len(footer)], str(base), 'exec'), fixture)
discovery = Path(sys.prefix) / 'lib/python3.13/site-packages/googleapiclient/discovery_cache/documents/calendar.v3.json'
assert hashlib.sha256(discovery.read_bytes()).hexdigest() == '8c3010e96ba9963bd7b44d1cf663ee87f270a977575dc25ec0023067943cac1a'
policy = fixture['s'].ToolSetPolicy(tools)
fixture.update(policy=policy, SCOPES=policy.scopes)
append_event = fixture['append_event']


class Connection(fixture['Connection']):
    def request(self, method, uri, body, headers):
        self.calendar = self.host == 'www.googleapis.com'
        if not self.calendar:
            return super().request(method, uri, body, headers)
        append_event(attempts, {'event': 'resource_attempt'})
        current = fixture['a'].current_admission()
        assert (current.email, current.subject) == ('fake@example.test', 'subject')
        assert current.granted_scopes == policy.scopes | {'openid', 'email'}
        assert headers['authorization'] == 'Bearer ACCESS_SENTINEL'
        path, sep, query = uri.partition('?')
        assert method == 'GET' and body is None and sep == '?' and '#' not in uri
        assert path == '/calendar/v3/users/me/calendarList'
        assert parse_qsl(query, keep_blank_values=True, strict_parsing=True) == [('alt', 'json')]
        append_event(events, {'tool': 'gcalendar.calendar_tools.list_calendars',
                              'origin': 'https://' + self.host, 'method': method,
                              'path': path, 'query': {'alt': 'json'}, 'body': None})

    def getresponse(self):
        if self.calendar:
            return fixture['Response']({'items': [{'id': 'offline@example.test',
                                                   'summary': 'Synthetic calendar'}]})
        return super().getresponse()


fixture['httplib2'].SCHEME_TO_CONNECTION['https'] = Connection


def factory():
    app = fixture['factory']()

    async def observed(scope, receive, send):
        # Inside real private admission, outside the actual MCP app. Count all
        # admitted HTTP requests (including discovery), never headers or input.
        if scope['type'] == 'http':
            append_event(admitted, {'event': 'admitted_http'})
        await app(scope, receive, send)

    return observed


fixture['launcher'].run_private(factory, required_scopes=policy.scopes)
