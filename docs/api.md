# Kelpie Code integration

Send `Authorization: Bearer <session token>` over the local loopback connection.
Use JSON request bodies. The host is single-user. A token authorizes every
project on that host. Never forward the token to a model. All session routes
are under `http://127.0.0.1:5248/sessions`.

## Model discovery and sessions

1. Fetch `GET /sessions/models` (or `?discover=true`) to populate the model and decision provider pickers.
2. Configure local (Ollama / OpenAI-compatible) or remote models through `KELPIE_PROFILES` and `KELPIE_DECISION_PROFILES`.
3. Create a conversation with `POST /sessions/` and save its returned `id`.
   Model and permission catalogs are captured when the session opens.

```json
{"project":"demo","approval":0,"snap":false}
```

Approval values are 0 for Ask, 1 for Approve for me and 2 for Full access.
Only expose the last option after the user explicitly chooses the scope.
List conversations with `GET /sessions/?project=demo`. Fetch committed history
with `GET /sessions/{id}`.

## Commands and live events

Subscribe to `GET /sessions/{id}/events?after=0` using a streaming HTTP client.
Read one JSON object per line. Reconnect with the latest processed sequence
number. Each record has `Sequence`, `Activity` and `Interaction`. An activity
includes `Kind`, `Detail`, `Message` and `Call`. A `tool_execution_update` carries progress in `Detail`. A
`turn_end` includes ordered `ToolResults`. Message payloads use a
`$type` discriminator. Streamed text arrives in `message_update` details.
Use `message_end` for the authoritative message. Do not append it to prior deltas.

Post commands to `/sessions/{id}` on a separate connection. A send waits for the
whole run, including any questions or approvals. The event stream stays open.
Set the HTTP client's connection pool accordingly.

```json
{"kind":"send","text":"Read note. When does the lighthouse open?","options":{"model":"local"}}
```

Omit model for automatic selection. Manual selection takes precedence. To
switch providers, send a new command after the previous run ends. Explicit
`skills` is an array of enabled names. An empty array disables automatic skill
selection. `reasoning` is optional. Set `readOnly` to true to prohibit mutations.

| Kind | Behavior |
| --- | --- |
| send | Start an agent run with text |
| plan | Request a plan and restrict the run to read-only grants |
| steer | Queue text for the next model iteration |
| follow_up | Queue text after tool work and steering finish |
| continue | Resume after committed tool results with no new user message |
| cancel | Interrupt the active run, including an approval wait |
| reply | Resolve one interaction by its ID |

A model connection or stream that ends unexpectedly before completion returns
HTTP 502 with the code `provider_response_interrupted` and a fixed message.
No provider error body, endpoint or partial text is included. The Host does not
replay the interrupted inference. Inspect history and completed tool results
before explicitly continuing or sending a new turn. Client cancellation,
context overflow and checkpoint I/O are not mapped to this error.

For a question, show the text and submit the user's answer. For an approval,
display the requested resource and offer explicit approve and deny controls.
Only the exact string `approve` authorizes that interaction.

```json
{"kind":"reply","interaction":"00000000-0000-0000-0000-000000000000","text":"approve"}
```

Use the actual `Interaction.Id`. Closed IDs cannot be reused. Dismiss prompts
when `interaction_closed` arrives. An `agent_end` status of `complete` refers
to the end of a run. Goal evaluation is separate.

## Background goals

Post to `/sessions/goals`. Each check compares the complete text of an
independent authorized read against the expected value using ordinal equality.
The SDK also supports custom trusted verification functions.

```json
{
  "project":"demo",
  "objective":"Read note and report when the lighthouse opens.",
  "options":{"model":"local"},
  "checks":[{
    "requirement":"The note must confirm sunrise.",
    "resource":"note",
    "expected":"The lighthouse opens at sunrise."
  }]
}
```

The response contains the job `id` and worker `session`. Subscribe to that
session and handle interactions during both execution and verification.
Poll `GET /sessions/goals/{id}`. A completed task has an `evaluation` with a
boolean `complete`, evidence and an optional verdict. Failed checks force
`complete=false`. Unverified goals remain pending for the caller to revise or
retry. Cancel the entire job with `DELETE /sessions/goals/{id}`.
Background work ends when the host stops.

## Modes, scope and task state

The API accepts enum names or their numeric values. An example session with
automatic approval eligible only inside a read-only workspace is shown below.

```json
{"project":"demo","approval":"ApproveForMe","sandbox":"ReadOnly","snap":false}
```

`GET /sessions/models` includes the scopes enabled by the host. The default
scope is Workspace. See [sandbox details](code-mode.md) before enabling host
execution. Never choose a scope on behalf of the model. Use a new conversation
to change the scope or approval policy.

| Command | Text | Effect |
| --- | --- | --- |
| mode | Build, Ask or Plan | Set the persistent mode while idle |
| ask | A question | Run one read-only investigation |
| plan | A task | Run one read-only planning turn |
| todo | JSON string | List, add or update a task, including during a run |
| reply | User input | Resolve a question or approval by interaction ID |

Exit persistent Plan by setting Build before switching to Ask. A single-run
request cannot relax an active read-only mode. Goal uses the separate jobs API.
`ask_user` is a tool the LLM can call while working. It emits a question
interaction, independent of the read-only Ask mode and approval prompts.

```json
{"kind":"todo","text":"{\"action\":\"add\",\"id\":\"build\",\"text\":\"Build the project\"}"}
```

```json
{"kind":"todo","text":"{\"action\":\"update\",\"id\":\"build\",\"status\":\"in_progress\"}"}
```

Statuses are pending, in_progress, completed and cancelled. Read live
`todo_update` events or fetch `GET /sessions/{id}` for the current list.
Use `POST /sessions/{id}/fork` on an idle conversation to branch the current
history, queues, TODOs and script values. The new ID has an independent log.
The filesystem and bound external services still refer to the same resources.

Set `options.codeMode` to On, Off or Only. On exposes direct tools and
`codemode` together. Only requires tool calls through C# scripts. Off blocks
scripts. Set `parallelReads` to true for independent safe reads. The defaults
for `maxCalls` and `maxTurns` are both 64, each configurable from 1 to 1024. After all call slots are consumed, any remaining model turn is response-only: it receives the committed results without tool definitions or a routing suggestion. An unsolicited further tool call still fails before dispatch; the run does not gain another turn or tool slot.

Goals accept `maxAttempts` from 1 to 16. The default is one. Each additional
attempt can issue model requests and perform actions under the same scope.
The worker receives unmet evidence, runs again and obtains new observations.
Watch `goal_evaluation` for the round and verdict. The LLM reviewer cannot
invoke tools. The caller must check the final evaluation even when all
background tasks have finished.

### MCP discovery

Call `Mcp.DiscoverAsync(token)` to inspect names, descriptions and input schemas.
Set `"VerifyDiscovery": true` on a tool or control binding to check the configured
name against the current catalog before each invocation. This costs additional
round trips. Discovery never grants permissions or changes fixed arguments.
Duplicate names, repeated cursors and catalogs exceeding 64 pages or 4096 tools fail closed.

### Image input

For a new prompt, set `options.images` to up to four inline base64 data URLs
(PNG, JPEG, GIF or WebP, 8 MiB total including encoding). Supply a text prompt
and select a vision-capable model. The harness checks the envelope and base64.
The provider decodes the image. Chat uses image_url parts and Ollama receives
raw base64. Images remain in user messages, including events and snapshots.
A later model switch can send retained images to the new provider.

### Context compaction

The Harness leaves a request intact while it fits. When older context needs to
be compacted, the active session language model writes a bounded rolling
checkpoint. The model receives the previous checkpoint and newly eligible
complete turns in a separate request without tools. No model is selected or
switched just to compact context. The initial user constraint, image-bearing
user messages, and recent turns with their exact tool calls/results stay
verbatim. Older user text is also kept verbatim when budget permits; otherwise
it is represented in the checkpoint and available in the full canonical
transcript. Use `recall` with the original
zero-based index (or `2:63:4` for four lines from line 63) for exact evidence.

`contextTokenBudget` and `reserveTokens` limit estimated submitted context,
including the current input and tool catalog; the model provider enforces its
actual window. An optional `contextTurns` value requests an earlier semantic
checkpoint and `keepRecentTokens` tunes what remains recent; neither permits a
local-only truncation. `summarizeOverflow` remains accepted for compatibility.
Summary requests have bounded tokens and time, and count against the active
model's usage and shared token budget. Ordinary state copies, forks, reset and
model changes invalidate the rolling checkpoint. A protected Host restart
may resume a bounded, model-authored handoff for the same named profile,
provider and model. This reuses no live approvals or grants. The canonical
history remains intact; the original user constraint and recent complete
tool groups remain available. Old or plaintext snapshots, unknown identities,
invalid turn boundaries and policies that disable generative compaction do
not permit handoff reuse. A temporary per-turn veto does not discard an
authenticated handoff if the attempt leaves the canonical history and model
binding unchanged. A compatible retry, including after another restart, can
reuse it. Committing new history while the handoff is suspended or revoking
generative compaction at session or operator level invalidates it.
An empty, oversized, nonshrinking,
tool-emitting, or failed summary does not replace history. If a provider
rejects a request before output, one smaller semantic retry is allowed; if it
still cannot safely fit, shorten the pending input or start a fresh session.
Partial output is not replayed.

An authorized context decision model can still make retention decisions:

```json
{"kind":"send","text":"Find the failing test","options":{"extractContext":true,"contextTokenBudget":24000}}
```

`extractContext` or an explicit `decision` / `hybrid` policy enables decision
retention when a context-capable provider is configured. It receives the
objective and bounded excerpts of older tool calls and results, potentially
including private data. Missing, failed, or inconclusive choices do not authorize
a local rewrite. If the decision model cannot make enough room, the active LLM
writes the checkpoint by default. A host can set
`decisionPolicy.context.allowGenerativeSummary: false` to forbid the extra
language-model request; overflow then fails explicitly if earlier content
cannot safely fit. `generative` and the legacy `local` spelling skip decision
retention and never select a different provider.

### Decision providers

See [Decision engine](decision-engine.md) for session and Goal policy fields, host ceilings, routing, compaction and usage events.

See [provider configuration](providers.md) for `command-code-jev` and `opencode-go-jev`.

Pass `"decisionModel":"jev"` or `"decisionModel":"snap"` when opening a session
or starting a goal. Set `TYPESAFE_API_KEY` for TypeSafe Jev and
`SUBQ_API_KEY` for SubQ Snap. The models endpoint reports availability
as `jev` and `snap`. The legacy `"snap":true` remains supported. Conflicting
selections and unavailable providers are rejected. Omitting both fields keeps
decisions local to the harness. Provider keys are never interchangeable.

### Durable tool archive

Set `KELPIE_ARCHIVE` to a private absolute directory outside the workspace
to persist original calls and results before truncation or removal. Use a
trusted host directory with restrictive permissions, no links and no shared
writers. The default keeps history in memory only. The host stores plaintext
JSON under `<archiveId without hyphens>/<zero-padded result index>.json`.
These files may contain secrets. Configure retention and deletion on the host.
A failed write leaves the original operation visible.

Read `archiveId` from the authenticated session detail response. A trusted
.NET host can reopen a record with
`await new ToolArchive(directory).ReadAsync(archiveId, index, token)`.
The live recall tool uses canonical history and accepts no paths or archive
IDs. Reset, restore and fork start new archive IDs. The archive survives
session resets and process restarts but does not restore a full session.

### Window tuning and recovery

Set `contextTokenBudget` to the desired working window and `reserveTokens`
to leave room for generation. The reserve defaults to zero. The remaining
budget must be at least 256 tokens. In summary and tool modes the harness
also deducts estimated guidance and pending input. Set `keepRecentTokens`
to target a recent suffix by estimated size. It must be positive and below
the unreserved budget. A safe boundary can occur before a user message or
between a completed tool batch and the next assistant step. The default
summary target is one quarter of available space up to 4,096 tokens, with
a six-message minimum. Tool selection defaults to six protected messages.

On a recognized context error before any text or tool request is emitted,
the harness can retry inference once with shorter assistant and tool text.
The prepared request must shrink. The harness preserves canonical messages,
user instructions and call arguments. It emits `context_retry` with the new
estimate. Further overflow returns HTTP 422. A retry can incur provider charges.

### Returning from a branch

After finishing a turn on an idle fork, post to
`/sessions/{branchId}/return` with an explicit model from the fork's catalog.
The optional focus can contain up to 2,000 characters.

```json
{"model":"local","focus":"Capture changed paths, failed tests and unresolved decisions."}
```

The response contains the new session ID and its parent ID. Continue on the
new ID with a fresh prompt. The parent and branch histories stay unchanged.
The new session takes the parent's current snapshot and appends an assistant
note labeled with the source branch ID. Only text records after the fork
point go to the summarizer, including tool arguments and results. Source
message indices refer to the original branch. No branch permissions, TODOs
or script state are imported. Workspace files remain shared across forks.

Large branches can require several model requests. Each contains up to 16,000
characters of records plus instructions and prior notes. The operation
has a 90-second deadline and no executable tools. Model usage is reported on
the source branch. Busy, reset, unbranched or unfinished conversations can
return 409. A failed summary does not create a session.

### Reusable subagent profiles

The local host persists user-managed profiles. They are configuration, not
running agents: each delegation still starts a temporary child with an isolated
history. The coordinator model chooses an eligible profile and supplies an
assignment plus the relevant context. No decision provider is required or
selects the profile.

The initial catalog contains Explorer, Executor, Reviewer, and Tester. All
can be edited, disabled, or deleted; deleted defaults are not recreated on
restart. Explorer and Reviewer are initially read-only. Executor and Tester
are initially eligible for writes only when the current run grants them.

| Method and path (under `/sessions`) | Behavior |
| --- | --- |
| `GET /subagent-profiles` | Get the global `enabled` state and all definitions |
| `GET /subagent-profiles/{id}` | Get one definition |
| `POST /subagent-profiles` | Create a definition |
| `PUT /subagent-profiles/{id}` | Replace a definition without changing the ID |
| `DELETE /subagent-profiles/{id}` | Remove a definition |
| `PUT /subagent-profiles/settings/enabled` | Set the global state with `{"enabled":false}` |

```json
{
  "id": "docs-review",
  "name": "Docs review",
  "description": "Reviews documentation for incorrect examples and omissions.",
  "instructions": "Review the requested documentation and cite the affected sections.",
  "model": null,
  "allowWrites": false,
  "enabled": true
}
```

IDs begin with a lowercase ASCII letter and may use lowercase ASCII letters,
ASCII digits, and hyphens (up to 40 characters). `model: null` follows the
coordinator's active model; a fixed value must name a configured chat model.
Names and descriptions are bounded single-line text, and instructions are
bounded Markdown applied only to the child. The coordinator sees the eligible
IDs, descriptions, resolved models, and effective read-only state, not profile
instructions. Disabled or unavailable profiles are not eligible. Catalog and
model authorization are checked again before delegation or resumption.

`KELPIE_SUBAGENT_PROFILES` optionally sets an absolute, private storage
**directory outside the workspace**. By default the host uses
`Kelpie/Harness/subagents` under the current user's local application-data
folder. At first startup it seeds the store from packaged Markdown definitions
in `Core/SubagentProfiles`, then the persisted store is authoritative, including
when empty. The template filename is its profile ID. Templates use strict JSON
frontmatter between `---` lines and Markdown instructions below. The packaged
legacy alias and source requirement are retained when a default is edited.
Treat this directory as trusted user-owned configuration, not workspace data;
put no credentials in profile text.

### Temporary subagents

Enable delegation for a single request or goal. A zero limit (default)
disables it. The coordinator chooses tasks and receives final reports.

```json
{
  "kind": "send",
  "text": "Delegate an investigation of the failing tests and a separate review of the fix. Compare the findings.",
  "options": {
    "maxSubagents": 2,
    "parallelReads": true,
    "allowSubagentWrites": false
  }
}
```

The tool accepts `{"task":"Inspect the tests","profile":"explorer"}`.
The `subagent_profiles` tool provides the current eligible list. Older
`role` arguments `explore`, `review`, and `worker` map to installed default
profiles; deleting or disabling a profile also removes that route. A profile
cannot grant writes by itself. Plan, Ask, read-only scope, approvals,
mandatory confirmations and host hooks still apply. Grant callbacks and
workspace files are shared. Cancellation does not undo committed changes.

By default a child uses the selected parent model, enabled skills, and system instructions plus the profile's instructions.
It starts with only its assignment, a separate history, TODO board, script
store and context cache. It cannot start children. Only its final report
(up to 16,000 characters), metadata and failed tool count go into the
coordinator's tool result. A completed report is not independent verification.
Model calls can incur additional charges.

The run limit is 0 to 8. With parallel reads enabled, a batch containing
only read-only delegates runs up to three at a time. Results follow request
order. Enabling child writes serializes child execution. Each child has
the parent's turn and call limits capped at 12 turns and 16 model tool
calls. These limits are per child. The synchronous tool waits for reports. The same
limits and policy apply to delegation from Code Mode.

```csharp
return await Tools.Call("subagent", new { task = "Inspect failing tests", profile = "reviewer" });
```

Watch the parent event stream for `subagent_queued`, `subagent_start`,
`subagent_turn_start`, `subagent_tool_execution_start`,
`subagent_tool_execution_end`, `subagent_usage` and `subagent_end`.
Match by `SubagentId`. Child questions and approvals use the usual parent
reply endpoint and carry that same ID. `GET /sessions/{id}` includes
`activeSubagents`. Use `POST /sessions/{id}/subagents/{child}/cancel` to
cancel one queued or running child (204, or 404 if absent). Cancelling the
parent cancels the entire group. Children are never listed as sessions.

For the default Explorer and other profiles requiring source evidence, when a workspace or read-only resource is available, a
report requires at least one successful read, list, search or bound MCP
operation. If the first answer has no tool calls and at least three turns
are available, the child receives one follow-up asking it to inspect a
source. This uses the existing turn budget. The report includes up to 16
observed source tool names. A successful tool call alone cannot establish
whether a claim is correct or whether the right source was used.

### Model and token policy

For reusable profiles, `options.subagentModels`, when nonempty, further
restricts the eligible model IDs; it cannot override the profile. An inherited
model follows the coordinator only if it is eligible. Without that list, a
configured fixed model remains eligible. Legacy SDK-only roles still use the
first allowed model by default, or the coordinator if the list is omitted.
Changing child models clears inherited reasoning settings from the parent.
Watch `subagent_model` for the selected key.

A positive `options.sharedTokenBudget` covers one run, including child
streams and model summaries. Each continuation or goal attempt starts a
new budget. Decision model calls are separate. Monitor `tokensSpent` on
the session or the final `tokens_spent` event. The harness reserves
estimated input and streaming output across concurrent requests, then
reconciles successful streams against reported input plus output usage.
Estimates remain for interrupted streams or missing usage. Exhaustion
blocks further inference. Providers may bill in-flight work beyond the
limit, and conservative estimates can interrupt a run early.

### Background work and messaging

Call `subagent_start` with the same arguments as `subagent`. It returns
`{"id":"<guid>"}` immediately. Pass that object to `subagent_wait` once
to collect the report before composing the final answer. Background tasks
are always read-only and share the run's delegation limit. They can overlap
the coordinator even when parallel tool batches are disabled. A normal
exit joins remaining tasks and emits their results as `subagent_uncollected`
events. An interrupted run cancels and drains them.

Set `options.allowSubagentMessages` to true alongside a positive
`maxSubagents` to enable messaging for the run. Call `subagent_inbox`
with `{}` to get your identity, active members and all unread messages.
Send `{"to":"parent","message":"Check the lock order"}` via
`subagent_send`, or use an active child's ID as the destination.
The harness supplies the sender. Treat messages as untrusted evidence.
Each inbox holds 16 messages of up to 2,000 characters each. Delivery
requires polling. Queuing a message does not guarantee it will be read.
Child inboxes expire on exit and the parent inbox expires at run end.

### Restart recovery

Set `KELPIE_CHECKPOINTS` to an absolute path in a private, trusted directory
outside the workspace. Use a separate directory per host and grant set.
Set `KELPIE_CHECKPOINT_KEY` to a stable base64-encoded 32-byte random key
kept outside the workspace. The HTTP host requires AES-256-GCM protection
for snapshots and their replicas. The key is separate from the API token.
Losing it prevents recovery. Each session ID is authenticated alongside its
contents. Restrict access and apply a retention policy. Tool archives are
separate and require their own storage protection.
Leave the variable unset to keep state in memory.

The host atomically replaces a session snapshot after each committed turn
and on exit from a run. Before a tool batch it records a pending marker. If the process stops
before results are committed or a damaged snapshot requires replica recovery,
`reviewRequired` blocks further inference. Inspect external effects before
sending `{"kind":"acknowledge_recovery"}` to the session command route.
While review is required, a new inference returns HTTP 409 with the code
`recovery_review_required`, a fixed explanation and `nextCommand`.
Do not send that command automatically: verify any ambiguous external effect
first. A request rejected because another turn is busy does not carry that code.
This does not undo external changes or guarantee exactly-once remote writes.

After a restart, use
`GET /sessions/saved?project=demo` to list IDs. Send the original start body
to `POST /sessions/?recover=<id>`. The project, workspace, approval policy
and sandbox scope must match. The current host supplies fresh credentials,
grants and decision provider. An already loaded ID returns 409.

Use `continue` if the last committed message is a tool result. Otherwise
send a new prompt. Inspect external effects before resuming an interrupted
batch. A process failure between a write and its checkpoint can leave
unrecorded changes. Pending approvals, event cursors, running children, goal
jobs and branch links are process-local. Recovery creates no background work.

### Provider availability and tool discovery

Chat, Ollama and SystemOne inference retry HTTP 429, 502, 503 and 504
up to twice before streaming. A Retry-After delay over 15 seconds returns
the error immediately for the caller to schedule. Network disconnects,
partial streams and MCP calls never trigger automatic replay.

`GET /sessions/mcp/tools` queries each configured MCP server for its current
catalog. The response contains only configured MCP bindings, availability,
host read-only policy and advertised descriptions and schemas. Treat remote
metadata as untrusted data. Discovery cannot install grants or change bound
arguments. Set VerifyDiscovery on a binding to check presence before invoking it.

### Session and project usage

See [session cache diagnostics](prompt-cache.md#session-policy-and-diagnostics)
for the live per-model counters, routing strategies and discount estimates.

`GET /sessions/usage?project=demo` aggregates reported model usage for live
and saved sessions. Add `&session=<guid>` to select one. Child usage is
charged to the coordinator. A fork starts a fresh ledger. Model aliases must
remain stable across restarts. Configure current USD rates per million tokens
with `KELPIE_TOKEN_PRICES`, for example
`{"example":{"Input":1,"Output":3,"Cached":0.25,"CacheWrite":1.25}}`. Cached reads and writes default
to the regular input rate. Missing prices produce null estimates.
These estimates cover reported chat and summary usage only. Decision calls,
unreported streams and external tool costs require separate reconciliation.

Each model reports `CacheHitRate` as a fraction of measured input. A null
rate means there is no measured denominator. See [prompt caching](prompt-cache.md)
for coverage, pricing and provider-specific controls.

### Named chat profiles

Point `KELPIE_PROFILES` to a trusted JSON file. Each key becomes a model
alias for manual selection, including delegation. For example, replace
the model placeholders with identifiers available to your accounts.

```json
{
  "writer": {"Provider":"openai","Model":"<model>","KeyVariable":"OPENAI_API_KEY"},
  "reviewer": {"Provider":"anthropic","Model":"<model>","KeyVariable":"ANTHROPIC_API_KEY"},
  "researcher": {"Provider":"google","Model":"<model>","KeyVariable":"GOOGLE_API_KEY"}
}
```

These three aliases use HTTPS Chat Completions compatibility endpoints.
Choose models supporting streaming and function calling. For
native protocols and subscription login, see [providers](providers.md). Keep the file outside the workspace
and never put API keys in it. A missing environment credential omits the
profile. Set `"Automatic":true` only for providers authorized to receive
session data automatically. Changes take effect for new sessions.

### Delegation policy

Set `subagentDepth` from 1 (direct children only) to 4. Descendants
share the root's delegation count and token budget. Only direct delegates
with a write-eligible profile and current write permission are eligible for writes. `subagentTimeoutSeconds` optionally limits an
assignment, including its queue time, to 1–3600 seconds. Cancellation
is cooperative. An expired assignment returns `Subagent timed out.` and ends its
worker or queued handoff with `timed_out`; an explicit stop remains `cancelled`.
Neither outcome automatically retries the assignment or rolls back earlier effects. `subagentRoles` maps up to 16 additional read-only role
names to instructions. For example, use
`{"subagentRoles":{"reviewTests":"Check assertion quality and coverage."}}`.

Pass `resume` with a completed direct child's ID and a new task to
`subagent` or `subagent_start`. The child gets a fresh ID and a copy of
its prior conversation, tasks and script state. A saved profile's revision
and model must still match the current authorized definition. Each resumption consumes a delegation slot. Snapshots expire when
the coordinator run ends. A nested agent can send to the root via
`parent` and address other members by ID.

### Worker worktrees

For a trusted Git checkout, point `KELPIE_WORKSPACE` at the repository
root and `KELPIE_WORKTREES` at a separate, existing private directory.
Use a repository with trusted Git metadata and filters. The host runs Git
to create detached worktrees from HEAD with hooks disabled. Workers start
from committed files. Uncommitted parent edits are not copied.

With this option, writable delegates use a confined workspace even if the
parent has full access. External mutating grants are omitted. Existing
approval requirements still apply. A resumed worker reuses its worktree.
The `subagent_worktree` event identifies the directory name. Final reports
include `treeId` and `overlaps`, a snapshot of paths dirty in both this
tree and the parent or another tree tracked by the conversation. This
conservative check excludes ignored files and submodules. It cannot predict
semantic conflicts. Inspect every diff before integrating. The host never
merges or removes worktrees automatically, including on cancellation.
Use Git worktree management commands after reviewing and preserving changes.

A recovered conversation exposes its latest goal as `lastGoal`, including
the objective, requirements, status and any final evaluation with evidence.
A job that was running at the last checkpoint becomes `interrupted`.
To restart work explicitly, post a fresh goal specification to
`/sessions/goals?recover=<session-id>` before loading that session.
The new job uses the restored chat, fresh criteria and a new attempt budget.
Review prior side effects first. Live job handles expire on restart.

A child that receives the same failure three consecutive times for the
same tool and input ends with status `stalled`. Successful operations reset
the counter. The coordinator receives a failed result and may revise its plan.

Set `retainSubagents` to true to include up to eight direct delegate histories
in the coordinator snapshot. Use the same flag on the next run to enable
read-only resumption by ID. The host reports `retainedSubagents` alongside
active IDs. Child state is durable at a coordinator checkpoint. It excludes
live processes, message queues and pending interactions. A restored child
keeps its model and role and must satisfy the new request's allowlist.
Isolated worktrees require separate review and are never reattached by ID.
Forking a conversation does not transfer retained delegates.

### Compatibility and instrumentation

`GET /sessions/contract` returns the API major and minor version, supported
modes and scopes, event capacity and checkpoint version. The initial version
is 1.0. Clients should reject unsupported major versions and ignore unknown
additive fields. Existing commands and wire names are part of the v1 contract.
The C# SDK exposes these constants through `RuntimeContract`.
`GET /sessions/models` includes reasoning support, effort levels and thinking
budgets. Manual overrides take precedence over advisor recommendations.

Live sessions keep the most recent 4,096 events. Each watcher has a bounded
queue. On `event_gap`, refresh the session snapshot and inspect
`pendingInteractions` before acting. Reconnect from cursor zero after restart.
Subscribe to the `Kelpie.Runtime` ActivitySource and Meter for run duration
in seconds, reported tokens by direction and dropped-event notifications.
Instrumentation omits user content, keys, project names and tool payloads.

For a trusted v1 plaintext store, stop the old host and configure a new empty
encrypted destination and key. Run `dotnet run --project Host -- --import-checkpoints /absolute/old/store`.
The importer verifies each new record, preserves originals and requires
review before resuming. Never import untrusted snapshots. Protect or retire
the plaintext originals according to the deployment's retention policy.

### Provider capability declarations

Named profiles accept optional `Efforts`, `SupportsImages` and
`ContextLimit` fields. Declare only capabilities verified for the chosen
model and endpoint. A false image capability prevents sending image input
or prior image history to that model. An omitted capability means unknown.
A nonempty effort list enables reasoning configuration and constrains
advisor and manual choices. The context limit caps the projection budget
when compaction is enabled. It is an estimate, not a provider tokenizer.
Explicitly select a compatible model when switching across modalities.

### Native evidence and retrieval

- [Goal evidence](goal-evidence.md): per-requirement and per-claim verification with same-subject evidence.
- [Tool output screening](tool-output-screening.md): advisory screening with explicitly scoped decision model disclosure.
- [Semantic retrieval](semantic-retrieval.md): bounded workspace file search and a reusable candidate API.

## Task observability

See [task observability](task-observability.md) for the authenticated task
list, retained timeline, and per-task/session provider usage endpoints.

## Autonomous control

See the [control target, lease, and Sky API contract](autonomous-control.md).
