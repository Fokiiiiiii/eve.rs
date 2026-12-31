use super::*;

use crate::link::{AbyssalBoundaryDamagePoint, AbyssalSceneObject};
use crate::world::Body;

const ABYSSAL_ROOM_PROTECTION: i64 = 60 * TICKS_PER_SECOND;

impl Scene {
    /// Retire only simulated leftovers in a room whose occupants and persistent objects are settled.
    pub(crate) fn retire_abyssal_transients(&mut self, now: i64) -> Option<Vec<Out>> {
        if self.abyssal.is_none()
            || !self.widowed.is_empty()
            || !self.abyssal_participant_deaths.is_empty()
            || self.unpiloted.keys().any(|id| !self.abyssal_reward_caches.contains_key(id))
            || !self.controlled_structures.is_empty()
            || !self.structure_health.is_empty()
            || !self.structure_modules.is_empty()
            || !self.wrecks.is_empty()
            || !self.abyssal_traces.is_empty()
            || !self.asteroids.is_empty()
            || !self.dots.is_empty()
            // These module charges have no separate inventory item. Host-managed objects
            // must be settled by their own lifecycle before the scene can be dropped.
            || self.deployables.values().any(|deployable| {
                !matches!(
                    deployable.role,
                    crate::deployable::Role::WarpSource { .. } | crate::deployable::Role::Bomb { .. }
                )
            })
        {
            return None;
        }

        let mut drones = Vec::new();
        for (&session, pilot) in &self.pilots {
            if self.abyssal_reward_caches.contains_key(&pilot.ship.spec.ship_id) {
                continue;
            }
            let is_drone = pilot
                .ship
                .npc
                .as_ref()
                .and_then(|npc| npc.drone.as_ref())
                .is_some_and(|link| link.kind == crate::ship::CompanionKind::Drone);
            if !crate::npc::is_npc_session(session) || !is_drone {
                return None;
            }
            drones.push(session);
        }

        let mut out = self.retire_abyssal_projectiles(now);
        for session in drones {
            // The normal loss event deletes the in-space item on the Host without scooping it.
            out.extend(self.destroy(session, None, now));
            self.drones.remove(&session);
        }
        Some(out)
    }

    pub(crate) fn set_abyssal_spec(&mut self, spec: AbyssalSceneSpec, now: i64) {
        let mechanics_changed = self.abyssal.as_ref().is_none_or(|current| {
            current.environment != spec.environment || current.boundary != spec.boundary
        });
        let interval = spec.boundary.tick_interval_ms.saturating_mul(TICKS_PER_SECOND / 1_000);
        self.abyssal = Some(spec);
        if mechanics_changed {
            self.abyssal_boundary_at = now.checked_add(interval);
            self.abyssal_boundary_exposure_ms.clear();
        }
    }

    /// Read-only identity summary for the two exact-scene cleanup refusal branches.
    pub(crate) fn abyssal_cleanup_diagnostic(&self) -> String {
        let pilots: Vec<_> = self
            .pilots
            .iter()
            .map(|(session, pilot)| {
                (
                    *session,
                    pilot.ship.spec.ship_id,
                    pilot.ship.spec.type_id,
                    crate::npc::is_npc_session(*session),
                    self.abyssal_reward_caches.contains_key(&pilot.ship.spec.ship_id),
                )
            })
            .collect();
        let deaths: Vec<_> =
            self.abyssal_participant_deaths.iter().map(|(ship, session)| (*ship, *session)).collect();
        let unpiloted: Vec<_> = self.unpiloted.iter().map(|(ship, session)| (*ship, *session)).collect();
        let wrecks: Vec<_> = self
            .wrecks
            .values()
            .map(|wreck| (wreck.id, wreck.kind.type_id, wreck.group_id, wreck.launcher_id))
            .collect();
        let asteroids: Vec<_> = self
            .asteroids
            .values()
            .map(|asteroid| (asteroid.id, asteroid.type_id, asteroid.group_id))
            .collect();
        let missiles: Vec<_> = self
            .missiles
            .values()
            .map(|missile| (missile.id, missile.shooter.ship_id, missile.target))
            .collect();
        let dots: Vec<_> = self.dots.iter().map(|(target, dot)| (*target, dot.applications.len())).collect();
        let mut parts = Vec::new();
        parts.push(format!("abyssal={}", self.abyssal.is_some()));
        parts.push(format!("pilots[{}]={pilots:?}", pilots.len()));
        parts.push(format!("widowed[{}]={:?}", self.widowed.len(), self.widowed.keys().collect::<Vec<_>>()));
        parts.push(format!("deaths[{}]={deaths:?}", deaths.len()));
        parts.push(format!("unpiloted[{}]={unpiloted:?}", unpiloted.len()));
        parts.push(format!(
            "controlled_structures[{}]={:?}",
            self.controlled_structures.len(),
            self.controlled_structures.keys().collect::<Vec<_>>()
        ));
        parts.push(format!(
            "structure_health[{}]={:?}",
            self.structure_health.len(),
            self.structure_health.keys().collect::<Vec<_>>()
        ));
        parts.push(format!(
            "structure_modules[{}]={:?}",
            self.structure_modules.len(),
            self.structure_modules.keys().collect::<Vec<_>>()
        ));
        parts.push(format!("wrecks[{}]={wrecks:?}", wrecks.len()));
        parts.push(format!(
            "traces[{}]={:?}",
            self.abyssal_traces.len(),
            self.abyssal_traces.keys().collect::<Vec<_>>()
        ));
        parts.push(format!("asteroids[{}]={asteroids:?}", asteroids.len()));
        parts.push(format!(
            "deployables[{}]={:?}",
            self.deployables.len(),
            self.deployables.keys().collect::<Vec<_>>()
        ));
        parts.push(format!("drones[{}]={:?}", self.drones.len(), self.drones.keys().collect::<Vec<_>>()));
        parts.push(format!("missiles[{}]={missiles:?}", missiles.len()));
        parts.push(format!("dots[{}]={dots:?}", dots.len()));
        parts.push(format!(
            "receipts[npc={:?},cache={:?},loot={:?},environment={:?}]",
            self.abyssal_npc_spawn_receipts.keys().collect::<Vec<_>>(),
            self.abyssal_reward_caches.keys().collect::<Vec<_>>(),
            self.abyssal_loot_receipts.keys().collect::<Vec<_>>(),
            self.abyssal_environment_objects.keys().collect::<Vec<_>>()
        ));
        parts.push(format!(
            "sim_damageables[{}]={:?}",
            self.sim_damageable_entities.len(),
            self.sim_damageable_entities.iter().collect::<Vec<_>>()
        ));
        parts.join("; ")
    }

    pub(crate) fn ensure_air_object(
        &mut self,
        object: crate::link::AirObject,
        now: i64,
    ) -> Result<Vec<Out>, String> {
        if !object.valid() || self.abyssal.as_ref().is_none_or(|spec| spec.scene != object.body.scene) {
            return Err("BAD_AIR_OBJECT".to_string());
        }
        let b = object.body;
        let previous = self.system.bodies.iter().position(|body| body.id == b.item_id);
        if let Some(index) = previous {
            let body = &self.system.bodies[index];
            if !matches!(body.detail, Detail::AirObject { object_id, .. } if object_id == object.object_id)
                || body.type_id != b.type_id
            {
                return Err("AIR_OBJECT_ID_CONFLICT".to_string());
            }
        }
        let update = if !object.visible {
            let Some(index) = previous else { return Ok(Vec::new()) };
            Arc::make_mut(&mut self.system).bodies.remove(index);
            payload::remove_ships(self.next_stamp(now), [b.item_id])
        } else {
            let body = Body {
                id: b.item_id,
                type_id: b.type_id,
                group_id: b.group_id,
                category_id: b.category_id,
                owner_id: b.owner_id,
                name: b.name,
                kind: BodyKind::AbyssalEnvironment,
                position: Vec3::new(b.position[0], b.position[1], b.position[2]),
                radius: b.radius,
                graphic_id: (b.graphic_id > 0).then_some(i64::from(b.graphic_id)),
                detail: Detail::AirObject {
                    object_id: object.object_id,
                    rotation: object.rotation,
                    direction: Vec3::new(b.direction[0], b.direction[1], b.direction[2]),
                    targetable: object.targetable,
                },
            };
            if previous.is_some_and(|index| self.system.bodies[index] == body) {
                return Ok(Vec::new());
            }
            let stamp = self.next_stamp(now);
            let system = Arc::make_mut(&mut self.system);
            if let Some(index) = previous {
                system.bodies[index] = body;
                payload::abyssal_scene_object_slim_change(stamp, system, index)
            } else {
                system.bodies.push(body);
                payload::add_abyssal_scene_object(stamp, system, system.bodies.len() - 1).map_err(|_| {
                    system.bodies.pop();
                    "AIR_OBJECT_SERIALIZATION_FAILED".to_string()
                })?
            }
        };
        Ok(Self::broadcast_body_change(self.view_sessions(), update))
    }

    pub(crate) fn ensure_abyssal_scene_object(
        &mut self,
        object: AbyssalSceneObject,
        now: i64,
    ) -> Result<Vec<Out>, String> {
        if !crate::link::valid_abyssal_scene_object(&object) {
            return Err("BAD_ABYSSAL_SCENE_OBJECT".to_string());
        }
        if self.abyssal.as_ref().is_none_or(|spec| spec.scene != object.scene)
            || self.system.id != object.scene.location_id
        {
            return Err("ABYSSAL_SCENE_OBJECT_SCENE_MISMATCH".to_string());
        }

        let position = Vec3::new(object.position[0], object.position[1], object.position[2]);
        let direction = Vec3::new(object.direction[0], object.direction[1], object.direction[2]);
        if let Some(index) = self.system.bodies.iter().position(|body| body.id == object.item_id) {
            let body = &self.system.bodies[index];
            let Detail::AbyssalConduit { direction: current_direction, is_open: current_open } = &body.detail
            else {
                return Err("ABYSSAL_SCENE_OBJECT_ID_CONFLICT".to_string());
            };
            if body.kind != BodyKind::AbyssalConduit
                || body.type_id != object.type_id
                || body.group_id != object.group_id
                || body.category_id != object.category_id
                || body.owner_id != object.owner_id
                || body.radius != object.radius
                || body.graphic_id != Some(i64::from(object.graphic_id))
                || body.name != object.name
                || body.position != position
                || *current_direction != direction
            {
                return Err("ABYSSAL_SCENE_OBJECT_ID_CONFLICT".to_string());
            }
            if *current_open == object.is_open {
                return Ok(Vec::new());
            }

            let stamp = self.next_stamp(now);
            let system = Arc::make_mut(&mut self.system);
            let Detail::AbyssalConduit { is_open, .. } = &mut system.bodies[index].detail else {
                return Err("ABYSSAL_SCENE_OBJECT_ID_CONFLICT".to_string());
            };
            *is_open = object.is_open;
            let change = payload::abyssal_scene_object_slim_change(stamp, system, index);
            return Ok(Self::broadcast_body_change(self.view_sessions(), change));
        }

        let body = Body {
            id: object.item_id,
            type_id: object.type_id,
            group_id: object.group_id,
            category_id: object.category_id,
            owner_id: object.owner_id,
            name: object.name,
            kind: BodyKind::AbyssalConduit,
            position,
            radius: object.radius,
            graphic_id: Some(i64::from(object.graphic_id)),
            detail: Detail::AbyssalConduit { direction, is_open: object.is_open },
        };
        let stamp = self.next_stamp(now);
        let system = Arc::make_mut(&mut self.system);
        system.bodies.push(body);
        let index = system.bodies.len() - 1;
        let added = match payload::add_abyssal_scene_object(stamp, system, index) {
            Ok(added) => added,
            Err(_) => {
                system.bodies.pop();
                return Err("ABYSSAL_SCENE_OBJECT_SERIALIZATION_FAILED".to_string());
            }
        };
        Ok(Self::broadcast_body_change(self.view_sessions(), added))
    }

    pub(crate) fn ensure_abyssal_reward_cache(
        &mut self,
        cache: Box<crate::link::AbyssalRewardCachePlacement>,
        now: i64,
    ) -> (Vec<Out>, Option<String>) {
        let failed = |reason: &str| (Vec::new(), Some(reason.to_string()));
        if !crate::link::valid_abyssal_reward_cache(&cache) {
            return failed("BAD_ABYSSAL_REWARD_CACHE");
        }
        if self.abyssal.as_ref().is_none_or(|spec| spec.scene != cache.scene) {
            return failed("ABYSSAL_CACHE_SCENE_MISMATCH");
        }
        let id = cache.ship.ship_id;
        if let Some(receipt) = self.abyssal_reward_caches.get(&id) {
            if receipt.placement.as_ref() != cache.as_ref() {
                return failed("ABYSSAL_CACHE_IDENTITY_CONFLICT");
            }
            if let Some(destruction) = &receipt.destruction {
                return (
                    vec![destruction.as_ref().clone()],
                    Some("ABYSSAL_CACHE_ALREADY_DESTROYED".to_string()),
                );
            }
            return if self.session_of(id).is_some() {
                (Vec::new(), None)
            } else {
                failed("ABYSSAL_CACHE_RESIDENT_MISSING")
            };
        }
        if self.session_of(id).is_some()
            || self.system.body(id).is_some()
            || self.wrecks.contains_key(&id)
            || self.abyssal_traces.contains_key(&id)
        {
            return failed("ABYSSAL_CACHE_IDENTITY_CONFLICT");
        }
        // Reuse non-NPC unpiloted entity health, targeting, visibility and weapons, preserving its real SDE identity.
        let session = (1_u64 << 61).saturating_add(self.next_entry());
        self.unpiloted.insert(id, session);
        match self.enter_in_space(session, cache.ship.clone(), cache.position, cache.direction, now) {
            Ok(out) => {
                self.abyssal_reward_caches
                    .insert(id, AbyssalRewardCacheReceipt { placement: cache, destruction: None });
                (out, None)
            }
            Err(_) => {
                self.unpiloted.remove(&id);
                failed("ABYSSAL_CACHE_ENTER_FAILED")
            }
        }
    }

    pub(crate) fn move_abyssal_participant_to(
        &mut self,
        destination: &mut Scene,
        session: SessionId,
        ship_id: i64,
        position: [f64; 3],
        direction: [f64; 3],
        now: i64,
    ) -> Result<Vec<Out>, String> {
        if self.abyssal.is_none() && destination.abyssal.is_none() {
            return Err("ABYSSAL_PARTICIPANT_NOT_IN_SOURCE".to_string());
        }
        self.move_resident_to(destination, session, ship_id, position, direction, now)
    }

    /// Moves a public-space resident without reconstructing its live ship or module state.
    pub(crate) fn move_public_participant_to(
        &mut self,
        destination: &mut Scene,
        session: SessionId,
        ship_id: i64,
        position: [f64; 3],
        direction: [f64; 3],
        now: i64,
    ) -> Result<Vec<Out>, String> {
        if self.abyssal.is_some() || destination.abyssal.is_some() {
            return Err("PUBLIC_MOVE_PRIVATE_SCENE".to_string());
        }
        self.move_resident_to(destination, session, ship_id, position, direction, now)
    }

    fn move_resident_to(
        &mut self,
        destination: &mut Scene,
        session: SessionId,
        ship_id: i64,
        position: [f64; 3],
        direction: [f64; 3],
        now: i64,
    ) -> Result<Vec<Out>, String> {
        if self.pilots.get(&session).is_none_or(|pilot| pilot.ship.spec.ship_id != ship_id) {
            return Err("ABYSSAL_PARTICIPANT_NOT_IN_SOURCE".to_string());
        }
        if destination.pilots.contains_key(&session) {
            return Err("ABYSSAL_PARTICIPANT_ALREADY_IN_DESTINATION".to_string());
        }
        // Deployment allows entry as soon as warp drops, while the ship is still coasting.
        let entering = self.abyssal.is_none() && destination.abyssal.is_some();
        if self.pilots.get(&session).is_some_and(|pilot| {
            pilot.docking.is_some()
                || pilot.jump.is_some()
                || pilot.flight.as_ref().is_some_and(|flight| !entering || flight.is_in_warp_mode())
        }) {
            return Err("ABYSSAL_PARTICIPANT_IN_TRANSITION".to_string());
        }

        self.abyssal_boundary_exposure_ms.remove(&ship_id);
        destination.abyssal_boundary_exposure_ms.remove(&ship_id);
        self.settle_pilot(session, now);
        let mut told = self.abyssal_environment_fx(session, None, now, false);
        let kept_ballpark = self.is_bound(session) && self.abyssal.is_some() && destination.abyssal.is_some();
        let departing_balls = kept_ballpark.then(|| self.take_departing_abyssal_balls(session));
        told.extend(self.end_projections(session, now));
        if self.abyssal.is_some() {
            if destination.abyssal.is_none() {
                told.extend(self.stop_all_modules(session, now));
            }
            told.extend(self.clear_locks(session, true, now));
        }
        let mut pilot = self.pilots.remove(&session).expect("participant checked above");
        self.tournament_departed(pilot.ship.spec.character_id, pilot.ship.spec.ship_id, now);
        let ship_id = pilot.ship.spec.ship_id;
        told.extend(self.clear_tether_policy(session, now));
        told.extend(self.drop_targeting(ship_id, &pilot.targeting, None, now));
        if let Some(brains) = self.brains.as_mut() {
            brains.forget(session);
        }
        told.extend(self.announce_departure(session, ship_id, now));
        told.extend(destination.wake_dormant(now));

        if kept_ballpark {
            told = self.with_backlog(told);
            destination.next_stamp = destination.next_stamp.max(self.next_stamp);
            destination.settle_all(now);
            told.extend(destination.with_backlog(Vec::new()));
        }

        pilot.ship.position = Vec3::new(position[0], position[1], position[2]);
        pilot.ship.direction = Vec3::new(direction[0], direction[1], direction[2]);
        pilot.ship.velocity = Vec3::ZERO;
        pilot.ship.speed_fraction = 0.0;
        pilot.ship.course = Course::Stop;
        pilot.settled_at = now;
        pilot.docking = None;
        pilot.flight = None;
        pilot.warp_target = None;
        pilot.jump = None;
        pilot.tether = Default::default();
        pilot.jumped_in = true;
        if destination.abyssal.is_some() {
            pilot.protected_until = now.saturating_add(ABYSSAL_ROOM_PROTECTION);
        }
        pilot.sees.clear();
        pilot.sees_wrecks.clear();
        pilot.sees_abyssal_traces.clear();
        pilot.sees_asteroids.clear();
        pilot.login_visuals_sent = false;
        pilot.entered = destination.next_entry();
        // Without a kept ballpark the client builds a new one when its session changes: anything told before that bind's
        // SetState at the same stamp makes the client throw the SetState away (michelle.py FlushState, RealFlushState).
        pilot.bound = kept_ballpark;
        destination.pilots.insert(session, pilot);
        destination.boxes.clear();
        if kept_ballpark {
            destination.take_in_view(session);
        }
        told.extend(destination.announce_arrival(session, now));
        if let Some(departing_balls) = departing_balls {
            told.push(destination.abyssal_room_update(session, departing_balls, now));
            told.extend(destination.abyssal_protection_notice(session, now));
        }
        if kept_ballpark {
            told.extend(destination.abyssal_environment_fx(session, None, now, true));
        }
        Ok(told)
    }

    pub(super) fn abyssal_protection_notice(&self, session: SessionId, now: i64) -> Option<Out> {
        let pilot = self.pilots.get(&session)?;
        if self.abyssal.is_none() || pilot.protected_until <= now {
            return None;
        }
        Some(Out::Notify {
            session,
            name: "OnRestoringInvulnUpdated",
            id_type: "shipid",
            args: vec![
                id(pilot.ship.spec.ship_id),
                filetime(pilot.protected_until),
                filetime(ABYSSAL_ROOM_PROTECTION),
            ]
            .into(),
        })
    }

    fn take_departing_abyssal_balls(&mut self, session: SessionId) -> Vec<i64> {
        let pilot = &self.pilots[&session];
        let mut balls: Vec<_> = self
            .system
            .bodies
            .iter()
            .map(|body| body.id)
            .chain(pilot.sees.iter().filter_map(|other| self.pilots.get(other).map(|p| p.ship.spec.ship_id)))
            .chain(pilot.sees_wrecks.iter().chain(&pilot.sees_asteroids).copied())
            .collect();
        balls.extend(
            self.deployables
                .values_mut()
                .filter_map(|entity| entity.watchers.remove(&session).then_some(entity.id)),
        );
        balls.extend(
            self.missiles
                .values_mut()
                .filter_map(|missile| missile.watchers.remove(&session).then_some(missile.id)),
        );
        balls
    }

    fn abyssal_room_update(&mut self, session: SessionId, departing_balls: Vec<i64>, now: i64) -> Out {
        self.snapshot_asteroid_view(session);
        let stamp = self.next_stamp(now);
        let ego = &self.pilots[&session].ship;
        let ship_id = id(ego.spec.ship_id);
        let mut actions = Vec::new();
        // SetState clears the ballpark but does not tell the overview which rows to remove.
        if !departing_balls.is_empty() {
            actions.push(payload::remove_ships(stamp, departing_balls));
        }
        actions.extend([
            payload::action(stamp, "SetSpeedFraction", [ship_id.clone(), real(ego.speed_fraction)]),
            payload::action(stamp, "Stop", [ship_id.clone()]),
            payload::action(
                stamp,
                "SetBallPosition",
                with_id(&ship_id, vector(ego.position.x, ego.position.y, ego.position.z)),
            ),
            payload::action(
                stamp,
                "SetBallVelocity",
                with_id(&ship_id, vector(ego.velocity.x, ego.velocity.y, ego.velocity.z)),
            ),
        ]);
        actions.extend(
            (0..self.system.bodies.len())
                .filter_map(|index| payload::add_abyssal_scene_object(stamp, &self.system, index).ok()),
        );
        let ships: Vec<_> = self
            .ships_in_view(session)
            .into_iter()
            .filter(|ship| ship.spec.ship_id != ego.spec.ship_id)
            .collect();
        if !ships.is_empty()
            && let Ok(added) = payload::add_ships(stamp, &ships, now)
        {
            actions.push(added);
            actions.extend(
                ships
                    .into_iter()
                    .filter(|ship| ship.spec.max_velocity > 0.0)
                    .flat_map(|ship| Self::numbers_of(ship, stamp)),
            );
        }
        actions.extend(
            self.wrecks_in_view(session)
                .into_iter()
                .filter_map(|wreck| payload::add_wreck(stamp, wreck, now).ok()),
        );
        actions.extend(
            self.asteroids_in_view(session)
                .into_iter()
                .filter_map(|asteroid| payload::add_asteroid(stamp, asteroid, now).ok()),
        );
        Self::update(session, actions)
    }

    /// Relocates within one public scene while retaining the single authoritative pilot.
    pub(crate) fn move_public_participant_within(
        &mut self,
        session: SessionId,
        ship_id: i64,
        position: [f64; 3],
        direction: [f64; 3],
        now: i64,
    ) -> Result<Vec<Out>, String> {
        if self.abyssal.is_some()
            || self.pilots.get(&session).is_none_or(|pilot| pilot.ship.spec.ship_id != ship_id)
        {
            return Err("PUBLIC_MOVE_RESIDENT_NOT_FOUND".to_string());
        }
        if self
            .pilots
            .get(&session)
            .is_some_and(|pilot| pilot.docking.is_some() || pilot.flight.is_some() || pilot.jump.is_some())
        {
            return Err("PUBLIC_MOVE_IN_TRANSITION".to_string());
        }
        self.settle_pilot(session, now);
        let mut told = self.end_projections(session, now);
        let mut pilot = self.pilots.remove(&session).expect("resident checked above");
        told.extend(self.clear_tether_policy(session, now));
        told.extend(self.drop_targeting(ship_id, &pilot.targeting, None, now));
        if let Some(brains) = self.brains.as_mut() {
            brains.forget(session);
        }
        told.extend(self.announce_departure(session, ship_id, now));
        pilot.ship.position = Vec3::new(position[0], position[1], position[2]);
        pilot.ship.direction = Vec3::new(direction[0], direction[1], direction[2]);
        pilot.ship.velocity = Vec3::ZERO;
        pilot.ship.speed_fraction = 0.0;
        pilot.ship.course = Course::Stop;
        pilot.settled_at = now;
        pilot.docking = None;
        pilot.flight = None;
        pilot.jump = None;
        pilot.tether = Default::default();
        pilot.jumped_in = true;
        pilot.sees.clear();
        pilot.sees_wrecks.clear();
        pilot.sees_abyssal_traces.clear();
        pilot.sees_asteroids.clear();
        pilot.login_visuals_sent = false;
        pilot.entered = self.next_entry();
        self.pilots.insert(session, pilot);
        self.boxes.clear();
        told.extend(self.announce_arrival(session, now));
        // A move can beat the first bind. Taking a view would subscribe the pilot to deltas
        // that can precede the bind's SetState at the same stamp (michelle.py RealFlushState).
        if self.is_bound(session) {
            self.take_in_view(session);
            told.extend(self.update_state(session, now));
        }
        Ok(told)
    }

    pub(crate) fn rebind_abyssal_session(
        &mut self,
        old_session: SessionId,
        new_session: SessionId,
        ship_id: i64,
        now: i64,
    ) -> Result<(), String> {
        if new_session == 0 || old_session == new_session || self.pilots.contains_key(&new_session) {
            return Err("ABYSSAL_SESSION_ALREADY_BOUND".to_string());
        }
        if self.pilots.get(&old_session).is_none_or(|pilot| pilot.ship.spec.ship_id != ship_id) {
            return Err("ABYSSAL_RESIDENT_SHIP_NOT_FOUND".to_string());
        }

        self.settle_pilot(old_session, now);
        let mut pilot = self.pilots.remove(&old_session).expect("resident pilot checked above");
        for module in pilot.heat.modules.values_mut() {
            module.reported_source = None;
        }
        pilot.bound = false;
        pilot.login_visuals_sent = false;
        pilot.sees.clear();
        pilot.sees_wrecks.clear();
        pilot.sees_abyssal_traces.clear();
        pilot.sees_asteroids.clear();
        self.pilots.insert(new_session, pilot);
        self.rekey_ship_in_views(old_session, new_session);
        self.ship_points.remove(&old_session);

        for sessions in self.boxes.values_mut() {
            for session in sessions.iter_mut() {
                if *session == old_session {
                    *session = new_session;
                }
            }
        }
        for resident in self.pilots.values_mut() {
            if let Some(link) = resident.ship.npc.as_mut().and_then(|npc| npc.drone.as_mut())
                && link.controller == old_session
            {
                link.controller = new_session;
            }
        }
        self.boxes.clear();
        if let Some(threats) = self.drone_threats.remove(&old_session) {
            self.drone_threats.insert(new_session, threats);
        }
        if let Some(observer) = self.controlled_structures.remove(&old_session) {
            self.controlled_structures.insert(new_session, observer);
        }
        Ok(())
    }

    pub(crate) fn advance_abyssal_boundary(&mut self, now: i64) -> Vec<Out> {
        let Some(spec) = self.abyssal.clone() else { return Vec::new() };
        let interval = spec.boundary.tick_interval_ms.saturating_mul(TICKS_PER_SECOND / 1_000);
        if interval <= 0 {
            return Vec::new();
        }
        let mut tick = self.abyssal_boundary_at.unwrap_or(now);
        if tick > now {
            self.abyssal_boundary_at = Some(tick);
            return Vec::new();
        }
        let mut told = Vec::new();
        while tick <= now {
            let sessions: Vec<SessionId> = self.pilots.keys().copied().collect();
            let positions: Vec<(SessionId, i64, Vec3)> = sessions
                .into_iter()
                .filter_map(|session| {
                    self.pilots
                        .get(&session)
                        .map(|pilot| (session, pilot.ship.spec.ship_id, pilot.ship.position))
                })
                .collect();
            for (session, ship_id, position) in positions {
                if self.abyssal_reward_caches.contains_key(&ship_id) {
                    continue;
                }
                let dx = position.x - spec.boundary.center[0];
                let dy = position.y - spec.boundary.center[1];
                let dz = position.z - spec.boundary.center[2];
                let outside = (dx * dx + dy * dy + dz * dz).sqrt() - spec.boundary.radius_meters;
                if outside <= 0.0 {
                    self.abyssal_boundary_exposure_ms.remove(&ship_id);
                    continue;
                }
                if (34_000_000..35_000_000).contains(&spec.scene.location_id) {
                    // Void pockets wrap at the boundary. Keep the flight vector across the jump.
                    let radius = spec.boundary.radius_meters;
                    let scale = -(radius - 1_000.0) / (radius + outside);
                    let target = Vec3::new(
                        spec.boundary.center[0] + dx * scale,
                        spec.boundary.center[1] + dy * scale,
                        spec.boundary.center[2] + dz * scale,
                    );
                    if let Some(pilot) = self.pilots.get_mut(&session) {
                        pilot.ship.position = target;
                    }
                    let stamp = self.next_stamp(tick);
                    told.extend(self.tell_all(
                        session,
                        vec![payload::action(
                            stamp,
                            "SetBallPosition",
                            with_id(&id(ship_id), vector(target.x, target.y, target.z)),
                        )],
                    ));
                    told.extend(self.retune(session, tick));
                    continue;
                }
                let exposed_ms = {
                    let elapsed = self.abyssal_boundary_exposure_ms.entry(ship_id).or_default();
                    *elapsed = elapsed.saturating_add(spec.boundary.tick_interval_ms);
                    *elapsed
                };
                if let Some(dps) = boundary_damage_at(&spec.boundary.damage_curve, outside) {
                    let seconds = spec.boundary.tick_interval_ms as f64 / 1_000.0;
                    let applied_amount = dps * seconds;
                    let (damage_out, applied) = self.damage_resolved(ship_id, applied_amount, tick);
                    told.extend(damage_out);
                    if applied.is_some_and(|hit| hit.destroyed) {
                        self.abyssal_boundary_exposure_ms.remove(&ship_id);
                        told.extend(self.destroy(session, None, tick));
                        continue;
                    }
                }
                if exposed_ms >= spec.boundary.terminal_exposure_ms {
                    self.abyssal_boundary_exposure_ms.remove(&ship_id);
                    told.extend(self.destroy(session, None, tick));
                }
            }
            let Some(next) = tick.checked_add(interval) else { break };
            tick = next;
        }
        self.abyssal_boundary_at = Some(tick);
        told
    }
}

fn boundary_damage_at(curve: &[AbyssalBoundaryDamagePoint], distance: f64) -> Option<f64> {
    let first = curve.first()?;
    if distance <= first.distance_outside_meters {
        return Some(first.applied_damage_per_second);
    }
    for pair in curve.windows(2) {
        let left = &pair[0];
        let right = &pair[1];
        if distance <= right.distance_outside_meters {
            let fraction = (distance - left.distance_outside_meters)
                / (right.distance_outside_meters - left.distance_outside_meters);
            return Some(
                left.applied_damage_per_second
                    + (right.applied_damage_per_second - left.applied_damage_per_second) * fraction,
            );
        }
    }
    curve.last().map(|point| point.applied_damage_per_second)
}
