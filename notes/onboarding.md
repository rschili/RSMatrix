# Helping newcomers get started with Matrix

Someone invited to a room may know exactly who they want to talk to and have no idea what to enter for “homeserver”. Even people familiar with self-hosting can come away with the impression that everyone needs to run a server.

## Our take

Self-hosting is one of Matrix's biggest attractions for us and an easy way to put off the very people we'd like to chat with. There's a chicken-and-egg problem here. Someone who has already chosen RSMatrix may know exactly which server to use. Someone who's still trying to work out how to join their friends may give up before they even download a client.

A mandatory wizard would make experienced users walk through choices they've already made and could feel patronizing. We'd rather keep sign-in and registration direct, with a short hint and optional links near the server field for anyone who gets stuck. For example:

> You can get a Matrix account from a public provider, much like an email account. One account lets you join rooms across different providers.

A short list of providers in Desktop initially sounded convenient. We'd be asking people to trust our judgment with a long-lived identity, and we'd have to keep checking which operators still welcome new accounts. We'd prefer to point to a maintained directory with published criteria.

The domain in a room alias tells us where to look up the room. It doesn't tell us where someone should register. See [Federation scaling](federation-scaling.md) for what joining costs the provider.

## Where to point people

[Try Matrix](https://matrix.org/try-matrix/) explains the basics. [JoinMatrix](https://servers.joinmatrix.org/) lists public servers accepting registrations. Prefer the Foundation's picker once available. Keep [renting a server](https://matrix.org/ecosystem/hosting/) or [running one](https://matrix.org/ecosystem/servers/) secondary for people who want to host a group themselves.

## Directory research, 2026-12-30

The Matrix Foundation's [Homeserver Decentralisation WG](https://matrix.org/foundation/working-groups/homeserver-decentralisation/) is working on a trusted provider list. Its [December meeting](https://github.com/matrix-org/homeserver-decentralisation/blob/main/meeting-notes/2026-12-07.md) still covered operator outreach and a prototype. The [UX guidelines](https://github.com/matrix-org/homeserver-decentralisation/blob/main/documents/Matrix-Server-List-UX-Guidelines.md) advise against contacting candidate servers before the user picks one, to avoid sharing the user's IP address with all of them.

[JoinMatrix](https://servers.joinmatrix.org/) publishes [machine-readable entries](https://servers.joinmatrix.org/servers.json) with signup links and requirements. Operators opt in to that directory. Check separately that they welcome referrals from RSMatrix. [User counts](https://servers.joinmatrix.org/users.html) aren't generally public. Software share across federating servers tells us little about where people have accounts.

## Examples of signup differences

We checked published instructions without creating accounts. These are leads for testing registration alongside matrix.org, not vetted recommendations.

- [tchncs.de](https://tchncs.de/en/matrix/): publishes a [30-day active count](https://matrix.tchncs.de/usercount.txt) (4,158 when checked). Its Matrix signup links to Element. [Account instructions](https://tchncs.de/en/account/) mention approval, payment or invitation; verify which apply to Matrix today.
- [unredacted.org](https://unredacted.org/services/si/matrix/): US nonprofit. Register in their web client, then sign in from Desktop. Check the extra encryption setup and device verification this can involve. [Funding update](https://unredacted.org/blog/2026/11/an-update-on-our-funding/).
- [net0.li](https://net0.li/): Tuwunel. A browser challenge issues a registration token for use in a compatible client. Test with Desktop's token field. Unknown user count.
- [continuwuity.rocks](https://continuwuity.rocks/): maintainer-run demo open to newcomers. See [Desktop troubleshooting](../docs/desktop.md#blank-browser-page-after-creating-an-account) for the browser handoff.

[nope.chat](https://adminforge.de/service-matrix-messenger) warns about delivery issues with matrix.org. Recheck before considering it for groups split across providers.
