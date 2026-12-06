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
# Usage: eng/sql-aot-sample.sh <rid> [--publish-only]
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
RID="${1:?usage: eng/sql-aot-sample.sh <rid> [--publish-only]}"
PUBLISH_ONLY="${2:-}"
SAMPLE="$REPO_ROOT/samples/OpenAutoMapper.Samples.Sql"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
if [ "$PUBLISH_ONLY" != "--publish-only" ]; then
  : "${OAM_SAMPLE_CONNECTION:?set OAM_SAMPLE_CONNECTION}"
fi

# A warning is allowed only when it originates in SqlClient or ConfigurationManager: the member right after the
# code, or the assembly an IL2104/IL3053 names. A warning in our code that merely mentions a SqlClient member fails.
unexpected_warnings() {
  grep -viE "^(warning|error) IL[0-9]{4}: (Assembly '(Microsoft\.Data\.SqlClient(\.[A-Za-z.]+)?|System\.Configuration\.ConfigurationManager)'|(Microsoft\.Data\.SqlClient|System\.Configuration\.ConfigurationManager)\.)" | grep -v '^$' || true
}

# The filter is checked on every run, on lines of both kinds.
ALLOWED=$'warning IL2026: Microsoft.Data.SqlClient.SqlAuthenticationProviderRegistry.EnsureBootstrapped(): Using member \'x\'\nwarning IL2104: Assembly \'Microsoft.Data.SqlClient\' produced trim warnings.\nwarning IL3053: Assembly \'Microsoft.Data.SqlClient.Extensions.Abstractions\' produced AOT analysis warnings.\nwarning IL2104: Assembly \'System.Configuration.ConfigurationManager\' produced trim warnings.'
FORBIDDEN=$'warning IL2026: OpenAutoMapper.Samples.Sql.Queries.X(): Using member \'Microsoft.Data.SqlClient.SqlCommand.Y\' which has RequiresUnreferencedCodeAttribute\nwarning IL2104: Assembly \'OpenAutoMapper.Sql\' produced trim warnings.'
if [ -n "$(unexpected_warnings <<<"$ALLOWED")" ] || [ "$(unexpected_warnings <<<"$FORBIDDEN" | grep -c .)" != "2" ]; then
  echo "FAIL: the warning filter's self-test failed"
  exit 1
fi

echo "==> Publishing the SQL sample with Native AOT ($RID)"
if ! dotnet publish "$SAMPLE" -c Release -r "$RID" -o "$WORK/out" -p:IlcTreatWarningsAsErrors=false >"$WORK/publish.log" 2>&1; then
  echo "FAIL: publish failed"
  cat "$WORK/publish.log"
  exit 1
fi

WARNINGS="$(grep -oiE '(warning|error) IL[0-9]{4}.*' "$WORK/publish.log" | sed -E 's/ \[[^]]*\]$//' | sort -u || true)"
UNEXPECTED="$(unexpected_warnings <<<"$WARNINGS")"
if [ -n "$UNEXPECTED" ]; then
  echo "FAIL: trim/AOT warnings outside SqlClient's documented ones (ADR 0001 F1):"
  echo "$UNEXPECTED"
  exit 1
fi
echo "    OK: no trim/AOT warnings from OpenAutoMapper or the sample ($(grep -c . <<<"$WARNINGS" || true) known SqlClient ones)"

if [ "$PUBLISH_ONLY" = "--publish-only" ]; then
  echo "==> PASS: the SQL sample publishes with Native AOT ($RID)"
  exit 0
fi

echo "==> Running the native sample"
BINARY="$WORK/out/OpenAutoMapper.Samples.Sql"
[ -f "$BINARY.exe" ] && BINARY="$BINARY.exe"
"$BINARY" >"$WORK/output.txt" 2>&1 || { echo "FAIL: the native sample failed:"; cat "$WORK/output.txt"; exit 1; }
if ! diff -u "$SAMPLE/expected-output.txt" "$WORK/output.txt"; then
  echo "FAIL: the native sample's output differs from expected-output.txt"
  exit 1
fi
echo "==> PASS: the native SQL sample printed the expected rows"
