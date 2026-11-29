"""Private-channel admission core. Not a public HTTP authentication provider.

Activation is restricted to the trusted inherited-listener launcher.
_Owner is an internal launcher capability, not evidence inferred from ASGI headers.
"""
from __future__ import annotations

import asyncio
import base64
import binascii
from contextvars import ContextVar
from dataclasses import dataclass
import hashlib
import json
import re
import time

_ENDPOINT = "http://private.invalid/mcp"
_MAX_METADATA = 16384
_MAX_BODY = 1048576
_MARGIN = 30
_FIELDS = frozenset("version bearer_sha256 body_sha256 endpoint method target session protocol_headers nonce generation credential_revision connection client_id subject email granted_scopes issued_at accept_until token_expires_at".split())
_PROTOCOL = (b"mcp-protocol-version", b"content-type", b"accept")
_HEX = re.compile(r"[0-9a-f]{64}\Z")
_ID = re.compile(r"[A-Za-z0-9_-]{22,128}\Z")


class AdmissionDenied(Exception):
    def __init__(self):
        super().__init__("private request rejected")


@dataclass(frozen=True, slots=True)
class Admission:
    generation: str
    credential_revision: str
    connection: str
    client_id: str
    subject: str
    email: str
    granted_scopes: frozenset[str]
    issued_at: int
    accept_until: int
    token_expires_at: int


@dataclass(slots=True, repr=False)
class _Request:
    admission: Admission
    token: str
    owner: _Owner
    active: bool = True


_context: ContextVar[_Request] = ContextVar("google_private_request")


def current_admission() -> Admission:
    request = _current()
    return request.admission


def _current() -> _Request:
    try:
        request = _context.get()
    except LookupError:
        raise AdmissionDenied() from None
    if not request.active or not request.owner.alive:
        raise AdmissionDenied()
    return request


def _credential_token() -> str:
    """Internal credential seam: recheck owner and original expiry on EVERY use.

    Admission deadlines limit dispatch, not the duration of admitted operations.
    Never cache this return value in a service/client or propagate to child tasks.
    """
    request = _current()
    now = request.owner.now()
    if now >= request.admission.token_expires_at - _MARGIN:
        raise AdmissionDenied()
    return request.token


class _Owner:
    """Internal owned-launcher state, also instantiated by deterministic tests.

    Must never be constructed by a TCP app factory or from request metadata.
    Single asyncio event loop only; admission/nonce consumption contains no await.
    """
    def __init__(self, required_scopes, *, wall=time.time, mono=time.monotonic,
                 replay_capacity=4096):
        if (type(required_scopes) is not frozenset or not required_scopes
                or any(not _text(s, 2048) for s in required_scopes)
                or type(replay_capacity) is not int or not 1 <= replay_capacity <= 65536):
            raise ValueError("invalid trusted bootstrap")
        self.required_scopes = required_scopes
        self.wall, self.mono = wall, mono
        self.start_wall, self.start_mono = wall(), mono()
        self.last_wall, self.last_mono = self.start_wall, self.start_mono
        self.alive = True
        self.binding = None
        self.replays = {}
        self.capacity = replay_capacity

    def close(self):
        self.alive = False
        self.replays.clear()

    def now(self):
        wall, mono = self.wall(), self.mono()
        # Any observed rollback permanently fences this child. Monotonic elapsed
        # time also prevents wall-clock freezing from extending any deadline.
        if not self.alive or wall < self.last_wall or mono < self.last_mono:
            self.close()
            raise AdmissionDenied()
        self.last_wall, self.last_mono = wall, mono
        return max(wall, self.start_wall + mono - self.start_mono)


def _text(value, limit=512):
    return (type(value) is str and 0 < len(value) <= limit
            and all(32 <= ord(c) <= 126 for c in value))


def _pairs(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise AdmissionDenied()
        result[key] = value
    return result


def _validate(owner, scope, headers, body):
    def one(name, optional=False):
        values = headers.get(name, [])
        if not values and optional:
            return None
        if len(values) != 1:
            raise AdmissionDenied()
        return values[0].decode("ascii")

    encoded = one(b"x-cercano-private-metadata")
    if len(encoded) > _MAX_METADATA:
        raise AdmissionDenied()
    raw = base64.b64decode(encoded, validate=True)
    if base64.b64encode(raw).decode("ascii") != encoded:
        raise AdmissionDenied()
    m = json.loads(raw.decode("utf-8"), object_pairs_hook=_pairs,
                   parse_constant=lambda _: (_ for _ in ()).throw(AdmissionDenied()))
    if type(m) is not dict or m.keys() != _FIELDS:
        raise AdmissionDenied()
    if type(m["version"]) is not int or m["version"] != 1:
        raise AdmissionDenied()
    for name in ("bearer_sha256", "body_sha256"):
        if type(m[name]) is not str or not _HEX.fullmatch(m[name]):
            raise AdmissionDenied()
    for name in ("nonce", "generation", "credential_revision", "connection"):
        if type(m[name]) is not str or not _ID.fullmatch(m[name]):
            raise AdmissionDenied()
    for name in ("client_id", "subject", "email", "endpoint", "method", "target"):
        if not _text(m[name], 4096 if name == "target" else 512):
            raise AdmissionDenied()
    if m["email"].count("@") != 1 or any(not p for p in m["email"].split("@")):
        raise AdmissionDenied()
    scopes = m["granted_scopes"]
    if (type(scopes) is not list or not 1 <= len(scopes) <= 128
            or any(not _text(s, 2048) or " " in s for s in scopes)
            or len(set(scopes)) != len(scopes)
            or not owner.required_scopes <= set(scopes)):
        raise AdmissionDenied()
    session = m["session"]
    if session is not None and not _text(session, 256):
        raise AdmissionDenied()
    protocols = m["protocol_headers"]
    if type(protocols) is not dict or set(protocols) != {p.decode() for p in _PROTOCOL}:
        raise AdmissionDenied()
    for name in _PROTOCOL:
        value = protocols[name.decode()]
        if value is not None and not _text(value, 1024):
            raise AdmissionDenied()
        if value != one(name, True):
            raise AdmissionDenied()
    token = one(b"authorization")
    if not token.startswith("Bearer ") or not re.fullmatch(r"[A-Za-z0-9._~+/-]+=*", token[7:]):
        raise AdmissionDenied()
    if len(token) > 8192:
        raise AdmissionDenied()
    target = scope["raw_path"] + (b"?" + scope["query_string"] if scope["query_string"] else b"")
    if (scope["scheme"] != "http" or one(b"host") != "private.invalid"
            or m["endpoint"] != _ENDPOINT or scope["raw_path"] != b"/mcp"
            or m["method"] not in ("GET", "POST", "DELETE")
            or m["method"] != scope["method"] or m["target"] != target.decode("ascii")
            or m["session"] != one(b"mcp-session-id", True)
            or m["bearer_sha256"] != hashlib.sha256(token[7:].encode("ascii")).hexdigest()
            or m["body_sha256"] != hashlib.sha256(body).hexdigest()):
        raise AdmissionDenied()
    for name in ("issued_at", "accept_until", "token_expires_at"):
        if type(m[name]) is not int or not 0 < m[name] <= 253402300799:
            raise AdmissionDenied()
    now = owner.now()
    if not (m["issued_at"] <= now < m["accept_until"]
            <= m["issued_at"] + 30 and m["accept_until"] <= m["token_expires_at"] - _MARGIN):
        raise AdmissionDenied()
    binding = tuple(m[k] for k in ("generation", "credential_revision", "connection", "client_id", "subject", "email"))
    if owner.binding is not None and owner.binding != binding:
        raise AdmissionDenied()
    owner.replays = {n: expiry for n, expiry in owner.replays.items() if expiry > now}
    if m["nonce"] in owner.replays or len(owner.replays) >= owner.capacity:
        raise AdmissionDenied()
    admission = Admission(*binding, frozenset(scopes), m["issued_at"], m["accept_until"], m["token_expires_at"])
    owner.binding = binding
    owner.replays[m["nonce"]] = m["accept_until"]  # consume BEFORE downstream
    return _Request(admission, token[7:], owner)


class PrivateAdmissionMiddleware:
    """ASGI core; requires an internal owned-launcher capability (no TCP mode)."""
    def __init__(self, app, *, _owner):
        if type(_owner) is not _Owner:
            raise ValueError("owned private launcher required")
        self.app, self.owner = app, _owner

    async def __call__(self, scope, receive, send):
        if scope["type"] == "lifespan":
            return await self.app(scope, receive, send)
        if scope["type"] != "http":
            return await send({"type": "websocket.close", "code": 1008})
        try:
            self.owner.now()
            headers = {}
            pairs = scope["headers"]
            if len(pairs) > 64 or sum(len(k) + len(v) for k, v in pairs) > 32768:
                raise AdmissionDenied()
            for key, value in pairs:
                headers.setdefault(key.lower(), []).append(value)
            # Reject ALL duplicate names, not only known binding headers.
            if any(len(v) != 1 for v in headers.values()):
                raise AdmissionDenied()
            body = bytearray()
            async with asyncio.timeout(5):
                while True:
                    message = await receive()
                    if message["type"] != "http.request":
                        raise AdmissionDenied()
                    body.extend(message.get("body", b""))
                    if len(body) > _MAX_BODY:
                        raise AdmissionDenied()
                    if not message.get("more_body", False):
                        break
            request = _validate(self.owner, scope, headers, bytes(body))
        except (AdmissionDenied, ValueError, KeyError, TypeError, UnicodeError,
                binascii.Error, RecursionError, TimeoutError):
            await send({"type": "http.response.start", "status": 403, "headers": [(b"content-type", b"text/plain")]})
            await send({"type": "http.response.body", "body": b"private request rejected"})
            return
        marker = _context.set(request)
        delivered = False
        async def replay():
            nonlocal delivered
            if not delivered:
                delivered = True
                return {"type": "http.request", "body": bytes(body), "more_body": False}
            return await receive()
        # Do not expose the credential-bearing headers to downstream consumers.
        clean_scope = dict(scope)
        clean_scope["headers"] = [(k, v) for k, v in pairs if k.lower() not in
                                  (b"authorization", b"x-cercano-private-metadata")]
        try:
            await self.app(clean_scope, replay, send)
        finally:
            request.active = False
            request.token = ""
            _context.reset(marker)
