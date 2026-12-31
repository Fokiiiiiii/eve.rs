//! NPC ships in a scene: ships that nobody flies. The scene knows them as pilots under sessions of their own (numbered from [`NPC_SESSION_BASE`], far
//! above any the host gives a player), so a ship's motion, warp, locks, modules and health work the same for both and a player sees an NPC as it sees
//! any other ship. What differs is what the client is told about one: its ball has no session and is not interactive, its slim item has no name, and
//! nothing is ever sent to an NPC (`Out`s for an NPC's session are dropped where the scene meets the host, `Sim`).
pub(crate) mod electronic;

use eve_destiny::Vec3;

use crate::brains::{Brains, GiveError};
use crate::modules::Modules;
use crate::motion::Target;
use crate::scene::{Out, Pilot, Scene, SessionId};
use crate::ship::{Course, NpcIdentity, Ship, ShipSpec};

/// The session number the first NPC of a scene is known by.
pub const NPC_SESSION_BASE: SessionId = 1 << 62;
pub(crate) const FIGHTER_SESSION_BASE: SessionId = 1 << 63;
static NEXT_FIGHTER_SESSION: std::sync::atomic::AtomicU64 =
    std::sync::atomic::AtomicU64::new(FIGHTER_SESSION_BASE);

/// The id the first entity group of a scene has.
pub const NPC_GROUP_BASE: i64 = 9_000_000_000;

/// What `findGroupIdForItem` answers for an item that is in no group (`INVALID_GROUP_ID`).
pub const NO_GROUP: i64 = eve_behaviors::env::INVALID_GROUP_ID;

#[derive(Clone, Copy)]
pub(crate) enum NpcBehavior<'a> {
    Scripted(&'a str),
    Concord(i64),
}

/// Whether a session is an NPC's.
pub fn is_npc_session(session: SessionId) -> bool {
    session >= NPC_SESSION_BASE
}

pub(crate) fn npc_self_repair_module_id(effect_id: i32) -> i64 {
    i64::MIN + i64::from(effect_id)
}

pub(crate) fn npc_self_repair_effect(
    module_type: i32,
    repair: crate::ship::NpcSelfRepair,
    repeat: i32,
) -> crate::modules::Effect {
    let (layer, when) = if repair.is_armor() {
        (crate::health::Layer::Armor, crate::modules::Applies::CycleEnd)
    } else {
        (crate::health::Layer::Shield, crate::modules::Applies::CycleStart)
    };
    crate::modules::Effect {
        rules: Default::default(),
        burns_fuel: false,
        module_id: npc_self_repair_module_id(repair.effect_id),
        module_type,
        effect_id: repair.effect_id,
        fx: String::new(),
        duration_ms: repair.cycle_ms,
        capacitor_need: repair.capacitor_cost,
        fallback_capacitor_need: 0.0,
        repeat: repeat.max(1),
        target_id: 0,
        turret: None,
        action: Some(crate::modules::Action::Repair { layer, amount: repair.amount, when }),
        on: None,
        off: None,
        on_changes: Vec::new(),
        off_changes: Vec::new(),
    }
}

/// Where an NPC comes into a scene and how it is moving.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct NpcPlace {
    pub position: Vec3,
    pub velocity: Vec3,
    /// A unit vector.
    pub direction: Vec3,
    pub speed_fraction: f64,
    pub course: Course,
}

impl NpcPlace {
    /// At rest at a place.
    pub fn at_rest(position: Vec3) -> Self {
        Self {
            position,
            velocity: Vec3::ZERO,
            direction: Vec3::new(1.0, 0.0, 0.0),
            speed_fraction: 0.0,
            course: Course::Stop,
        }
    }
}

impl Scene {
    /// An NPC ship comes into the scene: the pilots that have bound the ballpark and can see it are sent it. The session it is known by, and what
    /// is told.
    pub fn spawn_npc(
        &mut self,
        spec: ShipSpec,
        identity: NpcIdentity,
        place: NpcPlace,
        now: i64,
    ) -> (SessionId, Vec<Out>) {
        let session = self.insert_npc(spec, identity, place, now);
        (session, self.announce_arrival(session, now))
    }

    /// As [`Scene::spawn_npc`], with the scripted behavior of that name running its brain (`ScriptedBehaviorLoader`, item scope: `"dps"`,
    /// `"sleep"`, ...). An NPC that cannot be given the behavior is not made.
    pub fn spawn_npc_with_behavior(
        &mut self,
        spec: ShipSpec,
        identity: NpcIdentity,
        place: NpcPlace,
        behavior: &str,
        now: i64,
    ) -> Result<(SessionId, Vec<Out>), GiveError> {
        self.spawn_npc_in_group(spec, identity, place, behavior, None, now)
    }

    /// As [`Scene::spawn_npc_with_behavior`], as a member of an entity group (`None`: a group of its own, made for it).
    pub fn spawn_npc_in_group(
        &mut self,
        spec: ShipSpec,
        identity: NpcIdentity,
        place: NpcPlace,
        behavior: &str,
        group: Option<i64>,
        now: i64,
    ) -> Result<(SessionId, Vec<Out>), GiveError> {
        self.spawn_npc_with_brain(spec, identity, place, NpcBehavior::Scripted(behavior), group, now)
    }

    pub(crate) fn spawn_npc_with_brain(
        &mut self,
        spec: ShipSpec,
        identity: NpcIdentity,
        place: NpcPlace,
        behavior: NpcBehavior<'_>,
        group: Option<i64>,
        now: i64,
    ) -> Result<(SessionId, Vec<Out>), GiveError> {
        let session = self.insert_npc(spec, identity, place, now);
        if let Err(error) = self.give_behavior_in_group(session, behavior, group) {
            self.pilots.remove(&session);
            return Err(error);
        }
        Ok((session, self.announce_arrival(session, now)))
    }

    /// Gives the NPC a brain that runs the scripted behavior of that name, in a group of its own.
    pub fn give_behavior(&mut self, session: SessionId, behavior: &str) -> Result<(), GiveError> {
        self.give_behavior_in_group(session, NpcBehavior::Scripted(behavior), None)
    }

    /// The id of a new entity group of this scene.
    pub fn new_entity_group(&mut self) -> i64 {
        self.group_sequence += 1;
        NPC_GROUP_BASE + self.group_sequence as i64
    }

    fn give_behavior_in_group(
        &mut self,
        session: SessionId,
        behavior: NpcBehavior<'_>,
        group: Option<i64>,
    ) -> Result<(), GiveError> {
        let name = match behavior {
            NpcBehavior::Scripted(name) => name,
            NpcBehavior::Concord(_) => crate::brains::CONCORD_RESPONSE,
        };
        let Some(pilot) = self.pilots.get(&session) else {
            return Err(GiveError::Unknown(name.to_string()));
        };
        let mut ship = pilot.ship.clone();
        if name == crate::brains::WORMHOLE_DRIFTER {
            ship.turbo_shield = Some(crate::ship::TurboShield::Active);
            self.pilots.get_mut(&session).unwrap().ship.turbo_shield = ship.turbo_shield;
        }
        let system_id = i64::from(self.system().id);
        let group = group.unwrap_or_else(|| self.new_entity_group());

        let in_zone = crate::pochven_population::is_zone(self.system().id);
        let owners =
            crate::pochven_population::owners_for(name, i64::from(ship.spec.corporation_id), in_zone);
        self.brains
            .get_or_insert_with(Box::default)
            .give(session, &ship, system_id, behavior, group, owners)?;
        self.pilots.get_mut(&session).expect("resident NPC").concord_target = match behavior {
            NpcBehavior::Concord(target) => Some(target),
            _ => None,
        };
        Ok(())
    }

    pub(crate) fn reuse_concord(&mut self, target: i64, allow_departure: bool, now: i64) -> (i64, Vec<Out>) {
        let Some(target_session) = self.session_of(target) else { return (0, Vec::new()) };
        let target_pilot = &self.pilots[&target_session];
        if is_npc_session(target_session) || target_pilot.ship.spec.type_id == 670 {
            return (0, Vec::new());
        }
        if self.pilots.values().any(|pilot| pilot.concord_target == Some(target)) {
            return (3, Vec::new());
        }
        self.settle_pilot(target_session, now);
        let position = self.pilots[&target_session].ship.position;
        const RESPONSE_RANGE_SQUARED: f64 = 150_000.0 * 150_000.0;
        let nearest = self
            .pilots
            .values()
            .filter_map(|responder| {
                let previous = responder.concord_target?;
                if self.session_of(previous).is_some() {
                    return None;
                }
                let at = responder.ship.position;
                let distance =
                    (at.x - position.x).powi(2) + (at.y - position.y).powi(2) + (at.z - position.z).powi(2);
                Some((previous, distance))
            })
            .min_by(|left, right| left.1.total_cmp(&right.1));
        let Some((previous, distance)) = nearest else { return (0, Vec::new()) };
        let nearby = distance <= RESPONSE_RANGE_SQUARED;
        if !nearby && !allow_departure {
            return (0, Vec::new());
        }
        let squad: Vec<_> = self
            .pilots
            .iter()
            .filter(|(_, pilot)| pilot.concord_target == Some(previous))
            .map(|(&session, pilot)| (session, pilot.ship.spec.ship_id))
            .collect();
        let mut out = Vec::new();
        if nearby {
            for (session, _) in squad {
                self.give_behavior_in_group(session, NpcBehavior::Concord(target), None)
                    .expect("CONCORD has a built-in behavior");
            }
            return (1, out);
        }

        for (session, ship) in squad {
            out.extend(self.leave(session, crate::scene::Departure::Docked, now).unwrap_or_default());
            out.extend(self.remove_sim_damageable_entity(ship));
        }
        (2, out)
    }

    pub(crate) fn insert_npc(
        &mut self,
        spec: ShipSpec,
        identity: NpcIdentity,
        place: NpcPlace,
        now: i64,
    ) -> SessionId {
        self.npc_sequence += 1;
        // Fighter sessions are returned to the host and must be unique across all scenes.
        let session =
            if identity.drone.as_ref().is_some_and(|link| link.kind == crate::ship::CompanionKind::Fighter) {
                NEXT_FIGHTER_SESSION.fetch_add(1, std::sync::atomic::Ordering::Relaxed)
            } else {
                NPC_SESSION_BASE + self.npc_sequence
            };
        let modules = Modules::with_charge(
            spec.capacitor_capacity,
            spec.capacitor_recharge_s,
            spec.condition.charge,
            now,
        );
        let ship = Ship::new(
            spec,
            place.position,
            place.velocity,
            place.direction,
            place.speed_fraction,
            place.course,
            now,
        )
        .as_npc(identity);
        let entered = self.next_entry();
        self.pilots.insert(session, Pilot::new(ship, modules, entered, now, 0));
        session
    }

    /// The session of the ship with this item id.
    pub(crate) fn session_of(&self, ship_id: i64) -> Option<SessionId> {
        self.pilots.session_of(ship_id)
    }

    /// What a ship of the scene is to a ship that follows or orbits it: where it is and how big.
    pub(crate) fn target_of_ship(&self, session: SessionId) -> Option<Target> {
        let ship = &self.pilots.get(&session)?.ship;
        Some(Target { position: ship.position, radius: ship.spec.radius, velocity: ship.velocity })
    }

    /// What a ship of the session may follow, orbit or align to: a body of the system, a wreck or a can that lies in the scene, or another ship of the scene.
    pub(crate) fn target_of(&self, target_id: i64, session: SessionId) -> Option<Target> {
        if let Some(body) = self.system().body(target_id) {
            return Some(Target::at_rest(body.position, body.radius));
        }
        if let Some(wreck) = self.wrecks.get(&target_id) {
            return Some(Target::at_rest(wreck.position, wreck.radius));
        }
        if let Some(rock) = self.asteroids.get(&target_id) {
            return self
                .asteroid_visible_to(session, rock)
                .then(|| Target::at_rest(rock.position, rock.radius));
        }
        if let Some(trace) = self.abyssal_traces.get(&target_id) {
            let [x, y, z] = trace.position;
            return self
                .pilots
                .get(&session)?
                .sees_abyssal_traces
                .contains(&target_id)
                .then(|| Target::at_rest(Vec3::new(x, y, z), trace.radius));
        }
        if let Some(deployable) = self.deployables.get(&target_id).filter(|deployable| {
            !matches!(
                &deployable.role,
                crate::deployable::Role::DeadspacePocket | crate::deployable::Role::JumpBridge { .. }
            )
        }) {
            return Some(Target::at_rest(deployable.position, deployable.spec.radius));
        }
        let other = self.session_of(target_id).filter(|other| *other != session)?;
        self.can_track_ship(session, other).then(|| self.target_of_ship(other))?
    }

    pub(crate) fn can_track_ship(&self, session: SessionId, other: SessionId) -> bool {
        if is_npc_session(session) {
            return self
                .pilots
                .get(&other)
                .is_some_and(|pilot| pilot.effective_cloak() != crate::visibility::CloakState::Cloaked);
        }
        self.visible_to(session, other)
    }

    /// The item ids of the ships, in the order they came into the scene.
    pub(crate) fn in_entry_order_ships(&self) -> Vec<i64> {
        self.in_entry_order().into_iter().map(|session| self.pilots[&session].ship.spec.ship_id).collect()
    }

    /// The trees of the NPCs.
    pub fn brains(&self) -> Option<&Brains> {
        self.brains.as_deref()
    }

    /// Runs the brains (`Brains::run`): what they order is done to the ships, and what the host has to hear is given back.
    pub(crate) fn tick_brains(&mut self, now: i64) -> Vec<Out> {
        let Some(mut brains) = self.brains.take() else {
            self.aggressions.clear();
            self.destroyed.clear();
            return Vec::new();
        };
        if brains.is_empty() && !brains.has_spawned_drones() {
            // no tree to hear of the offensive acts and the ships lost since the last poll: they are of no use to anyone
            self.aggressions.clear();
            self.destroyed.clear();
            self.brains = Some(brains);
            return Vec::new();
        }
        let mut out = brains.run(self, now);
        let repairs_started = std::time::Instant::now();
        out.extend(self.sync_npc_self_repairs(now, &brains));
        out.extend(self.tick_npc_ewar(now));
        let repairs_elapsed = repairs_started.elapsed();
        if repairs_elapsed.as_secs() >= 1 {
            eprintln!(
                "eve-sim: NPC self-repair sync in system {} took {:.2} s",
                self.system().id,
                repairs_elapsed.as_secs_f64()
            );
        }
        if let Some(spawned) = self.brains.replace(brains).filter(|spawned| !spawned.is_empty())
            && let Some(mine) = self.brains.as_mut()
        {
            mine.absorb(*spawned);
        }
        out
    }

    /// Keeps NPC hull self-repair effects on their SDE-defined module cycles while combat has a locked target.
    fn sync_npc_self_repairs(&mut self, now: i64, brains: &Brains) -> Vec<Out> {
        let mut out = Vec::new();
        for session in self.npc_sessions() {
            let Some(pilot) = self.pilots.get(&session) else { continue };
            let Some(identity) = pilot.ship.npc.as_ref() else { continue };
            if identity.self_repairs.iter().any(|repair| !repair.is_valid())
                || identity.self_repairs.iter().enumerate().any(|(i, repair)| {
                    identity.self_repairs[..i].iter().any(|prior| prior.effect_id == repair.effect_id)
                })
            {
                continue;
            }
            if brains.has_active_tank(session) {
                continue;
            }
            let repairs = identity.self_repairs.clone();
            let target_exists = !self.locked_by(session).is_empty();
            let module_type = pilot.ship.spec.type_id;

            for repair in repairs {
                let module_id = npc_self_repair_module_id(repair.effect_id);
                let (running, pending) = self.pilots.get(&session).map_or((false, false), |pilot| {
                    (
                        pilot.modules.running.iter().any(|run| run.effect.module_id == module_id),
                        pilot.modules.active_or_pending_effects().any(|effect| effect.module_id == module_id)
                            && !pilot.modules.running.iter().any(|run| run.effect.module_id == module_id),
                    )
                });
                if !target_exists {
                    if pending {
                        out.extend(self.deactivate(session, module_id, now));
                    } else if running {
                        out.extend(self.offline_module(session, module_id, now));
                    }
                    continue;
                }
                if running || pending {
                    continue;
                }
                let effect = npc_self_repair_effect(module_type, repair, i32::MAX);
                out.extend(self.activate(session, effect, now));
            }
        }
        out
    }

    /// The sessions of the NPCs in the scene, in the order they came.
    pub fn npc_sessions(&self) -> Vec<SessionId> {
        self.in_entry_order().into_iter().filter(|session| is_npc_session(*session)).collect()
    }

    /// The sessions of the players in the scene, in the order they came.
    pub fn player_sessions(&self) -> Vec<SessionId> {
        self.in_entry_order().into_iter().filter(|session| !is_npc_session(*session)).collect()
    }

    pub fn remove_npc(&mut self, session: SessionId, now: i64) -> Option<Vec<Out>> {
        if !is_npc_session(session) {
            return None;
        }
        let entity_id = self.pilots.get(&session)?.ship.spec.ship_id;
        let mut out = self.leave_without_scene_cleanup(session, crate::scene::Departure::Docked, now)?;
        if let Some(removed) = self.remove_sim_damageable_entity(entity_id) {
            out.push(removed);
        }
        Some(out)
    }

    /// Removes non-drone NPCs from a public scene kept solely for abandoned player drones.
    pub(crate) fn remove_non_drone_npcs(&mut self, now: i64) -> Vec<Out> {
        let sessions: Vec<_> = self
            .npc_sessions()
            .into_iter()
            .filter(|session| {
                self.pilots
                    .get(session)
                    .is_some_and(|pilot| pilot.ship.npc.as_ref().is_some_and(|npc| npc.drone.is_none()))
            })
            .collect();
        if sessions.is_empty() {
            return Vec::new();
        }

        self.empire_sentries_populated = false;
        self.pochven = crate::pochven_population::Population::default();
        let mut out = Vec::new();
        for session in sessions {
            out.extend(self.remove_npc(session, now).unwrap_or_default());
        }
        out
    }
}

#[cfg(test)]
mod tests;
