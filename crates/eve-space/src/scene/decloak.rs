//! A cloak that ends on the simulation's account: a ship or a body close by breaks it, and the pilot is told why (`OnCloakModuleForceDeactivated`, client
//! `cloakingSvc.py`; EVE.js `scene/cloaking.js` `notifyCloakModuleForceDeactivated` and `findCloakProximityTrigger`).
use super::collision_index::{Bounds, CollisionIndex};
use super::*;
use crate::deployable::{Deployable, Role};
use crate::modules::Action;
use crate::wire::dict;

/// The distance, surface to surface, within which another object breaks a cloak (EVE.js `MIN_CLOAKING_DISTANCE_METERS`; the module attributes it reads first,
/// `uncloakRange`, `decloakRange` and `decloakFieldRange`, are in no module of the SDE).
pub const CLOAK_PROXIMITY_METERS: f64 = 2_000.0;

/// Observatory: only ships whose stabilization timer has run out are affected; EVE.js `DEFAULT_CLOAK_STABILIZATION_DURATION_MS`).
/// shortcut: every cloak gets the default fifteen minutes; EVE.js reads each module's stabilizeCloakDuration, which `Action::Cloak` does not carry yet.
pub const CLOAK_STABILIZATION_MS: i64 = 15 * 60 * 1000;

/// separately for each ship.
pub const OBSERVATORY_DECLOAK_PROBABILITY: f64 = 0.4;

/// The notice a Mobile Observatory's ping gives the pilot (EVE.js `processRemoteDecloakPing`).
const OBSERVATORY_NOTICE: &str = "Your cloak has been deactivated by a Mobile Observatory decloaking ping.";

/// The object that broke a cloak.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct CloakTrigger {
    pub item_id: i64,
    pub type_id: i32,
    /// Metres from surface to surface.
    pub distance: f64,
}

/// Why a cloak was ended.
#[derive(Debug, Clone, PartialEq)]
pub enum DecloakCause {
    /// An object came within [`CLOAK_PROXIMITY_METERS`]: the client is told by the type of the object.
    Proximity(CloakTrigger),
    /// Any other cause: the client shows `notice`; `reason` names the cause (EVE.js `decloakReason`).
    Custom { reason: String, notice: String, trigger: CloakTrigger },
}

struct ProximityIndex {
    ships: Vec<SessionId>,
    ship_index: CollisionIndex,
    wrecks: Vec<i64>,
    wreck_index: CollisionIndex,
}

impl ProximityIndex {
    fn new(scene: &Scene) -> Self {
        let ships: Vec<_> = scene.pilots.keys().copied().collect();
        let ship_index = CollisionIndex::new(scene.pilots.values().map(|pilot| {
            let ship = &pilot.ship;
            Bounds::sphere(ship.position, ship.spec.radius.max(0.0).next_up())
        }));
        let wrecks: Vec<_> = scene.wrecks.keys().copied().collect();
        let wreck_index = CollisionIndex::new(
            scene
                .wrecks
                .values()
                .map(|wreck| Bounds::sphere(wreck.position, wreck.radius.max(0.0).next_up())),
        );
        Self { ships, ship_index, wrecks, wreck_index }
    }

    fn trigger(&self, scene: &Scene, session: SessionId, metres: f64) -> Option<CloakTrigger> {
        let ship = &scene.pilots.get(&session)?.ship;
        if !ship.spec.radius.is_finite() || !metres.is_finite() || metres < 0.0 {
            return scene.cloak_trigger(session, metres);
        }
        let bounds = Bounds::sphere(ship.position, (ship.spec.radius.max(0.0) + metres).next_up());
        let mut ship_hits = Vec::new();
        let mut wreck_hits = Vec::new();
        self.ship_index.candidates(bounds, 0, &mut ship_hits);
        self.wreck_index.candidates(bounds, 0, &mut wreck_hits);
        scene.cloak_trigger_from(
            session,
            metres,
            ship_hits
                .into_iter()
                .filter_map(|i| scene.pilots.get(&self.ships[i]).map(|pilot| (self.ships[i], pilot))),
            wreck_hits.into_iter().filter_map(|i| scene.wrecks.get(&self.wrecks[i])),
        )
    }
}

impl Scene {
    /// The nearest ship out of warp, physical body, wreck, cargo container or rock on this grid within `metres` of the ship's surface.
    pub(crate) fn cloak_trigger(&self, session: SessionId, metres: f64) -> Option<CloakTrigger> {
        self.cloak_trigger_from(
            session,
            metres,
            self.pilots.iter().map(|(&id, pilot)| (id, pilot)),
            self.wrecks.values(),
        )
    }

    fn cloak_trigger_from<'a>(
        &'a self,
        session: SessionId,
        metres: f64,
        ship_ids: impl Iterator<Item = (SessionId, &'a Pilot)>,
        wreck_ids: impl Iterator<Item = &'a Wreck>,
    ) -> Option<CloakTrigger> {
        let ship = &self.pilots.get(&session)?.ship;
        let (at, radius) = ([ship.position.x, ship.position.y, ship.position.z], ship.spec.radius);
        let grid = crate::visibility::grid_of(ship.position);
        let ships = ship_ids
            .filter(|(other, pilot)| {
                *other != session && !pilot.flight.as_ref().is_some_and(|flight| flight.is_in_warp_mode())
            })
            .filter_map(|(_, pilot)| {
                let other = &pilot.ship;
                let gap = crate::geo::surface_gap(
                    at,
                    radius,
                    [other.position.x, other.position.y, other.position.z],
                    other.spec.radius,
                )?;
                Some(CloakTrigger { item_id: other.spec.ship_id, type_id: other.spec.type_id, distance: gap })
            });
        let bodies =
            self.system().bodies.iter().filter(|body| body.kind != BodyKind::Belt).filter_map(|body| {
                let gap = crate::geo::surface_gap(
                    at,
                    radius,
                    [body.position.x, body.position.y, body.position.z],
                    body.radius,
                )?;
                Some(CloakTrigger { item_id: body.id, type_id: body.type_id, distance: gap })
            });
        let nearby = |item_id, type_id, position: Vec3, object_radius| {
            if crate::visibility::grid_of(position) != grid {
                return None;
            }
            let distance =
                crate::geo::surface_gap(at, radius, [position.x, position.y, position.z], object_radius)?;
            Some(CloakTrigger { item_id, type_id, distance })
        };
        let wrecks =
            wreck_ids.filter_map(|wreck| nearby(wreck.id, wreck.kind.type_id, wreck.position, wreck.radius));
        let rocks = self
            .asteroids
            .values()
            .filter_map(|rock| nearby(rock.id, rock.type_id, rock.position, rock.radius));
        ships
            .chain(bodies)
            .chain(wrecks)
            .chain(rocks)
            .filter(|trigger| trigger.distance <= metres)
            .min_by(|a, b| a.distance.total_cmp(&b.distance))
    }

    /// A Mobile Observatory's ping (EVE.js `processRemoteDecloakPing`): each cloaked ship of this system whose cloak is no longer stabilized is decloaked with
    /// [`OBSERVATORY_DECLOAK_PROBABILITY`], by its own roll, and told the reason `mobileObservatory`. An observatory that is not anchored here does nothing.
    pub(crate) fn remote_decloak_ping(&mut self, observatory_id: i64, now: i64) -> Vec<Out> {
        let Some(Deployable { role: Role::MobileObservatory { active: true }, spec, .. }) =
            self.deployables.get(&observatory_id)
        else {
            return Vec::new();
        };
        let trigger = CloakTrigger { item_id: observatory_id, type_id: spec.charge_type_id, distance: 0.0 };
        let mut out = Vec::new();
        for session in self.in_entry_order() {
            let Some(pilot) = self.pilots.get(&session) else { continue };
            if pilot.cloak != crate::visibility::CloakState::Cloaked || pilot.cloak_stabilized_until > now {
                continue;
            }
            if self.rng.random() >= OBSERVATORY_DECLOAK_PROBABILITY {
                continue;
            }
            let cause = DecloakCause::Custom {
                reason: "mobileObservatory".to_string(),
                notice: OBSERVATORY_NOTICE.to_string(),
                trigger,
            };
            out.extend(self.force_decloak(session, cause, now));
        }
        out
    }

    /// The cloaked ships that have an object within [`CLOAK_PROXIMITY_METERS`] lose their cloak (a ship in warp keeps a covert one).
    pub(crate) fn decloak_by_proximity(&mut self, now: i64) -> Vec<Out> {
        let cloaked: Vec<_> = self
            .in_entry_order()
            .into_iter()
            .filter(|session| {
                let pilot = &self.pilots[session];
                pilot.cloak == crate::visibility::CloakState::Cloaked
                    && !pilot.flight.as_ref().is_some_and(Flight::is_warping)
            })
            .collect();
        if cloaked.is_empty() {
            return Vec::new();
        }
        let index = (cloaked.len() >= 16).then(|| ProximityIndex::new(self));
        let hit: Vec<(SessionId, CloakTrigger)> = cloaked
            .into_iter()
            .filter_map(|session| {
                let trigger = if let Some(index) = &index {
                    index.trigger(self, session, CLOAK_PROXIMITY_METERS)
                } else {
                    self.cloak_trigger(session, CLOAK_PROXIMITY_METERS)
                }?;
                Some((session, trigger))
            })
            .collect();
        let mut out = Vec::new();
        for (session, trigger) in hit {
            out.extend(self.force_decloak(session, DecloakCause::Proximity(trigger), now));
        }
        out
    }

    /// Ends the cloaking module this session's ship runs and tells the pilot why. The proximity notice goes first, any other after the module has stopped (EVE.js
    /// `forceDecloakEntity`). Nothing happens when the ship is not cloaked by a module.
    pub fn force_decloak(&mut self, session: SessionId, cause: DecloakCause, now: i64) -> Vec<Out> {
        let Some(pilot) = self.pilots.get(&session) else { return Vec::new() };
        if pilot.cloak != crate::visibility::CloakState::Cloaked {
            return Vec::new();
        }
        let Some(module_id) = pilot
            .modules
            .running
            .iter()
            .find(|run| matches!(run.effect.action, Some(Action::Cloak { .. })))
            .map(|run| run.effect.module_id)
        else {
            return Vec::new();
        };
        let (first, notice) = match cause {
            DecloakCause::Proximity(trigger) => (
                true,
                Self::cloak_notice(
                    session,
                    "CloakDeactivatedByProximityToType",
                    [("proximityTypeID", int(i64::from(trigger.type_id)))],
                ),
            ),
            DecloakCause::Custom { reason, notice, trigger } => (
                false,
                Self::cloak_notice(
                    session,
                    "CustomNotify",
                    [
                        ("notify", text(notice)),
                        ("decloakReason", text(reason)),
                        ("itemID", id(trigger.item_id)),
                        ("distanceMeters", real((trigger.distance.max(0.0) * 1000.0).round() / 1000.0)),
                    ],
                ),
            ),
        };
        let ended = self.offline_module(session, module_id, now);
        if first { [vec![notice], ended].concat() } else { [ended, vec![notice]].concat() }
    }

    fn cloak_notice(
        session: SessionId,
        message: &str,
        args: impl IntoIterator<Item = (&'static str, Value)>,
    ) -> Out {
        Out::Notify {
            session,
            name: "OnCloakModuleForceDeactivated",
            id_type: "shipid",
            args: vec![text(message), dict(args)].into(),
        }
    }
}

#[cfg(test)]
#[test]
fn indexed_proximity_matches_exhaustive_search_at_boundaries() {
    use crate::scene::tests::{NOON, spec, system};
    use crate::wreck::{ContainerAnchor, LootRights, WRECK_GROUP, Wreck, WreckKind};
    use std::hint::black_box;
    use std::time::Instant;

    let mut scene = Scene::new(system());
    let edge = crate::visibility::GRID_BOX;
    for i in 0..128 {
        let mut ship = spec();
        ship.ship_id += i;
        ship.character_id += i;
        ship.owner_id = ship.character_id;
        scene
            .enter_in_space(i as u64 + 1, ship, [edge + i as f64 * 30_000.0, 0.0, 0.0], [1.0, 0.0, 0.0], NOON)
            .unwrap();
    }
    scene.pilots.get_mut(&1).unwrap().ship.position.x = edge - 10.0;
    scene.pilots.get_mut(&2).unwrap().ship.position.x = edge + 10.0;
    scene.pilots.get_mut(&2).unwrap().ship.spec.radius = 0.0;
    scene.wrecks.insert(
        42,
        Wreck {
            id: 42,
            group_id: WRECK_GROUP,
            kind: WreckKind { type_id: 1, name: String::new(), graphic_id: None },
            position: Vec3::new(edge - 20.0, 0.0, 0.0),
            direction: Vec3::ZERO,
            radius: 0.0,
            owner_id: 0,
            corporation_id: 0,
            alliance_id: 0,
            war_faction_id: 0,
            rights: LootRights::default(),
            abandoned: false,
            launcher_id: 0,
            is_empty: false,
            rights_known: false,
            expires_at: NOON + TICKS_PER_SECOND,
            pull: None,
            velocity: Vec3::ZERO,
            anchor: ContainerAnchor::Free,
        },
    );
    let index = ProximityIndex::new(&scene);
    for session in 1..=128 {
        assert_eq!(
            index.trigger(&scene, session, CLOAK_PROXIMITY_METERS),
            scene.cloak_trigger(session, CLOAK_PROXIMITY_METERS)
        );
    }
    assert_eq!(index.trigger(&scene, 1, CLOAK_PROXIMITY_METERS).unwrap().item_id, spec().ship_id + 1);
    for radius in [0.0, -10.0, f64::INFINITY, f64::NAN] {
        scene.pilots.get_mut(&2).unwrap().ship.spec.radius = radius;
        let current = ProximityIndex::new(&scene);
        assert_eq!(
            current.trigger(&scene, 1, CLOAK_PROXIMITY_METERS),
            scene.cloak_trigger(1, CLOAK_PROXIMITY_METERS)
        );
    }
    scene.pilots.get_mut(&2).unwrap().ship.spec.radius = 0.0;
    scene.wrecks.get_mut(&42).unwrap().position.x = edge + 1.0;
    let current = ProximityIndex::new(&scene);
    assert_eq!(
        current.trigger(&scene, 1, CLOAK_PROXIMITY_METERS),
        scene.cloak_trigger(1, CLOAK_PROXIMITY_METERS)
    );
    for count in [1, 8, 16, 128] {
        let start = Instant::now();
        for _ in 0..20 {
            for session in 1..=count {
                black_box(scene.cloak_trigger(session, CLOAK_PROXIMITY_METERS));
            }
        }
        let original = start.elapsed();
        let start = Instant::now();
        for _ in 0..20 {
            let index = ProximityIndex::new(&scene);
            for session in 1..=count {
                black_box(index.trigger(&scene, session, CLOAK_PROXIMITY_METERS));
            }
        }
        eprintln!(
            "decloak selection: original {original:?}, indexed {:?} ({count} searches, 128 ships, 20 runs)",
            start.elapsed()
        );
    }
}
