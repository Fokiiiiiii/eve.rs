//! The simulation as the host sees it: messages in, messages out, one scene per solar system that has a ship in it.
//!
//! Nothing here reads a socket or a clock. [`Sim::handle`] takes a message and the time (a FILETIME) and answers with the
//! messages to send back; [`Sim::poll`] finishes what is due. `eve-sim` puts sockets and a timer around it.
pub mod clock;
mod dispatch;
mod spawn;
#[cfg(test)]
use self::dispatch::*;

use std::collections::{BTreeMap, BTreeSet, HashMap};

use std::sync::Arc;

use eve_destiny::Vec3;

use eve_marshal::Value;

use crate::drones::{DroneCommand, DroneFlight, DroneWorkAnswer};

use crate::link::{AbyssalSceneSpec, Enter, How, LaunchDrone, Message, PROTOCOL_VERSION, SceneKey, Spawn};

use crate::modules::ModuleWorkAnswer;
use crate::npc::{NpcPlace, is_npc_session};

use crate::scene::{Command, Departure, Out, Scene, SceneError, SessionId, Traveller};

use crate::ship::Course;

use crate::targeting::Order;

use crate::world::{SolarSystem, World};

use crate::wreck::{LootRights, WRECK_LIFETIME, Wreck};

/// How often the host's clock is polled for what is due (dockings); the link says it in `HelloAck`.
pub const POLL_HZ: u32 = 4;

/// The solar systems, indexed from the static data before the simulation starts.
pub struct Universe {
    world: Option<World>,
    systems: HashMap<i32, Arc<SolarSystem>>,
}

impl Universe {
    pub fn new(world: World) -> Self {
        Self { world: Some(world), systems: HashMap::new() }
    }

    /// A universe of systems made by hand (tests).
    pub fn with_systems(systems: impl IntoIterator<Item = SolarSystem>) -> Self {
        Self { world: None, systems: systems.into_iter().map(|s| (s.id, Arc::new(s))).collect() }
    }

    /// A scene for a system: it knows which wreck each ship leaves when the universe has the static data to say.
    fn scene_of(&self, system: Arc<SolarSystem>) -> Scene {
        let mut scene = Scene::new(system);
        if let Some(world) = &self.world {
            scene.set_wreck_catalog(world.wreck_catalog());
            scene.set_field_capital_size_by_type(world.field_capital_size_by_type());
            scene.profiles = Arc::clone(&world.profiles);
        }
        scene
    }

    /// An Abyssal room is keyed by a host-known location but starts without that location's static bodies.
    fn abyssal_scene_of(&self, system: Arc<SolarSystem>) -> Scene {
        // Do not clone the static bodies: clearing their clone retains its allocation for the room's lifetime.
        let location = SolarSystem {
            id: system.id,
            name: system.name.clone(),
            constellation_id: system.constellation_id,
            region_id: system.region_id,
            faction_id: system.faction_id,
            security: system.security,
            bodies: Vec::new(),
        };
        self.scene_of(Arc::new(location))
    }

    pub fn system(&self, id: i32) -> Result<Arc<SolarSystem>, String> {
        if let Some(world) = &self.world {
            return world.shared_system(id).map_err(|e| format!("UNKNOWN_SYSTEM {id}: {e}"));
        }
        self.systems.get(&id).cloned().ok_or_else(|| format!("UNKNOWN_SYSTEM {id}"))
    }
}

/// What the host sent that the simulation does not take.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ProtocolError(pub String);

impl std::fmt::Display for ProtocolError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(&self.0)
    }
}

impl std::error::Error for ProtocolError {}

#[derive(Clone, PartialEq)]
struct PublicMoveFingerprint {
    session_id: SessionId,
    ship_id: i64,
    source: SceneKey,
    destination: SceneKey,
    use_anchor: bool,
    position: [f64; 3],
    direction: [f64; 3],
}

/// A cutoff pauses later host input until pre-cutoff external work settles.
struct CutoffFence {
    epoch: u64,
    deadline: i64,
    scenes: BTreeSet<SceneKey>,
    scene_bytes: BTreeMap<SceneKey, usize>,
    started_wall: i64,
    deferred: Vec<(Message, i64, usize)>,
    deferred_bytes: usize,
}

/// The scenes of one host connection.
pub struct Sim {
    universe: Arc<Universe>,
    scenes: BTreeMap<SceneKey, Scene>,
    retired_control_leases: HashMap<(i32, i64), i64>,
    sessions: HashMap<SessionId, SceneKey>,
    /// The sessions whose ship was destroyed and have none yet: the system whose scene keeps their ballpark until the host gives them a capsule.
    widowed: HashMap<SessionId, SceneKey>,
    public_moves: HashMap<Box<str>, PublicMoveFingerprint>,
    // Retain the incoming allocation so unused hash buckets do not reserve an entire Enter.
    public_enters: HashMap<Box<str>, Box<Enter>>,
    ghost_detonations: HashMap<u64, Vec<(i64, crate::health::Condition)>>,
    scene_clocks: clock::SceneClocks,
    cutoff_fence: Option<CutoffFence>,
    next_cutoff_epoch: u64,
    last_wall: i64,
    deferred_error: Option<ProtocolError>,
}

impl Sim {
    pub fn new(universe: Arc<Universe>) -> Self {
        Self {
            universe,
            scenes: BTreeMap::new(),
            retired_control_leases: HashMap::new(),
            sessions: HashMap::new(),
            widowed: HashMap::new(),
            public_moves: HashMap::new(),
            public_enters: HashMap::new(),
            ghost_detonations: HashMap::new(),
            scene_clocks: clock::SceneClocks::default(),
            cutoff_fence: None,
            next_cutoff_epoch: 0,
            last_wall: i64::MIN,
            deferred_error: None,
        }
    }

    fn retain_control_leases(&mut self, key: SceneKey, scene: &mut Scene) {
        if key.instance_id != 0 {
            return;
        }
        for (structure, generation) in std::mem::take(&mut scene.control_lease_generations) {
            self.retired_control_leases
                .entry((key.location_id, structure))
                .and_modify(|current| *current = (*current).max(generation))
                .or_insert(generation);
        }
    }

    /// The ships in space.
    pub fn ships(&self) -> usize {
        self.sessions.len()
    }

    /// What the host is told of what scenes have to say: nothing that is for an NPC (nobody is there to hear it) but that it was destroyed, and by whom: the
    /// host made the NPC (it knows what it was worth) and pays the bounty to whoever dealt the last of its hull.
    pub(crate) fn messages(outs: impl IntoIterator<Item = Out>) -> Vec<Message> {
        outs.into_iter()
            .filter(|out| {
                !is_npc_session(out.session())
                    || matches!(out, Out::Destroyed { .. } | Out::ServiceNotify { service: "homefront", .. })
                    || (out.session() >= crate::npc::FIGHTER_SESSION_BASE
                        && matches!(
                            out,
                            Out::Accepted { command: 16 | 17, .. }
                                | Out::Refused { command: 16 | 17, .. }
                                | Out::TargetRefused { command: 17, .. }
                                | Out::ActivationRefused { .. }
                                | Out::ModuleEnded { .. }
                        ))
            })
            .map(Self::out_message)
            .collect()
    }

    /// Track external wall observations. Once any tournament identity is
    /// registered, a wall-clock correction cannot replay inputs before it.
    fn observe_wall(&mut self, now: i64, registering: bool) -> i64 {
        self.last_wall = self.last_wall.max(now);
        if now < self.last_wall
            && (registering
                || self
                    .scenes
                    .values()
                    .any(|scene| scene.tournament_has_tracking() || scene.tournament_has_metrics()))
        {
            self.last_wall
        } else {
            now
        }
    }

    fn ability_scene(&mut self, session: SessionId) -> Option<&mut Scene> {
        if session >= crate::npc::FIGHTER_SESSION_BASE {
            return self.scenes.values_mut().find(|scene| scene.fighter_ewar_controller(session).is_some());
        }
        self.scene_of(session)
    }

    fn scene_of(&mut self, session: SessionId) -> Option<&mut Scene> {
        let scene = self.sessions.get(&session)?;
        self.scenes.get_mut(scene)
    }
}

#[cfg(test)]
mod tests;
