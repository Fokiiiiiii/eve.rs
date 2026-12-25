"""What the extractors of dungeons share: the static data, the content packs, the NPC table, and a dungeon of the client as an entry of the catalogue."""

import glob
import json
import os

HERE = os.path.dirname(os.path.abspath(__file__))
DOTNET = os.path.join(HERE, "..", "..", "dotnet", "src")
CATALOG = os.path.join(DOTNET, "Eve.Dungeons", "Data", "catalog", "v1")
AUTHORITY = os.path.join(DOTNET, "Eve.Npc", "Data", "npc_authority.json")
HULL = 9


def rows(sde, table):
    with open(os.path.join(sde, table + ".jsonl"), encoding="utf-8") as handle:
        return {row["_key"]: row for row in map(json.loads, handle)}


def pack(folder, name):
    path, = glob.glob(os.path.join(folder, f"evejs-{name}*.json"))
    with open(path, encoding="utf-8") as handle:
        templates = json.load(handle)["payload"]["dungeon"]["templatesByID"].values()
    return [{**template, **next((template[key] for key in template if key.endswith("Authoring")), {})} for template in templates]


def hulls(dogma):
    """The types with structure hit points."""
    return {key for key, row in dogma.items() if any(a["attributeID"] == HULL and a["value"] > 0 for a in row.get("dogmaAttributes", []))}


def objects_of(dungeon):
    return [entry for _, objects in dungeon["rooms"] for entry in objects]


def rooms_by_object(dungeon):
    return {entry[0]: room for room, objects in dungeon["rooms"] for entry in objects}


def dungeon_of(dungeon, template, waves):
    """The site as a dungeon of the catalogue: a gate leads to the room the reference gives it, and stands where the client has it."""
    key, room_of = dungeon["id"], rooms_by_object(dungeon)
    objects = {entry[0]: entry for entry in objects_of(dungeon)}
    leads = {int(gate["id"]): gate["policy"]["destinationRoomKey"] for gate in template["siteSceneProfile"]["gateProfiles"]}
    entry_room = room_of.get(dungeon["entryObject"]) or next(room for room, _ in dungeon["rooms"] if f"room:{room}" not in leads.values())
    # a room no gate leads to cannot be entered: it is left out with its wave and with a gate that leads into its own room
    leads = {gate: room for gate, room in leads.items() if room != f"room:{room_of[gate]}"}
    # the waves run one after the other: those of a room come before those of the rooms behind it
    entered = {f"room:{entry_room}": 0}
    while more := {room for gate, room in leads.items() if f"room:{room_of[gate]}" in entered} - set(entered):
        entered.update(dict.fromkeys(more, max(entered.values()) + 1))
    leads = {gate: room for gate, room in leads.items() if f"room:{room_of[gate]}" in entered}
    waves = sorted(((room, wave) for room, wave in waves if room in entered), key=lambda pair: entered[pair[0]])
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


def write_catalog(path, catalogue, replaces):
    """Writes (dungeon, layout profile) pairs as a file of the catalogue; `replaces` are the dungeons that take the place of an entry of an earlier file."""
    lines = lambda index: ",\n".join(json.dumps(pair[index], ensure_ascii=False, separators=(",", ":")) for pair in sorted(catalogue, key=lambda pair: pair[0]["dungeonID"]))
    with open(path, "w", encoding="utf-8", newline="\n") as handle:
        handle.write('{"schema": "eve.dungeon-catalog.dungeon.v1", "replaces": ' + json.dumps(sorted(replaces)) + ', "dungeons": [\n' + lines(0) + '\n], "layoutProfiles": [\n' + lines(1) + "\n]}\n")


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
