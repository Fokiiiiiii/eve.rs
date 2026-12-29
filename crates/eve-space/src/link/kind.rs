pub const RELEASE_TOURNAMENT_CUTOFF: u8 = 146;
pub const READ_TOURNAMENT_METRICS_V2: u8 = 154;
pub const READ_TOURNAMENT_METRICS_V2_REPLY: u8 = 155;
pub const REGISTER_TOURNAMENT_METRICS: u8 = 148;
pub const REGISTER_TOURNAMENT_METRICS_REPLY: u8 = 149;
pub const READ_TOURNAMENT_METRICS: u8 = 150;
pub const READ_TOURNAMENT_METRICS_REPLY: u8 = 151;
pub const RELEASE_TOURNAMENT_METRICS: u8 = 152;
pub const RELEASE_TOURNAMENT_METRICS_REPLY: u8 = 153;
pub const RELEASE_TOURNAMENT_CUTOFF_REPLY: u8 = 147;
pub const REMOVE_UNPILOTED_SHIP: u8 = 156;
pub const REMOVE_UNPILOTED_SHIP_REPLY: u8 = 157;
/// The host places or updates a persisted moon chunk and the Standup drill's current phase (protocol 94).
pub const UPSERT_MOON_CHUNK: u8 = 158;
/// The host removes a moon chunk, optionally playing its fracture effect (protocol 94).
pub const REMOVE_MOON_CHUNK: u8 = 159;
/// The host updates the V24-visible drill modules and target moon on a structure (protocol 94).
pub const SET_STRUCTURE_MOON_MINING_STATE: u8 = 160;
/// The Host reports an applied local illegal attack so Empire sentries can respond (protocol 95).
pub const EMPIRE_SENTRY_OFFENSE: u8 = 161;
/// The simulation confirms a still-running offensive module effect for bounded Crimewatch activity (protocol 97).
pub const MODULE_ACTIVITY_REFRESH: u8 = 162;
/// The simulation reports player ships hit by a smartbomb so the Host can apply Crimewatch (protocol 98).
pub const SMARTBOMB_HIT: u8 = 164;
/// The ship left warp and may receive movement orders while coasting (protocol 100).
pub const WARP_EXITED: u8 = 165;
/// The Host asks what the client ballpark currently holds for deployment placement (protocol 101).
pub const GET_DEPLOYMENT_BALLS: u8 = 166;
pub const GET_DEPLOYMENT_BALLS_REPLY: u8 = 167;
/// The Host places a POS battery in its system's scene, or updates its numbers, holder and online state (protocol 102).
pub const PLACE_BATTERY: u8 = 168;
/// The answer to `PLACE_BATTERY`: an empty reason means the battery is in the scene.
pub const BATTERY_PLACED: u8 = 169;
/// A lock, remove, clear or cancel order for a battery's own targets (protocol 102).
pub const BATTERY_TARGET: u8 = 170;
/// The answer to `BATTERY_TARGET`: pending flag and the targets the battery holds.
pub const BATTERY_TARGETS: u8 = 171;
pub const SENTRY_SHOT_REQUEST: u8 = 172;
pub const SENTRY_SHOT_AUTHORIZATION: u8 = 173;
/// Starts (`on`) or stops a battery's fire at a target it holds (protocol 104). Answered by `BATTERY_FIRED` under the request id.
pub const BATTERY_FIRE: u8 = 190;
/// The answer to `BATTERY_FIRE`: `reason` is empty when accepted, `active` says the battery fires, `target` is what it fires at (0 for none).
pub const BATTERY_FIRED: u8 = 191;
/// The host puts an online POS control tower's force field in its system's scene (protocol 104). Answered by `FORCE_FIELD_PLACED`.
pub const PLACE_FORCE_FIELD: u8 = 180;
/// The answer to `PLACE_FORCE_FIELD`: an empty reason means the field is in the scene.
pub const FORCE_FIELD_PLACED: u8 = 181;
/// The host takes a tower's force field out of its system's scene (the tower went offline or ran out of fuel). Answered by `FORCE_FIELD_REMOVED`.
pub const REMOVE_FORCE_FIELD: u8 = 182;
/// The answer to `REMOVE_FORCE_FIELD`: an empty reason means the field was taken out.
pub const FORCE_FIELD_REMOVED: u8 = 183;
/// The host sets who a tower's force field admits by corporation and alliance (protocol 104). No answer.
pub const SET_FORCE_FIELD_ACCESS: u8 = 184;
/// The host says whether a pilot's ship password matches a tower's (protocol 104). No answer.
pub const SHIP_FORCE_FIELD_PASSWORD: u8 = 185;
/// The host sets a tower's sentry policy in its system's scene (protocol 106): its stored standing and security-status thresholds (each
/// optional), the war flag, the high-security gate and the tower owner. `online` is false when the tower is offline or out of fuel. No answer.
pub const SENTRY_POLICY: u8 = 192;
/// The host binds a battery to a tower's sentry policy; a tower id of 0 unbinds it (protocol 106). No answer.
pub const SENTRY_BATTERY: u8 = 193;
/// What the host knows of a pilot's ship toward a tower's policy (protocol 106): corporation, alliance, security status (optional), the owner's
/// standing and war. A ship id of 0 forgets every pilot of the tower. No answer.
pub const SENTRY_PILOT: u8 = 194;
pub const REMOVE_SPAWNED_SHIP: u8 = 195;
pub const REMOVE_SPAWNED_SHIP_REPLY: u8 = 196;
pub const GET_VISIBLE_SHIPS: u8 = 197;
pub const GHOST_EXPLOSION: u8 = 200;
pub const DETONATE_GHOST_SITE: u8 = 202;
pub const DETONATE_GHOST_SITE_REPLY: u8 = 203;
pub const INCURSION_PENALTY: u8 = 199;
pub const TRACTOR_WRECK: u8 = 201;
pub const GET_VISIBLE_SHIPS_REPLY: u8 = 198;
/// The simulation says a pilot's ship harmonic changed: the tower of the admitted field it is inside, or -1 (simulation to host, protocol 105).
pub const SHIP_FORCE_FIELD_HARMONIC: u8 = 186;
pub const REGISTER_TOURNAMENT_CUTOFF: u8 = 142;
pub const REGISTER_TOURNAMENT_CUTOFF_REPLY: u8 = 143;
pub const READ_TOURNAMENT_CUTOFF: u8 = 144;
pub const READ_TOURNAMENT_CUTOFF_REPLY: u8 = 145;
pub const HELLO: u8 = 1;
pub const HELLO_ACK: u8 = 2;
pub const ENTER: u8 = 3;
pub const LEAVE: u8 = 4;
pub const BIND: u8 = 5;
pub const UPDATE_STATE: u8 = 6;
pub const CRIMEWATCH_FLAG_ACTIVE: u8 = 140;
pub const COMMAND: u8 = 7;
pub const SHIP_SPEC: u8 = 8;
pub const NOTIFY: u8 = 9;
pub const DOCKED: u8 = 10;
pub const REFUSED: u8 = 11;
pub const ACCEPTED: u8 = 12;
pub const ENTER_REPLY: u8 = 13;
pub const APPROACHING: u8 = 14;
pub const JUMPING: u8 = 15;
pub const JUMPED: u8 = 16;
pub const TARGETS: u8 = 17;
pub const TARGET_REFUSED: u8 = 18;
pub const ACTIVATE: u8 = 19;
pub const CONDITION: u8 = 20;
pub const DESTROYED: u8 = 21;
pub const SPAWN: u8 = 22;
pub const SPAWN_REPLY: u8 = 23;
pub const DESTROY: u8 = 24;
pub const RESPAWN: u8 = 25;
pub const PLACE_WRECK: u8 = 26;
pub const CHARGE_SPENT: u8 = 27;
pub const PLACE_CONTAINER: u8 = 28;
pub const CONTAINER_PLACED: u8 = 29;
pub const CHANGE_WRECK: u8 = 30;
pub const REMOVE_WRECK: u8 = 31;
pub const MEASURED: u8 = 32;
pub const ADJUST_CHARGE: u8 = 33;
pub const CHARGE_ADJUSTED: u8 = 34;
pub const POSITION: u8 = 50;
pub const ARRIVED: u8 = 35;
pub const LAUNCH_DRONE: u8 = 36;
pub const DRONE_COMMAND: u8 = 37;
pub const DRONE_RESULTS: u8 = 38;
pub const DRONE_SCOOPED: u8 = 39;
pub const DRONE_RELEASED: u8 = 40;
pub const PLACE_ASTEROID: u8 = 45;
pub const DRONE_WORK_CYCLE: u8 = 46;
pub const DRONE_WORK_RESULT: u8 = 47;
pub const REMOTE_REPAIR_CYCLE: u8 = 48;
pub const REMOTE_REPAIR_CYCLE_RESULT: u8 = 49;
pub const MODULE_WORK_CYCLE: u8 = 51;
pub const MODULE_WORK_RESULT: u8 = 52;
pub const MODULE_ENDED: u8 = 53;
pub const HEAT_PROFILE: u8 = 41;
pub const MODULE_OVERHEAT: u8 = 42;
pub const MODULE_OFFLINE: u8 = 43;
pub const RACK_OVERHEAT: u8 = 44;
pub const LAUNCH_FIGHTER: u8 = 54;
pub const FIGHTER_ORDER: u8 = 55;
pub const FIGHTER_RESULTS: u8 = 56;
pub const FIGHTER_LANDED: u8 = 57;
pub const FIGHTER_RELEASED: u8 = 58;
pub const FIGHTER_GOTO_POINT: u8 = 59;
pub const FIGHTER_SIZE: u8 = 60;
pub const UPDATE_EFFECT: u8 = 61;
/// A deployable whose record the host keeps (a cynosural field): the simulation says it was lit, and the host puts it back after a restart (protocol 44).
pub const DEPLOYED: u8 = 63;
/// The host takes a deployable out of space when its record's time is up (protocol 44).
pub const REMOVE_DEPLOYED: u8 = 64;
/// The host puts a scanner probe in space where its pilot launched it (protocol 45).
pub const PLACE_PROBE: u8 = 65;
/// The host takes a scanner probe out of space (recalled, or its time is up; protocol 45).
pub const REMOVE_PROBE: u8 = 66;
/// The host puts a mobile warp disruptor in space where its pilot dropped it, anchored or not (protocol 48).
pub const PLACE_DISRUPTOR: u8 = 68;
/// The host says a mobile warp disruptor is anchored (its disruption on) or not (protocol 48).
pub const SET_DISRUPTOR_ACTIVE: u8 = 69;
/// The host puts a Mobile Cynosural Inhibitor in space, anchored or not (protocol 50): the same placement as a disruptor's.
pub const PLACE_INHIBITOR: u8 = 70;
/// The host puts a Mobile Cynosural Beacon in space (protocol 58); the placement is a disruptor's (range 0).
pub const PLACE_CYNO_BEACON: u8 = 73;
/// The host puts an Upwell structure in space, as a body of the system with its slim state (protocol 59).
pub const PLACE_STRUCTURE: u8 = 74;
/// The host takes a structure out of space (it was unanchored or destroyed; protocol 59).
pub const REMOVE_STRUCTURE: u8 = 75;
/// The host changes a structure's slim state (state, timer, upkeep, unanchoring, repairing; protocol 59).
pub const SET_STRUCTURE_STATE: u8 = 76;
/// The simulation says a hit emptied a layer of a structure or paused its repair (simulation to host, protocol 60).
pub const STRUCTURE_DAMAGED: u8 = 77;
/// A CRAB the host keeps a record of is put in space (protocol 61).
pub const PLACE_ANALYSIS_BEACON: u8 = 78;
/// The host sets a CRAB's state (protocol 61).
pub const SET_ANALYSIS_BEACON_STATE: u8 = 79;
/// The host attaches or releases a controlled-structure observer (protocol 64).
pub const CONTROL_STRUCTURE: u8 = 84;
/// The scan targets of a system, answered to the host's scan target query (command 27, protocol 52).
pub const SCAN_TARGETS: u8 = 71;
/// The things a directional scan can see in a cone of space, answered to command 28 (protocol 54).
pub const DIRECTIONAL_TARGETS: u8 = 72;
pub const BUFF_STATE: u8 = 62;
pub const ECM_BURST: u8 = 67;
/// Host permissions and deadlines for a pilot's tether (protocol 62).
pub const TETHER_POLICY: u8 = 80;
/// Simulation tether transition sent to the host (protocol 62).
pub const TETHER_CHANGED: u8 = 81;
/// Simulation-to-host damageable candidates for one structure pulse or ordered chain hop (protocol 68).
pub const STRUCTURE_DAMAGE_CANDIDATES_REQUEST: u8 = 85;

pub const STRUCTURE_DAMAGE_CANDIDATES_RESULT: u8 = 86;
/// The host removes a structure-owned cyno beacon from its solar-system scene (protocol 68).
pub const REMOVE_CYNO_BEACON: u8 = 87;

pub const DAMAGEABLE_ENTITY_UPSERTED: u8 = 88;
/// The simulation removes a non-destroyed damageable entity from the Host identity registry (protocol 69).
pub const DAMAGEABLE_ENTITY_REMOVED: u8 = 89;
/// The host puts a Mobile Observatory in space where its pilot dropped it (protocol 72); its placement is a disruptor's, with range 0.
pub const PLACE_OBSERVATORY: u8 = 90;
/// The host makes a Mobile Observatory's decloaking ping in its system (protocol 72).
pub const REMOTE_DECLOAK_PING: u8 = 91;
/// The host puts a player control tower in space where its pilot launched it, anchored or not (protocol 73): a disruptor's placement, with range 0.
pub const PLACE_CONTROL_TOWER: u8 = 92;
/// The host puts a deadspace pocket of a dungeon (a mission pocket or an incursion site) in space at its origin, with its radius (protocol 74): a disruptor's
pub const PLACE_DEADSPACE_POCKET: u8 = 93;
/// The host creates or refreshes a static-free Abyssal room scene (protocol 75).
pub const ENSURE_ABYSSAL_SCENE: u8 = 98;
/// Result of ensuring an Abyssal room scene (protocol 75).
pub const ENSURE_ABYSSAL_SCENE_REPLY: u8 = 99;
/// The host moves a resident participant and its live state between Abyssal rooms (protocol 75).
pub const MOVE_ABYSSAL_PARTICIPANT: u8 = 100;
/// Result of moving an Abyssal participant (protocol 75).
pub const MOVE_ABYSSAL_PARTICIPANT_REPLY: u8 = 101;
/// The host rebinds a new session to a resident Abyssal ship (protocol 75).
pub const REBIND_ABYSSAL_SESSION: u8 = 102;
/// Result of rebinding a session to an Abyssal ship (protocol 75).
pub const REBIND_ABYSSAL_SESSION_REPLY: u8 = 103;
/// The host discards an empty private Abyssal room scene (protocol 75).
pub const REMOVE_ABYSSAL_SCENE: u8 = 104;
/// Result of removing an Abyssal scene (protocol 75).
pub const REMOVE_ABYSSAL_SCENE_REPLY: u8 = 105;
/// The host materializes and publishes one persisted public Abyssal trace (protocol 75).
pub const ENSURE_ABYSSAL_TRACE_PUBLISHED: u8 = 106;
/// Result of materializing and publishing an Abyssal trace (protocol 75).
pub const ENSURE_ABYSSAL_TRACE_PUBLISHED_REPLY: u8 = 107;
/// The host removes one public Abyssal trace after its Domain/item cleanup (protocol 75).
pub const REMOVE_ABYSSAL_TRACE: u8 = 108;
/// Result of removing an Abyssal trace (protocol 75).
pub const REMOVE_ABYSSAL_TRACE_REPLY: u8 = 109;
/// The host settles a resident Abyssal participant without requiring its client session (protocol 75).
pub const REMOVE_ABYSSAL_PARTICIPANT: u8 = 110;
/// Result of removing an Abyssal participant (protocol 75).
pub const REMOVE_ABYSSAL_PARTICIPANT_REPLY: u8 = 111;
/// The Host reads a resident participant's authoritative Abyssal pose (protocol 75).
pub const GET_ABYSSAL_PARTICIPANT_POSE: u8 = 112;
/// Result of reading an Abyssal participant's pose (protocol 75).
pub const GET_ABYSSAL_PARTICIPANT_POSE_REPLY: u8 = 113;
/// Materialize, update or withdraw a private AIR room object (protocol 127).
pub const ENSURE_AIR_OBJECT: u8 = 252;
/// Host request to ensure a static conduit exists as an isolated Abyssal scene body (protocol 75).
pub const ENSURE_ABYSSAL_SCENE_OBJECT: u8 = 114;
/// Result of ensuring a static Abyssal scene body (protocol 75).
pub const ENSURE_ABYSSAL_SCENE_OBJECT_REPLY: u8 = 115;
pub const ENSURE_ABYSSAL_REWARD_CACHE: u8 = 116;
pub const ENSURE_ABYSSAL_REWARD_CACHE_REPLY: u8 = 117;
pub const ENSURE_ABYSSAL_LOOT_CONTAINER: u8 = 118;
pub const ENSURE_ABYSSAL_LOOT_CONTAINER_REPLY: u8 = 119;
pub const ENSURE_ABYSSAL_ENVIRONMENT_OBJECT: u8 = 120;
pub const ENSURE_ABYSSAL_ENVIRONMENT_OBJECT_REPLY: u8 = 121;
pub const ABYSSAL_FIELD_MEMBERSHIP: u8 = 122;
pub const REFRESH_ABYSSAL_NPC: u8 = 123;
pub const REFRESH_ABYSSAL_NPC_REPLY: u8 = 124;
/// A notification that calls a method on a client-side service (protocol 82).
pub const SERVICE_NOTIFY: u8 = 125;
/// Host reads one public-scene body by identity (protocol 85).
pub const GET_SCENE_BODY: u8 = 126;
/// Result of a public-scene body lookup (protocol 85).
pub const GET_SCENE_BODY_REPLY: u8 = 127;
pub const QUERY_TOURNAMENT_WRECK: u8 = 132;
pub const QUERY_TOURNAMENT_WRECK_REPLY: u8 = 133;
pub const REMOVE_TOURNAMENT_WRECK: u8 = 134;
pub const REMOVE_TOURNAMENT_WRECK_REPLY: u8 = 135;
pub const MOVE_PUBLIC_PARTICIPANT: u8 = 136;
pub const MOVE_PUBLIC_PARTICIPANT_REPLY: u8 = 137;
pub const ENTER_PUBLIC_PARTICIPANT: u8 = 138;
pub const ENTER_PUBLIC_PARTICIPANT_REPLY: u8 = 139;
pub const ENSURE_TOURNAMENT_BEACON: u8 = 128;
pub const ENSURE_TOURNAMENT_BEACON_REPLY: u8 = 129;
pub const REMOVE_TOURNAMENT_BEACON: u8 = 130;
pub const REMOVE_TOURNAMENT_BEACON_REPLY: u8 = 131;

/// The host puts an acceleration gate of a dungeon room in space (protocol 75).
pub const PLACE_ACCELERATION_GATE: u8 = 94;
pub const SET_SLIM_FIELD: u8 = 95;

/// The host puts a battlefield's capture point in space (protocol 77).
pub const PLACE_CAPTURE_POINT: u8 = 96;

/// The host puts a battlefield's scoreboard in space (protocol 78).
pub const PLACE_BATTLEFIELD_SCOREBOARD: u8 = 97;

/// The host puts a wormhole end in space (protocol 63).
pub const PLACE_WORMHOLE: u8 = 82;
/// The host takes a wormhole end out of space (protocol 63).
pub const REMOVE_WORMHOLE: u8 = 83;
