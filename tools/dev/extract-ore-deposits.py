#!/usr/bin/env python3
"""Writes dotnet/src/Eve.Services.Space/Sites/Data/sov-ore-site-templates.json: the ore and Mercoxit deposits that the prospecting arrays of a
sovereignty hub supply.

    python tools/dev/extract-ore-deposits.py <client dir> <sde-jsonl dir> [--check]

The client dir holds `tq` and `ResFiles` of an installed client. Its own loader (`tq/bin64/dungeonsLoader.pyd`, run in its own Python 2.7 library) reads
`res:/staticdata/dungeons.fsdbinary`; so this runs on Windows, with a 64-bit Python. The names come from the official static data of the same build.
A rock is an object of a type of the asteroid category. For such an object the client's `radius` is the quantity of ore, not a size; --check compares
that reading with the deposits of wormhole-site-templates.json, which came from another source.
"""

import json
import os
import sys

import client_dungeons

HERE = os.path.dirname(os.path.abspath(__file__))
DATA = os.path.join(HERE, "..", "..", "dotnet", "src", "Eve.Services.Space", "Sites", "Data")
ASTEROIDS = 25
DEPOSITS = [
    12245, 10778, 13440, 12982,  # Veldspar: small, medium (two), large
    12246, 10828, 12985,  # Mordunium
    12247, 10829, 12990,  # Kylixium
    12248, 10832, 12991,  # Griemeer
    12249, 10833, 12999,  # Nocxite
    12250, 10834, 13001,  # Hezorime
    12251, 10882, 13002,  # Ueganite
    1557, 1556, 12986,  # Mercoxit: average, large, enormous
]

def rows(sde, table):
    with open(os.path.join(sde, table + ".jsonl"), encoding="utf-8") as handle:
        return {row["_key"]: row for row in map(json.loads, handle)}


def read_dungeons(client, wanted):
    return {key: (key, dungeon["difficulty"], dungeon["archetype"], dungeon["faction"], dungeon["name"], dungeon["entryType"],
        sorted(entry for _, objects in dungeon["rooms"] for entry in objects if entry[2] is not None)) for key, dungeon in client_dungeons.read(client, wanted).items()}


def template_of(dungeon, names, types, groups):
    key, difficulty, archetype, faction, name_id, entry, objects = dungeon
    rocks = [entry for entry in objects if groups[types[entry[1]]["groupID"]]["categoryID"] == ASTEROIDS]
    if not rocks:
        raise SystemExit(f"dungeon {key} has no rock")
    centre = [sum(rock[3][axis] for rock in rocks) / len(rocks) for axis in range(3)]
    return {
        "id": f"ore-{key}", "dungeonId": key, "name": names[key]["name"]["en"], "kind": "anomaly", "family": "ore", "difficulty": difficulty,
        "bands": ["sovereignty"], "archetypeId": archetype, "factionId": faction, "dungeonNameId": name_id, "entryObjectTypeId": entry,
        "waves": [], "containers": [],
        "rocks": [{"typeId": rock[1], "quantity": round(rock[2]), "offset": [round(rock[3][axis] - centre[axis], 1) for axis in range(3)]} for rock in rocks],
    }


def main():
    client, sde = sys.argv[1:3]
    names, types, groups = rows(sde, "dungeons"), rows(sde, "types"), rows(sde, "groups")
    known = []
    if "--check" in sys.argv:
        with open(os.path.join(DATA, "wormhole-site-templates.json"), encoding="utf-8") as handle:
            known = [site for site in json.load(handle)["templates"] if site.get("rocks")]
    dungeons = read_dungeons(client, DEPOSITS + [site["dungeonId"] for site in known])
    for site in known:
        mine = template_of(dungeons[site["dungeonId"]], names, types, groups)["rocks"]
        same = sorted((r["typeId"], r["quantity"]) for r in mine) == sorted((r["typeId"], r["quantity"]) for r in site["rocks"])
        print(f"{site['name']}: {'same' if same else 'DIFFERENT'} ({len(mine)} and {len(site['rocks'])} rocks)")
    with open(os.path.join(DATA, "sov-ore-site-templates.json"), "w", encoding="utf-8", newline="\n") as handle:
        handle.write('{"templates": [\n' + ",\n".join(json.dumps(template_of(dungeons[key], names, types, groups), ensure_ascii=False) for key in DEPOSITS) + "\n]}\n")
    print(f"wrote {len(DEPOSITS)} deposits")


if __name__ == "__main__":
    main()
