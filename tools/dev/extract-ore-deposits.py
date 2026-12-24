#!/usr/bin/env python3
"""Writes dotnet/src/Eve.Services.Space/Sites/Data/sov-ore-site-templates.json: the ore and Mercoxit deposits that the prospecting arrays of a
sovereignty hub supply.

    python tools/dev/extract-ore-deposits.py <client dir> <sde-jsonl dir> [--check]

The client dir holds `tq` and `ResFiles` of an installed client. Its own loader (`tq/bin64/dungeonsLoader.pyd`, run in its own Python 2.7 library) reads
`res:/staticdata/dungeons.fsdbinary`; so this runs on Windows, with a 64-bit Python. The names come from the official static data of the same build.
A rock is an object of a type of the asteroid category. For such an object the client's `radius` is the quantity of ore, not a size; --check compares
that reading with the deposits of wormhole-site-templates.json, which came from another source.
"""

import ast
import ctypes
import json
import os
import re
import sys
import tempfile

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

READER = r'''
import sys
sys.path[:] = [%(bin)r]
import dungeonsLoader
dungeons = dungeonsLoader.load(%(file)r)
def number(value):
    return None if value is None else int(value)
found = []
for key in %(wanted)r:
    dungeon = dungeons[key]
    objects = []
    for room in dungeon.rooms.keys():
        inside = dungeon.rooms[room].objects
        for object in inside.keys():
            object = inside[object]
            if hasattr(object, 'radius') and object.radius is not None:
                objects.append((int(object.objectID), int(object.typeID), float(object.radius), [float(object.position[i]) for i in range(3)]))
    found.append((key, int(dungeon.difficulty), int(dungeon.archetypeID), number(getattr(dungeon, 'factionID', None)), int(dungeon.dungeonNameID),
        number(getattr(dungeon, 'entryTypeID', None)), sorted(objects)))
out = open(%(out)r, 'wb')
out.write(repr(found))
out.close()
'''


def rows(sde, table):
    with open(os.path.join(sde, table + ".jsonl"), encoding="utf-8") as handle:
        return {row["_key"]: row for row in map(json.loads, handle)}


def read_dungeons(client, wanted):
    with open(os.path.join(client, "tq", "resfileindex.txt"), encoding="utf-8") as handle:
        path = next(line.split(",")[1] for line in handle if line.lower().startswith("res:/staticdata/dungeons.fsdbinary,"))
    binaries = os.path.abspath(os.path.join(client, "tq", "bin64"))
    os.add_dll_directory(binaries)
    python = ctypes.CDLL(os.path.join(binaries, "python27.dll"))
    ctypes.c_int.in_dll(python, "Py_NoSiteFlag").value = 1
    ctypes.c_int.in_dll(python, "Py_IgnoreEnvironmentFlag").value = 1
    python.Py_Initialize()
    with tempfile.TemporaryDirectory() as scratch:
        out = os.path.join(scratch, "dungeons.txt")
        code = READER % {"bin": binaries, "file": os.path.abspath(os.path.join(client, "ResFiles", path)), "wanted": wanted, "out": out}
        if python.PyRun_SimpleString(code.encode("utf-8")) != 0:
            raise SystemExit("the client's loader could not read the dungeons")
        with open(out, encoding="utf-8") as handle:
            return ast.literal_eval(re.sub(r"(?<=\d)L\b", "", handle.read()))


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
    dungeons = {dungeon[0]: dungeon for dungeon in read_dungeons(client, DEPOSITS + [site["dungeonId"] for site in known])}
    for site in known:
        mine = template_of(dungeons[site["dungeonId"]], names, types, groups)["rocks"]
        same = sorted((r["typeId"], r["quantity"]) for r in mine) == sorted((r["typeId"], r["quantity"]) for r in site["rocks"])
        print(f"{site['name']}: {'same' if same else 'DIFFERENT'} ({len(mine)} and {len(site['rocks'])} rocks)")
    with open(os.path.join(DATA, "sov-ore-site-templates.json"), "w", encoding="utf-8", newline="\n") as handle:
        handle.write('{"templates": [\n' + ",\n".join(json.dumps(template_of(dungeons[key], names, types, groups), ensure_ascii=False) for key in DEPOSITS) + "\n]}\n")
    print(f"wrote {len(DEPOSITS)} deposits")


if __name__ == "__main__":
    main()
