# TodoAgent Evaluation Suite (`evals/`)

The evaluation scripts drive the compiled C# `TodoAgent.McpServer` binary (`--eval-search` and `--eval-agent`) against isolated SQLite databases seeded from `golden_dataset.json` (60 tasks, 49 search queries, 9 validator guardrail cases, and 3 offline Agent scenarios).

## Run Locally

Build the solution first:
```bash
dotnet build TodoAgent.sln --configuration Release -warnaserror
```

### 1. Hybrid Search Evaluation (BM25 vs Vector vs Hybrid RRF)
```bash
python evals/eval_search.py
```
Optional — evaluate with a neural OpenAI-compatible embedding model:
```bash
TODOAGENT_EMBEDDING_MODEL=text-embedding-3-small python evals/eval_search.py --require-neural
```

### 2. Guardrail + End-to-End Agent Evaluation (Offline CI Mode)
```bash
python evals/eval_agent.py
```

### 3. Live Agent Evaluation (OpenAI-Compatible API)
```bash
python evals/eval_agent.py --live --model deepseek-flash --dataset evals/real_world_agent_scenarios.json --json-out artifacts/deepseek-flash-real-world.json
```

Set `TODOAGENT_API_KEY` in the process environment. The live dataset models daily work and personal scenarios, validating task targeting, action choices, guarded application, and task-snapshot restoration after Undo.

For neural retrieval runs, set `TODOAGENT_EMBEDDING_API_KEY` and (if needed) `TODOAGENT_EMBEDDING_BASE_URL`; `--require-neural` fails if the offline hash provider is used. The manual workflow reads `TODOAGENT_DEEPSEEK_EVAL_KEY`, `TODOAGENT_EVAL_EMBEDDING_API_KEY`, and `TODOAGENT_EVAL_EMBEDDING_*` repository variables. Supply both `--input-price-per-million` and `--output-price-per-million` to print a live run cost estimate.
