# Validation

Always include live SubQ checks when validating harness changes. Run
`dotnet run --project Checks -- --subq` and, for delegation changes,
`dotnet run --project Checks -- --subq-agents` alongside local tests.
These commands use paid requests with synthetic data. Use environment
credentials only. Never log keys or send private workspace data.
Report blocked or failed live checks separately from local results.


# Task trace coverage

Every Harness feature must assess the completed-task trace in the same change.
Execution-affecting work must record a span or a truthful outcome event with
monotonic timing, parent/owner identity, a terminal status and safe metadata.
Reuse the existing broker and trace boundary instead of counting an operation
twice. Add a regression through the real entry point and update the coverage
matrix in [Task observability](docs/task-observability.md). If the feature has
no execution trace, document why and verify that existing trace behavior is
unchanged. Never log prompts, credentials, hidden reasoning or raw tool and
provider payloads in the trace.
