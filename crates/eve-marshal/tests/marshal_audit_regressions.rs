use eve_marshal::{Bytes, Value, decode, decode_exact, encode};

#[test]
fn pickled_data_uses_stop_and_preserves_the_following_value() {
    let pickle = [0x80, 0x02, 0x58, 0x03, 0, 0, 0, 0x2e, 0x78, 0x2e, 0x2e];
    let expected =
        [0x7e, 0, 0, 0, 0, 0x2c, 0x21, 0x80, 0x02, 0x58, 0x03, 0, 0, 0, 0x2e, 0x78, 0x2e, 0x2e, 0x09];
    let value = Value::Tuple(vec![Value::CPickled(Bytes::from(pickle.to_vec())), Value::Int(1)]);

    assert_eq!(encode(&value).unwrap(), expected);
    assert_eq!(
        decode_exact(&expected).unwrap(),
        Value::Tuple(vec![Value::CPickled(Bytes::from(pickle.to_vec())), Value::Int(1)])
    );
}

#[test]
fn variable_width_integer_uses_twos_complement() {
    assert_eq!(decode_exact(&[0x7e, 0, 0, 0, 0, 0x2f, 1, 0xff]).unwrap(), Value::Int(-1));
    assert_eq!(decode_exact(&[0x7e, 0, 0, 0, 0, 0x2f, 1, 0x80]).unwrap(), Value::Int(-128));
    assert_eq!(decode_exact(&[0x7e, 0, 0, 0, 0, 0x2f, 2, 0x7f, 0xff]).unwrap(), Value::Int(-129));
    assert_eq!(
        decode_exact(&[0x7e, 0, 0, 0, 0, 0x2f, 7, 0, 0, 0, 0, 0, 0, 0xe0]).unwrap(),
        Value::BigSigned(vec![0, 0, 0, 0, 0, 0, 0xe0])
    );
    assert_eq!(
        decode_exact(&[0x7e, 0, 0, 0, 0, 0x2f, 8, 0, 0, 0, 0, 0, 0, 0, 0x80]).unwrap(),
        Value::BigSigned(vec![0, 0, 0, 0, 0, 0, 0, 0x80])
    );
    assert_eq!(
        decode_exact(&[0x7e, 0, 0, 0, 0, 0x2f, 9, 0, 0, 0, 0, 0, 0, 0, 0x80, 0]).unwrap(),
        Value::BigUnsigned(vec![0, 0, 0, 0, 0, 0, 0, 0x80])
    );
}

#[test]
fn variable_width_integer_encoding_preserves_sign_padding() {
    let positive = Value::BigUnsigned(vec![0xff; 8]);
    assert_eq!(
        encode(&positive).unwrap(),
        [0x7e, 0, 0, 0, 0, 0x2f, 9, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0]
    );

    let negative = Value::BigSigned(vec![0, 0, 0, 0, 0, 0, 0, 0x80]);
    assert_eq!(encode(&negative).unwrap(), [0x7e, 0, 0, 0, 0, 0x2f, 8, 0, 0, 0, 0, 0, 0, 0, 0x80]);
}

#[test]
fn payload_reads_and_object_ex_terminators_are_bounded() {
    for wire in [
        [0x7e, 1, 0, 0, 0, 1, 0, 0, 0].as_slice(),
        [0x7e, 0, 0, 0, 0, 0x13, 10, 1, 2, 3].as_slice(),
        [0x7e, 0, 0, 0, 0, 0x22, 1].as_slice(),
        [0x7e, 0, 0, 0, 0, 0x22, 1, 0x2d].as_slice(),
    ] {
        assert!(decode(wire).is_err(), "accepted malformed wire: {wire:02x?}");
    }
}

#[test]
fn saved_references_require_a_published_slot() {
    assert!(decode_exact(&[0x7e, 1, 0, 0, 0, 0x15, 2, 0x41, 0x1b, 1, 1, 0, 0, 0]).is_err());
    assert!(decode(&[0x7e, 1, 0, 0, 0, 0x01, 0, 0, 0, 0]).is_err());
}

#[test]
fn saved_list_publishes_a_resolvable_self_reference() {
    let decoded = decode_exact(&[0x7e, 1, 0, 0, 0, 0x55, 1, 0x1b, 1, 1, 0, 0, 0]).unwrap();
    let Value::SavedGraph(graph) = decoded else { panic!("expected a saved graph") };
    assert_eq!(graph.saved_slot_count(), 1);
    let Value::List(items) = graph.root() else { panic!("expected a saved list") };
    let Value::SavedReference(reference) = &items[0] else { panic!("expected a graph link") };
    assert_eq!(reference.index(), 1);
    let target = reference.value().expect("published list target");
    assert!(matches!(target, Value::List(_)));
}

#[test]
fn saved_reference_targets_are_released_with_the_decoded_graph() {
    let reference = {
        let decoded = decode_exact(&[0x7e, 1, 0, 0, 0, 0x55, 1, 0x1b, 1, 1, 0, 0, 0]).unwrap();
        let Value::SavedGraph(graph) = decoded else { panic!("expected a saved graph") };
        let Value::List(items) = graph.root() else { panic!("expected a saved list") };
        let Value::SavedReference(reference) = &items[0] else { panic!("expected a graph link") };
        reference.clone()
    };

    assert!(reference.value().is_none());
}

#[test]
fn late_saved_scalars_publish_their_value_and_preserve_reference_order() {
    use eve_marshal::op;
    let cases = [
        (vec![op::TOKEN | 0x40, 4, b'n', b'o', b'd', b'e'], Value::Token("node".into())),
        (vec![op::BUFFER | 0x40, 2, 1, 2], Value::Buffer(Bytes::from_static(&[1, 2]))),
        (vec![op::LONG_STRING | 0x40, 3, b'r', b'o', b'w'], Value::Bytes(Bytes::from_static(b"row"))),
        (vec![op::CPICKLED | 0x40, b'N', b'.'], Value::CPickled(Bytes::from_static(b"N."))),
        (
            vec![op::VAR_INTEGER | 0x40, 8, 0, 0, 0, 0, 0, 0, 0, 0x80],
            Value::BigSigned(vec![0, 0, 0, 0, 0, 0, 0, 0x80]),
        ),
        (
            vec![op::VAR_INTEGER | 0x40, 9, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0],
            Value::BigUnsigned(vec![0xff; 8]),
        ),
    ];
    let mut input = vec![0x7e, cases.len() as u8, 0, 0, 0, op::LIST, (cases.len() * 2) as u8];
    let mut expanded = Vec::new();
    for (i, (wire, value)) in cases.iter().enumerate() {
        // The late-saved scalar's reference index is assigned by the table,
        // not the order in which the scalar appears.
        input.extend_from_slice(wire);
        input.extend_from_slice(&[op::SAVED_STREAM_ELEMENT, (cases.len() - i) as u8]);
        expanded.extend([value.clone(), value.clone()]);
    }
    for index in (1..=cases.len() as u32).rev() {
        input.extend_from_slice(&index.to_le_bytes());
    }
    let decoded = decode_exact(&input).unwrap();
    let Value::SavedGraph(graph) = &decoded else { panic!("expected saved graph") };
    assert_eq!(graph.saved_slot_count(), cases.len());
    let Value::List(items) = graph.root() else { panic!("expected list") };
    for (i, (item, (_, expected))) in items.as_chunks::<2>().0.iter().zip(cases.iter()).enumerate() {
        assert_eq!(&item[0], expected);
        let Value::SavedReference(reference) = &item[1] else { panic!("expected reference") };
        assert_eq!(reference.index(), cases.len() - i);
        assert_eq!(reference.value().as_ref(), Some(expected));
    }
    assert_eq!(encode(&decoded).unwrap(), encode(&Value::List(expanded)).unwrap());
}

#[test]
fn string_table_keeps_every_index_and_skips_only_impossible_long_matches() {
    use eve_marshal::{STRING_TABLE, op};
    for (offset, text) in STRING_TABLE.iter().enumerate() {
        let first = STRING_TABLE[..=offset].iter().position(|entry| entry == text).unwrap();
        let wire = encode(&Value::Str((*text).into())).unwrap();
        assert_eq!(&wire[5..], &[op::STRING_TABLE_ITEM, (first + 1) as u8], "entry {offset}");
    }
    let longest = STRING_TABLE.iter().map(|entry| entry.len()).max().unwrap();
    let missing_lengths = (2..=longest).filter(|&len| STRING_TABLE.iter().all(|entry| entry.len() != len));
    for len in missing_lengths.chain([longest + 1, 254, 255, 4096]) {
        let text = "x".repeat(len);
        let mut expected = vec![0x7e, 0, 0, 0, 0, op::LONG_STRING];
        if len < 255 {
            expected.push(len as u8);
        } else {
            expected.push(0xff);
            expected.extend_from_slice(&(len as u32).to_le_bytes());
        }
        expected.extend_from_slice(text.as_bytes());
        assert_eq!(encode(&Value::Str(text.into())).unwrap(), expected);
    }
}

#[test]
fn repeated_saved_scalar_references_share_a_slot_without_extending_its_lifetime() {
    use eve_marshal::op;
    let refs = {
        let wire = [
            0x7e,
            1,
            0,
            0,
            0,
            op::LIST,
            3,
            op::TOKEN | 0x40,
            4,
            b'n',
            b'o',
            b'd',
            b'e',
            op::SAVED_STREAM_ELEMENT,
            1,
            op::SAVED_STREAM_ELEMENT,
            1,
            1,
            0,
            0,
            0,
        ];
        let decoded = decode_exact(&wire).unwrap();
        let Value::SavedGraph(graph) = &decoded else { panic!("expected saved graph") };
        assert_eq!(graph.saved_slot_count(), 1);
        let Value::List(items) = graph.root() else { panic!("expected list") };
        let Value::SavedReference(first) = &items[1] else { panic!("expected reference") };
        let Value::SavedReference(second) = &items[2] else { panic!("expected reference") };
        assert_eq!(first, second);
        assert_eq!(first.value().as_ref(), Some(&items[0]));
        assert_eq!(second.value().as_ref(), Some(&items[0]));
        assert_eq!(encode(&decoded).unwrap(), encode(&Value::List(vec![items[0].clone(); 3])).unwrap());
        [first.clone(), second.clone()]
    };
    assert!(refs.iter().all(|reference| reference.value().is_none()));
}
