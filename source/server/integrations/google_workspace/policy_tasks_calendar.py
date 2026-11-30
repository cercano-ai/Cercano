"""INERT candidate policy; no runtime registration, credentials, I/O or approval.

preflight(tool, arguments) -> immutable Selected. validate_call checks one source
call against that branch, not merely an operation union. The common core owns
identity, approved scopes, ordering, response provenance and single-attempt I/O.
"""
from dataclasses import dataclass
from types import MappingProxyType
from datetime import datetime, date, timedelta, timezone
from zoneinfo import ZoneInfo, ZoneInfoNotFoundError
import json
import re


CALENDAR_CREATE_BODY_LIMIT = 16384
GET_TASK = 'gtasks.tasks_tools.get_task'
GET_TASK_SCOPE = 'https://www.googleapis.com/auth/tasks.readonly'
GET_TASK_RAW_LIMIT = 128 * 1024
GET_TASK_RENDERED_LIMIT = 64 * 1024
_GET_TASK_ID = r'[A-Za-z0-9_-]{1,256}'


def get_task_schema():
    return {
        'type': 'object', 'additionalProperties': False,
        'properties': {key: {'type': 'string', 'pattern': '^' + _GET_TASK_ID + r'(?![\s\S])'}
                       for key in ('task_list_id', 'task_id')},
        'required': ['task_list_id', 'task_id'],
    }


class Rejected(ValueError):
    pass


class Deferred(Rejected):
    """Reject before *any* upstream execution for this argument branch."""


def require(ok, reason):
    if not ok:
        raise Rejected(reason)


def text(v, limit=8192, empty=True):
    require(type(v) is str and len(v) <= limit and (empty or bool(v)), 'invalid text')
    require(not any(ord(c) < 32 and c not in '\n\r\t' for c in v), 'control character')
    return v


def segment(v):
    text(v, 1024, False)
    require(re.fullmatch(r'[A-Za-z0-9_@.+:=-]+', v) is not None and v not in ('.', '..'), 'unsafe path segment')
    return v


def integer(v, low, high):
    require(type(v) is int and low <= v <= high, 'integer out of bounds')


def timestamp(v):
    text(v, 64, False)
    require(re.fullmatch(r'\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d+)?(?:Z|[+-]\d\d:\d\d)', v) is not None, 'RFC3339 required')
    try:
        return datetime.fromisoformat(v.replace('Z', '+00:00'))
    except ValueError as e:
        raise Rejected('invalid timestamp') from e


def frozen_json(v, _depth=0):
    require(_depth <= 16, "JSON nesting limit")
    if type(v) in (dict, list):
        require(len(v) <= 4096, "JSON collection limit")
    # Strict JSON types, including bool/int distinctions; never serialize objects.
    if v is None or type(v) in (str, bool, int):
        return json.dumps(v, sort_keys=True, separators=(',', ':'))
    if type(v) is list:
        for item in v:
            frozen_json(item, _depth + 1)
    elif type(v) is dict:
        require(all(type(k) is str for k in v), 'non-string key')
        for item in v.values():
            frozen_json(item, _depth + 1)
    else:
        raise Rejected('not pure JSON')
    return json.dumps(v, sort_keys=True, separators=(',', ':'))


@dataclass(frozen=True)
class Operation:
    service: str
    version: str
    origin: str
    method: str
    path_template: str
    api_scope_alternatives: tuple


@dataclass(frozen=True)
class Tool:
    service: str
    version: str
    operations: tuple
    defaults_json: str
    required: tuple


@dataclass(frozen=True)
class Selected:
    tool: str
    branch: str
    arguments_json: str
    operations: tuple
    # One alternative-set per reachable operation: AND of ORs, NOT scope union.
    api_scope_requirements: tuple

    def scopes_satisfied(self, granted, configured_approved):
        # Approval is supplied separately by trusted integration, never inferred.
        available = set(granted) & set(configured_approved)
        return all(available.intersection(alternatives) for alternatives in self.api_scope_requirements)


# Frozen source/discovery evidence, not authority outside a Selected branch.
OPERATIONS = MappingProxyType({
    'calendar.acl.delete': Operation('calendar', 'v3', 'https://www.googleapis.com', 'DELETE', '/calendar/v3/calendars/{calendarId}/acl/{ruleId}', ('https://www.googleapis.com/auth/calendar', 'https://www.googleapis.com/auth/calendar.acls')),
    'calendar.acl.insert': Operation('calendar', 'v3', 'https://www.googleapis.com', 'POST', '/calendar/v3/calendars/{calendarId}/acl', ('https://www.googleapis.com/auth/calendar', 'https://www.googleapis.com/auth/calendar.acls')),
    'calendar.acl.list': Operation('calendar', 'v3', 'https://www.googleapis.com', 'GET', '/calendar/v3/calendars/{calendarId}/acl', ('https://www.googleapis.com/auth/calendar', 'https://www.googleapis.com/auth/calendar.acls', 'https://www.googleapis.com/auth/calendar.acls.readonly')),
    'calendar.acl.patch': Operation('calendar', 'v3', 'https://www.googleapis.com', 'PATCH', '/calendar/v3/calendars/{calendarId}/acl/{ruleId}', ('https://www.googleapis.com/auth/calendar', 'https://www.googleapis.com/auth/calendar.acls')),
    'calendar.calendarList.list': Operation('calendar', 'v3', 'https://www.googleapis.com', 'GET', '/calendar/v3/users/me/calendarList', ('https://www.googleapis.com/auth/calendar', 'https://www.googleapis.com/auth/calendar.calendarlist', 'https://www.googleapis.com/auth/calendar.calendarlist.readonly', 'https://www.googleapis.com/auth/calendar.readonly')),
    'calendar.calendars.insert': Operation('calendar', 'v3', 'https://www.googleapis.com', 'POST', '/calendar/v3/calendars', ('https://www.googleapis.com/auth/calendar', 'https://www.googleapis.com/auth/calendar.app.created', 'https://www.googleapis.com/auth/calendar.calendars')),
    'calendar.events.delete': Operation('calendar', 'v3', 'https://www.googleapis.com', 'DELETE', '/calendar/v3/calendars/{calendarId}/events/{eventId}', ('https://www.googleapis.com/auth/calendar', 'https://www.googleapis.com/auth/calendar.app.created', 'https://www.googleapis.com/auth/calendar.events', 'https://www.googleapis.com/auth/calendar.events.owned')),
    'calendar.events.get': Operation('calendar', 'v3', 'https://www.googleapis.com', 'GET', '/calendar/v3/calendars/{calendarId}/events/{eventId}', ('https://www.googleapis.com/auth/calendar', 'https://www.googleapis.com/auth/calendar.app.created', 'https://www.googleapis.com/auth/calendar.events', 'https://www.googleapis.com/auth/calendar.events.freebusy', 'https://www.googleapis.com/auth/calendar.events.owned', 'https://www.googleapis.com/auth/calendar.events.owned.readonly', 'https://www.googleapis.com/auth/calendar.events.public.readonly', 'https://www.googleapis.com/auth/calendar.events.readonly', 'https://www.googleapis.com/auth/calendar.readonly')),
    'calendar.events.insert': Operation('calendar', 'v3', 'https://www.googleapis.com', 'POST', '/calendar/v3/calendars/{calendarId}/events', ('https://www.googleapis.com/auth/calendar', 'https://www.googleapis.com/auth/calendar.app.created', 'https://www.googleapis.com/auth/calendar.events', 'https://www.googleapis.com/auth/calendar.events.owned')),
    'calendar.events.list': Operation('calendar', 'v3', 'https://www.googleapis.com', 'GET', '/calendar/v3/calendars/{calendarId}/events', ('https://www.googleapis.com/auth/calendar', 'https://www.googleapis.com/auth/calendar.app.created', 'https://www.googleapis.com/auth/calendar.events', 'https://www.googleapis.com/auth/calendar.events.freebusy', 'https://www.googleapis.com/auth/calendar.events.owned', 'https://www.googleapis.com/auth/calendar.events.owned.readonly', 'https://www.googleapis.com/auth/calendar.events.public.readonly', 'https://www.googleapis.com/auth/calendar.events.readonly', 'https://www.googleapis.com/auth/calendar.readonly')),
    'calendar.events.move': Operation('calendar', 'v3', 'https://www.googleapis.com', 'POST', '/calendar/v3/calendars/{calendarId}/events/{eventId}/move', ('https://www.googleapis.com/auth/calendar', 'https://www.googleapis.com/auth/calendar.events', 'https://www.googleapis.com/auth/calendar.events.owned')),
    'calendar.events.patch': Operation('calendar', 'v3', 'https://www.googleapis.com', 'PATCH', '/calendar/v3/calendars/{calendarId}/events/{eventId}', ('https://www.googleapis.com/auth/calendar', 'https://www.googleapis.com/auth/calendar.app.created', 'https://www.googleapis.com/auth/calendar.events', 'https://www.googleapis.com/auth/calendar.events.owned')),
    'tasks.tasklists.delete': Operation('tasks', 'v1', 'https://tasks.googleapis.com', 'DELETE', '/tasks/v1/users/@me/lists/{tasklist}', ('https://www.googleapis.com/auth/tasks',)),
    'tasks.tasklists.get': Operation('tasks', 'v1', 'https://tasks.googleapis.com', 'GET', '/tasks/v1/users/@me/lists/{tasklist}', ('https://www.googleapis.com/auth/tasks', 'https://www.googleapis.com/auth/tasks.readonly')),
    'tasks.tasklists.insert': Operation('tasks', 'v1', 'https://tasks.googleapis.com', 'POST', '/tasks/v1/users/@me/lists', ('https://www.googleapis.com/auth/tasks',)),
    'tasks.tasklists.list': Operation('tasks', 'v1', 'https://tasks.googleapis.com', 'GET', '/tasks/v1/users/@me/lists', ('https://www.googleapis.com/auth/tasks', 'https://www.googleapis.com/auth/tasks.readonly')),
    'tasks.tasklists.update': Operation('tasks', 'v1', 'https://tasks.googleapis.com', 'PUT', '/tasks/v1/users/@me/lists/{tasklist}', ('https://www.googleapis.com/auth/tasks',)),
    'tasks.tasks.clear': Operation('tasks', 'v1', 'https://tasks.googleapis.com', 'POST', '/tasks/v1/lists/{tasklist}/clear', ('https://www.googleapis.com/auth/tasks',)),
    'tasks.tasks.delete': Operation('tasks', 'v1', 'https://tasks.googleapis.com', 'DELETE', '/tasks/v1/lists/{tasklist}/tasks/{task}', ('https://www.googleapis.com/auth/tasks',)),
    'tasks.tasks.get': Operation('tasks', 'v1', 'https://tasks.googleapis.com', 'GET', '/tasks/v1/lists/{tasklist}/tasks/{task}', ('https://www.googleapis.com/auth/tasks', 'https://www.googleapis.com/auth/tasks.readonly')),
    'tasks.tasks.insert': Operation('tasks', 'v1', 'https://tasks.googleapis.com', 'POST', '/tasks/v1/lists/{tasklist}/tasks', ('https://www.googleapis.com/auth/tasks',)),
    'tasks.tasks.list': Operation('tasks', 'v1', 'https://tasks.googleapis.com', 'GET', '/tasks/v1/lists/{tasklist}/tasks', ('https://www.googleapis.com/auth/tasks', 'https://www.googleapis.com/auth/tasks.readonly')),
    'tasks.tasks.move': Operation('tasks', 'v1', 'https://tasks.googleapis.com', 'POST', '/tasks/v1/lists/{tasklist}/tasks/{task}/move', ('https://www.googleapis.com/auth/tasks',)),
    'tasks.tasks.update': Operation('tasks', 'v1', 'https://tasks.googleapis.com', 'PUT', '/tasks/v1/lists/{tasklist}/tasks/{task}', ('https://www.googleapis.com/auth/tasks',)),
})

TOOLS = MappingProxyType({
    'gtasks.tasks_tools.list_task_lists': Tool('tasks', 'v1', ('tasks.tasklists.list',), '{"max_results": 1000, "page_token": null}', ()),
    'gtasks.tasks_tools.get_task_list': Tool('tasks', 'v1', ('tasks.tasklists.get',), '{}', ('task_list_id',)),
    'gtasks.tasks_tools.manage_task_list': Tool('tasks', 'v1', ('tasks.tasklists.insert', 'tasks.tasklists.update', 'tasks.tasklists.delete', 'tasks.tasks.clear'), '{"task_list_id": null, "title": null}', ('action',)),
    'gtasks.tasks_tools.list_tasks': Tool('tasks', 'v1', ('tasks.tasks.list',), '{"completed_max": null, "completed_min": null, "due_max": null, "due_min": null, "max_results": 20, "page_token": null, "show_assigned": false, "show_completed": true, "show_deleted": false, "show_hidden": false, "updated_min": null}', ('task_list_id',)),
    GET_TASK: Tool('tasks', 'v1', ('tasks.tasks.get',), '{}', ('task_list_id', 'task_id')),
    'gtasks.tasks_tools.manage_task': Tool('tasks', 'v1', ('tasks.tasks.get', 'tasks.tasks.insert', 'tasks.tasks.update', 'tasks.tasks.delete', 'tasks.tasks.move'), '{"destination_task_list": null, "due": null, "notes": null, "parent": null, "previous": null, "status": null, "task_id": null, "title": null}', ('action', 'task_list_id')),
    'gcalendar.calendar_tools.list_calendars': Tool('calendar', 'v3', ('calendar.calendarList.list',), '{"max_results": null, "page_token": null}', ()),
    'gcalendar.calendar_tools.get_events': Tool('calendar', 'v3', ('calendar.events.get', 'calendar.events.list'), '{"calendar_id": "primary", "detailed": false, "event_id": null, "include_attachments": false, "max_results": 25, "page_token": null, "query": null, "single_events": true, "time_max": null, "time_min": null}', ()),
    'gcalendar.calendar_tools.manage_event': Tool('calendar', 'v3', ('calendar.events.get', 'calendar.events.insert', 'calendar.events.patch', 'calendar.events.delete', 'calendar.events.move'), '{"add_google_meet": null, "attachments": null, "attendees": null, "calendar_id": "primary", "color_id": null, "conference_data": null, "conference_id": null, "conference_passcode": null, "conference_provider": null, "conference_uri": null, "description": null, "destination_calendar_id": null, "end_time": null, "end_timezone": null, "event_id": null, "guests_can_invite_others": null, "guests_can_modify": null, "guests_can_see_other_guests": null, "location": null, "recurrence": null, "reminders": null, "response": null, "rsvp_comment": null, "send_updates": null, "start_time": null, "start_timezone": null, "summary": null, "this_and_following": false, "timezone": null, "transparency": null, "use_default_reminders": null, "visibility": null}', ('action',)),
    'gcalendar.calendar_tools.manage_calendar': Tool('calendar', 'v3', ('calendar.calendars.insert', 'calendar.acl.list', 'calendar.acl.insert', 'calendar.acl.patch', 'calendar.acl.delete'), '{"calendar_id": "primary", "description": null, "page_token": null, "role": null, "rule_id": null, "scope_type": "user", "scope_value": null, "send_notifications": true, "summary": null, "timezone": null}', ('action',)),
})

_BOOL = frozenset('show_completed show_deleted show_hidden show_assigned detailed include_attachments single_events add_google_meet use_default_reminders guests_can_modify guests_can_invite_others guests_can_see_other_guests this_and_following send_notifications'.split())
_IDS = frozenset('task_list_id task_id parent previous destination_task_list calendar_id event_id destination_calendar_id rule_id'.split())
_ENUMS = MappingProxyType({
    'status': ('needsAction', 'completed'),
    'response': ('accepted', 'declined', 'tentative', 'needsAction'),
    'send_updates': ('all', 'externalOnly', 'none'),
    'transparency': ('opaque', 'transparent'),
    'visibility': ('default', 'public', 'private', 'confidential'),
})


def attendees(value):
    require(type(value) is list and len(value) <= 200, 'attendee list required; maximum 200')
    result = []
    for item in value:
        if type(item) is str:
            item = {'email': item}
        require(type(item) is dict and 'email' in item, 'attendee email required')
        require(not set(item) - {'email', 'displayName', 'optional', 'resource', 'responseStatus', 'comment', 'additionalGuests', 'self', 'organizer', 'id'}, 'unknown attendee field')
        require(re.fullmatch(r'[^\s/@]+@[^\s/@]+', text(item['email'], 320, False)) is not None, 'invalid attendee email')
        for k, v in item.items():
            if k in ('optional', 'resource', 'self', 'organizer'):
                require(type(v) is bool, 'attendee boolean')
            elif k == 'additionalGuests':
                integer(v, 0, 200)
            elif k == 'responseStatus':
                require(v in _ENUMS['response'], 'response status')
            else:
                text(v)
        result.append(dict(item))
    return result or None


def reminders(value):
    if type(value) is str:
        try:
            value = json.loads(value)
        except ValueError as e:
            raise Rejected('invalid reminder JSON') from e
    require(type(value) is list and len(value) <= 5, 'reminder list maximum five')
    for r in value:
        require(type(r) is dict and set(r) == {'method', 'minutes'}, 'reminder schema')
        require(r['method'] in ('email', 'popup'), 'reminder method')
        integer(r['minutes'], 0, 40320)
    return value


def recurrence(value):
    require(type(value) is list and len(value) <= 32, 'recurrence list')
    for line in value:
        text(line, 4096, False)
        require(re.fullmatch(r'(RRULE|EXRULE|RDATE|EXDATE)[:;][A-Za-z0-9=;,:+TZ/._-]+', line) is not None, 'recurrence line not permitted')


def boundary(value, zone):
    text(value, 64, False)
    try:
        if 'T' not in value:
            require(re.fullmatch(r'\d{4}-\d\d-\d\d', value) is not None, 'date format')
            date.fromisoformat(value)
            return {'date': value}
        dt = datetime.fromisoformat(re.sub(r'[zZ]$', '+00:00', value))
        if zone is None:
            return {'dateTime': value}
        tz = ZoneInfo(zone)
        if dt.tzinfo is not None:
            value = dt.astimezone(tz).isoformat()
        return {'dateTime': value, 'timeZone': zone}
    except (ValueError, ZoneInfoNotFoundError) as e:
        raise Rejected('invalid event boundary') from e


def filter_time(value):
    # Explicit narrowed subset of _correct_time_format_for_api: RFC3339, date,
    # or naive seconds in UTC. Reject null-like/double-encoded inputs, not rewrite.
    if value is None:
        return None
    text(value, 64, False)
    if len(value) == 10:
        try:
            return datetime.combine(date.fromisoformat(value), datetime.min.time(), timezone.utc).isoformat().replace('+00:00', 'Z')
        except ValueError as e:
            raise Rejected('invalid filter date') from e
    if len(value) == 19:
        try:
            datetime.strptime(value, '%Y-%m-%dT%H:%M:%S')
        except ValueError as e:
            raise Rejected('invalid filter date') from e
        return value + 'Z'
    timestamp(value)
    return value


def preflight(tool, arguments):
    """Pure branch selection. Public arguments exclude trusted service/identity.

    Raises Rejected/Deferred before upstream entry. Defaults are evidence, not
    changes to the caller's dictionary. Caller must execute original arguments.
    """
    require(type(tool) is str and tool in TOOLS, 'unsupported tool')
    require(type(arguments) is dict, 'arguments must be a dictionary')
    if tool == GET_TASK:
        require(set(arguments) == {'task_list_id', 'task_id'}, 'exact task IDs required')
        require(all(type(v) is str and len(v) <= 256 and re.fullmatch(_GET_TASK_ID, v)
                    for v in arguments.values()), 'unsafe task ID')
    require(len(frozen_json(arguments)) <= 131072, "argument size limit")
    meta = TOOLS[tool]
    a = json.loads(meta.defaults_json)
    require(not set(arguments) - (set(a) | set(meta.required)), 'unknown/injected argument')
    require(set(meta.required) <= set(arguments), 'missing argument')
    a.update(arguments)
    name = tool.rsplit('.', 1)[1]
    for k, v in a.items():
        if v is None:
            require(k not in meta.required and (k not in _BOOL or json.loads(meta.defaults_json).get(k) is None) and k != 'calendar_id', 'required argument is null')
            continue
        if k in _BOOL:
            require(type(v) is bool, 'boolean required: ' + k)
        elif k in _IDS:
            segment(v)
        elif k == 'max_results':
            integer(v, 1, {'list_tasks': 100, 'list_task_lists': 1000, 'list_calendars': 250, 'get_events': 2500}[name])
        elif k in _ENUMS:
            require(type(v) is str and v in _ENUMS[k], 'invalid enum: ' + k)
        elif k == 'attendees':
            attendees(v)
        elif k == 'reminders':
            reminders(v)
        elif k == 'recurrence':
            recurrence(v)
        elif k in ('attachments', 'conference_data'):
            pass  # deferred below, never traversed by a client
        else:
            text(v, 8192)
    for key in ('due', 'completed_max', 'completed_min', 'due_max', 'due_min', 'updated_min'):
        if a.get(key) is not None:
            timestamp(a[key])
    if a.get('due_max') is not None:
        try:
            timestamp(a['due_max']) + timedelta(days=1)
        except OverflowError as e:
            raise Rejected('dueMax overflow') from e
    for key in ('time_min', 'time_max'):
        if key in a:
            filter_time(a[key])
    for key in ('timezone', 'start_timezone', 'end_timezone'):
        if a.get(key) is not None:
            try:
                ZoneInfo(a[key])
            except (ValueError, ZoneInfoNotFoundError) as e:
                raise Rejected('unknown timezone') from e
    for key in ('start_time', 'end_time'):
        if a.get(key) is not None:
            boundary(a[key], a.get(key.replace('_time', '_timezone')) or a.get('timezone'))
    if a.get('color_id') is not None:
        require(a['color_id'] in tuple(str(i) for i in range(1, 12)), 'use explicit color ID 1..11')
    action = a.get('action')
    if action is not None and meta.service == 'calendar':
        action = action.lower().strip()  # source does this; original args retained
    branch = action or ('get' if tool == GET_TASK or a.get('event_id') else 'list')
    ops = ()
    if name in ('list_task_lists', 'get_task_list', 'list_tasks', 'get_task', 'list_calendars'):
        ops = meta.operations
    elif name == 'manage_task_list':
        require(action in ('create', 'update', 'delete', 'clear_completed'), 'unsupported action')
        if action in ('create', 'update'):
            text(a.get('title'), 1024, False)
        if action != 'create':
            segment(a.get('task_list_id'))
        ops = (('tasks.tasks.clear' if action == 'clear_completed' else 'tasks.tasklists.' + {'create': 'insert', 'update': 'update', 'delete': 'delete'}[action]),)
    elif name == 'manage_task':
        require(action in ('create', 'update', 'delete', 'move'), 'unsupported action')
        if action == 'create':
            text(a.get('title'), 1024, False)
        else:
            segment(a.get('task_id'))
        ops = ('tasks.tasks.' + {'create': 'insert', 'update': 'update', 'delete': 'delete', 'move': 'move'}[action],)
        if action == 'update':
            ops = ('tasks.tasks.get',) + ops
    elif name == 'get_events':
        if not a['event_id'] and a['single_events'] and a['page_token']:
            require(a['time_min'] is not None, 'page_token requires time_min')
        ops = ('calendar.events.' + branch,)
    elif name == 'manage_calendar':
        require(action in ('create', 'list_sharing', 'share', 'update_sharing', 'unshare'), 'unsupported action')
        if action in ('update_sharing', 'unshare'):
            raise Deferred('Calendar ACL owner guard requires trusted identity seam')
        if action == 'create':
            text(a.get('summary'), 1024, False)
            body = {'summary': a['summary']}
            for arg, key, limit in (('description', 'description', 8192),
                                    ('timezone', 'timeZone', 128)):
                if a[arg] is not None:
                    text(a[arg], limit, False)
                    body[key] = a[arg]
            # Match discovery JsonModel's default ensure_ascii=True serialization,
            # including separators/envelope, before constructing any service.
            require(len(json.dumps(body).encode('utf-8')) <= CALENDAR_CREATE_BODY_LIMIT,
                    'Calendar create body exceeds 16384 encoded bytes')
        if action == 'share':
            require(a['role'] in ('none', 'freeBusyReader', 'reader', 'writer', 'owner'), 'ACL role')
            require(a['scope_type'] in ('default', 'user', 'group', 'domain'), 'ACL scope')
            if a['scope_type'] == 'default':
                require(a['scope_value'] is None, 'public scope has no value')
            else:
                text(a['scope_value'], 320, False)
                require(a['scope_value'] == a['scope_value'].strip(), 'scope whitespace')
        ops = ({'create': 'calendar.calendars.insert', 'list_sharing': 'calendar.acl.list', 'share': 'calendar.acl.insert'}[action],)
    elif name == 'manage_event':
        require(action in ('create', 'update', 'delete', 'move', 'rsvp'), 'unsupported action')
        if a['this_and_following']:
            raise Deferred('recurrence split: reject before verification read or write')
        if a['attachments'] is not None:
            raise Deferred('attachment resolution / Drive dependency / media not admitted')
        if any(a[k] is not None for k in ('conference_data', 'conference_provider', 'conference_uri', 'conference_passcode', 'conference_id')):
            raise Deferred('third-party conference schema/URL branch not reviewed')
        if action == 'create':
            for k in ('summary', 'start_time', 'end_time'):
                text(a[k], 8192, False)
        else:
            segment(a['event_id'])
        if action == 'move':
            segment(a['destination_calendar_id'])
        if action == 'rsvp':
            require(a['response'] is not None, 'response required')
        if action == 'update' and a['reminders'] is not None and a['use_default_reminders'] is None:
            raise Deferred('reminder-preservation extra read not admitted; specify use_default_reminders')
        if action == 'update':
            require(bool(event_body(a, 'update', {}, '00000000-0000-4000-8000-000000000000')), 'no update fields')
        ops = ('calendar.events.' + {'create': 'insert', 'update': 'patch', 'delete': 'delete', 'move': 'move', 'rsvp': 'patch'}[action],)
        if action in ('update', 'delete', 'rsvp'):
            ops = ('calendar.events.get',) + ops
    check_consumed(name, action, a, arguments)
    require(bool(ops), 'unimplemented branch')
    scopes = ((GET_TASK_SCOPE,),) if tool == GET_TASK else tuple(
        OPERATIONS[o].api_scope_alternatives for o in ops)
    selected = Selected(tool, branch, frozen_json(a), ops, scopes)
    if name in ('list_task_lists', 'list_calendars'):
        # Discovery uses form encoding; budget the actual encoded URL, not
        # token code points. Keep the existing transport ceiling unchanged.
        from urllib.parse import urlencode
        op, params = expected_call(selected)
        params = {k: v for k, v in params.items() if v is not None}
        params['alt'] = 'json'
        meta_op = OPERATIONS[op]
        try:
            encoded = meta_op.origin + meta_op.path_template + '?' + urlencode(params)
        except UnicodeError as e:
            raise Rejected('invalid query Unicode') from e
        require(len(encoded) <= 32768, 'encoded URL size limit')
    return selected


def event_body(a, action, existing, request_id):
    body = {}
    for key in ('summary', 'description', 'location', 'recurrence'):
        v = a[key]
        if (action == 'create' and v) or (action == 'update' and v is not None):
            body[key] = v
    for key in ('start', 'end'):
        if a[key + '_time'] is not None:
            zone = a[key + '_timezone'] if a[key + '_timezone'] is not None else a['timezone']
            body[key] = boundary(a[key + '_time'], zone)
    if a['attendees'] is not None:
        normalized = attendees(a['attendees'])
        if normalized is not None:
            body['attendees'] = normalized
    for arg, key in (('color_id', 'colorId'), ('transparency', 'transparency'), ('visibility', 'visibility'), ('guests_can_modify', 'guestsCanModify'), ('guests_can_invite_others', 'guestsCanInviteOthers'), ('guests_can_see_other_guests', 'guestsCanSeeOtherGuests')):
        if a[arg] is not None:
            body[key] = a[arg]
    use_default = a['use_default_reminders']
    if action == 'create' and use_default is None:
        use_default = True
    if a['reminders'] is not None or (action == 'create' and not use_default) or (action == 'update' and use_default is not None):
        body['reminders'] = {'useDefault': False if a['reminders'] is not None else use_default}
        if a['reminders'] is not None:
            overrides = reminders(a['reminders'])
            if overrides:
                body['reminders']['overrides'] = overrides
    if a['add_google_meet']:
        require(type(request_id) is str and re.fullmatch(r'[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}', request_id) is not None, 'source UUID4 required')
        body['conferenceData'] = {'createRequest': {'requestId': request_id, 'conferenceSolutionKey': {'type': 'hangoutsMeet'}}}
    elif action == 'update' and a['add_google_meet'] is False:
        body['conferenceData'] = None
    if action == 'update':
        for key in ('summary', 'description', 'location', 'attendees', 'colorId', 'recurrence'):
            if key not in body and key in existing:
                body[key] = existing[key]
    return body


def check_consumed(name, action, a, supplied):
    """Reject branch-inapplicable public keys rather than silently ignoring them."""
    used = None
    if name == 'manage_task_list':
        used = {'action'} | ({'title'} if action == 'create' else {'task_list_id'})
        if action == 'update':
            used.add('title')
    elif name == 'manage_task':
        used = {'action', 'task_list_id'}
        if action != 'create':
            used.add('task_id')
        used |= set({'create': 'title notes due parent previous', 'update': 'title notes due status', 'delete': '', 'move': 'parent previous destination_task_list'}[action].split())
    elif name == 'manage_calendar':
        used = {'action'} | set({'create': 'summary description timezone', 'list_sharing': 'calendar_id page_token', 'share': 'calendar_id role scope_type scope_value send_notifications'}[action].split())
    elif name == 'manage_event':
        used = {'action', 'calendar_id', 'send_updates'}
        if action != 'create':
            used.add('event_id')
        if action in ('create', 'update'):
            used |= set('summary description location start_time end_time timezone start_timezone end_timezone attendees reminders use_default_reminders transparency visibility color_id recurrence guests_can_modify guests_can_invite_others guests_can_see_other_guests add_google_meet'.split())
        elif action == 'move':
            used.add('destination_calendar_id')
        elif action == 'rsvp':
            used |= {'response', 'rsvp_comment'}
        for zone, time in (('timezone', 'start_time'), ('start_timezone', 'start_time'), ('end_timezone', 'end_time')):
            if a[zone] is not None:
                require(a[time] is not None or (zone == 'timezone' and a['end_time'] is not None), 'timezone without boundary')
    elif name == 'get_events':
        if a['include_attachments']:
            raise Deferred('attachment branch not admitted')
        if a['event_id']:
            used = {'calendar_id', 'event_id', 'detailed', 'include_attachments'}
        elif a['single_events'] and a['time_min'] is None:
            raise Deferred('implicit wall clock requires explicit time_min')
    if used is not None:
        require(not set(supplied) - used, 'argument ignored by selected branch')
    for k in ('page_token', 'query'):
        if a.get(k) is not None:
            text(a[k], 2048, False)
    for key in ('description', 'location', 'notes', 'recurrence'):
        if action == 'create' and key in supplied and not a[key]:
            raise Rejected('empty create argument ignored upstream')
    if a.get('attendees') == []:
        raise Rejected('empty attendee list is ignored upstream')


def expected_call(selected, index=0, *, responses=(), request_id=None):
    """Return exact discovery kwargs for one call; responses MUST be core-owned.

    Each response corresponds to a completed earlier call, never caller JSON.
    For task paging index counts actual pages, not operation-catalog entries.
    No effects, imports of upstream, credentials, or clocks occur here.
    """
    require(type(selected) is Selected, 'selection required')
    require(type(index) is int and 0 <= index <= 100, 'call index')
    a = json.loads(selected.arguments_json)
    name = selected.tool.rsplit('.', 1)[1]
    action = selected.branch
    require(len(responses) == index, 'missing prior response provenance')
    for response in responses:
        require(type(response) is dict, 'response object required')
        require(len(frozen_json(response)) <= 1048576, 'response too large')
    if name == 'list_tasks':
        op = selected.operations[0]
    else:
        require(index < len(selected.operations), 'extra call')
        op = selected.operations[index]
    p = {}
    if name.startswith(('get_task', 'list_tasks')) or name == 'manage_task':
        if 'task_list_id' in a:
            p['tasklist'] = a['task_list_id']
    if name == 'get_task' or (name == 'manage_task' and action != 'create'):
        p['task'] = a['task_id']
    if name in ('list_task_lists', 'list_calendars', 'list_tasks'):
        for arg, key in (('max_results', 'maxResults'), ('page_token', 'pageToken')):
            if a[arg] is not None:
                p[key] = a[arg]
    if name == 'list_tasks':
        for arg, key in (('show_completed', 'showCompleted'), ('show_deleted', 'showDeleted'), ('show_hidden', 'showHidden'), ('show_assigned', 'showAssigned'), ('completed_max', 'completedMax'), ('completed_min', 'completedMin'), ('due_max', 'dueMax'), ('due_min', 'dueMin'), ('updated_min', 'updatedMin')):
            if a[arg] is not None:
                p[key] = a[arg]
        if a['due_max'] is not None:
            try:
                p['dueMax'] = (timestamp(a['due_max']) + timedelta(days=1)).isoformat().replace('+00:00', 'Z')
            except OverflowError as e:
                raise Rejected('dueMax overflow') from e
        if index:
            remaining = a['max_results'] or 20
            for response in responses:
                items = response.get('items', [])
                require(type(items) is list and 0 < len(items) <= remaining, 'paging stopped')
                remaining -= len(items)
                token = response.get('nextPageToken')
                text(token, 2048, False)
                require(remaining > 0, 'paging exhausted')
            p.update(pageToken=token, maxResults=str(remaining))
    elif name == 'manage_task_list':
        if action != 'create':
            p['tasklist'] = a['task_list_id']
        if action in ('create', 'update'):
            p['body'] = {'title': a['title']}
            if action == 'update':
                p['body']['id'] = a['task_list_id']
    elif name == 'manage_task':
        if action in ('create', 'move'):
            for arg, key in (('parent', 'parent'), ('previous', 'previous'), ('destination_task_list', 'destinationTasklist')):
                if a[arg] is not None:
                    p[key] = a[arg]
        if action == 'create':
            p['body'] = {'title': a['title']}
            for key in ('notes', 'due'):
                if a[key]:
                    p['body'][key] = a[key]
        if action == 'update' and index == 1:
            old = responses[0]
            b = {'id': a['task_id'], 'title': a['title'] if a['title'] is not None else old.get('title', ''), 'status': a['status'] if a['status'] is not None else old.get('status', 'needsAction')}
            for key in ('notes', 'due'):
                if a[key] is not None:
                    b[key] = a[key]
                elif old.get(key):
                    b[key] = old[key]
            text(b['title']); require(b['status'] in _ENUMS['status'], 'inherited status')
            if 'notes' in b: text(b['notes'])
            if 'due' in b: timestamp(b['due'])
            p['body'] = b
    elif name == 'get_events':
        p = {'calendarId': a['calendar_id']}
        if action == 'get':
            p['eventId'] = a['event_id']
        else:
            p.update(timeMax=filter_time(a['time_max']), maxResults=a['max_results'], singleEvents=a['single_events'])
            if a['time_min']: p['timeMin'] = filter_time(a['time_min'])
            if a['single_events']: p['orderBy'] = 'startTime'
            if a['query']: p['q'] = a['query']
            if a['page_token']: p['pageToken'] = a['page_token']
    elif name == 'manage_calendar':
        if action == 'create':
            b = {'summary': a['summary']}
            for arg, key in (('description', 'description'), ('timezone', 'timeZone')):
                if a[arg]: b[key] = a[arg]
            p = {'body': b}
        else:
            p = {'calendarId': a['calendar_id']}
            if action == 'list_sharing':
                if a['page_token']: p['pageToken'] = a['page_token']
            else:
                scope = {'type': a['scope_type']}
                if a['scope_type'] != 'default': scope['value'] = a['scope_value']
                p.update(body={'role': a['role'], 'scope': scope}, sendNotifications=a['send_notifications'])
    elif name == 'manage_event':
        p = {'calendarId': a['calendar_id']}
        if action != 'create': p['eventId'] = a['event_id']
        if not op.endswith('.get'):
            p['sendUpdates'] = a['send_updates'] or ('none' if action == 'move' else 'all')
            if action == 'move': p['destination'] = a['destination_calendar_id']
            if action in ('create', 'update'):
                old = responses[0] if index else {}
                if 'attendees' in old: attendees(old['attendees'])
                if 'recurrence' in old: recurrence(old['recurrence'])
                for key in ('summary', 'description', 'location', 'colorId'):
                    if key in old: text(old[key])
                p['body'] = event_body(a, action, old, request_id)
                p['conferenceDataVersion'] = 1 if action == 'update' or a['add_google_meet'] else 0
                if action == 'update': p['supportsAttachments'] = True
            if action == 'rsvp':
                old = responses[0]
                require(not old.get('organizer', {}).get('self'), 'organizer RSVP')
                people = attendees(old.get('attendees'))
                require(people is not None, 'no attendees')
                indexes = [i for i, person in enumerate(people) if person.get('self')]
                require(len(indexes) == 1, 'ambiguous self attendee')
                ix = indexes[0]
                people[ix]['responseStatus'] = a['response']
                if a['rsvp_comment'] is not None: people[ix]['comment'] = a['rsvp_comment']
                p['body'] = {'attendees': people}
    return op, p


def validate_call(selected, operation, kwargs, index=0, *, service, version, **context):
    """Validate exact resource call prior to construction/execution; returns None."""
    expected_op, expected = expected_call(selected, index, **context)
    require(operation == expected_op, 'wrong branch operation')
    meta = OPERATIONS[expected_op]
    require((service, version) == (meta.service, meta.version), 'service/version mismatch')
    require(type(kwargs) is dict and frozen_json(kwargs) == frozen_json(expected), 'call differs from source-bound arguments')


def validate_http(selected, operation, method, url, body=None, index=0, **context):
    """Validate canonical encoded transport. No headers/auth authority is granted.

    body is decoded JSON (None for no body). Query order is irrelevant, duplicate
    keys and noncanonical/double encoding are rejected. alt=json alone is fixed
    discovery transport metadata; all credential/quota overrides are forbidden.
    """
    from urllib.parse import quote, quote_plus, urlencode, urlsplit, parse_qsl
    op, params = expected_call(selected, index, **context)
    require(operation == op, 'wrong operation')
    meta = OPERATIONS[op]
    path = meta.path_template
    for key in re.findall(r'\{(\w+)\}', path):
        path = path.replace('{' + key + '}', quote(segment(params.pop(key)), safe=''))
    expected_body = params.pop('body', None)
    require(frozen_json(body) == frozen_json(expected_body), 'body mismatch')
    query = {k: ('true' if v is True else 'false' if v is False else str(v)) for k, v in params.items() if v is not None}
    query['alt'] = 'json'
    if selected.tool == GET_TASK:
        require(type(url) is str and url == meta.origin + path + '?alt=json',
                'exact task discovery URL required')
    text(url, 32768, False)
    require(not any(ord(c) <= 32 or ord(c) == 127 for c in url), 'unsafe URL character')
    try:
        parsed = urlsplit(url)
    except ValueError as e:
        raise Rejected('malformed URL') from e
    require(method == meta.method and parsed.scheme + '://' + parsed.netloc == meta.origin and parsed.path == path and not parsed.fragment, 'destination mismatch')
    try:
        pairs = parse_qsl(parsed.query, keep_blank_values=True, strict_parsing=True)
    except ValueError as e:
        raise Rejected('malformed query') from e
    require(len(pairs) == len(query) and dict(pairs) == query, 'query mismatch')
    canonical = [urlencode(pairs, quote_via=quote)]
    if op in ('tasks.tasklists.list', 'calendar.calendarList.list'):
        canonical.append(urlencode(pairs, quote_via=quote_plus))
    require(parsed.query in canonical, 'noncanonical query encoding')

