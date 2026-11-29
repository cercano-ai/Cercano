#!/usr/bin/env python3
"""Offline AST inventory. Never imports upstream; conservative, not an admission policy."""
import argparse
import ast
from collections import Counter
import hashlib
import json
from pathlib import Path
import subprocess

PIN = '6df4ad5a9fd1209f1e946c12cdffa64226b5f694'
HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
UPSTREAM = ROOT / 'scratch/google-upstream-runtime/upstream'
TARGETS = {'gmail', 'gcalendar', 'gdrive', 'gdocs', 'gsheets', 'gtasks', 'gslides'}
# Module families are not API identifiers (notably Gmail, Script, People, Search).
MODULE_API = {
    'gmail': 'gmail', 'gcalendar': 'calendar', 'gdrive': 'drive',
    'gdocs': 'docs', 'gsheets': 'sheets', 'gtasks': 'tasks', 'gslides': 'slides',
    'gappsscript': 'script', 'gchat': 'chat', 'gcontacts': 'people',
    'gforms': 'forms', 'gsearch': 'customsearch', 'core': None,
}
FN = (ast.FunctionDef, ast.AsyncFunctionDef)
UNKNOWN = object()


def expr(node):
    return ast.unparse(node)


def evaluate(node, env):
    if isinstance(node, ast.Constant):
        return node.value
    if isinstance(node, ast.Name):
        return env.get(node.id, UNKNOWN)
    if isinstance(node, (ast.List, ast.Tuple, ast.Set)):
        vals = [evaluate(n, env) for n in node.elts]
        return UNKNOWN if any(v is UNKNOWN for v in vals) else vals
    if isinstance(node, ast.Dict):
        keys = [evaluate(n, env) for n in node.keys if n is not None]
        vals = [evaluate(n, env) for n in node.values]
        if len(keys) != len(vals) or any(v is UNKNOWN for v in keys + vals):
            return UNKNOWN
        return dict(zip(keys, vals))
    return UNKNOWN


class Inventory:
    def __init__(self, root):
        self.root = root
        self.modules = {}
        self.functions = {}
        self.envs = {}
        self.imports = {}
        self.hashes = {}
        for path in sorted(root.rglob('*.py')):
            rel = path.relative_to(root)
            if any(p.startswith('.') or p in {'__pycache__', 'tests'} for p in rel.parts):
                continue
            text = path.read_text()
            module = str(rel.with_suffix('')).replace('/', '.')
            tree = ast.parse(text)
            self.modules[module] = (str(rel), tree)
            self.hashes[str(rel)] = hashlib.sha256(path.read_bytes()).hexdigest()
            self.imports[module] = {a.asname or a.name: f'{n.module}.{a.name}' for n in tree.body if isinstance(n, ast.ImportFrom) for a in n.names}
            for n in ast.walk(tree):
                if isinstance(n, FN):
                    self.functions[(module, n.name, n.lineno)] = n
        for _ in range(4):
            for mod, (_, tree) in self.modules.items():
                env = self.envs.setdefault(mod, {})
                for alias, full in self.imports[mod].items():
                    m, _, name = full.rpartition('.')
                    if name in self.envs.get(m, {}):
                        env[alias] = self.envs[m][name]
                for n in tree.body:
                    if isinstance(n, ast.Assign):
                        val = evaluate(n.value, env)
                        if val is not UNKNOWN:
                            for target in n.targets:
                                if isinstance(target, ast.Name):
                                    env[target.id] = val
        self.groups = self.envs['auth.service_decorator']['SCOPE_GROUPS']

    def evidence(self, mod, node):
        return {'source': f'{self.modules[mod][0]}:{node.lineno}', 'expression': expr(node)}

    def resolve_function(self, mod, name, owner):
        # Lexical nested definitions first; module-level/import references next.
        local = [(m, nm, line) for m, nm, line in self.functions if m == mod and nm == name and owner.lineno < line <= owner.end_lineno]
        if local:
            return local
        imported = self.imports[mod].get(name)
        if imported:
            mod, _, name = imported.rpartition('.')
        candidates = [key for key in self.functions if key[:2] == (mod, name)]
        return candidates if len(candidates) == 1 else []

    def closure(self, seeds):
        found = set()
        pending = list(seeds)
        while pending:
            key = pending.pop()
            if key in found:
                continue
            found.add(key)
            mod, _, _ = key
            fn = self.functions[key]
            # Body only: do not follow auth/error decorator implementations.
            for stmt in fn.body:
                for n in ast.walk(stmt):
                    if isinstance(n, ast.Name) and isinstance(n.ctx, ast.Load):
                        for dep in self.resolve_function(mod, n.id, fn):
                            if not dep[0].startswith('auth.') and dep[0] not in {'core.server', 'core.tool_registry'}:
                                pending.append(dep)
        return sorted(found)

    def scopes(self, mod, fn):
        records = []
        for dec in fn.decorator_list:
            if not isinstance(dec, ast.Call):
                continue
            name = expr(dec.func)
            if name not in {'require_google_service', 'require_multiple_services', '_require_project_action_service'}:
                continue
            rec = self.evidence(mod, dec)
            rec.update(services=[], resolved=[], dynamic=False, action_map=None)
            args = [evaluate(a, self.envs[mod]) for a in dec.args]
            pairs = []
            if name == 'require_google_service' and len(args) >= 2:
                pairs = [(args[0], args[1])]
            elif name == 'require_multiple_services' and args and args[0] is not UNKNOWN:
                pairs = [(v['service_type'], v['scopes']) for v in args[0]]
            elif name == '_require_project_action_service' and args and args[0] is not UNKNOWN:
                pairs = list(args[0].values())
                rec['action_map'] = args[0]
                rec['dynamic'] = True
                rec['dispatch_evidence'] = 'gappsscript/apps_script_tools.py:155-212'
            else:
                rec['dynamic'] = True
            for service, scopes in pairs:
                if service is not UNKNOWN:
                    rec['services'].append(service)
                else:
                    rec['dynamic'] = True
                if scopes is UNKNOWN:
                    rec['dynamic'] = True
                    continue
                for scope in scopes if isinstance(scopes, list) else [scopes]:
                    rec['resolved'].append(self.groups.get(scope, scope))
            rec['resolved'] = sorted(set(rec['resolved']))
            rec['services'] = sorted(set(rec['services']))
            rec['resolution'] = 'conditional-or-unresolved' if rec['dynamic'] else 'static-decorator-only'
            records.append(rec)
        return records

    def tool(self, mod, fn, name=None, seed_extra=(), registration=None):
        key = (mod, fn.name, fn.lineno)
        closure = self.closure([key, *seed_extra])
        scopes, calls, scope_evidence, urls, methods = [], [], [], [], []
        indicators = {'media': [], 'filesystem': [], 'mutation': [], 'send': [], 'share': [], 'delete': [], 'overwrite': []}
        for m, nm, line in closure:
            f = self.functions[m, nm, line]
            scopes.extend(self.scopes(m, f))
            for stmt in f.body:
                for n in ast.walk(stmt):
                    if isinstance(n, ast.Call):
                        callee = expr(n.func)
                        ev = self.evidence(m, n)
                        ev['expression'] = callee
                        calls.append(ev)
                        if callee == 'has_required_scopes' and len(n.args) >= 2:
                            value = evaluate(n.args[1], self.envs[m])
                            scopes.append({**self.evidence(m, n), 'services': [],
                                           'resolved': [] if value is UNKNOWN else [self.groups.get(s, s) for s in value],
                                           'dynamic': True, 'action_map': None,
                                           'resolution': 'conditional-body-grant-check-not-decorator'})
                        low = callee.lower()
                        for category, needles in {
                            'media': ('media', 'upload', 'download', 'export'),
                            'filesystem': ('open', 'write_bytes', 'write_text', 'read_bytes', 'read_text', 'unlink', 'mkdir', 'temporaryfile', 'namedtemporaryfile', 'mkstemp', 'remove', 'rmtree'),
                            'mutation': ('.create', '.insert', '.update', '.patch', '.delete', '.batchupdate', '.send', '.modify', '.trash', '.copy', '.clear', '.append', '.run'),
                            'send': ('.send',), 'share': ('.permissions', '.acl'),
                            'delete': ('.delete', '.trash', '.remove'),
                            'overwrite': ('.update', '.batchupdate', '.clear', 'write_bytes', 'write_text'),
                        }.items():
                            if any(s in low for s in needles):
                                indicators[category].append(ev)
                        for kw in n.keywords:
                            if kw.arg in {'method', 'http_method'}:
                                methods.append(self.evidence(m, kw.value))
                    if isinstance(n, ast.Constant) and isinstance(n.value, str) and n.value.startswith(('https://', 'http://')) and '\n' not in n.value:
                        urls.append(self.evidence(m, n))
                    if isinstance(n, (ast.Assign, ast.AnnAssign, ast.Call)) and ('scope' in expr(n).lower()) and len(expr(n)) < 2500:
                        scope_evidence.append(self.evidence(m, n))
        def unique(items):
            return [json.loads(x) for x in sorted({json.dumps(v, sort_keys=True) for v in items})]
        service = mod.split('.')[0]
        name = name or fn.name
        disposition = 'candidate-seven-app' if service in TARGETS else 'deferred-wider-service'
        if name == 'list_task_lists':
            disposition = 'historical-implemented-sample'
        if name == 'start_google_auth':
            disposition = 'excluded-auth-admin-impersonation'
        dependencies = sorted({s for r in scopes for s in r['services']})
        return {
            'name': name, 'service': service, 'module': mod, 'function': fn.name,
            'feature_summary_source_docstring': (ast.get_docstring(fn) or '').split('\n\n')[0],
            'excluded_paths': ['upstream-auth', 'administrator-privileges', 'service-account-impersonation', 'domain-wide-delegation'],
            'administrative_branch_review': 'unknown-not-an-admission-of-any-admin-branch',
            'source': f'{self.modules[mod][0]}:{fn.lineno}',
            'registration': registration or [self.evidence(mod, d) for d in fn.decorator_list if isinstance(d, ast.Call) and expr(d.func).endswith('.tool')],
            'disposition': disposition, 'runtime_support': 'not-established-by-this-inventory',
            'signature_ast': expr(fn.args), 'decorators': [self.evidence(mod, d) for d in fn.decorator_list],
            'scope_requirements_including_helpers': unique(scopes),
            'scope_body_evidence': unique(scope_evidence),
            'dynamic_scopes': any(r['dynamic'] for r in scopes),
            'resolved_scope_union_lower_bound': sorted({s for r in scopes for s in r['resolved']}),
            'scope_completeness': 'unknown-body-branches-and-external-calls-not-proven',
            'scope_classification': 'unknown-not-verified-against-primary-Google-sources',
            'service_dependencies': dependencies,
            'cross_service_dependencies': [s for s in dependencies if s != MODULE_API[service]],
            'helper_closure': [f'{self.modules[m][0]}:{line}:{nm}' for m, nm, line in closure],
            'call_sites': unique(calls),
            'literal_url_evidence_not_destination_allowlist': unique(urls),
            'explicit_http_method_evidence': unique(methods),
            'http_method_and_destination_completeness': 'unknown-discovery-client-and-dynamic-transport',
            'flags': {k: {'status': 'source-call-indicator' if v else 'unknown', 'evidence': unique(v)} for k, v in indicators.items()},
            'policy': 'deny-until-explicit-reviewed-policy-and-strict-tests; no automatic write replay',
        }

    def reviewed_registration_alias_paths(self):
        """Pin-specific exception ledger, NOT general alias/dataflow resolution.

        Match reviewed AST bindings and retain every call through these aliases,
        including calls inside nested wrappers. Missing bindings fail regeneration.
        """
        paths = []
        specs = [
            ('core.server', 'tool', ['register = super().tool'],
             {'register'}, None),
            ('core.tool_registry', 'wrap_server_tool_method',
             ['original_tool = server.tool',
              'original_decorator = original_tool(*args, **kwargs)'],
             {'original_tool', 'original_decorator'}, 'server.tool = tracking_tool'),
        ]
        for mod, owner, bindings, callees, installation in specs:
            candidates = [f for (m, name, _), f in self.functions.items()
                          if m == mod and name == owner and
                          any(isinstance(n, ast.Assign) and expr(n) == bindings[0]
                              for n in ast.walk(f))]
            if len(candidates) != 1:
                raise ValueError(f'review alias owner drift: {mod}:{owner}')
            nodes = list(ast.walk(candidates[0]))
            def assignment(text):
                matches = [n for n in nodes if isinstance(n, ast.Assign) and expr(n) == text]
                if len(matches) != 1:
                    raise ValueError(f'review alias binding drift: {mod}: {text}')
                return self.evidence(mod, matches[0])
            paths.append({
                'owner': f'{mod}.{owner}',
                'bindings': [assignment(text) for text in bindings],
                'call_sites': [self.evidence(mod, n) for n in sorted(nodes, key=lambda n: getattr(n, 'lineno', 0))
                               if isinstance(n, ast.Call) and expr(n.func) in callees],
                'wrapper_installation': assignment(installation) if installation else None,
                'named_tool_count_contribution': 0,
                'relationship': 'forwarding/application plumbing; non-additive to named registrations',
                'coverage': 'reviewed pin-specific aliases only; arbitrary callable dataflow unknown',
            })
        return paths

    def build(self):
        tools = []
        registration_sites = []
        factories = []
        for mod, (_, tree) in self.modules.items():
            for n in ast.walk(tree):
                if isinstance(n, ast.Call) and (expr(n.func).endswith(('.tool', '.add_tool', '.register_tool'))):
                    registration_sites.append(self.evidence(mod, n))
                if isinstance(n, FN) and any(isinstance(d, ast.Call) and expr(d.func).endswith('.tool') for d in n.decorator_list):
                    tools.append(self.tool(mod, n))
                if isinstance(n, ast.Call) and expr(n.func) == 'create_comment_tools':
                    factories.append((mod, n))
        # The only pinned registration factory. Branches selected by literal file-id parameter.
        for mod, call in factories:
            app, param = [ast.literal_eval(a) for a in call.args[:2]]
            extras = []
            for kw in call.keywords:
                if kw.arg == 'insert_cell_comment' and isinstance(kw.value, ast.Name):
                    target = self.imports[mod].get(kw.value.id, mod + '.' + kw.value.id)
                    target_mod, _, target_name = target.rpartition('.')
                    extras = [key for key in self.functions if key[:2] == (target_mod, target_name)]
            for (m, nm, line), f in self.functions.items():
                if m == 'core.comments' and nm in {'list_comments', 'manage_comment'} and param in [a.arg for a in f.args.args]:
                    name = f'list_{app}_comments' if nm == 'list_comments' else f'manage_{app}_comment'
                    tool = self.tool(m, f, name, extras if nm == 'manage_comment' else (), [self.evidence(mod, call), {'source': 'core/comments.py:258-267', 'expression': 'factory rename and registration'}])
                    tool['module'] = mod
                    tool['service'] = mod.split('.')[0]
                    tool['disposition'] = 'candidate-seven-app'
                    tool['cross_service_dependencies'] = [s for s in tool['service_dependencies'] if s != MODULE_API[tool['service']]]
                    tools.append(tool)
        tools.sort(key=lambda t: (t['service'], t['name']))
        names = [t['name'] for t in tools]
        if len(names) != len(set(names)):
            raise ValueError('duplicate tool names')
        return {'schema_version': 1, 'pin': PIN, 'source_hashes': self.hashes,
                'limitations': ['AST only; no upstream execution or imports', 'Source-present named catalog, not runtime filtered catalog', 'registration_sites counts attribute-call syntax only; registration_alias_paths audits known pin-specific forwarding/application exceptions, not arbitrary dataflow', 'Helper closure is conservative; no instance-method or arbitrary callable dataflow resolution', 'Flags are call-name indicators, not guaranteed execution or exhaustive effects', 'HTTP methods cannot be inferred from discovery method names', 'Unresolved metadata must fail closed; scope union is not consent approval'],
                'registration_sites': registration_sites,
                'registration_alias_paths': self.reviewed_registration_alias_paths(),
                'counts': {'total': len(tools), 'by_service': dict(sorted(Counter(t['service'] for t in tools).items())), 'by_disposition': dict(sorted(Counter(t['disposition'] for t in tools).items())), 'dynamic_scope_tools': sum(t['dynamic_scopes'] for t in tools), 'scope_completeness_unknown': len(tools), 'method_destination_completeness_unknown': len(tools), 'scope_classification_unknown': len(tools)},
                'candidate_scope_union_lower_bound': sorted({s for t in tools if t['disposition'] in {'candidate-seven-app', 'historical-implemented-sample'} for s in t['resolved_scope_union_lower_bound']}),
                'tools': tools}


def render(data):
    out = ['# Pinned Google Workspace static inventory', '', f"Pin: `{PIN}`. **Not runtime support or approved consent.**", '', 'Counts:', '```json', json.dumps(data['counts'], indent=2), '```', '', 'All citations are relative to `scratch/google-upstream-runtime/upstream/`.', 'Machine-readable per-tool scope/decorator, helper, call, method, URL and effect evidence: `inventory.json`.', 'Flags indicate source calls, not proven effects; absent evidence means unknown, never safe/read-only.', 'Scope unions are conservative lower bounds, not exact grants. Google sensitive/restricted classifications are unknown.', '', '| Tool | Service | Disposition | Scope aliases resolved (union) | Dynamic | Source |', '|---|---|---|---|---|---|']
    for t in data['tools']:
        out.append('| ' + ' | '.join([t['name'], t['service'], t['disposition'], ', '.join(s.replace('https://www.googleapis.com/auth/', '') for s in t['resolved_scope_union_lower_bound']) or 'unknown/none established', str(t['dynamic_scopes']), t['source']]) + ' |')
    out += ['', '## Registration accounting (bounded syntax plus reviewed exceptions)', '',
            f"`registration_sites`: {len(data['registration_sites'])} syntactically recognized `.tool`, `.add_tool`, or `.register_tool` calls; not all registration paths.",
            'The separate `registration_alias_paths` ledger below records six reviewed alias forwarding/application calls. These are wrapper plumbing, not six more named tools; total remains 118.',
            'This pin-specific ledger is not a general callable-dataflow completeness proof.', '']
    for path in data['registration_alias_paths']:
        out.append(f"- `{path['owner']}`: bindings " + ', '.join('`' + b['source'] + '`' for b in path['bindings']) +
                   '; forwarding/application calls ' + ', '.join('`' + c['source'] + '`' for c in path['call_sites']) +
                   ('; wrapper installation `' + path['wrapper_installation']['source'] + '`' if path['wrapper_installation'] else '') +
                   '. Named-tool contribution: **0**.')
    out += ['', '## Known resolved scope union for seven apps (NOT consent approval)', '', *['- `' + s + '`' for s in data['candidate_scope_union_lower_bound']], '', '## Extraction limits', '', *['- ' + s for s in data['limitations']], '']
    return '\n'.join(out)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--check', action='store_true')
    args = parser.parse_args()
    head = subprocess.check_output(['git', '-C', str(UPSTREAM), 'rev-parse', 'HEAD'], text=True).strip()
    if head != PIN:
        raise SystemExit(f'wrong upstream pin: {head}')
    data = Inventory(UPSTREAM).build()
    outputs = {'inventory.json': json.dumps(data, indent=2, sort_keys=True) + '\n', 'REPORT.md': render(data)}
    for name, text in outputs.items():
        path = HERE / name
        if args.check:
            if not path.exists() or path.read_text() != text:
                raise SystemExit(f'drift: {path}; review before regeneration')
        else:
            path.write_text(text)
    print(json.dumps(data['counts'], indent=2))


if __name__ == '__main__':
    main()
