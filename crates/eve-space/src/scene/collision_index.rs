use eve_destiny::Vec3;

#[derive(Clone, Copy, Debug)]
pub(super) struct Bounds {
    lo: [f64; 3],
    hi: [f64; 3],
}

impl Bounds {
    const EMPTY: Self = Self { lo: [f64::INFINITY; 3], hi: [f64::NEG_INFINITY; 3] };

    pub(super) fn sphere(position: Vec3, radius: f64) -> Self {
        if !super::finite_vector(position) || radius <= 0.0 || radius.is_nan() {
            return Self::EMPTY;
        }
        let axes = [position.x, position.y, position.z];
        Self { lo: axes.map(|p| (p - radius).next_down()), hi: axes.map(|p| (p + radius).next_up()) }
    }

    pub(super) fn path(from: Vec3, to: Vec3, radius: f64) -> Self {
        // The swept quadratic can round a near miss to a hit (especially for long paths).
        // Use a loose travel bound: a root in [0,1] requires c <= -2 * approach.
        // L1 travel bounds Euclidean travel, including a path shortened to a common start.
        let travel = (to.x - from.x).abs() + (to.y - from.y).abs() + (to.z - from.z).abs();
        let reach = 4.0 * (radius + travel).max(f64::MIN_POSITIVE.sqrt());
        Self::sphere(from, reach).union(Self::sphere(to, reach))
    }

    fn union(self, other: Self) -> Self {
        Self {
            lo: std::array::from_fn(|i| self.lo[i].min(other.lo[i])),
            hi: std::array::from_fn(|i| self.hi[i].max(other.hi[i])),
        }
    }

    fn overlaps(self, other: Self) -> bool {
        self.lo[0] <= self.hi[0]
            && other.lo[0] <= other.hi[0]
            && (0..3).all(|i| self.lo[i] <= other.hi[i] && other.lo[i] <= self.hi[i])
    }
}

/// Leaves are ordered in space. A disjoint branch skips a whole range;
/// after a bump only the changed leaves and their ancestors need refitting.
#[derive(Debug, Default)]
pub(super) struct CollisionIndex {
    nodes: Vec<Bounds>,
    slots: Vec<usize>,
    order: Vec<usize>,
}

/// The cached celestial tree only exposes queries: its leaves never need refitting.
#[derive(Debug, Default)]
pub(super) struct StaticCollisionIndex(CollisionIndex);

impl StaticCollisionIndex {
    pub(super) fn new(bounds: impl ExactSizeIterator<Item = Bounds>) -> Self {
        Self(CollisionIndex::build::<false>(bounds))
    }

    pub(super) fn candidates(&self, bounds: Bounds, start: usize, hits: &mut Vec<usize>) {
        self.0.candidates(bounds, start, hits);
    }
}

impl CollisionIndex {
    pub(super) fn new(bounds: impl ExactSizeIterator<Item = Bounds>) -> Self {
        Self::build::<true>(bounds)
    }

    fn build<const REVERSE: bool>(bounds: impl ExactSizeIterator<Item = Bounds>) -> Self {
        let count = bounds.len();
        let leaves = count.next_power_of_two();
        let mut nodes = vec![Bounds::EMPTY; 2 * leaves];
        // The internal nodes have not been built yet. Stage the unsorted bounds in
        // that storage; the sorted leaves occupy the disjoint second half.
        for (slot, bound) in nodes[..count].iter_mut().zip(bounds) {
            *slot = bound;
        }
        let mut order: Vec<_> = (0..count).collect();
        let extent = nodes[..count].iter().copied().fold(Bounds::EMPTY, Bounds::union);
        // Equal coordinates are common on a grid. Keep those leaves close on the next widest axis too.
        let mut axes = [0, 1, 2];
        axes.sort_unstable_by(|&a, &b| {
            (extent.hi[a] - extent.lo[a]).total_cmp(&(extent.hi[b] - extent.lo[b]))
        });
        let [_, secondary, primary] = axes;
        order.sort_unstable_by(|&a, &b| {
            nodes[a].lo[primary]
                .total_cmp(&nodes[b].lo[primary])
                .then_with(|| nodes[a].lo[secondary].total_cmp(&nodes[b].lo[secondary]))
        });
        let mut slots = if REVERSE { vec![0; count] } else { Vec::new() };
        for (i, &original) in order.iter().enumerate() {
            nodes[leaves + i] = nodes[original];
            if REVERSE {
                slots[original] = leaves + i;
            }
        }
        nodes[0] = Bounds::EMPTY;
        for i in (1..leaves).rev() {
            nodes[i] = nodes[2 * i].union(nodes[2 * i + 1]);
        }
        Self { nodes, slots, order }
    }

    pub(super) fn leaf_bounds(&self, index: usize) -> Bounds {
        self.nodes[self.slots[index]]
    }

    pub(super) fn update(&mut self, index: usize, bounds: Bounds) {
        let mut i = self.slots[index];
        self.nodes[i] = bounds;
        while i > 1 {
            i /= 2;
            self.nodes[i] = self.nodes[2 * i].union(self.nodes[2 * i + 1]);
        }
    }

    pub(super) fn candidates(&self, bounds: Bounds, start: usize, hits: &mut Vec<usize>) {
        hits.clear();
        self.visit(1, bounds, start, hits);
        hits.sort_unstable();
    }

    fn visit(&self, node: usize, bounds: Bounds, start: usize, hits: &mut Vec<usize>) {
        if !self.nodes[node].overlaps(bounds) {
            return;
        }
        let leaves = self.nodes.len() / 2;
        if node >= leaves {
            let i = self.order[node - leaves];
            if i >= start {
                hits.push(i);
            }
        } else {
            self.visit(2 * node, bounds, start, hits);
            self.visit(2 * node + 1, bounds, start, hits);
        }
    }
}

// A bump can push a ship into a previously disjoint candidate. Finish this one row
// in original order; the next row queries the refitted tree again.
pub(super) struct Candidates<'a> {
    hits: std::slice::Iter<'a, usize>,
    rest: std::ops::Range<usize>,
}

impl<'a> Candidates<'a> {
    pub(super) fn new(hits: &'a [usize]) -> Self {
        Self { hits: hits.iter(), rest: 0..0 }
    }

    pub(super) fn after_bump(&mut self, next: usize, len: usize) {
        self.hits = [].iter();
        self.rest = next..len;
    }
}

#[cfg(test)]
#[test]
fn crowded_grid_candidates_match_ordered_scan() {
    use std::hint::black_box;
    use std::time::Instant;

    for count in [16, 512, 2048] {
        let bodies: Vec<_> = (0..count)
            .map(|i| {
                let cell = (i * 137) % count;
                let position = Vec3::new((cell % 32) as f64 * 16.0, (cell / 32) as f64 * 16.0, 0.0);
                Bounds::sphere(position, 10.0)
            })
            .collect();
        let mut hits = Vec::new();
        let index = CollisionIndex::new(bodies.iter().copied());
        for (i, &body) in bodies.iter().enumerate() {
            index.candidates(body, i + 1, &mut hits);
            let expected: Vec<_> = (i + 1..count).filter(|&j| body.overlaps(bodies[j])).collect();
            assert_eq!(hits, expected);
        }
        let mut samples = [0; 21];
        for sample in &mut samples {
            let start = Instant::now();
            let index = CollisionIndex::new(black_box(&bodies).iter().copied());
            for (i, &body) in bodies.iter().enumerate() {
                index.candidates(body, i + 1, &mut hits);
                black_box(&hits);
            }
            *sample = start.elapsed().as_nanos();
        }
        samples.sort_unstable();
        eprintln!("bodies={count} build_and_query_median_ns={}", samples[samples.len() / 2]);
    }
}

impl Iterator for Candidates<'_> {
    type Item = usize;
    fn next(&mut self) -> Option<usize> {
        self.hits.next().copied().or_else(|| self.rest.next())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::hint::black_box;
    use std::time::{Duration, Instant};

    fn baseline(bounds: impl ExactSizeIterator<Item = Bounds>) -> CollisionIndex {
        let bounds: Vec<_> = bounds.collect();
        let leaves = bounds.len().next_power_of_two();
        let mut order: Vec<_> = (0..bounds.len()).collect();
        let extent = bounds.iter().copied().fold(Bounds::EMPTY, Bounds::union);
        // Equal coordinates are common on a grid. Keep those leaves close on the next widest axis too.
        let mut axes = [0, 1, 2];
        axes.sort_unstable_by(|&a, &b| {
            (extent.hi[a] - extent.lo[a]).total_cmp(&(extent.hi[b] - extent.lo[b]))
        });
        let [_, secondary, primary] = axes;
        order.sort_unstable_by(|&a, &b| {
            bounds[a].lo[primary]
                .total_cmp(&bounds[b].lo[primary])
                .then_with(|| bounds[a].lo[secondary].total_cmp(&bounds[b].lo[secondary]))
        });
        let mut nodes = vec![Bounds::EMPTY; 2 * leaves];
        let mut slots = vec![0; bounds.len()];
        for (i, &original) in order.iter().enumerate() {
            nodes[leaves + i] = bounds[original];
            slots[original] = leaves + i;
        }
        for i in (1..leaves).rev() {
            nodes[i] = nodes[2 * i].union(nodes[2 * i + 1]);
        }
        CollisionIndex { nodes, slots, order }
    }

    fn assert_same(candidate: &CollisionIndex, baseline: &CollisionIndex) {
        assert_eq!(candidate.order, baseline.order);
        assert_eq!(candidate.slots, baseline.slots);
        assert_eq!(candidate.nodes.len(), baseline.nodes.len());
        for (a, b) in candidate.nodes.iter().zip(&baseline.nodes) {
            assert_eq!(a.lo.map(f64::to_bits), b.lo.map(f64::to_bits));
            assert_eq!(a.hi.map(f64::to_bits), b.hi.map(f64::to_bits));
        }
    }

    #[test]
    fn static_bvh_has_no_reverse_slots_and_preserves_query_order() {
        for count in [0, 1, 2, 3, 15, 16, 17, 56, 64, 65, 512, 513] {
            let bounds: Vec<_> = (0..count)
                .map(|i| {
                    if i % 11 == 10 {
                        Bounds::EMPTY
                    } else {
                        Bounds::sphere(Vec3::new((i % 19) as f64 * 16.0, (i % 13) as f64, 0.0), 8.0)
                    }
                })
                .collect();
            let dynamic = CollisionIndex::new(bounds.iter().copied());
            let static_index = StaticCollisionIndex::new(bounds.iter().copied());
            assert_eq!(static_index.0.slots.capacity(), 0);
            assert_eq!(static_index.0.order, dynamic.order);
            assert_eq!(static_index.0.nodes.len(), dynamic.nodes.len());
            for (a, b) in static_index.0.nodes.iter().zip(&dynamic.nodes) {
                assert_eq!(a.lo.map(f64::to_bits), b.lo.map(f64::to_bits));
                assert_eq!(a.hi.map(f64::to_bits), b.hi.map(f64::to_bits));
            }
            let (mut a, mut b) = (Vec::new(), Vec::new());
            for (i, bound) in bounds.iter().copied().enumerate() {
                for start in [0, i + 1] {
                    dynamic.candidates(bound, start, &mut a);
                    static_index.candidates(bound, start, &mut b);
                    assert_eq!(a, b);
                }
            }
        }
    }

    #[test]
    fn tick_perf_bvh_staging_preserves_tree_and_query_order() {
        for count in [0, 1, 3, 16, 17, 64, 512] {
            let bodies: Vec<_> = (0..count)
                .map(|i| {
                    let x = ((i * 137) % 37) as f64 * 16.0;
                    let y = ((i * 61) % 13) as f64 * 16.0;
                    if i == 3 {
                        Bounds::EMPTY
                    } else if i == 7 {
                        Bounds::sphere(Vec3::new(f64::NAN, 0.0, 0.0), 10.0)
                    } else if i == 11 {
                        Bounds::sphere(Vec3::new(-0.0, 0.0, 0.0), 10.0)
                    } else {
                        Bounds::sphere(Vec3::new(x, y, 0.0), 10.0)
                    }
                })
                .collect();
            let mut expected = baseline(bodies.iter().copied());
            let mut actual = CollisionIndex::new(bodies.iter().copied());
            assert_same(&actual, &expected);
            let (mut actual_hits, mut expected_hits) = (Vec::new(), Vec::new());
            for (i, body) in bodies.iter().copied().enumerate() {
                actual.candidates(body, i + 1, &mut actual_hits);
                expected.candidates(body, i + 1, &mut expected_hits);
                assert_eq!(actual_hits, expected_hits);
                let moved = Bounds::sphere(Vec3::new(i as f64 * 10.0, -1.0, 0.0), 30.0);
                actual.update(i, moved);
                expected.update(i, moved);
                assert_same(&actual, &expected);
            }

            // Measure the full tree construction + ordered broad-phase queries;
            // compare in AB/BA order so transient CPU load doesn't favor one path.
            let (mut actual_time, mut expected_time) = (Duration::ZERO, Duration::ZERO);
            for round in 0..6 {
                let mut measure = |compact: bool| {
                    let begin = Instant::now();
                    for _ in 0..20 {
                        let index = if compact {
                            CollisionIndex::new(black_box(&bodies).iter().copied())
                        } else {
                            baseline(black_box(&bodies).iter().copied())
                        };
                        for (i, body) in bodies.iter().copied().enumerate() {
                            index.candidates(body, i + 1, &mut actual_hits);
                            black_box(&actual_hits);
                        }
                    }
                    if compact {
                        actual_time += begin.elapsed();
                    } else {
                        expected_time += begin.elapsed();
                    }
                };
                if round % 2 == 0 {
                    measure(false);
                    measure(true);
                } else {
                    measure(true);
                    measure(false);
                }
            }
            eprintln!("BVH {count} bodies: staged {actual_time:?}, standalone {expected_time:?}");
        }
    }
}
