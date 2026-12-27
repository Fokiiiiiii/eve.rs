//! The simulation process end to end over a stream: a host says hello, sends a ship into space, binds, docks it, and hears
//! that it has docked.

use std::sync::Arc;
use std::sync::atomic::{AtomicI64, Ordering};
use std::time::Duration;

use eve_destiny::Vec3;
use eve_sim::serve_connection;
use eve_space::link::{COMMAND_BIND_BALLPARK, Enter, How, Message, PROTOCOL_VERSION, SceneKey};
use eve_space::ship::ShipSpec;
use eve_space::sim::{POLL_HZ, Universe};
use eve_space::world::{Body, BodyKind, Detail, SolarSystem};
use tokio::io::{AsyncReadExt, AsyncWriteExt, DuplexStream};

const SYSTEM: i32 = 30_000_001;
const STATION: i64 = 60_000_001;
const SESSION: u64 = 7;
const NOON: i64 = 134_351_688_000_000_000;
const SECOND: i64 = 10_000_000;

fn universe() -> Arc<Universe> {
    let station = Body {
        id: STATION,
        type_id: 1531,
        group_id: 15,
        category_id: 3,
        owner_id: 1_000_001,
        name: "Testing I - Trade Hub".to_string(),
        kind: BodyKind::Station,
        position: Vec3::new(1_000_000.0, 0.0, 0.0),
        // big, so a ship leaving it is within docking range at once (as in the reference)
        radius: 70_000.0,
        graphic_id: None,
        detail: Detail::Station { corporation_id: 1_000_001 },
    };
    let system = SolarSystem {
        id: SYSTEM,
        name: "Testing".to_string(),
        constellation_id: 20_000_001,
        region_id: 10_000_001,
        faction_id: None,
        security: 0.9,
        bodies: vec![station],
    };
    Arc::new(Universe::with_systems([system]))
}

fn ship() -> ShipSpec {
    ShipSpec {
        stance: None,
        ship_id: 9_988_400_001_939,
        character_id: 140_000_342,
        type_id: 601,
        group_id: 237,
        category_id: 6,
        name: "Ibis".to_string(),
        owner_id: 140_000_342,
        corporation_id: 1_000_006,
        alliance_id: 0,
        war_faction_id: 0,
        security_status: 0.0,
        radius: 47.0,
        mass: 1_163_000.0,
        max_velocity: 339.25,
        agility: 4.0185,
        warp_speed_au: 3.0,
        shield_recharge_ms: 860_000.0,
        max_target_range: 29_700.0,
        max_locked_targets: 4,
        scan_resolution: 660.0,
        signature_radius: 28.0,
        capacitor_capacity: 149.5,
        capacitor_recharge_s: 55.25,
        sensor_strength: [0.0, 0.0, 0.0, 0.0],
        ecm_resistance: 1.0,
        energy_warfare_resistance: 1.0,
        drone_damage_multiplier: 1.0,
        warp_capacitor_need: 0.0,
        warp_bubble_immune: false,
        hull_warp_scramble_status: 0.0,
        attribute_stacks: Vec::new(),
        compression_facilities: Vec::new(),
        vitals: eve_space::health::Vitals {
            shield_capacity: 220.0,
            armor_hp: 137.5,
            structure_hp: 201.25,
            resonances: eve_space::health::Resonances {
                shield: [0.0, 0.8, 0.6, 0.5],
                armor: [0.5, 0.35, 0.25, 0.1],
                structure: [0.33, 0.33, 0.33, 0.33],
            },
            armor_pinned: false,
        },
        condition: eve_space::health::Condition::FULL,
        modules: Vec::new(),
    }
}

/// The host's end of the link, and the simulation's clock.
struct Host {
    stream: DuplexStream,
    clock: Arc<AtomicI64>,
    served: tokio::task::JoinHandle<std::io::Result<()>>,
}

fn start() -> Host {
    let (near, far) = tokio::io::duplex(1 << 16);
    let clock = Arc::new(AtomicI64::new(NOON));
    let seen = Arc::clone(&clock);
    let served = tokio::spawn(serve_connection(far, universe(), move || seen.load(Ordering::SeqCst)));
    Host { stream: near, clock, served }
}

#[tokio::test(start_paused = true)]
async fn a_new_hello_supersedes_the_previous_hosts_blocked_replies() {
    let (accept, connections) = tokio::sync::mpsc::channel(2);
    let hello = Message::Hello { version: PROTOCOL_VERSION }.encode();
    let ack = Message::HelloAck { version: PROTOCOL_VERSION, poll_hz: POLL_HZ }.encode();
    let (mut old_host, old_peer) = tokio::io::duplex(ack.len());
    accept.send(old_peer).await.unwrap();
    old_host.write_all(&hello).await.unwrap();
    let server = tokio::spawn(async move {
        let connections = tokio::sync::Mutex::new(connections);
        eve_sim::serve_hosts(
            || async { Ok(connections.lock().await.recv().await.unwrap()) },
            universe(),
            || NOON,
        )
        .await
    });
    let mut received = vec![0; ack.len()];
    old_host.read_exact(&mut received).await.unwrap();
    assert_eq!(received, ack);
    // The old session has no ship yet; a command generates a refusal larger than the stream buffer.
    old_host
        .write_all(&Message::Command { session_id: SESSION, command: 1, args: vec![0.5] }.encode())
        .await
        .unwrap();
    let mut byte = [0];
    old_host.read_exact(&mut byte).await.unwrap();

    let (mut new_host, new_peer) = tokio::io::duplex(64);
    accept.send(new_peer).await.unwrap();
    new_host.write_all(&hello).await.unwrap();
    tokio::time::timeout(Duration::from_secs(1), new_host.read_exact(&mut received)).await.unwrap().unwrap();
    assert_eq!(received, ack);

    let mut discarded = Vec::new();
    tokio::time::timeout(Duration::from_secs(1), old_host.read_to_end(&mut discarded))
        .await
        .unwrap()
        .unwrap();
    assert!(discarded.len() <= ack.len());
    server.abort();
}

#[tokio::test(start_paused = true)]
async fn a_partial_hello_releases_the_connection_slot() {
    let mut host = start();
    host.stream.write_all(&[3, 0]).await.unwrap();
    let error = tokio::time::timeout(Duration::from_secs(6), host.served)
        .await
        .expect("a partial hello must not keep the connection open")
        .unwrap()
        .unwrap_err();
    assert_eq!(error.kind(), std::io::ErrorKind::TimedOut);
    assert!(error.to_string().contains("hello"));

    let mut next = start();
    next.send(Message::Hello { version: PROTOCOL_VERSION }).await;
    assert!(matches!(next.recv().await, Message::HelloAck { version: PROTOCOL_VERSION, .. }));
}

#[tokio::test(start_paused = true)]
async fn a_host_that_does_not_read_replies_releases_the_connection_slot() {
    let hello = Message::Hello { version: PROTOCOL_VERSION }.encode();
    let (mut host, peer) = tokio::io::duplex(hello.len());
    let served = tokio::spawn(serve_connection(peer, universe(), || NOON));
    host.write_all(&hello).await.unwrap();

    let error = tokio::time::timeout(Duration::from_secs(6), served)
        .await
        .expect("a blocked write must not keep the connection open")
        .unwrap()
        .unwrap_err();
    assert_eq!(error.kind(), std::io::ErrorKind::TimedOut);
    assert!(error.to_string().contains("writing"));
}

impl Host {
    async fn send(&mut self, message: Message) {
        self.stream.write_all(&message.encode()).await.unwrap();
    }

    async fn receive(&mut self) -> std::io::Result<Message> {
        let mut length = [0u8; 4];
        self.stream.read_exact(&mut length).await?;
        let mut payload = vec![0u8; u32::from_le_bytes(length) as usize];
        self.stream.read_exact(&mut payload).await?;
        Message::decode(&payload).map_err(std::io::Error::other)
    }

    async fn recv(&mut self) -> Message {
        let mut length = [0u8; 4];
        tokio::time::timeout(Duration::from_secs(2), self.stream.read_exact(&mut length))
            .await
            .expect("a reply in time")
            .unwrap();
        let mut payload = vec![0u8; u32::from_le_bytes(length) as usize];
        self.stream.read_exact(&mut payload).await.unwrap();
        Message::decode(&payload).unwrap()
    }

    async fn recv_after_scene_entity_updates(&mut self) -> Message {
        loop {
            match self.recv().await {
                Message::DamageableEntityUpserted { solar_system_id, entity_id, .. }
                | Message::DamageableEntityRemoved { solar_system_id, entity_id } => {
                    assert_eq!(solar_system_id, SYSTEM);
                    assert!(entity_id > 0);
                }
                message => return message,
            }
        }
    }

    async fn recv_response(&mut self) -> (Message, bool) {
        let mut saw_destiny_update = false;
        loop {
            let message = self.recv().await;
            match &message {
                Message::Notify { name, id_type, session_id, .. } if name == "DoDestinyUpdate" => {
                    assert_eq!((id_type.as_str(), *session_id), ("clientID", SESSION));
                    saw_destiny_update = true;
                }
                Message::DamageableEntityUpserted { solar_system_id, entity_id, .. }
                | Message::DamageableEntityRemoved { solar_system_id, entity_id } => {
                    assert_eq!(*solar_system_id, SYSTEM);
                    assert!(*entity_id > 0);
                }
                _ => return (message, saw_destiny_update),
            }
        }
    }

    async fn wait_for_bind_reply(&mut self) {
        let (message, _) = self.recv_response().await;
        assert_eq!(
            message,
            Message::Accepted { session_id: SESSION, command: COMMAND_BIND_BALLPARK, at: NOON }
        );
    }

    async fn hello(&mut self) {
        self.send(Message::Hello { version: PROTOCOL_VERSION }).await;
        assert_eq!(self.recv().await, Message::HelloAck { version: PROTOCOL_VERSION, poll_hz: POLL_HZ });
    }
}

fn enter() -> Message {
    Message::Enter(Box::new(Enter {
        session_id: SESSION,
        scene: SceneKey::solar_system(SYSTEM),
        how: How::Undock,
        station_id: STATION,
        ship: ship(),
        // only an entry in space carries a pose (the codec writes none for an undock)
        position: None,
        direction: None,
    }))
}

fn enter_out_of_docking_range() -> Message {
    let ship = ship();
    Message::Enter(Box::new(Enter {
        session_id: SESSION,
        scene: SceneKey::solar_system(SYSTEM),
        how: How::InSpace,
        station_id: 0,
        position: Some([1_000_000.0 + 70_000.0 + ship.radius + 50_000.0, 0.0, 0.0]),
        direction: Some([-1.0, 0.0, 0.0]),
        ship,
    }))
}

#[tokio::test(start_paused = true)]
async fn a_destiny_update_is_sent_without_waiting_for_a_second_boundary() {
    let mut host = start();
    host.hello().await;
    host.send(enter()).await;
    assert_eq!(host.recv().await, Message::EnterReply { session_id: SESSION, outcome: Ok(()) });

    host.send(Message::Bind { session_id: SESSION }).await;
    for expected in ["OnSetTimeDilation", "DoSimClockRebase"] {
        let received = host.recv_after_scene_entity_updates().await;
        assert!(
            matches!(&received, Message::Notify { name, .. } if name == expected),
            "expected {expected} after binding, received {received:?}"
        );
    }

    let next = tokio::select! {
        biased;
        message = host.recv_after_scene_entity_updates() => Some(message),
        _ = tokio::time::sleep(Duration::ZERO) => None,
    };

    assert!(
        matches!(
            &next,
            Some(Message::Notify { name, .. }) if name == "DoDestinyUpdate"
        ),
        "expected an immediate Destiny update after the two bind notifications, received {next:?}"
    );
    host.wait_for_bind_reply().await;

    drop(host.stream);
    assert!(host.served.await.unwrap().is_ok());
}

#[tokio::test]
async fn a_ship_is_sent_out_bound_told_to_dock_and_reported_docked() {
    let mut host = start();
    host.hello().await;

    host.send(enter()).await;
    assert_eq!(host.recv().await, Message::EnterReply { session_id: SESSION, outcome: Ok(()) });

    host.send(Message::Bind { session_id: SESSION }).await;
    let mut names = Vec::new();
    loop {
        match host.recv().await {
            Message::Notify { name, id_type, session_id, .. } => {
                assert_eq!((id_type.as_str(), session_id), ("clientID", SESSION));
                names.push(name);
            }
            Message::DamageableEntityUpserted { solar_system_id, entity_id, .. }
            | Message::DamageableEntityRemoved { solar_system_id, entity_id } => {
                assert_eq!(solar_system_id, SYSTEM);
                assert!(entity_id > 0);
            }
            Message::Accepted { session_id: SESSION, command: COMMAND_BIND_BALLPARK, at: NOON } => break,
            other => panic!("expected a notification or scene update, got {other:?}"),
        }
    }
    assert_eq!(names[..2], ["OnSetTimeDilation", "DoSimClockRebase"]);
    assert!(names[2..].iter().all(|n| n == "DoDestinyUpdate"));
    assert!(!names[2..].is_empty(), "the bind reply follows the initial scene update");

    host.send(Message::Command { session_id: SESSION, command: 4, args: vec![STATION as f64] }).await;
    // Periodic simulation updates can arrive before the command's reply.
    let (message, _) = host.recv_response().await;
    match message {
        Message::Notify { name, id_type, session_id, .. } if name == "OnDockingAccepted" => {
            assert_eq!((id_type.as_str(), session_id), ("charid", SESSION));
        }
        other => panic!("expected a docking notification, got {other:?}"),
    }

    let (message, saw_docking_update) = host.recv_response().await;
    match message {
        Message::Accepted { session_id: SESSION, command: 4, at: NOON } => {}
        other => panic!("expected the dock command reply, got {other:?}"),
    }
    assert!(saw_docking_update, "docking must send the ship's stop update before its reply");

    // after four seconds the simulation asks the host to run its final docking checks
    host.clock.store(NOON + 5 * SECOND, Ordering::SeqCst);
    assert_eq!(
        host.recv_response().await.0,
        Message::Accepted {
            session_id: SESSION,
            command: eve_space::scene::DOCKING_READY_COMMAND,
            at: STATION,
        }
    );
    host.send(Message::Command {
        session_id: SESSION,
        command: eve_space::scene::DOCKING_DECISION_COMMAND,
        args: vec![STATION as f64, 1.0],
    })
    .await;
    assert_eq!(
        host.recv_response().await.0,
        Message::Docked {
            session_id: SESSION,
            station_id: STATION,
            condition: eve_space::health::Condition::FULL
        }
    );

    drop(host.stream);
    assert!(host.served.await.unwrap().is_ok(), "a host that closes is a clean end");
}

#[tokio::test]
async fn a_station_dock_approach_is_accepted_on_arrival_without_a_second_command() {
    let mut host = start();
    host.hello().await;
    host.send(enter_out_of_docking_range()).await;
    assert_eq!(host.recv().await, Message::EnterReply { session_id: SESSION, outcome: Ok(()) });

    host.send(Message::Bind { session_id: SESSION }).await;
    let mut names = Vec::new();
    loop {
        match host.recv().await {
            Message::Notify { name, id_type, session_id, .. } => {
                assert_eq!((id_type.as_str(), session_id), ("clientID", SESSION));
                names.push(name);
            }
            Message::DamageableEntityUpserted { solar_system_id, entity_id, .. }
            | Message::DamageableEntityRemoved { solar_system_id, entity_id } => {
                assert_eq!(solar_system_id, SYSTEM);
                assert!(entity_id > 0);
            }
            Message::Accepted { session_id: SESSION, command: COMMAND_BIND_BALLPARK, at: NOON } => break,
            other => panic!("expected a notification or scene update, got {other:?}"),
        }
    }
    assert_eq!(names[..2], ["OnSetTimeDilation", "DoSimClockRebase"]);
    assert!(names[2..].iter().all(|name| name == "DoDestinyUpdate"));
    assert!(!names[2..].is_empty(), "the bind reply follows the initial scene update");

    host.send(Message::Command { session_id: SESSION, command: 4, args: vec![STATION as f64] }).await;
    let (approach, saw_approach_update) = host.recv_response().await;
    assert_eq!(approach, Message::Approaching { session_id: SESSION, command: 4, distance: 50_000.0 });
    assert!(saw_approach_update, "the approach course is sent before the command reply");

    // One CmdDock starts the approach. The ship enters range after the simulated clock advances.
    host.clock.store(NOON + 400 * SECOND, Ordering::SeqCst);
    let (accepted, _) = host.recv_response().await;
    match accepted {
        Message::Notify { name, id_type, session_id, .. } if name == "OnDockingAccepted" => {
            assert_eq!((id_type.as_str(), session_id), ("charid", SESSION));
        }
        other => panic!("expected automatic docking acceptance on arrival, got {other:?}"),
    }
    assert!(matches!(
        host.recv().await,
        Message::Notify { name, id_type, session_id, .. }
            if name == "DoDestinyUpdate" && id_type == "clientID" && session_id == SESSION
    ));

    host.clock.store(NOON + 405 * SECOND, Ordering::SeqCst);
    assert_eq!(
        host.recv_response().await.0,
        Message::Accepted {
            session_id: SESSION,
            command: eve_space::scene::DOCKING_READY_COMMAND,
            at: STATION,
        }
    );
    host.send(Message::Command {
        session_id: SESSION,
        command: eve_space::scene::DOCKING_DECISION_COMMAND,
        args: vec![STATION as f64, 1.0],
    })
    .await;
    assert_eq!(
        host.recv_response().await.0,
        Message::Docked {
            session_id: SESSION,
            station_id: STATION,
            condition: eve_space::health::Condition::FULL,
        }
    );

    drop(host.stream);
    assert!(host.served.await.unwrap().is_ok(), "a host that closes is a clean end");
}

#[tokio::test]
async fn bad_mining_values_refuse_only_the_activation_and_keep_the_link_open() {
    use eve_space::modules::{Action, Effect, MiningFamily};

    let mut host = start();
    host.hello().await;
    let effect = Effect {
        module_id: 1,
        module_type: 482,
        effect_id: 2,
        fx: String::new(),
        duration_ms: 1000.0,
        capacitor_need: 0.0,
        fallback_capacitor_need: 0.0,
        repeat: 1,
        target_id: 3,
        turret: None,
        action: Some(Action::Mining {
            family: MiningFamily::Ore,
            mining_amount_m3: 60.0,
            waste_multiplier: 1.0,
            waste_probability: 101.0,
            crit_probability: 0.01,
            crit_multiplier: 2.0,
        }),
        on: None,
        off: None,
        on_changes: vec![],
        off_changes: vec![],
        burns_fuel: false,
        rules: Default::default(),
    };
    host.send(Message::Activate { session_id: SESSION, effect: Box::new(effect) }).await;
    host.send(Message::Command { session_id: 99, command: 3, args: vec![] }).await;
    assert_eq!(
        host.recv().await,
        Message::Refused { session_id: SESSION, command: 17, reason: "UNSUPPORTED_MODULE".into() }
    );
    assert_eq!(
        host.recv().await,
        Message::Refused { session_id: 99, command: 3, reason: "NO_SHIP_IN_SPACE".into() }
    );
}

#[tokio::test]
async fn a_refused_command_comes_back_as_a_refusal() {
    let mut host = start();
    host.hello().await;
    host.send(Message::Command { session_id: 99, command: 3, args: vec![] }).await;
    assert_eq!(
        host.recv().await,
        Message::Refused { session_id: 99, command: 3, reason: "NO_SHIP_IN_SPACE".to_string() }
    );
}

#[tokio::test]
async fn a_host_that_speaks_another_version_or_skips_hello_is_turned_away() {
    let mut host = start();
    host.send(Message::Hello { version: PROTOCOL_VERSION + 1 }).await;
    let error = host.served.await.unwrap().unwrap_err();
    assert!(error.to_string().contains("version"), "{error}");

    let mut host = start();
    host.send(Message::Bind { session_id: 1 }).await;
    assert!(host.served.await.unwrap().is_err());
}

#[tokio::test]
async fn a_hello_after_handshake_is_rejected_without_acknowledging_its_version() {
    let mut host = start();
    host.hello().await;
    host.send(Message::Hello { version: PROTOCOL_VERSION + 1 }).await;

    let response = tokio::time::timeout(Duration::from_secs(2), host.receive())
        .await
        .expect("the server closes a connection that sends a second Hello");
    assert!(response.is_err(), "a post-handshake Hello must not receive HelloAck");

    let error = host.served.await.unwrap().unwrap_err();
    assert_eq!(error.kind(), std::io::ErrorKind::InvalidData);
}

#[tokio::test]
async fn a_frame_that_is_not_a_message_ends_the_connection() {
    let mut host = start();
    host.hello().await;
    host.stream.write_all(&[1, 0, 0, 0, 0xff]).await.unwrap();
    assert!(host.served.await.unwrap().is_err());
}

#[tokio::test]
async fn a_frame_beyond_the_limit_ends_the_connection() {
    let mut host = start();
    host.hello().await;
    host.stream.write_all(&(2u32 << 20).to_le_bytes()).await.unwrap();
    let error = host.served.await.unwrap().unwrap_err();
    assert!(error.to_string().contains("exceeds"), "{error}");
}
