use super::*;

pub(super) enum LockNotices {
    Both,
    LockerOnly,
    TargetOnly,
}

impl Scene {
    /// A ship lets go of a locked target: it is told (`lost`), and so is the target when it is a ship (`otherlost`).
    pub(super) fn remove_locked(
        &mut self,
        session: SessionId,
        target: i64,
        reason: Option<&'static str>,
        notices: LockNotices,
        now: i64,
    ) -> Vec<Out> {
        let Some(pilot) = self.pilots.get_mut(&session) else { return Vec::new() };
        let before = pilot.targeting.locked.len();
        pilot.targeting.locked.retain(|l| l.target != target);
        if pilot.targeting.locked.len() == before {
            return Vec::new();
        }
        let source_id = pilot.ship.spec.ship_id;
        // what shoots at the target stops before the pilot is told the lock is lost
        let mut out = self.stop_weapons_at(session, &[target], reason == Some("Exploding"), now);
        if !matches!(notices, LockNotices::TargetOnly) {
            // Only the ship entering warp receives the WarpingOut reason.
            let locker_reason = reason.filter(|reason| *reason != "WarpingOut");
            out.push(on_target_reason(session, "lost", Some(target), locker_reason));
        }
        if !matches!(notices, LockNotices::LockerOnly)
            && let Some(other) = self.session_of_ship(target)
            && other != session
        {
            out.push(on_target_reason(other, "otherlost", Some(source_id), reason));
        }
        out
    }

    pub(super) fn session_of_ship(&self, ship_id: i64) -> Option<SessionId> {
        self.session_of(ship_id)
    }

    /// A ship lets go of everything: what is going is given up, what is held is let go and the ship is told once (`clear`); the ships that were
    /// locked are told they are not.
    pub(crate) fn clear_locks(&mut self, session: SessionId, notify_target: bool, now: i64) -> Vec<Out> {
        self.clear_locks_with_reason(session, notify_target, None, now)
    }

    /// A ship entering warp clears its target list with the reason the V24 client receives from Tranquility.
    pub(crate) fn clear_locks_with_reason(
        &mut self,
        session: SessionId,
        notify_target: bool,
        self_clear_reason: Option<&'static str>,
        now: i64,
    ) -> Vec<Out> {
        let Some(pilot) = self.pilots.get_mut(&session) else { return Vec::new() };
        let pending = pilot.targeting.pending_targets();
        pilot.targeting.pending.clear();
        let held = pilot.targeting.targets();
        pilot.targeting.locked.clear();
        let source_id = pilot.ship.spec.ship_id;
        let mut out = self.stop_weapons_at(session, &held, false, now);
        out.extend(pending.into_iter().map(|target| fail_lock_notification(session, target)));
        if notify_target {
            for target in &held {
                if let Some(other) = self.session_of_ship(*target)
                    && other != session
                {
                    out.push(on_target(other, "otherlost", Some(source_id)));
                }
            }
        }
        if !held.is_empty() {
            if let Some(reason) = self_clear_reason {
                out.push(on_target_reason(session, "clear", Some(source_id), Some(reason)));
            } else {
                out.push(on_target(session, "clear", None));
            }
        }
        out
    }

    /// A ship's locks are broken but those on the ships in `allowed` (the ones that jam it): what is going is given up and what is held is let go, with the reason `target`.
    pub(crate) fn break_locks_except(&mut self, session: SessionId, allowed: &[i64], now: i64) -> Vec<Out> {
        let Some(pilot) = self.pilots.get_mut(&session) else { return Vec::new() };
        let going: Vec<i64> =
            pilot.targeting.pending.iter().map(|p| p.target).filter(|t| !allowed.contains(t)).collect();
        let mut out = Vec::new();
        for target in going {
            out.extend(self.cancel_pending(session, target, true));
            out.push(on_target_reason(session, "lost", Some(target), Some("target")));
        }
        for target in self.locked_by(session).into_iter().filter(|t| !allowed.contains(t)) {
            // A targeted jam sends one OnTargetClear with the jammers to keep. A burst sends individual losses.
            let notices = if allowed.is_empty() { LockNotices::Both } else { LockNotices::TargetOnly };
            out.extend(self.remove_locked(session, target, Some("target"), notices, now));
        }
        out
    }

    /// A ship has gone (docked, jumped, logged off; it is out of the scene already): what it had locked is let go, and whoever had it locked is told.
    pub(crate) fn drop_targeting(
        &mut self,
        ship_id: i64,
        held: &Targeting,
        reason: Option<&'static str>,
        now: i64,
    ) -> Vec<Out> {
        let mut out = Vec::new();
        for locked in &held.locked {
            if let Some(other) = self.session_of_ship(locked.target) {
                out.push(on_target_reason(other, "otherlost", Some(ship_id), reason));
            }
        }
        out.extend(self.drop_incoming_locks(ship_id, reason, now));
        out
    }

    pub(crate) fn drop_incoming_locks(
        &mut self,
        ship_id: i64,
        reason: Option<&'static str>,
        now: i64,
    ) -> Vec<Out> {
        let mut out = Vec::new();
        let sources: Vec<SessionId> = self
            .pilots
            .iter()
            .filter(|(_, p)| {
                p.targeting.locked.iter().any(|l| l.target == ship_id)
                    || p.targeting.pending.iter().any(|q| q.target == ship_id)
            })
            .map(|(s, _)| *s)
            .collect();
        for source in sources {
            out.extend(self.cancel_pending(source, ship_id, true));
            out.extend(self.remove_locked(source, ship_id, reason, LockNotices::LockerOnly, now));
        }
        out
    }
}
