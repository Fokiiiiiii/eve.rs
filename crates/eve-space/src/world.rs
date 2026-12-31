//! A solar system's stations and celestials, built from the static data: what a ship undocking finds around it.
use std::collections::{HashMap, HashSet};
use std::sync::Arc;

use eve_destiny::Vec3;
use serde_json::Value;

use crate::names;
use crate::sde::{Sde, SdeError, english, f, i};
use crate::security;

mod capital_sizes;
pub(crate) use capital_sizes::CapitalSizes;

/// What kind of body a ball stands for. The kind decides its flags and how it is named.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum BodyKind {
    Station,
    Planet,
    Moon,
    Belt,
    Star,
    Stargate,
    /// An Upwell structure the host put in space (protocol 59): a body of the system, shown with the state the host gives it.
    Structure,
    /// A wormhole end the host puts in space (protocol 63): a body of its system whose far end is in another system.
    Wormhole,
    /// A durable public tournament arena beacon placed by the host.
    TournamentBeacon,
    /// A static transfer or origin conduit in one isolated Abyssal room.
    AbyssalConduit,
    AbyssalEnvironment,
    /// A moon extraction's non-mineable shell ball, persisted by the host.
    MoonChunk,
}

/// The category of a structure's item (`categoryID` 65 in the client).
pub const STRUCTURE_CATEGORY: i32 = 65;
/// SDE build 3396210 typeDogma marks capital-sized hulls with this attribute.
const ATTRIBUTE_IS_CAPITAL_SIZE: i64 = 1785;
/// The category of a deployable (`categoryID` 22 in the client).
pub const DEPLOYABLE_CATEGORY: i32 = 22;
/// The group of the orbital skyhook (SDE 4736): an orbital of its planet.
pub const SKYHOOK_GROUP: i32 = 4_736;
pub const MOBILE_DEPOT_GROUP: i32 = 1246;
pub const SKYHOOK_SILO_TYPE: i32 = 81_933;
/// The group of the mercenary den (SDE 4810): a deployable that is shot and reinforced like a structure.
pub const MERCENARY_DEN_GROUP: i32 = 4_810;
/// The states of a body that is reinforced once, when its shield is first empty (the client's `orbitalSkyhook/const.py`): the shield can be shot, the armor
/// timer runs and nothing can be shot, the armor can be shot, the hull can be shot. Any other state (it is being built) cannot be shot.
pub const SHIELD_VULNERABLE: i32 = 210;
pub const ARMOR_REINFORCE: i32 = 211;
pub const ARMOR_VULNERABLE: i32 = 212;
pub const HULL_VULNERABLE: i32 = 214;

/// Whether a group is reinforced once, by the states above.
pub const fn reinforced_once(group_id: i32) -> bool {
    matches!(group_id, SKYHOOK_GROUP | MERCENARY_DEN_GROUP)
}
/// The category of an orbital (a customs office of a planet, categoryOrbital 46 in the client's constants).
pub const ORBITAL_CATEGORY: i32 = 46;

pub const DEPLOY_VULNERABLE: i32 = 116;

/// The slim fields of a structure, as the host has them: the sim shows them and decides nothing about them (ADR 0012, rule 3). A timer is
/// `(start, end, paused)` in filetime; `repairing` is `None` when the client should show no repair at all.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct StructureStatus {
    pub state: i32,
    pub upkeep_state: i32,
    pub timer: Option<(i64, i64, Option<i64>)>,
    pub unanchoring: Option<i64>,
    pub repairing: Option<bool>,
    pub deployment: Option<(i64, i64)>,
}

/// What only some bodies have.
#[derive(Debug, Clone, PartialEq)]
pub enum Detail {
    None,
    Station {
        corporation_id: i64,
    },
    Structure {
        corporation_id: i64,
        alliance_id: i64,
        // Dynamic structures are rare; keep their larger state out of every static body's inline layout.
        status: Box<StructureStatus>,
        /// The planet of a customs office (0 for an Upwell structure): see `StructurePlacement::planet_id`.
        planet_id: i64,
        /// Fitted hardpoint/service modules on the slim structure ball, outside the common body layout.
        modules: Box<[crate::link::StructureModule]>,
        /// The moon the Standup Moon Drill aims at, zero when no refinery profile exists.
        closest_moon_id: i64,
        jump_bridge_destination: i32,
        yaw: f64,
        /// The dynamic slim-item fields the host set (`SetSlimField`), by name, stored outside the common layout.
        slim_fields: Box<std::collections::BTreeMap<String, crate::link::SlimValue>>,
    },
    Stargate {
        destination_system: i32,
        destination_gate: i64,
        destination_name: String,
        destination_security: f64,
        destination_faction: Option<i64>,
        /// Whether the jump leads to less safe space (the client warns before it).
        hazardous: bool,
        /// The gate's rotation as the slim item carries it (yaw, pitch, roll), stored outside the common layout.
        facing: Option<Box<[f64; 3]>>,
        /// The way the gate faces: the unit vector from its system to the one it leads to (what ships that jump appear in front of).
        /// Stored out of line so every body without a heading does not carry its full size.
        heading: Option<Box<Vec3>>,
    },
    /// A wormhole end: its client-visible slim state and the far end it leads to (system, body ID, class, position and radius), plus its ship mass limit.
    Wormhole {
        destination_system: i32,
        destination_end: i64,
        destination_class: i32,
        nebula_type_id: i32,
        wormhole_age: i32,
        wormhole_size: f64,
        max_ship_jump_mass_category: i32,
        destination_position: Vec3,
        destination_radius: f64,
        max_jump_mass: f64,
    },
    AbyssalConduit {
        direction: Vec3,
        is_open: bool,
    },
    AirObject {
        object_id: i32,
        rotation: [f64; 3],
        direction: Vec3,
        targetable: bool,
    },
    AbyssalEnvironment {
        direction: Vec3,
    },
    MoonChunk {
        source_structure_id: i64,
        module_id: i64,
        module_type_id: i32,
        moon_id: i64,
        phase: String,
        phase_started_filetime: i64,
    },
}

/// A body of a solar system: a rigid ball with the identity the client shows for it.
#[derive(Debug, Clone, PartialEq)]
pub struct Body {
    pub id: i64,
    pub type_id: i32,
    pub group_id: i32,
    pub category_id: i32,
    pub owner_id: i64,
    pub name: String,
    pub kind: BodyKind,
    pub position: Vec3,
    pub radius: f64,
    pub graphic_id: Option<i64>,
    pub detail: Detail,
}

/// A solar system with everything in it that does not move.
#[derive(Debug, Clone)]
pub struct SolarSystem {
    pub id: i32,
    pub name: String,
    pub constellation_id: i32,
    pub region_id: i32,
    pub faction_id: Option<i64>,
    pub security: f64,
    /// The bodies in the order the client is sent them: stations, then the celestials (planets, moons, belts and the star) by id, then the stargates.
    pub bodies: Vec<Body>,
}

/// The unit vector from one system's position to another's (plain double arithmetic, as the reference's `normalizeVector` does it).
fn heading(from: Vec3, to: Vec3) -> Option<Vec3> {
    let (x, y, z) = (to.x - from.x, to.y - from.y, to.z - from.z);
    let length = (x * x + y * y + z * z).sqrt();
    (length.is_finite() && length > 0.0).then(|| Vec3::new(x / length, y / length, z / length))
}

impl SolarSystem {
    pub fn body(&self, id: i64) -> Option<&Body> {
        self.bodies.iter().find(|b| b.id == id)
    }

    pub fn stations(&self) -> impl Iterator<Item = &Body> {
        self.bodies.iter().filter(|b| b.kind == BodyKind::Station)
    }
}

#[derive(Debug, Clone)]
struct TypeInfo {
    group_id: i32,
    radius: f64,
    graphic_id: Option<i64>,
}

#[derive(Debug, Clone)]
struct SystemInfo {
    name: String,
    position: Vec3,
    constellation_id: i32,
    region_id: i32,
    faction_id: Option<i64>,
    security: f64,
}

/// The tables every system is built from, read once.
pub struct World {
    systems: HashMap<i64, Arc<SolarSystem>>,
    field_capital_size_by_type: Arc<CapitalSizes>,
    pub(crate) profiles: Arc<SimulationProfiles>,
    wrecks: Arc<crate::wreck_types::WreckCatalog>,
}

#[derive(Debug, Default)]
pub(crate) struct SimulationProfiles {
    // The profiles never grow after loading; spare emitter slots are particularly large.
    pub(crate) electronic: HashMap<i32, Box<[crate::npc::electronic::Emitter]>>,
    pub(crate) drone_bandwidth_suppressors: HashSet<i32>,
    pub(crate) ice_drone: HashMap<i32, bool>,
    pub(crate) turrets: HashMap<i32, (f64, f64)>,
    pub(crate) fof_ranges: HashMap<i32, f64>,
    pub(crate) behavior_hulls: HashMap<i32, crate::brains::spawning::BehaviorHull>,
}

struct WorldIndex {
    types: HashMap<i64, TypeInfo>,
    category_of_group: HashMap<i64, i32>,
    systems: HashMap<i64, SystemInfo>,
    corporations: HashMap<i64, String>,
    operations: HashMap<i64, String>,
}

#[cfg(test)]
mod field_tests;

impl World {
    pub fn load(sde: Sde) -> Result<Self, SdeError> {
        let mut category_of_group = HashMap::new();
        let mut group_names = HashMap::new();
        let groups = sde.scan("groups", None, |key, record| {
            group_names.insert(key, Arc::from(record["name"]["en"].as_str().unwrap_or_default()));
            if let Some(category) = i(record, "categoryID") {
                category_of_group.insert(key, category as i32);
            }
        });
        let mut wreck_types = crate::wreck_types::WreckTypes::default();
        let mut types = HashMap::new();
        sde.scan("types", None, |key, record| {
            wreck_types.record(key, record, &group_names);
            if let Some(group_id) = i(record, "groupID") {
                types.insert(
                    key,
                    TypeInfo {
                        group_id: group_id as i32,
                        radius: f(record, "radius").unwrap_or(0.0),
                        graphic_id: i(record, "graphicID"),
                    },
                );
            }
        })?;
        drop(group_names);
        let mut field_capital_size_by_type =
            CapitalSizes::from_type_ids(types.keys().filter_map(|type_id| i32::try_from(*type_id).ok()));
        // Filter on the integer token's digits only; the JSON check below verifies the field and value.
        let mut profiles = SimulationProfiles::default();
        let effects = crate::npc::electronic::bindings(&sde)?;
        let mut hull_weapons = HashMap::new();
        if sde.dir().join("dogmaEffects.jsonl").is_file() {
            sde.scan("dogmaEffects", None, |id, row| {
                if row["name"].as_str() == Some("targetAttack")
                    && let Some(guid) = row["guid"].as_str().filter(|value| value.starts_with("effects."))
                {
                    hull_weapons.insert(id, guid.to_owned());
                }
            })?;
        }
        let capital_attribute_needle = ATTRIBUTE_IS_CAPITAL_SIZE.to_string();
        sde.scan_matching(
            "typeDogma",
            |line| {
                line.contains("dogmaEffects")
                    || line.contains(&capital_attribute_needle)
                    || line.contains("620")
                    || line.contains("2700")
                    || line.contains("43702")
                    || line.contains("3438")
                    || line.contains("265")
                    || line.contains("263")
            },
            |key, record| {
                // targetDroneBandwidthMultiplier, applied when a CONCORD responder acquires its lock.
                if let Ok(type_id) = i32::try_from(key)
                    && record["dogmaEffects"].as_array().is_some_and(|effects| {
                        effects.iter().any(|effect| i(effect, "effectID") == Some(3661))
                    })
                {
                    profiles.drone_bandwidth_suppressors.insert(type_id);
                }
                if let Some(attributes) = record["dogmaAttributes"].as_array() {
                    let attribute = |id| {
                        attributes
                            .iter()
                            .find(|a| i(a, "attributeID") == Some(id))
                            .and_then(|a| f(a, "value"))
                    };
                    if types.get(&key).and_then(|t| category_of_group.get(&i64::from(t.group_id)))
                        == Some(&11)
                    {
                        let emitters = crate::npc::electronic::load(record, &effects, attribute);
                        if !emitters.is_empty() {
                            profiles.electronic.insert(key as i32, emitters.into_boxed_slice());
                        }
                    }
                    if let Some(info) = types.get(&key)
                        && let Some(&category @ (11 | 18)) = category_of_group.get(&i64::from(info.group_id))
                        && let Ok(type_id) = i32::try_from(key)
                    {
                        let weapon = record["dogmaEffects"]
                            .as_array()
                            .into_iter()
                            .flatten()
                            .filter_map(|effect| i(effect, "effectID"))
                            .find_map(|id| hull_weapons.get(&id).map(|fx| (id as i32, fx.as_str())));
                        if let Some(profile) = crate::brains::spawning::BehaviorHull::load(
                            type_id,
                            info.group_id,
                            category,
                            info.radius,
                            info.graphic_id.unwrap_or(0) as i32,
                            attribute,
                            weapon,
                        ) {
                            profiles.behavior_hulls.insert(type_id, profile);
                        }
                    }
                    if let Some(range) = attribute(2700).filter(|range| *range > 0.0) {
                        profiles.fof_ranges.insert(key as i32, range);
                    }
                    if types.get(&key).is_some_and(|t| t.group_id == 101) {
                        // Required skill 1 distinguishes ice harvesting drones from ore miners.
                        match attribute(182) {
                            Some(43702.0) => {
                                profiles.ice_drone.insert(key as i32, true);
                            }
                            Some(3438.0) => {
                                profiles.ice_drone.insert(key as i32, false);
                            }
                            _ => {}
                        }
                    }
                    if let (Some(cycle), Some(resolution)) = (attribute(51), attribute(620))
                        && cycle > 0.0
                        && resolution > 0.0
                    {
                        profiles.turrets.insert(key as i32, (cycle, resolution));
                    }
                }
                let is_capital_size =
                    record.get("dogmaAttributes").and_then(Value::as_array).is_some_and(|attributes| {
                        attributes.iter().any(|attribute| {
                            i(attribute, "attributeID") == Some(ATTRIBUTE_IS_CAPITAL_SIZE)
                                && f(attribute, "value").is_some_and(|value| value > 0.0)
                        })
                    });
                if is_capital_size && let Ok(type_id) = i32::try_from(key) {
                    field_capital_size_by_type.mark_capital(type_id);
                }
            },
        )?;
        // Report type and dogma read errors before group errors, as before.
        groups?;
        // a system without a faction of its own belongs to its constellation's, and that to its region's
        let mut constellation_factions = HashMap::new();
        sde.scan("mapConstellations", None, |key, record| {
            if let Some(faction) = i(record, "factionID") {
                constellation_factions.insert(key, faction);
            }
        })?;
        let mut region_factions = HashMap::new();
        sde.scan("mapRegions", None, |key, record| {
            if let Some(faction) = i(record, "factionID") {
                region_factions.insert(key, faction);
            }
        })?;
        let mut systems = HashMap::new();
        sde.scan("mapSolarSystems", None, |key, record| {
            let constellation = i(record, "constellationID").unwrap_or(0);
            let region = i(record, "regionID").unwrap_or(0);
            let faction = i(record, "factionID")
                .or_else(|| constellation_factions.get(&constellation).copied())
                .or_else(|| region_factions.get(&region).copied())
                .filter(|faction| *faction > 0);
            systems.insert(
                key,
                SystemInfo {
                    name: record.get("name").map(english).unwrap_or_default(),
                    position: Self::position(record),
                    constellation_id: i(record, "constellationID").unwrap_or(0) as i32,
                    region_id: i(record, "regionID").unwrap_or(0) as i32,
                    faction_id: faction,
                    security: f(record, "securityStatus").unwrap_or(0.0),
                },
            );
        })?;
        let mut corporations = HashMap::new();
        sde.scan("npcCorporations", None, |key, record| {
            corporations.insert(key, record.get("name").map(english).unwrap_or_default());
        })?;
        let mut operations = HashMap::new();
        sde.scan("stationOperations", None, |key, record| {
            operations.insert(key, record.get("operationName").map(english).unwrap_or_default());
        })?;
        let systems =
            WorldIndex { types, category_of_group, systems, corporations, operations }.load_systems(&sde)?;
        Ok(Self {
            systems,
            profiles: Arc::new(profiles),
            field_capital_size_by_type: Arc::new(field_capital_size_by_type),
            wrecks: Arc::new(wreck_types.into_catalog()),
        })
    }

    /// The item types the wreck rules look up (`crate::wreck_types`).
    pub fn wreck_catalog(&self) -> Arc<crate::wreck_types::WreckCatalog> {
        Arc::clone(&self.wrecks)
    }

    pub(crate) fn field_capital_size_by_type(&self) -> Arc<CapitalSizes> {
        Arc::clone(&self.field_capital_size_by_type)
    }

    pub fn system_name(&self, system_id: i64) -> Option<&str> {
        self.systems.get(&system_id).map(|s| s.name.as_str())
    }

    fn position(record: &Value) -> Vec3 {
        let p = record.get("position");
        let axis = |name: &str| p.and_then(|p| p.get(name)).and_then(Value::as_f64).unwrap_or(0.0);
        Vec3::new(axis("x"), axis("y"), axis("z"))
    }

    /// An owned copy of the indexed system.
    pub fn system(&self, system_id: i32) -> Result<SolarSystem, SdeError> {
        self.shared_system(system_id).map(|system| (*system).clone())
    }

    pub(crate) fn shared_system(&self, system_id: i32) -> Result<Arc<SolarSystem>, SdeError> {
        self.systems.get(&i64::from(system_id)).cloned().ok_or(SdeError::UnknownSystem(system_id))
    }
}

fn reserve_celestial_children<T>(bodies: &mut Vec<T>, children: usize) {
    // Planet child lists are a capacity hint, never a source of body data.
    // Ignore implausibly large hints and leave normal growth as the fallback.
    if children <= 1024 {
        let _ = bodies.try_reserve_exact(children + 1); // include the star
    }
}

fn assemble_bodies(mut stations: Vec<Body>, mut celestials: Vec<Body>, mut gates: Vec<Body>) -> Vec<Body> {
    // Keep each group's stable ID order, but move the celestial allocation into
    // systems with no stations and reserve the known final length in one step.
    stations.sort_by_key(|body| body.id);
    celestials.sort_by_key(|body| body.id);
    gates.sort_by_key(|body| body.id);
    let count = stations.len() + celestials.len() + gates.len();
    let mut bodies = if stations.is_empty() {
        celestials
    } else {
        stations.reserve_exact(count - stations.len());
        stations.extend(celestials);
        stations
    };
    bodies.reserve_exact(count - bodies.len());
    bodies.extend(gates);
    bodies
}

impl WorldIndex {
    fn type_info(&self, type_id: i64) -> Option<&TypeInfo> {
        self.types.get(&type_id)
    }

    fn category(&self, group_id: i32) -> i32 {
        self.category_of_group.get(&i64::from(group_id)).copied().unwrap_or(0)
    }

    fn system_of(&self, record: &Value) -> Option<(i64, &SystemInfo)> {
        let id = i(record, "solarSystemID")?;
        Some((id, self.systems.get(&id)?))
    }

    /// Read each body table once, before the simulation accepts any connections.
    fn load_systems(self, sde: &Sde) -> Result<HashMap<i64, Arc<SolarSystem>>, SdeError> {
        let mut stations = HashMap::<i64, Vec<Body>>::new();
        sde.scan("npcStations", None, |key, record| {
            let Some((system_id, info)) = self.system_of(record) else { return };
            let type_id = i(record, "typeID").unwrap_or(0);
            let (group_id, radius, graphic_id) =
                self.type_info(type_id).map_or((0, 0.0, None), |t| (t.group_id, t.radius, t.graphic_id));
            let owner = i(record, "ownerID").unwrap_or(0);
            let operation =
                i(record, "operationID").and_then(|o| self.operations.get(&o)).map(String::as_str);
            let use_operation = record.get("useOperationName").and_then(Value::as_bool).unwrap_or(false);
            let name = names::station(
                &info.name,
                i(record, "celestialIndex").unwrap_or(0) as i32,
                i(record, "orbitIndex").map(|m| m as i32),
                self.corporations.get(&owner).map_or("", String::as_str),
                if use_operation { operation } else { None },
            );
            stations.entry(system_id).or_default().push(Body {
                id: key,
                type_id: type_id as i32,
                group_id,
                category_id: self.category(group_id),
                owner_id: owner,
                name,
                kind: BodyKind::Station,
                position: World::position(record),
                radius,
                graphic_id,
                detail: Detail::Station { corporation_id: owner },
            });
        })?;

        let mut celestials = HashMap::<i64, Vec<Body>>::new();
        let mut child_hints = HashMap::<i64, usize>::new();
        for (table, kind) in [
            ("mapPlanets", BodyKind::Planet),
            ("mapMoons", BodyKind::Moon),
            ("mapAsteroidBelts", BodyKind::Belt),
            ("mapStars", BodyKind::Star),
        ] {
            sde.scan(table, None, |key, record| {
                let Some((system_id, info)) = self.system_of(record) else { return };
                if kind == BodyKind::Planet {
                    let children = ["moonIDs", "asteroidBeltIDs"]
                        .iter()
                        .filter_map(|field| record.get(*field).and_then(Value::as_array))
                        .fold(0usize, |count, ids| count.saturating_add(ids.len()));
                    let hint = child_hints.entry(system_id).or_default();
                    *hint = hint.saturating_add(children);
                }
                let type_id = i(record, "typeID").unwrap_or(0);
                let type_info = self.type_info(type_id);
                let group_id = type_info.map_or(0, |t| t.group_id);
                let celestial_index = i(record, "celestialIndex").unwrap_or(0) as i32;
                let orbit_index = i(record, "orbitIndex").unwrap_or(0) as i32;
                let name = match kind {
                    BodyKind::Planet => names::planet(&info.name, celestial_index),
                    BodyKind::Moon => names::moon(&info.name, celestial_index, orbit_index),
                    BodyKind::Belt => names::belt(&info.name, celestial_index, orbit_index),
                    _ => names::star(&info.name),
                };
                celestials.entry(system_id).or_default().push(Body {
                    id: key,
                    type_id: type_id as i32,
                    group_id,
                    category_id: self.category(group_id),
                    owner_id: 1,
                    name,
                    kind,
                    position: World::position(record),
                    radius: f(record, "radius").or(type_info.map(|t| t.radius)).unwrap_or(0.0),
                    graphic_id: type_info.and_then(|t| t.graphic_id),
                    detail: Detail::None,
                });
            })?;
            if kind == BodyKind::Planet {
                for (system_id, hint) in std::mem::take(&mut child_hints) {
                    if let Some(bodies) = celestials.get_mut(&system_id) {
                        reserve_celestial_children(bodies, hint);
                    }
                }
            }
        }

        let mut gates = HashMap::<i64, Vec<Body>>::new();
        sde.scan("mapStargates", None, |key, record| {
            let Some((system_id, info)) = self.system_of(record) else { return };
            let type_id = i(record, "typeID").unwrap_or(0);
            let type_info = self.type_info(type_id);
            let group_id = type_info.map_or(0, |t| t.group_id);
            let destination = record.get("destination");
            let destination_system = destination.and_then(|d| i(d, "solarSystemID")).unwrap_or(0);
            let destination_info = self.systems.get(&destination_system);
            gates.entry(system_id).or_default().push(Body {
                id: key,
                type_id: type_id as i32,
                group_id,
                category_id: self.category(group_id),
                owner_id: info.faction_id.unwrap_or(1),
                name: names::stargate(destination_info.map_or("", |d| d.name.as_str())),
                kind: BodyKind::Stargate,
                position: World::position(record),
                radius: type_info.map_or(0.0, |t| t.radius),
                graphic_id: type_info.and_then(|t| t.graphic_id),
                detail: Detail::Stargate {
                    destination_system: destination_system as i32,
                    destination_gate: destination.and_then(|d| i(d, "stargateID")).unwrap_or(0),
                    destination_name: destination_info.map(|d| d.name.clone()).unwrap_or_default(),
                    destination_security: destination_info.map_or(0.0, |d| d.security),
                    destination_faction: destination_info.and_then(|d| d.faction_id),
                    hazardous: destination_info
                        .is_some_and(|d| security::hazardous_transition(info.security, d.security)),
                    facing: destination_info
                        .and_then(|d| crate::geo::stargate_facing(info.position, d.position))
                        .map(Box::new),
                    heading: destination_info.and_then(|d| heading(info.position, d.position)).map(Box::new),
                },
            });
        })?;
        Ok(self
            .systems
            .into_iter()
            .map(|(id, info)| {
                let mut bodies = assemble_bodies(
                    stations.remove(&id).unwrap_or_default(),
                    celestials.remove(&id).unwrap_or_default(),
                    gates.remove(&id).unwrap_or_default(),
                );
                // Release formatting growth slack; these names are immutable in the shared static world.
                for body in &mut bodies {
                    if body.name.capacity() > body.name.len() {
                        body.name = std::mem::take(&mut body.name).into_boxed_str().into_string();
                    }
                }
                (
                    id,
                    Arc::new(SolarSystem {
                        id: id as i32,
                        name: info.name,
                        constellation_id: info.constellation_id,
                        region_id: info.region_id,
                        faction_id: info.faction_id,
                        security: info.security,
                        // The static world outlives individual scenes; do not retain growth slack from assembly.
                        bodies: bodies.into_boxed_slice().into_vec(),
                    }),
                )
            })
            .collect())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn static_body_assembly_preserves_group_and_duplicate_order() {
        let body = |id, kind, label: &str| Body {
            id,
            type_id: 0,
            group_id: 0,
            category_id: 0,
            owner_id: 1,
            name: label.to_owned(),
            kind,
            position: Vec3::new(0.0, 0.0, 0.0),
            radius: 0.0,
            graphic_id: None,
            detail: Detail::None,
        };
        let stations = vec![body(9, BodyKind::Station, "s9"), body(2, BodyKind::Station, "s2")];
        let celestials = vec![
            body(6, BodyKind::Planet, "p6"),
            body(3, BodyKind::Moon, "m3"),
            body(6, BodyKind::Star, "star6"),
        ];
        let gates = vec![body(8, BodyKind::Stargate, "g8"), body(1, BodyKind::Stargate, "g1")];
        for (s, c, g, expected) in [
            (stations, celestials.clone(), gates.clone(), vec!["s2", "s9", "m3", "p6", "star6", "g1", "g8"]),
            (vec![], celestials, gates.clone(), vec!["m3", "p6", "star6", "g1", "g8"]),
            (vec![], vec![], gates, vec!["g1", "g8"]),
            (vec![], vec![], vec![], vec![]),
        ] {
            let bodies = assemble_bodies(s, c, g);
            assert_eq!(bodies.iter().map(|body| body.name.as_str()).collect::<Vec<_>>(), expected);
        }
    }

    fn load_fixture(label: &str, types: &str, groups: &str, dogma: &str) -> (World, Sde) {
        let directory = std::env::temp_dir().join(format!("eve-space-world-{label}-{}", std::process::id()));
        std::fs::create_dir_all(&directory).unwrap();
        let tables = [
            ("types", types),
            ("typeDogma", dogma),
            ("groups", groups),
            ("mapConstellations", ""),
            ("mapRegions", ""),
            ("npcCorporations", ""),
            ("stationOperations", ""),
            ("npcStations", ""),
            ("mapPlanets", ""),
            ("mapMoons", ""),
            ("mapAsteroidBelts", ""),
            ("mapStargates", ""),
            ("mapSolarSystems", "{\"_key\":30000001}\n{\"_key\":30000002}\n"),
            (
                "mapStars",
                "{\"_key\":11,\"typeID\":10,\"solarSystemID\": 30000001,\"radius\":10.0}\n\
                 {\"_key\":22,\"solarSystemID\": 30000002,\"radius\":20.0}\n",
            ),
        ];
        for (table, json) in tables {
            std::fs::write(directory.join(format!("{table}.jsonl")), json).unwrap();
        }
        let sde = Sde::open(directory.as_path());
        let world = World::load(sde.clone());
        for (table, _) in tables {
            std::fs::remove_file(directory.join(format!("{table}.jsonl"))).unwrap();
        }
        std::fs::remove_dir(&directory).unwrap();

        (world.unwrap(), sde)
    }

    #[cfg(target_pointer_width = "64")]
    #[test]
    fn static_body_layout_does_not_retain_large_inline_detail_payloads() {
        // A static body previously occupied 264 bytes even when it had no structure or gate metadata.
        assert!(std::mem::size_of::<Body>() <= 184);
    }

    #[test]
    fn celestial_capacity_hints_are_bounded_and_do_not_change_contents() {
        let mut bodies = vec![9, 7];
        let old_capacity = bodies.capacity();
        reserve_celestial_children(&mut bodies, usize::MAX);
        assert_eq!(bodies.capacity(), old_capacity);
        reserve_celestial_children(&mut bodies, 12);
        assert!(bodies.capacity() >= 15);
        assert_eq!(bodies, [9, 7]);
    }

    #[test]
    fn static_system_bodies_keep_wire_order_without_retaining_growth_slack() {
        let directory = std::env::temp_dir().join(format!("eve-world-body-storage-{}", std::process::id()));
        std::fs::create_dir_all(&directory).unwrap();
        let populated = 30_000_001;
        let empty = 30_000_002;
        let tables = [
            ("npcStations", vec![90, 80]),
            ("mapPlanets", vec![41, 30]),
            ("mapMoons", vec![50, 42, 34]),
            ("mapAsteroidBelts", vec![40]),
            ("mapStars", vec![12]),
            ("mapStargates", vec![81, 61]),
        ];
        for (table, ids) in &tables {
            let rows: String = ids
                .iter()
                .map(|id| {
                    let mut row = serde_json::json!({"_key": id, "solarSystemID": populated});
                    if *table == "mapPlanets" {
                        // Deliberately incomplete/inaccurate hints: actual body tables still determine every row.
                        row["moonIDs"] = if *id == 41 {
                            serde_json::json!([100, 101, 102, 103, 104])
                        } else {
                            serde_json::json!("not a list")
                        };
                    }
                    format!("{row}\n")
                })
                .collect();
            std::fs::write(directory.join(format!("{table}.jsonl")), rows).unwrap();
        }
        let index = WorldIndex {
            types: HashMap::new(),
            category_of_group: HashMap::new(),
            systems: [populated, empty]
                .into_iter()
                .map(|id| {
                    (
                        id,
                        SystemInfo {
                            name: format!("Synthetic {id}"),
                            position: Vec3::ZERO,
                            constellation_id: 1,
                            region_id: 2,
                            faction_id: None,
                            security: 0.0,
                        },
                    )
                })
                .collect(),
            corporations: HashMap::new(),
            operations: HashMap::new(),
        };
        let systems = index.load_systems(&Sde::open(directory.as_path()));
        for (table, _) in tables {
            std::fs::remove_file(directory.join(format!("{table}.jsonl"))).unwrap();
        }
        std::fs::remove_dir(directory).unwrap();
        let systems = systems.unwrap();
        let bodies = &systems[&populated].bodies;
        // Station IDs first, then all celestial IDs, then gate IDs, even across table boundaries.
        assert_eq!(
            bodies.iter().map(|body| body.id).collect::<Vec<_>>(),
            [80, 90, 12, 30, 34, 40, 41, 42, 50, 61, 81]
        );
        assert_eq!(bodies.len(), bodies.capacity());
        assert!(bodies.iter().all(|body| body.name.len() == body.name.capacity()));
        let name = &systems[&populated].name;
        let expected_names = [
            names::station(name, 0, None, "", None),
            names::station(name, 0, None, "", None),
            names::star(name),
            names::planet(name, 0),
            names::moon(name, 0, 0),
            names::belt(name, 0, 0),
            names::planet(name, 0),
            names::moon(name, 0, 0),
            names::moon(name, 0, 0),
            names::stargate(""),
            names::stargate(""),
        ];
        assert_eq!(
            bodies.iter().map(|body| &body.name).collect::<Vec<_>>(),
            expected_names.iter().collect::<Vec<_>>()
        );
        assert!(systems[&empty].bodies.is_empty());
        assert_eq!(systems[&empty].bodies.capacity(), 0);
    }

    #[test]
    fn systems_can_be_opened_after_the_static_body_files_are_removed() {
        let (world, _) = load_fixture("index", "", "", "");
        for (system_id, star_id, radius) in [(30_000_001, 11, 10.0), (30_000_002, 22, 20.0)] {
            assert_eq!(world.shared_system(system_id).unwrap().bodies.capacity(), 1);
            let system = world.system(system_id).unwrap();
            assert_eq!(system.bodies.len(), 1);
            let star = &system.bodies[0];
            assert_eq!((star.id, star.kind, star.radius), (star_id, BodyKind::Star, radius));
        }
    }

    #[test]
    fn world_and_wreck_catalog_share_one_type_scan() {
        let (world, sde) = load_fixture(
            "types",
            r#"{"_key":90,"groupID":2,"name":{"en":"Sample Wreck"}}
{"_key":20,"groupID":2,"name":{"en":"Sample Wreck"},"graphicID":3}
{"_key":10,"groupID":1,"name":{"en":"Sample"},"graphicID":4}
{"_key":15,"groupID":2,"name":{"en":"Sample Wreck"}}
{"_key":15,"groupID":2}
{"_key":20,"groupID":2,"name":{"en":" Sample Wreck "},"graphicID":5}"#,
            r#"{"_key":1,"categoryID":7}
{"_key":2,"name":{"en":"Wreck"}}"#,
            "",
        );
        assert_eq!((sde.read_count("types"), sde.read_count("groups")), (1, 1));
        let system = world.system(30_000_001).unwrap();
        let body = system.body(11).unwrap();
        assert_eq!((body.type_id, body.group_id, body.category_id, body.graphic_id), (10, 1, 7, Some(4)));
        assert_eq!(world.field_capital_size_by_type.get(&15), Some(&false));
        let wreck = world.wreck_catalog().resolve_ship_wreck_type(10).unwrap();
        assert_eq!((wreck.type_id, wreck.name.as_str(), wreck.graphic_id), (20, "Sample Wreck", Some(5)));
    }

    #[test]
    fn simulation_profiles_read_drone_skills_and_turret_attributes() {
        let (world, _) = load_fixture(
            "simulation_profiles",
            r#"{"_key":10,"groupID":101}
{"_key":11,"groupID":101}
{"_key":12,"groupID":1}"#,
            r#"{"_key":101,"categoryID":18}"#,
            r#"{"_key":10,"dogmaAttributes":[{"attributeID":182,"value":43702}]}
{"_key":11,"dogmaAttributes":[{"attributeID":182,"value":3438}]}
{"_key":12,"dogmaAttributes":[{"attributeID":2700,"value":110000},{"attributeID":620,"value":123},{"attributeID":51,"value":4321}]}"#,
        );
        assert_eq!(world.profiles.ice_drone.get(&10), Some(&true));
        assert_eq!(world.profiles.ice_drone.get(&11), Some(&false));
        assert_eq!(world.profiles.turrets.get(&12), Some(&(4321.0, 123.0)));
        assert_eq!(world.profiles.fof_ranges.get(&12), Some(&110000.0));
    }

    #[test]
    fn field_capital_size_is_independent_of_json_spacing() {
        let (world, _) = load_fixture(
            "capital",
            r#"{"_key":10,"groupID":1}
{"_key":11,"groupID":1}
{"_key":12,"groupID":1}"#,
            r#"{"_key":1,"categoryID":6}"#,
            r#"{"_key":10,"dogmaAttributes":[{"attributeID": 1785,"value": 1}]}
{"_key":11,"dogmaAttributes":[{"attributeID":1785,"value":1}]}
{"_key":12,"dogmaAttributes":[{"attributeID":17850,"value":1},{"attributeID":1785,"value":0}]}"#,
        );
        let sizes = world.field_capital_size_by_type();
        assert_eq!(
            (sizes.get(&10), sizes.get(&11), sizes.get(&12)),
            (Some(&true), Some(&true), Some(&false))
        );
    }

    fn world_with(systems: &[(i64, &str)]) -> World {
        World {
            field_capital_size_by_type: Arc::new(CapitalSizes::default()),
            profiles: Default::default(),
            systems: systems
                .iter()
                .map(|(id, name)| {
                    (
                        *id,
                        Arc::new(SolarSystem {
                            id: *id as i32,
                            name: name.to_string(),
                            constellation_id: 0,
                            region_id: 0,
                            faction_id: None,
                            security: 0.0,
                            bodies: Vec::new(),
                        }),
                    )
                })
                .collect(),
            wrecks: Arc::new(crate::wreck_types::WreckCatalog::default()),
        }
    }

    #[test]
    fn system_name_is_the_name_of_a_known_system_and_none_for_an_unknown_one() {
        let world = world_with(&[(30_000_142, "Jita")]);
        assert_eq!(world.system_name(30_000_142), Some("Jita"));
        assert_eq!(world.system_name(30_000_143), None);
        assert_eq!(world.system_name(0), None);
    }
}
