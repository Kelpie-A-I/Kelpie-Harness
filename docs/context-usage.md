# Context window usage

A client can answer “what is in this model's window right now?” without downloading the transcript or knowing how the provider formats prompts. Request the live session's latest aggregate:

```http
GET /sessions/{id}/context-usage?project={project}
Authorization: Bearer {host-session-token}
```

The response is `{ "snapshot": null }` until the first primary model request, including after reset, fork or restoration. A missing session or mismatched project returns 404. Requests without a valid token return 401. The response is not cacheable. It never contains prompts, file names, file contents, tool arguments, skill names, images or credentials. This is a Host capability for trusted clients, not a model tool.

## Reading a snapshot

- `requestNumber` and `model` identify the most recently submitted request in this live session. Each tool continuation, retry or model switch replaces the previous aggregate. Auxiliary summarizer, Goal evidence or Decision Model calls do not replace it. Their inference remains visible in task telemetry. The primary counter does not increment for these helpers.
- `occupied` carries `tokens`, `source` and `percentOfWindow`. An input count actually reported by the provider supersedes the estimate; normalized input already includes cached tokens. Cached and output tokens are not added to input. Confidence applies to the total, not to individual categories. A Chat or Ollama provider can report input without output; input is still authoritative. An unavailable counter stays unknown in inference telemetry (null), contributes to its unknown-request count, and does not fabricate a generation rate. The low-level Usage event uses -1 for a missing counter; the legacy complete-receipt spend ledger continues to exclude incomplete receipts.
- `capacityTokens` is the selected profile's configured model capacity, never inferred from a request budget. `reservedOutputTokens` is the explicit turn reservation (zero by default), not an estimate of the response. `inputBudgetTokens` is the effective configured turn limit after applying the model limit and reservation.
- `windowFreeTokens` is model capacity minus occupied input and reservation, floored at zero. `availableInputTokens` instead uses the effective input budget: actual usable headroom can be smaller than the physical window. Both are estimates when occupancy is estimated, and null if capacity or occupancy is unknown. Never substitute zero for null.
- `categories` contains disjoint estimates. `percentOfWindow` uses the model capacity, not the sum of the visible rows. It is null without a known model limit or token amount. `absent` means that no content from that category was included. `unknown` is not the same as absent.
- `categoryAllocationStatus` distinguishes `estimateOnly`, `partialEstimate`, `withinReportedInput`, and `exceedsReportedInput`. In the last case the estimates collectively exceed measured occupancy. Every category percentage is suppressed, even where model capacity is known. Display the measured occupancy and estimates on separate axes; never stack those category estimates against the measured available space. For a compatible estimate, the category shares remain estimates, not tokenizer measurements. Unpriced content remains unknown even when a reported total is available.
- `estimatedSubtotalTokens` is the sum of non-null category tokens. `hasUnpricedContent` identifies present content that the estimator cannot price. `differenceFromEstimate` is the **signed** difference between the reported total and this subtotal when available. It reconciles two different measurements and is **not** an extra category; it can be negative. Do not label the difference as image cost or proportionally distribute it across rows.

| Key | What counts |
| --- | --- |
| instructions | System and turn instructions. A list of available skills is guidance, not loaded skill content. |
| history | Included user and assistant text, and the assistant's tool call names and arguments. Only history retained in this request counts. |
| attachments | Inline images actually sent. With no provider image-token breakdown their allocation is unknown; base64 length is not a token price. |
| toolDefinitions | Available resource identifiers, advertised tool and MCP descriptions, and the Code Mode tool catalog actually included. |
| toolResults | Tool and MCP results actually sent, including file reads. A read file is not counted again as an attachment. Files in the workspace are never opened by this observer. |
| skills | Loaded skill instructions in the prompt or returned by a successful skill load. |
| compaction | Model-generated summaries, archive notices and reduced result projections replacing original content. |
| other | Known request metadata, such as call IDs or transient Harness hints. |

The lightweight estimator counts UTF-8 content bytes by source and rounds up once per category at four bytes per token. This is not the provider's tokenizer: adapter-specific schemas, templates and framing can change tokenization. Metadata and provider-specific payloads do not round-trip through the endpoint. Comparing the sum of estimated rows with an actually measured total is not a per-category measurement.

## Lifecycle and verification

Capture occurs after projection, compaction and the final request hook, just before a primary model stream starts. A reported input count can arrive later for that same request. Clients should refresh after existing model/usage/turn lifecycle notifications; no new inference or duplicate trace span is created. A cancelled or failed attempt can remain the latest attempted input. When a Chat Completions stream supplies valid counts, the adapter retains its latest merged receipt exactly once, including a terminal SSE error frame containing usage, a later frame failure, premature EOF or cancellation during reading. HTTP errors before the stream or a response without valid usage do not provide measured counters. This updates the active primary snapshot only when input was reported and does not mark the inference successful; missing counters stay unknown. No historical aggregation or checkpoint migration is performed. The Kelpie Code indicator and rendering are intentionally separate.

1. Run `dotnet build -m:1 -c Release -warnaserror`, then `dotnet run --no-build -c Release --project Checks -- --context-usage`. The synthetic fixtures exercise the same Session entry point with and without a Decision Model, tool continuation, attachment, unused file, explicit skill, measured/unknown totals, provider-hook replacement, compacted history, reset, model switching, auxiliary Goal calls, partial provider counters and suppression of incompatible category percentages.
2. Run `python3 Checks/task_observability_host.py "$(command -v dotnet)" Host/bin/Release/net10.0/Host.dll` with loopback port 5248 free. It launches the real Host with local fixture providers. It verifies bearer/project boundaries, a fresh snapshot, measured vs estimated requests, a partial input-only receipt including the unknown output in task telemetry, skill + MCP usage and the absence of raw synthetic content.
3. For a manual session, read the endpoint before sending anything (null), send a prompt that reads a bound file, then poll the endpoint after the tool completes. Check that the latest reported request input is not session spend and that reading the same snapshot twice does not add timeline events.
