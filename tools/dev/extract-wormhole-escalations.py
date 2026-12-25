#!/usr/bin/env python3
"""Writes the escalations of the C5 and C6 wormhole sites:

    dotnet/src/Eve.Services.Space/Sites/Data/wormhole-escalations.json
    dotnet/src/Eve.Npc/Data/wormhole_escalation_npc_authority.json

    tools/dev/extract-wormhole-escalations.py /path/to/evejs

The first file holds which ships a capital ship near a site brings, how many of them, and which Drifter answers an attack on the relay. The facts come from the EveJS
content pack evejs-wormhole-sites-1.3.2.json, the profiles and the loot from its npcProfiles.json and npcEncounters.json.
"""

import glob
import json
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
SRC = os.path.join(HERE, "..", "..", "dotnet", "src")
SITES = os.path.join(SRC, "Eve.Services.Space", "Sites", "Data", "wormhole-escalations.json")
NPCS = os.path.join(SRC, "Eve.Npc", "Data", "wormhole_escalation_npc_authority.json")
RELAY = "wormhole_transmission_relay"


def find(root, name):
    found = [path for path in glob.glob(os.path.join(root, "**", name), recursive=True) if "node_modules" not in path]
    if not found:
        raise SystemExit(f"{name} is not under {root}")
    return found


def rows_with(node, key, wanted):
    """Every object below node whose value of key is one of wanted."""
    if isinstance(node, dict):
        if node.get(key) in wanted:
            yield node
        for value in node.values():
            yield from rows_with(value, key, wanted)
    elif isinstance(node, list):
        for value in node:
            yield from rows_with(value, key, wanted)


def write(path, document):
    with open(path, "w", encoding="utf-8", newline="\n") as handle:
        json.dump(document, handle, indent=1, ensure_ascii=False)
        handle.write("\n")
    print(f"wrote {os.path.normpath(path)}")


def main():
    root = sys.argv[1]
    with open(find(root, "evejs-wormhole-sites-1.3.2.json")[0], encoding="utf-8") as handle:
        templates = json.load(handle)["payload"]["dungeon"]["templatesByID"].values()
    sites, rules = {}, []
    for template in templates:
        encounters = {e["key"]: e for e in template.get("wormholeAuthoring", {}).get("populationHints", {}).get("encounters", [])}
        capital = encounters.get("capital_escalation")
        if capital is None:
            continue
        relay, drifter = encounters["transmission_relay"], encounters["relay_drifter"]
        response = drifter["spawnVariants"][0]
        rules.append({
            "shipGroups": capital["proximityShipGroupIDs"],
            "rangeMeters": capital["proximityRangeMeters"],
            "capitalProfile": capital["spawnEntries"][0]["profileID"],
            "relayType": relay["spawnEntries"][0]["typeID"],
            "relayProfile": RELAY,
            "drifterProfile": drifter["spawnEntries"][0]["profileID"],
            "responseProfile": response["spawnEntries"][0]["profileID"],
        })
        sites[f"wormhole-{template['sourceDungeonID']}"] = capital["amount"]
    if any(rule != rules[0] for rule in rules):
        raise SystemExit("the sites do not share one rule")
    write(SITES, {**rules[0], "capitalNpcs": dict(sorted(sites.items()))})

    wanted = [rules[0]["capitalProfile"], rules[0]["drifterProfile"], rules[0]["responseProfile"]]
    names = {37472: "Upgraded Avenger", 37473: "Drifter Response Battleship", 86498: "Drifter Recon Battleship"}
    sources = [json.load(open(path, encoding="utf-8")) for name in ("npcProfiles.json", "npcEncounters.json") for path in find(root, name)]
    profiles, loot = [], []
    for profile_id in wanted:
        row = next(row for source in sources for row in rows_with(source, "profileID", [profile_id]) if "lootTableID" in row)
        table_id = row["lootTableID"]
        table = next(table for source in sources for key in ("lootTableID", "id") for table in rows_with(source, key, [table_id])
                     if table.get("guaranteedEntries"))
        name = names[row["sourceTypeID"]]
        profiles.append({
            "id": profile_id, "name": name, "aliases": row["aliases"], "entityType": "npc", "shipTypeID": row["sourceTypeID"], "corporationID": row["corporationID"],
            "allianceID": 0, "factionID": row["factionID"], "loadoutID": "wormhole_escalation_loadout", "lootTableID": table_id, "shipNameTemplate": name,
            "securityStatus": row["securityStatus"], "bounty": 0, "spawnDistanceMeters": 20000,
        })
        loot.append({"id": table_id, "mode": "rule", "minEntries": 0, "maxEntries": 0, "selectors": [], "guaranteedEntries": table["guaranteedEntries"]})
    profiles.append({
        "id": RELAY, "name": "Decloaked Transmission Relay", "aliases": [], "entityType": "npc", "shipTypeID": rules[0]["relayType"], "corporationID": 0, "allianceID": 0,
        "factionID": 500021, "loadoutID": "wormhole_escalation_loadout", "lootTableID": "", "shipNameTemplate": "Decloaked Transmission Relay", "securityStatus": 0,
        "bounty": 0, "spawnDistanceMeters": 5000,
    })
    write(NPCS, {
        "profiles": profiles,
        "loadouts": [{"id": "wormhole_escalation_loadout", "name": "Native attributes of the hull", "modules": [], "charges": []}],
        "pools": [], "lootTables": loot,
    })


if __name__ == "__main__":
    main()
