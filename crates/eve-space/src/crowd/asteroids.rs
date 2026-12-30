use super::*;

impl Scene {
    pub(crate) fn asteroid_visible_to(&self, observer: SessionId, asteroid: &crate::wreck::Asteroid) -> bool {
        self.presence(observer)
            .is_some_and(|o| can_see(o, Presence { position: asteroid.position, warping: false }))
    }

    /// SetState replaces the ballpark. Record the exact rocks included in the new view.
    pub(crate) fn snapshot_asteroid_view(&mut self, session: SessionId) {
        self.asteroid_views.observers.remove(&session);
        let visible = self
            .asteroids
            .values()
            .filter(|rock| self.asteroid_visible_to(session, rock))
            .map(|rock| rock.id)
            .collect();
        if let Some(pilot) = self.pilots.get_mut(&session) {
            pilot.sees_asteroids = visible;
        } else if let Some(observer) = self.controlled_structures.get_mut(&session) {
            observer.sees_asteroids = visible;
        }
    }

    pub(crate) fn asteroids_in_view(&self, session: SessionId) -> Vec<&crate::wreck::Asteroid> {
        if self.asteroids.len() <= 4 {
            return self.asteroids.values().filter(|rock| self.sees_asteroid(session, rock.id)).collect();
        }
        let Some(seen) = self
            .pilots
            .get(&session)
            .map(|pilot| &pilot.sees_asteroids)
            .or_else(|| self.controlled_structures.get(&session).map(|view| &view.sees_asteroids))
        else {
            return Vec::new();
        };
        if seen.len() <= self.asteroids.len() / 4 {
            // Both collections are ordered by asteroid ID; stale view entries are skipped.
            seen.iter().filter_map(|id| self.asteroids.get(id)).collect()
        } else if seen.len() > self.asteroids.len().saturating_mul(2) {
            // Avoid scanning an oversized stale view when the scene has very few rocks.
            self.asteroids.values().filter(|rock| seen.contains(&rock.id)).collect()
        } else {
            let mut seen = seen.iter().peekable();
            self.asteroids
                .iter()
                .filter_map(|(id, rock)| {
                    while seen.peek().is_some_and(|next| *next < id) {
                        seen.next();
                    }
                    (seen.peek() == Some(&id)).then_some(rock)
                })
                .collect()
        }
    }

    /// A host-created ore rock enters independently of wreck/loot state.
    pub fn place_asteroid(&mut self, asteroid: crate::wreck::Asteroid, now: i64) -> Vec<Out> {
        let id = asteroid.id;
        if asteroid.units_remaining <= 0
            || self.asteroids.contains_key(&id)
            || self.depleted_asteroids.contains(&id)
        {
            return Vec::new();
        }
        self.asteroid_views.dirty.touch(id, asteroid.position);
        self.asteroids.insert(id, asteroid);
        let stamp = self.next_stamp(now);
        let Some(asteroid) = self.asteroids.get(&id) else { return Vec::new() };
        let Ok(added) = payload::add_asteroid(stamp, asteroid, now) else { return Vec::new() };
        let watchers: Vec<SessionId> = self
            .view_sessions()
            .into_iter()
            .filter(|observer| self.asteroid_visible_to(*observer, asteroid))
            .collect();
        for &watcher in &watchers {
            self.set_sees_asteroid(watcher, id, true);
        }
        Self::broadcast_update(watchers, vec![added])
    }

    /// Each grant reports its own depletion. Stock can only fall for one asteroid ID, so a late grant
    /// still notifies the scanner without restoring stock removed by a newer grant.
    pub(crate) fn apply_mining_stock(
        &mut self,
        asteroid_id: i64,
        remaining: i64,
        depleted: i64,
        skip: Option<SessionId>,
        now: i64,
    ) -> Vec<Out> {
        let Some(current) = self.asteroids.get(&asteroid_id).map(|asteroid| asteroid.units_remaining) else {
            return Vec::new();
        };
        let mut out = Vec::new();
        if depleted > 0 {
            let watchers = self
                .pilots
                .in_entry_order()
                .iter()
                .copied()
                .filter(|&watcher| {
                    let pilot = &self.pilots[&watcher];
                    Some(watcher) != skip && pilot.bound && pilot.sees_asteroids.contains(&asteroid_id)
                })
                .collect();
            out.extend(Self::broadcast_notification(watchers, "OnOreMinedByOther", "charid", || {
                vec![crate::wire::id(asteroid_id), crate::wire::int(depleted)]
            }));
        }
        if remaining < current {
            out.extend(self.change_asteroid(asteroid_id, remaining, now));
        }
        out
    }

    /// A mining cycle changed a rock's authoritative stock.
    pub fn change_asteroid(&mut self, asteroid_id: i64, units_remaining: i64, now: i64) -> Vec<Out> {
        if units_remaining <= 0 {
            return self.remove_asteroid(asteroid_id, true, now);
        }
        let Some(asteroid) = self.asteroids.get_mut(&asteroid_id) else { return Vec::new() };
        asteroid.units_remaining = units_remaining;
        let stamp = self.next_stamp(now);
        let Some(asteroid) = self.asteroids.get(&asteroid_id) else { return Vec::new() };
        let changed = payload::slim_asteroid_change(stamp, asteroid);
        let watchers = self
            .view_sessions()
            .into_iter()
            .filter(|observer| self.sees_asteroid(*observer, asteroid_id))
            .collect();
        Self::broadcast_update(watchers, vec![changed])
    }

    /// A fully depleted rock dissolves using the existing Destiny terminal effect and RemoveBalls path.
    pub fn remove_asteroid(&mut self, asteroid_id: i64, depleted: bool, now: i64) -> Vec<Out> {
        if self.asteroids.remove(&asteroid_id).is_none() {
            return Vec::new();
        }
        let mut out = self.stop_tracking_item(asteroid_id, now);
        if depleted {
            self.depleted_asteroids.insert(asteroid_id);
        }
        let watchers: Vec<SessionId> = self
            .view_sessions()
            .into_iter()
            .filter(|observer| self.sees_asteroid(*observer, asteroid_id))
            .collect();
        let viewers: Vec<_> = self.pilots.keys().chain(self.controlled_structures.keys()).copied().collect();
        for viewer in viewers {
            self.set_sees_asteroid(viewer, asteroid_id, false);
        }
        if watchers.is_empty() {
            return out;
        }
        let stamp = self.next_stamp(now);
        let actions = if depleted {
            payload::dissolve(stamp, asteroid_id)
        } else {
            vec![payload::remove_ships(stamp, [asteroid_id])]
        };
        out.extend(Self::broadcast_update(watchers, actions));
        out
    }

    pub fn has_asteroid(&self, asteroid_id: i64) -> bool {
        self.asteroids.contains_key(&asteroid_id)
    }

    /// The distance from the controller's ship to an ore rock's surface.
    pub fn distance_to_asteroid(&mut self, session: SessionId, asteroid_id: i64, now: i64) -> Option<f64> {
        let (position, radius) = {
            let asteroid = self.asteroids.get(&asteroid_id)?;
            (asteroid.position, asteroid.radius)
        };
        let ship = self.ship(session, now)?.position;
        let centre =
            ((ship.x - position.x).powi(2) + (ship.y - position.y).powi(2) + (ship.z - position.z).powi(2))
                .sqrt();
        Some((centre - radius.max(0.0)).max(0.0))
    }

    /// Keeps mineable rock visibility in sync independently of wreck contents.
    pub(crate) fn reconcile_asteroids(&mut self, now: i64) -> Vec<Out> {
        if self.asteroids.is_empty() {
            self.asteroid_views = Default::default();
            return Vec::new();
        }
        let dirty = std::mem::take(&mut self.asteroid_views.dirty);
        self.asteroid_views.observers.retain(|s, _| {
            self.pilots.get(s).is_some_and(|p| p.bound)
                || self.controlled_structures.get(s).is_some_and(|p| p.bound)
        });
        let mut out = Vec::new();
        for observer in self.view_sessions() {
            let point = self.view_point(observer);
            let moved = self.asteroid_views.moved(observer, point);
            let seen = |id| self.sees_asteroid(observer, id);
            let (gone, coming) = if moved {
                object_changes(point, self.asteroids.values().map(|o| (o.id, o.position)), seen)
            } else if let Some(ids) = dirty.for_view(point) {
                object_changes(
                    point,
                    ids.iter().filter_map(|id| self.asteroids.get(id)).map(|o| (o.id, o.position)),
                    seen,
                )
            } else {
                continue;
            };
            if !gone.is_empty() {
                let stamp = self.next_stamp(now);
                out.push(Self::update(observer, vec![payload::remove_ships(stamp, gone.iter().copied())]));
                for id in &gone {
                    self.set_sees_asteroid(observer, *id, false);
                }
            }
            for id in coming {
                let stamp = self.next_stamp(now);
                if let Some(asteroid) = self.asteroids.get(&id)
                    && let Ok(added) = payload::add_asteroid(stamp, asteroid, now)
                {
                    self.set_sees_asteroid(observer, id, true);
                    out.push(Self::update(observer, vec![added]));
                } else {
                    self.asteroid_views.dirty.touch(id, self.asteroids[&id].position);
                }
            }
        }
        out
    }
}
