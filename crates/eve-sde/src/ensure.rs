//! First-start provisioning: have the SDE in PostgreSQL, fetching it if it is not.
//!
//! [`ensure_loaded`] is what a server calls at start-up. If `sde."_build"` already
//! names the wanted build it does nothing (no network, no disk); otherwise it
//! gets the build extracted ([`fetch::ensure_extracted`]), checks it really is
//! that build, and loads it in one transaction.

use postgres::Client;

use crate::fetch::{self, FetchError, FetchOptions, Origin};
use crate::jsonl::JsonlError;
use crate::load::{self, DEFAULT_SCHEMA, LoadError};
use crate::manifest::{self, SdeManifest};

/// The schema of the mission build (`sde/lock.json`, `missionPinned`), next to the default `sde`.
pub const MISSION_SCHEMA: &str = "sde_mission";

/// The tables the server reads from the mission build. The rest of that build is not loaded.
pub const MISSION_TABLES: &[&str] = &[
    "missions",
    "epicArcs",
    "categories",
    "groups",
    "types",
    "skinrComponentPointValues",
    "skinrComponents",
    "skinrSlotConfigurations",
    "skinrSlots",
    "skinrTierThresholds",
];

#[derive(Debug)]
pub enum EnsureError {
    Fetch(FetchError),
    Manifest(JsonlError),
    Load(LoadError),
    Postgres(postgres::Error),
    /// The requested build is out of range, or the archive holds another build than the one asked for.
    BuildMismatch {
        wanted: u64,
        found: Option<i64>,
    },
}

impl std::fmt::Display for EnsureError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::Fetch(error) => write!(f, "{error}"),
            Self::Manifest(error) => write!(f, "{error}"),
            Self::Load(error) => write!(f, "{error}"),
            Self::Postgres(error) => write!(f, "postgres: {error}"),
            Self::BuildMismatch { wanted, .. } if i64::try_from(*wanted).is_err() => {
                write!(f, "asked for build {wanted}, which is outside the signed 64-bit build range")
            }
            Self::BuildMismatch { wanted, found } => {
                write!(f, "asked for build {wanted} but the archive is build {found:?}")
            }
        }
    }
}

impl std::error::Error for EnsureError {}

impl From<FetchError> for EnsureError {
    fn from(error: FetchError) -> Self {
        Self::Fetch(error)
    }
}
impl From<JsonlError> for EnsureError {
    fn from(error: JsonlError) -> Self {
        Self::Manifest(error)
    }
}
impl From<LoadError> for EnsureError {
    fn from(error: LoadError) -> Self {
        Self::Load(error)
    }
}
impl From<postgres::Error> for EnsureError {
    fn from(error: postgres::Error) -> Self {
        Self::Postgres(error)
    }
}

fn wanted_build(build: u64) -> Result<i64, EnsureError> {
    i64::try_from(build).map_err(|_| EnsureError::BuildMismatch { wanted: build, found: None })
}

/// What [`ensure_loaded`] did.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Outcome {
    /// The database already held the build; nothing was fetched or loaded.
    AlreadyLoaded,
    Loaded {
        origin: Origin,
        tables: usize,
        records: u64,
    },
}

/// The build number recorded in `<schema>._build`, if a build has been loaded.
pub fn loaded_build(client: &mut Client, schema: &str) -> Result<Option<i64>, postgres::Error> {
    assert!(manifest::is_valid_table_name(schema), "invalid schema name {schema:?}");
    let exists: bool =
        client.query_one("SELECT to_regclass($1) IS NOT NULL", &[&format!("{schema}._build")])?.get(0);
    if !exists {
        return Ok(None);
    }
    let row = client.query_opt(&format!("SELECT build_number FROM {schema}._build"), &[])?;
    Ok(row.and_then(|row| row.get::<_, Option<i64>>(0)))
}

/// The tables a schema holds, from its `_build` record (empty when nothing is loaded).
pub fn loaded_tables(client: &mut Client, schema: &str) -> Result<Vec<String>, postgres::Error> {
    assert!(manifest::is_valid_table_name(schema), "invalid schema name {schema:?}");
    let exists: bool =
        client.query_one("SELECT to_regclass($1) IS NOT NULL", &[&format!("{schema}._build")])?.get(0);
    if !exists {
        return Ok(Vec::new());
    }
    let rows = client.query(&format!("SELECT jsonb_object_keys(tables) FROM {schema}._build"), &[])?;
    Ok(rows.iter().map(|row| row.get::<_, String>(0)).collect())
}

/// [`ensure_loaded_into`] the mission build, with [`MISSION_TABLES`], into [`MISSION_SCHEMA`].
pub fn ensure_missions(client: &mut Client, options: &FetchOptions) -> Result<Outcome, EnsureError> {
    ensure_tables_into(client, options, MISSION_SCHEMA, MISSION_TABLES)
}

/// Load `tables` of the build into `schema` and remove the temporary subset extract.
///
/// A complete extract of this build is reused when present. Otherwise, the archive is fetched (or read from
/// `options.archive`), and only the `_sde.jsonl` and the named tables are extracted to a
/// scratch directory, those tables are loaded in one transaction, and then the scratch directory and the downloaded
/// archive are removed, whatever the outcome. The full extract is shared with the simulator and is left intact.
/// A local archive given by `options.archive` is never removed. `keep_archive` keeps the downloaded archive.
/// The lock file keeps the hash, so a later run can fetch and verify the build again. The schema counts as
/// holding the build only when it holds every one of `tables`; otherwise the build is fetched and loaded again.
pub fn ensure_tables_into(
    client: &mut Client,
    options: &FetchOptions,
    schema: &str,
    tables: &[&str],
) -> Result<Outcome, EnsureError> {
    let wanted = wanted_build(options.build)?;
    if loaded_build(client, schema)? == Some(wanted) {
        let loaded = loaded_tables(client, schema)?;
        if tables.iter().all(|table| loaded.iter().any(|name| name == table)) {
            load::ensure_lookup_indexes(client, schema)?;
            return Ok(Outcome::AlreadyLoaded);
        }
    }
    let name = fetch::archive_name(options.build);
    let complete = options.cache_dir.join(&name);
    if complete.join(".complete").is_file() {
        let outcome = load_subset(client, options, schema, tables, &complete, Origin::Cached)?;
        load::ensure_lookup_indexes(client, schema)?;
        return Ok(outcome);
    }
    let scratch = options.cache_dir.join(format!("{name}.tables"));
    let result = load_from_archive(client, options, schema, tables, &scratch);
    discard(options, &name, &scratch);
    if result.is_ok() {
        load::ensure_lookup_indexes(client, schema)?;
    }
    result
}

fn load_from_archive(
    client: &mut Client,
    options: &FetchOptions,
    schema: &str,
    tables: &[&str],
    scratch: &std::path::Path,
) -> Result<Outcome, EnsureError> {
    let (archive, origin) = fetch::fetch_archive(options)?;
    fetch::extract_tables(&archive, scratch, tables)?;
    load_subset(client, options, schema, tables, scratch, origin)
}

fn load_subset(
    client: &mut Client,
    options: &FetchOptions,
    schema: &str,
    tables: &[&str],
    dir: &std::path::Path,
    origin: Origin,
) -> Result<Outcome, EnsureError> {
    let wanted = wanted_build(options.build)?;
    let manifest = SdeManifest::read(dir)?;
    if manifest.build_number != Some(wanted) {
        return Err(EnsureError::BuildMismatch { wanted: options.build, found: manifest.build_number });
    }
    let report = load::load_tables_into(client, &manifest, schema, tables)?;
    let records = report.tables.iter().map(|(_, count)| count).sum();
    Ok(Outcome::Loaded { origin, tables: report.tables.len(), records })
}

/// Remove the subset extract and, unless requested otherwise, the cached archive.
fn discard(options: &FetchOptions, name: &str, scratch: &std::path::Path) {
    let _ = std::fs::remove_dir_all(scratch);
    if options.archive.is_none() && !options.keep_archive {
        let _ = std::fs::remove_file(options.cache_dir.join(format!("{name}.zip")));
    }
}

/// [`ensure_loaded_into`] the default schema (`sde`).
pub fn ensure_loaded(client: &mut Client, options: &FetchOptions) -> Result<Outcome, EnsureError> {
    ensure_loaded_into(client, options, DEFAULT_SCHEMA)
}

/// Load `options.build` into `schema` unless `schema` already holds it.
pub fn ensure_loaded_into(
    client: &mut Client,
    options: &FetchOptions,
    schema: &str,
) -> Result<Outcome, EnsureError> {
    let wanted = wanted_build(options.build)?;
    if loaded_build(client, schema)? == Some(wanted) {
        load::ensure_lookup_indexes(client, schema)?;
        return Ok(Outcome::AlreadyLoaded);
    }
    let extracted = fetch::ensure_extracted(options)?;
    let manifest = SdeManifest::read(&extracted.dir)?;
    if manifest.build_number != Some(wanted) {
        return Err(EnsureError::BuildMismatch { wanted: options.build, found: manifest.build_number });
    }
    let report = load::load_into(client, &manifest, schema)?;
    load::ensure_lookup_indexes(client, schema)?;
    let records = report.tables.iter().map(|(_, count)| count).sum();
    Ok(Outcome::Loaded { origin: extracted.origin, tables: report.tables.len(), records })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn wanted_build_preserves_the_signed_range() {
        for value in [0, 1, i64::MAX as u64] {
            assert_eq!(wanted_build(value).unwrap(), value as i64);
        }
    }

    #[test]
    fn wanted_build_rejects_unrepresentable_ids_before_comparison() {
        for value in [i64::MAX as u64 + 1, u64::MAX] {
            let error = wanted_build(value).unwrap_err();
            assert!(matches!(&error, EnsureError::BuildMismatch { wanted, found: None } if *wanted == value));
            assert!(error.to_string().contains("outside the signed 64-bit build range"));
        }
    }
}
