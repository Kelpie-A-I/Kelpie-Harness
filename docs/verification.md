# Verification notes

## Live provider checks

The test task asks when a lighthouse opens. Only a workspace tool has the
opening time. A successful run requires exactly one authorized read and a
correct final answer.

| Scenario | Correct | Reads | Total time | SubQ requests | Decision |
| --- | --- | --- | --- | --- | --- |
| Savant 1.4 | Yes | 1 | 4,347 ms | 2 | Provider default |
| Savant 1.4 with Snap 1.3 | Yes | 1 | 3,359 ms | 3 | No accepted reasoning recommendation |
| Local Qwen3 to Savant, then Snap evaluation | Yes | 1 | Unmeasured | 2 | Complete |

The first two rows are single end-to-end measurements. They do not establish
a speed advantage. The second row exercised fallback to the provider default.
The third row verified that the external model answered from the local
model's prior result without repeating the operation. Snap evaluated the
verified read count and answer. These seven requests used synthetic data.

The [SubQ model list](https://docs.subq.ai/markdown/using-the-api/models.md)
listed text input and output as free for both models at verification time.
That implies an estimated public list price of USD 0 for each task. No
account invoice or credit balance was checked. Pricing and availability may
change. Live checks require explicit flags and may incur charges.

## Local comparison

| Scenario | Correct | Time | Approval prompts | API cost |
| --- | --- | --- | --- | --- |
| Local LLM only | Yes | 5,457 ms | 1 | USD 0 |
| Local LLM with fixed advice | Yes | 2,280 ms | 0 | USD 0 |
| Local LLM with simulated outage | Yes | 2,245 ms | 1 | USD 0 |

All three scenarios used a real Qwen3-0.6B-Q8_0 model at temperature zero.
The simulated services isolate policy behavior. Shared prompt caching affects
timings. Local hardware and electricity costs are excluded. In an earlier
run at the server's default sampling settings, the model skipped the tool.
The task assertion detected this despite a fluent response.

## Backend

The published Release host was exercised over loopback using the authenticated
HTTP API. An unauthenticated request was rejected. The host verified the
cached runtime and model, started inference, streamed an approval event,
accepted a reply and returned the note's opening time in session history.
Two background jobs checked the same note. The wrong expected value blocked
completion before review. Correct evidence and a positive local LLM review
produced a completed goal.

The MCP, Ollama and autonomous executor boundaries use fixtures or host
bindings. A deployed Kelpie Code frontend, remote browser and desktop services
were outside this backend validation.

## Live context benchmark

Run `dotnet run -c Release --project Checks -- --measure-context` with SubQ
credentials for three rotated comparisons. Use `--measure-recall` separately
to test recovery. Each invocation caps outbound calls at 12. These commands
use synthetic data and can incur charges. The benchmark uses non-streaming
Savant 1.4 with low reasoning to read provider usage and adapts complete
messages to the harness parser. Snap 1.3 only handles context decisions.

Each seed generates twelve 90-line logs, alternating production and obsolete
staging. Six production codes appear at zero-based lines 1, 32, 45, 52, 65
and 88. The target is exact six-digit codes in order. Four codes deliberately
fall outside the retained head and tail. This is a stress test of literal
recall, not a representative sample of coding tasks. Each arm starts with
fresh session state. The extraction trigger is 4,000 estimated tokens.
The first comparison removes tools and uses identical system guidance.
The recovery arm explicitly asks the model to recall missing evidence with
the regular harness tool definitions. Its instructions and token overhead differ.

| No recovery | Correct | Mean Savant input | Mean Snap input | Median elapsed |
| --- | ---: | ---: | ---: | ---: |
| Full history | 18/18 | 13,906 | 0 | 1,322 ms |
| Deterministic previews | 6/18 | 3,334 | 0 | 1,848 ms |
| Snap selection | 5/18 | 2,457 | 4,307 | 2,894 ms |

Snap returned confident paired decisions for 13 of 36 operations. No large
output remained intact. Median decision latency was 826 ms. Savant input
fell 82.3%, or 51.4% counting Snap input as well. Total output tokens were
183, 286 and 286 respectively. Token counts are provider usage, not monetary
cost. The published SubQ rates for both models listed text as free at test
time. Account billing was not independently verified.

In the separate recovery run two of three rounds finished. Both recovered
6/6 with six recall calls, two Savant turns and two Snap batches each.
The third hit the 12-request cap before returning a final answer. It is
incomplete and excluded from latency and usage averages. Completed rounds
took 6,438 and 8,992 ms. Mean input was 14,434.5 Savant tokens plus 7,400
Snap tokens, 57% above the full-history baseline. These totals include
cached input (1,280 and 15,360 Savant tokens). Repeated trials can warm
the provider cache. This comparison does not establish cost savings.

See [raw successful rounds](context-measurements.jsonl). The final two
records use recovery. Preliminary transport and instrumentation retries
are excluded. The harness retries uncertain decisions between tool turns.
Avoid enabling this policy by default for exact log retrieval until it can
protect relevant evidence beyond preview boundaries.

### Rerun after line selection

The [nine new measurements](context-rerun.jsonl) repeat the same seeds and
placement, with tool recovery disabled. The preview and Snap arms each
recovered 18/18 codes, as did full history. Mean Savant input fell from
13,906 to 1,342 tokens in both compact arms. Snap used another 2,144 input
tokens per task, so combined input fell 74.9% with Snap and 90.3% without.
Median elapsed times were 1,646 ms full, 1,739 ms preview and 1,452 ms with
Snap. Three trials with unequal cache hits cannot establish a speed advantage.
Local selection accounts for the improvement on these repetitive logs.
This benchmark does not measure generated summaries or live TypeSafe inference.

The separate `--measure-summary` run used the same synthetic logs and
Savant for both the rolling summary and final response. The [three runs](context-summary.jsonl)
recovered 18/18 codes. Mean combined input was 1,956 tokens per task.
Median time was 8,866 ms and the slowest run took 31,939 ms. Each trial used
a fresh session so these numbers include initial summary generation and no
summary reuse. The repeating log format is favorable to line selection.

### Local delegation check

With Qwen3-0.6B-Q8_0, a read-only session, Code Mode off and one allowed
subagent, the initial short lighthouse task produced an unsupported time.
After adding the inspection requirement, the same short assignment returned
an unverified investigation instead. An explicit assignment to use the read
tool on the named note produced one successful child read and the correct
sunrise answer. The parent used only the subagent tool. No child remained
active. These are individual synthetic checks, not a reliability estimate.

### Seven decision points

Run `dotnet run --project Checks -- --decisions` for the synthetic
[decision sample](decision-sample.jsonl). Both automatic model aliases
resolve to Savant. Two synthetic prior turns trigger context selection.
The harness simulates an operator granting access to the test note.
Success requires a single read, the exact value and a complete goal verdict.

| Scenario | Requests | Savant input + output | Elapsed |
| --- | ---: | ---: | ---: |
| Savant | 3 | 1,882 | 5.65 s |
| Savant + Snap | 9 | 1,329 | 6.25 s |
| Simulated decision outage | 3 | 1,785 | 2.81 s |

All three passed once. Snap responded at all seven points, abstaining on
routing and approval. The harness asked for approval. Snap chose to keep
context, so this measures the decision path rather than compression quality.
The simulated outage fails immediately. It does not measure timeout latency.
These token counts exclude decision calls. Prices were unavailable and the
sample cannot establish cost savings or a reliable latency difference.

After enabling concurrent routing, skill selection and reasoning for advisors
that explicitly support parallel calls, a [second sample](decision-parallel.jsonl)
passed all three cases. Savant alone used 1,831 chat tokens in 5.20 s,
Savant with Snap used 1,322 in 5.13 s and simulated outage used 1,865
in 4.88 s. The latency difference between the first two cases is small
relative to variation between runs.

### Decision regression suite

Run `dotnet run -c Release --project Checks -- --decision-suite` to
exercise three synthetic tasks in three provider configurations, with at
most 84 paid requests. Each case requires one read, exact output and a
passing goal verdict. The [first run](decision-initial.jsonl) passed 7/9.
Two cases requested a verbatim code but did not specify whether surrounding
text was allowed. The [second run](decision-suite.jsonl) explicitly requested
only the code, keeping exact comparison. It passed 9/9.

| Configuration | Median duration | Savant tokens for three tasks | Requests |
| --- | ---: | ---: | ---: |
| Savant alone | 4.107 s | 5,769 | 9 |
| Savant with Snap | 4.242 s | 4,249 | 27 |
| Simulated decision outage | 4.209 s | 5,853 | 9 |

The outage throws immediately. These samples do not model timeout behavior,
show provider billing or establish a statistically significant improvement.
Both model aliases use Savant. A separate live `--switch` check exercised
the local Qwen3 model followed by Savant and an independent Snap verdict.

### Platform and reliability checks

* `--endurance` exercises a 1,000-turn conversation with repeated summaries,
  a stable initial constraint, a marker that must survive each handoff and
  800 child tasks distributed across 100 sessions. Synthetic providers avoid
  external traffic and isolate harness overhead.
* `--soak` repeats this workload for five minutes. It checks that final
  retained managed memory is within 32 MiB of the initial sample and that
  the last quarter of runs averages less than twice the first quarter.
  Memory samples use forced collection. These are regression thresholds,
  not process RSS limits or a production service objective.
* `--wsl-policy` runs the WSL Linux command arguments on Linux with the
  installed SDK and identity path mapping. It exercises workspace masking,
  shell output and a Roslyn calculation without Docker. It cannot verify
  Windows drive mappings, WSL startup or host-specific virtualization.
* `--native` tests the desktop paths when the intended runner is selected.
  For WSL, use a configured Windows machine and the platform guide.
