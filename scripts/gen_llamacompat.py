#!/usr/bin/env python3
"""Regenerate llamacompat's supportedArches from the pinned llama.cpp arch table.

The compatibility gate in source/server/internal/llamacompat/arch.go must be
exactly the set of GGUF `general.architecture` names the pinned llama.cpp
build can load. That set is authoritative in the pinned build's
src/llama-arch.cpp `LLM_ARCH_NAMES` map, vendored byte-exact as
source/server/internal/llamacompat/testdata/llama-arch-1.2.0.cpp (llama.cpp
commit 7b923e60af99239b876f33c192b736623ab573cf, the shipped Homebrew 1.2.0
bottle build). This script regenerates the Go map between the BEGIN/END
GENERATED markers in arch.go so the gate can never drift from the build it
gates for.

Excluded from the generated set (documented, deliberate):
  - "clip"      — a dummy arch only used by llama-quantize, not loadable.
  - "(unknown)"  — sentinel value, not an architecture.

Usage:
  python3 scripts/gen_llamacompat.py              # rewrite arch.go in place
  python3 scripts/gen_llamacompat.py --stdout    # print the Go block only

Vendor-bump procedure (when the pinned llama.cpp build changes):
  1. Replace testdata/llama-arch-1.2.0.cpp with the new build's
     src/llama-arch.cpp (byte-exact copy) and update the fixture's sha256 in
     arch_table_test.go.
  2. Run this script; `go test ./internal/llamacompat/` must pass.
Fail-closed: exits nonzero on missing input, unparseable table, duplicate
names, or (in write mode) missing markers in arch.go.
"""

import argparse
import hashlib
import re
import sys
from pathlib import Path

REPO = Path(__file__).resolve().parents[1]
DEFAULT_INPUT = REPO / "source/server/internal/llamacompat/testdata/llama-arch-1.2.0.cpp"
DEFAULT_TARGET = REPO / "source/server/internal/llamacompat/arch.go"

BEGIN_MARKER = "// BEGIN GENERATED supportedArches — regenerate with scripts/gen_llamacompat.py"
END_MARKER = "// END GENERATED supportedArches"

# Deliberate exclusions: entries in LLM_ARCH_NAMES that are not loadable
# architectures for llama-server.
EXCLUDED = {
    "clip": "dummy arch, only used by llama-quantize",
    "(unknown)": "sentinel value, not an architecture",
}

ENTRY_RE = re.compile(r"\{\s*LLM_ARCH_([A-Z0-9_]+),\s*\"([^\"]+)\"")


def parse_arch_names(text: str) -> list:
    """Extract the (enum, name) pairs of the LLM_ARCH_NAMES map, in order."""
    start = text.find("LLM_ARCH_NAMES = {")
    if start < 0:
        raise ValueError("LLM_ARCH_NAMES map not found")
    end = text.find("};", start)
    if end < 0:
        raise ValueError("LLM_ARCH_NAMES map is not terminated by '};'")
    entries = ENTRY_RE.findall(text[start:end])
    if not entries:
        raise ValueError("LLM_ARCH_NAMES map has no entries")
    seen = set()
    for _, name in entries:
        if name in seen:
            raise ValueError(f"duplicate architecture name {name!r}")
        seen.add(name)
    return entries


def generate_block(input_path: Path) -> str:
    raw = input_path.read_bytes()
    entries = parse_arch_names(raw.decode("utf-8"))
    names = {name for _, name in entries}
    supported = [(enum, name) for enum, name in entries if name not in EXCLUDED]
    excluded = [name for name in EXCLUDED if name in names]
    if len(supported) == 0:
        raise ValueError("no supported architectures after exclusions")
    sha = hashlib.sha256(raw).hexdigest()
    # Note: the BEGIN marker line is emitted without a tab — rewrite_target
    # splices at the marker text, which sits after the file's own leading tab.
    lines = [
        BEGIN_MARKER,
        f"\t// Source: {input_path.name} (llama.cpp 7b923e60af99239b876f33c192b736623ab573cf,",
        f"\t// the pinned 1.2.0 Homebrew bottle build), sha256 {sha}.",
        f"\t// {len(entries)} table entries; {len(supported)} loadable architectures",
    ]
    for name in excluded:
        lines.append(f"\t// (excluded: {EXCLUDED[name]}).")
    # Pad keys to a common column so the emitted block is gofmt-stable:
    # regenerating must reproduce arch.go byte-for-byte.
    width = max(len(name) for _, name in supported)
    lines.extend(f'\t"{name}":' + " " * (width - len(name) + 1) + "{}," for _, name in supported)
    lines.append("\t" + END_MARKER)
    return "\n".join(lines) + "\n"


def rewrite_target(target: Path, block: str) -> None:
    text = target.read_text(encoding="utf-8")
    begin = text.find(BEGIN_MARKER)
    end = text.find(END_MARKER)
    if begin < 0 or end < 0 or end < begin:
        raise ValueError(f"generated markers not found in {target}")
    # Splice from the start of the BEGIN marker's line, normalizing its
    # indentation to a single tab — repeated regeneration must be
    # idempotent even if a previous edit left extra indentation.
    line_start = text.rfind("\n", 0, begin) + 1
    if text[line_start:begin].strip():
        raise ValueError("BEGIN marker must start its own line")
    # The markers live inside a map literal, so the remainder after END must
    # keep exactly one newline before the closing brace — collapse any blank
    # lines a previous edit left behind.
    rest = text[end + len(END_MARKER):]
    new_text = text[:line_start] + "\t" + block.rstrip("\n") + "\n" + rest.lstrip("\n")
    target.write_text(new_text, encoding="utf-8")


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--input", type=Path, default=DEFAULT_INPUT,
                    help="llama-arch.cpp to generate from")
    ap.add_argument("--stdout", action="store_true",
                    help="print the Go block instead of rewriting arch.go")
    args = ap.parse_args(argv)

    try:
        if not args.input.is_file():
            raise ValueError(f"input not found: {args.input}")
        block = generate_block(args.input)
        if args.stdout:
            sys.stdout.write(block)
        else:
            rewrite_target(DEFAULT_TARGET, block)
            sys.stderr.write(f"regenerated supportedArches in {DEFAULT_TARGET}\n")
    except (ValueError, OSError) as e:
        print(f"gen_llamacompat: {e}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
