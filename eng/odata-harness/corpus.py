"""The test corpus: URLs, expected status codes and expected results.

Expected results come from eng/odata-harness/seed_model.py (the same rows the databases hold) and OData's rules (ADR 0004 D7),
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


ORDER_MEMBERS = ["Id", "Number", "Total", "Status", "Tags", "CreatedAt", "DueDate", "DeliveryTime", "ShippedAt", "IsGift", "Weight",
                 "Rating", "ExternalId", "Channel", "Priority", "CustomerId", "CustomerName", "CustomerCountry", "Note"]
LINE_MEMBERS = ["Id", "OrderId", "Product", "Quantity", "UnitPrice", "ProductId", "Discount", "LineTotal"]


class Case:
    def __init__(self, name, path, params=None, status=200, check=None, stage=1, headers=None, raw_query=None,
                 collation=False, parity=True, odata_error=True):
        self.name, self.path, self.params, self.status, self.check = name, path, params or {}, status, check
        self.stage, self.headers, self.raw_query, self.collation, self.parity = stage, headers or {}, raw_query, collation, parity
        self.odata_error = odata_error   # False: a 4xx from ASP.NET Core itself (host filtering), not an OData error body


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
              'EnumType Name="OrderStatus"', 'EntitySet Name="OrderLines"', 'EntitySet Name="Customers"', 'EntitySet Name="Products"',
              'NavigationProperty Name="Customer" Type="OpenAutoMapper.Samples.OData.CustomerDto"', 'NavigationPropertyBinding Path="Customer" Target="Customers"',
              'EnumType Name="OrderTags" UnderlyingType="Edm.Int16" IsFlags="true"', 'NavigationPropertyBinding Path="ProductDetails" Target="Products"']:
        expect(s in body, f"missing {s}")


def service_doc(body, ctx):
    expect(sorted(v["name"] for v in body["value"]) == ["Customers", "OrderLines", "Orders", "Products"], "entity sets")
    expect(body["@odata.context"].endswith("/odata/$metadata"), "context")


# ---------------- $expand ----------------

def expand_all_lines(body, ctx):
    for r in body["value"]:
        exp = sorted(l["id"] for l in ctx.lines_of(r["Id"]))
        got = [l["Id"] for l in r["Lines"]]
        expect(got == exp, f"order {r['Id']}: lines {got} != {exp}")
        for l in r["Lines"]:
            expect(sorted(l) == sorted(LINE_MEMBERS), "line members")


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
    Case("select-star", "/odata/Orders", {"$select": "*", "$top": "1"}, check=select_only(*ORDER_MEMBERS)),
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
    Case("tolower-ne-null-row-included", "/odata/Orders", {"$filter": "tolower(CustomerCountry) ne 'us'"},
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
    Case("orderby-repeated-keys", "/odata/Orders", {"$orderby": "Status,Total desc,status desc,Total,STATUS"}, check=order_status_total),
    Case("err-orderby-unknown", "/odata/Orders", {"$orderby": "Id,Foo"}, status=400),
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


# =====================================================================================================================
# Beyond the prototype (ADR 0004 D6): every value kind, enums stored as numbers (flags with `has`), arithmetic, string,
# date and math functions, parameter aliases, single-valued and nested navigations, and a base read through a CTE
# (Products on PostgreSQL; a derived table on SQL Server). Expected results come from the seed model.
# =====================================================================================================================

import datetime as _dt  # noqa: E402
from decimal import ROUND_CEILING, ROUND_FLOOR, ROUND_HALF_UP  # noqa: E402

from seed_model import CUSTOMERS_ROWS, PRODUCT_ROWS, TAGS  # noqa: E402

NS = "OpenAutoMapper.Samples.OData"
UTC = _dt.timezone.utc


def utc(o):
    return o["created_at"].astimezone(UTC)


def tag_names(v):
    if v == 0:
        return "None"
    return ",".join(n for n, b in TAGS.items() if v & b)


def time_json(t):
    s = t.strftime("%H:%M:%S")
    return s + ("." + f"{t.microsecond:06d}".rstrip("0") if t.microsecond else "")


def parse_dt(s):
    return _dt.datetime.fromisoformat(s.replace("Z", "+00:00"))


def order_of(oid):
    return next(o for o in ORDERS if o["id"] == oid)


def every_kind(body, ctx):
    rows = body["value"]
    expect([r["Id"] for r in rows] == [7, 11, 20, 25], f"ids {[r['Id'] for r in rows]}")
    for r in rows:
        o = order_of(r["Id"])
        expect(r["Tags"] == tag_names(o["tags"]), f"{r['Id']} Tags {r['Tags']} != {tag_names(o['tags'])}")
        expect(r["DueDate"] == o["due_date"].isoformat(), f"{r['Id']} DueDate {r['DueDate']}")
        expect(r["DeliveryTime"] == (None if o["delivery_time"] is None else time_json(o["delivery_time"])), f"{r['Id']} DeliveryTime {r['DeliveryTime']}")
        exp_shipped = None if o["shipped_at"] is None else o["shipped_at"].replace(tzinfo=UTC)
        expect((None if r["ShippedAt"] is None else parse_dt(r["ShippedAt"])) == exp_shipped, f"{r['Id']} ShippedAt {r['ShippedAt']} != {exp_shipped}")
        expect(r["IsGift"] == o["is_gift"], f"{r['Id']} IsGift {r['IsGift']}")
        expect(r["Weight"] == o["weight"], f"{r['Id']} Weight {r['Weight']}")
        expect(r["Rating"] == o["rating"], f"{r['Id']} Rating {r['Rating']}")
        expect(r["ExternalId"] == str(o["external_id"]), f"{r['Id']} ExternalId")
        expect(r["Channel"] == o["channel"] and r["CustomerId"] == o["customer_id"], f"{r['Id']} Channel/CustomerId")
        expect(r["Priority"] == o["priority"], f"{r['Id']} Priority {r['Priority']} != {o['priority']}")


def ordered_by(member, key, select="Id"):
    """$orderby=member,Id: values follow the key (None first, as OData sorts nulls first ascending)."""
    def check(body, ctx):
        exp = [o["id"] for o in sorted(ctx.orders(), key=lambda o: ((key(o) is not None), key(o) if key(o) is not None else 0, o["id"]))]
        expect(ids(body) == exp, f"{ids(body)} != {exp}")
    return check


def kinds_aggregate(body, ctx):
    r = body["value"][0]
    os_ = ctx.orders()
    expect(r["A"] == min(o["due_date"] for o in os_).isoformat(), f"min DueDate {r['A']}")
    expect(r["B"] == time_json(max(o["delivery_time"] for o in os_ if o["delivery_time"])), f"max DeliveryTime {r['B']}")
    expect(abs(r["S"] - sum(o["weight"] for o in os_ if o["weight"] is not None)) < 1e-9, f"sum Weight {r['S']}")
    ratings = [o["rating"] for o in os_ if o["rating"] is not None]
    expect(abs(r["R"] - sum(ratings) / len(ratings)) < 1e-4, f"average Rating {r['R']}")
    expect(r["C"] == sum(o["channel"] for o in os_) and isinstance(r["C"], int), f"sum Channel {r['C']}")
    expect(r["T"] == len({o["tags"] for o in os_}), f"countdistinct Tags {r['T']}")


def tags_groups(body, ctx):
    exp = {}
    for o in ctx.orders():
        exp[o["tags"]] = exp.get(o["tags"], 0) + 1
    got = [(r["Tags"], r["C"]) for r in body["value"]]
    expect(got == [(tag_names(k), exp[k]) for k in sorted(exp)], f"{got}")


def round_half_up(x):
    return Decimal(str(x)).quantize(Decimal(1), rounding=ROUND_HALF_UP)


def line_totals(body, ctx):
    exp = sorted(((l["quantity"] * l["unit_price"], l["id"]) for l in ctx.lines() if l["quantity"] * l["unit_price"] > 300), key=lambda t: (-t[0], t[1]))
    got = [(dec(r["LineTotal"]), r["Id"]) for r in body["value"]]
    expect(exp and got == exp, f"{got} != {exp}")
    expect(all(sorted(r) == ["Id", "LineTotal"] for r in body["value"]), "selected members only")


def lines_where(pred):
    def check(body, ctx):
        exp = sorted(l["id"] for l in ctx.lines() if pred(l))
        expect(ids(body) == exp, f"ids {ids(body)} != expected {exp}")
    return check


def customers_of(ctx):
    cids = {o["customer_id"] for o in ctx.orders()}
    return [c for c in CUSTOMERS_ROWS if c["id"] in cids]


def single_customer(body, ctx):
    for r in body["value"]:
        o = order_of(r["Id"])
        c = next(c for c in CUSTOMERS_ROWS if c["id"] == o["customer_id"])
        expect(r["Customer"] == {"Id": c["id"], "Name": c["name"], "Country": c["country"]}, f"order {r['Id']}: {r['Customer']}")


def customer_name_only(body, ctx):
    for r in body["value"]:
        o = order_of(r["Id"])
        expect(sorted(r) == ["Customer", "Id"] and r["Customer"] == {"Name": o["customer_name"]}, f"{r}")


def customers_with_orders(body, ctx):
    exp = [c["id"] for c in customers_of(ctx)]
    expect([r["Id"] for r in body["value"]] == exp, f"{[r['Id'] for r in body['value']]} != {exp}")
    for r in body["value"]:
        mine = sorted((o["id"] for o in ctx.orders() if o["customer_id"] == r["Id"]), reverse=True)
        expect(r["Orders@odata.count"] == len(mine), f"customer {r['Id']}: count {r['Orders@odata.count']} != {len(mine)}")
        expect([x["Id"] for x in r["Orders"]] == mine[:2], f"customer {r['Id']}: {r['Orders']} != {mine[:2]}")


def customers_orders_lines(body, ctx):
    for r in body["value"]:
        mine = sorted(o["id"] for o in ctx.orders() if o["customer_id"] == r["Id"])[:2]
        expect([x["Id"] for x in r["Orders"]] == mine, f"customer {r['Id']}: orders {[x['Id'] for x in r['Orders']]} != {mine}")
        for x in r["Orders"]:
            lines = sorted(l["id"] for l in ctx.lines_of(x["Id"]))[1:2]
            expect([l["Id"] for l in x["Lines"]] == lines, f"order {x['Id']}: lines {x['Lines']} != {lines}")


def lines_with_products(body, ctx):
    names = {p["id"]: p["name"] for p in PRODUCT_ROWS}
    for r in body["value"]:
        exp = [{"Id": l["id"], "ProductDetails": {"Name": names[l["product_id"]]}} for l in sorted(ctx.lines_of(r["Id"]), key=lambda l: l["id"])]
        expect(r["Lines"] == exp, f"order {r['Id']}: {r['Lines']} != {exp}")


def customer_then_orders(body, ctx):
    for r in body["value"]:
        cid = order_of(r["Id"])["customer_id"]
        mine = sorted(o["id"] for o in ctx.orders() if o["customer_id"] == cid)[:2]
        expect(r["Customer"]["Id"] == cid and [x["Id"] for x in r["Customer"]["Orders"]] == mine, f"order {r['Id']}: {r['Customer']}")


def lines_skipped(body, ctx):
    for r in body["value"]:
        exp = sorted(l["id"] for l in ctx.lines_of(r["Id"]))[2:]
        expect([l["Id"] for l in r["Lines"]] == exp, f"order {r['Id']}: {r['Lines']} != {exp}")


def line_products(body, ctx):
    names = {p["id"]: p["name"] for p in PRODUCT_ROWS}
    exp = sorted(ctx.lines(), key=lambda l: l["id"])[:10]
    got = [(r["Id"], r["ProductId"], r["ProductDetails"]["Id"], r["ProductDetails"]["Name"]) for r in body["value"]]
    expect(got == [(l["id"], l["product_id"], l["product_id"], names[l["product_id"]]) for l in exp], f"{got}")


def products_where(pred, key=lambda p: p["id"], reverse=False):
    def check(body, ctx):
        exp = [p["id"] for p in sorted((p for p in PRODUCT_ROWS if pred(p)), key=key, reverse=reverse)]
        expect(ids(body) == exp, f"{ids(body)} != {exp}")
    return check


def product_groups(body, ctx):
    exp = {}
    for p in PRODUCT_ROWS:
        exp[p["category"]] = exp.get(p["category"], 0) + 1
    got = {r["Category"]: r["C"] for r in body["value"]}
    expect(got == exp, f"{got} != {exp}")
    expect(body["value"][0]["Category"] is None, "null group first")


def customers_any(body, ctx):
    exp = [c["id"] for c in customers_of(ctx) if any(o["total"] > 1500 for o in ctx.orders() if o["customer_id"] == c["id"])]
    expect(ids(body) == exp, f"{ids(body)} != {exp}")


S6, S7, S8 = 6, 7, 8
CASES += [
    # ---------------- stage 6: every value kind, enums stored as numbers ----------------
    Case("select-every-kind", "/odata/Orders", {"$filter": "Id in (7,11,20,25)", "$select": ",".join(ORDER_MEMBERS)}, stage=S6, check=every_kind),
    Case("guid-eq", "/odata/Orders", {"$filter": f"ExternalId eq {order_of(7)['external_id']}"}, stage=S6, check=ids_where(lambda o, c: o["id"] == 7)),
    Case("guid-quoted-is-a-type-error", "/odata/Orders", {"$filter": f"ExternalId eq '{order_of(7)['external_id']}'"}, status=400, stage=S6),
    Case("date-ge", "/odata/Orders", {"$filter": "DueDate ge 2025-12-15"}, stage=S6, check=ids_where(lambda o, c: o["due_date"] >= _dt.date(2025, 12, 15))),
    Case("date-invalid", "/odata/Orders", {"$filter": "DueDate eq 2025-02-30"}, status=400, stage=S6),
    Case("timeofday-lt", "/odata/Orders", {"$filter": "DeliveryTime lt 12:00:00"}, stage=S6,
         check=ids_where(lambda o, c: o["delivery_time"] is not None and o["delivery_time"] < _dt.time(12))),
    Case("timeofday-fraction", "/odata/Orders", {"$filter": "DeliveryTime gt 09:07:13 and DeliveryTime lt 09:07:14"}, stage=S6,
         check=ids_where(lambda o, c: o["delivery_time"] is not None and _dt.time(9, 7, 13) < o["delivery_time"] < _dt.time(9, 7, 14))),
    Case("timeofday-null", "/odata/Orders", {"$filter": "DeliveryTime eq null"}, stage=S6, check=ids_where(lambda o, c: o["delivery_time"] is None)),
    Case("datetime-gt", "/odata/Orders", {"$filter": "ShippedAt gt 2026-01-01T00:00:00Z"}, stage=S6,
         check=ids_where(lambda o, c: o["shipped_at"] is not None and o["shipped_at"] > _dt.datetime(2026, 1, 1))),
    Case("datetime-offset-literal-as-utc", "/odata/Orders", {"$filter": "ShippedAt lt 2025-12-10T02:00:00+02:00"}, stage=S6,
         check=ids_where(lambda o, c: o["shipped_at"] is not None and o["shipped_at"] < _dt.datetime(2025, 12, 10))),
    Case("bool-eq-true", "/odata/Orders", {"$filter": "IsGift eq true"}, stage=S6, check=ids_where(lambda o, c: o["is_gift"] is True)),
    Case("bool-bare", "/odata/Orders", {"$filter": "IsGift"}, stage=S6, check=ids_where(lambda o, c: o["is_gift"] is True)),
    Case("bool-not-excludes-null", "/odata/Orders", {"$filter": "not IsGift"}, stage=S6, check=ids_where(lambda o, c: o["is_gift"] is False)),
    Case("bool-ne-includes-null", "/odata/Orders", {"$filter": "IsGift ne true"}, stage=S6, check=ids_where(lambda o, c: o["is_gift"] is not True)),
    Case("double-gt", "/odata/Orders", {"$filter": "Weight gt 5.5"}, stage=S6, check=ids_where(lambda o, c: o["weight"] is not None and o["weight"] > 5.5)),
    Case("double-ne-includes-null", "/odata/Orders", {"$filter": "Weight ne 1.5"}, stage=S6, check=ids_where(lambda o, c: o["weight"] != 1.5)),
    Case("double-exponent", "/odata/Orders", {"$filter": "Weight ge 1.05e1"}, stage=S6, check=ids_where(lambda o, c: o["weight"] is not None and o["weight"] >= 10.5)),
    Case("single-ge", "/odata/Orders", {"$filter": "Rating ge 2.25"}, stage=S6, check=ids_where(lambda o, c: o["rating"] is not None and o["rating"] >= 2.25)),
    Case("byte-eq", "/odata/Orders", {"$filter": "Channel eq 2"}, stage=S6, check=ids_where(lambda o, c: o["channel"] == 2)),
    Case("byte-wide-literal", "/odata/Orders", {"$filter": "Channel lt 300"}, stage=S6, check=ids_where(lambda o, c: True)),
    Case("int64-eq", "/odata/OrderLines", {"$filter": "ProductId eq 9000000003"}, stage=S6, check=lines_where(lambda l: l["product_id"] == 9000000003)),
    Case("int64-key", "/odata/Products(9000000002)", stage=S6, check=lambda b, c: expect(b["Name"] == "gadget" and b["Id"] == 9000000002, f"{b}")),
    Case("flags-has", "/odata/Orders", {"$filter": f"Tags has {NS}.OrderTags'Gift'"}, stage=S6, check=ids_where(lambda o, c: o["tags"] & 1)),
    Case("flags-has-two", "/odata/Orders", {"$filter": "Tags has 'Gift,Fragile'"}, stage=S6, check=ids_where(lambda o, c: o["tags"] & 5 == 5)),
    Case("flags-not-has", "/odata/Orders", {"$filter": "not (Tags has 'Express')"}, stage=S6, check=ids_where(lambda o, c: not o["tags"] & 2)),
    Case("flags-eq-combination", "/odata/Orders", {"$filter": "Tags eq 'Gift,Fragile'"}, stage=S6, check=ids_where(lambda o, c: o["tags"] == 5)),
    Case("flags-has-unknown-member", "/odata/Orders", {"$filter": "Tags has 'Bogus'"}, status=400, stage=S6),
    Case("has-on-non-enum", "/odata/Orders", {"$filter": "Id has 'Gift'"}, status=400, stage=S6),
    Case("enum-numeric-string", "/odata/Orders", {"$filter": "Status eq '2'"}, stage=S6, check=ids_where(lambda o, c: o["status"] == "Shipped")),
    Case("enum-orderby-value", "/odata/Orders", {"$orderby": "Status desc,Id", "$select": "Id"}, stage=S6,
         check=lambda b, c: expect(ids(b) == [o["id"] for o in sorted(c.orders(), key=lambda o: (-STATUSES.index(o["status"]), o["id"]))], "order")),
    Case("enum-groupby-flags", "/odata/Orders", {"$apply": "groupby((Tags),aggregate($count as C))"}, stage=S6, check=tags_groups),
    Case("orderby-double-nulls-first", "/odata/Orders", {"$orderby": "Weight,Id", "$select": "Id,Weight"}, stage=S6, check=ordered_by("Weight", lambda o: o["weight"])),
    Case("orderby-time-nulls-first", "/odata/Orders", {"$orderby": "DeliveryTime,Id", "$select": "Id"}, stage=S6, check=ordered_by("DeliveryTime", lambda o: o["delivery_time"])),
    Case("orderby-bool", "/odata/Orders", {"$orderby": "IsGift,Id", "$select": "Id"}, stage=S6, check=ordered_by("IsGift", lambda o: o["is_gift"])),
    Case("aggregate-kinds", "/odata/Orders", {"$apply": "aggregate(DueDate with min as A,DeliveryTime with max as B,Weight with sum as S,Rating with average as R,Channel with sum as C,Tags with countdistinct as T)"},
         stage=S6, check=kinds_aggregate),
    Case("aggregate-min-guid-not-supported", "/odata/Orders", {"$apply": "aggregate(ExternalId with min as G)"}, status=400, stage=S6),

    # ---------------- stage 7: arithmetic, functions, parameter aliases ----------------
    Case("add", "/odata/Orders", {"$filter": "Total add 10 gt 1000"}, stage=S7, check=ids_where(lambda o, c: o["total"] + 10 > 1000)),
    Case("sub-columns", "/odata/Orders", {"$filter": "Total sub Total eq 0"}, stage=S7, check=ids_where(lambda o, c: True)),
    Case("mul-int", "/odata/OrderLines", {"$filter": "Quantity mul 2 gt 10"}, stage=S7, check=lines_where(lambda l: l["quantity"] * 2 > 10)),
    Case("div-decimal", "/odata/Orders", {"$filter": "Total div 2 gt 400"}, stage=S7, check=ids_where(lambda o, c: o["total"] / 2 > 400)),
    Case("div-integer-truncates", "/odata/OrderLines", {"$filter": "Quantity div 2 eq 2"}, stage=S7, check=lines_where(lambda l: l["quantity"] // 2 == 2)),
    Case("mod-int", "/odata/Orders", {"$filter": "Id mod 4 eq 1"}, stage=S7, check=ids_where(lambda o, c: o["id"] % 4 == 1)),
    Case("mod-decimal", "/odata/Orders", {"$filter": "Total mod 100 lt 10"}, stage=S7, check=ids_where(lambda o, c: o["total"] % 100 < 10)),
    Case("negate", "/odata/Orders", {"$filter": "-Total lt -1000"}, stage=S7, check=ids_where(lambda o, c: -o["total"] < -1000)),
    Case("precedence", "/odata/Orders", {"$filter": "Id add 2 mul 3 eq 11"}, stage=S7, check=ids_where(lambda o, c: o["id"] + 6 == 11)),
    Case("parentheses", "/odata/Orders", {"$filter": "(Id add 2) mul 3 eq 21"}, stage=S7, check=ids_where(lambda o, c: (o["id"] + 2) * 3 == 21)),
    Case("arith-null-excluded", "/odata/Orders", {"$filter": "Weight mul 2 gt 10"}, stage=S7, check=ids_where(lambda o, c: o["weight"] is not None and o["weight"] * 2 > 10)),
    Case("arith-null-ne-included", "/odata/Orders", {"$filter": "Weight add 1 ne 2.5"}, stage=S7, check=ids_where(lambda o, c: o["weight"] is None or o["weight"] + 1 != 2.5)),
    Case("arith-decimal-plus-double", "/odata/Orders", {"$filter": "Total add Weight gt 1000"}, stage=S7,
         check=ids_where(lambda o, c: o["weight"] is not None and float(o["total"]) + o["weight"] > 1000)),
    Case("err-div-by-zero-literal", "/odata/Orders", {"$filter": "Total div 0 gt 1"}, status=400, stage=S7),
    Case("err-div-by-zero-data", "/odata/Orders", {"$filter": "Total div (Id sub Id) gt 1"}, status=400, stage=S7),
    Case("err-overflow-data", "/odata/Orders", {"$filter": "Id mul 2147483647 gt 0"}, status=400, stage=S7),
    Case("err-arith-on-string", "/odata/Orders", {"$filter": "Number add 1 eq 2"}, status=400, stage=S7),
    Case("err-mod-double", "/odata/Orders", {"$filter": "Weight mod 2 eq 1"}, status=400, stage=S7),
    Case("length", "/odata/Orders", {"$filter": "length(Note) gt 15"}, stage=S7, check=ids_where(lambda o, c: o["note"] is not None and len(o["note"]) > 15)),
    Case("length-trailing-spaces", "/odata/Products", {"$filter": "length(Name) eq 6"}, stage=S7, check=products_where(lambda p: len(p["name"]) == 6)),
    Case("indexof", "/odata/Orders", {"$filter": "indexof(CustomerName,'e') eq 1"}, stage=S7, collation=True,
         check=ids_where(lambda o, c: c.s(o["customer_name"]).find(c.s("e")) == 1)),
    Case("indexof-empty", "/odata/Orders", {"$filter": "indexof(Note,'') eq 0"}, stage=S7, check=ids_where(lambda o, c: o["note"] is not None)),
    Case("indexof-not-found", "/odata/Orders", {"$filter": "indexof(Number,'Z') eq -1"}, stage=S7, check=ids_where(lambda o, c: True)),
    Case("substring-from", "/odata/Orders", {"$filter": "substring(Number,3) eq '0001'"}, stage=S7, check=ids_where(lambda o, c: o["number"][3:] == "0001")),
    Case("substring-length", "/odata/Orders", {"$filter": "substring(Number,0,2) eq 'SO' and substring(Number,5,2) eq '07'"}, stage=S7,
         check=ids_where(lambda o, c: o["number"][5:7] == "07")),
    Case("err-substring-negative-length", "/odata/Orders", {"$filter": "substring(Number,1,-1) eq 'x'"}, status=400, stage=S7),
    # D7: for a null note both sides are null, and eq treats null as a value (null eq null is true).
    Case("trim-null-eq-null", "/odata/Orders", {"$filter": "length(trim(Note)) eq length(Note)"}, stage=S7, check=ids_where(lambda o, c: True)),
    Case("trim", "/odata/Orders", {"$filter": "trim(concat(' ', Number)) eq Number"}, stage=S7, check=ids_where(lambda o, c: True)),
    Case("concat", "/odata/Orders", {"$filter": "concat(Number,'-x') eq 'SO-0007-x'"}, stage=S7, check=ids_where(lambda o, c: o["id"] == 7)),
    Case("concat-null-ne-included", "/odata/Orders", {"$filter": "concat(CustomerCountry,'!') ne 'US!'"}, stage=S7, collation=True,
         check=ids_where(lambda o, c: o["customer_country"] is None or not c.eq(o["customer_country"] + "!", "US!"))),
    Case("year-utc", "/odata/Orders", {"$filter": "year(CreatedAt) eq 2026"}, stage=S7, check=ids_where(lambda o, c: utc(o).year == 2026)),
    Case("month-utc", "/odata/Orders", {"$filter": "month(CreatedAt) eq 12"}, stage=S7, check=ids_where(lambda o, c: utc(o).month == 12)),
    Case("day-utc-across-offset", "/odata/Orders", {"$filter": "day(CreatedAt) eq 18"}, stage=S7, check=ids_where(lambda o, c: utc(o).day == 18)),
    Case("hour-utc", "/odata/Orders", {"$filter": "hour(CreatedAt) eq 23"}, stage=S7, check=ids_where(lambda o, c: utc(o).hour == 23)),
    Case("minute", "/odata/Orders", {"$filter": "minute(CreatedAt) eq 17"}, stage=S7, check=ids_where(lambda o, c: utc(o).minute == 17)),
    Case("second-fraction-floored", "/odata/Orders", {"$filter": "second(DeliveryTime) eq 13"}, stage=S7,
         check=ids_where(lambda o, c: o["delivery_time"] is not None and o["delivery_time"].second == 13)),
    Case("hour-timeofday", "/odata/Orders", {"$filter": "hour(DeliveryTime) ge 12"}, stage=S7, check=ids_where(lambda o, c: o["delivery_time"] is not None and o["delivery_time"].hour >= 12)),
    Case("year-date", "/odata/Orders", {"$filter": "year(DueDate) eq 2026 and month(DueDate) eq 1"}, stage=S7,
         check=ids_where(lambda o, c: o["due_date"].year == 2026 and o["due_date"].month == 1)),
    Case("year-datetime", "/odata/Orders", {"$filter": "year(ShippedAt) eq 2026"}, stage=S7, check=ids_where(lambda o, c: o["shipped_at"] is not None and o["shipped_at"].year == 2026)),
    Case("date-of-datetimeoffset", "/odata/Orders", {"$filter": "date(CreatedAt) eq 2025-12-18"}, stage=S7, check=ids_where(lambda o, c: utc(o).date() == _dt.date(2025, 12, 18))),
    Case("time-of-datetimeoffset", "/odata/Orders", {"$filter": "time(CreatedAt) lt 06:00:00"}, stage=S7, check=ids_where(lambda o, c: utc(o).time() < _dt.time(6))),
    Case("now", "/odata/Orders", {"$filter": "CreatedAt lt now()"}, stage=S7, check=ids_where(lambda o, c: True)),
    Case("err-hour-of-date", "/odata/Orders", {"$filter": "hour(DueDate) eq 1"}, status=400, stage=S7),
    Case("round-decimal", "/odata/Orders", {"$filter": "round(Total) eq 1073"}, stage=S7, check=ids_where(lambda o, c: round_half_up(o["total"]) == 1073)),
    Case("round-double-ties-away", "/odata/Orders", {"$filter": "round(Weight) eq 3"}, stage=S7, check=ids_where(lambda o, c: o["weight"] is not None and round_half_up(o["weight"]) == 3)),
    Case("floor-ceiling", "/odata/Orders", {"$filter": "floor(Total) eq 1073 or ceiling(Total) eq 427"}, stage=S7,
         check=ids_where(lambda o, c: o["total"].to_integral_value(ROUND_FLOOR) == 1073 or o["total"].to_integral_value(ROUND_CEILING) == 427)),
    Case("ceiling-single", "/odata/Orders", {"$filter": "ceiling(Rating) eq 2"}, stage=S7, check=ids_where(lambda o, c: o["rating"] is not None and 1 < o["rating"] <= 2)),
    Case("alias-value", "/odata/Orders", raw_query="%24filter=Total%20gt%20%40min&%40min=1400", stage=S7, check=ids_where(lambda o, c: o["total"] > 1400)),
    Case("alias-enum-string", "/odata/Orders", raw_query="%24filter=Status%20eq%20%40s&%40s=%27Paid%27", stage=S7, check=ids_where(lambda o, c: o["status"] == "Paid")),
    Case("alias-missing-is-null", "/odata/Orders", raw_query="%24filter=Total%20gt%20%40x", stage=S7, check=ids_where(lambda o, c: False)),
    Case("alias-condition", "/odata/Orders", raw_query="%24filter=%40c&%40c=Total%20gt%201000", stage=S7, check=ids_where(lambda o, c: o["total"] > 1000)),
    Case("alias-in-list", "/odata/Orders", raw_query="%24filter=Id%20in%20(%40x%2C7)&%40x=1", stage=S7, check=ids_where(lambda o, c: o["id"] in (1, 7))),
    Case("alias-in-expand", "/odata/Orders", raw_query="%24top=5&%24select=Id&%24expand=Lines(%24filter%3DQuantity%20gt%20%40q%3B%24select%3DQuantity)&%40q=5", stage=S7,
         check=lambda b, c: [expect(all(l["Quantity"] > 5 for l in r["Lines"]) and len(r["Lines"]) == sum(1 for l in c.lines_of(r["Id"]) if l["quantity"] > 5), f"{r}") for r in b["value"]]),
    Case("err-alias-to-alias", "/odata/Orders", raw_query="%24filter=Id%20eq%20%40a&%40a=%40b&%40b=1", status=400, stage=S7),
    Case("err-alias-duplicate", "/odata/Orders", raw_query="%24filter=Id%20eq%20%40a&%40a=1&%40a=2", status=400, stage=S7),

    # ---------------- stage 8: navigations (single-valued, nested $expand, a CTE or derived-table base) ----------------
    Case("expand-single", "/odata/Orders", {"$expand": "Customer", "$top": "8", "$select": "Id"}, stage=S8, check=single_customer),
    Case("expand-single-select", "/odata/Orders", {"$expand": "Customer($select=Name)", "$top": "5", "$select": "Id"}, stage=S8, check=customer_name_only),
    Case("err-expand-single-filter", "/odata/Orders", {"$expand": "Customer($filter=Name eq 'x')"}, status=400, stage=S8),
    Case("customers", "/odata/Customers", {"$expand": "Orders($select=Id;$orderby=Id desc;$top=2;$count=true)"}, stage=S8, check=customers_with_orders),
    Case("customers-tenant-2", "/odata/Customers", {"$count": "true", "$top": "0"}, headers={"X-Tenant": "2"}, stage=S8,
         check=lambda b, c: expect(b["@odata.count"] == len({o["customer_id"] for o in ORDERS if o["tenant_id"] == 2}), "tenant 2 customers")),
    Case("expand-nested-collection-collection", "/odata/Customers", {"$expand": "Orders($select=Id;$top=2;$expand=Lines($select=Id;$top=1;$skip=1))"}, stage=S8, check=customers_orders_lines),
    Case("expand-nested-collection-single", "/odata/Orders", {"$top": "6", "$select": "Id", "$expand": "Lines($select=Id;$expand=ProductDetails($select=Name))"}, stage=S8, check=lines_with_products),
    Case("expand-nested-single-collection", "/odata/Orders", {"$top": "4", "$select": "Id", "$expand": "Customer($select=Id;$expand=Orders($select=Id;$top=2))"}, stage=S8, check=customer_then_orders),
    Case("expand-nested-skip", "/odata/Orders", {"$top": "8", "$select": "Id", "$expand": "Lines($skip=2;$select=Id)"}, stage=S8, check=lines_skipped),
    Case("err-expand-depth-3", "/odata/Orders", {"$expand": "Customer($expand=Orders($expand=Lines))"}, status=400, stage=S8),
    Case("expand-through-cte", "/odata/OrderLines", {"$top": "10", "$select": "Id,ProductId", "$expand": "ProductDetails($select=Id,Name)"}, stage=S8, check=line_products),
    Case("products-cte", "/odata/Products", {"$filter": "ListPrice gt 5", "$orderby": "ListPrice desc"}, stage=S8,
         check=products_where(lambda p: p["list_price"] > 5, key=lambda p: p["list_price"], reverse=True)),
    Case("products-null-category", "/odata/Products", {"$filter": "Category eq null"}, stage=S8, check=products_where(lambda p: p["category"] is None)),
    Case("products-groupby-null", "/odata/Products", {"$apply": "groupby((Category),aggregate($count as C))"}, stage=S8, check=product_groups),
    Case("products-count", "/odata/Products/$count", stage=S8, check=lambda b, c: expect(b == len(PRODUCT_ROWS), f"{b}")),
    Case("any-from-customers", "/odata/Customers", {"$filter": "Orders/any(o: o/Total gt 1500)", "$select": "Id"}, stage=S8, check=customers_any),
    Case("err-single-nav-path-in-filter", "/odata/Orders", {"$filter": "Customer/Name eq 'x'"}, status=400, stage=S8),
]


# ---------------- stage 9: the security review's findings: bounded cost, a 400 (or 503) instead of a 500 ----------------

def nested_indexof(levels, needle="0"):
    """indexof(E(k),needle) with E(0) = Number, E(k+1) = substring(Number,indexof(E(k),'0')): 2k+1 nested calls."""
    e = "Number"
    for _ in range(levels):
        e = f"substring(Number,indexof({e},'0'))"
    return f"indexof({e},'{needle}')"


def nested_indexof_on(levels, field, inner, needle):
    """nested_indexof over any string member (a lambda path such as l/Product): 2k+1 nested calls, k+1 of them indexof."""
    e = field
    for _ in range(levels):
        e = f"substring({field},indexof({e},'{inner}'))"
    return f"indexof({e},'{needle}')"


def nested_indexof_value(levels, number, needle="0"):
    e = number
    for _ in range(levels):
        e = number[e.find("0"):]   # every Number (SO-0001…) holds a '0'
    return e.find(needle)


def customers_all_orders_lines(body, ctx):
    expect([r["Id"] for r in body["value"]] == [c["id"] for c in customers_of(ctx)], "customers")
    for r in body["value"]:
        mine = sorted(o["id"] for o in ctx.orders() if o["customer_id"] == r["Id"])
        expect([x["Id"] for x in r["Orders"]] == mine, f"customer {r['Id']}: orders {[x['Id'] for x in r['Orders']]} != {mine}")
        for x in r["Orders"]:
            lines = sorted(l["id"] for l in ctx.lines_of(x["Id"]))
            expect([l["Id"] for l in x["Lines"]] == lines, f"order {x['Id']}: lines {[l['Id'] for l in x['Lines']]} != {lines}")


S9 = 9
CASES += [
    # F1: each argument of a function is written once (SQL Server's indexof was a template that doubled per level).
    Case("indexof-nested-deepest", "/odata/Orders", {"$filter": nested_indexof(3, "7") + " eq 3", "$select": "Id"}, stage=S9,
         check=ids_where(lambda o, c: nested_indexof_value(3, o["number"], "7") == 3)),
    Case("indexof-nested-in-any-and-expand", "/odata/Orders",
         {"$filter": "Lines/any(l: indexof(substring(l/Product,indexof(l/Product,'g')),'g') eq 0)", "$select": "Id",
          "$expand": "Lines($filter=indexof(substring(Product,indexof(Product,'d')),'d') eq 0;$select=Id)"}, stage=S9, collation=True),
    # Every nesting limit at its maximum at once: 4 indexof (7 calls, SQL Server subqueries) inside any/all nested 2 deep,
    # and in a $filter of an expansion at depth 2. Both databases must accept the statement.
    Case("nesting-limits-all-at-their-maximum", "/odata/Customers",
         {"$filter": "Orders/any(o: o/Lines/any(l: " + nested_indexof_on(3, "l/Product", "g", "t") + " ge 0))", "$select": "Id",
          "$expand": "Orders($select=Id;$expand=Lines($select=Id;$filter=" + nested_indexof_on(3, "Product", "g", "t") + " ge 0))"},
         stage=S9, collation=True),
    Case("err-indexof-nested-too-deep", "/odata/Orders", {"$filter": nested_indexof(4) + " eq 0"}, status=400, stage=S9),
    Case("err-indexof-bomb-10", "/odata/Orders", {"$filter": nested_indexof(10) + " eq 1", "$select": "Id"}, status=400, stage=S9),

    # F2: one node budget (MaxNodeCount 100) and one any/all count (MaxAnyAllCount 10) per request; $apply has at most 10 steps.
    Case("err-apply-filter-chain-over-budget", "/odata/Orders", {"$apply": "/".join([f"filter(Id in ({','.join(str(i) for i in range(1, 61))}))"] * 2), "$count": "true"},
         status=400, stage=S9),
    Case("err-filter-and-expand-filter-over-budget", "/odata/Orders",
         {"$filter": f"Id in ({','.join(str(i) for i in range(1, 61))})", "$expand": f"Lines($filter=Id in ({','.join(str(i) for i in range(1, 61))}))"}, status=400, stage=S9),
    Case("err-alias-in-two-options-over-budget", "/odata/Orders",
         raw_query="%24apply=filter(%40c)&%24filter=%40c&%40c=Id%20in%20(" + "%2C".join(str(i) for i in range(1, 61)) + ")", status=400, stage=S9),
    Case("filter-and-expand-filter-within-budget", "/odata/Orders",
         {"$filter": f"Id in ({','.join(str(i) for i in range(1, 31))})", "$select": "Id", "$expand": f"Lines($filter=Quantity in ({','.join(str(i) for i in range(1, 31))});$select=Id)"},
         stage=S9, check=ids_where(lambda o, c: o["id"] <= 30)),
    Case("err-any-count-over-budget", "/odata/Orders", {"$filter": " or ".join(["Lines/any()"] * 11)}, status=400, stage=S9),
    Case("any-count-within-budget", "/odata/Orders", {"$filter": " or ".join(["Lines/any()"] * 10), "$select": "Id"}, stage=S9,
         check=ids_where(lambda o, c: bool(c.lines_of(o["id"])))),
    # MaxApplyTransformations (10) is gone: steps count toward MaxNodeCount (100), 3 nodes for filter(Id gt 1).
    Case("apply-eleven-steps-within-node-budget", "/odata/Orders", {"$apply": "/".join(["filter(Id gt 1)"] * 11), "$count": "true", "$top": "0"}, stage=S9,
         check=count_where(lambda o, c: o["id"] > 1)),
    Case("err-apply-steps-over-node-budget", "/odata/Orders", {"$apply": "/".join(["filter(Id gt 1)"] * 34)}, status=400, stage=S9),

    # F3: every child statement returns at most MaxResponseRows + 1 rows (LIMIT, or ORDER BY … OFFSET 0 ROWS FETCH NEXT);
    # the seed is far below the budget, so the reviewer's option-less nested expansion answers in full here.
    Case("expand-nested-without-options", "/odata/Customers", {"$expand": "Orders($expand=Lines)", "$select": "Id"}, stage=S9, check=customers_all_orders_lines),

    # F4: the Host header reaches no URL of a payload (they are path-absolute), and AllowedHosts turns other hosts away.
    Case("context-and-next-link-are-path-absolute", "/odata/Orders", {"$select": "Id", "$top": "3"}, headers={"Prefer": "odata.maxpagesize=2"}, stage=S9,
         check=lambda b, c: expect(b["@odata.context"] == "/odata/$metadata#Orders(Id)" and b["@odata.nextLink"] == "/odata/Orders?%24select=Id&%24top=1&%24skip=2", f"{b}")),
    Case("err-forged-host", "/odata/Orders", {"$top": "1"}, headers={"Host": "attacker.example"}, status=400, stage=S9, odata_error=False),
    Case("err-forged-host-service-document", "/odata", headers={"Host": "attacker.example:5280"}, status=400, stage=S9, odata_error=False),

    # F5a: substring's positions are integers on both providers (bigint arithmetic was 42883 on PostgreSQL, a 500).
    Case("substring-literal-arithmetic", "/odata/Orders", {"$filter": "substring(Number, 1 add 2) eq '0007'", "$select": "Id"}, stage=S9,
         check=ids_where(lambda o, c: o["number"][3:] == "0007")),
    Case("substring-bigint-column", "/odata/OrderLines", {"$filter": "substring(Product, ProductId sub 9000000000) eq 'dget'"}, stage=S9,
         check=lines_where(lambda l: l["product"][l["product_id"] - 9000000000:] == "dget")),
    Case("err-substring-beyond-int", "/odata/Orders", {"$filter": "substring(Number, Id add 3000000000) eq 'x'"}, status=400, stage=S9),
    # F5b: a double beyond Edm.Single stays a double (SQL Server refused an infinite real, 8023, a 500).
    Case("single-vs-huge-double", "/odata/Orders", {"$filter": "Rating lt 1e300 and not (Rating gt 3.5e38)", "$select": "Id"}, stage=S9,
         check=ids_where(lambda o, c: o["rating"] is not None)),
    # F5c: the CLR's date boundaries are dates on PostgreSQL, not ±infinity (EXTRACT failed with 0A000, a 500).
    Case("year-of-min-datetimeoffset", "/odata/Orders", {"$filter": "year(0001-01-01T00:00:00Z) eq 1 and year(0001-01-01T05:00:00+05:00) eq 1", "$select": "Id"},
         stage=S9, check=ids_where(lambda o, c: True)),
    Case("year-of-max-datetimeoffset", "/odata/Orders", {"$filter": "year(9999-12-31T23:59:59.9999999Z) eq 9999 and day(9999-12-31T23:59:59.9999999Z) eq 31", "$select": "Id"},
         stage=S9, check=ids_where(lambda o, c: True)),
    Case("year-of-date-boundaries", "/odata/Orders", {"$filter": "year(0001-01-01) eq 1 and year(9999-12-31) eq 9999", "$select": "Id"}, stage=S9,
         check=ids_where(lambda o, c: True)),
    Case("date-boundaries-compare", "/odata/Orders",
         {"$filter": "DueDate gt 0001-01-01 and DueDate lt 9999-12-31 and CreatedAt gt 0001-01-01T00:00:00Z and CreatedAt lt 9999-12-31T23:59:59.9999999Z", "$select": "Id"},
         stage=S9, check=ids_where(lambda o, c: True)),
    Case("datetime-boundary", "/odata/Orders", {"$filter": "ShippedAt lt 9999-12-31T23:59:59.9999999Z", "$select": "Id"}, stage=S9,
         check=ids_where(lambda o, c: o["shipped_at"] is not None)),

    # F6: any/all inside a lambda starts from a lambda variable (re-reading the root's collection there is quadratic).
    Case("err-any-over-root-inside-lambda", "/odata/Orders", {"$count": "true", "$filter": "Lines/any(a: Lines/any(b: b/Id add a/Id eq -1))"}, status=400, stage=S9),
    Case("any-nested-through-variable", "/odata/Customers", {"$filter": "Orders/any(o: o/Lines/any(l: l/Quantity ge 9) and o/Total gt 100)", "$select": "Id"}, stage=S9,
         check=lambda b, c: expect([r["Id"] for r in b["value"]] == [cu["id"] for cu in customers_of(c) if any(
             o["customer_id"] == cu["id"] and o["total"] > 100 and any(l["quantity"] >= 9 for l in c.lines_of(o["id"])) for o in c.orders())], f"{b}")),

    # F7: option names compare ignoring ASCII case only: $s\u212Aip (KELVIN SIGN) was $skip.
    Case("err-kelvin-skip", "/odata/Orders", raw_query="%24s%E2%84%AAip=5", status=400, stage=S9),
    Case("err-dotless-i-filter", "/odata/Orders", raw_query="%24f%C4%B1lter=Id%20eq%201", status=400, stage=S9),
    Case("kelvin-without-dollar-is-a-custom-option", "/odata/Orders", raw_query="s%E2%84%AAip=5&%24select=Id", stage=S9, check=ids_where(lambda o, c: True)),
    Case("ascii-case-insensitive-option", "/odata/Orders", raw_query="%24SKIP=5&%24ORDERBY=Id&%24Select=Id", stage=S9,
         check=lambda b, c: expect(ids(b) == sorted(o["id"] for o in c.orders())[5:], f"{ids(b)}")),

    # F8: LIKE escapes with '!' (ESCAPE '\' broke PostgreSQL with standard_conforming_strings=off): '!' itself, '%', '_',
    # '[' and a backslash are matched literally.
    Case("like-escape-bang-and-percent", "/odata/Orders", {"$filter": "contains(CustomerName,'0%_') or contains(CustomerName,'!') or startswith(CustomerName,'!%')",
                                                           "$select": "Id"}, stage=S9,
         check=ids_where(lambda o, c: "0%_" in o["customer_name"] or "!" in o["customer_name"])),
    Case("like-escape-backslash", "/odata/Orders", {"$filter": "contains(CustomerName,'\\') or endswith(CustomerName,'[!]')", "$select": "Id"}, stage=S9,
         check=ids_where(lambda o, c: False)),
]


def orders_back_to_customer(body, ctx):
    expect([r["Id"] for r in body["value"]] == [c["id"] for c in customers_of(ctx)], "customers")
    for r in body["value"]:
        first = sorted(o["id"] for o in ctx.orders() if o["customer_id"] == r["Id"])[:1]
        expect([x["Id"] for x in r["Orders"]] == first and all(x["Customer"] == {"Id": r["Id"]} for x in r["Orders"]), f"customer {r['Id']}: {r['Orders']}")


S10 = 10
CASES += [
    # Navigations read their target type's entity set on every set: Customers -> Orders -> Customer was a 501 while
    # each set declared its own child sources.
    Case("expand-back-to-the-parent-type", "/odata/Customers", {"$select": "Id", "$expand": "Orders($select=Id;$orderby=Id;$top=1;$expand=Customer($select=Id))"},
         stage=S10, check=orders_back_to_customer),
    # A query string's '+' is a space, as browsers encode it (and %2B a plus sign).
    Case("plus-is-a-space", "/odata/Orders", raw_query="%24filter=Total+gt+1000&%24select=Id,Total", stage=S10,
         check=lambda b, c: expect(sorted(ids(b)) == sorted(o["id"] for o in c.orders() if o["total"] > 1000), f"{b}")),
    # A computed member (OrderLineDto.LineTotal => Quantity * UnitPrice) is a column of the base query, like every OData
    # member (ADR 0004 D8): the database filters, sorts and aggregates it.
    Case("computed-member-filter-orderby", "/odata/OrderLines", {"$filter": "LineTotal gt 300", "$orderby": "LineTotal desc", "$select": "Id,LineTotal"},
         stage=S10, check=line_totals),
    Case("computed-member-aggregate", "/odata/OrderLines", {"$apply": "aggregate(LineTotal with sum as S)"}, stage=S10,
         check=lambda b, c: expect(dec(b["value"][0]["S"]) == sum(l["quantity"] * l["unit_price"] for l in c.lines()), f"{b}")),
    # $apply has no step limit of its own: each filter(...) step costs at least a node of MaxNodeCount (100).
    Case("apply-cheap-steps-within-node-budget", "/odata/Orders", {"$apply": "/".join(["filter(IsGift)"] * 99), "$count": "true", "$top": "0"},
         stage=S10, check=lambda b, c: expect(b["@odata.count"] == sum(1 for o in c.orders() if o["is_gift"]), f"{b['@odata.count']}")),
    Case("err-apply-cheap-steps-over-node-budget", "/odata/Orders", {"$apply": "/".join(["filter(IsGift)"] * 101)}, status=400, stage=S10),
]


def ge(a, b):
    """OData's ge (4.0 errata03 Part 2 §5.1.1.1.4): false when only one operand is null, true when both are."""
    return (a is None and b is None) or (a is not None and b is not None and a >= b)


def le(a, b):
    """OData's le (§5.1.1.1.6): as ge."""
    return ge(b, a)


def tenant_ids_where(tenant, pred):
    def check(body, ctx):
        exp = sorted(o["id"] for o in ORDERS if o["tenant_id"] == tenant and pred(o))
        expect(ids(body) == exp, f"ids {ids(body)} != expected {exp}")
    return check


S11 = 11
CASES += [
    # ge/le with null operands (G6): false when exactly one operand is null, true when both are, because null is equal
    # to itself; gt/lt stay false. Tenant 2 holds the orders whose Weight and Rating are both null (18, 36, 54).
    Case("ge-member-itself-includes-null", "/odata/Orders", {"$filter": "Note ge Note", "$count": "true", "$top": "0"}, stage=S11,
         check=count_where(lambda o, c: ge(o["note"], o["note"]))),
    Case("le-null-literal-finds-null", "/odata/Orders", {"$filter": "Rating le null", "$select": "Id"}, headers={"X-Tenant": "2"}, stage=S11,
         check=tenant_ids_where(2, lambda o: le(o["rating"], None))),
    Case("ge-null-literal-left", "/odata/Orders", {"$filter": "null ge DeliveryTime", "$select": "Id"}, stage=S11,
         check=ids_where(lambda o, c: o["delivery_time"] is None)),
    Case("ge-null-null-true", "/odata/Orders", {"$filter": "null ge null", "$select": "Id"}, stage=S11, check=ids_where(lambda o, c: True)),
    Case("not-le-null-null-false", "/odata/Orders", {"$filter": "not (null le null)", "$select": "Id"}, stage=S11, check=ids_where(lambda o, c: False)),
    Case("ge-non-nullable-with-null-false", "/odata/Orders", {"$filter": "Total ge null", "$select": "Id"}, stage=S11, check=ids_where(lambda o, c: False)),
    Case("ge-two-nullable-both-null", "/odata/Orders", {"$filter": "Weight ge Rating", "$select": "Id"}, headers={"X-Tenant": "2"}, stage=S11,
         check=tenant_ids_where(2, lambda o: ge(o["weight"], o["rating"]))),
    Case("not-le-two-nullable-both-null", "/odata/Orders", {"$filter": "not (Weight le Rating)", "$select": "Id"}, headers={"X-Tenant": "2"}, stage=S11,
         check=tenant_ids_where(2, lambda o: not le(o["weight"], o["rating"]))),
    Case("gt-two-nullable-both-null-false", "/odata/Orders", {"$filter": "Weight gt Rating or Weight lt Rating", "$select": "Id"}, headers={"X-Tenant": "2"}, stage=S11,
         check=tenant_ids_where(2, lambda o: o["weight"] is not None and o["rating"] is not None and o["weight"] != o["rating"])),
    Case("gt-null-null-false", "/odata/Orders", {"$filter": "null gt null or null lt null", "$select": "Id"}, stage=S11, check=ids_where(lambda o, c: False)),
]


from seed_model import PRIORITIES  # noqa: E402


def prio(o):
    return PRIORITIES[o["priority"]]


def priority_groups(body, ctx):
    exp = {}
    for o in ctx.orders():
        exp[o["priority"]] = exp.get(o["priority"], 0) + 1
    got = {r["Priority"]: r["C"] for r in body["value"]}
    expect(got == exp, f"{got} != {exp}")
    expect([r["Priority"] for r in body["value"]] == sorted(exp, key=PRIORITIES.get), "groups not ordered by the enum value")


def customers_high_priority_orders(body, ctx):
    expect([r["Id"] for r in body["value"]] == [c["id"] for c in customers_of(ctx)], "customers")
    for r in body["value"]:
        exp = sorted(o["id"] for o in ctx.orders() if o["customer_id"] == r["Id"] and o["priority"] == "High")
        expect([x["Id"] for x in r["Orders"]] == exp, f"customer {r['Id']}: {r['Orders']} != {exp}")


S12 = 12
CASES += [
    # An int-backed enum over a smallint column (OrderPriority; K5 round 2): every comparison was a 500 on PostgreSQL's
    # slim data source, which can't write an Int32 typed smallint. The value now travels at the column's width;
    # Escalated (40000) doesn't fit a smallint, so it travels as an int and matches no row (and every row is less).
    Case("int-enum-smallint-eq", "/odata/Orders", {"$filter": "Priority eq 'High'", "$select": "Id,Priority"}, stage=S12,
         check=all_of(ids_where(lambda o, c: o["priority"] == "High"), lambda b, c: expect(all(r["Priority"] == "High" for r in b["value"]), f"{b}"))),
    Case("int-enum-smallint-qualified-ne", "/odata/Orders", {"$filter": "Priority ne OpenAutoMapper.Samples.OData.OrderPriority'Low'", "$select": "Id"}, stage=S12,
         check=ids_where(lambda o, c: o["priority"] != "Low")),
    Case("int-enum-smallint-in", "/odata/Orders", {"$filter": "Priority in ('Normal','Urgent')", "$select": "Id"}, stage=S12,
         check=ids_where(lambda o, c: o["priority"] in ("Normal", "Urgent"))),
    Case("int-enum-smallint-gt", "/odata/Orders", {"$filter": "Priority gt 'Normal'", "$select": "Id"}, stage=S12, check=ids_where(lambda o, c: prio(o) > 1)),
    Case("int-enum-smallint-le-number", "/odata/Orders", {"$filter": "Priority le '1'", "$select": "Id"}, stage=S12, check=ids_where(lambda o, c: prio(o) <= 1)),
    Case("int-enum-smallint-beyond-range-eq", "/odata/Orders", {"$filter": "Priority eq 'Escalated'", "$select": "Id"}, stage=S12, check=ids_where(lambda o, c: False)),
    Case("int-enum-smallint-beyond-range-lt", "/odata/Orders", {"$filter": "Priority lt 'Escalated' and Priority ne '40000'", "$select": "Id"}, stage=S12,
         check=ids_where(lambda o, c: True)),
    Case("int-enum-smallint-alias", "/odata/Orders", raw_query="%24filter=Priority%20eq%20%40p&%40p=%27Urgent%27&%24select=Id", stage=S12,
         check=ids_where(lambda o, c: o["priority"] == "Urgent")),
    Case("int-enum-smallint-apply-filter", "/odata/Orders", {"$apply": "filter(Priority eq 'Urgent')/groupby((Priority),aggregate($count as C))"}, stage=S12,
         check=lambda b, c: expect(b["value"] == [{"Priority": "Urgent", "C": sum(o["priority"] == "Urgent" for o in c.orders())}], f"{b['value']}")),
    Case("int-enum-smallint-groupby", "/odata/Orders", {"$apply": "groupby((Priority),aggregate($count as C))", "$filter": "Priority ge 'Low'"}, stage=S12,
         check=priority_groups),
    Case("int-enum-smallint-orderby", "/odata/Orders", {"$orderby": "Priority desc,Id", "$select": "Id"}, stage=S12,
         check=lambda b, c: expect(ids(b) == [o["id"] for o in sorted(c.orders(), key=lambda o: (-prio(o), o["id"]))], f"{ids(b)}")),
    Case("int-enum-smallint-in-expand", "/odata/Customers", {"$select": "Id", "$expand": "Orders($filter=Priority eq 'High';$orderby=Id;$select=Id)"}, stage=S12,
         check=customers_high_priority_orders),
    Case("int-enum-smallint-any", "/odata/Customers", {"$filter": "Orders/any(o: o/Priority eq 'Urgent')", "$select": "Id"}, stage=S12,
         check=lambda b, c: expect([r["Id"] for r in b["value"]] == [cu["id"] for cu in customers_of(c) if any(
             o["customer_id"] == cu["id"] and o["priority"] == "Urgent" for o in c.orders())], f"{b}")),
]


def _aggregates(n):
    return "groupby((Id),aggregate(" + ",".join(f"$count as a{i}" for i in range(n)) + "))"


S13 = 13
CASES += [
    # Security review round 3, F4: after $apply the client names the members, so each aggregate (expression and alias,
    # two nodes) and each $orderby key (one) counts toward MaxNodeCount (100); 125 aliases sorted on was 126 ORDER BY keys.
    Case("err-apply-aggregate-aliases-over-node-budget", "/odata/Orders", {"$apply": _aggregates(125), "$orderby": ",".join(f"a{i}" for i in range(125))},
         status=400, stage=S13),
    Case("apply-aggregates-and-orderby-keys-within-node-budget", "/odata/Orders", {"$apply": _aggregates(34), "$orderby": ",".join(f"a{i}" for i in range(31)) + ",Id"},
         stage=S13, check=lambda b, c: expect([r["Id"] for r in b["value"]] == sorted(o["id"] for o in c.orders()) and all(r["a33"] == 1 for r in b["value"]), f"{b['value'][:2]}")),
    Case("err-apply-aggregates-and-orderby-keys-over-node-budget", "/odata/Orders", {"$apply": _aggregates(34), "$orderby": ",".join(f"a{i}" for i in range(33))},
         status=400, stage=S13),
]
