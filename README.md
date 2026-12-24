# Kelpie Harness

![C#](https://img.shields.io/badge/C%23-512BD4?logo=dotnet&logoColor=white)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)
![ASP.NET Core](https://img.shields.io/badge/ASP.NET_Core-10-0066B8)
![Roslyn](https://img.shields.io/badge/Roslyn-C%23-287745)
![Blazor](https://img.shields.io/badge/Blazor-512BD4?logo=blazor&logoColor=white)

Kelpie Harness is the C#/.NET 10 backend for Kelpie Code. It owns the execution
loop, permissions, model selection and shared session state. Kelpie Code owns
the product interface. A development console is available for local testing.

[Configure providers, subscriptions and custom endpoints](docs/providers.md) · [Scoped credential vault](docs/credential-vault.md)

## Technology stack

| Area | Technology |
| --- | --- |
| Agent loop and session management | C# on .NET 10 |
| HTTP API and development console | ASP.NET Core and Blazor Server |
| Code Mode | Roslyn running in a separate .NET worker |
| Tool integration | Model Context Protocol (MCP) over HTTP |
| Execution isolation | bubblewrap on Linux, sandbox-exec on macOS, Windows file broker and WSL 2 |
| Local inference | External OpenAI-compatible or Ollama server configured via `KELPIE_PROFILES` |
| Continuous integration | GitHub Actions on Linux, macOS and Windows |

## Build and run

Install the .NET 10 SDK. For the full suite, prepare an isolated worker
using the [platform guide](docs/platforms.md). Linux uses bubblewrap and macOS
uses sandbox-exec. Windows uses AppContainer for native shell commands and Code Mode. WSL 2 is optional.
Start in the repository root.

```sh
dotnet build -warnaserror
dotnet run --project Checks
export KELPIE_SESSION_TOKEN="$(openssl rand -hex 32)"
dotnet run --project Host
```

Keep the token private. Give it to the local client through a secure channel.
The host listens on `http://127.0.0.1:5248`. Only the health check is public in
API mode. See the [Kelpie Code integration guide](docs/api.md) for installation,
streaming events, approvals, cancellation and goals. See [current context window usage](docs/context-usage.md) and [task observability](docs/task-observability.md)
for execution traces, provider metrics and coverage requirements.

For a local smoke test without a client, set `KELPIE_DEV_CONSOLE=1` before
starting Host and open the loopback address. The demo workspace contains one note. Without any provider credentials, bindings or
workspace files, the development console can run without a token. This
disables the session API. Use a trusted single-user computer.

## Inference

- **Local** connects to any Ollama or OpenAI-compatible loopback server
  configured through `KELPIE_PROFILES` (no bundled runtime download).
- **Savant** uses `subq-savant-1.4` on Chat Completions. Select `savant`
  explicitly or opt it into automatic routing with `KELPIE_AUTO_SAVANT=1`.
  The supported efforts are low, high and max. The provider controls temperature.
- **Snap** uses `subq-snap-1.3` on the Decisions API. Enable it per session.
  Configure `SUBQ_API_KEY` in a secret manager. A credential alone
  does not enable Snap. Decisions can send prompts, resource names, skill
  descriptions and evidence to SubQ. Remote chat receives conversation context
  including tool results. Both can incur charges.
- **Other providers** can use `KELPIE_CHAT_URL` (full HTTPS Chat Completions URL),
  `KELPIE_MODEL` and `KELPIE_API_KEY` with explicit model ID `external`.
  For an existing local Ollama model use `dotnet run --project Demo -- MODEL`.

## Decision engine

[Configure adaptive routing](docs/decision-engine.md), [use decisions in C# scripts](docs/code-mode.md#decision-callbacks) or [compare live SubQ trials](docs/decision-benchmarks.md).

## Verification

| Command | Scope |
| --- | --- |
| `dotnet run --project Checks` | Offline policy, loop, provider contract and runtime regression tests |
| `dotnet run --project Checks -- --backend` | Live local API, approval, history and goal checks against a running clean host with the same session token |
| `dotnet run --project Demo -- MODEL` | Real local tool call and streamed answer against Ollama |
| `dotnet run --project Compare -- MODEL` | Local task success, time, reads, prompts and API spend for baseline, simulated advice and outage |
| `dotnet run --project Compare -- MODEL --snap` | Adds live decision calls with the local LLM |
| `dotnet run --project Checks -- --subq` | Paid, synthetic Savant-only and Savant-with-Snap runs, at most seven requests total |
| `dotnet run --project Checks -- --subq-agents` | Paid, synthetic background delegation with Savant and Snap, at most ten requests |
| `dotnet run --project Checks -- --decision-suite` | Nine synthetic decision cases, up to 84 paid requests |
| `dotnet run -c Release --project Checks -- --endurance` | Long history, repeated compaction and concurrent delegates |
| `dotnet run -c Release --project Checks -- --soak` | Five-minute synthetic regression run |
| `dotnet run --project Checks -- --decisions` | Paid Savant goal with baseline, live Snap and simulated advisor outage, up to 28 requests |
| `dotnet run --project Checks -- --switch` | Local Ollama (`KELPIE_LOCAL_MODEL`) to remote SubQ handoff and live decision verdict, at most two SubQ requests |

Run the backend check against an isolated host with a configured `KELPIE_BACKEND_MODEL` (default `local`) and synthetic goal probes.

Live checks require explicit flags. They use a synthetic note, never configured
workspace files. Compare reports unknown paid API cost as null. Use provider
billing to reconcile amounts. Cached prompts and model warm-up affect timing.
A single run cannot establish relative performance.

## Implementation

- [Architecture and security boundaries](docs/architecture.md)
- [C# Code Mode and sandbox scopes](docs/code-mode.md)
- [Session API](docs/api.md)
- [Verification notes](docs/verification.md)
- [Example host bindings](bindings.example.json)

## Acknowledgements

Agent Desktop uses [Vercel's agent-desktop](https://github.com/vercel-labs/agent-desktop) for native desktop accessibility and automation, integrated through Kelpie's C# runtime.
