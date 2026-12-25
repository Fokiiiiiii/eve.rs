"""Writes the dungeons of the event content packs (`dungeons-events.json` of the dungeon catalogue): their rooms, gates and waves.

    python tools/dev/extract-event-dungeons.py <client dir> <sde-jsonl dir> <evejs content packs dir>

The rooms, the gates and the types in them are the client's (`client_dungeons.py`); which ships come in which room and where a gate leads are facts of the
content packs.

- The four sites of the epic arc "Visions of Greatness" (missions 17183 to 17186), which the owner data of the dungeons lacks. A wave is the ships of one room that
  arrive together. Two kinds of ship are left out: one that does not block the pack's progress (a ship to protect, an ally), because every NPC of eve.rs is hostile,
  and one the static data makes immune to damage (the pack ends it by electronic warfare, which the waves do not know), because its wave could never be cleared.
- The 24 Homefront operations: the client's entry room and operation room with the gate between them, and the hostiles the pack starts the operation with. The
  operations themselves (their objectives, reinforcements and payout) are not in the wave runtime.

The dungeons written here are taken off the catalogue's list of missing templates (`known-gaps.json`), and the manifest names the file.
"""

import json
import os
import sys

import client_dungeons
from dungeon_rooms import CATALOG, Npcs, dungeon_of, hulls, pack, rows, write_catalog

NAME = "dungeons-events.json"
KEPT = ("completionMode", "resources", "props", "containers", "hazards", "miningLocks", "lootProfiles", "siteFamily")
ARTIFACT_WAVES = 9  # the reference runs three waves of each of the three tiers
TAKES_DAMAGE = {93944, 93947}  # immune by the static data, but the runtime lets them take damage (SpaceSessions.Npc.cs)
LAYERS = ((271, 272, 273, 274), (267, 268, 269, 270), (109, 110, 111, 113))  # the resonances of shield, armor and hull


def arc_waves(template, immune):
    """(room key, type ids) per wave of a Visions of Greatness site: the hostile ships of a room that arrive together."""
    together = {}
    for encounter in sorted(template["populationHints"]["encounters"], key=lambda encounter: encounter["waveIndex"]):
        room, after = encounter["roomKey"], encounter["trigger"] == "wave_cleared"
        hostile = [entry["typeID"] for entry in encounter["spawnEntries"] if entry["blocksEncounterProgress"] and entry["typeID"] not in immune]
        together.setdefault((room, after), []).extend(hostile)
    return [(room, types) for (room, _), types in sorted(together.items(), key=lambda pair: pair[0][1]) if types]


def operation_waves(operation):
    """(room key, type ids) per wave of a Homefront operation. The reference picks a ship of a role's pool at random: here the pool is taken in turn."""
    spawns, room = operation["spawns"], operation["roomKey"]

    def take(pool, count):
        return [(pool[index % len(pool)])["typeID"] for index in range(count)]

    if "initialRoleCounts" in spawns:
        return [(room, [kind for role, count in spawns["initialRoleCounts"].items() for kind in take(spawns["pools"][role], count)])]
    if "initialCount" in spawns:
        return [(room, take(spawns["pool"], spawns["initialCount"]))]
    if "tierRoleCounts" in spawns:
        factions = list(spawns["factionWeights"])
        return [(room, [kind for role, count in spawns["tierRoleCounts"][wave // 3].items() for kind in take(spawns["pools"][factions[wave % len(factions)]][role], count)])
                for wave in range(ARTIFACT_WAVES)]
    return []  # a traffic stop: its cutters come only when a pilot attacks a hauler


def main():
    client, sde, packs = sys.argv[1:4]
    types, groups, dogma = rows(sde, "types"), rows(sde, "groups"), rows(sde, "typeDogma")
    dungeons, npcs = client_dungeons.read(client), Npcs(types, groups, hulls(dogma))
    resonances = {key: {attribute["attributeID"]: attribute["value"] for attribute in row["dogmaAttributes"]} for key, row in dogma.items()}
    immune = {key for key, values in resonances.items() if key not in TAKES_DAMAGE and any(all(values.get(i, 1) == 0 for i in layer) for layer in LAYERS)}
    profile_of = {}
    for key, profile in npcs.profiles.items():
        if key in npcs.whole:
            profile_of.setdefault(profile["shipTypeID"], key)
    before = {}
    for name in ("dungeons-01.json", "dungeons-02.json"):
        with open(os.path.join(CATALOG, name), encoding="utf-8") as handle:
            before.update((entry["dungeonID"], entry) for entry in json.load(handle)["dungeons"])

    def build(template, waves):
        dungeon = dungeons[template["sourceDungeonID"]]
        composed = []
        for room, kinds in waves:
            counts = {}
            for kind in kinds:
                counts[profile_of[kind]] = counts.get(profile_of[kind], 0) + 1
            composed.append((room, {"amount": len(kinds), "profileCounts": [{"profileId": profile, "count": count} for profile, count in counts.items()]}))
        entry_room = next(room for room, objects in dungeon["rooms"] if any(obj[0] == dungeon["entryObject"] for obj in objects))
        gates = [{"id": gate.get("id") or gate["dunObjectID"], "policy": gate.get("policy", gate)} for gate in template["siteSceneProfile"]["gateProfiles"]]
        for gate in gates:
            if gate["policy"]["destinationRoomKey"] == "room:entry":
                gate["policy"] = {"destinationRoomKey": f"room:{entry_room}"}
        composed = [(f"room:{entry_room}" if room == "room:entry" else room, wave) for room, wave in composed]
        entry, layout = dungeon_of(dungeon, {"siteSceneProfile": {"gateProfiles": gates}}, composed)
        assert len(entry["rooms"]) == len(dungeon["rooms"]) and len(entry["waves"]) == len(composed), template["sourceDungeonID"]
        return entry, layout

    catalogue, replaces = [], []
    for template in pack(packs, "visions-of-greatness"):
        catalogue.append(build(template, arc_waves(template, immune)))
    for template in pack(packs, "homefront"):
        entry, layout = build(template, operation_waves(template["populationHints"]["homefront"]))
        key = entry["dungeonID"]
        entry.update((field, before[key][field]) for field in KEPT)
        entry["siteKind"] = template["siteKind"]
        catalogue.append((entry, layout))
        replaces.append(key)
    write_catalog(os.path.join(CATALOG, NAME), catalogue, replaces)
    register([entry["dungeonID"] for entry, _ in catalogue])
    print(f"{len(catalogue)} dungeons ({len(replaces)} replaced), {sum(len(entry['rooms']) for entry, _ in catalogue)} rooms, "
          f"{sum(len(entry['gates']) for entry, _ in catalogue)} gates, {sum(len(entry['waves']) for entry, _ in catalogue)} waves, "
          f"{sum(wave['amount'] for entry, _ in catalogue for wave in entry['waves'])} ships")


def register(written):
    """The manifest names the file, and a dungeon written here is no longer a missing template."""
    def edit(name, change):
        path = os.path.join(CATALOG, name)
        with open(path, encoding="utf-8") as handle:
            data = json.load(handle)
        change(data)
        with open(path, "w", encoding="utf-8", newline="\n") as handle:
            json.dump(data, handle, ensure_ascii=False, indent=1)
            handle.write("\n")

    found = []

    def gaps(data):
        missing = data["missingDungeonTemplates"]
        found.extend(row["dungeonID"] for row in missing if row["dungeonID"] in written)
        data["missingDungeonTemplates"] = [row for row in missing if row["dungeonID"] not in written]

    def manifest(data):
        if NAME not in data["dungeonFiles"]:
            data["dungeonFiles"].append(NAME)
        data["counts"]["missionDungeonIDsWithTemplate"] += len(found)
        data["counts"]["missionDungeonIDsWithoutTemplate"] -= len(found)

    edit("known-gaps.json", gaps)
    edit("manifest.json", manifest)


if __name__ == "__main__":
    main()
