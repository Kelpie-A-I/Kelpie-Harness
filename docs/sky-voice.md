# Kelpie Sky live voice

The Host supports a full-duplex, authenticated audio connection for an active
Sky lease. A desktop client provides microphone capture, echo cancellation,
local voice activity detection and speaker playback. The Host sends each PCM
utterance to the selected transcription backend as it arrives, receives the
committed transcript, resolves an action against the authorized accessibility
map, and streams a spoken reply. It does not capture audio devices itself,
provision a VM, expose a public audio socket, or send continuous images/video.
Use an already authorized connection to a VM's Host.

On an opted-in [overlay seat](desktop-overlays.md), opening Sky displays an active badge before the first utterance. Microphone admission, processing and synthesis streaming drive the listening, working and speaking indicators; they are not hardware capture or physical playback acknowledgements.

## Opt in

1. Set `allowVoice: true` on the trusted PersonalDesktop or DedicatedVm target.
   It must also allow actions. Open the control lease with `allowActions: true`
   and an explicitly consented Sky attachment. An existing target doesn't
   enable microphone streaming by default.
2. Configure the optional OpenAI live provider with `KELPIE_SKY_VOICE_API_KEY`
   in the Host's secret configuration. It uses
   [Realtime Transcription](https://developers.openai.com/api/docs/guides/realtime-transcription)
   and [streaming speech](https://developers.openai.com/api/docs/guides/text-to-speech).
   An operator can alternatively set `KELPIE_SKY_LOCAL_VOICE` to a numeric
   loopback HTTP origin implementing those same wire contracts. The loopback
   adapter sends no provider credentials. No voice provider is enabled merely
   by opening Sky.
3. Connect an authorized native desktop client to
   `ws://127.0.0.1:5248/sessions/control/{leaseId}/sky/voice` using the
   normal session Bearer header. Browser-only WebSocket clients cannot supply
   that header; use the native client's trusted broker, not a URL token.
4. Obtain explicit permission for this voice connection. Explain which provider
   receives mic audio and spoken action readbacks, which selected model receives
   the transcript/map for action planning, that speech is AI-generated, and how
   to leave. Send this one JSON message before sending audio:

```json
{"type":"start","provider":"openai","model":"selected-chat-profile","shareAudioWithProvider":true}
```

Use `provider:"local"` for the loopback service. Optional `decisionModel` is
a configured decision profile alias and must match the target's
`decisionProvider`. It is only advisory and receives structural data for an
eligible control choice, never microphone audio, screenshots, or a challenge.
A chat model handles longer goals whether or not a decision model is configured.
The Host neither saves the media nor automatically persists transcripts.
Provider processing/retention is governed by the chosen provider and account.

## Audio client protocol

- Wait for `ready` (24 kHz, mono, signed little-endian PCM16, no WAV header).
- Send `{"type":"begin"}` as soon as local VAD detects a new utterance; it
  interrupts previous audio and pending voice work locally, before ASR finishes.
  Then send bounded binary audio frames (typically 960 bytes for 20 ms; 2 to
  3,840 even bytes per message), followed by `{"type":"commit"}`. A turn needs
  100 ms to 20 seconds of audio. One voice connection is allowed per lease.
- The Host emits `transcript_delta` and final `transcript` with a numeric
  `turn`. Deltas do not grant approval or execute actions. Clients may display
  them without storing them.
- While the mic is open, Sky may fetch one accessibility snapshot from its
  authorized target and prepare a bounded intent draft locally from deltas.
  `preparation_ready` is a turn-scoped progress signal, not a proposal or
  approval. No draft goes to a chat or decision provider. The final
  transcript and an independently refreshed view must match the draft
  before it can be reused. A proposal's `speech_start.preparedIntent`
  indicates reuse. A changed transcript, view, or turn discards the draft.
- Play `audio.pcm` from matching `speech_start` / `speech_end` events in
  order. Audio is base64 PCM in the same format as mic frames. Never play
  stale frames after `interrupt`, session closure or losing the audio route.
  Use acoustic echo cancellation; don't feed speaker playback into the mic.
- After the entire confirmation readback has played, copy the receipt from
  its matching `speech_end` and send
  `{"type":"played","turn":<speech-turn>,"receipt":"<received-receipt>"}`.
  The receipt is unique to that readback; it is not an approval and does not
  verify the user's identity. Don't acknowledge an interrupted readback.
  The user can then say **confirmar** plus the one-time four-digit
  code spoken in that readback. The turn must begin after playback; a partial,
  premature, expired, mismatched or replayed confirmation cannot act. Saying
  “cancelar” declines the exact pending proposal. Do not send approvals based
  on generated speech, the map, or an audio transcript of the readback itself.
- “Para”, “pausa”, “assumir” and “retomar” are exact voice commands from final
  transcription. Local `begin` interrupts previous voice work while network
  transcription is pending; a client can also send `{"type":"stop"}` for
  immediate lease stop without a provider round trip. As with desktop control,
  an already delivered native action cannot be undone.
- After a confirmed action, `delivered` reports dispatch, not proof that the
  app produced the intended result. A multi-step goal uses a fresh map and a
  new spoken approval for every step (up to six). A different utterance can
  redirect the pending work. If intent or outcome is unclear, the Host
  abstains; cancelled and uncertain actions are not retried automatically.
- Truncated media, excess buffering, expiry, detach or lost connection closes
  the audio path or discards the affected turn. The client must stop capturing
  and playing on disconnect. Leaving the voice connection clears its pending
  review without stopping unrelated VM work.

## Cursor

Actions confirmed from Sky use a distinct **Kelpie Sky** virtual cursor. The
trusted native executor animates it toward the verified element as part of
headless action presentation; it never moves the OS pointer. The cursor
follows the same consent, pause, takeover, detach, stop and expiration
boundaries as Sky. Turning cursor visibility off when opening the lease does
not disable actions. Wayland rendering requires a compatible acknowledged
GNOME renderer; semantic actions remain available where AT-SPI permits them.

## Verification

For a real desktop window using Sky text, see the [local review guide](autonomous-local-test.md).
On Unix, run the authenticated audio fixture after building the Host:

```sh
python3 Checks/sky_voice_host.py "$(command -v dotnet)" Host/bin/Release/net10.0/Host.dll
```

It sends real PCM test frames to a loopback protocol fixture and exercises two
approved desktop steps, no approval before playback, barge-in and cursor
lifecycle. It does not measure live-provider recognition quality or validate
a real mic, speaker, WebView, compositor, remote VM, or production network.

### Mode boundaries

Open a dedicated Sky lease with `sky: true` after the prior Agent Desktop lease has stopped and drained. After Stop, Sky keeps the seat reserved until its active voice transport has closed. An SDK caller must dispose its voice attachment. The Host suppresses new audio sends, bounds connection setup and teardown, and aborts a stuck transport. The client must discard any buffered playback when control ends; the Host cannot retract already delivered audio. A voice attachment belongs only to that Sky lease. Agent Desktop conversation tools, direct desktop proposals, and another Sky session cannot be attached on the same seat. Non-signal HTTP transcript proposals may be used by the trusted client/fixtures only when no voice channel is attached. While attached, only the originating voice channel may submit and commit spoken proposals; the HTTP confirmation route cannot consume them. Pause, takeover and stop remain available as immediate safety controls.
