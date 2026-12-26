"""Writes the Homefront operations (`Homefront/Data/homefront.json` of Eve.Services.Space): what the runtime of the operations needs beside the dungeons themselves.

    python tools/dev/extract-homefront.py <client dir> <sde-jsonl dir> <evejs content packs dir>

The rooms and gates of the 24 dungeons are in the dungeon catalogue (`extract-event-dungeons.py`). Here, per dungeon: the family, the empire, the time, the pilots that are paid,
the hostiles by role (the pack's), the objects of the objective (the client's types and places in the operation room; which object is one is the pack's), and the reward tables
(the client's `groupRewards`; which table an operation has is the pack's).
"""

import json
import os
import sys

import client_dungeons
from dungeon_rooms import DOTNET, Npcs, hulls, pack, rows

TARGET = os.path.join(DOTNET, "Eve.Services.Space", "Homefront", "Data", "homefront.json")
ISK = 2
# the tables of the region Exordium by empire (the reference's choice): half of what the others pay
EXORDIUM = {"metaliminal_meteoroid": (205, 208, 210, 212), "three": (192, 193, 196, 198), "five": (185, 188, 190, 191)}
EMPIRES = ("Amarr", "Caldari", "Gallente", "Minmatar")


def main():
    client, sde, packs = sys.argv[1:4]
    types, groups, dogma = rows(sde, "types"), rows(sde, "groups"), rows(sde, "typeDogma")
    npcs = Npcs(types, groups, hulls(dogma))
    profile_of = {}
    for key, profile in npcs.profiles.items():
        if key in npcs.whole:
            profile_of.setdefault(profile["shipTypeID"], key)
    templates = {template["sourceDungeonID"]: template["populationHints"]["homefront"] for template in pack(packs, "homefront")}
    dungeons = client_dungeons.read(client, set(templates))
    wanted = {int(hint["reward"]["id"]) for hint in templates.values() if hint.get("reward")} | {table for tables in EXORDIUM.values() for table in tables}
    tables = client_dungeons.reward_tables(client, wanted)

    def objects(dungeon, profiles):
        found = {entry[0]: entry for _, entries in dungeon["rooms"] for entry in entries}
        placed = []
        for profile in profiles:
            number = str(profile["id"]).split(":")
            entry = found[int(number[1] if len(number) > 1 else number[0])]
            placed.append({"typeId": entry[1], "offset": [round(value, 1) for value in entry[3]],
                **({"quantity": profile["policy"]["quantity"]} if "quantity" in profile.get("policy", {}) else {})})
        return placed

    # SDE group 4572 has one allied dreadnought per empire.
    dreads = {row["factionID"]: key for key, row in types.items() if row["groupID"] == 4572}
    operations = []
    for key, hint in sorted(templates.items()):
        spawns, family = hint["spawns"], hint["family"]
        roles = [{"role": role, "count": count, "profiles": [profile_of[entry["typeID"]] for entry in spawns["pools"][role]]}
            for role, count in spawns.get("initialRoleCounts", {}).items()]
        if "initialCount" in spawns:
            roles = [{"role": "guard", "count": spawns["initialCount"], "profiles": [profile_of[entry["typeID"]] for entry in spawns["pool"]]}]
        if "haulerPool" in spawns:
            roles.append({"role": "hauler", "count": spawns["haulerConcurrent"], "profiles": [profile_of[entry["typeID"]] for entry in spawns["haulerPool"]]})
        attackers = spawns.get("objectiveAttackerSchedule")
        kind = "metaliminal_meteoroid" if family == "metaliminal_meteoroid" else "five" if hint["optimalPilots"] == 5 else "three"
        operations.append({
            "dungeonId": key, "dungeonNameId": dungeons[key]["name"], "family": family, "universal": bool(hint.get("universal")), "empireFactionId": hint["empireFactionID"], "roomKey": hint["roomKey"],
            "durationMs": hint["durationMs"], "maxPilots": hint["maxPilots"], "contribution": hint["contributionThreshold"], "pocketRadius": hint["pocketRadiusMeters"],
            "roles": roles, "attackerWaves": {"add": attackers["add"], "atMs": [second * 1000 for second in attackers["atSeconds"]]} if attackers else None,
            "objectives": objects(dungeons[key], hint["objectives"]), "hackTargets": objects(dungeons[key], hint["hackTargets"]),
            "rocks": objects(dungeons[key], hint["rocks"]),
            **({"dreadTypeId": dreads[hint["empireFactionID"]]} if family == "dread_assault" else {}),
            "rewardTable": int(hint["reward"]["id"]) if hint.get("reward") else None,
            "exordiumRewardTable": EXORDIUM[kind][EMPIRES.index(hint["empire"])],
        })
    for table in tables.values():
        paid, = [entries for kind, entries in table["rewards"] if kind == ISK]
        assert [count for count, _ in paid] == list(range(1, len(paid) + 1)), table["id"]
        table["isk"] = [amount for _, amount in paid]
    os.makedirs(os.path.dirname(TARGET), exist_ok=True)
    line = lambda entry: json.dumps(entry, ensure_ascii=False, separators=(",", ":"))
    with open(TARGET, "w", encoding="utf-8", newline="\n") as handle:
        handle.write('{"rewardTables": [\n' + ",\n".join(line({"id": key, "corporationId": table["corporation"], "isk": table["isk"]}) for key, table in sorted(tables.items()))
            + '\n], "operations": [\n' + ",\n".join(map(line, operations)) + "\n]}\n")
    print(f"{len(operations)} operations, {len(tables)} reward tables")


if __name__ == "__main__":
    main()
