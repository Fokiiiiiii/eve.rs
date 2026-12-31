use super::*;

/// The host's answer to one drone work cycle (`DroneWorkResult`): the cycle it answers and what the host granted.
pub struct DroneWorkAnswer {
    pub target_id: i64,
    pub cycle_id: u64,
    pub accepted: bool,
    pub units_remaining: i64,
    pub complete: bool,
    pub depleted_units: i64,
}

#[derive(Debug)]
pub(crate) struct PendingDroneWork {
    pub(super) controller: SessionId,
    pub(super) target_id: i64,
    pub(super) cycle_id: u64,
    pub(super) command: u8,
}

impl Scene {
    pub(crate) fn awaits_drone_work(
        &self,
        controller: SessionId,
        drone_id: i64,
        target_id: i64,
        cycle_id: u64,
    ) -> bool {
        self.pending_drone_work.get(&drone_id).is_some_and(|pending| {
            pending.controller == controller && pending.target_id == target_id && pending.cycle_id == cycle_id
        })
    }

    pub(super) fn next_salvage_target(
        &self,
        controller: SessionId,
        session: SessionId,
        range: f64,
    ) -> Option<i64> {
        let ship = &self.pilots.get(&controller)?.ship;
        let corporation = i64::from(ship.spec.corporation_id);
        let assigned: std::collections::BTreeSet<_> = self
            .drones
            .iter()
            .filter_map(|(&other, ai)| {
                if let Task::Salvage { target } = ai.task
                    && other != session
                    && self.controller_of_drone(other) == Some(controller)
                {
                    return target;
                }
                None
            })
            .collect();
        self.wrecks
            .values()
            .filter(|wreck| {
                wreck.group_id == crate::wreck::WRECK_GROUP
                    && (wreck.rights.character_id == ship.spec.character_id
                        || (corporation > 0 && wreck.rights.corporation_id == corporation))
            })
            .filter_map(|wreck| {
                let distance = (crate::deployable::distance(ship.position, wreck.position)
                    - ship.spec.radius
                    - wreck.radius)
                    .max(0.0);
                (distance <= range).then_some((assigned.contains(&wreck.id), distance, wreck.id))
            })
            .min_by(|a, b| a.0.cmp(&b.0).then(a.1.total_cmp(&b.1)).then(a.2.cmp(&b.2)))
            .map(|(_, _, id)| id)
    }

    fn salvage_next_or_return(&mut self, session: SessionId, controller: SessionId, now: i64) -> Vec<Out> {
        let ai = &self.drones[&session];
        let next = ai
            .auto_salvage
            .then(|| self.next_salvage_target(controller, session, ai.work_control_range))
            .flatten();
        let ai = self.drones.get_mut(&session).expect("working drone");
        ai.follow = None;
        ai.work_ready_at = 0;
        ai.work_phase = DroneWorkPhase::ToTarget;
        if let Some(id) = next {
            ai.task = Task::Salvage { target: Some(id) };
            let range = ai.movement_range;
            let mut out = self.circle(session, id, range, 1.0, now);
            self.set_activity(session, APPROACHING);
            out.extend(self.told_state(session));
            out
        } else {
            ai.task = Task::Idle;
            self.go_home(session, IDLE, now)
        }
    }

    // Orbiting at full speed can keep the drone outside mining range indefinitely.
    pub(super) fn approach_asteroid(&mut self, session: SessionId, target: i64, now: i64) -> Vec<Out> {
        let mut out = self.follow(session, target, 0.0, now);
        self.set_activity(session, APPROACHING);
        out.extend(self.told_state(session));
        out
    }

    fn start_work_timer(&mut self, session: SessionId, now: i64) {
        let ai = self.drones.get_mut(&session).expect("working drone");
        let duration = (ai.work.cycle_ms * (crate::scene::TICKS_PER_SECOND / 1000) as f64).ceil() as i64;
        ai.work_phase = DroneWorkPhase::Cycling;
        ai.work_ready_at = now.saturating_add(duration.max(1));
    }

    pub(crate) fn advance_drones(&mut self, now: i64) -> Vec<Out> {
        if self.drones.is_empty() {
            return Vec::new();
        }
        let sessions: Vec<SessionId> = self.drones.keys().copied().collect();
        let mut out = Vec::new();
        for session in sessions {
            if !self.pilots.contains_key(&session) {
                self.drones.remove(&session);
                continue;
            }
            let Some(task) = self.drones.get(&session).map(|ai| ai.task) else { continue };
            if matches!(task, Task::AwaitingScoop { .. }) {
                continue;
            }
            let ship = &self.pilots[&session].ship;
            let Some(link) = ship.npc.as_ref().and_then(|npc| npc.drone.as_ref()) else { continue };
            if link.controller != 0 {
                let controller = self.pilots.get(&link.controller);
                let separated = link.kind == CompanionKind::Drone
                    && controller.is_some_and(|pilot| {
                        crate::visibility::grid_of(pilot.ship.position)
                            != crate::visibility::grid_of(ship.position)
                    });
                let home_id = if link.kind == CompanionKind::Fighter {
                    self.burst_source_id(link.controller)
                } else {
                    controller.map(|pilot| pilot.ship.spec.ship_id)
                };
                if separated || home_id != Some(link.controller_ship_id) {
                    if separated {
                        out.extend(self.halt(session, now));
                    }
                    out.extend(self.abandon(session, now));
                    continue;
                }
            }
            match task {
                Task::Home
                    if link.kind == CompanionKind::Drone
                        && self
                            .apart(session, link.controller)
                            .is_some_and(|gap| gap <= link.orbit_distance + 1.0) =>
                {
                    self.drones.get_mut(&session).unwrap().task = Task::Idle;
                    out.extend(self.fly_home(session, IDLE, now));
                }
                Task::Idle | Task::Home | Task::AwaitingScoop { .. } => {}
                Task::MineRepeatedly { target } => {
                    out.extend(self.advance_drone_work(session, target, 7, now))
                }
                Task::Salvage { target: Some(target) } => {
                    out.extend(self.advance_drone_work(session, target, 8, now))
                }
                Task::Salvage { target: None } => {}
                Task::Bay => out.extend(self.scoop_if_near(session, now)),
                Task::Engage { target } => out.extend(self.fight(session, target, now)),
            }
        }
        out
    }

    pub(super) fn advance_drone_work(
        &mut self,
        session: SessionId,
        target: i64,
        command: u8,
        now: i64,
    ) -> Vec<Out> {
        let Some(ai) = self.drones.get(&session) else { return Vec::new() };
        if self.pending_drone_work.contains_key(&self.ship_id_of(session)) {
            return Vec::new();
        }
        let Some(link) = self
            .pilots
            .get(&session)
            .and_then(|pilot| pilot.ship.npc.as_ref())
            .and_then(|npc| npc.drone.as_ref())
        else {
            return Vec::new();
        };
        let (controller, orbit_distance, cruise) =
            (link.controller, link.orbit_distance, link.cruise_fraction);
        let (phase, range, control_range) = (ai.work_phase, orbit_distance.max(0.0), ai.work_control_range);
        if command == 8 && !self.wrecks.contains_key(&target) {
            return self.salvage_next_or_return(session, controller, now);
        }
        match phase {
            DroneWorkPhase::ToTarget => {
                let distance = if command == 7 {
                    self.distance_to_asteroid(session, target, now)
                } else {
                    self.distance_to_wreck(session, target, now)
                };
                let Some(distance) = distance else {
                    if let Some(ai) = self.drones.get_mut(&session) {
                        ai.task = Task::Idle;
                    }
                    return self.go_home(session, IDLE, now);
                };
                if distance > range {
                    if command == 7 {
                        return Vec::new();
                    }
                    let mut out = self.circle(session, target, range, 1.0, now);
                    self.set_activity(session, APPROACHING);
                    out.extend(self.told_state(session));
                    return out;
                }
                self.start_work_timer(session, now);
                let mut out =
                    if command == 7 { self.circle(session, target, range, cruise, now) } else { Vec::new() };
                self.set_activity(session, if command == 7 { MINING } else { SALVAGING });
                out.extend(self.told_state(session));
                return out;
            }
            DroneWorkPhase::Cycling => {
                if now < self.drones[&session].work_ready_at {
                    return Vec::new();
                }
                let target_live = match command {
                    7 => self.asteroids.get(&target).is_some_and(|asteroid| asteroid.units_remaining > 0),
                    8 => self.wreck(target).is_some_and(|wreck| wreck.group_id == crate::wreck::WRECK_GROUP),
                    _ => false,
                };
                let control_distance = if command == 7 {
                    self.distance_to_asteroid(controller, target, now)
                } else {
                    self.distance_to_wreck(controller, target, now)
                };
                if !target_live || control_distance.is_none_or(|distance| distance > control_range) {
                    let depleted = command == 7
                        && self.asteroids.get(&target).is_some_and(|asteroid| asteroid.units_remaining <= 0);
                    if let Some(ai) = self.drones.get_mut(&session) {
                        ai.task = Task::Idle;
                        ai.follow = None;
                    }
                    let mut out = if depleted { self.remove_asteroid(target, true, now) } else { Vec::new() };
                    out.extend(self.go_home(session, IDLE, now));
                    return out;
                }
                if command == 7 {
                    self.drones.get_mut(&session).expect("working drone").work_phase =
                        DroneWorkPhase::Returning;
                    return self.approach_controller(session, now);
                }
            }
            DroneWorkPhase::Returning => {
                if self.apart(session, controller).is_none_or(|distance| distance > SCOOP_DISTANCE) {
                    return Vec::new();
                }
            }
        }
        let Some(pilot) = self.pilots.get(&controller) else { return Vec::new() };
        let (character_id, ship_id, solar_system_id) =
            (pilot.ship.spec.character_id, pilot.ship.spec.ship_id, self.solar_system_id());
        let drone_id = self.ship_id_of(session);
        let (profile, cycle_id) = {
            let ai = self.drones.get_mut(&session).expect("drone was found");
            // A process-wide ID keeps each Host inventory receipt unique.
            ai.work_cycle_id = crate::modules::next_work_cycle_id();
            (ai.work, ai.work_cycle_id)
        };
        self.pending_drone_work
            .insert(drone_id, PendingDroneWork { controller, target_id: target, cycle_id, command });
        vec![Out::DroneWorkCycle {
            session: controller,
            character_id,
            ship_id,
            solar_system_id,
            drone_id,
            target_id: target,
            cycle_id,
            command,
            mining_amount_m3: profile.mining_amount_m3,
            waste_multiplier: profile.waste_multiplier,
            waste_probability: profile.waste_probability,
            access_difficulty_bonus: profile.salvage_access_bonus,
            roll: self.rng.random(),
        }]
    }

    pub fn drone_work_result(
        &mut self,
        controller: SessionId,
        drone_id: i64,
        answer: DroneWorkAnswer,
        now: i64,
    ) -> Vec<Out> {
        let DroneWorkAnswer { target_id, cycle_id, accepted, units_remaining, complete, depleted_units } =
            answer;
        if !self.awaits_drone_work(controller, drone_id, target_id, cycle_id) {
            return Vec::new();
        }
        let pending = self.pending_drone_work.remove(&drone_id).expect("matched work receipt");
        let session = self
            .session_of(drone_id)
            .filter(|session| self.controller_of_drone(*session) == Some(controller))
            .filter(|session| {
                self.drones.get(session).is_some_and(|ai| {
                    ai.work_cycle_id == cycle_id
                        && match ai.task {
                            Task::MineRepeatedly { target } => pending.command == 7 && target == target_id,
                            Task::Salvage { target: Some(target) } => {
                                pending.command == 8 && target == target_id
                            }
                            _ => false,
                        }
                })
            });

        // The Host has already committed the grant. Update the object even when the drone is gone
        // or has a different order, and consume the receipt before publishing any changes.
        let accepted = accepted && units_remaining >= 0;
        let mut out = match pending.command {
            7 if accepted => self.apply_mining_stock(target_id, units_remaining, depleted_units, None, now),
            8 if accepted && complete => self.remove_wreck(target_id, 0, now),
            _ => Vec::new(),
        };

        let Some(session) = session else { return out };
        let ai = self.drones.get_mut(&session).expect("working drone");
        ai.work_cycle_id = 0;
        if pending.command == 8 && (complete && accepted || !self.wrecks.contains_key(&target_id)) {
            out.extend(self.salvage_next_or_return(session, controller, now));
        } else if !accepted
            || pending.command == 7
                && self.asteroids.get(&target_id).is_none_or(|asteroid| asteroid.units_remaining <= 0)
        {
            let ai = self.drones.get_mut(&session).expect("working drone");
            ai.task = Task::Idle;
            ai.follow = None;
            out.extend(self.go_home(session, IDLE, now));
        } else if pending.command == 7 {
            let ai = self.drones.get_mut(&session).expect("working drone");
            ai.work_phase = DroneWorkPhase::ToTarget;
            ai.work_ready_at = 0;
            out.extend(self.approach_asteroid(session, target_id, now));
        } else {
            self.start_work_timer(session, now);
        }
        out
    }

    /// A drone that is coming back to the bay is taken in once it is within reach of its controller.
    pub(super) fn scoop_if_near(&mut self, session: SessionId, now: i64) -> Vec<Out> {
        let Some(controller) = self.controller_of_drone(session) else { return Vec::new() };
        let fighter = self.is_fighter(session);
        let apart = if fighter {
            self.fighter_home_gap(session, controller)
        } else {
            self.apart(session, controller)
        };
        let Some(apart) = apart else { return Vec::new() };
        if !fighter {
            return if apart <= SCOOP_DISTANCE {
                self.request_scoop(session, controller, now)
            } else {
                Vec::new()
            };
        }
        if self.pilots[&session].flight.as_ref().is_some_and(|flight| !flight.is_coasting()) {
            return Vec::new();
        }
        if apart <= FIGHTER_RECOVERY_DISTANCE {
            return self.take_in(session, controller, now);
        }
        if apart > crate::warp::MINIMUM_WARP_DISTANCE {
            let destination = self
                .controlled_structure_id(controller)
                .and_then(|id| self.structure_body(id).map(|body| body.position))
                .or_else(|| self.pilots.get(&controller).map(|pilot| pilot.ship.position));
            if let Some(destination) = destination {
                let mut warp = self.warp_npc(session, destination, 0.0, 3.0, now);
                if warp.iter().any(|out| matches!(out, Out::Accepted { .. })) {
                    warp.retain(|out| !matches!(out, Out::Accepted { .. }));
                    return warp;
                }
            }
        }
        if !matches!(self.pilots[&session].ship.course, Course::Follow { .. }) {
            return self.approach_controller(session, now);
        }
        Vec::new()
    }

    pub(super) fn request_scoop(&mut self, session: SessionId, controller: SessionId, now: i64) -> Vec<Out> {
        self.drones.get_mut(&session).unwrap().task = Task::AwaitingScoop { controller };
        let pilot = &self.pilots[&session];
        vec![Out::DroneScooped {
            session: controller,
            drone_id: pilot.ship.spec.ship_id,
            condition: Self::condition_of(pilot, now),
        }]
    }

    pub(crate) fn scoop_pending(&self, session: SessionId) -> bool {
        self.drones.get(&session).is_some_and(|ai| matches!(ai.task, Task::AwaitingScoop { .. }))
    }

    pub(crate) fn scoop_pending_for(&self, session: SessionId, controller: SessionId) -> bool {
        self.drones.get(&session).is_some_and(
            |ai| matches!(ai.task, Task::AwaitingScoop { controller: pending } if pending == controller),
        )
    }

    pub(crate) fn finish_scoop(
        &mut self,
        controller: SessionId,
        session: SessionId,
        moved: bool,
        now: i64,
    ) -> Vec<Out> {
        let Some(ai) = self.drones.get_mut(&session) else { return Vec::new() };
        if ai.task != (Task::AwaitingScoop { controller }) {
            return Vec::new();
        }
        if moved {
            self.take_in(session, controller, now)
        } else {
            ai.task = Task::Idle;
            if !self.pilots.contains_key(&controller) {
                // its controller left the scene (a logoff) while the host was deciding: nobody is left to come home to
                self.abandon(session, now)
            } else if self.controller_of_drone(session) == Some(controller) {
                self.go_home(session, IDLE, now)
            } else {
                Vec::new()
            }
        }
    }

    /// Remove a committed drone or a landing fighter from its observers' views.
    pub(crate) fn take_in(&mut self, session: SessionId, controller: SessionId, now: i64) -> Vec<Out> {
        let fighter = self.is_fighter(session);
        let mut out = self.end_projections(session, now);
        let Some(pilot) = self.pilots.remove(&session) else { return Vec::new() };
        self.drones.remove(&session);
        let drone_id = pilot.ship.spec.ship_id;
        if fighter {
            out.push(Out::FighterLanded { session: controller, fighter_id: drone_id });
        }
        // the controller's drone list drops it with the ball, the others see only the ball go
        let stamp = self.next_stamp(now);
        let watchers = self.observers_of(session);
        if self.controlled_structure_id(controller).is_some() {
            self.clear_ship_from_views(session);
        } else {
            for other in self.pilots.values_mut() {
                other.sees.remove(&session);
            }
        }
        let shared_remove = (watchers.len() > 1
            && watchers.iter().filter(|&&watcher| fighter || watcher != controller).take(2).count() == 2)
            .then(|| {
                crate::scene::NotifyArgs::shared(payload::destiny_update(
                    vec![payload::remove_ships(stamp, [drone_id])],
                    false,
                ))
            });
        for watcher in watchers {
            if (fighter || watcher != controller)
                && let Some(shared) = &shared_remove
            {
                out.push(Self::shared_update(watcher, shared));
                continue;
            }
            let mut actions = Vec::new();
            if watcher == controller && !fighter {
                actions.push(payload::action(
                    stamp,
                    "OnDroneStateChange",
                    [
                        id(drone_id),
                        Value::None,
                        Value::None,
                        Value::None,
                        Value::None,
                        Value::None,
                        Value::None,
                    ],
                ));
            }
            actions.push(payload::remove_ships(stamp, [drone_id]));
            out.push(Self::update(watcher, actions));
        }
        out
    }
}
