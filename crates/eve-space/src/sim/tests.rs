use super::*;
use crate::health::Condition;
use crate::scene::tests::{NOON, SESSION, STATION, spec, system};
use crate::world::{Body, BodyKind, Detail, SolarSystem};

#[path = "abyssal_environment_tests.rs"]
mod abyssal_environment_tests;

#[path = "abyssal_cleanup_tests.rs"]
mod abyssal_cleanup_tests;

#[path = "battery_tests.rs"]
mod battery_tests;

#[path = "force_field_tests.rs"]
mod force_field_tests;

const SYSTEM: i32 = 30_000_001;
const SECOND: i64 = 10_000_000;

fn sim_with_pending_cutoff() -> (Sim, crate::modules::tests::PendingRepairFixture, crate::link::CutoffIdentity)
{
    let mut fixture = crate::modules::tests::pending_repair_fixture();
    let identity = crate::link::CutoffIdentity {
        request_id: 71,
        scene: SceneKey::solar_system(SYSTEM),
        match_id: 81,
        generation: 1,
        start: fixture.at - SECOND,
        deadline: fixture.at,
    };
    let pilot = &fixture.scene.pilots[&fixture.session];
    let roster = vec![crate::scene::tournament::TournamentPilot {
        character_id: pilot.ship.spec.character_id,
        ship_id: pilot.ship.spec.ship_id,
    }];
    assert!(matches!(
        fixture.scene.tournament_register(
            identity.match_id,
            identity.generation,
            identity.start,
            identity.deadline,
            identity.start - 1,
            roster
        ),
        Ok(crate::scene::tournament::TournamentCutoff::Pending)
    ));
    let mut sim = sim();
    sim.sessions.insert(fixture.session, identity.scene);
    // Keep the actual scene available to the caller only through Sim.
    let scene = std::mem::replace(&mut fixture.scene, Scene::new(system()));
    sim.scenes.insert(identity.scene, scene);
    (sim, fixture, identity)
}

#[test]
fn cutoff_remote_repair_with_unsupported_reload_fails_closed() {
    let (mut sim, fixture, identity) = sim_with_pending_cutoff();
    let run = sim
        .scenes
        .get_mut(&identity.scene)
        .unwrap()
        .pilots
        .get_mut(&fixture.session)
        .unwrap()
        .modules
        .running
        .iter_mut()
        .find(|run| run.effect.module_id == fixture.module_id)
        .unwrap();
    run.pending_reload = true;
    sim.poll(fixture.at);
    assert!(sim.cutoff_fence.is_none());
    let snapshot = sim.handle(Message::ReadTournamentCutoff { identity }, fixture.at + 1).unwrap();
    assert!(
        matches!(&snapshot[..], [Message::ReadTournamentCutoffReply { status: 2, evidence, .. }] if evidence.is_empty())
    );
}

#[test]
fn cutoff_fence_waits_for_matching_repair_ack_and_replays_commands() {
    let (mut sim, fixture, identity) = sim_with_pending_cutoff();
    sim.poll(fixture.at);
    assert!(sim.cutoff_fence.is_some());
    let command = Message::Command { session_id: fixture.session, command: 19, args: vec![] };
    assert!(sim.handle(command, fixture.at + 1).unwrap().is_empty());
    let reply =
        sim.handle(Message::ReadTournamentCutoff { identity: identity.clone() }, fixture.at + 2).unwrap();
    assert!(matches!(&reply[..], [Message::ReadTournamentCutoffReply { status: 0, .. }]));
    let result = |cycle_id| Message::RemoteRepairCycleResult {
        session_id: fixture.session,
        module_id: fixture.module_id,
        target_id: fixture.target_ship_id,
        cycle_id,
        accepted: true,
        reason: String::new(),
        amount: 11.0,
    };
    sim.handle(result(fixture.cycle_id + 1), fixture.at + 3).unwrap();
    assert!(sim.cutoff_fence.is_some());
    let messages = sim.handle(result(fixture.cycle_id), fixture.at + 4).unwrap();
    assert!(sim.cutoff_fence.is_none());
    let scene = &sim.scenes[&identity.scene];
    let target = scene.session_of(fixture.target_ship_id).unwrap();
    let armor = scene.pilots[&target].ship.health.layers_at(fixture.at).armor;
    assert!((armor - fixture.armor_before - 11.0).abs() < 1e-3);
    assert!(
        messages
            .iter()
            .any(|m| matches!(m, Message::Condition { session_id, .. } if *session_id == fixture.session))
    );
    let reply =
        sim.handle(Message::ReadTournamentCutoff { identity: identity.clone() }, fixture.at + 5).unwrap();
    assert!(
        matches!(&reply[..], [Message::ReadTournamentCutoffReply { status: 1, evidence, .. }] if evidence.len() == 1 && evidence[0].2 == 0)
    );
    // A duplicate ACK carrying an older timestamp cannot apply repair again
    // or revise the already frozen cutoff evidence.
    sim.handle(result(fixture.cycle_id), fixture.at - SECOND).unwrap();
    let scene = &sim.scenes[&identity.scene];
    let target = scene.session_of(fixture.target_ship_id).unwrap();
    assert!(
        (scene.pilots[&target].ship.health.layers_at(fixture.at).armor - fixture.armor_before - 11.0).abs()
            < 1e-3
    );
    let replay = sim.handle(Message::ReadTournamentCutoff { identity }, fixture.at + 6).unwrap();
    assert_eq!(replay, reply);
}

#[test]
fn cutoff_fence_timeout_makes_snapshot_unavailable_and_replays_commands() {
    let (mut sim, fixture, identity) = sim_with_pending_cutoff();
    sim.poll(fixture.at);
    sim.handle(Message::Command { session_id: fixture.session, command: 19, args: vec![] }, fixture.at + 1)
        .unwrap();
    let messages = sim.poll(fixture.at + 5 * SECOND);
    assert!(sim.cutoff_fence.is_none());
    assert!(
        messages
            .iter()
            .any(|m| matches!(m, Message::Condition { session_id, .. } if *session_id == fixture.session))
    );
    let reply = sim.handle(Message::ReadTournamentCutoff { identity }, fixture.at + 5 * SECOND + 1).unwrap();
    assert!(matches!(&reply[..], [Message::ReadTournamentCutoffReply { status: 2, .. }]));
}

#[test]
fn cutoff_fence_does_not_block_private_scene_command() {
    let (mut sim, fixture, _) = sim_with_pending_cutoff();
    let private = SceneKey { location_id: SYSTEM, instance_id: 880, room_index: 1 };
    ensure_abyssal(&mut sim, private, fixture.at - 2 * SECOND, 75_000.0, 0.0);
    sim.handle(abyssal_enter(994, private, 8_800_001, [0.0, 0.0, 0.0]), fixture.at - 2 * SECOND).unwrap();
    let scene = sim.scenes.get_mut(&private).unwrap();
    scene.command(994, Command::GotoDirection(Vec3::new(1.0, 0.0, 0.0)), fixture.at - SECOND);
    scene.command(994, Command::SetSpeedFraction(1.0), fixture.at - SECOND);
    sim.poll(fixture.at);
    assert!(sim.cutoff_fence.is_some());
    let before = sim.scenes[&private].pilots[&994].ship.position.x;
    sim.poll(fixture.at + SECOND);
    let after = sim.scenes[&private].pilots[&994].ship.position.x;
    assert!(after > before, "private movement did not progress: {before} -> {after}");
    let reply = sim
        .handle(Message::Command { session_id: 994, command: 19, args: vec![] }, fixture.at + SECOND)
        .unwrap();
    assert!(reply.iter().any(|m| matches!(m, Message::Condition { session_id: 994, .. })));
    assert!(sim.cutoff_fence.is_some());
}

#[test]
fn cutoff_fence_does_not_block_other_public_system_command() {
    let (mut sim, fixture, _) = sim_with_pending_cutoff();
    let mut other_system = (*system()).clone();
    other_system.id = SYSTEM + 1;
    let other = SceneKey::solar_system(other_system.id);
    let mut scene = Scene::new(std::sync::Arc::new(other_system));
    let mut ship = spec();
    ship.ship_id += 100;
    ship.character_id += 100;
    ship.owner_id += 100;
    scene.enter_in_space(995, ship, [10_000.0, 0.0, 0.0], [1.0, 0.0, 0.0], fixture.at - SECOND).unwrap();
    scene.command(995, Command::GotoDirection(Vec3::new(1.0, 0.0, 0.0)), fixture.at - SECOND);
    scene.command(995, Command::SetSpeedFraction(1.0), fixture.at - SECOND);
    sim.scenes.insert(other, scene);
    sim.sessions.insert(995, other);
    sim.poll(fixture.at);
    assert!(sim.cutoff_fence.is_some());
    let before = sim.scenes[&other].pilots[&995].ship.position.x;
    sim.poll(fixture.at + SECOND);
    let after = sim.scenes[&other].pilots[&995].ship.position.x;
    assert!(after > before, "other system movement did not progress: {before} -> {after}");
    let reply = sim
        .handle(Message::Command { session_id: 995, command: 19, args: vec![] }, fixture.at + SECOND)
        .unwrap();
    assert!(reply.iter().any(|m| matches!(m, Message::Condition { session_id: 995, .. })));
    assert!(sim.cutoff_fence.is_some());
}

#[test]
fn cutoff_fence_aborts_before_cross_system_transfer() {
    let (mut sim, fixture, identity) = sim_with_pending_cutoff();
    let mut other_system = (*system()).clone();
    other_system.id = SYSTEM + 1;
    let destination = SceneKey::solar_system(other_system.id);
    sim.universe = Arc::new(Universe::with_systems([(*system()).clone(), other_system.clone()]));
    let mut scene = Scene::new(Arc::new(other_system));
    let mut spectator = spec();
    spectator.ship_id += 1_000;
    spectator.character_id += 1_000;
    spectator.owner_id += 1_000;
    scene.enter_in_space(996, spectator, [50_000.0, 0.0, 0.0], [1.0, 0.0, 0.0], fixture.at - SECOND).unwrap();
    scene.command(996, Command::GotoDirection(Vec3::new(1.0, 0.0, 0.0)), fixture.at - SECOND);
    scene.command(996, Command::SetSpeedFraction(1.0), fixture.at - SECOND);
    sim.scenes.insert(destination, scene);
    sim.sessions.insert(996, destination);
    sim.poll(fixture.at);
    assert!(sim.cutoff_fence.is_some());
    let before = sim.scenes[&destination].pilots[&996].ship.position.x;
    sim.poll(fixture.at + SECOND);
    let advanced = sim.scenes[&destination].pilots[&996].ship.position.x;
    assert!(advanced > before, "destination must progress while source is fenced");
    assert!(
        sim.handle(
            Message::Command { session_id: fixture.session, command: 19, args: vec![] },
            fixture.at + 1
        )
        .unwrap()
        .is_empty()
    );
    let ship_id = sim.scenes[&identity.scene].pilots[&fixture.session].ship.spec.ship_id;
    let request = Message::MovePublicParticipant {
        request_id: 84,
        operation_id: "01234567-89ab-cdef-0123-456789abcdef".into(),
        session_id: fixture.session,
        ship_id,
        source: identity.scene,
        destination,
        use_anchor: false,
        position: [10_000.0, 0.0, 0.0],
        direction: [1.0, 0.0, 0.0],
    };
    sim.poll(fixture.at + 2 * SECOND);
    let at_move = sim.scenes[&destination].pilots[&996].ship.position.x;
    assert!(at_move > advanced, "destination must reach the transfer time");
    let reply = sim.handle(request.clone(), fixture.at + 2 * SECOND).unwrap();
    assert!(sim.cutoff_fence.is_none());
    let after_move = sim.scenes[&destination].pilots[&996].ship.position.x;
    assert!(after_move >= at_move, "transfer must not rewind destination movement");
    sim.poll(fixture.at + 3 * SECOND);
    let after_poll = sim.scenes[&destination].pilots[&996].ship.position.x;
    assert!(after_poll > after_move, "destination must continue advancing after transfer");
    let queued_index = reply
        .iter()
        .position(|m| matches!(m, Message::Condition { session_id, .. } if *session_id == fixture.session))
        .unwrap();
    let move_index = reply
        .iter()
        .position(|m| matches!(m, Message::MovePublicParticipantReply { request_id: 84, outcome: Ok(()) }))
        .unwrap();
    assert!(queued_index < move_index);
    assert_eq!(sim.sessions.get(&fixture.session), Some(&destination));
    assert_eq!(sim.scenes[&destination].session_of(ship_id), Some(fixture.session));
    assert!(sim.scenes[&identity.scene].session_of(ship_id).is_none());
    let replay = sim.handle(request, fixture.at + 3 * SECOND + 1).unwrap();
    assert!(matches!(&replay[..], [Message::MovePublicParticipantReply { request_id: 84, outcome: Ok(()) }]));
    assert_eq!(sim.scenes[&destination].session_of(ship_id), Some(fixture.session));
    let result = sim.handle(Message::ReadTournamentCutoff { identity }, fixture.at + 3 * SECOND + 2).unwrap();
    assert!(matches!(&result[..], [Message::ReadTournamentCutoffReply { status: 2, .. }]));
}

#[test]
fn cutoff_inbound_transfer_aborts_and_late_repair_ack_cannot_revive_evidence() {
    let (mut sim, fixture, identity) = sim_with_pending_cutoff();
    let mut other_system = (*system()).clone();
    other_system.id = SYSTEM + 1;
    let other = SceneKey::solar_system(other_system.id);
    sim.universe = Arc::new(Universe::with_systems([(*system()).clone(), other_system.clone()]));
    let mut scene = Scene::new(Arc::new(other_system));
    let mut ship = spec();
    ship.ship_id += 1_000;
    ship.character_id += 1_000;
    ship.owner_id += 1_000;
    let other_ship = ship.ship_id;
    scene.enter_in_space(996, ship, [50_000.0, 0.0, 0.0], [1.0, 0.0, 0.0], fixture.at - SECOND).unwrap();
    sim.scenes.insert(other, scene);
    sim.sessions.insert(996, other);
    let target_scene = sim.scenes.get_mut(&identity.scene).unwrap();
    target_scene.command(fixture.session, Command::GotoDirection(Vec3::new(1.0, 0.0, 0.0)), fixture.at);
    target_scene.command(fixture.session, Command::SetSpeedFraction(1.0), fixture.at);
    sim.poll(fixture.at);
    assert!(sim.cutoff_fence.is_some());
    let before = sim.scenes[&identity.scene].pilots[&fixture.session].ship.position.x;
    let request = Message::MovePublicParticipant {
        request_id: 85,
        operation_id: "11234567-89ab-cdef-0123-456789abcdef".into(),
        session_id: 996,
        ship_id: other_ship,
        source: other,
        destination: identity.scene,
        use_anchor: false,
        position: [50_000.0, 0.0, 0.0],
        direction: [1.0, 0.0, 0.0],
    };
    let moved = sim.handle(request.clone(), fixture.at + SECOND).unwrap();
    assert!(sim.cutoff_fence.is_none());
    assert!(
        moved
            .iter()
            .any(|m| matches!(m, Message::MovePublicParticipantReply { request_id: 85, outcome: Ok(()) }))
    );
    assert_eq!(sim.scenes[&identity.scene].session_of(other_ship), Some(996));
    let after_move = sim.scenes[&identity.scene].pilots[&fixture.session].ship.position.x;
    assert!(after_move >= before, "destination movement must not rewind");
    let ack = Message::RemoteRepairCycleResult {
        session_id: fixture.session,
        module_id: fixture.module_id,
        target_id: fixture.target_ship_id,
        cycle_id: fixture.cycle_id,
        accepted: true,
        reason: String::new(),
        amount: 11.0,
    };
    sim.handle(ack.clone(), fixture.at + SECOND + 1).unwrap();
    sim.handle(ack, fixture.at - SECOND).unwrap();
    let target_scene = &sim.scenes[&identity.scene];
    let target_session = target_scene.session_of(fixture.target_ship_id).unwrap();
    assert!(
        (target_scene.pilots[&target_session].ship.health.layers_at(fixture.at).armor
            - fixture.armor_before
            - 11.0)
            .abs()
            < 1e-3
    );
    sim.poll(fixture.at + 2 * SECOND);
    let after_poll = sim.scenes[&identity.scene].pilots[&fixture.session].ship.position.x;
    assert!(after_poll > after_move, "destination movement must continue");
    let replay = sim.handle(request, fixture.at + 2 * SECOND).unwrap();
    assert!(matches!(&replay[..], [Message::MovePublicParticipantReply { request_id: 85, outcome: Ok(()) }]));
    let snapshot =
        sim.handle(Message::ReadTournamentCutoff { identity }, fixture.at + 2 * SECOND + 1).unwrap();
    assert!(matches!(&snapshot[..], [Message::ReadTournamentCutoffReply { status: 2, .. }]));
}

#[test]
fn cutoff_inbound_gate_jump_aborts_before_arrival_and_late_ack_stays_unavailable() {
    use crate::scene::tests::{ARRIVAL_GATE, NEAR_GATE, OTHER_SYSTEM};
    let (mut sim, fixture, identity) = sim_with_pending_cutoff();
    let (here, there) = crate::scene::tests::gated_systems();
    crate::scene::tests::set_test_system(sim.scenes.get_mut(&identity.scene).unwrap(), here.clone());
    sim.universe = Arc::new(Universe::with_systems([here, there.clone()]));
    let other = SceneKey::solar_system(OTHER_SYSTEM);
    let mut scene = Scene::new(Arc::new(there));
    let mut ship = spec();
    ship.ship_id += 2_000;
    ship.character_id += 2_000;
    ship.owner_id += 2_000;
    let other_ship = ship.ship_id;
    scene
        .enter_in_space(997, ship, [2.0e9 + 11_000.0, 1.0e8, 5.0e8], [1.0, 0.0, 0.0], fixture.at - 3 * SECOND)
        .unwrap();
    sim.scenes.insert(other, scene);
    sim.sessions.insert(997, other);
    let jump = sim
        .handle(
            Message::Command {
                session_id: 997,
                command: 9,
                args: vec![ARRIVAL_GATE as f64, NEAR_GATE as f64],
            },
            fixture.at - 2 * SECOND,
        )
        .unwrap();
    assert!(jump.iter().any(|m| matches!(m, Message::Jumping { session_id: 997, .. })));
    let tracked = sim.scenes.get_mut(&identity.scene).unwrap();
    tracked.command(fixture.session, Command::GotoDirection(Vec3::new(1.0, 0.0, 0.0)), fixture.at);
    tracked.command(fixture.session, Command::SetSpeedFraction(1.0), fixture.at);
    sim.poll(fixture.at);
    assert!(sim.cutoff_fence.is_some());
    let before = sim.scenes[&identity.scene].pilots[&fixture.session].ship.position.x;
    assert!(
        sim.handle(
            Message::Command { session_id: fixture.session, command: 19, args: vec![] },
            fixture.at + 1
        )
        .unwrap()
        .is_empty()
    );
    let arrived = sim.poll(fixture.at + 2 * SECOND);
    assert!(sim.cutoff_fence.is_none());
    let queued = arrived
        .iter()
        .position(|m| matches!(m, Message::Condition { session_id, .. } if *session_id == fixture.session))
        .unwrap();
    let jumped = arrived.iter().position(|m| matches!(m, Message::Jumped { session_id: 997, .. })).unwrap();
    assert!(queued < jumped);
    assert_eq!(sim.sessions.get(&997), Some(&identity.scene));
    assert_eq!(sim.scenes[&identity.scene].session_of(other_ship), Some(997));
    let after_arrival = sim.scenes[&identity.scene].pilots[&fixture.session].ship.position.x;
    assert!(after_arrival >= before, "gate arrival must not rewind destination movement");
    sim.poll(fixture.at + 3 * SECOND);
    let after_poll = sim.scenes[&identity.scene].pilots[&fixture.session].ship.position.x;
    assert!(after_poll > after_arrival, "destination movement must continue");
    let ack = Message::RemoteRepairCycleResult {
        session_id: fixture.session,
        module_id: fixture.module_id,
        target_id: fixture.target_ship_id,
        cycle_id: fixture.cycle_id,
        accepted: true,
        reason: String::new(),
        amount: 11.0,
    };
    sim.handle(ack.clone(), fixture.at + 3 * SECOND + 1).unwrap();
    sim.handle(ack, fixture.at - SECOND).unwrap();
    let scene = &sim.scenes[&identity.scene];
    let target = scene.session_of(fixture.target_ship_id).unwrap();
    assert!(
        (scene.pilots[&target].ship.health.layers_at(fixture.at).armor - fixture.armor_before - 11.0).abs()
            < 1e-3
    );
    let snapshot =
        sim.handle(Message::ReadTournamentCutoff { identity }, fixture.at + 3 * SECOND + 2).unwrap();
    assert!(matches!(&snapshot[..], [Message::ReadTournamentCutoffReply { status: 2, .. }]));
}

#[test]
fn cutoff_fence_byte_overflow_marks_unavailable_and_replays() {
    let (mut sim, fixture, identity) = sim_with_pending_cutoff();
    sim.poll(fixture.at);
    for _ in 0..8 {
        assert!(
            sim.handle(
                Message::Command { session_id: fixture.session, command: 19, args: vec![] },
                fixture.at + 1
            )
            .unwrap()
            .is_empty()
        );
    }
    let messages = sim
        .handle(Message::Command { session_id: fixture.session, command: 19, args: vec![] }, fixture.at + 1)
        .unwrap();
    assert!(sim.cutoff_fence.is_none());
    assert_eq!(
        messages
            .iter()
            .filter(|m| matches!(m, Message::Condition { session_id, .. } if *session_id == fixture.session))
            .count(),
        9
    );
    let reply = sim.handle(Message::ReadTournamentCutoff { identity }, fixture.at + 2).unwrap();
    assert!(matches!(&reply[..], [Message::ReadTournamentCutoffReply { status: 2, .. }]));
}

#[test]
fn cutoff_fence_release_does_not_wait_for_pending_host_ack() {
    let (mut sim, fixture, identity) = sim_with_pending_cutoff();
    sim.poll(fixture.at);
    sim.handle(Message::Command { session_id: fixture.session, command: 19, args: vec![] }, fixture.at + 1)
        .unwrap();
    let messages =
        sim.handle(Message::ReleaseTournamentCutoff { identity: identity.clone() }, fixture.at + 2).unwrap();
    assert!(messages.iter().any(|m| matches!(m, Message::ReleaseTournamentCutoffReply { status: 0, .. })));
    assert!(
        messages
            .iter()
            .any(|m| matches!(m, Message::Condition { session_id, .. } if *session_id == fixture.session))
    );
    assert!(sim.cutoff_fence.is_none());
    let reply =
        sim.handle(Message::ReadTournamentCutoff { identity: identity.clone() }, fixture.at + 3).unwrap();
    assert!(matches!(&reply[..], [Message::ReadTournamentCutoffReply { status: 2 | 3, .. }]));
    let pilot = &sim.scenes[&identity.scene].pilots[&fixture.session];
    let roster = vec![(pilot.ship.spec.character_id, pilot.ship.spec.ship_id)];
    let newer = crate::link::CutoffIdentity {
        request_id: 72,
        generation: identity.generation + 1,
        start: fixture.at + SECOND,
        deadline: fixture.at + 2 * SECOND,
        ..identity.clone()
    };
    let registered = sim
        .handle(Message::RegisterTournamentCutoff { identity: newer.clone(), roster }, fixture.at + 4)
        .unwrap();
    assert!(matches!(&registered[..], [Message::RegisterTournamentCutoffReply { status: 0, .. }]));
    sim.handle(Message::ReleaseTournamentCutoff { identity }, fixture.at + 5).unwrap();
    let still_pending =
        sim.handle(Message::ReadTournamentCutoff { identity: newer }, fixture.at + 6).unwrap();
    assert!(matches!(&still_pending[..], [Message::ReadTournamentCutoffReply { status: 0, .. }]));
}

#[test]
fn tournament_release_after_restart_blocks_late_registration_without_a_loaded_scene() {
    let mut sim = sim();
    let key = SceneKey::solar_system(SYSTEM);
    let cutoff = crate::link::CutoffIdentity {
        request_id: 31,
        scene: key,
        match_id: 41,
        generation: 1,
        start: NOON + 10 * SECOND,
        deadline: NOON + 20 * SECOND,
    };
    let metrics = crate::link::MetricsIdentity {
        request_id: 32,
        scene: key,
        match_id: 41,
        generation: 1,
        start: cutoff.start,
        roster: vec![(spec().character_id, spec().ship_id, 0)],
    };
    assert!(matches!(
        &sim.handle(Message::ReleaseTournamentCutoff { identity: cutoff.clone() }, NOON).unwrap()[..],
        [Message::ReleaseTournamentCutoffReply { status: 0, .. }]
    ));
    assert!(matches!(
        &sim.handle(Message::ReleaseTournamentMetrics { identity: metrics.clone() }, NOON).unwrap()[..],
        [Message::ReleaseTournamentMetricsReply { status: 0, .. }]
    ));
    sim.handle(enter(SESSION, STATION, SYSTEM), NOON).unwrap();
    let cutoff_retry = Message::RegisterTournamentCutoff {
        identity: cutoff,
        roster: vec![(spec().character_id, spec().ship_id)],
    };
    assert!(matches!(
        &sim.handle(cutoff_retry, NOON).unwrap()[..],
        [Message::RegisterTournamentCutoffReply { status: 2, .. }]
    ));
    assert!(matches!(
        &sim.handle(Message::RegisterTournamentMetrics { identity: metrics }, NOON).unwrap()[..],
        [Message::RegisterTournamentMetricsReply { status: 2, .. }]
    ));
}

#[test]
fn tournament_restart_release_retries_keep_identity_and_allow_a_new_generation() {
    let mut sim = sim();
    let scene = SceneKey::solar_system(SYSTEM);
    let cutoff = crate::link::CutoffIdentity {
        request_id: 31,
        scene,
        match_id: 41,
        generation: 1,
        start: NOON + 10 * SECOND,
        deadline: NOON + 20 * SECOND,
    };
    let metrics = crate::link::MetricsIdentity {
        request_id: 32,
        scene,
        match_id: 41,
        generation: 1,
        start: cutoff.start,
        roster: vec![(spec().character_id, spec().ship_id, 0)],
    };
    for _ in 0..2 {
        assert!(matches!(
            &sim.handle(Message::ReleaseTournamentCutoff { identity: cutoff.clone() }, NOON).unwrap()[..],
            [Message::ReleaseTournamentCutoffReply { status: 0, .. }]
        ));
        assert!(matches!(
            &sim.handle(Message::ReleaseTournamentMetrics { identity: metrics.clone() }, NOON).unwrap()[..],
            [Message::ReleaseTournamentMetricsReply { status: 0, .. }]
        ));
    }
    let conflicting = crate::link::CutoffIdentity { start: cutoff.start + SECOND, ..cutoff.clone() };
    assert!(matches!(
        &sim.handle(Message::ReleaseTournamentCutoff { identity: conflicting }, NOON).unwrap()[..],
        [Message::ReleaseTournamentCutoffReply { status: 3, .. }]
    ));
    let conflicting = crate::link::MetricsIdentity { start: metrics.start + SECOND, ..metrics.clone() };
    assert!(matches!(
        &sim.handle(Message::ReleaseTournamentMetrics { identity: conflicting }, NOON).unwrap()[..],
        [Message::ReleaseTournamentMetricsReply { status: 2, .. }]
    ));
    sim.handle(enter(SESSION, STATION, SYSTEM), NOON).unwrap();
    let next = crate::link::CutoffIdentity { generation: 2, ..cutoff };
    assert!(matches!(
        &sim.handle(
            Message::RegisterTournamentCutoff {
                identity: next,
                roster: vec![(spec().character_id, spec().ship_id)]
            },
            NOON
        )
        .unwrap()[..],
        [Message::RegisterTournamentCutoffReply { status: 0, .. }]
    ));
    let next = crate::link::MetricsIdentity { generation: 2, ..metrics };
    assert!(matches!(
        &sim.handle(Message::RegisterTournamentMetrics { identity: next }, NOON).unwrap()[..],
        [Message::RegisterTournamentMetricsReply { status: 0, .. }]
    ));
}

#[test]
fn tournament_cutoff_is_frozen_before_a_later_command_and_release_is_final() {
    let mut sim = undocked();
    let identity = crate::link::CutoffIdentity {
        request_id: 31,
        scene: SceneKey::solar_system(SYSTEM),
        match_id: 41,
        generation: 1,
        start: NOON + SECOND,
        deadline: NOON + 3 * SECOND,
    };
    let registration = Message::RegisterTournamentCutoff {
        identity: identity.clone(),
        roster: vec![(spec().character_id, spec().ship_id)],
    };
    assert!(matches!(
        &sim.handle(registration.clone(), NOON).unwrap()[..],
        [Message::RegisterTournamentCutoffReply { status: 0, .. }]
    ));
    sim.handle(Message::Command { session_id: SESSION, command: 19, args: vec![] }, NOON + 4 * SECOND)
        .unwrap();
    let reply =
        sim.handle(Message::ReadTournamentCutoff { identity: identity.clone() }, NOON + 4 * SECOND).unwrap();
    assert!(
        matches!(&reply[..], [Message::ReadTournamentCutoffReply { status: 1, evidence, .. }] if evidence == &vec![(spec().character_id, spec().ship_id, 0)])
    );
    let released = sim
        .handle(Message::ReleaseTournamentCutoff { identity: identity.clone() }, NOON + 4 * SECOND)
        .unwrap();
    assert!(matches!(&released[..], [Message::ReleaseTournamentCutoffReply { status: 0, .. }]));
    let replay = sim.handle(registration, NOON + 4 * SECOND).unwrap();
    assert!(matches!(&replay[..], [Message::RegisterTournamentCutoffReply { status: 2 | 3, .. }]));
}

#[test]
fn abyssal_reward_cache_is_non_npc_damageable_and_retries_replay_confirmed_destruction() {
    let mut sim = sim();
    let scene = SceneKey { location_id: SYSTEM, instance_id: 880, room_index: 1 };
    ensure_abyssal(&mut sim, scene, NOON, 75_000.0, 0.0);
    let mut entity = spec();
    entity.ship_id = 8_800_001;
    entity.character_id = 0;
    entity.owner_id = 140_000_001;
    entity.type_id = 47_951;
    entity.group_id = 2_009;
    entity.category_id = 11;
    entity.max_velocity = 0.0;
    entity.modules.clear();
    let cache = crate::link::AbyssalRewardCachePlacement {
        content_id: "12345678-1234-1234-1234-123456789abc".to_string(),
        scene,
        ship: entity,
        position: [100.0, 200.0, 300.0],
        direction: [0.0, 0.0, 1.0],
    };
    let request = Message::EnsureAbyssalRewardCache { request_id: 1, cache: Box::new(cache.clone()) };
    let decoded = Message::decode(&request.payload()).unwrap();
    assert_eq!(decoded, request);
    let Message::EnsureAbyssalRewardCache { cache: received, .. } = &decoded else { panic!("cache fixture") };
    let received = received.as_ref() as *const crate::link::AbyssalRewardCachePlacement;
    assert_eq!(
        sim.handle(decoded, NOON).unwrap().last(),
        Some(&Message::EnsureAbyssalRewardCacheReply { request_id: 1, outcome: Ok(()) })
    );
    let resident = sim.scenes.get_mut(&scene).unwrap();
    let receipt = resident.abyssal_reward_caches.get(&cache.ship.ship_id).unwrap();
    assert!(std::ptr::eq(receipt.placement.as_ref(), received));
    assert_eq!(receipt.placement.as_ref(), &cache);
    assert!(receipt.destruction.is_none());
    assert!(
        std::mem::size_of::<crate::scene::AbyssalRewardCacheReceipt>()
            < std::mem::size_of::<crate::link::AbyssalRewardCachePlacement>()
    );
    let session = resident.session_of(cache.ship.ship_id).unwrap();
    assert!(!crate::npc::is_npc_session(session));
    assert!(resident.pilots[&session].ship.npc.is_none());
    assert_eq!(resident.pilots[&session].ship.spec.group_id, 2_009);
    assert_eq!(resident.unpiloted.get(&cache.ship.ship_id), Some(&session));
    assert_eq!(
        sim.handle(request.clone(), NOON).unwrap(),
        [Message::EnsureAbyssalRewardCacheReply { request_id: 1, outcome: Ok(()) }]
    );
    let resident = sim.scenes.get_mut(&scene).unwrap();
    let (_, hit) = resident.damage(cache.ship.ship_id, [1.0e12, 0.0, 0.0, 0.0], NOON + SECOND);
    assert!(hit.unwrap().destroyed);
    let destroyed = resident.destroy(session, None, NOON + SECOND);
    assert_eq!(destroyed.iter().filter(|out| matches!(out, Out::Destroyed { .. })).count(), 1);
    assert!(resident.wrecks.is_empty(), "source caches must never materialize reward cargo on their own");
    assert!(resident.session_of(cache.ship.ship_id).is_none());
    let receipt = resident.abyssal_reward_caches.get(&cache.ship.ship_id).unwrap();
    assert!(std::ptr::eq(receipt.placement.as_ref(), received));
    let expected = destroyed.iter().find(|out| matches!(out, Out::Destroyed { .. })).unwrap();
    assert_eq!(receipt.destruction.as_deref(), Some(expected));
    let expected = Sim::messages([expected.clone()]);
    let replay = sim.handle(request.clone(), NOON + 2 * SECOND).unwrap();
    assert_eq!(replay.len(), 2);
    assert_eq!(&replay[..1], expected.as_slice());
    assert!(replay.iter().any(|message| matches!(message, Message::Destroyed { ship_id, ship_type_id: 47_951, .. } if *ship_id == cache.ship.ship_id)));
    assert!(
        matches!(replay.last(), Some(Message::EnsureAbyssalRewardCacheReply { outcome: Err(reason), .. }) if reason == "ABYSSAL_CACHE_ALREADY_DESTROYED")
    );
    let mut conflict = cache;
    conflict.content_id = "22345678-1234-1234-1234-123456789abc".to_string();
    assert!(
        matches!(sim.handle(Message::EnsureAbyssalRewardCache { request_id: 2, cache: Box::new(conflict) }, NOON).unwrap().last(), Some(Message::EnsureAbyssalRewardCacheReply { outcome: Err(reason), .. }) if reason == "ABYSSAL_CACHE_IDENTITY_CONFLICT")
    );
}

#[test]
fn abyssal_rebind_combat_death_loot_return_cleanup_retires_only_scene_projectiles() {
    let mut sim = sim();
    let room = SceneKey { location_id: SYSTEM, instance_id: 879, room_index: 1 };
    let player_ship_id = 8_790_001;
    let npc_ship_id = 8_790_002;
    let cache_id = 8_790_003;
    let npc_wreck_id = 8_790_004;
    ensure_abyssal(&mut sim, room, NOON, 75_000.0, 0.0);

    sim.handle(abyssal_enter(SESSION, room, player_ship_id, [0.0, 0.0, 0.0]), NOON).unwrap();
    let relogin_session = SESSION + 100;
    assert_eq!(
        sim.handle(
            Message::RebindAbyssalSession {
                request_id: 3,
                session_id: relogin_session,
                ship_id: player_ship_id,
                scene: room,
            },
            NOON + 1,
        )
        .unwrap(),
        [Message::RebindAbyssalSessionReply { request_id: 3, outcome: Ok(()) }]
    );
    assert!(!sim.sessions.contains_key(&SESSION));
    assert_eq!(sim.sessions.get(&relogin_session), Some(&room));
    let npc_session = match sim
        .handle(
            abyssal_spawn_for(
                "12345678-1234-1234-1234-123456789abc",
                1,
                room,
                npc_ship_id,
                [2_000.0, 0.0, 0.0],
            ),
            NOON,
        )
        .unwrap()
        .first()
    {
        Some(Message::SpawnReply { outcome: Ok(session), .. }) => *session,
        other => panic!("unexpected NPC spawn reply {other:?}"),
    };
    let cache = abyssal_reward_cache(cache_id, room, [1_000.0, 500.0, 0.0]);
    sim.handle(Message::EnsureAbyssalRewardCache { request_id: 2, cache: Box::new(cache) }, NOON).unwrap();

    let effect = crate::modules::Effect {
        module_id: player_ship_id + 10,
        module_type: 12_345,
        effect_id: 101,
        fx: "effects.MissileDeployment".to_string(),
        duration_ms: 2_500.0,
        capacitor_need: 0.0,
        fallback_capacitor_need: 0.0,
        repeat: 1,
        target_id: npc_ship_id,
        turret: Some(crate::weapons::Turret {
            weapon_type_id: 12_345,
            fx: "effects.MissileDeployment".to_string(),
            raw_damage: [10.0, 0.0, 0.0, 0.0],
            optimal_range: 20_000.0,
            falloff: 0.0,
            tracking_speed: 0.0,
            signature_resolution: 40_000.0,
            charge: None,
            missile: Some(crate::missiles::Missile {
                charge_type_id: 21,
                group_id: 84,
                name: "Cleanup fixture missile".to_string(),
                radius: 1.0,
                mass: 1.0,
                agility: 1.0,
                hit_points: 1.0,
                max_velocity: 1_000.0,
                flight_time_ms: 60_000.0,
                explosion_radius: 1.0,
                explosion_velocity: 1.0,
                damage_reduction_factor: 1.0,
                damage_reduction_sensitivity: 1.0,
                dot: None,
            }),
            spool: None,
            aoe: None,
            arc: None,
            requires_gunnery: false,
        }),
        action: None,
        on: None,
        off: None,
        on_changes: Vec::new(),
        off_changes: Vec::new(),
        burns_fuel: false,
        rules: Default::default(),
    };
    let missile_id = {
        let scene = sim.scenes.get_mut(&room).unwrap();
        scene.launch_missile(relogin_session, &effect, NOON + SECOND);
        let missile_id = scene.missiles().next().expect("combat launch creates a scene missile").id;
        let (_, hit) = scene.damage(npc_ship_id, [1.0e12, 0.0, 0.0, 0.0], NOON + SECOND + 1);
        assert!(hit.unwrap().destroyed);
        let death = scene.destroy_credited(
            npc_session,
            crate::death::Credit { character_id: player_ship_id + 1, ..Default::default() },
            Some(player_ship_id),
            NOON + SECOND + 1,
        );
        assert!(
            death.iter().any(|out| matches!(out, Out::Destroyed { ship_id, .. } if *ship_id == npc_ship_id))
        );

        let cache_session = scene.session_of(cache_id).unwrap();
        let (_, cache_hit) = scene.damage(cache_id, [1.0e12, 0.0, 0.0, 0.0], NOON + SECOND + 1);
        assert!(cache_hit.unwrap().destroyed);
        let cache_death = scene.destroy(cache_session, None, NOON + SECOND + 1);
        assert!(
            cache_death
                .iter()
                .any(|out| matches!(out, Out::Destroyed { ship_id, .. } if *ship_id == cache_id))
        );
        missile_id
    };

    let loot = crate::link::WreckPlacement {
        scene: room,
        wreck_id: npc_wreck_id,
        group_id: 186,
        kind: crate::wreck::WreckKind {
            type_id: 48_120,
            name: "SDE wreck type 48120".to_string(),
            graphic_id: None,
        },
        position: [2_000.0, 0.0, 0.0],
        direction: [0.0, 0.0, 1.0],
        radius: 14.0,
        launcher_id: npc_ship_id,
        credit: crate::death::Credit { character_id: player_ship_id + 1, ..Default::default() },
        is_empty: false,
        loot_fleet_id: 0,
        anchor: crate::link::ContainerAnchor::Unspecified,
        persistent: false,
    };
    let loot_request = Message::EnsureAbyssalLootContainer {
        request_id: 9,
        content_id: "12345678-1234-1234-1234-123456789abc".to_string(),
        placement: Box::new(loot),
    };
    assert_eq!(Message::decode(&loot_request.payload()).unwrap(), loot_request);
    assert!(matches!(
        sim.handle(loot_request, NOON + SECOND + 1).unwrap().last(),
        Some(Message::EnsureAbyssalLootContainerReply { outcome: Ok(()), .. })
    ));
    let moved = sim
        .handle(
            Message::MoveAbyssalParticipant {
                request_id: 3,
                ship_id: player_ship_id,
                source: room,
                destination: SceneKey::solar_system(SYSTEM),
                preserve_source_pose: false,
                session_handoff: true,
                position: [100_000.0, 0.0, 0.0],
                direction: [0.0, 0.0, 1.0],
            },
            NOON + SECOND + 2,
        )
        .unwrap();
    assert!(
        moved
            .iter()
            .any(|message| matches!(message, Message::MoveAbyssalParticipantReply { outcome: Ok(()), .. }))
    );
    assert!(!sim.sessions.contains_key(&SESSION));
    assert_eq!(sim.sessions.get(&relogin_session), Some(&SceneKey::solar_system(SYSTEM)));

    assert!(sim.scenes[&room].wreck(npc_wreck_id).is_some());
    let cleanup = sim
        .handle(
            Message::RemoveAbyssalScene {
                request_id: 4,
                scene: room,
                settled_npc_ids: vec![npc_ship_id],
                settled_loot_ids: vec![npc_wreck_id],
            },
            NOON + SECOND + 3,
        )
        .unwrap();
    let residual_missiles: Vec<_> = sim
        .scenes
        .get(&room)
        .into_iter()
        .flat_map(|scene| {
            scene.missiles().map(|missile| (missile.id, missile.shooter.ship_id, missile.target))
        })
        .collect();
    assert!(
        sim.scenes[&SceneKey::solar_system(SYSTEM)]
            .pilots
            .values()
            .any(|pilot| pilot.ship.spec.ship_id == player_ship_id)
    );
    assert!(
        matches!(cleanup.last(), Some(Message::RemoveAbyssalSceneReply { outcome: Ok(()), .. })),
        "scene teardown should retire combat missile {missile_id} after confirmed NPC/cache death and exact loot settlement; got {cleanup:?}; residual missiles={residual_missiles:?}"
    );
    assert!(!cleanup.iter().any(|message| matches!(message, Message::Destroyed { .. })));
    assert!(!sim.scenes.contains_key(&room));
}

#[test]
fn abyssal_confirmed_loot_upsert_preserves_live_state_and_does_not_resurrect_removed_items() {
    let mut sim = sim();
    let scene = SceneKey { location_id: SYSTEM, instance_id: 881, room_index: 1 };
    ensure_abyssal(&mut sim, scene, NOON, 75_000.0, 0.0);
    let placement = crate::link::WreckPlacement {
        scene,
        wreck_id: 8_800_002,
        group_id: 12,
        kind: crate::wreck::WreckKind { type_id: 23, name: "Cargo Container".to_string(), graphic_id: None },
        position: [100.0, 200.0, 300.0],
        direction: [0.0, 0.0, 1.0],
        radius: 10.0,
        launcher_id: 8_800_001,
        credit: crate::death::Credit { character_id: 140_000_001, ..Default::default() },
        is_empty: false,
        loot_fleet_id: 0,
        anchor: crate::link::ContainerAnchor::Unspecified,
        persistent: false,
    };
    let request = Message::EnsureAbyssalLootContainer {
        request_id: 1,
        content_id: "12345678-1234-1234-1234-123456789abc".to_string(),
        placement: Box::new(placement.clone()),
    };
    assert_eq!(Message::decode(&request.payload()).unwrap(), request);
    sim.handle(request.clone(), NOON).unwrap();
    let expires = sim.scenes[&scene].wreck(placement.wreck_id).unwrap().expires_at;
    assert_eq!(
        sim.handle(request.clone(), NOON + SECOND).unwrap(),
        [Message::EnsureAbyssalLootContainerReply { request_id: 1, outcome: Ok(()) }]
    );
    assert_eq!(sim.scenes[&scene].wreck(placement.wreck_id).unwrap().expires_at, expires);
    sim.scenes.get_mut(&scene).unwrap().remove_wreck(placement.wreck_id, 0, NOON + SECOND);
    assert!(
        matches!(sim.handle(request, NOON + 2 * SECOND).unwrap().last(), Some(Message::EnsureAbyssalLootContainerReply { outcome: Err(reason), .. }) if reason == "ABYSSAL_LOOT_ALREADY_REMOVED")
    );
    assert!(sim.scenes[&scene].wreck(placement.wreck_id).is_none());
}

/// A system whose station is big enough that a ship leaving it is at once within docking range, as in the reference.
fn big_station() -> SolarSystem {
    let mut big = (*system()).clone();
    big.bodies[0].radius = 70_000.0;
    big
}

#[test]
fn public_moves_keep_live_condition_and_replay_only_matching_operation() {
    let mut other = big_station();
    other.id = SYSTEM + 1;
    let mut sim = Sim::new(Arc::new(Universe::with_systems([big_station(), other])));
    let Message::Enter(mut initial) = enter(SESSION, STATION, SYSTEM) else { panic!("enter fixture") };
    initial.ship.condition = Condition { damage: 0.2, armor_damage: 0.3, shield_charge: 0.4, charge: 0.5 };
    let ship_id = initial.ship.ship_id;
    sim.handle(Message::Enter(initial), NOON).unwrap();
    let source = SceneKey::solar_system(SYSTEM);
    let destination = SceneKey::solar_system(SYSTEM + 1);
    let before = sim.scenes.get_mut(&source).unwrap().condition(SESSION, NOON);
    let request = Message::MovePublicParticipant {
        request_id: 100,
        operation_id: "00000000-0000-0000-0000-00000000000A".to_string(),
        session_id: SESSION,
        ship_id,
        source,
        destination,
        use_anchor: false,
        position: [100.0, 200.0, 300.0],
        direction: [1.0, 0.0, 0.0],
    };
    let decoded = Message::decode(&request.payload()).unwrap();
    assert_eq!(decoded, request);
    let Message::MovePublicParticipant { operation_id, .. } = &decoded else { unreachable!() };
    assert_eq!(operation_id.len(), operation_id.capacity());
    let key_allocation = operation_id.as_ptr();
    let moved = sim.handle(decoded, NOON).unwrap();
    let (stored_key, _) = sim.public_moves.get_key_value("00000000-0000-0000-0000-00000000000A").unwrap();
    assert_eq!(stored_key.as_ptr(), key_allocation);
    assert!(!sim.public_moves.contains_key("00000000-0000-0000-0000-00000000000a"));
    assert!(matches!(moved.first(), Some(Message::MovePublicParticipantReply { outcome: Ok(()), .. })));
    assert_eq!(before, sim.scenes.get_mut(&destination).unwrap().condition(SESSION, NOON));
    assert!(sim.scenes[&source].session_of(ship_id).is_none());
    assert_eq!(
        sim.handle(request.clone(), NOON).unwrap(),
        [Message::MovePublicParticipantReply { request_id: 100, outcome: Ok(()) }]
    );
    let mut conflict = request.clone();
    if let Message::MovePublicParticipant { position, .. } = &mut conflict {
        position[0] = 101.0;
    }
    assert!(
        matches!(sim.handle(conflict, NOON).unwrap().first(), Some(Message::MovePublicParticipantReply { outcome: Err(reason), .. }) if reason == "PUBLIC_MOVE_OPERATION_CONFLICT")
    );
    let within = Message::MovePublicParticipant {
        request_id: 101,
        operation_id: "00000000-0000-0000-0000-000000000002".to_string(),
        session_id: SESSION,
        ship_id,
        source: destination,
        destination,
        use_anchor: false,
        position: [400.0, 500.0, 600.0],
        direction: [0.0, 1.0, 0.0],
    };
    assert!(matches!(
        sim.handle(within, NOON).unwrap().first(),
        Some(Message::MovePublicParticipantReply { outcome: Ok(()), .. })
    ));
    assert_eq!(before, sim.scenes.get_mut(&destination).unwrap().condition(SESSION, NOON));
    assert_eq!(sim.scenes[&destination].session_of(ship_id), Some(SESSION));
}

#[test]
fn public_entry_receipt_retains_original_box_and_exact_replay_semantics() {
    let mut sim = sim();
    let scene = SceneKey::solar_system(SYSTEM);
    let original = Enter {
        session_id: SESSION,
        scene,
        how: How::InSpace,
        station_id: 0,
        ship: spec(),
        position: Some([10_000_000.0, 0.0, 0.0]),
        direction: Some([1.0, 0.0, 0.0]),
    };
    let operation_id = "00000000-0000-0000-0000-000000000003".to_string();
    let request = |request_id, enter| Message::EnterPublicParticipant {
        request_id,
        operation_id: operation_id.clone(),
        enter: Box::new(enter),
    };
    assert_eq!(
        sim.handle(request(0, original.clone()), NOON).unwrap(),
        [Message::EnterPublicParticipantReply {
            request_id: 0,
            outcome: Err("BAD_PUBLIC_ENTRY".to_string())
        }]
    );
    assert!(sim.public_enters.is_empty());

    let wire = request(100, original.clone());
    let decoded = Message::decode(&wire.payload()).unwrap();
    assert_eq!(decoded, wire);
    let Message::EnterPublicParticipant { enter, operation_id: decoded_id, .. } = &decoded else {
        panic!("entry fixture")
    };
    assert_eq!(decoded_id.len(), decoded_id.capacity());
    let key_allocation = decoded_id.as_ptr();
    let received = enter.as_ref() as *const Enter;
    let first = sim.handle(decoded, NOON).unwrap();
    assert!(matches!(
        first.first(),
        Some(Message::EnterPublicParticipantReply { request_id: 100, outcome: Ok(()) })
    ));
    assert_eq!(sim.ships(), 1);
    let (stored_key, receipt) = sim.public_enters.get_key_value(operation_id.as_str()).unwrap();
    assert_eq!(stored_key.as_ptr(), key_allocation);
    assert!(std::ptr::eq(receipt.as_ref(), received));
    assert_eq!(receipt.as_ref(), &original);

    assert_eq!(
        sim.handle(request(101, original.clone()), NOON + SECOND).unwrap(),
        [Message::EnterPublicParticipantReply { request_id: 101, outcome: Ok(()) }]
    );
    let mut different = original.clone();
    different.ship.modules[0].type_id += 1;
    assert_eq!(
        sim.handle(request(102, different), NOON + SECOND).unwrap(),
        [Message::EnterPublicParticipantReply {
            request_id: 102,
            outcome: Err("PUBLIC_ENTRY_OPERATION_CONFLICT".to_string()),
        }]
    );
    assert_eq!(sim.public_enters.len(), 1);

    let move_request = Message::MovePublicParticipant {
        request_id: 103,
        operation_id: operation_id.clone(),
        session_id: SESSION,
        ship_id: original.ship.ship_id,
        source: scene,
        destination: scene,
        use_anchor: false,
        position: [100.0, 200.0, 300.0],
        direction: [1.0, 0.0, 0.0],
    };
    assert_eq!(
        sim.handle(move_request, NOON + SECOND).unwrap(),
        [Message::MovePublicParticipantReply {
            request_id: 103,
            outcome: Err("PUBLIC_MOVE_OPERATION_CONFLICT".to_string()),
        }]
    );

    sim.handle(Message::Leave { session_id: SESSION, why: 1 }, NOON + 2 * SECOND).unwrap();
    assert_eq!(sim.ships(), 0);
    assert_eq!(
        sim.handle(request(104, original.clone()), NOON + 3 * SECOND).unwrap(),
        [Message::EnterPublicParticipantReply {
            request_id: 104,
            outcome: Err("PUBLIC_ENTRY_REPLAY_RESIDENT_MISMATCH".to_string()),
        }]
    );
    assert_eq!(sim.ships(), 0);
    let receipt = sim.public_enters.get(operation_id.as_str()).unwrap();
    assert!(std::ptr::eq(receipt.as_ref(), received));
    assert_eq!(receipt.as_ref(), &original);
}

fn sim() -> Sim {
    Sim::new(Arc::new(Universe::with_systems([big_station()])))
}

fn enter(session: SessionId, station_id: i64, system: i32) -> Message {
    Message::Enter(Box::new(Enter {
        session_id: session,
        scene: SceneKey::solar_system(system),
        how: How::Undock,
        station_id,
        ship: spec(),
        position: None,
        direction: None,
    }))
}

#[test]
fn departed_session_drone_orders_receive_correlated_results() {
    let mut sim = sim();
    for command in 1..=10 {
        let message = Message::DroneCommand {
            session_id: SESSION,
            command,
            target_id: 0,
            drone_ids: vec![101, 102],
            control_range: 0.0,
        };
        assert_eq!(
            sim.handle(message, NOON).unwrap(),
            [Message::DroneResults {
                session_id: SESSION,
                command,
                results: vec![(101, "NOT_CONTROLLED".to_string()), (102, "NOT_CONTROLLED".to_string())],
            }]
        );
    }
}

#[test]
fn aggression_settings_update_the_current_controller_and_acknowledge_without_drone_ids() {
    let mut sim = sim();
    sim.handle(enter(SESSION, STATION, SYSTEM), NOON).unwrap();
    for enabled in [false, true] {
        let message = Message::DroneCommand {
            session_id: SESSION,
            command: 12,
            target_id: i64::from(enabled),
            drone_ids: Vec::new(),
            control_range: 0.0,
        };
        assert_eq!(
            sim.handle(message, NOON).unwrap(),
            [Message::DroneResults { session_id: SESSION, command: 12, results: Vec::new() }]
        );
        assert_eq!(sim.scene_of(SESSION).unwrap().pilots[&SESSION].drones_aggressive, enabled);
    }
}

fn launch_nearby_drone(sim: &mut Sim, drone_id: i64) {
    let mut drone = spec();
    drone.ship_id = drone_id;
    drone.character_id = 0;
    drone.type_id = 2_454;
    drone.category_id = 18;
    let flight = DroneFlight {
        weapon: None,
        graphic_id: 0,
        orbit_distance: 700.0,
        attack_range: 2_500.0,
        cruise_fraction: 0.25,
        work: crate::drones::DroneWorkProfile::default(),
        effect: None,
    };
    sim.scenes
        .get_mut(&SceneKey::solar_system(SYSTEM))
        .unwrap()
        .launch_drone(SESSION, drone, flight, NOON)
        .unwrap();
}

#[test]
fn last_logoff_keeps_each_scoop_until_the_host_decides() {
    let key = SceneKey::solar_system(SYSTEM);
    let ids = [9_988_400_003_716, 9_988_400_003_717];
    for commit_last in [true, false] {
        let mut sim = undocked();
        for id in ids {
            launch_nearby_drone(&mut sim, id);
        }
        let left = sim.handle(Message::Leave { session_id: SESSION, why: 1 }, NOON).unwrap();
        assert!(!sim.sessions.contains_key(&SESSION));
        for (index, id) in ids.into_iter().enumerate() {
            assert!(left.iter().any(|m| matches!(m,
                Message::DroneScooped { session_id: SESSION, drone_id, .. } if *drone_id == id)));
            let now = NOON + (index as i64 + 1) * SECOND;
            sim.poll(now);
            assert!(sim.scenes.contains_key(&key));
            let finish = Message::DroneCommand {
                session_id: SESSION,
                command: 11,
                target_id: i64::from(index == 0 || commit_last),
                drone_ids: vec![id],
                control_range: 0.0,
            };
            let reply = sim.handle(finish.clone(), now).unwrap();
            assert!(reply.iter().any(|m| matches!(m,
                Message::DroneResults { session_id: SESSION, command: 11, results }
                    if results == &[(id, String::new())])));
            if index == 1 && !commit_last {
                let retry = sim.handle(finish, now).unwrap();
                assert!(matches!(&retry[..], [Message::DroneResults { results, .. }]
                    if results == &[(id, "SCOOP_NOT_PENDING".to_string())]));
            }
        }
        sim.poll(NOON + 3 * SECOND);
        if commit_last {
            assert!(!sim.scenes.contains_key(&key));
        } else {
            let scene = &sim.scenes[&key];
            let remaining = scene.session_of(ids[1]).unwrap();
            assert_eq!(scene.controller_of_drone(remaining), Some(0));
            assert!(!scene.scoop_pending(remaining));
        }
    }
}

#[test]
fn finishing_a_scoop_acknowledges_only_after_the_drone_left_the_scene() {
    let mut sim = sim();
    sim.handle(enter(SESSION, STATION, SYSTEM), NOON).unwrap();
    let drone_id = 9_988_400_003_716;
    launch_nearby_drone(&mut sim, drone_id);

    for (command, target_id, now) in [(4, 0, NOON + 1), (10, 0, NOON + 2)] {
        sim.handle(
            Message::DroneCommand {
                session_id: SESSION,
                command,
                target_id,
                drone_ids: [drone_id].into(),
                control_range: 20_000.0,
            },
            now,
        )
        .unwrap();
    }
    assert!(sim.scenes[&SceneKey::solar_system(SYSTEM)].session_of(drone_id).is_some());

    let finished = sim
        .handle(
            Message::DroneCommand {
                session_id: SESSION,
                command: 11,
                target_id: 1,
                drone_ids: [drone_id].into(),
                control_range: 0.0,
            },
            NOON + 3,
        )
        .unwrap();

    assert!(finished.iter().any(|message| matches!(
        message,
        Message::DroneResults { session_id, command: 11, .. } if *session_id == SESSION
    )));
    assert!(sim.scenes[&SceneKey::solar_system(SYSTEM)].session_of(drone_id).is_none());
}

#[test]
fn visible_ship_query_uses_the_bound_ballpark_and_checks_the_observer() {
    let mut sim = sim();
    let scene = SceneKey::solar_system(SYSTEM);
    let own = spec().ship_id;
    sim.handle(enter(SESSION, STATION, SYSTEM), NOON).unwrap();
    let Message::Enter(mut neighbor) = enter(SESSION + 1, STATION, SYSTEM) else { unreachable!() };
    neighbor.ship.ship_id = own + 1;
    neighbor.ship.character_id += 1;
    sim.handle(Message::Enter(neighbor), NOON).unwrap();
    let Message::Enter(mut distant) = enter(SESSION + 2, 0, SYSTEM) else { unreachable!() };
    distant.how = How::InSpace;
    distant.position = Some([1.0e12, 1.0e12, 1.0e12]);
    distant.direction = Some([1.0, 0.0, 0.0]);
    distant.ship.ship_id = own + 2;
    distant.ship.character_id += 2;
    sim.handle(Message::Enter(distant), NOON).unwrap();
    let query = |scene, ship_id, same_grid| Message::GetVisibleShips {
        request_id: 8,
        session_id: SESSION,
        scene,
        ship_id,
        same_grid,
    };
    let answer = |ship_ids| [Message::GetVisibleShipsReply { request_id: 8, ship_ids }];
    assert_eq!(sim.handle(query(scene, own, false), NOON).unwrap(), answer(vec![own]));
    let mut grid = sim.handle(query(scene, own, true), NOON).unwrap();
    let Message::GetVisibleShipsReply { ship_ids, .. } = &mut grid[0] else { unreachable!() };
    ship_ids.sort_unstable();
    assert_eq!(grid, answer(vec![own, own + 1]));
    sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    assert_eq!(sim.handle(query(scene, own, false), NOON).unwrap(), answer(vec![own, own + 1]));
    assert_eq!(sim.handle(query(scene, own + 1, true), NOON).unwrap(), answer(vec![]));
    assert_eq!(
        sim.handle(query(SceneKey::solar_system(SYSTEM + 1), own, true), NOON).unwrap(),
        answer(vec![])
    );
}

#[test]
fn site_containers_are_sent_to_the_first_pilot_on_warp_in_and_to_a_pilot_already_nearby() {
    let mut sim = sim();
    let position = [1e9, 2e9, 3e9];
    let can = crate::link::DeployedPlacement {
        solar_system_id: SYSTEM,
        deployable_id: 1_990_000_101,
        name: "Smuggler Dead Drop".to_string(),
        type_id: 63_871,
        group_id: 306,
        position,
        radius: 50.0,
        owner_id: 0,
        corporation_id: 0,
        alliance_id: 0,
        ship_id: 0,
        lifetime_ms: 600_000.0,
    };
    let place = |sim: &mut Sim, can, at| sim.handle(Message::Deployed(Box::new(can)), at).unwrap();
    let slim_for = |messages: &[Message], container_id| {
        messages
            .iter()
            .filter(|m| matches!(m, Message::Notify { session_id: SESSION, name, .. } if name == "DoDestinyUpdate"))
            .flat_map(destiny_actions)
            .filter_map(|(name, args)| match (name.as_str(), args.as_slice()) {
                ("AddBalls2", [Value::Tuple(chunk)]) => match chunk.as_slice() {
                    [Value::Buffer(ball), Value::List(slims)] => {
                        slims.first().cloned().map(|slim| (ball.clone(), slim))
                    }
                    _ => None,
                },
                _ => None,
            })
            .filter(|(_, slim)| object_field(slim, "itemID").and_then(wire_integer) == Some(container_id))
            .collect::<Vec<_>>()
    };

    assert!(place(&mut sim, can.clone(), NOON).is_empty());
    sim.handle(enter(SESSION, STATION, SYSTEM), NOON).unwrap();
    sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    assert!(slim_for(&sim.poll(NOON + SECOND), can.deployable_id).is_empty());

    let accepted = sim
        .handle(
            Message::Command {
                session_id: SESSION,
                command: 21,
                args: [position.as_slice(), &[0.0]].concat(),
            },
            NOON + 2 * SECOND,
        )
        .unwrap();
    assert!(accepted.iter().any(|m| matches!(m, Message::Accepted { session_id: SESSION, command: 21, .. })));
    let landing = NOON + 120 * SECOND;
    let received = slim_for(&sim.poll(landing), can.deployable_id);
    let [(ball, slim)] = received.as_slice() else { panic!("expected one site container: {received:?}") };
    assert_eq!(object_field(slim, "categoryID").and_then(wire_integer), Some(11));
    assert_eq!(object_field(slim, "groupID").and_then(wire_integer), Some(306));
    let flags = ball[5 + 8 + 1 + 4 + 24]; // State header, ID, mode, radius and position.
    assert_ne!(flags & eve_destiny::ball::flag::IS_INTERACTIVE, 0);

    let nearby = crate::link::DeployedPlacement { deployable_id: can.deployable_id + 1, ..can };
    let added = place(&mut sim, nearby.clone(), landing);
    assert_eq!(slim_for(&added, nearby.deployable_id).len(), 1);
    assert!(place(&mut sim, nearby, landing).is_empty());
}

#[test]
fn a_mobile_depot_reinforces_at_quarter_shield_then_loses_protection() {
    let mut sim = undocked();
    sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    let key = SceneKey::solar_system(SYSTEM);
    let scene = sim.scenes.get_mut(&key).unwrap();
    let ship = &scene.pilots[&SESSION].ship;
    let p = ship.position;
    let mut depot = crate::scene::tests::structure_placement(scene, NOON);
    depot.group_id = crate::world::MOBILE_DEPOT_GROUP;
    depot.type_id = 33_473;
    depot.radius = 50.0;
    depot.position = [p.x + ship.spec.radius + 50.0 + 2_500.0, p.y, p.z];
    depot.status = crate::world::StructureStatus { state: 210, ..Default::default() };
    let id = depot.structure_id;
    scene.place_structure(depot.clone(), NOON);
    let partial = scene.damage_structure(id, [100.0, 0.0, 0.0, 0.0], NOON);
    let [Out::StructureDamaged { attack: Some(snapshot), depleted: None, .. }] = &partial[..] else {
        panic!("a non-depleting hit must reach the host");
    };
    assert_eq!(snapshot.shield, 0.9);
    depot.condition = Some(scene.structure_health[&id].condition_at(NOON));
    scene.remove_structure(id, NOON);
    scene.place_structure(depot, NOON);
    assert_eq!(scene.structure_health[&id].state_at(NOON).shield, 0.9);
    assert!((scene.distance_to_site_container(SESSION, id, NOON).unwrap() - 2_500.0).abs() < 0.001);
    let body = scene.structure_body(id).unwrap();
    assert_eq!(body.category_id, 22);
    assert!(!scene.warp_disrupted_at(body.position, NOON));
    let hit = scene.damage_structure(id, [800.0, 0.0, 0.0, 0.0], NOON);
    assert!(matches!(hit[..], [Out::StructureDamaged { depleted: Some(crate::health::Layer::Shield), .. }]));
    let state = scene.structure_health[&id].state_at(NOON);
    assert_eq!((state.shield, state.armor, state.structure), (0.25, 1.0, 1.0));
    assert!(scene.damage_structure(id, [1e6; 4], NOON + 1).is_empty());
    scene.set_structure_state(
        id,
        crate::world::StructureStatus { state: 212, ..Default::default() },
        NOON + 2,
    );
    let hit = scene.damage_structure(id, [1e6; 4], NOON + 3);
    assert!(hit.iter().any(|event| matches!(
        event,
        Out::StructureDamaged { depleted: Some(crate::health::Layer::Structure), .. }
    )));
    scene.remove_structure(id, NOON + 4);
    assert_eq!(scene.distance_to_site_container(SESSION, id, NOON + 4), None);
}

#[test]
fn cargo_measure_reaches_only_local_site_containers_and_stops_after_ball_removal() {
    let mut sim = undocked();
    sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    let pilot = &sim.scenes[&SceneKey::solar_system(SYSTEM)].pilots[&SESSION];
    let ship = pilot.ship.position;
    let offset = pilot.ship.spec.radius + 50.0 + 2_000.0;
    let container = crate::link::DeployedPlacement {
        solar_system_id: SYSTEM,
        deployable_id: 1_990_000_101,
        name: "Site cache".to_string(),
        type_id: 63_871,
        group_id: 306,
        position: [ship.x + offset, ship.y, ship.z],
        radius: 50.0,
        owner_id: 0,
        corporation_id: 0,
        alliance_id: 0,
        ship_id: 0,
        lifetime_ms: 600_000.0,
    };
    let measure = |sim: &mut Sim, target: i64| {
        sim.handle(
            Message::Command {
                session_id: SESSION,
                command: crate::link::COMMAND_MEASURE,
                args: vec![target as f64],
            },
            NOON,
        )
        .unwrap()
    };
    for (index, group_id) in [306, 1207, 314, 952].into_iter().enumerate() {
        let id = container.deployable_id + index as i64;
        let placement = crate::link::DeployedPlacement { deployable_id: id, group_id, ..container.clone() };
        let added = sim.handle(Message::Deployed(Box::new(placement)), NOON).unwrap();
        if group_id == 1207 {
            assert!(added.iter().flat_map(destiny_actions).any(|(name, args)| {
                let ("AddBalls2", [Value::Tuple(chunk)]) = (name.as_str(), args.as_slice()) else {
                    return false;
                };
                let [_, Value::List(slims)] = chunk.as_slice() else { return false };
                slims.iter().any(|slim| {
                    matches!(object_field(slim, "lootRights"),
                    Some(Value::List(rights)) if rights.last() == Some(&Value::Bool(true)))
                })
            }));
        }
        assert!(matches!(measure(&mut sim, id).as_slice(),
            [Message::Measured { distance: Some(distance), .. }] if (*distance - 2_000.0).abs() < 1e-3));
        let removed = sim.handle(Message::RemoveDeployed { deployable_id: id }, NOON).unwrap();
        assert!(removed.iter().flat_map(destiny_actions).any(|(name, _)| name == "RemoveBalls"));
        assert!(matches!(measure(&mut sim, id).as_slice(), [Message::Measured { distance: None, .. }]));
    }
    let field = crate::link::DeployedPlacement { group_id: 0, ..container };
    let id = field.deployable_id;
    let mut remote =
        crate::link::DeployedPlacement { deployable_id: id + 10, group_id: 306, ..field.clone() };
    remote.position[0] += crate::visibility::GRID_BOX;
    let remote_id = remote.deployable_id;
    sim.handle(Message::Deployed(Box::new(remote)), NOON).unwrap();
    assert!(matches!(measure(&mut sim, remote_id).as_slice(), [Message::Measured { distance: None, .. }]));
    sim.handle(Message::Deployed(Box::new(field)), NOON).unwrap();
    assert!(matches!(measure(&mut sim, id).as_slice(), [Message::Measured { distance: None, .. }]));
}

fn site_beacon(solar_system_id: i32) -> crate::link::DeployedPlacement {
    crate::link::DeployedPlacement {
        solar_system_id,
        deployable_id: 7_000_000_000_000_001,
        name: "Override Transfer Array".to_string(),
        type_id: 10_645,
        group_id: 310,
        position: [4.0e12, 0.0, 0.0],
        radius: 1.0,
        owner_id: 500_019,
        corporation_id: 0,
        alliance_id: 0,
        ship_id: 0,
        lifetime_ms: 600_000.0,
    }
}

#[test]
fn an_in_system_move_before_bind_leaves_the_first_state_to_the_ballpark() {
    let mut sim = undocked();
    let system = SceneKey::solar_system(SYSTEM);
    let at = NOON + SECOND;
    sim.handle(Message::Deployed(Box::new(site_beacon(SYSTEM))), at).unwrap();
    let movement = |request_id, position| Message::MovePublicParticipant {
        request_id,
        operation_id: format!("00000000-0000-0000-0000-{request_id:012}"),
        session_id: SESSION,
        ship_id: spec().ship_id,
        source: system,
        destination: system,
        use_anchor: false,
        position,
        direction: [1.0, 0.0, 0.0],
    };
    let moved = sim.handle(movement(1, [1.0e9, 2.0e9, 3.0e9]), at).unwrap();
    assert!(matches!(moved.first(), Some(Message::MovePublicParticipantReply { outcome: Ok(()), .. })));

    // Michelle drops updates until AddBallpark creates the park. A poll can then beat its remote bind.
    let updates = |messages: &[Message]| {
        messages
            .iter()
            .filter(|m| matches!(m, Message::Notify { session_id: SESSION, name, .. } if name == "DoDestinyUpdate"))
            .flat_map(stamped_destiny_actions)
            .collect::<Vec<_>>()
    };
    let polled = updates(&sim.poll(at + SECOND / 4));
    let bound = updates(&sim.handle(Message::Bind { session_id: SESSION }, at + SECOND / 2).unwrap());
    let (stamp, name, args) = bound.first().expect("bind state");
    assert_eq!(name, "SetState");
    assert_eq!(object_field(&args[0], "ego").and_then(wire_integer), Some(spec().ship_id));

    // FlushState appends equal stamps. RealFlushState only installs a SetState at the head of the tick.
    let first = polled.iter().chain(&bound).find(|(tick, _, _)| tick == stamp).unwrap();
    assert_eq!(first.1, "SetState", "first action at stamp {stamp}");
    assert!(updates(&moved).is_empty() && polled.is_empty(), "the move cannot assume the park exists");
    assert!(updates(&sim.poll(at + SECOND)).iter().any(|(_, name, _)| name == "AddBalls2"));

    // A bound park is retained in the same system, so the next move must refresh it without another bind.
    let again = sim.handle(movement(2, [3.0e9, 2.0e9, 1.0e9]), at + 2 * SECOND).unwrap();
    assert_eq!(updates(&again).first().unwrap().1, "SetState");
}

#[test]
fn a_pilot_moved_to_a_system_with_a_site_beacon_gets_its_set_state_first_and_the_beacon_at_every_visit() {
    let mut other = (*system()).clone();
    other.id = SYSTEM + 1;
    let mut sim = Sim::new(Arc::new(Universe::with_systems([big_station(), other])));
    let Message::Enter(initial) = enter(SESSION, STATION, SYSTEM) else { panic!("enter fixture") };
    let ship_id = initial.ship.ship_id;
    sim.handle(Message::Enter(initial), NOON).unwrap();
    sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    // another pilot keeps the other system's scene, and so the beacon, while this one is away
    let mut resident = spec();
    resident.ship_id += 1_000;
    resident.character_id += 1_000;
    resident.owner_id += 1_000;
    let Message::Enter(mut stay) = enter(SESSION + 1, STATION, SYSTEM + 1) else { panic!("enter fixture") };
    (stay.ship, stay.how, stay.station_id) = (resident, How::InSpace, 0);
    (stay.position, stay.direction) = (Some([9.0e11, 0.0, 0.0]), Some([1.0, 0.0, 0.0]));
    sim.handle(Message::Enter(stay), NOON).unwrap();
    let beacon = site_beacon(SYSTEM + 1);
    sim.handle(Message::Deployed(Box::new(beacon)), NOON).unwrap();
    let names = |out: &[Message]| -> Vec<String> {
        out.iter()
            .filter(|m| matches!(m, Message::Notify { session_id: SESSION, name, .. } if name == "DoDestinyUpdate"))
            .flat_map(destiny_actions)
            .map(|(name, _)| name)
            .collect()
    };
    let second = crate::scene::TICKS_PER_SECOND;
    let mut at = NOON;
    for visit in 1..=4 {
        let (from, to) = if visit % 2 == 1 { (SYSTEM, SYSTEM + 1) } else { (SYSTEM + 1, SYSTEM) };
        at += 10 * second;
        let mut before = sim
            .handle(
                Message::MovePublicParticipant {
                    request_id: visit,
                    operation_id: format!("00000000-0000-0000-0000-{visit:012}"),
                    session_id: SESSION,
                    ship_id,
                    source: SceneKey::solar_system(from),
                    destination: SceneKey::solar_system(to),
                    use_anchor: false,
                    position: [1.0e9, 2.0e9, 3.0e9],
                    direction: [1.0, 0.0, 0.0],
                },
                at,
            )
            .unwrap();
        assert!(matches!(before.first(), Some(Message::MovePublicParticipantReply { outcome: Ok(()), .. })));
        before.extend(sim.poll(at + second / 4));
        assert_eq!(names(&before), Vec::<String>::new(), "visit {visit}: an update came ahead of the bind");
        let bound = sim.handle(Message::Bind { session_id: SESSION }, at + second / 2).unwrap();
        assert_eq!(names(&bound).first().map(String::as_str), Some("SetState"), "visit {visit}");
        if to == SYSTEM + 1 {
            let polled = names(&sim.poll(at + second));
            assert!(polled.iter().any(|name| name == "AddBalls2"), "visit {visit}: no beacon in {polled:?}");
            let again = names(&sim.poll(at + 2 * second));
            assert!(!again.iter().any(|name| name == "AddBalls2"), "visit {visit}: the beacon came twice");
        }
    }
}

#[test]
fn a_site_beacon_is_held_by_a_pilot_anywhere_in_the_system_until_the_host_takes_it_out() {
    let mut sim = undocked();
    sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    let ship = sim.scenes[&SceneKey::solar_system(SYSTEM)].pilots[&SESSION].ship.position;
    let beacon = crate::link::DeployedPlacement {
        solar_system_id: SYSTEM,
        deployable_id: 7_000_000_000_000_001,
        name: "Override Transfer Array".to_string(),
        type_id: 10_645,
        group_id: 310,
        position: [ship.x + 4.0e12, ship.y, ship.z],
        radius: 1.0,
        owner_id: 500_019,
        corporation_id: 0,
        alliance_id: 0,
        ship_id: 0,
        lifetime_ms: 600_000.0,
    };
    let id = beacon.deployable_id;
    let added = sim.handle(Message::Deployed(Box::new(beacon)), NOON).unwrap();
    let slims: Vec<_> = added
        .iter()
        .flat_map(destiny_actions)
        .filter_map(|(name, args)| match (name.as_str(), args.as_slice()) {
            ("AddBalls2", [Value::Tuple(chunk)]) => match chunk.as_slice() {
                [_, Value::List(slims)] => Some(slims.clone()),
                _ => None,
            },
            _ => None,
        })
        .flatten()
        .collect();
    let [slim] = slims.as_slice() else { panic!("expected one beacon: {slims:?}") };
    assert_eq!(object_field(slim, "groupID").and_then(wire_integer), Some(310));
    assert_eq!(object_field(slim, "categoryID").and_then(wire_integer), Some(2));
    assert_eq!(object_field(slim, "ownerID").and_then(wire_integer), Some(500_019));

    let removed =
        |out: &[Message]| out.iter().flat_map(destiny_actions).any(|(name, _)| name == "RemoveBalls");
    let polled = sim.poll(NOON + 2 * crate::scene::TICKS_PER_SECOND);
    assert!(!removed(&polled), "a poll keeps the far beacon in the pilot's view");
    let gone = sim.handle(Message::RemoveDeployed { deployable_id: id }, NOON).unwrap();
    assert!(removed(&gone));
}

#[test]
fn a_wormhole_end_placed_in_a_system_nobody_is_in_is_still_there_after_a_poll() {
    // the host places the ends of a system before a ship jumps into it; the poll must not drop their scene while the ship is on its way
    let mut sim = sim();
    let end = crate::link::WormholePlacement {
        wormhole_id: 1_050_000_001,
        solar_system_id: SYSTEM,
        name: "Wormhole".to_string(),
        type_id: 34_134,
        group_id: 988,
        position: [5_000.0, 0.0, 0.0],
        radius: 3_000.0,
        destination_system_id: 31_000_001,
        destination_end: 1_050_000_002,
        destination_class: 2,
        nebula_type_id: 6_543,
        wormhole_age: 0,
        wormhole_size: 1.0,
        max_ship_jump_mass_category: 3,
        destination_position: [0.0, 0.0, 5_000.0],
        destination_radius: 3_000.0,
        max_jump_mass: 1.0e8,
    };
    sim.handle(Message::PlaceWormhole(Box::new(end)), NOON).unwrap();
    sim.poll(NOON + 5 * SECOND);
    assert!(
        sim.scenes
            .get(&SceneKey::solar_system(SYSTEM))
            .is_some_and(|scene| scene.wormhole_index(1_050_000_001).is_some()),
        "the end was dropped with its scene"
    );
}

#[test]
fn wormhole_jumps_move_the_same_ship_to_the_paired_end_and_back() {
    let other_system = 31_000_001;
    let mut other = big_station();
    other.id = other_system;
    let mut sim = Sim::new(Arc::new(Universe::with_systems([big_station(), other])));
    let near = crate::link::WormholePlacement {
        wormhole_id: 1_050_000_001,
        solar_system_id: SYSTEM,
        name: "Wormhole".to_string(),
        type_id: 34_134,
        group_id: 988,
        position: [2_000_000.0, 0.0, 0.0],
        radius: 3_000.0,
        destination_system_id: other_system,
        destination_end: 1_050_000_002,
        destination_class: 2,
        nebula_type_id: 6_543,
        wormhole_age: 0,
        wormhole_size: 1.0,
        max_ship_jump_mass_category: 3,
        destination_position: [3_000_000.0, 0.0, 0.0],
        destination_radius: 3_000.0,
        max_jump_mass: 1.0e8,
    };
    let far = crate::link::WormholePlacement {
        wormhole_id: near.destination_end,
        solar_system_id: near.destination_system_id,
        position: near.destination_position,
        destination_system_id: near.solar_system_id,
        destination_end: near.wormhole_id,
        destination_class: 7,
        destination_position: near.position,
        ..near.clone()
    };
    sim.handle(Message::PlaceWormhole(Box::new(near.clone())), NOON).unwrap();
    let ship = spec();
    let ship_id = ship.ship_id;
    sim.handle(
        Message::Enter(Box::new(Enter {
            session_id: SESSION,
            scene: SceneKey::solar_system(SYSTEM),
            how: How::InSpace,
            station_id: 0,
            ship,
            position: Some([near.position[0] + near.radius + 4_000.0, 0.0, 0.0]),
            direction: Some([1.0, 0.0, 0.0]),
        })),
        NOON,
    )
    .unwrap();

    let incomplete = sim
        .handle(
            Message::Command { session_id: SESSION, command: 9, args: vec![near.wormhole_id as f64, 0.0] },
            NOON,
        )
        .unwrap();
    assert!(incomplete.iter().any(|message| matches!(message, Message::Refused {
        session_id: SESSION, command: 9, reason
    } if reason == "DESTINATION_UNAVAILABLE")));
    assert!(!incomplete.iter().any(|message| matches!(message, Message::Jumping { .. })));
    sim.handle(Message::PlaceWormhole(Box::new(far.clone())), NOON).unwrap();

    for (source, destination, now) in [(&near, &far, NOON), (&far, &near, NOON + 60 * SECOND)] {
        let source_key = SceneKey::solar_system(source.solar_system_id);
        let destination_key = SceneKey::solar_system(destination.solar_system_id);
        assert_eq!(sim.sessions[&SESSION], source_key);
        sim.handle(Message::Bind { session_id: SESSION }, now).unwrap();
        // The client approaches to within 5 km before calling WormholeJump.
        sim.scenes.get_mut(&source_key).unwrap().pilots.get_mut(&SESSION).unwrap().ship.position =
            Vec3::new(source.position[0] + source.radius + 4_000.0, 0.0, 0.0);
        let queued = sim
            .handle(
                Message::Command {
                    session_id: SESSION,
                    command: 9,
                    args: vec![source.wormhole_id as f64, 0.0],
                },
                now,
            )
            .unwrap();
        assert!(queued.iter().any(|message| matches!(message, Message::Jumping {
            session_id: SESSION, destination_system, destination_gate, ..
        } if *destination_system == destination.solar_system_id && *destination_gate == destination.wormhole_id)));

        let arrived = sim.poll(now + 6 * SECOND);
        assert!(arrived.iter().any(|message| matches!(message, Message::Jumped {
            session_id: SESSION, from_system, from_gate, to_system, to_gate
        } if (*from_system, *from_gate, *to_system, *to_gate)
            == (source.solar_system_id, source.wormhole_id, destination.solar_system_id, destination.wormhole_id))));
        assert_eq!(sim.sessions[&SESSION], destination_key);
        assert_eq!(sim.scenes[&source_key].session_of(ship_id), None);
        let scene = &sim.scenes[&destination_key];
        assert_eq!(scene.session_of(ship_id), Some(SESSION));
        assert_eq!(scene.pilots[&SESSION].ego_cloak_mode(), 2);
        let exit = scene.system().body(destination.wormhole_id).expect("paired end in destination scene");
        let ship = &scene.pilots[&SESSION].ship;
        let distance = crate::gate::surface_distance(exit, ship.position, ship.spec.radius);
        assert!((distance - crate::gate::ARRIVAL_CLEARANCE).abs() < 1e-6, "{distance}");
    }
}

#[test]
fn scoop_removes_an_abandoned_ship_from_the_scene_before_acknowledging_it() {
    let mut simulation = sim();
    let scene_key = SceneKey::solar_system(SYSTEM);
    simulation.handle(enter(SESSION, STATION, SYSTEM), NOON).unwrap();
    let mut observer = spec();
    observer.ship_id += 1;
    observer.character_id += 1;
    observer.owner_id += 1;
    observer.corporation_id += 1;
    for module in &mut observer.modules {
        module.item_id += 1;
    }
    simulation
        .handle(
            Message::Enter(Box::new(Enter {
                session_id: SESSION + 1,
                scene: scene_key,
                how: How::Undock,
                station_id: STATION,
                ship: observer,
                position: None,
                direction: None,
            })),
            NOON,
        )
        .unwrap();
    simulation.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    simulation.handle(Message::Bind { session_id: SESSION + 1 }, NOON).unwrap();
    let ship_id = spec().ship_id;
    simulation.handle(Message::Leave { session_id: SESSION, why: 3 }, NOON + SECOND).unwrap();
    assert!(simulation.scenes[&scene_key].unpiloted.contains_key(&ship_id));

    let removed = simulation
        .handle(Message::RemoveUnpilotedShip { request_id: 91, scene: scene_key, ship_id }, NOON + 2 * SECOND)
        .unwrap();

    assert!(matches!(removed.last(), Some(Message::RemoveUnpilotedShipReply {
        request_id: 91, scene, ship_id: reply_ship_id, outcome: Ok(true)
    }) if *scene == scene_key && *reply_ship_id == ship_id));
    assert!(!simulation.scenes[&scene_key].unpiloted.contains_key(&ship_id));
    assert!(!simulation.scenes[&scene_key].pilots.values().any(|pilot| pilot.ship.spec.ship_id == ship_id));
    assert!(removed.iter().any(|message| matches!(message,
        Message::Notify { session_id, name, .. }
            if *session_id == SESSION + 1 && name == "DoDestinyUpdate")));

    let absent = simulation
        .handle(Message::RemoveUnpilotedShip { request_id: 92, scene: scene_key, ship_id }, NOON + 3 * SECOND)
        .unwrap();
    assert!(matches!(absent.as_slice(), [Message::RemoveUnpilotedShipReply { outcome: Ok(false), .. }]));
}

#[test]
fn an_unbound_ejected_staging_session_does_not_keep_a_ballpark_widow() {
    let mut simulation = sim();
    let scene_key = SceneKey::solar_system(SYSTEM);
    let ship_id = spec().ship_id;
    simulation
        .handle(
            Message::Enter(Box::new(Enter {
                session_id: SESSION,
                scene: scene_key,
                how: How::InSpace,
                station_id: 0,
                ship: spec(),
                position: Some([100.0, 0.0, 0.0]),
                direction: Some([1.0, 0.0, 0.0]),
            })),
            NOON,
        )
        .unwrap();

    simulation.handle(Message::Leave { session_id: SESSION, why: 3 }, NOON + SECOND).unwrap();

    let scene = &simulation.scenes[&scene_key];
    assert!(scene.unpiloted.contains_key(&ship_id), "the restored hull stays targetable");
    assert!(!scene.awaiting_respawn(SESSION), "a synthetic session has no client ballpark to preserve");
    assert!(!simulation.widowed.contains_key(&SESSION));
    assert!(!simulation.sessions.contains_key(&SESSION));
}

#[test]
fn a_combat_logoff_leave_keeps_the_hull_without_a_client_ballpark_widow() {
    let mut simulation = sim();
    let scene_key = SceneKey::solar_system(SYSTEM);
    let ship_id = spec().ship_id;
    simulation.handle(enter(SESSION, STATION, SYSTEM), NOON).unwrap();
    simulation.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();

    simulation.handle(Message::Leave { session_id: SESSION, why: 5 }, NOON + SECOND).unwrap();

    let scene = &simulation.scenes[&scene_key];
    assert!(scene.unpiloted.contains_key(&ship_id), "the hull remains in the scene");
    assert!(!scene.pilots.contains_key(&SESSION));
    assert!(!simulation.widowed.contains_key(&SESSION));
    assert!(!simulation.sessions.contains_key(&SESSION));
}

#[test]
fn host_wormhole_slim_updates_reach_bound_pilots_as_slim_item_changes() {
    let mut sim = undocked();
    sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    let end = crate::link::WormholePlacement {
        wormhole_id: 1_050_000_001,
        solar_system_id: SYSTEM,
        name: "Wormhole E004".to_string(),
        type_id: 34_134,
        group_id: 988,
        position: [1_100_000.0, 0.0, 0.0],
        radius: 3_000.0,
        destination_system_id: 31_000_001,
        destination_end: 1_050_000_002,
        destination_class: 2,
        nebula_type_id: 1_234,
        wormhole_age: 0,
        wormhole_size: 1.0,
        max_ship_jump_mass_category: 3,
        destination_position: [0.0, 0.0, 5_000.0],
        destination_radius: 3_000.0,
        max_jump_mass: 1.0e8,
    };
    sim.handle(Message::PlaceWormhole(Box::new(end)), NOON).unwrap();

    let age = sim
        .handle(
            Message::SetSlimField {
                item_id: 1_050_000_001,
                name: "wormholeAge".into(),
                value: crate::link::SlimValue::Int(2),
                recipient: None,
            },
            NOON + 1,
        )
        .unwrap();
    let size = sim
        .handle(
            Message::SetSlimField {
                item_id: 1_050_000_001,
                name: "wormholeSize".into(),
                value: crate::link::SlimValue::Real(0.4),
                recipient: None,
            },
            NOON + 2,
        )
        .unwrap();

    assert_eq!(age.len(), 1, "a bound pilot receives one complete slim update");
    assert_eq!(size.len(), 1, "a bound pilot receives one complete slim update");
    let decode_notification = |message: &Message| {
        let Message::Notify { args, .. } = message else { panic!("expected a notification: {message:?}") };
        format!("{:?}", eve_marshal::decode_exact(args).unwrap())
    };
    let age_update = decode_notification(&age[0]);
    let size_update = decode_notification(&size[0]);
    assert!(
        age_update.contains("OnSlimItemChange")
            && age_update.contains("wormholeAge")
            && age_update.contains("Int(2)"),
        "{age_update}"
    );
    assert!(
        size_update.contains("OnSlimItemChange")
            && size_update.contains("wormholeSize")
            && size_update.contains("Real(0.4)"),
        "{size_update}"
    );
}

fn undocked() -> Sim {
    let mut sim = sim();
    let reply = sim.handle(enter(SESSION, STATION, SYSTEM), NOON).unwrap();
    assert_eq!(reply, [Message::EnterReply { session_id: SESSION, outcome: Ok(()) }]);
    sim
}

#[test]
fn ghost_site_detonation_hits_each_ship_once_and_acknowledges_a_repeated_request() {
    let mut sim = sim();
    let request =
        Message::DetonateGhostSite { site_id: 55, solar_system_id: SYSTEM, positions: vec![[0.0; 3]] };
    assert_eq!(
        sim.handle(request, NOON).unwrap(),
        [Message::DetonateGhostSiteReply { site_id: 55, applied: false, survivors: Vec::new() }]
    );

    let key = SceneKey::solar_system(SYSTEM);
    let sessions = [SESSION, SESSION + 1];
    for (index, session) in sessions.into_iter().enumerate() {
        let Message::Enter(mut entry) = enter(session, STATION, SYSTEM) else { unreachable!() };
        entry.ship.ship_id += index as i64;
        entry.ship.character_id += index as i64;
        entry.ship.owner_id = entry.ship.character_id;
        entry.ship.modules.clear();
        entry.ship.vitals.shield_capacity = 30_000.0;
        entry.ship.vitals.resonances.shield = [1.0; 4];
        sim.handle(Message::Enter(entry), NOON).unwrap();
    }
    let positions: Vec<_> = sessions
        .into_iter()
        .map(|session| {
            let at = sim.scenes[&key].pilots[&session].ship.position;
            [at.x, at.y, at.z]
        })
        .collect();
    let request = Message::DetonateGhostSite {
        site_id: 55,
        solar_system_id: SYSTEM,
        positions: [positions.as_slice(), positions.as_slice()].concat(),
    };

    let reply = sim.handle(request.clone(), NOON).unwrap();
    let receipt = reply.last().unwrap();
    assert!(
        matches!(receipt, Message::DetonateGhostSiteReply { site_id: 55, applied: true, survivors } if survivors.len() == 2)
    );
    for session in sessions {
        let shield = sim.scenes[&key].pilots[&session].ship.health.layers_at(NOON).shield;
        assert!((18_000.0..=24_000.0).contains(&shield), "remaining shield {shield}");
    }
    assert_eq!(sim.handle(request, NOON).unwrap(), std::slice::from_ref(receipt));
}

#[test]
fn fighter_session_routes_ability_commands_without_becoming_a_player() {
    let mut sim = undocked();
    let mut ship = spec();
    ship.ship_id += 123;
    let replies = sim
        .handle(
            Message::LaunchFighter {
                request_id: 1,
                session_id: SESSION,
                ship: Box::new(ship),
                graphic_id: 1,
                cruise_fraction: 1.0,
                squadron_size: 3,
            },
            NOON,
        )
        .unwrap();
    let Some(Message::SpawnReply { outcome: Ok(fighter), .. }) = replies.last() else {
        panic!("{replies:?}")
    };
    assert_eq!(sim.ships(), 1);
    let reply =
        sim.handle(Message::Command { session_id: *fighter, command: 16, args: vec![123.0] }, NOON).unwrap();
    assert!(
        matches!(reply.last(), Some(Message::Refused { session_id, reason, .. }) if session_id == fighter && reason == "NOT_ACTIVE"),
        "{reply:?}"
    );
    let started = sim
        .handle(Message::Activate { session_id: *fighter, effect: Box::new(afterburner(123)) }, NOON + SECOND)
        .unwrap();
    assert!(
        started
            .iter()
            .any(|m| matches!(m, Message::Accepted { session_id, command: 17, .. } if session_id == fighter))
    );
    let stopped = sim
        .handle(Message::Command { session_id: *fighter, command: 16, args: vec![123.0] }, NOON + 2 * SECOND)
        .unwrap();
    assert!(
        stopped
            .iter()
            .any(|m| matches!(m, Message::Accepted { session_id, command: 16, .. } if session_id == fighter))
    );
}

#[test]
fn tournament_beacon_placement_is_idempotent_rejects_conflicts_and_removes_only_its_own_body() {
    let mut sim = sim();
    let scene = SceneKey::solar_system(SYSTEM);
    let original = big_station().bodies[0].clone();
    sim.handle(
        Message::Enter(Box::new(Enter {
            session_id: SESSION,
            scene,
            how: How::InSpace,
            station_id: 0,
            ship: spec(),
            position: Some([100.0, 200.0, 300.0]),
            direction: Some([0.0, 0.0, 1.0]),
        })),
        NOON,
    )
    .unwrap();
    let beacon = |request_id, item_id, radius| Message::EnsureTournamentBeacon {
        request_id,
        scene,
        item_id,
        type_id: 10645,
        group_id: 310,
        category_id: 2,
        owner_id: 90000001,
        graphic_id: 1211,
        name: "Celestial Beacon".to_string(),
        position: [1.0, 2.0, 3.0],
        radius,
    };
    let id = 8_900_000_002;
    let first = sim.handle(beacon(71, id, 5.0), NOON).unwrap();
    assert!(first.iter().any(|m| matches!(m, Message::EnsureTournamentBeaconReply { outcome: Ok(()), .. })));
    let again = sim.handle(beacon(72, id, 5.0), NOON).unwrap();
    assert!(matches!(&again[..], [Message::EnsureTournamentBeaconReply { outcome: Ok(()), .. }]));
    let conflict = sim.handle(beacon(73, id, 6.0), NOON).unwrap();
    assert!(
        matches!(&conflict[..], [Message::EnsureTournamentBeaconReply { outcome: Err(error), .. }] if error == "TOURNAMENT_BEACON_ID_CONFLICT")
    );
    let forbidden = sim
        .handle(Message::RemoveTournamentBeacon { request_id: 74, scene, item_id: original.id }, NOON)
        .unwrap();
    assert!(
        matches!(&forbidden[..], [Message::RemoveTournamentBeaconReply { outcome: Err(error), .. }] if error == "TOURNAMENT_BEACON_ID_CONFLICT")
    );
    let removed =
        sim.handle(Message::RemoveTournamentBeacon { request_id: 75, scene, item_id: id }, NOON).unwrap();
    assert!(
        removed.iter().any(|m| matches!(m, Message::RemoveTournamentBeaconReply { outcome: Ok(()), .. }))
    );
    let absent = sim.handle(Message::GetSceneBody { request_id: 76, scene, item_id: id }, NOON).unwrap();
    assert!(
        matches!(&absent[..], [Message::GetSceneBodyReply { outcome: Err(error), .. }] if error == "SCENE_BODY_NOT_FOUND")
    );
    let retry =
        sim.handle(Message::RemoveTournamentBeacon { request_id: 77, scene, item_id: id }, NOON).unwrap();
    assert!(matches!(&retry[..], [Message::RemoveTournamentBeaconReply { outcome: Ok(()), .. }]));
}

#[test]
fn structure_jump_leaves_only_after_the_cold_destination_structure_is_restored() {
    const FAR: i32 = SYSTEM + 1;
    let origin = big_station();
    let mut destination = origin.clone();
    destination.id = FAR;
    destination.bodies.clear();
    let mut sim = Sim::new(Arc::new(Universe::with_systems([origin, destination])));
    let origin_key = SceneKey::solar_system(SYSTEM);
    sim.handle(enter(SESSION, STATION, SYSTEM), NOON).unwrap();
    let mut source = crate::scene::tests::structure_placement(&sim.scenes[&origin_key], NOON);
    let position = sim.scenes.get_mut(&origin_key).unwrap().ship(SESSION, NOON).unwrap().position;
    source.position = [position.x, position.y, position.z];
    let mut target = source.clone();
    target.structure_id += 1;
    target.solar_system_id = FAR;
    let jump = Message::Command {
        session_id: SESSION,
        command: 35,
        args: vec![source.structure_id as f64, f64::from(FAR), target.structure_id as f64],
    };
    sim.handle(Message::PlaceStructure(Box::new(source)), NOON).unwrap();
    let failed = sim.handle(jump.clone(), NOON).unwrap();
    assert!(matches!(&failed[..], [Message::Refused { reason, .. }] if reason == "DESTINATION_UNAVAILABLE"));
    assert_eq!(sim.sessions[&SESSION], origin_key);

    sim.handle(Message::PlaceStructure(Box::new(target)), NOON).unwrap();
    let accepted = sim.handle(jump, NOON).unwrap();
    assert!(matches!(accepted.last(), Some(Message::Jumping { destination_system: FAR, .. })));
    let arrived = sim.poll(NOON + 5 * SECOND);
    assert!(arrived.iter().any(|msg| matches!(msg, Message::Jumped { to_system: FAR, .. })));
    assert_eq!(sim.sessions[&SESSION], SceneKey::solar_system(FAR));
}

#[test]
fn public_scene_body_query_uses_loaded_scene_and_reports_absence() {
    let mut sim = sim();
    let scene = SceneKey::solar_system(SYSTEM);
    let body = big_station().bodies[0].clone();
    let ship = spec();
    sim.handle(
        Message::Enter(Box::new(Enter {
            session_id: SESSION,
            scene,
            how: How::InSpace,
            station_id: 0,
            ship,
            position: Some([100.0, 200.0, 300.0]),
            direction: Some([0.0, 0.0, 1.0]),
        })),
        NOON,
    )
    .unwrap();
    let result = sim.handle(Message::GetSceneBody { request_id: 7, scene, item_id: body.id }, NOON).unwrap();
    assert!(
        matches!(&result[..], [Message::GetSceneBodyReply { outcome: Ok((type_id, group_id, category_id, position)), .. }]
        if *type_id == body.type_id && *group_id == body.group_id && *category_id == body.category_id
        && *position == [body.position.x, body.position.y, body.position.z])
    );
    let absent = sim.handle(Message::GetSceneBody { request_id: 8, scene, item_id: i64::MAX }, NOON).unwrap();
    assert!(
        matches!(&absent[..], [Message::GetSceneBodyReply { outcome: Err(error), .. }] if error == "SCENE_BODY_NOT_FOUND")
    );
    let private = SceneKey { location_id: SYSTEM, instance_id: 5, room_index: 1 };
    let denied =
        sim.handle(Message::GetSceneBody { request_id: 9, scene: private, item_id: body.id }, NOON).unwrap();
    assert!(
        matches!(&denied[..], [Message::GetSceneBodyReply { outcome: Err(error), .. }] if error == "BAD_SCENE_BODY_REQUEST")
    );
}

#[test]
fn deployment_ball_query_returns_live_balls_and_client_warp_in_points() {
    let mut system = (*system()).clone();
    let celestial = Body {
        id: 70_000_001,
        type_id: 2_000,
        group_id: 7,
        category_id: 2,
        owner_id: 0,
        name: "Test Planet".to_string(),
        kind: BodyKind::Planet,
        position: Vec3::new(50_000_000.0, 10_000.0, -25_000_000.0),
        radius: 100_000.0,
        graphic_id: None,
        detail: Detail::None,
    };
    let belt = Body {
        id: 70_000_002,
        type_id: 15,
        group_id: 9,
        category_id: 2,
        owner_id: 0,
        name: "Large Test Belt".to_string(),
        kind: BodyKind::Belt,
        position: Vec3::new(-75_000_000.0, 0.0, 30_000_000.0),
        radius: 106_355.0,
        graphic_id: None,
        detail: Detail::None,
    };
    let expected_warp_point = crate::warp::warp_in_point(&celestial).unwrap();
    let expected_belt_warp_point = crate::warp::deployment_warp_in_point(&belt).unwrap();
    system.bodies.push(celestial.clone());
    system.bodies.push(belt.clone());
    let scene = SceneKey::solar_system(SYSTEM);
    let mut sim = Sim::new(Arc::new(Universe::with_systems([system])));
    sim.handle(enter(SESSION, STATION, SYSTEM), NOON).unwrap();

    let mut structure =
        crate::scene::tests::structure_placement(&Scene::new(crate::scene::tests::system()), NOON);
    structure.structure_id = 1_040_000_000_001;
    structure.position = [25_000.0, 0.0, 0.0];
    let structure_id = structure.structure_id;
    let structure_type_id = structure.type_id;
    sim.handle(Message::PlaceStructure(Box::new(structure)), NOON).unwrap();

    let request = Message::GetDeploymentBalls { request_id: 104, scene };
    assert_eq!(Message::decode(&request.payload()).unwrap(), request);
    let reply = sim.handle(request, NOON).unwrap();
    let Message::GetDeploymentBallsReply { outcome: Ok(balls), .. } = &reply[0] else {
        panic!("deployment balls")
    };
    assert!(
        balls.iter().any(|ball| ball.item_id == spec().ship_id
            && ball.type_id == spec().type_id
            && !ball.warp_in_point)
    );
    assert!(balls.iter().any(|ball| ball.item_id == celestial.id
        && ball.type_id == celestial.type_id
        && !ball.warp_in_point
        && ball.position == [celestial.position.x, celestial.position.y, celestial.position.z]
        && ball.radius == celestial.radius));
    assert!(balls.iter().any(|ball| ball.item_id == structure_id
        && ball.type_id == structure_type_id
        && !ball.warp_in_point));
    assert!(balls.iter().any(|ball| ball.item_id == celestial.id
        && ball.type_id == celestial.type_id
        && ball.warp_in_point
        && ball.position == [expected_warp_point.x, expected_warp_point.y, expected_warp_point.z]
        && ball.radius == 0.0));
    assert!(
        balls
            .iter()
            .any(|ball| ball.item_id == belt.id && ball.type_id == belt.type_id && !ball.warp_in_point)
    );
    assert!(balls.iter().any(|ball| ball.item_id == belt.id
        && ball.type_id == belt.type_id
        && ball.warp_in_point
        && ball.position
            == [expected_belt_warp_point.x, expected_belt_warp_point.y, expected_belt_warp_point.z]
        && ball.radius == 0.0));
    assert_eq!(Message::decode(&reply[0].payload()).unwrap(), reply[0]);

    let missing = sim
        .handle(
            Message::GetDeploymentBalls { request_id: 105, scene: SceneKey::solar_system(SYSTEM + 1) },
            NOON,
        )
        .unwrap();
    assert!(
        matches!(&missing[..], [Message::GetDeploymentBallsReply { outcome: Err(error), .. }] if error == "SCENE_NOT_LOADED")
    );
}

#[test]
fn a_source_system_pose_query_returns_position_and_direction_atomically_without_a_run_id() {
    let mut sim = sim();
    let scene = SceneKey::solar_system(SYSTEM);
    let ship_id = 8_900_000_001;
    let mut ship = spec();
    ship.ship_id = ship_id;
    ship.character_id = ship_id + 1;
    ship.owner_id = ship_id + 1;
    let entered = sim
        .handle(
            Message::Enter(Box::new(Enter {
                session_id: SESSION,
                scene,
                how: How::InSpace,
                station_id: 0,
                ship,
                position: Some([100.0, 200.0, 300.0]),
                direction: Some([0.0, 0.0, 1.0]),
            })),
            NOON,
        )
        .unwrap();
    assert!(
        entered
            .iter()
            .any(|message| matches!(message, Message::EnterReply { session_id: SESSION, outcome: Ok(()) }))
    );

    sim.scenes.get_mut(&scene).unwrap().pilots.get_mut(&SESSION).unwrap().ship.course =
        crate::ship::Course::Follow { target: 8_900_000_002, range: 2_500.0 };
    let reply =
        sim.handle(Message::GetAbyssalParticipantPose { request_id: 7, scene, ship_id }, NOON).unwrap();
    let [
        Message::GetAbyssalParticipantPoseReply {
            request_id: 7,
            scene: found,
            ship_id: id,
            outcome: Ok((position, direction)),
            deployment,
            following,
        },
    ] = reply.as_slice()
    else {
        panic!("{reply:?}")
    };
    assert_eq!(
        (*found, *id, *position, *direction),
        (scene, ship_id, [100.0, 200.0, 300.0], [0.0, 0.0, 1.0])
    );
    assert_eq!(deployment.is_some(), scene.instance_id == 0);
    assert_eq!(
        *following,
        Some(crate::link::AbyssalFollowApproach {
            target_id: 8_900_000_002,
            follow_range_meters: 2_500.0,
            max_velocity_meters_per_second: 339.25,
        })
    );
}

fn afterburner(module: i64) -> crate::modules::Effect {
    crate::modules::Effect {
        rules: Default::default(),
        burns_fuel: false,
        module_id: module,
        module_type: 21857,
        effect_id: 6731,
        fx: "effects.Afterburner".to_string(),
        duration_ms: 10_000.0,
        capacitor_need: 5.0,
        fallback_capacitor_need: 0.0,
        repeat: 1000,
        target_id: 0,
        turret: None,
        action: None,
        on: None,
        off: None,
        on_changes: Vec::new(),
        off_changes: Vec::new(),
    }
}

/// A request for an NPC that leaves a wreck, `at` a place.
fn spawn(request_id: u64, system: i32, ship_id: i64, at: [f64; 3]) -> Message {
    let mut ship = spec();
    ship.ship_id = ship_id;
    ship.character_id = 0;
    ship.owner_id = 1_000_125;
    ship.category_id = 11;
    Message::Spawn(Box::new(crate::link::Spawn {
        request_id,
        abyssal_content_id: None,
        scene: SceneKey::solar_system(system),
        ship,
        anchor_ship_id: 0,
        position: at,
        velocity: [0.0; 3],
        direction: [1.0, 0.0, 0.0],
        behavior: String::new(),
        identity: crate::ship::NpcIdentity {
            wreck: Some(crate::wreck::WreckKind {
                type_id: 26_506,
                name: "Caldari Frigate Wreck".into(),
                graphic_id: Some(3117),
            }),
            ..crate::ship::NpcIdentity::default()
        },
    }))
}

fn abyssal_scene_spec(
    scene: SceneKey,
    center: [f64; 3],
    radius: f64,
    tick_interval_ms: i64,
    damage: f64,
) -> AbyssalSceneSpec {
    AbyssalSceneSpec {
        scene,
        environment: crate::link::AbyssalEnvironmentProfile {
            global_modifiers: Vec::new(),
            fields: Vec::new(),
        },
        boundary: crate::link::AbyssalBoundaryProfile {
            center,
            radius_meters: radius,
            tick_interval_ms,
            damage_curve: vec![crate::link::AbyssalBoundaryDamagePoint {
                distance_outside_meters: 0.0,
                applied_damage_per_second: damage,
            }],
            terminal_exposure_ms: 15_000,
        },
        expiry_filetime: NOON + 20 * 60 * SECOND,
    }
}

fn ensure_abyssal(sim: &mut Sim, scene: SceneKey, now: i64, radius: f64, damage: f64) {
    assert_eq!(
        sim.handle(
            Message::EnsureAbyssalScene {
                request_id: scene.instance_id as u64 * 10 + scene.room_index as u64,
                spec: abyssal_scene_spec(scene, [0.0; 3], radius, 1_000, damage)
            },
            now
        )
        .unwrap(),
        [Message::EnsureAbyssalSceneReply {
            request_id: scene.instance_id as u64 * 10 + scene.room_index as u64,
            outcome: Ok(())
        }]
    );
}

fn abyssal_enter(session: SessionId, scene: SceneKey, ship_id: i64, position: [f64; 3]) -> Message {
    let mut ship = spec();
    ship.ship_id = ship_id;
    ship.character_id = ship_id + 1;
    ship.owner_id = ship_id + 1;
    Message::Enter(Box::new(Enter {
        session_id: session,
        scene,
        how: How::InSpace,
        station_id: 0,
        ship,
        position: Some(position),
        direction: Some([0.0, 0.0, 1.0]),
    }))
}

fn abyssal_reward_cache(
    ship_id: i64,
    scene: SceneKey,
    position: [f64; 3],
) -> crate::link::AbyssalRewardCachePlacement {
    let mut ship = spec();
    ship.ship_id = ship_id;
    ship.character_id = 0;
    ship.owner_id = 140_000_001;
    ship.type_id = 47_951;
    ship.group_id = 2_009;
    ship.category_id = 11;
    ship.max_velocity = 0.0;
    ship.modules.clear();
    crate::link::AbyssalRewardCachePlacement {
        content_id: "12345678-1234-1234-1234-123456789abc".to_string(),
        scene,
        ship,
        position,
        direction: [0.0, 0.0, 1.0],
    }
}

fn abyssal_spawn(request_id: u64, scene: SceneKey, ship_id: i64, position: [f64; 3]) -> Message {
    abyssal_spawn_for("00000000-0000-0000-0000-000000000001", request_id, scene, ship_id, position)
}

fn abyssal_spawn_for(
    content_id: &str,
    request_id: u64,
    scene: SceneKey,
    ship_id: i64,
    position: [f64; 3],
) -> Message {
    let mut ship = spec();
    ship.ship_id = ship_id;
    ship.character_id = 0;
    ship.owner_id = 1_000_125;
    ship.category_id = 11;
    Message::Spawn(Box::new(crate::link::Spawn {
        request_id,
        abyssal_content_id: Some(content_id.to_string()),
        scene,
        ship,
        anchor_ship_id: 0,
        position,
        velocity: [0.0; 3],
        direction: [1.0, 0.0, 0.0],
        behavior: String::new(),
        identity: crate::ship::NpcIdentity::default(),
    }))
}

#[test]
fn abyssal_npc_spawn_retry_uses_content_scene_and_ship_identity_without_duplicate_balls() {
    let mut simulation = sim();
    let room = SceneKey { location_id: SYSTEM, instance_id: 401, room_index: 1 };
    let other_room = SceneKey { location_id: SYSTEM, instance_id: 401, room_index: 2 };
    let content_id = "b9294d3a-924f-4a73-9b8c-38713db70101";
    ensure_abyssal(&mut simulation, room, NOON, 10_000.0, 0.0);
    ensure_abyssal(&mut simulation, other_room, NOON, 10_000.0, 0.0);
    let ship_id = 8_400_000_101;

    let mut missing_content_id = abyssal_spawn_for(content_id, 49, room, ship_id, [500.0, 0.0, 0.0]);
    if let Message::Spawn(spawn) = &mut missing_content_id {
        spawn.abyssal_content_id = None;
    }
    assert_eq!(
        simulation.handle(missing_content_id, NOON).unwrap(),
        [Message::SpawnReply { request_id: 49, outcome: Err("ABYSSAL_CONTENT_ID_REQUIRED".to_string()) }]
    );

    let first =
        simulation.handle(abyssal_spawn_for(content_id, 50, room, ship_id, [500.0, 0.0, 0.0]), NOON).unwrap();
    let session = match first.first() {
        Some(Message::SpawnReply { request_id: 50, outcome: Ok(session) }) => *session,
        other => panic!("unexpected first spawn reply {other:?}"),
    };
    let retry = simulation
        .handle(abyssal_spawn_for(content_id, 51, room, ship_id, [900.0, 0.0, 0.0]), NOON + SECOND)
        .unwrap();
    assert_eq!(retry, [Message::SpawnReply { request_id: 51, outcome: Ok(session) }]);
    let residents: Vec<_> =
        simulation.scenes[&room].pilots.values().filter(|pilot| pilot.ship.spec.ship_id == ship_id).collect();
    assert_eq!(residents.len(), 1);
    assert_eq!(residents[0].ship.position, Vec3::new(500.0, 0.0, 0.0));

    let wrong_content = simulation
        .handle(
            abyssal_spawn_for("a32170aa-6d4a-4a42-8eed-2765df483202", 52, room, ship_id, [500.0, 0.0, 0.0]),
            NOON + SECOND,
        )
        .unwrap();
    assert_eq!(
        wrong_content,
        [Message::SpawnReply { request_id: 52, outcome: Err("ABYSSAL_NPC_IDENTITY_CONFLICT".to_string()) }]
    );
    let wrong_room = simulation
        .handle(abyssal_spawn_for(content_id, 53, other_room, ship_id, [500.0, 0.0, 0.0]), NOON + SECOND)
        .unwrap();
    assert_eq!(
        wrong_room,
        [Message::SpawnReply { request_id: 53, outcome: Err("ABYSSAL_NPC_SCENE_MISMATCH".to_string()) }]
    );

    simulation.scenes.get_mut(&room).unwrap().destroy(session, None, NOON + 2 * SECOND);
    let after_death = simulation
        .handle(abyssal_spawn_for(content_id, 54, room, ship_id, [500.0, 0.0, 0.0]), NOON + 2 * SECOND)
        .unwrap();
    assert_eq!(
        after_death,
        [Message::SpawnReply { request_id: 54, outcome: Err("ABYSSAL_NPC_ALREADY_DESTROYED".to_string()) }]
    );
}

#[test]
fn abyssal_room_creation_preserves_location_without_retaining_static_body_storage() {
    let mut origin = (*system()).clone();
    origin.security = -0.125;
    origin.faction_id = Some(500_001);
    let template = origin.bodies[0].clone();
    for count in [32, 128, 512, 2048] {
        origin.bodies = (0..count)
            .map(|i| {
                let mut body = template.clone();
                body.id += i64::from(i);
                body.name = format!("Synthetic station {i}");
                body
            })
            .collect();
        let universe = Universe::with_systems([origin.clone()]);
        let original = universe.system(origin.id).unwrap();
        let rooms: Vec<_> = (0..64).map(|_| universe.abyssal_scene_of(Arc::clone(&original))).collect();
        for room in &rooms {
            let location = room.system();
            assert_eq!(location.id, origin.id);
            assert_eq!(location.name, origin.name);
            assert_eq!(location.constellation_id, origin.constellation_id);
            assert_eq!(location.region_id, origin.region_id);
            assert_eq!(location.faction_id, origin.faction_id);
            assert_eq!(location.security, origin.security);
            assert!(location.bodies.is_empty());
        }
        assert_eq!(original.bodies, origin.bodies);
        let retained: usize =
            rooms.iter().map(|room| room.system().bodies.capacity() * std::mem::size_of::<Body>()).sum();
        eprintln!("source_bodies={count} rooms={} retained_body_bytes={retained}", rooms.len());
        assert_eq!(retained, 0, "a private room should only allocate storage for its own bodies");
    }
}

#[test]
fn abyssal_instances_and_rooms_have_private_static_free_scenes() {
    let mut sim = sim();
    let first = SceneKey { location_id: SYSTEM, instance_id: 101, room_index: 1 };
    let second = SceneKey { location_id: SYSTEM, instance_id: 101, room_index: 2 };
    let other_run = SceneKey { location_id: SYSTEM, instance_id: 102, room_index: 1 };
    ensure_abyssal(&mut sim, first, NOON, 10_000.0, 0.0);
    ensure_abyssal(&mut sim, second, NOON, 10_000.0, 0.0);
    ensure_abyssal(&mut sim, other_run, NOON, 10_000.0, 0.0);

    for key in [first, second, other_run] {
        assert!(
            sim.scenes[&key].system().bodies.is_empty(),
            "an Abyssal scene must not hydrate the location's static bodies"
        );
    }
    assert_eq!(
        sim.handle(abyssal_enter(7, first, 8_000_000_001, [100.0, 0.0, 0.0]), NOON).unwrap().last(),
        Some(&Message::EnterReply { session_id: 7, outcome: Ok(()) })
    );
    assert_eq!(
        sim.handle(abyssal_enter(8, second, 8_000_000_002, [100.0, 0.0, 0.0]), NOON).unwrap().last(),
        Some(&Message::EnterReply { session_id: 8, outcome: Ok(()) })
    );
    assert_eq!(
        sim.handle(abyssal_enter(9, first, 8_000_000_003, [200.0, 0.0, 0.0]), NOON).unwrap().last(),
        Some(&Message::EnterReply { session_id: 9, outcome: Ok(()) })
    );
    let npc_id = 8_000_000_004;
    assert!(matches!(
        sim.handle(abyssal_spawn(1, first, npc_id, [500.0, 0.0, 0.0]), NOON).unwrap().first(),
        Some(Message::SpawnReply { outcome: Ok(_), .. })
    ));

    assert_eq!(sim.scenes[&first].pilots.len(), 3, "participants in the same room share one scene");
    assert!(sim.scenes[&first].session_of(npc_id).is_some());
    assert!(
        sim.scenes[&second].session_of(npc_id).is_none(),
        "a room cannot target or see a ship in another room"
    );
    assert!(
        sim.scenes[&other_run].session_of(npc_id).is_none(),
        "a second run at the same location stays isolated"
    );
}

#[test]
fn abyssal_static_scene_objects_materialize_idempotently_and_update_open_state() {
    let mut simulation = sim();
    let room = SceneKey { location_id: SYSTEM, instance_id: 305, room_index: 1 };
    ensure_abyssal(&mut simulation, room, NOON, 75_000.0, 0.0);
    let entered =
        simulation.handle(abyssal_enter(7, room, 8_100_000_305, [100.0, 200.0, 300.0]), NOON).unwrap();
    assert!(entered.iter().any(|message| matches!(message, Message::EnterReply { outcome: Ok(()), .. })));
    let bound = simulation.handle(Message::Bind { session_id: 7 }, NOON).unwrap();
    assert!(bound.iter().any(
        |message| matches!(message, Message::Notify { session_id: 7, name, .. } if name == "DoDestinyUpdate")
    ));
    let entered =
        simulation.handle(abyssal_enter(8, room, 8_100_000_306, [100.0, 200.0, 500.0]), NOON).unwrap();
    assert!(entered.iter().any(|message| matches!(message, Message::EnterReply { outcome: Ok(()), .. })));
    simulation.handle(Message::Bind { session_id: 8 }, NOON).unwrap();
    let object = crate::link::AbyssalSceneObject {
        scene: room,
        item_id: 8_400_000_305,
        type_id: 47_685,
        group_id: 366,
        category_id: 2,
        owner_id: 90_001,
        radius: 5_000.0,
        graphic_id: 22_130,
        name: "Transfer Conduit (Triglavian)".to_string(),
        position: [100.0, 200.0, 35_300.0],
        direction: [0.2672612419124244, 0.5345224838248488, 0.8017837257372732],
        is_open: false,
    };

    let first = simulation
        .handle(Message::EnsureAbyssalSceneObject { request_id: 61, object: object.clone() }, NOON)
        .unwrap();
    assert!(matches!(
        first.last(),
        Some(Message::EnsureAbyssalSceneObjectReply { request_id: 61, outcome: Ok(()) })
    ));
    assert_eq!(simulation.scenes[&room].system().bodies.len(), 1);
    let system = simulation.scenes[&room].system();
    let closed_slim = crate::slim::body_entries(system, &system.bodies[0]);
    assert!(closed_slim.iter().any(|(name, value)| {
        *name == "isAbyssGateOpen" && matches!(value, eve_marshal::Value::Bool(false))
    }));

    let retry = simulation
        .handle(Message::EnsureAbyssalSceneObject { request_id: 62, object: object.clone() }, NOON + SECOND)
        .unwrap();
    assert_eq!(retry, [Message::EnsureAbyssalSceneObjectReply { request_id: 62, outcome: Ok(()) }]);
    assert_eq!(simulation.scenes[&room].system().bodies.len(), 1);

    let opened = simulation
        .handle(
            Message::EnsureAbyssalSceneObject {
                request_id: 63,
                object: crate::link::AbyssalSceneObject { is_open: true, ..object },
            },
            NOON + 2 * SECOND,
        )
        .unwrap();
    assert!(matches!(
        opened.last(),
        Some(Message::EnsureAbyssalSceneObjectReply { request_id: 63, outcome: Ok(()) })
    ));
    assert_eq!(simulation.scenes[&room].system().bodies.len(), 1);
    assert!(matches!(
        &simulation.scenes[&room].system().bodies[0].detail,
        crate::world::Detail::AbyssalConduit { is_open: true, .. }
    ));
    assert!(opened.iter().any(|message| matches!(
        message,
        Message::Notify { session_id: 7, name, .. } if name == "DoDestinyUpdate"
    )));
    for messages in [&first, &opened] {
        let notifications: Vec<_> = messages
            .iter()
            .filter_map(|msg| match msg {
                Message::Notify { session_id, name, args, .. } if name == "DoDestinyUpdate" => {
                    Some((*session_id, args))
                }
                _ => None,
            })
            .collect();
        assert_eq!(notifications.iter().map(|(session, _)| *session).collect::<Vec<_>>(), [7, 8]);
        assert_eq!(notifications[0].1, notifications[1].1);
    }
    let system = simulation.scenes[&room].system();
    let body = &system.bodies[0];
    let slim = crate::slim::body_entries(system, body);
    assert!(slim.iter().any(|(name, value)| {
        *name == "isAbyssGateOpen" && matches!(value, eve_marshal::Value::Bool(true))
    }));
}

#[test]
fn abyssal_room_transfer_preserves_the_ship_and_rebinds_a_new_session_before_origin_return() {
    let mut sim = sim();
    let first = SceneKey { location_id: SYSTEM, instance_id: 201, room_index: 1 };
    let second = SceneKey { location_id: SYSTEM, instance_id: 201, room_index: 2 };
    ensure_abyssal(&mut sim, first, NOON, 10_000.0, 0.0);
    ensure_abyssal(&mut sim, second, NOON, 10_000.0, 0.0);
    let scene_object = crate::link::AbyssalSceneObject {
        scene: first,
        item_id: 8_400_000_201,
        type_id: 47_685,
        group_id: 366,
        category_id: 2,
        owner_id: 90_001,
        radius: 5_000.0,
        graphic_id: 22_130,
        name: "Transfer Conduit (Triglavian)".to_string(),
        position: [11_000.0, 4_000.0, 4_000.0],
        direction: [0.0, 0.0, 1.0],
        is_open: false,
    };
    assert!(matches!(
        sim.handle(Message::EnsureAbyssalSceneObject { request_id: 5, object: scene_object.clone() }, NOON)
            .unwrap()
            .last(),
        Some(Message::EnsureAbyssalSceneObjectReply { outcome: Ok(()), .. })
    ));
    let ship_id = 8_100_000_001;
    let npc_id = 8_100_000_002;
    let origin = SceneKey::solar_system(SYSTEM);
    assert!(matches!(
        sim.handle(abyssal_spawn(6, first, npc_id, [5_000.0, 4_000.0, 4_000.0]), NOON).unwrap()[0],
        Message::SpawnReply { outcome: Ok(_), .. }
    ));
    let first_cache_id = 8_400_000_203;
    assert!(matches!(
        sim.handle(
            Message::EnsureAbyssalRewardCache {
                request_id: 7,
                cache: Box::new(abyssal_reward_cache(first_cache_id, first, [3_000.0, 4_000.0, 4_000.0])),
            },
            NOON
        )
        .unwrap()
        .last(),
        Some(Message::EnsureAbyssalRewardCacheReply { outcome: Ok(()), .. })
    ));
    sim.handle(abyssal_enter(7, origin, ship_id, [100.0, 0.0, 0.0]), NOON).unwrap();

    let entered = sim
        .handle(
            Message::MoveAbyssalParticipant {
                request_id: 4,
                ship_id,
                source: origin,
                destination: first,
                preserve_source_pose: false,
                session_handoff: false,
                position: [4_000.0, 4_000.0, 4_000.0],
                direction: [0.0, 0.0, 1.0],
            },
            NOON + SECOND,
        )
        .unwrap();
    assert_eq!(
        entered,
        [Message::MoveAbyssalParticipantReply { request_id: 4, outcome: Ok(()) }],
        "Move updates the destination view but must not push a proactive snapshot"
    );
    assert_eq!(sim.scenes[&first].pilots[&7].protected_until, NOON + 61 * SECOND);
    let entry_bind = sim.handle(Message::Bind { session_id: 7 }, NOON + SECOND).unwrap();
    assert!(entry_bind.iter().any(
        |message| matches!(message, Message::Notify { session_id: 7, name, .. } if name == "DoDestinyUpdate")
    ));
    let assert_protection = |messages: &[Message], session: u64, end: i64| {
        let mut timers = messages.iter().filter_map(|message| match message {
            Message::Notify { session_id, name, id_type, args }
                if *session_id == session && name == "OnRestoringInvulnUpdated" =>
            {
                assert_eq!(id_type, "shipid");
                Some(eve_marshal::decode_exact(args).unwrap())
            }
            _ => None,
        });
        assert_eq!(
            timers.next(),
            Some(Value::Tuple(vec![Value::Long(ship_id), Value::Long(end), Value::Long(60 * SECOND)]))
        );
        assert!(timers.next().is_none());
    };
    assert_protection(&entry_bind, 7, NOON + 61 * SECOND);
    let entry_state = sim.handle(Message::UpdateState { session_id: 7 }, NOON + SECOND).unwrap();
    assert_eq!(names(&entry_state), ["DoDestinyUpdate"]);
    let (_, old_state) = &destiny_actions(&entry_state[0])[0];
    let old_stamp = object_field(&old_state[0], "stamp").and_then(wire_integer).unwrap();
    assert!(sim.scenes[&first].ships_in_view(7).iter().any(|ship| ship.spec.ship_id == npc_id));
    assert!(sim.scenes[&first].ships_in_view(7).iter().any(|ship| ship.spec.ship_id == first_cache_id));
    let wrong_location = sim
        .handle(
            Message::MoveAbyssalParticipant {
                request_id: 5,
                ship_id,
                source: first,
                destination: SceneKey { location_id: SYSTEM + 1, instance_id: 201, room_index: 2 },
                preserve_source_pose: false,
                session_handoff: false,
                position: [400.0, 500.0, 600.0],
                direction: [1.0, 0.0, 0.0],
            },
            NOON + SECOND,
        )
        .unwrap();
    assert_eq!(
        wrong_location,
        [Message::MoveAbyssalParticipantReply {
            request_id: 5,
            outcome: Err("BAD_ABYSSAL_PARTICIPANT_MOVE".to_string()),
        }]
    );
    assert_eq!(sim.sessions.get(&7), Some(&first));

    let second_npc_id = 8_100_000_003;
    let second_cache_id = 8_400_000_204;
    let second_position = [6_000.0, 5_000.0, 5_000.0];
    assert!(matches!(
        sim.handle(abyssal_spawn(8, second, second_npc_id, second_position), NOON + SECOND).unwrap()[0],
        Message::SpawnReply { outcome: Ok(_), .. }
    ));
    assert!(matches!(
        sim.handle(
            Message::EnsureAbyssalRewardCache {
                request_id: 9,
                cache: Box::new(abyssal_reward_cache(second_cache_id, second, [4_000.0, 6_000.0, 4_000.0])),
            },
            NOON + SECOND
        )
        .unwrap()
        .last(),
        Some(Message::EnsureAbyssalRewardCacheReply { outcome: Ok(()), .. })
    ));
    let first_object_id = scene_object.item_id;
    let second_object_id = 8_400_000_202;
    let second_object = crate::link::AbyssalSceneObject {
        scene: second,
        item_id: second_object_id,
        position: [12_000.0, 5_000.0, 5_000.0],
        ..scene_object.clone()
    };
    assert!(matches!(
        sim.handle(
            Message::EnsureAbyssalSceneObject { request_id: 10, object: second_object },
            NOON + SECOND
        )
        .unwrap()
        .last(),
        Some(Message::EnsureAbyssalSceneObjectReply { outcome: Ok(()), .. })
    ));

    let moved = sim
        .handle(
            Message::MoveAbyssalParticipant {
                request_id: 1,
                ship_id,
                source: first,
                destination: second,
                preserve_source_pose: true,
                session_handoff: false,
                position: [0.0; 3],
                direction: [0.0; 3],
            },
            NOON + SECOND,
        )
        .unwrap();
    assert!(matches!(
        moved.last(),
        Some(Message::MoveAbyssalParticipantReply { request_id: 1, outcome: Ok(()) })
    ));
    assert_abyssal_room_update(
        &moved,
        7,
        old_stamp,
        [npc_id, first_cache_id, first_object_id],
        [second_npc_id, second_cache_id, second_object_id],
    );
    assert_eq!(sim.sessions.get(&7), Some(&second));
    assert!(!sim.scenes[&first].pilots.contains_key(&7));
    let moved_ship = &sim.scenes[&second].pilots[&7].ship;
    assert_eq!(moved_ship.spec.ship_id, ship_id);
    assert_eq!(moved_ship.position, Vec3::new(4_000.0, 4_000.0, 4_000.0));
    assert!(sim.scenes[&second].ships_in_view(7).iter().any(|ship| ship.spec.ship_id == second_npc_id));
    assert!(sim.scenes[&second].ships_in_view(7).iter().any(|ship| ship.spec.ship_id == second_cache_id));
    assert!(sim.scenes[&second].system().body(second_object_id).is_some());
    assert_eq!(
        sim.handle(
            Message::RebindAbyssalSession { request_id: 2, session_id: 77, ship_id, scene: second },
            NOON + 2 * SECOND
        )
        .unwrap(),
        [Message::RebindAbyssalSessionReply { request_id: 2, outcome: Ok(()) }]
    );
    assert!(!sim.sessions.contains_key(&7));
    assert_eq!(sim.sessions.get(&77), Some(&second));
    assert!(!sim.scenes[&second].pilots.contains_key(&7));
    assert_eq!(sim.scenes[&second].pilots[&77].ship.spec.ship_id, ship_id);
    assert!(!sim.scenes[&second].pilots[&77].bound);
    let rebound = sim.handle(Message::Bind { session_id: 77 }, NOON + 2 * SECOND).unwrap();
    assert_protection(&rebound, 77, NOON + 61 * SECOND);
    let session_notifications: Vec<_> = rebound
        .iter()
        .filter_map(|message| match message {
            Message::Notify { session_id: 77, name, .. } => Some(name.as_str()),
            _ => None,
        })
        .collect();
    assert_eq!(
        session_notifications,
        ["OnSetTimeDilation", "DoSimClockRebase", "DoDestinyUpdate", "OnRestoringInvulnUpdated"],
        "the full state precedes the remaining protection timer"
    );
    assert!(matches!(
        rebound.last(),
        Some(Message::Accepted {
            session_id: 77,
            command: crate::link::COMMAND_BIND_BALLPARK,
            at
        }) if *at == NOON + 2 * SECOND
    ));

    let destiny_updates: Vec<_> = rebound
        .iter()
        .filter(|message| matches!(message, Message::Notify { session_id: 77, name, .. } if name == "DoDestinyUpdate"))
        .map(destiny_actions)
        .collect();
    assert_eq!(destiny_updates.len(), 1);
    assert_eq!(
        destiny_updates[0].iter().map(|(name, _)| name.as_str()).collect::<Vec<_>>(),
        [
            "SetState",
            "SetBallAgility",
            "SetBallMass",
            "SetMaxSpeed",
            "SetBallAgility",
            "SetBallMass",
            "SetMaxSpeed",
        ],
        "SetState and each visible dynamic ship's numbers share one Destiny update"
    );
    let set_state = destiny_updates[0][0].1.first().expect("SetState carries its full-state KeyVal");
    let slim_items = match object_field(set_state, "slims") {
        Some(Value::List(items)) => items,
        other => panic!("SetState must carry slim items: {other:?}"),
    };
    let slim_ids: Vec<_> =
        slim_items.iter().filter_map(|item| object_field(item, "itemID").and_then(wire_integer)).collect();
    let state_buffer = match object_field(set_state, "state") {
        Some(Value::Buffer(bytes)) => bytes,
        other => panic!("SetState must carry its full ball buffer: {other:?}"),
    };
    assert_eq!(wire_integer(object_field(set_state, "ego").expect("SetState ego")), Some(ship_id));
    for item_id in [ship_id, second_npc_id, second_cache_id, second_object_id] {
        assert!(slim_ids.contains(&item_id), "SetState slims must include item {item_id}: {slim_ids:?}");
        let item_id_bytes = item_id.to_le_bytes();
        assert!(
            state_buffer.windows(item_id_bytes.len()).any(|window| window == item_id_bytes.as_slice()),
            "SetState ball buffer must include item {item_id}"
        );
    }

    let number_actions = &destiny_updates[0][1..];
    let actual_numbers: Vec<_> = number_actions
        .iter()
        .filter_map(|(name, args)| {
            args.first().and_then(wire_integer).map(|item_id| (name.as_str(), item_id))
        })
        .collect();
    let expected_numbers: Vec<_> = sim.scenes[&second]
        .ships_in_view(77)
        .into_iter()
        .filter(|ship| ship.spec.max_velocity > 0.0)
        .flat_map(|ship| {
            ["SetBallAgility", "SetBallMass", "SetMaxSpeed"]
                .into_iter()
                .map(move |name| (name, ship.spec.ship_id))
        })
        .collect();
    assert_eq!(
        actual_numbers, expected_numbers,
        "the same bound Destiny update carries each visible ship's numbers after SetState"
    );
    let rebound_state = sim.handle(Message::UpdateState { session_id: 77 }, NOON + 2 * SECOND).unwrap();
    assert!(names(&rebound_state).iter().any(|name| name == "DoDestinyUpdate"));
    assert!(sim.scenes[&second].ships_in_view(77).iter().any(|ship| ship.spec.ship_id == second_npc_id));
    assert!(sim.scenes[&second].ships_in_view(77).iter().any(|ship| ship.spec.ship_id == second_cache_id));
    assert!(sim.scenes[&second].pilots[&77].bound);

    let third = SceneKey { room_index: 3, ..second };
    let third_object_id = 8_400_000_205;
    let now = NOON + 3 * SECOND;
    ensure_abyssal(&mut sim, third, now, 10_000.0, 0.0);
    let third_gate =
        crate::link::AbyssalSceneObject { scene: third, item_id: third_object_id, ..scene_object };
    assert!(matches!(
        sim.handle(Message::EnsureAbyssalSceneObject { request_id: 11, object: third_gate }, now)
            .unwrap()
            .last(),
        Some(Message::EnsureAbyssalSceneObjectReply { outcome: Ok(()), .. })
    ));
    let moved = sim
        .handle(
            Message::MoveAbyssalParticipant {
                request_id: 12,
                ship_id,
                source: second,
                destination: third,
                preserve_source_pose: true,
                session_handoff: false,
                position: [0.0; 3],
                direction: [0.0; 3],
            },
            now,
        )
        .unwrap();
    assert!(matches!(moved.last(), Some(Message::MoveAbyssalParticipantReply { outcome: Ok(()), .. })));
    assert_protection(&moved, 77, NOON + 63 * SECOND);
    let (_, args) = &destiny_actions(&rebound_state[0])[0];
    let second_stamp = object_field(&args[0], "stamp").and_then(wire_integer).unwrap();
    assert_abyssal_room_update(
        &moved,
        77,
        second_stamp,
        [second_npc_id, second_cache_id, second_object_id],
        [third_object_id],
    );

    let returned = sim
        .handle(
            Message::MoveAbyssalParticipant {
                request_id: 3,
                ship_id,
                source: third,
                destination: origin,
                preserve_source_pose: false,
                session_handoff: false,
                position: [7_000.0, 8_000.0, 9_000.0],
                direction: [0.0, 1.0, 0.0],
            },
            NOON + 4 * SECOND,
        )
        .unwrap();
    assert!(matches!(returned.last(), Some(Message::MoveAbyssalParticipantReply { outcome: Ok(()), .. })));
    assert_eq!(sim.sessions.get(&77), Some(&origin));
    assert_eq!(sim.scenes[&origin].pilots[&77].ship.spec.ship_id, ship_id);
}

fn assert_abyssal_room_update(
    messages: &[Message],
    session: u64,
    previous_stamp: i64,
    expected_removed: impl IntoIterator<Item = i64>,
    expected_added: impl IntoIterator<Item = i64>,
) {
    use std::collections::BTreeSet;

    let mut removed = BTreeSet::new();
    let mut added = BTreeSet::new();
    for message in messages {
        let Message::Notify { session_id, name, .. } = message else { continue };
        if *session_id != session || name != "DoDestinyUpdate" {
            continue;
        }
        for (name, args) in destiny_actions(message) {
            match (name.as_str(), args.as_slice()) {
                ("SetState", _) => panic!("SetState does not notify the overview of room departures"),
                ("RemoveBalls", [Value::List(ids)]) => {
                    assert!(added.is_empty(), "the old room must leave before the new room arrives");
                    removed.extend(ids.iter().map(|id| wire_integer(id).unwrap()));
                }
                ("AddBalls2", [Value::Tuple(chunk)]) => {
                    let [Value::Buffer(balls), Value::List(extras)] = chunk.as_slice() else {
                        panic!("AddBalls2 must carry a ball buffer and slim dictionaries");
                    };
                    assert_eq!(balls[0], 1);
                    let stamp = i64::from(u32::from_le_bytes(balls[1..5].try_into().unwrap()));
                    assert!(stamp >= previous_stamp, "the client must not discard the new room as stale");
                    for extra in extras {
                        let slim = match extra {
                            Value::Tuple(pair) => &pair[0],
                            slim => slim,
                        };
                        assert!(matches!(slim, Value::Dict(_)));
                        let id = object_field(slim, "itemID").and_then(wire_integer).unwrap();
                        assert!(balls.windows(8).any(|bytes| bytes == id.to_le_bytes()));
                        assert!(added.insert(id), "the same ball was added twice");
                    }
                }
                _ => (),
            }
        }
    }
    assert_eq!(removed, expected_removed.into_iter().collect());
    assert_eq!(added, expected_added.into_iter().collect());
}

#[test]
fn abyssal_boundary_terminally_destroys_after_fifteen_continuous_seconds_outside() {
    let mut simulation = sim();
    let room = SceneKey { location_id: SYSTEM, instance_id: 303, room_index: 1 };
    ensure_abyssal(&mut simulation, room, NOON, 10.0, 0.0);
    let ship_id = 8_200_000_003;
    simulation.handle(abyssal_enter(9, room, ship_id, [11.0, 0.0, 0.0]), NOON).unwrap();

    for second in 1..15 {
        let events = simulation.poll(NOON + second * SECOND);
        assert!(!events.iter().any(
            |message| matches!(message, Message::Destroyed { ship_id: destroyed, .. } if *destroyed == ship_id)
        ));
    }
    let terminal = simulation.poll(NOON + 15 * SECOND);
    assert!(terminal.iter().any(
        |message| matches!(message, Message::Destroyed { ship_id: destroyed, .. } if *destroyed == ship_id)
    ));
}

#[test]
fn abyssal_boundary_terminal_exposure_resets_after_reentry() {
    let mut simulation = sim();
    let room = SceneKey { location_id: SYSTEM, instance_id: 304, room_index: 1 };
    ensure_abyssal(&mut simulation, room, NOON, 10.0, 0.0);
    let ship_id = 8_200_000_004;
    let session = 10;
    simulation.handle(abyssal_enter(session, room, ship_id, [11.0, 0.0, 0.0]), NOON).unwrap();
    simulation.poll(NOON + 7 * SECOND);

    simulation.scenes.get_mut(&room).unwrap().pilots.get_mut(&session).unwrap().ship.position = Vec3::ZERO;
    let safe = simulation.poll(NOON + 8 * SECOND);
    assert!(!safe.iter().any(
        |message| matches!(message, Message::Destroyed { ship_id: destroyed, .. } if *destroyed == ship_id)
    ));

    simulation.scenes.get_mut(&room).unwrap().pilots.get_mut(&session).unwrap().ship.position =
        Vec3::new(11.0, 0.0, 0.0);
    for second in 9..=22 {
        let events = simulation.poll(NOON + second * SECOND);
        assert!(!events.iter().any(
            |message| matches!(message, Message::Destroyed { ship_id: destroyed, .. } if *destroyed == ship_id)
        ));
    }
    let terminal = simulation.poll(NOON + 23 * SECOND);
    assert!(terminal.iter().any(
        |message| matches!(message, Message::Destroyed { ship_id: destroyed, .. } if *destroyed == ship_id)
    ));
}

#[test]
fn abyssal_boundary_damage_ticks_against_players_and_npcs_including_residents_without_clients() {
    let mut sim = sim();
    let room = SceneKey { location_id: SYSTEM, instance_id: 301, room_index: 1 };
    ensure_abyssal(&mut sim, room, NOON, 10.0, 1_000.0);
    let player_ship = 8_200_000_001;
    let npc_ship = 8_200_000_002;
    sim.handle(abyssal_enter(7, room, player_ship, [100.0, 0.0, 0.0]), NOON).unwrap();
    let npc_session = match sim.handle(abyssal_spawn(1, room, npc_ship, [200.0, 0.0, 0.0]), NOON).unwrap()[0]
    {
        Message::SpawnReply { outcome: Ok(session), .. } => session,
        ref message => panic!("unexpected spawn reply {message:?}"),
    };
    assert!(
        !sim.sessions.contains_key(&npc_session),
        "NPCs are scene residents, not Host-owned player sessions"
    );
    let events = sim.poll(NOON + SECOND);
    let destroyed: Vec<i64> = events
        .iter()
        .filter_map(|message| match message {
            Message::Destroyed { ship_id, .. } => Some(*ship_id),
            _ => None,
        })
        .collect();
    assert!(destroyed.contains(&player_ship), "the boundary damage must kill an exposed participant");
    assert!(destroyed.contains(&npc_ship), "the same boundary damage must also apply to NPCs");
}

#[test]
fn an_abyssal_scene_is_retained_until_empty_then_can_be_removed_idempotently() {
    let mut sim = sim();
    let room = SceneKey { location_id: SYSTEM, instance_id: 401, room_index: 1 };
    ensure_abyssal(&mut sim, room, NOON, 10_000.0, 0.0);
    let ship_id = 8_300_000_001;
    sim.handle(abyssal_enter(7, room, ship_id, [100.0, 0.0, 0.0]), NOON).unwrap();
    assert_eq!(
        sim.handle(
            Message::RemoveAbyssalScene {
                request_id: 50,
                scene: room,
                settled_npc_ids: Vec::new(),
                settled_loot_ids: Vec::new()
            },
            NOON
        )
        .unwrap(),
        [Message::RemoveAbyssalSceneReply {
            request_id: 50,
            outcome: Err("ABYSSAL_SCENE_NOT_EMPTY".to_string())
        }]
    );
    sim.handle(Message::Leave { session_id: 7, why: 1 }, NOON).unwrap();
    assert!(
        sim.scenes.contains_key(&room),
        "an empty but active run room remains addressable until Host cleanup"
    );
    assert_eq!(
        sim.handle(
            Message::RemoveAbyssalScene {
                request_id: 51,
                scene: room,
                settled_npc_ids: Vec::new(),
                settled_loot_ids: Vec::new()
            },
            NOON
        )
        .unwrap(),
        [Message::RemoveAbyssalSceneReply { request_id: 51, outcome: Ok(()) }]
    );
    assert!(!sim.scenes.contains_key(&room));
    assert_eq!(
        sim.handle(
            Message::RemoveAbyssalScene {
                request_id: 52,
                scene: room,
                settled_npc_ids: Vec::new(),
                settled_loot_ids: Vec::new()
            },
            NOON
        )
        .unwrap(),
        [Message::RemoveAbyssalSceneReply { request_id: 52, outcome: Ok(()) }]
    );
}

/// Where the player's ship is, plus 500 m along x.
fn beside_the_player(sim: &mut Sim) -> [f64; 3] {
    let at =
        sim.scenes.get_mut(&SceneKey::solar_system(SYSTEM)).unwrap().ship(SESSION, NOON).unwrap().position;
    [at.x + 500.0, at.y, at.z]
}

fn place_player_outside_station(sim: &mut Sim) {
    let scene = sim.scenes.get_mut(&SceneKey::solar_system(SYSTEM)).unwrap();
    let station = scene.system().body(STATION).unwrap().clone();
    let pilot = scene.pilots.get_mut(&SESSION).unwrap();
    let direction = pilot.ship.direction;
    let distance = station.radius + pilot.ship.spec.radius + 1_000.0;
    pilot.ship.position = eve_destiny::Vec3::new(
        station.position.x + direction.x * distance,
        station.position.y + direction.y * distance,
        station.position.z + direction.z * distance,
    );
    pilot.ship.velocity = eve_destiny::Vec3::ZERO;
    pilot.ship.speed_fraction = 0.0;
    pilot.ship.course = crate::ship::Course::Stop;
}

#[test]
fn entity_projection_spawn_wire_preserves_the_type_across_scene_recreation() {
    use crate::brains::rat_tests::{LATER, RAT_SHIP, rat_identity, rat_spec};
    use crate::npc::electronic::{Bindings, load};
    use serde_json::json;

    let mut request = spawn(9, SYSTEM, RAT_SHIP, [8_000.0, 0.0, 0.0]);
    let Message::Spawn(npc) = &mut request else { unreachable!() };
    npc.anchor_ship_id = spec().ship_id;
    npc.ship = rat_spec();
    npc.ship.type_id = 12345;
    npc.identity = rat_identity(15_000.0);
    npc.behavior = crate::brains::BELT_RAT.into();
    let row = json!({"_key": npc.ship.type_id, "dogmaEffects": [{"effectID": 563}]});
    let defs = Bindings {
        effects: [(563, json!({"durationAttributeID": 505, "rangeAttributeID": 103}))].into(),
        defaults: [(505, 60_000.0)].into(),
    };
    let emitters = load(&row, &defs, |id| match id {
        103 => Some(15_000.0),
        105 | 504 => Some(1.0),
        _ => None,
    });
    let mut profiles = crate::world::SimulationProfiles::default();
    profiles.electronic.insert(npc.ship.type_id, emitters.into_boxed_slice());
    let profiles = Arc::new(profiles);
    let frame = request.encode();
    let system = crate::brains::rat_tests::system();
    let universe = Arc::new(Universe::with_systems([(*system).clone()]));
    for _ in 0..2 {
        let mut sim = Sim::new(Arc::clone(&universe));
        sim.handle(enter(SESSION, STATION, SYSTEM), NOON).unwrap();
        sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
        let key = SceneKey::solar_system(SYSTEM);
        sim.scenes.get_mut(&key).unwrap().profiles = Arc::clone(&profiles);
        let decoded = Message::decode(&frame[4..]).unwrap();
        assert_eq!(decoded, request);
        let reply = sim.handle(decoded, LATER).unwrap();
        assert!(matches!(reply[0], Message::SpawnReply { outcome: Ok(_), .. }));
        let events: Vec<_> = (0..=80).flat_map(|tick| sim.poll(LATER + tick * SECOND / 4)).collect();
        let scene = &sim.scenes[&key];
        let rat = scene.session_of(RAT_SHIP).unwrap();
        assert!(scene.locked_by(rat).contains(&spec().ship_id), "{:?}", scene.apart(rat, SESSION));
        assert_eq!(scene.pilots[&SESSION].incoming.scramble_points(), 1.0);
        let remove =
            Message::RemoveSpawnedShip { request_id: 10, solar_system_id: SYSTEM, ship_id: RAT_SHIP };
        let ended = sim.handle(remove, LATER + 21 * SECOND).unwrap();
        assert!(sim.scenes[&key].pilots[&SESSION].incoming.is_empty());
        for (messages, expected) in [
            (events, ["OnJamStart", "OnEwarStart", "OnRefreshBuffBar"]),
            (ended, ["OnJamEnd", "OnEwarEnd", "OnRefreshBuffBar"]),
        ] {
            let mut names = Vec::new();
            for message in &messages {
                if let Message::Notify { session_id: SESSION, name, .. } = message
                    && expected.contains(&name.as_str())
                {
                    assert_eq!(Message::decode(&message.payload()).unwrap(), *message);
                    names.push(name.as_str());
                }
            }
            assert_eq!(names, expected);
        }
    }
}

#[test]
fn an_npc_the_host_asks_for_comes_into_the_scene_of_the_system_and_is_answered_with_its_session() {
    let mut sim = undocked();
    sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    let at = beside_the_player(&mut sim);
    let reply = sim.handle(spawn(5, SYSTEM, 980_050_000_001, at), NOON + 60 * SECOND).unwrap();
    assert!(
        matches!(reply[0], Message::SpawnReply { request_id: 5, outcome: Ok(session) } if is_npc_session(session)),
        "{reply:?}"
    );
    // the player who sees it is told; nobody is told anything for the NPC
    assert!(reply[1..].iter().all(|m| matches!(m, Message::Notify { session_id: SESSION, .. })), "{reply:?}");
    assert_eq!(names(&reply[1..]), ["DoDestinyUpdate"]);
    assert_eq!(sim.ships(), 1, "an NPC is not a session of the host's");
}

#[test]
fn a_launched_inventory_hull_is_removed_as_a_spawn_and_can_be_placed_again() {
    let mut sim = undocked();
    let at = beside_the_player(&mut sim);
    let ship_id = 980_050_000_007;
    let scene = SceneKey::solar_system(SYSTEM);

    for request_id in [1, 4] {
        let Message::Spawn(mut hull) = spawn(request_id, SYSTEM, ship_id, at) else { unreachable!() };
        hull.ship.category_id = 6;
        hull.identity = crate::ship::NpcIdentity { hull: true, ..Default::default() };
        let launched = sim.handle(Message::Spawn(hull), NOON).unwrap();
        assert!(matches!(launched.first(), Some(Message::SpawnReply { outcome: Ok(_), .. })));
        assert!(sim.scenes[&scene].session_of(ship_id).is_some());

        let wrong_kind = sim
            .handle(Message::RemoveUnpilotedShip { request_id: request_id + 1, scene, ship_id }, NOON)
            .unwrap();
        assert!(matches!(
            wrong_kind.first(),
            Some(Message::RemoveUnpilotedShipReply { outcome: Ok(false), .. })
        ));
        let recovered = sim
            .handle(
                Message::RemoveSpawnedShip { request_id: request_id + 2, solar_system_id: SYSTEM, ship_id },
                NOON,
            )
            .unwrap();
        assert!(matches!(recovered.last(), Some(Message::RemoveSpawnedShipReply { removed: true, .. })));
        assert_eq!(sim.scenes[&scene].session_of(ship_id), None);
        assert!(!recovered.iter().any(|message| matches!(message, Message::Destroyed { .. })));
    }
}

#[test]
fn removing_a_spawned_ship_notifies_each_observer_and_only_changes_its_system() {
    let mut other_system = big_station();
    other_system.id = SYSTEM + 1;
    let mut sim = Sim::new(Arc::new(Universe::with_systems([big_station(), other_system])));
    sim.handle(enter(SESSION, STATION, SYSTEM), NOON).unwrap();
    place_player_outside_station(&mut sim);
    let at = beside_the_player(&mut sim);
    let Message::Enter(mut observer) = other_enter() else { unreachable!() };
    observer.how = How::InSpace;
    observer.position = Some(at);
    observer.direction = Some([1.0, 0.0, 0.0]);
    sim.handle(Message::Enter(observer), NOON).unwrap();
    for session_id in [SESSION, OTHER] {
        sim.handle(Message::Bind { session_id }, NOON).unwrap();
    }

    let ship_id = 980_050_000_007;
    for (request_id, solar_system_id, id) in [(1, SYSTEM, ship_id), (2, SYSTEM + 1, ship_id + 1)] {
        let spawned = sim.handle(spawn(request_id, solar_system_id, id, at), NOON).unwrap();
        assert!(matches!(spawned.first(), Some(Message::SpawnReply { outcome: Ok(_), .. })));
    }
    let scene = SceneKey::solar_system(SYSTEM);
    let other_scene = SceneKey::solar_system(SYSTEM + 1);
    let npc_session = sim.scenes[&scene].session_of(ship_id).unwrap();
    assert_eq!(sim.scenes[&other_scene].session_of(ship_id + 1), Some(npc_session));
    assert!(!sim.sessions.contains_key(&npc_session));
    for session in [SESSION, OTHER] {
        assert!(sim.scenes[&scene].ships_in_view(session).iter().any(|ship| ship.spec.ship_id == ship_id));
    }

    let hauler = ship_id + 2;
    sim.handle(spawn(7, SYSTEM, hauler, at), NOON).unwrap();
    let hauler_session = sim.scenes[&scene].session_of(hauler).unwrap();
    sim.scenes.get_mut(&scene).unwrap().pilots.get_mut(&hauler_session).unwrap().incoming.upsert(
        99,
        98,
        crate::ewar::Lasting::Scramble { strength: 100.0, blocks_mwd: true },
        NOON + SECOND,
    );
    let depart = Message::Command {
        session_id: 8,
        command: crate::link::COMMAND_DEPART_NPC_IF_NOT_TACKLED,
        args: vec![f64::from(SYSTEM), hauler as f64],
    };
    let refused = sim.handle(depart.clone(), NOON).unwrap();
    assert!(matches!(refused.last(), Some(Message::Refused { reason, .. }) if reason == "WARP_SCRAMBLED"));
    assert_eq!(sim.scenes[&scene].session_of(hauler), Some(hauler_session));

    sim.scenes.get_mut(&scene).unwrap().pilots.get_mut(&hauler_session).unwrap().incoming =
        Default::default();
    let departed = sim.handle(depart, NOON).unwrap();
    assert!(matches!(departed.last(), Some(Message::Accepted { session_id: 8, .. })));
    assert!(!departed.iter().any(|message| matches!(message, Message::Destroyed { .. })));
    assert_eq!(sim.scenes[&scene].session_of(hauler), None);

    let remove = |request_id, solar_system_id, ship_id| Message::RemoveSpawnedShip {
        request_id,
        solar_system_id,
        ship_id,
    };
    for (request_id, solar_system_id, id) in [(3, SYSTEM + 1, ship_id), (4, SYSTEM, spec().ship_id)] {
        assert_eq!(
            sim.handle(remove(request_id, solar_system_id, id), NOON).unwrap(),
            [Message::RemoveSpawnedShipReply { request_id, solar_system_id, ship_id: id, removed: false }]
        );
    }
    let told = sim.handle(remove(5, SYSTEM, ship_id), NOON + SECOND).unwrap();
    let (reply, updates) = told.split_last().unwrap();
    assert_eq!(
        *reply,
        Message::RemoveSpawnedShipReply { request_id: 5, solar_system_id: SYSTEM, ship_id, removed: true }
    );
    let mut observers = Vec::new();
    assert!(
        updates.contains(&Message::DamageableEntityRemoved { solar_system_id: SYSTEM, entity_id: ship_id })
    );
    for update in updates.iter().filter(|message| !matches!(message, Message::DamageableEntityRemoved { .. }))
    {
        let Message::Notify { session_id, .. } = update else { panic!("unexpected message: {update:?}") };
        observers.push(*session_id);
        let actions = destiny_actions(update);
        let [(name, args)] = actions.as_slice() else { panic!("unexpected Destiny actions: {actions:?}") };
        assert_eq!(name, "RemoveBalls");
        let [Value::List(ids)] = args.as_slice() else { panic!("unexpected RemoveBalls args: {args:?}") };
        assert_eq!(ids.iter().map(wire_integer).collect::<Vec<_>>(), [Some(ship_id)]);
    }
    observers.sort_unstable();
    let mut expected = [SESSION, OTHER];
    expected.sort_unstable();
    assert_eq!(observers, expected);
    assert_eq!(sim.scenes[&scene].session_of(ship_id), None);
    assert_eq!(sim.scenes[&scene].session_of(spec().ship_id), Some(SESSION));
    assert_eq!(sim.scenes[&other_scene].session_of(ship_id + 1), Some(npc_session));
    assert_eq!(
        sim.handle(remove(6, SYSTEM, ship_id), NOON + SECOND).unwrap(),
        [Message::RemoveSpawnedShipReply { request_id: 6, solar_system_id: SYSTEM, ship_id, removed: false }]
    );
}

#[test]
fn an_npc_the_host_places_from_a_ship_comes_that_far_from_where_the_ship_is_and_one_placed_from_a_ship_that_is_not_there_is_refused()
 {
    let mut sim = undocked();
    place_player_outside_station(&mut sim);
    let there =
        sim.scenes.get_mut(&SceneKey::solar_system(SYSTEM)).unwrap().ship(SESSION, NOON).unwrap().position;
    let Message::Spawn(mut request) = spawn(9, SYSTEM, 980_050_000_005, [0.0; 3]) else { unreachable!() };
    request.anchor_ship_id = spec().ship_id;
    request.position = [3_000.0, -200.0, 50.0];
    let reply = sim.handle(Message::Spawn(request.clone()), NOON).unwrap();
    assert!(
        matches!(reply[0], Message::SpawnReply { outcome: Ok(session), .. } if is_npc_session(session)),
        "{reply:?}"
    );
    let scene = sim.scenes.get_mut(&SceneKey::solar_system(SYSTEM)).unwrap();
    let npc = scene.session_of(980_050_000_005).unwrap();
    let at = scene.ship(npc, NOON).unwrap().position;
    assert_eq!((at.x - there.x, at.y - there.y, at.z - there.z), (3_000.0, -200.0, 50.0));
    request.anchor_ship_id = 12;
    request.ship.ship_id = 980_050_000_006;
    let refused = sim.handle(Message::Spawn(request), NOON).unwrap();
    assert_eq!(refused, [Message::SpawnReply { request_id: 9, outcome: Err("NO_SHIP 12".to_string()) }]);
}

#[test]
fn homefront_weather_refresh_keeps_the_resident_and_cannot_recreate_a_lost_ship() {
    let mut sim = undocked();
    let key = SceneKey::solar_system(SYSTEM);
    let id = 980_050_000_003;
    sim.handle(spawn(1, SYSTEM, id, [0.0; 3]), NOON).unwrap();
    let session = sim.scenes[&key].session_of(id).unwrap();
    let Message::Spawn(mut change) = spawn(2, SYSTEM, id, [500.0; 3]) else { unreachable!() };
    change.behavior = "homefront weather".into();
    change.ship.max_velocity = 765.0;
    sim.handle(Message::Spawn(change.clone()), NOON).unwrap();
    let ship = &sim.scenes[&key].pilots[&session].ship;
    assert_eq!(ship.spec.max_velocity, 765.0);
    assert_eq!(ship.position.x, 0.0);
    change.ship.ship_id += 1;
    let response = sim.handle(Message::Spawn(change), NOON).unwrap();
    assert!(matches!(response.as_slice(), [Message::SpawnReply { outcome: Err(_), .. }]));
    assert!(sim.scenes[&key].session_of(id + 1).is_none());
}

#[test]
fn an_npc_spawn_creates_a_normal_system_scene_and_rejects_missing_or_invalid_scenes() {
    let mut sim = undocked();
    let scene = SceneKey::solar_system(SYSTEM);
    let player_position = sim.scenes[&scene].pilots[&SESSION].ship.position;
    assert!(sim.handle(Message::Leave { session_id: SESSION, why: 1 }, NOON).unwrap().is_empty());
    assert!(sim.scenes.is_empty());

    let npc_id = 980_050_000_002;
    let at = [player_position.x, player_position.y, player_position.z];
    let spawned = sim.handle(spawn(6, SYSTEM, npc_id, at), NOON).unwrap();
    let npc_session = match spawned.as_slice() {
        [Message::SpawnReply { request_id: 6, outcome: Ok(session) }] => *session,
        other => panic!("unexpected NPC spawn result: {other:?}"),
    };
    assert!(is_npc_session(npc_session));
    assert!(sim.scenes[&scene].session_of(npc_id).is_some());

    let entered = sim.handle(enter(SESSION, STATION, SYSTEM), NOON + SECOND).unwrap();
    assert!(
        entered
            .iter()
            .any(|message| matches!(message, Message::EnterReply { session_id: SESSION, outcome: Ok(()) }))
    );
    let bound = sim.handle(Message::Bind { session_id: SESSION }, NOON + SECOND).unwrap();
    assert!(names(&bound).iter().any(|name| name == "DoDestinyUpdate"));
    assert!(sim.scenes[&scene].ships_in_view(SESSION).iter().any(|ship| ship.spec.ship_id == npc_id));

    let unknown_system = sim.handle(spawn(7, SYSTEM + 1_000_000, npc_id + 1, [0.0; 3]), NOON).unwrap();
    assert!(
        matches!(&unknown_system[..], [Message::SpawnReply { request_id: 7, outcome: Err(reason) }] if reason.starts_with("UNKNOWN_SYSTEM")),
        "{unknown_system:?}"
    );

    let Message::Spawn(mut missing_private) = spawn(8, SYSTEM, npc_id + 2, [0.0; 3]) else { unreachable!() };
    missing_private.scene = SceneKey { location_id: SYSTEM, instance_id: 99, room_index: 1 };
    assert_eq!(
        sim.handle(Message::Spawn(missing_private), NOON).unwrap(),
        [Message::SpawnReply { request_id: 8, outcome: Err(format!("NO_SCENE {SYSTEM}:99:1")) }]
    );

    let Message::Spawn(mut invalid) = spawn(9, SYSTEM, npc_id + 3, [0.0; 3]) else { unreachable!() };
    invalid.scene = SceneKey { location_id: 0, instance_id: 0, room_index: 0 };
    assert_eq!(
        sim.handle(Message::Spawn(invalid), NOON).unwrap(),
        [Message::SpawnReply { request_id: 9, outcome: Err("BAD_SCENE_KEY".to_string()) }]
    );
}

#[test]
fn a_ship_the_host_asks_to_destroy_is_gone_and_seen_to_go_and_a_player_is_told_to_the_host() {
    let mut sim = undocked();
    place_player_outside_station(&mut sim);
    sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    let at = beside_the_player(&mut sim);
    let reply = sim.handle(spawn(8, SYSTEM, 980_050_000_004, at), NOON + 60 * SECOND).unwrap();
    assert!(matches!(reply[0], Message::SpawnReply { outcome: Ok(_), .. }));
    let told = sim
        .handle(Message::Destroy { ship_id: 980_050_000_004, credit: Default::default() }, NOON + 61 * SECOND)
        .unwrap();
    // the explosion and wreck update the bound observer; the host receives the NPC's Destroyed record
    assert_eq!(&names(&told)[..2], ["DoDestinyUpdate", "DoDestinyUpdate"]);
    let gone: Vec<_> = told.iter().filter(|m| matches!(m, Message::Destroyed { .. })).collect();
    assert!(
        matches!(gone[..], [Message::Destroyed {
            ship_id: 980_050_000_004, wreck_id, killer_ship_id: 0, simulation_owned: false, ..
        }] if *wreck_id != 0),
        "{told:?}"
    );
    assert_eq!(told.len(), 3);
    // a player's ship: the host is told with `Destroyed`, and the session is no longer in space
    let told = sim
        .handle(Message::Destroy { ship_id: spec().ship_id, credit: Default::default() }, NOON + 62 * SECOND)
        .unwrap();
    assert!(
        told.iter().any(|m| matches!(m, Message::Destroyed { session_id: SESSION, ship_id, wreck_id: 0, killer_ship_id: 0, .. } if *ship_id == spec().ship_id)),
        "{told:?}"
    );
    assert_eq!(sim.ships(), 0);
    let none =
        sim.handle(Message::Destroy { ship_id: 12, credit: Default::default() }, NOON + 63 * SECOND).unwrap();
    assert_eq!(none, []);
}

fn capsule() -> Box<crate::ship::ShipSpec> {
    let mut capsule = spec();
    capsule.ship_id = 9_988_400_002_416;
    capsule.type_id = 670;
    capsule.group_id = 29;
    capsule.name = "Capsule".to_string();
    Box::new(capsule)
}

fn lose_the_ship(sim: &mut Sim, at: i64) -> Message {
    let told =
        sim.handle(Message::Destroy { ship_id: spec().ship_id, credit: Default::default() }, at).unwrap();
    told.into_iter().find(|m| matches!(m, Message::Destroyed { .. })).expect("the host is told")
}

#[test]
fn a_session_that_lost_its_ship_keeps_its_ballpark_and_is_given_a_capsule_by_the_host() {
    let mut sim = undocked();
    sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    let Message::Destroyed { position, direction, .. } = lose_the_ship(&mut sim, NOON + 61 * SECOND) else {
        unreachable!()
    };
    assert_eq!(sim.ships(), 0, "no ship of it is in space");
    assert_eq!(sim.scenes.len(), 1, "the scene keeps its ballpark");

    let told = sim
        .handle(
            Message::Respawn { session_id: SESSION, ship: capsule(), position, direction },
            NOON + 62 * SECOND,
        )
        .unwrap();
    assert_eq!(told.last(), Some(&Message::EnterReply { session_id: SESSION, outcome: Ok(()) }));
    let notified = &told[..told.len() - 1];
    assert!(notified.iter().all(|m| matches!(m, Message::Notify { session_id: SESSION, .. })), "{told:?}");
    assert_eq!(names(notified), ["DoDestinyUpdate"], "the ball of the capsule, before the answer");
    assert_eq!(sim.ships(), 1);

    // and commands reach the new ship
    let stop = sim
        .handle(Message::Command { session_id: SESSION, command: 3, args: vec![] }, NOON + 63 * SECOND)
        .unwrap();
    assert!(!stop.iter().any(|m| matches!(m, Message::Refused { .. })), "{stop:?}");
}

#[test]
fn stored_departure_and_boarding_a_launched_hull_leave_one_live_ball() {
    for bound in [false, true] {
        let mut sim = undocked();
        if bound {
            sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
        }
        let key = SceneKey::solar_system(SYSTEM);
        let launched_id = crate::brains::rat_tests::RAT_SHIP;
        let live_position = [23_100.0, 700.0, 300.0];
        let mut request = spawn(90, SYSTEM, launched_id, live_position);
        let Message::Spawn(launch) = &mut request else { unreachable!() };
        launch.identity.hull = true;
        launch.ship.category_id = spec().category_id;
        launch.ship.owner_id = spec().owner_id;
        let spawned = sim.handle(request.clone(), NOON + SECOND).unwrap();
        assert!(matches!(spawned.last(), Some(Message::SpawnReply { outcome: Ok(_), .. })));
        let restored = sim.handle(request, NOON + SECOND).unwrap();
        assert_eq!(spawned.last(), restored.last());
        assert_eq!(sim.scenes[&key].pilots.len(), 2);
        let before = sim.scenes[&key].session_of(launched_id).unwrap();

        let departures =
            sim.handle(Message::Leave { session_id: SESSION, why: 6 }, NOON + 2 * SECOND).unwrap();
        assert_eq!(sim.scenes[&key].pilots.len(), 1);
        assert!(sim.scenes[&key].session_of(spec().ship_id).is_none());
        assert_eq!(names(&departures).iter().any(|name| name == "DoDestinyUpdate"), bound);

        let mut next = spec();
        next.ship_id = launched_id;
        let boarded = sim
            .handle(
                Message::Respawn {
                    session_id: SESSION,
                    ship: Box::new(next),
                    position: [0.0; 3],
                    direction: [1.0, 0.0, 0.0],
                },
                NOON + 3 * SECOND,
            )
            .unwrap();
        assert_eq!(boarded.last(), Some(&Message::EnterReply { session_id: SESSION, outcome: Ok(()) }));
        let scene = &sim.scenes[&key];
        assert_eq!(scene.pilots.len(), 1);
        assert!(!scene.contains(before));
        assert_eq!(scene.session_of(launched_id), Some(SESSION));
        assert_eq!(scene.pilots[&SESSION].ship.position, Vec3::new(23_100.0, 700.0, 300.0));
        assert!(scene.pilots[&SESSION].ship.npc.is_none());
        assert_eq!(scene.is_bound(SESSION), bound);
    }
}

#[test]
fn a_capsule_is_refused_to_a_session_that_did_not_lose_its_ship_and_one_that_left_loses_the_scene() {
    let mut sim = undocked();
    let refused = sim
        .handle(
            Message::Respawn {
                session_id: SESSION,
                ship: capsule(),
                position: [0.0; 3],
                direction: [1.0, 0.0, 0.0],
            },
            NOON,
        )
        .unwrap();
    assert!(
        matches!(&refused[..], [Message::EnterReply { outcome: Err(reason), .. }] if reason.starts_with("ALREADY_IN_SPACE")),
        "{refused:?}"
    );
    let none = sim
        .handle(
            Message::Respawn {
                session_id: 99,
                ship: capsule(),
                position: [0.0; 3],
                direction: [1.0, 0.0, 0.0],
            },
            NOON,
        )
        .unwrap();
    assert!(matches!(&none[..], [Message::EnterReply { session_id: 99, outcome: Err(_) }]), "{none:?}");

    lose_the_ship(&mut sim, NOON + 61 * SECOND);
    assert_eq!(sim.scenes.len(), 1);
    sim.handle(Message::Leave { session_id: SESSION, why: 1 }, NOON + 62 * SECOND).unwrap();
    assert_eq!(sim.scenes.len(), 0, "nobody is there: no scene");
    let late = sim
        .handle(
            Message::Respawn {
                session_id: SESSION,
                ship: capsule(),
                position: [0.0; 3],
                direction: [1.0, 0.0, 0.0],
            },
            NOON + 63 * SECOND,
        )
        .unwrap();
    assert!(matches!(&late[..], [Message::EnterReply { outcome: Err(_), .. }]), "{late:?}");
}

fn wreck_placement(system: i32, id: i64, at: [f64; 3]) -> Message {
    Message::PlaceWreck(Box::new(crate::link::WreckPlacement {
        scene: SceneKey::solar_system(system),
        wreck_id: id,
        group_id: crate::wreck::WRECK_GROUP,
        kind: crate::wreck::WreckKind {
            type_id: 26_506,
            name: "Caldari Frigate Wreck".into(),
            graphic_id: Some(3117),
        },
        position: at,
        direction: [1.0, 0.0, 0.0],
        radius: 47.0,
        launcher_id: spec().ship_id,
        credit: crate::death::Credit {
            character_id: 140_000_342,
            corporation_id: 1_000_006,
            alliance_id: 0,
            war_faction_id: 500_001,
        },
        is_empty: false,
        loot_fleet_id: 0,
        anchor: crate::link::ContainerAnchor::Unspecified,
        persistent: false,
    }))
}

#[test]
fn persistent_structure_drops_survive_the_wreck_lifetime() {
    let mut sim = undocked();
    let scene = SceneKey::solar_system(SYSTEM);
    let id = 8_900_101_111;
    let mut placement = wreck_placement(SYSTEM, id, [100.0, 200.0, 300.0]);
    if let Message::PlaceWreck(ref mut wreck) = placement {
        wreck.persistent = true;
    } else {
        panic!("expected wreck placement");
    }
    assert_eq!(Message::decode(&placement.payload()).unwrap(), placement);
    sim.handle(placement, NOON).unwrap();
    sim.scenes.get_mut(&scene).unwrap().expire_wrecks(NOON + crate::wreck::WRECK_LIFETIME + SECOND);
    assert_eq!(sim.scenes[&scene].wreck(id).unwrap().expires_at, i64::MAX);
}

#[test]
fn tournament_wreck_query_and_removal_confirm_actual_scene_and_preserve_other_objects() {
    let mut sim = undocked();
    let scene = SceneKey::solar_system(SYSTEM);
    let target = 8_900_101_001;
    let other = 8_900_101_002;
    let beacon = 8_900_101_003;
    sim.handle(wreck_placement(SYSTEM, target, [100.0, 200.0, 300.0]), NOON).unwrap();
    sim.handle(wreck_placement(SYSTEM, other, [300.0, 200.0, 100.0]), NOON).unwrap();
    sim.handle(
        Message::EnsureTournamentBeacon {
            request_id: 100,
            scene,
            item_id: beacon,
            type_id: 10645,
            group_id: 310,
            category_id: 2,
            owner_id: 90000001,
            graphic_id: 1211,
            name: "Arena".to_string(),
            position: [1.0, 2.0, 3.0],
            radius: 5.0,
        },
        NOON,
    )
    .unwrap();
    let query = Message::QueryTournamentWreck { request_id: 101, scene, item_id: target };
    assert_eq!(Message::decode(&query.payload()).unwrap(), query);
    let before = sim.handle(query, NOON).unwrap();
    assert!(matches!(&before[..], [Message::QueryTournamentWreckReply { outcome: Ok(true), .. }]));
    assert_eq!(Message::decode(&before[0].payload()).unwrap(), before[0]);
    let outside = Message::RemoveTournamentWreck {
        request_id: 107,
        scene,
        item_id: target,
        owner_id: 140_000_342,
        launcher_id: spec().ship_id,
        type_id: 26_506,
        center: [1000.0, 200.0, 300.0],
        radius: 10.0,
    };
    let denied = sim.handle(outside, NOON).unwrap();
    assert!(
        matches!(&denied[..], [Message::RemoveTournamentWreckReply { outcome: Err(error), .. }] if error == "TOURNAMENT_WRECK_GUARD_MISMATCH")
    );
    let wrong_owner = Message::RemoveTournamentWreck {
        request_id: 108,
        scene,
        item_id: target,
        owner_id: 140_000_343,
        launcher_id: spec().ship_id,
        type_id: 26_506,
        center: [100.0, 200.0, 300.0],
        radius: 10.0,
    };
    let denied = sim.handle(wrong_owner, NOON).unwrap();
    assert!(
        matches!(&denied[..], [Message::RemoveTournamentWreckReply { outcome: Err(error), .. }] if error == "TOURNAMENT_WRECK_GUARD_MISMATCH")
    );
    let removal = Message::RemoveTournamentWreck {
        request_id: 102,
        scene,
        item_id: target,
        owner_id: 140_000_342,
        launcher_id: spec().ship_id,
        type_id: 26_506,
        center: [100.0, 200.0, 300.0],
        radius: 10.0,
    };
    assert_eq!(Message::decode(&removal.payload()).unwrap(), removal);
    let removed = sim.handle(removal, NOON).unwrap();
    let acknowledgement = removed
        .iter()
        .find(|m| matches!(m, Message::RemoveTournamentWreckReply { outcome: Ok(true), .. }))
        .unwrap();
    assert_eq!(Message::decode(&acknowledgement.payload()).unwrap(), *acknowledgement);
    let after =
        sim.handle(Message::QueryTournamentWreck { request_id: 103, scene, item_id: target }, NOON).unwrap();
    assert!(matches!(&after[..], [Message::QueryTournamentWreckReply { outcome: Ok(false), .. }]));
    let other_check =
        sim.handle(Message::QueryTournamentWreck { request_id: 104, scene, item_id: other }, NOON).unwrap();
    assert!(matches!(&other_check[..], [Message::QueryTournamentWreckReply { outcome: Ok(true), .. }]));
    let beacon_check =
        sim.handle(Message::GetSceneBody { request_id: 105, scene, item_id: beacon }, NOON).unwrap();
    assert!(matches!(&beacon_check[..], [Message::GetSceneBodyReply { outcome: Ok(_), .. }]));
    let missing_scene = SceneKey::solar_system(SYSTEM + 1);
    let unloaded = sim
        .handle(
            Message::QueryTournamentWreck { request_id: 106, scene: missing_scene, item_id: target },
            NOON,
        )
        .unwrap();
    assert!(
        matches!(&unloaded[..], [Message::QueryTournamentWreckReply { outcome: Err(error), .. }] if error == "SCENE_NOT_LOADED")
    );
}

#[test]
fn a_wreck_the_host_made_is_put_in_space_with_its_id_for_whoever_can_see_it_and_kept_for_two_hours() {
    let mut sim = undocked();
    sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    let at = beside_the_player(&mut sim);
    let told = sim.handle(wreck_placement(SYSTEM, 9_988_400_002_417, at), NOON + 5 * SECOND).unwrap();
    assert_eq!(names(&told), ["DoDestinyUpdate"], "{told:?}");
    assert_eq!(
        sim.scenes[&SceneKey::solar_system(SYSTEM)].wreck(9_988_400_002_417).map(|w| w.rights.character_id),
        Some(140_000_342)
    );
    assert_eq!(
        sim.scenes[&SceneKey::solar_system(SYSTEM)].wreck(9_988_400_002_417).map(|w| w.expires_at),
        Some(NOON + 5 * SECOND + crate::wreck::WRECK_LIFETIME)
    );
    // a system nobody is in has no scene to put a wreck in
    let none = sim.handle(wreck_placement(30_000_142, 9_988_400_002_418, at), NOON + 6 * SECOND).unwrap();
    assert_eq!(none, []);
}

#[test]
fn a_ballpark_snapshot_contains_only_nearby_live_rocks_with_their_current_stock() {
    let mut sim = undocked();
    let key = SceneKey::solar_system(SYSTEM);
    let position = sim.scenes[&key].pilots[&SESSION].ship.position;
    let asteroid_id = spec().ship_id + 1;
    let placement = crate::link::AsteroidPlacement {
        solar_system_id: SYSTEM,
        asteroid_id,
        type_id: 1230,
        group_id: 462,
        category_id: 25,
        name: "Veldspar".into(),
        graphic_id: None,
        position: [position.x, position.y, position.z],
        direction: [1.0, 0.0, 0.0],
        radius: 25.0,
        units_remaining: 100,
    };
    let place =
        |sim: &mut Sim, placement, at| sim.handle(Message::PlaceAsteroid(Box::new(placement)), at).unwrap();
    assert!(place(&mut sim, placement.clone(), NOON).is_empty());
    let mut distant = placement.clone();
    distant.asteroid_id += 1;
    distant.position[0] += 2.0 * crate::visibility::GRID_BOX;
    assert!(place(&mut sim, distant.clone(), NOON).is_empty());

    let rocks_in_snapshot = |messages: Vec<Message>| {
        let (_, args) = messages
            .iter()
            .filter(|message| matches!(message, Message::Notify { name, .. } if name == "DoDestinyUpdate"))
            .flat_map(destiny_actions)
            .find(|(name, _)| name == "SetState")
            .expect("the scene responds with its full ballpark");
        let Some(Value::List(slims)) = object_field(&args[0], "slims") else {
            panic!("SetState has no slim list");
        };
        let Some(Value::Buffer(balls)) = object_field(&args[0], "state") else {
            panic!("SetState has no ball buffer");
        };
        slims
            .iter()
            .filter_map(|slim| {
                let id = object_field(slim, "itemID").and_then(wire_integer)?;
                if id != asteroid_id && id != distant.asteroid_id {
                    return None;
                }
                assert!(balls.windows(8).any(|window| window == id.to_le_bytes()), "rock {id} has no ball");
                let stock = object_field(slim, "quantity").and_then(wire_integer).expect("rock stock");
                Some((id, stock))
            })
            .collect::<Vec<_>>()
    };
    let bind = sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    assert_eq!(rocks_in_snapshot(bind), [(asteroid_id, 100)]);

    assert!(!sim.scenes.get_mut(&key).unwrap().change_asteroid(asteroid_id, 60, NOON + SECOND).is_empty());
    assert!(place(&mut sim, placement.clone(), NOON + SECOND).is_empty());
    let refresh = Message::UpdateState { session_id: SESSION };
    assert_eq!(rocks_in_snapshot(sim.handle(refresh.clone(), NOON + SECOND).unwrap()), [(asteroid_id, 60)]);

    let depleted = sim.scenes.get_mut(&key).unwrap().change_asteroid(asteroid_id, 0, NOON + 2 * SECOND);
    assert!(!depleted.is_empty());
    assert!(place(&mut sim, placement, NOON + 2 * SECOND).is_empty());
    assert!(rocks_in_snapshot(sim.handle(refresh, NOON + 2 * SECOND).unwrap()).is_empty());
}

#[test]
fn mining_cycles_can_measure_a_placed_belt_rock_and_keep_the_partial_yield_on_retry() {
    let mut sim = sim();
    let key = SceneKey::solar_system(SYSTEM);
    let mut ship = spec();
    let module_id = ship.modules[0].item_id;
    ship.modules[0].type_id = 483; // Miner I
    sim.handle(
        Message::Enter(Box::new(Enter {
            session_id: SESSION,
            scene: key,
            how: How::InSpace,
            station_id: 0,
            ship,
            position: Some([100_000.0, 0.0, 0.0]),
            direction: Some([1.0, 0.0, 0.0]),
        })),
        NOON,
    )
    .unwrap();
    let rock = spec().ship_id + 2;
    let pos = sim.scenes[&key].pilots[&SESSION].ship.position;
    sim.handle(
        Message::PlaceAsteroid(Box::new(crate::link::AsteroidPlacement {
            solar_system_id: SYSTEM,
            asteroid_id: rock,
            type_id: 1230,
            group_id: 462,
            category_id: 25,
            name: "Veldspar".into(),
            graphic_id: None,
            position: [pos.x + 1_444.0, pos.y, pos.z],
            direction: [1.0, 0.0, 0.0],
            radius: 25.0,
            units_remaining: 150_000,
        })),
        NOON,
    )
    .unwrap();
    sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    sim.handle(Message::Command { session_id: SESSION, command: 10, args: vec![rock as f64] }, NOON).unwrap();
    let start = NOON + 40 * SECOND;
    sim.poll(start);
    assert!(sim.scenes[&key].locked_by(SESSION).contains(&rock));
    let effect = crate::modules::Effect {
        module_type: 483,
        fx: "effects.Mining".into(),
        duration_ms: 15_000.0,
        repeat: 3,
        target_id: rock,
        action: Some(crate::modules::Action::Mining {
            family: crate::modules::MiningFamily::Ore,
            mining_amount_m3: 40.0,
            waste_multiplier: 0.0,
            waste_probability: 0.0,
            crit_probability: 0.0,
            crit_multiplier: 0.0,
        }),
        ..afterburner(module_id)
    };
    let started =
        sim.handle(Message::Activate { session_id: SESSION, effect: Box::new(effect) }, start).unwrap();
    assert!(
        started.contains(&Message::Accepted { session_id: SESSION, command: 17, at: start }),
        "{started:?}"
    );

    let boundary = start + 15 * SECOND;
    let full = sim.poll(boundary);
    let cycle = full
        .iter()
        .find_map(|m| match m {
            Message::ModuleWorkCycle {
                module_id: id,
                target_id,
                cycle_id,
                command,
                mining_amount_m3,
                ..
            } => {
                assert_eq!(*id, module_id);
                assert_eq!(*target_id, rock);
                assert_eq!(*command, crate::modules::WORK_MINE);
                assert_eq!(*mining_amount_m3, 40.0);
                Some(*cycle_id)
            }
            _ => None,
        })
        .expect("the real cycle asks the Host for the laser's full yield");
    let measure = Message::Command {
        session_id: SESSION,
        command: crate::link::COMMAND_MEASURE,
        args: vec![rock as f64],
    };
    let measured = sim.handle(measure, boundary).unwrap();
    assert!(
        matches!(measured.as_slice(), [Message::Measured { distance: Some(distance), .. }]
        if (distance - (1_444.0 - 25.0 - spec().radius)).abs() < 0.001),
        "{measured:?}"
    );
    let grant = |cycle_id, units_remaining, delivered_units, complete| Message::ModuleWorkResult {
        session_id: SESSION,
        module_id,
        target_id: rock,
        cycle_id,
        accepted: true,
        reason: String::new(),
        units_remaining,
        delivered_units,
        complete,
        depleted_units: delivered_units,
    };
    sim.handle(grant(cycle, 149_600, 400, false), boundary).unwrap();
    assert_eq!(sim.scenes[&key].asteroids[&rock].units_remaining, 149_600);

    let stop = boundary + 15 * SECOND / 2;
    let partial = sim
        .handle(Message::Command { session_id: SESSION, command: 16, args: vec![module_id as f64] }, stop)
        .unwrap();
    let request = partial
        .iter()
        .find(|m| {
            matches!(
                m, Message::ModuleWorkCycle { target_id, mining_amount_m3, .. }
                    if *target_id == rock && *mining_amount_m3 == 20.0
            )
        })
        .expect("manual stop asks for the elapsed half of the second cycle");
    let Message::ModuleWorkCycle { cycle_id, .. } = request else { unreachable!() };
    assert_ne!(*cycle_id, cycle);
    let retry_at = stop + crate::modules::WORK_RESEND_TICKS;
    let resent = sim.poll(retry_at);
    assert!(resent.contains(request), "retry changed the partial request: {resent:?}");
    let ended = sim.handle(grant(*cycle_id, 149_400, 200, false), retry_at).unwrap();
    assert!(
        ended.iter().any(|m| matches!(m, Message::ModuleEnded { module_id: id, .. } if *id == module_id))
    );
    assert_eq!(sim.scenes[&key].asteroids[&rock].units_remaining, 149_400);
    assert!(!sim.poll(retry_at + 15 * SECOND).iter().any(|m| matches!(m, Message::ModuleWorkCycle { .. })));
}

#[test]
fn the_remove_wreck_wire_also_removes_moon_asteroids() {
    let mut sim = undocked();
    sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    let asteroid_id = spec().ship_id + 1;
    let ship = sim.scenes[&SceneKey::solar_system(SYSTEM)].pilots[&SESSION].ship.position;
    let placed = sim
        .handle(
            Message::PlaceAsteroid(Box::new(crate::link::AsteroidPlacement {
                solar_system_id: SYSTEM,
                asteroid_id,
                type_id: 45_490,
                group_id: 1884,
                category_id: 25,
                name: "Zeolites".into(),
                graphic_id: None,
                position: [ship.x, ship.y, ship.z],
                direction: [1.0, 0.0, 0.0],
                radius: 100.0,
                units_remaining: 100,
            })),
            NOON + SECOND,
        )
        .unwrap();
    assert_eq!(names(&placed), ["DoDestinyUpdate"]);

    let removed =
        sim.handle(Message::RemoveWreck { wreck_id: asteroid_id, effect: 2 }, NOON + 2 * SECOND).unwrap();
    assert_eq!(names(&removed), ["DoDestinyUpdate"]);
    assert!(
        sim.handle(Message::RemoveWreck { wreck_id: asteroid_id, effect: 2 }, NOON + 3 * SECOND)
            .unwrap()
            .is_empty()
    );
    assert_eq!(
        sim.handle(
            Message::Command {
                session_id: SESSION,
                command: crate::link::COMMAND_MEASURE,
                args: vec![asteroid_id as f64],
            },
            NOON + 3 * SECOND,
        )
        .unwrap(),
        [Message::Measured { session_id: SESSION, command: 20, distance: None }]
    );
}

fn can_placement(id: i64) -> Message {
    Message::PlaceContainer(Box::new(crate::link::ContainerPlacement {
        session_id: SESSION,
        container_id: id,
        kind: crate::wreck::WreckKind { type_id: 23, name: "Cargo Container".into(), graphic_id: Some(1176) },
        radius: 14.0,
        launcher_id: spec().ship_id,
        credit: crate::death::Credit {
            character_id: 140_000_342,
            corporation_id: 1_000_006,
            alliance_id: 0,
            war_faction_id: 0,
        },
        distance: 275.0,
        expected_scene: None,
    }))
}

/// The host's queries reach the scene (a position, a drop point): before, codes 21 to 23 were refused as unknown, so the host's position queries failed in the
/// simulation. A drop point is 2,500 m from the ship along its heading.
#[test]
fn the_host_queries_are_answered_and_a_drop_point_is_2500_metres_from_the_ship() {
    let mut sim = undocked();
    sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    let ship = spec().ship_id as f64;
    let at = sim
        .handle(Message::Command { session_id: SESSION, command: 23, args: vec![ship] }, NOON + SECOND)
        .unwrap();
    let [Message::Position { command: 23, position: here, .. }] = &at[..] else { panic!("{at:?}") };
    let dropped = sim
        .handle(Message::Command { session_id: SESSION, command: 25, args: vec![2_500.0] }, NOON + SECOND)
        .unwrap();
    let [Message::Position { command: 25, position: there, .. }] = &dropped[..] else {
        panic!("{dropped:?}")
    };
    let length =
        ((there[0] - here[0]).powi(2) + (there[1] - here[1]).powi(2) + (there[2] - here[2]).powi(2)).sqrt();
    assert!((length - 2_500.0).abs() < 1e-6, "{dropped:?}");

    let refused = sim
        .handle(Message::Command { session_id: SESSION, command: 25, args: vec![-1.0] }, NOON + SECOND)
        .unwrap();
    assert!(
        matches!(&refused[..], [Message::Refused { session_id: SESSION, command: 25, .. }]),
        "{refused:?}"
    );
}

#[test]
fn a_can_is_put_ahead_of_the_pilot_changed_when_something_is_in_it_measured_and_taken_out_of_space_with_each_answered_to_its_pilot()
 {
    let mut sim = undocked();
    sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    let can = 9_988_400_002_948;

    let placed = sim.handle(can_placement(can), NOON + SECOND).unwrap();
    // the ball and the effect, then where it lies (after what the pilot is told)
    assert_eq!(names(&placed[..2]), ["DoDestinyUpdate", "DoDestinyUpdate"], "{placed:?}");
    assert!(
        matches!(placed[2], Message::ContainerPlaced { session_id: SESSION, container_id, .. } if container_id == can),
        "{placed:?}"
    );
    assert_eq!(placed.len(), 3);

    // a pilot that is not in space cannot jettison
    let none = sim
        .handle(
            Message::PlaceContainer(Box::new(match can_placement(can + 1) {
                Message::PlaceContainer(mut other) => {
                    other.session_id = 99;
                    *other
                }
                _ => unreachable!(),
            })),
            NOON + SECOND,
        )
        .unwrap();
    assert_eq!(
        none,
        [Message::Refused {
            session_id: 99,
            command: crate::link::kind::PLACE_CONTAINER,
            reason: "NO_SHIP_IN_SPACE".to_string()
        }]
    );

    let changed = sim
        .handle(
            Message::ChangeWreck {
                session_id: SESSION,
                wreck_id: can,
                is_empty: Some(false),
                abandoned: Some(true),
            },
            NOON + 2 * SECOND,
        )
        .unwrap();
    assert_eq!(names(&changed[..1]), ["DoDestinyUpdate"]);
    assert_eq!(
        changed.last(),
        Some(&Message::Accepted {
            session_id: SESSION,
            command: crate::link::kind::CHANGE_WRECK,
            at: NOON + 2 * SECOND
        }),
        "the answer comes after what the pilot is told"
    );
    let missing = sim
        .handle(
            Message::ChangeWreck {
                session_id: SESSION,
                wreck_id: can + 7,
                is_empty: Some(true),
                abandoned: None,
            },
            NOON + 2 * SECOND,
        )
        .unwrap();
    assert_eq!(
        missing,
        [Message::Refused {
            session_id: SESSION,
            command: crate::link::kind::CHANGE_WRECK,
            reason: "NO_SUCH_WRECK".to_string()
        }]
    );

    let measured = sim
        .handle(
            Message::Command {
                session_id: SESSION,
                command: crate::link::COMMAND_MEASURE,
                args: vec![can as f64],
            },
            NOON + SECOND,
        )
        .unwrap();
    assert!(
        matches!(&measured[..], [Message::Measured { session_id: SESSION, command: 20, distance: Some(d) }] if (*d - 214.0).abs() < 1e-3),
        "{measured:?}"
    );
    let nothing = sim
        .handle(
            Message::Command { session_id: SESSION, command: crate::link::COMMAND_MEASURE, args: vec![12.0] },
            NOON + SECOND,
        )
        .unwrap();
    assert_eq!(nothing, [Message::Measured { session_id: SESSION, command: 20, distance: None }]);

    let gone = sim.handle(Message::RemoveWreck { wreck_id: can, effect: 3 }, NOON + 3 * SECOND).unwrap();
    assert_eq!(names(&gone), ["DoDestinyUpdate"]);
    assert!(
        sim.handle(Message::RemoveWreck { wreck_id: can, effect: 3 }, NOON + 4 * SECOND).unwrap().is_empty(),
        "nothing is told twice"
    );
}

#[test]
fn maintenance_distance_measures_own_and_unpiloted_hulls() {
    let mut sim = undocked();
    let scene = sim.scenes.get_mut(&SceneKey::solar_system(SYSTEM)).unwrap();
    let own = scene.pilots[&SESSION].ship.spec.ship_id;
    let mut other = spec();
    other.ship_id += 10;
    let target = other.ship_id;
    scene.undock(SESSION + 1, other, STATION, NOON).unwrap();
    let here = eve_destiny::Vec3::new(100_000.0, 100_000.0, 100_000.0);
    scene.pilots.get_mut(&SESSION).unwrap().ship.position = here;
    scene.pilots.get_mut(&(SESSION + 1)).unwrap().ship.position =
        eve_destiny::Vec3::new(here.x + 1000.0, here.y, here.z);
    assert_eq!(scene.measure_ship(SESSION, own, NOON), Some(0.0));
    let gap = 1000.0 - 2.0 * spec().radius;
    assert_eq!(scene.measure_ship(SESSION, target, NOON), Some(gap));
    scene.leave(SESSION + 1, crate::scene::Departure::Ejected, NOON).unwrap();
    assert_eq!(scene.measure_ship(SESSION, target, NOON), Some(gap));
}

#[test]
fn tractor_settlement_groups_only_live_pulls_by_source() {
    let mut sim = undocked();
    let key = SceneKey::solar_system(SYSTEM);
    let position = sim.scenes[&key].pilots[&SESSION].ship.position;
    let first = 1_990_001_000;
    for offset in 0..64 {
        sim.handle(
            wreck_placement(SYSTEM, first + offset, [position.x + 1_000.0, position.y, position.z]),
            NOON,
        )
        .unwrap();
    }
    let scene = sim.scenes.get_mut(&key).unwrap();
    let ship = scene.pilots[&SESSION].ship.spec.ship_id;
    assert!(scene.pulls_by_source().is_empty());
    scene.tractor_pull(SESSION, first + 1, 500.0, 100.0, NOON);
    scene.tractor_pull(SESSION, first + 3, 500.0, 100.0, NOON);
    let groups = scene.pulls_by_source();
    assert_eq!(groups.len(), 1);
    assert_eq!(groups[&ship], [first + 1, first + 3]);
    let started = std::time::Instant::now();
    let mut original_matches = 0;
    for _ in 0..200 {
        for _ in 0..64 {
            original_matches += scene
                .wrecks
                .values()
                .filter(|wreck| wreck.pull.is_some_and(|pull| pull.source_ship == ship))
                .count();
        }
    }
    let original_time = started.elapsed();
    let started = std::time::Instant::now();
    let mut grouped_matches = 0;
    for _ in 0..200 {
        let pulls = scene.pulls_by_source();
        for _ in 0..64 {
            grouped_matches += pulls.get(&ship).map_or(0, Vec::len);
        }
    }
    let grouped_time = started.elapsed();
    assert_eq!(original_matches, grouped_matches);
    eprintln!(
        "tractor scans: original {original_time:?}, grouped {grouped_time:?} (64 ships, 64 wrecks, 200 runs)"
    );
    scene.tractor_release(first + 1, ship, NOON);
    assert_eq!(scene.pulls_by_source()[&ship], [first + 3]);
    scene.remove_wreck(first + 3, 0, NOON);
    assert!(scene.pulls_by_source().is_empty());
}

#[test]
fn secure_container_anchor_stops_movement_and_survives_a_fresh_scene() {
    use crate::link::ContainerAnchor;

    let mut sim = undocked();
    sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    let scene_key = SceneKey::solar_system(SYSTEM);
    let position = sim.scenes[&scene_key].pilots[&SESSION].ship.position;
    let id = 1_990_000_124;
    let Message::PlaceWreck(mut placement) =
        wreck_placement(SYSTEM, id, [position.x, position.y, position.z])
    else {
        unreachable!()
    };
    placement.group_id = 340;
    placement.kind.type_id = 3467;
    placement.kind.name = "Small Secure Container".into();
    placement.anchor = ContainerAnchor::Free;
    sim.handle(Message::PlaceWreck(placement.clone()), NOON).unwrap();
    assert!(sim.scenes[&scene_key].wreck(id).unwrap().ball().is_free_ball());

    let scene = sim.scenes.get_mut(&scene_key).unwrap();
    assert!(!scene.tractor_pull(SESSION, id, 500.0, 100.0, NOON).is_empty());
    placement.anchor = ContainerAnchor::Anchoring;
    sim.handle(Message::PlaceWreck(placement.clone()), NOON + SECOND).unwrap();
    let pending = sim.scenes[&scene_key].wreck(id).unwrap();
    assert!(pending.ball().is_free_ball());
    assert!(pending.pull.is_none());

    placement.anchor = ContainerAnchor::Anchored;
    let anchored = sim.handle(Message::PlaceWreck(placement.clone()), NOON + 2 * SECOND).unwrap();
    assert!(
        anchored
            .iter()
            .filter(|message| matches!(message, Message::Notify { name, .. } if name == "DoDestinyUpdate"))
            .flat_map(destiny_actions)
            .any(|(name, _)| name == "SetBallFree")
    );
    let scene = sim.scenes.get_mut(&scene_key).unwrap();
    assert!(!scene.wreck(id).unwrap().ball().is_free_ball());
    assert!(scene.tractor_pull(SESSION, id, 500.0, 100.0, NOON + 2 * SECOND).is_empty());
    assert!(
        scene
            .move_tractored_wreck(id, [position.x + 500.0, position.y, position.z], true, NOON + 2 * SECOND)
            .is_empty()
    );
    assert_eq!(scene.wreck(id).unwrap().position, position);

    let mut restarted = undocked();
    restarted.handle(Message::PlaceWreck(placement.clone()), NOON).unwrap();
    let restored = restarted.scenes[&scene_key].wreck(id).unwrap();
    assert!(!restored.ball().is_free_ball());
    assert!(restored.slim_entries().contains(&("isAnchored", crate::wire::int(1))));
    let arrival = restarted.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    assert!(names(&arrival).iter().any(|name| name == "DoDestinyUpdate"));

    placement.anchor = ContainerAnchor::Unanchoring;
    sim.handle(Message::PlaceWreck(placement.clone()), NOON + 3 * SECOND).unwrap();
    assert!(!sim.scenes[&scene_key].wreck(id).unwrap().ball().is_free_ball());

    placement.anchor = ContainerAnchor::Free;
    let free = sim.handle(Message::PlaceWreck(placement), NOON + 4 * SECOND).unwrap();
    assert!(
        free.iter()
            .filter(|message| matches!(message, Message::Notify { name, .. } if name == "DoDestinyUpdate"))
            .flat_map(destiny_actions)
            .any(|(name, _)| name == "SetBallFree")
    );
    assert!(sim.scenes[&scene_key].wreck(id).unwrap().ball().is_free_ball());
}

#[test]
fn secure_container_rename_updates_the_visible_slim_and_the_next_ballpark() {
    let mut sim = undocked();
    sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    let position = sim.scenes[&SceneKey::solar_system(SYSTEM)].pilots[&SESSION].ship.position;
    let id = 1_990_000_123;
    let Message::PlaceWreck(mut can) = wreck_placement(SYSTEM, id, [position.x, position.y, position.z])
    else {
        unreachable!()
    };
    can.credit.character_id = spec().character_id + 1;
    can.group_id = 340;
    can.kind.type_id = 11_488;
    can.kind.name = "Giant Secure Container".into();
    sim.handle(Message::PlaceWreck(can), NOON).unwrap();

    let label = "Mining supplies";
    let updates = sim
        .handle(
            Message::SetSlimField {
                item_id: id,
                name: "name".into(),
                value: crate::link::SlimValue::Text(label.into()),
                recipient: None,
            },
            NOON + SECOND,
        )
        .unwrap();
    assert_eq!(names(&updates), ["OnCfgDataChanged", "DoDestinyUpdate"]);
    let Message::Notify { args, .. } = &updates[0] else { unreachable!() };
    let Value::Tuple(cache) = eve_marshal::decode_exact(args).unwrap() else { panic!("no cache update") };
    assert_eq!(wire_text(&cache[0]).as_deref(), Some("evelocations"));
    let Value::List(row) = &cache[1] else { panic!("no location row") };
    assert_eq!(row.len(), 7);
    assert_eq!(wire_integer(&row[0]), Some(id));
    assert_eq!(row[1], Value::WString(label.into()));
    let changes = destiny_actions(&updates[1]);
    assert_eq!(changes.len(), 1);
    assert_eq!(changes[0].0, "OnSlimItemChange");
    let args = &changes[0].1;
    assert_eq!(wire_integer(&args[0]), Some(id));
    assert_eq!(object_field(&args[1], "name"), Some(&Value::WString(label.into())));

    let bound = sim.handle(Message::Bind { session_id: SESSION }, NOON + 2 * SECOND).unwrap();
    let state = destiny_actions(&bound[2]);
    assert_eq!(state[0].0, "SetState");
    let Some(Value::List(slims)) = object_field(&state[0].1[0], "slims") else { panic!("no slims") };
    let slim = slims.iter().find(|s| object_field(s, "itemID").and_then(wire_integer) == Some(id)).unwrap();
    assert_eq!(object_field(slim, "name"), Some(&Value::WString(label.into())));
}

#[test]
fn scoop_measure_finds_an_unanchored_control_tower_by_its_live_surface() {
    let mut sim = undocked();
    sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    let ship = &sim.scenes[&SceneKey::solar_system(SYSTEM)].pilots[&SESSION].ship;
    let at = ship.position;
    let tower = crate::link::DisruptorPlacement {
        deployable_id: 1_990_000_100,
        solar_system_id: SYSTEM,
        name: "Control Tower".into(),
        type_id: 12_235,
        group_id: 365,
        position: [at.x + ship.spec.radius + 3_394.0, at.y, at.z],
        radius: 3_394.0,
        range: 0.0,
        active: false,
        owner_id: i64::from(ship.spec.corporation_id),
        corporation_id: ship.spec.corporation_id,
        alliance_id: 0,
        ship_id: ship.spec.ship_id,
    };
    let command = crate::link::COMMAND_MEASURE;
    let args = vec![tower.deployable_id as f64];
    sim.handle(Message::PlaceControlTower(Box::new(tower)), NOON).unwrap();
    let measured = sim.handle(Message::Command { session_id: SESSION, command, args }, NOON).unwrap();
    assert_eq!(measured, [Message::Measured { session_id: SESSION, command, distance: Some(0.0) }]);
}

#[test]
fn measure_reports_distance_between_the_ship_and_wreck_surfaces() {
    let mut sim = undocked();
    sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();

    let ship_radius = 6_000.0;
    let ship_position = {
        let pilot =
            sim.scenes.get_mut(&SceneKey::solar_system(SYSTEM)).unwrap().pilots.get_mut(&SESSION).unwrap();
        pilot.ship.spec.radius = ship_radius;
        pilot.ship.position
    };
    let wreck_id = 9_988_400_002_949;
    let wreck_radius = 47.0;
    let hull_distance = 2_000.0;
    let wreck_position =
        [ship_position.x + ship_radius + wreck_radius + hull_distance, ship_position.y, ship_position.z];
    sim.handle(wreck_placement(SYSTEM, wreck_id, wreck_position), NOON).unwrap();

    let measured = sim
        .handle(
            Message::Command {
                session_id: SESSION,
                command: crate::link::COMMAND_MEASURE,
                args: vec![wreck_id as f64],
            },
            NOON,
        )
        .unwrap();

    assert_eq!(
        measured,
        [Message::Measured { session_id: SESSION, command: 20, distance: Some(hull_distance) }]
    );
}

#[test]
fn a_ship_is_healed_and_asked_what_it_has_taken_by_commands_18_and_19() {
    let mut sim = undocked();
    let asked =
        sim.handle(Message::Command { session_id: SESSION, command: 19, args: vec![] }, NOON).unwrap();
    assert_eq!(asked, [Message::Condition { session_id: SESSION, command: 19, condition: Condition::FULL }]);
    let healed =
        sim.handle(Message::Command { session_id: SESSION, command: 18, args: vec![] }, NOON).unwrap();
    assert_eq!(
        healed.last(),
        Some(&Message::Accepted { session_id: SESSION, command: 18, at: NOON }),
        "the answer comes after what the pilot is told"
    );
    for command in [18, 19] {
        let none = sim.handle(Message::Command { session_id: 99, command, args: vec![] }, NOON).unwrap();
        assert_eq!(
            none,
            [Message::Refused { session_id: 99, command, reason: "NO_SHIP_IN_SPACE".to_string() }]
        );
    }
}

#[test]
fn an_effect_is_started_by_a_message_and_stopped_by_the_command_and_each_is_answered_under_its_code() {
    let mut sim = undocked();
    let started = sim
        .handle(
            Message::Activate { session_id: SESSION, effect: Box::new(afterburner(77)) },
            NOON + 40 * SECOND,
        )
        .unwrap();
    assert!(
        started.contains(&Message::Accepted { session_id: SESSION, command: 17, at: NOON + 40 * SECOND }),
        "{started:?}"
    );
    let again = sim
        .handle(
            Message::Activate { session_id: SESSION, effect: Box::new(afterburner(77)) },
            NOON + 41 * SECOND,
        )
        .unwrap();
    assert_eq!(
        again,
        [Message::Refused { session_id: SESSION, command: 17, reason: "ALREADY_ACTIVE".to_string() }]
    );
    let stopped = sim
        .handle(Message::Command { session_id: SESSION, command: 16, args: vec![77.0] }, NOON + 42 * SECOND)
        .unwrap();
    assert_eq!(stopped, [Message::Accepted { session_id: SESSION, command: 16, at: NOON + 42 * SECOND }]);
    let unknown = sim
        .handle(Message::Command { session_id: SESSION, command: 16, args: vec![77.0] }, NOON + 43 * SECOND)
        .unwrap();
    assert_eq!(
        unknown,
        [Message::Accepted { session_id: SESSION, command: 16, at: NOON + 43 * SECOND }],
        "the effect is still running until its cycle ends"
    );
    let after = sim
        .handle(Message::Command { session_id: SESSION, command: 16, args: vec![99.0] }, NOON + 43 * SECOND)
        .unwrap();
    assert_eq!(
        after,
        [Message::Refused { session_id: SESSION, command: 16, reason: "NOT_ACTIVE".to_string() }]
    );
    // a command that is not one is refused, and so is one for a ship that is not there
    let bad = sim.handle(Message::Command { session_id: SESSION, command: 16, args: vec![] }, NOON).unwrap();
    assert_eq!(
        bad,
        [Message::Refused { session_id: SESSION, command: 16, reason: "UNKNOWN_COMMAND".to_string() }]
    );
    let gone = sim.handle(Message::Command { session_id: 555, command: 16, args: vec![77.0] }, NOON).unwrap();
    assert_eq!(
        gone,
        [Message::Refused { session_id: 555, command: 16, reason: "NO_SHIP_IN_SPACE".to_string() }]
    );
    let none =
        sim.handle(Message::Activate { session_id: 555, effect: Box::new(afterburner(77)) }, NOON).unwrap();
    assert_eq!(
        none,
        [Message::Refused { session_id: 555, command: 17, reason: "NO_SHIP_IN_SPACE".to_string() }]
    );
}

#[test]
fn activating_a_weapon_bank_master_starts_every_member_on_the_same_cycle() {
    let mut sim = undocked();
    let scene = SceneKey::solar_system(SYSTEM);
    sim.scenes.get_mut(&scene).unwrap().pilots.get_mut(&SESSION).unwrap().ship.spec.modules = vec![
        crate::ship::ModuleSpec { item_id: 77, type_id: 21_857, flag: 19, bank_master_id: 77 },
        crate::ship::ModuleSpec { item_id: 78, type_id: 21_857, flag: 20, bank_master_id: 77 },
    ];

    let started = sim
        .handle(Message::Activate { session_id: SESSION, effect: Box::new(afterburner(77)) }, NOON + SECOND)
        .unwrap();
    let effects = started
        .iter()
        .filter(|message| {
            matches!(
                message, Message::Notify { name, .. } if name == "OnGodmaShipEffect"
            )
        })
        .count();
    assert_eq!(effects, 2, "both bank members start together: {started:?}");
    let stop = Message::Command { session_id: SESSION, command: 16, args: vec![77.0] };
    let stopped = sim.handle(stop, NOON + 2 * SECOND).unwrap();
    for (command, reply) in [(17, started), (16, stopped)] {
        let answers = reply
            .iter()
            .filter(|m| matches!(m, Message::Accepted { command: code, .. } if *code == command))
            .count();
        assert_eq!(answers, 1, "the host has one waiter per bank order");
    }
}

#[test]
fn an_offline_message_stops_a_running_module_immediately_and_idempotently() {
    let mut sim = undocked();
    sim.handle(
        Message::Activate { session_id: SESSION, effect: Box::new(afterburner(77)) },
        NOON + 40 * SECOND,
    )
    .unwrap();
    let stopped = sim
        .handle(Message::ModuleOffline { session_id: SESSION, module_id: 77 }, NOON + 41 * SECOND)
        .unwrap();
    assert!(!stopped.is_empty(), "the running effect is ended immediately");
    let repeated = sim
        .handle(Message::ModuleOffline { session_id: SESSION, module_id: 77 }, NOON + 42 * SECOND)
        .unwrap();
    assert!(repeated.is_empty(), "repeating offline after it stopped is idempotent");
}

fn names(messages: &[Message]) -> Vec<String> {
    messages
        .iter()
        .map(|m| match m {
            Message::Notify { name, .. } => name.clone(),
            other => format!("{other:?}"),
        })
        .collect()
}

fn destiny_actions(message: &Message) -> Vec<(String, Vec<Value>)> {
    stamped_destiny_actions(message).into_iter().map(|(_, name, args)| (name, args)).collect()
}

fn stamped_destiny_actions(message: &Message) -> Vec<(i64, String, Vec<Value>)> {
    let Message::Notify { name, args, .. } = message else { panic!("expected a notification: {message:?}") };
    assert_eq!(name, "DoDestinyUpdate");
    let Value::Tuple(arguments) = eve_marshal::decode_exact(args).unwrap() else {
        panic!("DoDestinyUpdate arguments must be a tuple")
    };
    let Some(Value::List(actions)) = arguments.first() else { panic!("DoDestinyUpdate must carry actions") };
    actions
        .iter()
        .map(|action| {
            let Value::Tuple(action) = action else { panic!("Destiny action must be a tuple: {action:?}") };
            let Value::Tuple(call) = &action[1] else {
                panic!("Destiny action call must be a tuple: {action:?}")
            };
            let name =
                wire_text(&call[0]).unwrap_or_else(|| panic!("Destiny action name must be text: {call:?}"));
            let Value::Tuple(args) = &call[1] else {
                panic!("Destiny action arguments must be a tuple: {call:?}")
            };
            (wire_integer(&action[0]).expect("Destiny stamp"), name, args.clone())
        })
        .collect()
}

fn object_field<'a>(value: &'a Value, key: &str) -> Option<&'a Value> {
    match value {
        Value::Object { args, .. } => object_field(args, key),
        Value::Dict(fields) => fields.iter().find_map(|(name, value)| match name {
            Value::Str(name) if name.as_ref() == key => Some(value),
            Value::Bytes(name) if name.as_ref() == key.as_bytes() => Some(value),
            _ => None,
        }),
        _ => None,
    }
}

fn wire_text(value: &Value) -> Option<String> {
    match value {
        Value::Str(value) => Some(value.to_string()),
        Value::Bytes(value) => Some(String::from_utf8_lossy(value).into_owned()),
        _ => None,
    }
}

fn wire_integer(value: &Value) -> Option<i64> {
    match value {
        Value::Int(value) | Value::Long(value) => Some(*value),
        _ => None,
    }
}

#[test]
fn hello_is_answered_with_the_version_and_the_poll_rate() {
    let reply = sim().handle(Message::Hello { version: PROTOCOL_VERSION }, NOON).unwrap();
    assert_eq!(reply, [Message::HelloAck { version: PROTOCOL_VERSION, poll_hz: POLL_HZ }]);
}

#[test]
fn active_criminal_flag_is_routed_to_the_session_scene() {
    let mut sim = undocked();
    let ship = &sim.scenes[&SceneKey::solar_system(SYSTEM)].pilots[&SESSION].ship.spec;
    let expected = (ship.owner_id, ship.ship_id);

    sim.handle(
        Message::CrimewatchFlagActive {
            session_id: SESSION,
            is_criminal: true,
            expires_at_unix_ms: i64::MAX,
        },
        NOON,
    )
    .unwrap();

    let scene = &sim.scenes[&SceneKey::solar_system(SYSTEM)];
    assert_eq!(scene.pending_criminal_flag_activations, vec![expected]);
    assert_eq!(scene.pilots[&SESSION].crimewatch_flag_expires_at, Some(i64::MAX));
    assert!(scene.pilots[&SESSION].crimewatch_flag_is_criminal);
}

#[test]
fn an_undock_puts_the_ship_in_space_and_binding_sends_it_the_scene_as_marshalled_notifications() {
    let mut sim = undocked();
    assert_eq!(sim.ships(), 1);
    let out = sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    let (acknowledgement, notifications) =
        out.split_last().expect("ballpark bind returns its acknowledgement after the scene");
    assert_eq!(names(notifications), ["OnSetTimeDilation", "DoSimClockRebase", "DoDestinyUpdate"]);
    let destiny_update = notifications
        .iter()
        .find(|message| matches!(message, Message::Notify { name, .. } if name == "DoDestinyUpdate"))
        .expect("the bound scene has one Destiny update");
    let actions = destiny_actions(destiny_update);
    assert_eq!(actions.iter().map(|(name, _)| name.as_str()).collect::<Vec<_>>(), ["SetState"]);
    let set_state = actions[0].1.first().expect("SetState carries its full-state KeyVal");
    assert_eq!(wire_integer(object_field(set_state, "ego").expect("SetState ego")), Some(spec().ship_id));
    let state_buffer = match object_field(set_state, "state") {
        Some(Value::Buffer(bytes)) => bytes,
        other => panic!("SetState must carry its ball buffer: {other:?}"),
    };
    assert!(state_buffer.windows(8).any(|window| window == spec().ship_id.to_le_bytes()));
    assert!(matches!(
        acknowledgement,
        Message::Accepted { session_id: SESSION, command: crate::link::COMMAND_BIND_BALLPARK, at: NOON }
    ));
    let Message::Notify { id_type, args, session_id, .. } = &out[0] else { panic!() };
    assert_eq!((id_type.as_str(), *session_id), ("clientID", SESSION));
    // the arguments are a marshalled tuple
    let decoded = eve_marshal::decode_exact(args).unwrap();
    assert_eq!(decoded, Value::Tuple(vec![Value::Int(1), Value::Int(1), Value::Int(100_000_000)]));
}

#[test]
fn rejected_public_scene_entries_do_not_leave_empty_scenes_behind() {
    let mut sim = sim();
    let missing_pose = sim
        .handle(
            Message::Enter(Box::new(Enter {
                session_id: 9,
                scene: SceneKey::solar_system(SYSTEM),
                how: How::InSpace,
                station_id: 0,
                ship: spec(),
                position: None,
                direction: None,
            })),
            NOON,
        )
        .unwrap();
    assert!(matches!(
        missing_pose.as_slice(),
        [Message::EnterReply { outcome: Err(reason), .. }] if reason == "SPACE_STATE_REQUIRED"
    ));
    assert!(sim.scenes.is_empty());
    assert_eq!(sim.ships(), 0);

    let bad_pose = sim
        .handle(
            Message::Enter(Box::new(Enter {
                session_id: 10,
                scene: SceneKey::solar_system(SYSTEM),
                how: How::InSpace,
                station_id: 0,
                ship: spec(),
                position: Some([f64::NAN, 0.0, 0.0]),
                direction: Some([0.0, 0.0, 1.0]),
            })),
            NOON,
        )
        .unwrap();
    assert!(matches!(
        bad_pose.as_slice(),
        [Message::EnterReply { outcome: Err(reason), .. }] if reason == "BAD_SPACE_STATE"
    ));
    assert!(sim.scenes.is_empty());
    assert_eq!(sim.ships(), 0);
}

#[test]
fn an_undock_rejects_bad_locations_and_in_space_login_restores_the_saved_pose() {
    let mut sim = sim();
    let reason = |message: Vec<Message>| match &message[0] {
        Message::EnterReply { outcome: Err(reason), .. } => reason.clone(),
        other => panic!("{other:?}"),
    };
    assert!(reason(sim.handle(enter(SESSION, STATION, 42), NOON).unwrap()).starts_with("UNKNOWN_SYSTEM"));
    assert!(reason(sim.handle(enter(SESSION, 42, SYSTEM), NOON).unwrap()).starts_with("UNKNOWN_STATION"));
    assert_eq!((sim.ships(), sim.scenes.len()), (0, 0));
    sim.handle(enter(SESSION, STATION, SYSTEM), NOON).unwrap();
    assert!(
        reason(sim.handle(enter(SESSION, STATION, SYSTEM), NOON).unwrap()).starts_with("ALREADY_IN_SPACE")
    );

    let ship = spec();
    let ship_id = ship.ship_id;
    let position = [100.0, 200.0, 300.0];
    let messages = sim
        .handle(
            Message::Enter(Box::new(Enter {
                session_id: 9,
                scene: SceneKey::solar_system(SYSTEM),
                how: How::InSpace,
                station_id: 0,
                ship,
                position: Some(position),
                direction: Some([0.0, 0.0, 1.0]),
            })),
            NOON,
        )
        .unwrap();
    assert!(matches!(messages.first(), Some(Message::EnterReply { session_id: 9, outcome: Ok(()) })));
    let restored = sim.scenes.get_mut(&SceneKey::solar_system(SYSTEM)).unwrap().ship(9, NOON).unwrap();
    assert_eq!(restored.spec.ship_id, ship_id);
    assert_eq!(restored.position, Vec3::new(position[0], position[1], position[2]));

    let bound = sim.handle(Message::Bind { session_id: 9 }, NOON + 1).unwrap();
    assert_eq!(
        bound
            .iter()
            .filter_map(|message| match message {
                Message::Notify { name, .. } => Some(name.as_str()),
                _ => None,
            })
            .collect::<Vec<_>>(),
        ["OnSetTimeDilation", "DoSimClockRebase", "DoDestinyUpdate"],
        "the bind carries clock sync, full ego-ball state and ship numbers in one update"
    );
    let destiny_update = bound
        .iter()
        .find(|message| matches!(message, Message::Notify { name, .. } if name == "DoDestinyUpdate"))
        .expect("in-space login has one Destiny update");
    assert_eq!(
        destiny_actions(destiny_update).iter().map(|(name, _)| name.as_str()).collect::<Vec<_>>(),
        ["SetState", "SetBallAgility", "SetBallMass", "SetMaxSpeed"]
    );
    assert!(matches!(
        bound.last(),
        Some(Message::Accepted { session_id: 9, command: crate::link::COMMAND_BIND_BALLPARK, .. })
    ));
}

#[test]
fn audit_movement_bookmark_approach_prefers_live_items_and_moves_to_saved_points() {
    let mut simulation = undocked();
    let scene = simulation.scenes.get_mut(&SceneKey::solar_system(SYSTEM)).unwrap();
    scene.bind(SESSION, NOON);
    let ship = &mut scene.pilots.get_mut(&SESSION).unwrap().ship;
    ship.velocity = Vec3::ZERO;
    let start = ship.position;
    let point = Vec3::new(start.x + 1_000.0, start.y + 300.0, start.z);
    let send = |simulation: &mut Sim, args| {
        simulation
            .handle(
                Message::Command {
                    session_id: SESSION,
                    command: crate::link::COMMAND_APPROACH_BOOKMARK,
                    args,
                },
                NOON,
            )
            .unwrap()
    };
    let has_action = |out: &[Message], wanted: &str| {
        out.iter()
            .filter(|message| matches!(message, Message::Notify { name, .. } if name == "DoDestinyUpdate"))
            .flat_map(destiny_actions)
            .any(|(name, _)| name == wanted)
    };
    let scene_key = SceneKey::solar_system(SYSTEM);
    let live = send(&mut simulation, vec![STATION as f64, point.x, point.y, point.z]);
    assert!(has_action(&live, "FollowBall"), "{live:?}");
    assert_eq!(
        simulation.scenes[&scene_key].pilots[&SESSION].ship.course,
        crate::ship::Course::Follow { target: STATION, range: 0.0 }
    );
    let unknown = STATION + 990;
    let missing = send(&mut simulation, vec![unknown as f64]);
    assert!(
        missing
            .iter()
            .any(|message| matches!(message, Message::Refused { reason, .. } if reason == "UNKNOWN_TARGET"))
    );
    for args in [vec![point.x, point.y, point.z], vec![unknown as f64, point.x, point.y, point.z]] {
        // Reset the course so both wire shapes have to emit a fresh order.
        simulation.scenes.get_mut(&scene_key).unwrap().pilots.get_mut(&SESSION).unwrap().ship.course =
            crate::ship::Course::Stop;
        let out = send(&mut simulation, args);
        assert!(has_action(&out, "GotoPoint"), "{out:?}");
    }
    let pilot = simulation.scenes.get_mut(&scene_key).unwrap().ship(SESSION, NOON + 60 * SECOND).unwrap();
    // From rest, 60 one-second steps toward a point sqrt(1000^2 + 300^2) m away.
    let distance = (pilot.position.x - point.x).hypot(pilot.position.y - point.y);
    assert!((distance - 70.31269).abs() < 0.001);
    assert!((pilot.velocity.x.hypot(pilot.velocity.y).hypot(pilot.velocity.z) - 1.01573).abs() < 0.001);
}

#[test]
fn commands_are_read_from_their_codes_and_arguments() {
    assert_eq!(command_of(1, &[0.5]), Some(Command::SetSpeedFraction(0.5)));
    assert_eq!(command_of(2, &[1.0, 0.0, 0.0]), Some(Command::GotoDirection(Vec3::new(1.0, 0.0, 0.0))));
    assert_eq!(command_of(3, &[]), Some(Command::Stop));
    assert_eq!(command_of(4, &[60_015_249.0]), Some(Command::Dock { station_id: 60_015_249 }));
    assert_eq!(
        command_of(9, &[50_016_630.0, 50_016_839.0]),
        Some(Command::Jump { gate_id: 50_016_630, destination_gate: 50_016_839 })
    );
    assert_eq!(
        command_of(9, &[50_016_630.0]),
        Some(Command::Jump { gate_id: 50_016_630, destination_gate: 0 }),
        "the gate alone is enough"
    );
    assert_eq!(
        command_of(35, &[90_000_101.0, 30_000_001.0, 90_000_102.0]),
        Some(Command::StructureJump {
            structure_id: 90_000_101,
            destination_system: 30_000_001,
            destination_structure_id: 90_000_102,
        })
    );
    assert_eq!(
        command_of(crate::scene::DOCKING_DECISION_COMMAND, &[STATION as f64, 1.0]),
        Some(Command::DockingDecision { station_id: STATION, allowed: true })
    );
    assert_eq!(
        command_of(crate::scene::DOCKING_DECISION_COMMAND, &[STATION as f64, 0.0]),
        Some(Command::DockingDecision { station_id: STATION, allowed: false })
    );
    for (code, args) in [
        (1, vec![]),
        (1, vec![1.0, 2.0]),
        (2, vec![1.0]),
        (3, vec![1.0]),
        (4, vec![1.5]),
        (4, vec![f64::NAN]),
        (4, vec![1e300]),
        (9, vec![]),
        (9, vec![1.5]),
        (9, vec![50_016_630.0, f64::NAN]),
        (9, vec![1.0, 2.0, 3.0]),
        (35, vec![]),
        (35, vec![90_000_101.0, 30_000_001.5, 90_000_102.0]),
        (35, vec![90_000_101.0, 2_147_483_648.0, 90_000_102.0]),
        (35, vec![90_000_101.0, 30_000_001.0, f64::NAN]),
        (crate::scene::DOCKING_DECISION_COMMAND, vec![STATION as f64]),
        (crate::scene::DOCKING_DECISION_COMMAND, vec![STATION as f64, 0.5]),
        (crate::scene::DOCKING_DECISION_COMMAND, vec![1.5, 1.0]),
        (10, vec![]),
    ] {
        assert_eq!(command_of(code, &args), None, "{code} {args:?}");
    }
}

/// A speed fraction or a direction that is not finite is no command, as the other motion codes refuse it.
#[test]
fn a_speed_fraction_or_a_direction_that_is_not_finite_is_no_command() {
    assert_eq!(command_of(1, &[f64::NAN]), None);
    assert_eq!(command_of(1, &[f64::INFINITY]), None);
    assert_eq!(command_of(2, &[f64::NAN, 0.0, 0.0]), None);
    assert_eq!(command_of(2, &[1.0, f64::INFINITY, 0.0]), None);
    assert_eq!(command_of(2, &[1.0, 0.0, f64::NEG_INFINITY]), None);
}

#[test]
fn a_command_the_scene_cannot_take_is_refused_with_the_reason() {
    let mut sim = undocked();
    let refused = |message: Message| match message {
        Message::Refused { command, reason, .. } => (command, reason),
        other => panic!("{other:?}"),
    };
    let out = sim.handle(Message::Command { session_id: SESSION, command: 10, args: vec![] }, NOON).unwrap();
    assert_eq!(refused(out[0].clone()), (10, "UNKNOWN_COMMAND".to_string()));
    let out = sim.handle(Message::Command { session_id: 99, command: 3, args: vec![] }, NOON).unwrap();
    assert_eq!(refused(out[0].clone()), (3, "NO_SHIP_IN_SPACE".to_string()));
    let out =
        sim.handle(Message::Command { session_id: SESSION, command: 4, args: vec![42.0] }, NOON).unwrap();
    assert_eq!(refused(out[0].clone()), (4, "STATION_NOT_FOUND".to_string()));
}

#[test]
fn tournament_cutoff_without_pending_work_returns_ready_at_exact_deadline() {
    let mut sim = undocked();
    let identity = crate::link::CutoffIdentity {
        request_id: 91,
        scene: SceneKey::solar_system(SYSTEM),
        match_id: 92,
        generation: 1,
        start: NOON + SECOND,
        deadline: NOON + 4 * SECOND,
    };
    let registration = sim
        .handle(
            Message::RegisterTournamentCutoff {
                identity: identity.clone(),
                roster: vec![(spec().character_id, spec().ship_id)],
            },
            NOON,
        )
        .unwrap();
    assert!(matches!(&registration[..], [Message::RegisterTournamentCutoffReply { status: 0, .. }]));
    sim.poll(identity.deadline);
    let snapshot = sim
        .handle(Message::ReadTournamentCutoff { identity: identity.clone() }, NOON + 4 * SECOND + 1)
        .unwrap();
    assert!(
        matches!(&snapshot[..], [Message::ReadTournamentCutoffReply { status: 1, evidence, .. }] if evidence == &vec![(spec().character_id, spec().ship_id, 0)])
    );
    let scene = sim.scenes.get_mut(&identity.scene).unwrap();
    let (_, hit) = scene.damage(spec().ship_id, [1.0e12, 0.0, 0.0, 0.0], NOON + 5 * SECOND);
    assert!(hit.unwrap().destroyed);
    let destroyed = scene.destroy(SESSION, None, NOON + 5 * SECOND);
    sim.forget_the_destroyed(&destroyed);
    let replay = sim.handle(Message::ReadTournamentCutoff { identity }, NOON + 5 * SECOND + 1).unwrap();
    assert_eq!(replay, snapshot, "a later destruction cannot change a frozen result");
}

#[test]
fn tournament_cutoff_preserves_explicit_ship_destruction_as_ready_evidence() {
    let mut sim = undocked();
    let identity = crate::link::CutoffIdentity {
        request_id: 93,
        scene: SceneKey::solar_system(SYSTEM),
        match_id: 94,
        generation: 1,
        start: NOON + SECOND,
        deadline: NOON + 4 * SECOND,
    };
    let registration = sim
        .handle(
            Message::RegisterTournamentCutoff {
                identity: identity.clone(),
                roster: vec![(spec().character_id, spec().ship_id)],
            },
            NOON,
        )
        .unwrap();
    assert!(matches!(&registration[..], [Message::RegisterTournamentCutoffReply { status: 0, .. }]));
    let scene = sim.scenes.get_mut(&identity.scene).unwrap();
    let (_, hit) = scene.damage(spec().ship_id, [1.0e12, 0.0, 0.0, 0.0], NOON + 2 * SECOND);
    assert!(hit.unwrap().destroyed);
    let destroyed = scene.destroy(SESSION, None, NOON + 2 * SECOND);
    assert!(destroyed.iter().any(|out| matches!(out, Out::Destroyed { session: SESSION, .. })));
    sim.forget_the_destroyed(&destroyed);
    sim.poll(identity.deadline);
    let snapshot = sim.handle(Message::ReadTournamentCutoff { identity }, NOON + 4 * SECOND + 1).unwrap();
    assert!(
        matches!(&snapshot[..], [Message::ReadTournamentCutoffReply { status: 1, evidence, .. }] if evidence == &vec![(spec().character_id, spec().ship_id, 1)])
    );
}

#[test]
#[ignore = "timed wall-clock workload"]
fn forward_wall_observations_profile() {
    use std::hint::black_box;
    use std::time::Instant;

    let mut sim = sim();
    let world = system();
    for instance in 1..=1_000 {
        let key = SceneKey { instance_id: instance, ..SceneKey::solar_system(SYSTEM) };
        sim.scenes.insert(key, Scene::new(Arc::clone(&world)));
    }
    let start = Instant::now();
    for now in NOON..NOON + 1_000 {
        sim.last_wall = sim.last_wall.max(now);
        let effective =
            if sim.scenes.values().any(|s| s.tournament_has_tracking() || s.tournament_has_metrics()) {
                sim.last_wall
            } else {
                now
            };
        assert_eq!(black_box(effective), now);
    }
    let old = start.elapsed();
    sim.last_wall = i64::MIN;
    let start = Instant::now();
    for now in NOON..NOON + 1_000 {
        assert_eq!(black_box(sim.observe_wall(black_box(now), false)), now);
    }
    eprintln!("1,000 wall observations across 1,000 untracked scenes: {old:?} -> {:?}", start.elapsed());
}

#[test]
fn tournament_tracker_clamps_regressed_wall_input_without_changing_untracked_scenes() {
    use crate::scene::tournament::{TournamentCutoff, TournamentPilot};
    let mut sim = undocked();
    let key = SceneKey::solar_system(SYSTEM);
    let pilot = TournamentPilot { character_id: spec().character_id, ship_id: spec().ship_id };
    assert_eq!(
        sim.scenes.get_mut(&key).unwrap().tournament_register(
            902,
            1,
            NOON + SECOND,
            NOON + 10 * SECOND,
            NOON,
            vec![pilot]
        ),
        Ok(TournamentCutoff::Pending)
    );
    let command = || Message::Command { session_id: SESSION, command: 1, args: vec![1.0] };
    sim.handle(command(), NOON + 3 * SECOND).unwrap();
    let regressed = sim.handle(command(), NOON + 2 * SECOND).unwrap();
    assert!(regressed.iter().any(
        |m| matches!(m, Message::Accepted { session_id: SESSION, command: 1, at } if *at == NOON + 3 * SECOND)
    ));
    sim.handle(
        Message::Command { session_id: SESSION, command: 2, args: vec![1.0, 0.0, 0.0] },
        NOON + 3 * SECOND,
    )
    .unwrap();
    let before = sim.scenes[&key].pilots[&SESSION].ship.position.x;
    sim.poll(NOON + 4 * SECOND);
    let advanced = sim.scenes[&key].pilots[&SESSION].ship.position.x;
    assert!(advanced > before, "normal forward poll must advance the ship");
    sim.poll(NOON + 2 * SECOND);
    assert_eq!(
        sim.scenes[&key].pilots[&SESSION].ship.position.x, advanced,
        "regressed wall poll must not rewind the ship"
    );
    let mut ordinary = undocked();
    ordinary.handle(command(), NOON + 3 * SECOND).unwrap();
    assert_eq!(ordinary.observe_wall(NOON + 2 * SECOND, true), NOON + 3 * SECOND);
    let old = ordinary.handle(command(), NOON + 2 * SECOND).unwrap();
    assert!(old.iter().any(
        |m| matches!(m, Message::Accepted { session_id: SESSION, command: 1, at } if *at == NOON + 2 * SECOND)
    ));
}

#[test]
fn tournament_metrics_dispatch_round_trips_live_sample_and_release() {
    use crate::link::MetricsIdentity;
    let mut sim = undocked();
    let key = SceneKey::solar_system(SYSTEM);
    let id = MetricsIdentity {
        request_id: 33,
        scene: key,
        match_id: 91,
        generation: 2,
        start: NOON + SECOND,
        roster: vec![(spec().character_id, spec().ship_id, 0)],
    };
    let registered = sim.handle(Message::RegisterTournamentMetrics { identity: id.clone() }, NOON).unwrap();
    assert!(
        registered.iter().any(|m| matches!(m, Message::RegisterTournamentMetricsReply { status: 0, .. }))
    );
    sim.scenes.get_mut(&key).unwrap().damage_ship(
        SESSION,
        1,
        (SESSION, spec().ship_id),
        [0.0, 20.0, 0.0, 0.0],
        NOON + SECOND,
    );
    let reply = sim.handle(Message::ReadTournamentMetrics { identity: id.clone() }, NOON + SECOND).unwrap();
    let sample = reply
        .iter()
        .find_map(|m| {
            if let Message::ReadTournamentMetricsReply { identity, status: 0, sample: Some(s), .. } = m {
                assert_eq!(identity, &id);
                Some(s)
            } else {
                None
            }
        })
        .expect("available live sample");
    assert!((sample.applied.unwrap()[0] - 16.0).abs() < 1e-6);
    assert_eq!(sample.pilots.len(), 1);
    let pilot = sim.scenes.get_mut(&key).unwrap().pilots.get_mut(&SESSION).unwrap();
    let module = pilot.ship.spec.modules[0].clone();
    pilot.ship.spec.modules = (0..257)
        .map(|i| {
            let mut m = module.clone();
            m.item_id += i;
            m
        })
        .collect();
    let oversized =
        sim.handle(Message::ReadTournamentMetrics { identity: id.clone() }, NOON + SECOND + 1).unwrap();
    assert!(
        oversized
            .iter()
            .any(|m| matches!(m, Message::ReadTournamentMetricsReply { status: 1, sample: None, .. }))
    );
    let released =
        sim.handle(Message::ReleaseTournamentMetrics { identity: id.clone() }, NOON + 2 * SECOND).unwrap();
    assert!(released.iter().any(|m| matches!(m, Message::ReleaseTournamentMetricsReply { status: 0, .. })));
    let old = sim.handle(Message::RegisterTournamentMetrics { identity: id }, NOON + 3 * SECOND).unwrap();
    assert!(old.iter().any(|m| matches!(m, Message::RegisterTournamentMetricsReply { status: 2, .. })));
}

#[test]
fn tournament_metrics_late_observer_reuses_only_matching_proven_death() {
    use crate::link::MetricsIdentity;
    use crate::scene::tournament::{TournamentCutoff, TournamentPilot};
    let mut sim = undocked();
    let key = SceneKey::solar_system(SYSTEM);
    let a = spec();
    let mut b = spec();
    b.ship_id += 100;
    b.character_id += 100;
    sim.scenes
        .get_mut(&key)
        .unwrap()
        .enter_in_space(SESSION + 1, b.clone(), [2000.0, 0.0, 0.0], [1.0, 0.0, 0.0], NOON)
        .unwrap();
    let roster = vec![
        TournamentPilot { character_id: a.character_id, ship_id: a.ship_id },
        TournamentPilot { character_id: b.character_id, ship_id: b.ship_id },
    ];
    assert_eq!(
        sim.scenes.get_mut(&key).unwrap().tournament_register(
            93,
            1,
            NOON + SECOND,
            NOON + 30 * SECOND,
            NOON,
            roster
        ),
        Ok(TournamentCutoff::Pending)
    );
    sim.scenes.get_mut(&key).unwrap().damage_ship(
        SESSION,
        1,
        (SESSION + 1, b.ship_id),
        [0.0, 100000.0, 0.0, 0.0],
        NOON + 2 * SECOND,
    );
    let id = MetricsIdentity {
        request_id: 45,
        scene: key,
        match_id: 93,
        generation: 2,
        start: NOON + SECOND,
        roster: vec![(a.character_id, a.ship_id, 0), (b.character_id, b.ship_id, 1)],
    };
    let bad = MetricsIdentity { match_id: 94, ..id.clone() };
    assert!(
        sim.handle(Message::RegisterTournamentMetrics { identity: bad }, NOON + 3 * SECOND)
            .unwrap()
            .iter()
            .any(|m| matches!(m, Message::RegisterTournamentMetricsReply { status: 2, .. }))
    );
    assert!(
        sim.handle(Message::RegisterTournamentMetrics { identity: id.clone() }, NOON + 3 * SECOND)
            .unwrap()
            .iter()
            .any(|m| matches!(m, Message::RegisterTournamentMetricsReply { status: 0, .. }))
    );
    let early =
        sim.handle(Message::ReadTournamentMetrics { identity: id.clone() }, NOON + 3 * SECOND).unwrap();
    assert!(early.iter().any(|m|matches!(m,Message::ReadTournamentMetricsReply {status:0,sample:Some(s),..} if s.applied.is_none() && s.pilots[1].state==1)));
    let ready = sim.handle(Message::ReadTournamentMetrics { identity: id }, NOON + 4 * SECOND).unwrap();
    assert!(ready.iter().any(|m|matches!(m,Message::ReadTournamentMetricsReply {status:0,sample:Some(s),..} if s.applied==Some([0.0,0.0]) && s.pilots[1].state==1)));
}

#[test]
fn tournament_metrics_dispatch_reports_proven_death_and_surviving_damage() {
    use crate::link::MetricsIdentity;
    let mut sim = undocked();
    let key = SceneKey::solar_system(SYSTEM);
    let a = spec();
    let mut b = spec();
    b.ship_id += 100;
    b.character_id += 100;
    sim.scenes
        .get_mut(&key)
        .unwrap()
        .enter_in_space(SESSION + 1, b.clone(), [2000.0, 0.0, 0.0], [1.0, 0.0, 0.0], NOON)
        .unwrap();
    let id = MetricsIdentity {
        request_id: 44,
        scene: key,
        match_id: 92,
        generation: 1,
        start: NOON + SECOND,
        roster: vec![(a.character_id, a.ship_id, 0), (b.character_id, b.ship_id, 1)],
    };
    assert!(
        sim.handle(Message::RegisterTournamentMetrics { identity: id.clone() }, NOON)
            .unwrap()
            .iter()
            .any(|m| matches!(m, Message::RegisterTournamentMetricsReply { status: 0, .. }))
    );
    sim.scenes.get_mut(&key).unwrap().damage_ship(
        SESSION,
        1,
        (SESSION + 1, b.ship_id),
        [0.0, 100000.0, 0.0, 0.0],
        NOON + SECOND,
    );
    let reply = sim.handle(Message::ReadTournamentMetrics { identity: id }, NOON + SECOND).unwrap();
    let s = reply
        .iter()
        .find_map(|m| {
            if let Message::ReadTournamentMetricsReply { status: 0, sample: Some(s), .. } = m {
                Some(s)
            } else {
                None
            }
        })
        .expect("sample after real death");
    assert!(s.applied.unwrap()[0] > 0.0);
    assert_eq!(s.pilots[0].state, 0);
    assert_eq!(s.pilots[1].state, 1);
    assert!(
        s.pilots[1].fitted.is_empty() && s.pilots[1].running.is_empty() && s.pilots[1].companions.is_empty()
    );
    assert_eq!((s.pilots[1].ehp_status, s.pilots[1].ehp), (1, Some(0.0)));
}

#[test]
fn tournament_damage_ledger_retains_gap_and_tombstone_across_dock_reentry() {
    use crate::scene::tournament_metrics::Participant;
    let mut sim = undocked();
    let key = SceneKey::solar_system(SYSTEM);
    let roster = vec![Participant { character: spec().character_id, ship: spec().ship_id, team: 0 }];
    sim.scenes
        .get_mut(&key)
        .unwrap()
        .tournament_metrics_register(901, 1, NOON + SECOND, NOON, roster.clone())
        .unwrap();
    sim.handle(
        Message::Command { session_id: SESSION, command: 4, args: vec![STATION as f64] },
        NOON + 2 * SECOND,
    )
    .unwrap();
    let ready = sim.poll(NOON + 6 * SECOND);
    assert!(ready.iter().any(|m| matches!(
        m,
        Message::Accepted { session_id: SESSION, command: crate::scene::DOCKING_READY_COMMAND, .. }
    )));
    let docked = sim
        .handle(
            Message::Command {
                session_id: SESSION,
                command: crate::scene::DOCKING_DECISION_COMMAND,
                args: vec![STATION as f64, 1.0],
            },
            NOON + 6 * SECOND,
        )
        .unwrap();
    assert!(docked.iter().any(|m| matches!(m, Message::Docked { session_id: SESSION, .. })));
    assert!(sim.scenes.get(&key).is_some_and(|scene| scene.tournament_has_metrics()));
    assert!(
        sim.handle(enter(SESSION, STATION, SYSTEM), NOON + 7 * SECOND)
            .unwrap()
            .iter()
            .any(|m| matches!(m, Message::EnterReply { session_id: SESSION, outcome: Ok(()) }))
    );
    let scene = sim.scenes.get_mut(&key).unwrap();
    assert!(
        scene
            .tournament_metrics_sample(901, 1, NOON + SECOND, NOON + 7 * SECOND, &roster)
            .unwrap()
            .applied
            .is_none()
    );
    scene.tournament_metrics.release(901, 1, NOON + SECOND, roster.clone()).unwrap();
    assert!(scene.tournament_metrics_register(901, 1, NOON + SECOND, NOON + 7 * SECOND, roster).is_err());
}

#[test]
fn tournament_cutoff_cannot_claim_continuous_presence_after_dock_and_reentry() {
    use crate::scene::tournament::{TournamentCutoff, TournamentPilot};
    let mut sim = undocked();
    let key = SceneKey::solar_system(SYSTEM);
    let pilot = TournamentPilot { character_id: spec().character_id, ship_id: spec().ship_id };
    assert_eq!(
        sim.scenes.get_mut(&key).unwrap().tournament_register(
            901,
            1,
            NOON + SECOND,
            NOON + 10 * SECOND,
            NOON,
            vec![pilot]
        ),
        Ok(TournamentCutoff::Pending)
    );
    sim.handle(
        Message::Command { session_id: SESSION, command: 4, args: vec![STATION as f64] },
        NOON + 2 * SECOND,
    )
    .unwrap();
    let ready = sim.poll(NOON + 6 * SECOND);
    assert!(ready.iter().any(|m| matches!(
        m,
        Message::Accepted { session_id: SESSION, command: crate::scene::DOCKING_READY_COMMAND, .. }
    )));
    let docked = sim
        .handle(
            Message::Command {
                session_id: SESSION,
                command: crate::scene::DOCKING_DECISION_COMMAND,
                args: vec![STATION as f64, 1.0],
            },
            NOON + 6 * SECOND,
        )
        .unwrap();
    assert!(docked.iter().any(|m| matches!(m, Message::Docked { session_id: SESSION, .. })));
    assert!(
        sim.scenes.get(&key).is_some_and(|scene| scene.tournament_has_tracking()),
        "docking must retain the match tracker"
    );
    let entered = sim.handle(enter(SESSION, STATION, SYSTEM), NOON + 7 * SECOND).unwrap();
    assert!(
        entered.iter().any(|m| matches!(m, Message::EnterReply { session_id: SESSION, outcome: Ok(()) }))
    );
    assert_eq!(
        sim.scenes.get_mut(&key).unwrap().tournament_freeze(901, 1, NOON + 10 * SECOND),
        TournamentCutoff::Unavailable
    );
}

#[test]
fn tournament_cutoff_keeps_a_pilot_present_when_docking_is_denied() {
    let mut sim = undocked();
    let identity = crate::link::CutoffIdentity {
        request_id: 913,
        scene: SceneKey::solar_system(SYSTEM),
        match_id: 914,
        generation: 1,
        start: NOON + SECOND,
        deadline: NOON + 10 * SECOND,
    };
    sim.handle(
        Message::RegisterTournamentCutoff {
            identity: identity.clone(),
            roster: vec![(spec().character_id, spec().ship_id)],
        },
        NOON,
    )
    .unwrap();
    sim.handle(
        Message::Command { session_id: SESSION, command: 4, args: vec![STATION as f64] },
        NOON + 2 * SECOND,
    )
    .unwrap();
    let ready = sim.poll(NOON + 6 * SECOND);
    assert!(ready.iter().any(|m| matches!(
        m,
        Message::Accepted { session_id: SESSION, command: crate::scene::DOCKING_READY_COMMAND, .. }
    )));
    sim.handle(
        Message::Command {
            session_id: SESSION,
            command: crate::scene::DOCKING_DECISION_COMMAND,
            args: vec![STATION as f64, 0.0],
        },
        NOON + 6 * SECOND,
    )
    .unwrap();
    assert_eq!(sim.ships(), 1);
    sim.poll(identity.deadline);
    let snapshot = sim.handle(Message::ReadTournamentCutoff { identity }, NOON + 10 * SECOND + 1).unwrap();
    assert!(matches!(&snapshot[..], [Message::ReadTournamentCutoffReply { status: 1, evidence, .. }]
        if evidence == &vec![(spec().character_id, spec().ship_id, 0)]));
}

#[test]
fn tournament_tombstone_capacity_does_not_block_normal_docking_or_undocking() {
    let mut sim = undocked();
    let key = SceneKey::solar_system(SYSTEM);
    let scene = sim.scenes.get_mut(&key).unwrap();
    for id in 1..=crate::scene::tournament::TournamentTracker::MAX_TOMBSTONES as i64 {
        scene.tournament_release(id, 1, NOON + SECOND, NOON + 10 * SECOND).unwrap();
    }
    assert!(scene.tournament_release(9000, 1, NOON + SECOND, NOON + 10 * SECOND).is_err());
    let accepted = sim
        .handle(Message::Command { session_id: SESSION, command: 4, args: vec![STATION as f64] }, NOON)
        .unwrap();
    assert!(accepted.iter().any(|m| matches!(m, Message::Accepted { session_id: SESSION, command: 4, .. })));
    let ready = sim.poll(NOON + 4 * SECOND);
    assert!(ready.iter().any(|m| matches!(
        m,
        Message::Accepted { session_id: SESSION, command: crate::scene::DOCKING_READY_COMMAND, .. }
    )));
    let docked = sim
        .handle(
            Message::Command {
                session_id: SESSION,
                command: crate::scene::DOCKING_DECISION_COMMAND,
                args: vec![STATION as f64, 1.0],
            },
            NOON + 4 * SECOND,
        )
        .unwrap();
    assert!(docked.iter().any(|m| matches!(m, Message::Docked { session_id: SESSION, .. })));
    assert!(sim.scenes.get(&key).is_some_and(|scene| scene.tournament_has_tracking()));
    let trace = sim
        .handle(
            Message::RemoveAbyssalTrace { request_id: 19, solar_system_id: SYSTEM, item_id: 123_456 },
            NOON + 5 * SECOND,
        )
        .unwrap();
    assert!(trace.iter().any(|m| matches!(m, Message::RemoveAbyssalTraceReply { request_id: 19, .. })));
    assert!(
        sim.scenes.get(&key).is_some_and(|scene| scene.tournament_has_tracking()),
        "trace cleanup must retain tombstones"
    );
    let refused = sim.handle(enter(SESSION, 123_456, SYSTEM), NOON + 5 * SECOND).unwrap();
    assert!(
        refused.iter().any(|m| matches!(m, Message::EnterReply { session_id: SESSION, outcome: Err(_) }))
    );
    assert!(
        sim.scenes.get(&key).is_some_and(|scene| scene.tournament_has_tracking()),
        "failed enter must retain tombstones"
    );
    let entered = sim.handle(enter(SESSION, STATION, SYSTEM), NOON + 6 * SECOND).unwrap();
    assert!(
        entered.iter().any(|m| matches!(m, Message::EnterReply { session_id: SESSION, outcome: Ok(()) }))
    );
}

#[test]
fn a_command_is_answered_with_the_update_and_docking_waits_for_the_host_after_four_seconds() {
    let mut sim = undocked();
    let out =
        sim.handle(Message::Command { session_id: SESSION, command: 1, args: vec![1.0] }, NOON).unwrap();
    assert_eq!(names(&out[..1]), ["DoDestinyUpdate"]);
    assert_eq!(out[1], Message::Accepted { session_id: SESSION, command: 1, at: NOON });

    // the ship has not gone anywhere yet, so it is still within range of the station
    let out = sim
        .handle(Message::Command { session_id: SESSION, command: 4, args: vec![STATION as f64] }, NOON)
        .unwrap();
    assert_eq!(names(&out[..2]), ["OnDockingAccepted", "DoDestinyUpdate"]);
    assert_eq!(out[2], Message::Accepted { session_id: SESSION, command: 4, at: NOON });
    assert!(sim.poll(NOON + 3 * SECOND).is_empty(), "three seconds are not enough");
    assert_eq!(
        sim.poll(NOON + 4 * SECOND),
        [Message::Accepted {
            session_id: SESSION,
            command: crate::scene::DOCKING_READY_COMMAND,
            at: STATION,
        }]
    );
    assert_eq!(sim.ships(), 1, "the ship stays in space until the host's final checks pass");
    assert_eq!(
        sim.handle(
            Message::Command {
                session_id: SESSION,
                command: crate::scene::DOCKING_DECISION_COMMAND,
                args: vec![STATION as f64, 1.0],
            },
            NOON + 4 * SECOND,
        )
        .unwrap(),
        [Message::Docked { session_id: SESSION, station_id: STATION, condition: Condition::FULL }]
    );
    assert_eq!((sim.ships(), sim.scenes.len()), (0, 0), "an empty scene is dropped");
    assert!(sim.poll(NOON + 9 * SECOND).is_empty());
}

#[test]
fn a_players_warp_to_a_belt_is_told_to_the_host_as_an_arrival() {
    const BELT: i64 = 40_000_101;
    let mut world = big_station();
    world.bodies.push(crate::world::Body {
        id: BELT,
        type_id: 15,
        group_id: 9,
        category_id: 2,
        owner_id: 0,
        name: "Testing Belt".to_string(),
        kind: crate::world::BodyKind::Belt,
        position: eve_destiny::Vec3::new(20_000_000.0, 0.0, 0.0),
        radius: 1_000.0,
        graphic_id: None,
        detail: crate::world::Detail::None,
    });
    let mut sim = Sim::new(Arc::new(Universe::with_systems([world])));
    sim.handle(enter(SESSION, STATION, SYSTEM), NOON).unwrap();
    sim.handle(Message::Command { session_id: SESSION, command: 3, args: vec![0.0] }, NOON).unwrap();
    let warp = sim
        .handle(
            Message::Command { session_id: SESSION, command: 8, args: vec![BELT as f64, 0.0] },
            NOON + SECOND,
        )
        .unwrap();
    assert!(!warp.iter().any(|m| matches!(m, Message::Refused { .. })), "{warp:?}");
    let mut arrived = Vec::new();
    let mut t = NOON + SECOND;
    while t < NOON + 600 * SECOND {
        t += SECOND / 4;
        arrived.extend(sim.poll(t).into_iter().filter(|m| matches!(m, Message::Arrived { .. })));
    }
    let [Message::Arrived { session_id, belt_id, position }] = &arrived[..] else { panic!("{arrived:?}") };
    assert_eq!((*session_id, *belt_id), (SESSION, BELT));
    assert!((position[0] - 20_000_000.0).abs() < 4_000.0, "{position:?}: it stops 2.5 km short of the belt");
}

#[test]
fn leaving_takes_the_ship_out_and_the_scene_with_it() {
    let mut sim = undocked();
    assert!(sim.handle(Message::Leave { session_id: SESSION, why: 1 }, NOON).unwrap().is_empty());
    assert_eq!((sim.ships(), sim.scenes.len()), (0, 0));
    assert!(
        sim.handle(Message::Leave { session_id: SESSION, why: 1 }, NOON).unwrap().is_empty(),
        "leaving twice is harmless"
    );
    assert!(matches!(
        sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap().as_slice(),
        [Message::Refused {
            session_id: SESSION,
            command: crate::link::COMMAND_BIND_BALLPARK,
            reason,
        }] if reason == "NO_SHIP_IN_SPACE"
    ));
}

#[test]
fn new_numbers_for_a_ship_are_sent_on() {
    let mut sim = undocked();
    let mut faster = spec();
    faster.max_velocity = 500.0;
    let out = sim
        .handle(
            Message::ShipSpec {
                charge_gj: None,
                drone_weapons: vec![],
                session_id: SESSION,
                ship: Box::new(faster),
            },
            NOON,
        )
        .unwrap();
    assert_eq!(names(&out), ["DoDestinyUpdate"]);
}

#[test]
fn retired_structure_leases_survive_scene_eviction_and_replacement() {
    let mut simulation = sim();
    for offset in 0..2 {
        let mut world = (*system()).clone();
        world.id = SYSTEM + offset;
        let mut scene = Scene::new(Arc::new(world));
        let placement = crate::scene::tests::structure_placement(&scene, NOON);
        let structure_id = placement.structure_id;
        scene.place_structure(placement, NOON);
        scene.control_structure(SESSION, SYSTEM + offset, structure_id, spec().character_id, true, 4, NOON);
        scene.remove_structure(structure_id, NOON + SECOND);
        simulation.scenes.insert(SceneKey::solar_system(SYSTEM + offset), scene);
    }
    simulation.poll(NOON + 2 * SECOND);
    assert!(simulation.scenes.is_empty());
    for offset in 0..2 {
        let mut world = (*system()).clone();
        world.id = SYSTEM + offset;
        let mut scene = Scene::new(Arc::new(world));
        let placement = crate::scene::tests::structure_placement(&scene, NOON);
        let structure_id = placement.structure_id;
        scene.place_structure(placement, NOON + 2 * SECOND);
        simulation.scenes.insert(SceneKey::solar_system(SYSTEM + offset), scene);
        let order = |generation| Message::ControlStructure {
            session_id: SESSION + offset as u64,
            solar_system_id: SYSTEM + offset,
            structure_id,
            character_id: spec().character_id,
            active: true,
            control_lease_generation: generation,
        };
        let stale = simulation.handle(order(4), NOON + 2 * SECOND).unwrap();
        assert!(stale.iter().any(|message| matches!(message, Message::Refused { reason, .. } if reason == "CONTROL_STRUCTURE_GENERATION_STALE")), "{stale:?}");
        let fresh = simulation.handle(order(5), NOON + 2 * SECOND).unwrap();
        assert!(fresh.iter().any(|message| matches!(message, Message::Accepted { command, .. } if *command == crate::link::COMMAND_STRUCTURE_CONTROL)), "{fresh:?}");
    }
}

#[test]
fn stale_heat_updates_leave_other_sessions_usable() {
    let mut simulation = sim();
    simulation.handle(enter(SESSION, STATION, SYSTEM), NOON).unwrap();
    let mut second = enter(SESSION + 1, STATION, SYSTEM);
    if let Message::Enter(entry) = &mut second {
        entry.ship.ship_id += 1;
        entry.ship.character_id += 1;
        entry.ship.owner_id += 1;
        entry.ship.modules[0].item_id += 1;
    }
    simulation.handle(second, NOON).unwrap();
    simulation
        .handle(Message::Destroy { ship_id: spec().ship_id, credit: Default::default() }, NOON + SECOND)
        .unwrap();
    let stale = crate::scene::HeatProfile {
        generation_multiplier: 1.0,
        damage_multiplier: 1.0,
        thermodynamics_level: 1,
        capacity: [100.0; 3],
        initial_rack_heat: [0.0; 3],
        dissipation_rate: [0.01; 3],
        attenuation: [0.7; 3],
        modules: Vec::new(),
    };
    let messages = [
        Message::HeatProfile { session_id: SESSION, profile: stale.clone() },
        Message::ModuleOverheat { session_id: SESSION, module_id: 1, active: true },
        Message::ModuleOffline { session_id: SESSION, module_id: 1 },
        Message::RackOverheat { session_id: SESSION, rack: crate::scene::HeatRack::High, active: true },
        Message::HeatProfile { session_id: SESSION + 1, profile: stale },
        Message::ModuleOverheat { session_id: SESSION + 1, module_id: 1, active: true },
        Message::RackOverheat { session_id: SESSION + 1, rack: crate::scene::HeatRack::High, active: true },
    ];
    for message in messages {
        assert!(simulation.handle(message, NOON + SECOND).unwrap().is_empty());
    }
    let out = simulation
        .handle(Message::Command { session_id: SESSION + 1, command: 19, args: vec![] }, NOON + SECOND)
        .unwrap();
    assert!(
        out.iter().any(
            |message| matches!(message, Message::Condition { session_id, .. } if *session_id == SESSION + 1)
        ),
        "{out:?}"
    );
}

#[test]
fn a_heat_profile_link_message_installs_dogma_module_data_for_scene_overload() {
    let mut simulation = sim();
    let entering = enter(SESSION, STATION, SYSTEM);
    let fitted = match &entering {
        Message::Enter(entry) => entry.ship.modules.clone(),
        _ => unreachable!(),
    };
    simulation.handle(entering, NOON).unwrap();
    let mut profile = crate::scene::HeatProfile {
        generation_multiplier: 1.0,
        damage_multiplier: 0.95,
        thermodynamics_level: 1,
        capacity: [100.0; 3],
        initial_rack_heat: [0.0; 3],
        dissipation_rate: [0.01; 3],
        attenuation: [0.71; 3],
        modules: fitted
            .iter()
            .filter(|module| (11..=34).contains(&module.flag))
            .map(|module| crate::scene::HeatModuleProfile {
                module_id: module.item_id,
                flag: module.flag,
                structure_hp: 100.0,
                damage_hp: 0.0,
                heat_damage_hp: 6.0,
                heat_absorption_rate: 0.01,
                overload_effect_id: 3175,
                heat_immune: false,
                online: true,
            })
            .collect(),
    };
    let module_id = profile.modules[0].module_id;
    simulation.handle(Message::HeatProfile { session_id: SESSION, profile: profile.clone() }, NOON).unwrap();
    let started = simulation
        .handle(Message::ModuleOverheat { session_id: SESSION, module_id, active: true }, NOON)
        .unwrap();
    assert_eq!(names(&started), ["OnGodmaShipEffect"]);

    profile.modules[0].damage_hp = profile.modules[0].structure_hp;
    let stopped = simulation.handle(Message::HeatProfile { session_id: SESSION, profile }, NOON).unwrap();
    assert_eq!(names(&stopped), ["OnGodmaShipEffect"]);
    let rejected_start = simulation
        .handle(Message::ModuleOverheat { session_id: SESSION, module_id, active: true }, NOON)
        .unwrap();
    assert_eq!(names(&rejected_start), ["OnGodmaShipEffect"]);
}

#[test]
fn a_message_meant_for_the_host_is_a_protocol_error() {
    let error = sim()
        .handle(Message::Docked { session_id: 1, station_id: 2, condition: Condition::FULL }, NOON)
        .unwrap_err();
    assert!(error.0.contains("kind 10"), "{error}");
}

#[test]
fn two_simulations_given_the_same_messages_send_the_same_bytes() {
    let run = || {
        let mut sim = undocked();
        let mut out = sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
        out.extend(
            sim.handle(
                Message::Command { session_id: SESSION, command: 2, args: vec![0.0, 0.0, 1.0] },
                NOON + 3 * SECOND,
            )
            .unwrap(),
        );
        out.extend(sim.handle(Message::UpdateState { session_id: SESSION }, NOON + 6 * SECOND).unwrap());
        out.iter().flat_map(Message::encode).collect::<Vec<u8>>()
    };
    assert_eq!(run(), run());
}

// ── jumps ────────────────────────────────────────────────────────────────

fn gated_sim() -> Sim {
    let (here, there) = crate::scene::tests::gated_systems();
    Sim::new(Arc::new(Universe::with_systems([here, there])))
}

fn jump_command(gate: i64, leads_to: i64) -> Message {
    Message::Command { session_id: SESSION, command: 9, args: vec![gate as f64, leads_to as f64] }
}

#[test]
fn combat_logoff_cancels_a_reserved_jump_before_the_hull_changes_sessions() {
    use crate::scene::tests::{ARRIVAL_GATE, NEAR_GATE, OTHER_SYSTEM};
    let mut sim = gated_sim();
    sim.handle(enter(SESSION, STATION, SYSTEM), NOON).unwrap();
    let reserved = sim.handle(jump_command(NEAR_GATE, ARRIVAL_GATE), NOON).unwrap();
    assert!(reserved.iter().any(|m| matches!(m, Message::Jumping { session_id: SESSION, .. })));
    sim.handle(Message::Leave { session_id: SESSION, why: 5 }, NOON + SECOND).unwrap();
    let after = sim.poll(NOON + 6 * SECOND);
    assert!(!after.iter().any(|m| matches!(m, Message::Jumped { .. })));
    assert!(!sim.scenes.contains_key(&SceneKey::solar_system(OTHER_SYSTEM)));
    let scene = SceneKey::solar_system(SYSTEM);
    let ship_id = spec().ship_id;
    let removed = sim
        .handle(Message::RemoveUnpilotedShip { request_id: 1, scene, ship_id }, NOON + 7 * SECOND)
        .unwrap();
    assert!(matches!(removed.last(), Some(Message::RemoveUnpilotedShipReply { outcome: Ok(true), .. })));
    sim.poll(NOON + 8 * SECOND);
    assert!(sim.scenes.is_empty());
}

#[test]
fn the_last_pilot_can_return_in_a_new_session_and_scoop_a_drone_left_at_a_gate() {
    use crate::scene::tests::{ARRIVAL_GATE, NEAR_GATE};
    let mut sim = gated_sim();
    sim.handle(enter(SESSION, STATION, SYSTEM), NOON).unwrap();
    let drone = 9_988_400_003_716;
    launch_nearby_drone(&mut sim, drone);
    sim.handle(jump_command(NEAR_GATE, ARRIVAL_GATE), NOON).unwrap();
    let gone = sim.poll(NOON + 4 * SECOND);
    let mut position = gone
        .iter()
        .find_map(|message| match message {
            Message::DroneReleased { session_id: SESSION, drone_id, position } if *drone_id == drone => {
                Some(*position)
            }
            _ => None,
        })
        .expect("the last pilot releases the drone before the origin can unload");
    assert!(gone.iter().any(|m| matches!(m, Message::Jumped { session_id: SESSION, .. })));
    sim.handle(Message::Leave { session_id: SESSION, why: 1 }, NOON + 5 * SECOND).unwrap();

    let session = SESSION + 1;
    let Message::Enter(mut pilot) = enter(session, 0, SYSTEM) else { unreachable!() };
    pilot.how = How::InSpace;
    position[0] += 1_819.0 + pilot.ship.radius + spec().radius;
    pilot.position = Some(position);
    pilot.direction = Some([1.0, 0.0, 0.0]);
    let now = NOON + 6 * SECOND;
    sim.handle(Message::Enter(pilot), now).unwrap();
    sim.handle(Message::Bind { session_id: session }, now).unwrap();
    for (command, target_id) in [(9, 0), (4, 0), (10, spec().ship_id), (11, 1)] {
        let order = Message::DroneCommand {
            session_id: session,
            command,
            target_id,
            drone_ids: vec![drone],
            control_range: 20_000.0,
        };
        let reply = sim.handle(order, now).unwrap();
        assert!(
            reply.iter().any(|m| matches!(m, Message::DroneResults { results, .. }
            if results == &[(drone, String::new())])),
            "{reply:?}"
        );
    }
    assert!(sim.scenes[&SceneKey::solar_system(SYSTEM)].session_of(drone).is_none());
}

#[test]
fn a_jump_takes_the_ship_to_the_scene_of_the_other_system_when_it_is_due() {
    use crate::scene::tests::{ARRIVAL_GATE, NEAR_GATE, OTHER_SYSTEM};
    let mut sim = gated_sim();
    sim.handle(enter(SESSION, STATION, SYSTEM), NOON).unwrap();
    let out = sim.handle(jump_command(NEAR_GATE, ARRIVAL_GATE), NOON).unwrap();
    assert_eq!(names(&out[..1]), ["DoDestinyUpdate"]);
    assert_eq!(
        out[1],
        Message::Jumping {
            session_id: SESSION,
            command: 9,
            destination_system: OTHER_SYSTEM,
            destination_gate: ARRIVAL_GATE
        }
    );
    assert!(sim.poll(NOON + 3 * SECOND).is_empty(), "the ship is still where it was");
    assert_eq!(sim.scenes.keys().copied().collect::<Vec<_>>(), [SceneKey::solar_system(SYSTEM)]);

    let gone = sim.poll(NOON + 4 * SECOND);
    assert_eq!(
        gone,
        [Message::Jumped {
            session_id: SESSION,
            from_system: SYSTEM,
            from_gate: NEAR_GATE,
            to_system: OTHER_SYSTEM,
            to_gate: ARRIVAL_GATE
        }]
    );
    assert_eq!(sim.ships(), 1);
    assert_eq!(
        sim.scenes.keys().copied().collect::<Vec<_>>(),
        [SceneKey::solar_system(OTHER_SYSTEM)],
        "the scene it left has no one in it and is dropped"
    );
    assert!(sim.poll(NOON + 9 * SECOND).is_empty(), "it goes once");

    // the client binds the ballpark of the new system and is sent it
    let bound = sim.handle(Message::Bind { session_id: SESSION }, NOON + 5 * SECOND).unwrap();
    let (acknowledgement, notifications) = bound.split_last().expect("the bound scene is acknowledged last");
    assert_eq!(names(notifications), ["OnSetTimeDilation", "DoSimClockRebase", "DoDestinyUpdate"]);
    let destiny_update = notifications
        .iter()
        .find(|message| matches!(message, Message::Notify { name, .. } if name == "DoDestinyUpdate"))
        .expect("jump arrival has one Destiny update");
    assert_eq!(
        destiny_actions(destiny_update).iter().map(|(name, _)| name.as_str()).collect::<Vec<_>>(),
        ["SetState", "SetBallAgility", "SetBallMass", "SetMaxSpeed"]
    );
    let Message::Accepted { session_id, command, at } = acknowledgement else {
        panic!("{acknowledgement:?}")
    };
    assert_eq!(
        (*session_id, *command, *at),
        (SESSION, crate::link::COMMAND_BIND_BALLPARK, NOON + 5 * SECOND)
    );
    // and orders go to the ship where it is
    let out = sim
        .handle(Message::Command { session_id: SESSION, command: 1, args: vec![1.0] }, NOON + 6 * SECOND)
        .unwrap();
    assert_eq!(names(&out[..1]), ["DoDestinyUpdate"]);
    // it is far from the gate it came out of, so it cannot go back at once
    let out = sim.handle(jump_command(ARRIVAL_GATE, NEAR_GATE), NOON + 6 * SECOND).unwrap();
    assert_eq!(
        out,
        [Message::Refused { session_id: SESSION, command: 9, reason: "TOO_FAR_FROM_STARGATE".to_string() }]
    );
}

#[test]
fn a_ship_binding_after_a_gate_jump_sees_empire_sentries_before_the_first_destination_poll() {
    use crate::scene::tests::{ARRIVAL_GATE, NEAR_GATE, OTHER_SYSTEM};

    let (here, mut there) = crate::scene::tests::gated_systems();
    there.security = 1.0;
    there.faction_id = Some(500_006);
    let mut sim = Sim::new(Arc::new(Universe::with_systems([here, there])));
    sim.handle(enter(SESSION, STATION, SYSTEM), NOON).unwrap();
    sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    sim.handle(jump_command(NEAR_GATE, ARRIVAL_GATE), NOON).unwrap();
    sim.poll(NOON + 6 * SECOND);

    // Arrival happens after the poll has visited the existing scenes. The client binds the new ballpark immediately.
    let bound = sim.handle(Message::Bind { session_id: SESSION }, NOON + 7 * SECOND).unwrap();
    let set_state = bound
        .iter()
        .filter(|message| matches!(message, Message::Notify { session_id: SESSION, name, .. } if name == "DoDestinyUpdate"))
        .flat_map(destiny_actions)
        .find_map(|(name, args)| {
            (name == "SetState").then(|| args.first().expect("SetState carries its full-state KeyVal").clone())
        })
        .expect("the first bound state contains SetState");
    let slims = match object_field(&set_state, "slims") {
        Some(Value::List(items)) => items,
        other => panic!("SetState must carry slim items: {other:?}"),
    };
    let sentries = slims
        .iter()
        .filter(|item| matches!(object_field(item, "typeID").and_then(wire_integer), Some(3739..=3741)))
        .count();
    assert_eq!(sentries, 8, "the arrival gate's sentries are in the initial SetState");
    assert_eq!(
        sim.scenes[&SceneKey::solar_system(OTHER_SYSTEM)].pilots[&SESSION].ship.spec.ship_id,
        spec().ship_id
    );
}

#[test]
fn a_jump_arrival_is_one_set_state_update_with_ship_numbers_and_no_owner_jump_in_effect() {
    use crate::scene::tests::{ARRIVAL_GATE, NEAR_GATE};

    let (here, there) = crate::scene::tests::gated_systems();
    let mut sim = Sim::new(Arc::new(Universe::with_systems([here, there])));
    sim.handle(enter(SESSION, STATION, SYSTEM), NOON).unwrap();
    sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    sim.handle(jump_command(NEAR_GATE, ARRIVAL_GATE), NOON).unwrap();
    sim.poll(NOON + 6 * SECOND);
    let bound = sim.handle(Message::Bind { session_id: SESSION }, NOON + 7 * SECOND).unwrap();
    let updates: Vec<_> = bound
        .iter()
        .filter(|message| matches!(message, Message::Notify { session_id: SESSION, name, .. } if name == "DoDestinyUpdate"))
        .collect();
    assert_eq!(updates.len(), 1, "the SetState and its ship numbers share one batch");
    assert_eq!(
        destiny_actions(updates[0]).iter().map(|(name, _)| name.as_str()).collect::<Vec<_>>(),
        ["SetState", "SetBallAgility", "SetBallMass", "SetMaxSpeed"]
    );
    let Message::Notify { args, .. } = updates[0] else { panic!("expected DoDestinyUpdate") };
    let Value::Tuple(arguments) = eve_marshal::decode_exact(args).unwrap() else {
        panic!("DoDestinyUpdate arguments must be a tuple")
    };
    assert_eq!(arguments.get(1), Some(&Value::Bool(false)));
}

#[test]
fn a_ship_that_is_asked_to_leave_while_it_jumps_leaves_from_the_scene_it_is_in() {
    use crate::scene::tests::{ARRIVAL_GATE, NEAR_GATE};
    let mut sim = gated_sim();
    sim.handle(enter(SESSION, STATION, SYSTEM), NOON).unwrap();
    sim.handle(jump_command(NEAR_GATE, ARRIVAL_GATE), NOON).unwrap();
    sim.poll(NOON + 4 * SECOND);
    assert!(
        sim.handle(Message::Leave { session_id: SESSION, why: 1 }, NOON + 5 * SECOND).unwrap().is_empty()
    );
    assert_eq!((sim.ships(), sim.scenes.len()), (0, 0));
}

#[test]
fn a_jump_to_a_system_that_cannot_be_built_leaves_the_ship_where_it_was_and_says_so() {
    use crate::scene::tests::{ARRIVAL_GATE, NEAR_GATE};
    let (here, _) = crate::scene::tests::gated_systems();
    let mut sim = Sim::new(Arc::new(Universe::with_systems([here])));
    sim.handle(enter(SESSION, STATION, SYSTEM), NOON).unwrap();
    sim.handle(jump_command(NEAR_GATE, ARRIVAL_GATE), NOON).unwrap();
    assert_eq!(
        sim.poll(NOON + 4 * SECOND),
        [Message::Refused { session_id: SESSION, command: 9, reason: "DESTINATION_UNAVAILABLE".to_string() }]
    );
    assert_eq!(
        (sim.ships(), sim.scenes.keys().copied().collect::<Vec<_>>()),
        (1, vec![SceneKey::solar_system(SYSTEM)])
    );
    // the ship takes orders and may try again
    let out = sim.handle(jump_command(NEAR_GATE, ARRIVAL_GATE), NOON + 5 * SECOND).unwrap();
    assert!(matches!(out[1], Message::Jumping { .. }), "{out:?}");
}

#[test]
fn two_simulations_given_the_same_jump_send_the_same_bytes() {
    use crate::scene::tests::{ARRIVAL_GATE, NEAR_GATE};
    let run = || {
        let mut sim = gated_sim();
        sim.handle(enter(SESSION, STATION, SYSTEM), NOON).unwrap();
        let mut out = sim.handle(jump_command(NEAR_GATE, ARRIVAL_GATE), NOON).unwrap();
        out.extend(sim.poll(NOON + 4 * SECOND));
        out.extend(sim.handle(Message::Bind { session_id: SESSION }, NOON + 5 * SECOND).unwrap());
        out.iter().flat_map(Message::encode).collect::<Vec<u8>>()
    };
    assert_eq!(run(), run());
}

// ── other ships ──────────────────────────────────────────────────────────

const OTHER: SessionId = 9;

fn other_enter() -> Message {
    let mut ship = spec();
    ship.ship_id += 4;
    ship.character_id += 1;
    Message::Enter(Box::new(Enter {
        session_id: OTHER,
        scene: SceneKey::solar_system(SYSTEM),
        how: How::Undock,
        station_id: STATION,
        ship,
        position: None,
        direction: None,
    }))
}

fn recipients(messages: &[Message]) -> Vec<(u64, String)> {
    messages
        .iter()
        .map(|m| match m {
            Message::Notify { session_id, name, .. } => (*session_id, name.clone()),
            Message::EnterReply { session_id, .. } => (*session_id, "EnterReply".to_string()),
            Message::Docked { session_id, .. } => (*session_id, "Docked".to_string()),
            other => panic!("{other:?}"),
        })
        .collect()
}

#[test]
fn a_second_ship_that_undocks_is_answered_and_shown_to_the_first_that_has_bound() {
    let mut sim = undocked();
    // the first has not bound: it is told nothing
    let reply = sim.handle(other_enter(), NOON).unwrap();
    assert_eq!(recipients(&reply), [(OTHER, "EnterReply".to_string())]);
    sim.handle(Message::Leave { session_id: OTHER, why: 1 }, NOON).unwrap();

    sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    let reply = sim.handle(other_enter(), NOON + SECOND).unwrap();
    assert_eq!(
        recipients(&reply),
        [
            (OTHER, "EnterReply".to_string()),
            (SESSION, "DoDestinyUpdate".to_string()),
            (SESSION, "DoDestinyUpdate".to_string()),
        ],
        "the answer first, then the AddBalls update and its movement prime"
    );
    assert_eq!(sim.ships(), 2);
}

#[test]
fn a_ship_that_leaves_is_taken_from_the_view_of_the_ones_that_saw_it() {
    let mut sim = undocked();
    sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    sim.handle(other_enter(), NOON + SECOND).unwrap();
    let told = sim.handle(Message::Leave { session_id: OTHER, why: 1 }, NOON + 2 * SECOND).unwrap();
    assert_eq!(recipients(&told), [(SESSION, "DoDestinyUpdate".to_string())]);
    assert_eq!(sim.ships(), 1);
}

#[test]
fn a_ship_that_has_docked_is_taken_from_the_view_of_the_others_by_the_poll() {
    let mut sim = undocked();
    sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    sim.handle(other_enter(), NOON + SECOND).unwrap();
    sim.handle(Message::Bind { session_id: OTHER }, NOON + SECOND).unwrap();
    sim.handle(
        Message::Command { session_id: OTHER, command: 4, args: vec![STATION as f64] },
        NOON + 2 * SECOND,
    )
    .unwrap();
    let gone = sim.poll(NOON + 6 * SECOND);
    assert_eq!(
        gone,
        [Message::Accepted { session_id: OTHER, command: crate::scene::DOCKING_READY_COMMAND, at: STATION }]
    );
    let gone = sim
        .handle(
            Message::Command {
                session_id: OTHER,
                command: crate::scene::DOCKING_DECISION_COMMAND,
                args: vec![STATION as f64, 1.0],
            },
            NOON + 6 * SECOND,
        )
        .unwrap();
    assert_eq!(recipients(&gone), [(OTHER, "Docked".to_string()), (SESSION, "DoDestinyUpdate".to_string())]);
    assert_eq!(sim.ships(), 1, "the first ship is still there");
}

fn structure_observer_health_case(from_space: bool) {
    let mut simulation = if from_space { undocked() } else { sim() };
    let old_health = if from_space {
        let pilot = simulation
            .scenes
            .get_mut(&SceneKey::solar_system(SYSTEM))
            .unwrap()
            .pilots
            .get_mut(&SESSION)
            .unwrap();
        pilot.ship.health = crate::health::Health::new(
            pilot.ship.spec.vitals,
            pilot.ship.spec.shield_recharge_ms,
            Condition { damage: 0.3, armor_damage: 0.2, shield_charge: 0.8, charge: 1.0 },
            NOON,
        );
        Some(
            simulation
                .handle(Message::Command { session_id: SESSION, command: 19, args: vec![] }, NOON)
                .unwrap(),
        )
    } else {
        None
    };
    let base = crate::scene::Scene::new(std::sync::Arc::new(big_station()));
    let placement = crate::scene::tests::structure_placement(&base, NOON);
    let structure_id = placement.structure_id;
    simulation.handle(Message::PlaceStructure(Box::new(placement)), NOON).unwrap();
    simulation
        .scenes
        .get_mut(&SceneKey::solar_system(SYSTEM))
        .unwrap()
        .structure_health
        .get_mut(&structure_id)
        .unwrap()
        .apply(NOON, [1_250.0, 0.0, 0.0, 0.0])
        .unwrap();
    simulation
        .handle(
            Message::ControlStructure {
                session_id: SESSION,
                solar_system_id: SYSTEM,
                structure_id,
                character_id: spec().character_id,
                active: true,
                control_lease_generation: 1,
            },
            NOON,
        )
        .unwrap();

    let mut structure_spec = spec();
    structure_spec.ship_id = structure_id;
    structure_spec.vitals = *simulation.scenes[&SceneKey::solar_system(SYSTEM)].structure_health
        [&structure_id]
        .health_snapshot()
        .vitals();
    simulation
        .handle(
            Message::ShipSpec {
                charge_gj: None,
                drone_weapons: vec![],
                session_id: SESSION,
                ship: Box::new(structure_spec),
            },
            NOON,
        )
        .unwrap();

    let expected = vec![Message::Condition {
        session_id: SESSION,
        command: 19,
        condition: Condition { damage: 0.0, armor_damage: 0.5, shield_charge: 0.0, charge: 1.0 },
    }];
    let observed =
        simulation.handle(Message::Command { session_id: SESSION, command: 19, args: vec![] }, NOON).unwrap();
    assert_eq!(observed, expected);
    if let Some(old_health) = &old_health {
        assert_ne!(
            &observed, old_health,
            "the structure HUD must not inherit the previous physical ship's health"
        );
        assert!(simulation.scenes[&SceneKey::solar_system(SYSTEM)].unpiloted.contains_key(&spec().ship_id));
    }

    simulation
        .scenes
        .get_mut(&SceneKey::solar_system(SYSTEM))
        .unwrap()
        .structure_health
        .get_mut(&structure_id)
        .unwrap()
        .apply(NOON, [125.0, 0.0, 0.0, 0.0])
        .unwrap();
    assert_eq!(
        simulation.handle(Message::Command { session_id: SESSION, command: 19, args: vec![] }, NOON).unwrap(),
        [Message::Condition {
            session_id: SESSION,
            command: 19,
            condition: Condition { damage: 0.0, armor_damage: 0.75, shield_charge: 0.0, charge: 1.0 },
        }],
        "subsequent damage is read from the same structure health owner"
    );

    simulation
        .handle(
            Message::ControlStructure {
                session_id: SESSION,
                solar_system_id: SYSTEM,
                structure_id: 0,
                character_id: 0,
                active: false,
                control_lease_generation: 2,
            },
            NOON,
        )
        .unwrap();
    let released =
        simulation.handle(Message::Command { session_id: SESSION, command: 19, args: vec![] }, NOON).unwrap();
    if let Some(old_health) = old_health {
        assert_eq!(released, old_health, "release resumes the unchanged physical ship's health");
    } else {
        assert_eq!(
            released,
            [Message::Refused { session_id: SESSION, command: 19, reason: "NO_SHIP_IN_SPACE".into() }]
        );
    }
}

#[test]
fn command_19_reads_structure_health_for_a_docked_observer() {
    structure_observer_health_case(false);
}

#[test]
fn command_19_reads_structure_health_for_a_from_space_observer() {
    structure_observer_health_case(true);
}

#[test]
fn a_controlled_structure_accepts_a_module_against_its_own_ship_spec() {
    let mut simulation = undocked();
    let base = crate::scene::Scene::new(std::sync::Arc::new(big_station()));
    let placement = crate::scene::tests::structure_placement(&base, NOON);
    let structure_id = placement.structure_id;
    simulation.handle(Message::PlaceStructure(Box::new(placement)), NOON).unwrap();
    simulation
        .handle(
            Message::ControlStructure {
                session_id: SESSION,
                solar_system_id: SYSTEM,
                structure_id,
                character_id: spec().character_id,
                active: true,
                control_lease_generation: 1,
            },
            NOON,
        )
        .unwrap();
    simulation.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();

    let mut structure_spec = spec();
    structure_spec.ship_id = structure_id;
    structure_spec.capacitor_capacity = 100.0;
    structure_spec.capacitor_recharge_s = 100.0;
    structure_spec.modules =
        vec![crate::ship::ModuleSpec { item_id: 77, type_id: 21857, flag: 27, bank_master_id: 0 }];
    simulation
        .handle(
            Message::ShipSpec {
                charge_gj: None,
                drone_weapons: vec![],
                session_id: SESSION,
                ship: Box::new(structure_spec),
            },
            NOON,
        )
        .unwrap();

    let started = simulation
        .handle(Message::Activate { session_id: SESSION, effect: Box::new(afterburner(77)) }, NOON)
        .unwrap();
    assert!(
        started.contains(&Message::Accepted { session_id: SESSION, command: 17, at: NOON }),
        "the observer activates against its controlled structure's ShipSpec: {started:?}"
    );
    let told = names(&started);
    assert!(told.iter().any(|name| name == "OnGodmaShipEffect"), "{started:?}");
    assert!(told.iter().any(|name| name == "DoDestinyUpdate"), "the structure FX is emitted: {started:?}");
    assert!(simulation.scenes[&SceneKey::solar_system(SYSTEM)].unpiloted.contains_key(&spec().ship_id));
    let state = &simulation.scenes[&SceneKey::solar_system(SYSTEM)].structure_modules[&structure_id];
    assert!((state.modules.capacitor.as_ref().unwrap().charge_at(NOON) - 95.0).abs() < 1e-6);

    let observed =
        simulation.handle(Message::Command { session_id: SESSION, command: 19, args: vec![] }, NOON).unwrap();
    assert!(matches!(
        observed.as_slice(),
        [Message::Condition { condition, .. }] if (condition.charge - 0.95).abs() < 1e-6
    ));

    let cycle = simulation.scenes.get_mut(&SceneKey::solar_system(SYSTEM)).unwrap().poll(NOON + 10 * SECOND);
    let state = &simulation.scenes[&SceneKey::solar_system(SYSTEM)].structure_modules[&structure_id];
    assert_eq!(state.modules.running_count(), 1, "{cycle:?}");
    let recharged = state.modules.capacitor.as_ref().unwrap().charge_at(NOON + 10 * SECOND);
    assert!(recharged > 90.0 && recharged < 95.0, "cycle cost follows real recharge: {recharged}");

    let released = simulation
        .handle(
            Message::ControlStructure {
                session_id: SESSION,
                solar_system_id: SYSTEM,
                structure_id: 0,
                character_id: 0,
                active: false,
                control_lease_generation: 2,
            },
            NOON + 11 * SECOND,
        )
        .unwrap();
    assert!(released.iter().any(|message| matches!(message,
        Message::ModuleEnded { session_id, module_id, .. }
            if *session_id == SESSION && *module_id == 77)));
    let state = &simulation.scenes[&SceneKey::solar_system(SYSTEM)].structure_modules[&structure_id];
    assert!(state.modules.running.is_empty(), "release tears down the active effect");
    let charge_after_release = state.modules.capacitor.as_ref().unwrap().charge_at(NOON + 11 * SECOND);

    simulation
        .handle(
            Message::ControlStructure {
                session_id: SESSION,
                solar_system_id: SYSTEM,
                structure_id,
                character_id: spec().character_id,
                active: true,
                control_lease_generation: 3,
            },
            NOON + 11 * SECOND,
        )
        .unwrap();
    let mut structure_spec = spec();
    structure_spec.ship_id = structure_id;
    structure_spec.capacitor_capacity = 100.0;
    structure_spec.capacitor_recharge_s = 100.0;
    structure_spec.modules =
        vec![crate::ship::ModuleSpec { item_id: 77, type_id: 21857, flag: 27, bank_master_id: 0 }];
    simulation
        .handle(
            Message::ShipSpec {
                charge_gj: None,
                drone_weapons: vec![],
                session_id: SESSION,
                ship: Box::new(structure_spec),
            },
            NOON + 11 * SECOND,
        )
        .unwrap();
    let state = &simulation.scenes[&SceneKey::solar_system(SYSTEM)].structure_modules[&structure_id];
    assert!(
        (state.modules.capacitor.as_ref().unwrap().charge_at(NOON + 11 * SECOND) - charge_after_release)
            .abs()
            < 1e-6,
        "recontrol keeps the structure-owned charge instead of filling it again"
    );

    let restarted = simulation
        .handle(
            Message::Activate { session_id: SESSION, effect: Box::new(afterburner(77)) },
            NOON + 11 * SECOND,
        )
        .unwrap();
    assert!(restarted.contains(&Message::Accepted {
        session_id: SESSION,
        command: 17,
        at: NOON + 11 * SECOND
    }));
    let disconnected =
        simulation.handle(Message::Leave { session_id: SESSION, why: 1 }, NOON + 12 * SECOND).unwrap();
    assert!(disconnected.iter().any(|message| matches!(message,
        Message::ModuleEnded { session_id, module_id, .. }
            if *session_id == SESSION && *module_id == 77)));
    assert!(simulation.scenes[&SceneKey::solar_system(SYSTEM)].controlled_structure_id(SESSION).is_none());
    assert!(
        simulation.scenes[&SceneKey::solar_system(SYSTEM)].structure_modules[&structure_id]
            .modules
            .running
            .is_empty()
    );
    assert!(simulation.scenes[&SceneKey::solar_system(SYSTEM)].unpiloted.contains_key(&spec().ship_id));
}

#[test]
fn a_controlled_structure_uses_real_locks_for_remote_neutralizers() {
    let mut simulation = undocked();
    let target_session = SESSION + 1;
    let mut target_spec = spec();
    target_spec.ship_id += 100;
    target_spec.character_id += 100;
    target_spec.owner_id += 100;
    target_spec.capacitor_capacity = 100.0;
    target_spec.capacitor_recharge_s = 1.0e9;
    target_spec.signature_radius = 1_000.0;
    simulation
        .handle(
            Message::Enter(Box::new(Enter {
                session_id: target_session,
                scene: SceneKey::solar_system(SYSTEM),
                how: How::Undock,
                station_id: STATION,
                ship: target_spec.clone(),
                position: Some([11_000.0, 0.0, 0.0]),
                direction: Some([1.0, 0.0, 0.0]),
            })),
            NOON,
        )
        .unwrap();
    let target_id = target_spec.ship_id;
    {
        let target = simulation
            .scenes
            .get_mut(&SceneKey::solar_system(SYSTEM))
            .unwrap()
            .pilots
            .get_mut(&target_session)
            .unwrap();
        target.ship.position = eve_destiny::Vec3::new(11_000.0, 0.0, 0.0);
        target.ship.course = crate::ship::Course::Stop;
        target.ship.velocity = eve_destiny::Vec3::new(0.0, 0.0, 0.0);
        target.ship.speed_fraction = 0.0;
    }

    let base = crate::scene::Scene::new(std::sync::Arc::new(big_station()));
    let placement = crate::scene::tests::structure_placement(&base, NOON);
    let structure_id = placement.structure_id;
    simulation.handle(Message::PlaceStructure(Box::new(placement)), NOON).unwrap();
    simulation
        .handle(
            Message::ControlStructure {
                session_id: SESSION,
                solar_system_id: SYSTEM,
                structure_id,
                character_id: spec().character_id,
                active: true,
                control_lease_generation: 1,
            },
            NOON,
        )
        .unwrap();
    simulation.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();

    let mut structure_spec = spec();
    structure_spec.ship_id = structure_id;
    structure_spec.max_target_range = 100_000.0;
    structure_spec.max_locked_targets = 5;
    structure_spec.scan_resolution = 1.0e9;
    structure_spec.capacitor_capacity = 100.0;
    structure_spec.capacitor_recharge_s = 1.0e9;
    structure_spec.modules = vec![
        crate::ship::ModuleSpec { item_id: 88, type_id: 21857, flag: 27, bank_master_id: 0 },
        crate::ship::ModuleSpec { item_id: 90, type_id: 35_921, flag: 28, bank_master_id: 0 },
    ];
    simulation
        .handle(
            Message::ShipSpec {
                charge_gj: None,
                drone_weapons: vec![],
                session_id: SESSION,
                ship: Box::new(structure_spec),
            },
            NOON,
        )
        .unwrap();

    let mut effect = afterburner(88);
    effect.effect_id = 302;
    effect.fx = "effects.EnergyNeutralizer".to_string();
    effect.target_id = target_id;
    effect.action = Some(crate::modules::Action::Remote {
        what: crate::modules::Remote::Neutralize { amount: 20.0, signature_resolution: 0.0 },
        reach: crate::modules::Reach { optimal: 100_000.0, falloff: 0.0 },
        when: crate::modules::Applies::CycleStart,
        jam: "ewEnergyNeut".to_string(),
    });
    let refused = simulation
        .handle(Message::Activate { session_id: SESSION, effect: Box::new(effect.clone()) }, NOON + SECOND)
        .unwrap();
    assert!(refused.iter().any(|message| matches!(message,
        Message::Refused { session_id, command: 17, reason }
            if *session_id == SESSION && reason == "TARGET_NOT_LOCKED")));

    assert!(simulation.scenes[&SceneKey::solar_system(SYSTEM)].pilots.contains_key(&target_session));
    assert_eq!(
        simulation.scenes[&SceneKey::solar_system(SYSTEM)].pilots[&target_session].ship.spec.ship_id,
        target_id
    );
    assert!(
        simulation.scenes[&SceneKey::solar_system(SYSTEM)].subject(target_id, NOON + 100 * SECOND).is_some()
    );
    let lock_at = NOON + 100 * SECOND;
    let lock_out = simulation
        .handle(Message::Command { session_id: SESSION, command: 10, args: vec![target_id as f64] }, lock_at)
        .unwrap();
    assert!(
        !lock_out.iter().any(|out| matches!(out, Message::Refused { .. } | Message::TargetRefused { .. })),
        "{lock_out:?}"
    );
    let activation_at = lock_at + 1_000 * SECOND;
    let settled = simulation.scenes.get_mut(&SceneKey::solar_system(SYSTEM)).unwrap().poll(activation_at);
    assert!(
        simulation.scenes[&SceneKey::solar_system(SYSTEM)].locked_by(SESSION).contains(&target_id),
        "{lock_out:?} {settled:?}"
    );
    let source_position =
        simulation.scenes[&SceneKey::solar_system(SYSTEM)].structure_body(structure_id).unwrap().position;
    simulation
        .scenes
        .get_mut(&SceneKey::solar_system(SYSTEM))
        .unwrap()
        .pilots
        .get_mut(&target_session)
        .unwrap()
        .ship
        .position =
        eve_destiny::Vec3::new(source_position.x + 61_000.0, source_position.y, source_position.z);

    let mut out_of_range = effect.clone();
    out_of_range.module_id = 89;
    if let Some(crate::modules::Action::Remote { reach, .. }) = out_of_range.action.as_mut() {
        reach.optimal = 1.0;
        reach.falloff = 0.0;
    }
    let range_refused = simulation
        .handle(Message::Activate { session_id: SESSION, effect: Box::new(out_of_range) }, activation_at)
        .unwrap();
    assert!(range_refused.iter().any(|message| matches!(message,
        Message::TargetRefused { session_id, command: 17, reason, .. }
            if *session_id == SESSION && reason == "TARGET_OUT_OF_RANGE")));

    let before = simulation.scenes[&SceneKey::solar_system(SYSTEM)].pilots[&target_session]
        .modules
        .capacitor
        .as_ref()
        .unwrap()
        .charge_at(activation_at);
    let started = simulation
        .handle(Message::Activate { session_id: SESSION, effect: Box::new(effect) }, activation_at)
        .unwrap();
    assert!(started.contains(&Message::Accepted { session_id: SESSION, command: 17, at: activation_at }));
    let after = simulation.scenes[&SceneKey::solar_system(SYSTEM)].pilots[&target_session]
        .modules
        .capacitor
        .as_ref()
        .unwrap()
        .charge_at(activation_at);
    assert!((before - after - 20.0).abs() < 1e-6, "the locked target loses capacitor: {before} -> {after}");
    assert!(
        (simulation.scenes[&SceneKey::solar_system(SYSTEM)].structure_modules[&structure_id]
            .modules
            .capacitor
            .as_ref()
            .unwrap()
            .charge_at(activation_at)
            - 95.0)
            .abs()
            < 1e-6
    );

    let offlined = simulation
        .handle(Message::ModuleOffline { session_id: SESSION, module_id: 88 }, activation_at + SECOND)
        .unwrap();
    assert!(offlined.iter().any(|message| matches!(message,
        Message::ModuleEnded { session_id, module_id, .. }
            if *session_id == SESSION && *module_id == 88)));
    assert!(
        !simulation.scenes[&SceneKey::solar_system(SYSTEM)].structure_modules[&structure_id]
            .modules
            .running_effects()
            .any(|(effect, _)| effect.module_id == 88)
    );

    let mut launcher = afterburner(90);
    launcher.module_type = 35_921;
    launcher.effect_id = 101;
    launcher.fx = "effects.MissileDeployment".to_string();
    launcher.duration_ms = 1_500.0;
    launcher.repeat = 2;
    launcher.target_id = target_id;
    launcher.turret = Some(crate::weapons::Turret {
        weapon_type_id: 35_921,
        fx: "effects.MissileDeployment".to_string(),
        raw_damage: [0.0, 0.0, 38.115, 0.0],
        optimal_range: 100_000.0,
        falloff: 0.0,
        tracking_speed: 0.0,
        signature_resolution: 40_000.0,
        charge: Some(crate::weapons::Charge {
            type_id: 37_844,
            flag: 27,
            rounds: 2,
            per_cycle: 1,
            reloads: false,
            crystal_wear: None,
        }),
        missile: Some(crate::missiles::Missile {
            charge_type_id: 37_844,
            group_id: 1_546,
            name: "Standup XL Cruise Missile".to_string(),
            radius: 300.0,
            mass: 100.0,
            agility: 5.22,
            hit_points: 90.0,
            max_velocity: 10_000.0,
            flight_time_ms: 10_000.0,
            explosion_radius: 300.0,
            explosion_velocity: 1.0e9,
            damage_reduction_factor: 0.5,
            damage_reduction_sensitivity: crate::missiles::DEFAULT_REDUCTION_SENSITIVITY,
            dot: None,
        }),
        spool: None,
        aoe: None,
        arc: None,
        requires_gunnery: false,
    });
    let fired = simulation
        .handle(Message::Activate { session_id: SESSION, effect: Box::new(launcher) }, activation_at)
        .unwrap();
    assert!(fired.contains(&Message::Accepted { session_id: SESSION, command: 17, at: activation_at }));
    assert!(fired.iter().any(|message| matches!(message,
        Message::ChargeSpent { session_id, module_id, .. }
            if *session_id == SESSION && *module_id == 90)));
    assert!(
        simulation.scenes[&SceneKey::solar_system(SYSTEM)].missiles.values().any(|missile| missile
            .shooter
            .ship_id
            == structure_id
            && missile.target == target_id)
    );
}

fn structure_deposit_sim() -> (Sim, crate::link::StructurePlacement) {
    let mut simulation = undocked();
    let scene = &simulation.scenes[&SceneKey::solar_system(SYSTEM)];
    let ship = &scene.pilots[&SESSION].ship;
    let mut placement = crate::scene::tests::structure_placement(scene, NOON);
    placement.position =
        [ship.position.x + placement.radius + ship.spec.radius + 2_500.0, ship.position.y, ship.position.z];
    simulation.handle(Message::PlaceStructure(Box::new(placement.clone())), NOON).unwrap();
    (simulation, placement)
}

#[test]
fn a_destroyed_retained_hull_releases_into_a_real_capsule_respawn_context() {
    let (mut simulation, placement) = structure_deposit_sim();
    let old_ship_id = spec().ship_id;
    simulation.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    simulation
        .handle(
            Message::ControlStructure {
                session_id: SESSION,
                solar_system_id: SYSTEM,
                structure_id: placement.structure_id,
                character_id: spec().character_id,
                active: true,
                control_lease_generation: 1,
            },
            NOON,
        )
        .unwrap();
    simulation
        .handle(Message::Destroy { ship_id: old_ship_id, credit: Default::default() }, NOON + SECOND)
        .unwrap();
    assert_eq!(
        simulation.scenes[&SceneKey::solar_system(SYSTEM)].controlled_structure_id(SESSION),
        Some(placement.structure_id)
    );
    let released = simulation
        .handle(
            Message::ControlStructure {
                session_id: SESSION,
                solar_system_id: SYSTEM,
                structure_id: 0,
                character_id: 0,
                active: false,
                control_lease_generation: 2,
            },
            NOON + 2 * SECOND,
        )
        .unwrap();
    assert!(released.iter().any(|message| matches!(
        message,
        Message::Accepted { session_id: SESSION, command: crate::link::COMMAND_STRUCTURE_CONTROL, .. }
    )));
    // A refused/undelivered capsule spawn restores control before the client retries.
    simulation
        .handle(
            Message::ControlStructure {
                session_id: SESSION,
                solar_system_id: SYSTEM,
                structure_id: placement.structure_id,
                character_id: spec().character_id,
                active: true,
                control_lease_generation: 1,
            },
            NOON + 2 * SECOND,
        )
        .unwrap();
    simulation
        .handle(
            Message::ControlStructure {
                session_id: SESSION,
                solar_system_id: SYSTEM,
                structure_id: 0,
                character_id: 0,
                active: false,
                control_lease_generation: 2,
            },
            NOON + 2 * SECOND,
        )
        .unwrap();
    let mut capsule = spec();
    capsule.ship_id = old_ship_id + 1000;
    capsule.type_id = 670;
    capsule.group_id = 29;
    let capsule_id = capsule.ship_id;
    let respawned = simulation
        .handle(
            Message::Respawn {
                session_id: SESSION,
                ship: Box::new(capsule),
                position: [12300.0, 45600.0, 78900.0],
                direction: [0.0, 1.0, 0.0],
            },
            NOON + 3 * SECOND,
        )
        .unwrap();
    assert!(
        respawned
            .iter()
            .any(|message| matches!(message, Message::EnterReply { session_id: SESSION, outcome: Ok(..) })),
        "{respawned:?}"
    );
    assert_eq!(
        simulation.scenes[&SceneKey::solar_system(SYSTEM)].pilots[&SESSION].ship.spec.ship_id,
        capsule_id
    );
    assert!(!simulation.scenes[&SceneKey::solar_system(SYSTEM)].controlled_structures.contains_key(&SESSION));
    assert_eq!(simulation.sessions.get(&SESSION), Some(&SceneKey::solar_system(SYSTEM)));
}

fn structure_deposit_query(simulation: &mut Sim, structure_id: i64, ship_id: i64) -> Vec<Message> {
    simulation
        .handle(
            Message::Command {
                session_id: SESSION,
                command: crate::link::COMMAND_MEASURE,
                args: vec![structure_id as f64, ship_id as f64],
            },
            NOON,
        )
        .unwrap()
}

#[test]
fn structure_deposit_measure_uses_actual_surfaces_and_preserves_the_one_argument_path() {
    let (mut simulation, mut placement) = structure_deposit_sim();
    let structure_id = placement.structure_id;
    let ship_id = spec().ship_id;
    assert_eq!(
        structure_deposit_query(&mut simulation, structure_id, ship_id),
        [Message::Measured { session_id: SESSION, command: 20, distance: Some(2_500.0) }]
    );

    simulation
        .scenes
        .get_mut(&SceneKey::solar_system(SYSTEM))
        .unwrap()
        .pilots
        .get_mut(&SESSION)
        .unwrap()
        .ship
        .spec
        .radius += 100.0;
    assert_eq!(
        structure_deposit_query(&mut simulation, structure_id, ship_id),
        [Message::Measured { session_id: SESSION, command: 20, distance: Some(2_400.0) }]
    );

    simulation.handle(Message::RemoveStructure { structure_id }, NOON).unwrap();
    placement.position[0] += 1_000.0;
    placement.radius += 500.0;
    simulation.handle(Message::PlaceStructure(Box::new(placement)), NOON).unwrap();
    assert_eq!(
        structure_deposit_query(&mut simulation, structure_id, ship_id),
        [Message::Measured { session_id: SESSION, command: 20, distance: Some(2_900.0) }]
    );

    let can = 1_050_000_000_002;
    simulation.handle(can_placement(can), NOON).unwrap();
    let old_measure = simulation
        .handle(Message::Command { session_id: SESSION, command: 20, args: vec![can as f64] }, NOON)
        .unwrap();
    // The ship radius was increased by 100 m above; the one-argument path also measures hull surfaces.
    assert!(
        matches!(old_measure.as_slice(),
        [Message::Measured { session_id: SESSION, command: 20, distance: Some(distance) }]
            if (*distance - 114.0).abs() < 1e-3),
        "{old_measure:?}"
    );
    assert_eq!(
        simulation
            .handle(
                Message::Command { session_id: SESSION, command: 20, args: vec![structure_id as f64] },
                NOON
            )
            .unwrap(),
        [Message::Measured { session_id: SESSION, command: 20, distance: None }]
    );
}

#[test]
fn structure_deposit_measure_supports_point_anchors_without_sde_radius() {
    let (mut simulation, mut placement) = structure_deposit_sim();
    let structure_id = placement.structure_id;
    let ship_id = spec().ship_id;
    let ship = &simulation.scenes[&SceneKey::solar_system(SYSTEM)].pilots[&SESSION].ship;
    let expected = placement.position[0] - ship.position.x - ship.spec.radius;
    placement.radius = 0.0;
    simulation.handle(Message::RemoveStructure { structure_id }, NOON).unwrap();
    simulation.handle(Message::PlaceStructure(Box::new(placement)), NOON).unwrap();

    let measured = structure_deposit_query(&mut simulation, structure_id, ship_id);
    assert!(
        matches!(measured.as_slice(), [Message::Measured { distance: Some(distance), .. }] if (*distance - expected).abs() < 1e-3),
        "{measured:?}"
    );
}

#[test]
fn structure_deposit_measure_refuses_missing_nonlocal_cloaked_warping_and_observer_ships() {
    let (mut simulation, placement) = structure_deposit_sim();
    let structure_id = placement.structure_id;
    let ship_id = spec().ship_id;
    let refusal =
        |reason: &str| vec![Message::Refused { session_id: SESSION, command: 20, reason: reason.into() }];
    assert_eq!(
        structure_deposit_query(&mut simulation, structure_id + 1, ship_id),
        refusal("STRUCTURE_NOT_FOUND")
    );
    assert_eq!(structure_deposit_query(&mut simulation, STATION, ship_id), refusal("STRUCTURE_NOT_FOUND"));
    assert_eq!(
        structure_deposit_query(&mut simulation, structure_id, ship_id + 1),
        refusal("NOT_LOCAL_SHIP")
    );

    for cloak in [crate::visibility::CloakState::Cloaking, crate::visibility::CloakState::Cloaked] {
        simulation
            .scenes
            .get_mut(&SceneKey::solar_system(SYSTEM))
            .unwrap()
            .pilots
            .get_mut(&SESSION)
            .unwrap()
            .cloak = cloak;
        assert_eq!(structure_deposit_query(&mut simulation, structure_id, ship_id), refusal("CLOAKED"));
    }
    let pilot =
        simulation.scenes.get_mut(&SceneKey::solar_system(SYSTEM)).unwrap().pilots.get_mut(&SESSION).unwrap();
    pilot.cloak = crate::visibility::CloakState::Uncloaked;
    let destination = Vec3::new(pilot.ship.position.x + 1.0e12, pilot.ship.position.y, pilot.ship.position.z);
    pilot.flight = Some(crate::flight::Flight::begin(NOON, destination, 0.0));
    assert_eq!(structure_deposit_query(&mut simulation, structure_id, ship_id), refusal("IN_WARP"));

    let pilot =
        simulation.scenes.get_mut(&SceneKey::solar_system(SYSTEM)).unwrap().pilots.get_mut(&SESSION).unwrap();
    pilot.ship.direction = Vec3::new(1.0, 0.0, 0.0);
    pilot.ship.velocity = Vec3::new(pilot.ship.spec.max_velocity, 0.0, 0.0);
    pilot.ship.speed_fraction = 1.0;
    let mut flight = crate::flight::Flight::begin(NOON - SECOND, destination, 0.0);
    flight.advance(&mut pilot.ship, NOON - SECOND, NOON);
    assert!(flight.is_warping(), "the regression reaches actual warp");
    pilot.flight = Some(flight);
    assert_eq!(structure_deposit_query(&mut simulation, structure_id, ship_id), refusal("IN_WARP"));
    simulation
        .scenes
        .get_mut(&SceneKey::solar_system(SYSTEM))
        .unwrap()
        .pilots
        .get_mut(&SESSION)
        .unwrap()
        .flight = None;

    simulation
        .handle(
            Message::ControlStructure {
                session_id: SESSION,
                solar_system_id: SYSTEM,
                structure_id,
                character_id: spec().character_id,
                active: true,
                control_lease_generation: 1,
            },
            NOON,
        )
        .unwrap();
    assert_eq!(structure_deposit_query(&mut simulation, structure_id, ship_id), refusal("NO_SHIP_IN_SPACE"));

    for args in [
        vec![0.0, ship_id as f64],
        vec![-1.0, ship_id as f64],
        vec![structure_id as f64, 0.0],
        vec![structure_id as f64, -1.0],
        vec![1.5, ship_id as f64],
        vec![f64::NAN, ship_id as f64],
        vec![structure_id as f64, f64::INFINITY],
        vec![structure_id as f64, 9_007_199_254_740_992.0],
        vec![structure_id as f64, ship_id as f64, 1.0],
    ] {
        assert_eq!(
            simulation.handle(Message::Command { session_id: SESSION, command: 20, args }, NOON).unwrap(),
            refusal("UNKNOWN_COMMAND")
        );
    }
}

#[test]
fn docked_structure_control_dispatches_bind_updates_detach_and_leave() {
    let mut simulation = sim();
    let base = crate::scene::Scene::new(std::sync::Arc::new(big_station()));
    let placement = crate::scene::tests::structure_placement(&base, NOON);
    let structure_id = placement.structure_id;
    let mut changed_status = placement.status.clone();
    changed_status.state += 1;
    simulation.handle(Message::PlaceStructure(Box::new(placement)), NOON).unwrap();
    assert!(
        simulation.scenes.contains_key(&SceneKey::solar_system(SYSTEM)),
        "a structures-only scene is retained"
    );

    let observer = 71;
    let missing = simulation
        .handle(
            Message::ControlStructure {
                session_id: observer,
                solar_system_id: SYSTEM,
                structure_id: structure_id + 1,
                character_id: spec().character_id,
                active: true,
                control_lease_generation: 1,
            },
            NOON,
        )
        .unwrap();
    assert!(missing.iter().any(|message| matches!(message,
        Message::Refused { session_id, command, reason }
            if *session_id == observer && *command == crate::link::COMMAND_STRUCTURE_CONTROL && reason.as_str() == "STRUCTURE_NOT_FOUND")));

    simulation.handle(enter(SESSION, STATION, SYSTEM), NOON + SECOND).unwrap();
    simulation.handle(Message::Bind { session_id: SESSION }, NOON + SECOND).unwrap();
    let owner_attached = simulation
        .handle(
            Message::ControlStructure {
                session_id: SESSION,
                solar_system_id: SYSTEM,
                structure_id,
                character_id: spec().character_id,
                active: true,
                control_lease_generation: 1,
            },
            NOON + 2 * SECOND,
        )
        .unwrap();
    assert!(owner_attached.iter().any(|message| matches!(message,
        Message::Accepted { session_id, command, .. }
            if *session_id == SESSION && *command == crate::link::COMMAND_STRUCTURE_CONTROL)));
    assert!(!simulation.scenes[&SceneKey::solar_system(SYSTEM)].pilots.contains_key(&SESSION));
    assert!(simulation.scenes[&SceneKey::solar_system(SYSTEM)].unpiloted.contains_key(&spec().ship_id));

    let attached = simulation
        .handle(
            Message::ControlStructure {
                session_id: observer,
                solar_system_id: SYSTEM,
                structure_id,
                character_id: 9002,
                active: true,
                control_lease_generation: 2,
            },
            NOON + 3 * SECOND,
        )
        .unwrap();
    assert!(attached.iter().any(|message| matches!(message,
        Message::Accepted { session_id, command, .. }
            if *session_id == observer && *command == crate::link::COMMAND_STRUCTURE_CONTROL)));
    assert_eq!(simulation.sessions.get(&observer), Some(&SceneKey::solar_system(SYSTEM)));
    assert_eq!(
        simulation.sessions.get(&SESSION),
        Some(&SceneKey::solar_system(SYSTEM)),
        "transferring control restores the previous pilot mapping"
    );
    assert!(simulation.scenes[&SceneKey::solar_system(SYSTEM)].pilots.contains_key(&SESSION));
    assert!(!simulation.scenes[&SceneKey::solar_system(SYSTEM)].pilots.contains_key(&observer));

    let bound = simulation.handle(Message::Bind { session_id: observer }, NOON + 3 * SECOND).unwrap();
    assert_eq!(&names(&bound)[..3], ["OnSetTimeDilation", "DoSimClockRebase", "DoDestinyUpdate"]);
    let actions = destiny_actions(&bound[2]);
    let (first, args) = &actions[0];
    assert_eq!(first, "SetState");
    assert_eq!(object_field(&args[0], "ego").and_then(wire_integer), Some(structure_id));
    let Some(Value::Buffer(balls)) = object_field(&args[0], "state") else { panic!("no balls") };
    assert!(balls.windows(8).any(|bytes| bytes == structure_id.to_le_bytes()));
    let Some(Value::List(slims)) = object_field(&args[0], "slims") else { panic!("no slims") };
    assert_eq!(
        slims
            .iter()
            .filter(|s| object_field(s, "itemID").and_then(wire_integer) == Some(structure_id))
            .count(),
        1
    );
    assert!(matches!(
        bound.last(),
        Some(Message::Accepted { command: crate::link::COMMAND_BIND_BALLPARK, .. })
    ));
    let snapshot =
        simulation.handle(Message::UpdateState { session_id: observer }, NOON + 3 * SECOND).unwrap();
    assert!(names(&snapshot).iter().any(|name| name == "DoDestinyUpdate"));
    let updated = simulation
        .handle(
            Message::SetStructureState { solar_system_id: SYSTEM, structure_id, status: changed_status },
            NOON + 3 * SECOND,
        )
        .unwrap();
    assert!(names(&updated).iter().any(|name| name == "DoDestinyUpdate"));

    let detached = simulation
        .handle(
            Message::ControlStructure {
                session_id: observer,
                solar_system_id: SYSTEM,
                structure_id: 0,
                character_id: 0,
                active: false,
                control_lease_generation: 3,
            },
            NOON + 4 * SECOND,
        )
        .unwrap();
    assert!(detached.iter().any(|message| matches!(message,
        Message::Accepted { session_id, command, .. }
            if *session_id == observer && *command == crate::link::COMMAND_STRUCTURE_CONTROL)));
    assert!(simulation.scenes[&SceneKey::solar_system(SYSTEM)].controlled_structure_id(observer).is_none());
    assert!(!simulation.sessions.contains_key(&observer));
    let repeated_detach = simulation
        .handle(
            Message::ControlStructure {
                session_id: observer,
                solar_system_id: SYSTEM,
                structure_id: 0,
                character_id: 0,
                active: false,
                control_lease_generation: 4,
            },
            NOON + 4 * SECOND,
        )
        .unwrap();
    assert!(repeated_detach.iter().any(|message| matches!(message,
        Message::Refused { session_id, command, reason }
            if *session_id == observer && *command == crate::link::COMMAND_STRUCTURE_CONTROL && reason.as_str() == "CONTROL_STRUCTURE_NOT_ACTIVE")));

    simulation
        .handle(
            Message::ControlStructure {
                session_id: observer,
                solar_system_id: SYSTEM,
                structure_id,
                character_id: spec().character_id,
                active: true,
                control_lease_generation: 5,
            },
            NOON + 5 * SECOND,
        )
        .unwrap();
    simulation.handle(Message::Bind { session_id: observer }, NOON + 5 * SECOND).unwrap();
    simulation.handle(Message::Leave { session_id: observer, why: 0 }, NOON + 6 * SECOND).unwrap();
    assert!(simulation.scenes[&SceneKey::solar_system(SYSTEM)].controlled_structure_id(observer).is_none());
    assert!(!simulation.sessions.contains_key(&observer));
    assert!(
        simulation.scenes.contains_key(&SceneKey::solar_system(SYSTEM)),
        "leaving the observer does not discard the structure"
    );

    simulation
        .handle(
            Message::ControlStructure {
                session_id: observer,
                solar_system_id: SYSTEM,
                structure_id,
                character_id: spec().character_id,
                active: true,
                control_lease_generation: 6,
            },
            NOON + 7 * SECOND,
        )
        .unwrap();
    simulation.handle(Message::Bind { session_id: observer }, NOON + 7 * SECOND).unwrap();
    let removed = simulation.handle(Message::RemoveStructure { structure_id }, NOON + 8 * SECOND).unwrap();
    assert!(names(&removed).iter().any(|name| name == "DoDestinyUpdate"));
    assert!(simulation.scenes[&SceneKey::solar_system(SYSTEM)].structure_index(structure_id).is_none());
    assert!(simulation.scenes[&SceneKey::solar_system(SYSTEM)].controlled_structure_id(observer).is_none());
    assert!(!simulation.sessions.contains_key(&observer));
}

#[test]
fn a_spawned_npc_remains_registered_until_its_retained_scene_is_discarded() {
    let (mut sim, placement) = structure_deposit_sim();
    let scene = SceneKey::solar_system(SYSTEM);
    let npc_id = 980_050_000_002;
    let Message::Spawn(mut request) = spawn(6, SYSTEM, npc_id, beside_the_player(&mut sim)) else {
        unreachable!()
    };
    request.behavior = "belt rat".into();
    let spawned = sim.handle(Message::Spawn(request), NOON).unwrap();
    let Some(Message::SpawnReply { outcome: Ok(npc_session), .. }) = spawned.first() else {
        panic!("spawn failed: {spawned:?}");
    };
    let removed = Message::DamageableEntityRemoved { solar_system_id: SYSTEM, entity_id: npc_id };
    let left = sim.handle(Message::Leave { session_id: SESSION, why: 1 }, NOON).unwrap();
    assert!(!left.contains(&removed));
    assert_eq!(sim.scenes[&scene].session_of(npc_id), Some(*npc_session));

    sim.handle(enter(SESSION, STATION, SYSTEM), NOON + SECOND).unwrap();
    assert_eq!(sim.scenes[&scene].session_of(npc_id), Some(*npc_session));
    sim.handle(Message::RemoveStructure { structure_id: placement.structure_id }, NOON + SECOND).unwrap();
    let left = sim.handle(Message::Leave { session_id: SESSION, why: 1 }, NOON + SECOND).unwrap();
    assert!(left.contains(&removed));
    assert!(!sim.scenes.contains_key(&scene));
}

#[test]
fn unloading_a_public_scene_reports_live_npcs_even_without_a_damageable_registration() {
    use crate::scene::tests::{ARRIVAL_GATE, NEAR_GATE};

    let scene = SceneKey::solar_system(SYSTEM);
    let npc_id = 980_050_000_002;
    for jump in [false, true] {
        let mut sim = gated_sim();
        sim.handle(enter(SESSION, STATION, SYSTEM), NOON).unwrap();
        let position = beside_the_player(&mut sim);
        let spawned = sim.handle(spawn(6, SYSTEM, npc_id, position), NOON).unwrap();
        assert!(matches!(spawned.first(), Some(Message::SpawnReply { outcome: Ok(_), .. })));

        // Keep the NPC in space but omit it from the damageable registry.
        let resident = sim.scenes.get_mut(&scene).unwrap();
        assert!(resident.sim_damageable_entities.remove(&npc_id));
        assert!(resident.session_of(npc_id).is_some());

        let messages = if jump {
            sim.handle(jump_command(NEAR_GATE, ARRIVAL_GATE), NOON).unwrap();
            sim.poll(NOON + 4 * SECOND)
        } else {
            sim.handle(Message::Leave { session_id: SESSION, why: 1 }, NOON).unwrap()
        };

        assert!(!sim.scenes.contains_key(&scene), "scene survived unload (jump={jump})");
        let removed = Message::DamageableEntityRemoved { solar_system_id: SYSTEM, entity_id: npc_id };
        assert_eq!(
            messages.iter().filter(|message| **message == removed).count(),
            1,
            "expected one removal, got {messages:?} (jump={jump})"
        );
        assert!(
            !messages
                .iter()
                .any(|message| matches!(message, Message::Destroyed { ship_id, .. } if *ship_id == npc_id))
        );
    }
}

#[test]
fn sim_damageable_profile_messages_round_trip_through_scene_removal() {
    let mut simulation = undocked();
    let entity_id = 77_777_777;
    let upsert = simulation
        .scenes
        .get_mut(&SceneKey::solar_system(SYSTEM))
        .unwrap()
        .publish_sim_damageable_entity(entity_id, 12_345, 90_001, 90_001, 0, 0);
    assert_eq!(
        Sim::out_message(upsert),
        Message::DamageableEntityUpserted {
            solar_system_id: SYSTEM,
            entity_id,
            type_id: 12_345,
            owner_id: 90_001,
            corporation_id: 90_001,
            alliance_id: 0,
            war_faction_id: 0,
        }
    );

    let removed = simulation.handle(Message::Leave { session_id: SESSION, why: 1 }, NOON).unwrap();
    assert!(removed.contains(&Message::DamageableEntityRemoved { solar_system_id: SYSTEM, entity_id }));
    assert!(
        !simulation.scenes.contains_key(&SceneKey::solar_system(SYSTEM)),
        "the empty Scene is discarded after lifecycle cleanup"
    );
}

#[test]
fn tether_protocol62_frames_round_trip_in_little_endian_with_standard_bool() {
    let policy = Message::TetherPolicy {
        session_id: 7,
        blocked_for_ms: 1_500,
        lease_ms: 5_000,
        candidates: vec![
            crate::link::TetherCandidate { structure_id: 1_040_000_000_001, range: 10_000.0 },
            crate::link::TetherCandidate { structure_id: 1_040_000_000_002, range: 20_000.0 },
        ],
    };
    let frame = policy.encode();
    assert_eq!(u32::from_le_bytes(frame[..4].try_into().unwrap()), 61);
    assert_eq!(frame[4], 80);
    assert_eq!(&frame[5..13], &7_u64.to_le_bytes());
    assert_eq!(&frame[13..21], &1_500_u64.to_le_bytes());
    assert_eq!(&frame[21..29], &5_000_u64.to_le_bytes());
    assert_eq!(&frame[29..33], &2_u32.to_le_bytes());
    assert_eq!(&frame[33..41], &1_040_000_000_001_u64.to_le_bytes());
    assert_eq!(&frame[41..49], &10_000_f64.to_le_bytes());
    assert_eq!(Message::decode(&frame[4..]).unwrap(), policy);
    let changed = Message::TetherChanged {
        session_id: 7,
        previous_structure_id: 0,
        structure_id: 1_040_000_000_001,
        repairing: true,
    };
    let frame = changed.encode();
    assert_eq!(u32::from_le_bytes(frame[..4].try_into().unwrap()), 26);
    assert_eq!(frame[4], 81);
    assert_eq!(frame[29], 1);
    assert_eq!(Message::decode(&frame[4..]).unwrap(), changed);
    let mut invalid = frame[4..].to_vec();
    *invalid.last_mut().unwrap() = 2;
    assert!(matches!(Message::decode(&invalid), Err(crate::link::DecodeError::BadValue("tether repairing"))));
}

#[test]
fn tether_codec_rejects_nonpositive_nonfinite_ranges_truncation_and_trailing_bytes() {
    for range in [0.0, -1.0, f64::NAN, f64::INFINITY, f64::NEG_INFINITY] {
        let frame = Message::TetherPolicy {
            session_id: SESSION,
            blocked_for_ms: 0,
            lease_ms: 10,
            candidates: vec![crate::link::TetherCandidate { structure_id: 1, range }],
        }
        .encode();
        assert!(matches!(
            Message::decode(&frame[4..]),
            Err(crate::link::DecodeError::BadValue("tether range"))
        ));
    }
    let policy = Message::TetherPolicy {
        session_id: SESSION,
        blocked_for_ms: 0,
        lease_ms: 10,
        candidates: Vec::new(),
    };
    let frame = policy.encode();
    let mut malformed = frame[4..].to_vec();
    malformed[25..29].copy_from_slice(&u32::MAX.to_le_bytes());
    assert_eq!(Message::decode(&malformed), Err(crate::link::DecodeError::Truncated));
    let mut trailing = frame[4..].to_vec();
    trailing.push(0);
    assert_eq!(Message::decode(&trailing), Err(crate::link::DecodeError::Trailing));
}

#[test]
fn tether_host_policy_dispatches_to_the_real_scene_and_transitions_return_to_the_host() {
    let mut simulation = undocked();
    let placement =
        crate::scene::tests::structure_placement(&simulation.scenes[&SceneKey::solar_system(SYSTEM)], NOON);
    let structure_id = placement.structure_id;
    let position = [placement.position[0] + placement.radius + spec().radius + 500.0, 0.0, 0.0];
    simulation.handle(Message::PlaceStructure(Box::new(placement)), NOON).unwrap();
    let pilot =
        simulation.scenes.get_mut(&SceneKey::solar_system(SYSTEM)).unwrap().pilots.get_mut(&SESSION).unwrap();
    pilot.ship.position = eve_destiny::Vec3::new(position[0], position[1], position[2]);
    pilot.ship.velocity = eve_destiny::Vec3::ZERO;
    pilot.ship.speed_fraction = 0.0;
    pilot.ship.course = crate::ship::Course::Stop;
    pilot.protected_until = NOON;
    let policy = Message::TetherPolicy {
        session_id: SESSION,
        blocked_for_ms: 0,
        lease_ms: 1_000,
        candidates: vec![crate::link::TetherCandidate { structure_id, range: 1_000.0 }],
    };
    assert_eq!(
        simulation.handle(policy.clone(), NOON).unwrap(),
        [Message::TetherChanged {
            session_id: SESSION,
            previous_structure_id: 0,
            structure_id,
            repairing: false
        },]
    );
    assert!(simulation.handle(policy, NOON).unwrap().is_empty());
    let expired = simulation.poll(NOON + SECOND);
    assert!(expired.iter().any(|message| matches!(message,
        Message::TetherChanged { session_id: SESSION, previous_structure_id, structure_id: 0, repairing: false }
        if *previous_structure_id == structure_id)));
    let wrong_direction = simulation
        .handle(
            Message::TetherChanged {
                session_id: SESSION,
                previous_structure_id: 0,
                structure_id,
                repairing: false,
            },
            NOON,
        )
        .unwrap_err();
    assert!(wrong_direction.0.contains("kind 81"));
}
