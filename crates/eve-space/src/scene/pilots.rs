use super::{BTreeMap, HashMap, Pilot, SessionId};
use std::sync::OnceLock;

/// Membership changes invalidate both views. A refit that changes the hull ID
/// also invalidates the ship lookup, without changing entry order.
#[derive(Debug, Default)]
pub(crate) struct Pilots {
    sessions: BTreeMap<SessionId, Pilot>,
    by_ship: OnceLock<HashMap<i64, SessionId>>,
    order: OnceLock<Vec<SessionId>>,
}

impl Pilots {
    pub(crate) fn session_of(&self, ship_id: i64) -> Option<SessionId> {
        let index = self.by_ship.get_or_init(|| {
            let mut index = HashMap::with_capacity(self.len());
            for (&session, pilot) in &self.sessions {
                // Preserve the first match of a scan in session order.
                index.entry(pilot.ship.spec.ship_id).or_insert(session);
            }
            index
        });
        index.get(&ship_id).copied()
    }

    pub(crate) fn in_entry_order(&self) -> &[SessionId] {
        self.order.get_or_init(|| {
            let mut entries: Vec<_> =
                self.sessions.iter().map(|(&session, pilot)| (pilot.entered, session)).collect();
            entries.sort_unstable();
            entries.into_iter().map(|(_, session)| session).collect()
        })
    }

    pub(super) fn invalidate_ship_ids(&mut self) {
        self.by_ship.take();
    }

    fn membership_mut(&mut self) -> &mut BTreeMap<SessionId, Pilot> {
        self.invalidate_ship_ids();
        self.order.take();
        &mut self.sessions
    }

    pub(crate) fn insert(&mut self, session: SessionId, pilot: Pilot) -> Option<Pilot> {
        self.membership_mut().insert(session, pilot)
    }

    pub(crate) fn remove(&mut self, session: &SessionId) -> Option<Pilot> {
        self.membership_mut().remove(session)
    }

    pub(super) fn retain(&mut self, keep: impl FnMut(&SessionId, &mut Pilot) -> bool) {
        self.membership_mut().retain(keep);
    }

    #[cfg(test)]
    pub(crate) fn clear(&mut self) {
        self.membership_mut().clear();
    }

    pub(crate) fn get_mut(&mut self, session: &SessionId) -> Option<&mut Pilot> {
        self.sessions.get_mut(session)
    }

    pub(super) fn iter_mut(&mut self) -> impl Iterator<Item = (&SessionId, &mut Pilot)> {
        self.sessions.iter_mut()
    }

    pub(crate) fn values_mut(&mut self) -> impl Iterator<Item = &mut Pilot> {
        self.sessions.values_mut()
    }
}

impl std::ops::Deref for Pilots {
    type Target = BTreeMap<SessionId, Pilot>;

    fn deref(&self) -> &Self::Target {
        &self.sessions
    }
}

impl<'a> IntoIterator for &'a Pilots {
    type Item = (&'a SessionId, &'a Pilot);
    type IntoIter = std::collections::btree_map::Iter<'a, SessionId, Pilot>;

    fn into_iter(self) -> Self::IntoIter {
        self.sessions.iter()
    }
}
