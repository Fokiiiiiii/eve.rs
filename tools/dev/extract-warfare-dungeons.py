"""Writes the factional warfare complexes: their rooms and gates (`dungeons-warfare.json` of the dungeon catalogue) and their rules (`complexes.json`).

    python extract-warfare-dungeons.py <client folder> <static data folder> <content packs folder>

The rooms, the gate, its place and the place of the capture point are the client's (`client_dungeons.py`). The capture time, the pilots paid in full, the
points, the guards and the times between two of them are facts of the content pack. A complex has no waves: its guards come and come back by its rules.
"""

import json
import os
import sys

import client_dungeons
from dungeon_rooms import CATALOG, DOTNET, Npcs, dungeon_of, hulls, objects_of, pack, rooms_by_object, rows, write_catalog

RULES = os.path.join(DOTNET, "Eve.FactionWarfare", "Data", "complexes.json")
CAPTURE_POINT = 922
SIZES = ("scout", "small", "medium", "large", "moderate", "open")


def main():
    client, sde, packs = sys.argv[1:4]
    types = rows(sde, "types")
    dungeons, npcs = client_dungeons.read(client), Npcs(types, rows(sde, "groups"), hulls(rows(sde, "typeDogma")))
    before = set()
    for name in ("dungeons-01.json", "dungeons-02.json"):
        with open(os.path.join(CATALOG, name), encoding="utf-8") as handle:
            before.update(entry["dungeonID"] for entry in json.load(handle)["dungeons"])
    catalogue, rules = [], []
    for template in pack(packs, "fw-complexes"):
        policy, dungeon = template["fwCapturePolicy"], dungeons[template["provenance"]["sourceDungeonID"]]
        point, = (entry for entry in objects_of(dungeon) if types[entry[1]]["groupID"] == CAPTURE_POINT)
        room, gates = rooms_by_object(dungeon)[point[0]], [gate[0] for gate in dungeon["gates"]]
        leads = {"siteSceneProfile": {"gateProfiles": [{"id": gate, "policy": {"destinationRoomKey": f"room:{room}"}} for gate in gates]}}
        entry, layout = dungeon_of(dungeon, leads, [])
        assert len(entry["rooms"]) == len(gates) + 1 and any(place["roomID"] == room for place in entry["rooms"]), dungeon["id"]
        entry.update(siteKind="anomaly", completionMode="capture")
        catalogue.append((entry, layout))

        guards = {faction: npcs.of_type[policy["npcTypes"][str(faction)]] for faction in policy["factions"]}
        assert npcs.whole.issuperset(guards.values()), guards
        again = policy.get("npcRespawnMsByRole") or dict.fromkeys(("occupier", "opponent"), policy["npcRespawnMs"])
        replaced = policy["replacementDelayMsByState"]
        rules.append({
            "dungeonID": dungeon["id"], "name": template["resolvedName"], "size": template["spawnFamilyKey"].rsplit("_", 1)[1], "factionID": dungeon["faction"],
            "states": policy["operationalStates"], "requiredStates": policy.get("requiredOperationalStates") or [],
            "captureSeconds": policy["captureMs"] // 1000, "capacity": policy["capacity"], "loyaltyPoints": policy["lp"], "victoryPoints": policy["vp"],
            "guards": [{"factionID": faction, "profileID": profile} for faction, profile in guards.items()],
            "guardCount": policy["npcCount"], "guardDeaths": policy["npcWaves"],
            "occupierGuardSeconds": again["occupier"] // 1000, "opponentGuardSeconds": again["opponent"] // 1000,
            "replacementSeconds": {state: replaced[state] // 1000 for state in ("FL", "SL", "BL")},
            "capturePoint": [round(value, 1) for value in point[3]],
        })
    assert {rule["size"] for rule in rules} == set(SIZES)
    unique = {entry["dungeonID"] for entry, _ in catalogue}
    assert len(unique) == len(catalogue)
    write_catalog(os.path.join(CATALOG, "dungeons-warfare.json"), catalogue, unique & before)
    rules.sort(key=lambda rule: rule["dungeonID"])
    os.makedirs(os.path.dirname(RULES), exist_ok=True)
    with open(RULES, "w", encoding="utf-8", newline="\n") as handle:
        handle.write("[\n" + ",\n".join(json.dumps(rule, separators=(",", ":")) for rule in rules) + "\n]\n")
    print(f"{len(unique)} dungeons ({len(unique & before)} of an earlier file), {sum(len(entry['rooms']) for entry, _ in catalogue)} rooms, "
          f"{sum(len(entry['gates']) for entry, _ in catalogue)} gates")


if __name__ == "__main__":
    main()
