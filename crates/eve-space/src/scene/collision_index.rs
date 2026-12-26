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

impl CollisionIndex {
    pub(super) fn new(bounds: impl ExactSizeIterator<Item = Bounds>) -> Self {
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
        Self { nodes, slots, order }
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
