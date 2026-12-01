"""Scratch-only conditional Sheets values plan; no catalogue or scope aliases."""
from dataclasses import dataclass
import json
import math
import re
from urllib.parse import quote, urlencode

from .policy_documents import need

TOOL = 'gsheets.sheets_tools.read_sheet_values'
SERVICE, VERSION, DECORATOR_SCOPE = 'sheets', 'v4', 'sheets_read'
SCOPES = frozenset({'https://www.googleapis.com/auth/spreadsheets.readonly'})
VALUES = 'sheets.spreadsheets.values.get'
DETAIL = 'sheets.spreadsheets.get'
FIELDS = ('sheets(properties(title),data(startRow,startColumn,rowData('
          'values(effectiveValue(errorValue(type,message))))))')
RAW_LIMIT = 256 * 1024  # per response, identity only
DECODED_TEXT_LIMIT = 64 * 1024  # UTF-8 text, including keys, per response
RENDERED_LIMIT = 96 * 1024  # UTF-8 tool text, not MCP envelope
MAX_ROWS, MAX_COLS, MAX_CELLS = 1000, 64, 4096
NAME_LIMIT, RANGE_LIMIT = 100, 240
ID = r'[A-Za-z0-9_-]{1,256}'
CELL = r'\$?([A-Za-z]{1,3})\$?([1-9][0-9]{0,7})'
A1 = re.compile(r"(?:(?P<bare>[A-Za-z0-9_]+)|'(?P<quoted>(?:[^']|'')+)')!"
                + rf'(?P<start>{CELL})(?::(?P<end>{CELL}))?')


def public_schema():
    return {'type': 'object', 'additionalProperties': False,
            'required': ['spreadsheet_id', 'range_name'], 'properties': {
                'spreadsheet_id': {'type': 'string', 'minLength': 1, 'maxLength': 256,
                                   'not': {'pattern': '[^A-Za-z0-9_-]'}},
                'range_name': {'type': 'string', 'maxLength': RANGE_LIMIT,
                    'description': 'Explicit Sheet!A1:B2 rectangle (quote titles with spaces). '
                    'At most 1000 rows, 64 columns and 4096 cells. Both corners required.'}}}


def _cell(label):
    letters, row = re.fullmatch(CELL, label).groups()
    col = 0
    for ch in letters.upper():
        col = 26 * col + ord(ch) - 64
    return int(row) - 1, col - 1


def _label(row, col):
    letters = ''
    while col >= 0:
        col, digit = divmod(col, 26)
        letters = chr(65 + digit) + letters
        col -= 1
    return letters + str(row + 1)


@dataclass(frozen=True)
class Rect:
    sheet: str
    row: int
    col: int
    rows: int
    cols: int

    def tight_label(self, rows, cols):
        need(0 < rows <= self.rows and 0 < cols <= self.cols, 'outside rectangle')
        title = self.sheet
        if not re.fullmatch('[A-Za-z0-9_]+', title):
            title = "'" + title.replace("'", "''") + "'"
        start = _label(self.row, self.col)
        end = _label(self.row + rows - 1, self.col + cols - 1)
        return f'{title}!{start}' + (':' + end if end != start else '')


def parse_range(text, *, require_corners=False):
    match = A1.fullmatch(text) if type(text) is str and len(text) <= RANGE_LIMIT else None
    need(match is not None, 'explicit sheet-qualified A1 required')
    end = match['end']
    need(not require_corners or end is not None, 'both corners required')
    sheet = match['bare'] or match['quoted'].replace("''", "'")
    # Upstream splits a quoted title at the first apostrophe followed by !.
    need(1 <= len(sheet) <= NAME_LIMIT and sheet.strip() and "'!" not in sheet
         and not re.search(r'[\x00-\x1f\x7f-\x9f\ud800-\udfff\u2028\u2029]', sheet),
         'unprovable sheet title')
    row, col = _cell(match['start'])
    bottom, right = _cell(end or match['start'])
    rows, cols = bottom - row + 1, right - col + 1
    need(0 < rows <= MAX_ROWS and 0 < cols <= MAX_COLS and rows * cols <= MAX_CELLS
         and bottom < 10_000_000 and right < 18_278, 'rectangle out of bounds')
    return Rect(sheet, row, col, rows, cols)


@dataclass(frozen=True)
class Selected:
    spreadsheet_id: str
    range_name: str
    rectangle: Rect
    operations = (VALUES, DETAIL)  # DETAIL is locked until validated VALUES completes.


def preflight(arguments, granted, approved):
    need(SCOPES <= set(granted) & set(approved), 'literal approved and granted readonly scope required')
    need(set(arguments) == {'spreadsheet_id', 'range_name'}, 'exact arguments required')
    sid, name = arguments['spreadsheet_id'], arguments['range_name']
    need(type(sid) is str and len(sid) <= 256 and re.fullmatch(ID, sid), 'invalid spreadsheet ID')
    return Selected(sid, name, parse_range(name, require_corners=True))


def expected(selected, operation, detail=None):
    kwargs = {'spreadsheetId': selected.spreadsheet_id}
    if operation == VALUES:
        need(detail is None, 'stale values step')
        return {**kwargs, 'range': selected.range_name}
    need(operation == DETAIL and detail is not None, 'no detail authorization')
    rect = parse_range(detail)
    original = selected.rectangle
    need((rect.sheet, rect.row, rect.col) == (original.sheet, original.row, original.col)
         and rect.rows <= original.rows and rect.cols <= original.cols, 'detail outside selection')
    return {**kwargs, 'ranges': [detail], 'includeGridData': True, 'fields': FIELDS}


def validate_call(selected, operation, kwargs, *, service, version, detail):
    target = expected(selected, operation, detail)
    need((service, version) == (SERVICE, VERSION) and kwargs.keys() == target.keys()
         and all(type(kwargs[k]) is type(v) and kwargs[k] == v for k, v in target.items())
         and ('ranges' not in kwargs or type(kwargs['ranges'][0]) is str), 'discovery call mismatch')


def validate_http(selected, operation, method, url, body, *, detail):
    target = expected(selected, operation, detail)
    endpoint = f'https://sheets.googleapis.com/v4/spreadsheets/{selected.spreadsheet_id}'
    if operation == VALUES:
        endpoint += '/values/' + quote(target['range'], safe='')
        queries = {'alt=json'}
    else:
        # Discovery preserves caller query order; exact parameter encoding and
        # exact set prevent aliases, duplicates, and additional options.
        queries = set(urlencode({'ranges': detail, 'includeGridData': 'true',
                                 'fields': FIELDS, 'alt': 'json'}).split('&'))
    need(method == 'GET' and body is None and type(url) is str and len(url) <= 4096,
         'bodyless GET required')
    base, _, query = url.partition('?')
    parts = query.split('&')
    need(base == endpoint and len(parts) == len(queries) and set(parts) == queries,
         'unexpected wire URL')


def _object(value, required=(), optional=()):
    need(type(value) is dict and set(required) <= value.keys() <= set(required) | set(optional),
         'unexpected object shape')
    return value


def _list(value, bound):
    need(type(value) is list and len(value) <= bound, 'unexpected array shape')
    return value


def check_json(raw):
    """Reject JSON ambiguity before handing the same UTF-8 bytes to discovery."""
    def unique(pairs):
        obj = dict(pairs)
        need(len(obj) == len(pairs), 'duplicate JSON key')
        return obj

    def nonfinite(_):
        need(False, 'nonfinite JSON')

    obj = json.loads(raw.decode('utf-8'), object_pairs_hook=unique, parse_constant=nonfinite)
    # Count UTF-8 decoded strings and keys globally; cap depth/objects before
    # accepting discovery's decoded shape. Reject lone JSON surrogate escapes.
    pending = [(obj, 0)]
    size = nodes = 0
    while pending:
        item, depth = pending.pop()
        nodes += 1
        need(depth <= 16 and nodes <= 32768, 'decoded structure limit')
        if type(item) is str:
            size += len(item.encode('utf-8'))
            need(size <= DECODED_TEXT_LIMIT, 'decoded text limit')
        elif type(item) is dict:
            for key, value in item.items():
                pending.extend(((key, depth + 1), (value, depth + 1)))
        elif type(item) is list:
            pending.extend((value, depth + 1) for value in item)
        elif type(item) is int:
            need(item.bit_length() <= 1023, 'numeric limit')
        elif type(item) is float:
            need(math.isfinite(item), 'numeric limit')


def validate_values(selected, result):
    _object(result, ('range', 'majorDimension'), ('values',))
    rect = selected.rectangle
    need(parse_range(result['range']) == rect and result['majorDimension'] == 'ROWS',
         'unproven response range or orientation')
    rows = _list(result.get('values', []), rect.rows)
    width, has_error = 0, False
    for row in rows:
        _list(row, rect.cols)
        width = max(width, len(row))
        for cell in row:
            need(type(cell) in (str, bool, int, float, type(None)), 'unexpected cell shape')
            if type(cell) is str:
                # Match the pinned upstream detector, including literal error-looking text.
                token = cell.strip().upper()
                has_error |= token.startswith('#') and (token == '#N/A' or token.endswith(('!', '?')))
    return rect.tight_label(len(rows), width) if has_error else None


def validate_detail(detail, result):
    rect = parse_range(detail)
    sheets = _list(_object(result, ('sheets',))['sheets'], 1)
    need(len(sheets) == 1, 'missing sheet identity')
    sheet = _object(sheets[0], ('properties',), ('data',))
    need(_object(sheet['properties'], ('title',))['title'] == rect.sheet, 'wrong detail sheet')
    for grid in _list(sheet.get('data', []), 1):
        _object(grid, (), ('startRow', 'startColumn', 'rowData'))
        for key, expected in (('startRow', rect.row), ('startColumn', rect.col)):
            offset = grid.get(key, 0)
            need(type(offset) is int and offset == expected, 'unproven detail offset')
        for row in _list(grid.get('rowData', []), rect.rows):
            for cell in _list(_object(row, (), ('values',)).get('values', []), rect.cols):
                _object(cell, (), ('effectiveValue',))
                effective = _object(cell.get('effectiveValue', {}), (), ('errorValue',))
                error = _object(effective.get('errorValue', {}), (), ('type', 'message'))
                need(all(type(v) is str for v in error.values()), 'unexpected diagnostic shape')


def validate_rendered(result):
    need(type(result) is str and len(result.encode('utf-8')) <= RENDERED_LIMIT, 'rendered text limit')
