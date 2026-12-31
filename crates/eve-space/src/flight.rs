//! A warp in progress: the ship aligns, enters warp, drops out and coasts to a stop, at the moments the destiny kernel's model gives.
//!
//! What the pilot sees is the client's own simulation of `WarpTo`; this is the server's copy of it (`crate::warp` has the numbers). It tells the
//! scene when the ship has dropped out and when it is at rest, so the scene can say so, and it answers where the ship is between those moments.
use eve_destiny::{DESTINY_SPACE_FRICTION, Vec3, integrate_carbon_motion};

use crate::motion;
use crate::ship::{Course, Ship};
use crate::warp::{ENTRY_ALIGNMENT, ENTRY_SPEED_FRACTION, Profile, REST_SPEED};

const TICKS_PER_SECOND: i64 = 10_000_000;
/// How long before it drops out of warp the client is told the ship is massless again (the reference's lead).
const DROPOUT_WARNING: f64 = 2.0;
const MAX_ALIGN_TICKS: i64 = 180;

/// The ship's warp: where it is going and how far along it is.
#[derive(Debug, Clone)]
pub struct Flight {
    raw_destination: Vec3,
    stop_distance: f64,
    gate_transit: bool,
    phase: Phase,
}

#[derive(Debug, Clone)]
enum Phase {
    /// Turning to face the destination at speed; the entry is checked once a second.
    Aligning { next_check: i64, deadline: i64 },
    /// In warp: the ship is where the profile puts it along the line from where it entered.
    Warping {
        started_at: i64,
        origin: Vec3,
        direction: Vec3,
        profile: Profile,
        activation_speed: f64,
        announced: bool,
    },
    /// Out of warp and slowing to a stop.
    Coasting { since: i64, position: Vec3, velocity: Vec3 },
}

/// A client-visible change as a ship moves through a warp.
#[derive(Debug, Clone, Copy, PartialEq)]
pub enum Milestone {
    /// The ship is about to drop out (two seconds before it does): the client is told the ball is massless again.
    Dropout { at: i64 },
    /// The ship has left warp; it is coasting, and the client can issue a new movement order.
    Dropped { at: i64, position: Vec3 },
    /// Alignment was cancelled before the ship could enter warp.
    Disrupted { at: i64 },
    /// The ship has slowed to a stop.
    Rest { at: i64, position: Vec3, velocity: Vec3 },
}

/// What moving the ship on did.
#[derive(Debug, Clone, PartialEq)]
pub struct Advance {
    pub milestones: Vec<Milestone>,
    /// The moment the warp ended, when it did within the time: the ship is at rest there and the scene takes it on as an ordinary stopped ship.
    pub finished_at: Option<i64>,
}

fn sub(a: Vec3, b: Vec3) -> Vec3 {
    Vec3::new(a.x - b.x, a.y - b.y, a.z - b.z)
}

fn length(a: Vec3) -> f64 {
    (a.x * a.x + a.y * a.y + a.z * a.z).sqrt()
}

fn seconds(ticks: i64) -> f64 {
    ticks as f64 / TICKS_PER_SECOND as f64
}

fn ticks(seconds: f64) -> i64 {
    (seconds * TICKS_PER_SECOND as f64).round() as i64
}

/// The way the ship is going for the purpose of lining up: its velocity when it has any to speak of, else where it faces.
fn heading(ship: &Ship) -> Vec3 {
    let speed = length(ship.velocity);
    if speed > 0.5f64.max(ship.spec.max_velocity * 0.01) {
        motion::unit(ship.velocity).unwrap_or(ship.direction)
    } else {
        ship.direction
    }
}

impl Flight {
    /// A warp asked for at `now`, to `raw_destination`, ending `stop_distance` short of it.
    pub fn begin(now: i64, raw_destination: Vec3, stop_distance: f64) -> Self {
        Self {
            raw_destination,
            stop_distance,
            gate_transit: false,
            phase: Phase::Aligning {
                next_check: now + TICKS_PER_SECOND,
                deadline: now + MAX_ALIGN_TICKS * TICKS_PER_SECOND,
            },
        }
    }

    pub(crate) fn align_for_gate(now: i64, destination: Vec3) -> Self {
        Self { gate_transit: true, ..Self::begin(now, destination, 0.0) }
    }

    pub fn begin_gate(now: i64, destination: Vec3, ship: &mut Ship) -> Self {
        let mut flight = Self::align_for_gate(now, destination);
        // EntityWarpIn presents a curve already five Destiny ticks into flight.
        let lead = crate::scene::stamp_at(now).min(5);
        ship.velocity =
            motion::scale(motion::unit(destination).unwrap_or(ship.direction), crate::warp::ONE_AU);
        flight.start_warp(ship, now - i64::from(lead) * TICKS_PER_SECOND);
        flight
    }

    fn start_warp(&mut self, ship: &mut Ship, now: i64) {
        let toward = motion::unit(sub(self.raw_destination, ship.position)).unwrap_or(ship.direction);
        let target_point = Vec3::new(
            self.raw_destination.x - toward.x * self.stop_distance,
            self.raw_destination.y - toward.y * self.stop_distance,
            self.raw_destination.z - toward.z * self.stop_distance,
        );
        let total = length(sub(target_point, ship.position));
        let speed = match ship.course {
            Course::Warp { factor, active: false, .. } => factor as f64 / 1000.0,
            _ => ship.spec.warp_speed_au,
        };
        let profile = Profile::new(total, speed, ship.spec.max_velocity);
        let direction = motion::unit(sub(target_point, ship.position)).unwrap_or(toward);
        ship.course = Course::Warp {
            raw_destination: self.raw_destination,
            target_point,
            stop_distance: self.stop_distance,
            total_distance: total,
            factor: profile.factor,
            active: true,
            effect_stamp: i64::from(crate::scene::stamp_at(now)),
        };
        self.phase = Phase::Warping {
            started_at: now,
            origin: ship.position,
            direction,
            profile,
            activation_speed: length(ship.velocity),
            announced: false,
        };
    }

    /// Whether the ship is in warp itself, not still lining up.
    pub fn is_warping(&self) -> bool {
        matches!(self.phase, Phase::Warping { .. })
    }

    pub(crate) fn is_aligning(&self) -> bool {
        matches!(self.phase, Phase::Aligning { .. })
    }

    pub(crate) fn alignment_check_due(&self, now: i64) -> Option<i64> {
        match self.phase {
            Phase::Aligning { next_check, .. } if next_check <= now => Some(next_check),
            _ => None,
        }
    }

    /// Whether the Destiny ball is still in WARP mode. The client enters that mode when WarpTo applies,
    /// including while it aligns, and leaves it at dropout while the ship coasts.
    pub fn is_in_warp_mode(&self) -> bool {
        !self.is_coasting()
    }

    /// Whether the ship has dropped out of warp and is decelerating.
    pub fn is_coasting(&self) -> bool {
        matches!(self.phase, Phase::Coasting { .. })
    }

    /// Keep the settled motion as the starting point for the new inertia.
    pub(crate) fn rebase_coast(&mut self, ship: &Ship, at: i64) {
        if self.is_coasting() {
            self.phase = Phase::Coasting { since: at, position: ship.position, velocity: ship.velocity };
        }
    }

    /// The ship keeps flying at its top speed towards the destination while it lines up.
    fn fly(&self, ship: &mut Ship, span: i64) {
        if span <= 0 {
            return;
        }
        let wanted = motion::unit(sub(self.raw_destination, ship.position)).unwrap_or(ship.direction);
        ship.direction = wanted;
        motion::integrate_ship(ship, wanted, ship.spec.max_velocity, seconds(span));
    }

    fn lined_up(&self, ship: &Ship) -> bool {
        let Some(wanted) = motion::unit(sub(self.raw_destination, ship.position)) else { return true };
        let way = heading(ship);
        let alignment = way.x * wanted.x + way.y * wanted.y + way.z * wanted.z;
        let fraction = (length(ship.velocity) / ship.spec.max_velocity.max(0.001)).clamp(0.0, 1.0);
        (1.0 - alignment).abs() < ENTRY_ALIGNMENT && fraction > ENTRY_SPEED_FRACTION
    }

    /// Moves the ship on from `from` to `to`: it stands where the warp puts it at `to` (unless the warp ended: then at the moment it ended).
    pub fn advance(&mut self, ship: &mut Ship, from: i64, to: i64) -> Advance {
        self.advance_checking_entry(ship, from, to, |_, _| false)
    }

    pub(crate) fn advance_checking_entry(
        &mut self,
        ship: &mut Ship,
        from: i64,
        to: i64,
        disrupted: impl Fn(Vec3, i64) -> bool,
    ) -> Advance {
        let mut milestones = Vec::new();
        let mut at = from;
        loop {
            match &mut self.phase {
                Phase::Aligning { next_check, deadline } => {
                    if *next_check > to {
                        let span = to - at;
                        let this = self.clone();
                        this.fly(ship, span);
                        return Advance { milestones, finished_at: None };
                    }
                    let check = *next_check;
                    let timed_out = check > *deadline;
                    let this = self.clone();
                    this.fly(ship, check - at);
                    at = check;
                    if disrupted(ship.position, check) {
                        milestones.push(Milestone::Disrupted { at: check });
                        return Advance { milestones, finished_at: Some(check) };
                    }
                    if timed_out || this.lined_up(ship) {
                        self.start_warp(ship, check);
                    } else if let Phase::Aligning { next_check, .. } = &mut self.phase {
                        *next_check += TICKS_PER_SECOND;
                        if let Course::Warp { effect_stamp, .. } = &mut ship.course {
                            *effect_stamp -= 1;
                        }
                    }
                }
                Phase::Warping { started_at, origin, direction, profile, activation_speed, announced } => {
                    let dropout = profile.dropout_seconds();
                    let heads_up = *started_at + ticks((dropout - DROPOUT_WARNING).max(0.0));
                    if !*announced && to >= heads_up {
                        *announced = true;
                        milestones.push(Milestone::Dropout { at: heads_up });
                    }
                    let elapsed = seconds(to - *started_at);
                    let progress = profile.progress(elapsed, *activation_speed);
                    let complete = if self.gate_transit { elapsed >= dropout } else { progress.complete };
                    if !complete {
                        ship.position = Vec3::new(
                            origin.x + direction.x * progress.traveled,
                            origin.y + direction.y * progress.traveled,
                            origin.z + direction.z * progress.traveled,
                        );
                        ship.velocity = Vec3::new(
                            direction.x * progress.speed,
                            direction.y * progress.speed,
                            direction.z * progress.speed,
                        );
                        ship.direction = *direction;
                        return Advance { milestones, finished_at: None };
                    }
                    let at_dropout = (*started_at + ticks(dropout)).clamp(from, to);
                    if self.gate_transit {
                        // Gate transits land at the room entry even when a normal warp would coast past it.
                        ship.position = self.raw_destination;
                        ship.velocity = Vec3::ZERO;
                        ship.direction = *direction;
                        milestones.push(Milestone::Dropped { at: at_dropout, position: ship.position });
                        milestones.push(Milestone::Rest {
                            at: at_dropout,
                            position: ship.position,
                            velocity: ship.velocity,
                        });
                        return Advance { milestones, finished_at: Some(at_dropout) };
                    }
                    let there = profile.progress(dropout, *activation_speed);
                    let position = Vec3::new(
                        origin.x + direction.x * there.traveled,
                        origin.y + direction.y * there.traveled,
                        origin.z + direction.z * there.traveled,
                    );
                    let velocity = Vec3::new(
                        direction.x * there.speed,
                        direction.y * there.speed,
                        direction.z * there.speed,
                    );
                    ship.direction = *direction;
                    milestones.push(Milestone::Dropped { at: at_dropout, position });
                    self.phase = Phase::Coasting { since: at_dropout, position, velocity };
                    at = at_dropout;
                }
                Phase::Coasting { since, position, velocity } => {
                    let inertial_mass = ship.spec.mass * ship.spec.agility;
                    let lambda = DESTINY_SPACE_FRICTION / inertial_mass.max(1e-9);
                    let speed = length(*velocity);
                    let rest_after = if speed > REST_SPEED && lambda > 0.0 {
                        (speed / REST_SPEED).ln() / lambda
                    } else {
                        0.0
                    };
                    let rest_at = *since + ticks(rest_after);
                    let until = to.min(rest_at);
                    let motion = integrate_carbon_motion(
                        *position,
                        *velocity,
                        Vec3::ZERO,
                        inertial_mass,
                        DESTINY_SPACE_FRICTION,
                        seconds(until - *since),
                    );
                    ship.position = motion.position;
                    ship.velocity = motion.velocity;
                    if to < rest_at {
                        return Advance { milestones, finished_at: None };
                    }
                    milestones.push(Milestone::Rest {
                        at: rest_at,
                        position: motion.position,
                        velocity: motion.velocity,
                    });
                    return Advance { milestones, finished_at: Some(rest_at) };
                }
            }
        }
    }
}
