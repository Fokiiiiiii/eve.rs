use super::collision_index::{Bounds, Candidates, CollisionIndex, StaticCollisionIndex};
use super::*;

/// Until when the protection spares a ship from every station, and the station it is still leaving (a ship that undocked: `leaving_station`).
pub(super) type Spare = (i64, Option<i64>);

/// Whether a station or structure spares the ship: a protected ship is spared by every one, a ship that is leaving one by that one alone (the
/// reference's ships fly out of their station's sphere without being bumped; the undock point lies inside it).
pub(super) fn spares(spare: Spare, body: &crate::world::Body, now: i64) -> bool {
    super::docking::is_dock_body(body) && (spare.0 > now || spare.1 == Some(body.id))
}

/// All eligible ships are already active in ordinary scene settlement. A set is
/// needed only for a local settlement whose collisions can activate other ships.
struct ActiveShips(Option<BTreeSet<SessionId>>);

impl ActiveShips {
    fn new(only: Option<SessionId>) -> Self {
        Self(only.map(|session| BTreeSet::from([session])))
    }

    fn contains(&self, session: &SessionId) -> bool {
        self.0.as_ref().is_none_or(|active| active.contains(session))
    }

    fn insert(&mut self, session: SessionId) {
        if let Some(active) = &mut self.0 {
            active.insert(session);
        }
    }

    fn extend(&mut self, sessions: impl Iterator<Item = SessionId>) {
        if let Some(active) = &mut self.0 {
            active.extend(sessions);
        }
    }
}

impl Scene {
    /// Resolves swept contacts and remaining overlaps after ordinary movement settlement.
    pub(super) fn resolve_collisions(
        &mut self,
        now: i64,
        only: Option<SessionId>,
        starts: Option<&BTreeMap<SessionId, (i64, Vec3, bool)>>,
    ) {
        self.resolve_collisions_with_active::<true>(now, ActiveShips::new(only), starts);
    }

    fn resolve_collisions_with_active<const REUSE_BOUNDS: bool>(
        &mut self,
        now: i64,
        mut active: ActiveShips,
        starts: Option<&BTreeMap<SessionId, (i64, Vec3, bool)>>,
    ) {
        // a ship that is out of the sphere of the station it undocked from is no longer spared by it
        let system = Arc::clone(&self.system);
        for pilot in self.pilots.values_mut() {
            if let Some(station) = pilot.leaving_station
                && system.body(station).is_none_or(|body| {
                    collision_contact(body.position, pilot.ship.position, body.radius, pilot.ship.spec.radius)
                        .is_none()
                })
            {
                pilot.leaving_station = None;
            }
        }
        let mut ships: Vec<(SessionId, Spare, &mut Ship)> = self
            .pilots
            .iter_mut()
            .filter(|(session, pilot)| {
                !self.controlled_structures.contains_key(session)
                    && pilot.settled_at == now
                    && !self.drones.contains_key(session)
                    && pilot.flight.is_none()
                    && pilot.docking.is_none()
                    && pilot.jump.is_none()
                    && !pilot.jump_cloaked
            })
            .map(|(session, pilot)| {
                (*session, (pilot.protected_until, pilot.leaving_station), &mut pilot.ship)
            })
            .collect();
        if !ships.iter().any(|(session, _, _)| active.contains(session)) {
            return;
        }
        // SolarSystem is copy-on-write; even an in-place Arc::make_mut dissociates weak pointers.
        let system_key = Arc::downgrade(&self.system);
        if !self.collision_bodies.0.ptr_eq(&system_key) {
            self.collision_bodies = (
                system_key,
                StaticCollisionIndex::new(
                    system.bodies.iter().map(|body| Bounds::path(body.position, body.position, body.radius)),
                ),
            );
        }
        let bodies = &self.collision_bodies.1;
        let mut bumped = BTreeSet::new();
        if let Some(starts) = starts {
            resolve_swept_collisions(
                &mut ships,
                (&system.bodies, bodies),
                starts,
                now,
                &mut active,
                &mut bumped,
            );
        }

        let sphere = |ship: &Ship| Bounds::sphere(ship.position, ship.spec.radius);
        let mut index = CollisionIndex::new(ships.iter().map(|(_, _, ship)| sphere(ship)));
        let mut hits = Vec::new();
        let ship_count = ships.len();
        for _ in 0..4 {
            let mut collided = BTreeSet::new();
            for left_index in 0..ships.len() {
                // Each successful bump refits its affected leaves before the next row.
                let bounds =
                    if REUSE_BOUNDS { index.leaf_bounds(left_index) } else { sphere(ships[left_index].2) };
                index.candidates(bounds, left_index + 1, &mut hits);
                let mut pairs = Candidates::new(&hits);
                while let Some(right_index) = pairs.next() {
                    let left_session = ships[left_index].0;
                    let right_session = ships[right_index].0;
                    if !active.contains(&left_session) && !active.contains(&right_session) {
                        continue;
                    }
                    let (left, right) = ships.split_at_mut(right_index);
                    if bump_ships(left[left_index].2, right[0].2) {
                        pairs.after_bump(right_index + 1, ship_count);
                        index.update(left_index, sphere(left[left_index].2));
                        index.update(right_index, sphere(right[0].2));
                        collided.insert(left_session);
                        collided.insert(right_session);
                    }
                }
            }
            for (i, (session, spare, ship)) in ships.iter_mut().enumerate() {
                if !active.contains(session) {
                    continue;
                }
                let bounds = if REUSE_BOUNDS { index.leaf_bounds(i) } else { sphere(ship) };
                bodies.candidates(bounds, 0, &mut hits);
                let mut candidates = Candidates::new(&hits);
                while let Some(j) = candidates.next() {
                    let body = &system.bodies[j];
                    if matches!(body.kind, BodyKind::Belt | BodyKind::AbyssalEnvironment)
                        || spares(*spare, body, now)
                    {
                        continue;
                    }
                    if bump_ship_body(ship, body) {
                        candidates.after_bump(j + 1, system.bodies.len());
                        index.update(i, sphere(ship));
                        collided.insert(*session);
                    }
                }
            }
            if collided.is_empty() {
                break;
            }
            active.extend(collided.iter().copied());
            bumped.extend(collided);
        }

        for (session, _, ship) in ships {
            if bumped.contains(&session) {
                settle_bumped_ship(ship);
            }
        }
        for session in bumped {
            let Some((ship_id, position, velocity, direction, speed_fraction, course)) =
                self.pilots.get(&session).map(|pilot| {
                    let ship = &pilot.ship;
                    (
                        id(ship.spec.ship_id),
                        ship.position,
                        ship.velocity,
                        ship.direction,
                        ship.speed_fraction,
                        ship.course,
                    )
                })
            else {
                continue;
            };
            let mut recipients = self.observers_of(session);
            if self.pilots.get(&session).is_some_and(|pilot| pilot.bound) {
                recipients.insert(0, session);
            }
            if recipients.is_empty() {
                continue;
            }
            let stamp = self.next_stamp(now);
            let mut actions = vec![
                payload::action(
                    stamp,
                    "SetBallPosition",
                    with_id(&ship_id, vector(position.x, position.y, position.z)),
                ),
                payload::action(
                    stamp,
                    "SetBallVelocity",
                    with_id(&ship_id, vector(velocity.x, velocity.y, velocity.z)),
                ),
            ];
            if !keeps_course_after_bump(course) {
                actions.push(payload::action(
                    stamp,
                    "SetSpeedFraction",
                    [ship_id.clone(), real(speed_fraction)],
                ));
                if matches!(course, Course::Stop) {
                    actions.push(payload::action(stamp, "Stop", [ship_id]));
                } else {
                    actions.push(payload::action(
                        stamp,
                        "GotoDirection",
                        [ship_id, real(direction.x), real(direction.y), real(direction.z)],
                    ));
                }
            }
            self.backlog.extend(Self::broadcast_update(recipients, actions));
        }
    }
}

pub(super) fn finite_vector(vector: Vec3) -> bool {
    vector.x.is_finite() && vector.y.is_finite() && vector.z.is_finite()
}

pub(super) fn collision_contact(
    from: Vec3,
    to: Vec3,
    from_radius: f64,
    to_radius: f64,
) -> Option<(Vec3, f64)> {
    if !finite_vector(from)
        || !finite_vector(to)
        || !from_radius.is_finite()
        || !to_radius.is_finite()
        || from_radius <= 0.0
        || to_radius <= 0.0
    {
        return None;
    }
    let radii = from_radius + to_radius;
    if !radii.is_finite() {
        return None;
    }
    let delta = vector_sub(to, from);
    if !finite_vector(delta) {
        return None;
    }
    let distance = delta.x.hypot(delta.y).hypot(delta.z);
    if !distance.is_finite() || distance >= radii {
        return None;
    }
    let normal = if distance == 0.0 {
        // Identical centers use a fixed axis; BTreeMap order makes ship pairs deterministic.
        Vec3::new(1.0, 0.0, 0.0)
    } else {
        Vec3::new(delta.x / distance, delta.y / distance, delta.z / distance)
    };
    Some((normal, radii - distance))
}

pub(super) fn collision_mass_shares(a_mass: f64, b_mass: f64) -> (f64, f64) {
    let a_mass = if a_mass.is_finite() && a_mass > 0.0 { a_mass } else { 1.0 };
    let b_mass = if b_mass.is_finite() && b_mass > 0.0 { b_mass } else { 1.0 };
    let scale = a_mass.max(b_mass);
    let a = a_mass / scale;
    let b = b_mass / scale;
    let total = a + b;
    (b / total, a / total)
}

pub(super) fn bump_ships(a: &mut Ship, b: &mut Ship) -> bool {
    let Some((normal, penetration)) = collision_contact(a.position, b.position, a.spec.radius, b.spec.radius)
    else {
        return false;
    };
    let (a_share, b_share) = collision_mass_shares(a.spec.mass, b.spec.mass);
    let a_position = Vec3::new(
        a.position.x - normal.x * penetration * a_share,
        a.position.y - normal.y * penetration * a_share,
        a.position.z - normal.z * penetration * a_share,
    );
    let b_position = Vec3::new(
        b.position.x + normal.x * penetration * b_share,
        b.position.y + normal.y * penetration * b_share,
        b.position.z + normal.z * penetration * b_share,
    );
    if !finite_vector(a_position) || !finite_vector(b_position) {
        return false;
    }
    a.position = a_position;
    b.position = b_position;
    let (a_velocity, b_velocity) = bumped_ship_pair_velocity(a, b, normal);
    a.velocity = a_velocity;
    b.velocity = b_velocity;
    true
}

pub(super) fn bump_ship_body(ship: &mut Ship, body: &crate::world::Body) -> bool {
    let Some((normal, _)) = collision_contact(body.position, ship.position, body.radius, ship.spec.radius)
    else {
        return false;
    };
    let position = Vec3::new(
        body.position.x + normal.x * (body.radius + ship.spec.radius),
        body.position.y + normal.y * (body.radius + ship.spec.radius),
        body.position.z + normal.z * (body.radius + ship.spec.radius),
    );
    if !finite_vector(position) {
        return false;
    }
    ship.position = position;
    ship.velocity = bumped_ship_body_velocity(ship.velocity, normal);
    true
}

pub(super) fn collision_dot(a: Vec3, b: Vec3) -> f64 {
    a.x * b.x + a.y * b.y + a.z * b.z
}

pub(super) fn collision_lerp(from: Vec3, to: Vec3, fraction: f64) -> Vec3 {
    let delta = vector_sub(to, from);
    Vec3::new(from.x + delta.x * fraction, from.y + delta.y * fraction, from.z + delta.z * fraction)
}

pub(super) fn swept_collision_contact(
    from_a: Vec3,
    to_a: Vec3,
    from_b: Vec3,
    to_b: Vec3,
    radius_a: f64,
    radius_b: f64,
) -> Option<(Vec3, f64)> {
    let radii = radius_a + radius_b;
    if !finite_vector(from_a)
        || !finite_vector(to_a)
        || !finite_vector(from_b)
        || !finite_vector(to_b)
        || !radius_a.is_finite()
        || !radius_b.is_finite()
        || radius_a <= 0.0
        || radius_b <= 0.0
        || !radii.is_finite()
    {
        return None;
    }
    let start = vector_sub(from_b, from_a);
    let end = vector_sub(to_b, to_a);
    let travel = vector_sub(end, start);
    if !finite_vector(start) || !finite_vector(end) || !finite_vector(travel) {
        return None;
    }
    let distance_squared = collision_dot(start, start);
    let travel_squared = collision_dot(travel, travel);
    let approach = collision_dot(start, travel);
    let c = distance_squared - radii * radii;
    if !distance_squared.is_finite()
        || !travel_squared.is_finite()
        || !approach.is_finite()
        || !c.is_finite()
        || travel_squared <= 0.0
        || c < 0.0
        || approach >= 0.0
    {
        return None;
    }
    let fraction = if c == 0.0 {
        0.0
    } else {
        let b = 2.0 * approach;
        let discriminant = b * b - 4.0 * travel_squared * c;
        if !discriminant.is_finite() || discriminant < 0.0 {
            return None;
        }
        let denominator = -b + discriminant.sqrt();
        if denominator <= 0.0 {
            return None;
        }
        2.0 * c / denominator
    };
    if !fraction.is_finite() || !(0.0..=1.0).contains(&fraction) {
        return None;
    }
    let at_contact = Vec3::new(
        start.x + travel.x * fraction,
        start.y + travel.y * fraction,
        start.z + travel.z * fraction,
    );
    let distance = at_contact.x.hypot(at_contact.y).hypot(at_contact.z);
    if !distance.is_finite() || distance == 0.0 {
        return None;
    }
    Some((Vec3::new(at_contact.x / distance, at_contact.y / distance, at_contact.z / distance), fraction))
}

pub(super) fn bumped_ship_pair_velocity(a: &Ship, b: &Ship, normal: Vec3) -> (Vec3, Vec3) {
    let a_velocity = if finite_vector(a.velocity) { a.velocity } else { Vec3::ZERO };
    let b_velocity = if finite_vector(b.velocity) { b.velocity } else { Vec3::ZERO };
    let normal_speed = collision_dot(vector_sub(b_velocity, a_velocity), normal);
    if !normal_speed.is_finite() || normal_speed >= 0.0 {
        return (a_velocity, b_velocity);
    }
    let (a_share, b_share) = collision_mass_shares(a.spec.mass, b.spec.mass);
    let impulse = -normal_speed * (1.0 + BUMP_RESTITUTION);
    let next_a = Vec3::new(
        a_velocity.x - normal.x * impulse * a_share,
        a_velocity.y - normal.y * impulse * a_share,
        a_velocity.z - normal.z * impulse * a_share,
    );
    let next_b = Vec3::new(
        b_velocity.x + normal.x * impulse * b_share,
        b_velocity.y + normal.y * impulse * b_share,
        b_velocity.z + normal.z * impulse * b_share,
    );
    if finite_vector(next_a) && finite_vector(next_b) { (next_a, next_b) } else { (a_velocity, b_velocity) }
}

pub(super) fn bumped_ship_body_velocity(velocity: Vec3, normal: Vec3) -> Vec3 {
    let velocity = if finite_vector(velocity) { velocity } else { Vec3::ZERO };
    let into_surface = collision_dot(velocity, normal);
    if !into_surface.is_finite() || into_surface >= 0.0 {
        return velocity;
    }
    let impulse = (1.0 + BUMP_RESTITUTION) * into_surface;
    let bounced = Vec3::new(
        velocity.x - normal.x * impulse,
        velocity.y - normal.y * impulse,
        velocity.z - normal.z * impulse,
    );
    if finite_vector(bounced) { bounced } else { Vec3::ZERO }
}

pub(super) fn bump_ships_swept(
    a: &mut Ship,
    b: &mut Ship,
    a_start: Vec3,
    b_start: Vec3,
    seconds: f64,
) -> bool {
    let a_end = a.position;
    let b_end = b.position;
    let Some((normal, fraction)) =
        swept_collision_contact(a_start, a_end, b_start, b_end, a.spec.radius, b.spec.radius)
    else {
        return false;
    };
    let mut a_contact = collision_lerp(a_start, a_end, fraction);
    let mut b_contact = collision_lerp(b_start, b_end, fraction);
    let distance = speed_of(vector_sub(b_contact, a_contact));
    let penetration = (a.spec.radius + b.spec.radius - distance).max(0.0);
    if penetration > 0.0 {
        let (a_share, b_share) = collision_mass_shares(a.spec.mass, b.spec.mass);
        a_contact = Vec3::new(
            a_contact.x - normal.x * penetration * a_share,
            a_contact.y - normal.y * penetration * a_share,
            a_contact.z - normal.z * penetration * a_share,
        );
        b_contact = Vec3::new(
            b_contact.x + normal.x * penetration * b_share,
            b_contact.y + normal.y * penetration * b_share,
            b_contact.z + normal.z * penetration * b_share,
        );
    }
    let (a_velocity, b_velocity) = bumped_ship_pair_velocity(a, b, normal);
    let remaining = seconds * (1.0 - fraction);
    let a_position = Vec3::new(
        a_contact.x + a_velocity.x * remaining,
        a_contact.y + a_velocity.y * remaining,
        a_contact.z + a_velocity.z * remaining,
    );
    let b_position = Vec3::new(
        b_contact.x + b_velocity.x * remaining,
        b_contact.y + b_velocity.y * remaining,
        b_contact.z + b_velocity.z * remaining,
    );
    if !seconds.is_finite() || seconds <= 0.0 || !finite_vector(a_position) || !finite_vector(b_position) {
        return false;
    }
    a.position = a_position;
    b.position = b_position;
    a.velocity = a_velocity;
    b.velocity = b_velocity;
    true
}

pub(super) fn bump_ship_body_swept(
    ship: &mut Ship,
    body: &crate::world::Body,
    start: Vec3,
    seconds: f64,
) -> bool {
    let end = ship.position;
    let Some((normal, fraction)) =
        swept_collision_contact(body.position, body.position, start, end, body.radius, ship.spec.radius)
    else {
        return false;
    };
    let contact_distance = body.radius + ship.spec.radius;
    let contact = Vec3::new(
        body.position.x + normal.x * contact_distance,
        body.position.y + normal.y * contact_distance,
        body.position.z + normal.z * contact_distance,
    );
    let velocity = bumped_ship_body_velocity(ship.velocity, normal);
    let remaining = seconds * (1.0 - fraction);
    let position = Vec3::new(
        contact.x + velocity.x * remaining,
        contact.y + velocity.y * remaining,
        contact.z + velocity.z * remaining,
    );
    if !seconds.is_finite() || seconds <= 0.0 || !finite_vector(position) {
        return false;
    }
    ship.position = position;
    ship.velocity = velocity;
    true
}

// ponytail: one swept impact per ship per settlement; iterate events further if multi-contact ticks appear in play.
fn resolve_swept_collisions(
    ships: &mut [(SessionId, Spare, &mut Ship)],
    (bodies, body_index): (&[crate::world::Body], &StaticCollisionIndex),
    starts: &BTreeMap<SessionId, (i64, Vec3, bool)>,
    now: i64,
    active: &mut ActiveShips,
    bumped: &mut BTreeSet<SessionId>,
) {
    // In a stationary scene or a second settlement at the same time, no path can hit anything.
    if !ships.iter().any(|(session, _, ship)| {
        starts
            .get(session)
            .is_some_and(|&(at, start, warping)| at < now && !warping && start != ship.position)
    }) {
        return;
    }
    let path = |(session, _, ship): &(SessionId, Spare, &mut Ship)| {
        let start = starts.get(session).map_or(ship.position, |entry| entry.1);
        Bounds::path(start, ship.position, ship.spec.radius)
    };
    let paths = StaticCollisionIndex::new(ships.iter().map(path));
    let mut hits = Vec::new();
    let mut swept = BTreeSet::new();
    for left_index in 0..ships.len() {
        let left_path = path(&ships[left_index]);
        paths.candidates(left_path, left_index + 1, &mut hits);
        for &right_index in &hits {
            let left_session = ships[left_index].0;
            let right_session = ships[right_index].0;
            if (!active.contains(&left_session) && !active.contains(&right_session))
                || swept.contains(&left_session)
                || swept.contains(&right_session)
            {
                continue;
            }
            let (Some((left_at, left_start, left_warping)), Some((right_at, right_start, right_warping))) =
                (starts.get(&left_session).copied(), starts.get(&right_session).copied())
            else {
                continue;
            };
            if left_at >= now || right_at >= now || left_warping || right_warping {
                continue;
            }
            let common_at = left_at.max(right_at);
            if common_at >= now {
                continue;
            }
            let left_fraction = (common_at - left_at) as f64 / (now - left_at) as f64;
            let right_fraction = (common_at - right_at) as f64 / (now - right_at) as f64;
            let left_from = collision_lerp(left_start, ships[left_index].2.position, left_fraction);
            let right_from = collision_lerp(right_start, ships[right_index].2.position, right_fraction);
            let seconds = (now - common_at) as f64 / TICKS_PER_SECOND as f64;
            let (left, right) = ships.split_at_mut(right_index);
            if bump_ships_swept(left[left_index].2, right[0].2, left_from, right_from, seconds) {
                swept.insert(left_session);
                swept.insert(right_session);
                active.insert(left_session);
                active.insert(right_session);
                bumped.insert(left_session);
                bumped.insert(right_session);
            }
        }
    }
    for (session, spare, ship) in ships {
        if !active.contains(session) || swept.contains(session) {
            continue;
        }
        let Some((start_at, start, warping)) = starts.get(session).copied() else { continue };
        if start_at >= now || warping {
            continue;
        }
        let seconds = (now - start_at) as f64 / TICKS_PER_SECOND as f64;
        let path = Bounds::path(start, ship.position, ship.spec.radius);
        body_index.candidates(path, 0, &mut hits);
        for &i in &hits {
            let body = &bodies[i];
            if matches!(body.kind, BodyKind::Belt | BodyKind::AbyssalEnvironment) || spares(*spare, body, now)
            {
                continue;
            }
            if bump_ship_body_swept(ship, body, start, seconds) {
                swept.insert(*session);
                bumped.insert(*session);
                break;
            }
        }
    }
}

fn keeps_course_after_bump(course: Course) -> bool {
    matches!(course, Course::Follow { .. } | Course::Orbit { .. } | Course::GotoPoint { .. })
}

pub(super) fn settle_bumped_ship(ship: &mut Ship) {
    if !finite_vector(ship.velocity) {
        ship.velocity = Vec3::ZERO;
    }
    let speed = ship.velocity.x.hypot(ship.velocity.y).hypot(ship.velocity.z);
    if keeps_course_after_bump(ship.course) {
        return;
    }
    if !speed.is_finite() {
        ship.velocity = Vec3::ZERO;
    }
    let speed = ship.velocity.x.hypot(ship.velocity.y).hypot(ship.velocity.z);
    if speed == 0.0 {
        ship.speed_fraction = 0.0;
        ship.course = Course::Stop;
        return;
    }
    ship.direction = Vec3::new(ship.velocity.x / speed, ship.velocity.y / speed, ship.velocity.z / speed);
    ship.speed_fraction = if ship.spec.max_velocity.is_finite() && ship.spec.max_velocity > 0.0 {
        (speed / ship.spec.max_velocity).clamp(0.0, 1.0)
    } else {
        0.0
    };
    ship.course = Course::Goto;
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::scene::tests::{NOON, spec, system};
    use std::time::{Duration, Instant};

    fn make_scene(count: usize) -> Scene {
        make_scene_with_binding(count, true)
    }

    fn make_scene_with_binding(count: usize, bound: bool) -> Scene {
        let mut scene = Scene::new(system());
        for i in 0..count {
            let mut hull = spec();
            hull.ship_id += i as i64;
            hull.character_id += i as i64;
            scene
                .enter_in_space(i as u64 + 1, hull, [5_000.0 * i as f64, 0.0, 0.0], [1.0, 0.0, 0.0], NOON)
                .unwrap();
            if bound {
                scene.bind(i as u64 + 1, NOON);
            }
        }
        scene.backlog.clear();
        scene
    }

    #[test]
    fn collision_broadcast_preserves_recipients_wire_and_stamp() {
        for bound in [false, true] {
            for watched in [false, true] {
                let mut scene = make_scene_with_binding(4, false);
                scene.pilots.get_mut(&1).unwrap().bound = bound;
                for observer in [2, 4] {
                    let pilot = scene.pilots.get_mut(&observer).unwrap();
                    pilot.bound = true;
                    if watched {
                        pilot.sees.insert(1);
                    }
                }
                // Only the first ship overlaps the station; the others stay far away.
                let pilot = scene.pilots.get_mut(&1).unwrap();
                pilot.protected_until = 0;
                pilot.leaving_station = None;
                pilot.settled_at = NOON;
                pilot.ship.position = Vec3::new(1_000_500.0, 0.0, 0.0);
                pilot.ship.velocity = Vec3::ZERO;
                pilot.ship.course = Course::Stop;
                let prior_stamp = scene.next_stamp;
                let stamp = scene.next_stamp(NOON);
                scene.next_stamp = prior_stamp;

                scene.resolve_collisions(NOON, None, None);

                let ship = &scene.pilots[&1].ship;
                assert_ne!(ship.position.x, 1_000_500.0);
                let ship_id = id(ship.spec.ship_id);
                let actions = vec![
                    payload::action(
                        stamp,
                        "SetBallPosition",
                        with_id(&ship_id, vector(ship.position.x, ship.position.y, ship.position.z)),
                    ),
                    payload::action(
                        stamp,
                        "SetBallVelocity",
                        with_id(&ship_id, vector(ship.velocity.x, ship.velocity.y, ship.velocity.z)),
                    ),
                    payload::action(stamp, "SetSpeedFraction", [ship_id.clone(), real(0.0)]),
                    payload::action(stamp, "Stop", [ship_id]),
                ];
                let own = if bound { actions.clone() } else { Vec::new() };
                let expected = scene.tell_split(1, own, actions);
                assert_eq!(scene.backlog, expected);
                let recipients: Vec<_> = scene.backlog.iter().map(Out::session).collect();
                assert_eq!(
                    recipients,
                    match (bound, watched) {
                        (true, true) => vec![1, 2, 4],
                        (true, false) => vec![1],
                        (false, true) => vec![2, 4],
                        (false, false) => vec![],
                    }
                );
                assert_eq!(scene.next_stamp, if recipients.is_empty() { prior_stamp } else { stamp });
                for (actual, expected) in scene.backlog.iter().zip(expected.iter()) {
                    let (Out::Notify { args: a, .. }, Out::Notify { args: b, .. }) = (actual, expected)
                    else {
                        panic!("expected only collision notifications");
                    };
                    assert_eq!(a.clone().into_bytes(), b.clone().into_bytes());
                }
            }
        }
    }

    fn assert_same(a: &Scene, b: &Scene) {
        assert_eq!(a.backlog, b.backlog);
        for (session, pilot) in &a.pilots {
            assert_eq!(pilot.ship, b.pilots[session].ship);
            assert_eq!(pilot.sees, b.pilots[session].sees);
        }
    }

    #[test]
    fn tick_perf_full_collision_scope_matches_explicit_membership() {
        // Compare the exact same full solver against its previous membership semantics.
        for swept in [false, true] {
            let (mut candidate, mut baseline) = (make_scene(4), make_scene(4));
            let now = if swept { NOON + TICKS_PER_SECOND } else { NOON };
            let mut starts = BTreeMap::new();
            for scene in [&mut candidate, &mut baseline] {
                for (session, start, end, velocity) in [
                    (1, -200.0, if swept { 100.0 } else { 0.0 }, 300.0),
                    (2, 0.0, if swept { 0.0 } else { 1.0 }, 0.0),
                    (3, 200.0, if swept { 200.0 } else { -25.0 }, 0.0),
                    (4, 1_000_000.0 - 1_300.0, 1_000_000.0 - 500.0, 800.0),
                ] {
                    let pilot = scene.pilots.get_mut(&session).unwrap();
                    pilot.settled_at = now;
                    pilot.protected_until = 0;
                    pilot.ship.position = Vec3::new(end, 0.0, 0.0);
                    pilot.ship.velocity = Vec3::new(velocity, 0.0, 0.0);
                    starts.insert(session, (NOON, Vec3::new(start, 0.0, 0.0), false));
                }
            }
            let explicit = ActiveShips(Some(baseline.pilots.keys().copied().collect()));
            let starts = swept.then_some(&starts);
            baseline.resolve_collisions_with_active::<true>(now, explicit, starts);
            candidate.resolve_collisions(now, None, starts);
            assert!(!baseline.backlog.is_empty(), "the fixture must exercise real contacts");
            assert_same(&candidate, &baseline);
        }

        // A local settlement cannot activate an unrelated, overlapping pair, but
        // a collision with an active ship still propagates through the contact chain.
        let mut local = make_scene(5);
        for (session, x) in [(1, 0.0), (2, 80.0), (3, 175.0), (4, 5000.0), (5, 5001.0)] {
            local.pilots.get_mut(&session).unwrap().ship.position = Vec3::new(x, 0.0, 0.0);
        }
        local.resolve_collisions(NOON, Some(1), None);
        assert_ne!(local.pilots[&2].ship.position.x, 80.0);
        assert_ne!(local.pilots[&3].ship.position.x, 175.0);
        assert_eq!(local.pilots[&4].ship.position.x, 5000.0);
        assert_eq!(local.pilots[&5].ship.position.x, 5001.0);

        // The full-set allocation is removed on every ordinary pass. Time the
        // complete collision pass with the same stationary scene, alternating AB/BA.
        for count in [1, 16, 64] {
            let (mut candidate, mut baseline) = (make_scene(count), make_scene(count));
            let mut candidate_times = Vec::new();
            let mut baseline_times = Vec::new();
            for round in 0..6 {
                let mut measure = |scene: &mut Scene, compact: bool| {
                    let start = Instant::now();
                    for _ in 0..100 {
                        if compact {
                            scene.resolve_collisions(NOON, None, None);
                        } else {
                            let explicit = ActiveShips(Some(scene.pilots.keys().copied().collect()));
                            scene.resolve_collisions_with_active::<true>(NOON, explicit, None);
                        }
                    }
                    if compact {
                        candidate_times.push(start.elapsed());
                    } else {
                        baseline_times.push(start.elapsed());
                    }
                };
                if round % 2 == 0 {
                    measure(&mut baseline, false);
                    measure(&mut candidate, true);
                } else {
                    measure(&mut candidate, true);
                    measure(&mut baseline, false);
                }
                assert_same(&candidate, &baseline);
            }
            let sum = |values: Vec<Duration>| values.into_iter().sum::<Duration>();
            eprintln!(
                "Full collision scope {count} pilots: compact {:?}, explicit {:?}",
                sum(candidate_times),
                sum(baseline_times)
            );
        }
    }

    #[test]
    fn tick_perf_refitted_bounds_match_recomputed_collision_queries() {
        // Contacts must refit both the ordinary pair queries and the body queries.
        // Compare the exact old and new paths for full, local and swept settlement.
        for (only, swept) in [(None, false), (Some(1), false), (None, true)] {
            let (mut candidate, mut baseline) = (make_scene(4), make_scene(4));
            let now = if swept { NOON + TICKS_PER_SECOND } else { NOON };
            let mut starts = BTreeMap::new();
            for scene in [&mut candidate, &mut baseline] {
                for (session, start, end, velocity) in [
                    (1, -200.0, if swept { 100.0 } else { 0.0 }, 300.0),
                    (2, 0.0, if swept { 0.0 } else { 1.0 }, 0.0),
                    (3, 200.0, if swept { 200.0 } else { -25.0 }, 0.0),
                    (4, 1_000_000.0 - 1_300.0, 1_000_000.0 - 500.0, 800.0),
                ] {
                    let pilot = scene.pilots.get_mut(&session).unwrap();
                    pilot.settled_at = now;
                    pilot.protected_until = 0;
                    pilot.ship.position = Vec3::new(end, 0.0, 0.0);
                    pilot.ship.velocity = Vec3::new(velocity, 0.0, 0.0);
                    starts.insert(session, (NOON, Vec3::new(start, 0.0, 0.0), false));
                }
            }
            let starts = swept.then_some(&starts);
            baseline.resolve_collisions_with_active::<false>(now, ActiveShips::new(only), starts);
            candidate.resolve_collisions(now, only, starts);
            assert!(!baseline.backlog.is_empty());
            assert_same(&candidate, &baseline);
        }

        for count in [1, 16, 64, 128, 512] {
            // A stationary unbound fleet still exercises every broad-phase query;
            // avoid quadratic bind payload setup in the measurement fixture.
            let (mut candidate, mut baseline) =
                (make_scene_with_binding(count, false), make_scene_with_binding(count, false));
            let (mut candidate_time, mut baseline_time) = (Duration::ZERO, Duration::ZERO);
            for round in 0..6 {
                let mut measure = |scene: &mut Scene, compact: bool| {
                    let start = Instant::now();
                    for _ in 0..100 {
                        if compact {
                            scene.resolve_collisions(NOON, None, None);
                        } else {
                            scene.resolve_collisions_with_active::<false>(NOON, ActiveShips::new(None), None);
                        }
                    }
                    if compact {
                        candidate_time += start.elapsed();
                    } else {
                        baseline_time += start.elapsed();
                    }
                };
                if round % 2 == 0 {
                    measure(&mut baseline, false);
                    measure(&mut candidate, true);
                } else {
                    measure(&mut candidate, true);
                    measure(&mut baseline, false);
                }
                assert_same(&candidate, &baseline);
            }
            eprintln!(
                "Refitted bounds {count} pilots: cached {candidate_time:?}, recomputed {baseline_time:?}"
            );
        }
    }
}
