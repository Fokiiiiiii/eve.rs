#!/usr/bin/env python3
"""Print a VSTest filter that assigns test classes or methods to one shard."""

from __future__ import annotations

import argparse
from collections import Counter
import json
from pathlib import Path
import sys

# Seconds of the methods that took long on a CI runner (run-dotnet-shard.py prints them as SLOW lines); every other test counts as OTHER_SECONDS.
DURATIONS = Path(__file__).with_name("dotnet-test-durations.json")
OTHER_SECONDS = 1.0


def durations(project: str) -> dict[str, float]:
    return json.loads(DURATIONS.read_text(encoding="utf-8")).get(project, {}) if DURATIONS.is_file() else {}


def listed_tests(listing: str, split_methods: bool) -> Counter[str]:
    tests: Counter[str] = Counter()
    listing_started = False
    for line in listing.splitlines():
        if line.strip() == "The following Tests are available:":
            listing_started = True
            continue
        if not listing_started:
            continue
        test_name = line.strip()
        if not test_name:
            continue
        # xUnit includes theory arguments in listed names; keep every case of a method together.
        method_name = test_name.split("(", 1)[0]
        if "." not in method_name:
            raise SystemExit(f"Cannot determine test method from: {test_name}")
        class_name, _, _ = method_name.rpartition(".")
        tests[method_name if split_methods else class_name] += 1
    if not tests:
        raise SystemExit("VSTest did not list any tests")
    return tests


def assign(tests: Counter[str], count: int, seconds: dict[str, float]) -> list[list[str]]:
    """Every test group in exactly one of `count` shards: the slowest first, each to the shard with the least to do."""
    weight = {name: seconds.get(name, cases * OTHER_SECONDS) for name, cases in tests.items()}
    bins: list[list[str]] = [[] for _ in range(count)]
    loads = [0.0] * count
    for name in sorted(tests, key=lambda item: (-weight[item], item)):
        target = min(range(count), key=lambda shard: (loads[shard], shard))
        bins[target].append(name)
        loads[target] += weight[name]
    return [sorted(names) for names in bins]


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("test_list", type=Path)
    parser.add_argument("index", type=int)
    parser.add_argument("count", type=int)
    parser.add_argument("--split-methods", action="store_true")
    args = parser.parse_args()
    if args.count < 1 or not 0 <= args.index < args.count:
        parser.error("index must be within a positive shard count")
    listing = args.test_list.read_text(encoding="utf-8")
    tests = listed_tests(listing, args.split_methods)
    selected = assign(tests, args.count, {})[args.index]
    if not selected:
        raise SystemExit(f"Shard {args.index} has no test groups")
    print(", ".join(f"{name} ({tests[name]} tests)" for name in selected), file=sys.stderr)
    if args.split_methods:
        filters = [f"FullyQualifiedName={name}" for name in selected]
    else:
        methods = listed_tests(listing, True)
        filters = []
        for name in selected:
            prefix = (name + ".").casefold()
            own = [method for method in methods if method.rpartition(".")[0] == name]
            if any(prefix in method.casefold() and method.rpartition(".")[0] != name for method in methods):
                filters.extend(f"FullyQualifiedName={method}" for method in sorted(own))
            else:
                filters.append(f"FullyQualifiedName~{name}.")
    print("|".join(filters))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
