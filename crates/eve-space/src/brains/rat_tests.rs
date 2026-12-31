//! A belt rat in a scene, beside a player: it sees the player come near, locks, shoots, and what the player is told is what the client is told when
//! an NPC attacks it on the reference's server (`oracle/fixtures/scenarios/health.json` has the shapes).
use std::sync::Arc;

use eve_destiny::Vec3;
use eve_marshal::Value;

use super::{BELT_RAT, RAT_TAG};
use crate::npc::{NpcBehavior, NpcPlace};
use crate::scene::tests::{NOON, STATION, spec};
use crate::scene::{Out, Scene, SessionId, TICKS_PER_SECOND};
use crate::ship::{NpcCombat, NpcIdentity, NpcSelfRepair, NpcWeapon, ShipSpec};
use crate::targeting::{LockOrigin, Order};
use crate::weapons::Turret;
use crate::world::{Body, BodyKind, Detail, SolarSystem};

pub(crate) const PLAYER: SessionId = 7;
pub(crate) const SECOND: i64 = TICKS_PER_SECOND;
pub(crate) const RAT_SHIP: i64 = 980_050_000_077;
/// The moment the rat comes: the player has left the station and is no longer under its undock protection (30 s).
pub(crate) const LATER: i64 = NOON + 31 * SECOND;

/// A system whose station is in the middle of a box of the grid, so that the ships that fight beside it stay in each other's view (the boxes of the
/// grid are the bubbles, DEVIATIONS #44; the test system of the other modules has its station on the edge of eight of them).
pub(crate) fn system() -> Arc<SolarSystem> {
    Arc::new(SolarSystem {
        id: 30_000_001,
        name: "Testing".to_string(),
        constellation_id: 20_000_001,
        region_id: 10_000_001,
        faction_id: None,
        security: 0.0,
        bodies: vec![Body {
            id: STATION,
            type_id: 1531,
            group_id: 15,
            category_id: 3,
            owner_id: 1_000_001,
            name: "Testing I - Trade Hub".to_string(),
            kind: BodyKind::Station,
            position: Vec3::new(3_900_000.0, 3_900_000.0, 3_900_000.0),
            radius: 1_000.0,
            graphic_id: None,
            detail: Detail::Station { corporation_id: 1_000_001 },
        }],
    })
}

pub(crate) fn rat_spec() -> ShipSpec {
    let mut rat = spec();
    rat.ship_id = RAT_SHIP;
    rat.character_id = 0;
    rat.owner_id = 1_000_125;
    rat.corporation_id = 1_000_125;
    rat.category_id = 11;
    rat.name = String::new();
    rat.max_velocity = 350.0;
    rat.max_target_range = 60_000.0;
    rat.max_locked_targets = 3;
    rat.scan_resolution = 400.0;
    rat.signature_radius = 35.0;
    rat.capacitor_capacity = 500.0;
    rat
}

pub(crate) fn rat_identity(aggression_range: f64) -> NpcIdentity {
    NpcIdentity {
        combat: NpcCombat {
            aggression_range,
            weapons: vec![NpcWeapon {
                module_id: RAT_SHIP,
                effect_id: 10,
                cycle_ms: 4_000.0,
                capacitor_need: 0.0,
                turret: Turret {
                    weapon_type_id: 5_678,
                    fx: "effects.Laser".to_string(),
                    raw_damage: [0.0, 0.0, 6.0, 4.0],
                    optimal_range: 20_000.0,
                    falloff: 10_000.0,
                    tracking_speed: 0.4,
                    signature_resolution: 40.0,
                    charge: None,
                    missile: None,
                    spool: None,
                    aoe: None,
                    arc: None,
                    requires_gunnery: true,
                },
            }],
        },
        ..NpcIdentity::default()
    }
}

pub(crate) fn scene_with_a_player() -> Scene {
    let mut scene = Scene::new(system());
    scene.undock(PLAYER, spec(), STATION, NOON).unwrap();
    scene.bind(PLAYER, NOON);
    scene
}

pub(crate) fn place_near(scene: &mut Scene, metres: f64) -> NpcPlace {
    let position = scene.ship(PLAYER, NOON).unwrap().position;
    NpcPlace::at_rest(Vec3::new(position.x + metres, position.y, position.z))
}

/// Polls every quarter of a second and gives what the player was told.
pub(crate) fn run(scene: &mut Scene, from: i64, seconds: i64) -> Vec<Out> {
    let mut told = Vec::new();
    let mut now = from;
    while now <= from + seconds * SECOND {
        told.extend(scene.poll(now).into_iter().filter(|out| out.session() == PLAYER));
        now += SECOND / 4;
    }
    told
}

pub(crate) fn notified<'a>(told: &'a [Out], name: &str) -> Vec<&'a Vec<Value>> {
    told.iter()
        .filter_map(|out| match out {
            Out::Notify { name: n, args, .. } if *n == name => Some(&**args),
            _ => None,
        })
        .collect()
}

/// The arguments of the destiny actions of that name that the player was told.
pub(crate) fn actions_named(told: &[Out], wanted: &str) -> Vec<Vec<Value>> {
    let mut found = Vec::new();
    for args in notified(told, "DoDestinyUpdate") {
        let Some(Value::List(actions)) = args.first() else { continue };
        for action in actions {
            let Value::Tuple(pair) = action else { continue };
            let Value::Tuple(inner) = &pair[1] else { continue };
            let (Value::Str(name), Value::Tuple(arguments)) = (&inner[0], &inner[1]) else { continue };
            if name == wanted {
                found.push(arguments.clone());
            }
        }
    }
    found
}

fn destiny_action_index(told: &[Out], wanted: &str) -> Option<usize> {
    told.iter().position(|out| {
        let Out::Notify { name: "DoDestinyUpdate", args, .. } = out else { return false };
        let Some(Value::List(actions)) = args.first() else { return false };
        actions.iter().any(|action| {
            let Value::Tuple(pair) = action else { return false };
            let Some(Value::Tuple(inner)) = pair.get(1) else { return false };
            matches!(inner.first(), Some(Value::Str(name)) if name == wanted)
        })
    })
}

fn field<'a>(message: &'a Value, key: &str) -> &'a Value {
    let Value::Dict(entries) = message else { panic!("not a dict: {message:?}") };
    entries
        .iter()
        .find(|(k, _)| matches!(k, Value::Str(name) if name == key))
        .map(|(_, v)| v)
        .unwrap_or_else(|| panic!("no {key}"))
}

#[test]
fn audit_movement_an_idle_npc_tree_does_not_repeat_the_collision_pass() {
    let mut expected = scene_with_a_player();
    let mut actual = scene_with_a_player();
    let centre = Vec3::new(3_950_000.0, 3_950_000.0, 3_950_000.0);
    for scene in [&mut expected, &mut actual] {
        for index in 0..3 {
            let mut ship = rat_spec();
            ship.ship_id += index;
            scene.spawn_npc(ship, NpcIdentity::default(), NpcPlace::at_rest(centre), LATER);
        }
        let ship = &mut scene.pilots.get_mut(&PLAYER).unwrap().ship;
        ship.position = centre;
        ship.velocity = Vec3::ZERO;
    }
    let rat = actual.session_of(RAT_SHIP).unwrap();
    actual.give_behavior(rat, BELT_RAT).unwrap();
    actual.brains.as_mut().unwrap().next_tick = LATER + SECOND;
    expected.poll(LATER);
    actual.poll(LATER);
    for (session, pilot) in &expected.pilots {
        assert_eq!(actual.pilots[session].ship.position, pilot.ship.position);
    }
}

#[test]
fn a_rat_that_was_given_its_tree_runs_it_without_raising_anything_and_has_a_sensor_that_reaches_further_than_it_attacks()
 {
    let mut scene = scene_with_a_player();
    let place = place_near(&mut scene, 60_000.0);
    let (rat, _) =
        scene.spawn_npc_with_behavior(rat_spec(), rat_identity(15_000.0), place, BELT_RAT, LATER).unwrap();
    run(&mut scene, LATER, 20);
    let brains = scene.brains().unwrap();
    assert_eq!(brains.faults(rat), []);
    let sensor = &brains.state.sensors[&RAT_SHIP];
    assert_eq!(
        (sensor.detection_range, sensor.tags.as_slice()),
        (50_000.0, [RAT_TAG.to_string()].as_slice())
    );
}

#[test]
fn a_rat_retargets_when_its_first_target_warps_and_stops_when_the_next_leaves() {
    let mut scene = Scene::new(system());
    let origin = Vec3::new(500_000.0, 500_000.0, 500_000.0);
    scene.enter_in_space(PLAYER, spec(), [origin.x, origin.y, origin.z], [1.0, 0.0, 0.0], NOON).unwrap();
    scene.bind(PLAYER, NOON);
    let place = place_near(&mut scene, 8_000.0);
    let (rat, _) =
        scene.spawn_npc_with_behavior(rat_spec(), rat_identity(15_000.0), place, BELT_RAT, LATER).unwrap();
    run(&mut scene, LATER, 20);
    assert!(scene.locked_by(rat).contains(&spec().ship_id));

    let second = PLAYER + 1;
    let mut ship = spec();
    ship.ship_id += 1;
    ship.character_id += 1;
    ship.owner_id = ship.character_id;
    let second_id = ship.ship_id;
    scene
        .enter_in_space(
            second,
            ship,
            [origin.x + 4_000.0, origin.y, origin.z],
            [1.0, 0.0, 0.0],
            LATER + 21 * SECOND,
        )
        .unwrap();
    scene.bind(second, LATER + 21 * SECOND);
    let destination = Vec3::new(origin.x + 10_000_000.0, origin.y, origin.z);
    let order = crate::scene::Command::WarpToPoint { destination, range: 0.0 };
    assert!(
        scene
            .command(PLAYER, order, LATER + 22 * SECOND)
            .iter()
            .any(|out| matches!(out, Out::Accepted { .. }))
    );
    run(&mut scene, LATER + 22 * SECOND, 30);
    assert!(
        scene.locked_by(rat).contains(&second_id),
        "locks: {:?}, course: {:?}, faults: {:?}",
        scene.locked_by(rat),
        scene.pilots[&rat].ship.course,
        scene.brains().unwrap().faults(rat)
    );
    assert!(!scene.locked_by(rat).contains(&spec().ship_id));

    scene.leave(second, crate::scene::Departure::Docked, LATER + 53 * SECOND).unwrap();
    run(&mut scene, LATER + 53 * SECOND, 90);
    assert!(scene.locked_by(rat).is_empty());
    let ship = &scene.pilots[&rat].ship;
    assert_eq!(ship.course, crate::ship::Course::Stop);
    assert!(
        super::world::distance(
            [ship.position.x, ship.position.y, ship.position.z],
            [place.position.x, place.position.y, place.position.z],
        ) < 2_000.0
    );

    use eve_behaviors::env::Ballpark;
    let at = LATER + 144 * SECOND;
    let mut state = super::WorldState::for_test();
    let mut out = Vec::new();
    let mut world = super::SceneWorld::new(&mut scene, at, &mut out, &mut state);
    let retreat = [origin.x, origin.y + 10_000_000.0, origin.z];
    assert_eq!(world.npc_warp_to(RAT_SHIP, retreat, 0.0, 0.0, 3.0), Some(Ok(())));
    assert!(matches!(scene.pilots[&rat].ship.course, crate::ship::Course::Warp { factor: 3000, .. }));
    run(&mut scene, at, 90);
    let rat = &scene.pilots[&rat];
    assert!(rat.flight.is_none());
    assert!((rat.ship.position.y - retreat[1]).abs() < 5_000.0, "{:?}", rat.ship.position);
}

#[test]
fn a_career_evader_warps_when_a_pilot_begins_locking_and_leaves_after_landing() {
    let mut scene = Scene::new(system());
    scene.enter_in_space(PLAYER, spec(), [500_000.0; 3], [1.0, 0.0, 0.0], NOON).unwrap();
    scene.bind(PLAYER, NOON);
    let place = place_near(&mut scene, 8_000.0);
    let (evader, _) = scene
        .spawn_npc_with_behavior(rat_spec(), rat_identity(0.0), place, super::CAREER_MISSION_EVADER, LATER)
        .unwrap();

    scene.poll(LATER);
    assert!(matches!(scene.pilots[&evader].ship.course, crate::ship::Course::Follow { .. }));
    scene.target_order(PLAYER, Order::Lock(RAT_SHIP), LATER + SECOND);
    assert!(scene.pilots[&PLAYER].targeting.pending_targets().contains(&RAT_SHIP));
    scene.poll(LATER + SECOND);
    assert!(matches!(scene.pilots[&evader].ship.course, crate::ship::Course::Warp { .. }));
    run(&mut scene, LATER + SECOND, 90);
    assert!(scene.session_of(RAT_SHIP).is_none());
}

#[test]
fn concord_shoots_only_its_offender_and_does_not_retarget_after_departure() {
    let mut scene = scene_with_a_player();
    const OFFENDER: SessionId = PLAYER + 1;
    let offender = ShipSpec { ship_id: spec().ship_id + 1, character_id: spec().character_id + 1, ..spec() };
    let offender_id = offender.ship_id;
    scene.undock(OFFENDER, offender, STATION, NOON).unwrap();
    scene.bind(OFFENDER, NOON);
    let place = place_near(&mut scene, 8_000.0);
    let (response, _) = scene
        .spawn_npc_with_brain(
            rat_spec(),
            rat_identity(50_000.0),
            place,
            NpcBehavior::Concord(offender_id),
            None,
            LATER,
        )
        .unwrap();

    let mut offender_hit = false;
    for quarter in 0..=32 {
        for out in scene.poll(LATER + quarter * (SECOND / 4)) {
            if let Out::Notify { session, name: "OnTarget" | "OnDamageMessage", .. } = &out {
                assert_ne!(*session, PLAYER, "bystander received {out:?}");
                offender_hit |=
                    *session == OFFENDER && matches!(out, Out::Notify { name: "OnDamageMessage", .. });
            }
        }
    }
    assert!(offender_hit);

    let left_at = LATER + 9 * SECOND;
    scene.leave(OFFENDER, crate::scene::Departure::Docked, left_at).unwrap();
    let told = run(&mut scene, left_at, 20);
    assert!(
        notified(&told, "OnTarget").is_empty() && notified(&told, "OnDamageMessage").is_empty(),
        "{told:?}"
    );
    assert!(scene.brains().unwrap().faults(response).is_empty());
}

#[test]
fn a_rat_that_attacks_from_further_than_the_floor_notices_at_the_range_it_attacks_at() {
    let mut scene = scene_with_a_player();
    let place = place_near(&mut scene, 60_000.0);
    scene.spawn_npc_with_behavior(rat_spec(), rat_identity(80_000.0), place, BELT_RAT, LATER).unwrap();
    assert_eq!(scene.brains().unwrap().state.sensors[&RAT_SHIP].detection_range, 80_000.0);
}

#[test]
fn a_rat_that_does_not_attack_what_comes_near_has_no_sensor() {
    let mut scene = scene_with_a_player();
    let place = place_near(&mut scene, 8_000.0);
    scene.spawn_npc_with_behavior(rat_spec(), rat_identity(0.0), place, BELT_RAT, LATER).unwrap();
    assert!(scene.brains().unwrap().state.sensors.is_empty());
    let told = run(&mut scene, LATER, 30);
    assert!(
        notified(&told, "OnTarget").is_empty() && notified(&told, "OnDamageMessage").is_empty(),
        "{told:?}"
    );
}

#[test]
fn a_rat_leaves_a_player_alone_who_is_beyond_the_range_it_notices_at() {
    let mut scene = scene_with_a_player();
    // it attacks from 15 km and notices from 50 km (the floor); the player is well beyond it
    let place = place_near(&mut scene, 120_000.0);
    scene.spawn_npc_with_behavior(rat_spec(), rat_identity(15_000.0), place, BELT_RAT, LATER).unwrap();
    let told = run(&mut scene, LATER, 30);
    assert!(
        notified(&told, "OnTarget").is_empty() && notified(&told, "OnDamageMessage").is_empty(),
        "{told:?}"
    );
}

#[test]
fn a_rat_notices_a_player_further_off_than_it_attacks_and_goes_for_the_player() {
    let mut scene = scene_with_a_player();
    let place = place_near(&mut scene, 40_000.0);
    let (rat, _) =
        scene.spawn_npc_with_behavior(rat_spec(), rat_identity(15_000.0), place, BELT_RAT, LATER).unwrap();
    let told = run(&mut scene, LATER, 30);
    assert_eq!(scene.brains().unwrap().faults(rat), []);
    assert!(!notified(&told, "OnTarget").is_empty(), "{told:?}");
}

#[test]
fn a_rat_that_locks_only_close_orbits_inside_its_weapon_reach_and_locks_the_player() {
    // a Cyber Hijacker's figures (SDE typeDogma 22012): no maxTargetRange of its own, so it locks as far as it attacks (entityAttackRange 4.5 km),
    // and a weapon of 500 m optimal and 4 km falloff: a fixed orbit of 10 km would keep it out of its own lock range
    let mut scene = scene_with_a_player();
    let place = place_near(&mut scene, 20_000.0);
    let mut short = rat_spec();
    short.max_target_range = 4_500.0;
    let mut identity = rat_identity(15_000.0);
    identity.combat.weapons[0].turret.optimal_range = 500.0;
    identity.combat.weapons[0].turret.falloff = 4_000.0;
    let (rat, _) = scene.spawn_npc_with_behavior(short, identity, place, BELT_RAT, LATER).unwrap();
    let told = run(&mut scene, LATER, 90);
    assert_eq!(scene.brains().unwrap().faults(rat), []);
    assert!(!notified(&told, "OnTarget").is_empty(), "the rat never locked the player");
    let orbit = actions_named(&told, "Orbit");
    assert!(!orbit.is_empty(), "{told:?}");
    assert!(
        matches!(orbit[0][2], Value::Int(range) if range < 4_500)
            || matches!(orbit[0][2], Value::Real(range) if range < 4_500.0),
        "the rat orbits at {:?}",
        orbit[0][2]
    );
}

#[test]
fn a_player_who_has_just_undocked_is_not_attacked_while_the_protection_lasts_and_is_when_it_is_over() {
    let mut scene = scene_with_a_player();
    let place = place_near(&mut scene, 8_000.0);
    let (rat, _) =
        scene.spawn_npc_with_behavior(rat_spec(), rat_identity(15_000.0), place, BELT_RAT, NOON).unwrap();
    let protected = run(&mut scene, NOON, 29);
    assert!(
        notified(&protected, "OnTarget").is_empty() && notified(&protected, "OnDamageMessage").is_empty(),
        "{protected:?}"
    );
    // the tree is told that the protection is over, starts afresh, and the rat goes for the player
    let after = run(&mut scene, NOON + 30 * SECOND, 40);
    assert_eq!(scene.brains().unwrap().faults(rat), []);
    assert!(!notified(&after, "OnTarget").is_empty(), "{after:?}");
    assert!(!notified(&after, "OnDamageMessage").is_empty(), "{after:?}");
}

#[test]
fn wormhole_drifter_overloads_once_warns_and_then_hits_its_locked_target() {
    let mut scene = scene_with_a_player();
    let place = place_near(&mut scene, 8_000.0);
    let mut spec = rat_spec();
    spec.type_id = 37_473;
    spec.vitals.shield_capacity = 1000.0;
    let mut identity = rat_identity(30_000.0);
    identity.combat.weapons[0].turret.raw_damage = [0.01; 4];
    let (rat, _) = scene.spawn_npc_with_behavior(spec, identity, place, "wormhole drifter", LATER).unwrap();
    run(&mut scene, LATER, 20);
    let at = LATER + 21 * SECOND;
    let (_, hit) = scene.damage(RAT_SHIP, [1e6; 4], at);
    assert!(!hit.unwrap().destroyed);
    assert!(scene.damage(RAT_SHIP, [1e6; 4], at + SECOND).1.is_none());
    let warning = run(&mut scene, at, 6);
    assert!(scene.brains().unwrap().faults(rat).is_empty());
    assert!(
        actions_named(&warning, "OnSpecialFX")
            .iter()
            .any(|args| { format!("{args:?}").contains("SuperWeapon") }),
        "phase {:?}",
        scene.pilots[&rat].ship.turbo_shield
    );
    assert!(scene.contains(PLAYER));
    let shot = run(&mut scene, at + 7 * SECOND, 10);
    assert!(shot.iter().any(|out| matches!(out, Out::Destroyed { killer_ship: Some(RAT_SHIP), .. })));
    assert!(scene.damage(RAT_SHIP, [1e6; 4], at + 18 * SECOND).1.unwrap().destroyed);
}

#[test]
fn lowsec_security_status_loss_makes_station_sentries_lock_and_fire() {
    let mut lowsec = (*system()).clone();
    lowsec.security = 0.4;
    let mut scene = Scene::new(Arc::new(lowsec));
    let mut player_spec = spec();
    player_spec.vitals.shield_capacity = 20_000.0;
    scene.undock(PLAYER, player_spec, STATION, NOON).unwrap();
    scene.bind(PLAYER, NOON);
    scene.poll(NOON);
    let subscribers = scene
        .brains
        .as_ref()
        .unwrap()
        .shared
        .events
        .subscribers(30_000_001, eve_behaviors::events::message::SEC_STATUS_LOST_EVENT);
    assert_eq!(subscribers.len(), 2, "{subscribers:?}");

    let sentry = scene.pilots.values().find(|pilot| pilot.ship.spec.group_id == 99).unwrap();
    let sentry_id = sentry.ship.spec.ship_id;
    let sentry_session = scene
        .pilots
        .iter()
        .find(|(_, pilot)| pilot.ship.spec.group_id == 99)
        .map(|(session, _)| *session)
        .unwrap();
    let weapon = &sentry.ship.npc.as_ref().unwrap().combat.weapons[0];
    assert_eq!(sentry.ship.spec.max_target_range, 1_000_000.0);
    assert_eq!(weapon.cycle_ms, 2_500.0);
    assert_eq!(weapon.turret.raw_damage, [80.0, 140.0, 140.0, 80.0]);
    assert_eq!(weapon.turret.optimal_range, 500_000.0);
    assert_eq!(weapon.turret.falloff, 50_000.0);
    assert_eq!(weapon.turret.signature_resolution, 100.0);

    let refused = scene.target_order(PLAYER, Order::Lock(sentry_id), NOON);
    assert!(
        refused.iter().any(|out| matches!(out, Out::TargetRefused { reason: "TARGET_INVULNERABLE", .. })),
        "{refused:?}"
    );
    let (outs, applied) = scene.damage(sentry_id, [500.0; 4], NOON);
    assert!(outs.is_empty());
    assert!(applied.is_none());

    let mut criminal = scene.pilots[&PLAYER].ship.spec.clone();
    criminal.security_status = -1.0;
    scene.respec(PLAYER, criminal, LATER);
    assert_eq!(scene.pending_security_status_losses.len(), 1);
    scene.crimewatch_flag_active(PLAYER, true, i64::MAX, LATER);

    let told = run(&mut scene, LATER, 8);
    let sentries = scene.pilots.values().filter(|pilot| pilot.ship.spec.group_id == 99).count();
    assert_eq!(sentries, 2);
    assert!(scene.brains().unwrap().faults(sentry_session).is_empty());
    assert!(!notified(&told, "OnTarget").is_empty(), "{told:?}");
    assert!(!actions_named(&told, "OnSpecialFX").is_empty());
    assert!(!notified(&told, "OnDamageMessage").is_empty());
    assert!(
        notified(&told, "OnDamageMessage")
            .iter()
            .any(|message| { field(&message[0], "source") == &Value::Long(sentry_id) })
    );
    let target_at = told.iter().position(|out| matches!(out, Out::Notify { name: "OnTarget", .. })).unwrap();
    let fx_at = destiny_action_index(&told, "OnSpecialFX").unwrap();
    let damage_at =
        told.iter().position(|out| matches!(out, Out::Notify { name: "OnDamageMessage", .. })).unwrap();
    assert!(target_at < fx_at && fx_at < damage_at, "{told:?}");

    let original_position = scene.pilots[&PLAYER].ship.position;
    scene.pilots.get_mut(&PLAYER).unwrap().ship.position = Vec3::new(
        original_position.x + crate::visibility::GRID_BOX,
        original_position.y,
        original_position.z,
    );
    run(&mut scene, LATER + 9 * SECOND, 2);
    scene.pilots.get_mut(&PLAYER).unwrap().ship.position = original_position;
    let returned = run(&mut scene, LATER + 11 * SECOND, 4);
    assert!(notified(&returned, "OnTarget").is_empty(), "{returned:?}");
    assert!(notified(&returned, "OnDamageMessage").is_empty(), "{returned:?}");
}

#[test]
fn an_empire_sentry_acquires_a_criminal_within_its_sde_attack_range() {
    let sentry_engages_at = |distance: f64| {
        let mut lowsec = (*system()).clone();
        lowsec.security = 0.4;
        let mut scene = Scene::new(Arc::new(lowsec));
        scene.undock(PLAYER, spec(), STATION, NOON).unwrap();
        scene.bind(PLAYER, NOON);
        run(&mut scene, NOON, 1);

        let (sentry_session, sentry_position) = scene
            .pilots
            .iter()
            .find(|(_, pilot)| pilot.ship.spec.group_id == 99)
            .map(|(session, pilot)| (*session, pilot.ship.position))
            .unwrap();
        let criminal_id = scene.pilots[&PLAYER].ship.spec.ship_id;
        let mut criminal = scene.pilots[&PLAYER].ship.spec.clone();
        criminal.security_status = -1.0;
        scene.respec(PLAYER, criminal, LATER);
        scene.crimewatch_flag_active(PLAYER, true, i64::MAX, LATER);
        scene.pilots.get_mut(&PLAYER).unwrap().ship.position =
            Vec3::new(sentry_position.x + distance, sentry_position.y, sentry_position.z);

        let told = run(&mut scene, LATER, 8);
        let locked = scene.locked_by(sentry_session).contains(&criminal_id);
        (locked, notified(&told, "OnTarget").len(), actions_named(&told, "OnSpecialFX").len())
    };

    let (locked_within_range, target_notifications, weapon_fx) = sentry_engages_at(600_000.0);
    assert!(locked_within_range, "the sentry must lock at 600 km, within its SDE 1,000 km range");
    assert!(target_notifications > 0, "OnTarget must report the lock");
    assert!(weapon_fx > 0, "the sentry's turret must activate within its SDE range");

    let (locked_outside_range, target_notifications, weapon_fx) = sentry_engages_at(1_100_000.0);
    assert!(!locked_outside_range, "the sentry must not lock beyond its SDE range");
    assert_eq!(target_notifications, 0, "OnTarget must not report an out-of-range lock");
    assert_eq!(weapon_fx, 0, "the sentry must not activate its turret beyond its SDE range");
}

#[test]
fn an_applied_local_illegal_attack_arms_sentries_only_within_their_sde_range() {
    let sentry_engages_at = |distance: f64| {
        let mut lowsec = (*system()).clone();
        lowsec.security = 0.4;
        let mut scene = Scene::new(Arc::new(lowsec));
        scene.undock(PLAYER, spec(), STATION, NOON).unwrap();
        scene.bind(PLAYER, NOON);
        run(&mut scene, NOON, 1);

        let (sentry_session, sentry_position) = scene
            .pilots
            .iter()
            .find(|(_, pilot)| pilot.ship.spec.group_id == 99)
            .map(|(session, pilot)| (*session, pilot.ship.position))
            .unwrap();
        let attacker_ship = scene.pilots[&PLAYER].ship.spec.ship_id;
        scene.pilots.get_mut(&PLAYER).unwrap().ship.position =
            Vec3::new(sentry_position.x + distance, sentry_position.y, sentry_position.z);
        scene.queue_empire_sentry_offense(PLAYER);

        let told = run(&mut scene, LATER, 8);
        (
            scene.locked_by(sentry_session).contains(&attacker_ship),
            notified(&told, "OnTarget").len(),
            actions_named(&told, "OnSpecialFX").len(),
        )
    };

    let (locked_within_range, target_notifications, weapon_fx) = sentry_engages_at(600_000.0);
    assert!(locked_within_range, "the sentry must lock an attacker at 600 km after an applied offense");
    assert!(target_notifications > 0, "OnTarget must report the sentry lock");
    assert!(weapon_fx > 0, "the sentry's turret must activate");

    let (locked_outside_range, target_notifications, weapon_fx) = sentry_engages_at(1_100_000.0);
    assert!(!locked_outside_range, "the sentry must not lock beyond its SDE range");
    assert_eq!(target_notifications, 0, "OnTarget must not report an out-of-range lock");
    assert_eq!(weapon_fx, 0, "the sentry must not activate beyond its SDE range");
}

#[test]
fn a_gate_sentry_acquires_a_local_offender_within_its_sde_range() {
    let mut lowsec = (*system()).clone();
    lowsec.security = 0.4;
    let gate_position = Vec3::new(10_000_000.0, 10_000_000.0, 10_000_000.0);
    lowsec.bodies.push(Body {
        id: 50_000_000,
        type_id: 56317,
        group_id: 10,
        category_id: 2,
        owner_id: 0,
        name: "Testing gate".to_string(),
        kind: BodyKind::Stargate,
        position: gate_position,
        radius: 15_000.0,
        graphic_id: None,
        detail: Detail::Stargate {
            destination_system: 30_000_022,
            destination_gate: 50_100_000,
            destination_name: "outside".to_string(),
            destination_security: 0.5,
            destination_faction: None,
            hazardous: false,
            facing: None,
            heading: None,
        },
    });
    let mut scene = Scene::new(Arc::new(lowsec));
    scene.undock(PLAYER, spec(), STATION, NOON).unwrap();
    scene.bind(PLAYER, NOON);
    run(&mut scene, NOON, 1);

    let (sentry_session, sentry_position) = scene
        .pilots
        .iter()
        .filter(|(_, pilot)| pilot.ship.spec.group_id == 99)
        .map(|(session, pilot)| (*session, pilot.ship.position))
        .find(|(_, position)| {
            let dx = position.x - gate_position.x;
            let dy = position.y - gate_position.y;
            let dz = position.z - gate_position.z;
            (dx * dx + dy * dy + dz * dz).sqrt() < 100_000.0
        })
        .expect("the gate must have Empire sentries in its scene");
    let attacker_ship = scene.pilots[&PLAYER].ship.spec.ship_id;
    scene.pilots.get_mut(&PLAYER).unwrap().ship.position =
        Vec3::new(sentry_position.x + 600_000.0, sentry_position.y, sentry_position.z);
    scene.queue_empire_sentry_offense(PLAYER);

    let told = run(&mut scene, LATER, 8);
    assert!(scene.locked_by(sentry_session).contains(&attacker_ship), "the gate sentry must lock at 600 km");
    assert!(!notified(&told, "OnTarget").is_empty(), "the gate sentry lock must be reported");
    assert!(!actions_named(&told, "OnSpecialFX").is_empty(), "the gate sentry turret must fire");
}

#[test]
fn a_lowsec_status_loss_before_the_first_scene_poll_reaches_sentries() {
    let mut lowsec = (*system()).clone();
    lowsec.security = 0.4;
    let mut scene = Scene::new(Arc::new(lowsec));
    let mut player_spec = spec();
    player_spec.vitals.shield_capacity = 20_000.0;
    scene.undock(PLAYER, player_spec, STATION, NOON).unwrap();
    scene.bind(PLAYER, NOON);

    let mut criminal = scene.pilots[&PLAYER].ship.spec.clone();
    criminal.security_status = -1.0;
    scene.respec(PLAYER, criminal, LATER);
    assert_eq!(scene.pending_security_status_losses.len(), 1);
    scene.crimewatch_flag_active(PLAYER, false, i64::MAX, LATER);

    let told = run(&mut scene, LATER, 12);
    assert!(!notified(&told, "OnTarget").is_empty(), "{told:?}");
    assert!(!notified(&told, "OnDamageMessage").is_empty(), "{told:?}");
}

#[test]
fn an_active_criminal_flag_before_the_first_scene_poll_reaches_sentries() {
    let mut lowsec = (*system()).clone();
    lowsec.security = 0.4;
    let mut scene = Scene::new(Arc::new(lowsec));
    let mut player_spec = spec();
    player_spec.vitals.shield_capacity = 20_000.0;
    scene.undock(PLAYER, player_spec, STATION, NOON).unwrap();
    scene.bind(PLAYER, NOON);
    scene.crimewatch_flag_active(PLAYER, true, i64::MAX, NOON);

    let told = run(&mut scene, LATER, 12);
    assert!(!notified(&told, "OnTarget").is_empty(), "{told:?}");
    assert!(!notified(&told, "OnDamageMessage").is_empty(), "{told:?}");
}

#[test]
fn a_rat_locks_and_shoots_a_player_who_came_near_and_the_player_is_told_what_the_client_is_told_on_the_reference()
 {
    let mut scene = scene_with_a_player();
    let place = place_near(&mut scene, 8_000.0);
    let (rat, _) =
        scene.spawn_npc_with_behavior(rat_spec(), rat_identity(15_000.0), place, BELT_RAT, LATER).unwrap();
    let told = run(&mut scene, LATER, 40);
    assert_eq!(scene.brains().unwrap().faults(rat), []);

    // it locked the player: the player is told a ship has locked it
    let locks = notified(&told, "OnTarget");
    assert_eq!(locks, [&vec![Value::Str("otheradd".into()), Value::Long(RAT_SHIP)]]);

    // its weapon is seen running at the player: `OnSpecialFX(ship, module, weapon type, target, charge, fx, offensive, start, active, duration, repeat)`
    let fx = actions_named(&told, "OnSpecialFX");
    assert!(!fx.is_empty(), "{told:?}");
    let first = &fx[0];
    assert_eq!(
        first[..4],
        [Value::Long(RAT_SHIP), Value::Long(RAT_SHIP), Value::Int(5_678), Value::Long(spec().ship_id)]
    );
    assert_eq!(first[5], Value::Str("effects.Laser".into()));
    assert_eq!(first[9], Value::Int(4_000));

    // and it hit: one message of damage for a shot in each cycle of four seconds, told as an attack of another player's weapon
    let hits = notified(&told, "OnDamageMessage");
    assert!(hits.len() >= 5, "{} hits in 40 s", hits.len());
    let message = &hits[0][0];
    assert_eq!(field(message, "attackType"), &Value::Str("otherPlayerWeapons".into()));
    assert_eq!(field(message, "source"), &Value::Long(RAT_SHIP));
    assert_eq!(field(message, "target"), &Value::Long(spec().ship_id));
    assert_eq!(field(message, "weapon"), &Value::Int(5_678));

    // the player's ship is the worse for it
    let shield = scene.pilots[&PLAYER].ship.health.layers_at(LATER + 40 * SECOND).shield;
    assert!(shield < spec().vitals.shield_capacity, "shield {shield}");
}

#[test]
fn ghost_cache_explodes_at_ten_km_and_spares_npcs() {
    let mut scene = scene_with_a_player();
    let place = place_near(&mut scene, 8_000.0);
    let (rat, _) = scene.spawn_npc(rat_spec(), rat_identity(15_000.0), place, LATER);
    let p = scene.pilots[&PLAYER].ship.position;
    let before = scene.pilots[&rat].ship.health.layers_at(LATER);
    assert!(scene.ghost_explosion(&[[p.x + 10_001.0, p.y, p.z]], LATER).0.is_empty());
    let (told, _) = scene.ghost_explosion(&[[p.x + 10_000.0, p.y, p.z]], LATER);
    assert!(told.iter().any(|event| matches!(event, Out::Destroyed { session: PLAYER, .. })));
    assert_eq!(before, scene.pilots[&rat].ship.health.layers_at(LATER));
}

#[test]
fn incursion_control_changes_player_damage_and_resistance_without_scaling_npcs() {
    fn exchange(penalty: f64) -> (f64, f64) {
        let mut scene = scene_with_a_player();
        let place = place_near(&mut scene, 8_000.0);
        let (rat, _) = scene.spawn_npc(rat_spec(), rat_identity(15_000.0), place, LATER);
        scene.incursion_penalty = penalty;
        let shields = |s: &Scene, who| s.pilots[&who].ship.health.layers_at(LATER).shield;
        let before = (shields(&scene, PLAYER), shields(&scene, rat));
        scene.damage_ship(rat, 1, (PLAYER, spec().ship_id), [0.0, 0.0, 0.0, 44.0], LATER);
        scene.damage_ship(PLAYER, 1, (rat, RAT_SHIP), [0.0, 0.0, 0.0, 44.0], LATER);
        (before.0 - shields(&scene, PLAYER), before.1 - shields(&scene, rat))
    }
    let normal = exchange(0.0);
    assert!(normal.0 > 0.0 && normal.1 > 0.0);
    for penalty in [0.1, 0.25, 0.5] {
        let hit = exchange(penalty);
        assert!((hit.0 - normal.0 * (1.0 + penalty)).abs() < 1e-6);
        assert!((hit.1 - normal.1 * (1.0 - penalty)).abs() < 1e-6);
    }
}

fn check_entity_projection(effect: i64, attributes: &[(i64, f64)], hud: &str, check: impl Fn(&Scene)) {
    use crate::npc::electronic::{Bindings, load};
    use serde_json::json;

    let mut scene = scene_with_a_player();
    scene.pilots.get_mut(&PLAYER).unwrap().ship.spec.sensor_strength[0] = 5.0;
    let row = json!({"_key": rat_spec().type_id, "dogmaEffects": [{"effectID": effect}]});
    let defs = Bindings {
        effects: [(effect, json!({"durationAttributeID": 1, "rangeAttributeID": 2}))].into(),
        ..Bindings::default()
    };
    let emitters = load(&row, &defs, |id| match id {
        1 => Some(60_000.0),
        2 => Some(15_000.0),
        _ => attributes.iter().find(|(key, _)| *key == id).map(|(_, value)| *value),
    });
    assert_eq!(emitters.len(), 1);
    Arc::get_mut(&mut scene.profiles)
        .unwrap()
        .electronic
        .insert(rat_spec().type_id, emitters.into_boxed_slice());
    let place = place_near(&mut scene, 8_000.0);
    let (rat, _) =
        scene.spawn_npc_with_behavior(rat_spec(), rat_identity(15_000.0), place, BELT_RAT, LATER).unwrap();
    assert!(notified(&scene.poll(LATER), "OnEwarStart").is_empty());
    let started = run(&mut scene, LATER, 20);
    let timers = notified(&started, "OnJamStart");
    assert_eq!(timers.len(), 1);
    let timer = timers[0];
    assert_eq!(timer.len(), 6);
    assert_eq!(timer[0], crate::wire::id(RAT_SHIP));
    assert_eq!(timer[2], crate::wire::id(spec().ship_id));
    assert_eq!(timer[3], crate::wire::text(hud));
    assert_eq!(timer[5], crate::wire::int(60_100));
    assert_eq!(notified(&started, "OnEwarStart"), [&timer[..4]]);
    check(&scene);

    let position = scene.pilots[&PLAYER].ship.position;
    if hud == "ewEnergyNeut" {
        let at = LATER + 21 * SECOND;
        let destination = Vec3::new(position.x + 10_000_000.0, position.y, position.z);
        let order = crate::scene::Command::WarpToPoint { destination, range: 0.0 };
        assert!(scene.command(PLAYER, order, at).iter().any(|out| matches!(out, Out::Accepted { .. })));
        let ended = run(&mut scene, at, 35);
        let messages = crate::sim::Sim::messages(ended);
        let ends: Vec<_> = messages
            .iter()
            .filter_map(|message| match message {
                crate::link::Message::Notify { session_id: PLAYER, name, args, .. }
                    if name == "OnEwarEnd" =>
                {
                    Some(eve_marshal::decode(args).unwrap())
                }
                _ => None,
            })
            .collect();
        let started = eve_marshal::encode(&eve_marshal::Value::Tuple(timer[..4].to_vec())).unwrap();
        assert_eq!(ends, [eve_marshal::decode(&started).unwrap()]);
        assert!(scene.pilots[&PLAYER].incoming.is_empty());
        return;
    }

    // Leave projection range mid-cycle, while still inside the rat's locking range.
    scene.pilots.get_mut(&rat).unwrap().ship.position =
        Vec3::new(position.x + 30_000.0, position.y, position.z);
    let ended = run(&mut scene, LATER + 21 * SECOND, 1);
    assert!(scene.locked_by(rat).contains(&spec().ship_id));
    for name in ["OnJamEnd", "OnEwarEnd"] {
        assert_eq!(notified(&ended, name), [&timer[..4]]);
    }
    let player = &scene.pilots[&PLAYER];
    assert!(player.incoming.is_empty());
    assert_eq!(player.ship.spec.signature_radius, spec().signature_radius);
    assert_eq!(player.ship.spec.max_target_range, spec().max_target_range);
    assert_eq!(player.ship.spec.scan_resolution, spec().scan_resolution);
    assert_eq!(player.ship.spec.max_velocity, spec().max_velocity);
}

#[test]
fn entity_projection_warp_scrambler_blocks_mwd() {
    check_entity_projection(6745, &[(2509, 2.0)], "warpScramblerMWD", |scene| {
        let incoming = &scene.pilots[&PLAYER].incoming;
        assert_eq!(incoming.scramble_points(), 2.0);
        assert!(incoming.mwd_blocked());
    });
}

#[test]
fn entity_projection_warp_disruptor_allows_mwd() {
    check_entity_projection(563, &[(105, 1.0), (504, 1.0)], "warpScrambler", |scene| {
        let incoming = &scene.pilots[&PLAYER].incoming;
        assert_eq!(incoming.scramble_points(), 1.0);
        assert!(!incoming.mwd_blocked());
    });
}

#[test]
fn entity_projection_web_reduces_speed() {
    check_entity_projection(6743, &[(20, -50.0)], "webify", |scene| {
        assert_eq!(scene.pilots[&PLAYER].ship.spec.max_velocity, spec().max_velocity * 0.5);
    });
}

#[test]
fn entity_projection_neutralizer_removes_charge() {
    check_entity_projection(6756, &[(97, 100.0)], "ewEnergyNeut", |scene| {
        let cap = scene.pilots[&PLAYER].modules.capacitor.as_ref().unwrap();
        assert!(cap.charge_at(LATER + 20 * SECOND) < spec().capacitor_capacity);
    });
}

#[test]
fn entity_projection_painter_increases_signature() {
    check_entity_projection(6754, &[(554, 50.0)], "ewTargetPaint", |scene| {
        assert_eq!(scene.pilots[&PLAYER].ship.spec.signature_radius, spec().signature_radius * 1.5);
    });
}

#[test]
fn entity_projection_damp_reduces_lock_range_and_resolution() {
    check_entity_projection(1878, &[(237, 0.5), (565, 0.75), (932, 1.0)], "ewRemoteSensorDamp", |scene| {
        let ship = &scene.pilots[&PLAYER].ship.spec;
        assert_eq!(ship.max_target_range, spec().max_target_range * 0.5);
        assert_eq!(ship.scan_resolution, spec().scan_resolution * 0.75);
    });
}

#[test]
fn entity_projection_tracking_disruptor_weakens_turrets() {
    check_entity_projection(
        6747,
        &[(351, -50.0), (349, -25.0), (767, -50.0)],
        "ewTrackingDisrupt",
        |scene| {
            assert_eq!(scene.pilots[&PLAYER].incoming.weapon_factors(), (0.5, 0.75, 0.5));
        },
    );
}

#[test]
fn entity_projection_ecm_jams_the_target() {
    check_entity_projection(6757, &[(238, 10.0)], "electronic", |scene| {
        assert_eq!(scene.pilots[&PLAYER].incoming.jammers(), [RAT_SHIP]);
    });
}

#[test]
fn two_npc_webs_stack_and_each_ends_independently() {
    use crate::npc::electronic::{Bindings, load};
    use serde_json::json;

    let mut scene = scene_with_a_player();
    let bindings = Bindings {
        effects: [(575, json!({"durationAttributeID": 513, "rangeAttributeID": 514}))].into(),
        ..Bindings::default()
    };
    let row = json!({"_key": rat_spec().type_id});
    let emitters = load(&row, &bindings, |id| match id {
        512 => Some(1.0),
        513 => Some(60_000.0),
        514 => Some(15_000.0),
        20 => Some(-50.0),
        _ => None,
    });
    Arc::get_mut(&mut scene.profiles)
        .unwrap()
        .electronic
        .insert(rat_spec().type_id, emitters.into_boxed_slice());
    let speed = scene.pilots[&PLAYER].ship.spec.max_velocity;
    let first_place = place_near(&mut scene, 8_000.0);
    let second_place = place_near(&mut scene, 11_000.0);
    let mut first_spec = rat_spec();
    first_spec.max_velocity = 0.0;
    let mut second_spec = first_spec.clone();
    second_spec.ship_id += 1;
    let mut second_identity = rat_identity(15_000.0);
    second_identity.combat.weapons[0].module_id = second_spec.ship_id;
    let (first, _) = scene
        .spawn_npc_with_behavior(first_spec, rat_identity(15_000.0), first_place, BELT_RAT, LATER)
        .unwrap();
    let (second, _) =
        scene.spawn_npc_with_behavior(second_spec, second_identity, second_place, BELT_RAT, LATER).unwrap();

    let told = run(&mut scene, LATER, 20);
    assert_eq!(
        notified(&told, "OnEwarStart").len(),
        2,
        "locks: {:?} {:?}",
        scene.locked_by(first),
        scene.locked_by(second)
    );
    let two_webs = speed * 0.5 * (1.0 - 0.5 * (-(1.0_f64 / 2.67).powi(2)).exp());
    assert!((scene.pilots[&PLAYER].ship.spec.max_velocity - two_webs).abs() < 1e-9);

    let at = LATER + 21 * SECOND;
    let ended = scene.destroy(first, Some(PLAYER), at);
    assert_eq!(notified(&ended, "OnEwarEnd").len(), 1);
    assert_eq!(scene.pilots[&PLAYER].ship.spec.max_velocity, speed * 0.5);

    let position = scene.pilots[&PLAYER].ship.position;
    scene.pilots.get_mut(&second).unwrap().ship.position =
        Vec3::new(position.x + 30_000.0, position.y, position.z);
    let ended = run(&mut scene, at, 1);
    assert_eq!(notified(&ended, "OnEwarEnd").len(), 1);
    assert_eq!(scene.pilots[&PLAYER].ship.spec.max_velocity, speed);
}

#[test]
fn entity_projection_web_requires_a_lock_and_range_and_ends_when_the_rat_leaves() {
    use crate::npc::electronic::{Bindings, load};
    use serde_json::json;
    let defs = Bindings {
        effects: [(575, json!({"durationAttributeID": 513, "rangeAttributeID": 514}))].into(),
        ..Bindings::default()
    };
    let row = json!({"_key": rat_spec().type_id});
    for (range, chance, lands, exit) in [
        (100.0, 1.0, false, "remove"),
        (15_000.0, 0.0, false, "remove"),
        (15_000.0, 1.0, true, "remove"),
        (15_000.0, 1.0, true, "death"),
        (15_000.0, 1.0, true, "target"),
        (15_000.0, 1.0, true, "unlock"),
    ] {
        let mut scene = scene_with_a_player();
        let emitters = load(&row, &defs, |id| match id {
            512 => Some(chance),
            513 => Some(60_000.0),
            514 => Some(range),
            20 => Some(-60.0),
            _ => None,
        });
        Arc::get_mut(&mut scene.profiles)
            .unwrap()
            .electronic
            .insert(rat_spec().type_id, emitters.into_boxed_slice());
        let place = place_near(&mut scene, 8_000.0);
        let (rat, _) = scene
            .spawn_npc_with_behavior(rat_spec(), rat_identity(15_000.0), place, BELT_RAT, LATER)
            .unwrap();
        let speed = scene.pilots[&PLAYER].ship.spec.max_velocity;
        assert!(notified(&scene.poll(LATER), "OnEwarStart").is_empty());
        let told = run(&mut scene, LATER, 20);
        assert_eq!(notified(&told, "OnEwarStart").len(), usize::from(lands));
        assert_eq!(notified(&told, "OnJamStart").len(), usize::from(lands));
        assert_eq!(scene.pilots[&PLAYER].ship.spec.max_velocity < speed, lands);
        let at = LATER + 21 * SECOND;
        if exit == "target" {
            scene.leave_without_scene_cleanup(PLAYER, crate::scene::Departure::Docked, at).unwrap();
            assert!(!scene.pilots[&rat].modules.active_or_pending_effects().any(|e| e.effect_id == 575));
            continue;
        }
        let ended = match exit {
            "death" => scene.destroy(rat, Some(PLAYER), at),
            "unlock" => scene.target_order(rat, Order::Remove(vec![spec().ship_id]), at),
            _ => scene.remove_npc(rat, at).unwrap(),
        };
        assert_eq!(notified(&ended, "OnJamEnd").len(), usize::from(lands));
        assert_eq!(notified(&ended, "OnEwarEnd").len(), usize::from(lands));
        assert_eq!(scene.pilots[&PLAYER].ship.spec.max_velocity, speed);
    }
}

#[test]
fn a_belt_rat_repairs_shield_at_cycle_start_and_armor_at_cycle_end_then_stops_with_combat() {
    check_belt_rat_self_repairs(6_884, 6_990);
}

#[test]
fn a_belt_rat_uses_legacy_self_repairs_on_their_own_layers_and_cycles() {
    check_belt_rat_self_repairs(2_196, 2_192);
}

fn check_belt_rat_self_repairs(armor_effect: i32, shield_effect: i32) {
    let mut scene = scene_with_a_player();
    let place = place_near(&mut scene, 8_000.0);
    let mut identity = rat_identity(15_000.0);
    identity.self_repairs.extend([
        NpcSelfRepair {
            effect_id: armor_effect,
            amount: 80.0,
            cycle_ms: 1_000.0,
            capacitor_cost: 0.0,
            delay_chance: 0.0,
        },
        NpcSelfRepair {
            effect_id: shield_effect,
            amount: 50.0,
            cycle_ms: 1_000.0,
            capacitor_cost: 0.0,
            delay_chance: 0.0,
        },
    ]);
    let (rat, _) = scene.spawn_npc_with_behavior(rat_spec(), identity, place, BELT_RAT, LATER).unwrap();
    scene.damage(RAT_SHIP, [0.0, 0.0, 1_500.0, 0.0], LATER);
    let damaged = scene.pilots[&rat].ship.health.layers_at(LATER);
    let mut now = LATER;
    let mut shield_started = false;
    for _ in 0..=12 * 4 {
        scene.poll(now);
        let pilot = &scene.pilots[&rat];
        let shield_cycle = pilot.modules.running.iter().find(|run| run.effect.effect_id == shield_effect);
        if let Some(run) = shield_cycle {
            let layers = pilot.ship.health.layers_at(now);
            assert!(layers.shield > damaged.shield, "shield booster did not apply at cycle start");
            assert_eq!(layers.armor, damaged.armor, "armor repair must wait for cycle end");
            assert_ne!(run.effect.module_id, RAT_SHIP, "self-repair shares the weapon module owner");
            shield_started = true;
            break;
        }
        now += SECOND / 4;
    }
    assert!(shield_started, "NPC did not start its shield self-effect in combat");

    run(&mut scene, now, 3);
    let after_cycle = scene.pilots[&rat].ship.health.layers_at(now + 3 * SECOND);
    assert!(after_cycle.shield > damaged.shield);
    assert!(after_cycle.armor > damaged.armor);
    assert!(after_cycle.shield <= scene.pilots[&rat].ship.health.vitals().shield_capacity);
    assert!(after_cycle.armor <= scene.pilots[&rat].ship.health.vitals().armor_hp);

    let leave_at = now + 3 * SECOND;
    scene.leave(PLAYER, crate::scene::Departure::Docked, leave_at);
    run(&mut scene, leave_at, 3);
    let stopped_armor = scene.pilots[&rat].ship.health.layers_at(leave_at + 3 * SECOND).armor;
    assert_eq!(stopped_armor, after_cycle.armor, "repair continued after the combat target left");
    assert!(
        !scene.pilots[&rat]
            .modules
            .running
            .iter()
            .any(|run| [armor_effect, shield_effect].contains(&run.effect.effect_id))
    );

    scene.remove_npc(rat, leave_at + 3 * SECOND).unwrap();
    assert!(!scene.pilots.contains_key(&rat));
}

#[test]
fn a_belt_rat_does_not_start_self_repair_without_a_combat_target() {
    let mut scene = scene_with_a_player();
    let place = place_near(&mut scene, 8_000.0);
    let mut identity = rat_identity(0.0);
    identity.self_repairs.push(NpcSelfRepair {
        effect_id: 6_884,
        amount: 80.0,
        cycle_ms: 1_000.0,
        capacitor_cost: 0.0,
        delay_chance: 0.0,
    });
    let (rat, _) = scene.spawn_npc_with_behavior(rat_spec(), identity, place, BELT_RAT, LATER).unwrap();
    scene.damage(RAT_SHIP, [0.0, 0.0, 1_500.0, 0.0], LATER);
    let damaged_armor = scene.pilots[&rat].ship.health.layers_at(LATER).armor;

    run(&mut scene, LATER, 3);

    assert_eq!(scene.pilots[&rat].ship.health.layers_at(LATER + 3 * SECOND).armor, damaged_armor);
    assert!(!scene.pilots[&rat].modules.running.iter().any(|run| run.effect.effect_id == 6_884));
}

#[test]
fn a_sots_active_tank_waits_for_layer_damage_and_then_starts_the_npc_self_repair_owner() {
    let mut scene = scene_with_a_player();
    let place = place_near(&mut scene, 8_000.0);
    let mut identity = rat_identity(15_000.0);
    identity.self_repairs.extend([
        NpcSelfRepair {
            effect_id: 6_884,
            amount: 80.0,
            cycle_ms: 1_000.0,
            capacitor_cost: 0.0,
            delay_chance: 0.0,
        },
        NpcSelfRepair {
            effect_id: 6_990,
            amount: 50.0,
            cycle_ms: 1_000.0,
            capacitor_cost: 0.0,
            delay_chance: 0.0,
        },
    ]);
    let mut sots_spec = rat_spec();
    sots_spec.scan_resolution = 1.0e12;
    let (rat, _) = scene.spawn_npc(sots_spec, identity, place, LATER);
    scene.lock(rat, spec().ship_id, &Order::Lock(spec().ship_id), LockOrigin::Player, LATER);
    assert!(!scene.locked_by(rat).is_empty(), "the test fixture must begin with a locked target");
    scene.give_behavior(rat, "Shadow Of The Serpent").unwrap();

    let _full_health = run(&mut scene, LATER, 3);
    assert!(
        !scene.pilots[&rat].modules.running.iter().any(|run| matches!(run.effect.effect_id, 6_884 | 6_990)),
        "SotS ActiveTank must remain damage-gated at full health"
    );

    let damaged_at = LATER + 15 * SECOND;
    scene.damage(RAT_SHIP, [0.0, 0.0, 1_500.0, 0.0], damaged_at);
    let damaged = scene.pilots[&rat].ship.health.layers_at(damaged_at);
    assert!(damaged.armor < scene.pilots[&rat].ship.health.vitals().armor_hp);
    run(&mut scene, damaged_at, 1);
    assert!(
        scene.pilots[&rat].modules.running.iter().any(|run| run.effect.effect_id == 6_884),
        "SotS ActiveTank did not start the profile's repair owner after armor damage"
    );
    let repaired_armor = scene.pilots[&rat].ship.health.layers_at(damaged_at + SECOND).armor;
    assert!(
        repaired_armor > damaged.armor,
        "one armor repair cycle must increase actual hull armor: before={}, after={repaired_armor}",
        damaged.armor
    );

    run(&mut scene, damaged_at + SECOND, 24);
    let fully_repaired = scene.pilots[&rat].ship.health.layers_at(damaged_at + 25 * SECOND);
    let armor_hp = scene.pilots[&rat].ship.health.vitals().armor_hp;
    assert_eq!(fully_repaired.armor, armor_hp, "the SotS armor tank must reach full armor");
    assert!(!scene.locked_by(rat).is_empty(), "the SotS combat target is still locked");
    assert!(
        !scene.pilots[&rat].modules.running.iter().any(|run| run.effect.effect_id == 6_884),
        "the ActiveTank owner must stop after its armor layer is full"
    );
}

#[test]
fn a_belt_rats_self_repair_delay_chance_can_skip_each_repair_cycle() {
    let mut scene = scene_with_a_player();
    let place = place_near(&mut scene, 8_000.0);
    let mut identity = rat_identity(15_000.0);
    identity.self_repairs.push(NpcSelfRepair {
        effect_id: 6_884,
        amount: 80.0,
        cycle_ms: 1_000.0,
        capacitor_cost: 0.0,
        delay_chance: 1.0,
    });
    let (rat, _) = scene.spawn_npc_with_behavior(rat_spec(), identity, place, BELT_RAT, LATER).unwrap();
    scene.damage(RAT_SHIP, [0.0, 0.0, 1_500.0, 0.0], LATER);
    let damaged_armor = scene.pilots[&rat].ship.health.layers_at(LATER).armor;

    run(&mut scene, LATER, 12);

    assert_eq!(scene.pilots[&rat].ship.health.layers_at(LATER + 12 * SECOND).armor, damaged_armor);
}

#[test]
fn a_player_session_cannot_run_a_forged_npc_self_repair_identity() {
    let mut scene = scene_with_a_player();
    let place = place_near(&mut scene, 8_000.0);
    scene.spawn_npc_with_behavior(rat_spec(), rat_identity(15_000.0), place, BELT_RAT, LATER).unwrap();
    let mut forged = NpcIdentity::default();
    forged.self_repairs.push(NpcSelfRepair {
        effect_id: 6_990,
        amount: 100.0,
        cycle_ms: 1_000.0,
        capacitor_cost: 0.0,
        delay_chance: 0.0,
    });
    scene.pilots.get_mut(&PLAYER).unwrap().ship.npc = Some(forged);
    scene.damage(spec().ship_id, [0.0, 0.0, 1_500.0, 0.0], LATER);
    let before = scene.pilots[&PLAYER].ship.health.layers_at(LATER).armor;

    run(&mut scene, LATER, 12);

    let player = &scene.pilots[&PLAYER];
    assert!(player.ship.health.layers_at(LATER + 12 * SECOND).armor <= before);
    assert!(!player.modules.running.iter().any(|run| matches!(run.effect.effect_id, 6_884 | 6_990)));
}

/// A rat that launches missiles of its own (a hull with `missileLaunchingForEntity`): the weapon of its identity flies a missile and has no rounds to spend.
fn missile_rat_identity(aggression_range: f64) -> NpcIdentity {
    let mut identity = rat_identity(aggression_range);
    let weapon = &mut identity.combat.weapons[0];
    // the effect the host gives the launcher of a hull (`missileLaunchingForEntity`), not the turret's: the brain has to work out the weapon from it
    weapon.effect_id = 569;
    weapon.turret = Turret {
        weapon_type_id: 5_678,
        fx: "effects.MissileDeployment".to_string(),
        raw_damage: [0.0, 0.0, 30.0, 0.0],
        optimal_range: 9_000.0,
        falloff: 0.0,
        tracking_speed: 0.0,
        signature_resolution: 40_000.0,
        charge: None,
        missile: Some(crate::missiles::Missile {
            charge_type_id: 209,
            group_id: 384,
            name: "Mjolnir Light Missile".to_string(),
            radius: 100.0,
            mass: 50.0,
            agility: 5.0,
            hit_points: 60.0,
            max_velocity: 4_500.0,
            flight_time_ms: 2_000.0,
            explosion_radius: 20.0,
            explosion_velocity: 1.0e9,
            damage_reduction_factor: 0.5,
            damage_reduction_sensitivity: 5.5,
            dot: None,
        }),
        spool: None,
        aoe: None,
        arc: None,
        requires_gunnery: true,
    };
    identity
}

#[test]
fn a_rat_that_launches_missiles_shows_the_player_each_missile_as_a_ball_and_the_missile_lands_on_the_player()
{
    let mut scene = scene_with_a_player();
    let place = place_near(&mut scene, 6_000.0);
    let (rat, _) = scene
        .spawn_npc_with_behavior(rat_spec(), missile_rat_identity(15_000.0), place, BELT_RAT, LATER)
        .unwrap();
    let told = run(&mut scene, LATER, 40);
    assert_eq!(scene.brains().unwrap().faults(rat), []);

    // the player is shown the missiles the rat fires: a ball and a launch each, in one update
    let launches = actions_named(&told, "LaunchMissile");
    assert!(launches.len() >= 3, "{} missiles in 40 s", launches.len());
    assert_eq!(launches[0][1..3], [Value::Long(spec().ship_id), Value::Long(RAT_SHIP)]);
    assert!(actions_named(&told, "AddBalls2").len() >= launches.len());
    // and they land: the damage of a missile reaches the player as that of another player's weapon, at the quality of a missile
    let hits = notified(&told, "OnDamageMessage");
    assert!(!hits.is_empty(), "no missile landed in 40 s");
    let message = &hits[0][0];
    assert_eq!(field(message, "attackType"), &Value::Str("otherPlayerWeapons".into()));
    assert_eq!(field(message, "source"), &Value::Long(RAT_SHIP));
    assert_eq!(field(message, "hitQuality"), &Value::Int(3));
    assert!(
        scene.pilots[&PLAYER].ship.health.layers_at(LATER + 40 * SECOND).shield
            < spec().vitals.shield_capacity
    );
    // it needed no round of ammunition: the missiles went on firing
    assert!(scene.missiles().count() < 3, "what is in flight is a few at most");
}

#[test]
fn a_rat_that_launches_missiles_closes_to_the_missiles_reach_when_it_locks_from_further_off() {
    // the rat locks the player from 13 km (it attacks at 15 km) but its missiles go 9 km: the launcher is refused until the rat is in reach, and then it fires
    let mut scene = scene_with_a_player();
    let place = place_near(&mut scene, 13_000.0);
    let (rat, _) = scene
        .spawn_npc_with_behavior(rat_spec(), missile_rat_identity(15_000.0), place, BELT_RAT, LATER)
        .unwrap();
    let told = run(&mut scene, LATER, 90);
    assert_eq!(scene.brains().unwrap().faults(rat), []);
    assert!(!actions_named(&told, "LaunchMissile").is_empty(), "the rat never launched a missile from 13 km");
    assert!(!notified(&told, "OnDamageMessage").is_empty(), "no missile landed in 90 s");
}

/// A player whose ship has next to nothing to lose: one hit takes the last of its hull.
fn fragile_scene() -> Scene {
    let mut ship = spec();
    ship.vitals.shield_capacity = 0.0;
    ship.vitals.armor_hp = 0.0;
    ship.vitals.structure_hp = 5.0;
    let mut scene = Scene::new(system());
    scene.undock(PLAYER, ship, STATION, NOON).unwrap();
    scene.bind(PLAYER, NOON);
    scene
}

#[test]
fn a_rat_that_takes_the_last_of_a_pilots_hull_destroys_the_ship_and_leaves_it_alone_after() {
    let mut scene = fragile_scene();
    let place = place_near(&mut scene, 8_000.0);
    let (rat, _) =
        scene.spawn_npc_with_behavior(rat_spec(), rat_identity(15_000.0), place, BELT_RAT, LATER).unwrap();
    let told = run(&mut scene, LATER, 40);
    assert_eq!(scene.brains().unwrap().faults(rat), []);
    let destroyed: Vec<&Out> = told.iter().filter(|out| matches!(out, Out::Destroyed { .. })).collect();
    assert_eq!(destroyed.len(), 1, "{told:?}");
    let Out::Destroyed { session, ship_id, killer_ship, .. } = destroyed[0] else { unreachable!() };
    assert_eq!((*session, *ship_id, *killer_ship), (PLAYER, spec().ship_id, Some(RAT_SHIP)));
    assert!(!scene.contains(PLAYER));
    // the shot is told before the ship goes, and the rat shoots no more
    let last_hit =
        told.iter().rposition(|out| matches!(out, Out::Notify { name: "OnDamageMessage", .. })).unwrap();
    let gone = told.iter().position(|out| matches!(out, Out::Destroyed { .. })).unwrap();
    assert!(last_hit < gone, "the damage message comes first");
    let after = run(&mut scene, LATER + 60 * SECOND, 20);
    assert!(after.is_empty(), "{after:?}");
    assert_eq!(scene.brains().unwrap().faults(rat), []);
}

#[test]
fn a_ship_that_is_not_destroyed_by_a_shot_that_leaves_hull() {
    let mut scene = scene_with_a_player();
    let place = place_near(&mut scene, 8_000.0);
    scene.spawn_npc_with_behavior(rat_spec(), rat_identity(15_000.0), place, BELT_RAT, LATER).unwrap();
    let told = run(&mut scene, LATER, 40);
    assert!(!told.iter().any(|out| matches!(out, Out::Destroyed { .. })));
    assert!(scene.contains(PLAYER));
}

#[test]
fn a_blood_visionary_orbiting_a_still_cockroach_hits_it() {
    // the figures the live npc walk read (SDE typeDogma 23245 and 11019)
    let mut scene = Scene::new(system());
    let mut player = spec();
    player.signature_radius = 30.0;
    player.max_velocity = 1_000.0;
    player.vitals.shield_capacity = 50_000.0;
    scene.undock(PLAYER, player, STATION, NOON).unwrap();
    scene.bind(PLAYER, NOON);
    let place = place_near(&mut scene, 8_000.0);
    let mut hull = rat_spec();
    hull.max_velocity = 1_600.0;
    hull.signature_radius = 83.0;
    let mut identity = rat_identity(15_000.0);
    let weapon = &mut identity.combat.weapons[0];
    weapon.cycle_ms = 2_500.0;
    weapon.turret.optimal_range = 7_500.0;
    weapon.turret.falloff = 2_000.0;
    weapon.turret.tracking_speed = 0.197;
    weapon.turret.signature_resolution = 40.0;
    let (rat, _) = scene.spawn_npc_with_behavior(hull, identity, place, BELT_RAT, LATER).unwrap();
    let told = run(&mut scene, LATER, 120);
    assert_eq!(scene.brains().unwrap().faults(rat), []);
    let shots = notified(&told, "OnDamageMessage");
    let hit = shots.iter().filter(|m| field(&m[0], "hitQuality") != &Value::Int(0)).count();
    assert!(hit > 0, "{} shots, none hit", shots.len());
}
