//! `SceneWorld` as the ballpark: the balls of the scene (its ships and the bodies of the system), where they are and how they move, and the
//! orders that move them. A bubble is a box of the public grid (`crate::visibility`): the reference groups balls in bubbles too, but its bubbles are
//! not part of the client, and the box is what the scene already uses to tell who sees whom.
use eve_behaviors::consts::{
    DESTINY_MODE_FOLLOW, DESTINY_MODE_GOTO, DESTINY_MODE_ORBIT, DESTINY_MODE_STOP, DESTINY_MODE_WARP,
    SHIP_NOT_WARPING,
};
use eve_behaviors::env::{Ball, Ballpark, NpcWarpKind, ProximitySensor, SlimItem, WorldError, WorldResult};
use eve_behaviors::value::Value as TaskValue;
use eve_destiny::Vec3;

use super::world::{SceneWorld, distance};
use std::collections::{BTreeMap, BTreeSet, HashMap};

use super::{NotifyTarget, RangeNotification, Sensor};
use crate::geo::{SpatialEntity, SpatialFilter, SpatialQuery};
use crate::link::SlimValue;
use crate::npc::is_npc_session;
use crate::scene::{Command, Out, SessionId};
use crate::ship::{Course, Ship};
use crate::visibility::grid_of;
use crate::world::BodyKind;

/// The id of the bubble a place is in: the box of the grid, packed (never 0 or negative: -1 is the ballpark's "no bubble").
pub(crate) fn bubble_of(position: [f64; 3]) -> i64 {
    let (x, y, z) = grid_of(Vec3::new(position[0], position[1], position[2]));
    const OFFSET: i64 = 1 << 20;
    let pack = |axis: i64| (axis + OFFSET).clamp(0, (1 << 21) - 1);
    (pack(x) << 42) | (pack(y) << 21) | pack(z) | (1 << 62)
}

pub(super) fn ship_mode(ship: &Ship) -> (i64, i64) {
    match ship.course {
        Course::Goto | Course::GotoPoint { .. } => (DESTINY_MODE_GOTO, 0),
        Course::Stop => (DESTINY_MODE_STOP, 0),
        Course::Follow { target, .. } => (DESTINY_MODE_FOLLOW, target),
        Course::Orbit { target, .. } => (DESTINY_MODE_ORBIT, target),
        Course::Warp { .. } => (DESTINY_MODE_WARP, 0),
    }
}

pub(super) fn local_ship_bubble(ship: &Ship) -> Option<i64> {
    (!matches!(ship.course, Course::Warp { active: true, .. })).then(|| bubble_of(as_array(ship.position)))
}

fn as_array(v: Vec3) -> [f64; 3] {
    [v.x, v.y, v.z]
}

/// Sensor events and tree queries share these positions and range results until a scene order can move a ship.
pub(super) struct ProximityView {
    ships: Vec<SpatialEntity<SessionId>>,
    ships_by_id: HashMap<i64, (SessionId, [f64; 3])>,
    origins: HashMap<i64, [f64; 3]>,
    by_bubble: BTreeMap<i64, Vec<i64>>,
    seen: HashMap<(i64, u64), BTreeSet<i64>>,
    #[cfg(test)]
    work: (usize, usize),
}

impl ProximityView {
    fn new(world: &SceneWorld<'_>) -> Self {
        let mut ships_by_id = HashMap::new();
        let mut ships: Vec<_> = world
            .scene
            .pilots
            .iter()
            .filter_map(|(&session, pilot)| {
                let ship = world.scene.spatial_ship(session, pilot);
                if let std::collections::hash_map::Entry::Vacant(entry) = ships_by_id.entry(ship.id) {
                    entry.insert((session, ship.position));
                    ship.position[0].is_finite().then_some(ship)
                } else {
                    None
                }
            })
            .collect();
        ships.sort_unstable_by(|a, b| a.position[0].total_cmp(&b.position[0]));

        let mut origins = HashMap::new();
        let mut by_bubble = BTreeMap::<_, Vec<_>>::new();
        for &id in world.state.sensors.keys() {
            let position = ships_by_id
                .get(&id)
                .map(|&(_, position)| position)
                .or_else(|| world.scene.system().body(id).map(|body| as_array(body.position)));
            if let Some(position) = position {
                origins.insert(id, position);
                by_bubble.entry(bubble_of(position)).or_default().push(id);
            }
        }
        Self {
            ships,
            ships_by_id,
            origins,
            by_bubble,
            seen: HashMap::new(),
            #[cfg(test)]
            work: (0, 0),
        }
    }

    pub(super) fn session_of(&self, ship_id: i64) -> Option<SessionId> {
        self.ships_by_id.get(&ship_id).map(|&(session, _)| session)
    }

    fn seen(&mut self, item_id: i64, range: f64) -> &BTreeSet<i64> {
        self.seen.entry((item_id, range.to_bits())).or_insert_with(|| {
            let Some(&from) = self.origins.get(&item_id) else { return BTreeSet::new() };
            if !range.is_finite() || range < 0.0 || from.iter().any(|v| !v.is_finite()) {
                return BTreeSet::new();
            }
            // Narrow by one axis only. SpatialQuery still applies the original exact spherical range check.
            let start = self.ships.partition_point(|ship| ship.position[0] - from[0] < -range);
            let end = self.ships.partition_point(|ship| ship.position[0] - from[0] <= range);
            let candidates = &self.ships[start..end];
            #[cfg(test)]
            {
                self.work.0 += 1;
                self.work.1 += candidates.len();
            }
            SpatialQuery::radius(
                from,
                range,
                SpatialFilter { exclude_id: Some(item_id), ..Default::default() },
            )
            .execute(candidates.iter().copied())
            .into_iter()
            .map(|hit| hit.id)
            .collect()
        })
    }
}

/// A task's value as a dynamic slim-item field value: none, int, float, bool, text, and a list or tuple of those. A set or a dict has no slim form
/// and is not sent.
fn slim_value_of(value: &TaskValue) -> Option<SlimValue> {
    Some(match value {
        TaskValue::None => SlimValue::None,
        TaskValue::Int(number) => SlimValue::Int(*number),
        TaskValue::Float(number) => SlimValue::Real(*number),
        TaskValue::Bool(flag) => SlimValue::Bool(*flag),
        TaskValue::Str(text) => SlimValue::Text(text.clone()),
        TaskValue::Tuple(items) | TaskValue::List(items) => {
            SlimValue::Tuple(items.iter().map(slim_value_of).collect::<Option<Vec<_>>>()?)
        }
        TaskValue::Set(_) | TaskValue::Dict(_) => return None,
    })
}

impl SceneWorld<'_> {
    /// Where a ball of the scene is.
    pub(crate) fn ball_position(&self, ball_id: i64) -> Option<[f64; 3]> {
        if let Some(session) = self.session_of(ball_id) {
            return self.scene.pilots.get(&session).map(|pilot| as_array(pilot.ship.position));
        }
        self.scene.system().body(ball_id).map(|body| as_array(body.position))
    }

    fn ball_radius(&self, ball_id: i64) -> Option<f64> {
        if let Some(session) = self.session_of(ball_id) {
            return self.scene.pilots.get(&session).map(|pilot| pilot.ship.spec.radius);
        }
        self.scene.system().body(ball_id).map(|body| body.radius)
    }

    /// The distance between the surfaces of two balls.
    pub(crate) fn surface_distance(&self, a: i64, b: i64) -> Option<f64> {
        let (pa, pb) = (self.ball_position(a)?, self.ball_position(b)?);
        Some(distance(pa, pb) - self.ball_radius(a)? - self.ball_radius(b)?)
    }

    pub(super) fn invalidate_proximity(&mut self) {
        *self.proximity.get_mut() = None;
    }

    #[cfg(test)]
    pub(super) fn proximity_work(&self) -> (usize, usize) {
        self.proximity.borrow().as_ref().map_or((0, 0), |view| view.work)
    }

    pub(crate) fn ships_in_sensor_range(&self, item_id: i64) -> BTreeSet<i64> {
        let Some(sensor) = self.state.sensors.get(&item_id) else { return BTreeSet::new() };
        let mut seen = self
            .proximity
            .borrow_mut()
            .get_or_insert_with(|| ProximityView::new(self))
            .seen(item_id, sensor.detection_range)
            .clone();
        if sensor.militia != 0 {
            seen.retain(|&ship| self.is_against(sensor.militia, ship));
        }
        if sensor.prefer_capitals
            && let Some(sizes) = &self.scene.field_capital_size_by_type
        {
            let capital = |ship: &i64| {
                self.session_of(*ship).and_then(|id| self.scene.pilots.get(&id)).is_some_and(|pilot| {
                    pilot.ship.npc.is_none() && sizes.get(&pilot.ship.spec.type_id) == Some(&true)
                })
            };
            if seen.iter().any(capital) {
                seen.retain(capital);
            }
        }
        seen
    }

    /// Whether a ship is one a militia's guard fights: another side's, or a player's of no side.
    fn is_against(&self, militia: i32, ship_id: i64) -> bool {
        self.session_of(ship_id).and_then(|session| self.scene.pilots.get(&session)).is_some_and(|pilot| {
            let side = pilot.ship.spec.war_faction_id;
            side != militia && (side != 0 || pilot.ship.npc.is_none())
        })
    }

    fn sensor_of(&self, item_id: i64) -> Option<ProximitySensor> {
        self.state.sensors.get(&item_id)?;
        let ball_ids_in_range = self.ships_in_sensor_range(item_id).into_iter().collect();
        let mut snapshot = self.proximity.borrow_mut();
        let view = snapshot.get_or_insert_with(|| ProximityView::new(self));
        let position = *view.origins.get(&item_id)?;
        Some(ProximitySensor { item_id, bubble_id: bubble_of(position), ball_ids_in_range })
    }

    /// The ids of every ball of the scene: the ships, then the bodies.
    fn all_ball_ids(&self) -> Vec<i64> {
        let mut ids: Vec<i64> = self.scene.in_entry_order_ships().into_iter().collect();
        ids.extend(self.scene.system().bodies.iter().map(|body| body.id));
        ids
    }

    fn ship_ball(&self, ball_id: i64) -> Option<Ball> {
        let session = self.session_of(ball_id)?;
        let ship = &self.scene.pilots.get(&session)?.ship;
        let (mode, follow_id) = ship_mode(ship);
        let position = as_array(ship.position);
        let heading = as_array(ship.direction);
        Some(Ball {
            id: ball_id,
            position,
            velocity: as_array(ship.velocity),
            goto: [
                position[0] + heading[0] * 1.0e16,
                position[1] + heading[1] * 1.0e16,
                position[2] + heading[2] * 1.0e16,
            ],
            mode,
            new_bubble_id: local_ship_bubble(ship).unwrap_or(-1),
            follow_id,
            radius: ship.spec.radius,
            is_cloaked: false,
            is_free: true,
            mini_balls: Vec::new(),
        })
    }
}

impl SceneWorld<'_> {
    /// `UpdateSlimItemField`: the field is set on the scene's deployable, and those who see it are told its slim item again.
    /// shortcut: a ship or a body keeps no dynamic slim fields yet (the call is a no-op for it); the scene's ship and body entries have no store to read
    /// them from. Upgrade when a behaviour sets one on a ship (fwAttackMethod on NPC ships, DEVIATIONS "Slim item fields").
    fn set_slim_field(&mut self, item_id: i64, name: &str, value: &TaskValue) {
        let Some(value) = slim_value_of(value) else { return };
        let told = self.scene.set_slim_field(item_id, name.to_owned(), value, self.now);
        self.out.extend(told.into_iter().filter(|out| !is_npc_session(out.session())));
    }
}

impl Ballpark for SceneWorld<'_> {
    fn turbo_shield_is_state(&self, item_id: i64, state: i64) -> Option<bool> {
        let shield = self.scene.pilots.get(&self.session_of(item_id)?)?.ship.turbo_shield?;
        Some(shield.mode() == state && shield != crate::ship::TurboShield::Discharging)
    }

    fn update_slim_item_field(&mut self, item_id: i64, name: &str, value: TaskValue) {
        self.set_slim_field(item_id, name, &value);
    }

    fn update_slim_item_field_multi(&mut self, item_id: i64, fields: &[(&str, TaskValue)]) {
        for (name, value) in fields {
            self.set_slim_field(item_id, name, value);
        }
    }

    fn has_ball(&self, ball_id: i64) -> bool {
        self.session_of(ball_id).is_some() || self.scene.system().body(ball_id).is_some()
    }

    fn ball(&self, ball_id: i64) -> Option<Ball> {
        if let Some(ball) = self.ship_ball(ball_id) {
            return Some(ball);
        }
        let body = self.scene.system().body(ball_id)?;
        let position = as_array(body.position);
        Some(Ball {
            id: ball_id,
            position,
            velocity: [0.0; 3],
            goto: position,
            mode: DESTINY_MODE_STOP,
            new_bubble_id: bubble_of(position),
            follow_id: 0,
            radius: body.radius,
            is_cloaked: false,
            is_free: false,
            mini_balls: Vec::new(),
        })
    }

    fn slim_item(&self, item_id: i64) -> Option<SlimItem> {
        if let Some(session) = self.session_of(item_id) {
            let spec = &self.scene.pilots.get(&session)?.ship.spec;
            return Some(SlimItem {
                item_id,
                type_id: i64::from(spec.type_id),
                group_id: i64::from(spec.group_id),
                category_id: i64::from(spec.category_id),
                owner_id: Some(spec.owner_id),
                char_id: (spec.character_id > 0).then_some(spec.character_id),
            });
        }
        let body = self.scene.system().body(item_id)?;
        Some(SlimItem {
            item_id,
            type_id: i64::from(body.type_id),
            group_id: i64::from(body.group_id),
            category_id: i64::from(body.category_id),
            owner_id: Some(body.owner_id),
            char_id: None,
        })
    }

    fn ball_ids_in_bubble(&self, bubble_id: i64) -> Option<Vec<i64>> {
        let ids: Vec<i64> = self
            .all_ball_ids()
            .into_iter()
            .filter(|id| self.ball_position(*id).is_some_and(|p| bubble_of(p) == bubble_id))
            .collect();
        (!ids.is_empty()).then_some(ids)
    }

    fn ship_ids_in_bubble(&self, bubble_id: i64) -> Vec<i64> {
        self.scene
            .in_entry_order_ships()
            .into_iter()
            .filter(|id| self.ball_position(*id).is_some_and(|p| bubble_of(p) == bubble_id))
            .collect()
    }

    fn global_ball_ids(&self) -> Vec<i64> {
        self.scene.system().bodies.iter().map(|body| body.id).collect()
    }

    fn surface_dist(&self, a: i64, b: i64) -> WorldResult<f64> {
        self.surface_distance(a, b).ok_or_else(|| WorldError::Runtime("no such ball".to_string()))
    }

    fn distance_between(&self, a: i64, b: i64) -> WorldResult<f64> {
        let (pa, pb) = (self.ball_position(a), self.ball_position(b));
        match (pa, pb) {
            (Some(pa), Some(pb)) => Ok(distance(pa, pb)),
            _ => Err(WorldError::Runtime("no such ball".to_string())),
        }
    }

    fn is_warping(&self, ball_id: i64) -> WorldResult<i64> {
        match self.ship_ball(ball_id) {
            Some(ball) if ball.mode == DESTINY_MODE_WARP => Ok(1),
            _ => Ok(SHIP_NOT_WARPING),
        }
    }

    fn bubble_at_coordinates(&self, position: [f64; 3]) -> i64 {
        bubble_of(position)
    }

    fn solar_system_id(&self) -> Option<i64> {
        Some(i64::from(self.scene.system().id))
    }

    fn ball_ids_and_dist_in_range(&self, ball_id: i64, range: f64) -> Vec<(f64, i64)> {
        let Some(from) = self.ball_position(ball_id) else { return Vec::new() };
        let candidates = self.all_ball_ids().into_iter().enumerate().filter_map(|(order, id)| {
            let order = order as u64;
            let position = self.ball_position(id)?;
            if let Some(session) = self.session_of(id)
                && let Some(pilot) = self.scene.pilots.get(&session)
            {
                let mut entity = self.scene.spatial_ship(session, pilot);
                entity.position = position;
                entity.item = order;
                return Some(entity);
            }
            let (kind, radius) = match self.scene.system().body(id) {
                Some(body) => (crate::geo::SpatialKind::SystemBody, body.radius),
                None => (crate::geo::SpatialKind::Ship, self.ball_radius(id).unwrap_or(0.0)),
            };
            Some(crate::geo::SpatialEntity {
                id,
                kind,
                character_id: None,
                owner_id: None,
                corporation_id: None,
                alliance_id: None,
                type_id: None,
                group_id: None,
                category_id: None,
                position,
                radius,
                warping: false,
                item: order,
            })
        });
        let mut hits = crate::geo::SpatialQuery::radius(
            from,
            range,
            crate::geo::SpatialFilter { exclude_id: Some(ball_id), ..crate::geo::SpatialFilter::default() },
        )
        .execute(candidates);
        hits.sort_by_key(|hit| hit.item);
        hits.into_iter().map(|hit| (hit.distance.powi(2), hit.id)).collect()
    }

    fn ships_in_same_bubble(&self, item_id: i64) -> Vec<i64> {
        match self.ball_position(item_id) {
            Some(position) => self.ship_ids_in_bubble(bubble_of(position)),
            None => Vec::new(),
        }
    }

    fn in_same_bubble(&self, item_id: i64, other_id: i64) -> bool {
        let bubble = |item| {
            if let Some(ship) = self.session_of(item).and_then(|id| self.scene.pilots.get(&id)) {
                local_ship_bubble(&ship.ship)
            } else {
                self.ball_position(item).map(bubble_of)
            }
        };
        bubble(item_id).is_some_and(|left| bubble(other_id) == Some(left))
    }

    fn items_in_bubble_of(&self, ball_id: i64) -> Vec<i64> {
        match self.ball_position(ball_id) {
            Some(position) => self.ball_ids_in_bubble(bubble_of(position)).unwrap_or_default(),
            None => Vec::new(),
        }
    }

    fn sun_id(&self) -> Option<i64> {
        self.scene.system().bodies.iter().find(|body| body.kind == BodyKind::Star).map(|body| body.id)
    }

    fn check_ball(&self, ball_id: i64) -> WorldResult<()> {
        if self.has_ball(ball_id) { Ok(()) } else { Err(WorldError::Key(ball_id.to_string())) }
    }

    fn approach_object(&mut self, ball_id: i64, target_id: i64, approach_range: f64, _cruise: bool) {
        self.command(ball_id, Command::FollowBall { target_id, range: approach_range });
    }

    fn approach_object_notify(
        &mut self,
        ball_id: i64,
        target_id: i64,
        notification_range: f64,
        approach_range: f64,
        observer: eve_behaviors::blackboards::Observer,
    ) {
        self.command(ball_id, Command::FollowBall { target_id, range: approach_range });
        self.notify_when_in_range(RangeNotification {
            ball: ball_id,
            target: NotifyTarget::Ball(target_id),
            range: notification_range,
            observer,
        });
    }

    fn goto_point(&mut self, ball_id: i64, position: [f64; 3]) -> WorldResult<()> {
        let Some(from) = self.ball_position(ball_id) else {
            return Err(WorldError::Key(ball_id.to_string()));
        };
        let heading = Vec3::new(position[0] - from[0], position[1] - from[1], position[2] - from[2]);
        self.command(ball_id, Command::GotoDirection(heading));
        Ok(())
    }

    fn goto_point_notify(
        &mut self,
        ball_id: i64,
        position: [f64; 3],
        notification_range: f64,
        observer: eve_behaviors::blackboards::Observer,
    ) {
        if self.goto_point(ball_id, position).is_ok() {
            self.notify_when_in_range(RangeNotification {
                ball: ball_id,
                target: NotifyTarget::Place(position),
                range: notification_range,
                observer,
            });
        }
    }

    fn orbit_object(
        &mut self,
        ball_id: i64,
        target_id: i64,
        approach_range: f64,
        notify: Option<(f64, eve_behaviors::blackboards::Observer)>,
    ) -> WorldResult<()> {
        if !self.has_ball(target_id) {
            return Err(WorldError::User("TargetNotFound".to_string()));
        }
        let course = self
            .session_of(ball_id)
            .zip(self.session_of(target_id))
            .and_then(|(source, target)| {
                let ship = &self.scene.pilots.get(&source)?.ship;
                let target = &self.scene.pilots.get(&target)?.ship;
                let weapons = &ship.npc.as_ref()?.combat.weapons;
                if !weapons.iter().any(|weapon| weapon.turret.missile.is_some()) {
                    return None;
                }
                let offset = Vec3::new(
                    target.position.x - ship.position.x,
                    target.position.y - ship.position.y,
                    target.position.z - ship.position.z,
                );
                let toward = crate::motion::unit(offset)?;
                let away_speed = toward.x * target.velocity.x
                    + toward.y * target.velocity.y
                    + toward.z * target.velocity.z;
                let separation = toward.x * offset.x + toward.y * offset.y + toward.z * offset.z;
                let radius = approach_range + ship.spec.radius + target.spec.radius;
                let radial_fraction = (1.0 - (radius / separation).powi(2)).max(0.0).sqrt();
                // A missile ship must close on a fleeing target if the orbit's inward thrust cannot do so.
                (away_speed > ship.spec.max_velocity * radial_fraction)
                    .then_some(Command::FollowBall { target_id, range: approach_range })
            })
            .unwrap_or(Command::Orbit { target_id, distance: approach_range });
        self.command(ball_id, course);
        if let Some((range, observer)) = notify {
            self.notify_when_in_range(RangeNotification {
                ball: ball_id,
                target: NotifyTarget::Ball(target_id),
                range,
                observer,
            });
        }
        Ok(())
    }

    fn proximity_sensor(&self, item_id: i64) -> Option<ProximitySensor> {
        self.sensor_of(item_id)
    }

    fn proximity_sensors(&self, tags: &[String]) -> Vec<ProximitySensor> {
        self.state
            .sensors
            .iter()
            .filter(|(_, sensor)| tags.iter().all(|tag| sensor.tags.contains(tag)))
            .filter_map(|(item, _)| self.sensor_of(*item))
            .collect()
    }

    fn proximity_sensors_in_bubbles(&self, tags: &[String], bubbles: &BTreeSet<i64>) -> Vec<ProximitySensor> {
        let mut ids: Vec<_> = {
            let mut snapshot = self.proximity.borrow_mut();
            let view = snapshot.get_or_insert_with(|| ProximityView::new(self));
            bubbles.iter().filter_map(|bubble| view.by_bubble.get(bubble)).flatten().copied().collect()
        };
        ids.sort_unstable();
        ids.into_iter()
            .filter(|id| tags.iter().all(|tag| self.state.sensors[id].tags.contains(tag)))
            .filter_map(|id| self.sensor_of(id))
            .collect()
    }

    fn add_proximity_sensor(
        &mut self,
        item_id: i64,
        type_id: i64,
        detection_range: f64,
    ) -> Option<ProximitySensor> {
        self.state.sensors.insert(
            item_id,
            Sensor {
                type_id,
                detection_range,
                tags: Vec::new(),
                in_range: BTreeSet::new(),
                militia: 0,
                prefer_capitals: false,
            },
        );
        self.invalidate_proximity();
        self.sensor_of(item_id)
    }

    fn add_proximity_sensor_tag(&mut self, item_id: i64, tag: &str) {
        if let Some(sensor) = self.state.sensors.get_mut(&item_id)
            && !sensor.tags.iter().any(|t| t == tag)
        {
            sensor.tags.push(tag.to_string());
        }
    }

    fn register_proximity_sensor(&mut self, item_id: i64) -> Option<i64> {
        self.state.sensors.contains_key(&item_id).then_some(item_id)
    }

    /// The sensor starts seeing afresh: what it saw is seen again.
    fn replace_proximity_sensor(&mut self, item_id: i64) {
        if let Some(sensor) = self.state.sensors.get_mut(&item_id) {
            sensor.in_range.clear();
        }
    }

    fn warp_destination_point(&self, _ship_id: i64, target_id: i64) -> [f64; 3] {
        self.scene
            .system()
            .body(target_id)
            .and_then(crate::warp::warp_in_point)
            .map(as_array)
            .or_else(|| self.ball_position(target_id))
            .unwrap_or([f64::NAN; 3])
    }

    fn npc_warp_to(
        &mut self,
        ball_id: i64,
        destination: [f64; 3],
        jitter_radius: f64,
        range: f64,
        speed: f64,
    ) -> Option<WorldResult<()>> {
        let session = self.session_of(ball_id).filter(|session| is_npc_session(*session))?;
        if !jitter_radius.is_finite()
            || jitter_radius < 0.0
            || !speed.is_finite()
            || speed <= 0.0
            || !range.is_finite()
            || range < 0.0
        {
            return Some(Err(WorldError::NpcWarp(NpcWarpKind::Other("BAD_WARP_POINT".into()))));
        }
        let point = Vec3::new(destination[0], destination[1], destination[2]);
        let point = if jitter_radius > 0.0 {
            crate::warp::jitter_with_radius(point, jitter_radius, &mut self.state.rng)
        } else {
            point
        };
        let told = self.scene.warp_npc(session, point, range, speed, self.now);
        let result = told.iter().find_map(|message| match message {
            Out::Accepted { .. } => Some(Ok(())),
            Out::Refused { reason, .. } | Out::TargetRefused { reason, .. } => {
                let kind = match *reason {
                    "WARP_SCRAMBLED" => NpcWarpKind::Scrambled,
                    "WARP_DISRUPTED_BY_BUBBLE" if matches!(message, Out::TargetRefused { .. }) => {
                        NpcWarpKind::Bubbled
                    }
                    "WARP_DISRUPTED_BY_BUBBLE" => NpcWarpKind::PathBubbled,
                    reason => NpcWarpKind::Other(reason.into()),
                };
                Some(Err(WorldError::NpcWarp(kind)))
            }
            _ => None,
        });
        self.invalidate_proximity();
        self.out.extend(told.into_iter().filter(|message| !is_npc_session(message.session())));
        result
    }

    fn npc_end_warp(&mut self, ball_id: i64) -> WorldResult<()> {
        if self.session_of(ball_id).is_none() {
            return Err(WorldError::Key(ball_id.to_string()));
        }
        self.command(ball_id, Command::Stop);
        Ok(())
    }

    fn stop_movement(&mut self, ball_id: i64) {
        self.command(ball_id, Command::Stop);
    }

    fn stop_ex(&mut self, item_id: i64) {
        self.command(item_id, Command::Stop);
    }

    fn set_speed_fraction(&mut self, ball_id: i64, fraction: f64) -> WorldResult<()> {
        self.command(ball_id, Command::SetSpeedFraction(fraction));
        Ok(())
    }

    fn goto_direction(&mut self, ball_id: i64, direction: [f64; 3]) -> WorldResult<()> {
        self.command(ball_id, Command::GotoDirection(Vec3::new(direction[0], direction[1], direction[2])));
        Ok(())
    }
}
