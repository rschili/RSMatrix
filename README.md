# RSMatrix

[![NuGet](https://img.shields.io/nuget/v/RSMatrix)](https://www.nuget.org/packages/RSMatrix) [![Build](https://github.com/rschili/RSMatrix/actions/workflows/ci.yml/badge.svg)](https://github.com/rschili/RSMatrix/actions/workflows/ci.yml)

A .NET library for the [Matrix](https://matrix.org) chat protocol, and a desktop chat app built on it.

![Main window of the desktop app](docs/images/desktop-chat.png)

## Scope

I tried to build a Matrix chatbot in C# in late 2024 and wasn't happy with any of the libraries I found. Some were stale or abandoned, others used old patterns and a few just didn't work for me. I looked at the spec and thought it would be a fun exercise to do this myself. The Matrix protocol looks simple at first glance, but there's quite a bit more to it than I expected.

I've been running a few Matrix chatbots on my own library since the end of 2024, starting with the 1.x versions of the SDK. I did some exploring and prototyping, especially around end-to-end encryption, but the amount of work didn't seem worth it at the time since my bots needed none of it.

In November 2026 I did a quick experiment to see if I could use my own library to build a replacement for Element on my Linux desktop. I grew to like it so much that I decided to turn the SDK into a full client library. I only needed a client focused on text chat, so I left voice and video calls out of scope.

The SDK got a major rework, which is why I went with version 2.0. The API looks quite different from 1.x but still uses the same core. The desktop app is built with Avalonia and has become my daily driver.

I publish an AppImage for Linux and a zip for Windows, plus a package for Apple Silicon Macs which I haven't tested yet. I might give Flathub a try once I feel the app is stable enough.
Since then I've upped the major version a few more times because of breaking changes. Versions are cheap, but I absolutely want to arrive at something stable.

**I am a huge advocate of simple APIs and YAGNI**, so I tried to apply that wherever I saw a chance.
This is mostly about API design, but also things like a persistent local message/room cache, which neither the SDK nor the desktop app use. Older messages are loaded from the server on demand.

This has worked very well for me on small self-hosted servers with fewer than 10 rooms and around 20 users. Recently I've also been using the app in public rooms with several thousand members, which after a few tweaks works surprisingly well, too.

## What's in here

I separated several documents from the base README when it grew too large.

- [SDK](docs/sdk.md): how to use the SDK, with examples.
- [Encryption](docs/encryption.md): how end-to-end encryption works in RSMatrix.
- [Desktop app](docs/desktop.md): how to run it and what it can do.
- [Changelog](CHANGELOG.md)

For now I'm keeping the SDK and desktop app versions in sync.

## Features

RSMatrix expects a homeserver that supports Matrix v1.12 or later. Older servers may work. We reviewed the [Matrix Client-Server API v1.20](https://spec.matrix.org/v1.20/client-server-api/) for the coverage below.

| Area | Supported | Not supported |
| --- | --- | --- |
| Authentication & account | OAuth 2.0, password login, account creation, refresh tokens, session resume, password reset, email addresses, account deactivation | Legacy SSO, guest access |
| Sync & discovery | Filtered sync, lazy-loaded members, reconnect and retries, server discovery | Custom account data |
| Messaging | Text, HTML, replies, edits, reactions, deletions, threads, mentions, pins, server notices, search, stickers (receive) | Sending stickers, locations, delayed and sticky events |
| Media | Authenticated downloads, thumbnails, image and file uploads, encrypted attachments | URL previews, media preview preferences |
| Rooms & spaces | Create, join, invite, leave, knock, kick/ban, power levels, aliases, upgrades, history visibility, directory, spaces, DMs, favourites | Peeking, custom tags, mutual rooms, ACLs, policy lists |
| Read state & presence | Presence, status text, typing, room and thread receipts, unread counts | Private receipts, mark unread |
| Notifications & moderation | Push-rule notification modes, bot toggle, muting and ignoring users, invite blocking | Keyword rules, mobile pushers, content reporting |
| Profiles & devices | Own profile, listing, renaming and deleting devices | Per-room profiles, user search |
| End-to-end encryption | Pure C# Olm/Megolm, cross-signing, recovery key, server key backup, emoji verification of devices and other users ([details](docs/encryption.md)) | History sharing on invite, key export |
| Voice & video | — | VoIP, MatrixRTC |

### Spec feature profiles

The [Matrix v1.20 feature profiles](https://spec.matrix.org/v1.20/client-server-api/#feature-profiles) define required modules per client kind.

| Profile | Coverage | Notes |
| --- | --- | --- |
| Embedded | No required modules | — |
| CLI | 7 / 7 required | — |
| Desktop, Web | 10 / 11 required | Omits legacy VoIP (`m.call.*`) |
| Mobile | 10 / 13 required | Omits legacy VoIP, mobile push gateways (pushers), and third-party invites (identity servers). |

## Repository layout

| Folder | Content |
| --- | --- |
| `src/RSMatrix` | The SDK |
| `src/RSMatrix.Console` | A minimal bot, as an example |
| `src/RSMatrix.Desktop` | The desktop app |
| `src/RSMatrix.Tests`, `src/RSMatrix.Desktop.Tests` | Unit tests |
| `src/RSMatrix.IntegrationTests` | Tests against local Synapse and Continuwuity servers |

## Testing

`make test` runs the server-free SDK unit tests and `make test-desktop` runs the desktop unit tests.

Integration tests run against disposable Synapse and Continuwuity servers. OAuth tests use Synapse with Matrix Authentication Service (MAS). You'll need Python 3 and either Podman or Docker:

```sh
make matrix-up
make test-integration
make matrix-down               # removes the servers and their data
```

See [local homeserver notes](src/RSMatrix.IntegrationTests/Homeserver/README.md) for details.

Encryption interop tests use a small peer app built on [matrix-rust-sdk](https://github.com/matrix-org/matrix-rust-sdk) (the SDK behind Element X). With Rust installed, `make test-integration` builds it with Cargo and runs these tests too. Otherwise they're skipped. CI runs all unit, integration, and `matrix-rust-sdk` interop tests on pull requests.

## AI use

Up until the desktop experiment I'd used almost no AI on this project. AI agents wrote the desktop app and most of the recent SDK code.
This is not a "Implement me a full matrix-sdk, make no mistakes" project, I move in small steps and monitor/guide the agents carefully.

I enjoy this way of working, although it's completely different from traditional software development. I spend a lot of time reviewing, simplifying, testing and actually using the results.

I wouldn't have grown the scope of this project to this level on my own without the help of agents. I'm still figuring out how to make the best use of them for ideal results.

For contributions you're welcome to use AI for any sort of work, as long as you understand what it did and can reason about the changes. I appreciate human-written docs and explanations.

## Security

RSMatrix includes its own C# implementation of Olm and Megolm. It hasn't undergone an independent security audit. We test interoperability with the Matrix Rust SDK in CI. See [Encryption](docs/encryption.md) for details.

If you find a security issue, please [report it to me privately on GitHub](https://github.com/rschili/RSMatrix/security/advisories/new).
For regular bugs and questions, please use the [public issue tracker](https://github.com/rschili/RSMatrix/issues).

## License

MIT, see [LICENSE](LICENSE).

Desktop notification sounds include work by [Kenney](packaging/licenses/Kenney.txt) (CC0) and [OtoLogic](packaging/licenses/OtoLogic.txt) (CC BY 4.0).
