"""Static support-ledger drift checks: AST/data only, no upstream/prepare imports."""
import ast
from collections import Counter
from copy import deepcopy
import hashlib
import json
import subprocess
from pathlib import Path
import unittest
from urllib.parse import parse_qsl, urlencode, urlsplit

ROOT = Path(__file__).resolve().parents[2]
HERE = Path(__file__).resolve().parent
BASE = Path('source/server/integrations/google_workspace')
PREFIX = 'https://www.googleapis.com/auth/'
RUNTIME_COMMIT = '5b50eaccb8c2fa16ef03988cd2e07899d258f9e6'
UPSTREAM_PIN = '6df4ad5a9fd1209f1e946c12cdffa64226b5f694'
HOST_COMMIT = 'd19011d92c40033d817a950fc65eb9a6e91adef7'
HOST_EVIDENCE = 'bounded offline host independently reviewed at ' + HOST_COMMIT + '; package/live pending'
REPLACEMENT = 'gdocs.docs_tools.find_and_replace_doc'
DOCS_EVIDENCE = 'source runtime independently reviewed at ' + RUNTIME_COMMIT + '; host/package/live pending'
DRIVE_POLICY = BASE / 'policy_drive_metadata.py'
DRIVE_RUNTIME = BASE / 'upstream_test_drive_metadata.py'
DRIVE = 'gdrive.drive_tools.update_drive_file'
DRIVE_COMMIT = 'e811fce9c1e414858c6961558cede5c6ce738b72'
DRIVE_HOST_TEST = Path('source/server/internal/server/google_drive_metadata_acceptance_test.go')
DRIVE_HOST_CASES = ['shortcut-local-success', 'get-failure', 'ambiguous-patch']
INSTALLED17_COMMIT = '02bdd4a827559b5f52621949111a38c34f8643e3'
PACKAGE = Path('verification/google-workspace-package')
INSTALLED17_PATHS = {str(PACKAGE / name) for name in (
    'reviewed_snapshots.py', 'seventeen_host.py', 'seventeen_host_bootstrap.py',
    'seventeen_host_overlay_test.go', 'seventeen_host_payload.py', 'test_real_bundle.py',
)}
DRIVE_EVIDENCE = ('parent actual -race pass (6.874s), not reviewer execution; not in installed16; '
                  'separate installed17 Drive package evidence at ' + INSTALLED17_COMMIT + '; live disabled')
DRIVE_RUNTIME_LABEL = 'Drive runtime worker report; independent static source review'
DRIVE_HOST_LABEL = ('Parent `-race` pass (6.874s), not reviewer execution; not in installed16; '
                    'separate installed17 Drive package evidence at `02bdd4a82755`; live disabled')
DRIVE_CHECKPOINT_SOURCES = {str(p) for p in (
    DRIVE_POLICY, DRIVE_RUNTIME, DRIVE_HOST_TEST,
    BASE / 'patches/upstream_strict.patch', BASE / 'upstream_prepare.py',
    BASE / 'upstream_strict.py', BASE / 'upstream_test_prepare.py', BASE / 'workspace_app.py',
    DRIVE_HOST_TEST.with_name('google_seven_app_acceptance_test.go'),
    Path('verification/google-workspace-private/seven_app_acceptance_fixture.py'),
    Path('verification/google-workspace-private/test_drive_metadata_attempt_oracle.py'),
)}


SHEETS = 'gsheets.sheets_tools.create_sheet'
SHEETS_POLICY = BASE / 'policy_sheets_add.py'
SHEETS_RUNTIME = BASE / 'upstream_test_sheets_add.py'
SHEETS_UNIT = 'test_policy_sheets_add.py + test_sheets_add_discovery_serialization.py'
SHEETS_SOURCE_COMMIT = '296248ffe9cfa1f474800f81d8d122d58b30e05f'
SHEETS_HOST_COMMIT = '692a71c430cdcb620a572637ef3cd24f8e867176'
SHEETS_HOST_TEST = DRIVE_HOST_TEST.with_name('google_sheets_add_acceptance_test.go')
SHEETS_EVIDENCE = ('focused offline host normal/race passed at ' + SHEETS_HOST_COMMIT
                   + '; separate installed18 package evidence; live disabled')
SHEETS_RUNTIME_LABEL = 'SA; RA:test_mcp_exact_selection_schema_and_wire'
SHEETS_UNSUPPORTED = ('Add one tab only; exactly spreadsheet_id and sheet_name, no extra keys even if null. '
                      'No clear, copy, duplicate, values, insert index, preceding read or arbitrary batch actions.')
SHEETS_HOST_LABEL = 'Focused offline host normal/race passed at `692a71c430cd`; separate reviewed `installed18` evidence retains sequential normal/race passes (not a fresh installed rerun)'
SHEETS_SOURCE_PATHS = {str(p) for p in (
    SHEETS_POLICY, SHEETS_RUNTIME, BASE / 'test_policy_sheets_add.py',
    BASE / 'test_sheets_add_discovery_serialization.py', BASE / 'patches/upstream_strict.patch',
    BASE / 'upstream_prepare.py', BASE / 'upstream_test_prepare.py',
    BASE / 'upstream_strict.py', BASE / 'workspace_app.py',
)}
SHEETS_HOST_PATHS = {str(p) for p in (
    SHEETS_HOST_TEST, DRIVE_HOST_TEST.with_name('google_seven_app_acceptance_test.go'),
    Path('verification/google-workspace-private/seven_app_acceptance_fixture.py'),
)}


TASK_POLICY = BASE / 'policy_tasks_calendar.py'
TASK_RUNTIME = BASE / 'upstream_test_get_task.py'
TASK = 'gtasks.tasks_tools.get_task'
TASK_SOURCE_COMMIT = '39f4d918e1c1676b823f6198b7e62373a8e95829'
TASK_HOST_COMMIT = '6a0685be7b726115b89b7c38586b7f04627f3080'
TASK_HOST_REPORT = 'verification/google-workspace-private/get-task-host-acceptance.md'
TASK_RUNTIME_LABEL = 'TG:test_decorated_discovery_exact_get'
TASK_HOST_LABEL = ('Independent read-only host review PASS; fresh parent race PASS (3.844s); '
                   'neither skipped; separate reviewed `installed19` evidence (retained normal/race passes); no live evidence')
TASK_UNSUPPORTED = ('Exactly task_list_id and task_id (each 1–256 ASCII alphanumeric/_/-); '
                    'no extra keys or write-scope substitution. One bodyless GET; raw response at most '
                    '128 KiB, rendered UTF-8 at most 64 KiB. No link following, pagination, writes, redirects or retries.')
TASK_SOURCE_PATHS = {str(p) for p in (
    TASK_POLICY, TASK_RUNTIME, BASE / 'upstream_prepare.py', BASE / 'upstream_strict.py',
    BASE / 'upstream_test_prepare.py', BASE / 'upstream_test_seven_app.py', BASE / 'workspace_app.py',
)}
TASK_HOST_PATHS = SHEETS_HOST_PATHS - {str(SHEETS_HOST_TEST)} | {
    str(DRIVE_HOST_TEST.with_name('google_tasks_get_acceptance_test.go')), TASK_HOST_REPORT,
}


DRAFT_POLICY = BASE / 'policy_gmail_draft.py'
DRAFT_RUNTIME = BASE / 'upstream_test_gmail_draft.py'
DRAFT = 'gmail.gmail_tools.draft_gmail_message'
DRAFT_SOURCE = 'c52dea4a5b3f6c08fc69d1e64e529fe574b66078'
DRAFT_HOST = 'edd0fae37b9c5e90b823956112cf606e443bab73'
DRAFT_FOLLOWUP = '67afae0990cd49e854fcb46d5ed471bd8931701a'
DRAFT_RUNTIME_LABEL = 'GD:test_mcp_schema_real_discovery_kwargs_and_wire'
DRAFT_HOST_LABEL = ('Focused synthetic host at `edd0fae37b9c`; withheld issuer grant at `67afae0990cd`; '
                    'separate reviewed `installed20` evidence (retained normal/race passes); no live evidence')
DRAFT_UNSUPPORTED = ('Exactly subject, body and explicit include_signature=false. No recipients, signatures, '
                     'reply/forward/threading, attachments or send; no replay on ambiguous loss.')
DRAFT_SOURCE_PATHS = {str(p) for p in (
    DRAFT_POLICY, DRAFT_RUNTIME, BASE / 'patches/gmail_draft.patch', BASE / 'upstream_prepare.py',
    BASE / 'upstream_strict.py', BASE / 'upstream_test_prepare.py', BASE / 'upstream_test_seven_app.py',
    BASE / 'workspace_app.py',
)}
DRAFT_HOST_TEST = DRIVE_HOST_TEST.with_name('google_gmail_draft_acceptance_test.go')
DRAFT_HOST_PATHS = SHEETS_HOST_PATHS - {str(SHEETS_HOST_TEST)} | {str(DRAFT_HOST_TEST)}
DRAFT_CHECKPOINT = dict(
    source_commit=DRAFT_SOURCE, host_commit=DRAFT_HOST, withheld_issuer_grant_commit=DRAFT_FOLLOWUP,
    host_test=dict(path=str(DRAFT_HOST_TEST), entry_point='TestGoogleGmailDraftHostAcceptance',
                   cases=['missing-literal-compose', 'approved-but-issuer-withholds-compose',
                          'permission-and-disconnect', 'ambiguous-post-dispatch']),
    transport='synthetic OAuth and final HTTPS', installed_fixture=False, live_https=False,
)
INSTALLED18 = 'a603bb175ebbb48638cfb693566756751e42a8dd'
INSTALLED19 = 'd5cf235104a2afe426fd0bd545c74adcd157995b'
INSTALLED20 = '388e407e2785ca3d64953da2ca3723e08238e417'
INSTALLED20_PATHS = {str(PACKAGE / name) for name in ('twenty_bundle.py', 'twenty_draft_oracle.py', 'twenty_host.py')}
INSTALLED18_PATHS = {str(PACKAGE / name) for name in (
    'eighteen_bundle.py', 'eighteen_host.py', 'private-host-acceptance.md',
)}
INSTALLED19_PATHS = {str(PACKAGE / name) for name in ('nineteen_bundle.py', 'nineteen_host.py')}


LIST_SOURCE = '5f525f34d3817a0086b165536bc645f1fd80a404'
CALENDAR_SOURCE = 'f92d5f5af871cfa985d5099e02c689b8e929b936'
CALENDAR_HOST = 'c4765724e5b0cce39aeb5804f271cbf40f71a36c'
READ_SOURCE = 'fdd307bdfa64bc33824fe03fbdbe6c0e5ea85e58'
READ_HOST = '810a78f795a3e52d90121c0973e39b92e890b4d7'
ITEM_SOURCE = '2a880a802904f4f420f5e6ce6e57207d8ee88bf0'
ITEM_HOST = '5d36305b92ff20e2429a2ee984ead18a8859cbb0'
LIST_HOST = 'ae56b1c303b480a055d3a0edac002d3b4973fba1'
INSTALLED21 = '687ed5288e886c6964026955dc8f3aae954f1284'
EVENTS = 'gcalendar.calendar_tools.get_events'
READ = 'gsheets.sheets_tools.read_sheet_values'
LIST = 'gtasks.tasks_tools.list_tasks'
ITEM = 'gtasks.tasks_tools.manage_task'
NEW_ROWS = {
    ITEM: ('tasks_item', 'tasks_item', 'title-only-create', 'test_positive_and_fresh_transport',
           f'Synthetic host normal/race passes reported at `{ITEM_HOST[:12]}`; installed/live pending',
           'Exactly action=create, an explicit task_list_id (1–256 ASCII alphanumeric/_/-), and a nonblank single-line title (1–1024 characters). No extra keys (including notes, due, status, parent or previous), default list, update, delete or move. One title-only POST, no redirect, retry or replay after ambiguous loss.'),
    EVENTS: ('calendar_events', 'get_events', 'one-page', 'test_ordinary_exact_discovery_no_retries',
             'Focused synthetic host race pass at `c4765724e5b0`; independently reviewed `installed21`; no live evidence',
             'One page, 1–50 events, explicit UTC window up to 31 days and optional caller-supplied page token. No automatic continuation, link fetch, mutation or freebusy.'),
    READ: ('sheets_read', 'sheets_read', 'bounded-rectangle', 'test_actual_error_diagnostics',
           'Six synthetic host cases passed normal/race at `810a78f795a3`; installed/live pending',
           'Exactly spreadsheet_id and a sheet-qualified two-corner A1 rectangle (up to 1000 rows, 64 columns, 4096 cells). No metadata flags or writes. At most one conditional detail GET, on error-like values only, within the original rectangle with a fixed error-value field mask.'),
    LIST: ('tasks_page', 'list_tasks', 'first-page', 'test_one_page_and_literal_token',
           f'Nine synthetic host cases passed normal/race at `{LIST_HOST[:12]}`; '
           'independent retained-stage/log review, not a fresh rerun; installed/live pending',
           'Exactly task_list_id and integer max_results (1–20). No page_token input, automatic continuation, link fetch, writes or retries. A valid returned continuation token is text only.'),
}
PRIVATE = Path('verification/google-workspace-private')
RECENT_HASHES = (
    ('calendar_events_source', CALENDAR_SOURCE, BASE, (
        'patches/calendar_events.patch', 'policy_calendar_events.py', 'upstream_test_get_events.py',
        'upstream_prepare.py', 'upstream_strict.py', 'upstream_test_prepare.py', 'workspace_app.py')),
    ('calendar_events_host', CALENDAR_HOST, DRIVE_HOST_TEST.parent, (
        'google_calendar_events_acceptance_test.go', 'google_seven_app_acceptance_test.go',
        '../../../../verification/google-workspace-private/seven_app_acceptance_fixture.py')),
    ('installed21', INSTALLED21, PACKAGE, ('installed21.md', 'twenty_one_bundle.py', 'twenty_one_host.py')),
    ('sheets_read_source', READ_SOURCE, BASE, (
        'patches/sheets_read.patch', 'policy_sheets_read.py', 'upstream_test_sheets_read.py',
        'upstream_prepare.py', 'upstream_strict.py', 'upstream_test_launcher.py',
        'upstream_test_prepare.py', 'upstream_test_seven_app.py', 'workspace_app.py')),
    ('sheets_read_host', READ_HOST, PRIVATE, (
        'sheets_read_acceptance_fixture.py', 'sheets-read-host-acceptance.md',
        '../../source/server/internal/server/google_sheets_read_acceptance_test.go')),
    ('list_tasks_source', LIST_SOURCE, BASE, (
        'patches/tasks_page.patch', 'policy_tasks_page.py', 'upstream_test_list_tasks.py',
        'upstream_prepare.py', 'upstream_run_offline.sh', 'upstream_strict.py', 'upstream_test_launcher.py',
        'upstream_test_prepare.py', 'workspace_app.py')),
    ('list_tasks_host', LIST_HOST, PRIVATE, (
        'list_tasks_acceptance_fixture.py', 'list-tasks-host-acceptance.md',
        '../../source/server/internal/server/google_list_tasks_acceptance_test.go')),
    ('tasks_item_source', ITEM_SOURCE, BASE, (
        'policy_tasks_item.py', 'upstream_prepare.py', 'upstream_strict.py', 'upstream_test_launcher.py',
        'upstream_test_prepare.py', 'upstream_test_tasks_item.py', 'workspace_app.py')),
    ('tasks_item_host', ITEM_HOST, PRIVATE, (
        'tasks-item-create-host-acceptance.md', 'tasks_item_create_acceptance_fixture.py',
        '../../source/server/internal/server/google_tasks_item_create_acceptance_test.go')),
)
RECENT_CHECKPOINTS = dict(
    calendar_events_checkpoint=dict(source_commit=CALENDAR_SOURCE, host_commit=CALENDAR_HOST,
                                    host_execution=dict(race='reported pass', cases=2, skipped=False)),
    sheets_read_checkpoint=dict(source_commit=READ_SOURCE, host_commit=READ_HOST,
                               source_execution=dict(reported_passed=781, focused_passed=55),
                               host_execution=dict(normal='reported pass', race='reported pass', cases=6),
                               installed_fixture=False, live_https=False),
    list_tasks_checkpoint=dict(source_commit=LIST_SOURCE, host_commit=LIST_HOST,
                               source_execution=dict(reported_collected=834, reported_passed=834,
                                                     timezone_runs=2, blocked_guard_events=0),
                               host_execution=dict(normal='reported pass', race='reported pass', cases=9,
                                                   skipped=False, race_warnings=False),
                               independent_host_review=dict(kind='retained stage and logs', host_rerun=False),
                               installed_status='pending', live_https=False),
    tasks_item_checkpoint=dict(source_commit=ITEM_SOURCE, host_commit=ITEM_HOST,
                                source_execution=dict(reported_collected=893, reported_passed=893,
                                                      focused_cases=59, timezone_runs=2, blocked_guard_events=0),
                                host_execution=dict(normal='reported pass', race='reported pass',
                                                    cases=['approved-create', 'ambiguous-reset',
                                                           'readonly-is-not-write', 'issuer-withheld-write'],
                                                    skipped=False, race_warnings=False),
                                installed_status='pending', live_https=False),
)


def installed21_fixture():
    return dict(
        status='independently reviewed offline fixture', commit=INSTALLED21,
        source_commit=CALENDAR_SOURCE, host_commit=CALENDAR_HOST, baseline='installed20',
        added_tool=EVENTS, platform='Darwin/arm64', package_checks_passed=54,
        manifest_sha256='469a01359fff43cae7945194f559bfbd2f26eaff80ce9e15917d163d17c44fc6',
        recorded_execution=dict(normal=['shell', 'direct'], race=['shell', 'direct']),
        shell=dict(exact_catalog_count=21, tool_dispatch=False),
        direct=dict(transport='synthetic final HTTPS', operation='calendar.events.list',
                    attempts_by_case=[['barrier'], ['barrier', 'events', 'barrier']]),
        missing_grant=dict(scope=PREFIX + 'calendar.readonly', modes=['shell', 'direct'],
                           initialization='rejected', per_tool_denial=False),
        includes_sheets_cell_read=False, includes_tasks_list=False, live_https=False,
    )


def installed_fixture(count, commit, source, manifest, tool, attempts, grant):
    return dict(
        status='reviewed offline fixture', commit=commit, source_commit=source,
        snapshot='source' + source[:12], manifest_sha256=manifest, added_tool=tool,
        assembly='PASS_DISCOVERY_ONLY', retained_execution=dict(normal='pass', race='pass'),
        evidence_review='not a fresh installed execution',
        shell=dict(exact_catalog_count=count, tool_dispatch=False),
        direct=dict(transport='synthetic final HTTPS', tool=tool, attempts_by_case=attempts),
        missing_grant=dict(scope=PREFIX + grant, modes=['shell', 'direct'],
                           initialization='rejected', per_tool_denial=False),
        includes_gmail_draft=False, live_https=False,
    )


def host_evidence(row):
    if row['tool_id'] in NEW_ROWS:
        return NEW_ROWS[row['tool_id']][4].replace("`", "")
    if row['tool_id'] == DRAFT:
        return ('focused synthetic host at ' + DRAFT_HOST + '; withheld issuer grant at '
                + DRAFT_FOLLOWUP + '; separate reviewed `installed20` evidence (retained normal/race passes); '
                'no live evidence')
    if row['tool_id'] == TASK:
        return TASK_HOST_LABEL[0].lower() + TASK_HOST_LABEL[1:]
    if row['tool_id'] == SHEETS:
        return SHEETS_EVIDENCE
    if row['tool_id'] == DRIVE:
        return DRIVE_EVIDENCE
    if row['tool_id'] == REPLACEMENT:
        return DOCS_EVIDENCE
    return HOST_EVIDENCE if row['disposition'] == 'implemented-offline-only' else 'pending/not selected'


def document_host_evidence(row):
    if row['tool_id'] in NEW_ROWS:
        return NEW_ROWS[row['tool_id']][4]
    if row['tool_id'] == DRAFT:
        return DRAFT_HOST_LABEL
    if row['tool_id'] == TASK:
        return TASK_HOST_LABEL
    if row['tool_id'] == SHEETS:
        return SHEETS_HOST_LABEL
    if row['tool_id'] == DRIVE:
        return DRIVE_HOST_LABEL
    return ('Source runtime reviewed; host/package/live pending' if row['tool_id'] == REPLACEMENT
            else 'Reviewed offline host; package/live pending')


COUNTS = dict(inventory=118, target_seven_app=84, implemented=24,
              deferred_seven_app=60, deferred_wider_service=33, excluded=1)
PARTITION = {'implemented-offline-only': 24, 'deferred-seven-app': 60,
             'deferred-wider-service': 33, 'excluded-auth-admin-impersonation': 1}



def assignment(path, name):
    tree = ast.parse((ROOT / path).read_text())
    return next(n.value for n in tree.body if isinstance(n, ast.Assign)
                and any(isinstance(t, ast.Name) and t.id == name for t in n.targets))


def ceiling():
    """Read literal ceiling + descriptor arguments without executing Python."""
    runtime = assignment(BASE / 'upstream_strict.py', '_RUNTIME')
    assert isinstance(runtime, ast.Dict)
    result = []
    for key, value in zip(runtime.keys, runtime.values):
        service, version, alias, scope, branch, operation = ast.literal_eval(value)
        if isinstance(key, ast.Attribute):
            assert ast.unparse(key) == 'taskcal.GET_TASK'
            tool = ast.literal_eval(assignment(TASK_POLICY, 'GET_TASK'))
            assert tool == TASK
            required = ast.literal_eval(assignment(TASK_POLICY, 'GET_TASK_SCOPE'))
            assert required == PREFIX + scope == PREFIX + 'tasks.readonly'
        else:
            tool = ast.literal_eval(key)
        result.append(dict(tool_id=tool, service=service, version=version,
                           branch=branch, operation=operation, scopes=[PREFIX + scope]))
    for call in assignment(BASE / 'policy_single_operation.py', '_entries').elts:
        assert isinstance(call, ast.Call) and isinstance(call.func, ast.Name)
        assert call.func.id == 'descriptor'
        tool, service, version = [ast.literal_eval(a) for a in call.args[:3]]
        scopes = [PREFIX + s for s in ast.literal_eval(call.args[4])]
        branch, operation = [ast.literal_eval(a) for a in call.args[5:7]]
        result.append(dict(tool_id=tool, service=service, version=version,
                           branch=branch, operation=operation, scopes=scopes))
    scopes = assignment(DRIVE_POLICY, 'SCOPES')
    assert isinstance(scopes, ast.Call) and ast.unparse(scopes.func) == 'frozenset'
    result.append(dict(tool_id=ast.literal_eval(assignment(DRIVE_POLICY, 'TOOL')),
                       service='drive', version='v3', branch='rename-description',
                       ordered_operations=list(ast.literal_eval(assignment(DRIVE_POLICY, 'OPERATIONS'))),
                       scopes=sorted(ast.literal_eval(scopes.args[0]))))
    scopes = assignment(SHEETS_POLICY, 'SCOPES')
    assert isinstance(scopes, ast.Call) and ast.unparse(scopes.func) == 'frozenset'
    fields = dict(tool_id='TOOL', service='SERVICE', version='VERSION',
                  branch='BRANCH', operation='OPERATION')
    result.append(dict({key: ast.literal_eval(assignment(SHEETS_POLICY, name))
                        for key, name in fields.items()}, scopes=sorted(ast.literal_eval(scopes.args[0]))))
    tree = ast.parse((ROOT / DRAFT_POLICY).read_text())
    service, version = ast.literal_eval(next(n.value for n in tree.body if isinstance(n, ast.Assign)
                                             and ast.unparse(n.targets[0]) == '(SERVICE, VERSION)'))
    assert ast.unparse(assignment(DRAFT_POLICY, 'SCOPES')) == 'frozenset({DECORATOR_SCOPE})'
    result.append(dict(tool_id=ast.literal_eval(assignment(DRAFT_POLICY, 'TOOL')),
                       service=service, version=version, branch='recipient-free-create',
                       operation=ast.literal_eval(assignment(DRAFT_POLICY, 'OPERATION')),
                       scopes=[ast.literal_eval(assignment(DRAFT_POLICY, 'DECORATOR_SCOPE'))]))
    for tool, service, version in ((EVENTS, 'calendar', 'v3'), (READ, 'sheets', 'v4'), (LIST, 'tasks', 'v1'), (ITEM, 'tasks', 'v1')):
        module, _, branch, _, _, _ = NEW_ROWS[tool]
        policy = BASE / f'policy_{module}.py'
        descriptor = dict(tool_id=ast.literal_eval(assignment(policy, 'TOOL')),
                          service=service, version=version, branch=branch)
        if tool == READ:
            scopes = assignment(policy, 'SCOPES')
            assert ast.unparse(scopes.func) == 'frozenset'
            descriptor.update(scopes=sorted(ast.literal_eval(scopes.args[0])),
                              operation=ast.literal_eval(assignment(policy, 'VALUES')),
                              conditional_operation=ast.literal_eval(assignment(policy, 'DETAIL')))
        else:
            scope_file, scope_name = ((policy, 'READONLY') if tool == EVENTS else
                                      (policy, 'SCOPE') if tool == ITEM else (TASK_POLICY, 'GET_TASK_SCOPE'))
            scope = ast.literal_eval(assignment(scope_file, scope_name))
            descriptor.update(scopes=[scope], operation=ast.literal_eval(assignment(policy, 'OP')))
        assert descriptor['tool_id'] == tool
        result.append(descriptor)
    return result


def fixture_value(node, names):
    """Resolve only the literal/string expressions used by the wire oracles."""
    if isinstance(node, ast.Name):
        return names[node.id]
    if isinstance(node, ast.Subscript):
        return fixture_value(node.value, names)[ast.literal_eval(node.slice)]
    if isinstance(node, ast.Dict):
        return {ast.literal_eval(k): fixture_value(v, names) for k, v in zip(node.keys, node.values)}
    if isinstance(node, (ast.List, ast.Tuple)):
        return tuple(fixture_value(v, names) for v in node.elts)
    if isinstance(node, ast.JoinedStr):
        return ''.join(str(fixture_value(v.value, names)) if isinstance(v, ast.FormattedValue)
                       else ast.literal_eval(v) for v in node.values)
    if isinstance(node, ast.Call) and ast.unparse(node.func) == 'str' and len(node.args) == 1 and not node.keywords:
        return str(fixture_value(node.args[0], names))
    if isinstance(node, ast.BinOp) and isinstance(node.op, ast.Add):
        return fixture_value(node.left, names) + fixture_value(node.right, names)
    return ast.literal_eval(node)


def recent_case(tool):
    _, suffix, _, test, _, _ = NEW_ROWS[tool]
    fixture = BASE / f'upstream_test_{suffix}.py'
    tree = ast.parse((ROOT / fixture).read_text())
    functions = {n.name: n for n in tree.body if isinstance(n, ast.FunctionDef)}
    helper = 'check_wire' if tool == READ else 'one_post' if tool == ITEM else 'one_get'
    assert any(isinstance(n, ast.Call) and ast.unparse(n.func) == helper
               for n in ast.walk(functions[test]))
    args_node = assignment(fixture, 'ARGS')
    if tool in (EVENTS, ITEM):
        assert ast.unparse(args_node.func) == 'dict' and not args_node.args
        args = {kw.arg: ast.literal_eval(kw.value) for kw in args_node.keywords}
    else:
        args = ast.literal_eval(args_node)
    names = {'ARGS': args, 'args': args}
    comparisons = {ast.unparse(n.test.left): n.test.comparators[0]
                   for n in ast.walk(functions[helper]) if isinstance(n, ast.Assert)
                   and isinstance(n.test, ast.Compare)}
    if tool == READ:
        for name in ('BASE', 'VALUES_URL', 'MASK'):
            names[name] = fixture_value(assignment(fixture, name), names)
        method, url, body = fixture_value(comparisons['first[:3]'], names)
        parsed = urlsplit(url)
        detail_method, detail_base, detail_body = fixture_value(
            comparisons["(method, url.split('?')[0], body)"], names)
        detail = urlsplit(detail_base)
        detail_query = fixture_value(comparisons['parse_qs(urlsplit(url).query)'], names)
        assert detail.netloc == parsed.netloc and all(len(v) == 1 for v in detail_query.values())
        wire = dict(method=method, path=parsed.path, origin=f'{parsed.scheme}://{parsed.netloc}',
                    query=dict(parse_qsl(parsed.query)), body=body,
                    conditional_request=dict(method=detail_method, path=detail.path,
                                             origin=f'{detail.scheme}://{detail.netloc}', body=detail_body,
                                             query={k: v[0] for k, v in detail_query.items()}))
    elif tool == ITEM:
        assert tuple(args) == ast.literal_eval(assignment(BASE / 'policy_tasks_item.py', 'PARAMETERS'))
        method, uri, body = fixture_value(comparisons['(method, uri, json.loads(body))'], names)
        host, = ast.literal_eval(comparisons['wire.connects'])
        parsed = urlsplit(uri)
        wire = dict(method=method, path=parsed.path, origin=f'https://{host}',
                    query=dict(parse_qsl(parsed.query)), body=body)
    else:
        method, path, fragment, body = fixture_value(comparisons['(method, path.path, path.fragment, body)'], names)
        assert fragment == ''
        host, = ast.literal_eval(comparisons['wire.connects'])
        query = next(n.value for n in functions[helper].body if isinstance(n, ast.Assign)
                     and ast.unparse(n.targets[0]) == 'query') if tool == EVENTS else comparisons[
                         'dict(parse_qsl(path.query, strict_parsing=True))']
        wire = dict(method=method, path=path, origin=f'https://{host}',
                    query=dict(fixture_value(query, names)), body=body)
    return dict(arguments=args, evidence=f'{fixture}:{test}', **wire)


def recent_wire_label(case):
    return ' if error-like values, then '.join(
        f"`{r['method']} {r['path']}?{urlencode(sorted(r['query'].items()))}`"
        for r in (case, *([case['conditional_request']] if 'conditional_request' in case else [])))


def cases():
    tools = [r['tool_id'] for r in ceiling()[:5]]
    result = {}
    for filename in ('upstream_test_toolset.py', 'upstream_test_seven_app.py'):
        for row in assignment(BASE / filename, 'CASES').elts:
            key = row.elts[0]
            tool = tools[ast.literal_eval(key.slice)] if isinstance(key, ast.Subscript) else ast.literal_eval(key)
            args, method, path = [ast.literal_eval(a) for a in row.elts[1:]]
            result[tool] = dict(arguments=args, method=method, path=path,
                                evidence=str(BASE / filename) + ':test_actual')
    args = ast.literal_eval(assignment(DRIVE_RUNTIME, 'ARGS'))
    result[DRIVE] = dict(arguments=args, requests=[
        dict(method=method, path='/drive/v3/files/' + args['file_id'])
        for method in ('GET', 'PATCH')],
        evidence=str(DRIVE_RUNTIME) + ':test_pinned_metadata_is_shortcut_local')
    args = ast.literal_eval(assignment(SHEETS_RUNTIME, 'ARGS'))
    url = urlsplit(ast.literal_eval(assignment(SHEETS_RUNTIME, 'URL')))
    # The maintained assertion compares the verb against the literal POST.
    # The body fixture's title references ARGS; do not execute the fixture.
    title = ast.parse("ARGS['sheet_name']", mode='eval').body

    class ResolveTitle(ast.NodeTransformer):
        def visit_Subscript(self, node):
            assert ast.dump(node) == ast.dump(title)
            return ast.Constant(args['sheet_name'])

    body = ast.literal_eval(ResolveTitle().visit(assignment(SHEETS_RUNTIME, 'BODY')))
    result[SHEETS] = dict(arguments=args, method='POST', path=url.path,
                          origin=f'{url.scheme}://{url.netloc}', query=dict(parse_qsl(url.query)),
                          body=body, evidence=str(SHEETS_RUNTIME) + ':test_mcp_exact_selection_schema_and_wire')
    args = ast.literal_eval(assignment(TASK_RUNTIME, 'ARGS'))
    url = urlsplit(ast.literal_eval(assignment(TASK_RUNTIME, 'URL')))
    fixture = ast.parse((ROOT / TASK_RUNTIME).read_text())
    wire_check = next(n for n in fixture.body if isinstance(n, ast.FunctionDef) and n.name == 'one_get')
    wire_tuple = next(n.test.comparators[0] for n in wire_check.body
                      if isinstance(n, ast.Assert) and isinstance(n.test, ast.Compare)
                      and ast.unparse(n.test.left) == '(method, url, body)')
    method, url_ref, body = wire_tuple.elts
    assert ast.unparse(url_ref) == 'URL'
    result[TASK] = dict(arguments=args, method=ast.literal_eval(method), path=url.path,
                        origin=f'{url.scheme}://{url.netloc}', query=dict(parse_qsl(url.query)),
                        body=ast.literal_eval(body), evidence=str(TASK_RUNTIME) + ':' + TASK_RUNTIME_LABEL.split(':')[1])
    call = assignment(DRAFT_RUNTIME, 'ARGS')
    assert isinstance(call, ast.Call) and ast.unparse(call.func) == 'dict' and not call.args
    args = {kw.arg: ast.literal_eval(kw.value) for kw in call.keywords}
    assert tuple(args) == ast.literal_eval(assignment(DRAFT_POLICY, 'PARAMETERS'))
    url = urlsplit(ast.literal_eval(assignment(DRAFT_RUNTIME, 'URL')))
    assert url.geturl() == ast.literal_eval(assignment(DRAFT_POLICY, 'URL'))
    assert ast.literal_eval(assignment(DRAFT_RUNTIME, 'SCOPE')) == ast.literal_eval(
        assignment(DRAFT_POLICY, 'DECORATOR_SCOPE'))
    fixture = ast.parse((ROOT / DRAFT_RUNTIME).read_text())
    wire_check = next(n for n in fixture.body if isinstance(n, ast.FunctionDef) and n.name == 'check_wire')
    method, url_ref = next(n.test.comparators[0].elts for n in wire_check.body
                           if isinstance(n, ast.Assert) and isinstance(n.test, ast.Compare)
                           and ast.unparse(n.test.left) == '(method, url)')
    assert ast.unparse(url_ref) == 'URL'
    result[DRAFT] = dict(arguments=args, method=ast.literal_eval(method), path=url.path,
                         origin=f'{url.scheme}://{url.netloc}', query=dict(parse_qsl(url.query)),
                         evidence=str(DRAFT_RUNTIME) + ':' + DRAFT_RUNTIME_LABEL.split(':')[1])
    result.update({tool: recent_case(tool) for tool in NEW_ROWS})
    return result


class SupportCeiling(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.ledger = json.loads((HERE / 'support-ledger.json').read_text())

    def test_exact_ceiling_and_cases(self):
        rows = [r for r in self.ledger['tools'] if r['disposition'] == 'implemented-offline-only']
        fields = ('tool_id', 'service', 'version', 'branch', 'scopes')
        actual = [{k: r[k] for k in fields + tuple(
            k for k in ('operation', 'ordered_operations', 'conditional_operation') if k in r)} for r in rows]
        self.assertEqual(sorted(actual, key=lambda r:r['tool_id']), sorted(ceiling(), key=lambda r:r['tool_id']))
        self.assertEqual(len(rows), COUNTS['implemented'])
        expected_cases = cases()
        self.assertEqual({r['tool_id'] for r in rows}, set(expected_cases))
        for row in rows:
            self.assertEqual(row['case'], expected_cases[row['tool_id']])
            self.assertEqual(row['host_package_evidence'], host_evidence(row))

    def test_selected_runtime_and_separate_policies_are_explicitly_selectable(self):
        tree = ast.parse((ROOT / BASE / 'upstream_strict.py').read_text())
        policy = next(node for node in tree.body if isinstance(node, ast.ClassDef)
                      and node.name == 'ToolSetPolicy')
        init = next(node for node in policy.body if isinstance(node, ast.FunctionDef)
                    and node.name == '__post_init__')
        selections = [ast.unparse(node) for node in ast.walk(init)
                      if isinstance(node, ast.Compare)]
        self.assertIn('t not in (*_RUNTIME, *_SINGLE, drive.TOOL, sheets.TOOL, sheet_read.TOOL, draft.TOOL, events.TOOL, tasks_page.TOOL, task_item.TOOL)', selections)

    def test_complete_inventory_dispositions(self):
        self.check_dispositions(self.ledger)

    def check_dispositions(self, ledger):
        self.assertEqual(ledger['schema_version'], 1)
        self.assertEqual(ledger['runtime_commit'], ITEM_SOURCE)
        self.assertEqual(ledger['historical_runtime_commit'], RUNTIME_COMMIT)
        for key, checkpoint in RECENT_CHECKPOINTS.items():
            self.assertEqual(ledger[key], checkpoint)
        self.assertEqual(ledger['upstream_pin'], UPSTREAM_PIN)
        self.assertEqual(ledger['host_review_commit'], HOST_COMMIT)
        self.assertEqual(ledger['drive_checkpoint'], dict(
            commit=DRIVE_COMMIT,
            review=dict(independent=True, kind='static source and host test wiring', executed_tests=False),
            host_test=dict(path=str(DRIVE_HOST_TEST), entry_point='TestGoogleDriveMetadataHostAcceptance',
                           cases=DRIVE_HOST_CASES),
            host_execution=dict(executor='parent', mode='-race', result='pass', elapsed_seconds=6.874),
            installed_fixture='installed16', included_in_installed_fixture=False,
        ))
        self.assertEqual(ledger['sheets_add_checkpoint'], dict(
            source_commit=SHEETS_SOURCE_COMMIT, host_commit=SHEETS_HOST_COMMIT,
            source_execution=dict(maintained_passed=565, prepare_normal_passed=5,
                                  prepare_optimized_passed=5, focused_policy_serializer_passed=11),
            host_test=dict(path=str(SHEETS_HOST_TEST), entry_point='TestGoogleSheetsAddHostAcceptance',
                           cases=['success', 'ambiguous-post-send']),
            host_execution=dict(normal='pass', race='pass', skipped=False),
            independent_host_review='static; no blocker reported',
        ))
        self.assertEqual(ledger['get_task_checkpoint'], dict(
            source_commit=TASK_SOURCE_COMMIT,
            source_execution=dict(maintained_passed=592, independent_focused_passed=13, blocked_guard_events=0),
            source_execution_reported_at='source commit',
            host_commit=TASK_HOST_COMMIT, host_report=TASK_HOST_REPORT,
            host_execution=dict(normal='reported pass', race='reported pass', skipped=False),
            independent_host_review=dict(kind='read-only', result='pass', skipped=False),
            parent_race_execution=dict(executor='parent', mode='-race', result='pass',
                                       elapsed_seconds=3.844, skipped=False),
        ))
        self.assertEqual(ledger['gmail_draft_checkpoint'], DRAFT_CHECKPOINT)
        installed20 = installed_fixture(
            20, INSTALLED20, DRAFT_SOURCE,
            'f3e59082a81f486b2e7fd946ef086837b7b963ed5ad4cebf475f34b6cc746fa3',
            DRAFT, [['barrier'], ['barrier', 'draft', 'barrier'],
                    ['barrier', 'draft', 'barrier', 'draft-lost', 'barrier']], 'gmail.compose')
        installed20.update(
            baseline='installed19', includes_gmail_draft=True,
            independent_review=dict(kind='static source and artifact inspection',
                                    result='no blocker reported', host_rerun=False),
            task_results=dict(implementation='failed at summarization',
                              independent_review='failed at summarization', observed_test_failures=False),
            parent_control_comparison='temporary-directory relocation only; no control behavior change',
        )
        installed20['shell']['owned_cleanup'] = True
        installed20['direct'].update(operation='gmail.users.drafts.create', recipient_free_mime=True)
        self.assertEqual(ledger['package_evidence'], dict(
            default_fixture='original5',
            installed16=dict(status='reviewed offline fixture', commit='866be5dfcde81bc751043919ee9a3bbb1e32d1bb',
                             includes_drive_metadata=False, includes_sheets_add=False),
            installed17=dict(
                status='reviewed offline fixture', source_commit=DRIVE_COMMIT, commit=INSTALLED17_COMMIT,
                includes_drive_metadata=True, includes_sheets_add=False, snapshot='sourcee811fce9c1e4',
                manifest_sha256='67ab0beefe14413b884e1b83d3f33492aa34edfb19710471dfc6eb2cc62d20d9',
                independent_execution=dict(normal='pass', race='pass'),
                shell=dict(exact_catalog_count=17, tool_dispatch=False, owned_cleanup=True),
                direct=dict(transport='synthetic final HTTPS', tool=DRIVE, attempts_by_case=[
                    ['GET', 'PATCH', 'barrier'], ['GET-401', 'barrier'], ['GET', 'PATCH-reset', 'barrier'],
                ]),
                missing_grant=dict(scope=PREFIX + 'drive.file', modes=['shell', 'direct'],
                                   initialization='rejected', per_tool_denial=False),
                live_https=False,
            ),
            installed18=installed_fixture(
                18, INSTALLED18, SHEETS_SOURCE_COMMIT,
                '4adf3e83359d9ac97135f04c33423a8ef97054d948eda1882f03644bd62d2912',
                SHEETS, [['add', 'barrier'], ['add-reset', 'barrier']], 'spreadsheets'),
            installed19=installed_fixture(
                19, INSTALLED19, TASK_SOURCE_COMMIT,
                '37de1a9fb18bdd320f1b7e22c7749848fd19c39770cbf4b03b2ae4357a3e11a0',
                TASK, [['get-task', 'barrier'], ['get-task-reset', 'barrier']], 'tasks.readonly'),
            installed20=installed20,
            installed21=installed21_fixture(),
        ))
        self.assertEqual(ledger['counts'], COUNTS)
        inv = json.loads((ROOT / 'verification/google-workspace-inventory/inventory.json').read_text())
        candidate = json.loads((HERE / 'candidate-policy.json').read_text())
        rows = ledger['tools']
        self.assertEqual(Counter(r['disposition'] for r in rows), PARTITION)
        self.assertEqual(len(rows), 118)
        self.assertEqual(len({r['tool_id'] for r in rows}), 118)
        self.assertEqual({r['tool_id'] for r in rows}, {r['module']+'.'+r['name'] for r in inv['tools']})
        self.assertEqual(sum(r['target_seven_app'] for r in rows), 84)
        self.assertEqual({r['tool_id'] for r in rows if r['target_seven_app']}, {r['tool_id'] for r in candidate['tools']})
        dispositions = {r['tool_id']: r['disposition'] for r in rows}
        for name in ('manage_sheet_tab', 'modify_sheet_values'):
            self.assertEqual(dispositions['gsheets.sheets_tools.' + name], 'deferred-seven-app')
        expected_cases = cases()
        for row in rows:
            if row['disposition'] == 'implemented-offline-only':
                runtime = expected_cases[row['tool_id']]['evidence'].split('/')[-1]
                if row['tool_id'] == DRIVE:
                    self.assertEqual(row['unit_runtime_evidence'], runtime + ' (runtime worker report; independent static source review)')
                elif row['tool_id'] == SHEETS:
                    self.assertEqual(row['unit_runtime_evidence'], SHEETS_UNIT + ' + ' + runtime)
                    self.assertEqual(row['known_unsupported_branches'], SHEETS_UNSUPPORTED)
                elif row['tool_id'] == TASK:
                    self.assertEqual(row['unit_runtime_evidence'], TASK_POLICY.name + ' + ' + runtime)
                    self.assertEqual(row['known_unsupported_branches'], TASK_UNSUPPORTED)
                elif row['tool_id'] == DRAFT:
                    self.assertEqual(row['unit_runtime_evidence'], DRAFT_POLICY.name + ' + ' + runtime)
                    self.assertEqual(row['known_unsupported_branches'], DRAFT_UNSUPPORTED)
                elif row['tool_id'] in NEW_ROWS:
                    module, _, _, _, _, unsupported = NEW_ROWS[row['tool_id']]
                    self.assertEqual(row['unit_runtime_evidence'], f'policy_{module}.py + {runtime}')
                    self.assertEqual(row['known_unsupported_branches'], unsupported)
                else:
                    unit = ('test_policy_tasks_calendar.py' if 'toolset' in runtime
                            else 'test_policy_single_operation.py')
                    self.assertEqual(row['unit_runtime_evidence'], unit + ' + ' + runtime)
            else:
                self.assertEqual(row['unit_runtime_evidence'],
                                 'none for strict execution; candidate static evidence only')
            self.assertIn(row['disposition'], ('implemented-offline-only', 'deferred-seven-app', 'deferred-wider-service', 'excluded-auth-admin-impersonation'))
            self.assertIs(row['target_seven_app'], row['disposition'] in
                          ('implemented-offline-only', 'deferred-seven-app'))
            if row['disposition'] == 'excluded-auth-admin-impersonation':
                self.assertEqual(row['tool_id'], 'core.server.start_google_auth')
            self.assertEqual(row['host_package_evidence'], host_evidence(row))
            self.assertTrue(row['reason'])
            self.assertFalse(row['live_approved'])
            self.assertFalse(row['candidate_metadata_is_authority'])

    def test_source_and_historical_artifact_drift(self):
        checkpoints = (
            (RUNTIME_COMMIT, self.ledger['source_sha256']),
            (DRIVE_COMMIT, self.ledger['drive_checkpoint_sha256']),
            (SHEETS_SOURCE_COMMIT, self.ledger['sheets_add_source_sha256']),
            (SHEETS_HOST_COMMIT, self.ledger['sheets_add_host_sha256']),
            (INSTALLED17_COMMIT, self.ledger['installed17_sha256']),
            (TASK_SOURCE_COMMIT, self.ledger['get_task_source_sha256']),
            (TASK_HOST_COMMIT, self.ledger['get_task_host_sha256']),
            (INSTALLED18, self.ledger['installed18_sha256']),
            (DRAFT_SOURCE, self.ledger['gmail_draft_source_sha256']),
            (INSTALLED19, self.ledger['installed19_sha256']),
            (DRAFT_HOST, self.ledger['gmail_draft_host_sha256']),
            (DRAFT_FOLLOWUP, self.ledger['gmail_draft_host_followup_sha256']),
        )
        expected_path_sets = (
            DRIVE_CHECKPOINT_SOURCES, SHEETS_SOURCE_PATHS, SHEETS_HOST_PATHS, INSTALLED17_PATHS,
            TASK_SOURCE_PATHS, TASK_HOST_PATHS, INSTALLED18_PATHS, DRAFT_SOURCE_PATHS,
            INSTALLED19_PATHS, DRAFT_HOST_PATHS, DRAFT_HOST_PATHS,
        )
        self.assertEqual(len(checkpoints) - 1, len(expected_path_sets))
        for (_, hashes), expected_paths in zip(checkpoints[1:], expected_path_sets):
            self.assertEqual(set(hashes), expected_paths)
        for key, commit, base, names in RECENT_HASHES:
            hashes = self.ledger[key + '_sha256']
            self.assertEqual(set(hashes), {str((ROOT / base / name).resolve().relative_to(ROOT)) for name in names})
            checkpoints += ((commit, hashes),)
        latest = {}
        for commit, hashes in checkpoints:
            for path, digest in hashes.items():
                committed = subprocess.check_output(['git', 'show', commit + ':' + path], cwd=ROOT)
                self.assertEqual(hashlib.sha256(committed).hexdigest(), digest, (commit, path))
            latest.update(hashes)
        # The worktree must match each path's newest checkpoint, not a superseded blob.
        for path, digest in latest.items():
            self.assertEqual(hashlib.sha256((ROOT / path).read_bytes()).hexdigest(), digest, path)

    def test_installed20_artifact_drift(self):
        hashes = self.ledger['installed20_sha256']
        self.assertEqual(set(hashes), INSTALLED20_PATHS)
        for path, digest in hashes.items():
            with self.subTest(path=path):
                committed = subprocess.check_output(['git', 'show', INSTALLED20 + ':' + path], cwd=ROOT)
                self.assertEqual(hashlib.sha256(committed).hexdigest(), digest)
                self.assertEqual(hashlib.sha256((ROOT / path).read_bytes()).hexdigest(), digest)

    def test_document_exact_rows(self):
        self.check_document((ROOT / 'docs/google-workspace-strict-support.md').read_text())

    def check_document(self, doc):
        self.assertIn('**24 selected tool IDs**', doc)
        self.assertIn('84 target seven-app IDs = 24 constrained offline IDs + 60 deferred IDs; '
                      'remaining 34 = 33 wider-service deferrals + 1 excluded auth ID.', doc)
        tables = {}
        for line in doc.splitlines():
            if not line.startswith('| `'):
                continue
            cells = [c.strip() for c in line.strip('|').split('|')]
            tool = cells[0].strip('`')
            tables.setdefault(tool, []).append(cells[1:])
        self.assertEqual(set(tables), {r['tool_id'] for r in self.ledger['tools']})
        labels = {'deferred-seven-app': 'Deferred',
                  'deferred-wider-service': 'Deferred wider service',
                  'excluded-auth-admin-impersonation': 'Excluded'}
        for row in self.ledger['tools']:
            entries = tables[row['tool_id']]
            if row['disposition'] != 'implemented-offline-only':
                self.assertEqual(entries, [[labels[row['disposition']], row['reason']]])
                continue
            self.assertEqual(len(entries), 2)
            implementation, positive = entries
            drive = row['tool_id'] == DRIVE
            operations = row['ordered_operations'] if drive else [row['operation']]
            operation_label = ' then '.join('`' + op + '`' for op in operations)
            if 'conditional_operation' in row:
                operation_label += ' then conditional `' + row['conditional_operation'] + '`'
            self.assertEqual(implementation[:4], [row['service'] + '/' + row['version'],
                             row['branch'], operation_label,
                             ' AND '.join('`' + s + '`' for s in row['scopes'])])
            self.assertEqual(implementation[4], (DRIVE_RUNTIME_LABEL if drive else
                                                 SHEETS_RUNTIME_LABEL if row['tool_id'] == SHEETS else
                                                 TASK_RUNTIME_LABEL if row['tool_id'] == TASK else
                                                 DRAFT_RUNTIME_LABEL if row['tool_id'] == DRAFT else
                                                 row['case']['evidence'].split('/')[-1] if row['tool_id'] in NEW_ROWS else
                                                 'TC; RT5:test_actual' if 'toolset' in row['case']['evidence']
                                                 else 'SP; RT10:test_actual'))
            self.assertEqual(implementation[5], document_host_evidence(row))
            self.assertEqual(json.loads(positive[0].strip('`')), row['case']['arguments'])
            requests = row['case']['requests'] if drive else [row['case']]
            if row['tool_id'] in NEW_ROWS:
                self.assertEqual(positive[1], recent_wire_label(row['case']))
            elif row['tool_id'] in (SHEETS, TASK, DRAFT):
                case = row['case']
                self.assertEqual(case['query'], {'alt': 'json'})
                self.assertEqual(positive[1], f"`{case['method']} {case['path']}?alt=json`")
            else:
                self.assertEqual(positive[1], ' then '.join(f"`{r['method']} {r['path']}`" for r in requests))
            self.assertEqual(positive[2], row['known_unsupported_branches'])

    def test_ledger_mutation_fixtures(self):
        def changed(field, value):
            data = deepcopy(self.ledger)
            data[field] = value
            return data
        fixtures = [changed('counts', dict(COUNTS, implemented=999)),
                    changed('runtime_commit', 'not-a-commit'),
                    changed('upstream_pin', '0' * 40),
                    changed('host_review_commit', RUNTIME_COMMIT)]
        data = deepcopy(self.ledger)
        next(r for r in data['tools'] if r['disposition'] == 'deferred-seven-app')['disposition'] = 'excluded-auth-admin-impersonation'
        fixtures.append(data)
        # Preserve totals but violate target/disposition membership.
        data = deepcopy(self.ledger)
        a = next(r for r in data['tools'] if r['disposition'] == 'deferred-seven-app')
        b = next(r for r in data['tools'] if r['disposition'] == 'deferred-wider-service')
        a['disposition'], b['disposition'] = b['disposition'], a['disposition']
        fixtures.append(data)
        for field in ('host_package_evidence', 'unit_runtime_evidence'):
            data = deepcopy(self.ledger)
            data['tools'][0][field] = 'approved'
            fixtures.append(data)
        data = deepcopy(self.ledger)
        data['drive_checkpoint']['review']['executed_tests'] = True
        data['drive_checkpoint']['host_execution']['executor'] = 'reviewer'
        fixtures.append(data)
        data = deepcopy(self.ledger)
        data['drive_checkpoint']['included_in_installed_fixture'] = True
        fixtures.append(data)
        for section, field, value in (
                ('sheets_add_checkpoint', 'host_commit', SHEETS_SOURCE_COMMIT),
                ('installed17', 'status', 'pending'),
                ('installed17', 'commit', DRIVE_COMMIT),
                ('installed17', 'live_https', True),
                ('installed16', 'includes_drive_metadata', True),
                ('installed16', 'includes_sheets_add', True),
                ('installed17', 'includes_sheets_add', True)):
            data = deepcopy(self.ledger)
            section_data = data[section] if section == 'sheets_add_checkpoint' else data['package_evidence'][section]
            section_data[field] = value
            fixtures.append(data)
        for section, field, value in (
                ('shell', 'exact_catalog_count', 18),
                ('shell', 'tool_dispatch', True),
                ('direct', 'attempts_by_case', [['GET-401', 'PATCH', 'barrier']]),
                ('missing_grant', 'initialization', 'accepted'),
                ('missing_grant', 'per_tool_denial', True)):
            data = deepcopy(self.ledger)
            data['package_evidence']['installed17'][section][field] = value
            fixtures.append(data)
        data = deepcopy(self.ledger)
        next(r for r in data['tools'] if r['tool_id'] == SHEETS)['known_unsupported_branches'] = 'Duplicate supported.'
        fixtures.append(data)
        for field, value in (('independent_host_review', 'pending'),
                             ('host_execution', dict(normal='pass', race='pass', skipped=False))):
            data = deepcopy(self.ledger)
            data['get_task_checkpoint'][field] = value
            fixtures.append(data)
        for section, field, value in (
                ('independent_host_review', 'kind', 'runtime execution'),
                ('independent_host_review', 'skipped', True),
                ('parent_race_execution', 'executor', 'reviewer'),
                ('parent_race_execution', 'elapsed_seconds', 3.713),
                ('parent_race_execution', 'skipped', True)):
            data = deepcopy(self.ledger)
            data['get_task_checkpoint'][section][field] = value
            fixtures.append(data)
        for fixture in ('installed18', 'installed19'):
            data = deepcopy(self.ledger)
            data['package_evidence'][fixture] = {'status': 'reviewed offline fixture'}
            fixtures.append(data)
            data = deepcopy(self.ledger)
            data['package_evidence'][fixture]['includes_gmail_draft'] = True
            fixtures.append(data)
        for section, field, value in (
                ('shell', 'exact_catalog_count', 19),
                ('shell', 'tool_dispatch', True),
                ('direct', 'operation', 'gmail.users.messages.send'),
                ('direct', 'attempts_by_case', [['draft-lost', 'draft']]),
                ('missing_grant', 'per_tool_denial', True),
                ('independent_review', 'host_rerun', True),
                ('task_results', 'observed_test_failures', True)):
            data = deepcopy(self.ledger)
            data['package_evidence']['installed20'][section][field] = value
            fixtures.append(data)
        for checkpoint, field, value in (
                ('sheets_read_checkpoint', 'source_commit', LIST_SOURCE),
                ('sheets_read_checkpoint', 'host_commit', READ_SOURCE),
                ('sheets_read_checkpoint', 'installed_fixture', True),
                ('list_tasks_checkpoint', 'host_commit', LIST_SOURCE),
                ('list_tasks_checkpoint', 'live_https', True),
                ('list_tasks_checkpoint', 'installed_status', 'reviewed'),
                ('tasks_item_checkpoint', 'source_commit', LIST_SOURCE),
                ('tasks_item_checkpoint', 'host_commit', ITEM_SOURCE),
                ('tasks_item_checkpoint', 'installed_status', 'reviewed'),
                ('tasks_item_checkpoint', 'live_https', True)):
            data = deepcopy(self.ledger)
            data[checkpoint][field] = value
            fixtures.append(data)
        for section, field, value in (
                ('host_execution', 'cases', 8),
                ('host_execution', 'skipped', True),
                ('host_execution', 'race_warnings', True),
                ('independent_host_review', 'host_rerun', True)):
            data = deepcopy(self.ledger)
            data['list_tasks_checkpoint'][section][field] = value
            fixtures.append(data)
        for field in ('includes_sheets_cell_read', 'includes_tasks_list', 'live_https'):
            data = deepcopy(self.ledger)
            data['package_evidence']['installed21'][field] = True
            fixtures.append(data)
        data = deepcopy(self.ledger)
        data['gmail_draft_checkpoint']['withheld_issuer_grant_commit'] = DRAFT_HOST
        fixtures.append(data)
        # A later tuple must not inherit the historical 15-tuple host label.
        for tool, label in ((SHEETS, HOST_EVIDENCE), (SHEETS, DRIVE_EVIDENCE),
                            (DRIVE, HOST_EVIDENCE), (DRIVE, DOCS_EVIDENCE),
                            (REPLACEMENT, HOST_EVIDENCE), (TASK, HOST_EVIDENCE), (DRAFT, HOST_EVIDENCE),
                            ('gdocs.docs_tools.create_doc', DOCS_EVIDENCE)):
            data = deepcopy(self.ledger)
            next(r for r in data['tools'] if r['tool_id'] == tool)['host_package_evidence'] = label
            fixtures.append(data)
        for i, data in enumerate(fixtures):
            with self.subTest(fixture=i), self.assertRaises(AssertionError):
                self.check_dispositions(data)

    def test_document_mutation_fixtures(self):
        doc = (ROOT / 'docs/google-workspace-strict-support.md').read_text()
        lines = doc.splitlines()
        # Swap row-local fields while preserving every token in the document.
        for column in (2, 3, 4, 5):
            mutated = lines[:]
            indexes = [i for i, line in enumerate(lines) if line.startswith('| `gtasks.tasks_tools.')][:2]
            a, b = [lines[i].split('|') for i in indexes]
            if a[column] == b[column]:
                indexes[1] = next(i for i, line in enumerate(lines) if line.startswith('| `gdrive.drive_tools.search_drive_files`'))
                b = lines[indexes[1]].split('|')
            a[column], b[column] = b[column], a[column]
            for i, cells in zip(indexes, (a, b)):
                mutated[i] = '|'.join(cells)
            with self.subTest(column=column), self.assertRaises(AssertionError):
                self.check_document('\n'.join(mutated))
        for old, new in (('| Deferred |', '| Excluded |'),
                         ('Deferred: event, attendee', 'Supported: event, attendee'),
                         ('no events, freebusy or ACL operations.', 'events supported.'),
                         ('Source runtime reviewed; host/package/live pending', 'Reviewed offline host; package/live pending'),
                         (DRIVE_HOST_LABEL, 'Reviewed offline host; package/live pending'),
                         ('`drive.files.get` then `drive.files.update`', '`drive.files.update` then `drive.files.get`'),
                         ('SP; RT10:test_actual', 'SP; RT5:test_actual'),
                         (SHEETS_HOST_LABEL, 'Reviewed installed17'),
                         (TASK_HOST_LABEL, 'Independently reviewed host'),
                         (DRAFT_HOST_LABEL, 'Reviewed installed19'),
                         (DRAFT_UNSUPPORTED, 'Drafts may include recipients.'),
                         (NEW_ROWS[READ][4], 'Installed Sheets cell reads verified'),
                         (NEW_ROWS[LIST][4], 'Fresh independent host rerun passed; installed/live pending'),
                         (NEW_ROWS[LIST][4], 'Installed Tasks listing verified'),
                         ('then conditional `sheets.spreadsheets.get`', 'then `sheets.spreadsheets.get`'),
                         (NEW_ROWS[LIST][5], 'Automatically follows continuation tokens.'),
                         (NEW_ROWS[ITEM][4], 'Installed task creation verified'),
                         (NEW_ROWS[ITEM][5], 'Allows update and delete.'),
                         ('24 constrained offline IDs + 60 deferred IDs', '19 constrained offline IDs + 65 deferred IDs'),
                         ('No link following, pagination, writes,', 'Link following supported; no pagination, writes,'),
                         ('No clear, copy, duplicate, values,', 'Duplicate supported; no values,'),
                         ('Explicit EDIT only;', 'SUGGEST supported;')):
            self.assertIn(old, doc)
            with self.subTest(text=old), self.assertRaises(AssertionError):
                self.check_document(doc.replace(old, new, 1))


if __name__ == '__main__':
    unittest.main()
