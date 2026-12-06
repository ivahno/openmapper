#!/usr/bin/env bash
#
# Publishes samples/OpenAutoMapper.Samples.Sql with Native AOT, runs the native binary against the database in
# OAM_SAMPLE_CONNECTION (prepared with `dotnet run --project samples/OpenAutoMapper.Samples.Sql -- setup`), and
# compares its output with the sample's expected-output.txt (OM6).
#
# Trim/AOT warnings: OpenAutoMapper's own assemblies and the sample must produce none. SqlClient 8.x produces some in
# its authentication-provider bootstrap and System.Configuration.ConfigurationManager (ADR 0001 F1); SQL
# authentication works despite them. Those, and only those, are allowed: any other IL warning fails the publish.
#
# Usage: eng/sql-aot-sample.sh <rid>
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
RID="${1:?usage: eng/sql-aot-sample.sh <rid>}"
SAMPLE="$REPO_ROOT/samples/OpenAutoMapper.Samples.Sql"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
: "${OAM_SAMPLE_CONNECTION:?set OAM_SAMPLE_CONNECTION}"

echo "==> Publishing the SQL sample with Native AOT ($RID)"
if ! dotnet publish "$SAMPLE" -c Release -r "$RID" -o "$WORK/out" -p:IlcTreatWarningsAsErrors=false >"$WORK/publish.log" 2>&1; then
  echo "FAIL: publish failed"
  cat "$WORK/publish.log"
  exit 1
fi

WARNINGS="$(grep -oiE '(warning|error) IL[0-9]{4}.*' "$WORK/publish.log" | sed -E 's/ \[[^]]*\]$//' | sort -u || true)"
UNEXPECTED="$(grep -viE 'Microsoft\.Data\.SqlClient|System\.Configuration\.ConfigurationManager' <<<"$WARNINGS" | grep -v '^$' || true)"
if [ -n "$UNEXPECTED" ]; then
  echo "FAIL: trim/AOT warnings outside SqlClient's documented ones (ADR 0001 F1):"
  echo "$UNEXPECTED"
  exit 1
fi
echo "    OK: no trim/AOT warnings from OpenAutoMapper or the sample ($(grep -c . <<<"$WARNINGS" || true) known SqlClient ones)"

echo "==> Running the native sample"
BINARY="$WORK/out/OpenAutoMapper.Samples.Sql"
[ -f "$BINARY.exe" ] && BINARY="$BINARY.exe"
"$BINARY" >"$WORK/output.txt" 2>&1 || { echo "FAIL: the native sample failed:"; cat "$WORK/output.txt"; exit 1; }
if ! diff -u "$SAMPLE/expected-output.txt" "$WORK/output.txt"; then
  echo "FAIL: the native sample's output differs from expected-output.txt"
  exit 1
fi
echo "==> PASS: the native SQL sample printed the expected rows"
