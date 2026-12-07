-- Benchmark schema and rows: 10,000 items with 3 notes each, analyzed.
drop schema if exists bench cascade;
create schema bench;

create table bench.item (
    item_id bigint generated always as identity primary key,
    sku varchar(20) not null unique,
    name text,
    price numeric(12, 2) not null,
    quantity integer not null,
    created_at timestamptz not null,
    shipped_on date,
    is_active boolean not null
);

create table bench.note (
    note_id bigint generated always as identity primary key,
    item_id bigint not null references bench.item,
    body text not null,
    created_at timestamptz not null
);

create index note_item on bench.note (item_id);

insert into bench.item (sku, name, price, quantity, created_at, shipped_on, is_active)
select 'SKU-' || g, case when g % 5 = 0 then null else 'Item ' || g end, (g % 1000) / 10.0 + 1, g % 37,
       timestamptz '2026-01-01' + g * interval '1 minute', case when g % 3 = 0 then null else date '2026-01-01' + g % 365 end, g % 7 <> 0
from generate_series(1, 10000) as g;

insert into bench.note (item_id, body, created_at)
select i, 'Note ' || n || ' on item ' || i, timestamptz '2026-02-01' + (i * 3 + n) * interval '1 second'
from generate_series(1, 10000) as i, generate_series(1, 3) as n;

analyze bench.item;
analyze bench.note;
