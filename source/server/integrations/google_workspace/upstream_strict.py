"""Unactivated, pinned-upstream experiment. No production tool approvals.

Only the patched import path calls this module. Original startup stays fenced.
Policy is trusted host bootstrap, never derived from tool arguments.
Callable metadata is not a provenance check: builder/discovery/module integrity
and in-process Python are trusted. This wrapper is not a monkeypatch sandbox.
"""
import asyncio
from contextlib import ExitStack, contextmanager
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
from . import policy_drive_metadata as drive
from . import policy_sheets_add as sheets
from . import policy_sheets_read as sheet_read
from . import policy_tasks_calendar as taskcal
from . import policy_gmail_draft as draft
from . import policy_calendar_events as events
from . import policy_tasks_page as tasks_page
from . import policy_tasks_item as task_item

# Opt-in bounded, identity-encoded, single-attempt GETs.
_BOUNDED_GET = {
    taskcal.GET_TASK: (taskcal.GET_TASK_RAW_LIMIT, taskcal.GET_TASK_RENDERED_LIMIT),
    events.TOOL: (events.RAW_LIMIT, events.RENDERED_LIMIT),
    tasks_page.TOOL: (tasks_page.RAW_LIMIT, tasks_page.RENDERED_LIMIT),
}


def _worker_close(selected):
    return type(selected) in (draft.Selected, events.Selected, tasks_page.Selected, task_item.Selected)


# Step provenance, confirmed wire success and pre-close revocation are opt-in
# for these plans. The legacy and existing single-operation paths stay unchanged.
def _step_bound(frame):
    return (type(frame.selected) in (drive.Selected, sheets.Selected, sheet_read.Selected,
                                     draft.Selected, task_item.Selected)
            or frame.spec.tool in _BOUNDED_GET)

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
    if type(selected) is task_item.Selected:
        return task_item
    if type(selected) is tasks_page.Selected:
        return tasks_page
    if type(selected) is events.Selected:
        return events
    if type(selected) is drive.Selected:
        return drive
    if type(selected) is sheets.Selected:
        return sheets
    if type(selected) is sheet_read.Selected:
        return sheet_read
    if type(selected) is draft.Selected:
        return draft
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
    taskcal.GET_TASK: ('tasks', 'v1', 'tasks_read', 'tasks.readonly', 'get', 'tasks.tasks.get'),
}


@dataclass(frozen=True)
class ToolSetPolicy:
    """Host-only explicit selection; no default activation or candidate authority."""
    tools: tuple[str, ...]

    def __post_init__(self):
        if (type(self.tools) is not tuple or not self.tools
                or any(type(t) is not str or t not in (*_RUNTIME, *_SINGLE, drive.TOOL, sheets.TOOL, sheet_read.TOOL, draft.TOOL, events.TOOL, tasks_page.TOOL, task_item.TOOL) for t in self.tools)
                or len(set(self.tools)) != len(self.tools)):
            raise admission.AdmissionDenied()

    @property
    def scopes(self):
        return frozenset(scope for t in self.tools for scope in (
            drive.SCOPES if t == drive.TOOL else sheets.SCOPES if t == sheets.TOOL else
            sheet_read.SCOPES if t == sheet_read.TOOL else
            (tasks_page.READONLY,) if t == tasks_page.TOOL else
            (task_item.SCOPE,) if t == task_item.TOOL else
            draft.SCOPES if t == draft.TOOL else (events.READONLY,) if t == events.TOOL else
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
        step = _http_step(frame)
        if type(frame.selected) is draft.Selected:
            _checked(draft.validate_destination, frame.selected, step.operation, method, url)
            return
        if type(frame.selected) is sheet_read.Selected:
            _checked(sheet_read.validate_http, frame.selected, step.operation,
                     method, url, None, detail=frame.progress.sheet_detail)
            return
        validators = _validators(frame.selected)
        # Gate credentials on the immutable selection, not on a body dictionary
        # handed to discovery during request construction.
        body = (validators.expected(frame.selected, step.operation).get('body')
                if _step_bound(frame) and frame.spec.tool not in _BOUNDED_GET else step.budget.body)
        _checked(validators.validate_http, frame.selected, step.operation, method, url, body)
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
        raw_limit, _ = _BOUNDED_GET.get(frame.spec.tool, (None, None))
        read_sheet = type(frame.selected) is sheet_read.Selected
        item = type(frame.selected) is task_item.Selected
        if read_sheet:
            raw_limit = sheet_read.RAW_LIMIT
        if item:
            raw_limit = task_item.RAW_LIMIT

        class SingleAttemptHttp(httplib2.Http):
            def request(self, uri, method='GET', body=None, headers=None,
                        redirections=5, connection_type=None):
                step = _http_step(frame)
                if item:
                    if connection_type is not None or any(
                            k.lower() in ('host', 'x-http-method-override', 'transfer-encoding', 'range')
                            or (k.lower() == 'content-length' and v != str(len(body or b'')))
                            for k, v in (headers or {}).items()):
                        raise admission.AdmissionDenied()
                    headers = {k: v for k, v in (headers or {}).items()
                               if k.lower() not in ('accept-encoding', 'content-length')}
                    headers['accept-encoding'] = 'identity'
                elif raw_limit is not None:
                    # Discovery adds Content-Length: 0 even to a bodyless GET.
                    if body is not None or any(
                            k.lower() in ('host', 'x-http-method-override', 'transfer-encoding', 'range')
                            or (k.lower() == 'content-length' and v != '0')
                            for k, v in (headers or {}).items()):
                        raise admission.AdmissionDenied()
                    headers = {k: v for k, v in (headers or {}).items()
                               if k.lower() not in ('accept-encoding', 'content-length')}
                    headers['accept-encoding'] = 'identity'
                elif _step_bound(frame):
                    # A JSON `null` body is not a bodyless Drive GET. Neither
                    # finite plan needs an HTTP method override.
                    if ((step.operation == drive.OPERATIONS[0] and body is not None)
                            or any(k.lower() == 'x-http-method-override' for k in (headers or {}))):
                        raise admission.AdmissionDenied()
                long_json = type(frame.selected) in (single.Selected, drive.Selected)
                limit = (task_item.BODY_LIMIT if item else draft.JSON_LIMIT if type(frame.selected) is draft.Selected else
                         single.JSON_LIMIT if long_json else _MAX_CREATE_BODY_BYTES)
                decoded = _decode_create_body(body, limit) if body is not None else None
                if type(frame.selected) is draft.Selected:
                    _checked(draft.validate_wire, frame.selected, step.operation, method, uri,
                             decoded, step.budget.body)
                elif read_sheet:
                    if connection_type is not None:
                        raise admission.AdmissionDenied()
                    _checked(sheet_read.validate_http, frame.selected, step.operation,
                             method, uri, decoded, detail=frame.progress.sheet_detail)
                else:
                    _checked(_validators(frame.selected).validate_http, frame.selected,
                             step.operation, method, uri, decoded)
                # Atomic across to_thread copies; consume even on ambiguous failure.
                with step.budget.lock:
                    _check_step(frame, step)
                    if step.budget.sent:
                        raise admission.AdmissionDenied()
                    step.budget.sent = True
                dispatch = _wire_step.set(step)
                try:
                    return super().request(uri, method, body, headers, redirections,
                                           connection_type)
                finally:
                    _wire_step.reset(dispatch)

            def _conn_request(self, conn, request_uri, method, body, headers):
                # httplib2's built-in stale-connection/socket retries replay writes.
                # One send only, including BadStatusLine/ResponseNotReady outcomes.
                step = _http_step(frame)
                with step.budget.lock:
                    _check_step(frame, step)
                    if (step.budget.wire_sent or (_step_bound(frame)
                            and _wire_step.get() is not step)):
                        raise admission.AdmissionDenied()
                    step.budget.wire_sent = True
                if conn.sock is None:
                    conn.connect()
                # DNS/TCP/TLS may block across expiry or request cancellation.
                _check_step(frame, step)
                if item:
                    _checked(task_item.validate_http, frame.selected, step.operation, method,
                             task_item.ORIGIN + request_uri,
                             _decode_create_body(body, task_item.BODY_LIMIT))
                    _check_step(frame, step)
                    if headers.get('authorization') != 'Bearer ' + admission._credential_token():
                        raise admission.AdmissionDenied()
                conn.request(method, request_uri, body, headers)
                response = conn.getresponse()
                if raw_limit is not None:
                    # Do not start reading a late response after revocation.
                    if item or read_sheet or type(frame.selected) in (events.Selected, tasks_page.Selected):
                        _check_step(frame, step)
                    # Do not hand encoded data to httplib2's decompressor or
                    # error responses to discovery. Read one sentinel byte,
                    # rejecting oversize content rather than rendering a prefix.
                    metadata = httplib2.Response(response)
                    encoding = metadata.get('content-encoding', 'identity')
                    # Exact 200 for data, but bounded JSON 4xx/5xx can reach
                    # the existing upstream HTTP diagnostics. Never hand a
                    # 3xx (or partial response) back to httplib2.
                    if (encoding.lower().strip() != 'identity' or (metadata.status != 200 and not
                            (read_sheet and 400 <= metadata.status <= 599))
                            or 'content-range' in metadata):
                        raise admission.AdmissionDenied()
                    content = response.read(raw_limit + 1)
                    length = metadata.get('content-length')
                    if (len(content) > raw_limit
                            or (length is not None and length.strip() != str(len(content)))):
                        raise admission.AdmissionDenied()
                    if item or type(frame.selected) is tasks_page.Selected:
                        # Reject duplicate keys before discovery parses the response.
                        _decode_create_body(content, raw_limit)
                        if item:
                            _check_step(frame, step)
                    if read_sheet:
                        try:
                            _checked(sheet_read.check_json, content)
                        except (ValueError, RecursionError):
                            raise admission.AdmissionDenied() from None
                        _check_step(frame, step)
                    step.budget.success_status = metadata.status == 200
                    return metadata, content
                content = (response.read(8 * 1024 * 1024 + 1)
                           if type(frame.selected) is single.Selected or _step_bound(frame)
                           else response.read())
                if len(content) > 8 * 1024 * 1024:
                    raise admission.AdmissionDenied()
                response = httplib2.Response(response)
                step.budget.success_status = 200 <= response.status < 300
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
class _Budget:
    lock: object
    body: object = None
    operation_used: bool = False
    sent: bool = False
    wire_sent: bool = False
    executed: bool = False
    success_status: bool = False


@dataclass(frozen=True)
class _Step:
    operation: str
    budget: _Budget


@dataclass
class _Progress:
    active: bool = True
    index: int = 0
    sheet_detail: str | None = None
    sheet_denied: bool = False
    sheet_http_error: Exception | None = None


@dataclass(frozen=True)
class _Invocation:
    request: object
    spec: _InvocationSpec
    selected: object
    plan: tuple[_Step, ...]
    progress: _Progress

    @property
    def active(self):
        return self.progress.active

    @property
    def index(self):
        return self.progress.index

    @property
    def step(self):
        if self.index >= len(self.plan):
            raise admission.AdmissionDenied()
        return self.plan[self.index]

    @property
    def operation(self):
        return self.step.operation

    @property
    def body(self):
        return self.step.budget.body

    @property
    def sent(self):
        return self.step.budget.sent

    @property
    def wire_sent(self):
        return self.step.budget.wire_sent


_invocation = ContextVar("strict_invocation", default=None)
_execute_step = ContextVar("strict_execute_step", default=None)
_wire_step = ContextVar("strict_wire_step", default=None)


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
    if spec.tool == task_item.TOOL:
        if any(name not in signature.parameters or signature.parameters[name].kind
               is not inspect.Parameter.POSITIONAL_OR_KEYWORD for name in task_item.PARAMETERS):
            raise admission.AdmissionDenied()
        return signature.replace(parameters=[signature.parameters[name].replace(
            kind=inspect.Parameter.KEYWORD_ONLY, default=inspect.Parameter.empty,
            annotation=str) for name in task_item.PARAMETERS])
    if spec.tool == tasks_page.TOOL:
        if any(name not in signature.parameters for name in (*tasks_page.PARAMETERS, "_strict_single_page")):
            raise admission.AdmissionDenied()
        return signature.replace(parameters=[signature.parameters[name].replace(
            kind=inspect.Parameter.KEYWORD_ONLY, default=inspect.Parameter.empty,
            annotation=int if name == "max_results" else str) for name in tasks_page.PARAMETERS])
    if spec.tool == events.TOOL:
        if any(name not in signature.parameters or signature.parameters[name].kind not in (
               inspect.Parameter.POSITIONAL_OR_KEYWORD, inspect.Parameter.KEYWORD_ONLY)
               for name in events.PARAMETERS):
            raise admission.AdmissionDenied()
        return signature.replace(parameters=[signature.parameters[name].replace(
            kind=inspect.Parameter.KEYWORD_ONLY,
            default=inspect.Parameter.empty if name in events.REQUIRED else None,
            annotation=int if name == 'max_results' else str) for name in events.PARAMETERS])
    if spec.tool == draft.TOOL:
        allowed = (*draft.PARAMETERS, 'from_email')
        if any(name not in signature.parameters or signature.parameters[name].kind not in (
               inspect.Parameter.POSITIONAL_OR_KEYWORD, inspect.Parameter.KEYWORD_ONLY) for name in allowed):
            raise admission.AdmissionDenied()
        return signature.replace(parameters=[signature.parameters[name].replace(
            kind=inspect.Parameter.KEYWORD_ONLY, default=inspect.Parameter.empty,
            annotation=bool if name == 'include_signature' else str) for name in draft.PARAMETERS])
    if spec.tool in (sheets.TOOL, sheet_read.TOOL):
        # The upstream title is optional only in the broader tool. Make it
        # required here; even explicit null for any excluded field is rejected.
        allowed = ('spreadsheet_id', 'range_name' if spec.tool == sheet_read.TOOL else 'sheet_name')
        if any(name not in signature.parameters or signature.parameters[name].kind
               is not inspect.Parameter.POSITIONAL_OR_KEYWORD for name in allowed):
            raise admission.AdmissionDenied()
        return signature.replace(parameters=[signature.parameters[name].replace(
            default=inspect.Parameter.empty, annotation=str) for name in allowed])
    return signature.replace(parameters=[p for p in signature.parameters.values()
                                         if p.name not in hidden and (spec.tool != drive.TOOL
                                         or p.name in ('file_id', 'name', 'description'))])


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


def _check_step(frame, step):
    _write_frame(frame)
    if frame.step is not step:
        raise admission.AdmissionDenied()


def _http_step(frame):
    _write_frame(frame)
    step = frame.step
    # A matching URL alone is not authority: require execution of this exact
    # pinned step, not a stale handle or a direct HTTP call.
    if _step_bound(frame) and _execute_step.get() is not step:
        raise admission.AdmissionDenied()
    return step


def _push_worker_close(stack, close):
    """Dispose once without replacing a primary failure (including cancellation)."""
    def finish(exc_type, _exc, _traceback):
        try:
            close()
        except (Exception, asyncio.CancelledError):
            if exc_type is None:
                raise admission.AdmissionDenied() from None
            # There is already a failure to propagate. Do not log disposal details.
        return False

    stack.push(finish)


def _guard_sheet(frame, function):
    """A denied facade access is sticky even if upstream catches the exception."""
    if type(frame.selected) is not sheet_read.Selected:
        return function

    @wraps(function)
    def guarded(*args, **kwargs):
        try:
            if frame.progress.sheet_denied:
                raise admission.AdmissionDenied()
            return function(*args, **kwargs)
        except admission.AdmissionDenied:
            frame.progress.sheet_denied = True
            raise
    return guarded


class _CreateService:
    """Finite step-bound facade over actual discovery, never a generic proxy."""
    def __init__(self, service, frame):
        self.__service, self.__frame = service, frame
        worker_cleanup = _worker_close(frame.selected) or type(frame.selected) is sheet_read.Selected
        self.__worker_cleanup = threading.Lock() if worker_cleanup else None
        self.__sheet_busy = False
        self.__worker_close = service.close if self.__worker_cleanup is not None else None

    def __take_worker_close(self):
        # The caller and the worker compete for the same close callback. The
        # winner owns disposal; this lock is never held during I/O or close.
        with self.__worker_cleanup:
            if self.__sheet_busy:
                return None
            close, self.__worker_close = self.__worker_close, None
        return close

    @contextmanager
    def __sheet_lease(self, step):
        # Either step may use a different executor thread. While discovery is
        # executing, only that worker can dispose; idle ownership returns to
        # the caller between steps. Never hold the lock during I/O or close.
        frame = self.__frame
        with self.__worker_cleanup:
            _check_step(frame, step)
            if self.__sheet_busy or self.__worker_close is None:
                raise admission.AdmissionDenied()
            self.__sheet_busy = True
        with ExitStack() as cleanup:
            try:
                yield
            finally:
                with self.__worker_cleanup:
                    self.__sheet_busy = False
                    if not frame.active:
                        close, self.__worker_close = self.__worker_close, None
                        _push_worker_close(cleanup, close)

    def close(self):
        if self.__worker_cleanup is None:
            self.__service.close()
        elif (close := self.__take_worker_close()) is not None:
            close()

    def __getattr__(self, name):
        return _guard_sheet(self.__frame, self.__lookup)(name)

    def __lookup(self, name):
        frame = _write_frame(self.__frame)

        def guard(function):
            return _guard_sheet(frame, function)
        step = frame.step
        def check():
            _check_step(frame, step)
        parts = step.operation.split('.')
        service, path, method = parts[0], parts[1:-1], parts[-1]
        if name == 'insert' and type(_policy.get()) is TasksCreatePolicy:
            return self.tasklists().insert
        if name != path[0]:
            if type(frame.selected) is sheet_read.Selected:
                raise admission.AdmissionDenied()
            raise AttributeError(name)
        discovery = self.__service
        take_worker_close = self.__take_worker_close
        sheet_lease = self.__sheet_lease

        def finite_collection(current, remaining):
            # Keep the raw discovery collection and its path out of the facade's
            # attributes. The only public handles are bound to this exact step.
            class FiniteCollection:
                @guard
                def __getattr__(self, name):
                    check()
                    if remaining:
                        if name != remaining[0]:
                            raise admission.AdmissionDenied()
                        @guard
                        def collection(*args, **kwargs):
                            check()
                            if args or kwargs:
                                raise admission.AdmissionDenied()
                            return finite_collection(getattr(current, name)(), remaining[1:])
                        return collection
                    if name != method:
                        raise admission.AdmissionDenied()
                    return call

            @guard
            def call(**kwargs):
                check()
                validated = _checked(_validators(frame.selected).validate_call, frame.selected,
                    step.operation, kwargs, service=service,
                    version=frame.spec.bindings[0].version,
                    **({'detail': frame.progress.sheet_detail}
                       if type(frame.selected) is sheet_read.Selected else {}))
                with step.budget.lock:
                    check()
                    if step.budget.operation_used:
                        raise admission.AdmissionDenied()
                    step.budget.operation_used = True
                    if type(frame.selected) is draft.Selected:
                        step.budget.body = validated
                    elif not _step_bound(frame):
                        step.budget.body = kwargs.get('body')
                request = getattr(current, method)(**kwargs)
                class ExecuteOnly:
                    @guard
                    def execute(self, *args, **kwargs):
                        check()
                        if args or (kwargs and not (set(kwargs) == {'num_retries'}
                                and type(kwargs['num_retries']) is int
                                and kwargs['num_retries'] == 0)):
                            raise admission.AdmissionDenied()
                        with step.budget.lock:
                            check()
                            if step.budget.executed:
                                raise admission.AdmissionDenied()
                            step.budget.executed = True
                        if not _step_bound(frame):
                            return request.execute(num_retries=0)
                        with ExitStack() as cleanup:
                            if _worker_close(frame.selected):
                                # `to_thread` cancellation does not stop this worker.
                                # Own close before entering discovery execution.
                                close = take_worker_close()
                                if close is None:
                                    raise admission.AdmissionDenied()
                                _push_worker_close(cleanup, close)
                                check()
                            elif type(frame.selected) is sheet_read.Selected:
                                cleanup.enter_context(sheet_lease(step))
                            current = _execute_step.set(step)
                            try:
                                result = request.execute(num_retries=0)
                            except Exception as error:
                                if type(frame.selected) is sheet_read.Selected and step.operation == sheet_read.DETAIL:
                                    from googleapiclient.errors import HttpError
                                    if isinstance(error, HttpError):
                                        # Upstream logs and swallows detail failures. Pass a bounded
                                        # API error to its outer HTTP diagnostic wrapper instead.
                                        frame.progress.sheet_http_error = error
                                raise
                            finally:
                                _execute_step.reset(current)
                            if type(frame.selected) is task_item.Selected:
                                result = _checked(task_item.response_for_renderer, frame.selected, result)
                            if type(frame.selected) is tasks_page.Selected:
                                _checked(tasks_page.validate_response, frame.selected, result)
                            if type(frame.selected) is events.Selected:
                                _checked(events.validate_response, frame.selected, result)
                            if type(frame.selected) is drive.Selected:
                                _checked(drive.validate_response, step.operation, result)
                            detail = None
                            if type(frame.selected) is sheet_read.Selected:
                                if step.operation == sheet_read.VALUES:
                                    detail = _checked(sheet_read.validate_values, frame.selected, result)
                                else:
                                    _checked(sheet_read.validate_detail, frame.progress.sheet_detail, result)
                            with step.budget.lock:
                                check()
                                if not (step.budget.sent and step.budget.wire_sent
                                        and step.budget.success_status):
                                    raise admission.AdmissionDenied()
                                if step.operation == sheet_read.VALUES and type(frame.selected) is sheet_read.Selected:
                                    frame.progress.sheet_detail = detail
                                    # No error token: retire the unused detail step.
                                    frame.progress.index += 1 if detail is not None else 2
                                else:
                                    frame.progress.index += 1
                            return result
                return ExecuteOnly()
            return FiniteCollection()
        return getattr(finite_collection(discovery, path), name)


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
    operations = selected.operations if selected is not None else ()
    plan = tuple(_Step(op, _Budget(threading.Lock())) for op in operations)
    frame = _Invocation(request, spec, selected, plan, _Progress())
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
                exposed = _CreateService(service, frame) if selected is not None else service
                if _worker_close(selected) or type(selected) is sheet_read.Selected:
                    _push_worker_close(cleanup, exposed.close)
                else:
                    cleanup.callback(service.close)
                services[binding.parameter] = exposed
            if admission._current() is not request:
                raise admission.AdmissionDenied()
            admission._credential_token()
            try:
                private = {spec.identity: request.admission.email}
                if type(selected) is tasks_page.Selected:
                    private['_strict_single_page'] = True
                if type(selected) is draft.Selected:
                    if selected.identity != request.admission.email:
                        raise admission.AdmissionDenied()
                    private['from_email'] = selected.identity
                result = await func(**services, **private, **bound.arguments)
                if type(selected) is sheet_read.Selected:
                    if frame.progress.sheet_denied:
                        raise admission.AdmissionDenied()
                    if frame.progress.sheet_http_error is not None:
                        raise frame.progress.sheet_http_error
                if _step_bound(frame) and frame.index != len(frame.plan):
                    raise admission.AdmissionDenied()
                if type(selected) is sheet_read.Selected:
                    _checked(sheet_read.validate_rendered, result)
                if spec.tool in _BOUNDED_GET:
                    _, rendered_limit = _BOUNDED_GET[spec.tool]
                    try:
                        if (type(result) is not str or len(result) > rendered_limit
                                or len(result.encode('utf-8')) > rendered_limit):
                            raise admission.AdmissionDenied()
                    except UnicodeEncodeError:
                        raise admission.AdmissionDenied() from None
                return result
            except Exception:
                # Never surface an upstream response or parser error as tool output.
                if spec.tool in _BOUNDED_GET:
                    raise admission.AdmissionDenied() from None
                raise
            finally:
                # Cancellation can leave a discovery worker running in a copied
                # context. Revoke the step-bound plan before closing the service.
                if _step_bound(frame):
                    frame.progress.active = False
    except Exception as exc:
        if type(selected) is task_item.Selected and plan[0].budget.wire_sent:
            # The wire budget is reserved before connect: err on the side of
            # uncertainty rather than implying a failed write can be repeated.
            from fastmcp.exceptions import ToolError
            raise ToolError(task_item.UNCERTAIN) from None
        # CancelledError bypasses this boundary. Worker-owned invocations must
        # not leak transport/parser errors to the upstream logging decorator.
        if _worker_close(selected) and type(exc) is not admission.AdmissionDenied:
            raise admission.AdmissionDenied() from None
        raise
    finally:
        frame.progress.active = False
        _invocation.reset(token)


def single_service(func, service_type, scopes, version):
    tool_name = func.__module__ + "." + func.__name__
    if tool_name == task_item.TOOL:
        spec = _InvocationSpec(tool_name, (_ServiceBinding('service', 'tasks', 'v1',
                                                           frozenset({task_item.SCOPE})),))
        public = _public_signature(func, spec)

        @wraps(func)
        async def dispatch(*args, **kwargs):
            policy = validate_policy(_policy.get())
            if (type(policy) is not ToolSetPolicy or tool_name not in policy.tools
                    or service_type != 'tasks' or type(scopes) is not str or scopes != 'tasks'
                    or version not in (None, 'v1')):
                raise admission.AdmissionDenied()
            try:
                arguments = dict(public.bind(*args, **kwargs).arguments)
            except TypeError:
                raise admission.AdmissionDenied() from None
            selected = _checked(task_item.preflight, arguments,
                                admission._current().admission.granted_scopes, policy.scopes)
            return await _invoke(func, spec, args, kwargs, selected=selected)
        dispatch.__signature__ = public
        return dispatch
    if tool_name in (events.TOOL, tasks_page.TOOL):
        page, service, api_version, read = (
            (events, "calendar", "v3", "calendar_read") if tool_name == events.TOOL else
            (tasks_page, "tasks", "v1", "tasks_read"))
        spec = _InvocationSpec(tool_name, (_ServiceBinding('service', service, api_version,
                                                           frozenset({page.READONLY})),))
        public = _public_signature(func, spec)

        @wraps(func)
        async def dispatch(*args, **kwargs):
            policy = validate_policy(_policy.get())
            if (type(policy) is not ToolSetPolicy or tool_name not in policy.tools
                    or service_type != service or type(scopes) is not str or scopes != read
                    or version not in (None, api_version)):
                raise admission.AdmissionDenied()
            try:
                arguments = dict(public.bind(*args, **kwargs).arguments)
            except TypeError:
                raise admission.AdmissionDenied() from None
            selected = _checked(page.preflight, arguments,
                                admission._current().admission.granted_scopes, policy.scopes)
            return await _invoke(func, spec, args, kwargs, selected=selected)
        dispatch.__signature__ = public
        return dispatch
    if tool_name == drive.TOOL:
        spec = _InvocationSpec(tool_name, (_ServiceBinding('service', 'drive', 'v3', drive.SCOPES),))
        public = _public_signature(func, spec)
        @wraps(func)
        async def dispatch(*args, **kwargs):
            policy = validate_policy(_policy.get())
            if (type(policy) is not ToolSetPolicy or tool_name not in policy.tools
                    or service_type != 'drive' or scopes != 'drive_file'
                    or version not in (None, 'v3')):
                raise admission.AdmissionDenied()
            try:
                arguments = dict(public.bind(*args, **kwargs).arguments)
            except TypeError:
                raise admission.AdmissionDenied() from None
            selected = _checked(drive.preflight, arguments,
                admission._current().admission.granted_scopes, policy.scopes)
            return await _invoke(func, spec, args, kwargs, selected=selected)
        dispatch.__signature__ = public
        return dispatch
    if tool_name == draft.TOOL:
        spec = _InvocationSpec(tool_name, (_ServiceBinding(
            'service', draft.SERVICE, draft.VERSION, draft.SCOPES),))
        public = _public_signature(func, spec)
        @wraps(func)
        async def dispatch(*args, **kwargs):
            policy = validate_policy(_policy.get())
            if (type(policy) is not ToolSetPolicy or tool_name not in policy.tools
                    or service_type != draft.SERVICE or type(scopes) is not str
                    or scopes != draft.DECORATOR_SCOPE or version not in (None, draft.VERSION)):
                raise admission.AdmissionDenied()
            try:
                arguments = dict(public.bind(*args, **kwargs).arguments)
            except TypeError:
                raise admission.AdmissionDenied() from None
            caller = admission.current_admission()
            selected = _checked(draft.preflight, arguments, caller.email,
                                caller.granted_scopes, policy.scopes)
            return await _invoke(func, spec, args, kwargs, selected=selected)
        dispatch.__signature__ = public
        return dispatch
    if tool_name in (sheets.TOOL, sheet_read.TOOL):
        selected_policy = sheet_read if tool_name == sheet_read.TOOL else sheets
        spec = _InvocationSpec(tool_name, (_ServiceBinding(
            'service', selected_policy.SERVICE, selected_policy.VERSION, selected_policy.SCOPES),))
        public = _public_signature(func, spec)
        @wraps(func)
        async def dispatch(*args, **kwargs):
            policy = validate_policy(_policy.get())
            if (type(policy) is not ToolSetPolicy or tool_name not in policy.tools
                    or service_type != selected_policy.SERVICE or type(scopes) is not str
                    or scopes != selected_policy.DECORATOR_SCOPE or version not in (None, selected_policy.VERSION)):
                raise admission.AdmissionDenied()
            try:
                arguments = dict(public.bind(*args, **kwargs).arguments)
            except TypeError:
                raise admission.AdmissionDenied() from None
            selected = _checked(selected_policy.preflight, arguments,
                admission._current().admission.granted_scopes, policy.scopes)
            return await _invoke(func, spec, args, kwargs, selected=selected)
        dispatch.__signature__ = public
        return dispatch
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
                if tool_name == taskcal.GET_TASK:
                    raise admission.AdmissionDenied()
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
