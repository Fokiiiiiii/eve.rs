use super::*;

impl Scene {
    pub fn set_heat_profile(
        &mut self,
        session: SessionId,
        mut profile: HeatProfile,
        now: i64,
    ) -> Result<Vec<Out>, HeatError> {
        let pilot = self.pilots.get_mut(&session).ok_or(HeatError::UnknownPilot)?;
        validate_heat_profile(&pilot.ship.spec, &profile)?;
        if pilot.heat.profile.is_none() {
            pilot.heat.levels = profile.initial_rack_heat;
        }

        let mut modules = BTreeMap::new();
        for mut module in std::mem::take(&mut profile.modules) {
            let module_id = module.module_id;
            let previous = pilot.heat.modules.get(&module_id);
            let stored_damage_hp = module.damage_hp;
            let repaired_stored_damage_hp =
                previous.map_or(0.0, |old| old.repaired_stored_damage_hp.min(stored_damage_hp));
            if let Some(old) = previous {
                let before = old.stored_damage_hp - old.repaired_stored_damage_hp;
                let after = stored_damage_hp - repaired_stored_damage_hp;
                // The host saves heat damage already applied here. A repair reduces the acknowledged damage.
                module.damage_hp = if after >= before {
                    old.profile.damage_hp.max(after)
                } else {
                    old.profile.damage_hp + (after - before)
                }
                .clamp(0.0, module.structure_hp);
            }
            let keep_overheat = module.overload_effect_id > 0
                && module.online
                && module.damage_hp < module.structure_hp
                && previous.is_some_and(|old| {
                    old.profile.overload_effect_id == module.overload_effect_id
                        && module.damage_hp >= old.profile.damage_hp
                });
            let runtime = HeatModuleRuntime {
                profile: module,
                stored_damage_hp,
                repaired_stored_damage_hp,
                overload_started_at: previous
                    .filter(|_| keep_overheat)
                    .and_then(|old| old.overload_started_at),
                pending_overload: previous.filter(|_| keep_overheat).and_then(|old| old.pending_overload),
                cycle_start: previous.and_then(|old| old.cycle_start),
                next_cycle_at: previous.and_then(|old| old.next_cycle_at),
                completed_cycles: previous.map_or(0, |old| old.completed_cycles),
                reported_source: previous.and_then(|old| old.reported_source),
                was_running: previous.is_some_and(|old| old.was_running),
            };
            modules.insert(module_id, runtime);
        }

        let mut out = Vec::new();
        for (module_id, old) in &mut pilot.heat.modules {
            if modules.get(module_id).is_none_or(|new| {
                old.overload_started_at != new.overload_started_at
                    || old.pending_overload != new.pending_overload
            }) {
                out.extend(old.clear_overheat(session, &pilot.ship.spec, now));
            }
        }

        pilot.heat.profile = Some(profile);
        pilot.heat.modules = modules;
        pilot.heat.updated_at.get_or_insert(now);
        pilot.heat.force_notify |= pilot.heat.levels != pilot.heat.notified_levels;
        Ok(out)
    }

    /// Request module overheat. A running module applies the change at its next cycle boundary;
    /// an idle module can be primed for its first cycle.
    pub fn set_module_overheat(
        &mut self,
        session: SessionId,
        module_id: i64,
        active: bool,
        now: i64,
    ) -> Result<Vec<Out>, HeatError> {
        let pilot = self.pilots.get_mut(&session).ok_or(HeatError::UnknownPilot)?;
        let profile = pilot.heat.profile.as_ref().ok_or(HeatError::ProfileNotConfigured)?;
        let runtime = pilot.heat.modules.get_mut(&module_id).ok_or(HeatError::UnknownModule)?;
        if active && profile.thermodynamics_level == 0 {
            return Err(HeatError::ThermodynamicsRequired);
        }
        if runtime.profile.overload_effect_id == 0 {
            return Err(HeatError::ModuleNotOverloadable);
        }
        if active && runtime.profile.damage_hp >= runtime.profile.structure_hp {
            return Ok(vec![runtime.set_overload(session, &pilot.ship.spec, now, true, false)]);
        }
        if active && !runtime.profile.online {
            return Err(HeatError::ModuleOffline);
        }

        let cycling = pilot.modules.running_effects().any(|(effect, _)| effect.module_id == module_id);
        pilot.heat.force_notify = true;
        if cycling && runtime.overloaded() != active {
            runtime.pending_overload = Some(active);
            return Ok(Vec::new());
        }

        // Acknowledgement also clears Godma's pending flag for a repeated or reversed order.
        let mut out = Vec::new();
        if !active && runtime.pending_overload == Some(true) {
            out.push(runtime.set_overload(session, &pilot.ship.spec, now, true, false));
        } else if active && runtime.pending_overload == Some(false) {
            out.push(runtime.set_overload(session, &pilot.ship.spec, now, false, true));
        }
        runtime.pending_overload = None;
        out.push(runtime.set_overload(session, &pilot.ship.spec, now, active, active));
        Ok(out)
    }

    /// Request overheat for all overloadable modules in one rack.
    pub fn set_rack_overheat(
        &mut self,
        session: SessionId,
        rack: HeatRack,
        active: bool,
        now: i64,
    ) -> Result<(Vec<i64>, Vec<Out>), HeatError> {
        let pilot = self.pilots.get(&session).ok_or(HeatError::UnknownPilot)?;
        if pilot.heat.profile.is_none() {
            return Err(HeatError::ProfileNotConfigured);
        }
        let module_ids: Vec<i64> = pilot
            .heat
            .modules
            .iter()
            .filter_map(|(module_id, module)| {
                let in_rack = heat_rack_slot(module.profile.flag).is_some_and(|(which, _)| which == rack);
                let eligible = module.profile.overload_effect_id > 0 && module.profile.online;
                (in_rack && eligible).then_some(*module_id)
            })
            .collect();

        let mut out = Vec::new();
        for module_id in &module_ids {
            out.extend(self.set_module_overheat(session, *module_id, active, now)?);
        }
        Ok((module_ids, out))
    }

    pub(crate) fn offline_overheat(&mut self, session: SessionId, module_id: i64, now: i64) -> Vec<Out> {
        let Some(pilot) = self.pilots.get_mut(&session) else { return Vec::new() };
        let Some(module) = pilot.heat.modules.get_mut(&module_id) else { return Vec::new() };
        module.profile.online = false;
        module.clear_overheat(session, &pilot.ship.spec, now).into_iter().collect()
    }

    pub(crate) fn replay_overheat(&self, session: SessionId, now: i64) -> Vec<Out> {
        let Some(pilot) = self.pilots.get(&session) else { return Vec::new() };
        pilot
            .heat
            .modules
            .values()
            .filter_map(|module| {
                module
                    .overload_started_at
                    .map(|started| module.overload_told(session, &pilot.ship.spec, now, true, true, started))
            })
            .collect()
    }

    /// The current rack heat, in Dogma heat units (normally 0 through 100).
    pub fn rack_heat_level(&self, session: SessionId, rack: HeatRack) -> Option<f64> {
        let pilot = self.pilots.get(&session)?;
        pilot.heat.profile.as_ref()?;
        Some(pilot.heat.levels[rack.index()])
    }

    pub(super) fn prepare_overheating(&mut self, now: i64) -> HeatSettlement {
        let sessions: Vec<SessionId> = self.pilots.keys().copied().collect();
        let mut settlement = HeatSettlement::default();
        for session in sessions {
            let Some(pilot) = self.pilots.get_mut(&session) else { continue };
            let mut one = prepare_pilot_heat(pilot, session, now);
            settlement.attempts.append(&mut one.attempts);
            settlement.notifications.append(&mut one.notifications);
            settlement.effects.append(&mut one.effects);
        }
        settlement
    }

    /// Apply the completed-cycle rolls after module actions, notify Dogma, then stop burned-out modules.
    pub(super) fn apply_overheating(&mut self, mut settlement: HeatSettlement, now: i64) -> Vec<Out> {
        let mut changes = BTreeMap::<SessionId, Vec<Value>>::new();
        for (session, args) in settlement.notifications.drain(..) {
            changes.entry(session).or_default().extend(args);
        }
        let mut burned = BTreeSet::<(SessionId, i64)>::new();

        for attempt in settlement.attempts {
            for (module_id, chance) in attempt.targets {
                let eligible = self.pilots.get(&attempt.session).is_some_and(|pilot| {
                    let source_alive = pilot
                        .heat
                        .modules
                        .get(&attempt.source_module_id)
                        .is_some_and(|source| source.profile.damage_hp < source.profile.structure_hp);
                    let target_alive = pilot.heat.modules.get(&module_id).is_some_and(|target| {
                        !target.profile.heat_immune && target.profile.damage_hp < target.profile.structure_hp
                    });
                    source_alive && target_alive && chance > 0.0
                });
                if !eligible {
                    continue;
                }
                if self.rng.random() >= chance {
                    continue;
                }

                let Some(pilot) = self.pilots.get_mut(&attempt.session) else { continue };
                let Some(target) = pilot.heat.modules.get_mut(&module_id) else { continue };
                let previous = target.profile.damage_hp;
                let (next, burned_out) =
                    heat_damage_after(previous, target.profile.structure_hp, attempt.damage_hp);
                if next <= previous {
                    continue;
                }
                target.profile.damage_hp = next;
                if burned_out {
                    target.profile.online = false;
                    settlement.effects.extend(target.clear_overheat(
                        attempt.session,
                        &pilot.ship.spec,
                        attempt.at,
                    ));
                    settlement.effects.extend(target.tell_heat_source(attempt.session, false));
                    burned.insert((attempt.session, module_id));
                }
                let line = crate::modules::attribute_change(
                    pilot.ship.spec.character_id,
                    module_id,
                    HEAT_ATTRIBUTE_ITEM_DAMAGE,
                    attempt.at,
                    real(next),
                    real(previous),
                );
                changes.entry(attempt.session).or_default().push(line);
            }
        }

        let mut told = Vec::new();
        for (session, lines) in changes {
            if !lines.is_empty() {
                told.push(Out::Notify {
                    session,
                    name: "OnModuleAttributeChanges",
                    id_type: "clientID",
                    args: vec![Value::List(lines)].into(),
                });
            }
        }

        told.append(&mut settlement.effects);
        for (session, module_id) in burned {
            told.extend(self.stop_module(session, module_id, now));
        }
        told
    }

    pub(super) fn next_heat_cycle_boundary(&self, now: i64) -> Option<i64> {
        self.pilots
            .values()
            .flat_map(|pilot| {
                pilot.modules.timed_cycle_effects().filter_map(move |(effect, cycle_start)| {
                    let module = pilot.heat.modules.get(&effect.module_id)?;
                    if !module.overloaded() && module.pending_overload.is_none() {
                        return None;
                    }
                    heat_duration_ticks(effect.duration_ms)
                        .and_then(|duration| cycle_start.checked_add(duration))
                })
            })
            .filter(|at| *at <= now)
            .min()
    }
}

impl Pilot {
    pub(crate) fn start_heat_source(&mut self, session: SessionId, module_id: i64) -> Option<Out> {
        let module = self.heat.modules.get_mut(&module_id)?;
        if !self.bound || !module.overloaded() {
            return None;
        }
        let cycling = self.modules.timed_cycle_effects().any(|(effect, _)| {
            effect.module_id == module_id && heat_duration_ticks(effect.duration_ms).is_some()
        });
        module.tell_heat_source(session, cycling)
    }
}

impl HeatModuleRuntime {
    pub(super) fn overloaded(&self) -> bool {
        self.overload_started_at.is_some()
    }

    fn heating_rack(&self) -> Option<HeatRack> {
        if !self.overloaded() || !self.profile.online || self.profile.damage_hp >= self.profile.structure_hp {
            return None;
        }
        heat_rack_slot(self.profile.flag).map(|(rack, _)| rack)
    }

    // The client attaches a modifier for each running heat source, independent of the overload toggle.
    pub(super) fn tell_heat_source(&mut self, session: SessionId, cycling: bool) -> Option<Out> {
        let rack = if cycling { self.heating_rack() } else { None };
        if rack == self.reported_source {
            return None;
        }
        let previous = std::mem::replace(&mut self.reported_source, rack);
        let args = vec![int(i64::from(rack.or(previous)?.attribute_id())), id(self.profile.module_id)];
        Some(if rack.is_some() {
            Scene::dogma_notify(session, "OnHeatAdded", args)
        } else {
            Scene::dogma_notify(session, "OnHeatRemoved", args)
        })
    }

    fn set_overload(
        &mut self,
        session: SessionId,
        ship: &ShipSpec,
        now: i64,
        start: bool,
        active: bool,
    ) -> Out {
        let started = self.overload_started_at.unwrap_or(now);
        self.overload_started_at = active.then_some(started);
        self.overload_told(session, ship, now, start, active, started)
    }

    fn overload_told(
        &self,
        session: SessionId,
        ship: &ShipSpec,
        now: i64,
        start: bool,
        active: bool,
        started: i64,
    ) -> Out {
        let effect_id = self.profile.overload_effect_id;
        Scene::ship_effect_told(
            session,
            self.profile.module_id,
            effect_id,
            now,
            start,
            active,
            tuple([
                id(self.profile.module_id),
                id(ship.character_id),
                id(ship.ship_id),
                Value::None,
                Value::None,
                tuple([]),
                int(i64::from(effect_id)),
                Value::None,
            ]),
            started,
            int(-1),
            int(-1),
            Value::None,
        )
    }

    fn settle_cycle_boundary(&mut self, session: SessionId, ship: &ShipSpec, now: i64) -> Option<Out> {
        let active = self.pending_overload.take()?;
        Some(self.set_overload(session, ship, now, active, active))
    }

    pub(crate) fn clear_overheat(&mut self, session: SessionId, ship: &ShipSpec, now: i64) -> Option<Out> {
        let pending_start = self.pending_overload.take() == Some(true);
        (self.overloaded() || pending_start)
            .then(|| self.set_overload(session, ship, now, pending_start, false))
    }
}

pub(super) fn heat_rack_slot(flag: i32) -> Option<(HeatRack, u8)> {
    match flag {
        27..=34 => Some((HeatRack::High, (flag - 27) as u8)),
        19..=26 => Some((HeatRack::Medium, (flag - 19) as u8)),
        11..=18 => Some((HeatRack::Low, (flag - 11) as u8)),
        _ => None,
    }
}

pub(super) fn validate_heat_profile(spec: &ShipSpec, profile: &HeatProfile) -> Result<(), HeatError> {
    if !profile.generation_multiplier.is_finite() || profile.generation_multiplier < 0.0 {
        return Err(HeatError::InvalidProfile("generation multiplier"));
    }
    if !profile.damage_multiplier.is_finite() || profile.damage_multiplier < 0.0 {
        return Err(HeatError::InvalidProfile("damage multiplier"));
    }
    if profile.thermodynamics_level > 5 {
        return Err(HeatError::InvalidProfile("Thermodynamics level"));
    }
    for rack in HeatRack::ALL {
        let index = rack.index();
        if !profile.capacity[index].is_finite() || profile.capacity[index] <= 0.0 {
            return Err(HeatError::InvalidProfile("rack capacity"));
        }
        if !profile.initial_rack_heat[index].is_finite()
            || !(0.0..=profile.capacity[index]).contains(&profile.initial_rack_heat[index])
        {
            return Err(HeatError::InvalidProfile("initial rack heat"));
        }
        if !profile.dissipation_rate[index].is_finite() || profile.dissipation_rate[index] < 0.0 {
            return Err(HeatError::InvalidProfile("rack dissipation rate"));
        }
        if !profile.attenuation[index].is_finite() || !(0.0..=1.0).contains(&profile.attenuation[index]) {
            return Err(HeatError::InvalidProfile("rack attenuation"));
        }
    }

    let mut module_ids = BTreeSet::new();
    let mut slot_flags = BTreeSet::new();
    for module in &profile.modules {
        if module.module_id <= 0 || !module_ids.insert(module.module_id) {
            return Err(HeatError::InvalidProfile("duplicate or invalid module id"));
        }
        if heat_rack_slot(module.flag).is_none() || !slot_flags.insert(module.flag) {
            return Err(HeatError::InvalidProfile("duplicate or invalid rack slot"));
        }
        if !spec.modules.iter().any(|fitted| fitted.item_id == module.module_id && fitted.flag == module.flag)
        {
            return Err(HeatError::InvalidProfile("module does not match ship fitting"));
        }
        if !module.structure_hp.is_finite() || module.structure_hp <= 0.0 {
            return Err(HeatError::InvalidProfile("module structure HP"));
        }
        if !module.damage_hp.is_finite() || !(0.0..=module.structure_hp).contains(&module.damage_hp) {
            return Err(HeatError::InvalidProfile("module damage"));
        }
        if !module.heat_damage_hp.is_finite() || module.heat_damage_hp < 0.0 {
            return Err(HeatError::InvalidProfile("module heat damage"));
        }
        if !module.heat_absorption_rate.is_finite() || module.heat_absorption_rate < 0.0 {
            return Err(HeatError::InvalidProfile("module heat absorption"));
        }
    }

    for fitted in &spec.modules {
        if heat_rack_slot(fitted.flag).is_some() && !module_ids.contains(&fitted.item_id) {
            return Err(HeatError::InvalidProfile("missing fitted module profile"));
        }
    }
    Ok(())
}

pub(super) fn heat_duration_ticks(duration_ms: f64) -> Option<i64> {
    if !duration_ms.is_finite() || duration_ms <= 0.0 {
        return None;
    }
    let ticks = duration_ms * (TICKS_PER_SECOND as f64 / 1_000.0);
    (ticks <= i64::MAX as f64).then_some((ticks as i64).max(1))
}

pub(super) fn heat_damage_after(previous: f64, structure_hp: f64, damage_hp: f64) -> (f64, bool) {
    if !previous.is_finite() || !structure_hp.is_finite() || structure_hp <= 0.0 || !damage_hp.is_finite() {
        return (previous.max(0.0), false);
    }
    let previous = previous.clamp(0.0, structure_hp);
    let next = (previous + damage_hp.max(0.0)).clamp(0.0, structure_hp);
    (next, next >= structure_hp - 1e-9)
}

pub(super) fn heat_damage_chance(heat: f64, capacity: f64, attenuation: f64, distance: u8) -> f64 {
    if !heat.is_finite() || !capacity.is_finite() || capacity <= 0.0 {
        return 0.0;
    }
    let fraction = (heat / capacity).clamp(0.0, 1.0);
    let falloff = attenuation.clamp(0.0, 1.0).powi(i32::from(distance));
    (fraction * falloff).clamp(0.0, 1.0)
}

pub(super) fn rack_heat_after(
    previous: f64,
    capacity: f64,
    incoming_rate: f64,
    generation_multiplier: f64,
    dissipation_rate: f64,
    delta_seconds: f64,
) -> f64 {
    if !capacity.is_finite() || capacity <= 0.0 || !delta_seconds.is_finite() || delta_seconds <= 0.0 {
        return previous.max(0.0);
    }
    let previous = previous.clamp(0.0, capacity);
    // CalculateHeat (heatAttribute.py:15-24) only clears residual heat during cooling.
    let next = if incoming_rate < 5e-8 {
        let cooled = previous * (-dissipation_rate * delta_seconds).exp();
        if cooled < 0.5 { 0.0 } else { cooled }
    } else {
        capacity - (capacity - previous) * (-(incoming_rate * generation_multiplier * delta_seconds)).exp()
    };
    next.clamp(0.0, capacity)
}

pub(super) fn prepare_pilot_heat(pilot: &mut Pilot, session: SessionId, now: i64) -> HeatSettlement {
    let mut settlement = HeatSettlement::default();
    if pilot.heat.profile.is_none() {
        return settlement;
    }

    let active: BTreeMap<i64, ActiveHeatCycle> = pilot
        .modules
        .timed_cycle_effects()
        .filter_map(|(effect, cycle_start)| {
            Some((
                effect.module_id,
                ActiveHeatCycle {
                    cycle_start,
                    duration_ticks: heat_duration_ticks(effect.duration_ms)?,
                    repeat: effect.cycle_limit().unwrap_or(0),
                },
            ))
        })
        .collect();
    let active_ids: BTreeSet<i64> = active.keys().copied().collect();

    for (module_id, runtime) in &mut pilot.heat.modules {
        if !active_ids.contains(module_id) {
            runtime.was_running = false;
            runtime.cycle_start = None;
            runtime.next_cycle_at = None;
            runtime.completed_cycles = 0;
            if runtime.pending_overload.is_some()
                && !pilot.modules.running_effects().any(|(effect, _)| effect.module_id == *module_id)
            {
                settlement.effects.extend(runtime.settle_cycle_boundary(session, &pilot.ship.spec, now));
            }
        }
    }

    for (module_id, cycle) in &active {
        let Some(runtime) = pilot.heat.modules.get_mut(module_id) else { continue };
        if !runtime.profile.online || runtime.profile.damage_hp >= runtime.profile.structure_hp {
            settlement.effects.extend(runtime.clear_overheat(session, &pilot.ship.spec, now));
            continue;
        }
        let start = cycle.cycle_start;
        if !runtime.was_running {
            runtime.was_running = true;
            runtime.cycle_start = Some(start);
            runtime.next_cycle_at = start.checked_add(cycle.duration_ticks);
            runtime.completed_cycles = 0;
        } else if runtime.cycle_start != Some(start) {
            runtime.cycle_start = Some(start);
            runtime.next_cycle_at = start.checked_add(cycle.duration_ticks);
        }
    }

    let mut cycling = active_ids;
    loop {
        let next = cycling
            .iter()
            .filter_map(|module_id| {
                pilot
                    .heat
                    .modules
                    .get(module_id)
                    .and_then(|runtime| runtime.next_cycle_at.map(|at| (at, *module_id)))
            })
            .filter(|(at, _)| *at <= now)
            .min();
        let Some((at, source_module_id)) = next else { break };

        advance_rack_heat(&mut pilot.heat, &cycling, at);
        let source_snapshot = pilot.heat.modules.get(&source_module_id).cloned();
        if let Some(source) = source_snapshot
            && source.overloaded()
            && source.profile.overload_effect_id > 0
            && source.profile.heat_damage_hp > 0.0
            && source.profile.damage_hp < source.profile.structure_hp
            && let Some((rack, source_slot)) = heat_rack_slot(source.profile.flag)
        {
            let profile = pilot.heat.profile.as_ref().expect("heat profile checked above");
            let damage_hp = source.profile.heat_damage_hp * profile.damage_multiplier;
            let index = rack.index();
            let heat = pilot.heat.levels[index];
            let capacity = profile.capacity[index];
            let attenuation = profile.attenuation[index];
            let mut candidates: Vec<(i32, i64, f64)> = pilot
                .heat
                .modules
                .iter()
                .filter_map(|(module_id, candidate)| {
                    if candidate.profile.heat_immune
                        || candidate.profile.damage_hp >= candidate.profile.structure_hp
                    {
                        return None;
                    }
                    let (candidate_rack, candidate_slot) = heat_rack_slot(candidate.profile.flag)?;
                    if candidate_rack != rack {
                        return None;
                    }
                    let distance = source_slot.abs_diff(candidate_slot);
                    let chance = heat_damage_chance(heat, capacity, attenuation, distance);
                    (chance > 0.0).then_some((candidate.profile.flag, *module_id, chance))
                })
                .collect();
            candidates.sort_by_key(|(flag, _, _)| *flag);
            if damage_hp > 0.0 {
                settlement.attempts.push(HeatDamageAttempt {
                    session,
                    source_module_id,
                    at,
                    damage_hp,
                    targets: candidates
                        .into_iter()
                        .map(|(_, module_id, chance)| (module_id, chance))
                        .collect(),
                });
            }
        }

        if let Some(runtime) = pilot.heat.modules.get_mut(&source_module_id) {
            runtime.completed_cycles = runtime.completed_cycles.saturating_add(1);
            runtime.cycle_start = Some(at);
            runtime.next_cycle_at = at.checked_add(active[&source_module_id].duration_ticks);
            settlement.effects.extend(runtime.settle_cycle_boundary(session, &pilot.ship.spec, at));
            if active[&source_module_id].repeat > 0
                && runtime.completed_cycles >= active[&source_module_id].repeat
            {
                runtime.was_running = false;
                runtime.cycle_start = None;
                runtime.next_cycle_at = None;
                cycling.remove(&source_module_id);
            }
        }
    }

    advance_rack_heat(&mut pilot.heat, &cycling, now);
    if pilot.bound {
        for module in pilot.heat.modules.values_mut() {
            settlement.effects.extend(module.tell_heat_source(session, module.was_running));
        }
    }
    let gauge_lines = heat_gauge_changes(pilot, session, now);
    if !gauge_lines.is_empty() {
        settlement.notifications.push((session, gauge_lines));
    }
    settlement
}

pub(super) fn advance_rack_heat(state: &mut HeatState, cycling: &BTreeSet<i64>, now: i64) {
    let Some(profile) = state.profile.as_ref() else { return };
    let Some(previous_at) = state.updated_at else {
        state.updated_at = Some(now);
        return;
    };
    if now <= previous_at {
        return;
    }
    state.updated_at = Some(now);
    let delta_seconds =
        (((now - previous_at) as f64) / TICKS_PER_SECOND as f64).min(HEAT_MAX_ADVANCE_SECONDS);

    let mut incoming = [0.0; 3];
    for module_id in cycling {
        let Some(module) = state.modules.get(module_id) else { continue };
        let Some(rack) = module.heating_rack() else { continue };
        incoming[rack.index()] += module.profile.heat_absorption_rate;
    }

    let generation = profile.generation_multiplier;
    let capacities = profile.capacity;
    let dissipation = profile.dissipation_rate;
    for rack in HeatRack::ALL {
        let index = rack.index();
        state.levels[index] = rack_heat_after(
            state.levels[index],
            capacities[index],
            incoming[index],
            generation,
            dissipation[index],
            delta_seconds,
        );
    }
}

pub(super) fn heat_gauge_changes(pilot: &mut Pilot, session: SessionId, now: i64) -> Vec<Value> {
    if !pilot.bound {
        return Vec::new();
    }
    let interval_due =
        pilot.heat.last_notify_at.is_none_or(|last| now.saturating_sub(last) >= HEAT_NOTIFY_INTERVAL);
    let force = pilot.heat.force_notify;
    let mut lines = Vec::new();
    for rack in HeatRack::ALL {
        let index = rack.index();
        let level = pilot.heat.levels[index];
        let notified = pilot.heat.notified_levels[index];
        let delta = (level - notified).abs();
        let due = force
            || (level <= 0.0 && notified > 0.0)
            || delta >= HEAT_NOTIFY_MIN_DELTA
            || (interval_due && delta >= HEAT_NOTIFY_INTERVAL_MIN_DELTA);
        if !due {
            continue;
        }
        pilot.heat.notified_levels[index] = level;
        lines.push(crate::modules::attribute_change(
            pilot.ship.spec.character_id,
            pilot.ship.spec.ship_id,
            rack.attribute_id(),
            now,
            real((level * 1_000.0).round() / 1_000.0),
            Value::None,
        ));
    }
    if !lines.is_empty() {
        pilot.heat.last_notify_at = Some(now);
    }
    pilot.heat.force_notify = false;
    let _ = session;
    lines
}
