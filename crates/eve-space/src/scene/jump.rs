use super::*;
use crate::wire::list;

// appConst.maxWormholeEnterDistance is the range used by the client's approach command.
const WORMHOLE_JUMP_RANGE: f64 = 5_000.0;

impl Scene {
    fn transition_observers(&self, position: Vec3, excluded: SessionId) -> Vec<SessionId> {
        let target = crate::visibility::Presence { position, warping: false };
        self.view_sessions()
            .into_iter()
            .filter(|session| *session != excluded && !crate::npc::is_npc_session(*session))
            .filter(|session| {
                self.presence(*session).is_some_and(|observer| crate::visibility::can_see(observer, target))
            })
            .collect()
    }

    fn stargate_event(
        &mut self,
        gate_id: i64,
        ship_id: i64,
        excluded: SessionId,
        event: &str,
        now: i64,
    ) -> Vec<Out> {
        let Some(position) = self
            .system
            .body(gate_id)
            .filter(|body| body.kind == BodyKind::Stargate)
            .map(|body| body.position)
        else {
            return Vec::new();
        };
        let recipients = self.transition_observers(position, excluded);
        if recipients.is_empty() {
            return Vec::new();
        }
        let stamp = self.next_stamp(now);
        Self::broadcast_update(
            recipients,
            vec![payload::action(stamp, "OnClientControllerEvent", [id(gate_id), id(ship_id), text(event)])],
        )
    }

    fn wormhole_arrival_effect(&mut self, end_id: i64, excluded: SessionId, now: i64) -> Vec<Out> {
        let Some(position) =
            self.system.body(end_id).filter(|body| body.kind == BodyKind::Wormhole).map(|body| body.position)
        else {
            return Vec::new();
        };
        let recipients = self.transition_observers(position, excluded);
        if recipients.is_empty() {
            return Vec::new();
        }
        let stamp = self.next_stamp(now);
        let effect = payload::action(
            stamp,
            "OnSpecialFX",
            [
                id(end_id),
                Value::None,
                Value::None,
                Value::None,
                Value::None,
                text("effects.WormholeActivity"),
                int(0),
                int(1),
                int(0),
                int(-1),
                Value::None,
                Value::None,
                int(0),
                Value::None,
            ],
        );
        Self::broadcast_update(recipients, vec![effect])
    }

    /// Applies a completed MJD translation along the heading at spool end; a space bump may change the result.
    pub(crate) fn perform_micro_jump(
        &mut self,
        session: SessionId,
        distance_meters: f64,
        now: i64,
    ) -> Vec<Out> {
        if !distance_meters.is_finite() || distance_meters <= 0.0 {
            return Vec::new();
        }
        self.settle_pilot_after(session, now, 0);
        {
            let Some(pilot) = self.pilots.get_mut(&session) else { return Vec::new() };
            let ship = &mut pilot.ship;
            // A stopped ship restored without a facing still completes the paid cycle.
            let direction = motion::unit(ship.direction)
                .or_else(|| motion::unit(ship.velocity))
                .unwrap_or(Vec3::new(1.0, 0.0, 0.0));
            ship.direction = direction;
            ship.position = Vec3::new(
                ship.position.x + direction.x * distance_meters,
                ship.position.y + direction.y * distance_meters,
                ship.position.z + direction.z * distance_meters,
            );
        }
        self.resolve_collisions(now, Some(session), None);
        let stamp = self.next_stamp(now);
        let mut out = self.tell_micro_jump(session, stamp);
        out.extend(self.update_state(session, now));
        out
    }

    fn tell_micro_jump(&self, session: SessionId, stamp: u32) -> Vec<Out> {
        let ship = &self.pilots[&session].ship;
        let p = ship.position;
        let jump = payload::action(
            stamp,
            "OnSpecialFX",
            [
                id(ship.spec.ship_id),
                Value::None,
                Value::None,
                Value::None,
                Value::None,
                text("effects.MicroJumpDriveJump"),
                int(0),
                int(1),
                int(0),
                int(-1),
                Value::None,
                Value::None,
                int(0),
                Value::None,
            ],
        );
        let position = payload::action(
            stamp,
            "SetBallPosition",
            [id(ship.spec.ship_id), real(p.x), real(p.y), real(p.z)],
        );
        self.tell_all(session, vec![jump, position])
    }

    fn mobile_jump_allowed(&self, session: SessionId, unit: i64, now: i64) -> bool {
        self.pilots.get(&session).is_some_and(|p| {
            p.bound
                && p.ship.spec.mass <= 1_000_000_000.0
                && p.flight.is_none()
                && p.jump.is_none()
                && p.docking.is_none()
                && p.immobile_until <= now
                && p.no_jump_until <= now
                && !p.micro_jump_scrambled(now)
                && !p.modules.blocks_jump(p.ship.spec.ship_id)
                && !p.modules.is_mjd_spooling()
                && p.effective_cloak() != crate::visibility::CloakState::Cloaked
        }) && self.deployables.get(&unit).is_some_and(|d| {
            d.spec.group_id == 1276
                && matches!(d.role, crate::deployable::Role::MobileUtility { active: true, .. })
        })
    }

    pub(crate) fn start_mobile_jump(&mut self, session: SessionId, unit: i64, now: i64) -> Vec<Out> {
        if !self.mobile_jump_allowed(session, unit, now)
            || self.pilots[&session].mobile_jump.is_some()
            || self.distance_to_site_container(session, unit, now).is_none_or(|gap| gap > 5000.0)
        {
            return vec![Out::Refused { session, command: 37, reason: "INVALID_JUMP_UNIT" }];
        }
        self.pilots.get_mut(&session).unwrap().mobile_jump = Some((unit, now + 12 * TICKS_PER_SECOND));
        let mut out = vec![Out::Accepted { session, command: 37, at: now }];
        out.extend(self.set_slim_field(
            unit,
            "component_microJumpDriver".into(),
            crate::link::SlimValue::Int(now),
            now,
        ));
        out
    }

    pub(super) fn finish_mobile_jumps(&mut self, now: i64) -> Vec<Out> {
        let pending: Vec<_> = self
            .pilots
            .iter()
            .filter_map(|(&session, p)| p.mobile_jump.map(|(unit, at)| (session, unit, at)))
            .collect();
        let mut out = Vec::new();
        for (session, unit, at) in pending {
            let allowed = self.mobile_jump_allowed(session, unit, now);
            if allowed && at > now {
                continue;
            }
            self.pilots.get_mut(&session).unwrap().mobile_jump = None;
            if allowed {
                out.extend(self.perform_micro_jump(session, 100_000.0, now));
            }
        }
        out
    }

    pub(crate) fn perform_jump_field(
        &mut self,
        session: SessionId,
        metres: f64,
        mut field: crate::modules::JumpField,
        now: i64,
    ) -> Vec<Out> {
        self.settle_all(now);
        let Some(source) = self.pilots.get(&session) else { return Vec::new() };
        let Some(heading) = motion::unit(source.ship.direction) else { return Vec::new() };
        let origin = source.ship.position;
        let mut moved = vec![session];
        for (other, _) in self.ships_in_area(
            [origin.x, origin.y, origin.z],
            field.radius,
            Some(source.ship.spec.ship_id),
            now,
        ) {
            let pilot = &self.pilots[&other];
            if crate::npc::is_npc_session(other)
                || pilot.ship.spec.character_id <= 0
                || pilot.modules.blocks_jump(pilot.ship.spec.ship_id)
                || pilot.micro_jump_scrambled(now)
                || pilot.jump.is_some()
                || pilot.flight.is_some()
                || pilot.protected_until > now
                || pilot.effective_cloak() == crate::visibility::CloakState::Cloaked
            {
                continue;
            }
            let Some(&capital) = self
                .field_capital_size_by_type
                .as_ref()
                .and_then(|types| types.get(&pilot.ship.spec.type_id))
            else {
                continue;
            };
            let budget = if capital { &mut field.capitals } else { &mut field.ships };
            if *budget > 0 {
                *budget -= 1;
                moved.push(other);
            }
        }

        // Move the entire formation before publishing any destination snapshot.
        let stamp = self.next_stamp(now);
        let mut out = Vec::new();
        let until = now.saturating_add(field.scram_ms.saturating_mul(TICKS_PER_SECOND / 1000));
        for &other in &moved {
            let pilot = self.pilots.get_mut(&other).expect("selected pilot");
            let p = &mut pilot.ship.position;
            p.x += heading.x * metres;
            p.y += heading.y * metres;
            p.z += heading.z * metres;
            pilot.post_jump_scramble_until = pilot.post_jump_scramble_until.max(until);
            out.extend(self.tell_micro_jump(other, stamp));
        }
        for other in moved {
            out.extend(self.update_state(other, now));
        }
        out
    }

    /// `CmdStargateJump`: the ship stops where it is and the jump-out effect begins. The ship leaves for the other system a few seconds on
    /// (the later of four seconds from now and three from the effect's stamp, the reference's rule), which [`Scene::due_jumps`] finds.
    pub(super) fn jump(
        &mut self,
        session: SessionId,
        gate_id: i64,
        destination_gate: i64,
        now: i64,
    ) -> Vec<Out> {
        let code = Command::Jump { gate_id, destination_gate }.code();
        let refused = |reason: &'static str| vec![Out::Refused { session, command: code, reason }];
        let system = Arc::clone(&self.system);
        let Some(pilot) = self.pilots.get(&session) else { return refused("NO_SHIP_IN_SPACE") };
        if let Some(reason) = bridge::jump_block(pilot, now) {
            return refused(reason);
        }
        // a stargate, or a wormhole end: the far end is the destination (a wormhole's far end is not a gate of the system it leads to)
        let Some((gate, destination_system, leads_to, far_end, destination_class)) =
            system.body(gate_id).and_then(|b| match (b.kind, &b.detail) {
                (BodyKind::Stargate, Detail::Stargate { destination_system, destination_gate, .. }) => {
                    Some((b, *destination_system, *destination_gate, None, None))
                }
                (
                    BodyKind::Wormhole,
                    Detail::Wormhole {
                        destination_system,
                        destination_end,
                        destination_class,
                        destination_position,
                        destination_radius,
                        ..
                    },
                ) => Some((
                    b,
                    *destination_system,
                    *destination_end,
                    Some((*destination_position, *destination_radius)),
                    Some(*destination_class),
                )),
                _ => None,
            })
        else {
            return refused("STARGATE_NOT_FOUND");
        };
        if destination_gate != 0 && destination_gate != leads_to {
            return refused("STARGATE_DESTINATION_MISMATCH");
        }
        let (range, ship_radius) = if destination_class.is_some() {
            if pilot.flight.as_ref().is_some_and(|flight| !flight.is_coasting()) {
                return refused("IN_WARP");
            }
            (WORMHOLE_JUMP_RANGE, 0.0)
        } else {
            (gate::JUMP_RANGE, pilot.ship.spec.radius)
        };
        if gate::surface_distance(gate, pilot.ship.position, ship_radius) > range {
            return refused("TOO_FAR_FROM_STARGATE");
        }

        let stamp = self.next_stamp(now);
        let boundary = if stamp > stamp_at(now) {
            (i64::from(stamp) + UNIX_EPOCH_SECONDS) * TICKS_PER_SECOND
        } else {
            now
        };
        let leaves_at = (now + JUMP_DELAY).max(boundary + JUMP_EFFECT_DELAY);
        let mut out = self.clear_tether_policy(session, now);
        let pilot = self.pilots.get_mut(&session).expect("checked above");
        pilot.flight = None;
        let ship = &mut pilot.ship;
        if !matches!(ship.course, Course::Stop) || ship.speed_fraction > 0.0 || speed_of(ship.velocity) > 0.5
        {
            ship.course = Course::Stop;
            ship.speed_fraction = 0.0;
            ship.velocity = Vec3::ZERO;
        }
        pilot.jump = Some(PendingJump {
            command: code,
            gate_id,
            destination_system,
            destination_gate: leads_to,
            field_id: None,
            far_end,
            leaves_at,
        });
        let ship_id = id(ship.spec.ship_id);
        let destination = int(i64::from(destination_system));
        // spaceMgr reads the class from otherTypeID; JumpTransitionWormhole reads graphicInfo[0].
        let (effect, other_type, graphic_info) = match destination_class {
            Some(class) => ("effects.JumpOutWormhole", int(i64::from(class)), list([destination])),
            None => ("effects.JumpOut", Value::None, tuple([destination, Value::None])),
        };
        let actions = [
            payload::action(
                stamp,
                "OnSpecialFX",
                [
                    ship_id.clone(),
                    Value::None,
                    Value::None,
                    id(gate_id),
                    other_type,
                    text(effect),
                    int(0),
                    int(1),
                    int(0),
                    int(-1),
                    Value::None,
                    Value::None,
                    int(0),
                    graphic_info,
                ],
            ),
            payload::action(stamp, "Stop", [ship_id]),
        ];
        out.extend(self.tell_all(session, actions.into()));
        out.push(Out::Jumping { session, command: code, destination_system, destination_gate: leads_to });
        out
    }

    /// `CmdJumpThroughStructureStargate`: an Ansiblex jump uses the same jump-out
    /// animation, deferred scene transfer and arrival pipeline as a stargate. The Host
    /// owns access, fuel, fees and the bridge's persistent configuration; the scene
    /// checks live ship state, the local bridge body, range and warp bubbles.
    pub(super) fn structure_jump(
        &mut self,
        session: SessionId,
        structure_id: i64,
        destination_system: i32,
        destination_structure_id: i64,
        now: i64,
    ) -> Vec<Out> {
        let code =
            Command::StructureJump { structure_id, destination_system, destination_structure_id }.code();
        let refused = |reason: &'static str| vec![Out::Refused { session, command: code, reason }];
        let system = Arc::clone(&self.system);
        let Some(pilot) = self.pilots.get(&session) else { return refused("NO_SHIP_IN_SPACE") };
        if let Some(reason) = bridge::jump_block(pilot, now) {
            return refused(reason);
        }
        if destination_system <= 0 || destination_system == system.id {
            return refused("WRONG_SOLAR_SYSTEM");
        }
        let Some(bridge) =
            system.body(structure_id).filter(|body| body.kind == crate::world::BodyKind::Structure)
        else {
            return refused("STRUCTURE_NOT_FOUND");
        };
        if crate::gate::surface_distance(bridge, pilot.ship.position, pilot.ship.spec.radius)
            > crate::gate::JUMP_RANGE
        {
            return refused("TOO_FAR_FROM_STRUCTURE");
        }
        if self.warp_disrupted_at(pilot.ship.position, now) {
            return refused("WARP_DISRUPTED_BY_BUBBLE");
        }

        let stamp = self.next_stamp(now);
        let boundary = if stamp > stamp_at(now) {
            (i64::from(stamp) + UNIX_EPOCH_SECONDS) * TICKS_PER_SECOND
        } else {
            now
        };
        let leaves_at = (now + JUMP_DELAY).max(boundary + JUMP_EFFECT_DELAY);
        let mut out = self.clear_tether_policy(session, now);
        let pilot = self.pilots.get_mut(&session).expect("checked above");
        pilot.flight = None;
        let ship = &mut pilot.ship;
        if !matches!(ship.course, Course::Stop) || ship.speed_fraction > 0.0 || speed_of(ship.velocity) > 0.5
        {
            ship.course = Course::Stop;
            ship.speed_fraction = 0.0;
            ship.velocity = Vec3::ZERO;
        }
        pilot.jump = Some(PendingJump {
            command: code,
            gate_id: structure_id,
            destination_system,
            destination_gate: destination_structure_id,
            field_id: None,
            far_end: None,
            leaves_at,
        });
        let ship_id = id(ship.spec.ship_id);
        let actions = [
            payload::action(
                stamp,
                "OnSpecialFX",
                [
                    ship_id.clone(),
                    Value::None,
                    Value::None,
                    id(structure_id),
                    Value::None,
                    text("effects.JumpOut"),
                    int(0),
                    int(1),
                    int(0),
                    int(-1),
                    Value::None,
                    Value::None,
                    int(0),
                    tuple([int(i64::from(destination_system)), Value::None]),
                ],
            ),
            payload::action(stamp, "Stop", [ship_id]),
        ];
        out.extend(self.tell_all(session, actions.into()));
        out.push(Out::Jumping {
            session,
            command: code,
            destination_system,
            destination_gate: destination_structure_id,
        });
        out
    }

    /// `CmdJumpToFleetModuleBeacon` and `CmdJumpToFleetDeployableBeacon` (command 26): the ship's jump drive spools for `spool_ms`, and the ship then leaves
    /// for `destination_system` to appear at the cynosural field `field_id` lit there. The stop and the jump-out effect are the stargate jump's; the checks are
    /// its checks, without the gate. The host has checked the field, the fleet, the range, the fuel and the drive's cooldown. The activation takes
    pub(super) fn cyno_jump(
        &mut self,
        session: SessionId,
        field_id: i64,
        destination_system: i32,
        spool_ms: f64,
        capacitor_fraction: f64,
        now: i64,
    ) -> Vec<Out> {
        let code =
            Command::CynoJump { field_id, destination_system, spool_ms, capacitor: capacitor_fraction }
                .code();
        let refused = |reason: &'static str| vec![Out::Refused { session, command: code, reason }];
        let Some(pilot) = self.pilots.get(&session) else { return refused("NO_SHIP_IN_SPACE") };
        if let Some(reason) = bridge::jump_block(pilot, now) {
            return refused(reason);
        }
        if destination_system == self.system.id {
            return refused("WRONG_SOLAR_SYSTEM");
        }
        if self.warp_disrupted_at(pilot.ship.position, now) {
            return refused("WARP_DISRUPTED_BY_BUBBLE");
        }
        let Some(capacitor) = pilot.modules.capacitor.as_ref() else { return refused("NO_CAPACITOR") };
        let need = capacitor_fraction * capacitor.capacity();
        let got = capacitor.charge_at(now);
        if got < need {
            return vec![Out::JumpCapacitorRefused { session, command: code, need, got }];
        }
        let mut out = self.clear_tether_policy(session, now);
        let stamp = self.next_stamp(now);
        let pilot = self.pilots.get_mut(&session).expect("checked above");
        pilot.flight = None;
        pilot.warp_target = None;
        let (before, after) = match pilot.modules.capacitor.as_mut() {
            Some(capacitor) => capacitor.draw(now, need),
            None => (0.0, 0.0),
        };
        let (owner, ship_no) = (pilot.ship.spec.character_id, pilot.ship.spec.ship_id);
        let ship = &mut pilot.ship;
        if !matches!(ship.course, Course::Stop) || ship.speed_fraction > 0.0 || speed_of(ship.velocity) > 0.5
        {
            ship.course = Course::Stop;
            ship.speed_fraction = 0.0;
            ship.velocity = Vec3::ZERO;
        }
        let leaves_at = now + (spool_ms * TICKS_PER_SECOND as f64 / 1000.0).round() as i64;
        pilot.jump = Some(PendingJump {
            command: code,
            gate_id: 0,
            destination_system,
            destination_gate: 0,
            field_id: Some(field_id),
            far_end: None,
            leaves_at,
        });
        let ship_id = id(ship.spec.ship_id);
        let actions = [
            payload::action(
                stamp,
                "OnSpecialFX",
                [
                    ship_id.clone(),
                    Value::None,
                    Value::None,
                    id(field_id),
                    Value::None,
                    text("effects.JumpDriveOut"),
                    int(0),
                    int(1),
                    int(0),
                    int(-1),
                    Value::None,
                    Value::None,
                    int(0),
                    tuple([int(i64::from(destination_system)), Value::None]),
                ],
            ),
            payload::action(stamp, "Stop", [ship_id]),
        ];
        out.push(Self::charge_told(session, owner, ship_no, now, after, before));
        out.extend(self.tell_all(session, actions.into()));
        out.push(Out::Jumping { session, command: code, destination_system, destination_gate: 0 });
        out
    }

    /// The ships whose jump is due at `now`, and what the ones who watched them go are told. Each ship has left this scene; the caller puts it in
    /// the scene of the system it is going to ([`Scene::arrive`]), or back ([`Scene::restore`]) when that cannot be done.
    pub fn due_jumps(&mut self, now: i64) -> (Vec<Traveller>, Vec<Out>) {
        let due: Vec<SessionId> = self
            .pilots
            .iter()
            .filter(|(_, pilot)| pilot.jump.as_ref().is_some_and(|jump| now >= jump.leaves_at))
            .map(|(session, _)| *session)
            .collect();
        let mut travellers = Vec::new();
        let mut told = Vec::new();
        for session in due {
            self.settle_pilot(session, now);
            // the jump stops what the ship runs before it leaves (EVE.js stops every active module at a stargate jump)
            told.extend(self.end_projections(session, now));
            told.extend(self.stop_all_modules(session, now));
            told.extend(self.clear_tether_policy(session, now));
            let Some(mut pilot) = self.pilots.remove(&session) else { continue };
            let Some(jump) = pilot.jump.take() else { continue };
            if jump.far_end.is_none() && jump.field_id.is_none() {
                told.extend(self.stargate_event(
                    jump.gate_id,
                    pilot.ship.spec.ship_id,
                    session,
                    "Departure",
                    now,
                ));
            }
            self.tournament_departed(pilot.ship.spec.character_id, pilot.ship.spec.ship_id, now);
            told.extend(pilot.clear_overheat(session, now));
            let held = std::mem::take(&mut pilot.targeting);
            told.extend(self.drop_targeting(pilot.ship.spec.ship_id, &held, None, now));
            told.extend(self.announce_departure(session, pilot.ship.spec.ship_id, now));
            travellers.push(Traveller {
                session,
                command: jump.command,
                from_system: self.system.id,
                from_gate: jump.gate_id,
                to_system: jump.destination_system,
                to_gate: jump.destination_gate,
                to_field: jump.field_id,
                to_far_end: jump.far_end,
                pilot,
            });
        }
        (travellers, told)
    }

    pub(crate) fn jump_field_position(&self, field_id: i64, now: i64) -> Option<Vec3> {
        self.deployables
            .get(&field_id)
            .filter(|field| {
                matches!(
                    field.role,
                    crate::deployable::Role::CynoField | crate::deployable::Role::CynoBeacon { active: true }
                ) && field.ends_at > now
            })
            .map(|field| field.position)
    }

    /// A ship that has jumped appears in front of the gate it came out of, at rest, and is bound like any ship that arrives (the client binds
    /// the ballpark of the new system when its session has changed). Gives the ship back when this system has no such gate.
    pub fn arrive(&mut self, traveller: Traveller, now: i64) -> Result<Vec<Out>, Box<Traveller>> {
        let system = Arc::clone(&self.system);
        let jump_cloaked_arrival = traveller.to_field.is_none();
        // a ship that jumped to a field appears by the field while it is lit here; one that came through a gate, by that gate
        let (position, direction) = if let Some(field_id) = traveller.to_field {
            let Some(position) = self.jump_field_position(field_id, now) else {
                return Err(Box::new(traveller));
            };
            let mut random = PythonRandom::new(seed_of(traveller.pilot.ship.spec.ship_id, field_id, now));
            cyno_arrival(position, &mut random)
        } else if let Some((far_position, far_radius)) = traveller.to_far_end {
            let mut random =
                PythonRandom::new(seed_of(traveller.pilot.ship.spec.ship_id, traveller.to_gate, now));
            // the far end lies outside the bodies of this system as its own placement put it (wormholes::clear_of_bodies)
            let far_position = wormholes::clear_of_bodies(&system.bodies, far_position, far_radius);
            wormholes::wormhole_arrival(
                far_position,
                far_radius,
                traveller.pilot.ship.spec.radius,
                &mut random,
            )
        } else {
            let Some(gate) = system
                .body(traveller.to_gate)
                .filter(|body| matches!(body.kind, BodyKind::Stargate | BodyKind::Structure))
            else {
                return Err(Box::new(traveller));
            };
            let mut random = PythonRandom::new(seed_of(traveller.pilot.ship.spec.ship_id, gate.id, now));
            gate::arrival(gate, traveller.pilot.ship.spec.radius, &mut random)
        };
        if self.pilots.contains_key(&traveller.session) {
            return Err(Box::new(traveller));
        }
        let mut out = self.wake_dormant(now);
        let destination_end = traveller.to_gate;
        let wormhole = traveller.to_far_end.is_some();
        let gate = traveller.to_field.is_none() && !wormhole;
        let Traveller { session, mut pilot, .. } = traveller;
        let ship_id = pilot.ship.spec.ship_id;
        pilot.ship.position = position;
        pilot.ship.direction = direction;
        pilot.ship.velocity = Vec3::ZERO;
        pilot.ship.speed_fraction = 0.0;
        pilot.ship.course = Course::Stop;
        pilot.settled_at = now;
        pilot.docking = None;
        pilot.flight = None;
        pilot.jump = None;
        pilot.tether = Default::default();
        pilot.jumped_in = true;
        pilot.jump_cloak_until = jump_cloaked_arrival.then_some(now.saturating_add(STARGATE_JUMP_CLOAK));
        pilot.jump_cloaked = jump_cloaked_arrival;
        pilot.cloak_ended = false;
        // the client binds the ballpark of this system afresh, and is then sent what is in view
        pilot.bound = false;
        pilot.sees.clear();
        pilot.entered = self.next_entry();
        self.pilots.insert(session, pilot);
        // A jump-cloaked arrival is not delivered to destination observers yet. The owner
        // binds from SetState; other pilots first get the ship after the cloak ends.
        if !jump_cloaked_arrival {
            out.extend(self.announce_arrival(session, now));
        }
        if wormhole {
            out.extend(self.wormhole_arrival_effect(destination_end, session, now));
        } else if gate {
            out.extend(self.stargate_event(destination_end, ship_id, session, "Arrival", now));
        }
        Ok(out)
    }

    /// Ends gate cloak: the owner clears the ball's native cloak bit; reconciliation then
    /// introduces the ship to observers that can now see it. The Host owns the matching
    /// `OnJumpCloakCancelled` / `OnInvulnCancelled` notifications and protection state.
    pub(crate) fn cancel_stargate_jump_cloak(&mut self, session: SessionId, now: i64) -> Vec<Out> {
        let Some(ship_id) =
            self.pilots.get(&session).filter(|pilot| pilot.jump_cloaked).map(|pilot| pilot.ship.spec.ship_id)
        else {
            return Vec::new();
        };
        if let Some(pilot) = self.pilots.get_mut(&session) {
            pilot.jump_cloaked = false;
            pilot.jump_cloak_until = None;
            pilot.cloak_ended = true;
        }
        let stamp = self.next_stamp(now);
        self.tell_all(session, vec![payload::uncloak_ball(stamp, ship_id), payload::uncloak(stamp, ship_id)])
    }

    /// Ends gate cloak when the injected simulation clock reaches its deadline.
    pub(crate) fn expire_stargate_jump_cloaks(&mut self, now: i64) -> Vec<Out> {
        let expired: Vec<_> = self
            .pilots
            .iter()
            .filter_map(|(session, pilot)| {
                (pilot.jump_cloaked && pilot.jump_cloak_until.is_some_and(|deadline| now >= deadline))
                    .then_some((*session, pilot.ship.spec.ship_id))
            })
            .collect();
        expired.into_iter().flat_map(|(session, _)| self.cancel_stargate_jump_cloak(session, now)).collect()
    }
}

/// How far from a cynosural field a ship that jumped to it appears (the static data's cynosural field spawn radius, attribute 2455 of the generator).
/// SDE attribute 2455, cynosuralFieldSpawnRadius, on all V24.01 cyno generators.
pub(crate) const CYNO_SPAWN_RADIUS: f64 = 5_000.0;

/// Where a ship that jumped to a field appears and its orientation: uniformly within the SDE spawn-radius sphere, facing along the outward spawn vector.
/// The reference uses the same uniform-volume distribution and orientation.
fn cyno_arrival(field: Vec3, random: &mut PythonRandom) -> (Vec3, Vec3) {
    let mut draw = || random.random().clamp(0.0, 1.0);
    let z = 2.0 * draw() - 1.0;
    let azimuth = std::f64::consts::TAU * draw();
    let planar = (1.0 - z * z).max(0.0).sqrt();
    let direction = Vec3::new(planar * azimuth.cos(), planar * azimuth.sin(), z);
    let distance = CYNO_SPAWN_RADIUS * draw().cbrt();
    let position = Vec3::new(
        field.x + direction.x * distance,
        field.y + direction.y * distance,
        field.z + direction.z * distance,
    );
    (position, direction)
}
