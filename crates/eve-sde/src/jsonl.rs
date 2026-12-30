//! Streaming reader for JSON Lines files.

use std::fs::File;
use std::io::{BufRead, BufReader};
use std::path::Path;

use serde::de::{Deserialize, Deserializer, MapAccess, SeqAccess, Visitor};
use serde_json::Value;

/// A failure reading a JSONL file, with the 1-based line it happened on.
#[derive(Debug)]
pub enum JsonlError {
    Io(std::io::Error),
    Json {
        line: u64,
        source: serde_json::Error,
    },
    /// The record has no usable `_key`.
    MissingKey {
        line: u64,
    },
}

impl std::fmt::Display for JsonlError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::Io(error) => write!(f, "{error}"),
            Self::Json { line, source } => write!(f, "line {line}: {source}"),
            Self::MissingKey { line } => write!(f, "line {line}: record has no `_key`"),
        }
    }
}

impl std::error::Error for JsonlError {}

impl From<std::io::Error> for JsonlError {
    fn from(error: std::io::Error) -> Self {
        Self::Io(error)
    }
}

/// Call `on_record(line, record)` for every non-blank line, streaming: the file
/// is never held in memory. Returns the number of records.
pub fn for_each_record<E>(
    path: &Path,
    mut on_record: impl FnMut(u64, Value) -> Result<(), E>,
) -> Result<u64, E>
where
    E: From<JsonlError>,
{
    for_each_line(path, |line_number, text| {
        let value = serde_json::from_str(text)
            .map_err(|source| E::from(JsonlError::Json { line: line_number, source }))?;
        on_record(line_number, value)
    })
}

pub(crate) fn for_each_line<E>(
    path: &Path,
    mut on_line: impl FnMut(u64, &str) -> Result<(), E>,
) -> Result<u64, E>
where
    E: From<JsonlError>,
{
    let file = File::open(path).map_err(|error| E::from(JsonlError::Io(error)))?;
    let mut reader = BufReader::with_capacity(64 * 1024, file);
    let mut line = String::new();
    let mut line_number = 0u64;
    let mut count = 0;
    loop {
        // Borrow complete records directly from the buffered input; fall back
        // to read_line when a record spans a refill or is the final unterminated line.
        let buffered = loop {
            match reader.fill_buf() {
                Err(error) if error.kind() == std::io::ErrorKind::Interrupted => continue,
                result => break result.map_err(|error| E::from(JsonlError::Io(error)))?,
            }
        };
        if buffered.is_empty() {
            break;
        }
        if let Some(end) = memchr::memchr(b'\n', buffered) {
            let consumed = end + 1;
            let text = std::str::from_utf8(&buffered[..consumed])
                .map_err(|_| {
                    E::from(JsonlError::Io(std::io::Error::new(
                        std::io::ErrorKind::InvalidData,
                        "stream did not contain valid UTF-8",
                    )))
                })?
                .trim();
            line_number += 1;
            if !text.is_empty() {
                on_line(line_number, text)?;
                count += 1;
            }
            reader.consume(consumed);
        } else {
            if line.capacity() > 16 * 1024 {
                line = String::new();
            } else {
                line.clear();
            }
            if reader.read_line(&mut line).map_err(|error| E::from(JsonlError::Io(error)))? == 0 {
                break;
            }
            line_number += 1;
            let text = line.trim();
            if !text.is_empty() {
                on_line(line_number, text)?;
                count += 1;
            }
            if line.capacity() > 16 * 1024 {
                line = String::new();
            }
        }
    }
    Ok(count)
}

struct DiscardValue;

impl<'de> Deserialize<'de> for DiscardValue {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        deserializer.deserialize_any(DiscardValue)
    }
}

impl<'de> Visitor<'de> for DiscardValue {
    type Value = Self;

    fn expecting(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        formatter.write_str("a JSON value")
    }

    fn visit_bool<E: serde::de::Error>(self, _: bool) -> Result<Self, E> {
        Ok(self)
    }

    fn visit_i64<E: serde::de::Error>(self, _: i64) -> Result<Self, E> {
        Ok(self)
    }

    fn visit_u64<E: serde::de::Error>(self, _: u64) -> Result<Self, E> {
        Ok(self)
    }

    fn visit_f64<E: serde::de::Error>(self, _: f64) -> Result<Self, E> {
        Ok(self)
    }

    fn visit_str<E: serde::de::Error>(self, _: &str) -> Result<Self, E> {
        Ok(self)
    }

    fn visit_unit<E: serde::de::Error>(self) -> Result<Self, E> {
        Ok(self)
    }

    fn visit_seq<A: SeqAccess<'de>>(self, mut seq: A) -> Result<Self, A::Error> {
        while seq.next_element::<DiscardValue>()?.is_some() {}
        Ok(self)
    }

    fn visit_map<A: MapAccess<'de>>(self, mut map: A) -> Result<Self, A::Error> {
        while map.next_entry::<DiscardValue, DiscardValue>()?.is_some() {}
        Ok(self)
    }
}

/// Validate and count the records without constructing a JSON tree for each.
/// Deserialize every value (including numbers, strings and map keys) rather
/// than skipping input, so the same syntax and range checks still run.
pub(crate) fn count_valid_records(path: &Path) -> Result<u64, JsonlError> {
    for_each_line(path, |line, text| {
        if serde_json::from_str::<DiscardValue>(text).is_err() {
            // Keep the Value parser's exact error reporting for invalid input.
            serde_json::from_str::<Value>(text).map_err(|source| JsonlError::Json { line, source })?;
        }
        Ok(())
    })
}

#[cfg(test)]
mod validation_tests {
    use super::*;

    #[test]
    fn count_only_parser_preserves_value_validation_and_line_errors() {
        let fixed = [
            "null",
            "false",
            "true",
            "0",
            "-0",
            "1e+2",
            "1e309",
            "-1e309",
            "1e-500",
            "18446744073709551615",
            "18446744073709551616",
            "-9223372036854775809",
            "01",
            "1.",
            "1e",
            "NaN",
            "1 2",
            "[]",
            "{}",
            "[-1, 2.5, null]",
            r#"{ "界": "🚀", "x": 1, "x": ["\uD83D\uDE80", "\t\n\r"] }"#,
            r#"{"\u0061":"\uD800"}"#,
            r#"{"x": "\uDC00"}"#,
            r#"{"\uZZZZ":1}"#,
            r#"{1:"x"}"#,
            r#"{"x":1,}"#,
            r#"[1,]"#,
            r#"{"x": 1e999}"#,
            r#"{"x": "bad\q"}"#,
            r#"[{"x":1},{"x":2}"#,
            "truefalse",
        ];
        for text in fixed {
            assert_eq!(
                serde_json::from_str::<DiscardValue>(text).is_ok(),
                serde_json::from_str::<Value>(text).is_ok(),
                "{text:?}"
            );
        }
        for depth in 120..135 {
            let text = format!("{}0{}", "[".repeat(depth), "]".repeat(depth));
            assert_eq!(
                serde_json::from_str::<DiscardValue>(&text).is_ok(),
                serde_json::from_str::<Value>(&text).is_ok(),
                "depth {depth}"
            );
        }
        let alphabet = b"{}[]0129-+e,.:\"ntfru\\";
        let mut state = 123456789u64;
        for n in 0..10_000 {
            let mut text = String::new();
            for _ in 0..n % 24 {
                state = state.wrapping_mul(6364136223846793005).wrapping_add(1);
                text.push(alphabet[(state >> 32) as usize % alphabet.len()] as char);
            }
            assert_eq!(
                serde_json::from_str::<DiscardValue>(&text).is_ok(),
                serde_json::from_str::<Value>(&text).is_ok(),
                "{text:?}"
            );
        }
        let path = std::env::temp_dir().join(format!("eve-sde-count-{}.jsonl", std::process::id()));
        std::fs::write(&path, "null\r\n\n{\"x\":1}\n[]").unwrap();
        assert_eq!(count_valid_records(&path).unwrap(), 3);
        std::fs::write(&path, "null\r\n\n{\"x\":1e999}\n").unwrap();
        let reference = for_each_record::<JsonlError>(&path, |_, _| Ok(())).unwrap_err();
        let actual = count_valid_records(&path).unwrap_err();
        assert_eq!(actual.to_string(), reference.to_string());
        std::fs::write(&path, b"null\n\xff").unwrap();
        assert!(matches!(count_valid_records(&path),
            Err(JsonlError::Io(error)) if error.kind() == std::io::ErrorKind::InvalidData));
        std::fs::remove_file(path).unwrap();
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn borrowed_lines_match_read_line_at_boundaries_and_errors() {
        fn owned_lines(
            path: &Path,
            mut visit: impl FnMut(u64, &str) -> Result<(), JsonlError>,
        ) -> Result<u64, JsonlError> {
            let mut reader = BufReader::with_capacity(64 * 1024, File::open(path)?);
            let mut line = String::new();
            let mut ordinal = 0;
            let mut count = 0;
            loop {
                line.clear();
                if reader.read_line(&mut line)? == 0 {
                    break;
                }
                ordinal += 1;
                let text = line.trim();
                if !text.is_empty() {
                    visit(ordinal, text)?;
                    count += 1;
                }
            }
            Ok(count)
        }

        let path = std::env::temp_dir().join(format!("eve-sde-line-parity-{}.jsonl", std::process::id()));
        let mut cases = vec![
            vec![],
            b"\n\r\n \n\t\n".to_vec(),
            b"one\r\n\n\t two \r\nthree\r".to_vec(),
            b"ok\n\xff\n".to_vec(),
            b"ok\n\xff".to_vec(),
            "\u{200b}\r\n".as_bytes().to_vec(),
        ];
        for offset in [65532, 65533, 65534, 65535, 65536, 65537, 131071, 131072] {
            for tail in ["界\r\n\nfinal", "\r\n\nfinal", "\nfinal", "界", "\n", "\r"] {
                let mut bytes = vec![b'x'; offset];
                bytes.extend_from_slice(tail.as_bytes());
                cases.push(bytes);
            }
            for tail in [b"\xff\nmore".as_slice(), b"\n\xff\nmore".as_slice()] {
                let mut bytes = vec![b'x'; offset];
                bytes.extend_from_slice(tail);
                cases.push(bytes);
            }
        }
        for bytes in cases {
            std::fs::write(&path, &bytes).unwrap();
            let mut expected = Vec::new();
            let mut actual = Vec::new();
            let legacy = owned_lines(&path, |ordinal, text| {
                expected.push((ordinal, text.to_owned()));
                Ok(())
            })
            .map_err(|error| error.to_string());
            let borrowed = for_each_line::<JsonlError>(&path, |ordinal, text| {
                actual.push((ordinal, text.to_owned()));
                Ok(())
            })
            .map_err(|error| error.to_string());
            assert_eq!(borrowed, legacy, "length {}", bytes.len());
            assert_eq!(actual, expected, "length {}", bytes.len());
        }
        std::fs::write(&path, b"\nfirst\n\xff\n").unwrap();
        let legacy = owned_lines(&path, |line, _| Err(JsonlError::MissingKey { line }));
        let borrowed = for_each_line::<JsonlError>(&path, |line, _| Err(JsonlError::MissingKey { line }));
        assert_eq!(borrowed.unwrap_err().to_string(), legacy.unwrap_err().to_string());
        std::fs::remove_file(path).unwrap();
    }

    #[test]
    fn buffered_records_cross_read_boundaries_without_changing_line_errors() {
        let path = std::env::temp_dir().join(format!("eve-sde-read-boundary-{}.jsonl", std::process::id()));
        let prefix = "{\"_key\":1,\"text\":\"";
        let large = format!("{}界", "x".repeat(64 * 1024 - prefix.len() - 1));
        std::fs::write(&path, format!("{prefix}{large}\"}}\r\n\r\n{{\"_key\":2}}\nnot-json")).unwrap();
        let mut rows = Vec::new();
        let error = for_each_record::<JsonlError>(&path, |line, record| {
            rows.push((line, key_of(&record).unwrap()));
            if line == 1 {
                assert_eq!(record["text"].as_str().unwrap(), large);
            }
            Ok(())
        })
        .unwrap_err();
        assert_eq!(rows, [(1, "1".to_owned()), (3, "2".to_owned())]);
        assert!(matches!(error, JsonlError::Json { line: 4, .. }));
        let stopped = for_each_record::<JsonlError>(&path, |line, _| Err(JsonlError::MissingKey { line }));
        assert!(matches!(stopped, Err(JsonlError::MissingKey { line: 1 })));
        std::fs::write(&path, b"{\"_key\":1}\n\xff").unwrap();
        assert!(matches!(
            for_each_record::<JsonlError>(&path, |_, _| Ok(())),
            Err(JsonlError::Io(error)) if error.kind() == std::io::ErrorKind::InvalidData
        ));
        std::fs::remove_file(path).unwrap();
    }
}

/// The record's `_key` as text: a number in decimal, a string as is.
pub fn key_of(record: &Value) -> Option<String> {
    match record.get("_key")? {
        Value::Number(number) => Some(number.to_string()),
        Value::String(text) => Some(text.clone()),
        _ => None,
    }
}
