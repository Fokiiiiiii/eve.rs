//! The mission build: its pin and all mission and SKINR tables the server reads.
//!
//! Run the database tests with `cargo test -p eve-sde --test missions -- --ignored`.
//! Set `EVE_PG_URL` for the scratch schemas and `EVE_SDE_MISSION_DIR` to the extracted
//! mission build for the real-data test. The other tests use synthetic fixtures.

use eve_sde::ensure::{self, EnsureError, MISSION_TABLES, Outcome};
use eve_sde::fetch::{self, Expect, FetchError, Origin};
use eve_sde::load;
use eve_sde::manifest::SdeManifest;
use postgres::Client;

mod common;
use common::{Scratch, file_url, make_zip, mini_archive, names_in, options, sde_meta};

const MISSION_BUILD: u64 = 3720952;
const OTHER_BUILD: u64 = 3396210;

fn scratch_schema(name: &str) -> String {
    format!("sde_missions_{name}_{}", std::process::id())
}

fn drop_schema(client: &mut Client, schema: &str) {
    client.batch_execute(&format!("DROP SCHEMA IF EXISTS {schema} CASCADE")).unwrap();
}

fn count(client: &mut Client, schema: &str, table: &str) -> i64 {
    client.query_one(&format!("SELECT count(*) FROM {schema}.\"{table}\""), &[]).unwrap().get(0)
}

fn table_exists(client: &mut Client, schema: &str, table: &str) -> bool {
    client
        .query_one("SELECT to_regclass($1) IS NOT NULL", &[&format!("{schema}.\"{table}\"")])
        .unwrap()
        .get(0)
}

/// An archive with one tiny row in each server mission table.
fn mission_archive(path: &std::path::Path, build: u64) -> String {
    make_zip(
        path,
        &[
            ("_sde.jsonl", &sde_meta(build)),
            (
                "missions.jsonl",
                "{\"_key\":17179,\"name\":{\"en\":\"Fixture A\"}}\n{\"_key\":17180,\"name\":{\"en\":\"Fixture B\"}}\n",
            ),
            (
                "epicArcs.jsonl",
                "{\"_key\":132,\"missions\":[{\"_key\":17183,\"agentID\":3020234,\"nextMissions\":[17189]}]}\n",
            ),
            ("categories.jsonl", "{\"_key\":6}\n"),
            ("groups.jsonl", "{\"_key\":25,\"categoryID\":6}\n"),
            ("types.jsonl", "{\"_key\":587,\"groupID\":25}\n"),
            ("skinrComponentPointValues.jsonl", "{\"_key\":1}\n"),
            ("skinrComponents.jsonl", "{\"_key\":1}\n"),
            ("skinrSlotConfigurations.jsonl", "{\"_key\":1}\n"),
            ("skinrSlots.jsonl", "{\"_key\":1}\n"),
            ("skinrTierThresholds.jsonl", "{\"_key\":1}\n"),
        ],
    );
    fetch::sha256_hex(path).unwrap()
}

#[test]
fn the_mission_and_full_pins_point_to_the_same_verified_archive() {
    let mission = fetch::mission_pinned().unwrap();
    let pinned = fetch::pinned().unwrap();
    assert_eq!(mission.build, MISSION_BUILD);
    assert_eq!(pinned.build, mission.build);
    assert_eq!(
        mission.sha256.as_deref(),
        Some("67c37d1149df4bb4187edf07dc99ead3623d6daa76338afa346c8f424b892b73")
    );
    assert_eq!(pinned.sha256, mission.sha256);
    assert_eq!(mission.sources.len(), 1);
    assert_eq!(
        mission.sources[0],
        "https://developers.eveonline.com/static-data/tranquility/eve-online-static-data-3720952-jsonl.zip"
    );
    assert_eq!(pinned.sources, mission.sources);
}

#[test]
fn the_mission_tables_match_the_server_authority() {
    assert_eq!(
        MISSION_TABLES,
        &[
            "missions",
            "epicArcs",
            "categories",
            "groups",
            "types",
            "skinrComponentPointValues",
            "skinrComponents",
            "skinrSlotConfigurations",
            "skinrSlots",
            "skinrTierThresholds"
        ]
    );
    assert_eq!(ensure::MISSION_SCHEMA, "sde_mission");
}

#[test]
#[ignore = "requires EVE_PG_URL"]
fn only_the_named_tables_are_loaded_and_the_build_records_them() {
    let mut client = common::connect();
    let schema = scratch_schema("selected");
    drop_schema(&mut client, &schema);
    let scratch = Scratch::new("missions-selected");
    let archive = scratch.path("mission.zip");
    let hash = mission_archive(&archive, MISSION_BUILD);
    let mut wanted = options(&scratch, MISSION_BUILD, vec![], Expect::Sha256(hash));
    wanted.archive = Some(archive);

    let outcome = ensure::ensure_tables_into(&mut client, &wanted, &schema, MISSION_TABLES).unwrap();
    assert!(matches!(outcome, Outcome::Loaded { tables: 10, records: 11, .. }), "{outcome:?}");
    assert_eq!(count(&mut client, &schema, "missions"), 2);
    assert_eq!(count(&mut client, &schema, "epicArcs"), 1);
    assert!(table_exists(&mut client, &schema, "types"), "the server reads the mission-build type catalog");
    assert_eq!(ensure::loaded_tables(&mut client, &schema).unwrap().len(), MISSION_TABLES.len());

    let key: String = client
        .query_one(&format!("SELECT key FROM {schema}.\"missions\" ORDER BY ord LIMIT 1"), &[])
        .unwrap()
        .get(0);
    assert_eq!(key, "17179");
    drop_schema(&mut client, &schema);
}

#[test]
#[ignore = "requires EVE_PG_URL"]
fn full_and_mission_schemas_can_be_prepared_from_one_archive() {
    let mut client = common::connect();
    let full_schema = scratch_schema("full_once");
    let mission_schema = scratch_schema("mission_once");
    drop_schema(&mut client, &full_schema);
    drop_schema(&mut client, &mission_schema);
    let scratch = Scratch::new("shared-build");
    let archive = scratch.path("mission.zip");
    let hash = mission_archive(&archive, MISSION_BUILD);
    let mut wanted = options(&scratch, MISSION_BUILD, vec![], Expect::Sha256(hash));
    wanted.archive = Some(archive.clone());

    ensure::ensure_loaded_into(&mut client, &wanted, &full_schema).unwrap();
    std::fs::remove_file(archive).unwrap();
    wanted.archive = None;
    let outcome = ensure::ensure_tables_into(&mut client, &wanted, &mission_schema, MISSION_TABLES).unwrap();

    assert!(matches!(outcome, Outcome::Loaded { origin: Origin::Cached, .. }));
    assert_eq!(ensure::loaded_build(&mut client, &full_schema).unwrap(), Some(MISSION_BUILD as i64));
    assert_eq!(count(&mut client, &mission_schema, "missions"), 2);
    assert!(table_exists(&mut client, &mission_schema, "skinrSlotConfigurations"));
    drop_schema(&mut client, &mission_schema);
    drop_schema(&mut client, &full_schema);
}

#[test]
#[ignore = "requires EVE_PG_URL"]
fn a_named_table_the_archive_lacks_is_an_error_and_nothing_is_loaded() {
    let mut client = common::connect();
    let schema = scratch_schema("missing");
    drop_schema(&mut client, &schema);
    let scratch = Scratch::new("missions-missing");
    let archive = scratch.path("plain.zip");
    mini_archive(&archive, MISSION_BUILD); // has types only
    let mut wanted = options(&scratch, MISSION_BUILD, vec![], Expect::Unchecked);
    wanted.archive = Some(archive);

    let error = ensure::ensure_tables_into(&mut client, &wanted, &schema, MISSION_TABLES).unwrap_err();
    assert!(
        matches!(error, EnsureError::Fetch(FetchError::BadArchive(ref detail)) if detail.contains("missions.jsonl")),
        "{error}"
    );
    assert_eq!(ensure::loaded_build(&mut client, &schema).unwrap(), None);
    assert!(!table_exists(&mut client, &schema, "missions"));
    drop_schema(&mut client, &schema);
}

#[test]
#[ignore = "requires EVE_PG_URL"]
fn a_schema_with_only_some_of_the_tables_is_loaded_again() {
    let mut client = common::connect();
    let schema = scratch_schema("partial");
    drop_schema(&mut client, &schema);
    let scratch = Scratch::new("missions-partial");
    let archive = scratch.path("mission.zip");
    let hash = mission_archive(&archive, MISSION_BUILD);
    let extracted = scratch.path("extracted");
    fetch::extract(&archive, &extracted).unwrap();
    let manifest = SdeManifest::read(&extracted).unwrap();
    load::load_tables_into(&mut client, &manifest, &schema, &["missions"]).unwrap();
    assert_eq!(ensure::loaded_build(&mut client, &schema).unwrap(), Some(MISSION_BUILD as i64));
    assert_eq!(ensure::loaded_tables(&mut client, &schema).unwrap(), vec!["missions".to_owned()]);

    let mut wanted = options(&scratch, MISSION_BUILD, vec![], Expect::Sha256(hash));
    wanted.archive = Some(archive);
    let outcome = ensure::ensure_tables_into(&mut client, &wanted, &schema, MISSION_TABLES).unwrap();
    assert!(matches!(outcome, Outcome::Loaded { tables: 10, .. }), "{outcome:?}");
    assert_eq!(ensure::loaded_tables(&mut client, &schema).unwrap().len(), MISSION_TABLES.len());

    let fresh = Scratch::new("missions-again");
    let again = options(&fresh, MISSION_BUILD, vec![file_url(&fresh.path("missing.zip"))], Expect::Unchecked);
    assert_eq!(
        ensure::ensure_tables_into(&mut client, &again, &schema, MISSION_TABLES).unwrap(),
        Outcome::AlreadyLoaded
    );
    drop_schema(&mut client, &schema);
}

#[test]
#[ignore = "requires EVE_PG_URL"]
fn the_mission_build_refuses_an_archive_of_another_build() {
    let mut client = common::connect();
    let schema = scratch_schema("mismatch");
    drop_schema(&mut client, &schema);
    let scratch = Scratch::new("missions-mismatch");
    let archive = scratch.path("wrong.zip");
    mission_archive(&archive, OTHER_BUILD);
    let mut wanted = options(&scratch, MISSION_BUILD, vec![], Expect::Unchecked);
    wanted.archive = Some(archive);
    let error = ensure::ensure_tables_into(&mut client, &wanted, &schema, MISSION_TABLES).unwrap_err();
    assert!(
        matches!(error, EnsureError::BuildMismatch { wanted: MISSION_BUILD, found: Some(build) } if build == OTHER_BUILD as i64),
        "{error}"
    );
    assert_eq!(ensure::loaded_build(&mut client, &schema).unwrap(), None);
}

#[test]
#[ignore = "requires EVE_PG_URL"]
fn a_missing_mission_archive_is_a_fetch_error_and_loads_nothing() {
    let mut client = common::connect();
    let schema = scratch_schema("unreachable");
    drop_schema(&mut client, &schema);
    let scratch = Scratch::new("missions-unreachable");
    let wanted =
        options(&scratch, MISSION_BUILD, vec![file_url(&scratch.path("nothing.zip"))], Expect::Unchecked);
    let error = ensure::ensure_tables_into(&mut client, &wanted, &schema, MISSION_TABLES).unwrap_err();
    assert!(matches!(error, EnsureError::Fetch(FetchError::AllSourcesFailed(_))), "{error}");
    assert_eq!(ensure::loaded_build(&mut client, &schema).unwrap(), None);
}

/// Opt-in: the shared mission build extracted by `eve-sde ensure`.
/// Loads the server mission and SKINR tables into a scratch schema and checks mission counts.
#[test]
#[ignore = "requires EVE_PG_URL and EVE_SDE_MISSION_DIR"]
fn the_real_mission_build_has_the_tables_and_ids_the_server_reads() {
    let dir = std::env::var("EVE_SDE_MISSION_DIR")
        .expect("EVE_SDE_MISSION_DIR must name the extracted mission build");
    let mut client = common::connect();
    let schema = scratch_schema("real");
    drop_schema(&mut client, &schema);
    let manifest = SdeManifest::read(std::path::Path::new(&dir)).unwrap();
    assert_eq!(manifest.build_number, Some(MISSION_BUILD as i64), "{dir} is not build {MISSION_BUILD}");
    let report = load::load_tables_into(&mut client, &manifest, &schema, MISSION_TABLES).unwrap();
    assert_eq!(report.tables.len(), MISSION_TABLES.len());
    assert_eq!(count(&mut client, &schema, "missions"), 2892);
    assert_eq!(count(&mut client, &schema, "epicArcs"), 21);
    for id in 17179..=17190 {
        let found: bool = client
            .query_one(
                &format!("SELECT EXISTS (SELECT 1 FROM {schema}.\"missions\" WHERE key = '{id}')"),
                &[],
            )
            .unwrap()
            .get(0);
        assert!(found, "mission {id} is missing from build {MISSION_BUILD}");
    }
    let arc: bool = client
        .query_one(&format!("SELECT EXISTS (SELECT 1 FROM {schema}.\"epicArcs\" WHERE key = '132')"), &[])
        .unwrap()
        .get(0);
    assert!(arc, "epic arc 132 is missing from build {MISSION_BUILD}");
    drop_schema(&mut client, &schema);
}

#[test]
fn opted_in_tests_fail_without_their_prerequisites() {
    let runner = std::env::current_exe().unwrap();
    for (test, required) in [
        ("only_the_named_tables_are_loaded_and_the_build_records_them", "EVE_PG_URL is required"),
        ("the_real_mission_build_has_the_tables_and_ids_the_server_reads", "EVE_SDE_MISSION_DIR must name"),
    ] {
        let output = std::process::Command::new(&runner)
            .args(["--ignored", "--exact", test])
            .env_remove("RUST_TEST_NOCAPTURE")
            .env_remove("EVE_PG_URL")
            .env_remove("EVE_SDE_MISSION_DIR")
            .output()
            .unwrap();
        let stdout = String::from_utf8_lossy(&output.stdout);
        assert!(!output.status.success() && stdout.contains(required), "{test}: {stdout}");
    }
}

/// A fake build with the mission tables and tables the server must not keep: the rest of the build.
fn fake_full_build(path: &std::path::Path, build: u64) -> String {
    make_zip(
        path,
        &[
            ("_sde.jsonl", &sde_meta(build)),
            ("missions.jsonl", "{\"_key\":17179,\"name\":{\"en\":\"Fixture A\"}}\n"),
            ("epicArcs.jsonl", "{\"_key\":132,\"missions\":[]}\n"),
            ("categories.jsonl", "{\"_key\":6}\n"),
            ("groups.jsonl", "{\"_key\":25,\"categoryID\":6}\n"),
            ("types.jsonl", "{\"_key\":587,\"groupID\":25}\n"),
            ("skinrComponentPointValues.jsonl", "{\"_key\":1}\n"),
            ("skinrComponents.jsonl", "{\"_key\":1}\n"),
            ("skinrSlotConfigurations.jsonl", "{\"_key\":1}\n"),
            ("skinrSlots.jsonl", "{\"_key\":1}\n"),
            ("skinrTierThresholds.jsonl", "{\"_key\":1}\n"),
            ("npcCharacters.jsonl", "{\"_key\":3020234}\n"),
        ],
    );
    fetch::sha256_hex(path).unwrap()
}

#[test]
#[ignore = "requires EVE_PG_URL"]
fn the_loader_reuses_and_preserves_the_full_extract_of_the_same_build() {
    let mut client = common::connect();
    let schema = scratch_schema("discard");
    drop_schema(&mut client, &schema);
    let scratch = Scratch::new("missions-discard");
    let source = scratch.path("source.zip");
    let hash = fake_full_build(&source, MISSION_BUILD);
    let cache = scratch.path("cache");
    let mut full = options(&scratch, MISSION_BUILD, vec![], Expect::Sha256(hash.clone()));
    full.archive = Some(source.clone());
    let earlier = fetch::ensure_extracted(&full).unwrap().dir;
    let before = names_in(&earlier);
    std::fs::remove_file(source).unwrap();
    let wanted = options(&scratch, MISSION_BUILD, vec![], Expect::Sha256(hash));
    let outcome = ensure::ensure_tables_into(&mut client, &wanted, &schema, MISSION_TABLES).unwrap();
    assert!(
        matches!(outcome, Outcome::Loaded { origin: Origin::Cached, tables: 10, records: 10 }),
        "{outcome:?}"
    );
    assert_eq!(count(&mut client, &schema, "missions"), 1);
    assert_eq!(count(&mut client, &schema, "epicArcs"), 1);
    assert!(table_exists(&mut client, &schema, "types"), "the server reads the mission-build type catalog");
    assert!(!table_exists(&mut client, &schema, "npcCharacters"), "an unnamed table must not be loaded");
    assert_eq!(
        names_in(&cache),
        vec![fetch::archive_name(MISSION_BUILD), format!("{}.lock", fetch::archive_name(MISSION_BUILD))]
    );
    assert_eq!(names_in(&earlier), before);
    assert!(earlier.join(".complete").is_file());
    assert!(earlier.join("npcCharacters.jsonl").is_file());
    drop_schema(&mut client, &schema);
}

#[test]
#[ignore = "requires EVE_PG_URL"]
fn a_local_archive_is_read_in_place_and_never_removed() {
    let mut client = common::connect();
    let schema = scratch_schema("local");
    drop_schema(&mut client, &schema);
    let scratch = Scratch::new("missions-local");
    let archive = scratch.path("mine.zip");
    let hash = fake_full_build(&archive, MISSION_BUILD);
    let mut wanted = options(&scratch, MISSION_BUILD, vec![], Expect::Sha256(hash));
    wanted.archive = Some(archive.clone());
    ensure::ensure_tables_into(&mut client, &wanted, &schema, MISSION_TABLES).unwrap();
    assert!(archive.is_file(), "the archive the caller named must stay");
    assert_eq!(
        names_in(&scratch.path("cache")),
        vec![format!("{}.tables.lock", fetch::archive_name(MISSION_BUILD))]
    );
    drop_schema(&mut client, &schema);
}

#[test]
fn the_mission_pin_names_a_hash_so_a_later_run_can_verify_the_build() {
    let mission = fetch::mission_pinned().unwrap();
    assert!(mission.sha256.as_deref().is_some_and(|hash| hash.len() == 64));
}
