"""Finite metadata-only plan audited at pin 6df4ad5a9fd1209f1e946c12cdffa64226b5f694.

Source: gdrive/drive_helpers.py:493-542 and drive_tools.py:1975-2407.
No shortcut resolution, media, parent, sharing, or generic operation authority.
"""
from dataclasses import dataclass
import json
from urllib.parse import parse_qsl, urlsplit
from . import policy_single_operation as single

Rejected = single.Rejected
need = single.need
TOOL = 'gdrive.drive_tools.update_drive_file'
SCOPES = frozenset({'https://www.googleapis.com/auth/drive.file'})
OPERATIONS = ('drive.files.get', 'drive.files.update')
CURRENT_FIELDS = ('name, description, mimeType, parents, starred, trashed, webViewLink, '
                  'writersCanShare, copyRequiresWriterPermission, properties')
GET_FIELDS = 'id, mimeType, parents, shortcutDetails(targetId, targetMimeType), ' + CURRENT_FIELDS
PATCH_FIELDS = 'id, ' + CURRENT_FIELDS
SCHEMA = single.obj({'file_id': single.ID,
    'name': single.nullable({'type': 'string', 'maxLength': 32768}),
    'description': single.nullable({'type': 'string', 'maxLength': 32768})}, ('file_id',))
SCHEMA['anyOf'] = [{'required': [k], 'properties': {k: {'type': 'string'}}}
                   for k in ('name', 'description')]

@dataclass(frozen=True)
class Selected:
    arguments_json: str

    @property
    def operations(self):
        return OPERATIONS


def preflight(arguments, granted, approved):
    need(SCOPES <= set(granted) and SCOPES <= set(approved), 'literal drive.file required')
    # The simple evaluator's anyOf is for nullable leaves, not object conjunctions.
    single._schema_check(arguments, {k: v for k, v in SCHEMA.items() if k != 'anyOf'})
    updates = tuple(arguments[k] for k in ('name', 'description') if arguments.get(k) is not None)
    need(bool(updates), 'metadata required')
    # JSON escaping would otherwise let an unpaired surrogate through preflight
    # and into the PATCH. Reject non-Unicode scalar text before even the GET.
    for value in updates:
        try:
            value.encode('utf-8', errors='strict')
        except UnicodeError:
            raise Rejected('invalid UTF-8 metadata') from None
    encoded = json.dumps(arguments, ensure_ascii=True, sort_keys=True)
    need(len(encoded) <= single.JSON_LIMIT, 'aggregate limit')
    return Selected(encoded)


def expected(selected, operation):
    need(type(selected) is Selected and operation in OPERATIONS, 'operation')
    args = json.loads(selected.arguments_json)
    result = {'fileId': args['file_id'], 'supportsAllDrives': True,
              'fields': GET_FIELDS if operation == OPERATIONS[0] else PATCH_FIELDS}
    if operation == OPERATIONS[1]:
        result['body'] = {k: args[k] for k in ('name', 'description') if args.get(k) is not None}
    return result


def validate_call(selected, operation, kwargs, *, service, version):
    need(service == 'drive' and version == 'v3', 'service')
    need(json.dumps(kwargs, sort_keys=True) == json.dumps(expected(selected, operation), sort_keys=True), 'exact call')


def validate_http(selected, operation, method, url, body):
    call = expected(selected, operation)
    need(method == ('GET' if operation == OPERATIONS[0] else 'PATCH'), 'method')
    base = 'https://www.googleapis.com/drive/v3/files/' + call['fileId']
    need(type(url) is str and url.split('?', 1)[0] == base and '#' not in url, 'endpoint')
    try:
        pairs = parse_qsl(urlsplit(url).query, keep_blank_values=True, strict_parsing=True)
    except ValueError:
        raise Rejected('query') from None
    need(len(pairs) == 3 and dict(pairs) == {
        'supportsAllDrives': 'true', 'fields': call['fields'], 'alt': 'json'}, 'exact query')
    need(body == call.get('body'), 'exact body')


def validate_response(operation, result):
    need(type(result) is dict, 'parsed object required')
    if operation == OPERATIONS[0]:
        # name is eagerly evaluated by updated_file.get(..., current_file['name']).
        # mimeType is needed to classify the supplied resource before mutation.
        need(type(result.get('name')) is str and type(result.get('mimeType')) is str
             and bool(result['mimeType']), 'required metadata')
