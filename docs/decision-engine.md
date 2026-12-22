# Decision engine

Use a decision model for a bounded choice. Keep exact filters and calculations local. The chat model writes scripts, plans work and answers the user. See [measured tradeoffs](decision-benchmarks.md).

## Configuration

Include these fields in a session or goal request. The host accepts the policy object alone as JSON in `KELPIE_DECISION_POLICY`. SDK hosts can set `Session.DefaultDecisionPolicy` and clients can supply `TurnOptions.DecisionPolicy`.

```json
{
  "decisionModel": "snap",
  "decisionPolicy": {
    "routing": "adaptive",
    "allowDirectReads": true,
    "directConfidence": 0.95,
    "routingConfidence": 0.8,
    "maxConsecutiveDirectCalls": 1,
    "maxRequests": 128,
    "routeReasoning": true,
    "context": { "strategy": "hybrid" },
    "codeMode": { "enabled": true, "allowScriptDecisions": true, "maxRequests": 16, "maxQuestions": 128, "maxConcurrency": 4 },
    "batch": { "enabled": true, "maxQuestionsPerRequest": 16, "coalesceReadOnlySubagents": false },
    "cache": { "enabled": true }
  }
}
```

Choose `snap` or `jev` with the corresponding host credentials. Omitting the provider keeps the conventional loop. Enabling a provider may send objectives, candidate labels, tool previews, script inputs and evidence to that service. Only enable it for data approved for disclosure. Set `allowScriptDecisions` to false to keep the script callback closed. A read-only worker cannot use it.

Host caps and confidence floors take precedence. Context retention with a decision provider remains opt-in. Omitting the context object uses the active session language model for a rolling checkpoint when necessary; `extractContext` enables decision retention when a compatible advisor is configured. A session cannot override a host's explicit `allowGenerativeSummary: false`. A stricter session can disable routing, reasoning routing (`routeReasoning: false`), or direct reads. Routing alone does not control classification, approval, compaction or Goal evaluation. Off takes precedence over shadow, shadow takes precedence over hint, and a session cannot use observation-only mode to apply a route. Setting `routeReasoning` to `false` disables automatic `Decision.Reasoning` calls while honoring any explicit `options.Reasoning` value.

## Tool selection

- `adaptive` uses the exposed catalog after Code Mode filtering. It skips trivial literal replies and repeated objectives except after discovery, avoids back-to-back direct calls and considers estimated marginal input cost, prompt cache hits and recent decision latency when available. A strict `Read <registered key>` request can bypass the advisor; more complex requests naming one resource can get a binary confirmation question. Successful prior discovery can supply already-bound file and parent-directory candidates. Per-category latency and direct proposals inform the expected marginal cost; proposals are not observed savings.
- `hint` requests a transient recommendation. `shadow` measures structured proposals without changing projected messages, tools, or tool choice. Providers that only offer the legacy hint interface do not add a hint in shadow. `off` skips tool routing.
- `Direct` requires at least 95% confidence and safe history replay. The host resolves a closed index to a read grant, a bound file from recent discovery, root listing, task list, skill or agent status. Expose external reads only as trusted non-mutating grants. A provider cannot supply a path, script, command or permission. Normal dispatch handles hooks, sandbox, approvals and results.
- `Forced` selects a tool and the chat model supplies arguments. `None` asks for a response without tools. Both require compatible provider support. A provider rejection of forced selection before any output degrades to a transient hint without exposing a new tool or replaying a tool call. `Hint` leaves the tool choice open. `Passthrough` preserves normal generation. Low confidence, unsupported options and missing providers fall back conservatively. Native Gemini can force tool selection, but the Harness does not synthesize Gemini function-call history that would lack a provider-issued thought signature. Code Mode itself always requires chat-generated or host-supplied code.

## Contracts and budgets

Pass a custom `IDecisionModel` to the session for the existing model, skill, context, routing, reasoning, approval and Goal choices. Implement `IContextSelector` for retention, `IBatchDecisionModel` for the script API and `IToolDecisionModel` for structured routing. Return exactly one answer per stable ID with a zero-based index and finite confidence in [0,1]. Binary questions use 0 for false and 1 for true. Unknown or ambiguous answers remain inconclusive. Honor cancellation and report usage in the batch or via `DecisionAccounting.Report` for legacy decisions.

The root ledger reserves requests before dispatch across children and Goal attempts. Missing usage stays unknown. A hard `maxCostUsd` requires a trusted `IBoundedDecisionCost` maximum per request. Without a bound even a priced provider is blocked. If measured spend exceeds a provider's guaranteed reservation, additional decision requests fail closed for that run. Unreported charges retain their reservation. Keep independent Goal evidence checks enabled.

In Code Mode only, the model receives instructions to use `Tools.Read` with exact resource keys. For a collection, process each input once and return enough evidence to resolve uncertain classifications from the first result. This guidance reduces redundant reads. It does not enforce an access quota. The broker still checks each invocation and allows fresh observations of mutable resources. Use a host grant with its own counter if a strict quota is required.

Script queries deduplicate identical questions, split into groups of up to 16 and preserve logical order. The engine caches confident reusable answers within a run by provider identity, state, question, options and invalidation generation. It does not reuse approvals or Goal completion. A host can supply `Workspace.DecisionCacheVersion` for mutable permission or resource epochs; a null epoch disables reuse. The broker invalidates scoped decisions when a potentially mutating operation begins and ends, even on an error. Context retention has a separate cache. Prompt cache statistics measure chat prefix reuse.

## Context and telemetry

`decision` and `hybrid` try semantic retention when the authorized advisor supports context decisions. Retention considers the call and result separately; inconclusive choices never remove or shorten evidence. A shortened Code Mode result preserves its brokered full-output key. `generative` and the legacy `local` spelling use a rolling checkpoint written by the active session LLM without contacting a decision provider. `preferLocal` is retained for compatibility and no longer enables deterministic extraction. With an unavailable, declining, or insufficient advisor, the active LLM is the default checkpoint writer, unless explicitly forbidden. It receives only older complete material and prior notes in a bounded tool-free request. If protected context still cannot fit, the Harness reports overflow rather than substituting excerpts or truncating recent turns.

Read `Session.DecisionUsage` or the final `decision_usage` event for request counts, questions, reported tokens, unknown usage, cache hits and estimated cost. Use `decision_started`, `decision_completed`, `decision_batch_completed`, `decision_script_questions`, `decision_cached`, `decision_skipped`, `decision_fallback`, `decision_budget_exhausted`, `tool_routed` and `direct_tool_executed` for diagnostics. Count actual model savings through paired trials. A route alone does not establish savings.

## Provider and script boundaries

Batch adapters advertise binary and choice support and their limits through `IBatchDecisionModel.Capabilities`. The engine applies the lower of the provider and host limits, checks options and the serialized decision envelope before a request, and splits eligible questions by count and size. Unsupported questions carry an inconclusive answer and a stable fallback reason without preventing valid siblings from running. Snap 1.3's [server limit](https://docs.subq.ai/endpoints/decisions-api/) does not raise the Harness's 16-question physical request limit; Jev and compatible adapters use conservative host defaults.

`Decisions.Capabilities` now reflects the configured adapter. The host can set `Workspace.AuthorizeScriptDecision` to approve the provider, state and questions before each script decision is eligible for transmission or cache reuse. The callback is also inherited by temporary delegates. The existing script policy still lets a host disable all script-initiated decisions, and read-only workers cannot call the provider.

## Shared coordination and retries

When both skill selection and reasoning level need a decision, eligible adapters can answer them in one same-state batch. Each choice remains independent and an explicit user selection still wins. Child requests share the root decision budget and report consumption with the child identifier.

Under an explicit decision or hybrid context policy, a long child report can be projected using relevance scores over bounded excerpts. This can disclose those excerpts to the configured decision provider; choose local context to avoid it. The original report remains available to the parent using scoped `subagent_report` reads. Compact excerpts are not independent verification.

Within one Goal run, the Harness records exact mutating operations in their bound workspace when dispatch begins. It reports a previously completed effect as successful only if a trusted, read-only postcondition check verifies it in current state. Literal file writes and edits check the expected content in the existing file sandbox. A host can opt an SDK grant into verification with `ReadGrant.VerifyGoalEffect`. A missing effect is a conflict; a missing or inconclusive verifier, an unverified external action, or an interrupted response produces an unknown outcome. Neither result repeats the operation. Inspect current state and obtain current authorization before re-planning. Goal criteria still require independent checks. For a test–edit–retest flow, use the workspace's read-only `verify_text` tool with `{ "path": "state.txt", "expected": "fixed" }` to compare the whole UTF-8 file (up to 8 MiB; expected text up to 65,536 characters). It performs a new check on every call, including inside a single attempt, and returns `matches` and `exit_code` (0 for a match, 1 for a mismatch; an unavailable observation is a tool error). It cannot execute commands. Arbitrary shell calls can have side effects and are still guarded, even if the command looks like a verification or uses a new call ID. After a successful native write or edit in the same workspace and Goal attempt, a completed shell command can run again once with fresh approval. This also applies in FullAccess. Hosts can preauthorize repeats using exact tool and command pairs in `Sandbox.RepeatableGoalChecks` or set `KELPIE_REPEATABLE_GOAL_CHECKS` to `{"bash":["grep -q fixed state.txt"]}`. First-use approval and sandbox checks still apply. Only list trusted checks that remain safe after workspace changes. Build and test commands can execute edited code. Interrupted commands and repeats across attempts remain guarded.

For other repeatable checks, SDK hosts can expose a dedicated read-only grant with a verified execution contract. The in-memory journal does not infer equivalent invocations or guarantee exactly-once delivery after an interrupted external request; ambiguous checkpoint recovery still requires review.

### Explicit stock host script authorization

The stock Host does not send script-supplied data to a decision provider by default. Operators can configure `KELPIE_SCRIPT_DECISION_AUTHORIZATION` with the following shape:

```json
{
  "providers": ["subq-snap-1.3"],
  "approvedPayloadSha256": [],
  "maxEnvelopeBytes": 16384,
  "resourceVersion": "approved-dataset-revision-1"
}
```

An empty approval list sends nothing. Known blanket denials, excluded providers, read-only execution and zero request or question budgets hide decision callbacks from the model-facing SDK help and set worker availability to false. Selective permissions still authorize each payload in the broker. This does not disable conventional Code Mode: C# and permitted tools remain available with or without a decision model; only provider calls initiated by scripts are subject to this additional authorization. Approve only known data: calculate the digest with `ScriptDecisionAuthorization.Digest(ScriptDecisionRequest)` over the exact state, IDs, prompts and choices. Editing any of them invalidates approval. The provider name, envelope size, regular script policy, permissions and quotas must also pass. This setting does not grant tools, authorize a price cap, or receive credentials. Direct SDK hosts may provide their own broker authorizer and resource revision. Without a known revision the stock Host does not reuse these script decisions or coalesce child requests.

The portable acceptance fixture approves one complete request, and rejects a changed provider, state, or question:

```csharp
var request = new ScriptDecisionRequest("fixture", "approved data",
    [new("a", "approved question", ["one", "two"])]);
var policy = new ScriptDecisionAuthorization(["fixture"],
    [ScriptDecisionAuthorization.Digest(request)],
    ResourceVersion: "approved-at-revision-3");
policy.Validate();
```

A script can reproduce that payload through `Decisions.Batch` with the same question ID, options, and state. In production, compute the digest for a reviewed payload and the actual configured adapter ID; do not approve an unknown payload just because a script proposes it.

### Optional read-only sibling coalescing

The operator may set `batch.coalesceReadOnlySubagents` to true in the host default policy. Without that explicit enabled grant, shared batching is off. Session creation, Goal creation, and turn requests can narrow that permission but cannot grant it. Matching read-only children inside the same root run can then combine questions that use the same batch-capable adapter instance, exact shared state bytes, workspace permission scope and resource epoch, and the same effective policy. Different states, writable children, script decisions and separate workspaces do not share requests. Snap and Jev opt into this shared-state contract; custom adapters must explicitly advertise it.

The short bounded queue uses unique physical IDs and restores each child's logical IDs when returning answers. One physical request reserves the shared budget once. Canceling one child releases its waiter without canceling other children; when all participants cancel, the provider request can be canceled. The queue never expands the smaller host or provider cap. No request state, arguments or credentials are written to coalescing events.
