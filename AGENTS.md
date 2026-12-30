# Working on RSMatrix

RSMatrix is a .NET SDK for the Matrix chat protocol and an Avalonia desktop app built on it.
General infos for humans and agents are in README.md with extra details in [SDK](docs/sdk.md), [encryption](docs/encryption.md) or [desktop](docs/desktop.md).

## Design

The human leads the design. When designing SDK changes, walk through a sequence of examples from the caller's perspective at most two at a time.
Make the smaller implementation decisions yourself and mention the ones that matter.

- Consistency is super important (Code, API design and UX)
- Check the bigger picture, if the SDK has a similar mechanism already, or adjacent surface we want to make it consistent and simple, refactoring is possible.
- Simplicity is a primary goal. When there is an efficient way to simplify the API or implementation without sacrificing correctness, bring it up!
- Treat end-to-end encryption as a first-class feature. Keep encryption setup and identity resets explicit. Bots may sign in without setting up encryption or supply a recovery key to verify a device.
- Keep presentation decisions in Desktop (e.g. local echo, image resizing and idle timers).
- Desktop focuses on text chat. [MatrixRTC calls](plans/matrixrtc-calls.md) are an idea for later.

## Build and tests

- `make build` builds the solution. `make test` runs SDK unit tests and `make test-desktop` runs Desktop tests.
- Start local Synapse and Continuwuity with `make matrix-up`, then run `make test-integration`. With Cargo installed this includes interoperability tests against a peer using the Matrix Rust SDK.
- You often run in a sandbox which has no access to docker/podman, the user often started those beforehand, ask if you need them.
- Run all non-OAuth integration tests against both `HomeserverKind` values. OAuth tests use Synapse with MAS. Each test registers its own users, independently of the Desktop seeds.
- `make matrix-up` seeds both password servers. For a visual check, run `make desktop DESKTOP_USER=sam` for Synapse or add `DESKTOP_SERVER=continuwuity` for the independent Continuwuity showcase. Alice, Bob and Carol have rooms for formatting, long history and encryption. Use the test server for development. `make desktop-real` can resume a real account.
- Focus tests on meaningful behavior, edge cases and interoperability rather than mirroring the implementation or only covering the happy path. Exploratory tests should be removed once they've served their purpose.
- SDK unit tests and integration tests carry the main weight for protocol behavior, sync and encryption. Desktop tests focus on Desktop-owned logic that is easy to regress and hard to catch by running the app: parsers, formatting, timeline grouping, filters, settings, local echo vs sync ordering, read-state and focus rules, media/upload caching, and stale async guards. Skip thin ViewModel plumbing tests, avoid building heavy fake Matrix HTTP endpoints in Desktop tests.

## Documentation and plans

- Keep the README and changelog high-level and consistent with the existing writing style.
- Treat notes and plans as public. For personal/local information use gitignored `notes/<topic>.local.md` files directly under `notes/`.
- Opinions and reasoning about a thing are okay in public notes and plans, if they are helpful for future context, but do your best not to overshare.
- [Plans](plans/roadmap.md) are public working documents. Keep scope, decisions and progress current. Mark finished plans complete and move them with their supporting files to `plans/archive/`. Search the archive explicitly for past decisions.
- Use the gitignored `temp/` for scratch files, logs and experiments.
- Documentation should stay brief. Never add obvious phrases like "Click disconnect to disconnect".
- Adding a feature does not imply adding documentation. Only document behavior that readers would struggle to understand on their own. For intuitive features, a changelog entry is sufficient.

## Stored files

We like to keep `session.json`, `encryption.json` and Desktop settings compatible across releases.

- Read older files with safe defaults for missing fields. Older versions drop unknown fields when saving.
- Bump a file's `version` when older code would misread it, for instance after renaming a field or changing its meaning. Migrate older versions in memory.
- For damaged or newer SDK files, report a clear error through `PrivateFiles.ReadVersionedJson` and leave the file untouched.

## Desktop app

In `src/RSMatrix.Desktop`. Keep visual interpretation in the desktop app, and matrix fundamentals in the SDK.

### Screens and dialogs

The desktop app should never open a second OS window.
Which form a view takes depends on whether the workspace (sidebar and conversation) is visible behind it:

- **No workspace yet: a screen.** It fills the main window with a centered column (`StackPanel.screen`) on the window background. Connecting is a screen. Signing in and setting up or confirming encryption are screens until there is a workspace, then dialogs.
- **Workspace visible: a dialog inside the window.** A card (`Border.dialog`) on a dimmed backdrop (`Panel.dialogBackdrop`) over the workspace. Settings, questions and upload are dialogs. A dialog can also open over a screen, like settings from the sign-in screen.

Dialogs close with Esc, take the keyboard focus when they open, and are only in the visual tree while their view model is set.

### Consistent UI

Reuse the existing controls and styles:

- **"…" after labels that open something**: a menu entry or text button that opens a dialog, question or file picker ends with "…" ("Unban…", "Delete…", "Settings…"). Actions that happen right away ("Stop ignoring", "Edit"), the buttons inside a question, and tooltips of icon buttons don't get one.
- **IDs and addresses get a `CopyButton`** right after the text (`Controls/CopyButton`, small copy icon that turns into a check mark for a moment).
- **Notes use `NoteView`** (`Controls/NoteView`): a tinted box with an icon, grey with an info icon, or amber with a warning icon (`IsWarning`) for consequences the user should notice before acting. Errors stay plain red text; descriptions of a page stay plain secondary text.
- **Reuse theme colors.** Look for an existing brush in `Styles/Colors.axaml` first. For a new role, prefer a Fluent theme resource or a tint of the system accent color. Use `DynamicResource` in views. No hard-coded colors in views, except white text on an accent fill. Avoid fixed color values in `Colors.axaml` too, along with special cases for individual themes. Check color changes in Light, Light Grey, Dark and Warm Grey.
- **Icons** come from `Styles/Icons.axaml` and are drawn with `Path.icon`.
- Dialogs about one thing (About RSMatrix) may have a header with an icon in a tinted circle; settings dialogs with a page list and short questions don't.
- When you design new UI look for existing similar design patterns - we don't want patchwork.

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
