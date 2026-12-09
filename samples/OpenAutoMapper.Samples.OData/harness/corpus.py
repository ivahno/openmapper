"""The test corpus: URLs, expected status codes and expected results.

Expected results come from harness/seed_model.py (the same rows the databases hold) and OData's rules (ADR 0004 D7),
written out per case, never from the app's own output. Where the result depends on collation, the case says so
(`ci`): SQL Server's default collation is case-insensitive, PostgreSQL's (en_US.utf8) is not.

Used by run_corpus.py (assertions) and parity.py (same URLs on both providers, JSON compared).
"""
import json
import os
import sys
from decimal import Decimal

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from seed_model import ORDERS, LINES, STATUSES  # noqa: E402


class Case:
    def __init__(self, name, path, params=None, status=200, check=None, stage=1, headers=None, raw_query=None,
                 collation=False, parity=True):
        self.name, self.path, self.params, self.status, self.check = name, path, params or {}, status, check
        self.stage, self.headers, self.raw_query, self.collation, self.parity = stage, headers or {}, raw_query, collation, parity


class Ctx:
    """What a check needs: the provider's string semantics and the tenant's rows."""

    def __init__(self, provider, tenant):
        self.ci = provider == "sqlserver"
        self.tenant = tenant

    def orders(self):
        return [o for o in ORDERS if self.tenant is None or o["tenant_id"] == self.tenant]

    def lines(self):
        return [l for l in LINES if self.tenant is None or l["tenant_id"] == self.tenant]

    def lines_of(self, oid):
        return [l for l in self.lines() if l["order_id"] == oid]

    def s(self, v):                       # string as the database compares it
        return v.lower() if self.ci else v

    def eq(self, a, b):
        return a is not None and self.s(a) == self.s(b)

    def contains(self, a, b):
        return a is not None and self.s(b) in self.s(a)


class Fail(Exception):
    pass


def expect(cond, msg):
    if not cond:
        raise Fail(msg)


def ids(body):
    return [r["Id"] for r in body["value"]]


def same_ids(expected_rows, key="id"):
    exp = sorted(r[key] for r in expected_rows)

    def check(body, ctx):
        got = ids(body)
        expect(got == exp, f"ids {got} != expected {exp}")
    return check


def ids_where(pred):
    def check(body, ctx):
        exp = sorted(o["id"] for o in ctx.orders() if pred(o, ctx))
        got = ids(body)
        expect(got == exp, f"ids {got} != expected {exp}")
    return check


def count_where(pred):
    def check(body, ctx):
        exp = sum(1 for o in ctx.orders() if pred(o, ctx))
        expect(body["@odata.count"] == exp, f"count {body['@odata.count']} != {exp}")
    return check


def all_of(*checks):
    def check(body, ctx):
        for c in checks:
            c(body, ctx)
    return check


def dec(v):
    return Decimal(str(v))


# ---------------- checks with more logic ----------------

def top_by_total_desc(n):
    def check(body, ctx):
        exp = [o["id"] for o in sorted(ctx.orders(), key=lambda o: (-o["total"], o["id"]))][:n]
        expect(ids(body) == exp, f"{ids(body)} != {exp}")
    return check


def order_status_total(body, ctx):
    exp = [o["id"] for o in sorted(ctx.orders(), key=lambda o: (STATUSES.index(o["status"]), -o["total"], o["id"]))]
    expect(ids(body) == exp, f"{ids(body)} != {exp}")


def country_nulls_first(body, ctx):
    rows = body["value"]
    expect(len(rows) == len(ctx.orders()), "row count")
    seen_non_null = False
    prev = None
    for r in rows:
        c = r["CustomerCountry"]
        if c is None:
            expect(not seen_non_null, "NULL after a non-null country (OData sorts nulls first ascending)")
        else:
            seen_non_null = True
            expect(prev is None or prev.lower() <= c.lower(), f"countries out of order: {prev} > {c}")
            prev = c


def country_desc_nulls_last(body, ctx):
    rows = body["value"]
    seen_null = False
    for r in rows:
        if r["CustomerCountry"] is None:
            seen_null = True
        else:
            expect(not seen_null, "non-null after NULL in descending order (OData sorts nulls last descending)")


def skip_top(skip, top):
    def check(body, ctx):
        exp = sorted(o["id"] for o in ctx.orders())[skip:skip + top]
        expect(ids(body) == exp, f"{ids(body)} != {exp}")
    return check


def select_only(*names):
    def check(body, ctx):
        for r in body["value"]:
            expect(sorted(r.keys()) == sorted(names), f"keys {sorted(r.keys())}")
    return check


def no_lines_key(body, ctx):
    expect(all("Lines" not in r for r in body["value"]), "Lines present without $expand")


def group_by_status_sum(body, ctx):
    exp = {}
    for o in ctx.orders():
        s, c = exp.get(o["status"], (Decimal(0), 0))
        exp[o["status"]] = (s + o["total"], c + 1)
    got = {r["Status"]: (dec(r["Sum"]), r["Count"]) for r in body["value"]}
    expect(got == exp, f"{got} != {exp}")
    expect([r["Status"] for r in body["value"]] == sorted(exp, key=STATUSES.index), "groups not ordered by the grouping key (the enum value)")


def aggregate_all(body, ctx):
    rows = body["value"]
    expect(len(rows) == 1, "aggregate() returns one row")
    r = rows[0]
    os_ = ctx.orders()
    totals = [o["total"] for o in os_]
    expect(dec(r["S"]) == sum(totals), f"sum {r['S']}")
    expect(abs(dec(r["A"]) - sum(totals) / len(totals)) < Decimal("0.000001"), f"avg {r['A']}")
    expect(dec(r["Mn"]) == min(totals) and dec(r["Mx"]) == max(totals), "min/max")
    distinct = {ctx.s(o["customer_name"]) for o in os_}
    expect(r["Cd"] == len(distinct), f"countdistinct {r['Cd']} != {len(distinct)}")
    expect(r["C"] == len(os_), "count")


def country_groups_filtered(body, ctx):
    groups = {}
    for o in ctx.orders():
        k = o["customer_country"]
        k = k if k is None else ctx.s(k)
        groups[k] = groups.get(k, 0) + 1
    exp = sorted((c for c in groups.values() if c > 3), reverse=True)[:2]
    got = [r["C"] for r in body["value"]]
    expect(got == exp, f"{got} != {exp}")


def filtered_group_count(body, ctx):
    exp = {}
    for o in ctx.orders():
        if o["total"] > 100:
            exp[o["status"]] = exp.get(o["status"], 0) + 1
    got = {r["Status"]: r["C"] for r in body["value"]}
    expect(got == exp, f"{got} != {exp}")


def lines_quantity_agg(body, ctx):
    r = body["value"][0]
    qs = [l["quantity"] for l in ctx.lines()]
    expect(r["Q"] == sum(qs), f"sum {r['Q']} != {sum(qs)}")
    expect(isinstance(r["Q"], int), "sum(int) is an integer (Edm.Int64)")
    expect(abs(r["A"] - sum(qs) / len(qs)) < 1e-9, f"average {r['A']} != {sum(qs) / len(qs)} (must not be truncated)")


def status_average(body, ctx):
    for r in body["value"]:
        ts = [o["total"] for o in ctx.orders() if o["status"] == r["Status"]]
        expect(abs(dec(r["Avg"]) - sum(ts) / len(ts)) < Decimal("0.000001"), f"avg {r['Status']}")


def count_text(pred):
    def check(body, ctx):
        exp = sum(1 for o in ctx.orders() if pred(o, ctx))
        expect(body == exp, f"/$count {body} != {exp}")
    return check


def entity(oid, keys=None):
    def check(body, ctx):
        expect(body["Id"] == oid, "Id")
        expect(body["@odata.context"].endswith("/$entity"), "context ends with /$entity")
        if keys:
            expect(sorted(k for k in body if not k.startswith("@")) == sorted(keys), f"keys {list(body)}")
        o = next(o for o in ORDERS if o["id"] == oid)
        if "Total" in body:
            expect(dec(body["Total"]) == o["total"], "Total")
    return check


def metadata_xml(body, ctx):
    for s in ['EntityType Name="OrderDto"', 'NavigationProperty Name="Lines" Type="Collection(OpenAutoMapper.Samples.OData.OrderLineDto)"',
              'EntitySet Name="Orders" EntityType="OpenAutoMapper.Samples.OData.OrderDto"', 'NavigationPropertyBinding Path="Lines" Target="OrderLines"',
              'EnumType Name="OrderStatus"', 'EntitySet Name="OrderLines"']:
        expect(s in body, f"missing {s}")


def service_doc(body, ctx):
    expect(sorted(v["name"] for v in body["value"]) == ["OrderLines", "Orders"], "entity sets")
    expect(body["@odata.context"].endswith("/odata/$metadata"), "context")


# ---------------- $expand ----------------

def expand_all_lines(body, ctx):
    for r in body["value"]:
        exp = sorted(l["id"] for l in ctx.lines_of(r["Id"]))
        got = [l["Id"] for l in r["Lines"]]
        expect(got == exp, f"order {r['Id']}: lines {got} != {exp}")
        for l in r["Lines"]:
            expect(sorted(l) == ["Id", "OrderId", "Product", "Quantity", "UnitPrice"], "line members")


def expand_nested(body, ctx):
    # Lines($filter=Quantity gt 3;$orderby=Quantity desc;$top=2;$skip=1;$select=Product,Quantity;$count=true)
    for r in body["value"]:
        matching = sorted((l for l in ctx.lines_of(r["Id"]) if l["quantity"] > 3), key=lambda l: (-l["quantity"], l["id"]))
        expect(r["Lines@odata.count"] == len(matching), f"order {r['Id']}: count {r['Lines@odata.count']} != {len(matching)}")
        exp = [(l["product"], l["quantity"]) for l in matching[1:3]]
        got = [(l["Product"], l["Quantity"]) for l in r["Lines"]]
        expect(got == exp, f"order {r['Id']}: {got} != {exp}")
        for l in r["Lines"]:
            expect(sorted(l) == ["Product", "Quantity"], "nested $select")


def expand_with_select_id(body, ctx):
    for r in body["value"]:
        expect(sorted(r) == ["Id", "Lines"], f"keys {sorted(r)}")


def any_quantity_gt(n):
    return ids_where(lambda o, c: any(l["quantity"] > n for l in c.lines_of(o["id"])))


def all_quantity_gt(n):
    return ids_where(lambda o, c: all(l["quantity"] > n for l in c.lines_of(o["id"])))


def follow_next_links(page_size, extra):
    """Marker: test.py follows @odata.nextLink and checks the union."""
    return ("paging", page_size, extra)


T1 = {"X-Tenant": "1"}

CASES = [
    # ---------------- stage 1: query language, both providers ----------------
    Case("all", "/odata/Orders", check=all_of(lambda b, c: expect(len(b["value"]) == len(c.orders()), "count"), no_lines_key)),
    Case("select", "/odata/Orders", {"$select": "Id,Total"}, check=select_only("Id", "Total")),
    Case("select-star", "/odata/Orders", {"$select": "*", "$top": "1"}, check=select_only("Id", "Number", "Total", "Status", "CreatedAt", "CustomerName", "CustomerCountry", "Note")),
    Case("eq-int", "/odata/Orders", {"$filter": "Id eq 7"}, check=ids_where(lambda o, c: o["id"] == 7)),
    Case("gt-decimal", "/odata/Orders", {"$filter": "Total gt 500.5"}, check=ids_where(lambda o, c: o["total"] > Decimal("500.5"))),
    Case("ge-le-int-literal-on-decimal", "/odata/Orders", {"$filter": "Total ge 200 and Total le 600"}, check=ids_where(lambda o, c: 200 <= o["total"] <= 600)),
    Case("lt-and-or-parens", "/odata/Orders", {"$filter": "Total lt 300 and (Status eq 'Paid' or Status eq 'Shipped')"},
         check=ids_where(lambda o, c: o["total"] < 300 and o["status"] in ("Paid", "Shipped"))),
    Case("enum-string-literal", "/odata/Orders", {"$filter": "Status eq 'Paid'"}, check=ids_where(lambda o, c: o["status"] == "Paid")),
    Case("enum-qualified-literal", "/odata/Orders", {"$filter": "Status ne OpenAutoMapper.Samples.OData.OrderStatus'Shipped'"}, check=ids_where(lambda o, c: o["status"] != "Shipped")),
    Case("in-enum", "/odata/Orders", {"$filter": "Status in ('New','Cancelled')"}, check=ids_where(lambda o, c: o["status"] in ("New", "Cancelled"))),
    Case("in-int", "/odata/Orders", {"$filter": "Id in (1,2,3,99)"}, check=ids_where(lambda o, c: o["id"] in (1, 2, 3, 99))),
    Case("datetimeoffset-range", "/odata/Orders", {"$filter": "CreatedAt ge 2025-12-01T00:00:00Z and CreatedAt lt 2026-01-01T00:00:00Z"},
         check=ids_where(lambda o, c: "2025-12-01" <= o["created_at"].astimezone(__import__("datetime").timezone.utc).isoformat() < "2026-01-01")),
    Case("datetimeoffset-offset-literal", "/odata/Orders", {"$filter": "CreatedAt gt 2025-12-19T01:17:00+02:00"},
         check=ids_where(lambda o, c: o["created_at"] > __import__("datetime").datetime.fromisoformat("2025-12-19T01:17:00+02:00"))),
    Case("eq-string-collation", "/odata/Orders", {"$filter": "CustomerCountry eq 'DE'"}, collation=True,
         check=ids_where(lambda o, c: c.eq(o["customer_country"], "DE"))),
    # D7: ne treats null as a value -> NULL countries are included.
    Case("null-ne-includes-null", "/odata/Orders", {"$filter": "CustomerCountry ne 'US'"},
         check=ids_where(lambda o, c: not c.eq(o["customer_country"], "US"))),
    Case("null-not-eq-includes-null", "/odata/Orders", {"$filter": "not(CustomerCountry eq 'US')"},
         check=ids_where(lambda o, c: not c.eq(o["customer_country"], "US"))),
    Case("null-eq-null", "/odata/Orders", {"$filter": "CustomerCountry eq null"}, check=ids_where(lambda o, c: o["customer_country"] is None)),
    Case("null-ne-null", "/odata/Orders", {"$filter": "Note ne null"}, check=ids_where(lambda o, c: o["note"] is not None)),
    # D7: gt with a null operand is false; not(gt) is two-valued, so it includes the NULL rows.
    Case("null-gt-excludes-null", "/odata/Orders", {"$filter": "CustomerCountry gt 'G'"},
         check=ids_where(lambda o, c: o["customer_country"] is not None and o["customer_country"].lower() > "g")),
    Case("null-not-gt-includes-null", "/odata/Orders", {"$filter": "not(CustomerCountry gt 'G')"},
         check=ids_where(lambda o, c: not (o["customer_country"] is not None and o["customer_country"].lower() > "g"))),
    Case("null-gt-null-literal-false", "/odata/Orders", {"$filter": "Total gt null"}, check=ids_where(lambda o, c: False)),
    Case("null-not-gt-null-literal-true", "/odata/Orders", {"$filter": "not(Total gt null)"}, check=ids_where(lambda o, c: True)),
    # D7: contains(null) is null and not(null) is null -> NULL notes are excluded both ways.
    Case("contains-collation", "/odata/Orders", {"$filter": "contains(Note,'gift')"}, collation=True,
         check=ids_where(lambda o, c: c.contains(o["note"], "gift"))),
    Case("null-not-contains-excludes-null", "/odata/Orders", {"$filter": "not(contains(Note,'gift'))"}, collation=True,
         check=ids_where(lambda o, c: o["note"] is not None and not c.contains(o["note"], "gift"))),
    Case("tolower-contains", "/odata/Orders", {"$filter": "contains(tolower(Note),'gift')"},
         check=ids_where(lambda o, c: o["note"] is not None and "gift" in o["note"].lower())),
    Case("toupper-eq", "/odata/Orders", {"$filter": "toupper(CustomerName) eq 'ACME CORP'"},
         check=ids_where(lambda o, c: o["customer_name"].upper() == "ACME CORP")),
    Case("tolower-eq-null-row-excluded", "/odata/Orders", {"$filter": "tolower(CustomerCountry) ne 'us'"},
         check=ids_where(lambda o, c: o["customer_country"] is None or o["customer_country"].lower() != "us")),
    Case("startswith-collation", "/odata/Orders", {"$filter": "startswith(CustomerName,'acme')"}, collation=True,
         check=ids_where(lambda o, c: c.s(o["customer_name"]).startswith(c.s("acme")))),
    Case("endswith", "/odata/Orders", {"$filter": "endswith(Number,'5')"}, check=ids_where(lambda o, c: o["number"].endswith("5"))),
    Case("like-escape-underscore", "/odata/Orders", {"$filter": "contains(CustomerName,'_')"}, check=ids_where(lambda o, c: "_" in o["customer_name"])),
    Case("like-escape-percent", "/odata/Orders", {"$filter": "contains(Note,'50%')"}, check=ids_where(lambda o, c: o["note"] is not None and "50%" in o["note"])),
    Case("like-escape-bracket", "/odata/Orders", {"$filter": "contains(CustomerName,'[a')"}, check=ids_where(lambda o, c: False)),
    Case("quote-in-literal", "/odata/Orders", {"$filter": "contains(CustomerName,'''')"}, check=ids_where(lambda o, c: "'" in o["customer_name"])),
    Case("injection-is-a-parameter", "/odata/Orders", {"$filter": "Number eq 'x'' or 1=1 --'"}, check=ids_where(lambda o, c: False)),
    # A literal longer than its column: SqlServerParameters widens the parameter (no silent truncation to 'US').
    Case("literal-longer-than-column", "/odata/Orders", {"$filter": "CustomerCountry eq 'USA'"}, check=ids_where(lambda o, c: False)),
    Case("like-pattern-longer-than-column", "/odata/Orders", {"$filter": "contains(CustomerCountry,'U')"}, collation=True,
         check=ids_where(lambda o, c: c.contains(o["customer_country"], "U"))),
    Case("long-literal-4000", "/odata/Orders", {"$filter": "Note eq '" + "y" * 3000 + "'"}, check=ids_where(lambda o, c: False)),
    Case("decimal-over-scale", "/odata/Orders", {"$filter": "Total gt 1000.001"}, check=ids_where(lambda o, c: o["total"] > Decimal("1000.001"))),
    Case("decimal-20-digits", "/odata/Orders", {"$filter": "Total lt 12345678901234567890.5"}, check=ids_where(lambda o, c: True)),
    Case("int-beyond-int32", "/odata/Orders", {"$filter": "Id eq 99999999999"}, check=ids_where(lambda o, c: False)),
    Case("orderby-desc-top", "/odata/Orders", {"$orderby": "Total desc", "$top": "5"}, check=top_by_total_desc(5)),
    Case("orderby-multi", "/odata/Orders", {"$orderby": "Status,Total desc"}, check=order_status_total),
    Case("orderby-nulls-first", "/odata/Orders", {"$orderby": "CustomerCountry", "$select": "Id,CustomerCountry"}, collation=True, check=country_nulls_first),
    Case("orderby-nulls-last-desc", "/odata/Orders", {"$orderby": "CustomerCountry desc", "$select": "Id,CustomerCountry"}, collation=True, check=country_desc_nulls_last),
    Case("orderby-string-collation", "/odata/Orders", {"$orderby": "CustomerName", "$select": "Id,CustomerName"}, collation=True,
         check=lambda b, c: expect(len(b["value"]) == len(c.orders()), "count")),
    Case("skip-top", "/odata/Orders", {"$skip": "5", "$top": "10"}, check=skip_top(5, 10)),
    Case("top-0", "/odata/Orders", {"$top": "0", "$count": "true"}, check=all_of(lambda b, c: expect(b["value"] == [], "empty"), count_where(lambda o, c: True))),
    Case("count-inline", "/odata/Orders", {"$filter": "Total gt 500", "$count": "true", "$top": "3"},
         check=all_of(count_where(lambda o, c: o["total"] > 500), lambda b, c: expect(len(b["value"]) == 3, "3 rows"))),
    Case("count-segment", "/odata/Orders/$count", {"$filter": "Total gt 500"}, check=count_text(lambda o, c: o["total"] > 500)),
    Case("option-case-insensitive", "/odata/Orders", {"$FILTER": "Id eq 1"}, check=ids_where(lambda o, c: o["id"] == 1)),
    Case("option-dollar-optional", "/odata/Orders", {"filter": "Id eq 2", "select": "Id"}, check=ids_where(lambda o, c: o["id"] == 2)),
    Case("custom-option-ignored", "/odata/Orders", {"foo": "bar", "$filter": "Id eq 3"}, check=ids_where(lambda o, c: o["id"] == 3)),
    Case("typical", "/odata/Orders", {"$filter": "Total gt 100 and contains(CustomerName,'a')", "$orderby": "Total desc", "$top": "10", "$count": "true",
                                      "$select": "Id,Number,Total,CustomerName"}, collation=True,
         check=count_where(lambda o, c: o["total"] > 100 and c.contains(o["customer_name"], "a"))),
    # $apply
    Case("apply-groupby", "/odata/Orders", {"$apply": "groupby((Status),aggregate(Total with sum as Sum,$count as Count))"}, check=group_by_status_sum),
    Case("apply-aggregate", "/odata/Orders", {"$apply": "aggregate(Total with sum as S,Total with average as A,Total with min as Mn,Total with max as Mx,CustomerName with countdistinct as Cd,$count as C)"},
         collation=True, check=aggregate_all),
    Case("apply-then-filter-orderby-top", "/odata/Orders", {"$apply": "groupby((CustomerCountry),aggregate($count as C))", "$filter": "C gt 3", "$orderby": "C desc", "$top": "2"},
         collation=True, check=country_groups_filtered),
    Case("apply-filter-transformation", "/odata/Orders", {"$apply": "filter(Total gt 100)/groupby((Status),aggregate($count as C))"}, check=filtered_group_count),
    Case("apply-average-decimal", "/odata/Orders", {"$apply": "groupby((Status),aggregate(Total with average as Avg))"}, check=status_average),
    Case("apply-int-sum-average", "/odata/OrderLines", {"$apply": "aggregate(Quantity with sum as Q,Quantity with average as A)"}, check=lines_quantity_agg),
    Case("apply-count", "/odata/Orders", {"$apply": "groupby((Status))", "$count": "true"}, check=lambda b, c: expect(b["@odata.count"] == len({o["status"] for o in c.orders()}), "group count")),
    # Client mistakes: always a 400 with an OData error, never a 500.
    Case("err-unknown-member", "/odata/Orders", {"$filter": "Foo eq 1"}, status=400),
    Case("err-unknown-function", "/odata/Orders", {"$filter": "foo(Number) eq 1"}, status=400),
    Case("err-unsupported-function", "/odata/Orders", {"$filter": "fractionalseconds(CreatedAt) eq 0"}, status=400),
    Case("err-nul-in-literal", "/odata/Orders", raw_query="$filter=Number%20eq%20'a%00b'", status=400),
    Case("err-nul-in-name", "/odata/Orders", raw_query="$fil%00ter=Id%20eq%201", status=400),
    Case("err-top-over-limit", "/odata/Orders", {"$top": "101"}, status=400),
    Case("err-top-negative", "/odata/Orders", {"$top": "-1"}, status=400),
    Case("err-skip-not-int", "/odata/Orders", {"$skip": "abc"}, status=400),
    Case("err-orderby-too-many", "/odata/Orders", {"$orderby": "Id,Total,Number,Status,CreatedAt,Note"}, status=400),
    Case("err-type", "/odata/Orders", {"$filter": "Total gt 'abc'"}, status=400),
    Case("enum-ordering-by-value", "/odata/Orders", {"$filter": "Status gt 'Paid'"}, check=ids_where(lambda o, c: STATUSES.index(o["status"]) > 1)),
    Case("err-enum-member", "/odata/Orders", {"$filter": "Status eq 'Bogus'"}, status=400),
    Case("err-unterminated", "/odata/Orders", {"$filter": "Number eq 'abc"}, status=400),
    Case("err-date-only", "/odata/Orders", {"$filter": "CreatedAt gt 2025-12-01"}, status=400),
    Case("err-unencoded-plus", "/odata/Orders", raw_query="$filter=CreatedAt%20gt%202025-12-01T00:00:00+02:00", status=400),
    Case("double-exponent-literal", "/odata/Orders", {"$filter": "Total gt 1e3"}, check=ids_where(lambda o, c: o["total"] > 1000)),
    Case("err-exponent-suffix", "/odata/Orders", {"$filter": "Total gt 1e5m"}, status=400),
    Case("err-divby", "/odata/Orders", {"$filter": "Total divby 2 gt 1"}, status=400),
    Case("err-search", "/odata/Orders", {"$search": "x"}, status=400),
    Case("err-unknown-option", "/odata/Orders", {"$foo": "1"}, status=400),
    Case("err-duplicate-option", "/odata/Orders", raw_query="$top=1&top=2", status=400),
    Case("err-count-value", "/odata/Orders", {"$count": "maybe"}, status=400),
    Case("err-apply-sum-string", "/odata/Orders", {"$apply": "aggregate(Number with sum as S)"}, status=400),
    Case("err-apply-compute", "/odata/Orders", {"$apply": "compute(Total as T)"}, status=400),
    Case("err-node-limit", "/odata/Orders", {"$filter": " or ".join(["Id eq %d" % i for i in range(60)])}, status=400),
    Case("err-query-length", "/odata/Orders", {"$filter": "Number eq '" + "x" * 5000 + "'"}, status=400),
    Case("err-deep-parens", "/odata/Orders", {"$filter": "(" * 120 + "Id eq 1" + ")" * 120}, status=400),
    Case("err-expand-unknown", "/odata/Orders", {"$expand": "Foo"}, status=400),
    Case("err-in-too-many", "/odata/Orders", {"$filter": "Id in (" + ",".join(str(i) for i in range(101)) + ")"}, status=400),

    # ---------------- stage 2: base query with a tenant parameter ----------------
    Case("tenant-2", "/odata/Orders", {"$count": "true", "$top": "0"}, headers={"X-Tenant": "2"}, stage=2,
         check=lambda b, c: expect(b["@odata.count"] == sum(o["tenant_id"] == 2 for o in ORDERS), "tenant 2 count")),
    Case("tenant-3-empty", "/odata/Orders", headers={"X-Tenant": "3"}, stage=2, check=lambda b, c: expect(b["value"] == [], "empty")),
    Case("tenant-missing", "/odata/Orders", headers={"X-Tenant": None}, status=400, stage=2),
    Case("tenant-with-filter-params", "/odata/Orders", {"$filter": "Total gt 100 and Status in ('Paid','New')", "$orderby": "Total desc", "$top": "3", "$skip": "1"}, stage=2,
         check=lambda b, c: expect(ids(b) == [o["id"] for o in sorted((o for o in c.orders() if o["total"] > 100 and o["status"] in ("Paid", "New")), key=lambda o: (-o["total"], o["id"]))][1:4], "ids")),

    # ---------------- stage 3: $expand and any/all ----------------
    Case("expand-lines", "/odata/Orders", {"$expand": "Lines", "$top": "15"}, stage=3, check=expand_all_lines),
    Case("expand-nested", "/odata/Orders", {"$expand": "Lines($filter=Quantity gt 3;$orderby=Quantity desc;$top=2;$skip=1;$select=Product,Quantity;$count=true)", "$orderby": "Total desc", "$top": "10", "$skip": "2"},
         stage=3, check=expand_nested),
    Case("expand-select-id", "/odata/Orders", {"$expand": "Lines", "$select": "Id", "$top": "5"}, stage=3, check=expand_with_select_id),
    Case("expand-with-filter-count", "/odata/Orders", {"$expand": "Lines($select=Id)", "$filter": "Total gt 1000", "$count": "true"}, stage=3,
         check=all_of(count_where(lambda o, c: o["total"] > 1000), lambda b, c: [expect([l["Id"] for l in r["Lines"]] == sorted(l["id"] for l in c.lines_of(r["Id"])), "lines") for r in b["value"]])),
    Case("any", "/odata/Orders", {"$filter": "Lines/any(l: l/Quantity gt 7)"}, stage=3, check=any_quantity_gt(7)),
    Case("any-empty", "/odata/Orders", {"$filter": "Lines/any()", "$count": "true", "$top": "0"}, stage=3,
         check=lambda b, c: expect(b["@odata.count"] == sum(1 for o in c.orders() if c.lines_of(o["id"])), "any()")),
    Case("all", "/odata/Orders", {"$filter": "Lines/all(l: l/Quantity gt 2)"}, stage=3, check=all_quantity_gt(2)),
    Case("not-any", "/odata/Orders", {"$filter": "not Lines/any(l: l/Product eq 'Widget')"}, stage=3, collation=True,
         check=ids_where(lambda o, c: not any(c.eq(l["product"], "Widget") for l in c.lines_of(o["id"])))),
    Case("any-correlated-outer-member", "/odata/Orders", {"$filter": "Lines/any(l: l/UnitPrice gt 50 and Total lt 500)"}, stage=3,
         check=ids_where(lambda o, c: o["total"] < 500 and any(l["unit_price"] > 50 for l in c.lines_of(o["id"])))),
    Case("expand-and-any", "/odata/Orders", {"$filter": "Lines/any(l: l/Quantity ge 9)", "$expand": "Lines($filter=Quantity ge 9;$select=Quantity)"}, stage=3,
         check=all_of(any_quantity_gt(8), lambda b, c: [expect(all(l["Quantity"] >= 9 for l in r["Lines"]) and r["Lines"], "nested filter") for r in b["value"]])),
    Case("err-expand-nested-depth", "/odata/Orders", {"$expand": "Lines($expand=Foo)"}, status=400, stage=3),

    # ---------------- stage 4: service document, $metadata, key lookup, nextLink, errors ----------------
    Case("service-document", "/odata", stage=4, check=service_doc),
    Case("metadata", "/odata/$metadata", stage=4, check=metadata_xml),
    Case("key-lookup", "/odata/Orders(5)", stage=4, check=entity(5)),
    Case("key-lookup-select-expand", "/odata/Orders(5)", {"$select": "Id,Total", "$expand": "Lines($select=Id)"}, stage=4,
         check=lambda b, c: (entity(5, ["Id", "Total", "Lines"])(b, c), expect([l["Id"] for l in b["Lines"]] == sorted(l["id"] for l in c.lines_of(5)), "lines"))),
    Case("key-lookup-not-found", "/odata/Orders(999)", status=404, stage=4),
    Case("key-lookup-other-tenant", "/odata/Orders(3)", status=404, stage=4),   # order 3 belongs to tenant 2
    Case("key-lookup-bad-key", "/odata/Orders(abc)", status=400, stage=4),
    Case("key-lookup-filter-not-allowed", "/odata/Orders(5)", {"$filter": "Id eq 5"}, status=400, stage=4),
    Case("next-link", "/odata/Orders", {"$filter": "Total gt 100", "$orderby": "Total desc"}, headers={"Prefer": "odata.maxpagesize=7"}, stage=4,
         check=follow_next_links(7, lambda o, c: o["total"] > 100), parity=False),
    Case("next-link-with-top", "/odata/Orders", {"$top": "17", "$select": "Id"}, headers={"Prefer": "odata.maxpagesize=5"}, stage=4,
         check=follow_next_links(5, None), parity=False),
]
