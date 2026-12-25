# Desktop overlay presentation

Sky should be recognizable before it performs its first action. Its badge shows active, listening, working, speaking or paused. A pointer is separate: it needs an approved window and a freshly identified element. For Agent Desktop, each attached conversation that performs an approved action can obtain a separate renderer lease on the authorized target; its state follows planning, checking the bound window, approved work and waiting. Two agents can display different pointers at once without moving the operating system pointer. The renderer owns movement interpolation, reduced motion, contrast and scaling; the Harness does not transmit animation frames.

## Enable on a local seat

In the trusted, out-of-workspace target configuration, add the following inside each `desktop` object on this seat:

```json
"overlay": { "backend": "gnome" }
```

Authenticate to the Host as usual and open the explicitly authorized control lease. `showCursor: false` suppresses both the cursor and badge. Opening Sky, including a read-only session, can show its badge. An Agent Desktop overlay opens on the first approved action, not just because an agent observed a window or proposed a change. An operator may attach multiple distinct target windows. To use more than one agent on the same surface, attach multiple main conversations belonging to its authorized owner to one live control lease through the existing Host API. The authenticated Host generates an opaque per-conversation actor identity; neither tool arguments nor model output can name it. The global view, review and input serialization remain shared. Every action still requires its own confirmation, and a different actor must observe again after a surface mutation. Built-in child sessions retain their existing exclusion from control grants. A lease can present six additional conversation actors plus its direct actor and Sky, subject to renderer-wide capacity. Pausing, taking over or ending the lease retires all its actors. At capacity an approved semantic action can continue without an invented pointer.

The GNOME path requires a local GNOME Wayland session, distro Python 3.10+ with GIO introspection, the session and accessibility buses and the separately installed, operator-approved Shell renderer. Use the adapter inside the VM for a VM target. Never route its display bus to another machine. All desktop targets in one Host must select the same renderer or all leave the field unset. Without selection, the existing native CLI cursor path is unchanged. After selection, a missing package, renderer failure or visual timeout does not enable a second cursor or cause an input retry.

Install from a local, owner-approved package, not a URL. Obtain the expected SHA-256 independently of the archive. After publishing/building the Host, use:

```sh
dotnet Host.dll --overlay-verify /absolute/path/overlay.shell-extension.zip TRUSTED_SHA256
dotnet Host.dll --overlay-install /absolute/path/overlay.shell-extension.zip TRUSTED_SHA256 --accept-user-install
```

Verify checks the digest, extension identity, zip entry types, paths and size bounds. Install uses a private copy of those same verified bytes and the system's fixed per-user GNOME tool. It does not download a package, call sudo, force a replacement or logout, override version checks, or alter GNOME policy. A new user installation can require a later login for discovery. "Installed" or "activation requested" is **not** a visual success. The live protocol must answer. Removal/opt-out is respected; the runtime does not reinstall it. This repository ships neither a private package nor a production signing/distribution service.

## Local protocol and coordinates

One local stdio channel is shared by all targets; the GNOME bridge acquires `io.github.KelpieAI.Harness` once on a persistent Unix session bus and pins the unique shell owner. It does not subscribe to unrelated activity, list Shell windows, read pixels, emit input, or forward arbitrary D-Bus methods. Each control session/role uses fresh opaque identities; each accepted visual frame uses an increasing sequence. Quiet sessions send a one-second keepalive. Switching focus/geometry or locking the session invalidates the renderer's proof. Stop, expiry, detach, takeover and Host disposal retire their visual scopes. A crashed Host loses its sender and cannot leave a valid long-lived cursor. A lost visual result is never a receipt for input.

For each approved action the native adapter independently rechecks the authorized application, exact window ID, PID/process generation, reference and live semantic control. Only a fresh, bounded `bounds_space: window` record belonging to that window is eligible. Truncated, duplicate or changed titles are not identity evidence; screen coordinates are not treated as window coordinates. The GNOME bridge obtains the logical window dimensions from AT-SPI `GetExtents(WINDOW)` on the exact stored object of the verified process. It asks the renderer's optional v1 `MapWindow(lease, pin, width, height) → (mapped, dx, dy)` for the translation into the focused frame; the C# host adds that offset to the element center. An unknown coordinate space, nonzero/unproven source origin, missing method, hidden window, ambiguous title, mismatch or stale pin produces only a badge. No guessed centers, coordinate clamping, XWayland fallback or screenshot inference. A missing screen position does not make an otherwise authorized semantic action fail.

The renderer makes the final in-frame check. With legacy v1, reuse an unchanged pin only when mapping confirms it is still valid; this preserves animation between consecutive targets instead of teleporting on every action. A pause clears old pointer evidence even if a rapid resume supersedes its visual update. Position evidence is short lived and is never resurrected by a quiet-session heartbeat. Speaking indicates audio was being streamed to the client, not that its speakers physically played it.

## Portable appearance and native backends

Legacy companion renderers implement visual profile `kelpie-overlay-v1` from the distributed visual package: the Sky mark and state badge, individual numbered/color-coded agent pointers, logical tip hotspot, 115 ms ease-out movement and reduced-motion behavior. Do not embed a separately licensed package into the public Harness. A theme/profile handshake detects protocol mismatch; it is not a screenshot comparison.

| Seat | Implemented in this change | Requires separate acceptance |
| --- | --- | --- |
| GNOME Wayland | Local persistent GIO bridge, badge, map-aware approved cursor, independent agent leases | Compatible installed Shell renderer and focused AT-SPI application; compare real pixels and animation |
| Linux X11 | Shared controller and immutable local companion transport; existing native CLI behavior remains available without selection | Production click-through renderer, accessible geometry and visual parity at each DPI |
| Windows, macOS | Shared controller and protocol; selected companions fail closed until a verified launch is implemented | Protected executable launch, production click-through native renderers, verified conversion of screen-relative accessibility bounds and visual parity for each DPI/display configuration |
| Other Wayland compositors | No GNOME injection or fabricated geometry | A compositor-specific trusted renderer and verified local coordinates |
| Dedicated VM | Same local contract on the authorized target seat, never host-desktop projection | A paired VM running a compatible native renderer; validate remotely visible result |

For a separately packaged native renderer, configure `"overlay": { "backend": "companion", "executable": "/trusted/absolute/path", "sha256": "64 hex digits" }`. Use the appropriate platform's absolute path. This opt-in starts the authenticated operator's configured executable (never an executable named by a model) with `--kelpie-overlay-stdio-v1`, a reduced environment and private pipes on that seat. Linux opens only a regular file (without following a final symlink), copies at most 160 MiB into a new anonymous executable memory file, seals it against writes and resizing before hashing, and starts exactly the sealed image via its still-open descriptor. Renaming the original artifact or any containing directory cannot change what is launched after verification. The image is close-on-exec and retained by the Host until teardown. The working directory is the filesystem root, not the artifact's directory. Do not use package-relative dependencies or untrusted interpreter/library search paths; interpreters, system loaders and separately verified assets remain operator-trusted. The kernel must support executed sealed memory files, procfs descriptor access and the required file-type check; otherwise launch fails closed. Windows and macOS do not yet have an equivalent verified launch and intentionally do not execute a configured companion. The OS user remains the trust boundary. No production non-GNOME renderer executable is bundled.

The local wire uses one bounded JSON array per line, sequential replies, and a two-second maximum per transport exchange including initial negotiation. Once a request has been sent, a local caller cancellation cannot abandon its reply mid-stream: the independent bounded drain finishes exactly that exchange, then the retired/superseded actor ignores the result and clears its own visual proof. Only a transport fault, timeout or failed framing retires the shared bridge. No shell, general command method, remote endpoint or model-supplied visual text. Negative replies return a bounded error; unknown leases can reopen only for a still-authorized session. Handles are opaque. The v1 contract is:

| Request (after method name) | Success reply after `"ok"` |
| --- | --- |
| `hello` | `1, "kelpie-overlay-v1"` |
| `open, session, actor, sky/desktop` | lease |
| `bind, lease, pid, exactTitle` | pin or empty string |
| `map, lease, pin, pid, exactWindowId` | source width, source height, integer dx, integer dy; or no fields |
| `update, lease, seq, state, pinOrEmpty, frameX, frameY` | `cursor`, `indicator` or `throttled` |
| `close, lease` | no fields |

### Optional motion protocol v2

The GNOME bridge keeps the same D-Bus path and interface and pins the same unique Shell owner. `Version() = 1` is unchanged. An absent `MotionVersion` method selects v1; a supported `MotionVersion() = 2` selects `Open(2, …)` and a successful stdio `open` reply of `["ok", lease, 2]`. A refusal, disconnect or malformed response is not an invitation to downgrade or replay input. v1 remains badge/short-lived pin presentation, not an arrival or delivered-click guarantee. A companion may opt in using the same v2 open reply without changing its v1 startup handshake.

For a motion lease, `Motion(s lease, u seq, s state, s phase, s pin, d x, d y, d width, d height, u aimSeq) → (s presentation, s reason)` replaces Update. Stdio uses the same argument order after `"motion"`. Sequence numbers are increasing per lease, including heartbeats.

| Phase | Evidence sent | Positive result |
| --- | --- | --- |
| `aim` | New Bind for this action and exact AT-SPI/Shell mapping; logical center and verified element width/height; aimSeq=0 | `cursor,arrived` after transition and final renderer revalidation |
| `hold` | No pin, coordinates, dimensions or aim sequence | `cursor,held` only while the renderer still proves the anchored window is focused, visible and geometrically unchanged |
| `delivered` | Only the sequence of the last accepted aim on this lease | `cursor,pulsed` after a native click delivery receipt, at most once |
| `clear` | No target data | `indicator,cleared` |

Non-aim phases send an empty pin and zero geometry. Missing geometry never generates a guessed location. A hold is passive, not a cursor target or an authorization. Losing focus, resizing, locking, pause, takeover, expiry or disconnect invalidates visual proof; resuming or refocusing alone cannot restore it. The renderer owns the retained anchor, animation and optional target outline. No client sends fake preparatory movements or simulated clicks.

The bridge allows 750 ms for a D-Bus aim and 350 ms for other calls. If there is no visual confirmation, the semantic adapter can still deliver the independently approved action once, after repeating its own exact-window and reference checks. User cancellation, retirement or a changed semantic target stops delivery. Visual failures never retry input. Stdio drains a sent motion aim within an independent 850 ms framing deadline. The ripple acknowledges **delivery of the click**, not the application's response. Agent Desktop v1.4.1 reports this separately in its 2.7 envelope: only a successful click whose action is `click`, disposition is `delivered_verified` or `delivered_unverified`, and retry is `unsafe` can pulse. An absent/negative/uncertain disposition, unknown or lost reply, fill or focus never pulses.

`GET /sessions/control/{id}` includes a bounded, deduplicated journal of the last 48 visual transitions including non-secret lease-local actor ordinals and coarse outcomes. Fixed stage/reason labels distinguish missing source bounds, an unproven window match, bind/map refusal, interrupted arrival and unconfirmed delivery. A task span may include only bounded stage:reason categories; heartbeats and confirmed click effects belong to the journal, not extra task actions. A task tool action emits one child `overlay_presentation` with monotonic timing; an unavailable indicator does not double-count or fail the semantic action. Standalone HTTP/voice lifecycle has no fabricated model task. No raw window title, coordinate, user text, audio, lease/pin handle or individual animation frame is logged in the timeline.

## Local acceptance

1. Build and run the focused and regression batteries: `dotnet build -m:1 -c Release -warnaserror`, `dotnet run --no-build -c Release --project Checks -- --overlays`, `--portable`, and `--offline-bench`. Focused tests require no network or real desktop.
2. On a Linux worker with port 5248 free, run `python3 -B Checks/overlay_host.py "$(command -v dotnet)" Host/bin/Release/net10.0/Host.dll`. This exercises the real HTTP Host and independently pinned stdio companion fixture. Add `--bus` on a worker that permits private Unix sockets, with system Python, PyGObject and dbus-daemon available, to exercise the actual embedded GNOME bridge against synthetic Shell and AT-SPI objects on an isolated bus. Use `--motion` to additionally verify v2 ordering through GIO: arrival, one input, one pulse, then passive hold, and no pulse with a refused map. None of these synthetic services installs an extension or proves visible pixels.
3. For a real GNOME seat, use an isolated test user or disposable compositor, trusted native desktop CLI, compatible installed renderer and a non-sensitive GTK app. Run `python3 -B Checks/desktop_control_local.py --agent-desktop /absolute/trusted/agent-desktop --app APP --sky --gnome-overlay --expect-mapped-cursor`. Only select a reversible test button and type `approve` when its action is expected. Verify the badge precedes the first action, a single cursor reaches the exact button without moving the physical mouse, and stop removes it. Run the same fixture without `--sky` for a Desktop agent. Repeat without permission, with `--hide-cursor`, while paused, and after focus/resize/monitor changes. Older v1 renderers legitimately give an indicator only; do not claim pointer success.
4. Open two approved main conversations on one control lease in the same focused window; authorize separate fresh actions, then confirm distinct simultaneous pointers, still visible after multiple v2 heartbeats without new input. v1 is limited to its short freshness interval. A second unauthorized owner and a replayed view must be rejected. Switch focus or resize and confirm all affected markers are invalidated rather than shown over an unrelated window. Declining the action in the strict manual fixture is an explicit incomplete visual test, not a pass. Repeat on two different authorized test windows to verify focus-scoped indicators. Exercise Sky microphone input, processing, synthesis, pause and stop; verify labels, contrast, reduced motion, fractional DPI, monitor edges, manual takeover and recovery. A protocol acknowledgment is not equivalent to a visual inspection. Check native Windows/macOS/X11 and paired VM separately before promising identical appearance.
