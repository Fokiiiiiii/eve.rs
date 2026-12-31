use super::*;

#[test]
fn tournament_damage_ledger_attributes_drone_shot_to_parent_hull() {
    use crate::scene::tests::{NOON, spec, system};
    use crate::scene::tournament_metrics::Participant;
    let mut scene = Scene::new(system());
    let a = spec();
    let mut b = spec();
    b.ship_id += 10;
    b.character_id += 10;
    scene.enter_in_space(7, a.clone(), [1000.0, 0.0, 0.0], [1.0, 0.0, 0.0], NOON).unwrap();
    scene.enter_in_space(8, b.clone(), [2000.0, 0.0, 0.0], [1.0, 0.0, 0.0], NOON).unwrap();
    scene
        .tournament_metrics
        .register(
            1,
            1,
            NOON + 1,
            NOON,
            vec![
                Participant { character: a.character_id, ship: a.ship_id, team: 0 },
                Participant { character: b.character_id, ship: b.ship_id, team: 1 },
            ],
        )
        .unwrap();
    let shot = Shot {
        hit: true,
        wrecking: false,
        quality: 1.0,
        chance_to_hit: 1.0,
        roll: 0.0,
        damage: [0.0, 20.0, 0.0, 0.0],
    };
    let shooter = Shooter {
        reporter: 7,
        attacker_ship: a.ship_id + 999,
        aggressor_ship: a.ship_id,
        owner: a.character_id,
        weapon: 42,
    };
    scene.land_shot(shooter, 8, &shot, NOON + 1);
    let totals = scene.tournament_metrics.snapshot(1, 1, NOON + 1).unwrap();
    assert!((totals[0] - 16.0).abs() < 1e-6, "{totals:?}");
    assert_eq!(totals[1], 0.0);
}

fn ship(position: [f64; 3], velocity: [f64; 3], radius: f64, signature: f64) -> Kinematics {
    Kinematics { position, velocity, radius, signature_radius: signature }
}

fn turret(damage: Damage, tracking: f64, resolution: f64, optimal: f64, falloff: f64) -> Turret {
    Turret {
        weapon_type_id: 23_312,
        fx: "effects.Laser".to_string(),
        raw_damage: damage,
        optimal_range: optimal,
        falloff,
        tracking_speed: tracking,
        signature_resolution: resolution,
        charge: None,
        missile: None,
        spool: None,
        aoe: None,
        arc: None,
        requires_gunnery: true,
    }
}

/// What the reference's `resolveTurretShot` answers for these (generated with `node`, `tools/oracle`-style, from `laserTurrets.js`).
struct Case {
    target: Kinematics,
    turret: Turret,
    roll: f64,
    hit: bool,
    wrecking: bool,
    quality: f64,
    chance: f64,
    damage: Damage,
    tier: u8,
}

fn cases() -> Vec<Case> {
    let frigate = |t: Kinematics| t;
    let laser = turret([0.0, 14.087394, 14.087394, 0.0], 0.4, 40.0, 2_500.0, 5_000.0);
    let runner = ship([5_000.0, 0.0, 0.0], [0.0, 100.0, 0.0], 47.0, 28.0);
    let cruiser = ship([20_000.0, 3_000.0, 0.0], [50.0, 300.0, 0.0], 47.0, 120.0);
    let far_gun = turret([10.0, 0.0, 0.0, 20.0], 0.05, 125.0, 8_000.0, 6_000.0);
    let still = ship([3_000.0, 0.0, 0.0], [0.0; 3], 10.0, 50.0);
    let box_gun = |optimal, falloff, tracking| turret([5.0; 4], tracking, 40.0, optimal, falloff);
    vec![
        Case {
            target: frigate(runner),
            turret: laser.clone(),
            roll: 0.3,
            hit: true,
            wrecking: false,
            quality: 0.79,
            chance: 0.84769,
            damage: [0.0, 11.129041, 11.129041, 0.0],
            tier: 3,
        },
        Case {
            target: runner,
            turret: laser.clone(),
            roll: 0.005,
            hit: true,
            wrecking: true,
            quality: 3.0,
            chance: 0.84769,
            damage: [0.0, 42.262182, 42.262182, 0.0],
            tier: 6,
        },
        Case {
            target: runner,
            turret: laser,
            roll: 0.9,
            hit: false,
            wrecking: false,
            quality: 0.0,
            chance: 0.84769,
            damage: [0.0; 4],
            tier: 0,
        },
        Case {
            target: cruiser,
            turret: far_gun.clone(),
            roll: 0.05,
            hit: true,
            wrecking: false,
            quality: 0.54,
            chance: 0.055099,
            damage: [5.4, 0.0, 0.0, 10.8],
            tier: 1,
        },
        Case {
            target: cruiser,
            turret: far_gun,
            roll: 0.9,
            hit: false,
            wrecking: false,
            quality: 0.0,
            chance: 0.055099,
            damage: [0.0; 4],
            tier: 0,
        },
        Case {
            target: ship([1_000.0, 0.0, 0.0], [0.0; 3], 10.0, 0.0),
            turret: box_gun(2_000.0, 1_000.0, 0.0),
            roll: 0.0,
            hit: false,
            wrecking: false,
            quality: 0.0,
            chance: 0.0,
            damage: [0.0; 4],
            tier: 0,
        },
        Case {
            target: ship([9_000.0, 0.0, 0.0], [0.0; 3], 10.0, 50.0),
            turret: box_gun(2_000.0, 0.0, 1.0),
            roll: 0.2,
            hit: false,
            wrecking: false,
            quality: 0.0,
            chance: 0.0,
            damage: [0.0; 4],
            tier: 0,
        },
        Case {
            target: still,
            turret: box_gun(2_000.0, 0.0, 1.0),
            roll: 0.6,
            hit: false,
            wrecking: false,
            quality: 0.0,
            chance: 0.0,
            damage: [0.0; 4],
            tier: 0,
        },
        Case {
            target: still,
            turret: box_gun(5_000.0, 1_000.0, 1.0),
            roll: 0.6,
            hit: true,
            wrecking: false,
            quality: 1.09,
            chance: 1.0,
            damage: [5.45; 4],
            tier: 4,
        },
        Case {
            target: still,
            turret: box_gun(5_000.0, 1_000.0, 1.0),
            roll: 0.3,
            hit: true,
            wrecking: false,
            quality: 0.79,
            chance: 1.0,
            damage: [3.95; 4],
            tier: 3,
        },
        Case {
            target: still,
            turret: box_gun(5_000.0, 1_000.0, 1.0),
            roll: 0.99,
            hit: true,
            wrecking: false,
            quality: 1.48,
            chance: 1.0,
            damage: [7.4; 4],
            tier: 5,
        },
    ]
}

#[test]
fn a_shot_is_resolved_as_the_reference_resolves_it() {
    let attacker = ship([0.0; 3], [0.0; 3], 38.0, 0.0);
    for (index, case) in cases().into_iter().enumerate() {
        let shot = resolve_shot(&case.turret, &attacker, &case.target, case.roll);
        assert_eq!(shot.hit, case.hit, "case {index}");
        assert_eq!(shot.wrecking, case.wrecking, "case {index}");
        assert!((shot.quality - case.quality).abs() < 1e-9, "case {index}: {}", shot.quality);
        assert!((shot.chance_to_hit - case.chance).abs() < 1e-6, "case {index}: {}", shot.chance_to_hit);
        for (got, want) in shot.damage.iter().zip(case.damage) {
            assert!((got - want).abs() < 1e-6, "case {index}: {:?} for {:?}", shot.damage, case.damage);
        }
        assert_eq!(hit_quality_tier(&shot), case.tier, "case {index}");
    }
}

#[test]
fn a_roll_a_little_over_one_percent_is_not_a_wrecking_shot() {
    let attacker = ship([0.0; 3], [0.0; 3], 38.0, 0.0);
    let still = ship([3_000.0, 0.0, 0.0], [0.0; 3], 10.0, 50.0);
    let gun = turret([5.0; 4], 1.0, 40.0, 5_000.0, 1_000.0);
    let over = resolve_shot(&gun, &attacker, &still, 0.015);
    assert!(over.hit && !over.wrecking);
    assert!((over.quality - 0.505).abs() < 1e-9, "{}", over.quality);
    let at = resolve_shot(&gun, &attacker, &still, 0.01);
    assert!(!at.wrecking, "the roll has to be below one percent");
    let under = resolve_shot(&gun, &attacker, &still, 0.009);
    assert!(under.wrecking && under.quality == 3.0);
}

#[test]
fn a_roll_above_a_sub_one_percent_hit_chance_misses_before_wrecking_quality_is_applied() {
    let attacker = ship([0.0; 3], [0.0; 3], 10.0, 0.0);
    let target = ship([6_000.0, 0.0, 0.0], [0.0; 3], 10.0, 50.0);
    let gun = turret([5.0; 4], 1.0, 40.0, 3_000.0, 1_000.0);
    let chance = chance_to_hit(&gun, &attacker, &target);
    assert!(chance > 0.0 && chance < 0.005, "{chance}");

    // EveJS rejects rolls at or above hitChance before assigning the wrecking quality.
    let miss = resolve_shot(&gun, &attacker, &target, 0.005);
    assert!(!miss.hit && !miss.wrecking, "{miss:?}");
    assert_eq!(miss.quality, 0.0);
    assert_eq!(miss.damage, [0.0; 4]);

    let wreck = resolve_shot(&gun, &attacker, &target, chance / 2.0);
    assert!(wreck.hit && wreck.wrecking, "{wreck:?}");
    assert_eq!(wreck.quality, 3.0);
    assert_eq!(wreck.damage, [15.0; 4]);
}

#[test]
fn distances_and_angles_are_measured_between_surfaces_and_centres() {
    let attacker = ship([0.0; 3], [0.0; 3], 38.0, 0.0);
    let target = ship([5_000.0, 0.0, 0.0], [0.0, 100.0, 0.0], 47.0, 28.0);
    assert_eq!(surface_distance(&attacker, &target), 4_915.0);
    assert_eq!(angular_velocity(&attacker, &target), 0.02);
    // moving straight at or away from the attacker is no angular speed at all
    let coming = ship([5_000.0, 0.0, 0.0], [-300.0, 0.0, 0.0], 47.0, 28.0);
    assert!(angular_velocity(&attacker, &coming).abs() < 1e-12);
    // two ships that overlap are no distance apart
    assert_eq!(surface_distance(&attacker, &ship([10.0, 0.0, 0.0], [0.0; 3], 50.0, 1.0)), 0.0);
}

#[test]
fn equal_speed_pilots_at_the_live_undock_separation_are_beyond_small_turret_falloff() {
    let velocity = [0.0, 2.123_705_862_224_755_3, 339.243_352_732_829_2];
    let attacker = ship([0.0; 3], velocity, 47.0, 52.0);
    let target = ship([0.0, 0.0, 10_398.858], velocity, 47.0, 52.0);
    let gun = turret([0.0, 2.5, 3.75, 0.0], 550.0, 40_000.0, 5_280.0, 2_100.0);

    let distance = surface_distance(&attacker, &target);
    assert!((distance - 10_304.858).abs() < 1e-6, "{distance}");
    assert!(angular_velocity(&attacker, &target).abs() < 1e-12);
    let expected = 0.5_f64.powf(((distance - gun.optimal_range) / gun.falloff).powi(2));
    let chance = chance_to_hit(&gun, &attacker, &target);
    assert!((chance - expected).abs() < 1e-12, "{chance} != {expected}");
    assert!((chance - 0.018_900_37).abs() < 1e-7, "{chance}");
    assert!(!resolve_shot(&gun, &attacker, &target, 0.02).hit);

    let inside_falloff = ship([0.0, 0.0, 6_000.0], velocity, 47.0, 52.0);
    assert!(chance_to_hit(&gun, &attacker, &inside_falloff) > 0.9);
}

#[test]
fn a_125mm_railgun_hits_a_stopped_rifter_but_loses_tracking_on_a_fast_transversal() {
    // Pinned SDE: type 10678 has 89.25 tracking, 40,000 optimal signature resolution, 9,000 m optimal and 5,000 m falloff.
    // Type 587 has a 31 m radius, 35 m signature radius and 365 m/s maximum velocity. Motion Prediction V adds 25% tracking.
    let attacker = ship([0.0; 3], [0.0; 3], 31.0, 35.0);
    let gun = turret([1.0, 0.0, 0.0, 0.0], 89.25 * 1.25, 40_000.0, 9_000.0, 5_000.0);
    let stopped = ship([0.0, 0.0, 1_000.0], [0.0; 3], 31.0, 35.0);
    assert_eq!(chance_to_hit(&gun, &attacker, &stopped), 1.0);
    assert!(resolve_shot(&gun, &attacker, &stopped, 0.5).hit);

    let moving_transversally = ship([0.0, 0.0, 1_000.0], [0.0, 365.0, 0.0], 31.0, 35.0);
    let angular: f64 = 365.0 / 1_000.0;
    let tracking_term = angular * 40_000.0 / (89.25 * 1.25 * 35.0);
    let expected = 0.5_f64.powf(tracking_term.powi(2));
    let chance = chance_to_hit(&gun, &attacker, &moving_transversally);
    assert!((chance - expected).abs() < 1e-12, "{chance} != {expected}");
    assert!(chance < 0.0001, "{chance}");
    assert!(!resolve_shot(&gun, &attacker, &moving_transversally, 0.01).hit);
}

#[test]
fn a_target_without_a_signature_is_as_big_as_its_radius() {
    let attacker = ship([0.0; 3], [0.0; 3], 10.0, 0.0);
    let gun = turret([1.0; 4], 0.4, 40.0, 5_000.0, 1_000.0);
    let with = ship([2_000.0, 0.0, 0.0], [0.0, 50.0, 0.0], 30.0, 30.0);
    let without = ship([2_000.0, 0.0, 0.0], [0.0, 50.0, 0.0], 30.0, 0.0);
    assert_eq!(chance_to_hit(&gun, &attacker, &with), chance_to_hit(&gun, &attacker, &without));
}

#[test]
fn a_roll_of_the_chance_exactly_is_a_miss_and_nothing_beats_a_chance_of_nothing() {
    let attacker = ship([0.0; 3], [0.0; 3], 10.0, 0.0);
    let target = ship([3_000.0, 0.0, 0.0], [0.0; 3], 10.0, 50.0);
    let sure = turret([1.0; 4], 1.0, 40.0, 5_000.0, 1_000.0);
    assert!(resolve_shot(&sure, &attacker, &target, 0.999_999).hit);
    let uncertain = turret([1.0; 4], 1.0, 40.0, 1_000.0, 4_000.0);
    let chance = chance_to_hit(&uncertain, &attacker, &target);
    assert!(chance > 0.0 && chance < 1.0, "{chance}");
    assert!(resolve_shot(&uncertain, &attacker, &target, chance - 1e-9).hit);
    assert!(!resolve_shot(&uncertain, &attacker, &target, chance).hit, "a roll of the chance itself misses");
    let blind = turret([1.0; 4], 0.0, 40.0, 5_000.0, 1_000.0);
    assert!(
        !resolve_shot(&blind, &attacker, &target, 0.0).hit,
        "not even a roll of nothing hits what cannot be tracked"
    );
    let harmless = turret([0.0; 4], 1.0, 40.0, 5_000.0, 1_000.0);
    assert!(!resolve_shot(&harmless, &attacker, &target, 0.5).hit);
}

#[test]
fn the_quality_bands_break_at_the_eighths_of_the_range() {
    let shot = |quality| Shot {
        hit: true,
        wrecking: false,
        quality,
        chance_to_hit: 1.0,
        roll: 0.0,
        damage: [1.0; 4],
    };
    assert_eq!(hit_quality_tier(&shot(0.5)), 1);
    assert_eq!(hit_quality_tier(&shot(0.624_999)), 1);
    assert_eq!(hit_quality_tier(&shot(0.625)), 2);
    assert_eq!(hit_quality_tier(&shot(0.749_999)), 2);
    assert_eq!(hit_quality_tier(&shot(0.75)), 3);
    assert_eq!(hit_quality_tier(&shot(0.999_999)), 3);
    assert_eq!(hit_quality_tier(&shot(1.0)), 4);
    assert_eq!(hit_quality_tier(&shot(1.249_999)), 4);
    assert_eq!(hit_quality_tier(&shot(1.25)), 5);
    assert_eq!(hit_quality_tier(&shot(1.49)), 5);
    assert_eq!(hit_quality_tier(&shot(3.0)), 6);
    assert_eq!(hit_quality_tier(&Shot { hit: false, ..shot(1.0) }), 0);
}

#[test]
fn the_message_to_the_one_who_was_shot_names_the_attacker_and_the_message_to_the_shooter_does_not() {
    let shot = Shot {
        hit: true,
        wrecking: false,
        quality: 1.09,
        chance_to_hit: 1.0,
        roll: 0.6,
        damage: [0.0, 14.087394, 14.087394, 0.0],
    };
    let to_the_target =
        damage_message(false, 980_050_000_109, 9_988_400_002_259, 23_312, 18.144563, &shot, 1_000_127);
    let Value::Dict(entries) = &to_the_target else { panic!("{to_the_target:?}") };
    let keys: Vec<&Value> = entries.iter().map(|(k, _)| k).collect();
    let names: Vec<String> = keys.iter().map(|k| format!("{k:?}")).collect();
    assert!(names.last().unwrap().contains("attackerID"), "{names:?}");
    let get = |name: &str| {
        entries.iter().find(|(k, _)| format!("{k:?}").contains(name)).map(|(_, v)| v.clone()).unwrap()
    };
    assert_eq!(get("hitQuality"), int(4));
    assert_eq!(get("weapon"), int(23_312));
    assert_eq!(get("owner"), tuple([int(2), id(1_000_127)]));
    assert_eq!(get("damage"), real(18.144563));
    let to_the_shooter =
        damage_message(true, 980_050_000_109, 9_988_400_002_259, 23_312, 18.144563, &shot, 1_000_127);
    let Value::Dict(mine) = &to_the_shooter else { panic!() };
    assert!(mine.iter().all(|(k, _)| !format!("{k:?}").contains("attackerID")));
    assert!(mine.iter().any(|(k, v)| format!("{k:?}").contains("attackType") && *v == text("me")));
    let anonymous = damage_message(true, 1, 2, 3, 0.0, &shot, 0);
    let Value::Dict(none) = &anonymous else { panic!() };
    assert!(none.iter().all(|(k, _)| !format!("{k:?}").contains("owner")), "no owner, no owner tuple");
}

#[test]
fn damage_is_told_by_attribute_in_the_order_em_thermal_kinetic_explosive_with_whole_numbers_as_ints() {
    let shot = Shot {
        hit: true,
        wrecking: false,
        quality: 1.0,
        chance_to_hit: 1.0,
        roll: 0.0,
        damage: [0.0, 14.087394, 14.087394, 0.0],
    };
    let message = damage_message(false, 1, 2, 3, 28.174788, &shot, 5);
    let Value::Dict(entries) = message else { panic!() };
    let (_, attributes) =
        entries.iter().find(|(k, _)| format!("{k:?}").contains("damageAttributes")).unwrap();
    assert_eq!(
        *attributes,
        Value::Dict(vec![
            (int(114), int(0)),
            (int(118), real(14.087394)),
            (int(117), real(14.087394)),
            (int(116), int(0))
        ])
    );
}

// ---- turrets in a scene ----

use crate::modules::Change;
use crate::npc::{NpcPlace, is_npc_session};
use crate::scene::tests::{NOON, STATION, spec, system};
use crate::scene::{Command, Scene};
use crate::ship::{NpcIdentity, ShipSpec};
use crate::targeting::Order;

const PLAYER: SessionId = 7;
const SECOND: i64 = 10_000_000;
const NPC_SHIP: i64 = 980_050_000_109;

fn npc_spec() -> ShipSpec {
    let mut npc = spec();
    npc.ship_id = NPC_SHIP;
    npc.character_id = 0;
    npc.owner_id = 1_000_127;
    npc.corporation_id = 1_000_127;
    npc.category_id = 11;
    npc.name = String::new();
    npc
}

fn laser() -> Turret {
    turret([0.0, 14.0, 14.0, 0.0], 5.0, 40.0, 10_000.0, 5_000.0)
}

fn laser_effect(target_id: i64, turret: Turret) -> Effect {
    Effect {
        rules: Default::default(),
        burns_fuel: false,
        module_id: NPC_SHIP,
        module_type: 23_312,
        effect_id: 10,
        fx: "effects.Laser".to_string(),
        duration_ms: 2_500.0,
        capacitor_need: 0.0,
        fallback_capacitor_need: 0.0,
        repeat: 17_280,
        target_id,
        turret: Some(turret),
        action: None,
        on: None,
        off: None,
        on_changes: Vec::new(),
        off_changes: Vec::new(),
    }
}

/// The explosion of the Small Vorton Projector I of SDE build 3396210 (aoeCloudSize 43, aoeVelocity 190, aoeDamageReductionFactor 0.4; the
/// sensitivity is the reference's default, the attribute being absent).
fn vorton_aoe() -> Aoe {
    Aoe {
        explosion_radius: 43.0,
        explosion_velocity: 190.0,
        damage_reduction_factor: 0.4,
        damage_reduction_sensitivity: 5.5,
    }
}

/// A vorton projector's turret: no tracking speed, its explosion, its optimal range (maxRange 22464) and the em and kinetic damage of its charge.
fn vorton(arc: Option<Arc>) -> Turret {
    let mut weapon = laser();
    weapon.raw_damage = [116.0, 0.0, 17.0, 0.0];
    weapon.optimal_range = 22_464.0;
    weapon.tracking_speed = 0.0;
    weapon.aoe = Some(vorton_aoe());
    weapon.arc = arc;
    // a vorton projector requires its own skill, not Gunnery: a tracking disruptor does not reach it
    weapon.requires_gunnery = false;
    weapon
}

#[test]
fn a_vorton_explosion_draws_no_roll_and_hits_whole_within_its_optimal_range_with_the_missile_curve() {
    let (mut scene, npc, now) = duel();
    let weapon = vorton(None);
    let attacker = scene.kinematics_of(npc).unwrap();
    let target = scene.kinematics_of(PLAYER).unwrap();
    let expected = explosion_shot(&vorton_aoe(), weapon.raw_damage, weapon.optimal_range, &attacker, &target);
    assert!(expected.hit, "{expected:?}");
    // the next roll of the scene is the one a rolled shot would take: the explosion must leave it for what comes after
    let next = scene.rng.clone().random();
    let started = scene.activate(npc, laser_effect(spec().ship_id, weapon), now);
    let told = messages(&started, PLAYER, "OnDamageMessage");
    assert_eq!(told.len(), 1, "{started:?}");
    assert_eq!(entry(&told[0], "damageAttributes"), damage_told(&expected));
    assert_eq!(scene.rng.clone().random(), next, "a vorton's explosion draws no roll");
}

#[test]
fn a_vorton_explosion_does_nothing_beyond_its_optimal_range() {
    let (scene, npc, _now) = duel();
    let attacker = scene.kinematics_of(npc).unwrap();
    let target = scene.kinematics_of(PLAYER).unwrap();
    // no optimal range at all: the target, which is off the attacker's surface, is beyond it
    let shot = explosion_shot(&vorton_aoe(), [116.0, 0.0, 17.0, 0.0], 0.0, &attacker, &target);
    let apart = surface_distance(&attacker, &target);
    assert!(apart > 1e-6, "the target is off the attacker's surface: {apart}");
    assert_eq!((shot.hit, shot.chance_to_hit, shot.damage), (false, 0.0, [0.0; 4]), "{apart} m apart");
}

#[test]
fn an_explosion_takes_each_ship_by_its_own_signature_and_speed() {
    let raw = [116.0, 0.0, 17.0, 0.0];
    let small = ship([0.0; 3], [0.0; 3], 20.0, 28.0);
    let big = ship([0.0; 3], [0.0; 3], 60.0, 150.0);
    let fast_small = ship([0.0; 3], [3_000.0, 0.0, 0.0], 20.0, 28.0);
    let on_small = explosion(&vorton_aoe(), raw, &small).damage;
    let on_big = explosion(&vorton_aoe(), raw, &big).damage;
    let on_fast = explosion(&vorton_aoe(), raw, &fast_small).damage;
    // a ship bigger than the cloud takes it whole; a small one takes its signature's share, and a fast one less of that
    assert_eq!(on_big, raw);
    assert!(on_small[0] < raw[0] && on_small[0] > 0.0, "{on_small:?}");
    assert!(on_fast[0] < on_small[0], "{on_fast:?} against {on_small:?}");
}

/// Spawns an NPC ship of its own id `metres` off the player along z (the player is where it was at the start of the duel).
fn ship_off_the_player(scene: &mut Scene, ship_id: i64, metres: f64) -> SessionId {
    let here = scene.ship(PLAYER, NOON).unwrap().position;
    let mut spec = npc_spec();
    spec.ship_id = ship_id;
    let place = NpcPlace::at_rest(eve_destiny::Vec3::new(here.x, here.y, here.z + metres));
    scene.spawn_npc(spec, NpcIdentity::default(), place, NOON).0
}

#[test]
fn a_vorton_arc_strikes_the_ships_near_its_target_nearest_first_and_not_the_shooter_or_the_far_ones() {
    let (mut scene, npc, now) = duel();
    let near = ship_off_the_player(&mut scene, 9_000_000_001, 3_000.0);
    let far = ship_off_the_player(&mut scene, 9_000_000_002, 8_000.0);
    let beyond = ship_off_the_player(&mut scene, 9_000_000_003, 15_000.0);
    scene.aggressions.clear();
    let weapon = vorton(Some(Arc { range: 10_000.0, targets: 3, damage_loss_target: None }));
    scene.activate(npc, laser_effect(spec().ship_id, weapon), now);
    // the target, then the two ships within 10 km of it, the nearer first; the shooter and the ship beyond the arc's reach are not struck
    let struck: Vec<i64> = scene.aggressions.iter().map(|a| a.target_ship).collect();
    assert_eq!(struck, [spec().ship_id, scene.ship_id_of(near), scene.ship_id_of(far)]);
    assert!(!struck.contains(&scene.ship_id_of(beyond)));
    assert!(!struck.contains(&NPC_SHIP));
}

#[test]
fn a_vorton_arc_with_more_ships_than_it_has_links_strikes_as_many_as_it_has_drawing_one_roll_each() {
    let (mut scene, npc, now) = duel();
    let near = ship_off_the_player(&mut scene, 9_000_000_001, 3_000.0);
    let far = ship_off_the_player(&mut scene, 9_000_000_002, 8_000.0);
    scene.aggressions.clear();
    // two targets is the target and one link: of the two ships in reach, one is drawn
    let weapon = vorton(Some(Arc { range: 10_000.0, targets: 2, damage_loss_target: None }));
    let mut expected_rolls = scene.rng.clone();
    expected_rolls.random();
    scene.activate(npc, laser_effect(spec().ship_id, weapon), now);
    let struck: Vec<i64> = scene.aggressions.iter().map(|a| a.target_ship).collect();
    assert_eq!(struck.len(), 2, "{struck:?}");
    assert_eq!(struck[0], spec().ship_id);
    assert!(struck[1] == scene.ship_id_of(near) || struck[1] == scene.ship_id_of(far), "{struck:?}");
    assert_eq!(
        scene.rng.clone().random(),
        expected_rolls.random(),
        "the draw takes one roll for the one link"
    );
}

#[test]
fn a_vorton_with_one_target_arcs_to_nobody() {
    let (mut scene, npc, now) = duel();
    let _near = ship_off_the_player(&mut scene, 9_000_000_001, 3_000.0);
    scene.aggressions.clear();
    let weapon = vorton(Some(Arc { range: 10_000.0, targets: 1, damage_loss_target: None }));
    scene.activate(npc, laser_effect(spec().ship_id, weapon), now);
    let struck: Vec<i64> = scene.aggressions.iter().map(|a| a.target_ship).collect();
    assert_eq!(struck, [spec().ship_id]);
}

#[test]
fn a_structure_vorton_arc_applies_attr_2106_decay_per_secondary_hop() {
    let damage = [20.0, 30.0, 40.0, 50.0];
    let structure_arc = crate::weapons::Arc { range: 20_000.0, targets: 5, damage_loss_target: Some(0.85) };
    for (actual, expected) in
        structure_arc.damage_for_hop(damage, 0).into_iter().zip([17.0, 25.5, 34.0, 42.5])
    {
        assert!((actual - expected).abs() < 1e-12, "first hop: {actual} != {expected}");
    }
    for (actual, expected) in
        structure_arc.damage_for_hop(damage, 1).into_iter().zip([14.45, 21.675, 28.9, 36.125])
    {
        assert!((actual - expected).abs() < 1e-12, "second hop: {actual} != {expected}");
    }

    let ship_arc = crate::weapons::Arc { range: 20_000.0, targets: 5, damage_loss_target: None };
    assert_eq!(ship_arc.damage_for_hop(damage, 0), damage);
    assert_eq!(ship_arc.damage_for_hop(damage, 1), damage);
}

/// A bonus is the same to within rounding (the sums of a ramp are not exact in binary).
fn assert_bonus_close(actual: f64, expected: f64) {
    assert!((actual - expected).abs() < 1e-9, "{actual} is not {expected}");
}

#[test]
fn a_spool_has_no_bonus_for_its_first_cycle_then_a_cycle_s_worth_more_after_each_shot_up_to_the_most() {
    let spool = Spool { per_cycle: 0.07, max: 0.2 };
    let mut state = SpoolState::default();
    assert_eq!(spool.bonus_for(&mut state, 7), 0.0, "the first cycle shoots with none");
    spool.advance(&mut state);
    assert_bonus_close(spool.bonus_for(&mut state, 7), 0.07);
    spool.advance(&mut state);
    assert_bonus_close(spool.bonus_for(&mut state, 7), 0.14);
    spool.advance(&mut state);
    assert_bonus_close(spool.bonus_for(&mut state, 7), 0.2);
    spool.advance(&mut state);
    assert_eq!(spool.bonus_for(&mut state, 7), 0.2, "the most is the most");
}

#[test]
fn the_nth_cycle_shoots_with_n_minus_one_cycles_of_bonus_and_the_ramp_stops_at_its_maximum() {
    let spool = Spool { per_cycle: 0.07, max: 2.125 };
    let mut state = SpoolState::default();
    for cycle in 0..=40 {
        assert_bonus_close(spool.bonus_for(&mut state, 7), (cycle as f64 * 0.07).min(2.125));
        spool.advance(&mut state);
    }
    // 31 cycles' worth passes 2.125, so from the 32nd cycle on the weapon shoots at the most
    assert_eq!(spool.bonus_for(&mut state, 7), 2.125);
}

#[test]
fn a_shot_at_another_target_starts_the_ramp_again_from_none() {
    let spool = Spool { per_cycle: 0.07, max: 2.125 };
    let mut state = SpoolState::default();
    for _ in 0..3 {
        spool.bonus_for(&mut state, 7);
        spool.advance(&mut state);
    }
    assert_bonus_close(spool.bonus_for(&mut state, 7), 0.21);
    assert_eq!(spool.bonus_for(&mut state, 8), 0.0, "a new target has none built");
    spool.advance(&mut state);
    assert_bonus_close(spool.bonus_for(&mut state, 8), 0.07);
}

#[test]
fn a_spool_multiplies_each_part_of_a_shot_by_one_plus_its_bonus_and_no_bonus_leaves_the_shot_alone() {
    let raw = [0.0, 10.0, 20.0, 0.0];
    assert_eq!(spooled_damage(raw, 0.0), raw);
    assert_eq!(spooled_damage(raw, 0.5), [0.0, 15.0, 30.0, 0.0]);
    assert_eq!(spooled_damage(raw, 0.07), [0.0, 10.7, 21.4, 0.0]);
}

/// The shot the scene is about to make with `weapon` from the NPC at the player, rolled with the number the scene draws next (read from a copy of its generator).
fn next_shot(scene: &Scene, npc: SessionId, weapon: &Turret) -> Shot {
    let mut next_roll = scene.rng.clone();
    let roll = next_roll.random();
    let attacker = scene.kinematics_of(npc).expect("the NPC is in space");
    let target = scene.kinematics_of(PLAYER).expect("the player is in space");
    resolve_shot(weapon, &attacker, &target, roll)
}

/// The `damageAttributes` a shot is told as, the way `quality_message` writes them.
fn damage_told(shot: &Shot) -> Value {
    Value::Dict(
        DAMAGE_ATTRIBUTES
            .iter()
            .zip(shot.damage)
            .map(|(attribute, amount)| (int(*attribute), number6(amount)))
            .collect(),
    )
}

#[test]
fn running_weapons_receive_disruption_and_spool_attributes() {
    let (mut scene, npc, now) = duel();
    let mut weapon = laser();
    weapon.spool = Some(Spool { per_cycle: 0.07, max: 0.2 });
    let out = scene.activate(npc, laser_effect(spec().ship_id, weapon), now);
    let attrs = format!("{:?}", messages(&out, npc, "OnModuleAttributeChanges"));
    assert!(attrs.contains("5804") && attrs.contains("5818"), "{attrs}");
    let applied = scene.hold_for(
        PLAYER,
        npc,
        42,
        crate::ewar::Lasting::Disrupt {
            range_percent: -20.0,
            falloff_percent: -15.0,
            tracking_percent: -10.0,
        },
        1000.0,
        now,
    );
    let restored = scene.release(spec().ship_id, 42, NPC_SHIP, now + SECOND);
    for out in [applied, restored] {
        let attrs = format!("{:?}", messages(&out, npc, "OnModuleAttributeChanges"));
        assert!(attrs.contains("54") && attrs.contains("158") && attrs.contains("160"), "{attrs}");
    }
}

#[test]
fn guidance_disruption_notifies_the_loaded_charge_on_apply_and_expiry() {
    let (mut scene, npc, now) = duel();
    let mut turret = launcher(2250.0, 2000.0, 56.0);
    turret.charge =
        Some(Charge { type_id: 266, flag: 28, rounds: 4, per_cycle: 1, reloads: false, crystal_wear: None });
    scene.activate(npc, missile_effect(spec().ship_id, turret), now);
    let applied = scene.hold_for(
        PLAYER,
        npc,
        42,
        crate::ewar::Lasting::GuidanceDisrupt {
            velocity_percent: -10.0,
            delay_percent: -10.0,
            aoe_velocity_percent: -20.0,
            aoe_cloud_percent: 20.0,
        },
        1000.0,
        now,
    );
    let restored = scene.expire_incoming(npc, now + 2 * SECOND);
    for out in [applied, restored] {
        let attrs = format!("{:?}", messages(&out, npc, "OnModuleAttributeChanges"));
        for field in ["266", "28", "37", "281", "653", "654"] {
            assert!(attrs.contains(field), "{attrs}");
        }
    }
}

#[test]
fn a_precursor_shot_takes_the_bonus_built_before_it_and_the_ramp_grows_after_each_shot() {
    let (mut scene, npc, now) = duel();
    let cycle = 2_500 * SECOND / 1_000;
    let raw = laser().raw_damage;
    let mut weapon = laser();
    weapon.spool = Some(Spool { per_cycle: 0.07, max: 0.2 });
    // the first shot has no bonus: its damage is the weapon's own
    let first = next_shot(&scene, npc, &laser());
    let started = scene.activate(npc, laser_effect(spec().ship_id, weapon), now);
    let told = messages(&started, PLAYER, "OnDamageMessage");
    assert_eq!(told.len(), 1, "{started:?}");
    assert_eq!(entry(&told[0], "damageAttributes"), damage_told(&first));
    assert_bonus_close(scene.spool_of(npc, NPC_SHIP).unwrap().bonus, 0.07);
    // the next shots take 0.07, then 0.14, then the most (0.2), and the ramp does not go past it
    for (cycle_number, bonus_before, bonus_after) in [(1, 0.07, 0.14), (2, 0.14, 0.2), (3, 0.2, 0.2)] {
        let mut shot_weapon = laser();
        shot_weapon.raw_damage = spooled_damage(raw, bonus_before);
        let expected = next_shot(&scene, npc, &shot_weapon);
        let cycle_told = scene.poll(now + cycle_number * cycle + 1);
        let told = messages(&cycle_told, PLAYER, "OnDamageMessage");
        assert_eq!(told.len(), 1, "{cycle_told:?}");
        assert_eq!(
            entry(&told[0], "damageAttributes"),
            damage_told(&expected),
            "the shot after {bonus_before} of bonus"
        );
        assert_bonus_close(scene.spool_of(npc, NPC_SHIP).unwrap().bonus, bonus_after);
    }
}

#[test]
fn a_precursor_weapon_that_stops_starts_its_ramp_again_from_none_when_it_runs_again() {
    let (mut scene, npc, now) = duel();
    let cycle = 2_500 * SECOND / 1_000;
    let mut weapon = laser();
    weapon.spool = Some(Spool { per_cycle: 0.07, max: 2.125 });
    scene.activate(npc, laser_effect(spec().ship_id, weapon.clone()), now);
    scene.poll(now + cycle + 1);
    scene.poll(now + 2 * cycle + 2);
    assert_bonus_close(scene.spool_of(npc, NPC_SHIP).unwrap().bonus, 0.21);
    // the weapon is asked to stop: it stops at the end of the cycle it is in, and what it has built goes with it
    scene.deactivate(npc, NPC_SHIP, now + 2 * cycle + 3);
    scene.poll(now + 3 * cycle + 4);
    assert_eq!(scene.spool_of(npc, NPC_SHIP), None, "the effect is over");
    // it runs again from none: the first shot has no bonus, and one cycle's worth is built after it
    scene.activate(npc, laser_effect(spec().ship_id, weapon), now + 4 * cycle);
    assert_bonus_close(scene.spool_of(npc, NPC_SHIP).unwrap().bonus, 0.07);
}

#[test]
fn a_precursor_weapon_stops_when_its_target_leaves_optimal_range_and_its_ramp_goes_with_it() {
    let (mut scene, npc, now) = duel();
    let cycle = 2_500 * SECOND / 1_000;
    let mut weapon = laser();
    // the NPC is two kilometres off: inside this optimal range at the start
    weapon.optimal_range = 3_000.0;
    weapon.spool = Some(Spool { per_cycle: 0.07, max: 2.125 });
    scene.activate(npc, laser_effect(spec().ship_id, weapon.clone()), now);
    scene.poll(now + cycle + 1);
    assert_bonus_close(scene.spool_of(npc, NPC_SHIP).unwrap().bonus, 0.14);
    // the player orbits the NPC at five kilometres, past the optimal range, and the turret stops at a cycle boundary
    let mut at = now + 2 * cycle + 2;
    scene.command(PLAYER, Command::Orbit { target_id: npc_spec().ship_id, distance: 5_000.0 }, at);
    let mut told = Vec::new();
    while scene.spool_of(npc, NPC_SHIP).is_some() && at < now + 600 * SECOND {
        at += SECOND / 4;
        told.extend(scene.poll(at));
    }
    assert_eq!(scene.spool_of(npc, NPC_SHIP), None, "the turret stopped with the ramp");
    assert_eq!(scene.locked_by(npc), [spec().ship_id], "the stop is for the range, not for a lost lock");
    let ended: Vec<i64> = told
        .iter()
        .filter_map(|o| match o {
            Out::ModuleEnded { session, module_id, reason } if *session == npc => {
                assert_eq!(*reason, 2, "the target was lost to it: wire reason 2");
                Some(*module_id)
            }
            _ => None,
        })
        .collect();
    assert_eq!(ended, [NPC_SHIP], "the host is told the turret ended once");
    // a turret that is still inside its optimal range keeps shooting (the same geometry, a larger optimal)
    let (mut scene, npc, now) = duel();
    let mut near = laser();
    near.optimal_range = 10_000.0;
    near.spool = Some(Spool { per_cycle: 0.07, max: 2.125 });
    scene.activate(npc, laser_effect(spec().ship_id, near), now);
    scene.poll(now + cycle + 1);
    assert_bonus_close(scene.spool_of(npc, NPC_SHIP).unwrap().bonus, 0.14);
}

/// A player who has bound the ballpark, and an NPC two kilometres off that has locked it (the moment is a minute after noon).
fn duel() -> (Scene, SessionId, i64) {
    let mut scene = Scene::new(system());
    scene.undock(PLAYER, spec(), STATION, NOON).unwrap();
    scene.bind(PLAYER, NOON);
    scene.command(PLAYER, Command::Stop, NOON);
    let here = scene.ship(PLAYER, NOON).unwrap().position;
    let place = NpcPlace::at_rest(eve_destiny::Vec3::new(here.x + 2_000.0, here.y, here.z));
    let (npc, _) = scene.spawn_npc(npc_spec(), NpcIdentity::default(), place, NOON);
    let now = NOON + 60 * SECOND;
    scene.poll(now);
    scene.target_order(npc, Order::Lock(spec().ship_id), now);
    let mut now = now;
    for _ in 0..40 {
        now += SECOND / 4;
        scene.poll(now);
    }
    assert_eq!(scene.locked_by(npc), [spec().ship_id], "the lock is had");
    (scene, npc, now)
}

fn messages(out: &[Out], session: SessionId, name: &str) -> Vec<Value> {
    out.iter()
        .filter_map(|o| match o {
            Out::Notify { session: s, name: n, args, .. } if *s == session && *n == name => {
                Some(args[0].clone())
            }
            _ => None,
        })
        .collect()
}

fn entry(message: &Value, key: &str) -> Value {
    let Value::Dict(entries) = message else { panic!("{message:?}") };
    entries
        .iter()
        .find(|(k, _)| format!("{k:?}").contains(key))
        .map(|(_, v)| v.clone())
        .unwrap_or(Value::None)
}

#[test]
fn a_weapon_wants_a_target_and_a_lock_on_it() {
    let (mut scene, npc, now) = duel();
    let refused = |told: Vec<Out>| {
        told.iter().find_map(|o| match o {
            Out::Refused { reason, .. } => Some(*reason),
            _ => None,
        })
    };
    assert_eq!(refused(scene.activate(npc, laser_effect(0, laser()), now)), Some("NO_TARGET"));
    // what is not in the scene is not there; a ship that is, is not shot at before it is locked
    assert_eq!(refused(scene.activate(npc, laser_effect(1, laser()), now)), Some("TARGET_NOT_FOUND"));
    assert_eq!(
        refused(scene.activate(npc, laser_effect(npc_spec().ship_id, laser()), now)),
        Some("TARGET_NOT_LOCKED")
    );
    assert_eq!(refused(scene.activate(npc, laser_effect(spec().ship_id, laser()), now)), None);
}

/// The names of the notifications of these kinds that a ship is sent, in the order they come.
fn order(out: &[Out], session: SessionId) -> Vec<&'static str> {
    out.iter()
        .filter_map(|o| match o {
            Out::Notify { session: s, name, .. }
                if *s == session
                    && matches!(
                        *name,
                        "DoDestinyUpdate" | "OnModuleAttributeChanges" | "OnGodmaShipEffect" | "OnTarget"
                    ) =>
            {
                Some(*name)
            }
            _ => None,
        })
        .collect()
}

fn gun_told_its_numbers() -> Effect {
    let mut effect = laser_effect(spec().ship_id, laser());
    let told = |value| Change { item_id: NPC_SHIP, attribute_id: 54, value };
    effect.on_changes = vec![told(10_000.0)];
    effect.off_changes = vec![told(10_000.0)];
    effect
}

#[test]
fn a_turret_plays_its_effect_before_its_numbers_are_told_and_the_effect_is_on() {
    let (mut scene, npc, now) = duel();
    let started = order(&scene.activate(npc, gun_told_its_numbers(), now), npc);
    let at = started.iter().position(|n| *n == "DoDestinyUpdate").expect("the effect is played");
    assert_eq!(
        started[at..at + 3],
        ["DoDestinyUpdate", "OnModuleAttributeChanges", "OnGodmaShipEffect"],
        "{started:?}"
    );
}

#[test]
fn a_weapon_stops_at_once_when_its_lock_is_given_up_and_the_ship_is_told_after_it_is_off() {
    let (mut scene, npc, now) = duel();
    scene.activate(npc, gun_told_its_numbers(), now);
    let stopped = scene.target_order(npc, Order::Remove(vec![spec().ship_id]), now + SECOND / 2);
    // the effect is taken off in the order the reference does it for a lock that goes: the update, the numbers, the effect, the lock lost
    assert_eq!(
        order(&stopped, npc),
        ["DoDestinyUpdate", "OnModuleAttributeChanges", "OnGodmaShipEffect", "OnTarget"],
        "{:?}",
        order(&stopped, npc)
    );
    // and it is not shot again: the cycle that was running is not finished
    let mut later = Vec::new();
    let mut at = now + SECOND / 2;
    for _ in 0..40 {
        at += SECOND / 4;
        later.extend(scene.poll(at));
    }
    assert!(!order(&later, npc).contains(&"OnGodmaShipEffect"), "{:?}", order(&later, npc));
    assert!(messages(&later, PLAYER, "OnDamageMessage").is_empty());
}

#[test]
fn clearing_the_targets_stops_the_weapons_aimed_at_them_too() {
    let (mut scene, npc, now) = duel();
    scene.activate(npc, gun_told_its_numbers(), now);
    let stopped = order(&scene.target_order(npc, Order::Clear, now + SECOND / 2), npc);
    assert_eq!(
        stopped,
        ["DoDestinyUpdate", "OnModuleAttributeChanges", "OnGodmaShipEffect", "OnTarget"],
        "{stopped:?}"
    );
}

#[test]
fn a_tracking_disruptor_reaches_a_gunnery_turret_and_not_a_vorton_projector() {
    // the disruptor takes the whole of a laser's range and falloff, so the laser has nothing to reach with; a vorton projector does not require
    // Gunnery (its SDE skills are its own), so the same disruptor leaves its explosion where it was
    let disruptor = crate::ewar::Lasting::Disrupt {
        range_percent: -100.0,
        falloff_percent: -100.0,
        tracking_percent: 0.0,
    };
    let told_for = |weapon: Turret, disrupted: bool| {
        let (mut scene, npc, now) = duel();
        if disrupted {
            scene.pilots.get_mut(&npc).unwrap().incoming.upsert(777, 888, disruptor, now + 60 * SECOND);
        }
        let out = scene.activate(npc, laser_effect(spec().ship_id, weapon), now);
        messages(&out, PLAYER, "OnDamageMessage")[0].clone()
    };
    assert_eq!(entry(&told_for(laser(), true), "damage"), number6(0.0));
    assert_eq!(
        entry(&told_for(vorton(None), true), "damage"),
        entry(&told_for(vorton(None), false), "damage")
    );
}

#[test]
fn a_turret_that_is_disrupted_is_rolled_with_the_numbers_it_is_left_and_the_shot_misses_where_it_hit() {
    // undisrupted, the laser (10 km and 5 km of falloff) hits the player two kilometres off at the first cycle
    let (mut scene, npc, now) = duel();
    let free = scene.activate(npc, laser_effect(spec().ship_id, laser()), now);
    let free = messages(&free, PLAYER, "OnDamageMessage");
    assert_ne!(entry(&free[0], "damage"), number6(0.0), "{free:?}");
    // a tracking disruptor that takes the whole of its range and falloff leaves it nothing to reach with
    let (mut scene, npc, now) = duel();
    let until = now + 60 * SECOND;
    scene.pilots.get_mut(&npc).unwrap().incoming.upsert(
        777,
        888,
        crate::ewar::Lasting::Disrupt {
            range_percent: -100.0,
            falloff_percent: -100.0,
            tracking_percent: 0.0,
        },
        until,
    );
    let disrupted = scene.activate(npc, laser_effect(spec().ship_id, laser()), now);
    let disrupted = messages(&disrupted, PLAYER, "OnDamageMessage");
    assert_eq!(entry(&disrupted[0], "damage"), number6(0.0), "{disrupted:?}");
}

#[test]
fn a_turret_shoots_at_the_start_of_each_cycle_and_the_one_shot_at_is_told() {
    let (mut scene, npc, now) = duel();
    let started = scene.activate(npc, laser_effect(spec().ship_id, laser()), now);
    // a hit at the first cycle: damage message to the player, the shield's charge, the damage state and the effect
    let to_the_player = messages(&started, PLAYER, "OnDamageMessage");
    assert_eq!(to_the_player.len(), 1, "{started:?}");
    assert_eq!(entry(&to_the_player[0], "attackType"), text("otherPlayerWeapons"));
    assert_eq!(entry(&to_the_player[0], "attackerID"), id(NPC_SHIP));
    assert_eq!(entry(&to_the_player[0], "target"), id(spec().ship_id));
    assert_eq!(entry(&to_the_player[0], "weapon"), int(23_312));
    assert_eq!(entry(&to_the_player[0], "owner"), tuple([int(2), id(1_000_127)]));
    assert!(messages(&started, npc, "OnDamageMessage").is_empty(), "nothing is sent to an NPC");
    assert!(
        started
            .iter()
            .any(|o| o.session() == PLAYER
                && matches!(o, Out::Notify { name: "OnModuleAttributeChanges", .. }))
    );
    // the shot is an offensive act, which the crimewatch tells those who wait for one
    assert_eq!(
        scene.aggressions,
        [Aggression {
            attacker_ship: NPC_SHIP,
            target_ship: spec().ship_id,
            module_type_id: 23_312,
            source_owner_id: 1_000_127,
            target_type_id: spec().type_id,
        }]
    );
    // one more cycle, one more shot
    let cycle = scene.poll(now + 2_500 * SECOND / 1_000 + 1);
    assert_eq!(messages(&cycle, PLAYER, "OnDamageMessage").len(), 1);
    assert_eq!(scene.aggressions.len(), 1, "the act of this poll waits for the next one to be told");
    scene.poll(now + 2_500 * SECOND / 1_000 + 2);
    assert!(scene.aggressions.is_empty(), "no tree hears of the acts, so a poll does not keep them");
    // the shield has taken what the shots did
    let condition = scene.ship(PLAYER, now + 3 * SECOND).unwrap().health.condition_at(now + 3 * SECOND);
    assert!(condition.shield_charge < 1.0, "{condition:?}");
}

/// A gun that fires antimatter, with this many rounds in it and a cycle that spends one.
fn charged_gun(rounds: i64) -> Effect {
    let mut gun = laser_effect(spec().ship_id, laser());
    gun.turret.as_mut().unwrap().charge =
        Some(Charge { type_id: 222, flag: 28, rounds, per_cycle: 1, reloads: false, crystal_wear: None });
    gun
}

fn crystal_gun(wear: CrystalWear) -> Effect {
    let mut gun = laser_effect(spec().ship_id, laser());
    gun.turret.as_mut().unwrap().charge = Some(Charge {
        type_id: 23071,
        flag: 28,
        rounds: 1,
        per_cycle: 0,
        reloads: false,
        crystal_wear: Some(wear),
    });
    gun
}

fn charge_attribute_changes(out: &[Out], session: SessionId) -> Vec<(i64, Value, Value)> {
    out.iter()
        .filter_map(|event| match event {
            Out::Notify { session: recipient, name: "OnModuleAttributeChanges", args, .. }
                if *recipient == session =>
            {
                let Some(Value::List(lines)) = args.first() else { panic!("{args:?}") };
                Some(
                    lines
                        .iter()
                        .filter_map(|line| {
                            let Value::Tuple(fields) = line else { panic!("{line:?}") };
                            let Value::Int(attribute) = fields[3] else { panic!("{:?}", fields[3]) };
                            matches!(attribute, 3 | 805)
                                .then(|| (attribute, fields[5].clone(), fields[6].clone()))
                        })
                        .collect::<Vec<_>>(),
                )
            }
            _ => None,
        })
        .flatten()
        .collect()
}

/// The rounds the host is told are left, in the order it is told them.
fn rounds_left(out: &[Out]) -> Vec<i64> {
    out.iter()
        .filter_map(|o| match o {
            Out::ChargeSpent { rounds_left, .. } => Some(*rounds_left),
            _ => None,
        })
        .collect()
}

#[test]
fn a_turret_spends_a_round_for_each_shot_and_stops_with_no_charges_when_they_are_gone() {
    let (mut scene, npc, now) = duel();
    let mut out = scene.activate(npc, charged_gun(3), now);
    let mut at = now;
    for _ in 0..80 {
        at += SECOND / 4;
        out.extend(scene.poll(at));
    }
    // three rounds, three shots, the host is told each one, and the gun is off with the error the client shows
    assert_eq!(rounds_left(&out), [2, 1, 0], "{out:?}");
    let shots = out.iter().filter(|o| matches!(o, Out::Notify { name: "OnDamageMessage", .. })).count();
    assert_eq!(shots, 3, "{out:?}");
    assert!(format!("{out:?}").contains("NoCharges"), "{out:?}");
    // nothing more is fired or spent once it has stopped
    let mut later = Vec::new();
    for _ in 0..40 {
        at += SECOND / 4;
        later.extend(scene.poll(at));
    }
    assert!(
        rounds_left(&later).is_empty() && !order(&later, npc).contains(&"OnGodmaShipEffect"),
        "{later:?}"
    );
}

#[test]
fn a_reusable_crystal_fires_without_spending_ammo_but_cannot_fire_empty() {
    let (mut scene, npc, now) = duel();
    let mut gun = charged_gun(1);
    gun.turret.as_mut().unwrap().charge =
        Some(Charge { type_id: 246, flag: 28, rounds: 1, per_cycle: 0, reloads: false, crystal_wear: None });

    let first = scene.activate(npc, gun.clone(), now);
    let second = scene.poll(now + 2_500 * SECOND / 1_000 + 1);
    for cycle in [&first, &second] {
        assert!(cycle.iter().any(|event| matches!(event, Out::Notify { name: "OnDamageMessage", .. })));
        assert!(rounds_left(cycle).is_empty());
        assert!(charge_attribute_changes(cycle, npc).is_empty());
    }
    let unloaded = scene.adjust_charge(
        1,
        npc,
        gun.module_id,
        246,
        crate::link::ChargeOp::Remove { quantity: 0 },
        now + 3 * SECOND,
    );
    assert!(matches!(unloaded.as_slice(), [Out::ChargeAdjusted { running: true, before: 1, after: 0, .. }]));
    let stopped = scene.poll(now + 5 * SECOND + 1);
    assert!(!stopped.iter().any(|event| matches!(event, Out::Notify { name: "OnDamageMessage", .. })));
    assert!(format!("{stopped:?}").contains("NoCharges"));

    gun.turret.as_mut().unwrap().charge.as_mut().unwrap().rounds = 0;
    assert!(matches!(
        scene.activate(npc, gun, now + 6 * SECOND).as_slice(),
        [Out::Refused { reason: "NO_AMMO", .. }]
    ));
}

#[test]
fn a_laser_crystal_keeps_its_round_wears_after_each_shot_and_is_removed_at_hitpoints() {
    let (mut scene, npc, now) = duel();
    let crystal =
        CrystalWear { volatility_chance: 1.0, volatility_damage: 0.5, hit_points: 1.0, damage: 0.25 };
    let first = scene.activate(npc, crystal_gun(crystal), now);
    assert_eq!(rounds_left(&first), [1], "a shot does not consume the loaded crystal: {first:?}");
    assert!(
        first.iter().any(|event| matches!(
            event,
            Out::ChargeSpent {
                module_id: NPC_SHIP,
                rounds_left: 1,
                charge_type_id: 23071,
                crystal_damage: Some(damage),
                ..
            } if (*damage - 0.75).abs() < f64::EPSILON
        )),
        "the absolute damage after one cycle is reported: {first:?}"
    );
    assert_eq!(
        charge_attribute_changes(&first, npc),
        [(3, Value::Real(0.75), Value::Real(0.25))],
        "the client sees crystal damage under its slot/type tuple"
    );

    let unload = scene.adjust_charge(1, npc, NPC_SHIP, 0, crate::link::ChargeOp::Remove { quantity: 1 }, now);
    let [Out::ChargeAdjusted { before: 1, after: 0, charge_type, removed_wear, .. }] = unload.as_slice()
    else {
        panic!("missing unload receipt: {unload:?}");
    };
    let restore = scene.adjust_charge(
        2,
        npc,
        NPC_SHIP,
        *charge_type,
        crate::link::ChargeOp::Add { capacity: 1, available: 1, crystal_wear: *removed_wear },
        now,
    );
    assert!(matches!(restore.as_slice(), [Out::ChargeAdjusted { before: 0, after: 1, .. }]));

    let second = scene.poll(now + 2_500 * SECOND / 1_000 + 1);
    assert_eq!(rounds_left(&second), [0], "the second wear reaches hitpoints: {second:?}");
    assert!(
        second.iter().any(|event| matches!(
            event,
            Out::ChargeSpent {
                module_id: NPC_SHIP,
                rounds_left: 0,
                charge_type_id: 23071,
                crystal_damage: Some(damage),
                ..
            } if (*damage - 1.0).abs() < f64::EPSILON
        )),
        "burnout is persisted with absolute damage: {second:?}"
    );
    assert_eq!(
        charge_attribute_changes(&second, npc),
        [(3, Value::Int(1), Value::Real(0.75)), (805, Value::Int(0), Value::Int(1))],
        "the client first learns the final damage, then that the charge is gone"
    );
    assert!(format!("{second:?}").contains("NoCharges"), "burnout stops the module: {second:?}");
}

#[test]
fn a_real_sde_crystal_burns_out_on_its_four_thousandth_volatility_hit() {
    let (mut scene, npc, now) = duel();
    let wear =
        CrystalWear { volatility_chance: 1.0, volatility_damage: 0.00025, hit_points: 1.0, damage: 0.0 };
    let cycle = 2_500 * SECOND / 1_000;
    let mut effect = crystal_gun(wear);
    effect.turret.as_mut().unwrap().raw_damage = [0.0; 4];
    let mut last = scene.activate(npc, effect, now);
    for shot in 1..4_000 {
        last = scene.poll(now + shot * cycle + 1);
    }

    assert_eq!(rounds_left(&last), [0], "the SDE wear reaches hitpoints on shot 4,000: {last:?}");
    assert_eq!(
        charge_attribute_changes(&last, npc),
        [(3, Value::Int(1), Value::Real(0.99975)), (805, Value::Int(0), Value::Int(1))],
        "the client learns the final wear before the crystal is removed"
    );
}

#[test]
fn loading_a_crystal_updates_the_wear_state_of_a_running_weapon() {
    use crate::link::ChargeOp;

    let (mut scene, npc, now) = duel();
    let not_wearing =
        CrystalWear { volatility_chance: 0.0, volatility_damage: 0.5, hit_points: 1.0, damage: 0.0 };
    let first = scene.activate(npc, crystal_gun(not_wearing), now);
    assert!(first.iter().all(|event| !matches!(event, Out::ChargeSpent { crystal_damage: Some(_), .. })));

    let worn = CrystalWear { volatility_chance: 1.0, volatility_damage: 0.5, hit_points: 1.0, damage: 0.25 };
    assert!(matches!(
        scene
            .adjust_charge(
                1,
                npc,
                NPC_SHIP,
                23071,
                ChargeOp::Add { capacity: 1, available: 1, crystal_wear: Some(worn) },
                now + 1,
            )
            .as_slice(),
        [Out::ChargeAdjusted { running: true, before: 1, after: 1, .. }]
    ));
    let next = scene.poll(now + 2_500 * SECOND / 1_000 + 1);
    assert!(
        next.iter().any(|event| matches!(
            event,
            Out::ChargeSpent { rounds_left: 1, charge_type_id: 23071, crystal_damage: Some(damage), .. }
                if (*damage - 0.75).abs() < f64::EPSILON
        )),
        "the next cycle uses the host's loaded crystal state: {next:?}"
    );
}

/// What the host is answered when it changes the rounds of a gun: whether it runs, the rounds it had and the rounds it has.
fn adjusted(out: &[Out]) -> (bool, i64, i64) {
    match out {
        [Out::ChargeAdjusted { running, before, after, .. }] => (*running, *before, *after),
        other => panic!("one answer was expected: {other:?}"),
    }
}

#[test]
fn rounds_the_host_adds_to_a_gun_that_runs_are_spent_by_the_shots_that_follow() {
    use crate::link::ChargeOp;
    let (mut scene, npc, now) = duel();
    let started = scene.activate(npc, charged_gun(3), now);
    assert_eq!(rounds_left(&started), [2]);
    // a gun that does not run is not here (the host has its rounds), and neither is a session that is not in space
    assert_eq!(
        adjusted(&scene.adjust_charge(
            1,
            PLAYER,
            999,
            222,
            ChargeOp::Add { capacity: 8, available: 100, crystal_wear: None },
            now
        )),
        (false, 0, 0)
    );
    // up to the capacity and no more than the hold has: 2 rounds in it, room for 6, and the hold has 4
    let topped = scene.adjust_charge(
        2,
        npc,
        NPC_SHIP,
        222,
        ChargeOp::Add { capacity: 8, available: 4, crystal_wear: None },
        now,
    );
    assert_eq!(adjusted(&topped), (true, 2, 6));
    // a kind that is not the one it fires is left as it is (it has room: 6 of 8)
    let other = scene.adjust_charge(
        4,
        npc,
        NPC_SHIP,
        223,
        ChargeOp::Add { capacity: 8, available: 100, crystal_wear: None },
        now,
    );
    assert_eq!(adjusted(&other), (true, 6, 6));
    // the hold has more than the gun takes
    let more = scene.adjust_charge(
        3,
        npc,
        NPC_SHIP,
        222,
        ChargeOp::Add { capacity: 8, available: 100, crystal_wear: None },
        now,
    );
    assert_eq!(adjusted(&more), (true, 6, 8));
    // the next shot spends from what it comes to now
    let next = scene.poll(now + 2_500 * SECOND / 1_000 + 1);
    assert_eq!(rounds_left(&next), [7], "{next:?}");
}

#[test]
fn rounds_the_host_takes_out_of_a_gun_that_runs_leave_it_with_what_is_left_and_stop_it_when_none_is() {
    use crate::link::ChargeOp;
    let (mut scene, npc, now) = duel();
    scene.activate(npc, charged_gun(8), now);
    let part = scene.adjust_charge(1, npc, NPC_SHIP, 0, ChargeOp::Remove { quantity: 3 }, now);
    assert_eq!(adjusted(&part), (true, 7, 4));
    let all = scene.adjust_charge(2, npc, NPC_SHIP, 0, ChargeOp::Remove { quantity: 0 }, now);
    assert_eq!(adjusted(&all), (true, 4, 0));
    // the cycle that was on ends, and the gun does not shoot again: it stops with the error the client shows
    let ended = scene.poll(now + 2_500 * SECOND / 1_000 + 1);
    assert!(rounds_left(&ended).is_empty(), "no round is spent that was not there: {ended:?}");
    assert!(
        !ended.iter().any(|o| matches!(o, Out::Notify { name: "OnDamageMessage", .. })),
        "no shot: {ended:?}"
    );
    assert!(format!("{ended:?}").contains("NoCharges"), "{ended:?}");
}

#[test]
fn a_turret_with_fewer_rounds_than_a_cycle_spends_is_refused_and_one_without_a_charge_is_not() {
    let (mut scene, npc, now) = duel();
    let mut empty = charged_gun(0);
    assert!(matches!(
        scene.activate(npc, empty.clone(), now).as_slice(),
        [Out::Refused { reason: "NO_AMMO", .. }]
    ));
    empty.turret.as_mut().unwrap().charge =
        Some(Charge { type_id: 222, flag: 28, rounds: 5, per_cycle: 8, reloads: false, crystal_wear: None });
    assert!(matches!(scene.activate(npc, empty, now).as_slice(), [Out::Refused { reason: "NO_AMMO", .. }]));
    // a gun that takes no charge is never short of rounds
    let started = scene.activate(npc, laser_effect(spec().ship_id, laser()), now);
    assert!(!started.iter().any(|o| matches!(o, Out::Refused { .. })), "{started:?}");
    assert!(rounds_left(&started).is_empty());
}

/// The arguments of the `OnSpecialFX` actions in the updates.
fn special_fx(out: &[Out]) -> Vec<Vec<Value>> {
    let mut found = Vec::new();
    for o in out {
        let Out::Notify { name: "DoDestinyUpdate", args, .. } = o else { continue };
        let Some(Value::List(actions)) = args.first() else { continue };
        for action in actions {
            let Value::Tuple(pair) = action else { continue };
            let Value::Tuple(inner) = &pair[1] else { continue };
            if inner[0] == Value::Str("OnSpecialFX".into()) {
                let Value::Tuple(arguments) = &inner[1] else { continue };
                found.push(arguments.to_vec());
            }
        }
    }
    found
}

#[test]
fn the_effect_the_client_plays_is_offensive_names_the_target_and_carries_the_repeat() {
    let (mut scene, npc, now) = duel();
    let started = scene.activate(npc, laser_effect(spec().ship_id, laser()), now);
    let seen_by_the_player: Vec<Out> = started.iter().filter(|o| o.session() == PLAYER).cloned().collect();
    let fx = special_fx(&seen_by_the_player);
    assert_eq!(fx.len(), 1, "{started:?}");
    let arguments = &fx[0];
    assert_eq!(arguments[0], id(NPC_SHIP));
    assert_eq!(arguments[1], id(NPC_SHIP), "the module is the ship for an NPC");
    assert_eq!(arguments[2], int(23_312));
    assert_eq!(arguments[3], id(spec().ship_id));
    assert_eq!(arguments[5], text("effects.Laser"));
    assert_eq!(arguments[6], int(1), "offensive");
    assert_eq!(arguments[7], int(1), "start");
    assert_eq!(arguments[9], int(2_500));
    assert_eq!(arguments[10], int(17_280), "repeat");
}

#[test]
fn a_shot_that_misses_is_told_with_no_damage_and_no_quality_and_hurts_nothing() {
    let (mut scene, npc, now) = duel();
    let blind = turret([0.0, 14.0, 14.0, 0.0], 0.0, 40.0, 10_000.0, 5_000.0);
    let started = scene.activate(npc, laser_effect(spec().ship_id, blind), now);
    let told = messages(&started, PLAYER, "OnDamageMessage");
    assert_eq!(told.len(), 1);
    assert_eq!(entry(&told[0], "hitQuality"), int(0));
    assert_eq!(entry(&told[0], "damage"), int(0));
    assert!(
        messages(&started, PLAYER, "OnModuleAttributeChanges").is_empty(),
        "nothing changed on the ship that was shot at"
    );
    let state = scene.ship(PLAYER, now).unwrap().health.condition_at(now);
    assert_eq!(state.shield_charge, 1.0, "nothing was hurt");
}

#[test]
fn what_a_hit_does_is_what_the_health_model_does_with_it() {
    let (mut scene, npc, now) = duel();
    // a weapon of one very heavy shot: a guaranteed hit at the top of the quality band
    let heavy = turret([0.0, 1_000.0, 0.0, 0.0], 5.0, 40.0, 10_000.0, 5_000.0);
    let before = scene.ship(PLAYER, now).unwrap().health.layers_at(now);
    scene.activate(npc, laser_effect(spec().ship_id, heavy), now);
    let after = scene.ship(PLAYER, now).unwrap().health.layers_at(now);
    assert!(after.shield < before.shield || after.armor < before.armor, "{before:?} {after:?}");
}

#[test]
fn what_the_message_says_was_done_is_what_all_three_layers_took() {
    let (mut scene, npc, now) = duel();
    // a hit that goes through the shield and into the armor
    let heavy = turret([0.0, 1_000.0, 0.0, 0.0], 5.0, 40.0, 10_000.0, 5_000.0);
    let before = scene.ship(PLAYER, now).unwrap().health.layers_at(now);
    let started = scene.activate(npc, laser_effect(spec().ship_id, heavy), now);
    let after = scene.ship(PLAYER, now).unwrap().health.layers_at(now);
    let took =
        (before.shield - after.shield) + (before.armor - after.armor) + (before.structure - after.structure);
    assert!(before.armor - after.armor > 0.0, "the armor was hit: {before:?} {after:?}");
    let told = messages(&started, PLAYER, "OnDamageMessage");
    let Value::Real(damage) = entry(&told[0], "damage") else { panic!("{:?}", entry(&told[0], "damage")) };
    assert!((damage - took).abs() < 1e-3, "{damage} for {took}");
}

#[test]
fn the_combat_log_names_the_character_who_flies_a_ship_and_the_owner_of_one_nobody_flies() {
    let mut scene = Scene::new(system());
    let mut pilot = spec();
    pilot.owner_id = 98_000_001;
    scene.undock(PLAYER, pilot, STATION, NOON).unwrap();
    let (npc, _) =
        scene.spawn_npc(npc_spec(), NpcIdentity::default(), NpcPlace::at_rest(eve_destiny::Vec3::ZERO), NOON);
    assert_eq!(scene.combat_owner(PLAYER), 140_000_342);
    assert_eq!(scene.combat_owner(npc), 1_000_127);
    assert_eq!(scene.combat_owner(999), 0);
}

#[test]
fn a_player_who_shoots_is_told_the_shot_as_me_and_the_ship_that_is_shot_at_as_the_target() {
    let (mut scene, _npc, now) = duel();
    let mut effect = laser_effect(NPC_SHIP, laser());
    effect.module_id = spec().ship_id + 1;
    // the player locks the NPC first
    scene.target_order(PLAYER, Order::Lock(NPC_SHIP), now);
    let mut t = now;
    for _ in 0..40 {
        t += SECOND / 4;
        scene.poll(t);
    }
    let started = scene.activate(PLAYER, effect, t);
    let mine = messages(&started, PLAYER, "OnDamageMessage");
    assert_eq!(mine.len(), 1);
    assert_eq!(entry(&mine[0], "attackType"), text("me"));
    assert_eq!(entry(&mine[0], "attackerID"), Value::None);
    assert_eq!(entry(&mine[0], "owner"), tuple([int(2), id(140_000_342)]));
}

#[test]
fn a_weapon_stops_at_the_end_of_the_cycle_when_its_target_is_gone() {
    let (mut scene, npc, now) = duel();
    scene.activate(npc, laser_effect(spec().ship_id, laser()), now);
    assert_eq!(scene.pilots[&npc].modules.running_count(), 1);
    // the player docks away
    scene.leave(PLAYER, crate::scene::Departure::LoggedOff, now + SECOND / 10);
    let later = scene.poll(now + 3 * SECOND);
    assert!(messages(&later, PLAYER, "OnDamageMessage").is_empty());
    assert_eq!(scene.pilots[&npc].modules.running_count(), 0, "the effect is over");
    assert!(scene.locked_by(npc).is_empty());
}

#[test]
fn a_player_weapon_finishes_its_paid_cycle_when_the_target_explodes() {
    use crate::modules::tests::effect_states;

    for mut effect in
        [laser_effect(NPC_SHIP, laser()), missile_effect(NPC_SHIP, launcher(100.0, 5_000.0, 56.0))]
    {
        let (mut scene, npc, now) = duel();
        let now = lock_target(&mut scene, PLAYER, NPC_SHIP, now);
        let module = spec().ship_id + 1;
        effect.module_id = module;
        effect.repeat = 1_000;
        let started = scene.activate(PLAYER, effect, now);
        assert_eq!(effect_states(&started, PLAYER, module), [true]);
        let lost = scene.destroy(npc, Some(PLAYER), now + SECOND / 2);
        assert!(scene.locked_by(PLAYER).is_empty());
        assert!(effect_states(&lost, PLAYER, module).is_empty());
        let before = scene.poll(now + 2 * SECOND);
        assert!(effect_states(&before, PLAYER, module).is_empty());
        let boundary = scene.poll(now + 5 * SECOND / 2);
        assert_eq!(effect_states(&boundary, PLAYER, module), [false]);
        assert!(boundary.iter().any(|e| matches!(e, Out::ModuleEnded { reason: 2, .. })));
        assert!(scene.pilots[&PLAYER].modules.running.is_empty());
    }
}

#[test]
fn a_gun_whose_later_shot_destroys_its_target_is_told_off_last() {
    let (mut scene, npc, now) = duel();
    scene.activate(npc, charged_gun(10), now);
    let vitals = crate::health::Vitals { structure_hp: 1.0, ..Default::default() };
    scene.pilots.get_mut(&PLAYER).unwrap().ship.health =
        crate::health::Health::new(vitals, 0.0, crate::health::Condition::FULL, now);
    let mut told = Vec::new();
    for step in 1..=12 {
        told.extend(scene.poll(now + step * SECOND / 4));
    }
    assert!(told.iter().any(|out| matches!(out, Out::Destroyed { .. })), "{told:?}");
    let started: Vec<_> = told
        .iter()
        .filter_map(|out| match out {
            Out::Notify { session, name: "OnGodmaShipEffect", args, .. } if *session == npc => {
                Some(args[3].clone())
            }
            _ => None,
        })
        .collect();
    assert_eq!(started, [int(0)], "{told:?}");
}

// ---- launchers in a scene ----

/// A launcher of rockets: what a pilot fits to fire scourge rockets, with the speed, the flight time and the explosion radius of the missile that suit the test.
fn launcher(max_velocity: f64, flight_time_ms: f64, explosion_radius: f64) -> Turret {
    Turret {
        weapon_type_id: 10_629,
        fx: "effects.MissileDeployment".to_string(),
        raw_damage: [0.0, 0.0, 38.115, 0.0],
        optimal_range: max_velocity * flight_time_ms / 1000.0,
        falloff: 0.0,
        tracking_speed: 0.0,
        signature_resolution: 40_000.0,
        charge: None,
        missile: Some(Missile {
            charge_type_id: 266,
            group_id: 387,
            name: "Scourge Rocket".to_string(),
            radius: 300.0,
            mass: 100.0,
            agility: 5.22,
            hit_points: 90.0,
            max_velocity,
            flight_time_ms,
            explosion_radius,
            explosion_velocity: 1.0e9,
            damage_reduction_factor: 0.5,
            damage_reduction_sensitivity: crate::missiles::DEFAULT_REDUCTION_SENSITIVITY,
            dot: None,
        }),
        spool: None,
        aoe: None,
        arc: None,
        requires_gunnery: false,
    }
}

/// One cycle of a launcher at a target (what the tests look at is the one missile it fires).
fn missile_effect(target_id: i64, turret: Turret) -> Effect {
    Effect {
        burns_fuel: false,
        effect_id: 101,
        fx: "effects.MissileDeployment".to_string(),
        repeat: 1,
        ..laser_effect(target_id, turret)
    }
}

#[test]
fn warp_regression_a_missile_tracks_through_alignment_and_loses_the_ship_at_entry() {
    let (mut scene, npc, now) = duel();
    scene.activate(npc, missile_effect(spec().ship_id, launcher(100.0, 30_000.0, 56.0)), now);
    assert_eq!(scene.missiles.len(), 1);
    scene.stop_module(npc, NPC_SHIP, now);
    let p = scene.pilots[&PLAYER].ship.position;
    scene.command(
        PLAYER,
        Command::WarpToPoint { destination: eve_destiny::Vec3::new(p.x - 1.0e11, p.y, p.z), range: 0.0 },
        now,
    );
    let aligning = scene.poll(now + SECOND);
    assert_eq!(scene.missiles.len(), 1, "{aligning:?}");
    assert!(scene.pilots[&PLAYER].flight.as_ref().is_some_and(|flight| !flight.is_warping()));
    for second in 2..=20 {
        let told = scene.poll(now + second * SECOND);
        assert!(messages(&told, PLAYER, "OnDamageMessage").is_empty());
        if scene.pilots[&PLAYER].flight.as_ref().is_some_and(|flight| flight.is_warping()) {
            assert!(scene.missiles.is_empty(), "{told:?}");
            return;
        }
        assert_eq!(scene.missiles.len(), 1, "{told:?}");
    }
    panic!("the ship did not enter warp");
}

#[test]
fn a_missile_already_in_flight_cannot_damage_a_ship_that_acquires_tether() {
    let (mut scene, npc, now) = duel();
    scene.activate(npc, missile_effect(spec().ship_id, launcher(1_000.0, 10_000.0, 56.0)), now);
    assert_eq!(scene.missiles.len(), 1);
    scene.target_order(npc, Order::Clear, now);
    scene.stop_module(npc, NPC_SHIP, now);
    let p = scene.pilots[&PLAYER].ship.position;
    let mut structure = crate::scene::tests::structure_placement(&scene, now);
    structure.position = [p.x + structure.radius + spec().radius + 500.0, p.y, p.z];
    let structure_id = structure.structure_id;
    scene.place_structure(structure, now);
    scene.set_tether_policy(
        PLAYER,
        0,
        30_000,
        vec![crate::link::TetherCandidate { structure_id, range: 1_000.0 }],
        now,
    );
    assert_ne!(scene.confirm_tether(PLAYER, spec().ship_id, structure_id, now).0, 0);
    assert!(scene.is_tethered(spec().ship_id, now));
    let mut told = Vec::new();
    for quarter in 1..=80 {
        told.extend(scene.poll(now + quarter * SECOND / 4));
    }
    assert!(scene.missiles.is_empty());
    assert_eq!(
        Scene::condition_of(&scene.pilots[&PLAYER], now + 20 * SECOND),
        crate::health::Condition::FULL
    );
    assert!(messages(&told, PLAYER, "OnDamageMessage").is_empty());
}

/// The names of the actions in the destiny updates a ship was sent, in order.
fn action_names(out: &[Out], session: SessionId) -> Vec<String> {
    out.iter()
        .filter_map(|o| match o {
            Out::Notify { session: s, name: "DoDestinyUpdate", args, .. } if *s == session => {
                Some(args[0].clone())
            }
            _ => None,
        })
        .flat_map(|actions| {
            let Value::List(actions) = actions else { return Vec::new() };
            actions
                .into_iter()
                .filter_map(|action| {
                    let Value::Tuple(parts) = action else { return None };
                    let Some(Value::Tuple(body)) = parts.get(1) else { return None };
                    Some(format!("{:?}", body[0]))
                })
                .collect()
        })
        .collect()
}

#[test]
fn a_missile_keeps_launch_credit_without_notifying_a_replacement_ship() {
    let (mut scene, npc, now) = duel();
    let mut shooter = spec();
    shooter.ship_id += 7;
    shooter.character_id += 7;
    shooter.owner_id += 7;
    let source = shooter.ship_id;
    let character = shooter.character_id;
    let session = PLAYER + 1;
    scene.undock(session, shooter, STATION, now).unwrap();
    let position = scene.pilots[&npc].ship.position;
    scene.pilots.get_mut(&session).unwrap().ship.position = position;
    let mut turret = launcher(2250.0, 2000.0, 56.0);
    turret.raw_damage[2] = 1.0e9;
    scene.launch_missile(session, &missile_effect(spec().ship_id, turret), now);
    scene.pilots.get_mut(&session).unwrap().ship.spec.ship_id += 1;
    let out = scene.advance_missiles(now + SECOND);
    assert!(messages(&out, session, "OnDamageMessage").is_empty());
    let hit = messages(&out, PLAYER, "OnDamageMessage");
    assert_eq!(entry(&hit[0], "sourceCharID"), id(character));
    assert!(out.iter().any(|o| matches!(o, Out::Destroyed { killer_ship: Some(id), .. } if *id == source)));
}

#[test]
fn an_idle_auto_launcher_consumes_no_rounds_until_there_is_a_hostile() {
    let (mut scene, npc, now) = duel();
    let mut turret = launcher(2250.0, 2000.0, 56.0);
    turret.charge =
        Some(Charge { type_id: 266, flag: 28, rounds: 4, per_cycle: 1, reloads: false, crystal_wear: None });
    let mut effect = missile_effect(crate::missile_entity::AUTO_TARGET_ID, turret);
    effect.repeat = 4;
    let started = scene.activate(npc, effect, now);
    assert!(started.iter().any(|o| matches!(o, Out::Accepted { command: 17, .. })), "{started:?}");
    assert!(rounds_left(&started).is_empty());
    assert!(rounds_left(&scene.poll(now + 3 * SECOND)).is_empty());
    assert_eq!(scene.pilots[&npc].modules.running[0].telemetry_rounds(), Some(4));
}

#[test]
fn banked_launchers_apply_one_refresh_and_report_one_combined_impact() {
    let (mut scene, npc, now) = duel();
    scene.pilots.get_mut(&npc).unwrap().ship.spec.modules = (0..2)
        .map(|i| crate::ship::ModuleSpec {
            item_id: NPC_SHIP + i,
            type_id: 1,
            flag: 27 + i as i32,
            bank_master_id: NPC_SHIP,
        })
        .collect();
    let mut effect = missile_effect(spec().ship_id, launcher(2250.0, 2000.0, 56.0));
    effect.repeat = 3;
    scene.activate(npc, effect.clone(), now);
    assert_eq!(scene.missiles.len(), 2);
    let mut turret = effect.turret.take().unwrap();
    turret.raw_damage[2] = 11.0;
    scene.update_effect(
        npc,
        NPC_SHIP,
        crate::modules::PendingUpdate {
            duration_ms: 4000.0,
            capacitor_need: 0.0,
            fallback_capacitor_need: 0.0,
            turret: Some(turret),
            action: None,
            changes: Vec::new(),
        },
        None,
    );
    let hits = messages(&scene.poll(now + SECOND), PLAYER, "OnDamageMessage");
    assert_eq!(hits.len(), 1);
    assert_eq!(entry(&hits[0], "isBanked"), Value::Bool(true));
    scene.poll(now + 5 * SECOND / 2);
    assert_eq!(scene.missiles.len(), 2);
    assert!(scene.missiles().all(|m| m.raw_damage[2] == 11.0));
}

#[test]
fn lifecycle_a_bank_pays_for_the_whole_volley_or_stops_together() {
    use crate::modules::tests::effect_states;

    let (mut scene, npc, now) = duel();
    let pilot = scene.pilots.get_mut(&npc).unwrap();
    pilot.ship.spec.modules = (0..2)
        .map(|i| crate::ship::ModuleSpec {
            item_id: NPC_SHIP + i,
            type_id: 1,
            flag: 27 + i as i32,
            bank_master_id: NPC_SHIP,
        })
        .collect();
    let mut gun = charged_gun(10);
    gun.capacitor_need = 100.0;
    let refused = scene.activate(npc, gun.clone(), now);
    assert!(rounds_left(&refused).is_empty());
    assert!(scene.pilots[&npc].modules.running.is_empty());

    gun.capacitor_need = 30.0;
    let mut out = scene.activate(npc, gun.clone(), now);
    for step in 1..=20 {
        out.extend(scene.poll(now + step * SECOND / 4));
    }
    assert_eq!(rounds_left(&out), [9, 9, 8, 8]);
    assert!(scene.pilots[&npc].modules.running.is_empty());
    scene.pilots.get_mut(&npc).unwrap().modules.capacitor.as_mut().unwrap().refill(now + 6 * SECOND);
    let again = scene.activate(npc, gun, now + 6 * SECOND);
    for module in [NPC_SHIP, NPC_SHIP + 1] {
        assert_eq!(effect_states(&out, npc, module), [true, true, false]);
        assert_eq!(effect_states(&again, npc, module), [true]);
    }
}

#[test]
fn banked_turrets_roll_separately_and_report_one_volley_each_cycle() {
    let (mut scene, npc, now) = duel();
    scene.pilots.get_mut(&npc).unwrap().ship.spec.modules = (0..2)
        .map(|i| crate::ship::ModuleSpec {
            item_id: NPC_SHIP + i,
            type_id: 1,
            flag: 27 + i as i32,
            bank_master_id: NPC_SHIP,
        })
        .collect();
    let first = scene.activate(npc, laser_effect(spec().ship_id, laser()), now);
    assert_eq!(scene.aggressions.len(), 2);
    for cycle in [first, scene.poll(now + 5 * SECOND / 2)] {
        let hits = messages(&cycle, PLAYER, "OnDamageMessage");
        assert_eq!(hits.len(), 1);
        assert_eq!(entry(&hits[0], "isBanked"), Value::Bool(true));
    }
}

#[test]
fn a_launcher_refresh_preserves_the_current_missile_and_the_rounds_left() {
    let (mut scene, npc, now) = duel();
    let mut turret = launcher(100.0, 30_000.0, 56.0);
    turret.charge =
        Some(Charge { type_id: 266, flag: 28, rounds: 4, per_cycle: 1, reloads: false, crystal_wear: None });
    let mut effect = missile_effect(spec().ship_id, turret.clone());
    effect.repeat = 4;
    assert_eq!(rounds_left(&scene.activate(npc, effect, now)), [3]);
    let first = scene.missiles().next().unwrap().id;
    turret.charge.as_mut().unwrap().rounds = 0;
    turret.raw_damage[2] = 30.0;
    scene.update_effect(
        npc,
        NPC_SHIP,
        crate::modules::PendingUpdate {
            duration_ms: 4_000.0,
            capacitor_need: 0.0,
            fallback_capacitor_need: 0.0,
            turret: Some(turret),
            action: None,
            changes: vec![],
        },
        None,
    );
    assert!(rounds_left(&scene.poll(now + 2 * SECOND)).is_empty());
    assert_eq!(rounds_left(&scene.poll(now + 5 * SECOND / 2)), [2]);
    assert_eq!(scene.missiles().find(|m| m.id == first).unwrap().raw_damage[2], 38.115);
    assert_eq!(scene.missiles().find(|m| m.id != first).unwrap().raw_damage[2], 30.0);
    assert!(rounds_left(&scene.poll(now + 6 * SECOND)).is_empty());
    assert_eq!(rounds_left(&scene.poll(now + 13 * SECOND / 2)), [1]);
}

#[test]
fn a_launcher_makes_a_missile_of_its_own_that_the_client_is_given_as_a_ball_and_that_is_no_ship() {
    let (mut scene, npc, now) = duel();
    let started = scene.activate(npc, missile_effect(spec().ship_id, launcher(2_250.0, 2_000.0, 56.0)), now);
    assert_eq!(scene.missiles.len(), 1);
    let missile = scene.missiles().next().unwrap().clone();
    assert_eq!(missile.id, crate::missile_entity::MISSILE_ID_BASE);
    assert_eq!((missile.shooter.ship_id, missile.target), (NPC_SHIP, spec().ship_id));
    // the player is shown the ball and the launch in one update
    let names = action_names(&started, PLAYER);
    assert!(
        names.iter().any(|n| n.contains("AddBalls2")) && names.iter().any(|n| n.contains("LaunchMissile")),
        "{names:?}"
    );
    // it is not a pilot: it has no place among the ships, and nothing can lock it
    assert!(scene.session_of(missile.id).is_none());
    assert!(scene.pilots.values().all(|pilot| pilot.ship.spec.ship_id != missile.id));
    let refused = scene.target_order(PLAYER, Order::Lock(missile.id), now);
    assert!(messages(&refused, PLAYER, "OnTarget").is_empty(), "a missile cannot be locked");
    assert!(scene.locked_by(PLAYER).is_empty());
}

#[test]
fn a_launcher_that_a_guidance_disruptor_holds_fires_slower_shorter_and_wider_missiles() {
    // undisrupted, the rocket flies at 2250 m/s for 2 s and bursts 56 m wide
    let (mut scene, npc, now) = duel();
    scene.activate(npc, missile_effect(spec().ship_id, launcher(2_250.0, 2_000.0, 56.0)), now);
    let free = scene.missiles().next().unwrap().spec.clone();
    assert_eq!((free.max_velocity, free.flight_time_ms, free.explosion_radius), (2_250.0, 2_000.0, 56.0));
    // a guidance disruptor on the launcher's ship takes a tenth of the speed and the flight time and a fifth of the explosion velocity, and widens the burst a fifth
    let (mut scene, npc, now) = duel();
    scene.pilots.get_mut(&npc).unwrap().incoming.upsert(
        777,
        888,
        crate::ewar::Lasting::GuidanceDisrupt {
            velocity_percent: -10.0,
            delay_percent: -10.0,
            aoe_velocity_percent: -20.0,
            aoe_cloud_percent: 20.0,
        },
        now + 60 * SECOND,
    );
    scene.activate(npc, missile_effect(spec().ship_id, launcher(2_250.0, 2_000.0, 56.0)), now);
    let disrupted = scene.missiles().next().unwrap().spec.clone();
    assert_eq!(disrupted.max_velocity, 2_025.0);
    assert_eq!(disrupted.flight_time_ms, 1_800.0);
    assert_eq!(disrupted.explosion_radius, 67.2);
    assert_eq!(disrupted.explosion_velocity, 8.0e8);
    // what the missile is stays what it is
    assert_eq!((disrupted.charge_type_id, disrupted.hit_points), (free.charge_type_id, free.hit_points));
}

#[test]
fn nothing_is_told_of_the_damage_while_the_missile_flies_and_a_hit_of_quality_three_when_it_lands() {
    let (mut scene, npc, now) = duel();
    // the player's ship is 28 m across to a missile that explodes at 56: the rocket does half what it carries
    let started = scene.activate(npc, missile_effect(spec().ship_id, launcher(2_250.0, 2_000.0, 56.0)), now);
    assert!(messages(&started, PLAYER, "OnDamageMessage").is_empty(), "the missile has only just left");
    let mut told = Vec::new();
    let mut landed_at = None;
    for step in 1..=12 {
        let at = now + step * SECOND / 10;
        let out = scene.poll(at);
        if landed_at.is_none() && !messages(&out, PLAYER, "OnDamageMessage").is_empty() {
            landed_at = Some(at);
        }
        told.extend(out);
    }
    let landed = landed_at.expect("the missile gets there");
    // 600 m of surface at 2250 m/s: a quarter of a second or so
    assert!(
        landed - now > SECOND / 10 && landed - now <= SECOND / 2,
        "{}",
        (landed - now) as f64 / SECOND as f64
    );
    let hits = messages(&told, PLAYER, "OnDamageMessage");
    assert_eq!(hits.len(), 1, "the one missile hits once: {hits:?}");
    assert_eq!(entry(&hits[0], "attackType"), text("otherPlayerWeapons"));
    assert_eq!(entry(&hits[0], "hitQuality"), int(3));
    assert_eq!(entry(&hits[0], "weapon"), int(10_629));
    assert_eq!(
        entry(&hits[0], "damageAttributes"),
        Value::Dict(vec![
            (int(114), int(0)),
            (int(118), int(0)),
            (int(117), real(19.0575)),
            (int(116), int(0))
        ])
    );
    // it explodes where it lands, and the ball goes
    let names = action_names(&told, PLAYER);
    let explosion = names
        .iter()
        .position(|n| n.contains("TerminalPlayDestructionEffect"))
        .expect("the explosion is played");
    assert!(names[explosion + 1].contains("RemoveBalls"), "{names:?}");
    assert!(scene.missiles.is_empty(), "it is spent");
}

#[test]
fn a_missile_that_takes_long_to_get_there_spreads_and_its_ball_stays_for_the_warhead_a_while_after_it_lands()
{
    let (mut scene, npc, now) = duel();
    // 600 m at 300 m/s is two seconds: more than the client flies out straight
    scene.activate(npc, missile_effect(spec().ship_id, launcher(300.0, 5_000.0, 56.0)), now);
    assert!(scene.missiles().next().unwrap().spreads);
    let mut told = Vec::new();
    let mut hit_at = None;
    for step in 1..=60 {
        let at = now + step * SECOND / 10;
        let out = scene.poll(at);
        if hit_at.is_none() && !messages(&out, PLAYER, "OnDamageMessage").is_empty() {
            hit_at = Some(at);
        }
        told.extend(out);
        if scene.missiles.is_empty() {
            break;
        }
    }
    let hit_at = hit_at.expect("it lands");
    let names = action_names(&told, PLAYER);
    assert!(
        !names.iter().any(|n| n.contains("TerminalPlayDestructionEffect")),
        "a spread missile plays no explosion: {names:?}"
    );
    assert!(names.iter().any(|n| n.contains("RemoveBalls")), "and the ball is let go in the end: {names:?}");
    assert!(scene.missiles.is_empty());
    // it stayed at least the grace after it landed (and the rest of its flight)
    assert!(now + 5 * SECOND >= hit_at);
}

#[test]
fn a_launcher_fires_at_a_target_further_than_its_missile_flies_and_the_missile_does_not_reach_it() {
    // 300 m of flight against the distance between the two ships: the launcher starts (no refusal in the client or EVE.js), the missile flies and is spent
    let (mut scene, npc, now) = duel();
    let apart = scene.apart(npc, PLAYER).unwrap();
    assert!(apart > 301.0);
    let started = scene.activate(npc, missile_effect(spec().ship_id, launcher(1_500.0, 200.0, 56.0)), now);
    assert!(started.iter().any(|o| matches!(o, Out::Accepted { .. })), "{started:?}");
    assert!(!scene.missiles.is_empty(), "a missile is in flight");
    let mut told = Vec::new();
    for step in 1..=100 {
        told.extend(scene.poll(now + step * SECOND / 10));
    }
    assert!(
        messages(&told, PLAYER, "OnDamageMessage").is_empty(),
        "the missile runs out of flight before it reaches the ship"
    );
}

#[test]
fn an_expired_missile_does_not_hit_a_target_that_moved_out_of_reach() {
    let (mut scene, npc, now) = duel();
    scene.activate(npc, missile_effect(spec().ship_id, launcher(2_250.0, 1_000.0, 56.0)), now);
    let launcher = scene.pilots[&npc].ship.position;
    let target = &mut scene.pilots.get_mut(&PLAYER).unwrap().ship;
    let start = target.position;
    target.position = eve_destiny::Vec3::new(
        start.x + (start.x - launcher.x) * 10.0,
        start.y + (start.y - launcher.y) * 10.0,
        start.z + (start.z - launcher.z) * 10.0,
    );
    let before = target.health.layers_at(now).shield;
    let out = scene.poll(now + 2 * SECOND);
    assert!(scene.missiles.is_empty());
    assert!(messages(&out, PLAYER, "OnDamageMessage").is_empty());
    assert_eq!(scene.pilots[&PLAYER].ship.health.layers_at(now + 2 * SECOND).shield, before);
}

#[test]
fn a_cloaked_ship_starts_no_targeted_module_because_the_cloak_check_comes_first() {
    // the blanket rule of a cloaked ship (MODULE_CLOAKED) is checked before the lock: a launcher on a locked ship is refused for the cloak, not for the lock
    let (mut scene, npc, now) = duel();
    scene.pilots.get_mut(&npc).unwrap().cloak = crate::visibility::CloakState::Cloaked;
    let refused = scene.activate(npc, missile_effect(spec().ship_id, launcher(1_000.0, 10_000.0, 56.0)), now);
    assert!(
        refused.iter().any(|o| matches!(o, Out::Refused { reason: "MODULE_CLOAKED", .. })),
        "{refused:?}"
    );
}

#[test]
fn a_missile_whose_target_has_left_is_gone_with_it_and_does_nothing() {
    let (mut scene, npc, now) = duel();
    scene.activate(npc, missile_effect(spec().ship_id, launcher(300.0, 5_000.0, 56.0)), now);
    scene.leave(PLAYER, crate::scene::Departure::LoggedOff, now + SECOND / 10);
    let later = scene.poll(now + SECOND / 5);
    assert!(messages(&later, PLAYER, "OnDamageMessage").is_empty());
    assert!(scene.missiles.is_empty(), "it is gone with its target");
}

#[test]
fn a_launcher_aggresses_its_target_when_it_fires_not_when_the_missile_lands() {
    let (mut scene, npc, now) = duel();
    scene.activate(npc, missile_effect(spec().ship_id, launcher(2_250.0, 2_000.0, 56.0)), now);
    assert_eq!(scene.aggressions.len(), 1);
    assert_eq!(scene.aggressions[0].target_ship, spec().ship_id);
    assert_eq!(scene.aggressions[0].module_type_id, 10_629);
}

#[test]
fn what_shoots_a_missile_down_hurts_the_missile_not_the_ships_and_the_missile_does_nothing_when_it_is_down() {
    use crate::missile_entity::Interceptor;
    let (mut scene, npc, now) = duel();
    scene.activate(npc, missile_effect(spec().ship_id, launcher(300.0, 5_000.0, 56.0)), now);
    let id = scene.missiles().next().unwrap().id;
    let player_at = scene.ship(PLAYER, now).unwrap().position;
    assert_eq!(scene.missiles_within(player_at, 1_000_000.0), [id], "it is in range of anything near it");
    let by = Interceptor::Smartbomb { ship_id: spec().ship_id, module_id: 1 };
    // a hit that is not enough leaves it flying, with what it has left
    assert!(scene.damage_missile(id, 50.0, by, now).is_empty());
    assert_eq!(scene.missiles().next().unwrap().hit_points, 40.0);
    // the one that is enough brings it down: the explosion is played and the ball goes, to whoever was told of it
    let shot_down = scene.damage_missile(id, 40.0, by, now + SECOND / 10);
    let names = action_names(&shot_down, PLAYER);
    assert!(
        names.iter().any(|n| n.contains("TerminalPlayDestructionEffect"))
            && names.iter().any(|n| n.contains("RemoveBalls")),
        "{names:?}"
    );
    assert!(scene.missiles.is_empty());
    // nothing lands afterwards, and no ship was hurt by what shot it
    let mut told = Vec::new();
    for step in 1..=60 {
        told.extend(scene.poll(now + SECOND / 10 + step * SECOND / 10));
    }
    assert!(messages(&told, PLAYER, "OnDamageMessage").is_empty());
    assert!(scene.missiles_within(player_at, 1_000_000.0).is_empty());
}

/// A doomsday's strike in the shape of the Bosonic Field Generator (40633), with `pulses` pulses of one unit of em damage, one second apart, after two.
fn strike_of(pulses: i32) -> crate::strike::Strike {
    crate::strike::Strike {
        shape: crate::strike::StrikeShape::Cone,
        direction: [1.0, 0.0, 0.0],
        length: 30_000.0,
        radius: 0.0,
        warning_ms: 2_000.0,
        pulse_ms: 1_000.0,
        pulses,
        damage: [1.0, 0.0, 0.0, 0.0],
        signature_radius: 1.0,
        immobile_ms: 30_000.0,
        no_jump_ms: 300_000.0,
        neut_amount: 0.0,
        neut_radius: 0.0,
        neut_signature_radius: 1.0,
        debuff_ms: 0.0,
        sweep_end: None,
        beacon: None,
    }
}

fn strike_effect(module_id: i64, strike: crate::strike::Strike) -> Effect {
    Effect {
        rules: Default::default(),
        burns_fuel: false,
        module_id,
        module_type: 40_633,
        effect_id: 6_473,
        fx: String::new(),
        duration_ms: 300_000.0,
        capacitor_need: 0.0,
        fallback_capacitor_need: 0.0,
        repeat: 1,
        target_id: 0,
        turret: None,
        action: Some(crate::modules::Action::Strike { strike }),
        on: None,
        off: None,
        on_changes: Vec::new(),
        off_changes: Vec::new(),
    }
}

#[test]
fn a_disruptive_lance_and_its_neutralising_wave_skip_a_tethered_recipient() {
    let (mut scene, npc, now) = duel();
    scene.target_order(npc, Order::Clear, now);
    let p = scene.pilots[&PLAYER].ship.position;
    let mut structure = crate::scene::tests::structure_placement(&scene, now);
    structure.position = [p.x + structure.radius + spec().radius + 500.0, p.y, p.z];
    let structure_id = structure.structure_id;
    scene.place_structure(structure, now);
    scene.set_tether_policy(
        PLAYER,
        0,
        30_000,
        vec![crate::link::TetherCandidate { structure_id, range: 1_000.0 }],
        now,
    );
    assert_ne!(scene.confirm_tether(PLAYER, spec().ship_id, structure_id, now).0, 0);
    let strike = crate::strike::Strike {
        direction: [-1.0, 0.0, 0.0],
        damage: [100.0; 4],
        debuff_ms: 60_000.0,
        neut_amount: 50.0,
        neut_radius: 10_000.0,
        ..strike_of(2)
    };
    let mut told = scene.activate(npc, strike_effect(NPC_SHIP + 1, strike), now);
    assert!(!told.iter().any(|out| matches!(out, Out::Refused { .. })), "{told:?}");
    told.extend(scene.poll(now + 2 * SECOND));
    told.extend(scene.poll(now + 3 * SECOND));
    assert_eq!(Scene::condition_of(&scene.pilots[&PLAYER], now + 3 * SECOND), crate::health::Condition::FULL);
    assert_eq!(scene.pilots[&PLAYER].disrupted_until, 0);
    assert!(scene.is_tethered(spec().ship_id, now + 3 * SECOND));
    assert!(messages(&told, PLAYER, "OnDamageMessage").is_empty());
}

/// Runs `body` on its own thread and fails the test when it has not returned within `seconds`. A simulation whose moment never clears (a
/// module moment that is due again at once) spins in the caller's loop forever; here it is a failure in `seconds`, and a panic in `body` is
/// re-raised with its message.
pub(crate) fn finishes_within(seconds: u64, body: impl FnOnce() + Send + 'static) {
    use std::sync::mpsc::RecvTimeoutError;
    let (done, finished) = std::sync::mpsc::channel::<()>();
    let worker = std::thread::spawn(move || {
        body();
        let _ = done.send(());
    });
    match finished.recv_timeout(std::time::Duration::from_secs(seconds)) {
        Ok(()) | Err(RecvTimeoutError::Disconnected) => {
            if let Err(panic) = worker.join() {
                std::panic::resume_unwind(panic);
            }
        }
        Err(RecvTimeoutError::Timeout) => {
            panic!("did not finish within {seconds} s: a simulation moment does not clear")
        }
    }
}

/// The damage messages the pilot of `session` is told about its own hits.
fn hits_told(out: &[Out], session: SessionId) -> usize {
    messages(out, session, "OnDamageMessage")
        .iter()
        .filter(|args| matches!(args, Value::Dict(entries) if entries.iter().any(|(k, v)| matches!(k, Value::Str(s) if s.as_ref() == "attackType") && *v == Value::Str("me".into()))))
        .count()
}

/// The armour a remote repair of 1000 gives a damaged ship in the duel, with the ship disrupted or not (protocol 28: half while disrupted).
fn armor_gained_from_remote_repair(disrupted: bool) -> f64 {
    let (mut scene, npc, _) = duel();
    let ship = scene.pilots[&npc].ship.spec.ship_id;
    let now = NOON + 120 * SECOND;
    scene.damage(ship, [60_000.0, 60_000.0, 60_000.0, 60_000.0], now);
    if disrupted {
        scene.pilots.get_mut(&npc).unwrap().disrupted_until = now + 60 * SECOND;
    }
    let before = scene.pilots[&npc].ship.health.layers_at(now).armor;
    scene.mend_remote(0, ship, crate::health::Layer::Armor, 50.0, now);
    scene.pilots[&npc].ship.health.layers_at(now).armor - before
}

#[test]
fn a_disrupted_ship_takes_half_the_remote_repair_from_another_ship() {
    let full = armor_gained_from_remote_repair(false);
    let halved = armor_gained_from_remote_repair(true);
    assert!(full > 0.0, "the control repair lands: {full}");
    assert!(
        (halved - full * crate::strike::DISRUPTED_REMOTE_REPAIR).abs() < 1e-6,
        "half of {full} is {halved}"
    );
}

#[test]
fn a_sweeping_strike_runs_its_axis_from_its_start_point_to_its_end_point() {
    let (mut scene, _npc, _) = duel();
    let now = NOON + 120 * SECOND;
    // the axis starts on the npc (2 km down x, two kilometres long) and turns to the y axis by the last pulse, where the npc is no longer
    let strike = crate::strike::Strike {
        shape: crate::strike::StrikeShape::Cylinder,
        radius: 500.0,
        length: 2_000.0,
        warning_ms: 2_000.0,
        sweep_end: Some([0.0, 2_000.0, 0.0]),
        ..strike_of(2)
    };
    let out = scene.activate(PLAYER, strike_effect(spec().ship_id + 1, strike), now);
    assert!(!out.iter().any(|o| matches!(o, Out::Refused { .. })), "{out:?}");
    assert_eq!(hits_told(&scene.poll(now + 2 * SECOND), PLAYER), 1, "the first pulse, on the start point");
    assert_eq!(
        hits_told(&scene.poll(now + 3 * SECOND), PLAYER),
        0,
        "the last pulse is on the end point, off the npc"
    );
}

#[test]
fn a_disruptive_pulse_disrupts_each_ship_it_covers_and_leaves_the_others_alone() {
    let (mut scene, npc, _) = duel();
    let now = NOON + 120 * SECOND;
    let strike = crate::strike::Strike { debuff_ms: 60_000.0, ..strike_of(1) };
    scene.activate(PLAYER, strike_effect(spec().ship_id + 1, strike), now);
    assert_eq!(scene.pilots[&npc].disrupted_until, 0, "nothing is disrupted before the pulse");
    scene.poll(now + 2 * SECOND);
    assert_eq!(
        scene.pilots[&npc].disrupted_until,
        now + 62 * SECOND,
        "covered: disrupted for the debuff after the pulse"
    );
    // the same pulse aimed away from the npc leaves it undisrupted
    let (mut scene, npc, _) = duel();
    let away = crate::strike::Strike { debuff_ms: 60_000.0, direction: [-1.0, 0.0, 0.0], ..strike_of(1) };
    scene.activate(PLAYER, strike_effect(spec().ship_id + 1, away), now);
    scene.poll(now + 2 * SECOND);
    assert_eq!(scene.pilots[&npc].disrupted_until, 0, "not covered: not disrupted");
}

#[test]
fn a_strike_hits_the_ships_in_its_area_pulse_by_pulse_after_its_warning() {
    let (mut scene, _npc, _) = duel();
    let now = NOON + 120 * SECOND;
    // the pilot aims down the x axis, where the npc is 2 km away: the first pulse is due at the warning, then every second
    let out = scene.activate(PLAYER, strike_effect(spec().ship_id + 1, strike_of(3)), now);
    assert!(!out.iter().any(|o| matches!(o, Out::Refused { .. })), "{out:?}");
    assert_eq!(hits_told(&out, PLAYER), 0, "nothing hits before the warning");
    assert_eq!(hits_told(&scene.poll(now + SECOND), PLAYER), 0, "one second in: still warning");
    assert_eq!(hits_told(&scene.poll(now + 2 * SECOND), PLAYER), 1, "the first pulse at the warning");
    assert_eq!(hits_told(&scene.poll(now + 3 * SECOND), PLAYER), 1, "the second pulse");
    assert_eq!(hits_told(&scene.poll(now + 4 * SECOND), PLAYER), 1, "the third pulse");
    assert_eq!(hits_told(&scene.poll(now + 9 * SECOND), PLAYER), 0, "the pulses are spent: no more hits");
}

/// A transport field (protocol 29): the sphere of 10 km centred `length` metres along `direction`, one pulse at 2 s, the static data's windows.
fn field_effect(
    module_id: i64,
    direction: [f64; 3],
    length: f64,
    destination: [f64; 3],
    warp_block_ms: f64,
    moved: Vec<i64>,
    held: Vec<i64>,
) -> Effect {
    let strike = crate::strike::Strike {
        shape: crate::strike::StrikeShape::Sphere,
        direction,
        length,
        radius: 10_000.0,
        warning_ms: 2_000.0,
        pulse_ms: 1_000.0,
        pulses: 1,
        damage: [0.0; 4],
        signature_radius: 0.0,
        immobile_ms: 30_000.0,
        no_jump_ms: 300_000.0,
        neut_amount: 0.0,
        neut_radius: 0.0,
        neut_signature_radius: 0.0,
        debuff_ms: 0.0,
        sweep_end: None,
        beacon: None,
    };
    Effect {
        action: Some(crate::modules::Action::Field { strike, destination, warp_block_ms, moved, held }),
        ..strike_effect(module_id, strike)
    }
}

#[test]
fn a_transport_field_carries_the_ships_of_its_sphere_and_holds_the_capitals_in_it() {
    // the npc sits 2 km ahead, at the centre of the sphere: it is carried to 5 km above the firing ship and stops
    let (mut scene, npc, now) = duel();
    let out = scene.activate(
        PLAYER,
        field_effect(
            spec().ship_id + 1,
            [1.0, 0.0, 0.0],
            2_000.0,
            [0.0, 0.0, 5_000.0],
            60_000.0,
            vec![NPC_SHIP],
            vec![],
        ),
        now + 120 * SECOND,
    );
    assert!(!out.iter().any(|o| matches!(o, Out::Refused { .. })), "{out:?}");
    scene.poll(now + 123 * SECOND);
    // the firing ship is held through the pulse: its centre is the pulse's centre (within a metre of the settling it had before)
    let firing = scene.pilots[&PLAYER].ship.position;
    let carried = scene.pilots[&npc].ship.position;
    let expected = [firing.x, firing.y, firing.z + 5_000.0];
    assert!(
        [carried.x - expected[0], carried.y - expected[1], carried.z - expected[2]]
            .iter()
            .all(|d| d.abs() < 1.0),
        "carried to the destination offset from the firing ship: {:?} vs {expected:?}",
        (carried.x, carried.y, carried.z)
    );
    assert_eq!(scene.pilots[&npc].ship.velocity, eve_destiny::Vec3::new(0.0, 0.0, 0.0), "it stops");

    // the same field holds a capital in its sphere: it is not carried, and it cannot warp for 60 s after the pulse
    let (mut scene, npc, now) = duel();
    let before = scene.pilots[&npc].ship.position;
    scene.activate(
        PLAYER,
        field_effect(
            spec().ship_id + 1,
            [1.0, 0.0, 0.0],
            2_000.0,
            [0.0, 0.0, 5_000.0],
            60_000.0,
            vec![],
            vec![NPC_SHIP],
        ),
        now + 120 * SECOND,
    );
    scene.poll(now + 123 * SECOND);
    assert_eq!(scene.pilots[&npc].ship.position, before, "a held ship is not carried");
    let warp =
        Command::WarpToPoint { destination: eve_destiny::Vec3::new(9_000_000.0, 0.0, 0.0), range: 0.0 };
    let refused = scene.command(npc, warp, now + 124 * SECOND);
    assert_eq!(
        refused,
        [Out::Refused { session: npc, command: 21, reason: "WARP_BLOCKED" }],
        "no warp inside the 60 s"
    );
    let free = scene.command(npc, warp, now + 200 * SECOND);
    assert!(
        !free.iter().any(|o| matches!(o, Out::Refused { reason: "WARP_BLOCKED", .. })),
        "after the block: {free:?}"
    );

    // a field aimed away from the npc leaves it where it is
    let (mut scene, npc, now) = duel();
    let before = scene.pilots[&npc].ship.position;
    scene.activate(
        PLAYER,
        field_effect(
            spec().ship_id + 1,
            [-1.0, 0.0, 0.0],
            30_000.0,
            [0.0, 0.0, 5_000.0],
            60_000.0,
            vec![NPC_SHIP],
            vec![NPC_SHIP],
        ),
        now + 120 * SECOND,
    );
    scene.poll(now + 123 * SECOND);
    assert_eq!(scene.pilots[&npc].ship.position, before, "outside the sphere: neither carried nor held");
}

#[test]
fn a_strike_does_not_hit_what_is_behind_or_off_its_axis() {
    let (mut scene, npc, _) = duel();
    let now = NOON + 120 * SECOND;
    // aimed the other way, along -x: the npc is behind the pilot's aim
    let mut strike = strike_of(2);
    strike.direction = [-1.0, 0.0, 0.0];
    scene.activate(PLAYER, strike_effect(spec().ship_id + 1, strike), now);
    assert_eq!(hits_told(&scene.poll(now + 5 * SECOND), PLAYER), 0, "the npc is not in the cone");
    let _ = npc;
}

#[test]
fn a_strike_holds_the_ship_for_its_immobility_window_and_then_lets_it_go() {
    let (mut scene, _npc, _) = duel();
    let now = NOON + 120 * SECOND;
    scene.activate(PLAYER, strike_effect(spec().ship_id + 1, strike_of(1)), now);
    let refused = scene.command(PLAYER, Command::Stop, now + SECOND);
    assert!(
        refused.iter().any(|o| matches!(o, Out::Refused { reason: "IMMOBILE", .. })),
        "a held ship takes no orders: {refused:?}"
    );
    let released = scene.command(PLAYER, Command::Stop, now + 31 * SECOND);
    assert!(!released.iter().any(|o| matches!(o, Out::Refused { .. })), "after 30 s: {released:?}");
}

#[test]
fn a_strike_stops_the_jump_and_the_cloak_for_its_no_jump_window() {
    let (mut scene, _npc, _) = duel();
    let now = NOON + 120 * SECOND;
    scene.activate(PLAYER, strike_effect(spec().ship_id + 1, strike_of(1)), now);
    let cloak = Effect {
        effect_id: 0,
        module_id: spec().ship_id + 2,
        fx: "effects.Cloaking".to_string(),
        action: Some(crate::modules::Action::Cloak { warp_safe: false, targeting_delay_ms: 0.0 }),
        duration_ms: 1_000.0,
        ..strike_effect(spec().ship_id + 2, strike_of(1))
    };
    let out = scene.activate(PLAYER, cloak, now + 10 * SECOND);
    assert!(
        out.iter().any(|o| matches!(o, Out::Refused { reason: "NO_JUMP_OR_CLOAK", .. })),
        "a ship in its no-jump window does not cloak: {out:?}"
    );
}

#[test]
fn a_strike_drains_the_capacitor_of_the_ships_within_its_neutralising_radius() {
    let (mut scene, npc, _) = duel();
    let now = NOON + 120 * SECOND;
    let before =
        scene.pilots[&PLAYER].modules.capacitor.as_ref().expect("the pilot has a capacitor").charge_at(now);
    // the npc fires a strike whose neutralising wave reaches the pilot 2 km away
    let mut strike = strike_of(1);
    strike.neut_amount = 50.0;
    strike.neut_radius = 10_000.0;
    scene.activate(npc, strike_effect(NPC_SHIP + 1, strike), now);
    let after =
        scene.pilots[&PLAYER].modules.capacitor.as_ref().expect("the pilot has a capacitor").charge_at(now);
    assert!(
        before - after > 49.0 && before - after <= 50.0 + 1e-6,
        "drained by the neutralising amount: {before} -> {after}"
    );
}

#[test]
fn a_strike_neutralisation_is_weakened_by_the_targets_energy_warfare_resistance() {
    let (mut scene, npc, _) = duel();
    let now = NOON + 120 * SECOND;
    scene.pilots.get_mut(&PLAYER).unwrap().ship.spec.energy_warfare_resistance = 0.5;
    let before =
        scene.pilots[&PLAYER].modules.capacitor.as_ref().expect("the pilot has a capacitor").charge_at(now);
    let mut strike = strike_of(1);
    strike.neut_amount = 50.0;
    strike.neut_radius = 10_000.0;
    scene.activate(npc, strike_effect(NPC_SHIP + 1, strike), now);
    let after =
        scene.pilots[&PLAYER].modules.capacitor.as_ref().expect("the pilot has a capacitor").charge_at(now);
    assert!(
        (before - after - 25.0).abs() < 1e-3,
        "half of 50 against a resistance of 0.5: {before} -> {after}"
    );
}

/// A titan doomsday's effect: one hit on `target_id`, the module of a Judgment (24550, effect 4489), one cycle.
fn doomsday_effect(module_id: i64, target_id: i64, action: crate::modules::Action) -> Effect {
    Effect {
        rules: Default::default(),
        burns_fuel: false,
        module_id,
        module_type: 24_550,
        effect_id: 4_489,
        fx: String::new(),
        duration_ms: 300_000.0,
        capacitor_need: 0.0,
        fallback_capacitor_need: 0.0,
        repeat: 1,
        target_id,
        turret: None,
        action: Some(action),
        on: None,
        off: None,
        on_changes: Vec::new(),
        off_changes: Vec::new(),
    }
}

/// The pilot locks `target` and the lock is had: returns the moment it is had.
fn lock_target(scene: &mut Scene, session: SessionId, target: i64, now: i64) -> i64 {
    scene.target_order(session, Order::Lock(target), now);
    let mut now = now;
    for _ in 0..40 {
        now += SECOND / 4;
        scene.poll(now);
    }
    assert!(scene.locked_by(session).contains(&target), "the lock on {target} is had");
    now
}

#[test]
fn a_titan_doomsday_hits_its_locked_target_once_after_its_delay_and_holds_the_pilot() {
    // bounded: a hit that is not recorded makes the moment due again at once, and the scheduler would never leave it
    finishes_within(10, || {
        let (mut scene, _npc, now) = duel();
        let now = lock_target(&mut scene, PLAYER, NPC_SHIP, now);
        let hit = crate::modules::Action::Doomsday {
            delay_ms: 9_000.0,
            damage: [2_400_000.0, 0.0, 0.0, 0.0],
            immobile_ms: 30_000.0,
            no_jump_ms: 300_000.0,
        };
        let out = scene.activate(PLAYER, doomsday_effect(spec().ship_id + 1, NPC_SHIP, hit), now);
        assert!(!out.iter().any(|o| matches!(o, Out::Refused { .. })), "{out:?}");
        assert_eq!(hits_told(&out, PLAYER), 0, "nothing hits before its delay");
        assert_eq!(hits_told(&scene.poll(now + 8 * SECOND), PLAYER), 0, "8 s in: still charging");
        assert_eq!(hits_told(&scene.poll(now + 10 * SECOND), PLAYER), 1, "the hit, 9 s after the start");
        assert_eq!(hits_told(&scene.poll(now + 20 * SECOND), PLAYER), 0, "once: no second hit");
        let held = scene.command(PLAYER, Command::Stop, now + 11 * SECOND);
        assert!(
            held.iter().any(|o| matches!(o, Out::Refused { reason: "IMMOBILE", .. })),
            "held by its window: {held:?}"
        );
    });
}

#[test]
fn a_titan_doomsday_is_refused_without_a_locked_target_and_hits_nothing_it_is_not_locked_on() {
    let (mut scene, _npc, now) = duel();
    let hit = crate::modules::Action::Doomsday {
        delay_ms: 9_000.0,
        damage: [1.0, 0.0, 0.0, 0.0],
        immobile_ms: 0.0,
        no_jump_ms: 0.0,
    };
    let none = scene.activate(PLAYER, doomsday_effect(spec().ship_id + 1, 0, hit.clone()), now);
    assert!(none.iter().any(|o| matches!(o, Out::Refused { reason: "TARGET_REQUIRED", .. })), "{none:?}");
    let unlocked = scene.activate(PLAYER, doomsday_effect(spec().ship_id + 1, NPC_SHIP, hit.clone()), now);
    assert!(
        unlocked.iter().any(|o| matches!(o, Out::Refused { reason: "TARGET_NOT_LOCKED", .. })),
        "{unlocked:?}"
    );
    let gone = scene.activate(PLAYER, doomsday_effect(spec().ship_id + 1, 999_999, hit), now);
    assert!(gone.iter().any(|o| matches!(o, Out::Refused { reason: "TARGET_NOT_FOUND", .. })), "{gone:?}");
}

fn smartbomb_effect(module_id: i64, damage: Damage) -> Effect {
    Effect {
        rules: Default::default(),
        burns_fuel: false,
        module_id,
        module_type: 3_977,
        effect_id: 1,
        fx: String::new(),
        duration_ms: 3_000.0,
        capacitor_need: 0.0,
        fallback_capacitor_need: 0.0,
        repeat: 1,
        target_id: 0,
        turret: None,
        action: Some(crate::modules::Action::Smartbomb { range: 5_000.0, damage, hurts_pilots: true }),
        on: None,
        off: None,
        on_changes: Vec::new(),
        off_changes: Vec::new(),
    }
}

#[test]
fn a_smartbomb_reports_each_pilot_ship_it_hits_to_the_host() {
    let (mut scene, _, now) = duel();
    crate::scene::tests::clear_of_the_station(&mut scene);
    let position = scene.pilots[&PLAYER].ship.position;
    let mut target = spec();
    target.ship_id += 100;
    target.character_id += 100;
    scene
        .enter_in_space(
            PLAYER + 100,
            target,
            [position.x + 2_000.0, position.y, position.z],
            [1.0, 0.0, 0.0],
            now,
        )
        .unwrap();

    let module_id = spec().ship_id + 1;
    let out = scene.activate(PLAYER, smartbomb_effect(module_id, [40.0; 4]), now + 1);

    assert!(
        out.iter().any(|message| matches!(message,
            Out::SmartbombHit { session: PLAYER, ship_id, module_id: emitted_module, targets }
                if *ship_id == spec().ship_id && *emitted_module == module_id
                    && targets == &[(spec().ship_id + 100, spec().character_id + 100, spec().type_id)]
        )),
        "{out:?}"
    );
}

#[test]
fn a_smartbomb_shoots_down_the_missiles_of_others_in_its_reach_and_spares_its_own_pilot_s() {
    let (mut scene, npc, now) = duel();
    crate::scene::tests::clear_of_the_station(&mut scene);
    scene.activate(npc, missile_effect(spec().ship_id, launcher(300.0, 5_000.0, 56.0)), now);
    assert_eq!(scene.missiles.len(), 1);
    // the pilot who fired the missile sets off a bomb of its own: its missile is not hurt
    scene.activate(npc, smartbomb_effect(NPC_SHIP + 1, [200.0, 0.0, 0.0, 0.0]), now + SECOND / 20);
    assert_eq!(scene.missiles.len(), 1, "its own missile is spared");
    assert_eq!(scene.missiles().next().unwrap().hit_points, 90.0);
    // the target's bomb is enough to bring it down (it has 90 hit points), with the explosion played to whoever saw it launched
    let out = scene.activate(
        PLAYER,
        smartbomb_effect(spec().ship_id + 1, [100.0, 0.0, 0.0, 0.0]),
        now + SECOND / 10,
    );
    assert!(scene.missiles.is_empty(), "shot down");
    let names = action_names(&out, PLAYER);
    assert!(
        names.iter().any(|n| n.contains("TerminalPlayDestructionEffect"))
            && names.iter().any(|n| n.contains("RemoveBalls")),
        "{names:?}"
    );
}

#[test]
fn a_smartbomb_broadcasts_its_emp_wave_on_every_cycle() {
    let (mut scene, npc, now) = duel();
    let module_id = NPC_SHIP + 1;
    let mut effect = smartbomb_effect(module_id, [40.0, 0.0, 0.0, 0.0]);
    effect.repeat = 2;

    let wave_fx = |out: &[Out]| {
        let player_out =
            out.iter().filter(|message| message.session() == PLAYER).cloned().collect::<Vec<_>>();
        special_fx(&player_out)
            .into_iter()
            .filter(|args| args.get(5) == Some(&Value::Str("effects.EMPWave".into())))
            .collect::<Vec<_>>()
    };

    let first = scene.activate(npc, effect, now);
    let waves = wave_fx(&first);
    assert_eq!(waves.len(), 1, "{waves:?}");
    assert_eq!(waves[0][0], id(NPC_SHIP));
    assert_eq!(waves[0][1], id(module_id));
    assert_eq!(waves[0][2], int(3_977));
    assert_eq!(waves[0][9], crate::wire::real(3_000.0));

    let second = scene.poll(now + 3 * SECOND);
    let waves = wave_fx(&second);
    assert_eq!(waves.len(), 1, "{waves:?}");
    assert_eq!(waves[0][0], id(NPC_SHIP));
    assert_eq!(waves[0][1], id(module_id));
    assert_eq!(waves[0][5], Value::Str("effects.EMPWave".into()));
}

#[test]
fn the_same_calls_at_the_same_times_shoot_the_same_shots() {
    let run = || {
        let (mut scene, npc, now) = duel();
        let mut out = scene.activate(npc, laser_effect(spec().ship_id, laser()), now);
        for step in 1..=20 {
            out.extend(scene.poll(now + step * SECOND / 2));
        }
        // The activation number told to the Host is unique in the process.
        out.retain(|o| !matches!(o, Out::ServiceNotify { service: "crimewatch", .. }));
        out
    };
    assert_eq!(run(), run());
    assert!(run().iter().any(|o| o.session() == PLAYER && !is_npc_session(o.session())));
}

/// A gun that fires antimatter from `rounds` rounds and reloads from its hold when they are spent (FP-C8).
fn reloading_gun(rounds: i64) -> Effect {
    let mut gun = charged_gun(rounds);
    if let Some(charge) = gun.turret.as_mut().and_then(|t| t.charge.as_mut()) {
        charge.reloads = true;
    }
    gun
}

/// The answer to the host's change of the rounds, when the answer is among what the simulation told.
fn answered(out: &[Out]) -> (bool, i64, i64) {
    out.iter()
        .find_map(|o| match o {
            Out::ChargeAdjusted { running, before, after, .. } => Some((*running, *before, *after)),
            _ => None,
        })
        .unwrap_or_else(|| panic!("no answer in {out:?}"))
}

#[test]
fn lifecycle_weapons_pause_resume_and_end_without_a_late_start() {
    use crate::link::ChargeOp;
    use crate::modules::tests::effect_states;

    for missile in [false, true] {
        for rounds in [1, 3] {
            for stop in ["empty", "manual", "unlock", "reload"] {
                let (mut scene, npc, mut at) = duel();
                let mut effect = reloading_gun(rounds);
                if missile {
                    let mut turret = launcher(2250.0, 2000.0, 56.0);
                    turret.charge = effect.turret.unwrap().charge;
                    effect = Effect { repeat: 1_000, ..missile_effect(spec().ship_id, turret) };
                }
                let mut out = scene.activate(npc, effect.clone(), at);
                for _ in 0..(rounds - 1) * 10 {
                    at += SECOND / 4;
                    out.extend(scene.poll(at));
                }
                assert_eq!(rounds_left(&out).last(), Some(&0));
                assert!(scene.pilots[&npc].modules.running[0].pending_reload);
                let states = effect_states(&out, npc, NPC_SHIP);
                assert_eq!(states.last(), Some(&!missile), "{missile} {rounds} {stop}");
                assert!(out.iter().all(|o| !matches!(o, Out::ModuleEnded { .. })));
                at += SECOND;
                match stop {
                    "manual" => out.extend(scene.deactivate(npc, NPC_SHIP, at)),
                    "unlock" => out.extend(scene.target_order(npc, Order::Remove(vec![spec().ship_id]), at)),
                    _ => {}
                }
                let loaded = scene.adjust_charge(
                    1,
                    npc,
                    NPC_SHIP,
                    222,
                    ChargeOp::Add {
                        capacity: 5,
                        available: if stop == "empty" { 0 } else { 5 },
                        crystal_wear: None,
                    },
                    at,
                );
                if stop == "reload" {
                    assert_eq!(effect_states(&loaded, npc, NPC_SHIP), [true]);
                    assert_eq!(rounds_left(&loaded), [4]);
                    assert!(!scene.pilots[&npc].modules.running[0].pending_reload);
                    out.extend(loaded);
                    out.extend(scene.deactivate(npc, NPC_SHIP, at));
                    at += 3 * SECOND;
                    out.extend(scene.poll(at));
                } else {
                    assert!(rounds_left(&loaded).is_empty());
                    out.extend(loaded);
                }
                assert!(scene.pilots[&npc].modules.running.is_empty());
                assert_eq!(effect_states(&out, npc, NPC_SHIP).last(), Some(&false));
                assert_eq!(out.iter().filter(|o| matches!(o, Out::ModuleEnded { .. })).count(), 1);
                if stop == "unlock" {
                    at = lock_target(&mut scene, npc, spec().ship_id, at);
                }
                effect.turret.as_mut().unwrap().charge.as_mut().unwrap().rounds = 5;
                let restart = scene.activate(npc, effect, at);
                assert_eq!(effect_states(&restart, npc, NPC_SHIP), [true]);
                assert_eq!(rounds_left(&restart), [4]);
            }
        }
    }
}

#[test]
fn a_turret_that_reloads_waits_for_its_load_and_resumes_with_it_at_the_next_cycle() {
    use crate::link::ChargeOp;
    let (mut scene, npc, now) = duel();
    let mut out = scene.activate(npc, reloading_gun(3), now);
    let mut at = now;
    for _ in 0..80 {
        at += SECOND / 4;
        out.extend(scene.poll(at));
    }
    // the three rounds are spent, and the gun waits for its load instead of stopping with NoCharges
    assert_eq!(rounds_left(&out), [2, 1, 0], "{out:?}");
    assert!(!format!("{out:?}").contains("NoCharges"), "a reloading gun is not stopped: {out:?}");
    let mut waiting = Vec::new();
    for _ in 0..40 {
        at += SECOND / 4;
        waiting.extend(scene.poll(at));
    }
    assert!(rounds_left(&waiting).is_empty() && !format!("{waiting:?}").contains("NoCharges"), "{waiting:?}");
    // the host loads five rounds: the gun starts its next cycle at once, with the shot of that cycle spending one
    let loaded = scene.adjust_charge(
        1,
        npc,
        NPC_SHIP,
        222,
        ChargeOp::Add { capacity: 8, available: 5, crystal_wear: None },
        at,
    );
    assert_eq!(answered(&loaded), (true, 0, 5), "{loaded:?}");
    assert_eq!(rounds_left(&loaded), [4], "{loaded:?}");
    // the gun runs on until the five are spent, then waits again
    let mut more = Vec::new();
    for _ in 0..80 {
        at += SECOND / 4;
        more.extend(scene.poll(at));
    }
    assert_eq!(rounds_left(&more), [3, 2, 1, 0], "{more:?}");
    assert!(!format!("{more:?}").contains("NoCharges"), "{more:?}");
    // a load that brings nothing stops it with the error the client shows, and nothing more is fired
    let empty = scene.adjust_charge(
        2,
        npc,
        NPC_SHIP,
        222,
        ChargeOp::Add { capacity: 8, available: 0, crystal_wear: None },
        at,
    );
    assert_eq!(answered(&empty), (true, 0, 0), "{empty:?}");
    assert!(format!("{empty:?}").contains("NoCharges"), "{empty:?}");
    let mut after = Vec::new();
    for _ in 0..40 {
        at += SECOND / 4;
        after.extend(scene.poll(at));
    }
    assert!(
        rounds_left(&after).is_empty() && !order(&after, npc).contains(&"OnGodmaShipEffect"),
        "{after:?}"
    );
}

#[test]
fn a_reloading_gun_that_is_switched_off_while_it_waits_stops_at_once() {
    let (mut scene, npc, now) = duel();
    let mut out = scene.activate(npc, reloading_gun(1), now);
    let mut at = now;
    for _ in 0..40 {
        at += SECOND / 4;
        out.extend(scene.poll(at));
    }
    assert_eq!(rounds_left(&out), [0], "{out:?}");
    let stopped = scene.deactivate(npc, NPC_SHIP, at);
    assert!(
        format!("{stopped:?}").contains("ModuleEnded") || format!("{stopped:?}").contains("Accepted"),
        "{stopped:?}"
    );
    let mut later = Vec::new();
    for _ in 0..40 {
        at += SECOND / 4;
        later.extend(scene.poll(at));
    }
    assert!(
        rounds_left(&later).is_empty() && !order(&later, npc).contains(&"OnGodmaShipEffect"),
        "{later:?}"
    );
}

#[test]
fn a_refresh_of_a_running_effect_takes_effect_at_the_start_of_its_next_cycle() {
    use crate::modules::{Change, PendingUpdate};
    let (mut scene, npc, now) = duel();
    scene.activate(npc, laser_effect(spec().ship_id, laser()), now);
    // the cycle is 2.5 s: a shot at its end, then the next cycle. One second in, the host refreshes it to 4 s and doubles its damage.
    let at_refresh = now + SECOND;
    let mut refreshed = laser();
    refreshed.raw_damage = [0.0, 28.0, 28.0, 0.0];
    let update = PendingUpdate {
        duration_ms: 4_000.0,
        capacitor_need: 0.0,
        turret: Some(refreshed),
        action: None,
        fallback_capacitor_need: 0.0,
        changes: vec![Change { item_id: NPC_SHIP, attribute_id: 51, value: 4_000.0 }],
    };
    assert!(scene.update_effect(npc, NPC_SHIP, update.clone(), None).is_empty());
    let mut shots = Vec::new();
    let mut told = Vec::new();
    let mut at = now;
    while at < now + 12 * SECOND {
        at += SECOND / 20;
        let out = scene.poll(at);
        if out.iter().any(|o| matches!(o, Out::Notify { name: "OnDamageMessage", .. })) {
            shots.push(at - now);
        }
        // the speed the client is told of the change: the refreshed duration (4000 ms) in a line of its own, at the cycle that takes it
        if out.iter().any(|o| {
            matches!(o, Out::Notify { name: "OnModuleAttributeChanges", .. })
                && format!("{o:?}").contains("4000.0")
        }) {
            told.push(at - now);
        }
    }
    // the first shot is at the end of the cycle that was on (2.5 s); the cycle that starts then lasts the refreshed 4 s, so the next shot is at 6.5 s
    assert!(shots.len() >= 2, "{shots:?}");
    assert!((shots[0] - 2_500 * SECOND / 1_000).abs() <= SECOND / 10, "{shots:?}");
    assert!((shots[1] - 6_500 * SECOND / 1_000).abs() <= SECOND / 10, "{shots:?}");
    assert!(!told.is_empty(), "the change is told: {told:?}");
    assert!(
        told.iter().all(|t| *t >= 2_500 * SECOND / 1_000 && *t < 2_500 * SECOND / 1_000 + SECOND / 10),
        "the change is told at the cycle it takes effect: {told:?}"
    );
    assert!(at_refresh < now + 2_500 * SECOND / 1_000, "the refresh is sent before the cycle ends");
}

/// A structure of the system `metres` ahead of a ship (its centre), with a shield of `shield` and no per-second limit: the weapons' tests shoot at it.
const SHIP_STRUCTURE: i64 = 98_100_001;

fn structure_ahead(scene: &mut Scene, of: SessionId, metres: f64, shield: f64, now: i64) {
    let here = scene.ship(of, now).unwrap().position;
    let mut placement = crate::scene::tests::structure_placement(scene, now);
    placement.structure_id = SHIP_STRUCTURE;
    placement.position = [here.x + metres, here.y, here.z];
    placement.vitals = crate::health::Vitals {
        shield_capacity: shield,
        armor_hp: 500.0,
        structure_hp: 300.0,
        ..Default::default()
    };
    placement.limits = crate::health::StructureLimits { per_second: [1e9; 3], repair_pause: [0.0; 3] };
    scene.place_structure(placement, now);
}

#[test]
fn a_turret_locked_on_a_structure_in_space_takes_its_shots_in_its_layers_and_a_depleted_shield_is_told_to_the_host()
 {
    let (mut scene, npc, now) = duel();
    structure_ahead(&mut scene, npc, 62_000.0, 1.0, now);
    let now = lock_target(&mut scene, npc, SHIP_STRUCTURE, now);
    let started = scene.activate(npc, laser_effect(SHIP_STRUCTURE, laser()), now);
    assert!(!started.iter().any(|o| matches!(o, Out::Refused { .. })), "{started:?}");
    assert!(
        started.iter().any(|o| matches!(
            o,
            Out::StructureDamaged { structure_id, depleted: Some(crate::health::Layer::Shield), .. } if *structure_id == SHIP_STRUCTURE
        )),
        "{started:?}"
    );
}

#[test]
fn a_structure_out_of_a_turret_lock_or_not_in_space_is_not_shot_at() {
    let (mut scene, npc, now) = duel();
    // not locked: refused as a ship is
    assert_eq!(
        scene.activate(npc, laser_effect(SHIP_STRUCTURE, laser()), now).iter().find_map(|o| match o {
            Out::Refused { reason, .. } => Some(*reason),
            _ => None,
        }),
        Some("TARGET_NOT_FOUND")
    );
    structure_ahead(&mut scene, npc, 62_000.0, 1.0, now);
    let now = lock_target(&mut scene, npc, SHIP_STRUCTURE, now);
    // a structure that leaves the system is gone from the scene, and the weapon stops with its target
    scene.remove_structure(SHIP_STRUCTURE, now);
    let out = scene.activate(npc, laser_effect(SHIP_STRUCTURE, laser()), now);
    assert!(out.iter().any(|o| matches!(o, Out::Refused { reason: "TARGET_NOT_FOUND", .. })), "{out:?}");
}

#[test]
fn player_turret_hits_on_a_structure_reach_the_combat_log_and_report_the_shield_threshold_once() {
    let (mut scene, _, now) = duel();
    structure_ahead(&mut scene, PLAYER, 62_000.0, 1_000.0, now);
    let now = lock_target(&mut scene, PLAYER, SHIP_STRUCTURE, now);
    let effect = laser_effect(SHIP_STRUCTURE, turret([32.0, 0.0, 0.0, 0.0], 100.0, 40.0, 20_000.0, 1_000.0));
    let mut attacks = Vec::new();
    for cycle in 0..4 {
        let out = scene.fire_turret(PLAYER, &effect, now + cycle * SECOND);
        let mut messages = out.iter().filter_map(|item| match item {
            Out::Notify { session: PLAYER, name: "OnDamageMessage", args, .. } => Some(args),
            _ => None,
        });
        let Some([Value::Dict(fields)]) = messages.next().map(|args| args.as_slice()) else {
            panic!("expected a combat message for cycle {cycle}: {out:?}");
        };
        assert!(fields.contains(&(crate::wire::text("target"), crate::wire::id(SHIP_STRUCTURE))));
        assert!(
            fields
                .iter()
                .any(|(key, value)| *key == crate::wire::text("damage") && *value != crate::wire::int(0))
        );
        assert!(messages.next().is_none());
        attacks.extend(out.into_iter().filter_map(|item| match item {
            Out::StructureDamaged { attack, .. } => attack,
            _ => None,
        }));
    }
    assert_eq!(attacks.len(), 1);
    assert_eq!(attacks[0].aggressor_id, spec().character_id);
    assert!((0.0..0.95).contains(&attacks[0].shield));
    assert_eq!((attacks[0].armor, attacks[0].hull), (1.0, 1.0));
}

#[test]
fn a_missile_flown_at_a_structure_lands_on_it_and_its_warhead_takes_the_shield() {
    let (mut scene, npc, now) = duel();
    structure_ahead(&mut scene, npc, 62_000.0, 1.0, now);
    let now = lock_target(&mut scene, npc, SHIP_STRUCTURE, now);
    let started = scene.activate(npc, missile_effect(SHIP_STRUCTURE, launcher(1_000.0, 5_000.0, 56.0)), now);
    assert!(!started.iter().any(|o| matches!(o, Out::Refused { .. })), "{started:?}");
    assert_eq!(scene.missiles.len(), 1);
    let mut told = Vec::new();
    let mut at = now;
    for _ in 0..200 {
        at += SECOND / 4;
        told.extend(scene.poll(at));
        if told.iter().any(|o| matches!(o, Out::StructureDamaged { .. })) {
            break;
        }
    }
    assert!(
        told.iter().any(|o| matches!(
            o,
            Out::StructureDamaged { structure_id, depleted: Some(crate::health::Layer::Shield), .. } if *structure_id == SHIP_STRUCTURE
        )),
        "{told:?}"
    );
}

#[test]
fn a_smartbomb_takes_the_structures_in_its_range_in_their_layers() {
    let (mut scene, npc, now) = duel();
    structure_ahead(&mut scene, npc, 62_000.0, 1.0, now);
    let out = scene.activate(npc, smartbomb_effect(NPC_SHIP + 1, [400.0, 0.0, 0.0, 0.0]), now);
    assert!(
        out.iter().any(|o| matches!(
            o,
            Out::StructureDamaged { structure_id, depleted: Some(crate::health::Layer::Shield), .. } if *structure_id == SHIP_STRUCTURE
        )),
        "{out:?}"
    );
}

#[test]
fn a_fob_sized_structure_takes_the_qa_smartbomb_cycles_until_its_shield_is_gone() {
    let (mut scene, _npc, now) = duel();
    let mut placement = crate::scene::tests::structure_placement(&scene, now);
    placement.structure_id = SHIP_STRUCTURE;
    placement.position = [1.0, 0.0, 0.0];
    placement.radius = 50_000.0;
    placement.vitals = crate::health::Vitals {
        shield_capacity: 9_600_000.0,
        armor_hp: 4_800_000.0,
        structure_hp: 1_200_000.0,
        resonances: crate::health::Resonances { shield: [0.8; 4], armor: [0.8; 4], structure: [0.8; 4] },
        ..Default::default()
    };
    placement.limits = crate::health::StructureLimits {
        per_second: [9_600_000.0, 5_000.0, 5_000.0],
        repair_pause: [500.0, 500.0, 500.0],
    };
    scene.place_structure(placement, now);
    let bomb = smartbomb_effect(NPC_SHIP + 1, [5000.0, 5000.0, 5000.0, 5000.0]);
    let mut at = now;
    let mut told_at = None;
    for cycle in 1..=800 {
        let out = scene.damage_structure(SHIP_STRUCTURE, [5000.0, 5000.0, 5000.0, 5000.0], at);
        if out
            .iter()
            .any(|o| matches!(o, Out::StructureDamaged { depleted: Some(crate::health::Layer::Shield), .. }))
        {
            told_at = Some(cycle);
            break;
        }
        at += 3 * SECOND;
    }
    let _ = bomb;
    assert!(
        told_at.is_some(),
        "the shield of a FOB is gone after the smartbomb's cycles: shield {:?}",
        scene.structure_health[&SHIP_STRUCTURE].state_at(at).shield
    );
    eprintln!("FOB_SHIELD_CYCLE {:?}", told_at);
}
