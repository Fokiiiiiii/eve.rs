use std::sync::{Arc, OnceLock};

use eve_destiny::Vec3;
use eve_marshal::{Descriptor, PackedColumn, PackedRow, Value, dbtype};

use crate::security;
use crate::ship::{DroneLink, NpcIdentity, Ship, ShipSpec};
use crate::wire::{filetime, id, int, list, optional_id, real, text, tuple, word};
use crate::world::{
    ARMOR_REINFORCE, ARMOR_VULNERABLE, Body, BodyKind, Detail, HULL_VULNERABLE, MERCENARY_DEN_GROUP,
    SKYHOOK_GROUP, SolarSystem, StructureStatus,
};

/// Dynamic fields read by client components and celestialCheckers.IsSelfDestructing.
const STRUCTURE_SLIM_FIELDS: [&str; 4] =
    ["component_activate", "component_reinforce", "selfDestructTime", "component_jumpBridge"];

type Entries = Vec<(&'static str, Value)>;

/// The orientations the reference hand-authors for two stations (observed in the live game); every other station has none.
const STATION_ROTATIONS: [(i64, [f64; 3]); 2] =
    [(60003760, [206.8031, 0.0, 0.0]), (60015249, [305.0, 0.0, 0.0])];

/// The orientation the reference authors for a station, if it has one.
pub fn station_rotation(station_id: i64) -> Option<[f64; 3]> {
    STATION_ROTATIONS.iter().find(|(id, _)| *id == station_id).map(|(_, angles)| *angles)
}

/// A rotation as the client reads it: whole angles are ints.
fn number(value: f64) -> Value {
    if value.fract() == 0.0 && value.abs() < 1e9 { int(value as i64) } else { real(value) }
}

fn rotation(angles: [f64; 3]) -> Value {
    tuple(angles.map(number))
}

/// What every slim item starts with.
fn identity(body: &Body) -> [(&'static str, Value); 6] {
    [
        ("itemID", id(body.id)),
        ("typeID", int(i64::from(body.type_id))),
        ("ownerID", id(body.owner_id)),
        ("name", crate::wire::slim_name(body.name.clone())),
        ("groupID", int(i64::from(body.group_id))),
        ("categoryID", int(i64::from(body.category_id))),
    ]
}

fn stargate_fields(system: &SolarSystem, body: &Body, entries: &mut Entries) {
    let Detail::Stargate {
        destination_system,
        destination_gate,
        destination_security,
        destination_faction,
        hazardous,
        facing,
        ..
    } = &body.detail
    else {
        return;
    };
    let stage = || list([int(0), int(1)]);
    let owner = |faction: Option<i64>| faction.map_or(Value::None, id);
    if let Some(graphic) = body.graphic_id {
        entries.push(("graphicID", id(graphic)));
    }
    entries.push(("nameID", Value::None));
    entries.push(("activationState", int(2)));
    entries.push(("poseID", int(0)));
    entries.push(("localCorruptionStageAndMaximum", stage()));
    entries.push(("destinationCorruptionStageAndMaximum", stage()));
    entries.push(("localSuppressionStageAndMaximum", stage()));
    entries.push(("destinationSuppressionStageAndMaximum", stage()));
    entries.push(("hasVolumetricDrifterCloud", int(0)));
    entries.push(("originSystemOwnerID", owner(system.faction_id)));
    entries.push(("destinationSystemOwnerID", owner(*destination_faction)));
    entries.push(("destinationSystemStatusIcons", list([text(security::icon_key(*destination_security))])));
    let warning = if *hazardous { text("stargate_travelwarning3.dds") } else { Value::None };
    entries.push(("destinationSystemWarning", warning.clone()));
    entries.push(("destinationSystemWarningIcon", warning));
    if let Some(angles) = facing {
        entries.push(("dunRotation", rotation(**angles)));
    }
    entries.push((
        "jumps",
        rowset(
            &["toCelestialID", "locationID"],
            [tuple([id(*destination_gate), id(i64::from(*destination_system))])],
        ),
    ));
}

/// An `eve.common.script.sys.rowset.Rowset` of plain lines.
pub fn rowset(columns: &[&'static str], lines: impl IntoIterator<Item = Value>) -> Value {
    let names = || list(columns.iter().map(|c| word(c)));
    Value::Object {
        name: Box::new(word("eve.common.script.sys.rowset.Rowset")),
        args: Box::new(crate::wire::dict([
            ("header", names()),
            ("columns", names()),
            ("RowClass", Value::Token("util.Row".into())),
            ("lines", list(lines)),
        ])),
    }
}

/// A body's slim object. Ordinary celestials have exactly the identity
/// fields, so their wire dictionary needs no intermediate heap vector.
pub(crate) fn body_object(system: &SolarSystem, body: &Body) -> Value {
    if matches!(body.kind, BodyKind::Planet | BodyKind::Moon | BodyKind::Belt | BodyKind::Star)
        && !matches!(&body.detail, Detail::AirObject { .. })
    {
        crate::wire::slim_object(identity(body))
    } else {
        crate::wire::slim_object(body_entries(system, body))
    }
}

/// The entries of a body's slim item, in the order the reference gives them.
pub fn body_entries(system: &SolarSystem, body: &Body) -> Entries {
    // Station and gate slims have a fixed field count plus known optional fields.
    // Allocate their final entry vector once instead of growing from six identity fields.
    let extra = match (body.kind, &body.detail) {
        (BodyKind::Station, detail) => Some(
            7 + usize::from(station_rotation(body.id).is_some())
                + if matches!(detail, Detail::AirObject { .. }) { 3 } else { 0 },
        ),
        (BodyKind::Stargate, Detail::Stargate { facing, .. }) => {
            Some(14 + usize::from(body.graphic_id.is_some()) + usize::from(facing.is_some()))
        }
        _ => None,
    };
    let mut entries = if let Some(extra) = extra {
        let mut entries = Vec::with_capacity(6 + extra);
        entries.extend(identity(body));
        entries
    } else {
        Vec::from(identity(body))
    };
    if let Detail::AirObject { object_id, rotation: angles, targetable, .. } = &body.detail {
        entries.push(("dunObjectID", int(i64::from(*object_id))));
        entries.push(("dunRotation", rotation(*angles)));
        entries.push(("isTargetable", Value::Bool(*targetable)));
    }
    match body.kind {
        BodyKind::Station => {
            let corporation = match body.detail {
                Detail::Station { corporation_id } => corporation_id,
                _ => body.owner_id,
            };
            entries.push(("corpID", id(corporation)));
            entries.push(("allianceID", optional_id(0)));
            entries.push(("warFactionID", optional_id(0)));
            entries.push(("online", int(1)));
            entries.push(("incapacitated", int(0)));
            entries.push(("activityLevel", Value::None));
            entries.push(("skinMaterialSetID", Value::None));
            if let Some(angles) = station_rotation(body.id) {
                entries.push(("dunRotation", rotation(angles)));
            }
        }
        BodyKind::Stargate => stargate_fields(system, body, &mut entries),
        BodyKind::Structure => structure_fields(body, &mut entries),
        BodyKind::MoonChunk => moon_chunk_fields(body, &mut entries),
        BodyKind::Wormhole => wormhole_fields(body, &mut entries),
        BodyKind::AbyssalConduit => {
            if let Detail::AbyssalConduit { is_open, .. } = &body.detail {
                entries.push(("isAbyssGateOpen", Value::Bool(*is_open)));
                entries.push(("animationState", int(if *is_open { 1 } else { 0 })));
            }
        }
        BodyKind::Planet
        | BodyKind::Moon
        | BodyKind::Belt
        | BodyKind::Star
        | BodyKind::AbyssalEnvironment
        | BodyKind::TournamentBeacon => {}
    }
    entries
}

/// A wormhole end's client-visible slim fields: destination class, nebula texture, remaining age and size, and allowed ship-mass category.
fn wormhole_fields(body: &Body, entries: &mut Entries) {
    let Detail::Wormhole {
        destination_class,
        nebula_type_id,
        wormhole_age,
        wormhole_size,
        max_ship_jump_mass_category,
        ..
    } = &body.detail
    else {
        return;
    };
    entries.push(("otherSolarSystemClass", int(i64::from(*destination_class))));
    entries.push(("nebulaType", int(i64::from(*nebula_type_id))));
    entries.push(("wormholeAge", int(i64::from(*wormhole_age))));
    entries.push(("wormholeSize", Value::Real(*wormhole_size)));
    entries.push(("maxShipJumpMass", int(i64::from(*max_ship_jump_mass_category))));
    // The wormhole graphic controller passes this to float(); class 25 is Triglavian space.
    entries.push(("isDestTriglavian", Value::Bool(*destination_class == 25)));
}

/// `(start, end, paused)`, its unanchoring time and whether it is repaired.
fn structure_fields(body: &Body, entries: &mut Entries) {
    let Detail::Structure {
        corporation_id,
        alliance_id,
        status,
        planet_id,
        modules,
        closest_moon_id,
        jump_bridge_destination,
        yaw,
        slim_fields,
    } = &body.detail
    else {
        return;
    };
    if body.type_id == crate::world::SKYHOOK_SILO_TYPE {
        // The orbital parent of a silo is the skyhook itself.
        entries.push(("parentID", id(*planet_id)));
        entries.push(("component_skyhookReagentSilo_skyhookID", id(*planet_id)));
        entries.push(("corpID", id(*corporation_id)));
        entries.push(("allianceID", optional_id(*alliance_id)));
        let link = slim_fields
            .get("component_linkWithShip")
            .map(crate::deployable::slim_value)
            .unwrap_or_else(|| tuple([Value::None, int(1), Value::None, Value::None]));
        entries.push(("component_linkWithShip", link));
        return;
    }
    if matches!(body.group_id, MERCENARY_DEN_GROUP | crate::world::MOBILE_DEPOT_GROUP) {
        // a deployable: it has an owner and the fields of its components, none of a structure
        entries.push(("corpID", id(*corporation_id)));
        entries.push(("allianceID", optional_id(*alliance_id)));
        push_slim_fields(slim_fields, entries);
        return;
    }
    if *planet_id > 0 {
        // a customs office: an orbital of its planet, at the level the client's office window reads (the spaceport model)
        entries.push(("planetID", id(*planet_id)));
        entries.push(("level", int(1)));
        if body.group_id == 1_025 {
            if status.state == crate::world::ARMOR_REINFORCE {
                entries.push(("orbitalState", int(12)));
                if let Some((_, end, _)) = status.timer {
                    entries.push(("orbitalTimestamp", filetime(end)));
                }
            } else {
                let orbital_state =
                    slim_fields.get("orbitalState").map_or(int(-4), crate::deployable::slim_value);
                entries.push(("orbitalState", orbital_state));
                if let Some(timestamp) = slim_fields.get("orbitalTimestamp") {
                    entries.push(("orbitalTimestamp", crate::deployable::slim_value(timestamp)));
                }
            }
        }
    }
    entries.push(("corpID", id(*corporation_id)));
    entries.push(("allianceID", optional_id(*alliance_id)));
    entries.push(("dunRotation", rotation([yaw.to_degrees(), 0.0, 0.0])));
    entries.push((
        "modules",
        list(modules.iter().map(|module| {
            tuple([id(module.item_id), int(i64::from(module.type_id)), int(i64::from(module.flag_id))])
        })),
    ));
    entries.push(("state", int(i64::from(status.state))));
    entries.push(("upkeepState", int(i64::from(status.upkeep_state))));
    let timer = match status.timer {
        Some((start, end, paused)) => {
            tuple([filetime(start), filetime(end), paused.map_or(Value::None, filetime)])
        }
        None => Value::None,
    };
    entries.push(("timer", timer));
    if status.state == crate::world::DEPLOY_VULNERABLE {
        entries.push((
            "deployTimes",
            status.deployment.map_or(Value::None, |(start, end)| tuple([filetime(start), filetime(end)])),
        ));
    }
    entries.push(("unanchoring", status.unanchoring.map_or(Value::None, filetime)));
    entries.push(("repairing", status.repairing.map_or(Value::None, Value::Bool)));
    if body.group_id == SKYHOOK_GROUP {
        skyhook_fields(status, entries);
    }
    push_slim_fields(slim_fields, entries);
    if body.group_id == 1_406 {
        entries.push(("closestMoonID", optional_id(*closest_moon_id)));
    }
    if body.group_id == 1_408 {
        entries.push(("targetSolarsystemID", optional_id(i64::from(*jump_bridge_destination))));
        if !slim_fields.contains_key("component_jumpBridge") {
            entries.push(("component_jumpBridge", int(0)));
        }
    }
}

/// The fields a skyhook's bracket reads: its state, its timer while the reinforcement runs, and what is left of its layers when that is known to be less
/// than all of them.
fn skyhook_fields(status: &StructureStatus, entries: &mut Entries) {
    entries.push(("skyhook_state", int(i64::from(status.state))));
    if let Some((start, end, paused)) = status.timer {
        entries.push((
            "skyhook_timer",
            tuple([filetime(start), filetime(end), paused.map_or(Value::None, filetime)]),
        ));
    }
    let left = match status.state {
        ARMOR_REINFORCE | ARMOR_VULNERABLE => Some([0.0, 1.0, 1.0]),
        HULL_VULNERABLE => Some([0.0, 0.0, 1.0]),
        _ => None,
    };
    entries.push(("skyhook_damage", left.map_or(Value::None, |layers| tuple(layers.map(Value::Real)))));
}

/// The fields the host set on a structure. A name the client does not read from a structure is not sent.
fn push_slim_fields(
    fields: &std::collections::BTreeMap<String, crate::link::SlimValue>,
    entries: &mut Entries,
) {
    for name in STRUCTURE_SLIM_FIELDS {
        if let Some(value) = fields.get(name) {
            entries.push((name, crate::deployable::slim_value(value)));
        }
    }
}

fn moon_chunk_fields(body: &Body, entries: &mut Entries) {
    if let Some(graphic_id) = body.graphic_id {
        entries.push(("graphicID", id(graphic_id)));
    }
}

pub fn ship_entries(ship: &Ship) -> Entries {
    ship_entries_keyed(ship, 0)
}

pub(crate) fn ship_dict(ship: &Ship) -> Value {
    Value::Dict(ship_entries_keyed(ship, 0))
}

pub(crate) fn ship_object(ship: &Ship) -> Value {
    Value::Object { name: Box::new(word("foo.SlimItem")), args: Box::new(ship_dict(ship)) }
}

pub(crate) fn ship_object_with(ship: &Ship, extra: Vec<(&'static str, Value)>) -> Value {
    let mut entries = ship_entries_keyed(ship, extra.len());
    entries.extend(extra.into_iter().map(|(key, value)| (word(key), value)));
    Value::Object { name: Box::new(word("foo.SlimItem")), args: Box::new(Value::Dict(entries)) }
}

fn ship_entries_keyed<K: From<&'static str>>(ship: &Ship, trailing: usize) -> Vec<(K, Value)> {
    let extra = usize::from(ship.turbo_shield.is_some()) + trailing;
    let mut entries = match &ship.npc {
        Some(NpcIdentity { drone: Some(link), .. }) => drone_entries(&ship.spec, link, extra),
        Some(npc) if !npc.hull => npc_ship_entries(&ship.spec, npc, ship.direction, extra),
        _ => pilot_ship_entries(ship, extra),
    };
    if let Some(shield) = ship.turbo_shield {
        entries.push(("component_turboshield".into(), int(shield.mode())));
    }
    entries
}

/// The entries of the slim item of a drone, in the order the reference gives them (`oracle/fixtures/scenarios/drone_flight.json`): its type's name, the graphic and what it is doing.
fn drone_entries<K: From<&'static str>>(spec: &ShipSpec, link: &DroneLink, extra: usize) -> Vec<(K, Value)> {
    let mut entries = Vec::with_capacity(11 + usize::from(link.squadron.is_some()) + extra);
    entries.extend([
        ("itemID".into(), id(spec.ship_id)),
        ("typeID".into(), int(i64::from(spec.type_id))),
        ("ownerID".into(), int(spec.owner_id)),
        ("name".into(), crate::wire::slim_name(spec.name.clone())),
        ("groupID".into(), int(i64::from(spec.group_id))),
        ("categoryID".into(), int(i64::from(spec.category_id))),
        ("graphicID".into(), int(i64::from(link.graphic_id))),
        ("corpID".into(), int(i64::from(spec.corporation_id))),
        ("allianceID".into(), int(i64::from(spec.alliance_id))),
        ("warFactionID".into(), int(i64::from(spec.war_faction_id))),
        ("activityState".into(), int(i64::from(link.activity))),
    ]);
    if let Some(squadron) = &link.squadron {
        entries.push(("fighter.squadronSize".into(), int(i64::from(squadron.told_size))));
    }
    entries
}

/// The entries of the slim item of an NPC's ship, in the order the reference gives them (`oracle/fixtures/scenarios/jump.json`).
fn npc_ship_entries<K: From<&'static str>>(
    spec: &ShipSpec,
    npc: &NpcIdentity,
    direction: Vec3,
    extra: usize,
) -> Vec<(K, Value)> {
    if spec.group_id == crate::pochven_population::EMPIRE_SENTRY_GROUP_ID
        && npc.hostile_response_threshold == -11
        && npc.friendly_response_threshold == -11
    {
        let forward = crate::motion::unit(direction).unwrap_or(Vec3::new(1.0, 0.0, 0.0));
        let yaw = forward.x.atan2(forward.z).to_degrees();
        let pitch = -forward.y.clamp(-1.0, 1.0).asin().to_degrees();
        let mut entries = Vec::with_capacity(8 + extra);
        entries.extend([
            ("itemID".into(), id(spec.ship_id)),
            ("typeID".into(), int(i64::from(spec.type_id))),
            ("ownerID".into(), id(spec.owner_id)),
            ("groupID".into(), int(i64::from(spec.group_id))),
            ("categoryID".into(), int(i64::from(spec.category_id))),
            ("dunRotation".into(), rotation([yaw, pitch, 0.0])),
            ("hostile_response_threshold".into(), int(npc.hostile_response_threshold)),
            ("friendly_response_threshold".into(), int(npc.friendly_response_threshold)),
        ]);
        return entries;
    }

    let modules = spec
        .modules
        .iter()
        .map(|m| tuple([id(m.item_id), int(i64::from(m.type_id)), int(i64::from(m.flag))]));
    let mut entries = Vec::with_capacity(16 + extra);
    entries.extend([
        ("itemID".into(), id(spec.ship_id)),
        ("typeID".into(), int(i64::from(spec.type_id))),
        ("ownerID".into(), id(spec.owner_id)),
        ("groupID".into(), int(i64::from(spec.group_id))),
        ("categoryID".into(), int(i64::from(spec.category_id))),
        ("corpID".into(), id(i64::from(spec.corporation_id))),
        ("allianceID".into(), optional_id(i64::from(spec.alliance_id))),
        ("warFactionID".into(), optional_id(i64::from(spec.war_faction_id))),
        ("charID".into(), id(spec.character_id)),
        ("kills".into(), int(0)),
        ("skinMaterialSetID".into(), Value::None),
        ("modules".into(), list(modules)),
        ("securityStatus".into(), number(spec.security_status)),
        ("bounty".into(), int(0)),
        ("hostile_response_threshold".into(), int(npc.hostile_response_threshold)),
        ("friendly_response_threshold".into(), int(npc.friendly_response_threshold)),
    ]);
    entries
}

/// The entries of the slim item of a player's ship.
fn pilot_ship_entries<K: From<&'static str>>(ship: &Ship, extra: usize) -> Vec<(K, Value)> {
    let spec = &ship.spec;
    // Reference-spawned NPC hulls keep a numeric charID even when nobody flies them.
    let character_id =
        if ship.npc.is_some() { id(spec.character_id) } else { optional_id(spec.character_id) };
    let modules = spec
        .modules
        .iter()
        .map(|m| tuple([id(m.item_id), int(i64::from(m.type_id)), int(i64::from(m.flag))]));
    let extra = extra
        + usize::from(!spec.compression_facilities.is_empty())
        + usize::from(ship.logos.is_some())
        + usize::from(spec.stance.is_some());
    let mut entries = Vec::with_capacity(15 + extra);
    entries.extend([
        ("itemID".into(), id(spec.ship_id)),
        ("typeID".into(), int(i64::from(spec.type_id))),
        ("ownerID".into(), id(spec.owner_id)),
        ("name".into(), crate::wire::slim_name(spec.name.clone())),
        ("groupID".into(), int(i64::from(spec.group_id))),
        ("categoryID".into(), int(i64::from(spec.category_id))),
        ("corpID".into(), id(i64::from(spec.corporation_id))),
        ("allianceID".into(), optional_id(i64::from(spec.alliance_id))),
        ("warFactionID".into(), optional_id(i64::from(spec.war_faction_id))),
        ("charID".into(), character_id),
        ("kills".into(), int(ship.kills)),
        ("skinMaterialSetID".into(), Value::None),
        ("modules".into(), list(modules)),
        ("securityStatus".into(), number(spec.security_status)),
        ("bounty".into(), int(0)),
    ]);
    if !spec.compression_facilities.is_empty() {
        let facilities = spec
            .compression_facilities
            .iter()
            .map(|&(type_list, range)| (int(i64::from(type_list)), int(i64::from(range))));
        entries.push(("compression_facility_typelists".into(), Value::Dict(facilities.collect())));
    }
    if let Some(logos) = &ship.logos {
        entries.push(("cosmeticsItems".into(), list(logos.iter().copied().map(int))));
    }
    if let Some(stance) = spec.stance {
        // the stance a ship has, as the client reads it: (old stance, when it switched as a FILETIME, new stance); a ship with none has no field
        entries.push((
            "shipStance".into(),
            tuple([
                int(i64::from(stance.old_stance)),
                filetime(stance.switched_at),
                int(i64::from(stance.stance)),
            ]),
        ));
    }
    entries
}

/// The system's own item, a row of the client's item table (`solItem` of a `SetState`).
pub fn system_row(system: &SolarSystem) -> Value {
    static DESCRIPTOR: OnceLock<Arc<Descriptor>> = OnceLock::new();
    let descriptor = DESCRIPTOR.get_or_init(system_row_descriptor);
    Value::PackedRow(Box::new(PackedRow {
        descriptor: Arc::clone(descriptor),
        values: vec![
            Value::Long(i64::from(system.id)),
            int(5),
            int(1),
            Value::Long(i64::from(system.constellation_id)),
            int(0),
            Value::Bool(false),
            int(1),
            int(-1),
            int(5),
            int(2),
            text(""),
        ],
        rle: None,
    }))
}

/// The solItem schema is independent of the system and can share its layout
/// across scenes and sessions, while encoding the header in each context.
fn system_row_descriptor() -> Arc<Descriptor> {
    const COLUMNS: [(&str, i64); 11] = [
        ("itemID", dbtype::I8),
        ("typeID", dbtype::I4),
        ("ownerID", dbtype::I4),
        ("locationID", dbtype::I8),
        ("flagID", dbtype::I2),
        ("contraband", dbtype::BOOL),
        ("singleton", dbtype::I2),
        ("quantity", dbtype::I4),
        ("groupID", dbtype::I4),
        ("categoryID", dbtype::I4),
        ("customInfo", dbtype::STR),
    ];
    let header = Value::ObjectEx {
        kind: eve_marshal::ObjectExKind::Ex1,
        header: Box::new(tuple([
            Value::Token("blue.DBRowDescriptor".into()),
            tuple([tuple(COLUMNS.iter().map(|(name, code)| tuple([word(name), int(*code)])))]),
        ])),
        list: Vec::new(),
        dict: Vec::new(),
    };
    let columns = COLUMNS
        .iter()
        .map(|(name, code)| PackedColumn { name: (*name).to_string(), db_type: *code })
        .collect();
    Descriptor::new_uncached(header, columns)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::scene::tests::spec;
    use eve_destiny::Vec3;

    fn ship_of(identity: NpcIdentity) -> Ship {
        let mut ship = spec();
        ship.ship_id = 4_200_000_000_000_000;
        ship.character_id = 0;
        ship.owner_id = 0;
        ship.corporation_id = 0;
        ship.name = "Ibis".to_string();
        ship.modules.clear();
        Ship::new(ship, Vec3::ZERO, Vec3::ZERO, Vec3::new(1.0, 0.0, 0.0), 0.0, crate::ship::Course::Stop, 0)
            .as_npc(identity)
    }

    /// The hull `/deathtest` spawned in `oracle/fixtures/scenarios/death.json`: a player's ship's slim item, with the ship's name and nobody's ids.
    #[test]
    fn a_hull_nobody_flies_has_the_slim_item_of_a_players_ship_as_the_reference_gave_it() {
        let entries = ship_entries(&ship_of(NpcIdentity { hull: true, ..NpcIdentity::default() }));
        let names: Vec<&str> = entries.iter().map(|(name, _)| *name).collect();
        assert_eq!(
            names,
            [
                "itemID",
                "typeID",
                "ownerID",
                "name",
                "groupID",
                "categoryID",
                "corpID",
                "allianceID",
                "warFactionID",
                "charID",
                "kills",
                "skinMaterialSetID",
                "modules",
                "securityStatus",
                "bounty"
            ]
        );
        let value = |key: &str| entries.iter().find(|(name, _)| *name == key).unwrap().1.clone();
        assert_eq!(value("itemID"), id(4_200_000_000_000_000));
        assert_eq!((value("ownerID"), value("corpID"), value("charID")), (id(0), id(0), id(0)));
        assert_eq!(value("name"), crate::wire::slim_name("Ibis"));
        assert_eq!(value("modules"), list([]));
    }

    #[test]
    fn an_npc_that_is_not_a_hull_keeps_its_slim_item_without_a_name_and_with_the_limits_of_its_reactions() {
        let entries = ship_entries(&ship_of(NpcIdentity::default()));
        let names: Vec<&str> = entries.iter().map(|(name, _)| *name).collect();
        assert!(!names.contains(&"name"));
        assert_eq!(&names[names.len() - 2..], ["hostile_response_threshold", "friendly_response_threshold"]);
    }

    #[test]
    fn an_empire_sentry_has_the_v24_bracket_thresholds_and_layout_rotation() {
        let identity = NpcIdentity { friendly_response_threshold: -11, ..NpcIdentity::default() };
        let mut ship = ship_of(identity);
        ship.spec.type_id = 3_740;
        ship.spec.group_id = crate::pochven_population::EMPIRE_SENTRY_GROUP_ID;
        ship.spec.category_id = 11;
        ship.spec.owner_id = 500_001;
        ship.direction = Vec3::new(-std::f64::consts::FRAC_1_SQRT_2, std::f64::consts::FRAC_1_SQRT_2, 0.0);

        let entries = ship_entries(&ship);
        let names: Vec<&str> = entries.iter().map(|(name, _)| *name).collect();
        assert_eq!(
            names,
            [
                "itemID",
                "typeID",
                "ownerID",
                "groupID",
                "categoryID",
                "dunRotation",
                "hostile_response_threshold",
                "friendly_response_threshold",
            ]
        );
        let value = |key: &str| entries.iter().find(|(name, _)| *name == key).unwrap().1.clone();
        assert_eq!(value("hostile_response_threshold"), int(-11));
        assert_eq!(value("friendly_response_threshold"), int(-11));
        let Value::Tuple(rotation) = value("dunRotation") else { panic!("sentry rotation is a tuple") };
        assert_eq!(rotation[0], int(-90));
        assert!(matches!(&rotation[1], Value::Real(pitch) if (*pitch + 45.0).abs() < 1e-8));
        assert_eq!(rotation[2], int(0));
    }

    #[test]
    fn direct_ship_wire_entries_match_named_entries_for_each_ship_kind() {
        use crate::ship::{CompanionKind, ShipStance, Squadron, TurboShield};

        let hull = ship_of(NpcIdentity { hull: true, ..NpcIdentity::default() });
        let mut player = hull.clone();
        player.npc = None;
        player.spec.compression_facilities = vec![(7, 10_000)];
        player.logos = Some(vec![11, 13]);
        player.spec.stance = Some(ShipStance { old_stance: 1, switched_at: 100_000, stance: 2 });
        player.turbo_shield = Some(TurboShield::Resistive);

        let npc = ship_of(NpcIdentity::default());
        let mut sentry = ship_of(NpcIdentity {
            hostile_response_threshold: -11,
            friendly_response_threshold: -11,
            ..NpcIdentity::default()
        });
        sentry.spec.group_id = crate::pochven_population::EMPIRE_SENTRY_GROUP_ID;

        let mut companions = Vec::new();
        for (kind, squadron) in [
            (CompanionKind::Drone, None),
            (CompanionKind::Fighter, Some(Squadron { members_max: 5, told_size: 4 })),
        ] {
            companions.push(ship_of(NpcIdentity {
                drone: Some(DroneLink {
                    controller: 1,
                    owner_character_id: 2,
                    launched_from_ship_id: 3,
                    controller_ship_id: 3,
                    graphic_id: 7,
                    orbit_distance: 100.0,
                    cruise_fraction: 0.5,
                    activity: 1,
                    kind,
                    squadron,
                }),
                ..NpcIdentity::default()
            }));
        }
        for ship in [hull, player, npc, sentry].into_iter().chain(companions) {
            let expected = crate::wire::slim_object(ship_entries(&ship));
            let actual = ship_object(&ship);
            assert_eq!(actual, expected);
            assert_eq!(eve_marshal::encode(&actual).unwrap(), eve_marshal::encode(&expected).unwrap());
            assert_eq!(ship_dict(&ship), crate::wire::dict(ship_entries(&ship)));
            let extra = vec![("dotHpPercentageApplied", real(0.25)), ("name", word("override"))];
            let mut named = ship_entries(&ship);
            named.extend(extra.clone());
            let expected = crate::wire::slim_object(named);
            let actual = ship_object_with(&ship, extra);
            assert_eq!(eve_marshal::encode(&actual).unwrap(), eve_marshal::encode(&expected).unwrap());
        }
    }

    #[test]
    fn direct_body_objects_preserve_the_entry_wire_order_and_optional_fields() {
        let system = SolarSystem {
            id: 30000142,
            name: "Jita".into(),
            constellation_id: 20000020,
            region_id: 10000002,
            faction_id: None,
            security: 0.9,
            bodies: Vec::new(),
        };
        for kind in [
            BodyKind::Planet,
            BodyKind::Moon,
            BodyKind::Belt,
            BodyKind::Star,
            BodyKind::Station,
            BodyKind::Stargate,
            BodyKind::Structure,
            BodyKind::Wormhole,
            BodyKind::MoonChunk,
            BodyKind::TournamentBeacon,
            BodyKind::AbyssalConduit,
            BodyKind::AbyssalEnvironment,
        ] {
            for detail in [
                Detail::None,
                Detail::AirObject {
                    object_id: 7,
                    rotation: [10.0, 1.5, 0.0],
                    direction: Vec3::ZERO,
                    targetable: true,
                },
            ] {
                let body = Body {
                    id: 3_000_000_000,
                    type_id: 11,
                    group_id: 12,
                    category_id: 2,
                    owner_id: 1,
                    name: "Jita IV — 月".into(),
                    kind,
                    position: Vec3::ZERO,
                    radius: 1.0,
                    graphic_id: Some(17),
                    detail,
                };
                let expected = crate::wire::slim_object(body_entries(&system, &body));
                let actual = body_object(&system, &body);
                assert_eq!(actual, expected);
                assert_eq!(eve_marshal::encode(&actual).unwrap(), eve_marshal::encode(&expected).unwrap());
            }
        }
    }

    #[test]
    fn station_and_gate_entries_reserve_exactly_and_preserve_optional_values() {
        let system = crate::scene::tests::system();
        let mut body = system.bodies[0].clone();
        body.name = "Testing — 月".into();
        let base = |body: &Body| {
            vec![
                ("itemID", id(body.id)),
                ("typeID", int(i64::from(body.type_id))),
                ("ownerID", id(body.owner_id)),
                ("name", crate::wire::slim_name(body.name.clone())),
                ("groupID", int(i64::from(body.group_id))),
                ("categoryID", int(i64::from(body.category_id))),
            ]
        };
        let verify = |body: &Body, expected: Entries, exact: bool| {
            let actual = body_entries(&system, body);
            if exact {
                assert_eq!(actual.capacity(), expected.len());
            }
            assert_eq!(actual, expected);
            assert_eq!(
                eve_marshal::encode(&body_object(&system, body)).unwrap(),
                eve_marshal::encode(&crate::wire::slim_object(expected)).unwrap()
            );
        };
        let air = Detail::AirObject {
            object_id: 7,
            rotation: [10.0, 1.5, 0.0],
            direction: Vec3::ZERO,
            targetable: true,
        };
        let air_entries = || {
            [
                ("dunObjectID", int(7)),
                ("dunRotation", tuple([int(10), real(1.5), int(0)])),
                ("isTargetable", Value::Bool(true)),
            ]
        };
        for (station_id, rotation) in [(60_000_001, false), (60_003_760, true)] {
            body.id = station_id;
            body.kind = BodyKind::Station;
            for detail in [Detail::Station { corporation_id: 123 }, Detail::None, air.clone()] {
                let is_air = matches!(detail, Detail::AirObject { .. });
                let corporation = match &detail {
                    Detail::Station { corporation_id } => *corporation_id,
                    _ => body.owner_id,
                };
                body.detail = detail;
                let mut expected = base(&body);
                if is_air {
                    expected.extend(air_entries());
                }
                expected.extend([
                    ("corpID", id(corporation)),
                    ("allianceID", Value::None),
                    ("warFactionID", Value::None),
                    ("online", int(1)),
                    ("incapacitated", int(0)),
                    ("activityLevel", Value::None),
                    ("skinMaterialSetID", Value::None),
                ]);
                if rotation {
                    expected.push(("dunRotation", tuple([real(206.8031), int(0), int(0)])));
                }
                verify(&body, expected, true);
            }
        }

        body.id = 50_000_001;
        body.kind = BodyKind::Stargate;
        for graphic_id in [None, Some(17)] {
            for facing in [false, true] {
                for hazardous in [false, true] {
                    body.graphic_id = graphic_id;
                    body.detail = Detail::Stargate {
                        destination_system: 30_000_017,
                        destination_gate: 50_001_000,
                        destination_name: "Testing II".into(),
                        destination_security: 0.5,
                        destination_faction: Some(123),
                        hazardous,
                        facing: facing.then(|| Box::new([10.0, 1.5, 0.0])),
                        heading: None,
                    };
                    let mut expected = base(&body);
                    if let Some(graphic) = graphic_id {
                        expected.push(("graphicID", id(graphic)));
                    }
                    let stage = || list([int(0), int(1)]);
                    let warning = if hazardous { text("stargate_travelwarning3.dds") } else { Value::None };
                    expected.extend([
                        ("nameID", Value::None),
                        ("activationState", int(2)),
                        ("poseID", int(0)),
                        ("localCorruptionStageAndMaximum", stage()),
                        ("destinationCorruptionStageAndMaximum", stage()),
                        ("localSuppressionStageAndMaximum", stage()),
                        ("destinationSuppressionStageAndMaximum", stage()),
                        ("hasVolumetricDrifterCloud", int(0)),
                        ("originSystemOwnerID", Value::None),
                        ("destinationSystemOwnerID", id(123)),
                        ("destinationSystemStatusIcons", list([text("SEC_0_5")])),
                        ("destinationSystemWarning", warning.clone()),
                        ("destinationSystemWarningIcon", warning),
                    ]);
                    if facing {
                        expected.push(("dunRotation", tuple([int(10), real(1.5), int(0)])));
                    }
                    expected.push((
                        "jumps",
                        rowset(&["toCelestialID", "locationID"], [tuple([id(50_001_000), id(30_000_017)])]),
                    ));
                    verify(&body, expected, true);
                }
            }
        }

        // Missing/mismatched gate detail must retain the existing fallback fields.
        body.detail = Detail::None;
        verify(&body, base(&body), false);
        body.detail = air;
        let mut expected = base(&body);
        expected.extend(air_entries());
        verify(&body, expected, false);
    }

    #[test]
    fn system_rows_share_schema_but_keep_their_own_values() {
        let mut system = SolarSystem {
            id: 30000142,
            name: "Jita".to_string(),
            constellation_id: 20000020,
            region_id: 10000002,
            faction_id: None,
            security: 0.9,
            bodies: Vec::new(),
        };
        let first = system_row(&system);
        system.id = 30000143;
        system.constellation_id = 20000021;
        let second = system_row(&system);
        let (Value::PackedRow(first_row), Value::PackedRow(second_row)) = (&first, &second) else {
            panic!("systems are packed rows");
        };
        assert!(Arc::ptr_eq(&first_row.descriptor, &second_row.descriptor));
        assert_eq!(first_row.values[0], Value::Long(30000142));
        assert_eq!(first_row.values[3], Value::Long(20000020));
        assert_eq!(second_row.values[0], Value::Long(30000143));
        assert_eq!(second_row.values[3], Value::Long(20000021));
        for row in [first_row, second_row] {
            let independent = Value::PackedRow(Box::new(PackedRow::new(
                Descriptor::new(row.descriptor.header.clone(), row.descriptor.columns.clone()),
                row.values.clone(),
            )));
            assert_eq!(
                eve_marshal::encode(&Value::PackedRow(row.clone())).unwrap(),
                eve_marshal::encode(&independent).unwrap()
            );
        }
    }

    #[test]
    fn a_system_row_has_its_columns_in_order_with_the_system_values() {
        let system = SolarSystem {
            id: 30000142,
            name: "Jita".to_string(),
            constellation_id: 20000020,
            region_id: 10000002,
            faction_id: None,
            security: 0.9,
            bodies: Vec::new(),
        };
        let Value::PackedRow(row) = system_row(&system) else { panic!("a system is a packed row") };
        let names: Vec<&str> = row.descriptor.columns.iter().map(|column| column.name.as_str()).collect();
        assert_eq!(
            names,
            [
                "itemID",
                "typeID",
                "ownerID",
                "locationID",
                "flagID",
                "contraband",
                "singleton",
                "quantity",
                "groupID",
                "categoryID",
                "customInfo"
            ]
        );
        assert_eq!(
            row.descriptor.columns.iter().map(|column| column.db_type).collect::<Vec<_>>(),
            [
                dbtype::I8,
                dbtype::I4,
                dbtype::I4,
                dbtype::I8,
                dbtype::I2,
                dbtype::BOOL,
                dbtype::I2,
                dbtype::I4,
                dbtype::I4,
                dbtype::I4,
                dbtype::STR
            ]
        );
        assert_eq!(
            row.values,
            vec![
                Value::Long(30000142),
                int(5),
                int(1),
                Value::Long(20000020),
                int(0),
                Value::Bool(false),
                int(1),
                int(-1),
                int(5),
                int(2),
                text("")
            ]
        );
    }
}
