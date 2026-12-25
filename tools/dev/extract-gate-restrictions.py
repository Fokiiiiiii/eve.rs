#!/usr/bin/env python3
"""Writes dotnet/src/Eve.Dungeons/Data/catalog/v1/gate-restrictions.json: which ships an acceleration gate of a dungeon takes.

    python tools/dev/extract-gate-restrictions.py <client dir>

The gates of a dungeon are the `connections` of the client's dungeon data (see client_dungeons.py; the official static data leaves them out). `ships` and
`fitted` are ids of type lists of the static data (`typeLists`): the ships the gate takes, and the types a ship must not have fitted. A gate with none of
the three fields takes every ship but those of the client's default list.
"""

import json
import os
import sys

import client_dungeons

OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "dotnet", "src", "Eve.Dungeons", "Data", "catalog", "v1", "gate-restrictions.json")


def gate_of(gate):
    name, ships, fitted, races = gate
    return {"objectID": name, **({"ships": ships} if ships else {}), **({"fitted": fitted} if fitted else {}), **({"races": sorted(races)} if races else {})}


def main():
    dungeons = [{"dungeonID": key, "gates": [gate_of(gate) for gate in dungeon["gates"]]} for key, dungeon in client_dungeons.read(sys.argv[1]).items() if dungeon["gates"]]
    with open(OUT, "w", encoding="utf-8", newline="\n") as handle:
        handle.write('{"schema":"eve.dungeon-catalog.gate-restrictions.v1","dungeons":[\n')
        handle.write(",\n".join(json.dumps(dungeon, separators=(",", ":")) for dungeon in dungeons) + "\n]}\n")
    print(f"wrote the gates of {len(dungeons)} dungeons, {sum(len(gate) > 1 for dungeon in dungeons for gate in dungeon['gates'])} of them restricted")


if __name__ == "__main__":
    main()
