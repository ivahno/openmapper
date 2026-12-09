"""Runs every successful corpus URL on both providers and compares the JSON.
Raw: byte-level after removing the host:port. Normalized: numbers compared as decimals (scale ignored), date-times as
UTC instants. Reports, per URL: identical / format-only difference / content difference (collation-dependent or not).
Usage: python3 -B eng/odata-harness/parity.py [--stage N]"""
import argparse
import http.client
import json
import os
import re
import sys
from datetime import datetime, timezone
from decimal import Decimal

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from corpus import CASES  # noqa: E402
from run_corpus import PORTS, get, headers_for, request_url  # noqa: E402

DT = re.compile(r"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?([+-]\d{2}:\d{2}|Z)$")
HOST = re.compile(r"http://127\.0\.0\.1:\d+")


def normalize(v):
    if isinstance(v, dict):
        return {k: normalize(x) for k, x in v.items()}
    if isinstance(v, list):
        return [normalize(x) for x in v]
    if isinstance(v, bool) or v is None:
        return v
    if isinstance(v, (int, float, Decimal)):
        d = Decimal(str(v))
        return str(d.normalize()) if d != d.to_integral() else str(d.to_integral())
    if isinstance(v, str):
        if DT.match(v):
            return datetime.fromisoformat(v.replace("Z", "+00:00")).astimezone(timezone.utc).isoformat()
        return HOST.sub("http://HOST", v)
    return v


def close(a, b, path="$"):
    """Equal except for numbers within 1e-6 (or 9 significant digits) (aggregate precision/scale differences)."""
    if isinstance(a, dict) and isinstance(b, dict):
        return a.keys() == b.keys() and all(close(a[k], b[k]) for k in a)
    if isinstance(a, list) and isinstance(b, list):
        return len(a) == len(b) and all(close(x, y) for x, y in zip(a, b))
    try:
        x, y = Decimal(a), Decimal(b)
        return x == y or abs(x - y) <= max(abs(x) * Decimal("1e-9"), Decimal("1e-6"))
    except Exception:  # noqa: BLE001
        return a == b


def textual(raw):
    """JSON with numbers kept as their text, and the host removed, to show raw differences."""
    try:
        return json.loads(HOST.sub("http://HOST", raw), parse_float=str, parse_int=str)
    except ValueError:
        return raw


def first_diff(a, b, path="$"):
    if type(a) is not type(b):
        return f"{path}: {a!r} vs {b!r}"
    if isinstance(a, dict):
        for k in sorted(set(a) | set(b)):
            if k not in a or k not in b:
                return f"{path}.{k}: missing on one side"
            d = first_diff(a[k], b[k], f"{path}.{k}")
            if d:
                return d
        return None
    if isinstance(a, list):
        if len(a) != len(b):
            return f"{path}: {len(a)} vs {len(b)} items"
        for i, (x, y) in enumerate(zip(a, b)):
            d = first_diff(x, y, f"{path}[{i}]")
            if d:
                return d
        return None
    return None if a == b else f"{path}: {a!r} vs {b!r}"


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--stage", type=int, default=99)
    a = ap.parse_args()
    conns = {p: http.client.HTTPConnection("127.0.0.1", port, timeout=30) for p, port in PORTS.items()}
    identical = fmt = coll = numeric = content = 0
    report = []
    for case in CASES:
        if case.stage > a.stage or case.status != 200 or not case.parity:
            continue
        url = request_url(case)
        res = {}
        for p, c in conns.items():
            status, body, raw = get(c, url, headers_for(case, a.stage, None))
            res[p] = (status, body, HOST.sub("http://HOST", raw))
        (sp, bp, rp), (ss, bs, rs) = res["postgres"], res["sqlserver"]
        if sp != 200 or ss != 200:
            content += 1
            report.append(f"FAILED   {case.name}: HTTP {sp} (postgres) / {ss} (sqlserver), expected 200\n         GET {url}")
            continue
        if rp == rs:
            identical += 1
            continue
        np_, ns = normalize(bp), normalize(bs)
        if np_ == ns:
            fmt += 1
            report.append(f"FORMAT   {case.name}: {first_diff(textual(rp), textual(rs))}\n         GET {url}")
        elif close(np_, ns):
            numeric += 1
            report.append(f"NUMERIC  {case.name}: {first_diff(textual(rp), textual(rs))}\n         GET {url}")
        elif case.collation:
            coll += 1
            report.append(f"COLLATION {case.name}: {first_diff(np_, ns)}\n         GET {url}")
        else:
            content += 1
            report.append(f"CONTENT  {case.name}: {first_diff(np_, ns)}\n         GET {url}")
    print("\n".join(report))
    print(f"\nparity: {identical} identical, {fmt} format-only (same values), {numeric} numeric precision/scale only, "
          f"{coll} collation-dependent (expected), {content} unexpected content differences")
    sys.exit(1 if content else 0)


if __name__ == "__main__":
    main()
