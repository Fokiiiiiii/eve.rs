#!/usr/bin/env bash
set -euo pipefail

script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
shutdown_definition="$(sed -n '/^shutdown() {$/,/^}$/p' "$script_dir/start-server.sh")"
[[ -n "$shutdown_definition" ]]
eval "$shutdown_definition"

CHILD_NAMES=(eve-sim eve-host eve-net)
CHILD_PIDS=(101 102 103)
EVENTS=()
kill() {
  if [[ "${1:-}" == -INT ]]; then
    EVENTS+=("signal:$2")
  else
    builtin kill "$@"
  fi
}
wait() {
  case "${1:-}" in
    101|102|103) EVENTS+=("wait:$1") ;;
    *) builtin wait "$@" ;;
  esac
}

shutdown
expected=(signal:103 signal:102 wait:102 wait:103 signal:101 wait:101)
[[ "${EVENTS[*]}" == "${expected[*]}" ]] || {
  printf 'unexpected shutdown order: %s\n' "${EVENTS[*]}" >&2
  exit 1
}

CHILD_NAMES=(eve-sim eve-host)
CHILD_PIDS=(101 102)
EVENTS=()
shutdown
expected=(signal:102 wait:102 signal:101 wait:101)
[[ "${EVENTS[*]}" == "${expected[*]}" ]] || {
  printf 'unexpected partial shutdown order: %s\n' "${EVENTS[*]}" >&2
  exit 1
}
