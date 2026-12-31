//! The scan targets of a scene for the host's probe scans (command 27, protocol 52). The host decides what each one is worth; the scene says what is there.
//! A target is a ship (a player's or an NPC's), a drone or a fighter squadron (the companions of a ship), or a deployable a probe can scan: a cynosural field,
//! scanned with probes"). Wrecks, containers, asteroids, missiles, the scanner probes and the other deployables are not targets.
use crate::deployable::Role;
use crate::link::ScanTarget;
use crate::scene::{Command, Out, Scene, SessionId};
use crate::ship::CompanionKind;
use crate::visibility::CloakState;

/// The kinds of a scan target, as the wire numbers them.
pub const KIND_SHIP: u8 = 1;
pub const KIND_DRONE: u8 = 2;
pub const KIND_FIGHTER: u8 = 3;
pub const KIND_DEPLOYABLE: u8 = 4;

impl Scene {
    pub(super) fn scan_inhibited(&self, p: eve_destiny::Vec3, now: i64) -> bool {
        self.deployables.values().any(|unit| {
            let Role::MobileUtility { active: true, range } = unit.role else { return false };
            unit.spec.group_id == 1275
                && unit.ends_at > now
                && (p.x - unit.position.x).hypot(p.y - unit.position.y).hypot(p.z - unit.position.z) <= range
        })
    }

    /// The scan targets the pilot of `session` can scan now: every other ship in the scene that is not cloaked, and the deployables that are still in their life.
    pub(super) fn scan_targets(&mut self, session: SessionId, now: i64) -> Vec<Out> {
        let command = Command::ScanTargets.code();
        let Some(own) = self.pilots.get(&session).map(|pilot| pilot.ship.spec.ship_id) else {
            return vec![Out::Refused { session, command, reason: "NO_SHIP_IN_SPACE" }];
        };
        let mut targets = Vec::new();
        for pilot in self.pilots.values() {
            if pilot.ship.spec.ship_id == own
                || self.scan_inhibited(pilot.ship.position, now)
                || !matches!(pilot.effective_cloak(), CloakState::Uncloaked)
            {
                continue;
            }
            let kind = match pilot.ship.npc.as_ref().and_then(|npc| npc.drone.as_ref()).map(|link| link.kind)
            {
                Some(CompanionKind::Drone) => KIND_DRONE,
                Some(CompanionKind::Fighter) => KIND_FIGHTER,
                None => KIND_SHIP,
            };
            let p = pilot.ship.position;
            targets.push(ScanTarget {
                id: pilot.ship.spec.ship_id,
                kind,
                type_id: pilot.ship.spec.type_id,
                position: [p.x, p.y, p.z],
            });
        }
        for deployable in self.deployables.values() {
            let scannable = matches!(
                deployable.role,
                Role::CynoField
                    | Role::FilamentTrace
                    | Role::CynoInhibitor { .. }
                    | Role::MobileWarpSource { .. }
                    | Role::MobileUtility { .. }
                    | Role::CynoBeacon { .. }
            );
            if scannable && deployable.ends_at > now {
                let p = deployable.position;
                targets.push(ScanTarget {
                    id: deployable.id,
                    kind: KIND_DEPLOYABLE,
                    type_id: deployable.spec.charge_type_id,
                    position: [p.x, p.y, p.z],
                });
            }
        }
        for body in
            self.system().bodies.iter().filter(|body| body.group_id == crate::world::MOBILE_DEPOT_GROUP)
        {
            targets.push(ScanTarget {
                id: body.id,
                kind: KIND_DEPLOYABLE,
                type_id: body.type_id,
                position: [body.position.x, body.position.y, body.position.z],
            });
        }
        targets.extend(self.abyssal_traces.values().map(|trace| ScanTarget {
            id: trace.item_id,
            kind: KIND_DEPLOYABLE,
            type_id: trace.type_id,
            position: trace.position,
        }));
        targets.sort_by_key(|target| target.id);
        vec![Out::ScanTargets { session, command, targets }]
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::link::{DisruptorPlacement, ProbePlacement};
    use crate::scene::tests::{NOON, STATION, spec, system};

    const A: SessionId = 7;
    const B: SessionId = 8;
    const SECOND: i64 = 10_000_000;
    const PROBE: i64 = 990_000_000_001;
    const DISRUPTOR: i64 = 990_000_000_002;

    /// Two ships in a system, both bound and settled: `A` (the scene's own) and `B` (another ship, another character).
    fn two_ships() -> (Scene, i64, i64) {
        let mut scene = Scene::new(system());
        let mut other = spec();
        other.ship_id += 4;
        other.character_id += 1;
        other.owner_id += 1;
        let (own_id, other_id) = (spec().ship_id, other.ship_id);
        scene.undock(A, spec(), STATION, NOON).unwrap();
        scene.bind(A, NOON);
        scene.undock(B, other, STATION, NOON).unwrap();
        scene.bind(B, NOON);
        scene.poll(NOON + 40 * SECOND);
        (scene, own_id, other_id)
    }

    fn targets_for(scene: &mut Scene, session: SessionId, at: i64) -> Vec<ScanTarget> {
        scene
            .command(session, Command::ScanTargets, at)
            .into_iter()
            .find_map(|out| match out {
                Out::ScanTargets { targets, .. } => Some(targets),
                _ => None,
            })
            .expect("a scan target answer")
    }

    #[test]
    fn a_public_trace_can_be_scanned_and_followed_until_removed() {
        let (mut scene, _, _) = two_ships();
        let now = NOON + 40 * SECOND;
        let p = scene.pilots[&A].ship.position;
        let trace = crate::link::AbyssalTrace {
            solar_system_id: scene.solar_system_id(),
            item_id: 98901,
            type_id: 48964,
            group_id: 1991,
            category_id: 2,
            owner_id: spec().owner_id,
            radius: 50.0,
            position: [p.x + 2000.0, p.y, p.z],
            velocity: [0.0; 3],
            direction: [1.0, 0.0, 0.0],
            target_point: None,
            speed_fraction: 0.0,
            game_mode_id: 2,
            filament_type_id: 47761,
            difficulty_tier: 1,
            expires_at_ms: i64::MAX,
        };
        let (_, out) = scene.ensure_abyssal_trace(trace.clone(), now).unwrap();
        let slim = format!("{out:?}");
        assert!(slim.contains("abyssFilamentTypeID") && slim.contains("gameModeID"));
        assert!(
            targets_for(&mut scene, A, now)
                .iter()
                .any(|t| t.id == trace.item_id && t.position == trace.position)
        );
        let on_scan = |scene: &mut Scene| {
            scene.command(B, Command::DirectionalScan, now).iter().any(|event| {
                matches!(event, Out::DirectionalTargets { targets, .. } if targets.iter().any(|t|
                    t.id == trace.item_id && t.position == trace.position && t.type_id == trace.type_id))
            })
        };
        assert!(on_scan(&mut scene));
        let follow = Command::FollowBall { target_id: trace.item_id, range: 0.0 };
        assert!(matches!(scene.command(A, follow, now).last(), Some(Out::Accepted { .. })));
        scene.remove_abyssal_trace(trace.item_id, now);
        assert_eq!(scene.pilots[&A].ship.course, crate::ship::Course::Stop);
        assert!(!on_scan(&mut scene));
        assert!(!targets_for(&mut scene, A, now).iter().any(|t| t.id == trace.item_id));
    }

    #[test]
    fn a_pilot_is_offered_the_other_ships_and_the_scannable_deployables_and_not_its_own_ship_or_a_probe() {
        let (mut scene, own, other) = two_ships();
        scene.place_probe(
            ProbePlacement {
                flight: None,
                probe_id: PROBE,
                solar_system_id: 30_000_142,
                name: "Core Scanner Probe I".to_string(),
                type_id: 30_013,
                group_id: 479,
                position: [1.0, 2.0, 3.0],
                radius: 40.0,
                owner_id: spec().owner_id,
                corporation_id: 0,
                alliance_id: 0,
                ship_id: own,
            },
            NOON,
        );
        scene.place_disruptor(
            DisruptorPlacement {
                deployable_id: DISRUPTOR,
                solar_system_id: 30_000_142,
                name: "Mobile Small Warp Disruptor I".to_string(),
                type_id: 12_198,
                group_id: 361,
                position: [5_000.0, 0.0, 0.0],
                radius: 70.0,
                range: 10_000.0,
                active: true,
                owner_id: spec().owner_id,
                corporation_id: 0,
                alliance_id: 0,
                ship_id: own,
            },
            NOON,
        );
        let targets = targets_for(&mut scene, A, NOON + 41 * SECOND);
        let ids: Vec<i64> = targets.iter().map(|t| t.id).collect();
        assert!(ids.contains(&other), "the other ship is a target: {targets:?}");
        assert!(ids.contains(&DISRUPTOR), "the mobile warp disruptor is a target: {targets:?}");
        assert!(!ids.contains(&own), "the pilot's own ship is not: {targets:?}");
        assert!(!ids.contains(&PROBE), "a scanner probe is not: {targets:?}");
        let ship = targets.iter().find(|t| t.id == other).unwrap();
        assert_eq!((ship.kind, ship.type_id), (KIND_SHIP, spec().type_id));
        let disruptor = targets.iter().find(|t| t.id == DISRUPTOR).unwrap();
        assert_eq!((disruptor.kind, disruptor.type_id), (KIND_DEPLOYABLE, 12_198));
    }

    #[test]
    fn mobile_utilities_activate_in_range_and_jump_only_after_the_spool() {
        let (mut scene, own, other) = two_ships();
        let now = NOON + 41 * SECOND;
        let p = scene.pilots[&B].ship.position;
        let mut placement = DisruptorPlacement {
            deployable_id: DISRUPTOR,
            solar_system_id: 30_000_142,
            name: "Mobile Scan Inhibitor".into(),
            type_id: 33_582,
            group_id: 1275,
            position: [p.x + 1000.0, p.y, p.z],
            radius: 50.0,
            range: 30_000.0,
            active: false,
            owner_id: spec().owner_id,
            corporation_id: 0,
            alliance_id: 0,
            ship_id: own,
        };
        scene.place_disruptor(placement.clone(), now);
        assert!(targets_for(&mut scene, A, now).iter().any(|t| t.id == other));
        scene.set_disruptor_active(DISRUPTOR, true);
        let hidden = targets_for(&mut scene, A, now);
        assert!(!hidden.iter().any(|t| t.id == other));
        assert!(hidden.iter().any(|t| t.id == DISRUPTOR));
        let scan = scene.directional_targets(A, now);
        assert!(matches!(&scan[..], [Out::DirectionalTargets { targets, .. }]
            if targets.iter().all(|t| t.id != other)));
        scene.remove_field(DISRUPTOR, now);
        assert!(targets_for(&mut scene, A, now).iter().any(|t| t.id == other));
        placement.group_id = 1276;
        placement.active = true;
        placement.range = 5000.0;
        scene.place_disruptor(placement, now);
        assert!(matches!(scene.start_mobile_jump(B, DISRUPTOR, now)[0], Out::Accepted { .. }));
        assert!(matches!(scene.start_mobile_jump(B, DISRUPTOR, now)[0], Out::Refused { .. }));
        scene.finish_mobile_jumps(now + 11 * SECOND);
        assert!(scene.pilots[&B].mobile_jump.is_some());
        let before = scene.ship(B, now + 12 * SECOND).unwrap().position;
        scene.finish_mobile_jumps(now + 12 * SECOND);
        let after = scene.pilots[&B].ship.position;
        let travelled = (after.x - before.x).hypot(after.y - before.y).hypot(after.z - before.z);
        assert!((travelled - 100_000.0).abs() < 0.01);
    }

    #[test]
    fn a_cloaked_ship_is_not_offered_to_a_probe() {
        let (mut scene, _own, other) = two_ships();
        scene.pilots.get_mut(&B).unwrap().cloak = CloakState::Cloaked;
        let targets = targets_for(&mut scene, A, NOON + 41 * SECOND);
        assert!(targets.iter().all(|t| t.id != other), "a cloaked ship is not a target: {targets:?}");
    }
}
