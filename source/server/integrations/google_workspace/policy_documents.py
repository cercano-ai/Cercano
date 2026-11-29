"""Inactive source-bound JSON policy. No client, registration, credentials or I/O.

Evidence: upstream pin 6df4ad5a9fd1209f1e946c12cdffa64226b5f694.
U = scratch/google-upstream-runtime/upstream. Candidate catalogs are evidence,
not authorization. See scratch/google-documents-policy.md for the host contract.
"""
from dataclasses import dataclass, replace
from types import MappingProxyType
import json
import math
import re
from urllib.parse import quote

PIN = '6df4ad5a9fd1209f1e946c12cdffa64226b5f694'
SCOPE = 'https://www.googleapis.com/auth/'


class Rejected(ValueError):
    pass


class Deferred(Rejected):
    """Unsupported branch: reject before executing the upstream callable."""


def need(ok, reason='invalid argument or request'):
    if not ok:
        raise Rejected(reason)


def text(v, empty=False):
    need(type(v) is str and len(v) <= 32768 and (empty or bool(v)))
    need(not any(ord(c) < 32 and c not in '\n\r\t' for c in v))
    return v


def ident(v):
    need(type(v) is str and re.fullmatch(r'[A-Za-z0-9_-]{1,256}', v) is not None,
         'unsafe identifier')
    return v


def canonical(v):
    count = [0]
    def check(x, depth=0):
        count[0] += 1
        need(depth <= 32 and count[0] <= 50000, 'JSON nesting/size limit')
        if x is None or type(x) in (str, bool, int):
            return
        if type(x) is float:
            need(math.isfinite(x)); return
        need(type(x) in (dict, list), 'pure JSON required')
        if type(x) is dict:
            need(all(type(k) is str for k in x))
            x = x.values()
        for item in x:
            check(item, depth+1)
    check(v)
    result = json.dumps(v, sort_keys=True, separators=(',', ':'), allow_nan=False)
    need(len(result) <= 262144, 'JSON too large')
    return result


@dataclass(frozen=True)
class Binding:
    name: str
    service: str
    version: str
    scopes: tuple


@dataclass(frozen=True)
class Call:
    source: str
    binding: str
    method: str
    origin: str
    path: str
    query_json: str
    body_json: str


@dataclass(frozen=True)
class Selected:
    tool: str
    arguments_json: str
    bindings: tuple
    calls: tuple
    # Response-dependent folder resolver; host must retain current immutable state.
    phase: str = ''
    hops: tuple = ()
    created_id: str = ''
    dependencies: tuple = ()
    folder: str = ''

    def scopes_satisfied(self, granted, approved):
        available = set(granted) & set(approved)
        return all(set(b.scopes) <= available for b in self.bindings)


def call(app, method, path, query=None, body=None, source=''):
    origin = 'https://www.googleapis.com' if app == 'drive' else 'https://' + app + '.googleapis.com'
    return Call(source, 'service', method, origin, path,
                canonical(query or {}), canonical(body))


# Exact identities and public signatures; identity/service parameters are private.
# U/{app}/{app}_tools.py: search 173, folder 997, update 1976; Docs 572,1065,1763;
# Sheets 155,393,1556; Slides 46,91,174. All other tools fail closed.
TOOLS = MappingProxyType({
 'gdrive.drive_tools.search_drive_files': ('drive', 'drive.readonly', ('query',), {'page_size':10,'page_token':None,'drive_id':None,'include_items_from_all_drives':True,'corpora':None,'file_type':None,'detailed':True,'order_by':None,'include_trashed':False}),
 'gdrive.drive_tools.create_drive_folder': ('drive','drive.file',('folder_name',),{'parent_folder_id':'root'}),
 'gdrive.drive_tools.update_drive_file': ('drive','drive.file',('file_id',),{'name':None,'description':None,'starred':None,'trashed':None}),
 'gdocs.docs_tools.create_doc': ('docs','documents',('title',),{'content':'','folder_id':'root'}),
 'gdocs.docs_tools.find_and_replace_doc': ('docs','documents',('document_id','find_text','replace_text'),{'match_case':False,'tab_id':None,'write_mode':'EDIT'}),
 'gdocs.docs_tools.inspect_doc_structure': ('docs','documents.readonly',('document_id',),{'detailed':False,'tab_id':None,'preview_chars':100}),
 'gsheets.sheets_tools.read_sheet_values': ('sheets','spreadsheets.readonly',('spreadsheet_id',),{'range_name':'A1:Z1000','include_hyperlinks':False,'include_notes':False,'include_formulas':False,'include_smart_chips':False,'include_validation':False}),
 'gsheets.sheets_tools.get_spreadsheet_info': ('sheets','spreadsheets.readonly',('spreadsheet_id',),{}),
 'gsheets.sheets_tools.create_spreadsheet': ('sheets','spreadsheets',('title',),{'sheet_names':None,'folder_id':'root'}),
 'gsheets.sheets_tools.modify_sheet_values': ('sheets','spreadsheets',('spreadsheet_id','range_name'),{'values':None,'value_input_option':'USER_ENTERED','clear_values':False,'chips':None,'chip_type':None,'source_range':None,'paste_type':'PASTE_NORMAL','file_path':None}),
 'gslides.slides_tools.create_presentation': ('slides','presentations',(),{'title':'Untitled Presentation'}),
 'gslides.slides_tools.get_presentation': ('slides','presentations.readonly',('presentation_id',),{'action':'deck','page_id':None,'targets':None,'raw':False,'offset':0,'after':None}),
 'gslides.slides_tools.batch_update_presentation': ('slides','presentations',('presentation_id','requests'),{}),
})
# Freeze nested defaults as well.
TOOLS = MappingProxyType({k:(a,s,r,MappingProxyType(d)) for k,(a,s,r,d) in TOOLS.items()})
BASE_FIELDS = 'id, mimeType, parents, shortcutDetails(targetId, targetMimeType)'
CURRENT_FIELDS = 'name, description, mimeType, parents, starred, trashed, webViewLink, writersCanShare, copyRequiresWriterPermission, properties'
UPDATE_FIELDS = 'id, ' + CURRENT_FIELDS
STRUCTURE_FIELDS = ('title,tabs(tabProperties,childTabs,documentTab(documentStyle,namedRanges,headers,footers,body(content(startIndex,endIndex,paragraph(elements(startIndex,endIndex,textRun/content),paragraphStyle,bullet,positionedObjectIds,suggestedPositionedObjectIds),table(tableRows/tableCells(startIndex,endIndex,content),tableStyle),sectionBreak/sectionStyle,tableOfContents))))')
INFO_FIELDS = 'spreadsheetId,properties(title,locale),sheets(properties(title,sheetId,gridProperties(rowCount,columnCount)),conditionalFormats)'

PAGE_ID_FIELDS = 'slides(objectId,slideProperties(notesPage(objectId,notesProperties(speakerNotesObjectId)))),masters(objectId),layouts(objectId),notesMaster(objectId)'
LAYOUTS_FIELDS = 'slides(objectId,slideProperties(layoutObjectId,masterObjectId)),layouts(objectId,layoutProperties,pageElements(objectId,shape(placeholder))),masters(objectId,masterProperties)'
PAGE_CONTEXT_FIELDS = 'layouts(objectId,pageElements(objectId,shape(placeholder))),masters(objectId,pageElements(objectId,shape(placeholder)))'

def preflight(tool, arguments):
    """Pure pre-effect selection. Unknown/unsupported fields are never discarded."""
    if type(tool) is not str or tool not in TOOLS:
        raise Deferred('tool not audited')
    canonical(arguments)
    need(type(arguments) is dict)
    app, scope, required, defaults = TOOLS[tool]
    if set(arguments) - set(required) - set(defaults):
        raise Deferred('unproved argument, service or identity injection')
    need(set(required) <= set(arguments), 'missing argument')
    a = dict(defaults); a.update(arguments)
    for k in ('file_id','document_id','spreadsheet_id','presentation_id','parent_folder_id'):
        if k in a:
            ident(a[k])
    for k in ('title','folder_name','find_text'):
        if k in a:
            text(a[k])
    for k in ('detailed','include_notes','include_hyperlinks','include_formulas','include_smart_chips','include_validation','match_case','clear_values','include_items_from_all_drives','include_trashed'):
        if k in a:
            need(type(a[k]) is bool)
    for k in ('tab_id','page_id'):
        if a.get(k) is not None:
            ident(a[k])
    name = tool.rsplit('.',1)[1]
    calls = []
    phase = ''
    def add(method,path,q=None,b=None,ref=''):
        calls.append(call(app,method,path,q,b,ref))
    if name in ('create_doc','create_spreadsheet'):
        need(a['folder_id'] is None or type(a['folder_id']) is str)
        if a['folder_id'] not in ('root', '', None):
            ident(a['folder_id'])
        if name == 'create_doc':
            text(a['content'], True)
            add('POST','/v1/documents',b={'title':a['title']},ref='gdocs/docs_tools.py:608')
            phase = 'doc-created' if a['content'] else ''
        else:
            body = {'properties':{'title':a['title']}}
            if a['sheet_names'] is not None:
                need(type(a['sheet_names']) is list and 1 <= len(a['sheet_names']) <= 100)
                for v in a['sheet_names']: text(v)
                need(len(set(a['sheet_names'])) == len(a['sheet_names']))
                body['sheets'] = [{'properties':{'title':v}} for v in a['sheet_names']]
            add('POST','/v4/spreadsheets',q={'fields':'spreadsheetId,spreadsheetUrl,properties(title,locale)'},b=body,ref='gsheets/sheets_tools.py:1593')
    elif name == 'create_presentation':
        add('POST','/v1/presentations',b={'title':a['title']},ref='gslides/slides_tools.py:70')
    elif name == 'get_presentation':
        need(a['action'] in ('deck','layouts','page','markup'))
        need(type(a['raw']) is bool and type(a['offset']) is int and 0 <= a['offset'] <= 100000)
        if a['targets'] is not None or a['after'] is not None:
            raise Deferred('target filtering and layout cursor deferred')
        path = '/v1/presentations/' + a['presentation_id']
        if a['action'] in ('deck','layouts'):
            need(a['page_id'] is None and not a['raw'])
            need(a['action'] == 'deck' or a['offset'] == 0)
            add('GET',path, None if a['action']=='deck' else {'fields':LAYOUTS_FIELDS},ref='gslides/slides_helpers.py:345' if a['action']=='deck' else 'gslides/slides_helpers.py:351')
        else:
            ident(a['page_id']); need(a['offset']==0)
            need(a['action']=='markup' or not a['raw'])
            add('GET',path+'/pages/'+a['page_id'],ref='gslides/slides_helpers.py:372')
            if a['action']=='page':
                add('GET',path,{'fields':PAGE_CONTEXT_FIELDS},ref='gslides/slides_helpers.py:377')
            elif not a['raw']:
                add('GET',path,{'fields':'pageSize'},ref='gslides/slides_helpers.py:389')
    elif name == 'inspect_doc_structure':
        need(a['preview_chars'] is None or (type(a['preview_chars']) is int and 0 <= a['preview_chars'] <= 32768))
        add('GET','/v1/documents/'+a['document_id'],{'includeTabsContent':True,'fields':STRUCTURE_FIELDS},ref='gdocs/docs_tools.py:1852')
    elif name == 'find_and_replace_doc':
        if a['write_mode'] != 'EDIT':
            raise Deferred('suggestion/tab edit not audited')
        text(a['replace_text'],True)
        action = {'containsText':{'text':a['find_text'],'matchCase':a['match_case']},'replaceText':a['replace_text']}
        if a['tab_id'] is not None: action['tabsCriteria'] = {'tabIds':[a['tab_id']]}
        add('POST','/v1/documents/'+a['document_id']+':batchUpdate',b={'requests':[{'replaceAllText':action}]},ref='gdocs/docs_tools.py:1113;docs_helpers.py:1051')
    elif name == 'get_spreadsheet_info':
        add('GET','/v4/spreadsheets/'+a['spreadsheet_id'],{'fields':INFO_FIELDS},ref='gsheets/sheets_tools.py:174')
    elif name == 'read_sheet_values':
        if any(a[k] for k in ('include_hyperlinks','include_notes','include_formulas','include_smart_chips','include_validation')):
            raise Deferred('metadata/formula read helpers deferred')
        match = a1(a['range_name'])
        start = int(match['row'])
        end = int(match['endrow'] or start)
        need(start <= end and end-start < 1000, 'only bounded unchanged read ranges audited')
        add('GET','/v4/spreadsheets/'+a['spreadsheet_id']+'/values/'+quote(a['range_name'],safe=''),ref='gsheets/sheets_tools.py:300')
    elif name == 'modify_sheet_values':
        if a['chips'] is not None or a['source_range'] is not None or a['file_path'] is not None or a['chip_type'] is not None or a['paste_type'] != 'PASTE_NORMAL':
            raise Deferred('only explicit RAW value update audited; no formulas/chips/copy/clear')
        need(type(a['range_name']) is str and re.fullmatch(r"(?:[A-Za-z_][A-Za-z0-9_ ]*!|\'[A-Za-z0-9_ ]+\'!)?[A-Z]{1,3}[1-9][0-9]{0,6}(?::[A-Z]{1,3}[1-9][0-9]{0,6})?",a['range_name']) is not None)
        if a['clear_values']:
            need(a['values'] is None and a['value_input_option']=='USER_ENTERED', 'ignored clear arguments')
            add('POST','/v4/spreadsheets/'+a['spreadsheet_id']+'/values/'+quote(a['range_name'],safe='')+':clear',ref='gsheets/sheets_tools.py:528')
            return finish(tool,a,app,scope,calls,phase)
        need(a['value_input_option']=='RAW','formula-capable input deferred')
        rows = a['values']
        need(type(rows) is list and 1 <= len(rows) <= 1000)
        for row in rows:
            need(type(row) is list and 1 <= len(row) <= 1000)
            for v in row:
                need(type(v) in (str,int,float,bool))
                if type(v) is str: text(v,True)
        phase = 'sheet-written'
        add('PUT','/v4/spreadsheets/'+a['spreadsheet_id']+'/values/'+quote(a['range_name'],safe=''),{'valueInputOption':'RAW','includeValuesInResponse':True,'responseValueRenderOption':'FORMATTED_VALUE'}, {'values':rows},'gsheets/sheets_tools.py:535')
    elif name == 'batch_update_presentation':
        requests = a['requests']
        need(type(requests) is list and 1 <= len(requests) <= 100)
        for r in requests:
            if type(r) is not dict or set(r) != {'insertText'}:
                raise Deferred('only Slides insertText audited; arbitrary batch action denied')
            v = r['insertText']
            need(type(v) is dict and set(v) == {'objectId','insertionIndex','text'})
            ident(v['objectId']); text(v['text'])
            need(type(v['insertionIndex']) is int and 0 <= v['insertionIndex'] <= 1000000)
        add('GET','/v1/presentations/'+a['presentation_id'],{'fields':PAGE_ID_FIELDS},ref='gslides/slides_helpers.py:187')
        phase = 'slides-targets'
        add('POST','/v1/presentations/'+a['presentation_id']+':batchUpdate',b={'requests':requests},ref='gslides/slides_tools.py:221')
    elif name == 'create_drive_folder':
        add('GET','/drive/v3/files/'+a['parent_folder_id'],{'fields':BASE_FIELDS,'supportsAllDrives':True},ref='gdrive/drive_helpers.py:523')
        phase = 'folder-resolve'
    elif name == 'update_drive_file':
        body = {}
        for k in ('name','description'):
            if a[k] is not None: body[k] = text(a[k], k=='description')
        for k in ('starred','trashed'):
            if a[k] is not None:
                need(type(a[k]) is bool); body[k] = a[k]
        need(bool(body),'empty update')
        add('GET','/drive/v3/files/'+a['file_id'],{'fields':BASE_FIELDS+', '+CURRENT_FIELDS,'supportsAllDrives':True},ref='gdrive/drive_helpers.py:523 (follow_shortcuts=False)')
        add('PATCH','/drive/v3/files/'+a['file_id'],{'fields':UPDATE_FIELDS,'supportsAllDrives':True},body,'gdrive/drive_tools.py:2315')
    elif name == 'search_drive_files':
        need(type(a['query']) is str and not re.search(r'\bcontains\b|\bin\s+parents\b', a['query'], re.I) and re.fullmatch(r'[A-Za-z0-9 _-]{1,256}', a['query']) is not None,'only plain search words audited')
        if any(a[k] is not None for k in ('drive_id','corpora','file_type','order_by')) or a['include_trashed']:
            raise Deferred('advanced Drive search deferred')
        need(type(a['page_size']) is int and 1 <= a['page_size'] <= 1000)
        fields = 'nextPageToken, incompleteSearch, files(id, name, mimeType)'
        if a['detailed']:
            fields = 'nextPageToken, incompleteSearch, files(id, name, mimeType, webViewLink, iconLink, modifiedTime, createdTime, size, driveId, lastModifyingUser(displayName, emailAddress), permissions(id, type, role))'
        q = {'q':"(fullText contains '"+a['query']+"') and trashed=false",'pageSize':a['page_size'],'fields':fields,'supportsAllDrives':True,'includeItemsFromAllDrives':a['include_items_from_all_drives']}
        if a['include_items_from_all_drives']: q['corpora'] = 'allDrives'
        if a['page_token'] is not None: q['pageToken'] = text(a['page_token'])
        add('GET','/drive/v3/files',q,ref='gdrive/drive_tools.py:277;drive_helpers.py:320')
    return finish(tool,a,app,scope,calls,phase)


def finish(tool,a,app,scope,calls,phase):
    bindings = (Binding('service',app,'v3' if app=='drive' else ('v4' if app=='sheets' else 'v1'),(SCOPE+scope,)),)
    dependencies = ()
    if tool.rsplit('.',1)[1] in ('create_doc','create_spreadsheet') and a['folder_id'] not in ('root','',None):
        bindings += (Binding('placement_drive','drive','v3',(SCOPE+'drive.file',)),)
        dependencies = ('gdrive.drive_helpers.place_created_file_in_folder',)
        phase = 'placement-created'
    return Selected(tool,canonical(a),bindings,tuple(calls),phase,dependencies=dependencies)


def validate_call(selected, *, source, binding, method, origin, path, query, body=None):
    """Validate exactly the next source call; query is decoded JSON, not a URL.

    Host must reject duplicate query keys before decoding, and enforce JSON-only
    transport, no redirects/retries/media, admission liveness and one-shot state.
    """
    need(type(selected) is Selected and bool(selected.calls),'no pending call')
    actual = Call(source,binding,method,origin,path,canonical(query),canonical(body))
    need(actual == selected.calls[0], 'source/binding/destination/query/body mismatch')
    return True


def advance(selected, response):
    """Pure success transition using the exact validated call's trusted response.

    Never use on exception/ambiguous completion. Host owns one-shot consumption.
    Does not execute calls or manufacture a replacement API client.
    """
    need(type(selected) is Selected and bool(selected.calls))
    canonical(response); need(type(response) is dict)
    a = json.loads(selected.arguments_json)
    remaining = selected.calls[1:]
    if selected.phase == 'sheet-written':
        data = response.get('updatedData') or {}
        need(type(data) is dict)
        values = data.get('values') or []
        need(type(values) is list)
        for row in values: need(type(row) is list)
        if any(sheet_error(v) for row in values for v in row):
            range_name = tight_range(response.get('updatedRange', a['range_name']), values)
            c = call('sheets','GET','/v4/spreadsheets/'+a['spreadsheet_id'],
                     {'ranges':[range_name], 'includeGridData':True, 'fields':ERROR_FIELDS},
                     source='gsheets/sheets_helpers.py:809')
            return replace(selected,calls=(c,),phase='')
        return replace(selected,calls=remaining,phase='')
    if selected.phase == 'slides-targets':
        page_ids = set()
        for kind in ('slides','masters','layouts'):
            pages = response.get(kind,[]); need(type(pages) is list)
            for page in pages:
                need(type(page) is dict)
                page_ids.add(ident(page.get('objectId')))
                if kind == 'slides':
                    props = page.get('slideProperties',{}); need(type(props) is dict)
                    notes = props.get('notesPage',{}); need(type(notes) is dict)
                    if notes: page_ids.add(ident(notes.get('objectId')))
        if response.get('notesMaster'):
            need(type(response['notesMaster']) is dict)
            page_ids.add(ident(response['notesMaster'].get('objectId')))
        need(not any(r['insertText']['objectId'] in page_ids for r in a['requests']), 'insertText targets page/notes rather than text shape')
        return replace(selected,calls=remaining,phase='')
    if selected.phase == 'placement-created':
        key = 'documentId' if selected.bindings[0].service=='docs' else 'spreadsheetId'
        created = ident(response.get(key))
        c = placement_call('GET',a['folder_id'],{'fields':BASE_FIELDS,'supportsAllDrives':True},source='gdrive/drive_helpers.py:523')
        return replace(selected,calls=(c,),created_id=created,phase='placement-resolve')
    if selected.phase == 'placement-parents':
        parents = response.get('parents',[])
        need(type(parents) is list and len(parents)<=100)
        for parent in parents: ident(parent)
        c = placement_call('PATCH',selected.created_id,{'addParents':selected.folder,'removeParents':','.join(p for p in parents if p!=selected.folder),'fields':'id, parents','supportsAllDrives':True},source='gdrive/drive_helpers.py:593')
        return replace(selected,calls=(c,),phase='placement-moved')
    if selected.phase == 'placement-moved':
        return after_creation(selected,a,selected.created_id)
    if selected.phase == 'doc-created':
        return after_creation(selected,a,ident(response.get('documentId')))
    if selected.phase in ('folder-resolve','placement-resolve'):
        current = selected.calls[0].path.rsplit('/',1)[1]
        hops = selected.hops + (current,)
        if response.get('mimeType') == 'application/vnd.google-apps.shortcut':
            details = response.get('shortcutDetails',{}); need(type(details) is dict)
            target = ident(details.get('targetId'))
            need(len(hops) <= 5 and target not in hops,'shortcut cycle/depth')
            c = call('drive','GET','/drive/v3/files/'+target,{'fields':BASE_FIELDS,'supportsAllDrives':True},source='gdrive/drive_helpers.py:523')
            if selected.phase == 'placement-resolve': c = replace(c,binding='placement_drive')
            return replace(selected,calls=(c,),hops=hops)
        need(response.get('mimeType') == 'application/vnd.google-apps.folder','not a folder')
        if selected.phase == 'placement-resolve':
            c = placement_call('GET',selected.created_id,{'fields':'parents','supportsAllDrives':True},source='gdrive/drive_helpers.py:582')
            return replace(selected,calls=(c,),phase='placement-parents',folder=current,hops=hops)
        c = call('drive','POST','/drive/v3/files',{'fields':'id, name, webViewLink','supportsAllDrives':True},{'name':a['folder_name'],'parents':[current],'mimeType':'application/vnd.google-apps.folder'},'gdrive/drive_helpers.py:673')
        return replace(selected,calls=(c,),phase='',hops=hops)
    created = selected.created_id
    if selected.calls[0].method == 'POST' and selected.calls[0].path in ('/drive/v3/files','/v1/documents','/v4/spreadsheets','/v1/presentations'):
        key = {'drive':'id','docs':'documentId','sheets':'spreadsheetId','slides':'presentationId'}[selected.bindings[0].service]
        created = ident(response.get(key))
    return replace(selected,calls=remaining,created_id=created)


def placement_call(method, file_id, query, source):
    return replace(call('drive',method,'/drive/v3/files/'+ident(file_id),query,source=source),binding='placement_drive')


def after_creation(selected,a,created):
    calls = ()
    if selected.bindings[0].service == 'docs' and a['content']:
        calls = (call('docs','POST','/v1/documents/'+created+':batchUpdate',body={'requests':[{'insertText':{'location':{'index':1},'text':a['content']}}]},source='gdocs/docs_tools.py:621'),)
    return replace(selected,calls=calls,phase='',created_id=created)


def failure(selected):
    """Terminal reporting contract: no replay, rollback, recreation or success claim."""
    return MappingProxyType({'created_id':selected.created_id or None,
                             'completion':'unknown-or-partial', 'retry_allowed':False})


ERROR_FIELDS = 'sheets(properties(title),data(startRow,startColumn,rowData(values(effectiveValue(errorValue(type,message))))))'

def a1(value):
    """Finite explicit-cell range subset; no named/open-ended ranges."""
    need(type(value) is str)
    match = re.fullmatch(r"(?:(?P<sheet>[A-Za-z_][A-Za-z0-9_ ]*|'[A-Za-z0-9_ ]+')!)?(?P<col>[A-Z]{1,3})(?P<row>[1-9][0-9]{0,6})(?::[A-Z]{1,3}(?P<endrow>[1-9][0-9]{0,6}))?", value)
    need(match is not None, 'unproved A1 range')
    return match

def sheet_error(value):
    if type(value) is not str: return False
    token = value.strip().upper()
    return token == '#N/A' or (token.startswith('#') and token.endswith(('!', '?')))

def tight_range(value, rows):
    """Source-bound _a1_range_for_values subset for post-write diagnostics."""
    match = a1(value)
    width = max((len(row) for row in rows), default=0)
    if not rows or not width: return value
    column = 0
    for c in match['col']: column = column*26 + ord(c)-64
    column += width-1
    end = ''
    while column:
        column, remainder = divmod(column-1,26)
        end = chr(65+remainder)+end
    sheet = match['sheet']
    prefix = ''
    if sheet:
        sheet = sheet.strip("'")
        prefix = (sheet if re.fullmatch(r'[A-Za-z0-9_]+',sheet) else "'"+sheet+"'")+"!"
    return prefix+match['col']+match['row']+':'+end+str(int(match['row'])+len(rows)-1)
