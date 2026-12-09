#!/usr/bin/env bash
#
# The native OData sample against the standard stack, Microsoft.AspNetCore.OData + EF Core, on the same PostgreSQL data
# and URLs (PLAN-odata.md OD10/K4; results in docs/odata-benchmarks.md):
#   (a) the sample, PostgreSQL-only, Native AOT        (as eng/odata-sample-ci.sh publishes it)
#   (b) the same sample, JIT (framework-dependent publish)
#   (c) tests/OpenAutoMapper.Benchmarks.OData.Comparison, JIT (framework-dependent publish)
#   (d) the same comparison app with PublishAot=true: first with the repository's settings, then with
#       TreatWarningsAsErrors=false (warnings stay warnings; nothing is suppressed), then run.
# Correctness first (tests/OpenAutoMapper.Benchmarks.OData.Comparison/bench/compare.py check), then the measurements.
#
# Database: its own PostgreSQL 18 (compose project oam-odata-bench, container oam-bench-pg, 127.0.0.1:35432), seeded
# from the sample's harness/db/postgres/init.sql, removed at the end unless --keep.
# Output: validation-screenshots/odata/logs/bench-comparison.txt (git-ignored) and the logs next to it.
# Needs Docker, k6 and the .NET 11 SDK; macOS (sysctl, stat -f), as the dev machine. Installs dotnet-counters in a
# temporary folder.
# Usage: eng/odata-bench.sh [--rounds N] [--keep]
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
SAMPLE="$REPO_ROOT/samples/OpenAutoMapper.Samples.OData"
APP="$REPO_ROOT/tests/OpenAutoMapper.Benchmarks.OData.Comparison"
LOGS="$REPO_ROOT/validation-screenshots/odata/logs"
OUT="$LOGS/bench-comparison.txt"
ROUNDS=3
KEEP=false
while [ $# -gt 0 ]; do
  case "$1" in
    --rounds) ROUNDS="$2"; shift ;;
    --keep) KEEP=true ;;
    *) echo "unknown argument: $1"; exit 2 ;;
  esac
  shift
done
case "$(uname -s)-$(uname -m)" in
  Darwin-arm64) RID=osx-arm64 ;;
  Darwin-x86_64) RID=osx-x64 ;;
  Linux-aarch64) RID=linux-arm64 ;;
  *) RID=linux-x64 ;;
esac

WORK="$(mktemp -d)"
COMPOSE=(docker compose -f "$APP/compose.yaml")
DPID=""
cleanup() {
  if [ -n "$DPID" ]; then kill "$DPID" 2>/dev/null || true; fi
  rm -rf "$WORK"
  if [ "$KEEP" != true ]; then "${COMPOSE[@]}" down -v >/dev/null 2>&1 || true; fi
}
trap cleanup EXIT
mkdir -p "$LOGS"
exec > >(tee "$OUT") 2>&1
PY=(python3 -B -I)

echo "==> Machine and versions"
echo "    $(sysctl -n machdep.cpu.brand_string 2>/dev/null || uname -m), $(sysctl -n hw.ncpu 2>/dev/null || nproc) cores, $(( $(sysctl -n hw.memsize 2>/dev/null || echo 0) / 1073741824 )) GiB; $(sw_vers -productName 2>/dev/null) $(sw_vers -productVersion 2>/dev/null) ($(uname -sr))"
echo "    .NET SDK $(dotnet --version); runtimes: $(dotnet --list-runtimes | awk '/NETCore.App 11|AspNetCore.App 11/ {printf "%s %s; ", $1, $2}')"
echo "    $(docker --version); k6 $(k6 version | awk '{print $2}'); $(python3 --version)"
echo "    load on the machine at start: $(uptime | sed 's/.*load average/load average/')"

echo "==> PostgreSQL 18 (oam-bench-pg, 127.0.0.1:35432)"
"${COMPOSE[@]}" up -d --wait >"$LOGS/bench-compose-up.log" 2>&1 || { echo "FAIL: the database did not become healthy"; cat "$LOGS/bench-compose-up.log"; exit 1; }
docker exec -i oam-bench-pg psql -q -v ON_ERROR_STOP=1 -U postgres -d odata_sample <"$SAMPLE/harness/db/postgres/init.sql" >"$LOGS/bench-seed.log" 2>&1 \
  || { echo "FAIL: seeding"; cat "$LOGS/bench-seed.log"; exit 1; }
echo "    $(docker exec oam-bench-pg psql -U postgres -tAc 'SELECT version()' | cut -d, -f1); rows: $(docker exec oam-bench-pg psql -U postgres -d odata_sample -tAc \
  "SELECT format('%s orders, %s lines, %s customers, %s products', (SELECT count(*) FROM orders), (SELECT count(*) FROM order_lines), (SELECT count(*) FROM customers), (SELECT count(*) FROM products))")"

il_warnings() { grep -oE '(warning|error) IL[0-9]{4}.*' "$1" | sed -E 's/ \[[^]]*\]$//' | sort -u || true; }

echo "==> (a) the sample, PostgreSQL-only, Native AOT ($RID)"
rm -rf "$SAMPLE/obj/postgres/Release/net11.0/$RID/native"
dotnet publish "$SAMPLE" -c Release -r "$RID" -p:Providers=postgres -o "$WORK/a" >"$LOGS/bench-publish-a.log" 2>&1 || { echo "FAIL: publish (a)"; tail -30 "$LOGS/bench-publish-a.log"; exit 1; }
grep -q "Generating native code" "$LOGS/bench-publish-a.log" || { echo "FAIL: ILC did not run for (a)"; exit 1; }
echo "    IL warnings: $(il_warnings "$LOGS/bench-publish-a.log" | grep -c . || true)"

echo "==> (b) the same sample, JIT (framework-dependent)"
dotnet publish "$SAMPLE" -c Release -p:Providers=postgres -p:PublishAot=false -o "$WORK/b" >"$LOGS/bench-publish-b.log" 2>&1 || { echo "FAIL: publish (b)"; tail -30 "$LOGS/bench-publish-b.log"; exit 1; }

echo "==> (c) Microsoft.AspNetCore.OData + EF Core, JIT (framework-dependent)"
dotnet publish "$APP" -c Release -o "$WORK/c" >"$LOGS/bench-publish-c.log" 2>&1 || { echo "FAIL: publish (c)"; tail -30 "$LOGS/bench-publish-c.log"; exit 1; }
echo "    resolved: $("${PY[@]}" -c '
import json, sys
libs = json.load(open(sys.argv[1]))["libraries"]
want = ("Microsoft.AspNetCore.OData", "Microsoft.OData.Core", "Microsoft.OData.ModelBuilder", "Microsoft.EntityFrameworkCore", "Npgsql.EntityFrameworkCore.PostgreSQL", "Npgsql")
print(", ".join(k.replace("/", " ") for k in libs if k.split("/")[0] in want))' "$WORK/c/OpenAutoMapper.Benchmarks.OData.Comparison.deps.json")"
echo "    the sample (a, b) resolved: $("${PY[@]}" -c '
import json, sys
libs = json.load(open(sys.argv[1]))["libraries"]
print(", ".join(k.replace("/", " ") for k in libs if k.split("/")[0] in ("Npgsql",)))' "$WORK/b/OpenAutoMapper.Samples.OData.deps.json")"
echo "    GC: (b) Server=$(grep -o '"System.GC.Server": [a-z]*' "$WORK/b/OpenAutoMapper.Samples.OData.runtimeconfig.json" | awk '{print $2}'), (c) Server=$(grep -o '"System.GC.Server": [a-z]*' "$WORK/c/OpenAutoMapper.Benchmarks.OData.Comparison.runtimeconfig.json" | awk '{print $2}'), (a) $(grep -oE 'System.GC.(Server|DynamicAdaptationMode)=[a-z0-9]+' "$SAMPLE/obj/postgres/Release/net11.0/$RID/native/OpenAutoMapper.Samples.OData.ilc.rsp" | tr '\n' ' ')"

echo "==> (d) Microsoft.AspNetCore.OData + EF Core, PublishAot=true ($RID)"
rm -rf "$APP/obj/Release/net11.0/$RID"
if dotnet publish "$APP" -c Release -r "$RID" -p:PublishAot=true -o "$WORK/d1" >"$LOGS/bench-publish-d1-defaults.log" 2>&1; then
  echo "    with the repository's settings (TreatWarningsAsErrors=true): published"
else
  echo "    with the repository's settings (TreatWarningsAsErrors=true): FAILED, the AOT analyzers' warnings are errors:"
  il_warnings "$LOGS/bench-publish-d1-defaults.log" | sed -E "s#$REPO_ROOT/##; s/^/      /"
fi
rm -rf "$APP/obj/Release/net11.0/$RID"
if dotnet publish "$APP" -c Release -r "$RID" -p:PublishAot=true -p:TreatWarningsAsErrors=false -o "$WORK/d" >"$LOGS/bench-publish-d2-twae-false.log" 2>&1; then
  grep -q "Generating native code" "$LOGS/bench-publish-d2-twae-false.log" || { echo "FAIL: ILC did not run for (d)"; exit 1; }
  il_warnings "$LOGS/bench-publish-d2-twae-false.log" >"$LOGS/bench-publish-d2-warnings.txt"
  echo "    with TreatWarningsAsErrors=false: published, $(grep -c . "$LOGS/bench-publish-d2-warnings.txt") distinct IL warning lines ($LOGS/bench-publish-d2-warnings.txt), by code:"
  grep -oE '^warning IL[0-9]{4}' "$LOGS/bench-publish-d2-warnings.txt" | sort | uniq -c | sed 's/^/      /'
  echo "      assemblies with trim (IL2104) or AOT (IL3053) warnings: $(grep -oE "IL(2104|3053): Assembly '[^']+'" "$LOGS/bench-publish-d2-warnings.txt" | sed -E "s/.*'([^']+)'/\1/" | sort -u | tr '\n' ' ')"
  (cd "$WORK/d" && exec env ConnectionStrings__postgres="Host=127.0.0.1;Port=35432;Database=odata_sample;Username=postgres;Password=odata;Maximum Pool Size=20" \
     ASPNETCORE_URLS=http://127.0.0.1:5394 ./OpenAutoMapper.Benchmarks.OData.Comparison >"$LOGS/bench-run-d.log" 2>&1) &
  DPID=$!
  for _ in $(seq 1 50); do
    if ! kill -0 "$DPID" 2>/dev/null || curl -s -o /dev/null http://127.0.0.1:5394/odata; then break; fi
    sleep 0.1
  done
  if kill -0 "$DPID" 2>/dev/null; then
    code=$(curl -s -o "$WORK/d-body" -w '%{http_code}' -H 'X-Tenant: 1' 'http://127.0.0.1:5394/odata/Orders?$top=10' || true)
    echo "    run: GET /odata/Orders?\$top=10 -> $code $(head -c 300 "$WORK/d-body")"
    kill "$DPID" 2>/dev/null || true
  else
    wait "$DPID" && rc=0 || rc=$?
    echo "    run: the binary exited at startup (exit code $rc) before serving a request:"
    grep -E "^Unhandled exception|^\s+at " "$LOGS/bench-run-d.log" | head -8 | sed 's/^/      /'
  fi
  DPID=""
else
  echo "    with TreatWarningsAsErrors=false: FAILED ($LOGS/bench-publish-d2-twae-false.log)"
  grep -E "error" "$LOGS/bench-publish-d2-twae-false.log" | sed -E 's/ \[[^]]*\]$//' | sort -u | head -20
fi

echo "==> Sizes"
size_of() { find "$1" -type f ! -name '*.pdb' ! -path '*.dSYM/*' -exec stat -f%z {} + 2>/dev/null | awk '{s+=$1} END {printf "%.1f MiB", s/1048576}'; }
shared="$(dirname "$(dirname "$(dotnet --list-runtimes | awk '/NETCore.App 11/ {gsub(/[\[\]]/,"",$3); print $3"/"$2; exit}')")")"
echo "    (a) native binary $(stat -f%z "$WORK/a/OpenAutoMapper.Samples.OData" | awk '{printf "%.1f MiB", $1/1048576}'); publish folder without symbols $(size_of "$WORK/a")"
echo "    (b) publish folder (framework-dependent) $(size_of "$WORK/b")"
echo "    (c) publish folder (framework-dependent) $(size_of "$WORK/c")"
[ -f "$WORK/d/OpenAutoMapper.Benchmarks.OData.Comparison" ] && echo "    (d) native binary $(stat -f%z "$WORK/d/OpenAutoMapper.Benchmarks.OData.Comparison" | awk '{printf "%.1f MiB", $1/1048576}') (does not run, see above)"
echo "    shared runtime the JIT setups also need: Microsoft.NETCore.App 11.0.0 $(size_of "$shared/Microsoft.NETCore.App/11.0.0") + Microsoft.AspNetCore.App 11.0.0 $(size_of "$shared/Microsoft.AspNetCore.App/11.0.0")"

cat >"$WORK/setups.json" <<EOF
{
  "a": {"label": "(a) native sample, AOT", "argv": ["$WORK/a/OpenAutoMapper.Samples.OData"], "cwd": "$WORK/a", "probe": null},
  "b": {"label": "(b) native sample, JIT", "argv": ["$WORK/b/OpenAutoMapper.Samples.OData"], "cwd": "$WORK/b", "env": {"DOTNET_ROOT": "${DOTNET_ROOT:-}"},
        "probe": "$WORK/c/OpenAutoMapper.Benchmarks.OData.Comparison.dll"},
  "c": {"label": "(c) AspNetCore.OData + EF Core, JIT", "argv": ["$WORK/c/OpenAutoMapper.Benchmarks.OData.Comparison"], "cwd": "$WORK/c", "env": {"DOTNET_ROOT": "${DOTNET_ROOT:-}"},
        "probe": "$WORK/c/OpenAutoMapper.Benchmarks.OData.Comparison.dll"}
}
EOF

echo "==> Correctness: the same rows from (a) and (c) for every benchmark URL (and (b) identical to (a))"
"${PY[@]}" "$APP/bench/compare.py" check "$WORK/setups.json" || { echo "FAIL: the services disagree; not measuring"; exit 1; }

echo "==> dotnet-counters (allocations through EventPipe, which the native binary supports too)"
dotnet tool install dotnet-counters --tool-path "$WORK/tools" >"$LOGS/bench-tools.log" 2>&1 || { echo "FAIL: installing dotnet-counters"; cat "$LOGS/bench-tools.log"; exit 1; }
export DOTNET_COUNTERS="$WORK/tools/dotnet-counters"
echo "    dotnet-counters $("$DOTNET_COUNTERS" --version)"

echo "==> Measuring: $ROUNDS rounds, setups interleaved"
# Written after every round and kept when a later step fails (the trap removes $WORK, not $LOGS).
"${PY[@]}" "$APP/bench/compare.py" bench "$WORK/setups.json" "$LOGS/bench-comparison.json" --rounds "$ROUNDS"
"${PY[@]}" "$APP/bench/compare.py" report "$LOGS/bench-comparison.json"
echo "    load on the machine at the end: $(uptime | sed 's/.*load average/load average/')"
echo "==> Done: $OUT, raw numbers in $LOGS/bench-comparison.json"
