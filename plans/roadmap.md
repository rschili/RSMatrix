# RSMatrix roadmap

I use RSMatrix for chatbots and as my everyday desktop client. I want the SDK to stay easy to use as it covers more of Matrix.

These are ideas I’d pick up as the need arises. See the [feature table](../README.md#features) for what works today and the [changelog](../CHANGELOG.md) for shipped changes.

## Open work

| Area | What I’d like to improve |
| --- | --- |
| [Backup authenticity](#backup-authenticity) | Distinguish restored messages from those confirmed by the sender's device. |
| [Malformed device keys](#malformed-device-keys) | Skip invalid device keys without interrupting sync. |
| [Encryption responsiveness](#encryption-responsiveness) | Keep sync and sends moving when one server or a large backup is slow. |
| People | Search the user directory when starting a DM or inviting people. Fetch profiles on demand. |
| Profiles | Set a room-specific name and avatar in Room settings via membership events. Keep the account badge global. Check `m.profile_fields` for optional fields like timezone (`m.tz`). |
| [Sending videos](#sending-videos) | Send videos as `m.video`, with a preview when available. |
| Link previews | Add `GET /_matrix/client/v1/media/preview_url` and optional timeline cards. Decide when it's safe to share URLs with the homeserver, especially in encrypted rooms. Check `m.media_preview_config` and `m.preview_url` when reviewing v1.20. |
| SDK extensions | Read and write global and per-room account data. Send and receive custom room events for bots and apps. |
| Personalization | Choose an accent color in App settings. Possibly choose notification sounds globally or per room or user. |

## Design questions

### Backup authenticity

Anyone with the public backup key, including the homeserver, can create backup entries. `KeyBackup.DecryptSession` currently sets `SenderCrossSigned` to `true` and leaves `SenderUserId` empty. Without a sender to check against, `DecryptRoomEvent` accepts the sender named in the event.

Keep restored history readable. Track how we obtained a room key separately from whether the sender's device was cross-signed. Preserve direct confirmation when merging keys in either order. Treat older `encryption.json` entries conservatively where the source is unclear. Backup alone should never qualify a key for upload as `is_verified: true`.

Expose the distinction on `Message` for both history and live updates, including edits. In Desktop, use a subtle indicator when the sender is unconfirmed and keep the red open lock for plaintext in encrypted rooms.

### Malformed device keys

A property name with an unpaired surrogate (`\ud800`) can make `CanonicalJson.Verify` throw `InvalidOperationException`. During a device list refresh, that exception can end sync. Whether homeservers pass such keys on is unclear.

Reject malformed signed JSON and skip the affected device. Test that valid devices in the same `/keys/query` response are still processed and the next sync succeeds.

### Encryption responsiveness

A slow homeserver or a large key backup can hold up sync and sending. Reduce the time `EncryptionEngine` holds its lock during network requests. Check for changes to the device list or room membership while a request was in flight. Test a large restore separately to make sure retries make progress.

### Sending videos

- SDK: add `Room.SendVideoAsync` with optional dimensions, duration and thumbnail. `SendAttachmentAsync` already handles everything except duration.
- Desktop: recognize `.mp4`, `.webm`, `.mov`, `.mkv`, `.avi` and `.m4v` in `UploadViewModel`. Use `ffprobe` and `ffmpeg` from `PATH` for metadata and a JPEG thumbnail up to 800×600. If unavailable or unsuccessful, still send the video and explain missing details in a `NoteView`.

## Checks for upcoming releases

- **Matrix spec:** review the changelog against the SDK before raising `CurrentSpecVersion`. Update the coverage table in the README at the same time.
- **On a Mac:** check `RSMatrix.app` with `codesign --verify --deep --strict`, Terminal logs, Apple Color Emoji, the default menu bar and Cmd vs Ctrl shortcuts.
- **On GNOME Wayland:** check XWayland scaling at 125% and 150%.

## Parked ideas

- **Distribution:** revisit Flathub at some point (`io.github.rschili.RSMatrix`, AppStream, offline NuGet manifest, sandbox and portals). Linux arm64 AppImage, AUR, winget and Scoop if requested; Velopack if manual updates get annoying.
- **Storage:** consider a persistent room and timeline cache if startup or offline access matters. Split `encryption.json` or consider SQLite only if full rewrites cause measurable save latency or disk churn.
- **History sharing (v1.19):** invite-time `m.room_key_bundle` with inviter attribution, `shared_history` on room keys, Megolm rotation on history-visibility changes.
- **Calls:** [MatrixRTC exploration](matrixrtc-calls.md).

### Other possibilities

- **Reading and notifications:** private receipts, low-priority rooms, notification keywords, DM/group defaults, cross-room search, sender filters and best-match sorting.
- **People and rooms:** mutual rooms (v1.19), reporting content, peeking at world-readable rooms, server ACL editing and policy lists.
- **Messages and media:** recent emoji (v1.18), caption editing, image packs and stickers, `m.location` details, polls, voice messages, widgets, OS thumbnailers (`IShellItemImageFactory`, `qlmanage`).
- **Accounts and encryption:** QR verification display, QR login, key export/import files, dehydrated devices, `/logout/all`.
- **Protocol:** `M_USER_LIMIT_EXCEEDED` fields, `/timestamp_to_event`, sliding sync.

## What I’ve decided against

- **Extra recovery key confirmation and danger styling:** the existing warning and Copy / Save actions are enough. Keep Continue and Done available without a checkbox.
- **Automatic retries of failed sends:** only HTTP 429 (`Retry-After`) is retried with the same transaction ID. Other failures throw right away so the user knows immediately instead of silent background queues.
- **Separate `m.fully_read` tracking:** SDK moves the read receipt and `m.fully_read` together for simplicity.
- **Pending decryption queues / key requests:** undecryptable messages are reported as `ClientIssue` without holding them for late-arriving keys.
- **Legacy 1:1 VoIP** (`m.call.*`). If we add calls, we’ll look at MatrixRTC.
- **Legacy SSO** (`m.login.sso` + `m.login.token`). The SDK supports OAuth 2.0.
- **Older Element security phrases** (passphrases instead of a recovery key).
- **Identity servers** (`/account/3pid/bind`, `m.identity_server`, third-party invites, email lookup).
- **Server, bridge, and mobile-only APIs** outside a desktop chat client: push gateways/pushers, third-party network lookups, admin APIs, OpenID tokens, guest access.
- **Desktop system notifications, tray icon, and flyouts:** sounds, badges, and `* ` in the window title will suffice for now. OS-specific tray integration and notifications need significant effort to implement correctly.
- **In-app video playback:** use the system player to avoid bundling a media runtime.
- **Paid OS code signing certificates** (Apple Developer Program, Windows Authenticode).
