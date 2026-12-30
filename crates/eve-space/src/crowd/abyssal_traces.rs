use super::*;
use crate::link::AbyssalTrace;

impl Scene {
    pub(super) fn sees_place_of_trace(&self, observer: SessionId, trace: &AbyssalTrace) -> bool {
        self.presence(observer).is_some_and(|presence| {
            can_see(
                presence,
                Presence {
                    position: Vec3::new(trace.position[0], trace.position[1], trace.position[2]),
                    warping: false,
                },
            )
        })
    }

    pub(crate) fn abyssal_traces_in_view(&self, session: SessionId) -> Vec<&AbyssalTrace> {
        let seen = if let Some(pilot) = self.pilots.get(&session) {
            &pilot.sees_abyssal_traces
        } else if let Some(observer) = self.controlled_structures.get(&session) {
            &observer.sees_abyssal_traces
        } else {
            return Vec::new();
        };
        self.abyssal_traces.values().filter(|trace| seen.contains(&trace.item_id)).collect()
    }

    fn trace_view(&self, observer: SessionId) -> Option<&BTreeSet<i64>> {
        self.pilots
            .get(&observer)
            .map(|pilot| &pilot.sees_abyssal_traces)
            .or_else(|| self.controlled_structures.get(&observer).map(|view| &view.sees_abyssal_traces))
    }

    fn sees_abyssal_trace(&self, observer: SessionId, item_id: i64) -> bool {
        self.trace_view(observer).is_some_and(|seen| seen.contains(&item_id))
    }

    fn set_sees_abyssal_trace(&mut self, observer: SessionId, item_id: i64, seen: bool) {
        let seen_set =
            self.pilots.get_mut(&observer).map(|pilot| &mut pilot.sees_abyssal_traces).or_else(|| {
                self.controlled_structures.get_mut(&observer).map(|view| &mut view.sees_abyssal_traces)
            });
        if let Some(seen_set) = seen_set {
            if seen {
                seen_set.insert(item_id);
            } else {
                seen_set.remove(&item_id);
            }
        }
    }

    /// Inserts or confirms a public, dynamic trace entity in a normal solar-system scene.
    pub(crate) fn ensure_abyssal_trace(
        &mut self,
        trace: AbyssalTrace,
        now: i64,
    ) -> Result<(bool, Vec<Out>), String> {
        if self.abyssal.is_some() || trace.solar_system_id != self.solar_system_id() {
            return Err("ABYSSAL_TRACE_SCENE_MISMATCH".to_string());
        }
        if let Some(existing) = self.abyssal_traces.get(&trace.item_id) {
            if existing != &trace {
                return Err("ABYSSAL_TRACE_IDENTITY_CONFLICT".to_string());
            }
            return Ok((true, self.reconcile_abyssal_traces(now)));
        }
        let collision = self.wrecks.contains_key(&trace.item_id)
            || self.asteroids.contains_key(&trace.item_id)
            || self.deployables.contains_key(&trace.item_id)
            || self.structure_health.contains_key(&trace.item_id)
            || self.sim_damageable_entities.contains(&trace.item_id)
            || self.pilots.values().any(|pilot| pilot.ship.spec.ship_id == trace.item_id)
            || self.system().bodies.iter().any(|body| body.id == trace.item_id);
        if collision {
            return Err("ABYSSAL_TRACE_ENTITY_ID_CONFLICT".to_string());
        }
        if payload::add_abyssal_trace(crate::scene::stamp_at(now), &trace).is_err() {
            return Err("ABYSSAL_TRACE_BALL_INVALID".to_string());
        }
        self.abyssal_traces.insert(trace.item_id, trace);
        Ok((false, self.reconcile_abyssal_traces(now)))
    }

    /// Removes one public trace, telling only bound viewers who currently have its ball.
    pub(crate) fn remove_abyssal_trace(&mut self, item_id: i64, now: i64) -> (bool, Vec<Out>) {
        if self.abyssal_traces.remove(&item_id).is_none() {
            return (true, Vec::new());
        }
        let watchers: Vec<_> = self
            .view_sessions()
            .into_iter()
            .filter(|observer| self.sees_abyssal_trace(*observer, item_id))
            .collect();
        let viewers: Vec<_> = self.pilots.keys().chain(self.controlled_structures.keys()).copied().collect();
        for viewer in viewers {
            self.set_sees_abyssal_trace(viewer, item_id, false);
        }
        let mut out = self.stop_tracking_item(item_id, now);
        if !watchers.is_empty() {
            let removal = payload::remove_ships(self.next_stamp(now), [item_id]);
            out.extend(Self::broadcast_update(watchers, vec![removal]));
        }
        (false, out)
    }

    fn trace_changes(&self, observer: SessionId) -> (Vec<i64>, Vec<i64>) {
        // The trace map is keyed by item ID. Its iteration order is the same
        // as the two sorted sets the reconciliation would otherwise construct.
        let seen = self.trace_view(observer);
        object_changes(
            self.view_point(observer),
            self.abyssal_traces.values().map(|trace| {
                (trace.item_id, Vec3::new(trace.position[0], trace.position[1], trace.position[2]))
            }),
            |id| seen.is_some_and(|set| set.contains(&id)),
        )
    }

    /// Reconciles traces with each bound ballpark as ships move into or out of their visible grid.
    pub(crate) fn reconcile_abyssal_traces(&mut self, now: i64) -> Vec<Out> {
        self.reconcile_abyssal_traces_with(now, Self::trace_changes)
    }

    fn reconcile_abyssal_traces_with(
        &mut self,
        now: i64,
        changes: impl Fn(&Self, SessionId) -> (Vec<i64>, Vec<i64>),
    ) -> Vec<Out> {
        if self.abyssal_traces.is_empty() {
            return Vec::new();
        }
        let mut out = Vec::new();
        for observer in self.view_sessions() {
            let (gone, coming) = changes(self, observer);
            if !gone.is_empty() {
                let stamp = self.next_stamp(now);
                out.push(Self::update(observer, vec![payload::remove_ships(stamp, gone.iter().copied())]));
                for id in gone {
                    self.set_sees_abyssal_trace(observer, id, false);
                }
            }
            for id in coming {
                let Some(trace) = self.abyssal_traces.get(&id).cloned() else { continue };
                let stamp = self.next_stamp(now);
                if let Ok(added) = payload::add_abyssal_trace(stamp, &trace) {
                    self.set_sees_abyssal_trace(observer, id, true);
                    out.push(Self::update(observer, vec![added]));
                }
            }
        }
        out
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::scene::tests::{NOON, spec, structure_placement, system};
    use std::time::{Duration, Instant};

    fn baseline_changes(scene: &Scene, observer: SessionId) -> (Vec<i64>, Vec<i64>) {
        let seen: BTreeSet<i64> = scene
            .abyssal_traces
            .keys()
            .copied()
            .filter(|id| scene.sees_abyssal_trace(observer, *id))
            .collect();
        let should: BTreeSet<i64> = scene
            .abyssal_traces
            .values()
            .filter(|trace| scene.sees_place_of_trace(observer, trace))
            .map(|trace| trace.item_id)
            .collect();
        (seen.difference(&should).copied().collect(), should.difference(&seen).copied().collect())
    }

    fn make_scene(viewers: usize, traces: usize, dense: bool) -> Scene {
        let mut scene = Scene::new(system());
        for i in (0..viewers).rev() {
            let mut hull = spec();
            hull.ship_id += i as i64;
            hull.character_id += i as i64;
            let x = if dense { 10_000.0 * i as f64 } else { 100_000_000.0 * i as f64 };
            let session = 100 + i as u64;
            scene.enter_in_space(session, hull, [x, 0.0, 0.0], [1.0, 0.0, 0.0], NOON).unwrap();
            scene.bind(session, NOON);
        }
        for i in (0..traces).rev() {
            let id = 98_901 + i as i64;
            let x = if dense { 2000.0 * i as f64 } else { 100_000_000.0 * i as f64 + 2000.0 };
            let trace = AbyssalTrace {
                solar_system_id: scene.solar_system_id(),
                item_id: id,
                type_id: 48964,
                group_id: 1991,
                category_id: 2,
                owner_id: spec().owner_id,
                radius: 50.0,
                position: [x, 0.0, 0.0],
                velocity: [0.0; 3],
                direction: [1.0, 0.0, 0.0],
                target_point: None,
                speed_fraction: 0.0,
                game_mode_id: 2,
                filament_type_id: 47761,
                difficulty_tier: 1,
                expires_at_ms: i64::MAX,
            };
            // Same storage invariant as ensure_abyssal_trace; bulk setup avoids
            // reconciling each inserted trace separately in the benchmark fixture.
            scene.abyssal_traces.insert(id, trace);
        }
        scene.reconcile_abyssal_traces(NOON);
        scene
    }

    fn assert_seen(a: &Scene, b: &Scene) {
        for (session, pilot) in &a.pilots {
            assert_eq!(pilot.sees_abyssal_traces, b.pilots[session].sees_abyssal_traces);
        }
        for (session, observer) in &a.controlled_structures {
            assert_eq!(observer.sees_abyssal_traces, b.controlled_structures[session].sees_abyssal_traces);
        }
    }

    #[test]
    fn trace_view_preserves_holder_precedence_and_missing_membership() {
        let mut scene = make_scene(2, 3, false);
        let structure = |ids: [i64; 1]| crate::scene::ControlledStructureObserver {
            structure_id: 60_000_001,
            character_id: 1,
            previous_ship: None,
            needs_initial_ballpark: false,
            bound: true,
            sees: Default::default(),
            sees_wrecks: Default::default(),
            sees_abyssal_traces: ids.into_iter().collect(),
            sees_asteroids: Default::default(),
        };
        scene.pilots.get_mut(&100).unwrap().sees_abyssal_traces = [98_902].into_iter().collect();
        scene.controlled_structures.insert(200, structure([98_903]));
        // Even if a session appears in both maps, the pilot's view takes precedence.
        scene.controlled_structures.insert(100, structure([98_901]));
        assert_eq!(scene.trace_changes(100), (vec![98_902], vec![98_901]));
        assert!(scene.sees_abyssal_trace(100, 98_902));
        assert!(!scene.sees_abyssal_trace(100, 98_901));
        assert!(scene.sees_abyssal_trace(200, 98_903));
        assert!(scene.trace_view(999).is_none());
        assert!(!scene.sees_abyssal_trace(999, 98_903));
    }

    #[test]
    fn tick_perf_trace_deltas_match_two_sorted_sets() {
        let (mut candidate, mut baseline) = (make_scene(6, 9, false), make_scene(6, 9, false));
        for scene in [&mut candidate, &mut baseline] {
            let mut placement = structure_placement(scene, NOON);
            placement.position = [0.0, 0.0, 0.0];
            let structure_id = placement.structure_id;
            scene.place_structure(placement, NOON);
            scene.control_structure(
                200,
                scene.solar_system_id(),
                structure_id,
                spec().character_id + 100,
                true,
                1,
                NOON,
            );
            scene.bind(200, NOON);
        }
        for tick in 0..10 {
            let now = NOON + (tick + 1) * 10_000_000;
            for scene in [&mut candidate, &mut baseline] {
                match tick {
                    1 | 7 => {
                        scene.pilots.get_mut(&100).unwrap().ship.position = Vec3::new(100_000_000.0, 0.0, 0.0)
                    }
                    2 | 8 => scene.pilots.get_mut(&100).unwrap().ship.position = Vec3::ZERO,
                    3 => {
                        let pilot = scene.pilots.get_mut(&101).unwrap();
                        pilot.ship.position = Vec3::new(155_000_000.0, 0.0, 0.0);
                        pilot.flight = Some(crate::flight::Flight::begin_gate(
                            now,
                            Vec3::new(2e9, 0.0, 0.0),
                            &mut pilot.ship,
                        ));
                    }
                    5 => scene.pilots.get_mut(&101).unwrap().flight = None,
                    _ => {}
                }
            }
            let expected = baseline.reconcile_abyssal_traces_with(now, baseline_changes);
            let actual = candidate.reconcile_abyssal_traces(now);
            assert_eq!(actual, expected, "trace notifications at tick {tick}");
            assert_seen(&candidate, &baseline);
            if tick == 1 || tick == 3 {
                assert!(!actual.is_empty());
            }
        }
        let now = NOON + 11 * 10_000_000;
        assert_eq!(candidate.remove_abyssal_trace(98_901, now), baseline.remove_abyssal_trace(98_901, now));
        assert_seen(&candidate, &baseline);
    }

    #[test]
    #[ignore = "performance benchmark; run explicitly"]
    fn tick_perf_trace_delta_benchmark() {
        for (viewers, traces) in [(16, 16), (64, 128), (64, 512)] {
            for (dense, moving) in [(false, false), (true, false), (false, true), (true, true)] {
                let (mut candidate, mut baseline) =
                    (make_scene(viewers, traces, dense), make_scene(viewers, traces, dense));
                let (mut candidate_time, mut baseline_time) = (Duration::ZERO, Duration::ZERO);
                for round in 0..6 {
                    let mut measure = |scene: &mut Scene, compact: bool| {
                        let begin = Instant::now();
                        for tick in 0..50 {
                            let now = NOON + (round * 50 + tick + 1) * 10_000_000;
                            if moving {
                                scene.pilots.get_mut(&100).unwrap().ship.position.x =
                                    if tick % 2 == 0 { 100_000_000.0 } else { 0.0 };
                            }
                            let out = if compact {
                                scene.reconcile_abyssal_traces(now)
                            } else {
                                scene.reconcile_abyssal_traces_with(now, baseline_changes)
                            };
                            std::hint::black_box(out);
                        }
                        if compact {
                            candidate_time += begin.elapsed();
                        } else {
                            baseline_time += begin.elapsed();
                        }
                    };
                    if round % 2 == 0 {
                        measure(&mut baseline, false);
                        measure(&mut candidate, true);
                    } else {
                        measure(&mut candidate, true);
                        measure(&mut baseline, false);
                    }
                    assert_seen(&candidate, &baseline);
                }
                eprintln!(
                    "Trace deltas {viewers} viewers {traces} traces dense={dense} moving={moving}: direct {candidate_time:?}, sets {baseline_time:?}"
                );
            }
        }
    }
}
