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
includes `Kind`, `Detail`, `Message` and `Call`. Message payloads use a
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
