"""Opt-in first-page Tasks read. A returned token is data, never authority."""
from dataclasses import dataclass
import re
from urllib.parse import urlencode

from .policy_tasks_calendar import GET_TASK_SCOPE as READONLY, Rejected, _GET_TASK_ID

TOOL = 'gtasks.tasks_tools.list_tasks'
OP = 'tasks.tasks.list'
PARAMETERS = ('task_list_id', 'max_results')
RAW_LIMIT = 256 * 1024
RENDERED_LIMIT = 32 * 1024
MAX_RESULTS = 20
MAX_DEPTH = 8
TOKEN_LIMIT = 512


def schema():
    return {'type': 'object', 'required': list(PARAMETERS), 'additionalProperties': False,
            'properties': {
                'task_list_id': {'type': 'string', 'pattern': '^' + _GET_TASK_ID + r'(?![\s\S])'},
                'max_results': {'type': 'integer', 'minimum': 1, 'maximum': MAX_RESULTS},
            }}


def _id(value):
    return type(value) is str and len(value) <= 256 and re.fullmatch(_GET_TASK_ID, value) is not None


@dataclass(frozen=True)
class Selected:
    task_list_id: str
    max_results: int
    operations = (OP,)


def preflight(args, granted, approved):
    if READONLY not in granted or READONLY not in approved or args.keys() != set(PARAMETERS):
        raise Rejected()
    task_list_id, count = (args[k] for k in PARAMETERS)
    if not _id(task_list_id) or type(count) is not int or not 1 <= count <= MAX_RESULTS:
        raise Rejected()
    return Selected(task_list_id, count)


def expected(selected):
    return {'tasklist': selected.task_list_id, 'maxResults': selected.max_results,
            'showCompleted': True, 'showDeleted': False, 'showHidden': False,
            'showAssigned': False}


def validate_call(selected, operation, kwargs, *, service, version):
    wanted = expected(selected)
    if (operation != OP or service != 'tasks' or version != 'v1' or kwargs.keys() != wanted.keys()
            or any(type(kwargs[k]) is not type(v) or kwargs[k] != v for k, v in wanted.items())):
        raise Rejected()


def validate_http(selected, operation, method, url, body):
    values = expected(selected)
    task_list_id = values.pop('tasklist')
    values = {k: str(v).lower() for k, v in values.items()}
    values['alt'] = 'json'
    target = f'https://tasks.googleapis.com/tasks/v1/lists/{task_list_id}/tasks'
    if operation != OP or method != 'GET' or body is not None or type(url) is not str or len(url) > 1024:
        raise Rejected()
    path, sep, query = url.partition('?')
    if not sep or path != target or sorted(query.split('&')) != sorted(urlencode(values).split('&')):
        raise Rejected()


# Only fields used by the pinned hierarchy builder/serializer need semantic
# checks. Other fields (including links) are ignored and bounded by RAW_LIMIT.
_TEXT_LIMITS = {'title': 1024, 'notes': 8192, 'status': 32, 'due': 64,
                'updated': 64, 'completed': 64}


def validate_response(selected, result):
    if type(result) is not dict:
        raise Rejected()
    if 'nextPageToken' in result:
        token = result['nextPageToken']
        if (type(token) is not str or not 1 <= len(token) <= TOKEN_LIMIT
                or re.fullmatch(r'[!-~]+', token) is None):
            raise Rejected()
    items = result.get('items', [])
    if type(items) is not list or len(items) > selected.max_results:
        raise Rejected()
    parents = {}
    for item in items:
        if type(item) is not dict or not _id(item.get('id')) or item['id'] in parents:
            raise Rejected()
        if 'parent' in item and not _id(item['parent']):
            raise Rejected()
        parents[item['id']] = item.get('parent')
        if 'position' in item:
            position = item['position']
            if (type(position) is not str or not 1 <= len(position) <= 64
                    or re.fullmatch(r'[0-9]+', position) is None):
                raise Rejected()
        for key, limit in _TEXT_LIMITS.items():
            if key in item:
                value = item[key]
                if (type(value) is not str or len(value) > limit or
                        any((ord(c) < 32 and not (key == 'notes' and c in '\t\r\n'))
                            or 127 <= ord(c) <= 159 or 0xD800 <= ord(c) <= 0xDFFF for c in value)):
                    raise Rejected()
    # A missing parent on this page is supported by the pinned placeholder
    # renderer. Count that final placeholder edge toward the depth bound.
    for task_id in parents:
        seen = {task_id}
        parent = parents[task_id]
        while parent is not None:
            if parent in seen or len(seen) > MAX_DEPTH:
                raise Rejected()
            seen.add(parent)
            parent = parents.get(parent)
    return result
