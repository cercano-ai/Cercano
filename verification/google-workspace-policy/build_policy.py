"""Offline evidence builder. Reads source/JSON only; never imports upstream or runtime.
Generated rows are candidate review data, never executable authorization.
"""
import ast
import argparse
import sys
sys.dont_write_bytecode = True
from branch_evidence import finite_kwargs, branch_policy
import hashlib
import json
import re
from pathlib import Path
from urllib.parse import urlsplit

ROOT = Path(__file__).resolve().parents[2]
OUT = Path(__file__).resolve().parent
UP = ROOT / 'scratch/google-upstream-runtime/upstream'
DISC = ROOT / 'scratch/google-upstream-runtime/venv/lib/python3.13/site-packages/googleapiclient/discovery_cache/documents'
INV = ROOT / 'verification/google-workspace-inventory/inventory.json'
VERSIONS = dict(gmail='v1', calendar='v3', drive='v3', docs='v1', sheets='v4', slides='v1', tasks='v1')

def digest(p): return hashlib.sha256(p.read_bytes()).hexdigest()
# ast.unparse output is version-dependent. Only this explicit extractor version
# is supported; do not normalize away semantic differences during freshness checks.
EXTRACTOR_PYTHON = (3, 14, 6)
CHECK = False
STALE = []

def emit(p, text):
    data = text.encode('utf-8')
    if CHECK:
        if not p.is_file() or p.read_bytes() != data:
            STALE.append(p)
            print(f'STALE: {p.relative_to(OUT)}')
    else:
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_bytes(data)

def dump(p, x):
    emit(p, json.dumps(x, indent=2, sort_keys=True)+'\n')

# Deliberately explicit branch decisions; absence is not a transport grant.
DEFER = {
 'export_doc_to_pdf': 'Entire tool: Drive export bytes followed by resumable PDF upload/create; this is a write, not a read-only export. No media/session policy approved.',
 'insert_doc_image': 'Entire tool: URL/Drive image source, potential publication/sharing and server-side image fetch need separate source/capability policy.',
 'get_drive_file_content': 'Entire tool: byte download/export and alternate media transport; no JSON-only equivalent preserving content semantics.',
 'get_drive_file_download_url': 'Entire tool: download/export, attachment storage and bearer-like output URL; no approved artifact lifetime/storage authority.',
 'get_gmail_attachment_content': 'Entire tool: attachment bytes, inline versus stored download output, global local/GCS storage; artifact policy unresolved.',
 'render_page_to_image': 'Entire tool: getThumbnail then redirect-following httpx GET of contentUrl; URL is an access capability. Returning metadata only would change semantics.',
 'import_to_google_doc': 'Entire tool: conversion upload from text/base64/local path/URL and optional resumable URL. Even inline text is media upload, not JSON-only.',
 'import_to_google_sheets': 'Entire tool: conversion upload from text/base64/local path/URL and optional resumable URL; media/session policy absent.',
 'import_to_google_slides': 'Entire tool: conversion upload from base64/local path/URL and optional resumable URL; media/session policy absent.',
 'get_gmail_messages_content_batch': 'Entire tool initially: multipart batch envelope, per-part failures, fallback/retry behavior and export/storage branches need finite batch admission; not silently replaced with single-message calls.',
 'get_gmail_threads_content_batch': 'Entire tool initially: multipart batch envelope, per-part failures and fallback/retry behavior need finite batch admission; not silently replaced with single-thread calls.',
}
CONSTRAINTS = {
 'create_drive_file': ['Only shortcut_target_id nonempty with no content/base64_content/fileUrl and return_upload_url=false; OR explicit folder MIME application/vnd.google-apps.folder with those same content/session inputs absent. All plain-text/base64 uploads, empty-file media fallthrough, file://, http(s), spooled/temp file and resumable branches deferred. Do not reinterpret content as metadata.'],
 'update_drive_file': ['Metadata only: content=file_path=file_url=null, return_upload_url=false, mode=replace; mime_type changes deferred pending conversion semantics review. Preserve shortcut-local metadata versus target distinction. append/prepend and all content replacement/export/reupload are deferred.'],
 'get_doc_content': ['After bounded Drive metadata/shortcut resolution, only native application/vnd.google-apps.document -> Docs documents.get. Reject nonnative export/Office/binary branch before content fetch; do not return metadata in place of requested content.'],
 'get_doc_as_markdown': ['Only native Google Docs after Drive metadata/shortcut resolution. Non-native Office/download/export branches deferred. Comments are Drive JSON reads; retain requested include_comments/comment_mode and resolved-comment semantics.'],
 'modify_sheet_values': ['file_path=null. JSON values, clear, copy and chip branches only. Preserve upstream mutually exclusive modes, paste_type and value_input_option. USER_ENTERED/formulas can induce Google-side external fetch; external-data formulas deferred pending body policy.'],
 'send_gmail_message': ['attachments absent/empty; forward_message_id=null initially (do not drop forwarded attachments). Plain/html body and thread reply retained. include_signature=false and from_email must be explicit initially: implicit send-as lookup/fallback authorization needs review. JSON raw MIME send is still an actual external send; no media upload endpoint.'],
 'draft_gmail_message': ['attachments absent/empty; forward_message_id=null initially. include_signature=false and from_email must be explicit initially: send-as lookup/fallback requires additional review. Creating a draft is a mailbox write but not sending. Reply/forward metadata scope compatibility is unknown: thread_id must be null initially under compose-only decorator.'],
 'get_gmail_message_content': ['full=false, body_format!=raw; metadata or ordinary parsed full body only. Raw MIME export/storage branch deferred. Attachment descriptors may be returned; no attachment download/storage.'],
 'get_gmail_thread_content': ['body_format!=raw; parsed message/thread content only. Raw MIME export/storage deferred.'],
 'batch_modify_gmail_message_labels': ['thread_ids absent/empty initially; thread helper uses _fetch_with_retry and requires single-attempt seam. Message-ID batchModify JSON is not HTTP multipart batching; verify=True (the default) is deferred before any I/O: multipart verification/retry closure is unproved. Explicit verify=False remains selectable, never substituted; empty batchModify response does not prove every ID changed.'],
 'manage_gmail_filter': ['action=create/delete/update/apply only after upstream normalization. apply additionally requires gmail.modify before any lookup/list. update recreates/deletes filters (not an atomic PATCH); preserve partial effects. Forwarding actions deferred pending forwarding authorization review, never inferred from settings.basic.'],
 'manage_drive_access': ['grant/grant_batch/update/revoke only initially. transfer ownership, owner/organizer/fileOrganizer roles, new_owner_email and move_to_new_owners_root deferred for explicit architectural/security review. User/group/domain/anyone ordinary reader/commenter/writer sharing is candidate, not live permission. Preserve notifications; do not downgrade roles.'],
 'list_drive_items': ['resource_type=items or shared_drives. include_organizers=false initially; no useDomainAdminAccess=true or administrator branch. Shared-drive enumeration itself is not an admin grant.'],
 'manage_calendar': ['create/list_sharing/share/update_sharing/unshare only. owner and writerWithoutPrivateAccess roles deferred pending API compatibility/ownership review; no impersonation/admin flags. Public/default and domain sharing are explicit sensitive effects, not reads.'],
 'manage_event': ['create/update/delete/move/rsvp only; notifications/send_updates preserved. this_and_following=true deferred initially: split recurring series is multi-write with partial failure; not silently mapped to single-event update. attachments absent/empty initially: resolver dynamically builds Drive using Calendar HTTP; scope binding is not proven. Conference URLs are Calendar body data, not authority for a local fetch.'],
 'batch_update_doc': ['Only EDIT initially; SUGGEST deferred pending supported upstream/Google semantics proof. Only mapped JSON Docs request variants; image insertion/replacement and arbitrary URI-fetch variants deferred. Unknown operation types denied, not passed through.'],
 'modify_doc_text': ['Only EDIT initially; SUGGEST deferred. Preserve index/heading/tab/segment selection; replacement deletes existing range before inserting and may partially complete. link_url is stored document data, not permission for local URL fetch.'],
 'find_and_replace_doc': ['Only EDIT initially; SUGGEST deferred. Replacement modifies every selected match, with case/tab options preserved.'],
 'batch_update_presentation': ['Only finite Request variants enumerated in request_variants.json for slides; createImage/replaceAllShapesWithImage/updateImageProperties/createVideo/replaceAllShapesWithSheetsChart/createSheetsChart/refreshSheetsChart deferred for URL/cross-service review. Preserve upstream insertText target preflight.'],
 'manage_doc_tab': ['create/rename/delete/populate_from_markdown; markdown embedded image/remote-fetch requests deferred, not dropped. replace_existing=true clears existing tab content before population.'],
}
SEMANTICS = {
 'manage_event':'Create/update/delete/move events or patch attendee RSVP; sendUpdates may notify attendees. Recurrence and guest access alter others\' calendars; never retry ambiguous write.',
 'manage_calendar':'Create secondary calendar; ACL insert/patch/delete grants/changes/revokes sharing, with optional email notification.',
 'manage_focus_time':'Create/list/update/delete focus-time events; auto-decline can reject invitations and send decline messages.',
 'manage_out_of_office':'Create/list/update/delete out-of-office events; auto-decline can reject invitations and send decline messages.',
 'send_gmail_message':'Sends actual MIME message to To/Cc/Bcc; replies may read thread/message metadata; success cannot be inferred from timeout.',
 'draft_gmail_message':'Creates a draft MIME message, not send; any source attachment failure semantics must be retained in later media support.',
 'manage_gmail_filter':'Create/delete; update replaces existing filter via multiple writes; apply lists existing matching messages then batchModify labels (including TRASH if requested). Forward action affects future delivery.',
 'manage_gmail_label':'Create/update/delete mailbox label; deleting a label is not message deletion.',
 'modify_gmail_message_labels':'Adds/removes message labels; TRASH/SPAM/INBOX labels change mailbox disposition without a messages.delete call.',
 'batch_modify_gmail_message_labels':'Bulk message labels and optional thread-label mutations; verification does not make mutation transactional.',
 'create_doc':'Creates document, optionally moves using Drive, then inserts text. Folder/content failure may leave created file; preserve ID and partial result.',
 'create_spreadsheet':'Creates spreadsheet then optionally moves via Drive; partial folder failure leaves created spreadsheet.',
 'copy_drive_file':'Creates copy in destination via files.copy(copyComments=...). Optional open comments/suggestions copying is an API parameter, not separate comments/replies calls. Does not transfer original permissions by assumption.',
 'create_drive_folder':'Creates folder under resolved parent, including shared-drive contexts; not local filesystem creation.',
 'create_drive_file':'Shortcut/folder candidate JSON creation; other branches create/upload real file bytes, potentially resumable.',
 'update_drive_file':'Metadata rename/move/star/trash/properties and sharing flags; trash is reversible deletion-like mutation, not permanent files.delete. Content branch overwrites target, preserving ID/sharing/comments.',
 'manage_drive_access':'Permission create/update/delete and batch grants can email recipients; ownership transfer additionally changes control and remains deferred.',
 'set_drive_file_permissions':'Link-sharing changes permissions (including anyone/domain visibility) and editor-sharing/copy restrictions; may revoke existing public permission.',
 'get_drive_shareable_link':'Inspect existing metadata/permissions and return link; do not infer access grant merely from tool name.',
 'check_drive_file_public_access':'Search files and inspect permissions/public status; link text is not transport authorization.',
 'export_doc_to_pdf':'Exports document then uploads NEW PDF to Drive; read plus write, media/resumable deferred.',
 'manage_task':'Create/patch/delete/move task; move may cross task lists; preserve parent/previous/destination parameters.',
 'manage_task_list':'Create/update/delete task list; clear_completed clears completed tasks, not merely list metadata.',
 'modify_sheet_values':'Overwrite or clear selected cells, copy ranges with paste semantics, or insert chips. USER_ENTERED may interpret formulas; RAW is not silently substituted.',
 'append_table_rows':'Append rows to table; creates/overwrites cells according to original body, not idempotent.',
 'move_sheet_rows':'Moves row dimension range, shifting other rows; not a copy.',
 'manage_sheet_tab':'Rename/reorder/hide/unhide/style/delete sheet; delete removes sheet and contents.',
 'manage_named_range':'List/create/update/delete named-range definition; delete definition is not clearing its cells.',
 'manage_conditional_formatting':'Add/update/delete indexed conditional-format rule; reads preserve unspecified existing fields.',
 'batch_update_presentation':'Finite batch request types can create/delete slides/elements, insert/delete/replace text and overwrite styles; no unconstrained body forwarding.',
 'manage_doc_tab':'Create/rename/delete tab or populate markdown; replace_existing clears existing tab content before population.',
}

def main():
    inv=json.loads(INV.read_text())
    rows=[r for r in inv['tools'] if r['disposition'] in ('candidate-seven-app','historical-implemented-sample')]
    methods={}; docs={}; by_suffix={}; hashes={}; variants={}
    for svc,ver in VERSIONS.items():
        path=DISC/f'{svc}.{ver}.json'; d=json.loads(path.read_text()); docs[svc]=d
        hashes[str(path.relative_to(ROOT))]=digest(path)
        def walk(res, prefix=()):
            for name,m in res.get('methods',{}).items():
                key=m['id']; chain='.'.join(prefix+(name,))
                params={**d.get('parameters',{}), **m.get('parameters',{})}
                methods[key]={'id':key,'service':svc,'version':ver,'method':m['httpMethod'], 'origin':d['rootUrl'].rstrip('/'), 'path_template':'/'+d['servicePath']+m['path'], 'parameters':params, 'request_schema':m.get('request'), 'response_schema':m.get('response'), 'discovery_accepted_scopes_not_required_union':m.get('scopes',[]), 'media_upload_protocols_evidence_not_permission':m.get('mediaUpload'), 'json_only':True}
                by_suffix.setdefault(chain,[]).append(key)
            for name,r in res.get('resources',{}).items():walk(r,prefix+(name,))
        walk(d)
        if svc in ('docs','sheets','slides'):
            props=d['schemas'].get('Request',{}).get('properties',{})
            blocked={k:'Deferred: URL/media/external data/cross-service request variant requires separate proof' for k in props if any(x in k.lower() for x in ('image','video','chart','datasource'))}
            variants[svc]={'schema':'Request','candidate_variants':sorted(set(props)-set(blocked)), 'deferred_variants':blocked,'rule':'Exactly one listed variant per request; recursively validate against frozen discovery schemas; unknown keys denied. Source-specific builders and argument predicates still constrain which variants each tool can emit. This catalog is not authority to emit every variant from every tool.'}
        # Frozen local validation evidence only, not blanket method admission.
        dump(OUT/'schemas'/f'{svc}.{ver}.json',{'schemas':d.get('schemas',{}),'common_parameters_evidence_not_allowlist':d.get('parameters',{})})
    cache={}
    def tree(path):
        if path not in cache:
            p=UP/path;s=p.read_text();cache[path]=(s,ast.parse(s));hashes[str(p.relative_to(ROOT))]=digest(p)
        return cache[path]
    result=[]; used=set()
    for r in rows:
        source,line=r['source'].rsplit(':',1);s,t=tree(source)
        f=next(n for n in ast.walk(t) if isinstance(n,(ast.FunctionDef,ast.AsyncFunctionDef)) and n.lineno==int(line))
        helpers=[]
        for entry in r['helper_closure']:
            p,l,n=entry.rsplit(':',2);hs,ht=tree(p)
            fn=next((x for x in ast.walk(ht) if isinstance(x,(ast.FunctionDef,ast.AsyncFunctionDef)) and x.lineno==int(l)),None)
            helpers.append({'identity':entry,'source_sha256':hashlib.sha256((ast.get_source_segment(hs,fn) or '').encode()).hexdigest() if fn else None,'docstring':ast.get_docstring(fn) if fn else None})
        ops=[];unresolved=[]
        for call in r['call_sites']:
            expr=call['expression']; clean=re.sub(r'\(\)', '',expr)
            choices=[]
            for suffix,ids in by_suffix.items():
                if clean.endswith('.'+suffix): choices.extend(ids)
            choices=[k for k in choices if methods[k]['service'] in r['service_dependencies']]
            if not choices:
                if re.search(r'\(\)\.(get|list|create|insert|update|patch|delete|batchUpdate|batchModify|send|copy|move|export|get_media|export_media)$',expr):unresolved.append(call)
                continue
            # Longest resource suffix prevents shorter resource aliases from broadening.
            maxlen=max(len(k.split('.')) for k in choices);choices=[k for k in choices if len(k.split('.'))==maxlen]
            p,l=call['source'].rsplit(':',1);cs,ct=tree(p)
            nodes=[n for n in ast.walk(ct) if isinstance(n,ast.Call) and n.lineno==int(l) and ast.unparse(n.func)==expr]
            if len(choices)!=1 or not nodes:
                unresolved.append(call);continue
            n=nodes[0];key=choices[0];used.add(key)
            kwargs={kw.arg or '**':ast.unparse(kw.value) for kw in n.keywords}
            conditions=[]
            for ancestor in ast.walk(ct):
                if isinstance(ancestor,ast.If) and ancestor.lineno<=n.lineno<=ancestor.end_lineno:
                    branch='then' if any(x.lineno<=n.lineno<=x.end_lineno for x in ancestor.body) else 'else'
                    conditions.append({'predicate_ast':ast.unparse(ancestor.test),'branch':branch,'source':p+':'+str(ancestor.lineno)})
            ops.append({'operation':key,'source':call['source'],'expression':expr,'keyword_bindings_ast':kwargs,'lexical_conditions_evidence_not_complete_call_graph':conditions,'query_keys_at_callsite':sorted(k for k in kwargs if methods[key]['parameters'].get(k,{}).get('location')=='query'),'dynamic_kwargs_need_expansion': '**' in kwargs})
        name=r['name'];reason=DEFER.get(name)
        # Reviewed resource aliases and class-method dependencies omitted by inventory AST closure.
        supplements = {
            'manage_calendar': [('gcalendar/calendar_helpers.py', '_manage_calendar_acl')],
            'manage_gmail_filter': [('gmail/gmail_helpers.py', 'update_gmail_filter')],
            'get_presentation': [('gslides/slides_helpers.py', 'read_presentation')],
        }
        manager = {'batch_update_doc':'batch_operation_manager', 'create_table_with_data':'table_operation_manager', 'update_doc_headers_footers':'header_footer_manager'}.get(name)
        extra = list(supplements.get(name, []))
        if manager:
            mp='gdocs/managers/'+manager+'.py'
            ms,mt=tree(mp)
            extra += [(mp,x.name) for x in mt.body if isinstance(x,(ast.FunctionDef,ast.AsyncFunctionDef))]
            extra += [(mp,x.name) for c in mt.body if isinstance(c,ast.ClassDef) for x in c.body if isinstance(x,(ast.FunctionDef,ast.AsyncFunctionDef))]
        for p,fnname in extra:
            cs,ct=tree(p)
            fn=next(x for x in ast.walk(ct) if isinstance(x,(ast.FunctionDef,ast.AsyncFunctionDef)) and x.name==fnname)
            helpers.append({'identity':p+':'+str(fn.lineno)+':'+fnname,'source_sha256':hashlib.sha256(ast.get_source_segment(cs,fn).encode()).hexdigest(),'docstring':ast.get_docstring(fn),'review':'supplemental alias/class dependency review; class closure is conservative evidence, not blanket admission'})
            for n in ast.walk(fn):
                if not isinstance(n,ast.Call):continue
                expr=ast.unparse(n.func)
                normalized=expr.replace('self.service.', 'service.')
                if p.startswith('gmail/') and normalized.startswith('filters.'): normalized='service.users().settings().filters().'+normalized[8:]
                if p.startswith('gcalendar/') and normalized.startswith('acl.'): normalized='service.acl().'+normalized[4:]
                if p.startswith('gslides/') and normalized.startswith('presentations.'): normalized='service.presentations().'+normalized[14:]
                clean=normalized.replace('()', '')
                choices=[k for suffix,ids in by_suffix.items() if clean.endswith('.'+suffix) for k in ids if methods[k]['service'] in r['service_dependencies']]
                if not choices:continue
                longest=max(len(k.split('.')) for k in choices);choices=[k for k in choices if len(k.split('.'))==longest]
                if len(choices)!=1:continue
                key=choices[0];used.add(key);kwargs={kw.arg or '**':ast.unparse(kw.value) for kw in n.keywords}
                site=p+':'+str(n.lineno)
                if any(o['source']==site and o['operation']==key for o in ops):continue
                ops.append({'operation':key,'source':site,'expression':expr,'keyword_bindings_ast':kwargs,'lexical_conditions_evidence_not_complete_call_graph':[], 'query_keys_at_callsite':sorted(k for k in kwargs if methods[key]['parameters'].get(k,{}).get('location')=='query'),'dynamic_kwargs_need_expansion':'**' in kwargs,'supplemental_review':True})
        unresolved=[c for c in unresolved if not any(o['source']==c['source'] for o in ops)]
        for c in unresolved:
            c['disposition']='deferred-before-effects'
            c['reason']='Media get_media/export_media transport is deferred' if '_media' in c['expression'] else 'Calendar attachment dynamic Drive binding not authorized; attachments must be absent/empty'

        if name.startswith('manage_') and name.endswith('_comment'):
            sem='create comment; reply creates reply; resolve creates resolving reply; update edits content; delete deletes comment. Sheets cell-create uses Sheets batchUpdate note rather than Drive comment; preserve that upstream distinction.'
        else:sem=SEMANTICS.get(name)
        if not sem:
            write=any(methods[o['operation']]['method'] not in ('GET','HEAD') for o in ops)
            sem=(ast.get_docstring(f) or r['feature_summary_source_docstring']).split('\n\n')[0]
            if write:sem+=' Mutation: inspect exact request bindings below; no replay and no implied transaction.'
            else:sem+=' No mutation established in mapped JSON operations; absence is not proof for unresolved helpers.'
        scopes=r['scope_requirements_including_helpers']
        preflight=[{'when':'always','requirements':[x for x in scopes if not x.get('dynamic') and not (name in ('create_doc','create_spreadsheet') and x['services']==['drive'])]}]
        if name in ('create_doc','create_spreadsheet'):
            preflight.append({'when':"folder_id is truthy and folder_id != 'root'",'requirements':[x for x in scopes if x['services']==['drive']],'before':'any create; entire dependency tuple must be authorized before first write','helper':'gdrive.drive_helpers.place_created_file_in_folder','identity_rule':'internal admitted identity only; never public service/email injection','partial_failure':'file may already exist if placement fails; preserve returned ID; never recreate'})
        if name=='manage_gmail_filter':preflight.append({'when':"action.lower().strip() == 'apply'",'literal_scopes':['https://www.googleapis.com/auth/gmail.modify'],'before':'any lookup/list/write'})
        if name == 'batch_modify_gmail_message_labels':
            preflight.append({'when_ast': 'verify is not False', 'disposition': 'deferred-before-io', 'before': 'any mutation or resource lookup', 'reason': 'Multipart verification with retries is not authorized; never silently set verify=False'})
        if name == 'manage_gmail_filter':
            preflight.append({'when_ast': "action.lower().strip() == 'update'", 'disposition': 'deferred-before-io', 'before': 'filters.get', 'reason': 'Inherited effective action forwarding and body validation not yet closed'})
        for op in ops:
            if op['dynamic_kwargs_need_expansion']:
                kp, kl = op['source'].rsplit(':', 1)
                ks, kt = tree(kp)
                proof = finite_kwargs(kt, int(kl), op['keyword_bindings_ast']['**'])
                if proof is None and kp == 'gdrive/drive_tools.py' and int(kl) in (274, 936):
                    # Exact reviewed builder edge, not arbitrary call evaluation.
                    builder_path = 'gdrive/drive_helpers.py'
                    bs, bt = tree(builder_path)
                    bf = next(n for n in bt.body if isinstance(n, ast.FunctionDef) and n.name == 'build_drive_list_params')
                    proof = finite_kwargs(bt, bf.end_lineno, 'list_params')
                    caller = next(n for n in ast.walk(kt) if isinstance(n, (ast.FunctionDef, ast.AsyncFunctionDef)) and n.lineno <= int(kl) <= n.end_lineno)
                    binding = next(n.value for n in ast.walk(caller) if isinstance(n, ast.Assign) and any(isinstance(t, ast.Name) and t.id == 'list_params' for t in n.targets) and isinstance(n.value, ast.Call) and ast.unparse(n.value.func) == 'build_drive_list_params')
                    defaults = {arg.arg: ast.unparse(v) for arg, v in zip(bf.args.args[-len(bf.args.defaults):], bf.args.defaults)}
                    if proof is not None:
                        proof['builder_argument_bindings_ast'] = {**defaults, **{kw.arg: ast.unparse(kw.value) for kw in binding.keywords}}
                        proof['builder_source'] = builder_path + ':' + str(bf.lineno)
                if proof:
                    proof['source_file'] = kp
                    op['finite_kwargs_evidence'] = proof
                    op['dynamic_kwargs_need_expansion'] = False
                    op['query_keys_at_callsite'] = sorted(k for k in proof['keys'] if methods[op['operation']]['parameters'].get(k, {}).get('location') == 'query')
            spec=methods[op['operation']]
            unsupported_keys=sorted((set(op['keyword_bindings_ast']) | set(op.get('finite_kwargs_evidence', {}).get('keys', [])))-set(spec['parameters'])-{'body','**'})
            if name == 'update_drive_file' and op['source'] == 'gdrive/drive_tools.py:2314':
                op['argument_branches'] = [
                    {'when_ast': 'replacing_content', 'disposition': 'deferred-before-io', 'reason': 'media_body upload; never a JSON query parameter'},
                    {'when_ast': 'not replacing_content and not return_upload_url and mode == "replace" and mime_type is None', 'disposition': 'candidate-incomplete', 'excluded_keys': ['media_body'], 'remaining': 'metadata action/body predicates'}]
                unsupported_keys = [k for k in unsupported_keys if k != 'media_body']
            op['unknown_parameter_keys']=unsupported_keys
            op['candidate_rule']={
                'origin':spec['origin'], 'method':spec['method'], 'path_template':spec['path_template'],
                'query_keys':op['query_keys_at_callsite'],
                'body_rule':'Exact source-built body at cited call site; validate frozen schema, source argument predicates and finite request variants; no additional properties by default',
                'unknown_branch':'reject before effects',
            }
            op['disposition']=('deferred-media-body' if 'media_body' in unsupported_keys else 'deferred-whole-tool' if reason else 'deferred-dynamic-kwargs' if op['dynamic_kwargs_need_expansion'] else 'deferred-unproved-parameter' if unsupported_keys else 'conditional-source-call-candidate')
            if op['dynamic_kwargs_need_expansion']:
                op['deferred_reason']='Exact **kwargs expansion not proven; this call branch is unsupported until expansion is reviewed, not an all-parameters grant'
            elif unsupported_keys:
                op['deferred_reason']='Packaged discovery does not prove parameters: '+', '.join(unsupported_keys)+'; preserve upstream rather than omit them'
        row={'tool_id':r['module']+'.'+name,'name':name,'source':r['source'],'status':'source-reviewed-candidate-not-runtime-approval','review_basis':'Pinned source AST/decorator/helper/call-site inspection plus local discovery; semantic branch notes curated. Not a completeness proof or independent review.', 'historical_implemented_sample':r['disposition']=='historical-implemented-sample','runtime_admission':'unchanged; candidate data cannot admit tools','initial_disposition':'deferred' if reason else 'conditional-json-candidate','deferred_reason':reason,'decorators':r['decorators'],'signature_ast':r['signature_ast'],'service_versions':{x:VERSIONS[x] for x in r['service_dependencies'] if x in VERSIONS},'scope_preflight':preflight,'scope_union_draft_lower_bound':r['resolved_scope_union_lower_bound'],'helper_dependencies':helpers,'operations':ops,'unresolved_api_calls':unresolved,'initial_constraints':CONSTRAINTS.get(name,[]),'effects':sem,'source_summary':ast.get_docstring(f),'known_unknowns':['Complete dynamic kwargs/body dataflow and external helper closure not proven by AST; unlisted operation/branch denied.','OAuth sensitive/restricted classification not verified against primary Google sources.','Strict import/decorator/dependency/transport/retry integration not implemented or tested here.'],'operation_catalog_is_authority':False,'deferred_call_branch_rule':'If a selected branch reaches a deferred call site, reject the entire invocation before any effects; never skip that call or return partial semantics as success','default_for_unmapped_branch':'unsupported; reject before effects, never silently change arguments or omit promised behavior'}
        row['branch_policy'] = branch_policy(name, ops)
        row['branch_policy']['scope_dependency_predicates'] = [
            {'when_ast': p.get('when_ast', 'bool(folder_id) and folder_id != "root"' if name in ('create_doc', 'create_spreadsheet') and p.get('helper') else p.get('when', 'True').replace('always', 'True')),
             'requirements': p.get('requirements', []), 'literal_scopes': p.get('literal_scopes', []),
             'dependency': p.get('helper'), 'check_before': 'any resource I/O',
             'complete': False, 'on_incomplete': 'deny-before-io'} for p in preflight]
        for op in ops:
            op['candidate_rule']['authorization_complete'] = False
            op['candidate_rule']['on_incomplete'] = 'deny-before-io'
        result.append(row)
    policy={'schema_version':1,'pin':inv['pin'],'status':'DRAFT candidate mapping; no live OAuth approval; no new runtime admissions','inventory_sha256':digest(INV),'evidence_hashes':hashes,'scope_union_draft_lower_bound':sorted({s for r in result for s in r['scope_union_draft_lower_bound']}),'global_constraints':{
       'default':'deny; only exact per-tool operations and supported argument branches are candidates; catalog/schema presence grants nothing',
       'transport':'HTTPS exact origin and method/path template from catalog; no userinfo/fragment/custom port/redirect; no wildcard authority. Encode path parameters once as data; reject encoded separator/dot-segment/host confusion. Query keys must be finite operation parameters actually emitted by reviewed source, never all common discovery parameters.',
       'query':'Reject unknown/duplicate query keys; alt only json. No access_token/key/oauth_token/quotaUser/userIp or useDomainAdminAccess=true. fields/pageToken/pageSize/maxResults and service options only where source binding is recorded; validate discovery type/enum and upstream bounds. Dynamic **kwargs require expansion proof before implementation admission.',
       'body':'Only source-built JSON matching frozen schemas and per-tool variant constraints; raw Gmail MIME inside JSON is allowed only under send/draft predicates. Reject unreviewed nested request variants/URL fetching/formula external data. Query/body data strings do not authorize transport to those URLs.',
       'credentials':'Host admission and authoritative grants only; no OAuth/login/refresh/default credentials/impersonation/admin recovery/storage. Validate all named service/scope/dependency bindings before body or service construction.',
       'retry':'Single attempt across execute, auth, handle_http_errors, _fetch_with_retry and media seams; no automatic replay including ambiguous writes. Preserve bounded pagination as distinct operations, not retries.',
       'media':'All media upload/download, resumable initiation/session URLs, filesystem, artifact/GCS storage, arbitrary HTTP and content-capability fetches deferred unless a separate exact reviewed branch policy exists (none here).',
       'batch':'HTTP multipart batch envelopes deferred; ordinary JSON batchUpdate/batchModify separately constrained. Catalog does not admit discovery batchPath.',
       'effects':'Sends/shares/deletes/overwrites are candidate capability classifications, not authorization to perform them during mapping. No development API calls.',
       'unknown':'Unknown proof remains unknown; fail closed. Historical sample is not reverified by these mapping tests.'},'tools':result}
    dump(OUT/'candidate-policy.json',policy)
    dump(OUT/'operations.json',{k:methods[k] for k in sorted(used)})
    dump(OUT/'request_variants.json',variants)
    lines=['# Seven-app candidate policy matrix','', 'Draft, source-reviewed candidates only; not runtime admissions or live scope consent. See `candidate-policy.json` for exact decorators, scope predicates, helper edges and per-call source bindings; `operations.json` for finite HTTPS methods/path/query/schema evidence. Every unlisted or unproved branch is unsupported.','', '| Tool ID | Initial disposition | Operations | Effects / constraints |','|---|---|---|---|']
    for r in result:
        text=(r['deferred_reason'] or r['effects'])+' '+' '.join(r['initial_constraints'])
        lines.append('| `'+r['tool_id']+'` | '+r['initial_disposition']+(' (historical sample)' if r['historical_implemented_sample'] else '')+' | '+', '.join('`'+x+'`' for x in sorted({o['operation'] for o in r['operations']}))+' | '+text.replace('|','\\|').replace('\n',' ')+' |')
    emit(OUT/'matrix.md', '\n'.join(lines)+'\n')
    print(f'{len(result)} rows; {len(used)} mapped operations; {sum(bool(r["unresolved_api_calls"]) for r in result)} rows with unresolved API sites')

def cli(argv=None):
    global CHECK
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--check', action='store_true', help='Compare bytes without writing; exit 1 if stale/missing.')
    args = parser.parse_args(argv)
    if sys.version_info[:3] != EXTRACTOR_PYTHON:
        parser.error('extractor requires CPython 3.14.6 for reproducible ast.unparse evidence')
    if sys.implementation.name != 'cpython':
        parser.error('extractor requires CPython')
    CHECK = args.check
    STALE.clear()
    main()
    if CHECK:
        print('Freshness: ' + ('STALE' if STALE else 'clean (byte-exact; no writes)'))
    return 1 if STALE else 0

if __name__=='__main__':
    raise SystemExit(cli())
