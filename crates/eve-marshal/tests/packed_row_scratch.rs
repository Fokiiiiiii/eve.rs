use std::sync::Arc;

use eve_marshal::{Descriptor, MarshalError, ObjectExKind, PackedRow, Value, dbtype, decode_exact, encode, op};

fn descriptor(columns: &[(&'static [u8], i64)]) -> Arc<Descriptor> {
    let columns = columns
        .iter()
        .map(|(name, code)| Value::Tuple(vec![Value::Bytes((*name).into()), Value::Int(*code)]))
        .collect();
    Descriptor::from_header(Value::ObjectEx {
        kind: ObjectExKind::Ex1,
        header: Box::new(Value::Tuple(vec![
            Value::Token("blue.DBRowDescriptor".into()),
            Value::Tuple(vec![Value::Tuple(columns)]),
        ])),
        list: vec![],
        dict: vec![],
    })
    .unwrap()
}

fn row(descriptor: &Arc<Descriptor>, values: Vec<Value>) -> Value {
    Value::PackedRow(Box::new(PackedRow::new(descriptor.clone(), values)))
}

#[test]
fn packed_rows_reuse_scratch_without_leaking_bitmap_or_nested_row_bytes() {
    let wide = descriptor(&[
        (b"a", dbtype::I8), (b"b", dbtype::I4), (b"c", dbtype::BOOL), (b"d", dbtype::BYTES),
    ]);
    let narrow = descriptor(&[(b"x", dbtype::I1), (b"y", dbtype::BOOL)]);
    let nested = row(&narrow, vec![Value::Int(-5), Value::Bool(true)]);
    let rows = vec![
        row(&wide, vec![Value::None, Value::Int(-44), Value::Bool(true), nested]),
        row(&narrow, vec![Value::None, Value::Bool(false)]),
        row(&wide, vec![Value::Int(42), Value::None, Value::Bool(false), Value::None]),
        row(&narrow, vec![Value::Int(0), Value::Bool(true)]),
    ];
    let mut expected = vec![0x7e, 0, 0, 0, 0, op::LIST, rows.len() as u8];
    for value in &rows {
        expected.extend_from_slice(&encode(value).unwrap()[5..]);
    }
    assert_eq!(encode(&Value::List(rows)).unwrap(), expected);
    assert_eq!(encode(&decode_exact(&expected).unwrap()).unwrap(), expected);

    let invalid = row(&narrow, vec![Value::Int(128), Value::Bool(false)]);
    assert_eq!(
        encode(&Value::List(vec![decode_exact(&expected).unwrap(), invalid])),
        Err(MarshalError::OutOfRange("I1"))
    );
}

#[test]
fn shared_uncached_descriptor_preserves_header_depth_checks() {
    let independent = descriptor(&[(b"a", dbtype::I4)]);
    let shared = Descriptor::new_uncached(independent.header.clone(), independent.columns.clone());
    let shallow = row(&shared, vec![Value::Int(42)]);
    assert_eq!(encode(&shallow).unwrap(), encode(&row(&independent, vec![Value::Int(42)])).unwrap());

    // A fresh descriptor and a previously used uncached schema must both
    // reject a header that would exceed the encoder's current depth limit.
    let nest = |mut value: Value| {
        for _ in 0..eve_marshal::MAX_DEPTH - 2 {
            value = Value::Tuple(vec![value]);
        }
        value
    };
    let fresh = descriptor(&[(b"a", dbtype::I4)]);
    assert_eq!(encode(&nest(row(&fresh, vec![Value::Int(43)]))), Err(MarshalError::TooDeep));
    assert_eq!(encode(&nest(row(&shared, vec![Value::Int(43)]))), Err(MarshalError::TooDeep));
    assert_eq!(encode(&shallow).unwrap(), encode(&row(&independent, vec![Value::Int(42)])).unwrap());
}
