# Decision validation

Run from the repository root after `dotnet build Kelpie.slnx -c Release -warnaserror`.

## Repeatable offline checks

- `dotnet run --no-build -c Release --project Checks -- --portable`: in the semantic path matrix, permute the order of the same three documents, including a related but inadequate answer and a duplicate path alias. The query either asks for a supported answer or an unrelated subject. Check the exact file or an empty result, consumed evidence count, attribution, fallback, and single reads. The four settings are no decision model, an authorized decision model, transport failure, and partial low confidence. The oracle uses file content, not the candidate's position. This tests broker and judgment wiring, not model accuracy.
- `dotnet run --no-build -c Release --project Checks -- --native`: repeat through a real read-only session that first calls `find`, then calls `semantic_find` in a directory containing spaces and accents. The same native suite runs a two-file bug repair and helper rename. One session uses direct tools and one uses Code Mode with nested broker calls. Both consume an in-process, synthetic MCP contract, alter exactly two files, preserve the unrelated file and expose those two paths in the task diff. An independent isolated worker compiles and runs four behavioral examples before and after the change. The input must compile but fail the examples before repair. A scripted model supplies the known edits, so this is an integration test, not a model-quality measurement.
- `dotnet run --no-build -c Release --project Checks -- --offline-bench` exercises all portable workload variants. See [offline benchmark definitions](decision-offline-benchmarks.md) for pairing, seeds, warm-cache priming and which values are synthetic. Under restricted native isolation, do not substitute unrestricted execution.

## Opt-in live semantic relevance

With the same secure environment and paid-use approval described below, run `dotnet run --no-build -c Release --project Checks -- --semantic-file-live`. Unlike the portable oracle, this exercise asks the actual models to judge the files. The normal read-only filesystem broker enumerates the same synthetic accented paths, reads the documents, and must identify the one relevant item or abstain on an unrelated query. Baseline uses the session model; the second arm explicitly authorizes the decision provider. The four rows record correctness separately from the route actually taken, HTTP attempts, elapsed time and reported usage. The test fails if an advisor arm silently uses only the session LLM. It is a small retrieval smoke, not a population estimate. File listing preflights before any provider call; the run is capped at 32 HTTP attempts and three minutes.

## Opt-in live multi-file benchmark

Only with securely provisioned environment credentials, authorized paid use, and a working isolated worker:

```sh
dotnet run --no-build -c Release --project Checks -- --multi-file-engineering-live > engineering.jsonl
```

Set `SUBQ_API_KEY`, `SUBQ_CHAT_MODEL`, and `SUBQ_DECISION_MODEL` through the runner's secret configuration. Do not embed credentials in commands or reports. Code Mode preflight must pass before any provider request. There are five paired seeds per arm (session model alone or with an advisor; direct tools or Code Mode). Each arm starts afresh with identical synthetic sources, the same MCP contract, the same 32,000-token task budget, a six-request advisor ceiling, and a 70-second trial deadline. Order alternates. The full suite is capped at 160 provider attempts and 15 minutes. It exits 2 before collecting data if configuration/isolation is missing; failed or incomplete runs exit 1.

The trial includes the exact model IDs, end-to-end session time (excluding setup and the external verifier), physical inference measurements, reported usage and cache hits when available, HTTP attempts, and independent artifact/diff/MCP/tool-path/behavior assertions. Earlier failed tool calls remain visible as a failed criterion even if the final answer claims success. A summary gives the sample count and nearest-rank p50/p95; with five trials the observed p95 is the sample maximum, not a production SLO. Provider cache is **not** controlled by fresh sessions; unknown cost, cache, or usage is not zero. Do not compare complete runs against incomplete or differently warmed ones without reporting those limitations. The changes are intentionally constrained; this is not a general coding leaderboard or a substitute for long-task evaluation.

Only the checks and benchmark reporting change. There is no new production tool, permission, provider, or execution path to expose on the timeline; the benchmark consumes the existing inference measurements.
