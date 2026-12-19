# Kelpie Harness

An experimental .NET 10 agent loop. Core has no UI, storage, or provider dependencies.

## Build and verify

From the repository root with the .NET 10 SDK installed, run

```sh
dotnet build -warnaserror
dotnet run --project Checks
```

The checks use simulated Ollama HTTP responses and require no API key or model.
They exit with a nonzero status on failure.

## Try a local model

Start Ollama on 127.0.0.1 port 11434 and use an installed model that supports
streaming tool calls. For example, with qwen3:8b already installed, run

```sh
dotnet run --project Demo -- qwen3:8b
```

The model should read a built-in note and answer that the lighthouse opens
at sunrise. The demo exits with status 1 if no read succeeds. Press Ctrl+C
to cancel. Ollama is an example adapter and the model name is configurable.

## Execution and trust boundary

- Reuse a Session for conversation history. Consume SendAsync to completion
  to commit a turn. Cancellation or early disposal discards that turn, including
  text already streamed to the caller. External actions cannot be rolled back.
- Each model response may end with one tool request. The session permits up
  to eight calls per turn and rejects duplicate call IDs within that turn.
- Workspace snapshots explicit resource grants. A model supplies an exact
  resource key. Only trusted host code supplies read callbacks. The demo
  exposes one preauthorized in-memory note and accepts no filesystem paths.
- For grants requiring approval, Ask requires a positive human response.
  ApproveForMe can skip the question only for explicitly eligible grants with
  a positive recommendation. Otherwise it asks, denying if no handler exists.
  FullAccess skips questions within the same grants. All modes reject unknown
  keys and tools before contacting approval handlers.
- Providers, callbacks and approval handlers must honor cancellation tokens.
  The grant list limits tool dispatch only. It provides no OS isolation for
  untrusted code. Process sandboxing, Code Mode and durable storage are pending.
