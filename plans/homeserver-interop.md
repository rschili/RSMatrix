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

The first exploratory run on Continuwuity v26.11.1 passed 50 of 62 non-OAuth cases. The full run with explicit test profiles and registration settings passed 52 of 62 on Continuwuity, 62 of 62 on Synapse v1.167.1 and all six OAuth cases. The cases below include intermittent failures across runs. They describe observations on these configurations; we still need to determine the cause.

TUnit's `[Test, MatrixDataSource]` runs a method taking `HomeserverKind kind` once per server and includes the server in the result name. The Rust peer conversation also varies which side sends first. To isolate the unnamed-room restart test after `make matrix-up`, run:

```sh
RSMATRIX_INTEGRATION_URL=http://127.0.0.1:8008 RSMATRIX_CONTINUWUITY_INTEGRATION_URL=http://127.0.0.1:8010 dotnet run -c Release --project src/RSMatrix.IntegrationTests -- --treenode-filter '/*/*/SessionTests/Restart_KeepsTheNameOfAnUnnamedRoom'
```

## How to decide each case

1. Reproduce the case alone on both servers, then in the full run if timing or shared data might matter. Identify the first differing request, response or SDK update. For timeouts, identify the condition that never became true. Keep credentials, event contents and private logs out of the plan.
2. Check the fixture first: explicit inputs, configured capabilities, default profile data, room version and ordering of async operations. Compare what the SDK promises with what the test asserts.
3. When protocol behaviour matters, check the [Matrix v1.20 client-server specification](https://spec.matrix.org/v1.20/client-server-api/) and relevant room version, including endpoint schemas. Distinguish required behaviour from optional features and implementation choices. When unclear, compare the [Matrix Rust SDK](https://github.com/matrix-org/matrix-rust-sdk) or run a focused peer scenario. Record the revision and what it tells us. A second implementation is evidence, not the specification.
4. Record the evidence, decision and regression check under the case. Fix the SDK, fixture or expectation where appropriate. For a server issue, prepare a minimal reproducer and decide whether a client workaround is justified. Discuss any weaker guarantee, server-specific exception or upstream report before adopting it.

## Cases

Test names below refer to [the integration project](../src/RSMatrix.IntegrationTests). Start with verification and membership changes, then the remaining cases. No estimate until we understand their causes.

### Verification and membership

- [ ] `UserVerificationIntegrationTests.TwoUsers_VerifyEachOther_AcrossFreshDm_AndSignatureVisibleOnSecondDevice`: Alice's second device did not show Bob as verified. Distinguish publication and retrieval of the signature from when the SDK refreshes trust. Check both devices after a fresh login and after sync.
- [ ] `RoomTests.Leaving_ForgetsTheRoom`: `LeaveAsync` timed out waiting for the client to observe the leave in the exploratory run but passed in both full runs. Check the response to leave and the subsequent sync before investigating forget.
- [ ] `SessionTests.Restart_KeepsTheNameOfAnUnnamedRoom`: setting Alice's display name explicitly removed the registration suffix from the comparison. The initial name is correct, but after restart Bob sees Alice's full Matrix ID. Compare `m.heroes` and the membership events available with lazy loading and a one-event timeline. Check the SDK's display name fallback. This differs from losing all room state.
- [ ] `RoomTests.UpgradedRoom_NamesItsReplacement_AndJoiningItHidesTheOldRoom`: the old room still allowed sending according to SDK permissions. Compare power levels, the acting user's role and the tombstone before assuming an upgrade makes the old room read-only.

### Messages, filters and receipts

- [ ] `MessageTests.TransactionId_ComesBack_OnlyToTheSendingDevice`: a different device of the sender received the transaction ID. Compare the sending device, a second device and another account. Check what the SDK and Desktop use to match a local echo.
- [ ] `ReadStateTests.Typing_ComesThrough_UnlessLeftOut`: a client excluding typing still listed a typing user. Check the uploaded filter, its use on initial and incremental sync and the returned ephemeral events.
- [ ] `ReadStateTests.Counts_FollowTheReadReceipt`: the latest run timed out waiting for Bob's first mention count to become one. Earlier runs passed. Compare notification updates with the order in which the test reads them.
- [ ] `ReadStateTests.Threads_ListUnreadCountsAndThreadedReceipts`: timed out waiting for a nonzero notification count on the first thread. Compare the requested thread notifications and the raw counts. Then check thread listing and receipts.
- [ ] `ReadStateTests.Threads_MainReadPreservesUnreadThreads_PagingParticipatedAndResume`: timed out waiting for three notifications in total and one in each thread. After resolving that, check main versus thread receipts, pagination, participation and resume separately.

### Spaces and media

- [ ] `SpaceTests.SpaceHierarchy_PagesWithSuggestedFilter_RestrictedJoinRuleChanges_AndExternalChild`: the hierarchy fit in one page despite the requested limit. Compare returned children, depth and continuation tokens. Check the suggested filter and restricted joins independently of pagination.
- [ ] `MediaTests.Attachments_Download_Plain_Encrypted_AndAsThumbnails`: a deliberately missing media ID returned HTTP 400 `M_UNKNOWN` where the test expected a missing result. Check whether the test ID is valid, what the specification requires and which errors the SDK should surface. Keep checking successful downloads, thumbnails and encrypted files.

### Resolved test inputs

- [x] `SessionTests.Register_CreatesAccount_PersistsSession_AndMapsErrors`: Synapse accepts open registration; the Continuwuity release image requires a challenge. The fixture supplies the configured token when required. Discovery, duplicate and invalid names, session persistence, resume and logout passed on both.
- [x] `RoomTests.FirstSync_FillsRooms_ThenChangesComeAsUpdates`: Continuwuity adds a suffix to new display names. The fixture sets Alice's display name explicitly before room creation. The name and subsequent room and membership changes passed on both.
