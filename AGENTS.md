# Working on RSMatrix

RSMatrix is a .NET SDK for the Matrix chat protocol and an Avalonia desktop app built on it.
General infos for humans and agents are in README.md and `/docs`.

## Design

The human leads the design. When designing SDK changes, walk through a sequence of examples from the caller's perspective at most two at a time.
Make the smaller implementation decisions yourself and mention the ones that matter.

- Consistency is super important (Code, API design and UX)
- Check the bigger picture, if the SDK has a similar mechanism already, or adjacent surface we want to make it consistent and simple, refactoring is possible.
- Simplicity is a primary goal. When you see a way to simplify the code, bring it up!
- Treat end-to-end encryption as a first-class citizen.
- Keep presentation decisions in Desktop (e.g. local echo, image resizing and idle timers).

## Build and tests

- `make build` builds the solution. `make test` runs SDK unit tests and `make test-desktop` runs Desktop tests.
- Users can start local Synapse and Continuwuity with `make matrix-up`, then run `make test-integration`. With Cargo installed this includes interoperability tests against a peer using the Matrix Rust SDK.
- You may run in a sandbox which has no access to docker/podman, the user often started matrix-up beforehand.
- `make matrix-up` seeds both password servers. For a visual check, run `make desktop DESKTOP_USER=sam` for Synapse or add `DESKTOP_SERVER=continuwuity` for the independent Continuwuity showcase.
- `make screenshots` renders the Desktop gallery headlessly with dedicated demo accounts on local Synapse. Use `make screenshots SCREENSHOT_OUT_DIR=temp/preview` for a visual check without changing the docs.
- Alice, Bob and Carol have rooms for formatting, long history and encryption. Use the test server for development.
- Focus tests on meaningful behavior, edge cases and interoperability rather than mirroring the implementation. Exploratory tests should be removed once they've served their purpose.
- SDK unit tests and integration tests carry the main weight for protocol behavior.
- Desktop tests focus on Desktop-owned logic that is easy to regress and hard to catch by running the app. Skip thin ViewModel plumbing tests, avoid building heavy fake Matrix HTTP endpoints in Desktop tests.

## Documentation and plans

- Keep the README and changelog high-level and consistent with the existing writing style.
- Treat notes and plans as public. For personal/local information use gitignored `notes/<topic>.local.md` files directly under `notes/`.
- Opinions and reasoning about a thing are okay in notes and plans, if they are helpful for future context, but do your best not to overshare.
- [Plans](plans/roadmap.md) are public working documents. Keep scope, decisions and progress current. Mark finished plans complete and move them with their supporting files to `plans/archive/`.
- Use the gitignored `temp/` for scratch files, logs and experiments.
- Documentation should stay brief. Never add obvious phrases like "Click disconnect to disconnect".
- Adding a feature does not imply adding documentation. Only document behavior that readers would struggle to understand on their own. For intuitive features, a changelog entry is sufficient.

## Stored files

We want to keep `session.json`, `encryption.json` and Desktop settings compatible across releases.

- Read older files with safe defaults for missing fields. Older versions drop unknown fields when saving.
- Bump a file's `version` when older code would misread it, for instance after renaming a field or changing its meaning. Migrate older versions in memory.
- For damaged or newer SDK files, report a clear error through `PrivateFiles.ReadVersionedJson` and leave the file untouched.

### Consistent UI

Only detached chats get their own OS windows. Keep dialogs and other auxiliary UI inside the app's existing windows.
When designing new UI look around for similar existing elements.

- **"…" after labels that open something** consistently, it indicates for the user whether something happens immediately after click, or just opens a UI.
- **IDs and addresses get a `CopyButton`** right after the text (`Controls/CopyButton`, small copy icon that turns into a check mark for a moment).
- Reuse the existing controls and styles! Avoid putting hard coded colors and styles across the App.
- Look for an existing brush in `Styles/Colors.axaml` first. For a new role, prefer a Fluent theme resource or a tint of the system accent color. Use `DynamicResource` in views.
- **Icons** come from `Styles/Icons.axaml` and are drawn with `Path.icon`.

## Matrix specification and interoperability

The [Matrix specification](https://spec.matrix.org/) is our primary reference for protocol behavior. We keep track of `CurrentSpecVersion` in `src/RSMatrix/MatrixClient.cs`.

Understanding how other implementations interpret ambiguous parts of the specification is valuable information.
When discussing user experience it has proven useful to check how other clients apply concepts.
For that we regularly consult these repos:

- [Matrix specification sources](https://github.com/matrix-org/matrix-spec)
- [Matrix Rust SDK](https://github.com/matrix-org/matrix-rust-sdk) Well adopted battle tested SDK for in Rust.
- [vodozemac](https://github.com/matrix-org/vodozemac) Cryptographic library used by the Matrix Rust SDK.
- [Element Web](https://github.com/element-hq/element-web) Web client for Matrix. Very widely used.
- [Element X Android](https://github.com/element-hq/element-x-android) Android client for Matrix. Widely used.

Keep our implementation independent. Do not copy or translate code from other projects! 

For a local checkout, look up the repository in the gitignored `AGENTS.local.md`. If the entry is missing recommend cloning the repo and track that location there for future sessions.

### Navigating the specification

The `matrix-spec` main branch can include unreleased changes. From that checkout, you may use a tag. For example, for v1.19:

```sh
# List headings before reading a section of the client-server spec.
git show v1.19:content/client-server-api/_index.md | grep -nE '^#{1,4} '
# Locate the OpenAPI file for an endpoint.
git grep -n '/join/' v1.19 -- data/api/client-server/
# See what has changed since the release.
git log --oneline v1.19..HEAD -- content/client-server-api/
```

Review each new release's changelog against the SDK before updating `CurrentSpecVersion`.

The prose embeds definitions through Hugo shortcodes. Resolve them like this:
- `{{% http-api spec="client-server" api="X" %}}` → `data/api/client-server/X.yaml` (OpenAPI; request/response/errors)
- `{{% definition path="api/client-server/definitions/X" %}}` → `data/api/client-server/definitions/X.yaml`
- `{{% event event="m.room.message" %}}` → `data/event-schemas/schema/<type>.yaml`. Message type variants use `$`, e.g. `m.room.message$m.text.yaml`. Examples are under `data/event-schemas/examples/`, envelopes under `schema/core-event-schema/`
- `{{% cs-module filename="X" %}}` → `content/client-server-api/modules/X.md`
- `boxes/note|rationale|warning` are inline asides

Topic map (headings in `content/client-server-api/_index.md` unless a path is given):

| Topic | Prose | API YAML (`data/api/client-server/`) |
| --- | --- | --- |
| Errors, rate limits, txn IDs | API Standards, Transaction identifiers | `definitions/errors/` |
| Discovery, versions | Server Discovery, Capabilities negotiation | `wellknown`, `versions`, `capabilities`, `support` |
| Auth, sessions | Client Authentication (Legacy API vs OAuth 2.0 API branches); `modules/sso_login.md` | `login`, `logout`, `refresh`, `whoami`, `registration`, `login_token`, `oauth_server_metadata` |
| Sync, filters | Syncing, Filtering | `sync`, `filter`, `definitions/*filter*` |
| Events, sending, history | Events (Room event format, Size limits, Redactions, Forming relationships) | `room_send`, `room_state`, `message_pagination`, `redaction`, `relations`, `event_context` |
| Rooms, membership | Rooms (Creation, Room aliases, Permissions, Room membership) | `create_room`, `joining`, `inviting`, `leaving`, `kicking`, `banning`, `knocking`, `list_joined_rooms`, `directory`, `rooms` |
| Messaging features | `modules/`: `instant_messaging`, `rich_replies`, `mentions`, `event_replacements` (edits), `event_annotations` (reactions), `threading`, `receipts`, `read_markers`, `typing_notifications`, `dm`, `spaces` | `receipts`, `read_markers`, `typing`, `threads_list` |
| Media | `modules/content_repo.md` | `authed-content-repo` (current), `content-repo` (legacy) |
| E2EE | `modules/end_to_end_encryption.md`, `secrets.md`, `send_to_device.md`, `device_management.md`; algorithms in `content/olm-megolm/` | `keys`, `cross_signing`, `key_backup`, `to_device`, `device_management` |
| Identifiers, signing JSON | `content/appendices.md` (Identifier Grammar, Signing JSON) | |
| Room versions | `content/rooms/` | |
