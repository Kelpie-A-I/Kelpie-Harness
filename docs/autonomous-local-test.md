# Test autonomous control locally

The Harness can test a real desktop window on Linux without calling a chat, decision,
or speech provider. The test runner attaches an exact window in your own graphical
session. It shows each action and requires your confirmation before delivering it.

## Build the PR and run the fixtures

From an existing clone, make a separate checkout without changing your current branch:

```sh
git fetch origin feature/autonomous-control
git worktree add --detach ../Kelpie-Harness-review FETCH_HEAD
cd ../Kelpie-Harness-review
git rev-parse --short HEAD
dotnet --version                         # .NET SDK 10.0.x
dotnet build -m:1 -c Release -warnaserror
dotnet run --no-build -c Release --project Checks -- --portable
python3 Checks/autonomous_host_matrix.py "$(command -v dotnet)" Host/bin/Release/net10.0/Host.dll
python3 Checks/autonomous_control_host.py "$(command -v dotnet)" Host/bin/Release/net10.0/Host.dll
python3 Checks/sky_voice_host.py "$(command -v dotnet)" Host/bin/Release/net10.0/Host.dll
```

Run the three Python scripts separately; they use the same loopback port (5248).
They run the real HTTP/WebSocket Host with isolated fixture peers, not a live GUI,
CDP embedder, compositor, microphone, or VM. They do not need credentials.

## Install or locate the native desktop executable

Download the native archive for your architecture from the upstream
[Agent Desktop v1.4.1 release](https://github.com/vercel-labs/agent-desktop/releases/tag/v1.4.1).
The Linux release CLI reports `version: "2.7"` in its JSON protocol and `1.4.1`
in `data.version`. The native binary and its Linux helper should remain together
in a private location outside the Harness or any model-writable workspace. Use the
binary itself, not an npm shim or a symlink. For x86_64 or ARM64 on Linux:

```sh
install_dir=$(mktemp -d "$HOME/.kelpie-agent-desktop-1.4.1.XXXXXX")
asset="agent-desktop-v1.4.1-$(uname -m)-unknown-linux-gnu.tar.gz"
release=https://github.com/vercel-labs/agent-desktop/releases/download/v1.4.1
(cd "$install_dir" &&
  curl -fLO "$release/$asset" && curl -fLO "$release/checksums.txt" &&
  sha256sum --ignore-missing --check checksums.txt && tar -xzf "$asset")
native=$(find "$install_dir" -type f -name agent-desktop -print -quit)
"$native" version
"$native" status
```

Use a terminal opened in the same graphical desktop session, as your normal user,
with your distro's AT-SPI accessibility service installed and available. Do not
run it as root, through SSH, or by granting global pointer or RemoteDesktop access.
See the [upstream Linux prerequisites](https://github.com/vercel-labs/agent-desktop/blob/main/apps/docs/content/docs/platforms/linux.mdx).

## Try a real, harmless window

Open a disposable app with a visible button, such as a calculator. Use
`"$native" list-apps` or its `list-windows --app` output to find the exact
`app_name`. Substitute that value below:

```sh
python3 Checks/desktop_control_local.py --agent-desktop "$native" --app 'gnome-calculator'
python3 Checks/desktop_control_local.py --agent-desktop "$native" --app 'gnome-calculator' --sky
```

For each run, select the exact window and type `attach`. Pick a harmless button.
The runner opens a five-minute `PersonalDesktop` lease for that app, window, PID
and process generation, permits only `Activate`, verifies that Pause rejects a
stale review, and resumes with a fresh review. At the last prompt, Enter declines
and `approve` delivers the one selected action. Verify the outcome in the actual
window, not just the runner's dispatch result. The runner also rejects replay and
stops the lease on exit. It uses a private loopback Host, disables incoming model
and provider configuration, and never captures the screen or opens a microphone.
`--sky` uses a literal Sky text command and the distinct Sky cursor identity when
rendering is available. It needs a uniquely named button.

On Wayland, a successful semantic action without a visible cursor is expected
with the stock release. Native GNOME cursor rendering additionally requires a
trusted compatible CLI and the connected, acknowledged GNOME Shell extension
from the upstream [positioning](https://github.com/vercel-labs/agent-desktop/pull/946)
and [renderer](https://github.com/vercel-labs/agent-desktop/pull/947) work.
These are not bundled by Kelpie. Without that verified capability, expect no
overlay and no physical pointer movement. KDE/other compositors remain semantic
only unless a compatible renderer is available. The runner supports
`--hide-cursor` to check the explicit opt-out. Wayland exact-window screenshot
capture is not available.

Live voice still requires a native microphone/playback client implementing the
[Sky voice protocol](sky-voice.md), an explicitly selected voice provider and chat
profile, and the user's consent. The test runner does not validate live audio.
Agent Browser also needs the actual visible page's CDP endpoint from an authorized
embedder. No fallback browser or remote VM is created by these checks.

For the dedicated Sky badge, animated cursor and concurrent Desktop cursors, use the [local overlay acceptance guide](desktop-overlays.md#local-acceptance).
