# C# Code Mode

Kelpie implements the Pi Code Mode workflow in C# using the compiler supplied
by the .NET 10 SDK. The API accepts a `codemode` function with one string
argument named `code`. Supply an async method body without Markdown fences.
Code Mode uses no Node.js, QuickJS, Microsoft Agent Framework or
Microsoft.Extensions.AI packages.

## Recovering invalid calls

The Chat Completions adapter can report malformed arguments as a failed
Code Mode attempt rather than aborting the session. This applies only to a
complete terminal singleton `codemode` function call that was advertised
and not excluded by a forced tool choice. The stream must have one choice,
call index zero, stable identity, no ambiguous duplicate envelope fields, and
an ASCII call ID of at most 256 letters, digits, underscores, dots or hyphens. The ID is reserved and paired with a failed
result. The canonical call retains an empty, non-executable code placeholder
and a rejection marker, not the raw malformed arguments. Future provider
requests encode the empty string and the truthful failure. The original
argument byte count still contributes to estimated token budget enforcement.

For a Chat profile that explicitly accepts a forced-function `stop`, the
same rules apply after that finish reason is normalized. The request must have
actually sent a forced choice matching the single returned, advertised
function. Code Mode checks the canonical envelope and stable, positive function
identity before accepting even a syntactically valid body. An ambiguous stop
does not dispatch, fabricate a tool result or trigger a retry. Any reported
provider usage is still retained.
A blank body in an otherwise canonical call yields a failed receipt, not a
usable first script.

No worker, broker, approval, replay journal, or pending-effect checkpoint
runs for that rejected call. The model can submit a new corrected call within
the existing call, turn, token and approval ceilings. A mixed batch, unstable
identity, disabled function, interrupted stream or repeated call ID is not
recovered by this path. A rejected ID remains reserved in canonical history;
a corrected request must use a new ID. This does not retry any tool automatically.

Compiler diagnostics include the compiler code, physical script line and column
when available, known BCL source/target types, and fixed correction guidance.
When Roslyn can identify a method group, a void expression, an untyped null, or a JSON value, the hint addresses that expression. For missing members it distinguishes an unawaited task, JSON, nullable JSON, text and arrays without quoting the requested identifier. Non-callable members get a property-versus-method hint. Diagnostics never rewrite the script or infer a missing action.
They do not echo raw diagnostic arguments, user-defined identifiers or mapped
filenames. Fix compile errors before dispatch; a failed compile never starts
brokered operations. A runtime, deadline, protocol or aggregate store rejection includes a bounded
summary of observed tool outcomes (returned success, returned failure or blocked,
or no confirmed result). These are broker receipts, not proof of rollback or
external effect state. Verify effects before repeating writes or external
actions; there is no automatic replay. The trace records the fixed failure
category and existing nested spans, not raw diagnostics, scripts or arguments.
Distinguish a functionally corrected task from a
strict run with no failed tool attempts; this recovery never changes a failed
attempt to success.

Run `dotnet run --no-build -c Release --project Checks -- --code-mode-reliability`
for the portable regression, `--code-mode-compiler-matrix` for the expanded synthetic compilation matrix, and `--code-mode-reliability-native` for native
worker/approval acceptance on a properly isolated host. These are scripted
provider fixtures, not evidence of improved real LLM-generated scripts.
Repeat the paired live benchmark separately with authorized credentials and
a working native sandbox before claiming a model-quality improvement.
For first-script quality, compare identical tasks and formulations on both
revisions without repairs or execution. Report protocol exceptions, rejected
arguments, missing/multiple calls and compiler rejections separately; an
actionable rejection is not a first-script success. Only a separate isolated
execution test can verify the requested effect or its absence.

### Unobserved broker tasks

A direct call to an asynchronous `Tools`, `Decisions` or `Models` SDK method
as a bare statement or an explicitly discarded task statement fails compilation
with `KCM001`. Await it, or retain the task and await it before returning.
`_ = await Tools.Edit(...);` and retaining tasks for `await Task.WhenAll(...)`
are supported. The compiler does not rewrite the script, reject arbitrary
C# warnings, or prove that every indirect task is awaited.

A worker that otherwise reports success with outstanding broker requests does
not commit its output or script store. The failed receipt summarizes what the
broker observed; a pending or failed reply is not evidence of no external
effect. Verify the result in a separate authorized read before deciding what
is still missing. No retry, extra turn budget, rollback or approval is implied.
If the script intentionally catches a settled error, the original C# semantics
continue to apply. This is not a general detector of mistakes in generated code.

### Native refactor recovery matrix

Use `--code-mode-refactor-manifest` for the portable fixture/compile check. It
defines, but does not execute, the native cases. On a host that passes the normal
isolated worker preflight, run `--code-mode-refactor-native FAMILY 10` once for
each of `rename`, `bounds`, `migration` and `reorder`. For a smoke test use
one seed instead of ten. The GitHub Actions Linux jobs exercise all 240 cases
with a synthetic Chat Completions adapter; they do not call a paid provider.
Fixtures cover dependent references, half-open boundaries, a JSON key migration
and parameter reordering. Each has ten names/data variants and six paths: clean
first attempt, compiler repair, malformed-call repair, partial edit followed by
an independent read and remaining edits, explicit denial, and cancellation after
one committed edit. Denial and cancellation are containment outcomes, not solved
engineering tasks. Each assertion checks the exact attempted mutations, approvals,
untouched files and existing user edits. Completed refactors must also turn a
failing behavior oracle into a passing one in an independent isolated worker.

For a real paired trial, freeze baseline and candidate, the goal, workspace seed,
permissions, model snapshot/settings and per-arm call/turn limits. Use fresh
workspaces; counterbalance arm order. Report clean first attempts, recoveries
conditional on each failure type, and final verified workspaces separately from
blocked, cancelled or uncertain cases. A compile-only probe with no broker and
no execution cannot establish a functional recovery rate. Stop on uncertain
billing/transport or missing native preflight; do not replay.

## Example

```csharp
// @options: {"max_output_tokens": 1000, "timeout_ms": 30000}
var files = await Tools.Find("*.cs");
var sources = await Task.WhenAll(files.Take(16).Select(Tools.Read));
var matches = sources.Count(source => source.Contains("TODO"));
Store("matchCount", matches);
Text(new { inspected = sources.Length });
return matches;
```

The host must configure a workspace for file tools. Without one, a script
can still use the authorized catalog. Typed Find, Grep, Ls, Write and Edit
helpers are described only when the effective catalog allows them. MCP
guidance appears only when MCP tools are accessible; use the exact advertised
name and inspect its contract before calling. The catalog's bounded C# contracts
are derived from the available tool names, the broker result conversion and
declared schemas; the same contract is available in `DescribeTool(name)`,
`ListTools()` and `SearchTools(query)`. A lookup does not invoke the tool.

`Tools.Call` always returns `Task<JsonElement>`; awaiting it yields a
`JsonElement`, not a C# string or an arbitrary CLR object. For text, inspect
`ValueKind` and use `GetString()` on a string element. For structured values
use `TryGetProperty` or `GetProperty` only on an object with a known field.
When only text is needed, `string text = await Tools.CallText(name, args);` calls the same broker exactly once. It unwraps a JSON string and returns JSON text for any other kind, including the string `"null"` for JSON null. This is not a way to fetch original response bytes. It does not swallow errors, grant access, validate a schema, or retry. Use `Tools.Call` if you must distinguish a JSON string from another JSON value.
MCP results are parsed JSON where possible, otherwise a string element;
declared output schemas describe expected structure but are not validated by
the broker. Missing schemas mean an unknown shape, not a generated return type.
`Tools.Read`, `Grep` and `Ls` await to strings, and `Find` awaits to
`string[]`. File mutation helpers await to a JSON string receipt; simply
await them when the return value is not needed.

Catalog queries do not invoke a remote tool. `AllTools` and `Namespaces`
are properties. `DescribeTool(name)` returns `JsonElement?`; use
`if (DescribeTool(name) is JsonElement metadata)` before inspecting its
fields. Only use a tool's advertised name and input schema. An awaited
broker failure throws, not a JSON object with a universal `Success` member.
If a mutation's acknowledgement is missing, verify with an authorized
read-only operation or report an unknown outcome. Do not resend the mutation.

```csharp
string source = await Tools.Read("note");
JsonElement receipt = await Tools.Call("read", "note");
if (receipt.ValueKind == JsonValueKind.String)
    Text(receipt.GetString());
return source.Length;
```

```csharp
var note = await Tools.Read("note");
return new { note, previous = Load<int>("matchCount") };
```

## Available operations

| API | Behavior |
| --- | --- |
| `Text(value)`, `Console.WriteLine(value)`, `return value;` | Append text or JSON in order |
| `Image(dataUrl)` | Validate a base64 PNG, JPEG, GIF or WebP and emit an image URL as JSON |
| `Exit()` | End successfully |
| `Store(key, value)`, `Load<T>(key)`, `Delete(key)` | Session-scoped JSON state committed only on success |
| `AllTools`, `Namespaces`, `ListTools(ns?)`, `SearchTools(query, limit?, ns?)`, `DescribeTool(name)`, `DescribeNamespace(name)` | Inspect the permitted catalog and deferred MCP namespaces |
| `Tools.Read(keyOrPath)`, `Tools.Find(pattern, path)`, `Tools.Grep(pattern, path)`, `Tools.Ls(path)` | Read or discover resources |
| `Tools.Write(path, content)`, `Tools.Edit(path, oldText, newText)`, `Tools.Shell(command, timeout)`, `Tools.Bash(command, timeout)`, `Tools.PowerShell(command, timeout)` | Request workspace operations subject to approval and scope |
| `Tools.Todo(new { action = "list" })`, `Tools.AskUser(question)` | Access session tasks or wait for clarification |
| `Tools.Call(name, args)`, `Tools.CallText(name, args)` | One named broker operation; return a JsonElement or its text projection, respectively |
| `Models.All`, `Models.Classify(model, context)`, `Models.GenerateImages(model, context)` | Use explicitly registered SDK model callbacks with at most four concurrent calls |

For example, `await Tools.Call("mcp__read_guide")` invokes the fixed
`mcp/read-guide` binding in the example configuration. When Code Mode is
enabled (`CodeExposure.On` or `CodeExposure.Only`), `mcp__*` tool schemas are
deferred out of the top-level model prompt and replaced with compact namespace
summaries (`mcp__<server>` with tool counts and bounded descriptions) to keep
the prompt prefix stable for caching. In `CodeExposure.Only`, the inline tool
list is also bounded with an explicit `+N more tools omitted` hint pointing to
`SearchTools`, `DescribeTool`, and `ListTools`. Inside Code Mode, the worker
catalog carries real `description`, `namespace`, `inputSchema`,
`outputSchema` metadata and a bounded `contract` summary so scripts can discover and invoke tools cleanly. MCP
results drop `_meta` recursively and prefer `structuredContent` when present;
dynamic MCP calls validate arguments against `inputSchema` and return schema
hints on error. Unavailable or denied operations throw inside the script. Await
every task whose result matters. Only script output and errors enter the next
model request. Tool events remain visible to the trusted client. Calls
completed before a failure are not undone.

## Execution boundary

Build and publish with the .NET 10 SDK. The publish output must include the
ScriptWorker directory. See [platform setup](platforms.md) for the supported sandbox on each host.
For the native Linux runner, install bubblewrap and util-linux and enable
unprivileged user namespaces. The host starts the worker with an empty inherited
environment, isolated network and process namespaces, read-only runtime mounts
and 16 MiB of scratch space. The workspace is not mounted into the script
process, even under FullAccess. Only the broker can call authorized tools.
If containment cannot start the call fails. There is no direct execution fallback.

The default wall deadline is 60 seconds. A script may request up to 120 seconds.
Limits include a 512 MiB managed GC heap, 8 GiB address space, 120 CPU seconds,
128 nested calls, 256 Ki characters per stored value and 1 Mi characters per
store. These are process and protocol limits, not a machine-wide resource quota.
The output budget estimates four characters per token. The default is 10,000
tokens. Oversized results retain the head and tail with a session key for
`Tools.Read`. An output over the worker's hard limit fails. Store and output
state travel with trusted session snapshots and independent forks.

## Sandbox scopes

Set `KELPIE_WORKSPACE` to an absolute dedicated project directory.
Use a real path without symlinks. Keep parent directories under trusted host control. Keep host
binaries, bindings, API credentials and model caches outside that directory.
A workspace is a shared trust boundary. Do not mount untrusted host sockets,
hard links to private data, secrets or additional filesystems inside it.

- **ReadOnly** excludes mutations and shell commands for both direct and nested calls.
- **Workspace** mounts the project into Linux tool workers, isolates networking
  and masks existing top-level .git, .env, .ssh and .kelpie entries. Native reads
  use read-only mounts. A workspace shell can write project files.
- **FullAccess** additionally permits Bash on the host as the service user.
  It requires the host opt-in `KELPIE_ALLOW_HOST=1`, a configured workspace
  and an explicit session scope. Enable it only for trusted workloads. Shell
  commands in this mode can reach data outside the project and use the network.

Permission prompts are separate. Selecting the FullAccess approval policy never
changes the sandbox. Ask and Plan enforce read-only behavior at dispatch.
External services and MCP callbacks remain responsible for their own isolation.

## Decision callbacks

The [decision policy](decision-engine.md) controls access to the session provider. A script never receives its credentials. Check availability before sending data through the host broker.

```csharp
if (!Decisions.Available || !Decisions.Capabilities.Contains("classify")) return "?";
string note = await Tools.Read("note");
string? category = await Decisions.Classify(note, new[] { "Access", "Billing" });
return category ?? "?";
```

Use `Decisions.Capabilities` to inspect the operations. `Choose` and `Classify` return `Task<string?>`: compare the awaited string to the option labels, not to an integer; `null` means inconclusive. `Evaluate` returns `Task<bool?>`. `SelectMany` and `Rank` return `Task<string[]>`. `SelectMany` keeps uncertain candidates; `Rank` orders by binary relevance and preserves ties.

`Decisions.Batch(DecisionQuestion[] questions, string state = "")` returns `Task<DecisionAnswer[]>` in question order. For binary questions omit `Options` (0 means false and 1 means true). For choice questions supply at least two options; the result is a zero-based option index. For both, check the nullable `Index` and confidence (at least 0.8) before acting. A broker denial is not an inconclusive classification. No callback invokes a generative model implicitly.

The default limits are 128 logical questions, 16 provider calls and four concurrent callbacks shared with Models. Each SDK call counts toward the 128 internal call limit. Each provider request has a ten-second deadline within the script deadline. The host can lower these limits. Read-only scripts have no external model callbacks.

### Task values and broker evidence

Return, print or store the **result** of an async operation, not its task object. For example, retain a task for concurrency, then use `return await pending;` or `Text(await pending);`. A `Task` without a result must be awaited as a statement. The compiler rejects statically typed task values passed directly to the script's return, `Text` or `Store` boundary with `KCM002`. A task returned from a local task-producing helper, intentionally selected task properties and correctly awaited batches remain valid. This is a narrow type check, not general dataflow analysis of arbitrary objects. Argument-type diagnostics use known source/destination types when unambiguous; unknown types, source expressions and parameter names are not echoed.

On the next model request, JSON tool receipts for a completed script can include `HostBrokerActivity` (Gemini: `hostBrokerActivity`). Its counts describe broker requests observed by the host: successful replies, failed or blocked replies, replies with no confirmed outcome, and successful built-in write/edit calls among the successes. The counters are outside script text, include caught failures, and do not establish that a remote effect occurred, was rolled back, changed a file, or satisfied the user's goal. Shell and MCP results are not counted as built-in write/edit calls. Verify the required postcondition independently. No broker traffic is normal for local computations. Missing evidence is not a zero count; these transient counts are not restored from serialized history. Code Mode output remains inside the provider's result envelope even then: script text cannot supply missing host fields, and the context preflight measures the same projected result. The normal task trace and protected diff remain the durable record. No extra model calls, approvals or retries are made to supply these counts.
