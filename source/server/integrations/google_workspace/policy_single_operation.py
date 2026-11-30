"""INACTIVE finite adapter; no registration, authority, clients or upstream imports.

Pin and source sites are carried by the existing document/Gmail validators.
Schemas describe the admitted subset, not the entire upstream public API.
The host still owns liveness, provenance, one-shot construction/execution and I/O.
"""
from dataclasses import dataclass, replace
import json
import base64
from email import policy as email_policy
from email.parser import BytesParser
import re
from types import MappingProxyType
from urllib.parse import parse_qsl, urlencode, urlsplit

from . import policy_documents as documents
from . import policy_gmail as gmail

PIN = documents.PIN
SCOPE = documents.SCOPE
JSON_LIMIT = 262144  # canonical JSON characters (ASCII serialization)
MIME_LIMIT = 200000  # base64url characters, inside JSON_LIMIT
# Fresh plain send is narrowed to 8000 ASCII characters (existing: 20000).
# This leaves space for HTML escaping, inner CTE and outer base64url;
# transport still validates the actual raw MIME and aggregate JSON, never guesses.
Rejected = documents.Rejected
Deferred = documents.Deferred


def need(ok, reason):
    documents.need(ok, reason)


def obj(properties, required=()):
    return {'type': 'object', 'properties': properties,
            'required': list(required), 'additionalProperties': False}


def string(limit=32768):
    return {'type': 'string', 'minLength': 1, 'maxLength': limit}


def const(value):
    return {'const': value}


def nullable(schema):
    return {'anyOf': [schema, {'type': 'null'}]}


ID = {'type': 'string', 'pattern': '^[A-Za-z0-9_-]{1,256}$'}
BOOL = {'type': 'boolean'}
ROOT = const('root')


@dataclass(frozen=True)
class Descriptor:
    tool: str
    service: str
    version: str
    # Exact positional arguments to @require_google_service, normalized to tuple.
    decorator_scopes: tuple
    scopes: tuple  # literal lower bounds, ALL required
    branch: str
    operation: str
    schema_json: str
    source: str

    @property
    def resource_path(self):
        return tuple(self.operation.split('.')[1:-1])


def descriptor(tool, service, version, decorator, grants, branch, operation, props, required, source):
    schema = obj(props, required)
    schema['$comment'] = ('Also requires policy validators and aggregate canonical JSON <= '
                          '262144 characters, depth <= 32, nodes <= 50000.')
    return Descriptor(tool, service, version, tuple(decorator),
                      tuple(SCOPE + s for s in grants), branch, operation,
                      documents.canonical(schema), source)


# read_sheet_values is deferred entirely: error-valued responses trigger
# _fetch_detailed_sheet_errors -> spreadsheets.get regardless of metadata flags
# (gsheets/sheets_tools.py:344-357; sheets_helpers.py:803-816). A swallowed
# facade rejection would silently lose enrichment, not preserve semantics.
# Finite actual discovery operation paths, including nested collections. No wildcard.
_entries = [
 descriptor('gdrive.drive_tools.search_drive_files', 'drive', 'v3', ('drive_read',), ('drive.readonly',), 'plain-query', 'drive.files.list', {
    'query': {'type':'string','pattern':'^[A-Za-z0-9 _-]{1,256}$'},
    'page_size': {'type':'integer','minimum':1,'maximum':1000},
    'page_token': nullable(string()), 'drive_id':const(None), 'corpora':const(None),
    'file_type':const(None), 'order_by':const(None), 'include_trashed':const(False),
    'include_items_from_all_drives':BOOL, 'detailed':BOOL}, ('query',), 'gdrive/drive_tools.py:171-188,277'),
 descriptor('gdocs.docs_tools.inspect_doc_structure', 'docs', 'v1', ('docs_read',), ('documents.readonly',), 'structure', 'docs.documents.get', {
    'document_id':ID, 'detailed':BOOL, 'tab_id':nullable(ID),
    'preview_chars':nullable({'type':'integer','minimum':0,'maximum':32768})}, ('document_id',), 'gdocs/docs_tools.py:1761-1770,1852'),
 descriptor('gdocs.docs_tools.create_doc', 'docs', 'v1', ('docs_write',), ('documents',), 'empty-root', 'docs.documents.create', {
    'title':string(), 'content':const(''), 'folder_id':ROOT}, ('title',), 'gdocs/docs_tools.py:571-578,608-616'),
 descriptor('gdocs.docs_tools.find_and_replace_doc', 'docs', 'v1', ('docs_write',), ('documents',), 'replace-edit', 'docs.documents.batchUpdate', {
    'document_id':ID, 'find_text':string(),
    'replace_text':{'type':'string','maxLength':32768}, 'match_case':BOOL,
    'write_mode':const('EDIT')}, ('document_id','find_text','replace_text','write_mode'),
    'gdocs/docs_tools.py:1063-1134;gdocs/docs_helpers.py:139-147,1051-1079'),
 descriptor('gsheets.sheets_tools.get_spreadsheet_info', 'sheets', 'v4', ('sheets_read',), ('spreadsheets.readonly',), 'info', 'sheets.spreadsheets.get', {
    'spreadsheet_id':ID}, ('spreadsheet_id',), 'gsheets/sheets_tools.py:154-158,174'),
 descriptor('gsheets.sheets_tools.create_spreadsheet', 'sheets', 'v4', ('sheets_write',), ('spreadsheets',), 'root', 'sheets.spreadsheets.create', {
    'title':string(), 'folder_id':ROOT, 'sheet_names':nullable({'type':'array','minItems':1,'maxItems':100,'uniqueItems':True,'items':string()})}, ('title',), 'gsheets/sheets_tools.py:1555-1562,1593'),
 descriptor('gslides.slides_tools.get_presentation', 'slides', 'v1', ('slides_read',), ('presentations.readonly',), 'deck', 'slides.presentations.get', {
    'presentation_id':ID, 'action':const('deck'), 'page_id':const(None),
    'targets':const(None), 'raw':const(False), 'offset':{'type':'integer','minimum':0,'maximum':100000}, 'after':const(None)}, ('presentation_id',), 'gslides/slides_tools.py:90-102;gslides/slides_helpers.py:345'),
 descriptor('gslides.slides_tools.create_presentation', 'slides', 'v1', ('slides',), ('presentations',), 'create', 'slides.presentations.create', {
    'title':string()}, (), 'gslides/slides_tools.py:45-50,70'),
 descriptor('gmail.gmail_tools.search_gmail_messages', 'gmail', 'v1', ('gmail_read',), ('gmail.readonly',), 'search', 'gmail.users.messages.list', {
    'query':string(8192), 'page_size':{'type':'integer','minimum':1,'maximum':500},
    'page_token':nullable(string(4096)), 'include_headers':const(False)}, ('query',), 'gmail/gmail_tools.py:1747-1755,1792'),
 descriptor('gmail.gmail_tools.manage_gmail_label', 'gmail', 'v1', (SCOPE+'gmail.labels',), ('gmail.labels',), 'create', 'gmail.users.labels.create', {
    'action':const('create'), 'name':string(225), 'label_id':const(None),
    'label_list_visibility':nullable({'enum':['labelShow','labelShowIfUnread','labelHide']}),
    'message_list_visibility':nullable({'enum':['show','hide']}),
    'background_color':const(None), 'text_color':const(None), 'clear_color':const(False)}, ('action','name'), 'gmail/gmail_tools.py:4226-4237,4292'),
 descriptor('gmail.gmail_tools.send_gmail_message', 'gmail', 'v1', ('gmail_read', SCOPE+'gmail.send'), ('gmail.readonly','gmail.send'), 'fresh-plain', 'gmail.users.messages.send', {
    'to':string(254), 'subject':string(200),
    'body':{**string(8000), 'pattern':r'^[\x20-\x7e]+$'},
    'body_format':const('plain'), 'include_signature':const(False),
    **{k:const(None) for k in ('forward_message_id','from_name','thread_id','in_reply_to','references','attachments')},
    'include_forwarded_attachments':const(True), 'cc':nullable(string(254)), 'bcc':nullable(string(254)),
    'from_email':nullable(string(254)), 'direction':{'enum':['auto','ltr']},
    'quote_original':const(False), 'reply_all':const(False), 'priority':const('normal')},
    ('to','subject','body','include_signature'), 'gmail/gmail_tools.py:2621-2622;gmail/gmail_helpers.py:638'),
]
DESCRIPTORS = MappingProxyType({d.tool:d for d in _entries})
del _entries


@dataclass(frozen=True)
class Binding:
    parameter: str
    service: str
    version: str
    scopes: tuple


@dataclass(frozen=True)
class Selected:
    tool: str
    branch: str
    arguments_json: str
    operations: tuple
    bindings: tuple
    # Preserve the original policy selection without flattening its call shape.
    policy_selected: object
    kwargs_json: str
    request_schema_json: str

    def scopes_satisfied(self, granted, configured_approved):
        return set(self.bindings[0].scopes) <= (set(granted) & set(configured_approved))


def _schema_check(value, schema):
    """Small finite schema evaluator for exactly the schema vocabulary above."""
    if 'const' in schema:
        need(type(value) is type(schema['const']) and value == schema['const'], 'unsupported branch')
        return
    if 'anyOf' in schema:
        for candidate in schema['anyOf']:
            try:
                _schema_check(value, candidate)
                return
            except Rejected:
                pass
        raise Rejected('unsupported nullable value')
    if 'enum' in schema:
        need(type(value) is str and value in schema['enum'], 'unsupported enum')
        return
    kind = schema['type']
    types = {'object':dict,'string':str,'integer':int,'boolean':bool,'array':list,'null':type(None)}
    need(type(value) is types[kind], 'argument type')
    if kind == 'object':
        need(set(value) <= set(schema['properties']), 'unknown/private public argument')
        need(set(schema['required']) <= set(value), 'missing required argument')
        for k,v in value.items(): _schema_check(v, schema['properties'][k])
    elif kind == 'string':
        import re
        need(schema.get('minLength',0) <= len(value) <= schema.get('maxLength',32768), 'text limit')
        if 'pattern' in schema: need(re.fullmatch(schema['pattern'], value) is not None, 'text pattern')
    elif kind == 'integer':
        need(schema['minimum'] <= value <= schema['maximum'], 'integer limit')
    elif kind == 'array':
        need(schema['minItems'] <= len(value) <= schema['maxItems'], 'array limit')
        for item in value: _schema_check(item, schema['items'])
        need(len({documents.canonical(v) for v in value}) == len(value), 'duplicates')


def public_schema(tool):
    """Return a fresh subset schema; this is descriptive, never authority."""
    need(type(tool) is str and tool in DESCRIPTORS, 'tool not in finite adapter')
    return json.loads(DESCRIPTORS[tool].schema_json)


def preflight(tool, arguments, *, identity, granted, configured_approved):
    """Before service construction: select ONE literal binding and operation.

    Identity/grants/approval are trusted host inputs, never public arguments.
    arguments_json keeps the validator's defaults/shape; never rewrite upstream
    arguments or output. Return values of the upstream callable remain opaque.
    """
    need(type(tool) is str and tool in DESCRIPTORS, 'tool not in finite adapter')
    documents.canonical(arguments)
    d = DESCRIPTORS[tool]
    _schema_check(arguments, json.loads(d.schema_json))
    if d.branch == 'replace-edit':
        # Reject non-UTF8 scalar strings before service construction, not at send.
        for key in ('find_text', 'replace_text'):
            try:
                size = len(arguments[key].encode('utf-8', errors='strict'))
            except UnicodeError:
                raise Rejected('invalid UTF-8 text') from None
            need(size <= 32768, 'UTF-8 text budget')

    try:
        gmail.mailbox(identity)
        if d.service == 'gmail':
            p = gmail.preflight(tool, arguments, identity=identity, granted=granted,
                                configured_approved=configured_approved)
        else:
            p = documents.preflight(tool, arguments)
    except gmail.Rejected as exc:
        raise Rejected(str(exc)) from None
    need(len(p.calls) == 1, 'not a single operation')
    if d.service != 'gmail':
        need(not p.phase and not p.dependencies and len(p.bindings) == 1, 'dependency deferred')
    a = json.loads(p.arguments_json)
    c = p.calls[0]
    q = json.loads(c.query_json)
    kw = dict(q)
    if d.service == 'gmail':
        kw['userId'] = 'me'
    # Path parameters are discovery kwargs, not query-string passthrough.
    for public, private in (('document_id','documentId'), ('spreadsheet_id','spreadsheetId'), ('presentation_id','presentationId')):
        if public in a: kw[private] = a[public]
    mime = d.operation == 'gmail.users.messages.send'
    if not mime and c.body_json != 'null': kw['body'] = json.loads(c.body_json)
    props = {k:const(v) for k,v in kw.items()}
    if mime:
        props['body'] = obj({'raw':{'type':'string','maxLength':MIME_LIMIT,
                                   'pattern':r'^[A-Za-z0-9_-]+={0,2}$'}}, ('raw',))
    schema = obj(props, tuple(props))
    schema['$comment'] = 'Canonical JSON aggregate <= 262144 characters; MIME additionally validated semantically.'
    selected = Selected(tool, d.branch, p.arguments_json, (d.operation,),
                        (Binding('service',d.service,d.version,d.scopes),), p,
                        documents.canonical(kw), documents.canonical(schema))
    need(selected.scopes_satisfied(granted, configured_approved), 'missing literal approved scopes')
    return selected


def _validate_mime_headers(body):
    """Reject raw parameter ambiguity before the legacy semantic MIME validator.

    Never rewrite MIME. Admit the pinned builder's quoted boundary/UTF-8 forms
    (and the stdlib fixture's casing/folding); no RFC2231 or duplicate parameters.
    Check bounds and the raw-only envelope here too: transport validation may
    be called independently of discovery-kwargs validation.
    """
    need(type(body) is dict and set(body) == {'raw'}, 'raw-only MIME body')
    raw = body['raw']
    need(type(raw) is str and len(raw) <= MIME_LIMIT and
         re.fullmatch(r'[A-Za-z0-9_-]+={0,2}', raw) is not None, 'base64url MIME')
    try:
        decoded = base64.b64decode(body['raw'], altchars=b'-_', validate=True)
        msg = BytesParser(policy=email_policy.default).parsebytes(decoded)
        for part in msg.walk():
            need(not part.defects, 'MIME defects')
            for header in part.values():
                need(not getattr(header, 'defects', ()), 'MIME header defects')
            content_types = [v for k, v in part.raw_items() if k.lower() == 'content-type']
            need(len(content_types) == 1, 'MIME content-type count')
            raw = re.sub(r'\r?\n[ \t]+', ' ', content_types[0])
            pattern = (r'multipart/alternative[ \t]*;[ \t]*boundary="[A-Za-z0-9\'()+_,./:=?-]{1,70}"'
                       if part is msg else r'text/(?:plain|html)[ \t]*;[ \t]*charset="utf-8"')
            need(re.fullmatch(pattern + r'[ \t]*', raw, re.IGNORECASE) is not None,
                 'noncanonical MIME parameters')
    except (ValueError, TypeError) as exc:
        raise Rejected('invalid MIME headers') from exc


def validate_call(selected, operation, kwargs, *, service, version):
    """Exact discovery kwargs before request construction, no common/media args."""
    need(type(selected) is Selected, 'selection type')
    d = DESCRIPTORS[selected.tool]
    need((operation,service,version) == (d.operation,d.service,d.version), 'operation/binding mismatch')
    documents.canonical(kwargs)
    _schema_check(kwargs, json.loads(selected.request_schema_json))
    c = selected.policy_selected.calls[0]
    if service == 'gmail':
        if operation == 'gmail.users.messages.send':
            _validate_mime_headers(kwargs['body'])
        url = gmail.ORIGIN + c.path + ('?' + urlencode(json.loads(c.query_json)) if c.query_json != '{}' else '')
        try:
            gmail.validate_call(selected.policy_selected, 0, site=c.site,
                service=service, version=version, method=c.method, url=url,
                body=kwargs.get('body'))
        except gmail.Rejected as exc:
            raise Rejected(str(exc)) from None
    else:
        documents.validate_call(selected.policy_selected, source=c.source,
            binding='service', method=c.method, origin=c.origin, path=c.path,
            query=json.loads(c.query_json), body=kwargs.get('body'))
    return True


def validate_http(selected, operation, method, url, body=None):
    """Actual transport check; host rejects redirects/retries and duplicate keys.

    This function itself rejects duplicate query keys as all selected queries are
    scalar. It does not consume state or perform I/O.
    """
    need(type(selected) is Selected and selected.operations == (operation,), 'operation mismatch')
    documents.canonical(body)
    d = DESCRIPTORS[selected.tool]
    c = selected.policy_selected.calls[0]
    # Pinned discovery adds alt=json to every selected JSON method, including
    # Slides deck get (whose upstream kwargs contain no query). This is a wire
    # contract only: do not inject it into upstream kwargs or strip actual URLs.
    expected = {**json.loads(c.query_json), 'alt': 'json'}
    wire_policy = replace(selected.policy_selected,
                          calls=(replace(c, query_json=documents.canonical(expected)),))
    origin = gmail.ORIGIN if d.service == 'gmail' else c.origin
    # Each character in the selected, encoded query can expand to at most three
    # wire characters (e.g. + -> %20). No path variants are admitted here.
    url_limit = len(origin + c.path) + (1 + 3 * len(urlencode(expected)) if expected else 0)
    need(type(url) is str and len(url) <= url_limit, 'URL length/type')
    # No empty fragment delimiter, and no query delimiter without a query.
    need('#' not in url and url.count('?') == (1 if expected else 0), 'URL delimiters')
    need(not expected or (url.count('&') + 1 == len(expected) and not url.endswith('?')),
         'query field count')
    try:
        u = urlsplit(url)
        pairs = parse_qsl(u.query, keep_blank_values=True, strict_parsing=True,
                          max_num_fields=len(expected)) if u.query else []
    except (ValueError, TypeError) as exc:
        raise Rejected('invalid URL') from exc
    need(u.scheme == 'https' and not u.fragment and not any(ord(x) <= 32 for x in url), 'URL form')
    need(len(dict(pairs)) == len(pairs), 'duplicate query')
    if d.service == 'gmail':
        if operation == 'gmail.users.messages.send':
            _validate_mime_headers(body)
        try:
            return gmail.validate_call(wire_policy, 0, site=c.site,
                service=d.service, version=d.version, method=method, url=url, body=body)
        except gmail.Rejected as exc:
            raise Rejected(str(exc)) from None
    def wire(v): return str(v).lower() if type(v) is bool else str(v)
    need(dict(pairs) == {k:wire(v) for k,v in expected.items()}, 'query mismatch')
    return documents.validate_call(wire_policy, source=c.source,
        binding='service', method=method, origin=u.scheme+'://'+u.netloc,
        path=u.path, query=expected, body=body)


def preserve_output(selected, result):
    """Integration contract: no reformatting, JSON parsing or output projection."""
    need(type(selected) is Selected, 'selection type')
    return result
