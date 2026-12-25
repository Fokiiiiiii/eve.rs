"""Reads the dungeons of an installed client with the client's own loader.

The client dir holds `tq` and `ResFiles`. The loader (`tq/bin64/dungeonsLoader.pyd`, run in its own Python 2.7 library) reads
`res:/staticdata/dungeons.fsdbinary`; so this runs on Windows, with a 64-bit Python.
"""

import ast
import ctypes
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
        rooms.append((int(room), sorted((int(objects[key].objectID), int(objects[key].typeID),
            None if getattr(objects[key], 'radius', None) is None else float(objects[key].radius),
            [float(objects[key].position[axis]) for axis in range(3)]) for key in objects.keys()) if objects is not None else []))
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


def _run(client, reader, file, wanted):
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
        code = reader % {"bin": binaries, "file": resource(client, file), "wanted": None if wanted is None else sorted(wanted), "out": out}
        if _python.PyRun_SimpleString(code.encode("utf-8")) != 0:
            raise SystemExit(f"the client's loader could not read {file}")
        with open(out, encoding="utf-8") as handle:
            return {row["id"]: row for row in (ast.literal_eval(re.sub(r"(?<=\d)L\b", "", line)) for line in handle)}


def read(client, wanted=None):
    """The dungeons by id: every one, or those of `wanted`."""
    return _run(client, READER, "res:/staticdata/dungeons.fsdbinary", wanted)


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
