#!/usr/bin/env python3
"""`cargo test --workspace`, with several test programs running at once: cargo runs them one after another, and a few of eve-space's spend most
of their time reading the SDE on one thread. The same programs and documentation tests run, each program in its package's directory as cargo runs it."""

from __future__ import annotations

import argparse
from concurrent.futures import ThreadPoolExecutor
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import threading
import time

output = threading.Lock()


def programs() -> list[tuple[str, Path, str]]:
    """The test programs of the workspace: name, package directory and executable."""
    built = subprocess.run(["cargo", "test", "--workspace", "--no-run", "--message-format=json-render-diagnostics"], stdout=subprocess.PIPE, text=True, check=True, encoding="utf-8")
    found = []
    for line in built.stdout.splitlines():
        message = json.loads(line) if line.startswith("{") else {}
        if message.get("reason") == "compiler-artifact" and message.get("executable") and message["profile"]["test"]:
            package = Path(message["manifest_path"]).parent
            found.append((f"{package.name} {'/'.join(message['target']['kind'])} {message['target']['name']}", package, message["executable"]))
    if not found:
        raise SystemExit("cargo built no test program")
    return found


def run(program: tuple[str, Path, str]) -> tuple[bool, int]:
    name, package, executable = program
    started = time.monotonic()
    done = subprocess.run([executable], cwd=package, env={**os.environ, "CARGO_MANIFEST_DIR": str(package)}, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, encoding="utf-8", errors="replace")
    result = re.search(r"^test result: (.*)$", done.stdout, re.MULTILINE)
    # a program that ended without a result did not run its tests
    count = re.search(r"(\d+) passed", result.group(1)) if result else None
    passed = done.returncode == 0 and count is not None
    with output:
        print(f"::group::{name}: {result.group(1) if result else f'exit code {done.returncode}'} ({time.monotonic() - started:.0f} s)")
        print(done.stdout)
        print("::endgroup::")
        if not passed:
            print(done.stdout[done.stdout.find("\nfailures:"):] if "\nfailures:" in done.stdout else done.stdout[-4000:])
            print(f"::error::{name} failed")
        sys.stdout.flush()
    return passed, int(count.group(1)) if count else 0


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--parallel", type=int, default=3)
    parser.add_argument("--reference-comparisons", choices=("with", "only", "without"), default="with",
                        help="the programs named *_match_reference and *_matches_reference parse the whole reference SDE: a second job can take them")
    args = parser.parse_args()
    # test names may hold any character; a Windows console is not UTF-8 by itself
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    every = programs()
    slow = [program for program in every if re.search(r"_match(es)?_reference$", program[0])]
    found = {"with": every, "only": slow, "without": [program for program in every if program not in slow]}[args.reference_comparisons]
    if not slow or not found:
        raise SystemExit("no test program compares with the reference")
    # the documentation tests go with the rest of the workspace
    documentation_tests = None if args.reference_comparisons == "only" else ["cargo", "test", "--workspace", "--doc"]
    with ThreadPoolExecutor(args.parallel) as pool:
        documentation = pool.submit(subprocess.run, documentation_tests, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, encoding="utf-8", errors="replace") if documentation_tests else None
        results = list(pool.map(run, found))
    doc_result = documentation.result() if documentation else None
    if doc_result is not None:
        print(doc_result.stdout)
    doc_summary = "skipped" if doc_result is None else f"exit code {doc_result.returncode}"
    print(f"{len(found)} of {len(every)} test programs, {sum(count for _, count in results)} tests passed, {sum(not passed for passed, _ in results)} programs failed; documentation tests: {doc_summary}")
    return 0 if all(passed for passed, _ in results) and (doc_result is None or doc_result.returncode == 0) else 1


if __name__ == "__main__":
    raise SystemExit(main())
