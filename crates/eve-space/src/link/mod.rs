//!
//! `u32 length + bytes`, like the front's link (ADR 0002). [`Message::encode`] writes a whole frame and
//! [`Message::decode`] reads a frame's payload (the kind and the body), so the same functions serve any framing layer.
//! `oracle/fixtures/simlink/messages.json` pins the layout for both sides.
#[cfg(test)]
#[cfg(test)]
mod battery_tests;
mod decode;
mod decode_action;
mod decode_message;
mod encode;
#[cfg(test)]
mod field_partition_tests;
#[cfg(test)]
mod force_field_tests;
#[cfg(test)]
mod moon_mining_tests;
mod payload;
mod reader;
#[cfg(test)]
mod sentry_tests;
#[cfg(test)]
mod structure_tests;
mod tournament_cutoff;
pub(crate) mod tournament_metrics;
use self::decode::*;
use self::decode_action::*;
use self::encode::*;
pub use tournament_cutoff::CutoffIdentity;
pub use tournament_metrics::{
    MetricsCompanion, MetricsFitted, MetricsIdentity, MetricsPilot, MetricsRunning, MetricsSample,
};

use crate::death::Credit;

use crate::deployable::{BombKind, Spec};

use crate::health::{Condition, Damage, Layer, Resonances, StructureLimits, Vitals};

use crate::missiles::Missile;

use crate::drones::DroneEffect;

use crate::modules::{Action, Applies, Change, Effect, MiningFamily, Numbers, Reach, Remote, Rules};

use crate::scene::{HeatModuleProfile, HeatProfile, HeatRack};

use crate::strike::{Strike, StrikeShape};

use crate::ship::{ModuleSpec, NpcCombat, NpcIdentity, NpcSelfRepair, NpcWeapon, ShipSpec, ShipStance};

use crate::weapons::{Aoe, Arc, Charge, CrystalWear, Spool, Turret};

use crate::world::StructureStatus;
pub use crate::wreck::ContainerAnchor;
use crate::wreck::WreckKind;

pub const PROTOCOL_VERSION: u16 = 139;

/// Simulation state needed by the client for specific activation errors.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ActivationRefusal {
    Reactivating { elapsed_ms: i64, remaining_ms: i64 },
    CloakBlocked { module_type: i32 },
}

impl ActivationRefusal {
    pub(crate) fn reason(self) -> &'static str {
        match self {
            Self::Reactivating { .. } => "MODULE_REACTIVATING",
            Self::CloakBlocked { .. } => "CLOAK_MODULE_ACTIVE",
        }
    }
}
pub const COMMAND_APPROACH_BOOKMARK: u8 = 36;
pub const COMMAND_DEPART_NPC_IF_NOT_TACKLED: u8 = 38;
pub const COMMAND_REUSE_CONCORD: u8 = 40;
pub const COMMAND_CONFIRM_TETHER: u8 = 41;

/// A battlefield's capture point the host puts in space (protocol 77): a ball the pilots of its system see. Its factions (the attacker and the
/// occupier, 0 for none) and its next point time (a FILETIME, 0 for none) are the dynamic slim fields the client reads from it.
#[derive(Debug, Clone, PartialEq)]
pub struct CapturePointPlacement {
    pub deployable_id: i64,
    pub solar_system_id: i32,
    pub name: String,
    pub type_id: i32,
    pub group_id: i32,
    pub position: [f64; 3],
    pub radius: f64,
    pub attacker_faction: i32,
    pub occupier_faction: i32,
    pub next_point_time: i64,
}

/// A battlefield's scoreboard the host puts in space (protocol 78): a ball the pilots of its system see; its score is a dynamic slim field the host sets.
#[derive(Debug, Clone, PartialEq)]
pub struct ScoreboardPlacement {
    pub deployable_id: i64,
    pub solar_system_id: i32,
    pub name: String,
    pub type_id: i32,
    pub group_id: i32,
    pub position: [f64; 3],
    pub radius: f64,
}

/// The longest name of a dynamic slim-item field, in bytes (`SetSlimField`).
pub const SLIM_FIELD_NAME_MAX: usize = 64;
/// The longest text of a dynamic slim-item field value, in bytes.
pub const SLIM_FIELD_TEXT_MAX: usize = 256;
/// The most items of a tuple value of a dynamic slim-item field.
pub const SLIM_FIELD_TUPLE_MAX: usize = 16;
/// How deep a tuple value of a dynamic slim-item field may nest.
pub const SLIM_FIELD_DEPTH_MAX: usize = 4;

/// The value of a dynamic slim-item field: the Python values a slim item carries (`None`, an int, a real, a bool, a text, a tuple).
#[derive(Debug, Clone, PartialEq)]
pub enum SlimValue {
    None,
    Int(i64),
    Real(f64),
    Bool(bool),
    Text(String),
    Tuple(Vec<SlimValue>),
    Dict(Vec<(String, SlimValue)>),
}

pub const MAX_STRUCTURE_DAMAGE_CANDIDATES: usize = 4096;
pub const MAX_ABYSSAL_MODIFIERS: usize = 256;
pub const MAX_ABYSSAL_FIELDS: usize = 64;
pub const MAX_ABYSSAL_BOUNDARY_POINTS: usize = 64;
const STRUCTURE_FIELD_PARTITION_EXTENSION_VERSION: u8 = 1;

fn structure_field_partition_is_valid(allowed: &[i64], moved: &[i64], held: &[i64]) -> bool {
    if allowed.len() != moved.len() + held.len() {
        return false;
    }
    let allowed_set: std::collections::HashSet<i64> = allowed.iter().copied().collect();
    let mut partition = std::collections::HashSet::with_capacity(allowed.len());
    allowed_set.len() == allowed.len()
        && moved.iter().chain(held).all(|id| *id > 0 && allowed_set.contains(id) && partition.insert(*id))
        && partition.len() == allowed.len()
}
/// The message kinds.
pub mod kind;

/// What the host changes in the rounds of a gun, in the order the simulation hears it (the host asks for it when a pilot loads or unloads a gun in space).
#[derive(Debug, Clone, Copy, PartialEq)]
pub enum ChargeOp {
    /// Rounds go into the gun: up to `capacity` of them in all, and no more than `available` more (what the hold has of the kind).
    Add { capacity: i64, available: i64, crystal_wear: Option<CrystalWear> },
    /// Rounds come out of the gun: `quantity` of them, all of them when it is 0.
    Remove { quantity: i64 },
}

/// The command that asks how far a wreck, can or asteroid is (`args`: its item id); answered with `Measured`.
pub const COMMAND_MEASURE: u8 = 20;
/// The Host asks the simulation to send a bound ballpark and waits for its scene notifications.
pub const COMMAND_BIND_BALLPARK: u8 = 24;
/// The host attaches or releases a controlled-structure observer.
pub const COMMAND_STRUCTURE_CONTROL: u8 = 33;

/// How a ship comes into space.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum How {
    /// It undocks from a station.
    Undock,
    /// It is already in space (a login in space, a jump arrival).
    InSpace,
    /// It is put in space at the anchor of its system, the place a game master's relocation brings a pilot to (`Scene::enter_at_anchor`).
    Anchor,
}

/// An NPC the host asks a scene to spawn: the ship, where it comes into space and how it is moving, what it does (`behavior`: a scripted tree, or
/// none) and what it is (its reactions, its weapons, what it leaves).
#[derive(Debug, Clone, PartialEq)]
pub struct Spawn {
    pub request_id: u64,
    /// The UUID of the Abyssal run; required for NPC spawns in a private room.
    pub abyssal_content_id: Option<String>,
    pub scene: SceneKey,
    pub ship: ShipSpec,
    /// The ship the place is measured from (0: the place is where it is): the NPC comes into space at that ship's position plus `position`.
    pub anchor_ship_id: i64,
    pub position: [f64; 3],
    pub velocity: [f64; 3],
    pub direction: [f64; 3],
    pub behavior: String,
    pub identity: NpcIdentity,
}

/// A drone the host launches from the drone bay of the ship of `session_id`: the drone's ship, the weapon it fights with and how it flies (answered with `SpawnReply`).
#[derive(Debug, Clone, PartialEq)]
pub struct LaunchDrone {
    pub request_id: u64,
    pub session_id: u64,
    pub ship: ShipSpec,
    pub weapon: Option<NpcWeapon>,
    pub graphic_id: i32,
    pub orbit_distance: f64,
    /// How far off its target the drone can shoot, metres (the type's `entityAttackRange`, at least the weapon's optimal range): inside it the drone fights.
    pub attack_range: f64,
    pub cruise_fraction: f64,
    pub mining_amount_m3: f64,
    pub work_cycle_ms: f64,
    pub mining_waste_multiplier: f64,
    pub mining_waste_probability: f64,
    pub salvage_access_bonus: f64,
    /// The non-damage effect the drone runs at its target each cycle (a stasis webifier, a remote repairer, an ECM jammer), when its type has one.
    pub effect: Option<DroneEffect>,
}

/// A wreck the host made, to be put in space: the item it is (the host's own id), what it is, where, and who may take what is in it.
#[derive(Debug, Clone, PartialEq)]
pub struct WreckPlacement {
    pub scene: SceneKey,
    pub wreck_id: i64,
    /// `WRECK_GROUP` for a ship's wreck, `CORPSE_GROUP` for the corpse of a pilot whose capsule was destroyed.
    pub group_id: i32,
    pub kind: WreckKind,
    pub position: [f64; 3],
    pub direction: [f64; 3],
    pub radius: f64,
    /// The ship that was destroyed.
    pub launcher_id: i64,
    pub credit: Credit,
    /// Nothing in it to take.
    pub is_empty: bool,
    /// The loot owner's fleet at placement, or zero for no fleet rights.
    pub loot_fleet_id: i64,
    pub anchor: ContainerAnchor,
    pub persistent: bool,
}

/// A deployable the host keeps a record of (a cynosural field, protocol 44): where it lies, whose it is and how long it lives from now. The simulation
/// says so when it is lit, and the host sends the same message back to put it in space again after a restart (with what is left of its life).
#[derive(Debug, Clone, PartialEq)]
pub struct DeployedPlacement {
    pub solar_system_id: i32,
    pub deployable_id: i64,
    pub name: String,
    pub type_id: i32,
    pub group_id: i32,
    pub position: [f64; 3],
    pub radius: f64,
    pub owner_id: i64,
    pub corporation_id: i32,
    pub alliance_id: i32,
    pub ship_id: i64,
    pub lifetime_ms: f64,
}

/// A mobile warp disruptor the host keeps a record of (protocol 48): its id, type and group, where it lies, the radius of its ball, the range of its warp
/// disruption in metres, whether it is anchored (`active`), and whose it is.
#[derive(Debug, Clone, PartialEq)]
pub struct DisruptorPlacement {
    pub deployable_id: i64,
    pub solar_system_id: i32,
    pub name: String,
    pub type_id: i32,
    pub group_id: i32,
    pub position: [f64; 3],
    pub radius: f64,
    pub range: f64,
    pub active: bool,
    pub owner_id: i64,
    pub corporation_id: i32,
    pub alliance_id: i32,
    pub ship_id: i64,
}

/// A POS battery as the Host places it (protocol 102). `holder_session` is the pilot whose control grant the Host checked (0 for none); the
/// battery's locks are told to that pilot only. `position` and `radius` are the battery's ball in the scene, `scan_resolution`,
/// `max_target_range` and `max_locked_targets` are the numbers its lock depends on (the target's own signature is what the scan time depends on).
#[derive(Debug, Clone, PartialEq)]
pub struct BatteryPlacement {
    pub battery_id: i64,
    pub solar_system_id: i32,
    pub type_id: i32,
    pub group_id: i32,
    pub display_name: String,
    pub holder_session: u64,
    pub position: [f64; 3],
    pub radius: f64,
    pub scan_resolution: f64,
    pub max_target_range: f64,
    pub max_locked_targets: i32,
    pub online: bool,
}

/// A POS control tower's force field as the Host places it (protocol 104): the ball of an online tower. `field_id` is the field's id in the scene and
/// `tower_id` the tower it belongs to (its harmonic, EVE.js `getForceFieldAccess`). `position` and `radius` are the ball's; the radius is the SDE shield radius.
#[derive(Debug, Clone, PartialEq)]
pub struct ForceFieldPlacement {
    pub field_id: i64,
    pub tower_id: i64,
    pub solar_system_id: i32,
    pub type_id: i32,
    pub group_id: i32,
    pub display_name: String,
    pub position: [f64; 3],
    pub radius: f64,
}

/// A CONCORD Rogue Analysis Beacon the host keeps a record of (protocol 61): its id, type and group, its name and ball, where it lies, whose it is, and its state.
#[derive(Debug, Clone, PartialEq)]
pub struct AnalysisBeaconPlacement {
    pub deployable_id: i64,
    pub solar_system_id: i32,
    pub name: String,
    pub type_id: i32,
    pub group_id: i32,
    pub position: [f64; 3],
    pub radius: f64,
    pub owner_id: i64,
    pub corporation_id: i32,
    pub alliance_id: i32,
    pub ship_id: i64,
    pub state: AnalysisBeaconState,
}

/// What the client reads of a CRAB (its slim item, EVE.js `buildSlimItem`), as the host says it: whether it is active and, when it is not, when it becomes active
/// (FILETIME ticks, 0 for none); the activation wait in seconds; when it was put in space (FILETIME); the link state (1 idle, 2 running, 3 completed, 4 disabled);
/// when the link completes (FILETIME, 0 for none); and the linked ship (0 for none).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct AnalysisBeaconState {
    pub active: bool,
    pub activate_at: i64,
    pub deployed_at: i64,
    pub activation_seconds: i32,
    pub link_state: i32,
    pub link_complete_at: i64,
    pub linked_ship_id: i64,
}

/// Something a probe scan can find, as the scene knows it (command 27, protocol 52): the ship, drone, fighter squadron or deployable's item id, its kind (1 ship,
/// 2 drone, 3 fighter, 4 deployable), its type and where it is.
#[derive(Debug, Clone, PartialEq)]
pub struct ScanTarget {
    pub id: i64,
    pub kind: u8,
    pub type_id: i32,
    pub position: [f64; 3],
}

/// A scanner probe the host launched and keeps the record of: its id, its type and group, where it is and the radius of its ball. The simulation puts it
/// in space as a ball (`AddBalls2`) for those who see the place; it is never ended by the simulation (the host recalls it or its time is up).
/// Something a directional scan can see (command 28, protocol 54): its item id, its kind (see `scene::directional`), its type, where it is, its radius, and whether it is
/// cloaked or in warp (the host decides what the scan shows from these).
#[derive(Debug, Clone, PartialEq)]
pub struct DirectionalTarget {
    pub id: i64,
    pub kind: u8,
    pub type_id: i32,
    pub position: [f64; 3],
    pub radius: f64,
    pub cloaked: bool,
    pub warping: bool,
}

#[derive(Debug, Clone, PartialEq)]
pub struct StructurePlacement {
    pub structure_id: i64,
    pub solar_system_id: i32,
    pub name: String,
    pub type_id: i32,
    pub group_id: i32,
    pub position: [f64; 3],
    pub radius: f64,
    pub owner_id: i64,
    pub corporation_id: i32,
    pub alliance_id: i32,
    /// The structure's health as the host has it: its layers, the shield's recharge, the limits a layer takes in a second and the repair pauses.
    pub vitals: crate::health::Vitals,
    pub shield_recharge_ms: f64,
    pub limits: crate::health::StructureLimits,
    pub status: crate::world::StructureStatus,
    /// The planet whose customs office this is (protocol 67); 0 for an Upwell structure. An office is an orbital of its planet: its slim item has
    /// the planet and the level the client's office window reads.
    pub planet_id: i64,
    /// Fitted hardpoint/service modules, as `(itemID, typeID, flagID)` in the client slim.
    pub modules: Vec<StructureModule>,
    /// The refinery moon its Standup Moon Drill aims at; zero means no profile is set.
    pub closest_moon_id: i64,
    pub jump_bridge_destination: i32,
    pub yaw: f64,
    pub condition: Option<crate::health::Condition>,
    pub checkpoint: Option<StructureCheckpoint>,
}

/// The most recent damage sample and the allowance already spent in its FILETIME second.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct StructureCheckpoint {
    pub state: i32,
    pub at: i64,
    pub condition: crate::health::Condition,
    pub taken: [f64; 3],
}

/// A player hit that begins an attack on the structure's active layer.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct StructureAttack {
    pub aggressor_id: i64,
    pub state: i32,
    pub shield: f64,
    pub armor: f64,
    pub hull: f64,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct StructureModule {
    pub item_id: i64,
    pub type_id: i32,
    pub flag_id: i32,
}

/// A moon chunk ball and the phase of the refinery drill effect that targets it (protocol 94).
#[derive(Debug, Clone, PartialEq)]
pub struct MoonChunkPlacement {
    pub chunk_id: i64,
    pub solar_system_id: i32,
    pub name: String,
    pub type_id: i32,
    pub group_id: i32,
    pub category_id: i32,
    pub owner_id: i64,
    pub graphic_id: i32,
    pub position: [f64; 3],
    pub direction: [f64; 3],
    pub radius: f64,
    pub source_structure_id: i64,
    pub module_id: i64,
    pub module_type_id: i32,
    pub moon_id: i64,
    pub phase: String,
    pub phase_started_filetime: i64,
}

/// A wormhole end the host puts in space (protocol 63): its body in `solar_system_id`, its client-visible slim state and the far end it leads to (the other
/// system, the far end's body ID, that system's class, the far end's position and radius, and the largest ship the wormhole takes).
#[derive(Debug, Clone, PartialEq)]
pub struct WormholePlacement {
    pub wormhole_id: i64,
    pub solar_system_id: i32,
    pub name: String,
    pub type_id: i32,
    pub group_id: i32,
    pub position: [f64; 3],
    pub radius: f64,
    pub destination_system_id: i32,
    pub destination_end: i64,
    pub destination_class: i32,
    pub nebula_type_id: i32,
    pub wormhole_age: i32,
    pub wormhole_size: f64,
    pub max_ship_jump_mass_category: i32,
    pub destination_position: [f64; 3],
    pub destination_radius: f64,
    pub max_jump_mass: f64,
}

#[derive(Debug, Clone, PartialEq)]
pub struct ProbePlacement {
    pub probe_id: i64,
    pub solar_system_id: i32,
    pub name: String,
    pub type_id: i32,
    pub group_id: i32,
    pub position: [f64; 3],
    pub radius: f64,
    pub owner_id: i64,
    pub corporation_id: i32,
    pub alliance_id: i32,
    pub ship_id: i64,
    pub flight: Option<ProbeFlight>,
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct ProbeFlight {
    pub velocity: [f64; 3],
    pub destination: [f64; 3],
}

#[derive(Debug, Clone, PartialEq)]
pub struct AsteroidPlacement {
    pub solar_system_id: i32,
    pub asteroid_id: i64,
    pub type_id: i32,
    pub group_id: i32,
    pub category_id: i32,
    pub name: String,
    pub graphic_id: Option<i32>,
    pub position: [f64; 3],
    pub direction: [f64; 3],
    pub radius: f64,
    pub units_remaining: i64,
}

/// A can the host made (an item of its own) for a pilot who jettisons cargo: the scene puts it `distance` metres ahead of the pilot's ship.
#[derive(Debug, Clone, PartialEq)]
pub struct ContainerPlacement {
    pub session_id: u64,
    pub container_id: i64,
    pub kind: WreckKind,
    pub radius: f64,
    /// The ship that jettisoned it.
    pub launcher_id: i64,
    pub credit: Credit,
    pub distance: f64,
    pub expected_scene: Option<SceneKey>,
}

/// A ship enters a solar system.
#[derive(Debug, Clone, PartialEq)]
pub struct Enter {
    pub session_id: u64,
    pub scene: SceneKey,
    pub how: How,
    /// The station undocked from (0 when the ship was already in space).
    pub station_id: i64,
    pub ship: ShipSpec,
    pub position: Option<[f64; 3]>,
    pub direction: Option<[f64; 3]>,
}

/// The simulation's scene identity. Ordinary systems use `(location_id, 0, 0)`; private content rooms add a run ID and room ordinal.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub struct SceneKey {
    pub location_id: i32,
    pub instance_id: i64,
    pub room_index: i32,
}

impl SceneKey {
    pub const fn solar_system(location_id: i32) -> Self {
        Self { location_id, instance_id: 0, room_index: 0 }
    }

    pub const fn is_valid(self) -> bool {
        self.location_id > 0
            && self.instance_id >= 0
            && if self.instance_id == 0 {
                self.room_index == 0
            } else {
                self.room_index >= 1 && self.room_index <= 3
            }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum AbyssalModifierOperation {
    Add,
    Multiply,
}

#[derive(Debug, Clone, PartialEq)]
pub struct AbyssalAttributeModifier {
    pub attribute_id: i32,
    pub operation: AbyssalModifierOperation,
    pub value: f64,
}

#[derive(Debug, Clone, PartialEq)]
pub struct AbyssalEnvironmentField {
    pub center: [f64; 3],
    pub radius_meters: f64,
    pub modifiers: Vec<AbyssalAttributeModifier>,
}

#[derive(Debug, Clone, PartialEq)]
pub struct AbyssalEnvironmentProfile {
    pub global_modifiers: Vec<AbyssalAttributeModifier>,
    pub fields: Vec<AbyssalEnvironmentField>,
}

#[derive(Debug, Clone, PartialEq)]
pub struct AbyssalBoundaryDamagePoint {
    pub distance_outside_meters: f64,
    pub applied_damage_per_second: f64,
}

#[derive(Debug, Clone, PartialEq)]
pub struct AbyssalBoundaryProfile {
    pub center: [f64; 3],
    pub radius_meters: f64,
    pub tick_interval_ms: i64,
    pub damage_curve: Vec<AbyssalBoundaryDamagePoint>,
    pub terminal_exposure_ms: i64,
}

#[derive(Debug, Clone, PartialEq)]
pub struct AbyssalSceneSpec {
    pub scene: SceneKey,
    pub environment: AbyssalEnvironmentProfile,
    pub boundary: AbyssalBoundaryProfile,
    pub expiry_filetime: i64,
}

#[derive(Debug, Clone, PartialEq)]
pub struct AbyssalPointDefense {
    pub tick_interval_ms: i64,
    pub damage: [f64; 4],
    pub type_list_id: i32,
    /// included categories/groups/types, then excluded categories/groups/types.
    pub targets: [Vec<i32>; 6],
    pub effect_name: String,
}

impl AbyssalPointDefense {
    pub(crate) fn names(&self, type_id: i32, group_id: i32, category_id: i32) -> bool {
        let ids = [category_id, group_id, type_id];
        (0..3).any(|i| self.targets[i].contains(&ids[i]))
            && !(0..3).any(|i| self.targets[i + 3].contains(&ids[i]))
    }
}

#[derive(Debug, Clone, PartialEq)]
pub struct AbyssalEnvironmentObject {
    pub content_id: String,
    pub body: AbyssalSceneObject,
    pub effect_radius_meters: f64,
    pub point_defense: Option<AbyssalPointDefense>,
}

pub(crate) fn valid_abyssal_environment_object(object: &AbyssalEnvironmentObject) -> bool {
    let body = &object.body;
    if !valid_abyssal_content_id(&object.content_id)
        || !body.scene.is_valid()
        || body.scene.instance_id <= 0
        || body.item_id <= 0
        || body.type_id <= 0
        || body.group_id <= 0
        || body.category_id <= 0
        || body.owner_id <= 0
        || !body.radius.is_finite()
        || body.radius < 0.0
        || body.graphic_id < 0
        || body.name.trim().is_empty()
        || body.position.iter().chain(&body.direction).any(|v| !v.is_finite())
        || body.direction.iter().all(|v| *v == 0.0)
        || !object.effect_radius_meters.is_finite()
        || object.effect_radius_meters < 0.0
    {
        return false;
    }
    object.point_defense.as_ref().is_none_or(|pulse| {
        pulse.tick_interval_ms > 0
            && object.effect_radius_meters > 0.0
            && pulse.type_list_id > 0
            && !pulse.effect_name.trim().is_empty()
            && pulse.damage.iter().all(|v| v.is_finite() && *v >= 0.0)
            && pulse.targets.iter().all(|ids| {
                ids.len() <= 4096
                    && ids.iter().all(|id| *id > 0)
                    && ids.iter().collect::<std::collections::HashSet<_>>().len() == ids.len()
            })
    })
}

/// A static damageable cache using the shared unpiloted health/targeting authority, with no NPC runtime.
#[derive(Debug, Clone, PartialEq)]
pub struct AbyssalRewardCachePlacement {
    pub content_id: String,
    pub scene: SceneKey,
    pub ship: ShipSpec,
    pub position: [f64; 3],
    pub direction: [f64; 3],
}

pub(crate) fn valid_public_move_id(value: &str) -> bool {
    value.len() == 36
        && value
            .bytes()
            .enumerate()
            .all(|(i, b)| if matches!(i, 8 | 13 | 18 | 23) { b == b'-' } else { b.is_ascii_hexdigit() })
}

pub(crate) fn valid_abyssal_content_id(value: &str) -> bool {
    let bytes = value.as_bytes();
    bytes.len() == 36
        && bytes.iter().enumerate().all(|(index, byte)| {
            if matches!(index, 8 | 13 | 18 | 23) {
                *byte == b'-'
            } else {
                byte.is_ascii_digit() || (b'a'..=b'f').contains(byte)
            }
        })
}

pub(crate) fn valid_abyssal_reward_cache(cache: &AbyssalRewardCachePlacement) -> bool {
    valid_abyssal_content_id(&cache.content_id)
        && cache.scene.is_valid()
        && cache.scene.instance_id > 0
        && cache.ship.ship_id > 0
        && cache.ship.character_id == 0
        && cache.ship.owner_id > 0
        && matches!(cache.ship.type_id, 47_951 | 49_689 | 49_661 | 49_662)
        && cache.ship.group_id == 2_009
        && cache.ship.category_id == 11
        && cache.ship.vitals.structure_hp > 0.0
        && cache.ship.max_velocity == 0.0
        && cache.ship.modules.is_empty()
        && cache.position.iter().chain(&cache.direction).all(|value| value.is_finite())
        && cache.direction.iter().any(|value| *value != 0.0)
}

pub(crate) fn valid_abyssal_loot(content_id: &str, loot: &WreckPlacement) -> bool {
    valid_abyssal_content_id(content_id)
        && loot.scene.is_valid()
        && loot.scene.instance_id > 0
        && loot.wreck_id > 0
        && loot.group_id > 0
        && loot.credit.character_id > 0
        && loot.radius.is_finite()
        && loot.radius > 0.0
        && loot.position.iter().chain(&loot.direction).all(|value| value.is_finite())
        && loot.direction.iter().any(|value| *value != 0.0)
}

/// SDE-backed static conduit metadata and its stable, room-local scene placement.
#[derive(Debug, Clone, PartialEq)]
pub struct AbyssalSceneObject {
    pub scene: SceneKey,
    pub item_id: i64,
    pub type_id: i32,
    pub group_id: i32,
    pub category_id: i32,
    pub owner_id: i64,
    pub radius: f64,
    pub graphic_id: i32,
    pub name: String,
    pub position: [f64; 3],
    pub direction: [f64; 3],
    pub is_open: bool,
}

#[derive(Debug, Clone, PartialEq)]
pub struct AirObject {
    pub body: AbyssalSceneObject,
    pub object_id: i32,
    pub rotation: [f64; 3],
    pub visible: bool,
    pub targetable: bool,
}

impl AirObject {
    pub(crate) fn valid(&self) -> bool {
        let b = &self.body;
        self.object_id > 0
            && b.scene.is_valid()
            && b.scene.instance_id > 0
            && b.item_id > 0
            && b.type_id > 0
            && b.group_id > 0
            && b.category_id > 0
            && b.owner_id > 0
            && b.radius.is_finite()
            && b.radius >= 0.0
            && (b.radius as f32).is_finite()
            && !b.name.is_empty()
            && b.name.len() <= u16::MAX as usize
            && b.position.iter().chain(&b.direction).chain(&self.rotation).all(|v| v.is_finite())
    }
}

pub(crate) fn valid_abyssal_scene_object(object: &AbyssalSceneObject) -> bool {
    let valid_vector = |vector: &[f64; 3]| vector.iter().all(|value| value.is_finite());
    let void_space = (34_000_000..35_000_000).contains(&object.scene.location_id);
    let expected_graphic = match object.type_id {
        80_944 if void_space && object.graphic_id > 0 => object.graphic_id,
        47_685 => 22_130,
        47_686 => 22_131,
        _ => return false,
    };
    object.scene.is_valid()
        && object.scene.instance_id > 0
        && object.item_id > 0
        && object.group_id == 366
        && object.category_id == 2
        && object.owner_id > 0
        && (object.type_id == 80_944) == void_space
        && object.radius.is_finite()
        && if void_space { object.radius > 0.0 } else { object.radius == 5_000.0 }
        && object.graphic_id == expected_graphic
        && !object.name.trim().is_empty()
        && object.name.len() <= u16::MAX as usize
        && valid_vector(&object.position)
        && valid_vector(&object.direction)
        && object.direction.iter().any(|value| *value != 0.0)
}

/// A real, Host-persisted Abyssal trace item; the sim materializes it in the public solar-system scene.
#[derive(Debug, Clone, PartialEq)]
pub struct AbyssalDeploymentObject {
    pub item_id: i64,
    pub type_id: i32,
    pub center_distance_meters: f64,
}

#[derive(Debug, Clone, PartialEq)]
pub struct AbyssalDeploymentSnapshot {
    pub warping: bool,
    pub cloaked: bool,
    pub cyno_active: bool,
    pub undock_invulnerable: bool,
    pub warp_scrambled: bool,
    pub nearby_objects: Vec<AbyssalDeploymentObject>,
}

/// The authoritative FOLLOW course of a resident ship, when it is following a target.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct AbyssalFollowApproach {
    pub target_id: i64,
    pub follow_range_meters: f64,
    pub max_velocity_meters_per_second: f64,
}

#[derive(Debug, Clone, PartialEq)]
pub struct AbyssalTrace {
    pub solar_system_id: i32,
    pub item_id: i64,
    pub type_id: i32,
    pub group_id: i32,
    pub category_id: i32,
    pub owner_id: i64,
    pub radius: f64,
    pub position: [f64; 3],
    pub velocity: [f64; 3],
    pub direction: [f64; 3],
    pub target_point: Option<[f64; 3]>,
    pub speed_fraction: f64,
    pub game_mode_id: i32,
    pub filament_type_id: i32,
    pub difficulty_tier: i32,
    pub expires_at_ms: i64,
}

/// A client-visible ball or its client-calculated warp-in point, used by deployment placement.
#[derive(Debug, Clone, PartialEq)]
pub struct DeploymentBall {
    pub item_id: i64,
    pub type_id: i32,
    pub position: [f64; 3],
    pub radius: f64,
    pub warp_in_point: bool,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(u8)]
pub enum AbyssalTraceStatus {
    Created = 0,
    AlreadyPresent = 1,
    Removed = 2,
    AlreadyAbsent = 3,
    Failed = 255,
}

pub(crate) fn valid_abyssal_trace(trace: &AbyssalTrace) -> bool {
    let valid_vector = |vector: &[f64; 3]| vector.iter().all(|value| value.is_finite());
    trace.solar_system_id > 0
        && trace.item_id > 0
        && trace.type_id == 48_964
        && trace.group_id == 1_991
        && trace.category_id == 2
        && trace.owner_id > 0
        && trace.radius.is_finite()
        && trace.radius > 0.0
        && valid_vector(&trace.position)
        && valid_vector(&trace.velocity)
        && valid_vector(&trace.direction)
        && trace.direction.iter().any(|value| *value != 0.0)
        && trace.target_point.is_none_or(|target| valid_vector(&target))
        && trace.speed_fraction.is_finite()
        && (1..=3).contains(&trace.game_mode_id)
        && trace.filament_type_id > 0
        && (0..=6).contains(&trace.difficulty_tier)
        && trace.expires_at_ms > 0
}

/// One buff of a ship (`BuffState`): its buff collection, the value the buff gives the ship, and the time left, in milliseconds.
#[derive(Debug, Clone, PartialEq)]
pub struct BuffEntry {
    pub collection_id: i32,
    pub value: f64,
    pub remaining_ms: f64,
}

/// A host-authorized structure and its SDE tether range, measured between surfaces.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct TetherCandidate {
    pub structure_id: i64,
    pub range: f64,
}

#[derive(Debug, Clone, PartialEq)]
pub enum Message {
    Hello {
        version: u16,
    },
    HelloAck {
        version: u16,
        poll_hz: u32,
    },
    EnsureAbyssalScene {
        request_id: u64,
        spec: AbyssalSceneSpec,
    },
    EnsureAbyssalSceneReply {
        request_id: u64,
        outcome: Result<(), String>,
    },
    EnsureAirObject {
        request_id: u64,
        object: Box<AirObject>,
    },
    EnsureAbyssalSceneObject {
        request_id: u64,
        object: AbyssalSceneObject,
    },
    EnsureAbyssalSceneObjectReply {
        request_id: u64,
        outcome: Result<(), String>,
    },
    EnsureAbyssalEnvironmentObject {
        request_id: u64,
        object: Box<AbyssalEnvironmentObject>,
    },
    EnsureAbyssalEnvironmentObjectReply {
        request_id: u64,
        outcome: Result<(), String>,
    },
    AbyssalFieldMembership {
        scene: SceneKey,
        source_item_id: i64,
        ship_id: i64,
        session_id: u64,
        inside: bool,
    },
    RefreshAbyssalNpc {
        request_id: u64,
        scene: SceneKey,
        session_id: u64,
        ship: Box<ShipSpec>,
        identity: Box<NpcIdentity>,
    },
    RefreshAbyssalNpcReply {
        request_id: u64,
        outcome: Result<(), String>,
    },
    EnsureAbyssalRewardCache {
        request_id: u64,
        cache: Box<AbyssalRewardCachePlacement>,
    },
    EnsureAbyssalRewardCacheReply {
        request_id: u64,
        outcome: Result<(), String>,
    },
    EnsureAbyssalLootContainer {
        request_id: u64,
        content_id: String,
        placement: Box<WreckPlacement>,
    },
    EnsureAbyssalLootContainerReply {
        request_id: u64,
        outcome: Result<(), String>,
    },
    MovePublicParticipant {
        request_id: u64,
        operation_id: String,
        session_id: u64,
        ship_id: i64,
        source: SceneKey,
        destination: SceneKey,
        use_anchor: bool,
        position: [f64; 3],
        direction: [f64; 3],
    },
    MovePublicParticipantReply {
        request_id: u64,
        outcome: Result<(), String>,
    },
    RegisterTournamentMetrics {
        identity: MetricsIdentity,
    },
    RegisterTournamentMetricsReply {
        identity: MetricsIdentity,
        status: u8,
        error: String,
    },
    ReadTournamentMetrics {
        identity: MetricsIdentity,
    },
    ReadTournamentMetricsV2 {
        identity: MetricsIdentity,
    },
    ReadTournamentMetricsV2Reply {
        identity: MetricsIdentity,
        status: u8,
        error: String,
        sample: Option<MetricsSample>,
    },
    ReadTournamentMetricsReply {
        identity: MetricsIdentity,
        status: u8,
        error: String,
        sample: Option<MetricsSample>,
    },
    ReleaseTournamentMetrics {
        identity: MetricsIdentity,
    },
    ReleaseTournamentMetricsReply {
        identity: MetricsIdentity,
        status: u8,
        error: String,
    },
    ReleaseTournamentCutoff {
        identity: CutoffIdentity,
    },
    ReleaseTournamentCutoffReply {
        identity: CutoffIdentity,
        status: u8,
        error: String,
    },
    RegisterTournamentCutoff {
        identity: CutoffIdentity,
        roster: Vec<(i64, i64)>,
    },
    RegisterTournamentCutoffReply {
        identity: CutoffIdentity,
        status: u8,
        error: String,
    },
    ReadTournamentCutoff {
        identity: CutoffIdentity,
    },
    ReadTournamentCutoffReply {
        identity: CutoffIdentity,
        status: u8,
        evidence: Vec<(i64, i64, u8)>,
        error: String,
    },
    EnterPublicParticipant {
        request_id: u64,
        operation_id: String,
        enter: Box<Enter>,
    },
    EnterPublicParticipantReply {
        request_id: u64,
        outcome: Result<(), String>,
    },
    MoveAbyssalParticipant {
        request_id: u64,
        ship_id: i64,
        source: SceneKey,
        destination: SceneKey,
        /// When true, carry the authoritative pose read from the source Pilot while applying the move.
        preserve_source_pose: bool,
        /// When true, reply before movement notifications so the Host can emit SessionChange in order.
        session_handoff: bool,
        position: [f64; 3],
        direction: [f64; 3],
    },
    MoveAbyssalParticipantReply {
        request_id: u64,
        outcome: Result<(), String>,
    },
    RebindAbyssalSession {
        request_id: u64,
        session_id: u64,
        ship_id: i64,
        scene: SceneKey,
    },
    RebindAbyssalSessionReply {
        request_id: u64,
        outcome: Result<(), String>,
    },
    RemoveAbyssalScene {
        request_id: u64,
        scene: SceneKey,
        settled_npc_ids: Vec<i64>,
        settled_loot_ids: Vec<i64>,
    },
    RemoveAbyssalSceneReply {
        request_id: u64,
        outcome: Result<(), String>,
    },
    EnsureAbyssalTracePublished {
        request_id: u64,
        actor_session_id: Option<u64>,
        trace: AbyssalTrace,
    },
    EnsureAbyssalTracePublishedReply {
        request_id: u64,
        status: AbyssalTraceStatus,
        recipient_count: i32,
        actor_notified: bool,
        error: Option<String>,
    },
    RemoveAbyssalTrace {
        request_id: u64,
        solar_system_id: i32,
        item_id: i64,
    },
    RemoveAbyssalTraceReply {
        request_id: u64,
        status: AbyssalTraceStatus,
        recipient_count: i32,
        error: Option<String>,
    },
    RemoveAbyssalParticipant {
        request_id: u64,
        scene: SceneKey,
        ship_id: i64,
    },
    RemoveAbyssalParticipantReply {
        request_id: u64,
        already_absent: bool,
        error: Option<String>,
    },
    EnsureTournamentBeacon {
        request_id: u64,
        scene: SceneKey,
        item_id: i64,
        type_id: i32,
        group_id: i32,
        category_id: i32,
        owner_id: i64,
        graphic_id: i32,
        name: String,
        position: [f64; 3],
        radius: f64,
    },
    EnsureTournamentBeaconReply {
        request_id: u64,
        outcome: Result<(), String>,
    },
    RemoveTournamentBeacon {
        request_id: u64,
        scene: SceneKey,
        item_id: i64,
    },
    RemoveTournamentBeaconReply {
        request_id: u64,
        outcome: Result<(), String>,
    },
    QueryTournamentWreck {
        request_id: u64,
        scene: SceneKey,
        item_id: i64,
    },
    QueryTournamentWreckReply {
        request_id: u64,
        scene: SceneKey,
        item_id: i64,
        outcome: Result<bool, String>,
    },
    RemoveTournamentWreck {
        request_id: u64,
        scene: SceneKey,
        item_id: i64,
        owner_id: i64,
        launcher_id: i64,
        type_id: i32,
        center: [f64; 3],
        radius: f64,
    },
    RemoveTournamentWreckReply {
        request_id: u64,
        scene: SceneKey,
        item_id: i64,
        outcome: Result<bool, String>,
    },
    RemoveUnpilotedShip {
        request_id: u64,
        scene: SceneKey,
        ship_id: i64,
    },
    RemoveUnpilotedShipReply {
        request_id: u64,
        scene: SceneKey,
        ship_id: i64,
        outcome: Result<bool, String>,
    },
    RemoveSpawnedShip {
        request_id: u64,
        solar_system_id: i32,
        ship_id: i64,
    },
    RemoveSpawnedShipReply {
        request_id: u64,
        solar_system_id: i32,
        ship_id: i64,
        removed: bool,
    },
    GetSceneBody {
        request_id: u64,
        scene: SceneKey,
        item_id: i64,
    },
    GetVisibleShips {
        request_id: u64,
        session_id: u64,
        scene: SceneKey,
        ship_id: i64,
        same_grid: bool,
    },
    GetVisibleShipsReply {
        request_id: u64,
        ship_ids: Vec<i64>,
    },
    GetSceneBodyReply {
        request_id: u64,
        scene: SceneKey,
        item_id: i64,
        outcome: Result<(i32, i32, i32, [f64; 3]), String>,
    },
    GetDeploymentBalls {
        request_id: u64,
        scene: SceneKey,
    },
    GetDeploymentBallsReply {
        request_id: u64,
        scene: SceneKey,
        outcome: Result<Vec<DeploymentBall>, String>,
    },
    /// The host places a POS battery, or updates it (protocol 102). Going offline drops its locks and tells the holder; a holder that changes
    /// releases them to the old holder. Answered by `BatteryPlaced`.
    PlaceBattery(Box<BatteryPlacement>),
    /// The answer to `PlaceBattery`: `reason` is empty when the battery is in the scene, else why it is not.
    BatteryPlaced {
        battery_id: i64,
        reason: String,
    },
    /// A lock, remove, clear or cancel order for a battery's targets (protocol 102): `order` 1 lock, 2 remove, 3 clear, 4 cancel (the target is
    /// unused by a clear). Answered by `BatteryTargets` under `request_id`; the holder is told `OnTargetOBO` for what changed.
    BatteryTarget {
        request_id: u64,
        battery_id: i64,
        solar_system_id: i32,
        order: u8,
        target: i64,
    },
    /// The answer to `BatteryTarget`: `reason` is empty when the order was accepted, `pending` says a lock is still going, `targets` is what is held.
    BatteryTargets {
        request_id: u64,
        battery_id: i64,
        reason: String,
        pending: bool,
        targets: Vec<i64>,
    },
    /// Starts (`on`) or stops a POS battery's fire (protocol 104). A start needs a target the battery holds; a stop needs no target. Answered by
    /// `BatteryFired` under `request_id`. Only the holder can order it; the Host checks the grant before it is sent.
    BatteryFire {
        request_id: u64,
        battery_id: i64,
        solar_system_id: i32,
        on: bool,
        target: i64,
    },
    /// The answer to `BatteryFire` (protocol 104).
    BatteryFired {
        request_id: u64,
        battery_id: i64,
        reason: String,
        active: bool,
        target: i64,
    },
    /// The host puts an online POS control tower's force field in space (protocol 104). A field already there for the same tower and id, with the same
    /// place and radius, changes nothing; another id replaces the tower's field. Answered by `ForceFieldPlaced`.
    PlaceForceField(Box<ForceFieldPlacement>),
    /// The answer to `PlaceForceField`: `reason` is empty when the field is in the scene, else why it is not.
    ForceFieldPlaced {
        field_id: i64,
        reason: String,
    },
    /// The host takes a tower's force field out of space (protocol 104). Answered by `ForceFieldRemoved`.
    RemoveForceField {
        tower_id: i64,
        solar_system_id: i32,
    },
    /// The answer to `RemoveForceField`: `reason` is empty when the field was taken out, else why it was not (no field for the tower).
    ForceFieldRemoved {
        tower_id: i64,
        reason: String,
    },
    /// The host sets who a tower's force field admits by corporation and alliance (protocol 104). The field of the tower now or placed later takes it.
    SetForceFieldAccess {
        tower_id: i64,
        solar_system_id: i32,
        corporation_id: i32,
        alliance_id: i32,
        allow_corporation: bool,
        allow_alliance: bool,
    },
    /// The host says whether a pilot's ship password matches a tower's (protocol 104): a matching ship is admitted by the tower's field.
    ShipForceFieldPassword {
        session_id: u64,
        tower_id: i64,
        solar_system_id: i32,
        matched: bool,
    },
    /// The host sets a tower's sentry policy (protocol 106). `standing` and `security_status` are the stored thresholds (`None` when unset), `online`
    /// is false when the tower is offline or out of fuel, and `high_security` hides both thresholds. No answer.
    SentryPolicy {
        tower_id: i64,
        solar_system_id: i32,
        online: bool,
        standing: Option<f64>,
        security_status: Option<f64>,
        war: bool,
        high_security: bool,
        owner_corporation_id: i64,
        owner_alliance_id: i64,
    },
    /// The host binds a battery to a tower's sentry policy; `tower_id` 0 unbinds it (protocol 106). No answer.
    SentryBattery {
        battery_id: i64,
        solar_system_id: i32,
        tower_id: i64,
        shot: Option<(f64, [f64; 4])>,
    },
    SentryShotRequest {
        request_id: u64,
        battery_id: i64,
        solar_system_id: i32,
        tower_id: i64,
    },
    SentryShotAuthorization {
        request_id: u64,
        battery_id: i64,
        solar_system_id: i32,
        charge_type_id: i32,
        damage: [f64; 4],
    },
    /// What the host knows of a pilot's ship toward a tower's policy (protocol 106); `ship_id` 0 forgets every pilot of the tower. No answer.
    SentryPilot {
        tower_id: i64,
        solar_system_id: i32,
        ship_id: i64,
        corporation_id: i64,
        alliance_id: i64,
        security_status: Option<f64>,
        standing: f64,
        at_war: bool,
        retaliate_until: i64,
    },
    GetAbyssalParticipantPose {
        request_id: u64,
        scene: SceneKey,
        ship_id: i64,
    },
    GetAbyssalParticipantPoseReply {
        request_id: u64,
        scene: SceneKey,
        ship_id: i64,
        outcome: Result<([f64; 3], [f64; 3]), String>,
        deployment: Option<AbyssalDeploymentSnapshot>,
        following: Option<AbyssalFollowApproach>,
    },
    Enter(Box<Enter>),
    /// Whether an `Enter` was done (`Err` carries why not).
    EnterReply {
        session_id: u64,
        outcome: Result<(), String>,
    },
    /// `why`: 0 docked, 1 logged off, 2 jumped, 3 ejected, 4 boarded, 5 combat logoff, 6 stored in a maintenance bay.
    Leave {
        session_id: u64,
        why: u8,
    },
    Bind {
        session_id: u64,
    },
    UpdateState {
        session_id: u64,
    },
    /// The Host's active Crimewatch flag and its expiry, in Unix milliseconds (protocol 92).
    CrimewatchFlagActive {
        session_id: u64,
        is_criminal: bool,
        expires_at_unix_ms: i64,
    },
    /// A successfully applied illegal attack in Empire space, used to begin sentry response immediately (protocol 95).
    EmpireSentryOffense {
        session_id: u64,
    },
    /// The host makes a session observe a structure in this system; generation is the Host's StructurePilotRecord.Version (protocol 68).
    ControlStructure {
        session_id: u64,
        solar_system_id: i32,
        structure_id: i64,
        character_id: i64,
        active: bool,
        control_lease_generation: i64,
    },
    Command {
        session_id: u64,
        command: u8,
        args: Vec<f64>,
    },
    ShipSpec {
        session_id: u64,
        ship: Box<ShipSpec>,
        charge_gj: Option<f64>,
        drone_weapons: Vec<NpcWeapon>,
    },
    HeatProfile {
        session_id: u64,
        profile: HeatProfile,
    },
    ModuleOverheat {
        session_id: u64,
        module_id: i64,
        active: bool,
    },
    ModuleOffline {
        session_id: u64,
        module_id: i64,
    },
    RackOverheat {
        session_id: u64,
        rack: HeatRack,
        active: bool,
    },
    Notify {
        session_id: u64,
        name: String,
        id_type: String,
        args: eve_marshal::Bytes,
    },
    ServiceNotify {
        session_id: u64,
        service: String,
        method: String,
        args: Vec<u8>,
    },
    /// The ship docked: the host moves the character in and keeps what the ship has taken.
    Docked {
        session_id: u64,
        station_id: i64,
        condition: Condition,
    },
    /// A ship's warp ended at a belt (the one it warped to, or the nearest within 250 km of where it stopped): `belt_id` is the belt body and `position`
    /// where the belt is (what the host places what lives there around). The host decides whether anything does (belt rats). Sent for player ships only.
    Arrived {
        session_id: u64,
        belt_id: i64,
        position: [f64; 3],
    },
    /// The ship has left warp and may take a new movement order during its coast.
    WarpExited {
        session_id: u64,
    },
    /// What the ship has taken and how full its capacitor is (the answer to command 19).
    Condition {
        session_id: u64,
        command: u8,
        condition: Condition,
    },
    Refused {
        session_id: u64,
        command: u8,
        reason: String,
    },
    ActivationRefused {
        session_id: u64,
        detail: ActivationRefusal,
    },
    JumpCapacitorRefused {
        session_id: u64,
        command: u8,
        need: f64,
        got: f64,
    },
    Accepted {
        session_id: u64,
        command: u8,
        at: i64,
    },

    /// The result of a host position query.
    Position {
        session_id: u64,
        command: u8,
        position: [f64; 3],
        direction: Option<[f64; 3]>,
        radius: Option<f64>,
    },
    /// The scan targets of the scene, for the host's probe scan (answers command 27, protocol 52).
    ScanTargets {
        session_id: u64,
        command: u8,
        targets: Vec<ScanTarget>,
    },
    /// What the scene has in a cone of space, for the host's directional scan (answers command 28, protocol 54).
    DirectionalTargets {
        session_id: u64,
        command: u8,
        targets: Vec<DirectionalTarget>,
    },
    Approaching {
        session_id: u64,
        command: u8,
        distance: f64,
    },
    /// A `Jump` was accepted: the jump-out effect has begun, and the ship leaves for `destination_system` a few seconds on.
    Jumping {
        session_id: u64,
        command: u8,
        destination_system: i32,
        destination_gate: i64,
    },
    /// The ship has left its system through a gate and is in the scene of the other one, in front of `to_gate`: the host moves the character.
    Jumped {
        session_id: u64,
        from_system: i32,
        from_gate: i64,
        to_system: i32,
        to_gate: i64,
    },
    /// What a targeting command answers: `pending` is set when a lock is going (an `AddTarget`), `targets` are the ships and bodies locked (or,
    /// for `GetTargeters`, those that have this ship locked).
    Targets {
        session_id: u64,
        command: u8,
        pending: bool,
        targets: Vec<i64>,
    },
    /// A module effect the host asks the scene to run (answered with `Accepted` or `Refused` of command 17).
    Activate {
        session_id: u64,
        effect: Box<Effect>,
    },
    /// The ship of this session was destroyed (its hull was gone): where it was and how it faced, the wreck the scene made of it (0 when it made
    /// none: a player's wreck is the host's to make, and so is that of an NPC that asked for it, `NpcIdentity::host_wreck`), and the ship that took
    /// the last of the hull (0 when nobody did).
    Destroyed {
        session_id: u64,
        ship_id: i64,
        wreck_id: i64,
        position: [f64; 3],
        direction: [f64; 3],
        radius: f64,
        killer_ship_id: i64,
        /// The wreck the ship's type leaves (a wreck the host makes is made from it).
        wreck_kind: Option<WreckKind>,
        /// The type of the ship and its corporation (protocol 64: the host prices an NPC's kill by its type).
        ship_type_id: i32,
        corporation_id: i32,
        on_grid_character_ids: Vec<i64>,
        solar_system_id: i32,
        occurred_at_filetime: i64,
        simulation_owned: bool,
    },
    /// A turret of this session's ship spent rounds: how many it has left (the host keeps the quantity of the charge item).
    ChargeSpent {
        session_id: u64,
        module_id: i64,
        rounds_left: i64,
        charge_type_id: i32,
        crystal_damage: Option<f64>,
    },
    /// The host asks a scene to spawn an NPC (answered with `SpawnReply`).
    Spawn(Box<Spawn>),
    /// Whether a `Spawn` was done: the session the NPC is known by, or why not.
    SpawnReply {
        request_id: u64,
        outcome: Result<u64, String>,
    },
    /// The host launches a drone beside the ship of a pilot (answered with `SpawnReply`: the session the drone is known by, or why not).
    LaunchDrone(Box<LaunchDrone>),
    /// A pilot gives its drones an order: the command (`DroneCommand::code`), the target of an engage, the drones (their item ids), and their control range.
    DroneCommand {
        session_id: u64,
        command: u8,
        target_id: i64,
        drone_ids: Vec<i64>,
        control_range: f64,
    },
    /// What each drone did with the order: its item id and the reason it did not take it (empty when it did).
    DroneResults {
        session_id: u64,
        command: u8,
        results: Vec<(i64, String)>,
    },
    /// A drone is ready to scoop; the scene waits for the host's inventory decision before removing it.
    DroneScooped {
        session_id: u64,
        drone_id: i64,
        condition: Condition,
    },
    /// A drone was let go (abandoned, or its controller left the scene): it is out of the scene and the host decides what becomes of its item.
    DroneReleased {
        session_id: u64,
        drone_id: i64,
        position: [f64; 3],
    },
    /// The host launches a fighter squadron beside the ship of a pilot, circling it at the launch distance (answered with `SpawnReply`).
    LaunchFighter {
        request_id: u64,
        session_id: u64,
        /// The squadron, whose vitals are those of all its members together (`squadron_size` of them, each as tough as one).
        ship: Box<ShipSpec>,
        graphic_id: i32,
        cruise_fraction: f64,
        squadron_size: i32,
    },
    /// A squadron out in space lost members (or got back some): its size now, for the pilot who controls it.
    FighterSize {
        session_id: u64,
        fighter_id: i64,
        size: i32,
    },
    /// A pilot gives its fighter squadrons an order: the command (`FighterOrder::code`), the target (orbit and follow), the range (the orbit distance or the follow
    /// range, metres) and the squadrons (their item ids).
    FighterOrder {
        session_id: u64,
        command: u8,
        target_id: i64,
        fighter_ids: Vec<i64>,
        range: f64,
    },
    /// A pilot sends its fighter squadrons to a point of the scene (GOTO_POINT, metres): the squadrons (their item ids) and the point. What each did is
    /// answered with `FighterResults` under the order code 6.
    FighterGotoPoint {
        session_id: u64,
        fighter_ids: Vec<i64>,
        point: [f64; 3],
    },
    /// What each squadron did with the order: its item id and the reason it did not take it (empty when it did).
    FighterResults {
        session_id: u64,
        command: u8,
        results: Vec<(i64, String)>,
    },
    /// A squadron came back after a recall and landed: the host moves its item into the tube it came from.
    FighterLanded {
        session_id: u64,
        fighter_id: i64,
    },
    /// A squadron was let go (abandoned, or its controller left the scene): the host decides what becomes of its item.
    FighterReleased {
        session_id: u64,
        fighter_id: i64,
        position: [f64; 3],
    },
    DroneWorkCycle {
        session_id: u64,
        character_id: i64,
        ship_id: i64,
        solar_system_id: i32,
        drone_id: i64,
        target_id: i64,
        cycle_id: u64,
        command: u8,
        mining_amount_m3: f64,
        waste_multiplier: f64,
        waste_probability: f64,
        access_difficulty_bonus: f64,
        roll: f64,
    },
    DetonateGhostSite {
        site_id: u64,
        solar_system_id: i32,
        positions: Vec<[f64; 3]>,
    },
    DetonateGhostSiteReply {
        site_id: u64,
        applied: bool,
        survivors: Vec<(i64, Condition)>,
    },
    GhostExplosion {
        solar_system_id: i32,
        position: [f64; 3],
    },
    IncursionPenalty {
        solar_system_id: i32,
        penalty: f64,
    },
    /// The host asks for the ship to be destroyed: its pilot's session is told of it (`Destroyed`) and the ship's wreck is made, for `credit` to loot.
    Destroy {
        ship_id: i64,
        credit: Credit,
    },
    /// The host gives a session whose ship was destroyed another (the capsule it made), at rest at the place (answered with `EnterReply`).
    Respawn {
        session_id: u64,
        ship: Box<ShipSpec>,
        position: [f64; 3],
        direction: [f64; 3],
    },
    /// The host has made a wreck (an item with contents) of a ship that was destroyed, and asks the scene to put it in space.
    PlaceWreck(Box<WreckPlacement>),
    PlaceAsteroid(Box<AsteroidPlacement>),
    /// The host has made a can for cargo a pilot jettisons, and asks the scene to put it ahead of the pilot's ship (answered with `ContainerPlaced`).
    PlaceContainer(Box<ContainerPlacement>),
    /// A can the host asked for is in space: where it is and how it lies.
    ContainerPlaced {
        session_id: u64,
        container_id: i64,
        position: [f64; 3],
        direction: [f64; 3],
    },
    /// What is in a wreck or a can changed (it has something to take, or nothing): whoever has it in view is told its slim item again, and the host
    /// (`session_id`: the pilot who changed it) is answered with `Accepted` under the command code `kind::CHANGE_WRECK` after what they are told.
    ChangeWreck {
        session_id: u64,
        wreck_id: i64,
        is_empty: Option<bool>,
        abandoned: Option<bool>,
    },
    /// The host takes a wreck or a can out of space (`effect`: the destruction effect the client plays first, 0 for none).
    RemoveWreck {
        wreck_id: i64,
        effect: i32,
    },
    /// A cynosural field the host keeps a record of: the simulation says it was lit (`DeployedLit`), and the host puts it back in space after a restart.
    Deployed(Box<DeployedPlacement>),
    /// The host takes a cynosural field out of space when its record's time is up; a deployable that is not one, or is not in space, is left alone.
    RemoveDeployed {
        deployable_id: i64,
    },
    /// The Host removes a structure-owned cyno beacon from this specific solar-system scene (protocol 68).
    RemoveCynoBeacon {
        solar_system_id: i32,
        structure_beacon_id: i64,
    },

    DamageableEntityUpserted {
        solar_system_id: i32,
        entity_id: i64,
        type_id: i32,
        owner_id: i64,
        corporation_id: i64,
        alliance_id: i64,
        war_faction_id: i64,
    },

    DamageableEntityRemoved {
        solar_system_id: i32,
        entity_id: i64,
    },
    /// The host puts a scanner probe in space where it was launched (protocol 45).
    PlaceStructure(Box<StructurePlacement>),
    /// The host puts a wormhole end in space (protocol 63).
    PlaceWormhole(Box<WormholePlacement>),
    /// The host takes a wormhole end out of space (protocol 63).
    RemoveWormhole {
        wormhole_id: i64,
    },
    RemoveStructure {
        structure_id: i64,
    },
    SetStructureState {
        solar_system_id: i32,
        structure_id: i64,
        status: crate::world::StructureStatus,
    },
    /// The host updates the refinery's module fit and target moon so the V24 client can resolve the drill's turret and aim.
    SetStructureMoonMiningState {
        solar_system_id: i32,
        structure_id: i64,
        closest_moon_id: i64,
        modules: Vec<StructureModule>,
    },
    /// The host places a moon chunk or updates its pose and `moon_mining` effect phase.
    UpsertMoonChunk(Box<MoonChunkPlacement>),
    /// The host removes a moon chunk; effect 0 is quiet, 3 is the fracture explosion.
    RemoveMoonChunk {
        solar_system_id: i32,
        chunk_id: i64,
        effect: i32,
    },
    /// A structure's hit was told to the host (simulation to host, protocol 60): the layer it emptied, if any, and whether a layer's repair is paused.
    StructureDamaged {
        structure_id: i64,
        depleted: Option<Layer>,
        over_threshold: bool,
        attack: Option<StructureAttack>,
        checkpoint: Option<StructureCheckpoint>,
    },
    PlaceProbe(Box<ProbePlacement>),
    /// The host takes a scanner probe out of space (protocol 45); a deployable that is not a probe, or not in space, is left alone.
    RemoveProbe {
        probe_id: i64,
    },
    /// The host puts a mobile warp disruptor in space where its pilot dropped it (protocol 48).
    PlaceDisruptor(Box<DisruptorPlacement>),
    /// The host puts a Mobile Cynosural Inhibitor in space where its pilot dropped it (protocol 50); the range is the inhibitor's.
    PlaceInhibitor(Box<DisruptorPlacement>),
    /// The host puts a Mobile Cynosural Beacon in space where its pilot dropped it (protocol 58); the range is 0.
    PlaceCynoBeacon(Box<DisruptorPlacement>),
    /// The host puts a Mobile Observatory in space where its pilot dropped it (protocol 72); the range is 0.
    PlaceObservatory(Box<DisruptorPlacement>),
    /// The host puts a player control tower in space where its pilot launched it (protocol 73); the range is 0.
    PlaceControlTower(Box<DisruptorPlacement>),
    /// The host puts a deadspace pocket in space at its dungeon's origin (protocol 74); the range is 0 and the pocket is in no client ball.
    PlaceDeadspacePocket(Box<DisruptorPlacement>),
    /// The host puts an acceleration gate of a dungeon room in space (protocol 75): a stargate-kind ball in the system's space, interactive, that the
    /// pilots of the system see. The range is 0. Its transit is the scene's `AccelerationGateTransit` command.
    PlaceAccelerationGate(Box<DisruptorPlacement>),
    /// The host puts a battlefield's capture point in space (protocol 77); see `CapturePointPlacement`.
    PlaceCapturePoint(Box<CapturePointPlacement>),
    /// The host puts a battlefield's scoreboard in space (protocol 78); see `ScoreboardPlacement`.
    PlaceBattlefieldScoreboard(Box<ScoreboardPlacement>),
    TractorWreck {
        solar_system_id: i32,
        wreck_id: i64,
        position: [f64; 3],
        is_empty: bool,
    },
    /// A Mobile Observatory's decloaking ping in its system (protocol 72): each cloaked ship whose cloak is stabilized is not reached, the others are
    RemoteDecloakPing {
        solar_system_id: i32,
        observatory_id: i64,
    },
    /// A CRAB the host keeps a record of is put in space (protocol 61).
    PlaceAnalysisBeacon(Box<AnalysisBeaconPlacement>),
    /// The host sets a CRAB's state (its activation and its link); those who see it are told its slim item again (protocol 61).
    SetAnalysisBeaconState {
        deployable_id: i64,
        state: AnalysisBeaconState,
    },
    /// The host sets a dynamic field of a deployable's slim item (protocol 76). The client reads it on the slim item, so whoever has the deployable
    /// in view is told the whole slim item again (`OnSlimItemChange`). A value already set is not told again; a deployable not in space is left alone.
    SetSlimField {
        item_id: i64,
        name: String,
        value: SlimValue,
        // A private update is sent to this session without changing the shared slim item.
        recipient: Option<u64>,
    },
    /// The host says a mobile warp disruptor is anchored (`active`) or not (protocol 48); one not in space is left alone.
    SetDisruptorActive {
        deployable_id: i64,
        active: bool,
    },
    DroneWorkResult {
        session_id: u64,
        drone_id: i64,
        target_id: i64,
        cycle_id: u64,
        accepted: bool,
        reason: String,
        units_remaining: i64,
        delivered_units: i64,
        complete: bool,
        depleted_units: i64,
    },
    /// A mutadaptive remote-repair cycle whose amount the host calculates from its target-specific spool state.
    RemoteRepairCycle {
        session_id: u64,
        module_id: i64,
        target_id: i64,
        cycle_id: u64,
        cycle_number: i32,
        cycle_at_ms: i64,
        cycle_duration_ms: i64,
        ends_effect_after_cycle: bool,
        base_amount: f64,
        bonus_per_cycle: f64,
        bonus_max: f64,
    },
    /// The host's result for one pending mutadaptive remote-repair cycle.
    RemoteRepairCycleResult {
        session_id: u64,
        module_id: i64,
        target_id: i64,
        cycle_id: u64,
        accepted: bool,
        reason: String,
        amount: f64,
    },
    /// Fresh damageable in-range candidates for one controlled-structure pulse or ordered chain hop (protocol 68).
    StructureDamageCandidatesRequest {
        session_id: u64,
        structure_id: i64,
        module_id: i64,
        effect_id: i32,
        activation_nonce: u64,
        control_lease_generation: i64,
        cycle_id: u64,
        pulse_hop_ordinal: u32,
        candidate_ids: Vec<i64>,
    },
    /// The Host-authorized subset for exactly the same damage application and correlation tuple (protocol 68).
    StructureDamageCandidatesResult {
        session_id: u64,
        structure_id: i64,
        module_id: i64,
        effect_id: i32,
        activation_nonce: u64,
        control_lease_generation: i64,
        cycle_id: u64,
        pulse_hop_ordinal: u32,
        allowed_target_ids: Vec<i64>,
    },

    StructureDamageCandidatesFieldResult {
        session_id: u64,
        structure_id: i64,
        module_id: i64,
        effect_id: i32,
        activation_nonce: u64,
        control_lease_generation: i64,
        cycle_id: u64,
        pulse_hop_ordinal: u32,
        allowed_target_ids: Vec<i64>,
        field_moved_target_ids: Vec<i64>,
        field_held_target_ids: Vec<i64>,
    },
    /// A work cycle of a module (a mining laser's or a salvager's) ended with its target there: the numbers of the cycle and the three rolls the
    /// simulation drew (waste, rounding, crit). The module is parked until a `ModuleWorkResult`, and the same `cycle_id` is sent again while it waits.
    ModuleWorkCycle {
        session_id: u64,
        character_id: i64,
        ship_id: i64,
        solar_system_id: i32,
        module_id: i64,
        target_id: i64,
        cycle_id: u64,
        command: u8,
        /// The SDE charge type for a burst after its last round is consumed; zero for other work.
        charge_type_id: i32,
        mining_amount_m3: f64,
        waste_multiplier: f64,
        waste_probability: f64,
        crit_probability: f64,
        crit_multiplier: f64,
        access_difficulty_bonus: f64,
        waste_roll: f64,
        rounding_roll: f64,
        crit_roll: f64,
        /// The ships a command burst reaches (`WORK_BURST` only, empty for every other command): the ships of the scene within reach, the host decides.
        recipients: Vec<i64>,
    },
    /// The timed buffs of a ship of this session (a command burst's, protocol 43): the host sends them after each change, the simulation tells the client
    /// `OnDbuffUpdated` with them. An empty list clears the client's buffs. Nothing is answered.
    BuffState {
        session_id: u64,
        ship_id: i64,
        entries: Vec<BuffEntry>,
    },

    ModuleWorkResult {
        session_id: u64,
        module_id: i64,
        target_id: i64,
        cycle_id: u64,
        accepted: bool,
        reason: String,
        units_remaining: i64,
        delivered_units: i64,
        complete: bool,
        depleted_units: i64,
    },
    /// An effect of a module ended on the simulation's account (cycles done, capacitor short, target gone, forbidden, charge spent, or a refused work cycle).
    ModuleEnded {
        session_id: u64,
        module_id: i64,
        reason: u8,
    },
    /// A running offensive effect is still active; periodic from the simulation to bound stale Crimewatch activity if its end event is lost.
    ModuleActivityRefresh {
        session_id: u64,
        module_id: i64,
    },
    /// An ECM burst reached ships on the simulation's account: the ship that runs it, and each ship it reached (a cloaked ship is not reached) with whether its
    /// roll jammed it. The host records the attack on each pilot reached (EVE.js `executeJammerBurstCycle`: aggression before the roll).
    EcmBurst {
        session_id: u64,
        ship_id: i64,
        reached: Vec<(i64, bool)>,
    },
    /// A smartbomb hit ships on the simulation's account; the host records player targets for Crimewatch.
    SmartbombHit {
        session_id: u64,
        ship_id: i64,
        module_id: i64,
        targets: Vec<(i64, i64, i32)>,
    },
    /// The answer to `COMMAND_MEASURE`: metres to the target, or none when there is no such object.
    Measured {
        session_id: u64,
        command: u8,
        distance: Option<f64>,
    },
    /// The host changes the rounds of a gun of this session's ship (a pilot loaded it or unloaded it in space). The simulation keeps the rounds of a gun that
    /// runs, so it is the one that says what they come to; it answers with `ChargeAdjusted`, after every `ChargeSpent` it told before.
    AdjustCharge {
        request_id: u64,
        session_id: u64,
        module_id: i64,
        /// The kind of charge the host loads (a gun that runs a charge of another kind is left as it is).
        charge_type: i32,
        op: ChargeOp,
    },
    /// The host refreshes the numbers of an effect that runs (FP-C4b, FP-C5): an overheat, or a tracking computer that starts, stops or overheats, changes
    /// the cycle, what a cycle costs the capacitor, the turret's numbers and the attributes the client is told. The simulation applies them at the start of
    /// the next cycle, as it applies an overheat (no effect on the cycle that is on). Nothing is answered.
    UpdateEffect {
        session_id: u64,
        module_id: i64,
        duration_ms: f64,
        capacitor_need: f64,
        turret: Option<Box<Turret>>,
        action: Option<Box<Action>>,
        fallback_capacitor_need: f64,
        off: Option<Box<crate::modules::Numbers>>,
        /// The attributes the client is told at the change (its item is the module).
        changes: Vec<Change>,
    },
    /// The answer to `AdjustCharge`: whether the gun runs (when it does not, the host has the rounds and nothing was changed here), the rounds it had and the
    /// rounds it has.
    ChargeAdjusted {
        request_id: u64,
        running: bool,
        before: i64,
        after: i64,
        charge_type: i32,
        removed_wear: Option<CrystalWear>,
    },
    /// A targeting command the scene refused, with what the client is told of the target: its type, the range the ship can lock at and how far
    /// away the target is (both 0 unless the target was out of range; for `TARGET_LOCK_LIMIT_REACHED` the range is the number of targets the ship
    /// may hold).
    TargetRefused {
        session_id: u64,
        command: u8,
        reason: String,
        target_type: i32,
        desired_range: f64,
        actual_distance: f64,
        /// The ship whose field generator holds a refused warp, or 0.
        source_ship: i64,
    },
    /// Replaces the pilot's entire allowed tether list; lease expiry removes permission.
    TetherPolicy {
        session_id: u64,
        blocked_for_ms: u64,
        lease_ms: u64,
        candidates: Vec<TetherCandidate>,
    },
    /// The simulation's harmonic for a pilot's ship changed: the tower of the admitted field it is inside, or -1 (protocol 105).
    ShipForceFieldHarmonic {
        session_id: u64,
        ship_id: i64,
        harmonic: i64,
    },
    /// A simulation-owned tether transition (zero structure means off).
    TetherChanged {
        session_id: u64,
        previous_structure_id: i64,
        structure_id: i64,
        repairing: bool,
    },
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DecodeError {
    Empty,
    UnknownKind(u8),
    Truncated,
    Trailing,
    Utf8,
    BadValue(&'static str),
}

impl std::error::Error for DecodeError {}

struct Reader<'a> {
    data: &'a [u8],
}

impl Message {
    /// The kind byte of the message.
    pub fn kind(&self) -> u8 {
        match self {
            Self::Hello { .. } => kind::HELLO,
            Self::HelloAck { .. } => kind::HELLO_ACK,
            Self::EnsureAbyssalScene { .. } => kind::ENSURE_ABYSSAL_SCENE,
            Self::EnsureAbyssalSceneReply { .. } => kind::ENSURE_ABYSSAL_SCENE_REPLY,
            Self::EnsureAirObject { .. } => kind::ENSURE_AIR_OBJECT,
            Self::EnsureAbyssalSceneObject { .. } => kind::ENSURE_ABYSSAL_SCENE_OBJECT,
            Self::EnsureAbyssalSceneObjectReply { .. } => kind::ENSURE_ABYSSAL_SCENE_OBJECT_REPLY,
            Self::EnsureAbyssalEnvironmentObject { .. } => kind::ENSURE_ABYSSAL_ENVIRONMENT_OBJECT,
            Self::EnsureAbyssalEnvironmentObjectReply { .. } => kind::ENSURE_ABYSSAL_ENVIRONMENT_OBJECT_REPLY,
            Self::AbyssalFieldMembership { .. } => kind::ABYSSAL_FIELD_MEMBERSHIP,
            Self::RefreshAbyssalNpc { .. } => kind::REFRESH_ABYSSAL_NPC,
            Self::RefreshAbyssalNpcReply { .. } => kind::REFRESH_ABYSSAL_NPC_REPLY,
            Self::EnsureAbyssalRewardCache { .. } => kind::ENSURE_ABYSSAL_REWARD_CACHE,
            Self::EnsureAbyssalRewardCacheReply { .. } => kind::ENSURE_ABYSSAL_REWARD_CACHE_REPLY,
            Self::EnsureAbyssalLootContainer { .. } => kind::ENSURE_ABYSSAL_LOOT_CONTAINER,
            Self::EnsureAbyssalLootContainerReply { .. } => kind::ENSURE_ABYSSAL_LOOT_CONTAINER_REPLY,
            Self::MovePublicParticipant { .. } => kind::MOVE_PUBLIC_PARTICIPANT,
            Self::MovePublicParticipantReply { .. } => kind::MOVE_PUBLIC_PARTICIPANT_REPLY,
            Self::RegisterTournamentMetrics { .. } => kind::REGISTER_TOURNAMENT_METRICS,
            Self::RegisterTournamentMetricsReply { .. } => kind::REGISTER_TOURNAMENT_METRICS_REPLY,
            Self::ReadTournamentMetrics { .. } => kind::READ_TOURNAMENT_METRICS,
            Self::ReadTournamentMetricsReply { .. } => kind::READ_TOURNAMENT_METRICS_REPLY,
            Self::ReadTournamentMetricsV2 { .. } => kind::READ_TOURNAMENT_METRICS_V2,
            Self::ReadTournamentMetricsV2Reply { .. } => kind::READ_TOURNAMENT_METRICS_V2_REPLY,
            Self::ReleaseTournamentMetrics { .. } => kind::RELEASE_TOURNAMENT_METRICS,
            Self::ReleaseTournamentMetricsReply { .. } => kind::RELEASE_TOURNAMENT_METRICS_REPLY,
            Self::ReleaseTournamentCutoff { .. } => kind::RELEASE_TOURNAMENT_CUTOFF,
            Self::ReleaseTournamentCutoffReply { .. } => kind::RELEASE_TOURNAMENT_CUTOFF_REPLY,
            Self::RegisterTournamentCutoff { .. } => kind::REGISTER_TOURNAMENT_CUTOFF,
            Self::RegisterTournamentCutoffReply { .. } => kind::REGISTER_TOURNAMENT_CUTOFF_REPLY,
            Self::ReadTournamentCutoff { .. } => kind::READ_TOURNAMENT_CUTOFF,
            Self::ReadTournamentCutoffReply { .. } => kind::READ_TOURNAMENT_CUTOFF_REPLY,
            Self::EnterPublicParticipant { .. } => kind::ENTER_PUBLIC_PARTICIPANT,
            Self::EnterPublicParticipantReply { .. } => kind::ENTER_PUBLIC_PARTICIPANT_REPLY,
            Self::MoveAbyssalParticipant { .. } => kind::MOVE_ABYSSAL_PARTICIPANT,
            Self::MoveAbyssalParticipantReply { .. } => kind::MOVE_ABYSSAL_PARTICIPANT_REPLY,
            Self::RebindAbyssalSession { .. } => kind::REBIND_ABYSSAL_SESSION,
            Self::RebindAbyssalSessionReply { .. } => kind::REBIND_ABYSSAL_SESSION_REPLY,
            Self::RemoveAbyssalScene { .. } => kind::REMOVE_ABYSSAL_SCENE,
            Self::RemoveAbyssalSceneReply { .. } => kind::REMOVE_ABYSSAL_SCENE_REPLY,
            Self::EnsureAbyssalTracePublished { .. } => kind::ENSURE_ABYSSAL_TRACE_PUBLISHED,
            Self::EnsureAbyssalTracePublishedReply { .. } => kind::ENSURE_ABYSSAL_TRACE_PUBLISHED_REPLY,
            Self::RemoveAbyssalTrace { .. } => kind::REMOVE_ABYSSAL_TRACE,
            Self::RemoveAbyssalTraceReply { .. } => kind::REMOVE_ABYSSAL_TRACE_REPLY,
            Self::RemoveAbyssalParticipant { .. } => kind::REMOVE_ABYSSAL_PARTICIPANT,
            Self::RemoveAbyssalParticipantReply { .. } => kind::REMOVE_ABYSSAL_PARTICIPANT_REPLY,
            Self::EnsureTournamentBeacon { .. } => kind::ENSURE_TOURNAMENT_BEACON,
            Self::EnsureTournamentBeaconReply { .. } => kind::ENSURE_TOURNAMENT_BEACON_REPLY,
            Self::RemoveTournamentBeacon { .. } => kind::REMOVE_TOURNAMENT_BEACON,
            Self::RemoveTournamentBeaconReply { .. } => kind::REMOVE_TOURNAMENT_BEACON_REPLY,
            Self::QueryTournamentWreck { .. } => kind::QUERY_TOURNAMENT_WRECK,
            Self::QueryTournamentWreckReply { .. } => kind::QUERY_TOURNAMENT_WRECK_REPLY,
            Self::RemoveTournamentWreck { .. } => kind::REMOVE_TOURNAMENT_WRECK,
            Self::RemoveTournamentWreckReply { .. } => kind::REMOVE_TOURNAMENT_WRECK_REPLY,
            Self::RemoveUnpilotedShip { .. } => kind::REMOVE_UNPILOTED_SHIP,
            Self::RemoveUnpilotedShipReply { .. } => kind::REMOVE_UNPILOTED_SHIP_REPLY,
            Self::RemoveSpawnedShip { .. } => kind::REMOVE_SPAWNED_SHIP,
            Self::RemoveSpawnedShipReply { .. } => kind::REMOVE_SPAWNED_SHIP_REPLY,
            Self::GetSceneBody { .. } => kind::GET_SCENE_BODY,
            Self::GetVisibleShips { .. } => kind::GET_VISIBLE_SHIPS,
            Self::GetVisibleShipsReply { .. } => kind::GET_VISIBLE_SHIPS_REPLY,
            Self::GetSceneBodyReply { .. } => kind::GET_SCENE_BODY_REPLY,
            Self::GetDeploymentBalls { .. } => kind::GET_DEPLOYMENT_BALLS,
            Self::GetDeploymentBallsReply { .. } => kind::GET_DEPLOYMENT_BALLS_REPLY,
            Self::PlaceBattery(_) => kind::PLACE_BATTERY,
            Self::BatteryPlaced { .. } => kind::BATTERY_PLACED,
            Self::BatteryTarget { .. } => kind::BATTERY_TARGET,
            Self::BatteryTargets { .. } => kind::BATTERY_TARGETS,
            Self::BatteryFire { .. } => kind::BATTERY_FIRE,
            Self::BatteryFired { .. } => kind::BATTERY_FIRED,
            Self::PlaceForceField(_) => kind::PLACE_FORCE_FIELD,
            Self::ForceFieldPlaced { .. } => kind::FORCE_FIELD_PLACED,
            Self::RemoveForceField { .. } => kind::REMOVE_FORCE_FIELD,
            Self::ForceFieldRemoved { .. } => kind::FORCE_FIELD_REMOVED,
            Self::SetForceFieldAccess { .. } => kind::SET_FORCE_FIELD_ACCESS,
            Self::ShipForceFieldPassword { .. } => kind::SHIP_FORCE_FIELD_PASSWORD,
            Self::SentryPolicy { .. } => kind::SENTRY_POLICY,
            Self::SentryBattery { .. } => kind::SENTRY_BATTERY,
            Self::SentryPilot { .. } => kind::SENTRY_PILOT,
            Self::SentryShotRequest { .. } => kind::SENTRY_SHOT_REQUEST,
            Self::SentryShotAuthorization { .. } => kind::SENTRY_SHOT_AUTHORIZATION,
            Self::GetAbyssalParticipantPose { .. } => kind::GET_ABYSSAL_PARTICIPANT_POSE,
            Self::GetAbyssalParticipantPoseReply { .. } => kind::GET_ABYSSAL_PARTICIPANT_POSE_REPLY,
            Self::Enter(_) => kind::ENTER,
            Self::EnterReply { .. } => kind::ENTER_REPLY,
            Self::Leave { .. } => kind::LEAVE,
            Self::Bind { .. } => kind::BIND,
            Self::UpdateState { .. } => kind::UPDATE_STATE,
            Self::CrimewatchFlagActive { .. } => kind::CRIMEWATCH_FLAG_ACTIVE,
            Self::EmpireSentryOffense { .. } => kind::EMPIRE_SENTRY_OFFENSE,
            Self::ControlStructure { .. } => kind::CONTROL_STRUCTURE,
            Self::Command { .. } => kind::COMMAND,
            Self::ShipSpec { .. } => kind::SHIP_SPEC,
            Self::HeatProfile { .. } => kind::HEAT_PROFILE,
            Self::ModuleOverheat { .. } => kind::MODULE_OVERHEAT,
            Self::ModuleOffline { .. } => kind::MODULE_OFFLINE,
            Self::RackOverheat { .. } => kind::RACK_OVERHEAT,
            Self::Notify { .. } => kind::NOTIFY,
            Self::ServiceNotify { .. } => kind::SERVICE_NOTIFY,
            Self::Docked { .. } => kind::DOCKED,
            Self::Arrived { .. } => kind::ARRIVED,
            Self::WarpExited { .. } => kind::WARP_EXITED,
            Self::Refused { .. } | Self::ActivationRefused { .. } | Self::JumpCapacitorRefused { .. } => {
                kind::REFUSED
            }
            Self::Accepted { .. } => kind::ACCEPTED,
            Self::Position { .. } => kind::POSITION,
            Self::ScanTargets { .. } => kind::SCAN_TARGETS,
            Self::DirectionalTargets { .. } => kind::DIRECTIONAL_TARGETS,
            Self::Approaching { .. } => kind::APPROACHING,
            Self::Jumping { .. } => kind::JUMPING,
            Self::Jumped { .. } => kind::JUMPED,
            Self::Targets { .. } => kind::TARGETS,
            Self::TargetRefused { .. } => kind::TARGET_REFUSED,
            Self::Activate { .. } => kind::ACTIVATE,
            Self::Condition { .. } => kind::CONDITION,
            Self::Destroyed { .. } => kind::DESTROYED,
            Self::Spawn(_) => kind::SPAWN,
            Self::SpawnReply { .. } => kind::SPAWN_REPLY,
            Self::LaunchDrone(_) => kind::LAUNCH_DRONE,
            Self::DroneCommand { .. } => kind::DRONE_COMMAND,
            Self::DroneResults { .. } => kind::DRONE_RESULTS,
            Self::DroneScooped { .. } => kind::DRONE_SCOOPED,
            Self::DroneReleased { .. } => kind::DRONE_RELEASED,
            Self::LaunchFighter { .. } => kind::LAUNCH_FIGHTER,
            Self::FighterOrder { .. } => kind::FIGHTER_ORDER,
            Self::FighterResults { .. } => kind::FIGHTER_RESULTS,
            Self::FighterLanded { .. } => kind::FIGHTER_LANDED,
            Self::FighterReleased { .. } => kind::FIGHTER_RELEASED,
            Self::DroneWorkCycle { .. } => kind::DRONE_WORK_CYCLE,
            Self::DetonateGhostSite { .. } => kind::DETONATE_GHOST_SITE,
            Self::DetonateGhostSiteReply { .. } => kind::DETONATE_GHOST_SITE_REPLY,
            Self::GhostExplosion { .. } => kind::GHOST_EXPLOSION,
            Self::IncursionPenalty { .. } => kind::INCURSION_PENALTY,
            Self::Destroy { .. } => kind::DESTROY,
            Self::Respawn { .. } => kind::RESPAWN,
            Self::PlaceWreck(_) => kind::PLACE_WRECK,
            Self::PlaceAsteroid(_) => kind::PLACE_ASTEROID,
            Self::ChargeSpent { .. } => kind::CHARGE_SPENT,
            Self::PlaceContainer(_) => kind::PLACE_CONTAINER,
            Self::ContainerPlaced { .. } => kind::CONTAINER_PLACED,
            Self::ChangeWreck { .. } => kind::CHANGE_WRECK,
            Self::RemoveWreck { .. } => kind::REMOVE_WRECK,
            Self::DroneWorkResult { .. } => kind::DRONE_WORK_RESULT,
            Self::RemoteRepairCycle { .. } => kind::REMOTE_REPAIR_CYCLE,
            Self::RemoteRepairCycleResult { .. } => kind::REMOTE_REPAIR_CYCLE_RESULT,
            Self::StructureDamageCandidatesRequest { .. } => kind::STRUCTURE_DAMAGE_CANDIDATES_REQUEST,
            Self::StructureDamageCandidatesResult { .. }
            | Self::StructureDamageCandidatesFieldResult { .. } => kind::STRUCTURE_DAMAGE_CANDIDATES_RESULT,
            Self::ModuleWorkCycle { .. } => kind::MODULE_WORK_CYCLE,
            Self::ModuleWorkResult { .. } => kind::MODULE_WORK_RESULT,
            Self::ModuleEnded { .. } => kind::MODULE_ENDED,
            Self::ModuleActivityRefresh { .. } => kind::MODULE_ACTIVITY_REFRESH,
            Self::EcmBurst { .. } => kind::ECM_BURST,
            Self::SmartbombHit { .. } => kind::SMARTBOMB_HIT,
            Self::Measured { .. } => kind::MEASURED,
            Self::AdjustCharge { .. } => kind::ADJUST_CHARGE,
            Self::UpdateEffect { .. } => kind::UPDATE_EFFECT,
            Self::BuffState { .. } => kind::BUFF_STATE,
            Self::ChargeAdjusted { .. } => kind::CHARGE_ADJUSTED,
            Self::FighterGotoPoint { .. } => kind::FIGHTER_GOTO_POINT,
            Self::FighterSize { .. } => kind::FIGHTER_SIZE,
            Self::Deployed(_) => kind::DEPLOYED,
            Self::RemoveDeployed { .. } => kind::REMOVE_DEPLOYED,
            Self::RemoveCynoBeacon { .. } => kind::REMOVE_CYNO_BEACON,
            Self::DamageableEntityUpserted { .. } => kind::DAMAGEABLE_ENTITY_UPSERTED,
            Self::DamageableEntityRemoved { .. } => kind::DAMAGEABLE_ENTITY_REMOVED,
            Self::PlaceStructure(_) => kind::PLACE_STRUCTURE,
            Self::PlaceWormhole(_) => kind::PLACE_WORMHOLE,
            Self::RemoveWormhole { .. } => kind::REMOVE_WORMHOLE,
            Self::RemoveStructure { .. } => kind::REMOVE_STRUCTURE,
            Self::SetStructureState { .. } => kind::SET_STRUCTURE_STATE,
            Self::SetStructureMoonMiningState { .. } => kind::SET_STRUCTURE_MOON_MINING_STATE,
            Self::UpsertMoonChunk(_) => kind::UPSERT_MOON_CHUNK,
            Self::RemoveMoonChunk { .. } => kind::REMOVE_MOON_CHUNK,
            Self::StructureDamaged { .. } => kind::STRUCTURE_DAMAGED,
            Self::PlaceProbe(_) => kind::PLACE_PROBE,
            Self::RemoveProbe { .. } => kind::REMOVE_PROBE,
            Self::PlaceDisruptor(_) => kind::PLACE_DISRUPTOR,
            Self::PlaceAnalysisBeacon(_) => kind::PLACE_ANALYSIS_BEACON,
            Self::PlaceInhibitor(_) => kind::PLACE_INHIBITOR,
            Self::PlaceCynoBeacon(_) => kind::PLACE_CYNO_BEACON,
            Self::PlaceObservatory(_) => kind::PLACE_OBSERVATORY,
            Self::PlaceControlTower(_) => kind::PLACE_CONTROL_TOWER,
            Self::PlaceDeadspacePocket(_) => kind::PLACE_DEADSPACE_POCKET,
            Self::TractorWreck { .. } => kind::TRACTOR_WRECK,
            Self::RemoteDecloakPing { .. } => kind::REMOTE_DECLOAK_PING,
            Self::SetDisruptorActive { .. } => kind::SET_DISRUPTOR_ACTIVE,
            Self::TetherPolicy { .. } => kind::TETHER_POLICY,
            Self::TetherChanged { .. } => kind::TETHER_CHANGED,
            Self::ShipForceFieldHarmonic { .. } => kind::SHIP_FORCE_FIELD_HARMONIC,
            Self::SetAnalysisBeaconState { .. } => kind::SET_ANALYSIS_BEACON_STATE,
            Self::SetSlimField { .. } => kind::SET_SLIM_FIELD,
            Self::PlaceAccelerationGate(_) => kind::PLACE_ACCELERATION_GATE,
            Self::PlaceCapturePoint(_) => kind::PLACE_CAPTURE_POINT,
            Self::PlaceBattlefieldScoreboard(_) => kind::PLACE_BATTLEFIELD_SCOREBOARD,
        }
    }
}
