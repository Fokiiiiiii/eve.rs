"""Writes the dungeons of the agent missions (`dungeons-missions.json` of the dungeon catalogue): their rooms, gates and waves.

    python extract-mission-dungeons.py <client folder> <static data folder> <content packs folder>

The rooms, the gates and the types in them are the client's (`client_dungeons.py`); which ships come in which room and where a gate leads are facts of the
content packs. What the packs do not have (the props, the loot profiles, the resources) stays as the earlier files of the catalogue give it. Preserve dependencies by key until room ordering and profile filtering are complete.
"""

import json
import os
import sys

import client_dungeons
from dungeon_rooms import CATALOG, Npcs, dungeon_of, hulls, objects_of, pack, rooms_by_object, rows, write_catalog

OUT = os.path.join(CATALOG, "dungeons-missions.json")
PACKS = [f"security-missions-level-{level}" for level in range(1, 6)] + ["career-agents", "blood-stained-stars", "fractured-legacy", "mining-missions"]
KEPT = ("completionMode", "resources", "props", "containers", "hazards", "miningLocks", "lootProfiles", "siteFamily", "siteKind")


def main():
    client, sde, packs = sys.argv[1:4]
    types, groups = rows(sde, "types"), rows(sde, "groups")
    dungeons, npcs = client_dungeons.read(client), Npcs(types, groups, hulls(rows(sde, "typeDogma")))
    whole_of_type = {}
    for key, profile in npcs.profiles.items():
        if key in npcs.whole:
            whole_of_type.setdefault(profile["shipTypeID"], key)
    before = {}
    for name in ("dungeons-01.json", "dungeons-02.json"):
        with open(os.path.join(CATALOG, name), encoding="utf-8") as handle:
            before.update((entry["dungeonID"], entry) for entry in json.load(handle)["dungeons"])
    with open(os.path.join(CATALOG, "layout-profiles.json"), encoding="utf-8") as handle:
        recorded = {profile["dungeonID"] for profile in json.load(handle)["profiles"]}  # these have their rooms, gates and waves already
    missing, dropped, catalogue = {}, [], []

    def profile_of(entry, objects, query, seed):
        number, entry = entry.get("id"), entry.get("policy", entry)
        if entry.get("entityKind") == "killableStructure" and entry.get("blocksEncounterProgress") is False:
            return None  # scenery
        kind = entry.get("typeID")
        if isinstance(kind, dict):  # an object of the dungeon itself: the client has its type
            kind = objects.get(int((kind.get("id") or number).split("/")[0]))
        if entry.get("profileID") in npcs.whole:
            return entry["profileID"]
        if kind in whole_of_type:
            return whole_of_type[kind]
        if entry.get("entityKind") == "npc" and query.replace("_standard", "") in npcs.pools:
            if chosen := npcs.choose(query, entry.get("hullClass"), bool(entry.get("commander")), seed):
                return chosen
        name = (entry.get("entityKind"), types[kind]["name"]["en"] if kind in types else str(kind))
        missing[name] = missing.get(name, 0) + 1
        return None

    for name in PACKS:
        for template in pack(packs, name):
            key = template["sourceDungeonID"]
            encounters = (template.get("populationHints") or {}).get("encounters") or []
            if key not in dungeons or key not in before or key in recorded or not encounters:
                continue
            dungeon, room_of = dungeons[key], rooms_by_object(dungeons[key])
            objects = {entry[0]: entry[1] for entry in objects_of(dungeon)}
            entry_room = room_of.get(dungeon["entryObject"], dungeon["rooms"][0][0])
            order = [entry_room] + sorted(room for room, _ in dungeon["rooms"] if room != entry_room)

            def room_key(named):
                """The packs name some rooms by their place in the dungeon ("room:entry", "room:p2")."""
                if len(order) == 1 or named in (None, "room:entry"):
                    return f"room:{entry_room}"
                place = named.split(":")[1]
                return f"room:{order[int(place[1:]) - 1]}" if place[0] == "p" and int(place[1:]) <= len(order) else named

            waves = []
            for index, encounter in enumerate(encounters):
                counts = {}
                for place, entry in enumerate(encounter.get("spawnEntries") or []):
                    if found := profile_of(entry, objects, encounter["spawnQuery"], key + index + place // 3):
                        counts[found] = counts.get(found, 0) + 1
                if counts:
                    waves.append((room_key(encounter.get("roomKey")), {"amount": sum(counts.values()), "encounter": encounter,
                        "profileCounts": [{"profileId": profile, "count": count} for profile, count in counts.items()]}))
            gates = []
            for gate in (template.get("siteSceneProfile") or {}).get("gateProfiles") or []:
                number, gate = gate.get("id") or gate.get("dunObjectID"), gate.get("policy", gate)
                if gate.get("destinationRoomKey") and int(number) in objects:
                    gates.append({"id": number, "policy": {"destinationRoomKey": room_key(gate["destinationRoomKey"])}})
            entry, layout = dungeon_of(dungeon, {"siteSceneProfile": {"gateProfiles": gates}}, waves)
            by_room = {room: iter([wave["encounter"] for named, wave in waves if named == room])
                       for room in {named for named, _ in waves}}
            ordered = [next(by_room[row["roomKey"]]) for row in entry["waves"]]
            indexes = {encounter["key"]: i for i, encounter in enumerate(ordered, 1) if encounter.get("key")}
            for wave, encounter in zip(entry["waves"], ordered, strict=True):
                trigger = encounter.get("trigger")
                parent = indexes.get(encounter.get("attackWaveKey") or encounter.get("prerequisiteKey"))
                if trigger in ("on_room_active", "on_room_entered", "on_load"):
                    wave["trigger"] = "on_load" if wave["roomKey"] == entry["entryRoomKey"] else "room_entered"
                elif trigger == "timer" and (encounter.get("delaySeconds") or 0) > 0:
                    wave.update(trigger="room_timer", countdownSeconds=encounter["delaySeconds"])
                elif trigger in ("attacked", "wave_cleared") and parent and parent < wave["waveIndex"]:
                    wave.update(trigger=trigger, prerequisite=parent)
                elif trigger == "proximity" and encounter.get("proximityRangeMeters"):
                    wave.update(trigger="proximity", rangeMeters=encounter["proximityRangeMeters"])
            if not entry["waves"]:
                dropped.append(key)
                continue
            entry.update((field, before[key][field]) for field in KEPT)
            catalogue.append((entry, layout))

    unique = {entry["dungeonID"]: (entry, layout) for entry, layout in catalogue}
    write_catalog(OUT, list(unique.values()), unique)
    count = lambda field: sum(len(entry[field]) for entry, _ in unique.values())
    print(f"{len(unique)} dungeons ({len(catalogue) - len(unique)} named twice), {count('rooms')} rooms, {count('gates')} gates, {count('waves')} waves, "
          f"{sum(wave['amount'] for entry, _ in unique.values() for wave in entry['waves'])} ships; no wave left: {dropped}")
    print("without a profile:", sorted(missing.items(), key=lambda pair: -pair[1])[:40], sum(missing.values()))


if __name__ == "__main__":
    main()
