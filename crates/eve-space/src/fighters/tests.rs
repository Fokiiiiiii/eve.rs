use eve_destiny::Kind;
use eve_marshal::Value;

use super::*;
use crate::brains::rat_tests::{
    LATER, PLAYER, RAT_SHIP, SECOND, actions_named, notified, place_near, rat_identity, rat_spec, run,
    scene_with_a_player,
};
use crate::missiles::Blast;
use crate::modules::{Action, Effect};

const SQUADRON_SHIP: i64 = 9_988_400_004_100;

/// A light fighter of a squadron of six (Templar I's class and graphic), as a ship of its own.
fn squadron() -> ShipSpec {
    let mut squadron = crate::scene::tests::spec();
    squadron.ship_id = SQUADRON_SHIP;
    squadron.character_id = 0;
    squadron.type_id = 23_055;
    squadron.group_id = 1_652;
    squadron.category_id = 87;
    squadron.name = "Templar I".to_string();
    squadron.radius = 6.0;
    squadron.mass = 1_000.0;
    squadron.max_velocity = 800.0;
    squadron.agility = 100.0;
    squadron.modules = Vec::new();
    squadron
}

/// The pilot's squadron launched beside its ship at a cruise of half its top speed.
fn launched() -> (Scene, SessionId, Vec<Out>) {
    let mut scene = scene_with_a_player();
    let (squadron, told) = scene.launch_fighter(PLAYER, squadron(), 1_200, 0.5, 6, LATER).unwrap();
    (scene, squadron, told)
}

fn results_of(told: &[Out]) -> Vec<(i64, Option<&'static str>)> {
    told.iter()
        .find_map(|out| match out {
            Out::FighterResults { results, .. } => Some(results.clone()),
            _ => None,
        })
        .unwrap_or_default()
}

fn add_balls_buffer(told: &[Out], wanted_id: i64) -> Vec<u8> {
    for out in told {
        let Out::Notify { name: "DoDestinyUpdate", args, .. } = out else { continue };
        let Some(Value::List(actions)) = args.first() else { continue };
        for action in actions {
            let Value::Tuple(action) = action else { continue };
            let Some(Value::Tuple(inner)) = action.get(1) else { continue };
            if !matches!(inner.first(), Some(Value::Str(name)) if name == "AddBalls2") {
                continue;
            }
            let Some(Value::Tuple(arguments)) = inner.get(1) else { continue };
            let Some(Value::Tuple(add_balls)) = arguments.first() else { continue };
            let Some(Value::Buffer(buffer)) = add_balls.first() else { continue };
            if buffer.len() > 5 + 8 + 1 + 4 + 24
                && i64::from_le_bytes(buffer[5..13].try_into().expect("ball id")) == wanted_id
            {
                return buffer.to_vec();
            }
        }
    }
    panic!("no AddBalls2 record for item {wanted_id} in {told:?}");
}

fn structure_flight() -> (Scene, SessionId, i64, Vec<Out>) {
    let mut scene = scene_with_a_player();
    let mut placement = crate::scene::tests::structure_placement(&scene, LATER);
    let home = placement.structure_id;
    placement.status.upkeep_state = 1;
    scene.place_structure(placement, LATER);
    let system = scene.solar_system_id();
    let character = scene.pilots[&PLAYER].ship.spec.character_id;
    scene.control_structure(PLAYER, system, home, character, true, 1, LATER);
    scene.bind(PLAYER, LATER);
    assert!(!scene.pilots.contains_key(&PLAYER));
    let mut spec = squadron();
    spec.owner_id = 98_000_001;
    let (flight, told) = scene.launch_fighter(PLAYER, spec, 1_200, 0.5, 6, LATER).unwrap();
    (scene, flight, home, told)
}

#[test]
fn non_finite_fighter_points_leave_the_existing_course_and_task_unchanged() {
    let (mut scene, fighter, _) = launched();
    scene.drones.get_mut(&fighter).unwrap().task = Task::Bay;
    let course = scene.pilots[&fighter].ship.course;
    for coordinate in [f64::NAN, f64::INFINITY, f64::NEG_INFINITY] {
        for axis in 0..3 {
            let mut point = [10.0, 20.0, 30.0];
            point[axis] = coordinate;
            let out = scene.fighter_order(PLAYER, &[SQUADRON_SHIP], FighterOrder::GotoPoint { point }, LATER);
            assert!(
                matches!(&out[..], [Out::FighterResults { session: PLAYER, command: 6, results }] if results.is_empty())
            );
            assert_eq!(scene.pilots[&fighter].ship.course, course);
            assert!(matches!(scene.drones[&fighter].task, Task::Bay));
        }
    }
    let valid = scene.fighter_order(
        PLAYER,
        &[SQUADRON_SHIP],
        FighterOrder::GotoPoint { point: [10.0, 20.0, 30.0] },
        LATER,
    );
    assert_eq!(results_of(&valid), [(SQUADRON_SHIP, None)]);
    assert!(matches!(scene.pilots[&fighter].ship.course, Course::GotoPoint { .. }));
}

#[test]
fn structure_fighter_launch_orbit_and_recall_use_the_structure_surface() {
    let (mut scene, flight, home, told) = structure_flight();
    let body = scene.structure_body(home).unwrap();
    let ship = &scene.pilots[&flight].ship;
    assert_eq!(ship.position.z - body.position.z, body.radius + 75.0);
    assert!(matches!(ship.course, Course::Orbit { target, .. } if target == home));
    let told: Vec<_> = told.into_iter().filter(|out| out.session() == PLAYER).collect();
    assert_eq!(crate::crowd::tests::added_ships(&told[0]), [SQUADRON_SHIP]);
    assert!(!actions_named(&told, "Orbit").is_empty());
    assert!(notified(&told, "OnDroneStateChange").is_empty());

    let orbit = scene.fighter_order(
        PLAYER,
        &[SQUADRON_SHIP],
        FighterOrder::Orbit { target: home, distance: 1_500.0 },
        LATER,
    );
    assert_eq!(results_of(&orbit), [(SQUADRON_SHIP, None)]);
    let order = scene.fighter_order(PLAYER, &[SQUADRON_SHIP], FighterOrder::Recall, LATER);
    assert_eq!(results_of(&order), [(SQUADRON_SHIP, None)]);
    let landed = scene.advance_drones(LATER);
    assert!(
        landed
            .iter()
            .any(|out| matches!(out, Out::FighterLanded { session: PLAYER, fighter_id: SQUADRON_SHIP }))
    );
    assert!(scene.session_of(SQUADRON_SHIP).is_none());
}

#[test]
fn structure_fighter_takeover_recovers_nearby_flights_and_reattaches_existing_distant_flights() {
    let (mut scene, flight, home, _) = structure_flight();
    let mut near = squadron();
    near.ship_id += 1;
    near.owner_id = 98_000_001;
    scene.launch_fighter(PLAYER, near.clone(), 1_200, 0.5, 6, LATER).unwrap();
    scene.pilots.get_mut(&flight).unwrap().ship.position.z += 25_000.0;
    const NEW_PILOT: SessionId = PLAYER + 2;
    let takeover = scene.control_structure(NEW_PILOT, scene.solar_system_id(), home, 99, true, 2, LATER);
    assert!(takeover.iter().any(|out| matches!(out,
        Out::FighterLanded { session: PLAYER, fighter_id } if *fighter_id == near.ship_id)));
    assert!(
        takeover.iter().any(|out| matches!(
            out,
            Out::FighterReleased { session: PLAYER, fighter_id: SQUADRON_SHIP, .. }
        ))
    );
    assert!(scene.session_of(near.ship_id).is_none());
    assert_eq!(scene.controller_of_drone(flight), Some(0));
    let refused = scene.fighter_order(PLAYER, &[SQUADRON_SHIP], FighterOrder::Recall, LATER);
    assert_eq!(results_of(&refused), [(SQUADRON_SHIP, Some(NOT_CONTROLLED))]);

    let spec = scene.pilots[&flight].ship.spec.clone();
    let (resumed, _) = scene.launch_fighter(NEW_PILOT, spec, 1_200, 0.5, 6, LATER).unwrap();
    assert_eq!(resumed, flight);
    assert_eq!(scene.controller_of_drone(flight), Some(NEW_PILOT));
    assert!(scene.fighter_home_gap(flight, NEW_PILOT).unwrap() > FIGHTER_RECOVERY_DISTANCE);
}

#[test]
fn structure_fighter_physical_removal_releases_the_squadron_instead_of_landing_it() {
    let (mut scene, flight, home, _) = structure_flight();
    let told = scene.remove_structure(home, LATER);
    assert!(
        told.iter().any(|out| matches!(
            out,
            Out::FighterReleased { session: PLAYER, fighter_id: SQUADRON_SHIP, .. }
        ))
    );
    assert_eq!(scene.session_of(SQUADRON_SHIP), Some(flight));
    assert_eq!(scene.controller_of_drone(flight), Some(0));
}

#[test]
fn structure_fighter_power_loss_lands_nearby_squadrons_and_blocks_launch_until_power_returns() {
    let (mut scene, _, home, _) = structure_flight();
    let mut spec = squadron();
    spec.owner_id = 98_000_001;
    let mut status = crate::scene::tests::structure_placement(&scene, LATER).status;
    status.upkeep_state = 2;
    let told = scene.set_structure_state(home, status.clone(), LATER);
    assert!(
        told.iter()
            .any(|out| matches!(out, Out::FighterLanded { session: PLAYER, fighter_id: SQUADRON_SHIP }))
    );
    assert!(matches!(scene.launch_fighter(PLAYER, spec.clone(), 1_200, 0.5, 6, LATER), Err(NOT_CONTROLLED)));
    status.upkeep_state = 1;
    scene.set_structure_state(home, status, LATER);
    assert!(scene.launch_fighter(PLAYER, spec, 1_200, 0.5, 6, LATER).is_ok());
}

#[test]
fn structure_fighter_disconnect_uses_the_structure_as_the_recovery_point() {
    let (mut scene, _, _, _) = structure_flight();
    let told = scene.leave(PLAYER, crate::scene::Departure::LoggedOff, LATER).unwrap();
    assert!(
        told.iter()
            .any(|out| matches!(out, Out::FighterLanded { session: PLAYER, fighter_id: SQUADRON_SHIP }))
    );
    assert!(scene.session_of(SQUADRON_SHIP).is_none());
}

#[test]
fn structure_fighter_scoop_measures_distance_from_the_structure_surface() {
    let (mut scene, flight, home, _) = structure_flight();
    let origin = scene.pilots[&flight].ship.position;
    let past_reach = scene.structure_body(home).unwrap().radius + FIGHTER_RECOVERY_DISTANCE + 100.0;
    let released = scene.fighter_order(PLAYER, &[SQUADRON_SHIP], FighterOrder::Abandon, LATER);
    assert_eq!(results_of(&released), [(SQUADRON_SHIP, None)]);
    scene.pilots.get_mut(&flight).unwrap().ship.position.z = past_reach;
    let too_far = scene.fighter_order(PLAYER, &[SQUADRON_SHIP], FighterOrder::Scoop, LATER);
    assert_eq!(results_of(&too_far), [(SQUADRON_SHIP, Some(TOO_FAR))]);
    scene.pilots.get_mut(&flight).unwrap().ship.position = origin;
    let scooped = scene.fighter_order(PLAYER, &[SQUADRON_SHIP], FighterOrder::Scoop, LATER);
    assert_eq!(results_of(&scooped), [(SQUADRON_SHIP, None)]);
    assert!(scene.session_of(SQUADRON_SHIP).is_none());
}

#[test]
fn structure_fighter_targeted_ability_uses_the_structures_lock() {
    let (mut scene, flight, home, _) = structure_flight();
    let mut hull = crate::scene::tests::spec();
    hull.ship_id = home;
    hull.max_target_range = 100_000.0;
    hull.max_locked_targets = 5;
    hull.scan_resolution = 1.0e9;
    scene.respec(PLAYER, hull, LATER);
    let origin = scene.pilots[&flight].ship.position;
    let mut rat = rat_spec();
    rat.ship_id = RAT_SHIP;
    scene.spawn_npc(
        rat,
        rat_identity(0.0),
        crate::npc::NpcPlace {
            position: eve_destiny::Vec3::new(origin.x, origin.y, origin.z + 500.0),
            velocity: eve_destiny::Vec3::ZERO,
            direction: eve_destiny::Vec3::new(0.0, 0.0, 1.0),
            speed_fraction: 0.0,
            course: Course::Stop,
        },
        LATER,
    );
    let effect = kamikaze(RAT_SHIP, 100.0, 50.0);
    let refused = scene.activate(flight, effect.clone(), LATER);
    assert!(refused.iter().any(|out| matches!(out, Out::Refused { reason: "TARGET_NOT_LOCKED", .. })));
    let locked = scene.target_order(PLAYER, crate::targeting::Order::Lock(RAT_SHIP), LATER);
    scene.poll(LATER + SECOND);
    assert!(scene.locked_by(PLAYER).contains(&RAT_SHIP), "{locked:?}");
    let fired = scene.activate(flight, effect, LATER + SECOND);
    assert!(fired.iter().any(|out| matches!(out, Out::Accepted { command: 17, .. })), "{fired:?}");
}

#[test]
fn a_squadron_launched_is_a_fighter_of_the_pilot_that_circles_its_ship_and_is_no_drone() {
    let (scene, squadron, told) = launched();
    let told: Vec<Out> = told.into_iter().filter(|out| out.session() == PLAYER).collect();
    assert!(scene.is_fighter(squadron));
    assert_eq!(scene.controller_of_drone(squadron), Some(PLAYER));
    assert_eq!(scene.pilots[&squadron].ship.ball().kind, Kind::Fighter);
    // the pilot hears of its squadron as it does of a ship that came into space, and it is circling its ship
    assert!(notified(&told, "OnDroneStateChange").is_empty());
    assert!(!actions_named(&told, "Orbit").is_empty());
    assert!(format!("{told:?}").contains("fighter.squadronSize"));
    let buffer = add_balls_buffer(&told, SQUADRON_SHIP);
    assert_eq!(buffer[0], 1, "AddBalls2 buffer kind");
    assert_eq!(buffer[42] & 0x08, 0, "fighter ball must not carry IS_INTERACTIVE");
}

#[test]
fn a_drone_order_is_refused_for_a_squadron_as_not_under_control() {
    let (mut scene, squadron, _) = launched();
    let told = scene.drone_command(
        PLAYER,
        &[SQUADRON_SHIP],
        crate::drones::DroneCommand::ReturnHome,
        LATER + SECOND,
    );
    let refused = told.iter().any(|out| {
        matches!(out, Out::DroneResults { results, .. } if results.as_slice() == [(SQUADRON_SHIP, Some(NOT_CONTROLLED))])
    });
    assert!(refused, "{told:?}");
    assert!(scene.is_fighter(squadron));
}

#[test]
fn an_orbit_order_circles_the_ship_it_names_and_a_follow_order_follows_it() {
    let (mut scene, squadron, _) = launched();
    let pilot_ship = scene.pilots[&PLAYER].ship.spec.ship_id;
    let told = scene.fighter_order(
        PLAYER,
        &[SQUADRON_SHIP],
        FighterOrder::Orbit { target: pilot_ship, distance: 800.0 },
        LATER + SECOND,
    );
    assert_eq!(results_of(&told), [(SQUADRON_SHIP, None)]);
    assert!(matches!(
        scene.pilots[&squadron].ship.course,
        Course::Orbit { target, distance } if target == pilot_ship && distance == 800.0
    ));
    let told = scene.fighter_order(
        PLAYER,
        &[SQUADRON_SHIP],
        FighterOrder::Follow { target: pilot_ship, range: 300.0 },
        LATER + 2 * SECOND,
    );
    assert_eq!(results_of(&told), [(SQUADRON_SHIP, None)]);
    assert!(matches!(
        scene.pilots[&squadron].ship.course,
        Course::Follow { target, range } if target == pilot_ship && range == 300.0
    ));
    assert_eq!(scene.pilots[&squadron].ship.speed_fraction, 0.5);
    assert!(actions_named(&told, "SetSpeedFraction").is_empty());
    // a target that is not in the scene is refused and the squadron keeps its course
    let told = scene.fighter_order(
        PLAYER,
        &[SQUADRON_SHIP],
        FighterOrder::Orbit { target: 42, distance: 800.0 },
        LATER + 3 * SECOND,
    );
    assert_eq!(results_of(&told), [(SQUADRON_SHIP, Some(NO_TARGET))]);
    assert!(matches!(scene.pilots[&squadron].ship.course, Course::Follow { .. }));
}

#[test]
fn a_squadron_can_orbit_and_follow_a_stargate() {
    use crate::scene::tests::{NEAR_GATE, gated_systems, set_test_system};

    let (mut scene, squadron, _) = launched();
    set_test_system(&mut scene, gated_systems().0);
    for (order, name) in [
        (FighterOrder::Orbit { target: NEAR_GATE, distance: 800.0 }, "Orbit"),
        (FighterOrder::Follow { target: NEAR_GATE, range: 300.0 }, "FollowBall"),
    ] {
        let told = scene.fighter_order(PLAYER, &[SQUADRON_SHIP], order, LATER + SECOND);
        assert_eq!(results_of(&told), [(SQUADRON_SHIP, None)]);
        assert!(!actions_named(&told, name).is_empty());
    }
    assert!(matches!(
        scene.pilots[&squadron].ship.course,
        Course::Follow { target: NEAR_GATE, range: 300.0 }
    ));
}

#[test]
fn a_recalled_squadron_lands_when_it_is_within_reach_of_its_ship_and_the_host_is_told() {
    let (mut scene, _squadron, _) = launched();
    let order = scene.fighter_order(PLAYER, &[SQUADRON_SHIP], FighterOrder::Recall, LATER + SECOND);
    assert_eq!(results_of(&order), [(SQUADRON_SHIP, None)]);
    let told = run(&mut scene, LATER + 2 * SECOND, 20);
    assert!(
        told.iter().any(|out| matches!(out, Out::FighterLanded { session, fighter_id } if *session == PLAYER && *fighter_id == SQUADRON_SHIP)),
        "{told:?}"
    );
    assert!(scene.session_of(SQUADRON_SHIP).is_none(), "a squadron that landed is out of the scene");
    assert!(
        !told.iter().any(|out| matches!(out, Out::DroneScooped { .. })),
        "a squadron is not scooped as a drone"
    );
}

#[test]
fn a_squadron_warps_back_on_recall_and_is_abandoned_when_its_carrier_dies() {
    let (mut scene, fighter, _) = launched();
    let position = scene.pilots[&PLAYER].ship.position;
    let ship = &mut scene.pilots.get_mut(&fighter).unwrap().ship;
    ship.position = eve_destiny::Vec3::new(position.x + 1_000_000.0, position.y, position.z);
    ship.velocity = eve_destiny::Vec3::ZERO;

    let recall = scene.fighter_order(PLAYER, &[SQUADRON_SHIP], FighterOrder::Recall, LATER);
    assert_eq!(results_of(&recall), [(SQUADRON_SHIP, None)]);
    let told = run(&mut scene, LATER + SECOND, 30);

    assert!(
        told.iter()
            .any(|out| matches!(out, Out::FighterLanded { session: PLAYER, fighter_id: SQUADRON_SHIP }))
    );
    assert!(!told.iter().any(|out| matches!(out, Out::FighterReleased { .. })));
    assert!(scene.session_of(SQUADRON_SHIP).is_none());

    let now = LATER + 32 * SECOND;
    let (fighter, _) = scene.launch_fighter(PLAYER, squadron(), 1_200, 0.5, 6, now).unwrap();
    let told = scene.destroy(PLAYER, None, now);
    let release = told
        .iter()
        .position(|out| {
            matches!(out, Out::FighterReleased { session: PLAYER, fighter_id: SQUADRON_SHIP, .. })
        })
        .expect("the fighter is abandoned during destruction");
    let death = told
        .iter()
        .position(|out| matches!(out, Out::Destroyed { session: PLAYER, .. }))
        .expect("the carrier is destroyed");
    assert!(release < death);
    assert_eq!(scene.controller_of_drone(fighter), Some(0));
}

#[test]
fn carrier_warp_preserves_control_but_dock_and_jump_release_the_squadron() {
    use crate::scene::Departure;

    let (mut scene, fighter, _) = launched();
    let mut destination = scene.pilots[&PLAYER].ship.position;
    destination.x += crate::warp::ONE_AU;
    scene.command(PLAYER, Command::WarpToPoint { destination, range: 0.0 }, LATER);
    let mut at = LATER;
    for _ in 0..15 {
        at += SECOND;
        scene.poll(at);
        if scene.pilots[&PLAYER].flight.as_ref().is_some_and(|flight| flight.is_warping()) {
            break;
        }
    }
    assert!(scene.pilots[&PLAYER].flight.as_ref().is_some_and(|flight| flight.is_warping()));
    assert_eq!(scene.controller_of_drone(fighter), Some(PLAYER));
    let mut next = squadron();
    next.ship_id += 1;
    assert!(matches!(scene.launch_fighter(PLAYER, next, 1_200, 0.5, 6, at), Err("IN_WARP")));

    for departure in [Departure::Docked, Departure::Jumped] {
        let (mut scene, fighter, _) = launched();
        let told = scene.leave(PLAYER, departure, LATER + SECOND).unwrap();
        assert_eq!(scene.controller_of_drone(fighter), Some(0));
        assert!(told.iter().any(|out| matches!(
            out,
            Out::FighterReleased { session: PLAYER, fighter_id: SQUADRON_SHIP, .. }
        )));
        assert!(!told.iter().any(|out| matches!(out, Out::FighterLanded { .. })));
    }
}

#[test]
fn a_squadron_sent_to_a_point_flies_there_and_is_told_the_point_as_the_reference_does() {
    let (mut scene, squadron, _) = launched();
    scene.poll(LATER + SECOND);
    let fighter = &mut scene.pilots.get_mut(&squadron).unwrap().ship;
    fighter.velocity = eve_destiny::Vec3::new(400.0, 0.0, 0.0);
    let start = fighter.position;
    let point = [start.x + 2_000.0, start.y, start.z];
    let order =
        scene.fighter_order(PLAYER, &[SQUADRON_SHIP], FighterOrder::GotoPoint { point }, LATER + SECOND);
    assert_eq!(results_of(&order), [(SQUADRON_SHIP, None)]);
    assert!(matches!(scene.pilots[&squadron].ship.course, Course::GotoPoint { .. }));
    let told: Vec<Out> = order.into_iter().filter(|out| out.session() == PLAYER).collect();
    assert!(!actions_named(&told, "GotoPoint").is_empty(), "{told:?}");
    let told = run(&mut scene, LATER + 2 * SECOND, 200);
    let at = scene.pilots[&squadron].ship.position;
    let apart = ((at.x - point[0]).powi(2) + (at.y - point[1]).powi(2) + (at.z - point[2]).powi(2)).sqrt();
    // 201 one-second steps, tau 0.1 s. From 400 m/s the first five cover 2 km;
    // the next coasts 40 m past the point before fourth-power braking brings it back.
    assert!((apart - 34.301_250).abs() < 1e-5, "{apart} m from the point, {told:?}");
    // a squadron sent to a point is not recalled or launched by it
    assert!(scene.is_fighter(squadron));
}

#[test]
fn tournament_fighter_sample_tracks_damage_on_same_scene_tick() {
    use crate::scene::tournament_metrics::Participant;
    let (mut scene, squadron, _) = launched();
    let player = &scene.pilots[&PLAYER].ship.spec;
    let roster = vec![Participant { character: player.character_id, ship: player.ship_id, team: 0 }];
    let controller_ship = player.ship_id;
    scene.tournament_metrics_register(91, 2, LATER + SECOND, LATER, roster.clone()).unwrap();
    let read = |scene: &mut Scene, at| {
        scene.tournament_metrics_sample(91, 2, LATER + SECOND, at, &roster).unwrap().pilots[0]
            .companions
            .iter()
            .find(|c| c.ship_id == SQUADRON_SHIP)
            .cloned()
    };
    let initial = read(&mut scene, LATER).unwrap();
    assert_eq!(
        (initial.ship_id, initial.type_id, initial.controller_ship_id, initial.members),
        (SQUADRON_SHIP, 23_055, controller_ship, Some(6))
    );
    let (_, whole) = scene.pilots[&squadron].ship.health.points_left(LATER);
    let member = whole / 6.0;
    let mut size = 6;
    for step in 1..=400 {
        let now = LATER + step * SECOND;
        let (_, hit) = scene.damage(SQUADRON_SHIP, [member * 0.5, 0.0, 0.0, 0.0], now);
        let sample = read(&mut scene, now);
        if hit.is_some_and(|h| h.destroyed) {
            assert_eq!(sample.unwrap().members, Some(0), "destroyed resident squadron is known empty");
            assert!(size < 6, "test must observe a live size change");
            return;
        }
        let current = scene.pilots[&squadron]
            .ship
            .npc
            .as_ref()
            .unwrap()
            .drone
            .as_ref()
            .unwrap()
            .squadron
            .unwrap()
            .told_size;
        assert_eq!(sample.unwrap().members, Some(current));
        size = current;
    }
    panic!("squadron was not destroyed");
}

#[test]
fn a_squadron_is_told_its_size_as_its_members_are_lost_and_is_destroyed_with_the_last() {
    let (mut scene, squadron, _) = launched();
    let (_, whole) = scene.pilots[&squadron].ship.health.points_left(LATER);
    let member = whole / 6.0;
    let mut last = 6;
    let mut sizes = Vec::new();
    let mut destroyed = None;
    for step in 1..=400 {
        let now = LATER + step * SECOND;
        let (told, hit) = scene.damage(SQUADRON_SHIP, [member * 0.5, 0.0, 0.0, 0.0], now);
        if told.iter().any(|out| matches!(out, Out::FighterSize { .. })) {
            assert!(!actions_named(&told, "OnSlimItemChange").is_empty());
        }
        sizes.extend(told.iter().filter_map(|out| match out {
            Out::FighterSize { fighter_id, size, .. } if *fighter_id == SQUADRON_SHIP => Some(*size),
            _ => None,
        }));
        if hit.is_some_and(|hit| hit.destroyed) {
            destroyed = Some(now);
            break;
        }
        // the squadron has as many members as it has points for, and never more than it had (a shield recharges, a member does not return)
        let (left, _) = scene.pilots[&squadron].ship.health.points_left(now);
        last = last.min(((left / member) - 1e-6).ceil() as i32);
        assert_eq!(
            scene.pilots[&squadron]
                .ship
                .npc
                .as_ref()
                .and_then(|npc| npc.drone.as_ref())
                .and_then(|link| link.squadron)
                .map(|s| s.told_size),
            Some(last),
            "at step {step}"
        );
    }
    assert!(destroyed.is_some(), "the last member was not lost");
    assert!(!sizes.is_empty(), "no size was told");
    assert!(
        sizes.windows(2).all(|pair| pair[0] > pair[1]),
        "a size is told once each time it falls: {sizes:?}"
    );
    assert!(sizes.iter().all(|size| (1..=5).contains(size)), "{sizes:?}");
    // and the destruction is told to the host, with no drone notices to the pilot
    let told = scene.destroy(squadron, None, destroyed.unwrap_or(LATER) + SECOND);
    assert!(
        told.iter().any(|out| matches!(out, Out::Destroyed { ship_id, .. } if *ship_id == SQUADRON_SHIP)),
        "{told:?}"
    );
    assert!(notified(&told, "OnDroneStateChange").is_empty(), "a squadron's destruction is no drone's");
}

#[test]
fn a_squadron_runs_an_ability_through_the_simulation_as_a_pilot_does() {
    let (mut scene, squadron, _) = launched();
    // a self buff of the squadron's own type (no capacitor: a squadron has none), started as the host sends any module effect
    let effect = crate::modules::Effect {
        rules: Default::default(),
        module_id: SQUADRON_SHIP * 8 + 1,
        module_type: 23_055,
        effect_id: 6_441,
        fx: "effects.MicroWarpDrive".to_string(),
        duration_ms: 20_000.0,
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
        burns_fuel: false,
    };
    let told = scene.activate(squadron, effect.clone(), LATER + SECOND);
    assert!(told.iter().any(|out| matches!(out, Out::Accepted { command: 17, .. })), "{told:?}");
    // the same ability is not started again while it runs
    let again = scene.activate(squadron, effect, LATER + 2 * SECOND);
    assert!(
        again.iter().any(
            |out| matches!(out, Out::Refused { command: 17, reason, .. } if *reason == "ALREADY_ACTIVE")
        ),
        "{again:?}"
    );
}

#[test]
fn a_nearby_pilot_can_scoop_a_squadron_from_another_ship_after_it_is_abandoned() {
    use crate::scene::tests::spec;

    let (mut scene, squadron, _) = launched();
    const RECOVERER: SessionId = PLAYER + 1;
    let mut ship = spec();
    ship.ship_id += 1;
    ship.character_id += 1;
    let position = scene.pilots[&squadron].ship.position;
    scene
        .enter_in_space(RECOVERER, ship, [position.x + 50.0, position.y, position.z], [1.0, 0.0, 0.0], LATER)
        .unwrap();
    scene.bind(RECOVERER, LATER);
    let refused = scene.fighter_order(RECOVERER, &[SQUADRON_SHIP], FighterOrder::Scoop, LATER + 1);
    assert_eq!(results_of(&refused), [(SQUADRON_SHIP, Some(NOT_ABANDONED))]);
    assert!(scene.is_fighter(squadron));

    let _ = scene.fighter_order(PLAYER, &[SQUADRON_SHIP], FighterOrder::Abandon, LATER + 2);
    let taken = scene.fighter_order(RECOVERER, &[SQUADRON_SHIP], FighterOrder::Scoop, LATER + 3);
    assert_eq!(results_of(&taken), [(SQUADRON_SHIP, None)]);
    assert!(scene.session_of(SQUADRON_SHIP).is_none(), "a squadron scooped is out of the scene");
    assert!(
        taken.iter().any(|out| matches!(out, Out::FighterLanded { session, .. } if *session == RECOVERER))
    );
}

#[test]
fn a_squadron_let_go_too_far_from_its_ship_is_not_scooped() {
    let (mut scene, squadron, _) = launched();
    let start = scene.pilots[&squadron].ship.position;
    let far = [start.x + 20_000.0, start.y, start.z];
    let _ =
        scene.fighter_order(PLAYER, &[SQUADRON_SHIP], FighterOrder::GotoPoint { point: far }, LATER + SECOND);
    let _ = run(&mut scene, LATER + 2 * SECOND, 400);
    let _ = scene.fighter_order(PLAYER, &[SQUADRON_SHIP], FighterOrder::Abandon, LATER + 500 * SECOND);
    let refused = scene.fighter_order(PLAYER, &[SQUADRON_SHIP], FighterOrder::Scoop, LATER + 501 * SECOND);
    assert_eq!(
        results_of(&refused),
        [(SQUADRON_SHIP, Some(TOO_FAR))],
        "{refused:?} at {:?}",
        scene.pilots[&squadron].ship.position
    );
    assert!(scene.is_fighter(squadron), "it stays in space");
}

#[test]
fn logoff_recovers_fighters_up_to_five_kilometres_between_surfaces() {
    for why in [crate::scene::Departure::LoggedOff, crate::scene::Departure::CombatLogoff] {
        for gap in [5_000.0, 5_001.0] {
            let (mut scene, fighter, _) = launched();
            let carrier = &scene.pilots[&PLAYER].ship;
            let mut position = carrier.position;
            position.x += carrier.spec.radius + scene.pilots[&fighter].ship.spec.radius + gap;
            scene.pilots.get_mut(&fighter).unwrap().ship.position = position;
            let out = scene.leave(PLAYER, why, LATER).unwrap();
            assert_eq!(out.iter().any(|o| matches!(o, Out::FighterLanded { .. })), gap == 5_000.0);
            assert_eq!(out.iter().any(|o| matches!(o, Out::FighterReleased { .. })), gap > 5_000.0);
        }
    }
}

#[test]
fn recall_keeps_mobility_until_landing_but_ends_the_attack_once() {
    let (mut scene, fighter, _) = launched();
    rat_at(&mut scene, 30_000.0);
    let attack = kamikaze(RAT_SHIP, 1.0, 1.0);
    let propulsion = crate::modules::tests::afterburner();
    let mobility = Effect {
        module_id: SQUADRON_SHIP * 8 + 1,
        action: None,
        on: propulsion.on,
        off: propulsion.off,
        ..kamikaze(0, 0.0, 0.0)
    };
    for ability in [attack.clone(), mobility.clone()] {
        let start = scene.activate(fighter, ability, LATER);
        assert!(matches!(start.first(), Some(Out::Accepted { command: 17, .. })), "{start:?}");
    }
    let recalled = scene.fighter_order(PLAYER, &[SQUADRON_SHIP], FighterOrder::Recall, LATER);
    let ended: Vec<_> = recalled
        .iter()
        .filter_map(|out| match out {
            Out::ModuleEnded { module_id, .. } => Some(*module_id),
            _ => None,
        })
        .collect();
    assert_eq!(ended, [attack.module_id]);
    assert_eq!(scene.pilots[&fighter].modules.running[0].effect.module_id, mobility.module_id);
    let landed = run(&mut scene, LATER + SECOND, 20);
    assert!(landed.iter().any(|o| matches!(o, Out::FighterLanded { .. })));
    assert!(
        !landed
            .iter()
            .any(|o| matches!(o, Out::ModuleEnded { module_id, .. } if *module_id == attack.module_id))
    );
}

#[test]
fn a_logoff_recovers_near_fighters_and_releases_far_ones() {
    for why in [crate::scene::Departure::LoggedOff, crate::scene::Departure::CombatLogoff] {
        let (mut scene, _squadron, _) = launched();
        let hull_id = scene.pilots[&PLAYER].ship.spec.ship_id;
        let told = scene.leave(PLAYER, why, LATER + SECOND).unwrap();
        assert!(
            told.iter().any(
                |out| matches!(out, Out::FighterLanded { fighter_id, .. } if *fighter_id == SQUADRON_SHIP)
            ),
            "{told:?} for {why:?}"
        );
        assert!(scene.session_of(SQUADRON_SHIP).is_none(), "a squadron that landed is out of the scene");
        assert_eq!(scene.unpiloted.contains_key(&hull_id), why == crate::scene::Departure::CombatLogoff);

        // beyond the recovery distance it is let go instead, and stays in space
        let (mut scene, squadron, _) = launched();
        let hull_id = scene.pilots[&PLAYER].ship.spec.ship_id;
        let start = scene.pilots[&squadron].ship.position;
        let far = [start.x + 20_000.0, start.y, start.z];
        let _ = scene.fighter_order(
            PLAYER,
            &[SQUADRON_SHIP],
            FighterOrder::GotoPoint { point: far },
            LATER + SECOND,
        );
        let _ = run(&mut scene, LATER + 2 * SECOND, 400);
        let at = LATER + 500 * SECOND;
        for slot in 0..3 {
            let ability = Effect {
                module_id: SQUADRON_SHIP * 8 + slot,
                action: None,
                repeat: 1_000,
                ..kamikaze(0, 0.0, 0.0)
            };
            let start = scene.activate(squadron, ability, at);
            assert!(matches!(start.first(), Some(Out::Accepted { command: 17, .. })));
        }
        let told = scene.leave(PLAYER, why, at).unwrap();
        let released = told.iter().position(|o| matches!(o, Out::FighterReleased { .. })).unwrap();
        assert_eq!(
            told[..released]
                .iter()
                .filter(|o| matches!(o, Out::ModuleEnded { session, .. } if *session == squadron))
                .count(),
            3
        );
        assert!(scene.pilots[&squadron].modules.running.is_empty());
        assert!(
            told.iter().any(
                |out| matches!(out, Out::FighterReleased { fighter_id, .. } if *fighter_id == SQUADRON_SHIP)
            ),
            "{told:?} for {why:?}"
        );
        assert!(scene.session_of(SQUADRON_SHIP).is_some(), "it stays in space");
        assert_eq!(scene.unpiloted.contains_key(&hull_id), why == crate::scene::Departure::CombatLogoff);
    }
}

#[test]
fn an_abandoned_squadron_stays_in_space_under_nobody_and_the_host_is_told_where_it_is() {
    let (mut scene, squadron, _) = launched();
    let told = scene.fighter_order(PLAYER, &[SQUADRON_SHIP], FighterOrder::Abandon, LATER + SECOND);
    assert!(
        told.iter().any(|out| matches!(out, Out::FighterReleased { session, fighter_id, .. } if *session == PLAYER && *fighter_id == SQUADRON_SHIP)),
        "{told:?}"
    );
    assert_ne!(scene.controller_of_drone(squadron), Some(PLAYER));
    assert!(scene.session_of(SQUADRON_SHIP).is_some(), "it is still in the scene");
    let refused = scene.fighter_order(PLAYER, &[SQUADRON_SHIP], FighterOrder::Stop, LATER + 2 * SECOND);
    assert_eq!(results_of(&refused), [(SQUADRON_SHIP, Some(NOT_CONTROLLED))]);
}

/// Every answer of the simulation from `from` for `seconds`, as the poll gives them (the squadron's own too).
fn poll_all(scene: &mut Scene, from: i64, seconds: i64) -> Vec<Out> {
    let mut told = Vec::new();
    let mut now = from;
    while now <= from + seconds * SECOND {
        told.extend(scene.poll(now));
        now += SECOND / 4;
    }
    told
}

/// A rat `metres` off the pilot's ship (the target the squadron is sent at).
fn rat_at(scene: &mut Scene, metres: f64) {
    let mut rat = rat_spec();
    rat.ship_id = RAT_SHIP;
    let place = place_near(scene, metres);
    scene.spawn_npc(rat, rat_identity(0.0), place, LATER);
}

#[test]
fn electronic_warfare_on_a_squadron_tells_its_controller_when_it_starts_and_ends() {
    use crate::modules::{Applies, Reach, Remote};

    for (what, jam, label) in [
        (Remote::Web { percent: -50.0 }, "webify", "webify"),
        (Remote::Jam { strength: [10.0; 4] }, "", "electronic"),
    ] {
        let (mut scene, squadron, _) = launched();
        let spec = &mut scene.pilots.get_mut(&squadron).unwrap().ship.spec;
        spec.sensor_strength = [1.0; 4];
        spec.ecm_resistance = 1.0;
        rat_at(&mut scene, 1_000.0);
        let rat = scene.session_of(RAT_SHIP).unwrap();
        scene.target_order(rat, crate::targeting::Order::Lock(SQUADRON_SHIP), LATER);
        let at = LATER + 15 * SECOND;
        scene.poll(at);
        assert!(scene.locked_by(rat).contains(&SQUADRON_SHIP));
        let mut effect = kamikaze(SQUADRON_SHIP, 0.0, 0.0);
        effect.module_id = RAT_SHIP + 1;
        effect.action = Some(Action::Remote {
            what,
            reach: Reach { optimal: 10_000.0, falloff: 0.0 },
            when: Applies::CycleStart,
            jam: jam.to_string(),
        });
        let module = effect.module_id;
        let started = scene.activate(rat, effect, at);
        assert!(!scene.pilots[&squadron].incoming.is_empty());
        let ended = scene.offline_module(rat, module, at + SECOND);
        assert!(scene.pilots[&squadron].incoming.is_empty());
        for (told, name) in [(started, "OnEwarStart"), (ended, "OnEwarEnd")] {
            let told: Vec<_> = told.into_iter().filter(|out| out.session() == PLAYER).collect();
            assert_eq!(
                notified(&told, name),
                [&vec![
                    crate::wire::id(RAT_SHIP),
                    crate::wire::id(module),
                    crate::wire::id(SQUADRON_SHIP),
                    crate::wire::text(label),
                ]]
            );
            assert!(notified(&told, "OnJamStart").is_empty());
            assert!(notified(&told, "OnJamEnd").is_empty());
            assert!(notified(&told, "OnRefreshBuffBar").is_empty());
        }
    }
}

/// A squadron's kamikaze ability, locked on `target` (the effect the host builds from the type's dogma).
fn kamikaze(target: i64, range: f64, damage: f64) -> Effect {
    Effect {
        burns_fuel: false,
        module_id: SQUADRON_SHIP * 8 + 2,
        module_type: 23_055,
        effect_id: 6_554,
        fx: String::new(),
        duration_ms: 60_000.0,
        capacitor_need: 0.0,
        fallback_capacitor_need: 0.0,
        repeat: 1,
        target_id: target,
        turret: None,
        action: Some(Action::Kamikaze { damage: [damage, 0.0, 0.0, 0.0], range }),
        on: None,
        off: None,
        on_changes: Vec::new(),
        off_changes: Vec::new(),
        rules: Default::default(),
    }
}

/// A squadron's missiles, locked on `target`, reaching `reach` metres, with the explosion `blast` (the squadron's own numbers).
fn missiles(target: i64, reach: f64, blast: Blast, damage: f64) -> Effect {
    Effect {
        module_id: SQUADRON_SHIP * 8 + 3,
        effect_id: 6_441,
        duration_ms: 6_000.0,
        action: Some(Action::Missile { damage: [damage, 0.0, 0.0, 0.0], reach, blast }),
        ..kamikaze(target, 0.0, 0.0)
    }
}

/// The points a ship has left, from the pilot of its session.
fn points_of(scene: &Scene, ship: i64, now: i64) -> f64 {
    let session = scene.session_of(ship).expect("the ship is in the scene");
    scene.pilots[&session].ship.health.points_left(now).0
}

#[test]
fn a_kamikaze_squadron_closes_in_on_its_target_detonates_and_is_destroyed() {
    let (mut scene, squadron, _) = launched();
    rat_at(&mut scene, 3_000.0);
    let before = points_of(&scene, RAT_SHIP, LATER);
    // Start four seconds of cruise outside the activation radius, with no lateral velocity.
    scene.poll(LATER + SECOND);
    let rat = &scene.pilots[&scene.session_of(RAT_SHIP).unwrap()].ship;
    let mut start = rat.position;
    start.x -= rat.spec.radius + scene.pilots[&squadron].ship.spec.radius + 500.0 + 4.0 * 400.0;
    let fighter = &mut scene.pilots.get_mut(&squadron).unwrap().ship;
    fighter.position = start;
    fighter.velocity = eve_destiny::Vec3::new(400.0, 0.0, 0.0);
    let told = scene.activate(squadron, kamikaze(RAT_SHIP, 500.0, 5_000.0), LATER + SECOND);
    assert!(told.iter().any(|out| matches!(out, Out::Accepted { command: 17, .. })), "{told:?}");
    // the squadron flies to within its range of the rat first (the reference's approach), and has not yet detonated
    assert!(matches!(
        scene.pilots[&squadron].ship.course,
        Course::Follow { target, range } if target == RAT_SHIP && range == 500.0
    ));
    let early = poll_all(&mut scene, LATER + SECOND, 3);
    assert!(
        !early.iter().any(|out| matches!(out, Out::Destroyed { ship_id, .. } if *ship_id == SQUADRON_SHIP))
    );
    let told = scene.poll(LATER + 5 * SECOND);
    assert!(
        told.iter().any(|out| matches!(out, Out::Destroyed { ship_id, .. } if *ship_id == SQUADRON_SHIP)),
        "the squadron detonates and is destroyed: {told:?}"
    );
    assert!(scene.session_of(SQUADRON_SHIP).is_none(), "a detonated squadron is out of the scene");
    let hurt =
        scene.session_of(RAT_SHIP).is_none_or(|_| points_of(&scene, RAT_SHIP, LATER + 5 * SECOND) < before);
    assert!(hurt, "the rat took the detonation");
}

#[test]
fn a_kamikaze_out_of_its_window_before_it_reaches_its_target_does_not_detonate() {
    let (mut scene, squadron, _) = launched();
    rat_at(&mut scene, 40_000.0);
    let mut effect = kamikaze(RAT_SHIP, 500.0, 5_000.0);
    effect.duration_ms = 2_000.0;
    scene.activate(squadron, effect, LATER + SECOND);
    let told = poll_all(&mut scene, LATER + SECOND, 10);
    assert!(
        !told.iter().any(|out| matches!(out, Out::Destroyed { ship_id, .. } if *ship_id == SQUADRON_SHIP)),
        "a squadron that never reached its target is not destroyed: {told:?}"
    );
    assert!(scene.session_of(SQUADRON_SHIP).is_some());
}

#[test]
fn a_missile_within_reach_hits_its_target_scaled_by_the_application_factor() {
    // a target the explosion covers entirely: the full damage lands
    let (mut scene, squadron, _) = launched();
    rat_at(&mut scene, 3_000.0);
    let before = points_of(&scene, RAT_SHIP, LATER);
    let full = Blast {
        explosion_radius: 1.0,
        explosion_velocity: 1.0,
        reduction_factor: 1.0,
        reduction_sensitivity: 5.5,
    };
    scene.activate(squadron, missiles(RAT_SHIP, 5_000.0, full, 500.0), LATER + SECOND);
    let out = poll_all(&mut scene, LATER + SECOND, 8);
    assert!(out.iter().any(|o| matches!(o, Out::Notify { session: PLAYER, name: "OnDamageMessage", .. })));
    let full_loss = before - points_of(&scene, RAT_SHIP, LATER + 9 * SECOND);
    assert!(full_loss > 0.0, "the missile hits a target in reach");

    // the same missile on a target its explosion barely reaches: almost nothing lands
    let (mut scene, squadron, _) = launched();
    rat_at(&mut scene, 3_000.0);
    let before = points_of(&scene, RAT_SHIP, LATER);
    let wide = Blast { explosion_radius: 1.0e9, ..full };
    scene.activate(squadron, missiles(RAT_SHIP, 5_000.0, wide, 500.0), LATER + SECOND);
    poll_all(&mut scene, LATER + SECOND, 8);
    let thin_loss = before - points_of(&scene, RAT_SHIP, LATER + 9 * SECOND);
    assert!(
        thin_loss < full_loss / 100.0,
        "the application factor scales the damage: {thin_loss} against {full_loss}"
    );
}

#[test]
fn lifecycle_fighter_slots_end_once_on_the_link_and_can_start_again() {
    use crate::link::Message;
    use crate::sim::Sim;

    let blast = Blast {
        explosion_radius: 1.0,
        explosion_velocity: 1.0,
        reduction_factor: 1.0,
        reduction_sensitivity: 5.5,
    };
    for slot in 0..3 {
        let (mut scene, squadron, _) = launched();
        rat_at(&mut scene, 3_000.0);
        let mut effect = missiles(RAT_SHIP, 5_000.0, blast, 1.0);
        effect.module_id = SQUADRON_SHIP * 8 + slot;
        if slot == 0 {
            effect.repeat = 1_000;
        } else if slot == 1 {
            effect.target_id = 0;
            effect.action = None;
            effect.on = crate::modules::tests::afterburner().on;
            effect.off = crate::modules::tests::afterburner().off;
        }
        let mut at = LATER + SECOND;
        for _ in 0..2 {
            let start = Sim::messages(scene.activate(squadron, effect.clone(), at));
            assert!(start.iter().any(|m| matches!(m, Message::Accepted { command: 17, .. })));
            let elapsed = if slot == 0 { 16 } else { 5 };
            let mut out = poll_all(&mut scene, at, elapsed);
            at += elapsed * SECOND;
            if slot == 0 {
                let stopped = scene.deactivate(squadron, effect.module_id, at);
                assert!(stopped.iter().any(|event| matches!(event, Out::ModuleEnded { .. })));
                assert!(scene.pilots[&squadron].modules.running.is_empty());
                out.extend(stopped);
            } else {
                assert_eq!(scene.pilots[&squadron].modules.running.len(), 1);
            }
            out.extend(poll_all(&mut scene, at + SECOND, 2));
            assert!(scene.pilots[&squadron].modules.running.is_empty());
            let messages = Sim::messages(out);
            let ends = messages.iter().filter(|m| {
                matches!(
                    m, Message::ModuleEnded { session_id, module_id, .. }
                        if *session_id == squadron && *module_id == effect.module_id
                )
            });
            assert_eq!(ends.count(), 1);
            at += 8 * SECOND;
        }
    }
}

#[test]
fn a_repeating_attack_hits_each_cycle_with_the_members_left_until_the_recall_or_the_targets_end() {
    let blast = Blast {
        explosion_radius: 1.0,
        explosion_velocity: 1.0,
        reduction_factor: 1.0,
        reduction_sensitivity: 5.5,
    };
    let attack = |damage| Effect { repeat: 1_000, ..missiles(RAT_SHIP, 5_000.0, blast, damage) };
    let (mut scene, squadron, _) = launched();
    rat_at(&mut scene, 3_000.0);
    scene.activate(squadron, attack(6.0), LATER + SECOND);
    let told = poll_all(&mut scene, LATER + SECOND, 20);
    let hits = told
        .iter()
        .filter(|out| matches!(out, Out::Notify { session: PLAYER, name: "OnDamageMessage", .. }))
        .count();
    assert!(hits >= 3, "one hit in each cycle of six seconds: {hits}");

    // A hit that depletes the shield reduces the next attack to the surviving members.
    let (_, whole) = scene.pilots[&squadron].ship.health.points_left(LATER + 22 * SECOND);
    let (told, _) = scene.damage(SQUADRON_SHIP, [whole / 2.0, 0.0, 0.0, 0.0], LATER + 22 * SECOND);
    let size = told
        .iter()
        .find_map(|out| match out {
            Out::FighterSize { size, .. } => Some(*size),
            _ => None,
        })
        .expect("a member is lost");
    let Some(Action::Missile { damage, .. }) = &scene.pilots[&squadron].modules.running[0].effect.action
    else {
        panic!("the attack runs on");
    };
    assert!((damage[0] - f64::from(size)).abs() < 1e-9, "{damage:?} of {size} members");

    let order = scene.fighter_order(PLAYER, &[SQUADRON_SHIP], FighterOrder::Recall, LATER + 23 * SECOND);
    assert!(order.iter().any(|out| matches!(out, Out::ModuleEnded { .. })), "{order:?}");
    assert!(scene.pilots[&squadron].modules.running.is_empty());

    let (mut scene, squadron, _) = launched();
    rat_at(&mut scene, 3_000.0);
    scene.activate(squadron, attack(1.0e9), LATER + SECOND);
    poll_all(&mut scene, LATER + SECOND, 8);
    assert!(scene.session_of(RAT_SHIP).is_none());
    assert!(scene.pilots[&squadron].modules.running.is_empty(), "nothing is left to attack");
}

#[test]
fn a_projected_ability_acts_on_what_the_controller_has_locked() {
    use crate::modules::{Applies, Reach, Remote};
    let (mut scene, squadron, _) = launched();
    rat_at(&mut scene, 1_000.0);
    let mut effect = kamikaze(RAT_SHIP, 0.0, 0.0);
    effect.action = Some(Action::Remote {
        what: Remote::Web { percent: -50.0 },
        reach: Reach { optimal: 10_000.0, falloff: 0.0 },
        when: Applies::CycleStart,
        jam: "webify".to_string(),
    });
    let refused = scene.activate(squadron, effect.clone(), LATER);
    assert!(refused.iter().any(|out| matches!(out, Out::Refused { reason: "TARGET_NOT_LOCKED", .. })));
    scene.target_order(PLAYER, crate::targeting::Order::Lock(RAT_SHIP), LATER);
    let at = LATER + 15 * SECOND;
    scene.poll(at);
    let mut distant = effect.clone();
    if let Some(Action::Remote { reach, .. }) = distant.action.as_mut() {
        reach.optimal = 1.0;
    }
    let refused = crate::sim::Sim::messages(scene.activate(squadron, distant, at));
    assert!(matches!(
        refused.as_slice(),
        [crate::link::Message::TargetRefused { session_id, command: 17, reason, .. }]
            if *session_id == squadron && reason == "TARGET_OUT_OF_RANGE"
    ));
    let told = scene.activate(squadron, effect, at);
    assert!(told.iter().any(|out| matches!(out, Out::Accepted { command: 17, .. })), "{told:?}");
}

#[test]
fn a_missile_is_not_fired_beyond_its_reach_and_the_squadron_closes_in_first() {
    let (mut scene, squadron, _) = launched();
    rat_at(&mut scene, 30_000.0);
    let before = points_of(&scene, RAT_SHIP, LATER);
    let full = Blast {
        explosion_radius: 1.0,
        explosion_velocity: 1.0,
        reduction_factor: 1.0,
        reduction_sensitivity: 5.5,
    };
    let told = scene.activate(squadron, missiles(RAT_SHIP, 5_000.0, full, 500.0), LATER + SECOND);
    assert!(told.iter().any(|out| matches!(out, Out::Accepted { command: 17, .. })), "{told:?}");
    assert!(matches!(
        scene.pilots[&squadron].ship.course,
        Course::Follow { target, range } if target == RAT_SHIP && range == 5_000.0
    ));
    // the cycle ends before the squadron gets there: nothing hits the rat
    poll_all(&mut scene, LATER + SECOND, 8);
    assert_eq!(points_of(&scene, RAT_SHIP, LATER + 9 * SECOND), before, "no hit beyond reach");
}

#[test]
fn a_missile_blast_scales_the_damage_by_the_signature_against_the_explosion_radius() {
    let blast = Blast {
        explosion_radius: 80.0,
        explosion_velocity: 1.0,
        reduction_factor: 1.0,
        reduction_sensitivity: 5.5,
    };
    assert_eq!(blast.applied([100.0, 0.0, 0.0, 0.0], 40.0, 0.0), [50.0, 0.0, 0.0, 0.0]);
    assert_eq!(blast.applied([100.0, 0.0, 0.0, 0.0], 160.0, 0.0), [100.0, 0.0, 0.0, 0.0]);
}

#[test]
fn an_abandoned_squadron_that_loses_members_is_still_told_its_size_for_its_item() {
    // let go, the squadron has no controller: the size it loses is told with its id (the host writes it to the item, and no pilot is told)
    let (mut scene, squadron, _) = launched();
    let order = scene.fighter_order(PLAYER, &[SQUADRON_SHIP], FighterOrder::Abandon, LATER + SECOND);
    assert_eq!(results_of(&order), [(SQUADRON_SHIP, None)]);
    let (_, whole) = scene.pilots[&squadron].ship.health.points_left(LATER + SECOND);
    let member = whole / 6.0;
    // The shield takes full EM damage. Losing one and a half members' HP leaves five alive.
    let (told, _) = scene.damage(SQUADRON_SHIP, [member * 1.5, 0.0, 0.0, 0.0], LATER + 2 * SECOND);
    let sizes: Vec<i32> = told
        .iter()
        .filter_map(|out| match out {
            Out::FighterSize { fighter_id, size, .. } if *fighter_id == SQUADRON_SHIP => Some(*size),
            _ => None,
        })
        .collect();
    assert_eq!(sizes, [5], "{told:?}");
    assert!(scene.is_fighter(squadron) && scene.controller_of_drone(squadron) == Some(0));
}
