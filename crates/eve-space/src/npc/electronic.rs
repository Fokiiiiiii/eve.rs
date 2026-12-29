//! Entity effects use the same projection, targeting, HUD and teardown paths as fitted modules.
use std::collections::HashMap;

use serde_json::Value;

use crate::modules::{Action, Applies, Effect, Reach, Remote};
use crate::scene::{Out, Scene};
use crate::sde::{Sde, SdeError, f, i};

#[derive(Debug)]
pub(crate) struct Emitter {
    chance: f64,
    effect: Effect,
    reach: Reach,
}

#[derive(Default)]
pub(crate) struct Bindings {
    pub(crate) effects: HashMap<i64, Value>,
    pub(crate) defaults: HashMap<i64, f64>,
}

pub(crate) fn bindings(sde: &Sde) -> Result<Bindings, SdeError> {
    let mut result = Bindings::default();
    // Small world fixtures may omit the effect definitions entirely.
    if sde.dir().join("dogmaEffects.jsonl").is_file() {
        sde.scan("dogmaEffects", None, |id, row| {
            if matches!(
                id,
                563 | 575 | 1878 | 1879 | 2481 | 3710 | 3713 | 3714 | 5928 | 6691 | 6695 | 6743..=6747
                    | 6754..=6757 | 6846
            ) {
                result.effects.insert(id, row.clone());
            }
        })?;
    }
    // Legacy entities often omit warpScrambleDuration and use the Dogma attribute default.
    if sde.dir().join("dogmaAttributes.jsonl").is_file() {
        sde.scan("dogmaAttributes", None, |id, row| {
            if let Some(value) = f(row, "defaultValue").filter(|v| *v != 0.0) {
                result.defaults.insert(id, value);
            }
        })?;
    }
    Ok(result)
}

pub(crate) fn load(
    row: &Value,
    definitions: &Bindings,
    attribute: impl Fn(i64) -> Option<f64>,
) -> Vec<Emitter> {
    let has = |id| {
        row["dogmaEffects"]
            .as_array()
            .is_some_and(|list| list.iter().any(|entry| i(entry, "effectID") == Some(id)))
    };
    let a = |id| attribute(id).unwrap_or_default();
    let mut emitters = Vec::new();
    let mut add = |legacy, behavior, probability: Option<f64>, jam: &str, what| {
        let modern = has(behavior);
        let id = if modern {
            behavior
        } else {
            match legacy {
                563 if has(3713) => 3713,
                563 if has(2481) => 2481,
                575 if has(3714) => 3714,
                6695 if has(3710) => 3710,
                _ => legacy,
            }
        };
        let chance = probability.unwrap_or(if modern { 1.0 } else { 0.0 }).min(1.0);
        if chance <= 0.0 || id == 0 {
            return;
        }
        let Some(binding) = definitions.effects.get(&id) else { return };
        let bound = |name| {
            i(binding, name)
                .and_then(|key| attribute(key).or_else(|| definitions.defaults.get(&key).copied()))
                .unwrap_or_default()
        };
        let duration_ms = bound("durationAttributeID");
        let mut optimal = bound("rangeAttributeID");
        if id == 6691 && a(937) > 0.0 {
            optimal = a(937);
        }
        if duration_ms <= 0.0 || optimal <= 0.0 {
            return;
        }
        let falloff = match id {
            6691 => a(2452),
            6695 => a(953),
            6846 => a(2517),
            _ => bound("falloffAttributeID"),
        };
        let reach = Reach { optimal, falloff: falloff.max(0.0) };
        let effect = Effect {
            module_id: i64::MIN + id,
            module_type: i(row, "_key").unwrap_or_default() as i32,
            effect_id: id as i32,
            fx: binding["guid"].as_str().unwrap_or_default().to_owned(),
            duration_ms,
            capacitor_need: bound("dischargeAttributeID").max(0.0),
            fallback_capacitor_need: 0.0,
            repeat: 1,
            target_id: 0,
            turret: None,
            action: Some(Action::Remote { what, reach, when: Applies::CycleStart, jam: jam.to_owned() }),
            on: None,
            off: None,
            on_changes: Vec::new(),
            off_changes: Vec::new(),
            burns_fuel: false,
            rules: Default::default(),
        };
        emitters.push(Emitter { chance, effect, reach });
    };

    // SDE 3396210, dogma.const and the signed percentages in ProjectedEffect.
    if a(20) < 0.0 {
        add(575, 6743, attribute(512), "webify", Remote::Web { percent: a(20) });
    }
    let blocks_mwd = has(5928) || has(6745);
    let strength = if has(6745) {
        a(2509)
    } else if has(6744) {
        a(2510)
    } else {
        a(105)
    };
    if strength > 0.0 {
        add(
            if has(5928) { 5928 } else { 563 },
            if blocks_mwd { 6745 } else { 6744 },
            attribute(504),
            if blocks_mwd { "warpScramblerMWD" } else { "warpScrambler" },
            Remote::Scramble { strength, blocks_mwd },
        );
    }
    if a(554) > 0.0 {
        add(1879, 6754, attribute(935), "ewTargetPaint", Remote::Paint { percent: a(554) });
    }
    // Entity dampeners use multipliers (237 and 565), behavior effects use percentages.
    let damp = |percent, multiplier| {
        attribute(percent).unwrap_or_else(|| (attribute(multiplier).unwrap_or(1.0) - 1.0) * 100.0)
    };
    let range_percent = damp(309, 237);
    let resolution_percent = damp(566, 565);
    if range_percent < 0.0 || resolution_percent < 0.0 {
        add(
            1878,
            6755,
            attribute(932),
            "ewRemoteSensorDamp",
            Remote::Damp {
                range_percent,
                resolution_percent,
                gravimetric_percent: 0.0,
                ladar_percent: 0.0,
                magnetometric_percent: 0.0,
                radar_percent: 0.0,
            },
        );
    }
    if a(351) < 0.0 || a(349) < 0.0 || a(767) < 0.0 {
        add(
            6846,
            6747,
            attribute(933),
            "ewTrackingDisrupt",
            Remote::Disrupt { range_percent: a(351), falloff_percent: a(349), tracking_percent: a(767) },
        );
    }
    if a(547) < 0.0 || a(596) < 0.0 || a(847) < 0.0 || a(848) > 0.0 {
        add(
            0,
            6746,
            attribute(933),
            "ewGuidanceDisrupt",
            Remote::GuidanceDisrupt {
                velocity_percent: a(547),
                delay_percent: a(596),
                aoe_velocity_percent: a(847),
                aoe_cloud_percent: a(848),
            },
        );
    }
    let strength = [238, 239, 240, 241].map(a);
    if strength.iter().any(|s| *s > 0.0) {
        add(6695, 6757, attribute(930).or_else(|| attribute(1664)), "", Remote::Jam { strength });
    }
    let amount = a(946).max(a(97));
    if amount > 0.0 {
        add(
            6691,
            6756,
            attribute(931),
            "ewEnergyNeut",
            Remote::Neutralize { amount, signature_resolution: a(2451) },
        );
    }
    emitters
}

impl Scene {
    pub(super) fn tick_npc_ewar(&mut self, now: i64) -> Vec<Out> {
        let mut out = Vec::new();
        let profiles = self.profiles.clone();
        if profiles.electronic.is_empty() {
            return out;
        }
        for source in self.npc_sessions() {
            let pilot = &self.pilots[&source];
            if !pilot.ship.npc.as_ref().is_some_and(|npc| npc.drone.is_none() && !npc.hull) {
                continue;
            }
            let Some(emitters) = profiles.electronic.get(&pilot.ship.spec.type_id) else { continue };
            let targets = self.locked_by(source);
            for emitter in emitters {
                let pilot = &self.pilots[&source];
                let id = emitter.effect.effect_id;
                let in_reach = |ship| {
                    self.session_of(ship)
                        .filter(|other| {
                            !self.pilots[other].flight.as_ref().is_some_and(crate::flight::Flight::is_warping)
                        })
                        .and_then(|other| self.apart(source, other))
                        .and_then(|distance| emitter.reach.share(distance))
                        .is_some()
                };
                let active = pilot
                    .modules
                    .active_or_pending_effects()
                    .find(|e| e.module_id == emitter.effect.module_id);
                if let Some(effect) = active {
                    if !targets.contains(&effect.target_id) || !in_reach(effect.target_id) {
                        out.extend(self.stop_module(source, effect.module_id, now));
                    }
                    continue;
                }
                if pilot.npc_ewar_due.get(&id).is_some_and(|due| now < *due) {
                    continue;
                }
                let Some(&target) = targets.iter().find(|&&ship| in_reach(ship)) else { continue };
                let due = now.saturating_add((emitter.effect.duration_ms * 10_000.0) as i64);
                if let Some(pilot) = self.pilots.get_mut(&source) {
                    pilot.npc_ewar_due.insert(id, due);
                }
                if crate::ewar::rolls_under(self.rng.random(), emitter.chance) {
                    let mut effect = emitter.effect.clone();
                    effect.target_id = target;
                    out.extend(self.activate(source, effect, now));
                }
            }
        }
        out
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn immutable_electronic_profiles_preserve_multiple_emitters_in_order() {
        let row = serde_json::json!({"_key": 42, "dogmaEffects": [{"effectID": 6743}, {"effectID": 6744}]});
        let binding = serde_json::json!({"durationAttributeID": 1, "rangeAttributeID": 2});
        let definitions = Bindings {
            effects: [(6743, binding.clone()), (6744, binding)].into(),
            ..Bindings::default()
        };
        let emitters = load(&row, &definitions, |id| match id {
            1 => Some(60_000.0),
            2 => Some(15_000.0),
            20 => Some(-60.0),
            2510 => Some(1.0),
            _ => None,
        });
        assert_eq!(emitters.iter().map(|emitter| emitter.effect.effect_id).collect::<Vec<_>>(), [6743, 6744]);
        let expected = format!("{emitters:?}");
        let mut profiles = crate::world::SimulationProfiles::default();
        profiles.electronic.insert(42, emitters.into_boxed_slice());
        assert_eq!(format!("{:?}", profiles.electronic[&42]), expected);
    }

    #[test]
    #[ignore = "requires the pinned SDE"]
    fn npc_effect_bindings_resolve_the_pinned_entity_families() {
        let sde = Sde::locate().expect("the pinned SDE is required");
        let world = crate::world::World::load(sde).unwrap();
        let mut counts = std::collections::BTreeMap::new();
        for emitter in world.profiles.electronic.values().flatten() {
            assert!(emitter.effect.duration_ms > 0.0 && emitter.reach.optimal > 0.0);
            assert!(emitter.chance > 0.0 && emitter.chance <= 1.0);
            *counts.entry(emitter.effect.effect_id).or_insert(0) += 1;
        }
        for id in [
            575, 563, 5928, 1878, 1879, 6846, 6695, 6691, 6743, 6744, 6745, 6746, 6747, 6754, 6755, 6756,
            6757,
        ] {
            assert!(counts.contains_key(&id), "no NPC resolved effect {id}");
        }
    }
}
