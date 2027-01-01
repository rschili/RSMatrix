# RSMatrix roadmap

I use RSMatrix for chatbots and as my everyday desktop client. I want the SDK to stay easy to use as it covers more of Matrix.

These are ideas I’d pick up as the need arises. See the [feature table](../README.md#features) for what works today and the [changelog](../CHANGELOG.md) for shipped changes.


## Open work

| Area | What I’d like to improve |
| --- | --- |
| [Joining public rooms](join-public-rooms.md) | Show progress across homeservers and handle missing previews and empty reactions without misleading warnings. |
| [Encryption responsiveness](#encryption-responsiveness) | Keep sync and sends moving when one server or a large backup is slow. |
| Encryption | Rotate the outbound Megolm session before the next send when history visibility changes between `joined`/`invited` and `shared`/`world_readable`. This applies even without invite-time history sharing. |
| People | Search the user directory when starting a DM or inviting people. Fetch profiles on demand. |
| [Personal names](personal-names.md) | Give rooms and people local names shared across Desktop accounts. Show the original names on hover. |
| [Message recording](message-recording.md) | Record selected rooms to local text files. Catch up after time offline and mark gaps in the file. |
| [Timeline text selection](timeline-text-selection.md) | Drag or Shift+click across paragraphs and messages. Keep the selection when scrolling. |
| Profiles | Set a room-specific name and avatar in Room settings via membership events. Check [how global profile changes affect rooms](../notes/matrix-feature-discovery.md#per-room-profiles-what-happens-when-the-global-name-changes). Keep the account badge global. Check `m.profile_fields` for optional fields like timezone (`m.tz`). |
| [Sending videos](#sending-videos) | Send videos as `m.video`, with a preview when available. |
| Media previews | Respect global and per-room [`m.media_preview_config`](https://spec.matrix.org/v1.20/client-server-api/#media-preview-configuration) preferences for automatic previews and invite avatars. For `private`, treat missing or unknown join rules as public. |
| Link previews | Add `GET /_matrix/client/v1/media/preview_url` and optional timeline cards. Respect `m.preview_url` (assume available if absent). Consider [sender-supplied previews and opt-outs](../notes/matrix-feature-discovery.md#message-features-to-check-before-designing-apis) before sharing URLs with the homeserver, especially in encrypted rooms. |
| SDK extensions | Read and write global and per-room account data. Send and receive custom room events for bots and apps. |
| Personalization | Choose an accent color in App settings. Possibly choose notification sounds globally or per room or user. |

## Design questions

### Encryption responsiveness

Start with key backup. Sync holds the `EncryptionEngine` lock while uploading every pending batch. Until the first restore succeeds, each sync can repeat the backup checks and download. Reading `m.key_backup` can retry indefinitely on transient errors, and even requests with `retry: false` wait and retry on HTTP 429. Let uploads and restore retries run independently of sync and encrypted sends. Back off after failures and distinguish a missing or mismatched backup from a temporary outage.

Keep the first restore attempt before processing messages that might need those keys. We don't currently retry decryption when keys arrive later. Test a large restore separately: the full backup download has no pagination. For other network requests, check for changes to the device list or room membership while a request was in flight before using the result.

### Sending videos

- SDK: add `Room.SendVideoAsync` with optional dimensions, duration and thumbnail. `SendAttachmentAsync` already handles everything except duration.
- Desktop: recognize `.mp4`, `.webm`, `.mov`, `.mkv`, `.avi` and `.m4v` in `UploadViewModel`. Use `ffprobe` and `ffmpeg` from `PATH` for metadata and a JPEG thumbnail up to 800×600. If unavailable or unsuccessful, still send the video and explain missing details in a `NoteView`.

## Checks for upcoming releases

- **[Redistribution notices](../packaging/licenses/README.md):** review dependency changes. Before publishing Linux, check `--appimage-version` and decide how to offer the corresponding runtime sources and relinking materials for libfuse. See [AppImage source distribution](archive/redistribution-notices.md#appimage-source-distribution).
- **Matrix spec:** review breaking changes, clarifications and new features against the SDK and Desktop. Update `CurrentSpecVersion` and README coverage together. Revisit the minimum separately if core features need a newer server. Check [accepted proposals](../notes/matrix-feature-discovery.md) that affect upcoming SDK work.
- **[Traditional sync: resolved room state](../notes/matrix-feature-discovery.md#traditional-sync-which-state-won):** before enabling `use_state_after` on login, resume and live sync, retest [concurrent room creation](../notes/sync-spike.md#continuwuity-can-omit-state-during-room-creation) on a newer Continuwuity release.
- **On a Mac:** check `RSMatrix.app` with `codesign --verify --deep --strict` and inspect startup logs. Try the first launch from a browser download, Apple Color Emoji, switching apps during chat, quitting with ⌘Q and resuming the session. Room search currently requires Ctrl+F even on macOS. **About Avalonia** in the macOS application menu is expected.
- **On GNOME Wayland:** check XWayland scaling at 125% and 150%.

## Parked ideas

- **Detachable chats:** should Desktop let you drag a conversation out of the sidebar into its own window and drop it back to dock it again? Revisit the single-window design and how drafts, scroll positions and read receipts would work across windows.
- **[Sync alternatives](sliding-sync.md):** revisit Simplified Sliding Sync, Paginated Sync and newer proposals around June 2027. Can Desktop keep badges and room details current without receiving timelines for closed rooms?
- **Distribution:** revisit Flathub at some point (`io.github.rschili.RSMatrix`, AppStream, offline NuGet manifest, sandbox and portals). Linux arm64 AppImage, AUR, winget and Scoop if requested; Velopack if manual updates get annoying.
- **Storage:** consider a persistent room and timeline cache if startup or offline access matters. Split `encryption.json` or consider SQLite only if full rewrites cause measurable save latency or disk churn.
- **[Timeline placeholders](timeline-placeholders.md):** show where an unreadable or unsupported event interrupted the conversation, including when scrolling through history.
- **Late room keys:** revisit automatic retries if live messages go missing because their keys arrive in a later sync, or if we move the initial backup restore off the sync path. We already process keys first within each sync. Explore fetching the affected event by ID. Check ordering and duplicate delivery for bots.
- **History sharing (v1.19):** invite-time `m.room_key_bundle` with inviter attribution, `shared_history` on room keys and in backups.
- **Delayed and sticky events:** consider server-scheduled sends for bots and temporary room state for [MatrixRTC](matrixrtc-calls.md).
- **Calls:** [MatrixRTC exploration](matrixrtc-calls.md).

### Other possibilities

- **Reading and notifications:** private receipts, low-priority rooms, notification keywords, DM/group defaults, cross-room search, sender filters and best-match sorting.
- **Contact profiles:** show mutual rooms (v1.19). Consider an expandable list of the contact’s encryption devices with a count and names where available. Query keys on demand if needed. Device names are editable and often missing across homeservers. The list can show accumulated devices, but it can’t tell us which one someone is using now.
- **People and rooms:** reporting content, peeking at world-readable rooms, server ACL editing, policy lists and `m.policy` rooms.
- **Messages and media:** recent emoji (v1.18), caption editing, image packs and stickers, `m.location` details, polls, voice messages, widgets, OS thumbnailers (`IShellItemImageFactory`, `qlmanage`).
- **Accounts and encryption:** QR verification display, QR login, key export/import files, dehydrated devices, `/logout/all`.
- **Protocol:** `M_USER_LIMIT_EXCEEDED` fields, `/timestamp_to_event`.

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
