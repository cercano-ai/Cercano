"""Offline Phase 4 metadata gate; does not inspect or qualify Cua artifacts."""
import argparse
import json
import os
from pathlib import Path
import stat

DEFAULT_RECORD = Path(__file__).absolute().parents[1] / "release/cua/macos-helper.evidence.json"
MAX_BYTES = 8192

_PROGRESS = (
    "efforts/cua-computer-use-integration/local-progress.md"
    "#source-grounded-click-construction-and-explicit-subprocess-environment"
)
# Closed v1 schema: only the reviewed observations are allowed. No provision
# for qualifying new evidence until its collection and review are defined.
_SCHEMA = {
    "schema_version": 1,
    "status": "candidate-unqualified",
    "candidate": {"component": "cua-helper", "platform": "darwin-arm64"},
    "source_observation": {
        "revision": "80687f6acf4be10997f1d80cd7db1cb974775d9d",
        "evidence": _PROGRESS,
    },
    "historical_version_observation": {"version": "0.59.1", "evidence": _PROGRESS},
    "release_evidence": dict.fromkeys((
        "artifact_identity", "artifact_pin", "artifact_architecture", "artifact_sha256",
        "source_correspondence", "licenses", "notices", "optional_component_exclusions",
    )),
}


class EvidenceError(ValueError):
    """Record validation failure with a diagnostic independent of input text."""


def _unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise EvidenceError("duplicate JSON key")
        result[key] = value
    return result


def _reject_constant(_value):
    raise EvidenceError("invalid JSON constant")


def _validate(value, expected, field):
    if type(value) is not type(expected):
        raise EvidenceError(f"{field}: wrong type")
    if isinstance(expected, dict):
        if value.keys() - expected.keys():
            raise EvidenceError(f"{field}: unknown fields")
        if expected.keys() - value.keys():
            raise EvidenceError(f"{field}: missing fields")
        for key, child in expected.items():
            _validate(value[key], child, f"{field}.{key}")
    elif value != expected:
        raise EvidenceError(f"{field}: unexpected value")


def load(path=DEFAULT_RECORD):
    """Read only bounded UTF-8 JSON metadata and enforce the closed schema."""
    # Nonblocking open prevents a named pipe from blocking before fstat.
    def opener(name, flags):
        return os.open(name, flags | getattr(os, "O_NONBLOCK", 0))

    try:
        with open(path, "rb", opener=opener) as stream:
            if not stat.S_ISREG(os.fstat(stream.fileno()).st_mode):
                raise EvidenceError("record must be a regular file")
            data = stream.read(MAX_BYTES + 1)
    except OSError:
        raise EvidenceError("cannot read record") from None
    if len(data) > MAX_BYTES:
        raise EvidenceError("record exceeds byte limit")
    try:
        record = json.loads(data.decode("utf-8"), object_pairs_hook=_unique_object,
                            parse_constant=_reject_constant)
    except EvidenceError:
        raise
    except (ValueError, RecursionError):
        raise EvidenceError("invalid UTF-8 JSON") from None
    _validate(record, _SCHEMA, "record")
    return record


class _Parser(argparse.ArgumentParser):
    def error(self, _message):
        self.exit(2, "cua helper evidence: invalid arguments\n")


def main(argv=None):
    parser = _Parser(prog="cua_helper_evidence.py", description=__doc__, allow_abbrev=False)
    parser.add_argument("record", nargs="?", type=Path, default=DEFAULT_RECORD)
    parser.add_argument("--require-qualified", action="store_true",
                        help="fail unless release-qualified (v1 cannot qualify a record)")
    args = parser.parse_args(argv)
    try:
        load(args.record)
    except EvidenceError as exc:
        parser.exit(1, f"cua helper evidence: {exc}\n")
    if args.require_qualified:
        parser.exit(3, "cua helper evidence: not release-qualified\n")
    print("cua helper evidence metadata valid; not release-qualified")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
