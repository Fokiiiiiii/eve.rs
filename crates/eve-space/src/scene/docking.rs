use super::*;
use crate::locators::{CAPITAL, LARGE, SUPERCAPITAL, category_of};
use crate::modules::DISALLOW_DOCKING;

impl Scene {
    /// Removes a ship held by the scene under the synthetic session created when its pilot ejected or boarded another ship.
    pub fn remove_unpiloted_ship(&mut self, ship_id: i64, now: i64) -> Option<Vec<Out>> {
        let fake_session = self.unpiloted.remove(&ship_id)?;
        self.leave(fake_session, Departure::Docked, now)
    }

    /// Puts a ship in space at the station it undocks from, moving away at its top speed.
    pub fn undock(
        &mut self,
        session: SessionId,
        spec: ShipSpec,
        station_id: i64,
        now: i64,
    ) -> Result<Vec<Out>, SceneError> {
        if self.pilots.contains_key(&session) {
            return Err(SceneError::AlreadyInSpace(session));
        }
        let station = self
            .system
            .body(station_id)
            .filter(|b| is_dock_body(b))
            .ok_or(SceneError::UnknownStation(station_id))?;
        let (position, direction) = undock_place(station, spec.group_id);
        let mut out = self.wake_dormant(now);
        let speed = spec.max_velocity;
        let modules = Modules::with_charge(
            spec.capacitor_capacity,
            spec.capacitor_recharge_s,
            spec.condition.charge,
            now,
        );
        let velocity = Vec3::new(direction.x * speed, direction.y * speed, direction.z * speed);
        let ship = Ship::new(spec, position, velocity, direction, 1.0, Course::Goto, now);
        let entered = self.next_entry();
        let mut pilot = Pilot::new(ship, modules, entered, now, now + UNDOCK_PROTECTION);
        pilot.leaving_station = Some(station_id);
        self.pilots.insert(session, pilot);
        out.extend(self.announce_arrival(session, now));
        Ok(out)
    }

    /// Restores a pilot whose ship is already in space at its saved position.
    pub fn enter_in_space(
        &mut self,
        session: SessionId,
        spec: ShipSpec,
        position: [f64; 3],
        direction: [f64; 3],
        now: i64,
    ) -> Result<Vec<Out>, SceneError> {
        if self.pilots.contains_key(&session) {
            return Err(SceneError::AlreadyInSpace(session));
        }
        let mut out = self.wake_dormant(now);
        let position = Vec3::new(position[0], position[1], position[2]);
        let direction = Vec3::new(direction[0], direction[1], direction[2]);
        let modules = Modules::with_charge(
            spec.capacitor_capacity,
            spec.capacitor_recharge_s,
            spec.condition.charge,
            now,
        );
        let ship = Ship::new(spec, position, Vec3::new(0.0, 0.0, 0.0), direction, 0.0, Course::Stop, now);
        let entered = self.next_entry();
        let mut pilot = Pilot::new(ship, modules, entered, now, now);
        pilot.jumped_in = true;
        self.pilots.insert(session, pilot);
        out.extend(self.announce_arrival(session, now));
        Ok(out)
    }

    /// Puts a ship in space at the anchor of its system, where a game master's relocation brings a pilot (EVE.js `buildSolarSystemSpawnState`): off the
    /// system's first stargate, else its first station, else its first body, on the x axis past the anchor's surface by the ship's radius and
    /// `ANCHOR_CLEARANCE`, facing the anchor. A system with no body is entered at 1 000 000 m along x.
    pub fn enter_at_anchor(
        &mut self,
        session: SessionId,
        spec: ShipSpec,
        now: i64,
    ) -> Result<Vec<Out>, SceneError> {
        let (position, direction) = self.public_anchor_pose(spec.radius);
        self.enter_in_space(session, spec, position, direction, now)
    }

    pub(crate) fn public_anchor_pose(&self, radius: f64) -> ([f64; 3], [f64; 3]) {
        let anchor = self
            .system
            .bodies
            .iter()
            .find(|body| body.kind == BodyKind::Stargate)
            .or_else(|| self.system.bodies.iter().find(|body| is_dock_body(body)))
            .or_else(|| self.system.bodies.first());
        match anchor {
            Some(body) => {
                let offset = body.radius + radius + ANCHOR_CLEARANCE;
                ([body.position.x + offset, body.position.y, body.position.z], [-1.0, 0.0, 0.0])
            }
            None => ([1_000_000.0, 0.0, 0.0], [1.0, 0.0, 0.0]),
        }
    }

    pub fn leave(&mut self, session: SessionId, why: Departure, now: i64) -> Option<Vec<Out>> {
        self.leave_inner(session, why, now, true)
    }

    pub(crate) fn leave_without_scene_cleanup(
        &mut self,
        session: SessionId,
        why: Departure,
        now: i64,
    ) -> Option<Vec<Out>> {
        self.leave_inner(session, why, now, false)
    }

    fn leave_inner(
        &mut self,
        session: SessionId,
        why: Departure,
        now: i64,
        clean_kept_scene: bool,
    ) -> Option<Vec<Out>> {
        let leaves_hull = matches!(why, Departure::Ejected | Departure::Boarded | Departure::CombatLogoff);
        let mut out = self.clear_tether_policy(session, now);
        if let Some(structure_id) = self.controlled_structure_id(session) {
            out.extend(self.teardown_controlled_structure(session, structure_id, now));
            self.controlled_structures.remove(&session);
            if !leaves_hull {
                self.widowed.remove(&session);
            }
            return Some(out);
        }
        if leaves_hull && self.pilots.contains_key(&session) {
            self.settle_pilot(session, now);
            out = self.with_backlog(out);
        }
        out.extend(self.end_projections(session, now));
        if self.pilots.get(&session).is_some_and(|pilot| !pilot.npc_ewar_due.is_empty()) {
            out.extend(self.stop_all_modules(session, now));
        }
        if why == Departure::CombatLogoff {
            out.extend(self.stop_for_combat_logoff(session, now));
        }
        out.extend(self.end_npc_combat_activities(session));
        if matches!(why, Departure::Ejected | Departure::Boarded | Departure::Stored) {
            out.extend(self.clear_locks(session, true, now));
        }
        let mut pilot = self.pilots.remove(&session)?;
        out.extend(pilot.clear_overheat(session, now));
        self.tournament.departed(
            super::tournament::TournamentPilot {
                character_id: pilot.ship.spec.character_id,
                ship_id: pilot.ship.spec.ship_id,
            },
            now,
        );
        if let Some(brains) = self.brains.as_mut() {
            brains.forget(session);
        }
        let ship_id = pilot.ship.spec.ship_id;
        out.extend(self.drop_targeting(ship_id, &pilot.targeting, None, now));
        let logoff_at = matches!(why, Departure::LoggedOff | Departure::CombatLogoff)
            .then_some((pilot.ship.position, pilot.ship.spec.radius));
        out.extend(self.release_drones(session, logoff_at, now));

        if leaves_hull {
            // A reserved jump belongs to the departing pilot. The offline hull stays at the saved pose.
            pilot.jump = None;
            let fake_session = (1_u64 << 61).saturating_add(self.next_entry());
            // Preserve the client's ballpark while its active ship changes.
            if pilot.bound && why != Departure::CombatLogoff {
                let mut sees = std::mem::take(&mut pilot.sees);
                // The client's own ball was implicit in the old view.
                sees.insert(fake_session);
                self.widowed.insert(
                    session,
                    Widow {
                        bound: pilot.bound,
                        sees,
                        sees_wrecks: std::mem::take(&mut pilot.sees_wrecks),
                        sees_abyssal_traces: std::mem::take(&mut pilot.sees_abyssal_traces),
                        sees_asteroids: std::mem::take(&mut pilot.sees_asteroids),
                    },
                );
            }
            // Keep the existing ball targetable and update the client flags in place.
            // The pilot is gone; inventory ownership stays with the hull.
            pilot.ship.spec.character_id = 0;
            pilot.ship.spec.corporation_id = 0;
            pilot.ship.spec.alliance_id = 0;
            pilot.ship.spec.war_faction_id = 0;
            pilot.ship.spec.security_status = 0.0;
            pilot.flight = None;
            pilot.ship.course = Course::Stop;
            let position = pilot.ship.position;
            let velocity = pilot.ship.velocity;
            let stamp = self.next_stamp(now);
            let actions = vec![
                payload::action(stamp, "SetBallInteractive", [id(ship_id), int(0)]),
                // Start the braking coast for every viewer from the same position and velocity.
                payload::action(
                    stamp,
                    "SetBallPosition",
                    with_id(&id(ship_id), vector(position.x, position.y, position.z)),
                ),
                payload::action(
                    stamp,
                    "SetBallVelocity",
                    with_id(&id(ship_id), vector(velocity.x, velocity.y, velocity.z)),
                ),
                payload::action(stamp, "Stop", [id(ship_id)]),
                payload::ship_slim_item_change(stamp, &pilot.ship),
            ];
            let own =
                if pilot.bound && why != Departure::CombatLogoff { actions.clone() } else { Vec::new() };
            out.extend(self.tell_split(session, own, actions));
            // Only the simulation session changes; observers retain the same item ID.
            self.rekey_ship_in_views(session, fake_session);
            pilot.bound = false;
            pilot.sees.clear();
            pilot.sees_wrecks.clear();
            pilot.sees_abyssal_traces.clear();
            pilot.sees_asteroids.clear();
            self.unpiloted.insert(ship_id, fake_session);
            self.pilots.insert(fake_session, pilot);
            return Some(out);
        }

        if why == Departure::Stored {
            self.widowed.insert(
                session,
                Widow {
                    bound: pilot.bound,
                    sees: pilot.sees,
                    sees_wrecks: pilot.sees_wrecks,
                    sees_abyssal_traces: pilot.sees_abyssal_traces,
                    sees_asteroids: pilot.sees_asteroids,
                },
            );
            if pilot.bound {
                let stamp = self.next_stamp(now);
                out.push(Self::update(session, vec![payload::remove_ships(stamp, [ship_id])]));
            }
        }
        self.remove_pending_crime_events(ship_id);
        out.extend(self.announce_departure(session, ship_id, now));
        if clean_kept_scene && why != Departure::Stored && self.kept_only_for_drones() {
            self.dormant_since = Some(now);
            self.freeze_abandoned_drones(now);
            out.extend(self.remove_non_drone_npcs(now));
        }
        Some(out)
    }

    /// Rebase retained drones before admitting a new resident to a dormant scene.
    pub(super) fn wake_dormant(&mut self, now: i64) -> Vec<Out> {
        if self.dormant_since.take().is_none() {
            return Vec::new();
        }
        let out = self.remove_non_drone_npcs(now);
        for pilot in self.pilots.values_mut() {
            pilot.settled_at = now;
        }
        self.freeze_abandoned_drones(now);
        out
    }

    pub(super) fn freeze_abandoned_drones(&mut self, now: i64) {
        let sessions: Vec<_> = self
            .drones
            .keys()
            .copied()
            .filter(|session| self.controller_of_drone(*session) == Some(0))
            .collect();
        for session in sessions {
            if let Some(pilot) = self.pilots.get_mut(&session) {
                pilot.settled_at = now;
                pilot.ship.velocity = Vec3::new(0.0, 0.0, 0.0);
                pilot.ship.speed_fraction = 0.0;
                pilot.ship.course = Course::Stop;
                pilot.flight = None;
                pilot.jump = None;
            }
        }
    }

    pub(super) fn dock(&mut self, session: SessionId, station_id: i64, now: i64) -> Vec<Out> {
        let code = Command::Dock { station_id }.code();
        let Some(station) = self.system.body(station_id).filter(|b| is_dock_body(b)).cloned() else {
            return vec![Out::Refused { session, command: code, reason: "STATION_NOT_FOUND" }];
        };
        let pilot = self.pilots.get(&session).expect("the caller checked");
        if let Some(pending) = pilot.docking.as_ref().filter(|p| p.station_id == station_id) {
            return vec![Out::Accepted { session, command: code, at: pending.accepted_at }];
        }
        if let Some(reason) = self.docking_refusal(session, pilot, &station, now) {
            return vec![Out::Refused { session, command: code, reason }];
        }
        let distance = surface_distance(&pilot.ship, station.position, station.radius);
        let docking_range = docking_range(station.kind);
        if distance > docking_range {
            // Aim through the docking boundary: braking at its edge can leave a slow ship just outside.
            let station_approach = station.kind == BodyKind::Station;
            let approach = if station_approach {
                Command::ApproachBookmark { target_id: None, point: Some(station.position) }
            } else {
                Command::FollowBall { target_id: station_id, range: docking_range }
            };
            let mut out = self.steer_pilot(session, approach, now);
            if station_approach && out.iter().any(|event| matches!(event, Out::Accepted { .. })) {
                self.pilots.get_mut(&session).expect("the caller checked").docking_approach =
                    Some(station_id);
            }
            out.retain(|event| !matches!(event, Out::Accepted { .. }));
            out.push(Out::Approaching { session, command: code, distance });
            return out;
        }
        let mut out = self.accept_docking(session, station_id, now);
        out.push(Out::Accepted { session, command: code, at: now });
        out
    }

    /// The simulation-owned checks shared by a direct dock request and arrival from a station approach.
    pub(super) fn docking_refusal(
        &self,
        session: SessionId,
        pilot: &Pilot,
        station: &crate::world::Body,
        now: i64,
    ) -> Option<&'static str> {
        // a doomsday's windows hold the ship: a held ship follows no orders (IMMOBILE), and a ship in its no-jump window does not dock either (the
        // reference's disallowDocking on the running module: the module runs for that window)
        if pilot.immobile_until > now {
            return Some("IMMOBILE");
        }
        if pilot.no_jump_until > now {
            return Some("DOCKING_BLOCKED");
        }
        if pilot.disrupted_until > now {
            return Some("DOCKING_DISRUPTED");
        }
        // a running module that disallows docking (disallowDocking 2354: a siege, a triage, a sensor array) keeps the ship from the station
        if self.overlay(session, pilot.ship.spec.ship_id, DISALLOW_DOCKING) > 0.0 {
            return Some("DOCKING_DISALLOWED_BY_MODULE");
        }
        if pilot
            .modules
            .running
            .iter()
            .any(|run| matches!(run.effect.action.as_ref(), Some(crate::modules::Action::Panic { .. })))
        {
            return Some("DOCKING_BLOCKED");
        }
        if pilot.jump.is_some() {
            return Some("JUMPING");
        }
        if pilot.flight.as_ref().is_some_and(|flight| !flight.is_coasting()) {
            return Some("IN_WARP");
        }
        dock_refusal(station, pilot.ship.spec.group_id)
    }

    /// The ship is in range and the docking begins: the client is told, and the ship stops and waits for the docking to take its time.
    pub(super) fn accept_docking(&mut self, session: SessionId, station_id: i64, now: i64) -> Vec<Out> {
        let stamp = self.next_stamp(now);
        let pilot = self.pilots.get_mut(&session).expect("the caller checked");
        pilot.flight = None;
        pilot.warp_target = None;
        let ship = &mut pilot.ship;
        ship.speed_fraction = 0.0;
        ship.course = Course::Stop;
        ship.velocity = Vec3::ZERO;
        pilot.docking = Some(PendingDock { station_id, accepted_at: now, ready: false });
        let ship_id = id(ship.spec.ship_id);
        let mut out = vec![Self::notify_charid(session, "OnDockingAccepted", vec![id(station_id)])];
        out.extend(self.tell_all(
            session,
            vec![
                payload::action(stamp, "SetBallMassive", [ship_id.clone(), int(0)]),
                payload::action(stamp, "Stop", [ship_id]),
            ],
        ));
        out
    }

    pub(super) fn resolve_docking(
        &mut self,
        session: SessionId,
        station_id: i64,
        allowed: bool,
        now: i64,
    ) -> Vec<Out> {
        let Some(pending) = self.pilots.get(&session).and_then(|pilot| pilot.docking.as_ref()) else {
            return Vec::new();
        };
        if pending.station_id != station_id || !pending.ready {
            return Vec::new();
        }

        if !allowed {
            let ship_id = self.pilots[&session].ship.spec.ship_id;
            self.pilots.get_mut(&session).expect("the pilot was checked").docking = None;
            let stamp = self.next_stamp(now);
            return self
                .tell_all(session, vec![payload::action(stamp, "SetBallMassive", [id(ship_id), int(1)])]);
        }

        let mut out = self.clear_tether_policy(session, now);
        out.extend(self.end_projections(session, now));
        out.extend(self.stop_all_modules(session, now));
        out.extend(self.clear_locks(session, true, now));
        if let Some(mut pilot) = self.pilots.remove(&session) {
            out.extend(pilot.clear_overheat(session, now));
            self.tournament_departed(pilot.ship.spec.character_id, pilot.ship.spec.ship_id, now);
            out.push(Out::Docked { session, station_id, condition: Self::condition_of(&pilot, now) });
            out.extend(self.drop_targeting(pilot.ship.spec.ship_id, &pilot.targeting, None, now));
            out.extend(self.announce_departure(session, pilot.ship.spec.ship_id, now));
            out.extend(self.release_drones(session, None, now));
        }
        out
    }
}

/// Where a ship comes out of a station and which way it faces: the station type's undock point that suits the ship, turned by the station's
/// orientation (the reference's own table); a type it does not know puts the ship a third of the station's radius from it, out along the
/// station's orientation or away from the star.
pub(super) fn undock_place(station: &crate::world::Body, ship_group: i32) -> (Vec3, Vec3) {
    let structure_yaw = match station.detail {
        crate::world::Detail::Structure { yaw, .. } => Some(yaw),
        _ => None,
    };
    let rotation = structure_yaw
        .map(|yaw| [yaw.to_degrees(), 0.0, 0.0])
        .or_else(|| crate::slim::station_rotation(station.id))
        .unwrap_or([0.0; 3]);
    if let Some(point) = crate::locators::undock_point(station.type_id, ship_group, rotation) {
        let at = Vec3::new(
            station.position.x + point.offset.x,
            station.position.y + point.offset.y,
            station.position.z + point.offset.z,
        );
        return (at, motion::unit(point.direction).unwrap_or(point.direction));
    }
    let direction = structure_yaw
        .map(|yaw| Vec3::new(yaw.sin(), 0.0, yaw.cos()))
        .unwrap_or_else(|| undock_direction(station.id, station.position));
    let distance = UNDOCK_MIN_DISTANCE.max(station.radius * UNDOCK_RADIUS_SHARE);
    let at = Vec3::new(
        station.position.x + direction.x * distance,
        station.position.y + direction.y * distance,
        station.position.z + direction.z * distance,
    );
    (at, direction)
}

/// Which way a ship leaves a station with no known undock point: the station's own orientation when it has one, otherwise away from the star.
pub(super) fn undock_direction(station_id: i64, position: Vec3) -> Vec3 {
    if let Some(angles) = crate::slim::station_rotation(station_id) {
        let (yaw, pitch) = (angles[0].to_radians(), angles[1].to_radians());
        return Vec3::new(yaw.sin() * pitch.cos(), -pitch.sin(), yaw.cos() * pitch.cos());
    }
    motion::unit(position).unwrap_or(Vec3::new(0.0, 0.0, 1.0))
}

pub(super) fn surface_distance(ship: &Ship, station: Vec3, station_radius: f64) -> f64 {
    let (dx, dy, dz) =
        (ship.position.x - station.x, ship.position.y - station.y, ship.position.z - station.z);
    ((dx * dx + dy * dy + dz * dz).sqrt() - ship.spec.radius - station_radius).max(0.0)
}

/// As in EveJS `isDockingServiceOnline`, onlining allows docking so the Quantum Core can be installed.
const STRUCTURE_DISABLED_STATES: [i32; 7] = [0, 1, 2, 113, 114, 115, 116];

/// How far past the surface of its anchor body a ship that is put in space at the anchor is placed, metres (the clearance of EVE.js's spawn state).
const ANCHOR_CLEARANCE: f64 = 5_000.0;

pub(super) fn is_dock_body(body: &crate::world::Body) -> bool {
    matches!(body.kind, BodyKind::Station | BodyKind::Structure)
}

/// The size of a hull as the undock points name it: 0 small, 1 large (a battleship is a subcapital), 2 capital, 3 supercapital.
fn hull_size(ship_group: i32) -> u8 {
    match category_of(ship_group) {
        SUPERCAPITAL => 3,
        CAPITAL => 2,
        LARGE => 1,
        _ => 0,
    }
}

/// Why a ship of `ship_group` may not dock at `body`: a structure in a state that takes no ship, or one whose docks do not take the ship's hull.
/// None when it may. Dockability follows the client's undock-point data when known.
pub(super) fn dock_refusal(body: &crate::world::Body, ship_group: i32) -> Option<&'static str> {
    let Detail::Structure { status, .. } = &body.detail else { return None };
    if STRUCTURE_DISABLED_STATES.contains(&status.state) || status.unanchoring.is_some() {
        return Some("STRUCTURE_DISABLED");
    }
    (!structure_accepts_hull(body.type_id, ship_group)).then_some("SHIP_TOO_LARGE")
}

pub(super) fn structure_accepts_hull(type_id: i32, ship_group: i32) -> bool {
    crate::locators::can_dock(type_id, ship_group).unwrap_or_else(|| hull_size(ship_group) <= 1)
}
