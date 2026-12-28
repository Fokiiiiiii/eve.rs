#!/usr/bin/env python3
"""Assign test projects to shards by recent VSTest durations."""

from __future__ import annotations

import argparse
from pathlib import Path

# Seconds on a CI runner, measured on 2026-12-28. New projects receive a small default weight and are included automatically.
DURATIONS = {
    "Eve.Characters.Tests": 13,
    "Eve.Corporations.Tests": 134,
    "Eve.FactionWarfare.Tests": 49,
    "Eve.Inventory.Tests": 13,
    "Eve.Market.Tests": 86,
    "Eve.Services.CharacterSelect.Tests": 18,
    "Eve.Services.Dogma.Tests": 49,
    "Eve.Services.Inventory.Tests": 28,
    "Eve.Services.Skills.Tests": 28,
    "Eve.Ships.Tests": 50,
}


def assign(projects: list[Path], count: int) -> list[list[str]]:
    """Every project in exactly one of `count` shards, the slowest first in each."""
    bins: list[list[str]] = [[] for _ in range(count)]
    loads = [0] * count
    for name in sorted((path.stem for path in projects), key=lambda item: (-DURATIONS.get(item, 5), item)):
        target = min(range(count), key=lambda shard: (loads[shard], shard))
        bins[target].append(name)
        loads[target] += DURATIONS.get(name, 5)
    return bins


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("index", type=int)
    parser.add_argument("count", type=int)
    parser.add_argument("projects", nargs="+", type=Path)
    args = parser.parse_args()
    if args.count < 1 or not 0 <= args.index < args.count:
        parser.error("index must be within a positive shard count")
    print(" ".join(sorted(assign(args.projects, args.count)[args.index])))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
