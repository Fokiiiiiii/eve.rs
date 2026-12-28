#!/usr/bin/env bash
# Deletes the named branches of origin, each only while its tip is the commit given with it.
#
#   delete-branches.sh <default branch> <dry run: true|false> "<name>=<commit SHA> ..."
#
# The default branch and main are refused, and so is an entry without a full commit SHA: nothing is deleted then. A branch whose tip has moved, or
# that is gone, is left alone and named. The remote compares the tip itself (a lease on the ref), so a push made meanwhile is never lost.
set -euo pipefail

default_branch=$1
dry_run=$2
read -r -a entries <<<"$(tr '\n' ' ' <<<"$3")"
[[ $dry_run == true || $dry_run == false ]] || { echo "the dry run is true or false, not '$dry_run'"; exit 2; }
[[ ${#entries[@]} -gt 0 ]] || { echo "no branch was named"; exit 2; }

for entry in "${entries[@]}"; do
  name=${entry%=*}
  sha=${entry##*=}
  if [[ $entry != *=* || ! $sha =~ ^[0-9a-f]{40}$ ]] || ! git check-ref-format "refs/heads/$name"; then
    echo "'$entry' is not <name>=<full commit SHA>; nothing was deleted"
    exit 2
  fi
  if [[ $name == "$default_branch" || $name == main || $name == master || $name == HEAD ]]; then
    echo "'$name' is never deleted here; nothing was deleted"
    exit 2
  fi
done

failed=0
for entry in "${entries[@]}"; do
  name=${entry%=*}
  sha=${entry##*=}
  tip=$(git ls-remote origin "refs/heads/$name" | cut -f1)
  if [[ -z $tip ]]; then
    echo "- $name: already gone"
  elif [[ $tip != "$sha" ]]; then
    echo "- $name: kept, its tip moved to $tip"
  elif [[ $dry_run == true ]]; then
    echo "- $name: would be deleted at $sha"
  elif git push --quiet --force-with-lease="refs/heads/$name:$sha" origin ":refs/heads/$name"; then
    echo "- $name: deleted at $sha"
  else
    echo "- $name: not deleted, the remote refused"
    failed=1
  fi
done
exit "$failed"
