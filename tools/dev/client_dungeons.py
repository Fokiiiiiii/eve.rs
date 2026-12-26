"""Reads the dungeons of an installed client with the client's own loader.

The client dir holds `tq` and `ResFiles`. The loader (`tq/bin64/dungeonsLoader.pyd`, run in its own Python 2.7 library) reads
`res:/staticdata/dungeons.fsdbinary`; so this runs on Windows, with a 64-bit Python.
"""

import ast
import ctypes
import json
import os
import pickle
import re
import tempfile

READER = r'''
import sys
sys.path[:] = [%(bin)r]
import dungeonsLoader
dungeons = dungeonsLoader.load(%(file)r)
def number(value):
    return None if value is None else int(value)
def field(row, name):
    return number(getattr(row, name, None))
wanted = %(wanted)r
def object_row(obj):
    row = (int(obj.objectID), int(obj.typeID), None if getattr(obj, 'radius', None) is None else float(obj.radius),
        [float(obj.position[axis]) for axis in range(3)])
    if not %(void)r:
        return row
    guard = getattr(obj, 'guardCommand', None)
    extra = dict((name, getattr(obj, name, None)) for name in ('localName', 'groupTag', 'yaw', 'pitch', 'roll'))
    if guard is not None:
        extra['guardCommand'] = dict((name, getattr(guard, name, None)) for name in
            ('objectTriggerSpawn', 'objectDelaySpawn', 'entityDelaySpawn', 'aggressionRange', 'orbitRange'))
    return row + (extra,)
out = open(%(out)r, 'wb')
for key in sorted(int(key) for key in dungeons.keys()):
    if wanted is not None and key not in wanted:
        continue
    dungeon = dungeons[key]
    gates = [(field(gate, 'fromObjectID'), field(gate, 'allowedShipsList'), field(gate, 'disallowedFittedTypesList'),
        [int(race) for race in getattr(gate, 'allowedShipRaces', None) or []]) for gate in dungeon.connections or []]
    rooms = []
    for room in dungeon.rooms.keys() if dungeon.rooms is not None else []:
        objects = dungeon.rooms[room].objects
        rooms.append((int(room), sorted(object_row(objects[key]) for key in objects.keys()) if objects is not None else []))
    out.write(repr({'id': key, 'difficulty': field(dungeon, 'difficulty'), 'archetype': field(dungeon, 'archetypeID'), 'faction': field(dungeon, 'factionID'),
        'name': field(dungeon, 'dungeonNameID'), 'entryType': field(dungeon, 'entryTypeID'), 'entryObject': field(dungeon, 'entryObjectID'),
        'gates': gates, 'rooms': sorted(rooms)}) + '\n')
out.close()
'''


def resource(client, name):
    """The file on disk of a `res:/` name."""
    with open(os.path.join(client, "tq", "resfileindex.txt"), encoding="utf-8") as handle:
        path = next(line.split(",")[1] for line in handle if line.lower().startswith(name + ","))
    return os.path.abspath(os.path.join(client, "ResFiles", path))


REWARDS_READER = r'''
import sys
sys.path[:] = [%(bin)r]
import groupRewardsLoader
tables = groupRewardsLoader.load(%(file)r)
out = open(%(out)r, 'wb')
for key in sorted(int(key) for key in tables.keys()):
    if key not in %(wanted)r:
        continue
    table = tables[key]
    # the rows of one reward type, each a number of players and what every one of them gets
    rows = [(int(part.rewardType), [(int(row.playerCount), int(row.quantity)) for row in part.entries]) for part in table.tables]
    out.write(repr({'id': key, 'corporation': int(table.rewardingNpcCorporationID), 'rewards': rows}) + '\n')
out.close()
'''

_python = None


def _run(client, reader, file, wanted, *, void=False):
    """The rows a reader writes. The client's Python is started once in a process and kept."""
    global _python
    binaries = os.path.abspath(os.path.join(client, "tq", "bin64"))
    if _python is None:
        os.add_dll_directory(binaries)
        _python = ctypes.CDLL(os.path.join(binaries, "python27.dll"))
        ctypes.c_int.in_dll(_python, "Py_NoSiteFlag").value = 1
        ctypes.c_int.in_dll(_python, "Py_IgnoreEnvironmentFlag").value = 1
        _python.Py_Initialize()
    with tempfile.TemporaryDirectory() as scratch:
        out = os.path.join(scratch, "rows.txt")
        code = reader % {"void": void, "bin": binaries, "file": resource(client, file), "wanted": None if wanted is None else sorted(wanted), "out": out}
        if _python.PyRun_SimpleString(code.encode("utf-8")) != 0:
            raise SystemExit(f"the client's loader could not read {file}")
        with open(out, encoding="utf-8") as handle:
            return {row["id"]: row for row in (ast.literal_eval(re.sub(r"(?<=\d)L\b", "", line)) for line in handle)}


def read(client, wanted=None, *, void=False):
    """The dungeons by id: every one, or those of `wanted`."""
    return _run(client, READER, "res:/staticdata/dungeons.fsdbinary", wanted, void=void)


VOID_READER = r'''
import sys
sys.path[:] = [%(bin)r]
import voidSpaceEncountersLoader
encounters = voidSpaceEncountersLoader.load(%(file)r)
out = open(%(out)r, 'wb')
for key in encounters.keys():
    row = encounters[key]
    result = dict((name, int(getattr(row, name))) for name in (
        'validShipTypeListID', 'numberOfPlayers', 'encounterDescriptionID',
        'shipRestrictionsDescriptionID', 'traceDescriptionTitleID', 'traceDescriptionID'))
    result.update(id=int(key), dungeonIDs=list(map(int, row.dungeonIDs)), nebulaGraphicIDs=list(map(int, row.nebulaGraphicIDs)))
    out.write(repr(result) + '\n')
out.close()
'''


def export_void_space(client, directory):
    """Write only the encounters and their rooms to the operator's client data directory."""
    encounters = _run(client, VOID_READER, "res:/staticdata/voidspaceencounters.fsdbinary", None)
    messages = texts(client)
    for row in encounters.values():
        for field in ("encounterDescriptionID", "shipRestrictionsDescriptionID", "traceDescriptionTitleID", "traceDescriptionID"):
            row[field + "_text"] = messages.get(row[field])
    wanted = {key for row in encounters.values() for key in row["dungeonIDs"]}
    dungeons = {}
    for key, dungeon in read(client, wanted, void=True).items():
        rooms = {}
        for room, objects in dungeon["rooms"]:
            rooms[room] = {"objects": {obj: dict(objectID=obj, typeID=kind, radius=radius,
                position=dict(zip("xyz", pos)), **details) for obj, kind, radius, pos, details in objects}}
        dungeons[key] = {"entryObjectID": dungeon["entryObject"], "rooms": rooms}
    with open(os.path.join(directory, "void-space.json"), "w", encoding="utf-8") as handle:
        json.dump({"encounters": encounters, "dungeons": dungeons}, handle, separators=(",", ":"), allow_nan=False)


def reward_tables(client, wanted):
    """The group reward tables of `wanted` by id: the corporation that pays, and (reward type, [(player count, quantity)]) rows."""
    return _run(client, REWARDS_READER, "res:/staticdata/grouprewards.fsdbinary", wanted)


class _Plain(pickle.Unpickler):
    """Reads a pickle of plain values: a class in it is refused, so nothing of it runs."""

    def find_class(self, module, name):
        raise pickle.UnpicklingError(f"{module}.{name} in a text file")


def texts(client):
    """The client's English texts by message id."""
    with open(resource(client, "res:/localizationfsd/localization_fsd_en-us.pickle"), "rb") as handle:
        _, messages = _Plain(handle, encoding="utf-8").load()
    return {key: message[0] for key, message in messages.items()}


if __name__ == "__main__":
    import argparse

    parser = argparse.ArgumentParser(description="Extract Void Space rooms into the operator's client data directory.")
    parser.add_argument("client")
    parser.add_argument("directory")
    args = parser.parse_args()
    export_void_space(args.client, args.directory)
