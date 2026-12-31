use super::*;
use crate::drones::{DroneFlight, DroneWorkProfile};
use crate::ship::ModuleSpec;
use crate::world::{Body, Detail};

pub(crate) const STATION: i64 = 60_000_001;
pub(crate) const SESSION: SessionId = 7;

pub(crate) const NOON: i64 = 134_351_688_000_000_000;

pub(crate) fn system() -> Arc<SolarSystem> {
    let station = Body {
        id: STATION,
        type_id: 1531,
        group_id: 15,
        category_id: 3,
        owner_id: 1_000_001,
        name: "Testing I - Trade Hub".to_string(),
        kind: BodyKind::Station,
        position: Vec3::new(1_000_000.0, 0.0, 0.0),
        radius: 1_000.0,
        graphic_id: None,
        detail: Detail::Station { corporation_id: 1_000_001 },
    };
    Arc::new(SolarSystem {
        id: 30_000_001,
        name: "Testing".to_string(),
        constellation_id: 20_000_001,
        region_id: 10_000_001,
        faction_id: None,
        security: 0.0,
        bodies: vec![station],
    })
}

pub(crate) fn spec() -> ShipSpec {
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
        // an Ibis's points, with resistances made up so that each kind of damage does something different to each layer
        vitals: crate::health::Vitals {
            shield_capacity: 220.0,
            armor_hp: 137.5,
            structure_hp: 201.25,
            resonances: crate::health::Resonances {
                shield: [1.0, 0.8, 0.6, 0.5], // SDE type 601, attributes 271, 274, 273, 272
                armor: [0.5, 0.35, 0.25, 0.1],
                structure: [0.33, 0.33, 0.33, 0.33],
            },
            armor_pinned: false,
        },
        condition: Condition::FULL,
        modules: vec![ModuleSpec { item_id: 9_988_400_001_940, type_id: 21857, flag: 19, bank_master_id: 0 }],
    }
}

fn scene() -> Scene {
    let mut scene = Scene::new(system());
    scene.undock(SESSION, spec(), STATION, NOON).unwrap();
    scene
}

/// Ships fly through stations; a test of a bump against a body makes a moon of the station.
pub(crate) fn make_stations_solid(scene: &mut Scene) {
    for body in &mut Arc::make_mut(&mut scene.system).bodies {
        if super::docking::is_dock_body(body) {
            body.kind = BodyKind::Moon;
        }
    }
}

#[test]
fn stationary_snapshot_settlement_matches_per_pilot_order() {
    use std::time::Instant;

    fn make_scene(count: i64) -> Scene {
        let mut scene = Scene::new(system());
        for offset in 0..count {
            let mut ship = spec();
            ship.ship_id += offset;
            ship.character_id += offset;
            ship.owner_id = ship.character_id;
            scene
                .enter_in_space(
                    offset as u64 + 1,
                    ship,
                    [-1_000_000_000.0 + offset as f64 * 30_000.0, 10_000.0, 10_000.0],
                    [1.0, 0.0, 0.0],
                    NOON,
                )
                .unwrap();
        }
        scene
    }

    for count in [2, 8, 16, 32, 64] {
        let mut original = make_scene(count);
        let mut optimized = make_scene(count);
        let start = Instant::now();
        for _ in 0..3 {
            for session in original.pilots.keys().copied().collect::<Vec<_>>() {
                original.settle_pilot(session, NOON);
            }
        }
        let old = start.elapsed();
        let start = Instant::now();
        for _ in 0..3 {
            optimized.settle_snapshot(NOON);
        }
        let new = start.elapsed();
        let old_balls = original.deployment_balls(NOON);
        let new_balls = optimized.deployment_balls(NOON);
        assert_eq!(old_balls, new_balls);
        let scene = crate::link::SceneKey::solar_system(system().id);
        let old_wire =
            crate::link::Message::GetDeploymentBallsReply { request_id: 1, scene, outcome: Ok(old_balls) }
                .encode();
        let new_wire =
            crate::link::Message::GetDeploymentBallsReply { request_id: 1, scene, outcome: Ok(new_balls) }
                .encode();
        assert_eq!(old_wire, new_wire);
        assert_eq!(
            original.abyssal_deployment_snapshot(1, NOON),
            optimized.abyssal_deployment_snapshot(1, NOON)
        );
        assert_eq!(format!("{:?}", original.backlog), format!("{:?}", optimized.backlog));
        eprintln!("snapshot settlement: original {old:?}, optimized {new:?} ({count} ships, 3 runs)");
    }
    for contact in [false, true] {
        let mut original = make_scene(3);
        let mut optimized = make_scene(3);
        for scene in [&mut original, &mut optimized] {
            for session in 1..=3 {
                scene.bind(session, NOON);
            }
            let target = scene.pilots[&2].ship.spec.ship_id;
            let ship = &mut scene.pilots.get_mut(&3).unwrap().ship;
            ship.course = Course::Orbit { target, distance: 500.0 };
            ship.speed_fraction = 1.0;
            if contact {
                // These ships overlap, but do not involve the first session in the solver.
                ship.position = Vec3::new(-999_970_000.0, 10_000.0, 10_000.0);
            }
            let ship = &mut scene.pilots.get_mut(&1).unwrap().ship;
            ship.velocity = Vec3::new(10.0, 0.0, 0.0);
            scene.backlog.clear();
        }
        let now = NOON + TICKS_PER_SECOND / 4;
        for session in original.pilots.keys().copied().collect::<Vec<_>>() {
            original.settle_pilot(session, now);
        }
        optimized.settle_snapshot(now);
        for session in 1..=3 {
            assert_eq!(original.pilots[&session].ship, optimized.pilots[&session].ship);
        }
        assert_eq!(!original.backlog.is_empty(), contact);
        let wire = |scene: &mut Scene| {
            crate::sim::Sim::messages(std::mem::take(&mut scene.backlog))
                .iter()
                .map(crate::link::Message::encode)
                .collect::<Vec<_>>()
        };
        assert_eq!(wire(&mut original), wire(&mut optimized));
    }
}

#[test]
#[ignore = "timed scene workload"]
fn moving_combat_scene_profile() {
    use crate::brains::rat_tests::{rat_identity, rat_spec};
    use crate::drones::{DroneCommand, DroneFlight, DroneWorkProfile};
    use crate::npc::NpcPlace;
    use std::hint::black_box;
    use std::time::Instant;

    for count in [200, 1_000] {
        let mut scene = Scene::new(system());
        for session in 1..=count {
            let mut hull = spec();
            hull.ship_id += session as i64;
            hull.character_id += session as i64;
            hull.owner_id = hull.character_id;
            let x = -2_000_000.0 + (session % 100) as f64 * 1_000.0;
            let y = 10_000.0 + (session / 100) as f64 * 1_000.0;
            scene.enter_in_space(session, hull, [x, y, 0.0], [0.0, 0.0, 1.0], NOON).unwrap();
            let pilot = scene.pilots.get_mut(&session).unwrap();
            pilot.ship.course = Course::Goto;
            pilot.ship.speed_fraction = 1.0;
        }
        for controller in (1..=count).step_by(20) {
            let origin = scene.pilots[&controller].ship.position;
            let mut rat = rat_spec();
            rat.ship_id += controller as i64;
            let target = rat.ship_id;
            scene.spawn_npc(
                rat,
                rat_identity(20_000.0),
                NpcPlace {
                    position: Vec3::new(origin.x, origin.y + 200.0, origin.z),
                    speed_fraction: 1.0,
                    course: Course::Orbit {
                        target: scene.pilots[&controller].ship.spec.ship_id,
                        distance: 500.0,
                    },
                    ..NpcPlace::at_rest(origin)
                },
                NOON,
            );
            let mut drone = spec();
            drone.ship_id += 10_000 + controller as i64;
            drone.type_id = 2454;
            drone.category_id = 18;
            drone.radius = 15.0;
            drone.max_velocity = 2_800.0;
            let drone_id = drone.ship_id;
            scene
                .launch_drone(
                    controller,
                    drone,
                    DroneFlight {
                        weapon: rat_identity(0.0).combat.weapons.pop(),
                        graphic_id: 1_099,
                        orbit_distance: 700.0,
                        attack_range: 2_800.0,
                        cruise_fraction: 660.0 / 2_800.0,
                        work: DroneWorkProfile::default(),
                        effect: None,
                    },
                    NOON,
                )
                .unwrap();
            assert!(scene.session_of(drone_id).is_some());
            let orders = scene.drone_command(controller, &[drone_id], DroneCommand::Engage { target }, NOON);
            assert!(orders.iter().any(|out| matches!(out, Out::Notify { name: "OnDroneStateChange", .. })));
            scene.bind(controller, NOON);
        }
        for step in 1..=4 {
            black_box(scene.poll(NOON + step * TICKS_PER_SECOND / 4));
        }
        let start = Instant::now();
        for step in 5..=20 {
            black_box(scene.poll(NOON + step * TICKS_PER_SECOND / 4));
        }
        let polls = start.elapsed();
        assert!(scene.pilots.values().any(|pilot| {
            pilot.ship.spec.category_id == 11
                && Scene::condition_of(pilot, NOON + 5 * TICKS_PER_SECOND) != Condition::FULL
        }));
        let start = Instant::now();
        black_box(scene.deployment_balls(NOON + 21 * TICKS_PER_SECOND / 4));
        let snapshot = start.elapsed();
        eprintln!("{count} ships: 16 polls {polls:?}, moving snapshot {snapshot:?}");
    }
}

#[test]
fn eject_refreshes_the_abandoned_ball_for_the_former_pilot_and_observers() {
    let mut scene = Scene::new(system());
    let hull = spec();
    let observer_session = SESSION + 1;
    let mut observer = spec();
    observer.ship_id += 100;
    observer.character_id += 100;
    observer.owner_id = observer.character_id;
    observer.modules.clear();
    let position = [10_000.0, 0.0, 0.0];
    let direction = [1.0, 0.0, 0.0];
    scene.enter_in_space(SESSION, hull.clone(), position, direction, NOON).unwrap();
    scene.enter_in_space(observer_session, observer, [9_500.0, 0.0, 0.0], direction, NOON).unwrap();
    scene.bind(SESSION, NOON);
    scene.bind(observer_session, NOON);
    assert!(scene.ships_in_view(observer_session).iter().any(|ship| ship.spec.ship_id == hull.ship_id));
    scene.command(SESSION, Command::GotoDirection(Vec3::new(1.0, 0.0, 0.0)), NOON);

    let now = NOON + seconds(1);
    let mut at_ejection = scene.ship(SESSION, NOON).unwrap().clone();
    motion::advance(&mut at_ejection, 1.0, None);
    assert!(at_ejection.velocity.x > 0.0);
    let updates = scene.leave(SESSION, Departure::Ejected, now).unwrap();
    for viewer in [SESSION, observer_session] {
        let actions: Vec<_> = updates
            .iter()
            .filter(|out| matches!(out, Out::Notify { session, name: "DoDestinyUpdate", .. } if *session == viewer))
            .flat_map(actions_of)
            .collect();
        assert!(actions.iter().any(|(name, args)| name == "SetBallInteractive" && args == &[Value::Int(0)]));
        let position = at_ejection.position;
        let velocity = at_ejection.velocity;
        let movement: Vec<_> = actions
            .iter()
            .filter(|(name, _)| matches!(name.as_str(), "SetBallPosition" | "SetBallVelocity" | "Stop"))
            .map(|(name, args)| (name.as_str(), args.as_slice()))
            .collect();
        assert_eq!(
            movement,
            [
                ("SetBallPosition", &vector(position.x, position.y, position.z)[..]),
                ("SetBallVelocity", &vector(velocity.x, velocity.y, velocity.z)[..]),
                ("Stop", &[][..]),
            ]
        );
        let (_, args) =
            actions.iter().find(|(name, _)| name == "OnSlimItemChange").expect("hull slim update");
        let [Value::Object { args: fields, .. }] = args.as_slice() else { panic!("{args:?}") };
        let Value::Dict(fields) = &**fields else { panic!("{fields:?}") };
        let field = |name| fields.iter().find(|(key, _)| *key == crate::wire::word(name)).map(|(_, v)| v);
        assert_eq!(field("itemID"), Some(&id(hull.ship_id)));
        assert_eq!(field("charID"), Some(&Value::None));
        assert_eq!(field("ownerID"), Some(&id(hull.owner_id)));
        assert!(!actions.iter().any(|(name, _)| name == "RemoveBalls"));
    }

    let mut capsule = spec();
    capsule.ship_id += 200;
    capsule.type_id = 670;
    capsule.group_id = 29;
    capsule.modules.clear();
    scene.respawn(SESSION, capsule, Vec3::new(9_750.0, 0.0, 0.0), Vec3::new(1.0, 0.0, 0.0), now).unwrap();
    let in_view = scene.ships_in_view(SESSION);
    let abandoned =
        in_view.iter().find(|ship| ship.spec.ship_id == hull.ship_id).expect("hull stays in view");
    let interactive = eve_destiny::ball::flag::IS_INTERACTIVE;
    assert_eq!(abandoned.ball().free_ball_flags() & interactive, 0);
    assert!(scene.ships_in_view(observer_session).iter().any(|ship| ship.spec.ship_id == hull.ship_id));

    let unpiloted = scene.unpiloted[&hull.ship_id];
    let coasting = scene.ship(unpiloted, now + seconds(1)).unwrap();
    assert!(coasting.position.x > at_ejection.position.x);
    assert!(coasting.velocity.x > 0.0 && coasting.velocity.x < at_ejection.velocity.x);
    let later = now + seconds(60);
    assert!(scene.ship(unpiloted, later).unwrap().velocity.x.abs() < 0.1);

    scene.leave(SESSION, Departure::Boarded, later).unwrap();
    scene.respawn(SESSION, hull, Vec3::ZERO, Vec3::new(1.0, 0.0, 0.0), later).unwrap();
    assert_ne!(scene.ship(SESSION, later).unwrap().ball().free_ball_flags() & interactive, 0);
}

#[test]
fn tournament_damage_ledger_records_real_area_damage_and_preserves_unknown_history() {
    use super::tournament_metrics::Participant;
    let mut scene = Scene::new(system());
    let first = spec();
    let mut second = spec();
    second.ship_id += 100;
    second.character_id += 100;
    scene.enter_in_space(SESSION, first.clone(), [1_000.0, 0.0, 0.0], [1.0, 0.0, 0.0], NOON).unwrap();
    scene.enter_in_space(SESSION + 1, second.clone(), [2_000.0, 0.0, 0.0], [1.0, 0.0, 0.0], NOON).unwrap();
    let roster = vec![
        Participant { character: first.character_id, ship: first.ship_id, team: 0 },
        Participant { character: second.character_id, ship: second.ship_id, team: 1 },
    ];
    scene.tournament_metrics_register(1, 1, NOON + SECOND, NOON, roster.clone()).unwrap();
    assert_eq!(scene.tournament_metrics.snapshot(1, 1, NOON), Some([0.0, 0.0]));
    let at = NOON + SECOND;
    scene.damage_ship(SESSION, 1, (SESSION + 1, second.ship_id), [0.0, 20.0, 0.0, 0.0], at);
    let measured = scene.tournament_metrics.snapshot(1, 1, at).unwrap();
    assert!((measured[0] - 16.0).abs() < 1e-6, "{measured:?}");
    assert_eq!(measured[1], 0.0);
    let sample = scene.tournament_metrics_sample(1, 1, NOON + SECOND, at, &roster).unwrap();
    assert_eq!(sample.at, at);
    assert_eq!(sample.applied, Some(measured));
    assert_eq!(sample.pilots.len(), 2);
    assert_eq!(sample.pilots[0].fitted[0].item_id, first.modules[0].item_id);
    assert_eq!(sample.pilots[0].fitted[0].overloaded, None);
    assert!(scene.tournament_metrics_sample(1, 2, NOON + SECOND, at, &roster).is_none());
    assert!(scene.tournament_metrics_sample(1, 1, NOON, at, &roster).is_none());
    assert!(scene.tournament_metrics_sample(1, 1, NOON + SECOND, at, &roster[..1]).is_none());
    assert_eq!(scene.tournament_metrics.snapshot(1, 1, at + SECOND), Some([0.0, 0.0]));
    scene.tournament_metrics.register(2, 1, NOON, at, roster.clone()).unwrap();
    assert_eq!(scene.tournament_metrics.snapshot(2, 1, at), None);
    assert_eq!(scene.tournament_metrics.snapshot(2, 1, at + SECOND - 1), None);
    assert_eq!(scene.tournament_metrics.snapshot(2, 1, at + SECOND), Some([0.0, 0.0]));
    scene.tournament_departed(first.character_id, first.ship_id, at + SECOND);
    assert_eq!(scene.tournament_metrics.snapshot(1, 1, at + SECOND), None);
    assert!(scene.tournament_has_metrics());
    assert!(scene.tournament_metrics.release(1, 1, NOON, roster.clone()).is_err());
    scene.tournament_metrics.release(1, 1, NOON + SECOND, roster.clone()).unwrap();
    scene.tournament_metrics.release(1, 1, NOON + SECOND, roster.clone()).unwrap();
    assert!(scene.tournament_metrics.register(1, 1, NOON + SECOND, at, roster.clone()).is_err());
    assert_eq!(scene.tournament_metrics.snapshot(1, 1, at + SECOND), None);
}

#[test]
fn tournament_damage_ledger_fails_closed_on_overflow_unknown_source_and_clock_regression() {
    use super::tournament_metrics::{Participant, Source};
    let mut scene = Scene::new(system());
    let first = spec();
    scene.enter_in_space(SESSION, first.clone(), [1_000.0, 0.0, 0.0], [1.0, 0.0, 0.0], NOON).unwrap();
    let hit = scene.damage(first.ship_id, [0.0, 1.0, 0.0, 0.0], NOON).1;
    assert!(hit.is_some());
    let roster = vec![Participant { character: first.character_id, ship: first.ship_id, team: 0 }];
    for id in 1..=3 {
        scene.tournament_metrics.register(id, 1, NOON + 1, NOON, roster.clone()).unwrap();
    }
    scene.tournament_metrics.record(Source::Ship(777), first.ship_id, NOON + 1, hit);
    assert_eq!(scene.tournament_metrics.snapshot(1, 1, NOON + 1), None);
    for id in 1..=3 {
        scene.tournament_metrics.release(id, 1, NOON + 1, roster.clone()).unwrap();
    }
    scene.tournament_metrics.register(4, 1, NOON + 1, NOON, roster.clone()).unwrap();
    for _ in 0..=4096 {
        scene.tournament_metrics.record(Source::Ship(first.ship_id), first.ship_id, NOON + 1, hit);
    }
    assert_eq!(scene.tournament_metrics.snapshot(4, 1, NOON + 1), None);
    scene.tournament_metrics.register(5, 1, NOON + 1, NOON, roster).unwrap();
    assert_eq!(scene.tournament_metrics.snapshot(5, 1, NOON + 2), Some([0.0, 0.0]));
    scene.tournament_metrics.record(Source::Ship(first.ship_id), first.ship_id, NOON + 1, hit);
    assert_eq!(scene.tournament_metrics.snapshot(5, 1, NOON + 3), None);
}

#[test]
fn a_space_login_sends_the_ego_ball_with_the_initial_bind() {
    let mut scene = Scene::new(system());
    scene.enter_in_space(SESSION, spec(), [100.0, 200.0, 300.0], [0.0, 0.0, 1.0], NOON).unwrap();
    assert!(scene.pilots[&SESSION].jumped_in);

    let bound = scene.bind(SESSION, NOON);
    let names: Vec<_> = bound
        .iter()
        .filter_map(|out| match out {
            Out::Notify { name, .. } => Some(*name),
            _ => None,
        })
        .collect();
    assert!(names.contains(&"DoSimClockRebase"));
    assert!(names.contains(&"OnSetTimeDilation"));
    assert!(names.contains(&"DoDestinyUpdate"));
    assert!(scene.pilots[&SESSION].bound);

    let destiny_updates: Vec<_> =
        bound.iter().filter(|out| matches!(out, Out::Notify { name: "DoDestinyUpdate", .. })).collect();
    let set_state = destiny_updates
        .iter()
        .position(|out| actions_of(out).iter().any(|(name, _)| name == "SetState"))
        .expect("the bind must send the authoritative ballpark state");
    assert_eq!(set_state, 0, "SetState is the first bound Destiny update: {destiny_updates:?}");
    assert_eq!(
        action_names(destiny_updates[set_state]),
        ["SetState", "SetBallAgility", "SetBallMass", "SetMaxSpeed"]
    );
    assert!(
        !destiny_updates.iter().any(|out| actions_of(out).iter().any(|(name, _)| name == "AddBalls2")),
        "SetState already carries the ego and visible scene balls: {destiny_updates:?}"
    );
    assert!(holds_ball_of(&set_state_buffer(destiny_updates[set_state]), spec().ship_id));
    assert_eq!(names.iter().filter(|name| **name == "DoDestinyUpdate").count(), 1);
}

fn seconds(n: i64) -> i64 {
    n * TICKS_PER_SECOND
}

fn speed(ship: &Ship) -> f64 {
    (ship.velocity.x.powi(2) + ship.velocity.y.powi(2) + ship.velocity.z.powi(2)).sqrt()
}

pub(crate) fn action_names(out: &Out) -> Vec<String> {
    let Out::Notify { args, .. } = out else { return Vec::new() };
    let Some(Value::List(actions)) = args.first() else { return Vec::new() };
    actions
        .iter()
        .map(|a| match a {
            Value::Tuple(pair) => match &pair[1] {
                Value::Tuple(inner) => match &inner[0] {
                    Value::Str(name) => name.to_string(),
                    other => panic!("{other:?}"),
                },
                other => panic!("{other:?}"),
            },
            other => panic!("{other:?}"),
        })
        .collect()
}

fn expanded_action_names(out: &Out) -> Vec<String> {
    let Out::Notify { args, .. } = out else { return Vec::new() };
    let Some(Value::List(actions)) = args.first() else { return Vec::new() };
    let mut names = Vec::new();
    let decode_name = |value: &Value| match value {
        Value::Str(name) | Value::WString(name) | Value::Token(name) => name.to_string(),
        Value::Bytes(name) => String::from_utf8_lossy(name).into_owned(),
        other => panic!("{other:?}"),
    };
    for action in actions {
        let Value::Tuple(pair) = action else { panic!("{action:?}") };
        let Value::Tuple(inner) = &pair[1] else { panic!("{:?}", pair[1]) };
        if matches!(inner.first(), Some(Value::Str(name)) if name == "PackagedAction") {
            let Value::Buffer(bytes) = &inner[1] else { panic!("{:?}", inner[1]) };
            let Value::Tuple(unpacked) = eve_marshal::decode_exact(bytes).expect("package decodes") else {
                panic!("the package contains a tuple of Destiny actions")
            };
            for action in unpacked {
                let Value::Tuple(pair) = action else { panic!("{action:?}") };
                let Value::Tuple(inner) = &pair[1] else { panic!("{:?}", pair[1]) };
                names.push(decode_name(&inner[0]));
            }
        } else {
            names.push(decode_name(&inner[0]));
        }
    }
    names
}

fn stamps(out: &Out) -> Vec<i64> {
    let Out::Notify { args, .. } = out else { return Vec::new() };
    let Some(Value::List(actions)) = args.first() else { return Vec::new() };
    actions
        .iter()
        .map(|a| match a {
            Value::Tuple(pair) => match &pair[0] {
                Value::Int(n) => *n,
                other => panic!("{other:?}"),
            },
            other => panic!("{other:?}"),
        })
        .collect()
}

#[test]
fn stamps_are_whole_seconds_of_the_unix_clock() {
    assert_eq!(stamp_at(134_351_527_024_310_000), 1_790_679_102);
}

/// The scene of `system()` with the station of the given type.
fn scene_with_station_type(station_type: i32, radius: f64) -> Scene {
    let mut world = (*system()).clone();
    world.bodies[0].type_id = station_type;
    world.bodies[0].radius = radius;
    let mut scene = Scene::new(Arc::new(world));
    scene.undock(SESSION, spec(), STATION, NOON).unwrap();
    scene
}

#[test]
fn an_undocked_ship_comes_out_at_the_undock_point_of_its_stations_type_and_moves_away_at_top_speed() {
    let mut scene = scene(); // a Caldari Trading Station (1531), a ship of the rookie group
    let ship = scene.ship(SESSION, NOON).unwrap().clone();
    let point = crate::locators::undock_point(1531, spec().group_id, [0.0; 3]).unwrap();
    assert_eq!(
        (ship.position.x, ship.position.y, ship.position.z),
        (1_000_000.0 + point.offset.x, point.offset.y, point.offset.z)
    );
    // it faces the point's direction (normalized: the table's has five decimals)
    let facing = motion::unit(point.direction).unwrap();
    assert_eq!((ship.direction.x, ship.direction.y, ship.direction.z), (facing.x, facing.y, facing.z));
    assert!((speed(&ship) - 339.25).abs() < 1e-9);
    assert_eq!((ship.course, ship.speed_fraction), (Course::Goto, 1.0));
}

#[test]
fn a_ship_of_a_big_hull_comes_out_at_a_point_for_big_hulls_and_a_station_turned_by_its_rotation_turns_the_point()
 {
    let mut big = spec();
    big.group_id = 27; // a battleship
    let mut world = (*system()).clone();
    world.bodies[0].type_id = 92_885; // a station type with points of more than one size
    let mut scene = Scene::new(Arc::new(world));
    scene.undock(SESSION, big, STATION, NOON).unwrap();
    let large = crate::locators::undock_point(92_885, 27, [0.0; 3]).unwrap();
    let small = crate::locators::undock_point(92_885, 237, [0.0; 3]).unwrap();
    assert_ne!(large.offset, small.offset, "the table has points of more than one size for this type");
    let ship = scene.ship(SESSION, NOON).unwrap();
    assert_eq!(ship.position.y, large.offset.y);

    // the station the reference authors an orientation for (the recorded one, 305 degrees of yaw) turns the point
    let mut turned = (*system()).clone();
    turned.bodies[0].id = 60_015_249;
    turned.bodies[0].type_id = 92_885;
    let mut scene = Scene::new(Arc::new(turned));
    scene.undock(SESSION, spec(), 60_015_249, NOON).unwrap();
    let ship = scene.ship(SESSION, NOON).unwrap();
    assert!(
        (ship.direction.x + 0.8191520442889917).abs() < 1e-9
            && (ship.direction.z - 0.5735764363510462).abs() < 1e-9
    );
    assert!((ship.position.x - (1_000_000.0 - 19_613.851392826436)).abs() < 1e-6, "{}", ship.position.x);
}

#[test]
fn a_ship_leaves_a_station_of_a_type_the_table_does_not_know_a_third_of_its_radius_out_along_the_star_line() {
    let mut scene = scene_with_station_type(1, 1_000.0);
    let ship = scene.ship(SESSION, NOON).unwrap().clone();
    let gap =
        ((ship.position.x - 1_000_000.0).powi(2) + ship.position.y.powi(2) + ship.position.z.powi(2)).sqrt();
    assert!((gap - 2_000.0).abs() < 1e-6, "{gap}");
    // away from the star at the origin: the station is on +x, so the ship is further out
    assert!(ship.direction.x > 0.99);
}

#[test]
fn a_ship_cannot_undock_twice_or_from_a_station_that_is_not_there() {
    let mut scene = scene();
    assert_eq!(scene.undock(SESSION, spec(), STATION, NOON), Err(SceneError::AlreadyInSpace(SESSION)));
    assert_eq!(scene.undock(8, spec(), 42, NOON), Err(SceneError::UnknownStation(42)));
}

#[test]
fn binding_sends_the_time_then_the_authoritative_state() {
    let mut scene = scene();
    let out = scene.bind(SESSION, NOON);
    let names: Vec<_> = out
        .iter()
        .map(|o| match o {
            Out::Notify { name, .. } => *name,
            other => panic!("{other:?}"),
        })
        .collect();
    assert_eq!(names, ["OnSetTimeDilation", "DoSimClockRebase", "DoDestinyUpdate"]);
    assert_eq!(action_names(&out[2]), ["SetState"]);
    let ship = spec();
    let ship_id = ship.ship_id.to_le_bytes();
    let state = fields_in_state(&out)
        .unwrap()
        .iter()
        .find_map(|(key, value)| {
            if key != &crate::wire::word("state") {
                return None;
            }
            match value {
                Value::Buffer(bytes) => Some(bytes.as_ref()),
                _ => None,
            }
        })
        .unwrap();
    let ego = state.windows(8).position(|bytes| bytes == ship_id).unwrap();
    let max_velocity = f32::from_le_bytes(state[ego + 63..ego + 67].try_into().unwrap());
    let agility = f32::from_le_bytes(state[ego + 91..ego + 95].try_into().unwrap());
    assert_eq!((max_velocity, agility), (ship.max_velocity as f32, ship.agility as f32));
    // A fresh station undock uses SetState as its sole owner bootstrap update; it carries the
    // ship's actual physical state, including its initial movement away from the station.
    let now_stamp = i64::from(stamp_at(NOON));
    assert_eq!(stamps(&out[2]), [now_stamp]);
    assert!(matches!(&out[2], Out::Notify { args, .. } if args[1] == Value::Bool(false)));
}

#[test]
fn binding_a_session_without_a_ship_says_nothing() {
    assert!(Scene::new(system()).bind(1, NOON).is_empty());
}

#[test]
fn stamps_run_one_after_another_but_never_more_than_two_ahead() {
    let mut scene = scene();
    let now_stamp = i64::from(stamp_at(NOON));
    let sent: Vec<i64> = (0..5).map(|_| stamps(&scene.command(SESSION, Command::Stop, NOON)[0])[0]).collect();
    assert_eq!(sent, [now_stamp, now_stamp + 1, now_stamp + 2, now_stamp + 2, now_stamp + 2]);
    // and a stamp that has been overtaken by the clock starts from the clock again
    let later = stamps(&scene.command(SESSION, Command::Stop, NOON + seconds(10))[0])[0];
    assert_eq!(later, now_stamp + 10, "a stamp the clock has passed starts again from the clock");
}

#[test]
fn a_ship_told_to_stop_slows_down_and_one_told_to_go_gathers_speed() {
    let mut scene = scene();
    scene.command(SESSION, Command::Stop, NOON);
    assert!(speed(scene.ship(SESSION, NOON + seconds(60)).unwrap()) < 0.01);
    scene.command(SESSION, Command::SetSpeedFraction(0.5), NOON + seconds(60));
    let cruise = speed(scene.ship(SESSION, NOON + seconds(120)).unwrap());
    assert!((cruise - 339.25 * 0.5).abs() < 0.01, "{cruise}");
}

#[test]
fn stopping_damps_vertical_velocity_once_per_tick_across_position_queries() {
    let mut scene = scene();
    let pilot = scene.pilots.get_mut(&SESSION).unwrap();
    pilot.ship.position = Vec3::ZERO;
    pilot.ship.velocity = Vec3::new(107.0, 107.0, 0.0);
    pilot.ship.spec.mass = 1_000_000.0;
    pilot.ship.spec.agility = 1.0;
    pilot.ship.course = Course::Stop;
    let mut batched = pilot.ship.clone();
    for quarter in 1..=8 {
        scene.ship(SESSION, NOON + quarter * SECOND / 4).unwrap();
    }
    motion::advance(&mut batched, 2.0, None);
    let queried = &scene.pilots[&SESSION].ship;
    let drag = (-1.0_f64).exp();
    let damping = 93.0 / 107.0;
    for state in [queried, &batched] {
        assert!((state.velocity.x - 107.0 * drag * drag).abs() < 1e-8);
        assert!((state.velocity.y - 107.0 * (damping * drag).powi(2)).abs() < 1e-8);
        assert!((state.position.y - 93.0 * (1.0 - drag) * (1.0 + damping * drag)).abs() < 1e-8);
    }
}

#[test]
fn a_ship_at_full_speed_keeps_its_place_on_a_straight_line() {
    let mut scene = scene();
    let before = scene.ship(SESSION, NOON).unwrap().clone();
    let after = scene.ship(SESSION, NOON + seconds(10)).unwrap().clone();
    let travelled = ((after.position.x - before.position.x).powi(2)
        + (after.position.y - before.position.y).powi(2)
        + (after.position.z - before.position.z).powi(2))
    .sqrt();
    assert!((travelled - 3392.5).abs() < 0.01, "{travelled}");
}

#[test]
fn poll_bumps_an_overlapping_ship_off_a_static_body() {
    let mut scene = scene();
    make_stations_solid(&mut scene);
    let body = scene.system.body(STATION).unwrap().clone();
    scene.bind(SESSION, NOON);
    let pilot = scene.pilots.get_mut(&SESSION).unwrap();
    let ship = &mut pilot.ship;
    ship.position = Vec3::new(body.position.x + 500.0, body.position.y, body.position.z);
    ship.velocity = Vec3::ZERO;
    ship.speed_fraction = 0.0;
    ship.course = Course::Stop;

    let told = scene.poll(NOON + seconds(1));
    let ship = &scene.pilots.get(&SESSION).unwrap().ship;
    let separation = (ship.position.x - body.position.x)
        .hypot(ship.position.y - body.position.y)
        .hypot(ship.position.z - body.position.z);
    assert!(separation >= ship.spec.radius + body.radius - 1e-6);
    assert_eq!(ship.course, Course::Stop);
    assert!(told.iter().any(|out| action_names(out).iter().any(|name| name == "SetBallPosition")));
}

#[test]
fn poll_bumps_overlapping_ships_apart_and_reverses_closing_velocity() {
    let mut scene = scene();
    let second = add_other_ship(&mut scene);
    {
        let ship = &mut scene.pilots.get_mut(&SESSION).unwrap().ship;
        ship.position = Vec3::new(10_000.0, 0.0, 0.0);
        ship.velocity = Vec3::new(10.0, 0.0, 0.0);
        ship.direction = Vec3::new(1.0, 0.0, 0.0);
        ship.speed_fraction = 1.0;
        ship.course = Course::Goto;
    }
    {
        let ship = &mut scene.pilots.get_mut(&second).unwrap().ship;
        ship.position = Vec3::new(10_070.0, 0.0, 0.0);
        ship.velocity = Vec3::new(-10.0, 0.0, 0.0);
        ship.direction = Vec3::new(-1.0, 0.0, 0.0);
        ship.speed_fraction = 1.0;
        ship.course = Course::Goto;
    }

    scene.poll(NOON);
    let a = &scene.pilots.get(&SESSION).unwrap().ship;
    let b = &scene.pilots.get(&second).unwrap().ship;
    let distance =
        (b.position.x - a.position.x).hypot(b.position.y - a.position.y).hypot(b.position.z - a.position.z);
    assert!(distance >= a.spec.radius + b.spec.radius - 1e-6);
    assert!(a.velocity.x < 0.0 && b.velocity.x > 0.0);
}

#[test]
fn poll_leaves_non_overlapping_ships_unchanged() {
    let mut scene = scene();
    let other = add_other_ship(&mut scene);
    {
        let ship = &mut scene.pilots.get_mut(&SESSION).unwrap().ship;
        ship.position = Vec3::new(10_000.0, 0.0, 0.0);
        ship.velocity = Vec3::new(4.0, 2.0, 0.0);
        ship.direction = Vec3::new(0.0, 1.0, 0.0);
        ship.speed_fraction = 0.5;
        ship.course = Course::Goto;
    }
    {
        let ship = &mut scene.pilots.get_mut(&other).unwrap().ship;
        ship.position = Vec3::new(20_000.0, 0.0, 0.0);
        ship.velocity = Vec3::new(-3.0, 1.0, 0.0);
        ship.direction = Vec3::new(-1.0, 0.0, 0.0);
        ship.speed_fraction = 0.4;
        ship.course = Course::Goto;
    }
    let before = (scene.pilots[&SESSION].ship.clone(), scene.pilots[&other].ship.clone());

    scene.poll(NOON);

    assert_eq!(scene.pilots[&SESSION].ship, before.0);
    assert_eq!(scene.pilots[&other].ship, before.1);
}

#[test]
fn a_micro_jump_uses_heading_and_distance_without_changing_velocity() {
    let mut scene = scene();
    scene.command(SESSION, Command::GotoDirection(Vec3::new(0.0, 3.0, 4.0)), NOON);
    scene.command(SESSION, Command::SetSpeedFraction(0.35), NOON);
    let (position, direction, speed) = {
        let ship = scene.ship(SESSION, NOON).unwrap();
        (ship.position, ship.direction, ship.speed_fraction)
    };

    scene.perform_micro_jump(SESSION, 25_000.0, NOON);
    let after = scene.ship(SESSION, NOON).unwrap();
    assert!((after.position.x - position.x - direction.x * 25_000.0).abs() < 0.001);
    assert!((after.position.y - position.y - direction.y * 25_000.0).abs() < 0.001);
    assert!((after.position.z - position.z - direction.z * 25_000.0).abs() < 0.001);
    assert_eq!(
        (after.direction.x, after.direction.y, after.direction.z),
        (direction.x, direction.y, direction.z)
    );
    assert_eq!(after.speed_fraction, speed);
}

fn add_other_ship(scene: &mut Scene) -> SessionId {
    let mut other = spec();
    other.ship_id += 1;
    other.character_id += 1;
    other.owner_id += 1;
    other.modules[0].item_id += 1;
    other.name = "Other Ibis".to_string();
    let session = SESSION + 1;
    scene.undock(session, other, STATION, NOON).unwrap();
    session
}

#[test]
fn a_follower_uses_the_targets_position_before_the_tick_even_when_the_target_accelerates() {
    for parts in [1, 4] {
        let mut scene = scene();
        let other = add_other_ship(&mut scene);
        let follower = &mut scene.pilots.get_mut(&SESSION).unwrap().ship;
        follower.position = Vec3::new(10_000.0, 0.0, 0.0);
        follower.velocity = Vec3::ZERO;
        follower.spec.mass = 1_000_000.0;
        follower.spec.agility = 1.0;
        follower.spec.max_velocity = 100.0;
        let target = &mut scene.pilots.get_mut(&other).unwrap().ship;
        target.position = Vec3::new(11_144.0, 0.0, 0.0);
        target.velocity = Vec3::ZERO;
        target.direction = Vec3::new(1.0, 0.0, 0.0);
        let command = Command::FollowBall { target_id: spec().ship_id + 1, range: 1_000.0 };
        scene.command(SESSION, command, NOON);
        for part in 1..=parts {
            scene.poll(NOON + SECOND * part / parts);
        }
        // The initial error is 1,144 - 2 * 47 - 1,000 = 50 m, giving 1/16 thrust.
        let ship = &scene.pilots[&SESSION].ship;
        assert!((ship.position.x - 10_000.0 - 6.25 * (-1.0_f64).exp()).abs() < 1e-8);
    }
}

#[test]
fn audit_movement_collision_preserves_orbit_and_follow() {
    for course in
        [Course::Follow { target: STATION, range: 500.0 }, Course::Orbit { target: STATION, distance: 800.0 }]
    {
        let mut scene = scene();
        let other = add_other_ship(&mut scene);
        scene.bind(SESSION, NOON);
        let pilot = scene.pilots.get_mut(&SESSION).unwrap();
        pilot.ship.position = Vec3::ZERO;
        pilot.ship.velocity = Vec3::new(10.0, 3.0, 0.0);
        pilot.ship.speed_fraction = 0.6;
        pilot.ship.course = course;
        let other_ship = &mut scene.pilots.get_mut(&other).unwrap().ship;
        other_ship.position = Vec3::new(50.0, 0.0, 0.0);
        other_ship.velocity = Vec3::ZERO;

        scene.settle_all(NOON);

        let ship = &scene.pilots[&SESSION].ship;
        assert_ne!(ship.position, Vec3::ZERO);
        assert_ne!(ship.velocity, Vec3::new(10.0, 3.0, 0.0));
        assert_eq!(ship.course, course);
        assert_eq!(ship.speed_fraction, 0.6);
        assert!(
            scene.backlog.iter().any(|out| {
                out.session() == SESSION && action_names(out) == ["SetBallPosition", "SetBallVelocity"]
            }),
            "{:?}",
            scene.backlog
        );
    }
}

#[test]
fn audit_movement_jump_cloak_excludes_both_overlap_and_swept_collisions() {
    for (jump, start, velocity, span) in [
        (true, -50.0, 0.0, 0),
        (true, -1_000.0, 20_000.0, seconds(1)),
        (false, -50.0, 0.0, 0),
        (false, -1_000.0, 20_000.0, seconds(1)),
    ] {
        let mut scene = scene();
        let other = add_other_ship(&mut scene);
        let pilot = scene.pilots.get_mut(&other).unwrap();
        if jump {
            pilot.jump_cloaked = true;
        } else {
            pilot.cloak = crate::visibility::CloakState::Cloaked;
        }
        pilot.ship.position = Vec3::ZERO;
        pilot.ship.velocity = Vec3::ZERO;
        pilot.ship.course = Course::Stop;
        let pilot = scene.pilots.get_mut(&SESSION).unwrap();
        pilot.ship.position = Vec3::new(start, 0.0, 0.0);
        pilot.ship.velocity = Vec3::new(velocity, 0.0, 0.0);
        pilot.ship.course = Course::Stop;
        let mut free = pilot.ship.clone();
        motion::advance(&mut free, span as f64 / SECOND as f64, None);

        scene.settle_all(NOON + span);

        assert_eq!(scene.pilots[&SESSION].ship.position, free.position);
        assert_eq!(scene.pilots[&SESSION].ship.velocity, free.velocity);
        assert_eq!(scene.pilots[&other].ship.position, Vec3::ZERO);
        assert_eq!(scene.pilots[&other].ship.velocity, Vec3::ZERO);
        scene.cancel_stargate_jump_cloak(other, NOON + span);
        scene.pilots.get_mut(&other).unwrap().cloak = crate::visibility::CloakState::Uncloaked;
        let pilot = scene.pilots.get_mut(&SESSION).unwrap();
        pilot.ship.position = Vec3::new(start, 0.0, 0.0);
        pilot.ship.velocity = Vec3::new(velocity, 0.0, 0.0);
        pilot.ship.course = Course::Stop;

        scene.settle_all(NOON + 2 * span);

        assert_ne!(scene.pilots[&SESSION].ship.position, free.position);
        assert_ne!(scene.pilots[&other].ship.position, Vec3::ZERO);
    }
}

#[test]
fn a_ship_inside_the_sphere_of_a_structure_is_not_bumped_out_of_it() {
    let mut scene = scene();
    let mut keepstar = structure_placement(&scene, NOON);
    keepstar.type_id = 35_834;
    keepstar.radius = 150_000.0;
    keepstar.position = [0.0, 0.0, 5.0e9];
    scene.place_structure(keepstar, NOON);
    let body = &scene.system.bodies[scene.structure_index(STRUCTURE).unwrap()];
    let (door, _) = super::docking::undock_place(body, 25);
    // undocked from it, and ejected, boarded or brought there without an undock
    for leaving in [Some(STRUCTURE), None] {
        let pilot = scene.pilots.get_mut(&SESSION).unwrap();
        pilot.protected_until = 0;
        pilot.leaving_station = leaving;
        pilot.ship.position = door;
        pilot.ship.velocity = Vec3::ZERO;
        pilot.ship.course = Course::Stop;
        scene.settle_all(NOON);
        assert_eq!(scene.pilots[&SESSION].ship.position, door);
    }
}

#[test]
fn a_bump_against_a_body_deflects_heading_used_by_a_micro_jump() {
    let mut scene = scene();
    make_stations_solid(&mut scene);
    let station = scene.system.body(STATION).unwrap().clone();
    let radius = scene.pilots[&SESSION].ship.spec.radius;
    {
        let pilot = scene.pilots.get_mut(&SESSION).unwrap();
        pilot.ship.position = Vec3::new(
            station.position.x + station.radius + radius - 10.0,
            station.position.y,
            station.position.z,
        );
        pilot.ship.velocity = Vec3::new(-10.0, 10.0, 0.0);
        pilot.ship.direction = Vec3::new(-1.0, 0.0, 0.0);
    }

    scene.settle_all(NOON);

    let bumped = &scene.pilots[&SESSION].ship;
    let from = bumped.position;
    let heading = bumped.direction;
    let dx = from.x - station.position.x;
    let dy = from.y - station.position.y;
    let dz = from.z - station.position.z;
    let surface_gap = dx.hypot(dy).hypot(dz) - radius - station.radius;
    assert!(surface_gap >= -1e-6);
    assert!(bumped.velocity.x > 0.0);
    assert!(heading.y > 0.0);

    scene.perform_micro_jump(SESSION, 100.0, NOON);
    let jumped = &scene.pilots[&SESSION].ship;
    assert!((jumped.position.x - from.x - heading.x * 100.0).abs() < 1e-6);
    assert!((jumped.position.y - from.y - heading.y * 100.0).abs() < 1e-6);
    assert!((jumped.position.z - from.z - heading.z * 100.0).abs() < 1e-6);
}

#[test]
fn ships_cannot_pass_through_each_other_in_one_settlement() {
    check_crossing_ships(false);
    check_crossing_ships(true);
}

fn check_crossing_ships(unrelated_command: bool) {
    let mut scene = scene();
    let other = add_other_ship(&mut scene);
    let distant = other + 1;
    let mut distant_spec = spec();
    distant_spec.ship_id += 2;
    distant_spec.character_id += 2;
    distant_spec.owner_id += 2;
    distant_spec.modules[0].item_id += 2;
    scene.undock(distant, distant_spec, STATION, NOON).unwrap();
    scene.pilots.get_mut(&distant).unwrap().ship.position = Vec3::new(0.0, 1.0e6, 0.0);
    {
        let ship = &mut scene.pilots.get_mut(&SESSION).unwrap().ship;
        ship.position = Vec3::new(-100.0, 0.0, 0.0);
        ship.velocity = Vec3::new(100_000.0, 0.0, 0.0);
        ship.direction = Vec3::new(1.0, 0.0, 0.0);
        ship.course = Course::Stop;
    }
    {
        let ship = &mut scene.pilots.get_mut(&other).unwrap().ship;
        ship.position = Vec3::new(100.0, 0.0, 0.0);
        ship.velocity = Vec3::new(-100_000.0, 0.0, 0.0);
        ship.direction = Vec3::new(-1.0, 0.0, 0.0);
        ship.course = Course::Stop;
    }
    let mut unchecked_a = scene.pilots[&SESSION].ship.clone();
    let mut unchecked_b = scene.pilots[&other].ship.clone();
    motion::advance(&mut unchecked_a, 1.0, None);
    motion::advance(&mut unchecked_b, 1.0, None);
    assert!(unchecked_a.position.x > unchecked_b.position.x);
    let at = NOON + seconds(1);
    if unrelated_command {
        scene.command(distant, Command::SetSpeedFraction(0.5), at);
    }
    scene.settle_all(at);

    let a = &scene.pilots[&SESSION].ship;
    let b = &scene.pilots[&other].ship;
    let dx = b.position.x - a.position.x;
    let dy = b.position.y - a.position.y;
    let dz = b.position.z - a.position.z;
    assert!(a.position.x < b.position.x);
    assert!(dx.hypot(dy).hypot(dz) >= a.spec.radius + b.spec.radius - 1e-6);
    assert!(a.velocity.x < 0.0 && b.velocity.x > 0.0);
}

#[test]
fn settling_at_an_older_time_does_not_rewind_or_double_advance_motion() {
    let mut actual = scene();
    let mut reference = scene();
    for moving in [&mut actual, &mut reference] {
        moving.command(SESSION, Command::GotoDirection(Vec3::new(1.0, 0.0, 0.0)), NOON);
        moving.command(SESSION, Command::SetSpeedFraction(0.75), NOON);
        moving.settle_all(NOON + seconds(10));
    }

    let settled_at = NOON + seconds(10);
    let position = actual.pilots[&SESSION].ship.position;
    let old_time_position = actual.ship(SESSION, NOON + seconds(5)).unwrap().position;
    assert_eq!(old_time_position, position);
    assert_eq!(actual.pilots[&SESSION].settled_at, settled_at);

    let next_tick = NOON + seconds(11);
    actual.settle_all(next_tick);
    reference.settle_all(next_tick);
    let actual_ship = &actual.pilots[&SESSION].ship;
    let reference_ship = &reference.pilots[&SESSION].ship;
    assert_ne!(actual_ship.position, position);
    assert_eq!(actual_ship.position, reference_ship.position);
    assert_eq!(actual_ship.velocity, reference_ship.velocity);
    assert_eq!(actual.pilots[&SESSION].settled_at, next_tick);
}

#[test]
fn a_ship_cannot_pass_through_a_solid_body_in_one_settlement() {
    let mut scene = scene();
    make_stations_solid(&mut scene);
    let station = scene.system.body(STATION).unwrap().clone();
    {
        let pilot = scene.pilots.get_mut(&SESSION).unwrap();
        pilot.protected_until = 0;
        pilot.ship.position = Vec3::new(
            station.position.x - station.radius - pilot.ship.spec.radius - 100.0,
            station.position.y,
            station.position.z,
        );
        pilot.ship.velocity = Vec3::new(100_000.0, 0.0, 0.0);
        pilot.ship.direction = Vec3::new(1.0, 0.0, 0.0);
        pilot.ship.course = Course::Stop;
    }
    let mut unchecked = scene.pilots[&SESSION].ship.clone();
    motion::advance(&mut unchecked, 1.0, None);
    assert!(unchecked.position.x > station.position.x + station.radius + unchecked.spec.radius);

    scene.settle_all(NOON + seconds(1));

    let ship = &scene.pilots[&SESSION].ship;
    let gap = station.position.x - ship.position.x - station.radius - ship.spec.radius;
    assert!(gap >= -1e-6);
    assert!(ship.velocity.x < 0.0);
}

#[test]
fn a_ship_just_outside_a_solid_body_does_not_bump() {
    let mut scene = scene();
    make_stations_solid(&mut scene);
    let station = scene.system.body(STATION).unwrap().clone();
    let pilot = scene.pilots.get_mut(&SESSION).unwrap();
    pilot.protected_until = 0;
    pilot.ship.position = Vec3::new(
        station.position.x + station.radius + pilot.ship.spec.radius + 1.0,
        station.position.y,
        station.position.z,
    );
    pilot.ship.velocity = Vec3::new(-10.0, 0.0, 0.0);
    let position = pilot.ship.position;
    let velocity = pilot.ship.velocity;

    scene.settle_all(NOON);

    let ship = &scene.pilots[&SESSION].ship;
    assert_eq!(ship.position.x, position.x);
    assert_eq!(ship.position.y, position.y);
    assert_eq!(ship.position.z, position.z);
    assert_eq!(ship.velocity.x, velocity.x);
    assert_eq!(ship.velocity.y, velocity.y);
    assert_eq!(ship.velocity.z, velocity.z);
}

#[test]
fn a_ship_leaving_its_station_is_not_bumped_by_it_when_it_first_moves() {
    // a station whose sphere holds the undock point of its type (about 5.4 km from the centre, 0.34 of a 16 km radius, as recorded)
    let mut scene = scene_with_station_type(1531, 16_000.0);
    let station = scene.system.body(STATION).unwrap().clone();
    let radius = scene.pilots[&SESSION].ship.spec.radius;
    // the surface gap to the station: negative while the ship is in its sphere
    let gap = |scene: &Scene| {
        let ship = &scene.pilots[&SESSION].ship;
        let (dx, dy, dz) = (
            ship.position.x - station.position.x,
            ship.position.y - station.position.y,
            ship.position.z - station.position.z,
        );
        dx.hypot(dy).hypot(dz) - radius - station.radius
    };
    assert!(gap(&scene) < 0.0, "the undock point is inside the station's sphere");

    let first_move = NOON + seconds(1);
    scene.command(SESSION, Command::SetSpeedFraction(0.5), first_move);
    let told = scene.poll(first_move + seconds(1));

    assert!(gap(&scene) < 0.0, "the ship is still leaving the station");
    let names: Vec<&str> = told
        .iter()
        .filter_map(|o| match o {
            Out::Notify { name, .. } => Some(*name),
            _ => None,
        })
        .collect();
    assert!(!names.contains(&"DoDestinyUpdate"), "{names:?}");
}

#[test]
fn non_finite_collision_positions_and_radii_are_ignored() {
    let mut scene = scene();
    let other = add_other_ship(&mut scene);
    {
        let ship = &mut scene.pilots.get_mut(&SESSION).unwrap().ship;
        ship.position = Vec3::ZERO;
        ship.velocity = Vec3::new(1.0, 2.0, 3.0);
    }
    {
        let ship = &mut scene.pilots.get_mut(&other).unwrap().ship;
        ship.position = Vec3::new(f64::NAN, 0.0, 0.0);
        ship.spec.radius = f64::INFINITY;
    }
    Arc::make_mut(&mut scene.system).bodies.push(celestial(60_000_002, BodyKind::Moon, 0, f64::NAN));

    scene.settle_all(NOON);

    let ship = &scene.pilots[&SESSION].ship;
    assert_eq!(ship.position, Vec3::ZERO);
    assert_eq!(ship.velocity, Vec3::new(1.0, 2.0, 3.0));
}

#[test]
fn tick_perf_collision_candidates_preserve_solver_order_after_a_bump() {
    use super::collision_index::{Bounds, CollisionIndex};
    let pos = |x| Vec3::new(x, 0.0, 0.0);
    let sphere = |x| Bounds::sphere(pos(x), 10.0);
    // Spatial order differs from session order. No narrow-phase calls for 100 separated hulls.
    let places: Vec<_> = (0..100).map(|i| f64::from((i * 37) % 100) * 100.0).collect();
    let index = CollisionIndex::new(places.iter().map(|&x| sphere(x)));
    let mut candidates = Vec::new();
    for (i, &x) in places.iter().enumerate() {
        index.candidates(sphere(x), i + 1, &mut candidates);
        assert!(candidates.is_empty());
    }
    index.candidates(Bounds::path(pos(0.0), pos(3000.0), 10.0), 0, &mut candidates);
    assert!(candidates.is_sorted());
    assert!(places.iter().enumerate().all(|(i, &x)| x > 3000.0 || candidates.contains(&i)));

    let mut world = (*system()).clone();
    world.bodies.clear();
    let mut scene = Scene::new(Arc::new(world));
    let mut expected = Vec::new();
    for (i, x) in [0.0, 1.0, -25.0].into_iter().enumerate() {
        let mut hull = spec();
        hull.ship_id += i as i64;
        hull.radius = 10.0;
        let session = SESSION + i as u64;
        scene.enter_in_space(session, hull, [x, 0.0, 0.0], [1.0, 0.0, 0.0], NOON).unwrap();
        expected.push(scene.pilots[&session].ship.clone());
    }
    for _ in 0..4 {
        for i in 0..expected.len() {
            for j in i + 1..expected.len() {
                let (left, right) = expected.split_at_mut(j);
                bump_ships(&mut left[i], &mut right[0]);
            }
        }
    }
    scene.resolve_collisions(NOON, None, None);
    for (pilot, expected) in scene.pilots.values().zip(expected) {
        assert_eq!(pilot.ship.position, expected.position);
        assert_eq!(pilot.ship.velocity, expected.velocity);
    }

    // Replace the system geometry after the empty body index has been used.
    let body = celestial(123, BodyKind::Moon, 0, 0.0);
    Arc::make_mut(&mut scene.system).bodies.push(body.clone());
    scene.resolve_collisions(NOON, None, None);
    for pilot in scene.pilots.values() {
        assert!(pilot.ship.position.x.abs() >= body.radius + pilot.ship.spec.radius);
    }
}

#[test]
fn coincident_ships_separate_along_a_deterministic_axis() {
    let mut scene = scene();
    let other = add_other_ship(&mut scene);
    scene.pilots.get_mut(&SESSION).unwrap().ship.position = Vec3::new(0.0, 0.0, 0.0);
    scene.pilots.get_mut(&other).unwrap().ship.position = Vec3::new(0.0, 0.0, 0.0);

    scene.settle_all(NOON);

    let a = &scene.pilots[&SESSION].ship;
    let b = &scene.pilots[&other].ship;
    let dx = b.position.x - a.position.x;
    let dy = b.position.y - a.position.y;
    let dz = b.position.z - a.position.z;
    let separation = dx.hypot(dy).hypot(dz);
    assert!(separation >= a.spec.radius + b.spec.radius - 1e-6);
    assert!(a.position.x < b.position.x);
    assert!(a.position.x.is_finite() && b.position.x.is_finite());
}

#[test]
fn collisions_between_unbound_ships_do_not_consume_output_stamps() {
    let mut scene = scene();
    let other = add_other_ship(&mut scene);
    for session in [SESSION, other] {
        let ship = &mut scene.pilots.get_mut(&session).unwrap().ship;
        ship.position = Vec3::ZERO;
        ship.velocity = Vec3::ZERO;
        ship.speed_fraction = 0.0;
        ship.course = Course::Stop;
    }
    let stamp = scene.next_stamp;

    scene.settle_all(NOON + seconds(1));

    let a = &scene.pilots[&SESSION].ship;
    let b = &scene.pilots[&other].ship;
    let distance = speed_of(vector_sub(b.position, a.position));
    assert!(distance >= a.spec.radius + b.spec.radius - 1e-6);
    assert_eq!(scene.next_stamp, stamp);
    assert!(scene.backlog.is_empty());
}

#[test]
fn a_direction_is_answered_as_a_unit_vector_and_turns_the_ship() {
    let mut scene = scene();
    let out = scene.command(SESSION, Command::GotoDirection(Vec3::new(0.0, 3.0, 4.0)), NOON);
    assert_eq!(action_names(&out[0]), ["GotoDirection"]);
    let ship = scene.ship(SESSION, NOON).unwrap();
    assert_eq!((ship.direction.x, ship.direction.y, ship.direction.z), (0.0, 0.6, 0.8));
    // a direction with no length is no direction
    let out = scene.command(SESSION, Command::GotoDirection(Vec3::ZERO), NOON);
    assert_eq!(out, [Out::Refused { session: SESSION, command: 2, reason: "NO_DIRECTION" }]);
}

#[test]
fn a_speed_fraction_stays_between_nothing_and_everything() {
    let mut scene = scene();
    scene.command(SESSION, Command::SetSpeedFraction(7.0), NOON);
    assert_eq!(scene.ship(SESSION, NOON).unwrap().speed_fraction, 1.0);
    scene.command(SESSION, Command::SetSpeedFraction(-1.0), NOON);
    assert_eq!(scene.ship(SESSION, NOON).unwrap().speed_fraction, 0.0);
    scene.command(SESSION, Command::SetSpeedFraction(f64::NAN), NOON);
    assert_eq!(scene.ship(SESSION, NOON).unwrap().speed_fraction, 0.0);
}

#[test]
fn a_command_from_a_session_with_no_ship_is_refused() {
    let out = Scene::new(system()).command(9, Command::Stop, NOON);
    assert_eq!(out, [Out::Refused { session: 9, command: 3, reason: "NO_SHIP_IN_SPACE" }]);
}

#[test]
fn docking_needs_the_station_to_be_close_and_to_exist() {
    let mut scene = scene();
    // 10 km off the station's surface
    scene.pilots.get_mut(&SESSION).unwrap().ship.position =
        Vec3::new(1_000_000.0 + 1_000.0 + 47.0 + 10_000.0, 0.0, 0.0);
    let out = scene.command(SESSION, Command::Dock { station_id: STATION }, NOON);
    assert_eq!(actions_of(&out[0]), [("GotoPoint".into(), vec![real(1_000_000.0), real(0.0), real(0.0)])]);
    assert_eq!(out[1], Out::Approaching { session: SESSION, command: 4, distance: 10_000.0 });
    assert_eq!(out.len(), 2);
    let out = scene.command(SESSION, Command::Dock { station_id: 42 }, NOON);
    assert_eq!(out, [Out::Refused { session: SESSION, command: 4, reason: "STATION_NOT_FOUND" }]);
    assert!(scene.contains(SESSION));
}

#[test]
fn a_ship_in_a_doomsdays_windows_does_not_dock_until_they_pass() {
    let mut scene = near_the_station();
    let pilot = scene.pilots.get_mut(&SESSION).unwrap();
    pilot.immobile_until = NOON + seconds(30);
    pilot.no_jump_until = NOON + seconds(300);
    let held = scene.command(SESSION, Command::Dock { station_id: STATION }, NOON + seconds(1));
    assert_eq!(
        held,
        [Out::Refused { session: SESSION, command: 4, reason: "IMMOBILE" }],
        "held by the immobility window"
    );
    let no_jump = scene.command(SESSION, Command::Dock { station_id: STATION }, NOON + seconds(31));
    assert_eq!(
        no_jump,
        [Out::Refused { session: SESSION, command: 4, reason: "DOCKING_BLOCKED" }],
        "in the no-jump window"
    );
    let after = scene.command(SESSION, Command::Dock { station_id: STATION }, NOON + seconds(301));
    assert!(!after.iter().any(|o| matches!(o, Out::Refused { .. })), "after both windows: {after:?}");
}

#[test]
fn a_disrupted_ship_is_refused_warp_docking_and_jump_until_the_debuff_passes() {
    let mut scene = near_the_station();
    let pilot = scene.pilots.get_mut(&SESSION).unwrap();
    pilot.disrupted_until = NOON + seconds(60);
    let docked = scene.command(SESSION, Command::Dock { station_id: STATION }, NOON + seconds(1));
    assert_eq!(
        docked,
        [Out::Refused { session: SESSION, command: 4, reason: "DOCKING_DISRUPTED" }],
        "no docking while disrupted"
    );
    let warped = scene.command(
        SESSION,
        Command::WarpToPoint { destination: Vec3::new(5_000_000.0, 0.0, 0.0), range: 0.0 },
        NOON + seconds(1),
    );
    assert_eq!(warped.len(), 1, "{warped:?}");
    assert!(
        matches!(warped[0], Out::Refused { reason: "WARP_DISRUPTED", .. }),
        "no warp while disrupted: {warped:?}"
    );
    let jumped = scene.command(
        SESSION,
        Command::Jump { gate_id: STATION, destination_gate: STATION },
        NOON + seconds(1),
    );
    assert!(
        matches!(jumped.as_slice(), [Out::Refused { reason: "JUMP_DISRUPTED", .. }]),
        "no jump while disrupted: {jumped:?}"
    );
    let after = scene.command(SESSION, Command::Dock { station_id: STATION }, NOON + seconds(61));
    assert!(!after.iter().any(|o| matches!(o, Out::Refused { .. })), "after the debuff: {after:?}");
}

fn near_the_station() -> Scene {
    let mut scene = Scene::new(system());
    let mut near = spec();
    near.max_velocity = 0.0;
    scene.undock(SESSION, near, STATION, NOON).unwrap();
    // 8 km out at the reference's spawn distance is beyond range for a small station: stand 500 m off its surface
    let pilot = scene.pilots.get_mut(&SESSION).unwrap();
    pilot.ship.position = Vec3::new(1_000_000.0 + 1_000.0 + 47.0 + 500.0, 0.0, 0.0);
    scene
}

#[test]
fn an_accepted_docking_stops_the_ship_and_takes_four_seconds() {
    let mut scene = near_the_station();
    let out = scene.command(SESSION, Command::Dock { station_id: STATION }, NOON);
    assert!(
        matches!(&out[0], Out::Notify { name: "OnDockingAccepted", id_type: "charid", args, .. } if args == &[Value::Int(STATION)])
    );
    assert_eq!(action_names(&out[1]), ["SetBallMassive", "Stop"]);
    assert_eq!(out[2], Out::Accepted { session: SESSION, command: 4, at: NOON });

    assert!(scene.poll(NOON + seconds(3)).is_empty());
    assert!(scene.contains(SESSION));
    assert_eq!(
        scene.poll(NOON + seconds(4)),
        [Out::Accepted { session: SESSION, command: DOCKING_READY_COMMAND, at: STATION }]
    );
    assert!(scene.contains(SESSION), "the host decides after the docking delay");
    assert_eq!(
        scene.command(
            SESSION,
            Command::DockingDecision { station_id: STATION, allowed: true },
            NOON + seconds(4),
        ),
        [Out::Docked { session: SESSION, station_id: STATION, condition: Condition::FULL }]
    );
    assert!(!scene.contains(SESSION));
    assert!(scene.poll(NOON + seconds(9)).is_empty(), "docked once");
}

#[test]
fn a_denied_docking_decision_releases_the_ship_and_cannot_be_replayed() {
    let mut scene = near_the_station();
    scene.command(SESSION, Command::Dock { station_id: STATION }, NOON);

    assert_eq!(
        scene.command(
            SESSION,
            Command::DockingDecision { station_id: STATION, allowed: true },
            NOON + seconds(1),
        ),
        [],
        "the host cannot finish a docking before the four second delay"
    );
    assert!(scene.contains(SESSION));
    assert_eq!(
        scene.poll(NOON + seconds(4)),
        [Out::Accepted { session: SESSION, command: DOCKING_READY_COMMAND, at: STATION }]
    );
    assert_eq!(
        scene.command(
            SESSION,
            Command::DockingDecision { station_id: STATION + 1, allowed: true },
            NOON + seconds(4),
        ),
        [],
        "the decision must name the pending dock target"
    );
    assert!(scene.contains(SESSION));

    let denied = scene.command(
        SESSION,
        Command::DockingDecision { station_id: STATION, allowed: false },
        NOON + seconds(4),
    );
    assert_eq!(action_names(&denied[0]), ["SetBallMassive"]);
    assert!(scene.contains(SESSION), "a denied dock leaves the ship in space");
    assert!(
        scene
            .command(
                SESSION,
                Command::DockingDecision { station_id: STATION, allowed: true },
                NOON + seconds(4),
            )
            .is_empty(),
        "a later decision cannot reuse the denied docking"
    );
    assert!(scene.contains(SESSION));
}

#[test]
fn docking_stops_running_modules_before_the_ship_leaves_only_when_approved() {
    use crate::modules::tests::{afterburner, effect_states};

    for allowed in [false, true] {
        let mut scene = near_the_station();
        scene.bind(SESSION, NOON);
        scene.pilots.get_mut(&SESSION).unwrap().ship.spec.scan_resolution = 1.0e12;
        scene.target_order(SESSION, crate::targeting::Order::Lock(STATION), NOON);
        assert_eq!(scene.locked_by(SESSION), [STATION]);
        let effect = afterburner();
        let module = effect.module_id;
        let started = scene.activate(SESSION, effect, NOON);
        assert_eq!(effect_states(&started, SESSION, module), [true]);
        scene.command(SESSION, Command::Dock { station_id: STATION }, NOON);
        let now = NOON + seconds(4);
        let ready = scene.poll(now);
        assert!(effect_states(&ready, SESSION, module).is_empty());
        let decision = Command::DockingDecision { station_id: STATION, allowed };
        let out = scene.command(SESSION, decision, now);
        if allowed {
            let dock = out.iter().position(|event| matches!(event, Out::Docked { .. })).unwrap();
            assert_eq!(effect_states(&out[..dock], SESSION, module), [false]);
            assert_eq!(out[..dock].iter().filter(|e| matches!(e, Out::ModuleEnded { .. })).count(), 1);
            assert!(effect_states(&out[dock..], SESSION, module).is_empty());
            assert!(out[..dock].iter().any(|event| matches!(
                event,
                Out::Notify { name: "OnTarget", args, .. } if args.first() == Some(&crate::wire::word("clear"))
            )));
        } else {
            assert!(effect_states(&out, SESSION, module).is_empty());
            assert_eq!(scene.pilots[&SESSION].modules.running_count(), 1);
        }
    }
}

#[test]
fn a_ship_that_docks_leaves_the_station_with_no_rack_heat() {
    // EVE.js resets the rack heat when the ship is healed on a dock (resetEntityRackHeat); here the ship is taken off the scene and the one
    // that undocks has none. Nothing of the heat is kept by the host.
    let mut scene = near_the_station();
    let profile = heat_profile_for_spec(1);
    let module_id = profile.modules[0].module_id;
    scene.set_heat_profile(SESSION, profile, NOON).unwrap();
    scene.set_module_overheat(SESSION, module_id, true, NOON).unwrap();
    scene.pilots.get_mut(&SESSION).unwrap().heat.levels = [40.0, 10.0, 5.0];
    scene.command(SESSION, Command::Dock { station_id: STATION }, NOON);
    assert_eq!(
        scene.poll(NOON + seconds(4)),
        [Out::Accepted { session: SESSION, command: DOCKING_READY_COMMAND, at: STATION }]
    );
    let told = scene.command(
        SESSION,
        Command::DockingDecision { station_id: STATION, allowed: true },
        NOON + seconds(4),
    );
    assert!(
        matches!(told.first(), Some(Out::Notify { session: SESSION, name: "OnGodmaShipEffect", args, .. })
        if args[1] == int(3175) && args[4] == int(0))
    );
    assert!(matches!(told.get(1), Some(Out::Docked { .. })));
    scene.undock(SESSION, spec(), STATION, NOON + seconds(10)).unwrap();
    assert!(scene.replay_overheat(SESSION, NOON + seconds(10)).is_empty());
    assert_eq!(scene.pilots[&SESSION].heat.levels, [0.0, 0.0, 0.0]);
}

#[test]
fn a_docking_asked_for_again_is_accepted_with_the_first_time_and_orders_are_ignored_meanwhile() {
    let mut scene = near_the_station();
    scene.command(SESSION, Command::Dock { station_id: STATION }, NOON);
    let again = scene.command(SESSION, Command::Dock { station_id: STATION }, NOON + seconds(1));
    assert_eq!(again, [Out::Accepted { session: SESSION, command: 4, at: NOON }]);
    assert_eq!(
        scene.command(SESSION, Command::SetSpeedFraction(1.0), NOON + seconds(1)),
        [Out::Refused { session: SESSION, command: 1, reason: "DOCKING" }]
    );
    assert_eq!(scene.ship(SESSION, NOON + seconds(1)).unwrap().speed_fraction, 0.0);
}

#[test]
fn docking_range_is_measured_between_surfaces_and_five_hundred_metres_is_in() {
    let dock_from = |gap: f64| {
        let mut scene = near_the_station();
        scene.pilots.get_mut(&SESSION).unwrap().ship.position =
            Vec3::new(1_000_000.0 + 1_000.0 + 47.0 + gap, 0.0, 0.0);
        scene.command(SESSION, Command::Dock { station_id: STATION }, NOON)
    };
    assert!(matches!(dock_from(500.0).last(), Some(Out::Accepted { .. })));
    assert!(matches!(dock_from(500.5).last(), Some(Out::Approaching { distance, .. }) if *distance == 500.5));
}

#[test]
fn an_upwell_structure_keeps_its_docking_range() {
    assert_eq!(docking_range(BodyKind::Structure), STRUCTURE_DOCKING_RANGE);
}

#[test]
fn a_ship_comes_out_of_a_big_station_within_docking_range_of_it_as_the_reference_ships_did() {
    // the docking range is measured from a sphere of the station's radius, and the undock points are inside it
    for station_type in [1531, 92_885, 1, 54] {
        let mut scene = scene_with_station_type(station_type, 70_000.0);
        let out = scene.command(SESSION, Command::Dock { station_id: STATION }, NOON);
        assert!(matches!(out.last(), Some(Out::Accepted { .. })), "type {station_type}: {out:?}");
    }
}

/// The arguments (without the ship's id) of the actions in an update, by name.
fn actions_of(out: &Out) -> Vec<(String, Vec<Value>)> {
    let Out::Notify { args, .. } = out else { return Vec::new() };
    let Some(Value::List(actions)) = args.first() else { return Vec::new() };
    actions
        .iter()
        .map(|a| {
            let Value::Tuple(pair) = a else { panic!("{a:?}") };
            let Value::Tuple(inner) = &pair[1] else { panic!("{:?}", pair[1]) };
            let Value::Str(name) = &inner[0] else { panic!("{:?}", inner[0]) };
            let Value::Tuple(args) = &inner[1] else { panic!("{:?}", inner[1]) };
            (name.to_string(), args[1..].to_vec())
        })
        .collect()
}

/// The complete wire arguments of an action, including its first object ID.
pub(super) fn full_actions_of(out: &Out) -> Vec<(String, Vec<Value>)> {
    let Out::Notify { args, .. } = out else { return Vec::new() };
    let Some(Value::List(actions)) = args.first() else { return Vec::new() };
    actions
        .iter()
        .map(|a| {
            let Value::Tuple(pair) = a else { panic!("{a:?}") };
            let Value::Tuple(inner) = &pair[1] else { panic!("{:?}", pair[1]) };
            let Value::Str(name) = &inner[0] else { panic!("{:?}", inner[0]) };
            let Value::Tuple(args) = &inner[1] else { panic!("{:?}", inner[1]) };
            (name.to_string(), args.to_vec())
        })
        .collect()
}

fn set_state_buffer(out: &Out) -> Vec<u8> {
    let Out::Notify { args, .. } = out else { panic!("{out:?}") };
    let Some(Value::List(actions)) = args.first() else { panic!("{out:?}") };
    let Value::Tuple(pair) = &actions[0] else { panic!("{:?}", actions[0]) };
    let Value::Tuple(inner) = &pair[1] else { panic!("{:?}", pair[1]) };
    assert!(matches!(&inner[0], Value::Str(name) if name == "SetState"));
    let Value::Tuple(arguments) = &inner[1] else { panic!("{:?}", inner[1]) };
    let Value::Object { args, .. } = &arguments[0] else { panic!("{:?}", arguments[0]) };
    let Value::Dict(fields) = &**args else { panic!("{:?}", args) };
    let (_, buffer) =
        fields.iter().find(|(key, _)| matches!(key, Value::Str(name) if name == "state")).unwrap();
    let Value::Buffer(bytes) = buffer else { panic!("{buffer:?}") };
    bytes.to_vec()
}

fn holds_ball_of(buffer: &[u8], ship_id: i64) -> bool {
    let needle = ship_id.to_le_bytes();
    buffer.windows(needle.len()).any(|window| window == needle)
}

fn cloak_mode_of(buffer: &[u8], ship_id: i64) -> u8 {
    let needle = ship_id.to_le_bytes();
    let offset = buffer.windows(needle.len()).position(|window| window == needle).unwrap();
    // A free ball stores 8-byte IDs, one mode byte, a 4-byte radius, three 8-byte coordinates, one flags byte,
    // and an 8-byte mass before the cloak mode.
    buffer[offset + 46]
}

fn accepted(command: u8, at: i64) -> Out {
    Out::Accepted { session: SESSION, command, at }
}

#[test]
fn a_ship_told_to_follow_says_so_and_a_repeat_says_nothing() {
    let mut scene = scene();
    let out = scene.command(SESSION, Command::FollowBall { target_id: STATION, range: 3_000.0 }, NOON);
    assert_eq!(
        actions_of(&out[0]),
        [("FollowBall".to_string(), vec![Value::Int(STATION), Value::Int(3_000)])]
    );
    assert_eq!(out[1], accepted(5, NOON));
    assert_eq!(out.len(), 2);
    // the same again, or within a metre of it, is done already
    let again =
        scene.command(SESSION, Command::FollowBall { target_id: STATION, range: 3_000.5 }, NOON + seconds(1));
    assert_eq!(again, [accepted(5, NOON + seconds(1))]);
    // another range is a new order, and a fraction of a metre is cut off
    let other =
        scene.command(SESSION, Command::FollowBall { target_id: STATION, range: 1_000.9 }, NOON + seconds(2));
    assert_eq!(
        actions_of(&other[0]),
        [("FollowBall".to_string(), vec![Value::Int(STATION), Value::Int(1_000)])]
    );
}

#[test]
fn a_ship_that_stands_still_is_set_going_by_the_command_that_follows_orbits_or_aligns() {
    let stopped = || {
        let mut scene = scene();
        scene.command(SESSION, Command::SetSpeedFraction(0.0), NOON);
        scene
    };
    let later = NOON + seconds(120);
    let speed_set = |out: &[Out]| {
        actions_of(&out[0]).into_iter().find(|(name, _)| name == "SetSpeedFraction").map(|(_, a)| a)
    };

    let follow =
        stopped().command(SESSION, Command::FollowBall { target_id: STATION, range: 1_000.0 }, later);
    assert_eq!(action_names(&follow[0]), ["FollowBall", "SetSpeedFraction"]);
    assert_eq!(speed_set(&follow), Some(vec![Value::Real(1.0)]));

    let orbit = stopped().command(SESSION, Command::Orbit { target_id: STATION, distance: 5_000.0 }, later);
    assert_eq!(action_names(&orbit[0]), ["Orbit", "SetSpeedFraction"]);
    assert_eq!(speed_set(&orbit), Some(vec![Value::Real(1.0)]));

    // aligning starts at three quarters
    let align = stopped().command(SESSION, Command::AlignTo { target_id: STATION }, later);
    assert_eq!(action_names(&align[0]), ["GotoDirection", "SetSpeedFraction"]);
    assert_eq!(speed_set(&align), Some(vec![Value::Real(0.75)]));

    let mut retained = scene();
    retained.command(SESSION, Command::SetSpeedFraction(0.5), NOON);
    retained.command(SESSION, Command::Stop, NOON + seconds(1));
    let follow = retained.command(SESSION, Command::FollowBall { target_id: STATION, range: 1_000.0 }, later);
    assert_eq!(action_names(&follow[0]), ["FollowBall"]);
    assert_eq!(retained.ship(SESSION, later).unwrap().speed_fraction, 0.5);

    // a ship already moving keeps its speed and says nothing of it
    let moving = scene().command(SESSION, Command::AlignTo { target_id: STATION }, later);
    assert_eq!(action_names(&moving[0]), ["GotoDirection"]);
}

#[test]
fn aligning_points_the_ship_at_the_body() {
    let mut scene = scene();
    let at = NOON + seconds(30);
    let position = scene.ship(SESSION, at).unwrap().position;
    let out = scene.command(SESSION, Command::AlignTo { target_id: STATION }, at);
    let (_, args) = actions_of(&out[0]).remove(0);
    let toward = motion::unit(Vec3::new(1_000_000.0 - position.x, -position.y, -position.z)).unwrap();
    let Some(Value::Real(x)) = args.first() else { panic!("{args:?}") };
    assert!((x - toward.x).abs() < 1e-12, "{x} against {}", toward.x);
    let ship = scene.ship(SESSION, at).unwrap();
    assert_eq!((ship.direction.x, ship.direction.y, ship.direction.z), (toward.x, toward.y, toward.z));
    assert_eq!(ship.course, Course::Goto);
}

#[test]
fn a_range_below_nothing_is_nothing() {
    let mut scene = scene();
    let out = scene.command(SESSION, Command::FollowBall { target_id: STATION, range: -100.0 }, NOON);
    assert_eq!(actions_of(&out[0]), [("FollowBall".to_string(), vec![Value::Int(STATION), Value::Int(0)])]);
    let out =
        scene.command(SESSION, Command::Orbit { target_id: STATION, distance: -1.0 }, NOON + seconds(1));
    assert_eq!(actions_of(&out[0]), [("Orbit".to_string(), vec![Value::Int(STATION), Value::Int(0)])]);
    assert_eq!(
        scene.ship(SESSION, NOON + seconds(1)).unwrap().course,
        Course::Orbit { target: STATION, distance: 0.0 }
    );
}

const PLANET: i64 = 40_000_001;

/// The test system with a planet 0.3 AU from the star, far from the station.
fn scene_with_a_planet() -> Scene {
    let mut world = (*system()).clone();
    world.bodies.push(Body {
        id: PLANET,
        type_id: 2015,
        group_id: 7,
        category_id: 2,
        owner_id: 0,
        name: "Testing III".to_string(),
        kind: BodyKind::Planet,
        position: Vec3::new(45_000_000_000.0, 0.0, 20_000_000_000.0),
        radius: 6_000_000.0,
        graphic_id: None,
        detail: Detail::None,
    });
    let mut scene = Scene::new(Arc::new(world));
    scene.undock(SESSION, spec(), STATION, NOON).unwrap();
    scene
}

#[test]
fn a_warp_to_what_is_not_there_or_too_near_is_refused() {
    let mut scene = scene_with_a_planet();
    let refused = |reason| vec![Out::Refused { session: SESSION, command: 8, reason }];
    assert_eq!(
        scene.command(SESSION, Command::WarpTo { target_id: 42, range: 0.0 }, NOON),
        refused("TARGET_NOT_FOUND")
    );
    // the station is a thousand kilometres away; 100 km off it, a warp there would end within 150 km of the ship
    scene.pilots.get_mut(&SESSION).unwrap().ship.position = Vec3::new(1_000_000.0 - 100_000.0, 0.0, 0.0);
    assert_eq!(
        scene.command(SESSION, Command::WarpTo { target_id: STATION, range: 0.0 }, NOON),
        refused("WARP_DISTANCE_TOO_CLOSE")
    );
    // and nothing was set going
    assert!(!matches!(scene.ship(SESSION, NOON).unwrap().course, Course::Warp { .. }));
}

#[test]
fn a_visible_asteroid_is_a_warp_target_at_the_entity_stop_distance() {
    let mut scene = scene_with_a_planet();
    scene.bind(SESSION, NOON);
    let ship = scene.ship(SESSION, NOON).unwrap();
    let origin = ship.position;
    let ship_radius = ship.spec.radius;
    let target = Vec3::new(origin.x + 300_000.0, origin.y, origin.z);
    let radius = 2_000.0;

    for (id, x) in
        [(41, target.x), (42, origin.x + 100_000.0), (43, origin.x + 2.0 * crate::visibility::GRID_BOX)]
    {
        scene.place_asteroid(
            crate::wreck::Asteroid {
                id,
                type_id: 1230,
                group_id: 450,
                category_id: 25,
                name: "Veldspar".into(),
                graphic_id: None,
                position: Vec3::new(x, origin.y, origin.z),
                direction: Vec3::new(1.0, 0.0, 0.0),
                radius,
                units_remaining: 100,
            },
            NOON,
        );
    }

    for (target_id, reason) in
        [(42, "WARP_DISTANCE_TOO_CLOSE"), (43, "TARGET_NOT_FOUND"), (44, "TARGET_NOT_FOUND")]
    {
        assert_eq!(
            scene.command(SESSION, Command::WarpTo { target_id, range: 0.0 }, NOON),
            vec![Out::Refused { session: SESSION, command: 8, reason }]
        );
    }

    for command in
        [Command::FollowBall { target_id: 42, range: 0.0 }, Command::Orbit { target_id: 42, distance: 100.0 }]
    {
        assert!(matches!(scene.command(SESSION, command, NOON).last(), Some(Out::Accepted { .. })));
    }
    assert!(matches!(scene.command(SESSION, Command::PositionOf { target_id: 42 }, NOON).last(),
        Some(Out::Position { radius: Some(r), .. }) if *r == radius));
    scene.remove_asteroid(42, true, NOON);
    assert_eq!(scene.pilots[&SESSION].ship.course, Course::Stop);
    let warp = scene.command(SESSION, Command::WarpTo { target_id: 41, range: 0.0 }, NOON);
    assert!(matches!(warp.last(), Some(Out::Accepted { command: 8, .. })), "{warp:?}");
    assert!(matches!(
        scene.ship(SESSION, NOON).unwrap().course,
        Course::Warp { raw_destination, stop_distance, .. }
            if distance_between(raw_destination, target) <= 2_500.0 && stop_distance == radius + 2.0 * ship_radius
    ));
}

#[test]
fn warp_jitter_is_applied_once_after_the_minimum_distance_check() {
    let mut scene = scene_with_a_planet();
    let origin = scene.ship(SESSION, NOON).unwrap().position;
    let destination = Vec3::new(origin.x + 150_000.0, origin.y, origin.z);
    let mut landings = Vec::new();
    for _ in 0..64 {
        let short = Command::WarpToPoint { destination, range: 1.0 };
        assert!(matches!(
            scene.command(SESSION, short, NOON).last(),
            Some(Out::Refused { reason: "WARP_DISTANCE_TOO_CLOSE", .. })
        ));
        let order = Command::WarpToPoint { destination, range: 0.0 };
        let told = scene.command(SESSION, order, NOON);
        assert!(matches!(told.last(), Some(Out::Accepted { command: 21, .. })));
        let Course::Warp { raw_destination, target_point, .. } = scene.pilots[&SESSION].ship.course else {
            panic!("missing warp");
        };
        assert_eq!(raw_destination, target_point);
        assert!(distance_between(destination, target_point) <= 2_500.0);
        assert!(!landings.contains(&target_point));
        landings.push(target_point);
        scene.command(SESSION, Command::Stop, NOON);
    }
    assert!(landings.iter().any(|p| p.x < destination.x));
    assert!(landings.iter().any(|p| p.x > destination.x));
}

#[test]
fn warp_regression_capacitor_is_spent_once_and_limits_the_warp_at_range() {
    for (charge, reached_au, partial) in [(75.0, 2.0, false), (25.0, 1.0, true)] {
        let mut scene = scene_with_a_planet();
        let pilot = scene.pilots.get_mut(&SESSION).unwrap();
        pilot.ship.spec.warp_capacitor_need = 25.0 / pilot.ship.spec.mass;
        pilot.modules = crate::modules::Modules::with_charge(100.0, 0.0, charge / 100.0, NOON);
        let p = pilot.ship.position;
        let point = |au| Vec3::new(p.x + au * warp::ONE_AU, p.y, p.z);
        let order = Command::WarpToPoint { destination: point(2.0), range: 25_000.0 };
        let out = scene.command(SESSION, order, NOON);
        assert!(matches!(out.last(), Some(Out::Accepted { .. })), "{out:?}");
        let pilot = &scene.pilots[&SESSION];
        let Course::Warp { raw_destination, target_point, stop_distance, .. } = pilot.ship.course else {
            panic!("missing warp");
        };
        assert!(distance_between(point(reached_au), raw_destination) <= 2_500.0);
        let formation_anchor = scene.current_warp_destination(SESSION);
        let requested_landing = Vec3::new(point(2.0).x - 25_000.0, p.y, p.z);
        assert!(
            matches!(formation_anchor.last(), Some(Out::Position { position, .. }) if *position == requested_landing)
        );
        assert!((distance_between(raw_destination, target_point) - 25_000.0).abs() < 0.01);
        assert_eq!(stop_distance, 25_000.0);
        let travelled_au = distance_between(p, raw_destination) / warp::ONE_AU;
        if partial {
            assert!((travelled_au - 1.0).abs() < 1e-12);
        }
        let remaining = if partial { 0.0 } else { charge - 25.0 * travelled_au };
        let charge_update = out
            .iter()
            .position(|event| matches!(event, Out::Notify { name: "OnModuleAttributeChanges", .. }))
            .unwrap();
        let power_message = out.iter().position(|event| {
            matches!(event,
            Out::Notify { name: "OnEffectMessage", args, .. }
                if args.as_ref() == [Value::Str("WarpingWithAvailablePower".into()), Value::Dict(vec![])])
        });
        if partial {
            assert!(power_message.is_some_and(|at| at > charge_update));
        } else {
            assert_eq!(power_message, None);
        }
        assert!((pilot.modules.capacitor.as_ref().unwrap().charge_at(NOON) - remaining).abs() < 1e-6);
        assert!(matches!(
            scene.command(SESSION, order, NOON).last(),
            Some(Out::Refused { reason: "IN_WARP", .. })
        ));
        assert!(
            (scene.pilots[&SESSION].modules.capacitor.as_ref().unwrap().charge_at(NOON) - remaining).abs()
                < 1e-6
        );
    }
}

#[test]
fn a_short_coordinate_warp_stops_at_the_requested_range() {
    let mut scene = scene_with_a_planet();
    let origin = scene.ship(SESSION, NOON).unwrap().position;
    let destination = Vec3::new(origin.x + 1_000_000.0, origin.y, origin.z);
    let range = 25_000.0;
    let start = NOON + seconds(1);

    let told = scene.command(SESSION, Command::WarpToPoint { destination, range }, start);
    assert!(matches!(told.last(), Some(Out::Accepted { command: 21, .. })));

    let Course::Warp { raw_destination, .. } = scene.pilots[&SESSION].ship.course else {
        panic!("missing warp");
    };
    assert!(distance_between(raw_destination, destination) <= 2_500.0);
    let mut at = start;
    for _ in 0..2_400 {
        at += 2_500_000;
        scene.poll(at);
        if scene.ship(SESSION, at).is_some_and(|ship| ship.course == Course::Stop) {
            break;
        }
    }

    let ship = scene.ship(SESSION, at).unwrap();
    let distance = distance_between(raw_destination, ship.position);
    assert_eq!(ship.course, Course::Stop);
    assert!((distance - range).abs() < 1_000.0, "stopped {distance}m from the destination");
}

#[test]
fn a_warp_range_cannot_extend_past_the_destination() {
    let mut scene = scene_with_a_planet();
    scene.pilots.get_mut(&SESSION).unwrap().ship.position = Vec3::new(1_000_000.0, 0.0, 0.0);

    let refused = scene.command(
        SESSION,
        Command::WarpToPoint {
            destination: Vec3::new(2_000_000.0, 3_000_000.0, 4_000_000.0),
            range: 10_000_000.0,
        },
        NOON,
    );

    assert!(matches!(refused.as_slice(), [Out::Refused { reason: "BAD_WARP_POINT", .. }]), "{refused:?}");
    assert!(!matches!(scene.ship(SESSION, NOON).unwrap().course, Course::Warp { .. }));
}

#[test]
fn a_negative_warp_range_is_refused_without_starting_warp() {
    let mut scene = scene_with_a_planet();

    let refused = scene.command(
        SESSION,
        Command::WarpToPoint { destination: Vec3::new(2_000_000.0, 3_000_000.0, 4_000_000.0), range: -1.0 },
        NOON,
    );

    assert!(matches!(refused.as_slice(), [Out::Refused { reason: "BAD_WARP_POINT", .. }]), "{refused:?}");
    assert!(!matches!(scene.ship(SESSION, NOON).unwrap().course, Course::Warp { .. }));
}

#[test]
fn a_warp_point_with_an_overflowing_distance_is_refused_without_starting_warp() {
    let mut scene = scene_with_a_planet();

    let refused = scene.command(
        SESSION,
        Command::WarpToPoint { destination: Vec3::new(1.0e200, 0.0, 0.0), range: 0.0 },
        NOON,
    );

    assert!(matches!(refused.as_slice(), [Out::Refused { reason: "BAD_WARP_POINT", .. }]), "{refused:?}");
    assert!(!matches!(scene.ship(SESSION, NOON).unwrap().course, Course::Warp { .. }));
}

#[test]
fn fleet_warp_queries_return_positions_without_moving_the_commander() {
    let mut scene = scene_with_a_planet();
    let body_position = scene.system.body(PLANET).unwrap().position;
    let body_radius = scene.system.body(PLANET).unwrap().radius;

    assert!(matches!(
        scene.command(SESSION, Command::PositionOf { target_id: PLANET }, NOON).last(),
        Some(Out::Position { command: 23, position, direction: None, radius: Some(radius), .. })
            if *position == body_position && *radius == body_radius
    ));
    let resolved = scene.command(SESSION, Command::ResolveWarpTarget { target_id: PLANET, range: 0.0 }, NOON);
    assert!(matches!(resolved.last(), Some(Out::Position { command: 22, .. })));
    assert!(!matches!(scene.ship(SESSION, NOON).unwrap().course, Course::Warp { .. }));
}

#[test]
fn a_fleet_member_ship_is_a_warp_target_in_its_system() {
    let mut scene = scene_with_a_planet();
    let mut target_spec = spec();
    target_spec.ship_id += 1;
    target_spec.character_id += 1;
    target_spec.owner_id += 1;
    target_spec.modules.clear();
    scene.undock(SESSION + 1, target_spec.clone(), STATION, NOON).unwrap();

    let start = scene.ship(SESSION, NOON).unwrap().position;
    let target_position = Vec3::new(start.x + 2_000_000.0, start.y, start.z);
    let target = &mut scene.pilots.get_mut(&(SESSION + 1)).unwrap().ship;
    target.position = target_position;
    target.direction = Vec3::new(0.0, 0.0, 1.0);
    assert!(matches!(
        scene.command(SESSION, Command::PositionOf { target_id: target_spec.ship_id }, NOON).last(),
        Some(Out::Position { command: 23, position, direction: Some(direction), radius: Some(radius), .. })
            if *position == target_position && *direction == Vec3::new(0.0, 0.0, 1.0) && *radius == target_spec.radius
    ));

    let result = scene.command(SESSION, Command::WarpTo { target_id: target_spec.ship_id, range: 0.0 }, NOON);

    assert!(matches!(result.last(), Some(Out::Accepted { command: 8, .. })));
    assert!(matches!(
        scene.ship(SESSION, NOON).unwrap().course,
        Course::Warp { raw_destination, .. } if distance_between(raw_destination, target_position) <= 2_500.0
    ));
}

#[test]
fn a_visible_control_tower_is_a_warp_target_at_the_entity_stop_distance() {
    use crate::link::DisruptorPlacement;

    const CONTROL_TOWER: i64 = 990_000_000_610;
    const TOWER_RADIUS: f64 = 20_000.0;

    let mut scene = scene_with_a_planet();
    scene.bind(SESSION, NOON);
    let ship = scene.ship(SESSION, NOON).unwrap().clone();
    let target = Vec3::new(ship.position.x + 300_000.0, ship.position.y, ship.position.z);
    let placed = scene.place_control_tower(
        DisruptorPlacement {
            deployable_id: CONTROL_TOWER,
            solar_system_id: scene.solar_system_id(),
            name: "Control Tower".to_string(),
            type_id: 12_235,
            group_id: 365,
            position: [target.x, target.y, target.z],
            radius: TOWER_RADIUS,
            range: 0.0,
            active: false,
            owner_id: spec().owner_id,
            corporation_id: spec().corporation_id,
            alliance_id: 0,
            ship_id: spec().ship_id,
        },
        NOON,
    );
    assert!(placed.iter().any(|out| format!("{out:?}").contains("AddBalls2")));

    let stop_distance = TOWER_RADIUS + ship.spec.radius * 2.0;
    let resolved =
        scene.command(SESSION, Command::ResolveWarpTarget { target_id: CONTROL_TOWER, range: 0.0 }, NOON);
    assert!(
        matches!(resolved.last(), Some(Out::Position { command: 22, position, .. })
            if *position == Vec3::new(target.x - stop_distance, target.y, target.z)),
        "the visible tower resolves using EveJS's entity stop distance: {resolved:?}"
    );

    let warp = scene.command(SESSION, Command::WarpTo { target_id: CONTROL_TOWER, range: 0.0 }, NOON);
    assert!(matches!(warp.last(), Some(Out::Accepted { command: 8, .. })), "{warp:?}");
    assert!(matches!(
        scene.ship(SESSION, NOON).unwrap().course,
        Course::Warp { raw_destination, stop_distance: actual, .. }
            if distance_between(raw_destination, target) <= 2_500.0 && actual == stop_distance
    ));
}

#[test]
fn a_ship_can_follow_a_control_tower_after_dropping_out_of_warp() {
    use crate::link::DisruptorPlacement;

    const CONTROL_TOWER: i64 = 990_000_000_611;
    let mut scene = scene_with_a_planet();
    scene.bind(SESSION, NOON);
    let initial = scene.ship(SESSION, NOON).unwrap().position;
    let target = Vec3::new(initial.x + 300_000.0, initial.y, initial.z);
    scene.place_control_tower(
        DisruptorPlacement {
            deployable_id: CONTROL_TOWER,
            solar_system_id: scene.solar_system_id(),
            name: "Control Tower".to_string(),
            type_id: 12_235,
            group_id: 365,
            position: [target.x, target.y, target.z],
            radius: 20_000.0,
            range: 0.0,
            active: false,
            owner_id: spec().owner_id,
            corporation_id: spec().corporation_id,
            alliance_id: 0,
            ship_id: spec().ship_id,
        },
        NOON,
    );

    let (_, first_drop) = warp_until_drop(&mut scene, PLANET);
    let warp = scene.command(SESSION, Command::WarpTo { target_id: CONTROL_TOWER, range: 0.0 }, first_drop);
    assert!(matches!(warp.last(), Some(Out::Accepted { command: 8, .. })), "{warp:?}");
    let (_, tower_drop) = warp_until_drop(&mut scene, CONTROL_TOWER);
    let before = scene.ship(SESSION, tower_drop).unwrap().position;
    let before_distance =
        ((before.x - target.x).powi(2) + (before.y - target.y).powi(2) + (before.z - target.z).powi(2))
            .sqrt();
    let follow_standoff = 1_000.0 + spec().radius + 20_000.0;
    let before_error = (before_distance - follow_standoff).abs();

    let follow = scene.command(
        SESSION,
        Command::FollowBall { target_id: CONTROL_TOWER, range: 1_000.0 },
        tower_drop + seconds(1),
    );
    assert!(matches!(follow.last(), Some(Out::Accepted { command: 5, .. })), "{follow:?}");
    assert!(scene.pilots[&SESSION].flight.is_none(), "a follow order replaces the coast after warp drop");

    let now = tower_drop + seconds(21);
    scene.update_state(SESSION, now);
    let after = scene.ship(SESSION, now).unwrap().position;
    let after_distance =
        ((after.x - target.x).powi(2) + (after.y - target.y).powi(2) + (after.z - target.z).powi(2)).sqrt();
    let after_error = (after_distance - follow_standoff).abs();
    assert!(
        after_error < before_error,
        "the ship did not approach the FollowBall standoff: {before_distance} -> {after_distance}, expected {follow_standoff}"
    );
}

#[test]
fn a_ship_lining_up_for_warp_refuses_other_movement_orders() {
    let mut scene = scene_with_a_planet();
    let out = scene.command(SESSION, Command::WarpTo { target_id: PLANET, range: 0.0 }, NOON);
    assert_eq!(action_names(&out[0]), ["OnSpecialFX", "SetSpeedFraction", "WarpTo"]);
    assert!(scene.pilots[&SESSION].flight.as_ref().unwrap().is_in_warp_mode());
    for command in [
        Command::SetSpeedFraction(0.5),
        Command::GotoDirection(Vec3::new(0.0, 1.0, 0.0)),
        Command::Orbit { target_id: STATION, distance: 5_000.0 },
        Command::Dock { station_id: STATION },
        Command::WarpTo { target_id: PLANET, range: 0.0 },
    ] {
        let told = scene.command(SESSION, command, NOON + seconds(2));
        assert_eq!(
            told,
            [Out::Refused { session: SESSION, command: command.code(), reason: "IN_WARP" }],
            "{command:?}"
        );
    }
    // Fresh acquisition uses the ball's WARP state; EveJS encodes it in SetState rather than replaying WarpTo.
    let bound = scene.bind(SESSION, NOON + seconds(3));
    assert_eq!(action_names(&bound[2]), ["SetState"]);
    let encoded = eve_destiny::encode_entity_ball(&scene.pilots[&SESSION].ship.ball()).unwrap();
    assert!(
        set_state_buffer(&bound[2]).windows(encoded.len()).any(|ball| ball == encoded),
        "the SetState contains the warping ego ball exactly as encoded for the Destiny stream"
    );
}

#[test]
fn warp_regression_stop_cancels_alignment_but_not_active_warp() {
    let mut scene = scene_with_a_planet();
    let warp = Command::WarpTo { target_id: PLANET, range: 0.0 };
    scene.command(SESSION, warp, NOON);
    let at = NOON + seconds(2);
    scene.poll(at);
    let velocity = scene.pilots[&SESSION].ship.velocity;
    assert_ne!(velocity, Vec3::ZERO);
    let told = scene.command(SESSION, Command::Stop, at);
    assert!(told.iter().any(|out| action_names(out) == ["Stop"]), "{told:?}");
    assert!(matches!(told.last(), Some(Out::Accepted { .. })));
    let pilot = &scene.pilots[&SESSION];
    assert!(pilot.flight.is_none());
    assert_eq!(pilot.warp_target, None);
    assert_eq!(pilot.ship.course, Course::Stop);
    assert_eq!(pilot.ship.velocity, velocity);

    let at = at + seconds(1);
    assert!(matches!(scene.command(SESSION, warp, at).last(), Some(Out::Accepted { .. })));
    let at = at + seconds(20);
    scene.poll(at);
    assert!(scene.pilots[&SESSION].flight.as_ref().is_some_and(Flight::is_warping));
    assert!(matches!(
        scene.command(SESSION, Command::Stop, at).last(),
        Some(Out::Refused { reason: "IN_WARP", .. })
    ));
}

#[test]
fn a_warp_ends_with_the_ship_at_rest_by_the_planet_and_the_pilot_may_order_it_about_again() {
    let mut scene = scene_with_a_planet();
    let start = scene.ship(SESSION, NOON).unwrap().position;
    scene.command(SESSION, Command::WarpTo { target_id: PLANET, range: 0.0 }, NOON);
    let mut told = Vec::new();
    let mut t = NOON;
    while t < NOON + seconds(200) {
        t += 2_500_000;
        told.extend(scene.poll(t));
    }
    let names: Vec<String> =
        told.iter().filter(|o| matches!(o, Out::Notify { .. })).flat_map(action_names).collect();
    assert_eq!(
        names,
        [
            "SetBallMassive",
            "SetBallMassive",
            "SetBallPosition",
            "SetBallVelocity",
            "SetSpeedFraction",
            "Stop"
        ]
    );
    let ship = scene.ship(SESSION, t).unwrap().clone();
    assert_eq!(ship.course, Course::Stop);
    let point = crate::warp::warp_in_point(scene.system().body(PLANET).unwrap()).unwrap();
    let apart = ((ship.position.x - point.x).powi(2)
        + (ship.position.y - point.y).powi(2)
        + (ship.position.z - point.z).powi(2))
    .sqrt();
    assert!(apart < 2_000.0, "{apart} m from the point the client warps in at");
    assert!(
        ((point.x - start.x).powi(2) + (point.z - start.z).powi(2)).sqrt() > 1.0e10,
        "it went a long way"
    );
    // it takes orders again, and it is no longer in warp for another warp: the planet is where it stands
    let told = scene.command(SESSION, Command::SetSpeedFraction(1.0), t);
    assert_eq!(action_names(&told[0]), ["SetSpeedFraction"]);
    let told = scene.command(SESSION, Command::WarpTo { target_id: PLANET, range: 0.0 }, t + seconds(1));
    assert_eq!(told, [Out::Refused { session: SESSION, command: 8, reason: "WARP_DISTANCE_TOO_CLOSE" }]);
}

fn warp_until_drop(scene: &mut Scene, destination: i64) -> (Vec<Out>, i64) {
    scene.command(SESSION, Command::WarpTo { target_id: destination, range: 0.0 }, NOON);
    let mut told = Vec::new();
    let mut now = NOON;
    while now < NOON + seconds(300)
        && !scene.pilots[&SESSION].flight.as_ref().is_some_and(|flight| flight.is_coasting())
    {
        now += seconds(1);
        told.extend(scene.poll(now));
    }
    assert!(
        scene.pilots[&SESSION].flight.as_ref().is_some_and(|flight| flight.is_coasting()),
        "warp did not drop out by {now}"
    );
    (told, now)
}

#[test]
fn audit_movement_afterburner_coast_changes_keep_position_and_velocity_continuous() {
    let mut scene = scene_with_a_planet();
    let (_, drop) = warp_until_drop(&mut scene, PLANET);
    let start = drop + seconds(1);
    let mut effect = crate::modules::tests::afterburner();
    effect.repeat = 1;
    effect.duration_ms = 1_000.0;
    let end = start + seconds(1);
    let step = SECOND / 4;
    let before = scene.ship(SESSION, start).unwrap().clone();
    let started = scene.activate(SESSION, effect, start);
    assert!(started.iter().any(|out| matches!(out, Out::Accepted { .. })));
    let boosted = scene.pilots[&SESSION].ship.spec.mass;
    assert!(boosted > before.spec.mass);
    let check = |after: &Ship, before: &Ship, elapsed| {
        let expected = eve_destiny::integrate_carbon_motion(
            before.position,
            before.velocity,
            Vec3::ZERO,
            before.spec.mass * before.spec.agility,
            eve_destiny::DESTINY_SPACE_FRICTION,
            elapsed,
        );
        assert!((after.position.x - expected.position.x).abs() < 0.001);
        assert!((after.velocity.x - expected.velocity.x).abs() < 1e-6);
    };
    check(
        scene.ship(SESSION, start + step).unwrap(),
        &Ship { spec: ShipSpec { mass: boosted, ..before.spec.clone() }, ..before.clone() },
        0.25,
    );

    let before_end = scene.ship(SESSION, end).unwrap().clone();
    scene.poll(end);
    let after_end = scene.pilots[&SESSION].ship.clone();
    assert_eq!(after_end.position, before_end.position);
    assert_eq!(after_end.velocity, before_end.velocity);
    assert_eq!(after_end.spec.mass, before.spec.mass);
    check(scene.ship(SESSION, end + step).unwrap(), &after_end, 0.25);
}

#[test]
fn a_ship_can_follow_a_target_after_the_warp_drop_while_it_is_still_coasting() {
    let mut scene = scene_with_a_planet();
    let (told, dropped_at) = warp_until_drop(&mut scene, PLANET);
    assert!(told.contains(&Out::WarpExited { session: SESSION }), "{told:?}");

    let now = dropped_at + seconds(1);
    let before = scene.ship(SESSION, now).unwrap().clone();
    assert_eq!(before.course, Course::Stop, "the client has left WARP mode");
    assert!(scene.pilots[&SESSION].flight.as_ref().unwrap().is_coasting());
    assert!(!scene.pilots[&SESSION].flight.as_ref().unwrap().is_in_warp_mode());
    let target = scene.command(SESSION, Command::FollowBall { target_id: STATION, range: 1_000.0 }, now);

    assert!(!target.iter().any(|out| matches!(out, Out::Refused { reason: "IN_WARP", .. })), "{target:?}");
    let after = scene.ship(SESSION, now).unwrap();
    assert_eq!(after.position, before.position);
    assert_eq!(after.velocity, before.velocity, "the warp exit preserves the ship's coast velocity");
    assert!(matches!(after.course, Course::Follow { target: STATION, range } if range == 1_000.0));
    assert!(scene.pilots[&SESSION].flight.is_none());
}

#[test]
fn a_ship_can_dock_after_warp_drop_without_waiting_for_its_coast_to_stop() {
    let mut scene = scene_with_a_planet();
    scene.pilots.get_mut(&SESSION).unwrap().ship.position = Vec3::new(1_301_047.0, 0.0, 0.0);
    let (_, dropped_at) = warp_until_drop(&mut scene, STATION);
    let ship = scene.ship(SESSION, dropped_at).unwrap().clone();
    assert!(scene.pilots[&SESSION].flight.as_ref().unwrap().is_coasting());
    assert!(
        crate::gate::surface_distance(scene.system().body(STATION).unwrap(), ship.position, ship.spec.radius)
            <= docking_range(BodyKind::Station)
    );

    let out = scene.command(SESSION, Command::Dock { station_id: STATION }, dropped_at);
    assert!(out.iter().any(|out| matches!(out, Out::Accepted { command: 4, .. })), "{out:?}");
    assert!(scene.pilots[&SESSION].flight.is_none());
    assert_eq!(scene.pilots[&SESSION].ship.velocity, Vec3::ZERO);
    let position = scene.ship(SESSION, dropped_at).unwrap().position;
    scene.poll(dropped_at + seconds(1));
    assert_eq!(scene.ship(SESSION, dropped_at + seconds(1)).unwrap().position, position);
}

#[test]
fn a_ship_can_start_another_warp_after_the_drop_without_waiting_for_its_coast_to_stop() {
    let mut scene = scene_with_a_planet();
    let (told, dropped_at) = warp_until_drop(&mut scene, PLANET);
    assert!(told.contains(&Out::WarpExited { session: SESSION }), "{told:?}");
    let before = scene.ship(SESSION, dropped_at).unwrap().clone();

    let next = scene.command(SESSION, Command::WarpTo { target_id: STATION, range: 0.0 }, dropped_at);
    assert!(matches!(next.last(), Some(Out::Accepted { command: 8, .. })), "{next:?}");
    let ship = scene.ship(SESSION, dropped_at).unwrap();
    assert!(matches!(ship.course, Course::Warp { .. }));
    assert_eq!(ship.position, before.position);
    assert_eq!(ship.velocity, before.velocity, "the next warp starts from the coast's current motion");
    assert!(!scene.pilots[&SESSION].flight.as_ref().unwrap().is_coasting());
}

#[test]
fn warp_alignment_times_out_after_180_ticks_even_when_the_ship_is_still_slow() {
    let mut scene = scene_with_a_planet();
    let ship = &mut scene.pilots.get_mut(&SESSION).unwrap().ship;
    ship.velocity = Vec3::ZERO;
    ship.spec.mass = 1_000_000_000.0;
    ship.spec.agility = 1.0;
    ship.spec.warp_capacitor_need = 0.0;
    scene.command(SESSION, Command::WarpTo { target_id: PLANET, range: 0.0 }, NOON);
    // With a 1,000 s time constant the speed after 180 s is still below 17% of maximum.
    for tick in [0, 1, 12, 179] {
        let warp = scene.ship(SESSION, NOON + seconds(tick)).unwrap().ball().warp_state.unwrap();
        assert_eq!(warp.effect_stamp, -1.0 - tick as f64);
        assert_eq!(warp.total_distance, 0.0);
    }
    let ship = scene.ship(SESSION, NOON + seconds(180)).unwrap();
    assert!(matches!(ship.course, Course::Warp { active: false, .. }));
    let ship = scene.ship(SESSION, NOON + seconds(181)).unwrap();
    assert!(matches!(ship.course, Course::Warp { active: true, .. }));
}

#[test]
fn a_ship_that_stands_still_enters_warp_only_when_it_has_speed_enough_and_faces_the_place() {
    let mut scene = scene_with_a_planet();
    let planet = scene.system().body(PLANET).unwrap().position;
    {
        let ship = &mut scene.pilots.get_mut(&SESSION).unwrap().ship;
        let toward =
            Vec3::new(planet.x - ship.position.x, planet.y - ship.position.y, planet.z - ship.position.z);
        ship.direction = motion::unit(toward).unwrap();
        ship.velocity = Vec3::ZERO;
        ship.speed_fraction = 0.0;
        ship.course = Course::Stop;
    }
    scene.command(SESSION, Command::WarpTo { target_id: PLANET, range: 0.0 }, NOON);
    let entered = |scene: &mut Scene, seconds_after: i64| {
        matches!(
            scene.ship(SESSION, NOON + seconds(seconds_after)).unwrap().course,
            Course::Warp { active: true, .. }
        )
    };
    // its speed builds with the time it takes a ship to get to 75 % (1.39 times its reaction time: about 6.5 s here)
    assert!(!entered(&mut scene, 3));
    assert!(!entered(&mut scene, 6));
    assert!(entered(&mut scene, 8));
}

#[test]
fn what_happened_to_a_ship_while_its_motion_was_worked_out_is_told_before_the_answer_to_the_next_call() {
    let mut scene = scene_with_a_planet();
    scene.command(SESSION, Command::WarpTo { target_id: PLANET, range: 0.0 }, NOON);
    // no poll in between: the next call finds the ship at rest and says so first
    let told = scene.command(SESSION, Command::SetSpeedFraction(1.0), NOON + seconds(600));
    let names: Vec<Vec<String>> =
        told.iter().filter(|o| matches!(o, Out::Notify { .. })).map(action_names).collect();
    assert_eq!(
        names,
        [
            vec!["SetBallMassive"],
            vec!["SetBallMassive"],
            vec!["SetBallPosition", "SetBallVelocity", "SetSpeedFraction", "Stop"],
            vec!["SetSpeedFraction"]
        ]
    );
}

#[test]
fn a_ship_told_to_orbit_says_so_and_a_repeat_says_nothing() {
    let mut scene = scene();
    let out = scene.command(SESSION, Command::Orbit { target_id: STATION, distance: 5_000.0 }, NOON);
    assert_eq!(actions_of(&out[0]), [("Orbit".to_string(), vec![Value::Int(STATION), Value::Int(5_000)])]);
    assert_eq!(out[1], accepted(6, NOON));
    let again =
        scene.command(SESSION, Command::Orbit { target_id: STATION, distance: 5_000.0 }, NOON + seconds(1));
    assert_eq!(again, [accepted(6, NOON + seconds(1))]);
    let closer =
        scene.command(SESSION, Command::Orbit { target_id: STATION, distance: 2_500.7 }, NOON + seconds(2));
    assert_eq!(actions_of(&closer[0]), [("Orbit".to_string(), vec![Value::Int(STATION), Value::Int(2_500)])]);
}

#[test]
fn a_target_that_is_not_there_or_a_range_that_is_no_number_is_refused() {
    let mut scene = scene();
    let refused = |reason| vec![Out::Refused { session: SESSION, command: 0, reason }];
    let mut check = |command: Command, reason: &'static str| {
        let mut expected = refused(reason);
        if let Out::Refused { command: code, .. } = &mut expected[0] {
            *code = command.code();
        }
        assert_eq!(scene.command(SESSION, command, NOON), expected);
    };
    check(Command::FollowBall { target_id: 42, range: 500.0 }, "UNKNOWN_TARGET");
    check(Command::Orbit { target_id: 42, distance: 500.0 }, "UNKNOWN_TARGET");
    check(Command::AlignTo { target_id: 42 }, "UNKNOWN_TARGET");
    check(Command::FollowBall { target_id: STATION, range: f64::NAN }, "BAD_RANGE");
    check(Command::Orbit { target_id: STATION, distance: f64::INFINITY }, "BAD_RANGE");
    // and nothing changed
    assert_eq!(scene.ship(SESSION, NOON).unwrap().course, Course::Goto);
}

#[test]
fn a_ship_that_stands_still_is_not_told_to_stop_again() {
    let mut scene = scene();
    let first = scene.command(SESSION, Command::Stop, NOON);
    assert_eq!(action_names(&first[0]), ["Stop"]);
    // it has not slowed yet, so it is told again; a minute later it stands
    assert_eq!(action_names(&scene.command(SESSION, Command::Stop, NOON + seconds(1))[0]), ["Stop"]);
    let later = scene.command(SESSION, Command::Stop, NOON + seconds(120));
    assert_eq!(later, [accepted(3, NOON + seconds(120))]);
    let zero = scene.command(SESSION, Command::SetSpeedFraction(0.0), NOON + seconds(121));
    assert_eq!(action_names(&zero[0]), ["SetSpeedFraction"]);
    assert_eq!(zero.last(), Some(&accepted(1, NOON + seconds(121))));
    assert_eq!(scene.ship(SESSION, NOON + seconds(121)).unwrap().speed_fraction, 0.0);
}

#[test]
fn a_direction_given_to_a_ship_that_stands_sets_it_going_and_the_same_direction_twice_says_nothing() {
    let mut scene = scene();
    let west = Vec3::new(-1.0, 0.0, 0.0);
    let first = scene.command(SESSION, Command::GotoDirection(west), NOON);
    assert_eq!(action_names(&first[0]), ["GotoDirection"], "it is going already");
    let again = scene.command(SESSION, Command::GotoDirection(west), NOON + seconds(1));
    assert_eq!(again, [accepted(2, NOON + seconds(1))]);

    scene.command(SESSION, Command::Stop, NOON + seconds(2));
    let restart = scene.command(SESSION, Command::GotoDirection(west), NOON + seconds(3));
    assert_eq!(action_names(&restart[0]), ["GotoDirection"]);
    assert_eq!(scene.ship(SESSION, NOON + seconds(3)).unwrap().speed_fraction, 1.0);
}

#[test]
fn a_speed_fraction_keeps_the_course_but_wakes_a_stopped_ship() {
    let mut scene = scene();
    scene.command(SESSION, Command::Orbit { target_id: STATION, distance: 5_000.0 }, NOON);
    scene.command(SESSION, Command::SetSpeedFraction(0.5), NOON + seconds(1));
    let ship = scene.ship(SESSION, NOON + seconds(1)).unwrap();
    assert_eq!(
        (ship.course, ship.speed_fraction),
        (Course::Orbit { target: STATION, distance: 5_000.0 }, 0.5)
    );

    let stopped = scene.command(SESSION, Command::Stop, NOON + seconds(2));
    assert_eq!(action_names(&stopped[0]), ["Stop"]);
    assert_eq!(scene.ship(SESSION, NOON + seconds(2)).unwrap().speed_fraction, 0.5);
    let zero = scene.command(SESSION, Command::SetSpeedFraction(0.0), NOON + seconds(2));
    assert_eq!(action_names(&zero[0]), ["Stop", "SetSpeedFraction"]);
    assert_eq!(scene.ship(SESSION, NOON + seconds(2)).unwrap().speed_fraction, 0.0);
    scene.command(SESSION, Command::SetSpeedFraction(0.5), NOON + seconds(3));
    assert_eq!(scene.ship(SESSION, NOON + seconds(3)).unwrap().course, Course::Goto);
}

#[test]
fn docking_from_just_outside_range_does_not_brake_to_a_standstill_at_the_boundary() {
    let mut scene = scene();
    let ship = &mut scene.pilots.get_mut(&SESSION).unwrap().ship;
    ship.velocity = Vec3::ZERO;
    ship.position = Vec3::new(1_000_000.0 + 1_047.0 + 520.0, 0.0, 0.0);
    scene.command(SESSION, Command::Dock { station_id: STATION }, NOON);
    // Full thrust covers about 34 m in the first second; the surface gap starts 20 m beyond range.
    let arrival = scene.poll(NOON + SECOND);
    assert!(arrival.iter().any(|event| matches!(event, Out::Notify { name: "OnDockingAccepted", .. })));
}

#[test]
fn a_dock_request_from_out_of_range_is_accepted_on_arrival_without_a_second_command() {
    let mut scene = scene();
    let station = scene.system.body(STATION).unwrap().clone();
    // 50 km off the station's surface, at rest
    scene.pilots.get_mut(&SESSION).unwrap().ship.position =
        Vec3::new(1_000_000.0 + 1_047.0 + 50_000.0, 0.0, 0.0);
    scene.pilots.get_mut(&SESSION).unwrap().ship.velocity = Vec3::ZERO;
    scene.bind(SESSION, NOON);
    let started = scene.command(SESSION, Command::Dock { station_id: STATION }, NOON);
    assert_eq!(started.last(), Some(&Out::Approaching { session: SESSION, command: 4, distance: 50_000.0 }));

    for command in [
        Command::DirectionalScan,
        Command::ScanTargets,
        Command::PositionOf { target_id: STATION },
        Command::Orbit { target_id: -1, distance: 100.0 },
    ] {
        scene.command(SESSION, command, NOON + seconds(1));
        assert!(scene.pilots[&SESSION].docking_approach.is_some(), "{command:?}");
    }
    let arrived_at = NOON + seconds(400);
    let arrived = scene.poll(arrived_at);
    let ship = scene.ship(SESSION, arrived_at).unwrap();
    let distance = ((ship.position.x - station.position.x).powi(2)
        + (ship.position.y - station.position.y).powi(2)
        + (ship.position.z - station.position.z).powi(2))
    .sqrt()
        - ship.spec.radius
        - station.radius;
    assert!(distance <= DOCKING_RANGE, "ship stopped {distance} m from the station surface");
    assert!(scene.pilots[&SESSION].docking_approach.is_none());
    assert!(scene.pilots[&SESSION].docking.is_some());
    assert!(matches!(
        arrived.first(),
        Some(Out::Notify { name: "OnDockingAccepted", id_type: "charid", .. })
    ));
    let stop_update = arrived
        .iter()
        .find(|out| matches!(out, Out::Notify { name: "DoDestinyUpdate", .. }))
        .expect("the pilot and observers receive the docking stop update");
    assert_eq!(action_names(stop_update), ["SetBallMassive", "Stop"]);
    assert!(!arrived.iter().any(|out| matches!(out, Out::Accepted { command: 4, .. })));

    let ready = scene.poll(arrived_at + seconds(4));
    assert_eq!(ready, [Out::Accepted { session: SESSION, command: DOCKING_READY_COMMAND, at: STATION }]);
    let completed = scene.command(
        SESSION,
        Command::DockingDecision { station_id: STATION, allowed: true },
        arrived_at + seconds(4),
    );
    assert!(
        completed.iter().any(|out| matches!(out, Out::Docked { session: SESSION, station_id: STATION, .. }))
    );
    assert!(scene.ship(SESSION, arrived_at + seconds(4)).is_none());
}

#[test]
fn a_module_cloak_is_preserved_in_the_pilots_replacement_ballpark() {
    let mut scene = scene();
    scene.pilots.get_mut(&SESSION).unwrap().cloak = crate::visibility::CloakState::Cloaked;
    let refreshed = scene.update_state(SESSION, NOON);
    assert_eq!(cloak_mode_of(&set_state_buffer(&refreshed[0]), spec().ship_id), 1);
}

#[test]
fn a_ship_stops_when_its_orbit_target_cloaks() {
    let mut scene = scene();
    let other = add_other_ship(&mut scene);
    let command = Command::Orbit { target_id: spec().ship_id + 1, distance: 500.0 };
    assert!(matches!(scene.command(SESSION, command, NOON).last(), Some(Out::Accepted { .. })));
    scene.pilots.get_mut(&other).unwrap().cloak = crate::visibility::CloakState::Cloaked;
    scene.poll(NOON + seconds(1));
    assert_eq!(scene.pilots[&SESSION].ship.course, Course::Stop);
    assert!(matches!(scene.command(SESSION, command, NOON + seconds(1)).last(), Some(Out::Refused { .. })));
}

#[test]
fn a_new_movement_order_cancels_a_pending_station_dock_approach() {
    let mut scene = scene();
    scene.pilots.get_mut(&SESSION).unwrap().ship.position =
        Vec3::new(1_000_000.0 + 1_047.0 + 50_000.0, 0.0, 0.0);
    scene.pilots.get_mut(&SESSION).unwrap().ship.velocity = Vec3::ZERO;
    let started = scene.command(SESSION, Command::Dock { station_id: STATION }, NOON);
    assert!(started.iter().any(|out| matches!(out, Out::Approaching { .. })));

    let cancelled = scene.command(SESSION, Command::Stop, NOON + seconds(1));
    assert!(cancelled.iter().any(|out| matches!(out, Out::Accepted { command: 3, .. })));
    let later = scene.poll(NOON + seconds(400));
    assert!(scene.pilots[&SESSION].docking_approach.is_none());
    assert!(scene.pilots[&SESSION].docking.is_none());
    assert!(!later.iter().any(|out| matches!(out, Out::Notify { name: "OnDockingAccepted", .. })));
}

#[test]
fn a_station_dock_approach_that_arrives_while_blocked_is_not_accepted() {
    let mut scene = scene();
    scene.pilots.get_mut(&SESSION).unwrap().ship.position =
        Vec3::new(1_000_000.0 + 1_047.0 + 50_000.0, 0.0, 0.0);
    scene.pilots.get_mut(&SESSION).unwrap().ship.velocity = Vec3::ZERO;
    let started = scene.command(SESSION, Command::Dock { station_id: STATION }, NOON);
    assert!(started.iter().any(|out| matches!(out, Out::Approaching { .. })));

    let arrived_at = NOON + seconds(400);
    scene.pilots.get_mut(&SESSION).unwrap().no_jump_until = arrived_at + seconds(1);
    let arrived = scene.poll(arrived_at);
    assert!(scene.pilots[&SESSION].docking_approach.is_none());
    assert!(scene.pilots[&SESSION].docking.is_none());
    assert!(!arrived.iter().any(|out| matches!(out, Out::Notify { name: "OnDockingAccepted", .. })));
    assert!(!arrived.iter().any(|out| matches!(out, Out::Refused { command: 4, .. })));
}

#[test]
fn binding_a_ship_that_follows_restores_its_state_without_replaying_the_movement_command() {
    let mut scene = scene();
    scene.command(SESSION, Command::FollowBall { target_id: STATION, range: 3_000.0 }, NOON);
    let out = scene.bind(SESSION, NOON);
    let state = out.last().unwrap();
    assert_eq!(action_names(state), ["SetState"]);
    let encoded = eve_destiny::encode_entity_ball(&scene.pilots[&SESSION].ship.ball()).unwrap();
    assert!(
        set_state_buffer(state).windows(encoded.len()).any(|ball| ball == encoded),
        "SetState carries the followed ego ball without replaying FollowBall"
    );
    assert_eq!(
        scene.pilots[&SESSION].ship.course,
        Course::Follow { target: STATION, range: 3_000.0 },
        "the authoritative scene continues the existing follow after the client receives its full state"
    );
}

#[test]
fn a_change_of_the_ships_numbers_tells_the_client_what_differs() {
    let mut scene = scene();
    let mut faster = spec();
    faster.max_velocity = 400.0;
    faster.agility = 3.5;
    let out = scene.respec(SESSION, faster.clone(), NOON);
    assert_eq!(action_names(&out[0]), ["SetBallAgility", "SetMaxSpeed"]);
    assert_eq!(scene.ship(SESSION, NOON).unwrap().spec, faster);
    assert!(scene.respec(SESSION, faster.clone(), NOON).is_empty(), "nothing changed");
    assert!(scene.respec(9, faster, NOON).is_empty(), "no ship, nothing to say");
    let mut heavier = spec();
    heavier.mass = 2_000_000.0;
    assert_eq!(
        action_names(&scene.respec(SESSION, heavier, NOON)[0]),
        ["SetBallMass", "SetBallAgility", "SetMaxSpeed"]
    );
}

#[test]
fn a_renamed_ship_is_shown_again_in_the_slim_item() {
    let mut scene = scene();
    let mut renamed = spec();
    renamed.name = "Renamed ship".into();
    let out = scene.respec(SESSION, renamed.clone(), NOON);
    assert_eq!(action_names(&out[0]), ["OnSlimItemChange"]);
    assert_eq!(scene.ship(SESSION, NOON).unwrap().spec, renamed);
    assert!(scene.respec(SESSION, renamed, NOON).is_empty(), "same name is not announced twice");
}

#[test]
fn fitted_logos_reach_observers_and_clearing_replaces_the_visible_list() {
    use crate::link::SlimValue;
    let mut scene = scene();
    let mut other = spec();
    other.ship_id += 1;
    other.character_id += 1;
    other.owner_id = other.character_id;
    other.modules.clear();
    let position = scene.pilots[&SESSION].ship.position;
    scene
        .enter_in_space(SESSION + 1, other, [position.x, position.y, position.z], [1.0, 0.0, 0.0], NOON)
        .unwrap();
    scene.bind(SESSION, NOON);
    scene.bind(SESSION + 1, NOON);
    assert!(scene.set_ship_logos(SESSION, SlimValue::Tuple(Vec::new()), NOON).is_empty());
    let bare = crate::slim::ship_entries(&scene.pilots[&SESSION].ship);
    assert!(bare.iter().all(|(name, _)| *name != "cosmeticsItems"));
    for kinds in [vec![1, 2], vec![2], vec![]] {
        let value = SlimValue::Tuple(kinds.iter().copied().map(SlimValue::Int).collect());
        let updates = scene.set_ship_logos(SESSION, value, NOON);
        let expected = crate::wire::list(kinds.into_iter().map(crate::wire::int));
        let entries = crate::slim::ship_entries(&scene.pilots[&SESSION].ship);
        assert!(entries.contains(&("cosmeticsItems", expected.clone())));
        for viewer in [SESSION, SESSION + 1] {
            let update = updates.iter().find(|out| {
                matches!(out, Out::Notify { session, name: "DoDestinyUpdate", .. } if *session == viewer)
            }).unwrap();
            let actions = actions_of(update);
            let [(name, args)] = actions.as_slice() else { panic!("{actions:?}") };
            assert_eq!(name, "OnSlimItemChange");
            let [Value::Object { args, .. }] = args.as_slice() else { panic!("{args:?}") };
            let Value::Dict(fields) = &**args else { panic!("{args:?}") };
            assert!(fields.contains(&(crate::wire::word("cosmeticsItems"), expected.clone())));
        }
    }
}

#[test]
fn compression_facilities_are_in_the_ship_slim_and_refresh_for_the_pilot_and_observers() {
    let mut scene = Scene::new(system());
    let mut compressor = spec();
    let observer_session = SESSION + 1;
    let mut observer = spec();
    observer.ship_id += 100;
    observer.character_id += 100;
    observer.owner_id = observer.character_id;
    observer.modules.clear();
    let direction = [1.0, 0.0, 0.0];
    scene.enter_in_space(SESSION, compressor.clone(), [10_000.0, 0.0, 0.0], direction, NOON).unwrap();
    scene.enter_in_space(observer_session, observer, [9_500.0, 0.0, 0.0], direction, NOON).unwrap();
    scene.bind(SESSION, NOON);
    scene.bind(observer_session, NOON);

    let field = "compression_facility_typelists";
    let expected = Value::Dict(vec![(Value::Int(334), Value::Int(44_000))]);
    for running in [true, false] {
        compressor.compression_facilities = if running { vec![(334, 44_000)] } else { Vec::new() };
        let updates = scene.respec(SESSION, compressor.clone(), NOON);
        for viewer in [SESSION, observer_session] {
            let update = updates.iter().find(|out| {
                matches!(out, Out::Notify { session, name: "DoDestinyUpdate", .. } if *session == viewer)
            }).expect("viewer received a slim change");
            let actions = actions_of(update);
            let [(name, args)] = actions.as_slice() else { panic!("{actions:?}") };
            assert_eq!(name, "OnSlimItemChange");
            let [Value::Object { args, .. }] = args.as_slice() else { panic!("{args:?}") };
            let Value::Dict(fields) = &**args else { panic!("{args:?}") };
            assert_eq!(
                fields.iter().find(|(key, _)| *key == crate::wire::word(field)).map(|(_, value)| value),
                running.then_some(&expected)
            );
        }
        let ship = scene.ship(SESSION, NOON).unwrap();
        let initial = crate::slim::ship_entries(ship);
        assert_eq!(
            initial.iter().find(|(key, _)| *key == field).map(|(_, value)| value),
            running.then_some(&expected)
        );
    }
}

#[test]
fn a_switched_stance_is_shown_in_the_slim_item_with_the_stance_the_ship_moved_from() {
    let mut scene = scene();
    let mut before = spec();
    before.stance = Some(crate::ship::ShipStance { old_stance: 1, switched_at: NOON, stance: 1 });
    scene.respec(SESSION, before, NOON);
    // the host sends the new stance and its time only; the simulation keeps the stance the ship had
    let mut switched = spec();
    switched.stance =
        Some(crate::ship::ShipStance { old_stance: 3, switched_at: NOON + 10_000_000, stance: 3 });
    let out = scene.respec(SESSION, switched, NOON + 10_000_000);
    assert_eq!(action_names(&out[0]), ["OnSlimItemChange"]);
    let stance = scene.ship(SESSION, NOON).unwrap().spec.stance.unwrap();
    assert_eq!((stance.old_stance, stance.stance), (1, 3));
    let same = scene.ship(SESSION, NOON).unwrap().spec.clone();
    assert!(scene.respec(SESSION, same, NOON).is_empty(), "nothing changed");
}

#[test]
fn faction_refresh_updates_the_slim_only_on_change() {
    let mut scene = scene();
    let mut changed = spec();
    changed.war_faction_id = 500001;
    let out = scene.respec(SESSION, changed.clone(), NOON);
    assert_eq!(action_names(&out[0]), ["OnSlimItemChange"]);
    assert!(format!("{out:?}").contains("500001"));
    assert!(scene.respec(SESSION, changed, NOON).is_empty());
}

#[test]
fn hull_kill_marks_survive_refresh_and_notify_only_on_change() {
    let mut scene = scene();
    scene.bind(SESSION, NOON);
    let sent = scene.set_kill_marks(SESSION, 42, NOON);
    assert_eq!(action_names(&sent[0]), ["OnSlimItemChange"]);
    assert!(scene.set_kill_marks(SESSION, 42, NOON).is_empty());
    scene.respec(SESSION, spec(), NOON);
    let entries = crate::slim::ship_entries(scene.ship(SESSION, NOON).unwrap());
    assert!(entries.contains(&("kills", crate::wire::int(42))));
    scene.set_kill_marks(SESSION, 0, NOON);
    assert_eq!(scene.pilots[&SESSION].ship.kills, 0);
}

#[test]
fn kill_marks_reach_an_existing_observer_before_the_subject_binds() {
    let mut scene = Scene::new(system());
    let subject = spec();
    let mut observer = spec();
    let observer_session = SESSION + 1;
    observer.ship_id += 100;
    observer.character_id += 100;
    observer.owner_id = observer.character_id;
    observer.modules.clear();
    let direction = [1.0, 0.0, 0.0];
    scene.enter_in_space(observer_session, observer, [9_500.0, 0.0, 0.0], direction, NOON).unwrap();
    scene.bind(observer_session, NOON);
    let arrival =
        scene.enter_in_space(SESSION, subject.clone(), [10_000.0, 0.0, 0.0], direction, NOON).unwrap();
    assert!(arrival.iter().any(|out| out.session() == observer_session));
    assert!(scene.pilots[&observer_session].sees.contains(&SESSION));
    assert!(!scene.pilots[&SESSION].bound);
    assert!(scene.pilots[&SESSION].sees.is_empty());

    let sent = scene.set_kill_marks(SESSION, 42, NOON);
    assert_eq!(sent.len(), 1);
    assert_eq!(sent[0].session(), observer_session);
    let actions = actions_of(&sent[0]);
    let [(name, args)] = actions.as_slice() else { panic!("{actions:?}") };
    assert_eq!(name, "OnSlimItemChange");
    let [Value::Object { args, .. }] = args.as_slice() else { panic!("{args:?}") };
    let Value::Dict(fields) = &**args else { panic!("{args:?}") };
    assert!(fields.contains(&(crate::wire::word("itemID"), id(subject.ship_id))));
    assert!(fields.contains(&(crate::wire::word("kills"), int(42))));
    let stamp = scene.next_stamp;
    assert!(scene.set_kill_marks(SESSION, 42, NOON).is_empty());
    assert_eq!(scene.next_stamp, stamp);

    let mut alone = Scene::new(system());
    alone.enter_in_space(SESSION, subject, [10_000.0, 0.0, 0.0], direction, NOON).unwrap();
    let stamp = alone.next_stamp;
    assert!(alone.set_kill_marks(SESSION, 42, NOON).is_empty());
    assert_eq!(alone.pilots[&SESSION].ship.kills, 42);
    assert_eq!(alone.next_stamp, stamp);
}

#[test]
fn a_change_of_the_security_status_shows_the_slim_item_again_to_the_pilot() {
    let mut scene = scene();
    let mut penalised = spec();
    penalised.security_status = -0.25;
    let out = scene.respec(SESSION, penalised.clone(), NOON);
    assert_eq!(scene.pending_security_status_losses, [(penalised.character_id, penalised.ship_id)]);
    assert_eq!(out.len(), 1, "only the pilot is in the scene");
    assert_eq!(action_names(&out[0]), ["OnSlimItemChange"]);
    let told = format!("{:?}", out[0]);
    assert!(
        told.contains("foo.SlimItem") && told.contains("Real(-0.25)"),
        "the slim item with the new status: {told}"
    );
    assert!(told.contains(&spec().ship_id.to_string()), "the item is the ship");
    assert!(scene.respec(SESSION, penalised, NOON).is_empty(), "the same status says nothing more");
    assert_eq!(
        scene.pending_security_status_losses.len(),
        1,
        "a repeated status does not report another loss"
    );
}

#[test]
fn leaving_removes_the_ship() {
    let mut scene = scene();
    assert!(scene.leave(SESSION, Departure::LoggedOff, NOON).is_some());
    assert!(scene.leave(SESSION, Departure::LoggedOff, NOON).is_none());
    assert!(scene.is_empty());
}

#[test]
fn the_same_calls_at_the_same_times_give_the_same_bytes() {
    let run = || {
        let mut scene = scene();
        let mut out = scene.bind(SESSION, NOON);
        out.extend(scene.command(SESSION, Command::SetSpeedFraction(0.5), NOON + seconds(3)));
        out.extend(scene.command(
            SESSION,
            Command::GotoDirection(Vec3::new(1.0, 0.0, 0.0)),
            NOON + seconds(5),
        ));
        out.extend(scene.update_state(SESSION, NOON + seconds(9)));
        out
    };
    assert_eq!(run(), run());
}

// ── stargates ────────────────────────────────────────────────────────────

pub(crate) const NEAR_GATE: i64 = 50_000_001;
pub(crate) const FAR_GATE: i64 = 50_000_003;
pub(crate) const ARRIVAL_GATE: i64 = 50_000_002;
pub(crate) const OTHER_SYSTEM: i32 = 30_000_002;

fn gate(id: i64, position: Vec3, radius: f64, to: (i32, i64), facing: Option<[f64; 3]>) -> Body {
    Body {
        id,
        type_id: 16_922,
        group_id: 10,
        category_id: 2,
        owner_id: 500_006,
        name: format!("Stargate ({})", to.0),
        kind: BodyKind::Stargate,
        position,
        radius,
        graphic_id: None,
        detail: Detail::Stargate {
            destination_system: to.0,
            destination_gate: to.1,
            destination_name: "Elsewhere".to_string(),
            destination_security: 0.5,
            destination_faction: None,
            hazardous: false,
            facing: facing.map(Box::new),
            heading: facing.map(|_| Box::new(Vec3::new(0.0, 0.0, -1.0))),
        },
    }
}

/// The test system with a gate a few kilometres from the station and another a very long way off, and the system they lead to.
pub(crate) fn set_test_system(scene: &mut Scene, system: SolarSystem) {
    scene.system = Arc::new(system);
}

pub(crate) fn gated_systems() -> (SolarSystem, SolarSystem) {
    let mut here = (*system()).clone();
    // a few kilometres from where a ship comes out of the station
    let mut undocked = Scene::new(system());
    undocked.undock(SESSION, spec(), STATION, NOON).unwrap();
    let out = undocked.ship(SESSION, NOON).unwrap().position;
    here.bodies.push(gate(
        NEAR_GATE,
        Vec3::new(out.x + 8_000.0, out.y, out.z),
        6_000.0,
        (OTHER_SYSTEM, ARRIVAL_GATE),
        None,
    ));
    here.bodies.push(gate(
        FAR_GATE,
        Vec3::new(9.0e9, 0.0, 2.0e9),
        12_000.0,
        (OTHER_SYSTEM, 50_000_004),
        None,
    ));
    let mut there = (*system()).clone();
    there.id = OTHER_SYSTEM;
    there.name = "Elsewhere".to_string();
    there.bodies = vec![
        gate(
            ARRIVAL_GATE,
            Vec3::new(2.0e9, 1.0e8, 5.0e8),
            10_000.0,
            (30_000_001, NEAR_GATE),
            Some([180.0, 0.0, 0.0]),
        ),
        gate(50_000_004, Vec3::new(-3.0e9, 0.0, 4.0e9), 10_000.0, (30_000_001, FAR_GATE), None),
    ];
    (here, there)
}

fn scene_by_a_gate() -> Scene {
    let mut scene = Scene::new(Arc::new(gated_systems().0));
    scene.undock(SESSION, spec(), STATION, NOON).unwrap();
    scene
}

fn jump(gate_id: i64, leads_to: i64) -> Command {
    Command::Jump { gate_id, destination_gate: leads_to }
}

fn refusal(out: &[Out]) -> &'static str {
    match out {
        [Out::Refused { command: 9, reason, .. }] => reason,
        other => panic!("{other:?}"),
    }
}

const BELT_A: i64 = 40_000_101;
const BELT_B: i64 = 40_000_102;
const MOON_BY_THE_BELTS: i64 = 40_000_201;
const MOON_FAR_OFF: i64 = 40_000_202;

fn celestial(id: i64, kind: BodyKind, group_id: i32, x: f64) -> Body {
    Body {
        id,
        type_id: 15,
        group_id,
        category_id: 2,
        owner_id: 0,
        name: format!("Body {id}"),
        kind,
        position: Vec3::new(x, 0.0, 0.0),
        radius: 1_000.0,
        graphic_id: None,
        detail: Detail::None,
    }
}

/// Two belts 100 km apart a long way from the station, a moon between them (90 km off the first) and another moon far from both.
fn scene_with_belts() -> Scene {
    let mut world = (*system()).clone();
    world.bodies.push(celestial(BELT_A, BodyKind::Belt, 9, 20_000_000.0));
    world.bodies.push(celestial(BELT_B, BodyKind::Belt, 9, 20_100_000.0));
    // of a kind that has no warp-in point and no wide berth of its own: a ship stops about a kilometre off it
    world.bodies.push(celestial(MOON_BY_THE_BELTS, BodyKind::Moon, 0, 20_090_000.0));
    world.bodies.push(celestial(MOON_FAR_OFF, BodyKind::Moon, 0, 60_000_000.0));
    let mut scene = Scene::new(Arc::new(world));
    scene.undock(SESSION, spec(), STATION, NOON).unwrap();
    scene.bind(SESSION, NOON);
    scene
}

/// Warps to `target` and polls until the ship is at rest again; what the scene told of an arrival on the way.
fn arrivals_of_a_warp(scene: &mut Scene, target: i64, from: i64) -> (Vec<Out>, i64) {
    scene.command(SESSION, Command::SetSpeedFraction(0.0), from);
    scene.command(SESSION, Command::WarpTo { target_id: target, range: 0.0 }, from + seconds(1));
    let mut arrived = Vec::new();
    let mut t = from + seconds(1);
    while t < from + seconds(600) {
        t += 2_500_000;
        arrived.extend(scene.poll(t).into_iter().filter(|out| matches!(out, Out::Arrived { .. })));
        if scene.ship(SESSION, t).is_some_and(|ship| ship.course == Course::Stop) && !arrived.is_empty() {
            break;
        }
    }
    (arrived, t)
}

#[test]
fn resync_preserves_the_bookmark_and_the_announced_warp_through_drop() {
    let mut scene = scene_with_belts();
    let point = Vec3::new(123.0, 456.0, 789.0);
    scene.command(SESSION, Command::ApproachBookmark { target_id: None, point: Some(point) }, NOON);
    assert_eq!(scene.pilots[&SESSION].ship.ball().target_point, Some(point));
    scene.command(SESSION, Command::WarpTo { target_id: BELT_B, range: 0.0 }, NOON);
    let factor = scene.pilots[&SESSION].ship.ball().warp_state.unwrap().warp_speed;
    let mut changed = spec();
    changed.warp_speed_au *= 2.0;
    scene.respec(SESSION, changed, NOON);
    let mut active = false;
    for i in 1..600 {
        let now = NOON + seconds(i);
        let out = scene.poll(now);
        if out.iter().any(|o| matches!(o, Out::WarpExited { .. })) {
            assert!(active);
            assert!(out.iter().any(|o| matches!(o, Out::Arrived { belt_id: BELT_B, .. })));
            scene.command(SESSION, Command::Stop, now);
            assert!(!scene.poll(now + seconds(60)).iter().any(|o| matches!(o, Out::Arrived { .. })));
            return;
        }
        let ship = &scene.pilots[&SESSION].ship;
        if matches!(ship.course, Course::Warp { active: true, .. }) {
            let warp = ship.ball().warp_state.unwrap();
            assert_eq!(warp.warp_speed, factor);
            assert!((stamp_at(NOON) as f64..=stamp_at(now) as f64).contains(&warp.effect_stamp));
            active = true;
        }
    }
    panic!("warp never exited");
}

#[test]
fn a_warp_to_a_belt_ends_with_an_arrival_at_that_belt_told_where_it_is() {
    let mut scene = scene_with_belts();
    let (arrived, _) = arrivals_of_a_warp(&mut scene, BELT_B, NOON);
    assert_eq!(
        arrived,
        [Out::Arrived { session: SESSION, belt_id: BELT_B, position: Vec3::new(20_100_000.0, 0.0, 0.0) }],
        "the position is the belt's, not where the ship stopped"
    );
}

#[test]
fn a_warp_to_what_lies_by_belts_arrives_at_the_nearest_of_them() {
    let mut scene = scene_with_belts();
    let (arrived, _) = arrivals_of_a_warp(&mut scene, MOON_BY_THE_BELTS, NOON);
    assert!(matches!(arrived[..], [Out::Arrived { belt_id: BELT_B, .. }]), "{arrived:?}");
}

#[test]
fn occupied_belts_and_online_skyhooks_are_checked_every_thirty_seconds() {
    let mut scene = scene_with_belts();
    Arc::make_mut(&mut scene.system).security = 0.0;
    let mut skyhook = reinforced_once_placement(&scene, crate::world::SKYHOOK_GROUP, 81826);
    skyhook.position = [20_050_000.0, 0.0, 0.0];
    let skyhook_id = skyhook.structure_id;
    scene.place_structure(skyhook.clone(), NOON);
    skyhook.structure_id += 1;
    skyhook.status.state = 0;
    scene.place_structure(skyhook, NOON);
    assert!(
        !scene.poll(NOON).iter().any(|out| matches!(out, Out::ServiceNotify { method: "BeltOccupied", .. }))
    );
    let position = [20_050_000.0, 0.0, 0.0];
    for session in [SESSION + 1, SESSION + 2] {
        let mut ship = spec();
        ship.ship_id += session as i64;
        ship.character_id += session as i64;
        ship.owner_id = ship.character_id;
        scene.enter_in_space(session, ship, position, [1.0, 0.0, 0.0], NOON).unwrap();
    }
    let checks = |scene: &mut Scene, elapsed| {
        scene
            .poll(NOON + seconds(elapsed))
            .into_iter()
            .filter_map(|out| match out {
                Out::ServiceNotify { session, service: "npc", method: "BeltOccupied", args } => {
                    Some((session, args[2].clone()))
                }
                _ => None,
            })
            .collect::<Vec<_>>()
    };
    let expected = [(SESSION + 1, id(BELT_A)), (SESSION + 1, id(BELT_B)), (SESSION + 1, id(skyhook_id))];
    assert!(checks(&mut scene, 29).is_empty());
    assert_eq!(checks(&mut scene, 30), expected);
    assert!(checks(&mut scene, 59).is_empty());
    assert_eq!(checks(&mut scene, 60), expected);
}

#[test]
fn a_warp_that_ends_far_from_every_belt_is_no_arrival() {
    let mut scene = scene_with_belts();
    let mut told = Vec::new();
    scene.command(SESSION, Command::SetSpeedFraction(0.0), NOON);
    scene.command(SESSION, Command::WarpTo { target_id: MOON_FAR_OFF, range: 0.0 }, NOON + seconds(1));
    let mut t = NOON + seconds(1);
    while t < NOON + seconds(600) {
        t += 2_500_000;
        told.extend(scene.poll(t));
    }
    assert!(scene.pilots[&SESSION].flight.is_none(), "the warp is over");
    assert!(told.iter().all(|out| !matches!(out, Out::Arrived { .. })), "{told:?}");
}

#[test]
fn belt_arrival_filters_by_each_radius_then_breaks_distance_ties_by_id() {
    let mut world = (*system()).clone();
    let mut large = celestial(BELT_B, BodyKind::Belt, 9, 300_000.0);
    large.radius = 50_000.0;
    world.bodies.push(large.clone());
    world.bodies.push(celestial(BELT_B + 1, BodyKind::Belt, 9, 260_000.0));
    large.id = BELT_A;
    large.position.x = -300_000.0;
    world.bodies.push(large);
    let scene = Scene::new(Arc::new(world));
    assert_eq!(scene.belt_arrived_at(SESSION, Vec3::new(0.0, 0.0, 0.0)).unwrap().0, BELT_A);
}

#[test]
fn a_belt_just_out_of_the_landing_radius_is_not_arrived_at_and_one_just_inside_is() {
    // 250 km (plus the belt's radius) off belt A, on the side away from belt B, is the edge of it
    let scene = scene_with_belts();
    let at = |x: f64| Vec3::new(x, 0.0, 0.0);
    let edge = 20_000_000.0 - BELT_LANDING_RADIUS - 1_000.0;
    assert_eq!(scene.belt_arrived_at(SESSION, at(edge)).map(|(id, _)| id), Some(BELT_A));
    assert_eq!(scene.belt_arrived_at(SESSION, at(edge - 1.0)), None);
    assert_eq!(scene.belt_arrived_at(SESSION, at(60_000_000.0)), None);
}

#[test]
fn a_jump_needs_a_gate_that_leads_where_the_client_says_and_a_ship_within_reach_of_it() {
    let mut scene = scene_by_a_gate();
    assert_eq!(refusal(&scene.command(SESSION, jump(42, 0), NOON)), "STARGATE_NOT_FOUND");
    assert_eq!(
        refusal(&scene.command(SESSION, jump(STATION, 0), NOON)),
        "STARGATE_NOT_FOUND",
        "a station is not a gate"
    );
    assert_eq!(
        refusal(&scene.command(SESSION, jump(NEAR_GATE, 50_000_009), NOON)),
        "STARGATE_DESTINATION_MISMATCH"
    );
    assert_eq!(refusal(&scene.command(SESSION, jump(FAR_GATE, 0), NOON)), "TOO_FAR_FROM_STARGATE");
    assert_eq!(refusal(&Scene::new(system()).command(SESSION, jump(NEAR_GATE, 0), NOON)), "NO_SHIP_IN_SPACE");
    // none of it touched the ship
    assert!(matches!(scene.ship(SESSION, NOON).unwrap().course, Course::Goto));
}

#[test]
fn a_ship_may_jump_from_two_and_a_half_kilometres_off_the_gates_surface_and_not_from_further() {
    let at = |gap: f64| {
        let mut scene = scene_by_a_gate();
        let gate = scene.system().body(NEAR_GATE).unwrap().clone();
        let pilot = scene.pilots.get_mut(&SESSION).unwrap();
        let offset = gate.radius + pilot.ship.spec.radius + gap;
        pilot.ship.position = Vec3::new(gate.position.x, gate.position.y + offset, gate.position.z);
        scene.command(SESSION, jump(NEAR_GATE, 0), NOON)
    };
    assert!(matches!(at(2_499.0)[1], Out::Jumping { .. }));
    assert!(matches!(at(2_500.0)[1], Out::Jumping { .. }), "the range itself is in");
    assert_eq!(refusal(&at(2_501.0)), "TOO_FAR_FROM_STARGATE");
}

#[test]
fn a_jump_stops_the_ship_and_tells_the_client_the_jump_out_effect_and_the_stop_in_one_update() {
    let mut scene = scene_by_a_gate();
    let out = scene.command(SESSION, jump(NEAR_GATE, ARRIVAL_GATE), NOON);
    assert_eq!(out.len(), 2);
    assert_eq!(action_names(&out[0]), ["OnSpecialFX", "Stop"]);
    let stamps = stamps(&out[0]);
    assert_eq!(stamps[0], stamps[1], "at one stamp, as the reference sends them");
    let (_, fx) = &actions_of(&out[0])[0];
    assert_eq!(
        fx[..],
        [
            Value::None,
            Value::None,
            Value::Int(NEAR_GATE),
            Value::None,
            Value::Str("effects.JumpOut".into()),
            Value::Int(0),
            Value::Int(1),
            Value::Int(0),
            Value::Int(-1),
            Value::None,
            Value::None,
            Value::Int(0),
            Value::Tuple(vec![Value::Int(i64::from(OTHER_SYSTEM)), Value::None]),
        ]
    );
    assert_eq!(
        out[1],
        Out::Jumping {
            session: SESSION,
            command: 9,
            destination_system: OTHER_SYSTEM,
            destination_gate: ARRIVAL_GATE
        }
    );
    let ship = scene.ship(SESSION, NOON + seconds(1)).unwrap();
    assert_eq!((ship.course, speed(ship)), (Course::Stop, 0.0), "a ship that went in flying stands still");
}

#[test]
fn a_ship_that_is_told_the_gate_only_is_taken_too() {
    let mut scene = scene_by_a_gate();
    let out = scene.command(SESSION, jump(NEAR_GATE, 0), NOON);
    assert!(matches!(out[1], Out::Jumping { destination_gate: ARRIVAL_GATE, .. }));
}

#[test]
fn the_ship_leaves_four_seconds_after_the_command_and_not_before() {
    let mut scene = scene_by_a_gate();
    let module_id = spec().modules[0].item_id;
    let mut profile = heat_profile_for_spec(1);
    profile.initial_rack_heat[HeatRack::Medium.index()] = 42.0;
    scene.set_heat_profile(SESSION, profile, NOON).unwrap();
    scene.set_module_overheat(SESSION, module_id, true, NOON).unwrap();

    scene.command(SESSION, jump(NEAR_GATE, 0), NOON);
    assert!(scene.due_jumps(NOON + seconds(3)).0.is_empty());
    assert!(scene.due_jumps(NOON + seconds(4) - 1).0.is_empty());
    let (gone, told) = scene.due_jumps(NOON + seconds(4));
    assert!(told.iter().any(|out| matches!(
        out, Out::Notify { session: SESSION, name: "OnGodmaShipEffect", args, .. }
            if args[1] == int(3175) && args[4] == int(0)
    )));
    assert_eq!(gone.len(), 1);
    let traveller = &gone[0];
    assert_eq!(
        (
            traveller.session,
            traveller.from_system,
            traveller.from_gate,
            traveller.to_system,
            traveller.to_gate
        ),
        (SESSION, 30_000_001, NEAR_GATE, OTHER_SYSTEM, ARRIVAL_GATE)
    );
    let heat_module = &traveller.pilot.heat.modules[&module_id];
    assert!(!heat_module.overloaded());
    assert_eq!(heat_module.pending_overload, None);
    assert_eq!(traveller.pilot.heat.levels[HeatRack::Medium.index()], 42.0);
    assert!(scene.is_empty(), "it is no longer here");
    assert!(scene.due_jumps(NOON + seconds(9)).0.is_empty(), "and goes once");
}

#[test]
fn the_effects_stamp_can_hold_the_ship_back_beyond_the_four_seconds() {
    // stamps run at most two ahead of the clock: when the effect is stamped ahead, the ship leaves three seconds after that stamp begins
    let mut scene = scene_by_a_gate();
    scene.next_stamp = stamp_at(NOON) + 2; // the update for the effect will be the last that may be sent ahead of the clock
    let out = scene.command(SESSION, jump(NEAR_GATE, 0), NOON);
    let stamp = stamps(&out[0])[0];
    assert_eq!(stamp, i64::from(stamp_at(NOON)) + 2);
    let leaves = (stamp + UNIX_EPOCH_SECONDS + 3) * TICKS_PER_SECOND;
    assert!(leaves > NOON + seconds(4), "a later moment than the four seconds");
    assert!(scene.due_jumps(leaves - 1).0.is_empty());
    assert_eq!(scene.due_jumps(leaves).0.len(), 1);
}

#[test]
fn a_ship_that_has_gone_into_a_gate_takes_no_orders_and_cannot_jump_again() {
    let mut scene = scene_by_a_gate();
    scene.command(SESSION, jump(NEAR_GATE, 0), NOON);
    assert_eq!(
        refusal(&scene.command(SESSION, jump(NEAR_GATE, 0), NOON + seconds(1))),
        "STARGATE_JUMP_IN_PROGRESS"
    );
    for command in [
        Command::SetSpeedFraction(1.0),
        Command::Stop,
        Command::Dock { station_id: STATION },
        Command::WarpTo { target_id: FAR_GATE, range: 0.0 },
    ] {
        let out = scene.command(SESSION, command, NOON + seconds(1));
        assert_eq!(
            out,
            [Out::Refused { session: SESSION, command: command.code(), reason: "JUMPING" }],
            "{command:?}"
        );
    }
}

fn other_scene() -> Scene {
    Scene::new(Arc::new(gated_systems().1))
}

fn jumped(scene: &mut Scene) -> Traveller {
    scene.command(SESSION, jump(NEAR_GATE, 0), NOON);
    // (a scene that has been bound has stamped ahead: the ship may leave a second or two after the four)
    scene.due_jumps(NOON + seconds(6)).0.pop().unwrap()
}

/// A reactive armor hardener (type 4403, effect 4928) and a second module the pilot runs, both started on the ship at rest.
fn a_running_hardener_and_a_module(scene: &mut Scene) -> (i64, i64) {
    let hardener = crate::modules::Effect {
        rules: Default::default(),
        burns_fuel: false,
        module_id: 9_001,
        module_type: 4403,
        effect_id: 4928,
        fx: "effects.AdaptiveArmorHardener".to_string(),
        duration_ms: 10_000.0,
        capacitor_need: 0.0,
        fallback_capacitor_need: 0.0,
        repeat: 1000,
        target_id: 0,
        turret: None,
        action: Some(crate::modules::Action::ResistanceShift {
            seed: [0.85; 4],
            shift: 0.06,
            attribute_ids: [267, 270, 269, 268],
        }),
        on: None,
        off: None,
        on_changes: Vec::new(),
        off_changes: Vec::new(),
    };
    let started = scene.activate(SESSION, hardener, NOON);
    assert!(matches!(started.first(), Some(Out::Accepted { .. })), "{started:?}");
    assert!(scene.pilots[&SESSION].ship.health.shift_profile().is_some());
    (9_001, 9_002)
}

#[test]
fn a_stargate_jump_stops_every_module_the_ship_runs_and_the_hardener_profile_with_it() {
    let mut scene = scene_by_a_gate();
    let (hardener, _) = a_running_hardener_and_a_module(&mut scene);
    scene.command(SESSION, jump(NEAR_GATE, 0), NOON);
    let (travellers, told) = scene.due_jumps(NOON + seconds(6));
    let traveller = travellers.into_iter().next().expect("the ship jumps");
    // the host is told each module ended once, for the reason a forbidden effect has
    let ended: Vec<(i64, u8)> = told
        .iter()
        .filter_map(|o| match o {
            Out::ModuleEnded { session, module_id, reason } if *session == SESSION => {
                Some((*module_id, *reason))
            }
            _ => None,
        })
        .collect();
    assert_eq!(ended, [(hardener, 3)]);
    assert_eq!(traveller.pilot.modules.running_count(), 0, "nothing the pilot ran goes through the gate");
    assert_eq!(
        traveller.pilot.ship.health.shift_profile(),
        None,
        "the profile is reset, not kept for a later start"
    );
}

#[test]
fn a_ship_appears_in_front_of_the_gate_it_comes_out_of_at_rest() {
    let mut scene = scene_by_a_gate();
    let traveller = jumped(&mut scene);
    let mut there = other_scene();
    there.arrive(traveller, NOON + seconds(5)).unwrap();
    let gate = there.system().body(ARRIVAL_GATE).unwrap().clone();
    let ship = there.ship(SESSION, NOON + seconds(5)).unwrap().clone();
    assert_eq!((ship.course, ship.velocity, ship.speed_fraction), (Course::Stop, Vec3::ZERO, 0.0));
    let apart = ((ship.position.x - gate.position.x).powi(2)
        + (ship.position.y - gate.position.y).powi(2)
        + (ship.position.z - gate.position.z).powi(2))
    .sqrt();
    assert!((apart - (10_000.0 + 47.0 + 12_000.0)).abs() < 1e-6, "{apart} m from the gate's centre");
    let facing = crate::gate::forward(&gate);
    let along = ((ship.position.x - gate.position.x) * facing.x
        + (ship.position.y - gate.position.y) * facing.y
        + (ship.position.z - gate.position.z) * facing.z)
        / apart;
    assert!(along >= (std::f64::consts::PI / 4.0).cos() - 1e-9, "in the cone in front of the gate: {along}");
    let away = motion::unit(Vec3::new(
        ship.position.x - gate.position.x,
        ship.position.y - gate.position.y,
        ship.position.z - gate.position.z,
    ))
    .unwrap();
    let alike = ship.direction.x * away.x + ship.direction.y * away.y + ship.direction.z * away.z;
    assert!(alike > 1.0 - 1e-9, "the ship faces away from the gate: {alike}");
}

#[test]
fn binding_a_ship_that_came_through_a_gate_sends_the_ship_the_state_and_the_numbers_and_no_undock_priming() {
    let mut scene = scene_by_a_gate();
    let traveller = jumped(&mut scene);
    let mut there = other_scene();
    there.arrive(traveller, NOON + seconds(5)).unwrap();
    let bound = there.bind(SESSION, NOON + seconds(6));
    let names: Vec<Vec<String>> = bound.iter().map(action_names).collect();
    let notifications: Vec<&str> = bound
        .iter()
        .map(|o| match o {
            Out::Notify { name, .. } => *name,
            other => panic!("{other:?}"),
        })
        .collect();
    assert_eq!(notifications, ["OnSetTimeDilation", "DoSimClockRebase", "DoDestinyUpdate"]);
    assert_eq!(names[2], ["SetState", "SetBallAgility", "SetBallMass", "SetMaxSpeed"]);
    assert_eq!(cloak_mode_of(&set_state_buffer(&bound[2]), spec().ship_id), 2);
    assert!(matches!(&bound[2], Out::Notify { args, .. } if args[1] == Value::Bool(false)));
    // the ship's own ball says it is stopped
    assert_eq!(there.ship(SESSION, NOON + seconds(6)).unwrap().course, Course::Stop);
    let refreshed = there.update_state(SESSION, NOON + seconds(7));
    assert_eq!(cloak_mode_of(&set_state_buffer(&refreshed[0]), spec().ship_id), 2);
    there.command(SESSION, Command::GotoDirection(Vec3::new(0.0, 0.0, 1.0)), NOON + seconds(8));
    let visible = there.update_state(SESSION, NOON + seconds(9));
    assert_eq!(cloak_mode_of(&set_state_buffer(&visible[0]), spec().ship_id), 0);
}

#[test]
fn a_gate_arrival_is_not_sent_to_destination_observers_until_the_jump_cloak_ends() {
    let mut destination = other_scene();
    let mut observer = spec();
    observer.ship_id += 100;
    observer.character_id += 100;
    observer.owner_id += 100;
    let gate = destination.system.body(ARRIVAL_GATE).unwrap();
    destination
        .enter_in_space(
            SESSION + 1,
            observer,
            [gate.position.x + 30_000.0, gate.position.y, gate.position.z],
            [1.0, 0.0, 0.0],
            NOON,
        )
        .unwrap();
    destination.bind(SESSION + 1, NOON);

    let traveller = jumped(&mut scene_by_a_gate());
    let arrival = destination.arrive(traveller, NOON + seconds(5)).unwrap();

    assert_eq!(arrival.len(), 1);
    assert!(matches!(&arrival[0], Out::Notify { session, .. } if *session == SESSION + 1));
    assert_eq!(
        full_actions_of(&arrival[0]),
        [(
            "OnClientControllerEvent".to_string(),
            vec![id(ARRIVAL_GATE), id(spec().ship_id), text("Arrival")]
        )]
    );
    assert!(!destination.pilots[&(SESSION + 1)].sees.contains(&SESSION));
}

#[test]
fn gate_departure_controller_event_reaches_nearby_bound_observers() {
    let mut scene = scene_by_a_gate();
    let position = scene.system.body(NEAR_GATE).unwrap().position;
    let mut observer = spec();
    observer.ship_id += 100;
    observer.character_id += 100;
    observer.owner_id += 100;
    scene
        .enter_in_space(SESSION + 1, observer, [position.x, position.y, position.z], [1.0, 0.0, 0.0], NOON)
        .unwrap();
    scene.bind(SESSION + 1, NOON);
    scene.command(SESSION, jump(NEAR_GATE, 0), NOON);
    let (_, out) = scene.due_jumps(NOON + seconds(6));
    let events: Vec<_> = out
        .iter()
        .filter(|item| action_names(item).contains(&"OnClientControllerEvent".to_string()))
        .collect();
    assert_eq!(events.len(), 1);
    assert!(matches!(events[0], Out::Notify { session, .. } if *session == SESSION + 1));
    assert_eq!(
        full_actions_of(events[0]),
        [("OnClientControllerEvent".to_string(), vec![id(NEAR_GATE), id(spec().ship_id), text("Departure")])]
    );
}

#[test]
fn a_gate_cloak_expires_on_the_simulation_clock_and_introduces_the_ship_to_its_observers() {
    let mut destination = other_scene();
    let mut observer = spec();
    observer.ship_id += 100;
    observer.character_id += 100;
    observer.owner_id += 100;
    let gate = destination.system.body(ARRIVAL_GATE).unwrap();
    destination
        .enter_in_space(
            SESSION + 1,
            observer,
            [gate.position.x + 30_000.0, gate.position.y, gate.position.z],
            [1.0, 0.0, 0.0],
            NOON,
        )
        .unwrap();
    destination.bind(SESSION + 1, NOON);

    let traveller = jumped(&mut scene_by_a_gate());
    destination.arrive(traveller, NOON + seconds(5)).unwrap();
    let bound = destination.bind(SESSION, NOON + seconds(6));
    assert_eq!(cloak_mode_of(&set_state_buffer(&bound[2]), spec().ship_id), 2);
    assert!(!destination.pilots[&(SESSION + 1)].sees.contains(&SESSION));

    let expired = destination.poll(NOON + seconds(66));
    let owner_updates: Vec<_> = expired
        .iter()
        .filter(
            |out| matches!(out, Out::Notify { session, name: "DoDestinyUpdate", .. } if *session == SESSION),
        )
        .collect();
    let observer_updates: Vec<_> = expired
        .iter()
        .filter(|out| matches!(out, Out::Notify { session, name: "DoDestinyUpdate", .. } if *session == SESSION + 1))
        .collect();

    assert!(
        owner_updates.iter().any(|out| action_names(out).contains(&"UncloakBall".to_string())),
        "the owner's ball cloak expires: {owner_updates:?}"
    );
    assert_eq!(
        expanded_action_names(observer_updates.first().unwrap()),
        ["AddBalls2", "SetBallAgility", "SetBallMass", "SetMaxSpeed", "OnSpecialFX"]
    );
    assert!(destination.pilots[&(SESSION + 1)].sees.contains(&SESSION));
    assert!(!destination.pilots[&SESSION].jump_cloaked);
}

#[test]
fn an_accepted_movement_cancels_gate_cloak_then_introduces_the_ship_to_observers() {
    let mut destination = other_scene();
    let mut observer = spec();
    observer.ship_id += 100;
    observer.character_id += 100;
    observer.owner_id += 100;
    let gate = destination.system.body(ARRIVAL_GATE).unwrap();
    destination
        .enter_in_space(
            SESSION + 1,
            observer,
            [gate.position.x + 30_000.0, gate.position.y, gate.position.z],
            [1.0, 0.0, 0.0],
            NOON,
        )
        .unwrap();
    destination.bind(SESSION + 1, NOON);

    let traveller = jumped(&mut scene_by_a_gate());
    destination.arrive(traveller, NOON + seconds(5)).unwrap();
    destination.bind(SESSION, NOON + seconds(6));

    let moved_at = NOON + seconds(7);
    let moved = destination.command(SESSION, Command::SetSpeedFraction(1.0), moved_at);
    assert_eq!(action_names(&moved[0]), ["UncloakBall", "OnSpecialFX"]);
    assert_eq!(action_names(&moved[1]), ["SetSpeedFraction"]);
    assert!(matches!(moved.last(), Some(Out::Accepted { command: 1, .. })));
    assert!(!destination.pilots[&SESSION].jump_cloaked);
    assert!(!destination.pilots[&(SESSION + 1)].sees.contains(&SESSION));

    let reconciled = destination.poll(moved_at + 1);
    let observer_update = reconciled.iter().find(
        |out| matches!(out, Out::Notify { session, name: "DoDestinyUpdate", .. } if *session == SESSION + 1),
    );
    assert_eq!(
        observer_update.map(expanded_action_names).unwrap_or_default(),
        ["AddBalls2", "SetBallAgility", "SetBallMass", "SetMaxSpeed", "OnSpecialFX"]
    );
    assert!(destination.pilots[&(SESSION + 1)].sees.contains(&SESSION));
}

#[test]
fn a_refused_movement_does_not_cancel_gate_cloak() {
    let mut destination = other_scene();
    let mut observer = spec();
    observer.ship_id += 100;
    observer.character_id += 100;
    observer.owner_id += 100;
    let gate = destination.system.body(ARRIVAL_GATE).unwrap();
    destination
        .enter_in_space(
            SESSION + 1,
            observer,
            [gate.position.x + 30_000.0, gate.position.y, gate.position.z],
            [1.0, 0.0, 0.0],
            NOON,
        )
        .unwrap();
    destination.bind(SESSION + 1, NOON);

    let traveller = jumped(&mut scene_by_a_gate());
    destination.arrive(traveller, NOON + seconds(5)).unwrap();
    destination.bind(SESSION, NOON + seconds(6));
    destination.pilots.get_mut(&SESSION).unwrap().immobile_until = NOON + seconds(10);

    let refused =
        destination.command(SESSION, Command::GotoDirection(Vec3::new(1.0, 0.0, 0.0)), NOON + seconds(7));
    assert_eq!(refused, [Out::Refused { session: SESSION, command: 2, reason: "IMMOBILE" }]);
    assert!(destination.pilots[&SESSION].jump_cloaked);
    assert!(!destination.pilots[&(SESSION + 1)].sees.contains(&SESSION));
}

#[test]
fn a_ship_that_has_jumped_is_not_told_of_the_others_until_it_binds_the_ballpark_there() {
    let mut scene = scene_by_a_gate();
    scene.bind(SESSION, NOON); // it had bound the ballpark of the system it leaves
    let traveller = jumped(&mut scene);
    let mut there = other_scene();
    there.arrive(traveller, NOON + seconds(5)).unwrap();
    // the ship arrived: it has bound nothing here, so it is told nothing and holds nothing in view until it does
    let pilot = there.pilots.get(&SESSION).unwrap();
    assert!(!pilot.bound && pilot.sees.is_empty());
    there.bind(SESSION, NOON + seconds(6));
    assert!(there.pilots.get(&SESSION).unwrap().bound);
}

#[test]
fn an_ansiblex_uses_the_jump_out_and_arrival_pipeline_and_checks_live_range() {
    const SOURCE: i64 = 90_000_101;
    const DESTINATION: i64 = 90_000_102;
    let (mut origin, mut destination) = gated_systems();
    let mut reference = Scene::new(system());
    reference.undock(SESSION, spec(), STATION, NOON).unwrap();
    let reference_position = reference.ship(SESSION, NOON).unwrap().position;
    let mut source = celestial(SOURCE, BodyKind::Structure, 1_408, reference_position.x + 1_500.0);
    source.position = Vec3::new(reference_position.x + 1_500.0, reference_position.y, reference_position.z);
    origin.bodies.push(source);
    destination.bodies.push(celestial(DESTINATION, BodyKind::Structure, 1_408, 20_000_000.0));
    let mut scene = Scene::new(Arc::new(origin));
    scene.undock(SESSION, spec(), STATION, NOON).unwrap();
    let command = Command::StructureJump {
        structure_id: SOURCE,
        destination_system: OTHER_SYSTEM,
        destination_structure_id: DESTINATION,
    };

    let out = scene.command(SESSION, command, NOON);
    assert_eq!(out.len(), 2, "{out:?}");
    assert_eq!(action_names(&out[0]), ["OnSpecialFX", "Stop"]);
    assert_eq!(
        out[1],
        Out::Jumping {
            session: SESSION,
            command: 35,
            destination_system: OTHER_SYSTEM,
            destination_gate: DESTINATION,
        }
    );
    assert_eq!(
        scene.command(SESSION, command, NOON + seconds(1)),
        [Out::Refused { session: SESSION, command: 35, reason: "STARGATE_JUMP_IN_PROGRESS" }]
    );
    let (travellers, _) = scene.due_jumps(NOON + seconds(4));
    let traveller = travellers.into_iter().next().unwrap();
    assert_eq!((traveller.to_system, traveller.to_gate), (OTHER_SYSTEM, DESTINATION));

    let mut arrival = Scene::new(Arc::new(destination));
    arrival.arrive(traveller, NOON + seconds(4)).unwrap();
    assert!(arrival.contains(SESSION));

    let mut too_far = Scene::new(Arc::new({
        let (mut origin, _) = gated_systems();
        origin.bodies.push(celestial(SOURCE, BodyKind::Structure, 1_408, 2_000_000.0));
        origin
    }));
    too_far.undock(SESSION, spec(), STATION, NOON).unwrap();
    assert_eq!(
        too_far.command(SESSION, command, NOON),
        [Out::Refused { session: SESSION, command: 35, reason: "TOO_FAR_FROM_STRUCTURE" }]
    );
}

#[test]
fn a_ship_sent_to_a_system_without_the_gate_is_given_back_and_goes_on_where_it_was() {
    let mut scene = scene_by_a_gate();
    let traveller = jumped(&mut scene);
    // a system that has no gate with that id
    let mut wrong = Scene::new(system());
    let back = wrong.arrive(traveller, NOON + seconds(5)).unwrap_err();
    assert!(wrong.is_empty());
    scene.restore(*back, NOON + seconds(6));
    let told = scene.command(SESSION, Command::SetSpeedFraction(1.0), NOON + seconds(6));
    assert!(matches!(told[0], Out::Notify { .. }), "it takes orders again: {told:?}");
    // and it can try the jump again
    assert!(matches!(scene.command(SESSION, jump(NEAR_GATE, 0), NOON + seconds(7))[1], Out::Jumping { .. }));
}

#[test]
fn keeping_at_jump_range_brings_a_ship_close_enough_to_use_a_stargate() {
    let mut scene = scene_by_a_gate();
    let gate = scene.system().body(NEAR_GATE).unwrap().clone();
    let ship = &mut scene.pilots.get_mut(&SESSION).unwrap().ship;
    let reach = crate::gate::JUMP_RANGE;
    ship.position = Vec3::new(
        gate.position.x + gate.radius + ship.spec.radius + reach + 20.0,
        gate.position.y,
        gate.position.z,
    );
    ship.velocity = Vec3::ZERO;
    assert_eq!(refusal(&scene.command(SESSION, jump(NEAR_GATE, 0), NOON)), "TOO_FAR_FROM_STARGATE");
    scene.command(SESSION, Command::FollowBall { target_id: NEAR_GATE, range: reach }, NOON);
    let at = NOON + seconds(5);
    let ship = scene.ship(SESSION, at).unwrap();
    assert!(crate::gate::surface_distance(&gate, ship.position, ship.spec.radius) < reach);
    let out = scene.command(SESSION, jump(NEAR_GATE, 0), at);
    assert!(out.iter().any(|event| matches!(event, Out::Jumping { .. })), "{out:?}");
}

#[test]
fn a_warp_to_a_gate_ends_within_jump_range_of_it_and_the_jump_is_accepted() {
    let mut scene = scene_by_a_gate();
    scene.command(SESSION, Command::SetSpeedFraction(0.0), NOON);
    let warp_at = NOON + seconds(1);
    let told = scene.command(SESSION, Command::WarpTo { target_id: FAR_GATE, range: 0.0 }, warp_at);
    assert_eq!(action_names(&told[0]), ["OnSpecialFX", "SetSpeedFraction", "WarpTo"], "{told:?}");
    let refused = scene.command(SESSION, jump(FAR_GATE, 0), warp_at);
    assert!(
        refused.iter().any(|out| matches!(out, Out::Refused { reason: "TOO_FAR_FROM_STARGATE", .. })),
        "{refused:?}"
    );

    let gate = scene.system().body(FAR_GATE).unwrap().clone();
    let mut t = warp_at;
    while t < NOON + seconds(300) {
        t += 2_500_000;
        scene.poll(t);
        if scene.pilots[&SESSION].flight.as_ref().is_some_and(|flight| flight.is_warping()) {
            break;
        }
    }
    assert!(
        scene.pilots[&SESSION].flight.as_ref().is_some_and(|flight| flight.is_warping()),
        "warp did not start by {t}"
    );
    let in_warp = scene.command(SESSION, jump(FAR_GATE, 0), t);
    assert!(
        in_warp.iter().any(|out| matches!(out, Out::Refused { reason: "TOO_FAR_FROM_STARGATE", .. })),
        "{in_warp:?}"
    );

    while t < NOON + seconds(300) {
        t += 2_500_000;
        scene.poll(t);
        let ship = scene.ship(SESSION, t).unwrap();
        let surface = crate::gate::surface_distance(&gate, ship.position, ship.spec.radius);
        if scene.pilots[&SESSION].flight.as_ref().is_some_and(|flight| flight.is_coasting())
            && surface <= crate::gate::JUMP_RANGE
        {
            break;
        }
    }

    let ship = scene.ship(SESSION, t).unwrap().clone();
    assert!(
        scene.pilots[&SESSION].flight.as_ref().is_some_and(|flight| flight.is_coasting()),
        "warp did not drop out near the gate at {t}"
    );
    let surface = crate::gate::surface_distance(&gate, ship.position, ship.spec.radius);
    assert!(surface <= crate::gate::JUMP_RANGE, "{surface} m off the gate's surface");

    let position = ship.position;
    let out = scene.command(SESSION, jump(FAR_GATE, 0), t);
    assert!(out.iter().any(|out| matches!(out, Out::Jumping { .. })), "{out:?}");
    assert!(scene.pilots[&SESSION].flight.is_none(), "the jump cancels the old coast flight");
    scene.poll(t + seconds(1));
    let ship = scene.ship(SESSION, t + seconds(1)).unwrap();
    assert_eq!(ship.course, Course::Stop);
    assert_eq!(ship.position, position, "the ship remains stopped while the jump is pending");
    assert!(scene.pilots[&SESSION].flight.is_none(), "the old coast flight does not resume");
}
#[test]
fn a_stargate_jump_within_range_is_accepted_during_warp() {
    let mut scene = scene_by_a_gate();
    scene.command(SESSION, Command::SetSpeedFraction(0.0), NOON);
    let warp_at = NOON + seconds(1);
    scene.command(SESSION, Command::WarpTo { target_id: FAR_GATE, range: 0.0 }, warp_at);

    let mut now = warp_at;
    while now < NOON + seconds(300) {
        now += 2_500_000;
        scene.poll(now);
        if scene.pilots[&SESSION].flight.as_ref().is_some_and(|flight| flight.is_warping()) {
            break;
        }
    }
    assert!(scene.pilots[&SESSION].flight.as_ref().is_some_and(|flight| flight.is_warping()));

    let gate = scene.system().body(FAR_GATE).unwrap().clone();
    let ship_radius = scene.pilots[&SESSION].ship.spec.radius;
    scene.pilots.get_mut(&SESSION).unwrap().ship.position =
        Vec3::new(gate.position.x + gate.radius + ship_radius + 1_000.0, gate.position.y, gate.position.z);

    let out = scene.command(SESSION, jump(FAR_GATE, 0), now);
    assert!(out.iter().any(|out| matches!(out, Out::Jumping { .. })), "{out:?}");
    assert!(scene.pilots[&SESSION].flight.is_none());
}

#[test]
fn a_warp_to_a_gate_with_the_same_calls_ends_at_the_same_point() {
    let land = || {
        let mut scene = scene_by_a_gate();
        scene.command(SESSION, Command::SetSpeedFraction(0.0), NOON);
        let told =
            scene.command(SESSION, Command::WarpTo { target_id: FAR_GATE, range: 0.0 }, NOON + seconds(1));
        let actions = actions_of(&told[0]);
        assert_eq!(actions[2].0, "WarpTo");
        assert_eq!(actions[2].1[3], real(0.0));
        actions[2].1.clone()
    };
    assert_eq!(land(), land());
}

fn heat_profile_for_spec(thermodynamics_level: u8) -> HeatProfile {
    let module = spec().modules[0].clone();
    HeatProfile {
        thermodynamics_level,
        modules: vec![HeatModuleProfile {
            module_id: module.item_id,
            flag: module.flag,
            structure_hp: 40.0,
            damage_hp: 0.0,
            heat_damage_hp: 4.0,
            heat_absorption_rate: 0.01,
            overload_effect_id: 3175,
            heat_immune: false,
            online: true,
        }],
        ..HeatProfile::default()
    }
}

#[test]
fn an_initial_zero_heat_profile_sends_no_module_attribute_change_on_bind() {
    let mut scene = scene();
    scene.set_heat_profile(SESSION, heat_profile_for_spec(0), NOON).unwrap();
    scene.bind(SESSION, NOON);

    let told = scene.poll(NOON + TICKS_PER_SECOND);
    assert!(
        !told.iter().any(|out| matches!(out, Out::Notify { name: "OnModuleAttributeChanges", .. })),
        "{:?}",
        told
    );
}

#[test]
fn rack_heat_uses_exponential_generation_and_dissipation() {
    let generated = rack_heat_after(0.0, 100.0, 0.01, 1.0, 0.01, 10.0);
    assert!((generated - (100.0 * (1.0 - (-0.1_f64).exp()))).abs() < 1e-9);

    let cooled = rack_heat_after(50.0, 100.0, 0.0, 1.0, 0.01, 10.0);
    assert!((cooled - (50.0 * (-0.1_f64).exp())).abs() < 1e-9);
    assert_eq!(rack_heat_after(100.0, 100.0, 0.01, 1.0, 0.01, 10.0), 100.0);
}

#[test]
fn dogma_rack_heat_rounds_to_zero_only_while_cooling() {
    // heatAttribute.py:15-24 uses the rounded value only for the cooling cutoff.
    assert_eq!(rack_heat_after(0.5, 100.0, 0.0, 1.0, 0.01, 1.0), 0.0);
    assert_eq!(rack_heat_after(0.5, 100.0, 0.0, 1.0, 0.0, 1.0), 0.5);
    assert_eq!(rack_heat_after(0.4, 100.0, 4e-8, 1.0, 0.01, 1.0), 0.0);
    assert_eq!(rack_heat_after(1.0, 100.0, 5e-8, 0.0, 0.01, 1.0), 1.0);

    let mut scene = scene();
    let profile = heat_profile_for_spec(1);
    let module = &profile.modules[0];
    let module_id = module.module_id;
    let (rack, _) = heat_rack_slot(module.flag).unwrap();
    scene.set_heat_profile(SESSION, profile, NOON).unwrap();
    scene.set_module_overheat(SESSION, module_id, true, NOON).unwrap();
    let state = &mut scene.pilots.get_mut(&SESSION).unwrap().heat;
    let cycling = BTreeSet::from([module_id]);
    for step in 1..=100 {
        advance_rack_heat(state, &cycling, NOON + step * (TICKS_PER_SECOND / 100));
    }
    let expected = 100.0 * (1.0 - (-0.01_f64).exp());
    assert!((state.levels[rack.index()] - expected).abs() < 1e-9);
}

#[test]
fn heat_damage_chance_is_zero_when_cold_and_falls_off_by_slot_distance() {
    assert_eq!(heat_damage_chance(0.0, 100.0, 0.63, 0), 0.0);
    assert_eq!(heat_damage_chance(100.0, 100.0, 0.63, 0), 1.0);
    let adjacent = heat_damage_chance(50.0, 100.0, 0.63, 1);
    let far_edge = heat_damage_chance(50.0, 100.0, 0.63, 7);
    assert!((adjacent - 0.315).abs() < 1e-12);
    assert!(far_edge > 0.0 && far_edge < adjacent);
    assert_eq!(heat_damage_chance(50.0, 100.0, 0.63, 0), 0.5);
}

#[test]
fn heat_damage_clamps_to_module_structure_and_reports_burnout_at_the_boundary() {
    assert_eq!(heat_damage_after(38.0, 40.0, 1.0), (39.0, false));
    assert_eq!(heat_damage_after(39.0, 40.0, 4.0), (40.0, true));
    assert_eq!(heat_damage_after(0.0, 40.0, 100.0), (40.0, true));
    assert_eq!(heat_damage_after(40.0, 40.0, 1.0), (40.0, true));
}

#[test]
fn overheat_requests_apply_at_cycle_boundaries_and_idle_modules_can_be_primed() {
    fn transitions(out: &[Out]) -> Vec<(Value, Value, Value, Value)> {
        out.iter()
            .filter_map(|message| match message {
                Out::Notify { session: SESSION, name: "OnGodmaShipEffect", args, .. }
                    if args[1] == int(3175) =>
                {
                    Some((args[2].clone(), args[3].clone(), args[4].clone(), args[6].clone()))
                }
                _ => None,
            })
            .collect()
    }

    let mut scene = scene();
    let profile = heat_profile_for_spec(1);
    let module_id = profile.modules[0].module_id;
    scene.set_heat_profile(SESSION, profile, NOON).unwrap();

    scene.bind(SESSION, NOON);
    let start = scene.set_module_overheat(SESSION, module_id, true, NOON).unwrap();
    assert_eq!(transitions(&start), vec![(filetime(NOON), int(1), int(1), filetime(NOON))]);
    let ship = spec();
    let Out::Notify { id_type, args, .. } = &start[0] else { panic!("missing overload notification") };
    assert_eq!(*id_type, "clientID");
    assert_eq!(
        args.as_ref(),
        [
            id(module_id),
            int(3175),
            filetime(NOON),
            int(1),
            int(1),
            tuple([
                id(module_id),
                id(ship.character_id),
                id(ship.ship_id),
                Value::None,
                Value::None,
                tuple([]),
                int(3175),
                Value::None
            ]),
            filetime(NOON),
            int(-1),
            int(-1),
            Value::None,
        ]
    );
    assert_eq!(
        transitions(&scene.replay_overheat(SESSION, NOON + 1)),
        vec![(filetime(NOON + 1), int(1), int(1), filetime(NOON))]
    );
    let stop = scene.set_module_overheat(SESSION, module_id, false, NOON).unwrap();
    assert_eq!(transitions(&stop), vec![(filetime(NOON), int(0), int(0), filetime(NOON))]);

    let effect = crate::modules::Effect {
        rules: Default::default(),
        burns_fuel: false,
        module_id,
        module_type: 21_857,
        effect_id: 1,
        fx: "effects.Test".to_string(),
        duration_ms: 1_000.0,
        capacitor_need: 0.0,
        fallback_capacitor_need: 0.0,
        repeat: 3,
        target_id: 0,
        turret: None,
        action: None,
        on: None,
        off: None,
        on_changes: Vec::new(),
        off_changes: Vec::new(),
    };
    assert!(scene.activate(SESSION, effect, NOON).iter().any(|out| matches!(out, Out::Accepted { .. })));

    let heat_events = |out: &[Out]| {
        out.iter()
            .filter_map(|message| match message {
                Out::Notify { session: SESSION, name, id_type, args }
                    if matches!(*name, "OnHeatAdded" | "OnHeatRemoved") =>
                {
                    assert_eq!(*id_type, "clientID");
                    assert_eq!(args.as_ref(), [int(1176), id(module_id)]);
                    Some(*name)
                }
                _ => None,
            })
            .collect::<Vec<_>>()
    };
    let first = NOON + TICKS_PER_SECOND;
    assert!(scene.set_module_overheat(SESSION, module_id, true, NOON).unwrap().is_empty());
    let pending = scene.poll(first - 1);
    assert!(transitions(&pending).is_empty());
    assert!(heat_events(&pending).is_empty());
    let started = scene.poll(first);
    assert_eq!(transitions(&started), vec![(filetime(first), int(1), int(1), filetime(first))]);
    assert_eq!(heat_events(&started), ["OnHeatAdded"]);

    let second = first + TICKS_PER_SECOND;
    assert!(scene.set_module_overheat(SESSION, module_id, false, first).unwrap().is_empty());
    let pending = scene.poll(second - 1);
    assert!(transitions(&pending).is_empty());
    assert!(heat_events(&pending).is_empty());
    let stopped = scene.poll(second);
    assert_eq!(transitions(&stopped), vec![(filetime(second), int(0), int(0), filetime(first))]);
    assert_eq!(heat_events(&stopped), ["OnHeatRemoved"]);
    let finished = scene.poll(second + TICKS_PER_SECOND);
    assert!(transitions(&finished).is_empty());
    assert!(heat_events(&finished).is_empty());
}

#[test]
fn scene_requires_thermodynamics_and_supports_idle_module_preheat() {
    let mut scene = Scene::new(system());
    let ship = spec();
    let module_id = ship.modules[0].item_id;
    scene.undock(SESSION, ship, STATION, NOON).unwrap();

    let mut initial = heat_profile_for_spec(0);
    initial.initial_rack_heat[HeatRack::Medium.index()] = 37.25;
    scene.set_heat_profile(SESSION, initial, NOON).unwrap();
    assert_eq!(scene.rack_heat_level(SESSION, HeatRack::Medium), Some(37.25));
    assert!(matches!(
        scene.set_module_overheat(SESSION, module_id, true, NOON),
        Err(HeatError::ThermodynamicsRequired)
    ));

    scene.set_heat_profile(SESSION, heat_profile_for_spec(1), NOON).unwrap();
    assert_eq!(scene.rack_heat_level(SESSION, HeatRack::Medium), Some(37.25));
    assert_eq!(scene.set_module_overheat(SESSION, module_id, true, NOON).unwrap().len(), 1);
    assert!(scene.pilots[&SESSION].heat.modules[&module_id].overloaded());
    assert_eq!(scene.set_rack_overheat(SESSION, HeatRack::Medium, false, NOON).unwrap().0, vec![module_id]);
    assert!(!scene.pilots[&SESSION].heat.modules[&module_id].overloaded());
}

#[test]
fn jumping_clears_overheat_requests_without_cooling_the_rack_instantly() {
    let mut scene = Scene::new(system());
    let ship = spec();
    let module_id = ship.modules[0].item_id;
    scene.undock(SESSION, ship, STATION, NOON).unwrap();

    let mut profile = heat_profile_for_spec(1);
    profile.initial_rack_heat[HeatRack::Medium.index()] = 42.0;
    scene.set_heat_profile(SESSION, profile, NOON).unwrap();
    scene.set_module_overheat(SESSION, module_id, true, NOON).unwrap();
    let pilot = scene.pilots.get_mut(&SESSION).unwrap();
    pilot.heat.modules.get_mut(&module_id).unwrap().pending_overload = Some(false);

    assert_eq!(pilot.clear_overheat(SESSION, NOON).len(), 1);

    let module = &pilot.heat.modules[&module_id];
    assert!(!module.overloaded());
    assert_eq!(module.pending_overload, None);
    assert_eq!(pilot.heat.levels[HeatRack::Medium.index()], 42.0);
}

#[test]
fn heat_profile_refresh_keeps_live_damage_and_applies_a_committed_repair() {
    let mut scene = scene();
    let mut profile = heat_profile_for_spec(1);
    let module_id = profile.modules[0].module_id;
    profile.modules[0].damage_hp = 4.0;
    scene.set_heat_profile(SESSION, profile.clone(), NOON).unwrap();
    scene.apply_overheating(
        HeatSettlement {
            attempts: vec![HeatDamageAttempt {
                session: SESSION,
                source_module_id: module_id,
                at: NOON,
                damage_hp: 3.0,
                targets: vec![(module_id, 1.0)],
            }],
            ..HeatSettlement::default()
        },
        NOON,
    );

    scene.set_heat_profile(SESSION, profile.clone(), NOON).unwrap();
    assert_eq!(scene.pilots[&SESSION].heat.modules[&module_id].profile.damage_hp, 7.0);

    profile.modules[0].damage_hp = 2.0;
    scene.set_heat_profile(SESSION, profile.clone(), NOON).unwrap();
    scene.set_heat_profile(SESSION, profile.clone(), NOON).unwrap();
    assert_eq!(scene.pilots[&SESSION].heat.modules[&module_id].profile.damage_hp, 5.0);

    profile.modules[0].damage_hp = 5.0;
    scene.set_heat_profile(SESSION, profile.clone(), NOON).unwrap();
    assert_eq!(scene.pilots[&SESSION].heat.modules[&module_id].profile.damage_hp, 5.0);

    profile.modules[0].damage_hp = 0.0;
    scene.set_heat_profile(SESSION, profile, NOON).unwrap();
    assert_eq!(scene.pilots[&SESSION].heat.modules[&module_id].profile.damage_hp, 0.0);
}

#[test]
fn lifecycle_burnout_ends_a_repeating_module_and_repair_allows_a_new_start() {
    let mut scene = scene();
    let mut profile = heat_profile_for_spec(5);
    let module = profile.modules[0].module_id;
    profile.modules[0].structure_hp = 4.0;
    profile.modules[0].heat_damage_hp = 4.0;
    scene.set_heat_profile(SESSION, profile.clone(), NOON).unwrap();
    let mut effect = crate::modules::tests::afterburner();
    effect.duration_ms = 1_000.0;
    let start = scene.activate(SESSION, effect.clone(), NOON);
    assert_eq!(crate::modules::tests::effect_states(&start, SESSION, module), [true]);
    let at = NOON + 3 * TICKS_PER_SECOND;
    scene.poll(at);
    scene.pilots.get_mut(&SESSION).unwrap().heat.levels[HeatRack::Medium.index()] = 100.0;
    scene.set_module_overheat(SESSION, module, true, at).unwrap();
    scene.poll(at + TICKS_PER_SECOND);
    let end = scene.poll(at + 2 * TICKS_PER_SECOND);
    let last = end.iter().rev().find_map(|event| match event {
        Out::Notify { name: "OnGodmaShipEffect", args, .. }
            if args[0] == id(module) && args[1] == int(i64::from(effect.effect_id)) =>
        {
            Some(&args[4])
        }
        _ => None,
    });
    assert_eq!(last, Some(&int(0)));
    assert!(scene.pilots[&SESSION].modules.running.is_empty());
    let repaired = at + 3 * TICKS_PER_SECOND;
    profile.modules[0].damage_hp = 4.0;
    scene.set_heat_profile(SESSION, profile.clone(), repaired).unwrap();
    profile.modules[0].damage_hp = 0.0;
    scene.set_heat_profile(SESSION, profile, repaired).unwrap();
    let again = scene.activate(SESSION, effect, repaired);
    assert_eq!(crate::modules::tests::effect_states(&again, SESSION, module), [true]);
}

#[test]
fn an_overheated_cycle_damages_and_burns_a_fitted_module_in_its_rack() {
    let mut scene = Scene::new(system());
    let ship = spec();
    let module_id = ship.modules[0].item_id;
    scene.undock(SESSION, ship, STATION, NOON).unwrap();

    scene.bind(SESSION, NOON);
    let mut profile = heat_profile_for_spec(5);
    profile.modules[0].structure_hp = 4.0;
    profile.modules[0].damage_hp = 3.25;
    profile.modules[0].heat_damage_hp = 0.75;
    scene.set_heat_profile(SESSION, profile, NOON).unwrap();
    scene.pilots.get_mut(&SESSION).unwrap().heat.levels[HeatRack::Medium.index()] = 100.0;
    scene.set_module_overheat(SESSION, module_id, true, NOON).unwrap();

    let effect = crate::modules::Effect {
        rules: Default::default(),
        burns_fuel: false,
        module_id,
        module_type: 21_857,
        effect_id: 1,
        fx: "effects.Test".to_string(),
        duration_ms: 1_000.0,
        capacitor_need: 0.0,
        fallback_capacitor_need: 0.0,
        repeat: 1,
        target_id: 0,
        turret: None,
        action: None,
        on: None,
        off: None,
        on_changes: Vec::new(),
        off_changes: Vec::new(),
    };
    let started = scene.activate(SESSION, effect, NOON);
    assert!(started.iter().any(|out| matches!(out, Out::Accepted { command: 17, .. })));
    assert_eq!(
        started.iter().filter(|out| matches!(out, Out::Notify { name: "OnHeatAdded", .. })).count(),
        1
    );

    let told = scene.poll(NOON + TICKS_PER_SECOND);
    assert!(told.iter().any(|out| matches!(out, Out::Notify { name: "OnModuleAttributeChanges", .. })));
    assert!(told.iter().any(|out| matches!(out, Out::ModuleEnded { session: SESSION, module_id: ended, .. } if *ended == module_id)));
    assert!(told.iter().any(|out| matches!(
        out, Out::Notify { session: SESSION, name: "OnGodmaShipEffect", args, .. }
            if args[1] == int(3175) && args[4] == int(0)
    )));
    assert_eq!(
        told.iter().filter(|out| matches!(out, Out::Notify { name: "OnHeatRemoved", .. })).count(),
        1
    );
    let damaged = &scene.pilots[&SESSION].heat.modules[&module_id].profile;
    assert_eq!(damaged.damage_hp, damaged.structure_hp);
    assert!(!damaged.online);
    assert!(!scene.pilots[&SESSION].heat.modules[&module_id].overloaded());
}

/// Moves every ship of the scene by one offset, out past the station's surface, so that none is within a smartbomb's restriction of it
/// (the ships keep their places among themselves).
pub(crate) fn clear_of_the_station(scene: &mut Scene) {
    let (sx, sy, sz) = {
        let station = scene.system().body(STATION).unwrap();
        (station.position.x, station.position.y, station.position.z)
    };
    let ship = scene.pilots.values().next().unwrap().ship.position;
    let (dx, dy, dz) = (ship.x - sx, ship.y - sy, ship.z - sz);
    let length = (dx * dx + dy * dy + dz * dz).sqrt().max(1.0);
    let away = 20_000.0;
    let offset = (dx / length * away, dy / length * away, dz / length * away);
    for pilot in scene.pilots.values_mut() {
        let p = pilot.ship.position;
        pilot.ship.position = eve_destiny::Vec3::new(p.x + offset.0, p.y + offset.1, p.z + offset.2);
    }
}

/// A cynosural field lit in the destination system (the host's record, put back in space with what is left of its life).
const CYNO_FIELD: i64 = crate::deployable::DEPLOYABLE_ID_BASE + 900;

fn lit_field_in(scene: &mut Scene, at: Vec3, now: i64) {
    let placement = crate::link::DeployedPlacement {
        solar_system_id: scene.solar_system_id(),
        deployable_id: CYNO_FIELD,
        name: "Cynosural Field".to_string(),
        type_id: 21_094,
        group_id: 2_020,
        position: [at.x, at.y, at.z],
        radius: 250.0,
        owner_id: 4_242,
        corporation_id: 0,
        alliance_id: 0,
        ship_id: 0,
        lifetime_ms: 600_000.0,
    };
    scene.restore_field(placement, now);
    assert!(scene.deployables.contains_key(&CYNO_FIELD), "the field is in space");
}

/// The jump as the host sends it: the hull's 95 % of the capacitor (SDE attribute 898), with no Jump Drive Operation.
const JUMP_CAPACITOR: f64 = 0.95;

fn cyno_jump(field_id: i64, destination_system: i32, spool_ms: f64) -> Command {
    Command::CynoJump { field_id, destination_system, spool_ms, capacitor: JUMP_CAPACITOR }
}

fn distance_between(a: Vec3, b: Vec3) -> f64 {
    ((a.x - b.x).powi(2) + (a.y - b.y).powi(2) + (a.z - b.z).powi(2)).sqrt()
}

#[test]
fn a_cyno_jump_leaves_when_its_spool_is_over_and_appears_within_the_field_spawn_radius() {
    let mut scene = scene_by_a_gate();
    let destination = other_scene().solar_system_id();
    let told = scene.command(SESSION, cyno_jump(CYNO_FIELD, destination, 300_000.0), NOON);
    assert!(
        told.iter().any(|o| matches!(o, Out::Jumping { destination_system, destination_gate: 0, .. } if *destination_system == destination)),
        "the spool is told: {told:?}"
    );
    assert!(scene.due_jumps(NOON + seconds(299)).0.is_empty(), "the drive is still spooling");
    let (travellers, _) = scene.due_jumps(NOON + seconds(301));
    let traveller = travellers.into_iter().next().expect("the ship leaves when the spool is over");
    assert_eq!(traveller.command, 26);
    assert_eq!(
        (traveller.to_system, traveller.to_field, traveller.to_gate),
        (destination, Some(CYNO_FIELD), 0)
    );

    let field = Vec3::new(1.0e6, 0.0, -2.0e6);
    let mut there = other_scene();
    lit_field_in(&mut there, field, NOON + seconds(301));
    there.arrive(traveller, NOON + seconds(302)).expect("the field is lit there");
    let ship = there.ship(SESSION, NOON + seconds(302)).unwrap().clone();
    let apart = distance_between(ship.position, field);
    assert!(apart <= 5_000.0, "the SDE spawn radius is 5 km, got {apart} m");
    assert!(apart > 2_455.0, "this deterministic arrival should not be on the 2,455 m ring, got {apart} m");
    let outward = Vec3::new(
        (ship.position.x - field.x) / apart,
        (ship.position.y - field.y) / apart,
        (ship.position.z - field.z) / apart,
    );
    assert!(
        (ship.direction.x - outward.x).abs() < 1e-6
            && (ship.direction.y - outward.y).abs() < 1e-6
            && (ship.direction.z - outward.z).abs() < 1e-6,
        "the ship's orientation follows the outward random spawn vector, as the reference uses: direction={:?}, outward={outward:?}",
        ship.direction
    );
    assert_eq!((ship.course, ship.speed_fraction), (Course::Stop, 0.0));
}

#[test]
fn a_cynosural_jump_stops_and_replaces_a_warp_in_progress() {
    let mut scene = scene_by_a_gate();
    let destination = other_scene().solar_system_id();
    let origin = scene.ship(SESSION, NOON).unwrap().position;
    let warp = scene.command(
        SESSION,
        Command::WarpToPoint {
            destination: Vec3::new(origin.x + 1_000_000.0, origin.y, origin.z),
            range: 0.0,
        },
        NOON,
    );
    assert!(matches!(warp.last(), Some(Out::Accepted { command: 21, .. })), "{warp:?}");
    assert!(scene.pilots[&SESSION].flight.as_ref().unwrap().is_in_warp_mode());

    let jump = scene.command(SESSION, cyno_jump(CYNO_FIELD, destination, 300_000.0), NOON + seconds(1));
    assert!(jump.iter().any(|out| matches!(out, Out::Jumping { command: 26, .. })), "{jump:?}");
    assert!(scene.pilots[&SESSION].flight.is_none());
    assert_eq!(scene.pilots[&SESSION].ship.velocity, Vec3::ZERO);
}

#[test]
fn a_cyno_jump_takes_its_share_of_the_capacitor_when_the_drive_spools() {
    let mut scene = scene_by_a_gate();
    let destination = other_scene().solar_system_id();
    let capacity = scene.pilots[&SESSION].modules.capacitor.as_ref().unwrap().capacity();
    scene.pilots.get_mut(&SESSION).unwrap().modules.capacitor =
        Some(crate::modules::Capacitor::filled(capacity, 55.25, 1.0, NOON));
    let told = scene.command(SESSION, cyno_jump(CYNO_FIELD, destination, 300_000.0), NOON);
    assert!(told.iter().any(|o| matches!(o, Out::Jumping { .. })), "the spool starts: {told:?}");
    let left = scene.pilots[&SESSION].modules.capacitor.as_ref().unwrap().charge_at(NOON);
    assert!((left - capacity * (1.0 - JUMP_CAPACITOR)).abs() < 1e-6, "{left} GJ left of {capacity}");
}

#[test]
fn a_cyno_jump_is_refused_when_the_capacitor_cannot_pay_and_takes_nothing() {
    let mut scene = scene_by_a_gate();
    let destination = other_scene().solar_system_id();
    let capacity = scene.pilots[&SESSION].modules.capacitor.as_ref().unwrap().capacity();
    scene.pilots.get_mut(&SESSION).unwrap().modules.capacitor =
        Some(crate::modules::Capacitor::filled(capacity, 55.25, 0.9, NOON));
    let refused = scene.command(SESSION, cyno_jump(CYNO_FIELD, destination, 300_000.0), NOON);
    let [Out::JumpCapacitorRefused { need, got, .. }] = refused.as_slice() else {
        panic!("{refused:?}");
    };
    assert!((*need - capacity * JUMP_CAPACITOR).abs() < 1e-6);
    assert!((*got - capacity * 0.9).abs() < 1e-6);
    assert!(scene.due_jumps(NOON + seconds(400)).0.is_empty(), "a refused jump leaves nothing pending");
    let left = scene.pilots[&SESSION].modules.capacitor.as_ref().unwrap().charge_at(NOON);
    assert!((left - capacity * 0.9).abs() < 1e-6, "the charge is untouched: {left}");
}

#[test]
fn a_cyno_jump_is_refused_while_disrupted_or_to_the_system_the_ship_is_in() {
    let mut scene = scene_by_a_gate();
    let here = scene.solar_system_id();
    let refused_here = scene.command(SESSION, cyno_jump(CYNO_FIELD, here, 300_000.0), NOON);
    assert!(
        matches!(refused_here.as_slice(), [Out::Refused { command: 26, reason: "WRONG_SOLAR_SYSTEM", .. }]),
        "{refused_here:?}"
    );

    scene.pilots.get_mut(&SESSION).unwrap().disrupted_until = NOON + seconds(60);
    let destination = other_scene().solar_system_id();
    let disrupted = scene.command(SESSION, cyno_jump(CYNO_FIELD, destination, 300_000.0), NOON + seconds(1));
    assert!(
        matches!(disrupted.as_slice(), [Out::Refused { command: 26, reason: "JUMP_DISRUPTED", .. }]),
        "{disrupted:?}"
    );
    assert!(scene.due_jumps(NOON + seconds(400)).0.is_empty(), "a refused jump leaves nothing pending");
}

#[test]
fn a_ship_whose_field_is_no_longer_lit_at_its_destination_comes_back_to_where_it_was() {
    let mut scene = scene_by_a_gate();
    let destination = other_scene().solar_system_id();
    scene.command(SESSION, cyno_jump(CYNO_FIELD, destination, 300_000.0), NOON);
    let traveller = scene.due_jumps(NOON + seconds(301)).0.pop().expect("the ship leaves");
    let mut there = other_scene();
    let back = there.arrive(traveller, NOON + seconds(302)).expect_err("no field is lit there");
    let restored = scene.restore(*back, NOON + seconds(302));
    assert!(
        scene.ship(SESSION, NOON + seconds(302)).is_some(),
        "the ship is back in the system it left: {restored:?}"
    );
    assert!(there.ship(SESSION, NOON + seconds(302)).is_none());
}

/// The reason of the one refusal an answer holds, whatever command it refuses.
fn refused_by(out: &[Out]) -> &'static str {
    match out {
        [Out::Refused { reason, .. }] => reason,
        other => panic!("{other:?}"),
    }
}

fn open_bridge(field: i64, destination: i32, lifetime_ms: f64, immobile_ms: f64) -> Command {
    Command::OpenBridge {
        field_id: field,
        destination_system: destination,
        lifetime_ms,
        immobile_ms,
        range_meters: 2_500.0,
        capacitor: 0.0,
    }
}

fn bridge_jump(bridge_ship: i64, field: i64, destination: i32) -> Command {
    Command::BridgeJump { bridge_ship_id: bridge_ship, field_id: field, destination_system: destination }
}

/// A warp disruption source (an interdiction probe) of 16 km at `at`: the bubble a ship in it cannot jump out of.
fn interdiction_at(scene: &mut Scene, at: Vec3, now: i64) {
    let probe = crate::deployable::Deployable {
        id: 9_000_001,
        spec: crate::deployable::Spec {
            charge_type_id: 0,
            group_id: 0,
            name: "Interdiction Probe".to_string(),
            radius: 0.0,
        },
        role: crate::deployable::Role::WarpSource { range: 16_000.0 },
        position: at,
        ends_at: now + seconds(3600),
        launcher: 0,
        ship_id: 0,
        owner_id: 0,
        corporation_id: 0,
        alliance_id: 0,
        module_id: 0,
        module_type: 0,
        watchers: std::collections::BTreeSet::new(),
        slim_fields: std::collections::BTreeMap::new(),
    };
    scene.deployables.insert(probe.id, probe);
}

#[test]
fn alignment_checks_probe_expiry_at_each_tick_of_a_delayed_poll() {
    for (lifetime, cancelled) in [(2, false), (3, true)] {
        let mut scene = scene();
        let ship = &mut scene.pilots.get_mut(&SESSION).unwrap().ship;
        ship.position = Vec3::ZERO;
        ship.velocity = Vec3::ZERO;
        let destination = Vec3::new(1.0e9, 0.0, 0.0);
        scene.command(SESSION, Command::WarpToPoint { destination, range: 0.0 }, NOON);
        // At 339.25 m/s with tau = 4.6735 s, the ship crosses 70 m between ticks one and two.
        interdiction_at(&mut scene, Vec3::new(16_070.0, 0.0, 0.0), NOON);
        scene.deployables.get_mut(&9_000_001).unwrap().ends_at = NOON + seconds(lifetime);
        let out = scene.poll(NOON + seconds(4));
        assert_eq!(out.contains(&Out::WarpExited { session: SESSION }), cancelled);
        assert_eq!(scene.pilots[&SESSION].flight.is_none(), cancelled);
    }
}

#[test]
fn a_titan_bridge_opens_where_the_ship_is_and_holds_the_ship_for_its_minute() {
    let mut scene = scene_by_a_gate();
    let destination = other_scene().solar_system_id();
    let told = scene.command(SESSION, open_bridge(CYNO_FIELD, destination, 60_000.0, 60_000.0), NOON);
    assert!(told.iter().any(|o| matches!(o, Out::Accepted { command: 30, .. })), "{told:?}");
    assert!(
        scene
            .deployables
            .values()
            .any(|d| matches!(d.role, crate::deployable::Role::JumpBridge { .. })
                && d.ship_id == spec().ship_id),
        "the bridge is in space"
    );
    assert_eq!(refused_by(&scene.command(SESSION, jump(NEAR_GATE, 0), NOON + seconds(30))), "IMMOBILE");
    scene.advance_deployables(NOON + seconds(61));
    assert!(
        scene.deployables.values().all(|d| !matches!(d.role, crate::deployable::Role::JumpBridge { .. })),
        "the bridge ends with its minute"
    );
}

#[test]
fn a_fleet_ship_in_range_passes_through_the_bridge_and_leaves_at_once_for_the_field() {
    let mut scene = scene_by_a_gate();
    let passenger = add_other_ship(&mut scene);
    let destination = other_scene().solar_system_id();
    scene.command(SESSION, open_bridge(CYNO_FIELD, destination, 60_000.0, 60_000.0), NOON);
    let told =
        scene.command(passenger, bridge_jump(spec().ship_id, CYNO_FIELD, destination), NOON + seconds(1));
    assert!(
        told.iter().any(
            |o| matches!(o, Out::Jumping { destination_system, .. } if *destination_system == destination)
        ),
        "{told:?}"
    );
    let (travellers, _) = scene.due_jumps(NOON + seconds(2));
    let traveller =
        travellers.into_iter().find(|t| t.session == passenger).expect("the passenger leaves at once");
    assert_eq!((traveller.to_system, traveller.to_field), (destination, Some(CYNO_FIELD)));
}

#[test]
fn a_fleet_bridge_jump_stops_and_replaces_a_warp_in_progress() {
    let mut scene = scene_by_a_gate();
    let passenger = add_other_ship(&mut scene);
    let destination = other_scene().solar_system_id();
    scene.command(SESSION, open_bridge(CYNO_FIELD, destination, 60_000.0, 60_000.0), NOON);
    let origin = scene.ship(passenger, NOON).unwrap().position;
    let warp = scene.command(
        passenger,
        Command::WarpToPoint {
            destination: Vec3::new(origin.x + 1_000_000.0, origin.y, origin.z),
            range: 0.0,
        },
        NOON + seconds(1),
    );
    assert!(matches!(warp.last(), Some(Out::Accepted { command: 21, .. })), "{warp:?}");
    assert!(scene.pilots[&passenger].flight.as_ref().unwrap().is_in_warp_mode());

    let jump =
        scene.command(passenger, bridge_jump(spec().ship_id, CYNO_FIELD, destination), NOON + seconds(1));
    assert!(jump.iter().any(|out| matches!(out, Out::Jumping { .. })), "{jump:?}");
    assert!(scene.pilots[&passenger].flight.is_none());
}

#[test]
fn a_passenger_beyond_2500_metres_or_inside_a_bubble_or_after_the_bridge_is_gone_is_refused() {
    let mut scene = scene_by_a_gate();
    let passenger = add_other_ship(&mut scene);
    let destination = other_scene().solar_system_id();
    scene.command(SESSION, open_bridge(CYNO_FIELD, destination, 60_000.0, 60_000.0), NOON);
    scene.pilots.get_mut(&passenger).unwrap().ship.position = Vec3::new(10_000.0, 0.0, 0.0);
    assert_eq!(
        refused_by(&scene.command(
            passenger,
            bridge_jump(spec().ship_id, CYNO_FIELD, destination),
            NOON + seconds(1)
        )),
        "OUT_OF_BRIDGE_RANGE"
    );
    scene.pilots.get_mut(&passenger).unwrap().ship.position = scene.pilots[&SESSION].ship.position;
    let here = scene.pilots[&passenger].ship.position;
    interdiction_at(&mut scene, here, NOON);
    assert_eq!(
        refused_by(&scene.command(
            passenger,
            bridge_jump(spec().ship_id, CYNO_FIELD, destination),
            NOON + seconds(1)
        )),
        "WARP_DISRUPTED_BY_BUBBLE"
    );
    scene.deployables.remove(&9_000_001);
    assert_eq!(
        refused_by(&scene.command(
            passenger,
            bridge_jump(spec().ship_id, CYNO_FIELD + 1, destination),
            NOON + seconds(1)
        )),
        "BRIDGE_NOT_FOUND"
    );
    scene.deployables.clear();
    scene.command(SESSION, open_bridge(CYNO_FIELD, destination, 20_000.0, 0.0), NOON + seconds(2));
    scene.advance_deployables(NOON + seconds(30));
    assert_eq!(
        refused_by(&scene.command(
            passenger,
            bridge_jump(spec().ship_id, CYNO_FIELD, destination),
            NOON + seconds(30)
        )),
        "BRIDGE_NOT_FOUND"
    );
}

#[test]
fn a_cynosural_jump_is_refused_inside_a_warp_bubble() {
    let mut scene = scene_by_a_gate();
    let destination = other_scene().solar_system_id();
    let here = scene.pilots[&SESSION].ship.position;
    interdiction_at(&mut scene, here, NOON);
    assert_eq!(
        refused_by(&scene.command(SESSION, cyno_jump(CYNO_FIELD, destination, 300_000.0), NOON)),
        "WARP_DISRUPTED_BY_BUBBLE"
    );
}

/// A conduit jump of the ships `passengers` (ship ids) to the field `field_id`, with the conduit's 10 km.
fn conduit_jump(field_id: i64, destination_system: i32, passengers: &[i64]) -> Command {
    let mut ships = [0_i64; crate::scene::MAX_CONDUIT_PASSENGERS];
    ships[..passengers.len()].copy_from_slice(passengers);
    Command::ConduitJump {
        field_id,
        destination_system,
        range_meters: 10_000.0,
        capacitor: 0.0,
        passenger_count: passengers.len() as u8,
        passengers: ships,
    }
}

#[test]
fn a_conduit_jump_checks_and_spends_only_the_anchors_capacitor() {
    let mut scene = scene_by_a_gate();
    let passenger = add_other_ship(&mut scene);
    let destination = other_scene().solar_system_id();
    let mut order = conduit_jump(CYNO_FIELD, destination, &[spec().ship_id + 1]);
    let Command::ConduitJump { capacitor, .. } = &mut order else { unreachable!() };
    *capacitor = 0.5;
    scene.pilots.get_mut(&SESSION).unwrap().modules.capacitor =
        Some(crate::modules::Capacitor::filled(100.0, 100.0, 0.25, NOON));
    scene.pilots.get_mut(&passenger).unwrap().modules.capacitor =
        Some(crate::modules::Capacitor::filled(100.0, 100.0, 0.25, NOON));

    let refused = scene.command(SESSION, order, NOON);
    assert!(
        matches!(refused.as_slice(), [Out::JumpCapacitorRefused { command: 32, need, got, .. }]
        if (*need - 50.0).abs() < 1e-6 && (*got - 25.0).abs() < 1e-6),
        "{refused:?}"
    );
    assert!(scene.pilots[&SESSION].jump.is_none() && scene.pilots[&passenger].jump.is_none());

    scene.pilots.get_mut(&SESSION).unwrap().modules.capacitor =
        Some(crate::modules::Capacitor::filled(100.0, 100.0, 0.75, NOON));
    let accepted = scene.command(SESSION, order, NOON);
    assert_eq!(accepted.iter().filter(|out| matches!(out, Out::Jumping { command: 32, .. })).count(), 2);
    for pilot in [SESSION, passenger] {
        let charge = scene.pilots[&pilot].modules.capacitor.as_ref().unwrap().charge_at(NOON);
        assert!((charge - 25.0).abs() < 1e-6);
    }
}

#[test]
fn a_conduit_jump_takes_the_fleet_ships_in_its_range_with_it_at_once() {
    let mut scene = scene_by_a_gate();
    let passenger = add_other_ship(&mut scene);
    let passenger_ship = spec().ship_id + 1;
    let contender = SESSION + 2;
    let mut other = spec();
    other.ship_id += 2;
    other.character_id += 2;
    other.owner_id += 2;
    other.modules[0].item_id += 2;
    scene.undock(contender, other, STATION, NOON).unwrap();
    let destination = other_scene().solar_system_id();
    // Keep all three clear of the gate and of each other during collision settlement.
    scene.pilots.get_mut(&SESSION).unwrap().ship.position = Vec3::ZERO;
    scene.pilots.get_mut(&contender).unwrap().ship.position = Vec3::new(5_000.0, 0.0, 0.0);
    let radii = scene.pilots[&SESSION].ship.spec.radius + scene.pilots[&passenger].ship.spec.radius;
    scene.pilots.get_mut(&passenger).unwrap().ship.position = Vec3::new(radii + 10_000.0, 0.0, 0.0);
    let told = scene.command(SESSION, conduit_jump(CYNO_FIELD, destination, &[passenger_ship]), NOON);
    assert!(
        told.iter().any(|o| matches!(o, Out::Jumping { session, command: 32, .. } if *session == SESSION)),
        "{told:?}"
    );
    assert!(
        told.iter().any(|o| matches!(o, Out::Jumping { session, command: 32, .. } if *session == passenger)),
        "{told:?}"
    );
    assert_eq!(
        refused_by(&scene.command(contender, conduit_jump(CYNO_FIELD, destination, &[passenger_ship]), NOON)),
        "STARGATE_JUMP_IN_PROGRESS"
    );
    let (travellers, _) = scene.due_jumps(NOON + seconds(1));
    let sessions: Vec<SessionId> = travellers.iter().map(|t| t.session).collect();
    assert_eq!(sessions.len(), 2);
    assert!(sessions.contains(&SESSION) && sessions.contains(&passenger), "both leave at once: {sessions:?}");
    assert!(travellers.iter().all(|t| t.to_field == Some(CYNO_FIELD) && t.to_system == destination));
}

#[test]
fn a_conduit_jump_is_refused_while_an_industrial_core_is_running() {
    let mut scene = scene_by_a_gate();
    let passenger = add_other_ship(&mut scene);
    let passenger_ship = spec().ship_id + 1;
    let destination = other_scene().solar_system_id();
    let mut core = crate::modules::tests::afterburner();
    core.rules.provides_industrial_core = true;
    let started = scene.activate(passenger, core, NOON);
    assert!(started.iter().any(|out| matches!(out, Out::Accepted { .. })));

    let command = conduit_jump(CYNO_FIELD, destination, &[passenger_ship]);
    assert_eq!(refused_by(&scene.command(SESSION, command, NOON)), "ACTIVE_INDUSTRIAL_CORE");
    let command = conduit_jump(CYNO_FIELD, destination, &[]);
    assert_eq!(refused_by(&scene.command(passenger, command, NOON)), "ACTIVE_INDUSTRIAL_CORE");
    assert!(scene.due_jumps(NOON + seconds(1)).0.is_empty());
}

#[test]
fn a_conduit_jump_is_refused_for_a_passenger_beyond_its_range_or_not_in_space() {
    let mut scene = scene_by_a_gate();
    let passenger = add_other_ship(&mut scene);
    let destination = other_scene().solar_system_id();
    scene.pilots.get_mut(&SESSION).unwrap().ship.position = Vec3::ZERO;
    let radii = scene.pilots[&SESSION].ship.spec.radius + scene.pilots[&passenger].ship.spec.radius;
    scene.pilots.get_mut(&passenger).unwrap().ship.position = Vec3::new(radii + 10_001.0, 0.0, 0.0);
    assert_eq!(
        refused_by(&scene.command(
            SESSION,
            conduit_jump(CYNO_FIELD, destination, &[spec().ship_id + 1]),
            NOON
        )),
        "OUT_OF_CONDUIT_RANGE"
    );
    assert_eq!(
        refused_by(&scene.command(SESSION, conduit_jump(CYNO_FIELD, destination, &[424_242]), NOON)),
        "PASSENGER_NOT_IN_SPACE"
    );
    assert!(scene.due_jumps(NOON + seconds(400)).0.is_empty(), "a refused conduit jump takes nobody");
}

#[test]
fn a_bridge_takes_only_the_ships_within_the_range_it_was_opened_with() {
    let mut scene = scene_by_a_gate();
    let passenger = add_other_ship(&mut scene);
    let destination = other_scene().solar_system_id();
    let bridger_at = Vec3::new(50_000.0, 50_000.0, 50_000.0);
    scene.command(SESSION, open_bridge(CYNO_FIELD, destination, 60_000.0, 0.0), NOON);
    // Move the bridge after opening. Only the gap between the current hulls is in range.
    scene.pilots.get_mut(&SESSION).unwrap().ship.position = bridger_at;
    scene.pilots.get_mut(&passenger).unwrap().ship.position =
        Vec3::new(bridger_at.x + 2_501.0, bridger_at.y, bridger_at.z);
    let told = scene.command(passenger, bridge_jump(spec().ship_id, CYNO_FIELD, destination), NOON);
    assert!(told.iter().any(|o| matches!(o, Out::Jumping { .. })), "{told:?}");
}

#[test]
fn a_bridge_range_is_refused_beyond_it_and_a_restarted_scene_has_no_bridge() {
    let mut scene = scene_by_a_gate();
    let passenger = add_other_ship(&mut scene);
    let destination = other_scene().solar_system_id();
    let bridger_at = scene.pilots[&SESSION].ship.position;
    // a bridge of 100 metres, opened with the range as the host gives it
    let open = Command::OpenBridge {
        field_id: CYNO_FIELD,
        destination_system: destination,
        lifetime_ms: 60_000.0,
        immobile_ms: 0.0,
        range_meters: 100.0,
        capacitor: 0.0,
    };
    scene.command(SESSION, open, NOON);
    scene.pilots.get_mut(&passenger).unwrap().ship.position =
        Vec3::new(bridger_at.x + 500.0, bridger_at.y, bridger_at.z);
    assert_eq!(
        refused_by(&scene.command(
            passenger,
            bridge_jump(spec().ship_id, CYNO_FIELD, destination),
            NOON + seconds(1)
        )),
        "OUT_OF_BRIDGE_RANGE"
    );
    // a restart: the simulation starts with no bridge, so the passage is refused
    let mut restarted = scene_by_a_gate();
    let back = add_other_ship(&mut restarted);
    assert_eq!(
        refused_by(&restarted.command(
            back,
            bridge_jump(spec().ship_id, CYNO_FIELD, destination),
            NOON + seconds(2)
        )),
        "BRIDGE_NOT_FOUND"
    );
}

const STRUCTURE: i64 = 1_040_000_000_001;
const SECOND: i64 = 10_000_000;

pub(crate) fn structure_placement(scene: &Scene, at: i64) -> crate::link::StructurePlacement {
    crate::link::StructurePlacement {
        structure_id: STRUCTURE,
        solar_system_id: scene.solar_system_id(),
        name: "Astrahus".to_string(),
        type_id: 35_832,
        group_id: 1_657,
        position: [10_000.0, 0.0, 0.0],
        radius: 60_000.0,
        owner_id: 98_000_001,
        corporation_id: 98_000_001,
        alliance_id: 0,
        planet_id: 0,
        modules: Vec::new(),
        closest_moon_id: 0,
        jump_bridge_destination: 0,
        yaw: 0.0,
        condition: None,
        checkpoint: None,
        vitals: crate::health::Vitals {
            shield_capacity: 1_000.0,
            armor_hp: 500.0,
            structure_hp: 300.0,
            ..Default::default()
        },
        shield_recharge_ms: 1.0e15,
        limits: crate::health::StructureLimits {
            per_second: [5.0e6, 5.0e3, 5.0e3],
            repair_pause: [500.0, 500.0, 500.0],
        },
        status: crate::world::StructureStatus {
            state: 110,
            upkeep_state: 3,
            timer: Some((at, at + 3_600 * 10_000_000, None)),
            unanchoring: None,
            repairing: None,
            deployment: None,
        },
    }
}

fn fields_in_state(out: &[Out]) -> Option<&[(Value, Value)]> {
    for out in out {
        let Out::Notify { name: "DoDestinyUpdate", args, .. } = out else { continue };
        let Some(Value::List(actions)) = args.first() else { continue };
        for action in actions {
            let Value::Tuple(pair) = action else { continue };
            let Some(Value::Tuple(inner)) = pair.get(1) else { continue };
            if inner.first() != Some(&crate::wire::word("SetState")) {
                continue;
            }
            let Some(Value::Tuple(arguments)) = inner.get(1) else { continue };
            let Some(Value::Object { args: state, .. }) = arguments.first() else { continue };
            let Value::Dict(fields) = state.as_ref() else { continue };
            return Some(fields);
        }
    }
    None
}

fn ego_in_state(out: &[Out]) -> Option<Value> {
    let key = crate::wire::word("ego");
    fields_in_state(out)?.iter().find(|(field, _)| field == &key).map(|(_, value)| value.clone())
}

fn structure_damage_in_state(out: &[Out], structure_id: i64) -> Option<Value> {
    let damage_key = crate::wire::word("damageState");
    let structure_key = crate::wire::id(structure_id);
    let (_, damage) = fields_in_state(out)?.iter().find(|(key, _)| key == &damage_key)?;
    let Value::Dict(entries) = damage else { return None };
    entries.iter().find(|(key, _)| key == &structure_key).map(|(_, value)| value.clone())
}

fn state_contains_slim_id(out: &[Out], item_id: i64) -> bool {
    let Some(fields) = fields_in_state(out) else { return false };
    let slims_key = crate::wire::word("slims");
    let Some((_, Value::List(slims))) = fields.iter().find(|(key, _)| key == &slims_key) else {
        return false;
    };
    let item_key = crate::wire::word("itemID");
    let item_value = crate::wire::id(item_id);
    slims.iter().any(|slim| {
        let Value::Object { args, .. } = slim else { return false };
        let Value::Dict(entries) = args.as_ref() else { return false };
        entries.iter().any(|(key, value)| key == &item_key && value == &item_value)
    })
}

#[test]
fn a_structure_put_in_space_is_a_body_with_its_slim_item_and_is_in_the_bind_of_a_pilot_who_comes_later() {
    let mut scene = scene();
    let placement = structure_placement(&scene, NOON);
    let placed = scene.place_structure(placement.clone(), NOON);
    assert!(placed.is_empty(), "no pilot is bound yet: nobody has it in view");
    assert!(scene.structure_index(STRUCTURE).is_some(), "the structure is a body of the system");

    let bound = scene.bind(SESSION, NOON);
    assert!(
        format!("{bound:?}").contains(&STRUCTURE.to_string()),
        "the structure is in the state a pilot is given when it binds"
    );
    let body = scene.system.bodies[scene.structure_index(STRUCTURE).unwrap()].clone();
    let entries = crate::slim::body_entries(&scene.system, &body);
    let category = entries.iter().find(|(k, _)| *k == "categoryID").map(|(_, v)| v.clone());
    assert_eq!(category, Some(crate::wire::int(65)), "a structure is category 65");
    let state = entries.iter().find(|(k, _)| *k == "state").map(|(_, v)| v.clone());
    assert_eq!(state, Some(crate::wire::int(110)), "the state is the host's");
    assert!(
        scene.place_structure(placement, NOON).is_empty(),
        "a structure already in space is not put in twice"
    );
}

#[test]
fn a_structure_owner_update_changes_the_canonical_slim_item_and_notifies_observers_once() {
    use crate::link::SlimValue;

    for (type_id, group_id, planet_id) in [(2_233, 1_025, 40_486_618), (32_458, 1_012, 0)] {
        let mut scene = scene();
        let placement = crate::link::StructurePlacement {
            planet_id,
            group_id,
            type_id,
            ..structure_placement(&scene, NOON)
        };
        scene.place_structure(placement, NOON);
        scene.bind(SESSION, NOON);
        let observer_session = SESSION + 1;
        let mut observer = spec();
        observer.ship_id += 100;
        observer.character_id += 100;
        observer.owner_id = observer.character_id;
        observer.modules.clear();
        scene.enter_in_space(observer_session, observer, [0.0, 0.0, 0.0], [1.0, 0.0, 0.0], NOON).unwrap();
        scene.bind(observer_session, NOON);

        let owner = 98_000_002;
        let alliance = 99_000_001;
        let ownership =
            SlimValue::Tuple(vec![SlimValue::Int(owner), SlimValue::Int(owner), SlimValue::Int(alliance)]);
        let changes =
            scene.set_structure_slim_field(STRUCTURE, "ownerID".into(), ownership.clone(), NOON + SECOND);
        for viewer in [SESSION, observer_session] {
            assert_eq!(
                changes
                    .iter()
                    .filter(|update| matches!(update, Out::Notify { session, name: "DoDestinyUpdate", .. }
                        if *session == viewer))
                    .flat_map(actions_of)
                    .filter(|(name, _)| name == "OnSlimItemChange")
                    .count(),
                1,
            );
        }
        let body = &scene.system.bodies[scene.structure_index(STRUCTURE).unwrap()];
        assert_eq!(body.owner_id, owner);
        assert!(matches!(&body.detail, Detail::Structure { corporation_id, alliance_id, slim_fields, .. }
            if *corporation_id == owner && *alliance_id == alliance && !slim_fields.contains_key("ownerID")));
        let fields = crate::slim::body_entries(&scene.system, body);
        assert!(fields.iter().any(|(key, value)| *key == "ownerID" && *value == crate::wire::id(owner)));
        assert!(
            scene
                .set_structure_slim_field(STRUCTURE, "ownerID".into(), ownership, NOON + 2 * SECOND)
                .is_empty()
        );
    }
}

#[test]
fn a_hub_self_destruct_deadline_is_broadcast_and_can_be_cleared() {
    use crate::link::SlimValue;

    let mut scene = scene();
    let placement = crate::link::StructurePlacement {
        type_id: 32_458,
        group_id: 1_012,
        ..structure_placement(&scene, NOON)
    };
    scene.place_structure(placement, NOON);
    scene.bind(SESSION, NOON);
    let observer_session = SESSION + 1;
    let mut observer = spec();
    observer.ship_id += 100;
    observer.character_id += 100;
    observer.owner_id = observer.character_id;
    observer.modules.clear();
    scene.enter_in_space(observer_session, observer, [0.0, 0.0, 0.0], [1.0, 0.0, 0.0], NOON).unwrap();
    scene.bind(observer_session, NOON);

    let due_filetime = 133_000_012_000_000_000;
    for (value, expected) in
        [(SlimValue::Int(due_filetime), crate::wire::id(due_filetime)), (SlimValue::None, Value::None)]
    {
        let previous_system = Arc::clone(&scene.system);
        let Detail::Structure { slim_fields, .. } = &previous_system.body(STRUCTURE).unwrap().detail else {
            unreachable!()
        };
        let previous_value = slim_fields.get("selfDestructTime").cloned();
        let changes = scene.set_structure_slim_field(
            STRUCTURE,
            "selfDestructTime".into(),
            value.clone(),
            NOON + SECOND,
        );
        for viewer in [SESSION, observer_session] {
            assert_eq!(
                changes
                    .iter()
                    .filter(|update| matches!(update, Out::Notify { session, name: "DoDestinyUpdate", .. }
                        if *session == viewer))
                    .flat_map(actions_of)
                    .filter(|(name, _)| name == "OnSlimItemChange")
                    .count(),
                1,
            );
        }
        let body = scene.structure_body(STRUCTURE).unwrap();
        assert!(
            crate::slim::body_entries(&scene.system, body)
                .iter()
                .any(|(key, value)| *key == "selfDestructTime" && *value == expected)
        );
        let Detail::Structure { slim_fields, .. } = &previous_system.body(STRUCTURE).unwrap().detail else {
            unreachable!()
        };
        assert_eq!(slim_fields.get("selfDestructTime"), previous_value.as_ref());
        assert!(
            scene
                .set_structure_slim_field(STRUCTURE, "selfDestructTime".into(), value, NOON + 2 * SECOND)
                .is_empty()
        );
    }
}

#[test]
fn a_customs_office_is_an_orbital_of_its_planet_with_the_planet_and_level_in_its_slim_item() {
    let mut scene = scene();
    let placement = crate::link::StructurePlacement {
        planet_id: 40_486_618,
        group_id: 1_025,
        type_id: 2_233,
        ..structure_placement(&scene, NOON)
    };
    scene.place_structure(placement, NOON);
    let body = scene.system.bodies[scene.structure_index(STRUCTURE).unwrap()].clone();
    assert_eq!(body.category_id, 46, "a customs office is an orbital (categoryOrbital)");
    let entries = crate::slim::body_entries(&scene.system, &body);
    let field = |key: &str| entries.iter().find(|(k, _)| *k == key).map(|(_, v)| v.clone());
    assert_eq!(field("planetID"), Some(crate::wire::id(40_486_618)));
    assert_eq!(field("level"), Some(crate::wire::int(1)));
    assert_eq!(field("groupID"), Some(crate::wire::int(1_025)));
}

#[test]
fn player_customs_office_stops_overkill_until_reinforcement_ends() {
    use crate::health::Layer;
    let mut scene = scene();
    let mut placement = structure_placement(&scene, NOON);
    placement.group_id = 1_025;
    placement.type_id = 2_233;
    placement.planet_id = 40_486_618;
    scene.place_structure(placement.clone(), NOON);

    let hits = scene.damage_structure_from(STRUCTURE, [5_000.0, 0.0, 0.0, 0.0], NOON, 7).0;
    assert!(matches!(hits[..], [Out::StructureDamaged { depleted: Some(Layer::Shield), .. }]));
    let health = scene.structure_health[&STRUCTURE].state_at(NOON);
    assert_eq!((health.shield, health.armor, health.structure), (0.25, 1.0, 1.0));
    let body = &scene.system.bodies[scene.structure_index(STRUCTURE).unwrap()];
    assert!(matches!(&body.detail, Detail::Structure { status, .. } if status.state == 12));
    assert!(scene.damage_structure(STRUCTURE, [5_000.0, 0.0, 0.0, 0.0], NOON + SECOND).is_empty());

    let mut restored = self::scene();
    placement.status.state = 12;
    restored.place_structure(placement, NOON);
    assert_eq!(restored.structure_health[&STRUCTURE].state_at(NOON).shield, 0.25);
    assert!(restored.damage_structure(STRUCTURE, [5_000.0, 0.0, 0.0, 0.0], NOON + SECOND).is_empty());
    restored.set_structure_state(
        STRUCTURE,
        crate::world::StructureStatus { state: 11, ..Default::default() },
        NOON + 2 * SECOND,
    );
    let hits = restored.damage_structure_from(STRUCTURE, [5_000.0, 0.0, 0.0, 0.0], NOON + 3 * SECOND, 7).0;
    assert!(matches!(hits[..], [Out::StructureDamaged { depleted: Some(Layer::Structure), .. }]));
}

#[test]
fn npc_customs_office_does_not_enter_reinforcement() {
    use crate::health::Layer;
    let mut scene = scene();
    let mut placement = structure_placement(&scene, NOON);
    placement.group_id = 1_025;
    placement.type_id = 2_233;
    placement.planet_id = 40_486_618;
    placement.owner_id = 1_000_125;
    scene.place_structure(placement, NOON);
    let hits = scene.damage_structure(STRUCTURE, [10.0, 0.0, 0.0, 0.0], NOON);
    assert!(matches!(
        hits[..],
        [Out::StructureDamaged { depleted: None, attack: Some(ref attack), .. }]
            if attack.shield < 1.0 && attack.armor == 1.0 && attack.hull == 1.0
    ));
    let hits = scene.damage_structure(STRUCTURE, [5_000.0, 0.0, 0.0, 0.0], NOON + SECOND);
    assert!(matches!(
        hits[..],
        [Out::StructureDamaged { depleted: Some(Layer::Structure), attack: Some(_), .. }]
    ));
}

fn reinforced_once_placement(scene: &Scene, group_id: i32, type_id: i32) -> crate::link::StructurePlacement {
    let mut placement = structure_placement(scene, NOON);
    placement.group_id = group_id;
    placement.type_id = type_id;
    placement.planet_id = 40_486_618;
    placement.status = crate::world::StructureStatus { state: 210, ..Default::default() };
    placement.limits.per_second = [5.0e6; 3];
    placement
}

fn structure_field(scene: &Scene, name: &str) -> Option<Value> {
    let body = &scene.system.bodies[scene.structure_index(STRUCTURE).unwrap()];
    crate::slim::body_entries(&scene.system, body).into_iter().find(|(key, _)| *key == name).map(|(_, v)| v)
}

#[test]
fn structure_yaw_turns_the_model_and_the_keepstar_door_ships_leave_through() {
    // the client's `large01` door of a Keepstar is at the back of the model: (22900, -3900, -27277), facing -z
    for (yaw, x, z, facing, degrees) in [
        (0.0_f64, 22_900.0, -27_277.0, [0.0, -1.0], 0),
        (std::f64::consts::FRAC_PI_2, -27_277.0, -22_900.0, [-1.0, 0.0], 90),
        (std::f64::consts::PI, -22_900.0, 27_277.0, [0.0, 1.0], 180),
    ] {
        let mut scene = scene();
        let mut keepstar = structure_placement(&scene, NOON);
        keepstar.type_id = 35_834;
        keepstar.yaw = yaw;
        scene.place_structure(keepstar, NOON);
        let body = &scene.system.bodies[scene.structure_index(STRUCTURE).unwrap()];
        assert_eq!(
            structure_field(&scene, "dunRotation"),
            Some(crate::wire::tuple([crate::wire::int(degrees), crate::wire::int(0), crate::wire::int(0),]))
        );
        let (at, direction) = super::docking::undock_place(body, 27);
        let near = |a: f64, b: f64| (a - b).abs() < 1.0;
        assert!(near(at.x - body.position.x, x) && near(at.z - body.position.z, z), "{at:?}");
        assert!(near(at.y - body.position.y, -3_900.0), "{at:?}");
        assert!(direction.x * facing[0] + direction.z * facing[1] > 0.999, "{direction:?}");
    }
}

#[test]
fn silo_reports_shield_crossing_and_only_takes_damage_in_the_window() {
    use crate::link::SlimValue;
    let mut scene = scene();
    let mut placement = reinforced_once_placement(&scene, 4_736, 81_933);
    // SDE type 81933 has no damage limits. OrbitalWorld sends zero for missing attributes.
    placement.limits.per_second = [0.0; 3];
    placement.status.state = 0;
    let parent = placement.planet_id;
    scene.place_structure(placement, NOON);
    assert_eq!(structure_field(&scene, "parentID"), Some(crate::wire::id(parent)));
    assert_eq!(
        structure_field(&scene, "component_skyhookReagentSilo_skyhookID"),
        Some(crate::wire::id(parent))
    );
    assert_eq!(
        structure_field(&scene, "component_linkWithShip"),
        Some(crate::wire::tuple([Value::None, crate::wire::int(1), Value::None, Value::None]))
    );
    let hit = |scene: &mut Scene| scene.damage_structure_from(STRUCTURE, [5_000.0, 0.0, 0.0, 0.0], NOON, 7).0;
    assert!(hit(&mut scene).is_empty());
    let open = crate::world::StructureStatus { state: 210, ..Default::default() };
    scene.set_structure_state(STRUCTURE, open, NOON);
    scene.set_structure_slim_field(STRUCTURE, "shieldCharge".into(), SlimValue::Real(0.09), NOON);
    assert!(scene.structure_health[&STRUCTURE].state_at(NOON).shield <= 0.1);
    assert!(matches!(
        hit(&mut scene)[..],
        [Out::StructureDamaged { depleted: Some(crate::health::Layer::Shield), .. }]
    ));
    let left = scene.structure_health[&STRUCTURE].state_at(NOON);
    assert_eq!((left.shield, left.armor, left.structure), (0.0, 1.0, 1.0));
    assert!(hit(&mut scene).is_empty());
}

#[test]
fn a_second_skyhook_hit_is_checkpointed_before_poll_and_restored_in_each_vulnerable_layer() {
    for (state, expected) in [(210, (0.85, 1.0, 1.0)), (212, (0.0, 0.7, 1.0)), (214, (0.0, 0.0, 0.5))] {
        let mut original = scene();
        let mut placement = reinforced_once_placement(&original, 4_736, 81_080);
        placement.status.state = state;
        original.place_structure(placement.clone(), NOON);
        let at = NOON + SECOND;
        original.damage_structure_from(STRUCTURE, [100.0, 0.0, 0.0, 0.0], at, 7);
        let (out, _) = original.damage_structure_from(STRUCTURE, [50.0, 0.0, 0.0, 0.0], at, 7);
        let [Out::StructureDamaged { checkpoint: Some(checkpoint), attack: None, depleted: None, .. }] =
            out.as_slice()
        else {
            panic!("the ordinary hit must carry a checkpoint in its own batch: {out:?}");
        };
        let damaged = original.structure_health[&STRUCTURE].state_at(at);
        assert!((damaged.shield - expected.0).abs() < 0.000001);
        assert!((damaged.armor - expected.1).abs() < 0.000001);
        assert!((damaged.structure - expected.2).abs() < 0.000001);
        let mut restored = scene();
        drop(original);
        placement.checkpoint = Some(*checkpoint);
        restored.place_structure(placement, at);
        let after = restored.structure_health[&STRUCTURE].state_at(at);
        assert_eq!(
            (after.shield, after.armor, after.structure),
            (damaged.shield, damaged.armor, damaged.structure)
        );
    }
}

#[test]
fn a_skyhook_is_reinforced_when_its_shield_is_empty_and_can_be_shot_afterwards() {
    let mut scene = scene();
    let placement = reinforced_once_placement(&scene, 4_736, 81_080);
    scene.place_structure(placement, NOON);
    assert_eq!(structure_field(&scene, "categoryID"), Some(crate::wire::int(46)));
    assert_eq!(structure_field(&scene, "skyhook_state"), Some(crate::wire::int(210)));

    let told = scene.damage_structure(STRUCTURE, [5_000.0, 0.0, 0.0, 0.0], NOON);
    assert!(
        matches!(told[..], [Out::StructureDamaged { depleted: Some(crate::health::Layer::Shield), .. }]),
        "{told:?}"
    );
    let left = scene.structure_health[&STRUCTURE].state_at(NOON);
    assert_eq!((left.shield, left.armor, left.structure), (0.0, 1.0, 1.0), "the armor took nothing");
    assert!(scene.damage_structure(STRUCTURE, [5_000.0, 0.0, 0.0, 0.0], NOON + SECOND).is_empty());

    let timer = Some((NOON, NOON + 10 * SECOND, None));
    let reinforced = crate::world::StructureStatus { state: 211, timer, ..Default::default() };
    scene.bind(SESSION, NOON + SECOND);
    scene.set_structure_state(STRUCTURE, reinforced, NOON + SECOND);
    assert!(structure_field(&scene, "skyhook_timer").is_some());

    let open = crate::world::StructureStatus { state: 212, ..Default::default() };
    scene.set_structure_state(STRUCTURE, open, NOON + 11 * SECOND);
    assert!(structure_field(&scene, "skyhook_timer").is_none());
    let told = scene.damage_structure(STRUCTURE, [500_000.0, 0.0, 0.0, 0.0], NOON + 12 * SECOND);
    assert!(
        told.iter().any(|out| matches!(
            out,
            Out::StructureDamaged { depleted: Some(crate::health::Layer::Structure), .. }
        )),
        "{told:?}"
    );
}

#[test]
fn a_mercenary_den_is_a_deployable_with_its_component_fields_and_reports_its_shield_once_a_second() {
    use crate::link::SlimValue;
    let mut scene = scene();
    let mut placement = reinforced_once_placement(&scene, 4_810, 85_230);
    placement.limits.per_second = [0.0; 3]; // SDE type 85230 omits attributes 2034-2036.
    scene.place_structure(placement, NOON);
    assert_eq!(structure_field(&scene, "categoryID"), Some(crate::wire::int(22)));
    assert_eq!(structure_field(&scene, "state"), None, "a den has no structure state");

    scene.bind(SESSION, NOON);
    let active = SlimValue::Tuple(vec![SlimValue::Bool(true), SlimValue::None]);
    let told = scene.set_structure_slim_field(STRUCTURE, "component_activate".into(), active.clone(), NOON);
    assert_eq!(action_names(&told[0]), ["OnSlimItemChange"]);
    assert!(structure_field(&scene, "component_activate").is_some());
    assert!(scene.set_structure_slim_field(STRUCTURE, "component_activate".into(), active, NOON).is_empty());

    let hit = |scene: &mut Scene, at| scene.damage_structure_from(STRUCTURE, [100.0, 0.0, 0.0, 0.0], at, 7).0;
    let told = hit(&mut scene, NOON);
    let [Out::StructureDamaged { depleted: None, attack: Some(attack), .. }] = &told[..] else {
        panic!("{told:?}")
    };
    assert!((attack.shield - 0.9).abs() < 1e-3 && attack.aggressor_id == 7);
    assert!(hit(&mut scene, NOON + SECOND / 2).is_empty(), "a second has one report");
    assert_eq!(hit(&mut scene, NOON + SECOND).len(), 1);
}

#[test]
fn a_pilot_who_comes_in_gets_structures_placed_while_it_was_away_in_set_state() {
    let baseline = scene().bind(SESSION, NOON);
    let mut scene = scene();
    let placement = structure_placement(&scene, NOON);
    scene.place_structure(placement, NOON);
    let bound = scene.bind(SESSION, NOON);
    assert!(state_contains_slim_id(&baseline, STATION), "the baseline state carries its station slim");
    assert!(state_contains_slim_id(&bound, STRUCTURE), "the bound state carries the added structure slim");
}

#[test]
fn ansiblex_slim_identifies_the_next_system_on_placement_and_refresh() {
    let mut scene = scene();
    scene.bind(SESSION, NOON);
    let mut gate = structure_placement(&scene, NOON);
    gate.type_id = 35_841;
    gate.group_id = 1_408;
    gate.jump_bridge_destination = 30_100_034;
    let placed = scene.place_structure(gate.clone(), NOON);
    assert_eq!(action_names(&placed[0]), ["AddBalls2"]);
    let initial = format!("{:?}", placed[0]);
    assert!(initial.contains("targetSolarsystemID") && initial.contains("30100034"), "{initial}");

    assert!(scene.place_structure(gate.clone(), NOON + SECOND).is_empty());
    gate.jump_bridge_destination = 30_100_035;
    let changed = scene.place_structure(gate.clone(), NOON + 2 * SECOND);
    assert_eq!(action_names(&changed[0]), ["OnSlimItemChange"]);
    let relinked = format!("{:?}", changed[0]);
    assert!(relinked.contains("targetSolarsystemID") && relinked.contains("30100035"), "{relinked}");

    gate.jump_bridge_destination = 0;
    let changed = scene.place_structure(gate, NOON + 3 * SECOND);
    assert_eq!(action_names(&changed[0]), ["OnSlimItemChange"]);
    let unlinked = format!("{:?}", changed[0]);
    assert!(unlinked.contains("targetSolarsystemID"), "{unlinked}");
    let index = scene.structure_index(STRUCTURE).unwrap();
    assert!(
        crate::slim::body_entries(&scene.system, &scene.system.bodies[index])
            .contains(&("targetSolarsystemID", eve_marshal::Value::None))
    );
}

#[test]
fn structure_repair_restores_disabled_layers_only_on_completion() {
    let mut scene = scene();
    let mut placement = structure_placement(&scene, NOON);
    placement.status.state = 102;
    let mut status = placement.status.clone();
    scene.place_structure(placement, NOON);
    let initial = scene.structure_health[&STRUCTURE].state_at(NOON);
    assert_eq!((initial.shield, initial.armor, initial.structure), (0.0, 0.0, 1.0));
    status.state = 110;
    scene.set_structure_state(STRUCTURE, status.clone(), NOON);
    assert_eq!(scene.structure_health[&STRUCTURE].state_at(NOON).shield, 1.0);
    scene.damage_structure(STRUCTURE, [150.0, 0.0, 0.0, 0.0], NOON);
    status.repairing = Some(true);
    scene.set_structure_state(STRUCTURE, status.clone(), NOON);
    assert!(scene.structure_health[&STRUCTURE].state_at(NOON).shield < 1.0);
    status.timer = None;
    status.repairing = None;
    scene.set_structure_state(STRUCTURE, status, NOON);
    assert_eq!(scene.structure_health[&STRUCTURE].state_at(NOON).shield, 1.0);
}

#[test]
fn a_structure_placed_while_a_pilot_is_in_the_system_is_added_to_its_view_and_its_state_change_and_removal_are_told()
 {
    let mut scene = scene();
    scene.bind(SESSION, NOON);
    let placement = structure_placement(&scene, NOON);
    let placed = scene.place_structure(placement.clone(), NOON);
    assert_eq!(placed.len(), 1, "the bound pilot is told of the structure");
    assert_eq!(action_names(&placed[0]), ["AddBalls2"]);
    let added = format!("{:?}", placed[0]);
    assert!(added.contains("Astrahus") && added.contains(&STRUCTURE.to_string()), "{added}");

    let mut renamed = placement.clone();
    renamed.name = "Renamed Astrahus".to_string();
    let changed = scene.place_structure(renamed.clone(), NOON + SECOND);
    assert_eq!(changed.len(), 1);
    assert_eq!(action_names(&changed[0]), ["OnSlimItemChange"]);
    assert!(format!("{:?}", changed[0]).contains("Renamed Astrahus"));
    assert!(scene.place_structure(renamed, NOON + SECOND).is_empty());

    // a state the host already has is not told again
    assert!(scene.set_structure_state(STRUCTURE, placement.status.clone(), NOON + SECOND).is_empty());
    let previous_system = Arc::clone(&scene.system);
    let mut paused = placement.status.clone();
    paused.timer = Some((NOON, NOON + 3_600 * SECOND, Some(NOON + 60 * SECOND)));
    paused.repairing = Some(true);
    paused.unanchoring = Some(NOON + 7 * 86_400 * SECOND);
    let changed = scene.set_structure_state(STRUCTURE, paused.clone(), NOON + 2 * SECOND);
    assert_eq!(changed.len(), 1);
    assert_eq!(action_names(&changed[0]), ["OnSlimItemChange"]);
    let idx = scene.structure_index(STRUCTURE).unwrap();
    assert!(
        matches!(&scene.system.bodies[idx].detail, Detail::Structure { status, .. } if **status == paused),
        "the scene now has the state the host gave"
    );
    assert!(
        matches!(&previous_system.body(STRUCTURE).unwrap().detail, Detail::Structure { status, .. }
            if **status == placement.status),
        "copy-on-write preserves the previous snapshot's independent boxed status"
    );
    assert!(
        scene.set_structure_state(STRUCTURE + 1, paused.clone(), NOON).is_empty(),
        "a structure that is not in space is left alone"
    );

    assert_eq!(structure_field(&scene, "unanchoring"), paused.unanchoring.map(crate::wire::filetime));
    let mut cancelled = paused;
    cancelled.unanchoring = None;
    let changed = scene.set_structure_state(STRUCTURE, cancelled, NOON + 3 * SECOND);
    assert_eq!(action_names(&changed[0]), ["OnSlimItemChange"]);
    assert!(matches!(structure_field(&scene, "unanchoring"), Some(Value::None)));

    let removed = scene.remove_structure(STRUCTURE, NOON + 4 * SECOND);
    assert_eq!(removed.len(), 1);
    assert_eq!(action_names(&removed[0]), ["RemoveBalls"]);
    assert!(scene.structure_index(STRUCTURE).is_none(), "the body is gone");
    assert!(
        scene.remove_structure(STRUCTURE, NOON + 3 * SECOND).is_empty(),
        "a structure already gone is left alone"
    );
}

#[test]
fn refinery_module_updates_reuse_storage_and_preserve_previous_snapshot() {
    use crate::link::{StructureModule, StructurePlacement};
    const FIRST: i64 = 1_040_000_000_010;
    const SECOND_MODULE: i64 = 1_040_000_000_011;
    const MOON: i64 = 40_000_004;
    let first = StructureModule { item_id: FIRST, type_id: 45_009, flag_id: 164 };
    let second = StructureModule { item_id: SECOND_MODULE, type_id: 45_010, flag_id: 165 };
    let mut scene = scene();
    scene.bind(SESSION, NOON);
    let fitted = vec![first.clone()];
    assert_eq!(fitted.capacity(), fitted.len());
    let fitted_ptr = fitted.as_ptr();
    scene.place_structure(
        StructurePlacement {
            name: "Athanor".to_string(),
            type_id: 35_835,
            group_id: 1_406,
            modules: fitted,
            closest_moon_id: MOON,
            ..structure_placement(&scene, NOON)
        },
        NOON,
    );

    let previous = Arc::clone(&scene.system);
    let Detail::Structure { modules: previous_modules, closest_moon_id: previous_moon, .. } =
        &previous.body(STRUCTURE).unwrap().detail
    else {
        unreachable!()
    };
    let previous_ptr = previous_modules.as_ptr();
    assert_eq!(previous_ptr, fitted_ptr, "placement retains the decoder allocation");
    assert_eq!(format!("{previous_modules:?}"), format!("{:?}", vec![first.clone()]));
    let mut incoming = Vec::with_capacity(2);
    incoming.extend([second.clone(), first.clone()]);
    assert_eq!(incoming.capacity(), incoming.len());
    let incoming_ptr = incoming.as_ptr();
    let changed = scene.set_structure_moon_mining_state(STRUCTURE, MOON + 1, incoming, NOON + SECOND);
    assert_eq!(changed.len(), 1);
    assert_eq!(action_names(&changed[0]), ["OnSlimItemChange"]);
    assert_eq!(previous_modules.as_ref(), std::slice::from_ref(&first));
    assert_eq!(*previous_moon, MOON);
    assert_eq!(structure_field(&scene, "closestMoonID"), Some(crate::wire::id(MOON + 1)));
    let expected_modules = crate::wire::list([
        crate::wire::tuple([crate::wire::id(SECOND_MODULE), crate::wire::int(45_010), crate::wire::int(165)]),
        crate::wire::tuple([crate::wire::id(FIRST), crate::wire::int(45_009), crate::wire::int(164)]),
    ]);
    assert_eq!(structure_field(&scene, "modules"), Some(expected_modules.clone()));
    let actions = full_actions_of(&changed[0]);
    let [(name, args)] = actions.as_slice() else { panic!("{actions:?}") };
    assert_eq!(name, "OnSlimItemChange");
    let [structure, Value::Object { args, .. }] = args.as_slice() else { panic!("{args:?}") };
    assert_eq!(*structure, crate::wire::id(STRUCTURE));
    let Value::Dict(fields) = &**args else { panic!("{args:?}") };
    assert!(fields.contains(&(crate::wire::word("modules"), expected_modules)));
    assert!(fields.contains(&(crate::wire::word("closestMoonID"), crate::wire::id(MOON + 1))));

    let Detail::Structure { modules: current_modules, .. } = &scene.system.body(STRUCTURE).unwrap().detail
    else {
        unreachable!()
    };
    let current_ptr = current_modules.as_ptr();
    assert_ne!(current_ptr, previous_ptr, "COW must own independent module storage");
    assert_eq!(current_ptr, incoming_ptr, "an exact-capacity Vec must retain its buffer");
    drop(previous);
    assert_eq!(Arc::strong_count(&scene.system), 1);
    assert!(
        scene
            .set_structure_moon_mining_state(
                STRUCTURE,
                MOON + 1,
                vec![second, first.clone()],
                NOON + 2 * SECOND,
            )
            .is_empty()
    );
    let Detail::Structure { modules: current_modules, .. } = &scene.system.body(STRUCTURE).unwrap().detail
    else {
        unreachable!()
    };
    assert_eq!(current_modules.as_ptr(), current_ptr, "no-op must not replace the module buffer");

    let incoming = vec![first];
    assert_eq!(incoming.capacity(), incoming.len());
    let incoming_ptr = incoming.as_ptr();
    let changed = scene.set_structure_moon_mining_state(STRUCTURE, MOON, incoming, NOON + 3 * SECOND);
    assert_eq!(changed.len(), 1);
    assert_eq!(action_names(&changed[0]), ["OnSlimItemChange"]);
    let Detail::Structure { modules: current_modules, .. } = &scene.system.body(STRUCTURE).unwrap().detail
    else {
        unreachable!()
    };
    assert_eq!(current_modules.as_ptr(), incoming_ptr, "a unique update retains the incoming buffer");

    let changed = scene.set_structure_moon_mining_state(STRUCTURE, 0, Vec::new(), NOON + 4 * SECOND);
    assert_eq!(changed.len(), 1);
    assert_eq!(action_names(&changed[0]), ["OnSlimItemChange"]);
    let Detail::Structure { modules: current_modules, closest_moon_id, .. } =
        &scene.system.body(STRUCTURE).unwrap().detail
    else {
        unreachable!()
    };
    assert!(current_modules.is_empty());
    assert_eq!(std::mem::size_of_val(current_modules.as_ref()), 0);
    assert_eq!(*closest_moon_id, 0);
    assert_eq!(structure_field(&scene, "modules"), Some(crate::wire::list([])));
}

#[test]
fn moon_chunk_ball_targets_the_refinery_module_and_replays_each_drill_phase() {
    use crate::link::{MoonChunkPlacement, StructureModule};

    const DRILL: i64 = 1_040_000_000_002;
    const CHUNK: i64 = 1_040_000_000_003;
    const MOON: i64 = 40_000_004;
    let mut scene = scene();
    scene.bind(SESSION, NOON);

    let module = StructureModule { item_id: DRILL, type_id: 45_009, flag_id: 164 };
    let placement = crate::link::StructurePlacement {
        name: "Athanor".to_string(),
        type_id: 35_835,
        group_id: 1_406,
        modules: vec![module.clone()],
        closest_moon_id: MOON,
        ..structure_placement(&scene, NOON)
    };
    scene.place_structure(placement, NOON);
    let structure = scene.system.bodies[scene.structure_index(STRUCTURE).unwrap()].clone();
    let fields = crate::slim::body_entries(&scene.system, &structure);
    assert_eq!(
        fields.iter().find(|(name, _)| *name == "modules").map(|(_, value)| value.clone()),
        Some(crate::wire::list([crate::wire::tuple([
            crate::wire::id(DRILL),
            crate::wire::int(45_009),
            crate::wire::int(164),
        ])]))
    );
    assert_eq!(
        fields.iter().find(|(name, _)| *name == "closestMoonID").map(|(_, value)| value.clone()),
        Some(crate::wire::id(MOON))
    );

    let chunk = MoonChunkPlacement {
        chunk_id: CHUNK,
        solar_system_id: scene.solar_system_id(),
        name: "Moon chunk".to_string(),
        type_id: 46_030,
        group_id: 1_940,
        category_id: 25,
        owner_id: 1,
        graphic_id: 12_345,
        position: [100.0, 200.0, 300.0],
        direction: [0.0, 0.0, 1.0],
        radius: 10_000.0,
        source_structure_id: STRUCTURE,
        module_id: DRILL,
        module_type_id: 45_009,
        moon_id: MOON,
        phase: "tractor_phase".to_string(),
        phase_started_filetime: NOON,
    };
    let added = scene.upsert_moon_chunk(chunk.clone(), NOON + SECOND);
    assert_eq!(added.len(), 1);
    assert_eq!(action_names(&added[0]), ["AddBalls2", "OnSpecialFX"]);
    let Out::Notify { args, .. } = &added[0] else {
        panic!("moon chunk update must be a destiny notification")
    };
    let Value::List(actions) = &args[0] else { panic!("destiny notification actions must be a list") };
    let Value::Tuple(fx_action) = &actions[1] else { panic!("effect action must be a tuple") };
    let Value::Tuple(fx_call) = &fx_action[1] else { panic!("effect call must be a tuple") };
    assert_eq!(fx_call[0], crate::wire::word("OnSpecialFX"));
    let Value::Tuple(fx_args) = &fx_call[1] else { panic!("OnSpecialFX arguments must be a tuple") };
    assert_eq!(fx_args.len(), 14);
    assert_eq!(fx_args[0], crate::wire::id(STRUCTURE));
    assert_eq!(fx_args[1], crate::wire::id(DRILL));
    assert_eq!(fx_args[2], crate::wire::int(45_009));
    assert_eq!(fx_args[3], crate::wire::id(CHUNK));
    assert_eq!(fx_args[5], crate::wire::text("effects.MultiEffect"));
    let Value::Dict(graphic_info) = &fx_args[13] else { panic!("MultiEffect needs graphicInfo") };
    let graphic_field = |name: &'static str| {
        graphic_info.iter().find(|(key, _)| key == &crate::wire::word(name)).map(|(_, value)| value.clone())
    };
    assert_eq!(graphic_field("sequence"), Some(crate::wire::text("moon_mining")));
    assert_eq!(graphic_field("phase"), Some(crate::wire::text("tractor_phase")));
    assert_eq!(graphic_field("moonID"), Some(crate::wire::id(MOON)));
    assert_eq!(graphic_field("effectStarted"), Some(crate::wire::filetime(NOON)));
    assert_eq!(
        graphic_field("triggers"),
        Some(crate::wire::list(["moduleID", "moonID", "shipID", "targetID"].map(crate::wire::text)))
    );

    assert!(
        scene.upsert_moon_chunk(chunk.clone(), NOON + 2 * SECOND).is_empty(),
        "replaying a committed phase is idempotent"
    );
    let mut stasis = chunk.clone();
    stasis.position = [400.0, 500.0, 600.0];
    stasis.phase = "stasis_phase".to_string();
    stasis.phase_started_filetime = NOON + 5 * SECOND;
    let moved = scene.upsert_moon_chunk(stasis.clone(), NOON + 3 * SECOND);
    assert_eq!(action_names(&moved[0]), ["SetBallPosition", "OnSpecialFX"]);
    let mut fracture = stasis.clone();
    fracture.phase = "fracture_phase".to_string();
    fracture.phase_started_filetime = NOON + 6 * SECOND;
    let fired = scene.upsert_moon_chunk(fracture, NOON + 4 * SECOND);
    assert_eq!(action_names(&fired[0]), ["OnSpecialFX"]);

    let mut newcomer = spec();
    newcomer.ship_id += 100;
    newcomer.character_id += 100;
    newcomer.owner_id += 100;
    scene
        .enter_in_space(SESSION + 1, newcomer, [20_000.0, 0.0, 0.0], [1.0, 0.0, 0.0], NOON + 5 * SECOND)
        .unwrap();
    let bound = scene.bind(SESSION + 1, NOON + 6 * SECOND);
    assert!(
        bound.iter().any(|out| action_names(out).contains(&"OnSpecialFX".to_string())),
        "a pilot binding after restart gets the active chunk effect"
    );

    let removed = scene.remove_moon_chunk(CHUNK, 3, NOON + 7 * SECOND);
    assert_eq!(removed.iter().map(Out::session).collect::<Vec<_>>(), [SESSION, SESSION + 1]);
    assert_eq!(action_names(&removed[0]), ["TerminalPlayDestructionEffect", "RemoveBalls"]);
    let [Out::Notify { args: first, .. }, Out::Notify { args: second, .. }] = removed.as_slice() else {
        panic!("expected both moon chunk removal notifications")
    };
    assert_eq!(first, second);
    assert_eq!(first.clone().into_bytes(), second.clone().into_bytes());
    assert!(scene.system.bodies.iter().all(|body| body.id != CHUNK));
    assert!(
        scene.remove_moon_chunk(CHUNK, 3, NOON + 8 * SECOND).is_empty(),
        "duplicate removal does not replay the explosion"
    );
    let mut invalid = chunk;
    invalid.phase = "unrecognized_phase".to_string();
    assert!(
        scene.upsert_moon_chunk(invalid, NOON + 9 * SECOND).is_empty(),
        "an unknown moon-mining phase is refused"
    );
}

#[test]
fn a_moon_chunk_without_a_drill_is_placed_and_never_plays_a_drill_effect() {
    use crate::link::MoonChunkPlacement;

    const CHUNK: i64 = 1_040_000_000_103;
    const MOON: i64 = 40_000_004;
    let mut scene = scene();
    scene.bind(SESSION, NOON);
    scene.place_structure(
        crate::link::StructurePlacement {
            name: "Athanor".to_string(),
            type_id: 35_835,
            group_id: 1_406,
            modules: vec![],
            closest_moon_id: MOON,
            ..structure_placement(&scene, NOON)
        },
        NOON,
    );

    let chunk = MoonChunkPlacement {
        chunk_id: CHUNK,
        solar_system_id: scene.solar_system_id(),
        name: "Moon chunk".to_string(),
        type_id: 46_030,
        group_id: 1_940,
        category_id: 25,
        owner_id: 1,
        graphic_id: 12_345,
        position: [100.0, 200.0, 300.0],
        direction: [0.0, 0.0, 1.0],
        radius: 10_000.0,
        source_structure_id: STRUCTURE,
        module_id: 0,
        module_type_id: 0,
        moon_id: MOON,
        phase: "tractor_phase".to_string(),
        phase_started_filetime: NOON,
    };

    let added = scene.upsert_moon_chunk(chunk.clone(), NOON + SECOND);
    assert_eq!(action_names(&added[0]), ["AddBalls2"]);
    assert!(scene.system.bodies.iter().any(|body| body.id == CHUNK));

    let mut stasis = chunk;
    stasis.phase = "stasis_phase".to_string();
    stasis.phase_started_filetime = NOON + 3 * SECOND;
    let updated = scene.upsert_moon_chunk(stasis, NOON + 4 * SECOND);
    assert!(updated.iter().all(|out| !action_names(out).contains(&"OnSpecialFX".to_string())));
}

#[test]
fn upwell_reinforcement_rejects_damage_after_restore_and_vulnerability_allows_it() {
    for state in [111, 113] {
        let mut sim = scene();
        let mut placement = structure_placement(&sim, NOON);
        placement.status.state = state;
        sim.place_structure(placement.clone(), NOON);
        let initial = sim.structure_health[&STRUCTURE].state_at(NOON);
        for at in [NOON, NOON + SECOND] {
            let (events, applied) = sim.damage_structure_from(STRUCTURE, [100.0, 0.0, 0.0, 0.0], at, 7);
            assert!(events.is_empty());
            assert!(applied.is_none());
            let condition = sim.structure_health[&STRUCTURE].state_at(at);
            assert_eq!(condition.shield, initial.shield);
            assert_eq!(condition.armor, initial.armor);
            assert_eq!(condition.structure, initial.structure);
        }
        let mut restored = scene();
        restored.place_structure(placement, NOON + 2 * SECOND);
        let (_, applied) =
            restored.damage_structure_from(STRUCTURE, [100.0, 0.0, 0.0, 0.0], NOON + 2 * SECOND, 7);
        assert!(applied.is_none());
        restored.set_structure_state(
            STRUCTURE,
            crate::world::StructureStatus {
                state: if state == 111 { 112 } else { 114 },
                ..Default::default()
            },
            NOON + 3 * SECOND,
        );
        let (_, applied) =
            restored.damage_structure_from(STRUCTURE, [100.0, 0.0, 0.0, 0.0], NOON + 3 * SECOND, 7);
        assert!(applied.is_some_and(|amount| amount > 0.0));
    }
}

#[test]
fn structure_restart_keeps_damage_and_only_the_current_seconds_cap() {
    let mut live = scene();
    let mut placement = structure_placement(&live, NOON);
    placement.limits = crate::health::StructureLimits {
        per_second: [400.0, 200.0, 100.0],
        repair_pause: [300.0, 150.0, 80.0],
    };
    live.place_structure(placement.clone(), NOON);
    let first = live.damage_structure(STRUCTURE, [100.0, 0.0, 0.0, 0.0], NOON);
    let second = live.damage_structure(STRUCTURE, [50.0, 0.0, 0.0, 0.0], NOON);
    let [Out::StructureDamaged { checkpoint: Some(initial), .. }] = first.as_slice() else {
        panic!("expected a checkpoint with the first hit: {first:?}");
    };
    let [Out::StructureDamaged { checkpoint: Some(saved), .. }] = second.as_slice() else {
        panic!("expected a checkpoint with the second hit: {second:?}");
    };
    assert_eq!(initial.taken, [100.0, 0.0, 0.0]);
    assert_eq!(saved.taken, [150.0, 0.0, 0.0]);
    drop(live);
    placement.checkpoint = Some(*saved);
    let message = crate::link::Message::PlaceStructure(Box::new(placement));
    let frame = message.encode();
    let crate::link::Message::PlaceStructure(restored) = crate::link::Message::decode(&frame[4..]).unwrap()
    else {
        panic!("missing placement");
    };
    for (delay, left) in [(0, 0.6), (SECOND, 0.45)] {
        let mut fresh = scene();
        fresh.place_structure(*restored.clone(), NOON + delay);
        assert_eq!(fresh.structure_health[&STRUCTURE].state_at(NOON + delay).shield, 0.85);
        fresh.damage_structure(STRUCTURE, [500.0, 0.0, 0.0, 0.0], NOON + delay);
        assert_eq!(fresh.structure_health[&STRUCTURE].state_at(NOON + delay).shield, left);
    }
}

#[test]
fn a_hit_on_a_structure_is_cut_to_its_layers_limit_each_second_and_an_emptied_shield_is_told_to_the_host_once()
 {
    let mut scene = scene();
    scene.bind(SESSION, NOON);
    let mut placement = structure_placement(&scene, NOON);
    placement.vitals = crate::health::Vitals {
        shield_capacity: 1_000.0,
        armor_hp: 500.0,
        structure_hp: 300.0,
        ..Default::default()
    };
    placement.limits = crate::health::StructureLimits {
        per_second: [400.0, 200.0, 100.0],
        repair_pause: [300.0, 150.0, 80.0],
    };
    scene.place_structure(placement, NOON);
    let shield = |scene: &Scene, at: i64| scene.structure_health[&STRUCTURE].state_at(at).shield;

    let told = scene.damage_structure(STRUCTURE, [1_000.0, 0.0, 0.0, 0.0], NOON);
    assert!(
        told.iter().any(|o| matches!(o, Out::StructureDamaged { structure_id, over_threshold: true, depleted: None, attack: None, .. } if *structure_id == STRUCTURE)),
        "a shield that took 400 in a second is above its pause: {told:?}"
    );
    assert_eq!(shield(&scene, NOON), 0.6, "a hit of 1000 takes the shield's 400 of this second");
    scene.damage_structure(STRUCTURE, [1_000.0, 0.0, 0.0, 0.0], NOON);
    assert_eq!(shield(&scene, NOON), 0.6, "the second hit in the same second takes nothing from the shield");

    // the shield empties in the second second; a third hit finds it recharged a little and empties it again, which is told as well
    let mut emptied = 0;
    for second in 1..=2 {
        let at = NOON + second * SECOND;
        emptied += scene
            .damage_structure(STRUCTURE, [400.0, 0.0, 0.0, 0.0], at)
            .iter()
            .filter(|o| {
                matches!(o, Out::StructureDamaged { depleted: Some(crate::health::Layer::Shield), .. })
            })
            .count();
    }
    assert_eq!(emptied, 1, "the shield is told it is empty once");
    assert!(
        scene.damage_structure(STRUCTURE + 1, [1_000.0, 0.0, 0.0, 0.0], NOON).is_empty(),
        "a structure not in space is left alone"
    );
}

#[test]
fn faction_warfare_control_bunker_takes_damage_only_while_the_host_marks_it_vulnerable() {
    let mut scene = scene();
    let mut placement = structure_placement(&scene, NOON);
    placement.group_id = 925;
    placement.type_id = 29_286;
    placement.vitals = crate::health::Vitals {
        shield_capacity: 100.0,
        armor_hp: 100.0,
        structure_hp: 100.0,
        ..Default::default()
    };
    placement.limits = crate::health::StructureLimits { per_second: [1_000.0; 3], repair_pause: [200.0; 3] };
    placement.status.state = 118;
    scene.place_structure(placement, NOON);

    let shield = |scene: &Scene, at: i64| scene.structure_health[&STRUCTURE].state_at(at).shield;
    assert!(scene.damage_structure(STRUCTURE, [100.0, 0.0, 0.0, 0.0], NOON).is_empty());
    assert_eq!(shield(&scene, NOON), 1.0);

    scene.set_structure_state(
        STRUCTURE,
        crate::world::StructureStatus { state: 110, upkeep_state: 1, ..Default::default() },
        NOON + SECOND,
    );
    assert!(matches!(&scene.system.bodies[scene.structure_index(STRUCTURE).unwrap()].detail,
        Detail::Structure { status, .. } if status.state == 110));
    let hit = scene.damage_structure(STRUCTURE, [1_000.0, 0.0, 0.0, 0.0], NOON + SECOND);
    assert!(shield(&scene, NOON + SECOND) < 1.0, "{hit:?}");
    assert!(
        hit.iter().any(|event| matches!(
            event,
            Out::StructureDamaged {
                structure_id: STRUCTURE,
                depleted: Some(crate::health::Layer::Shield),
                ..
            }
        )),
        "{hit:?} shield={}",
        shield(&scene, NOON + SECOND)
    );
    assert_eq!(shield(&scene, NOON + SECOND), 0.0);
}

/// A scene with a structure of `type_id` in the given state, 5 000 km out, and a ship of `group` in its docking range.
fn near_the_structure(type_id: i32, group: i32, state: i32) -> Scene {
    let mut scene = Scene::new(system());
    let mut placement = structure_placement(&scene, NOON);
    placement.position = [5_000_000.0, 0.0, 0.0];
    placement.type_id = type_id;
    placement.status.state = state;
    scene.place_structure(placement, NOON);
    let mut near = spec();
    near.max_velocity = 0.0;
    near.group_id = group;
    scene
        .enter_in_space(
            SESSION,
            near,
            [5_000_000.0 + 60_000.0 + 47.0 + 500.0, 0.0, 0.0],
            [0.0, 0.0, 1.0],
            NOON,
        )
        .unwrap();
    scene
}

#[test]
fn a_structure_in_a_state_that_takes_ships_docks_a_ship_as_a_station_does() {
    for state in [102, 111] {
        let mut scene = near_the_structure(35_832, 27, state);
        let out = scene.command(SESSION, Command::Dock { station_id: STRUCTURE }, NOON);
        assert!(
            matches!(&out[0], Out::Notify { name: "OnDockingAccepted", id_type: "charid", args, .. } if args == &[Value::Long(STRUCTURE)]),
            "state {state}: {out:?}"
        );
        assert_eq!(
            scene.poll(NOON + seconds(4)),
            [Out::Accepted { session: SESSION, command: DOCKING_READY_COMMAND, at: STRUCTURE }]
        );
        assert_eq!(
            scene.command(
                SESSION,
                Command::DockingDecision { station_id: STRUCTURE, allowed: true },
                NOON + seconds(4),
            ),
            [Out::Docked { session: SESSION, station_id: STRUCTURE, condition: Condition::FULL }]
        );
    }
}

#[test]
fn a_structure_in_a_state_that_disables_docking_refuses_the_ship() {
    for state in [0, 1, 2, 113, 114, 115, 116] {
        let mut scene = near_the_structure(35_832, 27, state);
        let out = scene.command(SESSION, Command::Dock { station_id: STRUCTURE }, NOON);
        assert_eq!(
            out,
            [Out::Refused { session: SESSION, command: 4, reason: "STRUCTURE_DISABLED" }],
            "state {state}"
        );
    }
}

#[test]
fn approaching_an_upwell_structure_brings_a_ship_inside_docking_range() {
    let mut scene = near_the_structure(35_832, 27, 111);
    let structure = scene.system().body(STRUCTURE).unwrap().clone();
    let ship = &mut scene.pilots.get_mut(&SESSION).unwrap().ship;
    ship.position.x =
        structure.position.x + structure.radius + ship.spec.radius + STRUCTURE_DOCKING_RANGE + 20.0;
    ship.spec.max_velocity = spec().max_velocity;
    let request = Command::Dock { station_id: STRUCTURE };
    let approach = scene.command(SESSION, request, NOON);
    assert!(approach.iter().any(|event| matches!(event, Out::Approaching { .. })), "{approach:?}");
    let at = NOON + seconds(5);
    let ship = scene.ship(SESSION, at).unwrap();
    assert!(
        super::docking::surface_distance(ship, structure.position, structure.radius)
            < STRUCTURE_DOCKING_RANGE
    );
    let dock = scene.command(SESSION, request, at);
    assert!(
        dock.iter().any(|event| matches!(event, Out::Notify { name: "OnDockingAccepted", .. })),
        "{dock:?}"
    );
}

#[test]
fn a_structure_takes_the_hulls_its_undock_points_allow() {
    // The client's undock_point categories are the authoritative docking-size limit.
    let mut cases = vec![
        (35_832, 27, true),
        (35_832, 547, false),
        (35_832, 30, false),
        (35_833, 547, true),
        (35_833, 30, false),
        (35_834, 30, true),
        (40_340, 30, true),
        (35_827, 485, true),
        (35_827, 659, false),
        (35_836, 883, true),
        (35_836, 547, false),
        (35_836, 5_120, false),
    ];
    for type_id in [47_512, 47_513, 47_514, 47_515, 47_516] {
        cases.extend([(type_id, 547, true), (type_id, 30, false)]);
    }
    for (type_id, group, taken) in cases {
        let mut scene = near_the_structure(type_id, group, 111);
        let out = scene.command(SESSION, Command::Dock { station_id: STRUCTURE }, NOON);
        let refused = matches!(out.first(), Some(Out::Refused { reason: "SHIP_TOO_LARGE", .. }));
        assert_eq!(!refused, taken, "type {type_id}, group {group}: {out:?}");
    }
}

#[test]
fn a_structure_takes_the_hulls_its_docks_are_for_and_no_bigger() {
    // V24.01 SDE type IDs and groups; CCP Upwell docking limits.
    let ships = [
        (23_911, 547, "Thanatos"),
        (19_720, 485, "Revelation"),
        (37_604, 1_538, "Apostle"),
        (20_183, 513, "Providence"),
        (28_352, 883, "Rorqual"),
        (22_852, 659, "Hel"),
        (11_567, 30, "Avatar"),
    ];
    let structures = [
        35_832, 35_825, 35_826, 35_835, 35_836, 35_833, 47_512, 47_513, 47_514, 47_515, 47_516, 35_827,
        35_834, 40_340,
    ];
    for structure_type in structures {
        for (ship_type, group, name) in ships {
            let is_capital = matches!(group, 547 | 485 | 1_538 | 883);
            let is_supercapital = matches!(group, 659 | 30);
            let expected = match structure_type {
                35_836 => !is_supercapital && (!is_capital || group == 883),
                35_833 | 47_512 | 47_513 | 47_514 | 47_515 | 47_516 | 35_827 => !is_supercapital,
                35_834 | 40_340 => true,
                _ => !is_capital && !is_supercapital,
            };
            let mut scene = near_the_structure(structure_type, group, 111);
            let ship = &mut scene.pilots.get_mut(&SESSION).unwrap().ship.spec;
            ship.type_id = ship_type;
            ship.name = name.to_string();
            let out = scene.command(SESSION, Command::Dock { station_id: STRUCTURE }, NOON);
            let refused = matches!(out.first(), Some(Out::Refused { reason: "SHIP_TOO_LARGE", .. }));
            assert_eq!(
                !refused, expected,
                "structure {structure_type}, {name} type {ship_type}, group {group}: {out:?}"
            );
        }
    }
}

#[test]
fn a_thanatos_can_approach_and_dock_at_both_keepstars() {
    for structure_type in [35_834, 40_340] {
        let mut scene = near_the_structure(structure_type, 547, 111);
        let index = scene.structure_index(STRUCTURE).unwrap();
        Arc::make_mut(&mut scene.system).bodies[index].radius = 150_000.0;
        let body = scene.system.body(STRUCTURE).unwrap().clone();
        let ship = &mut scene.pilots.get_mut(&SESSION).unwrap().ship;
        ship.spec.type_id = 23_911;
        ship.spec.name = "Thanatos".to_string();
        ship.spec.radius = 1_134.0;
        ship.spec.max_velocity = 0.0;
        ship.position = Vec3::new(
            body.position.x + body.radius + ship.spec.radius + 10_000.0,
            body.position.y,
            body.position.z,
        );

        let approaching = scene.command(SESSION, Command::Dock { station_id: STRUCTURE }, NOON);
        assert!(
            matches!(approaching.last(), Some(Out::Approaching { command: 4, .. })),
            "structure {structure_type}: {approaching:?}"
        );

        let ship = &mut scene.pilots.get_mut(&SESSION).unwrap().ship;
        ship.position = Vec3::new(
            body.position.x + body.radius + ship.spec.radius + 500.0,
            body.position.y,
            body.position.z,
        );
        ship.course = Course::Stop;
        ship.velocity = Vec3::ZERO;
        let accepted = scene.command(SESSION, Command::Dock { station_id: STRUCTURE }, NOON + SECOND);
        assert!(
            accepted.iter().any(|out| matches!(out, Out::Notify { name: "OnDockingAccepted", .. })),
            "structure {structure_type}: {accepted:?}"
        );
        assert_eq!(
            scene.poll(NOON + SECOND + seconds(4)),
            [Out::Accepted { session: SESSION, command: DOCKING_READY_COMMAND, at: STRUCTURE }]
        );
        assert_eq!(
            scene.command(
                SESSION,
                Command::DockingDecision { station_id: STRUCTURE, allowed: true },
                NOON + SECOND + seconds(4),
            ),
            [Out::Docked { session: SESSION, station_id: STRUCTURE, condition: Condition::FULL }]
        );
    }
}

#[test]
fn docking_leaves_active_drones_and_fighters_with_the_normal_departure_path() {
    let mut scene = near_the_structure(35_834, 27, 111);
    let mut drone = spec();
    drone.ship_id = 9_988_400_001_950;
    drone.character_id = 0;
    drone.type_id = 2_454;
    drone.category_id = 18;
    drone.modules.clear();
    let (drone_session, _) = scene
        .launch_drone(
            SESSION,
            drone,
            DroneFlight {
                weapon: None,
                graphic_id: 1_099,
                orbit_distance: 700.0,
                attack_range: 0.0,
                cruise_fraction: 0.0,
                work: DroneWorkProfile::default(),
                effect: None,
            },
            NOON,
        )
        .unwrap();
    let mut fighter = spec();
    fighter.ship_id = 9_988_400_001_951;
    fighter.type_id = 405;
    fighter.name = "Templar".to_string();
    fighter.modules.clear();
    let (fighter_session, _) = scene.launch_fighter(SESSION, fighter, 1, 0.5, 2, NOON).unwrap();

    let request = scene.command(SESSION, Command::Dock { station_id: STRUCTURE }, NOON);
    assert!(matches!(request.last(), Some(Out::Accepted { session: SESSION, command: 4, .. })));
    let ready = scene.poll(NOON + seconds(4));
    assert!(matches!(ready.as_slice(), [Out::Accepted { command: DOCKING_READY_COMMAND, .. }]));
    let completed = scene.command(
        SESSION,
        Command::DockingDecision { station_id: STRUCTURE, allowed: true },
        NOON + seconds(4),
    );

    assert!(matches!(
        completed.iter().find(|out| matches!(out, Out::Docked { .. })),
        Some(Out::Docked { .. })
    ));
    assert!(!scene.contains(SESSION));
    assert!(scene.contains(drone_session));
    assert!(scene.contains(fighter_session));
    assert_eq!(scene.controller_of_drone(drone_session), Some(0));
    assert_eq!(scene.controller_of_drone(fighter_session), Some(0));
}

#[test]
fn a_ship_undocks_from_a_structure_as_it_does_from_a_station() {
    let mut scene = Scene::new(system());
    let mut placement = structure_placement(&scene, NOON);
    placement.status.state = 1;
    scene.place_structure(placement, NOON);
    scene.undock(SESSION, spec(), STRUCTURE, NOON).expect("a structure is a dock, whatever its state");
    assert!(scene.contains(SESSION));
}

#[test]
fn abyssal_rebind_keeps_observers_tracking_the_ship_until_departure() {
    let mut scene = scene();
    scene.bind(SESSION, NOON);
    let mut other = spec();
    other.ship_id += 1;
    other.character_id += 1;
    other.owner_id += 1;
    scene.undock(8, other, STATION, NOON).unwrap();
    scene.bind(8, NOON);
    scene.poll(NOON + SECOND);
    assert!(scene.pilots[&8].sees.contains(&SESSION));

    scene.rebind_abyssal_session(SESSION, 9, spec().ship_id, NOON + SECOND).unwrap();
    assert!(!scene.pilots[&8].sees.contains(&SESSION));
    assert!(scene.pilots[&8].sees.contains(&9));
    let out = scene.leave(9, Departure::LoggedOff, NOON + SECOND).unwrap();
    let removals = out
        .iter()
        .filter(|out| {
            matches!(out, Out::Notify { session: 8, .. })
                && action_names(out).iter().any(|name| name == "RemoveBalls")
        })
        .count();
    assert_eq!(removals, 1);
}

#[test]
fn probe_removal_reaches_pilot_and_structure_observer() {
    let mut scene = scene();
    scene.bind(SESSION, NOON);
    let mut placement = structure_placement(&scene, NOON);
    let ship_position = scene.pilots[&SESSION].ship.position;
    placement.position = [ship_position.x, ship_position.y, ship_position.z];
    let position = placement.position;
    let structure_id = placement.structure_id;
    scene.place_structure(placement, NOON);
    scene.control_structure(8, scene.solar_system_id(), structure_id, spec().character_id + 1, true, 1, NOON);
    scene.bind(8, NOON);
    let probe_id = 990_000_000_001;
    scene.place_probe(
        crate::link::ProbePlacement {
            flight: None,
            probe_id,
            solar_system_id: scene.solar_system_id(),
            name: "Core Scanner Probe I".into(),
            type_id: 30_013,
            group_id: 479,
            position,
            radius: 40.0,
            owner_id: spec().owner_id,
            corporation_id: 0,
            alliance_id: 0,
            ship_id: spec().ship_id,
        },
        NOON,
    );
    scene.reconcile_deployables(NOON);
    scene.deployables.get_mut(&probe_id).unwrap().watchers.insert(999);
    let out = scene.remove_probe(probe_id, NOON + SECOND);
    for session in [SESSION, 8] {
        assert_eq!(
            out.iter()
                .filter(|out| {
                    matches!(out, Out::Notify { session: recipient, .. } if *recipient == session)
                        && action_names(out).iter().any(|name| name == "RemoveBalls")
                })
                .count(),
            1
        );
    }
    let messages = crate::sim::Sim::messages(out);
    let [
        crate::link::Message::Notify { session_id: SESSION, args: first, .. },
        crate::link::Message::Notify { session_id: 8, args: second, .. },
    ] = messages.as_slice()
    else {
        panic!("{messages:?}")
    };
    assert_eq!(first, second);
    assert_eq!(first.as_ptr(), second.as_ptr(), "encode the probe removal once");
    assert!(scene.remove_probe(probe_id, NOON + SECOND).is_empty());
}

#[test]
fn removed_structure_does_not_keep_an_empty_scene_alive() {
    let mut scene = Scene::new(system());
    let placement = structure_placement(&scene, NOON);
    scene.place_structure(placement, NOON);
    scene.control_structure(SESSION, scene.solar_system_id(), STRUCTURE, spec().character_id, true, 1, NOON);
    assert!(scene.control_lease_generations.contains_key(&STRUCTURE));
    scene.remove_structure(STRUCTURE, NOON + SECOND);
    assert_eq!(scene.control_lease_generations.get(&STRUCTURE), Some(&1));
    assert!(scene.is_empty());
    let placement = structure_placement(&scene, NOON);
    scene.place_structure(placement, NOON + SECOND);
    assert_eq!(
        refused_by(&scene.control_structure(
            8,
            scene.solar_system_id(),
            STRUCTURE,
            spec().character_id,
            true,
            1,
            NOON + SECOND
        )),
        "CONTROL_STRUCTURE_GENERATION_STALE"
    );
    assert!(
        scene
            .control_structure(
                8,
                scene.solar_system_id(),
                STRUCTURE,
                spec().character_id,
                true,
                2,
                NOON + SECOND
            )
            .iter()
            .any(|out| matches!(out, Out::Accepted { session: 8, .. }))
    );
}

#[test]
fn a_docked_controller_observes_the_real_structure_and_is_released_when_it_is_removed() {
    let mut scene = Scene::new(system());
    let placement = structure_placement(&scene, NOON);
    scene.place_structure(placement.clone(), NOON);

    assert_eq!(
        refused_by(&scene.control_structure(
            SESSION,
            scene.solar_system_id(),
            STRUCTURE + 1,
            spec().character_id,
            true,
            1,
            NOON
        )),
        "STRUCTURE_NOT_FOUND"
    );
    let attached = scene.control_structure(
        SESSION,
        scene.solar_system_id(),
        STRUCTURE,
        spec().character_id,
        true,
        1,
        NOON,
    );
    assert!(attached.iter().any(|out| matches!(out,
        Out::Accepted { session, command: crate::link::COMMAND_STRUCTURE_CONTROL, .. } if *session == SESSION)));
    assert!(!scene.pilots.contains_key(&SESSION), "a docked observer needs no flying pilot");

    let bound = scene.bind(SESSION, NOON);
    assert_eq!(ego_in_state(&bound), Some(crate::wire::id(STRUCTURE)));
    for out in &bound {
        if let Out::Notify { name: "DoDestinyUpdate", args, .. } = out {
            assert!(matches!(&args[..], [Value::List(actions), Value::Bool(_)] if !actions.is_empty()));
        }
    }
    assert_eq!(
        structure_damage_in_state(&bound, STRUCTURE),
        Some(crate::payload::damage_state(&scene.structure_health[&STRUCTURE].state_at(NOON), NOON)),
        "the observer reads damage from the scene's existing structure health owner"
    );
    assert_eq!(scene.system.bodies.iter().filter(|body| body.id == STRUCTURE).count(), 1);
    assert!(!scene.ships_in_view(SESSION).iter().any(|ship| ship.spec.ship_id == STRUCTURE));
    assert!(scene.controlled_structures[&SESSION].bound);

    let position = scene.system.bodies[scene.structure_index(STRUCTURE).unwrap()].position;
    assert_eq!(refused_by(&scene.command(SESSION, Command::Stop, NOON + SECOND)), "NO_SHIP_IN_SPACE");
    assert_eq!(scene.system.bodies[scene.structure_index(STRUCTURE).unwrap()].position, position);
    assert!(scene.structure_health.contains_key(&STRUCTURE));

    let mut status = placement.status.clone();
    status.state += 1;
    let changed = scene.set_structure_state(STRUCTURE, status, NOON + SECOND);
    assert!(
        changed.iter().any(|out| matches!(out,
        Out::Notify { session, name: "DoDestinyUpdate", .. } if *session == SESSION)),
        "{changed:?}"
    );

    let removed = scene.remove_structure(STRUCTURE, NOON + 2 * SECOND);
    assert!(scene.controlled_structure_id(SESSION).is_none());
    assert!(scene.structure_index(STRUCTURE).is_none());
    assert!(!scene.structure_health.contains_key(&STRUCTURE));
    assert!(
        removed.iter().any(|out| matches!(out,
        Out::Notify { session, name: "DoDestinyUpdate", .. } if *session == SESSION)),
        "{removed:?}"
    );
}

#[test]
fn boarding_a_structure_preserves_the_physical_ship_and_release_rebinds_it() {
    let mut scene = scene();
    let mut original = spec();
    original.alliance_id = 97_000_001;
    original.war_faction_id = 500_001;
    original.security_status = -1.5;
    scene.respec(SESSION, original.clone(), NOON);
    scene.bind(SESSION, NOON);
    let ship_id = original.ship_id;

    let observer = SESSION + 1;
    let mut observer_ship = spec();
    observer_ship.ship_id += 100;
    observer_ship.character_id += 100;
    observer_ship.modules.clear();
    let position = scene.pilots[&SESSION].ship.position;
    scene
        .enter_in_space(
            observer,
            observer_ship,
            [position.x + 2_000.0, position.y, position.z],
            [1.0, 0.0, 0.0],
            NOON,
        )
        .unwrap();
    scene.bind(observer, NOON);
    let placement = structure_placement(&scene, NOON);
    scene.place_structure(placement, NOON);

    let attached = scene.control_structure(
        SESSION,
        scene.solar_system_id(),
        STRUCTURE,
        spec().character_id,
        true,
        1,
        NOON,
    );
    assert!(attached.iter().any(|out| matches!(out,
        Out::Accepted { session, command: crate::link::COMMAND_STRUCTURE_CONTROL, .. } if *session == SESSION)));
    assert!(!scene.pilots.contains_key(&SESSION));
    assert!(scene.unpiloted.contains_key(&ship_id), "the old ship remains a physical scene entity");
    assert_eq!(ego_in_state(&scene.bind(SESSION, NOON)), Some(crate::wire::id(STRUCTURE)));

    let fake_session = scene.unpiloted[&ship_id];
    scene.settle_pilot(fake_session, NOON + SECOND);
    let position_at_release = scene.pilots[&fake_session].ship.position;
    let detached = scene.control_structure(SESSION, scene.solar_system_id(), 0, 0, false, 2, NOON + SECOND);
    assert!(detached.iter().any(|out| matches!(out,
        Out::Accepted { session, command: crate::link::COMMAND_STRUCTURE_CONTROL, .. } if *session == SESSION)));
    assert!(scene.controlled_structure_id(SESSION).is_none());
    assert_eq!(scene.pilots[&SESSION].ship.spec, original);
    assert_eq!(scene.pilots[&SESSION].ship.position, position_at_release);
    assert!(!scene.unpiloted.contains_key(&ship_id));
    assert_eq!(ego_in_state(&scene.bind(SESSION, NOON + SECOND)), Some(crate::wire::id(ship_id)));

    let package = detached
        .iter()
        .find_map(|out| {
            let Out::Notify { session, name: "DoDestinyUpdate", args, .. } = out else { return None };
            if *session != observer {
                return None;
            }
            let Some(Value::List(actions)) = args.first() else { return None };
            actions.iter().find_map(|action| {
                let Value::Tuple(pair) = action else { return None };
                let Value::Tuple(inner) = &pair[1] else { return None };
                match inner.as_slice() {
                    [Value::Str(name), Value::Buffer(bytes)] if name == "PackagedAction" => Some(bytes),
                    _ => None,
                }
            })
        })
        .expect("the observer receives the returned hull");
    let Value::Tuple(actions) = eve_marshal::decode_exact(package).unwrap() else { panic!() };
    let Value::Tuple(pair) = &actions[0] else { panic!() };
    let Value::Tuple(action) = &pair[1] else { panic!() };
    let has_name = |key: &Value, name: &str| match key {
        Value::Str(key) => key == name,
        Value::Bytes(key) => key.as_ref() == name.as_bytes(),
        _ => false,
    };
    assert!(has_name(&action[0], "AddBalls2"), "{action:?}");
    let Value::Tuple(args) = &action[1] else { panic!() };
    let Value::Tuple(add) = &args[0] else { panic!() };
    let Value::List(extras) = &add[1] else { panic!() };
    let Value::Tuple(slim_and_damage) = &extras[0] else { panic!() };
    let Value::Dict(slim) = &slim_and_damage[0] else { panic!() };
    for (name, value) in [
        ("itemID", id(ship_id)),
        ("charID", id(original.character_id)),
        ("corpID", id(i64::from(original.corporation_id))),
        ("allianceID", id(i64::from(original.alliance_id))),
        ("warFactionID", id(i64::from(original.war_faction_id))),
        ("securityStatus", real(original.security_status)),
    ] {
        assert!(slim.iter().any(|(key, found)| has_name(key, name) && found == &value), "{slim:?}");
    }

    let tower_id = STRUCTURE + 1;
    scene
        .place_force_field(
            crate::link::ForceFieldPlacement {
                field_id: tower_id + 1,
                tower_id,
                solar_system_id: scene.solar_system_id(),
                type_id: 16_000,
                group_id: 411,
                display_name: "Force Field".into(),
                position: [0.0; 3],
                radius: 100.0,
            },
            NOON + SECOND,
        )
        .unwrap();
    scene.set_force_field_access(
        tower_id,
        super::force_field::Access {
            corporation_id: original.corporation_id,
            alliance_id: 0,
            allow_corporation: true,
            allow_alliance: false,
        },
    );
    scene.pilots.get_mut(&SESSION).unwrap().ship.position = Vec3::ZERO;
    let correction = scene.enforce_force_fields(SESSION, Vec3::new(-500.0, 0.0, 0.0), false);
    assert!(correction.is_none());
    assert_eq!(scene.force_field_harmonics.get(&SESSION), Some(&tower_id));
}

#[test]
fn a_structure_controller_survives_destruction_of_the_ship_it_left() {
    let mut scene = scene();
    scene.bind(SESSION, NOON);
    let ship_id = scene.pilots[&SESSION].ship.spec.ship_id;
    let placement = structure_placement(&scene, NOON);
    scene.place_structure(placement, NOON);
    scene.control_structure(SESSION, scene.solar_system_id(), STRUCTURE, spec().character_id, true, 1, NOON);

    let fake_session = scene.unpiloted[&ship_id];
    let _ = scene.destroy_credited(
        fake_session,
        crate::death::Credit { character_id: 0, corporation_id: 0, alliance_id: 0, war_faction_id: 0 },
        None,
        NOON + SECOND,
    );

    assert_eq!(scene.controlled_structure_id(SESSION), Some(STRUCTURE));
    assert!(!scene.pilots.contains_key(&fake_session));
    assert!(!scene.unpiloted.contains_key(&ship_id));

    let detached =
        scene.control_structure(SESSION, scene.solar_system_id(), 0, 0, false, 2, NOON + 2 * SECOND);
    assert!(detached.iter().any(|out| matches!(out,
        Out::Accepted { session, command: crate::link::COMMAND_STRUCTURE_CONTROL, .. } if *session == SESSION)));
    assert!(scene.controlled_structure_id(SESSION).is_none());
    assert!(!scene.pilots.contains_key(&SESSION), "a destroyed ship must not be rebound");
}

#[test]
fn transferring_structure_control_releases_the_old_owner_and_leave_clears_the_new_observer() {
    let mut scene = scene();
    scene.bind(SESSION, NOON);
    let ship_id = scene.pilots[&SESSION].ship.spec.ship_id;
    let placement = structure_placement(&scene, NOON);
    scene.place_structure(placement, NOON);
    scene.control_structure(SESSION, scene.solar_system_id(), STRUCTURE, spec().character_id, true, 1, NOON);
    scene.bind(SESSION, NOON);

    let next = 8;
    let transferred =
        scene.control_structure(next, scene.solar_system_id(), STRUCTURE, 9002, true, 2, NOON + SECOND);
    assert!(transferred.iter().any(|out| matches!(out,
        Out::Accepted { session, command: crate::link::COMMAND_STRUCTURE_CONTROL, .. } if *session == next)));
    assert_eq!(scene.controller_of_structure(STRUCTURE), Some(next));
    assert!(scene.controlled_structure_id(SESSION).is_none());
    assert!(scene.controlled_structures.contains_key(&next));
    assert_eq!(scene.pilots[&SESSION].ship.spec.ship_id, ship_id);
    assert!(!scene.unpiloted.contains_key(&ship_id));

    let old_release = scene.control_structure(
        SESSION,
        scene.solar_system_id(),
        0,
        spec().character_id,
        false,
        1,
        NOON + SECOND,
    );
    assert!(matches!(old_release.first(), Some(Out::Refused { reason: "CONTROL_STRUCTURE_NOT_ACTIVE", .. })));
    assert_eq!(
        scene.controller_of_structure(STRUCTURE),
        Some(next),
        "the former controller cannot release the new owner"
    );
    assert!(scene.leave(next, Departure::LoggedOff, NOON + 2 * SECOND).is_some());
    assert!(scene.controlled_structure_id(next).is_none());
    assert!(scene.controller_of_structure(STRUCTURE).is_none());
}

fn tether_scene() -> Scene {
    near_the_structure(35_832, 27, 111)
}

#[test]
fn a_crab_link_immediately_ends_tether_until_the_status_tail_clears() {
    let mut scene = tether_scene();
    let linked_ship_id = scene.pilots[&SESSION].ship.spec.ship_id;
    let a = scene.pilots[&SESSION].ship.position;
    let crab_id = 4_250_000_000_000_050;
    let idle = crate::link::AnalysisBeaconState {
        active: true,
        activate_at: 0,
        deployed_at: NOON,
        activation_seconds: 20,
        link_state: 1,
        link_complete_at: 0,
        linked_ship_id: 0,
    };
    scene.place_analysis_beacon(
        crate::link::AnalysisBeaconPlacement {
            deployable_id: crab_id,
            solar_system_id: 30_000_001,
            name: "CONCORD Rogue Analysis Beacon".to_string(),
            type_id: 60_244,
            group_id: 4_137,
            position: [a.x + 1_000.0, a.y, a.z],
            radius: 100.0,
            owner_id: 1,
            corporation_id: 1,
            alliance_id: 0,
            ship_id: linked_ship_id,
            state: idle,
        },
        NOON,
    );
    assert_eq!(tether_changes(&grant_tether(&mut scene, NOON)), vec![(SESSION, 0, STRUCTURE, false)]);

    let link_done = NOON + 240 * SECOND;
    let changed = scene.set_analysis_beacon_state(
        crab_id,
        crate::link::AnalysisBeaconState {
            link_state: 2,
            link_complete_at: link_done,
            linked_ship_id,
            ..idle
        },
        NOON,
    );
    assert_eq!(tether_changes(&changed), vec![(SESSION, STRUCTURE, 0, false)]);
    assert!(!scene.is_tethered_session(SESSION, NOON + SECOND));
}

fn tether_candidates(range: f64) -> Vec<crate::link::TetherCandidate> {
    vec![crate::link::TetherCandidate { structure_id: STRUCTURE, range }]
}

fn tether_changes(out: &[Out]) -> Vec<(SessionId, i64, i64, bool)> {
    out.iter()
        .filter_map(|out| match out {
            Out::TetherChanged { session, previous_structure_id, structure_id, repairing } => {
                Some((*session, *previous_structure_id, *structure_id, *repairing))
            }
            _ => None,
        })
        .collect()
}

fn grant_tether(scene: &mut Scene, now: i64) -> Vec<Out> {
    let mut out = scene.set_tether_policy(SESSION, 0, 60_000, tether_candidates(1_000.0), now);
    if tether_changes(&out).iter().any(|change| change.2 == STRUCTURE) {
        let (confirmed, repairs) = scene.confirm_tether(SESSION, spec().ship_id, STRUCTURE, now);
        assert!(confirmed > 0);
        out.extend(repairs);
    }
    out
}

fn tether_other(scene: &mut Scene, offset: f64) -> (SessionId, i64) {
    let mut other = spec();
    other.ship_id += 1;
    other.character_id += 1;
    other.max_velocity = 0.0;
    other.modules.clear();
    let ship_id = other.ship_id;
    let p = scene.pilots[&SESSION].ship.position;
    scene.enter_in_space(SESSION + 1, other, [p.x + offset, p.y, p.z], [0.0, 0.0, 1.0], NOON).unwrap();
    (SESSION + 1, ship_id)
}

fn tether_effect(action: Option<crate::modules::Action>) -> crate::modules::Effect {
    crate::modules::Effect {
        module_id: spec().modules[0].item_id,
        module_type: spec().modules[0].type_id,
        effect_id: 1,
        fx: String::new(),
        duration_ms: 60_000.0,
        capacitor_need: 0.0,
        fallback_capacitor_need: 0.0,
        repeat: 1,
        target_id: 0,
        turret: None,
        action,
        on: None,
        off: None,
        on_changes: Vec::new(),
        off_changes: Vec::new(),
        burns_fuel: false,
        rules: Default::default(),
    }
}

fn tether_test_ball() -> crate::deployable::Spec {
    crate::deployable::Spec {
        charge_type_id: 21_096,
        group_id: 897,
        name: "Test field".to_string(),
        radius: 1.0,
    }
}

#[test]
fn audit_movement_tether_lease_refresh_leaves_movement_to_the_scene_poll() {
    let mut scene = tether_scene();
    let other = tether_other(&mut scene, 2_000.0).0;
    assert_eq!(tether_changes(&grant_tether(&mut scene, NOON)), [(SESSION, 0, STRUCTURE, false)]);
    let now = NOON + SECOND;
    assert!(scene.set_tether_policy(other, 0, 60_000, Vec::new(), now).is_empty());
    assert!(grant_tether(&mut scene, now).is_empty());
    assert_eq!(scene.pilots[&SESSION].settled_at, NOON);
    assert_eq!(scene.pilots[&other].settled_at, NOON);
    assert!(scene.is_tethered(spec().ship_id, now));
    let revoked = scene.set_tether_policy(SESSION, 0, 60_000, Vec::new(), now);
    assert_eq!(tether_changes(&revoked), [(SESSION, STRUCTURE, 0, false)]);
    assert_eq!(scene.pilots[&SESSION].settled_at, NOON);
    scene.poll(now);
    assert_eq!(scene.pilots[&SESSION].settled_at, now);
    assert_eq!(scene.pilots[&other].settled_at, now);
}

#[test]
fn tether_requires_host_permission_uses_surface_range_and_replaces_the_whole_list() {
    let mut scene = tether_scene();
    assert!(scene.tick_tethers(NOON).is_empty());
    assert!(!scene.is_tethered(spec().ship_id, NOON));
    assert!(scene.set_tether_policy(SESSION, 0, 60_000, tether_candidates(499.0), NOON).is_empty());
    assert!(scene.set_tether_policy(SESSION, 0, 60_000, tether_candidates(499.998), NOON).is_empty());
    let engaged = scene.set_tether_policy(SESSION, 0, 60_000, tether_candidates(499.999), NOON);
    assert_eq!(tether_changes(&engaged), [(SESSION, 0, STRUCTURE, false)]);
    assert_eq!(scene.confirm_tether(SESSION, spec().ship_id, STRUCTURE, NOON).0, 1);
    assert!(scene.is_tethered(spec().ship_id, NOON));
    assert!(scene.set_tether_policy(SESSION, 0, 60_000, tether_candidates(500.0), NOON).is_empty());

    let mut nearer = structure_placement(&scene, NOON);
    nearer.structure_id += 1;
    nearer.position = [5_000_200.0, 0.0, 0.0];
    scene.place_structure(nearer, NOON);
    let switched = scene.set_tether_policy(
        SESSION,
        0,
        60_000,
        vec![
            crate::link::TetherCandidate { structure_id: STRUCTURE, range: 1_000.0 },
            crate::link::TetherCandidate { structure_id: STRUCTURE + 1, range: 1_000.0 },
        ],
        NOON,
    );
    assert_eq!(tether_changes(&switched), [(SESSION, STRUCTURE, STRUCTURE + 1, false)]);
    let revoked = scene.set_tether_policy(SESSION, 0, 60_000, Vec::new(), NOON);
    assert_eq!(tether_changes(&revoked), [(SESSION, STRUCTURE + 1, 0, false)]);
    assert!(scene.tick_tethers(NOON).is_empty());
    assert!(tether_scene().tick_tethers(NOON).is_empty(), "a restarted scene inherits no permission");
}

#[test]
fn tether_requires_a_dockable_hull_and_breaks_when_unanchoring_starts() {
    let mut dread = near_the_structure(35_832, 547, 110);
    assert!(grant_tether(&mut dread, NOON).is_empty());
    assert!(!dread.is_tethered(spec().ship_id, NOON));

    let mut subcapital = near_the_structure(35_832, 27, 110);
    assert_eq!(tether_changes(&grant_tether(&mut subcapital, NOON)), [(SESSION, 0, STRUCTURE, false)]);
    let _ = subcapital.set_structure_state(
        STRUCTURE,
        crate::world::StructureStatus {
            state: 110,
            unanchoring: Some(NOON + 7 * SECOND),
            ..Default::default()
        },
        NOON + SECOND,
    );
    assert!(!subcapital.is_tethered(spec().ship_id, NOON + SECOND));
    assert_eq!(tether_changes(&subcapital.tick_tethers(NOON + SECOND)), [(SESSION, STRUCTURE, 0, false)]);
}

#[test]
fn tether_block_deadline_and_lease_expiry_fail_closed_at_the_boundary() {
    let mut scene = tether_scene();
    assert!(scene.set_tether_policy(SESSION, 1_000, 2_000, tether_candidates(1_000.0), NOON).is_empty());
    assert!(scene.tick_tethers(NOON + SECOND - 1).is_empty());
    assert_eq!(tether_changes(&scene.tick_tethers(NOON + SECOND)), [(SESSION, 0, STRUCTURE, false)]);
    assert_eq!(scene.confirm_tether(SESSION, spec().ship_id, STRUCTURE, NOON + SECOND).0, 1);
    assert!(scene.is_tethered(spec().ship_id, NOON + 2 * SECOND - 1));
    assert!(!scene.is_tethered(spec().ship_id, NOON + 2 * SECOND));
    assert_eq!(tether_changes(&scene.tick_tethers(NOON + 2 * SECOND)), [(SESSION, STRUCTURE, 0, false)]);
    assert!(scene.tick_tethers(NOON + 3 * SECOND).is_empty());
    let later = NOON + 3 * SECOND;
    assert!(scene.set_tether_policy(999, 0, 60_000, tether_candidates(1_000.0), later).is_empty());
    assert!(scene.set_tether_policy(SESSION, 0, 0, tether_candidates(1_000.0), later).is_empty());
    grant_tether(&mut scene, later);
    let invalid = scene.set_tether_policy(SESSION, 0, 60_000, tether_candidates(f64::NAN), later);
    assert_eq!(tether_changes(&invalid), [(SESSION, STRUCTURE, 0, false)]);
}

#[test]
fn tether_prevents_locking_and_a_valid_lock_start_breaks_its_own_tether_once() {
    use crate::targeting::Order;
    let mut scene = tether_scene();
    let (other, other_ship) = tether_other(&mut scene, 1_000.0);
    grant_tether(&mut scene, NOON);
    let refused = scene.target_order(other, Order::Lock(spec().ship_id), NOON);
    assert!(
        refused.iter().any(|out| matches!(out, Out::TargetRefused { reason: "TARGET_INVULNERABLE", .. }))
    );
    assert!(scene.pilots[&other].targeting.pending_targets().is_empty());
    let started = scene.target_order(SESSION, Order::Lock(other_ship), NOON);
    assert_eq!(tether_changes(&started), [(SESSION, STRUCTURE, 0, false)]);
    assert!(!scene.pilots[&SESSION].targeting.pending_targets().is_empty());
    assert!(scene.tick_tethers(NOON).is_empty());
    scene.target_order(SESSION, Order::Cancel(other_ship), NOON);
    assert_eq!(tether_changes(&scene.tick_tethers(NOON)), [(SESSION, 0, STRUCTURE, false)]);
}

#[test]
fn tether_does_not_engage_while_another_ship_is_locking_it() {
    use crate::targeting::Order;
    let mut scene = tether_scene();
    let (other, _) = tether_other(&mut scene, 1_000.0);
    scene.target_order(other, Order::Lock(spec().ship_id), NOON);
    assert!(grant_tether(&mut scene, NOON).is_empty());
    scene.target_order(other, Order::Cancel(spec().ship_id), NOON);
    assert_eq!(tether_changes(&scene.tick_tethers(NOON)), [(SESSION, 0, STRUCTURE, false)]);
}

#[test]
fn tether_can_engage_at_warp_dropout_before_the_ship_finishes_coasting() {
    let mut scene = tether_scene();
    let ship = &mut scene.pilots.get_mut(&SESSION).unwrap().ship;
    ship.spec.max_velocity = spec().max_velocity;
    ship.position.x += 1_000_000.0;
    let permission = scene.set_tether_policy(SESSION, 0, 60_000, tether_candidates(10_000.0), NOON);
    assert!(tether_changes(&permission).is_empty());
    let (events, now) = warp_until_drop(&mut scene, STRUCTURE);
    let exit = events.iter().position(|event| matches!(event, Out::WarpExited { .. })).unwrap();
    let changes = tether_changes(&events[exit + 1..]);
    assert_eq!(changes.len(), 1);
    assert_eq!(changes[0].2, STRUCTURE);
    assert_eq!(scene.confirm_tether(SESSION, spec().ship_id, STRUCTURE, now).0, 1);
    assert!(scene.is_tethered_session(SESSION, now));
}

#[test]
fn tether_ends_on_warp_removal_and_ejection_without_reusing_the_old_pilots_policy() {
    let mut scene = tether_scene();
    grant_tether(&mut scene, NOON);
    let warped = scene.begin_warp(SESSION, 3, None, Vec3::new(9_000_000.0, 0.0, 0.0), 0.0, NOON);
    assert_eq!(tether_changes(&warped), [(SESSION, STRUCTURE, 0, false)]);
    assert!(scene.pilots[&SESSION].flight.is_some());
    assert!(scene.tick_tethers(NOON).is_empty());

    let mut scene = tether_scene();
    grant_tether(&mut scene, NOON);
    assert_eq!(tether_changes(&scene.remove_structure(STRUCTURE, NOON)), [(SESSION, STRUCTURE, 0, false)]);
    assert!(scene.tick_tethers(NOON).is_empty());

    let mut scene = tether_scene();
    grant_tether(&mut scene, NOON);
    let ejected = scene.leave(SESSION, Departure::Ejected, NOON).unwrap();
    assert_eq!(tether_changes(&ejected), [(SESSION, STRUCTURE, 0, false)]);
    assert!(!scene.unpiloted.is_empty());
    assert!(scene.tick_tethers(NOON).is_empty());
}

#[test]
fn tether_ship_collisions_remain_active_and_leaving_surface_range_ends_the_link() {
    let mut scene = tether_scene();
    grant_tether(&mut scene, NOON);
    tether_other(&mut scene, 0.0);
    let before = scene.pilots[&SESSION].ship.position;
    scene.poll(NOON + SECOND / 10);
    let after = scene.pilots[&SESSION].ship.position;
    assert_ne!((before.x, before.y, before.z), (after.x, after.y, after.z));
    assert!(scene.is_tethered(spec().ship_id, NOON + SECOND / 10));
    scene.pilots.get_mut(&SESSION).unwrap().ship.position.x += 2_000.0;
    assert_eq!(tether_changes(&scene.tick_tethers(NOON + SECOND / 10)), [(SESSION, STRUCTURE, 0, false)]);
}

#[test]
fn tether_repairs_ship_capacitor_and_fitted_heat_damage_only_on_engage() {
    let mut scene = tether_scene();
    let p = scene.pilots[&SESSION].ship.position;
    scene.leave(SESSION, Departure::LoggedOff, NOON).unwrap();
    let mut hurt = spec();
    hurt.max_velocity = 0.0;
    hurt.condition = Condition { damage: 0.2, armor_damage: 0.3, shield_charge: 0.4, charge: 0.5 };
    scene.enter_in_space(SESSION, hurt, [p.x, p.y, p.z], [0.0, 0.0, 1.0], NOON).unwrap();
    let mut profile = heat_profile_for_spec(1);
    profile.modules[0].damage_hp = 10.0;
    profile.initial_rack_heat = [20.0; 3];
    scene.set_heat_profile(SESSION, profile.clone(), NOON).unwrap();
    let offered = scene.set_tether_policy(SESSION, 0, 60_000, tether_candidates(1_000.0), NOON);
    assert_eq!(tether_changes(&offered), [(SESSION, 0, STRUCTURE, false)]);
    assert!(!scene.is_tethered(spec().ship_id, NOON));
    assert_ne!(Scene::condition_of(&scene.pilots[&SESSION], NOON), Condition::FULL);

    let refused = scene.set_tether_policy(SESSION, 5_000, 60_000, tether_candidates(1_000.0), NOON);
    assert_eq!(tether_changes(&refused), [(SESSION, STRUCTURE, 0, false)]);
    assert_eq!(scene.confirm_tether(SESSION, spec().ship_id, STRUCTURE, NOON).0, 0);
    assert!(!scene.is_tethered(spec().ship_id, NOON));
    assert_ne!(Scene::condition_of(&scene.pilots[&SESSION], NOON), Condition::FULL);

    scene.set_tether_policy(SESSION, 0, 60_000, tether_candidates(1_000.0), NOON);
    let (confirmed, engaged) = scene.confirm_tether(SESSION, spec().ship_id, STRUCTURE, NOON);
    assert_eq!(confirmed, 2);
    assert!(
        engaged
            .iter()
            .any(|out| matches!(out, Out::Condition { condition, .. } if *condition == Condition::FULL))
    );
    assert_eq!(Scene::condition_of(&scene.pilots[&SESSION], NOON), Condition::FULL);
    let module_id = spec().modules[0].item_id;
    assert_eq!(scene.pilots[&SESSION].heat.modules[&module_id].profile.damage_hp, 0.0);
    assert_eq!(scene.pilots[&SESSION].heat.levels, [20.0; 3], "repair does not invent rack cooling");

    let pilot = scene.pilots.get_mut(&SESSION).unwrap();
    pilot.modules.capacitor.as_mut().unwrap().draw(NOON, 10.0);
    pilot.heat.modules.get_mut(&module_id).unwrap().profile.damage_hp = 5.0;
    scene.set_heat_profile(SESSION, profile.clone(), NOON).unwrap();
    profile.modules[0].damage_hp = 0.0;
    scene.set_heat_profile(SESSION, profile, NOON).unwrap();
    assert!(grant_tether(&mut scene, NOON).is_empty(), "a policy renewal is not another engage");
    assert!(scene.tick_tethers(NOON).is_empty());
    assert!(Scene::condition_of(&scene.pilots[&SESSION], NOON).charge < 1.0);
    assert_eq!(scene.pilots[&SESSION].heat.modules[&module_id].profile.damage_hp, 5.0);
    scene.set_tether_policy(SESSION, 1, 60_000, tether_candidates(1_000.0), NOON);
    let repaired = scene.tick_tethers(NOON + SECOND / 1_000);
    assert_eq!(tether_changes(&repaired), [(SESSION, 0, STRUCTURE, false)]);
    assert_eq!(scene.confirm_tether(SESSION, spec().ship_id, STRUCTURE, NOON + SECOND / 1_000).0, 2);
    assert_eq!(scene.pilots[&SESSION].heat.modules[&module_id].profile.damage_hp, 0.0);
}

#[test]
fn a_tethered_ship_starts_a_smartbomb_and_the_start_breaks_the_tether() {
    // no refusal for a tethered ship's smartbomb or bomb: the SDE has no disallowTethering (2343) on them; the offensive start breaks the tether as before
    use crate::modules::Action;
    let mut scene = tether_scene();
    grant_tether(&mut scene, NOON);
    let started = scene.activate(
        SESSION,
        tether_effect(Some(Action::Smartbomb { range: 5_000.0, damage: [100.0; 4], hurts_pilots: true })),
        NOON,
    );
    assert!(started.iter().any(|o| matches!(o, Out::Accepted { .. })), "{started:?}");
    assert!(!scene.is_tethered(spec().ship_id, NOON));
}

#[test]
fn tether_nonoffensive_modules_keep_the_link_and_restricted_families_break_and_block_it() {
    use crate::modules::Action;
    let mut scene = tether_scene();
    grant_tether(&mut scene, NOON);
    let mut utility = tether_effect(None);
    utility.capacitor_need = 5.0;
    let out = scene.activate(SESSION, utility, NOON);
    assert!(tether_changes(&out).is_empty());
    assert!(scene.is_tethered(spec().ship_id, NOON));
    assert!(grant_tether(&mut scene, NOON).is_empty());
    assert!(Scene::condition_of(&scene.pilots[&SESSION], NOON).charge < 1.0);

    for action in [
        Action::CommandBurst { range_meters: 5_000.0 },
        Action::EcmBurst { range: 5_000.0, strength: [1.0; 4] },
        Action::CynoField { ball: tether_test_ball(), lifetime_ms: 600_000.0 },
        Action::ScrambleStatus { delta: 1.0 },
    ] {
        let mut scene = tether_scene();
        grant_tether(&mut scene, NOON);
        let started = scene.activate(SESSION, tether_effect(Some(action)), NOON);
        assert_eq!(tether_changes(&started), [(SESSION, STRUCTURE, 0, false)], "{started:?}");
        assert!(grant_tether(&mut scene, NOON).is_empty());
        assert!(!scene.is_tethered(spec().ship_id, NOON));
    }
    for attribute_id in [crate::modules::WARP_SCRAMBLE_STATUS, crate::modules::DISALLOW_TETHERING] {
        let mut scene = tether_scene();
        grant_tether(&mut scene, NOON);
        let mut effect = tether_effect(None);
        effect.on_changes.push(crate::modules::Change { item_id: spec().ship_id, attribute_id, value: 1.0 });
        assert_eq!(
            tether_changes(&scene.activate(SESSION, effect, NOON)),
            [(SESSION, STRUCTURE, 0, false)],
            "{attribute_id}"
        );
        assert!(grant_tether(&mut scene, NOON).is_empty(), "attribute {attribute_id} blocks retethering");
    }
}

#[test]
fn tether_cloak_and_lance_debuff_block_until_the_local_state_allows_it() {
    let mut scene = tether_scene();
    grant_tether(&mut scene, NOON);
    scene.pilots.get_mut(&SESSION).unwrap().cloak = crate::visibility::CloakState::Cloaked;
    assert_eq!(tether_changes(&scene.tick_tethers(NOON)), [(SESSION, STRUCTURE, 0, false)]);
    scene.pilots.get_mut(&SESSION).unwrap().cloak = crate::visibility::CloakState::Uncloaked;
    assert_eq!(tether_changes(&scene.tick_tethers(NOON)), [(SESSION, 0, STRUCTURE, false)]);
    scene.pilots.get_mut(&SESSION).unwrap().disrupted_until = NOON + SECOND;
    assert_eq!(tether_changes(&scene.tick_tethers(NOON)), [(SESSION, STRUCTURE, 0, false)]);
    assert_eq!(tether_changes(&scene.tick_tethers(NOON + SECOND)), [(SESSION, 0, STRUCTURE, false)]);
    scene.pilots.get_mut(&SESSION).unwrap().cloak = crate::visibility::CloakState::Decloaking;
    assert_eq!(scene.confirm_tether(SESSION, spec().ship_id, STRUCTURE, NOON + SECOND).0, 1);
    assert!(scene.is_tethered(spec().ship_id, NOON + SECOND));
}

#[test]
fn tether_scram_breaks_only_when_incoming_points_overcome_the_active_core_stabilizer() {
    use crate::ewar::Lasting;
    use crate::modules::Action;
    let mut scene = tether_scene();
    let (other, _) = tether_other(&mut scene, 2_000.0);
    scene.activate(SESSION, tether_effect(Some(Action::ScrambleStatus { delta: -2.0 })), NOON);
    grant_tether(&mut scene, NOON);
    let resisted = scene.hold_for(
        other,
        SESSION,
        999,
        Lasting::Scramble { strength: 1.0, blocks_mwd: false },
        1_000.0,
        NOON,
    );
    assert!(tether_changes(&resisted).is_empty());
    assert!(scene.is_tethered(spec().ship_id, NOON));
    let scrambled = scene.hold_for(
        other,
        SESSION,
        999,
        Lasting::Scramble { strength: 3.0, blocks_mwd: true },
        1_000.0,
        NOON,
    );
    assert_eq!(tether_changes(&scrambled), [(SESSION, STRUCTURE, 0, false)]);
    assert!(grant_tether(&mut scene, NOON).is_empty());
    assert_eq!(tether_changes(&scene.poll(NOON + 2 * SECOND)), [(SESSION, 0, STRUCTURE, false)]);
}

#[test]
fn tether_fighter_launch_breaks_and_only_nonabandoned_deployed_fighters_block_reengage() {
    let mut scene = tether_scene();
    grant_tether(&mut scene, NOON);
    let mut fighter = spec();
    fighter.ship_id += 100;
    fighter.character_id = 0;
    fighter.type_id = 23_055;
    fighter.group_id = 1_652;
    fighter.category_id = 87;
    fighter.radius = 6.0;
    fighter.modules.clear();
    let fighter_id = fighter.ship_id;
    assert!(scene.launch_fighter(SESSION, fighter.clone(), 1_200, 0.5, 0, NOON).is_err());
    assert!(scene.is_tethered(spec().ship_id, NOON));
    let (_, launched) = scene.launch_fighter(SESSION, fighter, 1_200, 0.5, 6, NOON).unwrap();
    assert_eq!(tether_changes(&launched), [(SESSION, STRUCTURE, 0, false)]);
    assert!(grant_tether(&mut scene, NOON).is_empty());
    scene.fighter_order(SESSION, &[fighter_id], crate::fighters::FighterOrder::Abandon, NOON);
    assert_eq!(tether_changes(&scene.tick_tethers(NOON)), [(SESSION, 0, STRUCTURE, false)]);
}

#[test]
fn editor_protection_stops_damage_only_during_the_playtest() {
    let mut scene = tether_scene();
    let ship = spec().ship_id;
    scene.pilots.get_mut(&SESSION).unwrap().editor_protection = Some((42, NOON + SECOND));
    assert!(scene.damage(ship, [100.0; 4], NOON).1.is_none());
    assert!(scene.damage_unresisted(ship, [100.0; 4], NOON).1.is_none());
    assert!(scene.damage_resolved(ship, 100.0, NOON).1.is_none());
    assert!(scene.damage(ship, [100.0; 4], NOON + SECOND).1.is_some());
}

#[test]
fn tether_blocks_direct_unresisted_and_area_damage_but_expired_permission_protects_nothing() {
    let mut scene = tether_scene();
    let (other, _) = tether_other(&mut scene, 2_000.0);
    grant_tether(&mut scene, NOON);
    assert!(scene.is_tethered(spec().ship_id, NOON));
    assert!(scene.damage(spec().ship_id, [100.0; 4], NOON).1.is_none());
    assert!(scene.damage_unresisted(spec().ship_id, [100.0; 4], NOON).1.is_none());
    assert!(scene.damage_ship(other, 1, (SESSION, spec().ship_id), [100.0; 4], NOON).is_empty());
    let p = scene.pilots[&SESSION].ship.position;
    assert!(scene.blast_at(other, 1, [p.x, p.y, p.z], 1_000.0, [100.0; 4], NOON).is_empty());
    assert!(scene.aggressions.is_empty());
    assert_eq!(Scene::condition_of(&scene.pilots[&SESSION], NOON), Condition::FULL);
    assert!(scene.damage(spec().ship_id, [100.0; 4], NOON + 60 * SECOND).1.is_some());
}

#[test]
fn tether_jump_departure_clears_permission_before_the_ship_enters_another_scene() {
    let mut origin = scene_by_a_gate();
    let gate = origin.system().body(NEAR_GATE).unwrap().clone();
    let pilot = origin.pilots.get_mut(&SESSION).unwrap();
    pilot.ship.position = Vec3::new(
        gate.position.x + gate.radius + pilot.ship.spec.radius + 500.0,
        gate.position.y,
        gate.position.z,
    );
    pilot.ship.velocity = Vec3::ZERO;
    pilot.ship.speed_fraction = 0.0;
    pilot.ship.course = Course::Stop;
    pilot.protected_until = NOON;
    let p = pilot.ship.position;
    let mut structure = structure_placement(&origin, NOON);
    structure.position = [p.x + structure.radius + spec().radius + 500.0, p.y, p.z];
    origin.place_structure(structure, NOON);
    assert_eq!(tether_changes(&grant_tether(&mut origin, NOON)), [(SESSION, 0, STRUCTURE, false)]);
    let jumping = origin.jump(SESSION, NEAR_GATE, 0, NOON);
    assert_eq!(tether_changes(&jumping), [(SESSION, STRUCTURE, 0, false)]);
    let (mut travellers, told) = origin.due_jumps(NOON + 10 * SECOND);
    assert_eq!(travellers.len(), 1);
    assert!(tether_changes(&told).is_empty());
    let mut destination = other_scene();
    destination.arrive(travellers.remove(0), NOON + 10 * SECOND).unwrap();
    let p = destination.pilots[&SESSION].ship.position;
    let mut same_id = structure_placement(&destination, NOON + 10 * SECOND);
    same_id.position = [p.x + same_id.radius + spec().radius + 500.0, p.y, p.z];
    destination.place_structure(same_id, NOON + 10 * SECOND);
    assert!(destination.tick_tethers(NOON + 10 * SECOND).is_empty());
    assert!(!destination.is_tethered(spec().ship_id, NOON + 10 * SECOND));
}

#[test]
fn tether_docking_reports_disengage_before_the_docked_condition() {
    let mut scene = tether_scene();
    grant_tether(&mut scene, NOON);
    scene.command(SESSION, Command::Dock { station_id: STRUCTURE }, NOON);
    assert!(
        scene.is_tethered(spec().ship_id, NOON + SECOND),
        "docking keeps tether until the ship leaves space"
    );
    assert_eq!(
        scene.poll(NOON + 4 * SECOND),
        [Out::Accepted { session: SESSION, command: DOCKING_READY_COMMAND, at: STRUCTURE }]
    );
    let docked = scene.command(
        SESSION,
        Command::DockingDecision { station_id: STRUCTURE, allowed: true },
        NOON + 4 * SECOND,
    );
    assert_eq!(tether_changes(&docked), [(SESSION, STRUCTURE, 0, false)]);
    let off =
        docked.iter().position(|out| matches!(out, Out::TetherChanged { structure_id: 0, .. })).unwrap();
    let dock = docked.iter().position(|out| matches!(out, Out::Docked { .. })).unwrap();
    assert!(off < dock);
}

#[test]
fn tether_offensive_start_revokes_cached_permission_until_the_host_refreshes_it() {
    let mut scene = tether_scene();
    grant_tether(&mut scene, NOON);
    let effect = tether_effect(Some(crate::modules::Action::EcmBurst { range: 5_000.0, strength: [1.0; 4] }));
    let module_id = effect.module_id;
    let started = scene.activate(SESSION, effect, NOON);
    assert_eq!(tether_changes(&started), [(SESSION, STRUCTURE, 0, false)]);
    scene.stop_module(SESSION, module_id, NOON);
    assert!(scene.tick_tethers(NOON).is_empty(), "the old grant cannot race the host's weapons timer");
    assert!(!scene.is_tethered(spec().ship_id, NOON));
    assert_eq!(tether_changes(&grant_tether(&mut scene, NOON)), [(SESSION, 0, STRUCTURE, false)]);
}

// ── wormhole ends (protocol 63) ─────────────────────────────────────────────

const WORMHOLE_END: i64 = 1_050_000_001;
const FAR_END: i64 = 1_050_000_002;

fn wormhole_placement(at: Vec3, far: Vec3, far_radius: f64) -> crate::link::WormholePlacement {
    crate::link::WormholePlacement {
        wormhole_id: WORMHOLE_END,
        solar_system_id: 30_000_001,
        name: "Wormhole E004".to_string(),
        type_id: 34_134,
        group_id: 988,
        position: [at.x, at.y, at.z],
        radius: 3_000.0,
        destination_system_id: OTHER_SYSTEM,
        destination_end: FAR_END,
        destination_class: 2,
        nebula_type_id: 7_654,
        wormhole_age: 1,
        wormhole_size: 0.7,
        max_ship_jump_mass_category: 3,
        destination_position: [far.x, far.y, far.z],
        destination_radius: far_radius,
        max_jump_mass: 62_000_000.0,
    }
}

#[test]
fn a_wormhole_slim_item_has_the_client_fields_for_its_destination_age_size_and_ship_limit() {
    let mut scene = scene_by_a_gate();
    scene.place_wormhole(wormhole_placement(Vec3::new(5.0e8, 0.0, 0.0), Vec3::ZERO, 5_000.0), NOON);
    let index = scene.wormhole_index(WORMHOLE_END).unwrap();
    let entries = crate::slim::body_entries(&scene.system, &scene.system.bodies[index]);
    let field = |key: &str| entries.iter().find(|(name, _)| *name == key).map(|(_, value)| value.clone());

    assert_eq!(field("otherSolarSystemClass"), Some(crate::wire::int(2)));
    assert!(field("nebulaType").is_some(), "client wormhole.py reads slimItem.nebulaType");
    assert!(field("wormholeAge").is_some(), "client info window reads slimItem.wormholeAge");
    assert!(field("wormholeSize").is_some(), "client info window reads slimItem.wormholeSize");
    assert_eq!(
        field("isDestTriglavian"),
        Some(eve_marshal::Value::Bool(false)),
        "the client graphic reads it"
    );
    assert!(field("maxShipJumpMass").is_some(), "client info window reads slimItem.maxShipJumpMass");
}

#[test]
fn host_age_and_mass_state_changes_refresh_both_fields_in_the_wormhole_slim_item() {
    let mut scene = scene_by_a_gate();
    scene.bind(SESSION, NOON);
    scene.place_wormhole(wormhole_placement(Vec3::new(5.0e8, 0.0, 0.0), Vec3::ZERO, 5_000.0), NOON);

    let age = scene.set_wormhole_slim_field(
        WORMHOLE_END,
        "wormholeAge".into(),
        crate::link::SlimValue::Int(2),
        NOON + 1,
    );
    assert_eq!(age.len(), 1);
    assert_eq!(action_names(&age[0]), ["OnSlimItemChange"]);
    let size = scene.set_wormhole_slim_field(
        WORMHOLE_END,
        "wormholeSize".into(),
        crate::link::SlimValue::Real(0.4),
        NOON + 2,
    );
    assert_eq!(size.len(), 1);
    assert_eq!(action_names(&size[0]), ["OnSlimItemChange"]);

    let entries = crate::slim::body_entries(
        &scene.system,
        &scene.system.bodies[scene.wormhole_index(WORMHOLE_END).unwrap()],
    );
    let field = |key: &str| entries.iter().find(|(name, _)| *name == key).map(|(_, value)| value.clone());
    assert_eq!(field("wormholeAge"), Some(crate::wire::int(2)));
    assert_eq!(field("wormholeSize"), Some(eve_marshal::Value::Real(0.4)));
    assert!(
        scene
            .set_wormhole_slim_field(
                WORMHOLE_END,
                "wormholeAge".into(),
                crate::link::SlimValue::Int(2),
                NOON + 3
            )
            .is_empty()
    );
    assert!(
        scene
            .set_wormhole_slim_field(
                WORMHOLE_END,
                "wormholeSize".into(),
                crate::link::SlimValue::Real(1.5),
                NOON + 4
            )
            .is_empty()
    );
}

#[test]
fn a_wormhole_end_the_host_places_takes_a_ship_through_to_its_far_end_and_places_it_there() {
    let mut scene = scene_by_a_gate();
    let out = scene.ship(SESSION, NOON).unwrap().position;
    let far = Vec3::new(2.0e9, 1.0e8, 5.0e8);
    scene.place_wormhole(wormhole_placement(Vec3::new(out.x + 5_000.0, out.y, out.z), far, 5_000.0), NOON);
    assert!(scene.wormhole_index(WORMHOLE_END).is_some());

    let answer = scene.command(SESSION, jump(WORMHOLE_END, FAR_END), NOON);
    let (name, fx) = &actions_of(&answer[0])[0];
    assert_eq!(name, "OnSpecialFX");
    assert_eq!(&fx[2..5], &[id(WORMHOLE_END), int(2), text("effects.JumpOutWormhole")]);
    assert_eq!(fx[12], Value::List(vec![int(i64::from(OTHER_SYSTEM))]));
    match &answer[1] {
        Out::Jumping { destination_system, destination_gate, .. } => {
            assert_eq!((*destination_system, *destination_gate), (OTHER_SYSTEM, FAR_END));
        }
        other => panic!("expected a jump, got {other:?}"),
    }
    let later = NOON + seconds(6);
    let traveller = scene.due_jumps(later).0.pop().unwrap();
    assert_eq!(traveller.to_far_end, Some((far, 5_000.0)));

    let mut there = Scene::new(Arc::new(gated_systems().1));
    assert!(there.arrive(traveller, later).unwrap().is_empty());
    let bound = there.bind(SESSION, later);
    assert_eq!(cloak_mode_of(&set_state_buffer(&bound[2]), spec().ship_id), 2);
    let ship = there.ship(SESSION, later).unwrap();
    let (dx, dy, dz) = (ship.position.x - far.x, ship.position.y - far.y, ship.position.z - far.z);
    let distance = (dx * dx + dy * dy + dz * dz).sqrt();
    assert!(
        (distance - (5_000.0 + spec().radius + 12_000.0)).abs() < 1e-6,
        "the ship lands clear of the far end: {distance}"
    );
    // it faces the far end
    let facing = (-dx * ship.direction.x) + (-dy * ship.direction.y) + (-dz * ship.direction.z);
    assert!(facing > 0.0, "the ship faces the far end");
}

#[test]
fn wormhole_arrival_effect_reaches_nearby_observers_only_while_the_end_exists() {
    let far = Vec3::new(2.0e9, 1.0e8, 5.0e8);
    let traveller = || {
        let mut source = scene_by_a_gate();
        let at = source.ship(SESSION, NOON).unwrap().position;
        source.place_wormhole(wormhole_placement(Vec3::new(at.x + 5_000.0, at.y, at.z), far, 5_000.0), NOON);
        source.command(SESSION, jump(WORMHOLE_END, FAR_END), NOON);
        source.due_jumps(NOON + seconds(6)).0.pop().unwrap()
    };
    let mut destination = other_scene();
    let mut end = wormhole_placement(far, Vec3::ZERO, 3_000.0);
    end.wormhole_id = FAR_END;
    end.solar_system_id = OTHER_SYSTEM;
    destination.place_wormhole(end, NOON);
    let mut observer = spec();
    observer.ship_id += 100;
    observer.character_id += 100;
    observer.owner_id += 100;
    destination
        .enter_in_space(SESSION + 1, observer, [far.x + 20_000.0, far.y, far.z], [1.0, 0.0, 0.0], NOON)
        .unwrap();
    destination.bind(SESSION + 1, NOON);
    let out = destination.arrive(traveller(), NOON + seconds(6)).unwrap();
    assert_eq!(out.len(), 1);
    assert!(matches!(&out[0], Out::Notify { session, .. } if *session == SESSION + 1));
    let actions = full_actions_of(&out[0]);
    assert_eq!(actions[0].0, "OnSpecialFX");
    assert_eq!(actions[0].1[0], id(FAR_END));
    assert_eq!(actions[0].1[5], text("effects.WormholeActivity"));

    let mut missing = other_scene();
    assert!(missing.arrive(traveller(), NOON + seconds(6)).unwrap().is_empty());
}

#[test]
fn a_warp_to_a_wormhole_end_under_the_minimum_warp_distance_is_refused_and_one_beyond_it_ends_within_jump_range()
 {
    let mut scene = scene_by_a_gate();
    let out = scene.ship(SESSION, NOON).unwrap().position;
    // an end 50 km off is inside the 150 km minimum warp distance: refused, as the game refuses it
    scene.place_wormhole(
        wormhole_placement(Vec3::new(out.x + 50_000.0, out.y, out.z), Vec3::ZERO, 5_000.0),
        NOON,
    );
    let near =
        scene.command(SESSION, Command::WarpTo { target_id: WORMHOLE_END, range: 0.0 }, NOON + seconds(1));
    assert!(matches!(near.as_slice(), [Out::Refused { reason: "WARP_DISTANCE_TOO_CLOSE", .. }]), "{near:?}");
    scene.remove_wormhole(WORMHOLE_END, NOON);

    // an end 200,000 km off: the warp is made and ends within the jump range of the end, and the jump is accepted
    scene.place_wormhole(
        wormhole_placement(Vec3::new(out.x + 2.0e11, out.y, out.z), Vec3::ZERO, 5_000.0),
        NOON,
    );
    let told =
        scene.command(SESSION, Command::WarpTo { target_id: WORMHOLE_END, range: 0.0 }, NOON + seconds(1));
    assert_eq!(action_names(&told[0]), ["OnSpecialFX", "SetSpeedFraction", "WarpTo"], "{told:?}");
    let refused = scene.command(SESSION, jump(WORMHOLE_END, FAR_END), NOON + seconds(1));
    assert!(matches!(refused.as_slice(), [Out::Refused { reason: "IN_WARP", .. }]), "{refused:?}");
    let mut t = NOON + seconds(1);
    while t < NOON + seconds(300) {
        t += 2_500_000;
        scene.poll(t);
    }
    let ship = scene.ship(SESSION, t).unwrap().clone();
    assert!(!matches!(ship.course, Course::Warp { .. }), "the warp is over: {:?}", ship.course);
    let end = scene.system().body(WORMHOLE_END).unwrap();
    let surface = crate::gate::surface_distance(end, ship.position, ship.spec.radius);
    assert!(surface <= crate::gate::JUMP_RANGE, "{surface} m off the wormhole's surface");
    let jumped = scene.command(SESSION, jump(WORMHOLE_END, FAR_END), t + seconds(1));
    assert!(matches!(jumped[1], Out::Jumping { .. }), "{jumped:?}");
}

#[test]
fn a_wormhole_end_inside_a_star_is_placed_outside_it_on_its_bearing() {
    // the host places an end 50 km from its system's centre; in this system the star's body (5e8 m) holds that point
    let mut star_system = (*system()).clone();
    star_system.bodies.push(Body {
        id: 40_000_900,
        type_id: 6_000,
        group_id: 6,
        category_id: 2,
        owner_id: 0,
        name: "Test Star".to_string(),
        kind: BodyKind::Star,
        position: Vec3::ZERO,
        radius: 5.0e8,
        graphic_id: None,
        detail: Detail::None,
    });
    let mut scene = Scene::new(Arc::new(star_system));
    scene.place_wormhole(wormhole_placement(Vec3::new(50_000.0, 0.0, 0.0), Vec3::ZERO, 5_000.0), NOON);
    let placed = scene.system().body(WORMHOLE_END).unwrap().position;
    let distance = (placed.x * placed.x + placed.y * placed.y + placed.z * placed.z).sqrt();
    assert!(distance >= 5.0e8 + 3_000.0 + 50_000.0 - 1e-3, "{distance} m from the star's centre");
    assert!(placed.x > 0.0 && placed.y.abs() < 1e-6 && placed.z.abs() < 1e-6, "on its bearing: {placed:?}");
}

#[test]
fn a_wormhole_end_out_of_reach_refuses_the_jump_and_a_removed_one_is_not_found() {
    let mut scene = scene_by_a_gate();
    let out = scene.ship(SESSION, NOON).unwrap().position;
    scene.place_wormhole(
        wormhole_placement(Vec3::new(out.x + 60_000.0, out.y, out.z), Vec3::ZERO, 5_000.0),
        NOON,
    );
    assert_eq!(refusal(&scene.command(SESSION, jump(WORMHOLE_END, FAR_END), NOON)), "TOO_FAR_FROM_STARGATE");

    scene.remove_wormhole(WORMHOLE_END, NOON);
    assert!(scene.wormhole_index(WORMHOLE_END).is_none());
    assert_eq!(refusal(&scene.command(SESSION, jump(WORMHOLE_END, FAR_END), NOON)), "STARGATE_NOT_FOUND");
}

#[test]
fn a_relocation_puts_the_ship_at_the_station_anchor_facing_it() {
    let mut scene = Scene::new(system());
    scene.enter_at_anchor(SESSION, spec(), NOON).unwrap();
    assert!(scene.pilots[&SESSION].jumped_in);
    // the station is 1 000 m across: the ship is put past its surface by its own radius and the 5 000 m clearance, on the x axis, facing the station
    let at = scene.ship(SESSION, NOON).unwrap();
    assert_eq!(at.position.x, 1_000_000.0 + 1_000.0 + spec().radius + 5_000.0);
    assert_eq!((at.position.y, at.position.z), (0.0, 0.0));
    assert_eq!(at.direction.x, -1.0);
}

#[test]
fn a_relocation_anchors_at_the_first_stargate_of_the_system_before_its_station() {
    let (here, _) = gated_systems();
    let mut scene = Scene::new(Arc::new(here));
    scene.enter_at_anchor(SESSION, spec(), NOON).unwrap();
    // the near gate is 6 000 m in radius: the ship is past its surface by its own radius and the clearance
    let gate = scene.system.body(NEAR_GATE).unwrap().position;
    let at = scene.ship(SESSION, NOON).unwrap();
    assert_eq!(at.position.x, gate.x + 6_000.0 + spec().radius + 5_000.0);
    assert_eq!((at.position.y, at.position.z), (gate.y, gate.z));
}

fn replay_hash(scene: &Scene, outputs: &[Out]) -> u64 {
    let mut hash = 0xcbf2_9ce4_8422_2325u64;
    let mut add = |bytes: &[u8]| {
        for byte in bytes {
            hash ^= u64::from(*byte);
            hash = hash.wrapping_mul(0x0000_0100_0000_01b3);
        }
    };
    for (session, pilot) in &scene.pilots {
        add(&session.to_le_bytes());
        for value in [
            pilot.ship.position.x,
            pilot.ship.position.y,
            pilot.ship.position.z,
            pilot.ship.velocity.x,
            pilot.ship.velocity.y,
            pilot.ship.velocity.z,
            pilot.ship.direction.x,
            pilot.ship.direction.y,
            pilot.ship.direction.z,
            pilot.ship.speed_fraction,
        ] {
            add(&value.to_bits().to_le_bytes());
        }
        add(&pilot.settled_at.to_le_bytes());
        add(format!("{:?}{:?}", pilot.ship.course, pilot.flight).as_bytes());
    }
    add(&scene.next_stamp.to_le_bytes());
    add(format!("{outputs:?}{:?}", scene.backlog).as_bytes());
    hash
}

fn run_recorded_ticks(recording: &[(i64, Command)]) -> u64 {
    let mut scene = scene();
    let mut output = Vec::new();
    for (at, command) in recording {
        output.extend(scene.command(SESSION, *command, *at));
        output.extend(scene.poll(*at + 2_500_000));
    }
    replay_hash(&scene, &output)
}

#[test]
fn recorded_tick_inputs_replay_to_the_same_state_hash() {
    let mut state = 0x9e37_79b9_7f4a_7c15u64;
    let mut recording = Vec::new();
    for tick in 0..512i64 {
        state ^= state << 13;
        state ^= state >> 7;
        state ^= state << 17;
        let x = ((state & 0xffff) as f64 / 32767.5) - 1.0;
        let y = (((state >> 16) & 0xffff) as f64 / 32767.5) - 1.0;
        let z = (((state >> 32) & 0xffff) as f64 / 32767.5) - 1.0;
        let command = if tick % 3 == 0 {
            Command::SetSpeedFraction(((state >> 48) as f64) / u16::MAX as f64)
        } else {
            Command::GotoDirection(Vec3::new(x, y, z))
        };
        recording.push((NOON + tick * 5_000_000, command));
    }

    assert_eq!(run_recorded_ticks(&recording), run_recorded_ticks(&recording));
}

#[test]
fn movement_warp_and_collision_invariants_hold_over_deterministic_inputs() {
    let mut state = 0xd1b5_4a32_d192_ed03u64;
    for case in 0..96 {
        state = state.wrapping_mul(6_364_136_223_846_793_005).wrapping_add(1);
        let components = [
            ((state & 0xffff) as f64 / 32767.5) - 1.0,
            (((state >> 16) & 0xffff) as f64 / 32767.5) - 1.0,
            (((state >> 32) & 0xffff) as f64 / 32767.5) - 1.0,
        ];
        let mut moving = scene();
        moving.command(
            SESSION,
            Command::GotoDirection(Vec3::new(components[0], components[1], components[2])),
            NOON,
        );
        moving.command(SESSION, Command::SetSpeedFraction((case as f64) / 95.0), NOON);
        moving.settle_all(NOON + seconds(30));
        let ship = &moving.pilots[&SESSION].ship;
        assert!(ship.position.x.is_finite() && ship.position.y.is_finite() && ship.position.z.is_finite());
        assert!(ship.velocity.x.is_finite() && ship.velocity.y.is_finite() && ship.velocity.z.is_finite());
        assert!((0.0..=1.0).contains(&ship.speed_fraction));
        assert!(speed(ship) <= ship.spec.max_velocity + 1e-6);

        let mut warping = scene();
        let destination = Vec3::new(5_000_000.0 + case as f64 * 10_000.0, 2_000_000.0, -1_000_000.0);
        let response =
            warping.command(SESSION, Command::WarpToPoint { destination, range: case as f64 * 100.0 }, NOON);
        assert!(matches!(response.last(), Some(Out::Accepted { command: 21, .. })));
        assert!(matches!(
            warping.pilots[&SESSION].ship.course,
            Course::Warp { raw_destination, stop_distance, total_distance, .. }
                if distance_between(raw_destination, destination) <= 2_500.0
                    && stop_distance == case as f64 * 100.0
                    && total_distance >= crate::warp::MINIMUM_WARP_DISTANCE
        ));

        let mut colliding = scene();
        let other = add_other_ship(&mut colliding);
        let offset = (case as f64) - 48.0;
        colliding.pilots.get_mut(&SESSION).unwrap().ship.position = Vec3::new(offset, 0.0, 0.0);
        colliding.pilots.get_mut(&other).unwrap().ship.position = Vec3::new(-offset, 0.0, 0.0);
        colliding.settle_all(NOON);
        let first = &colliding.pilots[&SESSION].ship;
        let second = &colliding.pilots[&other].ship;
        let separation = (second.position.x - first.position.x)
            .hypot(second.position.y - first.position.y)
            .hypot(second.position.z - first.position.z);
        assert!(separation >= first.spec.radius + second.spec.radius - 1e-6, "case {case}: {separation}");
    }
}

#[test]
fn polling_a_retained_structure_scene_with_stationary_sentries() {
    let mut system = (*system()).clone();
    system.security = 0.9;
    for index in 0..64 {
        system.bodies.push(gate(
            50_001_000 + index,
            Vec3::new(1.0e8 * (index + 1) as f64, 0.0, 0.0),
            6_000.0,
            (OTHER_SYSTEM, ARRIVAL_GATE),
            None,
        ));
    }
    let mut scene = Scene::new(Arc::new(system));
    scene.undock(SESSION, spec(), STATION, NOON).unwrap();
    let mut placement = structure_placement(&scene, NOON);
    placement.position = [0.0, 1.0e10, 0.0];
    scene.place_structure(placement, NOON);
    scene.poll(NOON);
    scene.leave(SESSION, Departure::LoggedOff, NOON).unwrap();
    assert!(!scene.is_empty());
    let sentries = scene.npc_sessions();
    assert!(sentries.len() >= 512);

    // Exercise the overlap pass too: a stationary pair that overlaps still needs to separate.
    let (a, b) = (sentries[0], sentries[1]);
    scene.pilots.get_mut(&a).unwrap().ship.position = scene.pilots[&b].ship.position;
    scene.poll(NOON + SECOND);
    assert_ne!(scene.pilots[&a].ship.position, scene.pilots[&b].ship.position);

    let started = std::time::Instant::now();
    for tick in 1..=32 {
        let out = scene.poll(NOON + SECOND + tick * (SECOND / 4));
        assert!(out.is_empty());
    }
    eprintln!("32 polls with {} stationary sentries: {:?}", sentries.len(), started.elapsed());
}

#[test]
fn a_long_tick_soak_does_not_retain_per_tick_scene_state() {
    let mut scene = scene();
    scene.command(SESSION, Command::Stop, NOON);
    let retained_state = |scene: &Scene| {
        [
            scene.pilots.len(),
            scene.boxes.len(),
            scene.boxes.capacity(),
            scene.backlog.len(),
            scene.aggressions.len(),
            scene.missiles.len(),
            scene.dots.len(),
            scene.deployables.len(),
            scene.bomb_impacts.len(),
            scene.drones.len(),
            scene.drone_threats.len(),
            usize::from(scene.brains.is_some()),
            scene.wrecks.len(),
            scene.abyssal_traces.len(),
            scene.asteroids.len(),
            scene.destroyed.len(),
            scene.widowed.len(),
            scene.unpiloted.len(),
            scene.controlled_structures.len(),
            scene.control_lease_generations.len(),
            scene.sim_damageable_entities.len(),
            scene.structure_health.len(),
            scene.structure_modules.len(),
            scene.abyssal_npc_spawn_receipts.len(),
            scene.abyssal_npc_spawn_receipts.capacity(),
            scene.abyssal_participant_deaths.len(),
            scene.abyssal_participant_deaths.capacity(),
            scene.abyssal_reward_caches.len(),
            scene.abyssal_reward_caches.capacity(),
            scene.abyssal_loot_receipts.len(),
            scene.abyssal_loot_receipts.capacity(),
            scene.abyssal_environment_objects.len(),
            scene.abyssal_field_memberships.len(),
            usize::from(scene.abyssal_boundary_at.is_some()),
            scene.abyssal_boundary_exposure_ms.len(),
            scene.abyssal_boundary_exposure_ms.capacity(),
        ]
    };
    let baseline = retained_state(&scene);
    for tick in 1..=100_000i64 {
        scene.poll(NOON + tick * 2_500_000);
    }
    assert_eq!(baseline, retained_state(&scene));
    assert!(scene.pilots[&SESSION].ship.position.x.is_finite());
}

#[test]
fn ship_transitions_preserve_the_clients_object_views() {
    let expected = [
        BTreeSet::from([11_i64, 31, 41]),
        BTreeSet::from([12_i64, 32, 42]),
        BTreeSet::from([13_i64, 33, 43]),
    ];
    for bound in [false, true] {
        for departure in
            [Some(Departure::Ejected), Some(Departure::Boarded), Some(Departure::CombatLogoff), None]
        {
            let mut scene = Scene::new(system());
            let hull = spec();
            let position = [10_000.0, 0.0, 0.0];
            let direction = [1.0, 0.0, 0.0];
            scene.enter_in_space(SESSION, hull.clone(), position, direction, NOON).unwrap();
            if bound {
                scene.bind(SESSION, NOON);
            }
            let pilot = scene.pilots.get_mut(&SESSION).unwrap();
            pilot.sees_wrecks = expected[0].clone();
            pilot.sees_abyssal_traces = expected[1].clone();
            pilot.sees_asteroids = expected[2].clone();
            if let Some(why) = departure {
                scene.leave(SESSION, why, NOON).unwrap();
                let abandoned = &scene.pilots[&scene.unpiloted[&hull.ship_id]];
                assert!(!abandoned.bound);
                assert!(abandoned.sees_wrecks.is_empty());
                assert!(abandoned.sees_abyssal_traces.is_empty());
                assert!(abandoned.sees_asteroids.is_empty());
                if !bound || why == Departure::CombatLogoff {
                    assert!(!scene.widowed.contains_key(&SESSION));
                    continue;
                }
            } else {
                scene.destroy(SESSION, None, NOON);
            }
            let widow = &scene.widowed[&SESSION];
            assert_eq!(widow.bound, bound);
            assert_eq!(&widow.sees_wrecks, &expected[0]);
            assert_eq!(&widow.sees_abyssal_traces, &expected[1]);
            assert_eq!(&widow.sees_asteroids, &expected[2]);
            let replacement = ShipSpec { ship_id: hull.ship_id + 200, ..hull };
            scene
                .respawn(SESSION, replacement, Vec3::new(10_000.0, 0.0, 0.0), Vec3::new(1.0, 0.0, 0.0), NOON)
                .unwrap();
            let pilot = &scene.pilots[&SESSION];
            assert_eq!(pilot.bound, bound);
            assert_eq!(&pilot.sees_wrecks, &expected[0]);
            assert_eq!(&pilot.sees_abyssal_traces, &expected[1]);
            assert_eq!(&pilot.sees_asteroids, &expected[2]);
        }
    }
}

#[test]
fn every_new_resident_wakes_a_dormant_drone_scene_once() {
    use crate::drones::{DroneFlight, DroneWorkProfile};

    // Supply both the arrival system's gates and a station, and retain an idle,
    // unarmed drone through a real departure rather than fabricating dormancy.
    fn dormant() -> (Scene, SessionId) {
        let mut world = gated_systems().1;
        world.bodies.push(system().body(STATION).unwrap().clone());
        let mut scene = Scene::new(Arc::new(world));
        let mut owner = spec();
        owner.ship_id += 100;
        owner.character_id += 100;
        owner.owner_id = owner.character_id;
        let owner_session = SESSION + 20;
        scene.enter_in_space(owner_session, owner, [0.0; 3], [1.0, 0.0, 0.0], NOON).unwrap();

        let mut drone = spec();
        drone.ship_id += 200;
        drone.character_id = 0;
        drone.type_id = 2454;
        drone.category_id = 18;
        drone.modules.clear();
        let (drone_session, _) = scene
            .launch_drone(
                owner_session,
                drone,
                DroneFlight {
                    weapon: None,
                    graphic_id: 1_099,
                    orbit_distance: 700.0,
                    attack_range: 0.0,
                    cruise_fraction: 0.0,
                    work: DroneWorkProfile::default(),
                    effect: None,
                },
                NOON,
            )
            .unwrap();
        scene.leave(owner_session, Departure::Docked, NOON).unwrap();
        assert!(scene.kept_only_for_drones());
        assert_eq!(scene.dormant_since, Some(NOON));
        (scene, drone_session)
    }

    for entry in ["space", "undock", "resident", "gate", "field", "restore"] {
        let (mut destination, drone_session) = dormant();
        let now = NOON + seconds(60);
        let pose = [10_000.0, 0.0, 0.0];
        let direction = [1.0, 0.0, 0.0];
        let original = destination.pilots[&drone_session].ship.position;
        match entry {
            "space" => {
                destination.enter_in_space(SESSION, spec(), pose, direction, now).unwrap();
            }
            "undock" => {
                assert!(destination.undock(SESSION, spec(), -1, now).is_err());
                assert_eq!(destination.dormant_since, Some(NOON));
                assert_eq!(destination.pilots[&drone_session].settled_at, NOON);
                destination.undock(SESSION, spec(), STATION, now).unwrap();
            }
            "resident" => {
                let mut source = Scene::new(system());
                source.enter_in_space(SESSION, spec(), pose, direction, NOON).unwrap();
                let hull = spec().ship_id;
                assert!(source.move_public_participant_to(
                    &mut destination, SESSION, hull + 1, pose, direction, now,
                ).is_err());
                assert_eq!(destination.dormant_since, Some(NOON));
                assert_eq!(destination.pilots[&drone_session].settled_at, NOON);
                source
                    .move_public_participant_to(&mut destination, SESSION, hull, pose, direction, now)
                    .unwrap();
            }
            "gate" | "field" => {
                let mut source = scene_by_a_gate();
                let traveller = jumped(&mut source);
                let mut invalid = traveller.clone();
                invalid.to_gate = -1;
                assert!(destination.arrive(invalid, now).is_err());
                assert_eq!(destination.dormant_since, Some(NOON));
                assert_eq!(destination.pilots[&drone_session].settled_at, NOON);
                if entry == "field" {
                    let mut traveller = traveller;
                    traveller.to_field = Some(CYNO_FIELD);
                    assert!(destination.arrive(traveller.clone(), now).is_err());
                    assert_eq!(destination.dormant_since, Some(NOON));
                    lit_field_in(&mut destination, Vec3::new(100_000.0, 0.0, 0.0), now);
                    destination.arrive(traveller, now).unwrap();
                } else {
                    destination.arrive(traveller, now).unwrap();
                }
            }
            "restore" => {
                let mut source = scene_by_a_gate();
                destination.restore(jumped(&mut source), now);
            }
            _ => unreachable!(),
        }
        assert_eq!(destination.dormant_since, None, "{entry}");
        assert!(destination.contains(SESSION), "{entry}");
        assert_eq!(destination.pilots[&drone_session].settled_at, now, "{entry}");
        assert_eq!(destination.pilots[&drone_session].ship.position, original, "{entry}");

        // A later successful arrival cannot erase NPCs created after the wake.
        let (npc, _) = destination.spawn_npc(
            crate::brains::rat_tests::rat_spec(),
            crate::ship::NpcIdentity::default(),
            crate::npc::NpcPlace::at_rest(Vec3::new(500_000.0, 0.0, 0.0)),
            now,
        );
        let mut later = spec();
        later.ship_id += 300;
        later.character_id += 300;
        later.owner_id = later.character_id;
        destination.enter_in_space(SESSION + 1, later, pose, direction, now + SECOND).unwrap();
        assert!(destination.contains(npc), "second entry removed the live NPC after {entry}");
        assert_eq!(destination.dormant_since, None, "{entry}");
    }
}
