#!/usr/bin/env bash
#
# Packs every published package from an existing build and verifies the packages
# the way consumers will see them. Shared by release.yml, the CI release dry run
# and eng/package-smoke-test.sh, so the three can't drift apart.
#
# Usage: eng/pack-and-verify.sh <output-dir>
#   CONFIGURATION  configuration that was built (default: Release)
#   PACK_VERSION   package version (default: <Version> from Directory.Build.props)
#   GENERATE_SBOM  1 to generate an SBOM next to the packages (release and dry run)
#
# Requires a prior `dotnet build -c $CONFIGURATION` of the solution: packing uses
# --no-build, so pack's collection of the staged analyzer cannot race the
# generator's multi-TFM build (see OpenAutoMapper.csproj, StageGeneratorAnalyzer).

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OUT="${1:?usage: eng/pack-and-verify.sh <output-dir>}"
CONFIG="${CONFIGURATION:-Release}"
mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd)"

PACK_OPTS=(-c "$CONFIG" --no-build -o "$OUT" /p:ContinuousIntegrationBuild=true /p:Deterministic=true)
if [ -n "${PACK_VERSION:-}" ]; then
  PACK_OPTS+=("/p:Version=$PACK_VERSION")
fi

# Packages consumers install. Each must pack; on failure, show pack's output.
for proj in \
  OpenAutoMapper.Abstractions \
  OpenAutoMapper.Core \
  OpenAutoMapper \
  OpenAutoMapper.DependencyInjection \
  OpenAutoMapper.Sql \
  OpenAutoMapper.Sql.SqlServer \
  OpenAutoMapper.Sql.Testing \
  OpenAutoMapper.Cli; do
  echo "==> Packing $proj"
  if ! PACK_LOG="$(dotnet pack "$REPO_ROOT/src/$proj/$proj.csproj" "${PACK_OPTS[@]}" 2>&1)"; then
    echo "FAIL: dotnet pack failed for $proj"
    echo "$PACK_LOG"
    exit 1
  fi
done

# The standalone generator package is best effort, as before (NU5017 when it has
# nothing to pack); consumers get the generator through the OpenAutoMapper package.
echo "==> Packing OpenAutoMapper.Generator (best effort)"
dotnet pack "$REPO_ROOT/src/OpenAutoMapper.Generator/OpenAutoMapper.Generator.csproj" "${PACK_OPTS[@]}" >/dev/null \
  || echo "    (skipped: the generator project produced no standalone package)"

VERSION="${PACK_VERSION:-$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$REPO_ROOT/Directory.Build.props" | head -1)}"
META_PKG="$OUT/OpenAutoMapper.$VERSION.nupkg"

echo "==> Verifying packages ($VERSION)"
for id in OpenAutoMapper.Abstractions OpenAutoMapper.Core OpenAutoMapper OpenAutoMapper.DependencyInjection OpenAutoMapper.Sql OpenAutoMapper.Sql.SqlServer OpenAutoMapper.Sql.Testing OpenAutoMapper.Cli; do
  if [ ! -f "$OUT/$id.$VERSION.nupkg" ]; then
    echo "FAIL: $id.$VERSION.nupkg was not produced in $OUT"
    ls -la "$OUT"
    exit 1
  fi
done

# The meta-package must carry the source generator, or consumers get no generated code.
# (List first, then grep: piping unzip into `grep -q` fails under pipefail when grep
# exits early and unzip gets SIGPIPE.)
META_LISTING="$(unzip -l "$META_PKG")"
if ! grep -q "analyzers/dotnet/cs/OpenAutoMapper.Generator.dll" <<<"$META_LISTING"; then
  echo "FAIL: $META_PKG does not contain analyzers/dotnet/cs/OpenAutoMapper.Generator.dll."
  echo "Refusing to ship a package that would generate nothing for consumers."
  echo "$META_LISTING"
  exit 1
fi
echo "    OK: source generator is bundled in OpenAutoMapper.$VERSION.nupkg"

# The SQL Server package must carry the merged SQL generator (ScriptDom internalized, ADR 0001 D2)
# and must not depend on the generator project or on ScriptDom.
SQL_PKG="$OUT/OpenAutoMapper.Sql.SqlServer.$VERSION.nupkg"
SQL_LISTING="$(unzip -l "$SQL_PKG")"
SQL_ANALYZER="analyzers/dotnet/cs/OpenAutoMapper.Sql.SqlServer.Generator.dll"
if ! grep -q "$SQL_ANALYZER" <<<"$SQL_LISTING"; then
  echo "FAIL: $SQL_PKG does not contain $SQL_ANALYZER."
  echo "$SQL_LISTING"
  exit 1
fi
# The plain generator is ~100 KB; merged with ScriptDom it is several MB.
SQL_ANALYZER_SIZE="$(awk -v f="$SQL_ANALYZER" '$4 == f { print $1 }' <<<"$SQL_LISTING")"
if [ "${SQL_ANALYZER_SIZE:-0}" -lt 2000000 ]; then
  echo "FAIL: $SQL_ANALYZER is ${SQL_ANALYZER_SIZE:-0} bytes; expected the ILRepack output with ScriptDom merged in."
  exit 1
fi
SQL_NUSPEC="$(unzip -p "$SQL_PKG" OpenAutoMapper.Sql.SqlServer.nuspec)"
if grep -qE 'id="(OpenAutoMapper\.Sql\.SqlServer\.Generator|Microsoft\.SqlServer\.TransactSql\.ScriptDom)"' <<<"$SQL_NUSPEC"; then
  echo "FAIL: $SQL_PKG depends on the generator project or on ScriptDom:"
  echo "$SQL_NUSPEC"
  exit 1
fi
if ! grep -q "THIRD-PARTY-NOTICES.md" <<<"$SQL_LISTING"; then
  echo "FAIL: $SQL_PKG lacks THIRD-PARTY-NOTICES.md (the merged generator redistributes ScriptDom)."
  exit 1
fi
if ! grep -q 'id="OpenAutoMapper.Sql"' <<<"$SQL_NUSPEC"; then
  echo "FAIL: $SQL_PKG does not depend on OpenAutoMapper.Sql:"
  echo "$SQL_NUSPEC"
  exit 1
fi
echo "    OK: merged SQL generator ($SQL_ANALYZER_SIZE bytes) is bundled in OpenAutoMapper.Sql.SqlServer.$VERSION.nupkg"

# The CLI must pack as a dotnet tool (oam), or `dotnet tool install` refuses it.
CLI_NUSPEC="$(unzip -p "$OUT/OpenAutoMapper.Cli.$VERSION.nupkg" OpenAutoMapper.Cli.nuspec)"
if ! grep -q 'packageType name="DotnetTool"' <<<"$CLI_NUSPEC"; then
  echo "FAIL: OpenAutoMapper.Cli.$VERSION.nupkg is not a DotnetTool package:"
  echo "$CLI_NUSPEC"
  exit 1
fi
echo "    OK: OpenAutoMapper.Cli.$VERSION.nupkg is a dotnet tool (oam)"

if [ "${GENERATE_SBOM:-0}" = "1" ]; then
  echo "==> Generating SBOM"
  dotnet tool install -g Microsoft.Sbom.DotNetTool >/dev/null 2>&1 || true
  sbom-tool generate \
    -b "$OUT" \
    -bc "$REPO_ROOT/src" \
    -pn OpenAutoMapper \
    -pv "$VERSION" \
    -ps "OpenAutoMapper" \
    -nsb https://github.com/ivahno/openmapper || echo "    SBOM generation skipped"
fi

echo "==> Packages in $OUT:"
ls -1 "$OUT"
