//! How a ship moves: it eases towards the speed it is asked for (the carbon integrator, as the client integrates it), along a heading that is
//! set, or that follows from a target (approaching it, circling it).
//!
//! Orbit guidance uses the simulation stamp so each ship turns in its own orbital plane.
use eve_destiny::{DESTINY_SPACE_FRICTION, Vec3, integrate_carbon_motion};

use crate::ship::{Course, Ship};

pub(crate) const DESTINY_TICK_SECONDS: f64 = 1.0;

/// What a ship follows or orbits: where it is, how it moves and how big it is.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct Target {
    pub position: Vec3,
    pub radius: f64,
    /// Used to recover the target position at the start of each step.
    pub velocity: Vec3,
}

impl Target {
    /// Something that does not move.
    pub fn at_rest(position: Vec3, radius: f64) -> Self {
        Self { position, radius, velocity: Vec3::ZERO }
    }
}

fn sub(a: Vec3, b: Vec3) -> Vec3 {
    Vec3::new(a.x - b.x, a.y - b.y, a.z - b.z)
}

fn add(a: Vec3, b: Vec3) -> Vec3 {
    Vec3::new(a.x + b.x, a.y + b.y, a.z + b.z)
}

pub(crate) fn scale(a: Vec3, k: f64) -> Vec3 {
    Vec3::new(a.x * k, a.y * k, a.z * k)
}

fn length(a: Vec3) -> f64 {
    (a.x * a.x + a.y * a.y + a.z * a.z).sqrt()
}

fn cross(a: Vec3, b: Vec3) -> Vec3 {
    Vec3::new(a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x)
}

/// A vector of length 1 along `a`, if it has a direction.
pub fn unit(a: Vec3) -> Option<Vec3> {
    let l = length(a);
    (l.is_finite() && l > 1e-12).then(|| Vec3::new(a.x / l, a.y / l, a.z / l))
}

/// What a body moves with: where it is, how it moves and what moves it. A ship has these from its spec and its motion; a wreck or a can that a tractor beam
/// pulls has the mass and top speed the beam gives it (EVE.js `applyTractorActivationCommand`: mass 10, the beam's speed, speed fraction 1).
#[derive(Debug, Clone, Copy, PartialEq)]
pub(crate) struct Kinematics {
    pub position: Vec3,
    pub velocity: Vec3,
    /// A unit vector.
    pub direction: Vec3,
    pub speed_fraction: f64,
    pub radius: f64,
    pub mass: f64,
    pub agility: f64,
    pub max_velocity: f64,
}

impl Kinematics {
    /// The motion of a ship, as the steps read and write it.
    pub(crate) fn of_ship(ship: &Ship) -> Self {
        Self {
            position: ship.position,
            velocity: ship.velocity,
            direction: ship.direction,
            speed_fraction: ship.speed_fraction,
            radius: ship.spec.radius,
            mass: ship.spec.mass,
            agility: ship.spec.agility,
            max_velocity: ship.spec.max_velocity,
        }
    }

    /// Puts the place, velocity and heading that the steps made back into the ship.
    pub(crate) fn write_ship(self, ship: &mut Ship) {
        ship.position = self.position;
        ship.velocity = self.velocity;
        ship.direction = self.direction;
    }
}

/// A ball with no inertia attribute uses 1. A missing mass gives a one-second response.
fn inertial_mass(body: &Kinematics) -> f64 {
    let agility = if body.agility > 0.0 { body.agility } else { 1.0 };
    if body.mass > 0.0 { body.mass * agility } else { DESTINY_SPACE_FRICTION }
}

/// The speed the body is asked to fly at, in metres a second.
fn cruise(body: &Kinematics) -> f64 {
    body.max_velocity * body.speed_fraction
}

/// Moves the body for `seconds` under a thrust that carries it to `speed` along `thrust_direction` (the acceleration is the steady speed over the time
/// it takes).
pub(crate) fn integrate(body: &mut Kinematics, thrust_direction: Vec3, speed: f64, seconds: f64) {
    let inertial_mass = inertial_mass(body);
    let thrust = speed * DESTINY_SPACE_FRICTION / inertial_mass.max(1e-9);
    let motion = integrate_carbon_motion(
        body.position,
        body.velocity,
        scale(thrust_direction, thrust),
        inertial_mass,
        DESTINY_SPACE_FRICTION,
        seconds,
    );
    body.position = motion.position;
    body.velocity = motion.velocity;
}

/// [`integrate`] for a ship: its own numbers, and its place, velocity and heading written back.
pub(crate) fn integrate_ship(ship: &mut Ship, thrust_direction: Vec3, speed: f64, seconds: f64) {
    let mut body = Kinematics::of_ship(ship);
    integrate(&mut body, thrust_direction, speed, seconds);
    body.write_ship(ship);
}

/// Follow range is measured between the two surfaces.
fn follow_speed(body: &mut Kinematics, range: f64, target: Target) -> f64 {
    let standoff = range + body.radius + target.radius;
    approach_speed(body, standoff, target)
}

/// A coordinate order uses a stationary target with zero standoff.
fn approach_speed(body: &mut Kinematics, standoff: f64, target: Target) -> f64 {
    let away = sub(body.position, target.position);
    let outward = unit(away).unwrap_or(Vec3::new(1.0, 0.0, 0.0));
    let point = add(target.position, scale(outward, standoff));
    let separation = sub(point, body.position);
    let speed = cruise(body);
    let Some(direction) = unit(separation) else {
        return 0.0;
    };
    body.direction = direction;
    // Inside one tick's cruise distance the thrust falls as the fourth power of the remaining gap.
    let zone = speed * DESTINY_TICK_SECONDS;
    let distance = length(separation);
    if distance < zone { speed * (distance / zone).powi(4) } else { speed }
}

/// The orbital plane precesses by one milliradian per Destiny tick. Its initial latitude is ship-specific.
fn orbit_axis(ship_id: i64, stamp: u32) -> Vec3 {
    let phase = f64::from(stamp) * 0.001;
    let (sin_lon, cos_lon) = phase.sin_cos();
    let (sin_lat, cos_lat) = (phase + (ship_id & 0xffff) as f64).sin_cos();
    let truncate = |v: f64| (v * 1e7).trunc() / 1e7;
    Vec3::new(truncate(cos_lon * cos_lat), truncate(sin_lat), truncate(sin_lon * cos_lat))
}

/// Express the thrust in the plane spanned by the inward radius and the local tangent.
/// Outside the circle, aim at its tangent point. Within the 200 m transition, turn that
/// heading toward the local tangent. Inside the circle the radial component points out.
pub(crate) fn orbit_direction(
    ship: &Ship,
    at: Vec3,
    distance: f64,
    target: Target,
    stamp: u32,
) -> Option<Vec3> {
    if ship.spec.max_velocity * ship.speed_fraction <= 0.0 {
        return None;
    }
    let radius = distance + ship.spec.radius + target.radius;
    let offset = sub(target.position, at);
    let gap = length(offset) - radius;
    let inward = unit(offset).unwrap_or(Vec3::new(0.0, 0.0, 1.0));
    let tangent = unit(cross(orbit_axis(ship.spec.ship_id, stamp), inward)).unwrap_or(Vec3::ZERO);
    let blend = ((-(gap / 200.0).powi(2)).exp() * 1e7).trunc() / 1e7;
    let angle = if gap > 0.0 {
        let bearing = (radius / (radius + gap)).asin();
        bearing + (blend * bearing.cos()).asin()
    } else {
        std::f64::consts::PI - blend.asin()
    };
    let (along, radial) = angle.sin_cos();
    unit(add(scale(inward, radial), scale(tangent, along)))
}

/// The target snapshot is at the end of the interval.
fn target_at_start(target: Target, remaining: f64) -> Target {
    Target { position: sub(target.position, scale(target.velocity, remaining)), ..target }
}

pub(crate) fn pull(body: &mut Kinematics, range: f64, target: Target, seconds: f64) {
    let mut remaining = seconds;
    while remaining > 1e-9 {
        let step = remaining.min(DESTINY_TICK_SECONDS);
        let speed = follow_speed(body, range, target_at_start(target, remaining));
        integrate(body, body.direction, speed, step);
        remaining -= step;
    }
}

/// Moves `ship` for `seconds`. `target` is what the ship follows or orbits, when its course has one and the scene knows it.
pub fn advance(ship: &mut Ship, seconds: f64, target: Option<Target>) {
    advance_at(ship, seconds, target, crate::scene::unix_millis_to_filetime(0));
}

pub(crate) fn advance_at(ship: &mut Ship, seconds: f64, target: Option<Target>, from: i64) {
    if !seconds.is_finite() || seconds <= 0.0 {
        return;
    }
    let mut body = Kinematics::of_ship(ship);
    let offset =
        from.rem_euclid(crate::scene::TICKS_PER_SECOND) as f64 / crate::scene::TICKS_PER_SECOND as f64;
    match (ship.course, target) {
        (Course::Stop, _) if body.velocity.y != 0.0 => {
            // EvolveStop damps the vertical component once at the start of each Destiny tick.
            let mut remaining = seconds;
            if offset > 0.0 {
                let step = remaining.min(DESTINY_TICK_SECONDS - offset);
                integrate(&mut body, ship.direction, 0.0, step);
                remaining -= step;
            }
            while remaining > 1e-9 {
                body.velocity.y *= 0.93 / 1.07;
                let step = remaining.min(DESTINY_TICK_SECONDS);
                integrate(&mut body, ship.direction, 0.0, step);
                remaining -= step;
            }
        }
        (Course::Follow { .. } | Course::Orbit { .. }, Some(_)) | (Course::GotoPoint { .. }, _) => {
            let mut remaining = seconds;
            let mut tick = crate::scene::stamp_at(from);
            let mut span = DESTINY_TICK_SECONDS - offset;
            let mut held = ship.guidance_speed.take().filter(|_| offset > 0.0);
            while remaining > 1e-9 {
                let step = remaining.min(span);
                let speed = held.take().unwrap_or_else(|| match (ship.course, target) {
                    (Course::Orbit { distance, .. }, Some(target)) => {
                        let target = target_at_start(target, remaining);
                        if let Some(direction) = orbit_direction(ship, body.position, distance, target, tick)
                        {
                            body.direction = direction;
                            cruise(&body)
                        } else {
                            0.0
                        }
                    }
                    (Course::Follow { range, .. }, Some(target)) => {
                        follow_speed(&mut body, range, target_at_start(target, remaining))
                    }
                    (Course::GotoPoint { point }, _) => {
                        approach_speed(&mut body, 0.0, Target::at_rest(point, 0.0))
                    }
                    _ => unreachable!(),
                });
                let heading = body.direction;
                integrate(&mut body, heading, speed, step);
                if step < span {
                    ship.guidance_speed = Some(speed);
                }
                remaining -= step;
                span = DESTINY_TICK_SECONDS;
                tick = tick.wrapping_add(1);
            }
        }
        _ => {
            let speed = match ship.course {
                Course::Goto => cruise(&body),
                _ => 0.0,
            };
            integrate(&mut body, ship.direction, speed, seconds);
        }
    }
    body.write_ship(ship);
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::ship::ShipSpec;

    fn ship(course: Course) -> Ship {
        let spec = ShipSpec {
            stance: None,
            ship_id: 1,
            character_id: 2,
            owner_id: 2,
            corporation_id: 3,
            modules: Vec::new(),
            ..crate::scene::tests::spec()
        };
        Ship::new(spec, Vec3::ZERO, Vec3::ZERO, Vec3::new(1.0, 0.0, 0.0), 1.0, course, 0)
    }

    fn distance(ship: &Ship, target: Target) -> f64 {
        length(sub(ship.position, target.position))
    }

    #[test]
    fn a_ship_going_straight_covers_its_speed_times_the_time() {
        let mut s = ship(Course::Goto);
        s.velocity = Vec3::new(339.25, 0.0, 0.0);
        advance(&mut s, 10.0, None);
        assert!((s.position.x - 3392.5).abs() < 1e-6, "{}", s.position.x);
    }

    #[test]
    fn approach_thrust_falls_to_one_sixteenth_at_half_a_ticks_travel() {
        let mut s = ship(Course::GotoPoint { point: Vec3::new(50.0, 0.0, 0.0) });
        s.spec.max_velocity = 100.0;
        s.spec.mass = 1_000_000.0;
        s.spec.agility = 1.0;
        advance(&mut s, 1.0, None);
        let decay = (-1.0_f64).exp();
        assert!((s.velocity.x - 6.25 * (1.0 - decay)).abs() < 1e-9);
        assert!((s.position.x - 6.25 * decay).abs() < 1e-9);
    }

    #[test]
    fn position_queries_do_not_change_ten_minutes_of_tick_guidance() {
        let target = Target::at_rest(Vec3::new(2_000.0, 0.0, 0.0), 100.0);
        for course in [
            Course::GotoPoint { point: Vec3::new(150.0, 0.0, 0.0) },
            Course::Follow { target: 7, range: 1_700.0 },
            Course::Orbit { target: 7, distance: 1_400.0 },
        ] {
            let mut whole = ship(course);
            let mut split = whole.clone();
            let start = crate::scene::unix_millis_to_filetime(0);
            advance_at(&mut whole, 600.0, Some(target), start);
            for quarter in 0..2_400 {
                advance_at(
                    &mut split,
                    0.25,
                    Some(target),
                    start + quarter * crate::scene::TICKS_PER_SECOND / 4,
                );
            }
            assert!(length(sub(whole.position, split.position)) < 1e-8, "{course:?}");
            assert!(length(sub(whole.velocity, split.velocity)) < 1e-8, "{course:?}");
        }
    }

    #[test]
    fn a_ship_following_a_target_coasts_past_the_standoff_then_returns() {
        let target = Target::at_rest(Vec3::new(50_000.0, 0.0, 0.0), 1_000.0);
        let mut s = ship(Course::Follow { target: 7, range: 2_500.0 });
        advance(&mut s, 200.0, Some(target));
        let standoff = 2_500.0 + 47.0 + 1_000.0;
        // One-second Carbon steps with equilibrium speed 339.25 * min(1, (error / 339.25)^4).
        assert!((distance(&s, target) - standoff + 17.70825).abs() < 0.001);
        assert!(length(s.velocity) < 1.0, "it has stopped: {}", length(s.velocity));
        advance(&mut s, 200.0, Some(target));
        assert!((distance(&s, target) - standoff + 17.03954).abs() < 0.001);
    }

    #[test]
    fn a_ship_sent_to_a_point_brakes_after_overshooting_it() {
        let point = Vec3::new(20_000.0, 0.0, 0.0);
        let mut s = ship(Course::GotoPoint { point });
        s.speed_fraction = 1.0;
        advance(&mut s, 120.0, None);
        assert!((s.position.x - point.x - 19.32205).abs() < 0.001);
        assert!(length(s.velocity) < 1.0, "it has stopped: {}", length(s.velocity));
        advance(&mut s, 120.0, None);
        assert!((s.position.x - point.x - 18.60798).abs() < 0.001);
        let mut far = ship(Course::GotoPoint { point });
        far.speed_fraction = 1.0;
        advance(&mut far, 1.0, None);
        assert!(distance(&far, Target::at_rest(point, 0.0)) > 1_000.0, "{:?}", far.position);
    }

    #[test]
    fn a_ship_following_heads_for_its_target() {
        let target = Target::at_rest(Vec3::new(0.0, 0.0, 90_000.0), 0.0);
        let mut s = ship(Course::Follow { target: 7, range: 0.0 });
        advance(&mut s, 1.0, Some(target));
        assert!(s.direction.z > 0.999, "{:?}", s.direction);
    }

    #[test]
    fn orbit_approach_aims_at_the_tangent_of_the_requested_circle() {
        // At 5 km from a 3 km orbit the tangent makes a 3-4-5 triangle.
        let target = Target::at_rest(Vec3::ZERO, 500.0);
        let mut s = ship(Course::Orbit { target: 7, distance: 2_453.0 });
        s.position = Vec3::new(-5_000.0, 0.0, 0.0);
        advance(&mut s, 1.0, Some(target));
        assert!((s.direction.x - 0.8).abs() < 1e-9);
        assert!((s.direction.z + 0.6).abs() < 1e-9);
        // A different orbital normal for the same position reverses the turn.
        s.spec.ship_id = 4;
        s.position = Vec3::new(-5_000.0, 0.0, 0.0);
        s.velocity = Vec3::ZERO;
        advance(&mut s, 1.0, Some(target));
        assert!((s.direction.z - 0.6).abs() < 1e-9);
    }

    #[test]
    fn orbital_inertia_carries_the_ship_outside_the_requested_radius() {
        let target = Target::at_rest(Vec3::ZERO, 500.0);
        let radius = 5_000.0 + 47.0 + 500.0;
        let mut s = ship(Course::Orbit { target: 7, distance: 5_000.0 });
        s.position = Vec3::new(radius, 0.0, 0.0);
        s.velocity = Vec3::new(0.0, 0.0, 339.25);
        // Independent radial/tangential calculation with tau = 1.163 * 4.0185 s.
        // Position advances by v_eq + tau * (1 - exp(-1/tau)) * (v - v_eq) each second.
        let mut peak = 0.0_f64;
        for tick in 0..240 {
            advance_at(&mut s, 1.0, Some(target), crate::scene::unix_millis_to_filetime(tick * 1000));
            peak = peak.max(distance(&s, target) - radius);
            if tick == 0 {
                assert!((distance(&s, target) - radius.hypot(339.25)).abs() < 1e-6);
            }
        }
        assert!((peak - 419.4933).abs() < 0.001);
        assert!((distance(&s, target) - radius - 296.2017).abs() < 0.001);
        assert!((s.position.y + 1152.5364).abs() < 0.001);
    }

    #[test]
    fn a_ship_with_no_top_speed_holds_its_place_while_it_orbits() {
        // a QA-spawned NPC (`/npc ... still`) has no top speed (a Pochven sentry has none either): an orbit asks it for no speed, however fast its target goes
        let target = Target { position: Vec3::ZERO, radius: 500.0, velocity: Vec3::new(339.0, 0.0, 0.0) };
        let start = Vec3::new(10_000.0, 0.0, 0.0);
        let mut s = ship(Course::Orbit { target: 7, distance: 5_000.0 });
        s.spec.max_velocity = 0.0;
        s.position = start;
        for _ in 0..60 {
            advance(&mut s, 1.0, Some(target));
        }
        assert!(distance(&s, Target::at_rest(start, 0.0)) < 1.0, "{:?}", s.position);
        assert!(length(s.velocity) < 1.0, "{:?}", s.velocity);
    }

    #[test]
    fn a_moving_target_is_followed_at_the_gap_that_sustains_its_speed() {
        let mut s = ship(Course::Follow { target: 7, range: 500.0 });
        s.spec.max_velocity = 500.0;
        let mut target = Target {
            position: Vec3::new(3_000.0, 0.0, 0.0),
            radius: 30.0,
            velocity: Vec3::new(339.0, 0.0, 0.0),
        };
        for _ in 0..960 {
            target.position.x += 339.0 * 0.25;
            advance(&mut s, 0.25, Some(target));
        }
        let gap = distance(&s, target);
        let standoff = 500.0 + 47.0 + 30.0;
        // At equilibrium the homing thrust must supply the target's 339 m/s.
        let lag = 500.0 * (339.0_f64 / 500.0).powf(0.25);
        assert!((gap - standoff - lag).abs() < 0.01);
        assert!((s.velocity.x - 339.0).abs() < 5.0, "at the target's speed: {:?}", s.velocity);
    }

    #[test]
    fn a_ship_that_is_slower_than_the_target_it_follows_falls_behind() {
        let mut s = ship(Course::Follow { target: 7, range: 500.0 });
        s.spec.max_velocity = 200.0;
        let mut target = Target {
            position: Vec3::new(1_000.0, 0.0, 0.0),
            radius: 30.0,
            velocity: Vec3::new(339.0, 0.0, 0.0),
        };
        for _ in 0..240 {
            target.position.x += 339.0 * 0.25;
            advance(&mut s, 0.25, Some(target));
        }
        assert!(distance(&s, target) > 10_000.0);
        assert!(length(s.velocity) <= 200.0 + 1.0);
    }

    #[test]
    fn a_ship_whose_target_is_unknown_slows_down_where_it_is() {
        let mut s = ship(Course::Follow { target: 7, range: 0.0 });
        s.velocity = Vec3::new(339.25, 0.0, 0.0);
        advance(&mut s, 60.0, None);
        assert!(length(s.velocity) < 0.01);
    }

    #[test]
    fn no_time_is_no_motion() {
        let mut s = ship(Course::Goto);
        advance(&mut s, 0.0, None);
        advance(&mut s, -1.0, None);
        advance(&mut s, f64::NAN, None);
        assert_eq!(s.position, Vec3::ZERO);
    }

    fn body(mass: f64, agility: f64, velocity: Vec3) -> Kinematics {
        Kinematics {
            position: Vec3::ZERO,
            velocity,
            direction: Vec3::new(1.0, 0.0, 0.0),
            speed_fraction: 0.0,
            radius: 10.0,
            mass,
            agility,
            max_velocity: 100.0,
        }
    }

    #[test]
    fn inertia_defaults_apply_only_to_missing_values_and_preserve_light_balls() {
        assert_eq!(inertial_mass(&body(2_000_000.0, 3.0, Vec3::ZERO)), 6_000_000.0);
        assert_eq!(inertial_mass(&body(10.0, 0.0, Vec3::ZERO)), 10.0);
        assert_eq!(inertial_mass(&body(0.0, 1.0, Vec3::ZERO)), 1_000_000.0);
    }

    #[test]
    fn zero_thrust_from_rest_keeps_a_body_still() {
        let mut b = body(1_000_000.0, 1.0, Vec3::ZERO);
        integrate(&mut b, Vec3::new(1.0, 0.0, 0.0), 0.0, 5.0);
        assert_eq!(b.velocity, Vec3::ZERO);
        assert_eq!(b.position, Vec3::ZERO);
    }

    #[test]
    fn zero_thrust_lets_a_moving_body_slow_by_drag_alone() {
        // inertial mass 1e6 over friction 1e6 is lambda 1, so after one second the velocity is the start velocity times e^-1
        let mut b = body(1_000_000.0, 1.0, Vec3::new(100.0, 0.0, 0.0));
        integrate(&mut b, Vec3::new(1.0, 0.0, 0.0), 0.0, 1.0);
        let expected = 100.0 * (-1.0_f64).exp();
        assert!((b.velocity.x - expected).abs() < 1e-9, "{}", b.velocity.x);
        assert_eq!(b.velocity.y, 0.0);
        assert_eq!(b.velocity.z, 0.0);
    }
}
