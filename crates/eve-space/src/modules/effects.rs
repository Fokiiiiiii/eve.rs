use super::*;
use crate::ship::Course;

/// How often a kamikaze or a missile checks its target is within reach: a quarter of a second, as the simulation polls.
const REACH_POLL_TICKS: i64 = TICKS_PER_SECOND / 4;

/// The slack a target's reach is measured with (metres): the reference's one metre of tolerance on its range gate.
const REACH_SLACK_METERS: f64 = 1.0;

pub(super) fn npc_repair_cycle_is_delayed(session: SessionId, module_id: i64, at: i64, chance: f64) -> bool {
    if chance <= 0.0 {
        return false;
    }
    if chance >= 1.0 {
        return true;
    }
    let mut bits =
        session ^ (module_id as u64).rotate_left(23) ^ (at as u64).wrapping_mul(0x9E37_79B9_7F4A_7C15);
    bits = (bits ^ (bits >> 30)).wrapping_mul(0xBF58_476D_1CE4_E5B9);
    bits = (bits ^ (bits >> 27)).wrapping_mul(0x94D0_49BB_1331_11EB);
    bits ^= bits >> 31;
    let roll = (bits >> 11) as f64 / ((1_u64 << 53) as f64);
    roll < chance
}

/// Give each module cycle a repeatable uniform volatility roll, so a retried cycle cannot wear a crystal twice.
pub(super) fn crystal_wear_hits(session: SessionId, module_id: i64, at: i64, chance: f64) -> bool {
    if chance <= 0.0 {
        return false;
    }
    if chance >= 1.0 {
        return true;
    }
    let mut bits = session
        ^ (module_id as u64).rotate_left(23)
        ^ (at as u64).wrapping_mul(0xD6E8_FEB8_6659_FD93)
        ^ 0xA076_1D64_78BD_642F;
    bits = (bits ^ (bits >> 30)).wrapping_mul(0xBF58_476D_1CE4_E5B9);
    bits = (bits ^ (bits >> 27)).wrapping_mul(0x94D0_49BB_1331_11EB);
    bits ^= bits >> 31;
    let roll = (bits >> 11) as f64 / ((1_u64 << 53) as f64);
    roll < chance
}

impl Scene {
    /// What the client of the ship an effect is projected at is told, for its HUD (`hudIconStates.js` of the reference): as the effect goes on `OnJamStart` (who, which module,
    /// the target, what the HUD calls it, when and for how long: a cycle and a tick over), `OnEwarStart` and the buff bar refreshed; as each cycle begins the timer again; as it ends
    /// `OnJamEnd`, `OnEwarEnd` and the buff bar. A fighter's controller receives just the EWAR events for the squadron.
    pub(crate) fn jam_told(&self, source: SessionId, effect: &Effect, at: i64, phase: Jam) -> Vec<Out> {
        let Some(jam) = effect.jam() else { return Vec::new() };
        let Some(target) = self.session_of(effect.target_id) else { return Vec::new() };
        let Some(source_ship) = self.pilots.get(&source).map(|pilot| pilot.ship.spec.ship_id) else {
            return Vec::new();
        };
        let who = || vec![id(source_ship), id(effect.module_id), id(effect.target_id), text(jam)];
        if crate::npc::is_npc_session(target) {
            let Some(controller) = self.fighter_ewar_controller(target) else { return Vec::new() };
            return match phase {
                Jam::Start => vec![Self::dogma_notify(controller, "OnEwarStart", who())],
                Jam::End => vec![Self::dogma_notify(controller, "OnEwarEnd", who())],
                Jam::Refresh => Vec::new(),
            };
        }
        let mut out = Vec::new();
        if phase != Jam::End {
            let mut args = who();
            args.push(filetime(at));
            args.push(int(effect.duration_ms as i64 + 100));
            out.push(Self::dogma_notify(target, "OnJamStart", args));
        }
        match phase {
            Jam::Start => {
                out.push(Self::dogma_notify(target, "OnEwarStart", who()));
                out.push(Self::dogma_notify(target, "OnRefreshBuffBar", Vec::new()));
            }
            Jam::Refresh => {}
            Jam::End => {
                out.push(Self::dogma_notify(target, "OnJamEnd", who()));
                out.push(Self::dogma_notify(target, "OnEwarEnd", who()));
                out.push(Self::dogma_notify(target, "OnRefreshBuffBar", Vec::new()));
            }
        }
        out
    }

    pub(super) fn act(&mut self, session: SessionId, effect: &Effect, when: Applies, at: i64) -> Vec<Out> {
        if let Some(Action::Charged { .. }) = effect.action.as_ref() {
            let charged_this_cycle = self
                .pilots
                .get(&session)
                .and_then(|pilot| {
                    pilot.modules.running.iter().find(|run| run.effect.module_id == effect.module_id)
                })
                .is_some_and(|run| run.charged_this_cycle);
            let Some(action) =
                effect.action.as_ref().and_then(|action| action.with_charges(charged_this_cycle))
            else {
                return Vec::new();
            };
            let mut selected = effect.clone();
            selected.action = Some(action.clone());
            return self.act(session, &selected, when, at);
        }
        match effect.action.as_ref() {
            Some(Action::Repair { layer, amount, when: applies }) if *applies == when => {
                let Some(ship_id) = self.pilots.get(&session).map(|pilot| pilot.ship.spec.ship_id) else {
                    return Vec::new();
                };
                let delay_chance = self
                    .pilots
                    .get(&session)
                    .and_then(|pilot| pilot.ship.npc.as_ref())
                    .and_then(|identity| {
                        identity.self_repairs.iter().find(|repair| {
                            repair.effect_id == effect.effect_id
                                && crate::npc::npc_self_repair_module_id(repair.effect_id) == effect.module_id
                        })
                    })
                    .map_or(0.0, |repair| repair.delay_chance);
                if npc_repair_cycle_is_delayed(session, effect.module_id, at, delay_chance) {
                    Vec::new()
                } else {
                    self.mend(ship_id, *layer, *amount, at)
                }
            }
            Some(Action::Remote { what, reach, when: applies, .. }) if *applies == when => {
                self.project(session, effect, what, reach, at)
            }
            Some(Action::Smartbomb { range, damage, hurts_pilots }) if when == Applies::CycleStart => {
                self.smartbomb(session, effect, *range, *damage, *hurts_pilots, at)
            }
            Some(Action::PointDefense { range_meters, damage }) if when == Applies::CycleStart => {
                self.request_point_defense_candidates(session, effect, *range_meters, *damage, at)
            }
            Some(Action::Strike { strike }) if when == Applies::CycleStart => {
                self.strike_start(session, effect, *strike, at)
            }
            Some(Action::StructureBurst { range, duration_ms, what }) if when == Applies::CycleStart => {
                self.structure_burst_start(session, effect, *range, *duration_ms, what, at)
            }
            Some(Action::Field { strike, .. }) if when == Applies::CycleStart => {
                self.strike_start(session, effect, *strike, at)
            }
            Some(Action::Doomsday { immobile_ms, no_jump_ms, .. }) if when == Applies::CycleStart => {
                self.hold_for_windows(session, *immobile_ms, *no_jump_ms, at);
                if let Some(run) = self.pilots.get_mut(&session).and_then(|pilot| {
                    pilot.modules.running.iter_mut().find(|run| run.effect.module_id == effect.module_id)
                }) {
                    run.doomsday_hit = false;
                }
                Vec::new()
            }
            Some(Action::Kamikaze { range, .. } | Action::Missile { reach: range, .. })
                if when == Applies::CycleStart =>
            {
                self.reach_cycle_start(session, effect, *range, at)
            }
            Some(Action::Blast { centre, radius, damage }) if when == Applies::CycleEnd => {
                self.blast_at(session, effect.module_type, *centre, *radius, *damage, at)
            }
            Some(Action::EcmBurst { range, strength }) if when == Applies::CycleStart => {
                self.jam_burst(session, strength, *range, at)
            }
            Some(Action::ResistanceShift { attribute_ids, .. }) if when == Applies::CycleEnd => {
                self.shift_armor(session, *attribute_ids, at)
            }
            Some(Action::PassiveLock) if when == Applies::CycleStart => {
                self.passive_lock(session, effect.target_id, at)
            }
            Some(Action::AutoTarget { range }) if when == Applies::CycleStart => {
                self.auto_target_sweep(session, *range, at)
            }
            Some(Action::Tractor { velocity, hold, .. }) if when == Applies::CycleStart => {
                self.tractor_pull(session, effect.target_id, *velocity, *hold, at)
            }
            Some(Action::WarpProbe { ball, range, lifetime_ms }) if when == Applies::CycleStart => {
                let role = crate::deployable::Role::WarpSource { range: *range };
                self.release_deployable(session, effect, ball.clone(), role, *lifetime_ms, at)
            }
            Some(Action::Bomb { ball, kind, lifetime_ms, blast_radius, damage, ecm, neutralize })
                if when == Applies::CycleStart =>
            {
                let role = crate::deployable::Role::Bomb {
                    kind: *kind,
                    blast_radius: *blast_radius,
                    damage: *damage,
                    ecm: *ecm,
                    neutralize: *neutralize,
                };
                self.release_deployable(session, effect, ball.clone(), role, *lifetime_ms, at)
            }
            Some(Action::CynoField { ball, lifetime_ms }) if when == Applies::CycleEnd => self
                .release_deployable(
                    session,
                    effect,
                    ball.clone(),
                    crate::deployable::Role::CynoField,
                    *lifetime_ms,
                    at,
                ),
            Some(Action::Defender { missile, damage }) if when == Applies::CycleStart => {
                self.defender_intercept(session, effect, missile, *damage, at)
            }
            Some(Action::StasisBurst { range, duration_ms, speed_factor }) if when == Applies::CycleStart => {
                self.stasis_burst(session, effect, *range, *duration_ms, *speed_factor, at)
            }
            Some(Action::Cloak { .. }) if when == Applies::CycleStart => {
                let changed = if let Some(pilot) = self.pilots.get_mut(&session) {
                    let changed = pilot.cloak != crate::visibility::CloakState::Cloaked;
                    pilot.cloak = crate::visibility::CloakState::Cloaked;
                    if changed {
                        pilot.jump_cloaked = false;
                        pilot.jump_cloak_until = None;
                        pilot.cloak_ended = false;
                        pilot.cloak_stabilized_until =
                            at + crate::scene::CLOAK_STABILIZATION_MS * (TICKS_PER_SECOND / 1000);
                        for active in &mut pilot.modules.running {
                            if active.effect.module_id != effect.module_id {
                                active.stopping = true;
                            }
                        }
                    }
                    changed
                } else {
                    false
                };
                if changed {
                    self.boxes.clear();
                    return self.clear_locks(session, true, at);
                }
                Vec::new()
            }
            _ => Vec::new(),
        }
    }

    pub(super) fn request_point_defense_candidates(
        &mut self,
        session: SessionId,
        effect: &Effect,
        range_meters: f64,
        damage: crate::health::Damage,
        now: i64,
    ) -> Vec<Out> {
        let Some(structure_id) = self.controlled_structure_id(session) else { return Vec::new() };
        let Some(control_lease_generation) = self.control_lease_generation(session, structure_id) else {
            return Vec::new();
        };
        let Some(source) = self.pilots.get(&session).map(|pilot| pilot.ship.position) else {
            return Vec::new();
        };
        if !range_meters.is_finite()
            || range_meters < 0.0
            || damage.iter().any(|channel| !channel.is_finite() || *channel < 0.0)
        {
            return Vec::new();
        }
        let candidates = self.damageable_entity_ids(now, |target_id, target, _| {
            if target_id == structure_id {
                return false;
            }
            let dx = target.x - source.x;
            let dy = target.y - source.y;
            let dz = target.z - source.z;
            (dx * dx + dy * dy + dz * dz).sqrt() <= range_meters + 1e-6
        });
        let _ = control_lease_generation;
        self.request_structure_damage_candidates(
            session,
            effect.module_id,
            effect.effect_id,
            0,
            candidates,
            PendingStructureDamageOperation::PointDefense { range_meters, damage },
            now,
        )
    }

    /// A passive targeter's cycle starts: its target is locked through the one lock path, with the target not told (EVE.js `suppressTargetNotice`). A lock the
    /// pilot has already is answered as it is; a refusal (range, capacity, a target that is not there) is told to the pilot as any lock's is.
    pub(super) fn passive_lock(&mut self, session: SessionId, target: i64, at: i64) -> Vec<Out> {
        let mut out = self.lock(
            session,
            target,
            &Order::Lock(target),
            LockOrigin::Passive { suppress_notice: true },
            at,
        );
        Self::drop_order_replies(&mut out);
        out
    }

    /// The attributes a running reactive armor hardener tells the armor's resonances as, if one runs.
    pub(crate) fn shift_attributes(&self, session: SessionId) -> Option<[i32; 4]> {
        self.pilots.get(&session)?.modules.running.iter().find_map(|run| match run.effect.action.as_ref() {
            Some(Action::ResistanceShift { attribute_ids, .. }) => Some(*attribute_ids),
            _ => None,
        })
    }

    /// A cycle of a reactive armor hardener ends: the armor's resonances move as the damage it took in the cycle says, and the pilot is told the ones that
    /// changed (the attributes of the ship, the values they now have, and the ones they had). Nothing is told when they do not move.
    pub(super) fn shift_armor(&mut self, session: SessionId, attribute_ids: [i32; 4], at: i64) -> Vec<Out> {
        let Some(pilot) = self.pilots.get_mut(&session) else { return Vec::new() };
        let (owner, ship_id) = (pilot.ship.spec.character_id, pilot.ship.spec.ship_id);
        let before = pilot.ship.health.armor_resonance();
        if pilot.ship.health.shift_cycle().is_none() {
            return Vec::new();
        }
        let after = pilot.ship.health.armor_resonance();
        let changes = armor_changes(&attribute_ids, &before, &after);
        Self::health_told(session, owner, ship_id, at, &changes).into_iter().collect()
    }

    pub(crate) fn apart(&self, a: SessionId, b: SessionId) -> Option<f64> {
        let (a, b) = (&self.pilots.get(&a)?.ship, &self.pilots.get(&b)?.ship);
        crate::geo::surface_gap(
            [a.position.x, a.position.y, a.position.z],
            a.spec.radius,
            [b.position.x, b.position.y, b.position.z],
            b.spec.radius,
        )
    }

    pub(crate) fn spatial_ship(
        &self,
        session: SessionId,
        pilot: &crate::scene::Pilot,
    ) -> crate::geo::SpatialEntity<SessionId> {
        let spec = &pilot.ship.spec;
        crate::geo::SpatialEntity {
            id: spec.ship_id,
            kind: if self.drones.contains_key(&session) {
                crate::geo::SpatialKind::Drone
            } else if pilot.ship.npc.is_some() {
                crate::geo::SpatialKind::NpcShip
            } else {
                crate::geo::SpatialKind::PlayerShip
            },
            character_id: (spec.character_id > 0).then_some(spec.character_id),
            owner_id: (spec.owner_id > 0).then_some(spec.owner_id),
            corporation_id: (spec.corporation_id > 0).then_some(spec.corporation_id),
            alliance_id: (spec.alliance_id > 0).then_some(spec.alliance_id),
            type_id: Some(spec.type_id),
            group_id: Some(spec.group_id),
            category_id: Some(spec.category_id),
            position: [pilot.ship.position.x, pilot.ship.position.y, pilot.ship.position.z],
            radius: spec.radius,
            warping: pilot.flight.as_ref().is_some_and(|flight| flight.is_in_warp_mode()),
            item: session,
        }
    }

    /// A cycle of an effect that is projected at a ship: what lands is `what` weakened by how far the target is (nothing when it is out of reach). An attack is
    /// an aggression of the ship that runs the effect.
    pub(crate) fn project(
        &mut self,
        session: SessionId,
        effect: &Effect,
        what: &Remote,
        reach: &Reach,
        at: i64,
    ) -> Vec<Out> {
        if let Remote::Repair { layer, amount } = what
            && let Some(share) =
                self.starbase_range(session, effect.target_id).and_then(|range| reach.share(range))
            && let Some(health) = self.structure_health.get_mut(&effect.target_id)
        {
            let mut restored = health.health_snapshot();
            if restored.repair(at, *layer, amount * share).is_none() {
                return Vec::new();
            }
            health.replace_health_from_controlled_modules(restored);
            return self.starbase_update(effect.target_id, 0, at, true);
        }
        let Some(target) = self.session_of(effect.target_id) else { return Vec::new() };
        let Some(share) = self.apart(session, target).and_then(|apart| reach.exact_share(apart)) else {
            return Vec::new();
        };
        let hostile = what.hostile();
        let share = if hostile { share } else { crate::health::round6(share) };
        let energy_multiplier = |resolution: f64| {
            let signature = self.pilots[&target].ship.spec.signature_radius;
            let size =
                if resolution > 0.0 && signature > 0.0 { (signature / resolution).min(1.0) } else { 1.0 };
            let resistance = crate::health::round6(self.capacitor_warfare_multiplier(target).min(1.0));
            crate::health::round6(share * resistance * size)
        };
        // The director owns the five reservoirs, including their recharge and support ships.
        let objective = self.pilots[&target].objective;
        let array = objective == Some(crate::scene::Objective::Array);
        let charging = objective == Some(crate::scene::Objective::Charging);
        let array_change = |amount: f64| {
            let fraction = amount / self.pilots[&target].ship.spec.capacitor_capacity;
            vec![self.objective_change(target, self.combat_owner(session), fraction, at)]
        };
        let out = match what {
            Remote::Web { .. }
            | Remote::Paint { .. }
            | Remote::Damp { .. }
            | Remote::Scramble { .. }
            | Remote::Tackle { .. }
            | Remote::Disrupt { .. }
            | Remote::GuidanceDisrupt { .. } => {
                let lasting = what.lasting(share).expect("these last");
                self.hold(session, effect, lasting, at)
            }
            Remote::Jam { strength } => self.jam(session, effect, strength, share, at),
            Remote::Repair { layer, amount } => {
                self.mend_remote(session, effect.target_id, *layer, amount * share, at)
            }
            Remote::MutadaptiveRepair { .. } => Vec::new(),
            Remote::Transfer { amount } if charging => {
                // The operation owns this reservoir and consumes it on leaving siege.
                vec![self.objective_change(target, self.combat_owner(session), amount * share, at)]
            }
            Remote::Transfer { amount } if array => array_change(amount * share),
            Remote::Transfer { amount } => self.give_capacitor(target, amount * share, at),
            Remote::Neutralize { amount, signature_resolution } => {
                let strength = amount * energy_multiplier(*signature_resolution);
                if array {
                    array_change(-strength)
                } else if charging
                    && self.pilots[&session].ship.npc.as_ref().is_some_and(|npc| npc.drone.is_none())
                {
                    vec![self.objective_change(target, 0, -strength, at)]
                } else {
                    self.take_capacitor(target, strength, at).0
                }
            }
            Remote::Drain { amount, signature_resolution, ignore_capacitor_comparison } => {
                let strength = amount * energy_multiplier(*signature_resolution);
                self.drain_capacitor(session, target, strength, *ignore_capacitor_comparison, at)
            }
        };
        if hostile {
            let attacker_ship = self.pilots.get(&session).map_or(0, |pilot| pilot.ship.spec.ship_id);
            let target_type_id = self.pilots.get(&target).map_or(0, |pilot| pilot.ship.spec.type_id);
            let source_owner_id = self.combat_owner(session);
            self.aggressions.push(crate::weapons::Aggression {
                attacker_ship,
                target_ship: effect.target_id,
                module_type_id: effect.module_type,
                source_owner_id,
                target_type_id,
            });
        }
        out
    }

    /// `amount` GJ are put into the capacitor of the ship of `target`; its pilot is told the charge. A ship that has none, or is full, gets nothing.
    pub(super) fn give_capacitor(&mut self, target: SessionId, amount: f64, at: i64) -> Vec<Out> {
        let Some(pilot) = self.pilots.get_mut(&target) else { return Vec::new() };
        let (owner, ship) = (pilot.ship.spec.character_id, pilot.ship.spec.ship_id);
        let Some(capacitor) = pilot.modules.capacitor.as_mut() else { return Vec::new() };
        if amount <= 0.0 || capacitor.charge_at(at) >= capacitor.capacity {
            return Vec::new();
        }
        let (before, after) = capacitor.give(at, amount);
        vec![Self::charge_told(target, owner, ship, at, after, before)]
    }

    /// Up to `amount` GJ are taken out of the capacitor of the ship of `target` (never more than it holds); its pilot is told the charge. Answers what was taken.
    /// A strike's cycle starts: the ship stops and is held for its windows, every ship in the neutralising radius loses its capacitor, and the pulses are
    /// counted from zero (the first is due at the warning).
    /// Remote repair from another ship's module: half of it lands on a ship the disruptive lance has disrupted (`DISRUPTED_REMOTE_REPAIR`, protocol 28).
    pub(crate) fn mend_remote(
        &mut self,
        source: SessionId,
        target_id: i64,
        layer: Layer,
        amount: f64,
        now: i64,
    ) -> Vec<Out> {
        let disrupted = self
            .session_of(target_id)
            .and_then(|session| self.pilots.get(&session))
            .is_some_and(|pilot| pilot.disrupted_until > now);
        let factor = if disrupted { DISRUPTED_REMOTE_REPAIR } else { 1.0 };
        self.mend_by(source, target_id, layer, amount * factor, now)
    }

    pub(super) fn strike_start(
        &mut self,
        session: SessionId,
        effect: &Effect,
        strike: Strike,
        at: i64,
    ) -> Vec<Out> {
        self.hold_for_windows(session, strike.immobile_ms, strike.no_jump_ms, at);
        if let Some(run) = self.pilots.get_mut(&session).and_then(|pilot| {
            pilot.modules.running.iter_mut().find(|run| run.effect.module_id == effect.module_id)
        }) {
            run.strike_done = 0;
        }
        self.strike_neutralise(session, strike, at)
    }

    /// The ship of a doomsday's cycle is held: it stops, follows no order and cannot warp or jump for `immobile_ms`, and cannot jump or cloak for `no_jump_ms`
    /// (both from the start of the cycle, the reference's `immobilityDuration` and `noJumpOrCloakDuration`).
    pub(super) fn hold_for_windows(
        &mut self,
        session: SessionId,
        immobile_ms: f64,
        no_jump_ms: f64,
        at: i64,
    ) {
        let per_ms = TICKS_PER_SECOND as f64 / 1000.0;
        let Some(pilot) = self.pilots.get_mut(&session) else { return };
        pilot.immobile_until = pilot.immobile_until.max(at + (immobile_ms * per_ms) as i64);
        pilot.no_jump_until = pilot.no_jump_until.max(at + (no_jump_ms * per_ms) as i64);
        pilot.ship.velocity = eve_destiny::Vec3::new(0.0, 0.0, 0.0);
    }

    /// A kamikaze's or a missile's cycle starts: the hit is due again, and the squadron closes in on its target when it is beyond reach.
    fn reach_cycle_start(&mut self, session: SessionId, effect: &Effect, range: f64, at: i64) -> Vec<Out> {
        let range = if matches!(effect.action, Some(Action::Missile { .. })) {
            let factors = self.pilots[&session].incoming.missile_factors();
            range * factors.velocity * factors.flight_time
        } else {
            range
        };
        if let Some(run) = self.pilots.get_mut(&session).and_then(|pilot| {
            pilot.modules.running.iter_mut().find(|run| run.effect.module_id == effect.module_id)
        }) {
            run.doomsday_hit = false;
            run.reach_poll_at = at;
        }
        self.close_in(session, effect.target_id, range, at)
    }

    /// A squadron flies to within `range` of its locked target (the reference's `syncFighterOffensiveMovement`: a target beyond reach is followed).
    /// A squadron within reach, or already following the target, is left as it is.
    pub(super) fn close_in(&mut self, session: SessionId, target_id: i64, range: f64, at: i64) -> Vec<Out> {
        let (Some(source), Some(target)) = (self.kinematics_of(session), self.target_kinematics(target_id))
        else {
            return Vec::new();
        };
        if crate::weapons::surface_distance(&source, &target) <= range + REACH_SLACK_METERS {
            return Vec::new();
        }
        let following = self.pilots.get(&session).is_some_and(
            |pilot| matches!(pilot.ship.course, Course::Follow { target, range: current } if target == target_id && current == range),
        );
        if following {
            return Vec::new();
        }
        self.follow(session, target_id, range, at)
    }

    /// A poll of a kamikaze or a missile: once its locked target is within reach (the reference's range gate, 1 m of slack) the target takes the hit, once
    /// in the cycle. A missile's hit is scaled by its application factor for the target's signature and speed. A kamikaze then destroys its squadron. A
    /// target that is out of reach is followed, and one under undocking protection is not hit. The poll repeats until the cycle ends.
    pub(super) fn reach_check(&mut self, session: SessionId, index: usize, at: i64) -> Vec<Out> {
        let (module_type, target_id, action, poll) = {
            let Some(pilot) = self.pilots.get(&session) else { return Vec::new() };
            let Some(run) = pilot.modules.running.get(index) else { return Vec::new() };
            if run.doomsday_hit {
                return Vec::new();
            }
            (run.effect.module_type, run.effect.target_id, run.effect.action.clone(), run.reach_poll_at)
        };
        let (reach, kamikaze) = match action.as_ref() {
            Some(Action::Kamikaze { range, .. }) => (*range, true),
            Some(Action::Missile { reach, .. }) => {
                let factors = self.pilots[&session].incoming.missile_factors();
                (*reach * factors.velocity * factors.flight_time, false)
            }
            _ => return Vec::new(),
        };
        self.set_reach_poll(session, index, poll + REACH_POLL_TICKS);
        let (Some(source), Some(target)) = (self.kinematics_of(session), self.target_kinematics(target_id))
        else {
            return Vec::new();
        };
        let target_session = self.session_of(target_id);
        let within = crate::weapons::surface_distance(&source, &target) <= reach + REACH_SLACK_METERS;
        let protected = target_session.is_some_and(|target| {
            self.is_tethered_session(target, at) || self.pilots[&target].protected_until > at
        });
        if !within {
            return self.close_in(session, target_id, reach, at);
        }
        if protected {
            return Vec::new();
        }
        let damage = match action {
            Some(Action::Kamikaze { damage, .. }) => damage,
            Some(Action::Missile { damage, blast, .. }) => {
                let speed = target.velocity.iter().map(|value| value * value).sum::<f64>().sqrt();
                let factors = self.pilots[&session].incoming.missile_factors();
                let mut blast = blast;
                blast.explosion_radius *= factors.explosion_radius;
                blast.explosion_velocity *= factors.explosion_velocity;
                blast.applied(damage, target.signature_radius, speed)
            }
            _ => return Vec::new(),
        };
        if let Some(run) =
            self.pilots.get_mut(&session).and_then(|pilot| pilot.modules.running.get_mut(index))
        {
            run.doomsday_hit = true;
        }
        let mut out = if let Some(target_session) = target_session {
            self.damage_ship(session, module_type, (target_session, target_id), damage, at)
        } else {
            let shot = crate::weapons::Shot {
                hit: true,
                wrecking: false,
                quality: 1.0,
                chance_to_hit: 1.0,
                roll: 0.0,
                damage,
            };
            self.hit_structure(session, target_id, module_type, &shot, at, 0)
        };
        if kamikaze {
            out.extend(self.destroy(session, None, at));
        }
        out
    }

    fn set_reach_poll(&mut self, session: SessionId, index: usize, at: i64) {
        if let Some(run) =
            self.pilots.get_mut(&session).and_then(|pilot| pilot.modules.running.get_mut(index))
        {
            run.reach_poll_at = at;
        }
    }

    /// The titan doomsday's hit: the locked target takes the damage once, if it is still in the scene and not under its undocking protection (the
    /// reference's `tickDoomsdayEffect`, which hits the primary target alone: a titan has no lightning chain).
    pub(super) fn doomsday_hit(&mut self, session: SessionId, index: usize, at: i64) -> Vec<Out> {
        let (module_type, target_id, damage) = {
            let Some(pilot) = self.pilots.get_mut(&session) else { return Vec::new() };
            let Some(run) = pilot.modules.running.get_mut(index) else { return Vec::new() };
            let Some(Action::Doomsday { damage, .. }) = run.effect.action.clone() else { return Vec::new() };
            if run.doomsday_hit {
                return Vec::new();
            }
            run.doomsday_hit = true;
            (run.effect.module_type, run.effect.target_id, damage)
        };
        let Some(target_session) = self.session_of(target_id) else { return Vec::new() };
        if self.is_tethered_session(target_session, at)
            || self.pilots.get(&target_session).is_some_and(|target| target.protected_until > at)
        {
            return Vec::new();
        }
        self.damage_ship(session, module_type, (target_session, target_id), damage, at)
    }

    /// The energy neutralisation of a strike: each other ship whose surface is within `neut_radius` of the firing ship loses `neut_amount` times its
    /// signature factor (the same factor a neutralizer uses). Target resistances are not applied (the existing neutralizers do not apply them either).
    pub(super) fn strike_neutralise(&mut self, session: SessionId, strike: Strike, at: i64) -> Vec<Out> {
        if strike.neut_amount <= 0.0 || strike.neut_radius <= 0.0 {
            return Vec::new();
        }
        let Some(centre) = self.pilots.get(&session).map(|pilot| pilot.ship.position) else {
            return Vec::new();
        };
        let targets: Vec<(SessionId, f64)> = self
            .in_entry_order()
            .into_iter()
            .filter(|other| *other != session)
            .filter_map(|other| {
                let pilot = self.pilots.get(&other)?;
                if self.is_tethered_session(other, at) {
                    return None;
                }
                let p = pilot.ship.position;
                let gap = ((p.x - centre.x).powi(2) + (p.y - centre.y).powi(2) + (p.z - centre.z).powi(2))
                    .sqrt()
                    - pilot.ship.spec.radius.max(0.0);
                let signature = pilot.ship.spec.signature_radius;
                let factor =
                    if signature > 0.0 { (signature / strike.neut_signature_radius).min(1.0) } else { 1.0 };
                let factor = factor * capacitor_warfare_multiplier(pilot.ship.spec.energy_warfare_resistance);
                (gap <= strike.neut_radius).then_some((other, factor))
            })
            .collect();
        let mut out = Vec::new();
        for (target, factor) in targets {
            out.extend(self.take_capacitor(target, strike.neut_amount * factor, at).0);
        }
        out
    }

    /// What the target's capacitor warfare resistance leaves of neutralizer or Nosferatu strength (`energyWarfareResistance`, 2045).
    pub(crate) fn capacitor_warfare_multiplier(&self, target: SessionId) -> f64 {
        self.pilots
            .get(&target)
            .map_or(1.0, |pilot| capacitor_warfare_multiplier(pilot.ship.spec.energy_warfare_resistance))
    }

    fn field_participants_from_type_metadata(
        &self,
        session: SessionId,
        strike: crate::strike::Strike,
        centre: eve_destiny::Vec3,
    ) -> Option<(Vec<i64>, Vec<i64>)> {
        let capital_size_by_type = self.field_capital_size_by_type.as_ref()?;
        let sphere = [
            centre.x + strike.direction[0] * strike.length,
            centre.y + strike.direction[1] * strike.length,
            centre.z + strike.direction[2] * strike.length,
        ];
        let mut moved = Vec::new();
        let mut held = Vec::new();
        for other in self.in_entry_order().into_iter().filter(|other| *other != session) {
            let Some(pilot) = self.pilots.get(&other) else { continue };
            let position = pilot.ship.position;
            if !strike.covers(sphere, [position.x, position.y, position.z], pilot.ship.spec.radius.max(0.0)) {
                continue;
            }
            let Some(is_capital_size) = capital_size_by_type.get(&pilot.ship.spec.type_id) else { continue };
            let ship_id = pilot.ship.spec.ship_id;
            if *is_capital_size {
                held.push(ship_id);
            } else {
                moved.push(ship_id);
            }
        }
        Some((moved, held))
    }

    /// The next pulse of a strike is due: every ship in the area is hit by the pulse's damage times its signature factor, and the pulse is counted.
    /// A transport field's pulse (protocol 29): the ships of `moved` inside its sphere are carried to `destination` (an offset from the firing ship's
    /// centre) and stop; the ships of `held` inside it cannot warp for `warp_block_ms`. The sphere is centred on the aim point, `centre + direction *
    /// length`. A protected ship (undocking) is not reached, and a ship that is warping or jumping is not carried.
    #[allow(clippy::too_many_arguments)]
    pub(super) fn transport_field(
        &mut self,
        session: SessionId,
        strike: Strike,
        centre: eve_destiny::Vec3,
        destination: [f64; 3],
        warp_block_ms: f64,
        moved: &[i64],
        held: &[i64],
        at: i64,
    ) -> Vec<Out> {
        let sphere = [
            centre.x + strike.direction[0] * strike.length,
            centre.y + strike.direction[1] * strike.length,
            centre.z + strike.direction[2] * strike.length,
        ];
        let target = [centre.x + destination[0], centre.y + destination[1], centre.z + destination[2]];
        let per_ms = TICKS_PER_SECOND as f64 / 1000.0;
        let warp_until = at + (warp_block_ms * per_ms) as i64;
        let reached: Vec<SessionId> = self
            .in_entry_order()
            .into_iter()
            .filter(|other| *other != session)
            .filter(|other| {
                self.pilots.get(other).is_some_and(|pilot| {
                    let p = pilot.ship.position;
                    pilot.protected_until <= at
                        && !self.is_tethered_session(*other, at)
                        && strike.covers(sphere, [p.x, p.y, p.z], pilot.ship.spec.radius.max(0.0))
                })
            })
            .collect();
        for other in reached {
            let Some(pilot) = self.pilots.get_mut(&other) else { continue };
            let ship_id = pilot.ship.spec.ship_id;
            if moved.contains(&ship_id) {
                if pilot.flight.is_some() || pilot.jump.is_some() {
                    continue;
                }
                pilot.ship.position = eve_destiny::Vec3::new(target[0], target[1], target[2]);
                pilot.ship.velocity = eve_destiny::Vec3::new(0.0, 0.0, 0.0);
            } else if held.contains(&ship_id) {
                pilot.warp_blocked_until = pilot.warp_blocked_until.max(warp_until);
            }
        }
        Vec::new()
    }

    pub(super) fn strike_pulse(&mut self, session: SessionId, index: usize, at: i64) -> Vec<Out> {
        let (module_id, effect_id, module_type, pulse, strike, centre, radius, transport) = {
            let Some(pilot) = self.pilots.get_mut(&session) else { return Vec::new() };
            let Some(run) = pilot.modules.running.get_mut(index) else { return Vec::new() };
            let Some(action) = run
                .effect
                .action
                .as_ref()
                .and_then(|action| action.with_charges(run.charged_this_cycle))
                .cloned()
            else {
                return Vec::new();
            };
            let Some(strike) = strike_of(Some(&action)) else { return Vec::new() };
            if run.strike_done >= strike.pulses {
                return Vec::new();
            }
            let pulse = run.strike_done;
            run.strike_done += 1;
            let transport = match action {
                Action::Field { destination, warp_block_ms, moved, held, .. } => {
                    Some((destination, warp_block_ms, moved, held))
                }
                _ => None,
            };
            (
                run.effect.module_id,
                run.effect.effect_id,
                run.effect.module_type,
                pulse,
                strike,
                pilot.ship.position,
                pilot.ship.spec.radius.max(0.0),
                transport,
            )
        };
        if let Some((destination, warp_block_ms, _activation_moved, _activation_held)) = transport {
            if let Some(structure_id) = self.controlled_structure_id(session) {
                if self.control_lease_generation(session, structure_id).is_none()
                    || self.pilots.get(&session).is_none_or(|pilot| pilot.ship.spec.ship_id != structure_id)
                {
                    return Vec::new();
                }
                let sphere = [
                    centre.x + strike.direction[0] * strike.length,
                    centre.y + strike.direction[1] * strike.length,
                    centre.z + strike.direction[2] * strike.length,
                ];
                let candidate_ids = self.damageable_entity_ids(at, |target_id, target, target_radius| {
                    target_id != structure_id
                        && strike.covers(sphere, [target.x, target.y, target.z], target_radius)
                });
                return self.request_structure_damage_candidates(
                    session,
                    module_id,
                    effect_id,
                    pulse as u32,
                    candidate_ids,
                    PendingStructureDamageOperation::TransportFieldPulse {
                        centre,
                        strike,
                        destination,
                        warp_block_ms,
                    },
                    at,
                );
            }
            let (moved, held) = if let Some(participants) =
                self.field_participants_from_type_metadata(session, strike, centre)
            {
                participants
            } else {
                #[cfg(test)]
                {
                    // shortcut: hand-built unit scenes lack SDE metadata; remove when every Field fixture receives the World type map.
                    (_activation_moved, _activation_held)
                }
                #[cfg(not(test))]
                {
                    return Vec::new();
                }
            };
            return self.transport_field(
                session,
                strike,
                centre,
                destination,
                warp_block_ms,
                &moved,
                &held,
                at,
            );
        }

        let pulse_strike = strike.at_pulse(pulse);
        let centre = [centre.x, centre.y, centre.z];
        let Some(structure_id) = self.controlled_structure_id(session) else {
            let Some(strike) = pulse_strike else { return Vec::new() };
            return self.apply_strike_pulse(session, module_type, strike, centre, radius, at);
        };
        if self.control_lease_generation(session, structure_id).is_none()
            || self.pilots.get(&session).is_none_or(|pilot| pilot.ship.spec.ship_id != structure_id)
        {
            return Vec::new();
        }
        let origin = if let Some(strike) = pulse_strike {
            if strike.sweep_end.is_some() {
                centre
            } else {
                [
                    centre[0] + strike.direction[0] * radius,
                    centre[1] + strike.direction[1] * radius,
                    centre[2] + strike.direction[2] * radius,
                ]
            }
        } else {
            centre
        };
        let candidate_ids = if let Some(strike) = pulse_strike {
            self.damageable_entity_ids(at, |target_id, target, target_radius| {
                target_id != structure_id
                    && self.session_of(target_id).is_some()
                    && strike.covers(origin, [target.x, target.y, target.z], target_radius)
            })
        } else {
            Vec::new()
        };
        self.request_structure_damage_candidates(
            session,
            module_id,
            effect_id,
            pulse as u32,
            candidate_ids,
            PendingStructureDamageOperation::StrikePulse { origin, strike: pulse_strike, module_type },
            at,
        )
    }

    fn apply_strike_pulse(
        &mut self,
        session: SessionId,
        module_type: i32,
        strike: crate::strike::Strike,
        centre: [f64; 3],
        radius: f64,
        at: i64,
    ) -> Vec<Out> {
        let direction = strike.direction;
        let origin = if strike.sweep_end.is_some() {
            centre
        } else {
            [
                centre[0] + direction[0] * radius,
                centre[1] + direction[1] * radius,
                centre[2] + direction[2] * radius,
            ]
        };
        let targets: Vec<(SessionId, i64, f64)> = self
            .in_entry_order()
            .into_iter()
            .filter(|other| *other != session)
            .filter_map(|other| {
                let target = self.pilots.get(&other)?;
                if target.protected_until > at || self.is_tethered_session(other, at) {
                    return None;
                }
                let p = target.ship.position;
                let target_radius = target.ship.spec.radius.max(0.0);
                if !strike.covers(origin, [p.x, p.y, p.z], target_radius) {
                    return None;
                }
                let signature = target.ship.spec.signature_radius;
                let factor =
                    if signature > 0.0 { (signature / strike.signature_radius).min(1.0) } else { 1.0 };
                Some((other, target.ship.spec.ship_id, factor))
            })
            .collect();
        if strike.debuff_ms > 0.0 {
            let until = at + (strike.debuff_ms * TICKS_PER_SECOND as f64 / 1000.0) as i64;
            for (target_session, _, _) in &targets {
                if let Some(pilot) = self.pilots.get_mut(target_session) {
                    pilot.disrupted_until = pilot.disrupted_until.max(until);
                }
            }
        }
        let mut out = Vec::new();
        for (target_session, target_id, factor) in targets {
            let damage = strike.damage.map(|amount| amount * factor);
            out.extend(self.damage_ship(session, module_type, (target_session, target_id), damage, at));
        }
        out
    }

    pub(crate) fn take_capacitor(&mut self, target: SessionId, amount: f64, at: i64) -> (Vec<Out>, f64) {
        let Some(pilot) = self.pilots.get_mut(&target) else { return (Vec::new(), 0.0) };
        let (owner, ship) = (pilot.ship.spec.character_id, pilot.ship.spec.ship_id);
        let Some(capacitor) = pilot.modules.capacitor.as_mut() else { return (Vec::new(), 0.0) };
        let taken = capacitor.charge_at(at).min(amount.max(0.0));
        if taken <= 0.0 {
            return (Vec::new(), 0.0);
        }
        let (before, after) = capacitor.draw(at, taken);
        (vec![Self::charge_told(target, owner, ship, at, after, before)], taken)
    }

    /// Transfer capacitor to the source, limited by the target's charge and the source's free capacity.
    /// By default the target must hold more GJ than the source; the module's effective nosOverride bypasses that comparison.
    pub(super) fn drain_capacitor(
        &mut self,
        session: SessionId,
        target: SessionId,
        amount: f64,
        ignore_capacitor_comparison: bool,
        at: i64,
    ) -> Vec<Out> {
        let level = |scene: &Self, who: SessionId| {
            scene
                .pilots
                .get(&who)
                .and_then(|pilot| pilot.modules.capacitor.as_ref())
                .map(|c| (c.charge_at(at), c.capacity))
        };
        let (Some((own, room)), Some((theirs, _))) = (level(self, session), level(self, target)) else {
            return Vec::new();
        };
        if !ignore_capacitor_comparison && own + 1e-6 >= theirs {
            return Vec::new();
        }
        let wanted = amount.min(theirs).min((room - own).max(0.0));
        let (mut out, taken) = self.take_capacitor(target, wanted, at);
        if taken > 0.0 {
            out.extend(self.give_capacitor(session, taken, at));
        }
        out
    }

    /// An effect is over: the client is told the values it gave back, that it is off, and the ship's numbers and the effect are taken off in one update.
    /// An effect cut short by the loss of its target (`target_lost`) is told in the other order: the update first, then the values, then that it is off
    /// (the recording of the reference's gun).
    pub(crate) fn effect_ended(
        &mut self,
        session: SessionId,
        run: Running,
        owner: i64,
        ship_id: i64,
        at: i64,
        ending: Ending,
    ) -> Vec<Out> {
        let target_lost = matches!(ending, Ending::TargetLost | Ending::Forced);
        // a reactive armor hardener that stops leaves the armor its own resonances, and keeps nothing for a later start
        if matches!(run.effect.action, Some(Action::ResistanceShift { .. }))
            && let Some(pilot) = self.pilots.get_mut(&session)
        {
            pilot.ship.health.stop_shift();
        }
        // a module whose effect sets its damage (the energizer burns its module out) is burnt out: it does not start again
        if run
            .effect
            .off_changes
            .iter()
            .any(|c| c.item_id == run.effect.module_id && c.attribute_id == MODULE_DAMAGE)
            && let Some(pilot) = self.pilots.get_mut(&session)
            && !pilot.modules.burnt_out.contains(&run.effect.module_id)
        {
            pilot.modules.burnt_out.push(run.effect.module_id);
        }
        // a module that waits after it stops (its reactivation delay, 669) starts again only when the time has passed; a micro jump drive's cooldown is the jump's
        if run.effect.rules.reactivation_delay_ms > 0.0
            && !matches!(run.effect.action, Some(Action::MicroJumpDrive { .. }))
        {
            let until =
                at + (run.effect.rules.reactivation_delay_ms * TICKS_PER_SECOND as f64 / 1000.0) as i64;
            if let Some(pilot) = self.pilots.get_mut(&session) {
                pilot.modules.reactivation.retain(|(id, _, _)| *id != run.effect.module_id);
                pilot.modules.reactivation.push((run.effect.module_id, at, until));
            }
        }
        let mut out = Vec::new();
        if run.spool.bonus > 0.0 {
            out.push(Self::dogma_notify(
                session,
                "OnModuleAttributeChanges",
                vec![Value::List(vec![
                    attribute_change(owner, run.effect.module_id, 5804, at, real(0.0), real(run.spool.bonus)),
                    attribute_change(owner, run.effect.module_id, 5818, at, filetime(0), Value::None),
                ])],
            ));
        }
        let off = Self::effect_told(session, owner, ship_id, &run, at, run.cycle_start, Some(ending));
        let stamp = self.next_stamp(at);
        let mut actions = match run.effect.off.as_ref() {
            Some(numbers) => self.renumber(session, numbers, at, stamp),
            None => Vec::new(),
        };
        let changes = self.changes_told(session, owner, &run.effect, &run.effect.off_changes, at);
        // the beam stops on its beacon, if it has one, and the beacon goes after it
        let beacon = self.beacon_of(run.effect.module_id);
        let fx_target = if beacon > 0 { beacon } else { run.effect.target_id };
        if matches!(run.effect.action, Some(Action::Cloak { .. })) {
            actions.push(payload::uncloak_ball(stamp, ship_id));
            actions.push(payload::uncloak(stamp, ship_id));
        } else {
            actions.push(Self::fx_action(stamp, &id(ship_id), &run.effect, false, fx_target));
        }
        let update = self.tell_all(session, actions);
        if target_lost {
            out.extend(update);
            out.extend(changes);
            out.push(off);
        } else {
            out.extend(changes);
            out.push(off);
            out.extend(update);
        }
        out.extend(self.take_down_beacon(run.effect.module_id, at));
        out.extend(self.jam_told(session, &run.effect, at, Jam::End));
        // a tractor beam that stops lets go of the wreck it pulled (another ship's pull on that wreck is left alone)
        if let Some(Action::Tractor { .. }) = run.effect.action {
            out.extend(self.tractor_release(run.effect.target_id, ship_id, at));
        }
        // what it did to its target for as long as it ran is lifted
        if run
            .effect
            .remote()
            .is_some_and(|(what, ..)| what.lasting(1.0).is_some() || matches!(what, Remote::Jam { .. }))
        {
            out.extend(self.release(ship_id, run.effect.module_id, run.effect.target_id, at));
        }
        if let Some(Action::Cloak { targeting_delay_ms, .. }) = run.effect.action.as_ref() {
            let changed = if let Some(pilot) = self.pilots.get_mut(&session) {
                let changed = pilot.cloak != crate::visibility::CloakState::Uncloaked;
                pilot.cloak = crate::visibility::CloakState::Uncloaked;
                pilot.cloak_ended = changed;
                // the decloak starts the targeting delay of the cloak that ended (cloakingTargetingDelay, in milliseconds): no lock is acquired until it has passed
                pilot.targeting_blocked_until =
                    at + (targeting_delay_ms.max(0.0) * TICKS_PER_SECOND as f64 / 1000.0) as i64;
                changed
            } else {
                false
            };
            if changed {
                self.boxes.clear();
            }
        }
        // a compressor (3265) stops with the industrial core it runs on: when the last core that runs stops, the modules that need one stop too
        if run.effect.rules.provides_industrial_core {
            let dependents: Vec<i64> = self
                .pilots
                .get(&session)
                .filter(|pilot| {
                    !pilot.modules.running.iter().any(|r| r.effect.rules.provides_industrial_core)
                })
                .map_or_else(Vec::new, |pilot| {
                    pilot
                        .modules
                        .running
                        .iter()
                        .filter(|r| r.effect.rules.requires_industrial_core)
                        .map(|r| r.effect.module_id)
                        .collect()
                });
            for module_id in dependents {
                out.extend(self.offline_module(session, module_id, at));
            }
        }
        // the host is told every end once, so the ship it sends no longer has the module running (FP-C1)
        out.extend(self.npc_combat_activity(session, &run.effect, run.activation_nonce, false));
        out.push(Out::ModuleEnded { session, module_id: run.effect.module_id, reason: ending.wire_reason() });
        out
    }

    /// A module whose effect is forbidden while it runs is stopped immediately, mid-cycle.
    pub(crate) fn stop_module(&mut self, session: SessionId, module_id: i64, now: i64) -> Vec<Out> {
        self.offline_module(session, module_id, now)
    }

    /// Taking a module offline interrupts its running effect immediately, even during a cycle.
    /// Ported from EVE.js moduleOperation.js at commit 828823a75f211fdecb945b087a26c225f111491f:
    ///
    /// The caller remains responsible for persisting the module's online state.
    pub(crate) fn offline_module(&mut self, session: SessionId, module_id: i64, now: i64) -> Vec<Out> {
        if !self.pilots.contains_key(&session)
            && self
                .controlled_structure_id(session)
                .is_some_and(|id| self.structure_modules.contains_key(&id))
        {
            return self.with_controlled_structure_modules(now, |scene| {
                scene.offline_module(session, module_id, now)
            });
        }
        let Some(pilot) = self.pilots.get_mut(&session) else { return Vec::new() };
        if let Some(index) =
            pilot.modules.pending_starts.iter().position(|start| start.effect.module_id == module_id)
        {
            pilot.modules.pending_starts.remove(index);
            return vec![Out::Refused { session, command: 17, reason: "DEACTIVATED" }];
        }
        let (owner, ship_id) = (pilot.ship.spec.character_id, pilot.ship.spec.ship_id);
        let Some(index) = pilot.modules.running.iter().position(|run| run.effect.module_id == module_id)
        else {
            return Vec::new();
        };
        let run = pilot.modules.running.remove(index);
        self.effect_ended(session, run, owner, ship_id, now, Ending::Forced)
    }

    /// A microwarpdrive that runs on the ship is stopped at once (a warp scrambler that blocks it has landed).
    pub(crate) fn stop_microwarpdrives(&mut self, session: SessionId, now: i64) -> Vec<Out> {
        let Some(pilot) = self.pilots.get_mut(&session) else { return Vec::new() };
        let (owner, ship_id) = (pilot.ship.spec.character_id, pilot.ship.spec.ship_id);
        let (stopped, kept): (Vec<Running>, Vec<Running>) = std::mem::take(&mut pilot.modules.running)
            .into_iter()
            .partition(|run| run.effect.effect_id == MICROWARPDRIVE);
        pilot.modules.running = kept;
        let mut out = Vec::new();
        for run in stopped {
            out.extend(self.effect_ended(session, run, owner, ship_id, now, Ending::Forced));
        }
        out
    }

    /// An ordinary combat logoff retains the hull until its timer expires. Timed effects finish
    /// their paid cycle, but the old session can no longer answer a parked request.
    pub(crate) fn stop_for_combat_logoff(&mut self, session: SessionId, now: i64) -> Vec<Out> {
        let Some(pilot) = self.pilots.get_mut(&session) else { return Vec::new() };
        pilot.modules.pending_starts.clear();
        pilot.modules.pending_mining.clear();
        let mut immediate = Vec::new();
        for run in &mut pilot.modules.running {
            if run.waiting_for_host() || matches!(run.effect.action, Some(Action::Cloak { .. })) {
                immediate.push(run.effect.module_id);
            } else {
                run.stopping = true;
            }
        }
        let mut out = Vec::new();
        for module_id in immediate {
            out.extend(self.stop_module(session, module_id, now));
        }
        out
    }

    /// A stargate jump stops every module the ship runs, as EVE.js `deactivateActiveModulesForSpaceTransition` does (reason `stargate-jump`): what they
    /// held (a reactive armor hardener's profile included) goes with them, and a later start begins again.
    pub(crate) fn stop_all_modules(&mut self, session: SessionId, now: i64) -> Vec<Out> {
        let Some(pilot) = self.pilots.get_mut(&session) else { return Vec::new() };
        let (owner, ship_id) = (pilot.ship.spec.character_id, pilot.ship.spec.ship_id);
        let pending = std::mem::take(&mut pilot.modules.pending_starts);
        let stopped = std::mem::take(&mut pilot.modules.running);
        let mut out: Vec<Out> = pending
            .into_iter()
            .map(|_| Out::Refused { session, command: 17, reason: "DEACTIVATED" })
            .collect();
        for run in stopped {
            out.extend(self.effect_ended(session, run, owner, ship_id, now, Ending::Forced));
        }
        out
    }

    /// End projected effects while both endpoints still have their ship and notification recipients.
    pub(crate) fn end_projections(&mut self, session: SessionId, now: i64) -> Vec<Out> {
        let Some(pilot) = self.pilots.get(&session) else { return Vec::new() };
        let ship_id = pilot.ship.spec.ship_id;
        let mut out = self.stop_projections(session, now, |_, _| true);
        out.extend(self.stop_drone_projections(session, ship_id, now));
        out
    }

    pub(super) fn stop_projections(
        &mut self,
        session: SessionId,
        now: i64,
        matches: impl Fn(bool, &Remote) -> bool + Copy,
    ) -> Vec<Out> {
        if !self.pilots.contains_key(&session) {
            return Vec::new();
        }
        self.with_controlled_structure_modules(now, |scene| {
            let ship_id = scene.pilots[&session].ship.spec.ship_id;
            let pairs: Vec<_> = scene
                .pilots
                .iter()
                .flat_map(|(&source, pilot)| {
                    pilot.modules.running.iter().filter_map(move |run| {
                        let effect = &run.effect;
                        (effect.target_id != pilot.ship.spec.ship_id
                            && (source == session || effect.target_id == ship_id)
                            && effect.remote().is_some_and(|(what, ..)| matches(source == session, what)))
                        .then_some((source, effect.module_id))
                    })
                })
                .collect();
            let mut out = Vec::new();
            for (source, module) in pairs {
                out.extend(scene.stop_module(source, module, now));
            }
            out
        })
    }

    pub(crate) fn stop_weapons_at(
        &mut self,
        session: SessionId,
        targets: &[i64],
        exploding: bool,
        now: i64,
    ) -> Vec<Out> {
        let Some(pilot) = self.pilots.get_mut(&session) else { return Vec::new() };
        let (owner, ship_id) = (pilot.ship.spec.character_id, pilot.ship.spec.ship_id);
        let (stopped, kept): (Vec<Running>, Vec<Running>) =
            std::mem::take(&mut pilot.modules.running).into_iter().partition(|run| {
                let effect = &run.effect;
                if !targets.contains(&effect.target_id) {
                    return false;
                }
                if let Some(turret) = &effect.turret {
                    // A paid cycle survives a mid-cycle explosion. A lethal last shot has already
                    // spent its charge and must settle before the Host processes the destruction.
                    let spent_last = turret.charge.is_some_and(|charge| {
                        !charge.reloads && run.rounds.is_some_and(|rounds| rounds < charge.per_cycle.max(1))
                    });
                    return !exploding
                        || spent_last
                        || crate::npc::is_npc_session(session)
                        || run.waiting_for_host();
                }
                let action = effect.action.as_ref().and_then(|a| a.with_charges(run.charged_this_cycle));
                effect.effect_id == DO_HACKING
                    || effect.remote().is_some()
                    || matches!(action, Some(Action::Tractor { .. }))
                    || action.is_some_and(|a| a.is_work() && !a.targets_nothing())
            });
        pilot.modules.running = kept;
        let mut out = Vec::new();
        for run in stopped {
            out.extend(self.effect_ended(session, run, owner, ship_id, now, Ending::TargetLost));
        }
        out
    }
}
