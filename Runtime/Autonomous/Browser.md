# Agent Browser transport

The trusted Kelpie embedder supplies a page-scoped Chrome DevTools Protocol
(CDP) WebSocket for the actual existing surface and its exact target ID. The
adapter does not discover pages, attach to a browser-level endpoint, launch a
browser, follow WebSocket redirects, or choose another tab. It only accepts
numeric loopback WebSocket endpoints ending in /devtools/page/<target-id>.
Kelpie Code must attest that the page belongs to its visible embedder; a Kelpie
agent must supply its own distinct target. A generic CDP socket cannot prove
which native UI embeds it. A dedicated VM needs a trusted host-local attachment
or a trusted bridge with equivalent binding, not a remote URL input from a model.

The adapter follows Vercel agent-browser's observation, accessibility reference,
action, re-observation loop. It adapts the relevant CDP contract in C# without
shipping the upstream Rust binary or invoking its browser-launching daemon. See
[Vercel's pinned README](https://github.com/vercel-labs/agent-browser/blob/4afc37cda839e2b6c6811c8967cfea98e8193492/README.md),
[snapshot implementation](https://github.com/vercel-labs/agent-browser/blob/4afc37cda839e2b6c6811c8967cfea98e8193492/cli/src/native/snapshot.rs),
[CDP contract](https://github.com/vercel-labs/agent-browser/blob/4afc37cda839e2b6c6811c8967cfea98e8193492/cli/cdp-protocol/browser_protocol.json),
and [Apache-2.0 license](https://github.com/vercel-labs/agent-browser/blob/4afc37cda839e2b6c6811c8967cfea98e8193492/LICENSE).
The launcher and target discovery are deliberately replaced: upstream's
[discovery path](https://github.com/vercel-labs/agent-browser/blob/4afc37cda839e2b6c6811c8967cfea98e8193492/cli/src/native/cdp/discovery.rs)
can choose a first page, which is not an authorization boundary.

Browser observations exclude field values and cross-frame refs. They expose
bounded role/name/action data from the top-level HTTP(S) document. Opaque
references follow actual backend elements, not their positions in a snapshot,
and are retired when the committed document changes. Actions need the latest revision: the adapter re-observes the exact backend node and
committed document before activation, focus, or plain-text fill. Input uses a
fixed isolated-world function, never model-supplied JavaScript, a selector,
coordinates, a raw CDP command, an operating-system input channel, or clipboard.
File/password/hidden inputs, frame traversal, and browser-internal documents are
out of scope, as are browser launches, tab switches, navigation commands, raw
JS, privileged shortcuts, and continuous video. Some accessibility roles and
viewports cannot be actuated, even if their labels are visible. If enabled for a
specific attachment, capture returns a bounded point-in-time viewport PNG only.
A changed or unsupported surface fails closed.

When `showCursor` is enabled (the default on action leases), the adapter also
renders a visual-only virtual pointer, owner badge, highlight, and click ripple
inside a closed Shadow DOM overlay (`aria-hidden="true"`, `pointer-events: none`)
via the same isolated world — scrolling only the approved backend node into
view if off-screen, never moving the physical pointer, never exposing arbitrary
JS, and retiring on Pause, Takeover, Stop, or expiry. Pass `showCursor: false`
to disable it.

No deployed Photino/WebView engine is asserted compatible. WebView2 and
other embedders must provide and verify the actual bound page transport; WKWebView
and WebKitGTK do not become CDP-compatible through this adapter. An environment
without an approved transport reports unavailable rather than creating another
browser.
