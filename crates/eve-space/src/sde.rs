//! Reading the static data the world is built from: JSONL tables, streamed, with records kept as JSON.
use std::collections::HashMap;
use std::path::{Path, PathBuf};

use eve_sde::jsonl::{JsonlError, for_each_record};
use serde_json::Value;

/// Why a table could not be read.
#[derive(Debug)]
pub enum SdeError {
    Read(JsonlError),
    /// A record lacks a field the world needs.
    Missing {
        table: &'static str,
        key: i64,
        field: &'static str,
    },
    /// The system is not in the data.
    UnknownSystem(i32),
}

impl std::fmt::Display for SdeError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::Read(error) => write!(f, "{error}"),
            Self::Missing { table, key, field } => write!(f, "{table} {key} has no {field}"),
            Self::UnknownSystem(id) => write!(f, "solar system {id} is not in the static data"),
        }
    }
}

impl std::error::Error for SdeError {}

impl From<JsonlError> for SdeError {
    fn from(error: JsonlError) -> Self {
        Self::Read(error)
    }
}

/// A directory of `<table>.jsonl` files (one build of the static data).
#[derive(Debug, Clone)]
pub struct Sde {
    dir: PathBuf,
    #[cfg(test)]
    reads: std::sync::Arc<std::sync::Mutex<HashMap<String, usize>>>,
}

impl Sde {
    pub fn open(dir: impl Into<PathBuf>) -> Self {
        Self {
            dir: dir.into(),
            #[cfg(test)]
            reads: Default::default(),
        }
    }

    /// The static data of this checkout or the machine: `EVE_SDE_DIR`, else the newest `.cache/sde/*jsonl` found at or above the
    /// working directory. None when there is none.
    pub fn locate() -> Option<Self> {
        Self::locate_with(std::env::var_os("EVE_SDE_DIR").map(PathBuf::from), || std::env::current_dir().ok())
    }

    fn locate_with(
        override_dir: Option<PathBuf>,
        current_dir: impl FnOnce() -> Option<PathBuf>,
    ) -> Option<Self> {
        if let Some(dir) = override_dir {
            return dir.join("_sde.jsonl").is_file().then(|| Self::open(dir));
        }
        let mut here = current_dir()?;
        loop {
            let cache = here.join(".cache").join("sde");
            if let Ok(entries) = std::fs::read_dir(&cache) {
                let mut found: Vec<PathBuf> = entries
                    .filter_map(Result::ok)
                    .map(|e| e.path())
                    .filter(|p| p.join("_sde.jsonl").is_file())
                    .collect();
                found.sort();
                if let Some(dir) = found.pop() {
                    return Some(Self::open(dir));
                }
            }
            if !here.pop() {
                return None;
            }
        }
    }

    pub fn dir(&self) -> &Path {
        &self.dir
    }

    fn table_path(&self, table: &str) -> PathBuf {
        #[cfg(test)]
        {
            *self.reads.lock().unwrap().entry(table.to_owned()).or_default() += 1;
        }
        self.dir.join(format!("{table}.jsonl"))
    }

    #[cfg(test)]
    pub(crate) fn read_count(&self, table: &str) -> usize {
        self.reads.lock().unwrap().get(table).copied().unwrap_or_default()
    }

    /// Calls `f(key, record)` for every record of `table` whose line contains `needle` (a cheap filter before parsing; `None`
    /// reads every record).
    pub fn scan(
        &self,
        table: &str,
        needle: Option<&str>,
        f: impl FnMut(i64, &Value),
    ) -> Result<(), SdeError> {
        self.scan_matching(table, |line| needle.is_none_or(|n| line.contains(n)), f)
    }

    pub(crate) fn scan_matching(
        &self,
        table: &str,
        matches: impl Fn(&str) -> bool,
        mut f: impl FnMut(i64, &Value),
    ) -> Result<(), SdeError> {
        let path = self.table_path(table);
        let file = std::fs::File::open(&path).map_err(|e| SdeError::Read(JsonlError::Io(e)))?;
        use std::io::{BufRead, BufReader};
        let mut reader = BufReader::with_capacity(64 * 1024, file);
        let mut line = String::new();
        let mut line_number = 0;
        loop {
            if line.capacity() > 64 * 1024 {
                line = String::new();
            } else {
                line.clear();
            }
            if reader.read_line(&mut line).map_err(|e| SdeError::Read(JsonlError::Io(e)))? == 0 {
                break;
            }
            line_number += 1;
            let text =
                line.strip_suffix('\n').map_or(line.as_str(), |line| line.strip_suffix('\r').unwrap_or(line));
            if text.trim().is_empty() || !matches(text) {
                continue;
            }
            let record: Value = serde_json::from_str(text)
                .map_err(|source| SdeError::Read(JsonlError::Json { line: line_number, source }))?;
            let Some(key) = record.get("_key").and_then(Value::as_i64) else {
                return Err(SdeError::Read(JsonlError::MissingKey { line: line_number }));
            };
            f(key, &record);
        }
        Ok(())
    }

    /// Visit rows with integer keys, ignoring other keys as in `table`.
    pub(crate) fn for_each_keyed(
        &self,
        table: &str,
        mut visit: impl FnMut(i64, Value),
    ) -> Result<(), SdeError> {
        let path = self.table_path(table);
        for_each_record::<SdeError>(&path, |_, record| {
            if let Some(key) = record.get("_key").and_then(Value::as_i64) {
                visit(key, record);
            }
            Ok(())
        })?;
        Ok(())
    }

    /// Every record of a table by key.
    pub fn table(&self, table: &str) -> Result<HashMap<i64, Value>, SdeError> {
        let mut all = HashMap::new();
        self.for_each_keyed(table, |key, record| {
            all.insert(key, record);
        })?;
        Ok(all)
    }
}

/// The English text of a localized name (`{"en": ..}`).
pub fn english(name: &Value) -> String {
    name.get("en").and_then(Value::as_str).unwrap_or_default().to_string()
}

pub fn i(record: &Value, field: &str) -> Option<i64> {
    record.get(field).and_then(Value::as_i64)
}

pub fn f(record: &Value, field: &str) -> Option<f64> {
    record.get(field).and_then(Value::as_f64)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn locate_ignores_directory_markers_and_preserves_override_precedence() {
        struct Scratch(PathBuf);
        impl Drop for Scratch {
            fn drop(&mut self) {
                let _ = std::fs::remove_dir_all(&self.0);
            }
        }
        let root = Scratch(std::env::temp_dir().join(format!(
            "eve-space-sde-locate-{}-{}",
            std::process::id(),
            std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap().as_nanos()
        )));
        let cache = root.0.join(".cache/sde");
        let valid = cache.join("build-1");
        let invalid = cache.join("build-2");
        let nested = root.0.join("nested");
        std::fs::create_dir_all(&valid).unwrap();
        std::fs::write(valid.join("_sde.jsonl"), b"{}\n").unwrap();
        std::fs::create_dir_all(invalid.join("_sde.jsonl")).unwrap();
        std::fs::create_dir_all(nested.join(".cache/sde/build-3/_sde.jsonl")).unwrap();

        assert_eq!(Sde::locate_with(None, || Some(root.0.clone())).unwrap().dir(), valid);
        assert!(Sde::locate_with(Some(invalid), || panic!("explicit override must not search")).is_none());
        assert_eq!(Sde::locate_with(Some(valid.clone()), || None).unwrap().dir(), valid);
        assert_eq!(Sde::locate_with(None, || Some(nested)).unwrap().dir(), valid);
    }

    #[test]
    fn dir_is_the_directory_the_data_was_opened_at() {
        let sde = Sde::open("/data/sde/build-1");
        assert_eq!(sde.dir(), Path::new("/data/sde/build-1"));
        assert_eq!(sde.clone().dir(), Path::new("/data/sde/build-1"));
    }

    #[test]
    fn scan_preserves_filter_order_line_endings_and_errors() {
        let dir = std::env::temp_dir().join(format!("eve-space-scan-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("records.jsonl");
        let big = "界".repeat(32_000);
        std::fs::write(&path, format!(
            " \r\nnot json\n{{\"_key\":9,\"name\":\"match{big}\"}}\r\n{{\"_key\":2,\"name\":\"match\"}}\n{{\"_key\":8,\"name\":\"match\"}}\r"
        )).unwrap();
        let sde = Sde::open(&dir);
        let mut seen = Vec::new();
        sde.scan_matching(
            "records",
            |line| line.contains("match") && (line.ends_with('\r') == line.contains("\"_key\":8")),
            |key, record| seen.push((key, record["name"].as_str().unwrap().len())),
        )
        .unwrap();
        assert_eq!(seen, [(9, big.len() + 5), (2, 5), (8, 5)]);
        assert!(matches!(
            sde.scan("records", None, |_, _| {}),
            Err(SdeError::Read(JsonlError::Json { line: 2, .. }))
        ));
        std::fs::write(&path, " \r\nignored\n{\"_key\":\"match\"}\n").unwrap();
        assert!(matches!(
            sde.scan("records", Some("match"), |_, _| {}),
            Err(SdeError::Read(JsonlError::MissingKey { line: 3 }))
        ));
        std::fs::write(&path, b"ignored\n\xff\n").unwrap();
        assert!(matches!(sde.scan("records", Some("match"), |_, _| {}),
            Err(SdeError::Read(JsonlError::Io(error))) if error.kind() == std::io::ErrorKind::InvalidData));
        std::fs::remove_file(path).unwrap();
        std::fs::remove_dir(dir).unwrap();
    }
}
