"""No-500 fuzz: mutates valid query options (insert/delete/replace/duplicate characters, splice tokens) and checks
that every response is 200 or a 4xx OData error, never 5xx. With --literals the structure stays valid and only
literal values are hostile (quotes, LIKE metacharacters, NUL, emoji, 3000-char strings, int/decimal/date boundaries),
so most requests reach the database. Usage: python3 -B eng/odata-harness/fuzz.py [N] [--literals] (both providers)."""
import http.client
import json
import random
import sys
import urllib.parse

SEEDS = [
    ("$filter", "Total gt 100 and contains(CustomerName,'a') or not(Note eq null)"),
    ("$filter", "Lines/any(l: l/Quantity gt 5) and CreatedAt lt 2026-01-01T00:00:00Z"),
    ("$filter", "Status in ('New','Paid') and tolower(CustomerCountry) ne 'us'"),
    ("$apply", "filter(Total gt 10)/groupby((Status,CustomerCountry),aggregate(Total with sum as S,$count as C))"),
    ("$expand", "Lines($filter=Quantity gt 3;$orderby=Quantity desc;$top=2;$skip=1;$select=Product;$count=true)"),
    ("$orderby", "CustomerCountry desc,Total,Id"),
    ("$select", "Id,Total,Note"),
    ("$filter", "Total add Weight mul 2 gt 100 and -Id lt 0 or Id mod 3 eq 1 and Tags has 'Gift,Express'"),
    ("$filter", "length(trim(concat(Note,Number))) gt indexof(CustomerName,'a') and substring(Number,1,2) eq 'O-'"),
    ("$filter", "year(CreatedAt) eq 2026 and hour(DeliveryTime) lt 12 and date(CreatedAt) ge DueDate and time(CreatedAt) lt 06:00:00"),
    ("$filter", "round(Weight) eq 3 and floor(Total) gt ceiling(Rating) and ExternalId ne 1afd4fbc-240d-50f6-893c-ad87e2db260b and IsGift"),
    ("$expand", "Customer($select=Name;$expand=Orders($top=2;$select=Id)),Lines($skip=1;$expand=ProductDetails($select=Name))"),
    ("$apply", "groupby((Tags,IsGift),aggregate(Weight with sum as W,DueDate with min as D,Channel with average as C))"),
    # The security review's shapes: chained filter steps, nested indexof, nested any/all, nested expansions.
    ("$apply", "filter(Id in (1,2,3,4,5,6,7,8,9,10))/filter(Total gt 5)/filter(Lines/any(l: l/Quantity gt 1))/groupby((Status))"),
    ("$filter", "indexof(substring(Number,indexof(substring(Number,indexof(Number,'0')),'0')),'7') eq 3"),
    ("$filter", "Lines/any(a: a/Quantity gt 1 and Total gt 5) and Lines/all(b: b/Quantity ge 1)"),
    ("$expand", "Customer($expand=Orders($expand=Lines;$top=3)),Lines($expand=ProductDetails)"),
    # Literal casts (1.3.2): grid clients' date filters, nested and aliased casts, the ones refused with a 400.
    ("$filter", "(CreatedAt ge cast(2026-01-01T00:00:00-08:00,Edm.DateTimeOffset)) and (CreatedAt lt cast(2026-01-02T00:00:00-08:00,Edm.DateTimeOffset))"),
    ("$filter", "not(ShippedAt ge cast(2026-01-01T00:00:00Z,'Edm.DateTimeOffset')) and Total gt cast(cast(5,Edm.Int64),Edm.Decimal)"),
    ("$filter", "Id in (cast(1,Edm.Int32),2) and DueDate eq cast(2026-01-01,Edm.Date) and cast(Total,Edm.Double) gt 1"),
]
ALPHABET = list("()',/:;$ =-+.0123456789abcdefgqxyzAZ\t\\%_[]*\"@") + ["é", "☃", "😀", "eq", "and", "null", "''", "any(", "Lines/", "add", "mod", "has",
                                                                        "@a", "length(", "2026-01-01", "12:00:00", "1e9", "cast(", ",Edm.", "Edm.Int32", "Edm.DateTimeOffset)"]


def mutate(s, rnd):
    s = list(s)
    for _ in range(rnd.randint(1, 4)):
        op = rnd.random()
        i = rnd.randint(0, len(s))
        if op < 0.35 and s:
            del s[min(i, len(s) - 1)]
        elif op < 0.7:
            s.insert(i, rnd.choice(ALPHABET))
        elif s:
            s[min(i, len(s) - 1)] = rnd.choice(ALPHABET)
    return "".join(s)


# --literals: valid structure, hostile literal values, so requests reach the database.
TEMPLATES = [
    ("$filter", "Number eq '{s}'"), ("$filter", "contains(CustomerName,'{s}')"), ("$filter", "startswith(Note,'{s}')"),
    ("$filter", "CustomerCountry in ('{s}','{s}')"), ("$filter", "not(endswith(tolower(Note),'{s}'))"),
    ("$filter", "Total gt {d}"), ("$filter", "Id eq {i}"), ("$filter", "Id in ({i},{i})"), ("$filter", "CreatedAt lt {t}"),
    ("$filter", "Lines/any(l: l/UnitPrice le {d} and contains(l/Product,'{s}'))"),
    ("$expand", "Lines($filter=Quantity ge {i};$top={n};$skip={n})"), ("$top", "{n}"), ("$skip", "{i}"),
    ("$apply", "filter(Total lt {d})/groupby((Status),aggregate(Total with sum as S))"),
    ("$filter", "DueDate ge {date}"), ("$filter", "DeliveryTime lt {time}"), ("$filter", "ShippedAt gt {t}"), ("$filter", "ExternalId eq {guid}"),
    ("$filter", "Weight gt {d}"), ("$filter", "Rating le {d}"), ("$filter", "Channel eq {i}"), ("$filter", "IsGift eq {b}"),
    ("$filter", "Tags has '{enum}'"), ("$filter", "Status eq '{enum}'"), ("$filter", "length(Note) eq {i}"),
    ("$filter", "Priority eq '{enum}'"), ("$filter", "Priority gt '{i}'"), ("$filter", "Priority in ('{i}','{enum}')"),
    ("$filter", "substring(Number,{i},{i}) eq '{s}'"), ("$filter", "substring(CustomerName,{i}) ne '{s}'"), ("$filter", "indexof(CustomerName,'{s}') eq {i}"),
    ("$filter", "concat(Number,'{s}') eq '{s}'"), ("$filter", "Total div {d} gt 1"), ("$filter", "Id mul {i} gt 0"), ("$filter", "Total add {d} lt {d}"),
    ("$filter", "Id mod {i} eq 0"), ("$filter", "round(Weight) eq {d}"), ("$filter", "year(CreatedAt) eq {i}"), ("$filter", "second(DeliveryTime) eq {i}"),
    ("$filter", "-Total lt {d}"), ("$expand", "Lines($expand=ProductDetails($select=Name);$top={n};$skip={n})"), ("$expand", "Customer($expand=Orders($top={n}))"),
    ("$filter", "year({t}) eq {i}"), ("$filter", "day({date}) eq {i}"), ("$filter", "hour({t}) lt {i}"), ("$filter", "date({t}) eq DueDate"),
    ("$filter", "substring(Number,Id add {i}) eq '{s}'"), ("$filter", "substring(Number,{i} add {i},Id) eq '{s}'"), ("$filter", "Rating gt {d} or Rating lt {d}"),
    ("$filter", "indexof(substring(CustomerName,indexof(Number,'{s}')),'{s}') eq {i}"), ("$filter", "Lines/any(l: indexof(l/Product,'{s}') eq {i})"),
    ("$filter", "CreatedAt ge cast({t},Edm.DateTimeOffset)"), ("$filter", "Total lt cast({d},Edm.Decimal)"), ("$filter", "Id eq cast({i},Edm.Int32)"),
    ("$filter", "Number eq cast('{s}',Edm.String)"), ("$filter", "DueDate le cast({date},Edm.Date)"), ("$filter", "Id eq cast({i},Edm.Byte)"),
]
ALIAS_TEMPLATES = ["Total gt @x", "Status eq @x", "Id in (@x,1)", "@x", "DueDate le @x", "contains(Note,@x)"]
ALIAS_VALUES = ["1000", "'Paid'", "'Bogus'", "null", "2026-01-01", "Total gt 5", "@y", "'%_['", "9223372036854775808", "''"]
PATHS = ["/odata/Orders", "/odata/Orders", "/odata/Orders", "/odata/OrderLines", "/odata/Customers", "/odata/Products"]
STRINGS = ["", "'", "''", "%", "_", "[", "]", "[a-z]", "\\", "%_[]^-", "\u00e9t\u00e9", "\u2603", "\U0001F600", "--", "/*", "*/", ";", "x" * 3000,
           "' or 1=1 --", "\u0000x", "\t", "US", "USA", "de", "Gift", "100%_Pure"]


def literal_value(kind, rnd):
    if kind == "s":
        v = rnd.choice(STRINGS) if rnd.random() < 0.8 else "".join(rnd.choice("ab%_[]'\\") for _ in range(rnd.randint(1, 8)))
        return v.replace("'", "''")
    if kind == "d":
        return rnd.choice(["0", "-1", "0.001", "1000.005", "99999999999999999999.99", "-0.5", "12345678901234567890123456789", str(rnd.uniform(-1e6, 1e6))[:18],
                           "1e300", "-1e300", "3.5e38", "1.7976931348623157e308"])
    if kind == "i":
        return rnd.choice(["0", "-1", "2147483647", "2147483648", "-2147483649", "9223372036854775807", "9223372036854775808", str(rnd.randint(-10, 100))])
    if kind == "n":
        return rnd.choice(["0", "1", "100", "101", "2147483647", "2147483648"])
    if kind == "date":
        return rnd.choice(["0001-01-01", "9999-12-31", "2025-12-15", "2025-02-30", "2025-13-01"])
    if kind == "time":
        return rnd.choice(["00:00:00", "23:59:59.9999999", "12:00", "24:00:00", "09:07:13.5"])
    if kind == "guid":
        return rnd.choice(["1afd4fbc-240d-50f6-893c-ad87e2db260b", "00000000-0000-0000-0000-000000000000", "ffffffff-ffff-ffff-ffff-ffffffffffff"])
    if kind == "b":
        return rnd.choice(["true", "false", "null"])
    if kind == "enum":
        return rnd.choice(["Gift", "Gift,Express", "Bogus", "1", "99", "", "None", "Paid", "Gift,,", "Urgent", "Escalated", "32768", "40000"])
    return rnd.choice(["0001-01-01T00:00:00Z", "9999-12-31T23:59:59.9999999Z", "2025-12-01T00:00:00+14:00", "2025-12-01T00:00:00-12:00", "2025-02-30T00:00:00Z", "2025-12-01T24:00:00Z"])


def fill(template, rnd):
    out = template
    for kind in ["date", "time", "guid", "enum", "b", "s", "d", "i", "n", "t"]:
        while "{" + kind + "}" in out:
            out = out.replace("{" + kind + "}", literal_value(kind, rnd), 1)
    return out


def literal_case(rnd):
    if rnd.random() < 0.1:
        return [("$filter", rnd.choice(ALIAS_TEMPLATES)), ("@x", rnd.choice(ALIAS_VALUES)), ("@y", "1")]
    name, template = rnd.choice(TEMPLATES)
    return [(name, fill(template, rnd))]


def main():
    args = [a for a in sys.argv[1:] if not a.startswith("--")]
    literals = "--literals" in sys.argv
    n = int(args[0]) if args else 500
    rnd = random.Random(20261208)
    bad = 0
    stats = {}
    for port in (5280, 5281):
        conn = http.client.HTTPConnection("127.0.0.1", port, timeout=30)
        for k in range(n):
            if literals:
                params = literal_case(rnd)
                path = "/odata/Orders"
            else:
                name, value = rnd.choice(SEEDS)
                params = [(name, mutate(value, rnd))]
                path = rnd.choice(PATHS)
            q = urllib.parse.urlencode(params, quote_via=urllib.parse.quote, safe="")
            conn.request("GET", path + "?" + q, headers={"X-Tenant": "1"})
            r = conn.getresponse()
            body = r.read()
            stats[(port, r.status)] = stats.get((port, r.status), 0) + 1
            if r.status >= 500 or (r.status >= 400 and "error" not in json.loads(body)):
                bad += 1
                print(f"port {port}: HTTP {r.status} for {path}?{q}: {body[:200]!r}")
    print("status counts:", dict(sorted(stats.items())))
    print(f"{bad} bad responses (5xx or non-OData error body)")
    sys.exit(1 if bad else 0)


if __name__ == "__main__":
    main()
