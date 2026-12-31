use std::sync::Arc;

use eve_destiny::Vec3;

use super::*;
use crate::scene::tests::{NOON, STATION, spec, system};
use crate::scene::{Command, Departure};
use crate::ship::Course;
use crate::world::{Body, BodyKind, Detail};

const A: SessionId = 7;
const B: SessionId = 8;
const C: SessionId = 5;
const SECOND: i64 = 10_000_000;
const PLANET: i64 = 40_000_001;

#[test]
fn a_structure_observer_tracks_asteroid_visibility_and_seen_state_separately() {
    let mut scene = watcher();
    let placement = crate::scene::tests::structure_placement(&scene, NOON);
    let structure_id = placement.structure_id;
    scene.place_structure(placement, NOON);
    scene.control_structure(A, scene.solar_system_id(), structure_id, spec().character_id, true, 1, NOON);
    scene.bind(A, NOON);
    let asteroid_id = 1_050_000_000_001;
    let position = scene.structure_body(structure_id).unwrap().position;
    let added = scene.place_asteroid(
        crate::wreck::Asteroid {
            id: asteroid_id,
            type_id: 1230,
            group_id: 450,
            category_id: 25,
            name: "Veldspar".into(),
            graphic_id: None,
            position,
            direction: Vec3::new(0.0, 0.0, 1.0),
            radius: 100.0,
            units_remaining: 100,
        },
        NOON,
    );
    assert!(added.iter().any(|out| matches!(out, Out::Notify { session: A, .. })));
    assert!(scene.sees_asteroid(A, asteroid_id));
    assert_eq!(scene.asteroids_in_view(A).iter().map(|rock| rock.id).collect::<Vec<_>>(), [asteroid_id]);
    assert!(!scene.change_asteroid(asteroid_id, 99, NOON).is_empty());

    scene.asteroids.get_mut(&asteroid_id).unwrap().position =
        Vec3::new(crate::visibility::GRID_BOX * 2.0, 0.0, 0.0);
    let removed = scene.reconcile_asteroids(NOON);
    assert!(removed.iter().any(|out| matches!(out, Out::Notify { session: A, .. })));
    assert!(!scene.sees_asteroid(A, asteroid_id));
    assert!(scene.asteroids_in_view(A).is_empty());
    assert!(scene.change_asteroid(asteroid_id, 98, NOON).is_empty());
}

#[test]
fn asteroid_snapshot_reads_only_seen_rocks_in_id_order() {
    let mut scene = watcher();
    let first = 1_050_000_001_000_i64;
    for id in (first..first + 16).rev() {
        scene.asteroids.insert(
            id,
            crate::wreck::Asteroid {
                id,
                type_id: 1230,
                group_id: 450,
                category_id: 25,
                name: "Veldspar".into(),
                graphic_id: None,
                position: Vec3::new(0.0, 0.0, 0.0),
                direction: Vec3::new(0.0, 0.0, 1.0),
                radius: 100.0,
                units_remaining: 100,
            },
        );
    }
    let ids = |scene: &Scene, session| {
        scene.asteroids_in_view(session).iter().map(|rock| rock.id).collect::<Vec<_>>()
    };
    assert!(ids(&scene, A).is_empty());
    assert!(ids(&scene, B).is_empty());

    // Sparse snapshot: map keys and view IDs have the same ascending order.
    // A stale entry does not add a nonexistent rock to the view.
    scene.pilots.get_mut(&A).unwrap().sees_asteroids =
        [first + 8, first + 2, first - 1].into_iter().collect();
    assert_eq!(ids(&scene, A), [first + 2, first + 8]);
    assert!(ids(&scene, B).is_empty());

    // Dense snapshot: the ordered scan has exactly the same membership and order.
    scene.pilots.get_mut(&A).unwrap().sees_asteroids = (first - 1..first + 16).collect();
    assert_eq!(ids(&scene, A), (first..first + 16).collect::<Vec<_>>());

    // Oversized stale sets take the bounded scene scan and still return exactly the known rocks.
    scene.pilots.get_mut(&A).unwrap().sees_asteroids = (first - 100..first + 3).collect();
    assert_eq!(ids(&scene, A), [first, first + 1, first + 2]);
}

fn other_spec() -> crate::ship::ShipSpec {
    let mut other = spec();
    other.ship_id += 4;
    other.character_id += 1;
    other.owner_id += 1;
    other.name = "Second".to_string();
    other
}

/// The system of the tests with a planet far off (for warps).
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
    Scene::new(Arc::new(world))
}

/// A ship in space that has bound the ballpark.
fn watcher() -> Scene {
    let mut scene = scene_with_a_planet();
    scene.undock(A, spec(), STATION, NOON).unwrap();
    scene.bind(A, NOON);
    scene
}

fn both() -> Scene {
    let mut scene = watcher();
    scene.undock(B, other_spec(), STATION, NOON + SECOND).unwrap();
    scene.bind(B, NOON + SECOND);
    scene
}

#[test]
fn tick_perf_fanout_preserves_one_body_and_recipient_order() {
    let scene = both();
    let actions = vec![payload::action(42, "Stop", [id(123)])];
    let expected =
        eve_marshal::encode(&Value::Tuple(payload::destiny_update(actions.clone(), false))).unwrap();
    let out = scene.tell_all(B, actions);
    let [Out::Notify { session: B, args: own, .. }, Out::Notify { session: A, args: watcher, .. }] =
        out.as_slice()
    else {
        panic!("{out:?}")
    };
    assert!(std::ptr::eq(own.as_slice(), watcher.as_slice()));
    let messages = crate::sim::Sim::messages(out);
    let [crate::link::Message::Notify { args: first, .. }, crate::link::Message::Notify { args: second, .. }] =
        messages.as_slice()
    else {
        panic!("{messages:?}")
    };
    assert_eq!(first.as_ptr(), second.as_ptr());
    for (message, recipient) in messages.iter().zip([B, A]) {
        assert!(matches!(message, crate::link::Message::Notify { session_id, name, id_type, args }
            if *session_id == recipient && name == "DoDestinyUpdate" && id_type == "clientID" && args == &expected));
    }
    let own = vec![payload::action(43, "SetSpeedFraction", [id(123), real(0.5)])];
    let watched = vec![payload::action(43, "Stop", [id(123)])];
    assert_eq!(
        crate::sim::Sim::messages(scene.tell_split(B, own.clone(), watched.clone())),
        crate::sim::Sim::messages([Scene::update(B, own), Scene::update(A, watched)])
    );
}

#[test]
fn shared_container_removal_preserves_recipient_and_destiny_order() {
    let mut scene = both();
    let id = 9_988_400_002_948;
    let placed = scene.place_container(A, can_for(A, id, 275.0), NOON + SECOND);
    assert!(placed.iter().any(|message| message.session() == B));
    let removed = scene.remove_wreck(id, 3, NOON + 2 * SECOND);
    assert_eq!(removed.iter().map(Out::session).collect::<Vec<_>>(), vec![A, B]);
    for message in &removed {
        assert_eq!(names(message), ["TerminalPlayDestructionEffect", "RemoveBalls"]);
    }

    let messages = crate::sim::Sim::messages(removed);
    let [crate::link::Message::Notify { args: first, .. }, crate::link::Message::Notify { args: second, .. }] =
        messages.as_slice()
    else {
        panic!("{messages:?}");
    };
    assert_eq!(first, second);
    assert_eq!(first.as_ptr(), second.as_ptr(), "encode identical removal arguments once");
}

#[test]
fn asteroid_arrival_encodes_one_add_ball_for_both_observers() {
    let mut scene = both();
    let id = 9_988_400_002_949;
    let position = scene.pilots[&A].ship.position;
    let placed = scene.place_asteroid(
        crate::wreck::Asteroid {
            id,
            type_id: 1230,
            group_id: 450,
            category_id: 25,
            name: "Veldspar".into(),
            graphic_id: None,
            position,
            direction: Vec3::new(0.0, 0.0, 1.0),
            radius: 50.0,
            units_remaining: 100,
        },
        NOON + SECOND,
    );
    assert_eq!(placed.iter().map(Out::session).collect::<Vec<_>>(), vec![A, B]);
    assert!(placed.iter().all(|message| names(message) == ["AddBalls2"]));
    assert!(scene.sees_asteroid(A, id) && scene.sees_asteroid(B, id));
    let messages = crate::sim::Sim::messages(placed);
    let [crate::link::Message::Notify { args: first, .. }, crate::link::Message::Notify { args: second, .. }] =
        messages.as_slice()
    else {
        panic!("{messages:?}");
    };
    assert_eq!(first, second);
    assert_eq!(first.as_ptr(), second.as_ptr(), "encode the same asteroid arrival just once");
}

#[test]
fn tractored_position_encodes_once_and_follows_the_slim_item_for_each_observer() {
    let mut scene = both();
    let id = 9_988_400_002_949;
    scene.place_container(A, can_for(A, id, 275.0), NOON + SECOND);
    let position = [10.0, 20.0, 30.0];
    let moved = scene.move_tractored_wreck(id, position, false, NOON + 2 * SECOND);
    assert_eq!(moved.iter().map(Out::session).collect::<Vec<_>>(), vec![A, B, A, B]);
    assert_eq!(names(&moved[0]), ["OnSlimItemChange"]);
    assert_eq!(names(&moved[1]), ["OnSlimItemChange"]);
    assert_eq!(names(&moved[2]), ["SetBallPosition"]);
    assert_eq!(names(&moved[3]), ["SetBallPosition"]);
    let messages = crate::sim::Sim::messages(moved);
    let [
        ..,
        crate::link::Message::Notify { args: first, .. },
        crate::link::Message::Notify { args: second, .. },
    ] = messages.as_slice()
    else {
        panic!("{messages:?}");
    };
    assert_eq!(first, second);
    assert_eq!(first.as_ptr(), second.as_ptr(), "encode the same tractor position just once");
    assert_eq!(scene.wreck(id).unwrap().position, Vec3::new(10.0, 20.0, 30.0));
}

fn third_viewer() -> Scene {
    let mut scene = both();
    let mut third = other_spec();
    third.ship_id += 4;
    third.character_id += 1;
    third.owner_id += 1;
    let here = scene.pilots[&A].ship.position;
    let at = NOON + 2 * SECOND;
    scene.enter_in_space(C, third, [here.x, here.y + 3_000.0, here.z], [1.0, 0.0, 0.0], at).unwrap();
    scene.bind(C, at);
    scene
}

fn assert_shared_notification(messages: &[crate::link::Message], indices: [usize; 2]) {
    let [first, second] = indices.map(|index| match &messages[index] {
        crate::link::Message::Notify { args, .. } => args,
        other => panic!("expected a notification, got {other:?}"),
    });
    assert_eq!(first, second);
    assert_eq!(first.as_ptr(), second.as_ptr(), "identical arguments should be encoded once");
}

#[test]
fn jettison_shares_both_updates_without_reordering_the_effects_or_reply() {
    let mut scene = both();
    let id = 9_988_400_002_948;
    let out = scene.place_container(A, can_for(A, id, 275.0), NOON + SECOND);
    assert_eq!(out.iter().map(Out::session).collect::<Vec<_>>(), [A, A, B, B, A]);
    for pair in out[..4].as_chunks::<2>().0 {
        assert_eq!(names(&pair[0]), ["AddBalls2"]);
        assert_eq!(names(&pair[1]), ["OnSpecialFX"]);
        assert_eq!(stamps(&pair[0]), stamps(&pair[1]));
    }
    assert!(
        matches!(out.last(), Some(Out::ContainerPlaced { session: A, container_id, .. }) if *container_id == id)
    );
    let messages = crate::sim::Sim::messages(out);
    assert_shared_notification(&messages, [0, 2]);
    assert_shared_notification(&messages, [1, 3]);
}

#[test]
fn a_jettisoned_container_is_tracked_by_the_bound_structure_observer() {
    let at = NOON + 2 * SECOND;
    let mut scene = both();
    let placement = crate::scene::tests::structure_placement(&scene, at);
    let structure_id = placement.structure_id;
    scene.place_structure(placement, at);
    scene.control_structure(A, scene.solar_system_id(), structure_id, spec().character_id, true, 1, at);
    scene.bind(A, at);
    let position = scene.structure_body(structure_id).unwrap().position;
    scene.pilots.get_mut(&B).unwrap().ship.position =
        Vec3::new(position.x + 100_000.0, position.y + 100_000.0, position.z + 100_000.0);
    scene.reconcile(at);
    assert!(scene.sees_ship(A, B));
    assert!(scene.widowed[&A].bound);
    assert!(scene.controlled_structures[&A].bound);
    assert_eq!(scene.wreck_view_sessions(), [B, A]);

    let id = 9_988_400_002_948;
    let mut can = can_for(B, id, 275.0);
    can.launcher_id = scene.pilots[&B].ship.spec.ship_id;
    let placed = scene.place_container(B, can, at);
    assert_eq!(placed.iter().map(Out::session).collect::<Vec<_>>(), [B, B, A, A, B]);
    for pair in placed[..4].as_chunks::<2>().0 {
        assert_eq!(names(&pair[0]), ["AddBalls2"]);
        assert_eq!(names(&pair[1]), ["OnSpecialFX"]);
        assert_eq!(stamps(&pair[0]), stamps(&pair[1]));
    }
    assert!(
        matches!(placed.last(), Some(Out::ContainerPlaced { session: B, container_id, .. }) if *container_id == id)
    );
    assert!(scene.sees_wreck(A, id));
    assert!(scene.sees_wreck(B, id));

    let filled = scene.change_wreck(id, Some(false), None, at);
    assert_eq!(filled.iter().map(Out::session).collect::<Vec<_>>(), [B, A]);
    assert!(filled.iter().all(|out| names(out) == ["OnSlimItemChange"]));
    assert_eq!(stamps(&filled[0]), stamps(&placed[0]));
    assert_eq!(stamps(&filled[1]), stamps(&placed[2]));
    assert_eq!(stamps(&filled[0]), stamps(&filled[1]));
    let messages = crate::sim::Sim::messages(filled);
    assert_shared_notification(&messages, [0, 1]);
    assert!(scene.reconcile_wrecks(at + SECOND).is_empty());

    let removed = scene.remove_wreck(id, 0, at + 2 * SECOND);
    assert_eq!(removed.iter().map(Out::session).collect::<Vec<_>>(), [B, A]);
    assert!(removed.iter().all(|out| names(out) == ["RemoveBalls"]));
    assert!(!scene.sees_wreck(A, id));
    assert!(!scene.sees_wreck(B, id));
}

#[test]
fn wreck_view_sessions_preserve_order_and_one_view_per_bound_session() {
    let mut scene = both();
    let widow_session = 900;
    scene.widowed.insert(A, crate::scene::Widow { bound: true, ..Default::default() });
    scene.widowed.insert(widow_session, crate::scene::Widow { bound: true, ..Default::default() });
    scene.controlled_structures.insert(
        A,
        crate::scene::ControlledStructureObserver {
            structure_id: 60_000_001,
            character_id: 1,
            previous_ship: None,
            needs_initial_ballpark: false,
            bound: true,
            sees: Default::default(),
            sees_wrecks: Default::default(),
            sees_abyssal_traces: Default::default(),
            sees_asteroids: Default::default(),
        },
    );
    assert_eq!(scene.wreck_view_sessions(), [A, B, widow_session]);
    scene.pilots.get_mut(&A).unwrap().bound = false;
    assert_eq!(scene.wreck_view_sessions(), [B, A, widow_session]);
    scene.controlled_structures.get_mut(&A).unwrap().bound = false;
    assert_eq!(scene.wreck_view_sessions(), [B, A, widow_session]);
    scene.widowed.get_mut(&A).unwrap().bound = false;
    assert_eq!(scene.wreck_view_sessions(), [B, widow_session]);
}

#[test]
fn mining_depletion_shares_ore_notices_skips_the_miner_and_keeps_entry_order() {
    let mut scene = third_viewer();
    let id = 9_988_400_002_949;
    let position = scene.pilots[&A].ship.position;
    let at = NOON + 2 * SECOND;
    scene.place_asteroid(
        crate::wreck::Asteroid {
            id,
            type_id: 1230,
            group_id: 450,
            category_id: 25,
            name: "Veldspar".into(),
            graphic_id: None,
            position,
            direction: Vec3::new(0.0, 0.0, 1.0),
            radius: 50.0,
            units_remaining: 100,
        },
        at,
    );
    let out = scene.apply_mining_stock(id, 90, 10, Some(A), at);
    assert_eq!(out.iter().map(Out::session).collect::<Vec<_>>(), [B, C, A, B, C]);
    for notice in &out[..2] {
        assert!(matches!(notice, Out::Notify { name: "OnOreMinedByOther", id_type: "charid", args, .. }
            if args.as_slice() == [crate::wire::id(id), crate::wire::int(10)]));
    }
    assert!(out[2..].iter().all(|message| names(message) == ["OnSlimItemChange"]));
    assert_eq!(scene.asteroids[&id].units_remaining, 90);
    assert_shared_notification(&crate::sim::Sim::messages(out), [0, 1]);
}

#[test]
fn container_rename_shares_location_labels_except_to_owner_then_sends_slim_items() {
    let mut scene = third_viewer();
    let id = 9_988_400_002_948;
    let at = NOON + 2 * SECOND;
    scene.place_container(A, can_for(A, id, 275.0), at);
    let out = scene.rename_container(id, "Salvage Can", at + SECOND);
    assert_eq!(out.iter().map(Out::session).collect::<Vec<_>>(), [B, C, A, B, C]);
    for notice in &out[..2] {
        assert!(matches!(notice, Out::Notify { name: "OnCfgDataChanged", id_type: "clientID", args, .. }
            if matches!(args.as_slice(), [Value::Str(table), Value::List(columns)] if table == "evelocations"
                && columns[0] == crate::wire::id(id) && columns[1] == crate::wire::slim_name("Salvage Can"))));
    }
    assert!(out[2..].iter().all(|message| names(message) == ["OnSlimItemChange"]));
    assert_shared_notification(&crate::sim::Sim::messages(out), [0, 1]);
}

#[test]
fn tick_perf_visibility_matches_full_reconciliation_through_warp() {
    use super::view_changes::{OBJECT_CHECKS, SHIP_CHECKS};
    let at = NOON + 2 * SECOND;
    let setup = || {
        let mut scene = both();
        for (i, x) in [(10, 20_000_000.0), (11, 5e12)] {
            let mut ship = spec();
            ship.ship_id += i;
            ship.character_id += i;
            let session = B + i as u64;
            scene.enter_in_space(session, ship, [x, 0.0, 0.0], [1.0, 0.0, 0.0], at).unwrap();
            scene.bind(session, at);
        }
        scene.place_container(A, can_for(A, 200, 100.0), at);
        scene.place_asteroid(
            crate::wreck::Asteroid {
                id: 201,
                type_id: 1230,
                group_id: 450,
                category_id: 25,
                name: String::new(),
                graphic_id: None,
                position: scene.pilots[&A].ship.position,
                direction: Vec3::new(1.0, 0.0, 0.0),
                radius: 100.0,
                units_remaining: 1,
            },
            at,
        );
        scene.poll(at);
        scene
    };
    let (mut scene, mut full) = (setup(), setup());
    OBJECT_CHECKS.set(0);
    assert!(scene.reconcile_asteroids(at).is_empty());
    assert!(scene.reconcile_wrecks(at).is_empty());
    assert_eq!(OBJECT_CHECKS.get(), 0);
    let mut replacement = scene.wreck(200).unwrap().clone();
    replacement.position = scene.pilots[&(B + 10)].ship.position;
    assert_eq!(scene.place_wreck(replacement.clone(), at), full.place_wreck(replacement, at));
    full.wreck_views.observers.clear();
    let removed = scene.reconcile_wrecks(at);
    assert_eq!(removed, full.reconcile_wrecks(at));
    assert_eq!(removed.iter().map(recipient).collect::<Vec<_>>(), [A, B]);
    assert!(scene.pilots[&B].sees_asteroids.contains(&201));
    for s in [&mut scene, &mut full] {
        s.command(B, Command::WarpTo { target_id: PLANET, range: 0.0 }, at);
    }
    let (mut partial_checks, mut full_checks) = (0, 0);
    for tick in 1..=90 {
        let now = at + tick * SECOND;
        SHIP_CHECKS.set(0);
        let actual = scene.poll(now);
        partial_checks += SHIP_CHECKS.get();
        full.ship_points.clear();
        full.asteroid_views.observers.clear();
        full.wreck_views.observers.clear();
        SHIP_CHECKS.set(0);
        assert_eq!(actual, full.poll(now), "notifications at tick {tick}");
        full_checks += SHIP_CHECKS.get();
    }
    assert!(!scene.pilots[&B].sees.contains(&A));
    assert!(!scene.pilots[&B].sees_wrecks.contains(&200));
    assert!(!scene.pilots[&B].sees_asteroids.contains(&201));
    eprintln!("Ship visibility comparisons: {partial_checks} incremental, {full_checks} exhaustive");
    assert!(partial_checks < full_checks, "{partial_checks} vs {full_checks}");
}

#[test]
fn tick_perf_grid_crossing_only_checks_existing_and_potentially_visible_ships() {
    use super::view_changes::SHIP_CHECKS;
    let at = NOON + 2 * SECOND;
    let start = Vec3::new(10_000.0, 0.0, 0.0);
    let destination = Vec3::new(100_010_000.0, 0.0, 0.0);
    let setup = |dense: bool, warp: bool| {
        let mut scene = scene_with_a_planet();
        for (session, offset, position) in [(A, 0, start), (B, 1, start), (C, 2, destination)]
            .into_iter()
            .chain((0..if dense { 60 } else { 160 }).map(|i| {
                let position = if dense { start } else { Vec3::new(1e9 + i as f64 * 1e8, 0.0, 0.0) };
                (100 + i, i as i64 + 10, position)
            }))
        {
            let mut ship = spec();
            ship.ship_id += offset;
            ship.character_id += offset;
            scene
                .enter_in_space(
                    session,
                    ship,
                    [position.x + offset as f64 * 1000.0, position.y, position.z],
                    [1.0, 0.0, 0.0],
                    at,
                )
                .unwrap();
            scene.bind(session, at);
        }
        // An otherwise nearby subject must not be introduced when cloaked.
        let mut hidden = spec();
        hidden.ship_id += 3;
        hidden.character_id += 3;
        scene.enter_in_space(C + 1, hidden, [destination.x + 3000.0, 0.0, 0.0], [1.0, 0.0, 0.0], at).unwrap();
        scene.bind(C + 1, at);
        scene.pilots.get_mut(&(C + 1)).unwrap().cloak = CloakState::Cloaked;
        if warp {
            let mut traveler = spec();
            traveler.ship_id += 4;
            traveler.character_id += 4;
            let position = Vec3::new(destination.x + 20_000_000.0, 0.0, 0.0);
            // The subject is outside the destination grid but inside its warp envelope.
            scene.enter_in_space(B + 1, traveler, [position.x, 0.0, 0.0], [1.0, 0.0, 0.0], at).unwrap();
            scene.bind(B + 1, at);
            let pilot = scene.pilots.get_mut(&(B + 1)).unwrap();
            pilot.flight =
                Some(crate::flight::Flight::begin_gate(at, Vec3::new(4e9, 0.0, 0.0), &mut pilot.ship));
        }
        scene.reconcile(at);
        scene
    };
    for (dense, warp) in [(false, false), (true, false), (false, true)] {
        let (mut candidate, mut baseline) = (setup(dense, warp), setup(dense, warp));
        assert!(candidate.pilots[&A].sees.contains(&B));
        let (mut candidate_checks, mut baseline_checks) = (0, 0);
        let (mut candidate_time, mut baseline_time) = (std::time::Duration::ZERO, std::time::Duration::ZERO);
        for tick in 0..9 {
            let position = if tick % 2 == 0 { destination } else { start };
            let now = at + (tick as i64 + 1) * SECOND;
            for scene in [&mut candidate, &mut baseline] {
                scene.pilots.get_mut(&A).unwrap().ship.position = position;
                // Also move sixteen isolated pilots across their respective grid boundaries.
                for i in 0..if dense { 0 } else { 16 } {
                    let x = 1e9 + i as f64 * 1e8 + if tick % 2 == 0 { 40e6 } else { 0.0 };
                    scene.pilots.get_mut(&(100 + i)).unwrap().ship.position = Vec3::new(x, 0.0, 0.0);
                }
            }
            let mut measure = |scene: &mut Scene, incremental: bool| {
                SHIP_CHECKS.set(0);
                let begin = std::time::Instant::now();
                let out = scene.reconcile_with_moving_filter(now, incremental);
                if incremental {
                    candidate_time += begin.elapsed();
                    candidate_checks += SHIP_CHECKS.get();
                } else {
                    baseline_time += begin.elapsed();
                    baseline_checks += SHIP_CHECKS.get();
                }
                out
            };
            let (actual, expected) = if tick % 2 == 0 {
                let expected = measure(&mut baseline, false);
                (measure(&mut candidate, true), expected)
            } else {
                let actual = measure(&mut candidate, true);
                (actual, measure(&mut baseline, false))
            };
            assert!(!expected.is_empty());
            assert_eq!(actual, expected, "notifications at crossing {tick}");
            for session in candidate.in_entry_order() {
                assert_eq!(candidate.pilots[&session].sees, baseline.pilots[&session].sees);
            }
            assert!(!candidate.pilots[&A].sees.contains(&(C + 1)));
            if warp {
                assert_eq!(candidate.pilots[&A].sees.contains(&(B + 1)), tick % 2 == 0);
            }
        }
        assert!(!candidate.pilots[&A].sees.contains(&B));
        assert!(candidate.pilots[&A].sees.contains(&C));
        eprintln!(
            "Grid crossings (dense={dense}, warp={warp}): {candidate_checks} incremental vs {baseline_checks} baseline; {candidate_time:?} vs {baseline_time:?}"
        );
        if dense {
            assert!(candidate_checks <= baseline_checks);
        } else {
            assert!(candidate_checks < baseline_checks / 2, "{candidate_checks} vs {baseline_checks}");
        }
    }
}

fn names(out: &Out) -> Vec<String> {
    let Out::Notify { args, .. } = out else { return Vec::new() };
    let Some(Value::List(actions)) = args.first() else { return Vec::new() };
    actions
        .iter()
        .map(|a| {
            let Value::Tuple(pair) = a else { panic!("{a:?}") };
            let Value::Tuple(inner) = &pair[1] else { panic!("{:?}", pair[1]) };
            let Value::Str(name) = &inner[0] else { panic!("{:?}", inner[0]) };
            name.to_string()
        })
        .collect()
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

fn recipient(out: &Out) -> SessionId {
    match out {
        Out::Notify { session, .. } | Out::Accepted { session, .. } => *session,
        other => panic!("{other:?}"),
    }
}

/// The bytes of the ball buffer of the `SetState` an update carries.
fn state_buffer(out: &Out) -> Vec<u8> {
    let Out::Notify { args, .. } = out else { panic!("{out:?}") };
    let Some(Value::List(actions)) = args.first() else { panic!("{out:?}") };
    let Value::Tuple(pair) = &actions[0] else { panic!() };
    let Value::Tuple(inner) = &pair[1] else { panic!() };
    let Value::Tuple(arguments) = &inner[1] else { panic!() };
    let Value::Object { args, .. } = &arguments[0] else { panic!("{:?}", arguments[0]) };
    let Value::Dict(fields) = &**args else { panic!() };
    let (_, buffer) = fields.iter().find(|(k, _)| matches!(k, Value::Str(s) if s == "state")).unwrap();
    let Value::Buffer(bytes) = buffer else { panic!("{buffer:?}") };
    bytes.to_vec()
}

fn holds_ball_of(buffer: &[u8], ship_id: i64) -> bool {
    let needle = ship_id.to_le_bytes();
    buffer.windows(8).any(|w| w == needle)
}

/// How many slim items an `AddBalls2` of an update carries, and the ids of their ships.
pub(crate) fn added_ships(out: &Out) -> Vec<i64> {
    let Out::Notify { args, .. } = out else { panic!("{out:?}") };
    let Some(Value::List(actions)) = args.first() else { panic!("{out:?}") };
    let Value::Tuple(pair) = &actions[0] else { panic!() };
    let Value::Tuple(mut inner) = pair[1].clone() else { panic!() };
    if matches!(&inner[0], Value::Str(name) if name == "PackagedAction") {
        let Value::Buffer(bytes) = &inner[1] else { panic!() };
        let Value::Tuple(unpacked) = eve_marshal::decode_exact(bytes).expect("the package decodes") else {
            panic!("the package is a tuple of actions")
        };
        let Value::Tuple(action_pair) = &unpacked[0] else { panic!() };
        let Value::Tuple(add) = &action_pair[1] else { panic!() };
        inner = add.clone();
    }
    let Value::Tuple(arguments) = &inner[1] else { panic!() };
    let Value::Tuple(added) = &arguments[0] else { panic!() };
    let Value::List(extras) = &added[1] else { panic!() };
    extras
        .iter()
        .map(|extra| {
            let Value::Tuple(entry) = extra else { panic!() };
            let Value::Dict(slim) = &entry[0] else { panic!() };
            let (_, item) = slim.iter().find(|(k, _)| matches!(k, Value::Str(s) if s == "itemID")).unwrap();
            match item {
                Value::Int(n) | Value::Long(n) => *n,
                other => panic!("{other:?}"),
            }
        })
        .collect()
}

/// The slim items in a `SetState`, in the same order as the view was built.
fn state_slims(out: &Out) -> &[Value] {
    let Out::Notify { args, .. } = out else { panic!("{out:?}") };
    let Some(Value::List(actions)) = args.first() else { panic!("{out:?}") };
    let state = actions
        .iter()
        .find_map(|action| {
            let Value::Tuple(pair) = action else { return None };
            let Value::Tuple(inner) = &pair[1] else { return None };
            matches!(&inner[0], Value::Str(name) if name == "SetState").then_some(&inner[1])
        })
        .expect("the update contains SetState");
    let Value::Tuple(arguments) = state else { panic!("{state:?}") };
    let Value::Object { args, .. } = &arguments[0] else { panic!("{:?}", arguments[0]) };
    let Value::Dict(fields) = &**args else { panic!() };
    let (_, Value::List(slims)) = fields
        .iter()
        .find(|(key, _)| matches!(key, Value::Str(name) if name == "slims"))
        .expect("SetState carries slims")
    else {
        panic!()
    };
    slims
}

/// The ship slims in a `SetState`, in the same order as the view was built.
fn state_ship_ids(out: &Out) -> Vec<i64> {
    state_slims(out)
        .iter()
        .filter_map(|slim| {
            let Value::Object { args, .. } = slim else { return None };
            let Value::Dict(fields) = &**args else { return None };
            let item_id = fields.iter().find_map(|(key, value)| {
                matches!(key, Value::Str(name) if name == "itemID").then(|| match value {
                    Value::Int(id) | Value::Long(id) => *id,
                    _ => panic!("{value:?}"),
                })
            })?;
            let category_id = fields.iter().find_map(|(key, value)| {
                matches!(key, Value::Str(name) if name == "categoryID").then(|| match value {
                    Value::Int(id) => *id,
                    _ => panic!("{value:?}"),
                })
            });
            (category_id == Some(6)).then_some(item_id)
        })
        .collect()
}

#[test]
fn a_ship_that_undocks_is_shown_to_the_bound_pilot_before_its_movement_prime() {
    let mut scene = watcher();
    let told = scene.undock(B, other_spec(), STATION, NOON + SECOND).unwrap();
    assert_eq!(told.len(), 2);
    assert_eq!(recipient(&told[0]), A);
    assert_eq!(names(&told[0]), ["PackagedAction", "SetBallAgility", "SetBallMass", "SetMaxSpeed"]);
    assert_eq!(added_ships(&told[0]), [other_spec().ship_id]);
    assert!(matches!(&told[0], Out::Notify { args, .. } if args[1] == Value::Bool(true)));
    let first_stamp = stamps(&told[0])[0];
    assert!(stamps(&told[0]).iter().all(|stamp| *stamp == first_stamp));
    assert_eq!(recipient(&told[1]), A);
    assert_eq!(names(&told[1]), ["SetBallMassive", "SetBallMass", "SetBallVelocity", "GotoDirection"]);
    assert!(matches!(&told[1], Out::Notify { args, .. } if args[1] == Value::Bool(false)));
    assert!(stamps(&told[1]).iter().all(|stamp| *stamp == first_stamp));
}

#[test]
fn a_pilot_that_has_not_bound_the_ballpark_is_told_nothing_and_is_given_the_ships_when_it_binds() {
    let mut scene = scene_with_a_planet();
    scene.undock(A, spec(), STATION, NOON).unwrap();
    assert!(scene.undock(B, other_spec(), STATION, NOON).unwrap().is_empty());
    let bound = scene.bind(A, NOON + SECOND);
    assert_eq!(
        state_ship_ids(&bound[2]),
        [spec().ship_id, other_spec().ship_id],
        "both, in the order they came"
    );
}

#[test]
fn binding_gives_the_ships_in_view_in_the_order_they_came_with_full_ball_state() {
    let mut scene = watcher();
    scene.undock(B, other_spec(), STATION, NOON + SECOND).unwrap();
    let bound = scene.bind(B, NOON + SECOND);
    assert_eq!(bound.len(), 3, "the clock, rebase and full ballpark state");
    assert_eq!(names(&bound[2]), ["SetState"]);
    assert_eq!(state_ship_ids(&bound[2]), [spec().ship_id, other_spec().ship_id]);
    // the state holds the balls of both ships
    let buffer = state_buffer(&bound[2]);
    assert!(holds_ball_of(&buffer, spec().ship_id) && holds_ball_of(&buffer, other_spec().ship_id));
    let ego = buffer.windows(8).position(|bytes| bytes == other_spec().ship_id.to_le_bytes()).unwrap();
    let speed = f32::from_le_bytes(buffer[ego + 63..ego + 67].try_into().unwrap());
    let agility = f32::from_le_bytes(buffer[ego + 91..ego + 95].try_into().unwrap());
    assert_eq!((speed, agility), (other_spec().max_velocity as f32, other_spec().agility as f32));
    let watcher = buffer.windows(8).position(|bytes| bytes == spec().ship_id.to_le_bytes()).unwrap();
    let speed = f32::from_le_bytes(buffer[watcher + 63..watcher + 67].try_into().unwrap());
    let agility = f32::from_le_bytes(buffer[watcher + 91..watcher + 95].try_into().unwrap());
    assert_eq!((speed, agility), (spec().max_velocity as f32, spec().agility as f32));
    // the state lists the ships in the same order
    let Out::Notify { args, .. } = &bound[2] else { panic!() };
    let text = format!("{args:?}");
    let (first, second) =
        (text.find(&spec().ship_id.to_string()), text.rfind(&other_spec().ship_id.to_string()));
    assert!(first.is_some() && second.is_some() && first < second, "{text:.200}");
}

#[test]
fn set_state_preserves_slim_group_order_and_omits_objects_outside_the_view() {
    let mut scene = both();
    let at = NOON + SECOND;
    let here = scene.pilots[&A].ship.position;
    let far = Vec3::new(here.x + 4.0 * crate::visibility::GRID_BOX, here.y, here.z);
    let mut third = other_spec();
    third.ship_id += 4;
    third.character_id += 1;
    third.owner_id += 1;
    let third_id = third.ship_id;
    scene.enter_in_space(C, third, [far.x, far.y, far.z], [1.0, 0.0, 0.0], at).unwrap();
    scene.bind(C, at);

    let (can1, can2, distant_can) = (9_988_400_002_951, 9_988_400_002_952, 9_988_400_002_953);
    // Insert in reverse ID order to verify the actual view order, not insertion order.
    scene.place_container(A, can_for(A, can2, 350.0), at);
    scene.place_container(A, can_for(A, can1, 275.0), at);
    let mut distant = can_for(C, distant_can, 275.0);
    distant.launcher_id = third_id;
    scene.place_container(C, distant, at);

    let (rock1, rock2, distant_rock) = (9_988_400_002_961, 9_988_400_002_962, 9_988_400_002_963);
    let asteroid = |id, position| crate::wreck::Asteroid {
        id,
        type_id: 1230,
        group_id: 450,
        category_id: 25,
        name: "Veldspar".into(),
        graphic_id: None,
        position,
        direction: Vec3::new(0.0, 0.0, 1.0),
        radius: 50.0,
        units_remaining: 100,
    };
    scene.place_asteroid(asteroid(rock2, here), at);
    scene.place_asteroid(asteroid(rock1, here), at);
    scene.place_asteroid(asteroid(distant_rock, far), at);
    assert!(scene.pilots.contains_key(&C));
    assert!(scene.wreck(distant_can).is_some());
    assert!(scene.asteroids.contains_key(&distant_rock));
    assert!(!scene.sees_ship(A, C));
    assert!(!scene.sees_wreck(A, distant_can));
    assert!(!scene.sees_asteroid(A, distant_rock));

    let update = scene.update_state(A, at);
    let state = update.iter().find(|out| names(out).contains(&"SetState".to_string())).unwrap();
    let system = scene.system();
    assert_eq!(system.bodies.iter().map(|body| body.id).collect::<Vec<_>>(), [STATION, PLANET]);
    let expected = vec![
        crate::slim::body_object(system, &system.bodies[0]),
        crate::slim::body_object(system, &system.bodies[1]),
        crate::slim::ship_object(&scene.pilots[&A].ship),
        crate::slim::ship_object(&scene.pilots[&B].ship),
        crate::wire::slim_object(scene.wreck(can1).unwrap().slim_entries()),
        crate::wire::slim_object(scene.wreck(can2).unwrap().slim_entries()),
        crate::wire::slim_object(scene.asteroids[&rock1].slim_entries()),
        crate::wire::slim_object(scene.asteroids[&rock2].slim_entries()),
    ];
    let actual = state_slims(state);
    assert_eq!(actual, expected.as_slice());
    assert_eq!(
        eve_marshal::encode(&Value::List(actual.to_vec())).unwrap(),
        eve_marshal::encode(&Value::List(expected)).unwrap()
    );
}

#[test]
fn a_state_refresh_uses_the_current_grid_before_the_next_visibility_poll() {
    let mut scene = both();
    assert!(scene.sees_ship(A, B));
    let now = NOON + SECOND;
    let here = scene.pilots[&A].ship.position;
    scene.pilots.get_mut(&B).unwrap().ship.position =
        Vec3::new(here.x + crate::visibility::GRID_BOX * 3.0, here.y, here.z);
    let first = scene.update_state(A, now);
    let snapshot = first.iter().find(|out| names(out) == ["SetState"]).unwrap();
    let other = crate::slim::ship_object(&scene.pilots[&B].ship);
    assert!(!state_slims(snapshot).contains(&other));
    assert!(!scene.sees_ship(A, B));

    scene.pilots.get_mut(&B).unwrap().ship.position = Vec3::new(here.x + 2_000.0, here.y, here.z);
    let second = scene.update_state(A, now);
    let snapshot = second.iter().find(|out| names(out) == ["SetState"]).unwrap();
    assert!(state_slims(snapshot).contains(&other));
    assert!(scene.sees_ship(A, B));
}

#[test]
fn an_order_is_told_to_the_pilot_and_to_the_watcher_at_one_stamp() {
    let mut scene = both();
    let out = scene.command(B, Command::SetSpeedFraction(0.5), NOON + 2 * SECOND);
    assert_eq!(
        out.iter().map(recipient).collect::<Vec<_>>(),
        [B, A, B],
        "the pilot, the watcher, and the word to the host"
    );
    assert_eq!(names(&out[0]), ["SetSpeedFraction"]);
    assert_eq!(names(&out[1]), ["SetSpeedFraction"]);
    assert_eq!(stamps(&out[0]), stamps(&out[1]));
    assert!(matches!(out[2], Out::Accepted { session: B, command: 1, .. }));
}

#[test]
fn the_ships_are_listed_in_the_order_they_came_into_the_scene_not_in_the_order_of_their_sessions() {
    let (first, second): (SessionId, SessionId) = (9, 3);
    let mut scene = scene_with_a_planet();
    scene.undock(first, spec(), STATION, NOON).unwrap();
    scene.bind(first, NOON);
    scene.undock(second, other_spec(), STATION, NOON + SECOND).unwrap();
    let bound = scene.bind(second, NOON + SECOND);
    assert_eq!(
        state_ship_ids(&bound[2]),
        [spec().ship_id, other_spec().ship_id],
        "the one that came first is first"
    );
}

#[test]
fn a_ship_that_left_is_not_in_the_state_of_the_others_when_it_comes_back_out_of_their_view() {
    let mut scene = both();
    scene.leave(B, Departure::LoggedOff, NOON + 2 * SECOND).unwrap();
    // A goes off to another box, and B undocks again
    scene.pilots.get_mut(&A).unwrap().ship.position = Vec3::new(2.0e9, 0.0, 0.0);
    scene.undock(B, other_spec(), STATION, NOON + 3 * SECOND).unwrap();
    let state = scene.update_state(A, NOON + 3 * SECOND);
    assert!(!holds_ball_of(&state_buffer(&state[0]), other_spec().ship_id), "B is out of A's view");
}

#[test]
fn a_pilot_that_has_not_bound_the_ballpark_is_told_nothing_of_the_others_orders() {
    let mut scene = watcher();
    scene.undock(B, other_spec(), STATION, NOON + SECOND).unwrap();
    // B is in space but has not bound: A's order is not told to B
    let out = scene.command(A, Command::SetSpeedFraction(0.5), NOON + 2 * SECOND);
    assert_eq!(out.iter().map(recipient).collect::<Vec<_>>(), [A, A]);
}

#[test]
fn a_warp_order_is_sent_once_to_the_pilot_and_current_observers_when_it_is_accepted() {
    let mut scene = both();
    let at = NOON + 2 * SECOND;
    let out = scene.command(B, Command::WarpTo { target_id: PLANET, range: 0.0 }, at);
    assert_eq!(names(&out[0]), ["OnSpecialFX", "SetSpeedFraction", "WarpTo"]);
    assert_eq!(recipient(&out[1]), A);
    assert_eq!(names(&out[1]), ["OnSpecialFX", "SetSpeedFraction", "WarpTo"]);

    let mut entered = false;
    let mut t = at;
    while t < at + 30 * SECOND && !entered {
        t += SECOND / 4;
        let told = scene.poll(t);
        assert!(
            told.iter().all(|out| !names(out).contains(&"WarpTo".to_string())),
            "entering the warp phase does not resend the WarpTo order: {told:?}"
        );
        entered = matches!(scene.ship(B, t).unwrap().course, Course::Warp { active: true, .. });
    }
    assert!(entered, "the ship enters warp");
}

#[test]
fn a_ship_that_warps_off_is_taken_from_view_of_the_others_at_fifty_thousand_kilometres_and_they_from_its() {
    let mut scene = both();
    let at = NOON + 2 * SECOND;
    scene.command(B, Command::WarpTo { target_id: PLANET, range: 0.0 }, at);
    let mut removals: Vec<(SessionId, Vec<String>)> = Vec::new();
    let mut t = at;
    while t < at + 60 * SECOND && removals.len() < 2 {
        t += SECOND / 4;
        for out in scene.poll(t) {
            if names(&out).first().map(String::as_str) == Some("PackagedAction") {
                removals.push((recipient(&out), names(&out)));
            }
        }
    }
    removals.sort();
    assert_eq!(
        removals.iter().map(|(s, _)| *s).collect::<Vec<_>>(),
        [A, B],
        "each was told the other is gone"
    );
    assert!(t < at + 30 * SECOND, "and it is a matter of seconds, as the recording's 7");
    // the ships no longer see each other, and the state says so
    let state = scene.update_state(A, t);
    let text = format!("{:?}", state[0]);
    assert!(
        !text.contains(&other_spec().ship_id.to_string()),
        "the ship that warped off is not in the state"
    );
}

#[test]
fn a_ship_that_warps_to_a_place_in_another_box_within_the_envelope_is_taken_from_view_when_it_comes_to_rest()
{
    const BELT: i64 = 40_000_009;
    let mut world = (*system()).clone();
    world.bodies.push(Body {
        id: BELT,
        type_id: 15,
        group_id: 9,
        category_id: 2,
        owner_id: 0,
        name: "Testing Belt".to_string(),
        kind: BodyKind::Belt,
        position: Vec3::new(20_000_000.0, 0.0, 0.0), // 20 000 km: two boxes off, and inside the 50 000 km of the warp envelope
        radius: 1_000.0,
        graphic_id: None,
        detail: Detail::None,
    });
    let mut scene = Scene::new(Arc::new(world));
    scene.undock(A, spec(), STATION, NOON).unwrap();
    scene.bind(A, NOON);
    scene.undock(B, other_spec(), STATION, NOON + SECOND).unwrap();
    scene.bind(B, NOON + SECOND);
    let at = NOON + 2 * SECOND;
    scene.command(B, Command::WarpTo { target_id: BELT, range: 0.0 }, at);

    let mut removals: Vec<(i64, SessionId)> = Vec::new();
    let mut massless = None;
    let mut rested = None;
    let mut t = at;
    while t < at + 300 * SECOND && (rested.is_none() || removals.len() < 2) {
        t += SECOND / 4;
        for out in scene.poll(t) {
            match names(&out).first().map(String::as_str) {
                Some("PackagedAction") => removals.push((t, recipient(&out))),
                Some("SetBallMassive") if recipient(&out) == B => massless = massless.or(Some(t)),
                Some("SetBallPosition") if recipient(&out) == B => rested = Some(t),
                _ => {}
            }
        }
    }
    let (massless, rested) = (massless.expect("the ship drops out"), rested.expect("the ship comes to rest"));
    assert_eq!(removals.len(), 2, "each is told the other is gone: {removals:?}");
    // it stayed in view while it warped and went from view at the poll in which the warp ended (the drop-out comes two seconds after the
    // warning), though neither ship had crossed into another box since the poll before: the ship comes to rest half a minute later
    assert!(
        removals.iter().all(|(when, _)| *when >= massless + 2 * SECOND && *when <= massless + 3 * SECOND),
        "removals {removals:?}, the warning at {massless}, the rest at {rested}"
    );
}

#[test]
fn a_ship_that_warps_beyond_the_envelope_is_taken_from_view_at_the_first_poll_of_a_new_second() {
    const BELT: i64 = 40_000_010;
    let mut world = (*system()).clone();
    world.bodies.push(Body {
        id: BELT,
        type_id: 15,
        group_id: 9,
        category_id: 2,
        owner_id: 0,
        name: "Far Belt".to_string(),
        kind: BodyKind::Belt,
        position: Vec3::new(3_000_000_000.0, 0.0, 0.0), // 3 000 000 km: well past the 50 000 km of the warp envelope
        radius: 1_000.0,
        graphic_id: None,
        detail: Detail::None,
    });
    let world = Arc::new(world);
    // the warp starts at a different part of a second each time, so the envelope is passed at every poll of a second in turn
    for sixteenth in 0..16 {
        let mut scene = Scene::new(world.clone());
        scene.undock(A, spec(), STATION, NOON).unwrap();
        scene.bind(A, NOON);
        scene.undock(B, other_spec(), STATION, NOON + SECOND).unwrap();
        scene.bind(B, NOON + SECOND);
        let at = NOON + 2 * SECOND + sixteenth * SECOND / 16;
        scene.command(B, Command::WarpTo { target_id: BELT, range: 0.0 }, at);

        let station = scene.system().bodies[0].position;
        let mut beyond = None;
        let mut removed = None;
        let mut t = at;
        while t < at + 120 * SECOND && removed.is_none() {
            t += SECOND / 4;
            let out = scene.poll(t);
            if out.iter().any(|o| {
                matches!(o, Out::Notify { session: A, .. })
                    && names(o).first().map(String::as_str) == Some("PackagedAction")
            }) {
                removed = Some(t);
            }
            let place = scene.presence(B).expect("B is in space").position;
            let off = ((place.x - station.x).powi(2)
                + (place.y - station.y).powi(2)
                + (place.z - station.z).powi(2))
            .sqrt();
            if off > crate::visibility::WARP_ENVELOPE && beyond.is_none() {
                beyond = Some(t);
            }
        }
        let (beyond, removed) =
            (beyond.expect("B passes the envelope"), removed.expect("A is told B is gone"));
        eprintln!(
            "DBG offset {sixteenth} beyond {} removed {} at {}",
            beyond - at,
            removed - at,
            at % SECOND
        );
        let stamp = crate::scene::stamp_at;
        assert_ne!(
            stamp(removed),
            stamp(removed - SECOND / 4),
            "taken out at the first poll of a second: {removed}"
        );
        assert!(
            removed >= beyond && removed < beyond + SECOND,
            "taken out within a second of passing the envelope: {removed}, beyond at {beyond}"
        );
    }
}

#[test]
fn a_ship_that_docks_is_shown_to_stop_and_then_taken_from_view_when_it_has_docked() {
    // a station so big that a ship that has just come out of it is within docking range
    let mut world = (*system()).clone();
    world.bodies[0].radius = 70_000.0;
    let mut scene = Scene::new(Arc::new(world));
    scene.undock(A, spec(), STATION, NOON).unwrap();
    scene.bind(A, NOON);
    scene.undock(B, other_spec(), STATION, NOON + SECOND).unwrap();
    scene.bind(B, NOON + SECOND);
    let out = scene.command(B, Command::Dock { station_id: STATION }, NOON + 2 * SECOND);
    let told: Vec<(SessionId, Vec<String>)> =
        out.iter().filter(|o| matches!(o, Out::Notify { .. })).map(|o| (recipient(o), names(o))).collect();
    assert_eq!(
        told,
        [
            (B, vec![]), // OnDockingAccepted is a named event, not an update
            (B, vec!["SetBallMassive".to_string(), "Stop".to_string()]),
            (A, vec!["SetBallMassive".to_string(), "Stop".to_string()]),
        ]
    );
    assert!(scene.poll(NOON + 5 * SECOND).is_empty(), "four seconds have not passed");
    let ready = scene.poll(NOON + 6 * SECOND + 1);
    assert_eq!(
        ready,
        [Out::Accepted { session: B, command: crate::scene::DOCKING_READY_COMMAND, at: STATION }]
    );
    let out = scene.command(
        B,
        crate::scene::Command::DockingDecision { station_id: STATION, allowed: true },
        NOON + 6 * SECOND + 1,
    );
    assert!(matches!(out[0], Out::Docked { session: B, .. }));
    assert_eq!((recipient(&out[1]), names(&out[1])), (A, vec!["RemoveBalls".to_string()]));
}

#[test]
fn a_ship_that_leaves_is_taken_from_view() {
    let mut scene = both();
    let told = scene.leave(B, Departure::LoggedOff, NOON + 2 * SECOND).unwrap();
    assert_eq!((told.len(), recipient(&told[0]), names(&told[0])), (1, A, vec!["RemoveBalls".to_string()]));
    // A is not told again when it asks for the state: the ship is not there
    let state = scene.update_state(A, NOON + 3 * SECOND);
    assert!(!format!("{:?}", state[0]).contains(&other_spec().ship_id.to_string()));
}

#[test]
fn ships_in_different_boxes_of_the_grid_are_not_shown_to_each_other_until_they_share_one() {
    let mut scene = watcher();
    // A goes off to another box
    scene.pilots.get_mut(&A).unwrap().ship.position = Vec3::new(2.0e9, 0.0, 0.0);
    assert!(scene.undock(B, other_spec(), STATION, NOON + SECOND).unwrap().is_empty(), "A cannot see B");
    scene.bind(B, NOON + SECOND);
    assert!(scene.poll(NOON + 2 * SECOND).is_empty(), "nothing has changed");
    // A comes back inside B's grid box but outside its hull
    let there = scene.pilots[&B].ship.position;
    let separation = scene.pilots[&A].ship.spec.radius + scene.pilots[&B].ship.spec.radius + 1.0;
    scene.pilots.get_mut(&A).unwrap().ship.position = Vec3::new(there.x - separation, there.y, there.z);
    let told = scene.poll(NOON + 3 * SECOND);
    assert_eq!(told.len(), 2, "each is shown the other");
    assert_eq!(told.iter().map(recipient).collect::<Vec<_>>(), [A, B]);
    assert!(
        told.iter().all(|o| names(o) == ["PackagedAction", "SetBallAgility", "SetBallMass", "SetMaxSpeed"])
    );
}

#[test]
fn the_same_calls_at_the_same_times_give_the_same_bytes() {
    let run = || {
        let mut scene = both();
        let mut out = scene.command(B, Command::SetSpeedFraction(0.5), NOON + 2 * SECOND);
        out.extend(scene.command(B, Command::WarpTo { target_id: PLANET, range: 0.0 }, NOON + 3 * SECOND));
        let mut t = NOON + 3 * SECOND;
        while t < NOON + 60 * SECOND {
            t += SECOND / 4;
            out.extend(scene.poll(t));
        }
        out
    };
    assert_eq!(run(), run());
}

fn can_kind() -> crate::wreck::WreckKind {
    crate::wreck::WreckKind { type_id: 23, name: "Cargo Container".to_string(), graphic_id: Some(1176) }
}

fn credit() -> crate::death::Credit {
    crate::death::Credit {
        character_id: 140_000_342,
        corporation_id: 1_000_006,
        alliance_id: 0,
        war_faction_id: 0,
    }
}

fn can_for(session: SessionId, id: i64, distance: f64) -> crate::link::ContainerPlacement {
    crate::link::ContainerPlacement {
        session_id: session,
        container_id: id,
        kind: can_kind(),
        radius: 14.0,
        launcher_id: spec().ship_id,
        credit: credit(),
        distance,
        expected_scene: None,
    }
}

fn slim_of(out: &Out, action_name: &str) -> Option<Vec<(String, Value)>> {
    let Out::Notify { args, .. } = out else { return None };
    let Some(Value::List(actions)) = args.first() else { return None };
    for action in actions {
        let Value::Tuple(pair) = action else { continue };
        let Value::Tuple(inner) = &pair[1] else { continue };
        if !matches!(&inner[0], Value::Str(name) if &**name == action_name) {
            continue;
        }
        let Value::Tuple(arguments) = &inner[1] else { continue };
        // AddBalls2 holds (buffer, [(slim, damage)]); OnSlimItemChange holds the id and the slim item
        let slim = match (action_name, &arguments[0]) {
            ("AddBalls2", Value::Tuple(parts)) => match &parts[1] {
                Value::List(items) => match &items[0] {
                    Value::Tuple(pair) => pair[0].clone(),
                    other => other.clone(),
                },
                other => other.clone(),
            },
            _ => arguments[1].clone(),
        };
        let entries = match slim {
            Value::Dict(entries) => entries,
            Value::Object { args, .. } => match *args {
                Value::Dict(entries) => entries,
                _ => return None,
            },
            _ => return None,
        };
        return Some(
            entries
                .into_iter()
                .map(|(k, v)| match k {
                    Value::Str(name) => (name.to_string(), v),
                    other => (format!("{other:?}"), v),
                })
                .collect(),
        );
    }
    None
}

fn keys(entries: &[(String, Value)]) -> Vec<&str> {
    entries.iter().map(|(k, _)| k.as_str()).collect()
}

#[test]
fn a_jettisoned_can_comes_ahead_of_the_ship_and_the_pilot_is_told_the_ball_then_the_effect_and_the_host_where_it_lies()
 {
    let mut scene = watcher();
    let ship = scene.ship(A, NOON + SECOND).unwrap().clone();
    let out = scene.place_container(A, can_for(A, 9_988_400_002_948, 275.0), NOON + SECOND);

    // the pilot is sent two updates, one stamp, and the host the place
    assert_eq!(out.len(), 3, "{out:?}");
    assert_eq!(names(&out[0]), ["AddBalls2"]);
    assert_eq!(names(&out[1]), ["OnSpecialFX"]);
    assert_eq!(stamps(&out[0]), stamps(&out[1]));
    let Out::ContainerPlaced { session, container_id, position, direction } = &out[2] else {
        panic!("{out:?}")
    };
    assert_eq!((*session, *container_id), (A, 9_988_400_002_948));
    let ahead = ((position.x - ship.position.x).powi(2)
        + (position.y - ship.position.y).powi(2)
        + (position.z - ship.position.z).powi(2))
    .sqrt();
    assert!((ahead - 275.0).abs() < 1e-6, "{ahead}");
    assert!(
        (direction.x * direction.x + direction.y * direction.y + direction.z * direction.z - 1.0).abs()
            < 1e-9
    );
    // the slim item of the ball has no rights and no turn: the reference defers the rights until something is in the can
    let slim = slim_of(&out[0], "AddBalls2").expect("the slim item");
    assert_eq!(
        keys(&slim),
        [
            "itemID",
            "typeID",
            "ownerID",
            "name",
            "groupID",
            "categoryID",
            "graphicID",
            "corpID",
            "allianceID",
            "warFactionID",
            "securityStatus",
            "isEmpty",
            "launcherID"
        ]
    );
    assert_eq!(
        scene.wreck(9_988_400_002_948).map(|w| (w.group_id, w.is_empty)),
        Some((crate::wreck::CONTAINER_GROUP, true))
    );
}

#[test]
fn what_is_put_in_a_can_as_it_is_jettisoned_and_the_end_of_a_can_just_emptied_are_told_at_the_stamp_before() {
    // cargo.json and loot.json: the ball, the effect and the slim item with the rights share one stamp, even with other changes told between; the
    // two slim items of a can emptied are told one after the other, and its end with the last of them
    let mut scene = watcher();
    let id = 9_988_400_002_948;
    let placed = scene.place_container(A, can_for(A, id, 275.0), NOON);
    scene.next_stamp(NOON);
    let filled = scene.change_wreck(id, Some(false), None, NOON);
    assert_eq!(stamps(&filled[0]), stamps(&placed[0]));

    let first = scene.change_wreck(id, Some(true), None, NOON + 3 * SECOND);
    assert!(stamps(&first[0]) > stamps(&placed[0]));
    let emptied = scene.change_wreck(id, Some(true), None, NOON + 3 * SECOND);
    assert_eq!(stamps(&emptied[0]), vec![stamps(&first[0])[0] + 1]);
    let gone = scene.remove_wreck(id, 3, NOON + 3 * SECOND);
    assert_eq!(stamps(&gone[0]), vec![stamps(&emptied[0])[0]; 2]);
}

#[test]
fn a_can_is_never_nearer_than_fifty_metres_and_a_pilot_with_no_ship_gets_none() {
    let mut scene = watcher();
    let ship = scene.ship(A, NOON).unwrap().clone();
    let out = scene.place_container(A, can_for(A, 9_988_400_002_949, 3.0), NOON);
    let Some(Out::ContainerPlaced { position, .. }) = out.last() else { panic!("{out:?}") };
    let ahead = ((position.x - ship.position.x).powi(2)
        + (position.y - ship.position.y).powi(2)
        + (position.z - ship.position.z).powi(2))
    .sqrt();
    assert!((ahead - 50.0).abs() < 1e-6, "{ahead}");

    let none = scene.place_container(99, can_for(99, 9_988_400_002_950, 275.0), NOON);
    assert!(matches!(&none[..], [Out::Refused { session: 99, reason: "NO_SHIP_IN_SPACE", .. }]), "{none:?}");
    assert!(scene.wreck(9_988_400_002_950).is_none());
}

#[test]
fn what_is_put_in_a_can_is_told_as_its_slim_item_with_the_rights_and_what_is_taken_out_of_it_ends_with_the_ball_going()
 {
    let mut scene = watcher();
    let id = 9_988_400_002_948;
    scene.place_container(A, can_for(A, id, 275.0), NOON);

    let filled = scene.change_wreck(id, Some(false), None, NOON + SECOND);
    assert_eq!(filled.len(), 1);
    assert_eq!(names(&filled[0]), ["OnSlimItemChange"]);
    let slim = slim_of(&filled[0], "OnSlimItemChange").expect("the slim item");
    assert_eq!(
        keys(&slim),
        [
            "itemID",
            "typeID",
            "ownerID",
            "name",
            "groupID",
            "categoryID",
            "graphicID",
            "corpID",
            "allianceID",
            "warFactionID",
            "securityStatus",
            "isEmpty",
            "lootRights",
            "launcherID"
        ]
    );

    // the host takes the can out when it is empty: the destruction effect plays, then the ball goes, in one stamp
    let gone = scene.remove_wreck(id, 3, NOON + 2 * SECOND);
    assert_eq!(gone.len(), 1);
    assert_eq!(names(&gone[0]), ["TerminalPlayDestructionEffect", "RemoveBalls"]);
    assert!(scene.wreck(id).is_none());
    assert!(scene.pilots[&A].sees_wrecks.is_empty());
    // a can that is not there is nothing to tell
    assert!(scene.remove_wreck(id, 3, NOON + 3 * SECOND).is_empty());
    assert!(scene.change_wreck(id, Some(true), None, NOON + 3 * SECOND).is_empty());
}

#[test]
fn a_can_that_was_filled_and_is_emptied_again_keeps_telling_who_may_take_what_is_in_it() {
    // recorded (`loot.json`): "Loot All" empties the can, and the slim item that says so (`isEmpty` 1) still has the rights
    let mut scene = watcher();
    let id = 9_988_400_002_948;
    scene.place_container(A, can_for(A, id, 275.0), NOON);
    let before = scene.change_wreck(id, Some(true), None, NOON + SECOND);
    let slim = slim_of(&before[0], "OnSlimItemChange").expect("the slim item");
    assert!(!keys(&slim).contains(&"lootRights"), "nothing has been in it yet");

    scene.change_wreck(id, Some(false), None, NOON + 2 * SECOND);
    let emptied = scene.change_wreck(id, Some(true), None, NOON + 3 * SECOND);
    let slim = slim_of(&emptied[0], "OnSlimItemChange").expect("the slim item");
    assert!(keys(&slim).contains(&"lootRights"), "{:?}", keys(&slim));
}

#[test]
fn abandoning_a_wreck_releases_its_rights_and_notifies_every_observer() {
    let mut scene = watcher();
    let id = 9_988_400_002_948;
    scene.place_container(A, can_for(A, id, 275.0), NOON);

    let changed = scene.change_wreck(id, None, Some(true), NOON + SECOND);
    assert_eq!(changed.len(), 1);
    assert_eq!(names(&changed[0]), ["OnSlimItemChange"]);
    let slim = slim_of(&changed[0], "OnSlimItemChange").expect("the slim item");
    let rights = slim.iter().find(|(key, _)| key == "lootRights").expect("loot rights");
    assert!(matches!(&rights.1, Value::List(values) if matches!(values.get(3), Some(Value::Bool(true)))));
    let wreck = scene.wreck(id).expect("the can remains in space");
    assert!(wreck.abandoned);
    assert_eq!(wreck.rights, crate::wreck::LootRights::default());
    assert_eq!((wreck.owner_id, wreck.corporation_id, wreck.alliance_id, wreck.war_faction_id), (0, 0, 0, 0));
}

#[test]
fn expiring_a_wreck_removes_it_from_pilot_structure_and_widow_views() {
    let mut scene = watcher();
    let id = 9_988_400_002_948;
    scene.place_container(A, can_for(A, id, 275.0), NOON);
    scene.wrecks.get_mut(&id).expect("the can").expires_at = NOON;

    let structure_session = 900;
    let widow_session = 901;
    scene.controlled_structures.insert(
        structure_session,
        crate::scene::ControlledStructureObserver {
            structure_id: 60_000_001,
            character_id: 1,
            previous_ship: None,
            needs_initial_ballpark: false,
            bound: true,
            sees: Default::default(),
            sees_wrecks: [id].into_iter().collect(),
            sees_abyssal_traces: Default::default(),
            sees_asteroids: Default::default(),
        },
    );
    scene.widowed.insert(
        widow_session,
        crate::scene::Widow { bound: true, sees_wrecks: [id].into_iter().collect(), ..Default::default() },
    );
    scene.pilots.get_mut(&A).expect("the pilot").sees_wrecks.insert(id);

    let removed = scene.expire_wrecks(NOON);
    assert_eq!(removed.len(), 3);
    let sessions: Vec<_> = removed
        .iter()
        .map(|out| match out {
            Out::Notify { session, .. } => *session,
            other => panic!("unexpected output: {other:?}"),
        })
        .collect();
    assert_eq!(sessions, [A, structure_session, widow_session]);
    assert!(removed.iter().all(|message| names(message) == ["RemoveBalls"]));
    let messages = crate::sim::Sim::messages(removed);
    assert_shared_notification(&messages, [0, 1]);
    assert_shared_notification(&messages, [0, 2]);
    assert!(!scene.pilots[&A].sees_wrecks.contains(&id));
    assert!(!scene.controlled_structures[&structure_session].sees_wrecks.contains(&id));
    assert!(!scene.widowed[&widow_session].sees_wrecks.contains(&id));
}

#[test]
fn how_far_a_can_is_is_measured_between_the_ship_and_can_surfaces() {
    let mut scene = watcher();
    let id = 9_988_400_002_948;
    scene.place_container(A, can_for(A, id, 275.0), NOON);
    let distance = scene.distance_to_wreck(A, id, NOON).expect("the can is there");
    // 275 ahead; the can and capsule radii are 14 and 47.
    assert!((distance - 214.0).abs() < 1e-6, "{distance}");
    assert_eq!(scene.distance_to_wreck(A, 12, NOON), None);
    assert_eq!(scene.distance_to_wreck(99, id, NOON), None);
}

#[test]
fn a_structure_observer_reconciles_a_ship_crossing_its_grid_in_the_same_order_as_full_scan() {
    let at = NOON + 2 * SECOND;
    let setup = || {
        let mut scene = both();
        let placement = crate::scene::tests::structure_placement(&scene, at);
        let structure_id = placement.structure_id;
        scene.place_structure(placement, at);
        scene.control_structure(A, scene.solar_system_id(), structure_id, spec().character_id, true, 1, at);
        scene.bind(A, at);
        let position = scene.structure_body(structure_id).unwrap().position;
        scene.pilots.get_mut(&B).unwrap().ship.position = position;
        scene.reconcile(at);
        assert!(scene.sees_ship(A, B));
        (scene, position)
    };
    let ((mut incremental, position), (mut exhaustive, _)) = (setup(), setup());
    for tick in 1..=4 {
        let near = tick % 2 == 0;
        let target = if near {
            position
        } else {
            Vec3::new(position.x + crate::visibility::GRID_BOX * 2.0, position.y, position.z)
        };
        let now = at + tick * SECOND;
        for scene in [&mut incremental, &mut exhaustive] {
            scene.pilots.get_mut(&B).unwrap().ship.position = target;
        }
        let actual = incremental.reconcile_with_moving_filter(now, true);
        let expected = exhaustive.reconcile_with_moving_filter(now, false);
        assert_eq!(actual, expected, "notifications at crossing {tick}");
        assert!(actual.iter().any(|out| matches!(out, Out::Notify { session: A, .. })));
        assert_eq!(incremental.sees_ship(A, B), near);
        assert_eq!(incremental.controlled_structures[&A].sees, exhaustive.controlled_structures[&A].sees);
    }
}

#[test]
fn tractor_start_and_release_share_the_same_notification_in_entry_order() {
    for exclude_viewers in [false, true] {
        let mut scene = third_viewer();
        let id = 9_988_400_002_951;
        let source = scene.pilots[&A].ship.spec.ship_id;
        let at = NOON + 3 * SECOND;
        scene.place_container(A, can_for(A, id, 275.0), at);
        if exclude_viewers {
            scene.pilots.get_mut(&C).unwrap().sees_wrecks.remove(&id);
            let session = A + 100;
            let mut ship = other_spec();
            ship.ship_id += 100;
            ship.character_id += 100;
            ship.owner_id += 100;
            let p = scene.pilots[&A].ship.position;
            scene.enter_in_space(session, ship, [p.x + 3_000.0, p.y, p.z], [1.0, 0.0, 0.0], at).unwrap();
            scene.pilots.get_mut(&session).unwrap().sees_wrecks.insert(id);
            assert!(!scene.pilots[&session].bound);
        }
        let expected = if exclude_viewers { vec![A, B] } else { vec![A, B, C] };
        let started = scene.tractor_pull(A, id, 400.0, 100.0, at);
        assert_eq!(started.iter().map(Out::session).collect::<Vec<_>>(), expected);
        for notification in &started {
            assert_eq!(
                names(notification),
                [
                    "SetMaxSpeed",
                    "SetBallFree",
                    "SetBallMass",
                    "SetMaxSpeed",
                    "SetSpeedFraction",
                    "FollowBall"
                ]
            );
        }
        assert_eq!(scene.wreck(id).unwrap().pull.unwrap().source_ship, source);
        let messages = crate::sim::Sim::messages(started);
        assert_shared_notification(&messages, [0, 1]);
        if !exclude_viewers {
            assert_shared_notification(&messages, [1, 2]);
        }
        assert!(scene.tractor_pull(A, id, 400.0, 100.0, at).is_empty());
        let stopped = scene.tractor_release(id, source, at + SECOND);
        assert_eq!(stopped.iter().map(Out::session).collect::<Vec<_>>(), expected);
        for notification in &stopped {
            assert_eq!(names(notification), ["SetMaxSpeed", "SetSpeedFraction", "SetBallVelocity", "Stop"]);
        }
        let messages = crate::sim::Sim::messages(stopped);
        assert_shared_notification(&messages, [0, 1]);
        if !exclude_viewers {
            assert_shared_notification(&messages, [1, 2]);
        }
        assert!(scene.wreck(id).unwrap().pull.is_none());
        assert!(scene.tractor_release(id, source, at + SECOND).is_empty());
    }
}
