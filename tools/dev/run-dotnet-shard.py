#!/usr/bin/env python3
"""Run a CI job's share of the .NET tests from the built solution, a few test processes at a time, each with its own database.

    run-dotnet-shard.py --project Eve.Host.Tests --slices 0,12 --count 24 --parallel 2
    run-dotnet-shard.py --other-projects --index 0 --count 3 --parallel 2

A slice is a share of one project's test methods (shard-dotnet-tests.py); the other form shares out whole projects
(shard-dotnet-projects.py). EVE_PG_URL is the Npgsql form; every process gets a copy of its database. A process that fails, reports
nothing or reports fewer tests than were listed for it fails the job.
"""

from __future__ import annotations

import argparse
from collections import Counter
from concurrent.futures import ThreadPoolExecutor
import importlib.util
import os
from pathlib import Path
import re
import subprocess
import sys
import threading
import time
from xml.etree import ElementTree

ROOT = Path(__file__).resolve().parents[2]
TESTS = ROOT / "dotnet" / "tests"
RESULTS = ROOT / "dotnet" / "test-results"
CONTAINER = os.environ.get("POSTGRES_CONTAINER", "eve-postgres")
# projects with their own slices
SLICED = {"Eve.Host.Tests", "Eve.Services.Space.Tests"}
# methods at least this slow are printed, for dotnet-test-durations.json
SLOW_SECONDS = 4.0
output = threading.Lock()
databases = threading.Lock()


def load(name: str):
    spec = importlib.util.spec_from_file_location(name.replace("-", "_"), Path(__file__).with_name(f"{name}.py"))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def dll(project: str) -> Path:
    found = sorted((TESTS / project / "bin" / "Release").glob(f"net*/{project}.dll"))
    if len(found) != 1:
        raise SystemExit(f"{project} is not built: {found}")
    return found[0]


def psql(statement: str) -> None:
    subprocess.run(["docker", "exec", CONTAINER, "psql", "-X", "-q", "-U", "postgres", "-d", "postgres", "-v", "ON_ERROR_STOP=1", "-c", statement], check=True)


def duration(text: str) -> float:
    hours, minutes, seconds = text.split(":")
    return int(hours) * 3600 + int(minutes) * 60 + float(seconds)


def check_report(report: Path, listed: int) -> tuple[str | None, str]:
    """What is wrong with a report (None: nothing), and its slow methods."""
    if not report.is_file():
        return f"no test report {report.name}", ""
    space = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
    root = ElementTree.parse(report).getroot()
    counters = root.find("t:ResultSummary/t:Counters", space)
    total, executed = (int(counters.attrib[name]) for name in ("total", "executed"))
    methods: Counter[str] = Counter()
    for result in root.iterfind("t:Results/t:UnitTestResult", space):
        methods[result.attrib["testName"].split("(", 1)[0]] += duration(result.attrib.get("duration", "0:0:0"))
    slow = "".join(f"SLOW {seconds:.0f} {name}\n" for name, seconds in methods.most_common() if seconds >= SLOW_SECONDS)
    if executed == 0:
        return "no test was executed", slow
    if total < listed:
        return f"{listed} tests were listed and {total} reported", slow
    return None, slow


def run(number: int, name: str, project: str, test_filter: str | None, listed: int) -> bool:
    # tests that clear tables only do so in a database called eve or eve_p<number>
    database = f"eve_p{number}"
    base = os.environ["EVE_PG_URL"]
    template = re.search(r"(?i)\bDatabase=([^;]+)", base).group(1)
    with databases:  # a database can be copied by one session at a time
        psql(f"CREATE DATABASE {database} TEMPLATE {template} STRATEGY FILE_COPY")
    command = ["dotnet", "test", str(dll(project)), "--nologo", "--blame", "--results-directory", str(RESULTS), "--logger", f"trx;LogFileName={name}.trx", "--logger", "console;verbosity=minimal"]
    if test_filter:
        command += ["--filter", test_filter]
    started = time.monotonic()
    done = subprocess.run(command, cwd=dll(project).parents[3], env={**os.environ, "EVE_PG_URL": re.sub(r"(?i)\bDatabase=[^;]+", f"Database={database}", base)},
                          stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, errors="replace")
    problem, slow = check_report(RESULTS / f"{name}.trx", listed)
    with output:
        print(f"::group::{name}: exit code {done.returncode} after {time.monotonic() - started:.0f} s")
        print(done.stdout + slow, end="")
        print("::endgroup::")
        # outside the group, so that what failed is seen at once
        for line in done.stdout.splitlines():
            if re.search(r"(Passed|Failed|Skipped)!\s+- ", line) or re.match(r"\s+Failed \S", line):
                print(line)
        if problem:
            print(f"::error::{name}: {problem}")
        sys.stdout.flush()
    psql(f"DROP DATABASE {database} WITH (FORCE)")
    return done.returncode == 0 and problem is None


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--project")
    parser.add_argument("--slices", default="")
    parser.add_argument("--other-projects", action="store_true")
    parser.add_argument("--index", type=int, default=0)
    parser.add_argument("--count", type=int, required=True)
    parser.add_argument("--parallel", type=int, default=1)
    args = parser.parse_args()
    work: list[tuple[str, str, str | None, int]] = []
    if args.other_projects:
        projects = [path for path in TESTS.glob("*/*.csproj") if path.stem not in SLICED]
        for name in load("shard-dotnet-projects").assign(projects, args.count)[args.index]:
            work.append((name, name, None, 1))
    else:
        listing = subprocess.run(["dotnet", "test", str(dll(args.project)), "--nologo", "--list-tests"], check=True, stdout=subprocess.PIPE, text=True).stdout
        shards = load("shard-dotnet-tests")
        tests = shards.listed_tests(listing, split_methods=True)
        bins = shards.assign(tests, args.count, shards.durations(args.project))
        for index in (int(part) for part in args.slices.split(",")):
            selected = bins[index]
            if not selected:
                raise SystemExit(f"Slice {index} has no tests")
            work.append((f"{args.project}-{index}", args.project, "|".join(f"FullyQualifiedName={name}" for name in selected), sum(tests[name] for name in selected)))
            print(f"{args.project}-{index}: {len(selected)} methods, {work[-1][3]} tests")
    RESULTS.mkdir(parents=True, exist_ok=True)
    with ThreadPoolExecutor(args.parallel) as pool:
        passed = list(pool.map(lambda item: run(item[0], *item[1]), enumerate(work, start=1)))
    return 0 if passed and all(passed) else 1


if __name__ == "__main__":
    raise SystemExit(main())
