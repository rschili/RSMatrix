---
description: Investigate differences between Synapse and Continuwuity in the shared Matrix integration suite.
status: completed
---

# Run the same SDK scenarios on Synapse and Continuwuity

The full local run passed all 130 cases: 62 each on Synapse v1.167.1 and Continuwuity v26.11.1, including tests with a Matrix Rust SDK peer, and six OAuth cases on Synapse with MAS.

## Setup and scope

- [x] Start disposable Synapse and Continuwuity servers with `make matrix-up`. Both use `localhost` as their Matrix server name. Use them independently, with separate Desktop data and recovery files. Federation between them is out of scope.
- [x] Run the same tests with both fixtures in `make test-integration` and CI. Tests register their own users. CI needs no Desktop sample rooms.
- [x] Cover the [resume snapshot issue](../../notes/continuwuity-session-resume.md) on both servers. Check a quiet room's last rename, ordered delivery of offline messages and history across a restart.
- [x] Investigate differences and rerun the full suite. Both servers use the same scenarios and SDK code.

TUnit's `[Test, MatrixDataSource]` runs a method taking `HomeserverKind kind` once per server and includes the server in the result name. The Rust peer conversation also varies which side sends first. To isolate the unnamed-room restart test after `make matrix-up`, run:

```sh
RSMATRIX_INTEGRATION_URL=http://127.0.0.1:8008 RSMATRIX_CONTINUWUITY_INTEGRATION_URL=http://127.0.0.1:8010 dotnet run -c Release --project src/RSMatrix.IntegrationTests -- --treenode-filter '/*/*/SessionTests/Restart_NamesAnUnnamedRoomFromAvailableMembers'
```

## Cases

Test names below refer to [the integration project](../../src/RSMatrix.IntegrationTests).

### Verification and membership

- [x] `UserVerificationIntegrationTests.TwoUsers_VerifyEachOther_AcrossFreshDm_AndSignatureVisibleOnSecondDevice`: keep [the empty signatures object on new master keys](#signatures-on-new-master-keys). The original test passed on both servers.
- [x] `RoomTests.Leaving_ForgetsTheRoom`: after saving a sync position, leave two rooms, forget one and sync from that position. Synapse reported both leaves. Continuwuity reported only the room we still remembered. Its [forget handler](https://forgejo.ellis.link/continuwuation/continuwuity/src/tag/v26.11.1/src/service/rooms/state_cache/update.rs#L322) deletes the entry [sync reads](https://forgejo.ellis.link/continuwuation/continuwuity/src/tag/v26.11.1/src/api/client/sync/v3/mod.rs#L322). `LeaveAsync` now waits for sync before forgetting. The unit test checks the order and the integration test passed on both servers.
- [x] `SessionTests.Restart_NamesAnUnnamedRoomFromAvailableMembers`: both servers list Alice in `m.heroes`. Only Synapse supplies her membership on resume. In an ordinary unnamed room accept the Matrix ID when her membership is missing and check that loading members restores her name. [Request comparison and decision](../../notes/continuwuity-session-resume.md#unnamed-rooms).
- [x] `DirectRoomTests.AcceptingADirectInvite_RecordsItInMDirect_ForEveryDevice` checks the other user's ID and global profile after resume. Desktop's `DirectProfileTests` cover global names and avatars in one-to-one DMs, explicit room details, member and ID fallbacks, and lookup on opening the conversation. No persistent cache or extra startup sync.
- [x] `RoomTests.UpgradedRoom_NamesItsReplacement_AndJoiningItHidesTheOldRoom`: [Matrix v1.20](https://spec.matrix.org/v1.20/client-server-api/#room-upgrades) describes separate steps. [Continuwuity](https://forgejo.ellis.link/continuwuation/continuwuity/src/tag/v26.11.1/src/api/client/room/upgrade.rs#L559) sends the tombstone before raising the old room's default power level for sending. Both servers restricted Bob in focused runs. The test now waits for the power level change if Bob can still send when the tombstone arrives. It still checks Bob's permissions, joining the replacement and hiding the old room.

### Messages, filters and receipts

- [x] `MessageTests.TransactionId_ComesBack_ToTheSender_ButNotToOtherUsers`: both servers returned the ID to the sending device and omitted it for Bob. Only Continuwuity returned it to Alice's second device. Its [unsigned event builder](https://forgejo.ellis.link/continuwuation/continuwuity/src/tag/v26.11.1/src/core/matrix/pdu/unsigned.rs#L70) compares user IDs only. The SDK passes through the server's value. The test accepts either result on the second device and passed on both servers.
- [x] `ReadStateTests.Typing_ComesThrough_UnlessLeftOut`: both servers stored the [type exclusions](https://github.com/matrix-org/matrix-spec/blob/v1.20/data/api/client-server/definitions/event_filter.yaml#L32). With that filter ID, Continuwuity still sent typing and presence events on initial and incremental sync. Its [ephemeral event builder](https://forgejo.ellis.link/continuwuation/continuwuity/src/tag/v26.11.1/src/api/client/sync/v3/joined.rs#L146) collects typing and receipts without checking excluded types. The SDK now enforces `OptionalUpdates` for all three when reading sync. Unit tests cover unwanted events and the unchanged integration test passed on both servers.
- [x] `ReadStateTests.Counts_FollowTheReadReceipt`: in a room with 14 members, 12 of 15 overlapping sends and syncs on Continuwuity delivered the mention with the previous counts. The next incremental sync omitted counts. A fresh sync had the right values. Continuwuity [inserts the event before counting notifications](https://forgejo.ellis.link/continuwuation/continuwuity/src/tag/v26.11.1/src/service/rooms/timeline/append.rs#L350). Check exact counts on login after sending, then check live unread changes for public and private receipts.
- [x] `ReadStateTests.Threads_ListRepliesAndSendThreadedReceipts`: wait for the reply itself. Both servers listed the thread and delivered Bob's threaded receipt to Alice.
- [x] `ReadStateTests.Threads_MainReadPreservesUnreadThreads_PagingParticipatedAndResume`: with [thread counts enabled](https://github.com/matrix-org/matrix-spec/blob/v1.20/data/api/client-server/sync.yaml#L322), Synapse counted one main message and two separate replies. Continuwuity counted all three together and [returned no thread counts](https://forgejo.ellis.link/continuwuation/continuwuity/src/tag/v26.11.1/src/api/client/sync/v3/joined.rs#L116). Reading the main timeline cleared all three there. Check that any separate counts survive main read and resume. Both servers paged through both roots and kept main and thread receipts separate.

Continuwuity [ignores `include=participated`](https://forgejo.ellis.link/continuwuation/continuwuity/src/tag/v26.11.1/src/service/rooms/threads/mod.rs#L223) and [sets participation to true](https://forgejo.ellis.link/continuwuation/continuwuity/src/tag/v26.11.1/src/service/rooms/threads/mod.rs#L198) even for a reader who never replied. Desktop's “My threads” can therefore include other threads. Check that Bob's thread appears. SDK unit tests cover the filter request and independent clearing of thread counts. The SDK uses the server's results because local history can be incomplete.

### Spaces and media

- [x] `SpaceTests.SpaceHierarchy_PagesWithSuggestedFilter_RestrictedJoinRuleChanges_AndExternalChild`: Continuwuity [ignores the page limit](https://forgejo.ellis.link/continuwuation/continuwuity/src/tag/v26.11.1/src/api/client/space.rs#L18). Follow any continuation tokens and check all four descendants, their links, suggested filtering and restricted join rules. `BrowseSpace_PaginatesAndResolvesParentLinksAcrossPages` covers pagination directly.
- [x] `MediaTests.Attachments_Download_Plain_Encrypted_AndAsThumbnails`: both servers returned plain files, thumbnails and encrypted attachments. For two [valid](https://github.com/matrix-org/matrix-spec/blob/v1.20/content/client-server-api/modules/content_repo.md#L43) but absent local IDs, Synapse returned `404 M_NOT_FOUND` for downloads and thumbnails. Continuwuity [maps lookup errors](https://forgejo.ellis.link/continuwuation/continuwuity/src/tag/v26.11.1/src/api/client/media.rs#L143) to `400 M_UNKNOWN`. Keep surfacing unknown errors. The SDK unit test `ClientCalls_ReturnNull_WhenTheServerHasNoFile` checks both missing results with `404`.

### Signatures on new master keys

Both users confirmed the emojis and saw each other as verified locally. The signature upload reported no failures. Immediately afterwards Alice's first device queried both identities via `/keys/query`. Synapse returned Alice's valid signature on Bob's master key. Continuwuity returned Bob's key without a `signatures` field. A fresh verified device of Alice saw the same difference after sending in the encrypted DM. Both devices could retrieve Alice's user-signing key.

Matrix v1.20 makes [`signatures` optional on a master key](https://github.com/matrix-org/matrix-spec/blob/v1.20/data/api/client-server/definitions/cross_signing_key.yaml#L42). [Cross-signing](https://spec.matrix.org/v1.20/client-server-api/#cross-signing) allows Alice to see her own user-signing signatures. Continuwuity v26.11.1 [stores the uploaded master key as received](https://forgejo.ellis.link/continuwuation/continuwuity/src/tag/v26.11.1/src/service/users/keys.rs#L285). Later, [`sign_key`](https://forgejo.ellis.link/continuwuation/continuwuity/src/tag/v26.11.1/src/service/users/keys.rs#L370) requires an existing `signatures` object. The [upload handler](https://forgejo.ellis.link/continuwuation/continuwuity/src/tag/v26.11.1/src/api/client/keys.rs#L332) skips the error and returns an empty success response. The [Matrix Rust SDK](https://github.com/matrix-org/matrix-rust-sdk/blob/760b18645/crates/matrix-sdk-crypto/src/olm/signing/mod.rs#L602) signs the master key with the creating device, so the object is already present.

With `signatures: {}` on the initial master key upload, both devices retrieved Alice's valid signature on both servers. The original test passed unchanged. This only helps when the **target** master key was uploaded with the field. It cannot recover signatures already dropped or repair previously published keys. Keep verification checks unchanged and avoid automatic identity resets.

### Test inputs and timing

- [x] `RoomDiscoveryTests.RoomPreview_AndKnocking_FullFlow`: under load Synapse returned the name before the member count. Wait for both before checking the preview.
- [x] `PresenceTests.PresenceAndStatus_ReachOthersAndOurselves_AndAwayStaysAcrossSyncs`: the test stalled waiting for a member count on Continuwuity. Start checking presence once Bob has joined.

- [x] `SessionTests.Register_CreatesAccount_PersistsSession_AndMapsErrors`: Synapse accepts open registration; the Continuwuity release image requires a challenge. The fixture supplies the configured token when required. Discovery, duplicate and invalid names, session persistence, resume and logout passed on both.
- [x] `RoomTests.FirstSync_FillsRooms_ThenChangesComeAsUpdates`: Continuwuity adds a suffix to new display names. The fixture sets Alice's display name explicitly before room creation. The name and subsequent room and membership changes passed on both.
