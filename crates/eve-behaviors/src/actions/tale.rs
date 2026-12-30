//! `behaviors/actions/tale.py`.

enter_task!(
    /// Gives an object that was saved the tale it belongs to (fails when the tale manager knows of none).
    UpdateTaleContextForPersistedObject,
    |t| {
        update_tale_context(t);
    }
);

// Both action paths share the same persisted-tale validity rule.
pub(super) fn update_tale_context(t: &mut crate::tree::TaskCtx<'_, '_>) {
    t.set_status_to_success();
    if t.ctx().my_tale_id.is_some_and(|id| id != 0) {
        return;
    }
    t.ctx().my_tale_id = None;
    let Some(me) = t.my_item_id() else { return };
    let tale_id = t.world().tale_id_for_persisted_object(me).filter(|id| *id != 0);
    if tale_id.is_none() {
        t.set_status_to_failed();
    }
    t.ctx().my_tale_id = tale_id;
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::tree::tests::Rig;
    use crate::tree::{Attrs, Status};

    #[test]
    fn the_tale_comes_from_the_tale_manager_and_none_fails_the_task() {
        let mut rig = Rig::new();
        rig.world.persisted_tales.insert(1, 33);
        assert_eq!(rig.run(Box::new(UpdateTaleContextForPersistedObject), Attrs::new()), Status::Success);
        assert_eq!(rig.ctx.my_tale_id, Some(33));
        let mut rig = Rig::new();
        assert_eq!(rig.run(Box::new(UpdateTaleContextForPersistedObject), Attrs::new()), Status::Failure);
        assert_eq!(rig.ctx.my_tale_id, None);
        let mut rig = Rig::new();
        rig.ctx.my_tale_id = Some(5);
        rig.world.persisted_tales.insert(1, 33);
        rig.run(Box::new(UpdateTaleContextForPersistedObject), Attrs::new());
        assert_eq!(rig.ctx.my_tale_id, Some(5), "a task that has a tale keeps it");
    }

    #[test]
    fn invalid_persisted_tale_ids_are_not_cached_and_can_be_retried() {
        use crate::tree::Task;

        let factories: [fn() -> Box<dyn Task>; 2] = [
            || Box::new(UpdateTaleContextForPersistedObject),
            || Box::new(crate::actions::entities::UpdateTaleContextForPersistedObject),
        ];
        for make in factories {
            let mut rig = Rig::new();
            rig.world.persisted_tales.insert(1, 0);
            for _ in 0..2 {
                assert_eq!(rig.run(make(), Attrs::new()), Status::Failure);
                assert_eq!(rig.ctx.my_tale_id, None);
            }

            rig.ctx.my_tale_id = Some(0);
            rig.world.persisted_tales.remove(&1);
            assert_eq!(rig.run(make(), Attrs::new()), Status::Failure);
            assert_eq!(rig.ctx.my_tale_id, None);

            rig.world.persisted_tales.insert(1, 33);
            assert_eq!(rig.run(make(), Attrs::new()), Status::Success);
            assert_eq!(rig.ctx.my_tale_id, Some(33));
            rig.world.persisted_tales.insert(1, 44);
            assert_eq!(rig.run(make(), Attrs::new()), Status::Success);
            assert_eq!(rig.ctx.my_tale_id, Some(33));
        }
    }
}
