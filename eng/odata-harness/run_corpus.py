"""Runs the corpus against a running native binary and asserts status codes and key results.
Usage: python3 -B eng/odata-harness/run_corpus.py --provider postgres|sqlserver [--base URL] [--stage N] [--token JWT] [--only NAME]"""
import argparse
import http.client
import json
import os
import sys
import urllib.parse

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from corpus import CASES, Ctx, Fail, T1, expect  # noqa: E402

PORTS = {"postgres": 5280, "sqlserver": 5281}


def request_url(case):
    q = case.raw_query if case.raw_query is not None else urllib.parse.urlencode(case.params, quote_via=urllib.parse.quote, safe="")
    return case.path + ("?" + q if q else "")


def headers_for(case, stage, token):
    """Stage only selects cases. The current binary always needs a tenant: X-Tenant: 1, or the token's claim."""
    h = {}
    if token:
        h["Authorization"] = "Bearer " + token
    else:
        h.update(T1)
    for k, v in case.headers.items():
        if v is None:
            h.pop(k, None)
        else:
            h[k] = v
    return h


def get(conn, url, headers):
    conn.request("GET", url, headers=headers)
    r = conn.getresponse()
    raw = r.read().decode("utf-8")
    ctype = r.getheader("Content-Type") or ""
    body = json.loads(raw) if "json" in ctype else (int(raw) if ctype.startswith("text/plain") else raw)
    return r.status, body, raw


def follow(conn, url, headers, page_size, pred, ctx, case):
    seen, pages, next_url = [], 0, url
    while next_url:
        status, body, _ = get(conn, next_url, headers)
        expect(status == 200, f"page {pages}: HTTP {status}")
        expect(len(body["value"]) <= page_size, f"page {pages} has {len(body['value'])} rows > {page_size}")
        seen += [r["Id"] for r in body["value"]]
        pages += 1
        link = body.get("@odata.nextLink")
        next_url = None
        if link:
            u = urllib.parse.urlsplit(link)
            next_url = u.path + ("?" + u.query if u.query else "")
        expect(pages < 50, "too many pages")
    if pred is None:   # next-link-with-top: the first 17 by Id
        exp = sorted(o["id"] for o in ctx.orders())[:17]
    else:
        exp = [o["id"] for o in sorted((o for o in ctx.orders() if pred(o, ctx)), key=lambda o: (-o["total"], o["id"]))]
    expect(seen == exp, f"union of {pages} pages {seen} != {exp}")
    expect(pages > 1, "expected more than one page")
    return pages


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--provider", required=True, choices=PORTS)
    ap.add_argument("--base")
    ap.add_argument("--stage", type=int, default=99, help="run cases of stages <= N (default: all)")
    ap.add_argument("--token")
    ap.add_argument("--only")
    a = ap.parse_args()
    base = urllib.parse.urlsplit(a.base or f"http://127.0.0.1:{PORTS[a.provider]}")
    conn = http.client.HTTPConnection(base.hostname, base.port, timeout=30)
    ctx = Ctx(a.provider, 1)
    passed = failed = 0
    for case in CASES:
        if case.stage > a.stage or (a.only and a.only != case.name):
            continue
        if a.token and "X-Tenant" in case.headers:
            print(f"SKIP {case.name} (X-Tenant is ignored with JWT; see tests/auth.sh)")
            continue
        url = request_url(case)
        try:
            status, body, raw = get(conn, url, headers_for(case, a.stage, a.token))
            expect(status == case.status, f"HTTP {status} != {case.status}: {raw[:300]}")
            if status >= 400 and case.odata_error:
                expect(isinstance(body, dict) and "code" in body.get("error", {}), f"not an OData error body: {raw[:200]}")
            elif isinstance(case.check, tuple):
                _, size, pred = case.check
                follow(conn, url, headers_for(case, a.stage, a.token), size, pred, ctx, case)
            elif case.check:
                case.check(body, ctx)
            passed += 1
            note = (f"  [{body['error']['code']}]" if case.odata_error else "  [not an OData error]") if status >= 400 else ""
            print(f"PASS {case.name}{note}")
        except Fail as e:
            failed += 1
            print(f"FAIL {case.name}: {e}\n     GET {url}")
        except Exception as e:  # noqa: BLE001
            failed += 1
            print(f"FAIL {case.name}: {type(e).__name__}: {e}\n     GET {url}")
            conn.close()
            conn = http.client.HTTPConnection(base.hostname, base.port, timeout=30)
    print(f"\n{a.provider}: {passed} passed, {failed} failed (stage <= {a.stage})")
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
