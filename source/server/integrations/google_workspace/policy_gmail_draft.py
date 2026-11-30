"""Inactive, recipient-free Gmail draft policy for the pinned strict copy."""
import base64
import binascii
from dataclasses import dataclass
from email import policy
from email.parser import BytesParser
import re

from .policy_documents import Rejected, need

TOOL = 'gmail.gmail_tools.draft_gmail_message'
SERVICE, VERSION = 'gmail', 'v1'
DECORATOR_SCOPE = 'https://www.googleapis.com/auth/gmail.compose'
SCOPES = frozenset({DECORATOR_SCOPE})
OPERATION = 'gmail.users.drafts.create'
URL = 'https://gmail.googleapis.com/gmail/v1/users/me/drafts?alt=json'
PARAMETERS = ('subject', 'body', 'include_signature')
SUBJECT_LIMIT, BODY_LIMIT = 256, 2048
JSON_LIMIT = 65536
_SUBJECT_BAD = r'[\x00-\x1f\x7f-\x9f\ud800-\udfff]'
_BODY_BAD = r'[\x00-\x08\x0b\x0c\x0e-\x1f\x7f-\x9f\ud800-\udfff]'
_ATOM = r"[A-Za-z0-9!#$%&'*+/=?^_`{|}~-]+"
_LABEL = r'[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?'


def public_schema():
    return {'type': 'object', 'additionalProperties': False, 'required': list(PARAMETERS),
            'properties': {
                'subject': {'type': 'string', 'minLength': 1, 'maxLength': SUBJECT_LIMIT,
                            'not': {'pattern': _SUBJECT_BAD}},
                'body': {'type': 'string', 'maxLength': BODY_LIMIT,
                         'not': {'pattern': _BODY_BAD}},
                'include_signature': {'type': 'boolean', 'const': False}}}


@dataclass(frozen=True)
class Selected:
    subject: str
    body: str
    identity: str
    operations = (OPERATION,)


def preflight(arguments, identity, granted, approved):
    need(SCOPES <= (set(granted) & set(approved)), 'literal approved and granted gmail.compose required')
    need(type(arguments) is dict and all(type(k) is str for k in arguments)
         and set(arguments) == set(PARAMETERS) and arguments['include_signature'] is False,
         'only subject, body and explicit include_signature=false are allowed')
    subject, body = arguments['subject'], arguments['body']
    need(type(subject) is str and 1 <= len(subject) <= SUBJECT_LIMIT
         and subject.strip() == subject and not re.search(_SUBJECT_BAD, subject), 'invalid subject')
    need(type(body) is str and len(body) <= BODY_LIMIT and not re.search(_BODY_BAD, body), 'invalid body')
    need(type(identity) is str and len(identity) <= 254
         and re.fullmatch(rf'{_ATOM}(?:\.{_ATOM})*@{_LABEL}(?:\.{_LABEL})+', identity),
         'invalid admitted sender')
    return Selected(subject, body, identity)


def _object(value, *keys):
    return type(value) is dict and all(type(k) is str for k in value) and value.keys() == set(keys)


def _raw(body):
    need(_object(body, 'message') and _object(body['message'], 'raw'), 'invalid draft envelope')
    raw = body['message']['raw']
    need(type(raw) is str and 0 < len(raw) < JSON_LIMIT, 'invalid raw length/type')
    return raw


def _validate_mime(selected, raw):
    # Inspect the actual nested MIME, not just user inputs or a presumed renderer.
    from gmail.gmail_helpers import _derive_web_bodies
    from gmail.gmail_web_mime import choose_cte

    def lines(text):
        return text.replace('\r\n', '\n').replace('\r', '\n')

    try:
        data = base64.b64decode(raw, altchars=b'-_', validate=True)
        need(base64.urlsafe_b64encode(data).decode('ascii') == raw, 'noncanonical raw base64url')
        need(not re.search(rb'(?<!\r)\n|\r(?!\n)', data), 'non-CRLF MIME framing')
        mime = BytesParser(policy=policy.default).parsebytes(data)
        need(sorted(k.lower() for k in mime.keys()) == ['content-type', 'from', 'mime-version', 'subject']
             and not mime.defects and all(not h.defects for h in mime.values()), 'unexpected MIME headers')
        sender = mime['From']
        need(str(sender) == selected.identity and len(sender.addresses) == 1
             and sender.addresses[0].addr_spec == selected.identity and not sender.addresses[0].display_name
             and all(group.display_name is None for group in sender.groups)
             and str(mime['Subject']) == selected.subject and str(mime['MIME-Version']) == '1.0',
             'sender/subject/MIME-version mismatch')
        boundary = mime.get_boundary()
        need(mime.is_multipart() and mime.get_content_type() == 'multipart/alternative'
             and type(boundary) is str and re.fullmatch(r'0{12}[0-9a-f]{16}', boundary)
             and mime.get_params() == [('multipart/alternative', ''), ('boundary', boundary)]
             and mime.preamble is None and mime.epilogue in (None, ''), 'unexpected multipart framing')
        parts = list(mime.iter_parts())
        need(len(parts) == 2, 'expected precisely two body parts')
        expected = _derive_web_bodies(selected.body, 'plain', 'auto')
        for part, content_type, text in zip(parts, ('text/plain', 'text/html'), expected):
            cte = choose_cte(text)
            need(not part.is_multipart()
                 and sorted(k.lower() for k in part.keys()) == ['content-transfer-encoding', 'content-type']
                 and part.get_params() == [(content_type, ''), ('charset', 'UTF-8')]
                 and str(part['Content-Transfer-Encoding']) == cte
                 and all(not h.defects for h in part.values()), 'unexpected body part metadata')
            expected_bytes = (lines(text).replace('\n', '\r\n') if cte == 'quoted-printable' else text).encode('utf-8')
            need(part.get_payload(decode=True) == expected_bytes and not part.defects, 'body part mismatch')
    except (binascii.Error, UnicodeError) as exc:
        raise Rejected('invalid draft encoding') from exc


def validate_call(selected, operation, kwargs, *, service, version):
    need(type(selected) is Selected and (service, version, operation) == (SERVICE, VERSION, OPERATION),
         'draft operation mismatch')
    need(_object(kwargs, 'userId', 'body') and type(kwargs['userId']) is str and kwargs['userId'] == 'me',
         'exact draft discovery kwargs required')
    raw = _raw(kwargs['body'])
    _validate_mime(selected, raw)
    return raw  # immutable; bind this exact value before handing kwargs to discovery


def validate_destination(selected, operation, method, url):
    need(type(selected) is Selected and operation == OPERATION and type(method) is str and method == 'POST'
         and type(url) is str and url == URL, 'draft endpoint mismatch')


def validate_wire(selected, operation, method, url, body, expected_raw):
    validate_destination(selected, operation, method, url)
    need(type(expected_raw) is str and _raw(body) == expected_raw, 'draft wire body changed after validation')
    return True
