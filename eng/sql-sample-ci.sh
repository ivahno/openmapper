#!/usr/bin/env bash
#
# The SQL sample end to end against a real SQL Server (OM6), as CI and release.yml run it: start SQL Server in docker,
# create the sample database, check that setup refuses a database that isn't a fixture, scaffold again and compare
# with the checked-in Data/, check the metadata (oam sql scaffold --verify-types) and the queries (oam sql verify,
# building the sample), then publish with Native AOT, run, and compare the output (eng/sql-aot-sample.sh).
#
# Usage: eng/sql-sample-ci.sh
# Requires: Linux with docker and openssl, the .NET 10 and 11 SDKs (Native AOT prerequisites for linux-x64).

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
SAMPLE="$REPO_ROOT/samples/OpenAutoMapper.Samples.Sql"
SQL_IMAGE="${SMOKE_SQL_IMAGE:-mcr.microsoft.com/mssql/server:2022-CU27-ubuntu-22.04}"
WORK="$(mktemp -d)"
CONTAINER="oam-sample-$$"
cleanup() {
  docker rm -f "$CONTAINER" >/dev/null 2>&1 || true
  rm -rf "$WORK"
}
trap cleanup EXIT

SA_PASSWORD="Oam-$(openssl rand -hex 12)"
if [ -n "${GITHUB_ACTIONS:-}" ]; then echo "::add-mask::$SA_PASSWORD"; fi
sqlcmd() { SQLCMDPASSWORD="$SA_PASSWORD" docker exec -e SQLCMDPASSWORD "$CONTAINER" /opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -b "$@"; }
oam() { dotnet "$REPO_ROOT/src/OpenAutoMapper.Cli/bin/Release/net11.0/oam.dll" "$@"; }
sample() { dotnet run --project "$SAMPLE" -c Release --no-build -- "$@"; }

echo "==> Starting SQL Server ($SQL_IMAGE)"
MSSQL_SA_PASSWORD="$SA_PASSWORD" docker run -d --name "$CONTAINER" -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD -p 127.0.0.1::1433 "$SQL_IMAGE" >/dev/null
for _ in $(seq 1 60); do
  if sqlcmd -l 2 -Q "SELECT 1" >/dev/null 2>&1; then break; fi
  sleep 2
done
sqlcmd -Q "SELECT 1" >/dev/null || { echo "FAIL: SQL Server did not start"; exit 1; }
PORT="$(docker port "$CONTAINER" 1433/tcp | head -1 | sed 's/.*://')"
export OAM_SAMPLE_CONNECTION="Server=127.0.0.1,$PORT;User Id=sa;Password=$SA_PASSWORD;TrustServerCertificate=true;Initial Catalog=OamSample"

echo "==> Building the sample and the oam tool"
dotnet build "$SAMPLE" -c Release
dotnet build "$REPO_ROOT/src/OpenAutoMapper.Cli" -c Release -f net11.0

echo "==> Creating the sample database (synthetic schema, fixture marker)"
sample setup

echo "==> Setup leaves a database that isn't a fixture alone"
sqlcmd -Q "CREATE DATABASE NotAFixture"
if OAM_SAMPLE_CONNECTION="${OAM_SAMPLE_CONNECTION/OamSample/NotAFixture}" sample setup; then
  echo "FAIL: setup recreated a database without the fixture marker"
  exit 1
fi
sqlcmd -h -1 -Q "SET NOCOUNT ON; SELECT CASE WHEN DB_ID('NotAFixture') IS NULL THEN 'gone' ELSE 'kept' END" | grep -q kept \
  || { echo "FAIL: the database without the fixture marker is gone"; exit 1; }

echo "==> The tool writes exactly the sample's Data/ (scaffold and proc-template again)"
oam sql scaffold --connection-env OAM_SAMPLE_CONNECTION --records --namespace OpenAutoMapper.Samples.Sql.Data --output "$WORK/fresh"
oam sql proc-template --connection-env OAM_SAMPLE_CONNECTION --procedure dbo.ItemTotalsWithTemp --run-on-fixture --records --namespace OpenAutoMapper.Samples.Sql.Data --output "$WORK/fresh"
diff -r "$WORK/fresh" "$SAMPLE/Data"

echo "==> The scaffolded metadata matches the database (oam sql scaffold --verify-types)"
oam sql scaffold --verify-types --output "$SAMPLE/Data" --connection-env OAM_SAMPLE_CONNECTION

echo "==> The sample's queries match the database (oam sql verify, building it)"
oam sql verify --project "$SAMPLE" --configuration Release --fixture --connection-env OAM_SAMPLE_CONNECTION

echo "==> Publishing with Native AOT, running, comparing the output"
"$REPO_ROOT/eng/sql-aot-sample.sh" linux-x64

echo "==> PASS: the SQL sample end to end"
