use eve_destiny::ball::{Kind, LegacyMode, mode};
use eve_destiny::{BallEntity, IdRef, Vec3, encode_entity_ball, encode_entity_ball_into};

#[test]
fn appended_balls_match_individual_encoding_in_order() {
    let mut balls = Vec::new();
    for (index, mode) in [
        LegacyMode::Stop,
        LegacyMode::Goto,
        LegacyMode::Follow,
        LegacyMode::Orbit,
        LegacyMode::Formation,
        LegacyMode::Warp,
        LegacyMode::Mushroom,
        LegacyMode::Troll,
        LegacyMode::Field,
    ]
    .into_iter()
    .enumerate()
    {
        balls.push(BallEntity {
            item_id: IdRef::Valid(200 + index as i64),
            kind: Kind::Ship,
            legacy_mode: mode,
            position: Vec3::new(30.0, -5.0, 100.0),
            ..Default::default()
        });
    }
    let modeled_ball = BallEntity {
        item_id: IdRef::Valid(499),
        kind: Kind::Missile,
        legacy_mode: LegacyMode::Missile,
        follow_target: IdRef::Valid(200),
        is_massive: Some(true),
        ..Default::default()
    };
    assert_eq!(modeled_ball.free_ball_mode(), mode::MISSILE);
    balls.push(modeled_ball);
    balls.push(BallEntity {
        item_id: IdRef::Valid(500),
        kind: Kind::Station,
        collision_tail: Some(vec![0xff, 0xc0, 0x11, 0x22]),
        ..Default::default()
    });
    balls.push(BallEntity { item_id: IdRef::Valid(501), kind: Kind::Station, ..Default::default() });
    let prefix = vec![1, 4, 3, 2, 1];
    let mut expected = prefix.clone();
    let mut actual = prefix;
    for ball in &balls {
        let body = encode_entity_ball(ball).unwrap();
        let mut exact = Vec::with_capacity(body.len() + 5);
        exact.extend_from_slice(&[1, 4, 3, 2, 1]);
        let capacity = exact.capacity();
        encode_entity_ball_into(ball, &mut exact).unwrap();
        assert_eq!(&exact[5..], body);
        assert_eq!(exact.capacity(), capacity);
        expected.extend_from_slice(&body);
        encode_entity_ball_into(ball, &mut actual).unwrap();
    }
    assert_eq!(actual, expected);
}

#[test]
fn append_rolls_back_on_early_and_late_encoding_errors() {
    let cases = [
        BallEntity { item_id: IdRef::Absent, kind: Kind::Station, ..Default::default() },
        BallEntity {
            item_id: IdRef::Valid(200),
            kind: Kind::Ship,
            corporation_id: IdRef::Valid(i64::MAX),
            ..Default::default()
        },
    ];
    let mut out = vec![1, 4, 3, 2, 1];
    for ball in &cases {
        let expected = encode_entity_ball(ball).unwrap_err();
        assert_eq!(encode_entity_ball_into(ball, &mut out).unwrap_err(), expected);
        assert_eq!(out, [1, 4, 3, 2, 1]);
    }
}
