# Execution architecture

## Agent loop

Core owns session history and policy. The C# implementation follows the
outer follow-up loop and inner model/tool/steering loop in Pi. A session
accepts one active run. Each run resolves a provider once, prepares the
context and then streams model events. Complete responses can contain a
batch of calls. Invalid IDs, truncated streams and duplicate IDs interrupt
dispatch. The defaults are 64 calls and 64 model turns per run. Direct batches
are sequential unless parallel reads are enabled and every operation is safe
to overlap. Results retain request order.

The session emits agent, turn, message and tool lifecycle events. SDK listeners
registered through Subscribe run in registration order. WaitForIdleAsync
settles after listeners finish handling the final event. It commits
a turn after its entire batch finishes. Completed turns survive interruption
of a subsequent response. Continue can resume from committed results. Work
already performed by an interrupted batch cannot be rolled back. Inspect
the event log before retrying side effects. Callbacks must honor cancellation.

Providers convert canonical messages to service-specific requests. No private
provider cache, reasoning trace or continuation token is stored in the
conversation. A manual provider switch applies on the next run and can send
previous tool results to the new service.

## Permission boundary

The host constructs a frozen catalog of permitted operations. Requests
reference an exact key. The optional KELPIE_FILES setting is a platform
path-separated list of trusted text files, up to 64 KiB each. Sessions receive
snapshots under file/basename keys. The model cannot supply a path.
Use KELPIE_BINDINGS to point at a host-controlled JSON file, as illustrated
in the repository example. Never use a configuration file writable by the
agent. The binding controls each endpoint, argument object and read-only flag.

MCP supports JSON and server-sent event responses to Streamable HTTP POST
requests under protocol version 2025-06-18. The client initializes a session
and invokes host-bound tools. Dynamic discovery and OAuth need additional
adapters. The optional Browser and Desktop bridges send a
fixed surface, target and arguments object to an MCP executor. No executor
is launched by default. Control mutations require human confirmation.

[C# Code Mode](code-mode.md) uses a separate Roslyn worker and a bounded
request protocol. Each nested operation goes through the session's hooks,
scope checks and approval policy. The original JSON batch format remains
available for older callers through the code operation.

Ask mode is read-only. The ask_user operation requests clarification. Approval is a separate interaction with a
single-use identifier. Denied requests return a tool failure. Full access
skips ordinary prompts only inside the granted scope. A mandatory confirmation
always requires a person. Plan removes mutating operations even in Full access.

## Decision points

| Point | Applied choice | Fallback |
| --- | --- | --- |
| Model | Select from automatic profiles | Project default |
| Context | Score tool calls and results or compact older turns earlier | Configured turn window |
| Routing | Rank a permitted key first | Full scoped catalog |
| Reasoning | Select supported effort | Provider default |
| Skills | Load selected enabled content | LLM receives descriptions and can request a skill |
| Approval | Recommend an eligible action | Ask the user |
| Goal | Evaluate independently verified evidence | LLM review under the same checks |

Advice is optional, bounded by a ten-second timeout and constrained to
the supplied options. Snap confidence below 0.8 triggers fallback. Manual
models, skills and supported reasoning settings take priority. Questions
and error recovery are outside the advisor. Context compaction preserves user requests, indexed excerpts and tool outcomes.
The recall operation retrieves an exact earlier message from canonical history. The default window counts user turns. Optional pair compaction uses an estimated token budget. A very long prompt
or tool result may still exceed a model's input limit.

## Runtime

Shared owns in-memory project conversations, workspace permissions and
replayable event logs. Master delegates temporary jobs to a conversation
and tracks cancellation, elapsed time, optional measured cost and evidence.
A verifier is a trusted host function. A failed mandatory check cannot be
overridden by either model. Jobs do not create permanent bots. The session
API is a single-user integration boundary. A project label is organizational
and does not provide tenant isolation. Sessions, subscriptions and job logs
are held in memory by default. Optional session checkpoints support restart recovery. Production deployments need retention limits and
persistent recovery appropriate to their threat model.
