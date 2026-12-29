use std::collections::HashMap;

/// Static size classification with three distinct states: unknown, noncapital and capital.
#[derive(Debug)]
pub(crate) enum CapitalSizes {
    Dense { first: i32, states: Box<[u64]> },
    Sparse(HashMap<i32, bool>),
}

impl Default for CapitalSizes {
    fn default() -> Self {
        Self::Sparse(HashMap::new())
    }
}

impl CapitalSizes {
    pub(crate) fn from_type_ids(ids: impl Iterator<Item = i32> + Clone) -> Self {
        let (mut first, mut last, mut count) = (i32::MAX, i32::MIN, 0u64);
        for id in ids.clone() {
            first = first.min(id);
            last = last.max(id);
            count += 1;
        }
        if count != 0 {
            let span = (i64::from(last) - i64::from(first) + 1) as u64;
            // Each state consumes two bits. Don't allocate a dense table for
            // a widely dispersed set of IDs, including synthetic extremes.
            if span <= count.saturating_mul(16) {
                let mut states = vec![0u64; span.div_ceil(32) as usize].into_boxed_slice();
                for id in ids {
                    let (word, shift) = Self::position(first, id).expect("ID is in the measured range");
                    states[word] |= 1 << shift;
                }
                return Self::Dense { first, states };
            }
        }
        Self::Sparse(ids.map(|id| (id, false)).collect())
    }

    fn position(first: i32, id: i32) -> Option<(usize, usize)> {
        let offset = usize::try_from(i64::from(id) - i64::from(first)).ok()?;
        Some((offset / 32, (offset % 32) * 2))
    }

    pub(crate) fn mark_capital(&mut self, id: i32) {
        match self {
            Self::Dense { first, states } => {
                if let Some((word, shift)) = Self::position(*first, id)
                    && let Some(state) = states.get_mut(word)
                    && (*state >> shift) & 3 != 0
                {
                    *state = (*state & !(3 << shift)) | (2 << shift);
                }
            }
            Self::Sparse(sizes) => {
                if let Some(size) = sizes.get_mut(&id) {
                    *size = true;
                }
            }
        }
    }

    pub(crate) fn get(&self, id: &i32) -> Option<&bool> {
        match self {
            Self::Dense { first, states } => {
                let (word, shift) = Self::position(*first, *id)?;
                match (states.get(word)? >> shift) & 3 {
                    1 => Some(&false),
                    2 => Some(&true),
                    _ => None,
                }
            }
            Self::Sparse(sizes) => sizes.get(id),
        }
    }

    #[cfg(test)]
    pub(crate) fn from_flags(flags: HashMap<i32, bool>) -> Self {
        let mut sizes = Self::from_type_ids(flags.keys().copied());
        for (id, capital) in flags {
            if capital {
                sizes.mark_capital(id);
            }
        }
        sizes
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn dense_and_sparse_sizes_preserve_unknown_false_and_true() {
        for ids in [vec![-33, -1, 0, 31, 32, 33], vec![i32::MIN, -1, 0, i32::MAX]] {
            let mut sizes = CapitalSizes::from_type_ids(ids.iter().copied());
            let mut reference: HashMap<_, _> = ids.iter().copied().map(|id| (id, false)).collect();
            assert_eq!(matches!(sizes, CapitalSizes::Dense { .. }), ids.len() == 6);
            for id in [-33, -32, 0, 31, 32, 35, i32::MIN, i32::MAX] {
                sizes.mark_capital(id);
                if let Some(size) = reference.get_mut(&id) {
                    *size = true;
                }
            }
            for id in (-36..38).chain([i32::MIN, i32::MAX]) {
                assert_eq!(sizes.get(&id), reference.get(&id), "type {id}");
            }
        }
        assert_eq!(CapitalSizes::default().get(&0), None);
    }
}
