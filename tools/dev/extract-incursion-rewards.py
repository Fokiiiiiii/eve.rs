"""Writes what the sites of the Sansha incursions pay (`incursion-rewards.json`), from the reward table of the reference and the static data.

    python extract-incursion-rewards.py <groupRewardCatalog.json of the reference> <static data folder>

A group is the reward of one kind of site. Its rows are per pilot: `[from this number of pilots on, ISK or LP each]`; a row of 0 is a number of pilots that is too few or too many.
The table is a fact of the client's `groupRewards` data that the reference has read out; its other fields (standings, multipliers of 1) are left out.
"""

import json
import os
import sys

OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "dotnet", "src", "Eve.Dungeons", "Data", "incursions", "v1", "incursion-rewards.json")
SITES = {8: "staging", 1: "vanguard", 2: "assault", 3: "headquarters", 10: "mothership"}  # talecommon.const REWARD_SCOUT, _VANGUARD, _ASSAULT, _HQ, _BOSS
KINDS = {1: "lp", 2: "isk"}
SECURITY = {0: ("highsec", "lowsec", "nullsec"), 1: ("highsec",), 2: ("lowsec",), 3: ("nullsec",)}


def main():
    with open(sys.argv[1], encoding="utf-8") as handle:
        source = json.load(handle)["groups"]
    source = list(source.values()) if isinstance(source, dict) else source
    groups = []
    for group in sorted(source, key=lambda group: list(SITES).index(group["groupRewardID"])):
        pay = {kind: {} for kind in KINDS.values()}
        for table in group["tables"]:
            kind = KINDS[table["rewardType"]]
            if table["delayed"] != (kind == "lp"):
                sys.exit(f"{group['name']}: ISK is paid at once and loyalty points later, not {table}")
            rows = [[entry["playerCount"], entry["quantity"]] for entry in table["entries"]]
            if rows[0] != [0, 0] or rows[-1][1] != 0 or rows != sorted(rows) or len({count for count, _ in rows}) != len(rows):
                sys.exit(f"{group['name']}: rows out of order in {table}")
            for band in SECURITY[table["securityCriteria"]]:
                if band in pay[kind]:
                    sys.exit(f"{group['name']}: two tables of {kind} for {band}")
                pay[kind][band] = rows
        if any(len(bands) != 3 for bands in pay.values()):
            sys.exit(f"{group['name']}: a band without a table")
        groups.append({"id": group["groupRewardID"], "site": SITES[group["groupRewardID"]], "corporationID": group["rewardingNpcCorporationID"],
                       "nameMessageID": group["lpLogTypeNameID"], **pay})
    if len(groups) != len(SITES):
        sys.exit(f"{len(groups)} groups found, {len(SITES)} expected")
    with open(os.path.join(os.path.dirname(OUT), "..", "..", "catalog", "v1", "dungeons-incursions.json"), encoding="utf-8") as handle:
        dungeons = {entry["dungeonID"] for entry in json.load(handle)["dungeons"]}
    with open(os.path.join(sys.argv[2], "dungeons.jsonl"), encoding="utf-8") as handle:
        names = {row["_key"]: row["name"]["en"] for row in map(json.loads, handle) if row["_key"] in dungeons}
    if set(names) != dungeons:
        sys.exit(f"no name for {dungeons - set(names)}")
    with open(OUT, "w", encoding="utf-8", newline="\n") as handle:
        handle.write('{"schema": "eve.incursion-rewards.v1", "names": ' + json.dumps(names) + ', "groups": [\n' + ",\n".join(json.dumps(group, separators=(",", ":")) for group in groups) + "\n]}\n")
    print(f"{len(groups)} groups, {sum(len(rows) for group in groups for kind in KINDS.values() for rows in group[kind].values())} rows, {len(names)} names")


if __name__ == "__main__":
    main()
