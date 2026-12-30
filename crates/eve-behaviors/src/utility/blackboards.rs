//! `behaviors/utility/blackboards.py`.

use crate::blackboards::Address;
pub use crate::env::ResponseThresholds;
use crate::tree::TaskCtx;
use crate::value::Value;

/// The sorted-integer fast path is restricted to large, dense lists.
#[inline]
fn dense_sorted_int_ids(existing: &[Value], detected: &[Value]) -> bool {
    existing.len() >= 128
        && detected.len() >= existing.len() / 4
        && detected
            .windows(2)
            .all(|pair| matches!((&pair[0], &pair[1]), (Value::Int(a), Value::Int(b)) if a < b))
        && existing
            .windows(2)
            .all(|pair| matches!((&pair[0], &pair[1]), (Value::Int(a), Value::Int(b)) if a <= b))
}

/// Dense, sorted integer ID sets can be checked by a linear merge without allocating a second set.
fn all_detected_ids_present(existing: &[Value], detected: &[Value]) -> bool {
    if dense_sorted_int_ids(existing, detected) {
        let mut at = 0;
        for value in detected {
            let Value::Int(wanted) = value else { unreachable!("validated integer list") };
            while matches!(existing.get(at), Some(Value::Int(id)) if id < wanted) {
                at += 1;
            }
            if existing.get(at) != Some(value) {
                return false;
            }
        }
        return true;
    }
    // Keep the original Rust equality (not Python numeric coercion) for arbitrary values.
    detected.iter().all(|id| existing.contains(id))
}

/// Only entered after detecting a change, keeping the frequent unchanged path separate.
#[inline(never)]
fn append_missing_ids(current: &mut Value, detected: &[Value]) {
    let Value::Set(existing) = current else { unreachable!("existing set") };
    if dense_sorted_int_ids(existing, detected) {
        let original_len = existing.len();
        let mut at = 0;
        for value in detected {
            let Value::Int(wanted) = value else { unreachable!("validated integer list") };
            while at < original_len && matches!(existing.get(at), Some(Value::Int(id)) if id < wanted) {
                at += 1;
            }
            if at == original_len || existing.get(at) != Some(value) {
                // Keep the original authored order; even a smaller new ID is appended.
                existing.push(Value::Int(*wanted));
            }
        }
        return;
    }
    for id in detected {
        current.set_add(id.clone());
    }
}

/// Returns whether the current set should be sent again, including the legacy strict-equality rule.
fn update_existing_ids(current: &mut Value, detected: &[Value]) -> bool {
    let Value::Set(existing) = current else { unreachable!("existing set") };
    if all_detected_ids_present(existing, detected) {
        return false;
    }
    append_missing_ids(current, detected);
    true
}

/// `update_blackboard_set_if_changed`: adds ids to the set on a channel and tells the channel, unless they were all in it already. The set on the
/// channel is one object that every reader shares, so it is changed in place before it is sent again.
pub fn update_blackboard_set_if_changed(
    t: &mut TaskCtx<'_, '_>,
    detected_ids: &[Value],
    address: &Address,
) -> bool {
    let initial_set = || (!detected_ids.is_empty()).then(|| Value::set(detected_ids.iter().cloned()));
    let update = t.with_channel(address, |channel| match channel.last_value_mut() {
        None | Some(Value::None) => initial_set(),
        Some(current @ Value::Set(_)) => {
            // The last stored set grows before the new message is sent, just as it did before.
            update_existing_ids(current, detected_ids).then(|| current.clone())
        }
        Some(_) => Some(Value::Set(Vec::new())),
    });
    // A missing scope or deleted blackboard raised above. Preserve the former None-value
    // fallback, including the return flag and attempted send when there are detected IDs.
    let Some(id_set) = update.unwrap_or_else(initial_set) else { return false };
    t.send_blackboard_value(address, id_set);
    true
}

/// What `add_to_set_on_channel` did.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SetAdd {
    Added,
    AlreadyThere,
    /// The blackboard is gone (only for a task that catches it).
    Deleted,
}

/// The pattern of `combatSet = GetLastBlackboardValue(address) or set(); if id not in combatSet: combatSet.add(id); SendBlackboardValue(address,
/// combatSet)`: the set on the channel is changed in place (every holder of it sees the change) and sent again. A task that catches
/// `BlackboardDeletedError` says so with `catch_deleted`.
pub fn add_to_set_on_channel(
    t: &mut TaskCtx<'_, '_>,
    address: &Address,
    id: Value,
    catch_deleted: bool,
) -> SetAdd {
    let mut id = Some(id);
    let update = |channel: &mut crate::blackboards::MessageChannel| {
        let id = id.take().expect("channel callback runs once");
        match channel.last_value_mut() {
            Some(last) if last.truthy() => {
                // A set insertion checks Python membership itself. Other truthy values
                // retain the original membership and unchanged-send behavior.
                if matches!(last, Value::Set(_)) {
                    return last.set_add(id).then(|| last.clone());
                }
                (!last.contains(&id)).then(|| last.clone())
            }
            _ => Some(Value::set([id])),
        }
    };
    let result = if catch_deleted {
        match t.with_channel_unless_deleted(address, update) {
            Ok(value) => value,
            Err(_) => return SetAdd::Deleted,
        }
    } else {
        t.with_channel(address, update)
    };
    let Some(set) = result.unwrap_or_else(|| Some(Value::set([id.expect("channel unavailable")]))) else {
        return SetAdd::AlreadyThere;
    };
    t.send_blackboard_value(address, set);
    SetAdd::Added
}

/// A task that changes the value it got from a channel, and sends it again: what it changed is what the channel holds already (the client's object
/// is one). `value` is what the object is after the change.
pub fn update_stored_value(t: &mut TaskCtx<'_, '_>, address: &Address, value: &Value) {
    let in_place = value.clone();
    t.with_channel(address, |channel| {
        if let Some(last) = channel.last_value_mut() {
            *last = in_place;
        }
    });
}

/// `get_response_thresholds(task)`: the server works them out for the entity from its blackboards (`npcs.server.components`), `None` when it has none.
pub fn get_response_thresholds(t: &mut TaskCtx<'_, '_>) -> Option<ResponseThresholds> {
    let item = t.my_item_id()?;
    let group = t.ctx().my_entity_group_id;
    t.world().response_thresholds(item, group)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::blackboards::ScopeType;
    use crate::tree::tests::with_task;

    fn addr() -> Address {
        Address::new(ScopeType::Item, "SEEN")
    }

    #[test]
    fn single_id_insert_matches_original_values_history_and_errors() {
        use crate::blackboards::{Observer, item_scope};

        fn reference_add(
            t: &mut TaskCtx<'_, '_>,
            address: &Address,
            id: Value,
            catch_deleted: bool,
        ) -> SetAdd {
            let last = if catch_deleted {
                match t.get_last_blackboard_value_unless_deleted(address) {
                    Ok(value) => value,
                    Err(_) => return SetAdd::Deleted,
                }
            } else {
                t.get_last_blackboard_value(address)
            };
            let stored = last.truthy();
            let mut set = if stored { last } else { Value::set(std::iter::empty()) };
            if set.contains(&id) {
                return SetAdd::AlreadyThere;
            }
            set.set_add(id);
            if stored {
                t.with_channel(address, |channel| {
                    if let Some(last) = channel.last_value_mut() {
                        *last = set.clone();
                    }
                });
            }
            t.send_blackboard_value(address, set);
            SetAdd::Added
        }

        let observer = Observer { tree: 99, task: 1, handler: 0 };
        let cases = [
            Value::None,
            Value::Set(Vec::new()),
            Value::Set((0..512).map(Value::Int).collect()),
            Value::Set(vec![Value::Bool(true), Value::Int(i64::MAX)]),
            Value::List(vec![Value::Int(1)]),
            Value::Dict(vec![(Value::Int(1), Value::from("value"))]),
            Value::Int(7),
            Value::List(Vec::new()),
        ];
        for initial in cases {
            for id in [Value::Int(1), Value::Int(512), Value::Float(1.0), Value::from("nested")] {
                for catch_deleted in [false, true] {
                    let run = |reference: bool| {
                        let initial = initial.clone();
                        let id = id.clone();
                        with_task(
                            |_| {},
                            move |t| {
                                t.with_channel(&addr(), |c| c.add_observer(observer));
                                t.send_blackboard_value(&addr(), initial);
                                let add = if reference { reference_add } else { add_to_set_on_channel };
                                let result = add(t, &addr(), id, catch_deleted);
                                let history = t.with_channel(&addr(), |c| c.messages()).unwrap();
                                (result, history)
                            },
                        )
                    };
                    let (old, old_answer) = run(true);
                    let (new, new_answer) = run(false);
                    assert_eq!(old_answer, new_answer);
                    assert_eq!(old.last_error, new.last_error);
                    assert_eq!(format!("{:?}", old.shared.pending), format!("{:?}", new.shared.pending));
                }
            }
        }
        for deleted in [false, true] {
            for catch_deleted in [false, true] {
                let run = |reference: bool| {
                    with_task(
                        move |rig| {
                            if deleted {
                                rig.shared.blackboards.get_blackboard(item_scope(1)).unwrap();
                                rig.shared.blackboards.remove_blackboard(item_scope(1));
                            }
                        },
                        move |t| {
                            let address =
                                if deleted { addr() } else { Address::new(ScopeType::Dungeon, "absent") };
                            let add = if reference { reference_add } else { add_to_set_on_channel };
                            add(t, &address, Value::Int(1), catch_deleted)
                        },
                    )
                };
                let (old, old_answer) = run(true);
                let (new, new_answer) = run(false);
                assert_eq!(old_answer, new_answer);
                assert_eq!(old.last_error, new.last_error);
            }
        }
    }

    #[test]
    fn sorted_id_merge_matches_linear_updates_for_dense_and_fallback_inputs() {
        let sorted: Vec<_> = (0..512).map(Value::Int).collect();
        let mut unsorted = sorted.clone();
        unsorted.swap(0, 511);
        let mut mixed = sorted.clone();
        mixed[1] = Value::Bool(true);
        let mut duplicate = sorted.clone();
        duplicate[1] = Value::Int(0);
        let mut missing = sorted.clone();
        missing[511] = Value::Int(512);
        let mut reversed = sorted.clone();
        reversed.reverse();
        let mut typed = sorted.clone();
        typed[1] = Value::Bool(true);
        let below: Vec<_> = (-1..512).map(Value::Int).collect();
        let even: Vec<_> = (0..512).map(|id| Value::Int(id * 2)).collect();

        for existing in [&sorted, &unsorted, &mixed, &duplicate, &even] {
            for detected in [
                &sorted[..],
                &sorted[0..128],
                &sorted[0..16],
                &sorted[0..0],
                &missing[..],
                &reversed[..],
                &typed[..],
                &duplicate[..],
                &below[..],
                &even[..],
            ] {
                let expected_changed = !detected.iter().all(|id| existing.contains(id));
                let mut expected = Value::Set(existing.clone());
                if expected_changed {
                    for id in detected {
                        expected.set_add(id.clone());
                    }
                }
                let mut actual = Value::Set(existing.clone());
                assert_eq!(update_existing_ids(&mut actual, detected), expected_changed);
                assert_eq!(actual, expected, "merge preserves original and newly appended order");
            }
        }

        let (_, answer) = with_task(
            |_| {},
            move |t| {
                t.send_blackboard_value(&addr(), Value::Set(sorted.clone()));
                assert!(!update_blackboard_set_if_changed(t, &sorted, &addr()));
                assert_eq!(t.with_channel(&addr(), |channel| channel.messages().len()), Some(1));
                assert!(update_blackboard_set_if_changed(t, &missing, &addr()));
                let history = t.with_channel(&addr(), |channel| channel.messages()).unwrap();
                (history[0].value.clone(), history[1].value.clone(), history.len())
            },
        );
        let (latest, previous, len) = answer.unwrap();
        assert_eq!(latest, previous);
        assert_eq!(latest, Value::Set((0..=512).map(Value::Int).collect()));
        assert_eq!(len, 2);
    }

    #[test]
    fn proximity_set_keeps_history_notification_order_and_fault_fallbacks() {
        use crate::blackboards::{Observer, item_scope};
        use crate::tree::{BehaviorError, Delivery};
        let observer = Observer { tree: 99, task: 1, handler: 0 };
        let (rig, answer) = with_task(
            |_| {},
            move |t| {
                t.with_channel(&addr(), |channel| channel.add_observer(observer));
                assert!(update_blackboard_set_if_changed(t, &[Value::Int(1)], &addr()));
                assert!(!update_blackboard_set_if_changed(t, &[Value::Int(1)], &addr()));
                // Existing strict membership and Python set equality differ for numeric kinds.
                assert!(update_blackboard_set_if_changed(t, &[Value::Bool(true)], &addr()));
                assert!(update_blackboard_set_if_changed(
                    t,
                    &[Value::Int(2), Value::Int(2), Value::Int(3)],
                    &addr(),
                ));
                let history = t.with_channel(&addr(), |channel| channel.messages()).unwrap();
                t.send_blackboard_value(&addr(), Value::Int(7));
                assert!(update_blackboard_set_if_changed(t, &[], &addr()));
                (history, t.get_last_blackboard_value(&addr()))
            },
        );
        assert!(rig.last_error.is_none());
        let (history, latest) = answer.unwrap();
        let one = Value::Set(vec![Value::Int(1)]);
        let grown = Value::Set(vec![Value::Int(1), Value::Int(2), Value::Int(3)]);
        assert_eq!(history.iter().map(|message| &message.value).collect::<Vec<_>>(), [&grown, &grown, &one]);
        assert_eq!(latest, Value::Set(Vec::new()));
        let delivered: Vec<_> = rig
            .shared
            .pending
            .iter()
            .filter_map(|delivery| match delivery {
                Delivery::Blackboard { observer: receiver, message: Some(message), .. }
                    if *receiver == observer =>
                {
                    Some(message.value.clone())
                }
                _ => None,
            })
            .collect();
        assert_eq!(delivered, [one.clone(), one, grown, Value::Int(7), Value::Set(Vec::new())]);

        for deleted in [false, true] {
            let address = if deleted { addr() } else { Address::new(ScopeType::Dungeon, "absent") };
            let (rig, answer) = with_task(
                |rig| {
                    if deleted {
                        rig.shared.blackboards.get_blackboard(item_scope(1)).unwrap();
                        rig.shared.blackboards.remove_blackboard(item_scope(1));
                    }
                },
                move |t| {
                    (
                        update_blackboard_set_if_changed(t, &[], &address),
                        update_blackboard_set_if_changed(t, &[Value::Int(1)], &address),
                    )
                },
            );
            assert_eq!(answer, Some((false, true)));
            assert_eq!(
                rig.last_error,
                Some(if deleted {
                    BehaviorError::BlackboardDeleted
                } else {
                    BehaviorError::BlackboardContextIdNotInBehaviorContext(ScopeType::Dungeon)
                })
            );
        }
    }

    #[test]
    fn a_set_is_started_by_the_first_ids_and_told_only_when_something_new_comes() {
        let (_, answer) = with_task(
            |_| {},
            |t| {
                let first = update_blackboard_set_if_changed(t, &[], &addr());
                let second = update_blackboard_set_if_changed(t, &[Value::Int(1), Value::Int(2)], &addr());
                let third = update_blackboard_set_if_changed(t, &[Value::Int(2)], &addr());
                let fourth = update_blackboard_set_if_changed(t, &[Value::Int(2), Value::Int(3)], &addr());
                (first, second, third, fourth, t.get_last_blackboard_value(&addr()))
            },
        );
        let (first, second, third, fourth, set) = answer.unwrap();
        assert_eq!((first, second, third, fourth), (false, true, false, true));
        assert_eq!(set, Value::Set(vec![Value::Int(1), Value::Int(2), Value::Int(3)]));
    }

    #[test]
    fn the_set_that_was_sent_before_changes_with_it() {
        let (_, answer) = with_task(
            |_| {},
            |t| {
                update_blackboard_set_if_changed(t, &[Value::Int(1)], &addr());
                update_blackboard_set_if_changed(t, &[Value::Int(2)], &addr());
                t.with_channel(&addr(), |c| c.messages().iter().map(|m| m.value.clone()).collect::<Vec<_>>())
            },
        );
        let history = answer.unwrap().unwrap();
        assert_eq!(history.len(), 2);
        assert_eq!(history[1], Value::Set(vec![Value::Int(1), Value::Int(2)]));
        assert_eq!(history[0], history[1], "the first message's set is the one that grew");
    }
}
