"""Deterministic synthetic data, shared by the seed generator (gen_seed.py) and the test corpus (corpus.py).

Two tenants, 60 orders, 1-5 lines each. Some NULL countries and notes, mixed-case names (to observe collation),
a customer name with '%', '_' and a quote, and a few created_at values written with a non-UTC offset (same instant
in both databases; PostgreSQL returns timestamptz in UTC, SQL Server keeps the offset).
"""
import uuid
from datetime import datetime, time, timedelta, timezone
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

STATUSES = ["New", "Paid", "Shipped", "Cancelled"]          # OrderStatus enum names; stored as the index (integer)
TAGS = {"Gift": 1, "Express": 2, "Fragile": 4, "International": 8}   # OrderTags [Flags] : short, stored as smallint
# OrderPriority, an int-backed enum stored as smallint; Escalated (40000) is beyond smallint, so no row holds it
PRIORITIES = {"Low": 0, "Normal": 1, "High": 2, "Urgent": 3, "Escalated": 40000}
PRODUCTS = ["Widget", "gadget", "Gizmo", "Doohickey", "Sprocket"]
# The products table (ids beyond Edm.Int32). "Bolt  " (two trailing spaces) is in no order line: it checks that
# length() counts trailing spaces on both databases (SQL Server's LEN does not).
PRODUCT_ROWS = [dict(id=9000000001 + i, name=n, category=c, list_price=Decimal(p))
                for i, (n, c, p) in enumerate([("Widget", "Tools", "12.50"), ("gadget", "Toys", "7.25"), ("Gizmo", None, "19.99"),
                                               ("Doohickey", "Tools", "3.10"), ("Sprocket", "Parts", "0.95"), ("Bolt  ", "Parts", "0.10")])]
PRODUCT_ID = {p["name"]: p["id"] for p in PRODUCT_ROWS}
NOTES = ["Rush delivery", "gift wrap", "Gift card included", "leave at door", "fragile: handle with care",
         "50% deposit paid", "customer's request"]

BASE = datetime(2025, 11, 1, tzinfo=timezone.utc)


def _offset(order_id):
    if order_id % 11 == 0:
        return timezone(timedelta(hours=2))
    if order_id % 17 == 0:
        return timezone(timedelta(hours=-5))
    return timezone.utc


def _extra(oid, instant, status):
    """Columns of every other value kind (added after the prototype's, which keep their values)."""
    tags = (oid * 5) % 16
    shipped = None
    if status in ("Shipped", "Cancelled"):
        shipped = (instant + timedelta(days=oid % 7, seconds=0.25 if oid % 2 else 0)).replace(tzinfo=None)   # UTC, no offset
    return dict(
        tags=tags,
        due_date=(instant + timedelta(days=oid % 20)).date(),
        delivery_time=None if oid % 5 == 0 else time(8 + oid % 10, (oid * 7) % 60, (oid * 13) % 60, 500000 if oid % 3 == 0 else 0),
        shipped_at=shipped,
        is_gift=None if oid % 7 == 0 else oid % 2 == 0,
        weight=None if oid % 9 == 0 else (oid % 13) + 0.5,
        rating=None if oid % 6 == 0 else (oid % 5) + 0.25,
        external_id=uuid.uuid5(uuid.NAMESPACE_URL, f"https://example.invalid/orders/{oid}"),
        channel=oid % 4,
        priority=("Low", "Normal", "High", "Urgent")[(oid * 7 + oid // 5) % 4],
    )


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
                               unit_price=price.quantize(Decimal("0.01")),
                               product_id=PRODUCT_ID[PRODUCTS[(oid + j) % 5]], discount=(oid * j) % 4 * 5))
        total = sum((l["quantity"] * l["unit_price"] for l in olines), Decimal("0")).quantize(Decimal("0.01"))
        instant = BASE + timedelta(days=(oid * 37) % 90, hours=(oid * 13) % 24, minutes=(oid * 7) % 60)
        cust = by_id[1 + (oid * 7) % 10]
        orders.append(dict(
            id=oid, tenant_id=tenant, number=f"SO-{oid:04d}", total=total,
            status=STATUSES[(oid * 5 + oid // 7) % 4],
            created_at=instant.astimezone(_offset(oid)),
            note=None if oid % 4 == 0 else NOTES[oid % 7],
            customer_id=cust["id"], customer_name=cust["name"], customer_country=cust["country"]))
        orders[-1].update(_extra(oid, instant, orders[-1]["status"]))
        lines.extend(olines)
    return customers, orders, lines


CUSTOMERS_ROWS, ORDERS, LINES = build()
