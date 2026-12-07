#!/usr/bin/env bash
#
# The PostgreSQL sample end to end, as CI and release.yml run it: start PostgreSQL in docker, create the sample database
# from the integration tests' synthetic schema, check that the tool writes exactly the sample's Data/ (oam sql scaffold)
# and that its descriptions are current (oam sql prepare --check), check the queries (oam sql verify), then publish
# with Native AOT (no trim or AOT warning at all is allowed), run the native binary and compare its output.
#
# Usage: eng/pg-sample-ci.sh [rid]   (default linux-x64)
# Requires: docker and openssl, the .NET 10 and 11 SDKs (and the Native AOT prerequisites for the rid).

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
RID="${1:-linux-x64}"
SAMPLE="$REPO_ROOT/samples/OpenAutoMapper.Samples.Postgres"
PG_IMAGE="${SAMPLE_PG_IMAGE:-postgres:18}"
WORK="$(mktemp -d)"
CONTAINER="oam-pg-sample-$$"
cleanup() {
  docker rm -f "$CONTAINER" >/dev/null 2>&1 || true
  rm -rf "$WORK"
}
trap cleanup EXIT

PASSWORD="$(openssl rand -hex 16)"
if [ -n "${GITHUB_ACTIONS:-}" ]; then echo "::add-mask::$PASSWORD"; fi
oam() { dotnet "$REPO_ROOT/src/OpenAutoMapper.Cli/bin/Release/net11.0/oam.dll" "$@"; }

echo "==> Starting PostgreSQL ($PG_IMAGE)"
POSTGRES_PASSWORD="$PASSWORD" docker run -d --name "$CONTAINER" -e POSTGRES_PASSWORD -p 127.0.0.1::5432 "$PG_IMAGE" >/dev/null
for _ in $(seq 1 60); do
  if docker exec "$CONTAINER" pg_isready -U postgres >/dev/null 2>&1; then break; fi
  sleep 1
done
docker exec "$CONTAINER" pg_isready -U postgres >/dev/null || { echo "FAIL: PostgreSQL did not start"; exit 1; }
PORT="$(docker port "$CONTAINER" 5432/tcp | head -1 | sed 's/.*://')"
export OAM_SAMPLE_PG="Host=127.0.0.1;Port=$PORT;Username=postgres;Password=$PASSWORD;Database=oamsample"

echo "==> Creating the sample database (synthetic schema)"
docker exec "$CONTAINER" psql -U postgres -qc "create database oamsample" >/dev/null
docker exec -i "$CONTAINER" psql -U postgres -d oamsample -q -v ON_ERROR_STOP=1 \
  < "$REPO_ROOT/tests/OpenAutoMapper.Sql.Postgres.IntegrationTests/Schema/001-shop.sql"

echo "==> Building the oam tool"
dotnet build "$REPO_ROOT/src/OpenAutoMapper.Cli" -c Release -f net11.0

echo "==> The tool writes exactly the sample's Data/ (oam sql scaffold again)"
oam sql scaffold --connection-env OAM_SAMPLE_PG --schema shop --records --namespace OpenAutoMapper.Samples.Postgres.Data --output "$WORK/fresh"
diff -r "$WORK/fresh" "$SAMPLE/Data"

echo "==> The sample's descriptions are what PostgreSQL reports (oam sql prepare --check)"
oam sql prepare --project "$SAMPLE" --configuration Release --connection-env OAM_SAMPLE_PG --check

echo "==> The sample's queries match the database (oam sql verify)"
oam sql verify --project "$SAMPLE" --configuration Release --no-build --connection-env OAM_SAMPLE_PG

echo "==> Publishing with Native AOT ($RID)"
if ! dotnet publish "$SAMPLE" -c Release -r "$RID" -o "$WORK/out" >"$WORK/publish.log" 2>&1; then
  echo "FAIL: publish failed"
  cat "$WORK/publish.log"
  exit 1
fi
WARNINGS="$(grep -oiE '(warning|error) (IL|AOT)[0-9]{4}.*' "$WORK/publish.log" | sort -u || true)"
if [ -n "$WARNINGS" ]; then
  echo "FAIL: trim/AOT warnings (none are expected: Npgsql, OpenAutoMapper and the sample are all clean):"
  echo "$WARNINGS"
  exit 1
fi
echo "    OK: no trim/AOT warnings"

echo "==> Running the native sample"
BINARY="$WORK/out/OpenAutoMapper.Samples.Postgres"
[ -f "$BINARY.exe" ] && BINARY="$BINARY.exe"
"$BINARY" >"$WORK/output.txt" 2>&1 || { echo "FAIL: the native sample failed:"; cat "$WORK/output.txt"; exit 1; }
if ! diff -u "$SAMPLE/expected-output.txt" "$WORK/output.txt"; then
  echo "FAIL: the native sample's output differs from expected-output.txt"
  exit 1
fi
echo "==> PASS: the PostgreSQL sample end to end"
