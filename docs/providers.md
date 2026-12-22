# Model providers

Copy [the profile template](profiles.example.json) outside the agent workspace.
Remove unused entries, replace every remaining placeholder and point
`KELPIE_PROFILES` to the file. Use exact property names. Set secrets in the
host environment. The profile stores only the variable name ending in
`_API_KEY`. Missing API keys skip the associated profiles.

Inspect `GET /sessions/models` (or `GET /sessions/models?discover=true` to also
query `GET /v1/models` on configured providers) and select the alias for a turn
or delegate.
Registration does not check account entitlement. Only enable `Automatic` for
providers authorized to receive session content without manual selection.
Reserve `local`, `external` and `savant` for built-in routes.

## Protocol selection

See [prompt caching](prompt-cache.md) for automatic prefix reuse and the
optional `PromptCache` profile setting.

| Provider | Protocol and requirements |
| --- | --- |
| `openai-responses` | OpenAI Responses with an API key |
| `chatgpt` | Responses with local user consent and an eligible plan |
| `anthropic-messages` | Anthropic Messages with streamed tool input and a 4,096-token output cap |
| `gemini` | Gemini streamGenerateContent with a bare model ID and function call signatures |
| `ollama` | Ollama chat, defaulting to `http://127.0.0.1:11434/api/chat` |
| `openai`, `anthropic`, `google` | Chat Completions compatibility endpoints |
| `deepseek`, `groq`, `mistral`, `xai`, `openrouter`, `together`, `fireworks`, `cerebras` | Fixed Chat Completions endpoints |
| `command-code`, `opencode-go`, `opencode-zen` | Chat Completions models available through the selected account |
| `custom` | Full Chat Completions URL in `Endpoint`, optional `IncludeUsage` for streamed usage |

Choose a model with streaming and function calling. Declare `ContextLimit`
and `SupportsImages` according to the selected model. Omit `Efforts` on
native Anthropic and Gemini profiles. Only `custom` and `ollama` accept an
endpoint override. Use HTTPS and a dedicated bearer key for remote gateways.
Unauthenticated HTTP is limited to loopback. Credentials, query strings
and fragments in endpoint URLs are rejected.

## Subscription routes and decision models

- [Command Code](https://commandcode.ai/docs/provider) requires API access.
  Check the plan or available API credits. Command Code Go excludes provider
  API access. Choose a model advertising `/chat/completions`. The host sends a
  conversation ID with chat requests.
- [OpenCode Go](https://opencode.ai/docs/console/go/) requires a key for a
  subscribed workspace. Choose a chat-compatible model from its Go catalog.
  Zen has a separate provider route.

Select a decision provider independently when opening a session or goal.
For example, include `"decisionModel":"opencode-go-jev"` in the request.
The host uses fixed environment names for these requests even if a chat
profile uses another variable.

| decisionModel | Credential variable | Model variable |
| --- | --- | --- |
| `command-code-jev` | `CMD_API_KEY` | `CMD_DECISION_MODEL` (alias: `CMD_JEV_MODEL`) |
| `opencode-go-jev` | `OPENCODE_API_KEY` | `OPENCODE_DECISION_MODEL` (alias: `OPENCODE_JEV_MODEL`) |
| `jev` | `TYPESAFE_API_KEY` | `TYPESAFE_DECISION_MODEL` (alias: `TYPESAFE_JEV_MODEL`) |
| `snap` | `SUBQ_SNAP_API_KEY` | `SUBQ_DECISION_MODEL` (alias: `SUBQ_SNAP_MODEL`) |

Remote model names are not hardcoded in code. Configure the chat and decision
model IDs explicitly via environment variables (`SUBQ_CHAT_MODEL` /
`SUBQ_SAVANT_MODEL` for SubQ chat, and the table above for decision models) or
register any provider/model slug via `KELPIE_PROFILES` and
`KELPIE_DECISION_PROFILES` (including `openrouter` and `custom` HTTPS System
One endpoints). Use `GET /sessions/models?discover=true` to list live model
IDs returned by the configured providers.

Omit the decision selection for local decisions. Check quotas and billing
for both chat and decision requests.

## Local ChatGPT sign-in

Check [OpenAI's token sharing requirements](https://developers.openai.com/siwc/token-sharing-open-source)
before deployment. Preview availability depends on the client, account and
workspace policy. Hosted or commercial distribution may require approval.
Use a single-user local host. Anyone authorized to run turns with this alias
can consume the connected account's allowance.

1. Set `KELPIE_CHATGPT_STORE` to an absolute, private directory outside
   the workspace without symlinks. Restrict access to the host user.
2. Generate 32 random bytes once and store their Base64 representation in
   a secret manager as `KELPIE_CHATGPT_KEY`. Keep this key separate from
   the checkpoint key and reuse it across launches.
3. From the repository root, run the following commands on the machine
   with your browser. Approve access in the browser during login.

```sh
dotnet run --project Host -- --chatgpt-login personal
dotnet run --project Host -- --chatgpt-models personal
```

Use the same account alias and an eligible model in the profile, then
start the host with the same environment. The host encrypts credentials
per alias and refreshes expiring tokens. To disconnect, run
`dotnet run --project Host -- --chatgpt-logout personal`.

## Validation scope

The check suite uses simulated HTTP streams for native Anthropic and
Gemini, subscription routing and ChatGPT OAuth, including refresh and
revocation. These checks cannot confirm a particular plan's eligibility.
Live SubQ checks use synthetic tasks and incur provider charges.
