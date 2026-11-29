"""Unactivated, pinned-upstream experiment. No production tool approvals.

Only the patched scratch import path calls this module. HTTP startup is fenced.
Approval is an internal test capability, never derived from tool arguments.
"""
from contextvars import ContextVar
from dataclasses import dataclass
from datetime import datetime, timezone
from functools import wraps
import inspect
from urllib.parse import urlsplit, parse_qsl

from google.auth.credentials import Credentials
from . import private_admission as admission


@dataclass(frozen=True)
class TestApproval:
    tool: str
    service: str
    version: str
    scopes: frozenset[str]


_test_approval = ContextVar("upstream_synthetic_approval", default=None)


def reject_startup():
    raise admission.AdmissionDenied()  # No public HTTP/stdio activation supported.


SAMPLE_URL = 'https://tasks.googleapis.com/tasks/v1/users/@me/lists'
CREDENTIAL_UNAVAILABLE = 'Strict-mode credential unavailable.'


def check_destination(method, url):
    """Only the static Tasks list discovery request, never generic Google HTTP."""
    approved = _test_approval.get()
    if approved != TestApproval('gtasks.tasks_tools.list_task_lists', 'tasks', 'v1',
                               frozenset({'https://www.googleapis.com/auth/tasks.readonly'})):
        raise admission.AdmissionDenied()
    if not isinstance(url, str) or method != 'GET':
        raise admission.AdmissionDenied()
    parsed = urlsplit(url)
    if (url.split('?', 1)[0] != SAMPLE_URL or parsed.fragment or '#' in url
            or parsed.scheme != 'https' or parsed.netloc != 'tasks.googleapis.com'
            or parsed.path != '/tasks/v1/users/@me/lists'):
        raise admission.AdmissionDenied()
    try:
        pairs = parse_qsl(parsed.query, keep_blank_values=True, strict_parsing=True)
    except ValueError:
        raise admission.AdmissionDenied() from None
    seen = set()
    for key, value in pairs:
        if key in seen or key not in {'alt', 'maxResults', 'pageToken'} or not value:
            raise admission.AdmissionDenied()
        seen.add(key)
        if key == 'alt' and value != 'json':
            raise admission.AdmissionDenied()
        if key == 'maxResults' and (not value.isascii() or not value.isdecimal()
                                    or len(value) > 4 or not 1 <= int(value) <= 1000):
            raise admission.AdmissionDenied()


class RequestCredentials(Credentials):
    """No OAuth secrets or refresh path; binds every use to the original request."""
    def __init__(self):
        super().__init__()
        self._request = admission._current()
        self.subject = self._request.admission.subject
        self.scopes = self._request.admission.granted_scopes
        self.expiry = datetime.fromtimestamp(
            self._request.admission.token_expires_at, timezone.utc)

    def refresh(self, request):
        raise admission.AdmissionDenied()

    def before_request(self, request, method, url, headers):
        check_destination(method, url)
        self.apply(headers)

    def apply(self, headers, token=None):
        if token is not None or admission._current() is not self._request:
            raise admission.AdmissionDenied()
        headers["authorization"] = "Bearer " + admission._credential_token()


def authorized_http(credentials):
    import httplib2
    from google_auth_httplib2 import AuthorizedHttp
    if type(credentials) is not RequestCredentials:
        raise admission.AdmissionDenied()
    # Never use upstream pooling; disable Google auth's 401 refresh/retry explicitly.
    http = httplib2.Http(timeout=60)
    http.follow_redirects = False
    return AuthorizedHttp(credentials, http=http, refresh_status_codes=(),
                          max_refresh_attempts=0)


def single_service(func, service_type, scopes, version):
    signature = inspect.signature(func)
    public = signature.replace(parameters=[p for p in signature.parameters.values()
                                           if p.name not in {"service", "user_google_email"}])

    @wraps(func)
    async def invoke(*args, **kwargs):
        current = admission.current_admission()
        approved = _test_approval.get()
        key = func.__module__ + "." + func.__name__
        # Only this explicit sample was reviewed. This is a ceiling, NOT an
        # approval: even it rejects unless a synthetic test capability is set.
        if (key != "gtasks.tasks_tools.list_task_lists" or service_type != "tasks"
                or scopes != "tasks_read" or version not in (None, "v1")):
            raise admission.AdmissionDenied()
        # Scope aliases/inventory are deliberately NOT trusted or inferred here.
        if (approved is None or key != approved.tool or service_type != approved.service
                or (version is not None and version != approved.version)
                or approved.version != "v1"
                or approved.scopes != frozenset({"https://www.googleapis.com/auth/tasks.readonly"})
                or not approved.scopes <= current.granted_scopes):
            raise admission.AdmissionDenied()
        bound = public.bind(*args, **kwargs)  # caller cannot supply service or identity
        admission._credential_token()
        from auth.google_auth import build_google_service
        service = build_google_service(approved.service, approved.version, RequestCredentials())
        try:
            return await func(service=service, user_google_email=current.email, **bound.arguments)
        finally:
            service.close()  # no upstream recycle/store/session recovery

    invoke.__signature__ = public
    return invoke


def multiple_services(*args, **kwargs):
    def decorate(func):
        @wraps(func)
        async def reject(*args, **kwargs):
            raise admission.AdmissionDenied()
        return reject
    return decorate
