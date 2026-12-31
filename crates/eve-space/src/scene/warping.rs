use super::*;
use crate::modules::WARP_SCRAMBLE_STATUS;

impl Scene {
    /// `CmdWarpToStuff`: resolve a body or ship to its warp-in point and start a warp.
    pub(super) fn warp_to(&mut self, session: SessionId, target_id: i64, range: f64, now: i64) -> Vec<Out> {
        let code = Command::WarpTo { target_id, range }.code();
        let refused = |reason| vec![Out::Refused { session, command: code, reason }];
        if !range.is_finite() || range < 0.0 {
            return refused("BAD_RANGE");
        }
        let Some(pilot) = self.pilots.get(&session) else { return refused("NO_SHIP_IN_SPACE") };
        let Some((raw, stop)) = self.warp_target_point(session, pilot, target_id, range) else {
            return refused("TARGET_NOT_FOUND");
        };
        self.begin_warp(session, code, Some(target_id), raw, stop, now)
    }

    /// Warp to an explicit point, used by saved coordinates and formation placements.
    pub(super) fn warp_to_point(
        &mut self,
        session: SessionId,
        destination: Vec3,
        range: f64,
        now: i64,
    ) -> Vec<Out> {
        let code = Command::WarpToPoint { destination, range }.code();
        let refused = |reason| vec![Out::Refused { session, command: code, reason }];
        if !finite_vector(destination) || !range.is_finite() || range < 0.0 {
            return refused("BAD_WARP_POINT");
        }
        self.begin_warp(session, code, None, destination, range.max(0.0), now)
    }

    pub(super) fn begin_warp(
        &mut self,
        session: SessionId,
        code: u8,
        target_id: Option<i64>,
        raw: Vec3,
        stop: f64,
        now: i64,
    ) -> Vec<Out> {
        self.begin_warp_with(session, code, target_id, raw, stop, now, None, None)
    }

    pub(crate) fn warp_npc(
        &mut self,
        session: SessionId,
        destination: Vec3,
        range: f64,
        speed: f64,
        now: i64,
    ) -> Vec<Out> {
        let code = Command::WarpToPoint { destination, range }.code();
        self.begin_warp_with(session, code, None, destination, range, now, None, Some(speed))
    }

    /// Start a normal warp or an acceleration gate transit, with the same ship state checks.
    #[allow(clippy::too_many_arguments)]
    pub(super) fn begin_warp_with(
        &mut self,
        session: SessionId,
        code: u8,
        target_id: Option<i64>,
        raw: Vec3,
        stop: f64,
        now: i64,
        gate_id: Option<i64>,
        npc_speed: Option<f64>,
    ) -> Vec<Out> {
        let gate_transit = gate_id.is_some();
        let refused = |reason| vec![Out::Refused { session, command: code, reason }];
        let Some(pilot) = self.pilots.get(&session) else { return refused("NO_SHIP_IN_SPACE") };
        if pilot.docking.is_some() {
            return refused("DOCKING");
        }
        if pilot.jump.is_some() {
            return refused("JUMPING");
        }
        if pilot.flight.as_ref().is_some_and(|flight| !flight.is_coasting()) {
            return refused("IN_WARP");
        }
        if pilot.immobile_until > now {
            return refused("IMMOBILE");
        }
        if pilot.disrupted_until > now {
            return refused("WARP_DISRUPTED");
        }
        if pilot.warp_blocked_until > now || pilot.post_jump_scramble_until > now {
            return refused("WARP_BLOCKED");
        }
        // The hull and running stabilizers can cancel incoming scramble points.
        if pilot.incoming.scrambled_with(self.scramble_status(session)) {
            return refused("WARP_SCRAMBLED");
        }
        // a running module of the ship that scrambles it (warpScrambleStatus 104: a siege, a triage, a sensor array) holds it in place
        if self.overlay(session, pilot.ship.spec.ship_id, WARP_SCRAMBLE_STATUS) > 0.0 {
            return refused("WARP_SCRAMBLED");
        }
        let ship = &pilot.ship;
        let to_destination =
            Vec3::new(raw.x - ship.position.x, raw.y - ship.position.y, raw.z - ship.position.z);
        let distance_to_destination = to_destination.x.hypot(to_destination.y).hypot(to_destination.z);
        if !distance_to_destination.is_finite() || stop < 0.0 || stop > distance_to_destination {
            return refused("BAD_WARP_POINT");
        }
        // Check the order as requested. Bubbles, capacitor and the wire all use the same final aim.
        let immediate = distance_to_destination - stop < warp::MINIMUM_WARP_DISTANCE;
        if !gate_transit && immediate {
            return refused("WARP_DISTANCE_TOO_CLOSE");
        }
        let requested_direction = motion::unit(to_destination).unwrap_or(ship.direction);
        let formation_anchor = Vec3::new(
            raw.x - requested_direction.x * stop,
            raw.y - requested_direction.y * stop,
            raw.z - requested_direction.z * stop,
        );
        let pilot_warp = !gate_transit && !crate::npc::is_npc_session(session);
        let raw = if pilot_warp {
            let seed = seed_of(ship.spec.ship_id, pilot.warp_orders as i64, now);
            warp::jitter(raw, &mut PythonRandom::new(seed))
        } else {
            raw
        };
        let toward = motion::unit(movement::vector_sub(raw, ship.position)).unwrap_or(ship.direction);
        let end = Vec3::new(raw.x - toward.x * stop, raw.y - toward.y * stop, raw.z - toward.z * stop);
        let total = ((end.x - ship.position.x).powi(2)
            + (end.y - ship.position.y).powi(2)
            + (end.z - ship.position.z).powi(2))
        .sqrt();
        if !finite_vector(end) || !total.is_finite() {
            return refused("BAD_WARP_POINT");
        }
        let immune = self.warp_immune(session);
        if !immune
            && let Some((source_type, reach, away, source_ship)) = self.warp_bubble_over(ship.position, now)
        {
            // the client says how far from what the ship has to be
            return vec![Out::TargetRefused {
                session,
                command: code,
                reason: "WARP_DISRUPTED_BY_BUBBLE",
                target_type: source_type,
                desired_range: reach,
                actual_distance: away,
                source_ship,
            }];
        }
        if self.cloak_blocks_warp(session) {
            return refused("WARP_BLOCKED_BY_CLOAK");
        }

        let (mut raw, mut stop, mut end, mut total, mut target_id) = (raw, stop, end, total, target_id);
        if !gate_transit
            && !immune
            && let Some(landing) = self.bubbled_warp_landing(end, toward, total, now)
        {
            if npc_speed.is_some() {
                return refused("WARP_DISRUPTED_BY_BUBBLE");
            }
            total = (landing.x - ship.position.x)
                .hypot(landing.y - ship.position.y)
                .hypot(landing.z - ship.position.z);
            if total < warp::MINIMUM_WARP_DISTANCE {
                return refused("WARP_DISTANCE_TOO_CLOSE");
            }
            raw = landing;
            end = landing;
            stop = 0.0;
            target_id = None;
        }

        let mut cost = 0.0;
        let mut partial = false;
        if pilot_warp {
            let per_au = ship.spec.mass * ship.spec.warp_capacitor_need;
            if per_au.is_finite() && per_au > 0.0 {
                let charge = pilot.modules.capacitor.as_ref().map_or(0.0, |cap| cap.charge_at(now));
                // Capacitor is charged to the point named in WarpTo, before subtracting its stop distance.
                cost = per_au * ((total + stop) / warp::ONE_AU);
                if cost > charge + 1e-6 {
                    let reach = (charge / per_au) * warp::ONE_AU;
                    total = reach - stop;
                    if total < warp::MINIMUM_WARP_DISTANCE {
                        return refused("WARP_CAPACITOR_TOO_LOW");
                    }
                    let point = |d| {
                        Vec3::new(
                            ship.position.x + toward.x * d,
                            ship.position.y + toward.y * d,
                            ship.position.z + toward.z * d,
                        )
                    };
                    raw = point(reach);
                    end = point(total);
                    target_id = None;
                    cost = charge;
                    partial = true;
                }
            }
        }

        let warp_speed = npc_speed.unwrap_or(ship.spec.warp_speed_au);
        let profile = warp::Profile::new(total, warp_speed, ship.spec.max_velocity);
        let ship_id = id(ship.spec.ship_id);
        let mut out = self.cancel_stargate_jump_cloak(session, now);
        out.extend(self.break_tether(session, now));
        if gate_transit {
            out.extend(self.end_projections(session, now));
        }
        let stamp = self.next_stamp(now);
        let pilot = self.pilots.get_mut(&session).expect("checked above");
        if pilot_warp {
            pilot.warp_orders = pilot.warp_orders.wrapping_add(1);
        }
        pilot.ship.course = Course::Warp {
            raw_destination: raw,
            target_point: end,
            stop_distance: stop,
            total_distance: total,
            factor: profile.factor,
            active: false,
            effect_stamp: -1,
        };
        pilot.ship.speed_fraction = 1.0;
        pilot.ship.direction = toward;
        pilot.flight = Some(if immediate {
            Flight::begin_gate(now, raw, &mut pilot.ship)
        } else if gate_transit {
            Flight::align_for_gate(now, raw)
        } else {
            Flight::begin(now, raw, stop)
        });
        pilot.warp_target = target_id;
        pilot.warp_formation_anchor = formation_anchor;
        let capacitor_update = if cost > 0.0
            && let Some(capacitor) = pilot.modules.capacitor.as_mut()
        {
            let (before, after) = capacitor.draw(now, cost);
            Some(Self::charge_told(
                session,
                pilot.ship.spec.character_id,
                pilot.ship.spec.ship_id,
                now,
                after,
                before,
            ))
        } else {
            None
        };
        let gate_effect =
            gate_id.map(|gate| warp_effect(stamp, id(gate), ship_id.clone(), "effects.WarpGateEffect"));
        let mut own = Vec::with_capacity(4);
        if immediate {
            own.push(payload::action(
                stamp,
                "EntityWarpIn",
                [ship_id, real(raw.x), real(raw.y), real(raw.z), int(profile.factor)],
            ));
            own.extend(gate_effect);
        } else {
            own.extend(gate_effect);
            own.push(warp_effect(stamp, ship_id.clone(), Value::None, "effects.Warping"));
            own.push(payload::action(stamp, "SetSpeedFraction", [ship_id.clone(), real(1.0)]));
            own.push(payload::action(
                stamp,
                "WarpTo",
                [ship_id, real(raw.x), real(raw.y), real(raw.z), real(stop), int(profile.factor)],
            ));
        }
        // The order starts the Destiny warp mode for the pilot and every current observer on the same stamp.
        out.extend(self.tell_all(session, own));
        out.extend(capacitor_update);
        if partial {
            out.push(Self::dogma_notify(
                session,
                "OnEffectMessage",
                vec![Value::Str("WarpingWithAvailablePower".into()), Value::Dict(vec![])],
            ));
        }
        out.push(Out::Accepted { session, command: code, at: now });
        out
    }

    /// Fighters returning to their carrier ignore bubbles, but still check warp scrambling.
    pub(crate) fn warp_immune(&self, session: SessionId) -> bool {
        self.is_fighter(session)
            || self.pilots.get(&session).is_some_and(|pilot| pilot.ship.spec.warp_bubble_immune)
            || self
                .running_actions(session)
                .any(|action| matches!(action, crate::modules::Action::WarpImmunity))
    }

    /// The hull's scramble status plus the deltas from running warp core stabilizers.
    pub(crate) fn scramble_status(&self, session: SessionId) -> f64 {
        let base = self.pilots.get(&session).map_or(0.0, |pilot| pilot.ship.spec.hull_warp_scramble_status);
        self.running_actions(session)
            .map(|action| match action {
                crate::modules::Action::ScrambleStatus { delta } => *delta,
                _ => 0.0,
            })
            .sum::<f64>()
            + base
    }

    /// Whether a cloaking device that is not warp-safe runs on the ship of `session`: such a cloak holds the ship out of warp until it decloaks.
    pub(crate) fn cloak_blocks_warp(&self, session: SessionId) -> bool {
        self.running_actions(session)
            .any(|action| matches!(action, crate::modules::Action::Cloak { warp_safe: false, .. }))
    }

    /// The actions of the effects that run on the ship of `session` (a state of the ship while they run, not a cycle).
    fn running_actions(&self, session: SessionId) -> impl Iterator<Item = &crate::modules::Action> + '_ {
        self.pilots
            .get(&session)
            .into_iter()
            .flat_map(|pilot| pilot.modules.running.iter())
            .filter_map(|run| run.effect.action.as_ref())
    }

    pub(super) fn warp_target_point(
        &self,
        session: SessionId,
        pilot: &Pilot,
        target_id: i64,
        range: f64,
    ) -> Option<(Vec3, f64)> {
        let ship_radius = pilot.ship.spec.radius.max(0.0);
        let entity_stop_distance =
            |radius: f64| 1_000.0f64.max(radius.max(0.0)).max(range.max(0.0)) + ship_radius * 2.0;

        if let Some(body) = self.system.body(target_id) {
            let ship = &pilot.ship;
            return Some(match warp::warp_in_point(body) {
                Some(point) => (point, range.max(0.0)),
                None if body.kind == BodyKind::Stargate => {
                    (gate::warp_exit_point(body, ship.position, ship.direction, range), 0.0)
                }
                None => (body.position, warp::stop_distance(body, ship.spec.radius, range)),
            });
        }

        // a dungeon room's acceleration gate is a deployable ball of the scene: a warp to it ends at the range from its centre (the gate's radius is its
        // reach for a transit, not a stop: a stop a radius away would leave the pilot outside the complex's presence)
        if let Some(deployable) = self.deployables.get(&target_id) {
            return match &deployable.role {
                crate::deployable::Role::AccelerationGate => {
                    Some((deployable.position, range.max(0.0) + ship_radius))
                }
                // These scene records have no client ball to target.
                crate::deployable::Role::DeadspacePocket | crate::deployable::Role::JumpBridge { .. } => None,
                // The other deployables are visible balls. EveJS resolves any live entity id and uses its
                // ordinary entity stop distance for these, including an unanchored control tower.
                _ => Some((deployable.position, entity_stop_distance(deployable.spec.radius))),
            };
        }

        if let Some(wreck) = self.wrecks.get(&target_id) {
            return Some((wreck.position, entity_stop_distance(wreck.radius)));
        }

        if let Some(asteroid) = self.asteroids.get(&target_id) {
            return self
                .asteroid_visible_to(session, asteroid)
                .then(|| (asteroid.position, entity_stop_distance(asteroid.radius)));
        }

        self.pilots
            .values()
            .find(|target| target.ship.spec.ship_id == target_id)
            .map(|target| (target.ship.position, entity_stop_distance(target.ship.spec.radius)))
    }

    pub(super) fn current_warp_destination(&self, session: SessionId) -> Vec<Out> {
        let command = Command::CurrentWarpDestination.code();
        if let Some(pilot) = self.pilots.get(&session)
            && matches!(pilot.ship.course, Course::Warp { .. })
        {
            // Followers use the requested landing, before the leader's own warp changes it.
            vec![Out::Position {
                session,
                command,
                position: pilot.warp_formation_anchor,
                direction: None,
                radius: None,
            }]
        } else {
            vec![Out::Refused { session, command, reason: "TARGET_NOT_FOUND" }]
        }
    }

    pub(super) fn resolve_warp_target(&self, session: SessionId, target_id: i64, range: f64) -> Vec<Out> {
        let command = Command::ResolveWarpTarget { target_id, range }.code();
        let refused = |reason| vec![Out::Refused { session, command, reason }];
        if !range.is_finite() {
            return refused("BAD_RANGE");
        }
        let Some(pilot) = self.pilots.get(&session) else { return refused("NO_SHIP_IN_SPACE") };
        let Some((raw, stop)) = self.warp_target_point(session, pilot, target_id, range) else {
            return refused("TARGET_NOT_FOUND");
        };
        let toward = motion::unit(Vec3::new(
            raw.x - pilot.ship.position.x,
            raw.y - pilot.ship.position.y,
            raw.z - pilot.ship.position.z,
        ))
        .unwrap_or(pilot.ship.direction);
        let position = Vec3::new(raw.x - toward.x * stop, raw.y - toward.y * stop, raw.z - toward.z * stop);
        let distance = ((position.x - pilot.ship.position.x).powi(2)
            + (position.y - pilot.ship.position.y).powi(2)
            + (position.z - pilot.ship.position.z).powi(2))
        .sqrt();
        if distance < warp::MINIMUM_WARP_DISTANCE {
            return refused("WARP_DISTANCE_TOO_CLOSE");
        }
        vec![Out::Position { session, command, position, direction: None, radius: None }]
    }
}

/// Keep gate arrivals and per-ship warp orders reproducible at a given simulation time.
pub(super) fn seed_of(ship_id: i64, discriminator: i64, now: i64) -> u64 {
    (ship_id as u64).rotate_left(11) ^ (discriminator as u64).rotate_left(37) ^ (now as u64)
}

fn warp_effect(stamp: u32, source: Value, target: Value, effect: &str) -> Value {
    payload::action(
        stamp,
        "OnSpecialFX",
        [
            source,
            Value::None,
            Value::None,
            target,
            Value::None,
            text(effect),
            int(0),
            int(1),
            int(0),
            int(-1),
            Value::None,
            Value::None,
            int(0),
            Value::None,
        ],
    )
}
