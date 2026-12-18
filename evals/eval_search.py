#!/usr/bin/env python3
"""
TodoAgent Search Evaluation Driver (Real C# Execution + Honest Category Breakdown).

Invokes the compiled C# TodoAgent.McpServer (--eval-search) to execute the REAL
SqliteHybridSearchService across 5 realistic evaluation dimensions:
  1. exact-lexical          : technical & multi-term queries
  2. cjk-short              : 2-char Chinese & mixed short tokens (validates bigram FTS5 BM25)
  3. hard-negative          : closely related distractor tasks (e.g. two TLS / two Docker tasks)
  4. paraphrase-crosslingual: zero-lexical-overlap EN->ZH semantic queries (honestly reports offline hash limits)
  5. unanswerable           : queries with no relevant task (measures false-positive rate)
"""

from __future__ import annotations

import argparse
import math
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
    answerable = [r for r in query_results if len(r["relevant_ids"]) > 0]
    unanswerable = [r for r in query_results if len(r["relevant_ids"]) == 0]
    latencies = [float(r["latency_ms"]) for r in query_results]

    n = len(answerable)
    hit1 = hit3 = hit5 = 0
    recalls: list[float] = []
    ndcgs: list[float] = []
    rrs: list[float] = []

    for row in answerable:
        relevant = set(row["relevant_ids"])
        returned = list(dict.fromkeys(row["returned_ids"]))

        if returned[:1] and returned[0] in relevant:
            hit1 += 1
        if any(x in relevant for x in returned[:3]):
            hit3 += 1
        if any(x in relevant for x in returned[:5]):
            hit5 += 1

        recalls.append(len(relevant.intersection(returned[:5])) / max(1, len(relevant)))

        dcg = sum(1 / math.log2(rank + 1) for rank, task_id in enumerate(returned[:5], 1)
                  if task_id in relevant)
        idcg = sum(1 / math.log2(rank + 1) for rank in range(1, min(5, len(relevant)) + 1))
        ndcgs.append(dcg / idcg)

        rr = 0.0
        for rank, tid in enumerate(returned, start=1):
            if tid in relevant:
                rr = 1.0 / rank
                break
        rrs.append(rr)

    fp_count = sum(1 for r in unanswerable if len(r["returned_ids"]) > 0)
    return {
        "n_answerable": float(n),
        "hit1": hit1 / n if n else 0.0,
        "hit3": hit3 / n if n else 0.0,
        "hit5": hit5 / n if n else 0.0,
        "recall5": statistics.fmean(recalls) if recalls else 0.0,
        "ndcg5": statistics.fmean(ndcgs) if ndcgs else 0.0,
        "mrr": statistics.fmean(rrs) if rrs else 0.0,
        "unanswerable_fp_rate": fp_count / len(unanswerable) if unanswerable else 0.0,
        "p50_ms": percentile(latencies, 50),
        "p95_ms": percentile(latencies, 95),
    }


def main() -> int:
    parser = argparse.ArgumentParser(description="Run real C# Hybrid Search evaluation with category breakdown.")
    parser.add_argument(
        "--dataset",
        default=str(Path(__file__).resolve().parent / "golden_dataset.json"),
        help="Path to golden_dataset.json",
    )
    parser.add_argument("--json-out", default=None, help="Optional path to write full JSON report.")
    parser.add_argument("--require-neural", action="store_true", help="Fail if a neural embedding provider is unavailable.")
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
    is_neural = bool(payload.get("is_neural_semantic", False))

    print(
        f"TodoAgent Real C# Search Evaluation ({payload['task_count']} tasks, {payload['query_count']} queries)"
    )
    print(
        f"Engine: {payload['engine']} | Embedding: {payload['embedding_model']} "
        f"({'neural' if is_neural else 'offline-hash-fallback'}) | Cold Index: {payload['cold_index_ms']:.2f} ms"
    )
    print("=" * 108)
    print(f"{'Strategy (All Answerable)':<38} {'Hit@1':>7} {'Hit@3':>7} {'Recall@5':>9} {'nDCG@5':>8} {'MRR':>7} {'UnansFP':>8} {'p50(ms)':>8} {'p95(ms)':>8}")
    print("-" * 108)

    summary: dict[str, dict[str, float]] = {}
    for key in ("lexical_bm25", "vector_only", "hybrid_rrf"):
        run = runs[key]
        metrics = compute_metrics(run["results"])
        summary[key] = metrics
        print(
            f"{run['label']:<38} "
            f"{metrics['hit1']*100:>6.1f}% "
            f"{metrics['hit3']*100:>6.1f}% "
            f"{metrics['recall5']*100:>8.1f}% "
            f"{metrics['ndcg5']:>8.3f} "
            f"{metrics['mrr']:>7.3f} "
            f"{metrics['unanswerable_fp_rate']*100:>7.1f}% "
            f"{metrics['p50_ms']:>8.3f} "
            f"{metrics['p95_ms']:>8.3f}"
        )

    print("=" * 108)
    print("Per-Category Honest Breakdown (Hybrid RRF vs Lexical BM25):")
    print("-" * 108)
    print(f"{'Category':<26} {'Count':>5} | {'BM25 Hit@1':>10} {'BM25 MRR':>9} | {'Hybrid Hit@1':>12} {'Hybrid MRR':>10}")
    print("-" * 108)

    categories = ("exact-lexical", "cjk-short", "hard-negative", "multi-document", "paraphrase-crosslingual", "unanswerable")
    cat_metrics: dict[str, dict[str, dict[str, float]]] = {}
    for cat in categories:
        lex_rows = [r for r in runs["lexical_bm25"]["results"] if r["category"] == cat]
        hyb_rows = [r for r in runs["hybrid_rrf"]["results"] if r["category"] == cat]
        lm = compute_metrics(lex_rows)
        hm = compute_metrics(hyb_rows)
        cat_metrics[cat] = {"lexical": lm, "hybrid": hm}
        if cat == "unanswerable":
            lex_fp = f"FP={lm['unanswerable_fp_rate']*100:.0f}%"
            hyb_fp = f"FP={hm['unanswerable_fp_rate']*100:.0f}%"
            print(
                f"{cat:<26} {len(hyb_rows):>5} | "
                f"{lex_fp:>10} {'n/a':>9} | "
                f"{hyb_fp:>12} {'n/a':>10}"
            )
        else:
            print(
                f"{cat:<26} {len(hyb_rows):>5} | "
                f"{lm['hit1']*100:>9.1f}% {lm['mrr']:>9.3f} | "
                f"{hm['hit1']*100:>11.1f}% {hm['mrr']:>10.3f}"
            )
    print("=" * 108)

    if args.json_out:
        Path(args.json_out).write_text(
            json.dumps({"raw": payload, "summary": summary, "categories": cat_metrics}, ensure_ascii=False, indent=2),
            encoding="utf-8",
        )

    # Strict regression gates on lexical, CJK-short (bigram FTS5 BM25), and hard-negative categories;
    # cross-lingual semantic threshold applies when a real neural embedding provider is active.
    failures: list[str] = []
    if args.require_neural and not is_neural:
        failures.append("Neural embeddings were required but the harness ran with the offline hash provider.")
    fp_rate = cat_metrics["unanswerable"]["hybrid"]["unanswerable_fp_rate"]
    if fp_rate > 0.20:
        failures.append(f"Hybrid unanswerable false-positive rate {fp_rate:.1%} > 20%")
    multi = cat_metrics["multi-document"]["hybrid"]
    if not multi["n_answerable"] or multi["recall5"] < 0.60 or multi["ndcg5"] < 0.60:
        failures.append(f"Multi-document hybrid Recall@5={multi['recall5']:.3f}, nDCG@5={multi['ndcg5']:.3f}; both must be >= 0.60")

    if cat_metrics["exact-lexical"]["hybrid"]["mrr"] < 0.90:
        failures.append(f"exact-lexical Hybrid MRR {cat_metrics['exact-lexical']['hybrid']['mrr']:.3f} < 0.90")
    if cat_metrics["cjk-short"]["lexical"]["mrr"] < 0.85:
        failures.append(f"cjk-short BM25 MRR {cat_metrics['cjk-short']['lexical']['mrr']:.3f} < 0.85 (bigram FTS5 regression)")
    if cat_metrics["cjk-short"]["hybrid"]["mrr"] < 0.85:
        failures.append(f"cjk-short Hybrid MRR {cat_metrics['cjk-short']['hybrid']['mrr']:.3f} < 0.85")
    if cat_metrics["hard-negative"]["hybrid"]["mrr"] < 0.85:
        failures.append(f"hard-negative Hybrid MRR {cat_metrics['hard-negative']['hybrid']['mrr']:.3f} < 0.85")
    if summary["hybrid_rrf"]["mrr"] + 1e-6 < summary["lexical_bm25"]["mrr"]:
        failures.append(
            f"Hybrid overall MRR {summary['hybrid_rrf']['mrr']:.3f} regressed below Lexical BM25 {summary['lexical_bm25']['mrr']:.3f}"
        )
    if is_neural and cat_metrics["paraphrase-crosslingual"]["hybrid"]["mrr"] < 0.65:
        failures.append(
            f"paraphrase-crosslingual Hybrid MRR {cat_metrics['paraphrase-crosslingual']['hybrid']['mrr']:.3f} < 0.65 under neural embeddings"
        )

    if failures:
        print("SEARCH EVAL GATE FAILED:", file=sys.stderr)
        for f in failures:
            print(f"  - {f}", file=sys.stderr)
        return 1

    print("EVAL GATE PASSED: Real C# Hybrid RRF + CJK Bigram BM25 satisfied all active retrieval gates.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
