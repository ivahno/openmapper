-- Synthetic schema and rows for the PostgreSQL integration tests.
create schema shop;

create table shop.item (
    item_id bigint generated always as identity primary key,
    sku varchar(20) not null unique,
    name text,
    price numeric(12, 2) not null,
    tags text[] not null default '{}',
    attrs jsonb,
    grade smallint not null default 0,
    created_at timestamptz not null default now(),
    shipped_on date,
    external_id uuid,
    photo bytea
);

create table shop.note (
    note_id uuid primary key default gen_random_uuid(),
    item_id bigint not null references shop.item on delete cascade,
    body text not null,
    created_at timestamptz not null default now()
);

create view shop.item_summary as
    select i.item_id, i.sku, count(n.note_id) as notes
    from shop.item i left join shop.note n on n.item_id = i.item_id
    group by i.item_id, i.sku;

insert into shop.item (sku, name, price, tags, attrs, grade, shipped_on, external_id, photo) values
    ('SKU-1', 'Kettle', 25.00, '{kitchen,steel}', '{"color": "red"}', 1, date '2026-01-15', 'a3b1c2d4-0000-4000-8000-000000000001', '\x0102'),
    ('SKU-2', null, 9.50, '{}', null, 0, null, null, null),
    ('SKU-3', 'Toaster', 40.00, '{kitchen}', '{"color": "black"}', 2, null, null, null);

insert into shop.note (item_id, body) values (1, 'first note'), (1, 'second note'), (3, 'toast');
