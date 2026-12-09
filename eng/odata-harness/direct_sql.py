"""Compares API results with hand-written SQL run directly in the containers (docker exec psql / sqlcmd), for tenant 1.
The SQL here is written by hand, independently of the composer. Usage: python3 -B eng/odata-harness/direct_sql.py"""
import http.client
import json
import subprocess
import sys
import os
import urllib.parse

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from seed_model import STATUSES  # noqa: E402

PG = ["docker", "exec", "oam-odata-pg", "psql", "-U", "postgres", "-d", "odata_sample", "-tA", "-F", "|", "-c"]
MS = ["docker", "exec", "oam-odata-mssql", "/opt/mssql-tools18/bin/sqlcmd", "-C", "-S", "localhost", "-U", "sa",
      "-P", "OData_Sample_2026!", "-d", "odata_sample", "-h", "-1", "-W", "-s", "|", "-Q"]

BASE_PG = "orders o JOIN customers c ON c.id = o.customer_id"
BASE_MS = "dbo.orders o JOIN dbo.customers c ON c.id = o.customer_id"

# name, OData request, hand-written SQL (pg, ms), how to read the API response into rows of strings
CASES = [
    ("ne includes NULL country", "/odata/Orders", {"$filter": "CustomerCountry ne 'US'", "$select": "Id"},
     f"SELECT o.id FROM {BASE_PG} WHERE o.tenant_id = 1 AND (c.country IS NULL OR c.country <> 'US') ORDER BY o.id",
     f"SELECT o.id FROM {BASE_MS} WHERE o.tenant_id = 1 AND (c.country IS NULL OR c.country <> 'US') ORDER BY o.id",
     lambda b: [[str(r["Id"])] for r in b["value"]]),
    ("not(contains) excludes NULL note", "/odata/Orders", {"$filter": "not(contains(Note,'gift'))", "$select": "Id"},
     f"SELECT o.id FROM {BASE_PG} WHERE o.tenant_id = 1 AND o.note IS NOT NULL AND o.note NOT LIKE '%gift%' ORDER BY o.id",
     f"SELECT o.id FROM {BASE_MS} WHERE o.tenant_id = 1 AND o.note IS NOT NULL AND o.note NOT LIKE '%gift%' ORDER BY o.id",
     lambda b: [[str(r["Id"])] for r in b["value"]]),
    ("eq on collation", "/odata/Orders", {"$filter": "CustomerCountry eq 'DE'", "$select": "Id"},
     f"SELECT o.id FROM {BASE_PG} WHERE o.tenant_id = 1 AND c.country = 'DE' ORDER BY o.id",
     f"SELECT o.id FROM {BASE_MS} WHERE o.tenant_id = 1 AND c.country = 'DE' ORDER BY o.id",
     lambda b: [[str(r["Id"])] for r in b["value"]]),
    ("/$count", "/odata/Orders/$count", {"$filter": "Total gt 500 and Status in ('Paid','Shipped')"},
     f"SELECT COUNT(*) FROM {BASE_PG} WHERE o.tenant_id = 1 AND o.total > 500 AND o.status IN (1,2)",
     f"SELECT COUNT(*) FROM {BASE_MS} WHERE o.tenant_id = 1 AND o.total > 500 AND o.status IN (1,2)",
     lambda b: [[str(b)]]),
    ("groupby sum/count", "/odata/Orders", {"$apply": "groupby((Status),aggregate(Total with sum as S,$count as C))"},
     f"SELECT o.status, SUM(o.total), COUNT(*) FROM {BASE_PG} WHERE o.tenant_id = 1 GROUP BY o.status ORDER BY o.status",
     f"SELECT o.status, SUM(o.total), COUNT(*) FROM {BASE_MS} WHERE o.tenant_id = 1 GROUP BY o.status ORDER BY o.status",
     lambda b: [[str(STATUSES.index(r["Status"])), f"{r['S']:.2f}", str(r["C"])] for r in b["value"]]),
    ("average (decimal) raw", "/odata/Orders", {"$apply": "aggregate(Total with average as A)"},
     f"SELECT AVG(o.total) FROM {BASE_PG} WHERE o.tenant_id = 1",
     f"SELECT AVG(o.total) FROM {BASE_MS} WHERE o.tenant_id = 1",
     None),
    ("all() as NOT EXISTS", "/odata/Orders", {"$filter": "Lines/all(l: l/Quantity gt 2)", "$select": "Id"},
     f"SELECT o.id FROM {BASE_PG} WHERE o.tenant_id = 1 AND NOT EXISTS (SELECT 1 FROM order_lines l WHERE l.tenant_id = 1 AND l.order_id = o.id AND NOT l.quantity > 2) ORDER BY o.id",
     f"SELECT o.id FROM {BASE_MS} WHERE o.tenant_id = 1 AND NOT EXISTS (SELECT 1 FROM dbo.order_lines l WHERE l.tenant_id = 1 AND l.order_id = o.id AND NOT l.quantity > 2) ORDER BY o.id",
     lambda b: [[str(r["Id"])] for r in b["value"]]),
    ("expand nested top/filter", "/odata/Orders", {"$orderby": "Total desc", "$top": "3", "$select": "Id", "$expand": "Lines($filter=Quantity gt 3;$orderby=Quantity desc;$top=2;$select=Id)"},
     "SELECT x.order_id, x.id FROM (SELECT l.order_id, l.id, ROW_NUMBER() OVER (PARTITION BY l.order_id ORDER BY l.quantity DESC, l.id) rn "
     "FROM order_lines l WHERE l.tenant_id = 1 AND l.quantity > 3 AND l.order_id IN (SELECT id FROM orders WHERE tenant_id = 1 ORDER BY total DESC, id LIMIT 3)) x "
     "WHERE rn <= 2 ORDER BY x.order_id, x.rn",
     "SELECT x.order_id, x.id FROM (SELECT l.order_id, l.id, ROW_NUMBER() OVER (PARTITION BY l.order_id ORDER BY l.quantity DESC, l.id) rn "
     "FROM dbo.order_lines l WHERE l.tenant_id = 1 AND l.quantity > 3 AND l.order_id IN (SELECT TOP 3 id FROM dbo.orders WHERE tenant_id = 1 ORDER BY total DESC, id)) x "
     "WHERE rn <= 2 ORDER BY x.order_id, x.rn",
     lambda b: sorted([[str(r["Id"]), str(l["Id"])] for r in b["value"] for l in r["Lines"]], key=lambda t: (int(t[0]), 0))),
    # Beyond the prototype (D6): written by hand, independently of the dialects.
    ("has (flags stored as smallint)", "/odata/Orders", {"$filter": "Tags has 'Gift,Fragile'", "$select": "Id"},
     f"SELECT o.id FROM {BASE_PG} WHERE o.tenant_id = 1 AND (o.tags & 5) = 5 ORDER BY o.id",
     f"SELECT o.id FROM {BASE_MS} WHERE o.tenant_id = 1 AND (o.tags & 5) = 5 ORDER BY o.id",
     lambda b: [[str(r["Id"])] for r in b["value"]]),
    ("string functions", "/odata/Orders", {"$filter": "length(Note) gt 15 and indexof(Number,'0') eq 3", "$select": "Id"},
     f"SELECT o.id FROM {BASE_PG} WHERE o.tenant_id = 1 AND length(o.note) > 15 AND position('0' in o.number) - 1 = 3 ORDER BY o.id",
     f"SELECT o.id FROM {BASE_MS} WHERE o.tenant_id = 1 AND LEN(o.note) > 15 AND CHARINDEX('0', o.number) - 1 = 3 ORDER BY o.id",
     lambda b: [[str(r["Id"])] for r in b["value"]]),
    ("date part in UTC", "/odata/Orders", {"$filter": "hour(CreatedAt) eq 23 or day(CreatedAt) eq 18", "$select": "Id"},
     f"SELECT o.id FROM {BASE_PG} WHERE o.tenant_id = 1 AND (date_part('hour', o.created_at AT TIME ZONE 'UTC') = 23 OR date_part('day', o.created_at AT TIME ZONE 'UTC') = 18) ORDER BY o.id",
     f"SELECT o.id FROM {BASE_MS} WHERE o.tenant_id = 1 AND (DATEPART(hour, SWITCHOFFSET(o.created_at, '+00:00')) = 23 OR DATEPART(day, SWITCHOFFSET(o.created_at, '+00:00')) = 18) ORDER BY o.id",
     lambda b: [[str(r["Id"])] for r in b["value"]]),
    ("arithmetic", "/odata/Orders", {"$filter": "Total div 2 add Id gt 500", "$select": "Id"},
     f"SELECT o.id FROM {BASE_PG} WHERE o.tenant_id = 1 AND o.total / 2 + o.id > 500 ORDER BY o.id",
     f"SELECT o.id FROM {BASE_MS} WHERE o.tenant_id = 1 AND o.total / 2 + o.id > 500 ORDER BY o.id",
     lambda b: [[str(r["Id"])] for r in b["value"]]),
    ("round of a double (ties away from zero)", "/odata/Orders", {"$filter": "round(Weight) eq 3", "$select": "Id"},
     f"SELECT o.id FROM {BASE_PG} WHERE o.tenant_id = 1 AND round(o.weight::numeric) = 3 ORDER BY o.id",
     f"SELECT o.id FROM {BASE_MS} WHERE o.tenant_id = 1 AND ROUND(o.weight, 0) = 3 ORDER BY o.id",
     lambda b: [[str(r["Id"])] for r in b["value"]]),
    ("single-valued expand", "/odata/Orders", {"$top": "5", "$select": "Id", "$expand": "Customer($select=Name)"},
     f"SELECT o.id, c.name FROM {BASE_PG} WHERE o.tenant_id = 1 ORDER BY o.id LIMIT 5",
     f"SELECT TOP 5 o.id, c.name FROM {BASE_MS} WHERE o.tenant_id = 1 ORDER BY o.id",
     lambda b: [[str(r["Id"]), r["Customer"]["Name"]] for r in b["value"]]),
    ("nested expand count", "/odata/Customers", {"$select": "Id", "$expand": "Orders($top=0;$count=true)"},
     "SELECT c.id, COUNT(*) FROM customers c JOIN orders o ON o.customer_id = c.id WHERE o.tenant_id = 1 GROUP BY c.id ORDER BY c.id",
     "SELECT c.id, COUNT(*) FROM dbo.customers c JOIN dbo.orders o ON o.customer_id = c.id WHERE o.tenant_id = 1 GROUP BY c.id ORDER BY c.id",
     lambda b: [[str(r["Id"]), str(r["Orders@odata.count"])] for r in b["value"]]),
    ("base with a CTE", "/odata/Products", {"$filter": "ListPrice gt 5", "$select": "Id"},
     "SELECT id FROM products WHERE list_price > 5 ORDER BY id",
     "SELECT id FROM dbo.products WHERE list_price > 5 ORDER BY id",
     lambda b: [[str(r["Id"])] for r in b["value"]]),
]


def api(port, path, params):
    c = http.client.HTTPConnection("127.0.0.1", port, timeout=30)
    c.request("GET", path + "?" + urllib.parse.urlencode(params, quote_via=urllib.parse.quote, safe=""), headers={"X-Tenant": "1"})
    r = c.getresponse()
    raw = r.read().decode()
    return json.loads(raw, parse_float=lambda s: __import__("decimal").Decimal(s)) if "json" in (r.getheader("Content-Type") or "") else int(raw)


def db(cmd, sql, ms):
    out = subprocess.run(cmd + [("SET NOCOUNT ON; " if ms else "") + sql], capture_output=True, text=True, check=True).stdout
    return [line.strip().split("|") for line in out.strip().splitlines() if line.strip()]


def main():
    bad = 0
    for name, path, params, pg_sql, ms_sql, read in CASES:
        for provider, port, cmd, sql, ms in (("postgres", 5280, PG, pg_sql, False), ("sqlserver", 5281, MS, ms_sql, True)):
            body = api(port, path, params)
            rows = db(cmd, sql, ms)
            if read is None:
                got = str(body["value"][0]["A"])
                print(f"INFO  {provider:9} {name}: API {got}  DB {rows[0][0]}")
                continue
            got = read(body)
            if name == "expand nested top/filter":
                rows = sorted(rows, key=lambda t: (int(t[0]), 0))
            ok = got == rows
            bad += not ok
            print(f"{'MATCH' if ok else 'DIFF '} {provider:9} {name}: {len(rows)} row(s)" + ("" if ok else f"\n   API {got}\n   DB  {rows}"))
    sys.exit(1 if bad else 0)


if __name__ == "__main__":
    main()
