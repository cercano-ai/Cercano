"""Unactivated, pinned-upstream experiment. No production tool approvals.

Only the patched import path calls this module. Original startup stays fenced.
Policy is trusted host bootstrap, never derived from tool arguments.
"""
from contextlib import ExitStack
from contextvars import ContextVar
from dataclasses import dataclass
from datetime import datetime, timezone
from functools import wraps
import inspect
from urllib.parse import urlsplit, parse_qsl

from google.auth.credentials import Credentials
from . import private_admission as admission


@dataclass(frozen=True)
class ApprovedToolPolicy:
    """Trusted host bootstrap only. Construction is not production approval.

    No default policy exists. The audited tuple is an implementation ceiling.
    Never deserialize this capability from HTTP claims or environment variables.
    """
    tool: str
    service: str
    version: str
    scopes: frozenset[str]

    def __post_init__(self):
        if (self.tool != 'gtasks.tasks_tools.list_task_lists'
                or self.service != 'tasks' or self.version != 'v1'
                or type(self.scopes) is not frozenset
                or self.scopes != frozenset({'https://www.googleapis.com/auth/tasks.readonly'})):
            raise admission.AdmissionDenied()


# Internal backwards-compatible fixture alias, not an external approval interface.
TestApproval = ApprovedToolPolicy
_policy = ContextVar("upstream_trusted_policy", default=None)
_test_approval = _policy  # legacy offline fixtures only


def validate_policy(policy):
    if type(policy) is not ApprovedToolPolicy:
        raise admission.AdmissionDenied()
    policy.__post_init__()
    return policy


class UnregisteredTools:
    """Upstream decorator compatibility without constructing its global server."""
    def tool(self, *args, **kwargs):
        return lambda func: func


unregistered_tools = UnregisteredTools()


def reject_startup():
    raise admission.AdmissionDenied()  # No public HTTP/stdio activation supported.


SAMPLE_URL = 'https://tasks.googleapis.com/tasks/v1/users/@me/lists'
CREDENTIAL_UNAVAILABLE = 'Strict-mode credential unavailable.'


def check_destination(method, url):
    """Only the static Tasks list discovery request, never generic Google HTTP."""
    validate_policy(_policy.get())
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
        self._invocation = _invocation.get()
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
        if (token is not None or admission._current() is not self._request
                or (self._invocation is not None and (
                    not self._invocation.active
                    or _invocation.get() is not self._invocation
                    or self._invocation.request is not self._request))):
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


@dataclass(frozen=True)
class _ServiceBinding:
    """Internal normalized declaration, not an approval or discovery authority."""
    parameter: str
    service: str
    version: str
    scopes: frozenset[str]


@dataclass(frozen=True)
class _InvocationSpec:
    tool: str
    bindings: tuple[_ServiceBinding, ...]
    identity: str = "user_google_email"


@dataclass
class _Invocation:
    request: object
    spec: _InvocationSpec
    active: bool = True


_invocation = ContextVar("strict_invocation", default=None)


def _public_signature(func, spec):
    signature = inspect.signature(func)
    if (type(spec) is not _InvocationSpec or type(spec.bindings) is not tuple
            or any(type(binding) is not _ServiceBinding for binding in spec.bindings)):
        raise admission.AdmissionDenied()
    names = [binding.parameter for binding in spec.bindings]
    if (any(type(name) is not str for name in names)
            or spec.tool != func.__module__ + "." + func.__name__
            or spec.identity != "user_google_email"
            or type(spec.bindings) is not tuple or not names
            or len(set(names)) != len(names) or spec.identity in names):
        raise admission.AdmissionDenied()
    for binding in spec.bindings:
        if (type(binding) is not _ServiceBinding
                or not all(type(v) is str and v for v in
                           (binding.parameter, binding.service, binding.version))
                or type(binding.scopes) is not frozenset or not binding.scopes
                or any(type(scope) is not str or not scope for scope in binding.scopes)):
            raise admission.AdmissionDenied()
    hidden = set(names) | {spec.identity}
    for name in hidden:
        parameter = signature.parameters.get(name)
        if parameter is None or parameter.kind not in (
                inspect.Parameter.POSITIONAL_OR_KEYWORD, inspect.Parameter.KEYWORD_ONLY):
            raise admission.AdmissionDenied()
    # Variadic parameters could conceal identity/service injection; fail closed.
    if any(p.kind in (inspect.Parameter.VAR_POSITIONAL, inspect.Parameter.VAR_KEYWORD)
           for p in signature.parameters.values()):
        raise admission.AdmissionDenied()
    return signature.replace(parameters=[p for p in signature.parameters.values()
                                         if p.name not in hidden])


async def _invoke(func, spec, args, kwargs):
    """Private mechanics only; public wrappers must establish exact policy first.

    No dependency edges are authorized yet. A future edge resolver must preflight
    its complete requirements before entering this core, not infer them at runtime.
    """
    public = _public_signature(func, spec)
    bound = public.bind(*args, **kwargs)
    request = admission._current()
    if any(not binding.scopes <= request.admission.granted_scopes
           for binding in spec.bindings):
        raise admission.AdmissionDenied()
    admission._credential_token()
    frame = _Invocation(request, spec)
    token = _invocation.set(frame)
    try:
        from auth.google_auth import build_google_service
        with ExitStack() as cleanup:
            services = {}
            for binding in spec.bindings:
                if admission._current() is not request:
                    raise admission.AdmissionDenied()
                admission._credential_token()
                service = build_google_service(binding.service, binding.version,
                                               RequestCredentials())
                cleanup.callback(service.close)
                services[binding.parameter] = service
            if admission._current() is not request:
                raise admission.AdmissionDenied()
            admission._credential_token()
            return await func(**services, **{spec.identity: request.admission.email},
                              **bound.arguments)
    finally:
        frame.active = False
        _invocation.reset(token)


def single_service(func, service_type, scopes, version):
    spec = _InvocationSpec(func.__module__ + "." + func.__name__, (
        _ServiceBinding("service", service_type, version or "v1",
                        frozenset({"https://www.googleapis.com/auth/tasks.readonly"})),))
    public = _public_signature(func, spec)

    @wraps(func)
    async def invoke(*args, **kwargs):
        approved = validate_policy(_policy.get())
        # Normalization is mechanics, never new public authority.
        if (spec.tool != approved.tool or service_type != approved.service
                or scopes != "tasks_read" or version not in (None, "v1")):
            raise admission.AdmissionDenied()
        return await _invoke(func, spec, args, kwargs)

    invoke.__signature__ = public
    return invoke


def multiple_services(*args, **kwargs):
    def decorate(func):
        @wraps(func)
        async def reject(*args, **kwargs):
            raise admission.AdmissionDenied()
        return reject
    return decorate
