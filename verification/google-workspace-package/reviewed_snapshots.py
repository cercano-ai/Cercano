"""Reviewed test-only snapshots. No descriptor, environment, or ref selection."""
from dataclasses import dataclass

POLICY = '''"""Fixture-only five-tuple capability; NOT a default/product/release policy."""
from cercano_google_strict.upstream_strict import ToolSetPolicy
POLICY = ToolSetPolicy((
    'gtasks.tasks_tools.list_task_lists',
    'gtasks.tasks_tools.get_task_list',
    'gtasks.tasks_tools.manage_task_list',
    'gcalendar.calendar_tools.list_calendars',
    'gcalendar.calendar_tools.manage_calendar',
))
'''

POLICY16 = '''"""Fixture-only sixteen-tuple capability; NOT a default/product/release policy."""
from cercano_google_strict.upstream_strict import ToolSetPolicy
POLICY = ToolSetPolicy((
    'gtasks.tasks_tools.list_task_lists',
    'gtasks.tasks_tools.get_task_list',
    'gtasks.tasks_tools.manage_task_list',
    'gcalendar.calendar_tools.list_calendars',
    'gcalendar.calendar_tools.manage_calendar',
    'gdrive.drive_tools.search_drive_files',
    'gdocs.docs_tools.inspect_doc_structure',
    'gdocs.docs_tools.create_doc',
    'gdocs.docs_tools.find_and_replace_doc',
    'gsheets.sheets_tools.get_spreadsheet_info',
    'gsheets.sheets_tools.create_spreadsheet',
    'gslides.slides_tools.get_presentation',
    'gslides.slides_tools.create_presentation',
    'gmail.gmail_tools.search_gmail_messages',
    'gmail.gmail_tools.manage_gmail_label',
    'gmail.gmail_tools.send_gmail_message',
))
'''

@dataclass(frozen=True)
class Snapshot:
    name: str
    commit: str
    policy: str
    adapters: tuple[str, ...]

_ADAPTERS5 = ('private_admission.py', 'private_launcher.py', 'upstream_strict.py',
              'workspace_app.py', 'policy_tasks_calendar.py', 'policy_documents.py', 'policy_gmail.py')
ORIGINAL5 = Snapshot('original5', 'fdc9083533946ce82553721c136cee8c26736fea', POLICY, _ADAPTERS5)
SOURCE16 = Snapshot('source5b50eaccb8c2', '5b50eaccb8c2fa16ef03988cd2e07899d258f9e6',
                    POLICY16, _ADAPTERS5 + ('policy_single_operation.py',))
# Extend the exact sixteen-tool fixture, not a catalog read from current source.
POLICY17 = POLICY16.removesuffix('))\n').replace('sixteen-tuple', 'seventeen-tuple') + (
    "    'gdrive.drive_tools.update_drive_file',\n))\n"
)
SOURCE17 = Snapshot('sourcee811fce9c1e4', 'e811fce9c1e414858c6961558cede5c6ce738b72',
                    POLICY17, SOURCE16.adapters + ('policy_drive_metadata.py',))
SNAPSHOTS = (ORIGINAL5, SOURCE16, SOURCE17)

def select(name='original5'):
    matches = [s for s in SNAPSHOTS if type(name) is str and s.name == name]
    if len(matches) != 1:
        raise ValueError('unknown or ambiguous reviewed snapshot')
    return matches[0]
