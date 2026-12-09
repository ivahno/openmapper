#!/usr/bin/env bash
# JWT checks against a binary started with Auth__Enabled=true and Auth__SigningKey=<dev key> (eng/odata-sample-ci.sh
# starts one): eng/odata-harness/auth.sh BASE_URL
set -uo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
B="${1:?usage: eng/odata-harness/auth.sh BASE_URL}"
T1=$(python3 -B -I "$HERE/mint-token.py" --tenant 1)
T2=$(python3 -B -I "$HERE/mint-token.py" --tenant 2)
NOT=$(python3 -B -I "$HERE/mint-token.py" --no-tenant)
EXP=$(python3 -B -I "$HERE/mint-token.py" --expired)
BAD=$(python3 -B -I "$HERE/mint-token.py" --key "some-other-key-that-is-also-32-bytes-long!!")
fail=0
check() { # name expected-status curl-args...
  local name=$1 want=$2; shift 2
  local got; got=$(curl -s -o /dev/null -w '%{http_code}' "$@")
  if [ "$got" = "$want" ]; then echo "PASS $name ($got)"; else echo "FAIL $name: HTTP $got != $want"; fail=1; fi
}
count() { curl -s -H "Authorization: Bearer $1" "${@:2}" "$B/odata/Orders?%24count=true&%24top=0" | python3 -B -I -c 'import json,sys; print(json.load(sys.stdin)["@odata.count"])'; }
check no-token 401 "$B/odata/Orders"
check no-token-metadata 401 "$B/odata/\$metadata"
check bad-signature 401 -H "Authorization: Bearer $BAD" "$B/odata/Orders"
check expired 401 -H "Authorization: Bearer $EXP" "$B/odata/Orders"
check no-tenant-claim 403 -H "Authorization: Bearer $NOT" "$B/odata/Orders"
check tenant-1 200 -H "Authorization: Bearer $T1" "$B/odata/Orders"
check x-tenant-header-alone-ignored 401 -H "X-Tenant: 1" "$B/odata/Orders"
check rows-no-token 401 "$B/rows/Orders"
check rows-x-tenant-header-alone-ignored 401 -H "X-Tenant: 1" "$B/rows/Orders"
check rows-no-tenant-claim 403 -H "Authorization: Bearer $NOT" "$B/rows/Orders"
check rows-tenant-1 200 -H "Authorization: Bearer $T1" "$B/rows/Orders?%24top=1"
c1=$(count "$T1"); c2=$(count "$T2"); c1h=$(count "$T1" -H "X-Tenant: 2")
[ "$c1" = 40 ] && echo "PASS tenant-1-from-claim ($c1 orders)" || { echo "FAIL tenant-1-from-claim: $c1"; fail=1; }
[ "$c2" = 20 ] && echo "PASS tenant-2-from-claim ($c2 orders)" || { echo "FAIL tenant-2-from-claim: $c2"; fail=1; }
[ "$c1h" = 40 ] && echo "PASS claim-wins-over-X-Tenant ($c1h orders)" || { echo "FAIL claim-wins-over-X-Tenant: $c1h"; fail=1; }
exit $fail
