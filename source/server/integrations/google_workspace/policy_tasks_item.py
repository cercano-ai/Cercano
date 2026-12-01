"""Opt-in Tasks item insert: a single explicit list and a plain title."""
from dataclasses import dataclass
import re
import unicodedata

from .policy_tasks_calendar import Rejected, _GET_TASK_ID

TOOL = 'gtasks.tasks_tools.manage_task'
OP = 'tasks.tasks.insert'
SCOPE = 'https://www.googleapis.com/auth/tasks'
PARAMETERS = ('action', 'task_list_id', 'title')
TITLE_LIMIT = 1024
BODY_LIMIT = 12 * TITLE_LIMIT + 32  # Worst case: escaped supplementary characters.
RAW_LIMIT = 32 * 1024
ORIGIN = 'https://tasks.googleapis.com'
UNCERTAIN = 'Task creation could not be confirmed. Check the selected list before trying again.'


def schema():
    return {'type': 'object', 'required': list(PARAMETERS), 'additionalProperties': False,
            'properties': {
                'action': {'type': 'string', 'const': 'create'},
                'task_list_id': {'type': 'string', 'pattern': '^' + _GET_TASK_ID + r'(?![\s\S])'},
                'title': {'type': 'string', 'minLength': 1, 'maxLength': TITLE_LIMIT,
                          'description': 'Nonblank single-line plain text; no controls, format '
                                         'characters, surrogates, or Unicode line separators.'},
            }}


def _id(value):
    return type(value) is str and len(value) <= 256 and re.fullmatch(_GET_TASK_ID, value) is not None


def _plain(value, limit):
    return (type(value) is str and 1 <= len(value) <= limit and bool(value.strip())
            and all(unicodedata.category(c) not in ('Cc', 'Cf', 'Cs', 'Zl', 'Zp') for c in value))


@dataclass(frozen=True)
class Selected:
    task_list_id: str
    title: str
    operations = (OP,)


def preflight(args, granted, approved):
    if (SCOPE not in granted or SCOPE not in approved or args.keys() != set(PARAMETERS)
            or type(args['action']) is not str or args['action'] != 'create'
            or not _id(args['task_list_id']) or not _plain(args['title'], TITLE_LIMIT)):
        raise Rejected()
    return Selected(args['task_list_id'], args['title'])


def expected(selected, operation):
    if operation != OP:
        raise Rejected()
    return {'tasklist': selected.task_list_id, 'body': {'title': selected.title}}


def validate_call(selected, operation, kwargs, *, service, version):
    if service != 'tasks' or version != 'v1' or kwargs != expected(selected, operation):
        raise Rejected()


def target(selected):
    return f'/tasks/v1/lists/{selected.task_list_id}/tasks?alt=json'


def validate_http(selected, operation, method, url, body):
    if (method != 'POST' or url != ORIGIN + target(selected)
            or type(body) is not dict or body != expected(selected, operation)['body']):
        raise Rejected()


def response_for_renderer(selected, result):
    # Do not reflect other server-controlled fields, including links or notes.
    if type(result) is not dict or result.get('title') != selected.title or not _id(result.get('id')):
        raise Rejected()
    rendered = {'id': result['id'], 'title': selected.title}
    for key, limit in (('status', 32), ('updated', 64)):
        if key in result:
            if not _plain(result[key], limit):
                raise Rejected()
            rendered[key] = result[key]
    return rendered
