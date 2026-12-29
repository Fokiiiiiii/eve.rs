//! The destiny stream's payloads: the state buffer, `AddBalls2`, `SetState`, and the actions a command is answered with.
use std::borrow::Borrow;

use eve_destiny::{BallEntity, BallError, encode_entity_ball_into};
use eve_marshal::Value;

use crate::health::DamageState;
use crate::ship::Ship;
use crate::slim;
use crate::wire::{filetime, id, int, key_val, list, real, slim_object, text, tuple, word};
use crate::world::{BodyKind, Detail, SolarSystem};
use crate::wreck::{DESTRUCTION_EFFECT_EXPLOSION, Wreck};

/// The kind byte of a state buffer: 0 for `SetState`, 1 for `AddBalls2`.
const SET_STATE: u8 = 0;
const ADD_BALLS: u8 = 1;

/// The shield fraction, its recharge and armor and structure fractions of something that can be hurt: `((shield, tau, time), armor, structure)`.
pub fn damage_state(state: &DamageState, now: i64) -> Value {
    tuple([
        tuple([real(state.shield), real(state.shield_tau_ms), filetime(now)]),
        real(state.armor),
        real(state.structure),
    ])
}

/// A station always answers with the same recharge, whatever it is.
pub(crate) const STATION_SHIELD_TAU_MS: f64 = 110_000.0;

fn state_header(kind: u8, stamp: u32) -> Vec<u8> {
    let mut bytes = Vec::with_capacity(5);
    bytes.push(kind);
    bytes.extend_from_slice(&stamp.to_le_bytes());
    bytes
}

fn append_state_balls<B: Borrow<BallEntity>>(
    bytes: &mut Vec<u8>,
    balls: impl IntoIterator<Item = B>,
) -> Result<(), BallError> {
    balls.into_iter().try_for_each(|ball| encode_entity_ball_into(ball.borrow(), bytes))
}

fn state_buffer<B: Borrow<BallEntity>>(
    kind: u8,
    stamp: u32,
    balls: impl IntoIterator<Item = B>,
) -> Result<Value, BallError> {
    let mut bytes = state_header(kind, stamp);
    append_state_balls(&mut bytes, balls)?;
    Ok(Value::Buffer(bytes.into()))
}

/// The state buffer of an `AddBalls2` for these balls (the missile that is fired has no slim item of a ship, so it builds its own update).
pub fn add_balls_buffer(stamp: u32, balls: &[BallEntity]) -> Result<Value, BallError> {
    state_buffer(ADD_BALLS, stamp, balls)
}

/// One action of a `DoDestinyUpdate`: what happened at a stamp, `(stamp, (name, args))`.
pub fn action(stamp: u32, name: &'static str, args: impl IntoIterator<Item = Value>) -> Value {
    tuple([id(i64::from(stamp)), tuple([word(name), tuple(args)])])
}

/// The arguments of a `DoDestinyUpdate` notification: the actions and whether the client should wait for them.
pub fn destiny_update(actions: impl IntoIterator<Item = Value>, wait: bool) -> Vec<Value> {
    vec![list(actions), Value::Bool(wait)]
}

/// The ship's slim item as a plain dictionary (what `AddBalls2` carries).
fn ship_dict(ship: &Ship) -> Value {
    Value::Dict(slim::ship_entries(ship).into_iter().map(|(k, v)| (word(k), v)).collect())
}

/// `AddBalls2` for the ship alone: the buffer with its ball, and the slim item with the damage state.
pub fn add_ship(stamp: u32, ship: &Ship, now: i64) -> Result<Value, BallError> {
    add_ships(stamp, &[ship], now)
}

/// `AddBalls2` for several ships: the buffer with their balls, and their slim items with the damage state of each, in the order given.
pub fn add_ships(stamp: u32, ships: &[&Ship], now: i64) -> Result<Value, BallError> {
    let buffer = state_buffer(ADD_BALLS, stamp, ships.iter().map(|ship| ship.ball()))?;
    let extras =
        ships.iter().map(|ship| tuple([ship_dict(ship), damage_state(&ship.health.state_at(now), now)]));
    Ok(action(stamp, "AddBalls2", [tuple([buffer, list(extras)])]))
}

/// What the client is told of a wreck's damage: nothing to hurt, so no shield, no armor, a whole hull.
fn wreck_damage_state(now: i64) -> Value {
    damage_state(&DamageState { shield: 0.0, shield_tau_ms: 0.0, armor: 0.0, structure: 1.0 }, now)
}

/// `AddBalls2` for a wreck: the buffer with its ball, and its slim item with the damage state.
pub fn add_wreck(stamp: u32, wreck: &Wreck, now: i64) -> Result<Value, BallError> {
    let buffer = state_buffer(ADD_BALLS, stamp, &[wreck.ball()])?;
    // as a ship's, the slim item of an `AddBalls2` is a plain dictionary (a `SetState` sends objects)
    let slim = Value::Dict(wreck.slim_entries().into_iter().map(|(k, v)| (word(k), v)).collect());
    Ok(action(stamp, "AddBalls2", [tuple([buffer, list([tuple([slim, wreck_damage_state(now)])])])]))
}

/// `AddBalls2` for the public Abyssal trace: a dynamic non-damageable ball and its plain Slim dictionary.
pub fn add_abyssal_trace(stamp: u32, trace: &crate::link::AbyssalTrace) -> Result<Value, BallError> {
    let vector = |v: [f64; 3]| eve_destiny::Vec3::new(v[0], v[1], v[2]);
    let ball = BallEntity {
        item_id: eve_destiny::IdRef::Valid(trace.item_id),
        radius: trace.radius,
        position: vector(trace.position),
        velocity: vector(trace.velocity),
        direction: vector(trace.direction),
        target_point: trace.target_point.map(vector),
        speed_fraction: trace.speed_fraction,
        owner_positive: trace.owner_id > 0,
        ..BallEntity::default()
    };
    let buffer = state_buffer(ADD_BALLS, stamp, &[ball])?;
    let slim = Value::Dict(
        [
            (word("itemID"), id(trace.item_id)),
            (word("typeID"), int(i64::from(trace.type_id))),
            (word("ownerID"), id(trace.owner_id)),
            (word("groupID"), int(i64::from(trace.group_id))),
            (word("categoryID"), int(i64::from(trace.category_id))),
            (word("activationState"), int(0)),
            (word("abyssFilamentTypeID"), int(i64::from(trace.filament_type_id))),
            (word("gameModeID"), int(i64::from(trace.game_mode_id))),
        ]
        .into(),
    );
    Ok(action(stamp, "AddBalls2", [tuple([buffer, list([slim])])]))
}

/// `AddBalls2` for a structure body of the system (the body at `index`): its ball, and its slim item with the damage state.
pub fn add_structure(stamp: u32, system: &SolarSystem, index: usize, now: i64) -> Result<Value, BallError> {
    add_structure_with_health(stamp, system, index, now, DamageState::whole(STATION_SHIELD_TAU_MS))
}

pub(crate) fn add_structure_with_health(
    stamp: u32,
    system: &SolarSystem,
    index: usize,
    now: i64,
    state: DamageState,
) -> Result<Value, BallError> {
    let buffer = state_buffer(ADD_BALLS, stamp, &[rigid_ball(system, index)])?;
    let slim = Value::Dict(
        slim::body_entries(system, &system.bodies[index]).into_iter().map(|(k, v)| (word(k), v)).collect(),
    );
    let damage = damage_state(&state, now);
    Ok(action(stamp, "AddBalls2", [tuple([buffer, list([tuple([slim, damage])])])]))
}

/// `AddBalls2` for each structure of the system (the customs offices too): a pilot who comes in is told them as balls, since a structure placed while
/// nobody was in the system was told to nobody.
pub fn add_structures(stamp: u32, system: &SolarSystem, now: i64) -> Vec<Value> {
    (0..system.bodies.len())
        .filter(|&index| system.bodies[index].kind == BodyKind::Structure)
        .filter_map(|index| add_structure(stamp, system, index, now).ok())
        .collect()
}

/// `AddBalls2` for one static Abyssal conduit: its rigid ball and non-damageable slim item.
pub fn add_abyssal_scene_object(stamp: u32, system: &SolarSystem, index: usize) -> Result<Value, BallError> {
    let body = &system.bodies[index];
    let buffer = state_buffer(ADD_BALLS, stamp, &[rigid_ball(system, index)])?;
    let slim = Value::Dict(
        slim::body_entries(system, body).into_iter().map(|(key, value)| (word(key), value)).collect(),
    );
    Ok(action(stamp, "AddBalls2", [tuple([buffer, list([slim])])]))
}

/// All static Abyssal conduits in a private scene, in stable body order.
pub fn add_abyssal_scene_objects(stamp: u32, system: &SolarSystem) -> Result<Vec<Value>, BallError> {
    (0..system.bodies.len())
        .filter(|&index| {
            matches!(
                system.bodies[index].kind,
                BodyKind::AbyssalConduit | BodyKind::AbyssalEnvironment | BodyKind::TournamentBeacon
            )
        })
        .map(|index| add_abyssal_scene_object(stamp, system, index))
        .collect()
}

/// A moon chunk's non-damageable ball and its drill effect. The ball is sent first so `MultiEffect` can resolve its target.
pub fn add_moon_chunk(stamp: u32, system: &SolarSystem, index: usize) -> Result<Vec<Value>, BallError> {
    let body = &system.bodies[index];
    if body.kind != BodyKind::MoonChunk {
        return Ok(Vec::new());
    }
    let buffer = state_buffer(ADD_BALLS, stamp, &[rigid_ball(system, index)])?;
    let slim = Value::Dict(
        slim::body_entries(system, body).into_iter().map(|(key, value)| (word(key), value)).collect(),
    );
    let ball = action(stamp, "AddBalls2", [tuple([buffer, list([slim])])]);
    let mut actions = vec![ball];
    if let Some(effect) = moon_chunk_effect(stamp, body) {
        actions.push(effect);
    }
    Ok(actions)
}

/// `OnSpecialFX` for the refinery's Standup Moon Drill. `effectStarted` is the sim FILETIME when this phase began.
pub fn moon_chunk_effect(stamp: u32, body: &crate::world::Body) -> Option<Value> {
    let Detail::MoonChunk {
        source_structure_id,
        module_id,
        module_type_id,
        moon_id,
        phase,
        phase_started_filetime,
    } = &body.detail
    else {
        return None;
    };
    if *module_id <= 0 || *module_type_id <= 0 {
        return None;
    }
    Some(action(
        stamp,
        "OnSpecialFX",
        [
            id(*source_structure_id),
            id(*module_id),
            int(i64::from(*module_type_id)),
            id(body.id),
            Value::None,
            text("effects.MultiEffect"),
            int(0),
            int(1),
            int(1),
            int(-1),
            Value::None,
            Value::None,
            int(0),
            Value::Dict(vec![
                (word("phase"), text(phase.clone())),
                (word("moonID"), id(*moon_id)),
                (word("effectStarted"), filetime(*phase_started_filetime)),
                (word("sequence"), text("moon_mining")),
                (
                    word("triggers"),
                    list([text("moduleID"), text("moonID"), text("shipID"), text("targetID")]),
                ),
            ]),
        ],
    ))
}

/// Replays every persisted moon chunk to a pilot who enters a loaded system.
pub fn add_moon_chunks(stamp: u32, system: &SolarSystem) -> Vec<Value> {
    system
        .bodies
        .iter()
        .enumerate()
        .filter(|(_, body)| body.kind == BodyKind::MoonChunk)
        .filter_map(|(index, _)| add_moon_chunk(stamp, system, index).ok())
        .flatten()
        .collect()
}

/// `AddBalls2` for a wormhole end of the system (the body at `index`): its ball, and its slim item with an empty damage state (a wormhole has no hit points).
pub fn add_wormhole(stamp: u32, system: &SolarSystem, index: usize, now: i64) -> Result<Value, BallError> {
    let buffer = state_buffer(ADD_BALLS, stamp, &[rigid_ball(system, index)])?;
    let slim = Value::Dict(
        slim::body_entries(system, &system.bodies[index]).into_iter().map(|(k, v)| (word(k), v)).collect(),
    );
    Ok(action(stamp, "AddBalls2", [tuple([buffer, list([tuple([slim, wreck_damage_state(now)])])])]))
}

/// `OnSlimItemChange` for a structure body: its slim item is told again, as an object, to whoever has it in view.
pub fn structure_slim_change(stamp: u32, system: &SolarSystem, index: usize) -> Value {
    let body = &system.bodies[index];
    action(stamp, "OnSlimItemChange", [id(body.id), slim_object(slim::body_entries(system, body))])
}

/// `OnSlimItemChange` for a wormhole end: the client updates its nebula and lifetime/mass state from the complete slim item.
pub fn wormhole_slim_change(stamp: u32, system: &SolarSystem, index: usize) -> Value {
    let body = &system.bodies[index];
    action(stamp, "OnSlimItemChange", [id(body.id), slim_object(slim::body_entries(system, body))])
}

pub fn abyssal_scene_object_slim_change(stamp: u32, system: &SolarSystem, index: usize) -> Value {
    let body = &system.bodies[index];
    action(stamp, "OnSlimItemChange", [id(body.id), slim_object(slim::body_entries(system, body))])
}

/// `AddBalls2` for a mineable asteroid rock.
pub fn add_asteroid(stamp: u32, asteroid: &crate::wreck::Asteroid, now: i64) -> Result<Value, BallError> {
    let buffer = state_buffer(ADD_BALLS, stamp, &[asteroid.ball()])?;
    let slim = Value::Dict(asteroid.slim_entries().into_iter().map(|(k, v)| (word(k), v)).collect());
    Ok(action(stamp, "AddBalls2", [tuple([buffer, list([tuple([slim, wreck_damage_state(now)])])])]))
}

/// A depleted asteroid dissolves before the client removes its ball.
pub fn dissolve(stamp: u32, asteroid_id: i64) -> Vec<Value> {
    vec![
        action(stamp, "TerminalPlayDestructionEffect", [id(asteroid_id), int(crate::destruction::DISSOLVE)]),
        remove_ships(stamp, [asteroid_id]),
    ]
}

/// `OnSlimItemChange`: the slim item of a wreck or a can is told again (what is in it, who may take it), as an object.
pub fn slim_item_change(stamp: u32, wreck: &Wreck) -> Value {
    action(stamp, "OnSlimItemChange", [id(wreck.id), slim_object(wreck.slim_entries())])
}

/// `OnSlimItemChange` for an asteroid: stock is distinct from wreck loot flags.
pub fn slim_asteroid_change(stamp: u32, asteroid: &crate::wreck::Asteroid) -> Value {
    action(stamp, "OnSlimItemChange", [id(asteroid.id), slim_object(asteroid.slim_entries())])
}

/// `OnSlimItemChange` for a ship: its slim item is told again, as an object, to whoever has the ship in view (a pilot whose security status changed, for one).
pub fn ship_slim_item_change(stamp: u32, ship: &Ship) -> Value {
    action(stamp, "OnSlimItemChange", [id(ship.spec.ship_id), slim_object(slim::ship_entries(ship))])
}

/// `OnSlimItemChange` for a ship with `extra` entries added to its slim item (the damage over time it takes, `dotHpPercentageApplied`).
pub fn ship_slim_item_change_with(stamp: u32, ship: &Ship, extra: Vec<(&'static str, Value)>) -> Value {
    let mut entries = slim::ship_entries(ship);
    entries.extend(extra);
    action(stamp, "OnSlimItemChange", [id(ship.spec.ship_id), slim_object(entries)])
}

/// The effect the client plays where a pilot jettisons cargo (`effects.Jettison`, played on the can: it has no module, target or charge).
pub fn jettison_effect(stamp: u32, can_id: i64) -> Value {
    action(
        stamp,
        "OnSpecialFX",
        [
            id(can_id),
            Value::None,
            Value::None,
            Value::None,
            Value::None,
            text("effects.Jettison"),
            int(0),
            int(1),
            int(0),
            int(-1),
            Value::None,
            Value::None,
            int(0),
            Value::None,
        ],
    )
}

/// A ship is destroyed: the client plays the explosion where it was, and the ball goes (`TerminalPlayDestructionEffect`, `RemoveBalls`, one stamp).
pub fn destruction(stamp: u32, ship_id: i64) -> Vec<Value> {
    vec![
        action(stamp, "TerminalPlayDestructionEffect", [id(ship_id), int(DESTRUCTION_EFFECT_EXPLOSION)]),
        remove_ships(stamp, [ship_id]),
    ]
}

/// `RemoveBalls`: the balls of these ships are gone.
pub fn remove_ships(stamp: u32, ship_ids: impl IntoIterator<Item = i64>) -> Value {
    action(stamp, "RemoveBalls", [list(ship_ids.into_iter().map(id))])
}

/// Several Destiny actions carried in one `PackagedAction` buffer.
pub fn packaged_actions(stamp: u32, actions: impl IntoIterator<Item = Value>) -> Value {
    let inner = eve_marshal::encode(&tuple(actions)).expect("the sim's own values encode");
    tuple([id(i64::from(stamp)), tuple([word("PackagedAction"), Value::Buffer(inner.into())])])
}

/// The same removal as the reference sends it while a ship is warping away or in: inside a `PackagedAction`, the action marshalled whole.
pub fn remove_ships_packaged(stamp: u32, ship_ids: impl IntoIterator<Item = i64>) -> Value {
    packaged_actions(stamp, [remove_ships(stamp, ship_ids)])
}

/// The ball of a body of the system: a structure is a station's ball (rigid, global, dockable).
pub(crate) fn rigid_ball(system: &SolarSystem, index: usize) -> BallEntity {
    let body = &system.bodies[index];
    BallEntity {
        item_id: eve_destiny::IdRef::Valid(body.id),
        kind: match body.kind {
            BodyKind::Station | BodyKind::Structure => eve_destiny::Kind::Station,
            BodyKind::Stargate => eve_destiny::Kind::Stargate,
            _ => eve_destiny::Kind::Other,
        },
        radius: body.radius,
        position: body.position,
        direction: match &body.detail {
            Detail::AbyssalConduit { direction, .. }
            | Detail::AirObject { direction, .. }
            | Detail::AbyssalEnvironment { direction } => *direction,
            _ => eve_destiny::Vec3::new(0.0, 0.0, 0.0),
        },
        ..BallEntity::default()
    }
}

/// The live drone state that Michelle installs when it rebuilds the ballpark.
fn drone_state(rows: Vec<Vec<Value>>) -> Value {
    let columns =
        ["droneID", "ownerID", "controllerID", "activityState", "typeID", "controllerOwnerID", "targetID"];
    slim::rowset(&columns, rows.into_iter().map(list))
}

/// `SetState`: every ball of the system and the ships in view of `ego` (itself included, in the order they came into the scene), with slim
/// items, damage and the system's own item.
pub fn set_state(
    stamp: u32,
    system: &SolarSystem,
    ego: &Ship,
    ships: &[&Ship],
    wrecks: &[&Wreck],
    now: i64,
) -> Result<Value, BallError> {
    set_state_for_ego(
        stamp,
        system,
        ego.spec.ship_id,
        ships,
        StateObjects { wrecks, asteroids: &[], dbuffs: &[], drones: Vec::new() },
        &std::collections::BTreeMap::new(),
        now,
    )
}

#[derive(Clone, Debug)]
pub(crate) struct DisplayBuff {
    pub collection_id: i32,
    pub value: f64,
    pub expires_at: i64,
}

pub(crate) fn dbuff_state(buffs: &[DisplayBuff], now: i64) -> Value {
    list(buffs.iter().filter(|buff| buff.expires_at > now).map(|buff| {
        tuple([int(i64::from(buff.collection_id)), tuple([real(buff.value), filetime(buff.expires_at)])])
    }))
}

pub(crate) struct StateObjects<'a> {
    pub dbuffs: &'a [DisplayBuff],
    pub drones: Vec<Vec<Value>>,
    pub wrecks: &'a [&'a Wreck],
    pub asteroids: &'a [&'a crate::wreck::Asteroid],
}

/// Builds a ballpark state with an authoritative ego item id that is not a ship.
pub(crate) fn set_state_for_ego(
    stamp: u32,
    system: &SolarSystem,
    ego_id: i64,
    ships: &[&Ship],
    objects: StateObjects<'_>,
    structure_health: &std::collections::BTreeMap<i64, crate::health::StructureHealth>,
    now: i64,
) -> Result<Value, BallError> {
    set_state_for_ego_with_cloak_mode(
        stamp,
        system,
        EgoShipState { ship_id: ego_id, cloak_mode: 0 },
        ships,
        objects,
        structure_health,
        now,
    )
}

#[derive(Clone, Copy)]
pub(crate) struct EgoShipState {
    pub(crate) ship_id: i64,
    pub(crate) cloak_mode: u8,
}

/// Builds a ballpark state with the cloak mode of the ego ship that owns this view.
pub(crate) fn set_state_for_ego_with_cloak_mode(
    stamp: u32,
    system: &SolarSystem,
    ego: EgoShipState,
    ships: &[&Ship],
    StateObjects { wrecks, asteroids, dbuffs, drones }: StateObjects<'_>,
    structure_health: &std::collections::BTreeMap<i64, crate::health::StructureHealth>,
    now: i64,
) -> Result<Value, BallError> {
    // Construct each ball only as its bytes are appended, not a second
    // full copy of the scene's ball geometry. Keep each source's order.
    let mut ball_bytes = state_header(SET_STATE, stamp);
    append_state_balls(&mut ball_bytes, (0..system.bodies.len()).map(|i| rigid_ball(system, i)))?;
    append_state_balls(&mut ball_bytes, ships.iter().map(|ship| {
        let mut ball = ship.ball();
        if ship.spec.ship_id == ego.ship_id {
            ball.cloak_mode = f64::from(ego.cloak_mode);
        }
        ball
    }))?;
    append_state_balls(&mut ball_bytes, wrecks.iter().map(|wreck| wreck.ball()))?;
    append_state_balls(&mut ball_bytes, asteroids.iter().map(|asteroid| asteroid.ball()))?;

    let mut damage: Vec<(Value, Value)> = system
        .bodies
        .iter()
        .filter(|b| matches!(b.kind, BodyKind::Station | BodyKind::Structure))
        .map(|b| {
            let state = structure_health
                .get(&b.id)
                .map(|health| health.state_at(now))
                .unwrap_or_else(|| DamageState::whole(STATION_SHIELD_TAU_MS));
            (id(b.id), damage_state(&state, now))
        })
        .collect();
    damage.extend(
        ships.iter().map(|ship| (id(ship.spec.ship_id), damage_state(&ship.health.state_at(now), now))),
    );
    damage.extend(wrecks.iter().map(|wreck| (id(wreck.id), wreck_damage_state(now))));
    damage.extend(asteroids.iter().map(|asteroid| (id(asteroid.id), wreck_damage_state(now))));

    let mut slims: Vec<Value> =
        system.bodies.iter().map(|b| slim_object(slim::body_entries(system, b))).collect();
    slims.extend(ships.iter().map(|ship| slim_object(slim::ship_entries(ship))));
    slims.extend(wrecks.iter().map(|wreck| slim_object(wreck.slim_entries())));
    slims.extend(asteroids.iter().map(|asteroid| slim_object(asteroid.slim_entries())));

    let state = key_val([
        ("stamp", id(i64::from(stamp))),
        ("state", Value::Buffer(ball_bytes.into())),
        ("ego", id(ego.ship_id)),
        ("industryLevel", int(0)),
        ("researchLevel", int(0)),
        ("damageState", Value::Dict(damage)),
        ("dbuffState", dbuff_state(dbuffs, now)),
        ("aggressors", Value::Dict(Vec::new())),
        ("droneState", drone_state(drones)),
        ("slims", list(slims)),
        ("solItem", slim::system_row(system)),
        ("effectStates", list([])),
        ("allianceBridges", list([])),
    ]);

    Ok(action(stamp, "SetState", [state]))
}

/// `OnSpecialFX` announcing the ship (the uncloak effect the client plays when it appears in space).
pub fn uncloak(stamp: u32, ship_id: i64) -> Value {
    cloak_render_effect(stamp, ship_id, "effects.Uncloak")
}

pub(crate) fn cloak(stamp: u32, ship_id: i64) -> Value {
    cloak_render_effect(stamp, ship_id, "effects.Cloak")
}

fn cloak_render_effect(stamp: u32, ship_id: i64, guid: &'static str) -> Value {
    action(
        stamp,
        "OnSpecialFX",
        [
            id(ship_id),
            Value::None,
            Value::None,
            Value::None,
            Value::None,
            text(guid),
            int(0),
            int(1),
            int(0),
            int(6000),
            Value::None,
            Value::None,
            int(0),
            Value::None,
        ],
    )
}

/// `CloakBall` changes the client's native ball state after the render effect starts.
pub(crate) fn cloak_ball(stamp: u32, ship_id: i64) -> Value {
    action(stamp, "CloakBall", [id(ship_id), int(1), real(crate::scene::CLOAK_PROXIMITY_METERS)])
}

/// `UncloakBall` clears the owner's native cloaked flag.
pub(crate) fn uncloak_ball(stamp: u32, ship_id: i64) -> Value {
    action(stamp, "UncloakBall", [id(ship_id)])
}

#[cfg(test)]
mod tests {
    use super::*;
    use eve_destiny::{IdRef, Kind, encode_entity_ball};

    #[test]
    fn state_buffer_streams_owned_and_borrowed_balls_in_input_order() {
        let first = BallEntity { item_id: IdRef::Valid(1), kind: Kind::Station, ..Default::default() };
        let second = BallEntity { item_id: IdRef::Valid(2), kind: Kind::Ship, ..Default::default() };
        let third = BallEntity { item_id: IdRef::Valid(3), kind: Kind::Wreck, ..Default::default() };
        let balls = [first, second, third];
        let stamp = 42u32;

        for count in 0..=balls.len() {
            let mut expected = vec![SET_STATE];
            expected.extend_from_slice(&stamp.to_le_bytes());
            for ball in &balls[..count] {
                expected.extend_from_slice(&encode_entity_ball(ball).unwrap());
            }
            let expected = Value::Buffer(expected.into());
            assert_eq!(state_buffer(SET_STATE, stamp, &balls[..count]).unwrap(), expected);
            assert_eq!(
                state_buffer(SET_STATE, stamp, balls[..count].iter().cloned()).unwrap(),
                expected,
            );
            let mut grouped = state_header(SET_STATE, stamp);
            let split = count.min(1);
            append_state_balls(&mut grouped, &balls[..split]).unwrap();
            append_state_balls(&mut grouped, balls[split..count].iter().cloned()).unwrap();
            assert_eq!(Value::Buffer(grouped.into()), expected);
        }

        let invalid = BallEntity { item_id: IdRef::Absent, kind: Kind::Ship, ..Default::default() };
        let expected = encode_entity_ball(&invalid).unwrap_err();
        assert_eq!(
            state_buffer(SET_STATE, stamp, balls.into_iter().chain([invalid])),
            Err(expected),
        );
    }
}
