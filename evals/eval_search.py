#!/usr/bin/env python3
"""
TodoAgent Search Evaluation Driver (Real C# Execution).

Invokes the compiled C# TodoAgent.McpServer (--eval-search) to execute the REAL
SqliteHybridSearchService (SQLite FTS5 BM25 + Vector + Hybrid RRF + Rerank)
against an isolated SQLite database seeded from evals/golden_dataset.json.

Zero Python reimplementation of retrieval logic: breaking C# SqliteHybridSearchService
immediately fails this CI evaluation gate.
"""

from __future__ import annotations

import argparse
import json
import os
import shutil
import statistics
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


def compute_metrics(query_results: list[dict]) -> dict[str, float]:
    n = len(query_results)
    if n == 0:
        return {"hit1": 0.0, "hit3": 0.0, "hit5": 0.0, "recall5": 0.0, "mrr": 0.0, "p50_ms": 0.0, "p95_ms": 0.0}

    hit1 = hit3 = hit5 = 0
    recalls: list[float] = []
    rrs: list[float] = []
    latencies: list[float] = []

    for row in query_results:
        relevant = set(row["relevant_ids"])
        returned = row["returned_ids"]
        latencies.append(float(row["latency_ms"]))

        if returned[:1] and returned[0] in relevant:
            hit1 += 1
        if any(x in relevant for x in returned[:3]):
            hit3 += 1
        if any(x in relevant for x in returned[:5]):
            hit5 += 1

        recalls.append(len(relevant.intersection(returned[:5])) / max(1, len(relevant)))

        rr = 0.0
        for rank, tid in enumerate(returned, start=1):
            if tid in relevant:
                rr = 1.0 / rank
                break
        rrs.append(rr)

    return {
        "hit1": hit1 / n,
        "hit3": hit3 / n,
        "hit5": hit5 / n,
        "recall5": statistics.fmean(recalls),
        "mrr": statistics.fmean(rrs),
        "p50_ms": percentile(latencies, 50),
        "p95_ms": percentile(latencies, 95),
    }


def main() -> int:
    parser = argparse.ArgumentParser(description="Run real C# Hybrid Search evaluation.")
    parser.add_argument(
        "--dataset",
        default=str(Path(__file__).resolve().parent / "golden_dataset.json"),
        help="Path to golden_dataset.json",
    )
    parser.add_argument("--min-hit1", type=float, default=0.80)
    parser.add_argument("--min-hit3", type=float, default=0.90)
    parser.add_argument("--min-recall5", type=float, default=0.90)
    parser.add_argument("--min-mrr", type=float, default=0.85)
    parser.add_argument("--json-out", default=None, help="Optional path to write full JSON report.")
    args = parser.parse_args()

    repo_root = Path(__file__).resolve().parent.parent
    dotnet = resolve_dotnet()
    cmd = resolve_mcp_command(repo_root, dotnet) + [f"--eval-search={args.dataset}"]

    proc = subprocess.run(cmd, capture_output=True, text=True, cwd=str(repo_root))
    if proc.returncode != 0:
        print("C# search evaluation harness failed:", file=sys.stderr)
        print(proc.stderr or proc.stdout, file=sys.stderr)
        return proc.returncode

    payload = json.loads(proc.stdout)
    runs = payload["runs"]
    task_count = payload["task_count"]
    query_count = payload["query_count"]
    emb_model = payload["embedding_model"]
    cold_ms = payload["cold_index_ms"]

    print(f"TodoAgent Real C# Search Evaluation ({task_count} tasks, {query_count} queries)")
    print(f"Engine: {payload['engine']} | Embedding: {emb_model} | Cold Index: {cold_ms:.2f} ms")
    print("-" * 100)
    print(f"{'Strategy':<36} {'Hit@1':>7} {'Hit@3':>7} {'Hit@5':>7} {'Recall@5':>9} {'MRR':>7} {'p50(ms)':>9} {'p95(ms)':>9}")
    print("-" * 100)

    summary: dict[str, dict[str, float]] = {}
    for key in ("lexical_bm25", "vector_only", "hybrid_rrf"):
        run = runs[key]
        metrics = compute_metrics(run["results"])
        summary[key] = metrics
        print(
            f"{run['label']:<36} "
            f"{metrics['hit1']*100:>6.1f}% "
            f"{metrics['hit3']*100:>6.1f}% "
            f"{metrics['hit5']*100:>6.1f}% "
            f"{metrics['recall5']*100:>8.1f}% "
            f"{metrics['mrr']:>7.3f} "
            f"{metrics['p50_ms']:>9.3f} "
            f"{metrics['p95_ms']:>9.3f}"
        )
    print("-" * 100)

    if args.json_out:
        Path(args.json_out).write_text(
            json.dumps({"raw": payload, "summary": summary}, ensure_ascii=False, indent=2),
            encoding="utf-8",
        )

    hybrid = summary["hybrid_rrf"]
    lexical = summary["lexical_bm25"]
    vector = summary["vector_only"]

    failures: list[str] = []
    if hybrid["hit1"] < args.min_hit1:
        failures.append(f"Hybrid Hit@1 {hybrid['hit1']:.3f} < {args.min_hit1:.3f}")
    if hybrid["hit3"] < args.min_hit3:
        failures.append(f"Hybrid Hit@3 {hybrid['hit3']:.3f} < {args.min_hit3:.3f}")
    if hybrid["recall5"] < args.min_recall5:
        failures.append(f"Hybrid Recall@5 {hybrid['recall5']:.3f} < {args.min_recall5:.3f}")
    if hybrid["mrr"] < args.min_mrr:
        failures.append(f"Hybrid MRR {hybrid['mrr']:.3f} < {args.min_mrr:.3f}")
    if hybrid["mrr"] + 1e-6 < lexical["mrr"]:
        failures.append(f"Hybrid MRR {hybrid['mrr']:.3f} regressed below Lexical BM25 {lexical['mrr']:.3f}")
    if hybrid["recall5"] + 1e-6 < max(lexical["recall5"], vector["recall5"]) - 0.05:
        failures.append(
            f"Hybrid Recall@5 {hybrid['recall5']:.3f} trailed single-branch best "
            f"{max(lexical['recall5'], vector['recall5']):.3f}"
        )

    if failures:
        print("SEARCH EVAL GATE FAILED:", file=sys.stderr)
        for f in failures:
            print(f"  - {f}", file=sys.stderr)
        return 1

    print("EVAL GATE PASSED: Real C# Hybrid RRF + Rerank satisfies all retrieval quality thresholds.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
