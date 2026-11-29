"""Inactive Gmail source-bound validators. No upstream imports, I/O or runtime grants.

Evidence: pin 6df4ad5a9fd1209f1e946c12cdffa64226b5f694, gmail/gmail_tools.py
and gmail_helpers.py. See scratch/google-gmail-policy.md for integration limits.
"""
import base64
from dataclasses import dataclass
from email import policy
from email.parser import BytesParser
import html
import json
import re
from urllib.parse import urlsplit, parse_qsl

PIN = '6df4ad5a9fd1209f1e946c12cdffa64226b5f694'
PREFIX = 'gmail.gmail_tools.'
SCOPE = 'https://www.googleapis.com/auth/'
ORIGIN = 'https://gmail.googleapis.com'
BASE = '/gmail/v1/users/me/'
METADATA_HEADERS = ('Subject', 'From', 'To', 'Cc', 'Reply-To', 'Message-ID',
                    'In-Reply-To', 'References', 'Date', 'List-Unsubscribe',
                    'Precedence', 'List-Id')


class Rejected(ValueError):
    pass


class Deferred(Rejected):
    """The entire invocation must stop before lookup or mutation."""


def require(ok, reason):
    if not ok:
        raise Rejected(reason)


def text(value, limit=8192, header=False):
    require(type(value) is str and 0 < len(value) <= limit, 'invalid text')
    require(not any(ord(c) < 32 or ord(c) == 127 for c in value), 'control character')
    if header:
        require(value.isascii(), 'non-ASCII headers deferred')
    return value


def segment(value):
    text(value, 256)
    require(re.fullmatch(r'[A-Za-z0-9_-]+', value) is not None, 'unsafe ID')
    return value


def mailbox(value):
    text(value, 254, True)
    require(re.fullmatch(r'[A-Za-z0-9_.+%-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,63}', value) is not None,
            'only bare mailbox supported')
    return value


def label_ids(value, maximum=100):
    require(type(value) is list and 0 < len(value) <= maximum, 'bounded nonempty ID array required')
    for item in value:
        segment(item)
    require(len(set(value)) == len(value), 'duplicate ID')


def canonical(value):
    return json.dumps(value, sort_keys=True, separators=(',', ':'), allow_nan=False)


@dataclass(frozen=True)
class Binding:
    parameter: str = 'service'
    service: str = 'gmail'
    version: str = 'v1'


@dataclass(frozen=True)
class Call:
    site: str
    method: str
    path: str
    query_json: str = '{}'
    body_json: str = 'null'
    mime: bool = False


@dataclass(frozen=True)
class Selected:
    tool: str
    branch: str
    arguments_json: str
    identity: str
    required_scopes: tuple
    calls: tuple
    bindings: tuple = (Binding(),)

    def scopes_satisfied(self, granted, configured_approved):
        return set(self.required_scopes) <= (set(granted) & set(configured_approved))


def required_scopes(tool, arguments):
    """Literal decorator lower bounds; apply adds modify even when deferred."""
    require(type(arguments) is dict, 'arguments must be an object')
    name = tool.removeprefix(PREFIX) if type(tool) is str else ''
    scopes = {
        'search_gmail_messages': ('gmail.readonly',),
        'get_gmail_message_content': ('gmail.readonly',),
        'list_gmail_labels': ('gmail.readonly',),
        'manage_gmail_label': ('gmail.labels',),
        'list_gmail_filters': ('gmail.settings.basic',),
        'manage_gmail_filter': ('gmail.settings.basic',),
        'modify_gmail_message_labels': ('gmail.modify',),
        'batch_modify_gmail_message_labels': ('gmail.modify',),
        'send_gmail_message': ('gmail.readonly', 'gmail.send'),
        'draft_gmail_message': ('gmail.compose',),
    }.get(name)
    if scopes is None or tool != PREFIX + name:
        raise Deferred('unmapped tool')
    if name == 'manage_gmail_filter' and type(arguments.get('action')) is str and arguments['action'].lower().strip() == 'apply':
        scopes += ('gmail.modify',)
    return tuple(SCOPE + s for s in scopes)


def preflight(tool, arguments, *, identity, granted, configured_approved):
    """Pure selection. Trusted identity/grants are NOT public tool arguments."""
    require(type(arguments) is dict, 'arguments must be an object')
    mailbox(identity)
    scopes = required_scopes(tool, arguments)
    require(set(scopes) <= (set(granted) & set(configured_approved)), 'missing approved scope')
    name = tool[len(PREFIX):]
    a = dict(arguments)
    calls = []
    branch = name

    def keys(allowed):
        require(set(a) <= set(allowed.split()), 'unknown or injected argument')

    def call(site, method, path, query=None, body=None, mime=False):
        calls.append(Call(site, method, BASE + path, canonical(query or {}), canonical(body), mime))

    if name == 'manage_gmail_filter':
        keys('action criteria filter_action filter_id dry_run max_messages')
        action = text(a.get('action')).lower().strip()
        if action in ('update', 'apply'):
            raise Deferred('inherited action / apply response closure not admitted')
        require(action in ('create', 'delete'), 'filter action')
        require(a.get('dry_run', False) is False and
                type(a.get('max_messages', 5000)) is int and a.get('max_messages', 5000) == 5000,
                'apply-only arguments')
        branch = action
        if action == 'delete':
            require(a.get('criteria') is None and a.get('filter_action') is None, 'irrelevant criteria/action')
            fid = segment(a.get('filter_id'))
            call('gmail/gmail_tools.py:4492', 'GET', 'settings/filters/' + fid)
            call('gmail/gmail_tools.py:4495', 'DELETE', 'settings/filters/' + fid)
        else:
            require(a.get('filter_id') is None, 'irrelevant filter ID')
            criteria = a.get('criteria')
            require(type(criteria) is dict and criteria and set(criteria) <= {
                'from', 'to', 'subject', 'query', 'negatedQuery', 'hasAttachment',
                'excludeChats', 'size', 'sizeComparison'}, 'filter criteria')
            for key, value in criteria.items():
                if key in ('hasAttachment', 'excludeChats'):
                    require(type(value) is bool, 'criteria boolean')
                elif key == 'size':
                    require(type(value) is int and 0 <= value <= 2147483647, 'criteria size')
                elif key == 'sizeComparison':
                    require(value in ('larger', 'smaller'), 'size comparison')
                else:
                    text(value)
            require(('size' in criteria) == ('sizeComparison' in criteria), 'size pair')
            effect = a.get('filter_action')
            require(type(effect) is dict and effect and set(effect) <= {'addLabelIds', 'removeLabelIds'},
                    'forwarding/unknown filter action forbidden')
            for value in effect.values():
                label_ids(value)
            require(not set(effect.get('addLabelIds', [])) & set(effect.get('removeLabelIds', [])), 'conflicting labels')
            call('gmail/gmail_tools.py:4479', 'POST', 'settings/filters', body={'criteria': criteria, 'action': effect})
        return Selected(tool, branch, canonical(a), identity, scopes, tuple(calls))
    if name == 'batch_modify_gmail_message_labels':
        keys('message_ids add_label_ids remove_label_ids verify thread_ids')
        if a.get('verify', True) is not False:
            raise Deferred('verification must be deferred before any lookup or mutation')
        require(a.get('thread_ids') is None, 'thread mutation deferred')
        ids = a.get('message_ids')
        label_ids(ids, 1000)
        body = {'ids': ids}
        for key, wire in [('add_label_ids', 'addLabelIds'), ('remove_label_ids', 'removeLabelIds')]:
            if a.get(key) is not None:
                label_ids(a[key])
                body[wire] = a[key]
        require(len(body) > 1, 'empty modification')
        require(not set(body.get('addLabelIds', [])) & set(body.get('removeLabelIds', [])), 'conflicting labels')
        call('gmail/gmail_tools.py:4830', 'POST', 'messages/batchModify', body=body)
        return Selected(tool, 'unverified-message-ids', canonical(a), identity, scopes, tuple(calls))
    if name == 'search_gmail_messages':
        keys('query page_size page_token include_headers')
        require(a.get('include_headers', False) is False, 'multipart header search deferred')
        text(a.get('query'))
        size = a.get('page_size', 10)
        require(type(size) is int and 1 <= size <= 500, 'page size')
        q = {'q': a['query'], 'maxResults': size}
        if a.get('page_token') is not None:
            text(a['page_token'], 4096)
            q['pageToken'] = a['page_token']
        call('gmail/gmail_tools.py:1792', 'GET', 'messages', q)
    elif name == 'get_gmail_message_content':
        keys('message_id format body_format full include_headers include_links page_offset page_size expected_sha256')
        mid = segment(a.get('message_id'))
        require(a.get('full', False) is False and a.get('page_offset') is None and
                a.get('expected_sha256') is None and type(a.get('page_size', 20000)) is int and a.get('page_size', 20000) == 20000,
                'storage/pagination deferred')
        require(a.get('format', 'full') == 'metadata' and a.get('body_format', 'text') == 'text',
                'full bodies may fetch attachment-backed content; only metadata supported')
        require(a.get('include_headers', True) is True and a.get('include_links', False) is False,
                'unsupported rendering option')
        call('gmail/gmail_tools.py:1972', 'GET', 'messages/' + mid,
             {'format': 'metadata', 'metadataHeaders': list(METADATA_HEADERS)})
    elif name == 'list_gmail_labels':
        keys('prefix compact include_system')
        if a.get('prefix') is not None:
            text(a['prefix'])
        for k, default in [('compact', False), ('include_system', True)]:
            require(type(a.get(k, default)) is bool, 'boolean required')
        call('gmail/gmail_tools.py:4161', 'GET', 'labels')
    elif name == 'list_gmail_filters':
        keys('')
        call('gmail/gmail_tools.py:4361', 'GET', 'settings/filters')
    elif name == 'manage_gmail_label':
        keys('action name label_id label_list_visibility message_list_visibility background_color text_color clear_color')
        action = a.get('action')
        require(action in ('create', 'update', 'delete'), 'label action')
        branch = action
        if action == 'update':
            raise Deferred('inherited label response merge not yet admitted')
        require(a.get('background_color') is None and a.get('text_color') is None and
                a.get('clear_color', False) is False, 'color branch deferred')
        if action == 'delete':
            require(all(a.get(k) is None for k in ('name', 'label_list_visibility', 'message_list_visibility')),
                    'irrelevant mutation arguments')
            lid = segment(a.get('label_id'))
            require(lid.startswith('Label_'), 'only user labels can be deleted')
            call('gmail/gmail_tools.py:4327', 'GET', 'labels/' + lid)
            call('gmail/gmail_tools.py:4332', 'DELETE', 'labels/' + lid)
        else:
            require(a.get('label_id') is None, 'create cannot bind existing ID')
            text(a.get('name'), 225)
            for key in ('label_list_visibility', 'message_list_visibility'):
                require(a.get(key) is None or type(a[key]) is str and bool(a[key]), 'visibility type')
            lv = a.get('label_list_visibility') or 'labelShow'
            mv = a.get('message_list_visibility') or 'show'
            require(lv in ('labelShow', 'labelShowIfUnread', 'labelHide') and mv in ('show', 'hide'), 'visibility')
            call('gmail/gmail_tools.py:4292', 'POST', 'labels', body={
                'name': a['name'], 'labelListVisibility': lv, 'messageListVisibility': mv})
    elif name == 'modify_gmail_message_labels':
        keys('message_id add_label_ids remove_label_ids')
        mid = segment(a.get('message_id'))
        body = {}
        for key, wire in [('add_label_ids', 'addLabelIds'), ('remove_label_ids', 'removeLabelIds')]:
            value = a.get(key)
            if value is not None:
                require(type(value) is list and len(value) <= 100, 'label IDs must be bounded array')
                for lid in value:
                    segment(lid)
                require(len(set(value)) == len(value), 'duplicate label')
                if value:
                    body[wire] = value
        require(body, 'empty modification')
        require(not set(body.get('addLabelIds', [])) & set(body.get('removeLabelIds', [])), 'conflicting labels')
        call('gmail/gmail_tools.py:4621', 'POST', 'messages/' + mid + '/modify', body=body)
    elif name in ('send_gmail_message', 'draft_gmail_message'):
        keys('to subject body body_format forward_message_id include_forwarded_attachments cc bcc from_name from_email thread_id in_reply_to references attachments include_signature direction quote_original reply_all priority')
        for k in ('forward_message_id', 'from_name', 'thread_id', 'in_reply_to', 'references', 'attachments'):
            require(a.get(k) is None, 'media/reply/sender path deferred: ' + k)
        require(a.get('include_signature', True) is False, 'signature default is not silently disabled')
        require(a.get('quote_original', False) is False and a.get('reply_all', False) is False,
                'reply path deferred')
        require(a.get('include_forwarded_attachments', True) is True, 'forward-only option')
        require(a.get('from_email') in (None, identity), 'sender alias deferred')
        if name == 'draft_gmail_message':
            require(a.get('from_email') == identity, 'draft default sender requires settings lookup')
        for k in ('to', 'cc', 'bcc'):
            if a.get(k) is not None:
                mailbox(a[k])
        if name == 'send_gmail_message':
            mailbox(a.get('to'))
        text(a.get('subject'), 200, True)
        require(bool(a['subject'].strip()), 'subject must not be blank')
        text(a.get('body'), 20000)
        require(a['body'].isascii(), 'non-ASCII compose body deferred')
        require(a.get('body_format', 'plain') == 'plain' and a.get('direction', 'auto') in ('auto', 'ltr')
                and a.get('priority', 'normal') == 'normal', 'compose variant deferred')
        path = 'messages/send' if name == 'send_gmail_message' else 'drafts'
        site = 'gmail/gmail_helpers.py:638' if name == 'send_gmail_message' else 'gmail/gmail_tools.py:3706'
        call(site, 'POST', path, mime=True)
    else:
        raise Deferred('unmapped branch')
    return Selected(tool, branch, canonical(a), identity, scopes, tuple(calls))


def _validate_mime(selected, body):
    a = json.loads(selected.arguments_json)
    if selected.tool == PREFIX + 'draft_gmail_message':
        require(type(body) is dict and set(body) == {'message'}, 'draft envelope')
        body = body['message']
    require(type(body) is dict and set(body) == {'raw'}, 'raw-only MIME body')
    raw = body['raw']
    require(type(raw) is str and len(raw) <= 200000 and re.fullmatch(r'[A-Za-z0-9_-]+={0,2}', raw), 'base64url MIME')
    try:
        decoded = base64.b64decode(raw, altchars=b'-_', validate=True)
        msg = BytesParser(policy=policy.default).parsebytes(decoded)
    except (ValueError, TypeError) as exc:
        raise Rejected('invalid MIME') from exc
    headers = {'mime-version': '1.0', 'subject': a['subject'], 'from': selected.identity}
    headers.update({k: a[k] for k in ('to', 'cc', 'bcc') if a.get(k)})
    names = [k.lower() for k in msg.keys()]
    require(len(names) == len(set(names)) and set(names) == set(headers) | {'content-type'}, 'unexpected/duplicate MIME header')
    require(not msg.defects and msg.get_content_type() == 'multipart/alternative', 'MIME envelope')
    require(not msg.preamble and not msg.epilogue, 'MIME trailing material')
    for k, v in headers.items():
        require(str(msg[k]) == v, 'MIME header not bound to argument')
    require(set(dict(msg.get_params())) == {'multipart/alternative', 'boundary'}, 'MIME parameters')
    parts = list(msg.iter_parts())
    require(len(parts) == 2, 'attachments/nested MIME forbidden')
    escaped = html.escape(a['body'], quote=True).replace('&#x27;', '&#39;')
    escaped = re.sub(r'^ +| +$| {2,}', lambda m: '&nbsp;' * len(m.group()), escaped)
    expected = (a['body'], '<div dir="ltr"><div>' + escaped + '</div></div>')
    for part, subtype, content in zip(parts, ('text/plain', 'text/html'), expected):
        require(not part.defects and not part.is_multipart() and part.get_content_type() == subtype,
                'unexpected MIME part')
        require([k.lower() for k in part.keys()] == ['content-type', 'content-transfer-encoding'], 'part headers')
        require(part.get_content_charset() == 'utf-8' and
                set(dict(part.get_params())) == {subtype, 'charset'}, 'part charset')
        require(part['Content-Transfer-Encoding'] in ('base64', 'quoted-printable'), 'part encoding')
        require(part.get_payload(decode=True) == content.encode('utf-8'), 'MIME body not bound to arguments')


def validate_call(selected, index, *, site, service, version, method, url, body=None):
    """Validate a single exact source call. Host must enforce index ordering ONCE.

    URL is the actual outgoing URL; no discovery/common-query passthrough.
    body is decoded JSON, not raw HTTP. Multipart HTTP transport is never allowed.
    """
    require(type(selected) is Selected and type(index) is int and 0 <= index < len(selected.calls), 'call index')
    c = selected.calls[index]
    require((service, version, site, method) == ('gmail', 'v1', c.site, c.method), 'binding mismatch')
    require(type(url) is str, 'URL type')
    try:
        u = urlsplit(url)
    except ValueError as exc:
        raise Rejected('invalid URL') from exc
    require(u.scheme == 'https' and u.netloc == 'gmail.googleapis.com' and not u.fragment and
            u.path == c.path and '%' not in u.path and not any(ord(x) <= 32 for x in url), 'destination mismatch')
    try:
        pairs = parse_qsl(u.query, keep_blank_values=True, strict_parsing=True) if u.query else []
    except ValueError as exc:
        raise Rejected('invalid query') from exc
    expected = json.loads(c.query_json)
    want = [(k, str(v)) for k, value in expected.items() for v in (value if type(value) is list else [value])]
    require(sorted(pairs) == sorted(want), 'query mismatch')
    if c.mime:
        _validate_mime(selected, body)
    else:
        require(canonical(body) == c.body_json, 'body mismatch')
    return True
