# Prompt caching

Kelpie sends a complete request on each inference. A model server can reuse
the computation for a matching prefix. The provider controls eviction,
routing, minimum prefix length, discounts and the precision of its counters.
No answer is replayed and tool calls still pass through the usual checks.

## Keeping a prefix stable

- The host sorts resource keys, tool schemas, role names and skill descriptions
  using ordinal comparisons. It preserves intentional ordering such as the
  default subagent model. Permissions, active skills and system instructions
  remain authoritative even when changing them causes a cache miss.
- Routing hints, tasks and saved agent references travel as data with the latest
  user message. They never enter the saved user text. Custom .NET adapters
  should send `User.PromptText` and retain `User.Text` for the canonical log.
  Hints follow long documents so their removal preserves the document prefix.
- Conventional window compaction keeps the original user text at the front
  and appends historical data with recall indices. It drops archived images.
  The recall schema stays stable across window cuts. Token-based summaries,
  changing extraction decisions and overflow recovery can still break reuse.
  Context limits and authorization take precedence over caching.
- A session keeps a random key per model alias across checkpoints. Reset,
  fork and new sessions get fresh keys. A routing hint to a provider does
  not provide tenant isolation. Keep separate credentials where needed.

## Provider controls

| Route | Behavior |
| --- | --- |
| Savant, OpenAI Chat Completions | Send `prompt_cache_key` automatically. Use `"PromptCache":false` to omit it on the OpenAI chat route. |
| OpenAI Responses | Sends the session key with API-key access unless disabled by `PromptCache`. Plan login uses the plan's supported request fields. |
| DeepSeek | Automatic prefix caching. Read `prompt_cache_hit_tokens` or derive hits from misses when the standard details field is absent. Never sum duplicate fields. |
| Native Anthropic Messages | Opt in with `"PromptCache":true` for automatic ephemeral breakpoints. The provider may charge a premium for writes. |
| Native Gemini | Implicit caching with `cachedContentTokenCount` when supplied. No explicit remote cache objects are created. |
| Custom chat | Set `"PromptCache":true` only for gateways accepting `prompt_cache_key`. Enable `"IncludeUsage":true` for gateways requiring stream usage options. |
| Managed local server | Request usage for the managed inference process. Local reuse depends on the server slot and model. |

## Measuring reuse

Read `GET /sessions/usage?project=demo` and inspect each model's tokens.
Sum counts across the desired period before dividing.

```text
measured input = InputTokens - UnreportedCacheInput
CacheHitRate = CachedTokens / measured input
```

A null ratio means no measured input. A zero with measured input is a
reported miss. Streams without usage are outside the ledger. Older
checkpoints predate coverage tracking and cannot identify omitted counters.
Cache writes count as input, never as hits. Set the optional `CacheWrite`
and `Cached` prices per million tokens independently. Compare output tokens,
accuracy and elapsed time alongside the ratio. A high rate on a large
prompt can still cost more than a smaller uncached request.

## Reproduction

Run from the repository root with the .NET 10 SDK. Each Savant command
uses up to 24 paid requests with synthetic data and requires
`SUBQ_SAVANT_API_KEY` or `SUBQ_API_KEY`. The local command can download
the pinned model and runtime. Standard output contains JSON lines and
standard error includes aggregate metrics. The checks fail on incorrect
answers or missing cache measurements.

```sh
dotnet run -c Release --project Checks -- --cache-suite
dotnet run -c Release --project Checks -- --cache-sliding
dotnet run -c Release --project Checks -- --cache-local
```

Each session asks for 24 distinct six-digit codes from a synthetic manifest
with a fresh ID. A deterministic advisor changes the suggested resource
every turn. This stresses routing churn without calling a decision service.
The long window holds all turns. The sliding window retains 12 full turns
and starts projecting earlier history at request 14. The local manifest
has 135 records instead of 340 to fit the smaller context.

## Session policy and diagnostics

`GET /sessions/models` lists the selected `cacheStrategy` for every model.
The host resolves strategies from trusted protocol presets and explicit
profile overrides. It never probes a custom endpoint with conversation
content. `ProviderManaged` leaves reuse to the upstream server. This
strategy does not assert that a server supports caching.

For native Anthropic profiles, enable ephemeral writes only when approved
for the account. For example, a model with a 2,048-token threshold can use

```json
{
  "review": {
    "Provider": "anthropic-messages",
    "Model": "<model-id>",
    "KeyVariable": "ANTHROPIC_API_KEY",
    "PromptCache": true,
    "CacheMinimumTokens": 2048
  }
}
```

The default threshold is 1,024 estimated tokens. The planner estimates
text size from UTF-8 bytes divided by four and excludes image data.
A large enough conversation gets an automatic moving boundary. A sufficiently
large tools and system prefix gets an additional stable system boundary.
The provider makes the final eligibility decision. With both read and
write prices, the planner skips writes if a single future read would not
recover the write premium. A read priced at or above normal input also
disables markers. Without prices, explicit opt-in and the threshold apply.

`GET /sessions/{id}` returns `cacheMetrics` per model alias for the live
session. The manager keeps one signature and counters per alias, without
saving prompts in the diagnostics. The signature samples the system text,
sorted tools, reasoning settings and first user text. It cannot identify
server eviction or all changes to the wire payload.

- `change` describes the last attempt. Values include `first_request`,
  `model_switch`, `instructions`, `tools`, `reasoning`, `initial_text`,
  `overflow_retry`, `projected_history` and `stable_header`.
- `outcome` is `hit`, `miss`, `unknown` or `interrupted`. A stable header
  can still miss. `rate` divides cumulative reused input by measured input.
  `requests` includes interrupted attempts. `fullMisses` counts completed
  measured misses. `unknown` counts attempts without reliable input coverage.
- `lastReadDiscountUsd` estimates the last read discount with configured
  prices. It excludes write premiums, output and decision service charges.
  Use the project usage ledger for billing estimates across restores,
  summaries and child sessions.

A completed hit can inform the next model or context decision for up to
five minutes. This local freshness limit is independent of the server TTL.
The advisor receives counts and, when available, an estimated read discount
and the number of input tokens a cold projection at the same price would
need to remove to break even. For example, 900 cached tokens at a 90%
discount require a reduction of 810 tokens to offset losing all reuse.
This is a one-request comparison. It does not forecast future output.

Manual selection and the automatic model allowlist still apply. Model
selection never advertises a manual-only previous alias. Context hints
apply to conventional window decisions. Token budgets and overflow
recovery remain mandatory. No extra inference is issued to obtain advice.
Interruption, missing metrics, a full miss or a restore clears the prior
warm estimate for the relevant request. Reset also rotates identities.

## Manager validation

The following independent runs used the same synthetic manifests and
changing route suggestions as the earlier benchmark. No cache warming
requests were added.

| Savant session | Exact | Input | Cached | Output | Overall | Warm |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| [Sliding A](cache-manager-slide1.jsonl) | 24/24 | 97,020 | 87,552 | 928 | 90.24% | 93.87% |
| [Sliding B](cache-manager-slide2.jsonl) | 24/24 | 96,876 | 87,296 | 1,126 | 90.11% | 93.73% |
| [Long window, second attempt](cache-manager-long-retry.jsonl) | 24/24 | 96,369 | 77,952 | 1,153 | 80.89% | 83.61% |

The first long-window attempt exceeded the one-round limit before recording
a completed lookup. It is a failed run and contributes no measured row.
The repeat kept the original limit. It had three full misses on requests
6, 11 and 24. The cause is unknown. The three completed sessions combined
reported 252,800 cached tokens out of 290,265 input tokens (87.09%).
Excluding the first request of each session gives 90.42%. The two sliding
sessions averaged 90.18% including initial requests. This sample does not
establish an improvement over the previous release or a guaranteed range.

## Earlier benchmark sessions

All rates use provider counters. Warm rates omit only the first request.
The initial baseline deliberately rotates route suggestions and is not
a typical rate for all sessions. The local run used the managed Qwen3
0.6B model before the recall schema change. Its retrieval accuracy failed
the quality check despite strong prefix reuse.

| Session | Exact | Input | Cached | Output | Overall | Warm | Time |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| [Savant baseline](cache-before.jsonl) | 24/24 | 93,948 | 0 | 178 | 0.00% | 0.00% | 26.7 s |
| [Stable prefix prototype](cache-after.jsonl) | 24/24 | 94,740 | 76,288 | 1,774 | 80.52% | 83.78% | 43.3 s |
| [With session key](cache-key.jsonl) | 24/24 | 94,332 | 68,736 | 1,790 | 72.87% | 75.81% | 46.0 s |
| [Short prompt hints](cache-final.jsonl) | 24/24 | 94,425 | 75,904 | 1,224 | 80.39% | 83.63% | 37.0 s |
| [Local lookup](cache-local.jsonl) | 0/24 | 70,053 | 65,752 | 120 | 93.86% | 97.40% | 85.2 s |
| [Savant sliding A](cache-sliding.jsonl) | 24/24 | 96,924 | 87,296 | 877 | 90.07% | 93.69% | 43.5 s |
| [Savant sliding B](cache-sliding2.jsonl) | 24/24 | 96,972 | 87,424 | 1,148 | 90.15% | 93.78% | 40.4 s |
| [Savant long](cache-long.jsonl) | 24/24 | 96,297 | 89,728 | 1,098 | 93.18% | 96.95% | 33.5 s |

The final three Savant runs reported 264,448 cached tokens
out of 290,193 input tokens (91.13%) with 72/72 exact answers.
This is a small, sequential document lookup workload. Intermediate
runs include cold misses during ongoing sessions. The benchmark does
not establish a guaranteed rate, a speedup, or performance on other
providers. DeepSeek counters are tested with synthetic HTTP responses.
