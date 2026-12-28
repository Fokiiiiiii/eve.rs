use super::*;

const SECOND: i64 = TICKS_PER_SECOND;

fn kin(position: [f64; 3], velocity: [f64; 3], radius: f64) -> Kinematics {
    Kinematics { position, velocity, radius, signature_radius: radius }
}

/// The scourge rocket of the reference's recording (`oracle/fixtures/scenarios/missile.json`): 2250 m/s, two seconds of flight, the ball of 300 m radius and 100 kg.
fn scourge() -> Missile {
    Missile {
        charge_type_id: 266,
        group_id: 387,
        name: "Scourge Rocket".to_string(),
        radius: 300.0,
        mass: 100.0,
        agility: 5.220_125_693_558_398,
        hit_points: 90.0,
        max_velocity: 2_250.0,
        flight_time_ms: 2_000.0,
        explosion_radius: 20.0,
        explosion_velocity: 150.0,
        damage_reduction_factor: 0.644,
        damage_reduction_sensitivity: 5.5,
        dot: None,
    }
}

fn shooter() -> Shooter {
    Shooter {
        session: 7,
        ship_id: 9_988_400_003_581,
        telemetry_ship_id: 9_988_400_003_581,
        module_id: 9_988_400_003_586,
        weapon_type_id: 10_629,
        owner_id: 140_000_465,
        corporation_id: 1_000_006,
        alliance_id: 0,
    }
}

fn fired(attacker: &Kinematics, target: &Kinematics, spec: Missile) -> MissileEntity {
    MissileEntity::launch(
        MISSILE_ID_BASE,
        shooter(),
        980_050_000_111,
        spec,
        [0.0, 0.0, 38.115, 0.0],
        attacker,
        target,
        0,
    )
}

#[test]
fn crowded_scene_matches_ordered_scans_and_individual_updates() {
    use crate::brains::rat_tests::{LATER, RAT_SHIP, rat_identity, rat_spec, system};
    use crate::npc::NpcPlace;
    use crate::scene::tests::{STATION, spec};
    use std::hint::black_box;

    fn measure(name: &str, mut run: impl FnMut()) {
        run();
        let mut samples = [0; 7];
        for sample in &mut samples {
            let start = std::time::Instant::now();
            run();
            *sample = start.elapsed().as_nanos();
        }
        samples.sort_unstable();
        eprintln!("{name}: {} ns", samples[3]);
    }

    fn encoded(updates: Vec<Out>) -> Vec<(SessionId, eve_marshal::Bytes)> {
        updates
            .into_iter()
            .map(|out| match out {
                Out::Notify { session, name: "DoDestinyUpdate", id_type: "clientID", args } => {
                    (session, args.into_bytes())
                }
                _ => panic!("unexpected output"),
            })
            .collect()
    }

    let mut scene = Scene::new(system());
    let mut viewers = Vec::new();
    for i in 1..=128 {
        let mut hull = spec();
        hull.ship_id += i;
        hull.character_id += i;
        let session = (i * 73 % 131) as u64;
        scene.undock(session, hull, STATION, LATER).unwrap();
        viewers.push(session);
    }
    let subject = viewers.pop().unwrap();
    let origin = scene.pilots[&subject].ship.position;
    for i in 0..512 {
        let mut rat = rat_spec();
        rat.ship_id = RAT_SHIP + i;
        let position = Vec3::new(origin.x + 500.0 + (511 - i) as f64 * 20.0, origin.y, origin.z);
        scene.insert_npc(rat, rat_identity(0.0), NpcPlace::at_rest(position), LATER);
    }
    for &session in &viewers {
        scene.pilots.get_mut(&session).unwrap().bound = true;
    }
    let mut ordered: Vec<_> = scene.pilots.keys().copied().collect();
    ordered.sort_by_key(|s| (scene.pilots[s].entered, *s));
    assert_eq!(scene.in_entry_order(), ordered);
    assert_eq!(scene.missile_audience(origin), viewers);
    let ids: Vec<_> = ordered.iter().map(|s| scene.pilots[s].ship.spec.ship_id).collect();
    for &id in ids.iter().chain([&-1]) {
        let expected = scene.pilots.iter().find(|(_, p)| p.ship.spec.ship_id == id).map(|(&s, _)| s);
        assert_eq!(scene.session_of(id), expected);
    }
    measure("ship lookup batch", || {
        for &id in &ids {
            black_box(scene.session_of(id));
        }
    });
    measure("missile audiences x64", || {
        for _ in 0..64 {
            black_box(scene.missile_audience(origin));
        }
    });
    let opponents = || scene.opponents_of_with_range(subject, LATER, 100_000.0);
    assert_eq!(opponents(), (RAT_SHIP..RAT_SHIP + 512).rev().collect::<Vec<_>>());
    measure("drone candidates", || {
        black_box(opponents());
    });
    scene.drone_threats.insert(subject, vec![(RAT_SHIP, LATER), (RAT_SHIP, LATER - 1)]);
    let mut prioritized = vec![RAT_SHIP];
    for id in (RAT_SHIP..RAT_SHIP + 512).rev() {
        if !prioritized.contains(&id) {
            prioritized.push(id);
        }
    }
    assert_eq!(scene.opponents_of_with_range(subject, LATER, 100_000.0), prioritized);

    // Saturate the stamp lead to compare repeated deliveries at exactly the same stamp.
    for _ in 0..3 {
        scene.next_stamp(LATER);
    }
    let stamp = scene.next_stamp(LATER);
    let add = scene.introduction(subject, LATER).unwrap();
    let prime = scene.station_undock_movement_prime(subject, stamp).unwrap();
    let expected = encoded(
        viewers
            .iter()
            .flat_map(|&s| {
                [
                    Scene::notify(s, "DoDestinyUpdate", payload::destiny_update(add.clone(), true)),
                    Scene::update(s, prime.clone()),
                ]
            })
            .collect(),
    );
    let mut arrival = || {
        for &s in &viewers {
            scene.pilots.get_mut(&s).unwrap().sees.remove(&subject);
        }
        encoded(scene.announce_arrival(subject, LATER))
    };
    assert_eq!(arrival(), expected);
    measure("arrival and encode", || {
        black_box(arrival());
    });
    assert_eq!(scene.observers_of(subject), viewers);
    measure("observers x64", || {
        for _ in 0..64 {
            black_box(scene.observers_of(subject));
        }
    });
    let mut missile = fired(&at_rest(0.0), &at_rest(3000.0), scourge());
    missile.watchers.extend(&viewers);
    missile.watchers.insert(subject);
    let removal = payload::remove_ships(stamp, [missile.id]);
    let expected = encoded(
        missile
            .watchers
            .iter()
            .filter(|&&s| s != subject)
            .map(|&s| Scene::update(s, vec![removal.clone()]))
            .collect(),
    );
    assert_eq!(encoded(scene.missile_gone(&missile, false, LATER)), expected);
    measure("missile removal and encode", || {
        black_box(encoded(scene.missile_gone(&missile, false, LATER)));
    });
    let removed = scene.pilots.remove(&subject).unwrap();
    assert_eq!(scene.session_of(removed.ship.spec.ship_id), None);
    assert!(!scene.in_entry_order().contains(&subject));

    let mut mixed = Scene::new(system());
    for i in 1..=32 {
        let mut hull = spec();
        hull.ship_id += i;
        hull.character_id += i;
        let position = [1_000_000.0, 5000.0 * i as f64, 0.0];
        mixed.enter_in_space(i as u64, hull, position, [1.0, 0.0, 0.0], LATER).unwrap();
        let mut drone = spec();
        drone.ship_id += 1000 + i;
        drone.character_id = 0;
        drone.modules.clear();
        let flight = crate::drones::DroneFlight {
            weapon: None,
            graphic_id: 1,
            orbit_distance: 700.0,
            attack_range: 2000.0,
            cruise_fraction: 0.5,
            work: Default::default(),
            effect: None,
        };
        mixed.launch_drone(i as u64, drone, flight, LATER).unwrap();
    }
    for i in 0..256 {
        let mut rat = rat_spec();
        rat.ship_id = RAT_SHIP + i;
        let place = NpcPlace::at_rest(Vec3::new(1_100_000.0, 1000.0 * i as f64, 0.0));
        mixed.insert_npc(rat, rat_identity(0.0), place, LATER);
        let missile = MissileEntity::launch(
            MISSILE_ID_BASE + i,
            shooter(),
            RAT_SHIP + i,
            scourge(),
            [0.0; 4],
            &at_rest(0.0),
            &at_rest(1_100_000.0),
            LATER,
        );
        mixed.missiles.insert(missile.id, missile);
    }
    let mut now = LATER;
    measure("mixed poll", || {
        now += SECOND / 10;
        black_box(mixed.poll(now));
    });
    assert_eq!(mixed.missiles.len(), 256);
    let mut replacement = mixed.pilots[&1].ship.spec.clone();
    let old = replacement.ship_id;
    assert_eq!(mixed.session_of(old), Some(1));
    replacement.ship_id += 5000;
    mixed.respec(1, replacement, now);
    assert_eq!(mixed.session_of(old), None);
    assert_eq!(mixed.session_of(old + 5000), Some(1));
}

fn at_rest(x: f64) -> Kinematics {
    kin([x, 0.0, 0.0], [0.0; 3], 50.0)
}

/// The `AddBalls2` of the first missile the reference launched in the recording, byte for byte, the ball of the entity this builds.
#[test]
fn the_ball_of_a_missile_is_the_one_the_reference_launched() {
    let recorded = "012e8abf6a00800eb4e0eb0e000500009643e77da3cf02295242d4a8b21cdb5708c29bf160716c3c424205000000000000594000ffffffffffffffff46420f000000000000a00c45000000000000000000000000000000000000000000000000450ba74000000000ffef38882fe40000000000afc3fdb9089b150900000000000056b266d302295242204b5ad3da5708c2e4cde0716c3c4242";
    let launch = Vec3::new(311_989_845_645.967_2, -13_069_149_078.332_436, 156_646_302_401.887_54);
    let target = Vec3::new(311_989_849_498.786_5, -13_069_146_731.286_682, 156_646_302_657.608_52);
    let missile = MissileEntity {
        bank: 0,
        credit: Default::default(),
        id: MISSILE_ID_BASE,
        shooter: shooter(),
        target: 980_050_000_111,
        spec: scourge(),
        raw_damage: [0.0, 0.0, 38.115, 0.0],
        launch_position: launch,
        position: launch,
        velocity: REST,
        direction: unit(sub(target, launch), Vec3::new(1.0, 0.0, 0.0)),
        launched_at: 0,
        stepped_at: 0,
        expires_at: 0,
        spreads: true,
        phase: Phase::Flying,
        hit_points: 90.0,
        target_seen: target,
        target_at_launch: target,
        watchers: BTreeSet::new(),
    };
    // the target is a rat of 50 m: the missile follows it at minus the two radii, 300 + 50
    let buffer = payload::add_balls_buffer(1_790_937_646, &[missile.ball(50.0)]).unwrap();
    let Value::Buffer(bytes) = buffer else { panic!("{buffer:?}") };
    let hex: String = bytes.iter().map(|byte| format!("{byte:02x}")).collect();
    assert_eq!(hex, recorded);
}

#[test]
fn the_slim_item_and_the_launch_are_what_the_client_was_sent() {
    let (attacker, target) = (at_rest(0.0), at_rest(4_500.0));
    let missile = fired(&attacker, &target, scourge());
    let keys: Vec<&str> = missile.slim_entries().iter().map(|(k, _)| *k).collect();
    assert_eq!(
        keys,
        ["itemID", "typeID", "ownerID", "name", "groupID", "categoryID", "sourceShipID", "launchModules"]
    );
    let entries = missile.slim_entries();
    assert_eq!(entries[1].1, int(266));
    assert_eq!(entries[3].1, crate::wire::slim_name("Scourge Rocket"));
    assert_eq!((entries[4].1.clone(), entries[5].1.clone()), (int(387), int(8)));
    assert_eq!(entries[7].1, list([id(9_988_400_003_586)]));
    let actions = launch_actions(1_790_937_646, &missile, 50.0).unwrap();
    assert_eq!(actions.len(), 2, "the ball and the launch are told together");
    let launched = payload::action(
        1_790_937_646,
        "LaunchMissile",
        [id(MISSILE_ID_BASE), id(980_050_000_111), id(9_988_400_003_581), int(1), int(1)],
    );
    assert_eq!(actions[1], launched);
}

#[test]
fn a_missile_is_put_at_a_muzzle_in_front_of_the_ship_towards_the_target() {
    // a ship of 47 m is given a muzzle of 21 m (its radius times 0.45, between 12 and 90)
    let near = muzzle(&kin([0.0; 3], [0.0; 3], 47.0), Vec3::new(1_000.0, 0.0, 0.0));
    assert!((near.x - 21.15).abs() < 1e-9 && near.y == 0.0);
    assert_eq!(muzzle(&kin([0.0; 3], [0.0; 3], 5.0), Vec3::new(0.0, 1_000.0, 0.0)).y, 12.0);
    assert_eq!(muzzle(&kin([0.0; 3], [0.0; 3], 500.0), Vec3::new(0.0, 0.0, 1_000.0)).z, 90.0);
}

#[test]
fn a_missile_that_takes_1_6_seconds_or_more_to_get_there_spreads_and_a_nearer_target_does_not() {
    // 2250 m/s: 3.6 km of surface is 1.6 s
    assert!(fired(&at_rest(0.0), &at_rest(3_700.0 + 50.0 + 21.0), scourge()).spreads);
    assert!(!fired(&at_rest(0.0), &at_rest(3_000.0), scourge()).spreads);
    // what spreads starts at rest and what does not starts at its top speed
    let (far, near) = (
        fired(&at_rest(0.0), &at_rest(4_500.0), scourge()),
        fired(&at_rest(0.0), &at_rest(1_000.0), scourge()),
    );
    assert_eq!((far.ball(50.0).speed_fraction, far.ball(50.0).velocity), (0.0, REST));
    assert_eq!(near.ball(50.0).speed_fraction, 1.0);
    assert!((length(near.ball(50.0).velocity) - 2_250.0).abs() < 1e-6);
}

#[test]
fn a_missile_homes_on_its_target_and_reaches_it_when_it_gets_within_its_radius() {
    let mut missile = fired(&at_rest(0.0), &at_rest(2_250.0 + 21.15), scourge());
    let target = at_rest(2_250.0 + 21.15);
    // 2250 m of the target's centre less its radius of 50 is 2200 m from the muzzle of 21: a second less a hair
    let mut now = 0;
    let mut reached = None;
    while now < 2 * SECOND && reached.is_none() {
        now += SECOND / 10;
        if missile.advance(Some(&target), now) == Motion::Reached {
            reached = Some(now);
        }
    }
    let reached = reached.expect("it gets there");
    assert_eq!(
        reached, SECOND,
        "after the tenth step, which is the one that crosses the radius of the target"
    );
    // it stops where it touches the target's radius, not at its centre
    let distance = length(sub(missile.position, vec(target.position)));
    assert!((distance - 50.0).abs() < 1.0, "{distance}");
}

#[test]
fn a_missile_does_not_fly_through_a_target_in_one_long_step() {
    let mut missile = fired(&at_rest(0.0), &at_rest(1_000.0), scourge());

    assert_eq!(missile.advance(Some(&at_rest(1_000.0)), 10 * SECOND), Motion::Reached);
    assert!(missile.position.x < 1_000.0, "it stopped at the surface: {:?}", missile.position);
}

#[test]
fn a_missile_turns_at_once_to_follow_a_target_that_moves() {
    let mut missile = fired(&at_rest(0.0), &at_rest(3_000.0), scourge());
    // the target runs off at a right angle: the missile's heading follows it, and the closing speed is the missile's own
    let mut now = 0;
    let mut y = 0.0;
    for _ in 0..3 {
        now += SECOND / 10;
        y += 100.0;
        let target = kin([3_000.0, y, 0.0], [0.0, 1_000.0, 0.0], 50.0);
        missile.advance(Some(&target), now);
        let toward = unit(sub(vec(target.position), missile.position), REST);
        assert!(dot(missile.direction, toward) > 0.999, "it is aimed at where the target is");
    }
    assert!(missile.position.y > 0.0, "it went after the target");
    assert!((length(missile.velocity) - 2_250.0).abs() < 1e-6);
}

#[test]
fn a_missile_that_cannot_catch_its_target_stalls_when_its_flight_time_is_up_short_of_it() {
    // the target is out of reach, and runs: 2 s of 2250 m/s is 4.5 km, the target is 20 km off
    let mut missile = fired(&at_rest(0.0), &at_rest(20_000.0), scourge());
    let target = at_rest(20_000.0);
    let mut now = 0;
    let outcome = loop {
        now += SECOND / 10;
        match missile.advance(Some(&target), now) {
            Motion::Flew => continue,
            other => break other,
        }
    };
    assert_eq!(outcome, Motion::RanOut);
    // the flight is two seconds and the time to clear the radius of the ship that fired it (a ship of 50 m: 50 / 2250 s)
    assert!(
        now >= missile.expires_at && now - missile.expires_at <= SECOND / 10,
        "{now} {}",
        missile.expires_at
    );
    assert!(
        missile.position.x < 4_800.0 && missile.position.x > 4_000.0,
        "it did not go beyond what it flies: {:?}",
        missile.position
    );
}

#[test]
fn a_step_is_never_longer_than_the_flight_time_the_missile_has_left() {
    let mut missile = fired(&at_rest(0.0), &at_rest(20_000.0), scourge());
    let target = at_rest(20_000.0);
    // one poll a long time after it was fired still only flies what it had: 2 s and a hair
    missile.advance(Some(&target), 60 * SECOND);
    assert!(missile.position.x < 4_700.0, "{:?}", missile.position);
}

#[test]
fn a_late_poll_does_not_sweep_the_target_past_missile_expiry() {
    for (last_position, expected) in [(3_000.0, Motion::RanOut), (-15_000.0, Motion::Reached)] {
        let mut missile = fired(&at_rest(0.0), &at_rest(20_000.0), scourge());
        // Over a four-second sample, only the faster target reaches the missile before its two-second expiry.
        assert_eq!(missile.advance(Some(&at_rest(last_position)), 4 * SECOND), expected);
    }
}

#[test]
fn a_missile_has_the_hit_points_of_its_charge_apart_from_any_ship() {
    let missile = fired(&at_rest(0.0), &at_rest(1_000.0), scourge());
    assert_eq!(missile.hit_points, 90.0);
    assert!(missile.is_flying());
}
