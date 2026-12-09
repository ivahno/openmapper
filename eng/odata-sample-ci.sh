#!/usr/bin/env bash
#
# Publishes samples/OpenAutoMapper.Samples.OData with Native AOT, runs the native binaries against PostgreSQL 18 and
# SQL Server 2022 (compose project oam-odata-sample, started and seeded here), and checks them with eng/odata-harness/
# (ADR 0004 D11):
#   - the corpus on each provider (expected results from seed_model.py), and on the PostgreSQL-only binary;
#   - parity: the same URLs on both providers, JSON compared (collation and format differences are listed, not failures);
#   - results against hand-written SQL run in the containers;
#   - no 5xx under fuzzing, structural and with hostile literals;
#   - optional JWT: a binary started with Auth enabled.
#
# Trim/AOT warnings: the PostgreSQL-only variant publishes with IlcTreatWarningsAsErrors and must have none. The variant
# with both providers carries SqlClient's own warnings (ADR 0001 F1); those, and only those, are allowed: any other IL
# warning fails, as in eng/sql-aot-sample.sh.
#
# Logs: validation-screenshots/odata/logs/ (git-ignored); eng/odata-evidence/ renders them, and drives the sample from a
# browser page, for validation screenshots. Exits non-zero on any failure.
# Usage: eng/odata-sample-ci.sh [rid] [--keep] [--bench]
#   rid: the host's by default; --keep leaves the databases running; --bench also measures the native binary
#   (bench.py: cold start, latency, RSS).
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
SAMPLE="$REPO_ROOT/samples/OpenAutoMapper.Samples.OData"
HARNESS="$REPO_ROOT/eng/odata-harness"
LOGS="$REPO_ROOT/validation-screenshots/odata/logs"
KEEP=false
BENCH=false
RID=""
for arg in "$@"; do
  case "$arg" in
    --keep) KEEP=true ;;
    --bench) BENCH=true ;;
    *) RID="$arg" ;;
  esac
done
if [ -z "$RID" ]; then
  case "$(uname -s)-$(uname -m)" in
    Darwin-arm64) RID=osx-arm64 ;;
    Darwin-x86_64) RID=osx-x64 ;;
    Linux-aarch64) RID=linux-arm64 ;;
    *) RID=linux-x64 ;;
  esac
fi

WORK="$(mktemp -d)"
PIDS=()
COMPOSE=(docker compose -f "$SAMPLE/compose.yaml")
cleanup() {
  for pid in "${PIDS[@]+"${PIDS[@]}"}"; do kill "$pid" 2>/dev/null || true; done
  rm -rf "$WORK"
  if [ "$KEEP" != true ]; then "${COMPOSE[@]}" down -v >/dev/null 2>&1 || true; fi
}
trap cleanup EXIT
mkdir -p "$LOGS"
PY=(python3 -B -I)

# A warning is allowed only when it originates in SqlClient or ConfigurationManager: the member right after the
# code, or the assembly an IL2104/IL3053 names. A warning in our code that merely mentions a SqlClient member fails.
unexpected_warnings() {
  grep -viE "^(warning|error) IL[0-9]{4}: (Assembly '(Microsoft\.Data\.SqlClient(\.[A-Za-z.]+)?|System\.Configuration\.ConfigurationManager)'|(Microsoft\.Data\.SqlClient|System\.Configuration\.ConfigurationManager)\.)" | grep -v '^$' || true
}

# The filter is checked on every run, on lines of both kinds.
ALLOWED=$'warning IL2026: Microsoft.Data.SqlClient.SqlAuthenticationProviderRegistry.EnsureBootstrapped(): Using member \'x\'\nwarning IL2104: Assembly \'Microsoft.Data.SqlClient\' produced trim warnings.\nwarning IL3053: Assembly \'Microsoft.Data.SqlClient.Extensions.Abstractions\' produced AOT analysis warnings.\nwarning IL2104: Assembly \'System.Configuration.ConfigurationManager\' produced trim warnings.'
FORBIDDEN=$'warning IL2026: OpenAutoMapper.Samples.OData.Endpoints.X(): Using member \'Microsoft.Data.SqlClient.SqlCommand.Y\' which has RequiresUnreferencedCodeAttribute\nwarning IL2104: Assembly \'OpenAutoMapper.OData\' produced trim warnings.'
if [ -n "$(unexpected_warnings <<<"$ALLOWED")" ] || [ "$(unexpected_warnings <<<"$FORBIDDEN" | grep -c .)" != "2" ]; then
  echo "FAIL: the warning filter's self-test failed"
  exit 1
fi

publish() {
  local providers="$1" log="$LOGS/publish-$1.log"
  echo "==> Publishing the OData sample with Native AOT (-p:Providers=$providers, $RID)"
  # ILC is incremental: an up-to-date native build prints no warnings. Remove its output so every publish analyzes.
  rm -rf "$SAMPLE/obj/$providers/Release/net11.0/$RID/native"
  if ! dotnet publish "$SAMPLE" -c Release -r "$RID" -p:Providers="$providers" -o "$WORK/$providers" >"$log" 2>&1; then
    echo "FAIL: publish failed ($log)"
    grep -E "error|warning" "$log" | sed -E 's/ \[[^]]*\]$//' | sort -u | head -40
    exit 1
  fi
  local il other n
  il="$(grep -oiE '(warning|error) IL[0-9]{4}.*' "$log" | sed -E 's/ \[[^]]*\]$//' | sort -u || true)"
  other="$(grep -E ': (warning|error) [A-Z]+[0-9]+' "$log" | grep -vE ' IL[0-9]{4}' | sed -E 's/ \[[^]]*\]$//' | sort -u || true)"
  printf '%s\n' "$il" >"$LOGS/warnings-$providers.txt"
  # An up-to-date native build analyzes nothing; make sure ILC really ran, so "0 warnings" means something.
  if ! grep -q "Generating native code" "$log"; then echo "FAIL: ILC did not run ($log)"; exit 1; fi
  n=$(grep -c . <<<"$il" || true)
  if [ -n "$other" ]; then echo "FAIL: non-IL warnings or errors:"; echo "$other"; exit 1; fi
  if [ "$providers" = postgres ] && [ "$n" != 0 ]; then echo "FAIL: the PostgreSQL-only variant has IL warnings:"; echo "$il"; exit 1; fi
  local bad; bad="$(unexpected_warnings <<<"$il")"
  if [ -n "$bad" ]; then echo "FAIL: trim/AOT warnings outside SqlClient's documented ones (ADR 0001 F1):"; echo "$bad"; exit 1; fi
  local size; size=$(wc -c <"$WORK/$providers/OpenAutoMapper.Samples.OData" | tr -d ' ')
  echo "    OK: $n IL warning line(s)$([ "$n" = 0 ] || echo ", all from SqlClient/ConfigurationManager"), binary $((size / 1048576)) MiB"
}

publish postgres
publish all

echo "==> Starting PostgreSQL and SQL Server (compose project oam-odata-sample)"
"${COMPOSE[@]}" up -d --wait >"$LOGS/compose-up.log" 2>&1 || { echo "FAIL: the databases did not become healthy"; cat "$LOGS/compose-up.log"; exit 1; }
echo "==> Seeding"
docker exec -i oam-odata-pg psql -q -v ON_ERROR_STOP=1 -U postgres -d odata_sample <"$HARNESS/db/postgres/init.sql" >"$LOGS/seed-postgres.log" 2>&1 \
  || { echo "FAIL: seeding PostgreSQL"; cat "$LOGS/seed-postgres.log"; exit 1; }
docker exec -i oam-odata-mssql /opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -P 'OData_Sample_2026!' -b <"$HARNESS/db/sqlserver/init.sql" >"$LOGS/seed-sqlserver.log" 2>&1 \
  || { echo "FAIL: seeding SQL Server"; cat "$LOGS/seed-sqlserver.log"; exit 1; }

# Starts a native binary in the background (only processes started here are stopped at the end).
start() {
  local variant="$1" provider="$2" port="$3" name="$4"; shift 4
  # Something else answering on the port would be tested instead of this binary.
  if curl -s -o /dev/null "http://127.0.0.1:$port/"; then echo "FAIL: port $port is already in use"; exit 1; fi
  (cd "$WORK/$variant" && exec env "$@" Database__Provider="$provider" ASPNETCORE_URLS="http://127.0.0.1:$port" \
    ./OpenAutoMapper.Samples.OData >"$LOGS/app-$name.log" 2>&1) &
  local pid=$!
  PIDS+=("$pid")
  for _ in $(seq 1 150); do
    if curl -s -o /dev/null "http://127.0.0.1:$port/odata" && kill -0 "$pid" 2>/dev/null; then echo "    running: $name on :$port (pid $pid)"; return 0; fi
    sleep 0.1
  done
  echo "FAIL: $name did not start"; tail -20 "$LOGS/app-$name.log"; exit 1
}

echo "==> Running the native binaries"
start all postgres 5280 postgres
start all sqlserver 5281 sqlserver
start postgres postgres 5282 postgres-only
start postgres postgres 5283 postgres-jwt Auth__Enabled=true Auth__SigningKey=dev-only-signing-key-change-me-0123456789abcdef

FAILED=0
step() {
  local name="$1"; shift
  echo "==> $name"
  if "$@" >"$LOGS/$name.txt" 2>&1; then
    echo "    OK: $(tail -1 "$LOGS/$name.txt")"
  else
    echo "    FAIL ($LOGS/$name.txt):"
    grep -E "^(FAIL|DIFF|CONTENT|FAILED|port )" "$LOGS/$name.txt" | head -20
    tail -1 "$LOGS/$name.txt"
    FAILED=1
  fi
}

step corpus-postgres "${PY[@]}" "$HARNESS/run_corpus.py" --provider postgres
step corpus-sqlserver "${PY[@]}" "$HARNESS/run_corpus.py" --provider sqlserver
step corpus-postgres-only-binary "${PY[@]}" "$HARNESS/run_corpus.py" --provider postgres --base http://127.0.0.1:5282
step jwt "$HARNESS/auth.sh" http://127.0.0.1:5283
step parity "${PY[@]}" "$HARNESS/parity.py"
step direct-sql "${PY[@]}" "$HARNESS/direct_sql.py"
step fuzz "${PY[@]}" "$HARNESS/fuzz.py" 1000
step fuzz-literals "${PY[@]}" "$HARNESS/fuzz.py" 1000 --literals
if [ "$BENCH" = true ]; then
  step bench "${PY[@]}" "$HARNESS/bench.py" "$WORK/all/OpenAutoMapper.Samples.OData" postgres sqlserver
fi

if [ "$FAILED" != 0 ]; then
  echo "==> FAIL: see $LOGS"
  exit 1
fi
echo "==> PASS: the native OData sample answered the corpus on PostgreSQL and SQL Server ($RID)"
