# Native Goal evidence

A completed Goal requires current independent evidence for every criterion and every required claim. A criterion has a host-owned verifier and optional explicit claims; without explicit claims, its requirement is the claim.

SDK verifiers can attest the actual resource, run, commit, and artifact with `Evidence.Subject`. Set the expected subject on `Criterion.Subject`. All identifiers present on the expected subject must match exactly. For example, a passing test for another commit or run does not support the current claim. Do not infer subject metadata from assistant text or untrusted tool output. The HTTP Goal probe binds its evidence to the actual resource it independently reads.

The Harness stamps evidence with an attempt-scoped ID. Results expose the criterion and claim IDs, their `verified`, `contradicted`, or `unsupported` verdicts, and the actual evidence ID when supported or contradicted by the same subject. Missing, wrong-subject, or malformed citations remain unsupported. Failing independent evidence cannot be overridden by the decision provider or the active LLM. A Goal stays pending if any required claim does not verify.

An enabled decision model can adjudicate the relationship to already-vetted evidence using the Goal decision budget. When no decision model can decide, the active session LLM evaluates the supplied claims without tools. Only valid claim/evidence pairs count; a single trusted eligible claim also accepts the existing `complete`/ `pending` response format. Review providers receive bounded evidence and worker-response data, not new tool permissions. Read the full backing evidence to confirm sensitive outcomes.
