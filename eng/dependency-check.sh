#!/usr/bin/env bash
# OWASP Dependency-Check over every package the solution resolves (direct and transitive, every project and target
# framework). Run after `dotnet restore OpenAutoMapper.slnx`, from the repository root.
#
#   eng/dependency-check.sh <work-dir>
#
# Writes <work-dir>/packages.json (the resolved packages, also the input of `dependency-gate.py age`) and
# <work-dir>/report/dependency-check-report.{html,json}. Fails when a finding the suppression file doesn't cover is
# High or Critical (CVSS 7.0 or more).
#
# NVD_API_KEY            the NVD API key (the repository secret in CI); without it the vulnerability data comes from
#                        Dependency-Check's public NVD mirror, as on pull requests from forks and Dependabot.
# DEPENDENCY_CHECK_DATA  where the vulnerability database is kept between runs (default <work-dir>/data).
set -euo pipefail

# Pinned: a new Dependency-Check can change what it matches. Bump deliberately, with the suppressions.
IMAGE="owasp/dependency-check:13.0.0@sha256:0e8f69ad5b00d62000937f4e57189812343f6903d9c83ee712012d51542a020a"
MIRROR="https://dependency-check.github.io/DependencyCheck_Builder/nvd_cache/"

WORK="${1:?usage: eng/dependency-check.sh <work-dir>}"
mkdir -p "$WORK"
WORK="$(cd "$WORK" && pwd)"
DATA="${DEPENDENCY_CHECK_DATA:-$WORK/data}"
mkdir -p "$DATA" "$WORK/report"
rm -rf "$WORK/scan"

dotnet package list --project OpenAutoMapper.slnx --include-transitive --format json >"$WORK/packages.json"
NUGET_ROOT="${NUGET_PACKAGES:-$(dotnet nuget locals global-packages --list | sed -E 's/^global-packages: //')}"
python3 eng/dependency-gate.py collect "$WORK/packages.json" "${NUGET_ROOT%/}" "$WORK/scan"

if [ -n "${NVD_API_KEY:-}" ]; then
  source_args=(--nvdApiKey "$NVD_API_KEY")
  echo "NVD data: the NVD API (key set)"
else
  source_args=(--nvdDatafeed "$MIRROR")
  echo "NVD data: $MIRROR (no NVD_API_KEY)"
fi

# Runs as the calling user, so the cache and the report stay writable and readable on a Linux runner.
docker run --rm --user "$(id -u):$(id -g)" \
  -v "$WORK/scan:/src:ro" \
  -v "$PWD/eng/dependency-check-suppressions.xml:/suppressions.xml:ro" \
  -v "$DATA:/usr/share/dependency-check/data" \
  -v "$WORK/report:/report" \
  "$IMAGE" \
  --scan /src --project OpenAutoMapper --out /report --format HTML --format JSON \
  --suppression /suppressions.xml --disableOssIndex --disableRetireJs "${source_args[@]}"

python3 eng/dependency-gate.py vulnerabilities "$WORK/report/dependency-check-report.json" --min-cvss 7.0
