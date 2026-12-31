use super::*;

fn loot(scene: SceneKey, id: i64) -> crate::link::WreckPlacement {
    crate::link::WreckPlacement {
        scene,
        wreck_id: id,
        group_id: 12,
        kind: crate::wreck::WreckKind { type_id: 23, name: "Cargo Container".to_string(), graphic_id: None },
        position: [100.0, 0.0, 0.0],
        direction: [0.0, 0.0, 1.0],
        radius: 14.0,
        launcher_id: 0,
        credit: crate::death::Credit { character_id: 140_000_342, ..Default::default() },
        is_empty: false,
        loot_fleet_id: 0,
        anchor: crate::link::ContainerAnchor::Unspecified,
        persistent: false,
    }
}

fn cleanup(scene: SceneKey, npcs: &[i64], items: &[i64]) -> Message {
    Message::RemoveAbyssalScene {
        request_id: 99,
        scene,
        settled_npc_ids: npcs.to_vec(),
        settled_loot_ids: items.to_vec(),
    }
}

#[test]
fn abyssal_room_transfer_loses_left_behind_drones_after_all_participants_leave() {
    let mut sim = sim();
    let source = SceneKey { location_id: SYSTEM, instance_id: 889, room_index: 1 };
    let destination = SceneKey { room_index: 2, ..source };
    for scene in [source, destination] {
        ensure_abyssal(&mut sim, scene, NOON, 75_000.0, 0.0);
    }
    let ship_id = 8_890_001;
    let other_ship_id = 8_890_002;
    let drone_id = 8_890_003;
    let cache_id = 8_890_004;
    sim.handle(abyssal_enter(SESSION, source, ship_id, [0.0; 3]), NOON).unwrap();
    sim.handle(abyssal_enter(SESSION + 1, source, other_ship_id, [10_000.0, 0.0, 0.0]), NOON).unwrap();
    sim.handle(
        Message::EnsureAbyssalRewardCache {
            request_id: 1,
            cache: Box::new(abyssal_reward_cache(cache_id, source, [20_000.0, 0.0, 0.0])),
        },
        NOON,
    )
    .unwrap();

    let mut drone = spec();
    drone.ship_id = drone_id;
    drone.type_id = 2_185;
    let flight = crate::drones::DroneFlight {
        weapon: None,
        graphic_id: 0,
        orbit_distance: 700.0,
        attack_range: 0.0,
        cruise_fraction: 0.25,
        work: Default::default(),
        effect: None,
    };
    let (drone_session, _) =
        sim.scenes.get_mut(&source).unwrap().launch_drone(SESSION, drone, flight, NOON).unwrap();
    let probe_id = 8_890_005;
    sim.scenes.get_mut(&source).unwrap().deployables.insert(
        probe_id,
        crate::deployable::Deployable {
            id: probe_id,
            spec: crate::deployable::Spec {
                charge_type_id: 0,
                group_id: 0,
                name: "Interdiction Probe".into(),
                radius: 0.0,
            },
            role: crate::deployable::Role::WarpSource { range: 16_000.0 },
            position: eve_destiny::Vec3::ZERO,
            ends_at: NOON + 60 * SECOND,
            launcher: SESSION,
            ship_id,
            owner_id: ship_id + 1,
            corporation_id: 0,
            alliance_id: 0,
            module_id: 0,
            module_type: 0,
            watchers: Default::default(),
            slim_fields: Default::default(),
        },
    );
    let transfer = |request_id, ship_id| Message::MoveAbyssalParticipant {
        request_id,
        ship_id,
        source,
        destination,
        preserve_source_pose: false,
        session_handoff: false,
        position: [0.0; 3],
        direction: [0.0, 0.0, 1.0],
    };
    let moved = sim.handle(transfer(2, ship_id), NOON).unwrap();
    assert!(matches!(moved.last(), Some(Message::MoveAbyssalParticipantReply { outcome: Ok(()), .. })));

    let request = cleanup(source, &[], &[]);
    let busy = sim.handle(request.clone(), NOON).unwrap();
    assert!(matches!(busy.last(), Some(Message::RemoveAbyssalSceneReply { outcome: Err(reason), .. })
        if reason == "ABYSSAL_SCENE_NOT_EMPTY"));
    assert_eq!(sim.scenes[&source].session_of(other_ship_id), Some(SESSION + 1));
    assert_eq!(sim.scenes[&source].session_of(drone_id), Some(drone_session));

    let moved = sim.handle(transfer(3, other_ship_id), NOON).unwrap();
    assert!(matches!(moved.last(), Some(Message::MoveAbyssalParticipantReply { outcome: Ok(()), .. })));
    let removed = sim.handle(request.clone(), NOON).unwrap();
    assert_eq!(removed.last(), Some(&Message::RemoveAbyssalSceneReply { request_id: 99, outcome: Ok(()) }));
    let losses: Vec<_> = removed
        .iter()
        .filter_map(|message| match message {
            Message::Destroyed { ship_id, killer_ship_id, wreck_id, .. } => {
                Some((*ship_id, *killer_ship_id, *wreck_id))
            }
            _ => None,
        })
        .collect();
    assert_eq!(losses, [(drone_id, 0, 0)]);
    assert!(!sim.scenes.contains_key(&source));
    assert_eq!(sim.scenes[&destination].session_of(ship_id), Some(SESSION));
    assert_eq!(sim.scenes[&destination].session_of(other_ship_id), Some(SESSION + 1));
    assert_eq!(sim.scenes[&destination].session_of(drone_id), None);
    assert_eq!(
        sim.handle(request, NOON).unwrap(),
        [Message::RemoveAbyssalSceneReply { request_id: 99, outcome: Ok(()) }]
    );
}

#[test]
fn abyssal_confirmed_teardown_rejects_participants_and_cross_room_ids_then_removes_exact_owned_objects_without_death()
 {
    let mut sim = sim();
    let scene = SceneKey { location_id: SYSTEM, instance_id: 884, room_index: 1 };
    let other = SceneKey { room_index: 2, ..scene };
    ensure_abyssal(&mut sim, scene, NOON, 75_000.0, 0.0);
    ensure_abyssal(&mut sim, other, NOON, 75_000.0, 0.0);
    sim.handle(abyssal_spawn(1, scene, 8_840_001, [0.0; 3]), NOON).unwrap();
    sim.handle(abyssal_spawn(2, other, 8_840_002, [0.0; 3]), NOON).unwrap();
    sim.handle(
        Message::EnsureAbyssalLootContainer {
            request_id: 3,
            content_id: "12345678-1234-1234-1234-123456789abc".to_string(),
            placement: Box::new(loot(scene, 8_840_003)),
        },
        NOON,
    )
    .unwrap();
    sim.handle(abyssal_enter(SESSION, scene, 8_840_004, [10_000.0, 0.0, 0.0]), NOON).unwrap();
    let request = cleanup(scene, &[8_840_001], &[8_840_003]);
    assert_eq!(Message::decode(&request.payload()).unwrap(), request);
    assert!(
        matches!(sim.handle(request.clone(), NOON).unwrap().last(), Some(Message::RemoveAbyssalSceneReply { outcome: Err(reason), .. }) if reason == "ABYSSAL_SCENE_NOT_EMPTY")
    );
    assert!(sim.scenes[&scene].session_of(8_840_001).is_some());
    assert!(sim.scenes[&scene].wreck(8_840_003).is_some());
    sim.handle(
        Message::MoveAbyssalParticipant {
            request_id: 4,
            ship_id: 8_840_004,
            source: scene,
            destination: SceneKey::solar_system(SYSTEM),
            preserve_source_pose: false,
            session_handoff: true,
            position: [100_000.0, 0.0, 0.0],
            direction: [0.0, 0.0, 1.0],
        },
        NOON,
    )
    .unwrap();
    let wrong_room = sim.handle(cleanup(scene, &[8_840_002], &[8_840_003]), NOON).unwrap();
    assert!(
        matches!(wrong_room.last(), Some(Message::RemoveAbyssalSceneReply { outcome: Err(reason), .. }) if reason == "ABYSSAL_CLEANUP_ENTITY_SCENE_MISMATCH")
    );
    assert!(sim.scenes[&scene].session_of(8_840_001).is_some());
    let removed = sim.handle(request.clone(), NOON).unwrap();
    assert!(
        !removed.iter().any(|message| matches!(message, Message::Destroyed { .. })),
        "teardown is not a kill, and cannot award bounty or announce a room kill"
    );
    assert_eq!(removed.last(), Some(&Message::RemoveAbyssalSceneReply { request_id: 99, outcome: Ok(()) }));
    assert!(!sim.scenes.contains_key(&scene));
    assert!(sim.scenes[&other].session_of(8_840_002).is_some());
    assert!(sim.scenes[&SceneKey::solar_system(SYSTEM)].session_of(8_840_004).is_some());
    assert_eq!(
        sim.handle(request, NOON).unwrap(),
        [Message::RemoveAbyssalSceneReply { request_id: 99, outcome: Ok(()) }]
    );
}

#[test]
fn abyssal_dead_participant_is_not_hidden_by_teardown_until_its_confirmed_settlement_detach() {
    let mut sim = sim();
    let scene = SceneKey { location_id: SYSTEM, instance_id: 885, room_index: 1 };
    ensure_abyssal(&mut sim, scene, NOON, 75_000.0, 0.0);
    let ship_id = 8_850_001;
    sim.handle(abyssal_enter(SESSION, scene, ship_id, [0.0; 3]), NOON).unwrap();
    let death = sim.scenes.get_mut(&scene).unwrap().destroy(SESSION, None, NOON);
    sim.forget_the_destroyed(&death);
    assert!(sim.scenes[&scene].abyssal_participant_deaths.contains_key(&ship_id));
    assert!(
        sim.scenes[&scene].widowed.is_empty(),
        "Abyssal death must not prepare a normal capsule respawn inside the run"
    );
    assert!(
        matches!(sim.handle(cleanup(scene, &[], &[]), NOON).unwrap().last(), Some(Message::RemoveAbyssalSceneReply { outcome: Err(reason), .. }) if reason == "ABYSSAL_SCENE_NOT_EMPTY")
    );
    let detach = Message::RemoveAbyssalParticipant { request_id: 5, scene, ship_id };
    assert_eq!(
        sim.handle(detach.clone(), NOON).unwrap(),
        [Message::RemoveAbyssalParticipantReply { request_id: 5, already_absent: true, error: None }]
    );
    assert!(!sim.scenes[&scene].abyssal_participant_deaths.contains_key(&ship_id));
    assert!(!sim.widowed.contains_key(&SESSION));
    assert_eq!(
        sim.handle(detach, NOON).unwrap(),
        [Message::RemoveAbyssalParticipantReply { request_id: 5, already_absent: true, error: None }]
    );
    assert_eq!(
        sim.handle(cleanup(scene, &[], &[]), NOON).unwrap(),
        [Message::RemoveAbyssalSceneReply { request_id: 99, outcome: Ok(()) }]
    );
}

#[test]
fn abyssal_teardown_does_not_drop_unlisted_cargo_or_other_unsettled_room_objects() {
    let mut sim = sim();
    let scene = SceneKey { location_id: SYSTEM, instance_id: 886, room_index: 1 };
    ensure_abyssal(&mut sim, scene, NOON, 75_000.0, 0.0);
    sim.handle(abyssal_spawn(1, scene, 8_860_001, [0.0; 3]), NOON).unwrap();
    sim.handle(Message::PlaceWreck(Box::new(loot(scene, 8_860_002))), NOON).unwrap();
    let reply = sim.handle(cleanup(scene, &[8_860_001], &[]), NOON).unwrap();
    assert!(
        matches!(reply.last(), Some(Message::RemoveAbyssalSceneReply { outcome: Err(reason), .. }) if reason == "ABYSSAL_SCENE_NOT_EMPTY")
    );
    assert!(!reply.iter().any(|message| matches!(message, Message::Destroyed { .. })));
    assert!(sim.scenes[&scene].wreck(8_860_002).is_some());
    assert_eq!(
        sim.handle(cleanup(scene, &[8_860_001], &[8_860_002]), NOON).unwrap().last(),
        Some(&Message::RemoveAbyssalSceneReply { request_id: 99, outcome: Ok(()) })
    );
}

#[test]
fn abyssal_jettison_fences_db_scope_against_a_group_gate_move_and_ship_swap() {
    let mut sim = sim();
    let first = SceneKey { location_id: SYSTEM, instance_id: 887, room_index: 1 };
    let next = SceneKey { room_index: 2, ..first };
    let other_run = SceneKey { instance_id: 888, ..next };
    for scene in [first, next, other_run] {
        ensure_abyssal(&mut sim, scene, NOON, 75_000.0, 0.0);
    }
    let ship_id = 8_870_001;
    sim.handle(abyssal_enter(SESSION, first, ship_id, [0.0; 3]), NOON).unwrap();
    let make_can = |scene, launcher_id| {
        Message::PlaceContainer(Box::new(crate::link::ContainerPlacement {
            session_id: SESSION,
            container_id: 8_870_002,
            kind: crate::wreck::WreckKind {
                type_id: 23,
                name: "Cargo Container".into(),
                graphic_id: Some(1176),
            },
            radius: 14.0,
            launcher_id,
            credit: crate::death::Credit::default(),
            distance: 275.0,
            expected_scene: Some(scene),
        }))
    };
    let request = make_can(first, ship_id);
    assert_eq!(Message::decode(&request.payload()).unwrap(), request);
    sim.handle(
        Message::MoveAbyssalParticipant {
            request_id: 5,
            ship_id,
            source: first,
            destination: next,
            preserve_source_pose: false,
            session_handoff: false,
            position: [0.0; 3],
            direction: [0.0, 0.0, 1.0],
        },
        NOON,
    )
    .unwrap();
    assert_eq!(sim.sessions.get(&SESSION), Some(&next));
    for expected in [first, other_run, SceneKey::solar_system(SYSTEM)] {
        let reply = sim.handle(make_can(expected, ship_id), NOON).unwrap();
        assert!(
            matches!(reply.last(), Some(Message::Refused { reason, .. }) if reason == "SCENE_CHANGED"),
            "{reply:?}"
        );
        assert!(sim.scenes.values().all(|scene| scene.wreck(8_870_002).is_none()));
    }
    let reply = sim.handle(make_can(next, ship_id + 1), NOON).unwrap();
    assert!(matches!(reply.last(), Some(Message::Refused { reason, .. }) if reason == "SHIP_CHANGED"));
    assert!(sim.scenes.values().all(|scene| scene.wreck(8_870_002).is_none()));
    let reply = sim.handle(make_can(next, ship_id), NOON).unwrap();
    assert!(matches!(reply.last(), Some(Message::ContainerPlaced { container_id: 8_870_002, .. })));
    assert!(sim.scenes[&next].wreck(8_870_002).is_some());
}

#[test]
fn abyssal_entry_accepts_warp_dropout_but_not_active_warp() {
    let mut sim = sim();
    let origin = SceneKey::solar_system(SYSTEM);
    let room = SceneKey { location_id: SYSTEM, instance_id: 892, room_index: 1 };
    let ship_id = 8_920_001;
    ensure_abyssal(&mut sim, room, NOON, 75_000.0, 0.0);
    sim.handle(abyssal_enter(SESSION, origin, ship_id, [0.0; 3]), NOON).unwrap();
    let warp = Message::Command { session_id: SESSION, command: 8, args: vec![STATION as f64, 0.0] };
    let accepted = sim.handle(warp, NOON).unwrap();
    assert!(accepted.iter().any(|msg| matches!(msg, Message::Accepted { command: 8, .. })));

    let transfer = |request_id, source, destination| Message::MoveAbyssalParticipant {
        request_id,
        ship_id,
        source,
        destination,
        preserve_source_pose: false,
        session_handoff: true,
        position: [0.0; 3],
        direction: [0.0, 0.0, 1.0],
    };
    let refused = sim.handle(transfer(1, origin, room), NOON).unwrap();
    assert!(matches!(refused.last(), Some(Message::MoveAbyssalParticipantReply { outcome: Err(reason), .. })
        if reason == "ABYSSAL_PARTICIPANT_IN_TRANSITION"));
    assert_eq!(sim.sessions[&SESSION], origin);

    let now = (1..=300)
        .map(|seconds| NOON + seconds * SECOND)
        .find(|&at| sim.poll(at).contains(&Message::WarpExited { session_id: SESSION }))
        .expect("the ship should leave warp");
    let pose = Message::GetAbyssalParticipantPose { request_id: 2, scene: origin, ship_id };
    let reply = sim.handle(pose, now).unwrap();
    assert!(matches!(&reply[0], Message::GetAbyssalParticipantPoseReply {
        deployment: Some(snapshot), outcome: Ok(_), ..
    } if !snapshot.warping));
    assert!(sim.scenes[&origin].pilots[&SESSION].flight.as_ref().unwrap().is_coasting());
    assert_eq!(sim.scenes[&origin].pilots[&SESSION].warp_target, Some(STATION));

    let entered = sim.handle(transfer(3, origin, room), now).unwrap();
    assert_eq!(
        entered.first(),
        Some(&Message::MoveAbyssalParticipantReply { request_id: 3, outcome: Ok(()) })
    );
    assert_eq!(sim.sessions[&SESSION], room);
    assert!(sim.scenes[&room].pilots[&SESSION].flight.is_none());
    assert_eq!(sim.scenes[&room].pilots[&SESSION].warp_target, None);
    let returned = sim.handle(transfer(4, room, origin), now).unwrap();
    assert!(matches!(returned.first(), Some(Message::MoveAbyssalParticipantReply { outcome: Ok(()), .. })));
    assert_eq!(sim.sessions[&SESSION], origin);
    let removed = sim.handle(cleanup(room, &[], &[]), now).unwrap();
    assert!(matches!(removed.last(), Some(Message::RemoveAbyssalSceneReply { outcome: Ok(()), .. })));
    assert!(!sim.scenes.contains_key(&room));
}

#[test]
fn abyssal_transfer_clears_locks_but_only_the_final_exit_stops_local_modules() {
    let mut sim = sim();
    let first = SceneKey { location_id: SYSTEM, instance_id: 889, room_index: 1 };
    let second = SceneKey { room_index: 2, ..first };
    for scene in [first, second] {
        ensure_abyssal(&mut sim, scene, NOON, 75_000.0, 0.0);
    }
    let ship_id = 8_890_001;
    let target = 8_890_002;
    sim.handle(abyssal_enter(SESSION, first, ship_id, [0.0; 3]), NOON).unwrap();
    sim.handle(abyssal_enter(SESSION + 1, first, target, [2_000.0, 0.0, 0.0]), NOON).unwrap();
    sim.handle(Message::Bind { session_id: SESSION }, NOON).unwrap();
    let lock = Message::Command { session_id: SESSION, command: 10, args: vec![target as f64] };
    sim.handle(lock, NOON).unwrap();
    let now = NOON + 10 * SECOND;
    sim.poll(now);
    assert_eq!(sim.scenes[&first].locked_by(SESSION), [target]);
    let module = 8_890_003;
    let activate = Message::Activate { session_id: SESSION, effect: Box::new(afterburner(module)) };
    sim.handle(activate, now).unwrap();
    assert_eq!(sim.scenes[&first].pilots[&SESSION].modules.running_count(), 1);

    let transfer = |request_id, source, destination| Message::MoveAbyssalParticipant {
        request_id,
        ship_id,
        source,
        destination,
        preserve_source_pose: false,
        session_handoff: false,
        position: [0.0; 3],
        direction: [0.0, 0.0, 1.0],
    };
    let moved = sim.handle(transfer(1, first, second), now + SECOND).unwrap();
    assert!(sim.scenes[&second].locked_by(SESSION).is_empty());
    let clears: Vec<_> = moved
        .iter()
        .filter_map(|event| match event {
            Message::Notify { session_id: SESSION, name, args, .. } if name == "OnTarget" => {
                Some(eve_marshal::decode_exact(args).unwrap())
            }
            _ => None,
        })
        .collect();
    let [Value::Tuple(args)] = clears.as_slice() else { panic!("{clears:?}") };
    assert_eq!(args.len(), 1);
    assert_eq!(wire_text(&args[0]).as_deref(), Some("clear"));
    assert_eq!(sim.scenes[&second].pilots[&SESSION].modules.running_count(), 1);
    assert!(!moved.iter().any(|m| matches!(m, Message::ModuleEnded { .. })));

    let origin = SceneKey::solar_system(SYSTEM);
    let returned = sim.handle(transfer(2, second, origin), now + 2 * SECOND).unwrap();
    assert_eq!(sim.scenes[&origin].pilots[&SESSION].modules.running_count(), 0);
    assert!(returned.iter().any(|m| matches!(
        m,
        Message::ModuleEnded { session_id: SESSION, module_id, .. } if *module_id == module
    )));
    assert_eq!(names(&returned).iter().filter(|name| *name == "OnGodmaShipEffect").count(), 1);
}

#[test]
fn abyssal_gameplay_warp_and_cloak_guards_do_not_block_manager_room_transitions() {
    let mut sim = sim();
    let first = SceneKey { location_id: SYSTEM, instance_id: 889, room_index: 1 };
    let second = SceneKey { room_index: 2, ..first };
    for scene in [first, second] {
        ensure_abyssal(&mut sim, scene, NOON, 75_000.0, 0.0);
    }
    sim.handle(abyssal_enter(SESSION, first, 8_890_001, [0.0; 3]), NOON).unwrap();
    for (command, args) in [(8, vec![400_000_001.0, 0.0]), (21, vec![1_000_000.0, 0.0, 0.0, 0.0])] {
        let reply = sim.handle(Message::Command { session_id: SESSION, command, args }, NOON).unwrap();
        assert!(reply.iter().any(|message| matches!(message, Message::Refused { reason, .. } if reason == "ABYSSAL_WARP_RESTRICTED")), "{reply:?}");
    }
    let mut effect = afterburner(8_890_002);
    effect.action = Some(crate::modules::Action::Cloak { warp_safe: true, targeting_delay_ms: 0.0 });
    let reply =
        sim.handle(Message::Activate { session_id: SESSION, effect: Box::new(effect) }, NOON).unwrap();
    assert!(reply.iter().any(|message| matches!(message, Message::Refused { reason, .. } if reason == "ABYSSAL_CLOAK_RESTRICTED")), "{reply:?}");
    let reply = sim
        .handle(
            Message::MoveAbyssalParticipant {
                request_id: 9,
                ship_id: 8_890_001,
                source: first,
                destination: second,
                preserve_source_pose: true,
                session_handoff: false,
                position: [0.0; 3],
                direction: [0.0, 0.0, 1.0],
            },
            NOON,
        )
        .unwrap();
    assert!(matches!(reply.last(), Some(Message::MoveAbyssalParticipantReply { outcome: Ok(()), .. })));
    assert_eq!(sim.sessions.get(&SESSION), Some(&second));
}

#[test]
fn abyssal_deployment_snapshot_uses_exact_scene_deduped_centers_and_live_ship_state() {
    let mut world = big_station();
    let base = world.bodies[0].clone();
    world.bodies.clear();
    for (id, x) in [(8_910_002, 1_000_000.0), (8_910_003, 1_000_000.01), (8_910_004, 2_000_000.0)] {
        let mut body = base.clone();
        body.type_id = 23;
        body.id = id;
        body.position = eve_destiny::Vec3::new(x, 0.0, 0.0);
        body.radius = 100_000.0;
        world.bodies.push(body);
    }
    let mut sim = Sim::new(Arc::new(Universe::with_systems([world])));
    let source = SceneKey::solar_system(SYSTEM);
    let private = SceneKey { location_id: SYSTEM, instance_id: 891, room_index: 1 };
    ensure_abyssal(&mut sim, private, NOON, 75_000.0, 0.0);
    sim.handle(abyssal_enter(SESSION, source, 8_910_001, [0.0; 3]), NOON).unwrap();
    sim.handle(abyssal_enter(SESSION + 1, source, 8_910_004, [5_000.0, 0.0, 0.0]), NOON).unwrap();
    sim.handle(abyssal_enter(SESSION + 2, private, 8_910_005, [0.0; 3]), NOON).unwrap();
    let request = Message::GetAbyssalParticipantPose { request_id: 1, scene: source, ship_id: 8_910_001 };
    let reply = sim.handle(request.clone(), NOON).unwrap();
    let Message::GetAbyssalParticipantPoseReply { deployment: Some(snapshot), .. } = &reply[0] else {
        panic!("{reply:?}")
    };
    assert_eq!(
        snapshot.nearby_objects.iter().map(|object| object.item_id).collect::<Vec<_>>(),
        [8_910_002, 8_910_004],
        "reply={reply:?} bodies={:?}",
        sim.scenes[&source].system().bodies
    );
    assert_eq!(snapshot.nearby_objects[0].center_distance_meters, 1_000_000.0);
    assert_eq!(snapshot.nearby_objects[1].center_distance_meters, 5_000.0);
    assert!(!snapshot.warping && !snapshot.cloaked && !snapshot.cyno_active && !snapshot.warp_scrambled);
    assert_eq!(Message::decode(&reply[0].payload()).unwrap(), reply[0]);
    let pilot = sim.scenes.get_mut(&source).unwrap().pilots.get_mut(&SESSION).unwrap();
    pilot.cloak = crate::visibility::CloakState::Cloaked;
    pilot.protected_until = NOON + SECOND;
    pilot.incoming.upsert(
        99,
        98,
        crate::ewar::Lasting::Scramble { strength: 2.0, blocks_mwd: true },
        NOON + SECOND,
    );
    let reply = sim.handle(request, NOON).unwrap();
    let Message::GetAbyssalParticipantPoseReply { deployment: Some(snapshot), .. } = &reply[0] else {
        panic!("{reply:?}")
    };
    assert!(snapshot.cloaked && snapshot.undock_invulnerable && snapshot.warp_scrambled);
    assert_eq!(Message::decode(&reply[0].payload()).unwrap(), reply[0]);
}

#[test]
fn abyssal_public_observatory_tower_and_decloak_dispatch_do_not_cross_private_scene_keys() {
    let mut sim = sim();
    let public = SceneKey::solar_system(SYSTEM);
    let private = SceneKey { location_id: SYSTEM, instance_id: 892, room_index: 1 };
    ensure_abyssal(&mut sim, private, NOON, 75_000.0, 0.0);
    sim.handle(abyssal_enter(SESSION, public, 8_920_001, [1_000_000.0, 0.0, 0.0]), NOON).unwrap();
    sim.handle(abyssal_enter(SESSION + 1, private, 8_920_002, [0.0; 3]), NOON).unwrap();
    let placement = crate::link::DisruptorPlacement {
        deployable_id: 8_920_003,
        solar_system_id: SYSTEM,
        name: "Mobile Observatory".into(),
        type_id: 58_904,
        group_id: 4_107,
        position: [1_000_000.0, 0.0, 0.0],
        radius: 40.0,
        range: 0.0,
        active: true,
        owner_id: 140_000_342,
        corporation_id: 1_000_006,
        alliance_id: 0,
        ship_id: 8_920_001,
    };
    sim.handle(Message::PlaceObservatory(Box::new(placement.clone())), NOON).unwrap();
    let tower = crate::link::DisruptorPlacement {
        deployable_id: 8_920_004,
        type_id: 12_235,
        group_id: 365,
        name: "Amarr Control Tower".into(),
        ..placement
    };
    sim.handle(Message::PlaceControlTower(Box::new(tower)), NOON).unwrap();
    assert!(sim.scenes[&public].deployables.contains_key(&8_920_003));
    assert!(sim.scenes[&public].deployables.contains_key(&8_920_004));
    assert!(sim.scenes[&private].deployables.is_empty());
    sim.scenes.get_mut(&private).unwrap().pilots.get_mut(&(SESSION + 1)).unwrap().cloak =
        crate::visibility::CloakState::Cloaked;
    sim.handle(Message::RemoteDecloakPing { solar_system_id: SYSTEM, observatory_id: 8_920_003 }, NOON)
        .unwrap();
    assert_eq!(sim.scenes[&private].pilots[&(SESSION + 1)].cloak, crate::visibility::CloakState::Cloaked);
}

fn spawn_and_kill_abyssal_npc(sim: &mut Sim, request_id: u64, scene: SceneKey, npc_id: i64, now: i64) -> i64 {
    let mut request = abyssal_spawn(request_id, scene, npc_id, [0.0; 3]);
    let Message::Spawn(spawn) = &mut request else { panic!("expected NPC spawn request") };
    spawn.identity.wreck = Some(crate::wreck::WreckKind {
        type_id: 26_468,
        name: "Abyssal NPC Wreck".to_string(),
        graphic_id: None,
    });
    let messages = sim.handle(request, now).unwrap();
    let session = messages
        .iter()
        .find_map(|message| match message {
            Message::SpawnReply { outcome: Ok(session), .. } => Some(*session),
            _ => None,
        })
        .expect("Abyssal NPC spawn should produce a session");
    assert!(sim.scenes[&scene].abyssal_npc_spawn_receipts.contains_key(&npc_id));

    let death = sim.scenes.get_mut(&scene).unwrap().destroy(session, None, now);
    sim.forget_the_destroyed(&death);
    let wreck = sim.scenes[&scene]
        .wrecks
        .values()
        .find(|wreck| wreck.launcher_id == npc_id)
        .expect("NPC death should create its native wreck");
    assert_eq!(wreck.kind.type_id, 26_468);
    assert_eq!(wreck.group_id, crate::wreck::WRECK_GROUP);
    wreck.id
}

#[test]
fn abyssal_teardown_removes_only_wrecks_from_settled_npcs_in_the_exact_scene() {
    let mut sim = sim();
    let first = SceneKey { location_id: SYSTEM, instance_id: 888, room_index: 1 };
    let second = SceneKey { room_index: 2, ..first };
    ensure_abyssal(&mut sim, first, NOON, 75_000.0, 0.0);
    ensure_abyssal(&mut sim, second, NOON, 75_000.0, 0.0);

    let settled_npc = 8_880_001;
    let unlisted_npc = 8_880_002;
    let other_scene_npc = 8_880_003;
    let settled_wreck = spawn_and_kill_abyssal_npc(&mut sim, 1, first, settled_npc, NOON);
    let unlisted_wreck = spawn_and_kill_abyssal_npc(&mut sim, 2, first, unlisted_npc, NOON);
    let other_scene_wreck = spawn_and_kill_abyssal_npc(&mut sim, 3, second, other_scene_npc, NOON);
    assert_eq!(settled_wreck, other_scene_wreck, "transient wreck IDs may be reused in separate scenes");
    assert_ne!(settled_wreck, unlisted_wreck);

    let cache_wreck = 8_880_004;
    let unlisted_loot = 8_880_005;
    sim.handle(Message::PlaceWreck(Box::new(loot(first, cache_wreck))), NOON).unwrap();
    sim.handle(Message::PlaceWreck(Box::new(loot(first, unlisted_loot))), NOON).unwrap();

    let other_scene = sim.handle(cleanup(second, &[other_scene_npc], &[]), NOON).unwrap();
    assert_eq!(
        other_scene.last(),
        Some(&Message::RemoveAbyssalSceneReply { request_id: 99, outcome: Ok(()) })
    );
    assert!(!other_scene.iter().any(|message| matches!(message, Message::Destroyed { .. })));
    assert!(!sim.scenes.contains_key(&second));
    assert!(sim.scenes[&first].wreck(settled_wreck).is_some());

    let partial = sim.handle(cleanup(first, &[settled_npc], &[cache_wreck]), NOON).unwrap();
    assert!(matches!(
        partial.last(),
        Some(Message::RemoveAbyssalSceneReply { outcome: Err(reason), .. }) if reason == "ABYSSAL_SCENE_NOT_EMPTY"
    ));
    assert!(!partial.iter().any(|message| matches!(message, Message::Destroyed { .. })));
    assert!(sim.scenes[&first].wreck(settled_wreck).is_none());
    assert!(sim.scenes[&first].wreck(unlisted_wreck).is_some());
    assert!(sim.scenes[&first].wreck(unlisted_loot).is_some());
    assert!(sim.scenes[&first].wreck(cache_wreck).is_none());
    assert!(sim.scenes[&first].abyssal_npc_spawn_receipts.contains_key(&unlisted_npc));
}
