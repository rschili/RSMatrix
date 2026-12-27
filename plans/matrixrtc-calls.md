# Could RSMatrix support calls?

**Parked.** The [roadmap](roadmap.md) keeps Desktop focused on text chat. This is an exploration of what it would take to offer voice, video and screen sharing without forcing users to install a media stack. I’d only pursue it if screen sharing works well enough to use for work.

## What joining a call could look like

I have a separate app in mind which opens the calls while the main desktop app orchestrates them.
That way we can keep the desktop app lean and focused on text chat, while the separate call app handles the media stack.

Alice starts a call in an existing room. Bob sees who’s in the call and chooses whether to join. His call opens in a separate window so he can keep the chat on one screen and watch Alice’s shared screen on another. Everyone else can keep chatting without connecting to the call.

The same approach could work for a private group or a dedicated meeting room. A meeting link could lead to a room where participants knock and wait to be admitted. Calendar scheduling is a separate problem.

## MatrixRTC

Legacy Matrix VoIP (`m.call.*`) focuses on one-to-one calls. MatrixRTC gives us a way to represent group calls in rooms. [Matrix v1.20](https://spec.matrix.org/v1.20/client-server-api/#matrixrtc) defines the core framework. An `m.rtc.slot` state event defines an application in a room. Participants send [sticky](https://spec.matrix.org/v1.20/client-server-api/#sticky-events) `m.rtc.member` events so membership stays visible across gaps in sync.

To handle disconnects, a client should schedule a [delayed](https://spec.matrix.org/v1.20/client-server-api/#delayed-events) leave event after joining and restart its timer periodically. If the client disconnects, the homeserver sends the leave when the timer runs out. The spec suggests 15–30 seconds. Check `m.delayed_events` for server limits; if absent, delayed events are unavailable.

Questions to revisit:

- **Participation:** how should we handle disconnects on servers without delayed events?
- **Transport:** what does `GET /rtc/transports` advertise? Can participants on different homeservers join the same LiveKit call? What does a self-hosted server need to provide?
- **Encryption:** how do we protect media frames end to end and handle `m.rtc.encryption_key` updates as participants join and leave? Room encryption alone doesn’t protect the media stream.
- **Ringing:** when should joining be silent, and when should specific people get a notification?

Starting points for the protocol work: MSC4143 (framework), MSC4196 (calling), MSC4195 (LiveKit) and MSC4075 (ringing). Check their status when revisiting this plan.

## Proposed split

- **SDK:** handle Matrix signaling, call membership, transport discovery, ringing and key distribution.
- **Desktop:** show active calls and participants, handle incoming calls and launch a call window. Keep the Matrix login and device in Desktop.
- **Optional companion:** handle the microphone, camera, screen capture, playback and media encryption. Give it just the connection details and key updates needed for the call. It reports mute, camera, screen sharing and hangup state back to Desktop.

Keeping media in a separate process avoids adding WebRTC dependencies to the chat app. We’d need to design how the two processes authenticate each other and exchange sensitive data. An external Element Call link might also work as a fallback, but the browser would manage its own login.

## How to build the call window

| Option | Advantage | What to check |
| --- | --- | --- |
| Native companion using the Rust LiveKit SDK or Avalonia with `livekit-ffi` | Native window and controls without bundling a browser | Audio devices, echo cancellation, video rendering, screen capture, packaging and OS permissions across updates. |
| Companion bundling Chromium and `livekit-client` | A consistent WebRTC runtime with standard media APIs | Download size, runtime updates and support for screen sharing on Wayland. |
| Local web UI in the installed browser | No bundled browser or native media libraries | Browser compatibility, window integration and how to keep the local connection private to the call. |

## If we pick this up

Choose a call window approach first. Try a complete call between two test accounts on local Synapse with LiveKit and its authorization service. Include encrypted audio, video, screen sharing, device selection and an abrupt disconnect. Check that chat keeps working throughout. Then test with another Matrix client and across homeservers before committing to a public SDK API.
