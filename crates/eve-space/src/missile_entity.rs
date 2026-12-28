//! Missiles in flight: each one an entity of its own in the scene, a ball in the ballpark that is not a ship.
//!
//! A launcher does not hurt anything itself. Each cycle it makes a [`MissileEntity`], which keeps where it was launched from, where it is, how fast it flies, how long it has to
//! live, who fired it (the pilot, the ship, the launcher module) and what it flies at, and which the scene moves on at every poll: it homes on its target (a missile turns at once),
//! client's warhead is due by then, lands all the same), or loses its target (the target warped, was destroyed, left) and is gone. The damage is done when it lands, by the numbers of
//! the missile ([`crate::missiles::Missile::applied`]) against the signature and the speed the target has then.
//!
//! The rules and the numbers are the reference's (`runtime/missileEntity.js`, `destiny/simulation/movement.js`, `combat/missiles/missileSolver.js`). The client is told
//! as the reference tells it: `AddBalls2` of the missile with a `LaunchMissile` in one update when it is fired (the client flies it itself from the ball: a mode of its own,
//! `MISSILE`, with the target and the shooter in it), `RemoveBalls` when it is gone, with the explosion played first for one that lands and does not spread.
//!
//! A missile is kept apart from the ships: it has no place among the pilots, no slim item of a ship, no lock (nothing can target it), and no shield, armor or hull; the only way
//! to hurt it is the `hit_points` it carries, and the only things that do are the interceptors named by [`Interceptor`] (a smartbomb goes off among them; a defender missile
//! and a point defense battery are shot at them: `Scene::intercept_missile` and `Scene::damage_missile` are what they call).
use std::collections::BTreeSet;

use eve_destiny::ball::LegacyMode;
use eve_destiny::{BallEntity, IdRef, Kind, Vec3};
use eve_marshal::Value;

use crate::health::Damage;
use crate::missiles::Missile;
use crate::modules::Effect;
use crate::npc::is_npc_session;
use crate::payload;
use crate::scene::{Out, Scene, SessionId, TICKS_PER_SECOND};
use crate::visibility::{Presence, can_see};
use crate::weapons::{Aggression, Kinematics, MISSILE_RANGE_GRACE};
use crate::wire::{id, int, list, tuple, word};

/// The id of the first missile a scene makes (the reference's runtime ids; the first one recorded is `4200000000000000`).
pub const MISSILE_ID_BASE: i64 = 4_200_000_000_000_000;

/// The category of a missile's slim item: a charge.
pub const CHARGE_CATEGORY: i32 = 8;

/// A missile that takes this long (seconds) to reach its target does not fly out straight: the client spreads it (`doSpread`, the reference's
/// `MISSILE_CLIENT_NO_SPREAD_THRESHOLD_SECONDS`).
pub const NO_SPREAD_BELOW_SECONDS: f64 = 1.6;

/// How long the ball of a missile that spread stays after it has landed, for the client's warhead to finish (the reference's `MISSILE_CLIENT_RELEASE_GRACE_MS`).
pub const RELEASE_GRACE: i64 = 2 * TICKS_PER_SECOND;

/// The target of a launch that locks none (an F.O.F. missile, sent from the client as an activation with no target): the launcher picks the nearest valid hostile when it
/// fires (`Scene::nearest_hostile`). No ship has this id, so the sentinel cannot be mistaken for a locked target.
pub const AUTO_TARGET_ID: i64 = -1;

/// Who fired a missile: the pilot, the ship it flies, the launcher and what the combat log calls the weapon.
#[derive(Debug, Clone, PartialEq)]
pub struct Shooter {
    pub session: SessionId,
    pub ship_id: i64,
    /// Firing pilot hull, captured at launch even if a drone later leaves.
    pub telemetry_ship_id: i64,
    pub module_id: i64,
    /// The type of the launcher (what `OnDamageMessage` calls `weapon`).
    pub weapon_type_id: i32,

    pub owner_id: i64,
    pub corporation_id: i32,
    pub alliance_id: i32,
}

/// Where a missile is in its life.
#[derive(Debug, Clone, Copy, PartialEq)]
pub enum Phase {
    /// On its way: homing on the target and closing.
    Flying,
    /// It has landed and done its damage. A missile that spread keeps its ball up until `release_at` for the client's warhead to finish.
    Spent { release_at: i64 },
}

/// What brings a missile down before it gets there.
#[derive(Debug, Clone, Copy, PartialEq)]
pub enum Interceptor {
    /// A smartbomb that went off among the missiles: the ship of its pilot and the module.
    Smartbomb { ship_id: i64, module_id: i64 },
    /// A point defense battery shot at it.
    PointDefense { module_id: i64 },
    /// A defender launcher's missile met it: the launcher's module (`Scene::defender_intercept`).
    Defender { module_id: i64 },
}

/// A missile in flight.
#[derive(Debug, Clone, PartialEq)]
pub struct MissileEntity {
    pub id: i64,
    pub shooter: Shooter,
    bank: i64,
    credit: crate::death::Credit,
    /// The ship it flies at.
    pub target: i64,
    /// What the missile is and does (the numbers of its charge).
    pub spec: Missile,
    /// The damage it carries before the explosion reaches the target (em, thermal, kinetic, explosive; the pilot's multiplier is in it).
    pub raw_damage: Damage,
    pub launch_position: Vec3,
    pub position: Vec3,
    pub velocity: Vec3,
    pub direction: Vec3,
    pub launched_at: i64,
    /// Where the poll last moved it to.
    pub stepped_at: i64,
    /// When its flight time is up (the reference adds the time it takes to clear the radius of the ship that fired it).
    pub expires_at: i64,
    /// Whether the client spreads the missile (it takes this long to get there that it does not fly out straight).
    pub spreads: bool,
    pub phase: Phase,
    /// What it has left of its own hit points (what an interceptor does to it; nothing a ship has is in it).
    pub hit_points: f64,

    pub target_seen: Vec3,
    /// Where the target was when it was fired (the ball's target point).
    pub target_at_launch: Vec3,
    /// The pilots that were told of it (they are told it is gone).
    pub watchers: BTreeSet<SessionId>,
}

fn sub(a: Vec3, b: Vec3) -> Vec3 {
    Vec3::new(a.x - b.x, a.y - b.y, a.z - b.z)
}

fn add(a: Vec3, b: Vec3) -> Vec3 {
    Vec3::new(a.x + b.x, a.y + b.y, a.z + b.z)
}

fn scale(a: Vec3, by: f64) -> Vec3 {
    Vec3::new(a.x * by, a.y * by, a.z * by)
}

fn dot(a: Vec3, b: Vec3) -> f64 {
    a.x * b.x + a.y * b.y + a.z * b.z
}

fn length(a: Vec3) -> f64 {
    dot(a, a).sqrt()
}

const REST: Vec3 = Vec3 { x: 0.0, y: 0.0, z: 0.0 };

fn unit(a: Vec3, fallback: Vec3) -> Vec3 {
    let magnitude = length(a);
    if magnitude.is_finite() && magnitude > 0.0 { scale(a, 1.0 / magnitude) } else { fallback }
}

/// A position or a velocity of a [`Kinematics`] as a vector.
fn vec(a: [f64; 3]) -> Vec3 {
    Vec3::new(a[0], a[1], a[2])
}

fn ticks(seconds: f64) -> i64 {
    (seconds * TICKS_PER_SECOND as f64).round() as i64
}

fn seconds(ticks: i64) -> f64 {
    ticks as f64 / TICKS_PER_SECOND as f64
}

/// Where a missile is put when it is fired: a muzzle in front of the ship, towards the target (the reference's launch position for a single launcher: a fraction of the
/// ship's radius, not less than 12 m and not more than 90).
pub fn muzzle(attacker: &Kinematics, toward: Vec3) -> Vec3 {
    let direction = unit(sub(toward, vec(attacker.position)), Vec3::new(1.0, 0.0, 0.0));
    add(vec(attacker.position), scale(direction, (attacker.radius.max(1.0) * 0.45).clamp(12.0, 90.0)))
}

/// How long a missile at `speed` takes to reach the surface of a stationary target, in seconds.
fn time_to_cover(from: Vec3, to: Vec3, target_radius: f64, speed: f64) -> f64 {
    if speed <= 0.000_001 {
        return 0.0;
    }
    (length(sub(to, from)) - target_radius.max(0.0)).max(0.0) / speed
}

/// target's centre (the reference's `resolveMissileSweptImpact`). `None` when it does not.
fn swept_impact(
    missile_start: Vec3,
    missile_velocity: Vec3,
    target_start: Vec3,
    target_end: Vec3,
    radius: f64,
    step: f64,
) -> Option<f64> {
    let radius = radius.max(1.0);
    let target_velocity =
        if step > 0.000_001 { scale(sub(target_end, target_start), 1.0 / step) } else { REST };
    let start = sub(missile_start, target_start);
    let velocity = sub(missile_velocity, target_velocity);
    let speed_squared = dot(velocity, velocity);
    let c = dot(start, start) - radius * radius;
    if c <= 0.0 {
        return Some(0.0);
    }
    if speed_squared <= 0.000_001 {
        return None;
    }
    let b = 2.0 * dot(start, velocity);
    let discriminant = b * b - 4.0 * speed_squared * c;
    if discriminant < 0.0 {
        return None;
    }
    let root = discriminant.sqrt();
    [(-b - root) / (2.0 * speed_squared), (-b + root) / (2.0 * speed_squared)]
        .into_iter()
        .filter(|t| t.is_finite() && *t >= -0.000_001 && *t <= step + 0.000_001)
        .reduce(f64::min)
        .map(|t| t.clamp(0.0, step))
}

/// What the poll found of a missile when it moved it on.
#[derive(Debug, Clone, Copy, PartialEq)]
pub enum Motion {
    /// Still on its way.
    Flew,
    /// It reached the surface of the target.
    Reached,
    /// Its flight time is up before it reached the target: it stalls.
    RanOut,
}

impl MissileEntity {
    /// A missile starts at the muzzle, aimed at the target, with the time it has to live.
    #[allow(clippy::too_many_arguments)]
    pub fn launch(
        id: i64,
        shooter: Shooter,
        target_id: i64,
        spec: Missile,
        raw_damage: Damage,
        attacker: &Kinematics,
        target: &Kinematics,
        now: i64,
    ) -> Self {
        let target_position = vec(target.position);
        let launch_position = muzzle(attacker, target_position);
        let direction = unit(sub(target_position, launch_position), Vec3::new(1.0, 0.0, 0.0));
        let speed = spec.max_velocity.max(0.0);
        // The launch estimate is only used to match the client's choice of warhead animation.
        let surface = time_to_cover(launch_position, target_position, target.radius, speed);
        // the flight is as long as the charge flies, and the time to clear the radius of the ship that fires it
        let budget = spec.flight_time_ms / 1000.0
            + if speed > 0.000_001 { attacker.radius.max(0.0) / speed } else { 0.0 };
        let hit_points = spec.hit_points;
        Self {
            id,
            shooter,
            bank: 0,
            credit: Default::default(),
            target: target_id,
            spec,
            raw_damage,
            launch_position,
            position: launch_position,
            velocity: scale(direction, speed),
            direction,
            launched_at: now,
            stepped_at: now,
            expires_at: now + ticks(budget),
            spreads: surface >= NO_SPREAD_BELOW_SECONDS,
            phase: Phase::Flying,
            hit_points,
            target_seen: target_position,
            target_at_launch: target_position,
            watchers: BTreeSet::new(),
        }
    }

    /// The ball the client is given when the missile is fired. A missile that spreads starts at rest (the client lets it out slowly); one that does not starts at its top speed.
    pub fn ball(&self, target_radius: f64) -> BallEntity {
        let speed = self.spec.max_velocity.max(0.0);
        let at_rest = self.spreads || speed <= 0.0;
        BallEntity {
            item_id: IdRef::Valid(self.id),
            kind: Kind::Missile,
            legacy_mode: LegacyMode::Missile,
            is_massive: Some(true),
            radius: self.spec.radius,
            position: self.launch_position,
            velocity: if at_rest { REST } else { scale(self.direction, speed) },
            direction: self.direction,
            target_point: Some(self.target_at_launch),
            mass: Some(self.spec.mass),
            inertia: self.spec.agility,
            max_velocity: speed,
            speed_fraction: if at_rest { 0.0 } else { 1.0 },
            corporation_id: IdRef::Valid(i64::from(self.shooter.corporation_id)),
            alliance_id: IdRef::Valid(i64::from(self.shooter.alliance_id)),
            follow_target: IdRef::Valid(self.target),
            mode_owner: IdRef::Valid(self.shooter.ship_id),
            // the missile closes until its ball touches the target's: the range it follows at is minus the two radii
            follow_range: -(self.spec.radius.max(0.0) + target_radius.max(0.0)),
            ..BallEntity::default()
        }
    }

    /// The slim item of the missile: the charge it is, whose it is, the ship it was fired from and the launchers it came from.
    pub fn slim_entries(&self) -> Vec<(&'static str, Value)> {
        vec![
            ("itemID", id(self.id)),
            ("typeID", int(i64::from(self.spec.charge_type_id))),
            ("ownerID", id(self.shooter.owner_id)),
            ("name", crate::wire::slim_name(self.spec.name.clone())),
            ("groupID", int(i64::from(self.spec.group_id))),
            ("categoryID", int(i64::from(CHARGE_CATEGORY))),
            ("sourceShipID", id(self.shooter.ship_id)),
            ("launchModules", list([id(self.shooter.module_id)])),
        ]
    }

    /// Whether it is still on its way (it has not landed, and nothing has brought it down).
    pub fn is_flying(&self) -> bool {
        self.phase == Phase::Flying
    }

    pub fn advance(&mut self, target: Option<&Kinematics>, now: i64) -> Motion {
        let start = self.stepped_at.max(self.launched_at);
        let elapsed = seconds((now - start).max(0));
        let step = elapsed.min(seconds((self.expires_at - start).max(0)));
        self.stepped_at = now;
        let Some(target) = target else { return self.motion_at(now) };
        let target_start = self.target_seen;
        let sampled_position = vec(target.position);
        // When a poll crosses expiry, sweep only the portion of the target's motion while the missile was alive.
        let target_position = if step < elapsed {
            add(target_start, scale(sub(sampled_position, target_start), step / elapsed))
        } else {
            sampled_position
        };
        let previous = self.position;
        let speed = self.spec.max_velocity.max(0.0);
        self.direction = unit(sub(target_position, previous), self.direction);
        self.velocity = if speed > 0.0 { scale(self.direction, speed) } else { REST };
        self.position = add(previous, scale(self.velocity, step));
        self.target_seen = target_position;
        let radius = target.radius.max(1.0);
        if let Some(after) =
            swept_impact(previous, self.velocity, target_start, target_position, radius, step)
        {
            self.position = add(previous, scale(self.velocity, after));
            self.velocity = REST;
            return Motion::Reached;
        }
        if (length(sub(target_position, self.position)) - radius).max(0.0) <= 0.001 {
            self.velocity = REST;
            return Motion::Reached;
        }
        self.motion_at(now)
    }

    fn motion_at(&self, now: i64) -> Motion {
        if now >= self.expires_at { Motion::RanOut } else { Motion::Flew }
    }
}

/// What the scene needs to know of the target of a missile to move it on: where it is, and whether it is there to be hit (a ship in warp or under its undocking protection is not).
struct TargetState {
    kinematics: Kinematics,
    hittable: bool,
    /// The pilot of a ship; none for a structure, which takes the missile's damage in its layers.
    session: Option<SessionId>,
}

impl Scene {
    fn missile_target(&self, ship_id: i64, now: i64) -> Option<TargetState> {
        let Some(session) = self.session_of(ship_id) else {
            // a structure the host put in space is a target too: it does not move and is always hittable
            return self
                .struck_structure(ship_id)
                .then(|| self.target_kinematics(ship_id))
                .flatten()
                .map(|kinematics| TargetState { kinematics, hittable: true, session: None });
        };
        let kinematics = self.kinematics_of(session)?;
        let pilot = self.pilots.get(&session)?;
        Some(TargetState {
            kinematics,
            hittable: pilot.protected_until <= now
                && !self.is_tethered_session(session, now)
                && !pilot.flight.as_ref().is_some_and(|flight| flight.is_warping()),
            session: Some(session),
        })
    }

    /// The pilots that have bound the ballpark and can see this place (a missile is seen where it was fired from).
    pub(crate) fn missile_audience(&self, position: Vec3) -> Vec<SessionId> {
        let mut viewers: Vec<_> = self
            .pilots
            .range(..crate::npc::NPC_SESSION_BASE)
            .filter_map(|(&session, pilot)| {
                let observer = Presence {
                    position: pilot.ship.position,
                    warping: pilot.flight.as_ref().is_some_and(|flight| flight.is_in_warp_mode()),
                };
                (pilot.bound && can_see(observer, Presence { position, warping: false }))
                    .then_some((pilot.entered, session))
            })
            .collect();
        viewers.sort_unstable();
        viewers.into_iter().map(|(_, session)| session).collect()
    }

    /// corporation or alliance, not in warp and not in its undock protection. The aggressions the scene has recorded name who fired on whom; a drone's shots are
    /// aggressions of its controller's ship, so the controller's position is the drone's. Ties go to the lower ship id. Returns the ship id, the launch's target.
    pub(crate) fn nearest_hostile(&self, session: SessionId, range: f64, now: i64) -> Option<i64> {
        let shooter = &self.pilots.get(&session)?.ship;
        let (own_ship, owner) = (shooter.spec.ship_id, self.combat_owner(session));
        let (origin, radius) = (shooter.position, shooter.spec.radius);
        let mut best: Option<(f64, i64)> = None;
        let recent = self
            .aggressions
            .iter()
            .filter(|a| a.target_ship == own_ship)
            .filter_map(|a| self.session_of(a.attacker_ship));
        let active = self.pilots.iter().filter_map(|(&other, pilot)| {
            pilot
                .modules
                .running_effects()
                .any(|(effect, _)| effect.target_id == own_ship && effect.offensive())
                .then_some(other)
        });
        for attacker in recent.chain(active) {
            let Some(pilot) = self.pilots.get(&attacker) else { continue };
            let target = &pilot.ship.spec;
            if attacker == session
                || self.combat_owner(attacker) == owner
                || (shooter.spec.corporation_id != 0 && target.corporation_id == shooter.spec.corporation_id)
                || (shooter.spec.alliance_id != 0 && target.alliance_id == shooter.spec.alliance_id)
                || pilot.flight.as_ref().is_some_and(|flight| flight.is_in_warp_mode())
                || pilot.protected_until > now
            {
                continue;
            }
            let p = pilot.ship.position;
            let centre =
                ((p.x - origin.x).powi(2) + (p.y - origin.y).powi(2) + (p.z - origin.z).powi(2)).sqrt();
            let surface = centre - radius - target.radius;
            if surface > range {
                continue;
            }
            if best.is_none_or(|(distance, id)| {
                surface < distance || (surface == distance && target.ship_id < id)
            }) {
                best = Some((surface, target.ship_id));
            }
        }
        best.map(|(_, id)| id)
    }

    /// A launcher fires: the missile is made, put in the scene and shown to those who can see it (`AddBalls2` and `LaunchMissile` in one update). The target is aggressed by the
    /// launch. A target the missile cannot get to before its time is up is still shot at (the pilot sees the missile stall and fall away).
    pub(crate) fn fire_cycle_weapon(
        &mut self,
        session: SessionId,
        effect: &Effect,
        at: i64,
        out: &mut Vec<Out>,
    ) -> bool {
        if effect.turret.as_ref().is_some_and(|t| t.missile.is_some()) {
            let Some(launch) = self.try_launch_missile(session, effect, at) else { return false };
            out.extend(launch);
        } else {
            out.extend(self.fire_turret(session, effect, at));
        }
        true
    }

    pub(crate) fn launch_missile(&mut self, session: SessionId, effect: &Effect, at: i64) -> Vec<Out> {
        self.try_launch_missile(session, effect, at).unwrap_or_default()
    }

    fn try_launch_missile(&mut self, session: SessionId, effect: &Effect, at: i64) -> Option<Vec<Out>> {
        let turret = effect.turret.as_ref()?;
        let spec = turret.missile.as_ref()?.guided(self.pilots.get(&session)?.incoming.missile_factors());

        let target_id = if effect.target_id == AUTO_TARGET_ID {
            let flight_range = spec.max_velocity * spec.flight_time_ms / 1000.0;
            let range = self
                .profiles
                .fof_ranges
                .get(&spec.charge_type_id)
                .map_or(flight_range, |limit| flight_range.min(*limit));
            self.nearest_hostile(session, range, at)?
        } else {
            effect.target_id
        };
        if !self.target_in_scene(target_id) {
            return None;
        }
        let (Some(attacker), Some(target)) = (self.kinematics_of(session), self.target_kinematics(target_id))
        else {
            return None;
        };
        let owner = self.combat_owner(session);
        let (ship_id, corporation_id, alliance_id) = {
            let ship = &self.pilots[&session].ship.spec;
            (ship.ship_id, ship.corporation_id, ship.alliance_id)
        };
        let shooter = Shooter {
            session,
            ship_id,
            telemetry_ship_id: self
                .controller_of_drone(session)
                .map_or(ship_id, |parent| self.ship_id_of(parent)),
            module_id: effect.module_id,
            weapon_type_id: turret.weapon_type_id,
            owner_id: owner,
            corporation_id,
            alliance_id,
        };
        let target_type_id = self
            .session_of(target_id)
            .and_then(|s| self.pilots.get(&s))
            .map_or(0, |pilot| pilot.ship.spec.type_id);
        // a launch that does no damage (the festival launcher's snowballs, whose effect is not offensive) makes no aggression
        if turret.raw_damage.iter().any(|damage| *damage > 0.0) || spec.dot.is_some() {
            self.aggressions.push(Aggression {
                attacker_ship: ship_id,
                target_ship: target_id,
                module_type_id: turret.weapon_type_id,
                source_owner_id: owner,
                target_type_id,
            });
        }
        let missile_id = MISSILE_ID_BASE + self.missile_sequence as i64;
        self.missile_sequence += 1;
        let mut missile = MissileEntity::launch(
            missile_id,
            shooter,
            target_id,
            spec,
            turret.raw_damage,
            &attacker,
            &target,
            at,
        );
        missile.bank = self.weapon_bank(session, effect.module_id);
        missile.credit = self.credit_of(Some(session));
        let watchers = self.missile_audience(missile.launch_position);
        missile.watchers = watchers.iter().copied().collect();
        let stamp = self.next_stamp(at);
        let mut out = Vec::new();
        if let Ok(actions) = launch_actions(stamp, &missile, target.radius) {
            out = Self::broadcast_update(watchers, actions);
        }
        let war_faction_id = self.pilots.get(&session).map_or(0, |pilot| pilot.ship.spec.war_faction_id);
        let registration = self.publish_sim_damageable_entity(
            missile_id,
            missile.spec.charge_type_id,
            missile.shooter.owner_id,
            i64::from(missile.shooter.corporation_id),
            i64::from(missile.shooter.alliance_id),
            i64::from(war_faction_id),
        );
        self.missiles.insert(missile_id, missile);
        out.push(registration);
        Some(out)
    }

    /// Move missiles in launch order. A hit deals damage; an expired missile or one that lost its target is removed.
    /// A spread missile that has already hit remains until its release time.
    pub(crate) fn advance_missiles(&mut self, now: i64) -> Vec<Out> {
        if self.missiles.is_empty() {
            return Vec::new();
        }
        let ids: Vec<i64> = self.missiles.keys().copied().collect();
        let mut out = Vec::new();
        for missile_id in ids {
            let Some(mut missile) = self.missiles.remove(&missile_id) else { continue };
            if self.step_missile(&mut missile, now, &mut out) {
                self.missiles.insert(missile_id, missile);
            }
        }
        self.flush_volleys(&mut out);
        out
    }

    /// One missile, moved on. `true` while it stays in the scene.
    fn step_missile(&mut self, missile: &mut MissileEntity, now: i64, out: &mut Vec<Out>) -> bool {
        if let Phase::Spent { release_at } = missile.phase {
            if now < release_at {
                return true;
            }
            out.extend(self.missile_gone(missile, false, now));
            return false;
        }
        // nothing to home on (the target left, warped, was destroyed, or is still under its undocking protection): the missile is gone
        let Some(target) = self.missile_target(missile.target, now).filter(|t| t.hittable) else {
            out.extend(self.missile_gone(missile, false, now));
            return false;
        };
        match missile.advance(Some(&target.kinematics), now) {
            Motion::Flew => return true,
            Motion::Reached => {}
            Motion::RanOut => {
                out.extend(self.missile_gone(missile, false, now));
                return false;
            }
        }
        out.extend(self.missile_lands(missile, &target, now));
        if missile.spreads {
            missile.phase = Phase::Spent { release_at: missile.expires_at.max(now + RELEASE_GRACE) };
            return true;
        }
        out.extend(self.missile_gone(missile, true, now));
        false
    }

    /// A missile gets to its target: what it does is its damage times what the explosion reaches of a ship of that signature at that speed (`Missile::applied`), and both pilots
    /// are told as for a shot, with the hit quality of a missile (`3`).
    fn missile_lands(&mut self, missile: &MissileEntity, target: &TargetState, at: i64) -> Vec<Out> {
        let kinematics = &target.kinematics;
        let signature = if kinematics.signature_radius > 0.0 {
            kinematics.signature_radius
        } else {
            kinematics.radius.max(1.0)
        };
        let applied = missile.spec.applied(missile.raw_damage, signature, length(vec(kinematics.velocity)));
        let Some(target_session) = target.session else {
            let shooter = &missile.shooter;
            let player = !is_npc_session(shooter.session);
            let (mut out, taken) = self.damage_structure_from(
                missile.target,
                applied,
                at,
                if player { shooter.owner_id } else { 0 },
            );
            let same_ship = self
                .pilots
                .get(&shooter.session)
                .is_some_and(|pilot| pilot.ship.spec.ship_id == shooter.ship_id)
                || self.controlled_structure_id(shooter.session) == Some(shooter.ship_id);
            if let Some(taken) = taken.filter(|_| player && same_ship) {
                if missile.bank > 0 {
                    self.record_volley(crate::weapons::Volley {
                        bank: missile.bank,
                        launched: missile.launched_at,
                        source: shooter.ship_id,
                        owner: shooter.owner_id,
                        character: Some(missile.credit.character_id),
                        weapon: shooter.weapon_type_id,
                        target: missile.target,
                        reporter: Some(shooter.session),
                        victim: None,
                        applied: taken,
                        damage: applied,
                        quality: if applied.iter().sum::<f64>() > 0.0 { 0.75 } else { 0.0 },
                        count: 1,
                    });
                    return out;
                }
                out.push(Out::Notify {
                    session: shooter.session,
                    name: "OnDamageMessage",
                    id_type: "clientID",
                    args: vec![crate::weapons::quality_message(
                        true,
                        shooter.ship_id,
                        missile.target,
                        shooter.weapon_type_id,
                        taken,
                        applied,
                        if applied.iter().sum::<f64>() > 0.0 { 3 } else { 0 },
                        shooter.owner_id,
                        false,
                        Some(missile.credit.character_id),
                    )]
                    .into(),
                });
            }
            return out;
        };
        let (mut out, hit) = self.damage(missile.target, applied, at);
        self.tournament_metrics.record(
            crate::scene::tournament_metrics::Source::Ship(missile.shooter.telemetry_ship_id),
            missile.target,
            at,
            hit,
        );
        // a breacher pod's hit starts its damage over time on the ship it reached (`dot_weapons`)
        if let Some(dot) = missile.spec.dot {
            out.extend(self.apply_dot(missile.target, dot, missile.shooter.clone(), at));
            if applied.iter().all(|amount| *amount == 0.0) {
                return out;
            }
        }
        let taken = hit.map_or(0.0, |hit| hit.taken.shield + hit.taken.armor + hit.taken.structure);
        let destroyed = hit.is_some_and(|hit| hit.destroyed);
        let tier = if applied.iter().sum::<f64>() > 0.0 { 3 } else { 0 };
        // the pilot may have left, or flown another ship since: then only the target is told
        let attacker = self
            .pilots
            .get(&missile.shooter.session)
            .is_some_and(|pilot| pilot.ship.spec.ship_id == missile.shooter.ship_id)
            .then_some(missile.shooter.session)
            .or_else(|| {
                self.controller_of_structure(missile.shooter.ship_id)
                    .filter(|controller| *controller == missile.shooter.session)
            });
        let character = (!is_npc_session(missile.shooter.session)).then_some(missile.credit.character_id);
        if missile.bank > 0 {
            self.record_volley(crate::weapons::Volley {
                bank: missile.bank,
                launched: missile.launched_at,
                source: missile.shooter.ship_id,
                owner: missile.shooter.owner_id,
                character,
                weapon: missile.shooter.weapon_type_id,
                target: missile.target,
                reporter: attacker,
                victim: Some(target_session),
                applied: taken,
                damage: applied,
                quality: if tier == 0 { 0.0 } else { 0.75 },
                count: 1,
            });
        } else {
            for (who, mine) in [(attacker, true), (Some(target_session), false)] {
                if let Some(who) = who.filter(|who| !is_npc_session(*who)) {
                    out.push(Out::Notify {
                        session: who,
                        name: "OnDamageMessage",
                        id_type: "clientID",
                        args: vec![crate::weapons::quality_message(
                            mine,
                            missile.shooter.ship_id,
                            missile.target,
                            missile.shooter.weapon_type_id,
                            taken,
                            applied,
                            tier,
                            missile.shooter.owner_id,
                            false,
                            character,
                        )]
                        .into(),
                    });
                }
            }
        }
        if destroyed {
            out.extend(self.destroy_credited(
                target_session,
                missile.credit.clone(),
                Some(missile.shooter.ship_id),
                at,
            ));
        }
        out
    }

    fn missile_gone(&mut self, missile: &MissileEntity, explode: bool, now: i64) -> Vec<Out> {
        let stamp = self.next_stamp(now);
        let mut actions = Vec::new();
        if explode {
            actions.push(payload::action(
                stamp,
                "TerminalPlayDestructionEffect",
                [id(missile.id), int(crate::wreck::DESTRUCTION_EFFECT_EXPLOSION)],
            ));
        }
        actions.push(payload::remove_ships(stamp, [missile.id]));
        let recipients = missile
            .watchers
            .iter()
            .copied()
            .filter(|watcher| self.pilots.get(watcher).is_some_and(|pilot| pilot.bound))
            .collect();
        let mut out = Self::broadcast_update(recipients, actions);
        if let Some(removed) = self.remove_sim_damageable_entity(missile.id) {
            out.push(removed);
        }
        out
    }

    /// Retires in-flight projectiles when their exact Abyssal scene is being torn down after all durable actors settle.
    pub(crate) fn retire_abyssal_projectiles(&mut self, now: i64) -> Vec<Out> {
        let ids: Vec<_> = self.missiles.keys().copied().collect();
        let mut out = Vec::new();
        for id in ids {
            if let Some(missile) = self.missiles.remove(&id) {
                out.extend(self.missile_gone(&missile, false, now));
            }
        }
        out
    }

    pub fn missiles_within(&self, centre: Vec3, range: f64) -> Vec<i64> {
        let candidates = self.missiles.values().filter(|missile| missile.is_flying()).map(|missile| {
            crate::geo::SpatialEntity {
                id: missile.id,
                kind: crate::geo::SpatialKind::Missile,
                character_id: None,
                owner_id: Some(missile.shooter.owner_id),
                corporation_id: Some(missile.shooter.corporation_id),
                alliance_id: Some(missile.shooter.alliance_id),
                type_id: None,
                group_id: None,
                category_id: None,
                position: [missile.position.x, missile.position.y, missile.position.z],
                radius: 0.0,
                warping: false,
                item: missile.id,
            }
        });
        let mut missiles: Vec<i64> = crate::geo::SpatialQuery::radius(
            [centre.x, centre.y, centre.z],
            range + MISSILE_RANGE_GRACE,
            crate::geo::SpatialFilter {
                kinds: Some(&[crate::geo::SpatialKind::Missile]),
                ..crate::geo::SpatialFilter::default()
            },
        )
        .execute(candidates)
        .into_iter()
        .map(|hit| hit.item)
        .collect();
        missiles.sort_unstable();
        missiles
    }

    /// A defender launcher's cycle starts: its defender missile goes for the nearest hostile missile in its reach (the flight of its charge from the ship, and the
    /// missile in flight within it), and meets it where the two courses cross (`DefenderMissile::intercept`). A missile it destroys is gone; one it does not is
    /// hurt by the damage the defender does (its hit points, `Scene::damage_missile`). Nothing is aimed at a ship: the reference's defender has no target either
    /// (DEVIATIONS). The interceptor is the launcher's module.
    pub(crate) fn defender_intercept(
        &mut self,
        session: SessionId,
        effect: &Effect,
        missile: &Missile,
        damage: crate::health::Damage,
        at: i64,
    ) -> Vec<Out> {
        let Some(pilot) = self.pilots.get(&session) else { return Vec::new() };
        let (p, owner) = (pilot.ship.position, self.combat_owner(session));
        let origin = [p.x, p.y, p.z];
        let reach = missile.max_velocity.max(0.0) * missile.flight_time_ms.max(0.0) / 1000.0;
        let by = crate::missile_entity::Interceptor::Defender { module_id: effect.module_id };

        let nearest = self
            .missiles_within(p, reach)
            .into_iter()
            .filter_map(|id| self.missiles.get(&id).filter(|m| m.is_flying() && m.shooter.owner_id != owner))
            .map(|m| {
                let apart = ((m.position.x - p.x).powi(2)
                    + (m.position.y - p.y).powi(2)
                    + (m.position.z - p.z).powi(2))
                .sqrt();
                (apart, m.id)
            })
            .min_by(|a, b| a.0.total_cmp(&b.0).then(a.1.cmp(&b.1)));
        let Some((_, victim)) = nearest else { return Vec::new() };
        let Some(threat) = self.missile_threat(victim) else { return Vec::new() };
        let defender = crate::missiles::DefenderMissile::from_charge(missile, damage.iter().sum());
        let Some(interception) = defender.intercept(origin, &threat) else { return Vec::new() };
        if interception.destroyed {
            self.intercept_missile(victim, by, at)
        } else {
            self.damage_missile(victim, damage.iter().sum(), by, at)
        }
    }

    /// The threat a missile in flight is to a defender: where it is and how fast it flies, its radius and hit points, and how long until it reaches its target.
    fn missile_threat(&self, missile_id: i64) -> Option<crate::missiles::MissileThreat> {
        let missile = self.missiles.get(&missile_id)?;
        let target = self.target_kinematics(missile.target)?;
        let (to, speed) = (target.position, missile.spec.max_velocity.max(0.0));
        let apart = ((to[0] - missile.position.x).powi(2)
            + (to[1] - missile.position.y).powi(2)
            + (to[2] - missile.position.z).powi(2))
        .sqrt();
        let to_surface = (apart - target.radius.max(0.0)).max(0.0);
        if speed <= 0.0 || missile.spec.hit_points <= 0.0 {
            return None;
        }
        Some(crate::missiles::MissileThreat {
            position: [missile.position.x, missile.position.y, missile.position.z],
            velocity: [missile.velocity.x, missile.velocity.y, missile.velocity.z],
            radius_m: missile.spec.radius,
            hit_points: missile.hit_points,
            time_to_target_seconds: (to_surface / speed).max(1e-3),
        })
    }

    /// A missile is shot down: it is gone with the explosion played, and does nothing to its target. What shot it down does not touch the ships: the missile is the only thing it hurt.
    pub fn intercept_missile(&mut self, missile_id: i64, _by: Interceptor, now: i64) -> Vec<Out> {
        let Some(missile) = self.missiles.remove(&missile_id) else { return Vec::new() };
        self.missile_gone(&missile, true, now)
    }

    /// What an interceptor does to a missile: `amount` points off its own hit points, and the missile is shot down when it has none left. A missile that has landed (it is only
    /// waiting to be let go) is not hurt.
    pub fn damage_missile(&mut self, missile_id: i64, amount: f64, by: Interceptor, now: i64) -> Vec<Out> {
        let Some(missile) = self.missiles.get_mut(&missile_id).filter(|missile| missile.is_flying()) else {
            return Vec::new();
        };
        missile.hit_points -= amount.max(0.0);
        if missile.hit_points > 0.0 {
            return Vec::new();
        }
        self.intercept_missile(missile_id, by, now)
    }

    /// The missiles in the scene, in the order they were fired.
    pub fn missiles(&self) -> impl Iterator<Item = &MissileEntity> {
        self.missiles.values()
    }

    /// The distance from the surface of a ship to the surface of a missile: what a point defense battery measures its range by.
    pub fn distance_to_missile(&self, ship_id: i64, missile_id: i64) -> Option<f64> {
        let missile = self.missiles.get(&missile_id)?;
        let session = self.session_of(ship_id)?;
        let ship = &self.pilots.get(&session)?.ship;
        let p = ship.position;
        let centre = length(sub(Vec3::new(p.x, p.y, p.z), missile.position));
        Some((centre - ship.spec.radius.max(0.0) - missile.spec.radius.max(0.0)).max(0.0))
    }
}

/// What the client is told when a missile is fired: its ball (`AddBalls2`, with the slim item as a plain dictionary and no damage state) and the launch, at one stamp.
fn launch_actions(
    stamp: u32,
    missile: &MissileEntity,
    target_radius: f64,
) -> Result<Vec<Value>, eve_destiny::BallError> {
    let buffer = payload::add_balls_buffer(stamp, &[missile.ball(target_radius)])?;
    let slim = Value::Dict(missile.slim_entries().into_iter().map(|(k, v)| (word(k), v)).collect());
    let added = payload::action(stamp, "AddBalls2", [tuple([buffer, list([slim])])]);
    // the last two are the massive state the client reads (a live missile is free and massive)
    let launched = payload::action(
        stamp,
        "LaunchMissile",
        [id(missile.id), id(missile.target), id(missile.shooter.ship_id), int(1), int(1)],
    );
    Ok(vec![added, launched])
}

#[cfg(test)]
mod tests;
