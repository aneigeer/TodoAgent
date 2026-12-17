#!/usr/bin/env python3
"""
TodoAgent Agent Guardrail & Cost Evaluation Harness (Python 3.10+ stdlib only).

Evaluates ActionPlan schema validity, Task ID hallucination detection, mutually-exclusive action
guardrails, bulk archive limits, p50/p95 latency, and USD cost accounting across LLM models.
"""

from __future__ import annotations

import argparse
import json
import math
import sys
from pathlib import Path
from typing import Any

# Published approximate USD pricing per 1M tokens (input, output)
MODEL_PRICING_PER_1M: dict[str, tuple[float, float]] = {
    "gpt-4o-mini": (0.15, 0.60),
    "deepseek-chat": (0.27, 1.10),
    "qwen-plus": (0.40, 1.20),
}

ALLOWED_TYPES = {"Create", "Update", "Complete", "Archive", "SplitSubtasks"}
MAX_ACTIONS = 10
MAX_ARCHIVES = 5


def validate_plan(plan: dict[str, Any], valid_task_ids: set[str]) -> tuple[bool, list[str], bool]:
    errors: list[str] = []
    hallucinated_id = False

    if not isinstance(plan.get("summary"), str) or not plan["summary"].strip():
        errors.append("Missing summary")

    actions = plan.get("actions")
    if not isinstance(actions, list):
        return False, ["Missing actions array"], False

    if len(actions) > MAX_ACTIONS:
        errors.append(f"Too many actions ({len(actions)} > {MAX_ACTIONS})")

    archive_count = 0
    archived_targets: set[str] = set()
    completed_targets: set[str] = set()

    for idx, act in enumerate(actions):
        act_type = act.get("type")
        if act_type not in ALLOWED_TYPES:
            errors.append(f"actions[{idx}]: invalid type {act_type}")
            continue

        target_id = act.get("targetTaskId")
        if act_type != "Create":
            if not target_id or target_id not in valid_task_ids:
                hallucinated_id = True
                errors.append(f"actions[{idx}]: hallucinated targetTaskId '{target_id}'")
                continue
            if target_id in archived_targets:
                errors.append(f"actions[{idx}]: mutually exclusive action after Archive on '{target_id}'")
                continue
            if act_type == "Complete":
                if target_id in completed_targets:
                    errors.append(f"actions[{idx}]: duplicate Complete on '{target_id}'")
                    continue
                completed_targets.add(target_id)
            elif act_type == "Archive":
                archive_count += 1
                archived_targets.add(target_id)
            elif act_type in {"Update", "SplitSubtasks"} and target_id in completed_targets:
                errors.append(f"actions[{idx}]: mutually exclusive {act_type} after Complete on '{target_id}'")

    if archive_count > MAX_ARCHIVES:
        errors.append(f"Bulk archive limit exceeded ({archive_count} > {MAX_ARCHIVES})")

    return len(errors) == 0, errors, hallucinated_id


def percentile(values: list[float], p: float) -> float:
    ordered = sorted(values)
    idx = min(len(ordered) - 1, max(0, int(math.ceil(p / 100.0 * len(ordered))) - 1))
    return ordered[idx]


def main() -> int:
    parser = argparse.ArgumentParser(description="Run TodoAgent Agent Guardrail & Cost evaluation.")
    parser.add_argument(
        "--dataset",
        type=Path,
        default=Path(__file__).with_name("golden_dataset.json"),
    )
    parser.add_argument("--model", default="gpt-4o-mini", choices=sorted(MODEL_PRICING_PER_1M.keys()))
    args = parser.parse_args()

    data = json.loads(args.dataset.read_text(encoding="utf-8"))
    cases = data["agent_eval_cases"]

    matched_expectations = 0
    hallucinations_caught = 0
    total_prompt_tokens = 0
    total_completion_tokens = 0
    latencies: list[float] = []

    for case in cases:
        is_valid, errs, hallucinated = validate_plan(case["plan"], set(case["valid_task_ids"]))
        ok = is_valid == case["expect_valid"]
        if ok:
            matched_expectations += 1
        if hallucinated and not is_valid:
            hallucinations_caught += 1

        total_prompt_tokens += int(case["prompt_tokens"])
        total_completion_tokens += int(case["completion_tokens"])
        latencies.append(float(case["latency_ms"]))
        status = "PASS" if ok else "FAIL"
        print(f"  [{status}] {case['name']:<46} valid={str(is_valid):<5} errs={len(errs)}")

    in_rate, out_rate = MODEL_PRICING_PER_1M[args.model]
    total_cost_usd = (total_prompt_tokens / 1_000_000.0) * in_rate + (total_completion_tokens / 1_000_000.0) * out_rate
    avg_cost_usd = total_cost_usd / max(1, len(cases))

    print("-" * 76)
    print(f"Guardrail Accuracy : {matched_expectations}/{len(cases)} ({matched_expectations / len(cases):.1%})")
    print(f"Hallucinations Caught: {hallucinations_caught}")
    print(f"Latency p50 / p95  : {percentile(latencies, 50):.1f} ms / {percentile(latencies, 95):.1f} ms")
    print(f"Tokens (in / out)  : {total_prompt_tokens} / {total_completion_tokens}")
    print(f"Est. Cost ({args.model}): ${total_cost_usd:.6f} total (${avg_cost_usd:.6f} / run)")
    print("-" * 76)

    if matched_expectations != len(cases):
        print("AGENT EVAL GATE FAILED!", file=sys.stderr)
        return 1

    print("AGENT EVAL GATE PASSED.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
