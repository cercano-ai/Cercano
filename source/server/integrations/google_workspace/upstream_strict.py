"""Unactivated, pinned-upstream experiment. No production tool approvals.

Only the patched import path calls this module. Original startup stays fenced.
Policy is trusted host bootstrap, never derived from tool arguments.
Callable metadata is not a provenance check: builder/discovery/module integrity
and in-process Python are trusted. This wrapper is not a monkeypatch sandbox.
"""
from contextlib import ExitStack
from contextvars import ContextVar
from dataclasses import dataclass
from datetime import datetime, timezone
from functools import wraps
import inspect
import json
import threading
from urllib.parse import urlsplit, parse_qsl

from google.auth.credentials import Credentials
from . import private_admission as admission
from . import policy_single_operation as single

# Explicit reviewed ceiling: descriptors are mechanics, never automatic authority.
_SINGLE_NAMES = (
    "gdrive.drive_tools.search_drive_files",
    "gdocs.docs_tools.inspect_doc_structure",
    "gdocs.docs_tools.create_doc",
    "gdocs.docs_tools.find_and_replace_doc",
    "gsheets.sheets_tools.get_spreadsheet_info",
    "gsheets.sheets_tools.create_spreadsheet",
    "gslides.slides_tools.get_presentation",
    "gslides.slides_tools.create_presentation",
    "gmail.gmail_tools.search_gmail_messages",
    "gmail.gmail_tools.manage_gmail_label",
    "gmail.gmail_tools.send_gmail_message",
)
_SINGLE = {name: single.DESCRIPTORS[name] for name in _SINGLE_NAMES}

def _validators(selected):
    if type(selected) is single.Selected:
        return single
    from . import policy_tasks_calendar
    return policy_tasks_calendar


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


@dataclass(frozen=True)
class TasksCreatePolicy:
    """Explicit trusted-bootstrap capability for ONE write branch; never default."""
    tool: str = 'gtasks.tasks_tools.manage_task_list'
    service: str = 'tasks'
    version: str = 'v1'
    scopes: frozenset[str] = frozenset({'https://www.googleapis.com/auth/tasks'})

    def __post_init__(self):
        if (self.tool != 'gtasks.tasks_tools.manage_task_list'
                or self.service != 'tasks' or self.version != 'v1'
                or type(self.scopes) is not frozenset
                or self.scopes != frozenset({'https://www.googleapis.com/auth/tasks'})):
            raise admission.AdmissionDenied()


# Explicit implementation ceiling, separate from the inert candidate catalog.
# tuple: service, version, decorator alias, literal grant, branch, operation
_RUNTIME = {
    'gtasks.tasks_tools.list_task_lists': ('tasks', 'v1', 'tasks_read', 'tasks.readonly', 'list', 'tasks.tasklists.list'),
    'gtasks.tasks_tools.get_task_list': ('tasks', 'v1', 'tasks_read', 'tasks.readonly', 'list', 'tasks.tasklists.get'),
    'gtasks.tasks_tools.manage_task_list': ('tasks', 'v1', 'tasks', 'tasks', 'create', 'tasks.tasklists.insert'),
    'gcalendar.calendar_tools.list_calendars': ('calendar', 'v3', 'calendar_read', 'calendar.readonly', 'list', 'calendar.calendarList.list'),
    'gcalendar.calendar_tools.manage_calendar': ('calendar', 'v3', 'calendar', 'calendar', 'create', 'calendar.calendars.insert'),
}


@dataclass(frozen=True)
class ToolSetPolicy:
    """Host-only explicit selection; no default activation or candidate authority."""
    tools: tuple[str, ...]

    def __post_init__(self):
        if (type(self.tools) is not tuple or not self.tools
                or any(type(t) is not str or t not in (*_RUNTIME, *_SINGLE) for t in self.tools)
                or len(set(self.tools)) != len(self.tools)):
            raise admission.AdmissionDenied()

    @property
    def scopes(self):
        return frozenset(scope for t in self.tools for scope in (
            _SINGLE[t].scopes if t in _SINGLE else
            ('https://www.googleapis.com/auth/' + _RUNTIME[t][3],)))


# Internal backwards-compatible fixture alias, not an external approval interface.
TestApproval = ApprovedToolPolicy
_policy = ContextVar("upstream_trusted_policy", default=None)
_test_approval = _policy  # legacy offline fixtures only


def validate_policy(policy):
    if type(policy) not in (ApprovedToolPolicy, TasksCreatePolicy, ToolSetPolicy):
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
    policy = validate_policy(_policy.get())
    if type(policy) in (TasksCreatePolicy, ToolSetPolicy):
        frame = _write_frame()
        validate_http = _validators(frame.selected).validate_http
        _checked(validate_http, frame.selected, frame.operation, method,
                 url, frame.body)
        return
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


# A 1024-code-point title needs at most 12288 bytes of JSON Unicode escapes,
# plus the small discovery object envelope. Bound input before decoding/parsing.
from .policy_tasks_calendar import CALENDAR_CREATE_BODY_LIMIT

_MAX_CREATE_BODY_BYTES = CALENDAR_CREATE_BODY_LIMIT


def _decode_create_body(body, limit=_MAX_CREATE_BODY_BYTES):
    def unique_members(pairs):
        result = {}
        for key, value in pairs:
            if key in result:
                raise ValueError('duplicate JSON member')
            result[key] = value
        return result

    try:
        if type(body) not in (str, bytes) or len(body) > limit:
            raise ValueError('invalid body type or size')
        if type(body) is bytes:
            text = body.decode('utf-8', errors='strict')
        else:
            if len(body.encode('utf-8', errors='strict')) > limit:
                raise ValueError('oversize UTF-8 body')
            text = body
        # utf-8, not utf-8-sig: no BOM stripping or UTF-16/32 auto-detection.
        if text.startswith('\ufeff'):
            raise ValueError('JSON BOM')
        return json.loads(text, object_pairs_hook=unique_members)
    except (TypeError, ValueError, UnicodeError, RecursionError):
        raise admission.AdmissionDenied() from None


def authorized_http(credentials):
    import httplib2
    from google_auth_httplib2 import AuthorizedHttp
    if type(credentials) is not RequestCredentials:
        raise admission.AdmissionDenied()
    # Never use upstream pooling; disable Google auth's 401 refresh/retry explicitly.
    if type(validate_policy(_policy.get())) in (TasksCreatePolicy, ToolSetPolicy):
        frame = _write_frame()
        class SingleAttemptHttp(httplib2.Http):
            def request(self, uri, method='GET', body=None, headers=None,
                        redirections=5, connection_type=None):
                _write_frame(frame)
                validate_http = _validators(frame.selected).validate_http
                decoded = _decode_create_body(body, single.JSON_LIMIT if type(frame.selected) is single.Selected else _MAX_CREATE_BODY_BYTES) if body is not None else None
                _checked(validate_http, frame.selected, frame.operation,
                         method, uri, decoded)
                # Atomic across to_thread copies; consume even on ambiguous failure.
                with frame.lock:
                    if frame.sent:
                        raise admission.AdmissionDenied()
                    frame.sent = True
                return super().request(uri, method, body, headers, redirections,
                                       connection_type)

            def _conn_request(self, conn, request_uri, method, body, headers):
                # httplib2's built-in stale-connection/socket retries replay writes.
                # One send only, including BadStatusLine/ResponseNotReady outcomes.
                _write_frame(frame)
                with frame.lock:
                    if frame.wire_sent:
                        raise admission.AdmissionDenied()
                    frame.wire_sent = True
                if conn.sock is None:
                    conn.connect()
                # DNS/TCP/TLS may block across expiry or request cancellation.
                # Revalidate the original bound frame/credential at dispatch;
                # failure leaves both budgets consumed and never retries.
                _write_frame(frame)
                conn.request(method, request_uri, body, headers)
                response = conn.getresponse()
                content = (response.read(8 * 1024 * 1024 + 1)
                           if type(frame.selected) is single.Selected else response.read())
                if len(content) > 8 * 1024 * 1024:
                    raise admission.AdmissionDenied()
                response = httplib2.Response(response)
                return response, httplib2._decompressContent(response, content, self.limit_kwargs)
        http = SingleAttemptHttp(timeout=60)
    else:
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
    selected: object = None
    lock: object = None
    operation: str = 'tasks.tasklists.insert'
    body: object = None
    operation_used: bool = False
    sent: bool = False
    wire_sent: bool = False
    executed: bool = False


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


def _checked(function, *args, **kwargs):
    from .policy_tasks_calendar import Rejected
    try:
        return function(*args, **kwargs)
    except (Rejected, single.Rejected):
        raise admission.AdmissionDenied() from None


def _write_frame(expected=None):
    frame = _invocation.get()
    if (frame is None or frame.selected is None or not frame.active
            or (expected is not None and frame is not expected)
            or admission._current() is not frame.request
            or type(validate_policy(_policy.get())) not in (TasksCreatePolicy, ToolSetPolicy)):
        raise admission.AdmissionDenied()
    admission._credential_token()
    return frame


class _CreateService:
    """Finite one-operation facade over actual discovery, never a generic proxy."""
    def __init__(self, service, frame):
        self.__service, self.__frame = service, frame

    def close(self):
        self.__service.close()

    def __getattr__(self, name):
        frame = _write_frame(self.__frame)
        parts = frame.operation.split('.')
        service, path, method = parts[0], parts[1:-1], parts[-1]
        if name == 'insert' and type(_policy.get()) is TasksCreatePolicy:
            return self.tasklists().insert
        if name != path[0]:
            raise AttributeError(name)
        discovery = self.__service

        class FiniteCollection:
            def __init__(self, current, remaining):
                self.current, self.remaining = current, remaining

            def __getattr__(self, name):
                _write_frame(frame)
                if self.remaining:
                    if name != self.remaining[0]:
                        raise admission.AdmissionDenied()
                    def collection(*args, **kwargs):
                        _write_frame(frame)
                        if args or kwargs:
                            raise admission.AdmissionDenied()
                        return FiniteCollection(getattr(self.current, name)(), self.remaining[1:])
                    return collection
                if name != method:
                    raise admission.AdmissionDenied()
                def call(**kwargs):
                    _write_frame(frame)
                    _checked(_validators(frame.selected).validate_call, frame.selected,
                        frame.operation, kwargs, service=service,
                        version=frame.spec.bindings[0].version)
                    frame.body = kwargs.get('body')
                    with frame.lock:
                        if frame.operation_used:
                            raise admission.AdmissionDenied()
                        frame.operation_used = True
                    request = getattr(self.current, method)(**kwargs)
                    class ExecuteOnly:
                        def execute(self, *args, **kwargs):
                            _write_frame(frame)
                            if args or (kwargs and not (set(kwargs) == {'num_retries'}
                                    and type(kwargs['num_retries']) is int
                                    and kwargs['num_retries'] == 0)):
                                raise admission.AdmissionDenied()
                            with frame.lock:
                                if frame.executed:
                                    raise admission.AdmissionDenied()
                                frame.executed = True
                            return request.execute(num_retries=0)
                    return ExecuteOnly()
                return call
        return getattr(FiniteCollection(discovery, path), name)


async def _invoke(func, spec, args, kwargs, *, selected=None):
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
    frame = _Invocation(request, spec, selected=selected, lock=threading.Lock())
    if selected is not None:
        frame.operation = selected.operations[0]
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
                services[binding.parameter] = (
                    _CreateService(service, frame) if selected is not None else service)
            if admission._current() is not request:
                raise admission.AdmissionDenied()
            admission._credential_token()
            return await func(**services, **{spec.identity: request.admission.email},
                              **bound.arguments)
    finally:
        frame.active = False
        _invocation.reset(token)


def single_service(func, service_type, scopes, version):
    tool_name = func.__module__ + "." + func.__name__
    if tool_name in _SINGLE:
        d = _SINGLE[tool_name]
        spec = _InvocationSpec(tool_name, (_ServiceBinding('service', d.service,
            d.version, frozenset(d.scopes)),))
        public = _public_signature(func, spec)
        @wraps(func)
        async def dispatch(*args, **kwargs):
            policy = validate_policy(_policy.get())
            declaration = (list(d.decorator_scopes) if len(d.decorator_scopes) > 1
                           else d.decorator_scopes[0])
            if (type(policy) is not ToolSetPolicy or tool_name not in policy.tools
                    or service_type != d.service or scopes != declaration
                    or type(scopes) is not type(declaration)
                    or version not in (None, d.version)):
                raise admission.AdmissionDenied()
            try:
                arguments = dict(public.bind(*args, **kwargs).arguments)
            except TypeError:
                raise admission.AdmissionDenied() from None
            trusted = admission._current().admission
            selected = _checked(single.preflight, tool_name, arguments,
                identity=trusted.email, granted=trusted.granted_scopes,
                configured_approved=policy.scopes)
            if (selected.branch != d.branch or selected.operations != (d.operation,)
                    or len(selected.bindings) != 1
                    or selected.bindings[0] != single.Binding('service', d.service, d.version, d.scopes)):
                raise admission.AdmissionDenied()
            return await _invoke(func, spec, args, kwargs, selected=selected)
        dispatch.__signature__ = public
        return dispatch
    if tool_name in _RUNTIME:
        entry = _RUNTIME[tool_name]
        spec = _InvocationSpec(tool_name, (_ServiceBinding('service', entry[0],
            entry[1], frozenset({'https://www.googleapis.com/auth/' + entry[3]})),))
        public = _public_signature(func, spec)
        @wraps(func)
        async def dispatch(*args, **kwargs):
            policy = validate_policy(_policy.get())
            if type(policy) is not ToolSetPolicy:
                return await legacy(*args, **kwargs)
            if (tool_name not in policy.tools or service_type != entry[0]
                    or scopes != entry[2] or version not in (None, entry[1])):
                raise admission.AdmissionDenied()
            try:
                arguments = dict(public.bind(*args, **kwargs).arguments)
            except TypeError:
                raise admission.AdmissionDenied() from None
            from .policy_tasks_calendar import preflight
            selected = _checked(preflight, tool_name, arguments)
            if (selected.branch != entry[4] or selected.operations != (entry[5],)
                    or not selected.scopes_satisfied(
                        admission._current().admission.granted_scopes, policy.scopes)):
                raise admission.AdmissionDenied()
            return await _invoke(func, spec, args, kwargs, selected=selected)
        # Preserve the old exact single-tool policy behavior.
        legacy = _legacy_single_service(func, service_type, scopes, version)
        dispatch.__signature__ = public
        return dispatch
    return _legacy_single_service(func, service_type, scopes, version)


def _legacy_single_service(func, service_type, scopes, version):
    tool_name = func.__module__ + "." + func.__name__
    write = tool_name == 'gtasks.tasks_tools.manage_task_list'
    spec = _InvocationSpec(tool_name, (
        _ServiceBinding("service", service_type, version or "v1",
                        frozenset({"https://www.googleapis.com/auth/tasks" if write else
                                   "https://www.googleapis.com/auth/tasks.readonly"})),))
    public = _public_signature(func, spec)

    @wraps(func)
    async def invoke(*args, **kwargs):
        approved = validate_policy(_policy.get())
        # Normalization is mechanics, never new public authority.
        if (spec.tool != approved.tool or service_type != approved.service
                or scopes != ("tasks" if write else "tasks_read")
                or version not in (None, "v1")):
            raise admission.AdmissionDenied()
        if write:
            if type(approved) is not TasksCreatePolicy:
                raise admission.AdmissionDenied()
            try:
                arguments = dict(public.bind(*args, **kwargs).arguments)
            except TypeError:
                raise admission.AdmissionDenied() from None
            if arguments.get('action') != 'create':
                raise admission.AdmissionDenied()
            from .policy_tasks_calendar import preflight
            selected = _checked(preflight, spec.tool, arguments)
            if not selected.scopes_satisfied(admission._current().admission.granted_scopes,
                                             approved.scopes):
                raise admission.AdmissionDenied()
            return await _invoke(func, spec, args, kwargs, selected=selected)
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
