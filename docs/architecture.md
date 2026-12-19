# Execution architecture

## Agent loop

Core owns session history and policy. The C# implementation follows the
outer follow-up loop and inner model/tool/steering loop in Pi. A session
accepts one active run. Each run resolves a provider once, prepares the
context and then streams model events. Complete responses can contain a
batch of calls. Invalid IDs, truncated streams and duplicate IDs interrupt
dispatch. A run has a limit of 32 top-level requests. Execution is sequential.

The session emits agent, turn, message and tool lifecycle events. It commits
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

MCP support targets the 2025-06-18 Streamable HTTP protocol with JSON
responses. The client initializes a server session and invokes a prebound
tool. Servers requiring SSE responses, dynamic discovery or OAuth need
additional adapters. The optional Browser and Desktop bridges send a
fixed surface, target and arguments object to an MCP executor. No executor
is launched by default. Control mutations require human confirmation.

Code Mode interprets bounded JSON scripts entirely in C#. The following
script executes two authorized operations and returns only the second output.

```json
{"Steps":["note","mcp/read-guide"],"Return":[1]}
```

The model passes this JSON as the resource string of a code call. Up to
eight steps and eight output indexes are allowed. Every step is checked
before execution and goes through the direct dispatcher. The interpreter
has no filesystem, process, reflection or networking primitives. It cannot
run arbitrary C# or shell code. This is a capability boundary for the
interpreter. Native callbacks and external services are trusted processes
and must enforce their own OS isolation.

Ask requests clarification. Approval is a separate interaction with a
single-use identifier. Denied requests return a tool failure. Full access
skips ordinary prompts only inside the granted scope. A mandatory confirmation
always requires a person. Plan removes mutating operations even in Full access.

## Decision points

| Point | Applied choice | Fallback |
| --- | --- | --- |
| Model | Select from automatic profiles | Project default |
| Context | Compact older turns earlier | Configured turn window |
| Routing | Rank a permitted key first | Full scoped catalog |
| Reasoning | Select supported effort | Provider default |
| Skills | Load selected enabled content | LLM receives descriptions and can request a skill |
| Approval | Recommend an eligible action | Ask the user |
| Goal | Evaluate independently verified evidence | LLM review under the same checks |

Advice is optional, bounded by a ten-second timeout and constrained to
the supplied options. Snap confidence below 0.8 triggers fallback. Manual
models, skills and supported reasoning settings take priority. Questions
and error recovery are outside the advisor. Context compaction retains
earlier user messages and complete recent turns, leaving canonical history
intact. The window counts user turns rather than tokens. A very long prompt
or tool result may still exceed a model's input limit.

## Runtime

Shared owns in-memory project conversations, workspace permissions and
replayable event logs. Master delegates temporary jobs to a conversation
and tracks cancellation, elapsed time, optional measured cost and evidence.
A verifier is a trusted host function. A failed mandatory check cannot be
overridden by either model. Jobs do not create permanent bots. The session
API is a single-user integration boundary. A project label is organizational
and does not provide tenant isolation. Sessions, subscriptions and job logs
are held in memory. Production deployments need retention limits and
persistent recovery appropriate to their threat model.
