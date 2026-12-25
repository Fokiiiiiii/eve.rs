"""Writes the sites of the Sansha incursions (`dungeons-incursions.json` of the dungeon catalogue): their rooms, gates and waves.

    python extract-incursion-dungeons.py <client folder> <static data folder> <content packs folder>

The rooms, the gates and the types in them are the client's (`client_dungeons.py`); which ships come in which room and where a gate leads are facts of the
content pack. What the pack does not have (the props, the loot profiles) stays as the earlier files of the catalogue give it. A wave comes when the waves before
it are done: the pack's other triggers (a room entered, seconds after that) have no form in the wave runtime.
"""

import json
import os
import sys

import client_dungeons
from dungeon_rooms import CATALOG, Npcs, dungeon_of, hulls, pack, rows, write_catalog

OUT = os.path.join(CATALOG, "dungeons-incursions.json")
FINAL_ENCOUNTER = 64  # the archetype of the sites of a mothership
KEPT = ("completionMode", "resources", "props", "containers", "hazards", "miningLocks", "lootProfiles", "siteFamily", "siteKind")


def waves_of(encounter, npcs, final):
    """The waves of an encounter. A mothership comes alone after its escorts: what is left of a wave is made again from its first ships, and must not hold her again."""
    counts, last = {}, []
    for entry in encounter["spawnEntries"]:
        profile = entry.get("profileID") or npcs.of_type.get(entry["typeID"])
        if profile not in npcs.whole:
            sys.exit(f"{encounter['label']}: no profile for {entry}")
        if final and entry.get("incursionActorRole") == "terminal":
            last.append({"query": profile, "amount": 1})
        else:
            counts[profile] = counts.get(profile, 0) + 1
    if sum(counts.values()) + len(last) != encounter["amount"] or final and len(last) != 1:
        sys.exit(f"{encounter['label']}: {encounter['amount']} ships asked for, {counts} and {last} found")
    return [{"amount": sum(counts.values()), "profileCounts": [{"profileId": profile, "count": count} for profile, count in counts.items()]}] + last


def main():
    client, sde, packs = sys.argv[1:4]
    dungeons, npcs = client_dungeons.read(client), Npcs(rows(sde, "types"), rows(sde, "groups"), hulls(rows(sde, "typeDogma")))
    before = {}
    for name in ("dungeons-01.json", "dungeons-02.json"):
        with open(os.path.join(CATALOG, name), encoding="utf-8") as handle:
            before.update((entry["dungeonID"], entry) for entry in json.load(handle)["dungeons"])
    catalogue = []
    for template in pack(packs, "incursions"):
        key = template["sourceDungeonID"]
        dungeon = dungeons[key]
        encounters = template["populationHints"]["encounters"]
        waves = [(encounter["roomKey"], wave) for encounter in encounters for wave in waves_of(encounter, npcs, dungeon["archetype"] == FINAL_ENCOUNTER)]
        gates = [{"id": gate["dunObjectID"], "policy": {"destinationRoomKey": gate["destinationRoomKey"]}} for gate in template["siteSceneProfile"].get("gateProfiles") or []]
        entry, layout = dungeon_of(dungeon, {"siteSceneProfile": {"gateProfiles": gates}}, waves)
        if len(entry["waves"]) != len(waves) or len(entry["gates"]) != len(gates):
            sys.exit(f"dungeon {key}: a wave or a gate is in a room that cannot be entered")
        entry.update((field, before[key][field]) for field in KEPT)
        catalogue.append((entry, layout))
    write_catalog(OUT, catalogue, [entry["dungeonID"] for entry, _ in catalogue])
    count = lambda field: sum(len(entry[field]) for entry, _ in catalogue)
    print(f"{len(catalogue)} dungeons, {count('rooms')} rooms, {count('gates')} gates, {count('waves')} waves, "
          f"{sum(wave['amount'] for entry, _ in catalogue for wave in entry['waves'])} ships")


if __name__ == "__main__":
    main()
