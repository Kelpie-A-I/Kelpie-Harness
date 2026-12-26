# Autonomous control

The Harness provides Agent Browser, Agent Desktop, and Kelpie Sky. An
owner-authorized lease binds one registered target. It is temporary and
cannot switch to another desktop, browser page, VM, or agent's browser.
Automation works without Sky or a decision model. Agent Desktop and Sky are mutually exclusive modes of the same local desktop seat, not two actors on one lease. Sky is voice-led autonomous control; Agent Desktop is the conversation/tool-driven automation mode.

## Register trusted targets

Set `KELPIE_CONTROL_TARGETS` to an absolute configuration file outside any
writable workspace. The file is trusted operator configuration, not model
input. Use a private file and a stable owner ID for each project or agent.
Neither configuration nor opening a lease creates a browser or VM.

```json
[
  {
    "id": "code-browser",
    "owner": "project-one",
    "kind": "KelpieCodeBrowser",
    "browser": {
      "endpoint": "ws://127.0.0.1:9222/devtools/page/fixture",
      "targetId": "fixture",
      "visible": true
    },
    "allowActions": true,
    "actions": ["Activate", "Focus"]
  },
  {
    "id": "agent-browser",
    "owner": "agent-one",
    "kind": "KelpieAgentBrowser",
    "browser": {
      "endpoint": "ws://127.0.0.1:9322/devtools/page/agent-fixture",
      "targetId": "agent-fixture",
      "visible": true
    }
  },
  {
    "id": "agent-vm-desktop",
    "owner": "agent-one",
    "kind": "DedicatedVm",
    "desktop": {
      "executable": "/absolute/path/to/agent-desktop",
      "application": "Synthetic app",
      "windowId": "123",
      "processId": 456,
      "processInstance": "verified-generation"
    },
    "allowActions": true
  }
]
```

Agent Browser requires the embedder to attest the exact existing visible
page endpoint and target ID. The adapter validates that CDP page target
and committed top-level document. It does not launch a browser, select a
first tab, or fall back to a hidden page. Register a distinct surface for
each agent. An incompatible or unattached Photino/WebView engine is
unavailable; this module does not replace the embedder or implement its UI.
See the [browser adapter notes](../Runtime/Autonomous/Browser.md).

Agent Desktop executes inside the already authorized runtime hosting a
user window (`PersonalDesktop`) or the agent's dedicated VM (`DedicatedVm`).
The configured Vercel binary is invoked with fixed arguments, not a shell.
Accessibility observations and actions are pinned to the configured
application, window, process, and process generation. The CLI adapter
does not perform capture with the CLI. To opt into exact-window capture,
set both `allowScreenshot: true` and `desktop.captureLibrary` to the
absolute path of a trusted Vercel agent-desktop ABI 7 library that exposes
the generation-pinned capture entry point. No full-display fallback is
used. On macOS, Windows and Linux X11, approved desktop actions draw an
owner-specific virtual cursor by default. Set `showCursor: false` when
opening the lease to hide it. The cursor is visual only: it never moves
the OS pointer and does not confer control access. On native GNOME Wayland,
the same visual mode is enabled only when the trusted native CLI reports
a connected shell extension and positively acknowledges its renderer.
Other Wayland sessions and unavailable renderers keep semantic actions
without a cursor and never fall back to X11 or physical input. Exact-window
screenshots remain unavailable on Linux Wayland. See the
[desktop adapter notes](../Runtime/Autonomous/Desktop.md).

A desktop Host running in a VM works without Sky. A client can use the
same API through an already authorized paired connection to that VM.
One Host controls its local desktop seat, including all windows configured as PersonalDesktop or DedicatedVm. A Sky lease reserves the seat against every Agent Desktop lease and against another Sky lease, independent of target, owner, cursor visibility, or paused/manual state. Multiple Agent Desktop actors remain supported. SDK adapters representing genuinely separate seats may use a trusted DesktopSeat identity; native local DesktopAdapter targets cannot select another seat. Each separately paired physical computer or VM uses its own local Host. The Host remains loopback-only. VM provisioning, network pairing, and the
visible desktop/extension UI are separate. [Sky live voice](sky-voice.md)
documents the streaming Host API; the client owns mic capture, local VAD,
echo cancellation, and speaker playback.

## Authenticated API

Paths are below `/sessions/control`, with the existing bearer token.
The local Host is single-user. The token authorizes trusted clients,
not the execution model. A requested lease owner must match the target.

| Method | Path | Input or behavior |
| --- | --- | --- |
| GET | `/targets?owner=project-one` | Capabilities for that owner, without endpoints |
| POST | `/` | `{target,owner,consent:true,allowActions?,allowScreenshot?,sky?,minutes?,showCursor?}` opens a lease (default 15 minutes, max 60) |
| GET | `/{id}` | Current control status and expiration |
| POST | `/{id}/observe` | Current view ID and accessible elements for Browser or Agent Desktop |
| POST | `/{id}/propose` | `{view,elementId,verb,text?}` submits a Browser or Agent Desktop action for approval |
| POST | `/{id}/confirm` | `{id,approved}` consumes the exact one-shot non-voice proposal; active voice proposals require their originating voice channel |
| POST | `/{id}/signal` | `{signal:"Pause"\|"Takeover"\|"Resume"\|"Stop"}` changes control immediately |
| POST | `/{id}/screenshot` | `{consent:true}` requests one Browser or Agent Desktop PNG when allowed |
| POST | `/{id}/sky` | Compatibility endpoint: matching mode is idempotent, changing mode is rejected (409). Stop, then open a new lease with the desired `sky` flag. |
| GET | `/{id}/sky/maps` | Active Sky accessibility updates as NDJSON; ends on pause, takeover, or stop |
| GET | `/{id}/sky/voice` | Authenticated WebSocket for explicitly opted-in [full-duplex voice and spoken approvals](sky-voice.md) |
| POST | `/{id}/action-intent` | `{text,model?,decisionModel?,shareScreenshotWithModel?}` proposes one semantic action for Browser or Desktop; no Sky attachment required |
| POST | `/{id}/intent` | `{text,model?,decisionModel?,shareScreenshotWithModel?}` handles Sky transcriptions and immediate safety/control commands; non-signal external intents are rejected while a voice channel is attached |

Effects need explicit per-action approval, including if the workspace
conversation uses Full access. Approval binds an exact element and action
to the current view and target. If the scene changes, observe again.
A decision model never supplies consent or approval. The lease status reports immutable `mode` (`desktop`, `sky`, or `browser`). Opposite-mode requests receive a conflict without altering the existing lease. A stopped lease reserves its target and mode until admitted adapter operations and renderer retirement have drained; clients retry admission after teardown, not an input action.

Pause, takeover, and stop invalidate outstanding actions and interrupt
ongoing work without waiting for a model or adapter. They cannot undo an
OS or browser action already delivered. Resume starts a fresh view. Stop
is terminal; the owner must open a new lease to continue.

To give a regular Harness conversation access to Browser or Agent Desktop (never Sky), set `controlSession`
to the authorized lease ID in `POST /sessions/`. The project must equal
the lease owner. The coordinator can call `control_observe` or, if
allowed, `control_act`. The usual approval interaction carries the
exact action payload. Ask and Plan stay read-only. A fork, recovery,
or subagent does not inherit live control grants. Code Mode uses the
same broker and approvals. No API accepts model-supplied endpoints,
shell commands, or native selectors.

Browser, Desktop, and Sky use the same bounded intent resolver and lease
checks. Exact commands such as `clica em Exportar` and `preencha "Destino" com "arquivo.csv"`
can propose an action without calling a model. Other instructions can use the
selected chat model to propose one action from the observed map, ask the client
for clarification, or abstain. Large maps are narrowed by local label matching
when possible; ambiguous maps are not arbitrarily truncated. After inference,
the Harness re-observes the target before issuing a proposal, rejects concurrent
intent requests, and still requires the one-shot human confirmation above.

An optional `decisionModel` profile may disambiguate a bounded set of exact
matches when its model ID matches the target's `decisionProvider` and the
configured decision policy permits it. It receives only structural information
(such as role, focus and action), not labels, real identifiers, text, or images.
When the provider and policy support batching, a single request combines
the target choice and a separate structural ambiguity check. Incomplete,
uncertain or conflicting results fall back to the chat model; a
choice-only provider retains the single-question path. Responses identify the source and measured usage.
Decision models cannot respond to clarification requests or decide how to
handle adapter errors.

For a conversation's `control_observe`, trusted target configuration can opt
into advisory output screening with `screenObservations: true`. It uses the
conversation's LLM by default. To separately authorize a bounded observation
excerpt and task-purpose preview to be sent to a decision model, set the exact
model ID in `observationDecisionProvider`; the conversation must also select
that approved model. This is separate from the structural-only intent permission.
Screening does not change raw evidence, views, or permissions.

Sky watches accessibility changes only while attached and active. The client
can send `para`, `pausa`, `assumir`, or `continuar` as a complete transcript;
these commands never wait for a model. A client may explicitly request visual
context for one intent with `shareScreenshotWithModel: true`, a capture-enabled
lease, and the exact alias of an image-capable chat model. At most one
target-scoped PNG goes to that selected chat model, never to a decision model.
It supplements the accessibility map without enabling coordinates, targets
outside the map, or additional permissions. Neither Sky nor action intent
streams images or video to models. A VM does not require the Sky attachment
to plan or execute work.

## Checks

For a real Linux window, follow the [local review guide](autonomous-local-test.md).

Build with `dotnet build -m:1 -c Release -warnaserror`. The autonomous-control
simulation matrix runs within the portable checks used by CI, or independently:

```sh
dotnet run --no-build -c Release --project Checks -- --autonomous-sim
```

The matrix reports completed scenarios separately from portable assertions.
Seeded lease traces report the seed and operation if they fail. The authenticated
Host suites use the actual HTTP and WebSocket endpoints with local CDP, desktop,
LLM, decision, and voice fixtures. On a Unix host with port 5248 available:

```sh
python3 Checks/autonomous_host_matrix.py "$(command -v dotnet)" Host/bin/Release/net10.0/Host.dll
python3 Checks/autonomous_control_host.py "$(command -v dotnet)" Host/bin/Release/net10.0/Host.dll
python3 Checks/sky_voice_host.py "$(command -v dotnet)" Host/bin/Release/net10.0/Host.dll
```

These checks do not validate a GUI session, a physical device,
Photino engine compatibility, remote VM pairing, or a paid model.
