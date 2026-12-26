#!/usr/bin/env python3
"""Tests for scripts/gen_llamacompat.py — the llamacompat gate generator.

Covers the behaviors that keep the gate honest:
  - generation from the real vendored fixture produces the documented count
    and includes/excludes the audit's key arch names;
  - arch.go's live region matches regeneration (no drift);
  - fail-closed: missing input, unparseable table, duplicate names, and a
    target without markers all refuse instead of writing.
"""

import importlib.util
import subprocess
import sys
import tempfile
from pathlib import Path

REPO = Path(__file__).resolve().parents[1]
SCRIPT = REPO / "scripts/gen_llamacompat.py"
FIXTURE = REPO / "source/server/internal/llamacompat/testdata/llama-arch-1.2.0.cpp"
ARCH_GO = REPO / "source/server/internal/llamacompat/arch.go"

spec = importlib.util.spec_from_file_location("gen_llamacompat", SCRIPT)
mod = importlib.util.module_from_spec(spec)
spec.loader.exec_module(mod)

failures = []


def check(name, cond, detail=""):
    if cond:
        print(f"ok - {name}")
    else:
        print(f"FAIL - {name}: {detail}")
        failures.append(name)


def run(*args):
    return subprocess.run([sys.executable, str(SCRIPT), *args],
                          capture_output=True, text=True)


# 1. Real fixture generation: documented count and audit-pinned names.
block = mod.generate_block(FIXTURE)
count = block.count("{},")
check("real fixture yields 187 supported arches", count == 187, f"got {count}")
for name in ("qwen3next", "qwen35", "gpt-oss", "modern-bert", "nomic-bert-moe"):
    check(f"generated set includes {name}", f'"{name}":' in block)
for name in ("mistral", "mixtral", "nemochonk"):
    check(f"generated set excludes {name}", f'"{name}":' not in block)
check("clip documented as excluded", "excluded: dummy arch" in block)
check("unknown sentinel documented as excluded", "excluded: sentinel value" in block)

# 2. arch.go's live region equals regeneration (the Go test also enforces
# set equality, but this catches formatting/mark drift too).
live = ARCH_GO.read_text()
check("arch.go region matches regeneration", block in live,
      "run: python3 scripts/gen_llamacompat.py")

# 3. Fail-closed: missing input.
r = run("--input", "/nonexistent/llama-arch.cpp")
check("missing input refuses", r.returncode != 0 and "not found" in r.stderr)

# 4. Fail-closed: unparseable input.
with tempfile.TemporaryDirectory() as td:
    bad = Path(td) / "bad.cpp"
    bad.write_text("int main() { return 0; }\n")
    r = run("--input", str(bad))
    check("unparseable table refuses", r.returncode != 0 and "LLM_ARCH_NAMES" in r.stderr)

    # 5. Fail-closed: duplicate names.
    dup = Path(td) / "dup.cpp"
    dup.write_text(
        'static const std::map<llm_arch, const char *> LLM_ARCH_NAMES = {\n'
        '    { LLM_ARCH_LLAMA, "llama" },\n'
        '    { LLM_ARCH_LLAMA2, "llama" },\n'
        '};\n')
    r = run("--input", str(dup))
    check("duplicate names refuse", r.returncode != 0 and "duplicate" in r.stderr)

    # 6. Fail-closed: rewrite_target refuses a target without markers.
    stripped = Path(td) / "no_markers.go"
    stripped.write_text("package llamacompat\n\nvar supportedArches = map[string]struct{}{}\n")
    try:
        mod.rewrite_target(stripped, block)
        check("rewrite without markers refuses", False, "no ValueError raised")
    except ValueError:
        check("rewrite without markers refuses", True)

if failures:
    print(f"\n{len(failures)} check(s) failed")
    sys.exit(1)
print("\nall checks passed")
