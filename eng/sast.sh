#!/usr/bin/env bash
# SAST: Semgrep Community Edition over every file git tracks (C#, the workflows, Python and shell scripts, secrets),
# in a pinned container, then eng/sast-gate.py on its findings.
#
#   eng/sast.sh <out-dir> [--mode enforce|override|report]
#
# Writes <out-dir>/semgrep.json and <out-dir>/semgrep.sarif. --mode enforce (the default) fails on a Medium, High or
# Critical finding and on a suppression comment without a rule id and a reason; override and report list the same
# findings as warnings and pass. The rule sets come from the Semgrep registry at run time, so a new rule can surface a
# finding in code that didn't change; the weekly run in .github/workflows/sast.yml reports those between pull requests.
set -euo pipefail

if [[ $# -lt 1 ]]; then
    echo "usage: eng/sast.sh <out-dir> [--mode enforce|override|report]" >&2
    exit 2
fi

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OUT="$1"
shift
mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd)"

# Semgrep CE 1.188.0; the digest pins the multi-architecture image.
IMAGE="semgrep/semgrep:1.188.0@sha256:6b9720fe4840fd9469f9189ce61a8cfa5ff6200c786e7ef5a822c3ec58f880c8"
CONFIGS=(p/default p/csharp p/github-actions p/python p/secrets)

args=()
for config in "${CONFIGS[@]}"; do
    args+=(--config "$config")
done

# Read-only source; Semgrep lists the files with git, which needs the checkout marked safe for another user id.
# --metrics=off: no usage data is sent; the rule sets are still downloaded from the registry.
docker run --rm \
    --user "$(id -u):$(id -g)" \
    -e HOME=/tmp \
    -e GIT_CONFIG_COUNT=1 -e GIT_CONFIG_KEY_0=safe.directory -e GIT_CONFIG_VALUE_0=/src \
    -v "$ROOT:/src:ro" \
    -v "$OUT:/out" \
    -w /src \
    "$IMAGE" \
    semgrep scan --metrics=off --disable-version-check --quiet "${args[@]}" \
        --json-output=/out/semgrep.json --sarif-output=/out/semgrep.sarif

python3 -I "$ROOT/eng/sast-gate.py" "$OUT/semgrep.json" --root "$ROOT" "$@"
