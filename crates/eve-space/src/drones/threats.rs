use super::*;

impl Scene {
    /// Finds targets using the range passed with a drone command.
    pub(crate) fn opponents_of_with_range(
        &self,
        controller: SessionId,
        now: i64,
        control_range: f64,
    ) -> Vec<i64> {
        let control_range =
            if control_range.is_finite() { control_range.max(CONTROL_RANGE) } else { CONTROL_RANGE };
        let Some(controller_ship) = self.pilots.get(&controller).map(|pilot| pilot.ship.spec.ship_id) else {
            return Vec::new();
        };
        let distance = |session| {
            if !crate::npc::is_npc_session(session) || self.controller_of_drone(session).is_some() {
                return None;
            }
            self.apart(controller, session).filter(|apart| *apart <= control_range)
        };
        let mut recent = self.drone_threats.get(&controller).cloned().unwrap_or_default();
        recent.retain(|(_, at)| now - at <= THREAT_MEMORY);
        recent.sort_by_key(|(ship, at)| (std::cmp::Reverse(*at), *ship));

        let mine: std::collections::HashSet<_> =
            std::iter::once(controller_ship).chain(self.drones_of(controller)).collect();
        let mut locking = Vec::new();
        let mut near = Vec::new();
        for (&session, pilot) in self.pilots.range(crate::npc::NPC_SESSION_BASE..) {
            let Some(apart) = distance(session) else { continue };
            if pilot.targeting.targets().iter().any(|locked| mine.contains(locked)) {
                locking.push(pilot.ship.spec.ship_id);
            }
            near.push((apart, pilot.ship.spec.ship_id));
        }
        locking.sort_unstable();
        near.sort_by(|a, b| a.0.total_cmp(&b.0).then(a.1.cmp(&b.1)));

        // Priority is recent attackers, then ships holding locks, then nearest. Keep the first occurrence.
        let mut seen = std::collections::HashSet::with_capacity(near.len());
        recent
            .into_iter()
            .filter_map(|(ship, _)| self.session_of(ship).and_then(distance).map(|_| ship))
            .chain(locking)
            .chain(near.into_iter().map(|(_, ship)| ship))
            .filter(|ship| seen.insert(*ship))
            .collect()
    }

    pub(super) fn following_drones_by_ship(&self) -> std::collections::BTreeMap<i64, Vec<SessionId>> {
        let mut ships = std::collections::HashMap::new();
        for (&session, pilot) in &self.pilots {
            if !crate::npc::is_npc_session(session) {
                ships.entry(pilot.ship.spec.character_id).or_insert(pilot.ship.spec.ship_id);
            }
        }
        let mut following = std::collections::BTreeMap::<i64, Vec<SessionId>>::new();
        for (&drone, ai) in &self.drones {
            if let Some(ship) = ai.follow.and_then(|follow| ships.get(&follow.character_id())) {
                following.entry(*ship).or_default().push(drone);
            }
        }
        following
    }

    /// Idle drones take up the fight when the controller or a followed pilot is attacked.
    pub(crate) fn note_drone_threats(&mut self, now: i64) -> Vec<Out> {
        if self.drones.is_empty() || self.aggressions.is_empty() {
            return Vec::new();
        }
        let acts: Vec<(i64, i64)> =
            self.aggressions.iter().map(|a| (a.attacker_ship, a.target_ship)).collect();
        let followers_by_ship = self.following_drones_by_ship();
        let mut out = Vec::new();
        for (attacker, target) in acts {
            let mut followers = std::collections::BTreeMap::new();
            for ship in [attacker, target] {
                if let Some(drones) = followers_by_ship.get(&ship) {
                    for &drone in drones {
                        followers.entry(drone).or_insert(ship);
                    }
                }
            }
            let following: Vec<(SessionId, i64)> = followers
                .into_iter()
                .filter_map(|(drone, followed_ship)| {
                    let follow = self.drones.get(&drone)?.follow?;
                    let target_ship = match follow {
                        DroneFollow::Assist { .. } if attacker == followed_ship => target,
                        DroneFollow::Guard { .. } if target == followed_ship => attacker,
                        _ => return None,
                    };
                    let controller = self.controller_of_drone(drone)?;
                    let target_session = self.session_of(target_ship)?;
                    if target_session == controller
                        || self.controller_of_drone(target_session) == Some(controller)
                        || !self.valid_drone_target(drone, controller, target_session)
                    {
                        return None;
                    }
                    self.apart(controller, target_session)
                        .filter(|apart| *apart <= follow.control_range())?;
                    Some((drone, target_ship))
                })
                .collect();
            for (drone, target) in following {
                out.extend(self.engage(drone, target, now));
            }

            let Some(controller) = self.session_of(target).filter(|s| !crate::npc::is_npc_session(*s)) else {
                continue;
            };
            if self.drone_ship_ids(controller).next().is_none() || self.ship_id_of(controller) == attacker {
                continue;
            }
            let Some(attacker_session) = self.session_of(attacker) else { continue };
            if self.controller_of_drone(attacker_session) == Some(controller)
                || self.apart(controller, attacker_session).is_none_or(|apart| apart > CONTROL_RANGE)
            {
                continue;
            }
            let threats = self.drone_threats.entry(controller).or_default();
            threats.retain(|(ship, at)| *ship != attacker && now - at <= THREAT_MEMORY);
            threats.push((attacker, now));
            if !self.pilots[&controller].drones_aggressive {
                continue;
            }
            let idle: Vec<SessionId> = self
                .drones
                .iter()
                .filter(|(session, ai)| {
                    ai.task == Task::Idle
                        && ai.can_combat
                        && ai.follow.is_none()
                        && self.controller_of_drone(**session) == Some(controller)
                        && !self.only_repairs(**session)
                })
                .map(|(session, _)| *session)
                .collect();
            if idle.is_empty() {
                continue;
            }
            let targets = self.threats_of(controller, now);
            for (index, session) in idle.into_iter().enumerate() {
                let Some(&ship) = targets.get(index.min(targets.len().saturating_sub(1))) else { break };
                out.extend(self.engage(session, ship, now));
            }
        }
        out
    }

    /// Who attacked a controller lately and is still in the scene, the newest first.
    pub(super) fn threats_of(&self, controller: SessionId, now: i64) -> Vec<i64> {
        let mut recent: Vec<(i64, i64)> = self.drone_threats.get(&controller).cloned().unwrap_or_default();
        recent.retain(|(ship, at)| now - at <= THREAT_MEMORY && self.session_of(*ship).is_some());
        recent.sort_by_key(|(ship, at)| (std::cmp::Reverse(*at), *ship));
        recent.into_iter().map(|(ship, _)| ship).collect()
    }

    /// Whether a drone has a remote repair and no weapon: it is sent at friendly ships only.
    pub(super) fn only_repairs(&self, session: SessionId) -> bool {
        self.drones.get(&session).and_then(|ai| ai.remote.as_ref()).is_some_and(DroneEffect::repairs)
            && self
                .pilots
                .get(&session)
                .and_then(|pilot| pilot.ship.npc.as_ref())
                .is_some_and(|npc| npc.combat.weapons.is_empty())
    }

    pub(super) fn valid_drone_target(
        &self,
        drone: SessionId,
        controller: SessionId,
        target: SessionId,
    ) -> bool {
        !self.only_repairs(drone) || self.is_friendly_to(controller, target)
    }

    fn is_friendly_to(&self, controller: SessionId, target: SessionId) -> bool {
        let (Some(controller), Some(target)) = (self.pilots.get(&controller), self.pilots.get(&target))
        else {
            return false;
        };
        let (c, t) = (&controller.ship.spec, &target.ship.spec);
        (c.character_id > 0 && (t.character_id == c.character_id || t.owner_id == c.character_id))
            || (c.owner_id > 0 && t.owner_id == c.owner_id)
            || (c.corporation_id > 0 && t.corporation_id == c.corporation_id)
            || (c.alliance_id > 0 && t.alliance_id == c.alliance_id)
    }

    /// The drone is sent at a target: it circles it at full speed and is told as pursuing, approaching or fighting by how far off it is.
    pub(crate) fn engage(&mut self, session: SessionId, target: i64, now: i64) -> Vec<Out> {
        if self.drones.get(&session).is_some_and(|ai| !ai.can_combat) {
            return Vec::new();
        }
        let Some(target_session) = self.session_of(target) else {
            if !self.struck_structure(target) {
                return Vec::new();
            }
            return self.engage_structure(session, target, now);
        };
        let Some((engagement, movement, chase)) =
            self.drones.get(&session).map(|ai| (ai.engagement_range, ai.movement_range, ai.chase_range))
        else {
            return Vec::new();
        };
        let apart = self.apart(session, target_session).unwrap_or(0.0);
        if let Some(ai) = self.drones.get_mut(&session) {
            ai.task = Task::Engage { target };
            ai.next_shot = now;
            ai.next_remote = now;
        }
        let activity = if apart > chase + 1.0 {
            PURSUIT
        } else if apart > engagement + 1.0 {
            APPROACHING
        } else {
            COMBAT
        };
        let mut out = self.circle(session, target, movement, 1.0, now);
        self.set_activity(session, activity);
        out.extend(self.told_state(session));
        out
    }

    /// The drone is left in this scene under nobody's control; the host keeps it as the pilot's item and may reconnect it later.
    /// A drone is set on a structure of the system: it pursues and approaches the structure before fighting it in engagement range.
    fn engage_structure(&mut self, session: SessionId, target: i64, now: i64) -> Vec<Out> {
        let (Some(attacker), Some(structure), Some((engagement, movement, chase))) = (
            self.kinematics_of(session),
            self.target_kinematics(target),
            self.drones.get(&session).map(|ai| (ai.engagement_range, ai.movement_range, ai.chase_range)),
        ) else {
            return Vec::new();
        };
        let apart = crate::weapons::surface_distance(&attacker, &structure);
        if let Some(ai) = self.drones.get_mut(&session) {
            ai.task = Task::Engage { target };
            ai.next_shot = now;
            ai.next_remote = now;
        }
        let activity = if apart > chase + 1.0 {
            PURSUIT
        } else if apart > engagement + 1.0 {
            APPROACHING
        } else {
            COMBAT
        };
        let mut out = self.circle(session, target, movement, 1.0, now);
        self.set_activity(session, activity);
        out.extend(self.told_state(session));
        out
    }

    pub(crate) fn abandon(&mut self, session: SessionId, now: i64) -> Vec<Out> {
        let mut out = self.stop_remote(session, now);
        out.extend(self.let_go(session, now));
        out
    }

    pub(super) fn let_go(&mut self, session: SessionId, now: i64) -> Vec<Out> {
        let Some(ship_id) = self.pilots.get(&session).map(|pilot| pilot.ship.spec.ship_id) else {
            return Vec::new();
        };
        let Some(controller) = self.controller_of_drone(session).filter(|controller| *controller != 0) else {
            return Vec::new();
        };
        let position = self.pilots[&session].ship.position;
        let fighter = self.is_fighter(session);
        let mut out = Vec::new();
        if fighter {
            out.extend(self.stop_all_modules(session, now));
            out.extend(self.end_projections(session, now));
        }
        let mut tell_stop = false;
        if let Some(pilot) = self.pilots.get_mut(&session) {
            if let Some(link) = pilot.ship.npc.as_mut().and_then(|npc| npc.drone.as_mut()) {
                link.controller = 0;
                link.controller_ship_id = 0;
            }
            // A fighter already in warp finishes that warp even when its controller lets it go.
            if !fighter || !pilot.flight.as_ref().is_some_and(|flight| flight.is_warping()) {
                pilot.ship.course = Course::Stop;
                pilot.ship.speed_fraction = 0.0;
                if fighter {
                    pilot.flight = None;
                    tell_stop = true;
                }
            }
        }
        if tell_stop {
            out.extend(self.halt(session, now));
        }
        if let Some(ai) = self.drones.get_mut(&session) {
            ai.task = Task::Idle;
            ai.follow = None;
            ai.work_cycle_id = 0;
            ai.auto_salvage = false;
        }
        out.push(if fighter {
            Out::FighterReleased { session: controller, fighter_id: ship_id, position }
        } else {
            Out::DroneReleased { session: controller, drone_id: ship_id, position }
        });
        out
    }

    pub(crate) fn suppress_drone_bandwidth(&mut self, controller: SessionId, now: i64) -> Vec<Out> {
        let Some(pilot) = self.pilots.get_mut(&controller) else { return Vec::new() };
        if std::mem::replace(&mut pilot.drone_bandwidth_suppressed, true) {
            return Vec::new();
        }
        self.abandon_controlled_drones(controller, now)
    }

    pub(crate) fn abandon_controlled_drones(&mut self, controller: SessionId, now: i64) -> Vec<Out> {
        let drones: Vec<_> = self
            .drones
            .keys()
            .copied()
            .filter(|&drone| self.controller_of_drone(drone) == Some(controller) && !self.is_fighter(drone))
            .collect();
        let mut out = Vec::new();
        for drone in drones {
            if !self.scoop_pending(drone) {
                out.extend(self.abandon(drone, now));
            }
        }
        out
    }

    /// Drones stay in space when their pilot docks or jumps. The host is told that control ended.
    ///
    /// When the pilot disconnects (`logoff_at`: ship position and radius), including during combat logoff, a squadron within
    /// fighter recovery distance lands in its tube as `attemptFighterTubeRecovery` does on disconnect, and a drone within
    /// scoop distance is taken into the bay as `handleControllerLost` does. The host moves each item in, and lets a drone
    /// go when the bay cannot hold it.
    pub(crate) fn release_drones(
        &mut self,
        controller: SessionId,
        logoff_at: Option<(Vec3, f64)>,
        now: i64,
    ) -> Vec<Out> {
        let sessions: Vec<SessionId> = self
            .drones
            .keys()
            .copied()
            .filter(|s| self.controller_of_drone(*s) == Some(controller))
            .collect();
        let mut out = Vec::new();
        for session in sessions {
            let fighter = self.is_fighter(session);
            let recovered = logoff_at.is_some_and(|(at, radius)| {
                let ship = &self.pilots[&session].ship;
                let p = ship.position;
                let centres = ((p.x - at.x).powi(2) + (p.y - at.y).powi(2) + (p.z - at.z).powi(2)).sqrt();
                if fighter {
                    centres <= FIGHTER_RECOVERY_DISTANCE
                } else {
                    centres - radius.max(0.0) - ship.spec.radius.max(0.0) <= SCOOP_DISTANCE
                }
            });
            if self.scoop_pending(session) {
                continue;
            }
            if recovered && fighter {
                out.extend(self.take_in(session, controller, now));
            } else if recovered {
                out.extend(self.request_scoop(session, controller, now));
            } else {
                out.extend(self.abandon(session, now));
            }
        }
        out
    }
}
