use super::collision_index::{Bounds, CollisionIndex};
use super::*;
use crate::world::{
    ARMOR_REINFORCE, ARMOR_VULNERABLE, Body, HULL_VULNERABLE, SHIELD_VULNERABLE, SKYHOOK_GROUP,
};

impl Scene {
    pub(crate) fn speed_limit_actions(ship: &mut Ship, stamp: u32, actions: &mut Vec<Value>) {
        let ship_id = id(ship.spec.ship_id);
        ship.guidance_speed = None;
        let limit = ship.spec.max_velocity;
        actions.push(payload::action(stamp, "SetMaxSpeed", [ship_id.clone(), real(limit)]));
        if limit == 0.0 {
            // Preserve momentum so Carbon drag brakes the ship from its current speed.
            ship.course = Course::Stop;
            ship.speed_fraction = 0.0;
            actions.push(payload::action(stamp, "Stop", [ship_id.clone()]));
            actions.push(payload::action(stamp, "SetSpeedFraction", [ship_id, real(0.0)]));
        }
    }

    fn stop_tracking(&mut self, session: SessionId, now: i64) -> Vec<Out> {
        let pilot = self.pilots.get_mut(&session).expect("tracking ship");
        stop(&mut pilot.ship);
        let ship_id = id(pilot.ship.spec.ship_id);
        let stamp = self.next_stamp(now);
        self.tell_all(session, vec![payload::action(stamp, "Stop", [ship_id])])
    }

    pub(crate) fn stop_tracking_item(&mut self, item: i64, now: i64) -> Vec<Out> {
        let followers: Vec<_> = self.pilots.iter().filter_map(|(&session, p)| {
            matches!(p.ship.course, Course::Follow { target, .. } | Course::Orbit { target, .. } if target == item).then_some(session)
        }).collect();
        followers.into_iter().flat_map(|session| self.stop_tracking(session, now)).collect()
    }

    pub(super) fn settle_snapshot(&mut self, now: i64) {
        let Some(first) = self.pilots.keys().next().copied() else { return };
        // Keep the first pilot's swept contacts, then skip the remaining passes only
        // if nothing can move, lose tracking or bump again at the same timestamp.
        self.settle_pilot(first, now);
        if !self.snapshot_is_settled(now) {
            for resident in self.pilots.keys().skip(1).copied().collect::<Vec<_>>() {
                self.settle_pilot(resident, now);
            }
        }
    }

    fn snapshot_is_settled(&self, now: i64) -> bool {
        if self.pilots.len() < 2
            || !self.controlled_structures.is_empty()
            || self.wrecks.values().any(|wreck| wreck.pull.is_some())
            || self
                .deployables
                .values()
                .any(|item| matches!(&item.role, crate::deployable::Role::ForceField { .. }))
            || self.pilots.iter().any(|(&session, pilot)| {
                pilot.settled_at != now
                    || pilot.flight.is_some()
                    || pilot.docking.is_some()
                    || pilot.jump.is_some()
                    || pilot.leaving_station.is_some()
                    || !finite_vector(pilot.ship.position)
                    || !pilot.ship.spec.radius.is_finite()
                    || pilot.ship.spec.radius < 0.0
                    || matches!(pilot.ship.course, Course::Follow { target, .. } | Course::Orbit { target, .. }
                        if self.system.body(target).is_none()
                            && self.session_of(target).is_some_and(|other| other != session && !self.can_track_ship(session, other)))
            })
            || self
                .system
                .bodies
                .iter()
                .any(|body| !finite_vector(body.position) || !body.radius.is_finite() || body.radius < 0.0)
        {
            return false;
        }
        let ships: Vec<_> = self
            .pilots
            .iter()
            .filter(|(session, _)| !self.drones.contains_key(session))
            .map(|(_, pilot)| Bounds::sphere(pilot.ship.position, pilot.ship.spec.radius.next_up()))
            .collect();
        let ship_index = CollisionIndex::new(ships.iter().copied());
        let body_index = CollisionIndex::new(
            self.system.bodies.iter().map(|body| Bounds::sphere(body.position, body.radius.next_up())),
        );
        let mut hits = Vec::new();
        for (index, bounds) in ships.into_iter().enumerate() {
            ship_index.candidates(bounds, index + 1, &mut hits);
            if !hits.is_empty() {
                return false;
            }
            body_index.candidates(bounds, 0, &mut hits);
            if !hits.is_empty() {
                return false;
            }
        }
        true
    }

    pub(crate) fn settle_pilot(&mut self, session: SessionId, now: i64) {
        if !self.pilots.contains_key(&session) {
            return;
        }
        let starts = self.settle_all_motion(now);
        self.resolve_collisions(now, None, Some(&starts));
    }

    /// As [`Scene::settle_pilot`]; a ship that follows or orbits another ship is moved after the ship it follows (`depth` stops a ring of ships
    /// that follow one another).
    pub(super) fn settle_pilot_after(&mut self, session: SessionId, now: i64, depth: u8) {
        let pulls = if self.pilots.values().any(|pilot| pilot.settled_at < now) {
            self.pulls_by_source()
        } else {
            BTreeMap::new()
        };
        self.settle_pilot_after_with_pulls(session, now, depth, &pulls, &BTreeMap::new());
    }

    fn settle_pilot_after_with_pulls(
        &mut self,
        session: SessionId,
        now: i64,
        depth: u8,
        pulls: &BTreeMap<i64, Vec<i64>>,
        starts: &BTreeMap<SessionId, (i64, Vec3, bool)>,
    ) {
        let system = Arc::clone(&self.system);
        let course_target = match self.pilots.get(&session).map(|pilot| pilot.ship.course) {
            Some(Course::Follow { target, .. } | Course::Orbit { target, .. })
                if system.body(target).is_none() =>
            {
                Some(target)
            }
            _ => None,
        };
        let followed =
            course_target.and_then(|target| self.session_of(target).filter(|other| *other != session));
        if let Some(other) = followed {
            if depth < MAX_FOLLOW_CHAIN {
                self.settle_pilot_after_with_pulls(other, now, depth + 1, pulls, starts);
            }
            if !self.can_track_ship(session, other) {
                let told = self.stop_tracking(session, now);
                self.backlog.extend(told);
            }
        }
        let mut ship_target = self.course_target_of(session);
        let Some(pilot) = self.pilots.get(&session) else { return };
        // Follow and orbit read the target's pre-step slot, even if that ship was visited first.
        if let Some(target) = &mut ship_target
            && let Some(&(at, position, _)) = followed.and_then(|other| starts.get(&other))
            && at == pilot.settled_at
            && now > at
            && now - at <= TICKS_PER_SECOND - at.rem_euclid(TICKS_PER_SECOND)
        {
            *target = Target::at_rest(position, target.radius);
        }
        let check = pilot.flight.as_ref().and_then(|flight| flight.alignment_check_due(now));
        let scrambled = check.is_some_and(|at| {
            pilot.incoming.scrambled_at(self.scramble_status(session), at)
                || self.overlay(session, pilot.ship.spec.ship_id, crate::modules::WARP_SCRAMBLE_STATUS) > 0.0
        });
        let bubbles: Vec<_> = if let Some(at) = check
            && !scrambled
            && !self.warp_immune(session)
        {
            self.warp_bubbles(at).collect()
        } else {
            Vec::new()
        };
        let pilot = self.pilots.get_mut(&session).expect("the pilot was checked");
        let from = pilot.settled_at;
        let was_warping = pilot.flight.is_some();
        let was_aligning = pilot.flight.as_ref().is_some_and(Flight::is_aligning);
        let before = pilot.ship.position;
        let milestones = settle(pilot, &system, ship_target, now, |position, at| {
            scrambled
                || bubbles.iter().any(|(centre, range, _, expiry, _)| {
                    expiry.is_none_or(|end| end > at)
                        && crate::deployable::distance(position, *centre) <= *range
                })
        });
        let warp_completed = was_warping
            && pilot.flight.is_none()
            && !milestones.iter().any(|milestone| matches!(milestone, Milestone::Disrupted { .. }));
        let entered_warp = was_aligning
            && (pilot.flight.as_ref().is_some_and(Flight::is_warping)
                || milestones.iter().any(|milestone| matches!(milestone, Milestone::Dropped { .. })));
        if entered_warp {
            let told = self.end_projections(session, now);
            self.backlog.extend(told);
        }
        // the force field of a tower stops a ship it does not admit at its boundary, and the clients that see the ship are told what it did (protocol 104)
        let harmonic_before =
            self.force_field_harmonics.get(&session).copied().unwrap_or(super::force_field::NO_HARMONIC);
        let correction = self.enforce_force_fields(session, before, warp_completed);
        self.publish_force_field(session, now, harmonic_before, correction);
        // a wreck this ship's beam pulls moves over the same time as the ship
        self.advance_pulled_by(session, from, now, pulls);
        for milestone in milestones {
            let told = self.tell(session, milestone);
            self.backlog.extend(told);
        }
    }

    /// The target a ship's Follow or Orbit course is set on, as the scene holds it now: a ship (where it is once it has moved), an abyssal trace, a wreck, an asteroid, or
    /// a client-visible deployable. None when the course has no such target, or the scene does not hold it (a body is not one of these).
    pub(crate) fn course_target_of(&self, session: SessionId) -> Option<Target> {
        let target = match self.pilots.get(&session).map(|pilot| pilot.ship.course) {
            Some(Course::Follow { target, .. } | Course::Orbit { target, .. })
                if self.system.body(target).is_none() =>
            {
                target
            }
            _ => return None,
        };
        if let Some(other) = self.session_of(target).filter(|other| *other != session) {
            return self.target_of_ship(other);
        }
        if let Some(trace) = self.abyssal_traces.get(&target) {
            let [x, y, z] = trace.position;
            return Some(Target::at_rest(Vec3::new(x, y, z), trace.radius));
        }
        if let Some(wreck) = self.wrecks.get(&target) {
            // a wreck or a can does not move
            return Some(Target::at_rest(wreck.position, wreck.radius));
        }
        if let Some(asteroid) = self.asteroids.get(&target) {
            // mineable rocks are stationary targets in this scene.
            return Some(Target::at_rest(asteroid.position, asteroid.radius));
        }
        self.deployables
            .get(&target)
            .filter(|deployable| {
                !matches!(
                    &deployable.role,
                    crate::deployable::Role::DeadspacePocket | crate::deployable::Role::JumpBridge { .. }
                )
            })
            // client-visible deployables (including a control tower hull) are stationary targets.
            .map(|deployable| Target::at_rest(deployable.position, deployable.spec.radius))
    }

    pub(crate) fn settle_all(&mut self, now: i64) {
        self.prune_force_field_sessions();
        let starts = self.settle_all_motion(now);
        self.resolve_collisions(now, None, Some(&starts));
        let released = self.release_orphaned_pulls(now);
        self.backlog.extend(released);
    }

    pub(crate) fn rebase_coast_for_mass_change(&mut self, session: SessionId, mass: f64, at: i64) {
        let Some(pilot) = self.pilots.get(&session) else { return };
        if pilot.ship.spec.mass == mass || !pilot.flight.as_ref().is_some_and(Flight::is_coasting) {
            return;
        }
        if pilot.settled_at < at {
            self.settle_pilot_after(session, at, 0);
        }
        let pilot = self.pilots.get_mut(&session).expect("the pilot was checked");
        if let Some(flight) = &mut pilot.flight {
            // A cycle can be processed after motion for this tick. Keep the pose already settled.
            flight.rebase_coast(&pilot.ship, pilot.settled_at);
        }
    }

    pub(super) fn settle_all_motion(&mut self, now: i64) -> BTreeMap<SessionId, (i64, Vec3, bool)> {
        let starts: BTreeMap<SessionId, (i64, Vec3, bool)> = self
            .pilots
            .iter()
            .filter(|(session, _)| !self.controlled_structures.contains_key(session))
            .map(|(session, pilot)| {
                (
                    *session,
                    (pilot.settled_at, pilot.ship.position, pilot.flight.is_some() || pilot.jump.is_some()),
                )
            })
            .collect();
        let pulls = if self.pilots.values().any(|pilot| pilot.settled_at < now) {
            self.pulls_by_source()
        } else {
            BTreeMap::new()
        };
        for &session in starts.keys() {
            self.settle_pilot_after_with_pulls(session, now, 0, &pulls, &starts);
        }
        starts
    }

    /// The belt a ship that came to rest at `position` has arrived at: the one it warped to, else the nearest within the landing radius (its id and
    /// where it is).
    pub(super) fn belt_arrived_at(&self, session: SessionId, position: Vec3) -> Option<(i64, Vec3)> {
        let system = &self.system;
        let warped_to = self.pilots.get(&session).and_then(|pilot| pilot.warp_target);
        if let Some(belt) =
            warped_to.and_then(|id| system.body(id)).filter(|body| body.kind == BodyKind::Belt)
        {
            return Some((belt.id, belt.position));
        }
        system
            .bodies
            .iter()
            .filter_map(|body| Self::belt_distance(position, body).map(|distance| (distance, body)))
            .min_by(|(a, left), (b, right)| a.total_cmp(b).then(left.id.cmp(&right.id)))
            .map(|(_, body)| (body.id, body.position))
    }

    fn belt_distance(position: Vec3, body: &Body) -> Option<f64> {
        if body.kind != BodyKind::Belt {
            return None;
        }
        Self::rat_anchor_distance(position, body)
    }

    fn rat_anchor_distance(position: Vec3, body: &Body) -> Option<f64> {
        if !body.radius.is_finite() || body.radius < 0.0 {
            return None;
        }
        let distance = crate::geo::distance3(
            [position.x, position.y, position.z],
            [body.position.x, body.position.y, body.position.z],
        )?;
        (distance <= BELT_LANDING_RADIUS + body.radius).then_some(distance)
    }

    /// Recheck public belts and online nullsec skyhooks while pilots remain nearby.
    pub(super) fn check_occupied_belts(&mut self, now: i64) -> Vec<Out> {
        const INTERVAL: i64 = 30 * TICKS_PER_SECOND;
        if self.abyssal.is_some() || self.last_occupied_belt_check.is_some_and(|last| now - last < INTERVAL) {
            return Vec::new();
        }
        self.last_occupied_belt_check = Some(now);
        let nullsec = self.system.id < 31_000_000 && self.system.security < 0.05;
        let anchors: Vec<_> = self
            .system
            .bodies
            .iter()
            .filter(|body| {
                body.kind == BodyKind::Belt
                    || (nullsec
                        && body.group_id == SKYHOOK_GROUP
                        && matches!(&body.detail, Detail::Structure { planet_id, status, .. }
                            if *planet_id > 0 && matches!(status.state,
                                SHIELD_VULNERABLE | ARMOR_REINFORCE | ARMOR_VULNERABLE | HULL_VULNERABLE)))
            })
            .collect();
        if anchors.is_empty() {
            return Vec::new();
        }
        let mut checked = BTreeSet::new();
        let mut told = Vec::new();
        for session in self.pilots.in_entry_order().iter().copied() {
            let pilot = &self.pilots[&session];
            if crate::npc::is_npc_session(session)
                || pilot.ship.spec.character_id <= 0
                || pilot.jump.is_some()
                || pilot.flight.as_ref().is_some_and(Flight::is_in_warp_mode)
                || self.controlled_structures.contains_key(&session)
            {
                continue;
            }
            for belt in &anchors {
                if Self::rat_anchor_distance(pilot.ship.position, belt).is_some() && checked.insert(belt.id) {
                    told.push(Out::ServiceNotify {
                        session,
                        service: "npc",
                        method: "BeltOccupied",
                        args: vec![
                            int(i64::from(self.system.id)),
                            id(pilot.ship.spec.ship_id),
                            id(belt.id),
                            real(belt.position.x),
                            real(belt.position.y),
                            real(belt.position.z),
                        ],
                    });
                }
            }
        }
        told
    }

    pub(super) fn position_of(&self, session: SessionId, target_id: i64) -> Vec<Out> {
        let command = Command::PositionOf { target_id }.code();
        let refused = |reason| vec![Out::Refused { session, command, reason }];
        let target = self
            .system
            .body(target_id)
            .map(|body| (body.position, None, Some(body.radius)))
            .or_else(|| self.wrecks.get(&target_id).map(|w| (w.position, Some(w.direction), Some(w.radius))))
            .or_else(|| {
                self.asteroids
                    .get(&target_id)
                    .filter(|rock| self.asteroid_visible_to(session, rock))
                    .map(|rock| (rock.position, Some(rock.direction), Some(rock.radius)))
            })
            .or_else(|| {
                self.pilots.values().find(|pilot| pilot.ship.spec.ship_id == target_id).map(|pilot| {
                    (pilot.ship.position, Some(pilot.ship.direction), Some(pilot.ship.spec.radius))
                })
            })
            .or_else(|| {
                self.deployables.get(&target_id).and_then(|deployable| match &deployable.role {
                    crate::deployable::Role::DeadspacePocket | crate::deployable::Role::JumpBridge { .. } => {
                        None
                    }
                    _ => Some((deployable.position, None, Some(deployable.spec.radius))),
                })
            });
        let Some((position, direction, radius)) = target else {
            return refused("TARGET_NOT_FOUND");
        };
        vec![Out::Position { session, command, position, direction, radius }]
    }

    /// The point `distance` metres ahead of a ship along its heading (EVE.js `buildDeployableSpawnState`: the ship's position plus its direction times the distance).
    /// A ship with no heading gets +x. The ship is the pilot's, so a session with no ship in space is refused.
    pub(super) fn drop_point(&self, session: SessionId, distance: f64) -> Vec<Out> {
        let command = Command::DropPoint { distance }.code();
        let refused = |reason| vec![Out::Refused { session, command, reason }];
        if !distance.is_finite() || distance < 0.0 {
            return refused("BAD_DISTANCE");
        }
        let Some(pilot) = self.pilots.get(&session) else {
            return refused("NO_SHIP_IN_SPACE");
        };
        let heading = pilot.ship.direction;
        let length = (heading.x * heading.x + heading.y * heading.y + heading.z * heading.z).sqrt();
        let (ux, uy, uz) = if length > 0.0 {
            (heading.x / length, heading.y / length, heading.z / length)
        } else {
            (1.0, 0.0, 0.0)
        };
        let at = pilot.ship.position;
        let position = Vec3::new(at.x + ux * distance, at.y + uy * distance, at.z + uz * distance);
        vec![Out::Position { session, command, position, direction: None, radius: None }]
    }

    /// A movement command of a ship that is in the scene (settled first, at `now`).
    pub(super) fn steer_pilot(&mut self, session: SessionId, command: Command, now: i64) -> Vec<Out> {
        let code = command.code();
        let target = match command {
            Command::ApproachBookmark { target_id: Some(target_id), .. } => {
                self.target_of(target_id, session)
            }
            Command::FollowBall { target_id, .. }
            | Command::Orbit { target_id, .. }
            | Command::AlignTo { target_id } => self.target_of(target_id, session),
            _ => None,
        };
        let pilot = self.pilots.get(&session).expect("the caller checked");
        let coasting = pilot.flight.as_ref().is_some_and(|flight| flight.is_coasting());
        let stopping_alignment =
            matches!(command, Command::Stop) && pilot.flight.as_ref().is_some_and(Flight::is_aligning);
        if pilot.immobile_until > now {
            // a ship held by a doomsday's immobility window follows no orders
            return vec![Out::Refused { session, command: code, reason: "IMMOBILE" }];
        }
        if pilot.docking.is_some() {
            // a ship that is docking follows no orders
            return vec![Out::Refused { session, command: code, reason: "DOCKING" }];
        }
        if pilot.jump.is_some() {
            // nor does one that has gone into a gate
            return vec![Out::Refused { session, command: code, reason: "JUMPING" }];
        }
        if pilot.modules.is_mjd_spooling() {
            return vec![Out::Refused { session, command: code, reason: "MJD_SPOOLING" }];
        }
        if pilot.flight.is_some() && !coasting && !stopping_alignment {
            return vec![Out::Refused { session, command: code, reason: "IN_WARP" }];
        }
        if (pilot.modules.locks_speed() || pilot.ship.spec.max_velocity == 0.0)
            && !matches!(command, Command::Stop | Command::SetSpeedFraction(0.0))
        {
            return vec![Out::Refused { session, command: code, reason: "IMMOBILE" }];
        }
        let command = match command {
            Command::FollowBall { target_id, range } if range.is_finite() && range > 50.0 => {
                let boundary = self.system.body(target_id).is_some_and(|body| match body.kind {
                    BodyKind::Stargate => range == crate::gate::JUMP_RANGE,
                    BodyKind::Station | BodyKind::Structure => range == docking_range(body.kind),
                    _ => false,
                }) || self.deployables.get(&target_id).is_some_and(|body| {
                    body.role == crate::deployable::Role::AccelerationGate
                        && range == crate::deployable::Deployable::GATE_ACTIVATION_RANGE
                }) || self.wrecks.get(&target_id).is_some_and(|wreck| wreck.pull.is_none());
                if boundary {
                    // Leave one tick of braking room inside a stationary interaction's reach.
                    // Use the client's 50 m approachRange as the nearest aim point.
                    let (fraction, _) = resumed_speed(&pilot.ship, 1.0);
                    let braking_room = pilot.ship.spec.max_velocity * fraction * motion::DESTINY_TICK_SECONDS;
                    Command::FollowBall { target_id, range: (range - braking_room).max(50.0).floor() }
                } else {
                    command
                }
            }
            _ => command,
        };
        let mut out = self.cancel_stargate_jump_cloak(session, now);
        let pilot = self.pilots.get_mut(&session).expect("the caller checked");
        if coasting {
            // The destiny client has left WARP mode at the drop and can steer during the physical coast.
            // Keep the integrated velocity; only discard the old warp course and arrival target.
            pilot.flight = None;
            pilot.ship.course = Course::Stop;
            pilot.warp_target = None;
        }
        if stopping_alignment {
            pilot.flight = None;
            pilot.warp_target = None;
        }
        match self.apply_steering(session, target, command, now) {
            Ok(actions) => {
                out.extend(actions);
                out.push(Out::Accepted { session, command: code, at: now });
            }
            Err(reason) => out.push(Out::Refused { session, command: code, reason }),
        }
        out
    }

    pub(crate) fn apply_steering(
        &mut self,
        session: SessionId,
        target: Option<Target>,
        command: Command,
        now: i64,
    ) -> Result<Vec<Out>, &'static str> {
        let pilot = self.pilots.get_mut(&session).ok_or("NO_SHIP_IN_SPACE")?;
        let actions = match steer(&mut pilot.ship, target, command) {
            Steering::Refused(reason) => return Err(reason),
            Steering::Nothing => return Ok(Vec::new()),
            Steering::Actions(actions) => actions,
        };
        pilot.ship.guidance_speed = None;
        let ship_id = id(pilot.ship.spec.ship_id);
        let stamp = self.next_stamp(now);
        let actions = actions
            .into_iter()
            .map(|(name, args)| {
                let mut all = vec![ship_id.clone()];
                all.extend(args);
                payload::action(stamp, name, all)
            })
            .collect();
        Ok(self.tell_all(session, actions))
    }
}

pub(super) fn with_id(ship_id: &Value, rest: [Value; 3]) -> Vec<Value> {
    let mut args = vec![ship_id.clone()];
    args.extend(rest);
    args
}

/// Brings a ship's position and velocity to `now`: it eases towards the speed it is asked for, the way the client integrates it, and a ship
/// that follows or orbits a body is steered by where the body is.
pub(super) fn settle(
    pilot: &mut Pilot,
    system: &SolarSystem,
    ship_target: Option<Target>,
    now: i64,
    disrupted: impl Fn(Vec3, i64) -> bool,
) -> Vec<Milestone> {
    let from = pilot.settled_at;
    if now <= from {
        return Vec::new();
    }
    pilot.settled_at = now;
    let seconds = (now - from) as f64 / TICKS_PER_SECOND as f64;
    if let Some(flight) = pilot.flight.as_mut() {
        let advance = flight.advance_checking_entry(&mut pilot.ship, from, now, disrupted);
        if advance.milestones.iter().any(|milestone| matches!(milestone, Milestone::Dropped { .. })) {
            // The flight remains attached while the ship slows down, but the client has exited warp.
            pilot.ship.course = Course::Stop;
        }
        if let Some(rested) = advance.finished_at {
            // the warp is over: what is left of the time is a stopped ship's
            pilot.flight = None;
            pilot.ship.course = Course::Stop;
            if advance.milestones.iter().any(|milestone| matches!(milestone, Milestone::Disrupted { .. })) {
                pilot.warp_target = None;
            } else {
                pilot.ship.speed_fraction = 0.0;
            }
            motion::advance_at(
                &mut pilot.ship,
                (now - rested) as f64 / TICKS_PER_SECOND as f64,
                None,
                rested,
            );
        }
        return advance.milestones;
    }
    let target = match pilot.ship.course {
        Course::Follow { target, .. } | Course::Orbit { target, .. } => ship_target
            .or_else(|| system.body(target).map(|body| Target::at_rest(body.position, body.radius))),
        Course::Goto | Course::GotoPoint { .. } | Course::Stop | Course::Warp { .. } => None,
    };
    motion::advance_at(&mut pilot.ship, seconds, target, from);
    Vec::new()
}

/// The heading of a ship as the client's action names it.
pub(super) fn heading_name(ship: &Ship) -> &'static str {
    match ship.course {
        Course::Goto => "GotoDirection",
        Course::GotoPoint { .. } => "GotoPoint",
        Course::Stop => "Stop",
        Course::Follow { .. } => "FollowBall",
        Course::Orbit { .. } => "Orbit",
        Course::Warp { .. } => "WarpTo",
    }
}

/// The arguments of that action, the ship's id first.
pub(super) fn heading_args(ship: &Ship) -> Vec<Value> {
    let ship_id = id(ship.spec.ship_id);
    match ship.course {
        Course::Goto => {
            with_id(&ship_id, vector(ship.direction.x, ship.direction.y, ship.direction.z)).to_vec()
        }
        Course::Stop => vec![ship_id],
        Course::GotoPoint { point } => vec![ship_id, real(point.x), real(point.y), real(point.z)],
        Course::Follow { target, range } => vec![ship_id, id(target), int(whole(range))],
        Course::Orbit { target, distance } => vec![ship_id, id(target), int(whole(distance))],
        Course::Warp { raw_destination: r, stop_distance, factor, .. } => {
            vec![ship_id, real(r.x), real(r.y), real(r.z), real(stop_distance), int(factor)]
        }
    }
}

/// A distance as the client's actions carry it: whole metres, cut off.
pub(super) fn whole(metres: f64) -> i64 {
    metres.trunc().clamp(i32::MIN as f64, i32::MAX as f64) as i64
}

pub(super) fn speed_of(velocity: Vec3) -> f64 {
    (velocity.x * velocity.x + velocity.y * velocity.y + velocity.z * velocity.z).sqrt()
}

pub(super) fn vector_sub(a: Vec3, b: Vec3) -> Vec3 {
    Vec3::new(a.x - b.x, a.y - b.y, a.z - b.z)
}

/// The speed a ship that is not moving at one has to be asked for to move: what it had, or `otherwise`.
pub(super) fn resumed_speed(ship: &Ship, otherwise: f64) -> (f64, bool) {
    let before = ship.speed_fraction;
    let after = if before > 0.0 { before } else { otherwise };
    (after, (after - before).abs() > 1e-6)
}

pub(super) fn speed_action(ship: &Ship, changed: bool, actions: &mut Vec<(&'static str, Vec<Value>)>) {
    if changed {
        actions.push(("SetSpeedFraction", vec![real(ship.speed_fraction)]));
    }
}

/// Puts a movement command into effect on a ship whose motion is settled, and says what the client is to be told.
/// `target` is what the command's target is (a body or another ship), when the scene has it.
pub(super) fn steer(ship: &mut Ship, target: Option<Target>, command: Command) -> Steering {
    match command {
        Command::SetSpeedFraction(fraction) => {
            let fraction = if fraction.is_finite() { fraction.clamp(0.0, 1.0) } else { 0.0 };
            if fraction <= 0.0 {
                let stopped = stop(ship);
                ship.speed_fraction = 0.0;
                return match stopped {
                    Steering::Actions(mut actions) => {
                        actions.push(("SetSpeedFraction", vec![real(0.0)]));
                        Steering::Actions(actions)
                    }
                    Steering::Nothing => Steering::Actions(vec![("SetSpeedFraction", vec![real(0.0)])]),
                    Steering::Refused(_) => unreachable!("stop only returns Nothing or Actions"),
                };
            }
            ship.speed_fraction = fraction;
            if matches!(ship.course, Course::Stop) {
                ship.course = Course::Goto;
            }
            Steering::Actions(vec![("SetSpeedFraction", vec![real(fraction)])])
        }
        Command::GotoDirection(direction) => {
            let Some(unit) = motion::unit(direction) else { return Steering::Refused("NO_DIRECTION") };
            let (speed, changed) = resumed_speed(ship, 1.0);
            let same = matches!(ship.course, Course::Goto)
                && ship.direction.x * unit.x + ship.direction.y * unit.y + ship.direction.z * unit.z
                    >= 0.999_999;
            if same && !changed {
                return Steering::Nothing;
            }
            ship.direction = unit;
            ship.course = Course::Goto;
            ship.speed_fraction = speed;
            let mut actions = vec![("GotoDirection", vector(unit.x, unit.y, unit.z).to_vec())];
            speed_action(ship, changed, &mut actions);
            Steering::Actions(actions)
        }
        Command::Stop => stop(ship),
        Command::ApproachBookmark { target_id, point } => {
            if let Some(target_id) = target_id.filter(|_| target.is_some()) {
                return steer(ship, target, Command::FollowBall { target_id, range: 0.0 });
            }
            let Some(point) = point else { return Steering::Refused("UNKNOWN_TARGET") };
            if !finite_vector(point) {
                return Steering::Refused("BAD_POINT");
            }
            let (speed, changed) = resumed_speed(ship, 1.0);
            if ship.course == (Course::GotoPoint { point }) && !changed {
                return Steering::Nothing;
            }
            ship.direction = motion::unit(vector_sub(point, ship.position)).unwrap_or(ship.direction);
            ship.course = Course::GotoPoint { point };
            ship.speed_fraction = speed;
            let mut actions = vec![("GotoPoint", vector(point.x, point.y, point.z).to_vec())];
            speed_action(ship, changed, &mut actions);
            Steering::Actions(actions)
        }
        Command::Dock { .. }
        | Command::DockingDecision { .. }
        | Command::WarpTo { .. }
        | Command::WarpToPoint { .. }
        | Command::CurrentWarpDestination
        | Command::ResolveWarpTarget { .. }
        | Command::PositionOf { .. }
        | Command::DropPoint { .. }
        | Command::ScanTargets
        | Command::DirectionalScan
        | Command::Jump { .. }
        | Command::StructureJump { .. }
        | Command::AccelerationGateTransit { .. }
        | Command::CynoJump { .. }
        | Command::OpenBridge { .. }
        | Command::BridgeJump { .. }
        | Command::ConduitJump { .. } => Steering::Refused("NOT_A_MOVEMENT"),
        Command::FollowBall { target_id, range } => {
            if !range.is_finite() {
                return Steering::Refused("BAD_RANGE");
            }
            if target.is_none() {
                return Steering::Refused("UNKNOWN_TARGET");
            }
            let range = range.max(0.0);
            if matches!(ship.course, Course::Follow { target, range: had } if target == target_id && (had - range).abs() < 1.0)
            {
                return Steering::Nothing;
            }
            let (speed, changed) = resumed_speed(ship, 1.0);
            ship.course = Course::Follow { target: target_id, range };
            ship.speed_fraction = speed;
            let mut actions = vec![("FollowBall", vec![id(target_id), int(whole(range))])];
            speed_action(ship, changed, &mut actions);
            Steering::Actions(actions)
        }
        Command::Orbit { target_id, distance } => {
            if !distance.is_finite() {
                return Steering::Refused("BAD_RANGE");
            }
            if target.is_none() {
                return Steering::Refused("UNKNOWN_TARGET");
            }
            let distance = distance.max(0.0);
            if matches!(ship.course, Course::Orbit { target, distance: had } if target == target_id && (had - distance).abs() < 1.0)
                && ship.speed_fraction > 0.0
            {
                return Steering::Nothing;
            }
            let (speed, changed) = resumed_speed(ship, 1.0);
            ship.course = Course::Orbit { target: target_id, distance };
            ship.speed_fraction = speed;
            let mut actions = vec![("Orbit", vec![id(target_id), int(whole(distance))])];
            speed_action(ship, changed, &mut actions);
            Steering::Actions(actions)
        }
        Command::AlignTo { .. } => {
            let Some(target) = target else { return Steering::Refused("UNKNOWN_TARGET") };
            let towards = Vec3::new(
                target.position.x - ship.position.x,
                target.position.y - ship.position.y,
                target.position.z - ship.position.z,
            );
            let direction = motion::unit(towards).unwrap_or(ship.direction);
            let (speed, changed) = resumed_speed(ship, 0.75);
            ship.direction = direction;
            ship.course = Course::Goto;
            ship.speed_fraction = speed;
            let mut actions = vec![("GotoDirection", vector(direction.x, direction.y, direction.z).to_vec())];
            speed_action(ship, changed, &mut actions);
            Steering::Actions(actions)
        }
    }
}

/// A ship told to stop keeps its speed fraction and says so unless it already stands still.
pub(super) fn stop(ship: &mut Ship) -> Steering {
    let standing = matches!(ship.course, Course::Stop) && speed_of(ship.velocity) < 0.1;
    ship.course = Course::Stop;
    if standing { Steering::Nothing } else { Steering::Actions(vec![("Stop", Vec::new())]) }
}
