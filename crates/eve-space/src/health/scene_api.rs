use super::*;

impl Scene {
    /// The current remaining EHP for a pilot's ship, including the same active CRAB resistance
    /// multiplier used by the damage path. This is a local health metric, not Fancy telemetry.
    pub(crate) fn remaining_effective_hp_at(
        &self,
        session: SessionId,
        now: i64,
    ) -> super::RemainingEffectiveHp {
        let Some(pilot) = self.pilots.get(&session) else {
            return super::RemainingEffectiveHp::Unknown(super::EffectiveHpUnknown::NoShip);
        };
        let multiplier = if self.link_effects_active(session, now) {
            1.0 - crate::deployable::CRAB_LINK_RESISTANCE_BONUS
        } else {
            1.0
        };
        let penalty = if crate::npc::is_npc_session(session) { 0.0 } else { self.incursion_penalty };
        pilot.ship.health.effective_hp_with_penalty(now, multiplier, penalty)
    }

    /// The pilot is told which of its ship's attributes changed (one notification for all of them), or nothing when none did.
    pub(crate) fn health_told(
        session: SessionId,
        owner: i64,
        ship: i64,
        when: i64,
        changes: &[(i32, f64, f64)],
    ) -> Option<Out> {
        if changes.is_empty() {
            return None;
        }
        let lines: Vec<Value> = changes
            .iter()
            .map(|&(attribute, new, old)| {
                // Dogma health values are reals on the V24 wire even when a
                // repair lands exactly on zero or a whole-number capacity.
                attribute_change(owner, ship, attribute, when, real(new), real(old))
            })
            .collect();
        Some(Self::dogma_notify(session, "OnModuleAttributeChanges", vec![Value::List(lines)]))
    }

    /// What a pilot's ship has taken, and how full its capacitor is, at `now`.
    pub(crate) fn condition_of(pilot: &Pilot, now: i64) -> Condition {
        Condition {
            charge: pilot.modules.capacitor.as_ref().map_or(1.0, |c| c.ratio_at(now)),
            ..pilot.ship.health.condition_at(now)
        }
    }

    /// Each eligible piloted ship takes one hit, including where cache blast radii overlap.
    pub(crate) fn ghost_explosion(
        &mut self,
        positions: &[[f64; 3]],
        now: i64,
    ) -> (Vec<Out>, Vec<(i64, Condition)>) {
        let mut out = Vec::new();
        let mut survivors = Vec::new();
        for session in self.player_sessions() {
            let Some(pilot) = self.pilots.get(&session) else { continue };
            let ship = &pilot.ship;
            if self.unpiloted.contains_key(&ship.spec.ship_id)
                || pilot.flight.as_ref().is_some_and(|flight| flight.is_in_warp_mode())
                || !positions.iter().any(|&[x, y, z]| {
                    (ship.position.x - x).powi(2)
                        + (ship.position.y - y).powi(2)
                        + (ship.position.z - z).powi(2)
                        <= 10_000.0_f64.powi(2)
                })
            {
                continue;
            }
            let explosive = 6_000.0 + (self.rng.random() * 6_001.0).floor();
            let ship_id = ship.spec.ship_id;
            let (changes, applied) = self.damage(ship_id, [0.0, 0.0, 0.0, explosive], now);
            out.extend(changes);
            if let Some(hit) = applied {
                if hit.destroyed {
                    out.extend(self.destroy(session, None, now));
                } else if let Some(pilot) = self.pilots.get(&session) {
                    survivors.push((ship_id, Self::condition_of(pilot, now)));
                }
            }
        }
        (out, survivors)
    }

    /// A hit of `raw` damage lands on the ship `ship_id` at `now`: its layers take it, the pilot is told the attributes that changed and everyone who
    /// can see the ship, has it locked or flies it is told its damage state. What the hit did comes back (None when the ship is not here or has
    /// nothing to hurt).
    pub fn damage(&mut self, ship_id: i64, raw: Damage, now: i64) -> (Vec<Out>, Option<Applied>) {
        self.damage_through(ship_id, raw, now, true)
    }

    /// `damage` for a damage-over-time tick: the layers take the damage as it is, whatever their resistances (`Health::apply_unresisted`).
    pub(crate) fn damage_unresisted(
        &mut self,
        ship_id: i64,
        raw: Damage,
        now: i64,
    ) -> (Vec<Out>, Option<Applied>) {
        self.damage_through(ship_id, raw, now, false)
    }

    /// An already-resolved damage amount lands as a scalar, with no inferred type distribution.
    pub(crate) fn damage_resolved(
        &mut self,
        ship_id: i64,
        amount: f64,
        now: i64,
    ) -> (Vec<Out>, Option<Applied>) {
        if self.is_tethered(ship_id, now) {
            return (Vec::new(), None);
        }
        let Some(session) = self
            .pilots
            .iter()
            .find(|(_, pilot)| pilot.ship.spec.ship_id == ship_id)
            .map(|(session, _)| *session)
        else {
            return (Vec::new(), None);
        };
        if self.pilots[&session].editor_protection.is_some_and(|(_, until)| now < until) {
            return (Vec::new(), None);
        }
        if self.pilots[&session].objective.is_some_and(|role| {
            !matches!(
                role,
                crate::scene::Objective::Aid
                    | crate::scene::Objective::Signal
                    | crate::scene::Objective::Traffic
                    | crate::scene::Objective::Fleeing
            )
        }) || self.scoop_pending(session)
        {
            return (Vec::new(), None);
        }
        if self.pilots[&session].ship.turbo_shield.is_some() {
            return self.damage_unresisted(ship_id, [amount, 0.0, 0.0, 0.0], now);
        }
        let resistance_bonus = self.link_effects_active(session, now);
        let pilot = self.pilots.get_mut(&session).expect("the pilot is in the scene");
        let owner = pilot.ship.spec.character_id;
        let amount = if resistance_bonus {
            amount * (1.0 - crate::deployable::CRAB_LINK_RESISTANCE_BONUS)
        } else {
            amount
        };
        let Some(applied) = pilot.ship.health.apply_resolved_amount(now, amount) else {
            return (Vec::new(), None);
        };
        let mut out: Vec<Out> = Self::health_told(session, owner, ship_id, now, &applied.attribute_changes())
            .into_iter()
            .collect();
        if applied.changed && pilot.objective.is_some() {
            out.push(self.objective_change(session, 0, 0.0, now));
        }
        if applied.changed
            && let Some(brains) = self.brains.as_mut()
        {
            brains.damage_changed(ship_id);
        }
        if applied.changed
            && let Some(subject) = self.subject(ship_id, now)
        {
            out.extend(self.announce_damage_state(&subject, now));
        }
        if !applied.destroyed {
            out.extend(self.tell_squadron_size(session, now));
        }
        (out, Some(applied))
    }

    pub(crate) fn set_turbo_shield(
        &mut self,
        session: SessionId,
        phase: crate::ship::TurboShield,
        now: i64,
    ) -> Vec<Out> {
        let stamp = self.next_stamp(now);
        let Some(pilot) = self.pilots.get_mut(&session) else { return Vec::new() };
        pilot.ship.turbo_shield = Some(phase);
        let change = crate::payload::ship_slim_item_change(stamp, &pilot.ship);
        self.tell_all(session, vec![change])
    }

    fn damage_through(
        &mut self,
        ship_id: i64,
        raw: Damage,
        now: i64,
        resisted: bool,
    ) -> (Vec<Out>, Option<Applied>) {
        if self.is_tethered(ship_id, now) {
            return (Vec::new(), None);
        }
        let Some(session) = self.pilots.iter().find(|(_, p)| p.ship.spec.ship_id == ship_id).map(|(s, _)| *s)
        else {
            return (Vec::new(), None);
        };
        if self.pilots.get(&session).is_some_and(|pilot| {
            pilot.ship.spec.group_id == crate::pochven_population::EMPIRE_SENTRY_GROUP_ID
        }) {
            return (Vec::new(), None);
        }
        if self.pilots[&session].editor_protection.is_some_and(|(_, until)| now < until) {
            return (Vec::new(), None);
        }
        if self.pilots[&session].objective.is_some_and(|role| {
            !matches!(
                role,
                crate::scene::Objective::Aid
                    | crate::scene::Objective::Signal
                    | crate::scene::Objective::Traffic
                    | crate::scene::Objective::Fleeing
            )
        }) || self.scoop_pending(session)
        {
            return (Vec::new(), None);
        }
        let penalty =
            if resisted && !crate::npc::is_npc_session(session) { self.incursion_penalty } else { 0.0 };
        let resistance_bonus = resisted && self.link_effects_active(session, now);
        let pilot = self.pilots.get_mut(&session).expect("the pilot is in the scene");
        let owner = pilot.ship.spec.character_id;
        use crate::ship::TurboShield;
        if matches!(pilot.ship.turbo_shield, Some(TurboShield::Invulnerable(_))) {
            return (Vec::new(), None);
        }
        let overcharged =
            (pilot.ship.turbo_shield == Some(TurboShield::Active)).then(|| pilot.ship.health.clone());
        let applied = if resistance_bonus || penalty > 0.0 {
            pilot.ship.health.apply_with_resistance_bonus(
                now,
                raw,
                if resistance_bonus { crate::deployable::CRAB_LINK_RESISTANCE_BONUS } else { 0.0 },
                penalty,
            )
        } else if resisted {
            pilot.ship.health.apply(now, raw)
        } else {
            pilot.ship.health.apply_unresisted(now, raw)
        };
        let Some(mut applied) = applied else { return (Vec::new(), None) };
        let overload = overcharged.is_some() && applied.before.shield > 0.0 && applied.after.shield <= 0.0;
        if let Some(mut original) = overcharged.filter(|_| overload) {
            original.repair(now, crate::health::Layer::Shield, pilot.ship.spec.vitals.shield_capacity);
            pilot.ship.health = original;
            applied.after = pilot.ship.health.layers_at(now);
            applied.taken.armor = 0.0;
            applied.taken.structure = 0.0;
            applied.armor_damage.1 = applied.armor_damage.0;
            applied.destroyed = false;
        }
        let mut out: Vec<Out> = Self::health_told(session, owner, ship_id, now, &applied.attribute_changes())
            .into_iter()
            .collect();
        if applied.changed && pilot.objective.is_some() {
            out.push(self.objective_change(session, 0, 0.0, now));
        }
        if applied.changed
            && let Some(brains) = self.brains.as_mut()
        {
            brains.damage_changed(ship_id);
        }
        if applied.changed
            && let Some(subject) = self.subject(ship_id, now)
        {
            out.extend(self.announce_damage_state(&subject, now));
        }
        if overload {
            out.extend(self.set_turbo_shield(
                session,
                TurboShield::Invulnerable(now + 3 * TICKS_PER_SECOND),
                now,
            ));
        }
        // a squadron that lost members is told its size (one with none left is destroyed, and told so)
        if !applied.destroyed {
            out.extend(self.tell_squadron_size(session, now));
        }
        (out, Some(applied))
    }

    /// `amount` points are given back to a layer of the ship `ship_id` at `now` (a repairer, a booster, a remote repairer): the pilot is told the attributes that
    /// changed and everyone who can see the ship, has it locked or flies it is told its damage state when it changed. Nothing is told when nothing was
    /// mended (the layer is whole, or the ship is not here).
    pub(crate) fn mend(&mut self, ship_id: i64, layer: Layer, amount: f64, now: i64) -> Vec<Out> {
        self.mend_by(0, ship_id, layer, amount, now)
    }

    pub(crate) fn mend_by(
        &mut self,
        source: SessionId,
        ship_id: i64,
        layer: Layer,
        amount: f64,
        now: i64,
    ) -> Vec<Out> {
        let Some(session) = self.session_of(ship_id) else { return Vec::new() };
        let pilot = self.pilots.get_mut(&session).expect("the pilot is in the scene");
        if let Some(role) = pilot.objective
            && (role != crate::scene::Objective::Aid || layer == Layer::Structure)
        {
            return Vec::new();
        }
        let owner = pilot.ship.spec.character_id;
        let Some(applied) = pilot.ship.health.repair(now, layer, amount) else { return Vec::new() };
        let mut out: Vec<Out> = Self::health_told(session, owner, ship_id, now, &applied.attribute_changes())
            .into_iter()
            .collect();
        if applied.changed
            && (pilot.objective.is_some()
                || (source != 0 && source != session && !crate::npc::is_npc_session(session)))
        {
            // Project and objective accounting credits only the HP retained by the
            // authoritative condition, not the pre-rounding client attribute value.
            let retained = pilot.ship.health.layers_at(now);
            let restored = match layer {
                Layer::Armor => retained.armor - applied.before.armor,
                Layer::Shield => retained.shield - applied.before.shield,
                Layer::Structure => 0.0,
            };
            if restored > 0.0 {
                let ordinary = pilot.objective.is_none();
                let mut change = self.objective_change(session, self.combat_owner(source), restored, now);
                if ordinary && let Out::ServiceNotify { method, args, .. } = &mut change {
                    *method =
                        if layer == Layer::Armor { "RemoteArmorRepaired" } else { "RemoteShieldBoosted" };
                    // incursionParticipation.js: both ships must be in the room at the effect.
                    if let Some(helper) = self.pilots.get(&source)
                        && let Some(room) = self.deployables.values().find(|body| {
                            body.role == crate::deployable::Role::DeadspacePocket
                                && crate::deployable::distance(body.position, helper.ship.position)
                                    <= 250_000.0
                                && crate::deployable::distance(
                                    body.position,
                                    self.pilots[&session].ship.position,
                                ) <= 250_000.0
                        })
                    {
                        args.push(crate::wire::id(room.id));
                    }
                }
                out.push(change);
            }
        }
        if applied.changed
            && let Some(subject) = self.subject(ship_id, now)
        {
            out.extend(self.announce_damage_state(&subject, now));
        }
        out
    }

    /// Sent to the Host only, even when the objective has no player observers.
    pub(crate) fn objective_change(&self, target: SessionId, owner: i64, amount: f64, now: i64) -> Out {
        use crate::wire::{id, int};
        let ship = &self.pilots[&target].ship;
        let health = ship.health.condition_at(now);
        Out::ServiceNotify {
            session: target,
            service: "homefront",
            method: "ObjectiveChanged",
            args: vec![
                int(i64::from(self.solar_system_id())),
                id(ship.spec.ship_id),
                id(owner),
                real(amount),
                id(now),
                real(health.damage),
                real(health.armor_damage),
                real(health.shield_charge),
            ],
        }
    }

    /// The host asks for the ship to be mended (`Heal`, command 18): full shield, armor, hull and capacitor. The pilot is told the attributes that
    /// changed and the capacitor, those who can see the ship are told its damage state when it changed, and the command is answered last.
    pub fn heal(&mut self, session: SessionId, now: i64) -> Vec<Out> {
        const CODE: u8 = 18;
        let Some(pilot) = self.pilots.get_mut(&session) else {
            return vec![Out::Refused { session, command: CODE, reason: "NO_SHIP_IN_SPACE" }];
        };
        let (owner, ship_id) = (pilot.ship.spec.character_id, pilot.ship.spec.ship_id);
        let mended = pilot.ship.health.restore(now);
        let (before, after) = pilot.modules.capacitor.as_mut().map_or((0.0, 0.0), |c| c.refill(now));
        let mut out: Vec<Out> = Self::health_told(session, owner, ship_id, now, &mended.attribute_changes())
            .into_iter()
            .collect();
        if after > 0.0 {
            out.push(Self::charge_told(session, owner, ship_id, now, after, before));
        }
        if mended.changed
            && let Some(subject) = self.subject(ship_id, now)
        {
            out.extend(self.announce_damage_state(&subject, now));
        }
        out.push(Out::Accepted { session, command: CODE, at: now });
        out
    }

    /// The host asks what the ship has taken (`GetCondition`, command 19).
    pub fn condition(&mut self, session: SessionId, now: i64) -> Vec<Out> {
        const CODE: u8 = 19;
        if let Some(structure_id) = self.controlled_structure_id(session) {
            return match self
                .structure_body(structure_id)
                .and_then(|_| self.structure_health.get(&structure_id))
            {
                Some(health) => {
                    let Some(modules) = self.structure_modules.get(&structure_id) else {
                        return vec![Out::Refused {
                            session,
                            command: CODE,
                            reason: "STRUCTURE_SPEC_NOT_READY",
                        }];
                    };
                    let mut condition = health.condition_at(now);
                    condition.charge =
                        modules.modules.capacitor.as_ref().map_or(1.0, |capacitor| capacitor.ratio_at(now));
                    vec![Out::Condition { session, command: CODE, condition }]
                }
                None => vec![Out::Refused { session, command: CODE, reason: "STRUCTURE_NOT_FOUND" }],
            };
        }
        match self.pilots.get(&session) {
            Some(pilot) => {
                vec![Out::Condition { session, command: CODE, condition: Self::condition_of(pilot, now) }]
            }
            None => vec![Out::Refused { session, command: CODE, reason: "NO_SHIP_IN_SPACE" }],
        }
    }

    /// The shield's charge is told: now, and a tenth of a second before; the next time is half a second on while the shield is below full.
    pub(crate) fn tell_shield(&mut self, session: SessionId, at: i64) -> Vec<Out> {
        let Some(pilot) = self.pilots.get_mut(&session) else { return Vec::new() };
        let (owner, ship_id) = (pilot.ship.spec.character_id, pilot.ship.spec.ship_id);
        let health = &mut pilot.ship.health;
        let told = health.shield_told(at);
        health.next_sample = if health.shield_sampling_done(at) { None } else { Some(at + SAMPLE_EVERY) };
        told.into_iter()
            .filter_map(|(new, old)| {
                Self::health_told(session, owner, ship_id, at, &[(SHIELD_CHARGE, new, old)])
            })
            .collect()
    }
}
