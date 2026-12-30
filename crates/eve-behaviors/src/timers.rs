//! Timers that send their id to a channel when they start and `None` when they run out (`behaviors/timers/__init__.py`). The client sleeps a tasklet

use std::collections::BTreeMap;

use crate::blackboards::Address;

/// A timer: what channel it tells, and when it runs out.
#[derive(Debug, Clone, PartialEq)]
pub struct Timer {
    pub id: i64,
    pub due: i64,
    pub scope_id: i64,
    pub address: Address,
}

/// The timers that are running.
#[derive(Debug, Clone)]
pub struct TimerManager {
    active: BTreeMap<i64, Timer>,
    next_id: i64,
    /// Lower bound on the next deadline; cancellation may leave it earlier than the actual deadline.
    earliest_possible_due: Option<i64>,
}

impl Default for TimerManager {
    fn default() -> Self {
        Self::new()
    }
}

impl TimerManager {
    pub fn new() -> Self {
        Self { active: BTreeMap::new(), next_id: 1, earliest_possible_due: None }
    }

    /// `StartTimer(time, channel)`: a timer that runs out `seconds` from `now` (in ticks of `unit` a second). Returns its id (which the caller
    /// sends to the channel, as the client's `Timer.__init__` does).
    pub fn start_timer(&mut self, now: i64, ticks: i64, scope_id: i64, address: Address) -> i64 {
        let id = self.next_id;
        self.next_id += 1;
        let due = now + ticks;
        self.active.insert(id, Timer { id, due, scope_id, address });
        self.earliest_possible_due =
            Some(self.earliest_possible_due.map_or(due, |earliest| earliest.min(due)));
        id
    }

    /// `RemoveTimer`.
    pub fn remove_timer(&mut self, id: i64) -> Option<Timer> {
        let timer = self.active.remove(&id)?;
        if self.active.is_empty() {
            self.earliest_possible_due = None;
        }
        Some(timer)
    }

    /// `ClearTimer(timerID)` (stopping it, and telling the channel `None`, is for the caller: it gets the timer back).
    pub fn clear_timer(&mut self, id: i64) -> Option<Timer> {
        self.remove_timer(id)
    }

    /// The timers that have run out by `now`, earliest first; they are taken off (the caller tells their channels `None`).
    pub fn take_due(&mut self, now: i64) -> Vec<Timer> {
        if self.earliest_possible_due.is_none_or(|due| due > now) {
            return Vec::new();
        }
        let mut earliest = None::<i64>;
        let mut due: Vec<Timer> = self
            .active
            .extract_if(.., |_, timer| {
                if timer.due <= now {
                    true
                } else {
                    earliest = Some(earliest.map_or(timer.due, |due| due.min(timer.due)));
                    false
                }
            })
            .map(|(_, timer)| timer)
            .collect();
        self.earliest_possible_due = earliest;
        due.sort_by_key(|t| (t.due, t.id));
        due
    }

    /// When the first timer to run out does.
    pub fn next_due(&self) -> Option<i64> {
        self.active.values().map(|timer| timer.due).min()
    }

    pub fn active_count(&self) -> usize {
        self.active.len()
    }

    pub fn is_active(&self, id: i64) -> bool {
        self.active.contains_key(&id)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::blackboards::ScopeType;

    fn address() -> Address {
        Address::new(ScopeType::Item, "T")
    }

    #[test]
    fn timers_get_ids_from_one_and_run_out_in_the_order_they_are_due() {
        let mut timers = TimerManager::new();
        let a = timers.start_timer(0, 100, 5, address());
        let b = timers.start_timer(0, 50, 5, address());
        assert_eq!((a, b), (1, 2));
        let mut default = TimerManager::default();
        assert_eq!(default.start_timer(0, 100, 5, address()), a);
        assert_eq!(default.start_timer(0, 50, 5, address()), b);
        assert!(timers.take_due(49).is_empty());
        assert_eq!(timers.take_due(100).iter().map(|t| t.id).collect::<Vec<_>>(), [2, 1]);
        assert_eq!(timers.active_count(), 0);
    }

    #[test]
    fn due_timers_move_channels_and_keep_deadlines_after_cancellations() {
        let mut timers = TimerManager::new();
        let first = timers.start_timer(0, 5, 7, address());
        let name = Address::new(ScopeType::EntityGroup, "owned timer channel");
        let name_ptr = name.name.as_ptr();
        let second = timers.start_timer(0, 20, 9, name);
        let third = timers.start_timer(0, 15, 7, address());
        let fourth = timers.start_timer(0, 20, 7, address());
        let last = timers.start_timer(0, 30, 7, address());
        assert!(timers.remove_timer(first).is_some());
        assert_eq!(timers.next_due(), Some(15));
        assert!(timers.take_due(5).is_empty(), "a cancelled earliest timer does not fire");
        assert_eq!(timers.earliest_possible_due, Some(15));
        let due = timers.take_due(20);
        assert_eq!(due.iter().map(|timer| timer.id).collect::<Vec<_>>(), [third, second, fourth]);
        assert_eq!(due[1].scope_id, 9);
        assert_eq!(due[1].address.scope_type, ScopeType::EntityGroup);
        assert_eq!(due[1].address.name, "owned timer channel");
        assert_eq!(due[1].address.name.as_ptr(), name_ptr, "the original channel is moved");
        assert!(timers.take_due(20).is_empty());
        assert_eq!(timers.next_due(), Some(30));
        assert_eq!(timers.earliest_possible_due, Some(30));
        assert!(timers.clear_timer(last).is_some());
        assert!(timers.earliest_possible_due.is_none());
        let replacement = timers.start_timer(20, 2, 7, address());
        assert!(timers.take_due(21).is_empty());
        assert_eq!(timers.take_due(22)[0].id, replacement);
        assert_eq!(timers.active_count(), 0);
        assert!(timers.next_due().is_none());
    }

    #[test]
    fn a_timer_that_is_cleared_does_not_run_out() {
        let mut timers = TimerManager::new();
        let a = timers.start_timer(0, 10, 5, address());
        assert!(timers.is_active(a));
        assert!(timers.clear_timer(a).is_some());
        assert!(timers.clear_timer(a).is_none(), "clearing a timer that is gone does nothing");
        assert!(timers.take_due(1_000).is_empty());
    }
}
