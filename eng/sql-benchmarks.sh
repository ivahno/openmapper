#!/usr/bin/env bash
#
# OpenAutoMapper.Sql against EF Core and hand-written ADO.NET (tests/OpenAutoMapper.Benchmarks.Sql): starts PostgreSQL
# in docker with a random password, creates and analyzes the benchmark rows (10,000 items, 30,000 notes), runs the
# benchmarks in process (each contender opens its connection from the same pool per operation; MemoryDiagnoser's
# Allocated column is the memory per operation) and writes the reports.
#
# Usage: eng/sql-benchmarks.sh [artifacts-dir] [-- extra BenchmarkDotNet arguments, e.g. --filter '*ById*']
# Requires: docker, openssl, the .NET 10 SDK.

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ARTIFACTS="${1:-$REPO_ROOT/artifacts/sql-benchmarks}"
shift || true
[ "${1:-}" = "--" ] && shift
PG_IMAGE="${BENCH_PG_IMAGE:-postgres:18}"
CONTAINER="oam-bench-$$"
cleanup() { docker rm -f "$CONTAINER" >/dev/null 2>&1 || true; }
trap cleanup EXIT

PASSWORD="$(openssl rand -hex 16)"
if [ -n "${GITHUB_ACTIONS:-}" ]; then echo "::add-mask::$PASSWORD"; fi
echo "==> Starting PostgreSQL ($PG_IMAGE)"
POSTGRES_PASSWORD="$PASSWORD" docker run -d --name "$CONTAINER" -e POSTGRES_PASSWORD -p 127.0.0.1::5432 "$PG_IMAGE" >/dev/null
for _ in $(seq 1 60); do
  if docker exec "$CONTAINER" pg_isready -U postgres >/dev/null 2>&1; then break; fi
  sleep 1
done
PORT="$(docker port "$CONTAINER" 5432/tcp | head -1 | sed 's/.*://')"

echo "==> Creating the benchmark rows"
docker exec "$CONTAINER" psql -U postgres -qc "create database oambench" >/dev/null
docker exec -i "$CONTAINER" psql -U postgres -d oambench -q -v ON_ERROR_STOP=1 < "$REPO_ROOT/tests/OpenAutoMapper.Benchmarks.Sql/Postgres/schema.sql"
export OAM_BENCH_PG="Host=127.0.0.1;Port=$PORT;Username=postgres;Password=$PASSWORD;Database=oambench"

echo "==> Running the benchmarks (reports in $ARTIFACTS)"
# In process: BenchmarkDotNet's generated per-run project would inherit this repository's central package pins.
if [ "$#" -eq 0 ]; then set -- --filter '*'; fi
dotnet run --project "$REPO_ROOT/tests/OpenAutoMapper.Benchmarks.Sql" -c Release -- \
  --inProcess --exporters github html json --artifacts "$ARTIFACTS" "$@"
