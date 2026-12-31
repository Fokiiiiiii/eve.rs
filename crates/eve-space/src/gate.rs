//! Stargates: where a warp to one ends, how near a ship has to be to jump, and where a ship that has jumped appears.
//!
//! Pilot warps use the near surface as their aim before the usual warp jitter. Jump arrivals use a cone facing out of the gate.
use std::f64::consts::PI;

use eve_destiny::Vec3;

use crate::warp::PythonRandom;
use crate::world::{Body, Detail};

/// How far off a gate's surface a ship may be and still jump.
pub const JUMP_RANGE: f64 = 2_500.0;
/// How far off the gate's surface a ship that has jumped appears.
pub(crate) const ARRIVAL_CLEARANCE: f64 = 12_000.0;
/// The half angle of the cone in front of a gate that ships appear in.
const ARRIVAL_CONE: f64 = PI / 4.0;
/// The radius given to a gate whose type has none.
const DEFAULT_RADIUS: f64 = 15_000.0;

/// The size of a gate as ships meet it.
pub fn radius(gate: &Body) -> f64 {
    if gate.radius > 0.0 { gate.radius } else { DEFAULT_RADIUS }
}

fn add(a: Vec3, b: Vec3) -> Vec3 {
    Vec3::new(a.x + b.x, a.y + b.y, a.z + b.z)
}

fn scale(v: Vec3, by: f64) -> Vec3 {
    Vec3::new(v.x * by, v.y * by, v.z * by)
}

fn dot(a: Vec3, b: Vec3) -> f64 {
    a.x * b.x + a.y * b.y + a.z * b.z
}

fn cross(a: Vec3, b: Vec3) -> Vec3 {
    Vec3::new(a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x)
}

fn unit(v: Vec3, otherwise: Vec3) -> Vec3 {
    let length = dot(v, v).sqrt();
    if length.is_finite() && length > 0.0 { scale(v, 1.0 / length) } else { otherwise }
}

/// The way a gate faces: along the line from its system to the one it leads to (the reference derives it so, as the data gives no rotation of
/// a gate's own; the rotation the client is sent is that direction turned into yaw and pitch, which is not a way back to it), or away from
/// the star for a gate whose destination is not known.
pub fn forward(gate: &Body) -> Vec3 {
    if let Detail::Stargate { heading: Some(heading), .. } = &gate.detail {
        return unit(**heading, Vec3::new(1.0, 0.0, 0.0));
    }
    unit(gate.position, Vec3::new(1.0, 0.0, 0.0))
}

/// Aim at the near surface. Only a requested range beyond jump reach moves the aim farther out.
pub fn warp_exit_point(gate: &Body, ship_position: Vec3, ship_direction: Vec3, range: f64) -> Vec3 {
    let from_gate = unit(
        Vec3::new(
            ship_position.x - gate.position.x,
            ship_position.y - gate.position.y,
            ship_position.z - gate.position.z,
        ),
        unit(ship_direction, Vec3::new(1.0, 0.0, 0.0)),
    );
    let range = range.max(0.0);
    let surface = radius(gate) + if range > JUMP_RANGE { range } else { 0.0 };
    add(gate.position, scale(from_gate, surface))
}

/// Where a ship that has jumped appears and which way it faces: along a direction in the cone in front of the gate, at the gate's radius, the
/// ship's radius and [`ARRIVAL_CLEARANCE`] from the gate's centre. The direction is uniform over the cap of the cone.
pub fn arrival(gate: &Body, ship_radius: f64, random: &mut PythonRandom) -> (Vec3, Vec3) {
    let facing = forward(gate);
    let cos_limit = ARRIVAL_CONE.cos();
    let cos_theta = 1.0 - random.random() * (1.0 - cos_limit);
    let sin_theta = (1.0 - cos_theta * cos_theta).max(0.0).sqrt();
    let phi = random.random() * PI * 2.0;
    let reference = if facing.x.abs() < 0.9 { Vec3::new(1.0, 0.0, 0.0) } else { Vec3::new(0.0, 1.0, 0.0) };
    let right = unit(cross(reference, facing), Vec3::new(0.0, 1.0, 0.0));
    let up = unit(cross(facing, right), Vec3::new(0.0, 0.0, 1.0));
    let direction = unit(
        add(
            scale(facing, cos_theta),
            add(scale(right, sin_theta * phi.cos()), scale(up, sin_theta * phi.sin())),
        ),
        facing,
    );
    let offset = radius(gate) + ship_radius.max(0.0) + ARRIVAL_CLEARANCE;
    (add(gate.position, scale(direction, offset)), direction)
}

/// How far a ship is from a gate's surface.
pub fn surface_distance(gate: &Body, ship_position: Vec3, ship_radius: f64) -> f64 {
    let (dx, dy, dz) = (
        ship_position.x - gate.position.x,
        ship_position.y - gate.position.y,
        ship_position.z - gate.position.z,
    );
    ((dx * dx + dy * dy + dz * dz).sqrt() - radius(gate) - ship_radius).max(0.0)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::world::BodyKind;

    fn gate() -> Body {
        Body {
            id: 50_016_630,
            type_id: 16_922,
            group_id: 10,
            category_id: 2,
            owner_id: 500_006,
            name: "Stargate (Test)".into(),
            kind: BodyKind::Stargate,
            position: Vec3::new(1.0e9, -2.0e8, 3.0e9),
            radius: 12_000.0,
            graphic_id: None,
            detail: Detail::Stargate {
                destination_system: 30_100_034,
                destination_gate: 50_016_839,
                destination_name: "Test".into(),
                destination_security: 0.5,
                destination_faction: None,
                hazardous: false,
                facing: Some(Box::new([90.0, 0.0, 0.0])),
                heading: Some(Box::new(Vec3::new(0.6, 0.0, 0.8))),
            },
        }
    }

    fn distance(a: Vec3, b: Vec3) -> f64 {
        dot(Vec3::new(a.x - b.x, a.y - b.y, a.z - b.z), Vec3::new(a.x - b.x, a.y - b.y, a.z - b.z)).sqrt()
    }

    fn close(a: Vec3, b: Vec3) -> bool {
        distance(a, b) < 1e-9
    }

    #[test]
    fn a_gate_faces_along_the_line_to_the_system_it_leads_to() {
        let facing = |heading: Option<Vec3>| {
            let mut gate = gate();
            let Detail::Stargate { heading: slot, .. } = &mut gate.detail else { unreachable!() };
            *slot = heading.map(Box::new);
            forward(&gate)
        };
        assert!(close(facing(Some(Vec3::new(0.0, 0.6, 0.8))), Vec3::new(0.0, 0.6, 0.8)));
        assert!(
            close(facing(Some(Vec3::new(0.0, 3.0, 4.0))), Vec3::new(0.0, 0.6, 0.8)),
            "a vector that is not a unit one is made one"
        );
        let expected = unit(gate().position, Vec3::new(1.0, 0.0, 0.0));
        assert!(close(facing(None), expected), "no destination: the way out from the star");
    }

    #[test]
    fn a_cloned_gate_retains_its_own_heading_and_facing() {
        let original = gate();
        let mut changed = original.clone();
        let Detail::Stargate { heading, facing, .. } = &mut changed.detail else { unreachable!() };
        **heading.as_mut().unwrap() = Vec3::new(0.0, 0.0, -1.0);
        **facing.as_mut().unwrap() = [180.0, 0.0, 0.0];
        assert!(close(forward(&original), Vec3::new(0.6, 0.0, 0.8)));
        assert!(close(forward(&changed), Vec3::new(0.0, 0.0, -1.0)));
        let Detail::Stargate { facing, .. } = &original.detail else { unreachable!() };
        assert_eq!(facing.as_deref(), Some(&[90.0, 0.0, 0.0]));
        let Detail::Stargate { facing, .. } = &changed.detail else { unreachable!() };
        assert_eq!(facing.as_deref(), Some(&[180.0, 0.0, 0.0]));
    }

    #[test]
    fn a_ship_that_has_jumped_appears_in_the_cone_at_the_radii_and_the_clearance() {
        let gate = gate();
        for seed in 0..200 {
            let (position, direction) = arrival(&gate, 47.0, &mut PythonRandom::new(seed));
            assert!((dot(direction, direction) - 1.0).abs() < 1e-12);
            assert!(
                dot(direction, forward(&gate)) >= (PI / 4.0).cos() - 1e-12,
                "seed {seed} is outside the cone"
            );
            let gap = distance(position, gate.position);
            assert!((gap - (12_000.0 + 47.0 + 12_000.0)).abs() < 1e-6, "seed {seed}: {gap}");
            let along = add(gate.position, scale(direction, gap));
            assert!(distance(position, along) < 1e-6, "the point is along the direction");
        }
    }

    #[test]
    fn the_arrivals_fill_the_cone_rather_than_crowd_its_axis() {
        // uniform over the cap: the mean of cos(theta) is (1 + cos limit) / 2, not near 1
        let gate = gate();
        let mean = (0..2_000)
            .map(|seed| dot(arrival(&gate, 0.0, &mut PythonRandom::new(seed)).1, forward(&gate)))
            .sum::<f64>()
            / 2_000.0;
        let expected = (1.0 + (PI / 4.0).cos()) / 2.0;
        assert!((mean - expected).abs() < 0.01, "{mean} against {expected}");
    }

    #[test]
    fn a_warp_to_a_gate_aims_at_its_near_surface_before_jitter() {
        let gate = gate();
        let ship = add(gate.position, Vec3::new(-1.0e9, 0.0, 0.0));
        let aim = warp_exit_point(&gate, ship, Vec3::ZERO, 0.0);
        assert_eq!(aim, add(gate.position, Vec3::new(-12_000.0, 0.0, 0.0)));
        for seed in 0..200 {
            let landing = crate::warp::jitter(aim, &mut PythonRandom::new(seed));
            assert!(distance(landing, aim) <= 2_500.0);
            assert!(surface_distance(&gate, landing, 0.0) <= JUMP_RANGE);
        }
    }

    #[test]
    fn a_range_within_the_jump_range_changes_nothing_and_one_beyond_it_sets_the_sphere_that_far_out() {
        let gate = gate();
        let ship = Vec3::new(-5.0e10, 0.0, 0.0);
        let land = |range: f64| warp_exit_point(&gate, ship, Vec3::ZERO, range);
        assert_eq!(land(0.0), land(1_000.0));
        assert_eq!(land(0.0), land(2_500.0), "the jump range itself is not beyond it");
        let moved = distance(land(0.0), land(20_000.0));
        assert!((moved - 20_000.0).abs() < 1e-3, "the sphere went 20 000 m further out: {moved} m");
    }

    #[test]
    fn the_same_seed_gives_the_same_arrival() {
        let gate = gate();
        assert_eq!(
            arrival(&gate, 30.0, &mut PythonRandom::new(9)),
            arrival(&gate, 30.0, &mut PythonRandom::new(9))
        );
    }

    #[test]
    fn range_is_measured_between_surfaces() {
        let gate = gate();
        let at = |gap: f64| add(gate.position, Vec3::new(12_000.0 + 47.0 + gap, 0.0, 0.0));
        assert!((surface_distance(&gate, at(2_500.0), 47.0) - 2_500.0).abs() < 1e-6);
        assert_eq!(surface_distance(&gate, gate.position, 47.0), 0.0, "inside is no distance");
        let mut bare = gate.clone();
        bare.radius = 0.0;
        assert_eq!(radius(&bare), 15_000.0, "a type with no radius has the default");
    }
}
