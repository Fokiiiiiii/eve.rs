#!/usr/bin/env python3
"""Writes the cosmic sites of known space that a system draws by itself: dotnet/src/Eve.Services.Space/Sites/Data/kspace-site-templates.json, and the rooms,
gates and waves of those with acceleration gates, as dungeons of the catalogue: dotnet/src/Eve.Dungeons/Data/catalog/v1/dungeons-sites.json.

    python tools/dev/extract-kspace-sites.py <client dir> <sde-jsonl dir> <evejs content packs dir>

A site is a dungeon of the client (client_dungeons.py): its name, its containers and rocks with their types, quantities and places are the client's. What the
client does not have comes from the content packs, which hold the site tables of the EVE University wiki: the waves of NPCs, the security bands, the regions of a
gas site and the rating of a DED complex. The tables are used as data; none of the reference's code is copied (docs/design/adr/0009, oracle/PROVENANCE.md).

A site has a `pool`, the part of a system's sites it is drawn for:
  combat, drones, ore      anomalies
  relic, data, gas         signatures that hold no NPCs
  ghost, booster, ded      signatures with NPCs; booster and ded sites may have rooms behind acceleration gates (`gated`)

The tactical operations of the mercenary dens are written with the rooms: they replace the catalogue's entries, which have one room and no known NPCs.
"""

import glob
import itertools
import json
import os
import re
import sys

import client_dungeons

HERE = os.path.dirname(os.path.abspath(__file__))
DOTNET = os.path.join(HERE, "..", "..", "dotnet", "src")
OUT = os.path.join(DOTNET, "Eve.Services.Space", "Sites", "Data", "kspace-site-templates.json")
ROOMS = os.path.join(DOTNET, "Eve.Dungeons", "Data", "catalog", "v1", "dungeons-sites.json")
AUTHORITY = os.path.join(DOTNET, "Eve.Npc", "Data", "npc_authority.json")

HULL = 9
ACCELERATION_GATE = 17831
ASTEROIDS, HARVESTABLE_CLOUD = 25, 711
SCATTER_CONTAINER, SPAWN_CONTAINER = 1207, 306
ARCHAEOLOGY, HACKING = 13278, 21718
PIRATES = {500010: "guristas", 500011: "angels", 500012: "blood", 500019: "sanshas", 500020: "serpentis"}
DRONES = "rogue_drones"
ALL = ["highsec", "lowsec", "nullsec"]

# the ore sites by the security of the system (EVE University, "Asteroids and ore"): from 0.45 to 0.85, from 0 to 0.45, below 0
ORE = {
    "highsec": [1345, 1349, 1413, 1347, 1448, 1456],
    "lowsec": [1466, 1464, 1465, 1482, 1499, 1505, 1521, 1540, 1527, 1533, 1555, 1348, 1344, 1350],
    "nullsec": [1565, 1455, 1564, 1562, 1558, 1563, 1559],
}
DRONE_BANDS = {
    "Cluster": ["highsec", "lowsec"], "Collection": ["highsec"], "Assembly": ["highsec", "lowsec"], "Gathering": ["highsec", "lowsec"],
    "Surveillance": ["lowsec", "nullsec"], "Menagerie": ["lowsec", "nullsec"], "Herd": ["lowsec", "nullsec"], "Squad": ["lowsec", "nullsec"],
    "Patrol": ["nullsec"], "Horde": ["nullsec"],
}
# the word a name of a pirate site begins with says its band; the low classes of wormhole space have the null-security ones too
EXPLORATION = {
    "Crumbling": ("relic", ["highsec"]), "Decayed": ("relic", ["lowsec"]), "Ruined": ("relic", ["nullsec"]),
    "Local": ("data", ["highsec"]), "Regional": ("data", ["lowsec"]), "Central": ("data", ["nullsec"]),
}
# the tactical operations of the mercenary dens: a scout, a wing, a heavy ship and a commander each. The client says where the rooms are, but not who is in them:
# the ships are the ones the reference gives them, in its four waves
OPERATIONS = {
    12367: [86448, 86450, 86451, 86454],
    12368: [86477, 86479, 86482, 86703],
    12369: [86459, 86458, 86461, 86462],
}
OPERATION_WAVES = [[0, 1], [0, 1, 2], [0, 1, 1, 2], [3]]
GHOST_BANDS = {"lesser": ["highsec"], "standard": ["lowsec"], "improved": ["nullsec"], "superior": []}


def rows(sde, table):
    with open(os.path.join(sde, table + ".jsonl"), encoding="utf-8") as handle:
        return {row["_key"]: row for row in map(json.loads, handle)}


def pack(folder, name):
    path, = glob.glob(os.path.join(folder, f"evejs-{name}*.json"))
    with open(path, encoding="utf-8") as handle:
        templates = json.load(handle)["payload"]["dungeon"]["templatesByID"].values()
    return [{**template, **next((template[key] for key in template if key.endswith("Authoring")), {})} for template in templates]


def gas_places(folder):
    """The regions of the gas sites by name: a region or one of its constellations, some for its low security only, and whether the list is complete."""
    path = os.path.join(folder, "..", "server", "src", "services", "exploration", "gas", "kspaceGasPlacementAuthority.js")
    with open(path, encoding="utf-8") as handle:
        text = handle.read()
    places = {}
    for name, body, options in re.findall(r'^  "([^"]+)": site\("\w+", \[\n(.*?)^  \](.*?)\),$', text, re.M | re.S):
        found = [{"region": int(match[1]), "constellation": int(match[2] or 0), "lowsecOnly": match[0] == "lowsecOf"} for match in re.findall(r"^\s+(\w+)\((\d+)(?:, (\d+))?", body, re.M)]
        places[name] = (found, "evidenceCompleteness: false" not in options)
    return places


class Npcs:
    """The profiles of the NPC table by pool, hull and rank: a wave of the packs names a profile, or only the hull of a ship."""

    def __init__(self, types, groups, hulls):
        with open(AUTHORITY, encoding="utf-8") as handle:
            table = json.load(handle)
        self.profiles = {profile["id"]: profile for profile in table["profiles"]}
        # an NPC whose type has no hull cannot be shot: the host refuses the whole wave it is in
        self.whole = {profile["id"] for profile in table["profiles"] if profile["shipTypeID"] in hulls}
        self.pools = {pool["id"]: [entry[0] for entry in pool["entries"]] for pool in table["pools"]}
        self.of_type = {}
        for profile in table["profiles"]:
            self.of_type.setdefault(profile["shipTypeID"], profile["id"])
        self.types, self.groups, self.missing = types, groups, {}

    def rank(self, profile):
        group = self.groups[self.types[self.profiles[profile]["shipTypeID"]]["groupID"]]["name"]["en"].lower().replace(" ", "")
        hull = next((hull for hull in ("frigate", "destroyer", "battlecruiser", "battleship", "cruiser") if hull in group), None)
        return hull, "commander" in group

    def choose(self, query, hull, commander, seed):
        pool = query.replace("_standard", "")
        found = [profile for profile in self.pools[pool] if profile in self.whole and self.rank(profile) == (hull, commander)]
        if commander and not found:
            # the pools leave the commanders out: any of the same faction
            faction = self.profiles[self.pools[pool][0]]["factionID"]
            found = [key for key, profile in self.profiles.items() if key in self.whole and profile["factionID"] == faction and self.rank(key) == (hull, True)]
        if not found:
            self.missing[(pool, hull, commander)] = self.missing.get((pool, hull, commander), 0) + 1
            return None
        return found[seed % len(found)]

    def wave(self, encounter, seed, objects):
        query, amount = encounter["spawnQuery"], int(encounter["amount"])
        counts = {}
        for index, entry in enumerate(encounter.get("spawnEntries") or []):
            number, entry = entry.get("id"), entry.get("policy", entry)
            if entry.get("sentryGun"):
                # a gun of the dungeon itself: the client has its type
                gun = objects.get(int(number))
                if gun not in self.of_type:
                    self.missing[gun and self.types[gun]["name"]["en"]] = self.missing.get(gun and self.types[gun]["name"]["en"], 0) + 1
                    amount -= 1
                else:
                    counts[self.of_type[gun]] = counts.get(self.of_type[gun], 0) + 1
                continue
            profile = entry.get("profileID") or self.choose(query, entry.get("hullClass"), bool(entry.get("commander")), seed + index // 3)
            if profile in self.profiles and profile not in self.whole:
                profile = self.choose(query, *self.rank(profile), seed + index // 3)
            if profile not in self.profiles:
                return {"query": query.replace("_standard", ""), "amount": amount}
            counts[profile] = counts.get(profile, 0) + 1
        if sum(counts.values()) != amount:
            return {"query": query.replace("_standard", ""), "amount": amount}
        return {"query": query.replace("_standard", ""), "amount": amount, "profileCounts": [{"profileId": key, "count": count} for key, count in counts.items()]}


def main():
    client, sde, packs = sys.argv[1:4]
    types, groups = rows(sde, "types"), rows(sde, "groups")
    dogma = rows(sde, "typeDogma")
    hulls = {key for key, row in dogma.items() if any(a["attributeID"] == HULL and a["value"] > 0 for a in row.get("dogmaAttributes", []))}
    skills = {key: next((int(a["value"]) for a in row["dogmaAttributes"] if a["attributeID"] == 182), 0) for key, row in dogma.items() if "dogmaAttributes" in row}
    dungeons, texts, npcs = client_dungeons.read(client), client_dungeons.texts(client), Npcs(types, groups, hulls)
    sites = []

    def objects_of(dungeon):
        return [entry for _, objects in dungeon["rooms"] for entry in objects]

    catalogue = []

    def site(pool, key, bands, *, family=None, pirates=None, waves=(), containers=(), resources=False, rooms_of=None, **more):
        dungeon = dungeons[key]
        room_of = {entry[0]: room for room, objects in dungeon["rooms"] for entry in objects} if rooms_of else {}
        kind = "anomaly" if pool in ("combat", "drones", "ore") else "signature"
        objects = objects_of(dungeon)
        rocks = [entry for entry in objects if resources and entry[2] and (types[entry[1]]["groupID"] == HARVESTABLE_CLOUD or groups[types[entry[1]]["groupID"]]["categoryID"] == ASTEROIDS)]
        entry_object = next((entry for entry in objects if entry[0] == dungeon["entryObject"]), None)
        middle = entry_object[3] if entry_object and pool != "ore" else centre(rocks or [entry for entry in objects if entry[0] in containers] or objects)
        if rooms_of:
            middle = [0, 0, 0]  # each room has its own origin
        place = lambda entry: [round(entry[3][axis] - middle[axis], 1) for axis in range(3)]
        row = {
            "id": f"{'ore' if pool == 'ore' else kind}-{key}", "dungeonId": key, "name": texts[dungeon["name"]], "kind": kind, "family": family or "combat",
            "difficulty": max(1, dungeon["difficulty"] or 1), "bands": bands, "archetypeId": dungeon["archetype"], "factionId": dungeon["faction"],
            "dungeonNameId": dungeon["name"], "entryObjectTypeId": dungeon["entryType"], "waves": list(waves),
            "containers": [{"role": containers[entry[0]][0], "analyzer": containers[entry[0]][1], "count": 1, "types": [types[entry[1]]["name"]["en"]],
                "offset": place(entry), **({"room": f"room:{room_of[entry[0]]}"} if rooms_of else {})} for entry in objects if entry[0] in containers],
            "pool": pool, **({"pirates": pirates} if pirates else {}), **{name: value for name, value in more.items() if value},
        }
        if rocks:
            row["rocks"] = [{"typeId": rock[1], "quantity": round(rock[2]), "offset": place(rock)} for rock in rocks]
        if rooms_of:
            row["gated"] = True
            row["waves"] = []
            catalogue.append(dungeon_of(key, rooms_of, room_of, waves))
        sites.append(row)

    def dungeon_of(key, template, room_of, waves):
        """The site as a dungeon of the catalogue: a gate leads to the room the reference gives it, and stands where the client has it."""
        dungeon = dungeons[key]
        objects = {entry[0]: entry for entry in objects_of(dungeon)}
        leads = {int(gate["id"]): gate["policy"]["destinationRoomKey"] for gate in template["siteSceneProfile"]["gateProfiles"]}
        entry_room = room_of.get(dungeon["entryObject"]) or next(room for room, _ in dungeon["rooms"] if f"room:{room}" not in leads.values())
        # a room no gate leads to cannot be entered: it is left out with its wave and with a gate that leads into its own room
        leads = {gate: room for gate, room in leads.items() if room != f"room:{room_of[gate]}"}
        entered = {f"room:{entry_room}"}
        while more := {room for gate, room in leads.items() if f"room:{room_of[gate]}" in entered} - entered:
            entered |= more
        leads = {gate: room for gate, room in leads.items() if f"room:{room_of[gate]}" in entered}
        waves = [(room, wave) for room, wave in waves if room in entered]
        rooms = sorted((room for room, _ in dungeon["rooms"] if f"room:{room}" in entered), key=lambda room: (room != entry_room, room))
        position = lambda entry: dict(zip("xyz", (round(value, 1) for value in entry[3])))
        return {
            "dungeonID": key, "archetypeID": dungeon["archetype"], "difficulty": dungeon["difficulty"], "siteFamily": "combat", "siteKind": "signature",
            "entryObjectTypeID": dungeon["entryType"], "entryRoomKey": f"room:{entry_room}", "completionMode": None, "resources": {"ore": [], "gas": [], "ice": []},
            "rooms": [{"key": f"room:{room}", "roomID": room, "entry": room == entry_room} for room in rooms],
            "gates": [{"key": f"gate:{gate}", "typeID": objects[gate][1], "fromObjectID": gate, "toObjectID": None, "destinationRoomKey": room, "allowedRaces": []}
                for gate, room in sorted(leads.items())],
            "waves": [{"key": f"wave_{index + 1}", "waveIndex": index + 1, "trigger": "wave_cleared" if index else "on_load", "roomKey": room,
                "spawnQuery": exact_query(wave), "amount": wave["amount"], "deadspace": True, "countdownSeconds": None, "lootProfile": None, "lootTags": [], "spawns": []}
                for index, (room, wave) in enumerate(waves)],
            "props": [], "containers": [], "hazards": [], "miningLocks": [], "lootProfiles": [],
        }, {
            "dungeonID": key, "rooms": [],
            "gates": [{"gateKey": f"gate:{gate}", "sourceRoomKey": f"room:{room_of[gate]}", "positionOffset": position(objects[gate])} for gate in sorted(leads)],
        }

    def exact_query(wave):
        return "=" + ",".join(f"{part['profileId']}*{part['count']}" for part in wave["profileCounts"]) if "profileCounts" in wave else wave["query"]

    def centre(objects):
        return [sum(entry[3][axis] for entry in objects) / len(objects) for axis in range(3)] if objects else [0, 0, 0]

    def waves_of(template, rooms=None):
        found = [encounter for encounter in template["populationHints"].get("encounters") or [] if encounter.get("supported")]
        objects = {entry[0]: entry[1] for entry in objects_of(dungeons[template["sourceDungeonID"]])}
        waves = [(encounter["roomKey"], npcs.wave(encounter, template["sourceDungeonID"] + index, objects)) for index, encounter in enumerate(found)]
        waves = [(room, wave) for room, wave in waves if wave["amount"] > 0]
        return waves if rooms else [wave for _, wave in waves]

    def with_rooms(template):
        return template if len(dungeons[template["sourceDungeonID"]]["rooms"]) > 1 else None

    def analyzer(entry):
        if types[entry[1]]["groupID"] not in (SCATTER_CONTAINER, SPAWN_CONTAINER):
            return None
        return {ARCHAEOLOGY: "relic", HACKING: "data"}.get(skills.get(entry[1]))

    def cans(key, role):
        return {entry[0]: (role, analyzer(entry)) for entry in objects_of(dungeons[key]) if analyzer(entry)}

    for template in pack(packs, "combat-anom"):
        site("combat", template["sourceDungeonID"], template["securityBands"], pirates=template["factionKey"], waves=waves_of(template))
    for template in pack(packs, "drone-anom"):
        key = template["sourceDungeonID"]
        site("drones", key, DRONE_BANDS[texts[dungeons[key]["name"]].split()[-1]], pirates=DRONES, waves=waves_of(template))
    for band, keys in ORE.items():
        for key in keys:
            site("ore", key, [band], family="ore", resources=True)
    for template in pack(packs, "pirate-exp"):
        key = template["sourceDungeonID"]
        name = texts[dungeons[key]["name"]]
        family, bands = EXPLORATION[name.split()[0]]
        site(family, key, bands, family=family, pirates=PIRATES.get(dungeons[key]["faction"], DRONES), containers=cans(key, family))
    places = gas_places(packs)
    for template in pack(packs, "gas"):
        key = template["sourceDungeonID"]
        name = texts[dungeons[key]["name"]]
        if name not in places:
            continue  # a reservoir of wormhole space
        found, complete = places[name]
        site("gas", key, template["securityBands"], family="gas", resources=True, places=found, onlyThere=complete)
    for template in pack(packs, "ghost"):
        key = template["sourceDungeonID"]
        roles = {int(c["id"]): (c["policy"]["role"], "data") for c in template["populationHints"]["containers"]}
        site("ghost", key, GHOST_BANDS[template["siteTier"]], family="data", pirates=template["factionKey"], containers=roles, response=waves_of(template), tier=template["siteTier"])
    for template in pack(packs, "booster"):
        key = template["sourceDungeonID"]
        roles = {int(c["id"]): ("booster", "data") for c in template["populationHints"]["containers"]}
        site("booster", key, template["securityBands"], family="data", pirates=template["factionKey"], waves=waves_of(template, with_rooms(template)),
            containers=roles, tier=template["siteTier"], rooms_of=with_rooms(template))
    for template in pack(packs, "ded"):
        if template["siteKind"] != "escalation":
            key = template["sourceDungeonID"]
            site("ded", key, template["securityBands"], pirates=template["factionKey"], waves=waves_of(template, with_rooms(template)), rating=template["dedRating"],
                rooms_of=with_rooms(template))

    for key, ships in OPERATIONS.items():
        room_of = {entry[0]: room for room, objects in dungeons[key]["rooms"] for entry in objects}
        gate = next(entry[0] for entry in objects_of(dungeons[key]) if entry[1] == ACCELERATION_GATE)
        behind = next(f"room:{room}" for room, _ in dungeons[key]["rooms"] if room != room_of[gate])
        found = []
        for wave in OPERATION_WAVES:
            counts = [{"profileId": npcs.of_type[ships[ship]], "count": wave.count(ship)} for ship in sorted(set(wave))]
            found.append((behind, {"amount": len(wave), "profileCounts": counts}))
        gates = [{"id": gate, "policy": {"destinationRoomKey": behind}}]
        catalogue.append(dungeon_of(key, {"siteSceneProfile": {"gateProfiles": gates}}, room_of, found))

    sites.sort(key=lambda row: (row["pool"], row["dungeonId"]))
    with open(OUT, "w", encoding="utf-8", newline="\n") as handle:
        handle.write('{"templates": [\n' + ",\n".join(json.dumps(row, ensure_ascii=False, separators=(",", ":")) for row in sites) + "\n]}\n")
    with open(ROOMS, "w", encoding="utf-8", newline="\n") as handle:
        lines = lambda index: ",\n".join(json.dumps(pair[index], ensure_ascii=False, separators=(",", ":")) for pair in sorted(catalogue, key=lambda pair: pair[0]["dungeonID"]))
        handle.write('{"schema": "eve.dungeon-catalog.dungeon.v1", "replaces": ' + json.dumps(sorted(OPERATIONS)) + ', "dungeons": [\n' + lines(0) + '\n], "layoutProfiles": [\n' + lines(1) + "\n]}\n")
    for pool, found in itertools.groupby(sites, key=lambda row: row["pool"]):
        found = list(found)
        exact = [wave for row in found for wave in list(row["waves"]) + row.get("response", [])]
        print(pool, len(found), "sites,", len({row["name"] for row in found}), "names,", sum(len(row["containers"]) for row in found), "containers,",
            sum(len(row.get("rocks", [])) for row in found), "rocks,", f"{sum('profileCounts' in wave for wave in exact)} of {len(exact)} waves name their NPCs,",
            sum(bool(row.get("gated")) for row in found), "gated")
    print("hulls the NPC table has no profile for:", npcs.missing)


if __name__ == "__main__":
    main()
