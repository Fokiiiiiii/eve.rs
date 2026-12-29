use super::Message;
use super::kind;

fn policy() -> Message {
    Message::SentryPolicy {
        tower_id: 1_060_000_001,
        solar_system_id: 30_000_001,
        online: true,
        standing: Some(-2.5),
        security_status: None,
        war: true,
        high_security: false,
        owner_corporation_id: 98_000_001,
        owner_alliance_id: 99_000_001,
    }
}

fn battery() -> Message {
    Message::SentryBattery {
        battery_id: 1_050_000_001,
        solar_system_id: 30_000_001,
        tower_id: 1_060_000_001,
        shot: Some((3000.0, [12.0, 30.0, 75.0, 3.0])),
    }
}

fn pilot() -> Message {
    Message::SentryPilot {
        tower_id: 1_060_000_001,
        solar_system_id: 30_000_001,
        ship_id: 1_790_646_377_000_016,
        corporation_id: 98_000_002,
        alliance_id: 0,
        security_status: Some(-4.9),
        standing: 0.0,
        at_war: false,
        retaliate_until: 0,
    }
}

#[test]
fn sentry_frames_roundtrip_under_their_kinds_at_the_current_protocol() {
    let messages = [policy(), battery(), pilot()];
    let kinds: Vec<u8> = messages.iter().map(|message| message.encode()[4]).collect();
    assert_eq!(kinds, vec![kind::SENTRY_POLICY, kind::SENTRY_BATTERY, kind::SENTRY_PILOT]);
    for message in messages {
        let frame = message.encode();
        assert_eq!(Message::decode(&frame[4..]).expect("the frame decodes"), message);
    }
}

#[test]
fn legacy_sentry_damage_remains_decodable() {
    let mut frame = battery().encode();
    frame.truncate(frame.len() - 32);
    let Message::SentryBattery { shot, .. } = Message::decode(&frame[4..]).unwrap() else {
        panic!("not a sentry battery");
    };
    assert_eq!(shot, Some((3000.0, [30.0; 4])));
}

#[test]
fn sentry_frames_refuse_a_flag_that_is_not_a_boolean_and_a_non_finite_number() {
    // Payload offsets (after the kind byte): the policy's online flag is at 17, its standing flag at 18 with the number at 19..27.
    let mut frame = policy().encode();
    frame[17] = 2;
    assert!(Message::decode(&frame[4..]).is_err(), "a flag of 2 is refused");
    let mut frame = policy().encode();
    frame[19..27].copy_from_slice(&f64::NAN.to_le_bytes());
    assert!(Message::decode(&frame[4..]).is_err(), "a NaN standing is refused");
    // The pilot's standing is at 50..58 and its war flag at 58.
    let mut frame = pilot().encode();
    frame[50..58].copy_from_slice(&f64::INFINITY.to_le_bytes());
    assert!(Message::decode(&frame[4..]).is_err(), "an infinite standing is refused");
    let mut frame = pilot().encode();
    frame[58] = 9;
    assert!(Message::decode(&frame[4..]).is_err(), "a war flag of 9 is refused");
}

/// The encoder makes no sentry pilot or policy with a non-finite standing, as the C# encoder refuses a sentry pilot's.
#[test]
#[should_panic(expected = "finite")]
fn a_sentry_pilot_with_a_non_finite_standing_is_not_encoded() {
    let mut message = pilot();
    let Message::SentryPilot { standing, .. } = &mut message else { panic!("not a sentry pilot") };
    *standing = f64::NAN;
    let _ = message.encode();
}

/// The encoder makes no sentry policy with a non-finite threshold, as the decoder refuses one.
#[test]
#[should_panic(expected = "finite")]
fn a_sentry_policy_with_a_non_finite_threshold_is_not_encoded() {
    let mut message = policy();
    let Message::SentryPolicy { standing, .. } = &mut message else { panic!("not a sentry policy") };
    *standing = Some(f64::NAN);
    let _ = message.encode();
}
