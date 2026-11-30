"""Isolated stdlib policy tests only. No upstream imports, clients or runtime."""
import base64
import ast
import asyncio
import copy
from email.mime.multipart import MIMEMultipart
from email.mime.text import MIMEText
import importlib.util
import html
import re
import json
from pathlib import Path
import sys
import types
import unittest
from urllib.parse import urlencode

# Synthetic package loads ONLY these three pure local files, never __init__.
PACKAGE = '_isolated_single_operation_policy'
pkg = types.ModuleType(PACKAGE)
pkg.__path__ = [str(Path(__file__).parent)]
sys.modules[PACKAGE] = pkg
for name in ('policy_documents', 'policy_gmail', 'policy_single_operation'):
    spec = importlib.util.spec_from_file_location(PACKAGE+'.'+name, Path(__file__).with_name(name+'.py'))
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
p = module
IDENTITY = 'owner@example.com'
CASES = {
 'gdrive.drive_tools.search_drive_files': {'query':'quarterly report'},
 'gdocs.docs_tools.inspect_doc_structure': {'document_id':'doc_1'},
 'gdocs.docs_tools.create_doc': {'title':'Empty'},
 'gdocs.docs_tools.find_and_replace_doc': {'document_id':'doc_1','find_text':'old','replace_text':'new','write_mode':'EDIT'},
 'gsheets.sheets_tools.get_spreadsheet_info': {'spreadsheet_id':'sheet_1'},
 'gsheets.sheets_tools.create_spreadsheet': {'title':'Grid','sheet_names':['One','Two']},
 'gslides.slides_tools.get_presentation': {'presentation_id':'deck_1'},
 'gslides.slides_tools.create_presentation': {},
 'gmail.gmail_tools.search_gmail_messages': {'query':'in:inbox'},
 'gmail.gmail_tools.manage_gmail_label': {'action':'create','name':'Project'},
 'gmail.gmail_tools.send_gmail_message': {'to':'friend@example.com','subject':'Hello','body':'hello','include_signature':False},
}


def select(tool, args=None, **overrides):
    d = p.DESCRIPTORS[tool]
    context = dict(identity=IDENTITY, granted=d.scopes, configured_approved=d.scopes)
    context.update(overrides)
    return p.preflight(tool, CASES[tool] if args is None else args, **context)


def mime_body(a):
    msg = MIMEMultipart('alternative')
    msg['Subject'] = a['subject']
    msg['From'] = IDENTITY
    for key in ('to','cc','bcc'):
        if a.get(key): msg[key.title()] = a[key]
    escaped = html.escape(a['body'], quote=True).replace('&#x27;', '&#39;')
    escaped = re.sub(r'^ +| +$| {2,}', lambda m: '&nbsp;' * len(m.group()), escaped)
    for subtype, content in [('plain', a['body']), ('html', '<div dir="ltr"><div>'+escaped+'</div></div>')]:
        part = MIMEText(content, subtype, 'utf-8')
        del part['MIME-Version']  # upstream web-fidelity MIME omits per-part version
        msg.attach(part)
    return {'raw':base64.urlsafe_b64encode(msg.as_bytes()).decode('ascii')}


# Existing pinned source is a read-only test fixture. No package imports, install,
# service construction or preparation; absence is a failure, never a silent skip.
UPSTREAM = Path(__file__).resolve().parents[4] / 'scratch/google-upstream-runtime/upstream'


def source_function(path, name):
    tree = ast.parse((UPSTREAM / path).read_text())
    return next(n for n in tree.body if isinstance(n, (ast.FunctionDef, ast.AsyncFunctionDef)) and n.name == name)


def extract(path, names, namespace=None):
    ns = {} if namespace is None else namespace
    nodes = [copy.deepcopy(source_function(path, name)) for name in names]
    for node in nodes:
        node.decorator_list = []
    tree = ast.Module(body=[ast.ImportFrom(module='__future__', names=[ast.alias(name='annotations')], level=0)] + nodes,
                      type_ignores=[])
    exec(compile(ast.fix_missing_locations(tree), str(UPSTREAM / path), 'exec'), ns)
    return ns


class PinnedStaticTests(unittest.TestCase):
    def test_all_descriptor_signatures_decorators_and_defaults(self):
        for tool, d in p.DESCRIPTORS.items():
            with self.subTest(tool=tool):
                module, name = tool.rsplit('.', 1)
                node = source_function(module.replace('.', '/')+'.py', name)
                decorator = next(x for x in node.decorator_list if isinstance(x, ast.Call)
                                 and isinstance(x.func, ast.Name) and x.func.id == 'require_google_service')
                scopes_tree = ast.parse((UPSTREAM / 'auth/scopes.py').read_text())
                constants = {n.targets[0].id:n.value for n in scopes_tree.body
                             if isinstance(n, ast.Assign) and isinstance(n.targets[0], ast.Name)}
                def literal(n):
                    if isinstance(n, ast.Name): return ast.literal_eval(constants[n.id])
                    if isinstance(n, (ast.List, ast.Tuple)): return [literal(x) for x in n.elts]
                    return ast.literal_eval(n)
                service, scopes = map(literal, decorator.args)
                self.assertEqual(service, d.service)
                self.assertEqual(tuple(scopes if isinstance(scopes, list) else [scopes]), d.decorator_scopes)
                public = json.loads(d.schema_json)['properties']
                params = [a.arg for a in node.args.args]
                self.assertLessEqual(set(public), set(params))
                defaults = dict(zip(params[-len(node.args.defaults):],
                                    [ast.literal_eval(v) for v in node.args.defaults]))
                # Pinned defaults are part of closure; narrowing must be explicit.
                selected = json.loads(select(tool).arguments_json)
                for key in public.keys() & defaults.keys() - CASES[tool].keys():
                    if key in selected:
                        self.assertEqual(selected[key], defaults[key], (tool, key))

    def test_root_placement_helper_has_no_drive_on_root(self):
        calls = []
        async def place(**kwargs):
            calls.append(kwargs)
        ns = extract('gdrive/drive_helpers.py', ['move_new_file_to_folder'],
                     {'place_created_file_in_folder':place})
        fn = ns['move_new_file_to_folder']
        self.assertEqual(asyncio.run(fn(IDENTITY, 'file_1', 'root', 'create')), '')
        self.assertEqual(calls, [])
        self.assertIn('Placed', asyncio.run(fn(IDENTITY, 'file_1', 'folder_1', 'create')))
        self.assertEqual(len(calls), 1)  # excluded branch really does place

    def test_drive_list_helper_matches_selected_kwargs(self):
        build = extract('gdrive/drive_helpers.py', ['build_drive_list_params'])['build_drive_list_params']
        tool = 'gdrive.drive_tools.search_drive_files'
        for detailed in (True, False):
            for all_drives in (True, False):
                for token in (None, 'next_1'):
                    s = select(tool, {**CASES[tool], 'detailed':detailed,
                        'include_items_from_all_drives':all_drives, 'page_token':token})
                    a = json.loads(s.arguments_json)
                    # Pinned root wraps admitted free text before this helper.
                    escaped = a['query'].replace('\\', '\\\\').replace("'", "\\'")
                    final_query = f"(fullText contains '{escaped}') and trashed=false"
                    actual = build(final_query, a['page_size'],
                        include_items_from_all_drives=all_drives, detailed=detailed,
                        include_permissions=detailed, page_token=token)
                    self.assertEqual(actual, json.loads(s.kwargs_json))

    def test_send_helper_executes_once_without_retries(self):
        calls = []
        class Service:
            def users(self): return self
            def messages(self): return self
            def send(self, **kw):
                calls.append(kw); return self
            def execute(self, **kw):
                calls.append(kw); return {'id':'sent_1'}
        fn = extract('gmail/gmail_helpers.py', ['send_message_once'], {'asyncio':asyncio})['send_message_once']
        body = {'raw':'fixture'}
        self.assertEqual(asyncio.run(fn(Service(), body)), {'id':'sent_1'})
        self.assertEqual(calls, [{'userId':'me', 'body':body}, {'num_retries':0}])
        # Catch handlers must not add another execution or refresh operation.
        node = source_function('gmail/gmail_helpers.py', 'send_message_once')
        self.assertEqual(sum(isinstance(n, ast.Attribute) and n.attr == 'execute'
                             for n in ast.walk(node)), 1)

    def test_error_values_force_second_request_with_all_flags_false(self):
        calls = []
        class Service:
            path = ''
            def spreadsheets(self):
                self.path = 'spreadsheets'; return self
            def values(self):
                self.path += '.values'; return self
            def get(self, **kwargs):
                path = self.path + '.get'; calls.append((path, kwargs))
                result = {'values':[['#DIV/0!']], 'range':'A1'} if '.values.' in path else {}
                return types.SimpleNamespace(execute=lambda:result)
        logger = types.SimpleNamespace(info=lambda *a:None, warning=lambda *a:None)
        ns = dict(asyncio=asyncio, logger=logger, MAX_READ_SHEET_ROWS=1000,
                  _clamp_a1_read_rows=lambda r, n:(r, ''),
                  _a1_range_for_values=lambda r, v:r,
                  _format_sheet_values_rows=lambda *a:'rows',
                  _extract_cell_errors_from_grid=lambda r:[{'message':'division by zero'}],
                  _format_sheet_error_section=lambda **kw:'error details')
        extract('gsheets/sheets_helpers.py', ['_is_sheets_error_token', '_values_contain_sheets_errors',
                '_fetch_grid_metadata', '_fetch_detailed_sheet_errors'], ns)
        extract('gsheets/sheets_tools.py', ['read_sheet_values'], ns)
        result = asyncio.run(ns['read_sheet_values'](Service(), IDENTITY, 'sheet_1', 'A1'))
        self.assertEqual([c[0] for c in calls], ['spreadsheets.values.get','spreadsheets.get'])
        self.assertTrue(calls[1][1]['includeGridData'])
        self.assertIn('error details', result)
        self.assertNotIn('gsheets.sheets_tools.read_sheet_values', p.DESCRIPTORS)

    def test_pinned_mime_builder_exact_bytes_are_preserved(self):
        spec = importlib.util.spec_from_file_location('_pure_pinned_mime', UPSTREAM / 'gmail/gmail_web_mime.py')
        mime = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(mime)  # this file imports only stdlib
        for text in ('hello', ' & < > " \' ', ' '*8000, '&'*8000, '"'*8000):
            tool = 'gmail.gmail_tools.send_gmail_message'
            s = select(tool, {**CASES[tool], 'body':text})
            headers = [('MIME-Version','1.0'), ('From',IDENTITY), ('To',CASES[tool]['to']), ('Subject','Hello')]
            wire = mime.assemble_alternative(headers, text,
                mime.new_message_html(mime.plain_body_to_html(text)), '0000000000000123456789abcdef')
            body = {'raw':mime.encode_raw(wire)}
            before = copy.deepcopy(body)
            self.assertTrue(p.validate_call(s, s.operations[0], {'userId':'me','body':body}, service='gmail', version='v1'))
            c = s.policy_selected.calls[0]
            self.assertTrue(p.validate_http(s, s.operations[0], c.method, p.gmail.ORIGIN+c.path+'?alt=json', body))
            self.assertEqual(body, before)


class SingleOperationTests(unittest.TestCase):
    def kwargs(self, s):
        kw = json.loads(s.kwargs_json)
        if s.operations == ('gmail.users.messages.send',):
            kw['body'] = mime_body(json.loads(s.arguments_json))
        return kw

    def check(self, s, kw):
        b = s.bindings[0]
        return p.validate_call(s,s.operations[0],kw,service=b.service,version=b.version)

    def test_values_read_is_deferred_entirely(self):
        tool = 'gsheets.sheets_tools.read_sheet_values'
        self.assertNotIn(tool, p.DESCRIPTORS)
        with self.assertRaises(p.Rejected):
            p.public_schema(tool)
        with self.assertRaises(p.Rejected):
            p.preflight(tool, {'spreadsheet_id':'sheet_1'}, identity=IDENTITY,
                        granted=(p.SCOPE+'spreadsheets.readonly',),
                        configured_approved=(p.SCOPE+'spreadsheets.readonly',))

    def test_mime_parameter_ambiguity(self):
        s = select('gmail.gmail_tools.send_gmail_message')
        body = self.kwargs(s)['body']
        raw = base64.urlsafe_b64decode(body['raw'])
        changed_messages = [raw.replace(b'charset="utf-8"', b'charset="utf-8"'+tail)
                            for tail in (b'; charset="utf-8"', b'; charset="iso-8859-1"',
                                         b'; CHARSET="UTF-8"', b"; charset*=us-ascii''utf-8")]
        # Root boundary ambiguity must not disappear in a parameter dictionary.
        boundary = raw.split(b'boundary="', 1)[1].split(b'"', 1)[0]
        for extra in (boundary, b'conflict'):
            changed_messages.append(raw.replace(b'boundary="'+boundary+b'"',
                b'boundary="'+boundary+b'"; boundary="'+extra+b'"'))
        c = s.policy_selected.calls[0]
        for changed in changed_messages:
            body = {'raw':base64.urlsafe_b64encode(changed).decode()}
            with self.subTest(changed=changed[:120]):
                with self.assertRaises(p.Rejected):
                    self.check(s, {'userId':'me','body':body})
                with self.assertRaises(p.Rejected):
                    p.validate_http(s, s.operations[0], c.method, p.gmail.ORIGIN+c.path+'?alt=json', body)
        for body in (None, {}, {'raw':None}, {'raw':'bad'}, {'raw':'a'*200001}):
            with self.assertRaises(p.Rejected):
                p.validate_http(s, s.operations[0], c.method, p.gmail.ORIGIN+c.path+'?alt=json', body)

    def test_url_preparse_bounds_and_empty_delimiters(self):
        from unittest.mock import patch
        s = select('gslides.slides_tools.create_presentation')
        c = s.policy_selected.calls[0]
        url = c.origin+c.path
        body = self.kwargs(s)['body']
        for suffix in ('?', '#', '?#'):
            with self.subTest(suffix=suffix), self.assertRaises(p.Rejected):
                p.validate_http(s, s.operations[0], c.method, url+suffix, body)
        with patch.object(p, 'urlsplit', side_effect=AssertionError('parsed oversized URL')):
            with self.assertRaises(p.Rejected):
                p.validate_http(s, s.operations[0], c.method, url+'?'+('x'*1000000), body)

    def test_all_declarations_and_exact_requests(self):
        self.assertEqual(len(p.DESCRIPTORS),11)
        for tool in CASES:
            with self.subTest(tool=tool):
                s = select(tool)
                self.assertEqual(len(s.bindings),1)
                self.assertEqual(s.operations,(p.DESCRIPTORS[tool].operation,))
                self.assertTrue(self.check(s,self.kwargs(s)))
                schema = p.public_schema(tool)
                self.assertFalse(schema['additionalProperties'])
                schema['additionalProperties'] = True
                self.assertFalse(p.public_schema(tool)['additionalProperties'])
                self.assertFalse(json.loads(s.request_schema_json)['additionalProperties'])
                result = object()
                self.assertIs(p.preserve_output(s,result),result)

    def test_no_public_identity_service_or_extra_args(self):
        for tool,args in CASES.items():
            for key in ('service','user_google_email','identity','scopes','unknown'):
                with self.subTest(tool=tool,key=key), self.assertRaises(p.Rejected):
                    select(tool,{**args,key:'injection'})

    def test_reject_before_construction_branches(self):
        bad = {
          'gdrive.drive_tools.search_drive_files':[{'query':"name contains 'x'"},{'file_type':'pdf'},{'include_trashed':True}],
          'gdocs.docs_tools.create_doc':[{'content':'text'},{'folder_id':'folder'},{'folder_id':None}],
          'gsheets.sheets_tools.create_spreadsheet':[{'folder_id':''},{'sheet_names':[]}],
          'gslides.slides_tools.get_presentation':[{'action':'page'},{'raw':True},{'targets':[]}],
          'gmail.gmail_tools.search_gmail_messages':[{'include_headers':True},{'page_size':True}],
          'gmail.gmail_tools.manage_gmail_label':[{'action':'delete'},{'background_color':'#ffffff'}],
          'gmail.gmail_tools.send_gmail_message':[{'include_signature':True},{'attachments':[]},{'thread_id':'id'},{'reply_all':True},{'body_format':'html'},{'from_email':'alias@example.com'}],
        }
        for tool,changes in bad.items():
            for change in changes:
                with self.subTest(tool=tool,change=change), self.assertRaises(p.Rejected):
                    select(tool,{**CASES[tool],**change})
        with self.assertRaises(p.Rejected):
            p.preflight('invented.catchall',{},identity=IDENTITY,granted=(),configured_approved=())

    def test_literal_scope_and_decorator_contract(self):
        tool = 'gmail.gmail_tools.send_gmail_message'
        d = p.DESCRIPTORS[tool]
        self.assertEqual(d.decorator_scopes,('gmail_read',p.SCOPE+'gmail.send'))
        self.assertEqual(d.scopes,(p.SCOPE+'gmail.readonly',p.SCOPE+'gmail.send'))
        for scopes in ((p.SCOPE+'gmail.send',),(p.SCOPE+'gmail.modify',p.SCOPE+'gmail.send')):
            with self.assertRaises(p.Rejected): select(tool,granted=scopes)
        for tool in CASES:
            with self.assertRaises(p.Rejected): select(tool,configured_approved=())

    def test_kwargs_reject_extra_changed_binding_and_mime(self):
        for tool in CASES:
            s = select(tool)
            kw = self.kwargs(s)
            for key in ('fields','quotaUser','uploadType','media_body','requestId'):
                with self.subTest(tool=tool,key=key), self.assertRaises(p.Rejected):
                    self.check(s,{**kw,key:'extra'})
            with self.assertRaises(p.Rejected):
                p.validate_call(s,s.operations[0],kw,service='other',version=s.bindings[0].version)
        s = select('gmail.gmail_tools.send_gmail_message')
        for body in ({'raw':'a'*200001},{'raw':'bad'},{'raw':self.kwargs(s)['body']['raw'],'threadId':'id'}):
            with self.assertRaises(p.Rejected): self.check(s,{'userId':'me','body':body})
        a = json.loads(s.arguments_json); a['body']='changed'
        with self.assertRaises(p.Rejected): self.check(s,{'userId':'me','body':mime_body(a)})

    def test_transport_exactness(self):
        for tool in CASES:
            s = select(tool); c = s.policy_selected.calls[0]
            origin = p.gmail.ORIGIN if s.bindings[0].service == 'gmail' else c.origin
            q = {**json.loads(c.query_json), 'alt':'json'}
            q = {k:str(v).lower() if type(v) is bool else v for k,v in q.items()}
            url = origin+c.path+('?' + urlencode(q) if q else '')
            body = self.kwargs(s).get('body')
            self.assertTrue(p.validate_http(s,s.operations[0],c.method,url,body))
            for wrong in (url.replace('https://','http://'),url+'#fragment',url+('&' if q else '?')+'quotaUser=extra'):
                with self.assertRaises(p.Rejected): p.validate_http(s,s.operations[0],c.method,wrong,body)
            if q:
                key = next(iter(q))
                with self.assertRaises(p.Rejected):
                    p.validate_http(s,s.operations[0],c.method,url+'&'+urlencode({key:q[key]}),body)

    def test_slides_exact_discovery_alt_query(self):
        s = select('gslides.slides_tools.get_presentation')
        c = s.policy_selected.calls[0]
        self.assertEqual(json.loads(s.kwargs_json), {'presentationId':'deck_1'})
        base = c.origin+c.path
        self.assertTrue(p.validate_http(s, s.operations[0], 'GET', base+'?alt=json'))
        for suffix in ('', '?', '?alt=', '?alt=media', '?alt=JSON',
                       '?alt=json&alt=json', '?alt=json&fields=x',
                       '?alt=json#', '?alt=json&'):
            with self.subTest(suffix=suffix), self.assertRaises(p.Rejected):
                p.validate_http(s, s.operations[0], 'GET', base+suffix)
        # alt is discovery-owned wire output, never a public/discovery kwarg.
        with self.assertRaises(p.Rejected):
            self.check(s, {'presentationId':'deck_1', 'alt':'json'})

    def test_conservative_mime_budget(self):
        tool = 'gmail.gmail_tools.send_gmail_message'
        for char in ('&', ' '):
            s = select(tool, {**CASES[tool], 'body':char * 8000})
            kw = self.kwargs(s)
            self.assertLess(len(kw['body']['raw']), p.MIME_LIMIT)
            self.assertTrue(self.check(s, kw))
        for body in ('x' * 8001, '\U0001f600'):
            with self.assertRaises(p.Rejected):
                select(tool, {**CASES[tool], 'body':body})

    def test_aggregate_json_and_immutable_shapes(self):
        tool = 'gsheets.sheets_tools.create_spreadsheet'
        with self.assertRaises(p.Rejected):
            select(tool,{'title':'x','sheet_names':[str(i)+'a'*32760 for i in range(100)]})
        with self.assertRaises(p.Rejected): select(tool,{'title':object()})
        s = select('gdocs.docs_tools.create_doc')
        self.assertEqual(s.arguments_json,s.policy_selected.arguments_json)
        self.assertEqual(json.loads(s.kwargs_json),{'body':{'title':'Empty'}})
        self.assertEqual(p.DESCRIPTORS['gmail.gmail_tools.send_gmail_message'].resource_path,('users','messages'))


if __name__ == '__main__':
    unittest.main()
