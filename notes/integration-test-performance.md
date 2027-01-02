# Integration test runtime

Three consecutive local runs of all 132 cases took 21.5–22.0 seconds, down from 33–64 seconds with the same warm builds. Compare the last tests to finish as well as individual durations. Most tests overlap. `make test-integration` writes a TRX with start and end times. The runner also accepts `--show-slowest-tests 5`.

## Parallelism and setup

On a 32-thread machine, TUnit ran up to 60 Synapse cases together. Limiting the suite to 12 concurrent tests brought median Synapse `createRoom` time from 3 seconds to 0.45 seconds and `join` from 1.09 seconds to 0.15 seconds. The Rust peer's device verification takes about 12–14 seconds even under light load. Scheduling Rust tests first lets that time overlap with other cases. The Makefile and CI pass the same limit.

The fixture uses the first session returned by registration for both HTTP users and syncing clients. Tests still use separate accounts and log in again for additional devices and login coverage. In two instrumented runs of the same 132 cases, requests through the fixture fell from about 9,400 to 8,400 across the two password servers. Requests to `/login` fell from 278 to 76 per server, including login discovery. Totals vary with sync timing and exclude the Rust peer's own traffic.

## Waiting for sync

On Continuwuity, changing Alice's status and then her presence could each leave both clients waiting for a 30-second `/sync` to return. `PresenceTests` had taken 32–63 seconds. Bob now sends a message after each change to wake both syncs. This checks delivery during room activity and that Alice stays away after sending her own message. It doesn't check whether presence alone wakes a quiet room.

The 90-second timeout in `MessageTests.TransactionId_ComesBack_ToTheSender_ButNotToOtherUsers` occurred in `CreateRoomAsync` waiting for the room in sync, before sending a message. A separate timeout in the thread test waited for Bob's reactions. During profiling, `RoomKey_RotatesAfterConfiguredMessageCount` timed out waiting for its setup ping while both clients continued syncing. Encrypted room setup now waits for the join update directly. We haven't established a common cause or proved that lower concurrency prevents these timeouts.

`NewDevice_RestoresEncryptedHistoryFromKeyBackup` timed out on Continuwuity in CI while Carol waited for the invitation, before sending the first message. The cause of the missed update is unknown. For this test Carol can join the private room by ID once Bob has created it with her invitation. Wait for Bob’s sync to show her join before he sends. Separate room tests cover invitation delivery and acceptance.

In `EncryptedConversation_WithMatrixRustSdk` (Bob first), wait for Bob's sync to show the Rust peer joined. On Synapse, Bob can cache an empty device list for the invited peer before it logs in. Alice can see three joined members while Bob still has that empty list. Delaying Bob's next device-list update reproduced the missing room key: Bob sent the encrypted event without sending a key and the peer exited immediately. Waiting for Bob to observe the peer's join passed with the same delay. The peer sets up cross-signing before joining, and RSMatrix handles device-list changes before publishing room updates. Other encrypted conversation tests generally set up devices before creating the room.

`DeviceVerification_WithMatrixRustSdk` can fail with `unknown verification request` on either server. The three-second wait after login gives the Rust peer time to start syncing, but the new device has no published keys yet. A `/keys/query` from the registration session found no keys immediately before verification on either server, even after three seconds. [RequestOwnDeviceVerificationAsync](../src/RSMatrix/Crypto/EncryptionEngine.Verification.cs) publishes them before sending the request. The same query found them on both servers immediately after that call returned. Removing the delay reproduced the [Rust SDK device-list race](https://github.com/matrix-org/matrix-rust-sdk/issues/5007) on both servers. The event handler gets the event even if the Rust verification machine discarded it. Waiting for the peer’s emoji line first surfaced the exit in under two seconds instead of waiting for the fixture deadline.

Keep the existing startup delay and accept the occasional failure until the Rust SDK fixes the race. Waiting longer before requesting verification cannot make unpublished keys visible. A backgrounded Element X client can also miss the first request.

`NewDevice_ReceivesCurrentKey_CantReadOlderHistory_AndLeaveRotatesKey` needs a readable message before the one the new device can't decrypt. Without it, fetching history on both servers reported a decryption issue for the old message. The test checks that history reaches the earlier plaintext and skips the unreadable message. A decryption failure on initial sync is silent; explicitly loading older events can report it.
