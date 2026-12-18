# RSMatrix

[![NuGet](https://img.shields.io/nuget/v/RSMatrix)](https://www.nuget.org/packages/RSMatrix) [![Build](https://github.com/rschili/RSMatrix/actions/workflows/ci.yml/badge.svg)](https://github.com/rschili/RSMatrix/actions/workflows/ci.yml)

A .NET library for the [Matrix](https://matrix.org) chat protocol, and a desktop chat app built on it.

![The desktop app: chat with replies, reactions, a thread and code](docs/images/desktop-chat.png)

## Scope

I tried to build a chatbot for matrix in C# late in 2024 and wasn't satisfied with any of the available libraries, they were either stale, abandoned, used old patterns or didn't work.
So I looked at the spec and thought it would be a fun exercise to do this myself. The matrix protocol looks simple at first glance but has quite some complexity.
I've been running a few matrix chatbots based on my own library since late 2024 which is the 1.x version range of the SDK.

I had done some exploring and prototyping into the missing features, especially end-to-end encryption, but the amount of work didn't seem worth it at the time since my bots needed none of it.
In late 2026 at which point this project had used almost no AI, I did a quick experiment for a desktop application to see if I could replace Element for myself on my linux desktop with my own library.
Grew to like it so much, I decided to evolve the SDK into a full client library and build the desktop app based on it. The only thing from the client spec that I chose to intentionally drop was audio/video - I wanted a pure text based experience.

The SDK changes needed a major rework which is why I went with version 2.0 which is quite different in shape than 1.x but still uses the same core.
The avalonia based desktop app has become my daily driver since then, its code is completely written by AI, but I guided it very closely throughout the development process.

I published an AppImage for linux and a zip for Windows. I consider Mac/Flathub next when I feel it's stable enough.
As of today the SDK supports the vast majority of the [Matrix Client-Server API spec version **1.19**](https://spec.matrix.org/v1.19/client-server-api/).

**I am a huge advocate of simple APIs and YAGNI**, so I tried to simplify wherever I saw a chance, to make the library as pleasant for consumers as possible.
Unlike Element and other clients mine does not use a local cache for messages, it loads everything on demand. For my purposes (I'm only on small self hosted servers with <10 rooms and ~20 users) this works perfectly fine.
My SDK and app also have much less code than the others I checked without sacrificing essential functionality.

## What's in here

I separated several documents from the base README when it grew too large.

- [SDK](docs/sdk.md): Info and Examples for using the SDK.
- [Encryption](docs/encryption.md): Dedicated page on end-to-end encryption.
- [Desktop app](docs/desktop.md): a desktop chat client built with Avalonia.
- [Changelog](CHANGELOG.md)

For now I'm keeping the SDK and desktop app versions in sync.

## Features

Coverage against [Matrix Client-Server API v1.19](https://spec.matrix.org/v1.19/client-server-api/):

| Area | Supported | Not supported |
| --- | --- | --- |
| Authentication & account | OAuth 2.0 (Authorization Code + PKCE, account creation, RFC 8628 device flow, token revocation, `m.oauth` encryption reset, account management deep links), legacy password login, automatic refresh tokens (OAuth and legacy), session resume (with soft-logout handling), logout, password change/reset, email contact addresses, account deactivation | Legacy SSO (`m.login.sso`), legacy `/register`, guest access |
| Sync & discovery | `/sync` with filters, lazy-loaded members, automatic reconnect and rate-limit retries, `.well-known` and server capabilities discovery | Generic custom account data |
| Messaging | Text, HTML, notices, emotes, replies, edits, reactions, deletions, threads, mentions, pinned messages, server notices, server-side search, receiving stickers | Sending stickers (image packs), location details, reference relations |
| Media | Authenticated downloads, thumbnails, image and file uploads, encrypted attachments, upload limits | URL previews |
| Rooms & spaces | Create, join, invite, leave, knock, kick/ban, power levels, aliases, upgrades, history visibility, public directory, room summaries, spaces, DMs, favourite/low-priority tags | Peeking into unjoined rooms, custom room tags, mutual rooms, server ACLs, moderation policy lists |
| Read state & presence | Presence and status text, typing notifications, room and thread read receipts, read markers, unread counts | Private read receipts, manual mark-unread |
| Notifications & moderation | Account and per-room notification modes (push rules), bot message toggle, muting/ignoring users, blocking invites | Keyword rules, mobile push gateways, reporting content |
| Profiles & devices | Own profile (display name, avatar), listing, renaming and deleting devices | Per-room profiles, other users' profiles, user directory search |
| End-to-end encryption | Pure C# Olm/Megolm (interop-tested against `matrix-rust-sdk`), cross-signing, recovery key, server-side key backup, emoji verification between own devices ([details](docs/encryption.md)) | Verifying other users, sharing room history on invite, key requests/forwarding, key export files |
| Voice & video | — | Legacy VoIP (`m.call.*`), MatrixRTC |

### Spec feature profiles

The [Matrix v1.19 feature profiles](https://spec.matrix.org/v1.19/client-server-api/#feature-profiles) define required modules per client kind:

| Profile | Coverage | Notes |
| --- | --- | --- |
| CLI, Embedded | Complete | All required modules supported (7/7 for CLI). |
| Desktop, Web | 10 / 11 required | Omits legacy VoIP (`m.call.*`) |
| Mobile | 10 / 13 required | Omits legacy VoIP, mobile push gateways (pushers), and third-party invites (identity servers). |

## Repository layout

| Folder | Content |
| --- | --- |
| `src/RSMatrix` | The SDK |
| `src/RSMatrix.Console` | A minimal bot, as an example |
| `src/RSMatrix.Desktop` | The desktop app |
| `src/RSMatrix.Tests`, `src/RSMatrix.Desktop.Tests` | Unit tests |
| `src/RSMatrix.IntegrationTests` | Tests against a local Synapse server |

## Testing

`make test` runs the server-free SDK unit tests and `make test-desktop` runs the desktop unit tests.

Integration tests run against a disposable Synapse homeserver (requires Podman or Docker):

```sh
make matrix-up
make test-integration
make matrix-down               # removes the server and all its data
```

See [local homeserver notes](src/RSMatrix.IntegrationTests/Homeserver/README.md) for details.

Encryption interop tests use a small peer app built on [matrix-rust-sdk](https://github.com/matrix-org/matrix-rust-sdk) (the SDK behind Element X). With Rust installed, the Make targets build it through cargo and run these tests too; without it they are skipped. CI runs all unit, integration, and `matrix-rust-sdk` interop tests on pull requests.

## License

MIT, see [LICENSE](LICENSE).
