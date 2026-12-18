# TodoAgent Evaluation Suite (`evals/`)

All evaluations invoke the **real compiled C# production code** via `TodoAgent.McpServer` (`--eval-search` / `--eval-agent`) against an isolated SQLite database seeded from `golden_dataset.json` (60 tasks, 49 search queries, 9 validator guardrail cases, 3 offline Agent scenarios).

There are **zero Python reimplementations** of search or validation logic and **zero hardcoded latency or token numbers**.

## Run Locally

Build first:
```bash
dotnet build TodoAgent.sln --configuration Release -warnaserror
```

### 1. Real C# Hybrid Search Benchmark (BM25 vs Vector vs Hybrid RRF)
```bash
python evals/eval_search.py
```
Optional — evaluate with a real OpenAI-compatible embedding model:
```bash
TODOAGENT_EMBEDDING_MODEL=text-embedding-3-small python evals/eval_search.py --require-neural
```

### 2. Real C# Guardrail + End-to-End Agent Eval (Offline CI Mode)
```bash
python evals/eval_agent.py
```

### 3. Real C# End-to-End Agent Eval against Live LLM (e.g. DeepSeek)
```bash
python evals/eval_agent.py --live --model deepseek-flash --dataset evals/real_world_agent_scenarios.json --json-out artifacts/deepseek-flash-real-world.json
```

Set `TODOAGENT_API_KEY` in the evaluation process environment through your secret manager. The live dataset uses synthetic fixtures modeled on daily work and home scenarios. It checks named or identified tasks, priority and action choices, guarded application, and restoration of the task snapshot after Undo.

For retrieval, load `TODOAGENT_EMBEDDING_API_KEY` separately and set `TODOAGENT_EMBEDDING_BASE_URL` when using a non-default endpoint. `--require-neural` fails if the run uses the offline provider. The retrieval gate measures multi-document Recall@5 and nDCG@5 as well as the unanswerable false-positive rate.

The manual workflow reads `TODOAGENT_DEEPSEEK_EVAL_KEY` and `TODOAGENT_EVAL_EMBEDDING_API_KEY` as separate secrets. It reads the embedding model and endpoint from the corresponding `TODOAGENT_EVAL_EMBEDDING_*` variables. Live Agent evaluation reports provider token counts and latency. For a cost estimate, supply both price flags using the provider's billing units.
