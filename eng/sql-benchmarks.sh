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

# shellcheck source=eng/pg-docker.sh
. "$REPO_ROOT/eng/pg-docker.sh"
pg_docker_start "$CONTAINER" "$PG_IMAGE"
echo "==> Creating the benchmark rows"
pg_docker_database oambench "$REPO_ROOT/tests/OpenAutoMapper.Benchmarks.Sql/Postgres/schema.sql"
OAM_BENCH_PG="$(pg_connection oambench)"
export OAM_BENCH_PG

echo "==> Running the benchmarks (reports in $ARTIFACTS)"
# In process: BenchmarkDotNet's generated per-run project would inherit this repository's central package pins.
if [ "$#" -eq 0 ]; then set -- --filter '*'; fi
dotnet run --project "$REPO_ROOT/tests/OpenAutoMapper.Benchmarks.Sql" -c Release -- \
  --inProcess --exporters github html json --artifacts "$ARTIFACTS" "$@"
