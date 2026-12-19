# Verification notes

## Live provider checks

The test task asks when a lighthouse opens. Only a workspace tool has the
opening time. A successful run requires exactly one authorized read and a
correct final answer.

| Scenario | Correct | Reads | Total time | SubQ requests | Decision |
| --- | --- | --- | --- | --- | --- |
| Savant 1.4 | Yes | 1 | 4,347 ms | 2 | Provider default |
| Savant 1.4 with Snap 1.3 | Yes | 1 | 3,359 ms | 3 | No accepted reasoning recommendation |
| Local Qwen3 to Savant, then Snap evaluation | Yes | 1 | Unmeasured | 2 | Complete |

The first two rows are single end-to-end measurements. They do not establish
a speed advantage. The second row exercised fallback to the provider default.
The third row verified that the external model answered from the local
model's prior result without repeating the operation. Snap evaluated the
verified read count and answer. These seven requests used synthetic data.

The [SubQ model list](https://docs.subq.ai/markdown/using-the-api/models.md)
listed text input and output as free for both models at verification time.
That implies an estimated public list price of USD 0 for each task. No
account invoice or credit balance was checked. Pricing and availability may
change. Live checks require explicit flags and may incur charges.

## Local comparison

| Scenario | Correct | Time | Approval prompts | API cost |
| --- | --- | --- | --- | --- |
| Local LLM only | Yes | 5,457 ms | 1 | USD 0 |
| Local LLM with fixed advice | Yes | 2,280 ms | 0 | USD 0 |
| Local LLM with simulated outage | Yes | 2,245 ms | 1 | USD 0 |

All three scenarios used a real Qwen3-0.6B-Q8_0 model at temperature zero.
The simulated services isolate policy behavior. Shared prompt caching affects
timings. Local hardware and electricity costs are excluded. In an earlier
run at the server's default sampling settings, the model skipped the tool.
The task assertion detected this despite a fluent response.

## Backend

The published Release host was exercised over loopback using the authenticated
HTTP API. An unauthenticated request was rejected. The host verified the
cached runtime and model, started inference, streamed an approval event,
accepted a reply and returned the note's opening time in session history.
Two background jobs checked the same note. The wrong expected value blocked
completion before review. Correct evidence and a positive local LLM review
produced a completed goal.

The MCP, Ollama and autonomous executor boundaries use fixtures or host
bindings. A deployed Kelpie Code frontend, remote browser and desktop services
were outside this backend validation.
