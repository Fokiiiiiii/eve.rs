use super::docking::{is_dock_body, surface_distance};
use super::*;

impl Scene {
    /// The movement prime of a ship entering space, on the same stamp as its initial AddBalls2.
    pub(crate) fn movement_prime(&self, session: SessionId, stamp: u32) -> Option<Vec<Value>> {
        let ship = &self.pilots.get(&session)?.ship;
        let ship_id = id(ship.spec.ship_id);
        Some(vec![
            payload::action(stamp, "SetBallMassive", [ship_id.clone(), int(0)]),
            payload::action(stamp, "SetBallMass", [ship_id.clone(), real(ship.spec.mass)]),
            payload::action(
                stamp,
                "SetBallVelocity",
                with_id(&ship_id, vector(ship.velocity.x, ship.velocity.y, ship.velocity.z)),
            ),
            payload::action(stamp, heading_name(ship), heading_args(ship)),
        ])
    }

    /// A station undock's movement prime is also sent to views that already have the ship in their ballpark.
    pub(crate) fn station_undock_movement_prime(&self, session: SessionId, stamp: u32) -> Option<Vec<Value>> {
        self.pilots.get(&session)?.leaving_station?;
        self.movement_prime(session, stamp)
    }

    pub(crate) fn controlled_structure_id(&self, session: SessionId) -> Option<i64> {
        self.controlled_structures.get(&session).map(|observer| observer.structure_id)
    }

    /// The Host's current structure-pilot record version for this controller lease.
    pub(crate) fn burst_source_id(&self, session: SessionId) -> Option<i64> {
        self.controlled_structure_id(session)
            .or_else(|| self.pilots.get(&session).map(|pilot| pilot.ship.spec.ship_id))
    }

    /// The control lease of a burst source: a structure's lease, or 0 for a ship (it has no lease; the Host authorizes its pulses by the pilot).
    pub(crate) fn burst_source_lease(&self, session: SessionId, source_id: i64) -> Option<i64> {
        match self.controlled_structure_id(session) {
            Some(structure_id) => self.control_lease_generation(session, structure_id),
            None => self.pilots.get(&session).filter(|pilot| pilot.ship.spec.ship_id == source_id).map(|_| 0),
        }
    }

    pub(crate) fn control_lease_generation(&self, session: SessionId, structure_id: i64) -> Option<i64> {
        (self.controlled_structure_id(session) == Some(structure_id))
            .then(|| self.control_lease_generations.get(&structure_id).copied())
            .flatten()
    }

    pub(crate) fn with_controlled_structure_modules<R>(
        &mut self,
        now: i64,
        run: impl FnOnce(&mut Self) -> R,
    ) -> R {
        let sessions: Vec<_> = self.controlled_structures.keys().copied().collect();
        let mut inserted = Vec::new();
        for session in sessions {
            if self.pilots.contains_key(&session) {
                continue;
            }
            let Some(structure_id) = self.controlled_structure_id(session) else { continue };
            let Some(state) = self.structure_modules.get(&structure_id).cloned() else { continue };
            let Some((position, radius)) =
                self.structure_body(structure_id).map(|body| (body.position, body.radius))
            else {
                continue;
            };
            let Some(health) =
                self.structure_health.get(&structure_id).map(|health| health.health_snapshot())
            else {
                continue;
            };
            let Some(observer) = self.controlled_structures.get(&session) else { continue };
            let mut spec = state.spec;
            spec.radius = radius;
            let ship = crate::ship::Ship {
                turbo_shield: None,
                spec,
                kills: 0,
                logos: None,
                npc: None,
                position,
                velocity: eve_destiny::Vec3::new(0.0, 0.0, 0.0),
                direction: eve_destiny::Vec3::new(1.0, 0.0, 0.0),
                speed_fraction: 0.0,
                guidance_speed: None,
                course: crate::ship::Course::Stop,
                health,
            };
            let mut pilot = Pilot::new(ship, state.modules, structure_id as u64, now, 0);
            pilot.targeting = state.targeting;
            pilot.bound = observer.bound;
            pilot.sees.clone_from(&observer.sees);
            pilot.sees_wrecks.clone_from(&observer.sees_wrecks);
            pilot.sees_abyssal_traces.clone_from(&observer.sees_abyssal_traces);
            pilot.sees_asteroids.clone_from(&observer.sees_asteroids);
            self.pilots.insert(session, pilot);
            inserted.push((session, structure_id));
        }

        let result = run(self);
        for (session, structure_id) in inserted {
            let Some(pilot) = self.pilots.remove(&session) else { continue };
            if let Some(state) = self.structure_modules.get_mut(&structure_id) {
                state.spec = pilot.ship.spec;
                state.modules = pilot.modules;
                state.targeting = pilot.targeting;
            }
            if let Some(health) = self.structure_health.get_mut(&structure_id) {
                health.replace_health_from_controlled_modules(pilot.ship.health);
            }
        }
        result
    }

    pub(crate) fn controller_of_structure(&self, structure_id: i64) -> Option<SessionId> {
        self.controlled_structures
            .iter()
            .find_map(|(session, observer)| (observer.structure_id == structure_id).then_some(*session))
    }

    /// Attaches a view to an existing structure body, or restores it to the session's prior ship.
    #[allow(clippy::too_many_arguments)]
    pub(crate) fn control_structure(
        &mut self,
        session: SessionId,
        solar_system_id: i32,
        structure_id: i64,
        character_id: i64,
        active: bool,
        control_lease_generation: i64,
        now: i64,
    ) -> Vec<Out> {
        let refused =
            |reason| vec![Out::Refused { session, command: crate::link::COMMAND_STRUCTURE_CONTROL, reason }];
        let accepted = || Out::Accepted { session, command: crate::link::COMMAND_STRUCTURE_CONTROL, at: now };
        if session == 0
            || solar_system_id <= 0
            || structure_id < 0
            || character_id < 0
            || (active && (structure_id == 0 || character_id == 0))
        {
            return refused("INVALID_CONTROL_STRUCTURE_IDS");
        }
        if solar_system_id != self.system.id {
            return refused("STRUCTURE_WRONG_SYSTEM");
        }
        if !active {
            let Some(current) = self.controlled_structure_id(session) else {
                return refused("CONTROL_STRUCTURE_NOT_ACTIVE");
            };
            if structure_id != 0 && structure_id != current {
                return refused("CONTROL_STRUCTURE_MISMATCH");
            }
            if self
                .control_lease_generations
                .get(&current)
                .is_some_and(|latest| control_lease_generation < *latest)
            {
                return refused("CONTROL_STRUCTURE_GENERATION_STALE");
            }
            self.control_lease_generations.insert(current, control_lease_generation);
            let mut out = self.release_controlled_structure(session, current, now).unwrap_or_default();
            out.push(accepted());
            return out;
        }
        if self.structure_index(structure_id).is_none() || !self.structure_health.contains_key(&structure_id)
        {
            return refused("STRUCTURE_NOT_FOUND");
        }
        if self.pilots.values().any(|pilot| pilot.ship.spec.ship_id == structure_id) {
            return refused("STRUCTURE_ALREADY_ACTIVE_AS_SHIP");
        }
        if self.controlled_structure_id(session) == Some(structure_id) {
            if self
                .control_lease_generations
                .get(&structure_id)
                .is_some_and(|latest| control_lease_generation < *latest)
            {
                return refused("CONTROL_STRUCTURE_GENERATION_STALE");
            }
            self.control_lease_generations.insert(structure_id, control_lease_generation);
            return vec![accepted()];
        }
        if self
            .control_lease_generations
            .get(&structure_id)
            .is_some_and(|latest| control_lease_generation <= *latest)
        {
            return refused("CONTROL_STRUCTURE_GENERATION_STALE");
        }

        let mut out = Vec::new();
        if let Some(current) = self.controlled_structure_id(session)
            && let Some(released) = self.release_controlled_structure(session, current, now)
        {
            out.extend(released);
        }
        if let Some(previous) = self.controller_of_structure(structure_id)
            && previous != session
            && let Some(released) = self.release_controlled_structure(previous, structure_id, now)
        {
            out.extend(released);
        }

        if self.pilots.contains_key(&session) {
            self.settle_pilot(session, now);
        }
        let (previous_ship, bound) = if let Some(pilot) = self.pilots.get(&session) {
            let spec = &pilot.ship.spec;
            let bound = pilot.bound;
            let hull = StructureControlHull {
                ship_id: spec.ship_id,
                character_id: spec.character_id,
                corporation_id: spec.corporation_id,
                alliance_id: spec.alliance_id,
                war_faction_id: spec.war_faction_id,
                security_status: spec.security_status,
            };
            out.extend(self.leave(session, Departure::Boarded, now).unwrap_or_default());
            let previous_ship = self.unpiloted.get(&hull.ship_id).map(|&fake_session| (fake_session, hull));
            (previous_ship, bound)
        } else {
            (None, false)
        };
        self.control_lease_generations.insert(structure_id, control_lease_generation);
        self.controlled_structures.insert(
            session,
            ControlledStructureObserver {
                structure_id,
                character_id,
                previous_ship,
                needs_initial_ballpark: !bound,
                bound: false,
                sees: BTreeSet::new(),
                sees_wrecks: BTreeSet::new(),
                sees_abyssal_traces: BTreeSet::new(),
                sees_asteroids: BTreeSet::new(),
            },
        );
        if bound {
            self.take_in_view(session);
        }
        out.push(accepted());
        out
    }

    /// Restores the same unpiloted Pilot when its ship is still in this scene.
    pub(crate) fn release_controlled_structure(
        &mut self,
        session: SessionId,
        structure_id: i64,
        now: i64,
    ) -> Option<Vec<Out>> {
        let observer = self.controlled_structures.get(&session)?;
        if observer.structure_id != structure_id {
            return None;
        }
        let previous_ship = observer.previous_ship;
        let mut out = self.teardown_controlled_structure(session, structure_id, now);
        self.controlled_structures.remove(&session);
        if let Some((fake_session, hull)) = previous_ship
            && self.unpiloted.get(&hull.ship_id) == Some(&fake_session)
        {
            if self.pilots.contains_key(&fake_session) {
                self.settle_pilot(fake_session, now);
                out.extend(self.announce_departure(fake_session, hull.ship_id, now));
                self.unpiloted.remove(&hull.ship_id);
                let mut pilot = self.pilots.remove(&fake_session)?;
                let spec = &mut pilot.ship.spec;
                spec.character_id = hull.character_id;
                spec.corporation_id = hull.corporation_id;
                spec.alliance_id = hull.alliance_id;
                spec.war_faction_id = hull.war_faction_id;
                spec.security_status = hull.security_status;
                if let Some(widow) = self.widowed.remove(&session) {
                    pilot.bound = widow.bound;
                    pilot.sees = widow.sees;
                    pilot.sees_wrecks = widow.sees_wrecks;
                    pilot.sees_abyssal_traces = widow.sees_abyssal_traces;
                    pilot.sees_asteroids = widow.sees_asteroids;
                }
                let bound = pilot.bound;
                self.pilots.insert(session, pilot);
                if bound {
                    self.take_in_view(session);
                }
                out.extend(self.announce_arrival(session, now));
                return Some(out);
            }
            self.unpiloted.remove(&hull.ship_id);
        }
        // A lost retained hull keeps its respawn context across control restoration and retry.
        Some(out)
    }

    pub(crate) fn teardown_controlled_structure(
        &mut self,
        session: SessionId,
        structure_id: i64,
        now: i64,
    ) -> Vec<Out> {
        if self.controlled_structure_id(session) != Some(structure_id) {
            return Vec::new();
        }
        let mut out = self.release_fighters(session, true, now);
        out.extend(self.settle_modules(now));
        self.with_controlled_structure_modules(now, |scene| {
            out.extend(scene.stop_controlled_structure_modules(session, now));
            out.extend(scene.clear_locks(session, true, now));
            out.extend(scene.drop_incoming_locks(structure_id, None, now));
        });
        out
    }

    /// The client bound the system's ballpark: it is told the time, and given the ships in view (its own among them, in the order they came into
    /// the scene) and then everything around them.
    pub fn bind(&mut self, session: SessionId, now: i64) -> Vec<Out> {
        let first_bind = !self.is_bound(session);
        let fresh_undock = self.pilots.get(&session).is_some_and(|pilot| !pilot.jumped_in && !pilot.bound);
        // Nothing may be told to this session ahead of its SetState: the client drops a SetState that follows another update of its stamp.
        if let Some(pilot) = self.pilots.get_mut(&session) {
            pilot.bound = false;
        }
        self.forget_deployables_of(session);
        // Populate static sentries before the initial state of a freshly entered system is built.
        let mut told = self.populate_empire_sentries(now);
        if !self.pilots.contains_key(&session) {
            told.extend(self.bind_controlled_structure(session, now));
            return told;
        }
        self.settle_all(now);
        self.take_in_view(session);
        self.snapshot_asteroid_view(session);
        let state_stamp = self.next_stamp(now);
        let add_stamp = state_stamp;
        let system = Arc::clone(&self.system);
        let ships = self.ships_in_view(session);
        let Ok(trace_adds) = self.trace_adds_for_view(session, add_stamp) else { return told };
        let Some(pilot) = self.pilots.get(&session) else { return told };
        let ship = &pilot.ship;
        let ego_cloak_mode = pilot.ego_cloak_mode();

        // SetState contains every system body and the visible ships, wrecks and rocks. Runtime traces and active moon-drill
        // effects are the only presentation entries that must follow it as separate Destiny actions.
        let mut added_actions = trace_adds;
        added_actions
            .extend(system.bodies.iter().filter_map(|body| payload::moon_chunk_effect(add_stamp, body)));
        let added = (!added_actions.is_empty()).then_some(added_actions);
        let wrecks = self.wrecks_in_view(session);
        let Ok(state) = payload::set_state_for_ego_with_cloak_mode(
            state_stamp,
            &system,
            payload::EgoShipState { ship_id: ship.spec.ship_id, cloak_mode: ego_cloak_mode },
            &ships,
            payload::StateObjects {
                wrecks: &wrecks,
                asteroids: &self.asteroids_in_view(session),
                dbuffs: &pilot.dbuffs,
                drones: self.drone_rows_in_view(&ships),
            },
            &self.structure_health,
            now,
        ) else {
            return told;
        };
        let update = |actions: Vec<Value>| {
            Self::notify(session, "DoDestinyUpdate", payload::destiny_update(actions, false))
        };
        told.extend([
            Self::notify(session, "OnSetTimeDilation", vec![int(1), int(1), int(100_000_000)]),
            Self::notify(session, "DoSimClockRebase", vec![tuple([filetime(now), filetime(now)])]),
        ]);
        // Binding rebuilds the client ballpark from SetState. Updates sent before this action are
        // discarded while Michelle has no ballpark (DoDestinyUpdate at michelle.py:482-485).
        // An undock's SetState already carries the ship's initial movement state; EveJS sends no
        // number primes for that bootstrap. Login and jump arrivals prime dynamic ships after it.
        let mut initial_state = vec![state];
        if !fresh_undock {
            for other in &ships {
                if other.spec.max_velocity > 0.0 {
                    initial_state.extend(Self::numbers_of(other, state_stamp));
                }
            }
        }
        told.push(Self::notify(session, "DoDestinyUpdate", payload::destiny_update(initial_state, false)));
        if let Some(added) = added {
            told.push(update(added));
        }
        if first_bind {
            told.extend(self.abyssal_protection_notice(session, now));
        }
        self.with_backlog(told)
    }

    fn bind_controlled_structure(&mut self, session: SessionId, now: i64) -> Vec<Out> {
        let Some(observer) = self.controlled_structures.get(&session) else { return Vec::new() };
        let (structure_id, needs_initial_ballpark) = (observer.structure_id, observer.needs_initial_ballpark);
        self.settle_all(now);
        self.take_in_view(session);
        self.snapshot_asteroid_view(session);
        let stamp = self.next_stamp(now);
        let system = Arc::clone(&self.system);
        let ships = self.ships_in_view(session);
        let wrecks = self.wrecks_in_view(session);
        let Ok(trace_adds) = self.trace_adds_for_view(session, stamp) else { return Vec::new() };
        // Michelle installs SetState only at the head of a tick. It already includes the ships.
        let Ok(state) = payload::set_state_for_ego(
            stamp,
            &system,
            structure_id,
            &ships,
            payload::StateObjects {
                wrecks: &wrecks,
                asteroids: &self.asteroids_in_view(session),
                dbuffs: &[],
                drones: self.drone_rows_in_view(&ships),
            },
            &self.structure_health,
            now,
        ) else {
            return Vec::new();
        };
        let update = |actions: Vec<Value>| {
            Self::notify(session, "DoDestinyUpdate", payload::destiny_update(actions, false))
        };
        let mut told = Vec::new();
        if needs_initial_ballpark {
            told.extend([
                Self::notify(session, "OnSetTimeDilation", vec![int(1), int(1), int(100_000_000)]),
                Self::notify(session, "DoSimClockRebase", vec![tuple([filetime(now), filetime(now)])]),
            ]);
        }
        told.push(update(vec![state]));
        if !trace_adds.is_empty() {
            told.push(update(trace_adds));
        }
        let numbers: Vec<_> = ships.iter().flat_map(|ship| Self::numbers_of(ship, stamp)).collect();
        if !numbers.is_empty() {
            told.push(update(numbers));
        }
        if let Some(observer) = self.controlled_structures.get_mut(&session) {
            observer.needs_initial_ballpark = false;
        }
        self.with_backlog(told)
    }

    fn trace_adds_for_view(
        &self,
        session: SessionId,
        stamp: u32,
    ) -> Result<Vec<Value>, eve_destiny::BallError> {
        self.abyssal_traces_in_view(session)
            .into_iter()
            .map(|trace| payload::add_abyssal_trace(stamp, trace))
            .collect()
    }

    pub(crate) fn set_kill_marks(&mut self, session: SessionId, count: i64, now: i64) -> Vec<Out> {
        let Some(pilot) = self.pilots.get_mut(&session) else { return Vec::new() };
        if pilot.ship.npc.is_some() || count < 0 || pilot.ship.kills == count {
            return Vec::new();
        }
        pilot.ship.kills = count;
        let bound = pilot.bound;
        let mut recipients = self.observers_of(session);
        if bound {
            recipients.insert(0, session);
        }
        if recipients.is_empty() {
            return Vec::new();
        }
        let stamp = self.next_stamp(now);
        let change = payload::ship_slim_item_change(stamp, &self.pilots[&session].ship);
        Self::broadcast_body_change(recipients, change)
    }

    /// The client asked for the state again (`UpdateStateRequest`): every ball as it is now.
    pub fn update_state(&mut self, session: SessionId, now: i64) -> Vec<Out> {
        self.forget_deployables_of(session);
        if !self.pilots.contains_key(&session) && !self.controlled_structures.contains_key(&session) {
            return Vec::new();
        }
        self.settle_all(now);
        self.take_in_view(session);
        self.snapshot_asteroid_view(session);
        let stamp = self.next_stamp(now);
        let ships = self.ships_in_view(session);
        let (ship_id, cloak_mode, dbuffs) = if let Some(pilot) = self.pilots.get(&session) {
            (pilot.ship.spec.ship_id, pilot.ego_cloak_mode(), pilot.dbuffs.as_slice())
        } else if let Some(observer) = self.controlled_structures.get(&session) {
            (observer.structure_id, 0, &[][..])
        } else {
            return self.with_backlog(Vec::new());
        };
        let Ok(state) = payload::set_state_for_ego_with_cloak_mode(
            stamp,
            &self.system,
            payload::EgoShipState { ship_id, cloak_mode },
            &ships,
            payload::StateObjects {
                wrecks: &self.wrecks_in_view(session),
                asteroids: &self.asteroids_in_view(session),
                dbuffs,
                drones: self.drone_rows_in_view(&ships),
            },
            &self.structure_health,
            now,
        ) else {
            return self.with_backlog(Vec::new());
        };

        // SetState clears the trace balls; their existing visibility membership must be reflected in the new state.
        let Ok(traces) = self.trace_adds_for_view(session, stamp) else {
            return self.with_backlog(Vec::new());
        };
        let mut told = vec![Self::update(session, vec![state])];
        if !traces.is_empty() {
            told.push(Self::update(session, traces));
        }
        self.with_backlog(told)
    }

    /// A command of the player's. Movement is applied from `now`; what the client is told is one update at the next stamp (none when the
    /// ship already does what it is asked), and the host is told the command was accepted, after the update.
    pub fn command(&mut self, session: SessionId, command: Command, now: i64) -> Vec<Out> {
        let code = command.code();
        if !self.pilots.contains_key(&session) {
            return vec![Out::Refused { session, command: code, reason: "NO_SHIP_IN_SPACE" }];
        }
        if self.abyssal.is_some()
            && matches!(
                command,
                Command::WarpTo { .. }
                    | Command::WarpToPoint { .. }
                    | Command::Jump { .. }
                    | Command::StructureJump { .. }
                    | Command::CynoJump { .. }
                    | Command::OpenBridge { .. }
                    | Command::BridgeJump { .. }
                    | Command::ConduitJump { .. }
            )
        {
            return vec![Out::Refused { session, command: code, reason: "ABYSSAL_WARP_RESTRICTED" }];
        }
        if self.link_holds(session, &command, now) {
            return vec![Out::Refused { session, command: code, reason: "LINK_HOLD" }];
        }
        if matches!(command, Command::DirectionalScan | Command::ScanTargets) {
            self.settle_all(now);
        } else {
            self.settle_pilot(session, now);
        }
        let told = match command {
            Command::Dock { station_id } => self.dock(session, station_id, now),
            Command::DockingDecision { station_id, allowed } => {
                self.resolve_docking(session, station_id, allowed, now)
            }
            Command::WarpTo { target_id, range } => self.warp_to(session, target_id, range, now),
            Command::WarpToPoint { destination, range } => {
                self.warp_to_point(session, destination, range, now)
            }
            Command::CurrentWarpDestination => self.current_warp_destination(session),
            Command::ResolveWarpTarget { target_id, range } => {
                self.resolve_warp_target(session, target_id, range)
            }
            Command::PositionOf { target_id } => self.position_of(session, target_id),
            Command::DropPoint { distance } => self.drop_point(session, distance),
            Command::ScanTargets => self.scan_targets(session, now),
            Command::DirectionalScan => self.directional_targets(session, now),
            Command::Jump { gate_id, destination_gate } => self.jump(session, gate_id, destination_gate, now),
            Command::StructureJump { structure_id, destination_system, destination_structure_id } => {
                self.structure_jump(session, structure_id, destination_system, destination_structure_id, now)
            }
            Command::AccelerationGateTransit { gate_id, destination } => {
                self.acceleration_gate_transit(session, gate_id, destination, now)
            }
            Command::CynoJump { field_id, destination_system, spool_ms, capacitor } => {
                self.cyno_jump(session, field_id, destination_system, spool_ms, capacitor, now)
            }
            Command::OpenBridge {
                field_id,
                destination_system,
                lifetime_ms,
                immobile_ms,
                range_meters,
                capacitor,
            } => self.open_bridge(
                session,
                field_id,
                destination_system,
                (lifetime_ms, immobile_ms, range_meters),
                capacitor,
                now,
            ),
            Command::ConduitJump {
                field_id,
                destination_system,
                capacitor,
                passenger_count,
                passengers,
                ..
            } => self.conduit_jump(
                session,
                field_id,
                destination_system,
                capacitor,
                &passengers[..passenger_count as usize],
                now,
            ),
            Command::BridgeJump { bridge_ship_id, field_id, destination_system } => {
                self.bridge_jump(session, bridge_ship_id, field_id, destination_system, now)
            }
            other => self.steer_pilot(session, other, now),
        };
        // the ship was flown: the undocking protection is over (a docking does not end it)
        if told.iter().any(|o| matches!(o, Out::Accepted { command, .. } if *command != 4))
            && let Some(pilot) = self.pilots.get_mut(&session)
        {
            pilot.protected_until = 0;
        }
        if !matches!(command, Command::Dock { .. } | Command::DockingDecision { .. } | Command::OpenBridge { .. })
            && told.iter().any(|out| matches!(out, Out::Accepted { session: who, command, .. } | Out::Jumping { session: who, command, .. } if *who == session && *command == code))
            && let Some(pilot) = self.pilots.get_mut(&session)
        {
            pilot.docking_approach = None;
        }
        self.with_backlog(told)
    }

    /// Tells what happened while ships were moved on, then `told`.
    pub(crate) fn with_backlog(&mut self, told: Vec<Out>) -> Vec<Out> {
        let mut out = std::mem::take(&mut self.backlog);
        out.extend(told);
        out
    }

    pub(crate) fn set_ship_logos(
        &mut self,
        session: SessionId,
        value: crate::link::SlimValue,
        now: i64,
    ) -> Vec<Out> {
        use crate::link::SlimValue;
        let SlimValue::Tuple(items) = value else { return Vec::new() };
        let Some(pilot) = self.pilots.get_mut(&session) else { return Vec::new() };
        let logos: Vec<_> = items
            .into_iter()
            .filter_map(|item| match item {
                SlimValue::Int(kind @ (1 | 2)) => Some(kind),
                _ => None,
            })
            .collect();
        // A ship that never showed a logo has no field; one whose logos were cleared keeps an empty list.
        if pilot.ship.npc.is_some() || pilot.ship.logos.as_deref().unwrap_or_default() == logos {
            return Vec::new();
        }
        pilot.ship.logos = Some(logos);
        let stamp = self.next_stamp(now);
        let change = payload::ship_slim_item_change(stamp, &self.pilots[&session].ship);
        self.tell_all(session, vec![change])
    }

    /// The numbers of a ship in space changed (a skill finished, a module went on): the client is told the ones that differ.
    pub fn respec(&mut self, session: SessionId, spec: ShipSpec, now: i64) -> Vec<Out> {
        self.refresh_ship(session, spec, None, Vec::new(), now)
    }

    pub(crate) fn refresh_ship(
        &mut self,
        session: SessionId,
        mut spec: ShipSpec,
        charge_gj: Option<f64>,
        drone_weapons: Vec<crate::ship::NpcWeapon>,
        now: i64,
    ) -> Vec<Out> {
        if !self.pilots.contains_key(&session) {
            let Some(structure_id) = self.controlled_structure_id(session).filter(|id| *id == spec.ship_id)
            else {
                return Vec::new();
            };
            if self.structure_body(structure_id).is_none()
                || !self.structure_health.contains_key(&structure_id)
            {
                return Vec::new();
            }
            self.structure_modules.entry(structure_id).or_insert_with(|| ControlledStructureModules {
                spec: spec.clone(),
                modules: crate::modules::Modules::with_charge(
                    spec.capacitor_capacity,
                    spec.capacitor_recharge_s,
                    1.0,
                    now,
                ),
                targeting: crate::targeting::Targeting::default(),
            });
            return self.with_controlled_structure_modules(now, |scene| {
                let mut out = scene.respec(session, spec, now);
                out.extend(scene.stop_unfitted_structure_modules(session, now));
                out
            });
        }
        self.settle_pilot(session, now);
        let stamp = self.next_stamp(now);
        let shift_attributes = self.shift_attributes(session);
        let Some(pilot) = self.pilots.get_mut(&session) else { return Vec::new() };
        let armor_before = pilot.ship.health.armor_resonance();
        if (spec.mass != pilot.ship.spec.mass || spec.agility != pilot.ship.spec.agility)
            && let Some(flight) = &mut pilot.flight
        {
            flight.rebase_coast(&pilot.ship, pilot.settled_at);
        }
        let mut changes = Vec::new();
        if spec.ship_id == pilot.ship.spec.ship_id && pilot.modules.locks_speed() {
            spec.max_velocity = 0.0;
        }
        if let Some(previous_base) = pilot.incoming.base {
            let base = crate::ewar::Base::of(&spec);
            if base == previous_base && spec.attribute_stacks == pilot.ship.spec.attribute_stacks {
                let current = &pilot.ship.spec;
                spec.max_velocity = current.max_velocity;
                spec.signature_radius = current.signature_radius;
                spec.max_target_range = current.max_target_range;
                spec.scan_resolution = current.scan_resolution;
                spec.sensor_strength = current.sensor_strength;
            } else {
                pilot.incoming.base = Some(base);
                let in_warp = pilot.flight.as_ref().is_some_and(Flight::is_warping);
                if in_warp {
                    spec.max_velocity = pilot.ship.spec.max_velocity;
                }
                changes = pilot.incoming.worked(&base, &spec.attribute_stacks).apply_to(&mut spec, in_warp);
            }
        }
        let mut told = if spec.ship_id != pilot.ship.spec.ship_id {
            let out = pilot.clear_overheat(session, now);
            pilot.heat = HeatState::default();
            out
        } else {
            let mut out = Vec::new();
            pilot.heat.modules.retain(|module_id, module| {
                let fitted = spec
                    .modules
                    .iter()
                    .any(|fitted| fitted.item_id == *module_id && fitted.flag == module.profile.flag);
                if !fitted {
                    out.extend(module.clear_overheat(session, &pilot.ship.spec, now));
                }
                fitted
            });
            out
        };
        let old = std::mem::replace(&mut pilot.ship.spec, spec);
        // a switch is from the stance the ship had: the host sends the new one, the simulation knows the old one
        if pilot.ship.spec.stance != old.stance
            && let (Some(now), Some(before)) = (pilot.ship.spec.stance.as_mut(), old.stance)
        {
            now.old_stance = before.stance;
        }
        let new = &pilot.ship.spec;
        // A normal refit preserves live charge. Only a committed online payment replaces it.
        if let Some(charge) = charge_gj.filter(|_| new.ship_id == old.ship_id) {
            let capacity = new.capacitor_capacity;
            let ratio = if capacity > 0.0 { charge / capacity } else { 0.0 };
            pilot.modules.capacitor =
                Some(crate::modules::Capacitor::filled(capacity, new.capacitor_recharge_s, ratio, now));
        } else if new.capacitor_capacity != old.capacitor_capacity
            || new.capacitor_recharge_s != old.capacitor_recharge_s
        {
            pilot.modules.respec_capacitor(new.capacitor_capacity, new.capacitor_recharge_s, now);
        }
        let scan_resolution_changed = new.scan_resolution != old.scan_resolution;
        let signature_radius_changed = new.signature_radius != old.signature_radius;
        let max_locked_targets_changed = new.max_locked_targets != old.max_locked_targets;
        // a pilot whose corporation or alliance changed is judged by the fields again: its harmonic follows what they admit now
        let affiliation_changed =
            new.corporation_id != old.corporation_id || new.alliance_id != old.alliance_id;
        let targeting_attributes_changed = scan_resolution_changed
            || signature_radius_changed
            || max_locked_targets_changed
            || new.max_target_range != old.max_target_range
            || new.category_id != old.category_id
            || new.group_id != old.group_id;
        pilot.ship.health.respec(new.vitals, new.shield_recharge_ms, now);
        // a reactive armor hardener that runs is shown the armor's resonances as they now are (a pin, or a new base, moves them)
        if let Some(ids) = shift_attributes {
            changes.extend(crate::modules::armor_changes(
                &ids,
                &armor_before,
                &pilot.ship.health.armor_resonance(),
            ));
        }
        let security_changed = new.security_status != old.security_status;
        let faction_changed = new.war_faction_id != old.war_faction_id;
        let security_status_loss = (new.character_id > 0 && new.security_status < old.security_status)
            .then_some((new.character_id, new.ship_id));
        // a stance that changed is in the slim item too (`shipStance`, the reference's slim update after a switch)
        let stance_changed = new.stance != old.stance;
        let name_changed = new.name != old.name;
        let compression_changed = new.compression_facilities != old.compression_facilities;
        let ship_id = id(new.ship_id);
        let (owner, ship) = (new.character_id, new.ship_id);
        let sim_profile_update = self.sim_damageable_entities.contains(&old.ship_id).then_some((
            old.ship_id,
            new.ship_id,
            new.type_id,
            new.owner_id,
            i64::from(new.corporation_id),
            i64::from(new.alliance_id),
            i64::from(new.war_faction_id),
        ));
        let mut actions = Vec::new();
        if new.mass != old.mass {
            actions.push(payload::action(stamp, "SetBallMass", [ship_id.clone(), real(new.mass)]));
        }
        if new.agility != old.agility {
            actions.push(payload::action(stamp, "SetBallAgility", [ship_id.clone(), real(new.agility)]));
        }
        if new.max_velocity != old.max_velocity {
            Self::speed_limit_actions(&mut pilot.ship, stamp, &mut actions);
        }
        if ship != old.ship_id {
            self.pilots.invalidate_ship_ids();
        }
        told.extend(Self::health_told(session, owner, ship, now, &changes));
        for weapon in drone_weapons {
            // Hull weapons use the drone item ID. Preserve the AI task and its next shot time.
            if let Some(drone) = self.session_of(weapon.module_id)
                && self.controller_of_drone(drone) == Some(session)
                && let Some(current) = self
                    .pilots
                    .get_mut(&drone)
                    .and_then(|pilot| pilot.ship.npc.as_mut())
                    .and_then(|npc| npc.combat.weapons.first_mut())
            {
                *current = weapon;
            }
        }
        if !actions.is_empty() {
            told.extend(self.tell_all(session, actions));
        }
        // a security status that changed is in the slim item: the pilot and whoever sees the ship are shown it again (the reference does, when a crime costs a pilot some)
        if security_changed || stance_changed || name_changed || compression_changed || faction_changed {
            let ship = &self.pilots[&session].ship;
            let change = payload::ship_slim_item_change(stamp, ship);
            told.extend(self.tell_all(session, vec![change]));
        }
        let mut out = self.with_backlog(told);
        if let Some((
            previous_id,
            entity_id,
            type_id,
            owner_id,
            corporation_id,
            alliance_id,
            war_faction_id,
        )) = sim_profile_update
        {
            if previous_id != entity_id
                && let Some(removed) = self.remove_sim_damageable_entity(previous_id)
            {
                out.push(removed);
            }
            out.push(self.publish_sim_damageable_entity(
                entity_id,
                type_id,
                owner_id,
                corporation_id,
                alliance_id,
                war_faction_id,
            ));
        }
        if let Some(loss) = security_status_loss {
            self.queue_security_status_loss(loss.0, loss.1);
        }
        if scan_resolution_changed || signature_radius_changed {
            self.rebase_pending_target_locks(session, scan_resolution_changed, signature_radius_changed, now);
        }
        if max_locked_targets_changed {
            out.extend(self.enforce_target_limit(session, now));
        }
        if affiliation_changed {
            out.extend(self.refresh_force_field_harmonic(session, now));
        }
        if targeting_attributes_changed {
            out.extend(self.settle_targets(now));
        }
        out
    }

    pub fn poll(&mut self, now: i64) -> Vec<Out> {
        if self.kept_only_for_drones() {
            // Forget NPC schedules, but still apply single-shot object deadlines without advancing scene time.
            self.dormant_since.get_or_insert(now);
            let mut told = self.remove_non_drone_npcs(now);
            self.freeze_abandoned_drones(now);
            told.extend(self.advance_deployables(now));
            told.extend(self.expire_wrecks(now));
            return self.with_backlog(told);
        }

        let mut laps = PollLaps::start();
        self.settle_all(now);
        self.prune_pending_crime_events(now);
        laps.mark(PollPhase::Settle);
        let entries = self.entries;
        let mut told = self.populate_empire_sentries(now);
        told.extend(self.populate_pochven(now));
        laps.mark(PollPhase::Populate);
        let arrived: Vec<(SessionId, i64)> = self
            .pilots
            .iter()
            .filter_map(|(session, pilot)| {
                let station_id = pilot.docking_approach?;
                let station = self.system.body(station_id).filter(|body| is_dock_body(body))?;
                (surface_distance(&pilot.ship, station.position, station.radius)
                    <= docking_range(station.kind))
                .then_some((*session, station_id))
            })
            .collect();
        for (session, station_id) in arrived {
            let eligible = self
                .system
                .body(station_id)
                .filter(|body| is_dock_body(body))
                .zip(self.pilots.get(&session))
                .is_some_and(|(station, pilot)| self.docking_refusal(session, pilot, station, now).is_none());
            if let Some(pilot) = self.pilots.get_mut(&session) {
                pilot.docking_approach = None;
            }
            if eligible {
                told.extend(self.accept_docking(session, station_id, now));
            }
        }
        let due: Vec<(SessionId, i64)> = self
            .pilots
            .iter()
            .filter_map(|(session, pilot)| {
                pilot
                    .docking
                    .as_ref()
                    .filter(|d| !d.ready && now - d.accepted_at >= DOCKING_DELAY)
                    .map(|d| (*session, d.station_id))
            })
            .collect();
        for (session, station_id) in due {
            let Some(pending) = self.pilots.get_mut(&session).and_then(|pilot| pilot.docking.as_mut()) else {
                continue;
            };
            if pending.station_id != station_id || pending.ready {
                continue;
            }
            pending.ready = true;
            told.push(Out::Accepted { session, command: DOCKING_READY_COMMAND, at: station_id });
        }
        laps.mark(PollPhase::Docking);
        told.extend(self.note_drone_threats(now));
        laps.mark(PollPhase::DroneThreats);
        if self.entries != entries && self.brains.as_ref().is_some_and(|brains| !brains.is_empty()) {
            // New NPCs were not part of the original collision pass.
            self.settle_all(now);
        }
        told.extend(self.tick_brains(now));
        laps.mark(PollPhase::Brains);
        told.extend(self.settle_targets(now));
        laps.mark(PollPhase::Targets);
        while let Some(at) = self.next_heat_cycle_boundary(now) {
            let heat = self.prepare_overheating(at);
            told.extend(self.settle_modules(at));
            told.extend(self.apply_overheating(heat, at));
        }
        let heat = self.prepare_overheating(now);
        told.extend(self.settle_modules(now));
        told.extend(self.apply_overheating(heat, now));
        laps.mark(PollPhase::Modules);
        told.extend(self.decloak_by_proximity(now));
        told.extend(self.advance_missiles(now));
        told.extend(self.finish_mobile_jumps(now));
        told.extend(self.advance_dots(now));
        laps.mark(PollPhase::DecloakMissilesDots);
        told.extend(self.advance_deployables(now));
        laps.mark(PollPhase::Deployables);
        told.extend(self.advance_drones(now));
        told.extend(self.expire_stargate_jump_cloaks(now));
        laps.mark(PollPhase::Drones);
        told.extend(self.reconcile(now));
        told.extend(self.reconcile_wrecks(now));
        told.extend(self.reconcile_abyssal_traces(now));
        told.extend(self.reconcile_asteroids(now));
        told.extend(self.reconcile_deployables(now));
        laps.mark(PollPhase::Reconcile);
        told.extend(self.expire_wrecks(now));
        told.extend(self.tick_tethers(now));
        told.extend(self.check_occupied_belts(now));
        laps.mark(PollPhase::WrecksTethers);
        laps.report(|| {
            format!(
                "system {}, {} pilots, {} deployables",
                self.system.id,
                self.pilots.len(),
                self.deployables.len()
            )
        });
        self.with_backlog(told)
    }
}

#[derive(Clone, Copy)]
enum PollPhase {
    Settle,
    Populate,
    Docking,
    DroneThreats,
    Brains,
    Targets,
    Modules,
    DecloakMissilesDots,
    Deployables,
    Drones,
    Reconcile,
    WrecksTethers,
}

impl PollPhase {
    const COUNT: usize = Self::WrecksTethers as usize + 1;
    const ALL: [Self; Self::COUNT] = [
        Self::Settle,
        Self::Populate,
        Self::Docking,
        Self::DroneThreats,
        Self::Brains,
        Self::Targets,
        Self::Modules,
        Self::DecloakMissilesDots,
        Self::Deployables,
        Self::Drones,
        Self::Reconcile,
        Self::WrecksTethers,
    ];

    fn name(self) -> &'static str {
        match self {
            Self::Settle => "settle",
            Self::Populate => "populate",
            Self::Docking => "docking",
            Self::DroneThreats => "drone threats",
            Self::Brains => "brains",
            Self::Targets => "targets",
            Self::Modules => "modules",
            Self::DecloakMissilesDots => "decloak, missiles and dots",
            Self::Deployables => "deployables",
            Self::Drones => "drones",
            Self::Reconcile => "reconcile",
            Self::WrecksTethers => "wrecks and tethers",
        }
    }
}

/// Where the time of a poll went, written to the log only for a poll slow enough to hold up the commands waiting behind it.
struct PollLaps {
    started: std::time::Instant,
    last: std::time::Instant,
    laps: [std::time::Duration; PollPhase::COUNT],
}

impl PollLaps {
    const SLOW: std::time::Duration = std::time::Duration::from_secs(1);

    fn start() -> Self {
        let now = std::time::Instant::now();
        Self { started: now, last: now, laps: [std::time::Duration::ZERO; PollPhase::COUNT] }
    }

    fn mark(&mut self, phase: PollPhase) {
        let now = std::time::Instant::now();
        self.record(phase, now);
    }

    fn record(&mut self, phase: PollPhase, now: std::time::Instant) {
        self.laps[phase as usize] = now - self.last;
        self.last = now;
    }

    fn slow_phases(&self) -> impl Iterator<Item = (&'static str, std::time::Duration)> + '_ {
        PollPhase::ALL.into_iter().filter_map(|phase| {
            let lap = self.laps[phase as usize];
            (lap.as_millis() >= 50).then(|| (phase.name(), lap))
        })
    }

    fn report(&self, scene: impl FnOnce() -> String) {
        let took = self.started.elapsed();
        if took < Self::SLOW {
            return;
        }
        let phases: Vec<String> =
            self.slow_phases().map(|(phase, lap)| format!("{phase} {:.2} s", lap.as_secs_f64())).collect();
        eprintln!("eve-sim: a poll of {} took {:.1} s: {}", scene(), took.as_secs_f64(), phases.join(", "));
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::Duration;

    #[test]
    fn tick_perf_poll_laps_preserve_slow_phase_order_and_threshold() {
        let expected = [
            ("settle", 49),
            ("populate", 50),
            ("docking", 51),
            ("drone threats", 10),
            ("brains", 125),
            ("targets", 0),
            ("modules", 230),
            ("decloak, missiles and dots", 75),
            ("deployables", 49),
            ("drones", 51),
            ("reconcile", 90),
            ("wrecks and tethers", 900),
        ];
        let mut laps = PollLaps::start();
        let mut at = laps.started;
        for (phase, (label, milliseconds)) in PollPhase::ALL.into_iter().zip(expected) {
            assert_eq!(phase.name(), label);
            at += Duration::from_millis(milliseconds);
            laps.record(phase, at);
        }
        assert_eq!(laps.last, at);
        assert_eq!(
            laps.slow_phases().collect::<Vec<_>>(),
            expected
                .into_iter()
                .filter(|(_, milliseconds)| *milliseconds >= 50)
                .map(|(label, milliseconds)| (label, Duration::from_millis(milliseconds)))
                .collect::<Vec<_>>()
        );
    }
}
