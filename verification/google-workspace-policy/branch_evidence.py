"""Static source evidence, not an evaluator or runtime admission policy."""
import ast


def guards(tree, node):
    result = []
    for parent in ast.walk(tree):
        if isinstance(parent, (ast.If, ast.While)) and parent.lineno <= node.lineno <= parent.end_lineno:
            then = any(x.lineno <= node.lineno <= x.end_lineno for x in parent.body)
            result.append({'predicate_ast': ast.unparse(parent.test), 'branch': 'then' if then else 'else', 'line': parent.lineno})
    return result


def finite_kwargs(tree, line, variable):
    """Capture literal-key dictionary construction only. Never widen to discovery keys.

    Ordered assignment events retain conditional/overwrite semantics. Full enclosing
    source AST preserves local value provenance; this is not a complete CFG proof.
    Aliases, computed keys and unknown builder calls fail closed.
    """
    fs = [n for n in ast.walk(tree) if isinstance(n, (ast.FunctionDef, ast.AsyncFunctionDef)) and n.lineno <= line <= n.end_lineno]
    if not fs:
        return None
    fn = min(fs, key=lambda n: n.end_lineno - n.lineno)
    parents = {child: parent for parent in ast.walk(fn) for child in ast.iter_child_nodes(parent)}
    # The API has only a line, not a call column: reject ambiguous same-line
    # statements instead of guessing which mutation happened first.
    same_line = [n for n in ast.walk(fn) if isinstance(n, ast.stmt) and n.lineno == line]
    if len(same_line) != 1:
        return None
    for node in ast.walk(fn):
        if getattr(node, 'lineno', line + 1) > line:
            continue
        if isinstance(node, (ast.Global, ast.Nonlocal)) and variable in node.names:
            return None
        # Bindings represented as strings, rather than Name(Store).
        if ((isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef, ast.ClassDef)) and node is not fn and node.name == variable)
                or (isinstance(node, ast.ExceptHandler) and node.name == variable)
                or (isinstance(node, (ast.MatchAs, ast.MatchStar)) and node.name == variable)
                or (isinstance(node, ast.MatchMapping) and node.rest == variable)
                or (isinstance(node, ast.alias) and (node.asname or node.name.split('.')[0]) == variable)):
            return None
        if isinstance(node, ast.Name) and node.id == variable:
            parent = parents.get(node)
            if isinstance(node.ctx, ast.Store):
                if not (isinstance(parent, (ast.Assign, ast.AnnAssign)) and
                        (not isinstance(parent, ast.Assign) or len(parent.targets) == 1)):
                    return None
                if node.lineno == line:
                    return None
            # No nested lexical scope or comprehension binding proof is attempted.
            ancestor = parent
            while ancestor is not None and ancestor is not fn:
                if isinstance(ancestor, (ast.FunctionDef, ast.AsyncFunctionDef, ast.ClassDef, ast.Lambda, ast.comprehension)):
                    return None
                ancestor = parents.get(ancestor)
            if node.lineno == line and not (isinstance(node.ctx, ast.Load) and ((isinstance(parent, ast.keyword) and parent.arg is None) or isinstance(parent, ast.Return))):
                return None
    for node in ast.walk(fn):
        if getattr(node, 'lineno', line) >= line:
            continue
        if isinstance(node, ast.Name) and node.id == variable and isinstance(node.ctx, ast.Load):
            parent = parents.get(node)
            # A read as a value can escape through aliases or arbitrary helpers.
            if not ((isinstance(parent, ast.keyword) and parent.arg is None) or (isinstance(parent, ast.Subscript) and parent.value is node and isinstance(parent.ctx, ast.Store)) or (isinstance(parent, ast.Compare) and all(isinstance(op, (ast.In, ast.NotIn)) for op in parent.ops))):
                return None
        if isinstance(node, (ast.Delete, ast.AugAssign)) and any(isinstance(x, ast.Name) and x.id == variable for x in ast.walk(node)):
            return None
    events = []
    initialized = False
    for n in sorted(ast.walk(fn), key=lambda x: getattr(x, 'lineno', 0)):
        if getattr(n, 'lineno', line) >= line:
            continue
        if isinstance(n, (ast.Assign, ast.AnnAssign)):
            targets = n.targets if isinstance(n, ast.Assign) else [n.target]
            for target in targets:
                if isinstance(target, ast.Name) and target.id == variable:
                    if not isinstance(n.value, ast.Dict) or any(not isinstance(k, ast.Constant) or not isinstance(k.value, str) for k in n.value.keys):
                        return None
                    if parents.get(n) is fn:
                        initialized = True
                    events.append({'kind': 'reset', 'line': n.lineno, 'when': guards(fn, n), 'values': {k.value: ast.unparse(v) for k, v in zip(n.value.keys, n.value.values)}})
                elif isinstance(target, ast.Subscript) and ast.unparse(target.value) == variable:
                    if not isinstance(target.slice, ast.Constant) or not isinstance(target.slice.value, str):
                        return None
                    events.append({'kind': 'set', 'line': n.lineno, 'when': guards(fn, n), 'values': {target.slice.value: ast.unparse(n.value)}})
        if isinstance(n, ast.Call) and isinstance(n.func, ast.Attribute) and ast.unparse(n.func.value) == variable:
            return None
    if not initialized:
        return None
    return {'keys': sorted({k for e in events for k in e['values']}), 'ordered_events': events,
            'value_provenance_function_ast': ast.unparse(fn), 'key_construction_complete': True,
            'authorization_complete': False, 'remaining': 'Branch reachability, value validation and helper argument binding require selected-branch review.'}


def branch_policy(name, ops):
    policy = {'authorization_complete': False, 'default': 'deny-before-io', 'branches': [],
              'incomplete_reason': 'Source call and descriptive body evidence is not executable action/body/scope/dependency authority.'}
    if name == 'batch_modify_gmail_message_labels':
        policy['branches'] = [
            {'id': 'verification', 'when_ast': 'verify is not False', 'disposition': 'deferred-before-io', 'reason': 'Multipart verification and retry/fallback graph; reject before batchModify; never override verify.'},
            {'id': 'message-json', 'when_ast': 'verify is False and not thread_ids', 'disposition': 'candidate-incomplete', 'action': 'modify-labels', 'body_keys': ['ids', 'addLabelIds', 'removeLabelIds'], 'required_scopes': ['https://www.googleapis.com/auth/gmail.modify'], 'dependencies': [], 'remaining': ['label resolution and chunk body value predicates', 'single-attempt seam']}]
    elif name == 'manage_gmail_filter':
        policy['branches'] = [
            {'id': 'update', 'when_ast': "action.lower().strip() == 'update'", 'disposition': 'deferred-before-io', 'reason': 'Effective inherited action forwarding and full criteria/action validation not closed.', 'ordered_operations': ['gmail.users.settings.filters.get', 'gmail.users.settings.filters.create', 'gmail.users.settings.filters.delete'], 'effective_action_ast': "dict(filter_action) if filter_action else old.get('action', {})", 'required_before_create_ast': "not effective_action.get('forward')", 'effects': ['read old filter', 'create changes ID', 'delete old only after successful create', 'delete failure leaves two active filters; retain both IDs', 'ambiguous create/delete must not replay']},
            {'id': 'apply', 'when_ast': "action.lower().strip() == 'apply'", 'disposition': 'candidate-incomplete', 'required_scopes': ['https://www.googleapis.com/auth/gmail.modify'], 'scope_check_before': 'any lookup/list/write', 'remaining': ['criteria-to-search and effective label action predicates']}]
    elif name == 'list_task_lists':
        policy['branches'] = [{'id': 'historical-json-list', 'when_ast': 'True', 'disposition': 'historical-runtime-unchanged', 'action': 'read', 'body': {'allowed': False}, 'dependencies': [], 'required_scopes': ['https://www.googleapis.com/auth/tasks.readonly'], 'operations': ['tasks.tasklists.list'], 'query': {'maxResults': {'when_ast': 'max_results is not None', 'value_ast': 'max_results', 'type': 'integer', 'minimum': 1, 'maximum': 1000}, 'pageToken': {'when_ast': 'bool(page_token)', 'value_ast': 'page_token', 'type': 'string'}}, 'remaining': ['mapping does not reverify existing runtime']}]
    else:
        # One explicit incomplete branch per call, not whole-family deferral.
        policy['branches'] = [{'id': o['source'] + ':' + o['operation'], 'disposition': 'candidate-incomplete', 'operation': o['operation'], 'when': o['lexical_conditions_evidence_not_complete_call_graph'], 'body_binding_ast': o['keyword_bindings_ast'].get('body'), 'remaining': ['complete reachable action predicate', 'body/value allowlist', 'branch-specific scope alternatives and dependency closure']} for o in ops]
    return policy
