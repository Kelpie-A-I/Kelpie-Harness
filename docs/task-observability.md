# Task observability

The authenticated Host exposes a read-only completed-task timeline and
usage breakdown. The existing session event stream and history endpoints
are unchanged. This backend has no UI, exporter, or external polling.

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

## Interpret usage

- Rows separate LLM and Decision Model and identify the configured
  provider, model and profile when available. Input/output counts
  are sums of provider reports, not approximations. Unknown reports
  are tracked independently, so partial totals are not mistaken
  for complete billing. Cache-read, cache-write and unreported cache
  input are separate. A zero is different from a missing count.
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

## Validate locally

```sh
dotnet build -m:1 -c Release -warnaserror
dotnet run --no-build -c Release --project Checks -- --task-observability
python3 Checks/task_observability_host.py "$(command -v dotnet)" Host/bin/Release/net10.0/Host.dll
```

The Host smoke requires port 5248 to be free, starts its own loopback
fixture providers, and sends no requests to paid or real models.
