"""Explicit offline Calendar list branch; not an entry in the inert catalog."""
from dataclasses import dataclass
from datetime import datetime, timedelta
import re
from urllib.parse import quote, urlencode

from .policy_tasks_calendar import Rejected

TOOL = 'gcalendar.calendar_tools.get_events'
OP = 'calendar.events.list'
READONLY = 'https://www.googleapis.com/auth/calendar.readonly'
PARAMETERS = ('calendar_id', 'time_min', 'time_max', 'max_results', 'page_token')
REQUIRED = PARAMETERS[:-1]
RAW_LIMIT = 256 * 1024
RENDERED_LIMIT = 32 * 1024
MAX_RESULTS = 50
WINDOW = timedelta(days=31)
CALENDAR_ID = r'[A-Za-z0-9][A-Za-z0-9_.@-]{0,253}'
PAGE_TOKEN = r'[A-Za-z0-9_-][A-Za-z0-9_.=-]{0,511}'
TIMESTAMP = r'[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z'


def schema():
    def text(pattern, size):
        return {'type': 'string', 'minLength': 1, 'maxLength': size,
                'pattern': '^' + pattern + r'(?![\s\S])'}
    utc = 'Valid UTC date and time in YYYY-MM-DDTHH:MM:SSZ; no offsets or fractional seconds.'
    return {'type': 'object', 'additionalProperties': False, 'required': list(REQUIRED),
            'properties': {'calendar_id': text(CALENDAR_ID, 254),
                           'time_min': {**text(TIMESTAMP, 20), 'description': utc + ' Must precede time_max.'},
                           'time_max': {**text(TIMESTAMP, 20),
                                        'description': utc + ' Must be after time_min by at most 31 days.'},
                           'max_results': {'type': 'integer', 'minimum': 1, 'maximum': MAX_RESULTS,
                                           'description': 'Integer 1–50; floats, booleans and strings are rejected.'},
                           'page_token': text(PAGE_TOKEN, 512)}}


def matches(value, pattern, limit):
    return type(value) is str and len(value) <= limit and re.fullmatch(pattern, value) is not None


@dataclass(frozen=True)
class Selected:
    calendar_id: str
    time_min: str
    time_max: str
    max_results: int
    page_token: str | None
    operations = (OP,)


def preflight(args, granted, approved):
    if (READONLY not in granted or READONLY not in approved
            or not set(REQUIRED) <= args.keys() <= set(PARAMETERS)):
        raise Rejected()
    calendar_id, start, end, count = (args[k] for k in REQUIRED)
    token = args.get('page_token')
    if (not matches(calendar_id, CALENDAR_ID, 254) or not matches(start, TIMESTAMP, 20)
            or not matches(end, TIMESTAMP, 20) or type(count) is not int
            or not 1 <= count <= MAX_RESULTS or ('page_token' in args and not matches(token, PAGE_TOKEN, 512))):
        raise Rejected()
    try:
        duration = datetime.fromisoformat(end) - datetime.fromisoformat(start)
    except ValueError:
        raise Rejected() from None
    if not timedelta(0) < duration <= WINDOW:
        raise Rejected()
    return Selected(calendar_id, start, end, count, token)


def expected(selected):
    values = {'calendarId': selected.calendar_id, 'timeMin': selected.time_min,
              'timeMax': selected.time_max, 'maxResults': selected.max_results,
              'singleEvents': True, 'orderBy': 'startTime'}
    if selected.page_token is not None:
        values['pageToken'] = selected.page_token
    return values


def validate_call(selected, operation, kwargs, *, service, version):
    wanted = expected(selected)
    if (operation != OP or service != 'calendar' or version != 'v3' or kwargs.keys() != wanted.keys()
            or any(type(kwargs[k]) is not type(v) or kwargs[k] != v for k, v in wanted.items())):
        raise Rejected()


def validate_http(selected, operation, method, url, body):
    values = expected(selected)
    calendar_id = quote(values.pop('calendarId'), safe='')
    values.update(singleEvents='true', alt='json')
    target = f'https://www.googleapis.com/calendar/v3/calendars/{calendar_id}/events'
    if operation != OP or method != 'GET' or body is not None or type(url) is not str or len(url) > 2048:
        raise Rejected()
    path, sep, query = url.partition('?')
    if path != target or not sep or sorted(query.split('&')) != sorted(urlencode(values).split('&')):
        raise Rejected()


def validate_response(selected, result):
    if type(result) is not dict:
        raise Rejected()
    items = result.get('items', [])
    if type(items) is not list or len(items) > selected.max_results or any(type(item) is not dict for item in items):
        raise Rejected()
    if 'nextPageToken' in result and not matches(result['nextPageToken'], PAGE_TOKEN, 512):
        raise Rejected()
