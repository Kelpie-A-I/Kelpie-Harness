# Desktop overlay presentation

Sky should be recognizable before it performs its first action. Its badge shows active, listening, working, speaking or paused. A pointer is separate: it needs an approved window and a freshly identified element. For Agent Desktop, each active target has a separate renderer lease; its state follows planning, checking the bound window, approved work and waiting. Two agents can display different pointers at once without moving the operating system pointer. The renderer owns movement interpolation, reduced motion, contrast and scaling; the Harness does not transmit animation frames.

## Enable on a local seat

In the trusted, out-of-workspace target configuration, add the following inside each `desktop` object on this seat:

```json
"overlay": { "backend": "gnome" }
```

Authenticate to the Host as usual and open the explicitly authorized control lease. `showCursor: false` suppresses both the cursor and badge. Opening Sky, including a read-only session, can show its badge. An Agent Desktop overlay opens on the first approved action, not just because an agent observed a window or proposed a change. An operator may attach multiple distinct target windows; this does not grant two owners access to the same control target.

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

The renderer makes the final in-frame check. Reuse an unchanged pin only when mapping confirms it is still valid; this preserves animation between consecutive targets instead of teleporting on every action. A pause clears old pointer evidence even if a rapid resume supersedes its visual update. Position evidence is short lived and is never resurrected by a quiet-session heartbeat. Speaking indicates audio was being streamed to the client, not that its speakers physically played it.

## Portable appearance and native backends

All companion renderers must implement visual profile `kelpie-overlay-v1` from the distributed visual package: the Sky mark and state badge, individual numbered/color-coded agent pointers, logical tip hotspot, 115 ms ease-out movement and reduced-motion behavior. Do not embed a separately licensed package into the public Harness. A theme/profile handshake detects protocol mismatch; it is not a screenshot comparison.

| Seat | Implemented in this change | Requires separate acceptance |
| --- | --- | --- |
| GNOME Wayland | Local persistent GIO bridge, badge, map-aware approved cursor, independent agent leases | Compatible installed Shell renderer and focused AT-SPI application; compare real pixels and animation |
| Windows, macOS, Linux X11 | Shared controller and pinned local companion transport; existing native CLI behavior remains available without selection | Production click-through native renderers, accessible geometry mapping and visual parity for each DPI/display configuration |
| Other Wayland compositors | No GNOME injection or fabricated geometry | A compositor-specific trusted renderer and verified local coordinates |
| Dedicated VM | Same local contract on the authorized target seat, never host-desktop projection | A paired VM running a compatible native renderer; validate remotely visible result |

For a separately packaged native renderer, configure `"overlay": { "backend": "companion", "executable": "/trusted/absolute/path", "sha256": "64 hex digits" }`. Use the appropriate platform's absolute path. This opt-in starts the authenticated operator's configured executable (never an executable named by a model) with `--kelpie-overlay-stdio-v1`, a reduced environment and private pipes on that seat. The digest is checked on every launch. As with the native desktop tool, files and parent directories must not be writable by untrusted principals. The OS user remains the trust boundary. No production non-GNOME renderer executable is bundled.

The local wire uses one bounded JSON array per line, sequential replies, and a two-second maximum per transport request. No shell, general command method, remote endpoint or model-supplied visual text. Negative replies return a bounded error; unknown leases can reopen only for a still-authorized session. Handles are opaque. The v1 contract is:

| Request (after method name) | Success reply after `"ok"` |
| --- | --- |
| `hello` | `1, "kelpie-overlay-v1"` |
| `open, session, actor, sky/desktop` | lease |
| `bind, lease, pid, exactTitle` | pin or empty string |
| `map, lease, pin, pid, exactWindowId` | source width, source height, integer dx, integer dy; or no fields |
| `update, lease, seq, state, pinOrEmpty, frameX, frameY` | `cursor`, `indicator` or `throttled` |
| `close, lease` | no fields |

`GET /sessions/control/{id}` includes a bounded, deduplicated journal of the last 48 visual transitions and coarse outcomes. A task tool action emits one child `overlay_presentation` with monotonic timing; an unavailable indicator does not double-count or fail the semantic action. Standalone HTTP/voice lifecycle has no fabricated model task. No raw window title, coordinate, user text, audio, lease/pin handle or individual animation frame is logged in the timeline.

## Local acceptance

1. Build and run the focused and regression batteries: `dotnet build -m:1 -c Release -warnaserror`, `dotnet run --no-build -c Release --project Checks -- --overlays`, `--portable`, and `--offline-bench`. Focused tests require no network or real desktop.
2. On a Linux worker with port 5248 free, run `python3 -B Checks/overlay_host.py "$(command -v dotnet)" Host/bin/Release/net10.0/Host.dll`. This exercises the real HTTP Host and independently pinned stdio companion fixture. Add `--bus` on a worker that permits private Unix sockets, with system Python, PyGObject and dbus-daemon available, to exercise the actual embedded GNOME bridge against synthetic Shell and AT-SPI objects on an isolated bus. Neither check installs an extension or proves visible pixels.
3. For a real GNOME seat, use an isolated test user or disposable compositor, trusted native desktop CLI, compatible installed renderer and a non-sensitive GTK app. Run `python3 -B Checks/desktop_control_local.py --agent-desktop /absolute/trusted/agent-desktop --app APP --sky --gnome-overlay --expect-mapped-cursor`. Only select a reversible test button and type `approve` when its action is expected. Verify the badge precedes the first action, a single cursor reaches the exact button without moving the physical mouse, and stop removes it. Run the same fixture without `--sky` for a Desktop agent. Repeat without permission, with `--hide-cursor`, while paused, and after focus/resize/monitor changes. Older v1 renderers legitimately give an indicator only; do not claim pointer success.
4. Open two different authorized test windows for separate Desktop owners; confirm distinct simultaneous pointers. Exercise Sky microphone input, processing, synthesis, pause and stop; verify labels, contrast, reduced motion, fractional DPI, monitor edges, manual takeover and recovery. A protocol acknowledgment is not equivalent to a visual inspection. Check native Windows/macOS/X11 and paired VM separately before promising identical appearance.
