#!/usr/bin/env bash
#
# Publishes tests/OpenAutoMapper.OData.AotProbe with Native AOT (TrimMode=full, IlcTreatWarningsAsErrors) and checks
# that the OData generator's code is AOT-clean: the publish log has no warning of any kind, and the native binary
# prints exactly expected-output.txt (JSON written from a fake DbDataReader, view models read back, the member tables).
#
# Usage: eng/odata-aot-probe.sh <rid>     e.g. osx-arm64, linux-x64, win-x64
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
RID="${1:?usage: eng/odata-aot-probe.sh <rid>}"
PROBE="$REPO_ROOT/tests/OpenAutoMapper.OData.AotProbe"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

echo "==> Publishing the OData AOT probe ($RID)"
if ! dotnet publish "$PROBE" -c Release -r "$RID" -o "$WORK/out" >"$WORK/publish.log" 2>&1; then
  echo "FAIL: publish failed"
  cat "$WORK/publish.log"
  exit 1
fi
# Any warning fails, except one line macOS's dsymutil prints for the runtime pack's own static library (a bare
# hello-world prints it too): "warning: (arm64)  skipping debug map object with duplicate name and timestamp: … libRuntime…".
WARNINGS="$(grep -i "warning" "$WORK/publish.log" | grep -vE "warning: \((arm64|x86_64)\) +skipping debug map object with duplicate name and timestamp: .*/libRuntime\.[A-Za-z]+\.a\(" || true)"
if [ -n "$WARNINGS" ]; then
  echo "FAIL: the publish produced warnings:"
  sort -u <<<"$WARNINGS"
  exit 1
fi
echo "    OK: published with 0 warnings ($(du -h "$WORK/out/OpenAutoMapper.OData.AotProbe"* | head -1 | cut -f1))"

echo "==> Running the native probe"
BINARY="$WORK/out/OpenAutoMapper.OData.AotProbe"
[ -f "$BINARY" ] || BINARY="$BINARY.exe"
# Compared without carriage returns: on Windows the binary writes CRLF, and a checkout may give the file either ending.
"$BINARY" | tr -d '\r' >"$WORK/actual.txt"
tr -d '\r' <"$PROBE/expected-output.txt" >"$WORK/expected.txt"
if ! diff -u "$WORK/expected.txt" "$WORK/actual.txt"; then
  echo "FAIL: the native probe's output differs from expected-output.txt"
  exit 1
fi
cat "$WORK/actual.txt"
echo "==> PASS: the OData generator's code runs under Native AOT ($RID)"
