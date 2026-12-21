# Decision Engine offline benchmark fixtures

Run these deterministic fixtures without provider credentials. They exercise the
Harness and, in the native suite, the existing Code Mode worker. They do not
call an external API, generate code with a real language model, establish
provider accuracy, or measure external price, throughput, or latency. See
[provider benchmark history](decision-benchmarks.md) separately.

```sh
dotnet build Checks/Checks.csproj -m:1 -c Release -warnaserror
dotnet run --no-build -c Release --project Checks -- --portable
dotnet run --no-build -c Release --project Checks -- --offline-bench > offline.jsonl
dotnet run --no-build -c Release --project Checks -- --offline-bench-native > native.jsonl
```

The native suite first checks that the configured isolated worker can execute a
harmless constant-return script. If that fails, the suite emits a `blocked`
record and exits 2 without collecting native trials. Run this suite in a
supported native CI runner rather than weakening isolation. Either suite
returns 1 when a completed trial does not meet its invariant.

## Workloads

Each case/configuration has five repeats with identical round inputs for
comparison groups. Order is rotated and reversed across rounds. Unrelated
subagent and endurance assertions are counted as correctness evidence, not
treated as comparable token or performance data.

| Workload | What the fixture verifies | Important limit |
| --- | --- | --- |
| Named-read routing | 24 independent exact reads per repeat; A, C, D, E, G, H behavior; same exact evidence, no repeated reads; fallback during synthetic advisor outage | D is a legacy advisor shim, not live SubQ with all seven hooks. C applies extraction policy; a short read is not a context stress test. |
| Large context | Five synthetic log results with at least 145,000 estimated tokens per round; protects original instruction and marker; compares full input with decision-only and local-first hybrid projection | Uses Harness estimates, not a vendor tokenizer. No provider latency or archival round-trip is measured by this fixture. |
| Repository exploration | 500 synthetic C# names and deterministic authorized read grants; verify every read, including one deterministic target | In-memory registered resources, not filesystem discovery or semantic review of a repository. |
| Semantic file selection | 100 intentionally similar candidates, labeled expected results, real batching, stable IDs, and out-of-order fixture responses | The oracle is deterministic; does not establish paid model relevance or recall. |
| Batch classification | 100 unique ticket classifications per round; sequential versus batch; cache cold versus exact duplicate after priming | Warm means the Harness decision cache, not an external provider prompt cache. Priming does not count toward measured usage, elapsed time, or CPU in the classification segment. |
| Multi-agent | Runs the portable subagent fixture assertions five times | Not a paid multi-agent benchmark or evidence that the advisor should rank summaries. |
| Goal | Fails first evidence check, succeeds on a second attempt only after independent evidence passes | Not proof that all Goal retries are idempotent. |
| Long session | Runs the 48-turn continuity fixture five times with protected constraint and evidence | Wrapped fixture usage measurements are unknown, not zero. |
| Trivial task | Exact no-tool response; counts any advisor call without making a performance claim | Nonzero calls identify overhead, not a functional failure. |
| Intelligent Code Mode (native) | Four arms over the same five tickets: individual tools, fixed local C# script, fixed semantic script, fixed batched semantic script; checks accuracy, read counts, and advisor calls | Scripts are fixed by design; no real generated-script quality or economics is measured. |
| Build recovery and bug repair (native) | Compiles a fixture with a missing semicolon; proves invalid arithmetic separately; compiles the repaired formula and checks a numeric case | The fix is supplied, not generated. The worker must pass preflight. |

## Output

Stdout is JSON Lines. It contains one `metadata` record (fixture IDs, runtime,
OS, repeat count and metric definitions), one `trial` per execution, and one
`summary` for each workload, variant and cache regime. The native preflight
can emit `blocked` instead. Trials include expected/correct, a validity flag
for additional invariants such as no duplicate reads, exception type, elapsed
and host CPU time, process-lifetime peak working set, and available counters.
Summaries include sample count, pass count, total counters, and elapsed mean,
median and sample standard deviation. A null metric is unobserved; zero
external requests and zero external cost are properties of the fixture. The
peak working set is not a measurement of isolated worker memory. Treat local
timings as host-dependent; do not compare with live runs unless stated.

## First verification

Release build with warnings treated as errors, the existing 196 portable
assertions, and all 95 new portable trials (19 configurations) passed on the
`ec6905f` code baseline with this fixture added. For the paired read fixture,
adaptive mode used 120 versus 240 simulated chat calls and performed the same
120 correct reads across five repeats. It also consulted the advisor, so this
does not imply reduced total provider requests. In cold classification, seven
fixture batch calls versus 100 sequential calls per round produced identical
100/100 outcomes. Both warm runs made zero new calls after priming; the trivial
adaptive fixture still consulted the advisor once per turn.

Native preflight was blocked by the cloud runner's restriction on
bubblewrap's network namespace setup; no native timings were retained from
this environment. Expanding and repeating the complete paid A–H matrix,
forcing equivalent paid prompt-cache states, and adding fresh live Jev
evidence remain separate work. Published older live runs and their limitations
are not replaced by this fixture.
