# Validation

Always include live SubQ checks when validating harness changes. Run
`dotnet run --project Checks -- --subq` and, for delegation changes,
`dotnet run --project Checks -- --subq-agents` alongside local tests.
These commands use paid requests with synthetic data. Use environment
credentials only. Never log keys or send private workspace data.
Report blocked or failed live checks separately from local results.
