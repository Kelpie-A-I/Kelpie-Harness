# Agent Desktop transport

Kelpie's C# adapter invokes a trusted copy of Vercel
[agent-desktop](https://github.com/vercel-labs/agent-desktop/tree/433a9ca3624e44ebdd56827e9b5017fb19803a32)
as a native executable, without a shell or global tool daemon. The reviewed
upstream revision is licensed under
[Apache-2.0](https://github.com/vercel-labs/agent-desktop/blob/433a9ca3624e44ebdd56827e9b5017fb19803a32/LICENSE).
No upstream source is vendored. Install the native executable and its upstream
platform helpers separately. The adapter requires the version 2.7 JSON
envelope and the matching window/refmap contract. An incompatible response
is refused, not silently retried with a different target or command.

The trusted local runtime (the authorized personal desktop or the desktop
inside an authorized dedicated VM) binds an exact window. Configure an absolute
native executable path that the model and workspace cannot change, application
name, exact window ID, numeric process ID, and process generation
(`process_instance`), using the corresponding values from the operator's
authorized `agent-desktop list-windows --app <name>` inventory. The adapter does
not select the focused window, start applications, accept paths from the model,
or attach to an X11 or D-Bus network desktop. Run the adapter on the VM for a VM
target. A remote client must use the established authenticated connection to
that VM's runtime; this transport is not remote shell access.

Observations request the pinned window's interactive accessibility tree, check
the exact process identity in its inventory and saved ref entries, and omit
secure/password controls as well as control values and raw references. Titles
and labels remain untrusted content from the authorized window. The returned
map is bounded; controls without a usable accessible name are not exposed.
The adapter keeps a private ephemeral reference namespace for upstream
refmaps and removes it when disposed. Refmaps can contain private accessibility
data and must not be published. An abrupt host stop can leave that private
temporary directory until local cleanup. The adapter does not enable upstream
trace or screenshot artifacts.

Input is limited to semantic activate and set-value, plus semantic focus on
macOS, and only where the snapshot and stored ref advertise those actions.
A control needs native identity evidence. Immediately before dispatch the
adapter reads the exact window again, requires the selected control and state
to match its authorized observation, and uses only the new scoped reference. Fill accepts bounded,
single-line text and sends it over stdin rather than as a process argument.
The upstream CLI's default strict headless policy remains in force; the adapter
does not fall back to coordinates, keypresses, clipboard, focus-window, or
physical input. Some operating systems and applications refuse an action even
when the accessibility tree advertises it. A new observation is required after
any attempted dispatch. Cancellation stops the native invocation where
possible but cannot undo input already delivered to the OS.

Native platform prerequisites are [Windows UI Automation, macOS Accessibility
permission, or Linux AT-SPI in the active X11 or Wayland session](https://github.com/vercel-labs/agent-desktop/blob/433a9ca3624e44ebdd56827e9b5017fb19803a32/README.md#platform-support).
Operating-system, compositor, accessibility, and VM-permission capabilities
remain subject to deployment validation. The upstream CLI resolves a screenshot
window itself and cannot accept the application-supplied process generation
on that call, so the CLI screenshot route is not used. An operator can
explicitly install and configure the trusted 64-bit agent-desktop ABI 7
library outside the writable workspace to enable single-window capture via
[`ad_screenshot_window_exact`](https://github.com/vercel-labs/agent-desktop/blob/433a9ca3624e44ebdd56827e9b5017fb19803a32/crates/ffi/src/screenshot/capture.rs#L59)
and the supplied process generation. The library is loaded into the trusted
runtime process and is retained for that process's lifetime. Only a bounded
PNG is returned, and a stopped capture result is discarded. The native call
can finish after cancellation; no further capture is scheduled. Unsupported
window capture, permissions, or platform features return failure without
full-screen or cropped-display fallback. On Linux the adapter advertises capture
only for an X11 environment; explicit Wayland environments are omitted.

See upstream [CLI window scope](https://github.com/vercel-labs/agent-desktop/blob/433a9ca3624e44ebdd56827e9b5017fb19803a32/src/cli_args/mod.rs#L104)
and the
[reference ownership and resolution contract](https://github.com/vercel-labs/agent-desktop/blob/433a9ca3624e44ebdd56827e9b5017fb19803a32/apps/docs/content/docs/snapshots-and-refs.mdx).

## Virtual cursors

On Windows, macOS and local X11, an action-enabled lease defaults to a visible
cursor; its trusted client may opt out with `showCursor: false`. The adapter
starts a separate trace-free, multi-agent CLI session lazily on the first
approved action. Its cursor identity, label and color come from the configured
owner, not model output. The adapter rechecks the exact target and obtains the
action reference in that session; it still calls only headless semantic
commands. A pause, takeover, stop, expiry or Host shutdown retires the cursor
session; resume uses a fresh one. Separate authorized owners can see different
cursors, but visual profiles do not grant an additional lease or change
ownership. A missing overlay keeps the original semantic path, without a
physical-input fallback or replaying a dispatched action.


### Optional Kelpie renderer

The trusted Host can select a dedicated Kelpie renderer instead of the CLI cursor. See the [seat configuration, D-Bus requirements and local acceptance checklist](../../docs/desktop-overlays.md). Never turn on both renderers for an agent.

### Native Wayland with the legacy CLI renderer

AT-SPI observations and semantic actions use the same strict window, process
generation and permission checks as X11. A model cannot request physical or
portal input. Exact-window capture on Wayland is not enabled; a target with
capture configured can still open a semantic lease without capture.

GNOME Wayland cursor rendering requires the trusted native executable and
compatible shell extension behind the upstream
[GNOME positioning work](https://github.com/vercel-labs/agent-desktop/pull/946)
and [cursor renderer](https://github.com/vercel-labs/agent-desktop/pull/947).
These upstream changes are not required for semantic actions and are not bundled
or installed by Kelpie. The transport first requires `status` to report the
connected shell extension. In a temporary no-trace session, it then requires
the extension-backed `cursor-overlay enable` to acknowledge `rendered: true`
before configuring the per-agent cursor. It ends the probe session before
dispatching any action. When the extension is absent, refused, or unavailable,
the action remains headless and proceeds once without a cursor. No XWayland
renderer or physical pointer is used as a fallback. KDE and other compositors
without a compatible renderer remain semantic-only; the upstream
[Plasma work](https://github.com/vercel-labs/agent-desktop/pull/751) does not add
this cursor overlay.
