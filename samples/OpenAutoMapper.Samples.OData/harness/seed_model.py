"""Deterministic synthetic data, shared by the seed generator (gen_seed.py) and the test corpus (tests/corpus.py).

Two tenants, 60 orders, 1-5 lines each. Some NULL countries and notes, mixed-case names (to observe collation),
a customer name with '%', '_' and a quote, and a few created_at values written with a non-UTC offset (same instant
in both databases; PostgreSQL returns timestamptz in UTC, SQL Server keeps the offset).
"""
from datetime import datetime, timedelta, timezone
from decimal import Decimal

CUSTOMERS = [
    # id, name, country (None = NULL)
    (1, "acme corp", "US"),
    (2, "ACME Retail", "US"),
    (3, "Globex", "DE"),
    (4, "globex east", None),
    (5, "Initech", "GB"),
    (6, "O'Brien & Sons", "IE"),
    (7, "100%_Pure Ltd", "GB"),
    (8, "Umbrella", None),
    (9, "Stark Industries", "US"),
    (10, "hooli", "de"),
]

STATUSES = ["New", "Paid", "Shipped", "Cancelled"]          # OrderStatus enum names, stored as text
PRODUCTS = ["Widget", "gadget", "Gizmo", "Doohickey", "Sprocket"]
NOTES = ["Rush delivery", "gift wrap", "Gift card included", "leave at door", "fragile: handle with care",
         "50% deposit paid", "customer's request"]

BASE = datetime(2025, 11, 1, tzinfo=timezone.utc)


def _offset(order_id):
    if order_id % 11 == 0:
        return timezone(timedelta(hours=2))
    if order_id % 17 == 0:
        return timezone(timedelta(hours=-5))
    return timezone.utc


def build():
    customers = [dict(id=i, name=n, country=c) for i, n, c in CUSTOMERS]
    by_id = {c["id"]: c for c in customers}
    orders, lines = [], []
    for oid in range(1, 61):
        tenant = 2 if oid % 3 == 0 else 1
        n_lines = 1 + (oid * 3) % 5
        olines = []
        for j in range(1, n_lines + 1):
            price = Decimal(5 + (oid * 17 + j * 29) % 90) + (Decimal("0.49") if j % 2 else Decimal("0.95"))
            olines.append(dict(id=oid * 10 + j, tenant_id=tenant, order_id=oid,
                               product=PRODUCTS[(oid + j) % 5], quantity=1 + (oid * j * 7) % 9,
                               unit_price=price.quantize(Decimal("0.01"))))
        total = sum((l["quantity"] * l["unit_price"] for l in olines), Decimal("0")).quantize(Decimal("0.01"))
        instant = BASE + timedelta(days=(oid * 37) % 90, hours=(oid * 13) % 24, minutes=(oid * 7) % 60)
        cust = by_id[1 + (oid * 7) % 10]
        orders.append(dict(
            id=oid, tenant_id=tenant, number=f"SO-{oid:04d}", total=total,
            status=STATUSES[(oid * 5 + oid // 7) % 4],
            created_at=instant.astimezone(_offset(oid)),
            note=None if oid % 4 == 0 else NOTES[oid % 7],
            customer_id=cust["id"], customer_name=cust["name"], customer_country=cust["country"]))
        lines.extend(olines)
    return customers, orders, lines


CUSTOMERS_ROWS, ORDERS, LINES = build()
