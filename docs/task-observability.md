# Task observability

The authenticated Host exposes a read-only completed-task timeline and
usage breakdown. The existing session event stream and history endpoints
are unchanged. This backend has no UI, exporter, or background polling.

## Read a session and a completed task

Use the Host's bearer token and the exact project of the session. Only
the trusted client, not a tool or model, should call these endpoints.

```text
GET /sessions/{sessionId}/tasks?project=example
GET /sessions/{sessionId}/tasks/{taskId}?project=example&after=0&limit=100
```

The session response includes task summaries and session-wide usage. A
single `send`, `ask`, `plan` or `continue` creates one task. A Goal uses its
job ID and covers its attempts and evidence assessment as one task.
Completed tasks have wall-clock timestamps, monotonic duration, attempt
count and an outcome, including pending, failed or cancelled. Active
tasks appear in the list but do not have a completed timeline. Unknown
tasks or a mismatched project return 404.

Read the timeline with an exclusive `after` sequence number. Use
`nextAfter` while `hasMore` is true. The maximum page size is 256. A
`gap` means older entries were discarded; the response does not silently
fill in missing events. A timeline retains the last 256 events, and a
session retains the last 16 completed tasks. The existing protected
checkpoint persists those completed views and cumulative totals when it
is enabled. An active task interrupted by process loss does not become
a recovered completed timeline. Forks start with their own empty
observability view. The project parameter scopes the requested record;
the Host bearer token is still the authority boundary of this
single-operator loopback API.

Timeline events include message roles, turn/Goal boundaries, tool
starts and outcomes (with correlated local IDs), approvals, operations
of subagents, failures and cancellation. This projection deliberately
omits message contents, raw tool IDs, argument and result payloads,
credentials, raw headers and exception messages. Use the separately
authorized conversation history for original content. The new API
sends no data to any provider and does not alter execution policy.

## Build a timeline from recorded spans

A task exposes wall duration, full-task `traceCounts`, usage rows and
paged events. Counts survive event eviction. Tool counts include admitted
broker dispatches, including nested calls; a supplemental MCP span is
not another tool dispatch. Model and decision counts are separate.
Reported and estimated costs, input/output/cache tokens and timings
remain grouped by the actual provider/model/profile. A value with no
provider report remains unknown.

Each event has a sequence and a monotonic offset in milliseconds from
task start. A span has an opaque `id`, optional `parentId`, start offset,
duration and status. Start and finish events share the same ID; an
inference record is emitted once with measured start and end. Display the
final record for each span ID instead of summing both events. The parent
link is causal, not an instruction to serialize the spans: asynchronous
subagents can outlive the tool that launched them, and independent spans
may overlap. Missing durations do not become zero-duration operations.
`unpairedSpans`, dropped-event counts and the cursor gap distinguish an
incomplete recorded trace from a complete one. A span may refer to a
parent outside the current page or an evicted event.

A Code Mode call is one outer `code_mode` span. Its brokered operations
are nested tool spans; an actual MCP invocation is a child of the
corresponding tool, not a second execution. Decision SDK calls and
configured classifier/image requests follow the active script span.
Approval spans start when the user interaction is published, end when
answered or cancelled, and link to the corresponding tool. A worker
handoff covers queue admission through execution start (or its terminal
queue outcome). Worker spans carry the subagent, its parent and profile.
Actual inference identity is recorded on each model span, independently
of which model another worker or the coordinator used. An applied
reasoning effort, where available, is metadata on that LLM call.

For each physical decision call the trace records the mechanism, the
specific hook or hooks, questions sent and well-formed answers received.
A validated answer is not a claim that the Harness took the advice.
Use related outcome events (for example `tool_routed`, `approval_automatic`)
to show application and fallback. A cached or skipped decision is not
a new inference request. Batch spans count once, not once per question.
A named skill can be selected and fail to load; only a completed load
means it was added to the request context or returned by the skill tool.
Neither event claims the model followed it. MCP metadata contains the
configured connector label and authorized operation name, never an
endpoint, credential or decoded payload.

Use these events for visual playback only. Reading or replaying a trace
does not repeat any operation. Tool payloads, prompts, answers and raw
provider metadata do not enter the trace; existing authorized history
remains the source for any permitted output view. Traces restored from
older checkpoints can lack the new span/count fields.

## Interpret usage

- Rows separate LLM and Decision Model and identify the configured
  provider, model and profile when available. Input/output counts
  are sums of provider reports, not approximations. Unknown reports
  are tracked independently, so partial totals are not mistaken
  for complete billing. Cache-read, cache-write and unreported cache
  input are separate. A zero is different from a missing count. Cumulative
  token counters saturate at the signed 64-bit maximum; a total equal
  to that maximum is a lower bound, not a guaranteed exact total.
  The shared token budget reconciles valid receipts on interrupted as
  well as completed requests (explicit zero refunds the reservation;
  estimates fill missing counters for budget enforcement only, never
  below a known incomplete input subtotal).
  Exhaustion blocks subsequent dispatches
  without replacing the original stream failure.
- Duration is elapsed time spent in the model adapter/logical request.
  Summed inference time can exceed task wall time when work runs
  concurrently. HTTP-level retry attempts within one adapter call do
  not inflate the logical request count; actual model context retries
  and each physical decision dispatch are accounted separately.
- A streamed LLM request records `responseTiming.timeToFirstTextMs`
  from the logical request start to its first nonempty text delta,
  including setup and any HTTP retry wait. This measures when the
  Harness received text, not when the server generated its first token.
  A buffered response can have first-text latency but no measured
  streaming rate. A partial response can preserve this latency in its
  inference event without producing a throughput sample.
- `responseTiming.providerGeneration` uses the provider's output
  token count and native generation duration, currently Ollama's
  documented [`eval_count` and `eval_duration`](https://docs.ollama.com/api/chat).
  It reflects the model's reported output, not necessarily only
  user-visible text. It excludes prompt evaluation and response transit.
- `responseTiming.observedStream` is a client-side delivery rate for
  completed text-only streams with a positive span from the first to
  the last text delta and a compatible provider-reported text token
  count. The Chat Completions adapter reads
  [`completion_tokens_details.text_tokens`](https://developers.openai.com/api/reference/resources/chat/subresources/completions/methods/create)
  when supplied. This estimates display throughput, not server decode
  speed: chunks can be batched, and provider total output tokens can include
  hidden reasoning or framing. Missing timing or compatible counts,
  single chunks and nonstreaming decision calls yield no rate.
- Both rates expose `outputTokens`, `durationMs` and
  `tokensPerSecond`. Task/session usage rows retain separate
  duration-weighted rates and sample counts, alongside mean first-text
  latency for completed requests with text. A rate sample counts as
  one logical request, and samples with different sources are not mixed.
- Provider-reported USD and USD estimated from configured token rates
  are separate. The estimated amount for input with unknown cache
  accounting uses the regular input rate for that portion. Unpriced
  requests are counted, and neither value is a billing statement.
- `rateLimits` is the latest provider-reported request/token window
  snapshot in that row, with its observation time and reset times where
  reported. The current adapter supports the documented OpenAI API
  Chat Completions and Responses headers; it does not fetch account
  balances, billable credit, or subscription quotas. Other providers
  and absent headers remain unknown. Snapshots are not summed and may
  be stale when a client reads them.
- Session counts remain cumulative after detailed tasks rotate out.
  To bound accidental model-profile churn, the usage breakdown caps
  the number of identities and groups further usage under an unknown
  identity rather than retaining unbounded rows. Model usage outside
  these tracked tasks (for example branch handoff) is not in this view.

## Subscription quota snapshots

`GET /sessions/subscription-quotas` requires the same trust token as
other Host reads and is not cached. This is distinct from API requests
and tokens per minute. A host can register an `ISubscriptionQuotaSource`
for an already-connected and user-authorized account transport.
`CodexSubscriptionQuotaSource` accepts a trusted callback returning the
JSON-RPC result of the official Codex app-server
[`account/rateLimits/read` contract](https://github.com/openai/codex/blob/main/codex-rs/app-server-protocol/schema/json/v2/GetAccountRateLimitsResponse.json).
The host must keep the transport scoped to the authorized account and
supply an opaque local account alias; do not read credentials, spawn a
login or route external endpoints through the callback.

A snapshot contains provider, source, optional opaque account scope,
observation time and metered windows. Five-hour (300 minutes) and
weekly (10,080 minutes) windows are recognized by the reported duration,
not by primary/secondary position. Other windows are kept separately.
A zero percentage is distinct from an unknown percentage. Reset times
are provider-reported and do not imply a new balance if stale. By default
the standalone Host registers no Codex app-server transport and reports
`unavailable`. To opt in with an already authenticated local Codex CLI,
set both `KELPIE_CODEX_QUOTA_ACCOUNT` (opaque local alias) and
`KELPIE_CODEX_QUOTA_BINARY` (absolute path to the trusted `codex`
executable). `CodexAppServerQuotaSource` performs a bounded stdio
`initialize` → `initialized` → `account/rateLimits/read` handshake from a
temporary working directory, discards stderr and raw account fields, and
never reads credentials, spawns a login, or infers subscription limits
from API headers. Reading subscription quotas is a read-only Host query
and records no completed-task execution trace.

## Add trace coverage for a Harness feature

1. Check whether the feature runs, delegates, authorizes, waits for or
   changes an operation. If not, record why the trace is not applicable.
2. Reuse `Session.Dispatch` for actual tools, including script and
   retrieval children, `InferenceTelemetry` for a model request and
   `DecisionEngine.Query`/`MeteredAdvisor` for decision dispatch, setting
   an explicit hook label at its call site. A new execution boundary
   outside these paths can use `ExecutionTrace.MeasureAsync` and the
   normal activity callback. Keep its name a stable machine label.
3. Carry the current parent in the existing trace scope; start timing
   just before the real operation. Close exactly once for success,
   failure or cancellation, including in asynchronous paths. Use
   monotonic timestamps and do not synthesize outcomes after a loss.
   Use nullable fields if data is unavailable, and report projection
   gaps rather than presenting incomplete data as complete.
4. Carry only validated configured identifiers and documented numeric
   metadata. Never expose prompt text, raw arguments/results, secrets,
   file paths, hidden reasoning, raw exceptions or provider payloads.
5. Test the real session or broker entry point. Verify parent/owner
   links, start/finish or an honest incomplete status, metrics without
   duplicates, denial/cancel where applicable and no sensitive data.
   Update this coverage matrix in the same change.

| Operation | Trace source | Regression coverage |
| --- | --- | --- |
| LLM, Auto and reasoning | Logical stream, identity and selected effort; distinct timing sources | Portable timed fixtures and authenticated streaming Host smoke |
| Decision hooks | Model, skills, reasoning, routing, context, approval, Goal, semantic retrieval, output screening, child report and Code Mode SDK at real dispatch | Portable task/decision fixtures, including semantic consistency across session, advisor, mixed and fallback routes (no extra inference for a contradiction); native SDK integration and authenticated Goal smoke |
| Native/host tools and approval | Shared dispatch span and interaction wait | Portable task checks; approved, cancelled and redacted HTTP runs |
| Nested Code/Code Mode | Outer execution span with broker, MCP, decision and configured script-model children | Portable nested broker test and platform-native worker test |
| Recoverable Code Mode argument failure | Failed LLM and correlated pre-dispatch code_mode result with fixed invalid_code_arguments source; no broker/worker child or replay. A canonical provider-opted-in forced stop follows this same path, not a new span or success. Native worker errors expose a bounded category in the outer span. | Fragmented and ambiguous forced-stop provider fixtures; authenticated Host schema, rejection receipt, parent linkage and redaction; native approved/denied/corrected-script and failure-category tests |
| Code Mode typed contracts and compiler diagnostics | Catalog/help/diagnostic formatting creates no new execution; compile failure retains the existing failed outer code_mode span with fixed code_mode_compiler source and no broker child, corrected execution has its normal broker spans. Call outcome summaries are model-facing and never logged as raw trace metadata. Tools.CallText projects the existing broker result inside the worker, never issuing an extra call or span. Expression-specific compiler hints are not traced. | Portable catalog/compile-only fixtures; native compiler rejection/correction through Session proves failed outer span, one corrected effect using the text helper, matching parent and no raw identifiers. |
| Unobserved and unfinished broker requests | Directly discarded SDK tasks fail before execution on the existing outer compiler span. A terminal success with an unconfirmed broker request instead closes the outer span as failed with `code_mode_incomplete_broker`; already emitted broker/MCP spans remain distinct and no duplicate approval or operation is created. Only fixed categories enter the trace. | Portable semantic checks and native session fixture: a synthetic approved operation remains unconfirmed; state is not committed, its outcome is verified once by a separate authorized read, and the failure stays visible. |
| Skills / MCP | Selection, load completion and authorized connector invocation | Portable graph check and real loopback MCP/skill Host fixtures |
| Small-window history projection | Each auxiliary inference keeps its normal model/span/usage, including a late numeric receipt after an unusable note. Only an accepted view emits the existing compacted event. A blocked preflight carries one monotonic owned span with a fixed reason, never prompts, schemas, evidence or notes. An identical previously attempted summary that made no committed progress emits a bounded, owned `context_summary_duplicate_blocked` or `context_summary_attempt_limit` outcome, without a second inference span or charge. No attempt fingerprint enters the trace. | `Checks -- --small-context`: Chat wire, 2K–12K, partial fit, cancellation, paired tools, images and no replay; `Checks/small_context_host.py`: authenticated Host through Ollama; `Checks -- --context-summary-replay`: terminal Chat SSE usage, soft/hard refusal, protected recovery and distinct replanning. |
| Scoped credential use | Per-dispatch authorization decision plus opt-in bounded approval wait; purpose, monotonic duration, parent and actor only. Source-fork summaries keep their own task scope. No secret, ID, label, endpoint or header. Operator lifecycle changes are not task actions. Failed guarded model streams retain only the final reported numeric receipt (no payload or throughput). | Portable authorization/ownership, filtered guarded Chat, cancellation and deduplicated receipt checks; synthetic HTTPS Host tests verify no timeline/checkpoint leak |
| Agent credential enrollment | Native and nested broker tool spans with parented credential_requested / credential_resolved interaction; monotonic timing, actor and outcome only. No target, endpoint, field names, reference or values. | Portable enrollment, cancellation, expiry and actor checks; authenticated Host and native Code Mode regressions. Media-type validation does not create or resolve interactions; an accepted UTF-8 JSON form records the same single resolution. Display-safe pending interaction separate from trace. |
| Worker and handoff | Queue, execution, hierarchy and profile; separate inference identity | Portable concurrent/nested workers, queued and running deadline vs explicit stop (`timed_out` vs `cancelled`), and HTTP distinct child model |
| Goal, retries and failures | Attempt and status markers; single usage receipt per logical request | Portable retries, failures and cancellation; authenticated Goal smoke |
| Retention and recovery | Gaps, stable sequence, cumulative counts, encrypted checkpoint | Portable wide-task and restart checks plus Host restart |
| [Current context usage](context-usage.md) | Read-only view of an existing request after projection. It performs no operation, sends no inference and emits no duplicate span. | Session context checks plus authenticated Host reads that leave a completed task trace unchanged |
| Interrupted provider transport | The existing inference span and task remain failed, or cancelled when the run is cancelled. A 502 is an HTTP projection, not another attempt. Known usage is preserved; an absent receipt is not zero. | Authenticated transport interruption fixture, context usage and restart checks. |
| Interrupted Chat Completions receipt | Existing LLM inference span records the last merged usage even on overflow, terminal SSE errors with usage, filtered completion, premature EOF, invalid frame or tool arguments, interrupted read and cancellation. Terminal status stays failed or cancelled, and failed streams do not produce throughput samples or complete messages. | Context usage checks through Conversation and completed-task timeline, covering complete, split, partial and absent provider counters on each termination; blocked recovery after an exhausted budget, successful budget reconciliation and saturated counters |
| Receipt-calibrated context admission | Each physical primary inference carries its structural and final preflight estimate beside, not instead of, the provider input receipt. A local refusal emits `context_preflight_blocked` and no inference; helpers do not emit a second primary span. | Portable corpus and Runtime admission/recovery checks; authenticated Host checks a 3,700-token limit, real transport, restart, safe metadata and a refusal without replay. |
| Desktop and Sky overlay | One terminal presentation outcome under each observed task tool action, independent of input delivery; only fixed stage/reason categories can accompany it. Passive holds, clears and a single confirmed-click receipt are in the bounded per-lease journal, not extra tool actions or invented tasks | Portable, HTTP/stdio, private D-Bus acceptance; no titles, pins, raw coordinates or animation events |
| Multiple desktop presentation actors | Confirmed tool spans remain in their originating authorized main conversations; bounded journal exposes lease-local actor ordinals, never renderer handles | Shared-surface actor isolation, explicit approval, anti-replay, cancel/drain and redaction tests |
| Subscription and API limits | Opt-in Codex app-server stdio transport versus API header snapshots (read-only Host query; no task trace) | Schema fixtures, stdio subprocess fixture, retry fixture and authenticated default/opt-in HTTP responses |

## Validate locally

```sh
dotnet build -m:1 -c Release -warnaserror
dotnet run --no-build -c Release --project Checks -- --task-observability
dotnet run --no-build -c Release --project Checks -- --trace-native
python3 Checks/task_observability_host.py "$(command -v dotnet)" Host/bin/Release/net10.0/Host.dll
```

The native test requires the platform's normal process isolation. The Host smoke requires port 5248 to be free, starts its own loopback
fixture providers, and sends no requests to paid or real models.

### Long-session recovery

An authenticated Host checkpoint can reuse a model-authored context handoff.
The first eligible task records one `context_handoff_restored` event, without
notes, prompt content, extra usage or a synthetic model span. Any actual
inference still records its own span. The portable `--context-recovery` check
covers repeated restart, mismatched model identities, missing or excluded
handoffs, temporary policy rejection followed by an eligible retry with or
without another restart, permanent revocation, history advancement, and absence
of private text from the timeline. A denied attempt records no restored-handoff
event or compaction call; the later eligible task records the event only when
it consumes the recovered projection.

For a process-level check, build the solution in Release and run
`python3 -B Checks/context_recovery_host.py "$(command -v dotnet)" Host/bin/Release/net10.0/Host.dll`.
It binds loopback only and requires port 5248 to be free. No provider keys
or paid calls are used. A separate interrupted pending interaction verifies
that a review-required rejection returns actionable metadata and makes no
inference call. A rejected command does not create a new execution trace.

Parallel foreground delegation admits eligible calls in the coordinator’s declared order even when intervening requests are rejected by validation or by an operator hook. Only admitted children emit child spans; denied calls keep their own ordinary tool result. The portable admission regression verifies that a later child cannot take an earlier eligible child’s last slot.

Retrieval with incomplete individual judgments reports an inconclusive result, not confirmed absence. This resolution is local, emits no additional inference span or payload, and does not retry. The portable coverage cases check counts for the existing session and decision routes.

Semantic coverage is derived from the existing authorized listing, 16 candidate slots and bounded previews. It reports scope and counts without additional tool or provider spans or path disclosure. Portable tests cover 0, 1, 16, 17 and 39 listed entries, aliases, filtered entries and a denied link fixture; the native fixture still requires a supported sandbox.

A hard-window summary that reaches a confirmed output limit can record a `context_summary_replanned` outcome with the owning task/child and monotonic span. It means a smaller whole-turn source was selected, not that compaction succeeded. Every actual auxiliary request still has its own inference span and receipt. The parent's timeline also forwards child replan, replay-block and preflight outcomes with the actual child and parent span; a blocked child is not a completed compaction. No partial note, source, prompt or fingerprint is exposed. A response-only inference after the tool budget is exhausted retains the existing primary span; no synthetic tool span is added. Run `Checks -- --context-refit` for Chat wire fixtures and `Checks/context_refit_host.py` for the authenticated Host/Ollama boundary.

A statically typed task used as the script's output now shares the ordinary pre-execution compiler-failure span (`KCM002`), with no broker child. The host projects numeric broker counts separately from the script's output when building provider requests. This creates no span or additional operation; the original broker, MCP and approval spans retain their own ownership, status and timing. The Code Mode native reliability gate verifies a local-only claim, rejected task-valued mutation, a caught failed call and an independently verified single approved action. Portable wire fixtures check all five adapters, including missing evidence and forged-looking script text.

Foreground delegation returns a report in its original result. On native-tool turns the coordinator sees only starts still permitted by its run limits, a background wait only for existing tickets (status can still return an empty list), and report reads when reports exist. The projection is advisory: it performs no work, creates no trace or request, and cannot authorize a child. A fresh decision route uses the same eligible native catalog. Dispatch still validates policy and profile revision. Pre-queue argument, policy, collection capacity, limit, model, profile and resume failures tag the existing failed tool span with a fixed reason, not the assignment, profile text or arguments. A wait without an open ticket does not repeat execution or return a previously withheld report. Controlled Chat wire checks verify truthful recovery within the original budgets, and compare actual requests, rejected admissions, queued/started/ended children and returned reports.

When the parent is effectively read-only and parallel reads are explicitly enabled, foreground children use the same bounded reader pool even if the general worker-write switch is enabled. A genuinely write-capable or explicitly sequential parent is not parallelized by this change. The existing queued/start/end spans, ordered reports, approval and shared accounting remain unchanged. The loopback pool check measures overlapping physical child requests independently of trace overlap and verifies denied effects and an approved, serialized writable control.

Compact retrieval judgments and their bounded deadline use the existing tool, session inference, optional advisor and usage boundaries. A fixed `assessmentIssue` in the tool result describes incomplete evidence; it is not a new model request or a second span. A language-model stream may complete successfully yet produce an unusable answer. No raw judgments or query contents are added to trace metadata. `--retrieval-coverage` and `--expanded-semantic-deadlines` exercise the actual tool dispatch with an in-memory Chat SSE transport, including length termination, caller cancellation, deadline, residual usage and shared advisor/session evidence.
