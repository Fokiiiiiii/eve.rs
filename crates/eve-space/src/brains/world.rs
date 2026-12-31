//! The scene as the world an NPC's tree acts in (`eve_behaviors::env::World`): what a task asks of the server's ballpark, dogma engine, inventory and
//! the rest is answered from the scene, and what it orders is done to the scene's ships. Each trait is answered as far as the scene has the thing
//! (`ballpark.rs`); what it has not is left at the trait's default, the answer of a world with nothing of the kind.
use std::cell::RefCell;
use std::collections::{BTreeMap, BTreeSet};

use eve_behaviors::env::{Entities, Inventory, InventoryItem, Logging, Random, Universe};
use eve_behaviors::events::{Subject, message};
use eve_behaviors::tree::Shared;
use eve_behaviors::value::Value;

use super::ballpark::{ProximityView, bubble_of};
use super::{NotifyTarget, RangeNotification, WorldState};
use crate::npc::is_npc_session;
use crate::pochven;
use crate::scene::{Command, Out, Scene, SessionId};

/// A scene, the moment it is at, and what the world has to tell the host.
pub struct SceneWorld<'a> {
    pub(crate) scene: &'a mut Scene,
    pub(crate) now: i64,
    pub(crate) out: &'a mut Vec<Out>,
    pub(crate) state: &'a mut WorldState,
    pub(super) proximity: RefCell<Option<ProximityView>>,
}

impl<'a> SceneWorld<'a> {
    #[cfg(test)]
    pub(crate) fn new(
        scene: &'a mut Scene,
        now: i64,
        out: &'a mut Vec<Out>,
        state: &'a mut WorldState,
    ) -> Self {
        scene.settle_all(now);
        Self::from_settled(scene, now, out, state)
    }

    /// The poll has already moved the ships to `now`.
    pub(super) fn from_settled(
        scene: &'a mut Scene,
        now: i64,
        out: &'a mut Vec<Out>,
        state: &'a mut WorldState,
    ) -> Self {
        Self { scene, now, out, state, proximity: RefCell::new(None) }
    }

    /// The session of the ship with this item id.
    pub(crate) fn session_of(&self, ship_id: i64) -> Option<SessionId> {
        match self.proximity.borrow().as_ref() {
            Some(view) => view.session_of(ship_id),
            None => self.scene.session_of(ship_id),
        }
    }

    /// What a ship of the scene is ordered to do: the players who see it are told and what the host must hear is kept; what is for an NPC is not.
    pub(crate) fn command(&mut self, ball_id: i64, command: Command) {
        let Some(session) = self.session_of(ball_id) else { return };
        let told = self.scene.command(session, command, self.now);
        self.invalidate_proximity();
        self.out.extend(told.into_iter().filter(|out| !is_npc_session(out.session())));
    }

    /// A career leader approaches the pilot and leaves when the pilot starts a target lock.
    pub(super) fn career_evasion(
        &mut self,
        session: SessionId,
        prior: super::Evasion,
    ) -> Option<super::Evasion> {
        use super::Evasion::{Aligning, Approach, Warping};
        use crate::ship::Course;
        use eve_destiny::Vec3;
        const APPROACH_RANGE: f64 = 150_000.0;

        let pilot = self.scene.pilots.get(&session)?;
        if let Some(flight) = pilot.flight.as_ref() {
            if flight.is_warping() {
                return Some(Warping);
            }
            if !flight.is_coasting() {
                return Some(prior);
            }
        }
        if matches!(prior, Warping) {
            return None;
        }

        let ship = &pilot.ship;
        let id = ship.spec.ship_id;
        let position = ship.position;
        let bubble = super::ballpark::local_ship_bubble(ship);
        let mut being_locked = false;
        let player = self
            .scene
            .pilots
            .iter()
            .filter(|(session, pilot)| {
                !is_npc_session(**session)
                    && pilot.ship.spec.character_id > 0
                    && pilot.cloak == crate::visibility::CloakState::Uncloaked
                    && super::ballpark::local_ship_bubble(&pilot.ship) == bubble
                    && !self.scene.unpiloted.contains_key(&pilot.ship.spec.ship_id)
            })
            .filter_map(|(_, pilot)| {
                being_locked |= pilot.targeting.all_targets().any(|target| target == id);
                let at = pilot.ship.position;
                let range = distance([position.x, position.y, position.z], [at.x, at.y, at.z]);
                (range <= APPROACH_RANGE).then_some((pilot, range))
            })
            .min_by(|(a, a_range), (b, b_range)| {
                a_range.total_cmp(b_range).then_with(|| a.ship.spec.ship_id.cmp(&b.ship.spec.ship_id))
            });
        let Some((player, range)) = player else {
            if matches!(ship.course, Course::Follow { .. }) {
                self.command(id, Command::Stop);
            }
            return Some(Approach);
        };

        if being_locked {
            let at = player.ship.position;
            let span = crate::visibility::GRID_BOX;
            let destination = if range > 0.0 {
                Vec3::new(
                    position.x + (position.x - at.x) / range * span,
                    position.y + (position.y - at.y) / range * span,
                    position.z + (position.z - at.z) / range * span,
                )
            } else {
                Vec3::new(position.x + span, position.y, position.z)
            };
            let speed = ship.spec.warp_speed_au;
            let told = self.scene.warp_npc(session, destination, 0.0, speed, self.now);
            let accepted = told.iter().any(|notice| matches!(notice, Out::Accepted { .. }));
            self.out.extend(told.into_iter().filter(|notice| !is_npc_session(notice.session())));
            self.invalidate_proximity();
            return Some(if accepted { Aligning } else { Approach });
        }

        let target_id = player.ship.spec.ship_id;
        if !matches!(ship.course, Course::Follow { target, .. } if target == target_id) {
            let (range, throttle) = self
                .scene
                .profiles
                .behavior_hulls
                .get(&ship.spec.type_id)
                .map_or((0.0, 1.0), |hull| (hull.orbit_distance, hull.cruise_fraction));
            self.command(id, Command::SetSpeedFraction(throttle));
            self.command(id, Command::FollowBall { target_id, range });
        }
        Some(Approach)
    }

    pub(super) fn rat_beyond_pursuit_limit(
        &self,
        session: SessionId,
        home: eve_destiny::Vec3,
        limit: f64,
    ) -> bool {
        let Some(pilot) = self.scene.pilots.get(&session) else { return false };
        let position = pilot.ship.position;
        distance([home.x, home.y, home.z], [position.x, position.y, position.z]) > limit
    }

    pub(super) fn return_idle_rat(
        &mut self,
        session: SessionId,
        home: eve_destiny::Vec3,
        returning: bool,
        beyond_pursuit_limit: bool,
    ) -> bool {
        use crate::ship::Course;
        let Some(pilot) = self.scene.pilots.get(&session) else { return false };
        let ship = &pilot.ship;
        if pilot.flight.is_some() {
            return returning;
        }
        if !beyond_pursuit_limit {
            if !self.scene.locked_by(session).is_empty()
                || matches!(ship.course, Course::Follow { .. } | Course::Orbit { .. })
            {
                return true;
            }
            if !returning || !matches!(ship.course, Course::Stop | Course::Goto) {
                return false;
            }
        }

        let id = ship.spec.ship_id;
        let position = ship.position;
        let heading = eve_destiny::Vec3::new(home.x - position.x, home.y - position.y, home.z - position.z);
        if distance([home.x, home.y, home.z], [position.x, position.y, position.z]) <= 1_500.0 {
            if !matches!(ship.course, Course::Stop) {
                self.command(id, Command::Stop);
            }
            return false;
        }
        if beyond_pursuit_limit {
            let told = self.scene.clear_locks(session, true, self.now);
            self.out.extend(told.into_iter().filter(|out| !is_npc_session(out.session())));
        }
        self.command(id, Command::GotoDirection(heading));
        true
    }

    /// What happened in the scene since the trees were last told, told to whoever asked to hear of it: locks that were had or lost, ships that came
    /// within a sensor's range or left it, and offensive acts against the NPCs.
    pub(crate) fn tell_what_happened(&mut self, shared: &mut Shared) {
        self.scene.prune_pending_crime_events(self.now);
        self.tell_ship_motion(shared);
        self.tell_locks(shared);
        self.tell_proximity(shared);
        self.tell_aggressions(shared);
        self.tell_security_status_losses(shared);
        self.tell_empire_sentry_offenses(shared);
        self.tell_criminal_flags(shared);
        self.tell_protection(shared);
        self.tell_destroyed(shared);
    }

    fn tell_ship_motion(&mut self, shared: &mut Shared) {
        let system = Value::Int(i64::from(self.scene.system().id));
        let previous = std::mem::take(&mut self.state.ship_motion);
        let current: BTreeMap<_, _> = self
            .scene
            .pilots
            .values()
            .map(|pilot| {
                let ship = &pilot.ship;
                let bubble = super::ballpark::local_ship_bubble(ship);
                (ship.spec.ship_id, (bubble, super::ballpark::ship_mode(ship).0))
            })
            .collect();
        let mut left = BTreeMap::new();
        let tell_bubble = |shared: &mut Shared, item, bubble, entered| {
            shared.tell_subscribers(
                Subject::Notify,
                message::DO_BUBBLE_PROXIMITY,
                &[system.clone(), Value::Int(bubble), Value::Int(item), Value::Bool(entered)],
            );
        };
        for (&item, &(from_bubble, from_mode)) in &previous {
            if let Some(&(_, mode)) = current.get(&item) {
                if mode != from_mode {
                    shared.tell_subscribers(
                        Subject::Item(item),
                        message::ON_BALL_MODE_CHANGED,
                        &[Value::Int(from_mode), Value::Int(mode)],
                    );
                }
            } else {
                shared.tell_subscribers(
                    Subject::Item(item),
                    message::ON_ITEM_REMOVED_FROM_PARK,
                    &[Value::Int(item)],
                );
            }
            if let Some(bubble) = from_bubble
                && current.get(&item).and_then(|&(value, _)| value) != from_bubble
            {
                tell_bubble(shared, item, bubble, false);
                left.insert(item, bubble);
            }
        }
        for (&item, &(to_bubble, _)) in &current {
            if let Some(bubble) = to_bubble
                && previous.get(&item).and_then(|&(value, _)| value) != to_bubble
            {
                tell_bubble(shared, item, bubble, true);
            }
        }
        self.state.ship_motion = current;
        if !left.is_empty() {
            let followers: Vec<_> = self
                .scene
                .pilots
                .iter()
                .filter_map(|(&session, pilot)| {
                    let ship = &pilot.ship;
                    let (_, target) = super::ballpark::ship_mode(ship);
                    (is_npc_session(session)
                        && left
                            .get(&target)
                            .is_some_and(|&bubble| super::ballpark::local_ship_bubble(ship) == Some(bubble)))
                    .then_some(ship.spec.ship_id)
                })
                .collect();
            for ship in followers {
                self.command(ship, Command::Stop);
            }
        }
    }

    /// `ON_BALLPARK_ITEM_DESTROY(item)` about every ship that was destroyed since the trees were last told.
    fn tell_destroyed(&mut self, shared: &mut Shared) {
        for ship_id in std::mem::take(&mut self.scene.destroyed) {
            shared.tell_subscribers(
                Subject::Item(ship_id),
                message::ON_BALLPARK_ITEM_DESTROY,
                &[Value::Int(ship_id)],
            );
        }
    }

    /// `INVULNERABILITY_CANCELED(item, isCompleted, reason)` to the bubble of every ship whose undock protection ended since the trees were last told:
    /// `isCompleted` when it ran its course, not when the pilot gave it up by flying the ship.
    fn tell_protection(&mut self, shared: &mut Shared) {
        let mut ended = Vec::new();
        let mut now_protected = BTreeSet::new();
        for pilot in self.scene.pilots.values() {
            let ship_id = pilot.ship.spec.ship_id;
            if pilot.protected_until > self.now {
                now_protected.insert(ship_id);
            } else {
                if self.state.protected.contains(&ship_id) {
                    let position = pilot.ship.position;
                    ended.push((ship_id, [position.x, position.y, position.z], pilot.protected_until != 0));
                }
                // Preserve the last occurrence if a repeated ship ID is encountered.
                now_protected.remove(&ship_id);
            }
        }
        self.state.protected = now_protected;
        for (ship_id, position, completed) in ended {
            shared.tell_subscribers(
                Subject::Bubble(bubble_of(position)),
                message::INVULNERABILITY_CANCELED,
                &[Value::Int(ship_id), Value::Bool(completed), Value::None],
            );
        }
    }

    fn tell_turbo_shield(&mut self, shared: &mut Shared, session: SessionId) {
        use crate::ship::TurboShield;
        let pilot = &self.scene.pilots[&session];
        let ship_id = pilot.ship.spec.ship_id;
        let phase = match pilot.ship.turbo_shield {
            Some(TurboShield::Invulnerable(until)) if self.now >= until => TurboShield::Resistive,
            Some(TurboShield::Discharging)
                if !pilot.modules.running_effects().any(|(effect, _)| effect.module_id == -ship_id) =>
            {
                TurboShield::Depleted
            }
            _ => return,
        };
        self.out.extend(self.scene.set_turbo_shield(session, phase, self.now));
        shared.tell_subscribers(
            Subject::Item(ship_id),
            message::TURBO_SHIELD_STATE_CHANGED,
            &[Value::Int(phase.mode())],
        );
        if phase == TurboShield::Depleted {
            shared.tell_subscribers(Subject::Item(ship_id), message::ENTITY_SUPER_WEAPON_STOPPED, &[]);
        }
    }

    /// `TARGET_ADDED` and `TARGET_LOST` about every NPC whose locks changed.
    fn tell_locks(&mut self, shared: &mut Shared) {
        for session in self.scene.npc_sessions() {
            self.tell_turbo_shield(shared, session);
            let ship_id = self.scene.pilots[&session].ship.spec.ship_id;
            let now_locked = self.scene.locked_by(session);
            let before = self.state.locks_seen.entry(ship_id).or_default().clone();
            for target in now_locked.iter().filter(|t| !before.contains(t)) {
                shared.tell_subscribers(
                    Subject::Item(ship_id),
                    message::TARGET_ADDED,
                    &[Value::Int(*target)],
                );
            }
            for target in before.iter().filter(|t| !now_locked.contains(t)) {
                shared.tell_subscribers(
                    Subject::Item(ship_id),
                    message::TARGET_LOST,
                    &[Value::Int(*target), Value::from("lost")],
                );
            }
            self.state.locks_seen.insert(ship_id, now_locked);
        }
    }

    /// `ON_PROXIMITY(ball, entering)` about every sensor that saw a ship come or go.
    fn tell_proximity(&mut self, shared: &mut Shared) {
        let items: Vec<i64> = self.state.sensors.keys().copied().collect();
        for item in items {
            let seen = self.ships_in_sensor_range(item);
            let Some(sensor) = self.state.sensors.get_mut(&item) else { continue };
            let entered: Vec<i64> = seen.difference(&sensor.in_range).copied().collect();
            let left: Vec<i64> = sensor.in_range.difference(&seen).copied().collect();
            sensor.in_range = seen;
            for ball in entered {
                shared.tell_subscribers(
                    Subject::Item(item),
                    message::ON_PROXIMITY,
                    &[Value::Int(ball), Value::Bool(true)],
                );
            }
            for ball in left {
                shared.tell_subscribers(
                    Subject::Item(item),
                    message::ON_PROXIMITY,
                    &[Value::Int(ball), Value::Bool(false)],
                );
            }
        }
    }

    /// `CRIMEWATCH_EVENT_STARTED(effectKey, effectInfo)` about every ship that was shot at.
    fn tell_aggressions(&mut self, shared: &mut Shared) {
        for act in std::mem::take(&mut self.scene.aggressions) {
            let key = Value::record(&[("shipID", Value::Int(act.attacker_ship))]);
            let info = Value::record(&[
                ("isAssistance", Value::Bool(false)),
                ("isOffensive", Value::Bool(true)),
                ("moduleTypeID", Value::Int(i64::from(act.module_type_id))),
                ("sourceOwnerID", Value::Int(act.source_owner_id)),
                ("targetTypeID", Value::Int(i64::from(act.target_type_id))),
            ]);
            shared.tell_subscribers(
                Subject::Item(act.target_ship),
                message::CRIMEWATCH_EVENT_STARTED,
                &[key, info],
            );
        }
    }

    fn tell_security_status_losses(&mut self, shared: &mut Shared) {
        let solar_system_id = i64::from(self.scene.solar_system_id());
        if self.scene.pending_security_status_losses.is_empty()
            || shared.events.subscribers(solar_system_id, message::SEC_STATUS_LOST_EVENT).is_empty()
        {
            return;
        }
        for (owner_id, ship_id) in std::mem::take(&mut self.scene.pending_security_status_losses) {
            shared.tell_subscribers(
                Subject::Item(solar_system_id),
                message::SEC_STATUS_LOST_EVENT,
                &[Value::Int(owner_id), Value::Int(ship_id)],
            );
        }
    }

    fn tell_empire_sentry_offenses(&mut self, shared: &mut Shared) {
        let pending = std::mem::take(&mut self.scene.pending_empire_sentry_offenses);
        let solar_system_id = i64::from(self.scene.solar_system_id());
        if shared.events.subscribers(solar_system_id, message::EMPIRE_SENTRY_OFFENSE).is_empty() {
            return;
        }
        for (owner_id, ship_id) in pending {
            shared.tell_subscribers(
                Subject::Item(solar_system_id),
                message::EMPIRE_SENTRY_OFFENSE,
                &[Value::Int(owner_id), Value::Int(ship_id)],
            );
        }
    }

    fn tell_criminal_flags(&mut self, shared: &mut Shared) {
        let solar_system_id = i64::from(self.scene.solar_system_id());
        if self.scene.pending_criminal_flag_activations.is_empty()
            || shared.events.subscribers(solar_system_id, message::CRIMINAL_FLAG_ACTIVE).is_empty()
        {
            return;
        }
        for (owner_id, ship_id) in std::mem::take(&mut self.scene.pending_criminal_flag_activations) {
            shared.tell_subscribers(
                Subject::Item(solar_system_id),
                message::CRIMINAL_FLAG_ACTIVE,
                &[Value::Int(owner_id), Value::Int(ship_id)],
            );
        }
    }

    pub(crate) fn notify_when_in_range(&mut self, notification: RangeNotification) {
        self.state.notifications.push(notification);
    }

    /// The ball callbacks whose range has been reached: taken off the list.
    pub(crate) fn take_due_notifications(&mut self) -> Vec<RangeNotification> {
        let mut waiting = std::mem::take(&mut self.state.notifications);
        let due: Vec<_> =
            waiting.extract_if(.., |notification| self.in_notification_range(notification)).collect();
        // Keep the existing allocation while callbacks wait; release large excess capacity after a drain.
        if !waiting.is_empty() {
            if !due.is_empty() && waiting.capacity() > waiting.len().saturating_mul(4) {
                waiting.shrink_to(waiting.len().saturating_mul(2));
            }
            self.state.notifications = waiting;
        }
        due
    }

    fn in_notification_range(&self, notification: &RangeNotification) -> bool {
        let Some(ball) = self.ball_position(notification.ball) else { return true };
        match notification.target {
            NotifyTarget::Place(place) => distance(ball, place) <= notification.range,
            NotifyTarget::Ball(target) => match self.surface_distance(notification.ball, target) {
                Some(surface) => surface <= notification.range,
                None => true,
            },
        }
    }
}

pub(crate) fn distance(a: [f64; 3], b: [f64; 3]) -> f64 {
    ((a[0] - b[0]).powi(2) + (a[1] - b[1]).powi(2) + (a[2] - b[2]).powi(2)).sqrt()
}

impl Random for SceneWorld<'_> {
    fn random(&mut self) -> f64 {
        self.state.rng.random()
    }

    fn random_bits(&mut self, bits: u32) -> u64 {
        self.state.rng.getrandbits(bits)
    }
}

impl Entities for SceneWorld<'_> {
    fn group_exists(&self, group_id: i64) -> bool {
        self.state.groups.contains_key(&group_id)
    }

    fn group_members(&self, group_id: i64) -> Option<Vec<i64>> {
        self.state.groups.get(&group_id).cloned()
    }

    fn group_count(&self, group_id: i64) -> Option<usize> {
        self.state.groups.get(&group_id).map(Vec::len)
    }

    fn group_owner_id(&self, group_id: i64) -> Option<i64> {
        self.state.groups.get(&group_id)?.iter().find_map(|&item| {
            let session = self.session_of(item)?;
            Some(self.scene.pilots.get(&session)?.ship.spec.owner_id)
        })
    }

    fn behavior_group_owner_id(&self, group_id: i64) -> Option<i64> {
        self.group_owner_id(group_id)
    }

    fn group_has_entity(&self, group_id: i64, item_id: i64) -> Option<bool> {
        self.state.groups.get(&group_id).map(|members| members.contains(&item_id))
    }

    /// A group is made whole: nothing here spawns it in stages.
    fn group_initial_spawning_complete(&self, group_id: i64) -> Option<bool> {
        self.state.groups.contains_key(&group_id).then_some(true)
    }

    fn find_group_id_for_item(&self, item_id: i64) -> i64 {
        self.state
            .groups
            .iter()
            .find(|(_, members)| members.contains(&item_id))
            .map_or(crate::npc::NO_GROUP, |(group, _)| *group)
    }
}
/// The items of the scene the trees can look up: the ships (an NPC's weapon is its ship) and the modules the ships of players have fitted.
impl Inventory for SceneWorld<'_> {
    fn inventory_item(&self, item_id: i64) -> Option<InventoryItem> {
        let system = i64::from(self.scene.system().id);
        self.scene.pilots.values().find_map(|pilot| {
            let spec = &pilot.ship.spec;
            if spec.ship_id == item_id {
                return Some(InventoryItem {
                    item_id,
                    type_id: i64::from(spec.type_id),
                    owner_id: spec.owner_id,
                    location_id: system,
                });
            }
            spec.modules.iter().find(|module| module.item_id == item_id).map(|module| InventoryItem {
                item_id,
                type_id: i64::from(module.type_id),
                owner_id: spec.owner_id,
                location_id: spec.ship_id,
            })
        })
    }
}
impl Universe for SceneWorld<'_> {
    fn security_status(&self, solar_system_id: i64) -> f64 {
        let system = self.scene.system();
        if i64::from(system.id) == solar_system_id { system.security } else { 0.0 }
    }

    /// `get_standings_from_npc_to_item`, with the Pochven rule: an NPC of one of the four Pochven factions is hostile to an NPC of another (both ids are
    /// the corporations the NPCs fly for). Every other standing is the default, and so is every standing outside Pochven (`pochven.rs`).
    fn standings_from_npc_to_item(&self, npc_owner_id: i64, to_id: i64) -> f64 {
        if !crate::pochven_population::is_zone(self.scene.system().id) {
            return 0.0;
        }
        match (pochven::faction_of_corporation(npc_owner_id), pochven::faction_of_corporation(to_id)) {
            (Some(mine), Some(theirs)) if pochven::factions_are_hostile(mine, theirs) => {
                pochven::HOSTILE_FACTION_STANDING
            }
            _ => 0.0,
        }
    }
}
impl Logging for SceneWorld<'_> {}
