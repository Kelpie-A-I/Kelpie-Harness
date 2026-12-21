# Kelpie Code integration

Send `Authorization: Bearer <session token>` over the local loopback connection.
Use JSON request bodies. The host is single-user. A token authorizes every
project on that host. Never forward the token to a model. All session routes
are under `http://127.0.0.1:5248/sessions`.

## Model installation and sessions

1. Fetch `GET /sessions/models` to populate the model picker and Snap availability.
2. On **Install**, issue `POST /sessions/install` and wait for success. Refresh
   the picker. The service verifies inference before exposing the local model.
3. Create a conversation with `POST /sessions/` and save its returned `id`.
   Install the model before creating the conversation. Model and permission
   catalogs are captured when the session opens.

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
for `maxCalls` and `maxTurns` are both 64, each configurable from 1 to 1024.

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

### Rolling summary

Use the following options for conventional compaction with the active language model.

```json
{"kind":"send","text":"Continue the investigation","options":{"summarizeOverflow":true,"contextTokenBudget":24000}}
```

With extraction off, this authorizes an additional inference over older
complete turns when estimated history exceeds the budget. The harness keeps
user messages and, by default, at least six recent messages. It updates earlier notes
with newly eligible turns, including tool inputs and results, using selected
lines for repetitive logs. Inputs are bounded to roughly 32,000 characters
of new material per update. Oversized turns can remain uncompressed.
A summary cannot execute tools. Timeouts (45 seconds), invalid output and
non-shrinking summaries fall back to local selection or the previous view.
Reset, restore and model changes invalidate summary state. A summary may omit
details. Use recall with original indices for verification.

### Tool context compaction

Enable a decision provider on the session and opt in per request. The provider
receives the objective, tool names, input excerpts and output previews. These
may include private data even when generation runs locally.

```json
{"kind":"send","text":"Find the failing test","options":{"extractContext":true,"contextTokenBudget":24000}}
```

Before each inference the harness estimates committed history size using
serialized UTF-8 bytes divided by four plus message overhead. The budget
triggers compaction and does not guarantee a hard limit. New input, system
instructions, image token costs and tool schemas can change actual usage.
With both options off the original turn-window policy applies.

The first message, protected suffix (six messages by default), incomplete batches, user text, assistant
prose and results shorter than 1,500 characters are protected. Each eligible
operation gets two yes/no questions, about the call and its full output.
Batches contain up to 16 operations with 240-character input and 600-character
output previews plus ellipses. Retaining output implies retaining the call.
A call alone gets a preview with a recall index. Dropped pairs leave an index.
The harness ranks numbered fragments across the entire output using query
overlap and line frequency. Matching excerpts survive an archive vote.
Uncertain answers keep dense outputs intact and compress repetitive logs.
Without a decision provider the harness selects excerpts locally. Failed
operations and previous recall results are protected. Use a resource such as
`2:63:4` for four lines starting at line 63 of result 2, or `2` for the whole message.
Decisions are cached within the session for the same objective until a change,
reset or restore. Recall reads canonical history by message index.

When extraction is on, set `summarizeOverflow` to true to authorize extra inference with the
selected language model when older assistant prose alone exceeds the budget.
Only older standalone assistant text sent to that model can be replaced.
User messages and recent turns remain intact. Canonical history is unchanged.

### Decision providers

See [Decision engine](decision-engine.md) for session and Goal policy fields, host ceilings, routing, compaction and usage events.

See [provider configuration](providers.md) for `command-code-jev` and `opencode-go-jev`.

Pass `"decisionModel":"jev"` or `"decisionModel":"snap"` when opening a session
or starting a goal. Set `TYPESAFE_API_KEY` for TypeSafe Jev and
`SUBQ_SNAP_API_KEY` for SubQ Snap. The models endpoint reports availability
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

The tool accepts `{"task":"Inspect the tests","role":"explore"}`. Use
`explore` (default) to gather evidence, `review` for defects and test gaps,
or `worker` for implementation. Only a worker with explicit write permission
can change workspace resources. Plan, Ask, read-only scope, approvals,
mandatory confirmations and host hooks still apply. Grant callbacks and
workspace files are shared. Cancellation does not undo committed changes.

By default a child uses the selected parent model, enabled skills and system instructions.
It starts with only its assignment, a separate history, TODO board, script
store and context cache. It cannot start children. Only its final report
(up to 16,000 characters), metadata and failed tool count go into the
coordinator's tool result. A completed report is not independent verification.
Model calls can incur additional charges.

The run limit is 0 to 8. With parallel reads enabled, a batch containing
only read-only delegates runs up to three at a time. Results follow request
order. Enabling worker writes serializes child execution. Each child has
the parent's turn and call limits capped at 12 turns and 16 model tool
calls. These limits are per child. The synchronous tool waits for reports. The same
limits and policy apply to delegation from Code Mode.

```csharp
return await Tools.Call("subagent", new { task = "Inspect failing tests", role = "review" });
```

Watch the parent event stream for `subagent_queued`, `subagent_start`,
`subagent_turn_start`, `subagent_tool_execution_start`,
`subagent_tool_execution_end`, `subagent_usage` and `subagent_end`.
Match by `SubagentId`. Child questions and approvals use the usual parent
reply endpoint and carry that same ID. `GET /sessions/{id}` includes
`activeSubagents`. Use `POST /sessions/{id}/subagents/{child}/cancel` to
cancel one queued or running child (204, or 404 if absent). Cancelling the
parent cancels the entire group. Children are never listed as sessions.

For `explore` tasks with an available read-only resource or workspace, a
report requires at least one successful read, list, search or bound MCP
operation. If the first answer has no tool calls and at least three turns
are available, the child receives one follow-up asking it to inspect a
source. This uses the existing turn budget. The report includes up to 16
observed source tool names. A successful tool call alone cannot establish
whether a claim is correct or whether the right source was used.

### Model and token policy

Set `options.subagentModels` to an ordered list of configured model keys.
The first is the default. The coordinator may request another listed key
with `model`. An empty or omitted list pins children to the coordinator.
Changing models clears the inherited reasoning setting. Watch
`subagent_model` for the selected key.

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
share the root's delegation count and token budget. Only direct workers
are eligible for writes. `subagentTimeoutSeconds` optionally limits an
assignment, including its queue time, to 1–3600 seconds. Cancellation
is cooperative. `subagentRoles` maps up to 16 additional read-only role
names to instructions. For example, use
`{"subagentRoles":{"reviewTests":"Check assertion quality and coverage."}}`.

Pass `resume` with a completed direct child's ID and a new task to
`subagent` or `subagent_start`. The child gets a fresh ID and a copy of
its prior conversation, tasks and script state. The role and model stay
fixed. Each resumption consumes a delegation slot. Snapshots expire when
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
