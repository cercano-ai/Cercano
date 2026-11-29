"""Offline stdlib-only evidence for the inactive document policy validator.

Loads only the local policy file; never imports upstream or executes a client.
"""
import importlib.util
import json
from pathlib import Path
import sys
import unittest


_SPEC = importlib.util.spec_from_file_location(
    "_document_policy_under_test", Path(__file__).with_name("policy_documents.py")
)
policy = importlib.util.module_from_spec(_SPEC)
sys.modules[_SPEC.name] = policy
_SPEC.loader.exec_module(policy)

DRIVE = "gdrive.drive_tools.search_drive_files"
DOCS = "gdocs.docs_tools.create_doc"
SHEETS = "gsheets.sheets_tools.create_spreadsheet"
SLIDES = "gslides.slides_tools.create_presentation"


class DocumentPolicyTests(unittest.TestCase):
    def wire(self, selected):
        call = selected.calls[0]
        return dict(source=call.source, binding=call.binding, method=call.method,
                    origin=call.origin, path=call.path,
                    query=json.loads(call.query_json), body=json.loads(call.body_json))

    def accepted(self, selected):
        self.assertIs(policy.validate_call(selected, **self.wire(selected)), True)

    def test_drive_supported_search(self):
        selected = policy.preflight(DRIVE, {"query": "quarterly report", "detailed": False})
        call = selected.calls[0]
        self.assertEqual((call.method, call.origin, call.path),
                         ("GET", "https://www.googleapis.com", "/drive/v3/files"))
        self.assertEqual(json.loads(call.query_json)["q"],
                         "(fullText contains 'quarterly report') and trashed=false")
        self.assertEqual(selected.bindings[0].scopes, (policy.SCOPE + "drive.readonly",))
        self.accepted(selected)
        self.assertEqual(policy.advance(selected, {"files": []}).calls, ())

    def test_docs_supported_create_and_content(self):
        selected = policy.preflight(DOCS, {"title": "Recovery", "content": "Hello"})
        self.assertEqual(selected.calls[0].path, "/v1/documents")
        self.assertEqual(json.loads(selected.calls[0].body_json), {"title": "Recovery"})
        self.accepted(selected)
        selected = policy.advance(selected, {"documentId": "doc_1"})
        self.assertEqual(selected.calls[0].path, "/v1/documents/doc_1:batchUpdate")
        self.assertEqual(json.loads(selected.calls[0].body_json),
                         {"requests": [{"insertText": {"location": {"index": 1}, "text": "Hello"}}]})
        self.accepted(selected)
        self.assertEqual(policy.advance(selected, {}).calls, ())

    def test_sheets_supported_create(self):
        selected = policy.preflight(SHEETS, {"title": "Recovery", "sheet_names": ["Data"]})
        self.assertEqual(selected.calls[0].path, "/v4/spreadsheets")
        self.assertEqual(json.loads(selected.calls[0].body_json),
                         {"properties": {"title": "Recovery"},
                          "sheets": [{"properties": {"title": "Data"}}]})
        self.accepted(selected)
        done = policy.advance(selected, {"spreadsheetId": "sheet_1"})
        self.assertEqual((done.calls, done.created_id), ((), "sheet_1"))

    def test_slides_supported_create(self):
        selected = policy.preflight(SLIDES, {"title": "Recovery"})
        self.assertEqual((selected.calls[0].origin, selected.calls[0].path),
                         ("https://slides.googleapis.com", "/v1/presentations"))
        self.assertEqual(json.loads(selected.calls[0].body_json), {"title": "Recovery"})
        self.accepted(selected)
        done = policy.advance(selected, {"presentationId": "deck_1"})
        self.assertEqual((done.calls, done.created_id), ((), "deck_1"))

    def test_optional_folder_scopes_selected_before_creation(self):
        for tool, primary in ((DOCS, "documents"), (SHEETS, "spreadsheets")):
            scopes = {policy.SCOPE + primary}
            drive = {policy.SCOPE + "drive.file"}
            for folder in ("root", "", None):
                with self.subTest(tool=tool, folder=folder):
                    root = policy.preflight(tool, {"title": "Root", "folder_id": folder})
                    self.assertEqual(len(root.bindings), 1)
                    self.assertEqual(root.dependencies, ())
                    self.assertTrue(root.scopes_satisfied(scopes, scopes))
            with self.subTest(tool=tool, folder="folder_1"):
                placed = policy.preflight(tool, {"title": "Placed", "folder_id": "folder_1"})
                self.assertEqual(placed.phase, "placement-created")
                self.assertEqual(placed.bindings[1], policy.Binding(
                    "placement_drive", "drive", "v3", (policy.SCOPE + "drive.file",)))
                self.assertEqual(placed.dependencies,
                                 ("gdrive.drive_helpers.place_created_file_in_folder",))
                self.assertFalse(placed.scopes_satisfied(scopes, scopes))
                self.assertFalse(placed.scopes_satisfied(scopes | drive, scopes))
                self.assertFalse(placed.scopes_satisfied(scopes, scopes | drive))
                self.assertTrue(placed.scopes_satisfied(scopes | drive, scopes | drive))
                self.assertEqual(len(placed.calls), 1)
                self.accepted(placed)

    def test_unknown_tools_rejected(self):
        for tool in ("unknown", "create_doc", DOCS + ".evil", "gdocs.docs_tools.batch_update_doc", None):
            with self.subTest(tool=tool), self.assertRaises(policy.Deferred):
                policy.preflight(tool, {})

    def test_identity_service_and_unknown_argument_injections_rejected(self):
        for tool, arguments in ((DRIVE, {"query": "report"}),
                                (DOCS, {"title": "Doc"}),
                                (SHEETS, {"title": "Sheet"}),
                                (SLIDES, {"title": "Deck"})):
            for key in ("user_google_email", "service", "credentials", "identity", "unknown"):
                with self.subTest(tool=tool, key=key), self.assertRaises(policy.Deferred):
                    policy.preflight(tool, dict(arguments, **{key: "injected"}))

    def test_media_export_tools_and_arguments_rejected(self):
        for tool in ("gdrive.drive_tools.export_drive_file", "gdrive.drive_tools.download_drive_file",
                     "gdocs.docs_tools.export_doc", "gslides.slides_tools.export_presentation"):
            with self.subTest(tool=tool), self.assertRaises(policy.Deferred):
                policy.preflight(tool, {"file_id": "file_1"})
        for key in ("media_body", "uploadType", "download_path", "export_mime_type"):
            with self.subTest(key=key), self.assertRaises(policy.Deferred):
                policy.preflight(DOCS, {"title": "Doc", key: "injected"})

    def test_hostile_identifiers_and_search_queries_rejected(self):
        for value in ("../outside", "a/b", "https://evil.invalid", "id?alt=media", "id%2fexport", "id\n"):
            with self.subTest(identifier=value), self.assertRaises(policy.Rejected):
                policy.preflight("gdocs.docs_tools.inspect_doc_structure", {"document_id": value})
            with self.subTest(folder=value), self.assertRaises(policy.Rejected):
                policy.preflight(DOCS, {"title": "Doc", "folder_id": value})
        for query in ("x' or trashed=true", "'root' in parents", "name contains 'secret'",
                      "report&alt=media", "report\n", "", "https://evil.invalid"):
            with self.subTest(query=query), self.assertRaises(policy.Rejected):
                policy.preflight(DRIVE, {"query": query})

    def test_exact_call_rejects_hostile_destination_query_and_media(self):
        selected = policy.preflight(DRIVE, {"query": "report"})
        original = self.wire(selected)
        changes = [
            {"origin": "https://evil.invalid"},
            {"origin": "http://www.googleapis.com"},
            {"origin": "https://www.googleapis.com.evil.invalid"},
            {"path": "/drive/v3/files/file_1/export"},
            {"path": "/drive/v3/files?alt=media"},
            {"method": "POST"}, {"source": "untrusted.py:1"},
            {"binding": "attacker_service"}, {"body": {"export": True}},
        ]
        for key, value in (("alt", "media"), ("q", "trashed=true"),
                           ("redirect_uri", "https://evil.invalid"), ("fields", "*")):
            changes.append({"query": dict(original["query"], **{key: value})})
        for change in changes:
            with self.subTest(change=change), self.assertRaises(policy.Rejected):
                policy.validate_call(selected, **dict(original, **change))
        self.accepted(selected)  # Failed validation must not mutate the selection.


if __name__ == "__main__":
    unittest.main(verbosity=2)
