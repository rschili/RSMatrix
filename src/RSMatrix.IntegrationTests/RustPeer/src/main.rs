#![recursion_limit = "256"]
//! Interop peer for RSMatrix encryption tests. Logs in, joins a room and talks to a user whose name starts with bob:
//! - optionally sends "rust says <marker>" first,
//! - answers "bob says <marker>" with "rust echo: bob says <marker>",
//! - exits 0 when bob sends "bob ack <marker>", 1 on timeout.
//! With `verify` as the first argument it plays an already verified device instead: it creates the account's
//! cross-signing identity, waits for a verification request from another device of the same user, accepts it,
//! starts SAS like Element X does, prints the emojis, confirms them and keeps syncing so it can hand over secrets.
//! With `request` as the first argument it plays a new login of an existing account, as Element X does after signing
//! in: it asks the account's verified devices to verify it, starts SAS once one accepted, prints the emojis, confirms
//! them and waits until it received the account's private cross-signing keys.
//! It follows the spec's recommendation strictly: it cross-signs itself (the user must be new), shares keys only
//! with cross-signed devices and only decrypts messages from them. So bob's device must be cross-signed too.
use std::{env, process::exit, time::Duration};

use matrix_sdk::{
    config::SyncSettings,
    encryption::{verification::SasState, EncryptionSettings},
    ruma::{
        events::{
            key::verification::request::ToDeviceKeyVerificationRequestEvent,
            room::{
                encrypted::OriginalSyncRoomEncryptedEvent,
                message::{MessageType, OriginalSyncRoomMessageEvent, RoomMessageEventContent},
            },
        },
        OwnedRoomId,
    },
    Client, Room,
};
use matrix_sdk_base::crypto::{CollectStrategy, DecryptionSettings, TrustRequirement};
use tokio::sync::mpsc;

#[tokio::main]
async fn main() -> anyhow::Result<()> {
    tracing_subscriber::fmt()
        .with_env_filter(env::var("RUST_LOG").unwrap_or_else(|_| "warn".into()))
        .with_writer(std::io::stderr)
        .init();
    let args: Vec<String> = env::args().collect();
    if args.len() == 5 && args[1] == "verify" {
        return verify(&args[2], &args[3], &args[4]).await;
    }
    if args.len() == 5 && args[1] == "request" {
        return request(&args[2], &args[3], &args[4]).await;
    }
    if args.len() != 7 {
        eprintln!("usage: rust-peer <homeserver> <user> <password> <room_id> <marker> <rust-first|bob-first>");
        eprintln!("       rust-peer verify <homeserver> <user> <password>");
        eprintln!("       rust-peer request <homeserver> <user> <password>");
        exit(2);
    }
    let (homeserver, user, password, marker, mode) =
        (&args[1], &args[2], &args[3], args[5].clone(), &args[6]);
    let room_id: OwnedRoomId = args[4].as_str().try_into()?;

    let client = Client::builder()
        .homeserver_url(homeserver)
        .with_encryption_settings(EncryptionSettings { auto_enable_cross_signing: true, ..Default::default() })
        .with_room_key_recipient_strategy(CollectStrategy::IdentityBasedStrategy)
        .with_decryption_settings(DecryptionSettings { sender_device_trust_requirement: TrustRequirement::CrossSigned })
        .build()
        .await?;
    client.matrix_auth().login_username(user, password).initial_device_display_name("rust interop peer").await?;
    println!("logged in as {user}, device {}", client.device_id().unwrap());
    client.encryption().wait_for_e2ee_initialization_tasks().await;
    // The local copy of our own device only shows the new signature after the next key query,
    // so check that the identity exists. Bob only reads us if the signature really arrived.
    if !client.encryption().cross_signing_status().await.is_some_and(|status| status.is_complete()) {
        eprintln!("INTEROP FAILED: could not create a cross-signing identity; the peer needs a new user");
        exit(1);
    }

    // Unbounded: matrix-sdk awaits event handlers during sync, so a full channel would stall it.
    let (done_tx, mut done_rx) = mpsc::unbounded_channel::<Result<(), String>>();
    let ack = format!("bob ack {marker}");
    let bob_says = format!("bob says {marker}");
    let tx = done_tx.clone();
    let target = room_id.clone();
    client.add_event_handler(move |event: OriginalSyncRoomMessageEvent, room: Room| {
        let (ack, bob_says, tx, target) = (ack.clone(), bob_says.clone(), tx.clone(), target.clone());
        async move {
            let MessageType::Text(text) = &event.content.msgtype else { return };
            if room.room_id() != target || !event.sender.localpart().starts_with("bob") {
                return;
            }
            println!("received from bob: {}", text.body);
            if text.body == bob_says {
                let reply = format!("rust echo: {}", text.body);
                // Don't block sync processing while sending.
                tokio::spawn(async move {
                    if let Err(e) = room.send(RoomMessageEventContent::text_plain(reply)).await {
                        let _ = tx.send(Err(format!("send failed: {e}")));
                    }
                });
            } else if text.body == ack {
                let _ = tx.send(Ok(()));
            }
        }
    });
    let tx = done_tx.clone();
    let target = room_id.clone();
    client.add_event_handler(move |event: OriginalSyncRoomEncryptedEvent, room: Room| {
        let (tx, target) = (tx.clone(), target.clone());
        async move {
            // Event handlers only see encrypted events that could not be decrypted.
            // Older rooms from previous runs are expected to be undecryptable for this new device.
            if room.room_id() == target {
                let _ = tx.send(Err(format!("could not decrypt {} from {}", event.event_id, event.sender)));
            }
        }
    });

    client.sync_once(SyncSettings::default()).await?;
    let room = client.join_room_by_id(&room_id).await?;
    println!("joined {room_id}");
    let sync_client = client.clone();
    tokio::spawn(async move { sync_client.sync(SyncSettings::default()).await });

    if mode == "rust-first" {
        // Wait until the room's encryption state is known, so the message is never sent in plaintext.
        let room = wait_until_encrypted(&client, &room).await?;
        room.send(RoomMessageEventContent::text_plain(format!("rust says {marker}"))).await?;
        println!("sent rust says {marker}");
    }

    match tokio::time::timeout(Duration::from_secs(60), done_rx.recv()).await {
        Ok(Some(Ok(()))) => {
            println!("INTEROP OK");
            Ok(())
        }
        Ok(Some(Err(error))) => {
            eprintln!("INTEROP FAILED: {error}");
            exit(1)
        }
        _ => {
            eprintln!("INTEROP FAILED: timeout");
            exit(1)
        }
    }
}

async fn wait_until_encrypted(client: &Client, room: &Room) -> anyhow::Result<Room> {
    for _ in 0..100 {
        if let Some(room) = client.get_room(room.room_id()) {
            if room.latest_encryption_state().await?.is_encrypted() {
                return Ok(room);
            }
        }
        tokio::time::sleep(Duration::from_millis(200)).await;
    }
    anyhow::bail!("room never became encrypted")
}

/// Verifies the next device of the same user that asks, then keeps syncing until it is killed.
async fn verify(homeserver: &str, user: &str, password: &str) -> anyhow::Result<()> {
    let client = Client::builder()
        .homeserver_url(homeserver)
        .with_encryption_settings(EncryptionSettings { auto_enable_cross_signing: true, ..Default::default() })
        .build()
        .await?;
    client.matrix_auth().login_username(user, password).initial_device_display_name("rust interop peer").await?;
    client.encryption().wait_for_e2ee_initialization_tasks().await;
    if !client.encryption().cross_signing_status().await.is_some_and(|status| status.is_complete()) {
        eprintln!("INTEROP FAILED: could not create a cross-signing identity; the peer needs a new user");
        exit(1);
    }
    println!("cross-signed device {}, waiting for a verification request", client.device_id().unwrap());

    let (request_tx, mut request_rx) = mpsc::unbounded_channel::<ToDeviceKeyVerificationRequestEvent>();
    client.add_event_handler(move |event: ToDeviceKeyVerificationRequestEvent| {
        let request_tx = request_tx.clone();
        async move {
            let _ = request_tx.send(event);
        }
    });
    let sync_client = client.clone();
    tokio::spawn(async move { sync_client.sync(SyncSettings::default()).await });

    let Ok(Some(event)) = tokio::time::timeout(Duration::from_secs(60), request_rx.recv()).await else {
        eprintln!("INTEROP FAILED: no verification request");
        exit(1);
    };
    println!("verification request from device {}", event.content.from_device);
    let Some(request) = client.encryption().get_verification_request(&event.sender, &event.content.transaction_id).await
    else {
        eprintln!("INTEROP FAILED: unknown verification request");
        exit(1);
    };
    request.accept().await?;
    // Either side may start; the SDK resolves a double start.
    request.start_sas().await?;

    let flow_id = request.flow_id().to_owned();
    let mut accepted = false;
    let mut confirmed = false;
    for _ in 0..600 {
        if let Some(cancel) = request.cancel_info() {
            eprintln!("INTEROP FAILED: verification cancelled: {} {}", cancel.cancel_code().as_str(), cancel.reason());
            exit(1);
        }
        if let Some(sas) = client.encryption().get_verification(&event.sender, &flow_id).await.and_then(|v| v.sas()) {
            match sas.state() {
                SasState::Started { .. } if !accepted => {
                    accepted = true;
                    sas.accept().await?;
                }
                SasState::KeysExchanged { .. } if !confirmed => {
                    let emojis = sas.emoji().expect("emoji SAS");
                    let names: Vec<&str> = emojis.iter().map(|e| e.description).collect();
                    println!("emojis: {}", names.join(", "));
                    confirmed = true;
                    sas.confirm().await?;
                }
                SasState::Done { .. } => {
                    println!("VERIFIED");
                    // Keep syncing, so the other device gets the secrets it asks for.
                    tokio::time::sleep(Duration::from_secs(60)).await;
                    return Ok(());
                }
                SasState::Cancelled(cancel) => {
                    eprintln!("INTEROP FAILED: SAS cancelled: {} {}", cancel.cancel_code().as_str(), cancel.reason());
                    exit(1);
                }
                _ => {}
            }
        }
        tokio::time::sleep(Duration::from_millis(100)).await;
    }
    eprintln!("INTEROP FAILED: verification timeout");
    exit(1)
}

/// Asks the account's verified devices to verify this new login, then waits for the account's private keys.
async fn request(homeserver: &str, user: &str, password: &str) -> anyhow::Result<()> {
    let client = Client::builder().homeserver_url(homeserver).build().await?;
    client.matrix_auth().login_username(user, password).initial_device_display_name("rust interop peer").await?;
    client.encryption().wait_for_e2ee_initialization_tasks().await;
    let sync_client = client.clone();
    tokio::spawn(async move { sync_client.sync(SyncSettings::default()).await });

    // The request only goes to devices the SDK knows, so wait for the first key query of our own user.
    let own_user = client.user_id().expect("logged in").to_owned();
    let mut identity = None;
    for _ in 0..100 {
        identity = client.encryption().get_user_identity(&own_user).await?;
        if identity.is_some() {
            break;
        }
        tokio::time::sleep(Duration::from_millis(100)).await;
    }
    let Some(identity) = identity else {
        eprintln!("INTEROP FAILED: the account has no cross-signing identity");
        exit(1);
    };
    let request = identity.request_verification().await?;
    println!("requested verification for device {}", client.device_id().unwrap());

    let flow_id = request.flow_id().to_owned();
    let mut started = false;
    let mut accepted = false;
    let mut confirmed = false;
    let mut verified = false;
    let mut sas = None;
    for _ in 0..600 {
        if let Some(cancel) = request.cancel_info() {
            eprintln!("INTEROP FAILED: verification cancelled: {} {}", cancel.cancel_code().as_str(), cancel.reason());
            exit(1);
        }
        // A finished verification may be gone from the SDK's list, so the request's own state counts too.
        if request.is_done() {
            verified = true;
            break;
        }
        // Like Element X: start SAS as soon as the other device accepted. Either side may start.
        if request.is_ready() && !started {
            started = true;
            request.start_sas().await?;
        }
        // Looked up each time, since a double start may replace it.
        if let Some(found) = client.encryption().get_verification(&own_user, &flow_id).await.and_then(|v| v.sas()) {
            sas = Some(found);
        }
        if let Some(sas) = &sas {
            match sas.state() {
                SasState::Started { .. } if !accepted => {
                    accepted = true;
                    sas.accept().await?;
                }
                SasState::KeysExchanged { .. } if !confirmed => {
                    let emojis = sas.emoji().expect("emoji SAS");
                    let names: Vec<&str> = emojis.iter().map(|e| e.description).collect();
                    println!("emojis: {}", names.join(", "));
                    confirmed = true;
                    sas.confirm().await?;
                }
                SasState::Done { .. } => {
                    verified = true;
                    break;
                }
                SasState::Cancelled(cancel) => {
                    eprintln!("INTEROP FAILED: SAS cancelled: {} {}", cancel.cancel_code().as_str(), cancel.reason());
                    exit(1);
                }
                _ => {}
            }
        }
        tokio::time::sleep(Duration::from_millis(100)).await;
    }
    if !verified {
        eprintln!("INTEROP FAILED: verification timeout");
        exit(1);
    }
    println!("VERIFIED");

    // The SDK asks the verified device for the keys by itself.
    for _ in 0..300 {
        if client.encryption().cross_signing_status().await.is_some_and(|status| status.is_complete()) {
            println!("KEYS RECEIVED");
            return Ok(());
        }
        tokio::time::sleep(Duration::from_millis(100)).await;
    }
    eprintln!("INTEROP FAILED: the account's private keys never arrived");
    exit(1)
}
