use eve_marshal::Value;

use super::*;
use crate::brains::rat_tests::{
    LATER, PLAYER, RAT_SHIP, SECOND, actions_named, notified, place_near, rat_identity, rat_spec, run,
    scene_with_a_player,
};
use crate::health::{Condition, Resonances, Vitals};
use crate::scene::Departure;
use crate::weapons::Turret;

const DRONE_SHIP: i64 = 9_988_400_003_716;

/// A Hobgoblin I as the reference recorded it (`drone_flight.json`): 2,800 m/s, 15 m across, and a laser that does 32 thermal a shot every four seconds out to 2,100 m.
fn hobgoblin() -> ShipSpec {
    let mut drone = crate::scene::tests::spec();
    drone.ship_id = DRONE_SHIP;
    drone.character_id = 0;
    drone.type_id = 2454;
    drone.group_id = 100;
    drone.category_id = 18;
    drone.name = "Hobgoblin I".to_string();
    drone.radius = 15.0;
    drone.mass = 3_000.0;
    drone.max_velocity = 2_800.0;
    drone.agility = 100.0;
    drone.modules = Vec::new();
    drone.vitals = Vitals {
        shield_capacity: 50.0,
        armor_hp: 90.0,
        structure_hp: 200.0,
        resonances: Resonances { shield: [0.5; 4], armor: [0.5; 4], structure: [0.5; 4] },
        armor_pinned: false,
    };
    drone.condition = Condition::FULL;
    drone
}

fn laser() -> NpcWeapon {
    NpcWeapon {
        module_id: DRONE_SHIP,
        effect_id: 10,
        cycle_ms: 4_000.0,
        capacitor_need: 0.0,
        turret: Turret {
            weapon_type_id: 2454,
            fx: "effects.Laser".to_string(),
            raw_damage: [0.0, 32.0, 0.0, 0.0],
            optimal_range: 2_100.0,
            falloff: 2_000.0,
            tracking_speed: 1.815,
            signature_resolution: 25.0,
            charge: None,
            missile: None,
            spool: None,
            aoe: None,
            arc: None,
            requires_gunnery: true,
        },
    }
}

fn launched() -> (Scene, SessionId, Vec<Out>) {
    let mut scene = scene_with_a_player();
    let flight = DroneFlight {
        weapon: Some(laser()),
        graphic_id: 1_099,
        orbit_distance: 700.0,
        attack_range: 2_800.0,
        cruise_fraction: 660.0 / 2_800.0,
        work: DroneWorkProfile::default(),
        effect: None,
    };
    let (drone, told) = scene.launch_drone(PLAYER, hobgoblin(), flight, LATER).unwrap();
    (scene, drone, told)
}

#[test]
fn repeated_ballpark_refresh_restores_live_drones_and_visible_traces() {
    use crate::wire::{id, int, list, word};

    fn field<'a>(value: &'a Value, label: &str) -> &'a Value {
        let Value::Dict(entries) = value else { panic!("expected a dictionary") };
        entries
            .iter()
            .find(|(key, _)| matches!(key, Value::Str(name) if name == label))
            .map(|(_, v)| v)
            .unwrap()
    }

    let (mut scene, _, _) = launched();
    let observer = PLAYER + 50;
    let player = crate::scene::tests::spec();
    let ship = &scene.pilots[&PLAYER].ship;
    let p = ship.position;
    let system = scene.solar_system_id();
    let trace = crate::link::AbyssalTrace {
        solar_system_id: system,
        item_id: 98_901,
        type_id: 48_964,
        group_id: 1991,
        category_id: 2,
        owner_id: player.owner_id,
        radius: 50.0,
        position: [p.x + 2000.0, p.y, p.z],
        velocity: [0.0; 3],
        direction: [1.0, 0.0, 0.0],
        target_point: None,
        speed_fraction: 0.0,
        game_mode_id: 2,
        filament_type_id: 47_761,
        difficulty_tier: 1,
        expires_at_ms: i64::MAX,
    };
    let mut placement = crate::scene::tests::structure_placement(&scene, LATER);
    placement.position = [p.x + 100_000.0, p.y, p.z];
    let structure_id = placement.structure_id;
    scene.place_structure(placement, LATER);
    scene.control_structure(observer, system, structure_id, player.character_id + 1, true, 1, LATER);
    scene.bind(observer, LATER);
    scene.ensure_abyssal_trace(trace.clone(), LATER).unwrap();
    scene
        .ensure_abyssal_trace(
            crate::link::AbyssalTrace {
                item_id: trace.item_id + 1,
                position: [p.x + 1.0e10, p.y, p.z],
                ..trace.clone()
            },
            LATER,
        )
        .unwrap();

    for _ in 0..2 {
        for session in [PLAYER, observer] {
            let updates = scene.update_state(session, LATER);
            let states = actions_named(&updates, "SetState");
            let [state] = states.as_slice() else { panic!("expected one complete state") };
            let [Value::Object { args: bag, .. }] = state.as_slice() else { panic!("expected SetState bag") };
            let Value::Object { name, args: rowset } = field(bag, "droneState") else {
                panic!("expected drone rowset")
            };
            assert_eq!(**name, word("eve.common.script.sys.rowset.Rowset"));
            assert_eq!(
                field(rowset, "lines"),
                &list([list([
                    id(DRONE_SHIP),
                    int(player.owner_id),
                    id(player.ship_id),
                    int(0),
                    int(2454),
                    int(player.owner_id),
                    Value::None,
                ])])
            );

            let state_index = updates
                .iter()
                .position(|out| !actions_named(std::slice::from_ref(out), "SetState").is_empty())
                .unwrap();
            let adds = actions_named(&updates[state_index + 1..], "AddBalls2");
            let [add] = adds.as_slice() else { panic!("expected one visible trace after SetState") };
            let [Value::Tuple(data)] = add.as_slice() else { panic!("expected AddBalls2 payload") };
            let [Value::Buffer(_), Value::List(entries)] = data.as_slice() else {
                panic!("expected the trace ball and its slim item")
            };
            let [slim] = entries.as_slice() else { panic!("expected one trace slim item") };
            assert_eq!(field(slim, "itemID"), &id(trace.item_id));
            assert_eq!(actions_named(&updates, "AddBalls2").len(), 1);
            assert!(scene.reconcile_abyssal_traces(LATER).is_empty());
        }
    }
}

#[test]
fn an_existing_drone_attack_task_cannot_hurt_a_tethered_ship() {
    let (mut scene, drone, _) = launched();
    let mut target = crate::scene::tests::spec();
    target.ship_id += 200;
    target.character_id += 200;
    target.max_velocity = 0.0;
    target.modules.clear();
    let target_id = target.ship_id;
    let target_session = PLAYER + 200;
    let p = scene.pilots[&drone].ship.position;
    scene.enter_in_space(target_session, target, [p.x + 100.0, p.y, p.z], [0.0, 0.0, 1.0], LATER).unwrap();
    let mut structure = crate::scene::tests::structure_placement(&scene, LATER);
    structure.position = [p.x + 100.0 + structure.radius + 47.0 + 500.0, p.y, p.z];
    let structure_id = structure.structure_id;
    scene.place_structure(structure, LATER);
    scene.set_tether_policy(
        target_session,
        0,
        60_000,
        vec![crate::link::TetherCandidate { structure_id, range: 1_000.0 }],
        LATER,
    );
    assert_eq!(scene.confirm_tether(target_session, target_id, structure_id, LATER).0, 1);
    assert!(scene.is_tethered(target_id, LATER));
    scene.engage(drone, target_id, LATER);
    for second in 1..=5 {
        scene.poll(LATER + second * SECOND);
    }
    assert_eq!(
        Scene::condition_of(&scene.pilots[&target_session], LATER + 5 * SECOND),
        crate::health::Condition::FULL
    );
}

#[test]
fn a_drone_starting_an_offensive_effect_breaks_its_controllers_tether() {
    let mut scene = scene_with_a_player();
    scene.pilots.get_mut(&PLAYER).unwrap().ship.spec.corporation_id = 1_000_006;
    let drone = launched_with(&mut scene, webber());
    spawn_rat_at(&mut scene, RAT_SHIP, 2_000.0);
    let p = scene.pilots[&PLAYER].ship.position;
    let mut structure = crate::scene::tests::structure_placement(&scene, LATER);
    structure.position = [p.x - structure.radius - 47.0 - 500.0, p.y, p.z];
    let structure_id = structure.structure_id;
    scene.place_structure(structure, LATER);
    let candidates = vec![crate::link::TetherCandidate { structure_id, range: 10_000.0 }];
    scene.set_tether_policy(PLAYER, 0, 60_000, candidates.clone(), LATER);
    let ship_id = scene.pilots[&PLAYER].ship.spec.ship_id;
    assert_eq!(scene.confirm_tether(PLAYER, ship_id, structure_id, LATER).0, 1);
    assert!(scene.is_tethered(ship_id, LATER));
    let sent = scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Engage { target: RAT_SHIP }, LATER);
    assert_eq!(result_of(&sent), [(DRONE_SHIP, None)]);
    let immediate_changes = sent
        .iter()
        .filter(|out| {
            matches!(out,
        Out::TetherChanged { session: PLAYER, previous_structure_id, structure_id: 0, .. }
        if *previous_structure_id == structure_id)
        })
        .count();
    assert!(immediate_changes <= 1);
    let mut disengaged_at = (immediate_changes == 1).then_some(LATER);
    for tenth in 1..=100 {
        if disengaged_at.is_some() {
            break;
        }
        let at = LATER + tenth * SECOND / 10;
        let told = scene.poll(at);
        let changes = told
            .iter()
            .filter(|out| {
                matches!(out,
            Out::TetherChanged { session: PLAYER, previous_structure_id, structure_id: 0, .. }
            if *previous_structure_id == structure_id)
            })
            .count();
        if changes > 0 {
            assert_eq!(changes, 1);
            disengaged_at = Some(at);
            break;
        }
    }
    let at = disengaged_at.expect("the drone started its offensive cycle");
    assert!(scene.drone_is_attacking(drone));
    let stale_grant = scene.set_tether_policy(PLAYER, 0, 60_000, candidates.clone(), at);
    assert!(
        !stale_grant
            .iter()
            .any(|out| matches!(out, Out::TetherChanged { structure_id, .. } if *structure_id != 0))
    );
    assert!(!scene.is_tethered(scene.pilots[&PLAYER].ship.spec.ship_id, at));
    scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::ReturnHome, at);
    assert!(!scene.drone_is_attacking(drone));
    assert!(scene.tick_tethers(at).is_empty(), "the stale grant does not survive the attack");
    let refreshed = scene.set_tether_policy(PLAYER, 0, 60_000, candidates, at);
    assert!(refreshed.iter().any(|out| matches!(out, Out::TetherChanged { session: PLAYER, structure_id: id, .. } if *id == structure_id)));
}

fn work_drone() -> (Scene, SessionId, Vec<Out>) {
    let (mut scene, drone, outputs) = launched();
    scene.drones.get_mut(&drone).expect("launched drone").work = DroneWorkProfile {
        mining_amount_m3: 25.0,
        cycle_ms: 60_000.0,
        waste_multiplier: 0.0,
        waste_probability: 0.0,
        salvage_access_bonus: 3.0,
    };
    (scene, drone, outputs)
}

fn ore_asteroid(id: i64, position: Vec3, units_remaining: i64) -> crate::wreck::Asteroid {
    crate::wreck::Asteroid {
        id,
        type_id: 0,
        group_id: 0,
        category_id: 0,
        name: "Test ore".into(),
        graphic_id: None,
        position,
        direction: Vec3::new(1.0, 0.0, 0.0),
        radius: 10.0,
        units_remaining,
    }
}
fn for_the_player(told: &[Out]) -> Vec<Out> {
    told.iter().filter(|o| o.session() == PLAYER).cloned().collect()
}

fn names_of(told: &[Out]) -> Vec<String> {
    told.iter()
        .filter_map(|out| match out {
            Out::Notify { name: "DoDestinyUpdate", args, .. } => Some(args),
            _ => None,
        })
        .flat_map(|args| {
            let Some(Value::List(actions)) = args.first() else { return Vec::new() };
            actions
                .iter()
                .filter_map(|action| {
                    let Value::Tuple(pair) = action else { return None };
                    let Value::Tuple(inner) = &pair[1] else { return None };
                    let Value::Str(name) = &inner[0] else { return None };
                    Some(name.to_string())
                })
                .collect()
        })
        .collect()
}

fn states(told: &[Out]) -> Vec<i64> {
    notified(told, "OnDroneStateChange")
        .into_iter()
        .filter_map(|args| match args.get(3) {
            Some(Value::Int(state)) => Some(*state),
            Some(Value::Long(state)) => Some(*state),
            _ => None,
        })
        .collect()
}

#[test]
fn a_drone_is_told_to_its_controller_as_the_reference_tells_it_and_circles_the_ship_at_the_speed_of_its_cruise()
 {
    let (scene, drone, told) = launched();
    let told = for_the_player(&told);
    // one update adds the ball and says it is idle, the next sets it circling at a fraction of its speed (what the recorded launch is)
    let updates: Vec<Vec<String>> = told.iter().map(|out| names_of(std::slice::from_ref(out))).collect();
    assert_eq!(updates, [vec!["OnDroneStateChange", "AddBalls2"], vec!["Orbit", "SetSpeedFraction"]]);
    let orbit = &actions_named(&told, "Orbit")[0];
    assert_eq!(
        orbit[..],
        [Value::Long(DRONE_SHIP), Value::Long(crate::scene::tests::spec().ship_id), Value::Int(700)]
    );
    let fraction = &actions_named(&told, "SetSpeedFraction")[0];
    assert_eq!(fraction[1], Value::Real(660.0 / 2_800.0)); // the drone is of the controller, not a ship that could be locked as a pilot's
    assert_eq!(scene.drones_of(PLAYER), [DRONE_SHIP]);
    assert_eq!(scene.controller_of_drone(drone), Some(PLAYER));
    // its slim item is the drone's: the type's name and graphic and what it is doing
    let added = &actions_named(&told, "AddBalls2")[0];
    let Value::Tuple(parts) = &added[0] else { panic!("{added:?}") };
    let Value::List(slims) = &parts[1] else { panic!("{parts:?}") };
    let Value::Tuple(slim) = &slims[0] else { panic!("{slims:?}") };
    let Value::Dict(entries) = &slim[0] else { panic!("{slim:?}") };
    let entry = |name: &str| {
        entries.iter().find(|(k, _)| matches!(k, Value::Str(n) if n == name)).map(|(_, v)| v.clone())
    };
    assert_eq!(entry("name"), Some(Value::WString("Hobgoblin I".into())));
    assert_eq!(
        (entry("graphicID"), entry("activityState"), entry("categoryID")),
        (Some(Value::Int(1_099)), Some(Value::Int(0)), Some(Value::Int(18)))
    );
}

#[test]
fn a_drone_sent_at_a_rat_flies_at_it_fights_and_kills_it_and_the_pilots_log_tells_the_drones_shots_as_its_own()
 {
    let (mut scene, drone, _) = launched();
    let mut rat = rat_spec();
    // fifteen points of hull and nothing else: one hit of a drone kills it
    rat.vitals = Vitals {
        shield_capacity: 0.0,
        armor_hp: 0.0,
        structure_hp: 15.0,
        resonances: Resonances { shield: [1.0; 4], armor: [1.0; 4], structure: [1.0; 4] },
        armor_pinned: false,
    };
    let place = place_near(&mut scene, 1_500.0);
    let (rat_session, _) = scene.spawn_npc(rat, rat_identity(0.0), place, LATER);
    let sent = scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Engage { target: RAT_SHIP }, LATER);
    let sent = for_the_player(&sent);
    // at 1,500 m the rat is within the laser's 2,100 m: the drone is told as fighting at once, circling the rat at full speed
    assert_eq!(states(&sent), [COMBAT as i64]);
    assert_eq!(
        actions_named(&sent, "Orbit")[0][..],
        [Value::Long(DRONE_SHIP), Value::Long(RAT_SHIP), Value::Int(700)]
    );
    assert_eq!(actions_named(&sent, "SetSpeedFraction")[0][1], Value::Real(1.0));
    let results = sent.iter().find_map(|out| match out {
        Out::DroneResults { results, command, .. } => Some((*command, results.clone())),
        _ => None,
    });
    assert_eq!(results, Some((1, vec![(DRONE_SHIP, None)])));

    let mut everything = Vec::new();
    let mut now = LATER + SECOND / 4;
    while now <= LATER + 40 * SECOND {
        everything.extend(scene.poll(now));
        now += SECOND / 4;
    }
    let told = for_the_player(&everything);
    // the pilot's combat log has the drone's shot as its own, and the rat is gone
    let hits = notified(&told, "OnDamageMessage");
    assert!(!hits.is_empty(), "the drone never hit");
    let Some(Value::Dict(first)) = hits[0].first() else { panic!("{hits:?}") };
    let field = |name: &str| {
        first.iter().find(|(k, _)| matches!(k, Value::Str(n) if n == name)).map(|(_, v)| v.clone())
    };
    assert_eq!(field("attackType"), Some(Value::Str("me".into())));
    assert_eq!(field("source"), Some(Value::Long(DRONE_SHIP)));
    assert_eq!(field("target"), Some(Value::Long(RAT_SHIP)));
    assert_eq!(field("weapon"), Some(Value::Int(2_454)));
    assert!(
        scene.session_of(RAT_SHIP).is_none() && !scene.pilots.contains_key(&rat_session),
        "the rat is destroyed"
    );
    // the kill is the pilot's: the host is told its ship did it, not the drone
    assert!(everything.iter().any(|o| matches!(o, Out::Destroyed { ship_id, killer_ship, .. } if *ship_id == RAT_SHIP && *killer_ship == Some(crate::scene::tests::spec().ship_id))));
    // then the drone is idle again and circles its controller
    assert_eq!(states(&told).last(), Some(&0));
    assert!(
        actions_named(&told, "Orbit")
            .iter()
            .any(|a| a[1] == Value::Long(crate::scene::tests::spec().ship_id))
    );
    assert_eq!(scene.activity_of(drone), IDLE);
}

#[test]
fn a_controller_refresh_changes_the_next_shot_without_restarting_the_drone() {
    let (mut scene, drone, _) = launched();
    let mut weapon = laser();
    weapon.turret.raw_damage[1] = 53.76;
    let next = LATER + SECOND;
    scene.drones.get_mut(&drone).unwrap().next_shot = next;
    let ship = scene.pilots[&PLAYER].ship.spec.clone();
    scene.refresh_ship(PLAYER, ship, None, vec![weapon], LATER);
    assert_eq!(scene.drones[&drone].next_shot, next);
    assert_eq!(scene.drone_effect(drone, RAT_SHIP).unwrap().turret.unwrap().raw_damage[1], 53.76);
}

#[test]
fn a_drone_whose_controller_deals_no_drone_damage_does_not_kill_the_rat_it_fights() {
    let (mut scene, _drone, _) = launched();
    scene.pilots.get_mut(&PLAYER).expect("the controller is in space").ship.spec.drone_damage_multiplier =
        0.0;
    let mut rat = rat_spec();
    rat.vitals = Vitals {
        shield_capacity: 0.0,
        armor_hp: 0.0,
        structure_hp: 15.0,
        resonances: Resonances { shield: [1.0; 4], armor: [1.0; 4], structure: [1.0; 4] },
        armor_pinned: false,
    };
    let place = place_near(&mut scene, 1_500.0);
    let (rat_session, _) = scene.spawn_npc(rat, rat_identity(0.0), place, LATER);
    let _ = scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Engage { target: RAT_SHIP }, LATER);

    let mut everything = Vec::new();
    let mut now = LATER + SECOND / 4;
    while now <= LATER + 40 * SECOND {
        everything.extend(scene.poll(now));
        now += SECOND / 4;
    }
    assert!(
        !everything.iter().any(|o| matches!(o, Out::Destroyed { ship_id, .. } if *ship_id == RAT_SHIP)),
        "the rat survives: the drone deals no damage"
    );
    assert!(scene.session_of(RAT_SHIP).is_some() && scene.pilots.contains_key(&rat_session));
}

#[test]
fn a_drone_brought_to_the_bay_is_scooped_once_it_is_near_and_the_host_is_told() {
    let (mut scene, _, _) = launched();
    assert!(scene.damage_resolved(DRONE_SHIP, 165.0, LATER).1.is_some());
    let sent = scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::ReturnBay, LATER);
    assert_eq!(states(&for_the_player(&sent)), [DEPARTING as i64]);
    let told = run(&mut scene, LATER + SECOND / 4, 3);
    assert!(
        told.iter().any(|o| matches!(o, Out::DroneScooped { drone_id, condition, .. }
            if *drone_id == DRONE_SHIP && condition.damage == 0.125 && condition.armor_damage == 1.0)),
        "{told:?}"
    );
    assert!(!names_of(&told).contains(&"RemoveBalls".to_string()));
    assert!(scene.session_of(DRONE_SHIP).is_some());
    assert_eq!(told.iter().filter(|o| matches!(o, Out::DroneScooped { .. })).count(), 1);
    let drone = scene.session_of(DRONE_SHIP).unwrap();
    assert!(scene.finish_scoop(PLAYER + 1, drone, true, LATER + 4 * SECOND).is_empty());
    assert!(scene.damage_resolved(DRONE_SHIP, 500.0, LATER + 4 * SECOND).1.is_none());
    let told = scene.finish_scoop(PLAYER, drone, true, LATER + 4 * SECOND);
    assert!(names_of(&told).contains(&"RemoveBalls".to_string()));
    assert!(scene.drones_of(PLAYER).is_empty());
    assert!(scene.session_of(DRONE_SHIP).is_none());
}

#[test]
fn a_fast_drone_brought_to_the_bay_flies_into_reach_and_is_scooped() {
    let mut scene = scene_with_a_player();
    let here = hold_the_controller(&mut scene);
    let mut drone = hobgoblin();
    drone.max_velocity = 3_500.0;
    let flight = DroneFlight {
        weapon: Some(laser()),
        graphic_id: 1_099,
        orbit_distance: 700.0,
        attack_range: 2_800.0,
        cruise_fraction: 660.0 / 3_500.0,
        work: DroneWorkProfile::default(),
        effect: None,
    };
    scene.launch_drone(PLAYER, drone, flight, LATER).unwrap();
    let session = scene.session_of(DRONE_SHIP).unwrap();
    // Start outside scoop range independently of the radius of a full-speed home orbit.
    let at = LATER + 20 * SECOND;
    scene.settle_all(at);
    let ship = &mut scene.pilots.get_mut(&session).unwrap().ship;
    ship.position = Vec3::new(here.x + 5_000.0, here.y, here.z);
    assert!(scene.apart(session, PLAYER).unwrap() > SCOOP_DISTANCE);
    let sent = scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::ReturnBay, at);
    assert!(names_of(&sent).contains(&"FollowBall".to_string()), "{sent:?}");
    let told = run(&mut scene, LATER + 20 * SECOND, 20);
    assert!(
        told.iter().any(|o| matches!(o, Out::DroneScooped { drone_id, .. } if *drone_id == DRONE_SHIP)),
        "the drone stayed {:?} m off its controller",
        scene.apart(session, PLAYER)
    );
}

#[test]
fn an_order_to_a_ship_that_is_not_a_drone_of_the_pilot_is_refused_for_that_ship_alone() {
    let (mut scene, _, _) = launched();
    let place = place_near(&mut scene, 1_500.0);
    scene.spawn_npc(rat_spec(), rat_identity(0.0), place, LATER);
    let told = scene.drone_command(PLAYER, &[DRONE_SHIP, RAT_SHIP, 12_345], DroneCommand::ReturnHome, LATER);
    let results = told.iter().find_map(|out| match out {
        Out::DroneResults { results, .. } => Some(results.clone()),
        _ => None,
    });
    assert_eq!(
        results,
        Some(vec![(DRONE_SHIP, None), (RAT_SHIP, Some("NOT_CONTROLLED")), (12_345, Some("NOT_CONTROLLED"))])
    );
    // and a pilot does not send its drones at itself
    let at_itself = scene.drone_command(
        PLAYER,
        &[DRONE_SHIP],
        DroneCommand::Engage { target: crate::scene::tests::spec().ship_id },
        LATER,
    );
    assert!(at_itself.iter().any(|o| matches!(o, Out::DroneResults { results, .. } if results == &vec![(DRONE_SHIP, Some("NO_TARGET"))])));
}

fn spawn_rat_at(scene: &mut Scene, ship_id: i64, distance: f64) -> SessionId {
    let mut rat = rat_spec();
    rat.ship_id = ship_id;
    // from where the pilot is when the order is given (the ship is flying: the place the other tests use is where it was at noon)
    let position = scene.ship(PLAYER, LATER).unwrap().position;
    let place = NpcPlace::at_rest(Vec3::new(position.x + distance, position.y, position.z));
    scene.spawn_npc(rat, rat_identity(0.0), place, LATER).0
}

fn result_of(told: &[Out]) -> Vec<(i64, Option<&'static str>)> {
    told.iter()
        .find_map(|out| match out {
            Out::DroneResults { results, .. } => Some(results.clone()),
            _ => None,
        })
        .unwrap_or_default()
}

fn target_of_the_state(told: &[Out]) -> Option<Value> {
    notified(told, "OnDroneStateChange").last().and_then(|args| args.get(6).cloned())
}

#[test]
fn an_order_to_engage_with_nothing_locked_sends_the_drone_at_the_nearest_npc_it_finds_by_itself() {
    let (mut scene, _, _) = launched();
    // the farther rat is placed first: it is the nearer that is found
    spawn_rat_at(&mut scene, RAT_SHIP + 1, 9_000.0);
    spawn_rat_at(&mut scene, RAT_SHIP, 3_000.0);
    let sent = scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Engage { target: 0 }, LATER);
    assert_eq!(result_of(&sent), [(DRONE_SHIP, None)]);
    let told = for_the_player(&sent);
    assert_eq!(target_of_the_state(&told), Some(Value::Long(RAT_SHIP)), "{told:?}");
    // it flies at the rat it found and circles it, as when it is sent at it by name
    assert_eq!(actions_named(&told, "Orbit")[0][..2], [Value::Long(DRONE_SHIP), Value::Long(RAT_SHIP)]);
    assert_eq!(scene.drones[&scene.session_of(DRONE_SHIP).unwrap()].task, Task::Engage { target: RAT_SHIP });
}

#[test]
fn the_drones_look_for_those_that_attacked_the_pilot_before_the_nearest_and_never_beyond_their_range() {
    let (mut scene, _, _) = launched();
    spawn_rat_at(&mut scene, RAT_SHIP, 3_000.0);
    spawn_rat_at(&mut scene, RAT_SHIP + 1, 8_000.0);
    // a rat out of reach is nobody's to find, though it is the one that attacked
    spawn_rat_at(&mut scene, RAT_SHIP + 2, 45_000.0);
    let attacker = |ship: i64| crate::weapons::Aggression {
        attacker_ship: ship,
        target_ship: crate::scene::tests::spec().ship_id,
        module_type_id: 1,
        source_owner_id: 0,
        target_type_id: 0,
    };
    scene.drone_threats.insert(PLAYER, vec![(RAT_SHIP + 1, LATER), (RAT_SHIP + 2, LATER)]);
    assert_eq!(
        scene.opponents_of_with_range(PLAYER, LATER, CONTROL_RANGE),
        [RAT_SHIP + 1, RAT_SHIP],
        "the one that attacked, then the nearest; not the one out of range"
    );
    let _ = attacker;
    // what was long ago is forgotten
    assert_eq!(
        scene.opponents_of_with_range(PLAYER, LATER + 31 * SECOND, CONTROL_RANGE),
        [RAT_SHIP, RAT_SHIP + 1]
    );
}

#[test]
fn an_order_to_engage_with_nothing_locked_and_nobody_there_is_refused_for_the_drone() {
    let (mut scene, _, _) = launched();
    let sent = scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Engage { target: 0 }, LATER);
    assert_eq!(result_of(&sent), [(DRONE_SHIP, Some("NO_OPPONENT"))]);
    assert!(states(&for_the_player(&sent)).is_empty(), "nothing is told of a drone that took no order");
    // a target that is named and not there is the other refusal
    let named = scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Engage { target: 12_345 }, LATER);
    assert_eq!(result_of(&named), [(DRONE_SHIP, Some("NO_TARGET"))]);
}

#[test]
fn an_order_to_engage_a_target_beyond_the_control_range_is_refused_for_the_drone() {
    let (mut scene, _, _) = launched();
    spawn_rat_at(&mut scene, RAT_SHIP, 25_000.0);
    let sent = scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Engage { target: RAT_SHIP }, LATER);
    assert_eq!(result_of(&sent), [(DRONE_SHIP, Some("OUT_OF_RANGE"))]);
    assert!(states(&for_the_player(&sent)).is_empty(), "nothing is told of a drone that took no order");
    // nearer than 20 km it is taken
    let (mut scene, _, _) = launched();
    spawn_rat_at(&mut scene, RAT_SHIP, 15_000.0);
    let sent = scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Engage { target: RAT_SHIP }, LATER);
    assert_eq!(result_of(&sent), [(DRONE_SHIP, None)]);
}

#[test]
fn a_drone_link_augmentor_range_allows_a_command_beyond_twenty_kilometers() {
    let (mut scene, _, _) = launched();
    spawn_rat_at(&mut scene, RAT_SHIP, 25_000.0);
    let sent = scene.drone_command_with_range(
        PLAYER,
        &[DRONE_SHIP],
        DroneCommand::Engage { target: RAT_SHIP },
        40_000.0,
        LATER,
    );
    assert_eq!(result_of(&sent), [(DRONE_SHIP, None)]);
}

#[test]
fn a_drone_link_augmentor_range_finds_unlocked_targets_beyond_twenty_kilometers() {
    let (mut scene, _, _) = launched();
    spawn_rat_at(&mut scene, RAT_SHIP, 25_000.0);
    let sent = scene.drone_command_with_range(
        PLAYER,
        &[DRONE_SHIP],
        DroneCommand::Engage { target: 0 },
        40_000.0,
        LATER,
    );
    assert_eq!(result_of(&sent), [(DRONE_SHIP, None)]);
    assert_eq!(target_of_the_state(&for_the_player(&sent)), Some(Value::Long(RAT_SHIP)));
}

#[test]
fn several_drones_sent_without_a_target_are_spread_over_those_found_and_the_last_takes_the_rest() {
    let mut scene = scene_with_a_player();
    let drones = [DRONE_SHIP, DRONE_SHIP + 1, DRONE_SHIP + 2];
    for ship in drones {
        let mut spec = hobgoblin();
        spec.ship_id = ship;
        let flight = DroneFlight {
            weapon: Some(laser()),
            graphic_id: 1_099,
            orbit_distance: 700.0,
            attack_range: 2_800.0,
            cruise_fraction: 0.2357,
            work: DroneWorkProfile::default(),
            effect: None,
        };
        scene.launch_drone(PLAYER, spec, flight, LATER).unwrap();
    }
    spawn_rat_at(&mut scene, RAT_SHIP, 2_000.0);
    spawn_rat_at(&mut scene, RAT_SHIP + 1, 4_000.0);
    let sent = scene.drone_command(PLAYER, &drones, DroneCommand::Engage { target: 0 }, LATER);
    assert_eq!(result_of(&sent).iter().map(|(_, reason)| *reason).collect::<Vec<_>>(), [None, None, None]);
    let tasks: Vec<Task> = drones.iter().map(|d| scene.drones[&scene.session_of(*d).unwrap()].task).collect();
    assert_eq!(
        tasks,
        [
            Task::Engage { target: RAT_SHIP },
            Task::Engage { target: RAT_SHIP + 1 },
            Task::Engage { target: RAT_SHIP + 1 }
        ]
    );
}

#[test]
fn an_idle_drone_takes_up_the_fight_when_the_pilot_is_attacked_and_one_that_was_sent_home_does_not() {
    let (mut scene, drone, _) = launched();
    let mut other = hobgoblin();
    other.ship_id = DRONE_SHIP + 1;
    let flight = DroneFlight {
        weapon: Some(laser()),
        graphic_id: 1_099,
        orbit_distance: 700.0,
        attack_range: 2_800.0,
        cruise_fraction: 0.2357,
        work: DroneWorkProfile::default(),
        effect: None,
    };
    let (second, _) = scene.launch_drone(PLAYER, other, flight, LATER).unwrap();
    scene.drone_command(PLAYER, &[DRONE_SHIP + 1], DroneCommand::ReturnHome, LATER);
    spawn_rat_at(&mut scene, RAT_SHIP, 3_000.0);
    scene.aggressions.push(crate::weapons::Aggression {
        attacker_ship: RAT_SHIP,
        target_ship: crate::scene::tests::spec().ship_id,
        module_type_id: 1,
        source_owner_id: 0,
        target_type_id: 0,
    });
    let told = scene.poll(LATER + SECOND);
    // the idle drone is told it goes at the rat (pursuit: the rat is further than the laser's reach and the drone's chase), and the pilot is not asked
    assert_eq!(target_of_the_state(&for_the_player(&told)), Some(Value::Long(RAT_SHIP)), "{told:?}");
    assert_eq!(scene.drones[&drone].task, Task::Engage { target: RAT_SHIP });
    assert_eq!(scene.drones[&second].task, Task::Home, "a drone that was sent home stays");
    // an attack on the pilot by its own drone's shot (told as the pilot's own) is not a threat
    assert_eq!(scene.threats_of(PLAYER, LATER + SECOND), [RAT_SHIP]);
}

#[test]
fn a_drone_sent_at_a_rat_far_off_flies_there_and_fights_it() {
    let (mut scene, drone, _) = launched();
    let mut rat = rat_spec();
    rat.vitals = Vitals {
        shield_capacity: 0.0,
        armor_hp: 0.0,
        structure_hp: 15.0,
        resonances: Resonances { shield: [1.0; 4], armor: [1.0; 4], structure: [1.0; 4] },
        armor_pinned: false,
    };
    let position = scene.ship(PLAYER, LATER).unwrap().position;
    let place = NpcPlace::at_rest(Vec3::new(position.x + 12_000.0, position.y, position.z));
    scene.spawn_npc(rat, rat_identity(0.0), place, LATER);
    let sent = scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Engage { target: RAT_SHIP }, LATER);
    let mut told = for_the_player(&sent);
    let mut now = LATER + SECOND / 4;
    while now <= LATER + 30 * SECOND {
        told.extend(scene.poll(now).into_iter().filter(|o| o.session() == PLAYER));
        now += SECOND / 4;
    }
    assert_eq!(
        states(&told),
        [PURSUIT as i64, APPROACHING as i64, COMBAT as i64, IDLE as i64],
        "{:?}",
        states(&told)
    );
    let _ = drone;
}

const FRIEND_SHIP: i64 = 980_050_000_099;

/// A stasis webifier of a drone as the host gives it (`remoteWebifierEntity`, SDE: speedFactor -5, maxRange 5000, duration 5000): a web of 5 % that lands each cycle.
fn webber() -> DroneEffect {
    DroneEffect {
        effect_id: 6690,
        fx: "effects.ModifyTargetSpeed".to_string(),
        cycle_ms: 5_000.0,
        lasting_ms: 5_000.0,
        action: Action::Remote {
            what: Remote::Web { percent: -5.0 },
            reach: Reach { optimal: 5_000.0, falloff: 0.0 },
            when: Applies::CycleStart,
            jam: "webify".to_string(),
        },
    }
}

/// A light armor maintenance bot (`npcEntityRemoteArmorRepairer`, SDE: armorDamageAmount 12, maxRange 5000, duration 5000): it mends its target at the end of each cycle.
fn armor_bot() -> DroneEffect {
    DroneEffect {
        effect_id: 6687,
        fx: "effects.RemoteArmorRepairDrone".to_string(),
        cycle_ms: 5_000.0,
        lasting_ms: 5_000.0,
        action: Action::Remote {
            what: Remote::Repair { layer: crate::health::Layer::Armor, amount: 12.0 },
            reach: Reach { optimal: 5_000.0, falloff: 0.0 },
            when: Applies::CycleEnd,
            jam: "remoteArmorRepair".to_string(),
        },
    }
}

/// A drone of the Hobgoblin's ship that has only the given remote effect (no weapon), launched beside the player.
fn launched_with(scene: &mut Scene, effect: DroneEffect) -> SessionId {
    let flight = DroneFlight {
        weapon: None,
        graphic_id: 1_124,
        orbit_distance: 700.0,
        attack_range: 10_000.0,
        cruise_fraction: 0.25,
        work: DroneWorkProfile::default(),
        effect: Some(effect),
    };
    scene.launch_drone(PLAYER, hobgoblin(), flight, LATER).unwrap().0
}

#[test]
fn a_cloaked_ship_launches_no_drone_and_orders_none_to_engage() {
    let mut scene = scene_with_a_player();
    launched_with(&mut scene, armor_bot());
    let drone = scene.drones_of(PLAYER)[0];
    scene.pilots.get_mut(&PLAYER).unwrap().cloak = crate::visibility::CloakState::Cloaked;
    let flight = DroneFlight {
        weapon: None,
        graphic_id: 1_124,
        orbit_distance: 700.0,
        attack_range: 10_000.0,
        cruise_fraction: 0.25,
        work: DroneWorkProfile::default(),
        effect: Some(armor_bot()),
    };
    assert_eq!(scene.launch_drone(PLAYER, hobgoblin(), flight, LATER).err(), Some("CLOAKED"));
    let out = scene.drone_command(PLAYER, &[drone], DroneCommand::Engage { target: 1 }, LATER);
    assert!(
        out.iter().any(
            |o| matches!(o, Out::DroneResults { results, .. } if results.contains(&(drone, Some("CLOAKED"))))
        ),
        "{out:?}"
    );
}

#[test]
fn a_ship_in_warp_launches_no_drone_but_one_still_aligning_does() {
    let mut scene = scene_with_a_player();
    let flight = || DroneFlight {
        weapon: Some(laser()),
        graphic_id: 1_099,
        orbit_distance: 700.0,
        attack_range: 2_800.0,
        cruise_fraction: 0.25,
        work: DroneWorkProfile::default(),
        effect: None,
    };
    let pilot = scene.pilots.get_mut(&PLAYER).unwrap();
    pilot.flight = Some(crate::flight::Flight::begin(LATER, Vec3::new(1.0e9, 0.0, 0.0), 0.0));
    assert!(scene.launch_drone(PLAYER, hobgoblin(), flight(), LATER).is_ok(), "aligning is not warping");
    assert_eq!(scene.drones_of(PLAYER), [DRONE_SHIP]);
    let mut second = hobgoblin();
    second.ship_id = DRONE_SHIP + 1;
    let pilot = scene.pilots.get_mut(&PLAYER).unwrap();
    pilot.flight =
        Some(crate::flight::Flight::begin_gate(LATER, Vec3::new(1.0e9, 0.0, 0.0), &mut pilot.ship));
    assert!(pilot.flight.as_ref().is_some_and(|flight| flight.is_warping()));
    assert_eq!(scene.launch_drone(PLAYER, second, flight(), LATER).err(), Some("IN_WARP"));
    assert_eq!(scene.drones_of(PLAYER), [DRONE_SHIP], "no second drone came out");
}

#[test]
fn a_web_drone_slows_the_rat_it_is_sent_at_while_its_cycle_lands_and_lets_go_when_called_home() {
    let mut scene = scene_with_a_player();
    scene.pilots.get_mut(&PLAYER).unwrap().ship.spec.corporation_id = 1_000_006;
    launched_with(&mut scene, webber());
    let rat = spawn_rat_at(&mut scene, RAT_SHIP, 2_000.0);
    scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Engage { target: RAT_SHIP }, LATER);
    let mut now = LATER + SECOND / 4;
    while now <= LATER + 10 * SECOND {
        scene.poll(now);
        now += SECOND / 4;
    }
    // the rat's top speed is what it is less the web: 5 % off, as one web stacks
    let pilot = &scene.pilots[&rat];
    let base = pilot.incoming.base.expect("the web landed on the rat");
    let worked = pilot.incoming.worked(&base, &[]);
    assert!(
        (worked.max_velocity - base.max_velocity * 0.95).abs() < 1e-6,
        "{} of {}",
        worked.max_velocity,
        base.max_velocity
    );

    // called home, the drone lets go of it: the web is lifted at once
    scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::ReturnHome, now);
    assert!(scene.pilots[&rat].incoming.is_empty());
}

#[test]
fn an_armor_bot_mends_a_friendly_ship_only_when_its_cycle_ends() {
    let mut scene = scene_with_a_player();
    scene.pilots.get_mut(&PLAYER).unwrap().ship.spec.corporation_id = 1_000_006;
    let friend = spawn_rat_at(&mut scene, FRIEND_SHIP, 2_000.0);
    scene.pilots.get_mut(&friend).unwrap().ship.spec.corporation_id = 1_000_006;
    // strips the friend's shield and some of its armor
    let (_, applied) = scene.damage(FRIEND_SHIP, [0.0, 600.0, 0.0, 0.0], LATER);
    assert!(applied.is_some());
    let before = scene.pilots[&friend].ship.health.layers_at(LATER).armor;
    launched_with(&mut scene, armor_bot());
    let sent =
        scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Engage { target: FRIEND_SHIP }, LATER);
    assert_eq!(result_of(&sent), [(DRONE_SHIP, None)]);

    // the cycle is five seconds: nothing is mended while it runs, the points are given as it ends
    let mut now = LATER + SECOND / 4;
    while now < LATER + 4 * SECOND {
        scene.poll(now);
        now += SECOND / 4;
    }
    assert_eq!(scene.pilots[&friend].ship.health.layers_at(now).armor, before);
    while now <= LATER + 7 * SECOND {
        scene.poll(now);
        now += SECOND / 4;
    }
    let after = scene.pilots[&friend].ship.health.layers_at(now).armor;

    assert!((after - before - 12.0).abs() < 1e-3, "{before} -> {after}");
}
#[test]
fn recalling_a_repair_drone_does_not_complete_an_unfinished_cycle() {
    for (elapsed, repaired) in [(SECOND, 0.0), (5 * SECOND, 12.0)] {
        let mut scene = scene_with_a_player();
        scene.pilots.get_mut(&PLAYER).unwrap().ship.spec.corporation_id = 1_000_006;
        let friend = spawn_rat_at(&mut scene, FRIEND_SHIP, 2_000.0);
        scene.pilots.get_mut(&friend).unwrap().ship.spec.corporation_id = 1_000_006;
        scene.damage(FRIEND_SHIP, [0.0, 600.0, 0.0, 0.0], LATER);
        let before = scene.pilots[&friend].ship.health.layers_at(LATER).armor;
        launched_with(&mut scene, armor_bot());
        let order =
            scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Engage { target: FRIEND_SHIP }, LATER);
        assert_eq!(result_of(&order), [(DRONE_SHIP, None)]);
        let start = LATER + SECOND / 4;
        scene.poll(start);
        let order = scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::ReturnBay, start + elapsed);
        assert_eq!(result_of(&order), [(DRONE_SHIP, None)]);
        scene.poll(start + elapsed + 6 * SECOND);
        let after = scene.pilots[&friend].ship.health.layers_at(start + elapsed + 6 * SECOND).armor;
        assert!((after - before - repaired).abs() < 1e-3, "{before} -> {after}");
    }
}

#[test]
fn a_drone_that_only_mends_is_refused_a_hostile_target_and_finds_nothing_to_mend_by_itself() {
    let mut scene = scene_with_a_player();
    scene.pilots.get_mut(&PLAYER).unwrap().ship.spec.corporation_id = 1_000_006;
    launched_with(&mut scene, armor_bot());
    // a rat is not on the pilot's side
    spawn_rat_at(&mut scene, RAT_SHIP, 2_000.0);
    let sent = scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Engage { target: RAT_SHIP }, LATER);
    assert_eq!(result_of(&sent), [(DRONE_SHIP, Some("NO_TARGET"))]);
    let searched = scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Engage { target: 0 }, LATER);
    assert_eq!(result_of(&searched), [(DRONE_SHIP, Some("NO_OPPONENT"))]);
}

#[test]
fn a_drone_that_is_destroyed_leaves_no_wreck_and_its_controller_is_told_it_is_gone() {
    use crate::wreck_types::WreckCatalog;
    let (mut scene, drone, _) = launched();
    // even a catalog that names a wreck for the drone's type leaves none: a drone is not a ship
    scene.set_wreck_catalog(std::sync::Arc::new(WreckCatalog::of([
        (2_454, "Hobgoblin I", "Frigate", 1, 1_099),
        (26_506, "Caldari Frigate Wreck", "Wreck", 0, 3_117),
    ])));
    let told = scene.destroy(drone, None, LATER + SECOND);
    assert!(scene.wrecks.is_empty(), "no wreck is made");
    let destroyed = told.iter().find_map(|o| match o {
        Out::Destroyed { ship_id, wreck, wreck_kind, .. } if *ship_id == DRONE_SHIP => {
            Some((*wreck, wreck_kind.clone()))
        }
        _ => None,
    });
    assert_eq!(destroyed, Some((None, None)), "{told:?}");

    let player = for_the_player(&told);
    let state = notified(&player, "OnDroneStateChange");
    assert_eq!(state.len(), 1);
    assert_eq!(
        state[0],
        &vec![
            Value::Long(DRONE_SHIP),
            Value::Int(0),
            Value::Int(0),
            Value::Int(0),
            Value::Int(2_454),
            Value::Int(0),
            Value::None,
        ]
    );
    let activity = notified(&player, "OnDroneActivityChange");
    assert_eq!(activity.len(), 1);
    assert_eq!(activity[0], &vec![Value::Long(DRONE_SHIP), Value::None, Value::None]);
    assert!(scene.drones_of(PLAYER).is_empty());
}

#[test]
fn the_drones_of_a_pilot_that_leaves_are_let_go_and_the_host_is_told_of_each() {
    let (mut scene, _, _) = launched();
    let told = scene.leave(PLAYER, Departure::Docked, LATER + SECOND).unwrap();
    assert!(told.iter().any(|o| matches!(o, Out::DroneReleased { drone_id, session, .. } if *drone_id == DRONE_SHIP && *session == PLAYER)));
    let drone = scene.session_of(DRONE_SHIP).expect("the abandoned drone remains in the scene");
    assert_eq!(scene.controller_of_drone(drone), Some(0));
    assert!(scene.drones_of(PLAYER).is_empty());
    assert_eq!(scene.drones.len(), 1);
}

#[test]
fn an_abandoned_drone_keeps_its_scene_until_it_is_scooped_after_a_returning_pilot_reconnects() {
    let (mut scene, _, _) = launched();
    let released = scene.leave(PLAYER, Departure::Docked, LATER + SECOND).unwrap();
    assert!(
        released
            .iter()
            .any(|out| matches!(out, Out::DroneReleased { drone_id, .. } if *drone_id == DRONE_SHIP))
    );
    assert!(!scene.is_empty());

    let drone_session = scene.session_of(DRONE_SHIP).unwrap();
    let drone_position = scene.pilots[&drone_session].ship.position;
    assert!(
        scene.poll(LATER + 2 * SECOND).is_empty(),
        "an abandoned drone scene does not tick NPCs or world work"
    );
    assert_eq!(scene.session_of(DRONE_SHIP), Some(drone_session));

    let owner_character_id =
        scene.pilots[&drone_session].ship.npc.as_ref().unwrap().drone.as_ref().unwrap().owner_character_id;
    let returning_session = PLAYER + 10;
    let mut returning_ship = crate::scene::tests::spec();
    returning_ship.ship_id += 10;
    returning_ship.character_id = owner_character_id;
    scene
        .enter_in_space(
            returning_session,
            returning_ship,
            [drone_position.x, drone_position.y, drone_position.z],
            [0.0, 0.0, 1.0],
            LATER + 3 * SECOND,
        )
        .unwrap();
    let reconnected =
        scene.drone_command(returning_session, &[DRONE_SHIP], DroneCommand::Reconnect, LATER + 3 * SECOND);
    assert_eq!(result_of(&reconnected), [(DRONE_SHIP, None)]);
    assert_eq!(scene.controller_of_drone(drone_session), Some(returning_session));

    let abandoned =
        scene.drone_command(returning_session, &[DRONE_SHIP], DroneCommand::Abandon, LATER + 4 * SECOND);
    assert!(
        abandoned
            .iter()
            .any(|out| matches!(out, Out::DroneReleased { drone_id, .. } if *drone_id == DRONE_SHIP))
    );
    scene.leave(returning_session, Departure::Docked, LATER + 4 * SECOND).unwrap();

    let scooper_session = returning_session + 1;
    let mut scooper = crate::scene::tests::spec();
    scooper.ship_id = DRONE_SHIP + 1;
    scooper.character_id += 1;
    scene
        .enter_in_space(
            scooper_session,
            scooper,
            [drone_position.x, drone_position.y, drone_position.z],
            [0.0, 0.0, 1.0],
            LATER + 5 * SECOND,
        )
        .unwrap();
    scene.bind(scooper_session, LATER + 5 * SECOND);
    let scooped =
        scene.drone_command(scooper_session, &[DRONE_SHIP], DroneCommand::Scoop, LATER + 5 * SECOND);
    assert_eq!(result_of(&scooped), [(DRONE_SHIP, None)]);
    let removed = scene.finish_scoop(scooper_session, drone_session, true, LATER + 5 * SECOND);
    assert!(names_of(&removed).contains(&"RemoveBalls".to_string()));
    assert!(scene.session_of(DRONE_SHIP).is_none());
    scene.leave(scooper_session, Departure::Docked, LATER + 6 * SECOND).unwrap();
    assert!(scene.is_empty(), "the scene unloads once the last abandoned drone is gone");
}

#[test]
fn npc_sessions_alone_do_not_keep_a_scene_loaded() {
    let mut scene = scene_with_a_player();
    let place = place_near(&mut scene, 20_000.0);
    let (rat, _) = scene.spawn_npc(rat_spec(), rat_identity(0.0), place, LATER);
    scene.leave(PLAYER, Departure::Docked, LATER + SECOND).unwrap();

    assert!(scene.npc_sessions().contains(&rat));
    assert!(scene.is_empty());
}

#[test]
fn a_kept_drone_scene_resumes_after_six_hours_without_moving_the_drone_or_duplicating_sentries() {
    let mut system = (*crate::scene::tests::system()).clone();
    system.security = 0.9;
    let mut scene = Scene::new(std::sync::Arc::new(system));
    scene.undock(PLAYER, crate::scene::tests::spec(), crate::scene::tests::STATION, LATER).unwrap();
    scene.poll(LATER);
    let sentries = scene.npc_sessions().len();
    assert!(sentries > 0, "the test system starts with its static sentries");

    let flight = DroneFlight {
        weapon: None,
        graphic_id: 1_099,
        orbit_distance: 700.0,
        attack_range: 2_800.0,
        cruise_fraction: 0.25,
        work: DroneWorkProfile::default(),
        effect: None,
    };
    let (drone_session, _) = scene.launch_drone(PLAYER, hobgoblin(), flight, LATER + SECOND).unwrap();
    let drone_position = scene.pilots[&drone_session].ship.position;
    let owner_character_id =
        scene.pilots[&drone_session].ship.npc.as_ref().unwrap().drone.as_ref().unwrap().owner_character_id;
    scene.leave(PLAYER, Departure::Docked, LATER + 2 * SECOND).unwrap();
    assert_eq!(
        scene.npc_sessions(),
        [drone_session],
        "other NPCs unload while the drone keeps the public scene"
    );

    let returned_at = LATER + 6 * 60 * 60 * SECOND;
    let wreck_id = DRONE_SHIP + 1;
    let container_id = DRONE_SHIP + 2;
    let expired = |id, group_id| crate::wreck::Wreck {
        id,
        group_id,
        kind: crate::wreck::WreckKind {
            type_id: 123,
            name: "Expired space item".to_string(),
            graphic_id: None,
        },
        position: drone_position,
        direction: eve_destiny::Vec3::new(1.0, 0.0, 0.0),
        radius: 1.0,
        owner_id: 0,
        corporation_id: 0,
        alliance_id: 0,
        war_faction_id: 0,
        rights: crate::wreck::LootRights::default(),
        abandoned: true,
        launcher_id: 0,
        is_empty: true,
        rights_known: false,
        expires_at: returned_at,
        anchor: crate::wreck::ContainerAnchor::Unspecified,
        pull: None,
        velocity: eve_destiny::Vec3::new(0.0, 0.0, 0.0),
    };
    scene.place_wreck(expired(wreck_id, crate::wreck::WRECK_GROUP), LATER + 2 * SECOND);
    scene.place_wreck(expired(container_id, crate::wreck::CONTAINER_GROUP), LATER + 2 * SECOND);
    scene.poll(returned_at);
    assert_eq!(scene.pilots[&drone_session].ship.position, drone_position);
    assert!(scene.wreck(wreck_id).is_none(), "expired wrecks are removed while no pilot is present");
    assert!(scene.wreck(container_id).is_none(), "expired containers are removed while no pilot is present");
    let host_container_id = DRONE_SHIP + 3;
    let mut host_container = expired(host_container_id, crate::wreck::CONTAINER_GROUP);
    host_container.expires_at = i64::MAX;
    scene.place_wreck(host_container, returned_at);
    scene.remove_wreck(host_container_id, 0, returned_at);
    assert!(
        scene.wreck(host_container_id).is_none(),
        "a Host removal also clears a container in a kept scene"
    );

    let mut returning_ship = crate::scene::tests::spec();
    returning_ship.ship_id += 10;
    returning_ship.character_id = owner_character_id;
    returning_ship.owner_id = owner_character_id;
    scene
        .enter_in_space(
            PLAYER + 10,
            returning_ship,
            [drone_position.x, drone_position.y, drone_position.z],
            [0.0, 0.0, 1.0],
            returned_at,
        )
        .unwrap();
    scene.bind(PLAYER + 10, returned_at);
    scene.poll(returned_at);

    assert_eq!(scene.pilots[&drone_session].ship.position, drone_position);
    assert_eq!(
        scene.npc_sessions().len(),
        sentries + 1,
        "static sentries repopulate once alongside the drone"
    );
    let reconnected = scene.drone_command(PLAYER + 10, &[DRONE_SHIP], DroneCommand::Reconnect, returned_at);
    assert_eq!(result_of(&reconnected), [(DRONE_SHIP, None)]);
    assert_eq!(scene.controller_of_drone(drone_session), Some(PLAYER + 10));

    scene.drone_command(PLAYER + 10, &[DRONE_SHIP], DroneCommand::Abandon, returned_at);
    let scooped = scene.drone_command(PLAYER + 10, &[DRONE_SHIP], DroneCommand::Scoop, returned_at);
    assert_eq!(result_of(&scooped), [(DRONE_SHIP, None)]);
    assert!(scene.scoop_pending_for(drone_session, PLAYER + 10));
    scene.finish_scoop(PLAYER + 10, drone_session, true, returned_at);
    assert!(scene.session_of(DRONE_SHIP).is_none());
}

#[test]
fn a_pilot_that_logs_off_has_the_drones_near_its_ship_scooped_and_the_others_let_go() {
    let (mut scene, _, _) = launched();
    let mut far = hobgoblin();
    far.ship_id = DRONE_SHIP + 1;
    let flight = DroneFlight {
        weapon: Some(laser()),
        graphic_id: 1_099,
        orbit_distance: 700.0,
        attack_range: 2_800.0,
        cruise_fraction: 660.0 / 2_800.0,
        work: DroneWorkProfile::default(),
        effect: None,
    };
    let (far_session, _) = scene.launch_drone(PLAYER, far, flight, LATER).unwrap();
    scene.pilots.get_mut(&far_session).unwrap().ship.position.x += SCOOP_DISTANCE + 5_000.0;
    let told = scene.leave(PLAYER, Departure::LoggedOff, LATER + SECOND).unwrap();
    assert!(
        told.iter().any(|o| matches!(o, Out::DroneScooped { session, drone_id, .. } if *session == PLAYER && *drone_id == DRONE_SHIP)),
        "the near drone is asked to be taken into the bay: {told:?}"
    );
    assert!(
        !told.iter().any(|o| matches!(o, Out::DroneReleased { drone_id, .. } if *drone_id == DRONE_SHIP)),
        "{told:?}"
    );
    assert!(
        told.iter().any(|o| matches!(o, Out::DroneReleased { drone_id, .. } if *drone_id == DRONE_SHIP + 1)),
        "the far drone is let go: {told:?}"
    );
    // a pilot that docks leaves its drones in space whatever their distance (the reference recovers on a disconnect only)
    let (mut docked, _, _) = launched();
    let told = docked.leave(PLAYER, Departure::Docked, LATER + SECOND).unwrap();
    assert!(told.iter().any(|o| matches!(o, Out::DroneReleased { .. })));
    assert!(!told.iter().any(|o| matches!(o, Out::DroneScooped { .. })));

    // the bay had no room: the drone is let go once the host says so, and the scene does not send it round a ship that is gone
    let near = scene.session_of(DRONE_SHIP).unwrap();
    let refused = scene.finish_scoop(PLAYER, near, false, LATER + 2 * SECOND);
    assert!(
        refused.iter().any(|o| matches!(o, Out::DroneReleased { drone_id, .. } if *drone_id == DRONE_SHIP)),
        "{refused:?}"
    );
    assert_eq!(scene.controller_of_drone(near), Some(0));
    // and when the host moved the item in, the ball is gone
    let (mut taken, _, _) = launched();
    taken.leave(PLAYER, Departure::LoggedOff, LATER + SECOND).unwrap();
    let drone = taken.session_of(DRONE_SHIP).unwrap();
    taken.finish_scoop(PLAYER, drone, true, LATER + 2 * SECOND);
    assert!(taken.session_of(DRONE_SHIP).is_none());
}

#[test]
fn a_pilot_that_logs_off_in_combat_keeps_its_hull_and_scoops_only_near_drones() {
    let (mut scene, _, _) = launched();
    let hull_id = scene.pilots[&PLAYER].ship.spec.ship_id;
    let mut far = hobgoblin();
    far.ship_id = DRONE_SHIP + 1;
    let flight = DroneFlight {
        weapon: Some(laser()),
        graphic_id: 1_099,
        orbit_distance: 700.0,
        attack_range: 2_800.0,
        cruise_fraction: 660.0 / 2_800.0,
        work: DroneWorkProfile::default(),
        effect: None,
    };
    let (far_session, _) = scene.launch_drone(PLAYER, far, flight, LATER).unwrap();
    scene.pilots.get_mut(&far_session).unwrap().ship.position.x += SCOOP_DISTANCE + 5_000.0;

    let told = scene.leave(PLAYER, Departure::CombatLogoff, LATER + SECOND).unwrap();

    assert!(scene.unpiloted.contains_key(&hull_id), "the combat-logoff hull remains in the scene");
    assert!(!scene.pilots.contains_key(&PLAYER), "the disconnected pilot is removed");
    assert!(told.iter().any(|out| matches!(out,
        Out::DroneScooped { session, drone_id, .. } if *session == PLAYER && *drone_id == DRONE_SHIP)));
    assert!(told.iter().any(|out| matches!(out,
        Out::DroneReleased { drone_id, .. } if *drone_id == DRONE_SHIP + 1)));

    let near = scene.session_of(DRONE_SHIP).unwrap();
    let refused = scene.finish_scoop(PLAYER, near, false, LATER + 2 * SECOND);
    assert!(refused.iter().any(|out| matches!(out,
        Out::DroneReleased { drone_id, .. } if *drone_id == DRONE_SHIP)));
    assert_eq!(scene.controller_of_drone(near), Some(0));
}

#[test]
fn a_real_ejection_still_lets_near_drones_go() {
    let (mut scene, _, _) = launched();
    let told = scene.leave(PLAYER, Departure::Ejected, LATER + SECOND).unwrap();

    assert!(told.iter().any(|out| matches!(out,
        Out::DroneReleased { session, drone_id, .. } if *session == PLAYER && *drone_id == DRONE_SHIP)));
    assert!(!told.iter().any(|out| matches!(out, Out::DroneScooped { .. })));
}

#[test]
fn a_drone_is_released_when_its_controller_ship_is_destroyed() {
    let (mut scene, _, _) = launched();
    let destroyed = scene.destroy(PLAYER, None, LATER + SECOND);
    assert!(destroyed.iter().any(|out| matches!(out, Out::Destroyed { session, .. } if *session == PLAYER)));
    assert!(destroyed.iter().any(|out| matches!(out, Out::DroneReleased { session, drone_id, .. } if *session == PLAYER && *drone_id == DRONE_SHIP)), "{destroyed:?}");
    let drone = scene.session_of(DRONE_SHIP).expect("the released drone remains in the scene");
    assert_eq!(scene.controller_of_drone(drone), Some(0));
    assert!(scene.drones_of(PLAYER).is_empty());
    assert!(scene.advance_drones(LATER + 3 * SECOND).is_empty(), "the release event is emitted once");
}

#[test]
fn a_pilot_can_reconnect_an_owned_drone_from_a_replacement_ship() {
    let (mut scene, _, _) = launched();
    scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Abandon, LATER);
    let drone_session = scene.session_of(DRONE_SHIP).unwrap();
    let launched_from = scene.pilots.get(&PLAYER).unwrap().ship.spec.ship_id;
    scene.pilots.get_mut(&PLAYER).unwrap().ship.spec.ship_id = launched_from + 1;

    let result = scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Reconnect, LATER + SECOND);
    assert!(
        result.iter().any(|out| matches!(
            out,
            Out::DroneResults { session, command: 9, results }
                if *session == PLAYER && results == &[(DRONE_SHIP, None)]
        )),
        "{result:?}"
    );
    assert_eq!(
        scene
            .pilots
            .get(&drone_session)
            .unwrap()
            .ship
            .npc
            .as_ref()
            .unwrap()
            .drone
            .as_ref()
            .unwrap()
            .controller_ship_id,
        launched_from + 1
    );
}

#[test]
fn a_pilot_can_reconnect_to_an_abandoned_drone_anywhere_on_the_same_grid() {
    let (mut scene, _, _) = launched();
    let released = scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Abandon, LATER);
    assert!(released.iter().any(|out| matches!(out, Out::DroneReleased { session, drone_id, .. } if *session == PLAYER && *drone_id == DRONE_SHIP)));
    let drone_session = scene.session_of(DRONE_SHIP).unwrap();
    let mut on_grid = scene.pilots[&PLAYER].ship.position;
    let grid_side = crate::visibility::GRID_BOX;
    on_grid.x += if on_grid.x.rem_euclid(grid_side) < grid_side / 2.0 { 1_000_000.0 } else { -1_000_000.0 };
    scene.pilots.get_mut(&drone_session).unwrap().ship.position = on_grid;

    let reconnected = scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Reconnect, LATER + SECOND);
    assert!(reconnected.iter().any(|out| matches!(out, Out::DroneResults { session, command: 9, results } if *session == PLAYER && results == &[(DRONE_SHIP, None)])), "{reconnected:?}");
    let drone_session = scene.session_of(DRONE_SHIP).unwrap();
    assert_eq!(scene.controller_of_drone(drone_session), Some(PLAYER));
    assert_eq!(scene.drones_of(PLAYER), [DRONE_SHIP]);
}

#[test]
fn another_pilot_can_scoop_only_a_nearby_abandoned_drone_and_removal_waits_for_commit() {
    let (mut scene, _, _) = launched();
    let scooper_session = PLAYER + 1;
    let mut scooper = crate::scene::tests::spec();
    scooper.ship_id = DRONE_SHIP + 1;
    scooper.character_id = 22;
    scene.undock(scooper_session, scooper, crate::scene::tests::STATION, LATER).unwrap();
    scene.bind(scooper_session, LATER);

    for session in [PLAYER, scooper_session] {
        let controlled = scene.drone_command(session, &[DRONE_SHIP], DroneCommand::Scoop, LATER);
        assert_eq!(result_of(&controlled), [(DRONE_SHIP, Some("NOT_CONTROLLED"))]);
    }

    let released = scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Abandon, LATER);
    assert!(released.iter().any(|out| matches!(out, Out::DroneReleased { session, drone_id, .. } if *session == PLAYER && *drone_id == DRONE_SHIP)));

    let owner_position = scene.pilots[&PLAYER].ship.position;
    scene.pilots.get_mut(&scooper_session).unwrap().ship.position.x = owner_position.x + 5_000.0;
    let too_far = scene.drone_command(scooper_session, &[DRONE_SHIP], DroneCommand::Scoop, LATER + SECOND);
    assert_eq!(result_of(&too_far), [(DRONE_SHIP, Some("OUT_OF_RANGE"))]);
    assert!(scene.session_of(DRONE_SHIP).is_some(), "a refusal leaves the abandoned ball in space");

    scene.pilots.get_mut(&scooper_session).unwrap().ship.position = owner_position;
    let scooped =
        scene.drone_command(scooper_session, &[DRONE_SHIP], DroneCommand::Scoop, LATER + 2 * SECOND);
    assert_eq!(result_of(&scooped), [(DRONE_SHIP, None)]);
    assert!(scooped.iter().any(|out| matches!(out, Out::DroneScooped { session, drone_id, .. } if *session == scooper_session && *drone_id == DRONE_SHIP)));
    assert!(!names_of(&scooped).contains(&"RemoveBalls".to_string()));
    let drone = scene.session_of(DRONE_SHIP).unwrap();
    scene.finish_scoop(scooper_session, drone, false, LATER + 2 * SECOND);
    assert!(scene.session_of(DRONE_SHIP).is_some());
    scene.drone_command(scooper_session, &[DRONE_SHIP], DroneCommand::Scoop, LATER + 2 * SECOND);
    let scooped = scene.finish_scoop(scooper_session, drone, true, LATER + 2 * SECOND);
    assert_eq!(
        actions_named(
            &scooped.iter().filter(|out| out.session() == scooper_session).cloned().collect::<Vec<_>>(),
            "OnDroneStateChange"
        )
        .len(),
        1
    );
    assert!(names_of(&scooped).contains(&"RemoveBalls".to_string()));
    assert!(scene.session_of(DRONE_SHIP).is_none());

    let retry = scene.drone_command(scooper_session, &[DRONE_SHIP], DroneCommand::Scoop, LATER + 3 * SECOND);
    assert_eq!(result_of(&retry), [(DRONE_SHIP, Some("NOT_CONTROLLED"))]);
}

#[test]
fn a_concord_bandwidth_suppressor_releases_drones_when_it_locks_the_offender() {
    let (mut scene, drone, _) = launched();
    let offender = scene.pilots[&PLAYER].ship.spec.ship_id;
    let responder = rat_spec();
    scene.profiles = std::sync::Arc::new(crate::world::SimulationProfiles {
        drone_bandwidth_suppressors: [responder.type_id].into(),
        ..Default::default()
    });
    let place = place_near(&mut scene, 8_000.0);
    scene
        .spawn_npc_with_brain(
            responder,
            rat_identity(50_000.0),
            place,
            crate::npc::NpcBehavior::Concord(offender),
            None,
            LATER,
        )
        .unwrap();
    assert_eq!(scene.controller_of_drone(drone), Some(PLAYER));

    let told = run(&mut scene, LATER, 8);
    assert!(told.iter().any(|out| matches!(
        out,
        Out::DroneReleased { session, drone_id, .. } if *session == PLAYER && *drone_id == DRONE_SHIP
    )));
    assert_eq!(scene.controller_of_drone(drone), Some(0));

    let next_drone = ShipSpec { ship_id: DRONE_SHIP + 1, ..hobgoblin() };
    let flight = DroneFlight {
        weapon: None,
        graphic_id: 1_099,
        orbit_distance: 700.0,
        attack_range: 0.0,
        cruise_fraction: 0.25,
        work: DroneWorkProfile::default(),
        effect: None,
    };
    assert!(matches!(
        scene.launch_drone(PLAYER, next_drone, flight, LATER + 9 * SECOND),
        Err("DRONE_BANDWIDTH_SUPPRESSED")
    ));
}

#[test]
fn a_destroyed_hull_abandons_its_drones_before_the_pilot_changes_ships() {
    let (mut scene, drone, _) = launched();

    let told = scene.destroy(PLAYER, None, LATER + SECOND);
    let released = told.iter().position(|out| matches!(
        out, Out::DroneReleased { session, drone_id, .. } if *session == PLAYER && *drone_id == DRONE_SHIP
    )).expect("the drone is released during destruction");
    let destroyed = told
        .iter()
        .position(|out| {
            matches!(
                out, Out::Destroyed { session, .. } if *session == PLAYER
            )
        })
        .expect("the host learns about the hull loss");

    assert!(released < destroyed);
    assert_eq!(scene.controller_of_drone(drone), Some(0));
    assert_eq!(scene.session_of(DRONE_SHIP), Some(drone));
}

#[test]
fn a_drone_is_released_when_its_controller_session_returns_in_a_different_ship() {
    let (mut scene, _, _) = launched();
    let old_ship_id = scene.pilots[&PLAYER].ship.spec.ship_id;
    scene.pilots.get_mut(&PLAYER).unwrap().ship.spec.ship_id = old_ship_id + 1;
    let released = scene.advance_drones(LATER + SECOND);
    assert!(released.iter().any(|out| matches!(out, Out::DroneReleased { session, drone_id, .. } if *session == PLAYER && *drone_id == DRONE_SHIP)), "{released:?}");
    let drone = scene.session_of(DRONE_SHIP).expect("the released drone remains in the scene");
    assert_eq!(scene.controller_of_drone(drone), Some(0));
    assert!(scene.drones_of(PLAYER).is_empty());
}

#[test]
fn a_drone_loses_control_only_after_its_controller_leaves_the_grid() {
    for (travel, releases) in [(300_000.0, 0), (2.0 * crate::visibility::GRID_BOX, 1)] {
        let (mut scene, drone, _) = launched();
        let start = Vec3::new(1e6, 1e6, 1e6);
        scene.pilots.get_mut(&drone).unwrap().ship.position = start;
        scene.pilots.get_mut(&PLAYER).unwrap().ship.position = start;
        let destination = Vec3::new(start.x + travel, start.y, start.z);
        let order = crate::scene::Command::WarpToPoint { destination, range: 0.0 };
        assert!(scene.command(PLAYER, order, LATER).iter().any(|out| matches!(out, Out::Accepted { .. })));
        assert_eq!(scene.controller_of_drone(drone), Some(PLAYER));
        let mut released = 0;
        for tick in 1..=120 {
            released += scene
                .poll(LATER + tick * SECOND)
                .iter()
                .filter(|out| matches!(out, Out::DroneReleased { .. }))
                .count();
            if scene.pilots[&PLAYER].flight.is_none() {
                break;
            }
        }
        assert!(scene.pilots[&PLAYER].flight.is_none());
        assert_eq!(released, releases);
        assert_eq!(scene.controller_of_drone(drone), Some(if releases == 0 { PLAYER } else { 0 }));
    }
}

#[test]
fn an_idle_repair_drone_does_not_engage_an_attacker() {
    let mut scene = scene_with_a_player();
    let drone = launched_with(&mut scene, armor_bot());
    spawn_rat_at(&mut scene, RAT_SHIP, 1500.0);
    scene.aggressions.push(crate::weapons::Aggression {
        attacker_ship: RAT_SHIP,
        target_ship: scene.ship_id_of(PLAYER),
        module_type_id: 1,
        source_owner_id: 0,
        target_type_id: 0,
    });
    scene.note_drone_threats(LATER);
    assert_eq!(scene.drones[&drone].task, Task::Idle);
}

#[test]
fn switching_to_passive_suppresses_retaliation_but_not_an_explicit_attack() {
    let (mut scene, drone, _) = launched();
    spawn_rat_at(&mut scene, RAT_SHIP, 1500.0);
    scene.pilots.get_mut(&PLAYER).unwrap().drones_aggressive = false;
    scene.aggressions.push(crate::weapons::Aggression {
        attacker_ship: RAT_SHIP,
        target_ship: scene.ship_id_of(PLAYER),
        module_type_id: 1,
        source_owner_id: 0,
        target_type_id: 0,
    });
    scene.note_drone_threats(LATER);
    assert_eq!(scene.drones[&drone].task, Task::Idle);
    scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Engage { target: RAT_SHIP }, LATER);
    assert_eq!(scene.drones[&drone].task, Task::Engage { target: RAT_SHIP });
}

#[test]
fn lifecycle_return_clears_the_drone_target_and_the_next_order_restores_it() {
    let orders = [DroneCommand::Engage { target: RAT_SHIP }, DroneCommand::MineRepeatedly { target: 90_001 }];
    for order in orders {
        let (mut scene, drone, _) = work_drone();
        let home = scene.pilots[&PLAYER].ship.position;
        spawn_rat_at(&mut scene, RAT_SHIP, 1_500.0);
        scene.place_asteroid(ore_asteroid(90_001, home, 100), LATER);
        let mut now = LATER;
        for _ in 0..3 {
            let start = scene.drone_command(PLAYER, &[DRONE_SHIP], order, now);
            let state = scene.drone_state_args(drone);
            assert_ne!(state[6], Value::None);
            assert_eq!(target_of_the_state(&start), Some(state[6].clone()));
            now += SECOND;
            scene.poll(now);
            let returning = scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::ReturnHome, now);
            assert_eq!(states(&returning).last(), Some(&i64::from(DEPARTING)));
            scene.pilots.get_mut(&drone).unwrap().ship.position = scene.pilots[&PLAYER].ship.position;
            let idle = scene.advance_drones(now);
            assert_eq!(states(&idle).last(), Some(&i64::from(IDLE)));
            assert_eq!(target_of_the_state(&idle), Some(Value::None));
            assert_eq!(scene.drones[&drone].task, Task::Idle);
        }
    }
}

#[test]
fn returning_to_orbit_becomes_idle_once_without_scooping() {
    let (mut scene, drone, _) = launched();
    scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::ReturnHome, LATER);
    let p = scene.pilots[&PLAYER].ship.position;
    scene.pilots.get_mut(&drone).unwrap().ship.position = p;
    let arrived = scene.advance_drones(LATER);
    assert_eq!(states(&arrived), [i64::from(IDLE)]);
    assert_eq!(target_of_the_state(&arrived), Some(Value::None));
    assert_eq!(scene.drones[&drone].task, Task::Idle);
    assert!(scene.advance_drones(LATER).is_empty());
}

#[test]
fn assisting_drones_are_grouped_by_the_followed_ship() {
    let (mut scene, drone, _) = launched();
    let character = scene.pilots[&PLAYER].ship.spec.character_id;
    let ship = scene.pilots[&PLAYER].ship.spec.ship_id;
    scene.drones.get_mut(&drone).unwrap().follow =
        Some(DroneFollow::Assist { character_id: character, control_range: CONTROL_RANGE });
    let mut guard = scene.drones[&drone].clone();
    guard.follow = Some(DroneFollow::Guard { character_id: character, control_range: CONTROL_RANGE });
    scene.drones.insert(drone + 1, guard);
    let mut missing = scene.drones[&drone].clone();
    missing.follow =
        Some(DroneFollow::Assist { character_id: character + 999, control_range: CONTROL_RANGE });
    scene.drones.insert(drone + 2, missing.clone());
    for offset in 3..64 {
        scene.drones.insert(drone + offset, missing.clone());
    }
    let grouped = scene.following_drones_by_ship();
    assert_eq!(grouped.len(), 1);
    assert_eq!(grouped[&ship], [drone, drone + 1]);
    let started = std::time::Instant::now();
    let mut original_matches = 0;
    for _ in 0..200 {
        for _ in 0..64 {
            original_matches += scene
                .drones
                .values()
                .filter(|ai| {
                    ai.follow.and_then(|follow| scene.ship_of_character(follow.character_id())) == Some(ship)
                })
                .count();
        }
    }
    let original_time = started.elapsed();
    let started = std::time::Instant::now();
    let mut grouped_matches = 0;
    for _ in 0..200 {
        let groups = scene.following_drones_by_ship();
        for _ in 0..64 {
            grouped_matches += groups.get(&ship).map_or(0, Vec::len);
        }
    }
    let grouped_time = started.elapsed();
    assert_eq!(original_matches, grouped_matches);
    eprintln!(
        "drone scans: original {original_time:?}, grouped {grouped_time:?} (64 events, 64 drones, 200 runs)"
    );
}

#[test]
fn assignment_activity_reports_assist_guard_and_clear() {
    let (mut scene, _, _) = launched();
    let character_id = scene.pilots[&PLAYER].ship.spec.character_id;
    for (command, activity) in
        [(DroneCommand::Assist { character_id }, "assist"), (DroneCommand::Guard { character_id }, "guard")]
    {
        let out = scene.drone_command(PLAYER, &[DRONE_SHIP], command, LATER);
        let updates = notified(&out, "OnDroneActivityChange");
        assert_eq!(updates.len(), 1);
        assert_eq!(
            updates[0],
            &vec![Value::Long(DRONE_SHIP), crate::wire::id(character_id), Value::Str(activity.into())]
        );
    }

    let out = scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::ReturnHome, LATER);
    let updates = notified(&out, "OnDroneActivityChange");
    assert_eq!(updates.len(), 1);
    assert_eq!(updates[0], &vec![Value::Long(DRONE_SHIP), Value::None, Value::None]);
}

#[test]
fn assist_and_guard_follow_the_designated_pilots_combat_target() {
    let (mut scene, drone, _) = launched();
    let character_id = scene.pilots[&PLAYER].ship.spec.character_id;
    let pilot_ship = scene.pilots[&PLAYER].ship.spec.ship_id;
    spawn_rat_at(&mut scene, RAT_SHIP, 1_500.0);

    let assist = scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Assist { character_id }, LATER);
    assert_eq!(
        assist.iter().find_map(|out| match out {
            Out::DroneResults { command, results, .. } => Some((*command, results.clone())),
            _ => None,
        }),
        Some((5, vec![(DRONE_SHIP, None)]))
    );
    assert_eq!(target_of_the_state(&assist), Some(Value::Long(pilot_ship)));
    assert_eq!(
        scene.drones[&drone].follow,
        Some(DroneFollow::Assist { character_id, control_range: CONTROL_RANGE })
    );

    scene.aggressions.push(crate::weapons::Aggression {
        attacker_ship: pilot_ship,
        target_ship: RAT_SHIP,
        module_type_id: 0,
        source_owner_id: character_id,
        target_type_id: 0,
    });
    let assisted = for_the_player(&scene.note_drone_threats(LATER + SECOND));
    assert!(states(&assisted).contains(&(COMBAT as i64)));
    assert_eq!(scene.drones[&drone].task, Task::Engage { target: RAT_SHIP });

    let guard =
        scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Guard { character_id }, LATER + SECOND);
    assert_eq!(
        guard.iter().find_map(|out| match out {
            Out::DroneResults { command, results, .. } => Some((*command, results.clone())),
            _ => None,
        }),
        Some((6, vec![(DRONE_SHIP, None)]))
    );
    assert_eq!(target_of_the_state(&guard), Some(Value::Long(pilot_ship)));
    assert_eq!(
        scene.drones[&drone].follow,
        Some(DroneFollow::Guard { character_id, control_range: CONTROL_RANGE })
    );

    scene.aggressions.push(crate::weapons::Aggression {
        attacker_ship: RAT_SHIP,
        target_ship: pilot_ship,
        module_type_id: 0,
        source_owner_id: 0,
        target_type_id: 0,
    });
    let guarded = for_the_player(&scene.note_drone_threats(LATER + 2 * SECOND));
    assert!(states(&guarded).contains(&(COMBAT as i64)));
    assert_eq!(scene.drones[&drone].task, Task::Engage { target: RAT_SHIP });
}

#[test]
fn mining_and_salvage_orders_are_visible_on_the_drone_state() {
    let (mut scene, drone, _) = work_drone();
    let mine_target = 90_001;
    let pilot_position = scene.ship(PLAYER, LATER).unwrap().position;
    scene.place_asteroid(ore_asteroid(mine_target, pilot_position, 1_000), LATER);
    let mined = scene.drone_command(
        PLAYER,
        &[DRONE_SHIP],
        DroneCommand::MineRepeatedly { target: mine_target },
        LATER,
    );
    assert_eq!(scene.drones[&drone].task, Task::MineRepeatedly { target: mine_target });
    assert_eq!(target_of_the_state(&mined), Some(Value::Long(mine_target)));
    assert!(mined.iter().any(
        |out| matches!(out, Out::DroneResults { command: 7, results, .. } if results == &[(DRONE_SHIP, None)])
    ));
    let character_id = scene.pilots[&PLAYER].ship.spec.character_id;
    let corporation_id = i64::from(scene.pilots[&PLAYER].ship.spec.corporation_id);
    let wreck_id = 90_002;
    scene.place_wreck(
        crate::wreck::Wreck {
            id: wreck_id,
            group_id: crate::wreck::WRECK_GROUP,
            kind: crate::wreck::WreckKind { type_id: 1, name: "Wreck".into(), graphic_id: None },
            position: pilot_position,
            direction: Vec3::new(1.0, 0.0, 0.0),
            radius: 20.0,
            owner_id: character_id,
            corporation_id,
            alliance_id: 0,
            war_faction_id: 0,
            rights: crate::wreck::LootRights { character_id, corporation_id, fleet_id: 0 },
            abandoned: false,
            launcher_id: 0,
            is_empty: false,
            rights_known: true,
            anchor: crate::wreck::ContainerAnchor::Unspecified,
            pull: None,
            velocity: eve_destiny::Vec3::ZERO,
            expires_at: LATER + 60 * SECOND,
        },
        LATER,
    );
    let salvaged =
        scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Salvage { target: None }, LATER + SECOND);
    assert_eq!(scene.drones[&drone].task, Task::Salvage { target: Some(wreck_id) });
    assert_eq!(target_of_the_state(&salvaged), Some(Value::Long(wreck_id)));
    assert!(salvaged.iter().any(
        |out| matches!(out, Out::DroneResults { command: 8, results, .. } if results == &[(DRONE_SHIP, None)])
    ));
}

#[test]
fn ice_drone_orders_follow_the_sde_skill_requirement() {
    let (mut scene, drone, _) = work_drone();
    let drone_type = scene.pilots[&drone].ship.spec.type_id;
    std::sync::Arc::get_mut(&mut scene.profiles).unwrap().ice_drone.insert(drone_type, true);
    let mut ore = ore_asteroid(90_002, scene.pilots[&drone].ship.position, 100);
    ore.group_id = 450;
    scene.place_asteroid(ore.clone(), LATER);
    let order = DroneCommand::MineRepeatedly { target: ore.id };
    let rejected = scene.drone_command(PLAYER, &[DRONE_SHIP], order, LATER);
    assert!(
        rejected.iter().any(
            |o| matches!(o, Out::DroneResults { results, .. } if results[0].1 == Some("INVALID_TARGET"))
        )
    );
    scene.asteroids.get_mut(&ore.id).unwrap().group_id = 465;
    scene.drone_command(PLAYER, &[DRONE_SHIP], order, LATER);
    assert_eq!(scene.drones[&drone].task, Task::MineRepeatedly { target: ore.id });
}

#[test]
fn a_mining_drone_emits_one_host_cycle_after_its_timed_pass_and_return() {
    let (mut scene, drone, _) = work_drone();
    scene.drones.get_mut(&drone).expect("launched drone").work.cycle_ms = 1.0;
    let target = 90_003;
    let drone_position = scene.ship(drone, LATER).unwrap().position;
    scene.place_asteroid(ore_asteroid(target, drone_position, 100), LATER);
    let order = scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::MineRepeatedly { target }, LATER);
    assert!(order.iter().any(
        |out| matches!(out, Out::DroneResults { command: 7, results, .. } if results == &[(DRONE_SHIP, None)])
    ));

    assert!(states(&scene.advance_drones(LATER)).contains(&2));
    assert_eq!(scene.drones[&drone].work_phase, DroneWorkPhase::Cycling);
    let ready_at = scene.drones[&drone].work_ready_at;
    let _ = scene.advance_drones(ready_at);
    assert_eq!(scene.drones[&drone].work_phase, DroneWorkPhase::Returning);
    let completed = scene.advance_drones(ready_at + SECOND);
    let cycles: Vec<_> = completed
        .iter()
        .filter_map(|out| match out {
            Out::DroneWorkCycle { command, target_id, cycle_id, .. } => {
                Some((*command, *target_id, *cycle_id))
            }
            _ => None,
        })
        .collect();
    // the id is drawn from the process-wide counter (modules.rs `next_work_cycle_id`), so only its command and target are fixed
    assert_eq!(
        cycles.iter().map(|(command, target, _)| (*command, *target)).collect::<Vec<_>>(),
        [(7, target)]
    );
    assert_ne!(cycles[0].2, 0);
    assert!(scene.pending_drone_work.contains_key(&DRONE_SHIP));
    assert!(
        scene
            .advance_drones(ready_at + 2 * SECOND)
            .iter()
            .all(|out| !matches!(out, Out::DroneWorkCycle { .. }))
    );
}

#[test]
fn repeated_mining_reaches_the_rock_and_delivers_again_after_returning_and_retargeting() {
    let (mut scene, drone, _) = work_drone();
    let ship = &mut scene.pilots.get_mut(&PLAYER).unwrap().ship;
    ship.velocity = Vec3::ZERO;
    ship.course = Course::Stop;
    let origin = ship.position;
    let first = 90_005;
    let second = 90_006;
    for (target, offset) in [(first, 8_000.0), (second, -8_000.0)] {
        let position = Vec3::new(origin.x + offset, origin.y, origin.z);
        scene.place_asteroid(ore_asteroid(target, position, 100), LATER);
    }
    // The first pass starts in range. The next pass must fly back from the controller.
    scene.pilots.get_mut(&drone).unwrap().ship.position = scene.asteroids[&first].position;
    let mut now = LATER;
    let mut previous = None;
    for (target, remaining) in [(first, 90), (first, 80), (second, 90)] {
        if previous != Some(target) {
            scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::MineRepeatedly { target }, now);
        }
        let mut delivery = None;
        for _ in 0..480 {
            now += SECOND / 4;
            let told = scene.poll(now);
            for args in actions_named(&told, "SetSpeedFraction") {
                assert!(matches!(args[1], Value::Real(speed) if speed.is_finite()));
            }
            let ball = scene.pilots[&drone].ship.ball();
            for v in [ball.position, ball.velocity, ball.direction] {
                assert!(v.x.is_finite() && v.y.is_finite() && v.z.is_finite(), "{v:?}");
            }
            assert!(ball.speed_fraction.is_finite() && ball.max_velocity.is_finite());
            for event in told {
                if let Out::DroneWorkCycle { drone_id: DRONE_SHIP, target_id, cycle_id, .. } = event {
                    assert_eq!(target_id, target);
                    assert!(scene.apart(drone, PLAYER).unwrap() <= SCOOP_DISTANCE);
                    assert!(delivery.replace(cycle_id).is_none());
                }
            }
            if delivery.is_some() {
                break;
            }
        }
        let cycle_id = delivery.unwrap_or_else(|| {
            let phase = scene.drones[&drone].work_phase;
            let distance = scene.distance_to_asteroid(drone, target, now);
            panic!("no delivery for {target} after {previous:?}: {phase:?}, distance {distance:?}")
        });
        scene.drone_work_result(
            PLAYER,
            DRONE_SHIP,
            DroneWorkAnswer {
                target_id: target,
                cycle_id,
                accepted: true,
                units_remaining: remaining,
                depleted_units: 10,
                complete: false,
            },
            now,
        );
        previous = Some(target);
    }
}

fn hold_drone_work(scene: &mut Scene, drone: SessionId, target_id: i64, cycle_id: u64, command: u8) {
    scene.drones.get_mut(&drone).unwrap().work_cycle_id = cycle_id;
    scene
        .pending_drone_work
        .insert(DRONE_SHIP, PendingDroneWork { controller: PLAYER, target_id, cycle_id, command });
}

#[test]
fn mining_results_mirror_stock_monotonically_then_remove_depleted_rocks() {
    let (mut scene, drone, _) = work_drone();
    let target = 90_004;
    let pilot_position = scene.ship(PLAYER, LATER).unwrap().position;
    let watcher = PLAYER + 200;
    let mut observer = crate::scene::tests::spec();
    observer.ship_id += 200;
    observer.character_id += 200;
    scene
        .enter_in_space(
            watcher,
            observer,
            [pilot_position.x + 100.0, pilot_position.y, pilot_position.z],
            [0.0, 0.0, 1.0],
            LATER,
        )
        .unwrap();
    scene.bind(watcher, LATER);
    scene.place_asteroid(ore_asteroid(target, pilot_position, 100), LATER);
    let order = scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::MineRepeatedly { target }, LATER);
    assert!(
        order
            .iter()
            .any(|out| matches!(out, Out::DroneResults { results, .. } if results == &[(DRONE_SHIP, None)]))
    );
    hold_drone_work(&mut scene, drone, target, 1, 7);

    assert!(
        scene
            .drone_work_result(
                u64::MAX,
                DRONE_SHIP,
                DroneWorkAnswer {
                    target_id: target,
                    cycle_id: 1,
                    accepted: true,
                    units_remaining: 40,
                    depleted_units: 60,
                    complete: false
                },
                LATER + SECOND
            )
            .is_empty()
    );
    assert!(
        scene
            .drone_work_result(
                PLAYER,
                DRONE_SHIP,
                DroneWorkAnswer {
                    target_id: target + 1,
                    cycle_id: 1,
                    accepted: true,
                    units_remaining: 40,
                    depleted_units: 60,
                    complete: false
                },
                LATER + SECOND
            )
            .is_empty()
    );
    assert_eq!(scene.asteroids[&target].units_remaining, 100);
    assert!(scene.pending_drone_work.contains_key(&DRONE_SHIP));

    let mined = scene.drone_work_result(
        PLAYER,
        DRONE_SHIP,
        DroneWorkAnswer {
            target_id: target,
            cycle_id: 1,
            accepted: true,
            units_remaining: 40,
            depleted_units: 60,
            complete: false,
        },
        LATER + SECOND,
    );
    assert_eq!(scene.asteroids[&target].units_remaining, 40);
    assert_eq!(scene.drones[&drone].task, Task::MineRepeatedly { target });
    let notices: Vec<_> = mined
        .iter()
        .filter_map(|out| match out {
            Out::Notify { session, name: "OnOreMinedByOther", id_type: "charid", args } => {
                Some((*session, args.as_ref()))
            }
            _ => None,
        })
        .collect();
    let args = [crate::wire::id(target), crate::wire::int(60)];
    assert_eq!(notices, [(PLAYER, args.as_slice()), (watcher, args.as_slice())]);
    assert!(
        scene
            .drone_work_result(
                PLAYER,
                DRONE_SHIP,
                DroneWorkAnswer {
                    target_id: target,
                    cycle_id: 1,
                    accepted: true,
                    units_remaining: 20,
                    depleted_units: 20,
                    complete: false
                },
                LATER + SECOND
            )
            .is_empty()
    );
    assert_eq!(scene.asteroids[&target].units_remaining, 40);

    hold_drone_work(&mut scene, drone, target, 2, 7);
    let stale = scene.drone_work_result(
        PLAYER,
        DRONE_SHIP,
        DroneWorkAnswer {
            target_id: target,
            cycle_id: 2,
            accepted: true,
            units_remaining: 60,
            depleted_units: 40,
            complete: false,
        },
        LATER + 2 * SECOND,
    );
    assert_eq!(scene.asteroids[&target].units_remaining, 40);
    // A late grant never restores stock, but it still tells the scanners how much it took.
    let late_args = [crate::wire::id(target), crate::wire::int(40)];
    let late_notices: Vec<_> = stale
        .iter()
        .filter_map(|out| match out {
            Out::Notify { session, name: "OnOreMinedByOther", id_type: "charid", args } => {
                Some((*session, args.as_ref()))
            }
            _ => None,
        })
        .collect();
    assert_eq!(late_notices, [(PLAYER, late_args.as_slice()), (watcher, late_args.as_slice())]);

    hold_drone_work(&mut scene, drone, target, 3, 7);
    let _ = scene.drone_work_result(
        PLAYER,
        DRONE_SHIP,
        DroneWorkAnswer {
            target_id: target,
            cycle_id: 3,
            accepted: true,
            units_remaining: 0,
            depleted_units: 40,
            complete: true,
        },
        LATER + 3 * SECOND,
    );
    assert!(!scene.asteroids.contains_key(&target));
    assert_eq!(scene.drones[&drone].task, Task::Idle);
}

#[test]
fn a_committed_final_mining_grant_survives_recall_retarget_and_replay() {
    let target = 90_014;
    let next_target = 90_015;
    for next in [DroneCommand::ReturnHome, DroneCommand::MineRepeatedly { target: next_target }] {
        let (mut scene, drone, _) = work_drone();
        let position = scene.ship(PLAYER, LATER).unwrap().position;
        scene.place_asteroid(ore_asteroid(target, position, 40), LATER);
        scene.place_asteroid(ore_asteroid(next_target, position, 100), LATER);
        scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::MineRepeatedly { target }, LATER);
        hold_drone_work(&mut scene, drone, target, 3, 7);
        scene.drone_command(PLAYER, &[DRONE_SHIP], next, LATER);
        let current_task = scene.drones[&drone].task;
        let answer = || DroneWorkAnswer {
            target_id: target,
            cycle_id: 3,
            accepted: true,
            units_remaining: 0,
            depleted_units: 40,
            complete: true,
        };

        let told = scene.drone_work_result(PLAYER, DRONE_SHIP, answer(), LATER + SECOND);

        assert!(!scene.asteroids.contains_key(&target));
        assert_eq!(scene.asteroids[&next_target].units_remaining, 100);
        assert_eq!(scene.drones[&drone].task, current_task);
        assert!(
            told.iter()
                .any(|out| matches!(out, Out::Notify { name: "OnOreMinedByOther", session: PLAYER, .. }))
        );
        assert!(scene.drone_work_result(PLAYER, DRONE_SHIP, answer(), LATER + SECOND).is_empty());
    }
}

#[test]
fn auto_salvage_rejects_foreign_wrecks_but_manual_salvage_repeats_until_complete_even_if_empty() {
    check_manual_salvage(false);
    check_manual_salvage(true);
}

fn check_manual_salvage(recall_before_reply: bool) {
    let (mut scene, drone, _) = work_drone();
    let character_id = scene.pilots[&PLAYER].ship.spec.character_id;
    let corporation_id = i64::from(scene.pilots[&PLAYER].ship.spec.corporation_id);
    let target = 90_005;
    let pilot_position = scene.ship(PLAYER, LATER).unwrap().position;
    scene.place_wreck(
        crate::wreck::Wreck {
            id: target,
            group_id: crate::wreck::WRECK_GROUP,
            kind: crate::wreck::WreckKind { type_id: 1, name: "Foreign wreck".into(), graphic_id: None },
            position: pilot_position,
            direction: Vec3::new(1.0, 0.0, 0.0),
            radius: 20.0,
            owner_id: character_id + 1,
            corporation_id: corporation_id + 1,
            alliance_id: 0,
            war_faction_id: 0,
            rights: crate::wreck::LootRights {
                character_id: character_id + 1,
                corporation_id: corporation_id + 1,
                fleet_id: 0,
            },
            abandoned: false,
            launcher_id: 0,
            is_empty: true,
            rights_known: true,
            anchor: crate::wreck::ContainerAnchor::Unspecified,
            pull: None,
            velocity: eve_destiny::Vec3::ZERO,
            expires_at: LATER + 180 * SECOND,
        },
        LATER,
    );

    let automatic = scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Salvage { target: None }, LATER);
    assert!(automatic.iter().any(|out| matches!(out, Out::DroneResults { command: 8, results, .. } if results == &[(DRONE_SHIP, Some("NO_WRECK"))])));
    assert_eq!(scene.drones[&drone].task, Task::Idle);
    let mut owned = scene.wreck(target).unwrap().clone();
    owned.rights.character_id = character_id;
    owned.id += 1;
    scene.place_wreck(owned.clone(), LATER);
    owned.id += 1;
    scene.place_wreck(owned.clone(), LATER);
    scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Salvage { target: None }, LATER);
    assert_eq!(scene.drones[&drone].task, Task::Salvage { target: Some(target + 1) });
    assert_eq!(scene.next_salvage_target(PLAYER, drone + 1, CONTROL_RANGE), Some(target + 2));
    scene.remove_wreck(target + 1, 0, LATER);
    scene.advance_drones(LATER);
    assert_eq!(scene.drones[&drone].task, Task::Salvage { target: Some(target + 2) });
    let position = scene.command(PLAYER, crate::scene::Command::PositionOf { target_id: owned.id }, LATER);
    assert!(position.iter().any(|out| matches!(out, Out::Position { position, direction: Some(direction), .. } if *position == owned.position && *direction == owned.direction)));

    let manual = scene.drone_command(
        PLAYER,
        &[DRONE_SHIP],
        DroneCommand::Salvage { target: Some(target) },
        LATER + SECOND,
    );
    assert!(manual.iter().any(
        |out| matches!(out, Out::DroneResults { command: 8, results, .. } if results == &[(DRONE_SHIP, None)])
    ));
    assert_eq!(scene.drones[&drone].task, Task::Salvage { target: Some(target) });
    let at = LATER + SECOND;
    let position = scene.wreck(target).unwrap().position;
    scene.pilots.get_mut(&drone).unwrap().ship.position = position;
    let pilot = scene.pilots.get_mut(&PLAYER).unwrap();
    pilot.ship.velocity = Vec3::ZERO;
    pilot.ship.course = Course::Stop;
    let began = scene.advance_drones(at);
    assert!(states(&began).contains(&18));
    let ready = scene.drones[&drone].work_ready_at;
    assert_eq!(ready, at + 60 * SECOND);
    let result = scene.advance_drones(ready);
    assert!(result.iter().any(|out| matches!(out, Out::DroneWorkCycle { command: 8, .. })));
    let cycle = scene.drones[&drone].work_cycle_id;

    let _ = scene.drone_work_result(
        PLAYER,
        DRONE_SHIP,
        DroneWorkAnswer {
            target_id: target,
            cycle_id: cycle,
            accepted: true,
            units_remaining: 1,
            depleted_units: 0,
            complete: false,
        },
        ready,
    );
    assert_eq!(scene.drones[&drone].work_phase, DroneWorkPhase::Cycling);
    assert_eq!(scene.drones[&drone].work_ready_at, ready + 60 * SECOND);
    assert!(scene.wreck(target).is_some_and(|wreck| wreck.is_empty));
    assert_eq!(scene.drones[&drone].task, Task::Salvage { target: Some(target) });

    hold_drone_work(&mut scene, drone, target, 2, 8);
    if recall_before_reply {
        scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::ReturnHome, ready + SECOND);
    }
    let current_task = scene.drones[&drone].task;
    let _ = scene.drone_work_result(
        PLAYER,
        DRONE_SHIP,
        DroneWorkAnswer {
            target_id: target,
            cycle_id: 2,
            accepted: true,
            units_remaining: 0,
            depleted_units: 0,
            complete: true,
        },
        ready + 60 * SECOND,
    );
    assert!(scene.wreck(target).is_none());
    assert_eq!(scene.drones[&drone].task, if recall_before_reply { current_task } else { Task::Idle });
}

#[test]
fn mine_repeatedly_rejects_depleted_rocks_and_cancels_when_control_range_is_lost() {
    let (mut scene, drone, _) = work_drone();
    let pilot_position = hold_the_controller(&mut scene);
    let depleted = 90_006;
    scene.place_asteroid(ore_asteroid(depleted, pilot_position, 0), LATER);
    let refused =
        scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::MineRepeatedly { target: depleted }, LATER);
    assert!(refused.iter().any(|out| matches!(out, Out::DroneResults { command: 7, results, .. } if results == &[(DRONE_SHIP, Some("NO_TARGET"))])));
    assert_eq!(scene.drones[&drone].task, Task::Idle);

    let target = 90_007;
    // Place the rock at a known distance from the controller throughout the work cycle.
    let rock = Vec3::new(pilot_position.x + 1_000.0, pilot_position.y, pilot_position.z);
    scene.place_asteroid(ore_asteroid(target, rock, 100), LATER + SECOND);
    let accepted =
        scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::MineRepeatedly { target }, LATER + SECOND);
    assert!(accepted.iter().any(
        |out| matches!(out, Out::DroneResults { command: 7, results, .. } if results == &[(DRONE_SHIP, None)])
    ));
    let controller_distance = scene.distance_to_asteroid(PLAYER, target, LATER + SECOND).unwrap();
    assert!(controller_distance > 0.0);
    {
        let ai = scene.drones.get_mut(&drone).expect("launched drone");
        ai.work_phase = DroneWorkPhase::Cycling;
        ai.work_ready_at = LATER + 2 * SECOND;
        ai.work_control_range = controller_distance / 2.0;
    }

    let cancelled = scene.advance_drone_work(drone, target, 7, LATER + 2 * SECOND);
    assert!(cancelled.iter().all(|out| !matches!(out, Out::DroneWorkCycle { .. })));
    assert_eq!(scene.drones[&drone].task, Task::Idle);
}

#[test]
fn direct_structure_engage_replaces_the_drone_assignment() {
    const STRUCTURE_ID: i64 = 98_100_020;
    for assisting in [true, false] {
        let (mut scene, drone, _) = launched();
        let character_id = scene.pilots[&PLAYER].ship.spec.character_id;
        let pilot_ship = scene.pilots[&PLAYER].ship.spec.ship_id;
        spawn_rat_at(&mut scene, RAT_SHIP, 1_500.0);
        let here = scene.pilots[&drone].ship.position;
        let mut placement = crate::scene::tests::structure_placement(&scene, LATER);
        placement.structure_id = STRUCTURE_ID;
        placement.position = [here.x + placement.radius + 800.0, here.y, here.z];
        placement.vitals =
            Vitals { shield_capacity: 100.0, armor_hp: 500.0, structure_hp: 300.0, ..Default::default() };
        scene.place_structure(placement, LATER);

        let command = if assisting {
            DroneCommand::Assist { character_id }
        } else {
            DroneCommand::Guard { character_id }
        };
        let assigned = scene.drone_command(PLAYER, &[DRONE_SHIP], command, LATER);
        let activity = if assisting { "assist" } else { "guard" };
        assert_eq!(
            notified(&assigned, "OnDroneActivityChange"),
            vec![&vec![Value::Long(DRONE_SHIP), crate::wire::id(character_id), Value::Str(activity.into())]]
        );
        assert!(scene.drones[&drone].follow.is_some());

        let engaged =
            scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Engage { target: STRUCTURE_ID }, LATER);
        assert!(engaged.iter().any(|out| matches!(out,
            Out::DroneResults { results, .. } if results == &[(DRONE_SHIP, None)])));
        assert!(scene.drones[&drone].follow.is_none());
        assert_eq!(scene.drones[&drone].task, Task::Engage { target: STRUCTURE_ID });
        assert_eq!(
            notified(&engaged, "OnDroneActivityChange"),
            vec![&vec![Value::Long(DRONE_SHIP), Value::None, Value::None]]
        );
        assert!(engaged.iter().any(|out| matches!(
            out,
            Out::Notify { session: PLAYER, name: "OnDroneActivityChange", id_type: "charid", .. }
        )));

        // A threat that would have triggered the old assignment cannot replace this explicit order.
        let (attacker_ship, target_ship) =
            if assisting { (pilot_ship, RAT_SHIP) } else { (RAT_SHIP, pilot_ship) };
        scene.aggressions.push(crate::weapons::Aggression {
            attacker_ship,
            target_ship,
            module_type_id: 0,
            source_owner_id: character_id,
            target_type_id: 0,
        });
        scene.note_drone_threats(LATER + SECOND);
        assert_eq!(scene.drones[&drone].task, Task::Engage { target: STRUCTURE_ID });
        assert!(scene.drones[&drone].follow.is_none());
    }
}

#[test]
fn a_drone_sent_at_a_structure_in_its_reach_fires_at_its_layers_and_the_host_is_told_when_the_shield_is_gone()
{
    const STRUCTURE_ID: i64 = 98_100_020;
    let (mut scene, drone, _) = launched();
    let here = scene.pilots[&drone].ship.position;
    let mut placement = crate::scene::tests::structure_placement(&scene, LATER);
    placement.structure_id = STRUCTURE_ID;
    placement.position = [here.x + 60_000.0 + 800.0, here.y, here.z];
    placement.vitals = crate::health::Vitals {
        shield_capacity: 1.0,
        armor_hp: 500.0,
        structure_hp: 300.0,
        ..Default::default()
    };
    placement.limits = crate::health::StructureLimits { per_second: [1e9; 3], repair_pause: [0.0; 3] };
    scene.place_structure(placement, LATER);

    let mut told =
        scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Engage { target: STRUCTURE_ID }, LATER);
    let results = told.iter().find_map(|out| match out {
        Out::DroneResults { results, .. } => Some(results.clone()),
        _ => None,
    });
    assert_eq!(results, Some(vec![(DRONE_SHIP, None)]), "the drone takes the structure as a target");
    let mut now = LATER;
    for _ in 0..80 {
        now += SECOND / 4;
        told.extend(scene.poll(now));
        if told.iter().any(|o| matches!(o, Out::StructureDamaged { .. })) {
            break;
        }
    }
    assert!(
        told.iter().any(|o| matches!(
            o,
            Out::StructureDamaged { structure_id, depleted: Some(crate::health::Layer::Shield), .. } if *structure_id == STRUCTURE_ID
        )),
        "{told:?}"
    );
}

#[test]
fn a_drone_sent_at_a_distant_structure_approaches_until_its_weapon_can_fire() {
    const STRUCTURE_ID: i64 = 98_100_021;
    let (mut scene, drone, _) = launched();
    let here = scene.pilots[&drone].ship.position;
    let mut placement = crate::scene::tests::structure_placement(&scene, LATER);
    placement.structure_id = STRUCTURE_ID;
    placement.position = [here.x + placement.radius + 10_000.0, here.y, here.z];
    placement.vitals = crate::health::Vitals {
        shield_capacity: 100.0,
        armor_hp: 500.0,
        structure_hp: 300.0,
        ..Default::default()
    };
    placement.limits = crate::health::StructureLimits { per_second: [1e9; 3], repair_pause: [0.0; 3] };
    scene.place_structure(placement, LATER);

    let sent =
        scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Engage { target: STRUCTURE_ID }, LATER);
    assert!(
        sent.iter().any(
            |out| matches!(out, Out::DroneResults { results, .. } if results == &vec![(DRONE_SHIP, None)])
        )
    );
    let drone_updates = for_the_player(&sent);
    assert_eq!(
        actions_named(&drone_updates, "Orbit")[0][..],
        [Value::Long(DRONE_SHIP), Value::Int(STRUCTURE_ID), Value::Int(700)]
    );
    assert_eq!(
        actions_named(&drone_updates, "SetSpeedFraction")[0][..],
        [Value::Long(DRONE_SHIP), Value::Real(1.0)]
    );
    assert!(
        matches!(scene.pilots[&drone].ship.course, Course::Orbit { target: STRUCTURE_ID, .. }),
        "the drone must receive a course toward an out-of-range structure"
    );
    assert_eq!(scene.activity_of(drone), PURSUIT);

    let mut now = LATER;
    let mut told = sent;
    for _ in 0..120 {
        now += SECOND / 4;
        told.extend(scene.poll(now));
        if told.iter().any(
            |out| matches!(out, Out::StructureDamaged { structure_id, .. } if *structure_id == STRUCTURE_ID),
        ) {
            break;
        }
    }
    assert!(
        told.iter().any(
            |out| matches!(out, Out::StructureDamaged { structure_id, .. } if *structure_id == STRUCTURE_ID)
        ),
        "the approaching drone should enter range and damage the structure: {told:?}"
    );
}

/// A Warrior I by the SDE: 4,200 m/s (`maxVelocity`), 900 m/s in orbit (`entityCruiseSpeed`), 4,000 kg with an inertia of 100, shooting out to 2,800 m (`entityAttackRange`).
fn launch_warrior(scene: &mut Scene, ship_id: i64) -> SessionId {
    let mut warrior = hobgoblin();
    warrior.ship_id = ship_id;
    warrior.type_id = 2486;
    warrior.max_velocity = 4_200.0;
    warrior.mass = 4_000.0;
    let mut weapon = laser();
    weapon.module_id = ship_id;
    weapon.turret.weapon_type_id = 2486;
    weapon.turret.raw_damage = [0.0, 0.0, 0.0, 26.0];
    weapon.turret.tracking_speed = 2.7;
    let flight = DroneFlight {
        weapon: Some(weapon),
        graphic_id: 1_099,
        orbit_distance: 500.0,
        attack_range: 2_800.0,
        cruise_fraction: 900.0 / 4_200.0,
        work: DroneWorkProfile::default(),
        effect: None,
    };
    scene.launch_drone(PLAYER, warrior, flight, LATER).unwrap().0
}

/// The controller holds its place, so that only the drones and their target move.
fn hold_the_controller(scene: &mut Scene) -> Vec3 {
    let ship = &mut scene.pilots.get_mut(&PLAYER).unwrap().ship;
    ship.velocity = Vec3::ZERO;
    ship.course = Course::Stop;
    ship.spec.max_velocity = 0.0;
    ship.position
}

#[test]
fn fast_drones_fight_a_rat_that_circles_their_controller_whatever_its_speed() {
    // the nightly Abyssal run: a Lucifer Echo at some 1,000 m/s, 8 km off the pilot, had five Warriors circle it out of range for four minutes without a shot
    for rat_speed in [550.0, 1_009.0, 2_000.0, 4_125.0] {
        let mut scene = scene_with_a_player();
        hold_the_controller(&mut scene);
        let mut rat = rat_spec();
        rat.max_velocity = rat_speed;
        rat.mass = 1_000_000.0;
        rat.agility = 3.0;
        rat.signature_radius = 80.0;
        rat.vitals.shield_capacity = 1e9;
        let place = place_near(&mut scene, 9_000.0);
        let (rat, _) = scene.spawn_npc(rat, rat_identity(0.0), place, LATER);
        let controller_ship = scene.pilots[&PLAYER].ship.spec.ship_id;
        let ship = &mut scene.pilots.get_mut(&rat).unwrap().ship;
        ship.course = Course::Orbit { target: controller_ship, distance: 8_000.0 };
        ship.speed_fraction = 1.0;

        let ids: Vec<i64> = (0..5).map(|n| DRONE_SHIP + n).collect();
        let drones: Vec<SessionId> = ids.iter().map(|id| launch_warrior(&mut scene, *id)).collect();
        // the pilot sends them again every half minute, as the walk does
        let mut told = Vec::new();
        for step in 0..240 {
            let now = LATER + step * SECOND / 4;
            if step % 120 == 0 {
                scene.drone_command(PLAYER, &ids, DroneCommand::Engage { target: RAT_SHIP }, now);
            }
            told.extend(for_the_player(&scene.poll(now + SECOND / 8)));
        }
        for (id, drone) in ids.iter().zip(&drones) {
            let shots = notified(&told, "OnDamageMessage")
                .iter()
                .filter(|args| {
                    let Some(Value::Dict(fields)) = args.first() else { return false };
                    fields.iter().any(|(k, v)| {
                        matches!(k, Value::Str(name) if name == "source") && *v == Value::Long(*id)
                    })
                })
                .count();
            // a shot every four seconds is fifteen a minute; the flight there and the chase of a rat as fast as the drone take some of them
            let least = if rat_speed < 2_500.0 { 10 } else { 5 };
            assert!(
                shots >= least,
                "drone {id} fired {shots} times in a minute at a rat of {rat_speed} m/s, {:?} m off it",
                scene.apart(*drone, rat)
            );
        }
    }
}

#[test]
fn a_drone_slows_to_its_orbit_speed_once_it_fights_and_chases_at_full_speed() {
    let mut scene = scene_with_a_player();
    let here = hold_the_controller(&mut scene);
    let mut still = rat_spec();
    still.vitals.shield_capacity = 1e9;
    let place = place_near(&mut scene, 9_000.0);
    let (rat, _) = scene.spawn_npc(still, rat_identity(0.0), place, LATER);
    let drone = launch_warrior(&mut scene, DRONE_SHIP);
    let sent = scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Engage { target: RAT_SHIP }, LATER);
    // `drone_flight.json`: the order is an orbit of the target at full speed
    assert_eq!(actions_named(&for_the_player(&sent), "SetSpeedFraction")[0][1], Value::Real(1.0));

    let told = run(&mut scene, LATER, 15);
    assert_eq!(scene.activity_of(drone), COMBAT);
    // and once it fights the client is told the speed it orbits at (660 / 2,800 for the recorded Hobgoblin)
    assert_eq!(
        actions_named(&told, "SetSpeedFraction").last().unwrap()[..],
        [Value::Long(DRONE_SHIP), Value::Real(900.0 / 4_200.0)]
    );
    assert!(
        matches!(scene.pilots[&drone].ship.course, Course::Orbit { target: RAT_SHIP, distance } if distance == 500.0)
    );
    let apart = scene.apart(drone, rat).unwrap();
    assert!(apart < 2_100.0, "it fights inside its optimal range: {apart} m");

    // sent at the same target again it keeps its orbit speed
    let again = LATER + 16 * SECOND;
    scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Engage { target: RAT_SHIP }, again);
    run(&mut scene, again, 2);
    assert_eq!(scene.pilots[&drone].ship.speed_fraction, 900.0 / 4_200.0);

    // a target that gets away is chased at full speed, and caught
    scene.pilots.get_mut(&rat).unwrap().ship.position = Vec3::new(here.x - 15_000.0, here.y, here.z);
    let away = LATER + 20 * SECOND;
    let told = run(&mut scene, away, 1);
    assert_eq!(states(&told), [PURSUIT as i64]);
    assert_eq!(scene.pilots[&drone].ship.speed_fraction, 1.0);
    run(&mut scene, away + SECOND, 15);
    assert_eq!(scene.activity_of(drone), COMBAT);
}

#[test]
fn a_fast_drone_reaches_a_small_structure_and_keeps_firing_at_it() {
    const STRUCTURE_ID: i64 = 98_100_022;
    let mut scene = scene_with_a_player();
    let here = hold_the_controller(&mut scene);
    launch_warrior(&mut scene, DRONE_SHIP);
    let mut placement = crate::scene::tests::structure_placement(&scene, LATER);
    placement.structure_id = STRUCTURE_ID;
    placement.radius = 100.0;
    placement.position = [here.x + 9_000.0, here.y, here.z];
    placement.vitals =
        Vitals { shield_capacity: 1e6, armor_hp: 500.0, structure_hp: 300.0, ..Default::default() };
    placement.limits = crate::health::StructureLimits { per_second: [1e9; 3], repair_pause: [0.0; 3] };
    scene.place_structure(placement, LATER);
    scene.drone_command(PLAYER, &[DRONE_SHIP], DroneCommand::Engage { target: STRUCTURE_ID }, LATER);
    let told = run(&mut scene, LATER, 60);
    let shots = notified(&told, "OnDamageMessage").len();
    assert!(shots >= 10, "{shots} shots in a minute");
}

#[test]
fn a_companion_launch_shares_circling_without_reordering_the_controller_notice() {
    let mut scene = scene_with_a_player();
    let position = scene.pilots[&PLAYER].ship.position;
    let observers = [PLAYER + 50, PLAYER + 30];
    for (i, observer) in observers.into_iter().enumerate() {
        let mut ship = crate::scene::tests::spec();
        ship.ship_id += 100 + i as i64;
        ship.character_id += 100 + i as i64;
        scene
            .enter_in_space(
                observer,
                ship,
                [position.x + 200.0 + i as f64 * 20.0, position.y, position.z],
                [1.0, 0.0, 0.0],
                LATER,
            )
            .unwrap();
        scene.bind(observer, LATER);
    }
    let flight = DroneFlight {
        weapon: Some(laser()),
        graphic_id: 1_099,
        orbit_distance: 700.0,
        attack_range: 2_800.0,
        cruise_fraction: 660.0 / 2_800.0,
        work: DroneWorkProfile::default(),
        effect: None,
    };
    let (companion, told) = scene.launch_drone(PLAYER, hobgoblin(), flight, LATER).unwrap();
    let orbit: Vec<_> = told
        .iter()
        .enumerate()
        .filter_map(|(index, out)| {
            if names_of(std::slice::from_ref(out)) != ["Orbit", "SetSpeedFraction"] {
                return None;
            }
            let Out::Notify { session, args, .. } = out else { return None };
            Some((index, *session, args))
        })
        .collect();
    assert_eq!(
        orbit.iter().map(|(_, session, _)| *session).collect::<Vec<_>>(),
        [observers[0], observers[1], PLAYER]
    );
    let own_notice = &told[orbit[2].0 - 1];
    assert_eq!(own_notice.session(), PLAYER);
    assert_eq!(names_of(std::slice::from_ref(own_notice)), ["OnDroneStateChange", "AddBalls2"]);
    assert!(orbit[1].0 < orbit[2].0 - 1);
    for (_, _, args) in orbit.iter().skip(1) {
        assert!(std::ptr::eq(orbit[0].2.as_slice(), args.as_slice()));
        assert_eq!(orbit[0].2.clone().into_bytes(), (*args).clone().into_bytes());
    }
    for observer in [PLAYER, observers[0], observers[1]] {
        assert!(scene.pilots[&observer].sees.contains(&companion));
    }
}

#[test]
fn taking_in_a_drone_shares_the_removal_without_reordering_the_controller_notice() {
    let (mut scene, drone, _) = launched();
    let position = scene.pilots[&drone].ship.position;
    let observers = [PLAYER + 50, PLAYER + 30];
    for (i, observer) in observers.into_iter().enumerate() {
        let mut ship = crate::scene::tests::spec();
        ship.ship_id += 100 + i as i64;
        ship.character_id += 100 + i as i64;
        ship.owner_id = ship.character_id;
        scene
            .enter_in_space(
                observer,
                ship,
                [position.x + 200.0 + i as f64 * 20.0, position.y, position.z],
                [1.0, 0.0, 0.0],
                LATER,
            )
            .unwrap();
        scene.bind(observer, LATER);
    }
    let watchers = scene.observers_of(drone);
    assert_eq!(watchers, [PLAYER, observers[0], observers[1]]);
    let removed = scene.take_in(drone, PLAYER, LATER + SECOND);
    let notifications: Vec<_> =
        removed.iter().filter(|out| matches!(out, Out::Notify { name: "DoDestinyUpdate", .. })).collect();
    assert_eq!(notifications.iter().map(|out| out.session()).collect::<Vec<_>>(), watchers);
    assert_eq!(names_of(std::slice::from_ref(notifications[0])), ["OnDroneStateChange", "RemoveBalls"]);
    for out in notifications.iter().skip(1) {
        assert_eq!(names_of(std::slice::from_ref(*out)), ["RemoveBalls"]);
    }
    let args_of = |out: &Out| match out {
        Out::Notify { args, .. } => args.clone(),
        _ => panic!("expected removal"),
    };
    let own = args_of(notifications[0]);
    let first = args_of(notifications[1]);
    let second = args_of(notifications[2]);
    assert_eq!(&*first, &*second);
    assert!(std::ptr::eq(first.as_slice(), second.as_slice()));
    let (Value::List(own_actions), Value::List(common_actions)) = (&own[0], &first[0]) else {
        panic!("expected Destiny actions")
    };
    assert_eq!(own_actions.last(), common_actions.first());
    assert_eq!(first.into_bytes(), second.into_bytes());
    assert!(scene.session_of(DRONE_SHIP).is_none());
    assert!(!scene.drones.contains_key(&drone));
    for observer in watchers {
        assert!(!scene.pilots[&observer].sees.contains(&drone));
    }
}

#[test]
fn companion_membership_keeps_public_id_order_and_ignores_incomplete_entries() {
    fn link(scene: &mut Scene, session: SessionId) -> &mut crate::ship::DroneLink {
        scene.pilots.get_mut(&session).unwrap().ship.npc.as_mut().unwrap().drone.as_mut().unwrap()
    }

    let (mut scene, first, _) = launched();
    let second = launch_warrior(&mut scene, DRONE_SHIP - 1);
    let other = launch_warrior(&mut scene, DRONE_SHIP + 1);
    let abandoned = launch_warrior(&mut scene, DRONE_SHIP + 2);
    let no_link = launch_warrior(&mut scene, DRONE_SHIP + 3);

    let home = link(&mut scene, second);
    home.kind = crate::ship::CompanionKind::Fighter;
    home.squadron = Some(crate::ship::Squadron { members_max: 1, told_size: 1 });
    link(&mut scene, other).controller = PLAYER + 1;
    link(&mut scene, abandoned).controller = 0;
    scene.pilots.get_mut(&no_link).unwrap().ship.npc.as_mut().unwrap().drone = None;
    let ai = scene.drones[&first].clone();
    let missing_pilot = u64::MAX;
    assert!(!scene.pilots.contains_key(&missing_pilot));
    scene.drones.insert(missing_pilot, ai.clone());
    assert!(scene.pilots[&PLAYER].ship.npc.is_none());
    scene.drones.insert(PLAYER, ai);

    let requested = [
        (PLAYER, vec![DRONE_SHIP - 1, DRONE_SHIP]),
        (PLAYER + 1, vec![DRONE_SHIP + 1]),
        (0, vec![DRONE_SHIP + 2]),
        (PLAYER + 2, vec![]),
    ];
    for (controller, expected) in requested {
        assert_eq!(scene.drones_of(controller), expected);
        assert_eq!(scene.drone_ship_ids(controller).count(), expected.len());
        assert_eq!(scene.drone_ship_ids(controller).next().is_none(), expected.is_empty());
    }
    scene.drones.remove(&first);
    assert_eq!(scene.drones_of(PLAYER), [DRONE_SHIP - 1]);
    assert_eq!(scene.drone_ship_ids(PLAYER).count(), 1);
}
