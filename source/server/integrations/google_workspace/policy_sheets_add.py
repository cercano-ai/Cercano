"""Inactive add-only policy: no client, registration, credentials or I/O.

Upstream pin 6df4ad5a9fd1209f1e946c12cdffa64226b5f694,
gsheets/sheets_tools.py:1628-1736. Only the final addSheet branch is admitted;
the host owns identity, one-shot execution, request provenance and transport.
"""
from dataclasses import dataclass
import json
import re

from .policy_documents import PIN, Rejected, canonical, need

TOOL = 'gsheets.sheets_tools.create_sheet'
SERVICE = 'sheets'
VERSION = 'v4'
DECORATOR_SCOPE = 'sheets_write'
SCOPES = frozenset({'https://www.googleapis.com/auth/spreadsheets'})
BRANCH = 'add-only'
OPERATION = 'sheets.spreadsheets.batchUpdate'
OPERATIONS = (OPERATION,)
SHEET_NAME_LIMIT = 100  # Policy bound in Unicode code points; never truncate or strip.
_ID_MAX_LENGTH = 256
_ID_CHARS = 'A-Za-z0-9_-'
_ID_PATTERN = rf'[{_ID_CHARS}]{{1,{_ID_MAX_LENGTH}}}'
_NAME_CONTROLS = r'\x00-\x1f\x7f-\x9f'
_NAME_PATTERN = rf'[^{_NAME_CONTROLS}]+'
# Python str.strip() whitespace, explicit because regex dialects disagree on \s.
_PYTHON_WHITESPACE = (r'\x09-\x0d\x1c-\x20\x85\xa0\u1680\u2000-\u200a'
                      r'\u2028\u2029\u202f\u205f\u3000')
_REQUIRED = ('spreadsheet_id', 'sheet_name')


def public_schema():
    """Return a fresh schema for just the two public arguments."""
    # JSON Schema patterns search rather than full-match. Reject any forbidden
    # character directly, so terminal line breaks cannot slip past an end anchor.
    return {
        'type': 'object',
        'properties': {
            'spreadsheet_id': {'type': 'string', 'minLength': 1, 'maxLength': _ID_MAX_LENGTH,
                               'not': {'pattern': rf'[^{_ID_CHARS}]'}},
            'sheet_name': {'type': 'string', 'minLength': 1, 'maxLength': SHEET_NAME_LIMIT,
                           'not': {'pattern': rf'[{_NAME_CONTROLS}\ud800-\udfff]'},
                           'pattern': rf'[^{_PYTHON_WHITESPACE}]',
                           'description': 'Explicit nonblank title; valid Unicode, preserved verbatim.'},
        },
        'required': list(_REQUIRED),
        'additionalProperties': False,
    }


@dataclass(frozen=True)
class Selected:
    arguments_json: str

    @property
    def operations(self):
        return OPERATIONS


def preflight(arguments, granted, approved):
    """Select before constructing a service; scope inputs are trusted host data."""
    need(SCOPES <= (set(granted) & set(approved)), 'literal approved spreadsheets scope required')
    need(type(arguments) is dict and len(arguments) == len(_REQUIRED)
         and all(type(k) is str for k in arguments) and set(arguments) == set(_REQUIRED),
         'only spreadsheet_id and sheet_name are required and allowed')
    spreadsheet_id, name = (arguments[k] for k in _REQUIRED)
    need(type(spreadsheet_id) is str and re.fullmatch(_ID_PATTERN, spreadsheet_id) is not None,
         'unsafe spreadsheet_id')
    need(type(name) is str and 1 <= len(name) <= SHEET_NAME_LIMIT and name.strip()
         and re.fullmatch(_NAME_PATTERN, name) is not None, 'invalid sheet_name')
    try:
        name.encode('utf-8', errors='strict')
    except UnicodeError:
        raise Rejected('invalid UTF-8 sheet_name') from None
    return Selected(canonical(arguments))


def expected(selected, operation):
    """Fresh discovery kwargs derived from the immutable selection."""
    need(type(selected) is Selected and operation == OPERATION, 'operation mismatch')
    args = json.loads(selected.arguments_json)
    return {'spreadsheetId': args['spreadsheet_id'],
            'body': {'requests': [{'addSheet': {'properties': {'title': args['sheet_name']}}}]}}


def _exact(value, target):
    """Compare the fixed JSON tree, order-independent for objects, no coercion."""
    if type(value) is not type(target):
        return False
    if type(target) is dict:
        return (len(value) == len(target) and all(type(k) is str for k in value)
                and value.keys() == target.keys()
                and all(_exact(value[k], v) for k, v in target.items()))
    if type(target) is list:
        return len(value) == len(target) and all(_exact(a, b) for a, b in zip(value, target))
    return value == target


def validate_call(selected, operation, kwargs, *, service, version):
    """Check discovery kwargs before request construction (no alt/common args)."""
    need((service, version) == (SERVICE, VERSION), 'service/version mismatch')
    need(_exact(kwargs, expected(selected, operation)), 'exact add-only discovery kwargs required')
    return True


def validate_http(selected, operation, method, url, body=None):
    """Check discovery's wire endpoint and parsed JSON; host rejects duplicate JSON keys."""
    call = expected(selected, operation)
    endpoint = f"https://sheets.googleapis.com/v4/spreadsheets/{call['spreadsheetId']}:batchUpdate"
    need(method == 'POST', 'method mismatch')
    # Discovery appends alt=json on the wire only. No other query, target or URL form.
    need(type(url) is str and url == endpoint + '?alt=json', 'endpoint/query mismatch')
    need(_exact(body, call['body']), 'exact add-only body required')
    return True
