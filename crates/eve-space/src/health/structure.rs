//! A structure's health: a ship's layers (`Health`) with two limits a ship does not have. A layer takes at most its per-second limit in one second
//! (SDE 2034-2036): a hit beyond it is cut to what that second has left, and the rest of the hit is lost. A second in which a layer takes its
//! repair-pause damage (SDE 3354-3356) is reported, so the host can pause that layer's repair.
use super::{Applied, Condition, Damage, DamageState, Health, Layer, Layers, Vitals};
use crate::scene::TICKS_PER_SECOND;
use crate::world::{ARMOR_REINFORCE, ARMOR_VULNERABLE, HULL_VULNERABLE, SHIELD_VULNERABLE};

/// What each layer (shield, armor, hull) takes in one second at most, and the damage a second must reach on a layer before its repair pauses.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct StructureLimits {
    pub per_second: [f64; 3],
    pub repair_pause: [f64; 3],
}

/// What a hit did to a structure: the layer it emptied (the deepest, when it emptied more than one), every layer it emptied from the shallowest
/// (`emptied`: the timeline needs each stage, a shield then an armor, not only the deepest), and whether a layer has taken its repair-pause damage in
/// this second.
#[derive(Debug, Clone, PartialEq)]
pub struct StructureHit {
    pub depleted: Option<Layer>,
    pub emptied: Vec<Layer>,
    pub over_threshold: bool,
    pub taken: Layers,
}

#[derive(Debug, Clone, PartialEq)]
pub struct StructureHealth {
    health: Health,
    limits: StructureLimits,
    second: i64,
    taken: [f64; 3],
}

fn taken_in(layers: &Layers, layer: usize) -> f64 {
    [layers.shield, layers.armor, layers.structure][layer]
}

/// The layers a hit emptied, from the shallowest.
fn emptied(applied: &Applied) -> Vec<Layer> {
    [
        (applied.before.shield, applied.after.shield, Layer::Shield),
        (applied.before.armor, applied.after.armor, Layer::Armor),
        (applied.before.structure, applied.after.structure, Layer::Structure),
    ]
    .into_iter()
    .filter(|(before, after, _)| *before > 0.0 && *after <= 0.0)
    .map(|(_, _, layer)| layer)
    .collect()
}

impl StructureHealth {
    /// A structure that is whole: nothing taken yet.
    pub fn new(vitals: Vitals, shield_recharge_ms: f64, limits: StructureLimits, now: i64) -> Self {
        Self {
            health: Health::new(vitals, shield_recharge_ms, Condition::FULL, now),
            limits,
            second: now.div_euclid(TICKS_PER_SECOND),
            taken: [0.0; 3],
        }
    }

    pub(crate) fn restore(&mut self, condition: Condition, now: i64) {
        self.health = Health::new(*self.health.vitals(), self.health.tau_ms * 5.0, condition, now);
    }

    pub(crate) fn checkpoint(&self, state: i32, at: i64) -> crate::link::StructureCheckpoint {
        crate::link::StructureCheckpoint { state, at, condition: self.condition_at(at), taken: self.taken }
    }

    pub(crate) fn restore_checkpoint(&mut self, saved: crate::link::StructureCheckpoint, now: i64) {
        let recharge = self.health.recharge_s;
        self.restore(saved.condition, now);
        self.health.recharge_s = recharge;
        if saved.at.div_euclid(TICKS_PER_SECOND) == now.div_euclid(TICKS_PER_SECOND) {
            self.taken = saved.taken;
        }
    }

    pub(crate) fn repair_paused(&self, now: i64) -> bool {
        self.second == now.div_euclid(TICKS_PER_SECOND)
            && self
                .taken
                .iter()
                .zip(self.limits.repair_pause)
                .any(|(taken, pause)| *taken > 0.0 && *taken >= pause)
    }

    pub(crate) fn set_layer(&mut self, state: i32, now: i64) {
        let mut condition = Condition::FULL;
        match state {
            2 | 101 | 102 | 113..=116 | HULL_VULNERABLE => {
                condition.shield_charge = 0.0;
                condition.armor_damage = 1.0;
            }
            111 | 112 | ARMOR_REINFORCE | ARMOR_VULNERABLE => condition.shield_charge = 0.0,
            110 | SHIELD_VULNERABLE => {}
            _ => return,
        }
        self.health.condition = condition;
        self.health.at = now;
        self.health.recharge_s =
            if condition.shield_charge == 0.0 { 0.0 } else { self.health.tau_ms * 0.005 };
    }

    pub(crate) fn resume_recharge(&mut self, now: i64) {
        self.health.at = now;
        self.health.recharge_s = self.health.tau_ms * 0.005;
    }

    pub(crate) fn reinforce_at_quarter_shield(&mut self, now: i64) {
        self.health.condition = Condition { shield_charge: 0.25, ..Condition::FULL };
        self.health.at = now;
        self.health.recharge_s = 0.0;
    }

    pub(crate) fn set_silo_shield(&mut self, fraction: f64, now: i64) {
        self.health.condition = Condition { shield_charge: fraction, ..Condition::FULL };
        self.health.at = now;
        self.health.recharge_s = 0.0;
    }

    /// Whether a hit has already landed in the second of `now`.
    pub(crate) fn hit_this_second(&self, now: i64) -> bool {
        self.second == now.div_euclid(TICKS_PER_SECOND) && self.taken.iter().any(|taken| *taken > 0.0)
    }

    /// What the client is told of the structure's health (as for a ship).
    pub fn state_at(&self, now: i64) -> DamageState {
        self.health.state_at(now)
    }

    /// The same authoritative layers, in the host's Command 19 condition format.
    pub fn condition_at(&self, now: i64) -> Condition {
        self.health.condition_at(now)
    }

    pub(crate) fn health_snapshot(&self) -> Health {
        self.health.clone()
    }

    pub(crate) fn replace_health_from_controlled_modules(&mut self, health: Health) {
        self.health = health;
    }

    /// Apply each layer's remaining allowance after resistance, including on spillover.
    pub fn apply(&mut self, now: i64, raw: Damage) -> Option<StructureHit> {
        let second = now.div_euclid(TICKS_PER_SECOND);
        if second != self.second {
            self.second = second;
            self.taken = [0.0; 3];
        }
        let layers = self.health.layers_at(now);
        if layers.structure <= 0.0 {
            // a destroyed structure takes nothing more (the host decides what its destruction means)
            return None;
        }
        let remaining = std::array::from_fn(|i| {
            // A missing SDE limit arrives as zero, distinct from an exhausted positive limit.
            let limit = self.limits.per_second[i];
            if limit == 0.0 { f64::INFINITY } else { (limit - self.taken[i]).max(0.0) }
        });
        let applied = self.health.apply_through(now, raw, true, remaining)?;
        for (layer, total) in self.taken.iter_mut().enumerate() {
            *total += taken_in(&applied.taken, layer);
        }
        let over_threshold = self.repair_paused(now);
        let emptied = emptied(&applied);
        Some(StructureHit {
            depleted: emptied.last().copied(),
            emptied,
            over_threshold,
            taken: applied.taken,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const SECOND: i64 = TICKS_PER_SECOND;

    fn structure(now: i64) -> StructureHealth {
        let vitals =
            Vitals { shield_capacity: 1_000.0, armor_hp: 500.0, structure_hp: 300.0, ..Vitals::default() };
        let limits =
            StructureLimits { per_second: [400.0, 200.0, 100.0], repair_pause: [300.0, 150.0, 80.0] };
        StructureHealth::new(vitals, 1.0e15, limits, now)
    }

    #[test]
    fn a_layer_takes_no_more_than_its_limit_in_a_second_and_takes_the_next_second_fresh() {
        let t = 1_000 * SECOND;
        let mut s = structure(t);
        let hit = s.apply(t, [600.0, 0.0, 0.0, 0.0]).expect("a hit");
        assert_eq!(s.health.layers_at(t).shield, 600.0, "the hit is cut to the shield's 400 of this second");
        assert!(hit.over_threshold, "the shield took 400 this second, above its 300 pause");
        assert!(s.apply(t, [100.0, 0.0, 0.0, 0.0]).is_some_and(|h| h.depleted.is_none()));
        assert_eq!(s.health.layers_at(t).shield, 600.0, "nothing more of this second's allowance is left");
        s.apply(t + SECOND, [100.0, 0.0, 0.0, 0.0]).expect("the next second");
        assert_eq!(
            s.health.layers_at(t + SECOND).shield,
            500.0,
            "the next second's allowance is whole again"
        );
    }

    #[test]
    fn a_crossing_hit_respects_each_layers_remaining_budget() {
        let mut target = structure(0);
        target.restore(Condition { shield_charge: 0.1, ..Condition::FULL }, 0);
        let hit = target.apply(0, [800.0, 0.0, 0.0, 0.0]).unwrap();
        assert_eq!(hit.emptied, [Layer::Shield]);
        assert_eq!(hit.taken, Layers { shield: 100.0, armor: 200.0, structure: 0.0 });
        assert_eq!(target.apply(0, [800.0; 4]).unwrap().taken.armor, 0.0);

        let mut target = structure(0);
        target.restore(Condition { shield_charge: 0.1, armor_damage: 0.75, ..Condition::FULL }, 0);
        let hit = target.apply(0, [800.0, 0.0, 0.0, 0.0]).unwrap();
        assert_eq!(hit.emptied, [Layer::Shield, Layer::Armor]);
        assert_eq!(hit.taken, Layers { shield: 100.0, armor: 125.0, structure: 100.0 });
    }

    #[test]
    fn an_untouched_layer_with_no_threshold_does_not_pause_repair() {
        let mut target = structure(0);
        target.limits.repair_pause = [300.0, 0.0, 0.0];
        assert!(!target.apply(0, [100.0, 0.0, 0.0, 0.0]).unwrap().over_threshold);
        assert!(!target.repair_paused(0));
        assert!(target.apply(0, [200.0, 0.0, 0.0, 0.0]).unwrap().over_threshold);
        assert!(target.repair_paused(0));
    }

    #[test]
    fn a_layer_emptied_is_reported_once() {
        let t = 1_000 * SECOND;
        let mut s = StructureHealth::new(
            Vitals { shield_capacity: 100.0, armor_hp: 500.0, structure_hp: 300.0, ..Vitals::default() },
            1.0e15,
            StructureLimits { per_second: [1_000.0, 200.0, 100.0], repair_pause: [300.0, 150.0, 80.0] },
            t,
        );
        assert_eq!(s.apply(t, [150.0, 0.0, 0.0, 0.0]).and_then(|h| h.depleted), Some(Layer::Shield));
        assert_eq!(
            s.apply(t, [10.0, 0.0, 0.0, 0.0]).and_then(|h| h.depleted),
            None,
            "the shield was empty already"
        );
    }
}
