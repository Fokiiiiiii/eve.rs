use super::*;
use crate::wreck::ContainerAnchor;

impl Scene {
    /// Whether `observer` can see a wreck: it is in the same box of the grid (a wreck does not warp).
    pub(super) fn sees_place_of(&self, observer: SessionId, wreck: &Wreck) -> bool {
        self.presence(observer)
            .is_some_and(|o| can_see(o, Presence { position: wreck.position, warping: false }))
    }

    /// The wrecks in a bound view, in the order of their ids.
    pub(crate) fn wrecks_in_view(&self, session: SessionId) -> Vec<&Wreck> {
        let seen = if let Some(pilot) = self.pilots.get(&session) {
            &pilot.sees_wrecks
        } else if let Some(observer) = self.controlled_structures.get(&session) {
            &observer.sees_wrecks
        } else {
            return Vec::new();
        };
        self.wrecks.values().filter(|wreck| seen.contains(&wreck.id)).collect()
    }

    /// A wreck comes into the scene: whoever has bound the ballpark and can see the place is sent it.
    pub fn place_wreck(&mut self, wreck: Wreck, now: i64) -> Vec<Out> {
        self.place_wreck_at(wreck, now, now)
    }

    /// Present a wreck on a client timeline later than the scene state time.
    pub(crate) fn place_wreck_at(&mut self, wreck: Wreck, now: i64, stamp_now: i64) -> Vec<Out> {
        let id = wreck.id;
        if wreck.anchor != ContainerAnchor::Unspecified && self.wrecks.contains_key(&id) {
            return self.update_container_anchor(id, wreck.anchor, wreck.position, now);
        }
        self.wreck_views.dirty.touch(id, wreck.position);
        if let Some(old) = self.wrecks.insert(id, wreck) {
            self.wreck_views.dirty.touch(id, old.position);
        }
        let stamp = self.next_stamp(stamp_now);
        let Some(wreck) = self.wrecks.get(&id) else { return Vec::new() };
        let Ok(added) = payload::add_wreck(stamp, wreck, now) else { return Vec::new() };
        let watchers = self.watchers_of(wreck);
        for &watcher in &watchers {
            self.set_sees_wreck(watcher, id, true);
        }
        Self::broadcast_update(watchers, vec![added])
    }

    fn update_container_anchor(
        &mut self,
        id: i64,
        anchor: ContainerAnchor,
        position: Vec3,
        now: i64,
    ) -> Vec<Out> {
        let wreck = self.wrecks.get_mut(&id).expect("container exists");
        if wreck.anchor == anchor {
            return Vec::new();
        }
        let previous = std::mem::replace(&mut wreck.anchor, anchor);
        let puller = if !anchor.allows_pull() { wreck.pull.map(|pull| pull.source_ship) } else { None };
        let moved = !anchor.allows_pull() && previous.allows_pull() && wreck.position != position;
        if moved {
            self.wreck_views.dirty.touch(id, wreck.position);
            wreck.position = position;
            self.wreck_views.dirty.touch(id, position);
        }
        let mut out = puller.map_or_else(Vec::new, |source| self.tractor_release(id, source, now));
        let stamp = self.next_stamp(now);
        let mut actions = Vec::new();
        if moved {
            actions.push(payload::action(
                stamp,
                "SetBallPosition",
                [crate::wire::id(id), real(position.x), real(position.y), real(position.z)],
            ));
        }
        if previous.is_fixed() != anchor.is_fixed() {
            actions.push(payload::slim_item_change(stamp, &self.wrecks[&id]));
            actions.push(payload::action(
                stamp,
                "SetBallFree",
                [crate::wire::id(id), crate::wire::int(i64::from(!anchor.is_fixed()))],
            ));
        }
        if !actions.is_empty() {
            let watchers = self
                .wreck_view_sessions()
                .into_iter()
                .filter(|observer| self.sees_wreck(*observer, id))
                .collect();
            out.extend(Self::broadcast_update(watchers, actions));
        }
        out
    }

    /// The bound views that can see a wreck's place.
    pub(super) fn watchers_of(&self, wreck: &Wreck) -> Vec<SessionId> {
        self.view_sessions().into_iter().filter(|observer| self.sees_place_of(*observer, wreck)).collect()
    }

    /// A pilot jettisons cargo into a can (the host made the can, an item of its own): it comes into the scene `distance` metres ahead of the ship (at
    /// least fifty), at rest, and whoever has it in view is told in the reference's order: the ball, then the effect that plays the jettison. The place
    /// it came to is answered to the host (`Out::ContainerPlaced`), after what the watchers are told.
    pub fn place_container(
        &mut self,
        session: SessionId,
        can: crate::link::ContainerPlacement,
        now: i64,
    ) -> Vec<Out> {
        let actual_scene = self
            .abyssal
            .as_ref()
            .map(|spec| spec.scene)
            .unwrap_or_else(|| crate::link::SceneKey::solar_system(self.system().id));
        let Some(ship) = self.ship(session, now) else {
            return vec![Out::Refused {
                session,
                command: crate::link::kind::PLACE_CONTAINER,
                reason: "NO_SHIP_IN_SPACE",
            }];
        };
        if let Some(expected) = can.expected_scene {
            let reason = if expected != actual_scene {
                Some("SCENE_CHANGED")
            } else if ship.spec.ship_id != can.launcher_id {
                Some("SHIP_CHANGED")
            } else {
                None
            };
            if let Some(reason) = reason {
                return vec![Out::Refused { session, command: crate::link::kind::PLACE_CONTAINER, reason }];
            }
        }
        let (origin, facing) = (ship.position, ship.direction);
        let length = (facing.x * facing.x + facing.y * facing.y + facing.z * facing.z).sqrt();
        let forward = if length > 0.0 && length.is_finite() {
            Vec3::new(facing.x / length, facing.y / length, facing.z / length)
        } else {
            Vec3::new(1.0, 0.0, 0.0)
        };
        let ahead = can.distance.max(MIN_JETTISON_DISTANCE);
        let position = Vec3::new(
            origin.x + forward.x * ahead,
            origin.y + forward.y * ahead,
            origin.z + forward.z * ahead,
        );
        let wreck = Wreck {
            id: can.container_id,
            group_id: crate::wreck::CONTAINER_GROUP,
            kind: can.kind,
            position,
            direction: forward,
            radius: can.radius,
            owner_id: can.credit.character_id,
            corporation_id: can.credit.corporation_id,
            alliance_id: can.credit.alliance_id,
            war_faction_id: can.credit.war_faction_id,
            rights: crate::wreck::LootRights {
                character_id: can.credit.character_id,
                corporation_id: can.credit.corporation_id,
                fleet_id: 0,
            },
            abandoned: false,
            launcher_id: can.launcher_id,
            is_empty: true,
            rights_known: false,
            anchor: ContainerAnchor::Unspecified,
            pull: None,
            velocity: eve_destiny::Vec3::ZERO,
            expires_at: now + crate::wreck::WRECK_LIFETIME,
        };
        let id = wreck.id;
        self.wreck_views.dirty.touch(id, wreck.position);
        if let Some(old) = self.wrecks.insert(id, wreck) {
            self.wreck_views.dirty.touch(id, old.position);
        }
        let stamp = self.next_stamp(now);
        let Some(wreck) = self.wrecks.get(&id) else { return Vec::new() };
        let Ok(added) = payload::add_wreck(stamp, wreck, now) else {
            self.wrecks.remove(&id);
            return vec![Out::Refused {
                session,
                command: crate::link::kind::PLACE_CONTAINER,
                reason: "BAD_BALL",
            }];
        };
        self.wreck_stamps.insert(id, (stamp, true));
        let played = payload::jettison_effect(stamp, id);
        let watchers = self.watchers_of(wreck);
        let mut out = Vec::with_capacity(watchers.len() * 2 + 1);
        for &watcher in &watchers {
            if let Some(pilot) = self.pilots.get_mut(&watcher) {
                pilot.sees_wrecks.insert(id);
            }
        }
        match watchers.as_slice() {
            [] => {}
            &[watcher] => {
                out.push(Self::update(watcher, vec![added]));
                out.push(Self::update(watcher, vec![played]));
            }
            _ => {
                let add = crate::scene::NotifyArgs::shared(payload::destiny_update(vec![added], false));
                let effect = crate::scene::NotifyArgs::shared(payload::destiny_update(vec![played], false));
                for watcher in watchers {
                    out.push(Self::shared_update(watcher, &add));
                    out.push(Self::shared_update(watcher, &effect));
                }
            }
        }
        out.push(Out::ContainerPlaced { session, container_id: id, position, direction: forward });
        out
    }

    pub(crate) fn move_tractored_wreck(
        &mut self,
        wreck_id: i64,
        position: [f64; 3],
        empty: bool,
        now: i64,
    ) -> Vec<Out> {
        let Some(wreck) = self.wrecks.get_mut(&wreck_id) else { return Vec::new() };
        if !wreck.anchor.allows_pull() {
            return Vec::new();
        }
        let [x, y, z] = position;
        self.wreck_views.dirty.touch(wreck_id, wreck.position);
        wreck.position = eve_destiny::Vec3::new(x, y, z);
        self.wreck_views.dirty.touch(wreck_id, wreck.position);
        let mut out = self.change_wreck(wreck_id, Some(empty), None, now);
        let stamp = self.next_stamp(now);
        let action = payload::action(
            stamp,
            "SetBallPosition",
            [crate::wire::id(wreck_id), crate::wire::real(x), crate::wire::real(y), crate::wire::real(z)],
        );
        let watchers = self
            .wreck_view_sessions()
            .into_iter()
            .filter(|observer| self.sees_wreck(*observer, wreck_id))
            .collect();
        out.extend(Self::broadcast_update(watchers, vec![action]));
        out
    }

    pub(crate) fn rename_container(&mut self, item_id: i64, name: &str, now: i64) -> Vec<Out> {
        let Some(container) = self.wrecks.get_mut(&item_id) else { return Vec::new() };
        if !container.is_container() || container.kind.name == name {
            return Vec::new();
        }
        name.clone_into(&mut container.kind.name);
        let owner = container.owner_id;
        let position = container.position;
        // SetLabel updates the owner's location cache. Other viewers also resolve the label
        // through evelocations, which Michelle only hints on ball addition.
        let watchers = self
            .wreck_view_sessions()
            .into_iter()
            .filter(|session| self.sees_wreck(*session, item_id))
            .filter(|session| self.pilots.get(session).is_none_or(|p| p.ship.spec.character_id != owner))
            .collect();
        let mut out = Self::broadcast_notification(watchers, "OnCfgDataChanged", "clientID", || {
            vec![
                crate::wire::text("evelocations"),
                crate::wire::list([
                    id(item_id),
                    crate::wire::slim_name(name),
                    id(i64::from(self.solar_system_id())),
                    real(position.x),
                    real(position.y),
                    real(position.z),
                    Value::None,
                ]),
            ]
        });
        out.extend(self.change_wreck(item_id, None, None, now));
        out
    }

    /// What is in a wreck or a can changed: its slim item is told again to whoever has it in view.
    pub fn change_wreck(
        &mut self,
        wreck_id: i64,
        is_empty: Option<bool>,
        abandoned: Option<bool>,
        now: i64,
    ) -> Vec<Out> {
        let Some(wreck) = self.wrecks.get_mut(&wreck_id) else { return Vec::new() };
        if let Some(is_empty) = is_empty {
            wreck.is_empty = is_empty;
            wreck.rights_known |= !is_empty;
        }
        if let Some(abandoned) = abandoned {
            wreck.abandoned = abandoned;
            if abandoned {
                wreck.rights = crate::wreck::LootRights::default();
                wreck.owner_id = 0;
                wreck.corporation_id = 0;
                wreck.alliance_id = 0;
                wreck.war_faction_id = 0;
            }
        }
        // what is put in a can as it is jettisoned is told at the can's own stamp (cargo.json, loot.json: the ball, the effect and the slim item
        // share one), even when other ships' changes have been told since
        let stamp = match self.wreck_stamps.get(&wreck_id) {
            Some(&(placed, true)) if is_empty == Some(false) && placed + 1 >= crate::scene::stamp_at(now) => {
                placed
            }
            _ => self.next_stamp(now),
        };
        self.wreck_stamps.insert(wreck_id, (stamp, false));
        let Some(wreck) = self.wrecks.get(&wreck_id) else { return Vec::new() };
        let changed = payload::slim_item_change(stamp, wreck);
        let watchers = self
            .wreck_view_sessions()
            .into_iter()
            .filter(|observer| self.sees_wreck(*observer, wreck_id))
            .collect();
        Self::broadcast_update(watchers, vec![changed])
    }

    /// A wreck or a can is taken out of space: whoever had it in view is told, with the destruction effect first when there is one.
    pub fn remove_wreck(&mut self, wreck_id: i64, effect: i64, now: i64) -> Vec<Out> {
        if self.wrecks.remove(&wreck_id).is_none() {
            return Vec::new();
        }
        let told = self.wreck_stamps.remove(&wreck_id);
        let watchers: Vec<SessionId> = self
            .wreck_view_sessions()
            .into_iter()
            .filter(|observer| self.sees_wreck(*observer, wreck_id))
            .collect();
        let viewers: Vec<_> = self
            .pilots
            .keys()
            .chain(self.controlled_structures.keys())
            .chain(self.widowed.keys())
            .copied()
            .collect();
        for viewer in viewers {
            self.set_sees_wreck(viewer, wreck_id, false);
        }
        if watchers.is_empty() {
            return Vec::new();
        }
        // the end of a can just emptied is told at the stamp of its last slim item (loot.json)
        let stamp = match told {
            Some((last, false)) if last + 1 >= crate::scene::stamp_at(now) => last,
            _ => self.next_stamp(now),
        };
        let mut actions = Vec::new();
        if effect != 0 {
            actions.push(payload::action(
                stamp,
                "TerminalPlayDestructionEffect",
                [id(wreck_id), crate::wire::int(effect)],
            ));
        }
        actions.push(payload::remove_ships(stamp, [wreck_id]));
        Self::broadcast_update(watchers, actions)
    }

    /// The hull-to-hull distance from the pilot's ship to a wreck or a can, or `None` when the pilot has no ship or the wreck is not in the scene.
    pub fn distance_to_wreck(&mut self, session: SessionId, wreck_id: i64, now: i64) -> Option<f64> {
        let (position, radius) = {
            let wreck = self.wrecks.get(&wreck_id)?;
            (wreck.position, wreck.radius)
        };
        let (ship_position, ship_radius) = {
            let ship = self.ship(session, now)?;
            (ship.position, ship.spec.radius)
        };
        let centre = ((ship_position.x - position.x).powi(2)
            + (ship_position.y - position.y).powi(2)
            + (ship_position.z - position.z).powi(2))
        .sqrt();
        Some((centre - ship_radius.max(0.0) - radius.max(0.0)).max(0.0))
    }

    /// The wrecks that were due to go by `now` go: whoever had one in view is told.
    pub(crate) fn expire_wrecks(&mut self, now: i64) -> Vec<Out> {
        let gone: Vec<i64> = self.wrecks.values().filter(|w| w.expires_at <= now).map(|w| w.id).collect();
        if gone.is_empty() {
            return Vec::new();
        }
        let mut out = Vec::new();
        for id in gone {
            self.wrecks.remove(&id);
            self.wreck_stamps.remove(&id);
            let watchers: Vec<SessionId> =
                self.wreck_view_sessions().into_iter().filter(|s| self.sees_wreck(*s, id)).collect();
            let viewers: Vec<_> = self
                .pilots
                .keys()
                .chain(self.controlled_structures.keys())
                .chain(self.widowed.keys())
                .copied()
                .collect();
            for viewer in viewers {
                self.set_sees_wreck(viewer, id, false);
            }
            if !watchers.is_empty() {
                let removal = payload::remove_ships(self.next_stamp(now), [id]);
                out.extend(Self::broadcast_update(watchers, vec![removal]));
            }
        }
        out
    }

    /// A view that moved into a box is sent its wrecks, and one that moved out is told they are gone.
    pub(crate) fn reconcile_wrecks(&mut self, now: i64) -> Vec<Out> {
        if self.wrecks.is_empty() {
            self.wreck_views = Default::default();
            return Vec::new();
        }
        let dirty = std::mem::take(&mut self.wreck_views.dirty);
        self.wreck_views.observers.retain(|s, _| {
            self.pilots.get(s).is_some_and(|p| p.bound)
                || self.controlled_structures.get(s).is_some_and(|p| p.bound)
        });
        let mut out = Vec::new();
        for observer in self.view_sessions() {
            let point = self.view_point(observer);
            let moved = self.wreck_views.moved(observer, point);
            let seen = |id| self.sees_wreck(observer, id);
            let (gone, coming) = if moved {
                object_changes(point, self.wrecks.values().map(|o| (o.id, o.position)), seen)
            } else if let Some(ids) = dirty.for_view(point) {
                object_changes(
                    point,
                    ids.iter().filter_map(|id| self.wrecks.get(id)).map(|o| (o.id, o.position)),
                    seen,
                )
            } else {
                continue;
            };
            if !gone.is_empty() {
                let stamp = self.next_stamp(now);
                out.push(Self::update(observer, vec![payload::remove_ships(stamp, gone.iter().copied())]));
                for id in &gone {
                    self.set_sees_wreck(observer, *id, false);
                }
            }
            for id in coming {
                let stamp = self.next_stamp(now);
                let Some(wreck) = self.wrecks.get(&id) else { continue };
                if let Ok(added) = payload::add_wreck(stamp, wreck, now) {
                    self.set_sees_wreck(observer, id, true);
                    out.push(Self::update(observer, vec![added]));
                } else {
                    self.wreck_views.dirty.touch(id, self.wrecks[&id].position);
                }
            }
        }
        out
    }
}
