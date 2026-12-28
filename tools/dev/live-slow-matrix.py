#!/usr/bin/env python3
"""The jobs of live-slow.yml, as its matrix: each test file against a server stack of its own, the longest first. A file whose tests take
long is shared out over several jobs. The last of them runs whatever the others do not name, so that no test is left out."""

from __future__ import annotations

import json
from pathlib import Path
import re
import sys

ROOT = Path(__file__).resolve().parents[2]
TESTS = ROOT / "tools" / "headless-client" / "tests"

# Seconds the test files took on 2026-12-28 without the building; the longest start first, a file without a number after them.
SECONDS = {
    "test_arc29_walk.py": 450, "test_mission_walk.py": 400, "test_abyssal.py": 900, "test_projected.py": 300, "test_fw_capture_walk.py": 670,
    "test_structures.py": 350, "test_crab_walk.py": 510, "test_warp_arrival.py": 400, "test_wormhole_live.py": 390, "test_npc.py": 350, "test_jump.py": 300, "test_target.py": 290,
    "test_movement.py": 270, "test_market.py": 260, "test_faction_standing_live.py": 240, "test_walk_shared_bookmarks.py": 230,
    "test_command_burst_live.py": 230, "test_reload.py": 210, "test_drone_flight.py": 170, "test_ammo.py": 160,
}

# The tests that get a job of their own (a list: together).
SPLIT = {
    "test_mission_walk.py": [["test_the_pilot_clears_the_dungeon_and_is_paid"], ["test_arc_29_steps_1_and_2_are_completed_in_space"]],
    "test_projected.py": [
        ["test_a_remote_armor_repairer_mends_the_armor_of_the_ship_it_is_aimed_at", "test_a_tracking_disruptor_runs_against_a_rat"],
        ["test_a_stasis_webifier_slows_the_ship_it_is_aimed_at_for_as_long_as_it_runs", "test_a_guidance_disruptor_runs_against_a_rat"],
    ],
    "test_warp_arrival.py": [["test_undock_coordinate_warp_arrival_and_next_order", "test_sim_link_loss_during_warp_reconnects_and_accepts_warp_and_dock"]],
    "test_abyssal.py": [["test_solo_npc_combat_advances_three_rooms_and_returns_to_origin"]],
    "test_structures.py": [["test_a_corporation_unanchors_and_scoops_its_control_tower"]],
}
# The arc is one test: ARC29_PART has it walk a part of the arc.
ARC_PARTS = 5

# The station the pilot starts at, and what else a file needs of the server.
STATION = {"test_abyssal.py": "60003760", "test_zarzakh_jump.py": "60004723", "test_belt_rats.py": "60005332"}
ENVIRONMENT = {
    "test_belt_rats.py": {"EVE_BELT_RAT_CHANCE": "1"},
    "test_walk_xmpp_live.py": {"EVE_XMPP_ENABLED": "true", "EVE_LIVE_XMPP_PORT": "5222"},
}
# these compare with recordings made with the reference's SDE
REFERENCE = {"test_login_to_character.py"}


def tests_of(file: str) -> list[str]:
    return re.findall(r"^def (test_\w+)\(", (TESTS / file).read_text(encoding="utf-8"), re.MULTILINE)


def jobs(file: str) -> list[dict]:
    def job(part: str, targets: list[str], **environment: str) -> dict:
        return {
            "name": f"{file}{part}", "log": file.removesuffix(".py") + part.replace(", ", "-").replace(" ", "-").replace("/", "-of-"),
            "targets": " ".join(targets), "sde": "reference" if file in REFERENCE else "runtime",
            "environment": " ".join(f"{name}={value}" for name, value in {"EVE_START_STATION": STATION.get(file, "60015249"), **ENVIRONMENT.get(file, {}), **environment}.items()),
        }

    path = f"tools/headless-client/tests/{file}"
    if file == "test_arc29_walk.py":
        return [job(f", part {part}/{ARC_PARTS}", [path], ARC29_PART=f"{part}/{ARC_PARTS}") for part in range(1, ARC_PARTS + 1)]
    split = SPLIT.get(file, [])
    if not split:
        return [job("", [path])]
    known, named = tests_of(file), [name for group in split for name in group]
    if missing := [name for name in named if known.count(name) != 1]:
        raise SystemExit(f"{file} has no such test: {missing}")
    parts = [job(f", {number + 1}", [f"{path}::{name}" for name in group]) for number, group in enumerate(split)]
    if len(known) > len(named):
        parts.append(job(", rest", [path, *(f"--deselect=tests/{file}::{name}" for name in named)]))
    return parts


def main() -> int:
    workflow = (ROOT / ".github" / "workflows" / "live-slow.yml").read_text(encoding="utf-8")
    files = re.findall(r"^          - (test_\w+\.py)$", workflow, re.MULTILINE)
    asked = sys.argv[1] if len(sys.argv) > 1 else "all"
    if asked != "all" and asked not in files:
        raise SystemExit(f"live-slow.yml does not list {asked}")
    chosen = sorted(files if asked == "all" else [asked], key=lambda file: -SECONDS.get(file, 0))
    print(json.dumps([entry for file in chosen for entry in jobs(file)]))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
