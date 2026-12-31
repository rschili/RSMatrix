# What federation costs a Matrix homeserver

One account is usually enough for [joining rooms across providers](onboarding.md). The useful unit for estimating federation traffic is a room. A community of thousands split into small conversations can be cheap to serve if each room involves only a few homeservers. Splitting the conversation into channels helps little if everyone joins every channel and total traffic stays the same.

## Our take

We'd use one account across communities and leave federation enabled for ordinary group chat. For a small provider the uncomfortable part is that one user can commit the server to receiving a stream of future traffic whose volume nobody knows at join time. Creating an account per community would push that problem onto users who then have to manage several identities, devices and recovery keys.

We think federation is a good fit for small and medium-sized communities. Even in a large community, people tend to split into smaller conversations once a room gets too busy to follow. That helps with scaling when people join only the rooms they care about. Our main concern is how Matrix will handle popular rooms where a single message has to reach thousands of independent homeservers.

The [Foundation wants more people to choose independent providers](https://matrix.org/foundation/working-groups/homeserver-decentralisation/). We like that goal. The tension is that moving even one reader off a large provider can give that provider an extra destination for every message its remaining users send in their shared rooms. We'd like to see a concrete plan for that cost as adoption grows.

## Receiving, sending and joining

[Matrix uses a full mesh within each room](https://spec.matrix.org/v1.20/#room-structure). When the first local user joins, their homeserver starts receiving new room events even while that user is offline. More local members share that incoming stream, though the server still has to sync with their devices.

Suppose one employee joins each of these rooms and only reads. The server counts include the employer's server.

| Room | Members | Homeservers | Incoming messages per day | Remote deliveries for one reply |
| --- | ---: | ---: | ---: | ---: |
| Public discussion | 8,000 | 500 | 1,000 | 499 |
| Supplier's automated status feed | 5 | 2 | 100,000 | 1 |

The supplier's feed brings in 100 times as many messages. Replying in the public room costs 499 times as many outgoing deliveries. Joining the public room likely takes more work because of the membership records, which can include former members.

For a room spanning S servers, each server normally receives each remote message once and sends each local message to S − 1 peers. If messages per day stay constant, total deliveries grow linearly with S. If each additional server brings another equally active sender, both factors grow and deliveries grow quadratically. Human attention can limit conversation volume in a busy room. Bots can keep publishing indefinitely.

These are logical message deliveries. [Federation transactions](https://spec.matrix.org/v1.20/server-server-api/#transactions) can batch events. Membership changes, receipts, typing notifications, retries, history requests and local client sync all add work. The examples don't establish a safe room size or predict CPU and storage requirements.

## Can the phone sleep through a busy room?

Yes. The homeserver still receives the supplier's 100,000 updates. With a server-side mute, the app can sleep through them and [resume sync](https://spec.matrix.org/v1.20/client-server-api/#syncing) with a limited recent timeline. Older messages can wait until the reader scrolls back. Muting alone doesn't filter an active sync.

For battery use we'd ask how often the phone has to wake. [Push rules](https://spec.matrix.org/v1.20/client-server-api/#push-notifications) let the homeserver decide when to notify a sleeping device. A room mute works even with encryption. A mention inside encrypted content is harder: the phone may have to fetch and decrypt a message just to decide whether to show an alert. The [Matrix Rust SDK notification client](https://github.com/matrix-org/matrix-rust-sdk/blob/main/crates/matrix-sdk-ui/src/notification_client.rs) can fetch just the affected room and retrieve missing keys separately.

## What if Matrix had a million servers?

The question that changed our assessment was how many of those servers would share each conversation. Take 1,000 people on separate homeservers, each sending ten messages a day in one room. Keep the same 10,000 messages and vary only the grouping:

| Disjoint groups | Deliveries across the network per day |
| --- | ---: |
| One room of 1,000 | 9,990,000 |
| Ten rooms of 100 | 990,000 |
| A hundred rooms of 10 | 90,000 |

The same distinction matters when comparing Matrix with Discord. Knowing someone belongs to 15 communities tells us very little. Which channels do they actually join, how much traffic do those channels carry, and how many other providers already participate? A million independent servers needn't all talk to one another.

## What operators can control

- [Synapse's `limit_remote_rooms`](https://element-hq.github.io/synapse/latest/usage/configuration/config_documentation.html#limit_remote_rooms) checks current state size when joining. It can catch an expensive join but won't predict a busy feed. [Partial joins](https://matrix.org/blog/2022/10/18/testing-faster-remote-room-joins/) defer membership work without reducing the subsequent stream.
- [Synapse workers](https://matrix.org/blog/2020/11/03/how-we-fixed-synapse-s-scalability/) let a provider spread work across machines under one server name. Splitting accounts across independent homeservers adds delivery destinations wherever their users share rooms.

## Evidence and reading

[Jacob, Grashöfer and Hartenstein, *A Glimpse of the Matrix* (2019)](https://arxiv.org/html/1910.06295v2) is the closest match to our question. In a July 2018 sample of 798 public rooms, 83% spanned fewer than ten servers. The rooms with the most users differed from those with the most servers. Private rooms were absent. [Section 5.2](https://arxiv.org/html/1910.06295v2#S5.SS2) explains why moving users off a dominant provider can initially increase its outgoing load. The authors measured room membership and **modelled** message traffic, assuming equal activity per user and no batching. Those percentages don't tell us today's traffic distribution.

[Li et al., *Demystifying Decentralized Matrix Communication Network* (2023)](https://doi.org/10.1109/ICPADS60453.2023.00047) is a later study of homeservers, rooms and users. For a more recent count, [MatrixRooms.info reported 20,870 discoverable federating servers on 18 December 2026](https://matrix.org/blog/2026/12/18/this-week-in-matrix-2026-12-18/). Neither a server count nor the relative popularity of Synapse and Continuwuity answers how many destinations a typical message has.

The [2014 large-room issue](https://github.com/matrix-org/matrix-spec/issues/47) concerns the cost of a state event per member. [MSC3706](https://github.com/matrix-org/matrix-spec-proposals/pull/3706) standardized support for partial joins. This is an example of concrete progress on joining large rooms, separate from distributing every subsequent message.

## Alternatives people have explored

- **Choose how to distribute messages per room.** [The Karlsruhe paper's conclusion](https://arxiv.org/html/1910.06295v2#S6) suggests direct delivery for rooms with few servers and gossip for larger ones, where peers forward messages to others. Forwarding can spread the work of a popular sender at the cost of extra hops and potentially duplicate deliveries.
- **Let a hub represent other servers.** [MSC3995, Linearized Matrix](https://github.com/matrix-org/matrix-spec-proposals/pull/3995), explores interoperability with other messaging systems. Participant servers rely on a hub for an ordered view of a room. Ordinary Matrix servers can still take part. The [Eigen server](https://github.com/matrix-org/eigen-server) demonstrates both roles. Its authors explicitly caution against production use. The draft and demo show how a different topology could work, leaving its performance at scale an open question.
- **Use relays for intermittently connected peers.** [Schichtholz et al., *ReP2P Matrix* (2024)](https://doi.org/10.1145/3694809.3700741) evaluated delivery between peers online at different times. [Matthew Hodgson's 2026 conference talk, slides 16 and 23–25](https://conference.matrix.org/slides/slides_7GYBAP.pdf) discusses full-mesh limits, relay distribution and the experimental [Neutrino](https://github.com/element-hq/neutrino) homeserver embedded in a client. The peer-to-peer work targets small meshes and disconnected operation. A relay could spread outgoing work while leaving the supplier's 100,000 daily updates for our server to process.

As of December 2026 we found no published timetable for replacing full-mesh delivery in ordinary federated rooms. The question we'd revisit is whether a proposal reduces the work of the sender, the receiver, or both.
