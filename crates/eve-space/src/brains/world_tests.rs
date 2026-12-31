//! The scene as the world of the NPCs' trees: what it tells the trees that ask to hear (sensors, locks, aggression, the end of an undock protection),
//! and what it answers as a dogma engine for the weapons of an NPC.
use eve_behaviors::blackboards::Observer;
use eve_behaviors::env::{Ballpark, Dogma, WorldError};
use eve_behaviors::events::{Subject, message};
use eve_behaviors::tree::Delivery;
use eve_behaviors::value::Value;

use super::rat_tests::{
    LATER, PLAYER, RAT_SHIP, SECOND, place_near, rat_identity, rat_spec, scene_with_a_player,
};
use super::world::distance;
use super::{Brains, SceneWorld};
use crate::npc::is_npc_session;
use crate::scene::tests::{NOON, STATION, spec};
use crate::scene::{Departure, MAX_PENDING_CRIME_EVENTS, Scene, SessionId};
use crate::targeting::Order;
use crate::weapons::Aggression;

const PLAYER_SHIP: i64 = 9_988_400_001_939;
const WATCHER: Observer = Observer { tree: 1, task: 2, handler: 3 };

#[test]
fn proximity_monitors_reuse_one_range_query_per_sensor_and_only_visit_local_candidates() {
    let (mut scene, _) = scene_with_a_rat();
    let near = place_near(&mut scene, 8_000.0).position;
    for index in 1..=64 {
        let mut spec = rat_spec();
        spec.ship_id += index;
        let far =
            eve_destiny::Vec3::new(near.x + index as f64 * crate::visibility::GRID_BOX * 2.0, near.y, near.z);
        scene.spawn_npc(spec, rat_identity(0.0), crate::npc::NpcPlace::at_rest(far), LATER);
    }
    with_world(&mut scene, LATER, |world, _| {
        let near = world.add_proximity_sensor(RAT_SHIP, 5, 50_000.0).unwrap();
        let remote = world.add_proximity_sensor(RAT_SHIP + 1, 5, 50_000.0).unwrap();
        assert_ne!(near.bubble_id, remote.bubble_id);
        let bubbles = [near.bubble_id].into_iter().collect();
        world.invalidate_proximity();
        for _ in 0..64 {
            let sensors = world.proximity_sensors_in_bubbles(&[], &bubbles);
            assert_eq!(sensors.len(), 1);
            assert_eq!(sensors[0].ball_ids_in_range, [PLAYER_SHIP]);
        }
        assert_eq!(world.proximity_work(), (1, 2));

        let changed = world.add_proximity_sensor(RAT_SHIP, 5, 0.0).unwrap();
        assert!(changed.ball_ids_in_range.is_empty(), "range changes invalidate cached hits");
    });
}

/// A scene with a player and an NPC without a brain, 8 km from it, and the NPC's session.
fn scene_with_a_rat() -> (Scene, SessionId) {
    let mut scene = scene_with_a_player();
    let place = place_near(&mut scene, 8_000.0);
    let (rat, _) = scene.spawn_npc(rat_spec(), rat_identity(0.0), place, LATER);
    (scene, rat)
}

/// Runs `body` against the scene as the world of the trees, with the brains the scene keeps.
fn with_world<R>(scene: &mut Scene, now: i64, body: impl FnOnce(&mut SceneWorld<'_>, &mut Brains) -> R) -> R {
    let mut out = Vec::new();
    let mut brains = scene.brains.take().unwrap_or_default();
    let mut state = std::mem::replace(&mut brains.state, super::WorldState::for_test());
    let result = {
        let mut world = SceneWorld::new(scene, now, &mut out, &mut state);
        body(&mut world, &mut brains)
    };
    brains.state = state;
    scene.brains = Some(brains);
    result
}

/// What was told to `WATCHER`, taken off the trees' queue.
fn heard(brains: &mut Brains) -> Vec<Vec<Value>> {
    std::mem::take(&mut brains.shared.pending)
        .into_iter()
        .filter_map(|delivery| match delivery {
            Delivery::Event { observer, args } if observer == WATCHER => Some(args),
            _ => None,
        })
        .collect()
}

#[test]
fn a_strategos_beyond_its_pursuit_limit_flies_home() {
    let mut scene = scene_with_a_player();
    let place = place_near(&mut scene, 8_000.0);
    let mut spec = rat_spec();
    spec.type_id = super::STRATEGOS_DREADNOUGHT;
    let (rat, _) =
        scene.spawn_npc_in_group(spec, rat_identity(150_000.0), place, super::BELT_RAT, None, LATER).unwrap();
    let (_, limit) = scene.brains.as_ref().unwrap().brains[&rat].home.unwrap();
    assert_eq!(limit, Some(225_000.0));

    let mut spec = rat_spec();
    spec.ship_id += 1;
    let (homefront, _) = scene
        .spawn_npc_in_group(spec, rat_identity(150_000.0), place, super::HOMEFRONT_RAT, None, LATER)
        .unwrap();
    let (_, homefront_limit) = scene.brains.as_ref().unwrap().brains[&homefront].home.unwrap();
    assert_eq!(homefront_limit, Some(250_000.0));

    let home = place.position;
    let boundary = eve_destiny::Vec3::new(home.x + 225_000.0, home.y, home.z);
    let beyond = eve_destiny::Vec3::new(boundary.x + 1.0, home.y, home.z);
    scene.pilots.get_mut(&rat).unwrap().ship.position = boundary;
    scene.pilots.get_mut(&homefront).unwrap().ship.position =
        eve_destiny::Vec3::new(home.x, home.y, home.z + 240_000.0);
    with_world(&mut scene, LATER, |world, _| {
        assert!(!world.rat_beyond_pursuit_limit(rat, home, limit.unwrap()));
    });

    scene.pilots.get_mut(&rat).unwrap().ship.position = beyond;
    scene.poll(LATER);

    let capital = &scene.pilots[&rat];
    assert!(capital.flight.is_none());
    assert!(matches!(capital.ship.course, crate::ship::Course::Goto));
    assert!(scene.brains.as_ref().unwrap().brains[&rat].returning_from_pursuit);
    assert!(!scene.brains.as_ref().unwrap().brains[&homefront].returning_from_pursuit);
}

#[test]
fn behavior_deployment_creates_real_drone_and_reinforcement_members() {
    use eve_behaviors::env::{Deployment, Entities, Spawning};

    let (mut scene, rat) = scene_with_a_rat();
    let origin = scene.pilots[&rat].ship.position;
    let mut drone = rat_spec();
    drone.type_id = 2454;
    drone.category_id = 18;
    let reinforcement = rat_spec();
    let reinforcement_type = reinforcement.type_id;
    let owner = reinforcement.owner_id;
    let combat = rat_identity(30_000.0).combat;
    let profiles = std::sync::Arc::get_mut(&mut scene.profiles).unwrap();
    for ship in [reinforcement, drone] {
        profiles.behavior_hulls.insert(
            ship.type_id,
            super::spawning::BehaviorHull {
                ship,
                combat: combat.clone(),
                graphic_id: 0,
                orbit_distance: 700.0,
                cruise_fraction: 0.5,
            },
        );
    }
    with_world(&mut scene, LATER, |world, brains| {
        let point = [origin.x, origin.y, origin.z];
        let data = world.spawn_data_for_entities(&[(2454, 2)], Some(point), 0.0, None);
        let drones = world
            .deploy_behavior_entities(Deployment {
                owner_id: Some(owner),
                spawn_data: data,
                drone_controller: Some((RAT_SHIP, true)),
                ..Default::default()
            })
            .unwrap();
        assert_eq!(world.group_members(drones.group_id), Some(drones.entity_item_ids.clone()));
        let scope = eve_behaviors::blackboards::entity_group_scope(drones.group_id);
        brains.shared.blackboards.get_blackboard(scope).unwrap().send_message(
            eve_behaviors::constants::blackboardchannels::GROUP_PRIMARY_TARGET_CHANNEL_NAME,
            LATER,
            Value::Int(PLAYER_SHIP),
        );
        world.update_spawned_drones(&mut brains.shared);
        for &id in &drones.entity_item_ids {
            let session = world.session_of(id).unwrap();
            assert_eq!(world.scene.controller_of_drone(session), Some(rat));
            assert!(matches!(
                world.scene.pilots[&session].ship.course,
                crate::ship::Course::Orbit { target: PLAYER_SHIP, .. }
            ));
        }
        world.scene.destroy(rat, None, LATER);
        world.update_spawned_drones(&mut brains.shared);
        assert!(!world.group_exists(drones.group_id));
        assert!(drones.entity_item_ids.iter().all(|&id| world.session_of(id).is_none()));

        let data =
            world.spawn_data_for_entities(&[(i64::from(reinforcement_type), 1)], Some(point), 35_000.0, None);
        let wave = world
            .deploy_behavior_entities(Deployment {
                owner_id: Some(owner),
                spawn_data: data,
                ..Default::default()
            })
            .unwrap();
        let ship_id = wave.entity_item_ids[0];
        assert_eq!(world.group_members(wave.group_id), Some(vec![ship_id]));
        assert!((distance(world.ball_position(ship_id).unwrap(), point) - 35_000.0).abs() < 0.01);
        let spawned = world.session_of(ship_id).unwrap();
        assert!(world.scene.brains.as_ref().unwrap().has(spawned));
    });
}

#[test]
fn a_sensor_sees_the_ships_within_its_range_measured_between_centres_and_never_its_own() {
    let (mut scene, _) = scene_with_a_rat();
    with_world(&mut scene, LATER, |world, _| {
        assert!(world.proximity_sensor(RAT_SHIP).is_none(), "an item without a sensor has none");
        let apart =
            distance(world.ball_position(RAT_SHIP).unwrap(), world.ball_position(PLAYER_SHIP).unwrap());
        let sensor = world.add_proximity_sensor(RAT_SHIP, 5, apart).expect("the ship has a ball");
        assert_eq!(
            (sensor.item_id, sensor.ball_ids_in_range.clone()),
            (RAT_SHIP, vec![PLAYER_SHIP]),
            "range {apart}"
        );
        world.state.sensors.get_mut(&RAT_SHIP).unwrap().detection_range = apart - 0.001;
        assert_eq!(world.proximity_sensor(RAT_SHIP).unwrap().ball_ids_in_range, Vec::<i64>::new());
        assert!(world.ships_in_sensor_range(PLAYER_SHIP).is_empty(), "the player has no sensor");
    });
}

#[test]
fn sensors_are_found_by_the_tags_they_all_have_and_their_bubble_is_that_of_their_ship() {
    let (mut scene, _) = scene_with_a_rat();
    with_world(&mut scene, LATER, |world, _| {
        world.add_proximity_sensor(RAT_SHIP, 5, 10_000.0);
        world.add_proximity_sensor_tag(RAT_SHIP, "a");
        world.add_proximity_sensor_tag(RAT_SHIP, "a");
        world.add_proximity_sensor_tag(RAT_SHIP, "b");
        assert_eq!(world.state.sensors[&RAT_SHIP].tags, ["a", "b"], "a tag is put once");
        let by = |tags: &[&str]| {
            let tags: Vec<String> = tags.iter().map(ToString::to_string).collect();
            world.proximity_sensors(&tags).len()
        };
        assert_eq!((by(&["a"]), by(&["a", "b"]), by(&["a", "c"]), by(&["c"]), by(&[])), (1, 1, 0, 0, 1));
        let bubble = world.proximity_sensor(RAT_SHIP).unwrap().bubble_id;
        assert_eq!(Some(bubble), world.ball(RAT_SHIP).map(|ball| ball.new_bubble_id));
        assert_eq!(world.register_proximity_sensor(RAT_SHIP), Some(RAT_SHIP));
        assert_eq!(world.register_proximity_sensor(PLAYER_SHIP), None);
    });
}

#[test]
fn a_sensor_tells_the_trees_of_the_ships_that_come_into_its_range_and_leave_it_once_each() {
    let (mut scene, _) = scene_with_a_rat();
    with_world(&mut scene, LATER, |world, brains| {
        world.add_proximity_sensor(RAT_SHIP, 5, 10_000.0);
        brains.shared.events.subscribe_item(RAT_SHIP, message::ON_PROXIMITY, WATCHER);
        world.tell_what_happened(&mut brains.shared);
        assert_eq!(heard(brains), [vec![Value::Int(PLAYER_SHIP), Value::Bool(true)]]);
        world.tell_what_happened(&mut brains.shared);
        assert!(heard(brains).is_empty(), "what was told is not told again");
        world.state.sensors.get_mut(&RAT_SHIP).unwrap().detection_range = 100.0;
        world.tell_what_happened(&mut brains.shared);
        assert_eq!(heard(brains), [vec![Value::Int(PLAYER_SHIP), Value::Bool(false)]]);
        // a sensor that is replaced sees afresh: what it saw is seen again
        world.state.sensors.get_mut(&RAT_SHIP).unwrap().detection_range = 10_000.0;
        world.tell_what_happened(&mut brains.shared);
        heard(brains);
        world.replace_proximity_sensor(RAT_SHIP);
        assert!(world.state.sensors[&RAT_SHIP].in_range.is_empty());
        world.tell_what_happened(&mut brains.shared);
        assert_eq!(heard(brains), [vec![Value::Int(PLAYER_SHIP), Value::Bool(true)]]);
    });
}

#[test]
fn the_trees_are_told_of_the_locks_an_npc_gains_and_loses() {
    let (mut scene, rat) = scene_with_a_rat();
    let mut now = LATER;
    scene.target_order(rat, Order::Lock(PLAYER_SHIP), now);
    for _ in 0..80 {
        now += SECOND / 4;
        scene.poll(now);
    }
    assert_eq!(scene.locked_by(rat), [PLAYER_SHIP]);
    with_world(&mut scene, now, |world, brains| {
        brains.shared.events.subscribe_item(RAT_SHIP, message::TARGET_ADDED, WATCHER);
        brains.shared.events.subscribe_item(RAT_SHIP, message::TARGET_LOST, WATCHER);
        world.tell_what_happened(&mut brains.shared);
        assert_eq!(heard(brains), [vec![Value::Int(PLAYER_SHIP)]]);
        world.tell_what_happened(&mut brains.shared);
        assert!(heard(brains).is_empty());
    });
    scene.target_order(rat, Order::Remove(vec![PLAYER_SHIP]), now);
    with_world(&mut scene, now, |world, brains| {
        world.tell_what_happened(&mut brains.shared);
        assert_eq!(heard(brains), [vec![Value::Int(PLAYER_SHIP), Value::from("lost")]]);
    });
}

#[test]
fn an_offensive_act_is_told_to_those_who_wait_for_one_on_the_ship_it_was_done_to() {
    let (mut scene, _) = scene_with_a_rat();
    scene.aggressions.push(Aggression {
        attacker_ship: PLAYER_SHIP,
        target_ship: RAT_SHIP,
        module_type_id: 3_074,
        source_owner_id: 140_000_342,
        target_type_id: 601,
    });
    with_world(&mut scene, LATER, |world, brains| {
        brains.shared.events.subscribe_item(RAT_SHIP, message::CRIMEWATCH_EVENT_STARTED, WATCHER);
        brains.shared.events.subscribe_item(
            PLAYER_SHIP,
            message::CRIMEWATCH_EVENT_STARTED,
            Observer { tree: 9, ..WATCHER },
        );
        world.tell_what_happened(&mut brains.shared);
        let told = heard(brains);
        assert_eq!(told.len(), 1, "only the ship that was shot at is told");
        assert_eq!(told[0][0], Value::record(&[("shipID", Value::Int(PLAYER_SHIP))]));
        assert_eq!(
            told[0][1],
            Value::record(&[
                ("isAssistance", Value::Bool(false)),
                ("isOffensive", Value::Bool(true)),
                ("moduleTypeID", Value::Int(3_074)),
                ("sourceOwnerID", Value::Int(140_000_342)),
                ("targetTypeID", Value::Int(601)),
            ])
        );
        assert!(world.scene.aggressions.is_empty(), "an act is told once");
    });
}

#[test]
fn a_security_status_loss_is_told_once_to_sentries_subscribed_in_its_system() {
    let (mut scene, _) = scene_with_a_rat();
    scene.queue_security_status_loss(1_000_001, PLAYER_SHIP);
    scene.crimewatch_flag_active(PLAYER, true, i64::MAX, LATER);
    with_world(&mut scene, LATER, |world, brains| {
        brains.shared.events.subscribe_item(30_000_001, message::SEC_STATUS_LOST_EVENT, WATCHER);
        brains.shared.events.subscribe_item(
            PLAYER_SHIP,
            message::SEC_STATUS_LOST_EVENT,
            Observer { tree: 9, ..WATCHER },
        );
        world.tell_what_happened(&mut brains.shared);
        assert_eq!(heard(brains), [vec![Value::Int(1_000_001), Value::Int(PLAYER_SHIP)]]);
        world.tell_what_happened(&mut brains.shared);
        assert!(heard(brains).is_empty(), "a status loss is told once");
    });
}

#[test]
fn a_security_status_loss_waits_for_sentries_created_in_the_first_scene_poll() {
    let (mut scene, _) = scene_with_a_rat();
    scene.queue_security_status_loss(1_000_001, PLAYER_SHIP);
    scene.crimewatch_flag_active(PLAYER, true, i64::MAX, LATER);
    with_world(&mut scene, LATER, |world, brains| {
        world.tell_what_happened(&mut brains.shared);
        assert!(heard(brains).is_empty(), "the sentry trees have not subscribed yet");
        brains.shared.events.subscribe_item(30_000_001, message::SEC_STATUS_LOST_EVENT, WATCHER);
        world.tell_what_happened(&mut brains.shared);
        assert_eq!(heard(brains), [vec![Value::Int(1_000_001), Value::Int(PLAYER_SHIP)]]);
        world.tell_what_happened(&mut brains.shared);
        assert!(heard(brains).is_empty(), "a status loss is delivered once");
    });
}

#[test]
fn an_active_criminal_flag_is_told_once_to_sentries_subscribed_in_its_system() {
    let (mut scene, _) = scene_with_a_rat();
    let owner_id = scene.pilots[&PLAYER].ship.spec.owner_id;
    scene.crimewatch_flag_active(PLAYER, true, i64::MAX, LATER);
    with_world(&mut scene, LATER, |world, brains| {
        brains.shared.events.subscribe_item(30_000_001, message::CRIMINAL_FLAG_ACTIVE, WATCHER);
        world.tell_what_happened(&mut brains.shared);
        assert_eq!(heard(brains), [vec![Value::Int(owner_id), Value::Int(PLAYER_SHIP)]]);
        world.tell_what_happened(&mut brains.shared);
        assert!(heard(brains).is_empty(), "an active criminal flag is told once");
    });
}

#[test]
fn pending_crime_events_wait_for_sentry_subscribers_across_multiple_ticks() {
    let (mut scene, _) = scene_with_a_rat();
    let criminal_owner_id = scene.pilots[&PLAYER].ship.spec.owner_id;
    scene.queue_security_status_loss(1_000_001, PLAYER_SHIP);
    scene.crimewatch_flag_active(PLAYER, true, i64::MAX, LATER);
    with_world(&mut scene, LATER, |world, brains| {
        world.tell_what_happened(&mut brains.shared);
        assert!(heard(brains).is_empty());
        world.tell_what_happened(&mut brains.shared);
        assert!(heard(brains).is_empty());

        brains.shared.events.subscribe_item(30_000_001, message::SEC_STATUS_LOST_EVENT, WATCHER);
        brains.shared.events.subscribe_item(30_000_001, message::CRIMINAL_FLAG_ACTIVE, WATCHER);
        world.tell_what_happened(&mut brains.shared);
        assert_eq!(
            heard(brains),
            [
                vec![Value::Int(1_000_001), Value::Int(PLAYER_SHIP)],
                vec![Value::Int(criminal_owner_id), Value::Int(PLAYER_SHIP)],
            ]
        );
        world.tell_what_happened(&mut brains.shared);
        assert!(heard(brains).is_empty());
    });
}

#[test]
fn waiting_range_callbacks_keep_order_and_storage_until_they_are_due() {
    use super::{NotifyTarget, RangeNotification};
    let (mut scene, _) = scene_with_a_rat();
    with_world(&mut scene, LATER, |world, _| {
        let position = world.ball_position(PLAYER_SHIP).unwrap();
        let note = |ball, target, handler| RangeNotification {
            ball,
            target,
            range: 0.0,
            observer: Observer { handler, ..WATCHER },
        };
        let far = [position[0] + 100_000.0, position[1], position[2]];
        let waiting_first = note(PLAYER_SHIP, NotifyTarget::Place(far), 1);
        let due_first = note(PLAYER_SHIP, NotifyTarget::Place(position), 2);
        let waiting_second = note(PLAYER_SHIP, NotifyTarget::Place(far), 3);
        let missing_ball = note(-1, NotifyTarget::Place(position), 4);
        let missing_target = note(PLAYER_SHIP, NotifyTarget::Ball(-1), 5);
        for notification in [waiting_first, due_first, waiting_second, missing_ball, missing_target] {
            world.notify_when_in_range(notification);
        }
        let buffer = world.state.notifications.as_ptr();
        assert_eq!(world.take_due_notifications(), [due_first, missing_ball, missing_target]);
        assert_eq!(world.state.notifications, [waiting_first, waiting_second]);
        assert_eq!(world.state.notifications.as_ptr(), buffer);
        for _ in 0..8 {
            assert!(world.take_due_notifications().is_empty());
            assert_eq!(world.state.notifications, [waiting_first, waiting_second]);
            assert_eq!(world.state.notifications.as_ptr(), buffer);
        }
        for notification in &mut world.state.notifications {
            notification.range = f64::INFINITY;
        }
        let due = world.take_due_notifications();
        assert_eq!(due.iter().map(|notification| notification.observer.handler).collect::<Vec<_>>(), [1, 3]);
        assert!(world.state.notifications.is_empty());
        assert_eq!(world.state.notifications.capacity(), 0);
    });
}

#[test]
fn range_callbacks_release_large_excess_capacity_after_most_become_due() {
    use super::{NotifyTarget, RangeNotification};
    let (mut scene, _) = scene_with_a_rat();
    with_world(&mut scene, LATER, |world, _| {
        let position = world.ball_position(PLAYER_SHIP).unwrap();
        let far = [position[0] + 100_000.0, position[1], position[2]];
        let waiters = [7_u16, 2039_u16];
        for handler in 0..2048_u16 {
            let target = if waiters.contains(&handler) { far } else { position };
            world.notify_when_in_range(RangeNotification {
                ball: PLAYER_SHIP,
                target: NotifyTarget::Place(target),
                range: 0.0,
                observer: Observer { handler, ..WATCHER },
            });
        }
        let before = world.state.notifications.capacity();
        assert!(before >= 2048);
        let due = world.take_due_notifications();
        let expected: Vec<_> = (0..2048_u16).filter(|handler| !waiters.contains(handler)).collect();
        assert_eq!(
            due.iter().map(|notification| notification.observer.handler).collect::<Vec<_>>(),
            expected
        );
        let still_waiting = world.state.notifications.clone();
        assert_eq!(
            still_waiting.iter().map(|notification| notification.observer.handler).collect::<Vec<_>>(),
            waiters
        );
        let after = world.state.notifications.capacity();
        assert!(after <= waiters.len() * 4, "small remaining queue retained {after} of {before} slots");
        let buffer = world.state.notifications.as_ptr();
        for _ in 0..8 {
            assert!(world.take_due_notifications().is_empty());
            assert_eq!(world.state.notifications, still_waiting);
            assert_eq!(world.state.notifications.capacity(), after);
            assert_eq!(world.state.notifications.as_ptr(), buffer);
        }
    });
}

#[test]
fn retained_crime_queues_keep_fifo_order_and_storage_while_unsubscribed() {
    let (mut scene, _) = scene_with_a_rat();
    // Keep flags live so the ordinary expiry pruning leaves both queues intact.
    scene.crimewatch_flag_active(PLAYER, true, i64::MAX, LATER);
    for owner in 0..(MAX_PENDING_CRIME_EVENTS + 5) as i64 {
        scene.queue_security_status_loss(owner, PLAYER_SHIP);
        scene.queue_criminal_flag_activation(owner, PLAYER_SHIP);
    }
    let expected = scene.pending_security_status_losses.clone();
    let security_buffer = scene.pending_security_status_losses.as_ptr();
    let criminal_buffer = scene.pending_criminal_flag_activations.as_ptr();
    with_world(&mut scene, LATER, |world, brains| {
        for _ in 0..8 {
            world.tell_what_happened(&mut brains.shared);
            assert!(heard(brains).is_empty());
            assert_eq!(world.scene.pending_security_status_losses, expected);
            assert_eq!(world.scene.pending_criminal_flag_activations, expected);
            assert_eq!(world.scene.pending_security_status_losses.as_ptr(), security_buffer);
            assert_eq!(world.scene.pending_criminal_flag_activations.as_ptr(), criminal_buffer);
        }
        brains.shared.events.subscribe_item(30_000_001, message::SEC_STATUS_LOST_EVENT, WATCHER);
        brains.shared.events.subscribe_item(30_000_001, message::CRIMINAL_FLAG_ACTIVE, WATCHER);
        world.tell_what_happened(&mut brains.shared);
        let expected_delivery: Vec<_> = expected
            .iter()
            .chain(&expected)
            .map(|&(owner, ship)| vec![Value::Int(owner), Value::Int(ship)])
            .collect();
        assert_eq!(heard(brains), expected_delivery);
        world.tell_what_happened(&mut brains.shared);
        assert!(heard(brains).is_empty());
    });
}

#[test]
fn pending_crime_events_are_bounded() {
    let (mut scene, _) = scene_with_a_rat();
    let excess = 32;
    for owner_id in 0..(MAX_PENDING_CRIME_EVENTS + excess) {
        scene.queue_security_status_loss(owner_id as i64, PLAYER_SHIP);
        scene.crimewatch_flag_active(PLAYER, true, i64::MAX, LATER);
    }

    assert_eq!(scene.pending_security_status_losses.len(), MAX_PENDING_CRIME_EVENTS);
    assert_eq!(scene.pending_security_status_losses.first(), Some(&(excess as i64, PLAYER_SHIP)));
    assert_eq!(scene.pending_criminal_flag_activations.len(), MAX_PENDING_CRIME_EVENTS);
}

#[test]
fn a_sentry_subscribing_late_is_told_only_crimes_with_live_flags() {
    const LATE_SESSION: SessionId = 8;
    let (mut scene, _) = scene_with_a_rat();
    let mut late_ship = spec();
    late_ship.ship_id = PLAYER_SHIP + 1;
    late_ship.character_id = 140_000_343;
    late_ship.owner_id = 140_000_343;
    scene.undock(LATE_SESSION, late_ship, STATION, NOON).unwrap();
    scene.bind(LATE_SESSION, NOON);

    let first_owner = scene.pilots[&PLAYER].ship.spec.owner_id;
    let first_ship = scene.pilots[&PLAYER].ship.spec.ship_id;
    let live_owner = scene.pilots[&LATE_SESSION].ship.spec.owner_id;
    let live_ship = scene.pilots[&LATE_SESSION].ship.spec.ship_id;
    scene.pilots.get_mut(&PLAYER).unwrap().crimewatch_flag_expires_at = Some(LATER + SECOND);
    scene.pilots.get_mut(&PLAYER).unwrap().crimewatch_flag_is_criminal = true;
    scene.pilots.get_mut(&LATE_SESSION).unwrap().crimewatch_flag_expires_at = Some(LATER + 10 * SECOND);
    scene.pilots.get_mut(&LATE_SESSION).unwrap().crimewatch_flag_is_criminal = true;
    scene.queue_security_status_loss(first_owner, first_ship);
    scene.queue_security_status_loss(live_owner, live_ship);
    scene.queue_security_status_loss(1_000_002, RAT_SHIP);
    scene.queue_criminal_flag_activation(first_owner, first_ship);
    scene.queue_criminal_flag_activation(live_owner, live_ship);
    scene.queue_criminal_flag_activation(1_000_002, RAT_SHIP);

    with_world(&mut scene, LATER, |world, brains| {
        world.tell_what_happened(&mut brains.shared);
        assert!(heard(brains).is_empty());
    });

    with_world(&mut scene, LATER + 2 * SECOND, |world, brains| {
        brains.shared.events.subscribe_item(30_000_001, message::SEC_STATUS_LOST_EVENT, WATCHER);
        brains.shared.events.subscribe_item(30_000_001, message::CRIMINAL_FLAG_ACTIVE, WATCHER);
        world.tell_what_happened(&mut brains.shared);
        assert_eq!(
            heard(brains),
            [
                vec![Value::Int(live_owner), Value::Int(live_ship)],
                vec![Value::Int(live_owner), Value::Int(live_ship)],
            ]
        );
    });
}

#[test]
fn a_pilot_leaving_the_scene_drops_its_pending_crime_events() {
    let (mut scene, _) = scene_with_a_rat();
    scene.queue_security_status_loss(1_000_001, PLAYER_SHIP);
    scene.crimewatch_flag_active(PLAYER, true, i64::MAX, LATER);
    assert_eq!(scene.pending_security_status_losses.len(), 1);
    assert_eq!(scene.pending_criminal_flag_activations.len(), 1);

    scene.leave(PLAYER, Departure::LoggedOff, LATER).unwrap();

    assert!(scene.pending_security_status_losses.is_empty());
    assert!(scene.pending_criminal_flag_activations.is_empty());
}

#[test]
fn destroying_a_pilot_drops_its_pending_crime_events() {
    let (mut scene, _) = scene_with_a_rat();
    scene.queue_security_status_loss(1_000_001, PLAYER_SHIP);
    scene.crimewatch_flag_active(PLAYER, true, i64::MAX, LATER);

    scene.destroy(PLAYER, None, LATER);

    assert!(scene.pending_security_status_losses.is_empty());
    assert!(scene.pending_criminal_flag_activations.is_empty());
}

#[test]
fn the_bubble_is_told_when_the_protection_of_a_ship_ends_by_time_or_by_the_pilot() {
    let (mut scene, _) = scene_with_a_rat();
    let bubble_of_player =
        with_world(&mut scene, NOON, |world, _| world.ball(PLAYER_SHIP).unwrap().new_bubble_id);
    let told_at = |scene: &mut Scene, now: i64| {
        with_world(scene, now, |world, brains| {
            let subject = Subject::Bubble(bubble_of_player);
            if brains.shared.events.subscribers_of(subject, message::INVULNERABILITY_CANCELED).is_empty() {
                brains.shared.events.subscribe(subject, message::INVULNERABILITY_CANCELED, WATCHER);
            }
            world.tell_what_happened(&mut brains.shared);
            heard(brains)
        })
    };
    assert!(told_at(&mut scene, NOON + SECOND).is_empty(), "the ship is protected: nothing is told");
    assert_eq!(
        told_at(&mut scene, NOON + 30 * SECOND),
        [vec![Value::Int(PLAYER_SHIP), Value::Bool(true), Value::None]]
    );
    assert!(told_at(&mut scene, NOON + 32 * SECOND).is_empty(), "it is told once");

    // a pilot who flies the ship gives the protection up
    let (mut scene, _) = scene_with_a_rat();
    assert!(told_at(&mut scene, NOON + SECOND).is_empty());
    scene.command(PLAYER, crate::scene::Command::Stop, NOON + 2 * SECOND);
    assert_eq!(
        told_at(&mut scene, NOON + 3 * SECOND),
        [vec![Value::Int(PLAYER_SHIP), Value::Bool(false), Value::None]]
    );
}

#[test]
fn protection_keeps_only_active_ids_and_preserves_end_order_and_completion() {
    let (mut scene, rat) = scene_with_a_rat();
    with_world(&mut scene, LATER, |world, brains| {
        for session in [PLAYER, rat] {
            let ship_id = world.scene.pilots[&session].ship.spec.ship_id;
            world.scene.pilots.get_mut(&session).unwrap().protected_until = LATER + SECOND;
            let subject = Subject::Bubble(world.ball(ship_id).unwrap().new_bubble_id);
            if brains.shared.events.subscribers_of(subject, message::INVULNERABILITY_CANCELED).is_empty() {
                brains.shared.events.subscribe(subject, message::INVULNERABILITY_CANCELED, WATCHER);
            }
        }
        world.tell_what_happened(&mut brains.shared);
        assert_eq!(
            world.state.protected,
            [PLAYER_SHIP, RAT_SHIP].into_iter().collect::<std::collections::BTreeSet<_>>()
        );
        assert!(heard(brains).is_empty());

        world.scene.pilots.get_mut(&PLAYER).unwrap().protected_until = 0;
        world.scene.pilots.get_mut(&rat).unwrap().protected_until = LATER;
        let expected: Vec<_> = world
            .scene
            .pilots
            .values()
            .filter(|pilot| matches!(pilot.ship.spec.ship_id, PLAYER_SHIP | RAT_SHIP))
            .map(|pilot| {
                vec![
                    Value::Int(pilot.ship.spec.ship_id),
                    Value::Bool(pilot.protected_until != 0),
                    Value::None,
                ]
            })
            .collect();
        world.tell_what_happened(&mut brains.shared);
        assert_eq!(heard(brains), expected);
        assert!(world.state.protected.is_empty());
        world.tell_what_happened(&mut brains.shared);
        assert!(heard(brains).is_empty());

        // An absent ship's previous protection is forgotten without ending it.
        world.state.protected.insert(i64::MIN);
        world.tell_what_happened(&mut brains.shared);
        assert!(world.state.protected.is_empty());
        assert!(heard(brains).is_empty());
    });
}

#[test]
fn an_npcs_weapon_is_a_module_that_is_its_ship_and_the_ships_type_has_the_effect() {
    let (mut scene, _) = scene_with_a_rat();
    with_world(&mut scene, LATER, |world, _| {
        let type_id = i64::from(rat_spec().type_id);
        assert!(world.type_has_effect(type_id, 10));
        assert!(!world.type_has_effect(type_id, 11));
        assert!(!world.type_has_effect(type_id + 1, 10));
        assert_eq!(world.default_effect_id(type_id), Some(10));
        assert_eq!(world.default_effect_id(type_id + 1), None);
        // the numbers the trees read of the weapon are the weapon's
        assert_eq!(world.attribute_value(RAT_SHIP, 54).unwrap(), 20_000.0, "optimal");
        assert_eq!(world.attribute_value(RAT_SHIP, 158).unwrap(), 10_000.0, "falloff");
        assert_eq!(world.attribute_value(RAT_SHIP, 51).unwrap(), 4_000.0, "cycle");
        assert_eq!(world.attribute_value(RAT_SHIP, 117).unwrap(), 6.0, "kinetic");
        assert_eq!(world.attribute_value(RAT_SHIP, 116).unwrap(), 4.0, "explosive");
        assert_eq!(world.attribute_value(RAT_SHIP, 114).unwrap(), 0.0, "em");
        assert_eq!(world.attribute_value(RAT_SHIP, 118).unwrap(), 0.0, "thermal");
        assert_eq!(world.attribute_value(RAT_SHIP, 37).unwrap(), 350.0, "the ship's speed");
        assert!(
            matches!(world.attribute_value(1, 54), Err(WorldError::Key(_))),
            "an item that is not in the scene"
        );
        assert_eq!(world.effect_range_and_falloff_for_item(RAT_SHIP, 10), (Some(20_000.0), Some(10_000.0)));
        assert_eq!(world.effect_range_and_falloff_for_item(RAT_SHIP, 11), (None, None));
        assert_eq!(world.effect_max_effective_range_with_falloff(10, RAT_SHIP), 30_000.0);
        assert_eq!(world.effect_range_with_falloff_multiplier(10, RAT_SHIP, 2.0), 40_000.0);
        assert_eq!(world.effect_range_with_falloff_multiplier(11, RAT_SHIP, 2.0), 0.0);
        assert_eq!(world.range_falloff_modifier_at_distance(10, RAT_SHIP, 20_000.0), 1.0);
        assert_eq!(world.range_falloff_modifier_at_distance(10, RAT_SHIP, 30_000.0), 0.5);
    });
}

#[test]
fn an_npc_that_is_told_to_fire_at_a_target_it_has_not_locked_is_refused_and_one_that_has_fires() {
    let (mut scene, rat) = scene_with_a_rat();
    let refused = with_world(&mut scene, LATER, |world, _| {
        world.activate_with_context(0, RAT_SHIP, Some(10), Some(PLAYER_SHIP), 1, &Value::None)
    });
    assert!(
        matches!(&refused, Err(WorldError::User(reason)) if reason == "TARGET_NOT_LOCKED"),
        "{refused:?}"
    );
    let not_a_module = with_world(&mut scene, LATER, |world, _| {
        world.activate_with_context(0, PLAYER_SHIP, Some(10), Some(PLAYER_SHIP), 1, &Value::None)
    });
    assert!(
        matches!(&not_a_module, Err(WorldError::User(reason)) if reason == "NotAModule"),
        "{not_a_module:?}"
    );
    let wrong_effect = with_world(&mut scene, LATER, |world, _| {
        world.activate_with_context(0, RAT_SHIP, Some(11), Some(PLAYER_SHIP), 1, &Value::None)
    });
    assert!(
        matches!(&wrong_effect, Err(WorldError::User(reason)) if reason == "NoSuchEffect"),
        "{wrong_effect:?}"
    );

    let mut now = LATER;
    scene.target_order(rat, Order::Lock(PLAYER_SHIP), now);
    for _ in 0..80 {
        now += SECOND / 4;
        scene.poll(now);
    }
    with_world(&mut scene, now, |world, _| {
        assert!(
            world.activate_with_context(0, RAT_SHIP, Some(10), Some(PLAYER_SHIP), 1, &Value::None).is_ok()
        );
        assert!(world.is_effect_active(RAT_SHIP, 10));
        assert_eq!(world.active_effect_target_id(RAT_SHIP, 10), Some(Some(PLAYER_SHIP)));
        assert_eq!(world.active_effect_data(RAT_SHIP, 10).map(|c| c.duration_ms), Some(4_000.0));
        assert!(world.targets(RAT_SHIP).contains(&PLAYER_SHIP));
        assert!(world.is_targeting(RAT_SHIP, Some(PLAYER_SHIP)));
        // what it did the player is told, and the host is told of nothing for the NPC
        assert!(world.out.iter().any(|out| out.session() == PLAYER));
        assert!(world.out.iter().all(|out| !is_npc_session(out.session())));
        world.stop_effect(10, RAT_SHIP, true).unwrap();
    });
    assert!(scene.pilots[&rat].modules.running_effects().any(|(effect, _)| effect.module_id == RAT_SHIP));
}

#[test]
fn an_npc_locks_and_lets_go_of_a_target_through_the_world_and_is_refused_what_the_scene_refuses() {
    let (mut scene, rat) = scene_with_a_rat();
    // the player is still under the protection of its undocking
    let refused =
        with_world(&mut scene, NOON + SECOND, |world, _| world.add_target_ex(RAT_SHIP, PLAYER_SHIP));
    assert!(
        matches!(&refused, Err(WorldError::User(reason)) if reason == "TARGET_INVULNERABLE"),
        "{refused:?}"
    );
    assert!(matches!(
        with_world(&mut scene, LATER, |world, _| world.add_target_ex(1, PLAYER_SHIP)),
        Err(WorldError::Key(_))
    ));

    with_world(&mut scene, LATER, |world, _| {
        assert!(!world.has_pending_target(RAT_SHIP, None));
        assert!(world.add_target_ex(RAT_SHIP, PLAYER_SHIP).is_ok());
        assert!(world.has_pending_target(RAT_SHIP, Some(PLAYER_SHIP)));
        assert!(!world.has_pending_target(RAT_SHIP, Some(RAT_SHIP)));
        assert_eq!(world.targets_ex(RAT_SHIP), [PLAYER_SHIP]);
        assert!(!world.is_targeting(RAT_SHIP, Some(PLAYER_SHIP)), "the lock is not had yet");
    });
    let mut now = LATER;
    for _ in 0..80 {
        now += SECOND / 4;
        scene.poll(now);
    }
    assert_eq!(scene.locked_by(rat), [PLAYER_SHIP]);
    with_world(&mut scene, now, |world, _| {
        assert!(world.is_targeting(RAT_SHIP, Some(PLAYER_SHIP)) && world.is_targeting(RAT_SHIP, None));
        assert_eq!(world.locked_targets(RAT_SHIP), [PLAYER_SHIP]);
        world.remove_target(RAT_SHIP, PLAYER_SHIP);
        assert!(!world.is_targeting(RAT_SHIP, None));
    });
    assert_eq!(scene.locked_by(rat), Vec::<i64>::new());
}

#[test]
fn offensive_acts_that_no_tree_is_there_to_hear_are_not_kept() {
    let (mut scene, _) = scene_with_a_rat();
    scene.brains.get_or_insert_with(Box::default);
    scene.aggressions.push(Aggression {
        attacker_ship: PLAYER_SHIP,
        target_ship: RAT_SHIP,
        module_type_id: 3_074,
        source_owner_id: 140_000_342,
        target_type_id: 601,
    });
    scene.poll(LATER + SECOND);
    assert!(scene.aggressions.is_empty());
}

#[test]
fn the_trees_that_watch_a_ship_are_told_when_it_is_destroyed_once() {
    let (mut scene, rat) = scene_with_a_rat();
    scene.destroy(rat, None, LATER);
    with_world(&mut scene, LATER, |world, brains| {
        brains.shared.events.subscribe_item(RAT_SHIP, message::ON_BALLPARK_ITEM_DESTROY, WATCHER);
        brains.shared.events.subscribe_item(
            PLAYER_SHIP,
            message::ON_BALLPARK_ITEM_DESTROY,
            Observer { tree: 9, ..WATCHER },
        );
        world.tell_what_happened(&mut brains.shared);
        assert_eq!(heard(brains), [vec![Value::Int(RAT_SHIP)]]);
        world.tell_what_happened(&mut brains.shared);
        assert!(heard(brains).is_empty());
    });
}
