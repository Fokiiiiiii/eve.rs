//! Which wreck a ship leaves: a port of `server/src/space/wreckUtils.js` of EVE.js (`resolveShipWreckType` and what it calls), with the item registry
//! of `server/src/services/inventory/itemTypeRegistry.js` (`resolveItemByName`, `resolveItemByTypeID`) that it looks the wreck types up in (ADR 0009).
//! The rules are the reference's: the wreck is named after the ship's race and hull class (`Caldari Frigate Wreck`), with its special cases (the
//! Drifters, the titans and dreadnoughts of the pirate factions, the capsule), and the name is looked up among the item types; the registry here is
//! built from the static data, in the order of the type ids, as the reference builds its own from its tables.
use std::collections::{BTreeMap, HashMap, HashSet};
use std::sync::Arc;

use serde_json::Value;

use crate::sde::{Sde, SdeError, i};
use crate::wreck::WreckKind;

/// The race ids of the races whose wrecks are named after them (`RACE_WRECK_PREFIX_BY_ID`).
const RACE_WRECK_PREFIX_BY_ID: [(i64, &str); 9] = [
    (1, "Caldari"),
    (2, "Minmatar"),
    (4, "Amarr"),
    (8, "Gallente"),
    (32, "Jove"),
    (64, "CONCORD"),
    (128, "ORE"),
    (256, "Triglavian"),
    (512, "EDENCOM"),
];

/// `SPECIAL_WRECK_CANDIDATE_PREFIX_BY_RACE_AND_HULL`: the prefix a race's hull class has instead of the race's name.
const SPECIAL_WRECK_CANDIDATE_PREFIX_BY_RACE_AND_HULL: [(&str, &str); 11] = [
    ("135:Dreadnought", "Triglavian"),
    ("135:Battleship", "Triglavian"),
    ("135:Battlecruiser", "Triglavian"),
    ("135:Cruiser", "Triglavian"),
    ("135:Destroyer", "Triglavian"),
    ("135:Frigate", "Triglavian"),
    ("168:Battleship", "EDENCOM"),
    ("168:Cruiser", "EDENCOM"),
    ("168:Frigate", "EDENCOM"),
    ("168:Freighter", "Upwell"),
    ("168:Hauler", "Upwell"),
];

/// `SPECIAL_WRECK_NAME_BY_SHIP_NAME`.
const SPECIAL_WRECK_NAME_BY_SHIP_NAME: [(&str, &str); 9] = [
    ("Sarathiel", "Angel Dreadnought Wreck"),
    ("Azariel", "Angel Titan Wreck"),
    ("Molok", "Blood Titan Wreck"),
    ("Chemosh", "Blood Dreadnought Wreck"),
    ("Caiman", "Guristas Dreadnought Wreck"),
    ("Vanquisher", "Serpentis Titan Wreck"),
    ("Komodo", "Guristas Titan Wreck"),
    ("Vehement", "Serpentis Dreadnought Wreck"),
    ("Vendetta", "Serpentis Supercarrier Wreck"),
];

/// `SPECIAL_WRECK_TYPE_ID_BY_SHIP_TYPE_ID`.
const SPECIAL_WRECK_TYPE_ID_BY_SHIP_TYPE_ID: [(i64, i64); 19] = [
    (34495, 34768),
    (47153, 47560),
    (47722, 47560),
    (47724, 34768),
    (37473, 37531),
    (86498, 37531),
    (47958, 47560),
    (47959, 47560),
    (47960, 47560),
    (56217, 34768),
    (56219, 34768),
    (56220, 47560),
    (56221, 47560),
    (56222, 47560),
    (87612, 34768),
    (88153, 88275),
    (88154, 88156),
    (88559, 34768),
    (88613, 88156),
];

/// `SPECIAL_WRECK_TYPE_ID_BY_SHIP_NAME`.
const SPECIAL_WRECK_TYPE_ID_BY_SHIP_NAME: [(&str, i64); 17] = [
    ("drifter battleship", 34768),
    ("drifter cruiser", 47560),
    ("drifter strike cruiser", 47560),
    ("drifter response battleship", 37531),
    ("drifter recon battleship", 37531),
    ("drifter entanglement cruiser", 47560),
    ("drifter nullwarp cruiser", 47560),
    ("drifter nullcharge cruiser", 47560),
    ("drifter strike commander", 34768),
    ("drifter polemarkos battleship", 34768),
    ("drifter raider battleship", 34768),
    ("drifter navarkos cruiser", 47560),
    ("drifter assault cruiser", 47560),
    ("drifter scout cruiser", 47560),
    ("ladon tyrannos", 34768),
    ("drifter hopilite", 88275),
    ("strategos dreadnought", 88156),
];

/// One item type, as much of it as the wreck rules read (`itemTypeRegistry` entries).
#[derive(Debug, Clone, PartialEq)]
struct ItemType {
    type_id: i64,
    name: String,
    /// Shared by all types of the group; a missing group is the empty name.
    group_name: Option<Arc<str>>,
    race_id: i64,
    graphic_id: i64,
}

impl ItemType {
    fn group_name(&self) -> &str {
        self.group_name.as_deref().unwrap_or_default()
    }

    fn is_wreck(&self) -> bool {
        self.group_name().trim().to_lowercase() == "wreck"
    }
}

/// `normalizeItemName` / `normalizeText`: lower case, every run of anything that is not a letter or a digit one space, trimmed.
fn normalize_item_name(value: &str) -> String {
    if value.is_ascii() {
        let mut out = String::with_capacity(value.len());
        let mut gap = false;
        for c in value.bytes() {
            if c.is_ascii_alphanumeric() {
                if gap && !out.is_empty() {
                    out.push(' ');
                }
                gap = false;
                out.push(char::from(c.to_ascii_lowercase()));
            } else {
                gap = true;
            }
        }
        return out;
    }
    let mut out = String::new();
    let mut gap = false;
    for c in value.to_lowercase().chars() {
        if c.is_ascii_lowercase() || c.is_ascii_digit() {
            if gap && !out.is_empty() {
                out.push(' ');
            }
            gap = false;
            out.push(c);
        } else {
            gap = true;
        }
    }
    out
}

/// Compact only keys retained by the catalog; temporary lookups need no shrink.
fn normalize_catalog_name(value: &str) -> String {
    let mut name = normalize_item_name(value);
    if value.is_ascii() {
        name.shrink_to_fit();
    }
    name
}

/// `normalizeShipNameKey`: what precedes the first letter or digit is dropped, and the ends are trimmed.
fn normalize_ship_name_key(value: &str) -> String {
    value.trim_start_matches(|c: char| !c.is_ascii_alphanumeric()).trim().to_string()
}

/// The item types the wreck rules look names and types up in.
#[derive(Debug, Default)]
pub struct WreckCatalog {
    by_type: ItemIndex,
    by_name: HashMap<String, NameMatches>,
}

#[derive(Debug, Default)]
struct ItemIndex {
    ordered: Box<[ItemType]>,
    unordered: BTreeMap<i64, ItemType>,
}

impl ItemIndex {
    fn get(&self, id: &i64) -> Option<&ItemType> {
        if self.unordered.is_empty() {
            self.ordered.binary_search_by_key(id, |item| item.type_id).ok().map(|index| &self.ordered[index])
        } else {
            self.unordered.get(id)
        }
    }

    fn values(&self) -> impl Iterator<Item = &ItemType> {
        self.ordered.iter().chain(self.unordered.values())
    }
}

/// The common case needs no separate allocation; duplicate names keep their original lookup order.
#[derive(Debug)]
enum NameMatches {
    One(i64),
    Many(Box<[i64]>),
}

impl NameMatches {
    fn as_slice(&self) -> &[i64] {
        match self {
            Self::One(id) => std::slice::from_ref(id),
            Self::Many(ids) => ids,
        }
    }
}

/// Collect only duplicate names in growable lists. Build the final index directly, without rehashing singletons.
#[derive(Default)]
struct NameIndexBuilder {
    names: HashMap<String, NameMatches>,
    duplicates: HashMap<String, Vec<i64>>,
}

impl NameIndexBuilder {
    fn add(&mut self, name: String, id: i64, deduplicate: bool) {
        use std::collections::hash_map::Entry;
        match self.names.entry(name) {
            Entry::Vacant(entry) => {
                entry.insert(NameMatches::One(id));
            }
            Entry::Occupied(entry) => {
                // During construction `names` holds the first ID; only finish installs Many.
                let first = entry.get().as_slice()[0];
                if first == id {
                    return;
                }
                let ids = self.duplicates.entry(entry.key().clone()).or_insert_with(|| vec![first]);
                if !deduplicate || !ids.contains(&id) {
                    ids.push(id);
                }
            }
        }
    }

    fn finish(mut self) -> HashMap<String, NameMatches> {
        for (name, ids) in self.duplicates {
            *self.names.get_mut(&name).expect("duplicate name has a first ID") =
                NameMatches::Many(ids.into_boxed_slice());
        }
        self.names
    }
}

#[derive(Default)]
pub(crate) struct WreckTypes {
    ordered: Vec<ItemType>,
    unordered: Option<BTreeMap<i64, ItemType>>,
}

impl WreckTypes {
    fn insert(&mut self, key: i64, item: Option<ItemType>) {
        // Official type rows are in ascending ID order. Keep the common
        // construction path compact, but accept arbitrary order and duplicates.
        if self.unordered.is_none() && self.ordered.last().is_some_and(|last| last.type_id > key) {
            self.unordered = Some(
                std::mem::take(&mut self.ordered).into_iter().map(|item| (item.type_id, item)).collect(),
            );
        }
        if let Some(unordered) = &mut self.unordered {
            if let Some(item) = item {
                unordered.insert(key, item);
            } else {
                unordered.remove(&key);
            }
            return;
        }
        if self.ordered.last().is_some_and(|last| last.type_id == key) {
            self.ordered.pop();
        }
        if let Some(item) = item {
            self.ordered.push(item);
        }
    }

    fn into_items(self) -> ItemIndex {
        match self.unordered {
            Some(unordered) => ItemIndex { ordered: Box::default(), unordered },
            None => ItemIndex { ordered: self.ordered.into_boxed_slice(), unordered: BTreeMap::new() },
        }
    }

    pub(crate) fn record(&mut self, key: i64, row: &Value, groups: &HashMap<i64, Arc<str>>) {
        if key <= 0 {
            return;
        }
        let name = row["name"]["en"].as_str().unwrap_or_default().trim();
        if name.is_empty() {
            // The last row for a key wins, even if it has no usable name.
            self.insert(key, None);
            return;
        }
        self.insert(
            key,
            Some(ItemType {
                type_id: key,
                name: name.to_owned(),
                group_name: i(row, "groupID").and_then(|id| groups.get(&id)).cloned(),
                race_id: i(row, "raceID").unwrap_or(0),
                graphic_id: i(row, "graphicID").unwrap_or(0),
            }),
        );
    }

    pub(crate) fn into_catalog(self) -> WreckCatalog {
        let by_type = self.into_items();
        let mut by_name = NameIndexBuilder::default();
        // Ascending type ID preserves the tie-break for shared names.
        for item in by_type.values() {
            let name = normalize_catalog_name(&item.name);
            if !name.is_empty() {
                by_name.add(name, item.type_id, false);
            }
        }
        WreckCatalog { by_type, by_name: by_name.finish() }
    }
}

impl WreckCatalog {
    /// The catalog of a build of the static data: every type with a name, in the order of the ids, with its group's name, its race and its graphic.
    pub fn from_sde(sde: &Sde) -> Result<Self, SdeError> {
        let mut groups = HashMap::new();
        sde.for_each_keyed("groups", |key, row| {
            groups.insert(key, Arc::from(row["name"]["en"].as_str().unwrap_or_default()));
        })?;
        let mut types = WreckTypes::default();
        sde.for_each_keyed("types", |key, row| types.record(key, &row, &groups))?;
        Ok(types.into_catalog())
    }

    /// A catalog of these types, for tests: `(type id, name, group name, race id, graphic id)`.
    pub fn of(items: impl IntoIterator<Item = (i64, &'static str, &'static str, i64, i64)>) -> Self {
        let mut types = WreckTypes::default();
        let mut by_name = NameIndexBuilder::default();
        let mut groups = HashMap::<&str, Arc<str>>::new();
        for (type_id, name, group_name, race_id, graphic_id) in items {
            let group_name = groups.entry(group_name).or_insert_with(|| Arc::from(group_name));
            let normalized = normalize_catalog_name(name);
            if !normalized.is_empty() {
                by_name.add(normalized, type_id, true);
            }
            types.insert(
                type_id,
                Some(ItemType {
                    type_id,
                    name: name.to_string(),
                    group_name: Some(Arc::clone(group_name)),
                    race_id,
                    graphic_id,
                }),
            );
        }
        Self { by_type: types.into_items(), by_name: by_name.finish() }
    }

    /// `resolveItemByName`, as far as the wreck rules use it (`resolveWreckLookupByCandidate`): the one type a name is, or, when several are (an exact name
    /// or a part of one), the first of the five the reference suggests that is a wreck of exactly that name.
    fn resolve_wreck_lookup_by_candidate(&self, candidate: &str) -> Option<&ItemType> {
        let query = normalize_item_name(candidate);
        if query.is_empty() {
            return None;
        }
        let single_or_suggested = |ids: &[i64]| -> Option<&ItemType> {
            match ids {
                [only] => self.by_type.get(only).filter(|item| item.is_wreck()),
                _ => ids.iter().take(5).filter_map(|id| self.by_type.get(id)).find(|item| {
                    item.is_wreck() && item.name.trim().to_lowercase() == candidate.trim().to_lowercase()
                }),
            }
        };
        if let Some(exact) = self.by_name.get(&query) {
            return single_or_suggested(exact.as_slice());
        }
        let (partial, count) = self.partial_name_candidates(&query);
        if count == 0 { None } else { single_or_suggested(&partial[..count]) }
    }

    fn partial_name_candidates(&self, query: &str) -> ([i64; 5], usize) {
        // The name index holds normalized names already. Retain only the five
        // lowest matching type IDs, as the previous ordered full scan did.
        let mut partial = [0i64; 5];
        let mut len = 0;
        for (name, matches) in &self.by_name {
            if !name.contains(query) {
                continue;
            }
            for &id in matches.as_slice() {
                let Err(index) = partial[..len].binary_search(&id) else { continue };
                if index == partial.len() {
                    continue;
                }
                // of() can replace a type but keep an earlier indexed name;
                // the old partial scan matches the current name of the item.
                if !self.by_type.get(&id).is_some_and(|item| normalize_item_name(&item.name).contains(query))
                {
                    continue;
                }
                if len < partial.len() {
                    partial.copy_within(index..len, index + 1);
                    len += 1;
                } else {
                    partial.copy_within(index..len - 1, index + 1);
                }
                partial[index] = id;
            }
        }
        (partial, len)
    }

    /// `resolveShipWreckType`: the wreck a ship of this type leaves.
    pub fn resolve_ship_wreck_type(&self, ship_type_id: i64) -> Option<WreckKind> {
        let ship = self.by_type.get(&ship_type_id);
        let wreck = ship.and_then(|ship| {
            self.resolve_special_ship_wreck_type(ship)
                .or_else(|| self.resolve_exact_named_ship_wreck_type(ship))
                .or_else(|| {
                    build_ship_wreck_candidate_names(ship)
                        .iter()
                        .find_map(|candidate| self.resolve_wreck_lookup_by_candidate(candidate))
                })
        })?;
        Self::wreck_kind(wreck)
    }

    pub(crate) fn named_wreck_kind(&self, name: &str) -> Option<WreckKind> {
        Self::wreck_kind(self.resolve_wreck_lookup_by_candidate(name)?)
    }

    fn wreck_kind(wreck: &ItemType) -> Option<WreckKind> {
        Some(WreckKind {
            type_id: i32::try_from(wreck.type_id).ok()?,
            name: wreck.name.clone(),
            graphic_id: i32::try_from(wreck.graphic_id).ok().filter(|graphic| *graphic != 0),
        })
    }

    /// `resolveSpecialShipWreckType`: the wrecks named for a ship's type or name outright.
    fn resolve_special_ship_wreck_type(&self, ship: &ItemType) -> Option<&ItemType> {
        let direct = |type_id: i64| self.by_type.get(&type_id).filter(|item| item.is_wreck());
        if let Some(found) = SPECIAL_WRECK_TYPE_ID_BY_SHIP_TYPE_ID
            .iter()
            .find(|(ship_type, _)| *ship_type == ship.type_id)
            .and_then(|(_, wreck)| direct(*wreck))
        {
            return Some(found);
        }
        let name = normalize_ship_name_key(&ship.name);
        if !name.is_empty() {
            let lowered = name.to_lowercase();
            if let Some(found) = SPECIAL_WRECK_TYPE_ID_BY_SHIP_NAME
                .iter()
                .find(|(ship_name, _)| *ship_name == lowered)
                .and_then(|(_, wreck)| direct(*wreck))
            {
                return Some(found);
            }
            if let Some(wreck_name) = SPECIAL_WRECK_NAME_BY_SHIP_NAME
                .iter()
                .find(|(ship_name, _)| *ship_name == name)
                .map(|(_, wreck)| *wreck)
                && let Some(found) = self.resolve_wreck_lookup_by_candidate(wreck_name)
            {
                return Some(found);
            }
        }
        None
    }

    /// `resolveExactNamedShipWreckType`: a wreck named after the ship (`<ship> Wreck`).
    fn resolve_exact_named_ship_wreck_type(&self, ship: &ItemType) -> Option<&ItemType> {
        let name = normalize_ship_name_key(&ship.name);
        if name.is_empty() { None } else { self.resolve_wreck_lookup_by_candidate(&format!("{name} Wreck")) }
    }
}

/// `resolveShipHullClassName`: the class of hull a group is of, by its name.
fn hull_class_name(group_name: &str) -> Option<&'static str> {
    let group = group_name.trim().to_lowercase();
    if group.is_empty() {
        return None;
    }
    let has = |part: &str| group.contains(part);
    Some(if has("titan") {
        "Titan"
    } else if has("supercarrier") {
        "Supercarrier"
    } else if has("carrier") {
        "Carrier"
    } else if has("dread") {
        "Dreadnought"
    } else if has("jump freighter") || has("freighter") {
        "Freighter"
    } else if has("mining barge") || has("barge") || has("exhumer") {
        "Mining Barge"
    } else if has("industrial") || has("hauler") || has("transport ship") {
        "Hauler"
    } else if has("battleship") || has("marauder") || has("black ops") {
        "Battleship"
    } else if has("battlecruiser") || has("command ship") {
        "Battlecruiser"
    } else if has("cruiser") || has("heavy interdictor") || has("strategic cruiser") {
        "Cruiser"
    } else if has("destroyer") || has("interdictor") {
        "Destroyer"
    } else if has("shuttle") {
        "Shuttle"
    } else if has("frigate") || has("corvette") {
        "Frigate"
    } else {
        return None;
    })
}

/// `buildShipWreckCandidateNames`: the names of the wrecks a ship may leave, the likeliest first.
fn build_ship_wreck_candidate_names(ship: &ItemType) -> Vec<String> {
    let hull_class = hull_class_name(ship.group_name());
    let race_prefix =
        RACE_WRECK_PREFIX_BY_ID.iter().find(|(race, _)| *race == ship.race_id).map(|(_, prefix)| *prefix);
    let group = ship.group_name().trim().to_lowercase();
    let mut candidates: Vec<String> = Vec::new();
    if group.contains("capsule") {
        candidates.push("Mysterious Capsule Wreck".to_string());
    }
    if let Some((_, explicit)) =
        SPECIAL_WRECK_NAME_BY_SHIP_NAME.iter().find(|(name, _)| *name == ship.name.trim())
    {
        candidates.push((*explicit).to_string());
    }
    if let Some(class) = hull_class {
        let key = format!("{}:{class}", ship.race_id);
        if let Some((_, prefix)) =
            SPECIAL_WRECK_CANDIDATE_PREFIX_BY_RACE_AND_HULL.iter().find(|(k, _)| *k == key)
        {
            candidates.push(format!("{prefix} {class} Wreck"));
        }
        if let Some(prefix) = race_prefix {
            candidates.push(format!("{prefix} {class} Wreck"));
        }
        candidates.push(format!("{class} Wreck"));
    }
    candidates.push("Wreck".to_string());
    let mut seen = HashSet::new();
    candidates.retain(|candidate| seen.insert(candidate.clone()));
    candidates
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn name_index_singletons_and_duplicates_preserve_the_five_candidate_limit() {
        let catalog = WreckCatalog::of([
            (90, "Same Wreck", "Frigate", 0, 0),
            (10, "Same Wreck", "Frigate", 0, 0),
            (30, "Same Wreck", "Frigate", 0, 0),
            (10, "Same Wreck", "Frigate", 0, 0),
            (40, "Same Wreck", "Frigate", 0, 0),
            (50, "Same Wreck", "Frigate", 0, 0),
            (20, "Same Wreck", "Wreck", 0, 0),
            (1, "Unique Wreck", "Wreck", 0, 0),
        ]);
        assert!(matches!(catalog.by_name["unique wreck"], NameMatches::One(1)));
        assert_eq!(catalog.by_name["same wreck"].as_slice(), [90, 10, 30, 40, 50, 20]);
        assert!(catalog.resolve_wreck_lookup_by_candidate("Same Wreck").is_none());
        assert_eq!(catalog.named_wreck_kind("Unique Wreck").unwrap().type_id, 1);
        assert_eq!(catalog.named_wreck_kind("Unique").unwrap().type_id, 1);

        // SDE items are assembled in type-ID order, rather than input order.
        let groups = HashMap::<i64, Arc<str>>::from([(1, Arc::from("Wreck"))]);
        let mut types = WreckTypes::default();
        for id in [90, 10, 30, 10] {
            types.record(id, &serde_json::json!({"name": {"en": "Shared Wreck"}, "groupID": 1}), &groups);
        }
        let catalog = types.into_catalog();
        assert_eq!(catalog.by_name["shared wreck"].as_slice(), [10, 30, 90]);
        assert_eq!(catalog.named_wreck_kind("Shared Wreck").unwrap().type_id, 10);
    }

    #[test]
    fn types_share_their_group_name_and_keep_missing_or_empty_group_semantics() {
        let groups = HashMap::<i64, Arc<str>>::from([
            (1, Arc::from("Frigate")),
            (2, Arc::from(" Wreck ")),
            (3, Arc::from("")),
        ]);
        let mut types = WreckTypes::default();
        for (id, name, group_id, race_id) in [
            (601, "Ibis", 1, 1),
            (602, "Another frigate", 1, 1),
            (26_506, "Caldari Frigate Wreck", 2, 0),
            (26_468, "Wreck", 2, 0),
            (603, "Unknown group", 999, 0),
            (604, "Empty group", 3, 0),
        ] {
            types.record(
                id,
                &serde_json::json!({"name": {"en": name}, "groupID": group_id, "raceID": race_id}),
                &groups,
            );
        }
        let catalog = types.into_catalog();
        drop(groups);
        assert!(Arc::ptr_eq(
            catalog.by_type.get(&601).unwrap().group_name.as_ref().unwrap(),
            catalog.by_type.get(&602).unwrap().group_name.as_ref().unwrap()
        ));
        assert!(catalog.by_type.get(&26_506).unwrap().is_wreck());
        assert_eq!(catalog.by_type.get(&603).unwrap().group_name(), "");
        assert_eq!(catalog.by_type.get(&604).unwrap().group_name(), "");
        assert_eq!(kind(&catalog, 601).map(|k| k.0), Some(26_506));
        assert_eq!(kind(&catalog, 602).map(|k| k.0), Some(26_506));
        assert_eq!(kind(&catalog, 603).map(|k| k.0), Some(26_468));
        assert_eq!(kind(&catalog, 604).map(|k| k.0), Some(26_468));
    }

    /// A small registry: the wrecks the rules meet and a few ships.
    fn catalog() -> WreckCatalog {
        WreckCatalog::of([
            (601, "Ibis", "Frigate", 1, 312),
            (596, "Impairor", "Frigate", 4, 312),
            (11567, "Avatar", "Titan", 4, 100),
            (23913, "Nyx", "Supercarrier", 1, 100),
            (670, "Capsule", "Capsule", 0, 100),
            (34495, "Drifter Battleship", "Battleship", 0, 100),
            (999_001, "Molok", "Titan", 128, 100),
            (999_002, "Sample Cruiser", "Heavy Assault Cruiser", 1, 100),
            (999_003, "Mystery", "Rogue Drone Thing", 0, 100),
            (26_506, "Caldari Frigate Wreck", "Wreck", 0, 3117),
            (26_484, "Amarr Frigate Wreck", "Wreck", 0, 3117),
            (26_490, "Amarr Titan Wreck", "Wreck", 0, 3100),
            (26_504, "Caldari Cruiser Wreck", "Wreck", 0, 3110),
            (26_468, "Wreck", "Wreck", 0, 3117),
            (26_469, "Wreck", "Wreck", 0, 3118),
            (26_470, "Cruiser Wreck", "Wreck", 0, 3111),
            (26_500, "Blood Titan Wreck", "Wreck", 0, 3101),
            (34_768, "Drifter Battleship Wreck", "Wreck", 0, 3200),
            (26_510, "Mysterious Capsule Wreck", "Wreck", 0, 3300),
        ])
    }

    fn kind(catalog: &WreckCatalog, ship: i64) -> Option<(i32, String, Option<i32>)> {
        catalog.resolve_ship_wreck_type(ship).map(|wreck| (wreck.type_id, wreck.name, wreck.graphic_id))
    }

    #[test]
    fn a_ship_leaves_the_wreck_of_its_race_and_hull_class() {
        let catalog = catalog();
        // recorded from the reference: an Ibis leaves a Caldari Frigate Wreck (26506, graphic 3117), an Impairor an Amarr one
        assert_eq!(kind(&catalog, 601), Some((26_506, "Caldari Frigate Wreck".to_string(), Some(3117))));
        assert_eq!(kind(&catalog, 596), Some((26_484, "Amarr Frigate Wreck".to_string(), Some(3117))));
        assert_eq!(kind(&catalog, 11_567), Some((26_490, "Amarr Titan Wreck".to_string(), Some(3100))));
    }

    #[test]
    fn a_hull_class_without_a_wreck_of_the_race_falls_back_to_the_class_and_then_to_the_plain_wreck() {
        let catalog = catalog();
        // Caldari Supercarrier Wreck is not in this registry, nor is Supercarrier Wreck: the plain "Wreck" (two types of that name: the first)
        assert_eq!(kind(&catalog, 23_913), Some((26_468, "Wreck".to_string(), Some(3117))));
        // a hull class the rules do not know is a plain wreck as well
        assert_eq!(kind(&catalog, 999_003), Some((26_468, "Wreck".to_string(), Some(3117))));
        // Caldari Cruiser Wreck exists
        assert_eq!(kind(&catalog, 999_002), Some((26_504, "Caldari Cruiser Wreck".to_string(), Some(3110))));
    }

    #[test]
    fn a_capsule_leaves_the_mysterious_capsule_wreck() {
        assert_eq!(
            kind(&catalog(), 670).map(|(_, name, _)| name),
            Some("Mysterious Capsule Wreck".to_string())
        );
    }

    #[test]
    fn the_ships_the_rules_name_leave_the_wreck_they_name() {
        let catalog = catalog();
        // by type: a Drifter Battleship -> Drifter Battleship Wreck; by name: Molok -> Blood Titan Wreck
        assert_eq!(kind(&catalog, 34_495).map(|(id, _, _)| id), Some(34_768));
        assert_eq!(kind(&catalog, 999_001).map(|(id, _, _)| id), Some(26_500));
    }

    #[test]
    fn a_type_that_is_not_there_leaves_none() {
        assert_eq!(kind(&catalog(), 12), None);
        assert_eq!(WreckCatalog::default().resolve_ship_wreck_type(601), None);
    }

    #[test]
    fn names_are_normalized_as_the_reference_does() {
        assert_eq!(normalize_item_name("  Caldari-Frigate  Wreck! "), "caldari frigate wreck");
        assert_eq!(normalize_item_name("---"), "");
        assert_eq!(normalize_ship_name_key("  #Ibis "), "Ibis");
    }

    #[test]
    fn ascii_fast_path_matches_previous_normalization_including_unicode_fallback() {
        fn reference(value: &str) -> String {
            let mut out = String::new();
            let mut gap = false;
            for c in value.to_lowercase().chars() {
                if c.is_ascii_lowercase() || c.is_ascii_digit() {
                    if gap && !out.is_empty() {
                        out.push(' ');
                    }
                    gap = false;
                    out.push(c);
                } else {
                    gap = true;
                }
            }
            out
        }
        for a in 0..=127u8 {
            for b in 0..=127u8 {
                let bytes = [b'X', a, b, b'Y'];
                let value = std::str::from_utf8(&bytes).unwrap();
                let expected = reference(value);
                assert_eq!(normalize_item_name(value), expected);
                assert_eq!(normalize_catalog_name(value), expected);
            }
        }
        let cases = ["", "---", "  AbC-9  ", "Kelvin", "İx", "AΣ B", "ΣΣ", "École", "ＡＢＣ", "文字", "a\0b"];
        for value in cases {
            let expected = reference(value);
            assert_eq!(normalize_item_name(value), expected);
            assert_eq!(normalize_catalog_name(value), expected);
        }
    }

    #[test]
    fn sorted_and_unordered_catalog_builds_keep_last_rows_and_type_order() {
        let groups = HashMap::from([(1, Arc::<str>::from("Wreck"))]);
        for (rows, unordered) in [
            (
                vec![(1, "First"), (1, "Replaced"), (2, "Deleted"), (2, " "), (3, "Shared"), (4, "Shared")],
                false,
            ),
            (
                vec![(4, "Shared"), (3, "Shared"), (2, "Deleted"), (1, "First"), (2, ""), (1, "Replaced")],
                true,
            ),
        ] {
            let mut types = WreckTypes::default();
            for (id, name) in rows {
                types.record(id, &serde_json::json!({"name":{"en":name},"groupID":1}), &groups);
            }
            assert_eq!(types.unordered.is_some(), unordered);
            let catalog = types.into_catalog();
            assert_eq!(!catalog.by_type.unordered.is_empty(), unordered);
            assert_eq!(!catalog.by_type.ordered.is_empty(), !unordered);
            assert_eq!(
                catalog.by_type.values().map(|item| (item.type_id, item.name.as_str())).collect::<Vec<_>>(),
                [(1, "Replaced"), (3, "Shared"), (4, "Shared")]
            );
            assert!(catalog.by_type.get(&2).is_none());
            assert!(catalog.named_wreck_kind("Deleted").is_none());
            assert!(catalog.named_wreck_kind("First").is_none());
            assert_eq!(catalog.named_wreck_kind("Shared").unwrap().type_id, 3);
        }
    }

    #[test]
    fn partial_names_keep_the_old_order_limit_and_current_names() {
        let catalog = WreckCatalog::of([
            (10, "Alpha Wreck", "Wreck", 0, 1),
            (8, "Alpha Wreck", "Wreck", 0, 2),
            (6, "Alpha Wreck 6", "Wreck", 0, 3),
            (4, "Alpha Wreck 4", "Wreck", 0, 4),
            (2, "Alpha Wreck 2", "Wreck", 0, 5),
            (0, "Alpha Wreck 0", "Wreck", 0, 6),
            (-3, "Alpha Wreck Removed", "Wreck", 0, 7),
            (0, "Alpha New Wreck 0", "Wreck", 0, 8),
            (-3, "Unrelated", "Wreck", 0, 9),
            (-5, "Unicode 界Wreck", "Wreck", 0, 10),
            (12, "Solo Wreck", "Wreck", 0, 11),
        ]);
        for query in ["alpha", "wreck", "0", "removed", "solo", "unicode", "new", "not here"] {
            let previous: Vec<_> = catalog
                .by_type
                .values()
                .filter(|item| normalize_item_name(&item.name).contains(query))
                .take(5)
                .map(|item| item.type_id)
                .collect();
            let (ids, count) = catalog.partial_name_candidates(query);
            assert_eq!(&ids[..count], previous, "{query}");
        }
        assert_eq!(catalog.partial_name_candidates("alpha"), ([0, 2, 4, 6, 8], 5));
        assert_eq!(catalog.named_wreck_kind("solo").unwrap().type_id, 12);
        assert!(catalog.named_wreck_kind("removed").is_none());
        assert!(catalog.named_wreck_kind("alpha").is_none());
    }

    #[test]
    fn the_hull_classes_are_told_apart_by_the_name_of_the_group() {
        for (group, class) in [
            ("Titan", "Titan"),
            ("Supercarrier", "Supercarrier"),
            ("Carrier", "Carrier"),
            ("Dreadnought", "Dreadnought"),
            ("Jump Freighter", "Freighter"),
            ("Exhumer", "Mining Barge"),
            ("Transport Ship", "Hauler"),
            ("Black Ops", "Battleship"),
            ("Command Ship", "Battlecruiser"),
            ("Heavy Interdictor", "Cruiser"),
            ("Interdictor", "Destroyer"),
            ("Shuttle", "Shuttle"),
            ("Corvette", "Frigate"),
        ] {
            assert_eq!(hull_class_name(group), Some(class), "{group}");
        }
        assert_eq!(hull_class_name(""), None);
        assert_eq!(hull_class_name("Rogue Drone Thing"), None);
    }

    #[test]
    fn the_candidates_come_in_the_order_the_reference_tries_them_without_repeats() {
        let ship = ItemType {
            type_id: 1,
            name: "Molok".into(),
            group_name: Some("Titan".into()),
            race_id: 4,
            graphic_id: 0,
        };
        assert_eq!(
            build_ship_wreck_candidate_names(&ship),
            ["Blood Titan Wreck", "Amarr Titan Wreck", "Titan Wreck", "Wreck"]
        );
        let triglavian = ItemType {
            type_id: 2,
            name: "X".into(),
            group_name: Some("Cruiser".into()),
            race_id: 135,
            graphic_id: 0,
        };
        assert_eq!(
            build_ship_wreck_candidate_names(&triglavian),
            ["Triglavian Cruiser Wreck", "Cruiser Wreck", "Wreck"]
        );
    }
}
