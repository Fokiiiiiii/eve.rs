//! The values a behavior tree passes around: what the Python package keeps in blackboard channels, task attributes and event arguments.
//!
//! Ported from the client's `behaviors` package (V24.01). Python's dynamic values (`None`, numbers, strings, tuples, lists, sets, dicts) are one enum.

use std::cmp::Ordering;
use std::fmt;

/// A dynamic value.
#[derive(Debug, Clone, PartialEq, Default)]
pub enum Value {
    #[default]
    None,
    Bool(bool),
    Int(i64),
    Float(f64),
    Str(String),
    Tuple(Vec<Value>),
    List(Vec<Value>),
    /// A set (no two equal entries, in the order they came in).
    Set(Vec<Value>),
    Dict(Vec<(Value, Value)>),
}

impl Value {
    pub fn is_none(&self) -> bool {
        matches!(self, Value::None)
    }

    /// Python truthiness.
    pub fn truthy(&self) -> bool {
        match self {
            Value::None => false,
            Value::Bool(b) => *b,
            Value::Int(i) => *i != 0,
            Value::Float(f) => *f != 0.0,
            Value::Str(s) => !s.is_empty(),
            Value::Tuple(v) | Value::List(v) | Value::Set(v) => !v.is_empty(),
            Value::Dict(d) => !d.is_empty(),
        }
    }

    pub fn as_int(&self) -> Option<i64> {
        match self {
            Value::Int(i) => Some(*i),
            Value::Bool(b) => Some(i64::from(*b)),
            Value::Float(f) if f.fract() == 0.0 => Some(*f as i64),
            _ => None,
        }
    }

    pub fn as_float(&self) -> Option<f64> {
        match self {
            Value::Float(f) => Some(*f),
            Value::Int(i) => Some(*i as f64),
            Value::Bool(b) => Some(f64::from(u8::from(*b))),
            _ => None,
        }
    }

    pub fn as_str(&self) -> Option<&str> {
        match self {
            Value::Str(s) => Some(s),
            _ => None,
        }
    }

    pub fn as_bool(&self) -> Option<bool> {
        match self {
            Value::Bool(b) => Some(*b),
            _ => None,
        }
    }

    /// The items of a tuple, list or set.
    pub fn items(&self) -> Option<&[Value]> {
        match self {
            Value::Tuple(v) | Value::List(v) | Value::Set(v) => Some(v),
            _ => None,
        }
    }

    pub fn tuple<const N: usize>(values: [Value; N]) -> Value {
        Value::Tuple(values.into())
    }

    /// A set of these values (duplicates dropped).
    pub fn set(values: impl IntoIterator<Item = Value>) -> Value {
        let mut out: Vec<Value> = Vec::new();
        let mut values = values.into_iter();
        while let Some(v) = values.next() {
            match (&v, out.last()) {
                (Value::Int(_), None) => {
                    out.push(v);
                }
                (Value::Int(next), Some(Value::Int(last))) if next >= last => {
                    if next > last {
                        out.push(v);
                    }
                }
                (Value::Int(_), Some(Value::Int(_))) => {
                    return Self::unordered_int_set(out, std::iter::once(v).chain(values));
                }
                _ => {
                    return Self::mixed_set(out, std::iter::once(v).chain(values));
                }
            }
        }
        Value::Set(out)
    }

    /// After the first inversion, scan integer entries without dynamic comparison.
    #[inline(never)]
    fn unordered_int_set(mut out: Vec<Value>, mut values: impl Iterator<Item = Value>) -> Value {
        while let Some(value) = values.next() {
            match value {
                Value::Int(next) => {
                    if !out.iter().any(|item| matches!(item, Value::Int(id) if *id == next)) {
                        out.push(Value::Int(next));
                    }
                }
                other => return Self::mixed_set(out, std::iter::once(other).chain(values)),
            }
        }
        Value::Set(out)
    }

    /// A mixed list requires the original Python equality scan.
    #[inline(never)]
    fn mixed_set(mut out: Vec<Value>, values: impl Iterator<Item = Value>) -> Value {
        for value in values {
            if !out.iter().any(|item| item.py_eq(&value)) {
                out.push(value);
            }
        }
        Value::Set(out)
    }

    /// Find the first entry Python-equal to an integer key, with the same
    /// numeric coercions as py_cmp and no per-entry dynamic key dispatch.
    fn int_key_position<'a>(mut entries: impl Iterator<Item = &'a Value>, id: i64) -> Option<usize> {
        let float_id = id as f64;
        entries.position(|entry| match entry {
            Value::Int(other) => *other == id,
            Value::Bool(other) => i64::from(*other) == id,
            // py_cmp treats an unordered numeric comparison as Equal.
            Value::Float(other) => *other == float_id || other.is_nan(),
            _ => false,
        })
    }

    fn key_contains<'a>(mut entries: impl Iterator<Item = &'a Value>, key: &Value) -> bool {
        match key {
            Value::Int(id) => Self::int_key_position(entries, *id).is_some(),
            _ => entries.any(|entry| entry.py_eq(key)),
        }
    }

    fn key_position<'a>(mut entries: impl Iterator<Item = &'a Value>, key: &Value) -> Option<usize> {
        match key {
            Value::Int(id) => Self::int_key_position(entries, *id),
            _ => entries.position(|entry| entry.py_eq(key)),
        }
    }

    /// `entry in self` for a set, list, tuple or the keys of a dict.
    pub fn contains(&self, entry: &Value) -> bool {
        match self {
            Value::Tuple(v) | Value::List(v) | Value::Set(v) => Self::key_contains(v.iter(), entry),
            Value::Dict(d) => Self::key_contains(d.iter().map(|(key, _)| key), entry),
            _ => false,
        }
    }

    /// `set.add(entry)`; false when it was there.
    pub fn set_add(&mut self, entry: Value) -> bool {
        match self {
            Value::Set(v) if !Self::key_contains(v.iter(), &entry) => {
                v.push(entry);
                true
            }
            _ => false,
        }
    }

    /// `set.discard(entry)`; whether it was there.
    pub fn set_discard(&mut self, entry: &Value) -> bool {
        match self {
            Value::Set(v) => match Self::key_position(v.iter(), entry) {
                Some(at) => {
                    v.remove(at);
                    true
                }
                None => false,
            },
            _ => false,
        }
    }

    /// The whole numbers among the items of a tuple, list or set.
    pub fn int_items(&self) -> Vec<i64> {
        self.items().unwrap_or(&[]).iter().filter_map(Value::as_int).collect()
    }

    /// The entries of a dict.
    pub fn dict_entries(&self) -> &[(Value, Value)] {
        match self {
            Value::Dict(entries) => entries,
            _ => &[],
        }
    }

    /// `dict[key] = value`: the entry is replaced or added (the position of a replaced entry stays).
    pub fn dict_insert(&mut self, key: Value, value: Value) {
        if let Value::Dict(entries) = self {
            let existing = match &key {
                Value::Int(id) => Self::int_key_position(entries.iter().map(|(key, _)| key), *id)
                    .map(|at| &mut entries[at].1),
                Value::Str(text) => entries
                    .iter_mut()
                    .find(|(k, _)| k.as_str() == Some(text.as_str()))
                    .map(|(_, value)| value),
                _ => entries.iter_mut().find(|(k, _)| k.py_eq(&key)).map(|(_, value)| value),
            };
            match existing {
                Some(existing) => *existing = value,
                None => entries.push((key, value)),
            }
        }
    }

    /// A field of a record a message carries (`effectInfo.isAssistance`): the value under a string key of a dict.
    pub fn field(&self, name: &str) -> Option<&Value> {
        match self {
            Value::Dict(entries) => entries.iter().find(|(k, _)| k.as_str() == Some(name)).map(|(_, v)| v),
            _ => None,
        }
    }

    /// A record made of fields.
    pub fn record(fields: &[(&str, Value)]) -> Value {
        Value::Dict(fields.iter().map(|(k, v)| (Value::Str((*k).to_string()), v.clone())).collect())
    }

    /// `len(value)` of a string, tuple, list, set or dict.
    pub fn len(&self) -> Option<usize> {
        match self {
            Value::Str(s) => Some(s.chars().count()),
            Value::Tuple(v) | Value::List(v) | Value::Set(v) => Some(v.len()),
            Value::Dict(d) => Some(d.len()),
            _ => None,
        }
    }

    pub fn is_empty(&self) -> bool {
        self.len() == Some(0)
    }

    /// `dict.get(key)` of a dict, by Python equality of the keys.
    pub fn dict_get(&self, key: &Value) -> Option<&Value> {
        match self {
            Value::Dict(entries) => match key {
                Value::Int(id) => {
                    Self::int_key_position(entries.iter().map(|(key, _)| key), *id).map(|at| &entries[at].1)
                }
                _ => entries.iter().find(|(k, _)| k.py_eq(key)).map(|(_, v)| v),
            },
            _ => None,
        }
    }

    /// A position `(x, y, z)`.
    pub fn as_vec3(&self) -> Option<[f64; 3]> {
        match self.items()? {
            [x, y, z] => Some([x.as_float()?, y.as_float()?, z.as_float()?]),
            _ => None,
        }
    }

    pub fn from_vec3(v: [f64; 3]) -> Value {
        Value::Tuple(v.iter().map(|f| Value::Float(*f)).collect())
    }

    /// Python 2's order of two values (`<`, `>` and the like never raise there): `None` is below everything, numbers (booleans too) compare by
    /// value and are below everything else, the rest go by the name of their type (`dict`, `list`, `set`, `str`, `tuple`) and then by content.
    pub fn py_cmp(&self, other: &Value) -> Ordering {
        fn rank(v: &Value) -> u8 {
            match v {
                Value::None => 0,
                Value::Bool(_) | Value::Int(_) | Value::Float(_) => 1,
                Value::Dict(_) => 2,
                Value::List(_) => 3,
                Value::Set(_) => 4,
                Value::Str(_) => 5,
                Value::Tuple(_) => 6,
            }
        }
        let (a, b) = (rank(self), rank(other));
        if a != b {
            return a.cmp(&b);
        }
        match (self, other) {
            (Value::None, Value::None) => Ordering::Equal,
            (Value::Int(x), Value::Int(y)) => x.cmp(y),
            (x, y) if a == 1 => {
                let (x, y) = (x.as_float().unwrap_or(0.0), y.as_float().unwrap_or(0.0));
                x.partial_cmp(&y).unwrap_or(Ordering::Equal)
            }
            (Value::Str(x), Value::Str(y)) => x.as_bytes().cmp(y.as_bytes()),
            (Value::List(x), Value::List(y)) | (Value::Tuple(x), Value::Tuple(y)) => {
                for (p, q) in x.iter().zip(y) {
                    match p.py_cmp(q) {
                        Ordering::Equal => {}
                        other => return other,
                    }
                }
                x.len().cmp(&y.len())
            }
            (Value::Set(x), Value::Set(y)) => x.len().cmp(&y.len()),
            (Value::Dict(x), Value::Dict(y)) => x.len().cmp(&y.len()),
            _ => Ordering::Equal,
        }
    }

    /// `self < other` in Python 2.
    /// `self + other` for numbers (a `bool` is a number to Python); anything else is a `TypeError` here (`None`).
    pub fn py_add(&self, other: &Value) -> Option<Value> {
        self.numeric_op(other, |a, b| a + b, |a, b| a + b)
    }

    /// `self - other` for numbers.
    pub fn py_sub(&self, other: &Value) -> Option<Value> {
        self.numeric_op(other, |a, b| a - b, |a, b| a - b)
    }

    fn numeric_op(
        &self,
        other: &Value,
        int_op: fn(i64, i64) -> i64,
        float_op: fn(f64, f64) -> f64,
    ) -> Option<Value> {
        let as_int = |v: &Value| match v {
            Value::Int(i) => Some(*i),
            Value::Bool(b) => Some(i64::from(*b)),
            _ => None,
        };
        match (as_int(self), as_int(other)) {
            (Some(a), Some(b)) => Some(Value::Int(int_op(a, b))),
            _ => {
                let float = |v: &Value| match v {
                    Value::Float(f) => Some(*f),
                    other => as_int(other).map(|i| i as f64),
                };
                Some(Value::Float(float_op(float(self)?, float(other)?)))
            }
        }
    }

    pub fn py_lt(&self, other: &Value) -> bool {
        self.py_cmp(other) == Ordering::Less
    }

    /// `self <= other` in Python 2.
    pub fn py_le(&self, other: &Value) -> bool {
        self.py_cmp(other) != Ordering::Greater
    }

    /// `self > other` in Python 2.
    pub fn py_gt(&self, other: &Value) -> bool {
        self.py_cmp(other) == Ordering::Greater
    }

    /// `self >= other` in Python 2.
    pub fn py_ge(&self, other: &Value) -> bool {
        self.py_cmp(other) != Ordering::Less
    }

    /// Python's `==` between values: numbers compare by value whatever their type (`1 == 1.0 == True`).
    pub fn py_eq(&self, other: &Value) -> bool {
        match (self, other) {
            (Value::Int(x), Value::Int(y)) => x == y,
            (
                Value::Bool(_) | Value::Int(_) | Value::Float(_),
                Value::Bool(_) | Value::Int(_) | Value::Float(_),
            ) => self.py_cmp(other) == Ordering::Equal,
            (Value::List(x), Value::List(y)) | (Value::Tuple(x), Value::Tuple(y)) => {
                x.len() == y.len() && x.iter().zip(y).all(|(p, q)| p.py_eq(q))
            }
            _ => self == other,
        }
    }
}

impl From<i64> for Value {
    fn from(v: i64) -> Self {
        Value::Int(v)
    }
}

impl From<f64> for Value {
    fn from(v: f64) -> Self {
        Value::Float(v)
    }
}

impl From<bool> for Value {
    fn from(v: bool) -> Self {
        Value::Bool(v)
    }
}

impl From<&str> for Value {
    fn from(v: &str) -> Self {
        Value::Str(v.to_string())
    }
}

impl fmt::Display for Value {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Value::None => write!(f, "None"),
            Value::Bool(b) => write!(f, "{}", if *b { "True" } else { "False" }),
            Value::Int(i) => write!(f, "{i}"),
            Value::Float(x) => write!(f, "{x}"),
            Value::Str(s) => write!(f, "'{s}'"),
            Value::Tuple(v) => write_seq(f, "(", ")", v),
            Value::List(v) => write_seq(f, "[", "]", v),
            Value::Set(v) => write_seq(f, "{", "}", v),
            Value::Dict(d) => {
                write!(f, "{{")?;
                for (i, (k, v)) in d.iter().enumerate() {
                    if i > 0 {
                        write!(f, ", ")?;
                    }
                    write!(f, "{k}: {v}")?;
                }
                write!(f, "}}")
            }
        }
    }
}

fn write_seq(f: &mut fmt::Formatter<'_>, open: &str, close: &str, v: &[Value]) -> fmt::Result {
    write!(f, "{open}")?;
    for (i, x) in v.iter().enumerate() {
        if i > 0 {
            write!(f, ", ")?;
        }
        write!(f, "{x}")?;
    }
    write!(f, "{close}")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn value_type_order_is_numeric_then_lexical_type_name() {
        let values = [
            Value::None,
            Value::Int(0),
            Value::Dict(vec![]),
            Value::List(vec![]),
            Value::Set(vec![]),
            Value::from(""),
            Value::Tuple(vec![]),
        ];
        for (i, a) in values.iter().enumerate() {
            for (j, b) in values.iter().enumerate() {
                assert_eq!(a.py_cmp(b), i.cmp(&j));
            }
        }
        assert_eq!(Value::Float(f64::NAN).py_cmp(&Value::Int(0)), Ordering::Equal);
        assert_eq!(Value::Bool(true).py_cmp(&Value::Int(1)), Ordering::Equal);
        let nested = |v| Value::Tuple(vec![Value::List(vec![v])]);
        assert_eq!(nested(Value::Int(2)).py_cmp(&nested(Value::Str("2".into()))), Ordering::Less);
    }

    #[test]
    fn key_scan_matches_first_python_equal_entry_in_sets_and_dictionaries() {
        let ints: Vec<_> = (0..512).map(Value::Int).collect();
        let mut mixed = ints.clone();
        mixed.insert(0, Value::Bool(true));
        mixed.insert(3, Value::Float(80.0));
        mixed.insert(120, Value::Float(f64::NAN));
        mixed.extend([Value::from("a"), Value::Tuple(vec![Value::Bool(true)])]);
        let mut boundary = ints.clone();
        boundary.extend([Value::Int(i64::MAX), Value::Int(i64::MAX - 1), Value::Int(i64::MIN)]);
        let coercions = vec![
            Value::Bool(false),
            Value::Bool(true),
            Value::Float(-0.0),
            Value::Float(80.0),
            Value::Float((1_i64 << 53) as f64),
            Value::Float(i64::MAX as f64),
            Value::Float(i64::MIN as f64),
            Value::Float(f64::INFINITY),
            Value::Float(f64::NEG_INFINITY),
        ];
        let keys = [
            Value::Int(-1),
            Value::Int(0),
            Value::Int(1),
            Value::Int(80),
            Value::Int(511),
            Value::Int(512),
            Value::Int(i64::MAX),
            Value::Int(i64::MAX - 1),
            Value::Int(i64::MIN),
            Value::Int((1_i64 << 53) + 1),
            Value::Int(i64::MAX - 2),
            Value::Float(1.0),
            Value::Bool(true),
            Value::Float(f64::NAN),
            Value::from("a"),
            Value::Tuple(vec![Value::Int(1)]),
            Value::None,
        ];
        for values in [Vec::new(), ints, mixed, boundary, coercions] {
            for key in &keys {
                let expected = values.iter().position(|value| value.py_eq(key));
                assert_eq!(Value::List(values.clone()).contains(key), expected.is_some());
                assert_eq!(Value::Tuple(values.clone()).contains(key), expected.is_some());
                let mut set = Value::Set(values.clone());
                assert_eq!(set.contains(key), expected.is_some());
                assert_eq!(set.set_add(key.clone()), expected.is_none());
                let mut result = values.clone();
                if expected.is_none() {
                    result.push(key.clone());
                }
                // Compare debug representation because NaN is not Rust-reflexive.
                assert_eq!(format!("{set:?}"), format!("{:?}", Value::Set(result)));
                let mut set = Value::Set(values.clone());
                assert_eq!(set.set_discard(key), expected.is_some());
                let mut result = values.clone();
                if let Some(at) = expected {
                    result.remove(at);
                }
                assert_eq!(format!("{set:?}"), format!("{:?}", Value::Set(result)));
                let entries: Vec<_> = values
                    .iter()
                    .enumerate()
                    .map(|(at, value)| (value.clone(), Value::Int(at as i64)))
                    .collect();
                let mut dict = Value::Dict(entries.clone());
                assert_eq!(dict.contains(key), expected.is_some());
                assert_eq!(dict.dict_get(key), expected.map(|at| &entries[at].1));
                dict.dict_insert(key.clone(), Value::Int(-77));
                let mut result = entries;
                if let Some(at) = expected {
                    result[at].1 = Value::Int(-77);
                } else {
                    result.push((key.clone(), Value::Int(-77)));
                }
                assert_eq!(format!("{dict:?}"), format!("{:?}", Value::Dict(result)));
            }
        }
    }

    #[test]
    fn string_key_updates_replace_only_the_first_exact_string_and_keep_order() {
        let first = Value::from("1");
        let unicode = Value::from("文字");
        let embedded = Value::from("a\0b");
        let keys = [
            Value::Int(1),
            Value::Bool(true),
            first.clone(),
            Value::Tuple(vec![first.clone()]),
            unicode.clone(),
            first.clone(),
            embedded.clone(),
        ];
        let entries: Vec<_> =
            keys.iter().cloned().enumerate().map(|(i, key)| (key, Value::Int(i as i64))).collect();
        for key in [first, unicode, embedded, Value::from("a"), Value::from("文字列"), Value::from("")] {
            let mut actual = Value::Dict(entries.clone());
            let mut expected = entries.clone();
            if let Some((_, value)) = expected.iter_mut().find(|(k, _)| k.py_eq(&key)) {
                *value = Value::Int(77);
            } else {
                expected.push((key.clone(), Value::Int(77)));
            }
            actual.dict_insert(key, Value::Int(77));
            assert_eq!(actual, Value::Dict(expected));
        }
    }

    #[test]
    fn unordered_integer_set_scan_keeps_first_order_and_mixed_comparison() {
        let reference = |values: &[Value]| {
            let mut out: Vec<Value> = Vec::new();
            for value in values {
                if !out.iter().any(|item| item.py_eq(value)) {
                    out.push(value.clone());
                }
            }
            Value::Set(out)
        };
        for n in [0, 1, 127, 128, 129, 512, 1024] {
            let ordered: Vec<_> = (0..n).map(Value::Int).collect();
            let reversed: Vec<_> = ordered.iter().rev().cloned().collect();
            let permuted: Vec<_> = (0..n).map(|id| Value::Int(id * 701 % n.max(1))).collect();
            let mut duplicate = permuted.clone();
            duplicate.extend(ordered.clone());
            for values in [ordered, reversed, permuted, duplicate] {
                {
                    let mut mixed = values.clone();
                    assert_eq!(Value::set(mixed.iter().cloned()), reference(&mixed));
                    // Insert mixed values after the unordered integer path has been used.
                    mixed.insert(mixed.len() / 2, Value::Bool(true));
                    mixed.push(Value::Float(f64::NAN));
                    mixed.push(Value::Int(42));
                    mixed.push(Value::from("text"));
                    assert_eq!(Value::set(mixed.iter().cloned()), reference(&mixed));
                    // Iterators without a useful lower size hint also retain original behavior.
                    assert_eq!(Value::set(mixed.iter().filter(|_| true).cloned()), reference(&mixed));
                }
            }
        }
        let mut boundary: Vec<_> = (0..512).rev().map(Value::Int).collect();
        boundary.extend([
            Value::Int(i64::MAX),
            Value::Int(i64::MAX - 1),
            Value::Int(i64::MIN),
            Value::Float(i64::MAX as f64),
        ]);
        assert_eq!(Value::set(boundary.iter().cloned()), reference(&boundary));
    }

    #[test]
    fn integer_equality_fast_path_matches_original_recursive_comparison() {
        fn reference(left: &Value, right: &Value) -> bool {
            match (left, right) {
                (
                    Value::Bool(_) | Value::Int(_) | Value::Float(_),
                    Value::Bool(_) | Value::Int(_) | Value::Float(_),
                ) => left.py_cmp(right) == Ordering::Equal,
                (Value::List(x), Value::List(y)) | (Value::Tuple(x), Value::Tuple(y)) => {
                    x.len() == y.len() && x.iter().zip(y).all(|(p, q)| reference(p, q))
                }
                _ => left == right,
            }
        }
        let mut values = vec![
            Value::None,
            Value::Bool(false),
            Value::Bool(true),
            Value::Int(i64::MIN),
            Value::Int(i64::MAX),
            Value::Int(-1),
            Value::Int(0),
            Value::Int(1),
            Value::Int(1 << 53),
            Value::Int((1 << 53) + 1),
            Value::Float(f64::NAN),
            Value::Float(f64::INFINITY),
            Value::Float(f64::NEG_INFINITY),
            Value::Float(-0.0),
            Value::Float(0.0),
            Value::Float(1.0),
            Value::Float(1.5),
            Value::Float((1_i64 << 53) as f64),
            Value::from("1"),
            Value::Set(vec![Value::Int(1)]),
            Value::Set(vec![Value::Bool(true)]),
            Value::Dict(vec![(Value::Int(1), Value::Bool(true))]),
            Value::Dict(vec![(Value::Bool(true), Value::Int(1))]),
        ];
        let leaf = values.clone();
        values.extend(leaf.iter().map(|value| Value::List(vec![value.clone(), Value::Int(1)])));
        values.extend(leaf.iter().map(|value| Value::Tuple(vec![Value::Int(1), value.clone()])));
        for left in &values {
            for right in &values {
                assert_eq!(left.py_eq(right), reference(left, right), "{left:?} vs {right:?}");
            }
        }
        let mut set = Value::Set(values.clone());
        for entry in &values {
            let expected = set.items().unwrap().iter().position(|item| reference(item, entry));
            assert_eq!(set.contains(entry), expected.is_some());
            assert_eq!(set.set_discard(entry), expected.is_some());
        }
    }

    #[test]
    fn truthiness_is_pythons() {
        assert!(!Value::None.truthy() && !Value::Int(0).truthy() && !Value::Str(String::new()).truthy());
        assert!(
            Value::Int(-1).truthy()
                && Value::Str("a".into()).truthy()
                && Value::Set(vec![Value::None]).truthy()
        );
        assert!(!Value::Set(vec![]).truthy() && !Value::Float(0.0).truthy());
    }

    #[test]
    fn python_two_orders_none_below_numbers_below_the_rest_and_the_rest_by_type_name() {
        assert!(Value::None.py_lt(&Value::Int(-5)) && Value::None.py_lt(&Value::Str(String::new())));
        assert!(
            Value::Int(3).py_lt(&Value::Float(3.5))
                && Value::Bool(true).py_eq(&Value::Int(1))
                && Value::Int(1).py_eq(&Value::Float(1.0))
        );
        assert!(
            Value::Int(1_000_000).py_lt(&Value::Str("a".into()))
                && Value::Str("zz".into()).py_lt(&Value::Tuple(vec![]))
        );
        assert!(
            Value::List(vec![Value::Int(9)]).py_lt(&Value::Str("a".into()))
                && Value::Str("a".into()).py_lt(&Value::Str("b".into()))
        );
        assert!(
            Value::Tuple(vec![Value::Int(1), Value::Int(2)])
                .py_lt(&Value::Tuple(vec![Value::Int(1), Value::Int(3)]))
        );
        assert!(Value::Tuple(vec![Value::Int(1)]).py_lt(&Value::Tuple(vec![Value::Int(1), Value::Int(0)])));
        assert!(
            Value::None.py_le(&Value::None)
                && !Value::None.py_lt(&Value::None)
                && Value::Int(2).py_ge(&Value::Int(2))
        );
        assert!(Value::Int(5).py_gt(&Value::None));
    }

    #[test]
    fn ordered_integer_set_fast_path_matches_python_equality_reference() {
        fn reference(values: Vec<Value>) -> Value {
            let mut out: Vec<Value> = Vec::new();
            for value in values {
                if !out.iter().any(|old| old.py_eq(&value)) {
                    out.push(value);
                }
            }
            Value::Set(out)
        }
        let mut cases = vec![
            Vec::new(),
            (0..512).map(Value::Int).collect(),
            (0..512).rev().map(Value::Int).collect(),
            (0..512).map(|id| Value::Int(id / 4)).collect(),
            vec![Value::Int(2), Value::Int(1), Value::Int(2), Value::Int(3), Value::Int(1)],
            vec![Value::Int(i64::MIN), Value::Int(i64::MIN), Value::Int(i64::MAX)],
            vec![
                Value::Int(9_007_199_254_740_992),
                Value::Int(9_007_199_254_740_993),
                Value::Float(9_007_199_254_740_992.0),
                Value::Bool(false),
                Value::Int(0),
            ],
            vec![Value::Int(1), Value::Bool(true), Value::Int(2), Value::Float(2.0)],
            vec![Value::Float(f64::NAN), Value::Int(1), Value::Int(2)],
            vec![
                Value::List(vec![Value::Int(1)]),
                Value::List(vec![Value::Bool(true)]),
                Value::Tuple(vec![Value::Int(1)]),
                Value::from("text"),
                Value::from("text"),
            ],
        ];
        let pool = [
            Value::Int(-1),
            Value::Int(0),
            Value::Int(1),
            Value::Int(2),
            Value::Float(1.0),
            Value::Float(1.5),
            Value::Bool(true),
            Value::Bool(false),
            Value::None,
            Value::from("x"),
            Value::List(vec![Value::Int(1)]),
        ];
        // Deterministic mixed sequences exercise the transition from the integer prefix.
        for seed in 0..32 {
            let mut state = seed as usize;
            let mut values = Vec::new();
            for _ in 0..64 {
                state = state.wrapping_mul(1_664_525).wrapping_add(1_013_904_223);
                values.push(pool[state % pool.len()].clone());
            }
            cases.push(values);
        }
        for values in cases {
            let expected = reference(values.clone());
            let actual = Value::set(values);
            let expected = expected.items().unwrap();
            let actual = actual.items().unwrap();
            assert_eq!(actual.len(), expected.len());
            for (actual, expected) in actual.iter().zip(expected) {
                match (actual, expected) {
                    (Value::Float(a), Value::Float(b)) => assert_eq!(a.to_bits(), b.to_bits()),
                    _ => assert_eq!(actual, expected),
                }
            }
        }
    }

    #[test]
    fn a_set_keeps_one_of_each() {
        let mut s = Value::set([Value::Int(1), Value::Int(1), Value::Int(2)]);
        assert_eq!(s, Value::Set(vec![Value::Int(1), Value::Int(2)]));
        assert!(!s.set_add(Value::Int(2)) && s.set_add(Value::Int(3)));
        assert!(s.set_discard(&Value::Int(1)) && !s.set_discard(&Value::Int(1)));
        assert!(s.contains(&Value::Int(3)));
    }

    #[test]
    fn a_position_is_three_floats() {
        let p = Value::from_vec3([1.0, 2.0, 3.5]);
        assert_eq!(p.as_vec3(), Some([1.0, 2.0, 3.5]));
        assert_eq!(Value::tuple([Value::Int(1), Value::Int(2)]).as_vec3(), None);
    }
}
