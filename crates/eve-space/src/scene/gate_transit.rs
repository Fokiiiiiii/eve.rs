//! The walk through an acceleration gate of a dungeon room into another room of its site (command 34, protocol 75).
//!
//! The rules are EVE.js `activateAccelerationGateForSession`: the ship must be within the gate's reach (the gate's and the ship's radius plus
//! 2,500 m, at least that range), and the transit is a warp to the other room's entry point, the client's own warp sequence. The
//! ship's modules stop and its locks are let go, as the warp begins (the reference runs the same stop for a gate transit).
use super::*;

use crate::deployable::Role;

impl Scene {
    /// Walks the ship through the acceleration gate `gate_id` to `destination`. The warp is begun first: it refuses a ship that cannot warp (docking, a
    /// jump, a warp in progress, immobile, disrupted), and then nothing has changed.
    pub(super) fn acceleration_gate_transit(
        &mut self,
        session: SessionId,
        gate_id: i64,
        destination: Vec3,
        now: i64,
    ) -> Vec<Out> {
        let code = Command::AccelerationGateTransit { gate_id, destination }.code();
        let refused = |reason: &'static str| vec![Out::Refused { session, command: code, reason }];
        let Some(gate) = self.deployables.get(&gate_id).filter(|gate| gate.role == Role::AccelerationGate)
        else {
            return refused("GATE_NOT_FOUND");
        };
        let Some(pilot) = self.pilots.get(&session) else { return refused("NO_SHIP_IN_SPACE") };
        let reach = gate.acceleration_gate_reach(pilot.ship.spec.radius);
        if distance(pilot.ship.position, gate.position) > reach {
            return refused("TOO_FAR_FROM_GATE");
        }
        // A normal room warp aligns first. Short room transfers use EntityWarpIn.
        let warp = self.begin_warp_with(session, code, None, destination, 0.0, now, Some(gate_id), None);
        if warp.iter().any(|out| matches!(out, Out::Refused { .. } | Out::TargetRefused { .. })) {
            return warp;
        }
        let mut out = self.stop_all_modules(session, now);
        out.extend(self.clear_locks(session, true, now));
        out.extend(warp);
        out
    }
}

fn distance(a: Vec3, b: Vec3) -> f64 {
    ((a.x - b.x).powi(2) + (a.y - b.y).powi(2) + (a.z - b.z).powi(2)).sqrt()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::link::DisruptorPlacement;
    use crate::scene::tests::{NOON, SESSION, STATION, full_actions_of, spec, system};

    const GATE: i64 = 990_000_000_600;

    /// A pilot undocked in the test system, and an acceleration gate of a room placed `offset` metres from its ship.
    fn scene_with_gate(offset: f64) -> (Scene, Vec3) {
        let mut scene = Scene::new(system());
        scene.undock(SESSION, spec(), STATION, NOON).unwrap();
        scene.bind(SESSION, NOON);
        let ship = scene.pilots[&SESSION].ship.position;
        let placed = place_gate(&mut scene, GATE, Vec3::new(ship.x + offset, ship.y, ship.z));
        assert_eq!(scene.deployables[&GATE].role, crate::deployable::Role::AccelerationGate);
        assert!(
            placed.iter().any(|out| format!("{out:?}").contains("AddBalls2")),
            "the gate's ball is added to the pilots' scene"
        );
        (scene, ship)
    }

    fn place_gate(scene: &mut Scene, id: i64, position: Vec3) -> Vec<Out> {
        scene.place_acceleration_gate(
            DisruptorPlacement {
                deployable_id: id,
                solar_system_id: scene.solar_system_id(),
                name: "Acceleration Gate".to_string(),
                type_id: 17_831,
                group_id: 366,
                position: [position.x, position.y, position.z],
                radius: 0.0,
                range: 0.0,
                active: true,
                owner_id: 0,
                corporation_id: 0,
                alliance_id: 0,
                ship_id: 0,
            },
            NOON,
        )
    }

    fn refusal(out: &[Out]) -> &'static str {
        match out {
            [Out::Refused { command: 34, reason, .. }] => reason,
            other => panic!("{other:?}"),
        }
    }

    fn action_names(out: &Out) -> Vec<String> {
        let Out::Notify { name: "DoDestinyUpdate", args, .. } = out else { return Vec::new() };
        let Some(Value::List(actions)) = args.first() else { return Vec::new() };
        actions
            .iter()
            .filter_map(|action| {
                let Value::Tuple(entry) = action else { return None };
                let Value::Tuple(call) = &entry[1] else { return None };
                let Value::Str(name) = &call[0] else { return None };
                Some(name.to_string())
            })
            .collect()
    }

    #[test]
    fn the_gate_and_the_pocket_of_an_ended_dungeon_leave_space() {
        let (mut scene, ship) = scene_with_gate(1_000.0);
        let pocket = GATE + 1;
        scene.place_deadspace_pocket(
            DisruptorPlacement {
                deployable_id: pocket,
                solar_system_id: scene.solar_system_id(),
                name: "Deadspace Pocket".to_string(),
                type_id: 0,
                group_id: 0,
                position: [ship.x, ship.y, ship.z],
                radius: 0.0,
                range: 0.0,
                active: true,
                owner_id: 0,
                corporation_id: 0,
                alliance_id: 0,
                ship_id: 0,
            },
            NOON,
        );

        let gone = scene.remove_field(GATE, NOON + TICKS_PER_SECOND);
        assert!(
            gone.iter().any(|out| action_names(out).iter().any(|name| name == "RemoveBalls")),
            "the pilots are told: {gone:?}"
        );
        scene.remove_field(pocket, NOON + TICKS_PER_SECOND);
        assert!(!scene.deployables.contains_key(&GATE) && !scene.deployables.contains_key(&pocket));
        // the next dungeon at the same place has a gate of its own
        assert!(!place_gate(&mut scene, GATE + 256, Vec3::new(ship.x + 1_000.0, ship.y, ship.z)).is_empty());
    }

    #[test]
    fn a_warp_to_a_placed_gate_starts_and_is_not_refused_as_a_missing_target() {
        // the pilot warps to its room's gate (CmdWarpToStuff): the gate is a deployable ball, so the warp finds it and starts
        // 200 km: a warp that ends nearer than the 150 km minimum is refused as too close (warp.rs MINIMUM_WARP_DISTANCE)
        let (mut scene, _) = scene_with_gate(200_000.0);
        let out = scene.command(SESSION, Command::WarpTo { target_id: GATE, range: 0.0 }, NOON);
        assert!(
            !out.iter().any(|o| matches!(o, Out::Refused { .. })),
            "a warp to a placed gate is refused: {out:?}"
        );
        assert!(scene.pilots[&SESSION].flight.is_some(), "the warp to the gate starts");
    }

    #[test]
    fn a_gate_remains_visible_when_warp_ends_on_the_other_side_of_a_grid_boundary() {
        let mut scene = Scene::new(system());
        let mut ship = spec();
        ship.radius = 1_000.0;
        scene.undock(SESSION, ship, STATION, NOON).unwrap();
        let start = Vec3::new(22_000.0, -60_000_000.0, 1_000.0);
        scene.pilots.get_mut(&SESSION).unwrap().ship.position = start;
        scene.bind(SESSION, NOON);

        let destination = Vec3::new(start.x, 0.0, start.z);
        assert!(place_gate(&mut scene, GATE, destination).is_empty());
        let out = scene.command(SESSION, Command::WarpTo { target_id: GATE, range: 0.0 }, NOON);
        assert!(out.iter().any(|out| matches!(out, Out::Accepted { .. })));

        let mut added = false;
        let mut now = NOON;
        for _ in 0..120 {
            now += TICKS_PER_SECOND;
            added |=
                scene.poll(now).iter().any(|out| action_names(out).iter().any(|name| name == "AddBalls2"));
            if scene.pilots[&SESSION].flight.is_none() {
                break;
            }
        }
        let pilot = &scene.pilots[&SESSION];
        assert!(pilot.flight.is_none());
        assert_ne!(crate::visibility::grid_of(pilot.ship.position), crate::visibility::grid_of(destination));
        assert!(added);
        assert!(scene.deployables[&GATE].watchers.contains(&SESSION));

        let placed = place_gate(&mut scene, GATE + 1, destination);
        assert!(placed.iter().any(|out| action_names(out).iter().any(|name| name == "AddBalls2")));
    }

    #[test]
    fn a_warp_to_a_placed_gate_ends_next_to_it() {
        // A warp to zero aims within appConst.warpJitterRadius of the gate centre.
        let (mut scene, ship0) = scene_with_gate(200_000.0);
        let gate = scene.deployables[&GATE].position;
        scene.command(SESSION, Command::SetSpeedFraction(1.0), NOON);
        scene.command(SESSION, Command::GotoDirection(Vec3::new(ship0.x + 1.0, ship0.y, ship0.z)), NOON);
        let mut now = NOON;
        for _ in 0..5 {
            now += crate::scene::TICKS_PER_SECOND;
            scene.update_state(SESSION, now);
        }
        let out = scene.command(SESSION, Command::WarpTo { target_id: GATE, range: 0.0 }, now);
        assert!(
            !out.iter().any(|o| matches!(o, Out::Refused { .. })),
            "the warp to the gate is refused: {out:?}"
        );
        let Course::Warp { raw_destination, .. } = scene.pilots[&SESSION].ship.course else {
            panic!("missing warp");
        };
        assert!(distance(raw_destination, gate) <= 2_500.0);
        // Stop can cancel alignment. Try to interrupt only after the ship has entered warp.
        for _ in 0..15 {
            now += TICKS_PER_SECOND;
            scene.update_state(SESSION, now);
            if scene.pilots[&SESSION].flight.as_ref().is_some_and(Flight::is_warping) {
                break;
            }
        }
        assert!(scene.pilots[&SESSION].flight.as_ref().is_some_and(Flight::is_warping));
        for command in [Command::Stop, Command::AlignTo { target_id: GATE }] {
            let interrupted = scene.command(SESSION, command, now);
            assert!(
                matches!(interrupted.as_slice(), [Out::Refused { reason: "IN_WARP", .. }]),
                "a stop or align during warp does not interrupt the flight: {interrupted:?}"
            );
            assert!(scene.pilots[&SESSION].flight.is_some(), "the warp continues after the refused order");
        }
        let mut arrival = None;
        for _ in 0..60 {
            now += crate::scene::TICKS_PER_SECOND;
            let update = scene.update_state(SESSION, now);
            arrival = update.iter().find_map(|out| {
                let names = action_names(out);
                names.contains(&"Stop".to_string()).then_some(names)
            });
            if arrival.is_some() {
                break;
            }
        }
        assert_eq!(
            arrival,
            Some(vec![
                "SetBallPosition".to_string(),
                "SetBallVelocity".to_string(),
                "SetSpeedFraction".to_string(),
                "Stop".to_string(),
            ])
        );
        let at = scene.pilots[&SESSION].ship.position;
        assert!(scene.pilots[&SESSION].flight.is_none(), "the warp is over");
        assert!(distance(at, raw_destination) < 1_000.0);
        assert!(distance(at, gate) <= scene.deployables[&GATE].acceleration_gate_reach(spec().radius));

        let next = scene.command(
            SESSION,
            Command::WarpToPoint { destination: Vec3::new(at.x + 200_000.0, at.y, at.z), range: 0.0 },
            now,
        );
        assert!(
            next.iter().any(|out| matches!(out, Out::Accepted { .. })),
            "a second warp is accepted: {next:?}"
        );
    }

    #[test]
    fn keeping_at_activation_range_brings_a_ship_close_enough_to_use_an_acceleration_gate() {
        let reach = crate::deployable::Deployable::GATE_ACTIVATION_RANGE;
        let (mut scene, start) = scene_with_gate(reach + spec().radius + 20.0);
        scene.pilots.get_mut(&SESSION).unwrap().ship.velocity = Vec3::ZERO;
        let destination = Vec3::new(start.x + 200_000.0, start.y, start.z);
        let transit = Command::AccelerationGateTransit { gate_id: GATE, destination };
        assert_eq!(refusal(&scene.command(SESSION, transit, NOON)), "TOO_FAR_FROM_GATE");
        scene.command(SESSION, Command::FollowBall { target_id: GATE, range: reach }, NOON);
        let at = NOON + 5 * TICKS_PER_SECOND;
        let position = scene.ship(SESSION, at).unwrap().position;
        let gate = &scene.deployables[&GATE];
        assert!(distance(position, gate.position) < gate.acceleration_gate_reach(spec().radius));
        let out = scene.command(SESSION, transit, at);
        assert!(out.iter().any(|event| matches!(event, Out::Accepted { command: 34, .. })), "{out:?}");
    }

    #[test]
    fn a_slow_ship_lands_after_gate_transit_and_receives_destiny_updates() {
        let other_grid = 4.0 * crate::visibility::GRID_BOX;
        for (initial_speed, room_distance) in [(0.0, 10.0), (-40.0, 10.0), (0.0, other_grid)] {
            let (mut scene, ship) = scene_with_gate(0.0);
            let pilot = scene.pilots.get_mut(&SESSION).unwrap();
            pilot.ship.spec.mass = 20_000_000.0;
            pilot.ship.spec.agility = 1.0;
            pilot.ship.spec.max_velocity = 100.0;
            pilot.ship.velocity = Vec3::new(initial_speed, 0.0, 0.0);
            let destination = Vec3::new(ship.x + room_distance, ship.y, ship.z);
            if room_distance == other_grid {
                let placed = place_gate(&mut scene, GATE + 1, destination);
                assert!(!placed.iter().any(|out| action_names(out).iter().any(|name| name == "AddBalls2")));
            }
            let started =
                scene.command(SESSION, Command::AccelerationGateTransit { gate_id: GATE, destination }, NOON);
            assert!(started.iter().any(|out| matches!(out, Out::Accepted { command: 34, .. })));

            let warp = scene.pilots[&SESSION].ship.ball().warp_state.unwrap();
            if room_distance == other_grid {
                assert_eq!(warp.effect_stamp, -1.0);
            } else {
                assert_eq!(warp.effect_stamp, f64::from(stamp_at(NOON) - 5));
            }
            let mut updates = Vec::new();
            for second in 1..=60 {
                updates.extend(scene.poll(NOON + second * TICKS_PER_SECOND));
            }
            assert!(scene.pilots[&SESSION].flight.is_none(), "the gate warp did not finish");
            assert!(distance(scene.pilots[&SESSION].ship.position, destination) < 1.0);
            let actions: Vec<_> = started.iter().flat_map(full_actions_of).collect();
            let names: Vec<_> = actions.iter().map(|(name, _)| name.as_str()).collect();
            let gate_fx = if room_distance == other_grid {
                assert_eq!(names, ["OnSpecialFX", "OnSpecialFX", "SetSpeedFraction", "WarpTo"]);
                assert_eq!(actions[1].1[5], text("effects.Warping"));
                &actions[0].1
            } else {
                assert_eq!(names, ["EntityWarpIn", "OnSpecialFX"]);
                &actions[1].1
            };
            assert_eq!(gate_fx[0], id(GATE));
            assert_eq!(gate_fx[3], id(spec().ship_id));
            assert_eq!(gate_fx[5], text("effects.WarpGateEffect"));
            assert!(updates.iter().any(|out| matches!(out, Out::WarpExited { session: SESSION })));
            assert!(updates.iter().any(|out| {
                let actions = action_names(out);
                actions.iter().any(|name| name == "SetBallPosition")
                    && actions.iter().any(|name| name == "Stop")
            }));
            if room_distance == other_grid {
                assert!(updates.iter().any(|out| action_names(out).iter().any(|name| name == "AddBalls2")));
            }
        }
    }

    #[test]
    fn a_transit_through_a_gate_that_is_not_there_is_refused() {
        let (mut scene, ship) = scene_with_gate(1_000.0);
        let far = Vec3::new(ship.x + 1_000_000.0, ship.y, ship.z);
        let out = scene.command(
            SESSION,
            Command::AccelerationGateTransit { gate_id: GATE + 1, destination: far },
            NOON,
        );
        assert_eq!(refusal(&out), "GATE_NOT_FOUND");
    }

    #[test]
    fn a_transit_from_beyond_the_gate_reach_is_refused_and_one_within_it_warps_the_pilot_to_the_other_room() {
        let (mut scene, ship) = scene_with_gate(10_000.0);
        let far = Vec3::new(ship.x + 1_000_000.0, ship.y, ship.z);
        let out = scene.command(
            SESSION,
            Command::AccelerationGateTransit { gate_id: GATE, destination: far },
            NOON,
        );
        assert_eq!(refusal(&out), "TOO_FAR_FROM_GATE");
        assert!(scene.pilots[&SESSION].flight.is_none(), "a refused transit starts no warp");

        let (mut scene, ship) = scene_with_gate(2_000.0);
        let far = Vec3::new(ship.x + 1_000_000.0, ship.y, ship.z);
        let out = scene.command(
            SESSION,
            Command::AccelerationGateTransit { gate_id: GATE, destination: far },
            NOON,
        );
        assert!(
            out.iter().any(|o| matches!(o, Out::Accepted { command: 34, .. })),
            "the transit is accepted: {out:?}"
        );
        assert!(scene.pilots[&SESSION].flight.is_some(), "the pilot is set to warp to the other room");
    }
}
