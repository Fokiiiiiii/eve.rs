//! The behavior of the NPCs this server places itself (the rats of a belt): a tree of the client's package, put together the way its own trees are
//! (`trees/miners/basicdpstree.py` is the pattern) out of the same parts. The client's package has the parts and no tree for a rat that waits until
//! somebody comes near and then fights: the trees it does have are the drifters', the sleepers', the miners'. This is the one server-authored tree.
use eve_behaviors::actions::combatnavigation::{DEFAULT_COMBAT_ATTACK_RANGE, DEFAULT_COMBAT_ORBIT_RANGE};
use eve_behaviors::constants::behaviorroles::ROLE_DPS;
use eve_behaviors::constants::blackboardchannels::group_primary_target;
use eve_behaviors::consts::{CATEGORY_DRONE, CATEGORY_ENTITY, CATEGORY_FIGHTER, CATEGORY_SHIP};
use eve_behaviors::tree::BehaviorTree;
use eve_behaviors::trees::builder::{Node, selector, sequence};
use eve_behaviors::trees::combat::{
    Combat, TargetSwitching, create_attack_target_behavior, create_combat_behavior,
    create_get_combat_navigation_behavior, create_target_switching_behavior,
};
use eve_behaviors::trees::role::create_register_entity_role;
use eve_behaviors::value::Value;

use crate::pochven_population::{
    CAMP, CAMP_EDENCOM, EMPIRE_SENTRY_ATTACK_RANGE, Owners, SENTRY_EDENCOM, SENTRY_TRIGLAVIAN,
};

/// The name the tree is given an NPC by (`Scene::spawn_npc_with_behavior`).
pub const BELT_RAT: &str = "belt rat";
/// The behavior assigned to invulnerable Empire sentry guns.
pub const EMPIRE_SENTRY: &str = "empire sentry";
/// The behavior of a militia's guard of a factional warfare complex: a rat that also fights NPCs, and spares its own militia (`Sensor::militia`).
pub const MILITIA_GUARD: &str = "militia guard";
pub(crate) const CONCORD_RESPONSE: &str = "concord response";

/// The tag of the proximity sensor of a rat: what the rat's combat behavior listens to.
pub const RAT_TAG: &str = "belt_rat";

/// The speed a rat orbits its target at, m/s.
const ORBIT_VELOCITY: i64 = 300;

/// A rat: say what its role is, pick the target that threatens it most, fight what came into its sensor's range or shot at it, otherwise wait. Its orbit
/// and attack range come from its weapon's optimal and falloff (`GetCombatOrbitAndAttackRange`, the client's `CreateEntityCombatBehavior` passes none):
/// a fixed orbit of 10 km would keep a rat whose lock reaches 4.5 km (a Cyber Hijacker) out of its own lock range.
pub fn create_belt_rat_behavior_tree() -> BehaviorTree {
    fighter(
        "Belt Rat",
        Combat {
            orbit_velocity: Value::Int(ORBIT_VELOCITY),
            proximity_sensor_tags: Value::Tuple(vec![Value::Str(RAT_TAG.to_string())]),
            ..Combat::default()
        },
    )
}

pub(super) fn wormhole_drifter() -> BehaviorTree {
    let target = group_primary_target();
    selector()
        .named("Wormhole Drifter")
        .add(create_register_entity_role(ROLE_DPS))
        .add(
            sequence()
                .add(
                    Node::class("WaitForTurboShieldState")
                        .with("turboShieldState", eve_behaviors::consts::TURBO_SHIELD_STATE_RESISTIVE),
                )
                .add(Node::class("IsBlackboardValueNotNone").with("valueAddress", &target))
                .add(Node::class("AcquireTargetLock").with("selectedTargetAddress", &target))
                .add(Node::class("ActivateSuperWeaponOnTarget").with("selectedTargetAddress", &target)),
        )
        .add(create_target_switching_behavior(TargetSwitching::default()))
        .add(create_combat_behavior(Combat {
            orbit_velocity: Value::Int(1500),
            proximity_sensor_tags: Value::Tuple(vec![Value::Str(RAT_TAG.to_string())]),
            ..Combat::default()
        }))
        .add(eve_behaviors::trees::regroup::create_re_group_behavior())
        .add(Node::class("WaitAction"))
        .into_tree()
}

pub(super) fn create_concord_response_behavior_tree(offender: i64) -> BehaviorTree {
    let target = group_primary_target();
    selector()
        .named("CONCORD Response")
        .add(Node::class("ForceFailure").add(create_register_entity_role(ROLE_DPS)))
        .add(
            sequence()
                .add(
                    Node::class("BlackboardSetMessageToIntegerValueAction")
                        .with("messageAddress", &target)
                        .with("value", offender),
                )
                .add(Node::class("IsBallPresentInMyBubbleCondition").with("ballIdAddress", &target))
                .add(create_get_combat_navigation_behavior(
                    &Value::Float(DEFAULT_COMBAT_ORBIT_RANGE),
                    &Value::Float(DEFAULT_COMBAT_ATTACK_RANGE),
                    &target,
                ))
                .add(create_attack_target_behavior(&Value::Int(ORBIT_VELOCITY), &target)),
        )
        .add(Node::class("WaitAction").named("Do nothing"))
        .into_tree()
}

/// A militia's guard: a rat with entities in its sensor's reports. Whom it spares is told by its sensor, not by its tree.
pub fn create_militia_guard_behavior_tree() -> BehaviorTree {
    fighter(
        "Militia guard",
        Combat {
            orbit_velocity: Value::Int(ORBIT_VELOCITY),
            proximity_sensor_tags: Value::Tuple(vec![Value::Str(RAT_TAG.to_string())]),
            included_categories: fighting_categories(),
            ..Combat::default()
        },
    )
}

fn fighting_categories() -> Value {
    Value::List([CATEGORY_SHIP, CATEGORY_DRONE, CATEGORY_ENTITY, CATEGORY_FIGHTER].map(Value::Int).to_vec())
}

/// Empire sentries acquire a ship only after a local illegal offense, security-status loss, or criminal-flag activation.
pub fn create_empire_sentry_behavior_tree() -> BehaviorTree {
    selector()
        .named("Empire Sentry")
        .add(Node::class("ForceFailure").add(create_register_entity_role(ROLE_DPS)))
        .add(create_combat_behavior(Combat {
            orbit_velocity: Value::Int(0),
            orbit_range: Value::Float(0.0),
            attack_range: Value::Float(EMPIRE_SENTRY_ATTACK_RANGE),
            proximity_sensor_tags: Value::Tuple(Vec::new()),
            security_status_loss_only: true,
            ..Combat::default()
        }))
        .add(Node::class("WaitAction").named("Do nothing"))
        .into_tree()
}

/// The name the tree of a Pochven fighting NPC is given by (`Scene::spawn_npc_with_behavior`): a fighter of one of the four Pochven factions, which attacks
/// the NPCs of the others (`pochven::hostile_corporations`).
pub const POCHVEN_NPC: &str = "pochven npc";

/// The tag of the proximity sensor of a Pochven NPC.
pub const POCHVEN_NPC_TAG: &str = "pochven_npc";

/// The attack range of a stationary sentry: its weapon's reach (the SDE's `maxRange` of the Werpost and the GunStars, 250 km).
const SENTRY_ATTACK_RANGE: f64 = 250_000.0;

/// Whether a behavior is a Pochven NPC's, and if so whether the NPC stands still (a sentry does not move).
pub fn pochven_tree_kind(behavior: &str) -> Option<bool> {
    if behavior == POCHVEN_NPC || behavior == CAMP || behavior == CAMP_EDENCOM {
        Some(false)
    } else if behavior == SENTRY_TRIGLAVIAN || behavior == SENTRY_EDENCOM {
        Some(true)
    } else {
        None
    }
}

/// The tree of a Pochven NPC: the rat's tree, with entities in its sensors' reports (the fleets of the other factions are entities, category 11), the
pub fn create_pochven_behavior_tree(stationary: bool, owners: &Owners) -> BehaviorTree {
    fighter(
        if stationary { "Pochven sentry" } else { "Pochven NPC" },
        Combat {
            valid_owner_ids: owner_list(&owners.valid),
            invalid_owner_ids: owner_list(&owners.invalid),
            orbit_velocity: Value::Int(if stationary { 0 } else { ORBIT_VELOCITY }),
            orbit_range: Value::Float(DEFAULT_COMBAT_ORBIT_RANGE),
            attack_range: Value::Float(if stationary {
                SENTRY_ATTACK_RANGE
            } else {
                DEFAULT_COMBAT_ATTACK_RANGE
            }),
            proximity_sensor_tags: Value::Tuple(vec![Value::Str(POCHVEN_NPC_TAG.to_string())]),
            included_categories: fighting_categories(),
            ..Combat::default()
        },
    )
}

fn owner_list(owners: &[i64]) -> Value {
    Value::List(owners.iter().map(|owner| Value::Int(*owner)).collect())
}

/// The shape every fighting NPC shares: say what its role is, pick the target that threatens it most, fight what came into its sensor's range or shot at
/// it, otherwise wait.
fn fighter(name: &str, combat: Combat) -> BehaviorTree {
    selector()
        .named(name)
        .add(create_register_entity_role(ROLE_DPS))
        .add(create_target_switching_behavior(TargetSwitching::default()))
        .add(create_combat_behavior(combat))
        .add(Node::class("WaitAction").named("Do nothing"))
        .into_tree()
}
