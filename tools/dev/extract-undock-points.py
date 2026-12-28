#!/usr/bin/env python3
"""Writes crates/eve-space/data/undock_points.json: where a ship leaves each type of station and structure.

    python tools/dev/extract-undock-points.py <client dir> <sde-jsonl dir>

The SDE says where a station is but not where its ships come out. The client does: the graphic of a type names a graphic location, whose directional
locators (`graphicLocations`) are in the model's own frame, in metres. This keeps the undock points of them (`undockPoint`, `undockPointSmall`,
`undockPointLarge`, `undockPointCapital`, `undockPointSupercapital`), in the client's order, because the first that suits the ship is the one that is used.
"""

import json
import os
import sys

import client_dungeons
from dungeon_rooms import rows

OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "crates", "eve-space", "data", "undock_points.json")
STATION_GROUPS = (15, 4736)
STRUCTURE_CATEGORY = 65

LOCATIONS_READER = r'''
import sys
sys.path[:] = [%(bin)r]
import graphicLocationsLoader
places = graphicLocationsLoader.load(%(file)r)
out = open(%(out)r, 'wb')
for key in places.keys():
    points = [[str(point.category)] + [[round(float(vector[axis]), 5) + 0.0 for axis in range(3)] for vector in (point.position, point.direction)]
        for point in getattr(places[key], 'directionalLocators', None) or [] if str(point.category).startswith('undockPoint')]
    out.write(repr({'id': int(key), 'points': points}) + '\n')
out.close()
'''

GRAPHICS_READER = r'''
import sys
sys.path[:] = [%(bin)r]
import graphicIDsLoader
graphics = graphicIDsLoader.load(%(file)r)
out = open(%(out)r, 'wb')
for key in graphics.keys():
    place = getattr(graphics[key], 'graphicLocationID', None)
    if place is not None:
        out.write(repr({'id': int(key), 'place': int(place)}) + '\n')
out.close()
'''


def main():
    client, sde = sys.argv[1:3]
    places = client_dungeons._run(client, LOCATIONS_READER, "res:/staticdata/graphiclocations.fsdbinary", None)
    graphics = client_dungeons._run(client, GRAPHICS_READER, "res:/staticdata/graphicids.fsdbinary", None)
    types, groups = rows(sde, "types"), rows(sde, "groups")
    stations = {}
    for key, row in sorted(types.items()):
        if row["groupID"] not in STATION_GROUPS and groups[row["groupID"]]["categoryID"] != STRUCTURE_CATEGORY:
            continue
        graphic = graphics.get(row.get("graphicID"))
        points = places[graphic["place"]]["points"] if graphic and graphic["place"] in places else []
        if points:
            stations[str(key)] = points
    out = {
        "source": "graphicLocations of the client, by the graphic of each station and structure type (tools/dev/extract-undock-points.py)",
        "note": "per station type: [category, position (x, y, z) in the model's frame in metres, direction], in the client's order",
        "stations": stations,
    }
    with open(OUT, "w", encoding="utf-8", newline="\n") as handle:
        json.dump(out, handle, separators=(",", ":"))
        handle.write("\n")
    print(f"{len(stations)} station types, {sum(len(v) for v in stations.values())} undock points -> {os.path.normpath(OUT)}")


if __name__ == "__main__":
    main()
