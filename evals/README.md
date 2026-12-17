# TodoAgent Evaluation Suite (`evals/`)

All evaluations invoke the **real compiled C# production code** via `TodoAgent.McpServer` (`--eval-search` / `--eval-agent`) against an isolated SQLite database seeded from `golden_dataset.json` (36 tasks, 24 search queries, 8 validator guardrail cases, 3 end-to-end agent scenarios).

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
TODOAGENT_EMBEDDING_MODEL=text-embedding-3-small TODOAGENT_API_KEY=sk-... python evals/eval_search.py
```

### 2. Real C# Guardrail + End-to-End Agent Eval (Offline CI Mode)
```bash
python evals/eval_agent.py
```

### 3. Real C# End-to-End Agent Eval against Live LLM (e.g. DeepSeek)
```bash
TODOAGENT_API_KEY=sk-... python evals/eval_agent.py --live --base-url https://api.deepseek.com/v1 --model deepseek-flash
```
