# TodoAgent RAG & Agent Evaluation Suite (Python)

Zero-dependency Python 3.10+ regression benchmarks integrated into CI:

```bash
python evals/eval_search.py
python evals/eval_agent.py --model gpt-4o-mini
```

- **`golden_dataset.json`**: 16 bilingual CN/EN tasks, 12 annotated retrieval queries (including 2-char Chinese short queries and special characters like `C++`), and 6 agent guardrail cases.
- **`eval_search.py`**: Compares **Lexical FTS5 BM25**, **Vector Cosine (256d)**, and **Hybrid RRF + Rerank** on `Hit@1`, `Hit@3`, `Hit@5`, `Recall@5`, `MRR`, and `p50`/`p95` latency, failing CI if Hybrid RRF drops below thresholds.
- **`eval_agent.py`**: Evaluates ActionPlan schema & guardrail accuracy, hallucination detection, `p50`/`p95` latency, and USD/token cost accounting.
