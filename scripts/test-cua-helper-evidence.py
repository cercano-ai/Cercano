"""Offline metadata tests; CLI exercised in-process with synthetic files."""
from contextlib import redirect_stderr, redirect_stdout
import io
import json
import os
from pathlib import Path
import tempfile
import unittest

import cua_helper_evidence as evidence


class EvidenceTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.path = Path(directory.name) / "record.json"
        self.record = evidence.load()
        self.data = json.dumps(self.record).encode("utf-8")

    def test_reviewed_observations_are_separate_and_unqualified(self):
        self.assertEqual(self.record["source_observation"]["revision"],
                         "80687f6acf4be10997f1d80cd7db1cb974775d9d")
        self.assertEqual(self.record["historical_version_observation"]["version"], "0.59.1")
        self.assertEqual(self.record["candidate"]["platform"], "darwin-arm64")
        self.assertEqual(self.record["status"], "candidate-unqualified")
        self.assertTrue(all(value is None for value in self.record["release_evidence"].values()))

    def test_reject_promotions(self):
        claims = {
            "artifact_identity": "cua-helper.tar.gz",
            "artifact_pin": "0.59.1",
            "artifact_architecture": "arm64",
            "artifact_sha256": "a" * 64,
            "source_correspondence": self.record["source_observation"]["revision"],
            "licenses": ["MIT"],
            "notices": ["NOTICE"],
            "optional_component_exclusions": [],
        }
        for field, value in claims.items():
            with self.subTest(field=field):
                record = json.loads(self.data)
                record["release_evidence"][field] = value
                self.path.write_text(json.dumps(record), encoding="utf-8")
                with self.assertRaisesRegex(evidence.EvidenceError, rf"\.{field}: wrong type$"):
                    evidence.load(self.path)

    def test_closed_schema(self):
        for section, field, value, error in (
            (None, "schema_version", True, "wrong type"),
            (None, "schema_version", 1.0, "wrong type"),
            (None, "status", "qualified", "unexpected value"),
            (None, "qualified", True, "unknown fields"),
            ("candidate", "platform", "darwin-x64", "unexpected value"),
            ("candidate", "archive_architecture", "arm64", "unknown fields"),
            ("source_observation", "revision", "a" * 40, "unexpected value"),
            ("source_observation", "archive_sha256", "a" * 64, "unknown fields"),
            ("historical_version_observation", "version", "0.59.2", "unexpected value"),
            ("historical_version_observation", "evidence", "fake", "unexpected value"),
        ):
            with self.subTest(section=section, field=field, value=value):
                record = json.loads(self.data)
                target = record if section is None else record[section]
                target[field] = value
                self.path.write_text(json.dumps(record), encoding="utf-8")
                with self.assertRaisesRegex(evidence.EvidenceError, error):
                    evidence.load(self.path)
        del self.record["release_evidence"]["notices"]
        self.path.write_text(json.dumps(self.record), encoding="utf-8")
        with self.assertRaisesRegex(evidence.EvidenceError, "missing fields"):
            evidence.load(self.path)

    def test_read_bound_and_strict_json(self):
        self.path.write_bytes(self.data.ljust(evidence.MAX_BYTES, b" "))
        self.assertEqual(evidence.load(self.path), self.record)
        for data, error in (
            (self.data.ljust(evidence.MAX_BYTES + 1, b" "), "record exceeds byte limit"),
            (b"\xff", "invalid UTF-8 JSON"),
            (b"{", "invalid UTF-8 JSON"),
            (b'{"candidate":{"x":1,"\\u0078":1}}', "duplicate JSON key"),
            (b'{"schema_version":1,"schema_version":1}', "duplicate JSON key"),
            (b'{"schema_version":NaN}', "invalid JSON constant"),
            (b"[]", "record: wrong type"),
        ):
            with self.subTest(error=error):
                self.path.write_bytes(data)
                with self.assertRaises(evidence.EvidenceError) as caught:
                    evidence.load(self.path)
                self.assertEqual(str(caught.exception), error)
        self.path.write_bytes(b"[" * 3000 + b"]" * 3000)
        with self.assertRaisesRegex(evidence.EvidenceError, "invalid UTF-8 JSON|record: wrong type"):
            evidence.load(self.path)

    @unittest.skipUnless(hasattr(os, "mkfifo"), "requires a named pipe")
    def test_reject_nonregular_input_without_blocking(self):
        os.mkfifo(self.path)
        with self.assertRaisesRegex(evidence.EvidenceError, "regular file"):
            evidence.load(self.path)

    def test_cli_exit_status_and_static_output(self):
        def run(args):
            out, err = io.StringIO(), io.StringIO()
            with redirect_stdout(out), redirect_stderr(err):
                try:
                    code = evidence.main(args)
                except SystemExit as exc:
                    code = exc.code
            return code, out.getvalue(), err.getvalue()

        self.assertEqual(run([]), (0, "cua helper evidence metadata valid; not release-qualified\n", ""))
        self.assertEqual(run(["--require-qualified"]),
                         (3, "", "cua helper evidence: not release-qualified\n"))
        self.assertEqual(run([str(self.path)]), (1, "", "cua helper evidence: cannot read record\n"))
        self.path.write_bytes(b'{"untrusted name":1}')
        self.assertEqual(run(["--require-qualified", str(self.path)]),
                         (1, "", "cua helper evidence: record: unknown fields\n"))
        self.assertEqual(run(["--untrusted-flag"]), (2, "", "cua helper evidence: invalid arguments\n"))


if __name__ == "__main__":
    unittest.main()
