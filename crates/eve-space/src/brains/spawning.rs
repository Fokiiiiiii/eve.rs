use std::sync::atomic::{AtomicI64, Ordering};

use eve_behaviors::blackboards::entity_group_scope;
use eve_behaviors::constants::blackboardchannels::GROUP_PRIMARY_TARGET_CHANNEL_NAME;
use eve_behaviors::env::{Deployed, Deployment, EntitySpawnData, Random, Spawning, WorldError, WorldResult};
use eve_behaviors::tree::Shared;
use eve_behaviors::value::Value;
use eve_destiny::Vec3;

use super::SceneWorld;
use crate::drones::{DroneFlight, IDLE};
use crate::npc::NpcPlace;
use crate::ship::NpcIdentity;

static NEXT_BEHAVIOR_ITEM_ID: AtomicI64 = AtomicI64::new(980_200_000_000);

pub(crate) struct SpawnedDrone {
    item_id: i64,
    group_id: i64,
    controller_id: i64,
    self_destruct: bool,
    target: Option<i64>,
}

impl SceneWorld<'_> {
    pub(super) fn update_spawned_drones(&mut self, shared: &mut Shared) {
        if self.state.spawned_drones.is_empty() {
            return;
        }
        let mut drones = std::mem::take(&mut self.state.spawned_drones);
        drones.retain(|&session, drone| {
            let controller = self.scene.session_of(drone.controller_id);
            if controller.is_none() && drone.self_destruct {
                self.out.extend(self.scene.destroy(session, None, self.now));
            }
            if controller.is_none() || !self.scene.pilots.contains_key(&session) {
                if let Some(members) = self.state.groups.get_mut(&drone.group_id) {
                    members.retain(|&id| id != drone.item_id);
                    if members.is_empty() {
                        self.state.groups.remove(&drone.group_id);
                    }
                }
                return false;
            }
            let target = shared
                .blackboards
                .message_channel(entity_group_scope(drone.group_id), GROUP_PRIMARY_TARGET_CHANNEL_NAME)
                .ok()
                .and_then(|channel| channel.last_message_value().as_int())
                .filter(|&id| id != drone.controller_id && id != drone.item_id)
                .filter(|&id| self.scene.session_of(id).is_some());
            if target != drone.target {
                drone.target = target;
                let told = if let Some(target) = target {
                    self.scene.engage(session, target, self.now)
                } else {
                    self.scene.go_home(session, IDLE, self.now)
                };
                self.out.extend(told);
            }
            true
        });
        self.state.spawned_drones = drones;
        self.invalidate_proximity();
    }

    fn spawn_direction(&mut self) -> Vec3 {
        let z = self.random() * 2.0 - 1.0;
        let theta = self.random() * std::f64::consts::TAU;
        let flat = (1.0 - z * z).sqrt();
        Vec3::new(flat * theta.cos(), flat * theta.sin(), z)
    }
}

impl Spawning for SceneWorld<'_> {
    fn spawn_data_for_entities(
        &mut self,
        types_and_counts: &[(i64, i64)],
        position: Option<[f64; 3]>,
        deployment_range: f64,
        behavior_override_id: Option<&Value>,
    ) -> Vec<EntitySpawnData> {
        types_and_counts
            .iter()
            .flat_map(|&(entity_type_id, count)| {
                (0..count).map(move |_| EntitySpawnData {
                    entity_type_id,
                    spawn_position: position,
                    deployment_range,
                    direction: None,
                    behavior_override_id: behavior_override_id.cloned(),
                })
            })
            .collect()
    }

    fn spawn_data_for_entities_with_custom_behavior_overrides(
        &mut self,
        types_and_counts: &[(i64, i64)],
        position: Option<[f64; 3]>,
        deployment_range: f64,
    ) -> Vec<EntitySpawnData> {
        self.spawn_data_for_entities(types_and_counts, position, deployment_range, None)
    }

    fn deploy_behavior_entities(&mut self, deployment: Deployment) -> WorldResult<Deployed> {
        let invalid = || WorldError::Runtime("invalid NPC deployment".to_owned());
        let controller = deployment
            .drone_controller
            .map(|(id, destruct)| {
                self.scene.session_of(id).map(|session| (id, destruct, session)).ok_or_else(invalid)
            })
            .transpose()?;
        let owner = deployment.owner_id.ok_or_else(invalid)?;
        let corp = i32::try_from(owner).map_err(|_| invalid())?;
        let profiles = std::sync::Arc::clone(&self.scene.profiles);
        let plan = deployment
            .spawn_data
            .iter()
            .map(|data| {
                let type_id = i32::try_from(data.entity_type_id).ok()?;
                let hull = profiles.behavior_hulls.get(&type_id)?;
                let origin = data.spawn_position.filter(|p| p.iter().all(|axis| axis.is_finite()))?;
                let behavior = match data.behavior_override_id.as_ref().filter(|value| !value.is_none()) {
                    Some(value) if controller.is_none() => value.as_str()?,
                    _ => super::BELT_RAT,
                };
                ((hull.ship.category_id == 18) == controller.is_some())
                    .then_some((data, hull, origin, behavior))
            })
            .collect::<Option<Vec<_>>>()
            .ok_or_else(invalid)?;
        if plan.is_empty() {
            return Err(invalid());
        }

        let group = deployment.group_id.unwrap_or_else(|| self.scene.new_entity_group());
        let mut spawned = Vec::with_capacity(plan.len());
        let mut told = Vec::new();
        for (data, hull, origin, behavior) in plan {
            let item_id = NEXT_BEHAVIOR_ITEM_ID.fetch_add(1, Ordering::Relaxed);
            let mut ship = hull.ship.clone();
            ship.ship_id = item_id;
            ship.owner_id = owner;
            ship.corporation_id = corp;
            let mut combat = hull.combat.clone();
            for weapon in &mut combat.weapons {
                weapon.module_id = item_id;
            }
            let spawn = if let Some((_, _, controller_session)) = controller {
                self.scene
                    .launch_drone(
                        controller_session,
                        ship,
                        DroneFlight {
                            weapon: combat.weapons.into_iter().next(),
                            graphic_id: hull.graphic_id,
                            orbit_distance: hull.orbit_distance,
                            attack_range: combat.aggression_range,
                            cruise_fraction: hull.cruise_fraction,
                            work: Default::default(),
                            effect: None,
                        },
                        self.now,
                    )
                    .map_err(|_| invalid())
            } else {
                let direction = self.spawn_direction();
                let offset =
                    if data.deployment_range.is_finite() { data.deployment_range.max(0.0) } else { 0.0 };
                let mut place = NpcPlace::at_rest(Vec3::new(
                    origin[0] + direction.x * offset,
                    origin[1] + direction.y * offset,
                    origin[2] + direction.z * offset,
                ));
                if let Some(direction) = data.direction {
                    place.direction = Vec3::new(direction[0], direction[1], direction[2]);
                }
                let mut identity = NpcIdentity { combat, ..Default::default() };
                if let Some(thresholds) = deployment.standing_thresholds {
                    identity.hostile_response_threshold = thresholds.hostile_response_threshold as i64;
                    identity.friendly_response_threshold = thresholds.friendly_response_threshold as i64;
                }
                self.scene
                    .spawn_npc_in_group(ship, identity, place, behavior, Some(group), self.now)
                    .map_err(|_| invalid())
            };
            match spawn {
                Ok((session, arrivals)) => {
                    spawned.push((session, item_id));
                    told.extend(arrivals);
                }
                Err(error) => {
                    for (session, _) in spawned {
                        self.scene.remove_npc(session, self.now);
                    }
                    self.invalidate_proximity();
                    return Err(error);
                }
            }
        }
        let entity_item_ids: Vec<_> = spawned.iter().map(|&(_, id)| id).collect();
        self.state.groups.entry(group).or_default().extend(&entity_item_ids);
        if let Some((controller_id, self_destruct, _)) = controller {
            for (session, item_id) in spawned {
                self.state.spawned_drones.insert(
                    session,
                    SpawnedDrone { item_id, group_id: group, controller_id, self_destruct, target: None },
                );
            }
        }
        self.out.extend(told);
        self.invalidate_proximity();
        Ok(Deployed { group_id: group, entity_item_ids })
    }

    fn random_deep_space_location(&mut self, _system: Option<i64>, min_distance: Option<f64>) -> [f64; 3] {
        let origin = self
            .scene
            .system()
            .bodies
            .iter()
            .find(|body| body.kind == crate::world::BodyKind::Star)
            .map_or(Vec3::ZERO, |body| body.position);
        let direction = self.spawn_direction();
        let distance = min_distance.unwrap_or(crate::visibility::GRID_BOX);
        [
            origin.x + direction.x * distance,
            origin.y + direction.y * distance,
            origin.z + direction.z * distance,
        ]
    }
}

use crate::health::{Condition, Resonances, Vitals};
use crate::ship::{NpcCombat, NpcWeapon, ShipSpec};
use crate::weapons::{DAMAGE_ATTRIBUTES, DEFAULT_SIGNATURE_RESOLUTION, Turret};

/// Hulls a behavior may deploy by type ID, using the same SDE as the scene.
#[derive(Debug)]
pub(crate) struct BehaviorHull {
    pub(crate) ship: ShipSpec,
    pub(crate) combat: NpcCombat,
    pub(crate) graphic_id: i32,
    pub(crate) orbit_distance: f64,
    pub(crate) cruise_fraction: f64,
}

impl BehaviorHull {
    pub(crate) fn load(
        type_id: i32,
        group_id: i32,
        category_id: i32,
        radius: f64,
        graphic_id: i32,
        attribute: impl Fn(i64) -> Option<f64>,
        weapon_effect: Option<(i32, &str)>,
    ) -> Option<Self> {
        let a = |id| attribute(id).unwrap_or_default();
        let resist = |ids: [i64; 4]| ids.map(|id| attribute(id).unwrap_or(1.0));
        let vitals = Vitals {
            shield_capacity: a(263),
            armor_hp: a(265),
            structure_hp: a(9),
            resonances: Resonances {
                shield: resist([271, 274, 273, 272]),
                armor: resist([267, 270, 269, 268]),
                structure: resist([113, 110, 109, 111]),
            },
            armor_pinned: false,
        };
        if !vitals.hurtable() {
            return None;
        }
        let optimal = a(54);
        let aggression_range = a(247);
        let multiplier = attribute(64).unwrap_or(1.0);
        let raw_damage = DAMAGE_ATTRIBUTES.map(|id| a(id) * multiplier);
        let weapon = weapon_effect
            .filter(|_| a(51) > 0.0 && raw_damage.iter().any(|value| *value > 0.0))
            .map(|(effect_id, fx)| NpcWeapon {
                module_id: 0,
                effect_id,
                cycle_ms: a(51),
                capacitor_need: a(6),
                turret: Turret {
                    weapon_type_id: type_id,
                    fx: fx.to_owned(),
                    raw_damage,
                    optimal_range: optimal,
                    falloff: a(158),
                    tracking_speed: a(160),
                    signature_resolution: attribute(620).unwrap_or(DEFAULT_SIGNATURE_RESOLUTION),
                    charge: None,
                    missile: None,
                    spool: None,
                    aoe: None,
                    arc: None,
                    requires_gunnery: category_id == 11,
                },
            });
        let max_velocity = a(37);
        Some(Self {
            ship: ShipSpec {
                ship_id: 0,
                character_id: 0,
                type_id,
                group_id,
                category_id,
                name: String::new(),
                owner_id: 0,
                corporation_id: 0,
                alliance_id: 0,
                war_faction_id: 0,
                security_status: 0.0,
                radius: attribute(162).unwrap_or(radius),
                mass: a(4),
                max_velocity,
                agility: a(70),
                warp_speed_au: a(1281).max(1.0) * a(600).max(1.0),
                warp_capacitor_need: a(153),
                warp_bubble_immune: false,
                hull_warp_scramble_status: 0.0,
                shield_recharge_ms: a(479),
                max_target_range: a(76).max(aggression_range).max(optimal),
                attribute_stacks: Vec::new(),
                max_locked_targets: (a(192) as i32).max(1),
                scan_resolution: a(564),
                signature_radius: a(552),
                capacitor_capacity: a(482),
                capacitor_recharge_s: a(55) / 1000.0,
                vitals,
                condition: Condition::FULL,
                modules: Vec::new(),
                compression_facilities: Vec::new(),
                sensor_strength: [a(211), a(209), a(210), a(208)],
                ecm_resistance: attribute(2253).unwrap_or(1.0),
                energy_warfare_resistance: attribute(2045).unwrap_or(1.0),
                drone_damage_multiplier: 1.0,
                stance: None,
            },
            combat: NpcCombat { weapons: weapon.into_iter().collect(), aggression_range },
            graphic_id,
            orbit_distance: a(416),
            cruise_fraction: if max_velocity > 0.0 {
                (attribute(508).unwrap_or(max_velocity) / max_velocity).clamp(0.0, 1.0)
            } else {
                0.0
            },
        })
    }
}
