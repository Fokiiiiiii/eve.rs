use super::*;
use crate::missile_entity::AUTO_TARGET_ID;
use crate::wire::{filetime, id, int, real, tuple};

fn crystal_damage_at_precision(damage: f64) -> f64 {
    let scaled = damage * 1_000_000_000_000.0;
    if scaled.is_finite() { scaled.round() / 1_000_000_000_000.0 } else { damage }
}

impl Scene {
    pub(crate) fn dogma_notify(session: SessionId, name: &'static str, args: Vec<Value>) -> Out {
        Out::Notify { session, name, id_type: "clientID", args: args.into() }
    }

    /// The capacitor's charge, told: `(the ship's charge now, and a tenth of a second before)`.
    pub(crate) fn charge_told(
        session: SessionId,
        owner: i64,
        ship: i64,
        when: i64,
        new: f64,
        old: f64,
    ) -> Out {
        Self::dogma_notify(
            session,
            "OnModuleAttributeChanges",
            vec![Value::List(vec![attribute_change(
                owner,
                ship,
                CAPACITOR_CHARGE,
                when,
                number(new),
                number(old),
            )])],
        )
    }

    /// Effect attribute changes and the current cycle duration, sent to the pilot.
    pub(super) fn changes_told(
        &self,
        session: SessionId,
        owner: i64,
        effect: &Effect,
        changes: &[Change],
        when: i64,
    ) -> Option<Out> {
        let launcher = effect.turret.as_ref().is_some_and(|turret| turret.missile.is_some());
        if changes.is_empty() {
            return None;
        }
        let spec = self
            .pilots
            .get(&session)
            .filter(|_| effect.on.is_some() || effect.off.is_some())
            .map(|pilot| &pilot.ship.spec);
        let lines: Vec<Value> = changes
            .iter()
            .map(|c| {
                let effective = spec.map_or(c.value, |spec| movement_change_value(spec, c));
                let value = if c.attribute_id == DURATION || (launcher && c.attribute_id == CYCLE) {
                    real(effective)
                } else {
                    number(effective)
                };
                attribute_change(owner, c.item_id, c.attribute_id, when, value, Value::None)
            })
            .collect();
        Some(Self::dogma_notify(session, "OnModuleAttributeChanges", vec![Value::List(lines)]))
    }

    /// `OnGodmaShipEffect`: an effect went on (`start` and `active`) or came to an end, or began another cycle.
    pub(super) fn effect_told(
        session: SessionId,
        owner: i64,
        ship: i64,
        run: &Running,
        when: i64,
        started: i64,
        ending: Option<Ending>,
    ) -> Out {
        let on = ending.is_none();
        let effect = &run.effect;
        let cloak = matches!(effect.action, Some(Action::Cloak { .. }));
        let environment = tuple([
            id(effect.module_id),
            id(owner),
            id(ship),
            if effect.target_id > 0 { id(effect.target_id) } else { Value::None },
            effect.turret.as_ref().and_then(|t| t.charge).map_or(Value::None, |c| charge_key(ship, &c)),
            tuple([]),
            int(i64::from(effect.effect_id)),
            Value::None,
        ]);
        let module = || tuple([int(4), int(i64::from(effect.module_type))]);
        let (repeat, error) = match ending {
            None if !cloak => (int(i64::from(effect.repeat)), Value::None),
            Some(Ending::NoRounds) => (Value::Bool(true), no_charges(effect.module_type)),
            Some(Ending::MiningHoldFull) => (
                int(0),
                tuple([word("MiningDronesDeactivatedCargoHoldNowFull"), dict([("modulename", module())])]),
            ),
            Some(Ending::AsteroidEmpty) => (
                int(0),
                tuple([
                    word("MiningDronesDeactivatedAsteroidEmpty"),
                    dict([("asteroidname", word("")), ("modulename", module())]),
                ]),
            ),
            _ => (Value::Bool(false), Value::None),
        };
        Self::ship_effect_told(
            session,
            effect.module_id,
            effect.effect_id,
            when,
            on,
            on,
            environment,
            started,
            if cloak { int(-1) } else { real(effect.duration_ms) },
            repeat,
            error,
        )
    }

    #[allow(clippy::too_many_arguments)] // The arguments are the fields of the Godma notification.
    pub(crate) fn ship_effect_told(
        session: SessionId,
        module_id: i64,
        effect_id: i32,
        when: i64,
        start: bool,
        active: bool,
        environment: Value,
        started: i64,
        duration: Value,
        repeat: Value,
        error: Value,
    ) -> Out {
        Self::dogma_notify(
            session,
            "OnGodmaShipEffect",
            vec![
                id(module_id),
                int(i64::from(effect_id)),
                filetime(when),
                int(i64::from(start)),
                int(i64::from(active)),
                environment,
                filetime(started),
                duration,
                repeat,
                error,
            ],
        )
    }

    /// The action the client plays on the ship for the effect: `OnSpecialFX(ship, module, module type, target, charge, effect, offensive, start, active, duration, …)`.
    /// The action the client plays on the ship for the effect, on `target_id` (the module's target, or a lance's beacon; 0 for none).
    pub(super) fn fx_action(stamp: u32, ship: &Value, effect: &Effect, on: bool, target_id: i64) -> Value {
        payload::action(
            stamp,
            "OnSpecialFX",
            [
                ship.clone(),
                id(effect.module_id),
                int(i64::from(effect.module_type)),
                if target_id > 0 { id(target_id) } else { Value::None },
                effect
                    .turret
                    .as_ref()
                    .and_then(|t| t.charge)
                    .map_or(Value::None, |c| int(i64::from(c.type_id))),
                crate::wire::text(effect.fx.clone()),
                int(i64::from(if on { effect.offensive() } else { effect.turret.is_some() })),
                int(i64::from(on)),
                int(i64::from(on)),
                number(effect.duration_ms),
                // A turret start reports the requested cycle count; its stop reports none.
                if on { effect.fx_repeat().map_or(Value::None, int) } else { Value::None },
                Value::None,
                int(0),
                Value::None,
            ],
        )
    }

    /// The ship's numbers become `numbers`; what the client is told: `SetBallMass` and `SetMaxSpeed` (the ones that changed).
    pub(super) fn renumber(
        &mut self,
        session: SessionId,
        numbers: &Numbers,
        at: i64,
        stamp: u32,
    ) -> Vec<Value> {
        self.rebase_coast_for_mass_change(session, numbers.mass, at);
        let Some(pilot) = self.pilots.get_mut(&session) else { return Vec::new() };
        let local_velocity = if pilot.modules.locks_speed() { 0.0 } else { numbers.max_velocity };
        let stacks = &mut pilot.ship.spec.attribute_stacks;
        stacks.retain(|row| {
            !matches!(row.attribute_id, crate::ewar::MAX_VELOCITY | crate::ewar::SIGNATURE_RADIUS)
        });
        stacks.extend(numbers.attribute_stacks.iter().cloned());
        // what other ships' modules do to this ship is worked on the numbers its own effects give it
        let held = pilot.incoming.base.map(|mut base| {
            base.max_velocity = local_velocity;
            base.signature_radius = numbers.signature_radius;
            pilot.incoming.base = Some(base);
            pilot.incoming.worked(&base, stacks)
        });
        let wanted_velocity = held.map_or(local_velocity, |worked| worked.max_velocity);
        let wanted_signature = held.map_or(numbers.signature_radius, |worked| worked.signature_radius);
        let spec = &mut pilot.ship.spec;
        let signature_changed = wanted_signature != spec.signature_radius;
        let mut actions = Vec::new();
        if numbers.mass != spec.mass {
            spec.mass = numbers.mass;
            actions.push(payload::action(stamp, "SetBallMass", [id(spec.ship_id), real(numbers.mass)]));
        }
        spec.signature_radius = wanted_signature;
        if wanted_velocity != spec.max_velocity {
            spec.max_velocity = wanted_velocity;
            Self::speed_limit_actions(&mut pilot.ship, stamp, &mut actions);
        }
        if signature_changed {
            self.rebase_pending_target_locks(session, false, true, at);
        }
        actions
    }

    fn bank_members(&self, session: SessionId, module_id: i64) -> Vec<(i64, i32)> {
        let bank = self.weapon_bank(session, module_id);
        if bank == 0 {
            return Vec::new();
        }
        self.pilots[&session]
            .ship
            .spec
            .modules
            .iter()
            .filter(|module| module.bank_master_id == bank)
            .map(|module| (module.item_id, module.flag))
            .collect()
    }

    /// A bank has one command reply, but each member has its own effects and ammunition.
    pub fn activate(&mut self, session: SessionId, effect: Effect, now: i64) -> Vec<Out> {
        let members = self.bank_members(session, effect.module_id);
        if members.is_empty() {
            return self.activate_one(session, effect, now, 1);
        }
        let mut out = self.activate_one(session, effect.clone(), now, members.len());
        if !out.iter().any(|o| matches!(o, Out::Accepted { command: 17, .. })) {
            return out;
        }
        for (module_id, flag) in members {
            if module_id == effect.module_id {
                continue;
            }
            let mut member = effect.clone();
            member.module_id = module_id;
            if let Some(charge) = member.turret.as_mut().and_then(|turret| turret.charge.as_mut()) {
                charge.flag = flag;
            }
            let events = self.activate_one(session, member, now, 1);
            out.extend(events.into_iter().filter(|event| {
                !matches!(
                    event,
                    Out::Accepted { command: 17, .. }
                        | Out::Refused { command: 17, .. }
                        | Out::TargetRefused { command: 17, .. }
                        | Out::ActivationRefused { .. }
                )
            }));
        }
        self.flush_volleys(&mut out);
        out
    }

    fn activate_one(&mut self, session: SessionId, effect: Effect, now: i64, bank_size: usize) -> Vec<Out> {
        const CODE: u8 = 17;
        if !self.pilots.contains_key(&session) {
            let Some(structure_id) = self.controlled_structure_id(session) else {
                return vec![Out::Refused { session, command: CODE, reason: "NO_SHIP_IN_SPACE" }];
            };
            if self.structure_body(structure_id).is_none()
                || !self.structure_health.contains_key(&structure_id)
            {
                return vec![Out::Refused { session, command: CODE, reason: "STRUCTURE_NOT_FOUND" }];
            }
            if !self.structure_modules.contains_key(&structure_id) {
                return vec![Out::Refused { session, command: CODE, reason: "STRUCTURE_SPEC_NOT_READY" }];
            }
            return self.with_controlled_structure_modules(now, |scene| scene.activate(session, effect, now));
        }
        if effect.target_id > 0
            && let Some(controller) = self.fighter_ewar_controller(session)
            && self.controlled_structure_id(controller).is_some()
            && !self.locked_by(controller).contains(&effect.target_id)
        {
            return vec![Out::Refused { session, command: CODE, reason: "TARGET_NOT_LOCKED" }];
        }
        if !effect.duration_ms.is_finite() || effect.duration_ms < 1.0 || effect.repeat < 1 {
            return vec![Out::Refused { session, command: CODE, reason: "BAD_EFFECT" }];
        }
        if effect.action.as_ref().is_some_and(Action::not_implemented) {
            return vec![Out::Refused { session, command: CODE, reason: "NOT_IMPLEMENTED" }];
        }
        self.settle_all(now);
        if matches!(effect.action.as_ref(), Some(Action::Cloak { .. }))
            && self.link_effects_active(session, now)
        {
            return vec![Out::Refused { session, command: CODE, reason: "LINK_HOLD" }];
        }
        let pilot = &self.pilots[&session];
        if pilot.modules.running.iter().any(|r| r.effect.module_id == effect.module_id)
            || pilot.modules.pending_starts.iter().any(|start| start.effect.module_id == effect.module_id)
        {
            return vec![Out::Refused { session, command: CODE, reason: "ALREADY_ACTIVE" }];
        }
        // the reactive armor hardeners are one group, of which one runs at a time: a second one is refused (its resonances would not compose)
        if matches!(effect.action, Some(Action::ResistanceShift { .. }))
            && pilot
                .modules
                .running
                .iter()
                .any(|r| matches!(r.effect.action, Some(Action::ResistanceShift { .. })))
        {
            return vec![Out::Refused { session, command: CODE, reason: "MAX_GROUP_ACTIVE" }];
        }
        // SDE attribute 763 limits concurrent or pending activations within a module group.
        if effect.rules.max_group_active > 0 && effect.rules.group_id != 0 {
            let same_group = pilot
                .modules
                .running
                .iter()
                .filter(|r| r.effect.rules.group_id == effect.rules.group_id)
                .count()
                + pilot
                    .modules
                    .pending_starts
                    .iter()
                    .filter(|s| s.effect.rules.group_id == effect.rules.group_id)
                    .count();
            if same_group as i64 >= i64::from(effect.rules.max_group_active) {
                return vec![Out::Refused { session, command: CODE, reason: "MAX_GROUP_ACTIVE" }];
            }
        }
        // a compressor (activationRequiresActiveIndustrialCore 3265) runs only while an industrial core runs on the ship
        if effect.rules.requires_industrial_core
            && !pilot.modules.running.iter().any(|r| r.effect.rules.provides_industrial_core)
        {
            return vec![Out::Refused { session, command: CODE, reason: "ACTIVE_INDUSTRIAL_CORE_REQUIRED" }];
        }
        // SDE attributes 1334 and 2608 bound activation speed using the ship's current velocity.
        // A stopped ship has speed 0.
        let v = pilot.ship.velocity;
        if let Some(reason) = velocity_refusal(&effect.rules, (v.x * v.x + v.y * v.y + v.z * v.z).sqrt()) {
            return vec![Out::Refused { session, command: CODE, reason }];
        }
        // a module that waits after it stopped (its reactivation delay, 669) does not start again before the time has passed
        if let Some(&(_, stopped, until)) = pilot
            .modules
            .reactivation
            .iter()
            .find(|(module_id, _, until)| *module_id == effect.module_id && *until > now)
        {
            return vec![Out::ActivationRefused {
                session,
                detail: crate::link::ActivationRefusal::Reactivating {
                    elapsed_ms: now.saturating_sub(stopped).max(0) / (TICKS_PER_SECOND / 1000),
                    remaining_ms: until.saturating_sub(now) / (TICKS_PER_SECOND / 1000),
                },
            }];
        }
        if let Some(Action::MicroJumpDrive { distance_meters, cooldown_ms, field }) = effect.action.as_ref() {
            if pilot.modules.blocks_jump(pilot.ship.spec.ship_id) {
                return vec![Out::Refused { session, command: CODE, reason: "JUMP_DISRUPTED" }];
            }
            if pilot.micro_jump_scrambled(now) {
                return vec![Out::Refused { session, command: CODE, reason: "MICRO_JUMP_DRIVE_BLOCKED" }];
            }
            if field.is_some() && self.system().security >= 0.45 {
                return vec![Out::Refused { session, command: CODE, reason: "DISALLOWED_IN_HIGH_SEC" }];
            }
            if !distance_meters.is_finite()
                || *distance_meters <= 0.0
                || *cooldown_ms <= 0
                || effect.repeat != 1
            {
                return vec![Out::Refused { session, command: CODE, reason: "BAD_MJD" }];
            }
        }
        // a smartbomb that the safety forbids does not start with another pilot in its range
        if let Some(Action::Smartbomb { range, hurts_pilots: false, .. }) = effect.action.as_ref()
            && !self
                .in_smartbomb_range(session, *range)
                .iter()
                .all(|(other, _)| crate::npc::is_npc_session(*other))
        {
            return vec![Out::Refused { session, command: CODE, reason: "SafetyActivated" }];
        }
        // Pochven's regional jammer blocks cynosural fields.
        if matches!(effect.action.as_ref(), Some(Action::CynoField { .. }))
            && self.system().region_id == POCHVEN_REGION_ID
        {
            return vec![Out::Refused { session, command: CODE, reason: "CYNOSURAL_FIELD_JAMMED" }];
        }
        // Cynosural fields cannot start within 200 km of an anchored Mobile Cynosural Inhibitor; covert fields are exempt.
        if let Some(Action::CynoField { ball, .. }) = effect.action.as_ref()
            && ball.charge_type_id != COVERT_CYNOSURAL_FIELD_TYPE
            && self.inhibited_at(pilot.ship.position)
        {
            return vec![Out::Refused { session, command: CODE, reason: "CYNOSURAL_FIELD_INHIBITED" }];
        }
        // Smartbombs cannot start within max(5 km, range) of a station or stargate; cap range at the largest listed value.
        if let Some(Action::Smartbomb { range, .. }) = effect.action.as_ref()
            && self.station_or_gate_within(
                pilot.ship.position,
                SMARTBOMB_NEAR_METERS.max(range.min(SMARTBOMB_NEAR_SOURCED_MAX_METERS)),
            )
        {
            return vec![Out::Refused { session, command: CODE, reason: "SMARTBOMB_NEAR_STATION" }];
        }
        // a warp scrambler that blocks a microwarpdrive keeps one from being started
        // a module burnt out by its own effect (an emergency hull energizer) does not start again (MODULE_INCAPACITATED)
        if pilot.modules.burnt_out.contains(&effect.module_id) {
            return vec![Out::Refused { session, command: CODE, reason: "MODULE_INCAPACITATED" }];
        }
        // a module that a running one blocks (activationBlocked 1349, from a sensor array on the capital micro jump drives) does not start
        if self.overlay(session, effect.module_id, ACTIVATION_BLOCKED) > 0.0 {
            return vec![Out::Refused { session, command: CODE, reason: "MODULE_BLOCKED" }];
        }
        if effect.effect_id == MICROWARPDRIVE && pilot.incoming.mwd_blocked() {
            return vec![Out::Refused { session, command: CODE, reason: "MICROWARPDRIVE_BLOCKED" }];
        }
        if let Some(Action::Strike { strike }) = effect.action.as_ref()
            && !strike.is_valid()
        {
            return vec![Out::Refused { session, command: CODE, reason: "BAD_STRIKE" }];
        }
        if matches!(effect.action, Some(Action::Mining { .. } | Action::Salvage { .. }))
            && !self.locked_by(session).contains(&effect.target_id)
        {
            return vec![Out::Refused { session, command: CODE, reason: "TARGET_NOT_LOCKED" }];
        }
        if let Some(Action::Tractor { range, .. }) = effect.action.as_ref() {
            if effect.target_id <= 0 {
                return vec![Out::Refused { session, command: CODE, reason: "TARGET_REQUIRED" }];
            }
            // Tractor beams require a locked non-corpse wreck or container in range; other target types return TARGET_NOT_FOUND.
            let Some(wreck) = self
                .wrecks
                .get(&effect.target_id)
                .filter(|wreck| wreck.group_id != crate::wreck::CORPSE_GROUP)
            else {
                return vec![Out::Refused { session, command: CODE, reason: "TARGET_NOT_FOUND" }];
            };
            let target_type = wreck.kind.type_id;
            if !self.locked_by(session).contains(&effect.target_id) {
                return vec![Out::Refused { session, command: CODE, reason: "TARGET_NOT_LOCKED" }];
            }
            let apart = self.surface_distance_to_wreck(session, effect.target_id).unwrap_or(f64::INFINITY);
            if apart > range + crate::tractor::REACH_GRACE_METERS {
                return vec![Out::TargetRefused {
                    session,
                    command: CODE,
                    reason: "TARGET_OUT_OF_RANGE",
                    target_type,
                    desired_range: *range,
                    actual_distance: apart,
                    source_ship: 0,
                }];
            }
        }
        // Scanning requires a locked ship in range; the Host resolves the reveal when the cycle ends.
        if let Some(Action::Scan { reach, .. }) = effect.action.as_ref() {
            if effect.target_id <= 0 {
                return vec![Out::Refused { session, command: CODE, reason: "TARGET_REQUIRED" }];
            }
            if effect.target_id == self.pilots[&session].ship.spec.ship_id {
                return vec![Out::Refused { session, command: CODE, reason: "TARGET_SELF" }];
            }
            let Some(target) = self.session_of(effect.target_id) else {
                return vec![Out::Refused { session, command: CODE, reason: "TARGET_NOT_FOUND" }];
            };
            if !self.locked_by(session).contains(&effect.target_id) {
                return vec![Out::Refused { session, command: CODE, reason: "TARGET_NOT_LOCKED" }];
            }
            let apart = self.apart(session, target).unwrap_or(f64::INFINITY);
            if reach.share(apart).is_none() {
                return vec![Out::TargetRefused {
                    session,
                    command: CODE,
                    reason: "TARGET_OUT_OF_RANGE",
                    target_type: self.pilots[&target].ship.spec.type_id,
                    desired_range: reach.farthest(),
                    actual_distance: apart,
                    source_ship: 0,
                }];
            }
        }
        // Entosis links require a locked structure in activation range.
        if let Some(Action::Entosis { range_meters }) = effect.action.as_ref() {
            if effect.target_id <= 0 {
                return vec![Out::Refused { session, command: CODE, reason: "TARGET_REQUIRED" }];
            }
            let Some(structure) = self
                .system()
                .body(effect.target_id)
                .filter(|body| body.kind == crate::world::BodyKind::Structure)
            else {
                return vec![Out::Refused { session, command: CODE, reason: "TARGET_NOT_FOUND" }];
            };
            if !self.locked_by(session).contains(&effect.target_id) {
                return vec![Out::Refused { session, command: CODE, reason: "TARGET_NOT_LOCKED" }];
            }
            let apart =
                self.surface_distance_to_structure(session, effect.target_id).unwrap_or(f64::INFINITY);
            if apart > range_meters + crate::entosis::REACH_GRACE_METERS {
                return vec![Out::TargetRefused {
                    session,
                    command: CODE,
                    reason: "TARGET_OUT_OF_RANGE",
                    target_type: structure.type_id,
                    desired_range: *range_meters,
                    actual_distance: apart,
                    source_ship: 0,
                }];
            }
        }
        if let Some(Action::Doomsday { delay_ms, damage, immobile_ms, no_jump_ms }) = effect.action.as_ref() {
            let numbers = [*delay_ms, *immobile_ms, *no_jump_ms];
            if !numbers.iter().all(|n| n.is_finite() && *n >= 0.0)
                || !damage.iter().all(|d| d.is_finite() && *d >= 0.0)
            {
                return vec![Out::Refused { session, command: CODE, reason: "BAD_DOOMSDAY" }];
            }
            // Doomsdays require a locked ship target in this scene.
            if effect.target_id <= 0 {
                return vec![Out::Refused { session, command: CODE, reason: "TARGET_REQUIRED" }];
            }
            if !self.turret_target_ok(session, &effect) {
                let reason = if self.session_of(effect.target_id).is_none() {
                    "TARGET_NOT_FOUND"
                } else {
                    "TARGET_NOT_LOCKED"
                };
                return vec![Out::Refused { session, command: CODE, reason }];
            }
        }
        if self.abyssal.is_some() {
            fn restriction(action: &Action) -> Option<&'static str> {
                match action {
                    Action::Cloak { .. } => Some("ABYSSAL_CLOAK_RESTRICTED"),
                    Action::CynoField { .. } => Some("CYNOSURAL_FIELD_NOT_ALLOWED_IN_ABYSSAL_DEADSPACE"),
                    Action::Charged { action, .. } => restriction(action),
                    _ => None,
                }
            }
            if let Some(reason) = effect.action.as_ref().and_then(restriction) {
                return vec![Out::Refused { session, command: CODE, reason }];
            }
        }
        if let Some(Action::Cloak { warp_safe, .. }) = effect.action {
            // A cloaked ship cannot activate another cloaking module.
            if pilot.cloak != crate::visibility::CloakState::Uncloaked {
                return vec![Out::Refused { session, command: CODE, reason: "MODULE_ALREADY_ACTIVE" }];
            }
            // SDE attribute 906 blocks cloaking while a non-early-deactivating module runs.
            if let Some(blocking) =
                pilot.modules.running.iter().find(|r| r.effect.rules.disallow_early_deactivation)
            {
                return vec![Out::ActivationRefused {
                    session,
                    detail: crate::link::ActivationRefusal::CloakBlocked {
                        module_type: blocking.effect.module_type,
                    },
                }];
            }
            if pilot.no_jump_until > now {
                return vec![Out::Refused { session, command: CODE, reason: "NO_JUMP_OR_CLOAK" }];
            }
            if !self.targeters_of(pilot.ship.spec.ship_id).is_empty() {
                return vec![Out::Refused { session, command: CODE, reason: "CLOAK_TARGET_LOCKED" }];
            }
            if !warp_safe && pilot.flight.as_ref().is_some_and(|flight| flight.is_in_warp_mode()) {
                return vec![Out::Refused { session, command: CODE, reason: "CLOAK_WARP_BLOCKED" }];
            }
            let in_flight = pilot.flight.as_ref().is_some_and(|flight| flight.is_warping());
            if !(warp_safe && in_flight)
                && self.cloak_trigger(session, crate::scene::CLOAK_PROXIMITY_METERS).is_some()
            {
                return vec![Out::Refused { session, command: CODE, reason: "CLOAK_PROXIMITY_BLOCKED" }];
            }
        } else if pilot.cloak != crate::visibility::CloakState::Uncloaked {
            // While cloaked, no other module may start.
            return vec![Out::Refused { session, command: CODE, reason: "MODULE_CLOAKED" }];
        }
        if effect.turret.is_some() {
            if effect.target_id <= 0 && effect.target_id != AUTO_TARGET_ID {
                return vec![Out::Refused { session, command: CODE, reason: "NO_TARGET" }];
            }
            // Reject targets absent from the scene or missing a lock.
            if effect.target_id != AUTO_TARGET_ID && !self.target_in_scene(effect.target_id) {
                return vec![Out::Refused { session, command: CODE, reason: "TARGET_NOT_FOUND" }];
            }
            if !self.turret_target_ok(session, &effect) {
                return vec![Out::Refused { session, command: CODE, reason: "TARGET_NOT_LOCKED" }];
            }
            if effect.turret.as_ref().and_then(|t| t.charge).is_some_and(|c| c.rounds < c.per_cycle.max(1)) {
                return vec![Out::Refused { session, command: CODE, reason: "NO_AMMO" }];
            }
            // A missile launcher may start beyond missile flight range; the missile expires when its flight ends.
        }
        // an effect that is projected at a ship needs it: there, locked and in reach (what is too far off is told with the range and how far it is)
        if let Some((what, reach, _)) = effect.remote() {
            if effect.target_id <= 0 {
                return vec![Out::Refused { session, command: CODE, reason: "NO_TARGET" }];
            }
            let target = self.session_of(effect.target_id);
            if !what.hostile()
                && target.is_some_and(|other| {
                    other != session && self.overlay(other, effect.target_id, DISALLOW_ASSISTANCE) > 0.0
                })
            {
                return vec![Out::Refused { session, command: CODE, reason: "ASSISTANCE_DISALLOWED" }];
            }
            let repair_range = matches!(what, Remote::Repair { .. })
                .then(|| self.starbase_range(session, effect.target_id))
                .flatten();
            if target.is_none() && repair_range.is_none() {
                return vec![Out::Refused { session, command: CODE, reason: "TARGET_NOT_FOUND" }];
            }
            let self_capacitor_boost = matches!(what, Remote::Transfer { .. })
                && self.pilots.get(&session).is_some_and(|pilot| effect.target_id == pilot.ship.spec.ship_id);
            let self_sensor_boost = effect.self_sensor_boost(pilot.ship.spec.ship_id);
            if !self_capacitor_boost
                && !self_sensor_boost
                && !self.locked_by(session).contains(&effect.target_id)
            {
                return vec![Out::Refused { session, command: CODE, reason: "TARGET_NOT_LOCKED" }];
            }
            let apart =
                target.and_then(|id| self.apart(session, id)).or(repair_range).unwrap_or(f64::INFINITY);
            if reach.share(apart).is_none() {
                return vec![Out::TargetRefused {
                    session,
                    command: CODE,
                    reason: "TARGET_OUT_OF_RANGE",
                    target_type: target.map_or_else(
                        || self.deployables[&effect.target_id].spec.charge_type_id,
                        |id| self.pilots[&id].ship.spec.type_id,
                    ),
                    desired_range: reach.farthest(),
                    actual_distance: apart,
                    source_ship: 0,
                }];
            }
        }
        let pilot = &self.pilots[&session];
        let Some(capacitor) = pilot.modules.capacitor.as_ref() else {
            return vec![Out::Refused { session, command: CODE, reason: "NO_CAPACITOR" }];
        };
        if capacitor.charge_at(now) < effect.capacitor_need * bank_size as f64 {
            return vec![Out::Refused { session, command: CODE, reason: "NOT_ENOUGH_CAPACITOR" }];
        }
        // a P.A.N.I.C. needs an asteroid its pilot holds the lock on, and starts when the host has granted its fleet the buffs (`WORK_PANIC`)
        if matches!(effect.action, Some(Action::Panic { .. })) {
            if !self.locked_by(session).iter().any(|id| self.asteroids.contains_key(id)) {
                return vec![Out::Refused { session, command: CODE, reason: "TARGET_REQUIRED" }];
            }
            return self.park_panic(session, effect, now);
        }
        // an effect that burns fuel starts when the host has taken the fuel of its first cycle (`WORK_FUEL`): it is parked until the answer
        if effect.burns_fuel {
            return self.park_start(session, effect, now);
        }
        self.start_effect(session, effect, now)
    }

    /// Parks a P.A.N.I.C. until the host grants the ships in reach their buffs (`ModuleWorkCycle`, `WORK_PANIC`) and answers: the effect starts then.
    pub(super) fn park_panic(&mut self, session: SessionId, effect: Effect, now: i64) -> Vec<Out> {
        let cycle_id = next_work_cycle_id();
        let (module_id, target_id) = (effect.module_id, effect.target_id);
        let range = match effect.action {
            Some(Action::Panic { range_meters }) => range_meters,
            _ => 0.0,
        };
        let recipients = self.burst_recipients(session, range);
        let Some(pilot) = self.pilots.get_mut(&session) else { return Vec::new() };
        pilot.modules.pending_starts.push(PendingStart { effect, cycle_id, sent_at: now });
        self.panic_cycle_out(session, module_id, target_id, cycle_id, recipients).into_iter().collect()
    }

    /// Parks an effect that burns fuel until the host takes the fuel of its first cycle: the host is asked for it (`ModuleWorkCycle`, `WORK_FUEL`) and answers.
    pub(super) fn park_start(&mut self, session: SessionId, effect: Effect, now: i64) -> Vec<Out> {
        let cycle_id = next_work_cycle_id();
        let (module_id, target_id) = (effect.module_id, effect.target_id);
        let Some(pilot) = self.pilots.get_mut(&session) else { return Vec::new() };
        pilot.modules.pending_starts.push(PendingStart { effect, cycle_id, sent_at: now });
        self.fuel_cycle_out(session, module_id, target_id, cycle_id).into_iter().collect()
    }

    /// The effect starts now: the capacitor pays for its first cycle and the numbers, the effect and its first cycle are told. Refused when the capacitor
    /// is short (it can be short again when a parked start is answered).
    pub(super) fn start_effect(&mut self, session: SessionId, effect: Effect, now: i64) -> Vec<Out> {
        const CODE: u8 = 17;
        let Some(pilot) = self.pilots.get(&session) else {
            return vec![Out::Refused { session, command: CODE, reason: "NO_SHIP_IN_SPACE" }];
        };
        let charged_for_action =
            effect.action.as_ref().and_then(Action::charge_use).is_some_and(|(_, _, _, charges)| charges > 0);
        let active_action = effect.action.as_ref().and_then(|action| action.with_charges(charged_for_action));
        let controlled_structure = self.controlled_structure_id(session);
        if let Some(Action::PointDefense { range_meters, damage }) = active_action
            && (!range_meters.is_finite()
                || *range_meters < 0.0
                || damage.iter().any(|channel| !channel.is_finite() || *channel < 0.0))
        {
            return vec![Out::Refused { session, command: CODE, reason: "INVALID_POINT_DEFENSE_PROFILE" }];
        }
        if matches!(active_action, Some(Action::PointDefense { .. }))
            && !controlled_structure.is_some_and(|structure_id| {
                structure_id == pilot.ship.spec.ship_id
                    && self.control_lease_generation(session, structure_id).is_some()
            })
        {
            return vec![Out::Refused { session, command: CODE, reason: "STRUCTURE_CONTROL_LEASE_REQUIRED" }];
        }
        if matches!(active_action, Some(Action::Field { .. }))
            && controlled_structure.is_some_and(|structure_id| {
                structure_id != pilot.ship.spec.ship_id
                    || self.control_lease_generation(session, structure_id).is_none()
            })
        {
            return vec![Out::Refused { session, command: CODE, reason: "STRUCTURE_CONTROL_LEASE_REQUIRED" }];
        }
        if matches!(active_action, Some(Action::Strike { .. }))
            && controlled_structure
                .is_some_and(|structure_id| self.control_lease_generation(session, structure_id).is_none())
        {
            return vec![Out::Refused { session, command: CODE, reason: "STRUCTURE_CONTROL_LEASE_REQUIRED" }];
        }
        if pilot
            .modules
            .capacitor
            .as_ref()
            .is_none_or(|capacitor| capacitor.charge_at(now) < effect.capacitor_need)
        {
            return vec![Out::Refused { session, command: CODE, reason: "NOT_ENOUGH_CAPACITOR" }];
        }
        // the pilot has given up the undocking protection by flying the ship (the host tells the client)
        let (owner, ship_id) = (pilot.ship.spec.character_id, pilot.ship.spec.ship_id);
        let mut out = if effect.offensive() {
            // Revoke the cached grant until the host supplies its authoritative weapons timer.
            let controller = self.controller_of_drone(session).filter(|id| *id != 0).unwrap_or(session);
            self.clear_tether_policy(controller, now)
        } else if self.effect_breaks_tether(session, &effect) {
            self.break_tether(session, now)
        } else {
            Vec::new()
        };
        let pilot = self.pilots.get_mut(&session).expect("the pilot is in the scene");
        pilot.protected_until = 0;
        let rounds = effect.turret.as_ref().and_then(|t| t.charge).map(|c| c.rounds).or_else(|| {
            effect.action.as_ref().and_then(Action::charge_use).map(|(_, _, _, charges)| charges)
        });
        let charged_this_cycle = rounds.is_some_and(|left| left > 0);
        let mut run = Running {
            effect,
            activation_nonce: next_work_cycle_id(),
            cycle_id: next_work_cycle_id(),
            cycle_start: now,
            combat_activity_heartbeat_at: now + COMBAT_ACTIVITY_HEARTBEAT_TICKS,
            cycles: 1,
            strike_done: 0,
            doomsday_hit: false,
            reach_poll_at: now,
            stopping: false,
            rounds,
            charged_this_cycle,
            structure_damage_charge_committed: false,
            pending_remote_repair: None,
            pending_work: None,
            pending_structure_damage: None,
            spool: SpoolState::default(),
            pending_reload: false,
            pending_update: None,
        };
        let (before, after) = match pilot.modules.capacitor.as_mut() {
            Some(capacitor) => capacitor.draw(now, run.effect.capacitor_need),
            None => (0.0, 0.0),
        };
        // a reactive armor hardener's resonances start at its seed, before anything is told
        if let Some(Action::ResistanceShift { seed, shift, .. }) = run.effect.action.as_ref() {
            pilot.ship.health.start_shift(*seed, *shift);
        }
        out.push(Out::Accepted { session, command: CODE, at: now });
        out.push(Self::charge_told(session, owner, ship_id, now, after, before));
        let stamp = self.next_stamp(now);
        let ship = id(ship_id);
        if run.effect.locks_speed()
            && let Some(numbers) = &mut run.effect.on
        {
            numbers.max_velocity = 0.0;
        }
        if let Some(numbers) = run.effect.on.as_ref() {
            let actions = self.renumber(session, numbers, now, stamp);
            if !actions.is_empty() {
                out.extend(self.tell_all(session, actions));
            }
        }
        // Spawn a lance beacon before its effect so clients can draw the beam; strikes without a beam still need the beacon.
        let beacon = match run.effect.action.as_ref() {
            Some(Action::Strike { strike }) => strike.beacon.map(|offset| {
                let lifetime = run.effect.duration_ms;
                self.release_beacon(session, &run.effect, offset, lifetime, now)
            }),
            _ => None,
        };
        let beacon_id = beacon.as_ref().map_or(0, |(beacon_id, _)| *beacon_id);
        if let Some((_, beacon_out)) = beacon {
            out.extend(beacon_out);
        }
        // Tell turret effects before their attribute changes.
        let fx_target = if beacon_id > 0 { beacon_id } else { run.effect.target_id };
        let fx_actions = if matches!(run.effect.action, Some(Action::Cloak { .. })) {
            vec![payload::cloak(stamp, ship_id), payload::cloak_ball(stamp, ship_id)]
        } else {
            vec![Self::fx_action(stamp, &ship, &run.effect, true, fx_target)]
        };
        let fx = self.tell_all(session, fx_actions);
        if run.effect.turret.is_some() {
            out.extend(fx);
            out.extend(self.changes_told(session, owner, &run.effect, &run.effect.on_changes, now));
        } else {
            out.extend(self.changes_told(session, owner, &run.effect, &run.effect.on_changes, now));
            out.extend(fx);
        }
        out.push(Self::effect_told(session, owner, ship_id, &run, now, now, None));
        let effect = run.effect.clone();
        out.extend(self.npc_combat_activity(session, &effect, run.activation_nonce, true));
        if let Some(pilot) = self.pilots.get_mut(&session) {
            pilot.modules.running.push(run);
            out.extend(pilot.start_heat_source(session, effect.module_id));
        }
        if effect.on_changes.iter().any(|change| {
            change.item_id == ship_id && change.attribute_id == DISALLOW_ASSISTANCE && change.value > 0.0
        }) {
            out.extend(self.stop_projections(session, now, |outgoing, what| !outgoing && !what.hostile()));
        }
        out.extend(self.act(session, &effect, Applies::CycleStart, now));
        out.extend(self.jam_told(session, &effect, now, Jam::Start));
        let Some(goes_on) =
            self.fire_cycle_and_spend_round(session, &effect, charged_this_cycle, now, &mut out)
        else {
            return out;
        };
        if let Some(burst) = effect.command_burst(charged_this_cycle) {
            out.extend(self.park_work_cycle(session, effect.module_id, burst, now, 1.0));
            return out;
        }
        let stop_without_charge =
            matches!(effect.action.as_ref(), Some(Action::Charged { fallback: None, .. }));
        if !goes_on
            && (effect.turret.is_some() || stop_without_charge)
            && !self.park_for_reload(session, effect.module_id, now, &mut out)
            && let Some(pilot) = self.pilots.get_mut(&session)
            && let Some(at) =
                pilot.modules.running.iter().position(|r| r.effect.module_id == effect.module_id)
        {
            let run = pilot.modules.running.remove(at);
            out.extend(self.effect_ended(session, run, owner, ship_id, now, Ending::NoRounds));
        }
        out
    }

    /// Apply inventory changes to a running module's remaining charges. The current cycle keeps the charge
    /// it spent at its start. Only a matching charge type can replenish the next cycle.
    pub fn adjust_charge(
        &mut self,
        request_id: u64,
        session: SessionId,
        module_id: i64,
        charge_type: i32,
        op: ChargeOp,
        now: i64,
    ) -> Vec<Out> {
        let answer = |running, before, after, charge_type, removed_wear| {
            vec![Out::ChargeAdjusted {
                session,
                request_id,
                running,
                before,
                after,
                charge_type,
                removed_wear,
            }]
        };
        if !self.pilots.contains_key(&session)
            && self
                .controlled_structure_id(session)
                .is_some_and(|id| self.structure_modules.contains_key(&id))
        {
            return self.with_controlled_structure_modules(now, |scene| {
                scene.adjust_charge(request_id, session, module_id, charge_type, op, now)
            });
        }
        let Some(pilot) = self.pilots.get_mut(&session) else { return answer(false, 0, 0, 0, None) };
        let Some(run) = pilot.modules.running.iter_mut().find(|r| r.effect.module_id == module_id) else {
            return answer(false, 0, 0, 0, None);
        };
        let turret_charge = run.effect.turret.as_ref().and_then(|turret| turret.charge);
        let loaded_type = turret_charge
            .map(|charge| charge.type_id)
            .or_else(|| run.effect.action.as_ref().and_then(Action::charge_use).map(|(type_id, ..)| type_id));
        let (Some(loaded_type), Some(rounds)) = (loaded_type, run.rounds.as_mut()) else {
            return answer(false, 0, 0, 0, None);
        };
        let before = *rounds;
        let added_crystal_wear = match op {
            ChargeOp::Add { crystal_wear, .. } if loaded_type == charge_type => Some(crystal_wear),
            _ => None,
        };
        *rounds = match op {
            ChargeOp::Add { capacity, available, .. } if loaded_type == charge_type => {
                before + (capacity - before).max(0).min(available.max(0))
            }
            ChargeOp::Add { .. } => before,
            ChargeOp::Remove { quantity } if quantity > 0 => (before - quantity).max(0),
            ChargeOp::Remove { .. } => 0,
        };
        let after = *rounds;
        if let Some(crystal_wear) = added_crystal_wear
            && let Some(charge) = run.effect.turret.as_mut().and_then(|turret| turret.charge.as_mut())
        {
            charge.crystal_wear = crystal_wear;
        }
        // A gun waiting on reload starts its next cycle with the loaded rounds, or stops if none arrived.
        let waiting = run.pending_reload;
        let mut out = answer(
            true,
            before,
            after,
            loaded_type,
            if before > after { turret_charge.and_then(|charge| charge.crystal_wear) } else { None },
        );
        if waiting {
            out.extend(if after > 0 {
                let effect = run.effect.clone();
                let target_ok = self.cycle_target_ok(session, &effect, true);
                self.finish_cycle(session, module_id, now, Vec::new(), target_ok, false)
            } else {
                self.end_without_rounds(session, module_id, now)
            });
        }
        out
    }

    /// A turret that has spent its last round and reloads from its hold waits for the host's load (`AdjustCharge`); nothing is ended. Returns whether it waits.
    pub(super) fn park_for_reload(
        &mut self,
        session: SessionId,
        module_id: i64,
        at: i64,
        out: &mut Vec<Out>,
    ) -> bool {
        let Some(pilot) = self.pilots.get_mut(&session) else { return false };
        let Some(run) = pilot.modules.running.iter_mut().find(|r| r.effect.module_id == module_id) else {
            return false;
        };
        let Some(turret) = &run.effect.turret else { return false };
        if !turret.charge.is_some_and(|charge| charge.reloads) {
            return false;
        }
        run.pending_reload = true;
        // A launcher idles on the HUD while the host loads it. The activation still owns the reload.
        if turret.missile.is_some() {
            let ship = &pilot.ship.spec;
            out.push(Self::effect_told(
                session,
                ship.character_id,
                ship.ship_id,
                run,
                at,
                run.cycle_start,
                Some(Ending::Done),
            ));
        }
        true
    }

    /// The effect of a module ends for want of rounds (the host gave none to a gun that waited for them).
    fn end_without_rounds(&mut self, session: SessionId, module_id: i64, at: i64) -> Vec<Out> {
        let Some(pilot) = self.pilots.get_mut(&session) else { return Vec::new() };
        let (owner, ship_id) = (pilot.ship.spec.character_id, pilot.ship.spec.ship_id);
        let Some(index) = pilot.modules.running.iter().position(|run| run.effect.module_id == module_id)
        else {
            return Vec::new();
        };
        let run = pilot.modules.running.remove(index);
        self.effect_ended(session, run, owner, ship_id, at, Ending::NoRounds)
    }

    /// The host refreshes the numbers of a running effect (`UpdateEffect`): they are kept and take effect at the start of its next cycle. An effect that is not
    /// running is not changed, and nothing is answered.
    pub(crate) fn update_effect(
        &mut self,
        session: SessionId,
        module_id: i64,
        update: PendingUpdate,
        off: Option<Numbers>,
    ) -> Vec<Out> {
        if !self.pilots.contains_key(&session)
            && self
                .controlled_structure_id(session)
                .is_some_and(|id| self.structure_modules.contains_key(&id))
        {
            return self.with_controlled_structure_modules(0, |scene| {
                scene.update_effect(session, module_id, update, off)
            });
        }
        let Some(pilot) = self.pilots.get_mut(&session) else { return Vec::new() };
        let modules = &pilot.ship.spec.modules;
        let bank = modules.iter().any(|m| m.item_id == module_id && m.bank_master_id == module_id);
        for run in &mut pilot.modules.running {
            let member = run.effect.module_id;
            if member != module_id
                && (!bank || !modules.iter().any(|m| m.item_id == member && m.bank_master_id == module_id))
            {
                continue;
            }
            let mut numbers = update.clone();
            for change in &mut numbers.changes {
                if change.item_id == module_id {
                    change.item_id = member;
                }
            }
            if member != module_id
                && let Some(turret) = &mut numbers.turret
            {
                turret.charge = run.effect.turret.as_ref().and_then(|current| current.charge);
            }
            if off.is_some() {
                run.effect.off = off.clone();
            }
            run.pending_update = Some(numbers);
        }
        Vec::new()
    }

    /// Protocol 43 applies the Host's buff state, notifies the client with `OnDbuffUpdated`, and uses the Host's ship attributes.
    /// State for another ship is ignored.
    pub(crate) fn set_buffs(
        &mut self,
        session: SessionId,
        ship_id: i64,
        entries: Vec<crate::link::BuffEntry>,
        now: i64,
    ) -> Vec<Out> {
        let Some(pilot) = self.pilots.get_mut(&session) else {
            eprintln!("eve-sim: refused buff state session={session} ship={ship_id} reason=no_pilot");
            return Vec::new();
        };
        if pilot.ship.spec.ship_id != ship_id {
            eprintln!(
                "eve-sim: refused buff state session={session} ship={ship_id} pilot_ship={}",
                pilot.ship.spec.ship_id
            );
            return Vec::new();
        }
        eprintln!("eve-sim: accepted buff state session={session} ship={ship_id} entries={}", entries.len());
        pilot.dbuffs = entries
            .into_iter()
            .map(|entry| payload::DisplayBuff {
                collection_id: entry.collection_id,
                value: entry.value,
                expires_at: now
                    .saturating_add((entry.remaining_ms * (TICKS_PER_SECOND / 1000) as f64).round() as i64),
            })
            .collect();
        let state = payload::dbuff_state(&pilot.dbuffs, now);
        let stamp = self.next_stamp(now);
        vec![Scene::update(session, vec![payload::action(stamp, "OnDbuffUpdated", [id(ship_id), state])])]
    }

    /// The running effect of a module of this session, if it runs.
    pub(super) fn running_mut(&mut self, session: SessionId, module_id: i64) -> Option<&mut Running> {
        self.pilots
            .get_mut(&session)?
            .modules
            .running
            .iter_mut()
            .find(|run| run.effect.module_id == module_id)
    }

    /// The bonus a weapon's shot at `target_id` takes, from the ramp its running effect has built (0 when the module does not run).
    pub(crate) fn spool_bonus(
        &mut self,
        session: SessionId,
        module_id: i64,
        target_id: i64,
        spool: Spool,
    ) -> f64 {
        self.running_mut(session, module_id).map_or(0.0, |run| spool.bonus_for(&mut run.spool, target_id))
    }

    /// A cycle has been shot: the ramp of the running effect grows by a cycle's worth.
    pub(crate) fn spool_advance(
        &mut self,
        session: SessionId,
        module_id: i64,
        spool: Spool,
        at: i64,
    ) -> Option<Out> {
        let owner = self.pilots.get(&session)?.ship.spec.character_id;
        let run = self.running_mut(session, module_id)?;
        let before = run.spool.bonus;
        spool.advance(&mut run.spool);
        let current = run.spool.bonus;
        if current == before || spool.per_cycle <= 0.0 {
            return None;
        }
        let cycles = ((spool.max - current) / spool.per_cycle).ceil().max(0.0);
        let remaining = (cycles * run.effect.duration_ms * (TICKS_PER_SECOND / 1000) as f64).round() as i64;
        Some(Self::dogma_notify(
            session,
            "OnModuleAttributeChanges",
            vec![Value::List(vec![
                attribute_change(owner, module_id, 5804, at, real(current), real(before)),
                attribute_change(
                    owner,
                    module_id,
                    5818,
                    at,
                    filetime(at.saturating_add(remaining)),
                    Value::None,
                ),
            ])],
        ))
    }

    #[cfg(test)]
    pub(crate) fn spool_of(&self, session: SessionId, module_id: i64) -> Option<SpoolState> {
        self.pilots
            .get(&session)?
            .modules
            .running
            .iter()
            .find(|run| run.effect.module_id == module_id)
            .map(|run| run.spool)
    }

    pub(super) fn fire_cycle_and_spend_round(
        &mut self,
        session: SessionId,
        effect: &Effect,
        charged_this_cycle: bool,
        at: i64,
        out: &mut Vec<Out>,
    ) -> Option<bool> {
        let waits_for_authorization = |scene: &Self| {
            scene.defer_structure_damage_charge(session, effect, charged_this_cycle)
                || scene.pilots.get(&session).is_some_and(|pilot| {
                    pilot.modules.running.iter().any(|run| {
                        run.effect.module_id == effect.module_id && run.pending_structure_damage.is_some()
                    })
                })
        };

        // A lethal shot clears the target lock and removes this running effect. Spend its round while
        // the effect still exists so the Host can settle it before forgetting the running module.
        let paid = if let Some(turret) = &effect.turret
            && turret.missile.is_none()
            && !self.controlled_structure_vorton_arc(session, turret)
            && !waits_for_authorization(self)
        {
            Some(self.spend_round(session, effect.module_id, at))
        } else {
            None
        };
        let shot_output = out.len();
        if !self.fire_cycle_weapon(session, effect, at, out) {
            return None;
        }
        let (spent, goes_on) = if let Some(paid) = paid {
            paid
        } else {
            if waits_for_authorization(self) {
                return None;
            }
            self.spend_round(session, effect.module_id, at)
        };
        if !spent.is_empty() {
            let before_stop = out[shot_output..].iter().position(|event| {
                matches!(event, Out::ModuleEnded { session: source, module_id, .. }
                    if *source == session && *module_id == effect.module_id)
            });
            let index = before_stop.map_or(out.len(), |offset| shot_output + offset);
            drop(out.splice(index..index, spent));
        }
        Some(goes_on)
    }

    pub(super) fn spend_round(&mut self, session: SessionId, module_id: i64, at: i64) -> (Vec<Out>, bool) {
        let Some(pilot) = self.pilots.get_mut(&session) else { return (Vec::new(), false) };
        let (owner, ship_id) = (pilot.ship.spec.character_id, pilot.ship.spec.ship_id);
        let Some(run) = pilot.modules.running.iter_mut().find(|r| r.effect.module_id == module_id) else {
            return (Vec::new(), true);
        };
        let action_charge = run.effect.action.as_ref().and_then(Action::charge_use);
        let use_charge = run
            .effect
            .turret
            .as_ref()
            .and_then(|turret| turret.charge)
            .map(|charge| (charge.type_id, charge.flag, charge.per_cycle))
            .or_else(|| action_charge.map(|(type_id, flag, per_cycle, _)| (type_id, flag, per_cycle)));
        let (Some((type_id, flag, per_cycle)), Some(rounds)) = (use_charge, run.rounds.as_mut()) else {
            return (Vec::new(), true);
        };
        let (old, new) = (*rounds, (*rounds - per_cycle).max(0));
        if old <= 0 {
            let has_fallback = run
                .effect
                .action
                .as_ref()
                .is_some_and(|action| matches!(action, Action::Charged { fallback: Some(_), .. }));
            return (Vec::new(), has_fallback);
        }

        if let Some(mut wear) =
            run.effect.turret.as_ref().and_then(|turret| turret.charge).and_then(|charge| charge.crystal_wear)
        {
            if !wear.is_valid() {
                return (Vec::new(), false);
            }
            if wear.volatility_chance <= 0.0
                || wear.volatility_damage <= 0.0
                || !super::effects::crystal_wear_hits(session, module_id, at, wear.volatility_chance)
            {
                return (Vec::new(), true);
            }
            let previous_damage = wear.damage;
            wear.damage =
                crystal_damage_at_precision(previous_damage + wear.volatility_damage).min(wear.hit_points);
            let burned_out = wear.damage >= wear.hit_points;
            if let Some(charge) = run.effect.turret.as_mut().and_then(|turret| turret.charge.as_mut()) {
                charge.crystal_wear = Some(wear);
            }
            *rounds = if burned_out { 0 } else { old };
            let key = charge_key(
                ship_id,
                &crate::weapons::Charge {
                    type_id,
                    flag,
                    rounds: old,
                    per_cycle,
                    reloads: false,
                    crystal_wear: Some(wear),
                },
            );
            let mut changes = vec![attribute_change_of(
                owner,
                key.clone(),
                3,
                at,
                number(wear.damage),
                number(previous_damage),
            )];
            if burned_out {
                changes.push(attribute_change_of(owner, key, 805, at, number(0.0), number(old as f64)));
            }
            return (
                vec![
                    Self::dogma_notify(session, "OnModuleAttributeChanges", vec![Value::List(changes)]),
                    Out::ChargeSpent {
                        session,
                        module_id,
                        rounds_left: *rounds,
                        charge_type_id: type_id,
                        crystal_damage: Some(wear.damage),
                    },
                ],
                !burned_out,
            );
        }

        if per_cycle == 0 {
            return (Vec::new(), true); // a crystal without volatility stays loaded and unchanged
        }
        *rounds = new;
        let line = attribute_change_of(
            owner,
            charge_key(
                ship_id,
                &crate::weapons::Charge {
                    type_id,
                    flag,
                    rounds: old,
                    per_cycle,
                    reloads: false,
                    crystal_wear: None,
                },
            ),
            805,
            at,
            number(new as f64),
            number(old as f64),
        );
        // Some actions complete their current cycle even after spending their last round.
        let ends_cycle = matches!(run.effect.action.as_ref(), Some(Action::Charged { action, .. }) if action.ends_its_cycle());
        (
            vec![
                Self::dogma_notify(session, "OnModuleAttributeChanges", vec![Value::List(vec![line])]),
                Out::ChargeSpent {
                    session,
                    module_id,
                    rounds_left: new,
                    charge_type_id: 0,
                    crystal_damage: None,
                },
            ],
            action_charge.is_some() && (new > 0 || ends_cycle) || action_charge.is_none() && new >= per_cycle,
        )
    }

    /// Keep a controlled structure's strike charge loaded until its first damage pulse is authorized.
    pub(super) fn defer_structure_damage_charge(
        &self,
        session: SessionId,
        effect: &Effect,
        charged_this_cycle: bool,
    ) -> bool {
        let Some(structure_id) = self.controlled_structure_id(session) else { return false };
        if self.control_lease_generation(session, structure_id).is_none()
            || self.pilots.get(&session).is_none_or(|pilot| pilot.ship.spec.ship_id != structure_id)
        {
            return false;
        }
        effect
            .action
            .as_ref()
            .and_then(|action| action.with_charges(charged_this_cycle))
            .is_some_and(|action| matches!(action, Action::Strike { .. } | Action::Field { .. }))
    }

    /// Deactivating a weapon-bank master stops every member at the same cycle boundary.
    pub fn deactivate(&mut self, session: SessionId, module_id: i64, now: i64) -> Vec<Out> {
        let mut out = self.deactivate_one(session, module_id, now);
        for (member, _) in self.bank_members(session, module_id) {
            if member != module_id {
                let events = self.deactivate_one(session, member, now);
                out.extend(events.into_iter().filter(|event| {
                    !matches!(event, Out::Accepted { command: 16, .. } | Out::Refused { command: 16, .. })
                }));
            }
        }
        out
    }

    /// Stops a cloak immediately; a cycling effect normally stops at its cycle boundary.
    fn deactivate_one(&mut self, session: SessionId, module_id: i64, now: i64) -> Vec<Out> {
        const CODE: u8 = 16;
        if !self.pilots.contains_key(&session) {
            if let Some(structure_id) = self.controlled_structure_id(session)
                && self.structure_modules.contains_key(&structure_id)
            {
                return self.with_controlled_structure_modules(now, |scene| {
                    scene.deactivate(session, module_id, now)
                });
            }
            return vec![Out::Refused { session, command: CODE, reason: "NO_SHIP_IN_SPACE" }];
        }
        let fighter = self.is_fighter(session);
        let Some(pilot) = self.pilots.get_mut(&session) else {
            return vec![Out::Refused { session, command: CODE, reason: "NO_SHIP_IN_SPACE" }];
        };
        // an effect still waiting for the fuel of its first cycle is cancelled: its activation is refused, and the answer to the fuel ask no longer starts it
        if let Some(position) =
            pilot.modules.pending_starts.iter().position(|start| start.effect.module_id == module_id)
        {
            pilot.modules.pending_starts.remove(position);
            return vec![
                Out::Refused { session, command: 17, reason: "DEACTIVATED" },
                Out::Accepted { session, command: CODE, at: now },
            ];
        }
        let Some(index) = pilot.modules.running.iter().position(|r| r.effect.module_id == module_id) else {
            return vec![Out::Refused { session, command: CODE, reason: "NOT_ACTIVE" }];
        };
        let run = &pilot.modules.running[index];
        if fighter
            || matches!(run.effect.action, Some(Action::Cloak { .. }))
            || run.pending_reload
            || run.pending_work.is_some() && run.effect.command_burst(run.charged_this_cycle).is_none()
        {
            // Manual fighter stops remove the effect now. The Host retains its paid deadline.
            let (owner, ship_id) = (pilot.ship.spec.character_id, pilot.ship.spec.ship_id);
            let run = pilot.modules.running.remove(index);
            let mut out = vec![Out::Accepted { session, command: CODE, at: now }];
            out.extend(self.effect_ended(session, run, owner, ship_id, now, Ending::Done));
            return out;
        }
        // A short mining cycle pays its partial yield; an ice cycle runs to its boundary without partial yield.
        let efficiency = ((now - run.cycle_start) as f64
            / (run.effect.duration_ms * TICKS_PER_SECOND as f64 / 1000.0))
            .clamp(0.0, 1.0);
        let short =
            match run.effect.action.as_ref().and_then(|action| action.with_charges(run.charged_this_cycle)) {
                Some(work @ Action::Mining { family, .. }) if *family != MiningFamily::Ice => {
                    Some(work.clone())
                }
                _ => None,
            };
        let (owner, ship_id) = (pilot.ship.spec.character_id, pilot.ship.spec.ship_id);
        match short {
            Some(work) if efficiency > 0.0 => {
                pilot.modules.running[index].stopping = true;
                let mut out = vec![Out::Accepted { session, command: CODE, at: now }];
                out.extend(self.park_work_cycle(session, module_id, &work, now, efficiency));
                out
            }
            // nothing was mined yet: the effect stops at once, with no cycle to pay for
            Some(_) => {
                let run = pilot.modules.running.remove(index);
                let mut out = vec![Out::Accepted { session, command: CODE, at: now }];
                out.extend(self.effect_ended(session, run, owner, ship_id, now, Ending::Done));
                out
            }
            None => {
                pilot.modules.running[index].stopping = true;
                vec![Out::Accepted { session, command: CODE, at: now }]
            }
        }
    }

    pub(crate) fn stop_controlled_structure_modules(&mut self, session: SessionId, now: i64) -> Vec<Out> {
        let Some(pilot) = self.pilots.get_mut(&session) else { return Vec::new() };
        let (owner, ship_id) = (pilot.ship.spec.character_id, pilot.ship.spec.ship_id);
        let pending = std::mem::take(&mut pilot.modules.pending_starts);
        let running = std::mem::take(&mut pilot.modules.running);
        let mut out: Vec<Out> = pending
            .into_iter()
            .map(|_| Out::Refused { session, command: 17, reason: "DEACTIVATED" })
            .collect();
        for run in running {
            out.extend(self.effect_ended(session, run, owner, ship_id, now, Ending::Done));
        }
        out
    }

    pub(crate) fn stop_unfitted_structure_modules(&mut self, session: SessionId, now: i64) -> Vec<Out> {
        let Some(pilot) = self.pilots.get(&session) else { return Vec::new() };
        let fitted = |module_id: i64, module_type: i32| {
            pilot
                .ship
                .spec
                .modules
                .iter()
                .any(|module| module.item_id == module_id && module.type_id == module_type)
        };
        let pending: Vec<i64> = pilot
            .modules
            .pending_starts
            .iter()
            .filter(|start| !fitted(start.effect.module_id, start.effect.module_type))
            .map(|start| start.effect.module_id)
            .collect();
        let running: Vec<i64> = pilot
            .modules
            .running
            .iter()
            .filter(|run| !fitted(run.effect.module_id, run.effect.module_type))
            .map(|run| run.effect.module_id)
            .collect();
        let mut out = Vec::new();
        for module_id in pending {
            out.extend(self.deactivate(session, module_id, now));
        }
        for module_id in running {
            out.extend(self.offline_module(session, module_id, now));
        }
        out
    }

    pub(crate) fn settle_modules(&mut self, now: i64) -> Vec<Out> {
        self.with_controlled_structure_modules(now, |scene| scene.settle_modules_for_pilots(now))
    }

    /// Settles effects and capacitors through `now`, sending completed cycles and charge updates in event order.
    /// Each settle is bounded by `MAX_MOMENTS_PER_SETTLE`; a stalled moment ends its effect to guarantee progress.
    fn settle_modules_for_pilots(&mut self, now: i64) -> Vec<Out> {
        let sessions: Vec<SessionId> = self
            .in_entry_order()
            .into_iter()
            .filter(|s| {
                !self.pilots[s].modules.is_idle()
                    || self.pilots[s].ship.health.next_sample.is_some()
                    || !self.pilots[s].incoming.is_empty()
            })
            .collect();
        let mut out = Vec::new();
        for session in sessions {
            // what no module renewed lapses
            out.extend(self.expire_incoming(session, now));
            // a cycle that ends is followed by the charge told at the moments in between, in the order they fall
            let mut taken = 0;
            let mut last: Option<(i64, Moment, i64)> = None;
            while taken < MAX_MOMENTS_PER_SETTLE
                && let Some((at, kind)) = self.next_module_moment(session, now)
            {
                taken += 1;
                // the module is part of the key: when an effect ends, the one after it takes its index and may be due at the same tick
                let key = (at, kind, self.moment_module(session, kind));
                if last == Some(key) {
                    match self.stalled(session, kind, at) {
                        Some(stalled) => out.extend(stalled),
                        None => break,
                    }
                    last = None;
                    continue;
                }
                last = Some(key);
                out.extend(self.module_moment(session, at, kind));
            }
        }
        self.flush_volleys(&mut out);
        out
    }

    /// The value a running effect of this session sets on an attribute of an item (its `on_changes`: what its modifiers give while it runs), 0 when none does.
    pub(crate) fn overlay(&self, session: SessionId, item_id: i64, attribute_id: i32) -> f64 {
        self.pilots.get(&session).map_or(0.0, |pilot| {
            pilot
                .modules
                .running
                .iter()
                .flat_map(|run| run.effect.on_changes.iter())
                .filter(|change| change.item_id == item_id && change.attribute_id == attribute_id)
                .fold(0.0, |most, change| most.max(change.value))
        })
    }

    /// The module a moment belongs to (-1 when it has none, or its index no longer names one).
    fn moment_module(&self, session: SessionId, kind: Moment) -> i64 {
        let Some(pilot) = self.pilots.get(&session) else { return -1 };
        match kind {
            Moment::CycleEnd(index)
            | Moment::CombatActivityHeartbeat(index)
            | Moment::WorkResend(index)
            | Moment::StructureDamageResend(index)
            | Moment::WorkStop(index)
            | Moment::StrikePulse(index)
            | Moment::DoomsdayHit(index)
            | Moment::ReachCheck(index) => {
                pilot.modules.running.get(index).map_or(-1, |run| run.effect.module_id)
            }
            Moment::StartResend(index) => {
                pilot.modules.pending_starts.get(index).map_or(-1, |start| start.effect.module_id)
            }
            Moment::Charge | Moment::Shield => -1,
        }
    }

    /// A stalled moment ends its effect or drops its pending start; returns `None` when there is no effect to end.
    pub(super) fn stalled(&mut self, session: SessionId, kind: Moment, at: i64) -> Option<Vec<Out>> {
        let module_id = match kind {
            Moment::CycleEnd(index)
            | Moment::CombatActivityHeartbeat(index)
            | Moment::WorkResend(index)
            | Moment::StructureDamageResend(index)
            | Moment::WorkStop(index)
            | Moment::StrikePulse(index)
            | Moment::DoomsdayHit(index)
            | Moment::ReachCheck(index) => {
                self.pilots.get(&session)?.modules.running.get(index)?.effect.module_id
            }
            Moment::StartResend(index) => {
                let pilot = self.pilots.get_mut(&session)?;
                if index >= pilot.modules.pending_starts.len() {
                    return None;
                }
                pilot.modules.pending_starts.remove(index);
                return Some(Vec::new());
            }
            Moment::Charge | Moment::Shield => return None,
        };
        Some(self.offline_module(session, module_id, at))
    }

    /// The next thing due for a ship's modules by `now`: a cycle's end or a charge to tell.
    pub(super) fn next_module_moment(&self, session: SessionId, now: i64) -> Option<(i64, Moment)> {
        let pilot = self.pilots.get(&session)?;
        let mut next: Option<(i64, Moment)> = None;
        let mut consider = |at: i64, moment: Moment| {
            if at <= now && next.as_ref().is_none_or(|(best, _)| at < *best) {
                next = Some((at, moment));
            }
        };
        for (index, start) in pilot.modules.pending_starts.iter().enumerate() {
            // a start parked for its fuel: the same id is asked again after a while
            consider(start.sent_at + WORK_RESEND_TICKS, Moment::StartResend(index));
        }
        for (index, run) in pilot.modules.running.iter().enumerate() {
            if matches!(run.effect.action, Some(Action::Cloak { .. })) {
                // A cloaking device is a toggle; its nominal duration never schedules an end.
                continue;
            }
            if run.effect.offensive() {
                consider(run.combat_activity_heartbeat_at, Moment::CombatActivityHeartbeat(index));
            }
            if let Some(pending) = run.pending_structure_damage.as_ref() {
                let lease_is_current = self.controlled_structure_id(session) == Some(pending.structure_id)
                    && self.control_lease_generation(session, pending.structure_id)
                        == Some(pending.control_lease_generation);
                let next_at = if lease_is_current { pending.sent_at + WORK_RESEND_TICKS } else { now };
                consider(next_at, Moment::StructureDamageResend(index));
            } else if let Some(pending) = run.pending_work {
                // parked on the host's answer: no cycle is timed; the same id is sent again after a while, and the effect stops when its target is gone
                let target_ok = if pending.fuel {
                    self.cycle_target_ok(session, &run.effect, run.charged_this_cycle)
                } else {
                    self.work_target_ok(session, &run.effect)
                };
                if target_ok {
                    consider(pending.sent_at + WORK_RESEND_TICKS, Moment::WorkResend(index));
                } else {
                    consider(now, Moment::WorkStop(index));
                }
            }
            if run.waiting_for_host() {
                continue;
            }
            if let Some(Action::Doomsday { delay_ms, .. }) = run.effect.action.as_ref()
                && !run.doomsday_hit
            {
                consider(
                    run.cycle_start + (delay_ms * TICKS_PER_SECOND as f64 / 1000.0) as i64,
                    Moment::DoomsdayHit(index),
                );
            }
            if matches!(run.effect.action.as_ref(), Some(Action::Kamikaze { .. } | Action::Missile { .. }))
                && !run.doomsday_hit
                && run.reach_poll_at
                    < run.cycle_start + (run.effect.duration_ms * TICKS_PER_SECOND as f64 / 1000.0) as i64
            {
                consider(run.reach_poll_at, Moment::ReachCheck(index));
            }
            let active_action =
                run.effect.action.as_ref().and_then(|action| action.with_charges(run.charged_this_cycle));
            if let Some(strike) = strike_of(active_action)
                && run.strike_done < strike.pulses
            {
                consider(
                    run.cycle_start
                        + (strike.pulse_offset_ms(run.strike_done) * TICKS_PER_SECOND as f64 / 1000.0) as i64,
                    Moment::StrikePulse(index),
                );
            }
            consider(
                run.cycle_start + (run.effect.duration_ms * TICKS_PER_SECOND as f64 / 1000.0) as i64,
                Moment::CycleEnd(index),
            );
        }
        if let Some(sample) = pilot.modules.capacitor.as_ref().and_then(|c| c.next_sample) {
            consider(sample, Moment::Charge);
        }
        // Tell the shield charge after the capacitor charge when both change at the same tick.
        if let Some(sample) = pilot.ship.health.next_sample {
            consider(sample, Moment::Shield);
        }
        next
    }

    pub(super) fn module_moment(&mut self, session: SessionId, at: i64, moment: Moment) -> Vec<Out> {
        match moment {
            Moment::Charge => self.tell_charge(session, at),
            Moment::Shield => self.tell_shield(session, at),
            Moment::CycleEnd(index) => self.end_cycle(session, index, at),
            Moment::CombatActivityHeartbeat(index) => self.combat_activity_heartbeat(session, index, at),
            Moment::WorkResend(index) => self.resend_work_cycle(session, index, at),
            Moment::StructureDamageResend(index) => {
                self.resend_structure_damage_candidates(session, index, at)
            }
            Moment::WorkStop(index) => self.stop_parked(session, index, at),
            Moment::StartResend(index) => self.resend_start(session, index, at),
            Moment::StrikePulse(index) => self.strike_pulse(session, index, at),
            Moment::DoomsdayHit(index) => self.doomsday_hit(session, index, at),
            Moment::ReachCheck(index) => self.reach_check(session, index, at),
        }
    }

    fn combat_activity_heartbeat(&mut self, session: SessionId, index: usize, at: i64) -> Vec<Out> {
        let Some(run) = self.pilots.get_mut(&session).and_then(|pilot| pilot.modules.running.get_mut(index))
        else {
            return Vec::new();
        };
        if !run.effect.offensive() {
            return Vec::new();
        }
        run.combat_activity_heartbeat_at = at + COMBAT_ACTIVITY_HEARTBEAT_TICKS;
        if crate::npc::is_npc_session(session) {
            let effect = run.effect.clone();
            let nonce = run.activation_nonce;
            return self.npc_combat_activity(session, &effect, nonce, true).into_iter().collect();
        }
        vec![Out::ModuleActivityRefresh { session, module_id: run.effect.module_id }]
    }

    pub(crate) fn end_npc_combat_activities(&self, source: SessionId) -> Vec<Out> {
        if !crate::npc::is_npc_session(source) || self.drones.contains_key(&source) {
            return Vec::new();
        }
        self.pilots
            .get(&source)
            .into_iter()
            .flat_map(|pilot| &pilot.modules.running)
            .filter_map(|run| self.npc_combat_activity(source, &run.effect, run.activation_nonce, false))
            .collect()
    }

    pub(super) fn npc_combat_activity(
        &self,
        source: SessionId,
        effect: &Effect,
        nonce: u64,
        active: bool,
    ) -> Option<Out> {
        if !crate::npc::is_npc_session(source) || self.drones.contains_key(&source) || !effect.offensive() {
            return None;
        }
        let session = self.session_of(effect.target_id)?;
        if crate::npc::is_npc_session(session)
            || self.pilots.get(&session).is_none_or(|pilot| pilot.ship.spec.character_id <= 0)
        {
            return None;
        }
        Some(Out::ServiceNotify {
            session,
            service: "crimewatch",
            method: if active { "NpcCombatActive" } else { "NpcCombatEnded" },
            args: vec![id(effect.target_id), id(i64::try_from(nonce).ok()?)],
        })
    }

    /// The charge is told: now, and a tenth of a second before; the next time is half a second on while the charge is below the capacity.
    pub(super) fn tell_charge(&mut self, session: SessionId, at: i64) -> Vec<Out> {
        let Some(pilot) = self.pilots.get_mut(&session) else { return Vec::new() };
        let (owner, ship) = (pilot.ship.spec.character_id, pilot.ship.spec.ship_id);
        let Some(capacitor) = pilot.modules.capacitor.as_mut() else { return Vec::new() };
        let (new, old) = (capacitor.charge_at(at), capacitor.charge_at(at - TICK));
        if capacitor.capacity - new <= SAMPLE_TOLERANCE_GJ {
            capacitor.next_sample = None;
            return Vec::new();
        }
        capacitor.next_sample = Some(at + SAMPLE_EVERY);
        vec![Self::charge_told(session, owner, ship, at, new, old)]
    }
}

/// Smartbombs are refused within max(5 km, their range) of a station or stargate; range is capped at the largest listed value.
const SMARTBOMB_NEAR_METERS: f64 = 5_000.0;
const SMARTBOMB_NEAR_SOURCED_MAX_METERS: f64 = 6_000.0;
/// Mobile Cynosural Inhibitors do not stop covert cynosural fields.
const COVERT_CYNOSURAL_FIELD_TYPE: i32 = 28_650;

/// Pochven (SDE region 10000070) blocks cynosural fields.
const POCHVEN_REGION_ID: i32 = 10_000_070;

impl Scene {
    /// Whether the surface of a station or a stargate of this system is less than `metres` from `at`.
    pub(super) fn station_or_gate_within(&self, at: eve_destiny::Vec3, metres: f64) -> bool {
        self.system().bodies.iter().any(|body| {
            matches!(body.kind, crate::world::BodyKind::Station | crate::world::BodyKind::Stargate) && {
                let (dx, dy, dz) = (body.position.x - at.x, body.position.y - at.y, body.position.z - at.z);
                (dx * dx + dy * dy + dz * dz).sqrt() - body.radius < metres
            }
        })
    }
}

/// Refuses activation outside the allowed ship speed in m/s; a limit of 0 disables that bound.
pub(crate) fn velocity_refusal(rules: &Rules, speed: f64) -> Option<&'static str> {
    if rules.max_velocity_limit > 0.0 && speed > rules.max_velocity_limit {
        return Some("VELOCITY_TOO_HIGH");
    }
    if rules.min_velocity_limit > 0.0 && speed < rules.min_velocity_limit {
        return Some("VELOCITY_TOO_LOW");
    }
    None
}

#[cfg(test)]
mod velocity_tests {
    use super::*;

    #[test]
    fn a_module_with_a_speed_band_starts_only_within_it() {
        // a cynosural field generator: up to 500 m/s; a bomb launcher: at least 1 m/s; neither: any speed
        let cyno = Rules { max_velocity_limit: 500.0, ..Default::default() };
        let launcher = Rules { min_velocity_limit: 1.0, ..Default::default() };
        assert_eq!(velocity_refusal(&cyno, 0.0), None);
        assert_eq!(velocity_refusal(&cyno, 500.0), None, "the limit itself is within");
        assert_eq!(velocity_refusal(&cyno, 500.5), Some("VELOCITY_TOO_HIGH"));
        assert_eq!(velocity_refusal(&launcher, 0.0), Some("VELOCITY_TOO_LOW"));
        assert_eq!(velocity_refusal(&launcher, 1.0), None);
        assert_eq!(velocity_refusal(&launcher, 250.0), None);
        assert_eq!(velocity_refusal(&Rules::default(), 9_999.0), None, "no limit: any speed starts it");
    }
}
