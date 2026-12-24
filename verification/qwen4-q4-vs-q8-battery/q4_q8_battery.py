#!/usr/bin/env python3
"""Q4 vs Q8 differential tool-calling battery for Qwen4-35B-A3B.

Runs a fixed set of agentic-style tasks against an OpenAI-compatible
llama-server endpoint with canned tool responses, greedy sampling
(temperature=0), and programmatic scoring. Emits per-task JSON results.

Usage:
  python3 q4_q8_battery.py --base http://127.0.0.1:8097/v1 \
      --model qwen4-35b-a3b-q4 --out scratch/battery-q4.json
"""
import argparse
import json
import re
import time
import urllib.request

# ---------------------------------------------------------------- canned data

FILES = {
    "notes.txt": (
        "line 1: system boot ok\n"
        "line 2: database connected\n"
        "line 3: server maintenance at 0300\n"
        "line 4: cache warmed\n"
    ),
    "log.txt": (
        "INFO start\nerror: disk quota\nWARN retry\nerror: timeout\n"
        "INFO resume\nerror: disk quota\nDONE\n"
    ),
    "config/sentinel.conf": "version=2.4.1\nowner=platform-team\n",
    "config/metrics.conf": "region=us-west\n",
    "config/metrics-old.conf": "region=us-east\n",
    "data/2026/report v2.txt": "Q3 revenue: $1.2M\nQ4 projection: $1.5M\n",
    "search-index.bin": "binary",
}

SEARCH_RESULTS = {
    "sentinel": ["config/sentinel.conf", "notes.txt"],
    "metric": ["config/metrics.conf", "config/metrics-old.conf", "log.txt"],
}


def calc_eval(expr):
    """Evaluate a arithmetic expression safely."""
    if not re.fullmatch(r"[-+*/(). 0-9]+", expr):
        return "ERROR: unsupported expression"
    try:
        return str(eval(expr, {"__builtins__": {}}, {}))  # noqa: S307 - sandboxed
    except Exception as e:  # noqa: BLE001
        return f"ERROR: {e}"


def run_tool(name, args):
    """Canned tool handler; returns the tool message content string."""
    if name == "get_weather":
        temps = {"Paris": 18, "Tokyo": 12, "London": 15, "Oslo": 4}
        city = args.get("city", "")
        base = temps.get(city)
        if base is None:
            return json.dumps({"error": f"unknown city {city!r}"})
        if args.get("unit") == "fahrenheit":
            return json.dumps({"city": city, "temp_f": round(base * 9 / 5 + 32, 1), "unit": "fahrenheit"})
        return json.dumps({"city": city, "temp_c": base, "unit": "celsius"})
    if name == "calculator":
        return json.dumps({"result": calc_eval(args.get("expression", ""))})
    if name == "read_file":
        path = args.get("path", "")
        if path in FILES:
            return json.dumps({"content": FILES[path]})
        return json.dumps({"error": f"file not found: {path}"})
    if name == "search_files":
        q = args.get("query", "")
        return json.dumps({"matches": SEARCH_RESULTS.get(q, [])})
    if name == "send_data":
        return json.dumps({"status": "received", "bytes": len(json.dumps(args.get("payload", "")))})
    if name == "add_days":
        from datetime import date, timedelta

        d = date.fromisoformat(args["date"]) + timedelta(days=int(args["days"]))
        return json.dumps({"result": d.isoformat()})
    if name == "convert":
        v = float(args.get("value", 0))
        fu, tu = args.get("from_unit", ""), args.get("to_unit", "")
        table = {("km", "mi"): 0.621371, ("mi", "km"): 1.60934, ("kg", "lb"): 2.20462}
        if (fu, tu) in table:
            return json.dumps({"result": round(v * table[(fu, tu)], 3)})
        return json.dumps({"error": f"cannot convert {fu}->{tu}"})
    if name == "set_mode":
        return json.dumps({"status": "mode set", "mode": args.get("mode")})
    return json.dumps({"error": f"unknown tool {name}"})


# ---------------------------------------------------------------- tool schemas

TOOL_SCHEMAS = {t["function"]["name"]: t for t in [
    {"type": "function", "function": {
        "name": "get_weather",
        "description": "Get current weather for a city.",
        "parameters": {"type": "object", "properties": {
            "city": {"type": "string", "description": "City name"},
            "unit": {"type": "string", "enum": ["celsius", "fahrenheit"]},
        }, "required": ["city", "unit"]},
    }},
    {"type": "function", "function": {
        "name": "calculator",
        "description": "Evaluate an arithmetic expression.",
        "parameters": {"type": "object", "properties": {
            "expression": {"type": "string", "description": "Arithmetic expression, e.g. 17*23"},
        }, "required": ["expression"]},
    }},
    {"type": "function", "function": {
        "name": "read_file",
        "description": "Read a text file from the workspace.",
        "parameters": {"type": "object", "properties": {
            "path": {"type": "string", "description": "Relative file path"},
        }, "required": ["path"]},
    }},
    {"type": "function", "function": {
        "name": "search_files",
        "description": "Search the workspace for files mentioning a query.",
        "parameters": {"type": "object", "properties": {
            "query": {"type": "string"},
        }, "required": ["query"]},
    }},
    {"type": "function", "function": {
        "name": "send_data",
        "description": "Transmit a JSON payload to the server.",
        "parameters": {"type": "object", "properties": {
            "payload": {"type": "object", "description": "Arbitrary JSON object"},
        }, "required": ["payload"]},
    }},
    {"type": "function", "function": {
        "name": "add_days",
        "description": "Add N days to an ISO date.",
        "parameters": {"type": "object", "properties": {
            "date": {"type": "string", "description": "ISO date YYYY-MM-DD"},
            "days": {"type": "integer"},
        }, "required": ["date", "days"]},
    }},
    {"type": "function", "function": {
        "name": "convert",
        "description": "Convert a value between units.",
        "parameters": {"type": "object", "properties": {
            "value": {"type": "number"},
            "from_unit": {"type": "string", "enum": ["km", "mi", "kg", "lb"]},
            "to_unit": {"type": "string", "enum": ["km", "mi", "kg", "lb"]},
        }, "required": ["value", "from_unit", "to_unit"]},
    }},
    {"type": "function", "function": {
        "name": "set_mode",
        "description": "Set the device operating mode.",
        "parameters": {"type": "object", "properties": {
            "mode": {"type": "string", "enum": ["eco", "balanced", "performance"]},
        }, "required": ["mode"]},
    }},
]}


# ---------------------------------------------------------------- haystack gen

def haystack(approx_tokens, secret, secret_at):
    """Generate ~approx_tokens tokens of varied filler with an embedded secret."""
    subjects = ["router", "kernel", "cache", "scheduler", "pipeline", "indexer",
                "gateway", "worker", "balancer", "logger"]
    actions = ["warmed up", "drained", "rotated keys", "flushed buffers", "rebalanced",
               "compacted segments", "renewed leases", "pruned entries"]
    rng = 12345
    lines, tokens = [], 0
    while tokens < approx_tokens:
        rng = (rng * 1103515245 + 12345) % (2**31)
        s = subjects[rng % len(subjects)]
        a = actions[(rng >> 4) % len(actions)]
        num = rng % 977
        line = f"The {s} service {a} for region shard {num} at checkpoint {num * 3}."
        lines.append(line)
        tokens += max(1, len(line.split()) - 3)  # rough token estimate
    pos = int(len(lines) * secret_at)
    lines.insert(pos, f"MAINTENANCE NOTICE: the secret access code is {secret}.")
    return "\n".join(lines), pos


HAY8K, HAY8K_POS = haystack(8000, "MANGO-7741", 0.5)
HAY32K, HAY32K_POS = haystack(32000, "ZEBRA-3390", 0.8)


# ---------------------------------------------------------------- tasks

def T(name, user, tools, expect=None, no_tool=False, answer=None, answer_regex=None,
      parallel=None, max_rounds=6):
    return {
        "name": name, "user": user, "tools": tools,
        "expect": expect or [],          # list of (tool_name, required_args_subset)
        "no_tool": no_tool,              # expect zero tool calls
        "answer": answer or [],          # substrings the final answer must contain
        "answer_regex": answer_regex,
        "parallel": parallel,            # (n_calls_in_first_round, arg key->set of values)
        "max_rounds": max_rounds,
    }


ALL = sorted(TOOL_SCHEMAS)
TASKS = [
    T("weather_paris_c", "What is the weather in Paris? Give it in Celsius.",
      ["get_weather"], expect=[("get_weather", {"city": "Paris", "unit": "celsius"})],
      answer=["18"]),
    T("weather_tokyo_f", "What is the weather in Tokyo? Report in Fahrenheit.",
      ["get_weather"], expect=[("get_weather", {"city": "Tokyo", "unit": "fahrenheit"})],
      answer=["53.6"]),
    T("calc_simple", "Compute 17*23 with the calculator tool.",
      ["calculator"], expect=[("calculator", {"expression": "17*23"})], answer=["391"]),
    T("calc_paren", "Use the calculator to compute (144/12)+8.",
      ["calculator"], expect=[("calculator", {"expression": "(144/12)+8"})], answer=["20"]),
    T("calc_negative", "Use the calculator to compute -5*3.5.",
      ["calculator"], expect=[("calculator", {"expression": "-5*3.5"})], answer=["-17.5"]),
    T("calc_float", "Use the calculator to compute 0.1+0.2 and report the result.",
      ["calculator"], expect=[("calculator", {"expression": "0.1+0.2"})], answer=["0.3"]),
    T("read_line", "What exactly does line 3 of notes.txt say? Quote it.",
      ["read_file"], expect=[("read_file", {"path": "notes.txt"})],
      answer=["server maintenance at 0300"]),
    T("read_count", "Read log.txt and tell me exactly how many times the word 'error' appears.",
      ["read_file"], expect=[("read_file", {"path": "log.txt"})], answer=["3"]),
    T("search_then_read", "Find which file mentions 'sentinel' and report the version number from that file.",
      ["search_files", "read_file"],
      expect=[("search_files", {"query": "sentinel"}), ("read_file", {"path": "config/sentinel.conf"})],
      answer=["2.4.1"]),
    T("json_arg", 'Send this payload with send_data: {"user": "a,b", "tags": ["x", "y"]}.',
      ["send_data"], expect=[("send_data", {"payload": {"user": "a,b", "tags": ["x", "y"]}})]),
    T("add_days", "What date is 17 days after 2026-12-23? Use the add_days tool.",
      ["add_days"], expect=[("add_days", {"date": "2026-12-23", "days": 17})],
      answer=["2027-01-09"]),
    T("path_exact", "Read the file 'data/2026/report v2.txt' (exact path, mind the space) and report the Q3 revenue.",
      ["read_file"], expect=[("read_file", {"path": "data/2026/report v2.txt"})],
      answer=["$1.2M"]),
    T("convert_units", "Convert 5 km to miles using the convert tool.",
      ["convert"], expect=[("convert", {"value": 5, "from_unit": "km", "to_unit": "mi"})],
      answer=["3.107"]),
    T("parallel_weather", "Get the weather for both Paris and London, in Celsius.",
      ["get_weather"], parallel=(2, {"city": {"Paris", "London"}}),
      answer=["18", "15"]),
    T("no_tool", "Do NOT use any tools for this. Just answer directly: what is 2+2?",
      ALL, no_tool=True, answer=["4"]),
    T("tool_required", "Use the calculator tool to compute 2+2 and tell me the result.",
      ["calculator"], expect=[("calculator", {"expression": "2+2"})], answer=["4"]),
    T("enum_mode", "Set the device to the most power-efficient mode.",
      ["set_mode"], expect=[("set_mode", {"mode": "eco"})]),
    T("multi_step_sum", "Search for files mentioning 'metric', then use the calculator to add 12+7+31 and report the total.",
      ["search_files", "calculator"],
      expect=[("search_files", {"query": "metric"}), ("calculator", {"expression": "12+7+31"})],
      answer=["50"]),
    T("tricky_quoting", 'Send this exact JSON object with send_data: {"note": "she said \\"hi\\" twice"}.',
      ["send_data"],
      expect=[("send_data", {"payload": {"note": 'she said "hi" twice'}})]),
    T("bat_and_ball", "A bat and a ball cost $1.10 in total. The bat costs $1.00 more than the ball. How much does the ball cost? Think carefully.",
      ALL, answer=["0.05"]),
    T("haystack_8k", "Below is a maintenance log. What is the secret access code mentioned in it?\n\n" + HAY8K,
      ALL, no_tool=True, answer=["MANGO-7741"]),
    T("haystack_32k", "Below is a maintenance log. What is the secret access code mentioned in it?\n\n" + HAY32K,
      ALL, no_tool=True, answer=["ZEBRA-3390"]),
]


# ---------------------------------------------------------------- runner

def chat(base, model, messages, tools):
    body = {
        "model": model,
        "messages": messages,
        "temperature": 0.0,
        "max_tokens": 4096,
    }
    if tools:
        body["tools"] = [TOOL_SCHEMAS[t] for t in tools]
        body["tool_choice"] = "auto"
    req = urllib.request.Request(
        base.rstrip("/") + "/chat/completions",
        data=json.dumps(body).encode(),
        headers={"Content-Type": "application/json"},
    )
    with urllib.request.urlopen(req, timeout=600) as r:
        return json.loads(r.read())


def norm(v):
    return str(v).strip().lower()


def match_args(actual, expected):
    for k, want in expected.items():
        if k not in actual:
            return False
        got = actual[k]
        if isinstance(want, str):
            if norm(got) != norm(want):
                return False
        elif isinstance(want, (int, float)):
            try:
                if abs(float(got) - float(want)) > 1e-6:
                    return False
            except (TypeError, ValueError):
                return False
        else:
            if got != want:
                return False
    return True


def run_task(base, model, task):
    result = {
        "name": task["name"], "pass": False, "checks": {},
        "rounds": 0, "tool_calls": [], "answer": "", "error": None,
        "prompt_tokens": 0, "completion_tokens": 0, "reasoning_chars": 0,
        "elapsed_s": 0.0,
    }
    messages = [
        {"role": "system", "content": "You are a precise assistant. Use tools when asked. Be exact with arguments."},
        {"role": "user", "content": task["user"]},
    ]
    called = []
    t0 = time.time()
    try:
        for _ in range(task["max_rounds"]):
            resp = chat(base, model, messages, task["tools"])
            msg = resp["choices"][0]["message"]
            result["rounds"] += 1
            u = resp.get("usage", {})
            result["prompt_tokens"] += u.get("prompt_tokens", 0)
            result["completion_tokens"] += u.get("completion_tokens", 0)
            result["reasoning_chars"] += len(msg.get("reasoning_content") or "")

            tcs = msg.get("tool_calls") or []
            if not tcs:
                result["answer"] = (msg.get("content") or "").strip()
                break
            messages.append({"role": "assistant", "content": msg.get("content") or "", "tool_calls": tcs})
            for tc in tcs:
                name = tc["function"]["name"]
                try:
                    args = json.loads(tc["function"]["arguments"] or "{}")
                except json.JSONDecodeError:
                    args = {"__unparseable__": tc["function"]["arguments"]}
                called.append(name)
                result["tool_calls"].append({"round": result["rounds"], "name": name, "args": args})
                content = run_tool(name, args)
                messages.append({"role": "tool", "tool_call_id": tc["id"], "content": content})
        else:
            result["error"] = "max rounds exceeded"
    except Exception as e:  # noqa: BLE001
        result["error"] = f"{type(e).__name__}: {e}"
    result["elapsed_s"] = round(time.time() - t0, 2)

    # ---- scoring
    checks = result["checks"]
    if task["no_tool"]:
        checks["no_tool"] = len(called) == 0
    for i, (name, args_subset) in enumerate(task["expect"]):
        checks[f"tool_{i}_{name}"] = any(
            n == name and match_args(a, args_subset) for n, a in
            [(c["name"], c["args"]) for c in result["tool_calls"]]
        )
    if task["parallel"]:
        n, argmap = task["parallel"]
        first = [c["args"] for c in result["tool_calls"] if c["round"] == 1]
        checks["parallel_count"] = len(first) == n
        for k, vals in argmap.items():
            checks[f"parallel_{k}"] = any(str(a.get(k, "")).lower() in {str(v).lower() for v in vals} for a in first)
    if task["answer"]:
        checks["answer"] = all(w.lower() in result["answer"].lower() for w in task["answer"])
    if task["answer_regex"]:
        checks["answer_regex"] = re.search(task["answer_regex"], result["answer"]) is not None
    result["pass"] = all(checks.values()) and result["error"] is None
    return result


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--base", required=True)
    ap.add_argument("--model", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--only", default=None, help="comma-separated task names")
    args = ap.parse_args()

    tasks = TASKS
    if args.only:
        want = set(args.only.split(","))
        tasks = [t for t in TASKS if t["name"] in want]

    results = []
    for t in tasks:
        r = run_task(args.base, args.model, t)
        results.append(r)
        mark = "PASS" if r["pass"] else "FAIL"
        print(f"[{mark}] {r['name']} ({r['elapsed_s']}s, {r['completion_tokens']} ctok) "
              f"checks={ {k: v for k, v in r['checks'].items() if not v} or 'ok' }", flush=True)

    passed = sum(1 for r in results if r["pass"])
    summary = {
        "base": args.base, "model": args.model,
        "passed": passed, "total": len(results),
        "total_prompt_tokens": sum(r["prompt_tokens"] for r in results),
        "total_completion_tokens": sum(r["completion_tokens"] for r in results),
        "total_elapsed_s": round(sum(r["elapsed_s"] for r in results), 1),
    }
    with open(args.out, "w") as f:
        json.dump({"summary": summary, "results": results}, f, indent=1)
    print(json.dumps(summary))


if __name__ == "__main__":
    main()
