# Native semantic retrieval

Use `semantic_find` in a session with an isolated workspace. It accepts `query`, optional workspace-relative `path`, a filename `pattern` (default `*`), and a `limit` from 1 to 8. It uses the normal read-only file broker and session hooks to find candidates and read only the first 40 lines of up to 16 candidate files. Exact path validation and workspace scope still apply. It does not execute any found file.

The Harness asks whether **any** candidate adequately addresses the query and assesses each candidate independently. Only adequate candidates with strong support are returned, ranked by their relevance confidence. `no_adequate_result` means the assessed set did not address the query; `inconclusive` means judgment or evidence was incomplete. Neither reports a forced winner. `considered` counts actually readable candidates assessed, not the entire workspace. Verify details with an authorized explicit read. Tighten the directory or glob if the bounded candidate set is insufficient.

The active session LLM is used by default; assessment cannot call tools. A host may set `KELPIE_RETRIEVAL_DECISION_PROVIDER` to the exact configured provider's `DecisionModelId` to authorize transmitting the bounded query and workspace previews to that provider. This is an operator permission, not a session or model request. An unavailable or capability-limited decision provider falls back to the same session LLM where possible.

The `SemanticRetrieval.FindAsync` SDK contract also accepts already-authorized candidate IDs and text without a filesystem dependency. It can be reused with other candidate sources; it does not store or connect to a memory system.
