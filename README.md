# RSMatrix

[![NuGet](https://img.shields.io/nuget/v/RSMatrix)](https://www.nuget.org/packages/RSMatrix) [![Build](https://github.com/rschili/RSMatrix/actions/workflows/ci.yml/badge.svg)](https://github.com/rschili/RSMatrix/actions/workflows/ci.yml)

A .NET library for the [Matrix](https://matrix.org) chat protocol, and a desktop chat app built on it.

![The desktop app: two accounts in the sidebar and a chat with a picture, a formatted list, reactions and a thread](docs/images/desktop-chat.png)

## Scope

I tried to build a chatbot for matrix in C# late in 2024 and wasn't satisfied with any of the available libraries, they were either stale, abandoned, used old patterns or didn't work.
So I looked at the spec and thought it would be a fun exercise to do this myself. The matrix protocol looks simple at first glance but has quite some complexity.
I've been running a few matrix chatbots based on my own library since end of 2024 which is the 1.x version range of the SDK.

I had done some exploring and prototyping into the missing features, especially end-to-end encryption, but the amount of work didn't seem worth it at the time since my bots needed none of it.
In late 2026 at which point this project had used almost no AI, I did a quick experiment for a desktop application to see if I could replace Element for myself on my linux desktop with my own library.
I grew to like it so much that I decided to evolve the SDK into a full client library and build the desktop app on top of it.

The SDK needed a major rework which is why I went with version 2.0 which is quite different in shape than 1.x but still uses the same core.
The avalonia based desktop app has become my daily driver since then.
I published an AppImage for linux and a zip for Windows, plus a package for Mac which nobody tested yet. I consider Flathub next when I feel it's stable enough.

**I am a huge advocate of simple APIs and YAGNI**, so I tried to simplify wherever I saw a chance.
Unlike many other clients (e.g. Element) this SDK and app do not use a local cache. Everything loads on demand from the server.
For my purposes (I'm only on small self hosted servers with <10 rooms and ~20 users) this works very well so far.

## What's in here

I separated several documents from the base README when it grew too large.

- [SDK](docs/sdk.md): Info and Examples for using the SDK.
- [Encryption](docs/encryption.md): Dedicated page on end-to-end encryption.
- [Desktop app](docs/desktop.md): a desktop chat client built with Avalonia.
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

Encryption interop tests use a small peer app built on [matrix-rust-sdk](https://github.com/matrix-org/matrix-rust-sdk) (the SDK behind Element X). With Rust installed, the Make targets build it through cargo and run these tests too; without it they are skipped. CI runs all unit, integration, and `matrix-rust-sdk` interop tests on pull requests.

## AI use

I'll be honest on my take about AI here. This is an area of lots of controversy and opinions across the industry.
The latest code is written by AI, but this is not a "Implement me a full matrix-sdk, make no mistakes"-project either.
I monitored and guided the agents very carefully and closely and moved in small increments.
For a single person, achieving the current shape would not have been possible without the use of agents.

I enjoy this line of work, but it is completely different from traditional software development, which is how this project started.
With that said, at the time of writing, the industry is still figuring out the right amount of AI use to achieve ideal results, and as am I.
Since I have been running both the SDK for bots and the full desktop app as my daily driver for months, I can confidently say that despite its rapid evolution, it works surprisingly well and reliable.
For contributions I absolutely permit the use of AI for any sort of work, so long as the human behind understands the work done and can reason about the changes made. I appreciate human written docs and explanations.

## Security

Since this repo contains cryptographic code, people may be wondering about a missing SECURITY.md which provides a way to contact me in private about issues found.
For now even for such issues I recommend using the public github issues. The adoption is still low, and no guarantees were made, plus no critical infrastructure is relying on the crypto code to be perfect (yet!).
The risk of a publicly known exploit is very low because of that. I may revisit this approach later if adoption rises and the need arises.

## License

MIT, see [LICENSE](LICENSE).
