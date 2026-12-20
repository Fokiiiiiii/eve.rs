use super::*;
use std::collections::HashMap;

#[cfg(test)]
thread_local! {
    pub(super) static SHIP_CHECKS: std::cell::Cell<usize> = const { std::cell::Cell::new(0) };
    pub(super) static OBJECT_CHECKS: std::cell::Cell<usize> = const { std::cell::Cell::new(0) };
}

/// Include the holder of the view: a replacement capsule or a structure can take over a session.
#[derive(Debug, Copy, Clone)]
pub(crate) struct ViewPoint {
    holder: (bool, u64),
    presence: Option<Presence>,
    cloak: CloakState,
}

impl Scene {
    pub(super) fn view_point(&self, session: SessionId) -> ViewPoint {
        let holder = self.pilots.get(&session).map_or_else(
            || (false, self.controlled_structures[&session].structure_id as u64),
            |pilot| (true, pilot.entered),
        );
        ViewPoint {
            holder,
            presence: self.presence(session),
            cloak: self.pilots.get(&session).map_or(CloakState::Uncloaked, |p| p.effective_cloak()),
        }
    }
}

pub(super) type Grid = (i64, i64, i64);

impl ViewPoint {
    pub(super) fn grid(self) -> Option<Grid> {
        self.presence.map(|p| grid_of(p.position))
    }

    pub(super) fn warping(self) -> bool {
        self.presence.is_some_and(|p| p.warping)
    }

    pub(super) fn may_reach_grid(self, grid: Grid) -> bool {
        let Some(p) = self.presence else { return false };
        if grid_of(p.position) == grid {
            return true;
        }
        if !p.warping {
            return false;
        }
        // The distance subtraction can round down to the inclusive envelope boundary.
        let reach = crate::visibility::WARP_ENVELOPE.next_up();
        let lo = |v: f64| (v - reach).next_down();
        let hi = |v: f64| (v + reach).next_up();
        let v = p.position;
        let min = grid_of(Vec3::new(lo(v.x), lo(v.y), lo(v.z)));
        let max = grid_of(Vec3::new(hi(v.x), hi(v.y), hi(v.z)));
        (min.0..=max.0).contains(&grid.0)
            && (min.1..=max.1).contains(&grid.1)
            && (min.2..=max.2).contains(&grid.2)
    }

    pub(super) fn sees(self, subject: Self) -> bool {
        #[cfg(test)]
        SHIP_CHECKS.set(SHIP_CHECKS.get() + 1);
        self.presence.zip(subject.presence).is_some_and(|(o, s)| can_see_subject(o, s, subject.cloak))
    }

    /// Whether the subject drops out of view only because it is beyond the warp envelope: they are in different boxes, one of them warps, and
    /// neither has left space nor is the subject cloaked.
    pub(super) fn loses_by_warp_envelope(self, subject: Self) -> bool {
        self.presence
            .zip(subject.presence)
            .is_some_and(|(o, s)| (o.warping || s.warping) && grid_of(o.position) != grid_of(s.position))
            && !matches!(subject.cloak, CloakState::Cloaked)
    }

    fn same_grid(self, other: Self) -> bool {
        self.holder == other.holder && self.grid() == other.grid()
    }

    pub(super) fn changed_for_ships(self, old: Self) -> bool {
        !self.same_grid(old) || self.warping() || old.warping()
    }

    pub(super) fn changed_as_subject(self, old: Self) -> bool {
        self.changed_for_ships(old) || self.cloak != old.cloak
    }

    fn same_static_view(self, old: Self) -> bool {
        self.same_grid(old) && (self.presence == old.presence || (!self.warping() && !old.warping()))
    }
}

#[derive(Debug, Default)]
pub(crate) struct ObjectViews {
    pub(crate) dirty: DirtyObjects,
    pub(crate) observers: HashMap<SessionId, ViewPoint>,
}

/// A moved wreck can leave one grid and enter another between polls. Keep every affected
/// grid until reconciliation; a stationary warp observer can also see across grid boundaries.
#[derive(Debug, Default)]
pub(crate) struct DirtyObjects {
    grids: HashMap<Grid, BTreeSet<i64>>,
    all: BTreeSet<i64>,
}

impl DirtyObjects {
    pub(crate) fn touch(&mut self, id: i64, position: Vec3) {
        self.all.insert(id);
        self.grids.entry(grid_of(position)).or_default().insert(id);
    }

    pub(super) fn for_view(&self, point: ViewPoint) -> Option<&BTreeSet<i64>> {
        if point.warping() {
            (!self.all.is_empty()).then_some(&self.all)
        } else {
            self.grids.get(&point.grid()?)
        }
    }
}

impl ObjectViews {
    pub(super) fn moved(&mut self, session: SessionId, point: ViewPoint) -> bool {
        !self.observers.insert(session, point).is_some_and(|old| point.same_static_view(old))
    }
}

pub(super) fn object_changes(
    point: ViewPoint,
    objects: impl Iterator<Item = (i64, Vec3)>,
    seen: impl Fn(i64) -> bool,
) -> (Vec<i64>, Vec<i64>) {
    let (mut gone, mut coming) = (Vec::new(), Vec::new());
    for (id, position) in objects {
        #[cfg(test)]
        OBJECT_CHECKS.set(OBJECT_CHECKS.get() + 1);
        let visible = point.presence.is_some_and(|p| can_see(p, Presence { position, warping: false }));
        match (seen(id), visible) {
            (true, false) => gone.push(id),
            (false, true) => coming.push(id),
            _ => {}
        }
    }
    (gone, coming)
}
