//! Loading an SDE directory into PostgreSQL.
//!
//! Every file becomes `sde."<table>"(ord bigint, key text primary key, doc jsonb)`:
//! `ord` is the record's position in the file, `key` its `_key` as text and
//! `doc` the whole record. A build is loaded in one transaction, replacing the
//! tables of the previous load, and recorded in `sde."_build"`.

use std::collections::HashSet;
use std::fmt::Write as _;
use std::io::Write;

use postgres::Client;
use serde_json::Value;

use crate::borrowed_json::BorrowedValue;
use crate::jsonl::{self, JsonlError};
use crate::manifest::{SdeFile, SdeManifest};

#[derive(Debug)]
pub enum LoadError {
    Jsonl(JsonlError),
    Postgres(postgres::Error),
    Io(std::io::Error),
    /// A file has two records with the same `_key`.
    DuplicateKey {
        table: String,
        key: String,
    },
    /// A table asked for by [`load_tables_into`] is not in the archive.
    MissingTable {
        table: String,
    },
}

impl std::fmt::Display for LoadError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::Jsonl(error) => write!(f, "{error}"),
            Self::Postgres(error) => write!(f, "postgres: {error}"),
            Self::Io(error) => write!(f, "{error}"),
            Self::DuplicateKey { table, key } => write!(f, "{table}: duplicate _key {key}"),
            Self::MissingTable { table } => write!(f, "{table}: the archive has no such table"),
        }
    }
}

impl std::error::Error for LoadError {}

impl From<JsonlError> for LoadError {
    fn from(error: JsonlError) -> Self {
        Self::Jsonl(error)
    }
}
impl From<postgres::Error> for LoadError {
    fn from(error: postgres::Error) -> Self {
        Self::Postgres(error)
    }
}
impl From<std::io::Error> for LoadError {
    fn from(error: std::io::Error) -> Self {
        Self::Io(error)
    }
}

/// What a load did, per table.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct LoadReport {
    pub build_number: Option<i64>,
    pub tables: Vec<(String, u64)>,
}

#[derive(Default)]
struct SeenKeys {
    integers: HashSet<i64>,
    text: HashSet<Box<str>>,
}

impl SeenKeys {
    fn insert(&mut self, key: impl AsRef<str> + Into<Box<str>>) -> bool {
        // Only canonical signed decimal spellings map to integers. All other
        // keys retain their distinct text identity, including leading zeroes.
        let text = key.as_ref();
        match text.as_bytes() {
            [b'0'] | [b'1'..=b'9', ..] | [b'-', b'1'..=b'9', ..] => {
                if let Ok(number) = text.parse::<i64>() {
                    return self.integers.insert(number);
                }
            }
            _ => {}
        }
        self.text.insert(key.into())
    }

    fn append_key(&mut self, key: CopyKey<'_>, out: &mut String) -> bool {
        match key {
            CopyKey::Number(number) => {
                if let Some(integer) = number.as_i64() {
                    write!(out, "{integer}").expect("writing to String cannot fail");
                    self.integers.insert(integer)
                } else {
                    let text = number.to_string();
                    copy_escape(&text, out);
                    self.insert(text)
                }
            }
            CopyKey::String(text) => {
                copy_escape(text, out);
                self.insert(text)
            }
        }
    }
}

#[derive(Clone, Copy)]
enum CopyKey<'a> {
    Number(&'a serde_json::Number),
    String(&'a str),
}

impl<'a> CopyKey<'a> {
    fn from_value(value: &'a Value) -> Option<Self> {
        match value {
            Value::Number(number) => Some(Self::Number(number)),
            Value::String(text) => Some(Self::String(text)),
            _ => None,
        }
    }

    fn from_borrowed(value: &'a BorrowedValue<'_>) -> Option<Self> {
        match value {
            BorrowedValue::Number(number) => Some(Self::Number(number)),
            BorrowedValue::String(text) => Some(Self::String(text)),
            _ => None,
        }
    }

    fn to_text(self) -> String {
        match self {
            Self::Number(number) => number.to_string(),
            Self::String(text) => text.to_owned(),
        }
    }
}

#[cfg(test)]
mod seen_key_tests {
    use super::*;

    #[test]
    fn integer_key_index_preserves_exact_text_identity() {
        let keys = [
            "0",
            "-0",
            "+0",
            "00",
            "-00",
            "1",
            "01",
            "+1",
            "-1",
            "-01",
            "1.0",
            "1e0",
            "9223372036854775807",
            "9223372036854775808",
            "-9223372036854775808",
            "-9223372036854775809",
            "",
            " 1",
            "1 ",
            "1_000",
            "１",
            "界",
            "0.0",
            "-0.0",
        ];
        let mut reference = HashSet::new();
        let mut seen = SeenKeys::default();
        for key in keys.into_iter().chain(keys.into_iter().rev()) {
            assert_eq!(seen.insert(key.to_owned()), reference.insert(key.to_owned()), "{key:?}");
        }
        assert_eq!(seen.integers.len(), 5);
        assert_eq!(seen.text.len() + seen.integers.len(), reference.len());
        for value in -10_000..10_000 {
            let key = value.to_string();
            assert_eq!(seen.insert(key.clone()), reference.insert(key));
        }
        for value in -10_000..10_000 {
            let key = format!("{value:06}");
            assert_eq!(seen.insert(key.clone()), reference.insert(key));
        }
        for json in [r#"{"_key":1}"#, r#"{"_key":"1"}"#, r#"{"_key":1.0}"#, r#"{"_key":"1.0"}"#] {
            let record: Value = serde_json::from_str(json).unwrap();
            let key = jsonl::key_of(&record).unwrap();
            assert_eq!(seen.insert(key.clone()), reference.insert(key));
        }
        assert_eq!(seen.text.len() + seen.integers.len(), reference.len());
    }

    #[test]
    fn appended_keys_match_the_previous_text_representation_and_duplicates() {
        let representations = [
            "0",
            "-0",
            "1",
            "-1",
            "1.0",
            "1e0",
            "-0.0",
            "1.234567892345e-20",
            "9223372036854775807",
            "-9223372036854775808",
            "9223372036854775808",
            "18446744073709551615",
            "\"1\"",
            "\"01\"",
            "\"-0\"",
            "\"+1\"",
            "\"1.0\"",
            "\"9223372036854775808\"",
            "\"-9223372036854775808\"",
            "\"\"",
            r#""界🚀\t\r\n\\""#,
            "null",
            "true",
            "[]",
            "{}",
        ];
        let mut previous = HashSet::new();
        let mut seen = SeenKeys::default();
        for representation in representations.into_iter().chain(representations.into_iter().rev()) {
            let record: Value = serde_json::from_str(&format!(r#"{{"_key":{representation}}}"#)).unwrap();
            let mut out = String::from("17\t");
            let mut reference = out.clone();
            let expected = jsonl::key_of(&record).map(|key| {
                copy_escape(&key, &mut reference);
                previous.insert(key)
            });
            assert_eq!(
                CopyKey::from_value(&record["_key"]).map(|key| seen.append_key(key, &mut out)),
                expected,
                "{representation}"
            );
            assert_eq!(out, reference, "{representation}");
        }
        for number in -10_000..10_000 {
            let record = serde_json::json!({"_key": number});
            let mut out = String::new();
            let key = jsonl::key_of(&record).unwrap();
            assert_eq!(
                CopyKey::from_value(&record["_key"]).map(|key| seen.append_key(key, &mut out)),
                Some(previous.insert(key.clone()))
            );
            assert_eq!(out, key);
        }
    }
}

/// Escape `text` for a field of PostgreSQL's COPY text format.
pub fn copy_escape(text: &str, out: &mut String) {
    let mut start = 0;
    for (index, byte) in text.bytes().enumerate() {
        let escaped = match byte {
            b'\\' => "\\\\",
            b'\t' => "\\t",
            b'\n' => "\\n",
            b'\r' => "\\r",
            _ => continue,
        };
        out.push_str(&text[start..index]);
        out.push_str(escaped);
        start = index + 1;
    }
    out.push_str(&text[start..]);
}

fn copy_json_record(record: &impl serde::Serialize, scratch: &mut Vec<u8>, out: &mut String) {
    if scratch.capacity() > 64 * 1024 {
        *scratch = Vec::new();
    } else {
        scratch.clear();
    }
    serde_json::to_writer(&mut *scratch, record).expect("serializing a JSON value into a Vec cannot fail");
    let text = std::str::from_utf8(scratch).expect("serialized JSON is UTF-8");
    copy_escape(text, out);
}

#[derive(Default)]
struct CopyRows {
    seen: SeenKeys,
    line: String,
    json: Vec<u8>,
}

impl CopyRows {
    fn write(
        &mut self,
        file: &SdeFile,
        ordinal: u64,
        key: Option<CopyKey<'_>>,
        record: &impl serde::Serialize,
        writer: &mut impl Write,
    ) -> Result<(), LoadError> {
        self.line.clear();
        write!(&mut self.line, "{ordinal}\t").expect("writing to String cannot fail");
        let key = key.ok_or(JsonlError::MissingKey { line: ordinal })?;
        if !self.seen.append_key(key, &mut self.line) {
            return Err(LoadError::DuplicateKey { table: file.table.clone(), key: key.to_text() });
        }
        self.line.push('\t');
        copy_json_record(record, &mut self.json, &mut self.line);
        self.line.push('\n');
        writer.write_all(self.line.as_bytes())?;
        Ok(())
    }
}

fn write_copy_rows(file: &SdeFile, writer: &mut impl Write) -> Result<u64, LoadError> {
    let mut rows = CopyRows::default();
    let use_borrowed = crate::borrowed_json::compatible_with_value();
    jsonl::for_each_line::<LoadError>(&file.path, |ordinal, text| {
        if use_borrowed && let Ok(record) = serde_json::from_str::<BorrowedValue>(text) {
            let key = record.get("_key").and_then(CopyKey::from_borrowed);
            return rows.write(file, ordinal, key, &record, writer);
        }
        // Preserve the owned Value contract when serde_json features differ,
        // or when the borrowed parser cannot parse this record.
        let record: Value =
            serde_json::from_str(text).map_err(|source| JsonlError::Json { line: ordinal, source })?;
        let key = record.get("_key").and_then(CopyKey::from_value);
        rows.write(file, ordinal, key, &record, writer)
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reusable_json_record_preserves_copy_text_and_releases_large_scratch() {
        let mut scratch = Vec::new();
        let large = Value::String("界\\\n".repeat(20_000));
        let small: Value = serde_json::from_str(
            r#"{"_key":"日", "numbers":[-9223372036854775808,18446744073709551615,1.23456789123e-20],"nested":{"record":"\\\t\n\r🚀"}}"#,
        ).unwrap();
        for record in [&large, &small, &small] {
            let mut expected = String::from("prefix\t");
            let mut actual = expected.clone();
            copy_escape(&record.to_string(), &mut expected);
            copy_json_record(record, &mut scratch, &mut actual);
            assert_eq!(actual, expected);
        }
        assert!(scratch.capacity() <= 64 * 1024);
    }
}

fn quote_ident(name: &str) -> String {
    // Table names were validated as [A-Za-z0-9_]+, so quoting cannot be escaped.
    format!("\"{name}\"")
}

/// The schema the tables go to unless told otherwise.
pub const DEFAULT_SCHEMA: &str = "sde";

/// Load every table of `manifest` into schema `sde` in one transaction.
pub fn load(client: &mut Client, manifest: &SdeManifest) -> Result<LoadReport, LoadError> {
    load_into(client, manifest, DEFAULT_SCHEMA)
}

/// [`load`] into a schema of your choosing (letters, digits and underscores).
pub fn load_into(client: &mut Client, manifest: &SdeManifest, schema: &str) -> Result<LoadReport, LoadError> {
    load_selected(client, manifest, schema, None)
}

pub fn ensure_lookup_indexes(client: &mut Client, schema: &str) -> Result<(), LoadError> {
    assert!(crate::manifest::is_valid_table_name(schema), "invalid schema name {schema:?}");
    let mut tx = client.transaction()?;
    tx.query_one("SELECT pg_advisory_xact_lock(hashtext($1)::bigint)", &[&schema])?;

    let types_name = format!("{schema}.types");
    let types_exist: bool = tx.query_one("SELECT to_regclass($1) IS NOT NULL", &[&types_name])?.get(0);
    if types_exist {
        tx.batch_execute(&format!(
            "CREATE INDEX IF NOT EXISTS types_group_id_idx ON {schema}.types (((doc->>'groupID')::bigint)) WHERE jsonb_typeof(doc->'groupID') = 'number'"
        ))?;
    }

    let type_dogma_name = format!("{schema}.\"typeDogma\"");
    let type_dogma_exist: bool =
        tx.query_one("SELECT to_regclass($1) IS NOT NULL", &[&type_dogma_name])?.get(0);
    if type_dogma_exist {
        tx.batch_execute(&format!(
            "CREATE INDEX IF NOT EXISTS type_dogma_doc_gin_idx ON {schema}.\"typeDogma\" USING gin (doc jsonb_path_ops)"
        ))?;
    }

    tx.commit()?;
    Ok(())
}

/// [`load_into`] for the tables named in `tables` only. A name the archive does not hold is an
/// error and nothing is loaded. The `_build` record lists only the tables loaded.
pub fn load_tables_into(
    client: &mut Client,
    manifest: &SdeManifest,
    schema: &str,
    tables: &[&str],
) -> Result<LoadReport, LoadError> {
    load_selected(client, manifest, schema, Some(tables))
}

fn load_selected(
    client: &mut Client,
    manifest: &SdeManifest,
    schema: &str,
    only: Option<&[&str]>,
) -> Result<LoadReport, LoadError> {
    assert!(crate::manifest::is_valid_table_name(schema), "invalid schema name {schema:?}");
    let files: Vec<&SdeFile> = match only {
        None => manifest.files.iter().collect(),
        Some(wanted) => {
            for table in wanted {
                if !manifest.files.iter().any(|file| file.table == *table) {
                    return Err(LoadError::MissingTable { table: (*table).to_owned() });
                }
            }
            manifest.files.iter().filter(|file| wanted.contains(&file.table.as_str())).collect()
        }
    };
    let mut tx = client.transaction()?;
    tx.batch_execute(&format!("CREATE SCHEMA IF NOT EXISTS {schema}"))?;
    let mut tables = Vec::new();

    for file in files {
        let table = quote_ident(&file.table);
        tx.batch_execute(&format!(
            "DROP TABLE IF EXISTS {schema}.{table}; \
             CREATE TABLE {schema}.{table} (ord bigint NOT NULL, key text NOT NULL PRIMARY KEY, doc jsonb NOT NULL)"
        ))?;

        let mut writer = tx.copy_in(&format!("COPY {schema}.{table} (ord, key, doc) FROM STDIN"))?;
        let count = write_copy_rows(file, &mut writer)?;
        writer.finish()?;
        tables.push((file.table.clone(), count));
    }

    tx.batch_execute(&format!(
        "CREATE TABLE IF NOT EXISTS {schema}._build (\
           id boolean PRIMARY KEY DEFAULT true CHECK (id), \
           build_number bigint, release_date text, loaded_at timestamptz NOT NULL DEFAULT now(), tables jsonb NOT NULL)"
    ))?;
    let listing = Value::Object(tables.iter().map(|(t, n)| (t.clone(), Value::from(*n))).collect());
    tx.execute(
        &format!(
            "INSERT INTO {schema}._build (id, build_number, release_date, tables) VALUES (true, $1, $2, $3) \
             ON CONFLICT (id) DO UPDATE SET build_number = $1, release_date = $2, loaded_at = now(), tables = $3"
        ),
        &[&manifest.build_number, &manifest.release_date, &listing],
    )?;
    tx.commit()?;
    Ok(LoadReport { build_number: manifest.build_number, tables })
}

/// Compare each file's record count with its table's. Returns the mismatches
/// as `(table, in_file, in_database)`.
pub fn verify(client: &mut Client, manifest: &SdeManifest) -> Result<Vec<(String, u64, i64)>, LoadError> {
    verify_in(client, manifest, DEFAULT_SCHEMA)
}

/// [`verify`] for tables loaded with [`load_into`].
pub fn verify_in(
    client: &mut Client,
    manifest: &SdeManifest,
    schema: &str,
) -> Result<Vec<(String, u64, i64)>, LoadError> {
    assert!(crate::manifest::is_valid_table_name(schema), "invalid schema name {schema:?}");
    let mut mismatches = Vec::new();
    for file in &manifest.files {
        let in_file = jsonl::count_valid_records(&file.path)?;
        let row =
            client.query_one(&format!("SELECT count(*) FROM {schema}.{}", quote_ident(&file.table)), &[])?;
        let in_database: i64 = row.get(0);
        if in_file as i64 != in_database {
            mismatches.push((file.table.clone(), in_file, in_database));
        }
    }
    Ok(mismatches)
}

#[cfg(test)]
mod borrowed_copy_tests {
    use super::*;
    use std::borrow::Cow;
    use std::fs;
    use std::sync::atomic::{AtomicUsize, Ordering};

    static SERIAL: AtomicUsize = AtomicUsize::new(0);

    // The original owned Value and text-key COPY path is an independent
    // reference, including the exact formatting of duplicate-key errors.
    fn reference_copy(file: &SdeFile, writer: &mut impl Write) -> Result<u64, LoadError> {
        let mut seen = HashSet::new();
        let mut line = String::new();
        jsonl::for_each_record::<LoadError>(&file.path, |ordinal, record| {
            let key = jsonl::key_of(&record).ok_or(JsonlError::MissingKey { line: ordinal })?;
            if !seen.insert(key.clone()) {
                return Err(LoadError::DuplicateKey { table: file.table.clone(), key });
            }
            line.clear();
            write!(&mut line, "{ordinal}\t").expect("writing to String cannot fail");
            copy_escape(&key, &mut line);
            line.push('\t');
            copy_escape(&record.to_string(), &mut line);
            line.push('\n');
            writer.write_all(line.as_bytes())?;
            Ok(())
        })
    }

    fn compare_copy(data: &[u8]) {
        let path = std::env::temp_dir().join(format!(
            "eve-sde-borrowed-{}-{}.jsonl",
            std::process::id(),
            SERIAL.fetch_add(1, Ordering::Relaxed)
        ));
        fs::write(&path, data).unwrap();
        let file = SdeFile { table: "test".into(), path: path.clone() };
        let mut expected = Vec::new();
        let mut actual = Vec::new();
        let x = reference_copy(&file, &mut expected).map_err(|e| e.to_string());
        let y = write_copy_rows(&file, &mut actual).map_err(|e| e.to_string());
        fs::remove_file(&path).unwrap();
        let input = String::from_utf8_lossy(&data[..data.len().min(512)]);
        assert_eq!(x, y, "input {input:?}");
        assert_eq!(expected, actual, "input {input:?}");
    }

    #[test]
    fn key_and_value_borrowing_and_escape_owned() {
        assert!(crate::borrowed_json::compatible_with_value());
        let tree: BorrowedValue = serde_json::from_str(
            r#"{"plain":"hello","a\u0062":"\uD83D\uDE80","nested":{"same":1,"same":2}}"#,
        )
        .unwrap();
        let BorrowedValue::Object(map) = tree else { panic!() };
        assert!(matches!(
            map.get_key_value("plain"),
            Some((Cow::Borrowed(_), BorrowedValue::String(Cow::Borrowed(_))))
        ));
        assert!(matches!(
            map.get_key_value("ab"),
            Some((Cow::Owned(_), BorrowedValue::String(Cow::Owned(_))))
        ));
        assert!(matches!(
            map.get("nested").and_then(|v| v.get("same")),
            Some(BorrowedValue::Number(n)) if n.as_i64() == Some(2)
        ));
    }

    #[test]
    fn exact_nested_key_order_duplicate_and_escapes() {
        compare_copy(
            r#"{"z":0,"_key":"01","a":{"z":1,"B":false,"z":2,"a":{}}}
{"_key":7,"_key":"other","value":[1,0.0,-0.0,1e-38,"\ud83d\ude80","\uD83D\uDE80","a\t\n\r\\\""]}
{"_key":1,"x":{"\u0061":true,"a":false,"界":"🚀"}}
{"_key":"7","v":18446744073709551615}"#
                .as_bytes(),
        );
        compare_copy(b"\r\n{\"_key\":1,\"_key\":2}\r\n\r\n{\"_key\":\"2\"}\n");
        compare_copy(
            br#"{"_key":100,"_key":"x"}
{"_key":"\u0078"}"#,
        );
        compare_copy(
            br#"{"_key":1.0}
{"_key":"1.0"}"#,
        );
        compare_copy(br#"{"_key":"1","_key":null}"#);
        compare_copy(
            br#"{"_key":""}
{"_key":"+1"}
{"_key":1}
{"_key":-0.0}
{"_key":"0"}"#,
        );
    }

    #[test]
    fn numbers_recursion_and_errors_match() {
        let nums = [
            "0",
            "-0",
            "1",
            "1.0",
            "-0.0",
            "3.1415926535897932384626",
            "1e-500",
            "1e308",
            "1e309",
            "-1e309",
            "9223372036854775807",
            "9223372036854775808",
            "-9223372036854775808",
            "-9223372036854775809",
            "18446744073709551615",
            "18446744073709551616",
            "-18446744073709551616",
            "5e-324",
            "1.0000000000000002",
            "1.7976931348623157e308",
            "0.10000000000000001",
            "01",
            "1.",
            "1e",
            "NaN",
        ];
        for n in nums {
            let text = format!("{{\"_key\":{n},\"nested\":[{{\"v\":{n}}}]}}");
            compare_copy(text.as_bytes());
        }
        for d in 118..137 {
            let s = format!("{{\"_key\":1,\"x\":{}0{}}}", "[".repeat(d), "]".repeat(d));
            compare_copy(s.as_bytes());
            let s = format!("{{\"_key\":1,\"x\":{}0{}}}", "{\"x\":".repeat(d), "}".repeat(d));
            compare_copy(s.as_bytes());
        }
        for invalid in [
            r#"{"_key":1,"x":"\uD800"}"#,
            r#"{"_key":1,"x":"\uDC00"}"#,
            r#"{"_key":1,"x":"\q"}"#,
            r#"{"_key":1,"x":"\uZZZZ"}"#,
            r#"{"_key":1,"x":2,}"#,
            r#"{"_key":1,"x":[1,]}"#,
            r#"{"_key":1} true"#,
            r#"{"_key":1,"x":}"#,
            "null",
            "[]",
            "{}",
            "false",
            "1",
            "\"x\"",
        ] {
            compare_copy(format!("{{\"_key\":7}}\r\n\n{invalid}").as_bytes());
        }
        compare_copy(b"{\"_key\":1}\n\xff");
        let large = format!("{{\"_key\":1,\"s\":\"{}界\"}}\n{{\"_key\":2}}", "x".repeat(70 * 1024));
        compare_copy(large.as_bytes());
    }

    #[test]
    fn differential_parser_text_and_value() {
        let alphabet = b"{}[]0129-+e,.:\"ntfru\\";
        let mut state = 123456789u64;
        for n in 0..5000 {
            let mut text = String::new();
            for _ in 0..n % 25 {
                state = state.wrapping_mul(6364136223846793005).wrapping_add(1);
                text.push(alphabet[(state >> 32) as usize % alphabet.len()] as char);
            }
            match (
                serde_json::from_str::<serde_json::Value>(&text),
                serde_json::from_str::<BorrowedValue>(&text),
            ) {
                (Ok(a), Ok(b)) => assert_eq!(
                    serde_json::to_string(&a).unwrap(),
                    serde_json::to_string(&b).unwrap(),
                    "{text}"
                ),
                (Err(_), Err(_)) => {}
                (a, b) => {
                    panic!("acceptance mismatch for {text}: reference {} candidate {}", a.is_ok(), b.is_ok())
                }
            }
        }
    }
}
