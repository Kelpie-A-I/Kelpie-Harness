# Decision engine measurements

An exact named read cut Savant calls from ten to five and estimated total cost by 44.7%. A repair task used three fewer Savant calls but cost 5.8% more. For five small tickets, native tools were cheaper than generating a script. Choose local code for exact filters and batch independent semantic questions when the script is already justified.

## Method

Five rounds per variant on synthetic data with subq-savant-1.4 and subq-snap-1.3. Each table totals calls, tokens and estimated microdollars across rounds. Timing columns are per-run mean, median and sample standard deviation in milliseconds. [SubQ rates](https://docs.subq.ai/markdown/using-the-api/models.md) used for this snapshot in USD per million tokens were 0.05 for fresh chat input, 0.005 for cached input, 0.25 for chat output and 0.02 for Snap input. Snap output was free. Prices may change. These are estimates, not invoices. Simulated failures have no external decision charge.

Run `dotnet run -c Release --project Checks -- FLAG` with environment credentials and one flag below. These experiments spend credits. The request ceilings are independent of dollar budgets. Results cover implementation snapshots during development. Host CPU and peak working set in the script records cover the host process, with a cumulative high-water mark rather than isolated worker memory.

|Flag|HTTP cap|Raw records|
|---|---:|---|
|--engine-bench|250|[Routing](decision-routing.jsonl), [earlier policy](decision-routing-initial.jsonl)|
|--sdk-bench|65|[Fixed scripts](decision-sdk.jsonl)|
|--code-comparison|175|[Generated scripts](decision-code.jsonl)|
|--engineering-bench|175|[Repairs](decision-engineering.jsonl)|

The routing order rotates by round. The short context control enables local extraction without Snap. The SDK-enabled lookup took the direct route and did not exercise the script API. The outage uses live chat with a simulated advisor failure. The separate [legacy suite](decision-engine-baseline.jsonl) covers prior integrations. These controls do not constitute a full factorial test of all integrations on every workload.

### Routing

|Mode|Pass|LLM calls|Input|Cached|Output|Decision calls|Decision tokens|Est. µUSD|Mean ms|Median ms|SD ms|
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
|baseline|5/5|10|6125|2560|469|0|0|308.3|2099|2208|645|
|code|5/5|10|5025|1152|504|0|0|325.41|4833|3478|3098|
|context|5/5|10|7055|4480|399|0|0|250.9|2314|2119|532|
|hint|5/5|10|7055|3840|510|5|665|320.75|3121|3099|842|
|adaptive|5/5|5|3695|1280|121|5|655|170.5|5249|1153|9414|
|sdk|5/5|5|3995|256|53|5|655|214.58|1830|1856|462|
|outage|5/5|10|7055|3456|446|5|0|308.73|2628|2255|908|
|shadow|5/5|10|7055|4480|357|5|655|253.5|3809|3605|1073|

### Fixed SDK scripts

|Mode|Pass|LLM calls|Input|Cached|Output|Decision calls|Decision tokens|Est. µUSD|Mean ms|Median ms|SD ms|
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
|local|5/5|0|0|0|0|0|0|0.0|1018|1014|109|
|sequential|5/5|0|0|0|0|25|2437|48.74|2762|2768|142|
|batch|5/5|0|0|0|0|5|1382|27.64|1549|1448|215|
|bulk|5/5|0|0|0|0|35|24445|488.9|3622|3571|124|

### Code

|Mode|Pass|LLM calls|Input|Cached|Output|Decision calls|Decision tokens|Est. µUSD|Mean ms|Median ms|SD ms|
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
|tools|5/5|10|7628|2048|1245|0|0|600.49|4421|4251|548|
|local|4/5|11|7285|3328|2087|0|0|736.24|7733|6935|2980|
|semantic|5/5|10|6694|3072|2121|25|2414|774.99|8782|8710|663|
|batch|5/5|15|14228|6016|5853|5|1274|1929.41|16015|16094|3521|

### Engineering

|Mode|Pass|LLM calls|Input|Cached|Output|Decision calls|Decision tokens|Est. µUSD|Mean ms|Median ms|SD ms|
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
|baseline|5/5|29|39292|19712|2511|0|0|1705.31|11138|11397|1149|
|adaptive|5/5|26|52390|35328|2665|14|5426|1804.51|12520|11351|3008|

## Interpretation

- On the named read, adaptive input fell 39.7%. A slow first adaptive trial drove the mean above baseline despite the lower median. The earlier multi-option policy often recommended the read without executing it. Binary confirmation addresses the ambiguity when exactly one known key is present.
- For identical fixed scripts, grouping five questions cut requests by 80% and decision tokens by 43.3%. Bulk classification returned 500 correct labels across 35 requests. Local classification needed no network calls.
- For generated scripts, one local trial read ten times instead of five and failed the strict check. The semantic variant saved 12.2% of chat input versus tools, below the 25% target. The generated batch variant increased chat tokens and total cost despite fewer decision requests. A lower provider request count alone is insufficient.
- Both repair variants passed all five Goals. Each synthetic tree contained 499 distractors and one broken invoice function. The objective supplied a filename pattern. The verifier compiled the function in the worker and checked three examples. This measures targeted discovery and repair, not semantic review of 500 source files.
- The earlier [large-context experiment](context-decision-baseline.csv) compared full logs, deterministic previews and Snap selection. In the first round both extraction paths used 1,356 input tokens versus 144,946 for full logs. Most of this reduction came from deterministic extraction.

## Observed cache coverage

Provider cache state was not forced. Positive cached input can represent partial reuse. The following split uses observed chat usage and cannot isolate a causal cache effect.

|Workload|Mode|Zero cached runs|Positive cached runs|Mean ms zero|Mean ms positive|
|---|---|---:|---:|---:|---:|
|routing|baseline|0|5|—|2099|
|routing|code|2|3|3353|5820|
|routing|context|0|5|—|2314|
|routing|hint|0|5|—|3121|
|routing|adaptive|3|2|8165|876|
|routing|sdk|4|1|2002|1141|
|routing|outage|0|5|—|2628|
|routing|shadow|0|5|—|3809|
|code|tools|1|4|4251|4464|
|code|local|0|5|—|7733|
|code|semantic|0|5|—|8782|
|code|batch|0|5|—|16015|
|engineering|baseline|0|5|—|11138|
|engineering|adaptive|0|5|—|12520|

## Validation of the routing hardening (2026-12-21)

Tested [5e60c5f](https://github.com/Kelpie-A-I/Kelpie-Harness/commit/5e60c5f284bd2ceb1b999cd2c47cfa0433dceef1). The complete Release solution built with no warnings or errors, and 196 local portable checks passed. The [platform workflow](https://github.com/Kelpie-A-I/Kelpie-Harness/actions/runs/50827203320) passed portable and native isolation checks on Linux, macOS and Windows, including the separate Windows WSL 2 step.

The live `--subq` and `--subq-agents` checks passed with Savant 1.4 and Snap 1.3 on synthetic inputs: 2 HTTP requests without the advisor, 3 with the advisor, and 7 for the delegation check (12 total). Jev passed offline provider contract checks; no credential was available for a live Jev run.

### Partial routing rerun

The synthetic `--engine-bench` rerun was interrupted by the benchmark environment's network policy. It emitted [37 of 40 planned rows](decision-routing-5e60c5f.jsonl), logging 90 HTTP requests across those rows. Counts and medians below cover only the recorded rows. Input, cached input, output, and decision tokens are sums; cached input is a subset of input.

|Mode|Rows|Passed|HTTP requests|Savant calls|Input|Cached input|Output|Decision tokens|Median ms|
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
|baseline|5|5|10|10|6125|2048|465|0|5605|
|adaptive|5|5|10|5|3695|0|76|655|1172|
|sdk|5|5|10|5|4140|256|61|655|1003|
|code|4|0|15|15|8526|3968|1456|0|7073|
|context|4|4|8|8|5644|3840|301|0|2062|
|hint|4|4|12|8|5644|4480|285|532|2119|
|outage|5|5|10|10|7055|4480|404|0|1921|
|shadow|5|5|15|10|7055|3840|372|655|2483|

Both baseline and adaptive passed all five named-read trials. Adaptive halved Savant calls while total HTTP requests stayed at 10. Baseline had partial cache reuse; adaptive had none in this rerun. These are workload-specific measurements and do not establish general cost savings. The SDK variant used direct reads; it did not exercise semantic decisions inside a script.

The benchmark host blocked bubblewrap's network namespace initialization, so the four Code Mode rows are not valid performance measurements or evidence of a Code Mode regression. The native platform workflow used separate runners and passed. This rerun does not replace the historical benchmarks above or complete the planned benchmark matrix.

### Generated C# attempt diagnostics

`--code-comparison` reports `scriptAttempts` per trial. Each entry counts nested tool
requests, read requests, successful reads, repeated successful reads of the same
resource inside that invocation, and decision SDK requests. A read of the same
resource in a later invocation is fresh and belongs to that invocation. The
optional failure category and compiler diagnostic IDs contain no script source,
output, arguments, paths, or runtime error messages. The workload, scoring,
exact-read and logical-call checks are unchanged.
