#!/usr/bin/env bash
# cluster.sh build VARIANT   load the static data into a new PostgreSQL 18 cluster and pack it into .cache/static-database.tar.zst
# cluster.sh start MAX_WAL   unpack that cluster and run it as the container eve-postgres on port 5432
set -euo pipefail
image=postgres:18
name=eve-postgres
archive="$PWD/.cache/static-database.tar.zst"
data="${RUNNER_TEMP:-/tmp}/eve-postgres"
url=postgres://postgres:postgres@127.0.0.1:5432/eve

# The Host tests open many pools at once (the default of 100 connections runs out, 53300). The data is scratch: nothing waits for the disk.
run() {
  docker run -d --name "$name" -p 5432:5432 -v "$data:/var/lib/postgresql" \
    -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=eve "$image" \
    -c max_connections=400 -c shared_buffers=512MB -c fsync=off -c full_page_writes=off -c synchronous_commit=off "$@" >/dev/null
  # over TCP: the server that initdb runs first listens on its own socket only
  for _ in $(seq 1 300); do
    if docker exec "$name" pg_isready -q -h 127.0.0.1 -U postgres -d eve; then return 0; fi
    sleep 0.2
  done
  docker logs "$name" >&2
  return 1
}

case "$1" in
  build)
    mkdir -p "$data" "$(dirname "$archive")"
    run -c checkpoint_timeout=30min -c max_wal_size=4GB
    sde() { cargo run -q -p eve-sde -- ensure "$@"; }
    case "$2" in
      runtime) sde --pg "$url" ;;
      runtime-and-reference)
        sde --pg "$url"
        sde --reference --pg "$url" ;;
      reference) sde --build "$(jq -er .referencePinned sde/lock.json)" --cache .cache/sde-reference --pg "$url" ;;
      *) echo "Unknown variant: $2" >&2; exit 1 ;;
    esac
    sde --missions --pg "$url"
    docker exec "$name" psql -X -q -U postgres -d eve -c 'VACUUM ANALYZE'
    docker stop -t 120 "$name" >/dev/null
    docker rm "$name" >/dev/null
    # the log of the import is not needed by a cluster that was shut down cleanly
    docker run --rm -u postgres -v "$data:/var/lib/postgresql" --entrypoint bash "$image" -c 'pg_resetwal -D "$PGDATA"'
    sudo tar -C "$data" -cf - . | zstd -q -T0 -6 -f -o "$archive"
    ls -l "$archive"
    sudo rm -rf "$data"
    ;;
  start)
    docker pull -q "$image" &
    mkdir -p "$data"
    zstd -q -dc "$archive" | sudo tar -C "$data" -xpf -
    wait
    run -c "max_wal_size=$2"
    ;;
  *) echo "usage: cluster.sh build VARIANT | start MAX_WAL" >&2; exit 2 ;;
esac
