"""Independent wire assertions for the installed20 synthetic HTTPS fixture."""
import base64
from email import policy
from email.parser import BytesParser
import http.client
import json

COMPOSE = 'https://www.googleapis.com/auth/gmail.compose'
SUBJECT = 'Offline draft café'
BODY = 'Hello <world> & café\nAnother line'
HTML = '<div dir="ltr"><div>Hello &lt;world&gt; &amp; café</div><div>Another line</div></div>'
SCRIPT = ('barrier', 'draft', 'barrier', 'draft-lost', 'barrier')


def unique_object(pairs):
    obj = dict(pairs)
    assert len(obj) == len(pairs), 'duplicate JSON member'
    return obj


def check_draft(current, method, host, uri, body):
    assert COMPOSE in current.granted_scopes
    assert (method, host, uri) == ('POST', 'gmail.googleapis.com', '/gmail/v1/users/me/drafts?alt=json')
    obj = json.loads(body, object_pairs_hook=unique_object)
    assert set(obj) == {'message'} and set(obj['message']) == {'raw'}
    raw = obj['message']['raw'].encode('ascii')
    data = base64.b64decode(raw, altchars=b'-_', validate=True)
    assert base64.urlsafe_b64encode(data) == raw
    message = BytesParser(policy=policy.default.clone(raise_on_defect=True)).parsebytes(data)
    assert sorted(k.lower() for k in message.keys()) == ['content-type', 'from', 'mime-version', 'subject']
    assert not message['From'].defects and len(message['From'].addresses) == 1
    assert message['From'].addresses[0].addr_spec == current.email == 'test@example.test'
    assert message['Subject'] == SUBJECT
    assert message.get_content_type() == 'multipart/alternative' and message.is_multipart()
    parts = list(message.iter_parts())
    assert [p.get_content_type() for p in parts] == ['text/plain', 'text/html']
    for part, expected in zip(parts, (BODY, HTML), strict=True):
        # MIME-Version is a message header, not a header on either body part.
        assert sorted(k.lower() for k in part.keys()) == ['content-transfer-encoding', 'content-type']
        assert not part.is_multipart() and part.get_content().replace('\r\n', '\n') == expected


def response_loss():
    # The request was already counted and its complete MIME verified.
    raise http.client.RemoteDisconnected('SYNTHETIC_DRAFT_RESPONSE_LOST')
