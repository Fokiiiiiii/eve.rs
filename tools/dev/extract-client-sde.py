#!/usr/bin/env python3
"""Build the embedded copies of the V24.01 client static data that the server reads.

    EVE_CLIENT_SDE_DIR=<client export dir> python3 -I tools/dev/extract-client-sde.py
    python3 -I tools/dev/extract-client-sde.py <client export dir> [<repo root>]

For a private graph export, load this module inside the client Python runtime and
call export_node_graphs(directory), or use --node-graphs <directory> there.
The graph file is never embedded. The directory must be outside the checkout.
For AIR loans, use --academy-ships <directory> in the same runtime to write
academyShipAuthority.json to the host's EVE_CLIENT_SDE_DIR.

Reads native/solarsystemcontent, native/spacecomponentsbytype, native/systems and native/missions (gzipped JSONL) and
metadata/summary.json (clientBuild). Writes an NPC flag map with its source build and four gzipped JSONL files. Each
JSONL file has a first-line header with the build, source file and generator, then one row per line, sorted by key. A row keeps only the fields listed in
its header, in the export's own shape, so the server's loaders read the embedded copy and the export the same way:

  dotnet/src/Eve.Universe/Data/client-solarsystemcontent.jsonl.gz     disallowCyno, disallowScanning, stargates (allowedShipsTypeListID)
  dotnet/src/Eve.Universe/Data/client-spacecomponentsbytype.jsonl.gz  alignmentBasedToll, deployBlocker and Ansiblex zone multipliers
  dotnet/src/Eve.Universe/Data/client-npc-crimewatch.json            enforceCriminalFlag and enforceSuspectFlag by type ID
  dotnet/src/Eve.Universe/Data/client-systems.jsonl.gz                solarSystemID, wormholeClassID
  dotnet/src/Eve.Services.Core/Data/client-missions.jsonl.gz          contentTemplate, messages (localization IDs only)

No localized text is copied: the messages carry the IDs only. The output is deterministic (sorted keys and rows, gzip
mtime 0): the same export always gives the same bytes. The server reads EVE_CLIENT_SDE_DIR, when it is set and holds a
file, instead of the embedded copy; this script is how the copies are refreshed for a new build.
"""
import gzip
import io
import json
import os
import sys

GENERATOR = "tools/dev/extract-client-sde.py"
WORMHOLE_SPACE = range(31000000, 32000000) if sys.version_info[0] >= 3 else xrange(31000000, 32000000)
TOLL_FIELDS = ("pricePerKilo", "exponent", "fixedAddition", "minCost", "alignedDiscountMultiplier", "alignmentRestrictionList")
BLOCK_FIELDS = ("blockAnchorWarpBubbles", "blockStructures")

def rows(path):
    with gzip.open(path, "rt", encoding="utf-8") as handle:
        for line in handle:
            if line.strip():
                yield json.loads(line)

def solarsystemcontent(path):
    out = []
    for row in rows(path):
        kept = {"_key": row["_key"]}
        for flag in ("disallowCyno", "disallowScanning"):
            if row.get(flag) is True:
                kept[flag] = True
        gates = {gate: {"allowedShipsTypeListID": value["allowedShipsTypeListID"]}
                 for gate, value in (row.get("stargates") or {}).items() if "allowedShipsTypeListID" in value}
        if gates:
            kept["stargates"] = gates
        if len(kept) > 1:
            out.append(kept)
    return sorted(out, key=lambda r: r["_key"])

def spacecomponentsbytype(path):
    out = []
    npc_flags = {}
    for row in rows(path):
        kept = {"_key": row["_key"]}
        toll = row.get("alignmentBasedToll")
        if isinstance(toll, dict):
            kept["alignmentBasedToll"] = {field: toll[field] for field in TOLL_FIELDS if field in toll}
        blocker = row.get("deployBlocker")
        if isinstance(blocker, dict):
            kept["deployBlocker"] = {name: {"range": blocker[name]["range"]} for name in BLOCK_FIELDS
                                     if isinstance(blocker.get(name), dict) and "range" in blocker[name]}
        jump_bridge = row.get("structureJumpBridge")
        if isinstance(jump_bridge, dict):
            kept["structureJumpBridge"] = {
                key: jump_bridge[key] for key in (f"zone{i}Modifier" for i in range(1, 6)) if key in jump_bridge
            }
        enforcement = row.get("enforceCriminalFlag")
        if isinstance(enforcement, dict):
            if enforcement.get("enforceCriminalFlag") is True:
                npc_flags[row["_key"]] = True
            elif enforcement.get("enforceSuspectFlag") is True:
                npc_flags[row["_key"]] = False
        if len(kept) > 1:
            out.append(kept)
    return sorted(out, key=lambda r: r["_key"]), dict(sorted(npc_flags.items()))

def systems(path):
    out = []
    for row in rows(path):
        if "wormholeClassID" in row:
            out.append({"solarSystemID": row["solarSystemID"], "wormholeClassID": row["wormholeClassID"]})
    # the server refuses a J-space system without a class; the copy must hold one for every J-space system
    jspace = {row["solarSystemID"] for row in rows(path) if row["solarSystemID"] in WORMHOLE_SPACE}
    classed = {row["solarSystemID"] for row in out if row["solarSystemID"] in WORMHOLE_SPACE}
    if jspace != classed:
        sys.exit("{} J-space systems have no wormholeClassID in {}".format(len(jspace - classed), path))
    return sorted(out, key=lambda r: r["solarSystemID"])

def missions(path):
    out = []
    for row in rows(path):
        kept = {"_key": row["_key"]}
        if isinstance(row.get("contentTemplate"), str):
            kept["contentTemplate"] = row["contentTemplate"]
        if isinstance(row.get("messages"), dict):
            kept["messages"] = row["messages"]
        out.append(kept)
    return sorted(out, key=lambda r: r["_key"])

def write(target, build, source, description, fields, lines):
    header = {"_header": {"description": description, "build": build, "source": "V24.01 client static data, {}".format(source),
                          "generator": GENERATOR, "fields": fields, "rows": len(lines)}}
    text = "\n".join(json.dumps(line, sort_keys=True, separators=(",", ":")) for line in [header] + lines) + "\n"
    buffer = io.BytesIO()
    with gzip.GzipFile(filename="", mode="wb", fileobj=buffer, mtime=0, compresslevel=9) as handle:
        handle.write(text.encode("utf-8"))
    os.makedirs(os.path.dirname(target), exist_ok=True)
    with open(target, "wb") as handle:
        handle.write(buffer.getvalue())
    print("{}: {} rows, {} bytes".format(target, len(lines), len(buffer.getvalue())))

def export_node_graphs(directory):
    """Run inside the client Python runtime with the mounted FSD loaders."""
    from nodegraph.common.nodedata import get_node_graphs, get_node_types

    primitive = (bool, int, float, str)
    if sys.version_info[0] == 2:
        primitive += (long, unicode)

    def unpack(value):
        if value is None or isinstance(value, primitive):
            return value
        if hasattr(value, "iteritems"):
            return {str(key): unpack(item) for key, item in value.iteritems()}
        if hasattr(value, "items"):
            return {str(key): unpack(item) for key, item in value.items()}
        if hasattr(value, "_fields"):
            return {key: unpack(getattr(value, key)) for key in value._fields}
        if all(hasattr(value, axis) for axis in ("x", "y", "z")):
            return {axis: unpack(getattr(value, axis)) for axis in ("x", "y", "z")}
        if hasattr(value, "__iter__") and not isinstance(value, bytes):
            return [unpack(item) for item in value]
        fields = [name for name in dir(value) if not name.startswith("_")
                  and not callable(getattr(value, name))]
        if not fields:
            raise TypeError(type(value).__name__)
        return {name: unpack(getattr(value, name)) for name in fields}

    data = {"graphs": unpack(get_node_graphs()), "types": unpack(get_node_types())}
    if not data["graphs"] or not data["types"]:
        raise ValueError("Empty node graph export")
    for graph in data["graphs"].values():
        for node in graph["nodes"].values():
            if str(node["nodeType"]) not in data["types"]:
                raise ValueError("Unknown node type in client export")
            for key in ("nodeParameters", "atomParameters", "connections"):
                if node.get(key) is None:
                    node[key] = {}
    write_private_export(directory, "node-graphs.json", data)

def write_private_export(directory, filename, data):
    target = os.path.join(directory, filename)
    payload = json.dumps(data, separators=(",", ":")).encode("utf-8")
    with os.fdopen(os.open(target, os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_BINARY", 0), 0o600), "wb") as handle:
        handle.write(payload)

def export_academy_ships(directory):
    """Join the mounted client tables by fitting ID, as academyships/common/offer.py does."""
    from academyships.common.data import get_academy_ships
    from evefitting.storage import get_fitting_by_id

    def stacks(items):
        return [{"typeID": item.type_id, "amount": item.amount} for item in items]

    offers = []
    for fitting_id in sorted(get_academy_ships()):
        fitting = get_fitting_by_id(fitting_id)
        offers.append({"fittingID": fitting_id, "shipTypeID": fitting.ship_type_id,
                       "shouldOnlineModules": bool(fitting.should_online_modules),
                       "modules": stacks(fitting.modules), "cargo": stacks(fitting.cargo)})
    if not offers:
        raise ValueError("Empty academy ship export")
    write_private_export(directory, "academyShipAuthority.json", {"offers": offers})

def main():
    if sys.argv[1:2] == ["--academy-ships"]:
        export_academy_ships(sys.argv[2] if len(sys.argv) > 2 else os.environ["EVE_CLIENT_SDE_DIR"])
        return
    if sys.argv[1:2] == ["--node-graphs"]:
        export_node_graphs(sys.argv[2] if len(sys.argv) > 2 else os.environ["EVE_CLIENT_SDE_DIR"])
        return
    client = sys.argv[1] if len(sys.argv) > 1 else os.environ.get("EVE_CLIENT_SDE_DIR", "")
    if not client:
        sys.exit("usage: EVE_CLIENT_SDE_DIR=<client export dir> python3 -I tools/dev/extract-client-sde.py [<client export dir>] [<repo root>]")
    root = sys.argv[2] if len(sys.argv) > 2 else os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
    with open(os.path.join(client, "metadata", "summary.json"), encoding="utf-8") as handle:
        build = int(json.load(handle)["clientBuild"])
    native = os.path.join(client, "native")
    universe = os.path.join(root, "dotnet", "src", "Eve.Universe", "Data")
    core = os.path.join(root, "dotnet", "src", "Eve.Services.Core", "Data")

    solar = solarsystemcontent(os.path.join(native, "solarsystemcontent.jsonl.gz"))
    write(os.path.join(universe, "client-solarsystemcontent.jsonl.gz"), build, "native/solarsystemcontent.jsonl.gz",
          "Per-system flags disallowCyno and disallowScanning (only the systems that set one), and the allowed-ship type list of each stargate that has one.",
          ["_key", "disallowCyno", "disallowScanning", "stargates[].allowedShipsTypeListID"], solar)

    components, npc_flags = spacecomponentsbytype(os.path.join(native, "spacecomponentsbytype.jsonl.gz"))
    write(os.path.join(universe, "client-spacecomponentsbytype.jsonl.gz"), build, "native/spacecomponentsbytype.jsonl.gz",
          "Stargate type alignment tolls (alignmentBasedToll) and deploy blockers (the range of blockAnchorWarpBubbles and blockStructures), by type ID.",
          ["_key", "alignmentBasedToll.*", "deployBlocker.blockAnchorWarpBubbles.range", "deployBlocker.blockStructures.range"], components)
    with open(os.path.join(universe, "client-npc-crimewatch.json"), "w", encoding="utf-8", newline="\n") as handle:
        json.dump({"build": build, "source": "res:/staticdata/spaceComponentsByType.fsdbinary", "flags": npc_flags}, handle, indent=2)
        handle.write("\n")

    system_classes = systems(os.path.join(native, "systems.jsonl.gz"))
    write(os.path.join(universe, "client-systems.jsonl.gz"), build, "native/systems.jsonl.gz",
          "The wormhole class of each solar system that has one: J-space (31000000 to 31999999) and K-space classes 7 to 9 and the others.",
          ["solarSystemID", "wormholeClassID"], system_classes)

    mission_rows = missions(os.path.join(native, "missions.jsonl.gz"))
    write(os.path.join(core, "client-missions.jsonl.gz"), build, "native/missions.jsonl.gz",
          "Per mission: contentTemplate (the trade and mining kinds) and messages (the localization IDs of its texts; no text is copied).",
          ["_key", "contentTemplate", "messages"], mission_rows)

if __name__ == "__main__":
    main()
