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

### Extractive context selection

Enable Snap on the session and opt in for each request that can share archived
assistant text and tool outputs with SubQ. This includes potentially sensitive
file contents even when the primary language model is local.

```json
{"kind":"send","text":"Which test is failing?","options":{"extractContext":true,"contextTurns":4}}
```

The most recent four completed user turns stay intact. Older user text and
tool status remain indexed. The selector receives the current objective and
up to 64 older text blocks of at most 1,000 UTF-16 code units each, starting
with the most recent archived message. A single batch of yes/no questions
selects verbatim spans. The default keep threshold is 0.8. The harness includes
at most 8,000 code units of selected text, excluding labels and user requests.
This is a selection budget, not a model token limit. Images are excluded from
the selection request. Original messages remain available through normal
session history and the recall tool where enabled.

When no usable scores arrive within ten seconds the usual indexed preview
is used. An objective over 16,000 code units also uses the preview.
The selector runs at request start when the configured turn window is exceeded.
Disabling extraction retains the original turn-count decision.

### Decision providers

Pass `"decisionModel":"jev"` or `"decisionModel":"snap"` when opening a session
or starting a goal. Set `TYPESAFE_API_KEY` for TypeSafe Jev and
`SUBQ_SNAP_API_KEY` for SubQ Snap. The models endpoint reports availability
as `jev` and `snap`. The legacy `"snap":true` remains supported. Conflicting
selections and unavailable providers are rejected. Omitting both fields keeps
decisions local to the harness. Provider keys are never interchangeable.
