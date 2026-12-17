#!/usr/bin/env python3
"""
TodoAgent Hybrid Search Evaluation Harness (Python 3.10+ stdlib only).

Benchmarks three retrieval strategies on evals/golden_dataset.json:
  1. Lexical FTS5 BM25 (SQLite trigram + short-token LIKE fallback)
  2. Dense Vector Cosine Similarity (256-dim multilingual char n-gram + word hash embedding)
  3. Hybrid RRF (k=60) + Reranker (matching TodoAgent.Infrastructure.Search.SqliteHybridSearchService)

Metrics reported: Hit@1, Hit@3, Hit@5, Recall@5, MRR, p50 & p95 latency (ms).
Exits non-zero if Hybrid RRF regresses below quality thresholds (CI gate).
"""

from __future__ import annotations

import argparse
import json
import math
import sqlite3
import statistics
import sys
import time
from pathlib import Path
from typing import Any

DIMENSIONS = 256
RRF_K = 60.0
MIN_VECTOR_SIM = 0.08


def fnv1a_64(text: str) -> int:
    h = 14695981039346656037
    prime = 1099511628211
    mask = (1 << 64) - 1
    for ch in text:
        h ^= ord(ch)
        h = (h * prime) & mask
    return h


def normalize_text(text: str) -> str:
    out: list[str] = []
    last_space = True
    for ch in text.lower():
        if ch.isalnum():
            out.append(ch)
            last_space = False
        elif not last_space:
            out.append(" ")
            last_space = True
    return "".join(out).strip()


def compute_embedding(text: str) -> list[float]:
    vec = [0.0] * DIMENSIONS
    normalized = normalize_text(text)
    if not normalized:
        return vec

    def add_feat(feat: str, weight: float) -> None:
        h = fnv1a_64(feat)
        idx = h % DIMENSIONS
        sign = 1.0 if ((h >> 32) & 1) == 0 else -1.0
        vec[idx] += sign * weight

    for word in normalized.split():
        add_feat(f"w:{word}", 2.0)
        runes = [ord(c) for c in word]
        if len(runes) == 1:
            add_feat(f"c1:{runes[0]}", 1.5)
            continue
        for i in range(len(runes) - 1):
            add_feat(f"c2:{runes[i]}:{runes[i + 1]}", 1.2)
        for i in range(len(runes) - 2):
            add_feat(f"c3:{runes[i]}:{runes[i + 1]}:{runes[i + 2]}", 1.0)

    norm_sq = sum(v * v for v in vec)
    if norm_sq > 1e-12:
        inv = 1.0 / math.sqrt(norm_sq)
        vec = [v * inv for v in vec]
    return vec


def cosine(a: list[float], b: list[float]) -> float:
    return sum(x * y for x, y in zip(a, b))


def build_sqlite_index(tasks: list[dict[str, Any]]) -> sqlite3.Connection:
    conn = sqlite3.connect(":memory:")
    conn.executescript(
        """
        CREATE TABLE todo_items (
            id TEXT PRIMARY KEY,
            title TEXT NOT NULL,
            notes TEXT NOT NULL,
            tags_text TEXT NOT NULL,
            priority INTEGER NOT NULL
        );
        CREATE VIRTUAL TABLE todo_items_fts USING fts5(
            title, notes, tags_text,
            content='todo_items', content_rowid='rowid',
            tokenize='trigram'
        );
        CREATE TRIGGER trg_ai AFTER INSERT ON todo_items BEGIN
            INSERT INTO todo_items_fts(rowid, title, notes, tags_text)
            VALUES (new.rowid, new.title, new.notes, new.tags_text);
        END;
        """
    )
    for t in tasks:
        conn.execute(
            "INSERT INTO todo_items (id, title, notes, tags_text, priority) VALUES (?, ?, ?, ?, ?)",
            (t["id"], t["title"], t["notes"], " ".join(t["tags"]), t["priority"]),
        )
    conn.commit()
    return conn


def search_lexical_bm25(conn: sqlite3.Connection, query: str, limit: int = 10) -> list[str]:
    tokens = [tok.strip() for tok in query.split() if tok.strip()]
    if not tokens:
        return []
    if all(len(tok) >= 3 for tok in tokens):
        fts_query = " ".join('"' + tok.replace('"', '""') + '"' for tok in tokens)
        rows = conn.execute(
            """
            SELECT t.id
            FROM todo_items t
            INNER JOIN todo_items_fts ON todo_items_fts.rowid = t.rowid
            WHERE todo_items_fts MATCH ?
            ORDER BY bm25(todo_items_fts, 10.0, 2.0, 4.0) ASC, t.priority DESC
            LIMIT ?
            """,
            (fts_query, limit),
        ).fetchall()
        return [r[0] for r in rows]

    clauses = []
    params: list[Any] = []
    for tok in tokens:
        escaped = tok.replace("\\", "\\\\").replace("%", "\\%").replace("_", "\\_")
        pat = f"%{escaped}%"
        clauses.append(
            "(LOWER(title) LIKE LOWER(?) ESCAPE '\\' OR LOWER(notes) LIKE LOWER(?) ESCAPE '\\' OR LOWER(tags_text) LIKE LOWER(?) ESCAPE '\\')"
        )
        params.extend([pat, pat, pat])
    sql = f"SELECT id FROM todo_items WHERE {' AND '.join(clauses)} ORDER BY priority DESC LIMIT ?"
    params.append(limit)
    return [r[0] for r in conn.execute(sql, params).fetchall()]


def search_vector(
    tasks: list[dict[str, Any]],
    task_vectors: dict[str, list[float]],
    query: str,
    limit: int = 10,
) -> list[tuple[str, float]]:
    q_vec = compute_embedding(query)
    scored = []
    for t in tasks:
        sim = cosine(q_vec, task_vectors[t["id"]])
        if sim >= MIN_VECTOR_SIM:
            scored.append((t["id"], sim))
    scored.sort(key=lambda item: item[1], reverse=True)
    return scored[:limit]


def search_hybrid_rrf(
    conn: sqlite3.Connection,
    tasks_by_id: dict[str, dict[str, Any]],
    tasks: list[dict[str, Any]],
    task_vectors: dict[str, list[float]],
    query: str,
    limit: int = 10,
) -> list[str]:
    lex_ids = search_lexical_bm25(conn, query, limit=30)
    vec_hits = search_vector(tasks, task_vectors, query, limit=30)

    lex_rank = {tid: rank for rank, tid in enumerate(lex_ids, start=1)}
    vec_rank = {tid: rank for rank, (tid, _) in enumerate(vec_hits, start=1)}

    q_lower = query.strip().lower()
    q_tag = q_lower.lstrip("#")
    scores: list[tuple[str, float]] = []
    for tid in set(lex_rank.keys()) | set(vec_rank.keys()):
        score = 0.0
        if tid in lex_rank:
            score += 1.0 / (RRF_K + lex_rank[tid])
        if tid in vec_rank:
            score += 1.0 / (RRF_K + vec_rank[tid])
        task = tasks_by_id[tid]
        if q_lower in task["title"].lower():
            score += 0.012
        if any(tag.lower() == q_tag for tag in task["tags"]):
            score += 0.008
        score += 0.0015 + task["priority"] * 0.0003
        scores.append((tid, score))

    scores.sort(key=lambda item: item[1], reverse=True)
    return [tid for tid, _ in scores[:limit]]


def percentile(values: list[float], p: float) -> float:
    if not values:
        return 0.0
    ordered = sorted(values)
    idx = min(len(ordered) - 1, max(0, int(math.ceil(p / 100.0 * len(ordered))) - 1))
    return ordered[idx]


def evaluate_strategy(
    name: str,
    queries: list[dict[str, Any]],
    runner,
) -> dict[str, float]:
    hit1 = hit3 = hit5 = 0
    recalls: list[float] = []
    mrrs: list[float] = []
    latencies_ms: list[float] = []

    for q in queries:
        expected = set(q["expected_ids"])
        t0 = time.perf_counter()
        ranked = runner(q["query"])
        latencies_ms.append((time.perf_counter() - t0) * 1000.0)

        top1 = set(ranked[:1])
        top3 = set(ranked[:3])
        top5 = set(ranked[:5])

        if top1 & expected:
            hit1 += 1
        if top3 & expected:
            hit3 += 1
        if top5 & expected:
            hit5 += 1

        recalls.append(len(top5 & expected) / max(1, len(expected)))
        rr = 0.0
        for idx, tid in enumerate(ranked, start=1):
            if tid in expected:
                rr = 1.0 / idx
                break
        mrrs.append(rr)

    n = max(1, len(queries))
    return {
        "name": name,
        "hit@1": hit1 / n,
        "hit@3": hit3 / n,
        "hit@5": hit5 / n,
        "recall@5": statistics.fmean(recalls),
        "mrr": statistics.fmean(mrrs),
        "p50_ms": percentile(latencies_ms, 50),
        "p95_ms": percentile(latencies_ms, 95),
    }


def main() -> int:
    parser = argparse.ArgumentParser(description="Run TodoAgent Hybrid Search Golden Dataset evaluation.")
    parser.add_argument(
        "--dataset",
        type=Path,
        default=Path(__file__).with_name("golden_dataset.json"),
        help="Path to golden_dataset.json",
    )
    parser.add_argument("--min-hit1", type=float, default=0.80)
    parser.add_argument("--min-recall5", type=float, default=0.90)
    parser.add_argument("--min-mrr", type=float, default=0.85)
    args = parser.parse_args()

    data = json.loads(args.dataset.read_text(encoding="utf-8"))
    tasks = data["tasks"]
    queries = data["search_queries"]
    tasks_by_id = {t["id"]: t for t in tasks}

    conn = build_sqlite_index(tasks)
    task_vectors = {
        t["id"]: compute_embedding(f"{t['title']} {' '.join(t['tags'])} {t['notes']}")
        for t in tasks
    }

    results = [
        evaluate_strategy("Lexical FTS5 BM25", queries, lambda q: search_lexical_bm25(conn, q, 10)),
        evaluate_strategy("Vector Cosine (256d)", queries, lambda q: [tid for tid, _ in search_vector(tasks, task_vectors, q, 10)]),
        evaluate_strategy(
            "Hybrid RRF + Rerank",
            queries,
            lambda q: search_hybrid_rrf(conn, tasks_by_id, tasks, task_vectors, q, 10),
        ),
    ]

    print(f"TodoAgent Search Evaluation ({len(tasks)} tasks, {len(queries)} queries)")
    print("-" * 88)
    print(f"{'Strategy':<24} {'Hit@1':>8} {'Hit@3':>8} {'Hit@5':>8} {'Recall@5':>10} {'MRR':>8} {'p50(ms)':>9} {'p95(ms)':>9}")
    print("-" * 88)
    for r in results:
        print(
            f"{r['name']:<24} {r['hit@1']:>7.1%} {r['hit@3']:>7.1%} {r['hit@5']:>7.1%} "
            f"{r['recall@5']:>9.1%} {r['mrr']:>8.3f} {r['p50_ms']:>9.3f} {r['p95_ms']:>9.3f}"
        )
    print("-" * 88)

    hybrid = results[-1]
    failures: list[str] = []
    if hybrid["hit@1"] < args.min_hit1:
        failures.append(f"Hit@1 {hybrid['hit@1']:.3f} < threshold {args.min_hit1:.3f}")
    if hybrid["recall@5"] < args.min_recall5:
        failures.append(f"Recall@5 {hybrid['recall@5']:.3f} < threshold {args.min_recall5:.3f}")
    if hybrid["mrr"] < args.min_mrr:
        failures.append(f"MRR {hybrid['mrr']:.3f} < threshold {args.min_mrr:.3f}")

    if failures:
        print("EVAL GATE FAILED:", "; ".join(failures), file=sys.stderr)
        return 1

    print("EVAL GATE PASSED: Hybrid RRF + Rerank satisfies all retrieval quality thresholds.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
