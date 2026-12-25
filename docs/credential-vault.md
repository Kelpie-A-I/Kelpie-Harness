# Credential vault

The Host can use an opaque credential reference for a fixed HTTPS model profile, decision profile or MCP binding. An enabled, explicitly allowlisted installation also exposes a native `request_credential` tool; there is no read-secret API. The coordinator, tool arguments, scripts and Decision Model receive application data, never an authorization header. The existing non-vault profiles continue to work. The vault is optional and does not need a Decision Model.

## Deploy

Use a dedicated unprivileged local OS account per trust domain. Do not bind a secret-manager interface, a credential-bearing host configuration file or unrestricted host administration to an agent. Configure the following for the Host through a trusted service manager or OS secret store, not a repository, model prompt, shell argument, workspace file or checked-in environment file:

| Setting | Purpose |
| --- | --- |
| `KELPIE_VAULT_DIR` | Absolute dedicated local directory outside workspaces, the process working directory, worktrees, archives, checkpoints, subagent profiles (including the default directory) and the configured ChatGPT account store. No links. |
| `KELPIE_VAULT_ENV` | Stable installation/environment identifier, e.g. `production`; changing it invalidates decryption. |
| `KELPIE_VAULT_KEY` | Independently generated 32 random bytes encoded as base64, supplied by the operator's secret manager. Never derive it from a password or re-use another Kelpie key. |
| `KELPIE_VAULT_TOKEN` | Independently generated high-entropy administrative bearer token (at least 32 characters), distinct from the session bearer and key. |
| `KELPIE_SESSION_TOKEN` | Regular Host session API token. It cannot manage the vault. |

Configure all four vault settings or none. Missing/invalid configuration or a mismatched store/key/environment fails closed. Unrestricted same-user shell access (`KELPIE_ALLOW_HOST=1`) and a Host-resident vault are deliberately incompatible; run those workloads under a separate security principal. The operator must own and protect the directory and its ancestors. The Host creates a private directory on first use: owner-only on Unix; current-user ACL on Windows. It rejects unsafe existing permissions. On existing Windows directories, only the owner, local system and administrators may have allow entries. Linux/macOS additionally verify the effective user and each path ancestor using the OS-provided `/usr/bin/stat`. Ancestors must belong to the user or root; a shared writable ancestor must enforce sticky-directory semantics, as a standard `/tmp` does. A failed ownership check disables the vault. Windows accepts absolute drive-letter paths on local fixed volumes only. UNC paths, device namespaces and mapped network drives are rejected. Trusted parent DACLs, secret backups and memory dumps are OS operator responsibilities.

## Administrative HTTP contract

Use a trusted local client against `http://127.0.0.1:5248`; do not proxy these routes to a network or enable HTTP body/header logging. Browser origins other than the Host origin are rejected. Authenticate each request to the following routes using the **vault administrator** bearer. Session creation/operation still uses the separate session bearer. Administrative responses are marked `no-store`. Project, credential name, and binding identifiers use ASCII alphanumerics plus `.`, `_`, `-`, maximum 96 characters.

| Method and path | Effect |
| --- | --- |
| `POST /vault/{project}` | Create. Send `application/octet-stream` with known Content-Length (1–4096 visible ASCII bytes), and headers `Kelpie-Name`, `Kelpie-Purpose` (`provider`, `decision` or `mcp`), `Kelpie-Target` (configured profile/binding name), `Kelpie-Endpoint` (fixed absolute HTTPS URL). Returns metadata and a generated UUID (201). |
| `GET /vault/{project}/requests` | List pending authorization requests in this project for their exact credential/session/optional child. No secrets. |
| `GET /vault/{project}/requests/new` | List pending new credential enrollments with request, project, session, optional agent, exact purpose/target/endpoint, requested field names and expiry. |
| `PUT /vault/{project}/requests/new/{session}/{request}` | Explicitly approve and provision for that exact live request. Echo `Kelpie-Purpose`, `Kelpie-Target`, `Kelpie-Endpoint` and, for a child, `?agent={uuid}`. Use a private request body as described below. Returns only `credentialReference` (201). |
| `DELETE /vault/{project}/requests/new/{session}/{request}` | Explicitly deny the same exact pending request; include scope headers and agent selector as above. No value or record. |
| `GET /vault/{project}` | List only that project's metadata: ID, operator label, purpose, target, endpoint and revoked state. No route returns the value. |
| `PUT /vault/{project}/{id}` | Replace the token; same body rules. Invalidates all existing grants. Cannot revive a revoked ID. |
| `PUT /vault/{project}/{id}/sessions/{session}` | Authorize only that live session's coordinator. Add `?agent={subagent-uuid}` to authorize only that individual child. |
| `DELETE /vault/{project}/{id}/sessions/{session}` | Withdraw this grant only. The optional agent selector works the same way. |
| `POST /vault/{project}/{id}/revoke` | Invalidate all grants and persist a value-free revoked tombstone. |
| `DELETE /vault/{project}/{id}` | Remove the record and its grants; recreating the same label gets a new ID. |

By default, a missing grant is denied immediately. To authorize a new Goal or a new subagent before its first model call, set `waitForCredentials: true` on session/Goal creation. The Host waits at most 90 seconds only for an existing, non-revoked, matching binding in the same project. An operator polls the pending-request route and grants that exact session and optional child, or denies it with DELETE. Expiration, cancellation, rotation and revocation cannot implicitly grant use. This is independent of tool approval mode.

Immediately before every network dispatch, including a retry or MCP session initialization, the transport must match the current session instance, actor, project, reference, purpose, binding name, HTTP method and exact endpoint. Another project, a sibling, fork, recovered or new session does not inherit access. A token granted to the coordinator is not granted to its children. Existing grants disappear on Host restart, rotation, deletion or revocation. Revocation prevents **new** credential uses; it cannot retract an already admitted HTTPS request or invalidate the provider's own key. Revoke upstream too after a suspected leak. Each Host deployment is one administrative trust boundary, not a multi-user identity provider.

Grants are kept in memory and capped at 4,096 across the Host. Remove grants when actors retire. Rotation or revocation invalidates all grants for the credential; restarting the Host clears all grants. New grants are refused at capacity; existing grants can still be used or removed.

## Agent-requested enrollment

The trusted host opts in a fixed HTTPS MCP binding with `"RequestCredential": true` instead of `CredentialReference`. It may additionally set `KELPIE_VAULT_REQUEST_TARGETS` to a JSON array of trusted `{"purpose":"provider","target":"research","endpoint":"https://inference.example.invalid/v1/chat/completions"}` entries for provider and decision provisioning. These are an explicit operator allowlist, not agent-controlled configuration. An unconfigured destination cannot create a request. Use only display-safe binding identifiers and endpoint URLs; never put a key in an identifier, URL or field name.

The broker exposes the native tool to non-read-only turns only when the vault is enabled and at least one target is configured. It is available in the native catalog and inside Code Mode through `Tools.Call("request_credential", new { purpose, target, endpoint, fields })`, subject to the same session policy. An example request is:

```json
{"purpose":"mcp","target":"research","endpoint":"https://connector.example.invalid/mcp","fields":["Chave de API"]}
```

Only names are supplied. The optional `fields` array defaults to `["credential"]`; specify one to four distinct names of at most 48 ASCII letters/digits/spaces/underscores/hyphens, without leading/trailing whitespace. Case-insensitive duplicates, unknown arguments, malformed input and unsupported scope are rejected. Names are metadata, not instructions. Never place a value in a tool argument, chat prompt, script or generic session reply.

The tool waits for explicit new-credential approval, independent of the existing first-use grant setting or automatic tool approval mode. The live session event has `interaction.kind = "credential_request"`, a request UUID as the interaction ID and a `credentialRequest` object containing project, session, optional agent, purpose, target, normalized HTTPS endpoint, field names and expiry. Events use the existing event serialization contract; the HTTP session snapshot also provides the pending interaction. A future Kelpie Code client should render all fields as masked private inputs, display the destination and actor, and show explicit approve/deny controls. The UI is not implemented here. The regular `reply` command cannot submit credentials.

On approval a trusted UI sends the exact field set as a JSON object with string values to the admin-only PUT route, over the private local Host channel with the separate vault administrator bearer. Use `Content-Type: application/json` with no parameters or a single `charset=utf-8` parameter (case-insensitive, quoted or unquoted). Other media types, encodings and duplicate parameters are not accepted for JSON fields. The request needs a known Content-Length no larger than 100,000 bytes, and every value must encode to 1–4096 UTF-8 bytes. A one-field ASCII token may alternatively use the existing `application/octet-stream` format and must meet the vault bearer token constraints. JSON submissions for a single field also enforce those token constraints. Missing, extra, duplicate, non-string and malformed fields fail before writing a record. No partial result is created. A two-to-four-field submission is stored in one encrypted bundle record alongside only the field names; the existing scalar rotation and transport refuse such bundles. This captures securely but **does not** perform website logins or invent a consumer for a bundle.

The enrollment is consumed once on approval or denial; expiration (up to 90 seconds; earlier cancellation can occur at the parent or Code Mode deadline), cancellation while pending, wrong session instance/project/actor/scope and replay fail closed. Approval atomically provisions one record and creates a grant for only the pending actor. The accepted decision precedes any later cancellation; normal admin revocation is available after acceptance. An approved single value is usable through its exact opted-in MCP binding (which still requires normal tool approval); other sessions and actors cannot inherit the reference. Rotation/revocation invalidate the ephemeral association. Provider/decision references require explicit operator profile configuration; this tool does not hot-reconfigure models. The model receives only an opaque reference and status, never field values. Do not expose the administrator bearer, response header, body, key or stored value to the model or scripts. Pending requests are not recovered across restart.

## Configure consumers and migrate

Use the generated UUID in trusted config. Only the explicit agent-requested enrollment returns a reference to its requesting agent; a reference alone does not authorize transport. For example, a model entry in `KELPIE_PROFILES`:

```json
{
  "research": {
    "Provider": "custom",
    "Model": "example-model",
    "Endpoint": "https://inference.example.invalid/v1/chat/completions",
    "CredentialReference": "<credential-uuid>"
  }
}
```

Here the credential's target is `research`, purpose `provider`; the endpoint must match exactly. `KELPIE_DECISION_PROFILES` uses the same property with purpose `decision`. For an entry under `Tools` in `KELPIE_BINDINGS`, set the property alongside `Endpoint` and `Tool`; use purpose `mcp` and the binding's dictionary key, not its remote tool name. The MCP tool's existing approval, discovery and sandbox policies still apply. Global discovery never sends vault credentials; in-session MCP discovery, if configured, uses the same exact grant. No grant carries over to another provider, auxiliary model or integration. A branch handoff runs under the source fork’s own credential scope, not the parent or the new conversation. Standalone control/voice intent runners have no conversation principal: select a non-vault profile there. Scoped MCP calls reuse a remote session only under the same actor and grant generation. Discovery, initialization and execution pin that generation; siblings and rotated or reissued credentials never share remote session IDs. A bounded cache may evict inactive handles and reinitialize them on demand.

Existing environment-key profiles are not auto-imported. To migrate, provision a credential through the admin route, configure its UUID **instead of** `KeyVariable`, grant the intended session/actor, verify a request, then remove the old environment variable and rotate it upstream if appropriate. No command scans environment variables, system keychains or personal files for credentials. Current vault transports support fixed HTTPS bearer endpoints and Anthropic Messages' `x-api-key`; provider-specific OAuth accounts and Gemini's dynamic URI are intentionally excluded. Do not put credentials in endpoint URLs (userinfo, query and fragments are rejected), profile names or metadata.

## Protection and limits

Records and metadata use the platform's AES-256-GCM implementation with a fresh random 96-bit nonce, 128-bit tag and authenticated format/environment/record ID. Encrypted replacements are written privately and atomically; a single process exclusively owns the vault directory. Corrupt data is rejected; the store is never silently reset. Only a matching configured transport can attach a token, only on POST, without redirects, ambient proxies or cookies. Authenticated response streams are checked for a verbatim reflection of the current credential across read boundaries; such responses are rejected, not emitted as model/tool content. Header and status-text reflections are also rejected. For vault-backed model calls we additionally buffer decoded output until validation completes, inspecting concatenated text, decoded tool calls and structured arguments before emitting a single event. MCP validates decoded fields and text blocks. Limits are 4 MiB of wire data per response, 1 Mi characters of model output, and 16,384 model events; excess fails closed. This delays first visible text; the application does not publish an observed streaming TPS from replayed buffered deltas. The latest valid primitive numeric usage receipt is kept independently and forwarded once on terminal failure, disclosure rejection or cancellation after receipt; successful validation preserves existing event ordering and count. Unknown counts stay unknown; neither buffered text nor tool requests are emitted on validation failure. Failed receipts omit both generation and streaming timing. Provider-native generation timings remain available on successful requests. Typed context overflow and HTTP 400/422 keep the existing one-time compaction or tool-choice retry where eligible; no upstream error message or body is forwarded. Credential authorization trace metadata contains only purpose and outcome; enrollment spans contain tool, owner, request interaction ID, timing and terminal outcome, not the field names, destination, reference or any values.

This protects against reading or copying storage without the external master key, accidental prompt/log/checkpoint inclusion and unauthorized Harness actors. It does **not** protect against a compromised host process, OS account/admin, a malicious recipient (which necessarily receives its own key), manually entered secrets in a prompt, or deliberately encoded exfiltration by a trusted provider. Use reputable fixed endpoints and least-privilege upstream scopes. Managed HTTP header strings and platform TLS buffers cannot be reliably erased; transient owned byte buffers are cleared. Backup copies can contain older encrypted values; there is no anti-rollback counter or guaranteed physical erasure. There is no automatic sync, key recovery or multi-device key sharing. Back up the protected store and its independently secured key through appropriate channels. With a lost master key, reprovision from the issuer; do not reset a damaged vault in place. To change master keys, enroll fresh upstream credentials into a new private store, update references and grants and revoke old upstream credentials.

## Verification

```sh
dotnet build Kelpie.slnx -m:1 -c Release -warnaserror
dotnet run --no-build -c Release --project Checks -- --credential-vault
dotnet run --no-build -c Release --project Checks -- --portable
dotnet run --no-build -c Release --project Checks -- --offline-bench
python3 -B Checks/credential_vault_host.py "$(command -v dotnet)" Host/bin/Release/net10.0/Host.dll
```

The last check uses Linux, Python, OpenSSL and a free loopback port 5248. It generates a temporary test CA/certificate and synthetic tokens, trusts them only in the test process, exercises the actual HTTP Host against local HTTPS model, Decision Model and MCP fixtures, inspects safe projections/checkpoints and destroys its temporary directory. No cloud calls or personal credentials are needed. Portable tests cover real delegated actors, lifecycle, storage tamper detection, permissions and bounded stream guarding. On each target OS, independently verify installation-specific directory ACLs and the configured external key delivery before deployment.
