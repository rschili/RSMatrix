---
description: Investigate differences between Synapse and Continuwuity in the shared Matrix integration suite.
status: active
---

# Run the same SDK scenarios on Synapse and Continuwuity

We want to find assumptions that only hold on one homeserver before they affect users. Run every non-OAuth integration test on both servers locally and in CI, including tests with a Matrix Rust SDK peer. Keep browser and device authorization tests on Synapse with MAS.

## Setup and scope

- [x] Start disposable Synapse and Continuwuity servers with `make matrix-up`. Both use `localhost` as their Matrix server name. Use them independently, with separate Desktop data and recovery files. Federation between them is out of scope.
- [x] Run the same tests with both fixtures in `make test-integration` and CI. Tests register their own users. CI needs no Desktop sample rooms.
- [x] Cover the [resume snapshot issue](../notes/continuwuity-session-resume.md) on both servers. Check a quiet room's last rename, ordered delivery of offline messages and history across a restart.
- [ ] Resolve each difference below. Keep both runs visible and check failures on either server. Run the full suite again after fixing the first failing assertion in a scenario; later checks may expose further differences.

The latest full run with the existing Rust peer passed 56 of 62 non-OAuth cases on Continuwuity v26.11.1, 62 of 62 on Synapse v1.167.1 and all six OAuth cases. The six failures cover transaction IDs, the intermittent mention count timeout, both thread scenarios, space hierarchy and missing media.

TUnit's `[Test, MatrixDataSource]` runs a method taking `HomeserverKind kind` once per server and includes the server in the result name. The Rust peer conversation also varies which side sends first. To isolate the unnamed-room restart test after `make matrix-up`, run:

```sh
RSMATRIX_INTEGRATION_URL=http://127.0.0.1:8008 RSMATRIX_CONTINUWUITY_INTEGRATION_URL=http://127.0.0.1:8010 dotnet run -c Release --project src/RSMatrix.IntegrationTests -- --treenode-filter '/*/*/SessionTests/Restart_NamesAnUnnamedRoomFromAvailableMembers'
```

## How to decide each case

1. Reproduce the case alone on both servers, then in the full run if timing or shared data might matter. Identify the first differing request, response or SDK update. For timeouts, identify the condition that never became true. Keep credentials, event contents and private logs out of the plan.
2. Check the fixture first: explicit inputs, configured capabilities, default profile data, room version and ordering of async operations. Compare what the SDK promises with what the test asserts.
3. When protocol behaviour matters, check the [Matrix v1.20 client-server specification](https://spec.matrix.org/v1.20/client-server-api/) and relevant room version, including endpoint schemas. Distinguish required behaviour from optional features and implementation choices. When unclear, compare the [Matrix Rust SDK](https://github.com/matrix-org/matrix-rust-sdk) or run a focused peer scenario. Record the revision and what it tells us. A second implementation is evidence, not the specification.
4. Record the evidence, decision and regression check under the case. Fix the SDK, fixture or expectation where appropriate. For a server issue, prepare a minimal reproducer and decide whether a client workaround is justified. Discuss any weaker guarantee, server-specific exception or upstream report before adopting it.

## Cases

Test names below refer to [the integration project](../src/RSMatrix.IntegrationTests). Start with verification and membership changes, then the remaining cases. No estimate until we understand their causes.

### Verification and membership

- [x] `UserVerificationIntegrationTests.TwoUsers_VerifyEachOther_AcrossFreshDm_AndSignatureVisibleOnSecondDevice`: keep [the empty signatures object on new master keys](#signatures-on-new-master-keys). The original test passed on both servers.
- [x] `RoomTests.Leaving_ForgetsTheRoom`: after saving a sync position, leave two rooms, forget one and sync from that position. Synapse reported both leaves. Continuwuity reported only the room we still remembered. Its [forget handler](https://forgejo.ellis.link/continuwuation/continuwuity/src/tag/v26.11.1/src/service/rooms/state_cache/update.rs#L322) deletes the entry [sync reads](https://forgejo.ellis.link/continuwuation/continuwuity/src/tag/v26.11.1/src/api/client/sync/v3/mod.rs#L322). `LeaveAsync` now waits for sync before forgetting. The unit test checks the order and the integration test passed on both servers.
- [x] `SessionTests.Restart_NamesAnUnnamedRoomFromAvailableMembers`: both servers list Alice in `m.heroes`. Only Synapse supplies her membership on resume. In an ordinary unnamed room accept the Matrix ID when her membership is missing and check that loading members restores her name. [Request comparison and decision](../notes/continuwuity-session-resume.md#unnamed-rooms).
- [x] `DirectRoomTests.AcceptingADirectInvite_RecordsItInMDirect_ForEveryDevice` checks the other user's ID and global profile after resume. Desktop's `DirectProfileTests` cover global names and avatars in one-to-one DMs, explicit room details, member and ID fallbacks, and lookup on opening the conversation. No persistent cache or extra startup sync.
- [x] `RoomTests.UpgradedRoom_NamesItsReplacement_AndJoiningItHidesTheOldRoom`: [Matrix v1.20](https://spec.matrix.org/v1.20/client-server-api/#room-upgrades) describes separate steps. [Continuwuity](https://forgejo.ellis.link/continuwuation/continuwuity/src/tag/v26.11.1/src/api/client/room/upgrade.rs#L559) sends the tombstone before raising the old room's default power level for sending. Both servers restricted Bob in focused runs. The test now waits for the power level change if Bob can still send when the tombstone arrives. It still checks Bob's permissions, joining the replacement and hiding the old room.

### Messages, filters and receipts

- [ ] `MessageTests.TransactionId_ComesBack_OnlyToTheSendingDevice`: a different device of the sender received the transaction ID. Compare the sending device, a second device and another account. Check what the SDK and Desktop use to match a local echo.
- [x] `ReadStateTests.Typing_ComesThrough_UnlessLeftOut`: both servers stored the [type exclusions](https://github.com/matrix-org/matrix-spec/blob/v1.20/data/api/client-server/definitions/event_filter.yaml#L32). With that filter ID, Continuwuity still sent typing and presence events on initial and incremental sync. Its [ephemeral event builder](https://forgejo.ellis.link/continuwuation/continuwuity/src/tag/v26.11.1/src/api/client/sync/v3/joined.rs#L146) collects typing and receipts without checking excluded types. The SDK now enforces `OptionalUpdates` for all three when reading sync. Unit tests cover unwanted events and the unchanged integration test passed on both servers.
- [ ] `ReadStateTests.Counts_FollowTheReadReceipt`: after two passing runs, the latest run timed out again waiting for Bob's first mention count to become one. Compare notification updates with the order in which the test reads them.
- [ ] `ReadStateTests.Threads_ListUnreadCountsAndThreadedReceipts`: timed out waiting for a nonzero notification count on the first thread. Compare the requested thread notifications and the raw counts. Then check thread listing and receipts.
- [ ] `ReadStateTests.Threads_MainReadPreservesUnreadThreads_PagingParticipatedAndResume`: timed out waiting for three notifications in total and one in each thread. After resolving that, check main versus thread receipts, pagination, participation and resume separately.

### Spaces and media

- [ ] `SpaceTests.SpaceHierarchy_PagesWithSuggestedFilter_RestrictedJoinRuleChanges_AndExternalChild`: the hierarchy fit in one page despite the requested limit. Compare returned children, depth and continuation tokens. Check the suggested filter and restricted joins independently of pagination.
- [ ] `MediaTests.Attachments_Download_Plain_Encrypted_AndAsThumbnails`: a deliberately missing media ID returned HTTP 400 `M_UNKNOWN` where the test expected a missing result. Check whether the test ID is valid, what the specification requires and which errors the SDK should surface. Keep checking successful downloads, thumbnails and encrypted files.

### Signatures on new master keys

Both users confirmed the emojis and saw each other as verified locally. The signature upload reported no failures. Immediately afterwards Alice's first device queried both identities via `/keys/query`. Synapse returned Alice's valid signature on Bob's master key. Continuwuity returned Bob's key without a `signatures` field. A fresh verified device of Alice saw the same difference after sending in the encrypted DM. Both devices could retrieve Alice's user-signing key.

Matrix v1.20 makes [`signatures` optional on a master key](https://github.com/matrix-org/matrix-spec/blob/v1.20/data/api/client-server/definitions/cross_signing_key.yaml#L42). [Cross-signing](https://spec.matrix.org/v1.20/client-server-api/#cross-signing) allows Alice to see her own user-signing signatures. Continuwuity v26.11.1 [stores the uploaded master key as received](https://forgejo.ellis.link/continuwuation/continuwuity/src/tag/v26.11.1/src/service/users/keys.rs#L285). Later, [`sign_key`](https://forgejo.ellis.link/continuwuation/continuwuity/src/tag/v26.11.1/src/service/users/keys.rs#L370) requires an existing `signatures` object. The [upload handler](https://forgejo.ellis.link/continuwuation/continuwuity/src/tag/v26.11.1/src/api/client/keys.rs#L332) skips the error and returns an empty success response. The [Matrix Rust SDK](https://github.com/matrix-org/matrix-rust-sdk/blob/760b18645/crates/matrix-sdk-crypto/src/olm/signing/mod.rs#L602) signs the master key with the creating device, so the object is already present.

With `signatures: {}` on the initial master key upload, both devices retrieved Alice's valid signature on both servers. The original test passed unchanged. This only helps when the **target** master key was uploaded with the field. It cannot recover signatures already dropped or repair previously published keys. Keep verification checks unchanged and avoid automatic identity resets.

### Resolved test inputs

- [x] `SessionTests.Register_CreatesAccount_PersistsSession_AndMapsErrors`: Synapse accepts open registration; the Continuwuity release image requires a challenge. The fixture supplies the configured token when required. Discovery, duplicate and invalid names, session persistence, resume and logout passed on both.
- [x] `RoomTests.FirstSync_FillsRooms_ThenChangesComeAsUpdates`: Continuwuity adds a suffix to new display names. The fixture sets Alice's display name explicitly before room creation. The name and subsequent room and membership changes passed on both.
