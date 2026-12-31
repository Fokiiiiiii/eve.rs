//! Upwell structures in the scene. A structure is a body of its system (`BodyKind::Structure`) that the host puts in space, takes out and gives
//! its slim state. The simulation shows what the host says and decides none of it (ADR 0012, rule 3).
use std::sync::Arc;

use eve_destiny::Vec3;

use super::{Out, Scene, SessionId};
use crate::health::{Damage, Layer, StructureHealth};
use crate::link::{StructureAttack, StructurePlacement};
use crate::payload;
use crate::world::{
    ARMOR_REINFORCE, ARMOR_VULNERABLE, Body, BodyKind, DEPLOYABLE_CATEGORY, Detail, HULL_VULNERABLE,
    MERCENARY_DEN_GROUP, MOBILE_DEPOT_GROUP, ORBITAL_CATEGORY, SHIELD_VULNERABLE, SKYHOOK_GROUP,
    SKYHOOK_SILO_TYPE, STRUCTURE_CATEGORY, StructureStatus, reinforced_once,
};

const FW_INFRASTRUCTURE_HUB_GROUP_ID: i32 = 925;
const FW_CONTROL_BUNKER_VULNERABLE_STATE: i32 = 110;
const CUSTOMS_OFFICE_GROUP: i32 = 1_025;
const ORBITAL_CONSTRUCTION_PLATFORM_GROUP: i32 = 1_106;
const INTERBUS_CORPORATION_ID: i64 = 1_000_125;
const CUSTOMS_SHIELD_VULNERABLE: i32 = 110;
const CUSTOMS_SHIELD_REINFORCE: i32 = 12;
const CUSTOMS_VULNERABLE: i32 = 11;

impl Scene {
    /// One unchanged body action for every member of an already selected audience.
    pub(super) fn broadcast_body_change(recipients: Vec<SessionId>, action: eve_marshal::Value) -> Vec<Out> {
        if recipients.is_empty() { Vec::new() } else { Self::broadcast_update(recipients, vec![action]) }
    }

    /// The index of a structure body of this system, if it is in space.
    pub(crate) fn structure_index(&self, structure_id: i64) -> Option<usize> {
        self.system.bodies.iter().position(|body| body.id == structure_id && body.kind == BodyKind::Structure)
    }

    /// The authoritative structure body shared by scene observers and host range queries.
    #[allow(clippy::too_many_arguments)]
    pub(crate) fn ensure_tournament_beacon(
        &mut self,
        item_id: i64,
        type_id: i32,
        group_id: i32,
        category_id: i32,
        owner_id: i64,
        graphic_id: i32,
        name: String,
        position: [f64; 3],
        radius: f64,
        now: i64,
    ) -> Result<Vec<Out>, String> {
        let position = Vec3::new(position[0], position[1], position[2]);
        if let Some(body) = self.scene_body(item_id) {
            if body.kind == BodyKind::TournamentBeacon
                && body.type_id == type_id
                && body.group_id == group_id
                && body.category_id == category_id
                && body.owner_id == owner_id
                && body.graphic_id == Some(i64::from(graphic_id))
                && body.name == name
                && body.position == position
                && body.radius == radius
            {
                return Ok(Vec::new());
            }
            return Err("TOURNAMENT_BEACON_ID_CONFLICT".to_string());
        }
        let body = Body {
            id: item_id,
            type_id,
            group_id,
            category_id,
            owner_id,
            name,
            kind: BodyKind::TournamentBeacon,
            position,
            radius,
            graphic_id: Some(i64::from(graphic_id)),
            detail: Detail::None,
        };
        let stamp = self.next_stamp(now);
        let system = Arc::make_mut(&mut self.system);
        system.bodies.push(body);
        let index = system.bodies.len() - 1;
        let added = match payload::add_abyssal_scene_object(stamp, system, index) {
            Ok(added) => added,
            Err(_) => {
                system.bodies.pop();
                return Err("TOURNAMENT_BEACON_SERIALIZATION_FAILED".to_string());
            }
        };
        Ok(Self::broadcast_body_change(self.view_sessions(), added))
    }

    pub(crate) fn remove_tournament_beacon(&mut self, item_id: i64, now: i64) -> Result<Vec<Out>, String> {
        let Some(index) = self.system.bodies.iter().position(|body| body.id == item_id) else {
            return Ok(Vec::new());
        };
        if self.system.bodies[index].kind != BodyKind::TournamentBeacon {
            return Err("TOURNAMENT_BEACON_ID_CONFLICT".to_string());
        }
        Arc::make_mut(&mut self.system).bodies.remove(index);
        let stamp = self.next_stamp(now);
        let removed = payload::remove_ships(stamp, [item_id]);
        Ok(Self::broadcast_body_change(self.view_sessions(), removed))
    }

    pub(crate) fn scene_body(&self, item_id: i64) -> Option<&Body> {
        self.system.bodies.iter().find(|body| body.id == item_id)
    }

    pub(crate) fn structure_body(&self, structure_id: i64) -> Option<&Body> {
        self.structure_index(structure_id).map(|index| &self.system.bodies[index])
    }

    /// Measures cargo-deposit range using this session's physical ship and the local structure body.
    pub(crate) fn measure_structure_deposit(
        &mut self,
        session: SessionId,
        structure_id: i64,
        ship_id: i64,
        now: i64,
    ) -> Vec<Out> {
        let refused = |reason| Out::Refused { session, command: crate::link::COMMAND_MEASURE, reason };
        if session == 0 || structure_id <= 0 || ship_id <= 0 {
            return vec![refused("INVALID_STRUCTURE_DEPOSIT_IDS")];
        }
        if self.controlled_structures.contains_key(&session) {
            return vec![refused("NO_SHIP_IN_SPACE")];
        }
        let Some(pilot) = self.pilots.get(&session) else {
            return vec![refused("NO_SHIP_IN_SPACE")];
        };
        if pilot.ship.spec.ship_id != ship_id || self.unpiloted.contains_key(&ship_id) {
            return vec![refused("NOT_LOCAL_SHIP")];
        }
        self.settle_pilot(session, now);
        let distance = (|| {
            let pilot = self.pilots.get(&session).ok_or("NO_SHIP_IN_SPACE")?;
            if matches!(
                pilot.cloak,
                crate::visibility::CloakState::Cloaking | crate::visibility::CloakState::Cloaked
            ) {
                return Err("CLOAKED");
            }
            if pilot.flight.is_some() {
                return Err("IN_WARP");
            }
            let body = self.structure_body(structure_id).ok_or("STRUCTURE_NOT_FOUND")?;
            let ship = &pilot.ship;
            if ![
                body.position.x,
                body.position.y,
                body.position.z,
                ship.position.x,
                ship.position.y,
                ship.position.z,
                body.radius,
                ship.spec.radius,
            ]
            .iter()
            .all(|value| value.is_finite())
                || body.radius < 0.0
                || ship.spec.radius <= 0.0
            {
                return Err("INVALID_STRUCTURE_DEPOSIT_STATE");
            }
            let centre = (ship.position.x - body.position.x)
                .hypot(ship.position.y - body.position.y)
                .hypot(ship.position.z - body.position.z);
            if !centre.is_finite() {
                return Err("INVALID_STRUCTURE_DEPOSIT_STATE");
            }
            Ok((centre - body.radius - ship.spec.radius).max(0.0))
        })();
        let out = match distance {
            Ok(distance) => {
                Out::Measured { session, command: crate::link::COMMAND_MEASURE, distance: Some(distance) }
            }
            Err(reason) => refused(reason),
        };
        self.with_backlog(vec![out])
    }

    /// Every bound view in this system: structures are visible from anywhere in their system.
    pub(crate) fn structure_audience(&self) -> Vec<SessionId> {
        self.view_sessions()
    }

    /// Puts a structure in space where the host placed it (protocol 59): a body of the system, told to those who see it. Given once; one already
    /// in space only refreshes its name and jump bridge destination.
    pub(crate) fn place_structure(&mut self, placement: StructurePlacement, now: i64) -> Vec<Out> {
        // These deployables own their ball and slim fields. Attach only the combat layers.
        if self.deployables.get(&placement.structure_id).is_some_and(|unit| {
            matches!(
                unit.role,
                crate::deployable::Role::ControlTower { .. } | crate::deployable::Role::AnalysisBeacon { .. }
            )
        }) {
            let fresh = !self.structure_health.contains_key(&placement.structure_id);
            let health = self.structure_health.entry(placement.structure_id).or_insert_with(|| {
                let mut health = StructureHealth::new(
                    placement.vitals,
                    placement.shield_recharge_ms,
                    placement.limits,
                    now,
                );
                if let Some(condition) = placement.condition {
                    health.restore(condition, now);
                }
                health
            });
            if placement.status.state == 221 {
                health.reinforce_at_quarter_shield(now);
            }
            if (fresh || placement.status.state == 221)
                && let Some(subject) = self.subject(placement.structure_id, now)
            {
                return self.announce_damage_state(&subject, now);
            }
            return Vec::new();
        }
        if let Some(index) = self.structure_index(placement.structure_id) {
            let destination = placement.jump_bridge_destination;
            let body = &self.system.bodies[index];
            if body.name == placement.name
                && !matches!(&body.detail,
                Detail::Structure { jump_bridge_destination, .. } if *jump_bridge_destination != destination)
            {
                return Vec::new();
            }
            let stamp = self.next_stamp(now);
            let system = Arc::make_mut(&mut self.system);
            let body = &mut system.bodies[index];
            body.name = placement.name;
            if let Detail::Structure { jump_bridge_destination, .. } = &mut body.detail {
                *jump_bridge_destination = destination;
            }
            let change = payload::structure_slim_change(stamp, system, index);
            return Self::broadcast_body_change(self.structure_audience(), change);
        }
        let mut health =
            StructureHealth::new(placement.vitals, placement.shield_recharge_ms, placement.limits, now);
        if reinforced_once(placement.group_id)
            || (placement.planet_id == 0 && placement.group_id != FW_INFRASTRUCTURE_HUB_GROUP_ID)
        {
            health.set_layer(placement.status.state, now);
        }
        if let Some(condition) = placement.condition {
            health.restore(condition, now);
        }
        if let Some(saved) = placement.checkpoint.filter(|s| s.state == placement.status.state) {
            health.restore_checkpoint(saved, now);
        }
        if (placement.group_id == MOBILE_DEPOT_GROUP && placement.status.state == ARMOR_REINFORCE)
            || (placement.group_id == CUSTOMS_OFFICE_GROUP
                && placement.owner_id != INTERBUS_CORPORATION_ID
                && placement.status.state == CUSTOMS_SHIELD_REINFORCE)
        {
            health.reinforce_at_quarter_shield(now);
        }
        if placement.type_id == SKYHOOK_SILO_TYPE {
            health.set_silo_shield(1.0, now);
        }
        let [x, y, z] = placement.position;
        let body = Body {
            id: placement.structure_id,
            type_id: placement.type_id,
            group_id: placement.group_id,
            category_id: if matches!(placement.group_id, MERCENARY_DEN_GROUP | MOBILE_DEPOT_GROUP) {
                DEPLOYABLE_CATEGORY
            } else if placement.planet_id > 0 {
                ORBITAL_CATEGORY
            } else {
                STRUCTURE_CATEGORY
            },
            owner_id: placement.owner_id,
            name: placement.name,
            kind: BodyKind::Structure,
            position: Vec3::new(x, y, z),
            radius: placement.radius,
            graphic_id: None,
            detail: Detail::Structure {
                corporation_id: i64::from(placement.corporation_id),
                alliance_id: i64::from(placement.alliance_id),
                status: Box::new(placement.status),
                planet_id: placement.planet_id,
                modules: placement.modules.into_boxed_slice(),
                closest_moon_id: placement.closest_moon_id,
                jump_bridge_destination: placement.jump_bridge_destination,
                yaw: placement.yaw,
                slim_fields: Box::default(),
            },
        };
        let stamp = self.next_stamp(now);
        let system = Arc::make_mut(&mut self.system);
        system.bodies.push(body);
        let index = system.bodies.len() - 1;
        let added = match payload::add_structure_with_health(stamp, system, index, now, health.state_at(now))
        {
            Ok(added) => added,
            Err(_) => {
                system.bodies.pop();
                return Vec::new();
            }
        };
        self.structure_health.insert(placement.structure_id, health);
        Self::broadcast_body_change(self.structure_audience(), added)
    }

    /// The host takes a structure out of space: its body goes and views that had it are told.
    pub(crate) fn remove_structure(&mut self, structure_id: i64, at: i64) -> Vec<Out> {
        let Some(index) = self.structure_index(structure_id) else { return Vec::new() };
        let audience = self.structure_audience();
        let mut out = self.break_structure_tethers(structure_id, at);
        if let Some(controller) = self.controller_of_structure(structure_id) {
            out.extend(self.release_structure_fighters(controller, false, at));
            if let Some(released) = self.release_controlled_structure(controller, structure_id, at) {
                out.extend(released);
            }
        }
        Arc::make_mut(&mut self.system).bodies.remove(index);
        self.structure_health.remove(&structure_id);
        self.structure_modules.remove(&structure_id);
        let stamp = self.next_stamp(at);
        let removed = payload::remove_ships(stamp, [structure_id]);
        if !audience.is_empty() {
            out.extend(Self::broadcast_body_change(audience, removed));
        }
        out
    }

    /// The host sets a structure's slim state: those who have it in view are told its slim item again (`OnSlimItemChange`). A state already
    /// set is not told again.
    pub(crate) fn set_structure_state(
        &mut self,
        structure_id: i64,
        status: StructureStatus,
        at: i64,
    ) -> Vec<Out> {
        let Some(index) = self.structure_index(structure_id) else { return Vec::new() };
        if matches!(&self.system.bodies[index].detail, Detail::Structure { status: current, .. } if **current == status)
        {
            return Vec::new();
        }
        let body = &self.system.bodies[index];
        let power_lost = matches!(&body.detail, Detail::Structure { status: previous, .. }
            if previous.upkeep_state == crate::fighters::STRUCTURE_FULL_POWER
                && status.upkeep_state != crate::fighters::STRUCTURE_FULL_POWER);
        let mut restored = false;
        if let Detail::Structure { status: previous, .. } = &body.detail
            && ((body.group_id == MOBILE_DEPOT_GROUP
                && previous.state == ARMOR_REINFORCE
                && status.state == ARMOR_VULNERABLE)
                || (body.group_id == CUSTOMS_OFFICE_GROUP
                    && body.owner_id != INTERBUS_CORPORATION_ID
                    && previous.state == CUSTOMS_SHIELD_REINFORCE
                    && status.state == CUSTOMS_VULNERABLE))
            && let Some(health) = self.structure_health.get_mut(&structure_id)
        {
            health.resume_recharge(at);
        }
        if let Detail::Structure { status: previous, .. } = &body.detail
            && body.group_id != MOBILE_DEPOT_GROUP
            && (if body.type_id == SKYHOOK_SILO_TYPE {
                status.state == SHIELD_VULNERABLE
            } else if reinforced_once(body.group_id) {
                previous.state != status.state
                    && matches!(status.state, SHIELD_VULNERABLE | ARMOR_REINFORCE | ARMOR_VULNERABLE)
            } else {
                body.category_id == STRUCTURE_CATEGORY
                    && body.group_id != FW_INFRASTRUCTURE_HUB_GROUP_ID
                    && (previous.state != status.state
                        || (matches!(status.state, 110 | crate::world::DEPLOY_VULNERABLE)
                            && previous.timer.is_some()
                            && status.timer.is_none()))
            })
            && let Some(health) = self.structure_health.get_mut(&structure_id)
        {
            let before = health.state_at(at);
            if body.type_id == SKYHOOK_SILO_TYPE {
                health.set_silo_shield(1.0, at);
            } else {
                health.set_layer(status.state, at);
            }
            restored = before != health.state_at(at);
        }
        let stamp = self.next_stamp(at);
        let system = Arc::make_mut(&mut self.system);
        if let Detail::Structure { status: current, .. } = &mut system.bodies[index].detail {
            **current = status;
        }
        let change = payload::structure_slim_change(stamp, system, index);
        let mut out: Vec<_> = Self::broadcast_body_change(self.structure_audience(), change);
        if power_lost && let Some(controller) = self.controller_of_structure(structure_id) {
            out.extend(self.release_structure_fighters(controller, true, at));
        }
        if restored && let Some(subject) = self.subject(structure_id, at) {
            out.extend(self.announce_damage_state(&subject, at));
        }
        out
    }

    /// The host sets a dynamic slim-item field of a structure (`SetSlimField`). A value already set is not told again.
    pub(crate) fn set_structure_slim_field(
        &mut self,
        structure_id: i64,
        name: String,
        value: crate::link::SlimValue,
        at: i64,
    ) -> Vec<Out> {
        let Some(index) = self.structure_index(structure_id) else { return Vec::new() };
        let Detail::Structure { slim_fields, .. } = &self.system.bodies[index].detail else {
            return Vec::new();
        };
        if name == "ownerID" {
            let crate::link::SlimValue::Tuple(owners) = value else { return Vec::new() };
            let [
                crate::link::SlimValue::Int(owner),
                crate::link::SlimValue::Int(corporation),
                crate::link::SlimValue::Int(alliance),
            ] = owners.as_slice()
            else {
                return Vec::new();
            };
            let body = &self.system.bodies[index];
            if body.owner_id == *owner
                && matches!(&body.detail, Detail::Structure { corporation_id, alliance_id, .. }
                    if corporation_id == corporation && alliance_id == alliance)
            {
                return Vec::new();
            }
            let stamp = self.next_stamp(at);
            let system = Arc::make_mut(&mut self.system);
            let body = &mut system.bodies[index];
            body.owner_id = *owner;
            if let Detail::Structure { corporation_id, alliance_id, .. } = &mut body.detail {
                *corporation_id = *corporation;
                *alliance_id = *alliance;
            }
            let change = payload::structure_slim_change(stamp, system, index);
            return Self::broadcast_body_change(self.structure_audience(), change);
        }
        if self.system.bodies[index].type_id == SKYHOOK_SILO_TYPE && name == "shieldCharge" {
            if let crate::link::SlimValue::Real(fraction) = value
                && let Some(health) = self.structure_health.get_mut(&structure_id)
                && (0.0..health.state_at(at).shield).contains(&fraction)
            {
                health.set_silo_shield(fraction, at);
                if let Some(subject) = self.subject(structure_id, at) {
                    return self.announce_damage_state(&subject, at);
                }
            }
            return Vec::new();
        }
        if slim_fields.get(&name) == Some(&value) {
            return Vec::new();
        }
        let stamp = self.next_stamp(at);
        let system = Arc::make_mut(&mut self.system);
        if let Detail::Structure { slim_fields, .. } = &mut system.bodies[index].detail {
            slim_fields.insert(name, value);
        }
        let change = payload::structure_slim_change(stamp, system, index);
        Self::broadcast_body_change(self.structure_audience(), change)
    }

    /// The host refreshes the fitted module tuples and refinery target moon on the slim item.
    pub(crate) fn set_structure_moon_mining_state(
        &mut self,
        structure_id: i64,
        closest_moon_id: i64,
        modules: Vec<crate::link::StructureModule>,
        at: i64,
    ) -> Vec<Out> {
        let Some(index) = self.structure_index(structure_id) else { return Vec::new() };
        let Detail::Structure { modules: current_modules, closest_moon_id: current_moon, .. } =
            &self.system.bodies[index].detail
        else {
            return Vec::new();
        };
        if *current_moon == closest_moon_id && current_modules.as_ref() == modules.as_slice() {
            return Vec::new();
        }
        let stamp = self.next_stamp(at);
        let system = Arc::make_mut(&mut self.system);
        if let Detail::Structure { modules: current_modules, closest_moon_id: current_moon, .. } =
            &mut system.bodies[index].detail
        {
            *current_modules = modules.into_boxed_slice();
            *current_moon = closest_moon_id;
        }
        let changed = payload::structure_slim_change(stamp, system, index);
        Self::broadcast_body_change(self.structure_audience(), changed)
    }

    /// A hit on a structure of this system: its layers take what the hit does, cut to the per-second limit of the layer it lands in. Told to the host
    /// when a layer is emptied or a layer's repair is paused in this second (`StructureDamaged`). A structure not in space is left alone.
    pub(crate) fn damage_structure(&mut self, structure_id: i64, raw: Damage, now: i64) -> Vec<Out> {
        self.damage_structure_from(structure_id, raw, now, 0).0
    }

    pub(crate) fn starbase_range(&self, session: SessionId, target: i64) -> Option<f64> {
        let unit = self.deployables.get(&target)?;
        let pilot = self.pilots.get(&session)?;
        if !self.structure_health.contains_key(&target)
            || matches!(unit.slim_fields.get("posState"), Some(crate::link::SlimValue::Int(3)))
        {
            return None;
        }
        Some(
            (crate::deployable::distance(unit.position, pilot.ship.position)
                - unit.spec.radius
                - pilot.ship.spec.radius)
                .max(0.0),
        )
    }

    pub(crate) fn starbase_update(&mut self, id: i64, source: i64, now: i64, repaired: bool) -> Vec<Out> {
        let Some(subject) = self.subject(id, now) else { return Vec::new() };
        let state = self.structure_health[&id].state_at(now);
        let mut out = self.announce_damage_state(&subject, now);
        out.push(Out::StructureDamaged {
            structure_id: id,
            depleted: if state.structure <= 0.0 { Some(Layer::Structure) } else { None },
            over_threshold: false,
            checkpoint: None,
            attack: Some(StructureAttack {
                aggressor_id: source,
                state: if repaired { 222 } else { 220 },
                shield: state.shield,
                armor: state.armor,
                hull: state.structure,
            }),
        });
        out
    }

    pub(crate) fn damage_structure_from(
        &mut self,
        structure_id: i64,
        raw: Damage,
        now: i64,
        aggressor_id: i64,
    ) -> (Vec<Out>, Option<f64>) {
        if let Some(unit) = self.deployables.get(&structure_id)
            && matches!(
                unit.role,
                crate::deployable::Role::ControlTower { .. } | crate::deployable::Role::AnalysisBeacon { .. }
            )
        {
            if matches!(unit.slim_fields.get("posState"), Some(crate::link::SlimValue::Int(3))) {
                return (Vec::new(), None);
            }
            let Some(health) = self.structure_health.get_mut(&structure_id) else {
                return (Vec::new(), None);
            };
            let Some(hit) = health.apply(now, raw) else { return (Vec::new(), None) };
            let taken = hit.taken.shield + hit.taken.armor + hit.taken.structure;
            return (self.starbase_update(structure_id, aggressor_id, now, false), Some(taken));
        }
        let Some(index) = self.structure_index(structure_id) else {
            return (Vec::new(), None);
        };
        let body = &self.system.bodies[index];
        if body.group_id == FW_INFRASTRUCTURE_HUB_GROUP_ID
            && !matches!(&body.detail, Detail::Structure { status, .. } if status.state == FW_CONTROL_BUNKER_VULNERABLE_STATE)
        {
            return (Vec::new(), None);
        }
        let depot_state = match &body.detail {
            Detail::Structure { status, .. } if body.group_id == MOBILE_DEPOT_GROUP => Some(status.state),
            _ => None,
        };
        if depot_state == Some(ARMOR_REINFORCE) {
            return (Vec::new(), None);
        }
        let orbital_damage_state = match &body.detail {
            Detail::Structure { status, .. }
                if matches!(body.group_id, CUSTOMS_OFFICE_GROUP | ORBITAL_CONSTRUCTION_PLATFORM_GROUP) =>
            {
                Some(status.state)
            }
            _ => None,
        };
        let customs_state = match &body.detail {
            Detail::Structure { status, .. }
                if body.group_id == CUSTOMS_OFFICE_GROUP && body.owner_id != INTERBUS_CORPORATION_ID =>
            {
                Some(status.state)
            }
            _ => None,
        };
        if customs_state == Some(CUSTOMS_SHIELD_REINFORCE) {
            return (Vec::new(), None);
        }
        let silo = body.type_id == SKYHOOK_SILO_TYPE;
        if silo
            && !matches!(&body.detail, Detail::Structure { status, .. } if status.state == SHIELD_VULNERABLE)
        {
            return (Vec::new(), None);
        }
        let reinforced_state = match &body.detail {
            Detail::Structure { status, .. } if reinforced_once(body.group_id) => Some(status.state),
            _ => None,
        };
        if reinforced_state
            .is_some_and(|state| !matches!(state, SHIELD_VULNERABLE | ARMOR_VULNERABLE | HULL_VULNERABLE))
        {
            return (Vec::new(), None);
        }
        if body.category_id == STRUCTURE_CATEGORY
            && body.group_id != FW_INFRASTRUCTURE_HUB_GROUP_ID
            && reinforced_state.is_none()
            && !matches!(&body.detail, Detail::Structure { status, .. }
                if matches!(status.state, 102 | 110 | 112 | 114 | 115 | 116))
        {
            return (Vec::new(), None);
        }
        let Some(health) = self.structure_health.get_mut(&structure_id) else { return (Vec::new(), None) };
        if silo && health.state_at(now).shield <= 0.0 {
            return (Vec::new(), None);
        }
        let attack_state = match &body.detail {
            Detail::Structure { status, .. }
                if (silo || body.category_id == STRUCTURE_CATEGORY || reinforced_state.is_some())
                    && aggressor_id > 0 =>
            {
                Some(status.state)
            }
            _ => None,
        };
        let durable_state = match &body.detail {
            Detail::Structure { status, .. }
                if (body.group_id == SKYHOOK_GROUP && !silo)
                    || (body.category_id == STRUCTURE_CATEGORY
                        && body.group_id != FW_INFRASTRUCTURE_HUB_GROUP_ID
                        && reinforced_state.is_none()
                        && !silo) =>
            {
                Some(status.state)
            }
            _ => None,
        };
        let already_paused = durable_state.is_some() && health.repair_paused(now);
        let before = attack_state.map(|_| health.state_at(now));
        // the host limits the notices itself, and has to know that it is shot and what is left: one report a second
        let first_of_second = !health.hit_this_second(now);
        let shield_before = (depot_state == Some(SHIELD_VULNERABLE)
            || customs_state == Some(CUSTOMS_SHIELD_VULNERABLE))
        .then(|| health.state_at(now).shield);
        let Some(mut hit) = health.apply(now, raw) else { return (Vec::new(), None) };
        if let Some(before) = shield_before
            && before >= 0.25
            && health.state_at(now).shield <= 0.25
        {
            // The vulnerable shield layer ends at 25%. Discard overkill before a second hit can land.
            health.reinforce_at_quarter_shield(now);
            hit.taken.shield = (before - 0.25) * health.health_snapshot().vitals().shield_capacity;
            hit.taken.armor = 0.0;
            hit.taken.structure = 0.0;
            hit.emptied = vec![Layer::Shield];
            let system = Arc::make_mut(&mut self.system);
            if let Detail::Structure { status, .. } = &mut system.bodies[index].detail {
                status.state =
                    if customs_state.is_some() { CUSTOMS_SHIELD_REINFORCE } else { ARMOR_REINFORCE };
            }
        }
        if silo && hit.emptied.contains(&Layer::Shield) {
            health.set_silo_shield(0.0, now);
            hit.emptied = vec![Layer::Shield];
            hit.taken.armor = 0.0;
            hit.taken.structure = 0.0;
        } else if reinforced_state == Some(SHIELD_VULNERABLE) && hit.emptied.contains(&Layer::Shield) {
            // the hit that empties the shield starts the reinforcement and does nothing to the armor and the hull
            health.set_layer(ARMOR_REINFORCE, now);
            hit.emptied = vec![Layer::Shield];
            hit.taken.armor = 0.0;
            hit.taken.structure = 0.0;
            let system = Arc::make_mut(&mut self.system);
            if let Detail::Structure { status, .. } = &mut system.bodies[index].detail {
                // no further hit lands before the host answers with the timer
                status.state = ARMOR_REINFORCE;
            }
        }
        let applied = Some(hit.taken.shield + hit.taken.armor + hit.taken.structure);
        if let Some(state) = depot_state.or(customs_state).or(orbital_damage_state) {
            let after = health.state_at(now);
            let attack = StructureAttack {
                aggressor_id,
                state,
                shield: after.shield,
                armor: after.armor,
                hull: after.structure,
            };
            return (
                vec![Out::StructureDamaged {
                    structure_id,
                    depleted: hit.emptied.last().copied(),
                    over_threshold: hit.over_threshold,
                    checkpoint: None,
                    attack: Some(attack),
                }],
                applied,
            );
        }
        let checkpoint = durable_state.map(|state| health.checkpoint(state, now));
        if hit.emptied.is_empty() {
            let attack = attack_state.zip(before).and_then(|(state, before)| {
                let after = health.state_at(now);
                // Only the active layer counts. The shield starts a repair window below 95%.
                let starts_attack = match state {
                    _ if silo => after.shield < before.shield,
                    _ if reinforced_state.is_some() => first_of_second,
                    110 => before.shield >= 0.95 && after.shield < 0.95 && hit.taken.shield > 0.0,
                    112 => before.armor >= 1.0 && hit.taken.armor > 0.0,
                    102 | 114..=116 => before.structure >= 1.0 && hit.taken.structure > 0.0,
                    _ => false,
                };
                starts_attack.then_some(StructureAttack {
                    aggressor_id,
                    state,
                    shield: after.shield,
                    armor: after.armor,
                    hull: after.structure,
                })
            });
            let pause = hit.over_threshold && !already_paused;
            // A checkpoint must leave the scene with the hit so it can survive a simulation restart.
            let changed_checkpoint = checkpoint.is_some() && applied.is_some_and(|damage| damage > 0.0);
            return if pause || attack.is_some() || changed_checkpoint {
                (
                    vec![Out::StructureDamaged {
                        structure_id,
                        depleted: None,
                        over_threshold: pause,
                        attack,
                        checkpoint,
                    }],
                    applied,
                )
            } else {
                (Vec::new(), applied)
            };
        }
        // one notice per emptied layer, from the shallowest: the host's timeline takes the shield's depletion before the armor's
        let told = hit
            .emptied
            .into_iter()
            .map(|layer| Out::StructureDamaged {
                structure_id,
                depleted: Some(layer),
                over_threshold: hit.over_threshold,
                attack: None,
                checkpoint,
            })
            .collect();
        (told, applied)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::scene::tests::{NOON, structure_placement, system};

    #[test]
    fn body_change_fanout_keeps_order_values_and_wire_bytes() {
        let mut scene = Scene::new(system());
        let placement = structure_placement(&scene, NOON);
        let item = placement.structure_id;
        assert!(scene.place_structure(placement, NOON).is_empty());
        let index = scene.structure_index(item).unwrap();
        for action in [
            payload::add_structure(123, &scene.system, index, NOON).unwrap(),
            payload::structure_slim_change(124, &scene.system, index),
            payload::remove_ships(125, [item]),
        ] {
            for audience in [vec![], vec![4], vec![4, 1, 2]] {
                let expected: Vec<_> =
                    audience.iter().map(|&session| Scene::update(session, vec![action.clone()])).collect();
                let actual = Scene::broadcast_body_change(audience, action.clone());
                assert_eq!(actual, expected);
                for (a, b) in actual.into_iter().zip(expected) {
                    let (Out::Notify { args: a, .. }, Out::Notify { args: b, .. }) = (a, b) else {
                        panic!("expected only body notifications");
                    };
                    assert_eq!(a.into_bytes(), b.into_bytes());
                }
            }
        }
    }
}
