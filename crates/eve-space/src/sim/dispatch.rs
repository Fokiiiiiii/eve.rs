use super::spawn::AbyssalParticipantMove;
use super::*;
use crate::scene::{DOCKING_DECISION_COMMAND, MAX_CONDUIT_PASSENGERS};
use crate::world::Detail;

/// The command a code and its arguments say, if they say one.
pub(super) fn command_of(code: u8, args: &[f64]) -> Option<Command> {
    match (code, args) {
        (1, [fraction]) if fraction.is_finite() => Some(Command::SetSpeedFraction(*fraction)),
        (2, [x, y, z]) if x.is_finite() && y.is_finite() && z.is_finite() => {
            Some(Command::GotoDirection(Vec3::new(*x, *y, *z)))
        }
        (crate::link::COMMAND_APPROACH_BOOKMARK, args) => {
            let (target_id, coords) = match args {
                [target] | [target, _, _, _] if is_id(*target) => (Some(*target as i64), &args[1..]),
                [_, _, _] => (None, args),
                _ => return None,
            };
            let point = match coords {
                [] => None,
                [x, y, z] if x.is_finite() && y.is_finite() && z.is_finite() => Some(Vec3::new(*x, *y, *z)),
                _ => return None,
            };
            Some(Command::ApproachBookmark { target_id, point })
        }
        (3, []) => Some(Command::Stop),
        (4, [station]) if is_id(*station) => Some(Command::Dock { station_id: *station as i64 }),
        (DOCKING_DECISION_COMMAND, [station, allowed])
            if is_id(*station) && (*allowed == 0.0 || *allowed == 1.0) =>
        {
            Some(Command::DockingDecision { station_id: *station as i64, allowed: *allowed == 1.0 })
        }
        (5, [target, range]) if is_id(*target) && range.is_finite() => {
            Some(Command::FollowBall { target_id: *target as i64, range: *range })
        }
        (6, [target, distance]) if is_id(*target) && distance.is_finite() => {
            Some(Command::Orbit { target_id: *target as i64, distance: *distance })
        }
        (7, [target]) if is_id(*target) => Some(Command::AlignTo { target_id: *target as i64 }),
        (8, [target, range]) if is_id(*target) && range.is_finite() => {
            Some(Command::WarpTo { target_id: *target as i64, range: *range })
        }
        (26, [field, destination, spool, capacitor])
            if is_id(*field)
                && is_id(*destination)
                && spool.is_finite()
                && *spool > 0.0
                && capacitor.is_finite()
                && *capacitor >= 0.0 =>
        {
            Some(Command::CynoJump {
                field_id: *field as i64,
                destination_system: *destination as i32,
                spool_ms: *spool,
                capacitor: *capacitor,
            })
        }
        (30, [field, destination, lifetime, immobile, range, capacitor])
            if is_id(*field)
                && is_id(*destination)
                && lifetime.is_finite()
                && *lifetime > 0.0
                && immobile.is_finite()
                && *immobile >= 0.0
                && range.is_finite()
                && *range > 0.0
                && capacitor.is_finite()
                && *capacitor >= 0.0 =>
        {
            Some(Command::OpenBridge {
                field_id: *field as i64,
                destination_system: *destination as i32,
                lifetime_ms: *lifetime,
                immobile_ms: *immobile,
                range_meters: *range,
                capacitor: *capacitor,
            })
        }
        (32, [field, destination, range, capacitor, passengers @ ..])
            if is_id(*field)
                && is_id(*destination)
                && range.is_finite()
                && *range > 0.0
                && (0.0..=1.0).contains(capacitor)
                && passengers.len() <= MAX_CONDUIT_PASSENGERS
                && passengers.iter().all(|p| is_id(*p)) =>
        {
            let mut ships = [0_i64; MAX_CONDUIT_PASSENGERS];
            for (slot, ship) in ships.iter_mut().zip(passengers) {
                *slot = *ship as i64;
            }
            Some(Command::ConduitJump {
                field_id: *field as i64,
                destination_system: *destination as i32,
                range_meters: *range,
                capacitor: *capacitor,
                passenger_count: passengers.len() as u8,
                passengers: ships,
            })
        }
        (31, [bridge, field, destination]) if is_id(*bridge) && is_id(*field) && is_id(*destination) => {
            Some(Command::BridgeJump {
                bridge_ship_id: *bridge as i64,
                field_id: *field as i64,
                destination_system: *destination as i32,
            })
        }
        (9, [gate]) if is_id(*gate) => Some(Command::Jump { gate_id: *gate as i64, destination_gate: 0 }),
        (9, [gate, leads_to]) if is_id(*gate) && is_id(*leads_to) => {
            Some(Command::Jump { gate_id: *gate as i64, destination_gate: *leads_to as i64 })
        }
        (35, [structure, destination, destination_structure])
            if is_id(*structure)
                && is_id(*destination)
                && *destination <= i32::MAX as f64
                && is_id(*destination_structure) =>
        {
            Some(Command::StructureJump {
                structure_id: *structure as i64,
                destination_system: *destination as i32,
                destination_structure_id: *destination_structure as i64,
            })
        }
        // the transit through an acceleration gate of a dungeon room: the gate's id and the point the pilot warps to in the other room (protocol 75)
        (34, [gate, x, y, z]) if is_id(*gate) && [*x, *y, *z].iter().all(|v| v.is_finite()) => {
            Some(Command::AccelerationGateTransit {
                gate_id: *gate as i64,
                destination: Vec3::new(*x, *y, *z),
            })
        }
        // the host's queries (the warp to a point, the warp target, a position, a drop point): answered by the scene, as the host asks them
        (21, [x, y, z, range]) if [*x, *y, *z, *range].iter().all(|v| v.is_finite()) => {
            Some(Command::WarpToPoint { destination: Vec3::new(*x, *y, *z), range: *range })
        }
        (22, []) => Some(Command::CurrentWarpDestination),
        (22, [target, range]) if is_id(*target) && range.is_finite() => {
            Some(Command::ResolveWarpTarget { target_id: *target as i64, range: *range })
        }
        (23, [target]) if is_id(*target) => Some(Command::PositionOf { target_id: *target as i64 }),
        (25, [distance]) if distance.is_finite() => Some(Command::DropPoint { distance: *distance }),
        (27, []) => Some(Command::ScanTargets),
        (28, []) => Some(Command::DirectionalScan),
        _ => None,
    }
}

/// The targeting order a code and its arguments say, if they say one (codes 10 to 15).
pub(super) fn order_of(code: u8, args: &[f64]) -> Option<Order> {
    match (code, args) {
        (10, [target]) if is_id(*target) => Some(Order::Lock(*target as i64)),
        (11, [target]) if is_id(*target) => Some(Order::Cancel(*target as i64)),
        (12, targets) if targets.iter().all(|t| is_id(*t)) => {
            Some(Order::Remove(targets.iter().map(|t| *t as i64).collect()))
        }
        (13, []) => Some(Order::Clear),
        (14, []) => Some(Order::Targets),
        (15, []) => Some(Order::Targeters),
        _ => None,
    }
}

/// Whether a link number is an id: a whole number the link's `f64` holds exactly.
pub(super) fn is_id(value: f64) -> bool {
    value.is_finite() && value.fract() == 0.0 && value.abs() < 9_007_199_254_740_992.0
}

impl Sim {
    fn tournament_release_scene(&mut self, key: SceneKey) -> Option<&mut Scene> {
        if !self.scenes.contains_key(&key) {
            if key != SceneKey::solar_system(key.location_id) {
                return None;
            }
            let system = self.universe.system(key.location_id).ok()?;
            self.scenes.insert(key, self.universe.scene_of(system));
        }
        self.scenes.get_mut(&key)
    }

    pub(super) fn out_message(out: Out) -> Message {
        match out {
            Out::Notify { session, name, id_type, args } => {
                let args = args.into_bytes();
                Message::Notify {
                    session_id: session,
                    name: name.to_string(),
                    id_type: id_type.to_string(),
                    args,
                }
            }
            Out::ServiceNotify { session, service, method, args } => {
                let args = eve_marshal::encode(&Value::Tuple(args)).expect("the sim's own values encode");
                Message::ServiceNotify {
                    session_id: session,
                    service: service.to_string(),
                    method: method.to_string(),
                    args,
                }
            }
            Out::Accepted { session, command, at } => Message::Accepted { session_id: session, command, at },
            Out::Position { session, command, position, direction, radius } => Message::Position {
                session_id: session,
                command,
                position: [position.x, position.y, position.z],
                direction: direction.map(|value| [value.x, value.y, value.z]),
                radius,
            },
            Out::Approaching { session, command, distance } => {
                Message::Approaching { session_id: session, command, distance }
            }
            Out::Jumping { session, command, destination_system, destination_gate } => {
                Message::Jumping { session_id: session, command, destination_system, destination_gate }
            }
            Out::Docked { session, station_id, condition } => {
                Message::Docked { session_id: session, station_id, condition }
            }
            Out::AbyssalFieldMembership { scene, source_item_id, ship_id, session_id, inside } => {
                Message::AbyssalFieldMembership { scene, source_item_id, ship_id, session_id, inside }
            }
            Out::TetherChanged { session, previous_structure_id, structure_id, repairing } => {
                Message::TetherChanged { session_id: session, previous_structure_id, structure_id, repairing }
            }
            Out::ShipForceFieldHarmonic { session, ship_id, harmonic } => {
                Message::ShipForceFieldHarmonic { session_id: session, ship_id, harmonic }
            }
            Out::DeployedLit { placement, .. } => Message::Deployed(placement),
            Out::SentryShotRequest { request_id, battery_id, solar_system_id, tower_id } => {
                Message::SentryShotRequest { request_id, battery_id, solar_system_id, tower_id }
            }
            Out::StructureDamaged { structure_id, depleted, over_threshold, attack, checkpoint } => {
                Message::StructureDamaged { structure_id, depleted, over_threshold, attack, checkpoint }
            }
            Out::Arrived { session, belt_id, position } => Message::Arrived {
                session_id: session,
                belt_id,
                position: [position.x, position.y, position.z],
            },
            Out::WarpExited { session } => Message::WarpExited { session_id: session },
            Out::BatteryPlaced { battery_id, reason } => Message::BatteryPlaced { battery_id, reason },
            Out::ForceFieldPlaced { field_id, reason } => Message::ForceFieldPlaced { field_id, reason },
            Out::ForceFieldRemoved { tower_id, reason } => Message::ForceFieldRemoved { tower_id, reason },
            Out::BatteryTargets { request_id, battery_id, reason, pending, targets } => {
                Message::BatteryTargets { request_id, battery_id, reason, pending, targets }
            }
            Out::BatteryFired { request_id, battery_id, reason, active, target } => {
                Message::BatteryFired { request_id, battery_id, reason, active, target }
            }
            Out::Condition { session, command, condition } => {
                Message::Condition { session_id: session, command, condition }
            }
            Out::ActivationRefused { session, detail } => {
                Message::ActivationRefused { session_id: session, detail }
            }
            Out::JumpCapacitorRefused { session, command, need, got } => {
                Message::JumpCapacitorRefused { session_id: session, command, need, got }
            }
            Out::Refused { session, command, reason } => {
                Message::Refused { session_id: session, command, reason: reason.to_string() }
            }
            Out::Destroyed {
                session,
                ship_id,
                wreck,
                wreck_kind,
                position,
                direction,
                radius,
                killer_ship,
                ship_type_id,
                corporation_id,
                on_grid_character_ids,
                solar_system_id,
                occurred_at_filetime,
                simulation_owned,
            } => Message::Destroyed {
                session_id: session,
                ship_id,
                wreck_id: wreck.unwrap_or(0),
                wreck_kind,
                position: [position.x, position.y, position.z],
                direction: [direction.x, direction.y, direction.z],
                radius,
                killer_ship_id: killer_ship.unwrap_or(0),
                ship_type_id,
                corporation_id,
                on_grid_character_ids,
                solar_system_id,
                occurred_at_filetime,
                simulation_owned,
            },
            Out::ChargeSpent { session, module_id, rounds_left, charge_type_id, crystal_damage } => {
                Message::ChargeSpent {
                    session_id: session,
                    module_id,
                    rounds_left,
                    charge_type_id,
                    crystal_damage,
                }
            }
            Out::ChargeAdjusted { request_id, running, before, after, charge_type, removed_wear, .. } => {
                Message::ChargeAdjusted { request_id, running, before, after, charge_type, removed_wear }
            }
            Out::ContainerPlaced { session, container_id, position, direction } => Message::ContainerPlaced {
                session_id: session,
                container_id,
                position: [position.x, position.y, position.z],
                direction: [direction.x, direction.y, direction.z],
            },
            Out::Measured { session, command, distance } => {
                Message::Measured { session_id: session, command, distance }
            }
            Out::Targets { session, command, pending, targets } => {
                Message::Targets { session_id: session, command, pending, targets }
            }
            Out::DroneScooped { session, drone_id, condition } => {
                Message::DroneScooped { session_id: session, drone_id, condition }
            }
            Out::DroneReleased { session, drone_id, position } => Message::DroneReleased {
                session_id: session,
                drone_id,
                position: [position.x, position.y, position.z],
            },
            Out::FighterLanded { session, fighter_id } => {
                Message::FighterLanded { session_id: session, fighter_id }
            }
            Out::FighterReleased { session, fighter_id, position } => Message::FighterReleased {
                session_id: session,
                fighter_id,
                position: [position.x, position.y, position.z],
            },
            Out::EcmBurst { session, ship_id, reached } => {
                Message::EcmBurst { session_id: session, ship_id, reached }
            }
            Out::SmartbombHit { session, ship_id, module_id, targets } => {
                Message::SmartbombHit { session_id: session, ship_id, module_id, targets }
            }
            Out::FighterSize { session, fighter_id, size } => {
                Message::FighterSize { session_id: session, fighter_id, size }
            }
            Out::FighterResults { session, command, results } => Message::FighterResults {
                session_id: session,
                command,
                results: results
                    .into_iter()
                    .map(|(fighter, reason)| (fighter, reason.unwrap_or("").to_string()))
                    .collect(),
            },
            Out::ScanTargets { session, command, targets } => {
                Message::ScanTargets { session_id: session, command, targets }
            }
            Out::DirectionalTargets { session, command, targets } => {
                Message::DirectionalTargets { session_id: session, command, targets }
            }
            Out::DroneResults { session, command, results } => Message::DroneResults {
                session_id: session,
                command,
                results: results
                    .into_iter()
                    .map(|(drone, reason)| (drone, reason.unwrap_or("").to_string()))
                    .collect(),
            },
            Out::DroneWorkCycle {
                session,
                character_id,
                ship_id,
                solar_system_id,
                drone_id,
                target_id,
                cycle_id,
                command,
                mining_amount_m3,
                waste_multiplier,
                waste_probability,
                access_difficulty_bonus,
                roll,
            } => Message::DroneWorkCycle {
                session_id: session,
                character_id,
                ship_id,
                solar_system_id,
                drone_id,
                target_id,
                cycle_id,
                command,
                mining_amount_m3,
                waste_multiplier,
                waste_probability,
                access_difficulty_bonus,
                roll,
            },
            Out::RemoteRepairCycle {
                session,
                module_id,
                target_id,
                cycle_id,
                cycle_number,
                cycle_at_ms,
                cycle_duration_ms,
                ends_effect_after_cycle,
                base_amount,
                bonus_per_cycle,
                bonus_max,
            } => Message::RemoteRepairCycle {
                session_id: session,
                module_id,
                target_id,
                cycle_id,
                cycle_number,
                cycle_at_ms,
                cycle_duration_ms,
                ends_effect_after_cycle,
                base_amount,
                bonus_per_cycle,
                bonus_max,
            },
            Out::StructureDamageCandidatesRequest {
                session,
                structure_id,
                module_id,
                effect_id,
                activation_nonce,
                control_lease_generation,
                cycle_id,
                pulse_hop_ordinal,
                candidate_ids,
            } => Message::StructureDamageCandidatesRequest {
                session_id: session,
                structure_id,
                module_id,
                effect_id,
                activation_nonce,
                control_lease_generation,
                cycle_id,
                pulse_hop_ordinal,
                candidate_ids,
            },
            Out::SimDamageableEntityUpserted {
                solar_system_id,
                entity_id,
                type_id,
                owner_id,
                corporation_id,
                alliance_id,
                war_faction_id,
            } => Message::DamageableEntityUpserted {
                solar_system_id,
                entity_id,
                type_id,
                owner_id,
                corporation_id,
                alliance_id,
                war_faction_id,
            },
            Out::SimDamageableEntityRemoved { solar_system_id, entity_id } => {
                Message::DamageableEntityRemoved { solar_system_id, entity_id }
            }
            Out::ModuleWorkCycle {
                session,
                character_id,
                ship_id,
                solar_system_id,
                module_id,
                target_id,
                cycle_id,
                command,
                charge_type_id,
                mining_amount_m3,
                waste_multiplier,
                waste_probability,
                crit_probability,
                crit_multiplier,
                access_difficulty_bonus,
                waste_roll,
                rounding_roll,
                crit_roll,
                recipients,
            } => Message::ModuleWorkCycle {
                session_id: session,
                character_id,
                ship_id,
                solar_system_id,
                module_id,
                target_id,
                cycle_id,
                command,
                charge_type_id,
                mining_amount_m3,
                waste_multiplier,
                waste_probability,
                crit_probability,
                crit_multiplier,
                access_difficulty_bonus,
                waste_roll,
                rounding_roll,
                crit_roll,
                recipients,
            },
            Out::ModuleEnded { session, module_id, reason } => {
                Message::ModuleEnded { session_id: session, module_id, reason }
            }
            Out::ModuleActivityRefresh { session, module_id } => {
                Message::ModuleActivityRefresh { session_id: session, module_id }
            }
            Out::TargetRefused {
                session,
                command,
                reason,
                target_type,
                desired_range,
                actual_distance,
                source_ship,
            } => Message::TargetRefused {
                session_id: session,
                command,
                reason: reason.to_string(),
                target_type,
                desired_range,
                actual_distance,
                source_ship,
            },
        }
    }

    /// One message from the host.
    pub fn handle(&mut self, message: Message, now: i64) -> Result<Vec<Message>, ProtocolError> {
        self.handle_with_frame_len(message, now, 1 << 20)
    }

    /// Transport supplies the received frame size for bounded cutoff buffering.
    pub fn handle_with_frame_len(
        &mut self,
        message: Message,
        now: i64,
        frame_bytes: usize,
    ) -> Result<Vec<Message>, ProtocolError> {
        const MAX_DEFERRED: usize = 1024;
        const MAX_DEFERRED_BYTES: usize = 8 * 1024 * 1024;
        let registering = matches!(
            &message,
            Message::RegisterTournamentCutoff { .. } | Message::RegisterTournamentMetrics { .. }
        );
        let now = self.observe_wall(now, registering);
        if let Some(error) = self.deferred_error.take() {
            return Err(error);
        }
        let mut prefix = self.settle_cutoff_fence(now, false)?;
        let another_due = self.cutoff_fence.as_ref().is_some_and(|fence| {
            self.scenes.iter().any(|(key, scene)| {
                !fence.scenes.contains(key)
                    && scene.tournament_next_deadline().is_some_and(|deadline| deadline <= now)
            })
        });
        if another_due {
            prefix.extend(self.settle_cutoff_fence(now, true)?);
        }
        if self.cutoff_fence.is_none() {
            prefix.extend(self.tournament_barriers(now));
        }
        let is_fence_control = matches!(
            &message,
            Message::ReadTournamentCutoff { .. }
                | Message::ReleaseTournamentCutoff { .. }
                | Message::ReadTournamentMetrics { .. }
                | Message::ReadTournamentMetricsV2 { .. }
                | Message::ReleaseTournamentMetrics { .. }
                | Message::ModuleWorkResult { .. }
                | Message::RemoteRepairCycleResult { .. }
                | Message::DroneWorkResult { .. }
                | Message::StructureDamageCandidatesResult { .. }
                | Message::StructureDamageCandidatesFieldResult { .. }
        );
        if self.cutoff_fence.is_some() && !is_fence_control {
            // Unclassified mutations abort the proof rather than silently
            // stopping an unrelated system or risking a false snapshot.
            let affected = match &message {
                Message::Command {
                    command:
                        crate::link::COMMAND_DEPART_NPC_IF_NOT_TACKLED | crate::link::COMMAND_REUSE_CONCORD,
                    args,
                    ..
                } => args
                    .first()
                    .filter(|&&system| is_id(system) && system <= i32::MAX as f64)
                    .map(|&system| vec![SceneKey::solar_system(system as i32)]),
                Message::Command { session_id, .. }
                | Message::Activate { session_id, .. }
                | Message::ShipSpec { session_id, .. }
                | Message::Bind { session_id }
                | Message::CrimewatchFlagActive { session_id, .. }
                | Message::EmpireSentryOffense { session_id }
                | Message::Leave { session_id, .. }
                | Message::UpdateState { session_id, .. } => {
                    self.sessions.get(session_id).map(|key| vec![*key])
                }
                Message::MovePublicParticipant { source, destination, .. } => {
                    Some(vec![*source, *destination])
                }
                Message::DetonateGhostSite { solar_system_id, .. }
                | Message::GhostExplosion { solar_system_id, .. }
                | Message::IncursionPenalty { solar_system_id, .. }
                | Message::RemoveSpawnedShip { solar_system_id, .. } => {
                    Some(vec![SceneKey::solar_system(*solar_system_id)])
                }
                _ => None,
            };
            if let Some(affected) = affected {
                let affected: BTreeSet<_> = affected.into_iter().collect();
                let fenced: BTreeSet<_> = affected
                    .iter()
                    .copied()
                    .filter(|key| self.cutoff_fence.as_ref().is_some_and(|fence| fence.scenes.contains(key)))
                    .collect();
                if !fenced.is_empty() && fenced.len() != affected.len() {
                    // A destination may continue advancing while the source is
                    // fenced; replaying an old transfer there would rewind it.
                    prefix.extend(self.settle_cutoff_fence(now, true)?);
                } else if !fenced.is_empty() {
                    let bytes = frame_bytes.max(1);
                    let overflow = self.cutoff_fence.as_ref().is_some_and(|fence| {
                        fence.deferred.len() >= MAX_DEFERRED
                            || bytes > MAX_DEFERRED_BYTES.saturating_sub(fence.deferred_bytes)
                            || fenced.iter().any(|key| {
                                bytes
                                    > MAX_DEFERRED_BYTES
                                        .saturating_sub(*fence.scene_bytes.get(key).unwrap_or(&0))
                            })
                    });
                    if overflow {
                        prefix.extend(self.settle_cutoff_fence(now, true)?);
                    } else {
                        let fence = self.cutoff_fence.as_mut().expect("active cutoff fence");
                        fence.deferred_bytes += bytes;
                        for key in fenced {
                            *fence.scene_bytes.entry(key).or_default() += bytes;
                        }
                        fence.deferred.push((message, now, bytes));
                        return Ok(prefix);
                    }
                }
            } else {
                prefix.extend(self.settle_cutoff_fence(now, true)?);
            }
        }
        let result = match message {
            Message::RegisterTournamentMetrics { identity } => {
                use crate::scene::tournament_metrics::Participant;
                let roster = identity
                    .roster
                    .iter()
                    .map(|&(character, ship, team)| Participant { character, ship, team })
                    .collect();
                let result = self.scenes.get_mut(&identity.scene).map(|scene| {
                    scene.tournament_metrics_register(
                        identity.match_id,
                        identity.generation,
                        identity.start,
                        now,
                        roster,
                    )
                });
                let (status, error) = match result {
                    None => (1, String::new()),
                    Some(Ok(())) => (0, String::new()),
                    Some(Err(e)) => (2, e.to_string()),
                };
                Ok(vec![Message::RegisterTournamentMetricsReply { identity, status, error }])
            }
            message @ (Message::ReadTournamentMetrics { .. } | Message::ReadTournamentMetricsV2 { .. }) => {
                let (identity, v2) = match message {
                    Message::ReadTournamentMetrics { identity } => (identity, false),
                    Message::ReadTournamentMetricsV2 { identity } => (identity, true),
                    _ => unreachable!(),
                };
                use crate::health::RemainingEffectiveHp;
                use crate::link::{
                    MetricsCompanion, MetricsFitted, MetricsPilot, MetricsRunning, MetricsSample,
                };
                use crate::scene::tournament_metrics::Participant;
                let roster: Vec<_> = identity
                    .roster
                    .iter()
                    .map(|&(character, ship, team)| Participant { character, ship, team })
                    .collect();
                if self.cutoff_fence.is_none() {
                    prefix.extend(self.poll_at(now));
                }
                if let Some(error) = self.deferred_error.take() {
                    return Err(error);
                }
                let sample = if self.cutoff_fence.is_none() {
                    self.scenes
                        .get_mut(&identity.scene)
                        .and_then(|scene| {
                            scene.tournament_metrics_sample(
                                identity.match_id,
                                identity.generation,
                                identity.start,
                                now,
                                &roster,
                            )
                        })
                        .filter(|s| {
                            s.match_id == identity.match_id
                                && s.generation == identity.generation
                                && s.start == identity.start
                        })
                        .map(|s| MetricsSample {
                            at: s.at,
                            applied: s.applied,
                            pilots: s
                                .pilots
                                .into_iter()
                                .map(|p| {
                                    let (ehp_status, ehp) = match p.ehp {
                                        RemainingEffectiveHp::Unknown(_) => (0, None),
                                        RemainingEffectiveHp::Finite(v) => (1, Some(v)),
                                        RemainingEffectiveHp::Infinite => (2, None),
                                    };
                                    MetricsPilot {
                                        character: p.participant.character,
                                        ship: p.participant.ship,
                                        team: p.participant.team,
                                        state: u8::from(p.destroyed),
                                        ehp_status,
                                        ehp,
                                        fitted: p
                                            .fitted
                                            .into_iter()
                                            .map(|m| MetricsFitted {
                                                item: m.item_id,
                                                type_id: m.type_id,
                                                flag: m.flag,
                                                heat: match m.overloaded {
                                                    None => 0,
                                                    Some(false) => 1,
                                                    Some(true) => 2,
                                                },
                                            })
                                            .collect(),
                                        running: p
                                            .running
                                            .into_iter()
                                            .map(|m| MetricsRunning {
                                                item: m.module_id,
                                                effect: m.effect_id,
                                                target: m.target_id,
                                                charge: m.charge_type,
                                                rounds: m.rounds,
                                            })
                                            .collect(),
                                        companions: p
                                            .companions
                                            .into_iter()
                                            .map(|c| MetricsCompanion {
                                                ship: c.ship_id,
                                                type_id: c.type_id,
                                                controller: c.controller_ship_id,
                                                activity: c.activity,
                                                members: if v2 { c.members } else { None },
                                                kind: match c.kind {
                                                    crate::ship::CompanionKind::Drone => 0,
                                                    crate::ship::CompanionKind::Fighter => 1,
                                                },
                                            })
                                            .collect(),
                                    }
                                })
                                .collect(),
                        })
                } else {
                    None
                };
                let sample =
                    sample.filter(|sample| crate::link::tournament_metrics::valid_sample(sample, &identity));
                let status = if sample.is_some() { 0 } else { 1 };
                Ok(vec![if v2 {
                    Message::ReadTournamentMetricsV2Reply { identity, status, error: String::new(), sample }
                } else {
                    Message::ReadTournamentMetricsReply { identity, status, error: String::new(), sample }
                }])
            }
            Message::ReleaseTournamentMetrics { identity } => {
                use crate::scene::tournament_metrics::Participant;
                let roster = identity
                    .roster
                    .iter()
                    .map(|&(character, ship, team)| Participant { character, ship, team })
                    .collect();
                let result = self.tournament_release_scene(identity.scene).map(|scene| {
                    scene.tournament_metrics.release(
                        identity.match_id,
                        identity.generation,
                        identity.start,
                        roster,
                    )
                });
                let (status, error) = match result {
                    None => (1, String::new()),
                    Some(Ok(())) => (0, String::new()),
                    Some(Err(e)) => (2, e.to_string()),
                };
                Ok(vec![Message::ReleaseTournamentMetricsReply { identity, status, error }])
            }
            Message::RegisterTournamentCutoff { identity, roster } => {
                use crate::scene::tournament::{TournamentCutoff, TournamentPilot};
                let result = match self.scenes.get_mut(&identity.scene) {
                    Some(scene) => scene.tournament_register(
                        identity.match_id,
                        identity.generation,
                        identity.start,
                        identity.deadline,
                        now,
                        roster
                            .into_iter()
                            .map(|(character_id, ship_id)| TournamentPilot { character_id, ship_id })
                            .collect(),
                    ),
                    None => Ok(TournamentCutoff::Unavailable),
                };
                let (status, error) = match result {
                    Ok(TournamentCutoff::Pending) => (0, String::new()),
                    Ok(TournamentCutoff::Ready(_)) => (1, String::new()),
                    Ok(TournamentCutoff::Unavailable) => (2, String::new()),
                    Err(error) => (3, error.to_string()),
                };
                Ok(vec![Message::RegisterTournamentCutoffReply { identity, status, error }])
            }
            Message::ReadTournamentCutoff { identity } => {
                use crate::scene::tournament::{TournamentCutoff, TournamentEvidence};
                let result = match self.scenes.get(&identity.scene) {
                    Some(scene) => scene.tournament_read(
                        identity.match_id,
                        identity.generation,
                        identity.start,
                        identity.deadline,
                    ),
                    None => Ok(TournamentCutoff::Unavailable),
                };
                let (status, evidence, error) = match result {
                    Ok(TournamentCutoff::Pending) => (0, Vec::new(), String::new()),
                    Ok(TournamentCutoff::Ready(items)) => (
                        1,
                        items
                            .into_iter()
                            .map(|(pilot, state)| {
                                (
                                    pilot.character_id,
                                    pilot.ship_id,
                                    match state {
                                        TournamentEvidence::Alive => 0,
                                        TournamentEvidence::Destroyed => 1,
                                        TournamentEvidence::Unknown => 2,
                                    },
                                )
                            })
                            .collect(),
                        String::new(),
                    ),
                    Ok(TournamentCutoff::Unavailable) => (2, Vec::new(), String::new()),
                    Err(error) => (3, Vec::new(), error.to_string()),
                };
                Ok(vec![Message::ReadTournamentCutoffReply { identity, status, evidence, error }])
            }
            Message::ReleaseTournamentCutoff { identity } => {
                let result = match self.tournament_release_scene(identity.scene) {
                    Some(scene) => scene.tournament_release(
                        identity.match_id,
                        identity.generation,
                        identity.start,
                        identity.deadline,
                    ),
                    None => Err("tournament scene not loaded"),
                };
                let (status, error) = match result {
                    Ok(()) => (0, String::new()),
                    Err(error) => (3, error.to_string()),
                };
                Ok(vec![Message::ReleaseTournamentCutoffReply { identity, status, error }])
            }
            Message::Hello { .. }
            | Message::EnsureAbyssalScene { .. }
            | Message::EnsureAirObject { .. }
            | Message::EnsureAbyssalSceneObject { .. }
            | Message::EnsureAbyssalRewardCache { .. }
            | Message::EnsureAbyssalEnvironmentObject { .. }
            | Message::RefreshAbyssalNpc { .. }
            | Message::EnsureAbyssalLootContainer { .. }
            | Message::MovePublicParticipant { .. }
            | Message::EnterPublicParticipant { .. }
            | Message::MoveAbyssalParticipant { .. }
            | Message::RebindAbyssalSession { .. }
            | Message::RemoveAbyssalScene { .. }
            | Message::EnsureAbyssalTracePublished { .. }
            | Message::RemoveAbyssalTrace { .. }
            | Message::RemoveAbyssalParticipant { .. }
            | Message::EnsureTournamentBeacon { .. }
            | Message::RemoveTournamentBeacon { .. }
            | Message::QueryTournamentWreck { .. }
            | Message::RemoveTournamentWreck { .. }
            | Message::RemoveUnpilotedShip { .. }
            | Message::RemoveSpawnedShip { .. }
            | Message::GetSceneBody { .. }
            | Message::GetVisibleShips { .. }
            | Message::GetDeploymentBalls { .. }
            | Message::GetAbyssalParticipantPose { .. }
            | Message::Enter(..)
            | Message::Leave { .. }
            | Message::Bind { .. }
            | Message::UpdateState { .. }
            | Message::CrimewatchFlagActive { .. }
            | Message::EmpireSentryOffense { .. }
            | Message::Spawn(..)
            | Message::DetonateGhostSite { .. }
            | Message::GhostExplosion { .. }
            | Message::IncursionPenalty { .. }
            | Message::Destroy { .. }
            | Message::Respawn { .. }
            | Message::ControlStructure { .. } => self.handle_session(message, now),
            Message::HeatProfile { .. }
            | Message::ModuleOverheat { .. }
            | Message::ModuleOffline { .. }
            | Message::RackOverheat { .. }
            | Message::Activate { .. }
            | Message::StructureDamageCandidatesResult { .. }
            | Message::StructureDamageCandidatesFieldResult { .. }
            | Message::ModuleWorkResult { .. }
            | Message::RemoteRepairCycleResult { .. }
            | Message::AdjustCharge { .. }
            | Message::UpdateEffect { .. }
            | Message::BuffState { .. }
            | Message::ShipSpec { .. } => self.handle_fitting(message, now),
            Message::Command { .. } => self.handle_command(message, now),
            Message::LaunchDrone(..)
            | Message::LaunchFighter { .. }
            | Message::FighterOrder { .. }
            | Message::FighterGotoPoint { .. }
            | Message::DroneCommand { .. }
            | Message::DroneWorkResult { .. } => self.handle_fleet(message, now),
            Message::PlaceAsteroid(..)
            | Message::PlaceWreck(..)
            | Message::PlaceContainer(..)
            | Message::ChangeWreck { .. }
            | Message::RemoveWreck { .. }
            | Message::Deployed(..)
            | Message::RemoveDeployed { .. }
            | Message::RemoveCynoBeacon { .. }
            | Message::PlaceStructure(..)
            | Message::RemoveStructure { .. }
            | Message::PlaceWormhole(..)
            | Message::RemoveWormhole { .. }
            | Message::SetStructureState { .. }
            | Message::SetStructureMoonMiningState { .. }
            | Message::UpsertMoonChunk(..)
            | Message::PlaceBattery(..)
            | Message::BatteryTarget { .. }
            | Message::BatteryFire { .. }
            | Message::PlaceForceField(..)
            | Message::RemoveForceField { .. }
            | Message::SetForceFieldAccess { .. }
            | Message::ShipForceFieldPassword { .. }
            | Message::SentryPolicy { .. }
            | Message::SentryBattery { .. }
            | Message::SentryShotAuthorization { .. }
            | Message::SentryPilot { .. }
            | Message::RemoveMoonChunk { .. }
            | Message::PlaceProbe(..)
            | Message::RemoveProbe { .. }
            | Message::PlaceDisruptor(..)
            | Message::PlaceInhibitor(..)
            | Message::PlaceCynoBeacon(..)
            | Message::PlaceObservatory(..)
            | Message::PlaceControlTower(..)
            | Message::PlaceDeadspacePocket(..)
            | Message::PlaceAccelerationGate(..)
            | Message::PlaceCapturePoint(..)
            | Message::PlaceBattlefieldScoreboard(..)
            | Message::TractorWreck { .. }
            | Message::RemoteDecloakPing { .. }
            | Message::SetDisruptorActive { .. }
            | Message::TetherPolicy { .. }
            | Message::PlaceAnalysisBeacon(..)
            | Message::SetAnalysisBeaconState { .. }
            | Message::SetSlimField { .. } => self.handle_world(message, now),
            other => Err(ProtocolError(format!(
                "a message of kind {} is for the host, not the simulation",
                other.kind()
            ))),
        };
        prefix.extend(result?);
        prefix.extend(self.settle_cutoff_fence(now, false)?);
        Ok(prefix)
    }

    /// Applies a host-authorized structure observer transition in the named live scene.
    #[allow(clippy::too_many_arguments)]
    fn control_structure(
        &mut self,
        session_id: SessionId,
        solar_system_id: i32,
        structure_id: i64,
        character_id: i64,
        active: bool,
        control_lease_generation: i64,
        now: i64,
    ) -> Vec<Out> {
        let refused = |reason| {
            vec![Out::Refused {
                session: session_id,
                command: crate::link::COMMAND_STRUCTURE_CONTROL,
                reason,
            }]
        };
        if session_id == 0
            || solar_system_id <= 0
            || structure_id < 0
            || character_id < 0
            || control_lease_generation < 0
            || (active && (structure_id == 0 || character_id == 0))
        {
            return refused("INVALID_CONTROL_STRUCTURE_IDS");
        }
        let scene_key = SceneKey::solar_system(solar_system_id);
        if self.sessions.get(&session_id).is_some_and(|scene| *scene != scene_key)
            || self.widowed.get(&session_id).is_some_and(|scene| *scene != scene_key)
        {
            return refused("CONTROL_STRUCTURE_SYSTEM_MISMATCH");
        }
        let Some(scene) = self.scenes.get_mut(&scene_key) else {
            return refused("NO_SCENE");
        };
        if active
            && let Some(generation) = self.retired_control_leases.remove(&(solar_system_id, structure_id))
        {
            scene
                .control_lease_generations
                .entry(structure_id)
                .and_modify(|current| *current = (*current).max(generation))
                .or_insert(generation);
        }
        let was_controlled = scene.controlled_structure_id(session_id).is_some();
        let previous_controller = active.then(|| scene.controller_of_structure(structure_id)).flatten();
        let outs = scene.control_structure(
            session_id,
            solar_system_id,
            structure_id,
            character_id,
            active,
            control_lease_generation,
            now,
        );
        if !outs.iter().any(|out| {
            matches!(
                out,
                Out::Accepted { session, command, .. }
                    if *session == session_id && *command == crate::link::COMMAND_STRUCTURE_CONTROL
            )
        }) {
            return outs;
        }
        if active {
            self.sessions.insert(session_id, scene_key);
            self.widowed.remove(&session_id);
            if let Some(previous) = previous_controller.filter(|previous| *previous != session_id) {
                if scene.contains(previous) {
                    self.sessions.insert(previous, scene_key);
                    self.widowed.remove(&previous);
                } else if scene.awaiting_respawn(previous) {
                    self.sessions.remove(&previous);
                    self.widowed.insert(previous, scene_key);
                } else {
                    scene.forget_widow(previous);
                    self.sessions.remove(&previous);
                    self.widowed.remove(&previous);
                }
            }
        } else if was_controlled {
            if scene.contains(session_id) {
                self.sessions.insert(session_id, scene_key);
                self.widowed.remove(&session_id);
            } else if scene.awaiting_respawn(session_id) {
                self.sessions.remove(&session_id);
                self.widowed.insert(session_id, scene_key);
            } else {
                scene.forget_widow(session_id);
                self.sessions.remove(&session_id);
                self.widowed.remove(&session_id);
            }
        }
        outs
    }

    /// A pilot's session in space: its arrival and departure, its ship's destruction and respawn.
    fn handle_session(&mut self, message: Message, now: i64) -> Result<Vec<Message>, ProtocolError> {
        let outs = match message {
            Message::Hello { .. } => {
                return Ok(vec![Message::HelloAck { version: PROTOCOL_VERSION, poll_hz: POLL_HZ }]);
            }
            Message::EnsureAbyssalScene { request_id, spec } => {
                return Ok(self.ensure_abyssal_scene(request_id, spec, now));
            }
            Message::EnsureAirObject { request_id, object } => {
                let result = self
                    .scenes
                    .get_mut(&object.body.scene)
                    .ok_or_else(|| "AIR_SCENE_NOT_FOUND".to_string())
                    .and_then(|scene| scene.ensure_air_object(*object, now));
                let (mut messages, outcome) = match result {
                    Ok(out) => (Self::messages(out), Ok(())),
                    Err(error) => (Vec::new(), Err(error)),
                };
                messages.push(Message::EnsureAbyssalSceneObjectReply { request_id, outcome });
                return Ok(messages);
            }
            Message::EnsureAbyssalSceneObject { request_id, object } => {
                return Ok(self.ensure_abyssal_scene_object(request_id, object, now));
            }
            Message::EnsureAbyssalEnvironmentObject { request_id, object } => {
                return Ok(self.ensure_abyssal_environment_object(request_id, *object, now));
            }
            Message::RefreshAbyssalNpc { request_id, scene, session_id, ship, identity } => {
                return Ok(self.refresh_abyssal_npc(request_id, scene, session_id, *ship, *identity, now));
            }
            Message::EnsureAbyssalRewardCache { request_id, cache } => {
                return Ok(self.ensure_abyssal_reward_cache(request_id, cache, now));
            }
            Message::EnsureAbyssalLootContainer { request_id, content_id, placement } => {
                return self.ensure_abyssal_loot_container(request_id, content_id, *placement, now);
            }
            Message::MoveAbyssalParticipant {
                request_id,
                ship_id,
                source,
                destination,
                preserve_source_pose,
                session_handoff,
                position,
                direction,
            } => {
                return Ok(self.move_abyssal_participant(
                    AbyssalParticipantMove {
                        request_id,
                        ship_id,
                        source_key: source,
                        destination_key: destination,
                        preserve_source_pose,
                        session_handoff,
                        position,
                        direction,
                    },
                    now,
                ));
            }
            Message::RebindAbyssalSession { request_id, session_id, ship_id, scene } => {
                return Ok(self.rebind_abyssal_session(request_id, session_id, ship_id, scene, now));
            }
            Message::RemoveAbyssalScene { request_id, scene, settled_npc_ids, settled_loot_ids } => {
                return Ok(self.remove_abyssal_scene(
                    request_id,
                    scene,
                    settled_npc_ids,
                    settled_loot_ids,
                    now,
                ));
            }
            Message::EnsureAbyssalTracePublished { request_id, actor_session_id, trace } => {
                return Ok(self.ensure_abyssal_trace(request_id, actor_session_id, trace, now));
            }
            Message::RemoveAbyssalTrace { request_id, solar_system_id, item_id } => {
                return Ok(self.remove_abyssal_trace(request_id, solar_system_id, item_id, now));
            }
            Message::RemoveAbyssalParticipant { request_id, scene, ship_id } => {
                return Ok(self.remove_abyssal_participant(request_id, scene, ship_id, now));
            }
            Message::EnsureTournamentBeacon {
                request_id,
                scene,
                item_id,
                type_id,
                group_id,
                category_id,
                owner_id,
                graphic_id,
                name,
                position,
                radius,
            } => {
                return Ok(self.ensure_tournament_beacon(
                    request_id,
                    scene,
                    item_id,
                    type_id,
                    group_id,
                    category_id,
                    owner_id,
                    graphic_id,
                    name,
                    position,
                    radius,
                    now,
                ));
            }
            Message::RemoveTournamentBeacon { request_id, scene, item_id } => {
                return Ok(self.remove_tournament_beacon(request_id, scene, item_id, now));
            }
            Message::QueryTournamentWreck { request_id, scene, item_id } => {
                return Ok(self.tournament_wreck(request_id, scene, item_id, None, now));
            }
            Message::RemoveTournamentWreck {
                request_id,
                scene,
                item_id,
                owner_id,
                launcher_id,
                type_id,
                center,
                radius,
            } => {
                return Ok(self.tournament_wreck(
                    request_id,
                    scene,
                    item_id,
                    Some((owner_id, launcher_id, type_id, center, radius)),
                    now,
                ));
            }
            Message::RemoveUnpilotedShip { request_id, scene, ship_id } => {
                return Ok(self.remove_unpiloted_ship(request_id, scene, ship_id, now));
            }
            Message::RemoveSpawnedShip { request_id, solar_system_id, ship_id } => {
                let outs = self.scenes.get_mut(&SceneKey::solar_system(solar_system_id)).and_then(|scene| {
                    let session = scene.session_of(ship_id)?;
                    if !crate::npc::is_npc_session(session) || scene.drones.contains_key(&session) {
                        return None;
                    }
                    let mut out = scene.leave(session, Departure::Docked, now)?;
                    out.extend(scene.remove_sim_damageable_entity(ship_id));
                    Some(out)
                });
                let removed = outs.is_some();
                let mut messages = Self::messages(outs.unwrap_or_default());
                messages.push(Message::RemoveSpawnedShipReply {
                    request_id,
                    solar_system_id,
                    ship_id,
                    removed,
                });
                return Ok(messages);
            }
            Message::MovePublicParticipant {
                request_id,
                operation_id,
                session_id,
                ship_id,
                source,
                destination,
                use_anchor,
                position,
                direction,
            } => {
                return Ok(self.move_public_participant(
                    request_id,
                    operation_id,
                    session_id,
                    ship_id,
                    source,
                    destination,
                    use_anchor,
                    position,
                    direction,
                    now,
                ));
            }
            Message::GetVisibleShips { request_id, session_id, scene, ship_id, same_grid } => {
                let ship_ids = if self.sessions.get(&session_id) == Some(&scene) {
                    self.scenes.get(&scene).map_or_else(Vec::new, |scene| {
                        if same_grid {
                            scene.same_grid_ship_ids(session_id, ship_id)
                        } else {
                            scene.visible_ship_ids(session_id, ship_id)
                        }
                    })
                } else {
                    Vec::new()
                };
                return Ok(vec![Message::GetVisibleShipsReply { request_id, ship_ids }]);
            }
            Message::GetSceneBody { request_id, scene, item_id } => {
                return Ok(self.get_scene_body(request_id, scene, item_id));
            }
            Message::GetDeploymentBalls { request_id, scene } => {
                return Ok(self.get_deployment_balls(request_id, scene, now));
            }
            Message::GetAbyssalParticipantPose { request_id, scene, ship_id } => {
                return Ok(self.get_abyssal_participant_pose(request_id, scene, ship_id, now));
            }
            Message::EnterPublicParticipant { request_id, operation_id, enter } => {
                return Ok(self.enter_public_participant(request_id, operation_id, enter, now));
            }
            Message::Enter(enter) => return Ok(self.enter(*enter, now)),
            Message::Leave { session_id, why } => {
                let why = match why {
                    0 => Departure::Docked,
                    1 => Departure::LoggedOff,
                    2 => Departure::Jumped,
                    3 => Departure::Ejected,
                    4 => Departure::Boarded,
                    5 => Departure::CombatLogoff,
                    6 => Departure::Stored,
                    _ => Departure::Boarded,
                };
                let preserve_client_ballpark = self.scene_of(session_id).is_some_and(|scene| {
                    why == Departure::Stored
                        || (matches!(why, Departure::Ejected | Departure::Boarded)
                            && scene.is_bound(session_id))
                });
                let mut told = match self.scene_of(session_id) {
                    Some(scene) => scene.leave(session_id, why, now).unwrap_or_default(),
                    None => Vec::new(),
                };
                if preserve_client_ballpark {
                    if let Some(system) = self.sessions.remove(&session_id) {
                        self.widowed.insert(session_id, system);
                    }
                } else {
                    told.extend(self.forget(session_id));
                }
                told
            }
            Message::Bind { session_id } => match self.scene_of(session_id) {
                Some(scene) => {
                    let mut out = scene.bind(session_id, now);
                    out.extend(scene.abyssal_environment_fx(session_id, None, now, true));
                    out.push(Out::Accepted {
                        session: session_id,
                        command: crate::link::COMMAND_BIND_BALLPARK,
                        at: now,
                    });
                    out
                }
                None => vec![Out::Refused {
                    session: session_id,
                    command: crate::link::COMMAND_BIND_BALLPARK,
                    reason: "NO_SHIP_IN_SPACE",
                }],
            },
            Message::UpdateState { session_id } => self
                .scene_of(session_id)
                .map(|s| {
                    let mut out = s.update_state(session_id, now);
                    out.extend(s.abyssal_environment_fx(session_id, None, now, true));
                    out
                })
                .unwrap_or_default(),
            Message::CrimewatchFlagActive { session_id, is_criminal, expires_at_unix_ms } => self
                .scene_of(session_id)
                .map(|scene| {
                    scene.crimewatch_flag_active(session_id, is_criminal, expires_at_unix_ms, now);
                    Vec::new()
                })
                .unwrap_or_default(),
            Message::EmpireSentryOffense { session_id } => self
                .scene_of(session_id)
                .map(|scene| {
                    scene.queue_empire_sentry_offense(session_id);
                    Vec::new()
                })
                .unwrap_or_default(),
            Message::ControlStructure {
                session_id,
                solar_system_id,
                structure_id,
                character_id,
                active,
                control_lease_generation,
            } => self.control_structure(
                session_id,
                solar_system_id,
                structure_id,
                character_id,
                active,
                control_lease_generation,
                now,
            ),
            Message::Spawn(spawn) => return Ok(self.spawn(*spawn, now)),
            Message::DetonateGhostSite { site_id, solar_system_id, positions } => {
                if let Some(survivors) = self.ghost_detonations.get(&site_id) {
                    return Ok(vec![Message::DetonateGhostSiteReply {
                        site_id,
                        applied: true,
                        survivors: survivors.clone(),
                    }]);
                }
                let Some(scene) = self
                    .scenes
                    .get_mut(&SceneKey::solar_system(solar_system_id))
                    .filter(|scene| !scene.player_sessions().is_empty())
                else {
                    return Ok(vec![Message::DetonateGhostSiteReply {
                        site_id,
                        applied: false,
                        survivors: Vec::new(),
                    }]);
                };

                let (hits, survivors) = scene.ghost_explosion(&positions, now);
                self.forget_the_destroyed(&hits);
                let mut messages = Self::messages(hits);
                self.ghost_detonations.insert(site_id, survivors.clone());
                messages.push(Message::DetonateGhostSiteReply { site_id, applied: true, survivors });
                return Ok(messages);
            }
            Message::GhostExplosion { solar_system_id, position } => self
                .scenes
                .get_mut(&SceneKey::solar_system(solar_system_id))
                .map_or_else(Vec::new, |scene| scene.ghost_explosion(&[position], now).0),
            Message::IncursionPenalty { solar_system_id, penalty } => {
                if let Some(scene) = self.scenes.get_mut(&SceneKey::solar_system(solar_system_id)) {
                    scene.incursion_penalty = penalty;
                }
                Vec::new()
            }
            Message::Destroy { ship_id, credit } => {
                let target = self
                    .scenes
                    .values_mut()
                    .find_map(|scene| scene.session_of(ship_id).map(|session| (scene, session)));
                match target {
                    Some((scene, session)) => scene.destroy_credited(session, credit, None, now),
                    None => Vec::new(),
                }
            }
            Message::Respawn { session_id, ship, position, direction } => {
                let reply = |outcome| vec![Message::EnterReply { session_id, outcome }];
                let Some(system) = self
                    .widowed
                    .get(&session_id)
                    .copied()
                    .or_else(|| self.sessions.get(&session_id).copied())
                else {
                    return Ok(reply(Err(format!("NOT_DESTROYED {session_id}"))));
                };
                let Some(scene) = self.scenes.get_mut(&system) else {
                    return Ok(reply(Err(format!("NO_SCENE {session_id}"))));
                };
                let (position, direction) = (
                    Vec3::new(position[0], position[1], position[2]),
                    Vec3::new(direction[0], direction[1], direction[2]),
                );
                let respawned = scene.respawn(session_id, *ship, position, direction, now);
                if respawned.is_ok() {
                    self.widowed.remove(&session_id);
                    self.sessions.insert(session_id, system);
                }
                return Ok(match respawned {
                    // the answer comes after what the pilot is told, so that the host goes on when the client has been sent the ball
                    Ok(told) => {
                        let mut messages = Self::messages(told);
                        messages.extend(reply(Ok(())));
                        messages
                    }
                    Err(SceneError::NotDestroyed(_)) => reply(Err(format!("NOT_DESTROYED {session_id}"))),
                    Err(SceneError::AlreadyInSpace(_)) => {
                        reply(Err(format!("ALREADY_IN_SPACE {session_id}")))
                    }
                    Err(SceneError::UnknownStation(station)) => {
                        reply(Err(format!("UNKNOWN_STATION {station}")))
                    }
                });
            }
            _ => unreachable!("handle sends only the session messages here"),
        };
        self.forget_the_destroyed(&outs);
        Ok(Self::messages(outs))
    }

    /// The ship's fittings: heat, modules, charges and the answers to their work cycles.
    fn handle_fitting(&mut self, message: Message, now: i64) -> Result<Vec<Message>, ProtocolError> {
        let outs = match message {
            Message::HeatProfile { session_id, profile } => self
                .scene_of(session_id)
                .and_then(|scene| scene.set_heat_profile(session_id, profile, now).ok())
                .unwrap_or_default(),
            Message::ModuleOverheat { session_id, module_id, active } => self
                .scene_of(session_id)
                .and_then(|scene| scene.set_module_overheat(session_id, module_id, active, now).ok())
                .unwrap_or_default(),
            Message::ModuleOffline { session_id, module_id } => self
                .scene_of(session_id)
                .map(|scene| {
                    let mut out = scene.offline_overheat(session_id, module_id, now);
                    out.extend(scene.offline_module(session_id, module_id, now));
                    out
                })
                .unwrap_or_default(),
            Message::RackOverheat { session_id, rack, active } => self
                .scene_of(session_id)
                .and_then(|scene| scene.set_rack_overheat(session_id, rack, active, now).ok())
                .map(|(_, out)| out)
                .unwrap_or_default(),
            Message::Activate { session_id, effect } => match self.ability_scene(session_id) {
                Some(scene) => scene.activate(session_id, *effect, now),
                None => vec![Out::Refused { session: session_id, command: 17, reason: "NO_SHIP_IN_SPACE" }],
            },
            Message::StructureDamageCandidatesResult {
                session_id,
                structure_id,
                module_id,
                effect_id,
                activation_nonce,
                control_lease_generation,
                cycle_id,
                pulse_hop_ordinal,
                allowed_target_ids,
            } => self
                .scene_of(session_id)
                .map(|scene| {
                    scene.structure_damage_candidates_result(
                        session_id,
                        structure_id,
                        module_id,
                        effect_id,
                        activation_nonce,
                        control_lease_generation,
                        cycle_id,
                        pulse_hop_ordinal,
                        &allowed_target_ids,
                        now,
                    )
                })
                .unwrap_or_default(),
            Message::StructureDamageCandidatesFieldResult {
                session_id,
                structure_id,
                module_id,
                effect_id,
                activation_nonce,
                control_lease_generation,
                cycle_id,
                pulse_hop_ordinal,
                allowed_target_ids,
                field_moved_target_ids,
                field_held_target_ids,
            } => self
                .scene_of(session_id)
                .map(|scene| {
                    scene.structure_field_damage_candidates_result(
                        session_id,
                        structure_id,
                        module_id,
                        effect_id,
                        activation_nonce,
                        control_lease_generation,
                        cycle_id,
                        pulse_hop_ordinal,
                        &allowed_target_ids,
                        &field_moved_target_ids,
                        &field_held_target_ids,
                        now,
                    )
                })
                .unwrap_or_default(),
            Message::ModuleWorkResult {
                session_id,
                module_id,
                target_id,
                cycle_id,
                accepted,
                reason,
                units_remaining,
                delivered_units: _,
                complete,
                depleted_units,
            } => {
                // a granted cycle moves the rock's stock and tells the other miners while the cycle is still parked; then the module takes its answer
                let mut told = if accepted {
                    self.scene_of(session_id)
                        .map(|scene| {
                            scene.module_mined(
                                session_id,
                                module_id,
                                target_id,
                                cycle_id,
                                (units_remaining, depleted_units),
                                now,
                            )
                        })
                        .unwrap_or_default()
                } else {
                    Vec::new()
                };
                told.extend(
                    self.scene_of(session_id)
                        .map(|scene| {
                            scene.module_work_result(
                                session_id,
                                module_id,
                                ModuleWorkAnswer {
                                    target_id,
                                    cycle_id,
                                    accepted,
                                    reason: &reason,
                                    depleted: complete,
                                },
                                now,
                            )
                        })
                        .unwrap_or_default(),
                );
                told
            }
            Message::RemoteRepairCycleResult {
                session_id,
                module_id,
                target_id,
                cycle_id,
                accepted,
                reason: _,
                amount,
            } => self
                .scene_of(session_id)
                .map(|scene| {
                    scene.remote_repair_cycle_result(
                        session_id, module_id, target_id, cycle_id, accepted, amount,
                    )
                })
                .unwrap_or_default(),
            Message::AdjustCharge { request_id, session_id, module_id, charge_type, op } => {
                match self.scene_of(session_id) {
                    Some(scene) => {
                        scene.adjust_charge(request_id, session_id, module_id, charge_type, op, now)
                    }
                    // a session that is not in space has no gun that runs: the host has its rounds
                    None => vec![Out::ChargeAdjusted {
                        session: session_id,
                        request_id,
                        running: false,
                        before: 0,
                        after: 0,
                        charge_type: 0,
                        removed_wear: None,
                    }],
                }
            }
            Message::UpdateEffect {
                session_id,
                module_id,
                duration_ms,
                capacitor_need,
                turret,
                changes,
                action,
                fallback_capacitor_need,
                off,
            } => {
                match self.scene_of(session_id) {
                    Some(scene) => scene.update_effect(
                        session_id,
                        module_id,
                        crate::modules::PendingUpdate {
                            duration_ms,
                            capacitor_need,
                            turret: turret.map(|t| *t),
                            action,
                            fallback_capacitor_need,
                            changes,
                        },
                        off.map(|numbers| *numbers),
                    ),
                    // a session that is not in space has no effect that runs to refresh
                    None => Vec::new(),
                }
            }
            Message::BuffState { session_id, ship_id, entries } => match self.scene_of(session_id) {
                Some(scene) => scene.set_buffs(session_id, ship_id, entries, now),
                // a session that is not in space has no ship whose buffs to tell
                None => Vec::new(),
            },
            Message::ShipSpec { session_id, ship, charge_gj, drone_weapons } => self
                .scene_of(session_id)
                .map(|s| s.refresh_ship(session_id, *ship, charge_gj, drone_weapons, now))
                .unwrap_or_default(),
            _ => unreachable!("handle sends only the fitting messages here"),
        };
        self.forget_the_destroyed(&outs);
        Ok(Self::messages(outs))
    }

    /// Verify both ends before acknowledging a transit and letting the Host debit its mass.
    fn jump_destination_ready(&self, command: &Command, now: i64) -> bool {
        match *command {
            Command::StructureJump { destination_system, destination_structure_id, .. } => self
                .scenes
                .get(&SceneKey::solar_system(destination_system))
                .is_some_and(|scene| scene.structure_body(destination_structure_id).is_some()),
            Command::CynoJump { destination_system, field_id, .. }
            | Command::BridgeJump { destination_system, field_id, .. }
            | Command::ConduitJump { destination_system, field_id, .. } => self
                .scenes
                .get(&SceneKey::solar_system(destination_system))
                .is_some_and(|scene| scene.jump_field_position(field_id, now).is_some()),
            _ => true,
        }
    }

    fn wormhole_destination_ready(&self, session_id: u64, end_id: i64) -> bool {
        let Some(source) = self.sessions.get(&session_id).and_then(|key| self.scenes.get(key)) else {
            return true; // The normal command handler reports that the pilot is missing.
        };
        let Some(Detail::Wormhole { destination_system, destination_end, .. }) =
            source.system().body(end_id).map(|body| &body.detail)
        else {
            return true; // Includes normal stargates.
        };
        let destination = SceneKey::solar_system(*destination_system);
        *destination_system != source.system().id
            && self.scenes.get(&destination).is_some_and(|scene| {
                matches!(
                    scene.system().body(*destination_end).map(|body| &body.detail),
                    Some(Detail::Wormhole { destination_system, destination_end, .. })
                        if *destination_system == source.system().id && *destination_end == end_id
                )
            })
    }

    /// A pilot's commands to its ship, by their command codes.
    fn handle_command(&mut self, message: Message, now: i64) -> Result<Vec<Message>, ProtocolError> {
        // Commands and scene polling share the scene clock. Clock activation remains
        // disabled until every scene route and cross-scene timer is translated.
        let now = match &message {
            Message::Command { session_id, command, .. }
                if *command != crate::link::COMMAND_DEPART_NPC_IF_NOT_TACKLED =>
            {
                self.sessions
                    .get(session_id)
                    .map(|scene| self.scene_clocks.observe(*scene, now))
                    .unwrap_or(now)
            }
            _ => now,
        };
        let mut outs = match message {
            Message::Command { session_id, command: 16, args } => {
                match (self.ability_scene(session_id), args.as_slice()) {
                    (Some(scene), [module]) if is_id(*module) => {
                        scene.deactivate(session_id, *module as i64, now)
                    }
                    (Some(_), _) => {
                        vec![Out::Refused { session: session_id, command: 16, reason: "UNKNOWN_COMMAND" }]
                    }
                    (None, _) => {
                        vec![Out::Refused { session: session_id, command: 16, reason: "NO_SHIP_IN_SPACE" }]
                    }
                }
            }
            Message::Command { session_id, command: crate::link::COMMAND_REUSE_CONCORD, args } => {
                let (result, mut out) = match args.as_slice() {
                    [system, ship, relocate]
                        if is_id(*system)
                            && *system <= f64::from(i32::MAX)
                            && is_id(*ship)
                            && (*relocate == 0.0 || *relocate == 1.0) =>
                    {
                        let key = SceneKey::solar_system(*system as i32);
                        let at = self.scene_clocks.observe(key, now);
                        self.scenes
                            .get_mut(&key)
                            .map(|scene| scene.reuse_concord(*ship as i64, *relocate == 1.0, at))
                            .unwrap_or_default()
                    }
                    _ => (0, Vec::new()),
                };
                out.push(Out::Accepted {
                    session: session_id,
                    command: crate::link::COMMAND_REUSE_CONCORD,
                    at: result,
                });
                out
            }
            Message::Command { session_id, command: crate::link::COMMAND_CONFIRM_TETHER, args } => {
                let (result, mut out) = match (self.scene_of(session_id), args.as_slice()) {
                    (Some(scene), [ship, structure]) if is_id(*ship) && is_id(*structure) => {
                        scene.confirm_tether(session_id, *ship as i64, *structure as i64, now)
                    }
                    _ => (0, Vec::new()),
                };
                out.push(Out::Accepted {
                    session: session_id,
                    command: crate::link::COMMAND_CONFIRM_TETHER,
                    at: result,
                });
                out
            }
            Message::Command { session_id, command: 39, args } => {
                let pilot = self.scene_of(session_id).and_then(|scene| scene.pilots.get_mut(&session_id));
                match (pilot, args.as_slice()) {
                    (Some(pilot), [ship, instance, seconds])
                        if is_id(*ship)
                            && pilot.ship.spec.ship_id == *ship as i64
                            && is_id(*instance)
                            && *instance > 0.0
                            && seconds.is_finite()
                            && *seconds >= 0.0 =>
                    {
                        let id = *instance as i64;
                        if *seconds > 0.0 {
                            let until = now.saturating_add((*seconds * 10_000_000.0) as i64);
                            pilot.editor_protection = Some((id, until));
                        } else if pilot.editor_protection.is_some_and(|(current, _)| current == id) {
                            pilot.editor_protection = None;
                        }
                        vec![Out::Accepted { session: session_id, command: 39, at: now }]
                    }
                    _ => vec![Out::Refused { session: session_id, command: 39, reason: "NO_SHIP_IN_SPACE" }],
                }
            }
            Message::Command { session_id, command: 18, .. } => match self.scene_of(session_id) {
                Some(scene) => scene.heal(session_id, now),
                None => vec![Out::Refused { session: session_id, command: 18, reason: "NO_SHIP_IN_SPACE" }],
            },
            Message::Command { session_id, command: 19, .. } => match self.scene_of(session_id) {
                Some(scene) => scene.condition(session_id, now),
                None => vec![Out::Refused { session: session_id, command: 19, reason: "NO_SHIP_IN_SPACE" }],
            },
            Message::Command {
                session_id,
                command: crate::link::COMMAND_DEPART_NPC_IF_NOT_TACKLED,
                args,
            } => {
                let command = crate::link::COMMAND_DEPART_NPC_IF_NOT_TACKLED;
                let [system, ship] = args.as_slice() else {
                    return Ok(vec![Message::Refused {
                        session_id,
                        command,
                        reason: "UNKNOWN_COMMAND".into(),
                    }]);
                };
                if !is_id(*system) || *system > i32::MAX as f64 || !is_id(*ship) {
                    return Ok(vec![Message::Refused {
                        session_id,
                        command,
                        reason: "UNKNOWN_COMMAND".into(),
                    }]);
                }
                let scene_key = SceneKey::solar_system(*system as i32);
                let ship_id = *ship as i64;
                let scene_now = self.scene_clocks.observe(scene_key, now);
                let removed = (|| {
                    let scene = self.scenes.get_mut(&scene_key).ok_or("NO_SHIP_IN_SPACE")?;
                    let npc = scene
                        .session_of(ship_id)
                        .filter(|session| is_npc_session(*session) && !scene.drones.contains_key(session))
                        .ok_or("NO_SHIP_IN_SPACE")?;
                    let pilot = scene.pilots.get(&npc).ok_or("NO_SHIP_IN_SPACE")?;
                    if pilot.incoming.scrambled_with(scene.scramble_status(npc))
                        || scene.overlay(npc, ship_id, crate::modules::WARP_SCRAMBLE_STATUS) > 0.0
                    {
                        return Err("WARP_SCRAMBLED");
                    }
                    scene.remove_npc(npc, scene_now).ok_or("NO_SHIP_IN_SPACE")
                })();
                return Ok(match removed {
                    Ok(out) => {
                        let mut messages = Self::messages(out);
                        messages.push(Message::Accepted { session_id, command, at: now });
                        messages
                    }
                    Err(reason) => vec![Message::Refused { session_id, command, reason: reason.into() }],
                });
            }
            Message::Command { session_id, command: 37, args } => {
                match (self.scene_of(session_id), args.as_slice()) {
                    (Some(scene), [unit]) if is_id(*unit) => {
                        scene.start_mobile_jump(session_id, *unit as i64, now)
                    }
                    _ => vec![Out::Refused { session: session_id, command: 37, reason: "INVALID_JUMP_UNIT" }],
                }
            }
            Message::Command { session_id, command: crate::link::COMMAND_MEASURE, args } => {
                match (self.scene_of(session_id), args.as_slice()) {
                    (Some(scene), [target]) if is_id(*target) => vec![Out::Measured {
                        session: session_id,
                        command: crate::link::COMMAND_MEASURE,
                        distance: scene
                            .distance_to_wreck(session_id, *target as i64, now)
                            .or_else(|| scene.distance_to_asteroid(session_id, *target as i64, now))
                            .or_else(|| scene.distance_to_site_container(session_id, *target as i64, now))
                            .or_else(|| scene.measure_ship(session_id, *target as i64, now)),
                    }],
                    (Some(scene), [structure, ship])
                        if is_id(*structure) && *structure > 0.0 && is_id(*ship) && *ship > 0.0 =>
                    {
                        scene.measure_structure_deposit(session_id, *structure as i64, *ship as i64, now)
                    }
                    (Some(_), _) => vec![Out::Refused {
                        session: session_id,
                        command: crate::link::COMMAND_MEASURE,
                        reason: "UNKNOWN_COMMAND",
                    }],
                    (None, _) => vec![Out::Refused {
                        session: session_id,
                        command: crate::link::COMMAND_MEASURE,
                        reason: "NO_SHIP_IN_SPACE",
                    }],
                }
            }
            Message::Command { session_id, command, args } => {
                if let Some(order) = order_of(command, &args) {
                    match self.scene_of(session_id) {
                        Some(scene) => scene.target_order(session_id, order, now),
                        None => {
                            vec![Out::Refused { session: session_id, command, reason: "NO_SHIP_IN_SPACE" }]
                        }
                    }
                } else {
                    match command_of(command, &args) {
                        Some(Command::Jump { gate_id, .. })
                            if !self.wormhole_destination_ready(session_id, gate_id) =>
                        {
                            vec![Out::Refused {
                                session: session_id,
                                command,
                                reason: "DESTINATION_UNAVAILABLE",
                            }]
                        }
                        Some(ref cmd) if !self.jump_destination_ready(cmd, now) => {
                            vec![Out::Refused {
                                session: session_id,
                                command,
                                reason: "DESTINATION_UNAVAILABLE",
                            }]
                        }
                        Some(cmd) => match self.scene_of(session_id) {
                            Some(scene) => scene.command(session_id, cmd, now),
                            None => vec![Out::Refused {
                                session: session_id,
                                command,
                                reason: "NO_SHIP_IN_SPACE",
                            }],
                        },
                        None => {
                            vec![Out::Refused { session: session_id, command, reason: "UNKNOWN_COMMAND" }]
                        }
                    }
                }
            }
            _ => unreachable!("handle sends only the command messages here"),
        };
        let teardown = self.forget_docked(&outs);
        self.forget_the_destroyed(&outs);
        outs.extend(teardown);
        Ok(Self::messages(outs))
    }

    /// Drones and fighters: launched, commanded, and answered for their work cycles.
    fn handle_fleet(&mut self, message: Message, now: i64) -> Result<Vec<Message>, ProtocolError> {
        let outs = match message {
            Message::LaunchDrone(launch) => return Ok(self.launch_drone(*launch, now)),
            Message::LaunchFighter {
                request_id,
                session_id,
                ship,
                graphic_id,
                cruise_fraction,
                squadron_size,
            } => {
                let reply = |outcome| Message::SpawnReply { request_id, outcome };
                let Some(scene) = self.scene_of(session_id) else {
                    return Ok(vec![reply(Err(format!("NO_SHIP {session_id}")))]);
                };
                return Ok(
                    match scene.launch_fighter(
                        session_id,
                        *ship,
                        graphic_id,
                        cruise_fraction,
                        squadron_size,
                        now,
                    ) {
                        Ok((session, told)) => {
                            let mut messages = Self::messages(told);
                            messages.push(reply(Ok(session)));
                            messages
                        }
                        Err(reason) => vec![reply(Err(reason.to_string()))],
                    },
                );
            }
            Message::FighterOrder { session_id, command, target_id, fighter_ids, range } => {
                use crate::fighters::FighterOrder;
                let order = match command {
                    1 => FighterOrder::Orbit { target: target_id, distance: range },
                    2 => FighterOrder::Follow { target: target_id, range },
                    3 => FighterOrder::Stop,
                    4 => FighterOrder::Recall,
                    5 => FighterOrder::Abandon,
                    7 => FighterOrder::Scoop,
                    other => return Err(ProtocolError(format!("unknown fighter order {other}"))),
                };
                // no ship in space: nothing is under this pilot's control, and each squadron is told so
                let Some(scene) = self.scene_of(session_id) else {
                    return Ok(vec![Message::FighterResults {
                        session_id,
                        command,
                        results: fighter_ids
                            .into_iter()
                            .map(|id| (id, "NOT_CONTROLLED".to_string()))
                            .collect(),
                    }]);
                };
                return Ok(Self::messages(scene.fighter_order(session_id, &fighter_ids, order, now)));
            }
            Message::FighterGotoPoint { session_id, fighter_ids, point } => {
                use crate::fighters::FighterOrder;
                // no ship in space: nothing is under this pilot's control, and each squadron is told so (as for the other fighter orders)
                let Some(scene) = self.scene_of(session_id) else {
                    return Ok(vec![Message::FighterResults {
                        session_id,
                        command: 6,
                        results: fighter_ids
                            .into_iter()
                            .map(|id| (id, "NOT_CONTROLLED".to_string()))
                            .collect(),
                    }]);
                };
                return Ok(Self::messages(scene.fighter_order(
                    session_id,
                    &fighter_ids,
                    FighterOrder::GotoPoint { point },
                    now,
                )));
            }
            Message::DroneCommand { session_id, command: 11, target_id, drone_ids, .. } => {
                // The pilot may have left this scene while the inventory transaction was pending.
                let mut out = Vec::new();
                let mut results = Vec::with_capacity(drone_ids.len());
                for drone_id in drone_ids {
                    let mut reason = Some("NOT_CONTROLLED");
                    if let Some(scene) = self.scene_of(session_id)
                        && let Some(drone) = scene.session_of(drone_id)
                        && scene.scoop_pending_for(drone, session_id)
                    {
                        out.extend(scene.finish_scoop(session_id, drone, target_id == 1, now));
                        reason = None;
                    }
                    if reason.is_some() {
                        for scene in self.scenes.values_mut() {
                            if let Some(drone) = scene.session_of(drone_id) {
                                if scene.scoop_pending_for(drone, session_id) {
                                    out.extend(scene.finish_scoop(session_id, drone, target_id == 1, now));
                                    reason = None;
                                } else if target_id == 0 {
                                    // A retried rollback must not recover a live drone as a missing ball.
                                    reason = Some("SCOOP_NOT_PENDING");
                                }
                                break;
                            }
                        }
                    }
                    results.push((drone_id, reason));
                }
                out.push(Out::DroneResults { session: session_id, command: 11, results });
                out
            }
            Message::DroneCommand { session_id, command: 12, target_id, .. } => {
                if let Some(pilot) =
                    self.scene_of(session_id).and_then(|scene| scene.pilots.get_mut(&session_id))
                {
                    pilot.drones_aggressive = target_id != 0;
                }
                vec![Out::DroneResults { session: session_id, command: 12, results: Vec::new() }]
            }
            Message::DroneCommand { session_id, command, target_id, drone_ids, control_range } => {
                let command_id = command;
                let command = match command {
                    1 => DroneCommand::Engage { target: target_id },
                    2 => DroneCommand::ReturnHome,
                    3 => DroneCommand::ReturnBay,
                    4 => DroneCommand::Abandon,
                    5 => DroneCommand::Assist { character_id: target_id },
                    6 => DroneCommand::Guard { character_id: target_id },
                    7 => DroneCommand::MineRepeatedly { target: target_id },
                    8 => DroneCommand::Salvage { target: (target_id > 0).then_some(target_id) },
                    9 => DroneCommand::Reconnect,
                    10 => DroneCommand::Scoop,
                    other => {
                        return Err(ProtocolError(format!("unknown drone command {other}")));
                    }
                };
                match self.scene_of(session_id) {
                    Some(scene) => {
                        scene.drone_command_with_range(session_id, &drone_ids, command, control_range, now)
                    }
                    None => vec![Out::DroneResults {
                        session: session_id,
                        command: command_id,
                        results: drone_ids.into_iter().map(|id| (id, Some("NOT_CONTROLLED"))).collect(),
                    }],
                }
            }
            Message::DroneWorkResult {
                session_id,
                drone_id,
                target_id,
                cycle_id,
                accepted,
                reason: _,
                units_remaining,
                delivered_units: _,
                complete,
                depleted_units,
            } => self
                .scenes
                .values_mut()
                .find(|scene| scene.awaits_drone_work(session_id, drone_id, target_id, cycle_id))
                .map(|scene| {
                    scene.drone_work_result(
                        session_id,
                        drone_id,
                        DroneWorkAnswer {
                            target_id,
                            cycle_id,
                            accepted,
                            units_remaining,
                            complete,
                            depleted_units,
                        },
                        now,
                    )
                })
                .unwrap_or_default(),
            _ => unreachable!("handle sends only the fleet messages here"),
        };
        self.forget_the_destroyed(&outs);
        Ok(Self::messages(outs))
    }

    /// Asteroids, wrecks and containers that the host places in a system or removes from it.
    pub(super) fn handle_world(&mut self, message: Message, now: i64) -> Result<Vec<Message>, ProtocolError> {
        let outs = match message {
            Message::TetherPolicy { session_id, blocked_for_ms, lease_ms, candidates } => self
                .scene_of(session_id)
                .map(|scene| scene.set_tether_policy(session_id, blocked_for_ms, lease_ms, candidates, now))
                .unwrap_or_default(),
            Message::PlaceAsteroid(placement) => {
                match self.scenes.get_mut(&SceneKey::solar_system(placement.solar_system_id)) {
                    Some(scene) => {
                        let p = *placement;
                        scene.place_asteroid(
                            crate::wreck::Asteroid {
                                id: p.asteroid_id,
                                type_id: p.type_id,
                                group_id: p.group_id,
                                category_id: p.category_id,
                                name: p.name,
                                graphic_id: p.graphic_id,
                                position: Vec3::new(p.position[0], p.position[1], p.position[2]),
                                direction: Vec3::new(p.direction[0], p.direction[1], p.direction[2]),
                                radius: p.radius,
                                units_remaining: p.units_remaining,
                            },
                            now,
                        )
                    }
                    None => Vec::new(),
                }
            }
            Message::PlaceWreck(placement) => match self.scenes.get_mut(&placement.scene) {
                Some(scene) => {
                    let placement = *placement;
                    let wreck = Wreck {
                        id: placement.wreck_id,
                        group_id: placement.group_id,
                        kind: placement.kind,
                        position: Vec3::new(
                            placement.position[0],
                            placement.position[1],
                            placement.position[2],
                        ),
                        direction: Vec3::new(
                            placement.direction[0],
                            placement.direction[1],
                            placement.direction[2],
                        ),
                        radius: placement.radius,
                        owner_id: placement.credit.character_id,
                        corporation_id: placement.credit.corporation_id,
                        alliance_id: placement.credit.alliance_id,
                        war_faction_id: placement.credit.war_faction_id,
                        rights: LootRights {
                            character_id: placement.credit.character_id,
                            corporation_id: placement.credit.corporation_id,
                            fleet_id: placement.loot_fleet_id,
                        },
                        abandoned: placement.credit.character_id == 0
                            && placement.credit.corporation_id == 0
                            && placement.loot_fleet_id == 0,
                        launcher_id: placement.launcher_id,
                        is_empty: placement.is_empty,
                        rights_known: !placement.is_empty,
                        anchor: placement.anchor,
                        pull: None,
                        velocity: eve_destiny::Vec3::ZERO,
                        expires_at: if placement.persistent || matches!(placement.group_id, 340 | 448) {
                            // The host expires launched secure containers using their persisted deadline.
                            i64::MAX
                        } else {
                            now + WRECK_LIFETIME
                        },
                    };
                    scene.place_wreck(wreck, now)
                }
                None => Vec::new(),
            },
            Message::Deployed(placement) => {
                let placement = *placement;
                let key = SceneKey::solar_system(placement.solar_system_id);
                if crate::deployable::site_container_category(placement.group_id).is_some()
                    && !self.scenes.contains_key(&key)
                    && let Ok(system) = self.universe.system(placement.solar_system_id)
                {
                    self.scenes.insert(key, self.universe.scene_of(system));
                }
                match self.scenes.get_mut(&key) {
                    Some(scene) => scene.restore_field(placement, now),
                    None => Vec::new(),
                }
            }
            Message::PlaceStructure(structure) => {
                let structure = *structure;
                match self.scenes.get_mut(&SceneKey::solar_system(structure.solar_system_id)) {
                    Some(scene) => scene.place_structure(structure, now),
                    None => match self.universe.system(structure.solar_system_id) {
                        Ok(system) => self
                            .scenes
                            .entry(SceneKey::solar_system(structure.solar_system_id))
                            .or_insert_with(|| self.universe.scene_of(system))
                            .place_structure(structure, now),
                        Err(_) => Vec::new(),
                    },
                }
            }
            Message::RemoveStructure { structure_id } => {
                let target = self.scenes.iter().find_map(|(system, scene)| {
                    scene
                        .structure_index(structure_id)
                        .map(|_| (*system, scene.controller_of_structure(structure_id)))
                });
                let Some((system, controller)) = target else { return Ok(Vec::new()) };
                let told = self
                    .scenes
                    .get_mut(&system)
                    .map(|scene| scene.remove_structure(structure_id, now))
                    .unwrap_or_default();
                if let Some(controller) = controller {
                    if self.scenes.get(&system).is_some_and(|scene| scene.contains(controller)) {
                        self.sessions.insert(controller, system);
                        self.widowed.remove(&controller);
                    } else {
                        if let Some(scene) = self.scenes.get_mut(&system) {
                            scene.forget_widow(controller);
                        }
                        self.sessions.remove(&controller);
                        self.widowed.remove(&controller);
                    }
                }
                told
            }
            Message::PlaceWormhole(wormhole) => {
                // a wormhole end is placed in its system whether or not a ship is there: the host places the ends of a system before a ship enters
                // or arrives in it, and the scene of the system is made for them (a scene with no ship is left as the arrival leaves it)
                let wormhole = *wormhole;
                let system_id = wormhole.solar_system_id;
                let scene_key = SceneKey::solar_system(system_id);
                if !self.scenes.contains_key(&scene_key) {
                    let Ok(system) = self.universe.system(system_id) else { return Ok(Vec::new()) };
                    let scene = self.universe.scene_of(system);
                    self.scenes.insert(scene_key, scene);
                }
                match self.scenes.get_mut(&scene_key) {
                    Some(scene) => scene.place_wormhole(wormhole, now),
                    None => Vec::new(),
                }
            }
            Message::RemoveWormhole { wormhole_id } => self
                .scenes
                .values_mut()
                .find(|scene| scene.wormhole_index(wormhole_id).is_some())
                .map(|scene| scene.remove_wormhole(wormhole_id, now))
                .unwrap_or_default(),
            Message::SetStructureState { solar_system_id, structure_id, status } => {
                match self.scenes.get_mut(&SceneKey::solar_system(solar_system_id)) {
                    Some(scene) => scene.set_structure_state(structure_id, status, now),
                    None => Vec::new(),
                }
            }
            Message::SetStructureMoonMiningState {
                solar_system_id,
                structure_id,
                closest_moon_id,
                modules,
            } => match self.scenes.get_mut(&SceneKey::solar_system(solar_system_id)) {
                Some(scene) => {
                    scene.set_structure_moon_mining_state(structure_id, closest_moon_id, modules, now)
                }
                None => Vec::new(),
            },
            Message::PlaceBattery(battery) => {
                let battery = *battery;
                let battery_id = battery.battery_id;
                let scene_key = SceneKey::solar_system(battery.solar_system_id);
                if !self.scenes.contains_key(&scene_key)
                    && let Ok(system) = self.universe.system(battery.solar_system_id)
                {
                    self.scenes.insert(scene_key, self.universe.scene_of(system));
                }
                let placed = match self.scenes.get_mut(&scene_key) {
                    Some(scene) => scene.place_battery(battery),
                    None => Err("SYSTEM_UNKNOWN"),
                };
                match placed {
                    Ok(told) => std::iter::once(Out::BatteryPlaced { battery_id, reason: String::new() })
                        .chain(told)
                        .collect(),
                    Err(reason) => vec![Out::BatteryPlaced { battery_id, reason: reason.to_owned() }],
                }
            }
            Message::BatteryFire { request_id, battery_id, solar_system_id, on, target } => {
                let order = if on {
                    crate::targeting::BatteryFire::Start(target)
                } else {
                    crate::targeting::BatteryFire::Stop
                };
                let (answer, told) = match self.scenes.get_mut(&SceneKey::solar_system(solar_system_id)) {
                    Some(scene) => scene.battery_fire(battery_id, order, now),
                    // A stop is always accepted: a battery that is not in space has no fire to end.
                    None if !on => (
                        crate::targeting::BatteryFireAnswer { reason: None, active: false, target: 0 },
                        Vec::new(),
                    ),
                    None => (
                        crate::targeting::BatteryFireAnswer {
                            reason: Some("BATTERY_NOT_IN_SPACE"),
                            active: false,
                            target: 0,
                        },
                        Vec::new(),
                    ),
                };
                std::iter::once(Out::BatteryFired {
                    request_id,
                    battery_id,
                    reason: answer.reason.unwrap_or("").to_owned(),
                    active: answer.active,
                    target: answer.target,
                })
                .chain(told)
                .collect()
            }
            Message::BatteryTarget { request_id, battery_id, solar_system_id, order, target } => {
                let order = match order {
                    1 => crate::targeting::BatteryOrder::Lock(target),
                    2 => crate::targeting::BatteryOrder::Remove(target),
                    3 => crate::targeting::BatteryOrder::Clear,
                    4 => crate::targeting::BatteryOrder::Cancel(target),
                    _ => return Ok(Vec::new()),
                };
                let (answer, told) = match self.scenes.get_mut(&SceneKey::solar_system(solar_system_id)) {
                    Some(scene) => scene.battery_order(battery_id, order, now),
                    None => (
                        crate::targeting::BatteryAnswer {
                            reason: Some("BATTERY_NOT_IN_SPACE"),
                            pending: false,
                            targets: Vec::new(),
                        },
                        Vec::new(),
                    ),
                };
                std::iter::once(Out::BatteryTargets {
                    request_id,
                    battery_id,
                    reason: answer.reason.unwrap_or("").to_owned(),
                    pending: answer.pending,
                    targets: answer.targets,
                })
                .chain(told)
                .collect()
            }
            Message::UpsertMoonChunk(chunk) => {
                let chunk = *chunk;
                let system_id = chunk.solar_system_id;
                let scene_key = SceneKey::solar_system(system_id);
                if !self.scenes.contains_key(&scene_key) {
                    let Ok(system) = self.universe.system(system_id) else { return Ok(Vec::new()) };
                    self.scenes.insert(scene_key, self.universe.scene_of(system));
                }
                self.scenes
                    .get_mut(&scene_key)
                    .map(|scene| scene.upsert_moon_chunk(chunk, now))
                    .unwrap_or_default()
            }
            Message::RemoveMoonChunk { solar_system_id, chunk_id, effect } => {
                match self.scenes.get_mut(&SceneKey::solar_system(solar_system_id)) {
                    Some(scene) => scene.remove_moon_chunk(chunk_id, effect, now),
                    None => Vec::new(),
                }
            }
            Message::PlaceProbe(probe) => {
                let probe = *probe;
                match self.scenes.get_mut(&SceneKey::solar_system(probe.solar_system_id)) {
                    Some(scene) => scene.place_probe(probe, now),
                    None => Vec::new(),
                }
            }
            Message::RemoveProbe { probe_id } => self
                .scenes
                .values_mut()
                .find(|scene| scene.deployables.contains_key(&probe_id))
                .map(|scene| scene.remove_probe(probe_id, now))
                .unwrap_or_default(),
            Message::PlaceDisruptor(disruptor) => {
                let disruptor = *disruptor;
                match self.scenes.get_mut(&SceneKey::solar_system(disruptor.solar_system_id)) {
                    Some(scene) => scene.place_disruptor(disruptor, now),
                    None => Vec::new(),
                }
            }
            Message::PlaceAnalysisBeacon(beacon) => {
                let beacon = *beacon;
                match self.scenes.get_mut(&SceneKey::solar_system(beacon.solar_system_id)) {
                    Some(scene) => scene.place_analysis_beacon(beacon, now),
                    None => Vec::new(),
                }
            }
            Message::SetAnalysisBeaconState { deployable_id, state } => self
                .scenes
                .values_mut()
                .find(|scene| scene.deployables.contains_key(&deployable_id))
                .map(|scene| scene.set_analysis_beacon_state(deployable_id, state, now))
                .unwrap_or_default(),
            Message::SetSlimField {
                item_id,
                name,
                value: crate::link::SlimValue::Int(count),
                recipient: None,
            } if name == "kills" => self
                .scenes
                .values_mut()
                .find_map(|scene| scene.session_of(item_id).map(|session| (scene, session)))
                .map(|(scene, session)| scene.set_kill_marks(session, count, now))
                .unwrap_or_default(),
            Message::SetSlimField { item_id, name, value, recipient } => {
                if name == "cosmeticsItems" && recipient.is_none() {
                    self.scenes
                        .values_mut()
                        .find_map(|scene| scene.session_of(item_id).map(|session| (scene, session)))
                        .map(|(scene, session)| scene.set_ship_logos(session, value, now))
                        .unwrap_or_default()
                } else if recipient.is_none()
                    && name == "name"
                    && let crate::link::SlimValue::Text(label) = &value
                    && let Some(scene) = self.scenes.values_mut().find(|scene| scene.wreck(item_id).is_some())
                {
                    scene.rename_container(item_id, label, now)
                } else if recipient.is_none()
                    && let Some(scene) =
                        self.scenes.values_mut().find(|scene| scene.wormhole_index(item_id).is_some())
                {
                    scene.set_wormhole_slim_field(item_id, name, value, now)
                } else if recipient.is_none()
                    && let Some(scene) =
                        self.scenes.values_mut().find(|scene| scene.structure_index(item_id).is_some())
                {
                    scene.set_structure_slim_field(item_id, name, value, now)
                } else {
                    self.scenes
                        .values_mut()
                        .find(|scene| scene.deployables.contains_key(&item_id))
                        .map(|scene| scene.set_slim_field_for(item_id, name, value, recipient, now))
                        .unwrap_or_default()
                }
            }
            Message::PlaceCynoBeacon(beacon) => {
                let beacon = *beacon;
                match self.scenes.get_mut(&SceneKey::solar_system(beacon.solar_system_id)) {
                    Some(scene) => scene.place_cyno_beacon(beacon, now),
                    None => Vec::new(),
                }
            }
            Message::PlaceObservatory(observatory) => {
                let observatory = *observatory;
                match self.scenes.get_mut(&SceneKey::solar_system(observatory.solar_system_id)) {
                    Some(scene) => scene.place_observatory(observatory, now),
                    None => Vec::new(),
                }
            }
            Message::PlaceForceField(field) => {
                let field = *field;
                let field_id = field.field_id;
                let scene_key = SceneKey::solar_system(field.solar_system_id);
                if !self.scenes.contains_key(&scene_key)
                    && let Ok(system) = self.universe.system(field.solar_system_id)
                {
                    self.scenes.insert(scene_key, self.universe.scene_of(system));
                }
                let placed = match self.scenes.get_mut(&scene_key) {
                    // a pilot already admitted inside the new field takes its harmonic at once, and one left outside it loses none
                    Some(scene) => scene.place_force_field(field, now).map(|mut told| {
                        told.extend(scene.refresh_all_force_field_harmonics(now));
                        told
                    }),
                    None => Err("SYSTEM_UNKNOWN"),
                };
                match placed {
                    Ok(told) => std::iter::once(Out::ForceFieldPlaced { field_id, reason: String::new() })
                        .chain(told)
                        .collect(),
                    Err(reason) => vec![Out::ForceFieldPlaced { field_id, reason: reason.to_owned() }],
                }
            }
            Message::RemoveForceField { tower_id, solar_system_id } => {
                let removed = match self.scenes.get_mut(&SceneKey::solar_system(solar_system_id)) {
                    // a pilot that was inside the field takes its harmonic away with it
                    Some(scene) => scene.remove_force_field(tower_id, now).map(|mut told| {
                        told.extend(scene.refresh_all_force_field_harmonics(now));
                        told
                    }),
                    None => Err("FORCE_FIELD_NOT_IN_SPACE"),
                };
                match removed {
                    Ok(told) => std::iter::once(Out::ForceFieldRemoved { tower_id, reason: String::new() })
                        .chain(told)
                        .collect(),
                    Err(reason) => vec![Out::ForceFieldRemoved { tower_id, reason: reason.to_owned() }],
                }
            }
            Message::SetForceFieldAccess {
                tower_id,
                solar_system_id,
                corporation_id,
                alliance_id,
                allow_corporation,
                allow_alliance,
            } => {
                let scene_key = SceneKey::solar_system(solar_system_id);
                if !self.scenes.contains_key(&scene_key)
                    && let Ok(system) = self.universe.system(solar_system_id)
                {
                    self.scenes.insert(scene_key, self.universe.scene_of(system));
                }
                match self.scenes.get_mut(&scene_key) {
                    Some(scene) => {
                        let access = crate::scene::force_field::Access {
                            corporation_id,
                            alliance_id,
                            allow_corporation,
                            allow_alliance,
                        };
                        scene.set_force_field_access(tower_id, access);
                        scene.refresh_all_force_field_harmonics(now)
                    }
                    None => Vec::new(),
                }
            }
            Message::SentryPolicy {
                tower_id,
                solar_system_id,
                online,
                standing,
                security_status,
                war,
                high_security,
                owner_corporation_id,
                owner_alliance_id,
            } => {
                let scene_key = SceneKey::solar_system(solar_system_id);
                if !self.scenes.contains_key(&scene_key)
                    && let Ok(system) = self.universe.system(solar_system_id)
                {
                    self.scenes.insert(scene_key, self.universe.scene_of(system));
                }
                if let Some(scene) = self.scenes.get_mut(&scene_key) {
                    scene.set_sentry_policy(crate::targeting::SentryPolicy {
                        tower_id,
                        online,
                        standing,
                        security_status,
                        war,
                        high_security,
                        owner_corporation_id,
                        owner_alliance_id,
                    });
                }
                Vec::new()
            }
            Message::SentryShotAuthorization {
                request_id,
                battery_id,
                solar_system_id,
                charge_type_id,
                damage,
            } => {
                if let Some(scene) = self.scenes.get_mut(&SceneKey::solar_system(solar_system_id)) {
                    scene.authorize_sentry_shot(battery_id, request_id, charge_type_id, damage, now)
                } else {
                    Vec::new()
                }
            }
            Message::SentryBattery { battery_id, solar_system_id, tower_id, shot } => {
                if let Some(scene) = self.scenes.get_mut(&SceneKey::solar_system(solar_system_id)) {
                    scene.bind_sentry_battery(battery_id, tower_id);
                    if let Some(battery) = scene.batteries.get_mut(&battery_id) {
                        battery.shot = shot;
                    }
                }
                Vec::new()
            }
            Message::SentryPilot {
                tower_id,
                solar_system_id,
                ship_id,
                corporation_id,
                alliance_id,
                security_status,
                standing,
                at_war,
                retaliate_until,
            } => {
                let scene_key = SceneKey::solar_system(solar_system_id);
                if !self.scenes.contains_key(&scene_key)
                    && let Ok(system) = self.universe.system(solar_system_id)
                {
                    self.scenes.insert(scene_key, self.universe.scene_of(system));
                }
                if let Some(scene) = self.scenes.get_mut(&scene_key) {
                    // a pilot with no valid ship id is not a pilot the host names: it changes nothing
                    if ship_id > 0 {
                        scene.set_sentry_pilot(
                            tower_id,
                            Some(crate::targeting::SentryPilot {
                                ship_id,
                                corporation_id,
                                alliance_id,
                                security_status,
                                standing,
                                at_war,
                                retaliate_until,
                            }),
                        );
                    }
                }
                Vec::new()
            }
            Message::ShipForceFieldPassword { session_id, tower_id, solar_system_id, matched } => {
                match self.scenes.get_mut(&SceneKey::solar_system(solar_system_id)) {
                    Some(scene) => {
                        scene.set_force_field_password(session_id, tower_id, matched);
                        scene.refresh_force_field_harmonic(session_id, now)
                    }
                    None => Vec::new(),
                }
            }
            Message::PlaceControlTower(tower) => {
                let tower = *tower;
                match self.scenes.get_mut(&SceneKey::solar_system(tower.solar_system_id)) {
                    Some(scene) => scene.place_control_tower(tower, now),
                    None => Vec::new(),
                }
            }
            Message::PlaceDeadspacePocket(pocket) => {
                let pocket = *pocket;
                match self.scenes.get_mut(&SceneKey::solar_system(pocket.solar_system_id)) {
                    Some(scene) => scene.place_deadspace_pocket(pocket, now),
                    None => Vec::new(),
                }
            }
            Message::PlaceAccelerationGate(gate) => {
                let gate = *gate;
                match self.scenes.get_mut(&SceneKey::solar_system(gate.solar_system_id)) {
                    Some(scene) => scene.place_acceleration_gate(gate, now),
                    None => Vec::new(),
                }
            }
            Message::PlaceCapturePoint(point) => {
                let point = *point;
                match self.scenes.get_mut(&SceneKey::solar_system(point.solar_system_id)) {
                    Some(scene) => scene.place_capture_point(point, now),
                    None => Vec::new(),
                }
            }
            Message::PlaceBattlefieldScoreboard(scoreboard) => {
                let scoreboard = *scoreboard;
                match self.scenes.get_mut(&SceneKey::solar_system(scoreboard.solar_system_id)) {
                    Some(scene) => scene.place_battlefield_scoreboard(scoreboard, now),
                    None => Vec::new(),
                }
            }
            Message::TractorWreck { solar_system_id, wreck_id, position, is_empty } => self
                .scenes
                .get_mut(&SceneKey::solar_system(solar_system_id))
                .map(|scene| scene.move_tractored_wreck(wreck_id, position, is_empty, now))
                .unwrap_or_default(),
            Message::RemoteDecloakPing { solar_system_id, observatory_id } => self
                .scenes
                .get_mut(&SceneKey::solar_system(solar_system_id))
                .map(|scene| scene.remote_decloak_ping(observatory_id, now))
                .unwrap_or_default(),
            Message::PlaceInhibitor(inhibitor) => {
                let inhibitor = *inhibitor;
                match self.scenes.get_mut(&SceneKey::solar_system(inhibitor.solar_system_id)) {
                    Some(scene) => scene.place_inhibitor(inhibitor, now),
                    None => Vec::new(),
                }
            }
            Message::SetDisruptorActive { deployable_id, active } => self
                .scenes
                .values_mut()
                .find(|scene| scene.deployables.contains_key(&deployable_id))
                .map(|scene| scene.set_disruptor_active(deployable_id, active))
                .unwrap_or_default(),
            Message::RemoveCynoBeacon { solar_system_id, structure_beacon_id } => self
                .scenes
                .get_mut(&SceneKey::solar_system(solar_system_id))
                .map(|scene| scene.remove_cyno_beacon(solar_system_id, structure_beacon_id, now))
                .unwrap_or_default(),
            Message::RemoveDeployed { deployable_id } => self
                .scenes
                .values_mut()
                .find(|scene| {
                    scene.deployables.contains_key(&deployable_id)
                        || scene
                            .structure_body(deployable_id)
                            .is_some_and(|body| body.group_id == crate::world::MOBILE_DEPOT_GROUP)
                })
                .map(|scene| {
                    if scene.deployables.contains_key(&deployable_id) {
                        scene.remove_field(deployable_id, now)
                    } else {
                        scene.remove_structure(deployable_id, now)
                    }
                })
                .unwrap_or_default(),
            Message::PlaceContainer(can) => {
                let session_id = can.session_id;
                match self.scene_of(session_id) {
                    Some(scene) => scene.place_container(session_id, *can, now),
                    None => vec![Out::Refused {
                        session: session_id,
                        command: crate::link::kind::PLACE_CONTAINER,
                        reason: "NO_SHIP_IN_SPACE",
                    }],
                }
            }
            Message::ChangeWreck { session_id, wreck_id, is_empty, abandoned } => {
                let changed = self
                    .scenes
                    .values_mut()
                    .find(|scene| scene.wreck(wreck_id).is_some())
                    .map(|scene| scene.change_wreck(wreck_id, is_empty, abandoned, now));
                // the answer comes after what those who see the wreck are told, so that the host goes on when the clients have been sent it
                match changed {
                    Some(mut told) => {
                        told.push(Out::Accepted {
                            session: session_id,
                            command: crate::link::kind::CHANGE_WRECK,
                            at: now,
                        });
                        told
                    }
                    None => vec![Out::Refused {
                        session: session_id,
                        command: crate::link::kind::CHANGE_WRECK,
                        reason: "NO_SUCH_WRECK",
                    }],
                }
            }
            Message::RemoveWreck { wreck_id, effect } => self
                .scenes
                .values_mut()
                .find(|scene| scene.has_asteroid(wreck_id) || scene.wreck(wreck_id).is_some())
                .map(|scene| {
                    if scene.has_asteroid(wreck_id) {
                        // Effect 2 is the asteroid depletion effect used when a moon field decays.
                        scene.remove_asteroid(wreck_id, effect == 2, now)
                    } else {
                        scene.remove_wreck(wreck_id, i64::from(effect), now)
                    }
                })
                .unwrap_or_default(),
            _ => unreachable!("handle sends only the world messages here"),
        };
        self.forget_the_destroyed(&outs);
        Ok(Self::messages(outs))
    }
}
