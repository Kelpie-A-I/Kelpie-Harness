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
| OpenAI Responses | Sends the session key with API-key access. Plan login uses the plan's supported request fields. |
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

## Recorded sessions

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
