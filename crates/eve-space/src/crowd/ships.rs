use super::*;
use crate::wire::int;

impl Scene {
    /// The observer's ship and the ships already present in its client ballpark.
    pub(crate) fn visible_ship_ids(&self, session: SessionId, ship_id: i64) -> Vec<i64> {
        let Some(pilot) = self.pilots.get(&session).filter(|pilot| pilot.ship.spec.ship_id == ship_id) else {
            return Vec::new();
        };
        std::iter::once(ship_id)
            .chain(
                pilot
                    .sees
                    .iter()
                    .filter_map(|visible| self.pilots.get(visible).map(|other| other.ship.spec.ship_id)),
            )
            .collect()
    }

    pub(crate) fn same_grid_ship_ids(&self, session: SessionId, ship_id: i64) -> Vec<i64> {
        let Some(pilot) = self.pilots.get(&session).filter(|pilot| pilot.ship.spec.ship_id == ship_id) else {
            return Vec::new();
        };
        let grid = grid_of(pilot.ship.position);
        self.pilots
            .values()
            .filter(|other| grid_of(other.ship.position) == grid)
            .map(|other| other.ship.spec.ship_id)
            .collect()
    }

    pub(crate) fn next_entry(&mut self) -> u64 {
        self.entries += 1;
        self.entries
    }

    pub(crate) fn presence(&self, session: SessionId) -> Option<Presence> {
        if let Some(pilot) = self.pilots.get(&session) {
            return Some(Presence {
                position: pilot.ship.position,
                warping: pilot.flight.as_ref().is_some_and(|f| f.is_in_warp_mode()),
            });
        }
        let observer = self.controlled_structures.get(&session)?;
        let body = self.structure_body(observer.structure_id)?;
        Some(Presence { position: body.position, warping: false })
    }

    pub(crate) fn visible_to(&self, observer: SessionId, subject: SessionId) -> bool {
        match (self.presence(observer), self.presence(subject)) {
            (Some(observer), Some(subject_presence)) => {
                let cloak =
                    self.pilots.get(&subject).map_or(CloakState::Uncloaked, |pilot| pilot.effective_cloak());
                can_see_subject(observer, subject_presence, cloak)
            }
            _ => false,
        }
    }

    /// The sessions of the pilots, in the order they came into the scene.
    pub(crate) fn in_entry_order(&self) -> Vec<SessionId> {
        self.pilots.in_entry_order().to_vec()
    }

    /// Every client that currently has a scene view, ordered by pilot arrival then observer session.
    pub(crate) fn view_sessions(&self) -> Vec<SessionId> {
        let mut sessions: Vec<_> = self
            .pilots
            .in_entry_order()
            .iter()
            .copied()
            .filter(|session| self.pilots[session].bound)
            .collect();
        sessions.extend(
            self.controlled_structures
                .iter()
                .filter(|(_, observer)| observer.bound)
                .map(|(session, _)| *session),
        );
        sessions
    }

    /// Bound clients that may still hold a wreck in their view, including a pilot waiting for its replacement capsule.
    pub(crate) fn wreck_view_sessions(&self) -> Vec<SessionId> {
        let mut sessions = self.view_sessions();
        // A controlled structure may temporarily also be represented as a pilot.
        if self.controlled_structures.iter().any(|(&session, observer)| {
            observer.bound && self.pilots.get(&session).is_some_and(|pilot| pilot.bound)
        }) {
            let mut unique = BTreeSet::new();
            sessions.retain(|session| unique.insert(*session));
        }
        // While controlling a structure, the prior bound ship view can remain in widowed.
        // It is still one client; keep the widow only when no bound active view was listed.
        sessions.extend(self.widowed.iter().filter_map(|(&session, widow)| {
            (widow.bound
                && !self.pilots.get(&session).is_some_and(|pilot| pilot.bound)
                && !self.controlled_structures.get(&session).is_some_and(|observer| observer.bound))
            .then_some(session)
        }));
        sessions
    }

    pub(super) fn sees_ship(&self, observer: SessionId, subject: SessionId) -> bool {
        self.pilots
            .get(&observer)
            .map(|pilot| pilot.sees.contains(&subject))
            .or_else(|| self.controlled_structures.get(&observer).map(|view| view.sees.contains(&subject)))
            .unwrap_or(false)
    }

    pub(super) fn set_sees_ship(&mut self, observer: SessionId, subject: SessionId, seen: bool) {
        let seen_set = self
            .pilots
            .get_mut(&observer)
            .map(|pilot| &mut pilot.sees)
            .or_else(|| self.controlled_structures.get_mut(&observer).map(|view| &mut view.sees));
        if let Some(seen_set) = seen_set {
            if seen {
                seen_set.insert(subject);
            } else {
                seen_set.remove(&subject);
            }
        }
    }

    fn ship_views_mut(&mut self) -> impl Iterator<Item = &mut BTreeSet<SessionId>> {
        self.pilots
            .values_mut()
            .map(|pilot| &mut pilot.sees)
            .chain(self.controlled_structures.values_mut().map(|observer| &mut observer.sees))
            .chain(self.widowed.values_mut().map(|widow| &mut widow.sees))
    }

    pub(crate) fn clear_ship_from_views(&mut self, subject: SessionId) {
        self.ship_points.remove(&subject);
        for sees in self.ship_views_mut() {
            sees.remove(&subject);
        }
    }

    /// The ball keeps its item ID when it moves between a pilot and a synthetic session.
    pub(crate) fn rekey_ship_in_views(&mut self, from: SessionId, to: SessionId) {
        self.ship_points.remove(&to);
        for sees in self.ship_views_mut() {
            if sees.remove(&from) {
                sees.insert(to);
            }
        }
    }

    pub(super) fn sees_wreck(&self, observer: SessionId, wreck_id: i64) -> bool {
        self.pilots
            .get(&observer)
            .map(|pilot| pilot.sees_wrecks.contains(&wreck_id))
            .or_else(|| {
                self.controlled_structures.get(&observer).map(|view| view.sees_wrecks.contains(&wreck_id))
            })
            .or_else(|| self.widowed.get(&observer).map(|widow| widow.sees_wrecks.contains(&wreck_id)))
            .unwrap_or(false)
    }

    pub(super) fn set_sees_wreck(&mut self, observer: SessionId, wreck_id: i64, seen: bool) {
        let seen_set = self
            .pilots
            .get_mut(&observer)
            .map(|pilot| &mut pilot.sees_wrecks)
            .or_else(|| self.controlled_structures.get_mut(&observer).map(|view| &mut view.sees_wrecks))
            .or_else(|| self.widowed.get_mut(&observer).map(|widow| &mut widow.sees_wrecks));
        if let Some(seen_set) = seen_set {
            if seen {
                seen_set.insert(wreck_id);
            } else {
                seen_set.remove(&wreck_id);
            }
        }
    }

    pub(super) fn sees_asteroid(&self, observer: SessionId, asteroid_id: i64) -> bool {
        self.pilots
            .get(&observer)
            .map(|pilot| pilot.sees_asteroids.contains(&asteroid_id))
            .or_else(|| {
                self.controlled_structures
                    .get(&observer)
                    .map(|view| view.sees_asteroids.contains(&asteroid_id))
            })
            .unwrap_or(false)
    }

    pub(super) fn set_sees_asteroid(&mut self, observer: SessionId, asteroid_id: i64, seen: bool) {
        let seen_set =
            self.pilots.get_mut(&observer).map(|pilot| &mut pilot.sees_asteroids).or_else(|| {
                self.controlled_structures.get_mut(&observer).map(|view| &mut view.sees_asteroids)
            });
        if let Some(seen_set) = seen_set {
            if seen {
                seen_set.insert(asteroid_id);
            } else {
                seen_set.remove(&asteroid_id);
            }
        }
    }

    /// The bound clients that currently have a ship in their ballpark.
    pub(crate) fn observers_of(&self, subject: SessionId) -> Vec<SessionId> {
        let mut observers: Vec<_> = self
            .view_sessions()
            .into_iter()
            .filter(|observer| *observer != subject && self.sees_ship(*observer, subject))
            .collect();
        observers.extend(self.widowed.iter().filter_map(|(&session, widow)| {
            (session != subject
                && widow.bound
                && widow.sees.contains(&subject)
                && !self.pilots.contains_key(&session)
                && !self.controlled_structures.contains_key(&session))
            .then_some(session)
        }));
        observers
    }

    pub(crate) fn ships_in_view(&self, session: SessionId) -> Vec<&Ship> {
        let (own, seen) = if let Some(pilot) = self.pilots.get(&session) {
            (true, &pilot.sees)
        } else if let Some(observer) = self.controlled_structures.get(&session) {
            (false, &observer.sees)
        } else {
            return Vec::new();
        };
        self.in_entry_order()
            .into_iter()
            .filter(|other| (own && *other == session) || seen.contains(other))
            .map(|other| &self.pilots[&other].ship)
            .collect()
    }

    pub(crate) fn update(session: SessionId, actions: Vec<Value>) -> Out {
        Scene::notify(session, "DoDestinyUpdate", payload::destiny_update(actions, false))
    }

    /// What happened to a ship, told to it and to everyone who has it in view: one update each, the same stamp.
    pub(crate) fn tell_all(&self, subject: SessionId, actions: Vec<Value>) -> Vec<Out> {
        if actions.is_empty() {
            return Vec::new();
        }
        let mut recipients = self.observers_of(subject);
        recipients.insert(0, subject);
        Self::broadcast_update(recipients, actions)
    }

    pub(crate) fn broadcast_update(recipients: Vec<SessionId>, actions: Vec<Value>) -> Vec<Out> {
        Self::broadcast_notification(recipients, "DoDestinyUpdate", "clientID", || {
            payload::destiny_update(actions, false)
        })
    }

    pub(super) fn broadcast_notification(
        recipients: Vec<SessionId>,
        name: &'static str,
        id_type: &'static str,
        arguments: impl FnOnce() -> Vec<Value>,
    ) -> Vec<Out> {
        match recipients.as_slice() {
            [] => Vec::new(),
            &[session] => vec![Out::Notify { session, name, id_type, args: arguments().into() }],
            _ => {
                let args = crate::scene::NotifyArgs::shared(arguments());
                recipients
                    .into_iter()
                    .map(|session| Out::Notify { session, name, id_type, args: args.clone() })
                    .collect()
            }
        }
    }

    pub(crate) fn shared_update(session: SessionId, args: &crate::scene::NotifyArgs) -> Out {
        Out::Notify { session, name: "DoDestinyUpdate", id_type: "clientID", args: args.clone() }
    }

    /// As [`Scene::tell_all`], with one set of actions for the ship's own client and another for those who watch it (an empty set says nothing).
    pub(crate) fn tell_split(&self, subject: SessionId, own: Vec<Value>, watchers: Vec<Value>) -> Vec<Out> {
        let mut out = Vec::new();
        if !own.is_empty() {
            out.push(Self::update(subject, own));
        }
        if !watchers.is_empty() {
            out.extend(Self::broadcast_update(self.observers_of(subject), watchers));
        }
        out
    }

    /// A packaged `AddBalls2` of a ship followed by its numbers, as a watcher is sent a ship that has come into view.
    pub(crate) fn introduction(&mut self, subject: SessionId, now: i64) -> Option<Vec<Value>> {
        let stamp = self.next_stamp(now);
        self.introduction_at(subject, stamp, now)
    }

    fn introduction_at(&self, subject: SessionId, stamp: u32, now: i64) -> Option<Vec<Value>> {
        let pilot = self.pilots.get(&subject)?;
        let ship = &pilot.ship;
        let added = payload::packaged_actions(stamp, [payload::add_ships(stamp, &[ship], now).ok()?]);
        let mut actions = vec![added];
        actions.extend(Self::numbers_of(ship, stamp));
        if pilot.cloak_ended {
            actions.push(payload::uncloak(stamp, ship.spec.ship_id));
        }
        Some(actions)
    }

    pub(crate) fn refresh_boarded_ship(
        &mut self,
        subject: SessionId,
        pilot_knows_ball: bool,
        now: i64,
    ) -> Vec<Out> {
        let stamp = self.next_stamp(now);
        let pilot = &self.pilots[&subject];
        let ship = &pilot.ship;
        let interactive = ship.ball().free_ball_flags() & eve_destiny::ball::flag::IS_INTERACTIVE != 0;
        let mut actions = vec![
            payload::ship_slim_item_change(stamp, ship),
            payload::action(
                stamp,
                "SetBallInteractive",
                [id(ship.spec.ship_id), int(i64::from(interactive))],
            ),
        ];
        actions.extend(Self::numbers_of(ship, stamp));
        let own = if !pilot.bound {
            Vec::new()
        } else if pilot_knows_ball {
            actions.clone()
        } else {
            self.introduction_at(subject, stamp, now).unwrap_or_default()
        };
        self.tell_split(subject, own, actions)
    }

    /// Introduces a ship to each bound client that can see it and does not already have its ball.
    pub(crate) fn announce_arrival(&mut self, subject: SessionId, now: i64) -> Vec<Out> {
        let watchers: Vec<SessionId> = self
            .view_sessions()
            .into_iter()
            .filter(|observer| {
                *observer != subject
                    && !self.sees_ship(*observer, subject)
                    && self.visible_to(*observer, subject)
            })
            .collect();
        if watchers.is_empty() {
            return Vec::new();
        }
        let stamp = self.next_stamp(now);
        let Some(actions) = self.introduction_at(subject, stamp, now) else { return Vec::new() };
        let movement_prime = self.station_undock_movement_prime(subject, stamp);
        let wait_for_add = self.pilots.get(&subject).is_some_and(|pilot| pilot.leaving_station.is_some());
        let add = crate::scene::NotifyArgs::shared(payload::destiny_update(actions, wait_for_add));
        let prime = movement_prime
            .map(|actions| crate::scene::NotifyArgs::shared(payload::destiny_update(actions, false)));
        let mut out = Vec::with_capacity(watchers.len() * if prime.is_some() { 2 } else { 1 });
        self.ship_points.remove(&subject);
        for watcher in watchers {
            self.set_sees_ship(watcher, subject, true);
            // Keep the AddBalls update waiting until its same-stamp movement-prime update arrives.
            out.push(Self::shared_update(watcher, &add));
            if let Some(prime) = prime.as_ref() {
                out.push(Self::shared_update(watcher, prime));
            }
        }
        out
    }

    /// A ship has left the scene: every bound view that had it is told it is gone.
    pub(crate) fn announce_departure(&mut self, subject: SessionId, ship_id: i64, now: i64) -> Vec<Out> {
        let watchers = self.observers_of(subject);
        self.clear_ship_from_views(subject);
        if watchers.is_empty() {
            return Vec::new();
        }
        let stamp = self.next_stamp(now);
        let removal = payload::remove_ships(stamp, [ship_id]);
        Self::broadcast_update(watchers, vec![removal])
    }

    /// Brings each bound pilot and structure view into line with the ships it can see.
    pub(crate) fn reconcile(&mut self, now: i64) -> Vec<Out> {
        self.reconcile_with_moving_filter(now, true)
    }

    fn moving_subjects(
        &self,
        observer: SessionId,
        point: super::view_changes::ViewPoint,
        warping: &[SessionId],
        total: usize,
    ) -> Option<Vec<SessionId>> {
        let seen = if let Some(pilot) = self.pilots.get(&observer) {
            &pilot.sees
        } else {
            &self.controlled_structures.get(&observer)?.sees
        };
        let local = point.grid().and_then(|grid| self.boxes.get(&grid)).map_or(&[][..], Vec::as_slice);
        // Limit the extra collection and sort to genuinely sparse views. Dense
        // views keep the allocation-free entry-order scan.
        if (local.len() + seen.len() + warping.len()) >= total / 4 {
            return None;
        }
        // Retain all previously visible ships for departure events, even deferred ones.
        // New visibility is possible only in this grid or from a ship in warp.
        let mut candidates: Vec<_> = local
            .iter()
            .chain(seen)
            .chain(warping)
            .copied()
            .filter(|session| self.pilots.contains_key(session))
            .collect();
        candidates.sort_unstable_by_key(|session| (self.pilots[session].entered, *session));
        candidates.dedup();
        Some(candidates)
    }

    pub(super) fn reconcile_with_moving_filter(&mut self, now: i64, filter_moving: bool) -> Vec<Out> {
        let order = self.pilots.in_entry_order();
        if order.is_empty() {
            self.boxes.clear();
            self.warped_last = false;
            self.ship_points.clear();
            return Vec::new();
        }
        if order.len() < 2 && !self.controlled_structures.values().any(|observer| observer.bound) {
            self.boxes.clear();
            self.warped_last = false;
            self.ship_points.clear();
            return Vec::new();
        }
        // A ship crossing a box, arriving, leaving, or warping can change visibility.
        let mut boxes: std::collections::HashMap<(i64, i64, i64), Vec<SessionId>> =
            std::collections::HashMap::new();
        let mut warping = false;
        for session in order.iter().chain(self.controlled_structures.keys()) {
            if let Some(presence) = self.presence(*session) {
                boxes.entry(grid_of(presence.position)).or_default().push(*session);
                warping |= presence.warping;
            }
        }
        let cloak_ended = self.pilots.values().any(|pilot| pilot.cloak_ended);
        if !warping && !self.warped_last && boxes == self.boxes && !cloak_ended {
            return Vec::new();
        }
        let viewers = self.view_sessions();
        let previous = std::mem::take(&mut self.ship_points);
        let points: std::collections::HashMap<_, _> =
            order.iter().chain(self.controlled_structures.keys()).map(|&s| (s, self.view_point(s))).collect();
        // A stationary observer only needs changes in its grid, or a warp envelope that touched it.
        // Bucket the subjects in entry order so filtering never reorders introductions or removals.
        let mut changes = std::collections::HashMap::<_, Vec<SessionId>>::new();
        for observer in &viewers {
            let point = points[observer];
            if previous.get(observer).is_some_and(|old| !point.changed_for_ships(*old)) {
                changes.entry(point.grid()).or_default();
            }
        }
        for &subject in order {
            let point = points[&subject];
            let old = previous.get(&subject).copied();
            if old.is_some_and(|old| !point.changed_as_subject(old)) && !self.pilots[&subject].cloak_ended {
                continue;
            }
            if let Some(old) = old
                && !point.warping()
                && !old.warping()
            {
                if let Some(bucket) = changes.get_mut(&point.grid()) {
                    bucket.push(subject);
                }
                if old.grid() != point.grid()
                    && let Some(bucket) = changes.get_mut(&old.grid())
                {
                    bucket.push(subject);
                }
            } else {
                for (&grid, bucket) in &mut changes {
                    if old.is_none()
                        || grid.is_some_and(|g| {
                            point.may_reach_grid(g) || old.is_some_and(|p| p.may_reach_grid(g))
                        })
                    {
                        bucket.push(subject);
                    }
                }
            }
        }
        self.boxes = boxes;
        self.warped_last = warping;
        // the reference takes a ship beyond the warp envelope out at the first one-second sample, so ships that pass the envelope within the same
        // second go in one RemoveBalls rather than one for each poll
        let warp_sample = crate::scene::stamp_at(now) != self.warp_view_sampled;
        // a ship that went past the envelope since the last sample may be too far off to fall in any grid's changes, so the sample looks at all
        let look_at_all = warp_sample && self.warp_view_deferred;
        if warp_sample {
            self.warp_view_sampled = crate::scene::stamp_at(now);
            self.warp_view_deferred = false;
        }
        let mut out = Vec::new();
        let mut entering: Vec<(SessionId, SessionId)> = Vec::new();
        let mut leaving: Vec<(SessionId, Vec<SessionId>)> = Vec::new();
        let mut warping_subjects = None;
        for observer in viewers {
            let mut gone = Vec::new();
            let point = points[&observer];
            let moved =
                look_at_all || previous.get(&observer).is_none_or(|old| point.changed_for_ships(*old));
            let candidates = if filter_moving
                && moved
                && !point.warping()
                && previous.contains_key(&observer)
                && !look_at_all
            {
                let warping_subjects = warping_subjects.get_or_insert_with(|| {
                    if warping {
                        order.iter().copied().filter(|subject| points[subject].warping()).collect()
                    } else {
                        Vec::new()
                    }
                });
                self.moving_subjects(observer, point, warping_subjects, order.len())
            } else {
                None
            };
            let seen = self
                .pilots
                .get(&observer)
                .map(|pilot| &pilot.sees)
                .or_else(|| self.controlled_structures.get(&observer).map(|view| &view.sees));
            for subject in
                if moved { candidates.as_deref().unwrap_or(order) } else { &changes[&point.grid()] }
            {
                if *subject == observer {
                    continue;
                }
                let sees = seen.is_some_and(|seen| seen.contains(subject));
                let subject_point = points[subject];
                let should = point.sees(subject_point);
                if should && !sees {
                    entering.push((observer, *subject));
                } else if !should && sees {
                    if warp_sample || !point.loses_by_warp_envelope(subject_point) {
                        gone.push(*subject);
                    } else {
                        self.warp_view_deferred = true;
                    }
                }
            }
            if !gone.is_empty() {
                leaving.push((observer, gone));
            }
        }
        for (observer, gone) in leaving {
            let stamp = self.next_stamp(now);
            let ids: Vec<i64> = gone.iter().map(|session| self.pilots[session].ship.spec.ship_id).collect();
            for subject in &gone {
                self.set_sees_ship(observer, *subject, false);
            }
            out.push(Self::update(observer, vec![payload::remove_ships_packaged(stamp, ids)]));
        }
        self.ship_points = points;
        for (observer, subject) in entering {
            let Some(actions) = self.introduction(subject, now) else {
                self.ship_points.remove(&observer);
                continue;
            };
            self.set_sees_ship(observer, subject, true);
            out.push(Self::update(observer, actions));
        }
        for pilot in self.pilots.values_mut() {
            pilot.cloak_ended = false;
        }
        out
    }
}
