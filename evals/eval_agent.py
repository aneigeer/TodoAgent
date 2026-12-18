#!/usr/bin/env python3
"""
TodoAgent Agent & Guardrail Evaluation Driver (Real C# Execution + Semantic Assertions).

Invokes the compiled C# TodoAgent.McpServer (--eval-agent) to execute:
  1. REAL C# ActionPlanValidator guardrail suite against live SQLite tasks (9 cases).
  2. REAL C# TaskPlanningAgent / AgentLoopRunner + SEMANTIC ASSERTIONS + SQLite ApplyPlan + Undo
     (offline Demo mode in CI, or --live against any OpenAI-compatible API such as DeepSeek).
"""

from __future__ import annotations

import argparse
import json
import os
import shutil
import subprocess
import sys
from pathlib import Path

def resolve_dotnet() -> str:
    env_dotnet = os.environ.get("DOTNET_BIN")
    if env_dotnet and Path(env_dotnet).exists():
        return env_dotnet
    user_local = Path.home() / "AppData" / "Local" / "Microsoft" / "dotnet" / "dotnet.exe"
    if user_local.exists():
        return str(user_local)
    found = shutil.which("dotnet")
    if found:
        return found
    raise FileNotFoundError("Could not locate 'dotnet' CLI. Set DOTNET_BIN or add dotnet to PATH.")


def resolve_mcp_command(repo_root: Path, dotnet: str) -> list[str]:
    for config in ("Release", "Debug"):
        dll = repo_root / "src" / "TodoAgent.McpServer" / "bin" / config / "net8.0" / "TodoAgent.McpServer.dll"
        if dll.exists():
            return [dotnet, str(dll)]
    return [dotnet, "run", "--project", str(repo_root / "src" / "TodoAgent.McpServer"), "--configuration", "Release", "--"]


def percentile(values: list[float], p: float) -> float:
    if not values:
        return 0.0
    ordered = sorted(values)
    idx = int(round((p / 100.0) * (len(ordered) - 1)))
    return ordered[max(0, min(idx, len(ordered) - 1))]


def main() -> int:
    parser = argparse.ArgumentParser(description="Run real C# Agent guardrail and semantic E2E evaluation.")
    parser.add_argument(
        "--dataset",
        default=str(Path(__file__).resolve().parent / "golden_dataset.json"),
        help="Path to golden_dataset.json",
    )
    parser.add_argument("--live", action="store_true", help="Run E2E scenarios against a live OpenAI-compatible API.")
    parser.add_argument("--base-url", default="https://api.deepseek.com/v1", help="OpenAI-compatible base URL for --live.")
    parser.add_argument("--model", default="deepseek-flash", help="Model name for --live or cost table lookup.")
    parser.add_argument("--json-out", default=None, help="Optional path to write full JSON report.")
    parser.add_argument("--input-price-per-million", type=float, help="Optional input cost per million tokens.")
    parser.add_argument("--output-price-per-million", type=float, help="Optional output cost per million tokens.")
    args = parser.parse_args()
    if (args.input_price_per_million is None) != (args.output_price_per_million is None):
        parser.error("Provide both prices to estimate cost.")

    repo_root = Path(__file__).resolve().parent.parent
    dotnet = resolve_dotnet()
    cmd = resolve_mcp_command(repo_root, dotnet) + [f"--eval-agent={args.dataset}"]
    if args.live:
        cmd += ["--live", f"--base-url={args.base_url}", f"--model={args.model}"]

    proc = subprocess.run(cmd, capture_output=True, text=True, cwd=str(repo_root))
    if proc.returncode != 0:
        print("C# agent evaluation harness failed:", file=sys.stderr)
        print(proc.stderr or proc.stdout, file=sys.stderr)
        return proc.returncode

    payload = json.loads(proc.stdout)
    guardrails = payload["guardrail_results"]
    e2e_runs = payload["e2e_runs"]
    exec_mode = payload["execution_mode"]
    active_model = payload["model"]

    print(
        f"TodoAgent Real C# Agent Evaluation | Mode: {exec_mode} | Model: {active_model} "
        f"| Prompt: {payload.get('prompt_version', 'unknown')}"
    )
    print(f"OpenTelemetry Recorded: {payload['otel_spans_recorded']} spans, {payload['otel_metrics_recorded']} metrics")
    print("=" * 98)
    print("1) Deterministic C# ActionPlanValidator Guardrail Suite")
    print("-" * 98)

    g_passed = 0
    g_latencies: list[float] = []
    for item in guardrails:
        ok = bool(item["passed"])
        g_passed += int(ok)
        g_latencies.append(float(item["latency_ms"]))
        status = "PASS" if ok else "FAIL"
        print(
            f"  [{status}] {item['name']:<52} valid={str(item['actual_valid']):<5} "
            f"errs={len(item['errors']):<2} {item['latency_ms']:>6.2f} ms"
        )

    print("-" * 98)
    print("2) Real C# End-to-End AgentLoopRunner + Semantic Checks + SQLite ApplyPlan + Undo")
    print("-" * 98)

    e2e_passed = 0
    e2e_latencies: list[float] = []
    total_prompt_tokens = 0
    total_completion_tokens = 0
    any_estimated = False

    for run in e2e_runs:
        sem_ok = bool(run.get("semantic_ok", False))
        ok = bool(run["succeeded"]) and sem_ok and bool(run["apply_and_undo_ok"])
        e2e_passed += int(ok)
        e2e_latencies.append(float(run["wall_ms"]))
        total_prompt_tokens += int(run["prompt_tokens"])
        total_completion_tokens += int(run["completion_tokens"])
        any_estimated = any_estimated or bool(run["tokens_are_estimated"])
        status = "PASS" if ok else "FAIL"
        sem_note = "sem=OK" if sem_ok else f"sem=FAIL({'; '.join(run.get('semantic_failures', []))})"
        print(
            f"  [{status}] {run['name']:<26} actions={run['action_count']:<2} tools={run['tool_calls']:<2} "
            f"retries={run['retries']:<2} {sem_note:<10} wall={run['wall_ms']:>7.1f} ms"
        )

    print("=" * 98)
    print(
        f"Guardrail Accuracy : {g_passed}/{len(guardrails)} ({g_passed/max(1,len(guardrails))*100:.1f}%) "
        f"| Validator p50/p95: {percentile(g_latencies, 50):.2f} / {percentile(g_latencies, 95):.2f} ms"
    )
    print(
        f"E2E Semantic Runs  : {e2e_passed}/{len(e2e_runs)} ({e2e_passed/max(1,len(e2e_runs))*100:.1f}%) "
        f"| Wall p50/p95: {percentile(e2e_latencies, 50):.1f} / {percentile(e2e_latencies, 95):.1f} ms"
    )
    token_label = "estimated (offline demo)" if any_estimated else "exact API usage"
    print(f"Tokens (in / out)  : {total_prompt_tokens} / {total_completion_tokens} [{token_label}]")

    if exec_mode == "live-api" and args.input_price_per_million is not None:
        in_price, out_price = args.input_price_per_million, args.output_price_per_million
        cost_usd = (total_prompt_tokens / 1_000_000.0) * in_price + (total_completion_tokens / 1_000_000.0) * out_price
        print(f"Live API Cost Est. : ${cost_usd:.6f} total (${cost_usd / max(1, len(e2e_runs)):.6f} / run, model={active_model})")
    print("=" * 98)

    if args.json_out:
        Path(args.json_out).write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding="utf-8")

    failures: list[str] = []
    if g_passed != len(guardrails):
        failures.append(f"Guardrail accuracy {g_passed}/{len(guardrails)} < 100%")
    if e2e_passed != len(e2e_runs):
        failures.append(f"E2E semantic runs {e2e_passed}/{len(e2e_runs)} < 100%")
    if int(payload["otel_spans_recorded"]) <= 0:
        failures.append("Expected OpenTelemetry ActivityListener to record >= 1 real span")

    if failures:
        print("AGENT EVAL GATE FAILED:", file=sys.stderr)
        for f in failures:
            print(f"  - {f}", file=sys.stderr)
        return 1

    print("AGENT EVAL GATE PASSED.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
