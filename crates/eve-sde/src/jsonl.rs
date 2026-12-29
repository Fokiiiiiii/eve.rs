//! Streaming reader for JSON Lines files.

use std::fs::File;
use std::io::{BufRead, BufReader};
use std::path::Path;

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
    let file = File::open(path).map_err(|error| E::from(JsonlError::Io(error)))?;
    let mut reader = BufReader::with_capacity(64 * 1024, file);
    let mut line = String::new();
    let mut line_number = 0u64;
    let mut count = 0;
    loop {
        // Ordinary records reuse the input allocation; do not pin an exceptional large line.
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
        if text.is_empty() {
            continue;
        }
        let value = serde_json::from_str(text)
            .map_err(|source| E::from(JsonlError::Json { line: line_number, source }))?;
        on_record(line_number, value)?;
        count += 1;
    }
    Ok(count)
}

#[cfg(test)]
mod tests {
    use super::*;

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
        }).unwrap_err();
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
