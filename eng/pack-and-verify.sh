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
  OpenAutoMapper.Sql.Postgres \
  OpenAutoMapper.Sql.Testing \
  OpenAutoMapper.OData \
  OpenAutoMapper.OData.AspNetCore \
  OpenAutoMapper.Cli; do
  echo "==> Packing $proj"
  if ! PACK_LOG="$(dotnet pack "$REPO_ROOT/src/$proj/$proj.csproj" "${PACK_OPTS[@]}" 2>&1)"; then
    echo "FAIL: dotnet pack failed for $proj"
    echo "$PACK_LOG"
    exit 1
  fi
done

# Consumers get the mapper generator bundled inside OpenAutoMapper.nupkg (just as the SQL generator ships inside
# OpenAutoMapper.Sql.SqlServer.nupkg); do not produce a separate OpenAutoMapper.Generator.nupkg.

VERSION="${PACK_VERSION:-$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$REPO_ROOT/Directory.Build.props" | head -1)}"
META_PKG="$OUT/OpenAutoMapper.$VERSION.nupkg"

echo "==> Verifying packages ($VERSION)"
for id in OpenAutoMapper.Abstractions OpenAutoMapper.Core OpenAutoMapper OpenAutoMapper.DependencyInjection OpenAutoMapper.Sql OpenAutoMapper.Sql.SqlServer OpenAutoMapper.Sql.Postgres OpenAutoMapper.Sql.Testing OpenAutoMapper.OData OpenAutoMapper.OData.AspNetCore OpenAutoMapper.Cli; do
  if [ ! -f "$OUT/$id.$VERSION.nupkg" ]; then
    echo "FAIL: $id.$VERSION.nupkg was not produced in $OUT"
    ls -la "$OUT"
    exit 1
  fi
done

# release.yml pushes every package in the output folder, so it must hold exactly the expected ones.
for pkg in "$OUT"/*.nupkg "$OUT"/*.snupkg; do
  [ -e "$pkg" ] || continue
  name="$(basename "$pkg")"
  id="${name%.$VERSION.nupkg}"
  id="${id%.$VERSION.snupkg}"
  case "$id" in
    OpenAutoMapper.Abstractions|OpenAutoMapper.Core|OpenAutoMapper|OpenAutoMapper.DependencyInjection|\
    OpenAutoMapper.Sql|OpenAutoMapper.Sql.SqlServer|OpenAutoMapper.Sql.Postgres|OpenAutoMapper.Sql.Testing|OpenAutoMapper.OData|\
    OpenAutoMapper.OData.AspNetCore|OpenAutoMapper.Cli) ;;
    *)
      echo "FAIL: unexpected package in $OUT: $name (expected version $VERSION of a known package)"
      exit 1
      ;;
  esac
done

# Only the meta-package, the SQL provider packages and OpenAutoMapper.OData carry generators; the SQL core, the testing
# package, the OData hosting package (it brings the OData generator through its dependency) and the tool must not.
for id in OpenAutoMapper.Sql OpenAutoMapper.Sql.Testing OpenAutoMapper.OData.AspNetCore OpenAutoMapper.Cli; do
  LISTING="$(unzip -l "$OUT/$id.$VERSION.nupkg" | awk '{ print $4 }')"
  if grep -q '^analyzers/' <<<"$LISTING"; then
    echo "FAIL: $id.$VERSION.nupkg carries an analyzers/ folder; only OpenAutoMapper, the SQL provider packages and OpenAutoMapper.OData may."
    exit 1
  fi
done

# Each package shows a README on nuget.org: the SQL and OData packages and the tool their own, the others the
# repository's.
REPO_README_TITLE="$(head -1 "$REPO_ROOT/README.md")"
for id in OpenAutoMapper.Abstractions OpenAutoMapper.Core OpenAutoMapper OpenAutoMapper.DependencyInjection OpenAutoMapper.Sql OpenAutoMapper.Sql.SqlServer OpenAutoMapper.Sql.Postgres OpenAutoMapper.Sql.Testing OpenAutoMapper.OData OpenAutoMapper.OData.AspNetCore OpenAutoMapper.Cli; do
  case "$id" in
    OpenAutoMapper.Sql*|OpenAutoMapper.OData*|OpenAutoMapper.Cli) expected="# $id" ;;
    *) expected="$REPO_README_TITLE" ;;
  esac
  title="$(unzip -p "$OUT/$id.$VERSION.nupkg" README.md)"
  title="${title%%$'\n'*}"
  if [ "$title" != "$expected" ]; then
    echo "FAIL: $id.$VERSION.nupkg has the README starting '$title'; expected '$expected'."
    exit 1
  fi
done
# A net8.0 consumer must be able to stay on the 8.0 line of Microsoft.Extensions and System packages: a higher
# floor here is a NU1605 (package downgrade) restore error for any project that pins 8.x (found in OM8).
for pkg in "$OUT"/*."$VERSION".nupkg; do
  NUSPEC="$(unzip -p "$pkg" '*.nuspec')"
  TOO_NEW="$(awk '/targetFramework="net8.0"/ { if ($0 ~ /\/>/) next; inside = 1; next } inside && /<\/group>/ { inside = 0 } inside { print }' <<<"$NUSPEC" \
    | grep -oE 'id="(Microsoft\.Extensions\.[^"]*|System\.[^"]*)" version="[^"]*"' \
    | awk -F'"' '{ version = $4; gsub(/[][()]/, "", version); split(version, part, "."); if (part[1] + 0 > 8) print $2 " " $4 }' || true)"
  if [ -n "$TOO_NEW" ]; then
    echo "FAIL: $(basename "$pkg") requires, on net8.0, versions a net8.0 app pinning 8.x can't satisfy:"
    echo "$TOO_NEW"
    exit 1
  fi
done

# The generator packages stop a build on a compiler too old to load their generator (OM0001), not silently; the SQL
# provider packages' targets also say which SQL generators run (ADR 0003 D5) and import the compiler check beside them.
for id in OpenAutoMapper OpenAutoMapper.Sql.SqlServer OpenAutoMapper.Sql.Postgres; do
  LISTING="$(unzip -l "$OUT/$id.$VERSION.nupkg" | awk '{ print $4 }')"
  if ! grep -qx "buildTransitive/$id.targets" <<<"$LISTING"; then
    echo "FAIL: $id.$VERSION.nupkg lacks buildTransitive/$id.targets (the OM0001 compiler check)."
    echo "$LISTING"
    exit 1
  fi
  if [ "$id" != "OpenAutoMapper" ]; then
    TARGETS="$(unzip -p "$OUT/$id.$VERSION.nupkg" "buildTransitive/$id.targets")"
    if ! grep -qx "buildTransitive/compiler-check.targets" <<<"$LISTING" || ! grep -q "_OpenAutoMapperDetectSqlGenerators" <<<"$TARGETS"; then
      echo "FAIL: $id.$VERSION.nupkg's targets lack the generator detection or the compiler check beside them."
      exit 1
    fi
  fi
done
echo "    OK: exactly the expected packages, each with its README; generators only where they belong, with the compiler check"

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

# The PostgreSQL package carries its generator (nothing merged: it has no dependencies) and depends on Npgsql at the
# floors of ADR 0003 D6: 9.0.4 on net8.0, 10.0.3 on net10.0 and net11.0.
PG_PKG="$OUT/OpenAutoMapper.Sql.Postgres.$VERSION.nupkg"
PG_LISTING="$(unzip -l "$PG_PKG" | awk '{ print $4 }')"
if ! grep -qx "analyzers/dotnet/cs/OpenAutoMapper.Sql.Postgres.Generator.dll" <<<"$PG_LISTING" || ! grep -qx "THIRD-PARTY-NOTICES.md" <<<"$PG_LISTING"; then
  echo "FAIL: OpenAutoMapper.Sql.Postgres.$VERSION.nupkg lacks its generator or THIRD-PARTY-NOTICES.md."
  echo "$PG_LISTING"
  exit 1
fi
PG_NUSPEC="$(unzip -p "$PG_PKG" OpenAutoMapper.Sql.Postgres.nuspec)"
for pair in "net8.0:9.0.4" "net10.0:10.0.3" "net11.0:10.0.3"; do
  tfm="${pair%%:*}"; floor="${pair##*:}"
  found="$(awk -v tfm="$tfm" '$0 ~ "targetFramework=\"" tfm "\"" { inside = 1; next } inside && /<\/group>/ { inside = 0 } inside' <<<"$PG_NUSPEC" | grep -oE 'id="Npgsql" version="[^"]*"' | sed -E 's/.*version="([^"]*)"/\1/')"
  if [ "$found" != "$floor" ]; then
    echo "FAIL: OpenAutoMapper.Sql.Postgres on $tfm depends on Npgsql '${found:-none}', expected $floor (ADR 0003 D6)."
    exit 1
  fi
done
echo "    OK: the PostgreSQL generator is bundled in OpenAutoMapper.Sql.Postgres.$VERSION.nupkg; Npgsql floors 9.0.4 (net8.0), 10.0.3 (net10.0, net11.0)"

# The OData package carries its generator exactly once (ADR 0004 D10, plan RO5) and nothing else under analyzers/, the
# compiler check (OM0001) as its buildTransitive targets, and no dependency on the generator project.
ODATA_PKG="$OUT/OpenAutoMapper.OData.$VERSION.nupkg"
ODATA_LISTING="$(unzip -l "$ODATA_PKG" | awk '{ print $4 }')"
ODATA_ANALYZERS="$(grep '^analyzers/' <<<"$ODATA_LISTING" || true)"
if [ "$ODATA_ANALYZERS" != "analyzers/dotnet/cs/OpenAutoMapper.OData.Generator.dll" ]; then
  echo "FAIL: OpenAutoMapper.OData.$VERSION.nupkg must carry analyzers/dotnet/cs/OpenAutoMapper.OData.Generator.dll exactly once and no other analyzer; it has:"
  echo "${ODATA_ANALYZERS:-(none)}"
  exit 1
fi
ODATA_TARGETS="$(unzip -p "$ODATA_PKG" buildTransitive/OpenAutoMapper.OData.targets 2>/dev/null || true)"
if ! grep -q "_OpenAutoMapperCheckCompiler" <<<"$ODATA_TARGETS"; then
  echo "FAIL: OpenAutoMapper.OData.$VERSION.nupkg lacks buildTransitive/OpenAutoMapper.OData.targets with the OM0001 compiler check."
  exit 1
fi
ODATA_NUSPEC="$(unzip -p "$ODATA_PKG" OpenAutoMapper.OData.nuspec)"
if grep -q 'id="OpenAutoMapper.OData.Generator"' <<<"$ODATA_NUSPEC"; then
  echo "FAIL: OpenAutoMapper.OData.$VERSION.nupkg depends on the generator project."
  exit 1
fi
echo "    OK: the OData generator is bundled once in OpenAutoMapper.OData.$VERSION.nupkg, with the compiler check"

# OpenAutoMapper.OData.AspNetCore carries no analyzer of its own (checked above): its consumers get the OData generator
# through its dependency on OpenAutoMapper.OData, which must therefore not exclude analyzers (or the buildTransitive
# compiler check), as a default ProjectReference's PrivateAssets would.
ASPNET_NUSPEC="$(unzip -p "$OUT/OpenAutoMapper.OData.AspNetCore.$VERSION.nupkg" OpenAutoMapper.OData.AspNetCore.nuspec)"
ODATA_DEPS="$(grep -oE '<dependency id="OpenAutoMapper\.OData"[^>]*>' <<<"$ASPNET_NUSPEC" || true)"
if [ -z "$ODATA_DEPS" ]; then
  echo "FAIL: OpenAutoMapper.OData.AspNetCore.$VERSION.nupkg does not depend on OpenAutoMapper.OData:"
  echo "$ASPNET_NUSPEC"
  exit 1
fi
if grep -qiE 'exclude="[^"]*(Analyzers|Build)' <<<"$ODATA_DEPS"; then
  echo "FAIL: OpenAutoMapper.OData.AspNetCore's dependency on OpenAutoMapper.OData excludes analyzers or build assets, so its"
  echo "consumers would get no OData generator (or no compiler check):"
  echo "$ODATA_DEPS"
  exit 1
fi
if ! grep -q 'Microsoft.AspNetCore.App' <<<"$ASPNET_NUSPEC"; then
  echo "FAIL: OpenAutoMapper.OData.AspNetCore.$VERSION.nupkg lacks its framework reference to Microsoft.AspNetCore.App."
  exit 1
fi
echo "    OK: OpenAutoMapper.OData.AspNetCore.$VERSION.nupkg carries no analyzer and passes the OData generator on through its dependency"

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
